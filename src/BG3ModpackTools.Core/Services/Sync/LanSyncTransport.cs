using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Read-only LAN client transport that communicates with a peer's <see cref="LanSyncHostServer"/>
/// over HTTP/1.1 using PIN header authentication and streaming downloads.
/// </summary>
public sealed class LanSyncTransport : IModpackSyncTransport
{
    private const int DownloadBufferBytes = 128 * 1024;
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromMinutes(30) };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _baseUrl;
    private readonly string _pin;
    private readonly HttpClient _http;

    public string DisplayName => $"LAN Peer ({_baseUrl})";
    public bool SupportsPublish => false;

    public LanSyncTransport(string hostAndPort, string pin, HttpClient? httpClient = null)
    {
        _baseUrl = NormalizeBaseUrl(hostAndPort);
        _pin = pin?.Trim() ?? string.Empty;
        _http = httpClient ?? SharedHttpClient;
    }

    public static async Task<LanHostPublicInfo> ProbeHostInfoAsync(
        string hostAndPort,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(hostAndPort);
        HttpClient client = httpClient ?? SharedHttpClient;
        using HttpResponseMessage resp = await client.GetAsync($"{baseUrl}/api/v1/info", cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<LanHostPublicInfo>(json, JsonOptions)
            ?? throw new InvalidOperationException("Host returned an empty info payload.");
    }

    public async Task<ModpackSyncManifest?> ReadManifestAsync(CancellationToken cancellationToken = default)
    {
        using var req = CreateAuthorizedRequest(HttpMethod.Get, $"{_baseUrl}/api/v1/manifest");
        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Invalid LAN pairing PIN (401 Unauthorized). Check the 6-digit PIN on the host PC.");
        }

        if ((int)resp.StatusCode == 429)
        {
            throw new InvalidOperationException("Too many wrong PIN attempts. Wait 30 seconds before trying again.");
        }

        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ModpackSyncManifest>(json, JsonOptions);
    }

    public async Task<IReadOnlyDictionary<string, RemoteSyncFileMeta>> ListRemoteFilesAsync(CancellationToken cancellationToken = default)
    {
        ModpackSyncManifest? manifest = await ReadManifestAsync(cancellationToken).ConfigureAwait(false);
        var map = new Dictionary<string, RemoteSyncFileMeta>(StringComparer.OrdinalIgnoreCase);
        if (manifest is null)
        {
            return map;
        }

        foreach (SyncedFileEntry f in manifest.Files)
        {
            string norm = SyncPathGuard.NormalizeRelativeSyncPath(f.RelativeSyncPath);
            map[norm] = new RemoteSyncFileMeta
            {
                RelativeSyncPath = norm,
                FileSizeBytes = f.FileSizeBytes,
                Sha256 = f.Sha256,
                ModifiedTimeUtc = manifest.PublishedAtUtc
            };
        }

        return map;
    }

    public async Task DownloadFileAsync(
        string relativeSyncPath,
        string destinationTempFilePath,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        string norm = SyncPathGuard.NormalizeRelativeSyncPath(relativeSyncPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationTempFilePath)!);

        using var req = CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_baseUrl}/api/v1/file?path={Uri.EscapeDataString(norm)}");

        using HttpResponseMessage resp = await _http.SendAsync(
            req,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Invalid LAN pairing PIN (401 Unauthorized).");
        }

        resp.EnsureSuccessStatusCode();

        await using Stream src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var dst = new FileStream(destinationTempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferBytes, useAsync: true);

        byte[] buffer = new byte[DownloadBufferBytes];
        long total = 0;
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
            bytesTransferredProgress?.Report(total);
        }
    }

    public Task UploadFileAsync(string relativeSyncPath, string localFilePath, string sha256, IProgress<long>? bytesTransferredProgress = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("LAN Peer client transport is read-only.");

    public Task UploadBytesAsync(string relativeSyncPath, byte[] content, string sha256, IProgress<long>? bytesTransferredProgress = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("LAN Peer client transport is read-only.");

    public Task WriteManifestAsync(ModpackSyncManifest manifest, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("LAN Peer client transport is read-only.");

    public Task DeleteRemoteFileAsync(string relativeSyncPath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("LAN Peer client transport is read-only.");

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(_pin))
        {
            req.Headers.TryAddWithoutValidation(LanSyncProtocol.PinHeaderName, LanSyncProtocol.NormalizePin(_pin));
        }

        req.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        return req;
    }

    public static string NormalizeBaseUrl(string hostAndPort)
    {
        if (string.IsNullOrWhiteSpace(hostAndPort))
        {
            throw new ArgumentException("Host IP:Port cannot be empty.", nameof(hostAndPort));
        }

        string trimmed = hostAndPort.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"http://{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidOperationException($"Invalid LAN host endpoint: '{hostAndPort}'. Example: 192.168.1.25:{LanSyncProtocol.DefaultTcpPort}");
        }

        int port = uri.IsDefaultPort && !hostAndPort.Contains(':') ? LanSyncProtocol.DefaultTcpPort : uri.Port;
        return $"{uri.Scheme}://{uri.Host}:{port}";
    }
}
