using AccessibilityModManager.LinuxApp;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(AccessibilityModManager.LinuxApp.Tests.TestApplication))]

namespace AccessibilityModManager.LinuxApp.Tests;

public sealed class TestApplication : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApplication>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class NavigationTests
{
    [AvaloniaFact]
    public void Tab_visits_the_selected_header_once_and_arrows_select_other_sections()
    {
        var tabs = new SectionTabs();
        var modsButton = new Button { Content = "Refresh Mods" };
        var authorButton = new Button { Content = "Refresh Authors" };
        var mods = new TabItem { Header = "Mods", Content = modsButton };
        var authors = new TabItem { Header = "Authors", Content = authorButton };
        tabs.Items.Add(mods);
        tabs.Items.Add(authors);
        tabs.Items.Add(new TabItem { Header = "Settings", Content = new Button { Content = "Settings control" } });
        var window = new Window { Content = tabs };
        window.Show();
        try
        {
            mods.Focus();
            Press(window, Key.Tab);
            Assert.True(modsButton.IsFocused);
            Press(window, Key.Tab, RawInputModifiers.Shift);
            Assert.True(mods.IsFocused, "Shift+Tab focused " + window.FocusManager?.GetFocusedElement() + "; tab active " + KeyboardNavigation.GetTabOnceActiveElement(tabs) + "; strip active " + KeyboardNavigation.GetTabOnceActiveElement(tabs.GetVisualDescendants().OfType<WrapPanel>().Single()));
            Press(window, Key.Right);
            Assert.True(authors.IsFocused);
            Assert.Equal(1, tabs.SelectedIndex);
            Press(window, Key.Tab);
            Assert.True(authorButton.IsFocused);
            Press(window, Key.Tab, RawInputModifiers.Shift);
            Assert.True(authors.IsFocused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Filter_lists_are_one_tab_stop_each_and_space_ticks_the_focused_entry()
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fr" };
        var authors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = 0;
        var owner = new Window();
        owner.Show();
        var dialog = new FiltersDialog(
        [
            new FilterGroup("Tags", [new("screen-reader", "Screen reader supported"), new("audio-cues", "Audio cues")], tags),
            new FilterGroup("Languages", [new("en", "English"), new("fr", "French")], languages),
            new FilterGroup("Authors", [new("amethyst", "Amethyst")], authors)
        ], () => changes++);
        var closed = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        try
        {
            var lists = dialog.GetVisualDescendants().OfType<ListBox>().ToArray();
            Assert.Equal(["Tags", "Languages", "Authors"],
                lists.Select(list => ControlAutomationPeer.CreatePeerForElement(list)!.GetName()));
            var first = (Control)lists[0].ContainerFromIndex(0)!;
            Assert.True(first.IsFocused);
            var peer = ControlAutomationPeer.CreatePeerForElement(first)!;
            Assert.Equal("Screen reader supported", peer.GetName());
            Assert.Equal(AutomationControlType.ListItem, peer.GetAutomationControlType());
            Assert.Empty(peer.GetChildren());
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(peer);
            Assert.Equal(ToggleState.Off, toggle.ToggleState);
            var raised = new List<object?>();
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == TogglePatternIdentifiers.ToggleStateProperty) raised.Add(e.NewValue);
            };

            Press(dialog, Key.Space);
            Assert.Equal(ToggleState.On, toggle.ToggleState);
            Assert.Equal([ToggleState.On], raised);
            Assert.Contains("screen-reader", tags);
            Assert.Equal(1, changes);

            Press(dialog, Key.Down);
            var second = (Control)lists[0].ContainerFromIndex(1)!;
            Assert.True(second.IsFocused);
            Assert.Equal(ToggleState.Off, ((IToggleProvider)ControlAutomationPeer.CreatePeerForElement(second)!).ToggleState);
            Assert.Equal(ToggleState.On, toggle.ToggleState);
            Assert.Single(tags);

            Press(dialog, Key.Tab);
            Assert.True(lists[1].IsKeyboardFocusWithin);
            Assert.Equal(ToggleState.On, ((IToggleProvider)ControlAutomationPeer.CreatePeerForElement(
                (Control)lists[1].ContainerFromIndex(1)!)!).ToggleState);
            Press(dialog, Key.Tab);
            Assert.True(lists[2].IsKeyboardFocusWithin);

            var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
            var clear = buttons.Single(button => button.Content as string == "Clear all");
            Press(dialog, Key.Tab);
            Assert.True(clear.IsFocused);
            Press(dialog, Key.Space);
            Assert.Empty(tags);
            Assert.Empty(languages);
            Assert.Equal(ToggleState.Off, toggle.ToggleState);
            Assert.False(clear.IsEnabled);
            Assert.True(second.IsFocused); // The Tags list's current entry.

            // Escape closes on key down, so there is no window left to release the key on.
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
            await closed;
        }
        finally { dialog.Close(); owner.Close(); }
    }

    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }
}
