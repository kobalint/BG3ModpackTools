using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BG3ModpackTools.App.Helpers;
using BG3ModpackTools.App.Services;
using BG3ModpackTools.App.Views.Dialogs;
using BG3ModpackTools.Core.Lspk;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;
using Microsoft.Win32;

namespace BG3ModpackTools.App.Views;

public partial class MultiplayerVerifyView : UserControl
{
    private sealed class ModRowView
    {
        public VerifiedModRecord? LocalMod { get; init; }
        public ModComparisonItem? Diff { get; init; }
        public bool IsDuplicateUuid { get; init; }

        public required string StatusLabel { get; init; }
        public required Brush StatusBg { get; init; }
        public required Brush StatusFg { get; init; }
        public required string OrderDisplay { get; init; }
        public required string DisplayName { get; init; }
        public required string PakFileDisplay { get; init; }
        public required string VersionDisplay { get; init; }
        public required string SizeDisplay { get; init; }
        public required string LocalShaShort { get; init; }
        public required string LocalShaFull { get; init; }
        public required string RemoteShaShort { get; init; }
        public required string RemoteShaFull { get; init; }
        public required OverrideKind EffectiveOverrideKind { get; init; }
        public string OverrideLabel => FormatHelper.FormatOverrideLabel(EffectiveOverrideKind);
        public Brush OverrideBg => FormatHelper.GetOverrideBg(EffectiveOverrideKind);
        public Brush OverrideFg => FormatHelper.GetOverrideFg(EffectiveOverrideKind);
        public required string Notes { get; init; }
        public bool IsIssue { get; init; }
        public bool IsWarnOrOverride { get; init; }
        public bool IsOkOrMatch { get; init; }
        public string? LocalFileName { get; init; }
        public string? Uuid { get; init; }
    }

    private sealed class FindingRowView
    {
        public required GameFolderFinding Finding { get; init; }
        public VerifySeverity Severity => Finding.Severity;
        public string Category => Finding.Category;
        public string RelativePath => Finding.RelativePath;
        public string Title => Finding.Title;
        public string Details => Finding.Details;
        public string? FullPath => Finding.FullPath;

        public string FilesSizeDisplay => Finding.FileCount > 0 || Finding.TotalSizeBytes > 0
            ? $"{Finding.FileCount} ({FormatHelper.FormatBytes(Finding.TotalSizeBytes)})"
            : "-";

        public string SeverityLabel => Finding.Severity switch
        {
            VerifySeverity.Critical => Loc.T("Verify.Severity.Critical"),
            VerifySeverity.Warning => Loc.T("Verify.Severity.Warning"),
            VerifySeverity.Info => Loc.T("Verify.Severity.Info"),
            _ => Loc.T("Verify.Severity.Ok")
        };

        public Brush SeverityBg => GetSeverityBg(Finding.Severity);
        public Brush SeverityFg => GetSeverityFg(Finding.Severity);
    }

    private sealed class SystemCheckRowView
    {
        public required SystemComparisonItem Item { get; init; }
        public string Label => Item.Label;
        public string LocalValue => Item.LocalValue;
        public string RemoteValue => Item.RemoteValue;
        public string Notes => Item.Notes;
        public bool IsMatch => Item.IsMatch;
        public VerifySeverity Severity => Item.Severity;

        public string StatusLabel => Item.IsMatch
            ? Loc.T("Verify.Status.Match")
            : (Item.Severity == VerifySeverity.Critical ? Loc.T("Verify.Severity.Critical") : Loc.T("Verify.Severity.Warning"));

        public Brush SeverityBg => GetSeverityBg(Item.Severity);
        public Brush SeverityFg => GetSeverityFg(Item.Severity);
    }

    private readonly AppState _state;
    private VerificationSnapshot? _localSnapshot;
    private VerificationSnapshot? _remoteSnapshot;
    private SnapshotComparisonReport? _comparison;
    private List<ModRowView> _allModRows = new();
    private List<FindingRowView> _allFindingRows = new();
    private List<SystemCheckRowView> _allSystemRows = new();

    public MultiplayerVerifyView(AppState state)
    {
        InitializeComponent();
        _state = state;
        _state.StateChanged += OnStateChanged;
        ThemeManager.ThemeChanged += _ => RefreshPresentation();
        LocalizationManager.Instance.LanguageChanged += RefreshPresentation;
        RefreshPresentation();
    }

    private void OnStateChanged()
    {
        RefreshPresentation();
    }

    public async Task CompareExternalSnapshotFileAsync(string snapshotPath)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath) || !File.Exists(snapshotPath))
        {
            return;
        }

        try
        {
            VerificationSnapshot remote = await Task.Run(() => MultiplayerVerifyService.LoadSnapshotJson(snapshotPath));
            if (_localSnapshot is null)
            {
                await RunFullModsScanAsync(includeGameFolderAudit: true);
            }

            if (_localSnapshot is not null)
            {
                _remoteSnapshot = remote;
                _comparison = MultiplayerVerifyService.CompareSnapshots(_localSnapshot, _remoteSnapshot);
                UpdateStateCounters();
                _state.Log(Loc.F(
                    "Verify.Log.ComparedSnapshot",
                    remote.MachineName,
                    Path.GetFileName(snapshotPath),
                    _comparison.HashMismatchCount,
                    _comparison.OrderOrActiveMismatchCount,
                    _comparison.LocalOnlyCount,
                    _comparison.RemoteOnlyCount));
                RefreshPresentation();
                bool hasPatchMismatch = _comparison.LocalExtraPatchPaks.Count > 0 ||
                                        _comparison.RemoteExtraPatchPaks.Count > 0 ||
                                        _comparison.DifferentContentPatchPaks.Count > 0;
                int totalModDiffs = _comparison.HashMismatchCount +
                                    _comparison.OrderOrActiveMismatchCount +
                                    _comparison.LocalOnlyCount +
                                    _comparison.RemoteOnlyCount;
                bool hasCriticalSystemOnly = totalModDiffs == 0 &&
                                             _comparison.SystemChecks.Any(c => !c.IsMatch && c.Severity == VerifySeverity.Critical);

                if (hasPatchMismatch || hasCriticalSystemOnly)
                {
                    SubViewModsRadio.IsChecked = false;
                    SubViewCompareRadio.IsChecked = true;
                }
                else
                {
                    SubViewCompareRadio.IsChecked = false;
                    SubViewModsRadio.IsChecked = true;
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Verify.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnScanModsClick(object sender, RoutedEventArgs e)
    {
        await RunFullModsScanAsync(includeGameFolderAudit: true);
    }

    private async void OnVerifyGameFolderClick(object sender, RoutedEventArgs e)
    {
        await RunGameFolderVerifyOnlyAsync();
    }

    private async Task RunFullModsScanAsync(bool includeGameFolderAudit)
    {
        bool forceRehash = ForceRehashCheck.IsChecked == true;
        bool hashPatches = HashPatchPaksCheck.IsChecked == true;

        try
        {
            _state.SetBusy(true, Loc.T("Verify.Busy.ScanMods"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            VerificationSnapshot snapshot = await Task.Run(() => MultiplayerVerifyService.ScanAsync(
                _state.Settings,
                _state.Cache,
                forceRehashMods: forceRehash,
                includeGameFolderAudit: includeGameFolderAudit,
                hashPatchPaks: hashPatches,
                progress: progress));

            _localSnapshot = snapshot;
            _state.LatestVerification = snapshot;
            _state.Store.SaveCache(_state.Cache);

            if (_remoteSnapshot is not null)
            {
                _comparison = MultiplayerVerifyService.CompareSnapshots(_localSnapshot, _remoteSnapshot);
            }

            UpdateStateCounters();
            _state.Log(Loc.F(
                "Verify.Log.ScanComplete",
                snapshot.Mods.Count,
                MultiplayerVerifyService.ShortHash(snapshot.ModsFolderFingerprint),
                snapshot.GameFolderCriticalCount,
                snapshot.GameFolderWarningCount));
            _state.NotifyStateChanged();

            if (includeGameFolderAudit &&
                _comparison is null &&
                snapshot.GameFolderFindings.Any(f =>
                    string.Equals(f.Category, MultiplayerVerifyService.OrphanedPatchPakCategory, StringComparison.OrdinalIgnoreCase) &&
                    f.Severity == VerifySeverity.Critical))
            {
                SubViewGameRadio.IsChecked = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Verify.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private async Task RunGameFolderVerifyOnlyAsync()
    {
        bool hashPatches = HashPatchPaksCheck.IsChecked == true;
        try
        {
            _state.SetBusy(true, Loc.T("Verify.Busy.GameFolder"));
            var progress = new Progress<string>(msg => _state.SetBusy(true, msg));
            VerificationSnapshot? existing = _localSnapshot;
            VerificationSnapshot snapshot = await Task.Run(() => MultiplayerVerifyService.ScanGameFolderOnlyAsync(
                _state.Settings,
                hashPatchPaks: hashPatches,
                existingSnapshot: existing,
                progress: progress));

            _localSnapshot = snapshot;
            _state.LatestVerification = snapshot;

            if (_remoteSnapshot is not null && !string.IsNullOrWhiteSpace(_localSnapshot.ModsFolderFingerprint))
            {
                _comparison = MultiplayerVerifyService.CompareSnapshots(_localSnapshot, _remoteSnapshot);
            }

            UpdateStateCounters();
            _state.Log(Loc.F(
                "Verify.Log.GameFolderComplete",
                snapshot.GameFolderCriticalCount,
                snapshot.GameFolderWarningCount,
                snapshot.GameFolderFindings.Count));
            _state.NotifyStateChanged();
            SubViewGameRadio.IsChecked = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Verify.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private async void OnExportSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_localSnapshot is null || string.IsNullOrWhiteSpace(_localSnapshot.ModsFolderFingerprint))
        {
            await RunFullModsScanAsync(includeGameFolderAudit: true);
        }

        if (_localSnapshot is null)
        {
            return;
        }

        string safeMachine = ProfileExportService.SanitizeFileName(_localSnapshot.MachineName);
        var dlg = new SaveFileDialog
        {
            Title = Loc.T("Verify.Dialog.ExportTitle"),
            Filter = Loc.T("Verify.Dialog.ExportFilter"),
            FileName = $"BG3Verify_{safeMachine}_{DateTime.Now:yyyyMMdd_HHmm}.json",
            InitialDirectory = !string.IsNullOrWhiteSpace(_state.Settings.LastExportFolder) && Directory.Exists(_state.Settings.LastExportFolder)
                ? _state.Settings.LastExportFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            MultiplayerVerifyService.SaveSnapshotJson(dlg.FileName, _localSnapshot);
            _state.Log(Loc.F("Verify.Log.ExportedSnapshot", dlg.FileName));
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.F(
                    "Verify.Dialog.ExportSuccessMsg",
                    _localSnapshot.Mods.Count,
                    MultiplayerVerifyService.ShortHash(_localSnapshot.ModsFolderFingerprint),
                    dlg.FileName),
                Loc.T("Verify.Dialog.ExportTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, Loc.T("Verify.Dialog.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnCompareSnapshotClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Verify.Dialog.CompareTitle"),
            Filter = Loc.T("Verify.Dialog.CompareFilter"),
            InitialDirectory = !string.IsNullOrWhiteSpace(_state.Settings.LastExportFolder) && Directory.Exists(_state.Settings.LastExportFolder)
                ? _state.Settings.LastExportFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };

        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        await CompareExternalSnapshotFileAsync(dlg.FileName);
    }

    private void OnClearComparisonClick(object sender, RoutedEventArgs e)
    {
        _remoteSnapshot = null;
        _comparison = null;
        if (SubViewCompareRadio.IsChecked == true)
        {
            SubViewModsRadio.IsChecked = true;
        }

        UpdateStateCounters();
        _state.Log(Loc.T("Verify.Log.ClearedComparison"));
        _state.NotifyStateChanged();
    }

    private async void OnQuarantineOrphanPatchClick(object sender, RoutedEventArgs e)
    {
        List<string> paths = MultiplayerVerifyService.GetQuarantinableLocalPatchPakPaths(
            _state.Settings,
            _localSnapshot,
            _comparison);
        if (paths.Count == 0)
        {
            return;
        }

        string fileLines = string.Join(
            Environment.NewLine,
            paths.Select(p => $"• {Path.GetFileName(p)} ({MultiplayerVerifyService.FormatBytes(new FileInfo(p).Length)})"));
        string backupPreview = MultiplayerVerifyService.GetOrphanedPatchBackupRoot(_state.Settings);

        MessageBoxResult confirm = MessageBox.Show(
            Window.GetWindow(this),
            Loc.F("Verify.Dialog.QuarantinePatchConfirmFormat", fileLines, backupPreview),
            Loc.T("Verify.Dialog.QuarantinePatchTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _state.SetBusy(true, Loc.T("Verify.Busy.QuarantinePatchPaks"));
            string backupFolder = await Task.Run(() =>
                MultiplayerVerifyService.QuarantinePatchPaksToBackup(_state.Settings, paths));

            _state.SetBusy(false);
            _state.Log(Loc.F("Verify.Log.QuarantinedPatchPaks", paths.Count, backupFolder));
            MessageBox.Show(
                Window.GetWindow(this),
                Loc.F("Verify.Dialog.QuarantinePatchDoneFormat", paths.Count, backupFolder),
                Loc.T("Verify.Dialog.QuarantinePatchTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            await RunFullModsScanAsync(includeGameFolderAudit: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                Loc.T("Verify.Dialog.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        if (_localSnapshot is null)
        {
            return;
        }

        string report = MultiplayerVerifyService.BuildClipboardReport(_localSnapshot, _comparison);
        Clipboard.SetText(report);
        _state.Log(Loc.T("Verify.Log.CopiedReport"));
    }

    private void UpdateStateCounters()
    {
        int totalCrit = _localSnapshot?.GameFolderCriticalCount ?? 0;
        if (_comparison is not null)
        {
            totalCrit += _comparison.HashMismatchCount +
                         _comparison.OrderOrActiveMismatchCount +
                         _comparison.LocalOnlyCount +
                         _comparison.RemoteOnlyCount +
                         _comparison.SystemChecks.Count(c =>
                             !c.IsMatch &&
                             c.Severity == VerifySeverity.Critical &&
                             !string.Equals(c.Label, "Game Folder (GustavX Audit)", StringComparison.OrdinalIgnoreCase));
        }

        _state.LatestVerifyCriticalCount = totalCrit;
    }

    public void RefreshPresentation()
    {
        VerificationSnapshot? snap = _localSnapshot;
        SnapshotComparisonReport? cmp = _comparison;

        ExportSnapshotButton.IsEnabled = snap is not null && snap.Mods.Count > 0;
        CopyReportButton.IsEnabled = snap is not null;
        ClearComparisonButton.Visibility = cmp is not null ? Visibility.Visible : Visibility.Collapsed;
        SubViewCompareRadio.Visibility = cmp is not null ? Visibility.Visible : Visibility.Collapsed;
        RemoteShaColumn.Visibility = cmp is not null ? Visibility.Visible : Visibility.Collapsed;

        if (snap is null)
        {
            ModsFingerprintPill.Text = Loc.T("Verify.Pill.NotScanned");
            OrderFingerprintPill.Text = string.Empty;
            KpiModsCount.Text = "0";
            KpiActiveCount.Text = "0";
            KpiFingerprint.Text = "-";
            KpiFourthHeader.Text = Loc.T("Verify.Kpi.OverridesDupes");
            KpiFourthValue.Text = "-";
            KpiGameFolder.Text = Loc.T("Verify.GameFolderNotScanned");
            KpiGameSe.Text = FormatQuickSeSummary(snap);

            SubViewModsRadio.Content = Loc.F("Verify.View.Mods", 0);
            SubViewGameRadio.Content = Loc.F("Verify.View.GameFolder", 0);
            SubViewCompareRadio.Content = Loc.F("Verify.View.CompareSummary", 0);
            SummaryBannerText.Text = Loc.T("Verify.Banner.NotScanned");

            _allModRows = new();
            _allFindingRows = new();
            _allSystemRows = new();
            UpdateOrphanPatchAlertBanner(null, null);
            GameBinUiHelper.UpdateBanners(
                _state,
                GameBinRepairBanner,
                GameBinRepairTitle,
                GameBinRepairDesc,
                RepairGameBinButton);
            ApplyFiltersAndSubView();
            return;
        }

        ModsFingerprintPill.Text = Loc.F("Verify.Pill.ModsFingerprintFormat", MultiplayerVerifyService.ShortHash(snap.ModsFolderFingerprint));
        OrderFingerprintPill.Text = Loc.F("Verify.Pill.OrderFingerprintFormat", MultiplayerVerifyService.ShortHash(snap.ActiveLoadOrderFingerprint));

        KpiModsCount.Text = snap.Mods.Count.ToString();
        KpiActiveCount.Text = snap.ActiveModSettingsOrder.Count.ToString();
        KpiFingerprint.Text = string.IsNullOrWhiteSpace(snap.ModsFolderFingerprint)
            ? "-"
            : MultiplayerVerifyService.ShortHash(snap.ModsFolderFingerprint);

        int dupUuidCount = snap.Mods
            .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
            .GroupBy(m => m.Uuid!, StringComparer.OrdinalIgnoreCase)
            .Count(g => g.Count() > 1);
        int ovrCount = snap.Mods.Count(m => m.OverrideKind != OverrideKind.None);

        if (cmp is not null)
        {
            KpiFourthHeader.Text = Loc.T("Verify.Kpi.CompareDiffs");
            int otherDiff = cmp.OrderOrActiveMismatchCount + cmp.LocalOnlyCount + cmp.RemoteOnlyCount;
            KpiFourthValue.Text = Loc.F("Verify.CompareKpiFormat", cmp.HashMismatchCount, otherDiff);
        }
        else
        {
            KpiFourthHeader.Text = Loc.T("Verify.Kpi.OverridesDupes");
            KpiFourthValue.Text = Loc.F("Verify.OverridesDupesFormat", ovrCount, dupUuidCount);
        }

        KpiGameFolder.Text = !snap.GameFolderScanned
            ? Loc.T("Verify.GameFolderNotScanned")
            : (snap.GameFolderCriticalCount == 0 && snap.GameFolderWarningCount == 0
                ? Loc.T("Verify.GameFolderClean")
                : Loc.F("Verify.GameFolderIssuesFormat", snap.GameFolderCriticalCount, snap.GameFolderWarningCount));

        KpiGameSe.Text = FormatQuickSeSummary(snap);

        SubViewModsRadio.Content = Loc.F("Verify.View.Mods", cmp is not null ? cmp.ModDiffs.Count : snap.Mods.Count);
        SubViewGameRadio.Content = Loc.F("Verify.View.GameFolder", snap.GameFolderFindings.Count);
        int sysDiffCount = cmp?.SystemChecks.Count(c => !c.IsMatch) ?? 0;
        SubViewCompareRadio.Content = Loc.F("Verify.View.CompareSummary", sysDiffCount);

        if (cmp is not null)
        {
            SummaryBannerText.Text = Loc.F(
                "Verify.Banner.ComparingFormat",
                snap.MachineName,
                cmp.RemoteSnapshot.MachineName,
                cmp.RemoteSnapshot.GeneratedAtUtc.ToLocalTime().ToString("g"),
                cmp.MatchedCount,
                Math.Max(snap.Mods.Count, cmp.RemoteSnapshot.Mods.Count),
                cmp.HashMismatchCount,
                cmp.OrderOrActiveMismatchCount,
                cmp.LocalOnlyCount,
                cmp.RemoteOnlyCount);
        }
        else
        {
            SummaryBannerText.Text = Loc.F(
                "Verify.Banner.LocalReadyFormat",
                snap.Mods.Count,
                snap.MachineName,
                snap.GeneratedAtUtc.ToLocalTime().ToString("g"));
        }

        BuildModRows(snap, cmp);
        _allFindingRows = snap.GameFolderFindings.Select(f => new FindingRowView { Finding = f }).ToList();
        _allSystemRows = cmp?.SystemChecks.Select(c => new SystemCheckRowView { Item = c }).ToList() ?? new();

        UpdateOrphanPatchAlertBanner(snap, cmp);
        GameBinUiHelper.UpdateBanners(
            _state,
            GameBinRepairBanner,
            GameBinRepairTitle,
            GameBinRepairDesc,
            RepairGameBinButton);
        ApplyFiltersAndSubView();
    }

    private void OnRepairGameBinModsClick(object sender, RoutedEventArgs e)
        => GameBinUiHelper.RepairDamagedInteractive(_state, Window.GetWindow(this));

    private void UpdateOrphanPatchAlertBanner(VerificationSnapshot? snap, SnapshotComparisonReport? cmp)
    {
        if (snap is null)
        {
            OrphanPatchAlertBanner.Visibility = Visibility.Collapsed;
            QuarantineOrphanPatchButton.Visibility = Visibility.Collapsed;
            return;
        }

        List<string> localOrphanNames = snap.GameFolderFindings
            .Where(f => string.Equals(f.Category, MultiplayerVerifyService.OrphanedPatchPakCategory, StringComparison.OrdinalIgnoreCase) &&
                        f.Severity is VerifySeverity.Critical or VerifySeverity.Warning)
            .Select(f => Path.GetFileName(f.RelativePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var detailParts = new List<string>();
        if (cmp is not null)
        {
            if (cmp.LocalExtraPatchPaks.Count > 0)
            {
                detailParts.Add(Loc.F("Verify.Alert.OrphanPatchCompareLocalFormat", string.Join(", ", cmp.LocalExtraPatchPaks)));
            }

            if (cmp.RemoteExtraPatchPaks.Count > 0)
            {
                detailParts.Add(Loc.F(
                    "Verify.Alert.OrphanPatchCompareRemoteFormat",
                    cmp.RemoteSnapshot.MachineName,
                    string.Join(", ", cmp.RemoteExtraPatchPaks)));
            }

            if (cmp.DifferentContentPatchPaks.Count > 0)
            {
                detailParts.Add(Loc.F("Verify.Alert.OrphanPatchCompareContentFormat", string.Join(", ", cmp.DifferentContentPatchPaks)));
            }
        }

        if (localOrphanNames.Count > 0 && (cmp is null || cmp.LocalExtraPatchPaks.Count == 0))
        {
            detailParts.Add(Loc.F("Verify.Alert.OrphanPatchLocalDetailsFormat", string.Join(", ", localOrphanNames)));
        }

        if (detailParts.Count == 0)
        {
            OrphanPatchAlertBanner.Visibility = Visibility.Collapsed;
            QuarantineOrphanPatchButton.Visibility = Visibility.Collapsed;
            return;
        }

        OrphanPatchAlertTitle.Text = Loc.T("Verify.Alert.OrphanPatchTitle");
        OrphanPatchAlertDetails.Text = string.Join("  ", detailParts);
        OrphanPatchAlertBanner.Visibility = Visibility.Visible;

        List<string> quarantinable = MultiplayerVerifyService.GetQuarantinableLocalPatchPakPaths(
            _state.Settings,
            snap,
            cmp);
        QuarantineOrphanPatchButton.Visibility = quarantinable.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildModRows(VerificationSnapshot snap, SnapshotComparisonReport? cmp)
    {
        var dupUuids = snap.Mods
            .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
            .GroupBy(m => m.Uuid!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (cmp is not null)
        {
            _allModRows = cmp.ModDiffs.Select(d =>
            {
                bool isMatch = d.Status == ModCompareStatus.Match;
                bool isIssue = d.Status is ModCompareStatus.HashMismatch or ModCompareStatus.ActiveStateMismatch or ModCompareStatus.OrderMismatch or ModCompareStatus.LocalOnly or ModCompareStatus.RemoteOnly;
                OverrideKind ovr = d.LocalOverrideKind != OverrideKind.None ? d.LocalOverrideKind : d.RemoteOverrideKind;
                string fileDisp = d.LocalFileName is not null && d.RemoteFileName is not null
                    ? (string.Equals(d.LocalFileName, d.RemoteFileName, StringComparison.OrdinalIgnoreCase)
                        ? d.LocalFileName
                        : $"{d.LocalFileName}  /  {d.RemoteFileName}")
                    : (d.LocalFileName ?? d.RemoteFileName ?? "-");

                string orderDisp = d.LocalOrderIndex.HasValue || d.RemoteOrderIndex.HasValue
                    ? (d.LocalOrderIndex == d.RemoteOrderIndex
                        ? $"#{d.LocalOrderIndex}"
                        : $"{(d.LocalOrderIndex.HasValue ? $"#{d.LocalOrderIndex}" : "-")} / {(d.RemoteOrderIndex.HasValue ? $"#{d.RemoteOrderIndex}" : "-")}")
                    : Loc.T("Verify.OrderInactive");

                string verDisp = d.LocalVersion is not null && d.RemoteVersion is not null
                    ? (string.Equals(d.LocalVersion, d.RemoteVersion, StringComparison.OrdinalIgnoreCase)
                        ? d.LocalVersion
                        : $"{d.LocalVersion} / {d.RemoteVersion}")
                    : (d.LocalVersion ?? d.RemoteVersion ?? "-");

                VerifiedModRecord? localMatch = !string.IsNullOrWhiteSpace(d.LocalFileName)
                    ? snap.Mods.FirstOrDefault(m => string.Equals(m.FileName, d.LocalFileName, StringComparison.OrdinalIgnoreCase))
                    : null;

                return new ModRowView
                {
                    LocalMod = localMatch,
                    Diff = d,
                    IsDuplicateUuid = !string.IsNullOrWhiteSpace(d.Uuid) && dupUuids.Contains(d.Uuid),
                    StatusLabel = FormatCompareStatus(d.Status),
                    StatusBg = GetCompareStatusBg(d.Status),
                    StatusFg = GetCompareStatusFg(d.Status),
                    OrderDisplay = orderDisp,
                    DisplayName = d.DisplayName,
                    PakFileDisplay = fileDisp,
                    VersionDisplay = verDisp,
                    SizeDisplay = localMatch is not null ? FormatHelper.FormatBytes(localMatch.FileSizeBytes) : "-",
                    LocalShaShort = MultiplayerVerifyService.ShortHash(d.LocalSha256),
                    LocalShaFull = d.LocalSha256 ?? "-",
                    RemoteShaShort = MultiplayerVerifyService.ShortHash(d.RemoteSha256),
                    RemoteShaFull = d.RemoteSha256 ?? "-",
                    EffectiveOverrideKind = ovr,
                    Notes = d.Notes,
                    IsIssue = isIssue,
                    IsWarnOrOverride = ovr != OverrideKind.None || d.Status is ModCompareStatus.OrderMismatch or ModCompareStatus.ActiveStateMismatch,
                    IsOkOrMatch = isMatch,
                    LocalFileName = d.LocalFileName,
                    Uuid = d.Uuid
                };
            }).ToList();
        }
        else
        {
            _allModRows = snap.Mods
                .OrderBy(m => m.ActiveOrderIndex ?? int.MaxValue)
                .ThenBy(m => m.Name ?? m.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(m =>
                {
                    bool isDup = !string.IsNullOrWhiteSpace(m.Uuid) && dupUuids.Contains(m.Uuid);
                    bool isActive = m.ActiveOrderIndex.HasValue;
                    bool isIssue = isDup || !string.IsNullOrWhiteSpace(m.ParseError) || (!isActive && m.OverrideKind == OverrideKind.MergedOverride);
                    bool isWarnOvr = isIssue || m.OverrideKind != OverrideKind.None;

                    string notes = !string.IsNullOrWhiteSpace(m.ParseError)
                        ? m.ParseError
                        : (isDup
                            ? Loc.T("Verify.ModNote.DupUuid")
                            : (isActive
                                ? Loc.F("Verify.ModNote.ActiveAtFormat", m.ActiveOrderIndex!.Value)
                                : Loc.T("Verify.ModNote.Inactive")));

                    return new ModRowView
                    {
                        LocalMod = m,
                        IsDuplicateUuid = isDup,
                        StatusLabel = Loc.T(isActive ? "Verify.Status.Active" : "Verify.Status.Inactive"),
                        StatusBg = ThemeManager.GetBrush(isIssue ? "BrushBadgeCrimsonBg" : (isActive ? "BrushBadgeGreenBg" : "BrushBadgeNeutralBg")),
                        StatusFg = ThemeManager.GetBrush(isIssue ? "BrushCrimson" : (isActive ? "BrushGreen" : "BrushBadgeNeutralFg")),
                        OrderDisplay = isActive ? $"#{m.ActiveOrderIndex}" : Loc.T("Verify.OrderInactive"),
                        DisplayName = string.IsNullOrWhiteSpace(m.Name) ? Path.GetFileNameWithoutExtension(m.FileName) : m.Name,
                        PakFileDisplay = m.FileName,
                        VersionDisplay = m.VersionString ?? "-",
                        SizeDisplay = FormatHelper.FormatBytes(m.FileSizeBytes),
                        LocalShaShort = MultiplayerVerifyService.ShortHash(m.Sha256),
                        LocalShaFull = m.Sha256,
                        RemoteShaShort = "-",
                        RemoteShaFull = "-",
                        EffectiveOverrideKind = m.OverrideKind,
                        Notes = notes,
                        IsIssue = isIssue,
                        IsWarnOrOverride = isWarnOvr,
                        IsOkOrMatch = !isIssue && isActive,
                        LocalFileName = m.FileName,
                        Uuid = m.Uuid
                    };
                }).ToList();
        }
    }

    private void OnSubViewChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyFiltersAndSubView();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyFiltersAndSubView();
        }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyFiltersAndSubView();
        }
    }

    private void ApplyFiltersAndSubView()
    {
        bool showMods = SubViewModsRadio.IsChecked == true;
        bool showGame = SubViewGameRadio.IsChecked == true;
        bool showCompare = SubViewCompareRadio.IsChecked == true && _comparison is not null;
        if (!showMods && !showGame && !showCompare)
        {
            showMods = true;
        }

        ModsGrid.Visibility = showMods ? Visibility.Visible : Visibility.Collapsed;
        GameFolderGrid.Visibility = showGame ? Visibility.Visible : Visibility.Collapsed;
        SystemCompareGrid.Visibility = showCompare ? Visibility.Visible : Visibility.Collapsed;

        string q = SearchBox.Text.Trim();
        bool fIssues = FilterIssues.IsChecked == true;
        bool fWarn = FilterWarnOvr.IsChecked == true;
        bool fOk = FilterOk.IsChecked == true;

        if (showMods)
        {
            IEnumerable<ModRowView> rows = _allModRows;
            if (fIssues) rows = rows.Where(r => r.IsIssue);
            else if (fWarn) rows = rows.Where(r => r.IsWarnOrOverride);
            else if (fOk) rows = rows.Where(r => r.IsOkOrMatch);

            if (!string.IsNullOrEmpty(q))
            {
                rows = rows.Where(r =>
                    r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.PakFileDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.LocalShaFull.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.RemoteShaFull.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (r.Uuid?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    r.Notes.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            ModsGrid.ItemsSource = rows.ToList();
        }
        else if (showGame)
        {
            IEnumerable<FindingRowView> rows = _allFindingRows;
            if (fIssues) rows = rows.Where(r => r.Severity == VerifySeverity.Critical);
            else if (fWarn) rows = rows.Where(r => r.Severity is VerifySeverity.Critical or VerifySeverity.Warning);
            else if (fOk) rows = rows.Where(r => r.Severity is VerifySeverity.Ok or VerifySeverity.Info);

            if (!string.IsNullOrEmpty(q))
            {
                rows = rows.Where(r =>
                    r.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Details.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            GameFolderGrid.ItemsSource = rows.ToList();
        }
        else
        {
            IEnumerable<SystemCheckRowView> rows = _allSystemRows;
            if (fIssues) rows = rows.Where(r => !r.IsMatch && r.Severity == VerifySeverity.Critical);
            else if (fWarn) rows = rows.Where(r => !r.IsMatch);
            else if (fOk) rows = rows.Where(r => r.IsMatch);

            if (!string.IsNullOrEmpty(q))
            {
                rows = rows.Where(r =>
                    r.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.LocalValue.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.RemoteValue.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Notes.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            SystemCompareGrid.ItemsSource = rows.ToList();
        }

        UpdateBottomButtons();
    }

    private void OnGridSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBottomButtons();

    private void UpdateBottomButtons()
    {
        if (ModsGrid.Visibility == Visibility.Visible)
        {
            ModRowView? sel = ModsGrid.SelectedItem as ModRowView;
            CopySelectedButton.IsEnabled = sel is not null;
            string? fullPak = ResolveModPakPath(sel);
            InspectSelectedButton.IsEnabled = fullPak is not null && File.Exists(fullPak);
            OpenExplorerButton.IsEnabled = fullPak is not null && File.Exists(fullPak);
        }
        else if (GameFolderGrid.Visibility == Visibility.Visible)
        {
            FindingRowView? sel = GameFolderGrid.SelectedItem as FindingRowView;
            CopySelectedButton.IsEnabled = sel is not null;
            InspectSelectedButton.IsEnabled = sel?.FullPath is not null &&
                                              sel.FullPath.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) &&
                                              File.Exists(sel.FullPath);
            OpenExplorerButton.IsEnabled = !string.IsNullOrWhiteSpace(sel?.FullPath) &&
                                           (File.Exists(sel.FullPath) || Directory.Exists(sel.FullPath));
        }
        else
        {
            SystemCheckRowView? sel = SystemCompareGrid.SelectedItem as SystemCheckRowView;
            CopySelectedButton.IsEnabled = sel is not null;
            InspectSelectedButton.IsEnabled = false;
            OpenExplorerButton.IsEnabled = false;
        }
    }

    private void OnCopySelectedClick(object sender, RoutedEventArgs e)
    {
        string? text = null;
        if (ModsGrid.Visibility == Visibility.Visible && ModsGrid.SelectedItem is ModRowView m)
        {
            text = _comparison is not null
                ? $"{m.DisplayName} | File={m.PakFileDisplay} | UUID={m.Uuid ?? "-"} | LocalSHA256={m.LocalShaFull} | PeerSHA256={m.RemoteShaFull}"
                : $"{m.DisplayName} | File={m.PakFileDisplay} | UUID={m.Uuid ?? "-"} | SHA256={m.LocalShaFull}";
        }
        else if (GameFolderGrid.Visibility == Visibility.Visible && GameFolderGrid.SelectedItem is FindingRowView f)
        {
            text = $"[{f.SeverityLabel}] {f.RelativePath} — {f.Title}\n{f.Details}";
        }
        else if (SystemCompareGrid.Visibility == Visibility.Visible && SystemCompareGrid.SelectedItem is SystemCheckRowView s)
        {
            text = $"{s.Label} [{s.StatusLabel}]: ThisPC='{s.LocalValue}' vs Peer='{s.RemoteValue}' ({s.Notes})";
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            Clipboard.SetText(text);
            _state.Log(Loc.T("Verify.Log.CopiedSelection"));
        }
    }

    private void OnInspectSelectedClick(object sender, RoutedEventArgs e)
    {
        if (!UiVisualHelper.IsDoubleClickOnDataGridRow(e))
        {
            return;
        }

        string? pakPath = null;
        if (ModsGrid.Visibility == Visibility.Visible && ModsGrid.SelectedItem is ModRowView m)
        {
            pakPath = ResolveModPakPath(m);
        }
        else if (GameFolderGrid.Visibility == Visibility.Visible &&
                 GameFolderGrid.SelectedItem is FindingRowView f &&
                 !string.IsNullOrWhiteSpace(f.FullPath) &&
                 f.FullPath.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
        {
            pakPath = f.FullPath;
        }

        if (!string.IsNullOrWhiteSpace(pakPath) && File.Exists(pakPath))
        {
            PakInfo live = LspkPakReader.ReadPakInfo(pakPath);
            new PakInspectorDialog(live) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
    }

    private void OnOpenSelectedInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (!UiVisualHelper.IsDoubleClickOnDataGridRow(e))
        {
            return;
        }

        string? target = null;
        if (ModsGrid.Visibility == Visibility.Visible && ModsGrid.SelectedItem is ModRowView m)
        {
            target = ResolveModPakPath(m);
        }
        else if (GameFolderGrid.Visibility == Visibility.Visible && GameFolderGrid.SelectedItem is FindingRowView f)
        {
            target = f.FullPath;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        if (File.Exists(target))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
        }
        else if (Directory.Exists(target))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
        }
    }

    private string? ResolveModPakPath(ModRowView? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.LocalFileName) || string.IsNullOrWhiteSpace(_state.Settings.ModsFolder))
        {
            return null;
        }

        return Path.Combine(_state.Settings.ModsFolder, row.LocalFileName);
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (width <= 0)
        {
            return;
        }

        KpiStrip.Columns = width >= 980 ? 6 : 3;

        if (width < 880)
        {
            Grid.SetRow(FingerprintPillsPanel, 1);
            Grid.SetColumn(FingerprintPillsPanel, 0);
            Grid.SetColumnSpan(FingerprintPillsPanel, 2);
            FingerprintPillsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            FingerprintPillsPanel.Margin = new Thickness(0, 6, 0, 0);
            ModsFingerprintPill.HorizontalAlignment = HorizontalAlignment.Left;
            OrderFingerprintPill.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Grid.SetRow(FingerprintPillsPanel, 0);
            Grid.SetColumn(FingerprintPillsPanel, 1);
            Grid.SetColumnSpan(FingerprintPillsPanel, 1);
            FingerprintPillsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            FingerprintPillsPanel.Margin = new Thickness(0);
            ModsFingerprintPill.HorizontalAlignment = HorizontalAlignment.Right;
            OrderFingerprintPill.HorizontalAlignment = HorizontalAlignment.Right;
        }

        if (width < 1050)
        {
            Grid.SetColumn(SearchBox, 1);
            Grid.SetColumnSpan(SearchBox, 2);
            Grid.SetRow(FilterPanel, 1);
            Grid.SetColumn(FilterPanel, 0);
            Grid.SetColumnSpan(FilterPanel, 3);
            FilterPanel.Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            Grid.SetColumn(SearchBox, 1);
            Grid.SetColumnSpan(SearchBox, 1);
            Grid.SetRow(FilterPanel, 0);
            Grid.SetColumn(FilterPanel, 2);
            Grid.SetColumnSpan(FilterPanel, 1);
            FilterPanel.Margin = new Thickness(12, 0, 0, 0);
        }
    }

    private string FormatQuickSeSummary(VerificationSnapshot? snap)
    {
        if (snap is null)
        {
            ScriptExtenderStatus se = ScriptExtenderService.GetStatus(_state.Settings);
            return se.IsInstalled
                ? Loc.F("Verify.SeInstalledFormat", se.RuntimeVersion ?? $"v{se.UpdaterVersion ?? "?"}")
                : Loc.T("Verify.SeNotInstalled");
        }

        string exePart = snap.GameExecutableVersion ?? "-";
        string sePart = snap.ScriptExtenderInstalled
            ? Loc.F("Verify.SeInstalledFormat", snap.ScriptExtenderRuntimeVersion ?? $"v{snap.ScriptExtenderUpdaterVersion ?? "?"}")
            : Loc.T("Verify.SeNotInstalled");
        return $"{exePart}  |  {sePart}";
    }

    private static string FormatCompareStatus(ModCompareStatus status) => status switch
    {
        ModCompareStatus.Match => Loc.T("Verify.Status.Match"),
        ModCompareStatus.HashMismatch => Loc.T("Verify.Status.HashMismatch"),
        ModCompareStatus.OrderMismatch => Loc.T("Verify.Status.OrderMismatch"),
        ModCompareStatus.ActiveStateMismatch => Loc.T("Verify.Status.ActiveMismatch"),
        ModCompareStatus.LocalOnly => Loc.T("Verify.Status.LocalOnly"),
        _ => Loc.T("Verify.Status.RemoteOnly")
    };

    private static Brush GetCompareStatusBg(ModCompareStatus status) => status switch
    {
        ModCompareStatus.Match => ThemeManager.GetBrush("BrushBadgeGreenBg"),
        ModCompareStatus.OrderMismatch or ModCompareStatus.ActiveStateMismatch => ThemeManager.GetBrush("BrushBadgeAmberBg"),
        ModCompareStatus.RemoteOnly => ThemeManager.GetBrush("BrushBadgeBlueBg"),
        _ => ThemeManager.GetBrush("BrushBadgeCrimsonBg")
    };

    private static Brush GetCompareStatusFg(ModCompareStatus status) => status switch
    {
        ModCompareStatus.Match => ThemeManager.GetBrush("BrushGreen"),
        ModCompareStatus.OrderMismatch or ModCompareStatus.ActiveStateMismatch => ThemeManager.GetBrush("BrushAmber"),
        ModCompareStatus.RemoteOnly => ThemeManager.GetBrush("BrushBlue"),
        _ => ThemeManager.GetBrush("BrushCrimson")
    };

    private static Brush GetSeverityBg(VerifySeverity severity) => severity switch
    {
        VerifySeverity.Critical => ThemeManager.GetBrush("BrushBadgeCrimsonBg"),
        VerifySeverity.Warning => ThemeManager.GetBrush("BrushBadgeAmberBg"),
        VerifySeverity.Info => ThemeManager.GetBrush("BrushBadgeBlueBg"),
        _ => ThemeManager.GetBrush("BrushBadgeGreenBg")
    };

    private static Brush GetSeverityFg(VerifySeverity severity) => severity switch
    {
        VerifySeverity.Critical => ThemeManager.GetBrush("BrushCrimson"),
        VerifySeverity.Warning => ThemeManager.GetBrush("BrushAmber"),
        VerifySeverity.Info => ThemeManager.GetBrush("BrushBlue"),
        _ => ThemeManager.GetBrush("BrushGreen")
    };
}
