using System.Windows;
using BG3ModpackTools.App.Helpers;
using BG3ModpackTools.App.Services;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.App.Views.Dialogs;

public partial class SelectModConfigsDialog : Window
{
    public sealed class ConfigRow : ObservableObject
    {
        private bool _isSelected;

        public required DiscoveredModConfigFile Config { get; init; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ConfigKey => Config.ConfigKey;
        public string DisplayName => Config.DisplayName;

        public string SourceLabel => Config.Bucket == ModConfigBucket.ScriptExtender
            ? Loc.T("Dialog.ModConfigs.Source.ScriptExtender")
            : Loc.T("Dialog.ModConfigs.Source.GameFolder");

        public string SizeText => FormatHelper.FormatBytes(Config.FileSizeBytes);

        public string NotesText => !string.IsNullOrWhiteSpace(Config.DefaultSkipReason)
            ? Config.DefaultSkipReason
            : Loc.T("Dialog.ModConfigs.NoteDefault");
    }

    private readonly List<ConfigRow> _rows;

    public HashSet<string> SelectedConfigKeys { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public SelectModConfigsDialog(
        IReadOnlyList<DiscoveredModConfigFile> discoveredConfigs,
        IReadOnlyCollection<string>? currentSelection)
    {
        InitializeComponent();

        bool hasExplicitSelection = currentSelection is { Count: > 0 };
        var selectedSet = hasExplicitSelection
            ? new HashSet<string>(currentSelection!, StringComparer.OrdinalIgnoreCase)
            : null;

        _rows = discoveredConfigs
            .Select(c => new ConfigRow
            {
                Config = c,
                IsSelected = selectedSet is not null
                    ? selectedSet.Contains(c.ConfigKey)
                    : c.IsSelectedByDefault
            })
            .ToList();

        foreach (ConfigRow row in _rows)
        {
            row.PropertyChanged += (_, _) => UpdateSummary();
        }

        ConfigsGrid.ItemsSource = _rows;
        EmptyOverlay.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        List<ConfigRow> selected = _rows.Where(r => r.IsSelected).ToList();
        long bytes = selected.Sum(r => r.Config.FileSizeBytes);
        SummaryText.Text = Loc.F("Dialog.ModConfigs.SelectedFormat", selected.Count, _rows.Count, FormatHelper.FormatBytes(bytes));
    }

    private void OnSelectDefaultsClick(object sender, RoutedEventArgs e)
    {
        foreach (ConfigRow row in _rows)
        {
            row.IsSelected = row.Config.IsSelectedByDefault;
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (ConfigRow row in _rows)
        {
            row.IsSelected = true;
        }
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        foreach (ConfigRow row in _rows)
        {
            row.IsSelected = false;
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        SelectedConfigKeys = _rows
            .Where(r => r.IsSelected)
            .Select(r => r.ConfigKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        DialogResult = true;
    }
}
