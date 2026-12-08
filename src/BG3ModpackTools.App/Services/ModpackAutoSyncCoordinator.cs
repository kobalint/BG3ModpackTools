using System.Collections.Concurrent;
using System.Text;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;
using BG3ModpackTools.Core.Services.Sync;

namespace BG3ModpackTools.App.Services;

/// <summary>
/// Watches <see cref="AppState.StateChanged"/> and automatically publishes incremental modpack deltas
/// (after a 3-second debounce) for any Host profile with <see cref="ProfileSyncConfig.AutoPublishOnChange"/> enabled.
/// </summary>
public sealed class ModpackAutoSyncCoordinator : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(3);

    private readonly AppState _state;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<string, string> _lastSignatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingDebounces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _activePublishes = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, string>? PublishActivity;

    public ModpackAutoSyncCoordinator(AppState state)
    {
        _state = state;
        PrimeInitialSignatures();
        _state.StateChanged += OnStateChanged;
    }

    public bool IsPublishingAny => _activePublishes.Values.Any(v => v);

    private void PrimeInitialSignatures()
    {
        foreach (ModProfile profile in _state.Db.Profiles)
        {
            if (IsEligibleForAutoPublish(profile))
            {
                _lastSignatures[profile.Id] = ComputeProfileSignature(profile, _state.Db);
            }
        }
    }

    private void OnStateChanged()
    {
        if (_disposeCts.IsCancellationRequested)
        {
            return;
        }

        foreach (ModProfile profile in _state.Db.Profiles.ToList())
        {
            if (!IsEligibleForAutoPublish(profile))
            {
                _lastSignatures.TryRemove(profile.Id, out _);
                continue;
            }

            string currentSig = ComputeProfileSignature(profile, _state.Db);
            if (!_lastSignatures.TryGetValue(profile.Id, out string? prevSig))
            {
                _lastSignatures[profile.Id] = currentSig;
                continue;
            }

            if (!string.Equals(currentSig, prevSig, StringComparison.Ordinal))
            {
                _lastSignatures[profile.Id] = currentSig;
                ScheduleDebouncedPublish(profile.Id);
            }
        }
    }

    public void RecordExplicitPublishSignature(ModProfile profile)
    {
        if (IsEligibleForAutoPublish(profile))
        {
            _lastSignatures[profile.Id] = ComputeProfileSignature(profile, _state.Db);
        }
    }

    private void ScheduleDebouncedPublish(string profileId)
    {
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        CancellationTokenSource? previous = null;

        _pendingDebounces.AddOrUpdate(
            profileId,
            nextCts,
            (_, existing) =>
            {
                previous = existing;
                return nextCts;
            });

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
                previous.Dispose();
            }
            catch
            {
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceDelay, nextCts.Token).ConfigureAwait(false);
                await ExecuteBackgroundPublishAsync(profileId, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _state.Log($"Auto-sync error: {ex.Message}");
                PublishActivity?.Invoke(profileId, $"Error: {ex.Message}");
            }
        });
    }

    private async Task ExecuteBackgroundPublishAsync(string profileId, CancellationToken ct)
    {
        SemaphoreSlim profileLock = _profileLocks.GetOrAdd(profileId, _ => new SemaphoreSlim(1, 1));
        await profileLock.WaitAsync(ct).ConfigureAwait(false);
        _activePublishes[profileId] = true;

        try
        {
            ModProfile? profile = _state.Db.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null || !IsEligibleForAutoPublish(profile))
            {
                return;
            }

            ProfileSyncConfig cfg = profile.SyncConfig!;
            IModpackSyncTransport? transport = CreateAutoPublishTransport(cfg);
            if (transport is null)
            {
                return;
            }

            PublishActivity?.Invoke(profileId, Loc.F("Sync.Auto.PublishingFormat", profile.Name));

            (ModpackSyncManifest localManifest, Dictionary<string, string> localFileMap, byte[] orderBytes, List<string> warnings) =
                await ModpackSyncService.BuildLocalManifestAsync(
                    profile,
                    cfg,
                    _state.Settings,
                    _state.Db,
                    _state.Cache,
                    cancellationToken: ct).ConfigureAwait(false);

            SyncPublishPlan plan = await ModpackSyncService.BuildPublishPlanAsync(
                localManifest,
                localFileMap,
                orderBytes,
                warnings,
                transport,
                cancellationToken: ct).ConfigureAwait(false);

            if (plan.UploadNewCount == 0 &&
                plan.UploadUpdatedCount == 0 &&
                plan.DeleteRemoteCount == 0 &&
                plan.RemoteManifest is not null &&
                string.Equals(
                    ModpackSyncService.ComputeManifestFingerprint(plan.LocalManifest),
                    ModpackSyncService.ComputeManifestFingerprint(plan.RemoteManifest),
                    StringComparison.OrdinalIgnoreCase))
            {
                PublishActivity?.Invoke(profileId, Loc.T("Sync.Auto.UpToDate"));
                return;
            }

            SyncPublishResult res = await ModpackSyncService.ExecutePublishAsync(plan, transport, cancellationToken: ct)
                .ConfigureAwait(false);

            if (res.Success)
            {
                cfg.LastSyncedRevision = res.NewRevision;
                cfg.LastSyncedManifestHash = res.ManifestHash;
                cfg.LastSyncedUtc = DateTime.UtcNow;
                _state.Store.SaveLibrary(_state.Db);
                _lastSignatures[profile.Id] = ComputeProfileSignature(profile, _state.Db);

                string summary = Loc.F(
                    "Sync.Log.AutoPublishedFormat",
                    profile.Name,
                    res.NewRevision,
                    res.UploadedCount,
                    res.DeletedCount);
                _state.Log(summary);
                PublishActivity?.Invoke(profileId, summary);
                _state.NotifyStateChanged();
            }
        }
        finally
        {
            _activePublishes[profileId] = false;
            profileLock.Release();
        }
    }

    private IModpackSyncTransport? CreateAutoPublishTransport(ProfileSyncConfig cfg)
    {
        switch (cfg.Provider)
        {
            case SyncProviderKind.LocalFolder:
                return string.IsNullOrWhiteSpace(cfg.LocalSyncFolderPath)
                    ? null
                    : new FolderSyncTransport(cfg.LocalSyncFolderPath);

            case SyncProviderKind.GoogleDriveApi:
                if (string.IsNullOrWhiteSpace(cfg.GoogleDriveFolderId))
                {
                    return null;
                }

                GoogleDriveAuthData? auth = GoogleDriveAuthStore.Load(_state.Store.DataDirectory);
                if (auth is null || string.IsNullOrWhiteSpace(auth.AccessToken))
                {
                    return null;
                }

                string dataDir = _state.Store.DataDirectory;
                return new GoogleDriveApiTransport(
                    cfg.GoogleDriveFolderId,
                    token => GoogleDriveOAuthService.GetValidAccessTokenAsync(dataDir, cancellationToken: token));

            default:
                return null;
        }
    }

    private static bool IsEligibleForAutoPublish(ModProfile profile)
    {
        if (profile.SyncConfig is not { Role: SyncRole.Host, AutoPublishOnChange: true } cfg)
        {
            return false;
        }

        return cfg.Provider switch
        {
            SyncProviderKind.LocalFolder => !string.IsNullOrWhiteSpace(cfg.LocalSyncFolderPath),
            SyncProviderKind.GoogleDriveApi => !string.IsNullOrWhiteSpace(cfg.GoogleDriveFolderId),
            _ => false
        };
    }

    private static string ComputeProfileSignature(ModProfile profile, LibraryDatabase db)
    {
        var modById = db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        ProfileSyncConfig cfg = profile.SyncConfig ?? new ProfileSyncConfig();

        var sb = new StringBuilder();
        sb.Append(profile.Name).Append('|');
        sb.Append(cfg.Provider).Append('|');
        sb.Append(cfg.LocalSyncFolderPath).Append('|');
        sb.Append(cfg.GoogleDriveFolderId).Append('|');
        sb.Append(cfg.IncludeTrackedLooseMods).Append('|');
        sb.Append(cfg.IncludeGeneratedFolder).Append('|');
        sb.Append(cfg.IncludeBinMods).Append('|');
        sb.Append(cfg.IncludeModConfigs).Append('|');
        sb.Append(string.Join(",", cfg.SelectedGeneratedGroupKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))).Append('|');
        sb.Append(string.Join(",", cfg.SelectedModConfigKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))).Append('|');

        foreach (string modId in profile.ModIds)
        {
            if (modById.TryGetValue(modId, out ModEntry? m))
            {
                sb.Append(m.Id).Append(':').Append(m.ContentHash).Append(':').Append(m.Location).Append(';');
            }
            else
            {
                sb.Append(modId).Append(":missing;");
            }
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        _state.StateChanged -= OnStateChanged;
        _disposeCts.Cancel();

        foreach (CancellationTokenSource cts in _pendingDebounces.Values)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }

        _pendingDebounces.Clear();
        _disposeCts.Dispose();
    }
}
