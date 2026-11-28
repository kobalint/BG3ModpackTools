using System.Text;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class MultiplayerVerifyTests
{
    private const string GustavXUuid = "cb555efe-2d9e-131f-8195-a89329d218ea";
    private const string GustavDevUuid = "28ac9ce2-2aba-8cda-b3b5-6e922f71b6b8";

    public static async Task RunAllAsync()
    {
        await TestModsSha256ScanOrderAndCacheForceRefreshAsync();
        await TestCrossPcComparisonStatusesAsync();
        await TestGameFolderCleanVsGustavXDirtyAsync();
        await TestOrphanedPatchPakNumberOnePriorityAndQuarantineAsync();
        await TestSnapshotJsonAndClipboardReportAsync();
    }

    private static async Task TestModsSha256ScanOrderAndCacheForceRefreshAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();

        string uuidA = "11111111-1111-1111-1111-111111111111";
        string uuidB = "22222222-2222-2222-2222-222222222222";
        string uuidInactive = "33333333-3333-3333-3333-333333333333";

        string pakA = Path.Combine(sandbox.Settings.ModsFolder, "ModAlpha.pak");
        string pakB = Path.Combine(sandbox.Settings.ModsFolder, "ModBeta.pak");
        string pakInactive = Path.Combine(sandbox.Settings.ModsFolder, "ModInactive.pak");
        string pakDupA = Path.Combine(sandbox.Settings.ModsFolder, "ModAlpha_Copy.pak");

        TestPakBuilder.CreatePakV18(pakA, new[]
        {
            ("Mods/ModAlpha/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Alpha", uuidA, "ModAlpha", "36028797018963968")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(pakB, new[]
        {
            ("Mods/ModBeta/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("Beta", uuidB, "ModBeta", "72057594037927936")), TestPakBuilder.PayloadCompression.None),
            ("Public/ModBeta/Stats/Custom.txt", "own"u8.ToArray(), TestPakBuilder.PayloadCompression.None),
            ("Public/Shared/Stats/Generated/Data/Armor.txt", "armor"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(pakInactive, new[]
        {
            ("Mods/ModInactive/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("InactiveMod", uuidInactive, "ModInactive")), TestPakBuilder.PayloadCompression.None)
        });

        await ModLibraryService.ScanAndAdoptActiveModsAsync(sandbox.Settings, sandbox.Db, cache);
        ModEntry modA = sandbox.Db.Mods.Single(m => m.Uuid == uuidA);
        ModEntry modB = sandbox.Db.Mods.Single(m => m.Uuid == uuidB);
        Bg3LoadOrderService.WriteModSettingsLsx(sandbox.Settings.ModSettingsLsxPath, new[] { modB, modA });

        VerificationSnapshot snap1 = await MultiplayerVerifyService.ScanAsync(
            sandbox.Settings,
            cache,
            forceRehashMods: false,
            includeGameFolderAudit: false);

        TestAssert.Equal(3, snap1.Mods.Count, "Three .pak files scanned in Mods/");
        TestAssert.Equal(2, snap1.ActiveModSettingsOrder.Count, "Two active mods read from modsettings.lsx");
        TestAssert.False(string.IsNullOrWhiteSpace(snap1.ModsFolderFingerprint), "ModsFolderFingerprint populated");
        TestAssert.False(string.IsNullOrWhiteSpace(snap1.ActiveLoadOrderFingerprint), "ActiveLoadOrderFingerprint populated");

        VerifiedModRecord recA = snap1.Mods.Single(m => m.FileName == "ModAlpha.pak");
        VerifiedModRecord recB = snap1.Mods.Single(m => m.FileName == "ModBeta.pak");
        VerifiedModRecord recInactive = snap1.Mods.Single(m => m.FileName == "ModInactive.pak");

        TestAssert.Equal(2, recA.ActiveOrderIndex, "ModAlpha active at index #2");
        TestAssert.Equal(1, recB.ActiveOrderIndex, "ModBeta active at index #1");
        TestAssert.True(recInactive.ActiveOrderIndex is null, "Inactive mod has null ActiveOrderIndex");
        TestAssert.Equal(OverrideKind.MergedOverride, recB.OverrideKind, "Public/Shared triggers MergedOverride detection");
        TestAssert.Equal(64, recA.Sha256.Length, "SHA-256 hex length is 64 chars");

        // Re-scan with duplicate UUID file added and forceRehashMods = true
        File.Copy(pakA, pakDupA, overwrite: true);
        VerificationSnapshot snap2 = await MultiplayerVerifyService.ScanAsync(
            sandbox.Settings,
            cache,
            forceRehashMods: true,
            includeGameFolderAudit: false);

        TestAssert.Equal(4, snap2.Mods.Count, "Duplicate file detected on rescan");
        TestAssert.Equal(
            recA.Sha256,
            snap2.Mods.Single(m => m.FileName == "ModAlpha_Copy.pak").Sha256,
            "Force rehash matches exact SHA-256 of copied .pak");

        // Reverse order in modsettings.lsx -> ActiveLoadOrderFingerprint changes, ModsFolderFingerprint stays identical to snap2
        Bg3LoadOrderService.WriteModSettingsLsx(sandbox.Settings.ModSettingsLsxPath, new[] { modA, modB });
        VerificationSnapshot snap3 = await MultiplayerVerifyService.ScanAsync(
            sandbox.Settings,
            cache,
            forceRehashMods: false,
            includeGameFolderAudit: false);

        TestAssert.Equal(snap2.ModsFolderFingerprint, snap3.ModsFolderFingerprint, "Order change keeps ModsFolderFingerprint identical");
        TestAssert.True(snap2.ActiveLoadOrderFingerprint != snap3.ActiveLoadOrderFingerprint, "Order change alters ActiveLoadOrderFingerprint");
    }

    private static async Task TestCrossPcComparisonStatusesAsync()
    {
        using var localBox = new TempSandbox();
        using var remoteBox = new TempSandbox();
        var localCache = new PakMetadataCache();
        var remoteCache = new PakMetadataCache();

        string uuidSame = "aaaaaaaa-1111-1111-1111-111111111111";
        string uuidRenamedSame = "bbbbbbbb-2222-2222-2222-222222222222";
        string uuidHashDiff = "cccccccc-3333-3333-3333-333333333333";
        string uuidOrderDiff = "dddddddd-4444-4444-4444-444444444444";
        string uuidActiveDiff = "eeeeeeee-5555-5555-5555-555555555555";
        string uuidLocalOnly = "ffffffff-6666-6666-6666-666666666666";
        string uuidRemoteOnly = "99999999-7777-7777-7777-777777777777";

        // Same content on both PCs
        byte[] sharedPayload = "same-mod-content"u8.ToArray();
        CreateSimpleMod(localBox, "Same.pak", "SameMod", uuidSame, sharedPayload);
        CreateSimpleMod(remoteBox, "Same.pak", "SameMod", uuidSame, sharedPayload);

        // Identical content/UUID, different filename on disk -> should still be Match
        byte[] renamedPayload = "renamed-identical-content"u8.ToArray();
        CreateSimpleMod(localBox, "Renamed_v1.pak", "RenamedMod", uuidRenamedSame, renamedPayload, modFolder: "RenamedMod");
        CreateSimpleMod(remoteBox, "Renamed_Final.pak", "RenamedMod", uuidRenamedSame, renamedPayload, modFolder: "RenamedMod");

        // Same UUID, different binary content -> HashMismatch
        CreateSimpleMod(localBox, "HashDiff.pak", "HashDiffMod", uuidHashDiff, "version-local"u8.ToArray());
        CreateSimpleMod(remoteBox, "HashDiff.pak", "HashDiffMod", uuidHashDiff, "version-remote"u8.ToArray());

        // Same content & active on both, different load order index -> OrderMismatch
        byte[] orderPayload = "order-content"u8.ToArray();
        CreateSimpleMod(localBox, "OrderDiff.pak", "OrderDiffMod", uuidOrderDiff, orderPayload);
        CreateSimpleMod(remoteBox, "OrderDiff.pak", "OrderDiffMod", uuidOrderDiff, orderPayload);

        // Same content, active locally vs inactive remotely -> ActiveStateMismatch
        byte[] activePayload = "active-content"u8.ToArray();
        CreateSimpleMod(localBox, "ActiveDiff.pak", "ActiveDiffMod", uuidActiveDiff, activePayload);
        CreateSimpleMod(remoteBox, "ActiveDiff.pak", "ActiveDiffMod", uuidActiveDiff, activePayload);

        // Local-only and Remote-only
        CreateSimpleMod(localBox, "LocalOnly.pak", "LocalOnlyMod", uuidLocalOnly, "local-only"u8.ToArray());
        CreateSimpleMod(remoteBox, "RemoteOnly.pak", "RemoteOnlyMod", uuidRemoteOnly, "remote-only"u8.ToArray());

        await ModLibraryService.ScanAndAdoptActiveModsAsync(localBox.Settings, localBox.Db, localCache);
        await ModLibraryService.ScanAndAdoptActiveModsAsync(remoteBox.Settings, remoteBox.Db, remoteCache);

        ModEntry[] localOrder =
        {
            localBox.Db.Mods.Single(m => m.Uuid == uuidSame),
            localBox.Db.Mods.Single(m => m.Uuid == uuidRenamedSame),
            localBox.Db.Mods.Single(m => m.Uuid == uuidOrderDiff),
            localBox.Db.Mods.Single(m => m.Uuid == uuidHashDiff),
            localBox.Db.Mods.Single(m => m.Uuid == uuidActiveDiff)
        };
        ModEntry[] remoteOrder =
        {
            remoteBox.Db.Mods.Single(m => m.Uuid == uuidSame),
            remoteBox.Db.Mods.Single(m => m.Uuid == uuidRenamedSame),
            remoteBox.Db.Mods.Single(m => m.Uuid == uuidHashDiff),
            remoteBox.Db.Mods.Single(m => m.Uuid == uuidOrderDiff)
        };
        Bg3LoadOrderService.WriteModSettingsLsx(localBox.Settings.ModSettingsLsxPath, localOrder);
        Bg3LoadOrderService.WriteModSettingsLsx(remoteBox.Settings.ModSettingsLsxPath, remoteOrder);

        // Different GustavX version and DisableStoryMerge flags so SystemChecks highlight them
        Directory.CreateDirectory(Path.Combine(localBox.Settings.GameFolder, "bin"));
        Directory.CreateDirectory(Path.Combine(remoteBox.Settings.GameFolder, "bin"));
        File.WriteAllText(
            Path.Combine(localBox.Settings.GameFolder, "bin", "ScriptExtenderSettings.json"),
            """{ "DisableStoryMerge": false }""");
        File.WriteAllText(
            Path.Combine(remoteBox.Settings.GameFolder, "bin", "ScriptExtenderSettings.json"),
            """{ "DisableStoryMerge": true }""");

        TestPakBuilder.CreatePakV18(Path.Combine(localBox.Settings.DataFolder, "GustavX.pak"), new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "144115620751261194")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(remoteBox.Settings.DataFolder, "GustavX.pak"), new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "144115188075855872")), TestPakBuilder.PayloadCompression.None)
        });

        VerificationSnapshot localSnap = await MultiplayerVerifyService.ScanAsync(
            localBox.Settings, localCache, forceRehashMods: true, includeGameFolderAudit: true, hashPatchPaks: true);
        localSnap.MachineName = "HostPC";

        VerificationSnapshot remoteSnap = await MultiplayerVerifyService.ScanAsync(
            remoteBox.Settings, remoteCache, forceRehashMods: true, includeGameFolderAudit: true, hashPatchPaks: true);
        remoteSnap.MachineName = "ClientPC";

        SnapshotComparisonReport cmp = MultiplayerVerifyService.CompareSnapshots(localSnap, remoteSnap);

        TestAssert.False(cmp.OverallMatch, "Comparison with diffs must not report OverallMatch");
        TestAssert.Equal(2, cmp.MatchedCount, "MatchedCount (Same + RenamedSame)");
        TestAssert.Equal(1, cmp.HashMismatchCount, "HashMismatchCount");
        TestAssert.Equal(2, cmp.OrderOrActiveMismatchCount, "OrderOrActiveMismatchCount (OrderDiff + ActiveDiff)");
        TestAssert.Equal(1, cmp.LocalOnlyCount, "LocalOnlyCount");
        TestAssert.Equal(1, cmp.RemoteOnlyCount, "RemoteOnlyCount");

        TestAssert.Equal(ModCompareStatus.Match, cmp.ModDiffs.Single(d => d.Uuid == uuidSame).Status, "Same mod matches");
        TestAssert.Equal(ModCompareStatus.Match, cmp.ModDiffs.Single(d => d.Uuid == uuidRenamedSame).Status, "Renamed same-SHA mod matches");
        TestAssert.Equal(ModCompareStatus.HashMismatch, cmp.ModDiffs.Single(d => d.Uuid == uuidHashDiff).Status, "HashMismatch detected");
        TestAssert.Equal(ModCompareStatus.OrderMismatch, cmp.ModDiffs.Single(d => d.Uuid == uuidOrderDiff).Status, "OrderMismatch detected");
        TestAssert.Equal(ModCompareStatus.ActiveStateMismatch, cmp.ModDiffs.Single(d => d.Uuid == uuidActiveDiff).Status, "ActiveStateMismatch detected");
        TestAssert.Equal(ModCompareStatus.LocalOnly, cmp.ModDiffs.Single(d => d.Uuid == uuidLocalOnly).Status, "LocalOnly detected");
        TestAssert.Equal(ModCompareStatus.RemoteOnly, cmp.ModDiffs.Single(d => d.Uuid == uuidRemoteOnly).Status, "RemoteOnly detected");

        TestAssert.True(cmp.SystemChecks.Any(c => c.Label.Contains("GustavX.pak", StringComparison.OrdinalIgnoreCase) && !c.IsMatch), "SystemChecks catches GustavX.pak difference");
        TestAssert.True(cmp.SystemChecks.Any(c => c.Notes.Contains("DisableStoryMerge", StringComparison.OrdinalIgnoreCase) && !c.IsMatch), "SystemChecks catches DisableStoryMerge mismatch");
    }

    private static async Task TestGameFolderCleanVsGustavXDirtyAsync()
    {
        using var cleanBox = new TempSandbox();
        var cleanCache = new PakMetadataCache();

        string binDir = Path.Combine(cleanBox.Settings.GameFolder, "bin");
        Directory.CreateDirectory(binDir);
        File.WriteAllBytes(Path.Combine(binDir, "bg3.exe"), "stub-exe"u8.ToArray());
        File.WriteAllText(Path.Combine(binDir, "ScriptExtenderSettings.json"), """{ "DisableStoryMerge": false }""");

        TestPakBuilder.CreatePakV18(Path.Combine(cleanBox.Settings.DataFolder, "GustavX.pak"), new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "144115620751261194")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(cleanBox.Settings.DataFolder, "Patch0_Hotfix1.pak"), new[]
        {
            ("Mods/GustavX/hotfix.txt", "hf"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        Directory.CreateDirectory(Path.Combine(cleanBox.Settings.GameFolder, "Launcher"));

        WriteCleanCampaignLsx(cleanBox.Settings.ModSettingsLsxPath, GustavXUuid, "GustavX", includeNoIntroInMods: false);

        VerificationSnapshot cleanSnap = await MultiplayerVerifyService.ScanGameFolderOnlyAsync(cleanBox.Settings);
        TestAssert.True(cleanSnap.GameFolderScanned, "Clean GameFolderScanned is true");
        TestAssert.Equal(0, cleanSnap.GameFolderCriticalCount, "Clean BG3 folder has 0 critical GustavX findings");
        TestAssert.Equal(0, cleanSnap.GameFolderWarningCount, "Clean BG3 folder has 0 warning GustavX findings");
        TestAssert.True(cleanSnap.GustavXPak is not null, "GustavX.pak snapshot populated");
        TestAssert.Equal("144115620751261194", cleanSnap.GustavXPak?.MetaVersion64, "GustavX meta.lsx Version64 read from GustavX.pak");

        // Now pollute the sandbox with classic GustavX mismatch culprits
        using var dirtyBox = new TempSandbox();
        string dirtyBin = Path.Combine(dirtyBox.Settings.GameFolder, "bin");
        Directory.CreateDirectory(dirtyBin);
        File.WriteAllBytes(Path.Combine(dirtyBin, "bg3.exe"), "stub-exe"u8.ToArray());
        File.WriteAllText(Path.Combine(dirtyBin, "ScriptExtenderSettings.json"), """{ "DisableStoryMerge": true }""");

        TestPakBuilder.CreatePakV18(Path.Combine(dirtyBox.Settings.DataFolder, "GustavX.pak"), new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "144115620751261194")), TestPakBuilder.PayloadCompression.None)
        });

        // 1. Extracted Gustav/GustavX/Shared loose overrides inside Data\
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.DataFolder, "Mods", "GustavX", "Story"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.DataFolder, "Mods", "GustavX", "Story", "story.div.osi"), "dirty");
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.DataFolder, "Public", "Shared", "Stats"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.DataFolder, "Public", "Shared", "Stats", "Weapon.txt"), "dirty");

        // 2. Non-vanilla Toolkit leftover folder in Data\Mods and loose pak in Data\
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.DataFolder, "Mods", "ToolkitLeftover_abcd1234"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.DataFolder, "Mods", "ToolkitLeftover_abcd1234", "meta.lsx"), "meta");
        TestPakBuilder.CreatePakV18(Path.Combine(dirtyBox.Settings.DataFolder, "ExtraCustomDataMod.pak"), new[]
        {
            ("Mods/Custom/meta.lsx", "x"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });

        // 3. Editor / Generated / stray root folders
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.DataFolder, "Editor"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.DataFolder, "Editor", "project.lsx"), "ed");
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.DataFolder, "Generated", "Public", "Shared"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.DataFolder, "Generated", "Public", "Shared", "a.gr2"), "mesh");
        Directory.CreateDirectory(Path.Combine(dirtyBox.Settings.GameFolder, "StrayModDump_Folder"));
        File.WriteAllText(Path.Combine(dirtyBox.Settings.GameFolder, "StrayModDump_Folder", "dump.txt"), "stray");

        // 4. modsettings.lsx targeting old GustavDev instead of GustavX
        WriteCleanCampaignLsx(dirtyBox.Settings.ModSettingsLsxPath, GustavDevUuid, "GustavDev", includeNoIntroInMods: true);

        VerificationSnapshot dirtySnap = await MultiplayerVerifyService.ScanAsync(
            dirtyBox.Settings,
            new PakMetadataCache(),
            includeGameFolderAudit: true);

        TestAssert.True(dirtySnap.GameFolderCriticalCount >= 4, $"Dirty folder reports multiple critical GustavX risks (got {dirtySnap.GameFolderCriticalCount})");
        TestAssert.True(dirtySnap.GameFolderWarningCount >= 2, $"Dirty folder reports multiple warning findings (got {dirtySnap.GameFolderWarningCount})");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("Data\\Mods\\GustavX", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Critical), "Flags Data\\Mods\\GustavX critical");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("Data\\Public\\Shared", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Critical), "Flags Data\\Public\\Shared critical");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("ExtraCustomDataMod.pak", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Critical), "Flags non-vanilla Data\\*.pak critical");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("ScriptExtenderSettings.json", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Warning), "Flags DisableStoryMerge=true warning");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("modsettings.lsx", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Critical), "Flags non-GustavX campaign in modsettings.lsx critical");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("Data\\Editor", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Warning), "Flags Data\\Editor warning");
        TestAssert.True(dirtySnap.GameFolderFindings.Any(f => f.RelativePath.Contains("StrayModDump_Folder", StringComparison.OrdinalIgnoreCase) && f.Severity == VerifySeverity.Warning), "Flags unexpected Game root folder warning");
    }

    private static async Task TestOrphanedPatchPakNumberOnePriorityAndQuarantineAsync()
    {
        // Case A: Stale Patch8_HotFix4.pak (60 days older than GustavX.pak) alongside clean HotFix9/10 and loose GustavX override -> Critical & #1 at index 0
        using var localBox = new TempSandbox();
        using var peerBox = new TempSandbox();

        foreach (TempSandbox box in new[] { localBox, peerBox })
        {
            string binDir = Path.Combine(box.Settings.GameFolder, "bin");
            Directory.CreateDirectory(binDir);
            File.WriteAllBytes(Path.Combine(binDir, "bg3.exe"), "stub-exe"u8.ToArray());

            TestPakBuilder.CreatePakV18(Path.Combine(box.Settings.DataFolder, "GustavX.pak"), new[]
            {
                ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "145241946983300916")), TestPakBuilder.PayloadCompression.None)
            });
            TestPakBuilder.CreatePakV18(Path.Combine(box.Settings.DataFolder, "Patch8_HotFix9.pak"), new[]
            {
                ("Mods/GustavX/hf9.txt", "hf9"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
            });
            TestPakBuilder.CreatePakV18(Path.Combine(box.Settings.DataFolder, "Patch8_HotFix10.pak"), new[]
            {
                ("Mods/GustavX/hf10.txt", "hf10"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
            });

            WriteCleanCampaignLsx(box.Settings.ModSettingsLsxPath, GustavXUuid, "GustavX", includeNoIntroInMods: false);
        }

        // Local has stale Patch8_HotFix4.pak AND a loose Data\Mods\GustavX folder; OrphanedPatchPak must rank strictly #1
        string staleHotfix4Path = Path.Combine(localBox.Settings.DataFolder, "Patch8_HotFix4.pak");
        TestPakBuilder.CreatePakV18(staleHotfix4Path, new[]
        {
            ("Mods/GustavX/hf4.txt", "stale-hf4"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        File.SetLastWriteTimeUtc(staleHotfix4Path, DateTime.UtcNow.AddDays(-60));

        Directory.CreateDirectory(Path.Combine(localBox.Settings.DataFolder, "Mods", "GustavX"));
        File.WriteAllText(Path.Combine(localBox.Settings.DataFolder, "Mods", "GustavX", "story.div"), "loose");

        VerificationSnapshot localSnap = await MultiplayerVerifyService.ScanGameFolderOnlyAsync(localBox.Settings);
        VerificationSnapshot peerSnap = await MultiplayerVerifyService.ScanGameFolderOnlyAsync(peerBox.Settings);

        TestAssert.True(localSnap.GameFolderFindings.Count >= 2, "Local findings include orphaned patch pak and loose GustavX override");
        TestAssert.Equal(
            MultiplayerVerifyService.OrphanedPatchPakCategory,
            localSnap.GameFolderFindings[0].Category,
            "OrphanedPatchPak must be sorted strictly #1 at GameFolderFindings[0]");
        TestAssert.Equal(VerifySeverity.Critical, localSnap.GameFolderFindings[0].Severity, "Stale Patch8_HotFix4.pak flagged Critical");
        TestAssert.True(
            localSnap.GameFolderFindings[0].RelativePath.Contains("Patch8_HotFix4.pak", StringComparison.OrdinalIgnoreCase),
            "Finding targets Data\\Patch8_HotFix4.pak");
        TestAssert.False(
            localSnap.GameFolderFindings.Any(f =>
                f.Category == MultiplayerVerifyService.OrphanedPatchPakCategory &&
                (f.RelativePath.Contains("HotFix9", StringComparison.OrdinalIgnoreCase) ||
                 f.RelativePath.Contains("HotFix10", StringComparison.OrdinalIgnoreCase))),
            "Valid HotFix9 and HotFix10 are not flagged");

        // CompareSnapshots surfaces LocalExtraPatchPaks and puts Data\Patch*.pak Hotfixes at SystemChecks[0]
        SnapshotComparisonReport cmp = MultiplayerVerifyService.CompareSnapshots(localSnap, peerSnap);
        TestAssert.Equal(1, cmp.LocalExtraPatchPaks.Count, "LocalExtraPatchPaks captures Patch8_HotFix4.pak");
        TestAssert.Equal("Patch8_HotFix4.pak", cmp.LocalExtraPatchPaks[0], "LocalExtraPatchPaks filename");
        TestAssert.Equal("Data\\Patch*.pak Hotfixes", cmp.SystemChecks[0].Label, "Data\\Patch*.pak Hotfixes sorted #1 in SystemChecks");
        TestAssert.False(cmp.SystemChecks[0].IsMatch, "Patch check fails before quarantine");
        TestAssert.True(cmp.SystemChecks[0].Notes.Contains("Verify & Repair", StringComparison.OrdinalIgnoreCase), "Notes mention Verify & Repair limitation");

        string report = MultiplayerVerifyService.BuildClipboardReport(localSnap, cmp);
        TestAssert.True(report.Contains("#1 PRIORITY", StringComparison.OrdinalIgnoreCase), "Clipboard report highlights #1 PRIORITY block");

        // Quarantine helper rejects GustavX.pak safely
        bool rejectedGustavX = false;
        try
        {
            MultiplayerVerifyService.QuarantinePatchPaksToBackup(
                localBox.Settings,
                new[] { Path.Combine(localBox.Settings.DataFolder, "GustavX.pak") });
        }
        catch (InvalidOperationException)
        {
            rejectedGustavX = true;
        }

        TestAssert.True(rejectedGustavX, "Quarantine refuses non-Patch core file GustavX.pak");

        // Quarantine helper blocks while Baldur's Gate 3 is running
        List<string> quarantinable = MultiplayerVerifyService.GetQuarantinableLocalPatchPakPaths(localBox.Settings, localSnap, cmp);
        TestAssert.Equal(1, quarantinable.Count, "Only Patch8_HotFix4.pak is quarantinable");

        bool blockedWhileRunning = false;
        using (GameProcessGuard.OverrideForTests(() => new[]
               {
                   new RunningGameProcess(9999, "bg3", "Baldur's Gate 3 (Vulkan - bg3.exe)")
               }))
        {
            try
            {
                MultiplayerVerifyService.QuarantinePatchPaksToBackup(localBox.Settings, quarantinable);
            }
            catch (GameRunningException)
            {
                blockedWhileRunning = true;
            }
        }

        TestAssert.True(blockedWhileRunning, "Quarantine blocks while BG3 is running");
        TestAssert.True(File.Exists(staleHotfix4Path), "Patch8_HotFix4.pak stays untouched when blocked");

        // Quarantine Patch8_HotFix4.pak once game is closed and verify reversible backup + clean rescan
        string backupDir = MultiplayerVerifyService.QuarantinePatchPaksToBackup(localBox.Settings, quarantinable);

        TestAssert.False(File.Exists(staleHotfix4Path), "Patch8_HotFix4.pak removed from Data\\");
        TestAssert.True(File.Exists(Path.Combine(backupDir, "Patch8_HotFix4.pak")), "Patch8_HotFix4.pak backed up");
        TestAssert.True(File.Exists(Path.Combine(backupDir, "README_RESTORE.txt")), "Restore instructions written");
        TestAssert.True(File.Exists(Path.Combine(localBox.Settings.DataFolder, "Patch8_HotFix9.pak")), "HotFix9 remains untouched");
        TestAssert.True(File.Exists(Path.Combine(localBox.Settings.DataFolder, "Patch8_HotFix10.pak")), "HotFix10 remains untouched");
        TestAssert.True(File.Exists(Path.Combine(localBox.Settings.DataFolder, "GustavX.pak")), "GustavX.pak remains untouched");

        VerificationSnapshot afterSnap = await MultiplayerVerifyService.ScanGameFolderOnlyAsync(localBox.Settings);
        SnapshotComparisonReport afterCmp = MultiplayerVerifyService.CompareSnapshots(afterSnap, peerSnap);
        TestAssert.Equal(0, afterCmp.LocalExtraPatchPaks.Count, "No extra Patch PAKs after quarantine");
        TestAssert.True(
            afterCmp.SystemChecks.Single(c => c.Label == "Data\\Patch*.pak Hotfixes").IsMatch,
            "Patch check passes after quarantine");

        // Case B: Older major patch (Patch7_HotFix1.pak -> Critical) & large hotfix gap with same timestamp (Patch8_HotFix4.pak alongside HotFix9 -> Warning)
        using var edgeBox = new TempSandbox();
        string edgeBin = Path.Combine(edgeBox.Settings.GameFolder, "bin");
        Directory.CreateDirectory(edgeBin);
        File.WriteAllBytes(Path.Combine(edgeBin, "bg3.exe"), "stub"u8.ToArray());
        TestPakBuilder.CreatePakV18(Path.Combine(edgeBox.Settings.DataFolder, "GustavX.pak"), new[]
        {
            ("Mods/GustavX/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx("GustavX", GustavXUuid, "GustavX", "145241946983300916")), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(edgeBox.Settings.DataFolder, "Patch7_HotFix1.pak"), new[]
        {
            ("Mods/GustavX/p7.txt", "p7"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(edgeBox.Settings.DataFolder, "Patch8_HotFix4.pak"), new[]
        {
            ("Mods/GustavX/hf4.txt", "hf4"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        TestPakBuilder.CreatePakV18(Path.Combine(edgeBox.Settings.DataFolder, "Patch8_HotFix9.pak"), new[]
        {
            ("Mods/GustavX/hf9.txt", "hf9"u8.ToArray(), TestPakBuilder.PayloadCompression.None)
        });
        WriteCleanCampaignLsx(edgeBox.Settings.ModSettingsLsxPath, GustavXUuid, "GustavX", includeNoIntroInMods: false);

        VerificationSnapshot edgeSnap = await MultiplayerVerifyService.ScanGameFolderOnlyAsync(edgeBox.Settings);
        TestAssert.True(
            edgeSnap.GameFolderFindings.Any(f =>
                f.Category == MultiplayerVerifyService.OrphanedPatchPakCategory &&
                f.RelativePath.Contains("Patch7_HotFix1.pak", StringComparison.OrdinalIgnoreCase) &&
                f.Severity == VerifySeverity.Critical),
            "Older major patch Patch7_HotFix1.pak flagged Critical");
        TestAssert.True(
            edgeSnap.GameFolderFindings.Any(f =>
                f.Category == MultiplayerVerifyService.OrphanedPatchPakCategory &&
                f.RelativePath.Contains("Patch8_HotFix4.pak", StringComparison.OrdinalIgnoreCase) &&
                f.Severity == VerifySeverity.Warning),
            "Hotfix gap Patch8_HotFix4.pak with reset timestamp flagged Warning");
    }

    private static async Task TestSnapshotJsonAndClipboardReportAsync()
    {
        using var sandbox = new TempSandbox();
        var cache = new PakMetadataCache();
        CreateSimpleMod(sandbox, "TestMod.pak", "TestMod", "aaaaaaaa-0000-0000-0000-000000000009", "hello"u8.ToArray());

        VerificationSnapshot snap = await MultiplayerVerifyService.ScanAsync(sandbox.Settings, cache, includeGameFolderAudit: false);
        string snapPath = Path.Combine(sandbox.Root, "snapshot.json");
        MultiplayerVerifyService.SaveSnapshotJson(snapPath, snap);

        TestAssert.True(MultiplayerVerifyService.IsVerificationSnapshotJson(snapPath), "Snapshot JSON is detected as verification snapshot");

        // Ensure BG3MM Load Order JSON is NOT misclassified as verification snapshot
        string orderJsonPath = Path.Combine(sandbox.Root, "loadorder.json");
        Bg3LoadOrderService.SaveOrderJson(orderJsonPath, new[]
        {
            new Bg3OrderEntry { Uuid = "aaaaaaaa-0000-0000-0000-000000000009", Name = "TestMod" }
        });
        TestAssert.False(MultiplayerVerifyService.IsVerificationSnapshotJson(orderJsonPath), "BG3MM loadorder JSON is NOT classified as verification snapshot");

        VerificationSnapshot reloaded = MultiplayerVerifyService.LoadSnapshotJson(snapPath);
        TestAssert.Equal(snap.ModsFolderFingerprint, reloaded.ModsFolderFingerprint, "Reloaded snapshot preserves ModsFolderFingerprint");
        TestAssert.Equal(1, reloaded.Mods.Count, "Reloaded snapshot preserves Mods count");
        TestAssert.Equal(snap.Mods[0].Sha256, reloaded.Mods[0].Sha256, "Reloaded snapshot preserves SHA-256");

        string reportText = MultiplayerVerifyService.BuildClipboardReport(reloaded);
        TestAssert.True(reportText.Contains(reloaded.ModsFolderFingerprint[..12], StringComparison.OrdinalIgnoreCase), "Clipboard report contains fingerprint");
        TestAssert.True(reportText.Contains("1 PAKs", StringComparison.OrdinalIgnoreCase), "Clipboard report includes PAK count");
    }

    private static void CreateSimpleMod(TempSandbox sandbox, string pakName, string modName, string uuid, byte[] extraBytes, string? modFolder = null)
    {
        string folder = modFolder ?? Path.GetFileNameWithoutExtension(pakName);
        TestPakBuilder.CreatePakV18(Path.Combine(sandbox.Settings.ModsFolder, pakName), new[]
        {
            ($"Mods/{folder}/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx(modName, uuid, folder)), TestPakBuilder.PayloadCompression.None),
            ($"Public/{folder}/data.bin", extraBytes, TestPakBuilder.PayloadCompression.None)
        });
    }

    private static void WriteCleanCampaignLsx(string lsxPath, string campaignUuid, string campaignFolder, bool includeNoIntroInMods)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lsxPath)!);
        string noIntroOrderNode = includeNoIntroInMods
            ? """
                                  <node id="Module">
                                      <attribute id="UUID" type="FixedString" value="7fa55404-7280-11ed-4c26-63116a161862" />
                                  </node>
              """
            : string.Empty;
        string noIntroModNode = includeNoIntroInMods
            ? """
                                  <node id="ModuleShortDesc">
                                      <attribute id="Folder" type="LSString" value="NoIntroPak" />
                                      <attribute id="MD5" type="LSString" value="" />
                                      <attribute id="Name" type="LSString" value="NoIntro" />
                                      <attribute id="PublishHandle" type="uint64" value="0" />
                                      <attribute id="UUID" type="FixedString" value="7fa55404-7280-11ed-4c26-63116a161862" />
                                      <attribute id="Version64" type="int64" value="36028797018963968" />
                                  </node>
              """
            : string.Empty;

        string xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <save>
              <version major="4" minor="8" revision="0" build="500" />
              <region id="ModuleSettings">
                <node id="root">
                  <children>
                    <node id="ModOrder">
                      <children>
                        <node id="Module">
                          <attribute id="UUID" type="FixedString" value="{campaignUuid}" />
                        </node>
            {noIntroOrderNode}
                      </children>
                    </node>
                    <node id="Mods">
                      <children>
                        <node id="ModuleShortDesc">
                          <attribute id="Folder" type="LSString" value="{campaignFolder}" />
                          <attribute id="MD5" type="LSString" value="" />
                          <attribute id="Name" type="LSString" value="{campaignFolder}" />
                          <attribute id="PublishHandle" type="uint64" value="0" />
                          <attribute id="UUID" type="FixedString" value="{campaignUuid}" />
                          <attribute id="Version64" type="int64" value="144115620751261194" />
                        </node>
            {noIntroModNode}
                      </children>
                    </node>
                  </children>
                </node>
              </region>
            </save>
            """;
        File.WriteAllText(lsxPath, xml, new UTF8Encoding(false));
    }
}
