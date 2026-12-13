using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Shared SHA-256 incremental (delta) modpack synchronization engine used across
/// LocalFolder (Google Drive Desktop / OneDrive / SMB), direct Google Drive API, and LAN P2P.
/// </summary>
public static class ModpackSyncService
{
    public const string ManifestFileName = "sync_manifest.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Builds a deterministic content-addressed sync manifest and source file map from a local profile.
    /// </summary>
    public static async Task<(ModpackSyncManifest Manifest, Dictionary<string, string> LocalFileMap, byte[] OrderJsonBytes, List<string> Warnings)> BuildLocalManifestAsync(
        ModProfile profile,
        ProfileSyncConfig config,
        AppSettings settings,
        LibraryDatabase db,
        PakMetadataCache cache,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var modById = db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var localFileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenSyncPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDataRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenGameRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(config.SyncPackId))
        {
            config.SyncPackId = Guid.NewGuid().ToString("D");
        }

        string safeName = ProfileExportService.SanitizeFileName(profile.Name);
        string orderFileName = $"{safeName}.json";

        var manifest = new ModpackSyncManifest
        {
            SchemaVersion = ModpackSyncManifest.CurrentSchemaVersion,
            SyncPackId = config.SyncPackId,
            ProfileName = profile.Name,
            Revision = config.LastSyncedRevision,
            PublishedAtUtc = DateTime.UtcNow,
            HostMachineName = Environment.MachineName,
            OrderJsonFileName = orderFileName
        };

        List<string> distinctModIds = profile.ModIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderEntries = new List<Bg3OrderEntry>();
        var seenUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < distinctModIds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string modId = distinctModIds[i];
            if (!modById.TryGetValue(modId, out ModEntry? mod))
            {
                warnings.Add($"Missing library mod record: {modId}");
                continue;
            }

            progress?.Report($"Indexing {i + 1}/{distinctModIds.Count}: {mod.DisplayName}...");

            var descriptor = new SyncedModDescriptor
            {
                ModId = mod.Id,
                DisplayName = mod.DisplayName,
                Kind = mod.Kind,
                OverrideKind = mod.EffectiveOverrideKind,
                Uuid = mod.Uuid,
                FolderName = mod.FolderName,
                Author = mod.Author,
                Version64 = mod.Version64,
                VersionString = mod.VersionString,
                Md5 = mod.Md5,
                PublishHandle = mod.PublishHandle,
                HasMetaLsx = mod.HasMetaLsx,
                PakFileName = mod.PakFileName,
                PakSha256 = mod.EffectivePakSha256,
                ContentHash = mod.ContentHash,
                TotalSizeBytes = mod.TotalSizeBytes
            };

            if (!ModLibraryService.IsJsonCompanionMod(mod) &&
                !string.IsNullOrWhiteSpace(mod.Uuid) &&
                seenUuids.Add(mod.Uuid.Trim()))
            {
                manifest.OrderedModUuids.Add(mod.Uuid.Trim());
                orderEntries.Add(new Bg3OrderEntry { Uuid = mod.Uuid.Trim(), Name = mod.DisplayName });
            }

            if (!string.IsNullOrWhiteSpace(mod.PakFileName))
            {
                if (ProfileExportService.TryResolvePakSourcePath(mod, settings, out string? pakPath) &&
                    !string.IsNullOrWhiteSpace(pakPath))
                {
                    string syncRel = SyncPathGuard.NormalizeRelativeSyncPath($"Mods/{Path.GetFileName(mod.PakFileName)}");
                    if (seenSyncPaths.Add(syncRel))
                    {
                        (_, string pakSha, _) = await HashService.InspectPakCachedAsync(
                            pakPath,
                            cache,
                            computeHash: true,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        long pakLen = new FileInfo(pakPath).Length;
                        descriptor.PakSha256 = pakSha;
                        if (mod.Kind == ModKind.Pak && string.IsNullOrWhiteSpace(descriptor.ContentHash))
                        {
                            descriptor.ContentHash = pakSha;
                        }

                        descriptor.RelativeFilePaths.Add(syncRel);
                        localFileMap[syncRel] = pakPath;
                        manifest.Files.Add(new SyncedFileEntry
                        {
                            RelativeSyncPath = syncRel,
                            Category = SyncFileCategory.ModPak,
                            ModId = mod.Id,
                            ModDisplayName = mod.DisplayName,
                            TargetRelativePath = Path.GetFileName(mod.PakFileName),
                            FileSizeBytes = pakLen,
                            Sha256 = pakSha
                        });
                    }
                    else
                    {
                        warnings.Add($"Duplicate PAK filename '{mod.PakFileName}' in profile; skipping duplicate sync entry.");
                    }
                }
                else
                {
                    warnings.Add($"Missing PAK on disk: {mod.PakFileName} ({mod.DisplayName})");
                }
            }

            if (config.IncludeTrackedLooseMods && mod.TrackedFiles.Count > 0)
            {
                foreach (TrackedFileRecord tf in mod.TrackedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string normTarget = SyncPathGuard.NormalizeRelativeSyncPath(tf.RelativePath);
                    string bucketPrefix = tf.Target == TrackedFileTarget.DataFolder ? "Data" : "Game";
                    string syncRel = SyncPathGuard.NormalizeRelativeSyncPath($"{bucketPrefix}/{normTarget}");

                    if (tf.Target == TrackedFileTarget.DataFolder)
                    {
                        seenDataRelPaths.Add(normTarget);
                    }
                    else
                    {
                        seenGameRelPaths.Add(normTarget);
                    }

                    if (!ProfileExportService.TryResolveTrackedSourcePath(mod, tf, settings, out string? srcFile) ||
                        string.IsNullOrWhiteSpace(srcFile))
                    {
                        warnings.Add($"Missing loose tracked file: {tf.RelativePath} ({mod.DisplayName})");
                        continue;
                    }

                    if (!seenSyncPaths.Add(syncRel))
                    {
                        continue;
                    }

                    string sha = await HashService.ComputeFileSha256Async(srcFile, cancellationToken).ConfigureAwait(false);
                    long len = new FileInfo(srcFile).Length;

                    descriptor.RelativeFilePaths.Add(syncRel);
                    localFileMap[syncRel] = srcFile;
                    manifest.Files.Add(new SyncedFileEntry
                    {
                        RelativeSyncPath = syncRel,
                        Category = tf.Target == TrackedFileTarget.DataFolder ? SyncFileCategory.TrackedData : SyncFileCategory.TrackedGame,
                        ModId = mod.Id,
                        ModDisplayName = mod.DisplayName,
                        TargetRelativePath = normTarget,
                        FileSizeBytes = len,
                        Sha256 = sha
                    });
                }
            }

            manifest.Mods.Add(descriptor);
        }

        // Optional untracked Data/Generated groups
        if (config.IncludeGeneratedFolder)
        {
            List<GeneratedExportFolderGroup> genGroups = ProfileExportService.DiscoverUntrackedGeneratedGroups(
                settings,
                db,
                seenDataRelPaths);

            HashSet<string>? selected = config.SelectedGeneratedGroupKeys is { Count: > 0 }
                ? config.SelectedGeneratedGroupKeys
                : null;

            foreach (GeneratedExportFolderGroup grp in genGroups)
            {
                if (selected is not null && !selected.Contains(grp.GroupKey))
                {
                    continue;
                }

                if (selected is null && !grp.IsSelectedByDefault)
                {
                    continue;
                }

                foreach ((string fullPath, string relPath, long _) in grp.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string normTarget = SyncPathGuard.NormalizeRelativeSyncPath(relPath);
                    string syncRel = SyncPathGuard.NormalizeRelativeSyncPath($"Data/{normTarget}");
                    if (!seenSyncPaths.Add(syncRel))
                    {
                        continue;
                    }

                    string sha = await HashService.ComputeFileSha256Async(fullPath, cancellationToken).ConfigureAwait(false);
                    long len = new FileInfo(fullPath).Length;
                    localFileMap[syncRel] = fullPath;
                    manifest.Files.Add(new SyncedFileEntry
                    {
                        RelativeSyncPath = syncRel,
                        Category = SyncFileCategory.GeneratedData,
                        ModDisplayName = grp.FolderName,
                        TargetRelativePath = normTarget,
                        FileSizeBytes = len,
                        Sha256 = sha
                    });
                }
            }
        }

        // Optional untracked bin/NativeMods plugins
        if (config.IncludeBinMods)
        {
            var binGroups = ProfileExportService.DiscoverUntrackedBinModGroups(settings, seenGameRelPaths);
            foreach ((string displayName, var files) in binGroups)
            {
                foreach ((string fullPath, string relPath, long _) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string normTarget = SyncPathGuard.NormalizeRelativeSyncPath(relPath);
                    string syncRel = SyncPathGuard.NormalizeRelativeSyncPath($"Game/{normTarget}");
                    if (!seenSyncPaths.Add(syncRel))
                    {
                        continue;
                    }

                    string sha = await HashService.ComputeFileSha256Async(fullPath, cancellationToken).ConfigureAwait(false);
                    long len = new FileInfo(fullPath).Length;
                    localFileMap[syncRel] = fullPath;
                    manifest.Files.Add(new SyncedFileEntry
                    {
                        RelativeSyncPath = syncRel,
                        Category = SyncFileCategory.BinNativeMod,
                        ModDisplayName = displayName,
                        TargetRelativePath = normTarget,
                        FileSizeBytes = len,
                        Sha256 = sha
                    });
                }
            }
        }

        // Optional mod config files (Script Extender JSONs, BG3MCM profiles/settings, NativeMods configs)
        if (config.IncludeModConfigs)
        {
            List<DiscoveredModConfigFile> discoveredConfigs = ModConfigService.DiscoverModConfigFiles(settings, seenGameRelPaths);
            HashSet<string>? selectedConfigKeys = config.SelectedModConfigKeys is { Count: > 0 }
                ? config.SelectedModConfigKeys
                : null;

            foreach (DiscoveredModConfigFile cfgFile in discoveredConfigs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selectedConfigKeys is not null && !selectedConfigKeys.Contains(cfgFile.ConfigKey))
                {
                    continue;
                }

                if (selectedConfigKeys is null && !cfgFile.IsSelectedByDefault)
                {
                    continue;
                }

                string normTarget = SyncPathGuard.NormalizeRelativeSyncPath(cfgFile.ConfigKey);
                string syncRel = SyncPathGuard.NormalizeRelativeSyncPath($"Configs/{normTarget}");
                if (!seenSyncPaths.Add(syncRel))
                {
                    continue;
                }

                string sha = await HashService.ComputeFileSha256Async(cfgFile.FullPath, cancellationToken).ConfigureAwait(false);
                long len = new FileInfo(cfgFile.FullPath).Length;
                localFileMap[syncRel] = cfgFile.FullPath;
                manifest.Files.Add(new SyncedFileEntry
                {
                    RelativeSyncPath = syncRel,
                    Category = SyncFileCategory.ModConfig,
                    ModDisplayName = cfgFile.DisplayName,
                    TargetRelativePath = normTarget,
                    FileSizeBytes = len,
                    Sha256 = sha
                });
            }
        }

        // Canonical BG3MM order JSON
        byte[] orderBytes = SerializeOrderJsonBytes(orderEntries);
        string orderSha = ComputeBytesSha256(orderBytes);
        manifest.Files.Add(new SyncedFileEntry
        {
            RelativeSyncPath = orderFileName,
            Category = SyncFileCategory.OrderJson,
            ModDisplayName = profile.Name,
            TargetRelativePath = orderFileName,
            FileSizeBytes = orderBytes.Length,
            Sha256 = orderSha
        });

        return (manifest, localFileMap, orderBytes, warnings);
    }

    public static string ComputeManifestFingerprint(ModpackSyncManifest manifest)
    {
        var items = new List<(string Key, string Sha256)>
        {
            ("profile_name", manifest.ProfileName),
            ("sync_pack_id", manifest.SyncPackId),
            ("order_uuids", string.Join(",", manifest.OrderedModUuids.Select(u => u.ToLowerInvariant())))
        };

        foreach (SyncedFileEntry f in manifest.Files.OrderBy(x => x.RelativeSyncPath, StringComparer.OrdinalIgnoreCase))
        {
            items.Add((f.RelativeSyncPath.ToLowerInvariant(), f.Sha256.ToLowerInvariant()));
        }

        return HashService.ComputeCompositeHash(items);
    }

    public static async Task<SyncPublishPlan> BuildPublishPlanAsync(
        ModpackSyncManifest localManifest,
        Dictionary<string, string> localFileMap,
        byte[] orderJsonBytes,
        List<string> warnings,
        IModpackSyncTransport transport,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!transport.SupportsPublish)
        {
            throw new InvalidOperationException($"Transport '{transport.DisplayName}' is read-only and cannot publish.");
        }

        progress?.Report("Reading remote sync manifest...");
        ModpackSyncManifest? remoteManifest = await transport.ReadManifestAsync(cancellationToken).ConfigureAwait(false);

        progress?.Report("Listing remote files...");
        IReadOnlyDictionary<string, RemoteSyncFileMeta> remoteFiles =
            await transport.ListRemoteFilesAsync(cancellationToken).ConfigureAwait(false);

        var remoteManifestFiles = new Dictionary<string, SyncedFileEntry>(StringComparer.OrdinalIgnoreCase);
        if (remoteManifest is not null)
        {
            foreach (SyncedFileEntry rf in remoteManifest.Files)
            {
                remoteManifestFiles[SyncPathGuard.NormalizeRelativeSyncPath(rf.RelativeSyncPath)] = rf;
            }
        }

        var actions = new List<SyncPublishAction>();
        var localPathsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SyncedFileEntry localEntry in localManifest.Files)
        {
            string rel = SyncPathGuard.NormalizeRelativeSyncPath(localEntry.RelativeSyncPath);
            localPathsSet.Add(rel);

            if (!remoteFiles.TryGetValue(rel, out RemoteSyncFileMeta? remoteDisk))
            {
                actions.Add(new SyncPublishAction
                {
                    Kind = SyncPublishActionKind.UploadNew,
                    RelativeSyncPath = rel,
                    Category = localEntry.Category,
                    DisplayName = localEntry.ModDisplayName ?? Path.GetFileName(rel),
                    FileSizeBytes = localEntry.FileSizeBytes,
                    Sha256 = localEntry.Sha256,
                    Notes = "Not present on remote"
                });
                continue;
            }

            bool shaMatches = false;
            if (!string.IsNullOrWhiteSpace(remoteDisk.Sha256))
            {
                shaMatches = string.Equals(remoteDisk.Sha256, localEntry.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            else if (remoteManifestFiles.TryGetValue(rel, out SyncedFileEntry? prevEntry))
            {
                shaMatches = prevEntry.FileSizeBytes == localEntry.FileSizeBytes &&
                             remoteDisk.FileSizeBytes == localEntry.FileSizeBytes &&
                             string.Equals(prevEntry.Sha256, localEntry.Sha256, StringComparison.OrdinalIgnoreCase);
            }

            actions.Add(new SyncPublishAction
            {
                Kind = shaMatches ? SyncPublishActionKind.Unchanged : SyncPublishActionKind.UploadUpdated,
                RelativeSyncPath = rel,
                Category = localEntry.Category,
                DisplayName = localEntry.ModDisplayName ?? Path.GetFileName(rel),
                FileSizeBytes = localEntry.FileSizeBytes,
                Sha256 = localEntry.Sha256,
                Notes = shaMatches ? "Up to date (same SHA-256)" : "Modified content or size"
            });
        }

        // Only delete files previously tracked by sync_manifest.json that were removed from this pack
        if (remoteManifest is not null)
        {
            foreach (SyncedFileEntry prev in remoteManifest.Files)
            {
                string prevRel = SyncPathGuard.NormalizeRelativeSyncPath(prev.RelativeSyncPath);
                if (!localPathsSet.Contains(prevRel) && remoteFiles.ContainsKey(prevRel))
                {
                    actions.Add(new SyncPublishAction
                    {
                        Kind = SyncPublishActionKind.DeleteRemote,
                        RelativeSyncPath = prevRel,
                        Category = prev.Category,
                        DisplayName = prev.ModDisplayName ?? Path.GetFileName(prevRel),
                        FileSizeBytes = prev.FileSizeBytes,
                        Sha256 = prev.Sha256,
                        Notes = "Removed from profile"
                    });
                }
            }
        }

        return new SyncPublishPlan
        {
            LocalManifest = localManifest,
            RemoteManifest = remoteManifest,
            Actions = actions,
            LocalSourcePaths = localFileMap,
            OrderJsonBytes = orderJsonBytes,
            Warnings = warnings
        };
    }

    public static async Task<SyncPublishResult> ExecutePublishAsync(
        SyncPublishPlan plan,
        IModpackSyncTransport transport,
        IProgress<SyncProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!transport.SupportsPublish)
        {
            throw new InvalidOperationException($"Transport '{transport.DisplayName}' is read-only and cannot publish.");
        }

        var result = new SyncPublishResult
        {
            UnchangedCount = plan.UnchangedCount,
            Warnings = new List<string>(plan.Warnings)
        };

        List<SyncPublishAction> uploads = plan.Actions
            .Where(a => a.Kind is SyncPublishActionKind.UploadNew or SyncPublishActionKind.UploadUpdated)
            .ToList();
        List<SyncPublishAction> deletes = plan.Actions
            .Where(a => a.Kind == SyncPublishActionKind.DeleteRemote)
            .ToList();

        long totalUploadBytes = uploads.Sum(u => u.FileSizeBytes);
        long completedUploadBytes = 0;
        var sw = Stopwatch.StartNew();

        var entryByRel = plan.LocalManifest.Files
            .ToDictionary(f => SyncPathGuard.NormalizeRelativeSyncPath(f.RelativeSyncPath), StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < uploads.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyncPublishAction act = uploads[i];
            string rel = SyncPathGuard.NormalizeRelativeSyncPath(act.RelativeSyncPath);
            entryByRel.TryGetValue(rel, out SyncedFileEntry? entry);

            long baseBytes = completedUploadBytes;
            var fileProgress = new Progress<long>(sent =>
            {
                long totalNow = baseBytes + sent;
                double bps = sw.Elapsed.TotalSeconds > 0.05 ? totalNow / sw.Elapsed.TotalSeconds : 0;
                progress?.Report(new SyncProgressInfo
                {
                    Stage = "Uploading changes",
                    CurrentFile = rel,
                    CompletedFiles = i,
                    TotalFiles = uploads.Count,
                    TransferredBytes = totalNow,
                    TotalBytes = totalUploadBytes,
                    BytesPerSecond = bps
                });
            });

            if (entry?.Category == SyncFileCategory.OrderJson ||
                string.Equals(rel, plan.LocalManifest.OrderJsonFileName, StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = plan.OrderJsonBytes ?? Array.Empty<byte>();
                await transport.UploadBytesAsync(rel, bytes, act.Sha256 ?? string.Empty, fileProgress, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (plan.LocalSourcePaths.TryGetValue(rel, out string? localPath))
            {
                await transport.UploadFileAsync(rel, localPath, act.Sha256 ?? string.Empty, fileProgress, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result.Warnings.Add($"Skipped missing local source for '{rel}'.");
                continue;
            }

            completedUploadBytes += act.FileSizeBytes;
            result.UploadedCount++;
        }

        for (int i = 0; i < deletes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await transport.DeleteRemoteFileAsync(deletes[i].RelativeSyncPath, cancellationToken).ConfigureAwait(false);
            result.DeletedCount++;
        }

        int newRev = Math.Max(plan.LocalManifest.Revision, plan.RemoteManifest?.Revision ?? 0);
        if (plan.RemoteManifest is null ||
            uploads.Count > 0 ||
            deletes.Count > 0 ||
            !string.Equals(
                ComputeManifestFingerprint(plan.LocalManifest),
                ComputeManifestFingerprint(plan.RemoteManifest),
                StringComparison.OrdinalIgnoreCase))
        {
            newRev = (plan.RemoteManifest?.Revision ?? 0) + 1;
        }
        else if (newRev == 0)
        {
            newRev = 1;
        }

        plan.LocalManifest.Revision = newRev;
        plan.LocalManifest.PublishedAtUtc = DateTime.UtcNow;

        // Write sync_manifest.json LAST so clients never observe partial uploads
        progress?.Report(new SyncProgressInfo
        {
            Stage = "Writing sync_manifest.json",
            CurrentFile = ManifestFileName,
            CompletedFiles = uploads.Count,
            TotalFiles = uploads.Count,
            TransferredBytes = totalUploadBytes,
            TotalBytes = totalUploadBytes
        });

        await transport.WriteManifestAsync(plan.LocalManifest, cancellationToken).ConfigureAwait(false);

        result.Success = true;
        result.NewRevision = newRev;
        result.UploadedBytes = completedUploadBytes;
        result.ManifestHash = ComputeManifestFingerprint(plan.LocalManifest);
        return result;
    }

    public static async Task<SyncPullPlan> BuildPullPlanAsync(
        IModpackSyncTransport transport,
        AppSettings settings,
        LibraryDatabase db,
        PakMetadataCache cache,
        ModProfile? preferredTargetProfile = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeModConfigs = true)
    {
        progress?.Report("Reading remote sync manifest...");
        ModpackSyncManifest remote = await transport.ReadManifestAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Remote source does not contain '{ManifestFileName}'. Make sure the host has published the modpack first.");

        return await BuildPullPlanFromManifestAsync(
            remote,
            settings,
            db,
            cache,
            preferredTargetProfile,
            progress,
            cancellationToken,
            includeModConfigs).ConfigureAwait(false);
    }

    public static async Task<SyncPullPlan> BuildPullPlanFromManifestAsync(
        ModpackSyncManifest remote,
        AppSettings settings,
        LibraryDatabase db,
        PakMetadataCache cache,
        ModProfile? preferredTargetProfile = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeModConfigs = true)
    {

        ModLibraryService.ReconcileDiskState(settings, db);

        // Index active Mods/ .pak hashes even for mods not yet imported into library.json
        var activeDiskPaksBySha = new Dictionary<string, (string Path, PakInfo Info)>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.ModsFolder) && Directory.Exists(settings.ModsFolder))
        {
            string[] activePaks = Directory.GetFiles(settings.ModsFolder, "*.pak", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < activePaks.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"Indexing local active PAKs ({i + 1}/{activePaks.Length})...");
                (PakInfo info, string sha, _) = await HashService.InspectPakCachedAsync(
                    activePaks[i],
                    cache,
                    computeHash: true,
                    cancellationToken).ConfigureAwait(false);
                activeDiskPaksBySha.TryAdd(sha, (activePaks[i], info));
            }
        }

        ModProfile? existingProfile = !string.IsNullOrWhiteSpace(remote.SyncPackId)
            ? db.Profiles.FirstOrDefault(p =>
                p.SyncConfig is not null &&
                string.Equals(p.SyncConfig.SyncPackId, remote.SyncPackId, StringComparison.OrdinalIgnoreCase))
            : null;
        existingProfile ??= preferredTargetProfile;

        var fileByRel = remote.Files.ToDictionary(
            f => SyncPathGuard.NormalizeRelativeSyncPath(f.RelativeSyncPath),
            StringComparer.OrdinalIgnoreCase);

        var modByContentHash = db.Mods
            .Where(m => !string.IsNullOrWhiteSpace(m.ContentHash))
            .GroupBy(m => m.ContentHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var modByPakSha = db.Mods
            .Where(m => !string.IsNullOrWhiteSpace(m.EffectivePakSha256))
            .GroupBy(m => m.EffectivePakSha256!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var actions = new List<SyncPullAction>();
        var reusedModIds = new List<string>();
        var downloadEntries = new List<SyncedFileEntry>();
        var requiredModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredPakNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SyncedModDescriptor modDesc in remote.Mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(modDesc.PakFileName))
            {
                requiredPakNames.Add(Path.GetFileName(modDesc.PakFileName));
            }

            List<SyncedFileEntry> modFiles = modDesc.RelativeFilePaths
                .Select(r => fileByRel.TryGetValue(SyncPathGuard.NormalizeRelativeSyncPath(r), out SyncedFileEntry? fe) ? fe : null)
                .Where(fe => fe is not null)
                .Cast<SyncedFileEntry>()
                .ToList();

            ModEntry? localMatch = null;
            if (!string.IsNullOrWhiteSpace(modDesc.ContentHash))
            {
                modByContentHash.TryGetValue(modDesc.ContentHash, out localMatch);
            }

            if (localMatch is null && !string.IsNullOrWhiteSpace(modDesc.PakSha256) && modDesc.Kind == ModKind.Pak)
            {
                modByPakSha.TryGetValue(modDesc.PakSha256, out localMatch);
            }

            bool allFilesAvailableLocally = false;
            bool inVault = false;

            if (localMatch is not null)
            {
                localMatch.Location = ModLibraryService.EvaluateModLocation(settings, localMatch);
                if (localMatch.Location == ModLocation.Active)
                {
                    allFilesAvailableLocally = true;
                }
                else if (localMatch.Location == ModLocation.Vault)
                {
                    allFilesAvailableLocally = true;
                    inVault = true;
                }
            }
            else if (modDesc.Kind == ModKind.Pak &&
                     !string.IsNullOrWhiteSpace(modDesc.PakSha256) &&
                     activeDiskPaksBySha.ContainsKey(modDesc.PakSha256))
            {
                allFilesAvailableLocally = true;
            }

            if (allFilesAvailableLocally)
            {
                if (localMatch is not null)
                {
                    requiredModIds.Add(localMatch.Id);
                    reusedModIds.Add(localMatch.Id);
                }

                long size = modFiles.Sum(f => f.FileSizeBytes);
                actions.Add(new SyncPullAction
                {
                    Kind = inVault ? SyncPullActionKind.ReuseFromVault : SyncPullActionKind.AlreadyActive,
                    DisplayName = modDesc.DisplayName,
                    RelativeSyncPath = modDesc.RelativeFilePaths.FirstOrDefault() ?? modDesc.PakFileName ?? modDesc.DisplayName,
                    Category = SyncFileCategory.ModPak,
                    ModId = localMatch?.Id ?? modDesc.ModId,
                    FileSizeBytes = size,
                    TransferBytes = 0,
                    Notes = inVault ? "Reused from Vault (0 B download)" : "Already active with identical SHA-256 (0 B)"
                });
                continue;
            }

            // Need download
            bool isUpdateOfExisting = existingProfile is not null &&
                db.Mods.Any(m =>
                    existingProfile.ModIds.Contains(m.Id, StringComparer.OrdinalIgnoreCase) &&
                    ((!string.IsNullOrWhiteSpace(modDesc.Uuid) && string.Equals(m.Uuid, modDesc.Uuid, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrWhiteSpace(modDesc.PakFileName) && string.Equals(m.PakFileName, modDesc.PakFileName, StringComparison.OrdinalIgnoreCase))));

            long dlBytes = 0;
            long totalModBytes = 0;
            int reusedFilesInPartialMod = 0;
            foreach (SyncedFileEntry fe in modFiles)
            {
                totalModBytes += fe.FileSizeBytes;
                string? localReuse = await TryFindLocalMatchingFilePathAsync(fe, settings, db, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(localReuse))
                {
                    reusedFilesInPartialMod++;
                }
                else
                {
                    downloadEntries.Add(fe);
                    dlBytes += fe.FileSizeBytes;
                }
            }

            actions.Add(new SyncPullAction
            {
                Kind = isUpdateOfExisting ? SyncPullActionKind.DownloadUpdated : SyncPullActionKind.DownloadNew,
                DisplayName = modDesc.DisplayName,
                RelativeSyncPath = modDesc.RelativeFilePaths.FirstOrDefault() ?? modDesc.PakFileName ?? modDesc.DisplayName,
                Category = SyncFileCategory.ModPak,
                ModId = modDesc.ModId,
                FileSizeBytes = totalModBytes,
                TransferBytes = dlBytes,
                Notes = reusedFilesInPartialMod > 0
                    ? $"Updated version on host ({reusedFilesInPartialMod} unchanged file(s) reused locally)"
                    : (isUpdateOfExisting ? "Updated version on host" : "New mod from host")
            });
        }

        // Extra untracked GeneratedData and BinNativeMod files
        foreach (SyncedFileEntry fe in remote.Files.Where(f => f.Category is SyncFileCategory.GeneratedData or SyncFileCategory.BinNativeMod))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string activeDest = fe.Category == SyncFileCategory.GeneratedData
                ? Path.Combine(settings.DataFolder, fe.TargetRelativePath.Replace('/', Path.DirectorySeparatorChar))
                : Path.Combine(settings.GameFolder, fe.TargetRelativePath.Replace('/', Path.DirectorySeparatorChar));

            bool identical = File.Exists(activeDest) &&
                             string.Equals(
                                 await HashService.ComputeFileSha256Async(activeDest, cancellationToken).ConfigureAwait(false),
                                 fe.Sha256,
                                 StringComparison.OrdinalIgnoreCase);

            if (identical)
            {
                actions.Add(new SyncPullAction
                {
                    Kind = SyncPullActionKind.AlreadyActive,
                    DisplayName = fe.ModDisplayName ?? Path.GetFileName(fe.RelativeSyncPath),
                    RelativeSyncPath = fe.RelativeSyncPath,
                    Category = fe.Category,
                    FileSizeBytes = fe.FileSizeBytes,
                    TransferBytes = 0,
                    Notes = "Already present with matching SHA-256"
                });
            }
            else
            {
                downloadEntries.Add(fe);
                actions.Add(new SyncPullAction
                {
                    Kind = File.Exists(activeDest) ? SyncPullActionKind.DownloadUpdated : SyncPullActionKind.DownloadNew,
                    DisplayName = fe.ModDisplayName ?? Path.GetFileName(fe.RelativeSyncPath),
                    RelativeSyncPath = fe.RelativeSyncPath,
                    Category = fe.Category,
                    FileSizeBytes = fe.FileSizeBytes,
                    TransferBytes = fe.FileSizeBytes,
                    Notes = "Additional loose data/bin mod file"
                });
            }
        }

        // Optional Host Mod Configs (Client can opt in or keep local configs untouched)
        foreach (SyncedFileEntry cfgEntry in remote.Files.Where(f => f.Category == SyncFileCategory.ModConfig))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string activeDest;
            try
            {
                activeDest = ModConfigService.ResolveTargetFullPath(cfgEntry.TargetRelativePath, settings);
            }
            catch (Exception ex)
            {
                actions.Add(new SyncPullAction
                {
                    Kind = SyncPullActionKind.SkipModConfig,
                    DisplayName = cfgEntry.ModDisplayName ?? Path.GetFileName(cfgEntry.RelativeSyncPath),
                    RelativeSyncPath = cfgEntry.RelativeSyncPath,
                    Category = SyncFileCategory.ModConfig,
                    FileSizeBytes = cfgEntry.FileSizeBytes,
                    TransferBytes = 0,
                    Notes = ex.Message
                });
                continue;
            }

            bool identical = File.Exists(activeDest) &&
                             string.Equals(
                                 await HashService.ComputeFileSha256Async(activeDest, cancellationToken).ConfigureAwait(false),
                                 cfgEntry.Sha256,
                                 StringComparison.OrdinalIgnoreCase);

            if (identical)
            {
                actions.Add(new SyncPullAction
                {
                    Kind = SyncPullActionKind.AlreadyActive,
                    DisplayName = cfgEntry.ModDisplayName ?? Path.GetFileName(cfgEntry.RelativeSyncPath),
                    RelativeSyncPath = cfgEntry.RelativeSyncPath,
                    Category = SyncFileCategory.ModConfig,
                    FileSizeBytes = cfgEntry.FileSizeBytes,
                    TransferBytes = 0,
                    Notes = "Config already matches host (0 B)"
                });
            }
            else if (!includeModConfigs)
            {
                actions.Add(new SyncPullAction
                {
                    Kind = SyncPullActionKind.SkipModConfig,
                    DisplayName = cfgEntry.ModDisplayName ?? Path.GetFileName(cfgEntry.RelativeSyncPath),
                    RelativeSyncPath = cfgEntry.RelativeSyncPath,
                    Category = SyncFileCategory.ModConfig,
                    FileSizeBytes = cfgEntry.FileSizeBytes,
                    TransferBytes = 0,
                    Notes = "Skipped — keeping local config"
                });
            }
            else
            {
                downloadEntries.Add(cfgEntry);
                actions.Add(new SyncPullAction
                {
                    Kind = File.Exists(activeDest) ? SyncPullActionKind.DownloadUpdated : SyncPullActionKind.DownloadNew,
                    DisplayName = cfgEntry.ModDisplayName ?? Path.GetFileName(cfgEntry.RelativeSyncPath),
                    RelativeSyncPath = cfgEntry.RelativeSyncPath,
                    Category = SyncFileCategory.ModConfig,
                    FileSizeBytes = cfgEntry.FileSizeBytes,
                    TransferBytes = cfgEntry.FileSizeBytes,
                    Notes = File.Exists(activeDest)
                        ? "Replaces local config (previous file backed up)"
                        : "New mod config from host"
                });
            }
        }

        // Mods currently active on disk that are not part of the target manifest -> Park into Vault safely
        var modsToPark = new List<ModEntry>();
        foreach (ModEntry m in db.Mods)
        {
            if (m.Location is not (ModLocation.Active or ModLocation.Partial))
            {
                continue;
            }

            if (requiredModIds.Contains(m.Id))
            {
                continue;
            }

            // If this mod shares a PAK filename with a remote updated mod, the swap handler handles its old PAK safely
            bool samePakUpdated = !string.IsNullOrWhiteSpace(m.PakFileName) &&
                                  requiredPakNames.Contains(Path.GetFileName(m.PakFileName));
            if (samePakUpdated)
            {
                modsToPark.Add(m);
                actions.Add(new SyncPullAction
                {
                    Kind = SyncPullActionKind.ParkRemovedToVault,
                    DisplayName = m.DisplayName,
                    RelativeSyncPath = m.PakFileName ?? m.DisplayName,
                    Category = SyncFileCategory.ModPak,
                    ModId = m.Id,
                    FileSizeBytes = m.TotalSizeBytes,
                    TransferBytes = 0,
                    Notes = "Replaced version moved safely to Vault"
                });
                continue;
            }

            if (settings.SwitchMode == SwitchMode.OverridesAndDataOnly &&
                m.Kind == ModKind.Pak &&
                !m.EffectiveIsOverride)
            {
                continue;
            }

            modsToPark.Add(m);
            actions.Add(new SyncPullAction
            {
                Kind = SyncPullActionKind.ParkRemovedToVault,
                DisplayName = m.DisplayName,
                RelativeSyncPath = m.PakFileName ?? m.DisplayName,
                Category = SyncFileCategory.ModPak,
                ModId = m.Id,
                FileSizeBytes = m.TotalSizeBytes,
                TransferBytes = 0,
                Notes = "Not in host modpack — parked in Vault (recoverable)"
            });
        }

        actions.Add(new SyncPullAction
        {
            Kind = SyncPullActionKind.UpdateLoadOrder,
            DisplayName = remote.OrderJsonFileName,
            RelativeSyncPath = remote.OrderJsonFileName,
            Category = SyncFileCategory.OrderJson,
            Notes = $"Sync load order ({remote.OrderedModUuids.Count} ordered mods) & modsettings.lsx"
        });

        return new SyncPullPlan
        {
            RemoteManifest = remote,
            TargetLocalProfileId = existingProfile?.Id,
            TargetProfileName = existingProfile?.Name ?? remote.ProfileName,
            IncludeModConfigs = includeModConfigs,
            Actions = actions,
            ReusedModIds = reusedModIds,
            ModsToParkToVault = modsToPark,
            DownloadFileEntries = downloadEntries
        };
    }

    public static async Task<SyncPullResult> ExecutePullAsync(
        SyncPullPlan plan,
        IModpackSyncTransport transport,
        AppSettings settings,
        LibraryDatabase db,
        PakMetadataCache cache,
        ProfileSyncConfig? clientSyncConfig = null,
        IProgress<SyncProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        GameProcessGuard.EnsureGameNotRunning($"syncing modpack '{plan.TargetProfileName}'");

        var result = new SyncPullResult
        {
            ProfileName = plan.TargetProfileName,
            Revision = plan.RemoteManifest.Revision
        };

        string stagingDir = Path.Combine(Path.GetTempPath(), "BG3MPM_SyncPull_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(stagingDir);

        try
        {
            long totalDlBytes = plan.BytesToDownload;
            long completedDlBytes = 0;
            var sw = Stopwatch.StartNew();
            var stagedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. Download all required files to staging & verify SHA-256 BEFORE modifying live BG3 folders
            for (int i = 0; i < plan.DownloadFileEntries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyncedFileEntry entry = plan.DownloadFileEntries[i];
                string normRel = SyncPathGuard.NormalizeRelativeSyncPath(entry.RelativeSyncPath);
                string stagedFile = SyncPathGuard.ResolveContainedFullPath(stagingDir, normRel);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);

                long baseBytes = completedDlBytes;
                var fileProgress = new Progress<long>(received =>
                {
                    long totalNow = baseBytes + received;
                    double bps = sw.Elapsed.TotalSeconds > 0.05 ? totalNow / sw.Elapsed.TotalSeconds : 0;
                    progress?.Report(new SyncProgressInfo
                    {
                        Stage = "Downloading modpack files",
                        CurrentFile = normRel,
                        CompletedFiles = i,
                        TotalFiles = plan.DownloadFileEntries.Count,
                        TransferredBytes = totalNow,
                        TotalBytes = totalDlBytes,
                        BytesPerSecond = bps
                    });
                });

                await transport.DownloadFileAsync(normRel, stagedFile, fileProgress, cancellationToken).ConfigureAwait(false);

                string actualSha = await HashService.ComputeFileSha256Async(stagedFile, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(entry.Sha256) &&
                    !string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"SHA-256 verification failed for downloaded file '{normRel}' (expected {entry.Sha256[..12]}..., got {actualSha[..12]}...). No live game files were modified.");
                }

                stagedPaths[normRel] = stagedFile;
                completedDlBytes += entry.FileSizeBytes;
                result.DownloadedFileCount++;
            }

            result.DownloadedBytes = completedDlBytes;

            // Re-check game isn't launched during large download
            GameProcessGuard.EnsureGameNotRunning($"applying synced modpack '{plan.TargetProfileName}'");

            progress?.Report(new SyncProgressInfo
            {
                Stage = "Applying modpack & updating Vault",
                CurrentFile = plan.TargetProfileName,
                CompletedFiles = plan.DownloadFileEntries.Count,
                TotalFiles = plan.DownloadFileEntries.Count,
                TransferredBytes = completedDlBytes,
                TotalBytes = totalDlBytes
            });

            // 2. Safely park mods removed or replaced into Vault
            foreach (ModEntry toPark in plan.ModsToParkToVault)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ModLibraryService.MoveModToVault(toPark, settings, db);
                result.ParkedToVaultCount++;
            }

            // Index active Mods/ by SHA-256 so any unadopted active .pak can be cleanly adopted
            var activeDiskPaksBySha = new Dictionary<string, (string Path, PakInfo Info)>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(settings.ModsFolder) && Directory.Exists(settings.ModsFolder))
            {
                foreach (string p in Directory.GetFiles(settings.ModsFolder, "*.pak", SearchOption.TopDirectoryOnly))
                {
                    (PakInfo info, string sha, _) = await HashService.InspectPakCachedAsync(p, cache, computeHash: true, cancellationToken).ConfigureAwait(false);
                    activeDiskPaksBySha.TryAdd(sha, (p, info));
                }
            }

            var fileByRel = plan.RemoteManifest.Files.ToDictionary(
                f => SyncPathGuard.NormalizeRelativeSyncPath(f.RelativeSyncPath),
                StringComparer.OrdinalIgnoreCase);

            var newProfileModIds = new List<string>();
            var modByContentHash = db.Mods
                .Where(m => !string.IsNullOrWhiteSpace(m.ContentHash))
                .GroupBy(m => m.ContentHash, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var modByPakSha = db.Mods
                .Where(m => !string.IsNullOrWhiteSpace(m.EffectivePakSha256))
                .GroupBy(m => m.EffectivePakSha256!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            // 3. Reconcile / activate / install every mod in remote order
            foreach (SyncedModDescriptor desc in plan.RemoteManifest.Mods)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ModEntry? existing = !string.IsNullOrWhiteSpace(desc.ContentHash) &&
                                     modByContentHash.TryGetValue(desc.ContentHash, out ModEntry? mByContent)
                    ? mByContent
                    : null;
                if (existing is null &&
                    !string.IsNullOrWhiteSpace(desc.PakSha256) &&
                    desc.Kind == ModKind.Pak &&
                    modByPakSha.TryGetValue(desc.PakSha256, out ModEntry? mByPak))
                {
                    existing = mByPak;
                }

                if (existing is not null)
                {
                    existing.Location = ModLibraryService.EvaluateModLocation(settings, existing);
                    if (existing.Location == ModLocation.Vault)
                    {
                        ModLibraryService.ActivateModFromVault(existing, settings, db);
                    }

                    if (!newProfileModIds.Contains(existing.Id, StringComparer.OrdinalIgnoreCase))
                    {
                        newProfileModIds.Add(existing.Id);
                    }

                    result.ReusedModCount++;
                    continue;
                }

                if (desc.Kind == ModKind.Pak &&
                    !string.IsNullOrWhiteSpace(desc.PakSha256) &&
                    activeDiskPaksBySha.TryGetValue(desc.PakSha256, out var activeHit))
                {
                    ModEntry adopted = ModLibraryService.CreatePakModEntry(activeHit.Info, desc.PakSha256, db, ModLocation.Active, "Synced");
                    db.Mods.Add(adopted);
                    modByContentHash[adopted.ContentHash] = adopted;
                    if (!string.IsNullOrWhiteSpace(adopted.EffectivePakSha256))
                    {
                        modByPakSha[adopted.EffectivePakSha256] = adopted;
                    }

                    newProfileModIds.Add(adopted.Id);
                    result.ReusedModCount++;
                    continue;
                }

                // Install from staged files
                var newMod = new ModEntry
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Kind = desc.Kind,
                    DisplayName = desc.DisplayName,
                    Uuid = desc.Uuid,
                    FolderName = desc.FolderName,
                    Author = desc.Author,
                    Version64 = desc.Version64,
                    VersionString = desc.VersionString,
                    Md5 = desc.Md5,
                    PublishHandle = desc.PublishHandle,
                    HasMetaLsx = desc.HasMetaLsx,
                    IsDetectedOverride = desc.OverrideKind != OverrideKind.None,
                    DetectedOverrideKind = desc.OverrideKind,
                    PakFileName = desc.PakFileName,
                    PakSha256 = desc.PakSha256,
                    ContentHash = desc.ContentHash,
                    TotalSizeBytes = desc.TotalSizeBytes,
                    SourceArchiveName = $"Synced: {plan.RemoteManifest.ProfileName}",
                    ImportedAtUtc = DateTime.UtcNow
                };

                foreach (string relPath in desc.RelativeFilePaths)
                {
                    string normRel = SyncPathGuard.NormalizeRelativeSyncPath(relPath);
                    if (!fileByRel.TryGetValue(normRel, out SyncedFileEntry? fe))
                    {
                        continue;
                    }

                    bool hasStaged = stagedPaths.TryGetValue(normRel, out string? stagedFile) && File.Exists(stagedFile);
                    string? localReusePath = hasStaged
                        ? null
                        : await TryFindLocalMatchingFilePathAsync(fe, settings, db, cancellationToken).ConfigureAwait(false);

                    if (!hasStaged && string.IsNullOrWhiteSpace(localReusePath))
                    {
                        continue;
                    }

                    if (fe.Category == SyncFileCategory.ModPak)
                    {
                        string dstPak = ModLibraryService.GetActivePakPath(settings, newMod);
                        if (!hasStaged && string.Equals(localReusePath, dstPak, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (File.Exists(dstPak))
                        {
                            string existingSha = await HashService.ComputeFileSha256Async(dstPak, cancellationToken).ConfigureAwait(false);
                            if (!string.Equals(existingSha, fe.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                ModLibraryService.BackupFileToVault(dstPak, Path.Combine("Mods", newMod.PakFileName!), settings);
                            }

                            File.Delete(dstPak);
                        }

                        if (hasStaged)
                        {
                            FileTransactionHelper.SafeMoveFile(stagedFile!, dstPak);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dstPak)!);
                            File.Copy(localReusePath!, dstPak, overwrite: true);
                        }
                    }
                    else if (fe.Category is SyncFileCategory.TrackedData or SyncFileCategory.TrackedGame)
                    {
                        var tfRec = new TrackedFileRecord
                        {
                            Target = fe.Category == SyncFileCategory.TrackedData
                                ? TrackedFileTarget.DataFolder
                                : TrackedFileTarget.GameFolder,
                            RelativePath = fe.TargetRelativePath,
                            FileSizeBytes = fe.FileSizeBytes,
                            Sha256 = fe.Sha256
                        };
                        newMod.TrackedFiles.Add(tfRec);

                        string dstFile = ModLibraryService.GetActiveTrackedFilePath(settings, tfRec);
                        if (!hasStaged && string.Equals(localReusePath, dstFile, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (File.Exists(dstFile))
                        {
                            var renamed = new List<string>();
                            ModLibraryService.ReplaceActiveTrackedFileSafely(
                                dstFile,
                                tfRec,
                                fe.Sha256,
                                newMod,
                                settings,
                                db,
                                renamedOriginals: renamed);
                            result.BackedUpOriginalFiles.AddRange(renamed);
                        }

                        if (hasStaged)
                        {
                            FileTransactionHelper.SafeMoveFile(stagedFile!, dstFile);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                            File.Copy(localReusePath!, dstFile, overwrite: true);
                        }
                    }
                }

                newMod.Location = ModLibraryService.EvaluateModLocation(settings, newMod);
                db.Mods.Add(newMod);
                if (!string.IsNullOrWhiteSpace(newMod.ContentHash))
                {
                    modByContentHash[newMod.ContentHash] = newMod;
                }

                if (!string.IsNullOrWhiteSpace(newMod.EffectivePakSha256))
                {
                    modByPakSha[newMod.EffectivePakSha256] = newMod;
                }

                newProfileModIds.Add(newMod.Id);
            }

            // 4. Apply optional untracked Generated / Bin files safely (preserve originals via .bg3mpm_orig)
            foreach (SyncedFileEntry extra in plan.RemoteManifest.Files.Where(f => f.Category is SyncFileCategory.GeneratedData or SyncFileCategory.BinNativeMod))
            {
                string normRel = SyncPathGuard.NormalizeRelativeSyncPath(extra.RelativeSyncPath);
                if (!stagedPaths.TryGetValue(normRel, out string? stagedFile) || !File.Exists(stagedFile))
                {
                    continue;
                }

                string rootDir = extra.Category == SyncFileCategory.GeneratedData ? settings.DataFolder : settings.GameFolder;
                if (string.IsNullOrWhiteSpace(rootDir))
                {
                    continue;
                }

                string dstPath = SyncPathGuard.ResolveContainedFullPath(rootDir, extra.TargetRelativePath);
                if (File.Exists(dstPath))
                {
                    string origBackup = dstPath + ".bg3mpm_orig";
                    if (!File.Exists(origBackup))
                    {
                        File.Copy(dstPath, origBackup, overwrite: false);
                        result.BackedUpOriginalFiles.Add(extra.TargetRelativePath);
                    }

                    File.Delete(dstPath);
                }

                FileTransactionHelper.SafeMoveFile(stagedFile, dstPath);
            }

            // 4b. Apply optional Mod Config files when opted in by Client (preserve local configs via .bg3mpm_orig)
            if (plan.IncludeModConfigs)
            {
                foreach (SyncedFileEntry cfgEntry in plan.RemoteManifest.Files.Where(f => f.Category == SyncFileCategory.ModConfig))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string normRel = SyncPathGuard.NormalizeRelativeSyncPath(cfgEntry.RelativeSyncPath);
                    if (!stagedPaths.TryGetValue(normRel, out string? stagedFile) || !File.Exists(stagedFile))
                    {
                        continue;
                    }

                    try
                    {
                        string dstPath = ModConfigService.ResolveTargetFullPath(cfgEntry.TargetRelativePath, settings);
                        (bool written, string? backupPath) = ModConfigService.ApplyConfigFileWithBackup(
                            stagedFile,
                            dstPath,
                            moveSource: true);

                        if (written)
                        {
                            result.AppliedModConfigCount++;
                            if (!string.IsNullOrWhiteSpace(backupPath))
                            {
                                result.BackedUpOriginalFiles.Add(cfgEntry.TargetRelativePath);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Could not apply mod config '{cfgEntry.TargetRelativePath}': {ex.Message}");
                    }
                }
            }
            else
            {
                result.SkippedModConfigCount = plan.ModConfigSkippedCount;
            }

            // 5. Create or update local ModProfile linked by SyncPackId
            ModProfile? targetProfile = !string.IsNullOrWhiteSpace(plan.TargetLocalProfileId)
                ? db.Profiles.FirstOrDefault(p => string.Equals(p.Id, plan.TargetLocalProfileId, StringComparison.OrdinalIgnoreCase))
                : null;

            if (targetProfile is null)
            {
                string uniqueName = ResolveUniqueProfileName(plan.TargetProfileName, db);
                string? linkedOrderPath = !string.IsNullOrWhiteSpace(settings.OrdersFolder)
                    ? Path.Combine(settings.OrdersFolder, $"{ProfileExportService.SanitizeFileName(uniqueName)}.json")
                    : null;

                targetProfile = new ModProfile
                {
                    Name = uniqueName,
                    Description = $"Synced from {plan.RemoteManifest.HostMachineName} (Rev {plan.RemoteManifest.Revision})",
                    LinkedOrderJsonPath = linkedOrderPath
                };
                db.Profiles.Add(targetProfile);
            }

            targetProfile.ModIds = newProfileModIds;
            targetProfile.UpdatedAtUtc = DateTime.UtcNow;
            targetProfile.SyncConfig ??= new ProfileSyncConfig();
            if (clientSyncConfig is not null)
            {
                targetProfile.SyncConfig.Provider = clientSyncConfig.Provider;
                targetProfile.SyncConfig.Role = SyncRole.Client;
                targetProfile.SyncConfig.LocalSyncFolderPath = clientSyncConfig.LocalSyncFolderPath;
                targetProfile.SyncConfig.GoogleDriveFolderId = clientSyncConfig.GoogleDriveFolderId;
                targetProfile.SyncConfig.GoogleDriveFolderName = clientSyncConfig.GoogleDriveFolderName;
                targetProfile.SyncConfig.LastLanHostAddress = clientSyncConfig.LastLanHostAddress;
            }
            else
            {
                targetProfile.SyncConfig.Role = SyncRole.Client;
            }

            targetProfile.SyncConfig.SyncPackId = plan.RemoteManifest.SyncPackId;
            targetProfile.SyncConfig.ApplyModConfigsOnPull = plan.IncludeModConfigs;
            targetProfile.SyncConfig.LastSyncedRevision = plan.RemoteManifest.Revision;
            targetProfile.SyncConfig.LastSyncedManifestHash = ComputeManifestFingerprint(plan.RemoteManifest);
            targetProfile.SyncConfig.LastSyncedUtc = DateTime.UtcNow;

            db.ActiveProfileId = targetProfile.Id;
            ModLibraryService.WriteProfileLoadOrderFiles(
                targetProfile,
                settings,
                db,
                writeLinkedJson: !string.IsNullOrWhiteSpace(targetProfile.LinkedOrderJsonPath),
                writeModSettingsLsxIfActive: settings.SyncModSettingsLsxOnSwitch,
                onlyActiveModsInJson: true,
                forceWriteModSettingsLsx: settings.SyncModSettingsLsxOnSwitch);

            ModLibraryService.ReconcileDiskState(settings, db);

            result.Success = true;
            result.ProfileId = targetProfile.Id;
            result.ProfileName = targetProfile.Name;
            return result;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<string?> TryFindLocalMatchingFilePathAsync(
        SyncedFileEntry entry,
        AppSettings settings,
        LibraryDatabase db,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.Sha256))
        {
            return null;
        }

        // 1. Check active destination path first
        string? activeDest = entry.Category switch
        {
            SyncFileCategory.ModPak when !string.IsNullOrWhiteSpace(settings.ModsFolder) =>
                Path.Combine(settings.ModsFolder, Path.GetFileName(entry.TargetRelativePath)),
            SyncFileCategory.TrackedData or SyncFileCategory.GeneratedData when !string.IsNullOrWhiteSpace(settings.DataFolder) =>
                SyncPathGuard.ResolveContainedFullPath(settings.DataFolder, entry.TargetRelativePath),
            SyncFileCategory.TrackedGame or SyncFileCategory.BinNativeMod when !string.IsNullOrWhiteSpace(settings.GameFolder) =>
                SyncPathGuard.ResolveContainedFullPath(settings.GameFolder, entry.TargetRelativePath),
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(activeDest) &&
            File.Exists(activeDest) &&
            new FileInfo(activeDest).Length == entry.FileSizeBytes)
        {
            string activeSha = await HashService.ComputeFileSha256Async(activeDest, ct).ConfigureAwait(false);
            if (string.Equals(activeSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return activeDest;
            }
        }

        // 2. Check Vault / tracked Library mods holding a matching SHA-256 file on disk
        if (!string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            foreach (ModEntry mod in db.Mods)
            {
                if (entry.Category == SyncFileCategory.ModPak &&
                    string.Equals(mod.EffectivePakSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    ProfileExportService.TryResolvePakSourcePath(mod, settings, out string? pakSrc) &&
                    !string.IsNullOrWhiteSpace(pakSrc) &&
                    File.Exists(pakSrc))
                {
                    return pakSrc;
                }

                if (entry.Category is SyncFileCategory.TrackedData or SyncFileCategory.TrackedGame)
                {
                    TrackedFileTarget targetBucket = entry.Category == SyncFileCategory.TrackedData
                        ? TrackedFileTarget.DataFolder
                        : TrackedFileTarget.GameFolder;

                    foreach (TrackedFileRecord tf in mod.TrackedFiles)
                    {
                        if (tf.Target == targetBucket &&
                            string.Equals(tf.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                            ProfileExportService.TryResolveTrackedSourcePath(mod, tf, settings, out string? tfSrc) &&
                            !string.IsNullOrWhiteSpace(tfSrc) &&
                            File.Exists(tfSrc))
                        {
                            return tfSrc;
                        }
                    }
                }
            }
        }

        return null;
    }

    private static byte[] SerializeOrderJsonBytes(List<Bg3OrderEntry> entries)
    {
        var filtered = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Uuid) &&
                        Guid.TryParse(e.Uuid.Trim(), out _) &&
                        !Bg3LoadOrderService.IsBaseGameModule(e.Uuid, null))
            .ToList();
        var file = new Bg3LoadOrderFile { Order = filtered };
        string json = JsonSerializer.Serialize(file, JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);
        return Utf8NoBom.GetBytes(json);
    }

    private static string ComputeBytesSha256(byte[] data)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ResolveUniqueProfileName(string desired, LibraryDatabase db)
    {
        string baseName = string.IsNullOrWhiteSpace(desired) ? "Synced Modpack" : desired.Trim();
        if (!db.Profiles.Any(p => string.Equals(p.Name, baseName, StringComparison.OrdinalIgnoreCase)))
        {
            return baseName;
        }

        for (int n = 2; n < 500; n++)
        {
            string candidate = $"{baseName} ({n})";
            if (!db.Profiles.Any(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }

        return $"{baseName} ({DateTime.Now:HHmmss})";
    }
}
