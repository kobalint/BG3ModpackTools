using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using BG3ModpackTools.App.Helpers;
using BG3ModpackTools.App.Services;
using BG3ModpackTools.App.Views.Dialogs;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;
using Microsoft.Win32;

namespace BG3ModpackTools.App.Views;

public partial class ProfilesView : UserControl
{
    private sealed class ProfileListItem
    {
        public required ModProfile Profile { get; init; }
        public required bool IsActive { get; init; }
        public required string SummaryLine { get; init; }
        public string Name => Profile.Name;
        public Brush ItemBorderBrush => ThemeManager.GetBrush(IsActive ? "BrushGreen" : "BrushBorder");
    }

    private sealed class ModVersionOption
    {
        public required string ModId { get; init; }
        public required string VersionText { get; init; }
        public required ModLocation Location { get; init; }
        public required string Label { get; init; }
    }

    private sealed class ProfileModRow
    {
        public int OrderNumber { get; init; }
        public required string ModId { get; init; }
        public ModEntry? Mod { get; init; }

        public string DisplayName => Mod?.DisplayName ?? Loc.F("Profiles.MissingLibraryModFormat", ModId);
        public string KindLabel => Mod is null ? "-" : FormatHelper.FormatModKind(Mod.Kind);

        public string OverrideLabel => Mod is null
            ? "-"
            : FormatHelper.FormatOverrideLabel(Mod.EffectiveOverrideKind);

        public Brush OverrideBg => Mod is null
            ? ThemeManager.GetBrush("BrushBadgeNeutralBg")
            : FormatHelper.GetOverrideBg(Mod.EffectiveOverrideKind);

        public Brush OverrideFg => Mod is null
            ? ThemeManager.GetBrush("BrushBadgeNeutralFg")
            : FormatHelper.GetOverrideFg(Mod.EffectiveOverrideKind);

        public string OverrideTooltip => Mod is null
            ? Loc.T("Common.Location.Missing")
            : (Mod.OverrideReasons.Count > 0 ? string.Join("\n", Mod.OverrideReasons) : Loc.T("Common.NoBaseGameOverrides"));

        public string VaultActionLabel => Mod?.Location == ModLocation.Vault
            ? Loc.T("Common.ActivateFromVault")
            : Loc.T("Common.ToVault");

        public Visibility VaultActionVisibility => Mod is not null && Mod.Location != ModLocation.Missing
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string LocationLabel => Mod is null ? Loc.T("Common.Location.Missing") : FormatHelper.FormatModLocation(Mod.Location);
        public Brush LocationBg => Mod is null ? ThemeManager.GetBrush("BrushBadgeCrimsonBg") : FormatHelper.GetLocationBg(Mod.Location);
        public Brush LocationFg => Mod is null ? ThemeManager.GetBrush("BrushCrimson") : FormatHelper.GetLocationFg(Mod.Location);

        public string VersionText => Mod?.VersionString ?? "-";
        public List<ModVersionOption> VersionOptions { get; init; } = new();
        public ModVersionOption? SelectedVersionOption { get; set; }
        public bool HasMultipleVersions => VersionOptions.Count > 1;
        public Visibility SingleVersionVisibility => HasMultipleVersions ? Visibility.Collapsed : Visibility.Visible;
        public Visibility MultiVersionVisibility => HasMultipleVersions ? Visibility.Visible : Visibility.Collapsed;
        public string VersionDropdownTooltip => Loc.F("Profiles.VersionSwitch.TooltipFormat", VersionOptions.Count);
        public string SizeText => Mod is null ? "-" : FormatHelper.FormatBytes(Mod.TotalSizeBytes);
        public string FileSummary => Mod is null
            ? ModId
            : (!string.IsNullOrWhiteSpace(Mod.PakFileName)
                ? (Mod.TrackedFiles.Count > 0 ? $"{Mod.PakFileName} (+{Mod.TrackedFiles.Count} files)" : Mod.PakFileName)
                : Loc.F("Common.TrackedFilesCountFormat", Mod.TrackedFiles.Count));
    }

    private const string InternalModReorderDragFormat = "BG3ModpackTools.ProfileModReorder";

    private readonly AppState _state;
    private string? _selectedProfileId;
    private bool _suppressSelectionChanged;
    private bool _suppressVersionSelectionChanged;
    private bool? _lastStackedMode;
    private bool? _lastCompactHeader;
    private double _savedLeftPaneWidth = 280;
    private Point _dragStartPoint;
    private ProfileModRow? _dragSourceRow;
    private bool _deferSingleSelectOnMouseUp;
    private bool _isDraggingRows;
    private DateTime _lastAutoScrollUtc = DateTime.MinValue;

    public ProfilesView(AppState state)
    {
        InitializeComponent();
        _state = state;
        _state.StateChanged += RefreshView;
        ThemeManager.ThemeChanged += _ => RefreshView();
        LocalizationManager.Instance.LanguageChanged += RefreshView;
        RefreshView();
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (width <= 0)
        {
            return;
        }

        bool stacked = width < 820;
        bool compactHeader = (!stacked && width < 980) || width < 660;

        if (_lastStackedMode != stacked)
        {
            _lastStackedMode = stacked;
            if (stacked)
            {
                if (LeftPaneColumn.Width.IsAbsolute && LeftPaneColumn.Width.Value >= 240)
                {
                    _savedLeftPaneWidth = Math.Clamp(LeftPaneColumn.Width.Value, 240, 400);
                }

                ProfilesSubtitleText.Visibility = Visibility.Collapsed;
                ProfilesListBox.MaxHeight = 88;
                ProfileActionsGrid.Columns = 4;
                ProfilesSplitter.Visibility = Visibility.Collapsed;
                LeftPaneColumn.MinWidth = 0;
                LeftPaneColumn.Width = new GridLength(0);
                SplitterColumn.Width = new GridLength(0);

                Grid.SetRow(ProfilesListCard, 0);
                Grid.SetRowSpan(ProfilesListCard, 1);
                Grid.SetColumn(ProfilesListCard, 0);
                Grid.SetColumnSpan(ProfilesListCard, 3);
                ProfilesListCard.Padding = new Thickness(10, 8, 10, 8);
                ProfilesListCard.Margin = new Thickness(0, 0, 0, 8);

                Grid.SetRow(ProfileDetailsGrid, 2);
                Grid.SetRowSpan(ProfileDetailsGrid, 1);
                Grid.SetColumn(ProfileDetailsGrid, 0);
                Grid.SetColumnSpan(ProfileDetailsGrid, 3);
            }
            else
            {
                ProfilesSubtitleText.Visibility = Visibility.Visible;
                ProfilesListBox.ClearValue(MaxHeightProperty);
                ProfileActionsGrid.Columns = 2;
                ProfilesSplitter.Visibility = Visibility.Visible;
                LeftPaneColumn.MinWidth = 240;
                LeftPaneColumn.Width = new GridLength(_savedLeftPaneWidth);
                SplitterColumn.Width = new GridLength(10);

                Grid.SetRow(ProfilesListCard, 0);
                Grid.SetRowSpan(ProfilesListCard, 3);
                Grid.SetColumn(ProfilesListCard, 0);
                Grid.SetColumnSpan(ProfilesListCard, 1);
                ProfilesListCard.Padding = new Thickness(12);
                ProfilesListCard.Margin = new Thickness(0);

                Grid.SetRow(ProfileDetailsGrid, 0);
                Grid.SetRowSpan(ProfileDetailsGrid, 3);
                Grid.SetColumn(ProfileDetailsGrid, 2);
                Grid.SetColumnSpan(ProfileDetailsGrid, 1);
            }
        }

        if (_lastCompactHeader != compactHeader)
        {
            _lastCompactHeader = compactHeader;
            if (compactHeader)
            {
                Grid.SetRow(SwitchProfileButton, 1);
                Grid.SetColumn(SwitchProfileButton, 0);
                Grid.SetColumnSpan(SwitchProfileButton, 2);
                SwitchProfileButton.HorizontalAlignment = HorizontalAlignment.Left;
                SwitchProfileButton.Margin = new Thickness(0, 6, 0, 0);
            }
            else
            {
                Grid.SetRow(SwitchProfileButton, 0);
                Grid.SetColumn(SwitchProfileButton, 1);
                Grid.SetColumnSpan(SwitchProfileButton, 1);
                SwitchProfileButton.HorizontalAlignment = HorizontalAlignment.Right;
                SwitchProfileButton.Margin = new Thickness(8, 0, 0, 0);
            }
        }
    }

    public void RefreshView()
    {
        var modMap = _state.Db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        var items = _state.Db.Profiles
            .OrderByDescending(p => p.Id == _state.Db.ActiveProfileId)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                int ovr = p.ModIds.Count(id => modMap.TryGetValue(id, out ModEntry? m) && m.EffectiveIsOverride);
                int loose = p.ModIds.Count(id => modMap.TryGetValue(id, out ModEntry? m) && m.TrackedFiles.Count > 0);
                return new ProfileListItem
                {
                    Profile = p,
                    IsActive = p.Id == _state.Db.ActiveProfileId,
                    SummaryLine = Loc.F("Profiles.SummaryFormat", p.ModIds.Count, ovr, loose)
                };
            })
            .ToList();

        _suppressSelectionChanged = true;
        ProfilesListBox.ItemsSource = items;

        if (string.IsNullOrWhiteSpace(_selectedProfileId) || items.All(i => i.Profile.Id != _selectedProfileId))
        {
            _selectedProfileId = _state.Db.ActiveProfileId ?? items.FirstOrDefault()?.Profile.Id;
        }

        ProfilesListBox.SelectedItem = items.FirstOrDefault(i => i.Profile.Id == _selectedProfileId);
        _suppressSelectionChanged = false;

        RefreshSelectedProfileDetails(modMap);
        GameBinUiHelper.UpdateBanners(
            _state,
            GameBinRepairBanner,
            GameBinRepairTitle,
            GameBinRepairDesc,
            RepairGameBinButton,
            UnassignedGameBinBanner,
            UnassignedGameBinTitle,
            UnassignedGameBinDesc);
    }

    private void OnRepairGameBinModsClick(object sender, RoutedEventArgs e)
        => GameBinUiHelper.RepairDamagedInteractive(_state, Window.GetWindow(this));

    private void OnMoveUnassignedGameModsToVaultClick(object sender, RoutedEventArgs e)
        => GameBinUiHelper.MoveUnassignedToVaultInteractive(_state, Window.GetWindow(this));

    private void OnAddUnassignedGameModsToProfileClick(object sender, RoutedEventArgs e)
        => GameBinUiHelper.AddUnassignedToProfileInteractive(_state, Window.GetWindow(this));

    private ModProfile? GetSelectedProfile()
    {
        return _state.Db.Profiles.FirstOrDefault(p => p.Id == _selectedProfileId);
    }

    private void RefreshSelectedProfileDetails(Dictionary<string, ModEntry>? modMap = null)
    {
        modMap ??= _state.Db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        ModProfile? profile = GetSelectedProfile();

        bool hasProfile = profile is not null;
        SwitchProfileButton.IsEnabled = hasProfile;
        DuplicateButton.IsEnabled = hasProfile;
        RenameButton.IsEnabled = hasProfile;
        DeleteButton.IsEnabled = hasProfile;
        LinkJsonButton.IsEnabled = hasProfile;
        SyncJsonButton.IsEnabled = hasProfile && !string.IsNullOrWhiteSpace(profile?.LinkedOrderJsonPath);
        ExportToGameButton.IsEnabled = hasProfile;
        ExportJsonButton.IsEnabled = hasProfile;
        ExportArchiveButton.IsEnabled = hasProfile;
        AddModsButton.IsEnabled = hasProfile;
        RemoveModButton.IsEnabled = hasProfile;
        MoveUpButton.IsEnabled = hasProfile;
        MoveDownButton.IsEnabled = hasProfile;
        InspectModButton.IsEnabled = hasProfile;

        if (profile is null)
        {
            SelectedProfileTitle.Text = Loc.T("Profiles.NoProfileSelected");
            SelectedProfileSubtitle.Text = Loc.T("Profiles.NoProfileSubtitle");
            SelectedActivePill.Visibility = Visibility.Collapsed;
            ProfileModsGrid.ItemsSource = null;
            ProfileModsCountText.Text = string.Empty;
            return;
        }

        bool isActive = profile.Id == _state.Db.ActiveProfileId;
        SelectedActivePill.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        SelectedProfileTitle.Text = profile.Name;
        SelectedProfileSubtitle.Text = string.IsNullOrWhiteSpace(profile.LinkedOrderJsonPath)
            ? Loc.F("Profiles.NotLinkedFormat", profile.UpdatedAtUtc.ToLocalTime().ToString("g"))
            : Loc.F("Profiles.LinkedFormat", profile.LinkedOrderJsonPath);

        string query = ProfileSearchBox.Text.Trim();
        var rows = new List<ProfileModRow>();
        for (int i = 0; i < profile.ModIds.Count; i++)
        {
            string modId = profile.ModIds[i];
            modMap.TryGetValue(modId, out ModEntry? mod);

            List<ModVersionOption> versionOptions = BuildVersionOptions(mod);
            ModVersionOption? selectedOption = versionOptions.FirstOrDefault(o =>
                string.Equals(o.ModId, modId, StringComparison.OrdinalIgnoreCase));

            var row = new ProfileModRow
            {
                OrderNumber = i + 1,
                ModId = modId,
                Mod = mod,
                VersionOptions = versionOptions,
                SelectedVersionOption = selectedOption
            };

            if (string.IsNullOrEmpty(query) ||
                row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.FileSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (mod?.Uuid?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                rows.Add(row);
            }
        }

        _suppressVersionSelectionChanged = true;
        try
        {
            ProfileModsGrid.ItemsSource = rows;
        }
        finally
        {
            _suppressVersionSelectionChanged = false;
        }

        ProfileModsCountText.Text = Loc.F("Profiles.CountFormat", rows.Count, profile.ModIds.Count);
    }

    private List<ModVersionOption> BuildVersionOptions(ModEntry? mod)
    {
        if (mod is null)
        {
            return new List<ModVersionOption>();
        }

        List<ModEntry> versions = ModLibraryService.GetAvailableVersionsForMod(mod, _state.Db);
        if (versions.Count <= 1)
        {
            return new List<ModVersionOption>();
        }

        var duplicateVerStrings = versions
            .GroupBy(v => v.VersionString ?? "-", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var options = new List<ModVersionOption>(versions.Count);
        foreach (ModEntry v in versions)
        {
            string verText = v.VersionString ?? "-";
            string locLabel = FormatHelper.FormatModLocation(v.Location);
            string label;
            if (duplicateVerStrings.Contains(verText))
            {
                string shortHash = v.Id.Length > 6 ? v.Id[^6..] : v.Id;
                label = Loc.F("Profiles.VersionSwitch.OptionHashFormat", verText, locLabel, shortHash);
            }
            else
            {
                label = Loc.F("Profiles.VersionSwitch.OptionFormat", verText, locLabel);
            }

            options.Add(new ModVersionOption
            {
                ModId = v.Id,
                VersionText = verText,
                Location = v.Location,
                Label = label
            });
        }

        return options;
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged)
        {
            return;
        }

        if (ProfilesListBox.SelectedItem is ProfileListItem item)
        {
            _selectedProfileId = item.Profile.Id;
            RefreshSelectedProfileDetails();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RefreshSelectedProfileDetails();

    private async void OnCaptureCurrentClick(object sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptDialog(
            Loc.T("Profiles.Capture.Title"),
            Loc.T("Profiles.Capture.Desc"),
            initialValue: Loc.T("Profiles.Capture.DefaultName"),
            checkbox1Text: Loc.T("Profiles.Capture.Opt1"),
            checkbox1Default: true,
            checkbox2Text: Loc.T("Profiles.Capture.Opt2"),
            checkbox2Default: true)
        {
            Owner = Window.GetWindow(this)
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        string profileName = prompt.InputText;
        bool useModSettingsOrder = prompt.OptionChecked;
        bool includeExtras = prompt.Option2Checked;

        try
        {
            _state.SetBusy(true, Loc.T("Profiles.Capture.Busy"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            ModProfile profile = await Task.Run(() => ModLibraryService.CaptureActiveProfileFromModSettingsAsync(
                profileName,
                useModSettingsOrder,
                includeExtras,
                includeExtras,
                _state.Settings,
                _state.Db,
                _state.Cache,
                progress));

            _state.Db.ActiveProfileId = profile.Id;
            _selectedProfileId = profile.Id;
            _state.SaveLibraryAndCache();
            _state.Log(Loc.F("Profiles.Capture.Log", profile.Name, profile.ModIds.Count));
            _state.NotifyStateChanged();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.Capture.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private async void OnImportJsonClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Profiles.ImportJson.DialogTitle"),
            Filter = Loc.T("Profiles.ImportJson.Filter"),
            InitialDirectory = Directory.Exists(_state.Settings.OrdersFolder) ? _state.Settings.OrdersFolder : null
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        string defaultName = Path.GetFileNameWithoutExtension(dlg.FileName);
        if (string.IsNullOrWhiteSpace(defaultName))
        {
            defaultName = Loc.T("Profiles.ImportJson.DefaultName");
        }

        var prompt = new TextPromptDialog(
            Loc.T("Profiles.ImportJson.PromptTitle"),
            Loc.F("Profiles.ImportJson.PromptDesc", Path.GetFileName(dlg.FileName)),
            initialValue: defaultName,
            checkbox1Text: Loc.T("Profiles.ImportJson.Opt1"),
            checkbox1Default: true,
            checkbox2Text: Loc.T("Profiles.ImportJson.Opt2"),
            checkbox2Default: true)
        {
            Owner = Window.GetWindow(this)
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        string jsonPath = dlg.FileName;
        string profileName = prompt.InputText;
        bool includeStandaloneOverrides = prompt.OptionChecked;
        bool includeLooseMods = prompt.Option2Checked;

        try
        {
            _state.SetBusy(true, Loc.T("Profiles.ImportJson.Busy"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            var (profile, missing) = await Task.Run(() => ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
                jsonPath,
                profileName,
                includeStandaloneOverrides,
                includeLooseMods,
                _state.Settings,
                _state.Db,
                _state.Cache,
                progress: progress));

            _selectedProfileId = profile.Id;
            _state.SaveLibraryAndCache();
            _state.Log(Loc.F("Profiles.ImportJson.Log", profile.Name, profile.ModIds.Count, missing.Count));
            _state.NotifyStateChanged();

            if (missing.Count > 0)
            {
                string missingList = string.Join("\n", missing.Take(12)) + (missing.Count > 12 ? "\n..." : "");
                MessageBox.Show(
                    Window.GetWindow(this),
                    Loc.F("Profiles.ImportJson.PartialMsg", profile.Name, profile.ModIds.Count, missing.Count, missingList),
                    Loc.T("Profiles.ImportJson.PartialTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.ImportJson.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private async void OnImportModpackClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Profiles.ImportPack.DialogTitle"),
            Filter = Loc.T("Profiles.ImportPack.Filter"),
            InitialDirectory = !string.IsNullOrWhiteSpace(_state.Settings.LastExportFolder) &&
                               Directory.Exists(_state.Settings.LastExportFolder)
                ? _state.Settings.LastExportFolder
                : null
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        _ = await ImportModpackArchiveAsync(dlg.FileName);
    }

    public async Task<bool> ImportModpackArchiveAsync(string archivePath)
    {
        ModpackImportPlan? plan = null;
        try
        {
            string archiveFileName = Path.GetFileName(archivePath);
            _state.SetBusy(true, Loc.F("Profiles.ImportPack.InspectBusy", archiveFileName));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            plan = await Task.Run(() => ProfileImportService.InspectModpackArchiveAsync(
                archivePath,
                _state.Settings,
                _state.Db,
                progress));
            _state.SetBusy(false);

            if (plan.Items.Count == 0)
            {
                MessageBox.Show(
                    Window.GetWindow(this),
                    Loc.F("Profiles.ImportPack.EmptyMsg", archiveFileName),
                    Loc.T("Profiles.ImportPack.ErrorTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return false;
            }

            var dlg = new ImportModpackDialog(plan, _state.Db)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() != true)
            {
                return false;
            }

            string profileName = dlg.ProfileName;
            bool installActive = dlg.InstallActiveNow;
            bool applyConfigs = dlg.ApplyModConfigs;

            if (installActive && !_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
            {
                _state.Log(Loc.F("Profiles.ImportPack.CancelledBg3Running", plan.SourceName));
                return false;
            }

            _state.SetBusy(true, Loc.F("Profiles.ImportPack.CommitBusy", profileName));
            ModpackImportPlan capturedPlan = plan;
            ModpackImportResult res = await Task.Run(() => ProfileImportService.CommitModpackImportAsync(
                capturedPlan,
                new ModpackImportOptions
                {
                    ProfileName = profileName,
                    InstallActiveNow = installActive,
                    SetAsActiveProfile = installActive,
                    ApplyModConfigs = applyConfigs
                },
                _state.Settings,
                _state.Db,
                _state.Cache,
                progress));

            _state.SaveLibraryAndCache();
            if (res.CreatedProfile is not null)
            {
                _selectedProfileId = res.CreatedProfile.Id;
            }

            _state.Log(Loc.F(
                "Profiles.ImportPack.LogSuccess",
                profileName,
                res.ImportedModCount,
                res.ReusedModCount,
                res.ImportedPakCount,
                res.ImportedDataFileCount,
                res.ImportedGameFileCount,
                res.BackedUpOriginalGameFiles.Count));
            _state.NotifyStateChanged();

            if (res.Errors.Count > 0)
            {
                MessageBox.Show(
                    Window.GetWindow(this),
                    string.Join("\n", res.Errors),
                    Loc.T("Profiles.ImportPack.ErrorTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }

            string successMsg = Loc.F(
                "Profiles.ImportPack.SuccessMsg",
                profileName,
                res.ImportedModCount,
                res.ReusedModCount,
                res.ImportedPakCount,
                res.ImportedDataFileCount,
                res.ImportedGameFileCount,
                res.BackedUpOriginalGameFiles.Count);
            if (res.Warnings.Count > 0)
            {
                successMsg += "\n\n" + string.Join("\n", res.Warnings.Take(8));
            }

            MessageBox.Show(
                Window.GetWindow(this),
                successMsg,
                Loc.T("Profiles.ImportPack.SuccessTitle"),
                MessageBoxButton.OK,
                res.Warnings.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                Loc.T("Profiles.ImportPack.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _state.SetBusy(false);
            if (plan is not null)
            {
                ProfileImportService.CleanupStaging(plan);
            }
        }
    }

    private void OnNewEmptyClick(object sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptDialog(
            Loc.T("Profiles.NewEmpty.Title"),
            Loc.T("Profiles.NewEmpty.Desc"),
            Loc.T("Profiles.NewEmpty.DefaultName"))
        {
            Owner = Window.GetWindow(this)
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var profile = new ModProfile { Name = prompt.InputText };
        _state.Db.Profiles.Add(profile);
        _selectedProfileId = profile.Id;
        _state.SaveLibraryAndCache();
        _state.Log(Loc.F("Profiles.NewEmpty.Log", profile.Name));
        _state.NotifyStateChanged();
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        ModProfile? src = GetSelectedProfile();
        if (src is null)
        {
            return;
        }

        var prompt = new TextPromptDialog(
            Loc.T("Profiles.Duplicate.Title"),
            Loc.F("Profiles.Duplicate.Desc", src.Name),
            Loc.F("Profiles.Duplicate.DefaultName", src.Name))
        {
            Owner = Window.GetWindow(this)
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var copy = new ModProfile
        {
            Name = prompt.InputText,
            Description = src.Description,
            LinkedOrderJsonPath = null,
            ModIds = src.ModIds.ToList()
        };
        _state.Db.Profiles.Add(copy);
        _selectedProfileId = copy.Id;
        _state.SaveLibraryAndCache();
        _state.Log(Loc.F("Profiles.Duplicate.Log", src.Name, copy.Name));
        _state.NotifyStateChanged();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        var prompt = new TextPromptDialog(Loc.T("Profiles.Rename.Title"), Loc.T("Profiles.Rename.Desc"), profile.Name)
        {
            Owner = Window.GetWindow(this)
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        profile.Name = prompt.InputText;
        profile.UpdatedAtUtc = DateTime.UtcNow;
        _state.SaveLibraryAndCache();
        _state.Log(Loc.F("Profiles.Rename.Log", profile.Name));
        _state.NotifyStateChanged();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        if (MessageBox.Show(
                Window.GetWindow(this),
                Loc.F("Profiles.Delete.Msg", profile.Name),
                Loc.T("Profiles.Delete.Title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _state.Db.Profiles.Remove(profile);
        if (_state.Db.ActiveProfileId == profile.Id)
        {
            _state.Db.ActiveProfileId = null;
        }

        _selectedProfileId = _state.Db.Profiles.FirstOrDefault()?.Id;
        _state.SaveLibraryAndCache();
        _state.Log(Loc.F("Profiles.Delete.Log", profile.Name));
        _state.NotifyStateChanged();
    }

    private void OnLinkJsonClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Profiles.LinkJson.Title"),
            Filter = Loc.T("Profiles.ImportJson.Filter"),
            InitialDirectory = Directory.Exists(_state.Settings.OrdersFolder) ? _state.Settings.OrdersFolder : null
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            List<string> existingLinkedCompanions = ModLibraryService.GetLinkedCompanionModIdsForOrderJson(_state.Db, dlg.FileName, profile);
            var seen = new HashSet<string>(profile.ModIds, StringComparer.OrdinalIgnoreCase);
            foreach (string companionId in existingLinkedCompanions)
            {
                if (seen.Add(companionId))
                {
                    profile.ModIds.Add(companionId);
                }
            }

            profile.LinkedOrderJsonPath = dlg.FileName;
            profile.UpdatedAtUtc = DateTime.UtcNow;
            ModLibraryService.LinkCompanionModsToOrderJson(_state.Db, profile.LinkedOrderJsonPath, profile.ModIds);
            ModLibraryService.ReconcileActiveProfileId(_state.Settings, _state.Db, preferredProfileId: profile.Id);
            _state.SaveLibraryAndCache();
            _state.Log(Loc.F("Profiles.LinkJson.Log", profile.Name, Path.GetFileName(dlg.FileName)));
            _state.NotifyStateChanged();
        }
    }

    private async void OnSyncJsonClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null || string.IsNullOrWhiteSpace(profile.LinkedOrderJsonPath) || !File.Exists(profile.LinkedOrderJsonPath))
        {
            MessageBox.Show(Window.GetWindow(this), Loc.T("Profiles.Sync.NotFoundMsg"), Loc.T("Profiles.Sync.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile, writeLinkedJson: false, writeModSettingsLsxIfActive: true))
        {
            return;
        }

        try
        {
            _state.SetBusy(true, Loc.T("Profiles.Sync.Busy"));
            var (_, missing) = await Task.Run(() => ModLibraryService.CreateOrUpdateProfileFromJsonAsync(
                profile.LinkedOrderJsonPath,
                profile.Name,
                includeActiveStandaloneOverrides: false,
                includeActiveLooseMods: false,
                _state.Settings,
                _state.Db,
                _state.Cache,
                existingProfile: profile));

            ModLibraryService.LoadOrderSyncResult? sync = null;
            string? syncError = null;
            if (string.Equals(_state.Db.ActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (!EnsureAllowedToModifyProfileLoadOrder(profile, writeLinkedJson: false, writeModSettingsLsxIfActive: true))
                {
                    syncError = "Baldur's Gate 3 is running; skipped updating modsettings.lsx.";
                }
                else
                {
                    try
                    {
                        sync = ModLibraryService.WriteProfileLoadOrderFiles(
                            profile,
                            _state.Settings,
                            _state.Db,
                            writeLinkedJson: false,
                            writeModSettingsLsxIfActive: true,
                            cache: _state.Cache);
                    }
                    catch (Exception ex)
                    {
                        syncError = ex.Message;
                    }
                }
            }

            _state.SaveLibraryAndCache();
            _state.Log(Loc.F("Profiles.Sync.Log", profile.Name, Path.GetFileName(profile.LinkedOrderJsonPath), profile.ModIds.Count, missing.Count));
            LogSyncResult(sync, syncError);
            _state.NotifyStateChanged();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.Sync.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private void OnExportToGameClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_state.Settings.ModSettingsLsxPath))
        {
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.T("Profiles.ExportToGame.NoLsxPathMsg"),
                Loc.T("Profiles.ExportToGame.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
        {
            return;
        }

        try
        {
            var modById = _state.Db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            bool hasAnyOrderable = profile.ModIds.Any(id =>
                modById.TryGetValue(id, out ModEntry? m) && !ModLibraryService.IsJsonCompanionMod(m));

            bool allowEmpty = false;
            if (!hasAnyOrderable)
            {
                if (MessageBox.Show(
                        Window.GetWindow(this),
                        Loc.T("Profiles.ExportToGame.ConfirmEmptyMsg"),
                        Loc.T("Profiles.ExportToGame.ConfirmEmptyTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }

                allowEmpty = true;
            }

            ModLibraryService.ExportOrderToGameResult res = ModLibraryService.ExportProfileOrderToGame(
                profile,
                _state.Settings,
                _state.Db,
                allowEmptyOrder: allowEmpty,
                cache: _state.Cache);

            if (res.BlockedAllModsInactive)
            {
                MessageBox.Show(
                    Window.GetWindow(this),
                    Loc.F("Profiles.ExportToGame.AllInactiveMsgFormat", profile.Name, res.TotalOrderableCount),
                    Loc.T("Profiles.ExportToGame.AllInactiveTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _state.SaveLibraryAndCache();
            _state.Log(Loc.F("Profiles.ExportToGame.Log", profile.Name, res.ExportedLsxCount, res.SkippedInactiveCount));
            LogSyncResult(res.Sync, null);
            _state.NotifyStateChanged();

            string msg = Loc.F("Profiles.ExportToGame.SuccessMsgFormat", profile.Name, res.ExportedLsxCount);
            if (res.SkippedInactiveCount > 0)
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.SkippedInactiveNoteFormat", res.SkippedInactiveCount);
            }

            if (res.Sync is { Bg3MmLastOrderUpdated: true, Bg3MmLastOrderName: not null })
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.Bg3MmSyncedNoteFormat", res.Sync.Bg3MmLastOrderName);
            }

            if (res.Sync is { RefreshedPakMetadataCount: > 0 })
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.RefreshedPaksNoteFormat", res.Sync.RefreshedPakMetadataCount);
            }

            if (res.Sync is { DeletedModCrashSanityCheck: true })
            {
                msg += "\n" + Loc.T("Profiles.ExportToGame.SanityClearedNote");
            }

            if (res.Sync?.AutoAddedDependencies is { Count: > 0 } autoDeps)
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.AutoDepsNoteFormat", autoDeps.Count, string.Join(", ", autoDeps));
            }

            if (res.Sync?.MissingDependencies is { Count: > 0 } missingDeps)
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.MissingDepsWarnFormat", string.Join(", ", missingDeps));
            }

            if (res.Sync?.ModsSubfolderWarnings is { Count: > 0 } subfolderWarns)
            {
                msg += "\n" + Loc.F("Profiles.ExportToGame.SubfoldersWarnFormat", string.Join(", ", subfolderWarns));
            }

            bool hasWarnings = (res.Sync?.MissingDependencies?.Count ?? 0) > 0 ||
                               (res.Sync?.ModsSubfolderWarnings?.Count ?? 0) > 0;

            MessageBox.Show(
                Window.GetWindow(this),
                msg,
                Loc.T("Profiles.ExportToGame.SuccessTitle"),
                MessageBoxButton.OK,
                hasWarnings ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                Loc.T("Profiles.ExportToGame.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnExportJsonClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = Loc.T("Profiles.ExportJson.DialogTitle"),
            Filter = Loc.T("Profiles.ExportJson.Filter"),
            FileName = $"{profile.Name}.json",
            InitialDirectory = Directory.Exists(_state.Settings.OrdersFolder) ? _state.Settings.OrdersFolder : null
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        if (string.Equals(profile.Id, _state.Db.ActiveProfileId, StringComparison.OrdinalIgnoreCase) ||
            ModLibraryService.IsPathMatchingActiveProfileJson(dlg.FileName, _state.Db))
        {
            if (!_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
            {
                return;
            }
        }

        var modMap = _state.Db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var seenUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = profile.ModIds
            .Select(id => modMap.TryGetValue(id, out ModEntry? m) ? m : null)
            .Where(m => m is not null && !ModLibraryService.IsJsonCompanionMod(m))
            .Cast<ModEntry>()
            .Where(m => seenUuids.Add(m.Uuid!.Trim()))
            .Select(m => new Bg3OrderEntry { Uuid = m.Uuid!.Trim(), Name = m.DisplayName })
            .ToList();

        Bg3LoadOrderService.SaveOrderJson(dlg.FileName, entries);
        if (string.IsNullOrWhiteSpace(profile.LinkedOrderJsonPath))
        {
            profile.LinkedOrderJsonPath = dlg.FileName;
        }

        ModLibraryService.LinkCompanionModsToOrderJson(_state.Db, dlg.FileName, profile.ModIds);
        _state.SaveLibraryAndCache();
        _state.Log(Loc.F("Profiles.ExportJson.Log", profile.Name, entries.Count, dlg.FileName));
        _state.NotifyStateChanged();
        MessageBox.Show(
            Window.GetWindow(this),
            Loc.F("Profiles.ExportJson.CompleteMsg", entries.Count, dlg.FileName),
            Loc.T("Profiles.ExportJson.CompleteTitle"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void OnExportArchiveClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        ProfileExportPreview preview = ProfileExportService.BuildExportPreview(profile, _state.Settings, _state.Db);
        if (!preview.SevenZipAvailable)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.T("Profiles.ExportArchive.No7ZipMsg"),
                Loc.T("Profiles.ExportArchive.No7ZipTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        string defaultFolder = !string.IsNullOrWhiteSpace(_state.Settings.LastExportFolder) &&
                               Directory.Exists(_state.Settings.LastExportFolder)
            ? _state.Settings.LastExportFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string safeName = ProfileExportService.SanitizeFileName(profile.Name);
        string defaultOutputPath = Path.Combine(defaultFolder, $"{safeName}.7z");

        var dlg = new ExportProfileArchiveDialog(preview, defaultOutputPath)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        var options = new ProfileExportOptions
        {
            OutputArchivePath = dlg.OutputArchivePath,
            IncludePaks = dlg.IncludePaks,
            IncludeLooseMods = dlg.IncludeLooseMods,
            IncludeGeneratedFolder = dlg.IncludeGeneratedFolder,
            SelectedGeneratedGroupKeys = dlg.SelectedGeneratedGroupKeys,
            IncludeBinMods = dlg.IncludeBinMods,
            IncludeModConfigs = dlg.IncludeModConfigs,
            SelectedModConfigKeys = dlg.SelectedModConfigKeys,
            IncludeOrderJson = dlg.IncludeOrderJson,
            IncludeManifestAndReadme = dlg.IncludeManifestAndReadme,
            CompressionLevel = dlg.CompressionLevel
        };

        try
        {
            _state.SetBusy(true, Loc.F("Profiles.ExportArchive.Busy", profile.Name));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            ProfileExportResult result = await Task.Run(() => ProfileExportService.ExportProfileTo7zAsync(
                profile,
                options,
                _state.Settings,
                _state.Db,
                progress));

            string? savedDir = Path.GetDirectoryName(result.OutputArchivePath);
            if (!string.IsNullOrWhiteSpace(savedDir))
            {
                _state.Settings.LastExportFolder = savedDir;
                _state.Store.SaveSettings(_state.Settings);
            }

            _state.Log(Loc.F(
                "Profiles.ExportArchive.Log",
                profile.Name,
                result.OutputArchivePath,
                FormatHelper.FormatBytes(result.ArchiveSizeBytes),
                result.ExportedPakCount,
                result.ExportedDataFileCount,
                result.ExportedGameFileCount));

            string yesNoText = result.IncludedOrderJson ? Loc.T("Profiles.ExportArchive.Yes") : Loc.T("Profiles.ExportArchive.No");
            string summary = Loc.F(
                "Profiles.ExportArchive.CompleteMsg",
                profile.Name,
                result.OutputArchivePath,
                FormatHelper.FormatBytes(result.ArchiveSizeBytes),
                result.ExportedPakCount,
                result.ExportedDataFileCount,
                result.ExportedGameFileCount,
                yesNoText);

            if (result.Warnings.Count > 0)
            {
                summary += Loc.T("Profiles.ExportArchive.WarningsHeader") + string.Join("\n", result.Warnings.Take(8));
                if (result.Warnings.Count > 8)
                {
                    summary += "\n...";
                }
            }

            summary += Loc.T("Profiles.ExportArchive.OpenFolderQuestion");

            if (MessageBox.Show(
                    Window.GetWindow(this),
                    summary,
                    Loc.T("Profiles.ExportJson.CompleteTitle"),
                    MessageBoxButton.YesNo,
                    result.Warnings.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{result.OutputArchivePath}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.ExportArchive.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    public async void SwitchToProfile(ModProfile profile)
    {
        if (!_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
        {
            return;
        }

        try
        {
            _state.SetBusy(true, Loc.F("Profiles.Switch.PlanBusy", profile.Name));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            SwitchPlan plan = await Task.Run(() => ProfileSwitchService.BuildSwitchPlanAsync(
                profile,
                _state.Settings,
                _state.Db,
                _state.Cache,
                progress));

            _state.SetBusy(false);

            if (plan.UpgradedMods.Count > 0)
            {
                _state.SaveLibraryAndCache();
                foreach (ProfileModUpgradeRecord u in plan.UpgradedMods)
                {
                    _state.Log(Loc.F(
                        "App.ProfileModUpgradedLog",
                        u.DisplayName,
                        u.ProfileName,
                        u.OldVersion ?? "?",
                        u.NewVersion ?? "?"));
                }
                _state.NotifyStateChanged();
            }

            var preview = new SwitchPreviewDialog(plan)
            {
                Owner = Window.GetWindow(this)
            };

            if (preview.ShowDialog() != true)
            {
                return;
            }

            _state.SetBusy(true, Loc.F("Profiles.Switch.ExecBusy", profile.Name));
            SwitchExecutionResult res = await Task.Run(() => ProfileSwitchService.ExecuteSwitchPlanAsync(
                plan,
                _state.Settings,
                _state.Db,
                _state.Cache,
                _state.Store,
                progress));

            _state.SaveAll();
            _state.NotifyStateChanged();

            if (res.Success)
            {
                _state.Log(Loc.F("Profiles.Switch.LogSuccess", profile.Name, res.MovedToVaultCount, res.ActivatedCount, res.StayedInPlaceCount));
                MessageBox.Show(
                    Window.GetWindow(this),
                    Loc.F("Profiles.Switch.SuccessMsg", profile.Name, res.StayedInPlaceCount, res.MovedToVaultCount, res.ActivatedCount),
                    Loc.T("Profiles.Switch.SuccessTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                string errs = string.Join("; ", res.Errors);
                _state.Log(Loc.F("Profiles.Switch.LogFail", errs));
                MessageBox.Show(
                    Window.GetWindow(this),
                    Loc.F("Profiles.Switch.ErrorMsg", string.Join("\n", res.Errors)),
                    Loc.T("Profiles.Switch.ErrorTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.Switch.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private void OnSwitchToSelectedClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is not null)
        {
            SwitchToProfile(profile);
        }
    }

    private void OnAddModsClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile))
        {
            return;
        }

        var existingSet = new HashSet<string>(profile.ModIds, StringComparer.OrdinalIgnoreCase);
        List<ModEntry> available = _state.Db.Mods.Where(m => !existingSet.Contains(m.Id)).ToList();

        var dlg = new SelectModsDialog(available) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.SelectedModIds.Count == 0)
        {
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile))
        {
            return;
        }

        foreach (string id in dlg.SelectedModIds)
        {
            ModLibraryService.InsertModIntoProfile(profile, id, _state.Db);
        }

        CommitProfileLoadOrderEdit(
            profile,
            restoredSelectionIds: dlg.SelectedModIds,
            logMessage: Loc.F("Profiles.AddMods.Log", dlg.SelectedModIds.Count, profile.Name));
    }

    private void OnRemoveModClick(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        var selectedRows = ProfileModsGrid.SelectedItems.OfType<ProfileModRow>().ToList();
        if (selectedRows.Count == 0 && ProfileModsGrid.SelectedItem is ProfileModRow singleRow)
        {
            selectedRows.Add(singleRow);
        }

        if (selectedRows.Count == 0)
        {
            return;
        }

        var removeSet = new HashSet<string>(selectedRows.Select(r => r.ModId), StringComparer.OrdinalIgnoreCase);
        bool isProfileActive = string.Equals(_state.Db.ActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase);

        bool onlyActiveModsInJson = isProfileActive;
        bool forceWriteModSettingsLsx = isProfileActive;

        if (!EnsureAllowedToModifyProfileLoadOrder(profile, forceWriteModSettingsLsx: forceWriteModSettingsLsx))
        {
            return;
        }

        profile.ModIds.RemoveAll(id => removeSet.Contains(id));
        profile.UpdatedAtUtc = DateTime.UtcNow;

        string removedLabel = selectedRows.Count == 1 ? selectedRows[0].DisplayName : $"{selectedRows.Count} mods";
        CommitProfileLoadOrderEdit(
            profile,
            restoredSelectionIds: null,
            logMessage: Loc.F("Profiles.RemoveMod.Log", removedLabel, profile.Name),
            onlyActiveModsInJson: onlyActiveModsInJson,
            forceWriteModSettingsLsx: forceWriteModSettingsLsx);
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e) => MoveSelectedMods(-1);
    private void OnMoveDownClick(object sender, RoutedEventArgs e) => MoveSelectedMods(1);

    private void MoveSelectedMods(int delta)
    {
        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        var selectedIds = ProfileModsGrid.SelectedItems
            .OfType<ProfileModRow>()
            .Select(r => r.ModId)
            .ToList();
        if (selectedIds.Count == 0 && ProfileModsGrid.SelectedItem is ProfileModRow singleRow)
        {
            selectedIds.Add(singleRow.ModId);
        }

        if (selectedIds.Count == 0)
        {
            return;
        }

        var previewProfile = new ModProfile { Id = profile.Id, Name = profile.Name, ModIds = new List<string>(profile.ModIds) };
        if (!ModLibraryService.MoveProfileModsByDelta(previewProfile, selectedIds, delta))
        {
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile))
        {
            return;
        }

        if (!ModLibraryService.MoveProfileModsByDelta(profile, selectedIds, delta))
        {
            return;
        }

        CommitProfileLoadOrderEdit(
            profile,
            restoredSelectionIds: selectedIds,
            logMessage: Loc.F("Profiles.Reorder.Log", selectedIds.Count, profile.Name));
    }

    private bool EnsureAllowedToModifyProfileLoadOrder(
        ModProfile profile,
        bool writeLinkedJson = true,
        bool writeModSettingsLsxIfActive = true,
        bool forceWriteModSettingsLsx = false)
    {
        if (!ModLibraryService.WouldModifyActiveLoadOrder(
                profile,
                _state.Settings,
                _state.Db,
                writeLinkedJson,
                writeModSettingsLsxIfActive,
                forceWriteModSettingsLsx))
        {
            return true;
        }

        return _state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this));
    }

    private void CommitProfileLoadOrderEdit(
        ModProfile profile,
        IReadOnlyList<string>? restoredSelectionIds,
        string logMessage,
        bool? onlyActiveModsInJson = null,
        bool forceWriteModSettingsLsx = false)
    {
        if (!string.IsNullOrWhiteSpace(profile.LinkedOrderJsonPath))
        {
            ModLibraryService.LinkCompanionModsToOrderJson(_state.Db, profile.LinkedOrderJsonPath, profile.ModIds);
        }

        ModLibraryService.ReconcileActiveProfileId(_state.Settings, _state.Db, preferredProfileId: profile.Id);

        ModLibraryService.LoadOrderSyncResult? sync = null;
        string? syncError = null;
        try
        {
            sync = ModLibraryService.WriteProfileLoadOrderFiles(
                profile,
                _state.Settings,
                _state.Db,
                writeLinkedJson: true,
                writeModSettingsLsxIfActive: true,
                onlyActiveModsInJson: onlyActiveModsInJson,
                forceWriteModSettingsLsx: forceWriteModSettingsLsx,
                cache: _state.Cache);
        }
        catch (Exception ex)
        {
            syncError = ex.Message;
        }

        _state.SaveLibraryAndCache();
        _state.Log(logMessage);
        LogSyncResult(sync, syncError);
        _state.NotifyStateChanged();
        RestoreProfileGridSelection(restoredSelectionIds);
    }

    private void LogSyncResult(ModLibraryService.LoadOrderSyncResult? sync, string? syncError)
    {
        if (!string.IsNullOrWhiteSpace(syncError))
        {
            _state.Log(Loc.F("Profiles.LoadOrderSync.ErrorLog", syncError));
            return;
        }

        if (sync is null)
        {
            return;
        }

        if (sync.JsonWritten && sync.LsxWritten && !string.IsNullOrWhiteSpace(sync.JsonPath))
        {
            _state.Log(Loc.F(
                "Profiles.LoadOrderSync.JsonAndLsxLog",
                Path.GetFileName(sync.JsonPath),
                sync.JsonEntryCount,
                sync.LsxEntryCount));
        }
        else if (sync.JsonWritten && !string.IsNullOrWhiteSpace(sync.JsonPath))
        {
            _state.Log(Loc.F(
                "Profiles.LoadOrderSync.JsonOnlyLog",
                Path.GetFileName(sync.JsonPath),
                sync.JsonEntryCount));
        }
        else if (sync.LsxWritten)
        {
            _state.Log(Loc.F("Profiles.LoadOrderSync.LsxOnlyLog", sync.LsxEntryCount));
        }

        if (sync.RefreshedPakMetadataCount > 0 ||
            sync.DeletedModCrashSanityCheck ||
            (sync.AutoAddedDependencies?.Count ?? 0) > 0)
        {
            _state.Log(Loc.F(
                "Profiles.LoadOrderSync.ExtrasLogFormat",
                sync.RefreshedPakMetadataCount,
                sync.DeletedModCrashSanityCheck,
                sync.AutoAddedDependencies?.Count ?? 0));
        }

        if (sync.ModsSubfolderWarnings is { Count: > 0 } subfolderWarnings)
        {
            _state.Log(Loc.F("Profiles.ExportToGame.SubfoldersWarnFormat", string.Join(", ", subfolderWarnings)));
        }
    }

    private void RestoreProfileGridSelection(IReadOnlyList<string>? modIds)
    {
        if (modIds is null || modIds.Count == 0 || ProfileModsGrid.ItemsSource is not List<ProfileModRow> rows)
        {
            return;
        }

        var idSet = new HashSet<string>(modIds, StringComparer.OrdinalIgnoreCase);
        ProfileModsGrid.SelectedItems.Clear();
        ProfileModRow? firstMatch = null;
        foreach (ProfileModRow row in rows)
        {
            if (idSet.Contains(row.ModId))
            {
                ProfileModsGrid.SelectedItems.Add(row);
                firstMatch ??= row;
            }
        }

        if (firstMatch is not null)
        {
            ProfileModsGrid.ScrollIntoView(firstMatch);
        }
    }

    private void OnProfileGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        if (e.Key == Key.Up)
        {
            e.Handled = true;
            MoveSelectedMods(-1);
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            MoveSelectedMods(1);
        }
    }

    private void OnProfileGridPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragSourceRow = null;
        _deferSingleSelectOnMouseUp = false;
        _isDraggingRows = false;

        if (e.ClickCount >= 2)
        {
            return;
        }

        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (UiVisualHelper.FindVisualParent<ButtonBase>(source) is not null ||
            UiVisualHelper.FindVisualParent<ComboBox>(source) is not null ||
            UiVisualHelper.FindVisualParent<ComboBoxItem>(source) is not null ||
            UiVisualHelper.FindVisualParent<ScrollBar>(source) is not null ||
            UiVisualHelper.FindVisualParent<DataGridColumnHeader>(source) is not null)
        {
            return;
        }

        DataGridRow? rowContainer = UiVisualHelper.FindVisualParent<DataGridRow>(source);
        if (rowContainer?.Item is not ProfileModRow clickedRow)
        {
            return;
        }

        _dragStartPoint = e.GetPosition(ProfileModsGrid);
        _dragSourceRow = clickedRow;

        bool noModifiers = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
        if (noModifiers &&
            ProfileModsGrid.SelectedItems.Count > 1 &&
            ProfileModsGrid.SelectedItems.Contains(clickedRow))
        {
            _deferSingleSelectOnMouseUp = true;
            e.Handled = true;
        }
    }

    private void OnProfileGridPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_deferSingleSelectOnMouseUp && !_isDraggingRows && _dragSourceRow is not null)
        {
            ProfileModsGrid.SelectedItems.Clear();
            ProfileModsGrid.SelectedItem = _dragSourceRow;
        }

        _dragSourceRow = null;
        _deferSingleSelectOnMouseUp = false;
        _isDraggingRows = false;
    }

    private void OnProfileGridPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSourceRow is null || _isDraggingRows)
        {
            return;
        }

        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        Vector diff = e.GetPosition(ProfileModsGrid) - _dragStartPoint;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var selectedSet = ProfileModsGrid.SelectedItems
            .OfType<ProfileModRow>()
            .Select(r => r.ModId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        selectedSet.Add(_dragSourceRow.ModId);

        List<string> draggedIds = profile.ModIds
            .Where(id => selectedSet.Contains(id))
            .ToList();
        if (draggedIds.Count == 0)
        {
            return;
        }

        _isDraggingRows = true;
        try
        {
            var data = new DataObject(InternalModReorderDragFormat, draggedIds);
            DragDrop.DoDragDrop(ProfileModsGrid, data, DragDropEffects.Move);
        }
        finally
        {
            _isDraggingRows = false;
            _dragSourceRow = null;
            _deferSingleSelectOnMouseUp = false;
            HideDropIndicator();
        }
    }

    private void OnProfileGridDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(InternalModReorderDragFormat))
        {
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        ScrollViewer? sv = UiVisualHelper.FindVisualChild<ScrollViewer>(ProfileModsGrid);
        DataGridColumnHeadersPresenter? header = UiVisualHelper.FindVisualChild<DataGridColumnHeadersPresenter>(ProfileModsGrid);
        double headerHeight = header?.ActualHeight ?? 28;
        Point posInGrid = e.GetPosition(ProfileModsGrid);

        if (sv is not null && (DateTime.UtcNow - _lastAutoScrollUtc).TotalMilliseconds >= 55)
        {
            if (posInGrid.Y >= headerHeight && posInGrid.Y < headerHeight + 34 && sv.VerticalOffset > 0)
            {
                sv.LineUp();
                _lastAutoScrollUtc = DateTime.UtcNow;
            }
            else if (posInGrid.Y > ProfileModsGrid.ActualHeight - 34 && posInGrid.Y <= ProfileModsGrid.ActualHeight)
            {
                sv.LineDown();
                _lastAutoScrollUtc = DateTime.UtcNow;
            }
        }

        if (TryResolveDropTarget(e, out _, out _, out double indicatorY))
        {
            DropIndicatorLine.Margin = new Thickness(0, Math.Max(0, indicatorY - 1.25), 0, 0);
            DropIndicatorLine.Visibility = Visibility.Visible;
        }
        else
        {
            HideDropIndicator();
        }
    }

    private void OnProfileGridDragLeave(object sender, DragEventArgs e)
    {
        Point pos = e.GetPosition(ProfileModsGrid);
        if (pos.X < 0 || pos.Y < 0 || pos.X > ProfileModsGrid.ActualWidth || pos.Y > ProfileModsGrid.ActualHeight)
        {
            HideDropIndicator();
        }
    }

    private void OnProfileGridDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(InternalModReorderDragFormat))
        {
            return;
        }

        HideDropIndicator();
        e.Handled = true;

        if (e.Data.GetData(InternalModReorderDragFormat) is not List<string> draggedIds || draggedIds.Count == 0)
        {
            return;
        }

        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        if (!TryResolveDropTarget(e, out ProfileModRow? targetRow, out bool insertAfter, out _) || targetRow is null)
        {
            return;
        }

        if (draggedIds.Contains(targetRow.ModId, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var previewProfile = new ModProfile { Id = profile.Id, Name = profile.Name, ModIds = new List<string>(profile.ModIds) };
        if (!ModLibraryService.ReorderProfileMods(previewProfile, draggedIds, targetRow.ModId, insertAfter))
        {
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile))
        {
            return;
        }

        if (!ModLibraryService.ReorderProfileMods(profile, draggedIds, targetRow.ModId, insertAfter))
        {
            return;
        }

        CommitProfileLoadOrderEdit(
            profile,
            restoredSelectionIds: draggedIds,
            logMessage: Loc.F("Profiles.Reorder.Log", draggedIds.Count, profile.Name));
    }

    private bool TryResolveDropTarget(
        DragEventArgs e,
        out ProfileModRow? targetRow,
        out bool insertAfter,
        out double indicatorY)
    {
        targetRow = null;
        insertAfter = false;
        indicatorY = 0;

        if (ProfileModsGrid.ItemsSource is not List<ProfileModRow> rows || rows.Count == 0)
        {
            return false;
        }

        DataGridColumnHeadersPresenter? header = UiVisualHelper.FindVisualChild<DataGridColumnHeadersPresenter>(ProfileModsGrid);
        double headerBottom = header is not null
            ? header.TranslatePoint(new Point(0, header.ActualHeight), ProfileModsGridContainer).Y
            : 28;
        double maxBottom = Math.Max(headerBottom, ProfileModsGridContainer.ActualHeight - 3);

        Point posInGrid = e.GetPosition(ProfileModsGrid);
        HitTestResult? hit = VisualTreeHelper.HitTest(ProfileModsGrid, posInGrid);
        DataGridRow? hitRow = UiVisualHelper.FindVisualParent<DataGridRow>(hit?.VisualHit);

        if (hitRow?.Item is ProfileModRow row)
        {
            Point rowTopLeft = hitRow.TranslatePoint(new Point(0, 0), ProfileModsGridContainer);
            insertAfter = e.GetPosition(hitRow).Y >= hitRow.ActualHeight / 2.0;
            indicatorY = Math.Clamp(insertAfter ? rowTopLeft.Y + hitRow.ActualHeight : rowTopLeft.Y, headerBottom, maxBottom);
            targetRow = row;
            return true;
        }

        Point posInContainer = e.GetPosition(ProfileModsGridContainer);
        if (posInContainer.Y <= headerBottom)
        {
            targetRow = rows[0];
            insertAfter = false;
            indicatorY = headerBottom;
            return true;
        }

        targetRow = rows[^1];
        insertAfter = true;
        if (ProfileModsGrid.ItemContainerGenerator.ContainerFromItem(targetRow) is DataGridRow lastRowContainer)
        {
            double lastBottom = lastRowContainer.TranslatePoint(new Point(0, lastRowContainer.ActualHeight), ProfileModsGridContainer).Y;
            indicatorY = Math.Clamp(lastBottom, headerBottom, maxBottom);
        }
        else
        {
            indicatorY = maxBottom;
        }

        return true;
    }

    private void HideDropIndicator()
    {
        DropIndicatorLine.Visibility = Visibility.Collapsed;
    }

    private void OnProfileGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        UiVisualHelper.SelectRowOnRightClick(ProfileModsGrid, e);
    }

    private List<ProfileModRow> GetOrderedSelectedProfileRows(ModProfile? profile)
    {
        var selected = ProfileModsGrid.SelectedItems.OfType<ProfileModRow>().ToList();
        if (selected.Count == 0 && ProfileModsGrid.SelectedItem is ProfileModRow singleRow)
        {
            selected.Add(singleRow);
        }

        if (profile is null || selected.Count <= 1)
        {
            return selected;
        }

        var selectedIds = selected
            .Select(r => r.ModId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (ProfileModsGrid.ItemsSource is List<ProfileModRow> allRows)
        {
            return allRows
                .Where(r => selectedIds.Contains(r.ModId))
                .ToList();
        }

        return selected.OrderBy(r => r.OrderNumber).ToList();
    }

    private void OnProfileContextMenuOpened(object sender, RoutedEventArgs e)
    {
        ModProfile? profile = GetSelectedProfile();
        List<ProfileModRow> selectedRows = GetOrderedSelectedProfileRows(profile);
        bool canMove = profile is not null && selectedRows.Count > 0 && profile.ModIds.Count > 1;

        SendToPositionMenuItem.IsEnabled = canMove;
        if (!canMove)
        {
            SendToPositionBox.Text = string.Empty;
            SendToPositionBox.ToolTip = null;
            return;
        }

        SendToPositionBox.Text = selectedRows[0].OrderNumber.ToString();
        SendToPositionBox.ToolTip = Loc.F("Profiles.Menu.SendToPositionTooltipFormat", profile!.ModIds.Count);
    }

    private void OnSendToPositionPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(c => !char.IsDigit(c));
    }

    private void OnSendToPositionPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.Text))
        {
            e.CancelCommand();
            return;
        }

        string text = (e.DataObject.GetData(DataFormats.Text) as string ?? string.Empty).Trim();
        if (text.Length == 0 || text.Any(c => !char.IsDigit(c)))
        {
            e.CancelCommand();
        }
    }

    private void OnSendToPositionMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!SendToPositionBox.IsKeyboardFocusWithin)
        {
            SendToPositionBox.Focus();
            SendToPositionBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnSendToPositionGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SendToPositionBox.SelectAll();
    }

    private void OnSendToPositionPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            ApplySendToPosition();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseProfileContextMenu();
        }
        else if (e.Key is Key.Space or Key.Up or Key.Down)
        {
            e.Handled = true;
        }
    }

    private void OnSendToPositionApplyClick(object sender, RoutedEventArgs e)
    {
        ApplySendToPosition();
    }

    private void CloseProfileContextMenu()
    {
        if (ProfileModsGrid.ContextMenu is { } menu)
        {
            menu.IsOpen = false;
        }
    }

    private void ApplySendToPosition()
    {
        if (!int.TryParse(SendToPositionBox.Text.Trim(), out int targetPos))
        {
            SendToPositionBox.Focus();
            SendToPositionBox.SelectAll();
            return;
        }

        CloseProfileContextMenu();

        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        List<string> selectedIds = GetOrderedSelectedProfileRows(profile)
            .Select(r => r.ModId)
            .ToList();
        if (selectedIds.Count == 0)
        {
            return;
        }

        var previewProfile = new ModProfile { Id = profile.Id, Name = profile.Name, ModIds = new List<string>(profile.ModIds) };
        if (!ModLibraryService.MoveProfileModsToPosition(previewProfile, selectedIds, targetPos))
        {
            return;
        }

        if (!EnsureAllowedToModifyProfileLoadOrder(profile))
        {
            return;
        }

        if (!ModLibraryService.MoveProfileModsToPosition(profile, selectedIds, targetPos))
        {
            return;
        }

        int actualPos = profile.ModIds.FindIndex(id => string.Equals(id, selectedIds[0], StringComparison.OrdinalIgnoreCase)) + 1;
        CommitProfileLoadOrderEdit(
            profile,
            restoredSelectionIds: selectedIds,
            logMessage: Loc.F("Profiles.MoveToPosition.Log", selectedIds.Count, actualPos, profile.Name));
    }

    private void OnOpenModLocationClick(object sender, RoutedEventArgs e)
    {
        if (ProfileModsGrid.SelectedItem is not ProfileModRow row)
        {
            return;
        }

        if (row.Mod is null ||
            !ModLibraryService.TryResolveModDiskPath(row.Mod, _state.Settings, out string? fullPath) ||
            !UiVisualHelper.OpenPathInExplorer(fullPath))
        {
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.F("Profiles.Menu.OpenExplorerMissingMsg", row.DisplayName),
                Loc.T("Profiles.Menu.OpenExplorerMissingTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void OnRowVersionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVersionSelectionChanged)
        {
            return;
        }

        if (sender is not ComboBox combo || !combo.IsLoaded || e.RemovedItems.Count == 0)
        {
            return;
        }

        if (combo.DataContext is not ProfileModRow row || combo.SelectedItem is not ModVersionOption chosen)
        {
            return;
        }

        if (string.Equals(chosen.ModId, row.ModId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ModProfile? profile = GetSelectedProfile();
        if (profile is null)
        {
            return;
        }

        ModVersionOption? previousOption = row.VersionOptions.FirstOrDefault(o =>
            string.Equals(o.ModId, row.ModId, StringComparison.OrdinalIgnoreCase));

        bool isActiveProfile = string.Equals(_state.Db.ActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase);
        bool allowed = isActiveProfile
            ? _state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this))
            : EnsureAllowedToModifyProfileLoadOrder(profile, writeLinkedJson: true, writeModSettingsLsxIfActive: false);
        if (!allowed)
        {
            RevertComboSelection(combo, row, previousOption);
            return;
        }

        try
        {
            ModLibraryService.ProfileModVersionSwitchResult res = ModLibraryService.SwitchProfileModVersion(
                profile,
                row.ModId,
                chosen.ModId,
                _state.Settings,
                _state.Db);

            if (!res.Changed)
            {
                return;
            }

            _state.SaveLibraryAndCache();
            _state.Log(Loc.F(
                "Profiles.VersionSwitch.Log",
                res.NewMod.DisplayName,
                res.OldMod.VersionString ?? "-",
                res.NewMod.VersionString ?? "-",
                profile.Name));
            LogSyncResult(res.LoadOrderSync, null);
            _state.NotifyStateChanged();
            RestoreProfileGridSelection(new[] { chosen.ModId });
        }
        catch (Exception ex)
        {
            RevertComboSelection(combo, row, previousOption);
            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                Loc.T("Profiles.VersionSwitch.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void RevertComboSelection(ComboBox combo, ProfileModRow row, ModVersionOption? previousOption)
    {
        _suppressVersionSelectionChanged = true;
        try
        {
            row.SelectedVersionOption = previousOption;
            combo.SelectedItem = previousOption;
        }
        finally
        {
            _suppressVersionSelectionChanged = false;
        }
    }

    private void OnInspectModClick(object sender, RoutedEventArgs e)
    {
        if (!UiVisualHelper.IsDoubleClickOnDataGridRow(e))
        {
            return;
        }

        if (ProfileModsGrid.SelectedItem is not ProfileModRow row || row.Mod is null)
        {
            return;
        }

        var dlg = new PakInspectorDialog(row.Mod, _state.Settings) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    private void OnRowVaultActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not ProfileModRow row || row.Mod is null)
        {
            return;
        }

        if (!_state.EnsureGameClosedBeforeFileOps(Window.GetWindow(this)))
        {
            return;
        }

        try
        {
            ModEntry mod = row.Mod;
            ModProfile? profile = GetSelectedProfile();
            bool movedOrActivated = false;
            bool activated = false;
            string? actionLog = null;

            if (mod.Location == ModLocation.Vault)
            {
                if (!string.IsNullOrWhiteSpace(mod.PakFileName) &&
                    File.Exists(ModLibraryService.GetActivePakPath(_state.Settings, mod)))
                {
                    MessageBox.Show(
                        Window.GetWindow(this),
                        Loc.F("Profiles.VaultMove.CollisionMsg", mod.DisplayName, mod.PakFileName),
                        Loc.T("Profiles.VaultMove.CollisionTitle"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                ModLibraryService.ActivateModFromVault(mod, _state.Settings, _state.Db);
                actionLog = Loc.F("Profiles.VaultMove.ActivatedLog", mod.DisplayName);
                movedOrActivated = true;
                activated = true;
            }
            else if (mod.Location is ModLocation.Active or ModLocation.Partial)
            {
                ModLibraryService.MoveModToVault(mod, _state.Settings, _state.Db);
                actionLog = Loc.F("Profiles.VaultMove.MovedLog", mod.DisplayName);
                movedOrActivated = true;
            }

            if (!movedOrActivated)
            {
                return;
            }

            if (activated && profile is not null)
            {
                ModLibraryService.ReconcileActiveProfileId(_state.Settings, _state.Db, preferredProfileId: profile.Id);
            }

            ModLibraryService.LoadOrderSyncResult? sync = null;
            string? syncError = null;
            if (profile is not null)
            {
                bool isProfileActive = string.Equals(_state.Db.ActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase);
                try
                {
                    sync = ModLibraryService.WriteProfileLoadOrderFiles(
                        profile,
                        _state.Settings,
                        _state.Db,
                        writeLinkedJson: true,
                        writeModSettingsLsxIfActive: isProfileActive,
                        onlyActiveModsInJson: isProfileActive,
                        forceWriteModSettingsLsx: isProfileActive,
                        cache: _state.Cache);
                }
                catch (Exception ex)
                {
                    syncError = ex.Message;
                }
            }

            _state.SaveLibraryAndCache();
            if (!string.IsNullOrWhiteSpace(actionLog))
            {
                _state.Log(actionLog);
            }

            LogSyncResult(sync, syncError);
            _state.NotifyStateChanged();
            RestoreProfileGridSelection(new[] { mod.Id });
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Profiles.VaultMove.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
