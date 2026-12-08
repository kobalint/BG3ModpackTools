using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Incremental sync transport backed by any local or cloud-synced directory
/// (Google Drive for Desktop, OneDrive, Dropbox, NAS, or SMB share).
/// </summary>
public sealed class FolderSyncTransport : IModpackSyncTransport
{
    private const int CopyBufferBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string RootFolder { get; }
    public string DisplayName => $"Folder: {RootFolder}";
    public bool SupportsPublish => true;

    public FolderSyncTransport(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder))
        {
            throw new ArgumentException("Sync folder path cannot be empty.", nameof(rootFolder));
        }

        RootFolder = Path.GetFullPath(rootFolder.Trim());
    }

    public static FolderSyncTransport ForProfile(string baseFolder, string profileName)
    {
        string safeName = ProfileExportService.SanitizeFileName(profileName);
        return new FolderSyncTransport(Path.Combine(Path.GetFullPath(baseFolder.Trim()), safeName));
    }

    public async Task<ModpackSyncManifest?> ReadManifestAsync(CancellationToken cancellationToken = default)
    {
        string manifestPath = Path.Combine(RootFolder, ModpackSyncService.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        string json = await ExecuteWithLockRetryAsync(
            () => File.ReadAllTextAsync(manifestPath, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<ModpackSyncManifest>(json, JsonOptions);
    }

    public Task<IReadOnlyDictionary<string, RemoteSyncFileMeta>> ListRemoteFilesAsync(CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, RemoteSyncFileMeta>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(RootFolder))
        {
            return Task.FromResult<IReadOnlyDictionary<string, RemoteSyncFileMeta>>(result);
        }

        foreach (string fullPath in Directory.EnumerateFiles(RootFolder, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = Path.GetFileName(fullPath);
            if (fileName.EndsWith(".bg3tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = SyncPathGuard.NormalizeRelativeSyncPath(Path.GetRelativePath(RootFolder, fullPath));
            var fi = new FileInfo(fullPath);
            result[rel] = new RemoteSyncFileMeta
            {
                RelativeSyncPath = rel,
                FileSizeBytes = fi.Length,
                ModifiedTimeUtc = fi.LastWriteTimeUtc
            };
        }

        return Task.FromResult<IReadOnlyDictionary<string, RemoteSyncFileMeta>>(result);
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
            throw new FileNotFoundException($"Source file not found: {localFilePath}", localFilePath);
        }

        string destPath = SyncPathGuard.ResolveContainedFullPath(RootFolder, relativeSyncPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string tmpPath = destPath + ".bg3tmp";

        try
        {
            await using (var src = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferBytes, useAsync: true))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true))
            {
                await CopyStreamWithProgressAsync(src, dst, bytesTransferredProgress, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteWithLockRetryAsync(() =>
            {
                File.Move(tmpPath, destPath, overwrite: true);
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }
        }
    }

    public async Task UploadBytesAsync(
        string relativeSyncPath,
        byte[] content,
        string sha256,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        string destPath = SyncPathGuard.ResolveContainedFullPath(RootFolder, relativeSyncPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string tmpPath = destPath + ".bg3tmp";

        try
        {
            await File.WriteAllBytesAsync(tmpPath, content, cancellationToken).ConfigureAwait(false);
            bytesTransferredProgress?.Report(content.Length);

            await ExecuteWithLockRetryAsync(() =>
            {
                File.Move(tmpPath, destPath, overwrite: true);
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }
        }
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
        string targetPath = SyncPathGuard.ResolveContainedFullPath(RootFolder, relativeSyncPath);
        if (!File.Exists(targetPath))
        {
            return;
        }

        await ExecuteWithLockRetryAsync(() =>
        {
            File.Delete(targetPath);
            PruneEmptyParents(Path.GetDirectoryName(targetPath), RootFolder);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(
        string relativeSyncPath,
        string destinationTempFilePath,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default)
    {
        string srcPath = SyncPathGuard.ResolveContainedFullPath(RootFolder, relativeSyncPath);
        if (!File.Exists(srcPath))
        {
            throw new FileNotFoundException($"Remote sync file not found: {relativeSyncPath}", srcPath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationTempFilePath)!);
        await ExecuteWithLockRetryAsync(async () =>
        {
            await using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferBytes, useAsync: true);
            await using var dst = new FileStream(destinationTempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true);
            await CopyStreamWithProgressAsync(src, dst, bytesTransferredProgress, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Detects existing Google Drive for Desktop / OneDrive / Dropbox sync roots on this PC.
    /// </summary>
    public static List<string> DetectSuggestedCloudFolders()
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            try
            {
                if (Directory.Exists(candidate))
                {
                    string full = Path.GetFullPath(candidate);
                    if (seen.Add(full))
                    {
                        results.Add(full);
                    }
                }
            }
            catch
            {
            }
        }

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady)
            {
                continue;
            }

            string root = drive.RootDirectory.FullName;
            foreach (string sub in new[] { "My Drive", "Saját meghajtó", "Shared drives", "Megosztott meghajtók" })
            {
                TryAdd(Path.Combine(root, sub));
            }
        }

        string profileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd(Path.Combine(profileDir, "Google Drive", "My Drive"));
        TryAdd(Path.Combine(profileDir, "Google Drive"));
        TryAdd(Environment.GetEnvironmentVariable("OneDriveCommercial"));
        TryAdd(Environment.GetEnvironmentVariable("OneDriveConsumer"));
        TryAdd(Environment.GetEnvironmentVariable("OneDrive"));
        TryAdd(Path.Combine(profileDir, "OneDrive"));

        return results;
    }

    private static async Task CopyStreamWithProgressAsync(
        Stream source,
        Stream destination,
        IProgress<long>? bytesTransferredProgress,
        CancellationToken ct)
    {
        byte[] buffer = new byte[CopyBufferBytes];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            bytesTransferredProgress?.Report(total);
        }
    }

    private static async Task ExecuteWithLockRetryAsync(Func<Task> action, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<T> ExecuteWithLockRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }

        return await action().ConfigureAwait(false);
    }

    private static void PruneEmptyParents(string? dir, string rootFolder)
    {
        string normalizedRoot = Path.GetFullPath(rootFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrWhiteSpace(dir))
        {
            string fullDir = Path.GetFullPath(dir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullDir, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                !fullDir.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (Directory.EnumerateFileSystemEntries(fullDir).Any())
            {
                break;
            }

            Directory.Delete(fullDir);
            dir = Path.GetDirectoryName(fullDir);
        }
    }
}
