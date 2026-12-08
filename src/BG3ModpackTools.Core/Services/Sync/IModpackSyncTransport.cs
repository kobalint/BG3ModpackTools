using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Validates and normalizes relative paths exchanged inside modpack sync manifests and transports.
/// </summary>
public static class SyncPathGuard
{
    public static string NormalizeRelativeSyncPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("Sync relative path cannot be empty.");
        }

        string normalized = relativePath.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.Trim('/');
        if (string.IsNullOrWhiteSpace(normalized) ||
            Path.IsPathRooted(normalized) ||
            normalized.Contains(':'))
        {
            throw new InvalidOperationException($"Unsafe sync relative path rejected: '{relativePath}'.");
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            throw new InvalidOperationException($"Unsafe traversal segment in sync path: '{relativePath}'.");
        }

        return string.Join('/', segments);
    }

    public static string ResolveContainedFullPath(string rootDirectory, string relativeSyncPath)
    {
        string normalizedRel = NormalizeRelativeSyncPath(relativeSyncPath);
        string fullRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = fullRoot + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path escapes sync root directory: '{relativeSyncPath}'.");
        }

        return combined;
    }
}

/// <summary>
/// Unified transport abstraction over local synced folders (Google Drive Desktop / OneDrive / SMB),
/// direct Google Drive REST API v3, and LAN peer HTTP streaming.
/// </summary>
public interface IModpackSyncTransport
{
    string DisplayName { get; }
    bool SupportsPublish { get; }

    Task<ModpackSyncManifest?> ReadManifestAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, RemoteSyncFileMeta>> ListRemoteFilesAsync(CancellationToken cancellationToken = default);

    Task UploadFileAsync(
        string relativeSyncPath,
        string localFilePath,
        string sha256,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default);

    Task UploadBytesAsync(
        string relativeSyncPath,
        byte[] content,
        string sha256,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default);

    Task WriteManifestAsync(ModpackSyncManifest manifest, CancellationToken cancellationToken = default);

    Task DeleteRemoteFileAsync(string relativeSyncPath, CancellationToken cancellationToken = default);

    Task DownloadFileAsync(
        string relativeSyncPath,
        string destinationTempFilePath,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken cancellationToken = default);
}
