using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace AccessibilityModManager.Tests.Themes;

/// <summary>
/// Reads the XAML itself. A new control without a themed style, or a colour or size typed into a
/// view, looks fine in the original theme and is unreadable in another, so it is caught here.
/// </summary>
public sealed class ThemedControlsTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>Draw nothing of their own, so there is nothing to theme.</summary>
    private static readonly Type[] Structural =
        [typeof(Window), typeof(UserControl), typeof(ContentControl), typeof(ItemsControl), typeof(ScrollViewer)];

    private static string AppFolder
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AccessibilityModManager.slnx"))) dir = dir.Parent;
            Assert.NotNull(dir);
            return Path.Combine(dir.FullName, "src", "AccessibilityModManager.App");
        }
    }

    private static List<string> Views()
    {
        var views = Directory.GetFiles(Path.Combine(AppFolder, "Views"), "*.xaml")
            .Append(Path.Combine(AppFolder, "MainWindow.xaml")).ToList();
        Assert.True(views.Count >= 16, $"Only {views.Count} views found.");
        return views;
    }

    [Fact]
    public void Every_control_type_in_the_views_has_a_themed_style()
    {
        var styled = XDocument.Load(Path.Combine(AppFolder, "Themes", "ThemedControls.xaml")).Root!.Elements()
            .Where(e => e.Name.LocalName == "Style" && e.Attribute(Xaml + "Key") is null)
            .Select(e => (string)e.Attribute("TargetType")!).ToHashSet();

        var used = Views().SelectMany(v => XDocument.Load(v).Descendants()).Select(e => e.Name.LocalName).Distinct()
            .Select(name => typeof(Control).Assembly.GetType("System.Windows.Controls." + name))
            .Where(type => type is not null && type.IsSubclassOf(typeof(Control)) && !Structural.Contains(type))
            .Select(type => type!.Name).ToList();

        Assert.Contains("Button", used);
        var unstyled = used.Except(styled).ToList();
        Assert.Empty(unstyled);
    }

    [Fact]
    public void Views_name_their_colours_and_text_sizes()
    {
        var fixedValue = new Regex("""(?:FontSize="[\d.]+"|(?:Foreground|Background|BorderBrush|Fill|Stroke)="(?!\{|Transparent")[^"]+")""");
        Assert.Matches(fixedValue, """<TextBlock Foreground="DarkRed"/>""");
        Assert.Matches(fixedValue, """<TextBlock FontSize="13"/>""");

        var found = Views().SelectMany(v => fixedValue.Matches(File.ReadAllText(v))
            .Select(m => $"{Path.GetFileName(v)}: {m.Value}"));
        Assert.Empty(found);
    }

    [Fact]
    public void Default_and_cancel_buttons_name_their_key()
    {
        // Without a name WPF reports the raw character, and NVDA can read Escape as "symbol 1b".
        // MessageDialog sets IsDefault and IsCancel in code, so all of its buttons count.
        var buttons = Views().SelectMany(v => XDocument.Load(v).Descendants()
                .Where(e => e.Name.LocalName == "Button")
                .Where(e => Path.GetFileName(v) == "MessageDialog.xaml"
                            || e.Attribute("IsDefault") is not null || e.Attribute("IsCancel") is not null)
                .Select(e => (View: Path.GetFileName(v), Key: (string?)e.Attribute("AutomationProperties.AccessKey"))))
            .ToList();
        Assert.True(buttons.Count >= 12, $"Only {buttons.Count} buttons found.");

        var unnamed = buttons.Where(b => string.IsNullOrEmpty(b.Key)).Select(b => b.View);
        Assert.Empty(unnamed);
    }

    [Fact]
    public void Every_window_follows_the_visual_settings()
    {
        var missing = Views().Where(v => XDocument.Load(v).Root!.Name.LocalName == "Window")
            .Where(v => !File.ReadAllText(v).Contains("AppWindow.FollowsVisualSettings=\"True\"")).Select(Path.GetFileName);
        Assert.Empty(missing);
    }
}
