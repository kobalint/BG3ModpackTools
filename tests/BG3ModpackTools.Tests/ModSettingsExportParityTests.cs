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
}
