using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace BG3ModpackTools.Core.Services;

/// <summary>
/// Metadata for a published BG3ModpackTools release on GitHub.
/// </summary>
public sealed record AppReleaseInfo(
    string TagName,
    string ReleaseName,
    string ReleaseNotes,
    string? AssetName,
    string? DownloadUrl,
    long AssetSizeBytes,
    string HtmlUrl);

/// <summary>
/// Result of comparing the running BG3ModpackTools version against the latest GitHub release.
/// </summary>
public sealed record AppUpdateCheckResult(
    string CurrentVersion,
    AppReleaseInfo? LatestRelease,
    bool UpdateAvailable);

/// <summary>
/// One validated file staged for replacement in the target application directory.
/// </summary>
public sealed record StagedAppUpdateFile(
    string RelativePath,
    string StagedSourcePath,
    string TargetPath);

/// <summary>
/// Validated staged update payload ready for executable replacement upon app shutdown.
/// </summary>
public sealed record StagedAppUpdate(
    string TargetDirectory,
    string TargetExePath,
    IReadOnlyList<StagedAppUpdateFile> Files,
    string StagingDirectory,
    string ReleaseTag);

/// <summary>
/// Checks GitHub Releases for newer versions of BG3ModpackTools, downloads and validates
/// portable executables/archives, and launches a hidden self-replace script after shutdown.
/// </summary>
public static class AppUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/kobalint/BG3ModpackTools/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/kobalint/BG3ModpackTools/releases/latest";
    public const string ExecutableFileName = "BG3ModpackTools.exe";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static string GetCurrentAppVersion()
    {
        Assembly assembly = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        string? infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            string cleaned = (plusIdx > 0 ? infoVer[..plusIdx] : infoVer).Trim();
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        Version? asmVer = assembly.GetName().Version;
        if (asmVer is not null)
        {
            return asmVer.Revision > 0
                ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}.{asmVer.Revision}"
                : $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
        }

        return "1.0.0";
    }

    public static bool TryParseNormalizedVersion(string? raw, out Version version, out bool isPrerelease)
    {
        version = new Version(0, 0, 0, 0);
        isPrerelease = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            s = s[1..].Trim();
        }

        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            isPrerelease = dashIdx + 1 < s.Length;
            s = s[..dashIdx];
        }

        if (!Version.TryParse(s, out Version? parsed))
        {
            return false;
        }

        version = new Version(
            parsed.Major,
            parsed.Minor,
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }

    public static bool IsNewerVersion(string currentVersion, string candidateTagOrVersion)
    {
        if (!TryParseNormalizedVersion(currentVersion, out Version curVer, out bool curPre) ||
            !TryParseNormalizedVersion(candidateTagOrVersion, out Version candVer, out bool candPre))
        {
            return false;
        }

        int cmp = candVer.CompareTo(curVer);
        if (cmp != 0)
        {
            return cmp > 0;
        }

        return curPre && !candPre;
    }

    public static async Task<AppReleaseInfo?> FetchLatestReleaseAsync(
        HttpClient? httpClient = null,
        string? apiUrl = null,
        CancellationToken cancellationToken = default)
    {
        HttpClient client = httpClient ?? SharedHttpClient;
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl ?? LatestReleaseApiUrl);
        request.Headers.UserAgent.ParseAdd("BG3ModpackTools/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string tagName = GetStringProp(root, "tag_name") ?? "0.0.0";
        string releaseName = GetStringProp(root, "name") ?? tagName;
        string releaseNotes = GetStringProp(root, "body") ?? string.Empty;
        string htmlUrl = GetStringProp(root, "html_url") ?? ReleasesPageUrl;

        string? bestAssetName = null;
        string? bestDownloadUrl = null;
        long bestSizeBytes = 0;
        int bestPriority = int.MaxValue;

        if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsEl.EnumerateArray())
            {
                string? name = GetStringProp(asset, "name");
                string? url = GetStringProp(asset, "browser_download_url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                bool isZip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                bool isExe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                if (!isZip && !isExe)
                {
                    continue;
                }

                bool matchesAppName = name.Contains("BG3ModpackTools", StringComparison.OrdinalIgnoreCase);
                int priority = (matchesAppName, isZip, isExe) switch
                {
                    (true, true, _) => 0,
                    (true, _, true) => 1,
                    (false, true, _) => 2,
                    _ => 3
                };

                if (priority < bestPriority)
                {
                    bestPriority = priority;
                    bestAssetName = name;
                    bestDownloadUrl = url;
                    bestSizeBytes = asset.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s)
                        ? s
                        : 0;
                }
            }
        }

        return new AppReleaseInfo(
            TagName: tagName,
            ReleaseName: releaseName,
            ReleaseNotes: releaseNotes,
            AssetName: bestAssetName,
            DownloadUrl: bestDownloadUrl,
            AssetSizeBytes: bestSizeBytes,
            HtmlUrl: htmlUrl);
    }

    public static async Task<AppUpdateCheckResult> CheckForUpdateAsync(
        string? currentVersionOverride = null,
        HttpClient? httpClient = null,
        string? apiUrl = null,
        CancellationToken cancellationToken = default)
    {
        string current = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? GetCurrentAppVersion()
            : currentVersionOverride.Trim();

        AppReleaseInfo? latest = await FetchLatestReleaseAsync(httpClient, apiUrl, cancellationToken).ConfigureAwait(false);
        bool available = latest is not null && IsNewerVersion(current, latest.TagName);
        return new AppUpdateCheckResult(current, latest, available);
    }

    public static void ValidateSelfUpdateTarget(string? targetExePath)
    {
        if (string.IsNullOrWhiteSpace(targetExePath))
        {
            throw new InvalidOperationException("Cannot resolve the target executable path for self-updating.");
        }

        string trimmed = targetExePath.Trim();
        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Self-update target must be a .exe file: '{trimmed}'.");
        }

        if (string.Equals(Path.GetFileName(trimmed), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Self-update cannot overwrite dotnet.exe when running via 'dotnet run'. Download the release from GitHub instead.");
        }
    }

    public static async Task<StagedAppUpdate> DownloadAndStageUpdateAsync(
        AppReleaseInfo release,
        string? targetExePathOverride = null,
        IProgress<string>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        string? rawTarget = targetExePathOverride ?? Environment.ProcessPath;
        ValidateSelfUpdateTarget(rawTarget);
        string targetExe = Path.GetFullPath(rawTarget!.Trim());

        string targetDir = Path.GetDirectoryName(targetExe)
            ?? throw new InvalidOperationException($"Cannot resolve application directory for '{targetExe}'.");

        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            throw new InvalidOperationException($"Release '{release.TagName}' does not have a downloadable .zip or .exe asset.");
        }

        string stagingDir = Path.Combine(Path.GetTempPath(), $"BG3ModpackTools_Update_{Guid.NewGuid():N}");
        string payloadDir = Path.Combine(stagingDir, "payload");
        Directory.CreateDirectory(payloadDir);

        try
        {
            string downloadName = string.IsNullOrWhiteSpace(release.AssetName)
                ? "BG3ModpackTools_update.bin"
                : Path.GetFileName(release.AssetName);
            string downloadedFile = Path.Combine(stagingDir, downloadName);

            progress?.Report($"Downloading {downloadName} ({release.TagName})...");
            HttpClient client = httpClient ?? SharedHttpClient;
            using (var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl))
            {
                request.Headers.UserAgent.ParseAdd("BG3ModpackTools/1.0");
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using Stream netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using FileStream outStream = new(downloadedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await netStream.CopyToAsync(outStream, cancellationToken).ConfigureAwait(false);
            }

            var stagedFiles = new List<StagedAppUpdateFile>();
            bool isZip = downloadName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                         release.DownloadUrl.Split('?', '#')[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

            if (isZip)
            {
                progress?.Report($"Extracting {ExecutableFileName}...");
                await using FileStream zipFs = new(downloadedFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                using var archive = new ZipArchive(zipFs, ZipArchiveMode.Read);

                List<(ZipArchiveEntry Entry, string CleanPath)> fileEntries = CollectValidatedArchiveEntries(archive);
                string? wrapperPrefix = DetectSharedWrapperFolder(fileEntries.Select(x => x.CleanPath).ToList());

                foreach ((ZipArchiveEntry entry, string cleanPath) in fileEntries)
                {
                    string relPath = wrapperPrefix is not null && cleanPath.StartsWith(wrapperPrefix, StringComparison.OrdinalIgnoreCase)
                        ? cleanPath[wrapperPrefix.Length..]
                        : cleanPath;

                    if (string.IsNullOrWhiteSpace(relPath) ||
                        relPath.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
                        relPath.StartsWith("Vault/", StringComparison.OrdinalIgnoreCase) ||
                        !IsAllowedRuntimePayloadFileName(Path.GetFileName(relPath)))
                    {
                        continue;
                    }

                    string relOsPath = relPath.Replace('/', Path.DirectorySeparatorChar);
                    string extractedPath = Path.Combine(payloadDir, relOsPath);
                    string? extractedDir = Path.GetDirectoryName(extractedPath);
                    if (!string.IsNullOrEmpty(extractedDir))
                    {
                        Directory.CreateDirectory(extractedDir);
                    }

                    await using Stream entryStream = entry.Open();
                    await using FileStream extractedFs = new(extractedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await entryStream.CopyToAsync(extractedFs, cancellationToken).ConfigureAwait(false);
                    extractedFs.Close();

                    if (relPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        relPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        VerifyWindowsPeHeader(extractedPath);
                    }

                    bool isPrimaryExe = string.Equals(relPath, ExecutableFileName, StringComparison.OrdinalIgnoreCase);
                    stagedFiles.Add(new StagedAppUpdateFile(
                        RelativePath: relPath,
                        StagedSourcePath: extractedPath,
                        TargetPath: isPrimaryExe ? targetExe : Path.Combine(targetDir, relOsPath)));
                }

                if (!stagedFiles.Any(f => f.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException($"Update archive '{downloadName}' did not contain an executable.");
                }

                // If the archive used a differently named .exe, still map the first .exe to targetExe.
                if (!stagedFiles.Any(f => string.Equals(f.RelativePath, ExecutableFileName, StringComparison.OrdinalIgnoreCase)))
                {
                    int exeIdx = stagedFiles.FindIndex(f => f.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    stagedFiles[exeIdx] = stagedFiles[exeIdx] with { TargetPath = targetExe };
                }

                // Multi-file completeness check: if any managed/native companion file was included,
                // ensure both the main app assembly (<exeStem>.dll) and a .runtimeconfig.json exist.
                bool hasCompanionFiles = stagedFiles.Any(f =>
                    f.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    f.RelativePath.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase));
                if (hasCompanionFiles)
                {
                    StagedAppUpdateFile primaryExe = stagedFiles.First(f => string.Equals(f.TargetPath, targetExe, StringComparison.OrdinalIgnoreCase));
                    string expectedAppDll = Path.GetFileNameWithoutExtension(primaryExe.RelativePath) + ".dll";
                    bool hasMainAppDll = stagedFiles.Any(f =>
                        string.Equals(Path.GetFileName(f.RelativePath), expectedAppDll, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(f.RelativePath), "BG3ModpackTools.dll", StringComparison.OrdinalIgnoreCase));
                    bool hasRuntimeConfig = stagedFiles.Any(f =>
                        f.RelativePath.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase));

                    if (!hasMainAppDll || !hasRuntimeConfig)
                    {
                        throw new InvalidDataException(
                            $"Update archive '{downloadName}' is incomplete for a multi-file deployment (missing {expectedAppDll} or .runtimeconfig.json).");
                    }
                }
            }
            else
            {
                VerifyWindowsPeHeader(downloadedFile);
                string stagedExePath = Path.Combine(payloadDir, Path.GetFileName(targetExe));
                File.Copy(downloadedFile, stagedExePath, overwrite: true);
                stagedFiles.Add(new StagedAppUpdateFile(
                    RelativePath: Path.GetFileName(targetExe),
                    StagedSourcePath: stagedExePath,
                    TargetPath: targetExe));
            }

            return new StagedAppUpdate(targetDir, targetExe, stagedFiles, stagingDir, release.TagName);
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    /// <summary>
    /// Atomically swaps staged runtime files into <paramref name="staged"/>'s target directory
    /// in-process (renaming currently running binaries to <c>.old</c> on NTFS) and launches the updated app.
    /// </summary>
    public static void ApplyStagedUpdateAndRelaunch(StagedAppUpdate staged, bool relaunch = true)
    {
        if (staged.Files.Count == 0)
        {
            throw new InvalidOperationException("No update files were staged.");
        }

        foreach (StagedAppUpdateFile file in staged.Files)
        {
            if (!File.Exists(file.StagedSourcePath))
            {
                throw new FileNotFoundException($"Staged update file is missing: '{file.StagedSourcePath}'.", file.StagedSourcePath);
            }
        }

        Directory.CreateDirectory(staged.TargetDirectory);

        var swapped = new List<(string TargetPath, string? BackupPath)>();
        try
        {
            foreach (StagedAppUpdateFile file in staged.Files)
            {
                string? targetParent = Path.GetDirectoryName(file.TargetPath);
                if (!string.IsNullOrEmpty(targetParent))
                {
                    Directory.CreateDirectory(targetParent);
                }

                string? backupPath = null;
                if (File.Exists(file.TargetPath))
                {
                    string candidateBackup = file.TargetPath + ".old";
                    TryDeleteFile(candidateBackup);
                    if (File.Exists(candidateBackup))
                    {
                        candidateBackup = file.TargetPath + $".old.{Guid.NewGuid():N}";
                    }

                    backupPath = candidateBackup;
                    File.Move(file.TargetPath, backupPath, overwrite: true);
                }

                File.Copy(file.StagedSourcePath, file.TargetPath, overwrite: true);
                swapped.Add((file.TargetPath, backupPath));
            }
        }
        catch
        {
            for (int i = swapped.Count - 1; i >= 0; i--)
            {
                (string targetPath, string? backupPath) = swapped[i];
                TryDeleteFile(targetPath);
                if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    try
                    {
                        File.Move(backupPath, targetPath, overwrite: true);
                    }
                    catch
                    {
                    }
                }
            }

            throw;
        }

        TryDeleteDirectory(staged.StagingDirectory);

        if (relaunch)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = staged.TargetExePath,
                WorkingDirectory = staged.TargetDirectory,
                UseShellExecute = true
            });
        }
    }

    public static void CleanupStaleUpdateArtifacts(string? targetExePathOverride = null)
    {
        try
        {
            string? targetExe = targetExePathOverride ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(targetExe))
            {
                return;
            }

            string fullTarget = Path.GetFullPath(targetExe.Trim());
            TryDeleteFile(fullTarget + ".old");
            TryDeleteFile(fullTarget + ".new");

            string? targetDir = Path.GetDirectoryName(fullTarget);
            if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
            {
                foreach (string pattern in new[]
                         {
                             "*.exe.old*",
                             "*.dll.old*",
                             "*.json.old*",
                             "*.exe.new",
                             "*.dll.new",
                             "*.json.new"
                         })
                {
                    foreach (string staleFile in Directory.EnumerateFiles(targetDir, pattern, SearchOption.TopDirectoryOnly))
                    {
                        TryDeleteFile(staleFile);
                    }
                }
            }
        }
        catch
        {
            // Never allow startup cleanup to interfere with normal launch.
        }
    }

    private static List<(ZipArchiveEntry Entry, string CleanPath)> CollectValidatedArchiveEntries(ZipArchive archive)
    {
        var entries = new List<(ZipArchiveEntry, string)>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            string normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.StartsWith("../", StringComparison.Ordinal) ||
                normalized.Contains("/../", StringComparison.Ordinal) ||
                normalized.Contains(':', StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Update archive contains unsafe entry path '{entry.FullName}'.");
            }

            entries.Add((entry, normalized));
        }

        return entries;
    }

    private static string? DetectSharedWrapperFolder(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return null;
        }

        int slashIdx = paths[0].IndexOf('/');
        if (slashIdx <= 0)
        {
            return null;
        }

        string candidatePrefix = paths[0][..(slashIdx + 1)];
        return paths.All(p => p.StartsWith(candidatePrefix, StringComparison.OrdinalIgnoreCase))
            ? candidatePrefix
            : null;
    }

    private static bool IsAllowedRuntimePayloadFileName(string fileName)
    {
        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
    }

    private static void VerifyWindowsPeHeader(string exePath)
    {
        Span<byte> header = stackalloc byte[2];
        using FileStream fs = File.OpenRead(exePath);
        int read = fs.Read(header);
        if (read < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
        {
            throw new InvalidDataException($"Downloaded file '{Path.GetFileName(exePath)}' is not a valid Windows executable.");
        }
    }

    private static string? GetStringProp(JsonElement element, string propName)
    {
        return element.TryGetProperty(propName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
