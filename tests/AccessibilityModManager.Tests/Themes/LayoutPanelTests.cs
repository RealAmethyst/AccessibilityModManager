using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using AccessibilityModManager.App.Controls;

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
