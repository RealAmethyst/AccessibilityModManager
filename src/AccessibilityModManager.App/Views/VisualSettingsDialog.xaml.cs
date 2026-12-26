using System.Windows;
using AccessibilityModManager.App.ViewModels;

namespace AccessibilityModManager.App.Views;

/// <summary>
/// Low-vision choices, kept out of the Settings tab so people who don't use them only ever meet
/// one button. Closing in any way other than Save puts the previous look back.
/// </summary>
public partial class VisualSettingsDialog : Window
{
    private readonly VisualSettingsViewModel _vm;
    private bool _saved;

    public VisualSettingsDialog(VisualSettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += (_, _) => ThemeCombo.Focus();
        Closed += (_, _) =>
        {
            if (!_saved) _vm.Revert();
            _vm.Detach();
        };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!await _vm.SaveAsync()) return;
        _saved = true;
        Close();
    }
}
