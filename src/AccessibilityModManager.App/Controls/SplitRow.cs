using System.Windows;
using System.Windows.Controls;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// A title with a short note at the right, such as a mod and its install status. When the note
/// would leave the title too little room, it goes underneath instead.
/// </summary>
public sealed class SplitRow : Panel
{
    private const double MostNoteShare = 0.4;

    private bool _stacked;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count != 2) throw new InvalidOperationException("SplitRow holds a title and a note.");
        var (title, note) = (InternalChildren[0], InternalChildren[1]);

        note.Measure(available);
        _stacked = !double.IsInfinity(available.Width) && note.DesiredSize.Width > available.Width * MostNoteShare;
        title.Measure(new Size(_stacked ? available.Width : Math.Max(0, available.Width - note.DesiredSize.Width), available.Height));

        return _stacked
            ? new Size(Math.Max(title.DesiredSize.Width, note.DesiredSize.Width), title.DesiredSize.Height + note.DesiredSize.Height)
            : new Size(title.DesiredSize.Width + note.DesiredSize.Width, Math.Max(title.DesiredSize.Height, note.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (title, note) = (InternalChildren[0], InternalChildren[1]);
        if (_stacked)
        {
            title.Arrange(new Rect(0, 0, final.Width, title.DesiredSize.Height));
            note.Arrange(new Rect(0, title.DesiredSize.Height, final.Width, note.DesiredSize.Height));
        }
        else
        {
            var titleWidth = Math.Max(0, final.Width - note.DesiredSize.Width);
            title.Arrange(new Rect(0, 0, titleWidth, final.Height));
            note.Arrange(new Rect(titleWidth, 0, note.DesiredSize.Width, final.Height));
        }
        return final;
    }
}
