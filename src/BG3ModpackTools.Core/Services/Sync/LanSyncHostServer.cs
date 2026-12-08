using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Lightweight, zero-admin-privilege TCP HTTP/1.1 streaming server that shares one modpack
/// snapshot on the local network with 6-digit PIN auth, strict manifest-only allowlist,
/// Range resume support, and per-IP failed PIN rate limiting.
/// </summary>
public sealed class LanSyncHostServer : IAsyncDisposable
{
    private const int StreamBufferBytes = 128 * 1024;
    private const int MaxConcurrentClients = 4;
    private const int MaxHeaderBytes = 32 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record SharedSnapshot(
        ModpackSyncManifest Manifest,
        IReadOnlyDictionary<string, string> LocalFilesByRelPath,
        byte[] OrderJsonBytes,
        byte[] ManifestJsonBytes,
        string Pin);

    private sealed class RateLimitState
    {
        public int FailedCount;
        public DateTime WindowStartUtc;
    }

    private readonly string _hostId = Guid.NewGuid().ToString("N")[..12];
    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _clientConcurrency = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentDictionary<string, RateLimitState> _failedPinByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoopTask;

    private SharedSnapshot _snapshot;
    private long _totalBytesServed;
    private int _activeTransfers;

    public int BoundPort { get; }
    public string HostId => _hostId;
    public long TotalBytesServed => Interlocked.Read(ref _totalBytesServed);
    public int ActiveTransfers => Volatile.Read(ref _activeTransfers);
    public string Pin => _snapshot.Pin;

    public event Action? StatsChanged;

    public LanSyncHostServer(
        int port,
        ModpackSyncManifest manifest,
        IReadOnlyDictionary<string, string> localFilesByRelPath,
        byte[] orderJsonBytes,
        string pin)
    {
        _snapshot = BuildSnapshot(manifest, localFilesByRelPath, orderJsonBytes, pin);
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoopTask = Task.Run(AcceptLoopAsync);
    }

    public void UpdateSharedSnapshot(
        ModpackSyncManifest manifest,
        IReadOnlyDictionary<string, string> localFilesByRelPath,
        byte[] orderJsonBytes,
        string? newPin = null)
    {
        string pin = string.IsNullOrWhiteSpace(newPin) ? _snapshot.Pin : newPin;
        _snapshot = BuildSnapshot(manifest, localFilesByRelPath, orderJsonBytes, pin);
        StatsChanged?.Invoke();
    }

    public LanHostPublicInfo GetPublicInfoForBeacon()
    {
        SharedSnapshot snap = _snapshot;
        return new LanHostPublicInfo(
            ProtocolVersion: BoundPort, // carries bound TCP port in UDP beacon
            HostId: _hostId,
            MachineName: Environment.MachineName,
            ProfileName: snap.Manifest.ProfileName,
            SyncPackId: snap.Manifest.SyncPackId,
            Revision: snap.Manifest.Revision,
            ModCount: snap.Manifest.Mods.Count,
            TotalBytes: snap.Manifest.Files.Sum(f => f.FileSizeBytes),
            PinRequired: !string.IsNullOrWhiteSpace(snap.Pin));
    }

    private static SharedSnapshot BuildSnapshot(
        ModpackSyncManifest manifest,
        IReadOnlyDictionary<string, string> localFilesByRelPath,
        byte[] orderJsonBytes,
        string pin)
    {
        var normalizedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> kv in localFilesByRelPath)
        {
            string norm = SyncPathGuard.NormalizeRelativeSyncPath(kv.Key);
            normalizedMap[norm] = kv.Value;
        }

        byte[] manifestBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions));
        return new SharedSnapshot(manifest, normalizedMap, orderJsonBytes, manifestBytes, pin.Trim());
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientConnectionAsync(client));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private async Task HandleClientConnectionAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                await _clientConcurrency.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    await using NetworkStream stream = client.GetStream();
                    await ProcessSingleHttpRequestAsync(stream, remoteIp, _cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _clientConcurrency.Release();
                }
            }
            catch
            {
            }
        }
    }

    private async Task ProcessSingleHttpRequestAsync(NetworkStream stream, string remoteIp, CancellationToken ct)
    {
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        (string method, string target, Dictionary<string, string> headers)? req =
            await ReadHttpRequestHeaderAsync(stream, readTimeoutCts.Token).ConfigureAwait(false);
        if (req is null)
        {
            return;
        }

        (string method, string rawTarget, Dictionary<string, string> headers) = req.Value;
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await SendTextResponseAsync(stream, 405, "Method Not Allowed", "Only GET is supported.", ct).ConfigureAwait(false);
            return;
        }

        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;
        SharedSnapshot snap = _snapshot;

        if (string.Equals(path, "/api/v1/info", StringComparison.OrdinalIgnoreCase))
        {
            var publicInfo = new LanHostPublicInfo(
                ProtocolVersion: LanSyncProtocol.ProtocolVersion,
                HostId: _hostId,
                MachineName: Environment.MachineName,
                ProfileName: snap.Manifest.ProfileName,
                SyncPackId: snap.Manifest.SyncPackId,
                Revision: snap.Manifest.Revision,
                ModCount: snap.Manifest.Mods.Count,
                TotalBytes: snap.Manifest.Files.Sum(f => f.FileSizeBytes),
                PinRequired: !string.IsNullOrWhiteSpace(snap.Pin));
            byte[] jsonBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(publicInfo, JsonOptions));
            await SendBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, null, ct).ConfigureAwait(false);
            return;
        }

        // All manifest and file endpoints require valid PIN & rate-limit enforcement
        if (IsRateLimited(remoteIp))
        {
            await SendTextResponseAsync(stream, 429, "Too Many Requests", "Too many invalid PIN attempts. Wait 30 seconds.", ct).ConfigureAwait(false);
            return;
        }

        headers.TryGetValue(LanSyncProtocol.PinHeaderName, out string? suppliedPin);
        if (!LanSyncProtocol.VerifyPinConstantTime(snap.Pin, suppliedPin))
        {
            RecordFailedPinAttempt(remoteIp);
            await SendTextResponseAsync(stream, 401, "Unauthorized", "Invalid pairing PIN.", ct).ConfigureAwait(false);
            return;
        }

        ClearFailedPinAttempts(remoteIp);

        if (string.Equals(path, "/api/v1/manifest", StringComparison.OrdinalIgnoreCase))
        {
            await SendBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", snap.ManifestJsonBytes, null, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(path, "/api/v1/file", StringComparison.OrdinalIgnoreCase))
        {
            string? requestedPath = ExtractQueryParam(query, "path");
            string normRel;
            try
            {
                normRel = SyncPathGuard.NormalizeRelativeSyncPath(requestedPath);
            }
            catch (Exception ex)
            {
                await SendTextResponseAsync(stream, 403, "Forbidden", ex.Message, ct).ConfigureAwait(false);
                return;
            }

            SyncedFileEntry? manifestEntry = snap.Manifest.Files.FirstOrDefault(
                f => string.Equals(SyncPathGuard.NormalizeRelativeSyncPath(f.RelativeSyncPath), normRel, StringComparison.OrdinalIgnoreCase));
            if (manifestEntry is null)
            {
                await SendTextResponseAsync(stream, 404, "Not Found", $"File '{normRel}' is not in the shared manifest.", ct).ConfigureAwait(false);
                return;
            }

            long rangeStart = 0;
            bool isPartial = false;
            if (headers.TryGetValue("Range", out string? rangeVal) && !string.IsNullOrWhiteSpace(rangeVal))
            {
                if (!TryParseRangeStart(rangeVal, out long parsedStart))
                {
                    await SendTextResponseAsync(stream, 416, "Range Not Satisfiable", "Invalid Range header.", ct).ConfigureAwait(false);
                    return;
                }

                rangeStart = parsedStart;
                isPartial = true;
            }

            if (string.Equals(normRel, snap.Manifest.OrderJsonFileName, StringComparison.OrdinalIgnoreCase))
            {
                await SendBytesWithOptionalRangeAsync(
                    stream,
                    "application/json; charset=utf-8",
                    snap.OrderJsonBytes,
                    manifestEntry.Sha256,
                    isPartial,
                    rangeStart,
                    ct).ConfigureAwait(false);
                return;
            }

            if (!snap.LocalFilesByRelPath.TryGetValue(normRel, out string? localPath) || !File.Exists(localPath))
            {
                await SendTextResponseAsync(stream, 404, "Not Found", $"Source file missing on host: '{normRel}'.", ct).ConfigureAwait(false);
                return;
            }

            await SendFileStreamAsync(stream, localPath, manifestEntry.Sha256, isPartial, rangeStart, ct).ConfigureAwait(false);
            return;
        }

        await SendTextResponseAsync(stream, 404, "Not Found", "Unknown endpoint.", ct).ConfigureAwait(false);
    }

    private async Task SendFileStreamAsync(
        NetworkStream stream,
        string localPath,
        string sha256,
        bool isPartial,
        long rangeStart,
        CancellationToken ct)
    {
        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamBufferBytes, useAsync: true);
        long totalLen = fs.Length;
        if (isPartial)
        {
            if (rangeStart < 0 || rangeStart >= totalLen)
            {
                await SendTextResponseAsync(stream, 416, "Range Not Satisfiable", "Requested byte range out of bounds.", ct).ConfigureAwait(false);
                return;
            }

            fs.Seek(rangeStart, SeekOrigin.Begin);
        }

        long sendLen = totalLen - rangeStart;
        string statusLine = isPartial ? "206 Partial Content" : "200 OK";
        var hdr = new StringBuilder();
        hdr.Append($"HTTP/1.1 {statusLine}\r\n");
        hdr.Append("Content-Type: application/octet-stream\r\n");
        hdr.Append($"Content-Length: {sendLen}\r\n");
        if (isPartial)
        {
            hdr.Append($"Content-Range: bytes {rangeStart}-{totalLen - 1}/{totalLen}\r\n");
        }

        if (!string.IsNullOrWhiteSpace(sha256))
        {
            hdr.Append($"{LanSyncProtocol.Sha256HeaderName}: {sha256}\r\n");
        }

        hdr.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr.ToString()), ct).ConfigureAwait(false);

        Interlocked.Increment(ref _activeTransfers);
        StatsChanged?.Invoke();
        try
        {
            byte[] buf = new byte[StreamBufferBytes];
            int read;
            while ((read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                Interlocked.Add(ref _totalBytesServed, read);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeTransfers);
            StatsChanged?.Invoke();
        }
    }

    private async Task SendBytesWithOptionalRangeAsync(
        NetworkStream stream,
        string contentType,
        byte[] data,
        string sha256,
        bool isPartial,
        long rangeStart,
        CancellationToken ct)
    {
        int totalLen = data.Length;
        int start = 0;
        if (isPartial)
        {
            if (rangeStart < 0 || rangeStart >= totalLen)
            {
                await SendTextResponseAsync(stream, 416, "Range Not Satisfiable", "Range out of bounds.", ct).ConfigureAwait(false);
                return;
            }

            start = (int)rangeStart;
        }

        int sendLen = totalLen - start;
        var extra = new List<string>();
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            extra.Add($"{LanSyncProtocol.Sha256HeaderName}: {sha256}");
        }

        if (isPartial)
        {
            extra.Add($"Content-Range: bytes {start}-{totalLen - 1}/{totalLen}");
        }

        var hdr = new StringBuilder();
        hdr.Append($"HTTP/1.1 {(isPartial ? "206 Partial Content" : "200 OK")}\r\n");
        hdr.Append($"Content-Type: {contentType}\r\n");
        hdr.Append($"Content-Length: {sendLen}\r\n");
        foreach (string line in extra)
        {
            hdr.Append(line).Append("\r\n");
        }

        hdr.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr.ToString()), ct).ConfigureAwait(false);
        await stream.WriteAsync(data.AsMemory(start, sendLen), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        Interlocked.Add(ref _totalBytesServed, sendLen);
        StatsChanged?.Invoke();
    }

    private async Task SendBytesResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] payload,
        string? sha256,
        CancellationToken ct)
    {
        var hdr = new StringBuilder();
        hdr.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        hdr.Append($"Content-Type: {contentType}\r\n");
        hdr.Append($"Content-Length: {payload.Length}\r\n");
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            hdr.Append($"{LanSyncProtocol.Sha256HeaderName}: {sha256}\r\n");
        }

        hdr.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr.ToString()), ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendTextResponseAsync(NetworkStream stream, int statusCode, string reason, string message, CancellationToken ct)
    {
        byte[] body = Utf8NoBom.GetBytes(message);
        string header = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers)?> ReadHttpRequestHeaderAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] singleByte = new byte[1024];
        int headerEnd = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(singleByte, ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            ms.Write(singleByte, 0, n);
            byte[] current = ms.GetBuffer();
            int len = (int)ms.Length;
            for (int i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (current[i] == '\r' && current[i + 1] == '\n' && current[i + 2] == '\r' && current[i + 3] == '\n')
                {
                    headerEnd = i;
                    break;
                }
            }

            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd <= 0)
        {
            return null;
        }

        string headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ', 3);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                string key = lines[i][..colon].Trim();
                string val = lines[i][(colon + 1)..].Trim();
                headers[key] = val;
            }
        }

        return (requestLine[0].Trim(), requestLine[1].Trim(), headers);
    }

    private bool IsRateLimited(string ip)
    {
        if (_failedPinByIp.TryGetValue(ip, out RateLimitState? st))
        {
            lock (st)
            {
                if (DateTime.UtcNow - st.WindowStartUtc > TimeSpan.FromSeconds(30))
                {
                    st.FailedCount = 0;
                    return false;
                }

                return st.FailedCount >= 5;
            }
        }

        return false;
    }

    private void RecordFailedPinAttempt(string ip)
    {
        RateLimitState st = _failedPinByIp.GetOrAdd(ip, _ => new RateLimitState { WindowStartUtc = DateTime.UtcNow });
        lock (st)
        {
            if (DateTime.UtcNow - st.WindowStartUtc > TimeSpan.FromSeconds(30))
            {
                st.WindowStartUtc = DateTime.UtcNow;
                st.FailedCount = 1;
            }
            else
            {
                st.FailedCount++;
            }
        }
    }

    private void ClearFailedPinAttempts(string ip) => _failedPinByIp.TryRemove(ip, out _);

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString((eq >= 0 ? part[..eq] : part).Replace('+', ' '));
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return eq >= 0 ? Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' ')) : string.Empty;
            }
        }

        return null;
    }

    private static bool TryParseRangeStart(string rangeHeader, out long start)
    {
        start = 0;
        if (!rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = rangeHeader[6..].Trim();
        int dash = spec.IndexOf('-');
        if (dash <= 0)
        {
            return false;
        }

        string startPart = spec[..dash].Trim();
        return long.TryParse(startPart, out start) && start >= 0;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoopTask.ConfigureAwait(false); } catch { }
        _clientConcurrency.Dispose();
        _cts.Dispose();
    }
}
