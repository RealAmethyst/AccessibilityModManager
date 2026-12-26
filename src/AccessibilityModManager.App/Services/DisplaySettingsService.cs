using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AccessibilityModManager.App.Controls;
using AccessibilityModManager.App.Themes;
using AccessibilityModManager.Core.Models;
using Microsoft.Win32;

namespace AccessibilityModManager.App.Services;

/// <summary>
/// The one place that applies the Visual settings. Views only name resources; this decides what
/// those resources are.
///
/// <para>With the Original theme the stock WPF controls are left alone. The other themes replace
/// Windows' named colours and add <c>Themes/ThemedControls.xaml</c>, because the stock control
/// templates have light colours built in. A Windows contrast theme always wins: the stock controls
/// already follow it, so our colours are taken out of the way.</para>
/// </summary>
public sealed class DisplaySettingsService : IDisposable
{
    private const double StockTextSize = 12;

    private readonly ResourceDictionary _resources;
    private ResourceDictionary? _applied;
    private bool _listening;
    private bool _appliedInContrastTheme;

    public DisplaySettingsService(ResourceDictionary resources) => _resources = resources;

    /// <summary>What is on screen now, which during a preview is not yet what is saved.</summary>
    public VisualSettings Current { get; private set; } = new();

    /// <summary>Null when the stock look is in use, by choice or because of a Windows contrast theme.</summary>
    public ThemePalette? Palette { get; private set; }

    public double Scale { get; private set; } = 1;

    /// <summary>
    /// True when nothing about the look has been changed. Standard Windows message boxes are kept
    /// in that case, so people who never open Visual settings lose nothing they are used to.
    /// </summary>
    public bool IsStockLook =>
        Palette is null && Scale == 1 && !Current.BoldText && !Current.StrongFocusOutline && !Current.LargerSpacing;

    public static bool IsWindowsContrastThemeOn => SystemParameters.HighContrast;

    /// <summary>Raised after the resources have been replaced.</summary>
    public event Action? Changed;

    public void Apply(VisualSettings? settings)
    {
        Current = (settings ?? new VisualSettings()).Normalized();
        Palette = ResolvePalette(Current.Theme!, IsWindowsContrastThemeOn, WindowsUsesDarkApps());
        Scale = (Current.FollowWindowsTextSize ? WindowsTextSizePercent() : Current.TextSizePercent) / 100.0;

        _appliedInContrastTheme = IsWindowsContrastThemeOn;

        var next = BuildResources(Current, Palette, Scale);
        // One replacement rather than remove-then-add, so there is never a moment without resources.
        var index = _applied is null ? -1 : _resources.MergedDictionaries.IndexOf(_applied);
        if (index >= 0) _resources.MergedDictionaries[index] = next;
        else _resources.MergedDictionaries.Add(next);
        _applied = next;

        FocusOutline.IsEnabled = Current.StrongFocusOutline;
        Changed?.Invoke();
    }

    /// <summary>Follow theme, contrast and text size changes made in Windows while the app is open.</summary>
    public void ListenToWindows()
    {
        if (_listening) return;
        _listening = true;
        SystemEvents.UserPreferenceChanged += OnWindowsPreferenceChanged;
    }

    public void Dispose()
    {
        if (!_listening) return;
        _listening = false;
        SystemEvents.UserPreferenceChanged -= OnWindowsPreferenceChanged;
    }

    private void OnWindowsPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Accessibility
            or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Window))
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // Windows sends these in bursts, and for many unrelated settings.
            var palette = ResolvePalette(Current.Theme!, IsWindowsContrastThemeOn, WindowsUsesDarkApps());
            var scale = (Current.FollowWindowsTextSize ? WindowsTextSizePercent() : Current.TextSizePercent) / 100.0;
            // While a contrast theme is on, or as it goes off, the stock colours themselves change.
            if (palette != Palette || scale != Scale || IsWindowsContrastThemeOn || _appliedInContrastTheme)
                Apply(Current);
        });
    }

    public static ThemePalette? ResolvePalette(string theme, bool windowsContrastTheme, bool windowsUsesDark)
    {
        if (windowsContrastTheme) return null;
        return theme switch
        {
            VisualSettings.ThemeWindows => windowsUsesDark ? ThemePalette.Dark : ThemePalette.Light,
            VisualSettings.ThemeLight => ThemePalette.Light,
            VisualSettings.ThemeDark => ThemePalette.Dark,
            VisualSettings.ThemeHighContrastLight => ThemePalette.HighContrastLight,
            VisualSettings.ThemeHighContrastDark => ThemePalette.HighContrastDark,
            _ => null
        };
    }

    private static ResourceDictionary BuildResources(VisualSettings settings, ThemePalette? palette, double scale)
    {
        var d = new ResourceDictionary();
        AddText(d, settings, scale);
        AddSpacing(d, settings.LargerSpacing, themed: palette is not null, scale);

        if (palette is null)
        {
            AddStockColours(d);
            AddStockLists(d);
            if (settings.LargerSpacing) AddStockControlSpacing(d);
            if (scale > 1 || settings.LargerSpacing) AddScalingCheckBox(d);
        }
        else
        {
            AddPalette(d, palette);
            var controls = LoadThemedControls();
            d.MergedDictionaries.Add(controls);
            // Both kinds of list share one themed row; the stock look has one for each.
            d["ListViewRowTemplate"] = controls["ListRowTemplate"];
            d["ListRowFocusVisual"] = controls["ThemedItemFocusVisual"];
        }
        return d;
    }

    private static ResourceDictionary LoadThemedControls() => new()
    {
        Source = new Uri("/AccessibilityModManager.App;component/Themes/ThemedControls.xaml", UriKind.Relative)
    };

    /// <summary>The stock check box is a fixed 13 units however large its text is, so ours is used instead.</summary>
    private static void AddScalingCheckBox(ResourceDictionary d)
    {
        d["SurfaceBrush"] = SystemColors.WindowBrush;
        d["CheckBoxBorderBrush"] = IsWindowsContrastThemeOn ? SystemColors.WindowTextBrush : Frozen(ThemePalette.Light.Border);
        d["ButtonHoverBrush"] = IsWindowsContrastThemeOn ? SystemColors.WindowBrush : Frozen(ThemePalette.Light.ButtonHover);
        d["DisabledTextBrush"] = SystemColors.GrayTextBrush;
        d[typeof(CheckBox)] = LoadThemedControls()[typeof(CheckBox)];
    }

    private static void AddText(ResourceDictionary d, VisualSettings settings, double scale)
    {
        d["TextSizeBody"] = BodyTextSize(SystemFonts.MessageFontSize, scale);
        d["TextSizeCode"] = 12 * scale;
        d["TextSizeDetail"] = 13 * scale;
        d["TextSizeLead"] = 14 * scale;
        d["TextSizeCardTitle"] = 16 * scale;
        d["TextSizeSmallHeading"] = 18 * scale;
        d["TextSizeDialogHeading"] = 20 * scale;
        d["TextSizePageHeading"] = 24 * scale;
        d["TextWeightBody"] = settings.BoldText ? FontWeights.Bold : SystemFonts.MessageFontWeight;
        d["TextWeightTitle"] = settings.BoldText ? FontWeights.Bold : FontWeights.SemiBold;
    }

    /// <summary>
    /// At 100% the body keeps whatever message font size Windows reports, as it always has. Windows
    /// raises that with its own text size, so it is also the least a larger choice may give.
    /// </summary>
    public static double BodyTextSize(double windowsMessageSize, double scale) =>
        scale == 1 ? windowsMessageSize : Math.Max(windowsMessageSize, StockTextSize * scale);

    private static void AddSpacing(ResourceDictionary d, bool larger, bool themed, double scale)
    {
        d["CardPadding"] = new Thickness(larger ? 20 : 12);
        d["ControlPadding"] = larger ? new Thickness(16, 8, 16, 8) : new Thickness(8, 3, 8, 3);
        d["ItemPadding"] = larger ? new Thickness(8, 8, 8, 8) : new Thickness(4, 1, 4, 1);
        d["LinkPadding"] = larger ? new Thickness(4, 8, 4, 8) : new Thickness(0);
        // 24 is the smallest target WCAG 2.2 allows (2.5.8). The stock look is left as it is.
        d["MinTargetSize"] = larger ? 36.0 : themed ? 24.0 : 0.0;
        d["ScrollBarSize"] = larger ? 24.0 : 17.0;
        d["SettingsMaxWidth"] = 600 * scale;
        d["ArrowSize"] = 10 * scale;
        d["ArrowMargin"] = new Thickness(0, 0, 14 + 10 * scale, 0);
        d["CheckBoxSize"] = Math.Round(14 * scale * (larger ? 1.25 : 1));
        // Lists and long texts keep at least this height; their page scrolls if there is no room.
        d["KeepHeight"] = scale == 1 && !larger ? 0.0 : 120 * scale;
    }

    /// <summary>Only what our own views name. The stock controls bring their own colours.</summary>
    private static void AddStockColours(ResourceDictionary d)
    {
        var contrast = IsWindowsContrastThemeOn;
        d["WarningBrush"] = contrast ? SystemColors.WindowTextBrush : Brushes.DarkRed;
        d["CodeBackgroundBrush"] = contrast ? SystemColors.WindowBrush : Frozen(Color.FromRgb(245, 245, 245));
        d["QuoteBorderBrush"] = contrast ? SystemColors.WindowTextBrush : Frozen(Color.FromRgb(200, 200, 200));
        d["FocusBrush"] = contrast ? SystemColors.WindowTextBrush : Frozen(ThemePalette.Light.Focus);
        d["FocusEdgeBrush"] = contrast ? SystemColors.WindowBrush : Brushes.White;
    }

    /// <summary>
    /// The stock look of lists and their rows. The views' own list styles name these resources, and
    /// a name that resolves to nothing would erase the border and the focus rectangle rather than
    /// leave the stock ones, so the stock values are read from real controls.
    /// </summary>
    private static void AddStockLists(ResourceDictionary d)
    {
        var list = StockControl<ListBox>();
        var row = StockControl<ListBoxItem>();
        d["ListBackgroundBrush"] = list.Background;
        d["ListBorderBrush"] = list.BorderBrush;
        d["ListRowTemplate"] = row.Template;
        d["ListRowFocusVisual"] = row.FocusVisualStyle;
        d["ListViewRowTemplate"] = StockControl<ListViewItem>().Template;
    }

    /// <summary>
    /// A control as WPF itself draws it. A control outside any window still picks up the
    /// application's styles and colours, and while a theme is being taken off those are the theme's,
    /// so this one is given an empty style and Windows' own colours to look at instead.
    /// </summary>
    private static T StockControl<T>() where T : Control, new()
    {
        var control = new T { Style = new Style(typeof(T)) };
        control.BeginInit();
        foreach (var (key, brush) in WindowsBrushes()) control.Resources[key] = brush;
        control.EndInit();
        return control;
    }

    /// <summary>Every Windows colour the themes replace, as Windows has it.</summary>
    private static IEnumerable<(ResourceKey Key, Brush Brush)> WindowsBrushes() =>
    [
        (SystemColors.WindowBrushKey, SystemColors.WindowBrush),
        (SystemColors.WindowTextBrushKey, SystemColors.WindowTextBrush),
        (SystemColors.ControlBrushKey, SystemColors.ControlBrush),
        (SystemColors.ControlTextBrushKey, SystemColors.ControlTextBrush),
        (SystemColors.ActiveBorderBrushKey, SystemColors.ActiveBorderBrush),
        (SystemColors.ControlDarkBrushKey, SystemColors.ControlDarkBrush),
        (SystemColors.GrayTextBrushKey, SystemColors.GrayTextBrush),
        (SystemColors.HotTrackBrushKey, SystemColors.HotTrackBrush),
        (SystemColors.HighlightBrushKey, SystemColors.HighlightBrush),
        (SystemColors.HighlightTextBrushKey, SystemColors.HighlightTextBrush),
        (SystemColors.InactiveSelectionHighlightBrushKey, SystemColors.InactiveSelectionHighlightBrush),
        (SystemColors.InactiveSelectionHighlightTextBrushKey, SystemColors.InactiveSelectionHighlightTextBrush)
    ];

    private static void AddStockControlSpacing(ResourceDictionary d)
    {
        void Pad(Type type, string key)
        {
            var style = new Style(type);
            style.Setters.Add(new Setter(Control.PaddingProperty, d[key]));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, d["MinTargetSize"]));
            d[type] = style;
        }

        Pad(typeof(Button), "ControlPadding");
        Pad(typeof(ComboBox), "ControlPadding");
        Pad(typeof(ComboBoxItem), "ItemPadding");
        Pad(typeof(TabItem), "ControlPadding");
        Pad(typeof(ListBoxItem), "ItemPadding");
    }

    private static void AddPalette(ResourceDictionary d, ThemePalette p)
    {
        var window = Frozen(p.Window);
        var text = Frozen(p.Text);
        var border = Frozen(p.Border);

        // Windows' own names, which the views and the stock templates already look up.
        d[SystemColors.WindowBrushKey] = window;
        d[SystemColors.WindowTextBrushKey] = text;
        d[SystemColors.ControlBrushKey] = window;
        d[SystemColors.ControlTextBrushKey] = text;
        d[SystemColors.ActiveBorderBrushKey] = border;
        d[SystemColors.ControlDarkBrushKey] = border;
        d[SystemColors.GrayTextBrushKey] = Frozen(p.SecondaryText);
        d[SystemColors.HotTrackBrushKey] = Frozen(p.Link);
        d[SystemColors.HighlightBrushKey] = Frozen(p.Selected);
        d[SystemColors.HighlightTextBrushKey] = text;
        d[SystemColors.InactiveSelectionHighlightBrushKey] = Frozen(p.Selected);
        d[SystemColors.InactiveSelectionHighlightTextBrushKey] = text;

        d["ListBorderBrush"] = border;
        d["CheckBoxBorderBrush"] = border;
        d["ListBackgroundBrush"] = Frozen(p.Surface);
        d["SurfaceBrush"] = Frozen(p.Surface);
        d["DisabledTextBrush"] = Frozen(p.DisabledText);
        d["WarningBrush"] = Frozen(p.Warning);
        d["CodeBackgroundBrush"] = Frozen(p.Surface);
        d["QuoteBorderBrush"] = border;
        d["FocusBrush"] = Frozen(p.Focus);
        d["FocusEdgeBrush"] = window;
        d["AccentBrush"] = Frozen(p.Accent);
        d["ButtonBrush"] = Frozen(p.Button);
        d["ButtonHoverBrush"] = Frozen(p.ButtonHover);
    }

    private static SolidColorBrush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    private static bool WindowsUsesDarkApps() =>
        ReadUserNumber(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme") == 0;

    private static int WindowsTextSizePercent() =>
        Math.Clamp(ReadUserNumber(@"Software\Microsoft\Accessibility", "TextScaleFactor") ?? 100,
            VisualSettings.MinTextSize, VisualSettings.MaxTextSize);

    private static int? ReadUserNumber(string path, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            return key?.GetValue(name) as int?;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException
                                       or System.IO.IOException)
        {
            return null;
        }
    }
}
