namespace AccessibilityModManager.Core.Models;

/// <summary>
/// Low-vision display choices. The defaults are the app's original look, so a settings file written
/// before these existed changes nothing.
/// </summary>
public sealed record VisualSettings
{
    public const string ThemeOriginal = "original";
    public const string ThemeWindows = "windows";
    public const string ThemeLight = "light";
    public const string ThemeDark = "dark";
    public const string ThemeHighContrastLight = "high-contrast-light";
    public const string ThemeHighContrastDark = "high-contrast-dark";

    public const int MinTextSize = 100;
    public const int MaxTextSize = 225;

    public static readonly IReadOnlyList<string> Themes =
        [ThemeWindows, ThemeLight, ThemeDark, ThemeHighContrastLight, ThemeHighContrastDark, ThemeOriginal];

    /// <summary>A string rather than an enum: a name this version doesn't know must not make the
    /// whole settings file unreadable.</summary>
    public string? Theme { get; init; } = ThemeOriginal;

    public int TextSizePercent { get; init; } = MinTextSize;

    /// <summary>Use the text size chosen in Windows instead of <see cref="TextSizePercent"/>.</summary>
    public bool FollowWindowsTextSize { get; init; }

    public bool BoldText { get; init; }
    public bool StrongFocusOutline { get; init; }
    public bool LargerSpacing { get; init; }
    public bool OpenMaximized { get; init; }

    /// <summary>A copy with every unknown or out-of-range value replaced by its default.</summary>
    public VisualSettings Normalized() => this with
    {
        Theme = Theme is not null && Themes.Contains(Theme) ? Theme : ThemeOriginal,
        TextSizePercent = TextSizePercent is >= MinTextSize and <= MaxTextSize ? TextSizePercent : MinTextSize
    };
}
