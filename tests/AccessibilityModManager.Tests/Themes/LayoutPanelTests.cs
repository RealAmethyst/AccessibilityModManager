using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using AccessibilityModManager.App.Controls;
using AccessibilityModManager.App.Services;

namespace AccessibilityModManager.Tests.Themes;

/// <summary>The layout rules that keep large text usable in a small window.</summary>
public sealed class LayoutPanelTests
{
    /// <summary>A 1000-high description above 200 of controls, in a card frame.</summary>
    private static (double Card, double Description) MeasureCard(double visible, double keep)
    {
        var description = new Border { Height = double.NaN, Child = new Border { Height = 1000 } };
        CardFrame.SetGivesWay(description, true);
        var controls = new Border { Height = 200 };
        Grid.SetRow(controls, 1);
        var card = new Grid { Children = { description, controls } };
        card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var frame = new CardFrame { Child = card, VisibleHeight = visible, KeepHeight = keep };
        frame.Measure(new Size(500, double.PositiveInfinity));
        frame.Arrange(new Rect(0, 0, 500, frame.DesiredSize.Height));
        return (frame.DesiredSize.Height, card.RowDefinitions[0].ActualHeight);
    }

    [Fact]
    public void A_long_description_never_pushes_the_controls_out_of_view_while_there_is_room() => OnUiThread(() =>
    {
        Assert.Equal((600, 400), MeasureCard(visible: 600, keep: 0));
        Assert.Equal((600, 400), MeasureCard(visible: 600, keep: 150));
    });

    [Fact]
    public void With_larger_text_and_no_room_the_description_keeps_a_readable_height() => OnUiThread(() =>
    {
        Assert.Equal((350, 150), MeasureCard(visible: 210, keep: 150));
        // At the original text size the visible height is always the limit.
        Assert.Equal((210, 10), MeasureCard(visible: 210, keep: 0));
    });

    [Theory]
    [InlineData(400, 30)]
    [InlineData(150, 68)]
    public void Buttons_continue_on_a_new_line_only_when_they_run_out_of_width(double width, double height) => OnUiThread(() =>
    {
        var row = new WrapRow { Children = { new Border { Width = 100, Height = 30 }, new Border { Width = 100, Height = 30 } } };
        row.Measure(new Size(width, double.PositiveInfinity));
        Assert.Equal(height, row.DesiredSize.Height);
    });

    [Theory]
    [InlineData(500, 30)]
    [InlineData(200, 60)]
    public void A_status_goes_under_its_title_when_it_would_squeeze_it(double width, double height) => OnUiThread(() =>
    {
        var row = new SplitRow { Children = { new Border { MinWidth = 50, Height = 30 }, new Border { Width = 100, Height = 30 } } };
        row.Measure(new Size(width, double.PositiveInfinity));
        Assert.Equal(height, row.DesiredSize.Height);
    });

    /// <summary>A page 300 high whose list keeps what is left under 250 of other content.</summary>
    private static (PageScroller Page, Border List, TextBlock Status, PinnedStatus Pinned, HwndSource Source) ShowPage()
    {
        var other = new Border { Height = 250 };
        var list = new Border();
        var status = new TextBlock { Text = "Mod installed." };
        PinnedStatus.SetIsSource(status, true);
        Grid.SetRow(list, 1);
        Grid.SetRow(status, 2);
        var grid = new Grid { Children = { other, list, status } };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var page = new PageScroller { Content = grid };
        var pinned = new PinnedStatus { Page = page };
        DockPanel.SetDock(pinned, Dock.Bottom);
        var root = new DockPanel { Width = 400, Height = 300, Children = { pinned, page } };
        // A source without a visible window: the page is laid out and loaded, and nothing is shown.
        var source = new HwndSource(0, 0, 0, 0, 0, "layout test", IntPtr.Zero) { RootVisual = root };
        Settle();
        return (page, list, status, pinned, source);
    }

    private static void ChooseLargerText(PageScroller page, FrameworkElement list, double keep)
    {
        ((FrameworkElement)page.Parent).Resources["KeepHeight"] = keep;
        PageScroller.SetKeepHeight(list, keep);
        Settle();
    }

    [Fact]
    public void A_page_that_is_already_open_makes_room_when_larger_text_is_chosen() => OnUiThread(() =>
    {
        var (page, list, _, _, source) = ShowPage();
        using (source)
        {
            Assert.Equal(0, page.ScrollableHeight);
            ChooseLargerText(page, list, keep: 120);
            Assert.InRange(list.ActualHeight, 119, 121);
            Assert.True(page.ScrollableHeight > 0);
        }
    });

    [Fact]
    public void A_status_that_scrolled_out_of_view_is_repeated_for_the_eyes_only() => OnUiThread(() =>
    {
        var (page, list, _, pinned, source) = ShowPage();
        using (source)
        {
            Assert.False(pinned.IsVisible);

            ChooseLargerText(page, list, keep: 120);
            Assert.True(pinned.IsVisible);
            Assert.Equal("Mod installed.", pinned.Text);
            Assert.Null(UIElementAutomationPeer.CreatePeerForElement(pinned.Child));

            page.ScrollToBottom();
            Settle();
            Assert.False(pinned.IsVisible);
        }
    });

    [Theory]
    [InlineData(12, 1.0, 12)]
    [InlineData(12, 1.5, 18)]
    [InlineData(18, 1.0, 18)]
    [InlineData(18, 1.25, 18)]
    [InlineData(18, 2.0, 24)]
    public void A_larger_choice_never_makes_text_smaller(double windowsSize, double scale, double expected) =>
        Assert.Equal(expected, DisplaySettingsService.BodyTextSize(windowsSize, scale));

    private static void Settle()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void OnUiThread(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
