using System.Text.Json.Serialization;

namespace BG3ModpackTools.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModConfigBucket
{
    ScriptExtender,
    GameFolder
}

/// <summary>
/// Discovered mod configuration file (Script Extender JSONs, BG3MCM settings/presets, NativeMods configs, etc.)
/// that can be shared or synced between machines alongside a modpack profile.
/// </summary>
public sealed class DiscoveredModConfigFile
{
    public string ConfigKey { get; set; } = string.Empty;
    public ModConfigBucket Bucket { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public bool IsSelectedByDefault { get; set; } = true;
    public string? DefaultSkipReason { get; set; }
}
