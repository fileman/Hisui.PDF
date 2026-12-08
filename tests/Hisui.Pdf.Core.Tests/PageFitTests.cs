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
        Assert.Null(PageFit.Zoom(PageFitMode.Page, W, H, 0, VW, 0, Pad));
        Assert.Null(PageFit.Zoom(PageFitMode.Page, [], 12, VW, VH, Pad));    // empty spread
    }

    // ── Fit page ──────────────────────────────────────────────────────────────

    [Fact]
    public void FitPage_TallPage_FitsTheHeight()
    {
        var zoom = PageFit.Zoom(PageFitMode.Page, W, H, 0, VW, VH, Pad);

        Assert.Equal((VH - Pad) / H, zoom); // the height is the tighter side in a landscape viewport
    }

    [Fact]
    public void FitPage_WidePage_FitsTheWidth()
    {
        const double wide = 2000, low = 600; // a banner page, wider than the viewport's ratio
        var zoom = PageFit.Zoom(PageFitMode.Page, wide, low, 0, VW, VH, Pad);

        Assert.NotNull(zoom);
        Assert.Equal(VW - Pad, wide * zoom.Value, precision: 9);
        Assert.True(low * zoom.Value <= VH - Pad);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void FitPage_AnyTurn_WholePageVisible(double rotation)
    {
        var zoom = PageFit.Zoom(PageFitMode.Page, W, H, rotation, VW, VH, Pad)!.Value;
        var (shownW, shownH) = PageFit.IsSideways(rotation) ? (H, W) : (W, H);

        Assert.True(shownW * zoom <= VW - Pad + 1e-9);
        Assert.True(shownH * zoom <= VH - Pad + 1e-9);
        Assert.True(Math.Abs(shownW * zoom - (VW - Pad)) < 1e-9 || Math.Abs(shownH * zoom - (VH - Pad)) < 1e-9); // one side touches
    }

    // ── Two-page spread ───────────────────────────────────────────────────────

    private const double Gap = 12;

    [Fact]
    public void FitWidth_Spread_FitsBothPagesAndTheGap()
    {
        var zoom = PageFit.Zoom(PageFitMode.Width, [new SpreadPage(W, H, 0), new SpreadPage(W, H, 0)], Gap, VW, VH, Pad);

        Assert.NotNull(zoom);
        Assert.Equal(VW - Pad, 2 * W * zoom.Value + Gap, precision: 9); // the gap does not zoom
    }

    [Fact]
    public void FitPage_Spread_MixedSizesAndTurn_WholeSpreadVisible()
    {
        SpreadPage[] pages = [new(W, H, 0), new(W, H, 90)]; // portrait + a page turned sideways
        var zoom = PageFit.Zoom(PageFitMode.Page, pages, Gap, VW, VH, Pad)!.Value;

        Assert.True((W + H) * zoom + Gap <= VW - Pad + 1e-9);
        Assert.True(H * zoom <= VH - Pad + 1e-9); // the taller (portrait) page sets the height
    }

    [Fact]
    public void FitHeight_Spread_FitsTheTallestPage()
    {
        var zoom = PageFit.Zoom(PageFitMode.Height, [new SpreadPage(W, H, 0), new SpreadPage(W, H / 2, 0)], Gap, VW, VH, Pad);

        Assert.Equal((VH - Pad) / H, zoom);
    }

    [Fact]
    public void Spread_OfOnePage_FitsLikeTheSinglePage()
    {
        foreach (var mode in new[] { PageFitMode.Width, PageFitMode.Height, PageFitMode.Page })
            Assert.Equal(PageFit.Zoom(mode, W, H, 90, VW, VH, Pad), PageFit.Zoom(mode, [new SpreadPage(W, H, 90)], Gap, VW, VH, Pad));
    }
}
