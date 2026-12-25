using System.Windows.Media;
using AccessibilityModManager.App.Services;
using AccessibilityModManager.App.Themes;
using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.Tests.Themes;

/// <summary>Holds every theme to WCAG 2.2 contrast: 1.4.3, 1.4.6 for high contrast, and 1.4.11.</summary>
public sealed class ThemePaletteTests
{
    public static TheoryData<string> ThemeNames =>
        [VisualSettings.ThemeLight, VisualSettings.ThemeDark, VisualSettings.ThemeHighContrastLight, VisualSettings.ThemeHighContrastDark];

    private static ThemePalette Palette(string theme) => DisplaySettingsService.ResolvePalette(theme, false, false)!;

    [Theory, MemberData(nameof(ThemeNames))]
    public void Text_is_readable_on_every_background_it_can_appear_on(string theme)
    {
        var p = Palette(theme);
        var minimum = p.IsHighContrast ? 7 : 4.5;
        foreach (var (textName, text) in new[]
                 {
                     ("text", p.Text), ("secondary", p.SecondaryText), ("link", p.Link), ("warning", p.Warning),
                     ("disabled", p.DisabledText)
                 })
        foreach (var (backName, back) in Backgrounds(p))
            Assert.True(Contrast(text, back) >= minimum, $"{theme}: {textName} on {backName} is {Contrast(text, back):F2}");
    }

    [Theory, MemberData(nameof(ThemeNames))]
    public void Borders_focus_and_selection_marks_stand_out(string theme)
    {
        var p = Palette(theme);
        foreach (var (markName, mark) in new[] { ("border", p.Border), ("focus", p.Focus), ("accent", p.Accent) })
        foreach (var (backName, back) in Backgrounds(p))
            Assert.True(Contrast(mark, back) >= 3, $"{theme}: {markName} on {backName} is {Contrast(mark, back):F2}");
    }

    [Fact]
    public void Contrast_matches_known_values_so_these_tests_can_fail()
    {
        Assert.Equal(21, Contrast(Colors.Black, Colors.White), 2);
        Assert.Equal(1, Contrast(Colors.White, Colors.White), 2);
        // #777777 on white is the well-known near miss.
        Assert.Equal(4.48, Contrast(Color.FromRgb(0x77, 0x77, 0x77), Colors.White), 2);
    }

    [Fact]
    public void Windows_contrast_theme_wins_over_every_choice()
    {
        foreach (var theme in VisualSettings.Themes)
            Assert.Null(DisplaySettingsService.ResolvePalette(theme, windowsContrastTheme: true, windowsUsesDark: true));
    }

    [Fact]
    public void Follow_windows_uses_the_windows_light_or_dark_setting()
    {
        Assert.Same(ThemePalette.Dark, DisplaySettingsService.ResolvePalette(VisualSettings.ThemeWindows, false, true));
        Assert.Same(ThemePalette.Light, DisplaySettingsService.ResolvePalette(VisualSettings.ThemeWindows, false, false));
        Assert.Null(DisplaySettingsService.ResolvePalette(VisualSettings.ThemeOriginal, false, true));
    }

    private static (string, Color)[] Backgrounds(ThemePalette p) =>
    [
        ("window", p.Window), ("surface", p.Surface), ("button", p.Button), ("hover", p.ButtonHover), ("selected", p.Selected)
    ];

    private static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Linear(byte channel)
    {
        var v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }
}
