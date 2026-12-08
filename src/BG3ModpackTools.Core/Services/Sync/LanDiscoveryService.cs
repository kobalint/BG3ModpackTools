using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

internal sealed class LanBeaconPacket
{
    public string Signature { get; set; } = LanSyncProtocol.BeaconSignature;
    public string HostId { get; set; } = string.Empty;
    public string MachineName { get; set; } = Environment.MachineName;
    public int TcpPort { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public string SyncPackId { get; set; } = string.Empty;
    public int Revision { get; set; }
    public int ModCount { get; set; }
    public long TotalBytes { get; set; }
    public bool PinRequired { get; set; } = true;
}

/// <summary>
/// Provides local LAN IPv4 interface enumeration, Host UDP broadcast beacons,
/// and Client UDP discovery listener for zero-config local network pairing.
/// </summary>
public static class LanDiscoveryService
{
    public static List<(IPAddress Address, IPAddress Broadcast)> GetLocalLanIpv4Addresses()
    {
        var results = new List<(IPAddress Address, IPAddress Broadcast)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(uni.Address))
                    {
                        continue;
                    }

                    byte[] ipBytes = uni.Address.GetAddressBytes();
                    // Skip APIPA 169.254.x.x
                    if (ipBytes[0] == 169 && ipBytes[1] == 254)
                    {
                        continue;
                    }

                    IPAddress broadcast = IPAddress.Broadcast;
                    try
                    {
                        byte[] maskBytes = uni.IPv4Mask.GetAddressBytes();
                        if (maskBytes.Length == 4)
                        {
                            byte[] bcastBytes = new byte[4];
                            for (int i = 0; i < 4; i++)
                            {
                                bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                            }

                            broadcast = new IPAddress(bcastBytes);
                        }
                    }
                    catch
                    {
                    }

                    string key = uni.Address.ToString();
                    if (seen.Add(key))
                    {
                        results.Add((uni.Address, broadcast));
                    }
                }
            }
        }
        catch
        {
        }

        return results;
    }
}

public sealed class LanHostBeaconBroadcaster : IAsyncDisposable
{
    private readonly int _udpPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private readonly UdpClient _udp;
    private volatile Func<LanHostPublicInfo> _infoProvider;

    public LanHostBeaconBroadcaster(int udpPort, Func<LanHostPublicInfo> infoProvider)
    {
        _udpPort = udpPort;
        _infoProvider = infoProvider;
        _udp = new UdpClient();
        _udp.EnableBroadcast = true;
        _loopTask = Task.Run(BroadcastLoopAsync);
    }

    private async Task BroadcastLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                LanHostPublicInfo info = _infoProvider();
                var packet = new LanBeaconPacket
                {
                    HostId = info.HostId,
                    MachineName = info.MachineName,
                    TcpPort = 0, // filled below from tag if needed; override via GetBeaconBytes
                    ProfileName = info.ProfileName,
                    SyncPackId = info.SyncPackId,
                    Revision = info.Revision,
                    ModCount = info.ModCount,
                    TotalBytes = info.TotalBytes,
                    PinRequired = info.PinRequired
                };
                // ProtocolVersion stores bound TCP port cleanly via TcpPort property below when using dedicated overload
                byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new LanBeaconPacket
                {
                    Signature = LanSyncProtocol.BeaconSignature,
                    HostId = info.HostId,
                    MachineName = info.MachineName,
                    TcpPort = info.ProtocolVersion,
                    ProfileName = info.ProfileName,
                    SyncPackId = info.SyncPackId,
                    Revision = info.Revision,
                    ModCount = info.ModCount,
                    TotalBytes = info.TotalBytes,
                    PinRequired = info.PinRequired
                }));

                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "255.255.255.255" };
                foreach ((_, IPAddress bcast) in LanDiscoveryService.GetLocalLanIpv4Addresses())
                {
                    targets.Add(bcast.ToString());
                }

                foreach (string targetIp in targets)
                {
                    try
                    {
                        await _udp.SendAsync(payload, payload.Length, targetIp, _udpPort).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _udp.Dispose(); } catch { }
        try { await _loopTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}

public sealed class LanPeerDiscoveryListener : IAsyncDisposable
{
    private readonly int _udpPort;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, LanDiscoveredHost> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _syncLock = new();
    private readonly Task _recvTask;
    private readonly Task _pruneTask;

    public event Action<IReadOnlyList<LanDiscoveredHost>>? PeersChanged;

    public LanPeerDiscoveryListener(int udpPort = LanSyncProtocol.DefaultUdpPort)
    {
        _udpPort = udpPort;
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.ExclusiveAddressUse = false;
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
        _udp.EnableBroadcast = true;

        _recvTask = Task.Run(ReceiveLoopAsync);
        _pruneTask = Task.Run(PruneLoopAsync);
    }

    public IReadOnlyList<LanDiscoveredHost> GetCurrentPeers()
    {
        lock (_syncLock)
        {
            return _peers.Values
                .OrderBy(p => p.MachineName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.ProfileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult res = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                string text = Encoding.UTF8.GetString(res.Buffer);
                LanBeaconPacket? pkt = JsonSerializer.Deserialize<LanBeaconPacket>(text);
                if (pkt is null ||
                    !string.Equals(pkt.Signature, LanSyncProtocol.BeaconSignature, StringComparison.Ordinal) ||
                    pkt.TcpPort is <= 0 or > 65535 ||
                    string.IsNullOrWhiteSpace(pkt.HostId))
                {
                    continue;
                }

                string ipStr = res.RemoteEndPoint.Address.ToString();
                string key = $"{pkt.HostId}|{ipStr}:{pkt.TcpPort}";

                IReadOnlyList<LanDiscoveredHost> snapshot;
                lock (_syncLock)
                {
                    _peers[key] = new LanDiscoveredHost
                    {
                        HostId = pkt.HostId,
                        MachineName = pkt.MachineName,
                        IpAddress = ipStr,
                        TcpPort = pkt.TcpPort,
                        ProfileName = pkt.ProfileName,
                        SyncPackId = pkt.SyncPackId,
                        Revision = pkt.Revision,
                        ModCount = pkt.ModCount,
                        TotalBytes = pkt.TotalBytes,
                        PinRequired = pkt.PinRequired,
                        LastSeenUtc = DateTime.UtcNow
                    };
                    snapshot = _peers.Values
                        .OrderBy(p => p.MachineName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                PeersChanged?.Invoke(snapshot);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private async Task PruneLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            DateTime cutoff = DateTime.UtcNow.AddSeconds(-10);
            bool removed = false;
            IReadOnlyList<LanDiscoveredHost>? snapshot = null;

            lock (_syncLock)
            {
                var staleKeys = _peers.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
                foreach (string k in staleKeys)
                {
                    _peers.Remove(k);
                    removed = true;
                }

                if (removed)
                {
                    snapshot = _peers.Values.OrderBy(p => p.MachineName, StringComparer.OrdinalIgnoreCase).ToList();
                }
            }

            if (removed && snapshot is not null)
            {
                PeersChanged?.Invoke(snapshot);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _udp.Dispose(); } catch { }
        try { await _recvTask.ConfigureAwait(false); } catch { }
        try { await _pruneTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
