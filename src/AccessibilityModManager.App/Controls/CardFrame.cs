using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// Holds a card to the height of the visible area, so a long description scrolls inside its card
/// and the version selector and buttons stay in view.
///
/// <para>With larger text in a small window those controls alone can fill the area and squeeze the
/// description down to nothing. Then, and only then, the card grows by what the description needs
/// to keep <see cref="KeepHeight"/>, and the cards scroll.</para>
/// </summary>
public sealed class CardFrame : Decorator
{
    public static readonly DependencyProperty VisibleHeightProperty = DependencyProperty.Register(
        nameof(VisibleHeight), typeof(double), typeof(CardFrame),
        new FrameworkPropertyMetadata(double.PositiveInfinity, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>0 at the original text size, where the visible height is always the limit.</summary>
    public static readonly DependencyProperty KeepHeightProperty = DependencyProperty.Register(
        nameof(KeepHeight), typeof(double), typeof(CardFrame),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>Marks the part of the card that gives way: the description.</summary>
    public static readonly DependencyProperty GivesWayProperty = DependencyProperty.RegisterAttached(
        "GivesWay", typeof(bool), typeof(CardFrame), new PropertyMetadata(false));

    public static void SetGivesWay(DependencyObject element, bool value) => element.SetValue(GivesWayProperty, value);
    public static bool GetGivesWay(DependencyObject element) => (bool)element.GetValue(GivesWayProperty);

    public double VisibleHeight
    {
        get => (double)GetValue(VisibleHeightProperty);
        set => SetValue(VisibleHeightProperty, value);
    }

    public double KeepHeight
    {
        get => (double)GetValue(KeepHeightProperty);
        set => SetValue(KeepHeightProperty, value);
    }

    protected override Size MeasureOverride(Size available)
    {
        if (Child is null) return default;
        var limit = VisibleHeight;

        if (KeepHeight > 0)
        {
            Child.Measure(new Size(available.Width, double.PositiveInfinity));
            // A card without a description has nothing to give way, so all of it is kept.
            var flexible = FindFlexible(Child)?.DesiredSize.Height ?? 0;
            limit = Math.Max(limit, Child.DesiredSize.Height - flexible + Math.Min(flexible, KeepHeight));
        }

        Child.Measure(new Size(available.Width, Math.Min(available.Height, limit)));
        return Child.DesiredSize;
    }

    private static UIElement? FindFlexible(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement element && GetGivesWay(child)) return element;
            if (FindFlexible(child) is { } found) return found;
        }
        return null;
    }
}
