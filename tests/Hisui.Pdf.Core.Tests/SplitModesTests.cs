using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>The split modes: by typed ranges, every N pages, at the top-level bookmarks, by maximum size.</summary>
public class SplitModesTests
{
    private readonly PdfPageService _pages = new();
    private readonly PdfNavigationService _navigation = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── Ranges: parsing ──────────────────────────────────────────────────────

    [Fact]
    public void ParseRanges_ReadsRangesAndSinglePagesInTheOrderTyped()
    {
        var spans = SplitPlan.ParseRanges("1-3, 4-10; 12", 12);

        Assert.Equal([new PageSpan(0, 2), new PageSpan(3, 9), new PageSpan(11, 11)], spans);
    }

    [Theory]
    [InlineData("1 - 3 , 5", 0, 2, 4, 4)]
    [InlineData("  10-4 ", 3, 9, -1, -1)] // reversed: read as 4-10
    public void ParseRanges_ToleratesSpacesAroundADashAndReversedRanges(string text, int a, int b, int c, int d)
    {
        var spans = SplitPlan.ParseRanges(text, 10)!;

        Assert.Equal(new PageSpan(a, b), spans[0]);
        if (c >= 0) Assert.Equal(new PageSpan(c, d), spans[1]);
        else Assert.Single(spans);
    }

    [Fact]
    public void ParseRanges_KeepsOverlappingAndRepeatedRanges()
    {
        Assert.Equal([new PageSpan(0, 4), new PageSpan(2, 6), new PageSpan(0, 4)], SplitPlan.ParseRanges("1-5, 3-7, 1-5", 10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1-")]
    [InlineData("-3")]
    [InlineData("1-x")]
    [InlineData("0")]
    [InlineData("0-3")]
    [InlineData("11")]
    [InlineData("1-11")]
    [InlineData("1-3, 99")]
    [InlineData("1,,,x")]
    [InlineData("+2")]
    [InlineData("1-2-3")]
    [InlineData("1-2000000000")]
    public void ParseRanges_BadInput_IsNull(string? text) => Assert.Null(SplitPlan.ParseRanges(text, 10));

    [Fact]
    public void ParseRanges_AnEmptyDocument_IsNull() => Assert.Null(SplitPlan.ParseRanges("1", 0));

    // ── Ranges: the files ────────────────────────────────────────────────────

    [Fact]
    public async Task SplitRanges_MakesOneFilePerRange_WithThosePages()
    {
        var pdf = PdfFixtureBuilder.Create(10);

        var files = await _pages.SplitRangesAsync(pdf, SplitPlan.ParseRanges("1-3, 4-10, 5", 10)!, Ct);

        Assert.Equal(new[] { 3, 7, 1 }, await Counts(files));
    }

    [Fact]
    public async Task SplitRanges_PartsThatCoverTheWholeDocument_KeepEveryPage()
    {
        var pdf = PdfFixtureBuilder.Create(4);

        var files = await _pages.SplitRangesAsync(pdf, [new PageSpan(0, 3)], Ct);

        Assert.Equal(new[] { 4 }, await Counts(files));
    }

    [Fact]
    public async Task SplitRanges_OutOfRangeOrEmptyParts_Throw()
    {
        var pdf = PdfFixtureBuilder.Create(3);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _pages.SplitRangesAsync(pdf, [new PageSpan(1, 3)], Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _pages.SplitRangesAsync(pdf, [new PageSpan(-1, 1)], Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _pages.SplitRangesAsync(pdf, [new PageSpan(2, 1)], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _pages.SplitRangesAsync(pdf, [], Ct));
    }

    [Fact]
    public void FileNames_AreByPages_PaddedAndUnique()
    {
        var names = SplitPlan.FileNames([new PageSpan(0, 2), new PageSpan(3, 3), new PageSpan(0, 2)], 12);

        Assert.Equal(["pagine-001-003.pdf", "pagine-004.pdf", "pagine-001-003-2.pdf"], names);
    }

    [Fact]
    public void FileNames_OnePageSpansOnly_AreCalledPagina()
    {
        Assert.Equal(["pagina-001.pdf", "pagina-002.pdf"], SplitPlan.FileNames([new PageSpan(0, 0), new PageSpan(1, 1)], 2));
    }

    [Fact]
    public void FileNames_SortInPageOrder_WhateverTheirLength()
    {
        var spans = SplitPlan.Every(23, 4);
        var names = SplitPlan.FileNames(spans, 23);

        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        Assert.Equal("pagine-021-023.pdf", names[^1]);
        Assert.Equal("pagine-023.pdf", SplitPlan.FileNames([new PageSpan(0, 1), new PageSpan(22, 22)], 23)[1]);
    }

    [Fact]
    public void FileNames_PaddingGrowsWithThePageCount()
    {
        Assert.Equal(["pagina-0001.pdf"], SplitPlan.FileNames([new PageSpan(0, 0)], 1500));
    }

    // ── Every N pages ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(10, 3, new[] { 3, 3, 3, 1 })]
    [InlineData(6, 3, new[] { 3, 3 })]
    [InlineData(2, 5, new[] { 2 })]
    [InlineData(4, 1, new[] { 1, 1, 1, 1 })]
    public async Task Every_ChunksTheDocument_AndNamesFollowThePages(int pageCount, int perFile, int[] expected)
    {
        var spans = SplitPlan.Every(pageCount, perFile);
        var files = await _pages.SplitEveryAsync(PdfFixtureBuilder.Create(pageCount), perFile, Ct);

        Assert.Equal(expected, spans.Select(s => s.Count));
        Assert.Equal(expected, await Counts(files));
        Assert.Equal(spans.Count, SplitPlan.FileNames(spans, pageCount).Distinct().Count());
    }

    [Fact]
    public void Every_NotAPositiveCount_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SplitPlan.Every(5, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SplitPlan.Every(5, -2));
    }

    // ── Bookmarks ────────────────────────────────────────────────────────────

    [Fact]
    public void ByBookmarks_SplitsAtEachTopLevelBookmark_AndKeepsTheLeadingPages()
    {
        var parts = SplitPlan.ByBookmarks([new("B", 5), new("A", 2), new("C", 7)], 10);

        Assert.Equal(
            [(new PageSpan(0, 1), (string?)null), (new PageSpan(2, 4), "A"), (new PageSpan(5, 6), "B"), (new PageSpan(7, 9), "C")],
            parts);
    }

    [Fact]
    public void ByBookmarks_SkipsBookmarksWithoutAPage_AndCountsOnlyTheFirstOnAPage()
    {
        var parts = SplitPlan.ByBookmarks([new("Start", 0), new("Lost", -1), new("Gone", 40), new("Twin 1", 3), new("Twin 2", 3)], 6);

        Assert.Equal([(new PageSpan(0, 2), (string?)"Start"), (new PageSpan(3, 5), "Twin 1")], parts);
    }

    [Fact]
    public void ByBookmarks_NoUsableBookmark_IsEmpty()
    {
        Assert.Empty(SplitPlan.ByBookmarks([], 5));
        Assert.Empty(SplitPlan.ByBookmarks([new("Nowhere", -1)], 5));
    }

    [Fact]
    public void BookmarkFileNames_HaveThePositionAndASafeTitle()
    {
        var parts = SplitPlan.ByBookmarks([new("Intro", 0), new("Cap. 1: A/B?", 2), new("   ", 4), new("CON", 6)], 8);

        var names = SplitPlan.BookmarkFileNames(parts, 8);

        Assert.Equal(["01-Intro.pdf", "02-Cap. 1_ A_B_.pdf", "03-pagine-005-006.pdf", "04-CON.pdf"], names);
        Assert.All(names, n => Assert.Equal(n, Path.GetFileName(n)));
    }

    [Fact]
    public void BookmarkFileNames_TheLeadingPagesWithoutATitle_AreNamedByTheirPages()
    {
        var parts = SplitPlan.ByBookmarks([new("A", 2)], 5);

        Assert.Equal(["01-pagine-001-002.pdf", "02-A.pdf"], SplitPlan.BookmarkFileNames(parts, 5));
    }

    [Fact]
    public async Task Bookmarks_OfARealOutline_SplitTheDocumentAtTheTopLevel()
    {
        var pdf = await _navigation.WriteOutlineAsync(PdfFixtureBuilder.Create(8),
        [
            new PdfBookmark("Uno", 0, [new PdfBookmark("Uno.a", 1)]),
            new PdfBookmark("Due", 3),
            new PdfBookmark("Tre", 6, [new PdfBookmark("Tre.a", 7)]),
        ], Ct);

        var outline = await _navigation.ReadOutlineAsync(pdf, Ct);
        var parts = SplitPlan.ByBookmarks(outline.Select(b => new SplitBookmark(b.Title, b.PageIndex)), 8);
        var files = await _pages.SplitRangesAsync(pdf, parts.Select(p => p.Pages).ToList(), Ct);

        Assert.Equal(["Uno", "Due", "Tre"], parts.Select(p => p.Title));
        Assert.Equal(new[] { 3, 3, 2 }, await Counts(files));
    }

    [Fact]
    public async Task Bookmarks_ADocumentWithoutAnOutline_HasNothingToSplitAt()
    {
        var pdf = PdfFixtureBuilder.Create(5);

        var outline = await _navigation.ReadOutlineAsync(pdf, Ct);

        Assert.Empty(outline);
        Assert.Empty(SplitPlan.ByBookmarks(outline.Select(b => new SplitBookmark(b.Title, b.PageIndex)), 5));
    }

    // ── Maximum size ─────────────────────────────────────────────────────────

    [Fact]
    public async Task MaxSize_EveryFileFits_AndAddingTheNextPageWouldNot()
    {
        var pdf = PdfFixtureBuilder.Create(12);
        var onePage = (await _pages.SplitEveryAsync(pdf, 1, Ct))[0].LongLength;
        var whole = (await _pages.SplitEveryAsync(pdf, 12, Ct))[0].LongLength;
        var limit = Math.Max(onePage + 1, whole / 3); // room for a few pages, not all

        var chunks = await _pages.SplitByMaxSizeAsync(pdf, limit, Ct);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Pdf.LongLength <= limit, $"{c.Pages} is {c.Pdf.LongLength} bytes, limit {limit}"));
        // Consecutive, complete, in order.
        Assert.Equal(0, chunks[0].Pages.First);
        for (var i = 1; i < chunks.Count; i++) Assert.Equal(chunks[i - 1].Pages.Last + 1, chunks[i].Pages.First);
        Assert.Equal(11, chunks[^1].Pages.Last);
        Assert.Equal(chunks.Select(c => c.Pages.Count), await Counts(chunks.Select(c => c.Pdf).ToList()));
        // Greedy: the first file could not take the next page.
        var extended = await _pages.SplitRangesAsync(pdf, [new PageSpan(0, chunks[0].Pages.Last + 1)], Ct);
        Assert.True(extended[0].LongLength > limit);
    }

    [Fact]
    public async Task MaxSize_ALimitAboveTheDocument_MakesOneFileOfEverything()
    {
        var pdf = PdfFixtureBuilder.Create(5);

        var chunks = await _pages.SplitByMaxSizeAsync(pdf, long.MaxValue, Ct);

        var only = Assert.Single(chunks);
        Assert.Equal(new PageSpan(0, 4), only.Pages);
        Assert.Equal(5, await _pages.GetPageCountAsync(only.Pdf, Ct));
    }

    [Fact]
    public async Task MaxSize_APageLargerThanTheLimit_GetsAFileOfItsOwn_OverTheLimit()
    {
        var pdf = PdfFixtureBuilder.Create(3);

        var chunks = await _pages.SplitByMaxSizeAsync(pdf, 1, Ct);

        Assert.Equal(new[] { 1, 1, 1 }, chunks.Select(c => c.Pages.Count));
        Assert.All(chunks, c => Assert.True(c.Pdf.LongLength > 1));
    }

    [Fact]
    public async Task MaxSize_ASinglePageDocument_IsOneFile()
    {
        var chunks = await _pages.SplitByMaxSizeAsync(PdfFixtureBuilder.Create(1), 1_000_000, Ct);

        Assert.Equal(new PageSpan(0, 0), Assert.Single(chunks).Pages);
    }

    [Fact]
    public async Task MaxSize_NotAPositiveLimit_Throws()
    {
        var pdf = PdfFixtureBuilder.Create(2);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _pages.SplitByMaxSizeAsync(pdf, 0, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _pages.SplitByMaxSizeAsync(pdf, -5, Ct));
    }

    private async Task<int[]> Counts(IReadOnlyList<byte[]> files)
    {
        var counts = new List<int>();
        foreach (var file in files) counts.Add(await _pages.GetPageCountAsync(file, Ct));
        return [.. counts];
    }
}
