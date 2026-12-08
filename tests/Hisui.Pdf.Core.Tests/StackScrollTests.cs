using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>A re-fit on resize changes the zoom of the continuous stack: the page and the spot on it at the top of the
/// viewport must stay there (the margin and the gaps between pages do not zoom).</summary>
public class StackScrollTests
{
    private const double Leading = 16, Gap = 12;
    private static readonly double[] Heights = [1000, 1000, 500, 1000]; // unzoomed; a short page third

    [Fact]
    public void MidPage_KeepsTheSameFractionOfTheSamePage()
    {
        // zoom 1: page 1 spans 1028..2028; offset 1528 is half-way down it.
        var anchor = StackScroll.Find(1528, 1.0, Heights, Leading, Gap);
        Assert.Equal(new StackAnchor(1, 0.5, false), anchor);

        var offset = StackScroll.Rescale(1528, 1.0, 0.5, Heights, Leading, Gap);

        Assert.Equal(Leading + (500 + Gap) + 250, offset, precision: 9); // half-way down page 1 at zoom 0.5
    }

    [Fact]
    public void Rescale_IsNotAPlainRatio_GapsDoNotZoom()
    {
        var offset = StackScroll.Rescale(3000, 1.0, 2.0, Heights, Leading, Gap);

        Assert.NotEqual(6000, offset, precision: 6);
        // At zoom 1, 3000 is in page 3 (from 2552): 448 px in, 0.448 of it. At zoom 2 page 3 starts at 16 + 2012*2 + 1000 + 12.
        Assert.Equal(16 + (2000 + 12) * 2 + (1000 + 12) + 0.448 * 2000, offset, precision: 6);
    }

    [Fact]
    public void InGap_StaysInTheSameGap()
    {
        var anchor = StackScroll.Find(1022, 1.0, Heights, Leading, Gap); // page 0 ends at 1016
        Assert.Equal(new StackAnchor(0, 6, true), anchor);

        Assert.Equal(16 + 2000 + 6, StackScroll.Rescale(1022, 1.0, 2.0, Heights, Leading, Gap), precision: 9);
    }

    [Fact]
    public void Top_StaysAtTheTop()
    {
        Assert.Equal(0, StackScroll.Rescale(0, 1.0, 3.0, Heights, Leading, Gap));
        Assert.Equal(10, StackScroll.Rescale(10, 1.0, 3.0, Heights, Leading, Gap)); // inside the leading margin
    }

    [Fact]
    public void RoundTrip_ReturnsTheOriginalOffset()
    {
        foreach (var offset in new[] { 0.0, 15, 16, 500, 1016, 1027, 2400, 2560, 4000 })
        {
            var there = StackScroll.Rescale(offset, 1.0, 1.7, Heights, Leading, Gap);
            Assert.Equal(offset, StackScroll.Rescale(there, 1.7, 1.0, Heights, Leading, Gap), precision: 6);
        }
    }

    [Fact]
    public void OffsetInItem_MeasuresFromTheItemTop()
    {
        Assert.Equal(250, StackScroll.OffsetInItem(new StackAnchor(1, 0.5, false), 1000, 0.5));
        Assert.Equal(506, StackScroll.OffsetInItem(new StackAnchor(1, 6, true), 1000, 0.5));
    }

    [Fact]
    public void EmptyStack_KeepsTheMargin()
    {
        Assert.Equal(new StackAnchor(-1, 16, false), StackScroll.Find(100, 1.0, [], Leading, Gap));
        Assert.Equal(16, StackScroll.Rescale(100, 1.0, 2.0, [], Leading, Gap));
    }
}
