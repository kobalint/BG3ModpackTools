using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services;

/// <summary>
/// Read-only multiplayer diagnostic engine that hashes Mods/ .pak files (SHA-256), audits the entire
/// BG3 installation for GustavX version mismatch causes, exports portable snapshots, and compares two PCs.
/// </summary>
public static partial class MultiplayerVerifyService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public const string OrphanedPatchPakCategory = "OrphanedPatchPak";

    [GeneratedRegex(@"_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex UuidSuffixRegex();

    [GeneratedRegex(@"^Textures(_\d+)?\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex VanillaTexturesPakRegex();

    [GeneratedRegex(@"^VirtualTextures(_\d+)?\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex VanillaVirtualTexturesPakRegex();

    [GeneratedRegex(@"^Patch\d+(_HotFix\d+)?\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex VanillaPatchPakRegex();

    [GeneratedRegex(@"^Patch(?<patch>\d+)(?:_Hot[Ff]ix(?<hf>\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex PatchPakNameRegex();

    private static readonly HashSet<string> VanillaDataPakExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Assets.pak",
        "CrossplayUI.pak",
        "DiceSet01.pak",
        "DiceSet02.pak",
        "DiceSet03.pak",
        "DiceSet04.pak",
        "DiceSet05.pak",
        "DiceSet06.pak",
        "DiceSet07.pak",
        "Effects.pak",
        "Engine.pak",
        "EngineShaders.pak",
        "Game.pak",
        "GamePlatform.pak",
        "Gustav.pak",
        "GustavDev.pak",
        "GustavX.pak",
        "Gustav_NavCloud.pak",
        "Gustav_Textures.pak",
        "Gustav_Video.pak",
        "Honour.pak",
        "Icons.pak",
        "LowTex.pak",
        "Materials.pak",
        "Minimal.pak",
        "Models.pak",
        "PhotoMode.pak",
        "PsoCache.pak",
        "Shared.pak",
        "SharedSoundBanks.pak",
        "SharedSounds.pak"
    };

    private static readonly HashSet<string> BaseGameFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Gustav",
        "GustavDev",
        "GustavX",
        "Shared",
        "SharedDev",
        "Honour",
        "HonourX",
        "Engine",
        "Game",
        "MainUI",
        "ModBrowser",
        "PhotoMode",
        "Crossplay",
        "CrossplayUI",
        "DiceSet_01",
        "DiceSet_02",
        "DiceSet_03",
        "DiceSet_04",
        "DiceSet_05",
        "DiceSet_06",
        "DiceSet_07"
    };

    private static readonly HashSet<string> VanillaGameRootDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "Data",
        "DigitalDeluxe",
        "Launcher",
        "DotNetCore",
        "Redist",
        "_CommonRedist",
        "DirectX",
        "Support"
    };

    private static readonly HashSet<string> KnownDataTopDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mods",
        "Public",
        "Generated",
        "Localization",
        "Editor",
        "Projects",
        "Processed"
    };

    private static readonly HashSet<string> GameDataExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lsf", ".lsx", ".lsj", ".lsb", ".txt", ".json", ".xml", ".loca", ".osi", ".raw", ".div", ".gts", ".gtp"
    };

    public static bool IsVanillaDataPak(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        string name = Path.GetFileName(fileName.Trim());
        return VanillaDataPakExactNames.Contains(name) ||
               VanillaTexturesPakRegex().IsMatch(name) ||
               VanillaVirtualTexturesPakRegex().IsMatch(name) ||
               VanillaPatchPakRegex().IsMatch(name);
    }

    public static async Task<VerificationSnapshot> ScanAsync(
        AppSettings settings,
        PakMetadataCache cache,
        bool forceRehashMods = false,
        bool includeGameFolderAudit = true,
        bool hashPatchPaks = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = new VerificationSnapshot
        {
            AppVersion = typeof(MultiplayerVerifyService).Assembly.GetName().Version?.ToString(3) ?? "1.1.0",
            GeneratedAtUtc = DateTime.UtcNow,
            MachineName = Environment.MachineName
        };

        // 1. Read active modsettings.lsx order & campaign module
        List<ModSettingsOrderRecord> lsxRecords = new();
        if (!string.IsNullOrWhiteSpace(settings.ModSettingsLsxPath) && File.Exists(settings.ModSettingsLsxPath))
        {
            try
            {
                CampaignModuleInfo? camp = Bg3LoadOrderService.ReadCampaignModule(settings.ModSettingsLsxPath);
                if (camp is not null)
                {
                    snapshot.ModSettingsCampaignModule = new ModSettingsOrderRecord
                    {
                        OrderIndex = 0,
                        Uuid = camp.Uuid,
                        Name = camp.Name,
                        Folder = camp.Folder,
                        Version64 = camp.Version64,
                        Md5 = camp.Md5,
                        PublishHandle = camp.PublishHandle
                    };
                }

                lsxRecords = Bg3LoadOrderService.ReadModSettingsOrderRecords(settings.ModSettingsLsxPath);
                snapshot.ActiveModSettingsOrder = lsxRecords;
            }
            catch
            {
                // Handled gracefully during game folder audit.
            }
        }

        // 2. Hash & inspect every .pak in ModsFolder
        var mods = new List<VerifiedModRecord>();
        if (!string.IsNullOrWhiteSpace(settings.ModsFolder) && Directory.Exists(settings.ModsFolder))
        {
            string[] pakFiles = Directory.GetFiles(settings.ModsFolder, "*.pak", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            for (int i = 0; i < pakFiles.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string pakPath = pakFiles[i];
                string pakName = Path.GetFileName(pakPath);
                progress?.Report($"Hashing Mods ({i + 1}/{pakFiles.Length}): {pakName}");

                (PakInfo info, string sha256, _) = await HashService.InspectPakCachedAsync(
                    pakPath,
                    cache,
                    computeHash: true,
                    cancellationToken,
                    forceRefresh: forceRehashMods);

                mods.Add(new VerifiedModRecord
                {
                    FileName = info.FileName,
                    FileSizeBytes = info.FileSizeBytes,
                    Sha256 = sha256,
                    Uuid = info.Uuid,
                    Name = info.Name,
                    Folder = info.Folder,
                    Version64 = info.Version64,
                    VersionString = info.VersionString,
                    Md5 = info.Md5,
                    PublishHandle = info.PublishHandle,
                    HasMetaLsx = info.HasMetaLsx,
                    OverrideKind = info.OverrideKind,
                    OverrideReasons = info.OverrideReasons.ToList(),
                    ParseError = info.ParseError
                });
            }
        }

        // Assign 1-based ActiveOrderIndex from modsettings.lsx to the best matching .pak for each UUID
        AssignActiveOrderIndices(mods, lsxRecords);

        snapshot.Mods = mods;
        snapshot.TotalModsSizeBytes = mods.Sum(m => m.FileSizeBytes);
        snapshot.ModsFolderFingerprint = ComputeModsFingerprint(mods);
        snapshot.ActiveLoadOrderFingerprint = ComputeActiveOrderFingerprint(snapshot.ModSettingsCampaignModule, lsxRecords, mods);

        // 3. Environment & optional Whole Game Folder GustavX audit
        await PopulateEnvironmentAndAuditAsync(
            snapshot,
            settings,
            includeGameFolderAudit,
            hashPatchPaks,
            progress,
            cancellationToken);

        return snapshot;
    }

    public static async Task<VerificationSnapshot> ScanGameFolderOnlyAsync(
        AppSettings settings,
        bool hashPatchPaks = false,
        VerificationSnapshot? existingSnapshot = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        VerificationSnapshot snapshot = existingSnapshot ?? new VerificationSnapshot
        {
            AppVersion = typeof(MultiplayerVerifyService).Assembly.GetName().Version?.ToString(3) ?? "1.1.0",
            MachineName = Environment.MachineName
        };

        snapshot.GeneratedAtUtc = DateTime.UtcNow;

        if (existingSnapshot is null &&
            !string.IsNullOrWhiteSpace(settings.ModSettingsLsxPath) &&
            File.Exists(settings.ModSettingsLsxPath))
        {
            try
            {
                CampaignModuleInfo? camp = Bg3LoadOrderService.ReadCampaignModule(settings.ModSettingsLsxPath);
                if (camp is not null)
                {
                    snapshot.ModSettingsCampaignModule = new ModSettingsOrderRecord
                    {
                        OrderIndex = 0,
                        Uuid = camp.Uuid,
                        Name = camp.Name,
                        Folder = camp.Folder,
                        Version64 = camp.Version64,
                        Md5 = camp.Md5,
                        PublishHandle = camp.PublishHandle
                    };
                }

                snapshot.ActiveModSettingsOrder = Bg3LoadOrderService.ReadModSettingsOrderRecords(settings.ModSettingsLsxPath);
            }
            catch
            {
            }
        }

        await PopulateEnvironmentAndAuditAsync(
            snapshot,
            settings,
            includeGameFolderAudit: true,
            hashPatchPaks: hashPatchPaks,
            progress: progress,
            cancellationToken: cancellationToken);

        return snapshot;
    }

    private static void AssignActiveOrderIndices(
        List<VerifiedModRecord> mods,
        List<ModSettingsOrderRecord> lsxRecords)
    {
        foreach (VerifiedModRecord mod in mods)
        {
            mod.ActiveOrderIndex = null;
        }

        var byUuid = mods
            .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
            .GroupBy(m => m.Uuid!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var assigned = new HashSet<VerifiedModRecord>();
        foreach (ModSettingsOrderRecord entry in lsxRecords)
        {
            if (string.IsNullOrWhiteSpace(entry.Uuid) ||
                !byUuid.TryGetValue(entry.Uuid.Trim(), out List<VerifiedModRecord>? candidates))
            {
                continue;
            }

            VerifiedModRecord? match = candidates
                .Where(c => !assigned.Contains(c))
                .OrderByDescending(c => string.Equals(c.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => ulong.TryParse(c.Version64, out ulong v) ? v : 0UL)
                .FirstOrDefault();

            if (match is not null)
            {
                match.ActiveOrderIndex = entry.OrderIndex;
                assigned.Add(match);
            }
        }
    }

    private static string ComputeModsFingerprint(IReadOnlyList<VerifiedModRecord> mods)
    {
        var pairs = mods
            .OrderBy(m => m.Uuid ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Sha256, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(m => (
                Key: !string.IsNullOrWhiteSpace(m.Uuid) ? m.Uuid.Trim().ToLowerInvariant() : $"file:{m.FileName.ToLowerInvariant()}",
                Sha256: m.Sha256));

        return HashService.ComputeCompositeHash(pairs);
    }

    private static string ComputeActiveOrderFingerprint(
        ModSettingsOrderRecord? campaign,
        IReadOnlyList<ModSettingsOrderRecord> lsxRecords,
        IReadOnlyList<VerifiedModRecord> mods)
    {
        var modByOrder = mods
            .Where(m => m.ActiveOrderIndex.HasValue)
            .ToDictionary(m => m.ActiveOrderIndex!.Value, m => m.Sha256);

        var pairs = new List<(string Key, string Sha256)>();
        if (campaign is not null)
        {
            pairs.Add(("0000:campaign", $"{campaign.Uuid.ToLowerInvariant()}|{campaign.Version64 ?? string.Empty}"));
        }

        foreach (ModSettingsOrderRecord entry in lsxRecords)
        {
            string modSha = modByOrder.TryGetValue(entry.OrderIndex, out string? s) ? s : "MISSING";
            pairs.Add(($"{entry.OrderIndex:D4}:{entry.Uuid.ToLowerInvariant()}", modSha));
        }

        return HashService.ComputeCompositeHash(pairs);
    }

    private static async Task PopulateEnvironmentAndAuditAsync(
        VerificationSnapshot snapshot,
        AppSettings settings,
        bool includeGameFolderAudit,
        bool hashPatchPaks,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        string gameRoot = GameLauncherService.ResolveGameFolder(settings);
        string dataRoot = ResolveDataFolder(settings, gameRoot);
        string binFolder = ScriptExtenderService.ResolveBinFolder(settings);

        // Game executable info
        string? exePath = ResolveExistingExePath(gameRoot, binFolder);
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            FileVersionInfo vi = FileVersionInfo.GetVersionInfo(exePath);
            snapshot.GameExecutableVersion = !string.IsNullOrWhiteSpace(vi.ProductVersion)
                ? vi.ProductVersion.Trim()
                : vi.FileVersion?.Trim();

            if (includeGameFolderAudit)
            {
                progress?.Report($"Hashing {Path.GetFileName(exePath)}...");
                snapshot.GameExecutableSha256 = await HashService.ComputeFileSha256Async(exePath, cancellationToken);
            }
        }

        // Script Extender status & DisableStoryMerge check
        ScriptExtenderStatus seStatus = ScriptExtenderService.GetStatus(settings);
        snapshot.ScriptExtenderInstalled = seStatus.IsInstalled;
        snapshot.ScriptExtenderUpdaterVersion = seStatus.UpdaterVersion;
        snapshot.ScriptExtenderRuntimeVersion = seStatus.RuntimeVersion;
        if (seStatus.IsInstalled && File.Exists(seStatus.DWriteDllPath) && includeGameFolderAudit)
        {
            snapshot.ScriptExtenderDllSha256 = await HashService.ComputeFileSha256Async(seStatus.DWriteDllPath, cancellationToken);
        }

        bool? disableStoryMerge = ReadDisableStoryMerge(binFolder);
        snapshot.DisableStoryMergeEnabled = disableStoryMerge;

        // Core Data\GustavX.pak and Data\Patch*.pak
        snapshot.GustavXPak = null;
        snapshot.PatchPaks = new List<CorePakSnapshot>();

        if (!string.IsNullOrWhiteSpace(dataRoot) && Directory.Exists(dataRoot))
        {
            string gustavXPakPath = Path.Combine(dataRoot, "GustavX.pak");
            if (File.Exists(gustavXPakPath))
            {
                progress?.Report("Inspecting Data\\GustavX.pak...");
                snapshot.GustavXPak = await BuildCorePakSnapshotAsync(
                    gustavXPakPath,
                    moduleFolder: "GustavX",
                    computeHash: includeGameFolderAudit,
                    cancellationToken);
            }

            string[] patchFiles = Directory.GetFiles(dataRoot, "Patch*.pak", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (string pf in patchFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (hashPatchPaks)
                {
                    progress?.Report($"Hashing {Path.GetFileName(pf)}...");
                }

                snapshot.PatchPaks.Add(await BuildCorePakSnapshotAsync(
                    pf,
                    moduleFolder: "GustavX",
                    computeHash: hashPatchPaks,
                    cancellationToken));
            }
        }

        if (!includeGameFolderAudit)
        {
            return;
        }

        snapshot.GameFolderScanned = true;
        var findings = new List<GameFolderFinding>();

        // Audit GameRoot
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot))
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "GameFolderConfig",
                RelativePath = "(GameFolder)",
                Title = "BG3 Game Folder not configured or missing",
                Details = "Set the Baldur's Gate 3 Game Folder in Settings to run a full GustavX game-folder verification."
            });
        }
        else
        {
            progress?.Report("Checking BG3 root directory for extra folders...");
            AuditExtraGameRootFolders(gameRoot, findings, cancellationToken);
        }

        // Audit DataFolder
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "DataFolderConfig",
                RelativePath = "(DataFolder)",
                Title = "BG3 Data Folder not configured or missing",
                Details = "Set the Baldur's Gate 3 Data Folder in Settings to inspect Data\\Mods, Data\\Public, and core PAKs."
            });
        }
        else
        {
            AuditDataFolder(dataRoot, snapshot, findings, progress, cancellationToken);
        }

        // Audit modsettings.lsx GustavX / base modules / override pollution
        AuditModSettingsForGustavX(settings.ModSettingsLsxPath, snapshot, findings);

        // Audit Mods/ for duplicate UUIDs, unlisted merged overrides, and standalone overrides
        AuditModsFolderConflicts(settings.ModsFolder, snapshot.Mods, findings);

        // Audit bin/ loaders, ScriptExtenderSettings.json & NativeMods
        AuditBinFolder(binFolder, seStatus, disableStoryMerge, findings);

        // Sort findings cleanly: Critical -> Warning -> Info -> Ok, with #1 priority checks (OrphanedPatchPak) first
        findings.Sort((a, b) =>
        {
            int sev = a.Severity.CompareTo(b.Severity);
            if (sev != 0) return sev;
            int cat = GetFindingCategoryPriority(a.Category).CompareTo(GetFindingCategoryPriority(b.Category));
            return cat != 0 ? cat : string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
        });

        int crit = findings.Count(f => f.Severity == VerifySeverity.Critical);
        int warn = findings.Count(f => f.Severity == VerifySeverity.Warning);

        if (crit == 0 && warn == 0)
        {
            findings.Insert(0, new GameFolderFinding
            {
                Severity = VerifySeverity.Ok,
                Category = "CleanGameFolder",
                RelativePath = string.IsNullOrWhiteSpace(gameRoot) ? "Data" : Path.GetFileName(gameRoot),
                FullPath = gameRoot,
                Title = "No GustavX mismatch risks detected in Game/Data folders",
                Details = "No loose base-game overrides, Toolkit projects, non-vanilla Data PAKs, duplicate UUIDs, or modsettings.lsx pollution found."
            });
        }

        snapshot.GameFolderFindings = findings;
        snapshot.GameFolderCriticalCount = crit;
        snapshot.GameFolderWarningCount = warn;
    }

    private static void AuditExtraGameRootFolders(
        string gameRoot,
        List<GameFolderFinding> findings,
        CancellationToken ct)
    {
        foreach (string dir in Directory.GetDirectories(gameRoot, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(dir);
            if (VanillaGameRootDirectories.Contains(name))
            {
                continue;
            }

            (int count, long totalBytes, string fp) = SummarizeDirectory(dir, includeFingerprint: false, ct);
            if (count == 0)
            {
                continue;
            }

            bool isToolkitUuidDir = UuidSuffixRegex().IsMatch(name);
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "ExtraGameRootFolder",
                RelativePath = name,
                FullPath = dir,
                Title = isToolkitUuidDir
                    ? $"Mod / Toolkit folder inside BG3 root: {name}"
                    : $"Non-vanilla directory in BG3 root: {name}",
                Details = "Extra directories in the BG3 installation root can indicate Toolkit exports or stray loose mod files that cause version differences between players.",
                FileCount = count,
                TotalSizeBytes = totalBytes,
                ContentFingerprint = fp
            });
        }
    }

    private static void AuditDataFolder(
        string dataRoot,
        VerificationSnapshot snapshot,
        List<GameFolderFinding> findings,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        // 1. Non-vanilla PAKs & GustavX / Patch inventory
        progress?.Report("Auditing Data\\*.pak files...");
        string[] dataPaks = Directory.GetFiles(dataRoot, "*.pak", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool hasGustav = dataPaks.Any(p => string.Equals(Path.GetFileName(p), "Gustav.pak", StringComparison.OrdinalIgnoreCase));
        if (hasGustav && snapshot.GustavXPak is null)
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "GustavXPak",
                RelativePath = "Data\\GustavX.pak",
                FullPath = dataRoot,
                Title = "Data\\GustavX.pak not found",
                Details = "Gustav.pak is present, but GustavX.pak (Patch 8+) is missing. Both multiplayer hosts must run the exact same game patch."
            });
        }
        else if (snapshot.GustavXPak is not null)
        {
            string verPart = !string.IsNullOrWhiteSpace(snapshot.GustavXPak.MetaVersionString)
                ? $"v{snapshot.GustavXPak.MetaVersionString}"
                : "(version unknown)";
            string shaShort = !string.IsNullOrWhiteSpace(snapshot.GustavXPak.Sha256)
                ? snapshot.GustavXPak.Sha256[..Math.Min(12, snapshot.GustavXPak.Sha256.Length)]
                : "not hashed";
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Info,
                Category = "GustavXPak",
                RelativePath = "Data\\GustavX.pak",
                FullPath = Path.Combine(dataRoot, "GustavX.pak"),
                Title = $"Core GustavX.pak {verPart}",
                Details = $"Internal meta Version64={snapshot.GustavXPak.MetaVersion64 ?? "-"}, SHA-256={shaShort}..., {snapshot.PatchPaks.Count} Patch PAK(s) detected.",
                FileCount = 1,
                TotalSizeBytes = snapshot.GustavXPak.FileSizeBytes,
                ContentFingerprint = snapshot.GustavXPak.Sha256
            });
        }

        AuditPatchPaks(dataRoot, snapshot, findings);

        foreach (string pakPath in dataPaks)
        {
            ct.ThrowIfCancellationRequested();
            string fileName = Path.GetFileName(pakPath);
            if (!IsVanillaDataPak(fileName))
            {
                long len = new FileInfo(pakPath).Length;
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = "NonVanillaDataPak",
                    RelativePath = $"Data\\{fileName}",
                    FullPath = pakPath,
                    Title = $"Non-vanilla .pak inside Data\\: {fileName}",
                    Details = "Custom .pak files placed in BG3\\Data\\ load unconditionally and override base modules like GustavX, causing immediate multiplayer version mismatches if the other player lacks this identical file.",
                    FileCount = 1,
                    TotalSizeBytes = len
                });
            }
        }

        // 2. Data\Mods\ subfolders (loose Gustav/Shared overrides or BG3 Toolkit projects!)
        progress?.Report("Auditing Data\\Mods\\ & Data\\Public\\...");
        string dataModsDir = Path.Combine(dataRoot, "Mods");
        if (Directory.Exists(dataModsDir))
        {
            foreach (string sub in Directory.GetDirectories(dataModsDir, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(sub);
                (int count, long totalBytes, string fp) = SummarizeDirectory(sub, includeFingerprint: true, ct);
                if (count == 0)
                {
                    continue;
                }

                bool isBase = BaseGameFolders.Contains(name);
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = isBase ? "BaseGameLooseOverride" : "ToolkitProjectInData",
                    RelativePath = $"Data\\Mods\\{name}",
                    FullPath = sub,
                    Title = isBase
                        ? $"Loose base-game override in Data\\Mods\\{name} ({count} files)"
                        : $"Loose / Toolkit mod folder in Data\\Mods\\{name} ({count} files)",
                    Details = isBase
                        ? $"Unpacked files in Data\\Mods\\{name}\\ directly override {name}.pak (e.g. story/Osiris files). If the other player does not have identical loose files here, BG3 reports a GustavX version mismatch!"
                        : $"Unpacked mod or BG3 Toolkit project inside Data\\Mods\\{name} is loaded directly by the engine (even outside Mods\\) and causes multiplayer/GustavX mismatches.",
                    FileCount = count,
                    TotalSizeBytes = totalBytes,
                    ContentFingerprint = fp
                });
            }
        }

        // 3. Data\Public\ subfolders (loose Public/Gustav, Public/Shared, Public/<Mod>)
        string dataPublicDir = Path.Combine(dataRoot, "Public");
        if (Directory.Exists(dataPublicDir))
        {
            foreach (string sub in Directory.GetDirectories(dataPublicDir, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(sub);
                (int count, long totalBytes, string fp) = SummarizeDirectory(sub, includeFingerprint: true, ct);
                if (count == 0)
                {
                    continue;
                }

                bool isBase = BaseGameFolders.Contains(name);
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = isBase ? "BaseGameLooseOverride" : "ToolkitProjectInData",
                    RelativePath = $"Data\\Public\\{name}",
                    FullPath = sub,
                    Title = isBase
                        ? $"Loose base-game Public override: Data\\Public\\{name} ({count} files)"
                        : $"Loose mod Public folder in Data\\Public\\{name} ({count} files)",
                    Details = isBase
                        ? $"Loose files under Data\\Public\\{name}\\ override vanilla game data globally on this PC and frequently trigger GustavX version mismatches in co-op."
                        : $"Unpacked mod files in Data\\Public\\{name}\\ load directly from Data\\ even if disabled in your load order.",
                    FileCount = count,
                    TotalSizeBytes = totalBytes,
                    ContentFingerprint = fp
                });
            }
        }

        // 4. BG3 Toolkit / Editor / UUID folders & unexpected top-level Data subdirectories
        foreach (string sub in Directory.GetDirectories(dataRoot, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(sub);
            if (name.Equals("Mods", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Generated", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Localization", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (int count, long totalBytes, string fp) = SummarizeDirectory(sub, includeFingerprint: false, ct);
            if (count == 0)
            {
                continue;
            }

            bool isToolkitOrEditor = name.Equals("Editor", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("Projects", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("Processed", StringComparison.OrdinalIgnoreCase) ||
                                     UuidSuffixRegex().IsMatch(name);

            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = isToolkitOrEditor ? "ToolkitProjectInData" : "ExtraDataFolder",
                RelativePath = $"Data\\{name}",
                FullPath = sub,
                Title = isToolkitOrEditor
                    ? $"BG3 Toolkit / Editor folder in Data\\: Data\\{name} ({count} files)"
                    : $"Extra top-level folder in Data\\: Data\\{name} ({count} files)",
                Details = isToolkitOrEditor
                    ? "Modder Toolkit project/cache directories in BG3\\Data\\ can leak editor artifacts into multiplayer checks if both players differ."
                    : "Non-vanilla folder in BG3\\Data\\; verify whether this belongs to an active mod shared by all players.",
                FileCount = count,
                TotalSizeBytes = totalBytes,
                ContentFingerprint = fp
            });
        }

        // 5. Data\Generated\ loose folders
        progress?.Report("Auditing Data\\Generated\\ & Data\\Localization\\...");
        string dataGenDir = Path.Combine(dataRoot, "Generated");
        if (Directory.Exists(dataGenDir))
        {
            string genPublic = Path.Combine(dataGenDir, "Public");
            if (Directory.Exists(genPublic))
            {
                foreach (string sub in Directory.GetDirectories(genPublic, "*", SearchOption.TopDirectoryOnly)
                             .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(sub);
                    (int count, long totalBytes, string fp, bool hasNonTextureData) = InspectGeneratedSubfolder(sub, ct);
                    if (count == 0)
                    {
                        continue;
                    }

                    bool isToolkitUuid = UuidSuffixRegex().IsMatch(name);
                    bool warn = isToolkitUuid || hasNonTextureData;
                    findings.Add(new GameFolderFinding
                    {
                        Severity = warn ? VerifySeverity.Warning : VerifySeverity.Info,
                        Category = "GeneratedLooseFiles",
                        RelativePath = $"Data\\Generated\\Public\\{name}",
                        FullPath = sub,
                        Title = $"Generated loose assets: Data\\Generated\\Public\\{name} ({count} files)",
                        Details = warn
                            ? "Contains Toolkit UUID folder data or non-texture (.lsf/.lsx/.txt) data inside Data\\Generated\\; differences between players can cause mismatches or missing resources."
                            : "Loose texture/virtual-texture assets (usually safe cosmetic mods like makeup/tattoos, though players should keep matching sets).",
                        FileCount = count,
                        TotalSizeBytes = totalBytes,
                        ContentFingerprint = fp
                    });
                }
            }
        }

        // 6. Data\Localization\ loose non-PAK files
        string dataLocDir = Path.Combine(dataRoot, "Localization");
        if (Directory.Exists(dataLocDir))
        {
            var looseLocFiles = new List<FileInfo>();
            foreach (string f in Directory.GetFiles(dataLocDir, "*", SearchOption.TopDirectoryOnly))
            {
                string fn = Path.GetFileName(f);
                if (!fn.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) &&
                    !fn.Equals("language.lsx", StringComparison.OrdinalIgnoreCase))
                {
                    looseLocFiles.Add(new FileInfo(f));
                }
            }

            foreach (string sub in Directory.GetDirectories(dataLocDir, "*", SearchOption.AllDirectories))
            {
                foreach (string f in Directory.GetFiles(sub, "*", SearchOption.TopDirectoryOnly))
                {
                    looseLocFiles.Add(new FileInfo(f));
                }
            }

            if (looseLocFiles.Count > 0)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Warning,
                    Category = "DataLocalizationLoose",
                    RelativePath = "Data\\Localization",
                    FullPath = dataLocDir,
                    Title = $"Loose localization files in Data\\Localization ({looseLocFiles.Count} files)",
                    Details = "Only vanilla *.pak files and language.lsx belong in Data\\Localization\\. Loose localization XML/LOCA files here affect all campaigns.",
                    FileCount = looseLocFiles.Count,
                    TotalSizeBytes = looseLocFiles.Sum(f => f.Length)
                });
            }
        }
    }

    private static void AuditModSettingsForGustavX(
        string? lsxPath,
        VerificationSnapshot snapshot,
        List<GameFolderFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(lsxPath) || !File.Exists(lsxPath))
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "ModSettingsGustavX",
                RelativePath = "modsettings.lsx",
                Title = "modsettings.lsx not found",
                Details = "Configured modsettings.lsx path does not exist; BG3 may fail to load or sync your active mod order."
            });
            return;
        }

        try
        {
            CampaignModuleInfo? camp = Bg3LoadOrderService.ReadCampaignModule(lsxPath);
            if (camp is null)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = "ModSettingsGustavX",
                    RelativePath = "modsettings.lsx",
                    FullPath = lsxPath,
                    Title = "modsettings.lsx is missing the base campaign node (GustavX)",
                    Details = "Re-export modsettings.lsx using BG3 Modpack Tools or BG3MM so the GustavX base entry is restored."
                });
            }
            else if (snapshot.GustavXPak is not null &&
                     !string.Equals(camp.Folder, "GustavX", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(camp.Uuid, "cb555efe-2d9e-131f-8195-a89329d218ea", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = "ModSettingsGustavX",
                    RelativePath = "modsettings.lsx",
                    FullPath = lsxPath,
                    Title = $"modsettings.lsx uses '{camp.Folder}' instead of 'GustavX'",
                    Details = $"Data\\GustavX.pak is present (Patch 8+), but modsettings.lsx references '{camp.Folder}' ({camp.Uuid}). This is a direct cause of GustavX mismatch in co-op."
                });
            }

            List<ModSettingsEntry> allRaw = Bg3LoadOrderService.ReadAllModSettingsEntriesRaw(lsxPath);
            var strayBaseModules = allRaw
                .Where(e => Bg3LoadOrderService.IsBaseGameModule(e.Uuid, e.Folder) &&
                            !string.Equals(e.Folder, "GustavX", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(e.Folder, "GustavDev", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(e.Folder, "Gustav", StringComparison.OrdinalIgnoreCase))
                .Select(e => string.IsNullOrWhiteSpace(e.Folder) ? e.Uuid : e.Folder)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (strayBaseModules.Count > 0)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Warning,
                    Category = "ModSettingsGustavX",
                    RelativePath = "modsettings.lsx",
                    FullPath = lsxPath,
                    Title = $"modsettings.lsx contains stray base module(s): {string.Join(", ", strayBaseModules)}",
                    Details = "Only GustavX should appear as a Larian module in modsettings.lsx."
                });
            }

            // Detect StandaloneOverride PAKs (such as NoIntro) accidentally listed inside modsettings.lsx
            var modByUuid = snapshot.Mods
                .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
                .GroupBy(m => m.Uuid!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (ModSettingsOrderRecord active in snapshot.ActiveModSettingsOrder)
            {
                if (modByUuid.TryGetValue(active.Uuid, out List<VerifiedModRecord>? matches) &&
                    matches.All(m => m.OverrideKind == OverrideKind.StandaloneOverride))
                {
                    findings.Add(new GameFolderFinding
                    {
                        Severity = VerifySeverity.Critical,
                        Category = "ModSettingsGustavX",
                        RelativePath = $"modsettings.lsx ({active.Name})",
                        FullPath = lsxPath,
                        Title = $"Standalone override '{active.Name}' is inside modsettings.lsx",
                        Details = "BG3MM Overrides (like NoIntro) must NOT be written into modsettings.lsx. Re-sync your active profile with v1.0.1+ to clean modsettings.lsx."
                    });
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Critical,
                Category = "ModSettingsGustavX",
                RelativePath = "modsettings.lsx",
                FullPath = lsxPath,
                Title = "Failed to parse modsettings.lsx",
                Details = ex.Message
            });
        }
    }

    private static void AuditModsFolderConflicts(
        string modsFolder,
        IReadOnlyList<VerifiedModRecord> mods,
        List<GameFolderFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(modsFolder))
        {
            return;
        }

        // Duplicate UUIDs across multiple active .pak files
        foreach (IGrouping<string, VerifiedModRecord> grp in mods
                     .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
                     .GroupBy(m => m.Uuid!.Trim(), StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
        {
            string fileList = string.Join(", ", grp.Select(x => x.FileName));
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Critical,
                Category = "DuplicateModUuid",
                RelativePath = $"Mods\\ ({fileList})",
                FullPath = modsFolder,
                Title = $"Duplicate mod UUID in Mods\\ ({grp.Count()} PAKs): {grp.Key}",
                Details = $"Multiple .pak files share the same UUID: {fileList}. Having duplicate/conflicting variants in Mods\\ can load unexpected files and break multiplayer parity.",
                FileCount = grp.Count(),
                TotalSizeBytes = grp.Sum(x => x.FileSizeBytes)
            });
        }

        // Unlisted MergedOverride PAKs sitting in Mods/ even though not enabled in modsettings.lsx
        foreach (VerifiedModRecord mod in mods)
        {
            string fullPath = Path.Combine(modsFolder, mod.FileName);
            if (!mod.ActiveOrderIndex.HasValue && mod.OverrideKind == OverrideKind.MergedOverride)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = "InactiveOverridePak",
                    RelativePath = $"Mods\\{mod.FileName}",
                    FullPath = fullPath,
                    Title = $"Inactive override PAK still in Mods\\: {mod.DisplayOrFileName()}",
                    Details = $"This PAK is NOT enabled in modsettings.lsx, but BG3 still force-loads its base-game override files ({string.Join(", ", mod.OverrideReasons)}). Move it to Vault if not used!",
                    FileCount = 1,
                    TotalSizeBytes = mod.FileSizeBytes
                });
            }
            else if (mod.OverrideKind == OverrideKind.StandaloneOverride)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Info,
                    Category = "StandaloneOverridePak",
                    RelativePath = $"Mods\\{mod.FileName}",
                    FullPath = fullPath,
                    Title = $"Always-loaded Standalone Override in Mods\\: {mod.FileName}",
                    Details = $"Detected base-game override ({string.Join(", ", mod.OverrideReasons)}). Both players should either share this exact override (SHA-256: {ShortHash(mod.Sha256)}) or move it to Vault.",
                    FileCount = 1,
                    TotalSizeBytes = mod.FileSizeBytes,
                    ContentFingerprint = mod.Sha256
                });
            }
        }
    }

    private static void AuditBinFolder(
        string binFolder,
        ScriptExtenderStatus seStatus,
        bool? disableStoryMerge,
        List<GameFolderFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(binFolder) || !Directory.Exists(binFolder))
        {
            return;
        }

        if (seStatus.IsForeignDWriteDll)
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "ScriptExtenderConfig",
                RelativePath = "bin\\DWrite.dll",
                FullPath = seStatus.DWriteDllPath,
                Title = "Non-BG3SE DWrite.dll present in bin\\",
                Details = "A third-party DWrite.dll (e.g. ReShade or DXGI wrapper) was found instead of BG3 Script Extender."
            });
        }
        else if (seStatus.IsInstalled)
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Info,
                Category = "ScriptExtenderConfig",
                RelativePath = "bin\\DWrite.dll",
                FullPath = seStatus.DWriteDllPath,
                Title = $"BG3 Script Extender installed (Runtime {seStatus.RuntimeVersion ?? "?"}, Updater v{seStatus.UpdaterVersion ?? "?"})",
                Details = "Make sure the other player also has BG3 Script Extender installed if your modpack uses SE scripts.",
                FileCount = 1,
                TotalSizeBytes = seStatus.FileSizeBytes ?? 0
            });
        }

        string seSettingsPath = Path.Combine(binFolder, "ScriptExtenderSettings.json");
        if (disableStoryMerge == true)
        {
            findings.Add(new GameFolderFinding
            {
                Severity = VerifySeverity.Warning,
                Category = "ScriptExtenderConfig",
                RelativePath = "bin\\ScriptExtenderSettings.json",
                FullPath = seSettingsPath,
                Title = "Script Extender 'DisableStoryMerge' is enabled (true)",
                Details = "DisableStoryMerge=true alters Osiris story compilation/merging (typically used for modding). Both players should match ScriptExtenderSettings.json or set DisableStoryMerge=false to prevent story/GustavX mismatches.",
                FileCount = 1,
                TotalSizeBytes = File.Exists(seSettingsPath) ? new FileInfo(seSettingsPath).Length : 0
            });
        }

        string nativeModsDir = Path.Combine(binFolder, "NativeMods");
        if (Directory.Exists(nativeModsDir))
        {
            string[] dlls = Directory.GetFiles(nativeModsDir, "*.dll", SearchOption.TopDirectoryOnly);
            if (dlls.Length > 0)
            {
                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Info,
                    Category = "BinModOrLoader",
                    RelativePath = "bin\\NativeMods",
                    FullPath = nativeModsDir,
                    Title = $"NativeMods DLLs present ({dlls.Length} plugin(s))",
                    Details = $"Detected NativeMods plugins: {string.Join(", ", dlls.Select(Path.GetFileName))}. Native DLLs normally run client-side, though version mismatches can still cause issues with gameplay hooks.",
                    FileCount = dlls.Length,
                    TotalSizeBytes = dlls.Sum(p => new FileInfo(p).Length)
                });
            }
        }
    }

    public static SnapshotComparisonReport CompareSnapshots(VerificationSnapshot local, VerificationSnapshot remote)
    {
        var systemChecks = new List<SystemComparisonItem>();

        // 1. Game executable version
        bool exeMatch = string.Equals(local.GameExecutableVersion ?? "-", remote.GameExecutableVersion ?? "-", StringComparison.OrdinalIgnoreCase);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "Game Version (bg3.exe)",
            LocalValue = local.GameExecutableVersion ?? "(Unknown)",
            RemoteValue = remote.GameExecutableVersion ?? "(Unknown)",
            IsMatch = exeMatch,
            Severity = exeMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = exeMatch ? "Matching BG3 executable version" : "Different game patch/build — both players must be on the same BG3 version!"
        });

        // 2. GustavX.pak
        string localGx = FormatCorePakSummary(local.GustavXPak);
        string remoteGx = FormatCorePakSummary(remote.GustavXPak);
        bool gxSizeMatch = local.GustavXPak?.FileSizeBytes == remote.GustavXPak?.FileSizeBytes;
        bool gxVerMatch = string.Equals(local.GustavXPak?.MetaVersion64 ?? "-", remote.GustavXPak?.MetaVersion64 ?? "-", StringComparison.OrdinalIgnoreCase);
        bool gxShaBothPresent = !string.IsNullOrWhiteSpace(local.GustavXPak?.Sha256) && !string.IsNullOrWhiteSpace(remote.GustavXPak?.Sha256);
        bool gxShaMatch = !gxShaBothPresent || string.Equals(local.GustavXPak!.Sha256, remote.GustavXPak!.Sha256, StringComparison.OrdinalIgnoreCase);
        bool gxMatch = gxSizeMatch && gxVerMatch && gxShaMatch;
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "Core Data\\GustavX.pak",
            LocalValue = localGx,
            RemoteValue = remoteGx,
            IsMatch = gxMatch,
            Severity = gxMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = gxMatch
                ? (gxShaBothPresent ? "Byte-identical GustavX.pak SHA-256" : "Matching GustavX.pak size and meta Version64")
                : "GustavX.pak differs between installations! Verify game files via Steam/GOG."
        });

        // 3. Data\Patch*.pak list (#1 cause of GustavX version mismatch!)
        string localPatches = FormatPatchListSummary(local.PatchPaks);
        string remotePatches = FormatPatchListSummary(remote.PatchPaks);
        (List<string> localExtraPatchPaks, List<string> remoteExtraPatchPaks, List<string> diffContentPatchPaks) =
            AnalyzePatchDifferences(local.PatchPaks, remote.PatchPaks);
        bool patchesMatch = localExtraPatchPaks.Count == 0 &&
                            remoteExtraPatchPaks.Count == 0 &&
                            diffContentPatchPaks.Count == 0;
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "Data\\Patch*.pak Hotfixes",
            LocalValue = localPatches,
            RemoteValue = remotePatches,
            IsMatch = patchesMatch,
            Severity = patchesMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = BuildPatchComparisonNote(
                patchesMatch,
                remote.MachineName,
                localExtraPatchPaks,
                remoteExtraPatchPaks,
                diffContentPatchPaks)
        });

        // 4. modsettings.lsx Campaign Node
        string localCamp = FormatCampaignSummary(local.ModSettingsCampaignModule);
        string remoteCamp = FormatCampaignSummary(remote.ModSettingsCampaignModule);
        bool campMatch = string.Equals(local.ModSettingsCampaignModule?.Uuid ?? "-", remote.ModSettingsCampaignModule?.Uuid ?? "-", StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(local.ModSettingsCampaignModule?.Version64 ?? "-", remote.ModSettingsCampaignModule?.Version64 ?? "-", StringComparison.OrdinalIgnoreCase);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "modsettings.lsx Campaign",
            LocalValue = localCamp,
            RemoteValue = remoteCamp,
            IsMatch = campMatch,
            Severity = campMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = campMatch
                ? "Matching campaign node in modsettings.lsx"
                : "modsettings.lsx base campaign node (GustavX vs GustavDev or Version64) differs!"
        });

        // 5. Script Extender & DisableStoryMerge
        string localSe = FormatScriptExtenderSummary(local);
        string remoteSe = FormatScriptExtenderSummary(remote);
        bool seMatch = local.ScriptExtenderInstalled == remote.ScriptExtenderInstalled &&
                       (local.DisableStoryMergeEnabled ?? false) == (remote.DisableStoryMergeEnabled ?? false);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "BG3 Script Extender & Config",
            LocalValue = localSe,
            RemoteValue = remoteSe,
            IsMatch = seMatch,
            Severity = seMatch ? VerifySeverity.Ok : VerifySeverity.Warning,
            Notes = seMatch
                ? "Compatible Script Extender state"
                : "Script Extender installation or DisableStoryMerge setting differs."
        });

        // 6. Mods Folder Fingerprint
        bool modsFpMatch = string.Equals(local.ModsFolderFingerprint, remote.ModsFolderFingerprint, StringComparison.OrdinalIgnoreCase);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "All Mods\\ PAKs (SHA-256)",
            LocalValue = $"{local.Mods.Count} PAKs ({ShortHash(local.ModsFolderFingerprint)})",
            RemoteValue = $"{remote.Mods.Count} PAKs ({ShortHash(remote.ModsFolderFingerprint)})",
            IsMatch = modsFpMatch,
            Severity = modsFpMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = modsFpMatch
                ? "Every single .pak in Mods\\ has the exact same SHA-256 on both PCs!"
                : "Mods\\ folders differ — inspect the Mod Comparison table below."
        });

        // 7. Active Load Order Fingerprint
        bool orderFpMatch = string.Equals(local.ActiveLoadOrderFingerprint, remote.ActiveLoadOrderFingerprint, StringComparison.OrdinalIgnoreCase);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "Active Load Order (modsettings.lsx)",
            LocalValue = $"{local.ActiveModSettingsOrder.Count} active ({ShortHash(local.ActiveLoadOrderFingerprint)})",
            RemoteValue = $"{remote.ActiveModSettingsOrder.Count} active ({ShortHash(remote.ActiveLoadOrderFingerprint)})",
            IsMatch = orderFpMatch,
            Severity = orderFpMatch ? VerifySeverity.Ok : VerifySeverity.Critical,
            Notes = orderFpMatch
                ? "Active mod load order and PAK hashes match 100%!"
                : "Active load order or active mod hashes differ between the two PCs."
        });

        // 8. Whole Game Folder Audit comparison
        string localAuditSummary = local.GameFolderScanned
            ? $"{local.GameFolderCriticalCount} critical, {local.GameFolderWarningCount} warnings"
            : "Not scanned yet";
        string remoteAuditSummary = remote.GameFolderScanned
            ? $"{remote.GameFolderCriticalCount} critical, {remote.GameFolderWarningCount} warnings"
            : "Not scanned in peer snapshot";
        bool auditCleanMatch = local.GameFolderScanned &&
                               local.GameFolderCriticalCount == 0 &&
                               (!remote.GameFolderScanned || remote.GameFolderCriticalCount == 0);
        VerifySeverity auditSev = (local.GameFolderCriticalCount > 0 || remote.GameFolderCriticalCount > 0)
            ? VerifySeverity.Critical
            : ((local.GameFolderWarningCount > 0 || remote.GameFolderWarningCount > 0 || !local.GameFolderScanned || !remote.GameFolderScanned)
                ? VerifySeverity.Warning
                : VerifySeverity.Ok);
        systemChecks.Add(new SystemComparisonItem
        {
            Label = "Game Folder (GustavX Audit)",
            LocalValue = localAuditSummary,
            RemoteValue = remoteAuditSummary,
            IsMatch = auditCleanMatch,
            Severity = auditSev,
            Notes = BuildGameFolderComparisonNote(local, remote)
        });

        // Mod-by-mod matching
        List<ModComparisonItem> modDiffs = MatchAndDiffMods(local.Mods, remote.Mods);

        int matchedCount = modDiffs.Count(m => m.Status == ModCompareStatus.Match);
        int hashMismatch = modDiffs.Count(m => m.Status == ModCompareStatus.HashMismatch);
        int orderOrActive = modDiffs.Count(m => m.Status is ModCompareStatus.OrderMismatch or ModCompareStatus.ActiveStateMismatch);
        int localOnly = modDiffs.Count(m => m.Status == ModCompareStatus.LocalOnly);
        int remoteOnly = modDiffs.Count(m => m.Status == ModCompareStatus.RemoteOnly);

        bool overallMatch = hashMismatch == 0 &&
                            orderOrActive == 0 &&
                            localOnly == 0 &&
                            remoteOnly == 0 &&
                            modsFpMatch &&
                            orderFpMatch &&
                            exeMatch &&
                            gxMatch &&
                            patchesMatch &&
                            campMatch &&
                            local.GameFolderCriticalCount == 0 &&
                            remote.GameFolderCriticalCount == 0;

        // Rank failing SystemChecks first with mismatched Data\Patch*.pak strictly #1
        var orderedSystemChecks = systemChecks
            .Select((item, idx) => (Item: item, OriginalIndex: idx))
            .OrderBy(x => x.Item.IsMatch ? 1 : 0)
            .ThenBy(x => !x.Item.IsMatch && string.Equals(x.Item.Label, "Data\\Patch*.pak Hotfixes", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(x => x.Item.IsMatch ? 0 : (int)x.Item.Severity)
            .ThenBy(x => x.OriginalIndex)
            .Select(x => x.Item)
            .ToList();

        return new SnapshotComparisonReport
        {
            LocalSnapshot = local,
            RemoteSnapshot = remote,
            OverallMatch = overallMatch,
            SystemChecks = orderedSystemChecks,
            ModDiffs = modDiffs,
            LocalExtraPatchPaks = localExtraPatchPaks,
            RemoteExtraPatchPaks = remoteExtraPatchPaks,
            DifferentContentPatchPaks = diffContentPatchPaks,
            MatchedCount = matchedCount,
            HashMismatchCount = hashMismatch,
            OrderOrActiveMismatchCount = orderOrActive,
            LocalOnlyCount = localOnly,
            RemoteOnlyCount = remoteOnly
        };
    }

    private static List<ModComparisonItem> MatchAndDiffMods(
        IReadOnlyList<VerifiedModRecord> localMods,
        IReadOnlyList<VerifiedModRecord> remoteMods)
    {
        var results = new List<ModComparisonItem>();
        var usedLocal = new HashSet<int>();
        var usedRemote = new HashSet<int>();

        // Pass 1: Exact SHA-256 matches (prefer matching Active state or exact filename when duplicates exist)
        for (int li = 0; li < localMods.Count; li++)
        {
            VerifiedModRecord lm = localMods[li];
            if (string.IsNullOrWhiteSpace(lm.Sha256))
            {
                continue;
            }

            int bestRi = -1;
            int bestScore = -1;
            for (int ri = 0; ri < remoteMods.Count; ri++)
            {
                if (usedRemote.Contains(ri))
                {
                    continue;
                }

                VerifiedModRecord rm = remoteMods[ri];
                if (!string.Equals(lm.Sha256, rm.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int score = 0;
                if (lm.ActiveOrderIndex.HasValue == rm.ActiveOrderIndex.HasValue) score += 2;
                if (string.Equals(lm.FileName, rm.FileName, StringComparison.OrdinalIgnoreCase)) score += 1;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestRi = ri;
                }
            }

            if (bestRi >= 0)
            {
                usedLocal.Add(li);
                usedRemote.Add(bestRi);
                VerifiedModRecord rm = remoteMods[bestRi];

                ModCompareStatus status;
                string note;
                if (lm.ActiveOrderIndex.HasValue != rm.ActiveOrderIndex.HasValue)
                {
                    status = ModCompareStatus.ActiveStateMismatch;
                    note = lm.ActiveOrderIndex.HasValue
                        ? $"Identical SHA-256, but ACTIVE (#{lm.ActiveOrderIndex}) locally vs INACTIVE on peer."
                        : $"Identical SHA-256, but INACTIVE locally vs ACTIVE (#{rm.ActiveOrderIndex}) on peer.";
                }
                else if (lm.ActiveOrderIndex != rm.ActiveOrderIndex)
                {
                    status = ModCompareStatus.OrderMismatch;
                    note = $"Identical SHA-256, but load order differs (#{lm.ActiveOrderIndex} vs #{rm.ActiveOrderIndex}).";
                }
                else
                {
                    status = ModCompareStatus.Match;
                    note = string.Equals(lm.FileName, rm.FileName, StringComparison.OrdinalIgnoreCase)
                        ? "Exact SHA-256 match"
                        : $"Exact SHA-256 match (filename differs: '{lm.FileName}' vs '{rm.FileName}')";
                }

                results.Add(BuildModComparisonItem(status, lm, rm, note));
            }
        }

        // Pass 2: Pair remaining mods by UUID -> HashMismatch
        for (int li = 0; li < localMods.Count; li++)
        {
            if (usedLocal.Contains(li)) continue;
            VerifiedModRecord lm = localMods[li];
            if (string.IsNullOrWhiteSpace(lm.Uuid)) continue;

            int bestRi = -1;
            for (int ri = 0; ri < remoteMods.Count; ri++)
            {
                if (usedRemote.Contains(ri)) continue;
                VerifiedModRecord rm = remoteMods[ri];
                if (!string.IsNullOrWhiteSpace(rm.Uuid) &&
                    string.Equals(lm.Uuid.Trim(), rm.Uuid.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    bestRi = ri;
                    if (string.Equals(lm.FileName, rm.FileName, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }

            if (bestRi >= 0)
            {
                usedLocal.Add(li);
                usedRemote.Add(bestRi);
                VerifiedModRecord rm = remoteMods[bestRi];
                results.Add(BuildModComparisonItem(
                    ModCompareStatus.HashMismatch,
                    lm,
                    rm,
                    $"SHA-256 MISMATCH ({ShortHash(lm.Sha256)} vs {ShortHash(rm.Sha256)})! Re-send the exact same .pak file."));
            }
        }

        // Pass 3: Pair remaining mods by FileName -> HashMismatch (handles loose override PAKs lacking UUID)
        for (int li = 0; li < localMods.Count; li++)
        {
            if (usedLocal.Contains(li)) continue;
            VerifiedModRecord lm = localMods[li];

            int bestRi = -1;
            for (int ri = 0; ri < remoteMods.Count; ri++)
            {
                if (usedRemote.Contains(ri)) continue;
                if (string.Equals(lm.FileName, remoteMods[ri].FileName, StringComparison.OrdinalIgnoreCase))
                {
                    bestRi = ri;
                    break;
                }
            }

            if (bestRi >= 0)
            {
                usedLocal.Add(li);
                usedRemote.Add(bestRi);
                VerifiedModRecord rm = remoteMods[bestRi];
                results.Add(BuildModComparisonItem(
                    ModCompareStatus.HashMismatch,
                    lm,
                    rm,
                    $"Same filename '{lm.FileName}' but SHA-256 differs ({ShortHash(lm.Sha256)} vs {ShortHash(rm.Sha256)})!"));
            }
        }

        // Pass 4: Leftover LocalOnly / RemoteOnly
        for (int li = 0; li < localMods.Count; li++)
        {
            if (usedLocal.Contains(li)) continue;
            VerifiedModRecord lm = localMods[li];
            string note = lm.ActiveOrderIndex.HasValue
                ? $"Only on local PC (active at #{lm.ActiveOrderIndex})."
                : (lm.OverrideKind != OverrideKind.None
                    ? "Only on local PC (Override PAK — loads even if inactive!)."
                    : "Only on local PC (inactive).");
            results.Add(BuildModComparisonItem(ModCompareStatus.LocalOnly, lm, null, note));
        }

        for (int ri = 0; ri < remoteMods.Count; ri++)
        {
            if (usedRemote.Contains(ri)) continue;
            VerifiedModRecord rm = remoteMods[ri];
            string note = rm.ActiveOrderIndex.HasValue
                ? $"Only on peer PC (active at #{rm.ActiveOrderIndex})."
                : (rm.OverrideKind != OverrideKind.None
                    ? "Only on peer PC (Override PAK — loads even if inactive!)."
                    : "Only on peer PC (inactive).");
            results.Add(BuildModComparisonItem(ModCompareStatus.RemoteOnly, null, rm, note));
        }

        return results
            .OrderBy(r => GetCompareSortPriority(r.Status))
            .ThenBy(r => r.LocalOrderIndex ?? r.RemoteOrderIndex ?? int.MaxValue)
            .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ModComparisonItem BuildModComparisonItem(
        ModCompareStatus status,
        VerifiedModRecord? local,
        VerifiedModRecord? remote,
        string notes)
    {
        return new ModComparisonItem
        {
            Status = status,
            DisplayName = local?.DisplayOrFileName() ?? remote?.DisplayOrFileName() ?? "(Unknown)",
            Uuid = !string.IsNullOrWhiteSpace(local?.Uuid) ? local!.Uuid : remote?.Uuid,
            LocalFileName = local?.FileName,
            RemoteFileName = remote?.FileName,
            LocalSha256 = local?.Sha256,
            RemoteSha256 = remote?.Sha256,
            LocalVersion = local?.VersionString,
            RemoteVersion = remote?.VersionString,
            LocalOrderIndex = local?.ActiveOrderIndex,
            RemoteOrderIndex = remote?.ActiveOrderIndex,
            LocalOverrideKind = local?.OverrideKind ?? OverrideKind.None,
            RemoteOverrideKind = remote?.OverrideKind ?? OverrideKind.None,
            Notes = notes
        };
    }

    private static int GetCompareSortPriority(ModCompareStatus status) => status switch
    {
        ModCompareStatus.HashMismatch => 0,
        ModCompareStatus.ActiveStateMismatch => 1,
        ModCompareStatus.OrderMismatch => 2,
        ModCompareStatus.LocalOnly => 3,
        ModCompareStatus.RemoteOnly => 4,
        _ => 5
    };

    public static void SaveSnapshotJson(string jsonPath, VerificationSnapshot snapshot)
    {
        string? dir = Path.GetDirectoryName(jsonPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(snapshot, SnapshotJsonOptions);
        string tmp = jsonPath + ".tmp";
        File.WriteAllBytes(tmp, Utf8NoBom.GetBytes(json));
        File.Move(tmp, jsonPath, overwrite: true);
    }

    public static VerificationSnapshot LoadSnapshotJson(string jsonPath)
    {
        if (!File.Exists(jsonPath))
        {
            throw new FileNotFoundException($"Verification snapshot file not found: {jsonPath}", jsonPath);
        }

        string json = File.ReadAllText(jsonPath, Encoding.UTF8);
        VerificationSnapshot? snapshot = JsonSerializer.Deserialize<VerificationSnapshot>(json, SnapshotJsonOptions);
        if (snapshot is null || snapshot.SchemaVersion < 1 || string.IsNullOrWhiteSpace(snapshot.ModsFolderFingerprint))
        {
            throw new InvalidDataException("Selected JSON file is not a valid BG3 Modpack Tools verification snapshot.");
        }

        return snapshot;
    }

    public static bool IsVerificationSnapshotJson(string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath))
        {
            return false;
        }

        try
        {
            using FileStream fs = new(jsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using JsonDocument doc = JsonDocument.Parse(fs);
            JsonElement root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("ModsFolderFingerprint", out _) &&
                   root.TryGetProperty("SchemaVersion", out _) &&
                   root.TryGetProperty("Mods", out JsonElement modsEl) &&
                   modsEl.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildClipboardReport(
        VerificationSnapshot local,
        SnapshotComparisonReport? comparison = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== BG3 Modpack Tools Verification Report (v{local.AppVersion}) ===");
        sb.AppendLine($"Machine: {local.MachineName}  |  Generated (UTC): {local.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Game Version: {local.GameExecutableVersion ?? "(Unknown)"}");
        sb.AppendLine($"GustavX.pak: {FormatCorePakSummary(local.GustavXPak)}");
        sb.AppendLine($"Patch PAKs: {FormatPatchListSummary(local.PatchPaks)}");
        sb.AppendLine($"modsettings.lsx Campaign: {FormatCampaignSummary(local.ModSettingsCampaignModule)}");
        sb.AppendLine($"Script Extender: {FormatScriptExtenderSummary(local)}");
        sb.AppendLine($"Mods Folder Fingerprint: {local.ModsFolderFingerprint} ({local.Mods.Count} PAKs)");
        sb.AppendLine($"Active Order Fingerprint: {local.ActiveLoadOrderFingerprint} ({local.ActiveModSettingsOrder.Count} active)");

        List<GameFolderFinding> localOrphanPatches = local.GameFolderFindings
            .Where(f => string.Equals(f.Category, OrphanedPatchPakCategory, StringComparison.OrdinalIgnoreCase) &&
                        f.Severity is VerifySeverity.Critical or VerifySeverity.Warning)
            .ToList();
        bool hasPatchMismatch = comparison is not null &&
            (comparison.LocalExtraPatchPaks.Count > 0 ||
             comparison.RemoteExtraPatchPaks.Count > 0 ||
             comparison.DifferentContentPatchPaks.Count > 0);
        if (localOrphanPatches.Count > 0 || hasPatchMismatch)
        {
            sb.AppendLine();
            sb.AppendLine("!!! #1 PRIORITY — ORPHANED / MISMATCHED Data\\Patch*.pak (PRIMARY GUSTAVX CAUSE) !!!");
            sb.AppendLine("Note: Steam/GOG Verify & Repair does NOT delete extra/leftover Patch*.pak files.");
            foreach (GameFolderFinding f in localOrphanPatches)
            {
                sb.AppendLine($"  [LOCAL {f.Severity}] {f.RelativePath}: {f.Title}");
            }

            if (comparison is not null)
            {
                if (comparison.LocalExtraPatchPaks.Count > 0)
                {
                    sb.AppendLine($"  [EXTRA ON THIS PC] {string.Join(", ", comparison.LocalExtraPatchPaks)}");
                }

                if (comparison.RemoteExtraPatchPaks.Count > 0)
                {
                    sb.AppendLine($"  [EXTRA ON PEER] {string.Join(", ", comparison.RemoteExtraPatchPaks)}");
                }

                if (comparison.DifferentContentPatchPaks.Count > 0)
                {
                    sb.AppendLine($"  [DIFF CONTENT] {string.Join(", ", comparison.DifferentContentPatchPaks)}");
                }
            }
        }

        if (local.GameFolderScanned)
        {
            sb.AppendLine($"Game Folder (GustavX) Audit: {local.GameFolderCriticalCount} Critical, {local.GameFolderWarningCount} Warning");
            foreach (GameFolderFinding f in local.GameFolderFindings.Where(f => f.Severity is VerifySeverity.Critical or VerifySeverity.Warning))
            {
                sb.AppendLine($"  [{f.Severity}] {f.RelativePath}: {f.Title}");
            }
        }

        if (comparison is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"=== Comparison vs '{comparison.RemoteSnapshot.MachineName}' ({comparison.RemoteSnapshot.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss} UTC) ===");
            sb.AppendLine($"Overall Match: {(comparison.OverallMatch ? "YES" : "NO")}");
            sb.AppendLine($"Summary: {comparison.MatchedCount} Match | {comparison.HashMismatchCount} Hash Mismatch | {comparison.OrderOrActiveMismatchCount} Order/Active Diff | {comparison.LocalOnlyCount} Local Only | {comparison.RemoteOnlyCount} Peer Only");
            foreach (SystemComparisonItem sc in comparison.SystemChecks.Where(c => !c.IsMatch))
            {
                sb.AppendLine($"  [SYS {sc.Severity}] {sc.Label}: Local='{sc.LocalValue}' vs Peer='{sc.RemoteValue}'");
            }

            foreach (ModComparisonItem md in comparison.ModDiffs.Where(m => m.Status != ModCompareStatus.Match))
            {
                sb.AppendLine($"  [MOD {md.Status}] {md.DisplayName} ({md.Uuid ?? "-"}): {md.Notes}");
            }
        }

        return sb.ToString();
    }

    public static string ShortHash(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return "-";
        }

        return sha256.Length > 12 ? sha256[..12] : sha256;
    }

    private static string ResolveDataFolder(AppSettings settings, string gameRoot)
    {
        if (!string.IsNullOrWhiteSpace(settings.DataFolder) && Directory.Exists(settings.DataFolder))
        {
            return settings.DataFolder.Trim();
        }

        return string.IsNullOrWhiteSpace(gameRoot) ? string.Empty : Path.Combine(gameRoot, "Data");
    }

    private static string? ResolveExistingExePath(string gameRoot, string binFolder)
    {
        string[] candidates =
        {
            string.IsNullOrWhiteSpace(binFolder) ? string.Empty : Path.Combine(binFolder, "bg3.exe"),
            string.IsNullOrWhiteSpace(binFolder) ? string.Empty : Path.Combine(binFolder, "bg3_dx11.exe"),
            string.IsNullOrWhiteSpace(gameRoot) ? string.Empty : Path.Combine(gameRoot, "bg3.exe"),
            string.IsNullOrWhiteSpace(gameRoot) ? string.Empty : Path.Combine(gameRoot, "bg3_dx11.exe")
        };

        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
    }

    private static bool? ReadDisableStoryMerge(string binFolder)
    {
        if (string.IsNullOrWhiteSpace(binFolder))
        {
            return null;
        }

        string path = Path.Combine(binFolder, "ScriptExtenderSettings.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using JsonDocument doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("DisableStoryMerge", out JsonElement val))
            {
                return val.ValueKind == JsonValueKind.True
                    ? true
                    : (val.ValueKind == JsonValueKind.False ? false : null);
            }
        }
        catch
        {
        }

        return null;
    }

    private static async Task<CorePakSnapshot> BuildCorePakSnapshotAsync(
        string pakPath,
        string moduleFolder,
        bool computeHash,
        CancellationToken ct)
    {
        var fi = new FileInfo(pakPath);
        ModuleMetaSummary? meta = LspkPakReader.ReadModuleMetaLsx(pakPath, moduleFolder);
        string? sha = computeHash ? await HashService.ComputeFileSha256Async(pakPath, ct) : null;

        return new CorePakSnapshot
        {
            FileName = fi.Name,
            FileSizeBytes = fi.Length,
            Sha256 = sha,
            LastWriteTimeUtc = fi.LastWriteTimeUtc,
            MetaVersion64 = meta?.Version64,
            MetaVersionString = meta?.VersionString,
            MetaMd5 = meta?.Md5
        };
    }

    private static (int FileCount, long TotalBytes, string Fingerprint) SummarizeDirectory(
        string dirPath,
        bool includeFingerprint,
        CancellationToken ct)
    {
        int count = 0;
        long totalBytes = 0;
        var fpItems = includeFingerprint ? new List<(string Key, string Sha256)>() : null;

        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(file);
                count++;
                totalBytes += fi.Length;

                if (fpItems is not null)
                {
                    string rel = Path.GetRelativePath(dirPath, file).Replace('\\', '/');
                    fpItems.Add((rel, fi.Length.ToString()));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        string fp = fpItems is { Count: > 0 } ? HashService.ComputeCompositeHash(fpItems) : string.Empty;
        return (count, totalBytes, fp);
    }

    private static (int FileCount, long TotalBytes, string Fingerprint, bool HasNonTextureData) InspectGeneratedSubfolder(
        string dirPath,
        CancellationToken ct)
    {
        int count = 0;
        long totalBytes = 0;
        bool hasNonTexture = false;
        var fpItems = new List<(string Key, string Sha256)>();

        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(file);
                count++;
                totalBytes += fi.Length;

                string ext = Path.GetExtension(file);
                if (GameDataExtensionSet.Contains(ext))
                {
                    hasNonTexture = true;
                }

                string rel = Path.GetRelativePath(dirPath, file).Replace('\\', '/');
                fpItems.Add((rel, fi.Length.ToString()));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        string fp = fpItems.Count > 0 ? HashService.ComputeCompositeHash(fpItems) : string.Empty;
        return (count, totalBytes, fp, hasNonTexture);
    }

    private static string FormatCorePakSummary(CorePakSnapshot? pak)
    {
        if (pak is null)
        {
            return "(Missing)";
        }

        string ver = !string.IsNullOrWhiteSpace(pak.MetaVersionString) ? $"v{pak.MetaVersionString}" : "-";
        string sha = !string.IsNullOrWhiteSpace(pak.Sha256) ? $", {ShortHash(pak.Sha256)}" : string.Empty;
        return $"{pak.FileName} ({ver}, {FormatBytes(pak.FileSizeBytes)}{sha})";
    }

    private static string FormatPatchListSummary(IReadOnlyList<CorePakSnapshot> patches)
    {
        if (patches.Count == 0)
        {
            return "(None)";
        }

        return string.Join(", ", patches.Select(p =>
            !string.IsNullOrWhiteSpace(p.Sha256)
                ? $"{p.FileName} [{ShortHash(p.Sha256)}]"
                : $"{p.FileName} ({FormatBytes(p.FileSizeBytes)})"));
    }

    private static int GetFindingCategoryPriority(string? category) => category switch
    {
        OrphanedPatchPakCategory => 0,
        "NonVanillaDataPak" => 1,
        "ModSettingsGustavX" => 2,
        "BaseGameLooseOverride" => 3,
        "DuplicateModUuid" => 4,
        "InactiveOverridePak" => 5,
        "ToolkitProjectInData" => 6,
        _ => 10
    };

    /// <summary>
    /// Detects orphaned, older-patch, or stale-timestamp Data\Patch*.pak hotfix archives that
    /// Steam/GOG Verify &amp; Repair leaves behind and BG3 loads on top of GustavX.pak.
    /// </summary>
    private static void AuditPatchPaks(
        string dataRoot,
        VerificationSnapshot snapshot,
        List<GameFolderFinding> findings)
    {
        if (snapshot.PatchPaks.Count == 0)
        {
            return;
        }

        var parsed = new List<(CorePakSnapshot Pak, int? PatchNum, int? HotfixNum)>(snapshot.PatchPaks.Count);
        int maxPatchNum = 0;

        foreach (CorePakSnapshot pak in snapshot.PatchPaks)
        {
            Match m = PatchPakNameRegex().Match(pak.FileName);
            int? patchNum = m.Success && int.TryParse(m.Groups["patch"].Value, out int pn) ? pn : null;
            int? hotfixNum = m.Success && m.Groups["hf"].Success && int.TryParse(m.Groups["hf"].Value, out int hn) ? hn : null;
            if (patchNum.HasValue && patchNum.Value > maxPatchNum)
            {
                maxPatchNum = patchNum.Value;
            }

            parsed.Add((pak, patchNum, hotfixNum));
        }

        int effectivePatchFloor = maxPatchNum;
        if (!string.IsNullOrWhiteSpace(snapshot.GustavXPak?.MetaVersionString))
        {
            string[] parts = snapshot.GustavXPak.MetaVersionString.Split('.');
            if (parts.Length >= 2 &&
                parts[0] == "4" &&
                int.TryParse(parts[1], out int gustavPatchMinor) &&
                gustavPatchMinor is >= 1 and <= 20)
            {
                effectivePatchFloor = Math.Max(effectivePatchFloor, gustavPatchMinor);
            }
        }

        DateTime? gustavXTimeUtc = snapshot.GustavXPak is not null &&
                                   snapshot.GustavXPak.LastWriteTimeUtc > DateTime.MinValue
            ? snapshot.GustavXPak.LastWriteTimeUtc
            : null;

        var sortedHotfixByPatch = parsed
            .Where(x => x.PatchNum.HasValue && x.HotfixNum.HasValue)
            .GroupBy(x => x.PatchNum!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.HotfixNum!.Value).Distinct().OrderBy(v => v).ToList());

        foreach ((CorePakSnapshot p, int? patchNum, int? hotfixNum) in parsed)
        {
            string fullPath = Path.Combine(dataRoot, p.FileName);
            string relPath = $"Data\\{p.FileName}";
            string sizeLabel = FormatBytes(p.FileSizeBytes);

            bool isEmpty = p.FileSizeBytes <= 0;
            bool isOlderMajorPatch = patchNum.HasValue && effectivePatchFloor > 0 && patchNum.Value < effectivePatchFloor;
            bool isStaleTimestamp = gustavXTimeUtc.HasValue &&
                                    p.LastWriteTimeUtc > DateTime.MinValue &&
                                    (gustavXTimeUtc.Value - p.LastWriteTimeUtc) > TimeSpan.FromHours(48);

            if (isEmpty || isOlderMajorPatch || isStaleTimestamp)
            {
                string reason = isEmpty
                    ? "empty/corrupt 0-byte archive"
                    : (isOlderMajorPatch
                        ? $"Patch {patchNum} archive alongside Patch {effectivePatchFloor} (older major patch)"
                        : $"timestamp {p.LastWriteTimeUtc:yyyy-MM-dd} is much older than GustavX.pak ({gustavXTimeUtc!.Value:yyyy-MM-dd})");

                findings.Add(new GameFolderFinding
                {
                    Severity = VerifySeverity.Critical,
                    Category = OrphanedPatchPakCategory,
                    RelativePath = relPath,
                    FullPath = fullPath,
                    Title = $"#1 Priority — Likely orphaned Patch PAK: {p.FileName} ({sizeLabel})",
                    Details = $"Detected {reason}. BG3 loads all Data\\Patch*.pak files over GustavX.pak, and Steam/GOG Verify & Repair does NOT delete leftover Patch*.pak files. Moving this file out of Data\\ to backup typically resolves GustavX version mismatches immediately.",
                    FileCount = 1,
                    TotalSizeBytes = p.FileSizeBytes,
                    ContentFingerprint = p.Sha256
                });
                continue;
            }

            if (patchNum.HasValue &&
                hotfixNum.HasValue &&
                sortedHotfixByPatch.TryGetValue(patchNum.Value, out List<int>? hfs))
            {
                int idx = hfs.IndexOf(hotfixNum.Value);
                if (idx >= 0 && idx + 1 < hfs.Count)
                {
                    int nextHf = hfs[idx + 1];
                    if (nextHf - hotfixNum.Value >= 3)
                    {
                        findings.Add(new GameFolderFinding
                        {
                            Severity = VerifySeverity.Warning,
                            Category = OrphanedPatchPakCategory,
                            RelativePath = relPath,
                            FullPath = fullPath,
                            Title = $"#1 Priority — Suspicious hotfix gap in Data\\: {p.FileName} alongside HotFix{nextHf}",
                            Details = $"Hotfix number gap ({hotfixNum.Value} vs {nextHf}) may indicate an orphaned hotfix archive left behind from an older update. Steam/GOG Verify & Repair does NOT remove extra Patch*.pak files — compare snapshots with your co-op partner or move it to backup if it is missing on their PC.",
                            FileCount = 1,
                            TotalSizeBytes = p.FileSizeBytes,
                            ContentFingerprint = p.Sha256
                        });
                    }
                }
            }
        }
    }

    private static (List<string> LocalExtra, List<string> RemoteExtra, List<string> DiffContent) AnalyzePatchDifferences(
        IReadOnlyList<CorePakSnapshot> local,
        IReadOnlyList<CorePakSnapshot> remote)
    {
        var localByName = local
            .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var remoteByName = remote
            .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<string> localExtra = localByName.Keys
            .Where(k => !remoteByName.ContainsKey(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => localByName[k].FileName)
            .ToList();

        List<string> remoteExtra = remoteByName.Keys
            .Where(k => !localByName.ContainsKey(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => remoteByName[k].FileName)
            .ToList();

        var diffContent = new List<string>();
        foreach (string key in localByName.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (!remoteByName.TryGetValue(key, out CorePakSnapshot? b))
            {
                continue;
            }

            CorePakSnapshot a = localByName[key];
            bool sizeDiff = a.FileSizeBytes != b.FileSizeBytes;
            bool shaDiff = !string.IsNullOrWhiteSpace(a.Sha256) &&
                           !string.IsNullOrWhiteSpace(b.Sha256) &&
                           !string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase);
            if (sizeDiff || shaDiff)
            {
                diffContent.Add(a.FileName);
            }
        }

        return (localExtra, remoteExtra, diffContent);
    }

    private static string BuildPatchComparisonNote(
        bool patchesMatch,
        string remoteMachineName,
        IReadOnlyList<string> localExtra,
        IReadOnlyList<string> remoteExtra,
        IReadOnlyList<string> diffContent)
    {
        if (patchesMatch)
        {
            return "Matching hotfix archives in Data\\";
        }

        var parts = new List<string>();
        if (localExtra.Count > 0)
        {
            parts.Add($"Extra on THIS PC: {string.Join(", ", localExtra)}");
        }

        if (remoteExtra.Count > 0)
        {
            parts.Add($"Extra on {remoteMachineName}: {string.Join(", ", remoteExtra)}");
        }

        if (diffContent.Count > 0)
        {
            parts.Add($"Different size/SHA-256: {string.Join(", ", diffContent)}");
        }

        return $"#1 CAUSE OF GUSTAVX MISMATCH! {string.Join(" | ", parts)}. Steam/GOG Verify & Repair does NOT remove orphaned Patch*.pak files — quarantine or move extra Patch*.pak files out of Data\\ and restart BG3.";
    }

    /// <summary>
    /// Returns the base directory under which timestamped orphaned Data\Patch*.pak backups are stored.
    /// </summary>
    public static string GetOrphanedPatchBackupRoot(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            return Path.Combine(settings.VaultFolder.Trim(), "OrphanedPatchBackups");
        }

        string gameRoot = GameLauncherService.ResolveGameFolder(settings);
        string dataRoot = ResolveDataFolder(settings, gameRoot);
        string fallbackParent = !string.IsNullOrWhiteSpace(dataRoot)
            ? (Path.GetDirectoryName(dataRoot) ?? dataRoot)
            : gameRoot;
        return Path.Combine(fallbackParent, "OrphanedPatchBackups");
    }

    /// <summary>
    /// Collects validated full paths of local Data\Patch*.pak files eligible for safe backup/quarantine
    /// based on local audit findings and optional cross-PC comparison results.
    /// </summary>
    public static List<string> GetQuarantinableLocalPatchPakPaths(
        AppSettings settings,
        VerificationSnapshot? localSnapshot,
        SnapshotComparisonReport? comparison = null)
    {
        string gameRoot = GameLauncherService.ResolveGameFolder(settings);
        string dataRoot = ResolveDataFolder(settings, gameRoot);
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
        {
            return new List<string>();
        }

        string normalizedDataRoot = Path.GetFullPath(dataRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var candidateFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (localSnapshot is not null)
        {
            foreach (GameFolderFinding f in localSnapshot.GameFolderFindings)
            {
                if (string.Equals(f.Category, OrphanedPatchPakCategory, StringComparison.OrdinalIgnoreCase) &&
                    f.Severity is VerifySeverity.Critical or VerifySeverity.Warning)
                {
                    string name = !string.IsNullOrWhiteSpace(f.FullPath)
                        ? Path.GetFileName(f.FullPath)
                        : Path.GetFileName(f.RelativePath);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        candidateFileNames.Add(name);
                    }
                }
            }
        }

        if (comparison is not null)
        {
            foreach (string extraName in comparison.LocalExtraPatchPaks)
            {
                if (!string.IsNullOrWhiteSpace(extraName))
                {
                    candidateFileNames.Add(Path.GetFileName(extraName));
                }
            }
        }

        var validatedPaths = new List<string>();
        foreach (string name in candidateFileNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsStrictPatchPakFileName(name))
            {
                continue;
            }

            string candidatePath = Path.GetFullPath(Path.Combine(normalizedDataRoot, name));
            string? parentDir = Path.GetDirectoryName(candidatePath)?
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(parentDir, normalizedDataRoot, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(candidatePath))
            {
                validatedPaths.Add(candidatePath);
            }
        }

        return validatedPaths;
    }

    /// <summary>
    /// Safely moves validated orphaned Data\Patch*.pak file(s) out of Data\ into a reversible timestamped backup folder.
    /// Rejects running BG3 processes and any non-Patch file paths (never touches Gustav.pak or GustavX.pak).
    /// </summary>
    public static string QuarantinePatchPaksToBackup(
        AppSettings settings,
        IEnumerable<string> patchPakFullPaths)
    {
        GameProcessGuard.EnsureGameNotRunning("quarantining orphaned Data\\Patch*.pak files");

        string gameRoot = GameLauncherService.ResolveGameFolder(settings);
        string dataRoot = ResolveDataFolder(settings, gameRoot);
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
        {
            throw new InvalidOperationException("BG3 Data folder is not configured or does not exist.");
        }

        string normalizedDataRoot = Path.GetFullPath(dataRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var distinctValidated = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in patchPakFullPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new InvalidOperationException("Empty file path passed to QuarantinePatchPaksToBackup.");
            }

            string fullPath = Path.GetFullPath(rawPath);
            string fileName = Path.GetFileName(fullPath);
            string? parentDir = Path.GetDirectoryName(fullPath)?
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!string.Equals(parentDir, normalizedDataRoot, StringComparison.OrdinalIgnoreCase) ||
                !IsStrictPatchPakFileName(fileName) ||
                !File.Exists(fullPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to quarantine '{rawPath}': only existing top-level Data\\Patch*.pak files may be quarantined.");
            }

            if (seen.Add(fullPath))
            {
                distinctValidated.Add(fullPath);
            }
        }

        if (distinctValidated.Count == 0)
        {
            throw new InvalidOperationException("No orphaned Data\\Patch*.pak files were supplied.");
        }

        string backupRoot = GetOrphanedPatchBackupRoot(settings);
        string timestampedDir = Path.Combine(backupRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        if (Directory.Exists(timestampedDir))
        {
            timestampedDir = Path.Combine(backupRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24]);
        }

        Directory.CreateDirectory(timestampedDir);

        var restoreNotes = new StringBuilder();
        restoreNotes.AppendLine($"BG3 Modpack Tools — Orphaned Data\\Patch*.pak Backup ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        restoreNotes.AppendLine($"Original Data Folder: {normalizedDataRoot}");
        restoreNotes.AppendLine();
        restoreNotes.AppendLine("Moved files (copy any file back into the Original Data Folder to restore):");

        foreach (string srcPath in distinctValidated)
        {
            string fileName = Path.GetFileName(srcPath);
            string destPath = Path.Combine(timestampedDir, fileName);
            long srcLength = new FileInfo(srcPath).Length;

            try
            {
                File.Move(srcPath, destPath);
            }
            catch (IOException)
            {
                // Fallback for cross-volume moves
                File.Copy(srcPath, destPath, overwrite: false);
                if (!File.Exists(destPath) || new FileInfo(destPath).Length != srcLength)
                {
                    throw new IOException($"Verified copy size mismatch while moving '{fileName}' to '{destPath}'.");
                }

                File.Delete(srcPath);
            }

            restoreNotes.AppendLine($"  - {fileName} ({srcLength:N0} bytes) <- {srcPath}");
        }

        File.WriteAllText(Path.Combine(timestampedDir, "README_RESTORE.txt"), restoreNotes.ToString(), Utf8NoBom);
        return timestampedDir;
    }

    private static bool IsStrictPatchPakFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        fileName.StartsWith("Patch", StringComparison.OrdinalIgnoreCase) &&
        fileName.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) &&
        VanillaPatchPakRegex().IsMatch(fileName);

    private static string FormatCampaignSummary(ModSettingsOrderRecord? camp)
    {
        if (camp is null)
        {
            return "(None)";
        }

        string ver = LspkPakReader.FormatVersion64(camp.Version64) ?? camp.Version64 ?? "-";
        return $"{camp.Folder} ({camp.Uuid}, v{ver})";
    }

    private static string FormatScriptExtenderSummary(VerificationSnapshot snap)
    {
        if (!snap.ScriptExtenderInstalled)
        {
            return "Not installed";
        }

        string ver = $"Installed (RT {snap.ScriptExtenderRuntimeVersion ?? "?"}, Upd v{snap.ScriptExtenderUpdaterVersion ?? "?"})";
        if (snap.DisableStoryMergeEnabled == true)
        {
            ver += " [DisableStoryMerge=TRUE!]";
        }

        return ver;
    }

    private static string BuildGameFolderComparisonNote(VerificationSnapshot local, VerificationSnapshot remote)
    {
        var localCritical = local.GameFolderFindings
            .Where(f => f.Severity == VerifySeverity.Critical)
            .Select(f => f.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remoteCritical = remote.GameFolderFindings
            .Where(f => f.Severity == VerifySeverity.Critical)
            .Select(f => f.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (localCritical.Count == 0 && remoteCritical.Count == 0)
        {
            return "Neither PC reported critical Data/Game GustavX issues.";
        }

        var onlyLocal = localCritical.Except(remoteCritical, StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        var onlyRemote = remoteCritical.Except(localCritical, StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        var parts = new List<string>();
        if (onlyLocal.Count > 0) parts.Add($"Only on local: {string.Join(", ", onlyLocal)}");
        if (onlyRemote.Count > 0) parts.Add($"Only on peer: {string.Join(", ", onlyRemote)}");
        if (parts.Count == 0) parts.Add("Both PCs share the same critical Data paths — check Generated / loose file fingerprints.");
        return string.Join(" | ", parts);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }

    private static string DisplayOrFileName(this VerifiedModRecord mod)
        => !string.IsNullOrWhiteSpace(mod.Name) ? mod.Name : Path.GetFileNameWithoutExtension(mod.FileName);
}
