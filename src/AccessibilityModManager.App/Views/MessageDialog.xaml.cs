using System.Windows;
using System.Windows.Controls;
using AccessibilityModManager.App.Controls;

namespace AccessibilityModManager.App.Views;

/// <summary>
/// Shows a message. With the original look this is the standard Windows message box, unchanged.
/// Windows draws that one itself, in light colours and its own text size, so once any visual
/// setting is in use the same message is shown in this window instead.
/// </summary>
public partial class MessageDialog : Window
{
    private MessageBoxResult _result = MessageBoxResult.None;

    private MessageDialog(string message, string title, MessageBoxButton buttons, MessageBoxResult defaultResult)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        MaxHeight = SystemParameters.WorkArea.Height;

        var asksYesNo = buttons == MessageBoxButton.YesNo;
        YesButton.Visibility = NoButton.Visibility = asksYesNo ? Visibility.Visible : Visibility.Collapsed;
        OkButton.Visibility = asksYesNo ? Visibility.Collapsed : Visibility.Visible;

        // The first button is the default unless the caller chose, and Escape closes only a message
        // that has nothing to answer: both as the Windows message box does.
        Button first = !asksYesNo ? OkButton : defaultResult == MessageBoxResult.No ? NoButton : YesButton;
        first.IsDefault = true;
        OkButton.IsCancel = !asksYesNo;
        Loaded += (_, _) => first.Focus();
    }

    public static MessageBoxResult Show(Window? owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        if (AppWindow.Display is not { IsStockLook: false })
        {
            return owner is null
                ? MessageBox.Show(message, title, buttons, image, defaultResult)
                : MessageBox.Show(owner, message, title, buttons, image, defaultResult);
        }

        owner ??= Application.Current?.MainWindow;
        var dialog = new MessageDialog(message, title, buttons, defaultResult);
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        // The Windows message box plays the sound for its icon.
        (image == MessageBoxImage.Warning
            ? System.Media.SystemSounds.Exclamation
            : image == MessageBoxImage.Question
                ? System.Media.SystemSounds.Question
                : System.Media.SystemSounds.Asterisk).Play();

        dialog.ShowDialog();
        return dialog._result;
    }

    private void Finish(MessageBoxResult result)
    {
        _result = result;
        Close();
    }

    private void Yes_Click(object sender, RoutedEventArgs e) => Finish(MessageBoxResult.Yes);
    private void No_Click(object sender, RoutedEventArgs e) => Finish(MessageBoxResult.No);
    private void Ok_Click(object sender, RoutedEventArgs e) => Finish(MessageBoxResult.OK);
}
