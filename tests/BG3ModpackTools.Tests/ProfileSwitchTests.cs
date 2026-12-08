using System.Text;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class ProfileSwitchTests
{
    public static async Task RunAllAsync()
    {
        await TestSharedZeroMoveAndUniqueTavSwapAndLooseDataPruningAsync();
        await TestOverridesAndDataOnlySwitchModeAsync();
        await TestModSettingsLsxSyncWithBackupAsync();
        await TestInPlaceModVersionUpgradeReconcilesProfileAsync();
        await TestMultiVersionProfileCoexistenceAndInlineSwitchAsync();
    }

    private static async Task TestSharedZeroMoveAndUniqueTavSwapAndLooseDataPruningAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string sharedUuid = "11111111-aaaa-bbbb-cccc-000000000001";
        string profAUuid = "11111111-aaaa-bbbb-cccc-000000000002";
        string ovrAUuid = "84199668-9978-4142-86b7-efba18e9b557";
        string profBUuid = "11111111-aaaa-bbbb-cccc-000000000003";
        string uniqueTavUuid = "4cb0fd40-7212-4fe9-8733-9a8dbc6637ae";

        // Active Mods for Profile A: Shared, ProfileA-only, OverrideA, KAZSTRA unique_tav.pak
        string sharedPath = Path.Combine(sandbox.Settings.ModsFolder, "SharedMod.pak");
        TestPakBuilder.CreatePakV18(sharedPath, new[]
        {
            ("Mods/SharedMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("SharedMod", sharedUuid, "SharedMod")), TestPakBuilder.PayloadCompression.None)
        });
        DateTime sharedInitialWrite = File.GetLastWriteTimeUtc(sharedPath);

        string profAPath = Path.Combine(sandbox.Settings.ModsFolder, "ProfileAOnly.pak");
        TestPakBuilder.CreatePakV18(profAPath, new[]
        {
            ("Mods/ProfileAOnly/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ProfileAOnly", profAUuid, "ProfileAOnly")), TestPakBuilder.PayloadCompression.None)
        });

        string ovrAPath = Path.Combine(sandbox.Settings.ModsFolder, "ASTRL_Lifelike.pak");
        TestPakBuilder.CreatePakV18(ovrAPath, new[]
        {
            ("Mods/ASTRL_Lifelike/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ASTRL Lifelike", ovrAUuid, "ASTRL_Lifelike")), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/CharacterCreationPresets/Skin.lsx", "skin"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        string kavtActivePath = Path.Combine(sandbox.Settings.ModsFolder, "unique_tav.pak");
        TestPakBuilder.CreatePakV18(kavtActivePath, new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("KAVT - KAZSTRA Virtual Tav", uniqueTavUuid, "unique_tav")), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/Assets/kavt.lsx", "kavt_payload"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        string kavtHash = await HashService.ComputeFileSha256Async(kavtActivePath);

        // Adopt active PAKs
        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);

        // Also register an active LooseData mod (inside Data/Generated/Public/Shared/Custom/a.dds and Data/Public/MyLoose/b.lsx)
        string protectedSharedDir = Path.Combine(sandbox.Settings.DataFolder, "Generated", "Public", "Shared");
        string customDir = Path.Combine(protectedSharedDir, "Custom");
        Directory.CreateDirectory(customDir);
        string looseFile1 = Path.Combine(customDir, "a.dds");
        await File.WriteAllBytesAsync(looseFile1, new byte[] { 1, 2, 3 });
        ModEntry looseDataMod = await ModLibraryService.RegisterExistingLooseFolderAsync(customDir, TrackedFileTarget.DataFolder, "CustomLooseData", sandbox.Settings, sandbox.Db);

        // Put ProfileB-only PAK and Original unique_tav.pak into Vault (staged via temp -> BulkImport)
        string importStage = Path.Combine(sandbox.Root, "b_stage");
        TestPakBuilder.CreatePakV18(Path.Combine(importStage, "ProfileBOnly.pak"), new[]
        {
            ("Mods/ProfileBOnly/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("ProfileBOnly", profBUuid, "ProfileBOnly")), TestPakBuilder.PayloadCompression.None)
        });
        string origUniqueTmp = Path.Combine(importStage, "unique_tav.pak");
        TestPakBuilder.CreatePakV18(origUniqueTmp, new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("unique_tav", uniqueTavUuid, "unique_tav")), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/Assets/orig_utav.lsx", "original_utav_payload"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        string origUniqueHash = await HashService.ComputeFileSha256Async(origUniqueTmp);
        TestAssert.False(string.Equals(kavtHash, origUniqueHash, StringComparison.OrdinalIgnoreCase), "KAVT and Orig unique_tav have different hashes");

        await ModLibraryService.BulkImportFromBackupFolderAsync(importStage, sandbox.Settings, sandbox.Db, cache, moveInsteadOfCopy: true);

        ModEntry sharedMod = sandbox.Db.Mods.Single(m => m.Uuid == sharedUuid);
        ModEntry profAMod = sandbox.Db.Mods.Single(m => m.Uuid == profAUuid);
        ModEntry ovrAMod = sandbox.Db.Mods.Single(m => m.Uuid == ovrAUuid);
        ModEntry kavtMod = sandbox.Db.Mods.Single(m => m.ContentHash == kavtHash);
        ModEntry profBMod = sandbox.Db.Mods.Single(m => m.Uuid == profBUuid);
        ModEntry origUtavMod = sandbox.Db.Mods.Single(m => m.ContentHash == origUniqueHash);

        var profileA = new ModProfile
        {
            Name = "Profile A",
            ModIds = new List<string> { sharedMod.Id, profAMod.Id, ovrAMod.Id, kavtMod.Id, looseDataMod.Id }
        };
        var profileB = new ModProfile
        {
            Name = "Profile B",
            ModIds = new List<string> { sharedMod.Id, profBMod.Id, origUtavMod.Id }
        };
        sandbox.Db.Profiles.Add(profileA);
        sandbox.Db.Profiles.Add(profileB);
        sandbox.Db.ActiveProfileId = profileA.Id;

        // Build plan A -> B
        SwitchPlan planToB = await ProfileSwitchService.BuildSwitchPlanAsync(profileB, sandbox.Settings, sandbox.Db, cache);
        TestAssert.True(planToB.CanExecute, "Switch A->B has no conflicts");
        TestAssert.Equal(1, planToB.SharedCount, "SharedMod stays in place (0 I/O)");
        TestAssert.Equal(4, planToB.DeactivateCount, "ProfileAOnly + OverrideA + KAVT + LooseData move to Vault");
        TestAssert.Equal(2, planToB.ActivateCount, "ProfileBOnly + Orig unique_tav activate from Vault");

        SwitchExecutionResult execToB = await ProfileSwitchService.ExecuteSwitchPlanAsync(planToB, sandbox.Settings, sandbox.Db, cache, sandbox.Store);
        TestAssert.True(execToB.Success, "Switch A->B succeeded");

        // Verify SharedMod stayed in place untouched
        TestAssert.True(File.Exists(sharedPath), "SharedMod still active");
        TestAssert.Equal(sharedInitialWrite, File.GetLastWriteTimeUtc(sharedPath), "SharedMod timestamp unchanged");

        // Verify unique_tav.pak is now Original variant and KAVT is safely in Vault
        TestAssert.EqualIgnoreCase(origUniqueHash, await HashService.ComputeFileSha256Async(kavtActivePath), "Active unique_tav.pak is now Original variant");
        TestAssert.True(File.Exists(ModLibraryService.GetVaultPakPath(sandbox.Settings.VaultFolder, kavtMod)), "KAVT safely parked in Vault");

        // Verify LooseData moved to Vault, empty Custom dir pruned, protected Data/Generated/Public/Shared preserved!
        TestAssert.False(File.Exists(looseFile1), "LooseData file removed from Data/");
        TestAssert.False(Directory.Exists(customDir), "Empty Custom dir pruned");
        TestAssert.True(Directory.Exists(protectedSharedDir), "Protected Data/Generated/Public/Shared dir must be preserved");
        TestAssert.True(File.Exists(ModLibraryService.GetVaultTrackedFilePath(sandbox.Settings.VaultFolder, looseDataMod, looseDataMod.TrackedFiles[0])), "LooseData file parked in Vault");

        // Verify single-copy invariant across every mod
        AssertSingleCopyInvariant(sandbox);

        // Now switch B -> A and verify full restoration
        SwitchPlan planToA = await ProfileSwitchService.BuildSwitchPlanAsync(profileA, sandbox.Settings, sandbox.Db, cache);
        TestAssert.True(planToA.CanExecute, "Switch B->A has no conflicts");
        SwitchExecutionResult execToA = await ProfileSwitchService.ExecuteSwitchPlanAsync(planToA, sandbox.Settings, sandbox.Db, cache, sandbox.Store);
        TestAssert.True(execToA.Success, "Switch B->A succeeded");

        TestAssert.EqualIgnoreCase(kavtHash, await HashService.ComputeFileSha256Async(kavtActivePath), "KAVT unique_tav.pak restored");
        TestAssert.True(File.Exists(looseFile1), "LooseData file restored to Data/");
        TestAssert.True(File.Exists(ovrAPath), "OverrideA restored");
        TestAssert.True(File.Exists(profAPath), "ProfileAOnly restored");
        TestAssert.False(File.Exists(Path.Combine(sandbox.Settings.ModsFolder, "ProfileBOnly.pak")), "ProfileBOnly moved back to Vault");
        AssertSingleCopyInvariant(sandbox);
    }

    private static async Task TestOverridesAndDataOnlySwitchModeAsync()
    {
        using var sandbox = new TempSandbox();
        sandbox.Settings.SwitchMode = SwitchMode.OverridesAndDataOnly;
        var cache = new PakMetadataCache();

        string normalPak = Path.Combine(sandbox.Settings.ModsFolder, "NormalExtra.pak");
        TestPakBuilder.CreatePakV18(normalPak, new[]
        {
            ("Mods/NormalExtra/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("NormalExtra", "22222222-1111-1111-1111-111111111111", "NormalExtra")), TestPakBuilder.PayloadCompression.None)
        });
        string overridePak = Path.Combine(sandbox.Settings.ModsFolder, "OverrideExtra.pak");
        TestPakBuilder.CreatePakV18(overridePak, new[]
        {
            ("Public/Shared/foo.lsx", "x"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);

        var emptyTargetProfile = new ModProfile { Name = "Clean Profile", ModIds = new List<string>() };
        sandbox.Db.Profiles.Add(emptyTargetProfile);

        SwitchPlan plan = await ProfileSwitchService.BuildSwitchPlanAsync(emptyTargetProfile, sandbox.Settings, sandbox.Db, cache);
        SwitchExecutionResult res = await ProfileSwitchService.ExecuteSwitchPlanAsync(plan, sandbox.Settings, sandbox.Db, cache, sandbox.Store);
        TestAssert.True(res.Success, "OverridesAndDataOnly switch succeeded");

        TestAssert.True(File.Exists(normalPak), "Non-override PAK must stay in Mods/ under OverridesAndDataOnly mode");
        TestAssert.False(File.Exists(overridePak), "Override PAK must be moved to Vault under OverridesAndDataOnly mode");
    }

    private static async Task TestModSettingsLsxSyncWithBackupAsync()
    {
        using var sandbox = new TempSandbox();
        TestAssert.True(new AppSettings().SyncModSettingsLsxOnSwitch, "AppSettings.SyncModSettingsLsxOnSwitch defaults to true");
        TestAssert.True(sandbox.Settings.SyncModSettingsLsxOnSwitch, "Sandbox Settings inherits default SyncModSettingsLsxOnSwitch = true without manual flip");
        var cache = new PakMetadataCache();

        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.Settings.ModSettingsLsxPath)!);
        await File.WriteAllTextAsync(sandbox.Settings.ModSettingsLsxPath, """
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
                          <attribute id="MD5" type="LSString" value="abc" />
                          <attribute id="Name" type="LSString" value="GustavX" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="guid" value="cb555efe-2d9e-131f-8195-a89329d218ea" />
                          <attribute id="Version64" type="int64" value="145241946983020728" />
                        </node>
                      </children>
                    </node>
                  </children>
                </node>
              </region>
            </save>
            """);

        string modUuid = "33333333-1111-1111-1111-111111111111";
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "SyncedMod.pak"), new[]
        {
            ("Mods/SyncedMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("SyncedMod", modUuid, "SyncedMod")), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        ModEntry mod = sandbox.Db.Mods.Single();

        var profile = new ModProfile { Name = "LSX Profile", ModIds = new List<string> { mod.Id } };
        sandbox.Db.Profiles.Add(profile);

        SwitchPlan plan = await ProfileSwitchService.BuildSwitchPlanAsync(profile, sandbox.Settings, sandbox.Db, cache);
        SwitchExecutionResult res = await ProfileSwitchService.ExecuteSwitchPlanAsync(plan, sandbox.Settings, sandbox.Db, cache, sandbox.Store);
        TestAssert.True(res.Success, "Switch with default LSX sync succeeded");
        TestAssert.True(File.Exists(sandbox.Settings.ModSettingsLsxPath + ".bak"), "Backup .bak file must be created");

        List<ModSettingsEntry> lsxEntries = Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(1, lsxEntries.Count, "1 non-base mod written to modsettings.lsx by default");
        TestAssert.EqualIgnoreCase(modUuid, lsxEntries[0].Uuid, "Written UUID matches");

        // Verify one-time schema upgrade on legacy settings.json and respect for explicit uncheck on schema v2
        var store = new JsonStore(Path.Combine(sandbox.Root, "legacy_store"));
        Directory.CreateDirectory(store.DataDirectory);
        await File.WriteAllTextAsync(store.SettingsPath, """
            {
              "SyncModSettingsLsxOnSwitch": false
            }
            """);
        AppSettings upgraded = store.LoadSettings();
        TestAssert.True(upgraded.SyncModSettingsLsxOnSwitch, "Legacy settings.json without SettingsSchemaVersion upgrades SyncModSettingsLsxOnSwitch to true once");
        TestAssert.Equal(AppSettings.CurrentSettingsSchemaVersion, upgraded.SettingsSchemaVersion, "SettingsSchemaVersion upgraded to CurrentSettingsSchemaVersion");

        upgraded.SyncModSettingsLsxOnSwitch = false;
        store.SaveSettings(upgraded);
        AppSettings reloadedExplicitOff = store.LoadSettings();
        TestAssert.False(reloadedExplicitOff.SyncModSettingsLsxOnSwitch, "Explicit user opt-out on SettingsSchemaVersion 2 is preserved across reload");
    }

    private static async Task TestInPlaceModVersionUpgradeReconcilesProfileAsync()
    {
        // Case 1: In-place overwrite in Mods/ (like Hemowalker 1.0.0.2 -> 1.0.0.6)
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string hemoUuid = "1ee9875e-4631-7b69-2d16-e17f08e76d30";
        string otherUuid = "99999999-1111-2222-3333-444444444444";
        string hemoPakPath = Path.Combine(sandbox.Settings.ModsFolder, "Hemowalker_1ee9875e.pak");
        string otherPakPath = Path.Combine(sandbox.Settings.ModsFolder, "OtherMod.pak");

        TestPakBuilder.CreatePakV18(hemoPakPath, new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963970")), TestPakBuilder.PayloadCompression.None) // 1.0.0.2
        });
        TestPakBuilder.CreatePakV18(otherPakPath, new[]
        {
            ("Mods/OtherMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("OtherMod", otherUuid, "OtherMod")), TestPakBuilder.PayloadCompression.None)
        });

        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        ModEntry hemo1002 = sandbox.Db.Mods.Single(m => m.Uuid == hemoUuid);
        ModEntry otherMod = sandbox.Db.Mods.Single(m => m.Uuid == otherUuid);

        var targetProfile = new ModProfile
        {
            Name = "MyModding",
            ModIds = new List<string> { hemo1002.Id }
        };
        var secondProfile = new ModProfile
        {
            Name = "CoopPack",
            ModIds = new List<string> { hemo1002.Id, otherMod.Id }
        };
        sandbox.Db.Profiles.Add(targetProfile);
        sandbox.Db.Profiles.Add(secondProfile);
        sandbox.Db.ActiveProfileId = secondProfile.Id;

        // Replace Hemowalker.pak on disk with v1.0.0.6 BEFORE running ScanAndAdoptActiveModsAsync
        TestPakBuilder.CreatePakV18(hemoPakPath, new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963974")), TestPakBuilder.PayloadCompression.None), // 1.0.0.6
            ("Public/Hemowalker/extra.txt", "v6"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        // Calling BuildSwitchPlanAsync directly must auto-adopt 1.0.0.6, repair MyModding, and succeed with 0 missing
        SwitchPlan plan = await ProfileSwitchService.BuildSwitchPlanAsync(targetProfile, sandbox.Settings, sandbox.Db, cache);
        TestAssert.True(plan.CanExecute, "Switch plan has no conflicts");
        TestAssert.Equal(0, plan.MissingCount, "Hemowalker must not be marked Missing when 1.0.0.6 is active on disk");
        TestAssert.Equal(1, plan.UpgradedMods.Count, "Plan reports 1 automatic profile mod upgrade");
        TestAssert.Equal("1.0.0.2", plan.UpgradedMods[0].OldVersion, "OldVersion is 1.0.0.2");
        TestAssert.Equal("1.0.0.6", plan.UpgradedMods[0].NewVersion, "NewVersion is 1.0.0.6");
        TestAssert.Equal(SwitchActionType.StayInPlace, plan.Actions.Single(a => a.DisplayName == "Hemowalker").ActionType, "Upgraded Hemowalker stays in place");

        SwitchExecutionResult execRes = await ProfileSwitchService.ExecuteSwitchPlanAsync(plan, sandbox.Settings, sandbox.Db, cache, sandbox.Store);
        TestAssert.True(execRes.Success, "Switch succeeds cleanly with upgraded Hemowalker 1.0.0.6");

        List<ModSettingsEntry> lsxAfter = Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(1, lsxAfter.Count, "modsettings.lsx contains Hemowalker");
        TestAssert.Equal("36028797018963974", lsxAfter[0].Version64, "modsettings.lsx uses upgraded 1.0.0.6 Version64");

        // Now run ScanAndAdoptActiveModsAsync -> reconciles secondProfile (1.0.0.2 -> 1.0.0.6) and prunes obsolete Missing 1.0.0.2 entry
        var startupUpgrades = new List<ProfileModUpgradeRecord>();
        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache, upgradedProfileMods: startupUpgrades);
        TestAssert.Equal(1, startupUpgrades.Count, "Scan reconciles remaining CoopPack profile to 1.0.0.6");
        TestAssert.Equal("CoopPack", startupUpgrades[0].ProfileName, "Upgraded profile is CoopPack");
        TestAssert.False(sandbox.Db.Mods.Any(m => m.Id == hemo1002.Id), "Superseded unreferenced Missing 1.0.0.2 entry pruned from library");
        TestAssert.Equal(1, sandbox.Db.Mods.Count(m => m.Uuid == hemoUuid), "Exactly one Hemowalker entry (1.0.0.6) remains");

        // Case 2: Multi-version coexistence — old 1.0.0.2 in Vault, newer 1.0.0.6 Active -> profile pinning Vault 1.0.0.2 keeps 1.0.0.2 pinned!
        // Switching to that profile parks 1.0.0.6 in Vault and activates 1.0.0.2 cleanly.
        using var vaultBox = new TempSandbox();
        var vaultCache = new PakMetadataCache();
        string stageOld = Path.Combine(vaultBox.Root, "old_stage");
        Directory.CreateDirectory(stageOld);
        TestPakBuilder.CreatePakV18(Path.Combine(stageOld, "Hemowalker.pak"), new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963970")), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.BulkImportFromBackupFolderAsync(stageOld, vaultBox.Settings, vaultBox.Db, vaultCache, moveInsteadOfCopy: true);
        ModEntry oldInVault = vaultBox.Db.Mods.Single();
        var profVaultRef = new ModProfile { Name = "VaultRefProfile", ModIds = new List<string> { oldInVault.Id } };
        vaultBox.Db.Profiles.Add(profVaultRef);

        // Place newer 1.0.0.6 active in Mods/
        TestPakBuilder.CreatePakV18(Path.Combine(vaultBox.Settings.ModsFolder, "Hemowalker.pak"), new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963974")), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.ScanAndAdoptActiveModsAsync(vaultBox.Settings, vaultBox.Db, vaultCache);
        TestAssert.Equal(oldInVault.Id, profVaultRef.ModIds.Single(), "Vault-pinned 1.0.0.2 remains pinned in VaultRefProfile");

        SwitchPlan vaultPinnedPlan = await ProfileSwitchService.BuildSwitchPlanAsync(profVaultRef, vaultBox.Settings, vaultBox.Db, vaultCache);
        TestAssert.Equal(0, vaultPinnedPlan.UpgradedMods.Count, "Profile intentionally pinning Vault 1.0.0.2 is NOT auto-upgraded");
        TestAssert.Equal(SwitchActionType.ActivateFromVault, vaultPinnedPlan.Actions.Single(a => a.ModId == oldInVault.Id).ActionType, "Pinned 1.0.0.2 activates from Vault");
        TestAssert.Equal(SwitchActionType.MoveToVault, vaultPinnedPlan.Actions.Single(a => a.ModId != oldInVault.Id).ActionType, "Active 1.0.0.6 moves safely to Vault");

        SwitchExecutionResult vaultPinnedRes = await ProfileSwitchService.ExecuteSwitchPlanAsync(vaultPinnedPlan, vaultBox.Settings, vaultBox.Db, vaultCache, vaultBox.Store);
        TestAssert.True(vaultPinnedRes.Success, "Switch to Vault-pinned older version succeeds cleanly");
        AssertSingleCopyInvariant(vaultBox);

        // Case 3: Intentional variant safety — "unique_tav" must NEVER be auto-replaced by "KAVT - KAZSTRA Virtual Tav" sharing UUID + PakFileName
        using var variantBox = new TempSandbox();
        var variantCache = new PakMetadataCache();
        string utavUuid = "4cb0fd40-7212-4fe9-8733-9a8dbc6637ae";
        string stageOrig = Path.Combine(variantBox.Root, "orig_utav");
        Directory.CreateDirectory(stageOrig);
        string origUtavStage = Path.Combine(stageOrig, "unique_tav.pak");
        TestPakBuilder.CreatePakV18(origUtavStage, new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("unique_tav", utavUuid, "unique_tav", "36028797018963968")), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.BulkImportFromBackupFolderAsync(stageOrig, variantBox.Settings, variantBox.Db, variantCache, moveInsteadOfCopy: true);
        ModEntry origEntry = variantBox.Db.Mods.Single();
        // Simulate origEntry files deleted (Missing) while KAVT is active in Mods/
        File.Delete(ModLibraryService.GetVaultPakPath(variantBox.Settings.VaultFolder, origEntry));

        TestPakBuilder.CreatePakV18(Path.Combine(variantBox.Settings.ModsFolder, "unique_tav.pak"), new[]
        {
            ("Mods/unique_tav/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("KAVT - KAZSTRA Virtual Tav", utavUuid, "unique_tav", "36028797018963974")), TestPakBuilder.PayloadCompression.None)
        });
        var origProfile = new ModProfile { Name = "OrigUtavProfile", ModIds = new List<string> { origEntry.Id } };
        variantBox.Db.Profiles.Add(origProfile);

        SwitchPlan variantPlan = await ProfileSwitchService.BuildSwitchPlanAsync(origProfile, variantBox.Settings, variantBox.Db, variantCache);
        TestAssert.Equal(0, variantPlan.UpgradedMods.Count, "Distinct variant KAVT must NEVER auto-replace unique_tav even when Missing");
        TestAssert.Equal(1, variantPlan.MissingCount, "Missing unique_tav remains flagged as Missing rather than silently swapped to KAVT");
    }

    private static async Task TestMultiVersionProfileCoexistenceAndInlineSwitchAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string hemoUuid = "1ee9875e-4631-7b69-2d16-e17f08e76d30";
        string otherUuid = "88888888-1111-2222-3333-444444444444";

        // 1. Seed 1.0.0.2 in Vault (Profile A) and 1.0.0.6 + OtherMod Active (Profile B)
        string stageV2 = Path.Combine(sandbox.Root, "stage_v2");
        Directory.CreateDirectory(stageV2);
        TestPakBuilder.CreatePakV18(Path.Combine(stageV2, "Hemowalker.pak"), new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963970")), TestPakBuilder.PayloadCompression.None),
            ("Public/Hemowalker/ver.txt", "v2"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.BulkImportFromBackupFolderAsync(stageV2, sandbox.Settings, sandbox.Db, cache, moveInsteadOfCopy: true);
        ModEntry hemoV2 = sandbox.Db.Mods.Single(m => m.VersionString == "1.0.0.2");

        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "Hemowalker.pak"), new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963974")), TestPakBuilder.PayloadCompression.None),
            ("Public/Hemowalker/ver.txt", "v6"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, "OtherMod.pak"), new[]
        {
            ("Mods/OtherMod/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("OtherMod", otherUuid, "OtherMod")), TestPakBuilder.PayloadCompression.None)
        });
        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        ModEntry hemoV6 = sandbox.Db.Mods.Single(m => m.VersionString == "1.0.0.6");
        ModEntry otherMod = sandbox.Db.Mods.Single(m => m.Uuid == otherUuid);

        var profA = new ModProfile
        {
            Name = "CoopOlder",
            LinkedOrderJsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "CoopOlder.json"),
            ModIds = new List<string> { hemoV2.Id, otherMod.Id }
        };
        var profB = new ModProfile
        {
            Name = "SoloNewer",
            LinkedOrderJsonPath = Path.Combine(sandbox.Settings.OrdersFolder, "SoloNewer.json"),
            ModIds = new List<string> { hemoV6.Id, otherMod.Id }
        };
        sandbox.Db.Profiles.Add(profA);
        sandbox.Db.Profiles.Add(profB);
        sandbox.Db.ActiveProfileId = profB.Id;

        List<ModEntry> available = ModLibraryService.GetAvailableVersionsForMod(hemoV2, sandbox.Db);
        TestAssert.Equal(2, available.Count, "GetAvailableVersionsForMod returns both versions");
        TestAssert.Equal("1.0.0.6", available[0].VersionString, "Newest version listed first");
        TestAssert.Equal("1.0.0.2", available[1].VersionString, "Older Vault version listed second");

        // 2. Inline switch on INACTIVE Profile A (1.0.0.2 -> 1.0.0.6) preserves order index and doesn't disturb Active disk state
        var resInactive = ModLibraryService.SwitchProfileModVersion(profA, hemoV2.Id, hemoV6.Id, sandbox.Settings, sandbox.Db);
        TestAssert.True(resInactive.Changed && !resInactive.SwappedOnDisk, "Inactive profile switched version metadata without disk swap");
        TestAssert.Equal(hemoV6.Id, profA.ModIds[0], "Profile A replaced version at exact load-order index 0");
        TestAssert.Equal(otherMod.Id, profA.ModIds[1], "Profile A kept OtherMod at index 1");
        TestAssert.Equal(ModLocation.Vault, hemoV2.Location, "1.0.0.2 remains cleanly in Vault");
        TestAssert.Equal(ModLocation.Active, hemoV6.Location, "1.0.0.6 remains Active");

        // Switch Profile A back to 1.0.0.2
        _ = ModLibraryService.SwitchProfileModVersion(profA, hemoV6.Id, hemoV2.Id, sandbox.Settings, sandbox.Db);
        TestAssert.Equal(hemoV2.Id, profA.ModIds[0], "Profile A reverted back to 1.0.0.2 cleanly");

        // 3. Inline switch on ACTIVE Profile B (1.0.0.6 -> 1.0.0.2) parks 1.0.0.6 in Vault, activates 1.0.0.2, updates modsettings.lsx
        var resActive = ModLibraryService.SwitchProfileModVersion(profB, hemoV6.Id, hemoV2.Id, sandbox.Settings, sandbox.Db);
        TestAssert.True(resActive.Changed && resActive.SwappedOnDisk, "Active profile swapped files via Vault");
        TestAssert.Equal(ModLocation.Vault, hemoV6.Location, "Replaced 1.0.0.6 moved cleanly to Vault");
        TestAssert.Equal(ModLocation.Active, hemoV2.Location, "Chosen 1.0.0.2 activated in Mods/");
        List<ModSettingsEntry> lsx = Bg3LoadOrderService.ReadModSettingsLsx(sandbox.Settings.ModSettingsLsxPath);
        TestAssert.Equal("36028797018963970", lsx.First(e => e.Uuid == hemoUuid).Version64, "modsettings.lsx updated to 1.0.0.2 Version64");
        AssertSingleCopyInvariant(sandbox);

        // 4. Import a 3rd version (1.0.0.7) active into Profile B via ArchiveImportService -> parks 1.0.0.2 into Vault (never deleted/Missing!)
        string stageV7Pak = Path.Combine(sandbox.Root, "Hemowalker.pak");
        TestPakBuilder.CreatePakV18(stageV7Pak, new[]
        {
            ("Mods/Hemowalker/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Hemowalker", hemoUuid, "Hemowalker", "36028797018963975")), TestPakBuilder.PayloadCompression.None),
            ("Public/Hemowalker/ver.txt", "v7"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        ArchiveImportPlan importPlan = await ArchiveImportService.InspectDropAsync(stageV7Pak, sandbox.Settings, sandbox.Db);
        try
        {
            ArchiveImportResult importRes = await ArchiveImportService.CommitImportAsync(
                importPlan,
                profB.Id,
                installActiveNow: true,
                sandbox.Settings,
                sandbox.Db);
            TestAssert.Equal(0, importRes.Errors.Count, "Importing 1.0.0.7 active succeeds");
        }
        finally
        {
            ArchiveImportService.CleanupStaging(importPlan);
        }

        ModEntry hemoV7 = sandbox.Db.Mods.Single(m => m.VersionString == "1.0.0.7");
        TestAssert.Equal(ModLocation.Vault, hemoV2.Location, "Displaced 1.0.0.2 was parked safely in Vault (still usable by Profile A)");
        TestAssert.Equal(ModLocation.Active, hemoV7.Location, "Newly imported 1.0.0.7 is Active");
        TestAssert.Equal(hemoV2.Id, profA.ModIds[0], "Profile A still pins 1.0.0.2");
        TestAssert.Equal(hemoV7.Id, profB.ModIds[0], "Profile B now pins 1.0.0.7 cleanly without duplicate-PAK conflict");
        TestAssert.Equal(3, ModLibraryService.GetAvailableVersionsForMod(hemoV7, sandbox.Db).Count, "All 3 versions coexist cleanly");
        AssertSingleCopyInvariant(sandbox);
    }

    private static void AssertSingleCopyInvariant(TempSandbox sandbox)
    {
        foreach (ModEntry mod in sandbox.Db.Mods)
        {
            if (!string.IsNullOrWhiteSpace(mod.PakFileName))
            {
                string activePak = ModLibraryService.GetActivePakPath(sandbox.Settings, mod);
                string vaultPak = ModLibraryService.GetVaultPakPath(sandbox.Settings.VaultFolder, mod);
                string expectedPakSha = mod.EffectivePakSha256 ?? mod.ContentHash;
                bool inActive = File.Exists(activePak) &&
                                string.Equals(HashService.ComputeFileSha256(activePak), expectedPakSha, StringComparison.OrdinalIgnoreCase);
                bool inVault = File.Exists(vaultPak);
                TestAssert.True(inActive ^ inVault, $"Mod '{mod.DisplayName}' must exist in EXACTLY one location (active={inActive}, vault={inVault}).");
            }

            foreach (TrackedFileRecord tf in mod.TrackedFiles)
            {
                string activeFile = ModLibraryService.GetActiveTrackedFilePath(sandbox.Settings, tf);
                string vaultFile = ModLibraryService.GetVaultTrackedFilePath(sandbox.Settings.VaultFolder, mod, tf);
                TestAssert.True(File.Exists(activeFile) ^ File.Exists(vaultFile), $"Tracked file '{tf.RelativePath}' must exist in EXACTLY one location.");
            }
        }
    }
}
