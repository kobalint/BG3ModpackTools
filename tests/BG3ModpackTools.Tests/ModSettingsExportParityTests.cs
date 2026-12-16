using System.Text;
using System.Xml.Linq;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class ModSettingsExportParityTests
{
    public static Task RunAllAsync()
    {
        ExportOrderToGame_DeletesModCrashSanityCheck_ClearsReadOnly_AndSyncsLauncherPrefs();
        ExportOrderToGame_ReadsLiveCampaignMetadataFromGustavXAndPatchPaks();
        ExportOrderToGame_RefreshesInPlaceUpdatedPakMetadataBeforeWritingLsx();
        ExportOrderToGame_AutoIncludesActiveDependenciesAndDetectsModsSubfolders();
        ExportOrderToGame_WithCollidingMultiVersionPak_KeepsAllModsActiveAndExportsFullOrder();
        return Task.CompletedTask;
    }

    private static void ExportOrderToGame_DeletesModCrashSanityCheck_ClearsReadOnly_AndSyncsLauncherPrefs()
    {
        using var sandbox = new TempSandbox();
        string larianRoot = Path.Combine(sandbox.Root, "Larian");
        string bg3UserDir = Path.Combine(larianRoot, "Baldur's Gate 3");
        string sanityDir = Path.Combine(bg3UserDir, "ModCrashSanityCheck");
        Directory.CreateDirectory(sanityDir);
        File.WriteAllText(Path.Combine(sanityDir, "crash.tmp"), "stale");

        string lsxPath = Path.Combine(bg3UserDir, "PlayerProfiles", "Public", "modsettings.lsx");
        sandbox.Settings.ModSettingsLsxPath = lsxPath;
        Directory.CreateDirectory(Path.GetDirectoryName(lsxPath)!);
        File.WriteAllText(lsxPath, "stale", Encoding.UTF8);
        File.SetAttributes(lsxPath, File.GetAttributes(lsxPath) | FileAttributes.ReadOnly);

        string launcherPrefPath = Path.Combine(larianRoot, "Launcher", "Settings", "preferences.json");
        Directory.CreateDirectory(Path.GetDirectoryName(launcherPrefPath)!);
        File.WriteAllText(launcherPrefPath, """
            {
              "ModsWarningShown": false,
              "DataWarningShown": false,
              "DisplayFilesValidationMsg": true,
              "DisplayModsDetectedMsg": true
            }
            """);

        string pakPath = Path.Combine(sandbox.Settings.ModsFolder, "SampleMod.pak");
        string modUuid = Guid.NewGuid().ToString();
        TestPakBuilder.CreatePakV18(pakPath, new[]
        {
            ("Mods/SampleMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Sample Meta Name", modUuid, "SampleMod")), TestPakBuilder.PayloadCompression.None)
        });
        PakInfo info = LspkPakReader.ReadPakInfo(pakPath);
        ModEntry mod = ModLibraryService.CreatePakModEntry(info, HashService.ComputeFileSha256(pakPath), sandbox.Db, ModLocation.Active);
        // Simulate renamed DisplayName in library: modsettings.lsx must still emit exact meta.lsx Name!
        mod.DisplayName = "Custom Label In Manager";
        sandbox.Db.Mods.Add(mod);

        var profile = new ModProfile { Name = "ExportParity", ModIds = new List<string> { mod.Id } };
        sandbox.Db.Profiles.Add(profile);

        ModLibraryService.ExportOrderToGameResult res = ModLibraryService.ExportProfileOrderToGame(profile, sandbox.Settings, sandbox.Db);

        TestAssert.True(res.Success && res.Sync is not null, "Export succeeded");
        TestAssert.True(res.Sync!.DeletedModCrashSanityCheck, "DeletedModCrashSanityCheck reported true");
        TestAssert.False(Directory.Exists(sanityDir), "ModCrashSanityCheck directory was removed");
        TestAssert.False((File.GetAttributes(lsxPath) & FileAttributes.ReadOnly) != 0, "ReadOnly flag cleared on modsettings.lsx");
        TestAssert.True(File.Exists(lsxPath + ".bak"), ".bak backup created");

        byte[] rawBytes = File.ReadAllBytes(lsxPath);
        TestAssert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF, "UTF-8 without BOM");
        string xml = Encoding.UTF8.GetString(rawBytes);
        TestAssert.True(xml.Contains("<?xml version=\"1.0\" encoding=\"UTF-8\"?>", StringComparison.Ordinal), "Upper UTF-8 XML declaration matches BG3MM");
        TestAssert.True(xml.Contains("value=\"Sample Meta Name\"", StringComparison.Ordinal), "Uses exact MetaName from meta.lsx");

        string updatedPrefs = File.ReadAllText(launcherPrefPath);
        TestAssert.True(updatedPrefs.Contains("\"ModsWarningShown\": true", StringComparison.Ordinal), "Launcher ModsWarningShown synced");
        TestAssert.True(updatedPrefs.Contains("\"DisplayModsDetectedMsg\": false", StringComparison.Ordinal), "Launcher DisplayModsDetectedMsg synced");
    }

    private static void ExportOrderToGame_ReadsLiveCampaignMetadataFromGustavXAndPatchPaks()
    {
        using var sandbox = new TempSandbox();
        string gustavPak = Path.Combine(sandbox.Settings.DataFolder, "GustavX.pak");
        string baseGustavMd5 = "11111111111111111111111111111111";
        string patchGustavMd5 = "22222222222222222222222222222222";

        TestPakBuilder.CreatePakV18(gustavPak, new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", "cb555efe-2d9e-131f-8195-a89329d218ea", "GustavX", "145241946983300001", "Larian", baseGustavMd5)), TestPakBuilder.PayloadCompression.None)
        });

        string xmlBase = Bg3LoadOrderService.GenerateModSettingsXml(Array.Empty<ModEntry>(), null, sandbox.Settings.DataFolder);
        TestAssert.True(xmlBase.Contains(baseGustavMd5, StringComparison.OrdinalIgnoreCase), "Reads live MD5 from Data/GustavX.pak");
        TestAssert.True(xmlBase.Contains("145241946983300001", StringComparison.Ordinal), "Reads live Version64 from Data/GustavX.pak");

        // Higher Patch*_Hotfix*.pak overrides GustavX.pak campaign metadata automatically
        string patchPak = Path.Combine(sandbox.Settings.DataFolder, "Patch8_HotFix4.pak");
        TestPakBuilder.CreatePakV18(patchPak, new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", "cb555efe-2d9e-131f-8195-a89329d218ea", "GustavX", "145241946983300999", "Larian", patchGustavMd5)), TestPakBuilder.PayloadCompression.None)
        });

        string xmlPatch = Bg3LoadOrderService.GenerateModSettingsXml(Array.Empty<ModEntry>(), null, sandbox.Settings.DataFolder);
        TestAssert.True(xmlPatch.Contains(patchGustavMd5, StringComparison.OrdinalIgnoreCase), "Higher Patch*.pak GustavX metadata wins");
        TestAssert.True(xmlPatch.Contains("145241946983300999", StringComparison.Ordinal), "Higher Patch*.pak Version64 wins");
    }

    private static void ExportOrderToGame_RefreshesInPlaceUpdatedPakMetadataBeforeWritingLsx()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string pakPath = Path.Combine(sandbox.Settings.ModsFolder, "RebuiltMod.pak");
        string uuid = Guid.NewGuid().ToString();
        TestPakBuilder.CreatePakV18(pakPath, new[]
        {
            ("Mods/RebuiltMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Rebuilt Mod", uuid, "RebuiltMod", "36028797018963968", "Author", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "1234")), TestPakBuilder.PayloadCompression.None)
        });

        PakInfo v1Info = LspkPakReader.ReadPakInfo(pakPath);
        ModEntry mod = ModLibraryService.CreatePakModEntry(v1Info, HashService.ComputeFileSha256(pakPath), sandbox.Db, ModLocation.Active);
        sandbox.Db.Mods.Add(mod);
        var profile = new ModProfile { Name = "RebuildTest", ModIds = new List<string> { mod.Id } };
        sandbox.Db.Profiles.Add(profile);

        // Overwrite .pak in place with rebuilt version (new Version64 & new MD5 & extra payload so size differs) without running Scan!
        TestPakBuilder.CreatePakV18(pakPath, new[]
        {
            ("Mods/RebuiltMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Rebuilt Mod", uuid, "RebuiltMod", "36028797018963976", "Author", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "5678")), TestPakBuilder.PayloadCompression.None),
            ("Public/RebuiltMod/extra.txt", "extra-data"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        ModLibraryService.ExportOrderToGameResult res = ModLibraryService.ExportProfileOrderToGame(
            profile,
            sandbox.Settings,
            sandbox.Db,
            cache: cache);

        TestAssert.True(res.Success && res.Sync is not null, "Export succeeded after in-place PAK rebuild");
        TestAssert.Equal(1, res.Sync!.RefreshedPakMetadataCount, "Refreshed 1 rebuilt .pak before writing modsettings.lsx");
        TestAssert.Equal("36028797018963976", mod.Version64, "Library Version64 updated from rebuilt .pak");
        TestAssert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", mod.Md5, "Library MD5 updated from rebuilt .pak");

        string lsxXml = File.ReadAllText(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.True(lsxXml.Contains("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", StringComparison.OrdinalIgnoreCase), "modsettings.lsx wrote updated MD5");
        TestAssert.True(lsxXml.Contains("36028797018963976", StringComparison.Ordinal), "modsettings.lsx wrote updated Version64");
        TestAssert.True(lsxXml.Contains("value=\"5678\"", StringComparison.Ordinal), "modsettings.lsx wrote updated PublishHandle");
    }

    private static void ExportOrderToGame_AutoIncludesActiveDependenciesAndDetectsModsSubfolders()
    {
        using var sandbox = new TempSandbox();

        string depUuid = Guid.NewGuid().ToString();
        string depPakPath = Path.Combine(sandbox.Settings.ModsFolder, "DepLib.pak");
        TestPakBuilder.CreatePakV18(depPakPath, new[]
        {
            ("Mods/DepLib/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Dep Lib", depUuid, "DepLib")), TestPakBuilder.PayloadCompression.None)
        });
        PakInfo depInfo = LspkPakReader.ReadPakInfo(depPakPath);
        ModEntry depMod = ModLibraryService.CreatePakModEntry(depInfo, HashService.ComputeFileSha256(depPakPath), sandbox.Db, ModLocation.Active);
        sandbox.Db.Mods.Add(depMod);

        string childUuid = Guid.NewGuid().ToString();
        string childPakPath = Path.Combine(sandbox.Settings.ModsFolder, "ChildMod.pak");
        string childMeta = TestPakBuilder.BuildMetaLsx(
            "Child Mod",
            childUuid,
            "ChildMod",
            dependencies: new[]
            {
                ("cb555efe-2d9e-131f-8195-a89329d218ea", "GustavX", "GustavX", "145241946983300916"),
                (depUuid, "Dep Lib", "DepLib", "36028797018963968")
            });
        TestPakBuilder.CreatePakV18(childPakPath, new[]
        {
            ("Mods/ChildMod/meta.lsx", Encoding.UTF8.GetBytes(childMeta), TestPakBuilder.PayloadCompression.None)
        });
        PakInfo childInfo = LspkPakReader.ReadPakInfo(childPakPath);
        TestAssert.Equal(1, childInfo.DependencyUuids.Count, "LspkPakReader filters base-game GustavX and keeps 1 non-base dependency");
        TestAssert.EqualIgnoreCase(depUuid, childInfo.DependencyUuids[0], "Parsed DepLib dependency UUID");

        ModEntry childMod = ModLibraryService.CreatePakModEntry(childInfo, HashService.ComputeFileSha256(childPakPath), sandbox.Db, ModLocation.Active);
        sandbox.Db.Mods.Add(childMod);

        // Profile contains ONLY ChildMod (depMod is active in Mods/ but omitted from profile)
        var profile = new ModProfile { Name = "DepsProfile", ModIds = new List<string> { childMod.Id } };
        sandbox.Db.Profiles.Add(profile);

        // Create a stray illegal subfolder in Mods/ to test subfolder warning
        Directory.CreateDirectory(Path.Combine(sandbox.Settings.ModsFolder, "AccidentalUnpackedFolder"));

        ModLibraryService.ExportOrderToGameResult res = ModLibraryService.ExportProfileOrderToGame(profile, sandbox.Settings, sandbox.Db);
        TestAssert.True(res.Success && res.Sync is not null, "Export succeeded");
        TestAssert.Equal(2, res.ExportedLsxCount, "Auto-included dependency + child mod in modsettings.lsx");
        TestAssert.True(res.Sync!.AutoAddedDependencies?.Contains("Dep Lib") == true, "Reported auto-added dependency");
        TestAssert.True(res.Sync.ModsSubfolderWarnings?.Contains("AccidentalUnpackedFolder") == true, "Detected stray subfolder inside Mods/");

        List<ModSettingsEntry> lsxEntries = Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(2, lsxEntries.Count, "modsettings.lsx has 2 mods");
        TestAssert.EqualIgnoreCase(depUuid, lsxEntries[0].Uuid, "Dependency placed before dependent mod");
        TestAssert.EqualIgnoreCase(childUuid, lsxEntries[1].Uuid, "Dependent mod follows dependency");
    }

    private static void ExportOrderToGame_WithCollidingMultiVersionPak_KeepsAllModsActiveAndExportsFullOrder()
    {
        using var sandbox = new TempSandbox();

        ModEntry AddActivePak(string pakName, string modName, string uuid, string version64)
        {
            string pakPath = Path.Combine(sandbox.Settings.ModsFolder, pakName);
            TestPakBuilder.CreatePakV18(pakPath, new[]
            {
                ($"Mods/{Path.GetFileNameWithoutExtension(pakName)}/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx(modName, uuid, Path.GetFileNameWithoutExtension(pakName), version64)), TestPakBuilder.PayloadCompression.None)
            });
            PakInfo info = LspkPakReader.ReadPakInfo(pakPath);
            ModEntry entry = ModLibraryService.CreatePakModEntry(info, HashService.ComputeFileSha256(pakPath), sandbox.Db, ModLocation.Active);
            sandbox.Db.Mods.Add(entry);
            return entry;
        }

        string uuidA = Guid.NewGuid().ToString();
        string uuidB = Guid.NewGuid().ToString();
        string uuidDrunk = Guid.NewGuid().ToString();
        string uuidC = Guid.NewGuid().ToString();

        ModEntry modA = AddActivePak("ModA.pak", "Mod A", uuidA, "36028797018963968");
        ModEntry modB = AddActivePak("ModB.pak", "Mod B", uuidB, "36028797018963968");
        ModEntry modC = AddActivePak("ModC.pak", "Mod C", uuidC, "36028797018963968");

        // Build 3 versions sharing the colliding filename DrunkenMonkey.pak:
        // v1.0.0.1 in Vault, v1.0.0.2 stale/Missing, v1.0.0.4 Active in Mods/
        string v1TmpPath = Path.Combine(sandbox.Root, "DrunkenMonkey_v1.pak");
        TestPakBuilder.CreatePakV18(v1TmpPath, new[]
        {
            ("Mods/DrunkenMonkey/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Drunken Monkey", uuidDrunk, "DrunkenMonkey", "36028797018963969")), TestPakBuilder.PayloadCompression.None)
        });
        ModEntry drunkV1 = ModLibraryService.CreatePakModEntry(LspkPakReader.ReadPakInfo(v1TmpPath), HashService.ComputeFileSha256(v1TmpPath), sandbox.Db, ModLocation.Vault);
        string drunkV1Vault = ModLibraryService.GetVaultPakPath(sandbox.Settings.VaultFolder, drunkV1);
        Directory.CreateDirectory(Path.GetDirectoryName(drunkV1Vault)!);
        File.Copy(v1TmpPath, drunkV1Vault, overwrite: true);
        sandbox.Db.Mods.Add(drunkV1);

        string v2TmpPath = Path.Combine(sandbox.Root, "DrunkenMonkey_v2.pak");
        TestPakBuilder.CreatePakV18(v2TmpPath, new[]
        {
            ("Mods/DrunkenMonkey/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Drunken Monkey", uuidDrunk, "DrunkenMonkey", "36028797018963970")), TestPakBuilder.PayloadCompression.None)
        });
        ModEntry drunkV2Missing = ModLibraryService.CreatePakModEntry(LspkPakReader.ReadPakInfo(v2TmpPath), HashService.ComputeFileSha256(v2TmpPath), sandbox.Db, ModLocation.Missing);
        sandbox.Db.Mods.Add(drunkV2Missing);

        ModEntry drunkV4Active = AddActivePak("DrunkenMonkey.pak", "Drunken Monkey", uuidDrunk, "36028797018963972");

        var profile = new ModProfile
        {
            Name = "CollidingProfile",
            ModIds = new List<string> { modA.Id, modB.Id, drunkV4Active.Id, modC.Id }
        };
        sandbox.Db.Profiles.Add(profile);
        sandbox.Db.ActiveProfileId = profile.Id;

        // ReconcileDiskState without liveActivePakHashes (uses partial collidingHashes dictionary)
        ModLibraryService.ReconcileDiskState(sandbox.Settings, sandbox.Db);
        TestAssert.Equal(ModLocation.Active, modA.Location, "Non-colliding Mod A stays Active during partial hash reconcile");
        TestAssert.Equal(ModLocation.Active, modB.Location, "Non-colliding Mod B stays Active during partial hash reconcile");
        TestAssert.Equal(ModLocation.Active, modC.Location, "Non-colliding Mod C stays Active during partial hash reconcile");
        TestAssert.Equal(ModLocation.Active, drunkV4Active.Location, "Colliding active DrunkenMonkey v4 is Active");
        TestAssert.Equal(ModLocation.Vault, drunkV1.Location, "Colliding Vault DrunkenMonkey v1 stays Vault");
        TestAssert.Equal(ModLocation.Missing, drunkV2Missing.Location, "Colliding stale DrunkenMonkey v2 stays Missing");

        // Export Order to Game must export ALL 4 mods in exact order and keep all 4 Active!
        ModLibraryService.ExportOrderToGameResult res = ModLibraryService.ExportProfileOrderToGame(profile, sandbox.Settings, sandbox.Db);
        TestAssert.True(res.Success, "ExportOrderToGame succeeded with colliding multi-version PAK in library");
        TestAssert.Equal(4, res.ExportedLsxCount, "Exported all 4 mods (not just colliding mod)");
        TestAssert.Equal(0, res.SkippedInactiveCount, "Zero mods falsely treated as inactive");
        TestAssert.Equal(ModLocation.Active, modA.Location, "Mod A stays Active after ExportOrderToGame");
        TestAssert.Equal(ModLocation.Active, modB.Location, "Mod B stays Active after ExportOrderToGame");
        TestAssert.Equal(ModLocation.Active, modC.Location, "Mod C stays Active after ExportOrderToGame");
        TestAssert.Equal(ModLocation.Active, drunkV4Active.Location, "DrunkenMonkey v4 stays Active after ExportOrderToGame");

        List<ModSettingsEntry> lsxEntries = Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(4, lsxEntries.Count, "modsettings.lsx contains all 4 exported mods");
        TestAssert.EqualIgnoreCase(uuidA, lsxEntries[0].Uuid, "Order index 0 is Mod A");
        TestAssert.EqualIgnoreCase(uuidB, lsxEntries[1].Uuid, "Order index 1 is Mod B");
        TestAssert.EqualIgnoreCase(uuidDrunk, lsxEntries[2].Uuid, "Order index 2 is DrunkenMonkey v4");
        TestAssert.EqualIgnoreCase(uuidC, lsxEntries[3].Uuid, "Order index 3 is Mod C");
    }
}
