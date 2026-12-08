using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AccessibilityModManager.App.ViewModels;

namespace AccessibilityModManager.App.Views;

/// <summary>
/// The Mods filters: Tags, Languages and Authors, one tab stop each. Every tick applies to the
/// mods list and is saved as it is made, exactly as the old sidebar's checkboxes did, so closing
/// the dialog never discards a choice.
/// </summary>
public partial class FiltersDialog : Window
{
    public FiltersDialog(GamesListViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        foreach (var list in new[] { TagsList, LanguagesList, AuthorsList })
            list.GotKeyboardFocus += OnListGotKeyboardFocus;
        Loaded += (_, _) => TagsList.Focus();
    }

    /// <summary>
    /// Focus arriving on a list itself moves on to an entry, so the screen reader announces the
    /// entry and its state rather than only the list's name.
    /// </summary>
    private static void OnListGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not ListBox list || !ReferenceEquals(e.OriginalSource, list) || list.Items.Count == 0) return;
        if (list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem first) first.Focus();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        ((GamesListViewModel)DataContext).ClearFiltersCommand.Execute(null);
        // Clear all disables itself, so focus moves to the first list rather than nowhere.
        TagsList.Focus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
