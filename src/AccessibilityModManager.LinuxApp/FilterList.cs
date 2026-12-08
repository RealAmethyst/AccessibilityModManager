using AccessibilityModManager.Infrastructure.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace AccessibilityModManager.LinuxApp;

/// <summary>
/// One filter group as a single tab stop: arrows move between entries and Space ticks or unticks
/// the focused one.
///
/// <para>Avalonia 12.1.3's ListBox cannot carry the ticks as a multiple selection: in Multiple
/// mode every arrow press replaces the selection, and in Toggle mode every arrow press toggles the
/// entry it lands on. Its AT-SPI bridge also sends no state change when a list item's selection
/// changes, so Orca would stay silent on Space. The list therefore keeps ordinary single selection
/// as the cursor, and each entry reports its tick through the toggle pattern, which the bridge
/// exposes as the checkable and checked states and announces with a state-changed:checked signal.
/// Orca reads a checkable list item as "checked" or "not checked", and speaks the change on Space.</para>
/// </summary>
internal sealed class FilterList : ListBox
{
    private readonly ISet<string> selected;
    private readonly Action changed;

    protected override Type StyleKeyOverride => typeof(ListBox);

    public FilterList(string name, IReadOnlyList<FilterOption> options, ISet<string> selected, Action changed)
    {
        this.selected = selected;
        this.changed = changed;
        ItemsSource = options;
        SelectedIndex = options.Count > 0 ? 0 : -1;
        AutomationProperties.SetName(this, name);
    }

    /// <summary>Shows the ticks again after they changed outside the list, such as Clear all.</summary>
    public void Refresh()
    {
        foreach (var container in GetRealizedContainers().OfType<FilterListItem>())
            if (container.DataContext is FilterOption option)
                container.IsChecked = selected.Contains(option.Id);
    }

    internal void Toggle(FilterListItem item)
    {
        if (item.DataContext is not FilterOption option) return;
        if (!selected.Remove(option.Id)) selected.Add(option.Id);
        item.IsChecked = selected.Contains(option.Id);
        changed();
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new FilterListItem();

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) =>
        NeedsContainer<FilterListItem>(item, out recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);
        if (container is not FilterListItem entry || item is not FilterOption option) return;
        entry.Show(option.Label);
        entry.IsChecked = selected.Contains(option.Id);
        AutomationProperties.SetName(entry, option.Label);
    }
}

/// <summary>A filter entry: a list item that is also ticked or not.</summary>
internal sealed class FilterListItem : ListBoxItem
{
    public static readonly StyledProperty<bool> IsCheckedProperty =
        AvaloniaProperty.Register<FilterListItem, bool>(nameof(IsChecked));

    // The tick is drawn for sighted users only. The entry's own toggle state is what the screen
    // reader hears, so the drawing is kept out of the accessibility tree (see the peer).
    private readonly CheckBox mark = new() { IsHitTestVisible = false, Focusable = false, IsTabStop = false };
    private readonly TextBlock label = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel content = new() { Orientation = Orientation.Horizontal, Spacing = 4 };

    protected override Type StyleKeyOverride => typeof(ListBoxItem);

    public FilterListItem()
    {
        content.Children.Add(mark);
        content.Children.Add(label);
        Tapped += (_, _) => Owner?.Toggle(this);
    }

    public bool IsChecked
    {
        get => GetValue(IsCheckedProperty);
        set => SetValue(IsCheckedProperty, value);
    }

    private FilterList? Owner => ItemsControl.ItemsControlFromItemContainer(this) as FilterList;

    /// <summary>Shows an entry's label; set on every preparation, because recycling clears the content.</summary>
    internal void Show(string text)
    {
        label.Text = text;
        Content = content;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCheckedProperty) mark.IsChecked = IsChecked;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && Owner is { } owner)
        {
            owner.Toggle(this);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FilterListItemAutomationPeer(this);
}

/// <summary>
/// A list item peer that also reports the tick through the toggle pattern, and raises the
/// toggle-state change so the AT-SPI bridge sends state-changed:checked when it flips.
/// </summary>
internal sealed class FilterListItemAutomationPeer : ListItemAutomationPeer, IToggleProvider
{
    public FilterListItemAutomationPeer(FilterListItem owner) : base(owner)
    {
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == FilterListItem.IsCheckedProperty)
                RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty,
                    ToState((bool)e.OldValue!), ToState((bool)e.NewValue!));
        };
    }

    private static ToggleState ToState(bool value) => value ? ToggleState.On : ToggleState.Off;

    public ToggleState ToggleState => ToState(((FilterListItem)Owner).IsChecked);

    public void Toggle()
    {
        EnsureEnabled();
        if (ItemsControl.ItemsControlFromItemContainer(Owner) is FilterList list)
            list.Toggle((FilterListItem)Owner);
    }

    // The entry's name and toggle state say everything; the drawn tick and label underneath
    // would only repeat it.
    protected override IReadOnlyList<AutomationPeer>? GetChildrenCore() => null;
}
