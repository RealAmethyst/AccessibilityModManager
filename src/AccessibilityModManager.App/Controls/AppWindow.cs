using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AccessibilityModManager.App.Services;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// Set <c>controls:AppWindow.FollowsVisualSettings="True"</c> on a window to give it a matching
/// title bar and, for a dialog, room for the chosen text size.
///
/// <para>The main window's size belongs to the user: someone who wants large text in a small window
/// gets exactly that, and the pages wrap and scroll to fit. For the same reason a dialog never
/// grows larger than the main window it belongs to.</para>
/// </summary>
public static class AppWindow
{
    /// <summary>Set once at startup. Null in tests and designers, where windows keep their own size.</summary>
    public static DisplaySettingsService? Display { get; set; }

    public static readonly DependencyProperty FollowsVisualSettingsProperty = DependencyProperty.RegisterAttached(
        "FollowsVisualSettings", typeof(bool), typeof(AppWindow), new PropertyMetadata(false, OnChanged));

    public static void SetFollowsVisualSettings(DependencyObject element, bool value) =>
        element.SetValue(FollowsVisualSettingsProperty, value);

    public static bool GetFollowsVisualSettings(DependencyObject element) =>
        (bool)element.GetValue(FollowsVisualSettingsProperty);

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Window window || e.NewValue is not true || Display is not { } display) return;

        var original = Size.Empty;
        var scale = 1.0;

        void Resize()
        {
            if (original.IsEmpty || display.Scale == scale) return;
            scale = display.Scale;
            var screen = SystemParameters.WorkArea;
            var room = Application.Current?.MainWindow is { IsLoaded: true } main && main != window
                ? new Size(Math.Min(main.ActualWidth, screen.Width), Math.Min(main.ActualHeight, screen.Height))
                : screen.Size;
            // Never smaller than the size the dialog was designed at.
            window.Width = Math.Min(original.Width * scale, Math.Max(room.Width, original.Width));
            window.Height = Math.Min(original.Height * scale, Math.Max(room.Height, original.Height));
            if (!window.IsLoaded) return;
            // Growing in place could push the buttons off the screen.
            window.Left = Math.Max(screen.Left, Math.Min(window.Left, screen.Right - window.Width));
            window.Top = Math.Max(screen.Top, Math.Min(window.Top, screen.Bottom - window.Height));
        }

        void OnDisplayChanged()
        {
            if (window is not MainWindow) Resize();
            ColourTitleBar(window, display);
        }

        // Initialized, not now: Width and Height may come later in the same XAML element.
        window.Initialized += (_, _) =>
        {
            if (window is MainWindow) return;
            original = new Size(window.Width, window.Height);
            Resize();
        };
        window.SourceInitialized += (_, _) => ColourTitleBar(window, display);
        display.Changed += OnDisplayChanged;
        window.Closed += (_, _) => display.Changed -= OnDisplayChanged;
    }

    private static void ColourTitleBar(Window window, DisplaySettingsService display)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var dark = display.Palette?.IsDark == true ? 1 : 0;
        // Windows versions without this attribute return an error and keep their normal title bar.
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private const int UseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
