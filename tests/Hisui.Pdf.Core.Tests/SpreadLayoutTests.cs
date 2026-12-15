using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Two-page view: pairing (cover alone or not), page-to-spread mapping both ways, and the side-by-side layout.</summary>
public class SpreadLayoutTests
{
    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(0, true, 0)]
    [InlineData(1, false, 1)]
    [InlineData(1, true, 1)]
    [InlineData(2, false, 1)]
    [InlineData(2, true, 2)]
    [InlineData(3, false, 2)]
    [InlineData(3, true, 2)]
    [InlineData(4, false, 2)]
    [InlineData(4, true, 3)]
    [InlineData(7, false, 4)]
    [InlineData(7, true, 4)]
    public void Count_ByPageCountAndCover(int pages, bool cover, int expected)
    {
        Assert.Equal(expected, SpreadLayout.Count(pages, cover));
        Assert.Equal(expected, SpreadLayout.Build(pages, cover).Count);
    }

    [Fact]
    public void WithoutCover_PairsOddWithEven()
    {
        Assert.Equal([new Spread(0, 2), new Spread(2, 2), new Spread(4, 1)], SpreadLayout.Build(5, coverAlone: false));
    }

    [Fact]
    public void WithCover_FirstPageAloneThenPairs()
    {
        Assert.Equal([new Spread(0, 1), new Spread(1, 2), new Spread(3, 2)], SpreadLayout.Build(5, coverAlone: true));
        Assert.Equal([new Spread(0, 1), new Spread(1, 2), new Spread(3, 1)], SpreadLayout.Build(4, coverAlone: true));
    }

    [Fact]
    public void SinglePage_IsOneSpreadEitherWay()
    {
        Assert.Equal([new Spread(0, 1)], SpreadLayout.Build(1, coverAlone: false));
        Assert.Equal([new Spread(0, 1)], SpreadLayout.Build(1, coverAlone: true));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    [InlineData(9, false)]
    [InlineData(9, true)]
    public void IndexToSpreadAndBack_CoversEveryPageOnce(int pages, bool cover)
    {
        var seen = new List<int>();
        for (var s = 0; s < SpreadLayout.Count(pages, cover); s++)
        {
            var spread = SpreadLayout.Get(s, pages, cover);
            Assert.InRange(spread.Count, 1, 2);
            for (var p = spread.First; p <= spread.Last; p++)
            {
                Assert.Equal(s, SpreadLayout.SpreadOf(p, pages, cover));
                Assert.True(spread.Contains(p));
                seen.Add(p);
            }
        }
        Assert.Equal(Enumerable.Range(0, pages), seen);
    }

    [Fact]
    public void OutOfRange_IsRejected()
    {
        Assert.Equal(-1, SpreadLayout.SpreadOf(-1, 4, false));
        Assert.Equal(-1, SpreadLayout.SpreadOf(4, 4, false));
        Assert.Equal(-1, SpreadLayout.SpreadOf(0, 0, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpreadLayout.Get(2, 4, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpreadLayout.Get(0, 0, false));
    }

    [Fact]
    public void StepFrom_MovesBySpread()
    {
        // cover: [0] [1,2] [3,4] [5]
        Assert.Equal(1, SpreadLayout.StepFrom(0, +1, 6, true));
        Assert.Equal(3, SpreadLayout.StepFrom(2, +1, 6, true)); // from the right page of a spread
        Assert.Equal(1, SpreadLayout.StepFrom(4, -1, 6, true));
        Assert.Equal(0, SpreadLayout.StepFrom(2, -1, 6, true));
        Assert.Equal(-1, SpreadLayout.StepFrom(5, +1, 6, true));
        Assert.Equal(-1, SpreadLayout.StepFrom(0, -1, 6, true));
        // no cover: [0,1] [2,3] [4,5]
        Assert.Equal(2, SpreadLayout.StepFrom(1, +1, 6, false));
        Assert.Equal(0, SpreadLayout.StepFrom(3, -1, 6, false));
    }

    [Fact]
    public void Arrange_MixedSizes_CentredSideBySideWithoutOverlap()
    {
        var (width, height, slots) = SpreadLayout.Arrange([(400, 600), (300, 200)], gap: 12);

        Assert.Equal(712, width);
        Assert.Equal(600, height);
        Assert.Equal(new SpreadSlot(0, 0, 400, 600), slots[0]);
        Assert.Equal(new SpreadSlot(412, 200, 300, 200), slots[1]); // vertically centred on the taller page
        Assert.True(slots[0].X + slots[0].Width <= slots[1].X);
    }

    [Fact]
    public void Arrange_OnePage_HasNoGap()
    {
        var (width, height, slots) = SpreadLayout.Arrange([(400, 600)], gap: 12);

        Assert.Equal(400, width);
        Assert.Equal(600, height);
        Assert.Equal(new SpreadSlot(0, 0, 400, 600), Assert.Single(slots));
    }

    [Fact]
    public void Measure_TurnedPage_UsesItsShownSize()
    {
        // A4 portrait next to an A4 page turned sideways: the turned one is wide and short.
        var (width, height, fixedWidth) = SpreadLayout.Measure([new SpreadPage(595, 842, 0), new SpreadPage(595, 842, 90)], gap: 12);

        Assert.Equal(595 + 842, width);
        Assert.Equal(842, height);
        Assert.Equal(12, fixedWidth);
    }
}
