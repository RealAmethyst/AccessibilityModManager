using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// A vertical scroller that is structure, not content: neither a tab stop nor in the automation
/// tree. A plain ScrollViewer takes its name from the text inside it, which exposes that text twice.
/// </summary>
public class QuietScroller : ScrollViewer
{
    public QuietScroller()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        CanContentScroll = false;
        Focusable = false;
        IsTabStop = false;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StructuralPeer(this);

    private sealed class StructuralPeer(ScrollViewer owner) : ScrollViewerAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }
}

/// <summary>
/// Keeps every part of a page usable with large text in a small window. A page fills the window as
/// it always did. Its lists and long texts can be marked with <c>PageScroller.KeepHeight</c>, and
/// when one of those would be squeezed below that height the page becomes taller than the window
/// and scrolls. With the original text size the marks are 0 and nothing changes.
/// </summary>
public sealed class PageScroller : QuietScroller
{
    public static readonly DependencyProperty KeepHeightProperty = DependencyProperty.RegisterAttached(
        "KeepHeight", typeof(double), typeof(PageScroller), new PropertyMetadata(0.0, OnKeepHeightChanged));

    public static void SetKeepHeight(DependencyObject element, double value) => element.SetValue(KeepHeightProperty, value);
    public static double GetKeepHeight(DependencyObject element) => (double)element.GetValue(KeepHeightProperty);

    private static readonly DependencyProperty IsWiredProperty = DependencyProperty.RegisterAttached(
        "IsWired", typeof(bool), typeof(PageScroller), new PropertyMetadata(false));

    private readonly List<FrameworkElement> _kept = [];

    public PageScroller() => LayoutUpdated += (_, _) => FitPage();

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent is FrameworkElement page)
            page.SetBinding(HeightProperty, new Binding(nameof(ViewportHeight)) { Source = this, Converter = new LessMargin(page) });
    }

    /// <summary>
    /// The page's margin is on the page rather than being this control's Padding, because focus
    /// outlines are drawn outside a control and anything over the edge of a scroller is cut off.
    /// </summary>
    private sealed class LessMargin(FrameworkElement page) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            Math.Max(0, (double)value - page.Margin.Top - page.Margin.Bottom);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private void FitPage()
    {
        if (Content is not FrameworkElement page || page.ActualHeight <= 0) return;

        var needed = 0.0;
        foreach (var element in _kept)
        {
            var keep = GetKeepHeight(element);
            // Marked elements take whatever height is left over, so a page this much taller or
            // shorter gives this one exactly the height it asks for.
            if (keep > 0 && element.IsVisible) needed = Math.Max(needed, page.ActualHeight + keep - element.ActualHeight);
        }

        if (needed <= ViewportHeight - page.Margin.Top - page.Margin.Bottom) needed = 0;
        if (Math.Abs(page.MinHeight - needed) > 1) page.MinHeight = needed;
    }

    private static void OnKeepHeightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        // Pages are fitted after a layout, and a new height on its own does not cause one.
        FindOwner(element)?.InvalidateMeasure();
        if ((bool)element.GetValue(IsWiredProperty)) return;
        element.SetValue(IsWiredProperty, true);

        PageScroller? owner = null;
        void Register()
        {
            owner?._kept.Remove(element);
            owner = FindOwner(element);
            owner?._kept.Add(element);
        }

        element.Loaded += (_, _) => Register();
        // The first value other than 0 can arrive long after loading, when larger text is chosen
        // while the page is open.
        if (element.IsLoaded) Register();
        element.Unloaded += (_, _) =>
        {
            owner?._kept.Remove(element);
            owner = null;
        };
    }

    internal static PageScroller? FindOwner(DependencyObject element)
    {
        DependencyObject? parent = element;
        while (parent is not null and not PageScroller) parent = VisualTreeHelper.GetParent(parent);
        return parent as PageScroller;
    }
}
