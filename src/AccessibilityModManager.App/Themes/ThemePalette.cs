using System.Windows.Media;

namespace AccessibilityModManager.App.Themes;

/// <summary>
/// Every colour one theme uses. Kept in code rather than XAML so the contrast tests read exactly
/// what the app shows.
/// </summary>
public sealed record ThemePalette(
    bool IsDark,
    bool IsHighContrast,
    Color Window,
    Color Surface,
    Color Text,
    Color SecondaryText,
    Color DisabledText,
    Color Link,
    Color Warning,
    Color Border,
    Color Focus,
    Color Accent,
    Color Button,
    Color ButtonHover,
    Color Selected)
{
    public static readonly ThemePalette Light = new(
        IsDark: false, IsHighContrast: false,
        Window: Rgb(0xFFFFFF), Surface: Rgb(0xF7F7F7), Text: Rgb(0x1A1A1A), SecondaryText: Rgb(0x4A4A4A),
        DisabledText: Rgb(0x666666), Link: Rgb(0x005A9E), Warning: Rgb(0xA40000), Border: Rgb(0x707070),
        Focus: Rgb(0x0B3D91), Accent: Rgb(0x005A9E), Button: Rgb(0xEDEDED), ButtonHover: Rgb(0xDCE6F0),
        Selected: Rgb(0xDCEBFA));

    public static readonly ThemePalette Dark = new(
        IsDark: true, IsHighContrast: false,
        Window: Rgb(0x1F1F1F), Surface: Rgb(0x2B2B2B), Text: Rgb(0xF0F0F0), SecondaryText: Rgb(0xC8C8C8),
        DisabledText: Rgb(0xB0B0B0), Link: Rgb(0x6CB8FF), Warning: Rgb(0xFFA3A3), Border: Rgb(0x8A8A8A),
        Focus: Rgb(0xFFD60A), Accent: Rgb(0x6CB8FF), Button: Rgb(0x333333), ButtonHover: Rgb(0x404040),
        Selected: Rgb(0x37393D));

    public static readonly ThemePalette HighContrastLight = new(
        IsDark: false, IsHighContrast: true,
        Window: Rgb(0xFFFFFF), Surface: Rgb(0xFFFFFF), Text: Rgb(0x000000), SecondaryText: Rgb(0x000000),
        DisabledText: Rgb(0x404040), Link: Rgb(0x00007F), Warning: Rgb(0x7A0000), Border: Rgb(0x000000),
        Focus: Rgb(0x0000C0), Accent: Rgb(0x00007F), Button: Rgb(0xFFFFFF), ButtonHover: Rgb(0xE0ECFF),
        Selected: Rgb(0xD6E8FF));

    public static readonly ThemePalette HighContrastDark = new(
        IsDark: true, IsHighContrast: true,
        Window: Rgb(0x000000), Surface: Rgb(0x000000), Text: Rgb(0xFFFFFF), SecondaryText: Rgb(0xFFFFFF),
        DisabledText: Rgb(0xC8C8C8), Link: Rgb(0x00FFFF), Warning: Rgb(0xFFC0C0), Border: Rgb(0xFFFFFF),
        Focus: Rgb(0xFFFF00), Accent: Rgb(0x00FFFF), Button: Rgb(0x000000), ButtonHover: Rgb(0x2A2A2A),
        Selected: Rgb(0x123456));

    private static Color Rgb(int value) =>
        Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
}
