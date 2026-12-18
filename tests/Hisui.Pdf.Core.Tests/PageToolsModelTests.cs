using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Crop mapping, page label ranges and page permutations (the testable logic behind the page tools).</summary>
public class PageToolsModelTests
{
    // ── PageCrop ────────────────────────────────────────────────────────────

    private static readonly PageBox Visible = new(0, 0, 600, 800);
    private static readonly PageMargins Margins = new(Left: 10, Top: 20, Right: 30, Bottom: 40);

    [Theory]
    [InlineData(0, 10, 40, 570, 780)]
    [InlineData(90, 20, 10, 560, 770)]
    [InlineData(180, 30, 20, 590, 760)]
    [InlineData(270, 40, 30, 580, 790)]
    public void FromMargins_MapsDisplayedMarginsToTheRawBox(int rotation, double x1, double y1, double x2, double y2)
    {
        Assert.Equal(new PageBox(x1, y1, x2, y2), PageCrop.FromMargins(Visible, rotation, Margins));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(-90)]
    public void FromMargins_AgreesWithTheViewerTransform(int rotation)
    {
        // Independent check: the displayed rect [L, T, W-R, H-B] taken to raw space with the same visual→raw transform
        // the annotation code uses (PDF /Rotate is clockwise) must be the crop box.
        var visible = new PageBox(50, 70, 650, 870); // an offset origin, as CropBoxes have
        var r = ((rotation % 360) + 360) % 360;
        var (vw, vh) = r is 90 or 270 ? (visible.Height, visible.Width) : (visible.Width, visible.Height);
        var (ax, ay) = ToRaw(visible, r, Margins.Left, Margins.Top);
        var (bx, by) = ToRaw(visible, r, vw - Margins.Right, vh - Margins.Bottom);

        Assert.Equal(PageBox.FromCorners(ax, ay, bx, by), PageCrop.FromMargins(visible, rotation, Margins));

        static (double, double) ToRaw(PageBox box, int rotation, double vx, double vy)
        {
            double w = box.Width, h = box.Height;
            var (tx, ty) = rotation switch
            {
                90 => (vy, h - vx),
                180 => (w - vx, h - vy),
                270 => (w - vy, vx),
                _ => (vx, vy),
            };
            return (box.X1 + tx, box.Y1 + h - ty);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void ToMargins_InvertsFromMargins(int rotation)
    {
        var crop = PageCrop.FromMargins(Visible, rotation, Margins)!.Value;
        Assert.Equal(Margins, PageCrop.ToMargins(Visible, rotation, crop));
    }

    [Fact]
    public void FromMargins_RejectsMarginsThatLeaveNothing_AndIgnoresNegativeOnes()
    {
        Assert.Null(PageCrop.FromMargins(Visible, 0, new PageMargins(300, 0, 300, 0)));
        Assert.Null(PageCrop.FromMargins(Visible, 90, new PageMargins(0, 300, 0, 300)));
        Assert.Equal(Visible, PageCrop.FromMargins(Visible, 0, new PageMargins(-5, -5, -5, -5)));
    }

    [Theory]
    [InlineData(0, 10.0 / 600, 20.0 / 800, 1 - 30.0 / 600, 1 - 40.0 / 800)]
    [InlineData(90, 10.0 / 800, 20.0 / 600, 1 - 30.0 / 800, 1 - 40.0 / 600)]
    public void ToFraction_PlacesTheCropOnTheRenderedPage(int rotation, double left, double top, double right, double bottom)
    {
        var crop = PageCrop.FromMargins(Visible, rotation, Margins)!.Value;
        var f = PageCrop.ToFraction(Visible, rotation, crop);
        Assert.Equal(left, f.Left, 9);
        Assert.Equal(top, f.Top, 9);
        Assert.Equal(right, f.Right, 9);
        Assert.Equal(bottom, f.Bottom, 9);
    }

    // ── PageLabelRanges ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(PageLabelStyle.Decimal, 4, "4")]
    [InlineData(PageLabelStyle.RomanUpper, 1994, "MCMXCIV")]
    [InlineData(PageLabelStyle.RomanLower, 4, "iv")]
    [InlineData(PageLabelStyle.LettersUpper, 1, "A")]
    [InlineData(PageLabelStyle.LettersUpper, 26, "Z")]
    [InlineData(PageLabelStyle.LettersUpper, 27, "AA")]
    [InlineData(PageLabelStyle.LettersLower, 54, "bbb")]
    [InlineData(PageLabelStyle.None, 7, "")]
    // Past the point where they stop being readable (and start growing without bound), roman and letters go decimal.
    [InlineData(PageLabelStyle.RomanUpper, 3999, "MMMCMXCIX")]
    [InlineData(PageLabelStyle.RomanUpper, 4000, "4000")]
    [InlineData(PageLabelStyle.RomanLower, int.MaxValue, "2147483647")]
    [InlineData(PageLabelStyle.LettersUpper, 260, "ZZZZZZZZZZ")]
    [InlineData(PageLabelStyle.LettersLower, 261, "261")]
    [InlineData(PageLabelStyle.LettersUpper, 2_000_000_000, "2000000000")]
    public void FormatNumber_FollowsThePdfStyles(PageLabelStyle style, int number, string expected)
    {
        Assert.Equal(expected, PageLabelRanges.FormatNumber(style, number));
    }

    [Fact]
    public void NumberAt_ContinuesTheCoveringRange_OrIsThePageNumber()
    {
        IReadOnlyList<PageLabelRange> ranges = [new(0, PageLabelStyle.RomanLower), new(3, PageLabelStyle.Decimal, "A-", 8)];

        Assert.Equal(3, PageLabelRanges.NumberAt(ranges, 2));  // iii
        Assert.Equal(8, PageLabelRanges.NumberAt(ranges, 3));  // A-8
        Assert.Equal(10, PageLabelRanges.NumberAt(ranges, 5)); // A-10: re-labelling from here keeps the numbering
        Assert.Equal(5, PageLabelRanges.NumberAt([], 4));
        Assert.Equal(int.MaxValue + 1L, PageLabelRanges.NumberAt([new(0, PageLabelStyle.Decimal, "", int.MaxValue)], 1)); // no overflow
    }

    [Fact]
    public void Format_UsesTheRangeCoveringThePage()
    {
        IReadOnlyList<PageLabelRange> ranges =
        [
            new(0, PageLabelStyle.None, "Cover"),
            new(1, PageLabelStyle.RomanLower),
            new(3, PageLabelStyle.Decimal, "A-", 8),
        ];
        Assert.Equal(["Cover", "i", "ii", "A-8", "A-9"], Enumerable.Range(0, 5).Select(i => PageLabelRanges.Format(ranges, i)));
        Assert.Equal("3", PageLabelRanges.Format([], 2));
    }

    [Fact]
    public void Normalize_SortsDropsOutOfRangeAndRedundantRanges_AndStartsAtTheFirstPage()
    {
        var ranges = PageLabelRanges.Normalize(
        [
            new(5, PageLabelStyle.Decimal, "", 4),    // continues the decimal range from page 2: dropped
            new(2, PageLabelStyle.Decimal),
            new(9, PageLabelStyle.RomanUpper),         // past the last page: dropped
            new(7, PageLabelStyle.RomanLower, "x", 0), // numbers from 1
            new(7, PageLabelStyle.RomanLower, "", 0),  // same start: the later one wins
        ], 8);

        Assert.Equal(
        [
            new PageLabelRange(0, PageLabelStyle.Decimal), // pages before the first range: plain numbers
            new PageLabelRange(2, PageLabelStyle.Decimal),
            new PageLabelRange(7, PageLabelStyle.RomanLower),
        ], ranges);
        Assert.Empty(PageLabelRanges.Normalize([new(0, PageLabelStyle.Decimal), new(3, PageLabelStyle.Decimal, "", 4)], 8));
        Assert.Empty(PageLabelRanges.Normalize([new(0, PageLabelStyle.RomanLower)], 0));
    }

    [Fact]
    public void Apply_LabelsTheRange_AndThePagesAfterItKeepTheirLabels()
    {
        // 1 2 3 4 5 6 → i ii iii 4 5 6, then pages 2-3 as "App-1, App-2"
        var ranges = PageLabelRanges.Apply([], 6, 0, 2, PageLabelStyle.RomanLower, "", 1);
        Assert.Equal("i ii iii 4 5 6", Labels(ranges, 6));

        ranges = PageLabelRanges.Apply(ranges, 6, 1, 2, PageLabelStyle.Decimal, "App-", 1);
        Assert.Equal("i App-1 App-2 4 5 6", Labels(ranges, 6));

        // Back to plain numbers everywhere: no ranges left.
        Assert.Empty(PageLabelRanges.Apply(ranges, 6, 0, 5, PageLabelStyle.Decimal, "", 1));
    }

    [Fact]
    public void Apply_AfterAHostileStartNumber_DoesNotOverflow()
    {
        // A file's /St of int.MaxValue - 1: the range kept after the relabelled page continues it, capped (no wrap to 1).
        IReadOnlyList<PageLabelRange> ranges = [new(0, PageLabelStyle.Decimal, "", int.MaxValue - 1)];

        var applied = PageLabelRanges.Apply(ranges, 4, 0, 1, PageLabelStyle.RomanLower, "", 1);

        Assert.Equal(new PageLabelRange(2, PageLabelStyle.Decimal, "", int.MaxValue - 1), applied[^1]);
    }

    [Fact]
    public void AfterRemoveInsertReplace_KeepRangesOnTheirPages()
    {
        IReadOnlyList<PageLabelRange> ranges = [new(0, PageLabelStyle.RomanLower), new(3, PageLabelStyle.Decimal)];
        Assert.Equal("i ii iii 1 2 3", Labels(ranges, 6));

        Assert.Equal("i ii 1 2 3", Labels(PageLabelRanges.AfterRemove(ranges, [0], 6), 5));
        Assert.Equal("i ii iii 1", Labels(PageLabelRanges.AfterRemove(ranges, [3, 4], 6), 4));
        Assert.Equal("i ii iii", Labels(PageLabelRanges.AfterRemove(ranges, [3, 4, 5], 6), 3));
        Assert.Equal("i ii iii iv v 1 2 3", Labels(PageLabelRanges.AfterInsert(ranges, 3, 2, 6), 8));
        Assert.Equal("i ii iii 1 2 3 4", Labels(PageLabelRanges.AfterInsert(ranges, 4, 1, 6), 7));
        Assert.Equal("i ii iii 1 2 3", Labels(PageLabelRanges.AfterReplace(ranges, 2, 2, 2, 6), 6));
        Assert.Equal("i ii iii iv 1 2 3", Labels(PageLabelRanges.AfterReplace(ranges, 2, 1, 2, 6), 7));
        Assert.Equal("i ii 1 2", Labels(PageLabelRanges.AfterReplace(ranges, 1, 3, 1, 6), 4));
    }

    private static string Labels(IReadOnlyList<PageLabelRange> ranges, int count) =>
        string.Join(" ", Enumerable.Range(0, count).Select(i => PageLabelRanges.Format(ranges, i)));

    // ── PageOrder ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(new[] { 1, 3 }, 0, new[] { 1, 3, 0, 2, 4 }, new[] { 0, 1 })]
    [InlineData(new[] { 1, 3 }, 5, new[] { 0, 2, 4, 1, 3 }, new[] { 3, 4 })]
    [InlineData(new[] { 0 }, 3, new[] { 1, 2, 0, 3, 4 }, new[] { 2 })]
    [InlineData(new[] { 2, 3 }, 3, new[] { 0, 1, 2, 3, 4 }, new[] { 2, 3 })]
    public void MoveBlock_PutsTheSelectionBeforeTheTarget(int[] selection, int insertBefore, int[] order, int[] moved)
    {
        var result = PageOrder.MoveBlock(5, selection, insertBefore);
        Assert.Equal(order, result.Order);
        Assert.Equal(moved, result.Moved);
    }

    [Fact]
    public void Shift_StopsAtTheEdges_AndValidates()
    {
        Assert.Equal([0, 1, 2], PageOrder.Shift(3, [0], -1).Order);
        Assert.Equal([1, 0, 2], PageOrder.Shift(3, [0], +1).Order);
        Assert.Equal([0, 2, 1], PageOrder.Shift(3, [1], +1).Order);
        Assert.Equal([0, 1, 2], PageOrder.Shift(3, [1, 2], +1).Order); // a block against the edge stays
        Assert.Throws<ArgumentOutOfRangeException>(() => PageOrder.Shift(3, [3], -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageOrder.MoveBlock(3, [-1], 0));
    }

    // Applies the moves as ObservableCollection.Move does (remove, then insert) and checks the result is the order.
    private static int ApplyMoves(IReadOnlyList<int> order)
    {
        var list = Enumerable.Range(0, order.Count).ToList();
        var moves = PageOrder.Moves(order);
        foreach (var (from, to) in moves)
        {
            var item = list[from];
            list.RemoveAt(from);
            list.Insert(to, item);
        }
        Assert.Equal(order, list);
        return moves.Count;
    }

    [Fact]
    public void Moves_MoveABlockOnce_PerPageOfTheBlock()
    {
        Assert.Equal(0, ApplyMoves([0, 1, 2]));
        Assert.Equal(0, ApplyMoves([]));
        Assert.Equal(1, ApplyMoves(PageOrder.MoveBlock(500, [0], 500).Order)); // first page to the end: was 499 moves
        Assert.Equal(1, ApplyMoves(PageOrder.MoveBlock(500, [499], 0).Order));
        Assert.Equal(3, ApplyMoves(PageOrder.MoveBlock(500, [10, 11, 12], 400).Order));
        Assert.Equal(2, ApplyMoves(PageOrder.MoveBlock(500, [3, 250], 100).Order));
        Assert.Equal(3, ApplyMoves(PageOrder.Shift(500, [0, 9, 99, 499], +1).Order)); // the last one stays put
        Assert.Equal(4, ApplyMoves([4, 3, 2, 1, 0]));
    }

    [Fact]
    public void Moves_ReachAnyOrder_WithTheFewestMoves()
    {
        var random = new Random(80);
        for (var round = 0; round < 200; round++)
        {
            var order = Enumerable.Range(0, random.Next(1, 40)).OrderBy(_ => random.Next()).ToList();
            var count = ApplyMoves(order);
            // The fewest moves is the page count less the longest run already in increasing order (checked in O(n^2)).
            var best = new int[order.Count];
            for (var i = 0; i < order.Count; i++)
            {
                best[i] = 1;
                for (var j = 0; j < i; j++) if (order[j] < order[i]) best[i] = Math.Max(best[i], best[j] + 1);
            }
            Assert.Equal(order.Count - best.Max(), count);
        }
    }
}
