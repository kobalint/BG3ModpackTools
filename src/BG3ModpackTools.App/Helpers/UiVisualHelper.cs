using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace BG3ModpackTools.App.Helpers;

/// <summary>
/// Shared WPF visual-tree, DataGrid interaction, and Windows Explorer helpers.
/// </summary>
public static class UiVisualHelper
{
    public static T? FindVisualParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    public static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns true when <paramref name="e"/> came from a non-mouse invocation (Button/MenuItem Click)
    /// OR a double-click directly inside a <see cref="DataGridRow"/> rather than on a scrollbar,
    /// column header, inline button, or inline ComboBox.
    /// </summary>
    public static bool IsDoubleClickOnDataGridRow(RoutedEventArgs e)
    {
        if (e is not MouseButtonEventArgs mouseArgs)
        {
            return true;
        }

        if (mouseArgs.OriginalSource is not DependencyObject source)
        {
            return false;
        }

        if (FindVisualParent<ScrollBar>(source) is not null ||
            FindVisualParent<ButtonBase>(source) is not null ||
            FindVisualParent<ComboBox>(source) is not null ||
            FindVisualParent<ComboBoxItem>(source) is not null ||
            FindVisualParent<DataGridColumnHeader>(source) is not null)
        {
            return false;
        }

        return FindVisualParent<DataGridRow>(source) is not null;
    }

    /// <summary>
    /// Selects the clicked <see cref="DataGridRow"/> on right-click if it is not already selected
    /// so context menu commands immediately target the right-clicked item.
    /// </summary>
    public static void SelectRowOnRightClick(DataGrid grid, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (FindVisualParent<ScrollBar>(source) is not null ||
            FindVisualParent<DataGridColumnHeader>(source) is not null)
        {
            return;
        }

        DataGridRow? row = FindVisualParent<DataGridRow>(source);
        if (row is not null && !row.IsSelected)
        {
            grid.SelectedItems.Clear();
            row.IsSelected = true;
            grid.CurrentItem = row.Item;
        }
    }

    public static bool OpenPathInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return true;
        }

        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
            return true;
        }

        return false;
    }
}
