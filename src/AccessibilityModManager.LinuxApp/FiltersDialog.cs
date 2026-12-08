using AccessibilityModManager.Infrastructure.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

namespace AccessibilityModManager.LinuxApp;

/// <summary>One filter group shown in the dialog: its name, its choices and the ids ticked in it.</summary>
internal sealed record FilterGroup(string Name, IReadOnlyList<FilterOption> Options, ISet<string> Selected);

/// <summary>
/// The Mods filters: Tags, Languages and Authors, one tab stop each, then Clear all and Close.
/// Every tick reaches <c>changed</c> as it is made, which applies and saves it, so closing the
/// dialog never discards a choice.
/// </summary>
internal sealed class FiltersDialog : Window
{
    public FiltersDialog(IReadOnlyList<FilterGroup> groups, Action changed)
    {
        Title = "Filters";
        Width = 720;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16) };
        var clear = new Button { Content = "Clear all" };
        AutomationProperties.SetName(clear, "Clear all");
        var close = new Button { Content = "Close" };
        AutomationProperties.SetName(close, "Close");
        var columns = new Grid();
        var lists = new List<FilterList>();
        foreach (var group in groups)
        {
            columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var column = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetColumn(column, columns.ColumnDefinitions.Count - 1);
            column.Children.Add(new TextBlock { Text = group.Name, Margin = new Thickness(0, 0, 0, 4) });
            var list = new FilterList(group.Name, group.Options, group.Selected, () =>
            {
                changed();
                UpdateClear();
            });
            Grid.SetRow(list, 1);
            column.Children.Add(list);
            columns.Children.Add(column);
            lists.Add(list);
        }
        root.Children.Add(columns);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        clear.Click += (_, _) =>
        {
            foreach (var group in groups) group.Selected.Clear();
            foreach (var list in lists) list.Refresh();
            changed();
            // Clear all disables itself, so focus moves to the first list rather than nowhere.
            FocusFirstList();
            UpdateClear();
        };
        close.Click += (_, _) => Close();
        buttons.Children.Add(clear);
        buttons.Children.Add(close);
        Grid.SetRow(buttons, 1);
        root.Children.Add(buttons);
        Content = root;

        void UpdateClear() => clear.IsEnabled = groups.Any(group => group.Selected.Count > 0);
        UpdateClear();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        };
        Opened += (_, _) => Dispatcher.UIThread.Post(FocusFirstList, DispatcherPriority.Loaded);

        void FocusFirstList()
        {
            var first = lists.FirstOrDefault(list => list.ItemCount > 0);
            if (first?.ContainerFromIndex(first.SelectedIndex) is Control item) item.Focus();
            else close.Focus();
        }
    }
}
