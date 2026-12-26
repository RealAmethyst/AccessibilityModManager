using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// Repeats a page's status line under the page while the real one is scrolled out of view, so
/// someone reading by sight with large text still sees what a button did.
///
/// <para>For the eyes only. The real status line stays where it is, keeps its live region and does
/// the announcing; this copy is not in the automation tree, so nothing is read twice.</para>
/// </summary>
public sealed class PinnedStatus : Border
{
    /// <summary>Marks a page's status line.</summary>
    public static readonly DependencyProperty IsSourceProperty = DependencyProperty.RegisterAttached(
        "IsSource", typeof(bool), typeof(PinnedStatus), new PropertyMetadata(false, OnIsSourceChanged));

    public static void SetIsSource(DependencyObject element, bool value) => element.SetValue(IsSourceProperty, value);
    public static bool GetIsSource(DependencyObject element) => (bool)element.GetValue(IsSourceProperty);

    public static readonly DependencyProperty PageProperty = DependencyProperty.Register(
        nameof(Page), typeof(PageScroller), typeof(PinnedStatus), new PropertyMetadata(null, OnPageChanged));

    private static readonly List<WeakReference<TextBlock>> Sources = [];

    private readonly SilentText _text = new() { TextWrapping = TextWrapping.Wrap };

    /// <summary>The scroller whose status lines this repeats.</summary>
    public PageScroller? Page
    {
        get => (PageScroller?)GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public string Text => _text.Text;

    public PinnedStatus()
    {
        Child = _text;
        Visibility = Visibility.Collapsed;
        Padding = new Thickness(16, 6, 16, 6);
        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BorderBrushProperty, SystemColors.ActiveBorderBrushKey);
    }

    private static void OnPageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var pinned = (PinnedStatus)d;
        if (e.OldValue is PageScroller old) old.LayoutUpdated -= pinned.OnLayoutUpdated;
        if (e.NewValue is PageScroller page) page.LayoutUpdated += pinned.OnLayoutUpdated;
    }

    private static void OnIsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text || e.NewValue is not true) return;
        Sources.RemoveAll(s => !s.TryGetTarget(out _));
        Sources.Add(new WeakReference<TextBlock>(text));
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        var hidden = HiddenStatus();
        if (hidden is not null && _text.Text != hidden) _text.Text = hidden;
        var visibility = hidden is null ? Visibility.Collapsed : Visibility.Visible;
        if (Visibility != visibility) Visibility = visibility;
    }

    private string? HiddenStatus()
    {
        // Only with larger text or spacing. The original look stays exactly as it was.
        if (Page is not { } page || TryFindResource("KeepHeight") is not > 0.0) return null;

        foreach (var source in Sources)
        {
            if (!source.TryGetTarget(out var status) || !status.IsVisible || string.IsNullOrWhiteSpace(status.Text)) continue;
            if (PageScroller.FindOwner(status) != page) continue;

            var bounds = status.TransformToAncestor(page).TransformBounds(new Rect(status.RenderSize));
            // The room this copy itself takes counts as available, or hiding and showing it could
            // keep changing the answer.
            if (bounds.Top < 0 || bounds.Bottom > page.ViewportHeight + ActualHeight + 1) return status.Text;
        }
        return null;
    }

    private sealed class SilentText : TextBlock
    {
        protected override AutomationPeer? OnCreateAutomationPeer() => null;
    }
}
