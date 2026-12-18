using Avalonia;
using Hisui.Pdf.App.Views;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The pages-and-zoom bar can be dragged over the page: its centre is kept as a fraction of the page area,
/// and the bar always stays inside it (after a resize, a collapse or a drag past the edge).</summary>
public class ViewBarPlacementTests
{
    private static readonly Size Area = new(1000, 600);
    private static readonly Size Bar = new(400, 40);

    [Fact]
    public void Centre_fraction_round_trips()
    {
        var topLeft = new Point(100, 200);
        var centre = ViewBarPlacement.CentreFraction(topLeft, Area, Bar);
        Assert.Equal(0.3, centre.X, 6);
        Assert.Equal(220.0 / 600, centre.Y, 6);
        var back = ViewBarPlacement.TopLeft(centre, Area, Bar);
        Assert.Equal(topLeft.X, back.X, 6);
        Assert.Equal(topLeft.Y, back.Y, 6);
    }

    [Fact]
    public void A_drag_past_the_edge_stops_inside()
    {
        var p = ViewBarPlacement.Clamp(new Point(900, -50), Area, Bar);
        Assert.Equal(new Point(Area.Width - Bar.Width - ViewBarPlacement.Inset, ViewBarPlacement.Inset), p);
    }

    [Fact]
    public void A_smaller_window_keeps_the_bar_inside()
    {
        var p = ViewBarPlacement.TopLeft(new Point(1, 1), new Size(500, 300), Bar);
        Assert.Equal(new Point(500 - 400 - ViewBarPlacement.Inset, 300 - 40 - ViewBarPlacement.Inset), p);
    }

    [Fact]
    public void An_area_smaller_than_the_bar_pins_it_top_left()
    {
        var p = ViewBarPlacement.TopLeft(new Point(0.5, 0.5), new Size(200, 20), Bar);
        Assert.Equal(new Point(ViewBarPlacement.Inset, ViewBarPlacement.Inset), p);
    }
}
