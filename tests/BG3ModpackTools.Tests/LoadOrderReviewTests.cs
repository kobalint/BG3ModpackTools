using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class LoadOrderReviewTests
{
    public static async Task RunAllAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string mod1Uuid = "aaaaaaaa-0000-0000-0000-000000000001";
        string ovrUuid = "755a8a72-407f-4f0d-9a33-274ac0f0b53d";
        string vaultUuid = "bbbbbbbb-0000-0000-0000-000000000002";
        string missingUuid = "cccccccc-0000-0000-0000-000000000003";
        string uniqueTavUuid = "4cb0fd40-7212-4fe9-8733-9a8dbc6637ae";

        // Active normal mod
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "Normal.pak"), new[]
        {
            ("Mods/Normal/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("NormalMod", mod1Uuid, "Normal")), TestPakBuilder.PayloadCompression.None)
        });

        // Active listed merged override
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "MCM.pak"), new[]
        {
            ("Mods/BG3MCM/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Mod Configuration Menu", ovrUuid, "BG3MCM")), TestPakBuilder.PayloadCompression.None),
            ("Mods/BG3MCM/ScriptExtender/Config.json", "cfg"u8.ToArray(), TestPakBuilder.PayloadCompression.None),
            ("Mods/MainUI/GUI/MainMenu.xaml", "ui"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        // BG3MM Standalone Overrides (HighlightEverything.pak + NoIntro.pak)
        string highlightPath = Path.Combine(sandbox.Settings.ModsFolder, "HighlightEverything.pak");
        TestPakBuilder.CreatePakV18(highlightPath, new[]
        {
            ("Public/Shared/RootTemplates/h.lsf", "hi"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "NoIntro.pak"), new[]
        {
            ("Mods/NoIntroPak/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("NoIntro", "7fa55404-7280-11ed-4c26-63116a161862", "NoIntro")), TestPakBuilder.PayloadCompression.None),
            ("Video/Splash.bk2", "vid"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        // Active BG3MM Inactive mod (standard mod sitting in Mods/, not in JSON or modsettings.lsx)
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "ExtraNormal.pak"), new[]
        {
            ("Mods/ExtraNormal/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ExtraNormal", "dddddddd-0000-0000-0000-000000000004", "ExtraNormal")), TestPakBuilder.PayloadCompression.None)
        });

        // Active Original unique_tav.pak while JSON requests KAZSTRA KAVT (which is in Vault!)
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "unique_tav.pak"), new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("unique_tav", uniqueTavUuid, "unique_tav")), TestPakBuilder.PayloadCompression.None),
            ("Public/unique_tav/Materials.lsx", "mat"u8.ToArray(), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/utav.lsf", "orig"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        // Vault mods: vaultUuid + KAZSTRA KAVT
        string vaultStage = Path.Combine(sandbox.Root, "vault_stage");
        TestPakBuilder.CreatePakV18(Path.Combine(vaultStage, "VaultMod.pak"), new[]
        {
            ("Mods/VaultMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("VaultMod", vaultUuid, "VaultMod")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(vaultStage, "unique_tav.pak"), new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("KAVT - KAZSTRA Virtual Tav", uniqueTavUuid, "unique_tav")), TestPakBuilder.PayloadCompression.None),
            ("Public/unique_tav/Materials.lsx", "kavt_mat"u8.ToArray(), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/kavt.lsf", "kavt"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        await ModLibraryService.BulkImportFromBackupFolderAsync(vaultStage, sandbox.Settings, sandbox.Db, cache, moveInsteadOfCopy: true);

        string jsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "TestOrder.json");
        Bg3LoadOrderService.SaveOrderJson(jsonPath, new[]
        {
            new Bg3OrderEntry { Uuid = mod1Uuid, Name = "NormalMod" },
            new Bg3OrderEntry { Uuid = ovrUuid, Name = "Mod Configuration Menu" },
            new Bg3OrderEntry { Uuid = vaultUuid, Name = "VaultMod" },
            new Bg3OrderEntry { Uuid = missingUuid, Name = "MissingMod" },
            new Bg3OrderEntry { Uuid = uniqueTavUuid, Name = "KAVT - KAZSTRA Virtual Tav" }
        });

        LoadOrderAuditReport report = await LoadOrderReviewService.AuditLoadOrderAsync(jsonPath, sandbox.Settings, sandbox.Db, cache);
        TestAssert.Equal(1, report.ActiveCount, "ActiveCount");
        TestAssert.Equal(1, report.ActiveOverrideCount, "ActiveOverrideCount");
        TestAssert.Equal(2, report.Bg3MmOverrideCount, "Bg3MmOverrideCount (HighlightEverything + NoIntro)");
        TestAssert.Equal(2, report.InVaultCount, "InVaultCount (VaultMod + KAVT matched by Name!)");
        TestAssert.Equal(1, report.MissingCount, "MissingCount");
        TestAssert.Equal(1, report.UnlistedOverrideCount, "UnlistedOverrideCount (Original unique_tav only)");
        TestAssert.Equal(1, report.UnlistedInactiveCount, "UnlistedInactiveCount (ExtraNormal)");

        LoadOrderReviewItem kavtRow = report.Items.First(i => i.JsonUuid == uniqueTavUuid);
        TestAssert.Equal(ReviewStatus.InVault, kavtRow.Status, "KAVT must be recognized as InVault rather than falsely satisfied by Original unique_tav");
        TestAssert.True(kavtRow.MultipleVariantsNote is not null, "MultipleVariantsNote populated");

        // Test QuarantineUnlistedPaksAsync (unlisted merged override only; leaves BG3MM Overrides & Inactive alone)
        int moved = await ModLibraryService.QuarantineUnlistedPaksAsync(report, includeUnlistedNonOverrides: false, sandbox.Settings, sandbox.Db, cache);
        TestAssert.Equal(1, moved, "1 unlisted merged override pak moved to Vault");
        TestAssert.True(File.Exists(highlightPath), "HighlightEverything (BG3MM Override) stays in Mods/ unless moved explicitly");
        TestAssert.False(File.Exists(Path.Combine(sandbox.Settings.ModsFolder, "unique_tav.pak")), "Original unique_tav moved out of Mods/");
        TestAssert.True(File.Exists(Path.Combine(sandbox.Settings.ModsFolder, "ExtraNormal.pak")), "ExtraNormal stayed in Mods/");

        // Test one-by-one AdoptAndMovePakToVaultAsync on HighlightEverything.pak
        ModEntry movedHighlight = await ModLibraryService.AdoptAndMovePakToVaultAsync(highlightPath, sandbox.Settings, sandbox.Db, cache);
        TestAssert.False(File.Exists(highlightPath), "HighlightEverything moved one-by-one out of Mods/");
        TestAssert.Equal(ModLocation.Vault, movedHighlight.Location, "HighlightEverything is now in Vault");

        // Test CaptureActiveProfileFromModSettingsAsync excludes BG3MM Inactive Mods (ExtraNormal.pak)
        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        ModEntry normalMod = sandbox.Db.Mods.Single(m => m.Uuid == mod1Uuid);
        ModEntry mcmMod = sandbox.Db.Mods.Single(m => m.Uuid == ovrUuid);
        Bg3LoadOrderService.WriteModSettingsLsx(sandbox.Settings.ModSettingsLsxPath, new[] { normalMod, mcmMod });

        ModProfile captured = await ModLibraryService.CaptureActiveProfileFromModSettingsAsync(
            "Captured",
            useModSettingsLsx: true,
            includeStandaloneOverrides: true,
            includeActiveLooseMods: true,
            sandbox.Settings,
            sandbox.Db,
            cache);

        ModEntry extraNormal = sandbox.Db.Mods.Single(m => m.PakFileName == "ExtraNormal.pak");
        ModEntry noIntroMod = sandbox.Db.Mods.Single(m => m.PakFileName == "NoIntro.pak");
        TestAssert.False(captured.ModIds.Contains(extraNormal.Id), "Captured profile must exclude BG3MM Inactive mod (ExtraNormal.pak)");
        TestAssert.True(captured.ModIds.Contains(normalMod.Id), "Captured profile includes NormalMod");
        TestAssert.True(captured.ModIds.Contains(mcmMod.Id), "Captured profile includes MCM");
        TestAssert.True(captured.ModIds.Contains(noIntroMod.Id), "Captured profile includes active BG3MM Standalone Override (NoIntro.pak)");

        // Add active loose Data and Game mods, re-capture active profile, link a BG3MM JSON load order, and sync:
        string looseDataFile = Path.Combine(sandbox.Settings.DataFolder, "Generated", "Public", "Shared", "Assets", "TestTexture.DDS");
        Directory.CreateDirectory(Path.GetDirectoryName(looseDataFile)!);
        await File.WriteAllTextAsync(looseDataFile, "DDS-DATA");
        string looseDataSha = await HashService.ComputeFileSha256Async(looseDataFile);
        var looseDataMod = new ModEntry
        {
            Id = "loose-data-test01",
            DisplayName = "Mari Tattoos Loose Data",
            Kind = ModKind.LooseData,
            ContentHash = looseDataSha,
            Location = ModLocation.Active,
            TrackedFiles = new List<TrackedFileRecord>
            {
                new()
                {
                    Target = TrackedFileTarget.DataFolder,
                    RelativePath = "Generated/Public/Shared/Assets/TestTexture.DDS",
                    Sha256 = looseDataSha,
                    FileSizeBytes = 8
                }
            }
        };
        sandbox.Db.Mods.Add(looseDataMod);

        string looseGameFile = Path.Combine(sandbox.Settings.GameFolder, "bin", "NativeMods", "BG3NativeCameraTweaks.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(looseGameFile)!);
        await File.WriteAllTextAsync(looseGameFile, "DLL-DATA");
        string looseGameSha = await HashService.ComputeFileSha256Async(looseGameFile);
        var looseGameMod = new ModEntry
        {
            Id = "loose-game-test02",
            DisplayName = "Native Camera Tweaks",
            Kind = ModKind.LooseGame,
            ContentHash = looseGameSha,
            Location = ModLocation.Active,
            TrackedFiles = new List<TrackedFileRecord>
            {
                new()
                {
                    Target = TrackedFileTarget.GameFolder,
                    RelativePath = "bin/NativeMods/BG3NativeCameraTweaks.dll",
                    Sha256 = looseGameSha,
                    FileSizeBytes = 8
                }
            }
        };
        sandbox.Db.Mods.Add(looseGameMod);

        ModProfile capturedWithLoose = await ModLibraryService.CaptureActiveProfileFromModSettingsAsync(
            "CapturedWithLoose",
            useModSettingsLsx: true,
            includeStandaloneOverrides: true,
            includeActiveLooseMods: true,
            sandbox.Settings,
            sandbox.Db,
            cache);

        TestAssert.Equal(capturedWithLoose.Id, sandbox.Db.ActiveProfileId, "CapturedWithLoose is ActiveProfileId");
        TestAssert.True(capturedWithLoose.ModIds.Contains(looseDataMod.Id), "CapturedWithLoose contains loose Data mod");
        TestAssert.True(capturedWithLoose.ModIds.Contains(looseGameMod.Id), "CapturedWithLoose contains loose Game mod");

        // Link a BG3MM JSON load order (which only lists normalMod + mcmMod, omitting standalone overrides & loose mods)
        string linkedJsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "ActiveSetupOrder.json");
        Bg3LoadOrderService.SaveOrderJson(linkedJsonPath, new[]
        {
            new Bg3OrderEntry { Uuid = mod1Uuid, Name = "NormalMod" },
            new Bg3OrderEntry { Uuid = ovrUuid, Name = "BG3MCM" }
        });

        capturedWithLoose.LinkedOrderJsonPath = linkedJsonPath;
        ModLibraryService.LinkCompanionModsToOrderJson(sandbox.Db, linkedJsonPath, capturedWithLoose.ModIds);

        // Simulate clicking "Sync from Linked JSON" (which passes includeActiveStandaloneOverrides: false, includeActiveLooseMods: false)
        var (syncedProfile, _) = await ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
            linkedJsonPath,
            capturedWithLoose.Name,
            includeActiveStandaloneOverrides: false,
            includeActiveLooseMods: false,
            sandbox.Settings,
            sandbox.Db,
            cache,
            existingProfile: capturedWithLoose);

        TestAssert.True(syncedProfile.ModIds.Contains(noIntroMod.Id), "Synced profile preserves standalone override (NoIntro.pak)");
        TestAssert.True(syncedProfile.ModIds.Contains(looseDataMod.Id), "Synced profile preserves loose Data mod at the end");
        TestAssert.True(syncedProfile.ModIds.Contains(looseGameMod.Id), "Synced profile preserves loose Game mod at the end");
        TestAssert.Equal(capturedWithLoose.Id, sandbox.Db.ActiveProfileId, "Synced profile remains recognized as ActiveProfileId");

        // Simulate a legacy profile that had its loose mods stripped before companion linking existed:
        sandbox.Db.JsonOrderCompanionModIds.Clear();
        capturedWithLoose.ModIds.RemoveAll(id => id == noIntroMod.Id || id == looseDataMod.Id || id == looseGameMod.Id);
        sandbox.Db.ActiveProfileId = null;

        ModLibraryService.ReconcileActiveProfileId(sandbox.Settings, sandbox.Db);
        TestAssert.True(capturedWithLoose.ModIds.Contains(noIntroMod.Id), "ReconcileActiveProfileId auto-recovers active standalone override");
        TestAssert.True(capturedWithLoose.ModIds.Contains(looseDataMod.Id), "ReconcileActiveProfileId auto-recovers active loose Data mod");
        TestAssert.True(capturedWithLoose.ModIds.Contains(looseGameMod.Id), "ReconcileActiveProfileId auto-recovers active loose Game mod");
        TestAssert.Equal(capturedWithLoose.Id, sandbox.Db.ActiveProfileId, "ReconcileActiveProfileId restores ActiveProfileId to matched profile");

        // Intentionally removing a loose mod and updating companion link must NOT re-add it on next sync:
        capturedWithLoose.ModIds.Remove(looseGameMod.Id);
        ModLibraryService.LinkCompanionModsToOrderJson(sandbox.Db, linkedJsonPath, capturedWithLoose.ModIds);

        await ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
            linkedJsonPath,
            capturedWithLoose.Name,
            includeActiveStandaloneOverrides: false,
            includeActiveLooseMods: false,
            sandbox.Settings,
            sandbox.Db,
            cache,
            existingProfile: capturedWithLoose);

        TestAssert.True(capturedWithLoose.ModIds.Contains(looseDataMod.Id), "Remaining linked loose Data mod is kept after sync");
        TestAssert.False(capturedWithLoose.ModIds.Contains(looseGameMod.Id), "Intentionally removed loose Game mod is not re-added after sync");

        await TestBg3MmModSettingsAndOrderJsonParityAsync();
    }

    private static async Task TestBg3MmModSettingsAndOrderJsonParityAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string normalUuid = "07fbc2f1-f359-4b9d-b243-fe28bd783e4c";
        string mcmUuid = "755a8a72-407f-4f0d-9a33-274ac0f0b53d";
        string noIntroUuid = "7fa55404-7280-11ed-4c26-63116a161862";

        // Seed existing modsettings.lsx with GustavX, a stray non-campaign base module (Shared), and polluted NoIntro
        string existingPollutedLsx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <save>
              <version major="4" minor="8" revision="0" build="100" />
              <region id="ModuleSettings">
                <node id="root">
                  <children>
                    <node id="Mods">
                      <children>
                        <node id="ModuleShortDesc">
                          <attribute id="Folder" type="LSString" value="GustavX" />
                          <attribute id="MD5" type="LSString" value="7bda6398eec6be9d83fdc1e9d7f49ca1" />
                          <attribute id="Name" type="LSString" value="GustavX" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="guid" value="cb555efe-2d9e-131f-8195-a89329d218ea" />
                          <attribute id="Version64" type="int64" value="145241946983020728" />
                        </node>
                        <node id="ModuleShortDesc">
                          <attribute id="Folder" type="LSString" value="Shared" />
                          <attribute id="MD5" type="LSString" value="" />
                          <attribute id="Name" type="LSString" value="Shared" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="guid" value="ed539163-bb70-431b-96a7-f5b2eda5376b" />
                          <attribute id="Version64" type="int64" value="36029297386049870" />
                        </node>
                      </children>
                    </node>
                  </children>
                </node>
              </region>
            </save>
            """;
        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.Settings.ModSettingsLsxPath)!);
        await File.WriteAllTextAsync(sandbox.Settings.ModSettingsLsxPath, existingPollutedLsx);

        var goonMod = new ModEntry
        {
            Id = "goon01",
            Kind = ModKind.Pak,
            DisplayName = "Goon's Library",
            FolderName = "Goon's Library",
            Uuid = normalUuid,
            HasMetaLsx = true,
            Version64 = "148478050214871040"
        };
        var colorizerMod = new ModEntry
        {
            Id = "astrl01",
            Kind = ModKind.Pak,
            DisplayName = "ASTRL Colorizer - Tattoo & Makeup Color Edits",
            FolderName = "ASTRL_Colorizer",
            Uuid = mcmUuid,
            HasMetaLsx = true,
            DetectedOverrideKind = OverrideKind.MergedOverride,
            PublishHandle = "4118890",
            Md5 = "fc9e238b2e0834f07bf428e304ff91f6",
            Version64 = "36028797018963968"
        };
        var noIntroMod = new ModEntry
        {
            Id = "nointro01",
            Kind = ModKind.Pak,
            DisplayName = "NoIntro",
            FolderName = "NoIntro_7fa55404-7280-11ed-4c26-63116a161862",
            Uuid = noIntroUuid,
            HasMetaLsx = true,
            DetectedOverrideKind = OverrideKind.StandaloneOverride,
            PublishHandle = "4118890",
            Md5 = "fc9e238b2e0834f07bf428e304ff91f6",
            Version64 = "36028801313931264"
        };
        var gustavXAccident = new ModEntry
        {
            Id = "gustavx01",
            Kind = ModKind.Pak,
            DisplayName = "GustavX",
            FolderName = "GustavX",
            Uuid = "cb555efe-2d9e-131f-8195-a89329d218ea",
            HasMetaLsx = true
        };

        Bg3LoadOrderService.WriteModSettingsLsx(
            sandbox.Settings.ModSettingsLsxPath,
            new[] { gustavXAccident, goonMod, colorizerMod, noIntroMod });

        byte[] lsxBytes = await File.ReadAllBytesAsync(sandbox.Settings.ModSettingsLsxPath);
        bool hasLsxBom = lsxBytes.Length >= 3 && lsxBytes[0] == 0xEF && lsxBytes[1] == 0xBB && lsxBytes[2] == 0xBF;
        TestAssert.False(hasLsxBom, "modsettings.lsx must be written as UTF-8 without BOM (matching BG3MM)");

        string lsxText = Encoding.UTF8.GetString(lsxBytes);
        TestAssert.True(
            lsxText.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<save>\r\n  <version major=\"4\" minor=\"8\" revision=\"0\" build=\"100\" />", StringComparison.Ordinal),
            "modsettings.lsx header and 2-space CRLF indentation must match BG3MM");

        XDocument parsedLsx = XDocument.Parse(lsxText);
        List<XElement> nodes = parsedLsx.Descendants("node")
            .Where(n => string.Equals((string?)n.Attribute("id"), "ModuleShortDesc", StringComparison.OrdinalIgnoreCase))
            .ToList();
        TestAssert.Equal(3, nodes.Count, "modsettings.lsx must contain single GustavX + 2 orderable mods (no Shared, no NoIntro, no duplicate GustavX)");
        TestAssert.EqualIgnoreCase("cb555efe-2d9e-131f-8195-a89329d218ea", GetLsxAttr(nodes[0], "UUID"), "GustavX first");
        TestAssert.EqualIgnoreCase(normalUuid, GetLsxAttr(nodes[1], "UUID"), "Goon's Library second");
        TestAssert.EqualIgnoreCase(mcmUuid, GetLsxAttr(nodes[2], "UUID"), "Colorizer third");

        List<string> attrIds = nodes[2].Elements("attribute").Select(a => (string)a.Attribute("id")!).ToList();
        TestAssert.Equal(
            "Folder,MD5,Name,PublishHandle,UUID,Version64",
            string.Join(",", attrIds),
            "ModuleShortDesc attribute order must match BG3MM");

        // SaveOrderJson UTF-8 no BOM & unescaped apostrophe / ampersand
        string jsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "ParityOrder.json");
        Bg3LoadOrderService.SaveOrderJson(jsonPath, new[]
        {
            new Bg3OrderEntry { Uuid = normalUuid, Name = goonMod.DisplayName },
            new Bg3OrderEntry { Uuid = mcmUuid, Name = colorizerMod.DisplayName }
        });

        byte[] jsonBytes = await File.ReadAllBytesAsync(jsonPath);
        bool hasJsonBom = jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF;
        TestAssert.False(hasJsonBom, "Load order JSON must be written without UTF-8 BOM");
        string jsonText = Encoding.UTF8.GetString(jsonBytes);
        TestAssert.Contains("Goon's Library", jsonText, "Apostrophe must not be unicode-escaped");
        TestAssert.Contains("Tattoo & Makeup", jsonText, "Ampersand must not be unicode-escaped");
        TestAssert.False(jsonText.Contains("\\u0027", StringComparison.OrdinalIgnoreCase), "No \\u0027 escaping");
        TestAssert.False(jsonText.Contains("\\u0026", StringComparison.OrdinalIgnoreCase), "No \\u0026 escaping");

        // Polluted modsettings.lsx & JSON with NoIntro UUID must never keep NoIntro as an orderable mod
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "Goon.pak"), new[]
        {
            ("Mods/Goon/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Goon's Library", normalUuid, "Goon")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "NoIntro.pak"), new[]
        {
            ("Mods/NoIntro_7fa55404/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("NoIntro", noIntroUuid, "NoIntro_7fa55404")), TestPakBuilder.PayloadCompression.None),
            ("Video/Splash.bk2", "bk2"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        string pollutedLsx = existingPollutedLsx.Replace(
            "</children>\r\n        </node>",
            $"""
                        <node id="ModuleShortDesc">
                          <attribute id="Folder" type="LSString" value="Goon's Library" />
                          <attribute id="MD5" type="LSString" value="" />
                          <attribute id="Name" type="LSString" value="Goon's Library" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="guid" value="{normalUuid}" />
                          <attribute id="Version64" type="int64" value="36028797018963968" />
                        </node>
                        <node id="ModuleShortDesc">
                          <attribute id="Folder" type="LSString" value="NoIntro_7fa55404" />
                          <attribute id="MD5" type="LSString" value="" />
                          <attribute id="Name" type="LSString" value="NoIntro" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="guid" value="{noIntroUuid}" />
                          <attribute id="Version64" type="int64" value="36028797018963968" />
                        </node>
                      </children>
                    </node>
            """);
        await File.WriteAllTextAsync(sandbox.Settings.ModSettingsLsxPath, pollutedLsx);

        ModProfile capturedWithoutOverrides = await ModLibraryService.CaptureActiveProfileFromModSettingsAsync(
            "NoOvr",
            useModSettingsLsx: true,
            includeStandaloneOverrides: false,
            includeActiveLooseMods: false,
            sandbox.Settings,
            sandbox.Db,
            cache);
        ModEntry capturedNoIntro = sandbox.Db.Mods.Single(m => string.Equals(m.Uuid, noIntroUuid, StringComparison.OrdinalIgnoreCase));
        TestAssert.False(capturedWithoutOverrides.ModIds.Contains(capturedNoIntro.Id), "Capture with includeStandaloneOverrides=false must strip polluted NoIntro from LSX");

        string pollutedJsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "PollutedOrder.json");
        await File.WriteAllTextAsync(pollutedJsonPath, $$"""
            {
              "Order": [
                { "UUID": "{{normalUuid}}", "Name": "Goon's Library" },
                { "UUID": "{{noIntroUuid}}", "Name": "NoIntro" }
              ]
            }
            """);

        var (importedNoOvr, _) = await ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
            pollutedJsonPath,
            "ImportedNoOvr",
            includeActiveStandaloneOverrides: false,
            includeActiveLooseMods: false,
            sandbox.Settings,
            sandbox.Db,
            cache);
        TestAssert.False(importedNoOvr.ModIds.Contains(capturedNoIntro.Id), "Polluted JSON import with includeStandaloneOverrides=false excludes NoIntro");

        var (importedWithOvr, _) = await ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
            pollutedJsonPath,
            "ImportedWithOvr",
            includeActiveStandaloneOverrides: true,
            includeActiveLooseMods: false,
            sandbox.Settings,
            sandbox.Db,
            cache);
        TestAssert.True(importedWithOvr.ModIds.Contains(capturedNoIntro.Id), "Imported profile retains NoIntro as companion when requested");

        ModLibraryService.WriteProfileLoadOrderFiles(
            importedWithOvr,
            sandbox.Settings,
            sandbox.Db,
            writeLinkedJson: true,
            writeModSettingsLsxIfActive: true,
            forceWriteModSettingsLsx: true);

        string cleanedJson = await File.ReadAllTextAsync(pollutedJsonPath);
        string cleanedLsx = await File.ReadAllTextAsync(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.False(cleanedJson.Contains(noIntroUuid, StringComparison.OrdinalIgnoreCase), "WriteProfileLoadOrderFiles must never write NoIntro into JSON");
        TestAssert.False(cleanedLsx.Contains(noIntroUuid, StringComparison.OrdinalIgnoreCase), "WriteProfileLoadOrderFiles must never write NoIntro into modsettings.lsx");

        await TestBg3MmOrderSyncExportAndPathResolutionAsync();
    }

    private static async Task TestBg3MmOrderSyncExportAndPathResolutionAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        // Point OrdersFolder inside a simulated portable BG3ModManager folder containing Data\settings.json
        string bg3mmRoot = Path.Combine(sandbox.Root, "BG3ModManager_Portable");
        string ordersDir = Path.Combine(bg3mmRoot, "Orders");
        string bg3mmDataDir = Path.Combine(bg3mmRoot, "Data");
        Directory.CreateDirectory(ordersDir);
        Directory.CreateDirectory(bg3mmDataDir);
        sandbox.Settings.OrdersFolder = ordersDir;

        string bg3mmSettingsPath = Path.Combine(bg3mmDataDir, "settings.json");
        await File.WriteAllTextAsync(bg3mmSettingsPath, """
            {
              "GameDataPath": "C:\\Games\\BG3\\Data",
              "LastOrder": "StaleEmptyOrder"
            }
            """);

        string uuidA = "11111111-1111-1111-1111-111111111111";
        string uuidVault = "22222222-2222-2222-2222-222222222222";
        string pakA = Path.Combine(sandbox.Settings.ModsFolder, "ModA.pak");
        TestPakBuilder.CreatePakV18(pakA, new[]
        {
            ("Mods/ModA/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ModA", uuidA, "ModA")), TestPakBuilder.PayloadCompression.None)
        });

        string stageVault = Path.Combine(sandbox.Root, "vault_stage");
        Directory.CreateDirectory(stageVault);
        TestPakBuilder.CreatePakV18(Path.Combine(stageVault, "ModVault.pak"), new[]
        {
            ("Mods/ModVault/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ModVault", uuidVault, "ModVault")), TestPakBuilder.PayloadCompression.None)
        });

        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        await ModLibraryService.BulkImportFromBackupFolderAsync(stageVault, sandbox.Settings, sandbox.Db, cache, moveInsteadOfCopy: true);

        ModEntry modA = sandbox.Db.Mods.Single(m => m.Uuid == uuidA);
        ModEntry modVault = sandbox.Db.Mods.Single(m => m.Uuid == uuidVault);

        string loosePath = Path.Combine(sandbox.Settings.DataFolder, "Generated", "CustomConfig", "sample.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(loosePath)!);
        await File.WriteAllTextAsync(loosePath, "loose-data");
        ModEntry looseMod = await ModLibraryService.RegisterExistingLooseFolderAsync(
            Path.GetDirectoryName(loosePath)!,
            TrackedFileTarget.DataFolder,
            "SampleLoose",
            sandbox.Settings,
            sandbox.Db);

        // 1. Export active profile with linked JSON inside Orders/ -> updates LSX, linked JSON, LastExported.json, and BG3MM LastOrder
        string linkedJsonPath = Path.Combine(ordersDir, "MyCoopOrder.json");
        var activeProf = new ModProfile
        {
            Name = "CoopProfile",
            LinkedOrderJsonPath = linkedJsonPath,
            ModIds = new List<string> { modA.Id }
        };
        sandbox.Db.Profiles.Add(activeProf);

        var res1 = ModLibraryService.ExportProfileOrderToGame(
            activeProf,
            sandbox.Settings,
            sandbox.Db,
            allowEmptyOrder: false,
            skipBg3MmSettingsIfRunning: false);

        TestAssert.True(res1.Success && !res1.BlockedAllModsInactive, "ExportProfileOrderToGame succeeds for active profile");
        TestAssert.Equal(1, res1.ExportedLsxCount, "modsettings.lsx wrote 1 active mod");
        TestAssert.True(File.Exists(linkedJsonPath), "Linked JSON written");
        TestAssert.True(File.Exists(Path.Combine(ordersDir, "LastExported.json")), "Orders\\LastExported.json updated");
        Bg3LoadOrderFile lastExported = Bg3LoadOrderService.LoadOrderJson(Path.Combine(ordersDir, "LastExported.json"));
        TestAssert.Equal(1, lastExported.Order.Count, "LastExported.json has 1 active mod");
        TestAssert.EqualIgnoreCase(uuidA, lastExported.Order[0].Uuid, "LastExported.json matches ModA UUID");

        JsonObject bg3mmAfter1 = JsonNode.Parse(await File.ReadAllTextAsync(bg3mmSettingsPath))!.AsObject();
        TestAssert.Equal("MyCoopOrder", bg3mmAfter1["LastOrder"]?.GetValue<string>(), "BG3MM Data\\settings.json LastOrder updated to MyCoopOrder");
        TestAssert.Equal("C:\\Games\\BG3\\Data", bg3mmAfter1["GameDataPath"]?.GetValue<string>(), "BG3MM GameDataPath preserved verbatim");

        // 2. Export profile with NO linked JSON -> updates BG3MM LastOrder to Current
        var unlinkedProf = new ModProfile { Name = "UnlinkedProfile", ModIds = new List<string> { modA.Id } };
        sandbox.Db.Profiles.Add(unlinkedProf);
        var res2 = ModLibraryService.ExportProfileOrderToGame(
            unlinkedProf,
            sandbox.Settings,
            sandbox.Db,
            allowEmptyOrder: false,
            skipBg3MmSettingsIfRunning: false);
        TestAssert.True(res2.Success, "Unlinked export succeeds");
        JsonObject bg3mmAfter2 = JsonNode.Parse(await File.ReadAllTextAsync(bg3mmSettingsPath))!.AsObject();
        TestAssert.Equal("Current", bg3mmAfter2["LastOrder"]?.GetValue<string>(), "Unlinked export points BG3MM LastOrder to Current");

        // 3. Inactive profile with 100% Vaulted mods: ExportProfileOrderToGame blocks before wiping modsettings.lsx,
        // and WriteProfileLoadOrderFiles preserves Vaulted + Active mods in its own linked JSON!
        string inactiveJsonPath = Path.Combine(ordersDir, "VaultedProfile.json");
        var vaultedOnlyProf = new ModProfile
        {
            Name = "VaultedOnly",
            LinkedOrderJsonPath = inactiveJsonPath,
            ModIds = new List<string> { modVault.Id }
        };
        sandbox.Db.Profiles.Add(vaultedOnlyProf);
        var resBlocked = ModLibraryService.ExportProfileOrderToGame(
            vaultedOnlyProf,
            sandbox.Settings,
            sandbox.Db,
            allowEmptyOrder: false,
            skipBg3MmSettingsIfRunning: false);
        TestAssert.False(resBlocked.Success, "All-Vaulted export returns Success=false");
        TestAssert.True(resBlocked.BlockedAllModsInactive, "All-Vaulted export flags BlockedAllModsInactive");
        TestAssert.Equal(1, Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath).Count, "Existing modsettings.lsx preserved when blocked");

        var inactiveMixedProf = new ModProfile
        {
            Name = "InactiveMixed",
            LinkedOrderJsonPath = inactiveJsonPath,
            ModIds = new List<string> { modA.Id, modVault.Id }
        };
        sandbox.Db.Profiles.Add(inactiveMixedProf);
        sandbox.Db.ActiveProfileId = unlinkedProf.Id;
        ModLibraryService.WriteProfileLoadOrderFiles(inactiveMixedProf, sandbox.Settings, sandbox.Db);
        Bg3LoadOrderFile mixedJson = Bg3LoadOrderService.LoadOrderJson(inactiveJsonPath);
        TestAssert.Equal(2, mixedJson.Order.Count, "Inactive mixed profile preserves BOTH active and Vaulted mods in its JSON");

        // 4. TryResolveModDiskPath resolves Active PAK, Vault PAK, and LooseData file
        TestAssert.True(ModLibraryService.TryResolveModDiskPath(modA, sandbox.Settings, out string? pathA) && File.Exists(pathA), "Resolves Active PAK path");
        TestAssert.True(ModLibraryService.TryResolveModDiskPath(modVault, sandbox.Settings, out string? pathVault) && File.Exists(pathVault), "Resolves Vault PAK path");
        TestAssert.True(ModLibraryService.TryResolveModDiskPath(looseMod, sandbox.Settings, out string? pathLoose) && File.Exists(pathLoose), "Resolves LooseData file path");
    }

    private static string? GetLsxAttr(XElement moduleNode, string id)
        => moduleNode.Elements("attribute")
            .FirstOrDefault(a => string.Equals((string?)a.Attribute("id"), id, StringComparison.OrdinalIgnoreCase))
            ?.Attribute("value")?.Value;
}
