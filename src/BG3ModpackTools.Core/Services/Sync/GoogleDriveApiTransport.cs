using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Direct Google Drive REST API v3 sync transport featuring recursive SHA-256 checksum comparison,
/// 8 MB chunked resumable uploads with retry, streaming downloads, and recoverable Trash deletes.
/// </summary>
public sealed class GoogleDriveApiTransport : IModpackSyncTransport
{
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const int UploadChunkBytes = 8 * 1024 * 1024; // Multiple of 256 KB required by Drive resumable API
    private const int DownloadBufferBytes = 128 * 1024;

    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromMinutes(15) };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string>> _accessTokenProvider;
    private readonly string _rootFolderId;
    private readonly string _apiBaseUrl;

    private readonly Dictionary<string, string> _folderIdsByRelDir = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RemoteSyncFileMeta> _filesByRelPath = new(StringComparer.OrdinalIgnoreCase);
    private bool _listed;

    public string DisplayName => $"Google Drive API ({_rootFolderId})";
    public bool SupportsPublish => true;

    public GoogleDriveApiTransport(
        string rootFolderId,
        Func<CancellationToken, Task<string>> accessTokenProvider,
        HttpClient? httpClient = null,
        string apiBaseUrl = "https://www.googleapis.com")
    {
        if (string.IsNullOrWhiteSpace(rootFolderId))
        {
            throw new ArgumentException("Google Drive folder ID cannot be empty.", nameof(rootFolderId));
        }

        _rootFolderId = rootFolderId.Trim();
        _accessTokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
        _http = httpClient ?? SharedHttpClient;
        _apiBaseUrl = apiBaseUrl.TrimEnd('/');
        _folderIdsByRelDir[string.Empty] = _rootFolderId;
    }

    public async Task<ModpackSyncManifest?> ReadManifestAsync(CancellationToken cancellationToken = default)
    {
        await EnsureListedAsync(cancellationToken).ConfigureAwait(false);
        if (!_filesByRelPath.TryGetValue(ModpackSyncService.ManifestFileName, out RemoteSyncFileMeta? meta) ||
            string.IsNullOrWhiteSpace(meta.RemoteId))
        {
            return null;
        }

        string url = $"{_apiBaseUrl}/drive/v3/files/{Uri.EscapeDataString(meta.RemoteId)}?alt=media";
        using HttpResponseMessage resp = await SendWithRetryAsync(
            () => CreateAuthRequestAsync(HttpMethod.Get, url, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<ModpackSyncManifest>(json, JsonOptions);
    }

    public async Task<IReadOnlyDictionary<string, RemoteSyncFileMeta>> ListRemoteFilesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureListedAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        return new Dictionary<string, RemoteSyncFileMeta>(_filesByRelPath, StringComparer.OrdinalIgnoreCase);
    }

    public async Task UploadFileAsync(
        string relativeSyncPath,
        string localFilePath,
        string sha256,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(localFilePath))
        {
            throw new FileNotFoundException($"Local source file not found: {localFilePath}", localFilePath);
        }

        long length = new FileInfo(localFilePath).Length;
        await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, DownloadBufferBytes, useAsync: true);
        await UploadStreamResumableAsync(relativeSyncPath, fs, length, bytesTransferredProgress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UploadBytesAsync(
        string relativeSyncPath,
        byte[] content,
        string sha256,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        await using var ms = new MemoryStream(content, writable: false);
        await UploadStreamResumableAsync(relativeSyncPath, ms, content.Length, bytesTransferredProgress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task WriteManifestAsync(ModpackSyncManifest manifest, CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        byte[] bytes = Utf8NoBom.GetBytes(json);
        await UploadBytesAsync(ModpackSyncService.ManifestFileName, bytes, string.Empty, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteRemoteFileAsync(string relativeSyncPath, CancellationToken cancellationToken = default)
    {
        await EnsureListedAsync(cancellationToken).ConfigureAwait(false);
        string norm = SyncPathGuard.NormalizeRelativeSyncPath(relativeSyncPath);
        if (!_filesByRelPath.TryGetValue(norm, out RemoteSyncFileMeta? meta) || string.IsNullOrWhiteSpace(meta.RemoteId))
        {
            return;
        }

        string url = $"{_apiBaseUrl}/drive/v3/files/{Uri.EscapeDataString(meta.RemoteId)}";
        using HttpResponseMessage resp = await SendWithRetryAsync(async () =>
        {
            HttpRequestMessage req = await CreateAuthRequestAsync(HttpMethod.Patch, url, cancellationToken).ConfigureAwait(false);
            req.Content = new StringContent("""{"trashed":true}""", Encoding.UTF8, "application/json");
            return req;
        }, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        _filesByRelPath.Remove(norm);
    }

    public async Task DownloadFileAsync(
        string relativeSyncPath,
        string destinationTempFilePath,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureListedAsync(cancellationToken).ConfigureAwait(false);
        string norm = SyncPathGuard.NormalizeRelativeSyncPath(relativeSyncPath);
        if (!_filesByRelPath.TryGetValue(norm, out RemoteSyncFileMeta? meta) || string.IsNullOrWhiteSpace(meta.RemoteId))
        {
            throw new FileNotFoundException($"File not found on Google Drive: '{norm}'.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationTempFilePath)!);
        string url = $"{_apiBaseUrl}/drive/v3/files/{Uri.EscapeDataString(meta.RemoteId)}?alt=media";

        using HttpResponseMessage resp = await SendWithRetryAsync(
            () => CreateAuthRequestAsync(HttpMethod.Get, url, cancellationToken),
            cancellationToken,
            HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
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

    private async Task EnsureListedAsync(CancellationToken ct)
        => await EnsureListedAsync(forceRefresh: false, ct).ConfigureAwait(false);

    private async Task EnsureListedAsync(bool forceRefresh, CancellationToken ct)
    {
        if (_listed && !forceRefresh)
        {
            return;
        }

        _filesByRelPath.Clear();
        _folderIdsByRelDir.Clear();
        _folderIdsByRelDir[string.Empty] = _rootFolderId;

        await WalkFolderRecursiveAsync(_rootFolderId, string.Empty, ct).ConfigureAwait(false);
        _listed = true;
    }

    private async Task WalkFolderRecursiveAsync(string folderId, string relDir, CancellationToken ct)
    {
        string? pageToken = null;
        do
        {
            string query = $"'{folderId}' in parents and trashed=false";
            string url = $"{_apiBaseUrl}/drive/v3/files" +
                         $"?q={Uri.EscapeDataString(query)}" +
                         $"&pageSize=1000" +
                         $"&fields={Uri.EscapeDataString("nextPageToken,files(id,name,mimeType,size,sha256Checksum,modifiedTime)")}" +
                         (string.IsNullOrWhiteSpace(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");

            using HttpResponseMessage resp = await SendWithRetryAsync(
                () => CreateAuthRequestAsync(HttpMethod.Get, url, ct),
                ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            pageToken = root.TryGetProperty("nextPageToken", out JsonElement npt) ? npt.GetString() : null;
            if (!root.TryGetProperty("files", out JsonElement filesEl) || filesEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement item in filesEl.EnumerateArray())
            {
                string? id = item.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
                string? name = item.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() : null;
                string? mime = item.TryGetProperty("mimeType", out JsonElement mimeEl) ? mimeEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string combinedRel = string.IsNullOrEmpty(relDir) ? name : $"{relDir}/{name}";
                if (string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    string normDir = SyncPathGuard.NormalizeRelativeSyncPath(combinedRel);
                    _folderIdsByRelDir[normDir] = id;
                    await WalkFolderRecursiveAsync(id, normDir, ct).ConfigureAwait(false);
                }
                else
                {
                    string normFile = SyncPathGuard.NormalizeRelativeSyncPath(combinedRel);
                    long size = 0;
                    if (item.TryGetProperty("size", out JsonElement sizeEl))
                    {
                        if (sizeEl.ValueKind == JsonValueKind.String) long.TryParse(sizeEl.GetString(), out size);
                        else if (sizeEl.ValueKind == JsonValueKind.Number) size = sizeEl.GetInt64();
                    }

                    string? sha = item.TryGetProperty("sha256Checksum", out JsonElement shaEl) ? shaEl.GetString() : null;
                    DateTime? modTime = item.TryGetProperty("modifiedTime", out JsonElement mtEl) &&
                                        DateTime.TryParse(mtEl.GetString(), out DateTime dt)
                        ? dt.ToUniversalTime()
                        : null;

                    _filesByRelPath[normFile] = new RemoteSyncFileMeta
                    {
                        RelativeSyncPath = normFile,
                        FileSizeBytes = size,
                        Sha256 = sha,
                        RemoteId = id,
                        ModifiedTimeUtc = modTime
                    };
                }
            }
        } while (!string.IsNullOrWhiteSpace(pageToken));
    }

    private async Task<string> EnsureFolderHierarchyAsync(string relDir, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(relDir))
        {
            return _rootFolderId;
        }

        string normDir = SyncPathGuard.NormalizeRelativeSyncPath(relDir);
        if (_folderIdsByRelDir.TryGetValue(normDir, out string? cachedId))
        {
            return cachedId;
        }

        string[] segments = normDir.Split('/');
        string currentParentId = _rootFolderId;
        string currentRel = string.Empty;

        foreach (string seg in segments)
        {
            currentRel = string.IsNullOrEmpty(currentRel) ? seg : $"{currentRel}/{seg}";
            if (_folderIdsByRelDir.TryGetValue(currentRel, out string? existingId))
            {
                currentParentId = existingId;
                continue;
            }

            string url = $"{_apiBaseUrl}/drive/v3/files";
            string payload = JsonSerializer.Serialize(new
            {
                name = seg,
                mimeType = FolderMimeType,
                parents = new[] { currentParentId }
            });

            using HttpResponseMessage resp = await SendWithRetryAsync(async () =>
            {
                HttpRequestMessage req = await CreateAuthRequestAsync(HttpMethod.Post, url, ct).ConfigureAwait(false);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                return req;
            }, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string createdId = doc.RootElement.GetProperty("id").GetString()!;
            _folderIdsByRelDir[currentRel] = createdId;
            currentParentId = createdId;
        }

        return currentParentId;
    }

    private async Task UploadStreamResumableAsync(
        string relativeSyncPath,
        Stream sourceStream,
        long totalLength,
        IProgress<long>? bytesTransferredProgress,
        CancellationToken ct)
    {
        await EnsureListedAsync(ct).ConfigureAwait(false);
        string normRel = SyncPathGuard.NormalizeRelativeSyncPath(relativeSyncPath);
        int lastSlash = normRel.LastIndexOf('/');
        string parentRelDir = lastSlash > 0 ? normRel[..lastSlash] : string.Empty;
        string fileName = lastSlash > 0 ? normRel[(lastSlash + 1)..] : normRel;

        bool isUpdate = _filesByRelPath.TryGetValue(normRel, out RemoteSyncFileMeta? existingMeta) &&
                        !string.IsNullOrWhiteSpace(existingMeta.RemoteId);

        string parentId = await EnsureFolderHierarchyAsync(parentRelDir, ct).ConfigureAwait(false);
        string sessionInitUrl = isUpdate
            ? $"{_apiBaseUrl}/upload/drive/v3/files/{Uri.EscapeDataString(existingMeta!.RemoteId!)}?uploadType=resumable&fields=id,name,size,sha256Checksum"
            : $"{_apiBaseUrl}/upload/drive/v3/files?uploadType=resumable&fields=id,name,size,sha256Checksum";

        string metadataJson = isUpdate
            ? JsonSerializer.Serialize(new { name = fileName })
            : JsonSerializer.Serialize(new { name = fileName, parents = new[] { parentId } });

        HttpMethod initMethod = isUpdate ? HttpMethod.Patch : HttpMethod.Post;
        using HttpResponseMessage initResp = await SendWithRetryAsync(async () =>
        {
            HttpRequestMessage req = await CreateAuthRequestAsync(initMethod, sessionInitUrl, ct).ConfigureAwait(false);
            req.Content = new StringContent(metadataJson, Encoding.UTF8, "application/json");
            req.Headers.Add("X-Upload-Content-Length", totalLength.ToString());
            return req;
        }, ct).ConfigureAwait(false);
        initResp.EnsureSuccessStatusCode();

        Uri sessionUri = initResp.Headers.Location
            ?? throw new InvalidOperationException("Google Drive resumable upload did not return a session Location header.");
        string uploadUrl = sessionUri.IsAbsoluteUri
            ? sessionUri.ToString()
            : $"{_apiBaseUrl}{sessionUri}";

        byte[] chunkBuffer = new byte[Math.Min(UploadChunkBytes, Math.Max(1, (int)Math.Min(totalLength, UploadChunkBytes)))];
        if (totalLength == 0)
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
            req.Content.Headers.ContentLength = 0;
            using HttpResponseMessage emptyResp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            emptyResp.EnsureSuccessStatusCode();
            await RecordUploadedResponseAsync(normRel, emptyResp, ct).ConfigureAwait(false);
            bytesTransferredProgress?.Report(0);
            return;
        }

        long offset = 0;
        while (offset < totalLength)
        {
            ct.ThrowIfCancellationRequested();
            int read = await ReadExactlyUpToAsync(sourceStream, chunkBuffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            long rangeEnd = offset + read - 1;
            using HttpResponseMessage chunkResp = await SendChunkWithRetryAsync(
                uploadUrl,
                chunkBuffer,
                read,
                offset,
                rangeEnd,
                totalLength,
                ct).ConfigureAwait(false);

            offset += read;
            bytesTransferredProgress?.Report(offset);

            if (chunkResp.IsSuccessStatusCode)
            {
                await RecordUploadedResponseAsync(normRel, chunkResp, ct).ConfigureAwait(false);
                break;
            }

            if ((int)chunkResp.StatusCode != 308)
            {
                string err = await chunkResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException($"Drive resumable chunk upload failed ({(int)chunkResp.StatusCode}): {err}");
            }
        }
    }

    private async Task RecordUploadedResponseAsync(string normRel, HttpResponseMessage resp, CancellationToken ct)
    {
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        string? id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
        string? sha = root.TryGetProperty("sha256Checksum", out JsonElement shaEl) ? shaEl.GetString() : null;
        long size = 0;
        if (root.TryGetProperty("size", out JsonElement sizeEl))
        {
            if (sizeEl.ValueKind == JsonValueKind.String) long.TryParse(sizeEl.GetString(), out size);
            else if (sizeEl.ValueKind == JsonValueKind.Number) size = sizeEl.GetInt64();
        }

        if (!string.IsNullOrWhiteSpace(id))
        {
            _filesByRelPath[normRel] = new RemoteSyncFileMeta
            {
                RelativeSyncPath = normRel,
                FileSizeBytes = size,
                Sha256 = sha,
                RemoteId = id,
                ModifiedTimeUtc = DateTime.UtcNow
            };
        }
    }

    private async Task<HttpRequestMessage> CreateAuthRequestAsync(HttpMethod method, string url, CancellationToken ct)
    {
        string token = await _accessTokenProvider(ct).ConfigureAwait(false);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<Task<HttpRequestMessage>> requestFactory,
        CancellationToken ct,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using HttpRequestMessage req = await requestFactory().ConfigureAwait(false);
            HttpResponseMessage resp = await _http.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            if (!IsTransientStatus(resp.StatusCode) || attempt == 3)
            {
                return resp;
            }

            resp.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt)), ct).ConfigureAwait(false);
        }

        using HttpRequestMessage finalReq = await requestFactory().ConfigureAwait(false);
        return await _http.SendAsync(finalReq, completionOption, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendChunkWithRetryAsync(
        string uploadUrl,
        byte[] buffer,
        int count,
        long rangeStart,
        long rangeEnd,
        long totalLength,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ByteArrayContent(buffer, 0, count)
            };
            req.Content.Headers.ContentLength = count;
            req.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {rangeStart}-{rangeEnd}/{totalLength}");

            HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode == 308 || resp.IsSuccessStatusCode || !IsTransientStatus(resp.StatusCode) || attempt == 3)
            {
                return resp;
            }

            resp.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt)), ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Resumable chunk upload failed after retries.");
    }

    private static bool IsTransientStatus(HttpStatusCode code)
        => code is HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static async Task<int> ReadExactlyUpToAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        return totalRead;
    }
}
