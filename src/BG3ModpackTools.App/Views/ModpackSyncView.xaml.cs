using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BG3ModpackTools.App.Helpers;
using BG3ModpackTools.App.Services;
using BG3ModpackTools.App.Views.Dialogs;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;
using BG3ModpackTools.Core.Services.Sync;
using Microsoft.Win32;

namespace BG3ModpackTools.App.Views;

public partial class ModpackSyncView : UserControl
{
    private sealed class SyncPreviewRow
    {
        public required string StatusLabel { get; init; }
        public required Brush StatusBg { get; init; }
        public required Brush StatusFg { get; init; }
        public required string DisplayName { get; init; }
        public required string RelativePath { get; init; }
        public required string CategoryLabel { get; init; }
        public required string SizeDisplay { get; init; }
        public required string TransferDisplay { get; init; }
        public required string Notes { get; init; }
    }

    private sealed class LanPeerRow
    {
        public required LanDiscoveredHost Host { get; init; }
        public string MachineName => Host.MachineName;
        public string ProfileName => Host.ProfileName;
        public string RevisionDisplay => $"v{Host.Revision}";
        public int ModCount => Host.ModCount;
        public string SizeDisplay => FormatHelper.FormatBytes(Host.TotalBytes);
        public string EndpointDisplay => Host.EndpointDisplay;
    }

    private readonly AppState _state;
    private readonly ModpackAutoSyncCoordinator _autoSync;
    private bool _loading;

    private string? _selectedProfileId;
    private SyncPublishPlan? _pendingPublishPlan;
    private SyncPullPlan? _pendingPullPlan;

    private CancellationTokenSource? _activeTransferCts;
    private LanSyncHostServer? _lanHostServer;
    private LanHostBeaconBroadcaster? _lanBeacon;
    private LanPeerDiscoveryListener? _lanDiscovery;
    private string? _lanHostedProfileId;
    private string _lanPin = LanSyncProtocol.GenerateSixDigitPin();

    public bool IsLanHostActive => _lanHostServer is not null;

    public ModpackSyncView(AppState state, ModpackAutoSyncCoordinator autoSync)
    {
        InitializeComponent();
        _state = state;
        _autoSync = autoSync;

        _state.StateChanged += () => Dispatcher.BeginInvoke(RefreshView);
        _autoSync.PublishActivity += (profileId, message) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (string.Equals(_selectedProfileId, profileId, StringComparison.OrdinalIgnoreCase))
                {
                    SummaryBannerText.Text = message;
                }
            });
        };

        ThemeManager.ThemeChanged += _ => RefreshView();
        LocalizationManager.Instance.LanguageChanged += RefreshView;

        RefreshSuggestedCloudFolders();
        RefreshView();
    }

    public async Task ShutdownAsync()
    {
        CancelActiveTransfer();
        await StopLanDiscoveryAsync().ConfigureAwait(false);
        await StopLanHostAsync().ConfigureAwait(false);
    }

    public void RefreshView()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _loading = true;
        try
        {
            List<ModProfile> orderedProfiles = _state.Db.Profiles
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            ProfileCombo.ItemsSource = orderedProfiles;

            ModProfile? current = !string.IsNullOrWhiteSpace(_selectedProfileId)
                ? orderedProfiles.FirstOrDefault(p => string.Equals(p.Id, _selectedProfileId, StringComparison.OrdinalIgnoreCase))
                : null;
            current ??= orderedProfiles.FirstOrDefault(p => string.Equals(p.Id, _state.Db.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
                        ?? orderedProfiles.FirstOrDefault();

            _selectedProfileId = current?.Id;
            ProfileCombo.SelectedItem = current;

            if (current is not null)
            {
                ProfileSyncConfig cfg = EnsureSyncConfig(current);
                RoleHostRadio.IsChecked = cfg.Role == SyncRole.Host;
                RoleClientRadio.IsChecked = cfg.Role == SyncRole.Client;
                IncludeTrackedCheck.IsChecked = cfg.IncludeTrackedLooseMods;
                IncludeGeneratedCheck.IsChecked = cfg.IncludeGeneratedFolder;
                IncludeBinModsCheck.IsChecked = cfg.IncludeBinMods;
                IncludeModConfigsCheck.IsChecked = cfg.IncludeModConfigs;
                ClientApplyConfigsCheck.IsChecked = cfg.ApplyModConfigsOnPull;
                UpdateSelectModConfigsButton(cfg);

                bool isLanMode = cfg.Provider == SyncProviderKind.LanPeer;
                ModeLanRadio.IsChecked = isLanMode;
                ModeCloudRadio.IsChecked = !isLanMode;

                CloudGoogleApiRadio.IsChecked = cfg.Provider == SyncProviderKind.GoogleDriveApi;
                CloudLocalFolderRadio.IsChecked = cfg.Provider != SyncProviderKind.GoogleDriveApi;

                LocalSyncFolderTextBox.Text = cfg.LocalSyncFolderPath ?? string.Empty;
                DriveFolderIdTextBox.Text = cfg.GoogleDriveFolderId ?? string.Empty;
                AutoPublishCheck.IsChecked = cfg.AutoPublishOnChange;
                LanTargetEndpointTextBox.Text = cfg.LastLanHostAddress ?? string.Empty;

                SyncStatusPillText.Text = cfg.LastSyncedRevision > 0
                    ? Loc.F("Sync.StatusPillRevFormat", cfg.LastSyncedRevision, cfg.LastSyncedUtc?.ToLocalTime().ToString("g") ?? "-")
                    : Loc.T("Sync.StatusPillNever");
            }
            else
            {
                SyncStatusPillText.Text = Loc.T("Sync.StatusPillNever");
            }

            UpdateGoogleAuthStatusUi();
            UpdateVisibilityForRoleAndMode();
            UpdateLanHostUi();
            UpdatePreviewGrid();
        }
        finally
        {
            _loading = false;
        }
    }

    private ModProfile? GetSelectedProfile()
        => !string.IsNullOrWhiteSpace(_selectedProfileId)
            ? _state.Db.Profiles.FirstOrDefault(p => string.Equals(p.Id, _selectedProfileId, StringComparison.OrdinalIgnoreCase))
            : null;

    private ProfileSyncConfig EnsureSyncConfig(ModProfile profile)
    {
        profile.SyncConfig ??= new ProfileSyncConfig();
        if (string.IsNullOrWhiteSpace(profile.SyncConfig.SyncPackId))
        {
            profile.SyncConfig.SyncPackId = Guid.NewGuid().ToString("D");
        }

        return profile.SyncConfig;
    }

    private void RefreshSuggestedCloudFolders()
    {
        List<string> suggested = FolderSyncTransport.DetectSuggestedCloudFolders();
        SuggestedCloudCombo.ItemsSource = suggested;
        if (suggested.Count > 0)
        {
            SuggestedCloudCombo.SelectedIndex = 0;
            SuggestedCloudRow.Visibility = Visibility.Visible;
        }
        else
        {
            SuggestedCloudRow.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateGoogleAuthStatusUi()
    {
        GoogleDriveAuthData? auth = null;
        try
        {
            auth = GoogleDriveAuthStore.Load(_state.Store.DataDirectory);
        }
        catch
        {
        }

        if (auth is not null && !string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            GoogleAuthBadgeText.Text = Loc.F("Sync.Cloud.AuthSignedInFormat", auth.AccountEmail ?? "Google Drive");
            GoogleSignInButton.Visibility = Visibility.Collapsed;
            GoogleSignOutButton.Visibility = Visibility.Visible;
        }
        else if (auth is not null && !string.IsNullOrWhiteSpace(auth.ClientId))
        {
            GoogleAuthBadgeText.Text = Loc.T("Sync.Cloud.AuthReadySignIn");
            GoogleSignInButton.Visibility = Visibility.Visible;
            GoogleSignOutButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            GoogleAuthBadgeText.Text = Loc.T("Sync.Cloud.AuthNotConfigured");
            GoogleSignInButton.Visibility = Visibility.Visible;
            GoogleSignOutButton.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateVisibilityForRoleAndMode()
    {
        bool isHost = RoleHostRadio.IsChecked == true;
        bool isLan = ModeLanRadio.IsChecked == true;
        bool isGoogleApi = CloudGoogleApiRadio.IsChecked == true;

        CloudPanel.Visibility = isLan ? Visibility.Collapsed : Visibility.Visible;
        LanPanel.Visibility = isLan ? Visibility.Visible : Visibility.Collapsed;

        CloudLocalFolderBox.Visibility = !isGoogleApi ? Visibility.Visible : Visibility.Collapsed;
        CloudGoogleApiBox.Visibility = isGoogleApi ? Visibility.Visible : Visibility.Collapsed;

        AutoPublishCheck.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        PreviewPublishButton.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        PublishNowButton.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;

        CheckUpdatesButton.Visibility = !isHost ? Visibility.Visible : Visibility.Collapsed;
        ApplyCloudSyncButton.Visibility = !isHost ? Visibility.Visible : Visibility.Collapsed;
        ApplyCloudSyncButton.IsEnabled = _pendingPullPlan is not null;

        LanHostBox.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        LanClientBox.Visibility = !isHost ? Visibility.Visible : Visibility.Collapsed;
        LanSyncPullButton.IsEnabled = _pendingPullPlan is not null;

        HostOptionsPanel.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        ClientOptionsPanel.Visibility = !isHost ? Visibility.Visible : Visibility.Collapsed;
        SelectModConfigsButton.IsEnabled = isHost && IncludeModConfigsCheck.IsChecked == true;

        if (isLan && !isHost)
        {
            EnsureLanDiscoveryStarted();
        }
        else
        {
            _ = StopLanDiscoveryAsync();
        }
    }

    private void UpdateLanHostUi()
    {
        LanPinText.Text = _lanPin;
        if (_lanHostServer is null)
        {
            LanShareToggleButton.Content = Loc.T("Sync.Lan.StartSharing");
            int port = _state.Settings.LanSyncPort > 0 ? _state.Settings.LanSyncPort : LanSyncProtocol.DefaultTcpPort;
            List<(System.Net.IPAddress Addr, System.Net.IPAddress _)> ips = LanDiscoveryService.GetLocalLanIpv4Addresses();
            LanEndpointText.Text = ips.Count > 0 ? $"{ips[0].Addr}:{port}" : $"127.0.0.1:{port}";
            LanHostStatsText.Text = Loc.T("Sync.Lan.HostNotActive");
        }
        else
        {
            LanShareToggleButton.Content = Loc.T("Sync.Lan.StopSharing");
            List<(System.Net.IPAddress Addr, System.Net.IPAddress _)> ips = LanDiscoveryService.GetLocalLanIpv4Addresses();
            string allIps = ips.Count > 0
                ? string.Join("  /  ", ips.Select(x => $"{x.Addr}:{_lanHostServer.BoundPort}"))
                : $"127.0.0.1:{_lanHostServer.BoundPort}";
            LanEndpointText.Text = allIps;
            LanHostStatsText.Text = Loc.F(
                "Sync.Lan.HostStatsFormat",
                FormatHelper.FormatBytes(_lanHostServer.TotalBytesServed),
                _lanHostServer.ActiveTransfers);
        }
    }

    private void UpdatePreviewGrid()
    {
        var rows = new List<SyncPreviewRow>();

        if (_pendingPublishPlan is not null)
        {
            foreach (SyncPublishAction a in _pendingPublishPlan.Actions)
            {
                (string lbl, Brush bg, Brush fg) = a.Kind switch
                {
                    SyncPublishActionKind.UploadNew => (Loc.T("Sync.Status.UploadNew"), ThemeManager.GetBrush("BrushBadgeBlueBg"), ThemeManager.GetBrush("BrushBlue")),
                    SyncPublishActionKind.UploadUpdated => (Loc.T("Sync.Status.UploadUpdated"), ThemeManager.GetBrush("BrushBadgeAmberBg"), ThemeManager.GetBrush("BrushAmber")),
                    SyncPublishActionKind.DeleteRemote => (Loc.T("Sync.Status.DeleteRemote"), ThemeManager.GetBrush("BrushBadgeCrimsonBg"), ThemeManager.GetBrush("BrushCrimson")),
                    _ => (Loc.T("Sync.Status.Unchanged"), ThemeManager.GetBrush("BrushBadgeGreenBg"), ThemeManager.GetBrush("BrushGreen"))
                };

                long xfer = a.Kind is SyncPublishActionKind.UploadNew or SyncPublishActionKind.UploadUpdated ? a.FileSizeBytes : 0;
                rows.Add(new SyncPreviewRow
                {
                    StatusLabel = lbl,
                    StatusBg = bg,
                    StatusFg = fg,
                    DisplayName = a.DisplayName,
                    RelativePath = a.RelativeSyncPath,
                    CategoryLabel = FormatCategory(a.Category),
                    SizeDisplay = FormatHelper.FormatBytes(a.FileSizeBytes),
                    TransferDisplay = FormatHelper.FormatBytes(xfer),
                    Notes = a.Notes
                });
            }

            SummaryBannerText.Text = Loc.F(
                "Sync.Banner.PublishPreviewFormat",
                _pendingPublishPlan.UploadNewCount + _pendingPublishPlan.UploadUpdatedCount,
                _pendingPublishPlan.UnchangedCount,
                _pendingPublishPlan.DeleteRemoteCount,
                FormatHelper.FormatBytes(_pendingPublishPlan.BytesToUpload));
        }
        else if (_pendingPullPlan is not null)
        {
            foreach (SyncPullAction a in _pendingPullPlan.Actions)
            {
                (string lbl, Brush bg, Brush fg) = a.Kind switch
                {
                    SyncPullActionKind.DownloadNew => (Loc.T("Sync.Status.DownloadNew"), ThemeManager.GetBrush("BrushBadgeBlueBg"), ThemeManager.GetBrush("BrushBlue")),
                    SyncPullActionKind.DownloadUpdated => (Loc.T("Sync.Status.DownloadUpdated"), ThemeManager.GetBrush("BrushBadgeAmberBg"), ThemeManager.GetBrush("BrushAmber")),
                    SyncPullActionKind.ReuseFromVault => (Loc.T("Sync.Status.ReuseFromVault"), ThemeManager.GetBrush("BrushBadgeGreenBg"), ThemeManager.GetBrush("BrushGreen")),
                    SyncPullActionKind.ParkRemovedToVault => (Loc.T("Sync.Status.ParkToVault"), ThemeManager.GetBrush("BrushBadgeCrimsonBg"), ThemeManager.GetBrush("BrushCrimson")),
                    SyncPullActionKind.SkipModConfig => (Loc.T("Sync.Status.SkipConfig"), ThemeManager.GetBrush("BrushBadgeNeutralBg"), ThemeManager.GetBrush("BrushBadgeNeutralFg")),
                    SyncPullActionKind.UpdateLoadOrder => (Loc.T("Sync.Status.UpdateOrder"), ThemeManager.GetBrush("BrushBadgeNeutralBg"), ThemeManager.GetBrush("BrushBadgeNeutralFg")),
                    _ => (Loc.T("Sync.Status.AlreadyActive"), ThemeManager.GetBrush("BrushBadgeGreenBg"), ThemeManager.GetBrush("BrushGreen"))
                };

                rows.Add(new SyncPreviewRow
                {
                    StatusLabel = lbl,
                    StatusBg = bg,
                    StatusFg = fg,
                    DisplayName = a.DisplayName,
                    RelativePath = a.RelativeSyncPath,
                    CategoryLabel = FormatCategory(a.Category),
                    SizeDisplay = FormatHelper.FormatBytes(a.FileSizeBytes),
                    TransferDisplay = FormatHelper.FormatBytes(a.TransferBytes),
                    Notes = a.Notes
                });
            }

            SummaryBannerText.Text = Loc.F(
                "Sync.Banner.PullPreviewFormat",
                _pendingPullPlan.TargetProfileName,
                _pendingPullPlan.RemoteManifest.Revision,
                _pendingPullPlan.DownloadCount,
                _pendingPullPlan.ReusedCount,
                FormatHelper.FormatBytes(_pendingPullPlan.BytesToDownload));
        }
        else if (GetSelectedProfile() is null)
        {
            SummaryBannerText.Text = Loc.T("Sync.Banner.SelectProfile");
        }

        SyncPreviewGrid.ItemsSource = rows;
    }

    private static string FormatCategory(SyncFileCategory cat) => cat switch
    {
        SyncFileCategory.ModPak => Loc.T("Sync.Cat.ModPak"),
        SyncFileCategory.TrackedData => Loc.T("Sync.Cat.TrackedData"),
        SyncFileCategory.TrackedGame => Loc.T("Sync.Cat.TrackedGame"),
        SyncFileCategory.GeneratedData => Loc.T("Sync.Cat.GeneratedData"),
        SyncFileCategory.BinNativeMod => Loc.T("Sync.Cat.BinNativeMod"),
        SyncFileCategory.ModConfig => Loc.T("Sync.Cat.ModConfig"),
        _ => Loc.T("Sync.Cat.OrderJson")
    };

    private void OnProfileComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (ProfileCombo.SelectedItem is ModProfile prof)
        {
            _selectedProfileId = prof.Id;
            _pendingPublishPlan = null;
            _pendingPullPlan = null;
            RefreshView();
        }
    }

    private void OnRoleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        _pendingPublishPlan = null;
        _pendingPullPlan = null;
        UpdateVisibilityForRoleAndMode();
        UpdatePreviewGrid();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        _pendingPublishPlan = null;
        _pendingPullPlan = null;
        UpdateVisibilityForRoleAndMode();
        UpdatePreviewGrid();
    }

    private void OnCloudSubModeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        _pendingPublishPlan = null;
        _pendingPullPlan = null;
        UpdateVisibilityForRoleAndMode();
        UpdatePreviewGrid();
    }

    private void OnContentOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        _pendingPublishPlan = null;
        if (GetSelectedProfile() is ModProfile prof)
        {
            UpdateSelectModConfigsButton(EnsureSyncConfig(prof));
        }

        UpdateVisibilityForRoleAndMode();
    }

    private void OnSelectModConfigsClick(object sender, RoutedEventArgs e)
    {
        ModProfile? prof = GetSelectedProfile();
        if (prof is null)
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoProfileSelected"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PersistFormFieldsToSelectedProfile();
        ProfileSyncConfig cfg = EnsureSyncConfig(prof);
        List<DiscoveredModConfigFile> discovered = ModConfigService.DiscoverModConfigFiles(_state.Settings);

        var dlg = new SelectModConfigsDialog(discovered, cfg.SelectedModConfigKeys)
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        cfg.SelectedModConfigKeys = dlg.SelectedConfigKeys;
        cfg.IncludeModConfigs = dlg.SelectedConfigKeys.Count > 0;
        IncludeModConfigsCheck.IsChecked = cfg.IncludeModConfigs;
        _pendingPublishPlan = null;
        UpdateSelectModConfigsButton(cfg);
        UpdateVisibilityForRoleAndMode();
        _state.Store.SaveLibrary(_state.Db);
        _state.NotifyStateChanged();
    }

    private async void OnClientApplyConfigsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        if (_pendingPullPlan is null)
        {
            return;
        }

        bool applyConfigs = ClientApplyConfigsCheck.IsChecked == true;
        ModProfile? preferredTarget = GetSelectedProfile();
        ModpackSyncManifest remote = _pendingPullPlan.RemoteManifest;

        try
        {
            _pendingPullPlan = await Task.Run(() => ModpackSyncService.BuildPullPlanFromManifestAsync(
                remote,
                _state.Settings,
                _state.Db,
                _state.Cache,
                preferredTarget,
                includeModConfigs: applyConfigs));
            UpdateVisibilityForRoleAndMode();
            UpdatePreviewGrid();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateSelectModConfigsButton(ProfileSyncConfig cfg)
    {
        if (cfg.SelectedModConfigKeys.Count > 0)
        {
            SelectModConfigsButton.Content = Loc.F("Sync.Btn.SelectConfigsCountFormat", cfg.SelectedModConfigKeys.Count);
        }
        else
        {
            SelectModConfigsButton.Content = Loc.T("Sync.Btn.SelectConfigs");
        }
    }

    private void OnAutoPublishChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
        if (GetSelectedProfile() is ModProfile prof)
        {
            _autoSync.RecordExplicitPublishSignature(prof);
        }
    }

    private void OnSyncTextFieldLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        PersistFormFieldsToSelectedProfile();
    }

    private void PersistFormFieldsToSelectedProfile()
    {
        ModProfile? prof = GetSelectedProfile();
        if (prof is null)
        {
            return;
        }

        ProfileSyncConfig cfg = EnsureSyncConfig(prof);
        cfg.Role = RoleHostRadio.IsChecked == true ? SyncRole.Host : SyncRole.Client;
        if (ModeLanRadio.IsChecked == true)
        {
            cfg.Provider = SyncProviderKind.LanPeer;
        }
        else if (CloudGoogleApiRadio.IsChecked == true)
        {
            cfg.Provider = SyncProviderKind.GoogleDriveApi;
        }
        else
        {
            cfg.Provider = SyncProviderKind.LocalFolder;
        }

        cfg.LocalSyncFolderPath = string.IsNullOrWhiteSpace(LocalSyncFolderTextBox.Text) ? null : LocalSyncFolderTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(DriveFolderIdTextBox.Text))
        {
            try
            {
                cfg.GoogleDriveFolderId = GoogleDriveOAuthService.ParseFolderIdFromInput(DriveFolderIdTextBox.Text);
            }
            catch
            {
                cfg.GoogleDriveFolderId = DriveFolderIdTextBox.Text.Trim();
            }
        }
        else
        {
            cfg.GoogleDriveFolderId = null;
        }

        cfg.AutoPublishOnChange = AutoPublishCheck.IsChecked == true;
        cfg.IncludeTrackedLooseMods = IncludeTrackedCheck.IsChecked == true;
        cfg.IncludeGeneratedFolder = IncludeGeneratedCheck.IsChecked == true;
        cfg.IncludeBinMods = IncludeBinModsCheck.IsChecked == true;
        cfg.IncludeModConfigs = IncludeModConfigsCheck.IsChecked == true;
        cfg.ApplyModConfigsOnPull = ClientApplyConfigsCheck.IsChecked == true;
        cfg.LastLanHostAddress = string.IsNullOrWhiteSpace(LanTargetEndpointTextBox.Text) ? null : LanTargetEndpointTextBox.Text.Trim();

        _state.Store.SaveLibrary(_state.Db);
    }

    private void OnBrowseLocalFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = Loc.T("Sync.Dialog.BrowseSyncFolderTitle"),
            InitialDirectory = !string.IsNullOrWhiteSpace(LocalSyncFolderTextBox.Text) && Directory.Exists(LocalSyncFolderTextBox.Text)
                ? LocalSyncFolderTextBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            LocalSyncFolderTextBox.Text = dlg.FolderName;
            PersistFormFieldsToSelectedProfile();
        }
    }

    private void OnUseSuggestedCloudClick(object sender, RoutedEventArgs e)
    {
        if (SuggestedCloudCombo.SelectedItem is not string root || string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        ModProfile? prof = GetSelectedProfile();
        string safeName = ProfileExportService.SanitizeFileName(prof?.Name ?? "BG3Modpack");
        string suggestedPath = Path.Combine(root, "BG3Modpacks", safeName);
        LocalSyncFolderTextBox.Text = suggestedPath;
        PersistFormFieldsToSelectedProfile();
    }

    private async void OnImportOAuthJsonClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Sync.Dialog.OAuthJsonTitle"),
            Filter = Loc.T("Sync.Dialog.OAuthJsonFilter")
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            string json = await File.ReadAllTextAsync(dlg.FileName);
            (string clientId, string clientSecret) = GoogleDriveAuthStore.ParseOAuthClientJson(json);

            GoogleDriveAuthData existing = GoogleDriveAuthStore.Load(_state.Store.DataDirectory) ?? new GoogleDriveAuthData();
            existing.ClientId = clientId;
            existing.ClientSecret = clientSecret;
            GoogleDriveAuthStore.Save(_state.Store.DataDirectory, existing);

            _state.Settings.GoogleDriveClientId = clientId;
            _state.Store.SaveSettings(_state.Settings);
            UpdateGoogleAuthStatusUi();
            _state.Log(Loc.T("Sync.Log.OAuthImported"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnGoogleSignInClick(object sender, RoutedEventArgs e)
    {
        GoogleDriveAuthData? auth = GoogleDriveAuthStore.Load(_state.Store.DataDirectory);
        if (auth is null || string.IsNullOrWhiteSpace(auth.ClientId))
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoOAuthClient"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _state.SetBusy(true, Loc.T("Sync.Busy.SigningIn"));
            GoogleDriveAuthData signedIn = await GoogleDriveOAuthService.SignInInteractiveAsync(
                auth.ClientId,
                auth.ClientSecret,
                _state.Store.DataDirectory);
            UpdateGoogleAuthStatusUi();
            string acct = signedIn.AccountEmail ?? "Google Drive";
            _state.Log(Loc.F("Sync.Log.SignedInFormat", acct));
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.F("Sync.Dialog.SignInDoneMsgFormat", acct),
                Loc.T("Sync.Dialog.SignInDoneTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private void OnGoogleSignOutClick(object sender, RoutedEventArgs e)
    {
        GoogleDriveAuthStore.ClearTokensOnly(_state.Store.DataDirectory);
        UpdateGoogleAuthStatusUi();
        _state.Log(Loc.T("Sync.Log.SignedOut"));
    }

    private IModpackSyncTransport CreateCloudTransport(ProfileSyncConfig cfg)
    {
        if (cfg.Provider == SyncProviderKind.GoogleDriveApi)
        {
            string folderId = GoogleDriveOAuthService.ParseFolderIdFromInput(DriveFolderIdTextBox.Text);
            if (string.IsNullOrWhiteSpace(folderId))
            {
                throw new InvalidOperationException(Loc.T("Sync.Error.NoDriveFolder"));
            }

            cfg.GoogleDriveFolderId = folderId;
            string dataDir = _state.Store.DataDirectory;
            return new GoogleDriveApiTransport(
                folderId,
                token => GoogleDriveOAuthService.GetValidAccessTokenAsync(dataDir, cancellationToken: token));
        }

        string folderPath = LocalSyncFolderTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            throw new InvalidOperationException(Loc.T("Sync.Error.NoLocalFolder"));
        }

        cfg.LocalSyncFolderPath = folderPath;
        return new FolderSyncTransport(folderPath);
    }

    private async void OnPreviewPublishClick(object sender, RoutedEventArgs e)
    {
        await BuildPublishPreviewAsync();
    }

    private async Task<SyncPublishPlan?> BuildPublishPreviewAsync()
    {
        PersistFormFieldsToSelectedProfile();
        ModProfile? prof = GetSelectedProfile();
        if (prof is null)
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoProfileSelected"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        ProfileSyncConfig cfg = EnsureSyncConfig(prof);
        using CancellationTokenSource cts = BeginTransferScope();

        try
        {
            IModpackSyncTransport transport = CreateCloudTransport(cfg);
            _state.SetBusy(true, Loc.T("Sync.Busy.BuildingManifest"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));

            (ModpackSyncManifest localManifest, Dictionary<string, string> localFileMap, byte[] orderBytes, List<string> warnings) =
                await Task.Run(() => ModpackSyncService.BuildLocalManifestAsync(
                    prof, cfg, _state.Settings, _state.Db, _state.Cache, progress, cts.Token), cts.Token);

            SyncPublishPlan plan = await Task.Run(() => ModpackSyncService.BuildPublishPlanAsync(
                localManifest, localFileMap, orderBytes, warnings, transport, progress, cts.Token), cts.Token);

            _pendingPullPlan = null;
            _pendingPublishPlan = plan;
            UpdatePreviewGrid();
            return plan;
        }
        catch (OperationCanceledException)
        {
            _state.Log(Loc.T("Sync.Log.Cancelled"));
            return null;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        finally
        {
            EndTransferScope();
            _state.SetBusy(false);
        }
    }

    private async void OnPublishNowClick(object sender, RoutedEventArgs e)
    {
        PersistFormFieldsToSelectedProfile();
        ModProfile? prof = GetSelectedProfile();
        if (prof is null)
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoProfileSelected"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SyncPublishPlan? plan = _pendingPublishPlan ?? await BuildPublishPreviewAsync();
        if (plan is null)
        {
            return;
        }

        ProfileSyncConfig cfg = EnsureSyncConfig(prof);
        using CancellationTokenSource cts = BeginTransferScope();

        try
        {
            IModpackSyncTransport transport = CreateCloudTransport(cfg);
            ShowTransferProgress(true);
            var prog = new Progress<SyncProgressInfo>(UpdateTransferProgressUi);

            SyncPublishResult res = await Task.Run(() => ModpackSyncService.ExecutePublishAsync(
                plan, transport, prog, cts.Token), cts.Token);

            cfg.LastSyncedRevision = res.NewRevision;
            cfg.LastSyncedManifestHash = res.ManifestHash;
            cfg.LastSyncedUtc = DateTime.UtcNow;
            _state.Store.SaveLibrary(_state.Db);
            _state.Store.SaveCache(_state.Cache);
            _autoSync.RecordExplicitPublishSignature(prof);

            _pendingPublishPlan = null;
            string logMsg = Loc.F(
                "Sync.Log.PublishedFormat",
                prof.Name,
                res.NewRevision,
                res.UploadedCount,
                FormatHelper.FormatBytes(res.UploadedBytes));
            _state.Log(logMsg);
            SummaryBannerText.Text = Loc.F(
                "Sync.Banner.PublishedFormat",
                prof.Name,
                res.NewRevision,
                FormatHelper.FormatBytes(res.UploadedBytes));
            _state.NotifyStateChanged();
        }
        catch (OperationCanceledException)
        {
            _state.Log(Loc.T("Sync.Log.Cancelled"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ShowTransferProgress(false);
            EndTransferScope();
        }
    }

    private async void OnCheckCloudUpdatesClick(object sender, RoutedEventArgs e)
    {
        PersistFormFieldsToSelectedProfile();
        ModProfile? prof = GetSelectedProfile();
        ProfileSyncConfig cfg = prof is not null ? EnsureSyncConfig(prof) : new ProfileSyncConfig { Role = SyncRole.Client };

        try
        {
            IModpackSyncTransport transport = CreateCloudTransport(cfg);
            await PreviewPullWithTransportAsync(transport, prof, cfg.LocalSyncFolderPath ?? cfg.GoogleDriveFolderId ?? "Cloud");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnApplyCloudSyncClick(object sender, RoutedEventArgs e)
    {
        PersistFormFieldsToSelectedProfile();
        ModProfile? prof = GetSelectedProfile();
        ProfileSyncConfig cfg = prof is not null
            ? EnsureSyncConfig(prof)
            : new ProfileSyncConfig { Provider = CloudGoogleApiRadio.IsChecked == true ? SyncProviderKind.GoogleDriveApi : SyncProviderKind.LocalFolder, Role = SyncRole.Client };

        try
        {
            IModpackSyncTransport transport = CreateCloudTransport(cfg);
            await ExecutePendingPullAsync(transport, cfg);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnToggleLanShareClick(object sender, RoutedEventArgs e)
    {
        if (_lanHostServer is not null)
        {
            await StopLanHostAsync();
            UpdateLanHostUi();
            _state.Log(Loc.T("Sync.Log.LanStopped"));
            _state.NotifyStateChanged();
            return;
        }

        ModProfile? prof = GetSelectedProfile();
        if (prof is null)
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoProfileSelected"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PersistFormFieldsToSelectedProfile();
        ProfileSyncConfig cfg = EnsureSyncConfig(prof);

        try
        {
            _state.SetBusy(true, Loc.T("Sync.Busy.StartingLan"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));

            (ModpackSyncManifest manifest, Dictionary<string, string> fileMap, byte[] orderBytes, _) =
                await Task.Run(() => ModpackSyncService.BuildLocalManifestAsync(
                    prof, cfg, _state.Settings, _state.Db, _state.Cache, progress));

            manifest.Revision = Math.Max(1, manifest.Revision);
            int tcpPort = _state.Settings.LanSyncPort > 0 ? _state.Settings.LanSyncPort : LanSyncProtocol.DefaultTcpPort;
            int udpPort = _state.Settings.LanDiscoveryPort > 0 ? _state.Settings.LanDiscoveryPort : LanSyncProtocol.DefaultUdpPort;

            _lanHostServer = new LanSyncHostServer(tcpPort, manifest, fileMap, orderBytes, _lanPin);
            _lanHostServer.StatsChanged += () => Dispatcher.BeginInvoke(UpdateLanHostUi);
            _lanHostedProfileId = prof.Id;
            _lanBeacon = new LanHostBeaconBroadcaster(udpPort, _lanHostServer.GetPublicInfoForBeacon);

            _state.Store.SaveCache(_state.Cache);
            UpdateLanHostUi();
            _state.Log(Loc.F("Sync.Log.LanStartedFormat", prof.Name, $"{LanEndpointText.Text} (PIN {_lanPin})"));
            _state.NotifyStateChanged();
        }
        catch (Exception ex)
        {
            await StopLanHostAsync();
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private void OnCopyLanEndpointClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(LanEndpointText.Text))
        {
            Clipboard.SetText(LanEndpointText.Text);
        }
    }

    private void OnCopyLanPinClick(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(_lanPin);
    }

    private async void OnRegenerateLanPinClick(object sender, RoutedEventArgs e)
    {
        _lanPin = LanSyncProtocol.GenerateSixDigitPin();
        if (_lanHostServer is not null && !string.IsNullOrWhiteSpace(_lanHostedProfileId))
        {
            ModProfile? prof = _state.Db.Profiles.FirstOrDefault(p => string.Equals(p.Id, _lanHostedProfileId, StringComparison.OrdinalIgnoreCase));
            if (prof is not null)
            {
                (ModpackSyncManifest manifest, Dictionary<string, string> fileMap, byte[] orderBytes, _) =
                    await ModpackSyncService.BuildLocalManifestAsync(prof, EnsureSyncConfig(prof), _state.Settings, _state.Db, _state.Cache);
                _lanHostServer.UpdateSharedSnapshot(manifest, fileMap, orderBytes, _lanPin);
            }
        }

        UpdateLanHostUi();
    }

    private void OnLanPeerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LanPeersGrid.SelectedItem is LanPeerRow row)
        {
            LanTargetEndpointTextBox.Text = row.EndpointDisplay;
        }
    }

    private async void OnLanConnectPreviewClick(object sender, RoutedEventArgs e)
    {
        string endpoint = LanTargetEndpointTextBox.Text.Trim();
        string pin = LanPinInputTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoLanEndpoint"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(pin))
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Sync.Error.NoLanPin"), Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PersistFormFieldsToSelectedProfile();
        var transport = new LanSyncTransport(endpoint, pin);
        await PreviewPullWithTransportAsync(transport, GetSelectedProfile(), endpoint);
    }

    private async void OnLanSyncPullClick(object sender, RoutedEventArgs e)
    {
        string endpoint = LanTargetEndpointTextBox.Text.Trim();
        string pin = LanPinInputTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(pin))
        {
            return;
        }

        var transport = new LanSyncTransport(endpoint, pin);
        var cfg = new ProfileSyncConfig
        {
            Provider = SyncProviderKind.LanPeer,
            Role = SyncRole.Client,
            ApplyModConfigsOnPull = ClientApplyConfigsCheck.IsChecked == true,
            LastLanHostAddress = endpoint
        };
        await ExecutePendingPullAsync(transport, cfg);
    }

    private async Task PreviewPullWithTransportAsync(IModpackSyncTransport transport, ModProfile? preferredTarget, string sourceLabel)
    {
        using CancellationTokenSource cts = BeginTransferScope();
        try
        {
            _state.SetBusy(true, Loc.T("Sync.Busy.CheckingUpdates"));
            var prog = new Progress<string>(msg => _state.SetBusy(true, msg));
            bool applyConfigs = ClientApplyConfigsCheck.IsChecked == true;

            SyncPullPlan plan = await Task.Run(() => ModpackSyncService.BuildPullPlanAsync(
                transport, _state.Settings, _state.Db, _state.Cache, preferredTarget, prog, cts.Token, applyConfigs), cts.Token);

            _pendingPublishPlan = null;
            _pendingPullPlan = plan;
            UpdateVisibilityForRoleAndMode();
            UpdatePreviewGrid();
        }
        catch (OperationCanceledException)
        {
            _state.Log(Loc.T("Sync.Log.Cancelled"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndTransferScope();
            _state.SetBusy(false);
        }
    }

    private async Task ExecutePendingPullAsync(IModpackSyncTransport transport, ProfileSyncConfig clientCfg)
    {
        if (_pendingPullPlan is null)
        {
            return;
        }

        if (!_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
        {
            return;
        }

        SyncPullPlan plan = _pendingPullPlan;
        string confirmMsg = Loc.F(
            "Sync.Dialog.ConfirmPullMsgFormat",
            plan.TargetProfileName,
            plan.DownloadCount,
            FormatHelper.FormatBytes(plan.BytesToDownload),
            plan.ParkToVaultCount);

        if (plan.ModConfigTotalCount > 0)
        {
            confirmMsg += "\n" + (plan.IncludeModConfigs
                ? Loc.F("Sync.Dialog.ConfirmPullConfigsApplyFormat", plan.ModConfigApplyCount, plan.ModConfigTotalCount)
                : Loc.F("Sync.Dialog.ConfirmPullConfigsSkipFormat", plan.ModConfigSkippedCount));
        }

        MessageBoxResult confirm = MessageBox.Show(
            Window.GetWindow(this),
            confirmMsg,
            Loc.T("Sync.Dialog.ConfirmPullTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        using CancellationTokenSource cts = BeginTransferScope();
        try
        {
            ShowTransferProgress(true);
            var prog = new Progress<SyncProgressInfo>(UpdateTransferProgressUi);

            SyncPullResult res = await Task.Run(() => ModpackSyncService.ExecutePullAsync(
                plan, transport, _state.Settings, _state.Db, _state.Cache, clientCfg, prog, cts.Token), cts.Token);

            _state.Store.SaveLibrary(_state.Db);
            _state.Store.SaveCache(_state.Cache);
            _selectedProfileId = res.ProfileId;
            _pendingPullPlan = null;

            string logMsg = Loc.F(
                "Sync.Log.PulledFormat",
                res.ProfileName,
                res.Revision,
                res.DownloadedFileCount,
                res.ParkedToVaultCount);
            _state.Log(logMsg);
            SummaryBannerText.Text = Loc.F(
                "Sync.Banner.PulledFormat",
                res.ProfileName,
                res.Revision,
                FormatHelper.FormatBytes(res.DownloadedBytes),
                res.ParkedToVaultCount);

            _state.NotifyStateChanged();
            RefreshView();
        }
        catch (OperationCanceledException)
        {
            _state.Log(Loc.T("Sync.Log.Cancelled"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Sync.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ShowTransferProgress(false);
            EndTransferScope();
        }
    }

    private void EnsureLanDiscoveryStarted()
    {
        if (_lanDiscovery is not null)
        {
            return;
        }

        try
        {
            int udpPort = _state.Settings.LanDiscoveryPort > 0 ? _state.Settings.LanDiscoveryPort : LanSyncProtocol.DefaultUdpPort;
            _lanDiscovery = new LanPeerDiscoveryListener(udpPort);
            _lanDiscovery.PeersChanged += peers => Dispatcher.BeginInvoke(() =>
            {
                LanPeersGrid.ItemsSource = peers.Select(p => new LanPeerRow { Host = p }).ToList();
            });
            LanPeersGrid.ItemsSource = _lanDiscovery.GetCurrentPeers().Select(p => new LanPeerRow { Host = p }).ToList();
        }
        catch
        {
        }
    }

    private async Task StopLanDiscoveryAsync()
    {
        if (_lanDiscovery is not null)
        {
            try { await _lanDiscovery.DisposeAsync(); } catch { }
            _lanDiscovery = null;
        }
    }

    private async Task StopLanHostAsync()
    {
        if (_lanBeacon is not null)
        {
            try { await _lanBeacon.DisposeAsync(); } catch { }
            _lanBeacon = null;
        }

        if (_lanHostServer is not null)
        {
            try { await _lanHostServer.DisposeAsync(); } catch { }
            _lanHostServer = null;
        }

        _lanHostedProfileId = null;
    }

    private CancellationTokenSource BeginTransferScope()
    {
        CancelActiveTransfer();
        _activeTransferCts = new CancellationTokenSource();
        return _activeTransferCts;
    }

    private void EndTransferScope()
    {
        try { _activeTransferCts?.Dispose(); } catch { }
        _activeTransferCts = null;
    }

    private void CancelActiveTransfer()
    {
        try { _activeTransferCts?.Cancel(); } catch { }
    }

    private void OnCancelSyncClick(object sender, RoutedEventArgs e)
    {
        CancelActiveTransfer();
    }

    private void ShowTransferProgress(bool visible)
    {
        TransferProgressPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            TransferProgressBar.Value = 0;
            TransferProgressText.Text = string.Empty;
        }
    }

    private void UpdateTransferProgressUi(SyncProgressInfo info)
    {
        double pct = info.TotalBytes > 0
            ? Math.Clamp(info.TransferredBytes * 100.0 / info.TotalBytes, 0, 100)
            : (info.TotalFiles > 0 ? Math.Clamp(info.CompletedFiles * 100.0 / info.TotalFiles, 0, 100) : 0);
        TransferProgressBar.Value = pct;
        string speed = info.BytesPerSecond > 0
            ? $"{FormatHelper.FormatBytes((long)info.BytesPerSecond)}/s"
            : "-";
        TransferProgressText.Text = Loc.F(
            "Sync.ProgressFormat",
            info.Stage,
            info.CurrentFile,
            FormatHelper.FormatBytes(info.TransferredBytes),
            FormatHelper.FormatBytes(info.TotalBytes),
            speed);
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep layout clean across narrow/wide window sizes
    }
}
