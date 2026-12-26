using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
            var screen = WorkAreaOf(window.IsLoaded ? window : Application.Current?.MainWindow);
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
        window.SourceInitialized += (_, _) =>
        {
            ColourTitleBar(window, display);
            if (LooksDark(display)) HideUntilDrawn(window);
        };
        display.Changed += OnDisplayChanged;
        window.Closed += (_, _) => display.Changed -= OnDisplayChanged;
    }

    /// <summary>
    /// The usable area of the monitor a window is on, in WPF units. SystemParameters.WorkArea only
    /// knows the main monitor, and would pull a dialog over to it.
    /// </summary>
    public static Rect WorkAreaOf(Window? window)
    {
        if (window is null || PresentationSource.FromVisual(window) is not HwndSource { CompositionTarget: { } target } source)
            return SystemParameters.WorkArea;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(source.Handle, NearestMonitor), ref info)) return SystemParameters.WorkArea;

        var toUnits = target.TransformFromDevice;
        return new Rect(
            toUnits.Transform(new Point(info.Work.Left, info.Work.Top)),
            toUnits.Transform(new Point(info.Work.Right, info.Work.Bottom)));
    }

    /// <summary>True for our dark themes, and for a dark Windows contrast theme.</summary>
    private static bool LooksDark(DisplaySettingsService display) =>
        display.Palette?.IsDark
        ?? (DisplaySettingsService.IsWindowsContrastThemeOn
            && SystemColors.WindowColor is var c && c.R + c.G + c.B < 3 * 128);

    /// <summary>
    /// Windows shows a new window before WPF has drawn in it, and shows it white. On a dark theme
    /// that is a bright flash each time a window opens, which is unpleasant for many people and
    /// harmful to some. So the window is kept off the screen until its first picture is ready. It
    /// is open in every other way meanwhile: it takes focus, and screen readers see it as usual.
    /// </summary>
    private static void HideUntilDrawn(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var on = 1;
        if (DwmSetWindowAttribute(handle, Cloak, ref on, sizeof(int)) != 0) return;

        // In case the first picture is never reported, the window must still appear. Long enough for
        // a slow first start, which would otherwise be shown white by this very timer.
        var limit = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(3) };
        var frames = 0;

        // ContentRendered means WPF has handed its picture over, not that it has reached the
        // window: that happens on another thread, and revealing at once sometimes won the race and
        // showed white. By the third frame after it the first one has been presented.
        void OnContentRendered(object? sender, EventArgs e) => CompositionTarget.Rendering += OnFrame;

        void OnFrame(object? sender, EventArgs e)
        {
            if (++frames >= 3) Reveal(sender, e);
        }

        void Reveal(object? sender, EventArgs e)
        {
            limit.Stop();
            window.ContentRendered -= OnContentRendered;
            CompositionTarget.Rendering -= OnFrame;
            _ = DwmFlush();
            var off = 0;
            _ = DwmSetWindowAttribute(handle, Cloak, ref off, sizeof(int));
        }

        limit.Tick += Reveal;
        window.ContentRendered += OnContentRendered;
        limit.Start();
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
    private const int Cloak = 13;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private const uint NearestMonitor = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }
}
