using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// Keeps a page's buttons reachable with large text. The page fills the window as it always did;
/// only when the window is shorter than <see cref="MinPageHeight"/> does the whole page scroll.
/// It is structure, not content, so it is neither a tab stop nor in the automation tree.
/// </summary>
public sealed class PageScroller : ScrollViewer
{
    public static readonly DependencyProperty MinPageHeightProperty = DependencyProperty.Register(
        nameof(MinPageHeight), typeof(double), typeof(PageScroller), new PropertyMetadata(0.0));

    public double MinPageHeight
    {
        get => (double)GetValue(MinPageHeightProperty);
        set => SetValue(MinPageHeightProperty, value);
    }

    public PageScroller()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        CanContentScroll = false;
        Focusable = false;
        IsTabStop = false;
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent is not FrameworkElement page) return;
        page.SetBinding(HeightProperty, new Binding(nameof(ViewportHeight)) { Source = this });
        page.SetBinding(MinHeightProperty, new Binding(nameof(MinPageHeight)) { Source = this });
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StructuralPeer(this);

    private sealed class StructuralPeer(ScrollViewer owner) : ScrollViewerAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }
}
