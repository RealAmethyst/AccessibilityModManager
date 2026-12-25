using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AccessibilityModManager.App.Controls;

/// <summary>
/// The "Stronger focus outline" setting: a thick two-colour ring around whatever has keyboard focus.
///
/// <para>Drawn over the focused control instead of through its style, so it is the same in every
/// theme and also covers controls that have no focus rectangle of their own, such as text boxes. It
/// is a drawing only: it takes no focus or clicks and is not in the automation tree.</para>
/// </summary>
public static class FocusOutline
{
    private static bool _registered;
    private static bool _isEnabled;
    private static Ring? _ring;

    public static bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            if (value && !_registered)
            {
                _registered = true;
                EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.GotKeyboardFocusEvent,
                    new KeyboardFocusChangedEventHandler(OnGotFocus), handledEventsToo: true);
                EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.LostKeyboardFocusEvent,
                    new KeyboardFocusChangedEventHandler((_, _) => Remove()), handledEventsToo: true);
            }

            Remove();
            if (value) Show(Keyboard.FocusedElement as UIElement);
        }
    }

    private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // The event bubbles, so every ancestor's class handler runs too.
        if (_isEnabled && ReferenceEquals(sender, e.NewFocus)) Show(sender as UIElement);
    }

    private static void Show(UIElement? element)
    {
        Remove();
        if (element is null or Window) return;
        if (AdornerLayer.GetAdornerLayer(element) is not { } layer) return;
        _ring = new Ring(element);
        layer.Add(_ring);
    }

    private static void Remove()
    {
        if (_ring is null) return;
        (VisualTreeHelper.GetParent(_ring) as AdornerLayer)?.Remove(_ring);
        _ring = null;
    }

    private sealed class Ring : Adorner
    {
        /// <summary>Rows shorter than this hold a single line, which a thick ring would cover.</summary>
        private const double ShortRow = 40;


        public Ring(UIElement element) : base(element) => IsHitTestVisible = false;

        protected override void OnRender(DrawingContext dc)
        {
            if (TryFindResource("FocusBrush") is not Brush focus || TryFindResource("FocusEdgeBrush") is not Brush edge)
                return;

            var bounds = new Rect(AdornedElement.RenderSize);
            var isRow = AdornedElement is ListBoxItem;
            var (thickness, margin) = isRow && bounds.Height < ShortRow ? (2.0, 0.5) : (4.0, 1.5);

            // List rows fill their list, so a ring outside them would be cut off at the sides.
            var offset = thickness / 2 + margin;
            if (isRow) offset = -offset;
            if (offset < 0 && (bounds.Width < -2 * offset || bounds.Height < -2 * offset)) return;
            bounds.Inflate(offset, offset);

            dc.DrawRectangle(null, new Pen(edge, thickness + 2 * margin), bounds);
            dc.DrawRectangle(null, new Pen(focus, thickness), bounds);
        }
    }
}
