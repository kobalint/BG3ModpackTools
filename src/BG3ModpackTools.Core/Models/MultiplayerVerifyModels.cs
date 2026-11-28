using System.Text.Json.Serialization;

namespace BG3ModpackTools.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VerifySeverity
{
    Critical,
    Warning,
    Info,
    Ok
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModCompareStatus
{
    Match,
    HashMismatch,
    OrderMismatch,
    ActiveStateMismatch,
    LocalOnly,
    RemoteOnly
}

/// <summary>
/// Version and integrity metadata for a core BG3 archive (GustavX.pak or Patch*.pak).
/// </summary>
public sealed class CorePakSnapshot
{
    public string FileName { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public string? MetaVersion64 { get; set; }
    public string? MetaVersionString { get; set; }
    public string? MetaMd5 { get; set; }
}

/// <summary>
/// Full hash and metadata record for one .pak inside the Mods folder.
/// </summary>
public sealed class VerifiedModRecord
{
    public string FileName { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? Uuid { get; set; }
    public string? Name { get; set; }
    public string? Folder { get; set; }
    public string? Version64 { get; set; }
    public string? VersionString { get; set; }
    public string? Md5 { get; set; }
    public string? PublishHandle { get; set; }
    public bool HasMetaLsx { get; set; }
    public OverrideKind OverrideKind { get; set; } = OverrideKind.None;
    public List<string> OverrideReasons { get; set; } = new();
    public int? ActiveOrderIndex { get; set; }
    public string? ParseError { get; set; }
}

/// <summary>
/// One active module entry read directly from modsettings.lsx.
/// </summary>
public sealed class ModSettingsOrderRecord
{
    public int OrderIndex { get; set; }
    public string Uuid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Folder { get; set; } = string.Empty;
    public string? Version64 { get; set; }
    public string? Md5 { get; set; }
    public string? PublishHandle { get; set; }
}

/// <summary>
/// Single finding reported by the Whole Game Folder GustavX mismatch verifier.
/// </summary>
public sealed class GameFolderFinding
{
    public VerifySeverity Severity { get; set; }
    public string Category { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;

    [JsonIgnore]
    public string? FullPath { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long TotalSizeBytes { get; set; }
    public string? ContentFingerprint { get; set; }
}

/// <summary>
/// Portable verification snapshot exportable to .json and comparable between two PCs.
/// </summary>
public sealed class VerificationSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string AppVersion { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string MachineName { get; set; } = Environment.MachineName;

    public string? GameExecutableVersion { get; set; }
    public string? GameExecutableSha256 { get; set; }

    public bool ScriptExtenderInstalled { get; set; }
    public string? ScriptExtenderUpdaterVersion { get; set; }
    public string? ScriptExtenderRuntimeVersion { get; set; }
    public string? ScriptExtenderDllSha256 { get; set; }
    public bool? DisableStoryMergeEnabled { get; set; }

    public ModSettingsOrderRecord? ModSettingsCampaignModule { get; set; }
    public List<ModSettingsOrderRecord> ActiveModSettingsOrder { get; set; } = new();

    public CorePakSnapshot? GustavXPak { get; set; }
    public List<CorePakSnapshot> PatchPaks { get; set; } = new();

    public string ModsFolderFingerprint { get; set; } = string.Empty;
    public string ActiveLoadOrderFingerprint { get; set; } = string.Empty;
    public long TotalModsSizeBytes { get; set; }

    public List<VerifiedModRecord> Mods { get; set; } = new();

    public bool GameFolderScanned { get; set; }
    public int GameFolderCriticalCount { get; set; }
    public int GameFolderWarningCount { get; set; }
    public List<GameFolderFinding> GameFolderFindings { get; set; } = new();
}

/// <summary>
/// Environment / system-level comparison row between local PC and peer snapshot.
/// </summary>
public sealed class SystemComparisonItem
{
    public string Label { get; set; } = string.Empty;
    public string LocalValue { get; set; } = string.Empty;
    public string RemoteValue { get; set; } = string.Empty;
    public bool IsMatch { get; set; }
    public VerifySeverity Severity { get; set; }
    public string Notes { get; set; } = string.Empty;
}

/// <summary>
/// Mod-level comparison row between local Mods folder and peer snapshot.
/// </summary>
public sealed class ModComparisonItem
{
    public ModCompareStatus Status { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? Uuid { get; set; }
    public string? LocalFileName { get; set; }
    public string? RemoteFileName { get; set; }
    public string? LocalSha256 { get; set; }
    public string? RemoteSha256 { get; set; }
    public string? LocalVersion { get; set; }
    public string? RemoteVersion { get; set; }
    public int? LocalOrderIndex { get; set; }
    public int? RemoteOrderIndex { get; set; }
    public OverrideKind LocalOverrideKind { get; set; } = OverrideKind.None;
    public OverrideKind RemoteOverrideKind { get; set; } = OverrideKind.None;
    public string Notes { get; set; } = string.Empty;
}

/// <summary>
/// Full cross-computer comparison report between two verification snapshots.
/// </summary>
public sealed class SnapshotComparisonReport
{
    public required VerificationSnapshot LocalSnapshot { get; init; }
    public required VerificationSnapshot RemoteSnapshot { get; init; }
    public bool OverallMatch { get; set; }
    public List<SystemComparisonItem> SystemChecks { get; set; } = new();
    public List<ModComparisonItem> ModDiffs { get; set; } = new();
    public List<string> LocalExtraPatchPaks { get; set; } = new();
    public List<string> RemoteExtraPatchPaks { get; set; } = new();
    public List<string> DifferentContentPatchPaks { get; set; } = new();
    public int MatchedCount { get; set; }
    public int HashMismatchCount { get; set; }
    public int OrderOrActiveMismatchCount { get; set; }
    public int LocalOnlyCount { get; set; }
    public int RemoteOnlyCount { get; set; }
}
