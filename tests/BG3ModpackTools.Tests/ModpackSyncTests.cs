using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;
using BG3ModpackTools.Core.Services.Sync;

namespace BG3ModpackTools.Tests;

internal static class ModpackSyncTests
{
    public static async Task RunAllAsync()
    {
        await TestLocalFolderIncrementalPublishAndPullAsync();
        await TestLanHostServerAndClientTransportEndToEndAsync();
        await TestGoogleDriveApiTransportAndDpapiAuthStoreAsync();
        await TestModConfigDiscoverySyncAndClientChoiceAsync();
    }

    private static async Task TestLocalFolderIncrementalPublishAndPullAsync()
    {
        using var hostBox = new TempSandbox();
        using var clientBox = new TempSandbox();
        string syncDir = Path.Combine(hostBox.Root, "SharedGoogleDriveSync");
        Directory.CreateDirectory(syncDir);

        var hostCache = new PakMetadataCache();
        var clientCache = new PakMetadataCache();

        string uuid1 = "11111111-aaaa-0000-0000-000000000001";
        string uuid2 = "22222222-bbbb-0000-0000-000000000002";
        string uuid3 = "33333333-cccc-0000-0000-000000000003";

        string pak1Path = Path.Combine(hostBox.Settings.ModsFolder, "SharedMod1.pak");
        string pak2Path = Path.Combine(hostBox.Settings.ModsFolder, "ModTwo.pak");
        string pak3Path = Path.Combine(hostBox.Settings.ModsFolder, "ModThree.pak");

        byte[] pak1Content = "shared-mod-1-payload"u8.ToArray();
        CreatePak(pak1Path, "SharedMod1", uuid1, pak1Content);
        CreatePak(pak2Path, "ModTwo", uuid2, "mod-two-v1"u8.ToArray());
        CreatePak(pak3Path, "ModThree", uuid3, "mod-three-v1"u8.ToArray());

        string trackedRelPath = "Generated/Public/Shared/CustomTint.txt";
        string hostLooseFull = Path.Combine(hostBox.Settings.DataFolder, trackedRelPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(hostLooseFull)!);
        await File.WriteAllTextAsync(hostLooseFull, "loose-tint-v1");

        await ModLibraryService.ScanAndAdoptActiveModsAsync(hostBox.Settings, hostBox.Db, hostCache);
        ModEntry hostMod1 = hostBox.Db.Mods.Single(m => m.Uuid == uuid1);
        ModEntry hostMod2 = hostBox.Db.Mods.Single(m => m.Uuid == uuid2);
        ModEntry hostMod3 = hostBox.Db.Mods.Single(m => m.Uuid == uuid3);

        // Attach tracked Data loose file to hostMod2
        string looseSha = await HashService.ComputeFileSha256Async(hostLooseFull);
        hostMod2.Kind = ModKind.Hybrid;
        hostMod2.TrackedFiles.Add(new TrackedFileRecord
        {
            Target = TrackedFileTarget.DataFolder,
            RelativePath = trackedRelPath,
            FileSizeBytes = new FileInfo(hostLooseFull).Length,
            Sha256 = looseSha
        });
        hostMod2.ContentHash = HashService.ComputeCompositeHash(new[]
        {
            ($"pak:{hostMod2.PakFileName}", hostMod2.EffectivePakSha256 ?? string.Empty),
            ($"Data:{trackedRelPath}", looseSha)
        });

        var syncCfg = new ProfileSyncConfig
        {
            Provider = SyncProviderKind.LocalFolder,
            Role = SyncRole.Host,
            LocalSyncFolderPath = syncDir,
            IncludeTrackedLooseMods = true
        };
        var hostProfile = new ModProfile
        {
            Name = "CoopAdventure",
            ModIds = new List<string> { hostMod1.Id, hostMod2.Id, hostMod3.Id },
            SyncConfig = syncCfg
        };
        hostBox.Db.Profiles.Add(hostProfile);
        hostBox.Db.ActiveProfileId = hostProfile.Id;

        // Pre-seed SharedMod1 into Client's Vault so client should reuse it with 0 B downloaded
        string clientVaultStage = Path.Combine(clientBox.Root, "vault_seed");
        Directory.CreateDirectory(clientVaultStage);
        CreatePak(Path.Combine(clientVaultStage, "SharedMod1.pak"), "SharedMod1", uuid1, pak1Content);
        await ModLibraryService.BulkImportFromBackupFolderAsync(clientVaultStage, clientBox.Settings, clientBox.Db, clientCache, moveInsteadOfCopy: true);
        TestAssert.Equal(ModLocation.Vault, clientBox.Db.Mods.Single(m => m.Uuid == uuid1).Location, "Client pre-seeded SharedMod1 sits in Vault");

        // Publish #1
        var transport = new FolderSyncTransport(syncDir);
        (ModpackSyncManifest m1, Dictionary<string, string> map1, byte[] orderBytes1, List<string> w1) =
            await ModpackSyncService.BuildLocalManifestAsync(hostProfile, syncCfg, hostBox.Settings, hostBox.Db, hostCache);
        SyncPublishPlan pubPlan1 = await ModpackSyncService.BuildPublishPlanAsync(m1, map1, orderBytes1, w1, transport);
        TestAssert.Equal(5, pubPlan1.UploadNewCount, "Initial publish uploads 3 PAKs + 1 loose file + 1 Order JSON");

        SyncPublishResult pubRes1 = await ModpackSyncService.ExecutePublishAsync(pubPlan1, transport);
        TestAssert.True(pubRes1.Success, "Publish #1 succeeded");
        TestAssert.Equal(1, pubRes1.NewRevision, "Revision starts at 1");
        TestAssert.True(File.Exists(Path.Combine(syncDir, ModpackSyncService.ManifestFileName)), "sync_manifest.json written");
        TestAssert.True(File.Exists(Path.Combine(syncDir, "Mods", "SharedMod1.pak")), "Synced PAK exists");

        // Verify GameProcessGuard blocks Pull while BG3 is running
        SyncPullPlan pullPlan1 = await ModpackSyncService.BuildPullPlanAsync(transport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.Equal(1, pullPlan1.ReusedCount, "Client reuses SharedMod1 from Vault (0 B)");
        TestAssert.Equal(3, pullPlan1.DownloadCount, "Client only downloads ModTwo.pak, loose file, and ModThree.pak");

        bool pullBlockedByGame = false;
        using (GameProcessGuard.OverrideForTests(() => new[] { new RunningGameProcess(777, "bg3", "Baldur's Gate 3 (Vulkan - bg3.exe)") }))
        {
            try
            {
                await ModpackSyncService.ExecutePullAsync(pullPlan1, transport, clientBox.Settings, clientBox.Db, clientCache);
            }
            catch (GameRunningException)
            {
                pullBlockedByGame = true;
            }
        }

        TestAssert.True(pullBlockedByGame, "Pull refuses execution while BG3 is running");

        // Execute Pull #1 cleanly
        SyncPullResult pullRes1 = await ModpackSyncService.ExecutePullAsync(pullPlan1, transport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.True(pullRes1.Success, "Pull #1 succeeded");
        TestAssert.Equal(3, pullRes1.DownloadedFileCount, "Downloaded exactly 3 missing files");
        TestAssert.Equal(1, pullRes1.ReusedModCount, "Reused SharedMod1 from Vault");
        TestAssert.True(File.Exists(Path.Combine(clientBox.Settings.ModsFolder, "SharedMod1.pak")), "SharedMod1 activated from Vault");
        TestAssert.True(File.Exists(Path.Combine(clientBox.Settings.ModsFolder, "ModTwo.pak")), "ModTwo installed");
        TestAssert.True(File.Exists(Path.Combine(clientBox.Settings.ModsFolder, "ModThree.pak")), "ModThree installed");
        TestAssert.True(File.Exists(Path.Combine(clientBox.Settings.DataFolder, trackedRelPath.Replace('/', Path.DirectorySeparatorChar))), "Tracked loose file installed");

        List<ModSettingsEntry> clientOrder1 = Bg3LoadOrderService.ReadModSettingsLsx(clientBox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(3, clientOrder1.Count, "Client modsettings.lsx has 3 active mods");
        TestAssert.Equal(uuid1, clientOrder1[0].Uuid, "Order #1 matches SharedMod1");
        TestAssert.Equal(uuid2, clientOrder1[1].Uuid, "Order #2 matches ModTwo");
        TestAssert.Equal(uuid3, clientOrder1[2].Uuid, "Order #3 matches ModThree");

        // Host makes incremental edit: updates ModTwo.pak, removes ModThree, reverses order (ModTwo before SharedMod1)
        CreatePak(pak2Path, "ModTwo", uuid2, "mod-two-v2-updated"u8.ToArray());
        (BG3ModpackTools.Core.Models.PakInfo updatedInfo2, string newSha2, _) = await HashService.InspectPakCachedAsync(pak2Path, hostCache, computeHash: true, forceRefresh: true);
        hostMod2.PakSha256 = newSha2;
        hostMod2.ContentHash = HashService.ComputeCompositeHash(new[]
        {
            ($"pak:{hostMod2.PakFileName}", newSha2),
            ($"Data:{trackedRelPath}", looseSha)
        });
        hostProfile.ModIds = new List<string> { hostMod2.Id, hostMod1.Id };

        (ModpackSyncManifest m2, Dictionary<string, string> map2, byte[] orderBytes2, List<string> w2) =
            await ModpackSyncService.BuildLocalManifestAsync(hostProfile, syncCfg, hostBox.Settings, hostBox.Db, hostCache);
        SyncPublishPlan pubPlan2 = await ModpackSyncService.BuildPublishPlanAsync(m2, map2, orderBytes2, w2, transport);

        // Unchanged: SharedMod1.pak + CustomTint.txt (2); Updated: ModTwo.pak + Order JSON (2); Deleted: ModThree.pak (1)
        TestAssert.Equal(0, pubPlan2.UploadNewCount, "Delta publish #2 has 0 UploadNew");
        TestAssert.Equal(2, pubPlan2.UploadUpdatedCount, "Delta publish #2 updates ModTwo.pak and Order JSON only");
        TestAssert.Equal(2, pubPlan2.UnchangedCount, "Delta publish #2 skips SharedMod1.pak and CustomTint.txt");
        TestAssert.Equal(1, pubPlan2.DeleteRemoteCount, "Delta publish #2 deletes ModThree.pak from sync dir");

        SyncPublishResult pubRes2 = await ModpackSyncService.ExecutePublishAsync(pubPlan2, transport);
        TestAssert.True(pubRes2.Success, "Publish #2 succeeded");
        TestAssert.Equal(2, pubRes2.NewRevision, "Revision bumped to 2");
        TestAssert.False(File.Exists(Path.Combine(syncDir, "Mods", "ModThree.pak")), "Removed mod cleaned from sync folder");

        // Client Pull #2 -> only downloads updated ModTwo.pak, parks ModThree into Vault (recoverable!), reorders modsettings.lsx
        SyncPullPlan pullPlan2 = await ModpackSyncService.BuildPullPlanAsync(transport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.Equal(1, pullPlan2.DownloadCount, "Client delta pull downloads ONLY updated ModTwo.pak");
        TestAssert.True(pullPlan2.ModsToParkToVault.Any(m => m.Uuid == uuid3), "ModThree scheduled to park in Vault");

        SyncPullResult pullRes2 = await ModpackSyncService.ExecutePullAsync(pullPlan2, transport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.True(pullRes2.Success, "Pull #2 succeeded");
        TestAssert.Equal(1, pullRes2.DownloadedFileCount, "Client downloaded 1 changed file");
        TestAssert.False(File.Exists(Path.Combine(clientBox.Settings.ModsFolder, "ModThree.pak")), "ModThree removed from Mods/");
        ModEntry clientMod3 = clientBox.Db.Mods.Single(m => m.Uuid == uuid3);
        TestAssert.Equal(ModLocation.Vault, clientMod3.Location, "ModThree parked safely in Vault rather than deleted");
        TestAssert.True(File.Exists(ModLibraryService.GetVaultPakPath(clientBox.Settings.VaultFolder, clientMod3)), "ModThree .pak exists in Vault");

        List<ModSettingsEntry> clientOrder2 = Bg3LoadOrderService.ReadModSettingsLsx(clientBox.Settings.ModSettingsLsxPath);
        TestAssert.Equal(2, clientOrder2.Count, "Client modsettings.lsx now has 2 mods");
        TestAssert.Equal(uuid2, clientOrder2[0].Uuid, "Reordered #1 matches ModTwo");
        TestAssert.Equal(uuid1, clientOrder2[1].Uuid, "Reordered #2 matches SharedMod1");
    }

    private static async Task TestLanHostServerAndClientTransportEndToEndAsync()
    {
        using var hostBox = new TempSandbox();
        using var clientBox = new TempSandbox();
        var hostCache = new PakMetadataCache();
        var clientCache = new PakMetadataCache();

        string uuid = "44444444-dddd-0000-0000-000000000004";
        string pakPath = Path.Combine(hostBox.Settings.ModsFolder, "LanPackMod.pak");
        CreatePak(pakPath, "LanPackMod", uuid, "lan-streaming-payload-0123456789ABCDEF"u8.ToArray());

        await ModLibraryService.ScanAndAdoptActiveModsAsync(hostBox.Settings, hostBox.Db, hostCache);
        ModEntry mod = hostBox.Db.Mods.Single();
        var profile = new ModProfile
        {
            Name = "LanCoopPack",
            ModIds = new List<string> { mod.Id },
            SyncConfig = new ProfileSyncConfig { Role = SyncRole.Host, Provider = SyncProviderKind.LanPeer, LastSyncedRevision = 3 }
        };
        hostBox.Db.Profiles.Add(profile);

        (ModpackSyncManifest manifest, Dictionary<string, string> fileMap, byte[] orderBytes, _) =
            await ModpackSyncService.BuildLocalManifestAsync(profile, profile.SyncConfig, hostBox.Settings, hostBox.Db, hostCache);
        manifest.Revision = 3;

        string pin = "482915";
        await using var server = new LanSyncHostServer(port: 0, manifest, fileMap, orderBytes, pin);
        TestAssert.True(server.BoundPort > 0, "LanSyncHostServer bound to ephemeral port");
        string endpoint = $"127.0.0.1:{server.BoundPort}";

        // Public info without PIN works
        LanHostPublicInfo info = await LanSyncTransport.ProbeHostInfoAsync(endpoint);
        TestAssert.Equal("LanCoopPack", info.ProfileName, "LAN /info returns profile name");
        TestAssert.Equal(3, info.Revision, "LAN /info returns revision");

        // Wrong PIN rejected (401)
        var wrongPinTransport = new LanSyncTransport(endpoint, "000000");
        bool threwUnauthorized = false;
        try
        {
            await wrongPinTransport.ReadManifestAsync();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase))
        {
            threwUnauthorized = true;
        }

        TestAssert.True(threwUnauthorized, "Wrong PIN rejected with 401");

        // Path traversal / outside-manifest file request rejected even with valid PIN
        using (var rawClient = new HttpClient())
        {
            using var travReq = new HttpRequestMessage(HttpMethod.Get, $"http://{endpoint}/api/v1/file?path=../settings.json");
            travReq.Headers.Add(LanSyncProtocol.PinHeaderName, pin);
            using HttpResponseMessage travResp = await rawClient.SendAsync(travReq);
            TestAssert.Equal(HttpStatusCode.Forbidden, travResp.StatusCode, "Traversal path rejected with 403 Forbidden");

            // Range resume check against Mods/LanPackMod.pak
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"http://{endpoint}/api/v1/file?path={Uri.EscapeDataString("Mods/LanPackMod.pak")}");
            rangeReq.Headers.Add(LanSyncProtocol.PinHeaderName, pin);
            rangeReq.Headers.Range = new RangeHeaderValue(10, null);
            using HttpResponseMessage rangeResp = await rawClient.SendAsync(rangeReq);
            TestAssert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode, "Range header returns 206 Partial Content");
            byte[] slice = await rangeResp.Content.ReadAsByteArrayAsync();
            byte[] fullBytes = await File.ReadAllBytesAsync(pakPath);
            TestAssert.Equal(fullBytes.Length - 10, slice.Length, "Range slice length matches fullLength - 10");
        }

        // Full LAN Client Pull with correct PIN (and hyphenated formatting normalization)
        var clientTransport = new LanSyncTransport(endpoint, "482-915");
        SyncPullPlan lanPlan = await ModpackSyncService.BuildPullPlanAsync(clientTransport, clientBox.Settings, clientBox.Db, clientCache);
        SyncPullResult lanRes = await ModpackSyncService.ExecutePullAsync(lanPlan, clientTransport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.True(lanRes.Success, "LAN pull succeeded");
        TestAssert.Equal(1, lanRes.DownloadedFileCount, "LAN downloaded LanPackMod.pak");
        TestAssert.Equal(
            await HashService.ComputeFileSha256Async(pakPath),
            await HashService.ComputeFileSha256Async(Path.Combine(clientBox.Settings.ModsFolder, "LanPackMod.pak")),
            "LAN streamed PAK SHA-256 matches host bit-for-bit");
        TestAssert.True(server.TotalBytesServed > 0, "Host server tracked bytes served");
    }

    private static async Task TestGoogleDriveApiTransportAndDpapiAuthStoreAsync()
    {
        // 1. Folder URL & ID parsing
        TestAssert.Equal(
            "1AbCdEfGhIjKlMnOpQrStUvWxYz",
            GoogleDriveOAuthService.ParseFolderIdFromInput("https://drive.google.com/drive/u/0/folders/1AbCdEfGhIjKlMnOpQrStUvWxYz?usp=sharing"),
            "Extracts folder ID from Drive sharing URL");
        TestAssert.Equal(
            "1AbCdEfGhIjKlMnOpQrStUvWxYz",
            GoogleDriveOAuthService.ParseFolderIdFromInput("1AbCdEfGhIjKlMnOpQrStUvWxYz"),
            "Accepts raw folder ID");

        // 2. Windows DPAPI encryption & auth store round-trip
        if (OperatingSystem.IsWindows())
        {
            using var box = new TempSandbox();
            string oauthJson = """{"installed":{"client_id":"test-client-id.apps.googleusercontent.com","client_secret":"super-secret-value"}}""";
            (string cid, string sec) = GoogleDriveAuthStore.ParseOAuthClientJson(oauthJson);
            TestAssert.Equal("test-client-id.apps.googleusercontent.com", cid, "Parsed client_id");
            TestAssert.Equal("super-secret-value", sec, "Parsed client_secret");

            GoogleDriveAuthStore.Save(box.Root, new GoogleDriveAuthData
            {
                ClientId = cid,
                ClientSecret = sec,
                AccessToken = "access-123",
                RefreshToken = "refresh-456",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                AccountEmail = "player@example.com"
            });

            byte[] rawFileBytes = await File.ReadAllBytesAsync(GoogleDriveAuthStore.GetAuthFilePath(box.Root));
            string rawAsAscii = Encoding.UTF8.GetString(rawFileBytes);
            TestAssert.False(rawAsAscii.Contains("super-secret-value", StringComparison.Ordinal), "Auth file must NOT store secrets in plaintext");
            TestAssert.False(rawAsAscii.Contains("refresh-456", StringComparison.Ordinal), "Auth file must NOT store refresh token in plaintext");

            GoogleDriveAuthData? reloaded = GoogleDriveAuthStore.Load(box.Root);
            TestAssert.True(reloaded is not null, "DPAPI auth store reloaded");
            TestAssert.Equal("super-secret-value", reloaded!.ClientSecret, "DPAPI decrypted client secret");
            TestAssert.Equal("refresh-456", reloaded.RefreshToken, "DPAPI decrypted refresh token");
        }

        // 3. GoogleDriveApiTransport delta publish + resumable chunked upload + download + trash delete via mock HttpMessageHandler
        using var syncBox = new TempSandbox();
        var cache = new PakMetadataCache();

        string unchangedPak = Path.Combine(syncBox.Settings.ModsFolder, "UnchangedDriveMod.pak");
        string newPak = Path.Combine(syncBox.Settings.ModsFolder, "NewDriveMod.pak");
        byte[] unchangedBytes;
        CreatePak(unchangedPak, "UnchangedDriveMod", "55555555-0000-0000-0000-000000000005", "unchanged-drive-payload"u8.ToArray());
        unchangedBytes = await File.ReadAllBytesAsync(unchangedPak);
        string unchangedSha = await HashService.ComputeFileSha256Async(unchangedPak);

        CreatePak(newPak, "NewDriveMod", "66666666-0000-0000-0000-000000000006", "new-drive-payload"u8.ToArray());

        await ModLibraryService.ScanAndAdoptActiveModsAsync(syncBox.Settings, syncBox.Db, cache);
        ModEntry mUnchanged = syncBox.Db.Mods.Single(m => m.PakFileName == "UnchangedDriveMod.pak");
        ModEntry mNew = syncBox.Db.Mods.Single(m => m.PakFileName == "NewDriveMod.pak");

        var cfg = new ProfileSyncConfig
        {
            Provider = SyncProviderKind.GoogleDriveApi,
            Role = SyncRole.Host,
            GoogleDriveFolderId = "root-folder-id"
        };
        var prof = new ModProfile
        {
            Name = "DrivePack",
            ModIds = new List<string> { mUnchanged.Id, mNew.Id },
            SyncConfig = cfg
        };
        syncBox.Db.Profiles.Add(prof);

        var handler = new FakeGoogleDriveHandler("root-folder-id");
        // Seed remote Drive with UnchangedDriveMod.pak (exact same sha256Checksum!) and StaleRemovedMod.pak from Revision 1
        string modsFolderId = handler.EnsureFolder("root-folder-id", "Mods");
        handler.SeedFile(modsFolderId, "UnchangedDriveMod.pak", unchangedBytes, unchangedSha);
        byte[] staleBytes = "old-stale-mod"u8.ToArray();
        handler.SeedFile(modsFolderId, "StaleRemovedMod.pak", staleBytes, Convert.ToHexString(SHA256.HashData(staleBytes)).ToLowerInvariant());

        var prevManifest = new ModpackSyncManifest
        {
            SyncPackId = cfg.SyncPackId,
            ProfileName = "DrivePack",
            Revision = 1,
            OrderJsonFileName = "DrivePack.json",
            Files = new List<SyncedFileEntry>
            {
                new()
                {
                    RelativeSyncPath = "Mods/UnchangedDriveMod.pak",
                    Category = SyncFileCategory.ModPak,
                    FileSizeBytes = unchangedBytes.Length,
                    Sha256 = unchangedSha
                },
                new()
                {
                    RelativeSyncPath = "Mods/StaleRemovedMod.pak",
                    Category = SyncFileCategory.ModPak,
                    FileSizeBytes = staleBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(staleBytes)).ToLowerInvariant()
                }
            }
        };
        byte[] prevManifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(prevManifest));
        handler.SeedFile("root-folder-id", ModpackSyncService.ManifestFileName, prevManifestBytes, Convert.ToHexString(SHA256.HashData(prevManifestBytes)).ToLowerInvariant());

        using var httpClient = new HttpClient(handler);
        var driveTransport = new GoogleDriveApiTransport("root-folder-id", _ => Task.FromResult("fake-token"), httpClient);

        (ModpackSyncManifest localManifest, Dictionary<string, string> localMap, byte[] orderBytes, List<string> warnings) =
            await ModpackSyncService.BuildLocalManifestAsync(prof, cfg, syncBox.Settings, syncBox.Db, cache);
        SyncPublishPlan pubPlan = await ModpackSyncService.BuildPublishPlanAsync(localManifest, localMap, orderBytes, warnings, driveTransport);

        TestAssert.Equal(1, pubPlan.UnchangedCount, "Drive sha256Checksum delta skips UnchangedDriveMod.pak");
        TestAssert.Equal(2, pubPlan.UploadNewCount, "Uploads NewDriveMod.pak and DrivePack.json");
        TestAssert.Equal(1, pubPlan.DeleteRemoteCount, "Marks StaleRemovedMod.pak for Drive trash deletion");

        SyncPublishResult pubRes = await ModpackSyncService.ExecutePublishAsync(pubPlan, driveTransport);
        TestAssert.True(pubRes.Success, "Drive API delta publish succeeded");
        TestAssert.Equal(2, pubRes.NewRevision, "Drive revision bumped to 2");
        TestAssert.False(handler.IsActiveFile(modsFolderId, "StaleRemovedMod.pak"), "StaleRemovedMod.pak moved to Drive Trash");
        TestAssert.True(handler.IsActiveFile(modsFolderId, "NewDriveMod.pak"), "NewDriveMod.pak uploaded via resumable API");

        // Verify download back via GoogleDriveApiTransport matches NewDriveMod.pak byte-for-byte
        string downloadedTemp = Path.Combine(syncBox.Root, "dl_new_drive.pak");
        await driveTransport.DownloadFileAsync("Mods/NewDriveMod.pak", downloadedTemp);
        TestAssert.Equal(
            await HashService.ComputeFileSha256Async(newPak),
            await HashService.ComputeFileSha256Async(downloadedTemp),
            "Drive API downloaded PAK matches uploaded SHA-256");
    }

    private static void CreatePak(string pakPath, string modName, string uuid, byte[] payload)
    {
        TestPakBuilder.CreatePakV18(pakPath, new[]
        {
            ($"Mods/{modName}/meta.lsx", Encoding.UTF8.GetBytes(TestPakBuilder.BuildMetaLsx(modName, uuid, modName)), TestPakBuilder.PayloadCompression.None),
            ($"Public/{modName}/data.bin", payload, TestPakBuilder.PayloadCompression.None)
        });
    }

    private sealed class FakeGoogleDriveHandler : HttpMessageHandler
    {
        private sealed class FakeItem
        {
            public required string Id { get; init; }
            public required string ParentId { get; init; }
            public required string Name { get; set; }
            public required string MimeType { get; init; }
            public bool Trashed { get; set; }
            public byte[] Content { get; set; } = Array.Empty<byte>();
            public string Sha256 { get; set; } = string.Empty;
        }

        private sealed class FakeUploadSession
        {
            public string? ExistingFileId { get; init; }
            public string? ParentId { get; init; }
            public required string FileName { get; init; }
            public MemoryStream Buffer { get; } = new();
        }

        private readonly Dictionary<string, FakeItem> _items = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FakeUploadSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
        private int _nextId = 1;

        public FakeGoogleDriveHandler(string rootFolderId)
        {
            _items[rootFolderId] = new FakeItem
            {
                Id = rootFolderId,
                ParentId = string.Empty,
                Name = "Root",
                MimeType = "application/vnd.google-apps.folder"
            };
        }

        public string EnsureFolder(string parentId, string name)
        {
            FakeItem? existing = _items.Values.FirstOrDefault(i =>
                !i.Trashed && i.ParentId == parentId && i.Name == name && i.MimeType == "application/vnd.google-apps.folder");
            if (existing is not null)
            {
                return existing.Id;
            }

            string id = $"folder-{_nextId++}";
            _items[id] = new FakeItem
            {
                Id = id,
                ParentId = parentId,
                Name = name,
                MimeType = "application/vnd.google-apps.folder"
            };
            return id;
        }

        public string SeedFile(string parentId, string name, byte[] bytes, string sha256)
        {
            string id = $"file-{_nextId++}";
            _items[id] = new FakeItem
            {
                Id = id,
                ParentId = parentId,
                Name = name,
                MimeType = "application/octet-stream",
                Content = bytes,
                Sha256 = sha256
            };
            return id;
        }

        public bool IsActiveFile(string parentId, string name)
            => _items.Values.Any(i => !i.Trashed && i.ParentId == parentId && i.Name == name);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            string path = uri.AbsolutePath;
            string query = uri.Query;

            // Resumable upload chunk PUT
            if (request.Method == HttpMethod.Put && path.StartsWith("/upload-session/", StringComparison.OrdinalIgnoreCase))
            {
                string sid = path["/upload-session/".Length..];
                FakeUploadSession sess = _sessions[sid];
                byte[] chunk = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                sess.Buffer.Write(chunk, 0, chunk.Length);

                byte[] totalBytes = sess.Buffer.ToArray();
                string sha = Convert.ToHexString(SHA256.HashData(totalBytes)).ToLowerInvariant();
                FakeItem saved;
                if (!string.IsNullOrWhiteSpace(sess.ExistingFileId) && _items.TryGetValue(sess.ExistingFileId, out FakeItem? existing))
                {
                    existing.Content = totalBytes;
                    existing.Sha256 = sha;
                    existing.Trashed = false;
                    saved = existing;
                }
                else
                {
                    string fid = SeedFile(sess.ParentId!, sess.FileName, totalBytes, sha);
                    saved = _items[fid];
                }

                string metaJson = JsonSerializer.Serialize(new
                {
                    id = saved.Id,
                    name = saved.Name,
                    size = saved.Content.Length.ToString(),
                    sha256Checksum = saved.Sha256
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(metaJson, Encoding.UTF8, "application/json")
                };
            }

            // Resumable upload init (POST new or PATCH existing)
            if (path.StartsWith("/upload/drive/v3/files", StringComparison.OrdinalIgnoreCase) &&
                query.Contains("uploadType=resumable", StringComparison.OrdinalIgnoreCase))
            {
                string bodyJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                using JsonDocument doc = JsonDocument.Parse(bodyJson);
                string fileName = doc.RootElement.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString()! : "file";
                string? existingId = path.Length > "/upload/drive/v3/files".Length
                    ? path.TrimEnd('/').Split('/').Last()
                    : null;
                string? parentId = doc.RootElement.TryGetProperty("parents", out JsonElement pEl) && pEl.GetArrayLength() > 0
                    ? pEl[0].GetString()
                    : null;

                string sid = Guid.NewGuid().ToString("N");
                _sessions[sid] = new FakeUploadSession
                {
                    ExistingFileId = existingId,
                    ParentId = parentId,
                    FileName = fileName
                };

                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Headers.Location = new Uri($"https://www.googleapis.com/upload-session/{sid}");
                return resp;
            }

            // GET /drive/v3/files?q=... (list folder)
            if (request.Method == HttpMethod.Get && string.Equals(path, "/drive/v3/files", StringComparison.OrdinalIgnoreCase))
            {
                Match qMatch = Regex.Match(Uri.UnescapeDataString(query), @"'([^']+)'\s+in\s+parents");
                string parentId = qMatch.Success ? qMatch.Groups[1].Value : string.Empty;
                var children = _items.Values
                    .Where(i => !i.Trashed && string.Equals(i.ParentId, parentId, StringComparison.OrdinalIgnoreCase))
                    .Select(i => new
                    {
                        id = i.Id,
                        name = i.Name,
                        mimeType = i.MimeType,
                        size = i.Content.Length.ToString(),
                        sha256Checksum = i.Sha256,
                        modifiedTime = DateTime.UtcNow.ToString("O")
                    })
                    .ToList();

                string listJson = JsonSerializer.Serialize(new { files = children });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, Encoding.UTF8, "application/json")
                };
            }

            // File operations /drive/v3/files/{id}
            if (path.StartsWith("/drive/v3/files/", StringComparison.OrdinalIgnoreCase))
            {
                string fileId = Uri.UnescapeDataString(path["/drive/v3/files/".Length..]);
                if (!_items.TryGetValue(fileId, out FakeItem? item))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (request.Method == HttpMethod.Get && query.Contains("alt=media", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(item.Content)
                    };
                }

                if (request.Method == HttpMethod.Patch)
                {
                    string patchJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                    using JsonDocument doc = JsonDocument.Parse(patchJson);
                    if (doc.RootElement.TryGetProperty("trashed", out JsonElement tr) && tr.ValueKind == JsonValueKind.True)
                    {
                        item.Trashed = true;
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                }
            }

            // POST /drive/v3/files (create folder)
            if (request.Method == HttpMethod.Post && string.Equals(path, "/drive/v3/files", StringComparison.OrdinalIgnoreCase))
            {
                string postJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                using JsonDocument doc = JsonDocument.Parse(postJson);
                string name = doc.RootElement.GetProperty("name").GetString()!;
                string parent = doc.RootElement.GetProperty("parents")[0].GetString()!;
                string id = EnsureFolder(parent, name);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { id }), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }
    }

    private static async Task TestModConfigDiscoverySyncAndClientChoiceAsync()
    {
        using var hostBox = new TempSandbox();
        using var clientBox = new TempSandbox();
        string syncDir = Path.Combine(hostBox.Root, "ModConfigSyncShare");
        Directory.CreateDirectory(syncDir);

        var hostCache = new PakMetadataCache();
        var clientCache = new PakMetadataCache();

        string ceUuid = "77777777-aaaa-bbbb-cccc-000000000007";
        string cePak = Path.Combine(hostBox.Settings.ModsFolder, "CombatExtender.pak");
        CreatePak(cePak, "CombatExtender", ceUuid, "combat-extender-pak"u8.ToArray());

        // Host configs: CombatExtender.json + BG3MCM settings.json + ProgressionBaseline.json (excluded by default)
        string hostSeRoot = ModConfigService.ResolveScriptExtenderConfigFolder(hostBox.Settings);
        string hostCeJson = Path.Combine(hostSeRoot, "CombatExtender.json");
        string hostMcmJson = Path.Combine(hostSeRoot, "BG3MCM", "Profiles", "Default", "CombatExtender", "settings.json");
        string hostBaselineJson = Path.Combine(hostSeRoot, "Expansion", "ProgressionBaseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(hostMcmJson)!);
        Directory.CreateDirectory(Path.GetDirectoryName(hostBaselineJson)!);

        const string hostCeContent = """{"Difficulty":"Brutal","Scaling":1.5}""";
        const string hostMcmContent = """{"preset":"host-tactician-plus"}""";
        await File.WriteAllTextAsync(hostCeJson, hostCeContent);
        await File.WriteAllTextAsync(hostMcmJson, hostMcmContent);
        await File.WriteAllTextAsync(hostBaselineJson, """{"baseline":true}""");

        List<DiscoveredModConfigFile> discovered = ModConfigService.DiscoverModConfigFiles(hostBox.Settings);
        TestAssert.Equal(3, discovered.Count, "Discovers all 3 Script Extender JSON files");
        TestAssert.True(discovered.Single(d => d.ConfigKey == "ScriptExtender/CombatExtender.json").IsSelectedByDefault, "CombatExtender.json selected by default");
        TestAssert.False(discovered.Single(d => d.ConfigKey == "ScriptExtender/Expansion/ProgressionBaseline.json").IsSelectedByDefault, "ProgressionBaseline.json skipped by default");

        await ModLibraryService.ScanAndAdoptActiveModsAsync(hostBox.Settings, hostBox.Db, hostCache);
        ModEntry ceMod = hostBox.Db.Mods.Single();
        var hostConfig = new ProfileSyncConfig
        {
            Provider = SyncProviderKind.LocalFolder,
            Role = SyncRole.Host,
            IncludeModConfigs = true
        };
        var hostProfile = new ModProfile
        {
            Name = "CombatPack",
            ModIds = new List<string> { ceMod.Id },
            SyncConfig = hostConfig
        };
        hostBox.Db.Profiles.Add(hostProfile);

        var hostTransport = new FolderSyncTransport(syncDir);
        (ModpackSyncManifest localManifest, Dictionary<string, string> localFileMap, byte[] orderBytes, List<string> warnings) =
            await ModpackSyncService.BuildLocalManifestAsync(hostProfile, hostConfig, hostBox.Settings, hostBox.Db, hostCache);

        TestAssert.Equal(2, localManifest.Files.Count(f => f.Category == SyncFileCategory.ModConfig), "Publishes only the 2 default mod configs");
        TestAssert.True(localManifest.Files.Any(f => f.RelativeSyncPath == "Configs/ScriptExtender/CombatExtender.json"), "Includes CombatExtender.json under Configs/");

        SyncPublishPlan pubPlan = await ModpackSyncService.BuildPublishPlanAsync(localManifest, localFileMap, orderBytes, warnings, hostTransport);
        SyncPublishResult pubRes = await ModpackSyncService.ExecutePublishAsync(pubPlan, hostTransport);
        TestAssert.True(pubRes.Success, "Host publish with mod configs succeeded");

        // Seed distinct local CombatExtender.json on Client
        string clientSeRoot = ModConfigService.ResolveScriptExtenderConfigFolder(clientBox.Settings);
        string clientCeJson = Path.Combine(clientSeRoot, "CombatExtender.json");
        string clientMcmJson = Path.Combine(clientSeRoot, "BG3MCM", "Profiles", "Default", "CombatExtender", "settings.json");
        Directory.CreateDirectory(clientSeRoot);
        const string localCeContent = """{"Difficulty":"CustomLocal"}""";
        await File.WriteAllTextAsync(clientCeJson, localCeContent);

        // Client Pull 1: includeModConfigs = false -> mods + load order sync, local config stays untouched!
        var clientTransport = new FolderSyncTransport(syncDir);
        SyncPullPlan skipPlan = await ModpackSyncService.BuildPullPlanAsync(
            clientTransport,
            clientBox.Settings,
            clientBox.Db,
            clientCache,
            includeModConfigs: false);

        TestAssert.Equal(2, skipPlan.ModConfigSkippedCount, "2 mod configs marked as skipped when Client opts out");
        TestAssert.Equal(1, skipPlan.DownloadCount, "Downloads only CombatExtender.pak when opting out of configs");
        SyncPullResult skipRes = await ModpackSyncService.ExecutePullAsync(skipPlan, clientTransport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.True(skipRes.Success, "Client pull without configs succeeded");
        TestAssert.Equal(2, skipRes.SkippedModConfigCount, "Result reports 2 skipped configs");
        TestAssert.Equal(localCeContent, await File.ReadAllTextAsync(clientCeJson), "Local CombatExtender.json remains untouched");
        TestAssert.False(File.Exists(clientMcmJson), "BG3MCM settings.json was NOT created when configs skipped");
        TestAssert.True(File.Exists(Path.Combine(clientBox.Settings.ModsFolder, "CombatExtender.pak")), "Mod PAK synced");

        // Client Pull 2: includeModConfigs = true (also verify over LAN P2P transport!) -> replaces configs & creates .bg3mpm_orig backup
        localManifest.Revision = Math.Max(1, pubRes.NewRevision);
        await using var lanServer = new LanSyncHostServer(0, localManifest, localFileMap, orderBytes, "654321");
        var lanTransport = new LanSyncTransport($"127.0.0.1:{lanServer.BoundPort}", "654321");

        SyncPullPlan applyPlan = await ModpackSyncService.BuildPullPlanAsync(
            lanTransport,
            clientBox.Settings,
            clientBox.Db,
            clientCache,
            includeModConfigs: true);

        TestAssert.Equal(2, applyPlan.ModConfigApplyCount, "Applies both host mod configs when Client opts in");
        SyncPullResult applyRes = await ModpackSyncService.ExecutePullAsync(applyPlan, lanTransport, clientBox.Settings, clientBox.Db, clientCache);
        TestAssert.True(applyRes.Success, "LAN pull with mod configs succeeded");
        TestAssert.Equal(2, applyRes.AppliedModConfigCount, "2 mod config files applied");
        TestAssert.Equal(hostCeContent, await File.ReadAllTextAsync(clientCeJson), "CombatExtender.json updated to Host config");
        TestAssert.Equal(hostMcmContent, await File.ReadAllTextAsync(clientMcmJson), "BG3MCM settings.json installed");
        TestAssert.True(File.Exists(clientCeJson + ".bg3mpm_orig"), "Previous local CombatExtender.json backed up as .bg3mpm_orig");
        TestAssert.Equal(localCeContent, await File.ReadAllTextAsync(clientCeJson + ".bg3mpm_orig"), "Backup contains exact prior local config content");
    }
}
