using System.Windows;
using System.Windows.Controls;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// A horizontal row that continues on a new line when it runs out of width. Identical to a
/// horizontal StackPanel while everything fits, which is why it is not a WrapPanel: that needs
/// bottom margins that would show even on a single line.
/// </summary>
public sealed class WrapRow : Panel
{
    private const double LineGap = 8;

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement child in InternalChildren)
            child.Measure(new Size(available.Width, double.PositiveInfinity));

        var lines = Lines(available.Width);
        return new Size(
            lines.Count == 0 ? 0 : lines.Max(line => line.Width),
            lines.Sum(line => line.Height) + LineGap * Math.Max(0, lines.Count - 1));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var lines = Lines(final.Width);
        double y = 0;
        foreach (var line in lines)
        {
            // A single line fills the height it was given, as a StackPanel would.
            var height = lines.Count == 1 ? Math.Max(line.Height, final.Height) : line.Height;
            double x = 0;
            foreach (var child in line.Children)
            {
                var width = Math.Min(child.DesiredSize.Width, Math.Max(0, final.Width - x));
                child.Arrange(new Rect(x, y, width, height));
                x += child.DesiredSize.Width;
            }
            y += height + LineGap;
        }
        return final;
    }

    private List<Line> Lines(double width)
    {
        var lines = new List<Line>();
        foreach (UIElement child in InternalChildren)
        {
            var size = child.DesiredSize;
            // Hidden children take no space and must not start a line of their own.
            var fits = lines.Count > 0 && lines[^1].Width + size.Width <= width + 0.5;
            if (lines.Count == 0 || (!fits && size.Width > 0)) lines.Add(new Line());
            var line = lines[^1];
            line.Children.Add(child);
            line.Width += size.Width;
            line.Height = Math.Max(line.Height, size.Height);
        }
        return lines;
    }

    private sealed class Line
    {
        public List<UIElement> Children { get; } = [];
        public double Width { get; set; }
        public double Height { get; set; }
    }
}
