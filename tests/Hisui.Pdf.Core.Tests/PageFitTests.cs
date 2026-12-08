using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Issue 75: after rotating a page, fit width kept measuring the page's unrotated width, so a page turned
/// sideways was fitted by the wrong side. The viewer lays the page out turned, so the fit must use the turned size.</summary>
public class PageFitTests
{
    // An A4 portrait render at 150 DPI, a 1000 x 700 viewport and the viewer's 36 px padding.
    private const double W = 1240, H = 1754, VW = 1000, VH = 700, Pad = 36;

    [Fact]
    public void FitWidth_Upright_FitsTheWidth()
    {
        var zoom = PageFit.Zoom(PageFitMode.Width, W, H, 0, VW, VH, Pad);

        Assert.Equal((VW - Pad) / W, zoom);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(270)]
    [InlineData(-90)]
    public void FitWidth_TurnedSideways_FitsThePageHeightAcross(double rotation)
    {
        var zoom = PageFit.Zoom(PageFitMode.Width, W, H, rotation, VW, VH, Pad);

        Assert.NotNull(zoom);
        Assert.Equal(VW - Pad, H * zoom.Value, precision: 9); // the shown width is the page's height
    }

    [Theory]
    [InlineData(90)]
    [InlineData(270)]
    public void FitHeight_TurnedSideways_FitsThePageWidthDown(double rotation)
    {
        var zoom = PageFit.Zoom(PageFitMode.Height, W, H, rotation, VW, VH, Pad);

        Assert.NotNull(zoom);
        Assert.Equal(VH - Pad, W * zoom.Value, precision: 9);
    }

    [Fact]
    public void UpsideDown_FitsLikeUpright()
    {
        Assert.Equal(PageFit.Zoom(PageFitMode.Width, W, H, 0, VW, VH, Pad), PageFit.Zoom(PageFitMode.Width, W, H, 180, VW, VH, Pad));
        Assert.Equal(PageFit.Zoom(PageFitMode.Height, W, H, 0, VW, VH, Pad), PageFit.Zoom(PageFitMode.Height, W, H, 180, VW, VH, Pad));
    }

    [Fact]
    public void NothingToFit_ReturnsNull()
    {
        Assert.Null(PageFit.Zoom(PageFitMode.None, W, H, 0, VW, VH, Pad));
        Assert.Null(PageFit.Zoom(PageFitMode.Width, 0, 0, 0, VW, VH, Pad));   // no page shown yet
        Assert.Null(PageFit.Zoom(PageFitMode.Height, W, H, 0, VW, 0, Pad));  // viewport not laid out (hidden scroller)
    }
}
