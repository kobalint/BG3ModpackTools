using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services.Sync;

namespace BG3ModpackTools.Core.Services;

/// <summary>
/// Discovers, validates, and safely applies BG3 mod configuration files
/// (e.g., Script Extender configs like CombatExtender.json, BG3MCM profiles/settings,
/// ScriptExtenderSettings.json, and bin/NativeMods config files).
/// </summary>
public static class ModConfigService
{
    private const long MaxDefaultConfigFileBytes = 2L * 1024 * 1024;

    private static readonly HashSet<string> AllowedConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".toml", ".ini", ".cfg", ".xml", ".txt", ".yaml", ".yml"
    };

    private static readonly HashSet<string> DefaultExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProgressionBaseline.json",
        "notification_preferences.json",
        "state.json"
    };

    /// <summary>
    /// Resolves the BG3 Script Extender user config folder next to the configured <c>Mods</c> folder
    /// (so both live BG3 installations and isolated unit-test sandboxes resolve deterministically).
    /// </summary>
    public static string ResolveScriptExtenderConfigFolder(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ModsFolder))
        {
            string trimmedMods = Path.GetFullPath(settings.ModsFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? bg3UserRoot = Path.GetDirectoryName(trimmedMods);
            if (!string.IsNullOrWhiteSpace(bg3UserRoot))
            {
                return Path.Combine(bg3UserRoot, "Script Extender");
            }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Larian Studios",
            "Baldur's Gate 3",
            "Script Extender");
    }

    public static List<DiscoveredModConfigFile> DiscoverModConfigFiles(
        AppSettings settings,
        IEnumerable<string>? excludedGameRelativePaths = null)
    {
        var results = new List<DiscoveredModConfigFile>();
        var excludedGameSet = excludedGameRelativePaths is not null
            ? new HashSet<string>(
                excludedGameRelativePaths.Select(p => p.Replace('\\', '/').TrimStart('/')),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string seRoot = ResolveScriptExtenderConfigFolder(settings);
        if (Directory.Exists(seRoot))
        {
            foreach (string fullPath in Directory.EnumerateFiles(seRoot, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsCandidateConfigFile(fullPath))
                {
                    continue;
                }

                string rel = SyncPathGuard.NormalizeRelativeSyncPath(Path.GetRelativePath(seRoot, fullPath));
                long size = new FileInfo(fullPath).Length;
                (bool isDefault, string? skipReason) = ClassifyDefaultSelection(rel, size);

                results.Add(new DiscoveredModConfigFile
                {
                    ConfigKey = $"ScriptExtender/{rel}",
                    Bucket = ModConfigBucket.ScriptExtender,
                    RelativePath = rel,
                    DisplayName = rel,
                    FullPath = fullPath,
                    FileSizeBytes = size,
                    IsSelectedByDefault = isDefault,
                    DefaultSkipReason = skipReason
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.GameFolder) && Directory.Exists(settings.GameFolder))
        {
            string seSettingsPath = Path.Combine(settings.GameFolder, "bin", "ScriptExtenderSettings.json");
            if (File.Exists(seSettingsPath))
            {
                string gameRel = "bin/ScriptExtenderSettings.json";
                if (!excludedGameSet.Contains(gameRel))
                {
                    long size = new FileInfo(seSettingsPath).Length;
                    results.Add(new DiscoveredModConfigFile
                    {
                        ConfigKey = $"Game/{gameRel}",
                        Bucket = ModConfigBucket.GameFolder,
                        RelativePath = gameRel,
                        DisplayName = gameRel,
                        FullPath = seSettingsPath,
                        FileSizeBytes = size,
                        IsSelectedByDefault = true
                    });
                }
            }

            string nativeModsRoot = Path.Combine(settings.GameFolder, "bin", "NativeMods");
            if (Directory.Exists(nativeModsRoot))
            {
                foreach (string fullPath in Directory.EnumerateFiles(nativeModsRoot, "*", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsCandidateConfigFile(fullPath))
                    {
                        continue;
                    }

                    string gameRel = SyncPathGuard.NormalizeRelativeSyncPath(Path.GetRelativePath(settings.GameFolder, fullPath));
                    if (excludedGameSet.Contains(gameRel))
                    {
                        continue;
                    }

                    long size = new FileInfo(fullPath).Length;
                    results.Add(new DiscoveredModConfigFile
                    {
                        ConfigKey = $"Game/{gameRel}",
                        Bucket = ModConfigBucket.GameFolder,
                        RelativePath = gameRel,
                        DisplayName = gameRel,
                        FullPath = fullPath,
                        FileSizeBytes = size,
                        IsSelectedByDefault = true
                    });
                }
            }
        }

        return results
            .OrderByDescending(f => f.IsSelectedByDefault)
            .ThenBy(f => f.Bucket)
            .ThenBy(f => f.ConfigKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string ResolveTargetFullPath(string configKey, AppSettings settings)
    {
        string normalized = SyncPathGuard.NormalizeRelativeSyncPath(configKey);

        if (normalized.StartsWith("ScriptExtender/", StringComparison.OrdinalIgnoreCase))
        {
            string innerRel = normalized["ScriptExtender/".Length..];
            string seRoot = ResolveScriptExtenderConfigFolder(settings);
            return SyncPathGuard.ResolveContainedFullPath(seRoot, innerRel);
        }

        if (normalized.StartsWith("Game/", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(settings.GameFolder))
            {
                throw new InvalidOperationException($"GameFolder is not configured; cannot resolve mod config target '{configKey}'.");
            }

            string innerRel = normalized["Game/".Length..];
            return SyncPathGuard.ResolveContainedFullPath(settings.GameFolder, innerRel);
        }

        throw new InvalidOperationException($"Unsupported mod config target prefix: '{configKey}'.");
    }

    /// <summary>
    /// Installs or updates a single config file at <paramref name="destPath"/>, preserving any differing
    /// pre-existing local file via <see cref="FileTransactionHelper.GenerateUniqueBackupPath"/> (.bg3mpm_orig).
    /// </summary>
    public static (bool Written, string? BackupPath) ApplyConfigFileWithBackup(
        string sourcePath,
        string destPath,
        bool moveSource)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Source config file not found: {sourcePath}", sourcePath);
        }

        string? parentDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string? backupPath = null;
        if (File.Exists(destPath))
        {
            string srcSha = HashService.ComputeFileSha256(sourcePath);
            string dstSha = HashService.ComputeFileSha256(destPath);
            if (string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase))
            {
                if (moveSource && File.Exists(sourcePath))
                {
                    File.Delete(sourcePath);
                }

                return (false, null);
            }

            backupPath = FileTransactionHelper.GenerateUniqueBackupPath(destPath);
            FileTransactionHelper.SafeMoveFile(destPath, backupPath);
        }

        if (moveSource)
        {
            FileTransactionHelper.SafeMoveFile(sourcePath, destPath);
        }
        else
        {
            FileTransactionHelper.SafeCopyFile(sourcePath, destPath, overwrite: true);
        }

        return (true, backupPath);
    }

    private static bool IsCandidateConfigFile(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains(".bg3mpm_orig", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".bg3tmp", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string ext = Path.GetExtension(fileName);
        return AllowedConfigExtensions.Contains(ext);
    }

    private static (bool IsDefault, string? SkipReason) ClassifyDefaultSelection(string relPath, long fileSizeBytes)
    {
        string fileName = Path.GetFileName(relPath);

        if (fileSizeBytes > MaxDefaultConfigFileBytes)
        {
            return (false, "Large cache/baseline (>2 MB)");
        }

        if (DefaultExcludedFileNames.Contains(fileName) ||
            fileName.EndsWith("_state.json", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Runtime / local state");
        }

        return (true, null);
    }
}
