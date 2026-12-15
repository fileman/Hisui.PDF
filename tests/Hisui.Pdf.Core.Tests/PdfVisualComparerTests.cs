using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public sealed class PdfVisualComparerTests : IDisposable
{
    private readonly PdfiumRenderer _renderer = new();
    private readonly PdfVisualComparer _sut;

    public PdfVisualComparerTests() => _sut = new PdfVisualComparer(_renderer, new PdfTextExtractor(_renderer), _renderer);

    public void Dispose() => _renderer.Dispose();

    // ── Fixtures ─────────────────────────────────────────────────────────────

    /// <summary>One page per entry: its lines of text (Arial 14, from x = 60 + <paramref name="dx"/>), on A4 unless a size
    /// (points) is given.</summary>
    private static byte[] TextDoc(IEnumerable<(string[] Lines, (double W, double H)? Size)> pages, double dx = 0)
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        using var document = new PdfDocument();
        foreach (var (lines, size) in pages)
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(size?.W ?? 595);
            page.Height = XUnit.FromPoint(size?.H ?? 842);
            using var gfx = XGraphics.FromPdfPage(page);
            var font = new XFont("Arial", 14);
            for (var k = 0; k < lines.Length; k++)
                gfx.DrawString(lines[k], font, XBrushes.Black, new XPoint(60 + dx, 100 + k * 24));
            gfx.DrawRectangle(XPens.Black, 40 + dx, 600, 200, 80);
        }
        using var ms = new MemoryStream();
        document.Save(ms);
        return ms.ToArray();
    }

    private static string[] Lines(int n) =>
    [
        $"Chapter {n}: the {Ordinal(n)} part of the contract",
        $"Clause {n}.1 covers delivery number {n * 37} and its terms",
        $"Clause {n}.2 sets the fee at {n * 113} euro per month",
    ];

    private static string Ordinal(int n) => n switch { 1 => "first", 2 => "second", 3 => "third", 4 => "fourth", 5 => "fifth", 6 => "sixth", _ => n + "th" };

    private static byte[] Chapters(params int[] numbers) => TextDoc(numbers.Select(n => (Lines(n), ((double, double)?)null)));

    /// <summary>Pages that are one raster image each (no text layer), the image showing a block at a place set by
    /// <paramref name="seed"/>; <paramref name="extraMark"/> draws one more small block.</summary>
    private static byte[] ImageDoc(IReadOnlyList<int> seeds, int? extraMarkOnSeed = null)
    {
        using var document = new PdfDocument();
        foreach (var seed in seeds)
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using var bmp = new SKBitmap(413, 585); // 50 DPI
            using (var canvas = new SKCanvas(bmp))
            using (var paint = new SKPaint { Color = SKColors.Black })
            {
                canvas.Clear(SKColors.White);
                canvas.DrawRect(30 + seed * 40 % 300, 40 + seed * 70 % 400, 90, 60, paint);
                canvas.DrawRect(20, 500, 370, 10, paint);
                if (extraMarkOnSeed == seed) canvas.DrawRect(300, 300, 40, 40, paint);
            }
            using var png = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 100);
            using var stream = new MemoryStream(png.ToArray());
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(XImage.FromStream(stream), 0, 0, 595, 842);
        }
        using var ms = new MemoryStream();
        document.Save(ms);
        return ms.ToArray();
    }

    private static byte[] RawPage(string mediaBox, string content = "0 0 0 rg 10 10 50 50 re f") => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox {mediaBox} /Contents 4 0 R >>")
        .Stream(4, "", content)
        .Build(root: 1);

    /// <summary>One A4 page with <paramref name="lines"/>, optionally rotated and/or cropped by <paramref name="cropInset"/>
    /// points on every side.</summary>
    private static byte[] PageDoc(string[] lines, int rotate = 0, double cropInset = 0)
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        using var document = new PdfDocument();
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(595);
        page.Height = XUnit.FromPoint(842);
        using (var gfx = XGraphics.FromPdfPage(page))
            for (var k = 0; k < lines.Length; k++)
                gfx.DrawString(lines[k], new XFont("Arial", 14), XBrushes.Black, new XPoint(150, 200 + k * 24));
        if (rotate != 0) page.Rotate = rotate;
        if (cropInset > 0) page.CropBox = new PdfRectangle(new XPoint(cropInset, cropInset), new XPoint(595 - cropInset, 842 - cropInset));
        using var ms = new MemoryStream();
        document.Save(ms);
        return ms.ToArray();
    }

    private async Task<List<PageComparison>> CompareAsync(byte[] older, byte[] newer, CancellationToken ct)
    {
        var result = new List<PageComparison>();
        await foreach (var page in _sut.CompareAsync(older, newer, null, ct)) result.Add(page);
        return result;
    }

    private static PdfRect Scale(PdfRect r, double w, double h) => new(r.Left * w, r.Top * h, r.Right * w, r.Bottom * h);

    private static bool Intersects(DiffRegion r, PdfRect box) =>
        r.Left < box.Right && r.Right > box.Left && r.Top < box.Bottom && r.Bottom > box.Top;

    // ── Comparison ───────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task IdenticalDocuments_HaveNoDifferences()
    {
        var pdf = Chapters(1, 2, 3);
        var rebuilt = Chapters(1, 2, 3); // other bytes, same content

        var result = await CompareAsync(pdf, rebuilt, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Count);
        Assert.All(result, p => Assert.Equal(PageDiffKind.Identical, p.Kind));
        Assert.Equal(new[] { 0, 1, 2 }, result.Select(p => p.OlderIndex!.Value));
        Assert.Equal(new[] { 0, 1, 2 }, result.Select(p => p.NewerIndex!.Value));
    }

    [Fact(Timeout = 30_000)]
    public async Task OneWordChanged_MarksThatPageWithARegionOnTheWordOnly()
    {
        var older = TextDoc([(Lines(1), null), (["Invoice 2024-17 for Acme", "The total amount is 100 euro", "Payment within thirty days"], null), (Lines(3), null)]);
        var newer = TextDoc([(Lines(1), null), (["Invoice 2024-17 for Acme", "The total amount is 180 euro", "Payment within thirty days"], null), (Lines(3), null)]);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Count);
        Assert.Equal(PageDiffKind.Identical, result[0].Kind);
        Assert.Equal(PageDiffKind.Identical, result[2].Kind);
        var changed = result[1];
        Assert.Equal(PageDiffKind.Changed, changed.Kind);
        Assert.Equal((1, 1), (changed.OlderIndex, changed.NewerIndex));
        Assert.False(changed.SizeChanged);

        var word = (await new PdfTextExtractor(_renderer).ExtractWordsAsync(newer, 1, TestContext.Current.CancellationToken)).Single(w => w.Text == "180");
        var box = Scale(word.BoundingBox, 595, 842);
        Assert.NotEmpty(changed.Regions);
        Assert.All(changed.Regions, r => Assert.True(Intersects(r, box), $"region {r} is away from the word at {box}"));
        Assert.All(changed.Regions, r => Assert.True(r.Width < 60 && r.Height < 30, $"region {r} is larger than the word"));
        Assert.InRange(changed.ChangedAreaRatio, 1e-6, 0.01);

        Assert.NotNull(changed.Text);
        Assert.Equal(new[] { "100" }, changed.Text!.Removed);
        Assert.Equal(new[] { "180" }, changed.Text.Added);
        Assert.Equal(TextLayerState.Both, changed.Text.TextLayer);
    }

    [Fact(Timeout = 30_000)]
    public async Task InsertedPageInTheMiddle_IsOneInsertionAndLaterPagesStayMatched()
    {
        var older = Chapters(1, 2, 3, 4, 5);
        var newer = Chapters(1, 2, 9, 3, 4, 5);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        var inserted = Assert.Single(result, p => p.Kind == PageDiffKind.Inserted);
        Assert.Equal(2, inserted.NewerIndex);
        Assert.Null(inserted.OlderIndex);
        var matched = result.Where(p => p.Kind != PageDiffKind.Inserted).ToList();
        Assert.All(matched, p => Assert.Equal(PageDiffKind.Identical, p.Kind));
        Assert.Equal(new[] { (0, 0), (1, 1), (2, 3), (3, 4), (4, 5) }, matched.Select(p => (p.OlderIndex!.Value, p.NewerIndex!.Value)));
    }

    [Fact(Timeout = 30_000)]
    public async Task DeletedPage_IsOneDeletion()
    {
        var older = Chapters(1, 2, 3, 4, 5);
        var newer = Chapters(1, 3, 4, 5);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        var deleted = Assert.Single(result, p => p.Kind == PageDiffKind.Deleted);
        Assert.Equal(1, deleted.OlderIndex);
        Assert.Null(deleted.NewerIndex);
        Assert.All(result.Where(p => p != deleted), p => Assert.Equal(PageDiffKind.Identical, p.Kind));
    }

    [Fact(Timeout = 30_000)]
    public async Task ChangedAndInsertedNextToEachOther_ArePairedBySimilarity()
    {
        var older = TextDoc([(Lines(1), null), (Lines(2), null), (Lines(3), null)]);
        var edited = Lines(2);
        edited[2] = "Clause 2.2 sets the fee at 999 euro per month";
        var newer = TextDoc([(Lines(1), null), (Lines(7), null), (edited, null), (Lines(3), null)]);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(PageDiffKind.Inserted, Assert.Single(result, p => p.NewerIndex == 1).Kind);
        var changed = Assert.Single(result, p => p.Kind == PageDiffKind.Changed);
        Assert.Equal((1, 2), (changed.OlderIndex, changed.NewerIndex));
        Assert.Contains("999", changed.Text!.Added);
    }

    [Fact(Timeout = 30_000)]
    public async Task PageSizeChanged_IsReportedOnTheUnionBox()
    {
        var older = TextDoc([(Lines(1), null), (Lines(2), null)]);
        var newer = TextDoc([(Lines(1), null), (Lines(2), (612, 792))]); // Letter: wider and shorter

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(PageDiffKind.Identical, result[0].Kind);
        var resized = result[1];
        Assert.Equal(PageDiffKind.Changed, resized.Kind);
        Assert.True(resized.SizeChanged);
        Assert.Equal(new PdfPageSize(595, 842), resized.OlderSize);
        Assert.Equal(new PdfPageSize(612, 792), resized.NewerSize);
        Assert.Null(resized.Text); // same words
    }

    [Fact(Timeout = 30_000)]
    public async Task ImageOnlyPages_AlignByThumbnailAndShowTheChangedArea()
    {
        var older = ImageDoc([1, 2, 3, 4]);
        var newer = ImageDoc([1, 2, 5, 3, 4], extraMarkOnSeed: 4);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(2, Assert.Single(result, p => p.Kind == PageDiffKind.Inserted).NewerIndex);
        var changed = Assert.Single(result, p => p.Kind == PageDiffKind.Changed);
        Assert.Equal((3, 4), (changed.OlderIndex, changed.NewerIndex));
        // The extra block: 300..340 px of a 50 DPI image = 432..490 pt.
        var block = new PdfRect(432, 432, 490, 490);
        Assert.Contains(changed.Regions, r => Intersects(r, block));
        Assert.All(changed.Regions, r => Assert.True(Intersects(r, new PdfRect(420, 420, 500, 500)), $"region {r} is away from the block"));
        Assert.Null(changed.Text);
        Assert.Equal(3, result.Count(p => p.Kind == PageDiffKind.Identical));
    }

    [Fact(Timeout = 30_000)]
    public async Task ScannedVersusText_ExplainsTheMissingTextLayer()
    {
        var ct = TestContext.Current.CancellationToken;
        var older = Chapters(1, 2);
        // The newer version: page 2 "scanned" (its rendering as an image, no text layer).
        var scan = await _renderer.RenderPageAsync(older, 1, 150, ct);
        var newer = ScanOf(Chapters(1), PdfiumRenderer.EncodePng(scan));

        var result = await CompareAsync(older, newer, ct);

        Assert.Equal(2, result.Count);
        Assert.Equal(PageDiffKind.Identical, result[0].Kind);
        var page = result[1];
        Assert.Equal((1, 1), (page.OlderIndex, page.NewerIndex)); // paired by the look of the page
        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.Equal(TextLayerState.OnlyOlder, page.Text!.TextLayer);
        Assert.False(page.Text.IsEmpty);

        static byte[] ScanOf(byte[] first, byte[] png)
        {
            using var input = new MemoryStream(first);
            using var document = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using (var gfx = XGraphics.FromPdfPage(page))
            using (var stream = new MemoryStream(png))
                gfx.DrawImage(XImage.FromStream(stream), 0, 0, 595, 842);
            using var ms = new MemoryStream();
            document.Save(ms);
            return ms.ToArray();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task SameContentShiftedBySubpixel_IsNotAChange()
    {
        // 0.3 pt is 0.42 px at the comparison resolution: every edge anti-aliased differently, nothing really moved.
        var older = TextDoc([(Lines(1), null), (Lines(2), null)]);
        var newer = TextDoc([(Lines(1), null), (Lines(2), null)], dx: 0.3);

        var result = await CompareAsync(older, newer, TestContext.Current.CancellationToken);

        Assert.All(result, p => Assert.True(p.Kind == PageDiffKind.Identical, string.Join("; ", p.Regions)));
    }

    [Fact(Timeout = 30_000)]
    public async Task SmallRealChanges_AreStillFound()
    {
        static byte[] Doc(bool line, string sentence)
        {
            GlobalFontSettings.FontResolver ??= new BundledFontResolver();
            using var document = new PdfDocument();
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using (var gfx = XGraphics.FromPdfPage(page))
            {
                gfx.DrawString(sentence, new XFont("Arial", 11), XBrushes.Black, new XPoint(60, 100));
                if (line) gfx.DrawLine(new XPen(XColors.Black, 0.75), 60, 400, 300, 400);
            }
            using var ms = new MemoryStream();
            document.Save(ms);
            return ms.ToArray();
        }

        var lineRemoved = Assert.Single(await CompareAsync(Doc(true, "Signed by the parties."), Doc(false, "Signed by the parties."), TestContext.Current.CancellationToken));
        Assert.Equal(PageDiffKind.Changed, lineRemoved.Kind);
        Assert.Contains(lineRemoved.Regions, r => r.Top <= 400 && r.Bottom >= 400 && r.Left <= 70 && r.Right >= 290);
        Assert.Null(lineRemoved.Text);

        var stopRemoved = Assert.Single(await CompareAsync(Doc(false, "Signed by the parties."), Doc(false, "Signed by the parties"), TestContext.Current.CancellationToken));
        Assert.Equal(PageDiffKind.Changed, stopRemoved.Kind);
        Assert.NotEmpty(stopRemoved.Regions);
        Assert.All(stopRemoved.Regions, r => Assert.True(r.Top < 110 && r.Bottom > 85 && r.Left > 100, $"region {r} is away from the full stop"));
    }

    [Fact(Timeout = 30_000)]
    public async Task Cancellation_StopsBetweenPages()
    {
        var older = Chapters(1, 2, 3, 4, 5, 6);
        var newer = Chapters(6, 5, 4, 3, 2, 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var seen = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _sut.CompareAsync(older, newer, null, cts.Token))
            {
                seen++;
                cts.Cancel();
            }
        });
        Assert.Equal(1, seen);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompareAsync(older, newer, cancelled.Token));
    }

    [Fact(Timeout = 30_000)]
    public async Task Progress_CoversReadingThenComparing()
    {
        var reports = new List<VisualCompareProgress>();
        var progress = new SyncProgress(reports.Add);
        await foreach (var _ in _sut.CompareAsync(Chapters(1, 2), Chapters(1, 3, 2), progress, TestContext.Current.CancellationToken)) { }

        Assert.Equal(new VisualCompareProgress(VisualComparePhase.Reading, 5, 5), reports.Last(r => r.Phase == VisualComparePhase.Reading));
        Assert.Equal(new VisualCompareProgress(VisualComparePhase.Comparing, 3, 3), reports[^1]);
    }

    // ── Memory ───────────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task RenderInto_ReusesALargeEnoughBufferWithTheSamePixels()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Chapters(1, 2);
        var expected = await _renderer.RenderPageAsync(pdf, 1, 72, ct);
        var buffer = new byte[expected.Bgra.Length + 4096];
        new Random(1).NextBytes(buffer); // leftovers of an earlier, larger page

        var page = await _renderer.RenderPageIntoAsync(pdf, 1, 1.0, long.MaxValue, buffer, ct);
        var small = await _renderer.RenderPageIntoAsync(pdf, 1, 1.0, long.MaxValue, new byte[16], ct);

        Assert.Same(buffer, page.Bgra);
        Assert.Equal((expected.Width, expected.Height, expected.Stride), (page.Width, page.Height, page.Stride));
        Assert.True(expected.Bgra.AsSpan().SequenceEqual(page.Bgra.AsSpan(0, expected.Bgra.Length)));
        Assert.Equal(expected.Bgra.Length, small.Bgra.Length); // too small: a new array, the right size
    }

    [Fact(Timeout = 60_000)]
    public async Task Comparing_ManyPages_RendersIntoAFewReusedBuffers()
    {
        var counting = new CountingRasterizer(_renderer);
        var sut = new PdfVisualComparer(_renderer, new PdfTextExtractor(_renderer), counting);
        var older = PdfFixtureBuilder.Create(40); // no text: every page also gets a thumbnail
        var newer = PdfFixtureBuilder.Create(41);

        var steps = 0;
        await foreach (var _ in sut.CompareAsync(older, newer, null, TestContext.Current.CancellationToken)) steps++;

        Assert.Equal(41, steps);
        Assert.True(counting.Renders > 100, $"{counting.Renders} renders");
        Assert.InRange(counting.NewBuffers, 1, 3); // older, newer, thumbnail: allocated once, then reused
    }

    private sealed class CountingRasterizer(IPdfPageBufferRenderer inner) : IPdfPageBufferRenderer
    {
        public int Renders { get; private set; }
        public int NewBuffers { get; private set; }

        public async Task<RenderedPage> RenderPageIntoAsync(byte[] pdf, int pageIndex, double pixelsPerPoint, long maxPixels, byte[]? reuse,
            CancellationToken cancellationToken = default)
        {
            var page = await inner.RenderPageIntoAsync(pdf, pageIndex, pixelsPerPoint, maxPixels, reuse, cancellationToken);
            Renders++;
            if (!ReferenceEquals(page.Bgra, reuse)) NewBuffers++;
            return page;
        }
    }

    // ── Hostile input ────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task HugePage_IsComparedWithinThePixelBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var huge = RawPage("[0 0 200000 200000]");
        var large = RawPage("[0 0 14400 14400]");

        var page = Assert.Single(await CompareAsync(huge, huge, ct));
        var largeSame = Assert.Single(await CompareAsync(large, large, ct));
        var mixed = await CompareAsync(large, huge, ct);

        Assert.Equal(PageDiffKind.Identical, page.Kind);
        Assert.InRange(page.ComparedDpi, 0.1, 1); // below 1 DPI, still pixel-compared
        Assert.Equal(PageDiffKind.Identical, largeSame.Kind);
        Assert.InRange(largeSame.ComparedDpi, 1, IPdfVisualComparer.CompareDpi - 1);
        Assert.NotEmpty(mixed);
        Assert.All(mixed, p => Assert.True(p.IsDifference));
        var shown = await _sut.RenderPageAsync(huge, 0, new PdfPageSize(200000, 200000), 100, ct);
        Assert.NotNull(shown);
        Assert.True((long)shown.Width * shown.Height <= IPdfVisualComparer.MaxPagePixels);
    }

    [Fact(Timeout = 30_000)]
    public async Task ScaledRender_RefusesMoreThanThePixelCap()
    {
        var ct = TestContext.Current.CancellationToken;
        var huge = RawPage("[0 0 200000 200000]");

        // 2000x2000: allocatable, only the cap refuses it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _renderer.RenderPageIntoAsync(huge, 0, 0.01, 1_000_000, null, ct));
        var fits = await _renderer.RenderPageIntoAsync(huge, 0, 0.005, 1_000_000, null, ct);

        Assert.Equal((1000, 1000), (fits.Width, fits.Height));
    }

    [Fact(Timeout = 30_000)]
    public async Task ZeroPages_EndsCleanly()
    {
        var empty = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .Build(root: 1);
        var one = Chapters(1);

        Assert.Equal(PageDiffKind.Inserted, Assert.Single(await CompareAsync(empty, one, TestContext.Current.CancellationToken)).Kind);
        Assert.Equal(PageDiffKind.Deleted, Assert.Single(await CompareAsync(one, empty, TestContext.Current.CancellationToken)).Kind);
        Assert.Empty(await CompareAsync(empty, empty, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 60_000)]
    public async Task OnePageAgainstThreeHundred_IsBounded()
    {
        var one = PdfFixtureBuilder.Create(1);
        var many = PdfFixtureBuilder.Create(300);

        var result = await CompareAsync(one, many, TestContext.Current.CancellationToken);

        Assert.Equal(300, result.Count);
        Assert.Equal(299, result.Count(p => p.Kind == PageDiffKind.Inserted));
        Assert.Single(result, p => p.OlderIndex == 0 && p.NewerIndex is not null);
    }

    // ── Robustness ───────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task HugePage_ChangedArtwork_IsFoundAtAReducedScale()
    {
        // 200 000 pt square: not even 1 DPI fits the pixel budget; no text, so only pixels can tell the versions apart.
        var older = RawPage("[0 0 200000 200000]", "0 0 0 rg 0 0 100000 100000 re f");
        var newer = RawPage("[0 0 200000 200000]", "0 0 0 rg 0 0 100000 100000 re f 140000 140000 30000 30000 re f");

        var page = Assert.Single(await CompareAsync(older, newer, TestContext.Current.CancellationToken));

        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.InRange(page.ComparedDpi, 0.1, 1);
        var region = Assert.Single(page.Regions); // the added square: top-left corner at (140000, 30000) from the top
        Assert.InRange(region.Left, 139000, 141000);
        Assert.InRange(region.Top, 29000, 31000);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReorderedTextThatLooksTheSame_IsNotAChange()
    {
        // Same words at the same places, drawn in another order: pixel-identical, extracted in another order.
        static byte[] Doc(bool reversed)
        {
            GlobalFontSettings.FontResolver ??= new BundledFontResolver();
            using var document = new PdfDocument();
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using (var gfx = XGraphics.FromPdfPage(page))
            {
                var words = new[] { ("Alpha", 100.0), ("Bravo", 400.0) };
                foreach (var (w, y) in reversed ? words.Reverse() : words)
                    gfx.DrawString(w, new XFont("Arial", 14), XBrushes.Black, new XPoint(60, y));
            }
            using var ms = new MemoryStream();
            document.Save(ms);
            return ms.ToArray();
        }

        var page = Assert.Single(await CompareAsync(Doc(false), Doc(true), TestContext.Current.CancellationToken));

        Assert.Equal(PageDiffKind.Identical, page.Kind);
        Assert.Null(page.Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task SwappedNumbersInAnInvisibleTextLayer_AreAChange()
    {
        // Render mode 3 (as an OCR layer): the pixels are the same, the words are the same, only their places changed.
        static byte[] Doc(string first, string second) => new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>")
            .Stream(4, "", $"0 0 0 rg 60 60 200 200 re f BT 3 Tr /F1 14 Tf 100 700 Td ({first}) Tj 200 0 Td ({second}) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Build(root: 1);

        var page = Assert.Single(await CompareAsync(Doc("100", "5"), Doc("5", "100"), TestContext.Current.CancellationToken));

        Assert.Empty(page.Regions);
        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.NotNull(page.Text);
    }

    /// <summary>One A4 page with a visible square and an invisible (3 Tr, as an OCR layer) text layer drawn from
    /// <paramref name="text"/> (content-stream text operators, Helvetica as /F1).</summary>
    private static byte[] InvisibleTextPage(string text) => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>")
        .Stream(4, "", $"0 0 0 rg 60 60 200 200 re f BT 3 Tr {text} ET")
        .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        .Build(root: 1);

    [Fact(Timeout = 60_000)]
    public async Task SwappedInvisibleWords_OnAPagePastTheWordDiffCap_AreAChange()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1100 words a side: 1100² cells is past MaxWordDiffCells, so the words are compared as bags.
        static byte[] Doc(string at5, string at500)
        {
            var sb = new System.Text.StringBuilder("/F1 6 Tf ");
            for (var k = 0; k < 1100; k++)
            {
                var word = k == 5 ? at5 : k == 500 ? at500 : $"w{k}";
                sb.Append($"1 0 0 1 {40 + k % 10 * 55} {820 - k / 10 * 7} Tm ({word}) Tj ");
            }
            return InvisibleTextPage(sb.ToString());
        }
        var older = Doc("100", "900");
        var newer = Doc("900", "100");
        var words = await new PdfTextExtractor(_renderer).ExtractWordsAsync(older, 0, ct);
        Assert.True((long)words.Count * words.Count > PdfVisualComparer.MaxWordDiffCells, $"{words.Count} words");

        var page = Assert.Single(await CompareAsync(older, newer, ct));

        Assert.Empty(page.Regions);
        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.NotNull(page.Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task StackedInvisibleWords_SwappedInOrder_AreAChange()
    {
        var ct = TestContext.Current.CancellationToken;
        // Two different words drawn at the same place; only their order (what copy and search see first) changes.
        // Every column differs (PDFium drops a glyph drawn over the same glyph as fake bold).
        static byte[] Doc(string first, string second) =>
            InvisibleTextPage($"/F1 14 Tf 1 0 0 1 100.3 700 Tm ({first} ) Tj 1 0 0 1 100.3 700 Tm ({second}) Tj");
        var older = Doc("2580", "3698");
        var newer = Doc("3698", "2580");
        var words = await new PdfTextExtractor(_renderer).ExtractWordsAsync(older, 0, ct);
        var boxes = words.Select(w => Scale(w.BoundingBox, 595, 842))
            .Select(b => (Math.Round(b.Left), Math.Round(b.Top), Math.Round(b.Right), Math.Round(b.Bottom))).ToList();
        Assert.True(words.Select(w => w.Text).SequenceEqual(["2580", "3698"]) && boxes.Distinct().Count() == 1, // one place, two texts
            string.Join("; ", words.Select(w => w.Text + " " + Scale(w.BoundingBox, 595, 842))));

        var page = Assert.Single(await CompareAsync(older, newer, ct));

        Assert.Empty(page.Regions);
        Assert.Equal(PageDiffKind.Changed, page.Kind);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReducedScalePairs_AreCountedEvenWhenIdentical()
    {
        var large = RawPage("[0 0 14400 14400]");
        var summary = new VisualComparisonSummary();

        foreach (var page in await CompareAsync(Chapters(1, 2), Chapters(1, 2), TestContext.Current.CancellationToken)) summary.Add(page);
        foreach (var page in await CompareAsync(large, large, TestContext.Current.CancellationToken)) summary.Add(page);

        Assert.Equal((3, 0), (summary.Identical, summary.Differences));
        Assert.Equal(1, summary.ReducedScale); // only the large page: the user is told small changes may not show
    }

    [Theory]
    [InlineData(int.MaxValue, int.MaxValue)] // 4·w·h wraps past long.MaxValue
    [InlineData((1 << 30) + 1, (1 << 30) + 1)]
    [InlineData(1 << 29, 1)] // the stride alone overflows an int
    [InlineData(100_000, 100_000)] // fits a long, not an array
    public void BitmapLayout_RejectsSizesThatOverflow(int width, int height)
    {
        Assert.ThrowsAny<Exception>(() => PdfiumRenderer.BitmapLayout(width, height, long.MaxValue));
    }

    [Fact]
    public void BitmapLayout_SizesAPageAndAppliesThePixelCap()
    {
        Assert.Equal((2380, 2380L * 3368), PdfiumRenderer.BitmapLayout(595, 3368, long.MaxValue));
        Assert.Throws<InvalidOperationException>(() => PdfiumRenderer.BitmapLayout(2000, 2000, 1_000_000));
    }

    [Fact(Timeout = 30_000)]
    public async Task MovedDecimalPoint_IsFound()
    {
        var older = PageDoc(["Total due 1.50 euro"]);
        var newer = PageDoc(["Total due 15.0 euro"]);

        var page = Assert.Single(await CompareAsync(older, newer, TestContext.Current.CancellationToken));

        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.Equal(new[] { "1.50" }, page.Text!.Removed);
        Assert.Equal(new[] { "15.0" }, page.Text.Added);
        var word = (await new PdfTextExtractor(_renderer).ExtractWordsAsync(newer, 0, TestContext.Current.CancellationToken)).Single(w => w.Text == "15.0");
        var box = Scale(word.BoundingBox, 595, 842);
        Assert.All(page.Regions, r => Assert.True(Intersects(r, box), $"region {r} is away from {box}"));
    }

    [Fact(Timeout = 30_000)]
    public async Task RotatedPage_IsComparedAsDisplayed()
    {
        var ct = TestContext.Current.CancellationToken;
        var rotated = PageDoc(Lines(1), rotate: 90);

        var same = Assert.Single(await CompareAsync(rotated, PageDoc(Lines(1), rotate: 90), ct));
        var turned = Assert.Single(await CompareAsync(PageDoc(Lines(1)), rotated, ct));

        Assert.Equal(PageDiffKind.Identical, same.Kind);
        Assert.Equal(new PdfPageSize(842, 595), same.OlderSize);
        Assert.Equal(PageDiffKind.Changed, turned.Kind);
        Assert.True(turned.SizeChanged);
    }

    [Fact(Timeout = 30_000)]
    public async Task CroppedPage_AgainstTheUncroppedOne_IsASizeChange()
    {
        var page = Assert.Single(await CompareAsync(PageDoc(Lines(1)), PageDoc(Lines(1), cropInset: 100), TestContext.Current.CancellationToken));

        Assert.Equal(PageDiffKind.Changed, page.Kind);
        Assert.True(page.SizeChanged);
        Assert.Equal(new PdfPageSize(395, 642), page.NewerSize);
        Assert.NotEmpty(page.Regions); // the content moved up-left with the crop
    }

    [Fact(Timeout = 30_000)]
    public async Task OnePageThatFailsToRender_DoesNotAbortTheComparison()
    {
        var older = Chapters(1, 2, 3);
        var newer = Chapters(1, 2, 3);
        var sut = new PdfVisualComparer(_renderer, new PdfTextExtractor(_renderer), new FailingRasterizer(_renderer, newer, 1));

        var result = await CompareAsync(sut, older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Count);
        Assert.Equal(PageDiffKind.Identical, result[0].Kind);
        Assert.Equal(PageDiffKind.Identical, result[2].Kind);
        Assert.Equal((PageDiffKind.NotCompared, NotComparedReason.RenderFailed), (result[1].Kind, result[1].Reason));
        Assert.Equal((1, 1), (result[1].OlderIndex, result[1].NewerIndex));
        var summary = new VisualComparisonSummary();
        foreach (var page in result) summary.Add(page);
        Assert.Equal((1, 1), (summary.NotCompared, summary.Differences)); // never "no differences found"

        using var output = new MemoryStream(); // the report shows it with an empty frame instead of failing
        await sut.WriteReportAsync(older, newer, [result[1]], ReportText(), output, null, TestContext.Current.CancellationToken);
        output.Position = 0;
        using var report = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        Assert.Equal(2, report.PageCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task OnePageWhoseTextFails_DoesNotAbortTheComparison()
    {
        var older = Chapters(1, 2, 3);
        var newer = Chapters(1, 2, 3);
        var sut = new PdfVisualComparer(_renderer, new FailingText(new PdfTextExtractor(_renderer), newer, 1), _renderer);

        var result = await CompareAsync(sut, older, newer, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Count);
        Assert.Equal(PageDiffKind.Identical, result[0].Kind);
        Assert.Equal((1, 1), (result[1].OlderIndex, result[1].NewerIndex));
        Assert.Equal((PageDiffKind.NotCompared, NotComparedReason.TextUnreadable), (result[1].Kind, result[1].Reason)); // looks the same, text unknown
        Assert.Equal(PageDiffKind.Identical, result[2].Kind);
    }

    [Fact(Timeout = 30_000)]
    public async Task Report_DoesNotReadEveryPageSizeAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var older = Chapters(1, 2, 3);
        var newer = Chapters(1, 9, 3);
        var counting = new CountingRenderer(_renderer);
        var sut = new PdfVisualComparer(counting, new PdfTextExtractor(_renderer), _renderer);
        var differences = (await CompareAsync(sut, older, newer, ct)).Where(p => p.IsDifference).ToList();
        var before = counting.SizeReads;

        await sut.WriteReportAsync(older, newer, differences, ReportText(), new MemoryStream(), null, ct);

        Assert.Equal(before, counting.SizeReads);
    }

    [Fact(Timeout = 60_000)]
    public async Task Report_SummaryLongerThanAPage_Continues()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Chapters(1);
        var differences = Enumerable.Range(0, 60)
            .Select(_ => new PageComparison(null, 0, PageDiffKind.Inserted) { NewerSize = new PdfPageSize(595, 842) })
            .ToList();
        var longCaption = string.Join(' ', Enumerable.Repeat("a rather long caption word", 30));
        var text = ReportText() with { Caption = _ => longCaption };

        using var output = new MemoryStream();
        await _sut.WriteReportAsync(pdf, pdf, differences, text, output, null, ct);

        output.Position = 0;
        using var report = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        var summaryPages = report.Pages.Cast<PdfPage>().Count(p => p.Height.Point > p.Width.Point);
        Assert.True(summaryPages >= 2, $"{summaryPages} summary pages");
        Assert.Equal(summaryPages + 60, report.PageCount);
    }

    [Fact(Timeout = 20_000)]
    public async Task PageSizes_CancelledWhileWaitingForTheGate_DoNotOpenTheDocument()
    {
        var holder = Chapters(1);
        var target = Chapters(2);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = Task.Run(() => _renderer.WithDocument(holder, (_, _) => { entered.Set(); release.Wait(); return 0; }));
        entered.Wait(TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var sizes = _renderer.GetPageSizesAsync(target, cts.Token);
        await Task.Delay(300, TestContext.Current.CancellationToken); // past its first check, waiting for the gate
        cts.Cancel();
        release.Set();
        await hold;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sizes);
        Assert.Equal(1, _renderer.OpenDocumentCount); // only the holder: the cancelled read did not open (and pin) its buffer
    }

    private static VisualCompareReportText ReportText() =>
        new("Comparison", ["older.pdf → newer.pdf"], "Older", "Newer", "Not in older", "Not in newer", "{0} more",
            d => $"{d.Kind} {d.OlderIndex} {d.NewerIndex}", d => [$"{d.Regions.Count} areas"]);

    private static async Task<List<PageComparison>> CompareAsync(PdfVisualComparer sut, byte[] older, byte[] newer, CancellationToken ct)
    {
        var result = new List<PageComparison>();
        await foreach (var page in sut.CompareAsync(older, newer, null, ct)) result.Add(page);
        return result;
    }

    private sealed class FailingRasterizer(IPdfPageBufferRenderer inner, byte[] pdf, int page) : IPdfPageBufferRenderer
    {
        public Task<RenderedPage> RenderPageIntoAsync(byte[] doc, int pageIndex, double pixelsPerPoint, long maxPixels, byte[]? reuse,
            CancellationToken cancellationToken = default) =>
            ReferenceEquals(doc, pdf) && pageIndex == page
                ? throw new InvalidOperationException("PDFium could not load page.")
                : inner.RenderPageIntoAsync(doc, pageIndex, pixelsPerPoint, maxPixels, reuse, cancellationToken);
    }

    private sealed class FailingText(IPdfTextExtractor inner, byte[] pdf, int page) : IPdfTextExtractor
    {
        private void Check(byte[] doc, int? pageIndex)
        {
            if (ReferenceEquals(doc, pdf) && pageIndex == page) throw new InvalidOperationException("PDFium could not read the text.");
        }

        public Task<string> ExtractTextAsync(byte[] doc, int? pageIndex = null, CancellationToken ct = default)
        { Check(doc, pageIndex); return inner.ExtractTextAsync(doc, pageIndex, ct); }
        public Task<IReadOnlyList<TextWord>> ExtractWordsAsync(byte[] doc, int pageIndex, CancellationToken ct = default)
        { Check(doc, pageIndex); return inner.ExtractWordsAsync(doc, pageIndex, ct); }
        public Task<IReadOnlyList<IReadOnlyList<TextWord>>> ExtractAllWordsAsync(byte[] doc, CancellationToken ct = default) => inner.ExtractAllWordsAsync(doc, ct);
        public Task<IReadOnlyList<TextSearchResult>> SearchPatternAsync(byte[] doc, System.Text.RegularExpressions.Regex pattern, CancellationToken ct = default) =>
            inner.SearchPatternAsync(doc, pattern, ct);
        public Task<IReadOnlyList<TextSearchResult>> SearchAsync(byte[] doc, string query, TextSearchOptions? options = null, CancellationToken ct = default) =>
            inner.SearchAsync(doc, query, options, ct);
        public Task<IReadOnlyList<TextReplacement>> PlanReplacementsAsync(byte[] doc, int pageIndex, string query, string replacement,
            TextSearchOptions? options = null, int? matchOrdinal = null, CancellationToken ct = default) =>
            inner.PlanReplacementsAsync(doc, pageIndex, query, replacement, options, matchOrdinal, ct);
    }

    private sealed class CountingRenderer(IPdfRenderer inner) : IPdfRenderer
    {
        public int SizeReads { get; private set; }

        public Task<int> GetPageCountAsync(byte[] pdf, CancellationToken cancellationToken = default) => inner.GetPageCountAsync(pdf, cancellationToken);
        public Task<byte[]> RenderPageToPngAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default) =>
            inner.RenderPageToPngAsync(pdf, pageIndex, dpi, cancellationToken);
        public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default) =>
            inner.RenderPageAsync(pdf, pageIndex, dpi, cancellationToken);
        public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi, PdfRenderOptions options, CancellationToken cancellationToken = default) =>
            inner.RenderPageAsync(pdf, pageIndex, dpi, options, cancellationToken);
        public Task<IReadOnlyList<PdfPageSize>> GetPageSizesAsync(byte[] pdf, CancellationToken cancellationToken = default)
        {
            SizeReads++;
            return inner.GetPageSizesAsync(pdf, cancellationToken);
        }
        public void Release(byte[] pdf) => inner.Release(pdf);
    }

    // ── Report ───────────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task Report_HasASummaryAndOnePagePerDifference()
    {
        var older = Chapters(1, 2, 3);
        var newer = TextDoc([(Lines(1), null), (["Something else entirely on this page"], null), (Lines(3), null), (Lines(4), null)]);
        var differences = (await CompareAsync(older, newer, TestContext.Current.CancellationToken)).Where(p => p.IsDifference).ToList();
        Assert.NotEmpty(differences);
        var text = new VisualCompareReportText("Comparison", ["older.pdf → newer.pdf"], "Older", "Newer", "Not in older", "Not in newer",
            "{0} more", d => $"{d.Kind} {d.OlderIndex} {d.NewerIndex}", d => [$"{d.Regions.Count} areas"]);

        using var output = new MemoryStream();
        var done = 0;
        await _sut.WriteReportAsync(older, newer, differences, text, output, new SyncProgress<int>(n => done = n), TestContext.Current.CancellationToken);

        output.Position = 0;
        using var report = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        Assert.Equal(1 + differences.Count, report.PageCount);
        Assert.Equal(differences.Count, done);
        Assert.True(report.Pages[1].Width.Point > report.Pages[1].Height.Point); // landscape
    }

    // ── Alignment ────────────────────────────────────────────────────────────

    [Fact]
    public void Align_MatchesEqualSignaturesAroundAnInsertion()
    {
        var steps = PageAligner.Align([1, 2, 3, 4], [1, 2, 9, 3, 4]);
        Assert.Equal(new (int?, int?)[] { (0, 0), (1, 1), (null, 2), (2, 3), (3, 4) }, steps.Select(s => (s.A, s.B)));
    }

    [Fact(Timeout = 10_000)]
    public void Align_PastTheCellCap_AnchorsOnUniqueSignatures()
    {
        // 3000 × 3001 differing pages (first and last differ) exceed the LCS cap: unique signatures anchor the rest.
        var a = Enumerable.Range(1, 3000).Select(i => (ulong)i).ToList();
        var b = a.ToList();
        a[0] = 100_001; a[^1] = 100_002;
        b[0] = 200_001; b[^1] = 200_002;
        b.Insert(1500, 300_000);

        var steps = PageAligner.Align(a, b, TestContext.Current.CancellationToken);

        Assert.Contains(((int?)null, (int?)1500), steps.Select(s => (s.A, s.B)));
        Assert.Equal(2998, steps.Count(s => s is { A: { } x, B: { } y } && a[x] == b[y]));
    }

    [Fact]
    public void PairGap_PairsTheMostSimilarPagesInOrder()
    {
        var sim = new Dictionary<(int, int), double> { [(10, 21)] = 0.9, [(11, 22)] = 0.8, [(10, 20)] = 0.1 };
        var steps = PageAligner.PairGap([10, 11], [20, 21, 22], (i, j) => sim.GetValueOrDefault((i, j)), TestContext.Current.CancellationToken);
        Assert.Equal(new (int?, int?)[] { (null, 20), (10, 21), (11, 22) }, steps.Select(s => (s.A, s.B)));
    }

    [Fact]
    public void ScaleFor_StaysWithinThePixelBudgetForAnyUsableSize()
    {
        const long budget = IPdfVisualComparer.MaxPagePixels;
        Assert.Equal(100.0 / 72, PdfVisualComparer.ScaleFor(595, 842, 100, budget), 9);
        foreach (var (w, h) in new[] { (14400.0, 14400.0), (200000.0, 200000.0), (1e9, 1e9), (200000.0, 3.0), (0.4, 0.4) })
        {
            var scale = PdfVisualComparer.ScaleFor(w, h, 100, budget);
            Assert.True(scale > 0, $"{w}x{h}");
            long pw = PdfiumRenderer.PixelsAt(w, scale), ph = PdfiumRenderer.PixelsAt(h, scale);
            Assert.True(pw * ph <= budget, $"{w}x{h}: {pw}x{ph}");
            Assert.True(Math.Max(pw, ph) <= IPdfVisualComparer.MaxPageSide, $"{w}x{h}: {pw}x{ph}");
        }
        Assert.Equal(0, PdfVisualComparer.ScaleFor(double.NaN, 842, 100, budget));
        Assert.Equal(0, PdfVisualComparer.ScaleFor(595, double.PositiveInfinity, 100, budget));
        Assert.Equal(0, PdfVisualComparer.ScaleFor(0, 842, 100, budget));
    }

    [Fact]
    public void TextHash_IsTheSha256OfTheNormalizedText()
    {
        var hash = PdfVisualComparer.TextHash("Total due 1.50 euro");

        Assert.Equal(System.Security.Cryptography.SHA256.HashData("Total due 1.50 euro"u8), hash);
    }

    [Fact]
    public void SameCharacters_IgnoresOrderAndSpacesOnly()
    {
        Assert.True(PdfVisualComparer.SameCharacters("Alpha Bravo", "Bravo Alpha"));
        Assert.False(PdfVisualComparer.SameCharacters("total 100", "total 1001"));
        Assert.False(PdfVisualComparer.SameCharacters("total 1001", "total 100")); // a character gone
        Assert.False(PdfVisualComparer.SameCharacters("ab", "a7"));
    }

    [Fact]
    public void WordSet_KeepsAtMostTheCap()
    {
        var text = string.Join(' ', Enumerable.Range(0, 10_000).Select(i => $"w{i}"));

        var words = PdfVisualComparer.WordSet(text, 2_000);

        Assert.Equal(2_000, words.Count);
        Assert.Contains("w0", words);
        Assert.Equal(new HashSet<string> { "a", "b" }, PdfVisualComparer.WordSet("a b a", 10));
    }

    [Fact]
    public void PairGap_StopsWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        Assert.ThrowsAny<OperationCanceledException>(() =>
            PageAligner.PairGap([1, 2, 3], [4, 5, 6], (_, _) => { if (++calls == 2) cts.Cancel(); return 0.5; }, cts.Token));
        Assert.InRange(calls, 2, 3); // stopped at the next row
    }

    private sealed class SyncProgress(Action<VisualCompareProgress> report) : IProgress<VisualCompareProgress>
    {
        public void Report(VisualCompareProgress value) => report(value);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
