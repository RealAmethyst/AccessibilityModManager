using AccessibilityModManager.LinuxApp;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AccessibilityModManager.LinuxApp.Tests;

public sealed class ConfirmationDialogTests
{
    [AvaloniaTheory]
    [InlineData("Update and play", true)]
    [InlineData("Play without updating", false)]
    [InlineData("Cancel", null)]
    [InlineData(null, null)]
    public async Task Update_prompt_tells_declining_apart_from_backing_out(string? button, bool? expected)
    {
        var owner = new Window();
        owner.Show();
        var answer = ConfirmationDialog.ShowAsync(owner, "Update", "Details", "Update and play", "Play without updating");
        Dispatcher.UIThread.RunJobs();
        try
        {
            var dialog = owner.OwnedWindows.Single();
            var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(item => item.Content is string).ToArray();
            Assert.Equal(["Update and play", "Play without updating", "Cancel"],
                buttons.Select(item => ControlAutomationPeer.CreatePeerForElement(item).GetName()));
            if (button is null) dialog.Close();
            else buttons.Single(item => item.Content as string == button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, await answer);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task Ordinary_confirmation_keeps_two_buttons_and_closing_it_means_no()
    {
        var owner = new Window();
        owner.Show();
        var answer = ConfirmationDialog.ShowAsync(owner, "Install", "Details", "Install");
        Dispatcher.UIThread.RunJobs();
        try
        {
            var dialog = owner.OwnedWindows.Single();
            Assert.Equal(["Install", "Cancel"], dialog.GetVisualDescendants().OfType<Button>().Select(item => item.Content).OfType<string>());
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(await answer);
        }
        finally { owner.Close(); }
    }
}
