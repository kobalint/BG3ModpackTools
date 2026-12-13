using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.Tests;

internal static class AppUpdateTests
{
    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    public static async Task RunAllAsync()
    {
        TestVersionComparison();
        await TestFetchAndCheckForUpdateWithMockHttpAsync();
        await TestDownloadStageAndInProcessApplyAsync();
        TestStartupPreferenceCachingAndPersistence();
    }

    private static void TestVersionComparison()
    {
        TestAssert.True(AppUpdateService.IsNewerVersion("1.0.0", "v1.0.1"), "v1.0.1 > 1.0.0");
        TestAssert.True(AppUpdateService.IsNewerVersion("v1.0.0", "1.0.1"), "1.0.1 > v1.0.0");
        TestAssert.True(AppUpdateService.IsNewerVersion("1.0.0", "v1.1"), "v1.1 > 1.0.0");
        TestAssert.False(AppUpdateService.IsNewerVersion("1.0.0", "v1.0.0"), "v1.0.0 == 1.0.0");
        TestAssert.False(AppUpdateService.IsNewerVersion("1.0.0", "1.0.0.0"), "1.0.0.0 == 1.0.0");
        TestAssert.False(AppUpdateService.IsNewerVersion("1.0.0", "v0.9.9"), "v0.9.9 < 1.0.0");
        TestAssert.False(AppUpdateService.IsNewerVersion("1.0.0", "v1.0.0-beta.1"), "prerelease not newer than stable");
        TestAssert.True(AppUpdateService.IsNewerVersion("1.0.0-beta.1", "v1.0.0"), "stable newer than prerelease");
    }

    private static async Task TestFetchAndCheckForUpdateWithMockHttpAsync()
    {
        string api404 = "https://mock.github.local/404";
        using (var client404 = new HttpClient(new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))))
        {
            AppUpdateCheckResult res404 = await AppUpdateService.CheckForUpdateAsync("1.0.0", client404, api404);
            TestAssert.False(res404.UpdateAvailable, "404 returns UpdateAvailable = false cleanly");
            TestAssert.True(res404.LatestRelease is null, "404 returns null LatestRelease");
        }

        string apiUrl = "https://mock.github.local/latest";
        string releaseJsonSame = JsonSerializer.Serialize(new
        {
            tag_name = "v1.0.0",
            name = "Initial Release",
            body = "Release body",
            html_url = "https://github.com/kobalint/BG3ModpackTools/releases/tag/v1.0.0",
            assets = new object[]
            {
                new { name = "BG3ModpackTools.zip", browser_download_url = "https://mock.github.local/dl/app.zip", size = 100 }
            }
        });

        using (var clientSame = new HttpClient(new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releaseJsonSame, Encoding.UTF8, "application/json")
        })))
        {
            AppUpdateCheckResult resSame = await AppUpdateService.CheckForUpdateAsync("1.0.0", clientSame, apiUrl);
            TestAssert.False(resSame.UpdateAvailable, "Same tag v1.0.0 is not newer than 1.0.0");
        }

        string releaseJsonNew = JsonSerializer.Serialize(new
        {
            tag_name = "v1.2.0",
            name = "BG3 Modpack Tools 1.2.0",
            body = "- Added self-updater\n- Bug fixes",
            html_url = "https://github.com/kobalint/BG3ModpackTools/releases/tag/v1.2.0",
            assets = new object[]
            {
                new { name = "checksums.txt", browser_download_url = "https://mock.github.local/dl/checksums.txt", size = 32 },
                new { name = "OtherHelper.zip", browser_download_url = "https://mock.github.local/dl/other.zip", size = 500 },
                new { name = "BG3ModpackTools.exe", browser_download_url = "https://mock.github.local/dl/app.exe", size = 900 },
                new { name = "BG3ModpackTools.zip", browser_download_url = "https://mock.github.local/dl/BG3ModpackTools.zip", size = 700 }
            }
        });

        using (var clientNew = new HttpClient(new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releaseJsonNew, Encoding.UTF8, "application/json")
        })))
        {
            AppUpdateCheckResult resNew = await AppUpdateService.CheckForUpdateAsync("1.0.0", clientNew, apiUrl);
            TestAssert.True(resNew.UpdateAvailable, "v1.2.0 > 1.0.0");
            TestAssert.True(resNew.LatestRelease is not null, "LatestRelease populated");
            TestAssert.Equal("BG3ModpackTools.zip", resNew.LatestRelease!.AssetName, "Prioritizes BG3ModpackTools.zip over other assets");
            TestAssert.Equal("https://mock.github.local/dl/BG3ModpackTools.zip", resNew.LatestRelease.DownloadUrl, "Download URL matches");
            TestAssert.Equal("- Added self-updater\n- Bug fixes", resNew.LatestRelease.ReleaseNotes, "Release notes parsed");
        }
    }

    private static async Task TestDownloadStageAndInProcessApplyAsync()
    {
        using var sandbox = new TempSandbox();
        string appDir = Path.Combine(sandbox.Root, "100%Portable");
        string dataDir = Path.Combine(appDir, "data");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(dataDir);

        string targetExe = Path.Combine(appDir, "BG3ModpackTools.exe");
        string targetAppDll = Path.Combine(appDir, "BG3ModpackTools.dll");
        string targetCoreDll = Path.Combine(appDir, "BG3ModpackTools.Core.dll");
        string userSettingsPath = Path.Combine(dataDir, "settings.json");

        await File.WriteAllBytesAsync(targetExe, "MZ_OLD_EXE"u8.ToArray());
        await File.WriteAllBytesAsync(targetAppDll, "MZ_OLD_APP_DLL"u8.ToArray());
        await File.WriteAllBytesAsync(targetCoreDll, "MZ_OLD_CORE_DLL"u8.ToArray());
        await File.WriteAllTextAsync(userSettingsPath, "{\"keep\":true}");

        byte[] newExeBytes = "MZ_NEW_VERSION_EXE_1_6_1"u8.ToArray();
        byte[] newAppDllBytes = "MZ_NEW_VERSION_APP_DLL"u8.ToArray();
        byte[] newCoreDllBytes = "MZ_NEW_VERSION_CORE_DLL"u8.ToArray();
        byte[] depsJsonBytes = "{\"runtimeTarget\":{}}"u8.ToArray();
        byte[] runtimeJsonBytes = "{\"runtimeOptions\":{}}"u8.ToArray();

        static byte[] BuildZip(IEnumerable<(string Name, byte[] Bytes)> entries)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach ((string name, byte[] bytes) in entries)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(name);
                    using Stream s = entry.Open();
                    s.Write(bytes, 0, bytes.Length);
                }
            }

            return ms.ToArray();
        }

        byte[] zipBytes = BuildZip(new[]
        {
            ("BG3ModpackTools/README.txt", "notes"u8.ToArray()),
            ("BG3ModpackTools/BG3ModpackTools.exe", newExeBytes),
            ("BG3ModpackTools/BG3ModpackTools.dll", newAppDllBytes),
            ("BG3ModpackTools/BG3ModpackTools.Core.dll", newCoreDllBytes),
            ("BG3ModpackTools/BG3ModpackTools.deps.json", depsJsonBytes),
            ("BG3ModpackTools/BG3ModpackTools.runtimeconfig.json", runtimeJsonBytes)
        });

        byte[] zipSlipBytes = BuildZip(new[]
        {
            ("../evil.exe", newExeBytes)
        });

        byte[] badInnerDllZipBytes = BuildZip(new[]
        {
            ("BG3ModpackTools.exe", newExeBytes),
            ("BG3ModpackTools.Core.dll", "NOT_A_PE_DLL"u8.ToArray())
        });

        byte[] incompleteMultiFileZipBytes = BuildZip(new[]
        {
            ("BG3ModpackTools.exe", newExeBytes),
            ("BG3ModpackTools.dll", newAppDllBytes)
        });

        string zipUrl = "https://mock.github.local/dl/BG3ModpackTools.zip";
        string exeUrl = "https://mock.github.local/dl/BG3ModpackTools.exe";
        string badUrl = "https://mock.github.local/dl/corrupt.exe";
        string zipSlipUrl = "https://mock.github.local/dl/slip.zip";
        string badInnerDllUrl = "https://mock.github.local/dl/baddll.zip";
        string incompleteMultiFileUrl = "https://mock.github.local/dl/incomplete.zip";

        using var httpClient = new HttpClient(new MockHttpMessageHandler(req =>
        {
            string u = req.RequestUri?.ToString() ?? string.Empty;
            if (u == zipUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }

            if (u == exeUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newExeBytes) };
            }

            if (u == badUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("<html>not-an-exe</html>"u8.ToArray()) };
            }

            if (u == zipSlipUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipSlipBytes) };
            }

            if (u == badInnerDllUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(badInnerDllZipBytes) };
            }

            if (u == incompleteMultiFileUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(incompleteMultiFileZipBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        // 1. Multi-file ZIP download, staging isolation, in-process atomic swap, and .old cleanup
        var releaseZip = new AppReleaseInfo("v1.6.1", "Release 1.6.1", "", "BG3ModpackTools.zip", zipUrl, zipBytes.Length, AppUpdateService.ReleasesPageUrl);
        StagedAppUpdate stagedZip = await AppUpdateService.DownloadAndStageUpdateAsync(releaseZip, targetExe, httpClient: httpClient);
        TestAssert.Equal(5, stagedZip.Files.Count, "Stages all 5 runtime files (stripping wrapper folder and skipping README.txt)");
        TestAssert.True(Directory.Exists(stagedZip.StagingDirectory), "Staging directory exists before apply");
        TestAssert.True((await File.ReadAllBytesAsync(targetExe)).SequenceEqual("MZ_OLD_EXE"u8.ToArray()), "Target files remain untouched until apply");

        AppUpdateService.ApplyStagedUpdateAndRelaunch(stagedZip, relaunch: false);
        TestAssert.False(Directory.Exists(stagedZip.StagingDirectory), "Apply cleans up staging directory");
        TestAssert.True((await File.ReadAllBytesAsync(targetExe)).SequenceEqual(newExeBytes), "Updated exe bytes written");
        TestAssert.True((await File.ReadAllBytesAsync(targetAppDll)).SequenceEqual(newAppDllBytes), "Updated App dll bytes written");
        TestAssert.True((await File.ReadAllBytesAsync(targetCoreDll)).SequenceEqual(newCoreDllBytes), "Updated Core dll bytes written");
        TestAssert.True(File.Exists(Path.Combine(appDir, "BG3ModpackTools.deps.json")), "Updated deps.json written");
        TestAssert.True(File.Exists(Path.Combine(appDir, "BG3ModpackTools.runtimeconfig.json")), "Updated runtimeconfig.json written");
        TestAssert.True(File.Exists(targetExe + ".old"), "Existing exe backed up as .old during in-process swap");
        TestAssert.True(File.Exists(targetCoreDll + ".old"), "Existing dll backed up as .old during in-process swap");
        TestAssert.Equal("{\"keep\":true}", await File.ReadAllTextAsync(userSettingsPath), "User data/settings.json preserved untouched");

        string customDllOld = Path.Combine(appDir, "CustomRuntime.dll.old");
        string customDllGuidOld = Path.Combine(appDir, "CustomRuntime.dll.old.1234abcd");
        await File.WriteAllBytesAsync(customDllOld, "OLD"u8.ToArray());
        await File.WriteAllBytesAsync(customDllGuidOld, "OLD2"u8.ToArray());

        AppUpdateService.CleanupStaleUpdateArtifacts(targetExe);
        TestAssert.False(File.Exists(targetExe + ".old"), "CleanupStaleUpdateArtifacts removes exe .old");
        TestAssert.False(File.Exists(targetAppDll + ".old"), "CleanupStaleUpdateArtifacts removes App dll .old");
        TestAssert.False(File.Exists(targetCoreDll + ".old"), "CleanupStaleUpdateArtifacts removes Core dll .old");
        TestAssert.False(File.Exists(customDllOld), "CleanupStaleUpdateArtifacts removes arbitrary runtime *.dll.old");
        TestAssert.False(File.Exists(customDllGuidOld), "CleanupStaleUpdateArtifacts removes fallback *.dll.old.<guid>");
        TestAssert.Equal("{\"keep\":true}", await File.ReadAllTextAsync(userSettingsPath), "Cleanup leaves data/settings.json untouched");

        // 2. Direct .exe download & in-process apply
        var releaseExe = new AppReleaseInfo("v1.6.1", "Release 1.6.1", "", "BG3ModpackTools.exe", exeUrl, newExeBytes.Length, AppUpdateService.ReleasesPageUrl);
        StagedAppUpdate stagedExe = await AppUpdateService.DownloadAndStageUpdateAsync(releaseExe, targetExe, httpClient: httpClient);
        TestAssert.Equal(1, stagedExe.Files.Count, "Direct .exe stages 1 runtime file");
        TestAssert.True((await File.ReadAllBytesAsync(stagedExe.Files[0].StagedSourcePath)).SequenceEqual(newExeBytes), "Direct .exe staged with exact bytes");
        AppUpdateService.ApplyStagedUpdateAndRelaunch(stagedExe, relaunch: false);
        AppUpdateService.CleanupStaleUpdateArtifacts(targetExe);

        // 3. Rejects non-PE corrupt download, zip-slip entry, and corrupted inner .dll
        var releaseBad = new AppReleaseInfo("v1.6.1", "Bad", "", "BG3ModpackTools.exe", badUrl, 24, AppUpdateService.ReleasesPageUrl);
        bool threwInvalidPe = false;
        try
        {
            await AppUpdateService.DownloadAndStageUpdateAsync(releaseBad, targetExe, httpClient: httpClient);
        }
        catch (InvalidDataException)
        {
            threwInvalidPe = true;
        }
        TestAssert.True(threwInvalidPe, "Rejects non-MZ corrupt payload");

        var releaseSlip = new AppReleaseInfo("v1.6.1", "Slip", "", "BG3ModpackTools.zip", zipSlipUrl, zipSlipBytes.Length, AppUpdateService.ReleasesPageUrl);
        bool threwSlip = false;
        try
        {
            await AppUpdateService.DownloadAndStageUpdateAsync(releaseSlip, targetExe, httpClient: httpClient);
        }
        catch (InvalidDataException)
        {
            threwSlip = true;
        }
        TestAssert.True(threwSlip, "Rejects zip-slip archive paths");

        var releaseBadDll = new AppReleaseInfo("v1.6.1", "BadDll", "", "BG3ModpackTools.zip", badInnerDllUrl, badInnerDllZipBytes.Length, AppUpdateService.ReleasesPageUrl);
        bool threwBadDll = false;
        try
        {
            await AppUpdateService.DownloadAndStageUpdateAsync(releaseBadDll, targetExe, httpClient: httpClient);
        }
        catch (InvalidDataException)
        {
            threwBadDll = true;
        }
        TestAssert.True(threwBadDll, "Rejects zip containing non-PE inner DLL");

        var releaseIncomplete = new AppReleaseInfo("v1.7.0", "Incomplete", "", "BG3ModpackTools.zip", incompleteMultiFileUrl, incompleteMultiFileZipBytes.Length, AppUpdateService.ReleasesPageUrl);
        bool threwIncomplete = false;
        try
        {
            await AppUpdateService.DownloadAndStageUpdateAsync(releaseIncomplete, targetExe, httpClient: httpClient);
        }
        catch (InvalidDataException)
        {
            threwIncomplete = true;
        }
        TestAssert.True(threwIncomplete, "Rejects multi-file zip missing .runtimeconfig.json");

        // 4. Rejects dotnet.exe host target
        bool threwDotnet = false;
        try
        {
            AppUpdateService.ValidateSelfUpdateTarget(@"C:\Program Files\dotnet\dotnet.exe");
        }
        catch (InvalidOperationException)
        {
            threwDotnet = true;
        }
        TestAssert.True(threwDotnet, "ValidateSelfUpdateTarget refuses overwriting dotnet.exe");
    }

    private static void TestStartupPreferenceCachingAndPersistence()
    {
        using var sandbox = new TempSandbox();
        TestAssert.True(new AppSettings().CheckUpdatesOnStartup, "CheckUpdatesOnStartup defaults to true");

        var store = new JsonStore(Path.Combine(sandbox.Root, "upd_store"));
        var settings = new AppSettings
        {
            ModsFolder = sandbox.Settings.ModsFolder,
            GameFolder = sandbox.Settings.GameFolder,
            DataFolder = sandbox.Settings.DataFolder,
            VaultFolder = sandbox.Settings.VaultFolder,
            CheckUpdatesOnStartup = false
        };
        store.SaveSettings(settings);

        AppSettings reloaded = store.LoadSettings();
        TestAssert.False(reloaded.CheckUpdatesOnStartup, "Cached declined CheckUpdatesOnStartup = false persists across reload");

        AppSettings afterDetect = PathAutoDetector.DetectDefaults(reloaded);
        TestAssert.False(afterDetect.CheckUpdatesOnStartup, "PathAutoDetector preserves CheckUpdatesOnStartup = false");
    }
}
