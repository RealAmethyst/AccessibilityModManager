using AccessibilityModManager.App.Services;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace AccessibilityModManager.App.ViewModels;

/// <summary>A choice in a list. <see cref="ToString"/> is what a screen reader announces.</summary>
public sealed record VisualChoice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Visual settings dialog. Every change shows at once; nothing is stored until Save, and
/// <see cref="Revert"/> puts back what was on screen when the dialog opened.
/// </summary>
public partial class VisualSettingsViewModel : ObservableObject
{
    /// <summary>The text size entry that means "whatever Windows uses".</summary>
    private const int FollowWindows = 0;

    private readonly DisplaySettingsService _display;
    private readonly IConfigService _configService;
    private readonly ILogger _logger;
    private readonly VisualSettings _original;
    private bool _loading;

    public IReadOnlyList<VisualChoice<string>> Themes { get; } =
    [
        new(VisualSettings.ThemeOriginal, "Original"),
        new(VisualSettings.ThemeWindows, "Follow Windows light or dark"),
        new(VisualSettings.ThemeLight, "Light"),
        new(VisualSettings.ThemeDark, "Dark"),
        new(VisualSettings.ThemeHighContrastLight, "High contrast light"),
        new(VisualSettings.ThemeHighContrastDark, "High contrast dark")
    ];

    public IReadOnlyList<VisualChoice<int>> TextSizes { get; }

    [ObservableProperty] private VisualChoice<string> _selectedTheme;
    [ObservableProperty] private VisualChoice<int> _selectedTextSize;
    [ObservableProperty] private bool _boldText;
    [ObservableProperty] private bool _strongFocusOutline;
    [ObservableProperty] private bool _largerSpacing;
    [ObservableProperty] private bool _openMaximized;
    [ObservableProperty] private string? _statusMessage;

    public bool IsWindowsContrastThemeOn => DisplaySettingsService.IsWindowsContrastThemeOn;

    /// <summary>
    /// Shown above the theme list, and also its help text: focus lands on the list, so a screen
    /// reader user would otherwise not learn why choosing a theme changes nothing.
    /// </summary>
    public string ContrastThemeNote => IsWindowsContrastThemeOn
        ? "A Windows contrast theme is on, so its colors are used. Your theme choice applies when it is turned off."
        : string.Empty;

    public VisualSettingsViewModel(DisplaySettingsService display, IConfigService configService, ILogger logger)
    {
        _display = display;
        _configService = configService;
        _logger = logger;
        _original = display.Current;

        List<int> sizes = [100, 110, 125, 150, 175, 200, 225];
        // A size typed into the settings file by hand is kept rather than silently rounded.
        if (!sizes.Contains(_original.TextSizePercent)) sizes = [.. sizes.Append(_original.TextSizePercent).Order()];
        TextSizes =
        [
            new(FollowWindows, "Follow Windows text size"),
            .. sizes.Select(size => new VisualChoice<int>(size, $"{size} percent"))
        ];

        _selectedTheme = Themes[0];
        _selectedTextSize = TextSizes[1];
        Load(_original);
        _display.Changed += OnDisplayChanged;
    }

    /// <summary>A contrast theme can be switched on or off in Windows while the dialog is open.</summary>
    private void OnDisplayChanged()
    {
        OnPropertyChanged(nameof(IsWindowsContrastThemeOn));
        OnPropertyChanged(nameof(ContrastThemeNote));
    }

    /// <summary>The display service outlives the dialog, so the dialog lets go of it on closing.</summary>
    public void Detach() => _display.Changed -= OnDisplayChanged;

    private void Load(VisualSettings settings)
    {
        _loading = true;
        SelectedTheme = Themes.First(t => t.Value == settings.Theme);
        SelectedTextSize = TextSizes.First(s =>
            s.Value == (settings.FollowWindowsTextSize ? FollowWindows : settings.TextSizePercent));
        BoldText = settings.BoldText;
        StrongFocusOutline = settings.StrongFocusOutline;
        LargerSpacing = settings.LargerSpacing;
        OpenMaximized = settings.OpenMaximized;
        _loading = false;
    }

    private VisualSettings Chosen => new()
    {
        Theme = SelectedTheme.Value,
        FollowWindowsTextSize = SelectedTextSize.Value == FollowWindows,
        TextSizePercent = SelectedTextSize.Value == FollowWindows ? VisualSettings.MinTextSize : SelectedTextSize.Value,
        BoldText = BoldText,
        StrongFocusOutline = StrongFocusOutline,
        LargerSpacing = LargerSpacing,
        OpenMaximized = OpenMaximized
    };

    partial void OnSelectedThemeChanged(VisualChoice<string> value) => Preview();
    partial void OnSelectedTextSizeChanged(VisualChoice<int> value) => Preview();
    partial void OnBoldTextChanged(bool value) => Preview();
    partial void OnStrongFocusOutlineChanged(bool value) => Preview();
    partial void OnLargerSpacingChanged(bool value) => Preview();

    private void Preview()
    {
        if (!_loading) _display.Apply(Chosen);
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        // Cleared first so pressing it twice is announced twice.
        StatusMessage = null;
        Load(new VisualSettings());
        _display.Apply(Chosen);
        StatusMessage = "Visual settings reset. Choose Save to keep this.";
    }

    /// <summary>Stores the choices. False, with a status message, when they couldn't be stored.</summary>
    public async Task<bool> SaveAsync()
    {
        StatusMessage = null;
        try
        {
            var chosen = Chosen;
            await _configService.UpdateAsync(config => config.Visual = chosen);
            _display.Apply(chosen);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save visual settings");
            StatusMessage = "Couldn't save your visual settings. Check the log for details.";
            return false;
        }
    }

    public void Revert() => _display.Apply(_original);
}
