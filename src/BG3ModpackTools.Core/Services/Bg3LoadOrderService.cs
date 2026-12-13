using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services;

/// <summary>
/// Active module short descriptor read from BG3's modsettings.lsx.
/// </summary>
public sealed record ModSettingsEntry(string Uuid, string Name, string Folder, string? Version64);

/// <summary>
/// Primary campaign module metadata read from modsettings.lsx (GustavX, GustavDev, or Gustav).
/// </summary>
public sealed record CampaignModuleInfo(
    string Uuid,
    string Name,
    string Folder,
    string? Version64,
    string? VersionString,
    string? Md5,
    string? PublishHandle);

public sealed record Bg3MmOrderSyncOutcome(
    bool LastExportedWritten,
    bool Bg3MmLastOrderUpdated,
    string? UpdatedLastOrderName);

/// <summary>
/// Reads and writes BG3ModManager load order JSON files and Baldur's Gate 3 modsettings.lsx files.
/// </summary>
public static partial class Bg3LoadOrderService
{
    private const string DefaultModVersion64 = "36028797018963968"; // 1.0.0.0
    private const string Patch8GustavXMd5 = "ef3fcba3f3684b3088ad1f9874d4957c";
    private const string Patch8GustavXVersion64 = "145241946983300916";

    [GeneratedRegex(@"^Patch(?<patch>\d+)(?:_Hot[Ff]ix(?<hf>\d+))?\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchPakRegex();

    private static readonly ConcurrentDictionary<string, (long Size, long Ticks, ModuleMetaSummary? Summary)> LiveCampaignCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] CampaignPriorityUuids =
    {
        "cb555efe-2d9e-131f-8195-a89329d218ea", // GustavX
        "28ac9ce2-2aba-8cda-b3b5-6e922f71b6b8", // GustavDev
        "991c9c7a-fb80-40cb-8f0d-b92d4e80e9b1"  // Gustav
    };

    private static readonly string[] CampaignPriorityFolders =
    {
        "GustavX",
        "GustavDev",
        "Gustav"
    };

    private static readonly HashSet<string> BaseModuleUuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "cb555efe-2d9e-131f-8195-a89329d218ea", // GustavX
        "28ac9ce2-2aba-8cda-b3b5-6e922f71b6b8", // GustavDev
        "991c9c7a-fb80-40cb-8f0d-b92d4e80e9b1", // Gustav
        "b77b6210-ac50-4cb1-a3d5-5702fb9c744c", // Honour (IgnoredMods.json)
        "b77b6210-ac50-4cb1-a3d5-5705fb9c3d4c", // Honour (variant)
        "767d0062-d82c-279c-e16b-dfee7fe94cdd", // HonourX
        "ed539163-bb70-431b-96a7-f5b2eda5376b", // Shared
        "3d0c5ff8-c95d-c907-ff3e-34b204f1c630", // SharedDev
        "9dff4c3b-fda7-43de-a763-ce1383039999", // Engine
        "Game",                                 // Public/Game placeholder in IgnoredMods.json
        "e842840a-2449-588c-b0c4-22122cfce31b", // DiceSet_01
        "b176a0ac-d79f-ed9d-5a87-5c2c80874e10", // DiceSet_02
        "e0a4d990-7b9b-8fa9-d7c6-04017c6cf5b1", // DiceSet_03
        "77a2155f-4b35-4f0c-e7ff-4338f91426a4", // DiceSet_04
        "6efc8f44-cc2a-0273-d4b1-681d3faa411b", // DiceSet_05
        "ee4989eb-aab8-968f-8674-812ea2f4bfd7", // DiceSet_06
        "bf19bab4-4908-ef39-9065-ced469c0f877", // DiceSet_07
        "ee5a55ff-eb38-0b27-c5b0-f358dc306d34", // ModBrowser
        "630daa32-70f8-3da5-41b9-154fe8410236", // MainUI
        "e1ce736b-52e6-e713-e9e7-e6abbb15a198", // CrossplayUI
        "55ef175c-59e3-b44b-3fb2-8f86acc5d550"  // PhotoMode
    };

    private static readonly HashSet<string> BaseModuleFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Gustav",
        "GustavDev",
        "GustavX",
        "Honour",
        "HonourX",
        "Shared",
        "SharedDev",
        "Engine",
        "Game",
        "MainUI",
        "ModBrowser",
        "Crossplay",
        "CrossplayUI",
        "PhotoMode",
        "DiceSet_01",
        "DiceSet_02",
        "DiceSet_03",
        "DiceSet_04",
        "DiceSet_05",
        "DiceSet_06",
        "DiceSet_07"
    };

    public static Bg3LoadOrderFile LoadOrderJson(string jsonPath)
    {
        string text = File.ReadAllText(jsonPath);
        Bg3LoadOrderFile? parsed = JsonSerializer.Deserialize<Bg3LoadOrderFile>(text, JsonOptions);
        return parsed ?? new Bg3LoadOrderFile();
    }

    public static void SaveOrderJson(string jsonPath, IEnumerable<Bg3OrderEntry> entries)
    {
        string? dir = Path.GetDirectoryName(jsonPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        List<Bg3OrderEntry> filtered = entries
            .Where(e => e is not null &&
                        !string.IsNullOrWhiteSpace(e.Uuid) &&
                        Guid.TryParse(e.Uuid.Trim(), out _) &&
                        !IsBaseGameModule(e.Uuid, null))
            .Select(e => new Bg3OrderEntry { Uuid = e.Uuid.Trim(), Name = e.Name ?? string.Empty })
            .ToList();

        var file = new Bg3LoadOrderFile { Order = filtered };
        string json = JsonSerializer.Serialize(file, JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);

        string tmp = jsonPath + ".tmp";
        File.WriteAllBytes(tmp, Utf8NoBom.GetBytes(json));
        File.Move(tmp, jsonPath, overwrite: true);
    }

    public static List<ModSettingsEntry> ReadModSettingsLsx(string lsxPath)
        => ReadModSettingsEntriesInternal(lsxPath, includeBaseGameModules: false)
            .Select(x => x.Entry)
            .ToList();

    /// <summary>
    /// Reads every ModuleShortDesc node from modsettings.lsx including campaign and base-game modules.
    /// </summary>
    public static List<ModSettingsEntry> ReadAllModSettingsEntriesRaw(string lsxPath)
        => ReadModSettingsEntriesInternal(lsxPath, includeBaseGameModules: true)
            .Select(x => x.Entry)
            .ToList();

    /// <summary>
    /// Reads full ModuleShortDesc attributes for active user mods (excluding base-game modules).
    /// </summary>
    public static List<ModSettingsOrderRecord> ReadModSettingsOrderRecords(string lsxPath)
    {
        var items = ReadModSettingsEntriesInternal(lsxPath, includeBaseGameModules: false);
        var records = new List<ModSettingsOrderRecord>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            records.Add(new ModSettingsOrderRecord
            {
                OrderIndex = i + 1,
                Uuid = item.Entry.Uuid,
                Name = item.Entry.Name,
                Folder = item.Entry.Folder,
                Version64 = item.Entry.Version64,
                Md5 = item.Md5,
                PublishHandle = item.PublishHandle
            });
        }

        return records;
    }

    /// <summary>
    /// Reads the campaign module (GustavX / GustavDev / Gustav) currently declared in modsettings.lsx.
    /// </summary>
    public static CampaignModuleInfo? ReadCampaignModule(string lsxPath)
    {
        if (string.IsNullOrWhiteSpace(lsxPath) || !File.Exists(lsxPath))
        {
            return null;
        }

        XDocument doc = XDocument.Load(lsxPath);
        XElement? modsNode = doc.Descendants("node")
            .FirstOrDefault(n => string.Equals((string?)n.Attribute("id"), "Mods", StringComparison.OrdinalIgnoreCase));

        XElement? children = modsNode?.Element("children");
        if (children is null)
        {
            return null;
        }

        List<XElement> moduleNodes = children.Elements("node")
            .Where(n => string.Equals((string?)n.Attribute("id"), "ModuleShortDesc", StringComparison.OrdinalIgnoreCase))
            .ToList();

        XElement? matched = null;
        for (int i = 0; i < CampaignPriorityUuids.Length; i++)
        {
            string targetUuid = CampaignPriorityUuids[i];
            string targetFolder = CampaignPriorityFolders[i];
            matched = moduleNodes.FirstOrDefault(n =>
                string.Equals(GetAttrValue(n, "UUID"), targetUuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(GetAttrValue(n, "Folder"), targetFolder, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                break;
            }
        }

        if (matched is null)
        {
            return null;
        }

        string uuid = GetAttrValue(matched, "UUID") ?? string.Empty;
        string name = GetAttrValue(matched, "Name") ?? string.Empty;
        string folder = GetAttrValue(matched, "Folder") ?? string.Empty;
        string? version64 = GetAttrValue(matched, "Version64");
        string? md5 = GetAttrValue(matched, "MD5");
        string? publishHandle = GetAttrValue(matched, "PublishHandle");

        return new CampaignModuleInfo(
            uuid,
            name,
            folder,
            version64,
            LspkPakReader.FormatVersion64(version64),
            md5,
            publishHandle);
    }

    private static List<(ModSettingsEntry Entry, string? Md5, string? PublishHandle)> ReadModSettingsEntriesInternal(
        string lsxPath,
        bool includeBaseGameModules)
    {
        var result = new List<(ModSettingsEntry Entry, string? Md5, string? PublishHandle)>();
        if (string.IsNullOrWhiteSpace(lsxPath) || !File.Exists(lsxPath))
        {
            return result;
        }

        XDocument doc = XDocument.Load(lsxPath);
        XElement? modsNode = doc.Descendants("node")
            .FirstOrDefault(n => string.Equals((string?)n.Attribute("id"), "Mods", StringComparison.OrdinalIgnoreCase));

        XElement? children = modsNode?.Element("children");
        if (children is null)
        {
            return result;
        }

        foreach (XElement moduleNode in children.Elements("node"))
        {
            if (!string.Equals((string?)moduleNode.Attribute("id"), "ModuleShortDesc", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string uuid = GetAttrValue(moduleNode, "UUID") ?? string.Empty;
            string name = GetAttrValue(moduleNode, "Name") ?? string.Empty;
            string folder = GetAttrValue(moduleNode, "Folder") ?? string.Empty;
            string? version64 = GetAttrValue(moduleNode, "Version64");
            string? md5 = GetAttrValue(moduleNode, "MD5");
            string? publishHandle = GetAttrValue(moduleNode, "PublishHandle");

            if (!includeBaseGameModules && IsBaseGameModule(uuid, folder))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(uuid))
            {
                result.Add((new ModSettingsEntry(uuid, name, folder, version64), md5, publishHandle));
            }
        }

        return result;
    }

    /// <summary>
    /// Updates modsettings.lsx with the supplied ordered mods while clearing ModCrashSanityCheck,
    /// creating a .bak backup, resolving live campaign metadata from Data/, and matching BG3ModManager's
    /// exact XML formatting and UTF-8 (no BOM) in-place write.
    /// </summary>
    public static void WriteModSettingsLsx(
        string lsxPath,
        IEnumerable<ModEntry> orderedMods,
        string? dataFolder = null,
        bool deleteModCrashSanityCheck = true,
        bool syncLauncherPreferences = true)
    {
        GameProcessGuard.EnsureGameNotRunning("updating BG3 modsettings.lsx");

        if (string.IsNullOrWhiteSpace(lsxPath))
        {
            throw new ArgumentException("modsettings.lsx path is empty.", nameof(lsxPath));
        }

        string? dir = Path.GetDirectoryName(lsxPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (deleteModCrashSanityCheck)
        {
            DeleteModCrashSanityCheck(lsxPath);
        }

        XDocument? existingDoc = null;
        if (File.Exists(lsxPath))
        {
            File.Copy(lsxPath, lsxPath + ".bak", overwrite: true);
            try
            {
                existingDoc = XDocument.Load(lsxPath);
            }
            catch
            {
                existingDoc = null;
            }

            FileAttributes attrs = File.GetAttributes(lsxPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(lsxPath, attrs & ~FileAttributes.ReadOnly);
            }
        }

        string formattedXml = GenerateModSettingsXml(orderedMods, existingDoc, dataFolder);
        byte[] bytes = Utf8NoBom.GetBytes(formattedXml);
        using (var fs = new FileStream(lsxPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        if (syncLauncherPreferences)
        {
            SyncLarianLauncherPreferences(lsxPath);
        }
    }

    /// <summary>
    /// Resolves the Baldur's Gate 3 AppData folder (containing PlayerProfiles\) from a modsettings.lsx path.
    /// </summary>
    public static string? ResolveBg3UserDataFolder(string? modSettingsLsxPath)
    {
        if (string.IsNullOrWhiteSpace(modSettingsLsxPath))
        {
            return null;
        }

        try
        {
            string? current = Path.GetDirectoryName(Path.GetFullPath(modSettingsLsxPath));
            for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(current); depth++)
            {
                string? parent = Path.GetDirectoryName(current);
                if (string.Equals(Path.GetFileName(current), "PlayerProfiles", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(parent))
                {
                    return parent;
                }

                if (Directory.Exists(Path.Combine(current, "PlayerProfiles")))
                {
                    return current;
                }

                current = parent;
            }
        }
        catch
        {
            // Non-fatal path resolution guard.
        }

        return null;
    }

    /// <summary>
    /// Deletes BG3's ModCrashSanityCheck folder (identical to BG3ModManager's DeleteModCrashSanityCheck)
    /// so Patch 7/8 does not reset external modsettings.lsx load orders on startup.
    /// </summary>
    public static bool DeleteModCrashSanityCheck(string? modSettingsLsxPath)
    {
        string? bg3UserDir = ResolveBg3UserDataFolder(modSettingsLsxPath);
        if (string.IsNullOrWhiteSpace(bg3UserDir))
        {
            return false;
        }

        string sanityDir = Path.Combine(bg3UserDir, "ModCrashSanityCheck");
        if (!Directory.Exists(sanityDir))
        {
            return false;
        }

        try
        {
            Directory.Delete(sanityDir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Mirrors BG3ModManager's UpdateLauncherPreferencesAsync so Larian's Launcher does not overwrite or warn on modded launches.
    /// </summary>
    public static bool SyncLarianLauncherPreferences(string? modSettingsLsxPath)
    {
        string? bg3UserDir = ResolveBg3UserDataFolder(modSettingsLsxPath);
        if (string.IsNullOrWhiteSpace(bg3UserDir))
        {
            return false;
        }

        try
        {
            string? larianRoot = Path.GetDirectoryName(bg3UserDir);
            if (string.IsNullOrWhiteSpace(larianRoot))
            {
                return false;
            }

            string prefPath = Path.Combine(larianRoot, "Launcher", "Settings", "preferences.json");
            if (!File.Exists(prefPath))
            {
                return false;
            }

            string raw = File.ReadAllText(prefPath);
            if (JsonNode.Parse(raw) is not JsonObject obj)
            {
                return false;
            }

            bool changed = false;
            static bool SetBool(JsonObject root, string key, bool targetValue)
            {
                if (root[key] is JsonValue val && val.TryGetValue<bool>(out bool current) && current == targetValue)
                {
                    return false;
                }

                root[key] = targetValue;
                return true;
            }

            changed |= SetBool(obj, "ModsWarningShown", true);
            changed |= SetBool(obj, "DataWarningShown", true);
            changed |= SetBool(obj, "DisplayFilesValidationMsg", false);
            changed |= SetBool(obj, "DisplayModsDetectedMsg", false);

            if (!changed)
            {
                return false;
            }

            string serialized = obj.ToJsonString(JsonOptions)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\n", "\r\n", StringComparison.Ordinal);

            string tmp = prefPath + ".tmp";
            File.WriteAllBytes(tmp, Utf8NoBom.GetBytes(serialized));
            File.Move(tmp, prefPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detects stray subdirectories inside BG3's Mods/ folder, which cause the game engine to reset modsettings.lsx.
    /// </summary>
    public static List<string> FindModsSubfolders(string? modsFolder)
    {
        if (string.IsNullOrWhiteSpace(modsFolder) || !Directory.Exists(modsFolder))
        {
            return new List<string>();
        }

        try
        {
            return Directory.GetDirectories(modsFolder, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Resolves live campaign module metadata (GustavX / GustavDev / Gustav) directly from the BG3 Data folder.
    /// </summary>
    public static ModuleMetaSummary? ResolveLiveCampaignFromDataFolder(string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder) || !Directory.Exists(dataFolder))
        {
            return null;
        }

        try
        {
            var candidates = new List<(string PakPath, string ModuleFolder, int Tier, int Major, int Minor)>();
            foreach (string pakPath in Directory.GetFiles(dataFolder, "*.pak", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(pakPath);
                Match patchMatch = PatchPakRegex().Match(fileName);
                if (patchMatch.Success)
                {
                    int patch = int.TryParse(patchMatch.Groups["patch"].Value, out int p) ? p : 0;
                    int hf = int.TryParse(patchMatch.Groups["hf"].Value, out int h) ? h : 0;
                    candidates.Add((pakPath, "GustavX", 3, patch, hf));
                }
                else if (fileName.Equals("GustavX.pak", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((pakPath, "GustavX", 2, 0, 0));
                }
                else if (fileName.Equals("GustavDev.pak", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((pakPath, "GustavDev", 1, 0, 0));
                }
                else if (fileName.Equals("Gustav.pak", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((pakPath, "Gustav", 0, 0, 0));
                }
            }

            foreach (var c in candidates
                         .OrderByDescending(x => x.Tier)
                         .ThenByDescending(x => x.Major)
                         .ThenByDescending(x => x.Minor))
            {
                var fi = new FileInfo(c.PakPath);
                if (!fi.Exists)
                {
                    continue;
                }

                string cacheKey = $"{Path.GetFullPath(c.PakPath)}::{c.ModuleFolder}";
                long size = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;

                ModuleMetaSummary? summary;
                if (LiveCampaignCache.TryGetValue(cacheKey, out var cached) &&
                    cached.Size == size &&
                    cached.Ticks == ticks)
                {
                    summary = cached.Summary;
                }
                else
                {
                    summary = LspkPakReader.ReadModuleMetaLsx(c.PakPath, c.ModuleFolder);
                    LiveCampaignCache[cacheKey] = (size, ticks, summary);
                }

                if (summary is not null && !string.IsNullOrWhiteSpace(summary.Uuid))
                {
                    return summary;
                }
            }
        }
        catch
        {
            // Non-fatal fallback to existing modsettings.lsx or built-in defaults.
        }

        return null;
    }

    /// <summary>
    /// Updates BG3ModManager's Orders\LastExported.json and Data\settings.json LastOrder pointer
    /// so opening BG3ModManager reflects the active exported load order instead of a stale/empty preset.
    /// Strictly best-effort: failures updating BG3MM state never block writing modsettings.lsx.
    /// </summary>
    public static Bg3MmOrderSyncOutcome SyncBg3ModManagerActiveOrder(
        string? ordersFolder,
        string? linkedJsonPath,
        IEnumerable<ModEntry> activeOrderedMods,
        bool skipIfBg3MmRunning = true)
    {
        if (string.IsNullOrWhiteSpace(ordersFolder) || !Directory.Exists(ordersFolder))
        {
            return new Bg3MmOrderSyncOutcome(false, false, null);
        }

        bool lastExportedWritten = false;
        bool updatedLastOrder = false;
        string? updatedName = null;

        try
        {
            string fullOrdersDir = Path.GetFullPath(ordersFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var entries = new List<Bg3OrderEntry>();
            var seenUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModEntry mod in activeOrderedMods)
            {
                if (string.IsNullOrWhiteSpace(mod.Uuid))
                {
                    continue;
                }

                string uuid = mod.Uuid.Trim();
                if (!Guid.TryParse(uuid, out _) ||
                    !mod.HasMetaLsx ||
                    mod.EffectiveOverrideKind == OverrideKind.StandaloneOverride ||
                    IsBaseGameModule(uuid, mod.FolderName) ||
                    !seenUuids.Add(uuid))
                {
                    continue;
                }

                entries.Add(new Bg3OrderEntry { Uuid = uuid, Name = mod.DisplayName });
            }

            string lastExportedPath = Path.Combine(fullOrdersDir, "LastExported.json");
            SaveOrderJson(lastExportedPath, entries);
            lastExportedWritten = true;

            string? bg3mmRoot = Path.GetDirectoryName(fullOrdersDir);
            if (!string.IsNullOrWhiteSpace(bg3mmRoot))
            {
                string bg3mmSettingsPath = Path.Combine(bg3mmRoot, "Data", "settings.json");
                bool bg3mmRunning = skipIfBg3MmRunning && Process.GetProcessesByName("BG3ModManager").Length > 0;
                if (File.Exists(bg3mmSettingsPath) && !bg3mmRunning)
                {
                    string desiredLastOrder = "Current";
                    if (!string.IsNullOrWhiteSpace(linkedJsonPath) && File.Exists(linkedJsonPath))
                    {
                        string fullLinked = Path.GetFullPath(linkedJsonPath);
                        string? linkedDir = Path.GetDirectoryName(fullLinked)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string stem = Path.GetFileNameWithoutExtension(fullLinked);
                        if (!string.IsNullOrWhiteSpace(stem) &&
                            string.Equals(linkedDir, fullOrdersDir, StringComparison.OrdinalIgnoreCase))
                        {
                            desiredLastOrder = stem;
                        }
                    }

                    string rawJson = File.ReadAllText(bg3mmSettingsPath);
                    if (JsonNode.Parse(rawJson) is JsonObject rootObj)
                    {
                        rootObj["LastOrder"] = desiredLastOrder;
                        string serialized = rootObj.ToJsonString(JsonOptions)
                            .Replace("\r\n", "\n", StringComparison.Ordinal)
                            .Replace("\n", "\r\n", StringComparison.Ordinal);

                        string tmp = bg3mmSettingsPath + ".tmp";
                        File.WriteAllBytes(tmp, Utf8NoBom.GetBytes(serialized));
                        File.Move(tmp, bg3mmSettingsPath, overwrite: true);

                        updatedLastOrder = true;
                        updatedName = desiredLastOrder;
                    }
                }
            }
        }
        catch
        {
            // Best-effort BG3ModManager sync should never abort load-order updates.
        }

        return new Bg3MmOrderSyncOutcome(lastExportedWritten, updatedLastOrder, updatedName);
    }

    /// <summary>
    /// Generates BG3ModManager-compatible modsettings.lsx XML (UTF-8 declaration, 2-space indent,
    /// single campaign ModuleShortDesc first, active orderable mods following, CRLF line endings).
    /// </summary>
    public static string GenerateModSettingsXml(
        IEnumerable<ModEntry> orderedMods,
        XDocument? existingDoc = null,
        string? dataFolder = null)
    {
        XDocument doc = CreateDefaultModSettingsDocument();
        XElement children = doc.Descendants("node")
            .First(n => string.Equals((string?)n.Attribute("id"), "Mods", StringComparison.OrdinalIgnoreCase))
            .Element("children")!;

        XElement campaignNode = ResolveCampaignModuleElement(existingDoc, dataFolder);
        children.Add(campaignNode);

        var writtenUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModEntry mod in orderedMods)
        {
            if (string.IsNullOrWhiteSpace(mod.Uuid))
            {
                continue;
            }

            string uuid = mod.Uuid.Trim();
            if (!Guid.TryParse(uuid, out _) ||
                !mod.HasMetaLsx ||
                mod.EffectiveOverrideKind == OverrideKind.StandaloneOverride ||
                IsBaseGameModule(uuid, mod.FolderName))
            {
                continue;
            }

            if (!writtenUuids.Add(uuid))
            {
                continue;
            }

            string metaName = !string.IsNullOrWhiteSpace(mod.MetaName) ? mod.MetaName : mod.DisplayName;
            children.Add(BuildModuleShortDescElement(
                folder: !string.IsNullOrWhiteSpace(mod.FolderName) ? mod.FolderName : metaName,
                md5: mod.Md5 ?? string.Empty,
                name: metaName,
                publishHandle: NormalizePublishHandle(mod.PublishHandle),
                uuid: uuid,
                version64: NormalizeVersion64(mod.Version64)));
        }

        // Format identically to BG3ModManager (DivinityModDataLoader.ExportModSettingsToFileAsync):
        // XmlDocument + XmlTextWriter(Indentation = 2, Formatting.Indented) -> UTF-8 without BOM.
        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(doc.ToString(SaveOptions.DisableFormatting));
        if (xmlDoc.FirstChild is XmlDeclaration decl)
        {
            decl.Encoding = "UTF-8";
        }
        else
        {
            xmlDoc.InsertBefore(xmlDoc.CreateXmlDeclaration("1.0", "UTF-8", null), xmlDoc.DocumentElement);
        }

        using var sw = new StringWriter { NewLine = "\r\n" };
        using (var xw = new XmlTextWriter(sw)
        {
            Formatting = Formatting.Indented,
            Indentation = 2
        })
        {
            xmlDoc.WriteTo(xw);
        }

        return sw.ToString()
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);
    }

    public static bool IsBaseGameModule(string? uuid, string? folder)
    {
        return (!string.IsNullOrWhiteSpace(uuid) && BaseModuleUuids.Contains(uuid.Trim())) ||
               (!string.IsNullOrWhiteSpace(folder) && BaseModuleFolders.Contains(folder.Trim()));
    }

    private static XElement ResolveCampaignModuleElement(XDocument? existingDoc, string? dataFolder)
    {
        ModuleMetaSummary? liveCampaign = ResolveLiveCampaignFromDataFolder(dataFolder);
        if (liveCampaign is not null && !string.IsNullOrWhiteSpace(liveCampaign.Uuid))
        {
            string folder = !string.IsNullOrWhiteSpace(liveCampaign.Folder) ? liveCampaign.Folder : "GustavX";
            string name = !string.IsNullOrWhiteSpace(liveCampaign.Name) ? liveCampaign.Name : folder;
            string md5 = liveCampaign.Md5 ?? string.Empty;
            string publishHandle = NormalizePublishHandle(liveCampaign.PublishHandle);
            string version64 = NormalizeVersion64(liveCampaign.Version64, fallback: Patch8GustavXVersion64);
            return BuildModuleShortDescElement(folder, md5, name, publishHandle, liveCampaign.Uuid.Trim(), version64);
        }

        List<XElement> candidates = existingDoc?
            .Descendants("node")
            .Where(n => string.Equals((string?)n.Attribute("id"), "ModuleShortDesc", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new List<XElement>();

        XElement? matched = null;
        for (int i = 0; i < CampaignPriorityUuids.Length; i++)
        {
            string targetUuid = CampaignPriorityUuids[i];
            string targetFolder = CampaignPriorityFolders[i];
            matched = candidates.FirstOrDefault(n =>
                string.Equals(GetAttrValue(n, "UUID"), targetUuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(GetAttrValue(n, "Folder"), targetFolder, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                break;
            }
        }

        if (matched is not null)
        {
            string uuid = GetAttrValue(matched, "UUID") ?? "cb555efe-2d9e-131f-8195-a89329d218ea";
            string folder = GetAttrValue(matched, "Folder") ?? "GustavX";
            string name = GetAttrValue(matched, "Name") ?? folder;
            string md5 = GetAttrValue(matched, "MD5") ?? string.Empty;
            string publishHandle = NormalizePublishHandle(GetAttrValue(matched, "PublishHandle"));
            string version64 = NormalizeVersion64(GetAttrValue(matched, "Version64"), fallback: Patch8GustavXVersion64);

            return BuildModuleShortDescElement(folder, md5, name, publishHandle, uuid, version64);
        }

        return BuildModuleShortDescElement(
            folder: "GustavX",
            md5: Patch8GustavXMd5,
            name: "GustavX",
            publishHandle: "0",
            uuid: "cb555efe-2d9e-131f-8195-a89329d218ea",
            version64: Patch8GustavXVersion64);
    }

    private static string NormalizePublishHandle(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            ulong.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed))
        {
            return parsed.ToString(CultureInfo.InvariantCulture);
        }

        return "0";
    }

    private static string NormalizeVersion64(string? value, string fallback = DefaultModVersion64)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed) && signed != 0)
            {
                return signed.ToString(CultureInfo.InvariantCulture);
            }

            if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong unsigned) && unsigned != 0)
            {
                return unchecked((long)unsigned).ToString(CultureInfo.InvariantCulture);
            }
        }

        return fallback;
    }

    private static string? GetAttrValue(XElement moduleNode, string attributeId)
    {
        return moduleNode.Elements("attribute")
            .FirstOrDefault(a => string.Equals((string?)a.Attribute("id"), attributeId, StringComparison.OrdinalIgnoreCase))
            ?.Attribute("value")?.Value;
    }

    private static XDocument CreateDefaultModSettingsDocument()
    {
        return new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement("save",
                new XElement("version",
                    new XAttribute("major", "4"),
                    new XAttribute("minor", "8"),
                    new XAttribute("revision", "0"),
                    new XAttribute("build", "100")),
                new XElement("region",
                    new XAttribute("id", "ModuleSettings"),
                    new XElement("node",
                        new XAttribute("id", "root"),
                        new XElement("children",
                            new XElement("node",
                                new XAttribute("id", "Mods"),
                                new XElement("children")))))));
    }

    private static XElement BuildModuleShortDescElement(
        string folder,
        string md5,
        string name,
        string publishHandle,
        string uuid,
        string version64)
    {
        return new XElement("node",
            new XAttribute("id", "ModuleShortDesc"),
            new XElement("attribute", new XAttribute("id", "Folder"), new XAttribute("type", "LSString"), new XAttribute("value", folder)),
            new XElement("attribute", new XAttribute("id", "MD5"), new XAttribute("type", "LSString"), new XAttribute("value", md5)),
            new XElement("attribute", new XAttribute("id", "Name"), new XAttribute("type", "LSString"), new XAttribute("value", name)),
            new XElement("attribute", new XAttribute("id", "PublishHandle"), new XAttribute("type", "uint64"), new XAttribute("value", publishHandle)),
            new XElement("attribute", new XAttribute("id", "UUID"), new XAttribute("type", "guid"), new XAttribute("value", uuid)),
            new XElement("attribute", new XAttribute("id", "Version64"), new XAttribute("type", "int64"), new XAttribute("value", version64)));
    }
}
