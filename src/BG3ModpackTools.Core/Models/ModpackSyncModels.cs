using System.Text.Json.Serialization;

namespace BG3ModpackTools.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncProviderKind
{
    LocalFolder,
    GoogleDriveApi,
    LanPeer
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncRole
{
    Host,
    Client
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncFileCategory
{
    ModPak,
    TrackedData,
    TrackedGame,
    GeneratedData,
    BinNativeMod,
    ModConfig,
    OrderJson
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncPublishActionKind
{
    UploadNew,
    UploadUpdated,
    Unchanged,
    DeleteRemote
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncPullActionKind
{
    AlreadyActive,
    ReuseFromVault,
    DownloadNew,
    DownloadUpdated,
    ParkRemovedToVault,
    SkipModConfig,
    UpdateLoadOrder
}

/// <summary>
/// Per-profile synchronization preferences and last-synced checkpoint state.
/// </summary>
public sealed class ProfileSyncConfig
{
    public string SyncPackId { get; set; } = Guid.NewGuid().ToString("D");
    public SyncProviderKind Provider { get; set; } = SyncProviderKind.LocalFolder;
    public SyncRole Role { get; set; } = SyncRole.Host;
    public string? LocalSyncFolderPath { get; set; }
    public string? GoogleDriveFolderId { get; set; }
    public string? GoogleDriveFolderName { get; set; }
    public bool AutoPublishOnChange { get; set; }
    public bool IncludeTrackedLooseMods { get; set; } = true;
    public bool IncludeGeneratedFolder { get; set; }
    public HashSet<string> SelectedGeneratedGroupKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IncludeBinMods { get; set; }
    public bool IncludeModConfigs { get; set; }
    public HashSet<string> SelectedModConfigKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ApplyModConfigsOnPull { get; set; } = true;
    public string? LastLanHostAddress { get; set; }
    public int LastSyncedRevision { get; set; }
    public string? LastSyncedManifestHash { get; set; }
    public DateTime? LastSyncedUtc { get; set; }
}

/// <summary>
/// Full metadata for one mod entry included in a published sync manifest so clients can
/// reconstruct library and modsettings.lsx records faithfully.
/// </summary>
public sealed class SyncedModDescriptor
{
    public string ModId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public ModKind Kind { get; set; }
    public OverrideKind OverrideKind { get; set; }
    public string? Uuid { get; set; }
    public string? FolderName { get; set; }
    public string? Author { get; set; }
    public string? Version64 { get; set; }
    public string? VersionString { get; set; }
    public string? Md5 { get; set; }
    public string? PublishHandle { get; set; }
    public bool HasMetaLsx { get; set; }
    public string? PakFileName { get; set; }
    public string? PakSha256 { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public List<string> RelativeFilePaths { get; set; } = new();
}

/// <summary>
/// Content-addressed file entry inside sync_manifest.json.
/// </summary>
public sealed class SyncedFileEntry
{
    public string RelativeSyncPath { get; set; } = string.Empty;
    public SyncFileCategory Category { get; set; }
    public string? ModId { get; set; }
    public string? ModDisplayName { get; set; }
    public string TargetRelativePath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// Portable manifest written last on publish and read first on pull across all sync transports.
/// </summary>
public sealed class ModpackSyncManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string SyncPackId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public int Revision { get; set; }
    public DateTime PublishedAtUtc { get; set; } = DateTime.UtcNow;
    public string HostMachineName { get; set; } = Environment.MachineName;
    public string OrderJsonFileName { get; set; } = string.Empty;
    public List<string> OrderedModUuids { get; set; } = new();
    public List<SyncedModDescriptor> Mods { get; set; } = new();
    public List<SyncedFileEntry> Files { get; set; } = new();
}

/// <summary>
/// Remote file metadata returned by transport directory listings.
/// </summary>
public sealed class RemoteSyncFileMeta
{
    public string RelativeSyncPath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? RemoteId { get; set; }
    public DateTime? ModifiedTimeUtc { get; set; }
}

public sealed class SyncPublishAction
{
    public SyncPublishActionKind Kind { get; set; }
    public string RelativeSyncPath { get; set; } = string.Empty;
    public SyncFileCategory Category { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public sealed class SyncPublishPlan
{
    public required ModpackSyncManifest LocalManifest { get; init; }
    public ModpackSyncManifest? RemoteManifest { get; init; }
    public List<SyncPublishAction> Actions { get; init; } = new();
    public Dictionary<string, string> LocalSourcePaths { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[]? OrderJsonBytes { get; init; }
    public List<string> Warnings { get; init; } = new();

    public int UploadNewCount => Actions.Count(a => a.Kind == SyncPublishActionKind.UploadNew);
    public int UploadUpdatedCount => Actions.Count(a => a.Kind == SyncPublishActionKind.UploadUpdated);
    public int UnchangedCount => Actions.Count(a => a.Kind == SyncPublishActionKind.Unchanged);
    public int DeleteRemoteCount => Actions.Count(a => a.Kind == SyncPublishActionKind.DeleteRemote);
    public long BytesToUpload => Actions
        .Where(a => a.Kind is SyncPublishActionKind.UploadNew or SyncPublishActionKind.UploadUpdated)
        .Sum(a => a.FileSizeBytes);
}

public sealed class SyncPublishResult
{
    public bool Success { get; set; }
    public int NewRevision { get; set; }
    public int UploadedCount { get; set; }
    public int UnchangedCount { get; set; }
    public int DeletedCount { get; set; }
    public long UploadedBytes { get; set; }
    public string ManifestHash { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
    public string? ErrorMessage { get; set; }
}

public sealed class SyncPullAction
{
    public SyncPullActionKind Kind { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string RelativeSyncPath { get; set; } = string.Empty;
    public SyncFileCategory Category { get; set; }
    public string? ModId { get; set; }
    public long FileSizeBytes { get; set; }
    public long TransferBytes { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public sealed class SyncPullPlan
{
    public required ModpackSyncManifest RemoteManifest { get; init; }
    public string? TargetLocalProfileId { get; init; }
    public string TargetProfileName { get; init; } = string.Empty;
    public bool IncludeModConfigs { get; init; } = true;
    public List<SyncPullAction> Actions { get; init; } = new();
    public List<string> ReusedModIds { get; init; } = new();
    public List<ModEntry> ModsToParkToVault { get; init; } = new();
    public List<SyncedFileEntry> DownloadFileEntries { get; init; } = new();
    public List<string> Warnings { get; init; } = new();

    public int ReusedCount => Actions.Count(a => a.Kind is SyncPullActionKind.AlreadyActive or SyncPullActionKind.ReuseFromVault);
    public int DownloadCount => DownloadFileEntries.Count;
    public int ParkToVaultCount => ModsToParkToVault.Count;
    public int ModConfigTotalCount => RemoteManifest.Files.Count(f => f.Category == SyncFileCategory.ModConfig);
    public int ModConfigApplyCount => DownloadFileEntries.Count(f => f.Category == SyncFileCategory.ModConfig);
    public int ModConfigSkippedCount => Actions.Count(a => a.Kind == SyncPullActionKind.SkipModConfig);
    public long BytesToDownload => DownloadFileEntries.Sum(f => f.FileSizeBytes);
}

public sealed class SyncPullResult
{
    public bool Success { get; set; }
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public int Revision { get; set; }
    public int DownloadedFileCount { get; set; }
    public long DownloadedBytes { get; set; }
    public int ReusedModCount { get; set; }
    public int ParkedToVaultCount { get; set; }
    public int AppliedModConfigCount { get; set; }
    public int SkippedModConfigCount { get; set; }
    public List<string> BackedUpOriginalFiles { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Live peer host discovered via LAN UDP broadcast.
/// </summary>
public sealed class LanDiscoveredHost
{
    public string HostId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int TcpPort { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public string SyncPackId { get; set; } = string.Empty;
    public int Revision { get; set; }
    public int ModCount { get; set; }
    public long TotalBytes { get; set; }
    public bool PinRequired { get; set; } = true;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string EndpointDisplay => $"{IpAddress}:{TcpPort}";
}

/// <summary>
/// Fine-grained file transfer progress snapshot for UI progress bars and speed readouts.
/// </summary>
public sealed class SyncProgressInfo
{
    public string Stage { get; set; } = string.Empty;
    public string CurrentFile { get; set; } = string.Empty;
    public int CompletedFiles { get; set; }
    public int TotalFiles { get; set; }
    public long TransferredBytes { get; set; }
    public long TotalBytes { get; set; }
    public double BytesPerSecond { get; set; }
}
