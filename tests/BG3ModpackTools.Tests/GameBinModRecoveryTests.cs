using System.Security.Cryptography;
using System.Text;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class GameBinModRecoveryTests
{
    private static string ShaHex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static readonly byte[] ProxyBinkBytes = Encoding.ASCII.GetBytes("PROXY_DLL_LOADER_bink2w64_original_NativeMods_stub_binary");
    private static readonly byte[] VanillaBinkBytesV1 = Encoding.ASCII.GetBytes("VANILLA_RAD_GAME_TOOLS_BINK2_V1_0000000000000000000000000000");
    private static readonly byte[] VanillaBinkBytesV2 = Encoding.ASCII.GetBytes("VANILLA_RAD_GAME_TOOLS_BINK2_PATCH8_V2_00000000000000000000");
    private static readonly byte[] WasdDllBytes = Encoding.ASCII.GetBytes("WASD_NATIVE_PLUGIN_BINARY");
    private static readonly byte[] TtpcDllBytes = Encoding.ASCII.GetBytes("TTPC_NATIVE_PLUGIN_BINARY");

    public static async Task RunAllAsync()
    {
        await AutoDiscovery_AdoptsGameBinMods_AttachesCompanionOrParksUnassignedToVaultAsync();
        DiscoverAndAdopt_WhenGameIsRunning_DoesNotThrowAndLeavesUnassignedActive();
        VanillaOriginalGuard_RejectsProxyOnReinstall_RecoversCanonicalAndCleansLegacyDupes();
        GogVerifySimulation_DetectsRevertedBinkAndMissingDll_RepairsFromVaultWhilePreservingToml();
        MoveToVaultAndUninstall_RestoreVanillaFromCanonicalVaultWithoutDeletingVaultOriginal();
    }

    private static async Task AutoDiscovery_AdoptsGameBinMods_AttachesCompanionOrParksUnassignedToVaultAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        // Active profile already contains TrueThirdPersonCamera.pak (matching Native TrueThirdPersonCamera.dll),
        // but does NOT contain BG3WASD!
        string ttpcPakPath = Path.Combine(sandbox.Settings.ModsFolder, "TrueThirdPersonCamera.pak");
        TestPakBuilder.CreatePakV18(ttpcPakPath, new[]
        {
            ("Mods/TrueThirdPersonCamera/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("True Third-Person Camera", "6e84559a-1b7a-4441-bfc6-c2bae5538491", "TrueThirdPersonCamera")), TestPakBuilder.PayloadCompression.None)
        });
        PakInfo ttpcInfo = LspkPakReader.ReadPakInfo(ttpcPakPath);
        ModEntry ttpcPakMod = ModLibraryService.CreatePakModEntry(ttpcInfo, HashService.ComputeFileSha256(ttpcPakPath), sandbox.Db, ModLocation.Active);
        sandbox.Db.Mods.Add(ttpcPakMod);

        var profile = new ModProfile { Name = "TTPC Profile", ModIds = new List<string> { ttpcPakMod.Id } };
        sandbox.Db.Profiles.Add(profile);
        sandbox.Db.ActiveProfileId = profile.Id;

        string binDir = Path.Combine(sandbox.Settings.GameFolder, "bin");
        string nativeDir = Path.Combine(binDir, "NativeMods");
        Directory.CreateDirectory(nativeDir);

        await File.WriteAllBytesAsync(Path.Combine(binDir, "bink2w64.dll"), ProxyBinkBytes);
        await File.WriteAllBytesAsync(Path.Combine(binDir, "bink2w64_original.dll"), VanillaBinkBytesV1);
        await File.WriteAllBytesAsync(Path.Combine(nativeDir, "TrueThirdPersonCamera.dll"), TtpcDllBytes);
        await File.WriteAllBytesAsync(Path.Combine(nativeDir, "BG3WASD.dll"), WasdDllBytes);
        await File.WriteAllTextAsync(Path.Combine(nativeDir, "BG3WASD.toml"), "enabled = true\n");

        var (adopted, _) = await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        TestAssert.Equal(3, adopted, "Auto-discovered Native Mod Loader + TTPC Native + WASD");

        ModEntry ttpcNative = sandbox.Db.Mods.Single(m => m.TrackedFiles.Any(tf => tf.RelativePath.Equals("bin/NativeMods/TrueThirdPersonCamera.dll", StringComparison.OrdinalIgnoreCase)));
        ModEntry nml = sandbox.Db.Mods.Single(m => m.TrackedFiles.Any(tf => tf.RelativePath.Equals("bin/bink2w64.dll", StringComparison.OrdinalIgnoreCase)));
        ModEntry wasd = sandbox.Db.Mods.Single(m => m.TrackedFiles.Any(tf => tf.RelativePath.Equals("bin/NativeMods/BG3WASD.dll", StringComparison.OrdinalIgnoreCase)));

        TestAssert.True(profile.ModIds.Contains(ttpcNative.Id), "TTPC Native auto-attached to active profile matching companion .pak");
        TestAssert.True(profile.ModIds.Contains(nml.Id), "Native Mod Loader auto-attached because active profile uses a NativeMods plugin");
        TestAssert.Equal(ModLocation.Active, ttpcNative.Location, "Attached TTPC Native remains Active");
        TestAssert.Equal(ModLocation.Active, nml.Location, "Attached Native Mod Loader remains Active");

        // Unassigned WASD was NOT in active profile -> moved cleanly to Vault!
        TestAssert.False(profile.ModIds.Contains(wasd.Id), "Unassigned WASD is not forced into active profile");
        TestAssert.Equal(ModLocation.Vault, wasd.Location, "Unassigned discovered loose mod automatically moved to Vault");
        TestAssert.False(File.Exists(Path.Combine(nativeDir, "BG3WASD.dll")), "BG3WASD.dll moved out of active Game/bin/NativeMods");
        TestAssert.False(File.Exists(Path.Combine(nativeDir, "BG3WASD.toml")), "BG3WASD.toml moved to Vault with WASD");

        // Canonical vanilla original recovered safely from bink2w64_original.dll
        CanonicalOriginalFileRecord? canon = GameBinModService.FindCanonicalOriginal(sandbox.Db, TrackedFileTarget.GameFolder, GameBinModService.Bink2RelPath);
        TestAssert.True(canon is not null, "Canonical vanilla bink2w64.dll captured in Vault\\_originals\\");
        string canonFull = GameBinModService.GetCanonicalOriginalVaultPath(sandbox.Settings.VaultFolder, TrackedFileTarget.GameFolder, GameBinModService.Bink2RelPath);
        TestAssert.EqualIgnoreCase(ShaHex(VanillaBinkBytesV1), HashService.ComputeFileSha256(canonFull), "Vault\\_originals\\ holds true vanilla bytes, NOT proxy");
    }

    private static void VanillaOriginalGuard_RejectsProxyOnReinstall_RecoversCanonicalAndCleansLegacyDupes()
    {
        using var sandbox = new TempSandbox();
        string binDir = Path.Combine(sandbox.Settings.GameFolder, "bin");
        Directory.CreateDirectory(binDir);

        string activeBink = Path.Combine(binDir, "bink2w64.dll");
        string binkOrigHelper = Path.Combine(binDir, "bink2w64_original.dll");
        string legacyOrig1 = Path.Combine(binDir, "bink2w64.dll.bg3mpm_orig");
        string legacyOrig2 = Path.Combine(binDir, "bink2w64.dll.bg3mpm_orig2");

        // Simulate a real user scenario where NML proxy is already on disk alongside .bg3mpm_orig and .bg3mpm_orig2!
        File.WriteAllBytes(activeBink, ProxyBinkBytes);
        File.WriteAllBytes(binkOrigHelper, VanillaBinkBytesV1);
        File.WriteAllBytes(legacyOrig1, VanillaBinkBytesV1);
        File.WriteAllBytes(legacyOrig2, ProxyBinkBytes); // previously contaminated .orig2!

        string proxySha = HashService.ComputeFileSha256(activeBink);
        string vanillaSha = HashService.ComputeFileSha256(legacyOrig1);

        var rec = new TrackedFileRecord
        {
            Target = TrackedFileTarget.GameFolder,
            RelativePath = GameBinModService.Bink2RelPath,
            FileSizeBytes = ProxyBinkBytes.Length,
            Sha256 = proxySha
        };

        var newNmlMod = new ModEntry
        {
            Id = "nml-reinstall-test",
            Kind = ModKind.LooseGame,
            DisplayName = "Native Mod Loader",
            ContentHash = proxySha,
            TrackedFiles = new List<TrackedFileRecord> { rec }
        };
        sandbox.Db.Mods.Add(newNmlMod);

        // Reinstall NML while proxy bink2w64.dll is ALREADY on disk!
        GameBinModService.PrepareActiveTrackedFileReplacement(
            activeBink,
            rec,
            proxySha,
            newNmlMod,
            sandbox.Settings,
            sandbox.Db);

        int cleaned = GameBinModService.CleanupRedundantLegacyOriginals(sandbox.Settings, sandbox.Db);
        TestAssert.True(cleaned >= 1, "Cleaned contaminated/duplicate legacy .bg3mpm_orig2");
        TestAssert.False(File.Exists(legacyOrig2), "No .bg3mpm_orig2 clutter left on disk");

        CanonicalOriginalFileRecord? canon = GameBinModService.FindCanonicalOriginal(sandbox.Db, TrackedFileTarget.GameFolder, GameBinModService.Bink2RelPath);
        TestAssert.True(canon is not null, "Canonical vanilla original recorded");
        TestAssert.EqualIgnoreCase(vanillaSha, canon!.Sha256, "Canonical original equals true vanilla (NEVER proxy)");
        TestAssert.True(newNmlMod.ReplacedOriginalFiles.Any(r =>
            r.RelativePath.Equals(GameBinModService.Bink2RelPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Sha256, vanillaSha, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(r.VaultOriginalRelativePath)),
            "ModEntry links canonical Vault original");
    }

    private static void GogVerifySimulation_DetectsRevertedBinkAndMissingDll_RepairsFromVaultWhilePreservingToml()
    {
        using var sandbox = new TempSandbox();
        string binDir = Path.Combine(sandbox.Settings.GameFolder, "bin");
        string nativeDir = Path.Combine(binDir, "NativeMods");
        Directory.CreateDirectory(nativeDir);

        // Initial clean install of NML + WASD
        string activeBink = Path.Combine(binDir, "bink2w64.dll");
        File.WriteAllBytes(activeBink, VanillaBinkBytesV1);
        string vanillaShaV1 = HashService.ComputeFileSha256(activeBink);

        var nmlBinkRec = new TrackedFileRecord
        {
            Target = TrackedFileTarget.GameFolder,
            RelativePath = GameBinModService.Bink2RelPath,
            FileSizeBytes = ProxyBinkBytes.Length,
            Sha256 = ShaHex(ProxyBinkBytes)
        };
        var nmlOrigRec = new TrackedFileRecord
        {
            Target = TrackedFileTarget.GameFolder,
            RelativePath = GameBinModService.Bink2OriginalRelPath,
            FileSizeBytes = VanillaBinkBytesV1.Length,
            Sha256 = vanillaShaV1
        };
        var nmlMod = new ModEntry
        {
            Id = "nml-01",
            Kind = ModKind.LooseGame,
            DisplayName = "Native Mod Loader",
            Location = ModLocation.Active,
            TrackedFiles = new List<TrackedFileRecord> { nmlBinkRec, nmlOrigRec }
        };

        GameBinModService.PrepareActiveTrackedFileReplacement(activeBink, nmlBinkRec, nmlBinkRec.Sha256, nmlMod, sandbox.Settings, sandbox.Db);
        File.WriteAllBytes(activeBink, ProxyBinkBytes);
        File.WriteAllBytes(Path.Combine(binDir, "bink2w64_original.dll"), VanillaBinkBytesV1);
        sandbox.Db.Mods.Add(nmlMod);
        GameBinModService.SyncRecoveryMirrorForMod(nmlMod, sandbox.Settings);

        string wasdDll = Path.Combine(nativeDir, "BG3WASD.dll");
        string wasdToml = Path.Combine(nativeDir, "BG3WASD.toml");
        File.WriteAllBytes(wasdDll, WasdDllBytes);
        File.WriteAllText(wasdToml, "default = true\n");
        var wasdMod = new ModEntry
        {
            Id = "wasd-01",
            Kind = ModKind.LooseGame,
            DisplayName = "WASD Character Movement",
            Location = ModLocation.Active,
            TrackedFiles = new List<TrackedFileRecord>
            {
                new() { Target = TrackedFileTarget.GameFolder, RelativePath = "bin/NativeMods/BG3WASD.dll", FileSizeBytes = WasdDllBytes.Length, Sha256 = HashService.ComputeFileSha256(wasdDll) },
                new() { Target = TrackedFileTarget.GameFolder, RelativePath = "bin/NativeMods/BG3WASD.toml", FileSizeBytes = new FileInfo(wasdToml).Length, Sha256 = HashService.ComputeFileSha256(wasdToml) }
            }
        };
        sandbox.Db.Mods.Add(wasdMod);
        GameBinModService.SyncRecoveryMirrorForMod(wasdMod, sandbox.Settings);

        var profile = new ModProfile { Name = "Gameplay", ModIds = new List<string> { nmlMod.Id, wasdMod.Id } };
        sandbox.Db.Profiles.Add(profile);
        sandbox.Db.ActiveProfileId = profile.Id;

        // Simulate user editing BG3WASD.toml
        File.WriteAllText(wasdToml, "user_custom_walk_speed = 0.42\n");

        // Simulate GOG Verify & Repair:
        // 1) Overwrites bin/bink2w64.dll with newer vanilla Bink2
        // 2) Deletes bin/NativeMods/BG3WASD.dll (but user's BG3WASD.toml survives!)
        File.WriteAllBytes(activeBink, VanillaBinkBytesV2);
        File.Delete(wasdDll);

        GameBinHealthReport healthBefore = GameBinModService.InspectHealth(sandbox.Settings, sandbox.Db);
        TestAssert.True(healthBefore.HasDamage, "GOG Verify damage detected");
        TestAssert.Equal(2, healthBefore.DamagedMods.Count, "Both NML and WASD flagged damaged");
        TestAssert.True(healthBefore.DamagedMods.All(d => d.CanRepairFromVault), "Both mods repairable from Vault recovery mirror");
        TestAssert.True(healthBefore.DamagedMods.Any(d => d.Issues.Any(i => i.Kind == GameBinFileIssueKind.RevertedToVanilla)), "bink2w64.dll flagged RevertedToVanilla");
        TestAssert.True(healthBefore.DamagedMods.Any(d => d.Issues.Any(i => i.Kind == GameBinFileIssueKind.MissingOnDisk)), "BG3WASD.dll flagged MissingOnDisk");

        // Also check EvaluateModLocation noticed drift!
        TestAssert.Equal(ModLocation.Partial, ModLibraryService.EvaluateModLocation(sandbox.Settings, nmlMod), "EvaluateModLocation catches reverted bink2w64.dll");

        // 1-click Repair!
        GameBinRepairResult repairRes = GameBinModService.RepairDamagedGameBinMods(
            healthBefore.DamagedMods.Select(d => d.Mod),
            sandbox.Settings,
            sandbox.Db);

        TestAssert.Equal(2, repairRes.RepairedModCount, "Repaired both NML and WASD");
        TestAssert.True(repairRes.UpdatedCanonicalVanillaBink2, "Updated canonical Vault\\_originals\\ to newer post-Verify vanilla Bink2");
        TestAssert.Equal(1, repairRes.PreservedConfigCount, "Preserved existing BG3WASD.toml");
        TestAssert.EqualIgnoreCase(ShaHex(ProxyBinkBytes), HashService.ComputeFileSha256(activeBink), "Restored proxy bink2w64.dll");
        TestAssert.EqualIgnoreCase(ShaHex(VanillaBinkBytesV2), HashService.ComputeFileSha256(Path.Combine(binDir, "bink2w64_original.dll")), "Updated bink2w64_original.dll to newest post-Verify vanilla");
        TestAssert.EqualIgnoreCase(ShaHex(WasdDllBytes), HashService.ComputeFileSha256(wasdDll), "Restored BG3WASD.dll from Vault recovery");
        TestAssert.Equal("user_custom_walk_speed = 0.42\n", File.ReadAllText(wasdToml), "User's edited BG3WASD.toml was NOT overwritten");

        GameBinHealthReport healthAfter = GameBinModService.InspectHealth(sandbox.Settings, sandbox.Db);
        TestAssert.False(healthAfter.HasDamage, "No remaining damage after 1-click Repair");
    }

    private static void MoveToVaultAndUninstall_RestoreVanillaFromCanonicalVaultWithoutDeletingVaultOriginal()
    {
        using var sandbox = new TempSandbox();
        string binDir = Path.Combine(sandbox.Settings.GameFolder, "bin");
        Directory.CreateDirectory(binDir);
        string activeBink = Path.Combine(binDir, "bink2w64.dll");
        File.WriteAllBytes(activeBink, VanillaBinkBytesV1);
        string vanillaSha = HashService.ComputeFileSha256(activeBink);

        var rec = new TrackedFileRecord
        {
            Target = TrackedFileTarget.GameFolder,
            RelativePath = GameBinModService.Bink2RelPath,
            FileSizeBytes = ProxyBinkBytes.Length,
            Sha256 = ShaHex(ProxyBinkBytes)
        };
        var nmlMod = new ModEntry
        {
            Id = "nml-canon-restore",
            Kind = ModKind.LooseGame,
            DisplayName = "Native Mod Loader",
            Location = ModLocation.Active,
            TrackedFiles = new List<TrackedFileRecord> { rec }
        };
        sandbox.Db.Mods.Add(nmlMod);

        GameBinModService.PrepareActiveTrackedFileReplacement(activeBink, rec, rec.Sha256, nmlMod, sandbox.Settings, sandbox.Db);
        File.WriteAllBytes(activeBink, ProxyBinkBytes);
        GameBinModService.SyncRecoveryMirrorForMod(nmlMod, sandbox.Settings);

        string canonVaultFile = GameBinModService.GetCanonicalOriginalVaultPath(sandbox.Settings.VaultFolder, TrackedFileTarget.GameFolder, GameBinModService.Bink2RelPath);
        TestAssert.True(File.Exists(canonVaultFile), "Vault\\_originals\\ file created");

        // Move to Vault -> restores vanilla bink2w64.dll AND preserves Vault\_originals\!
        ModLibraryService.MoveModToVault(nmlMod, sandbox.Settings, sandbox.Db);
        TestAssert.Equal(ModLocation.Vault, nmlMod.Location, "NML moved cleanly to Vault");
        TestAssert.EqualIgnoreCase(vanillaSha, HashService.ComputeFileSha256(activeBink), "Vanilla bink2w64.dll restored to bin/");
        TestAssert.True(File.Exists(canonVaultFile), "Vault\\_originals\\ canonical copy stays safe in Vault forever");
        TestAssert.False(File.Exists(activeBink + ".bg3mpm_orig"), "No .bg3mpm_orig left on disk while disabled");

        // Re-activate & Uninstall -> still works cleanly and removes recovery mirror!
        ModLibraryService.ActivateModFromVault(nmlMod, sandbox.Settings, sandbox.Db);
        TestAssert.EqualIgnoreCase(ShaHex(ProxyBinkBytes), HashService.ComputeFileSha256(activeBink), "Proxy reactivated");
        ModLibraryService.UninstallMod(nmlMod, sandbox.Settings, sandbox.Db);
        TestAssert.EqualIgnoreCase(vanillaSha, HashService.ComputeFileSha256(activeBink), "Vanilla bink2w64.dll restored on uninstall");
        TestAssert.True(File.Exists(canonVaultFile), "Vault\\_originals\\ still preserved even after uninstall");
        TestAssert.False(Directory.Exists(Path.Combine(sandbox.Settings.VaultFolder, GameBinModService.RecoveryRootFolderName, "game", nmlMod.Id)), "Recovery mirror removed on uninstall");
    }

    private static void DiscoverAndAdopt_WhenGameIsRunning_DoesNotThrowAndLeavesUnassignedActive()
    {
        using var sandbox = new TempSandbox();
        var profile = new ModProfile { Name = "Gameplay" };
        sandbox.Db.Profiles.Add(profile);
        sandbox.Db.ActiveProfileId = profile.Id;

        string nativeDir = Path.Combine(sandbox.Settings.GameFolder, "bin", "NativeMods");
        Directory.CreateDirectory(nativeDir);
        File.WriteAllBytes(Path.Combine(nativeDir, "BG3WASD.dll"), WasdDllBytes);

        using IDisposable _ = GameProcessGuard.OverrideForTests(() => new[]
        {
            new RunningGameProcess(99999, "bg3", "Test BG3")
        });

        GameBinDiscoveryResult result = GameBinModService.DiscoverAndAdoptGameBinMods(sandbox.Settings, sandbox.Db);
        TestAssert.Equal(1, result.AdoptedCount, "Adopted BG3WASD while game was running");
        TestAssert.Equal(0, result.ParkedToVaultNames.Count, "Did not attempt to move unassigned mod to Vault while BG3 is running");

        ModEntry wasd = sandbox.Db.Mods.Single(m =>
            m.TrackedFiles.Any(tf => tf.RelativePath.Equals("bin/NativeMods/BG3WASD.dll", StringComparison.OrdinalIgnoreCase)));
        TestAssert.Equal(ModLocation.Active, wasd.Location, "Unassigned mod remains Active until BG3 exits");

        GameBinHealthReport health = GameBinModService.InspectHealth(sandbox.Settings, sandbox.Db);
        TestAssert.True(health.UnassignedActiveGameMods.Any(m => m.Id == wasd.Id), "InspectHealth surfaces unassigned Active mod in banner");
    }
}
