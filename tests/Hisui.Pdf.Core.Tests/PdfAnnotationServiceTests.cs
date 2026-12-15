using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfAnnotationServiceTests
{
    private readonly PdfAnnotationService _sut = new();

    // ── helpers ──────────────────────────────────────────────────────────────

    private static bool IsValidPdf(byte[] bytes) =>
        bytes.Length > 4 &&
        bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F';

    private static int PageCount(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return doc.PageCount;
    }

    // ── watermark ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddTextWatermark_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(2);
        var result = await _sut.AddTextWatermarkAsync(pdf, "CONFIDENTIAL");
        Assert.True(IsValidPdf(result));
        Assert.Equal(2, PageCount(result));
    }

    [Fact]
    public async Task AddTextWatermark_WithCustomOptions_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var opts = new WatermarkOptions { Opacity = 0.5, RotationDegrees = 30, ColorHex = "#FF0000" };
        var result = await _sut.AddTextWatermarkAsync(pdf, "DRAFT", opts);
        Assert.True(IsValidPdf(result));
    }

    // ── highlight ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddHighlight_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var rect = new PdfRect(0.1, 0.2, 0.8, 0.3);
        var result = await _sut.AddHighlightAsync(pdf, 0, rect);
        Assert.True(IsValidPdf(result));
        Assert.Equal(1, PageCount(result));
    }

    [Fact]
    public async Task AddHighlight_OutOfRangePage_Throws()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.AddHighlightAsync(pdf, 5, new PdfRect(0, 0, 1, 1)));
    }

    // ── rectangle ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddRectangle_StrokeOnly_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.AddRectangleAsync(pdf, 0, new PdfRect(0.05, 0.05, 0.95, 0.95));
        Assert.True(IsValidPdf(result));
    }

    [Fact]
    public async Task AddRectangle_WithFill_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.AddRectangleAsync(pdf, 0, new PdfRect(0.2, 0.2, 0.6, 0.4), "#0000FF", "#AADDFF");
        Assert.True(IsValidPdf(result));
    }

    // ── free text ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddFreeText_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.1, 0.1, 0.5, 0.2), "Hello PDF");
        Assert.True(IsValidPdf(result));
    }

    [Fact]
    public async Task AddFreeText_WithZeroAreaRect_DoesNotThrow()
    {
        // A click (or sub-padding drag) yields a tiny/zero box; the padded inner rect must not go negative.
        var pdf = PdfFixtureBuilder.Create(1);
        var degenerate = new PdfRect(0.5, 0.5, 0.5, 0.5); // width = height = 0
        var result = await _sut.AddFreeTextAsync(pdf, 0, degenerate, "x");
        Assert.True(IsValidPdf(result));
    }

    [Fact]
    public async Task AddFreeText_WithSubPaddingRect_DoesNotThrow()
    {
        // ~3pt box on an A4 page (< the 6pt inner padding) — previously threw WidthAndHeightCannotBeNegative.
        var pdf = PdfFixtureBuilder.Create(1);
        var tiny = new PdfRect(0.5, 0.5, 0.505, 0.504);
        var result = await _sut.AddFreeTextAsync(pdf, 0, tiny, "x");
        Assert.True(IsValidPdf(result));
    }

    [Fact]
    public async Task AddFreeText_WithCharPitch_PlacesEachCharacterInItsOwnCell()
    {
        // Boxed-form mode (e.g. IBAN): 10 cells of 20pt starting 3pt inside the rect; the glyphs must be read back
        // in order, each inside its cell on an A4 page (595pt wide).
        var pdf = PdfFixtureBuilder.Create(1);
        var rect = new PdfRect(0.1, 0.5, 0.9, 0.55);
        var result = await _sut.AddFreeTextAsync(pdf, 0, rect, "IT60X05428", charPitchPoints: 20, background: false);
        Assert.True(IsValidPdf(result));

        var letters = (await new PdfTextExtractor().ExtractWordsAsync(result, 0))
            .Where(w => w.BoundingBox.Top >= 0.49)
            .OrderBy(w => w.BoundingBox.Left).ToList();
        Assert.Equal("IT60X05428", string.Concat(letters.Select(w => w.Text)));
        var cellStart = (0.1 * 595 + 3) / 595;
        var cellW = 20.0 / 595;
        for (var i = 0; i < letters.Count; i++)
        {
            Assert.InRange(letters[i].BoundingBox.Left, cellStart + i * cellW, cellStart + (i + 1) * cellW);
            Assert.InRange(letters[i].BoundingBox.Right, cellStart + i * cellW, cellStart + (i + 1) * cellW);
        }
    }

    [Fact]
    public async Task AddFreeText_MultiLine_DrawsOneLinePerNewline()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.1, 0.5, 0.9, 0.7), "first\nsecond", background: false);
        var words = (await new PdfTextExtractor().ExtractWordsAsync(result, 0)).Where(w => w.BoundingBox.Top >= 0.49).ToList();
        var first = Assert.Single(words, w => w.Text == "first");
        var second = Assert.Single(words, w => w.Text == "second");
        Assert.True(second.BoundingBox.Top > first.BoundingBox.Bottom - 0.001, "second line must sit below the first");
        Assert.InRange(Math.Abs(first.BoundingBox.Left - second.BoundingBox.Left), 0, 0.005); // same left edge (glyph bearings aside)
    }

    [Fact]
    public async Task ReadAllPlaced_MatchesPerPageRead()
    {
        var pdf = PdfFixtureBuilder.Create(3);
        pdf = await _sut.AddHighlightAsync(pdf, 0, new PdfRect(0.1, 0.1, 0.4, 0.15));
        pdf = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.2, 0.3, 0.6, 0.35), "zero", background: false);
        pdf = await _sut.AddRectangleAsync(pdf, 2, new PdfRect(0.5, 0.5, 0.8, 0.7), fillHex: "#00FF00");

        var all = await _sut.ReadAllPlacedAsync(pdf);

        Assert.Equal(3, all.Count);
        for (var p = 0; p < all.Count; p++)
            Assert.Equal(await _sut.ReadPlacedAsync(pdf, p), all[p]);
        Assert.Equal(2, all[0].Count);
        Assert.Empty(all[1]);
        Assert.Single(all[2]);
    }

    [Fact]
    public async Task AddFreeText_CanBeReadBackAndRemoved()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var rect = new PdfRect(0.2, 0.3, 0.6, 0.35);
        var withText = await _sut.AddFreeTextAsync(pdf, 0, rect, "Hello", "#FF0000", 14, charPitchPoints: 12, background: false);

        var info = Assert.Single(await _sut.ReadPlacedAsync(withText, 0));
        Assert.Equal(AnnotationTool.FreeText, info.Tool);
        Assert.Equal("Hello", info.Text);
        Assert.Equal(rect, info.Rect);
        Assert.Equal(14, info.FontSizePoints);
        Assert.Equal("#FF0000", info.ColorHex);
        Assert.Equal(12, info.CharPitchPoints);
        Assert.False(info.Background);
        Assert.Contains("Hello", (await new PdfTextExtractor().ExtractTextAsync(withText)).Replace(" ", "")); // cells read back as spaced letters

        // Redrawn with the same id (an edit or move): still one text, same identity.
        var redrawn = await _sut.AddFreeTextAsync(await _sut.RemovePlacedAsync(withText, 0, info.Id), 0, rect, "Hello again", id: info.Id);
        Assert.Equal(info.Id, Assert.Single(await _sut.ReadPlacedAsync(redrawn, 0)).Id);

        var removed = await _sut.RemovePlacedAsync(withText, 0, info.Id);
        Assert.True(IsValidPdf(removed));
        Assert.Empty(await _sut.ReadPlacedAsync(removed, 0));
        Assert.DoesNotContain("Hello", (await new PdfTextExtractor().ExtractTextAsync(removed)).Replace(" ", ""));
    }

    [Fact]
    public async Task RemoveFreeText_LeavesOtherFreeTextsAndTheWatermark()
    {
        var pdf = await _sut.AddTextWatermarkAsync(PdfFixtureBuilder.Create(1), "DRAFT");
        pdf = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.1, 0.1, 0.5, 0.15), "one");
        pdf = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.1, 0.2, 0.5, 0.25), "two");
        var texts = await _sut.ReadPlacedAsync(pdf, 0);
        Assert.Equal(["one", "two"], texts.Select(t => t.Text));

        var result = await _sut.RemovePlacedAsync(pdf, 0, texts[0].Id);
        Assert.Equal("two", Assert.Single(await _sut.ReadPlacedAsync(result, 0)).Text);
        Assert.NotNull(await _sut.ReadWatermarkAsync(result));
    }

    // ── placed annotations (tagged, read back, removed) ──────────────────────

    // A minimal valid 1×1 opaque PNG (white pixel).
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task ReadPlaced_ReturnsHighlightRectangleAndImage_WithTheirSettings()
    {
        var hl = new PdfRect(0.1, 0.1, 0.5, 0.15);
        var rc = new PdfRect(0.2, 0.2, 0.6, 0.4);
        var im = new PdfRect(0.3, 0.5, 0.4, 0.6);
        var pdf = await _sut.AddHighlightAsync(PdfFixtureBuilder.Create(1), 0, hl, "#00FF00", 0.25);
        pdf = await _sut.AddRectangleAsync(pdf, 0, rc, "#0000FF", "#AADDFF", 3.5);
        pdf = await _sut.AddImageOverlayAsync(pdf, 0, OnePixelPng, im);

        var placed = await _sut.ReadPlacedAsync(pdf, 0);
        Assert.Equal([AnnotationTool.Highlight, AnnotationTool.Rectangle, AnnotationTool.ImageOverlay], placed.Select(a => a.Tool));
        Assert.Equal(3, placed.Select(a => a.Id).Distinct().Count());

        Assert.Equal(hl, placed[0].Rect);
        Assert.Equal("#00FF00", placed[0].ColorHex);
        Assert.Equal(0.25, placed[0].Opacity, 3);

        Assert.Equal(rc, placed[1].Rect);
        Assert.Equal("#0000FF", placed[1].ColorHex);
        Assert.Equal("#AADDFF", placed[1].FillHex);
        Assert.Equal(3.5, placed[1].LineWidth, 3);

        Assert.Equal(im, placed[2].Rect);
        Assert.Equal(OnePixelPng, placed[2].ImageBytes);

        // An unfilled rectangle reads back with no fill.
        var unfilled = await _sut.AddRectangleAsync(PdfFixtureBuilder.Create(1), 0, rc);
        Assert.Null(Assert.Single(await _sut.ReadPlacedAsync(unfilled, 0)).FillHex);

        // ToInputModel carries everything needed to redraw it.
        var model = placed[1].ToInputModel();
        Assert.Equal(AnnotationTool.Rectangle, model.Tool);
        Assert.Equal(rc, model.Rect);
        Assert.Equal("#AADDFF", model.FillHex);
        Assert.Equal(3.5, model.LineWidth, 3);
        Assert.Equal(OnePixelPng, placed[2].ToInputModel().ImageBytes);
    }

    [Fact]
    public async Task RemovePlaced_RemovesExactlyThatOne_LeavesOthersAndWatermark()
    {
        var pdf = await _sut.AddTextWatermarkAsync(PdfFixtureBuilder.Create(1), "DRAFT");
        pdf = await _sut.AddHighlightAsync(pdf, 0, new PdfRect(0.1, 0.1, 0.5, 0.15));
        pdf = await _sut.AddRectangleAsync(pdf, 0, new PdfRect(0.2, 0.2, 0.6, 0.4));
        pdf = await _sut.AddFreeTextAsync(pdf, 0, new PdfRect(0.1, 0.5, 0.5, 0.55), "keep me");
        pdf = await _sut.AddImageOverlayAsync(pdf, 0, OnePixelPng, new PdfRect(0.3, 0.6, 0.4, 0.7));
        var placed = await _sut.ReadPlacedAsync(pdf, 0);
        Assert.Equal(4, placed.Count);

        var result = await _sut.RemovePlacedAsync(pdf, 0, placed[1].Id);
        Assert.True(IsValidPdf(result));
        var left = await _sut.ReadPlacedAsync(result, 0);
        Assert.Equal([placed[0].Id, placed[2].Id, placed[3].Id], left.Select(a => a.Id));
        Assert.Equal([AnnotationTool.Highlight, AnnotationTool.FreeText, AnnotationTool.ImageOverlay], left.Select(a => a.Tool));
        Assert.NotNull(await _sut.ReadWatermarkAsync(result));
        Assert.Equal(0, Balance(PageContent(result)));
        Assert.Contains("keep", (await new PdfTextExtractor().ExtractTextAsync(result)));

        // A move: remove, redraw elsewhere with the same id.
        var target = new PdfRect(0.5, 0.5, 0.9, 0.55);
        var moved = await _sut.AddHighlightAsync(await _sut.RemovePlacedAsync(result, 0, placed[0].Id), 0, target, id: placed[0].Id);
        var afterMove = await _sut.ReadPlacedAsync(moved, 0);
        Assert.Equal(3, afterMove.Count);
        Assert.Equal(target, Assert.Single(afterMove, a => a.Id == placed[0].Id).Rect);
    }

    [Fact]
    public async Task AddFreeText_BoldItalic_ReadsBackStyleAndStaysExtractable()
    {
        var pdf = await _sut.AddFreeTextAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.5, 0.9, 0.55), "Styled", background: false, bold: true, italic: true);
        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));
        Assert.Equal(AnnotationTool.FreeText, placed.Tool);
        Assert.True(placed.Bold);
        Assert.True(placed.Italic);
        Assert.Equal("Styled", placed.Text);
        Assert.Contains("Styled", (await new PdfTextExtractor().ExtractTextAsync(pdf)).Replace(" ", ""));

        var model = placed.ToInputModel();
        Assert.True(model.Bold);
        Assert.True(model.Italic);

        // Plain text reads back unstyled.
        var plain = await _sut.AddFreeTextAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.5, 0.9, 0.55), "Plain");
        var plainPlaced = Assert.Single(await _sut.ReadPlacedAsync(plain, 0));
        Assert.False(plainPlaced.Bold);
        Assert.False(plainPlaced.Italic);
        Assert.Equal("Plain", plainPlaced.Text);
    }

    [Fact]
    public async Task FreeText_TaggedWithTheOldKey_IsStillReadAndRemoved()
    {
        // A PDF saved by the previous build: the free text's stream carries /HisuiFreeText (no /Tool, /Bold, /Italic).
        var rect = new PdfRect(0.2, 0.3, 0.6, 0.35);
        var pdf = await _sut.AddFreeTextAsync(PdfFixtureBuilder.Create(1), 0, rect, "Legacy", "#FF0000", 14, charPitchPoints: 12, background: false);
        byte[] legacy;
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify))
        {
            var content = (PdfSharp.Pdf.PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)doc.Pages[0].Contents.Elements[^1]).Value;
            var tag = content.Elements.GetDictionary("/HisuiAnnot")!;
            foreach (var k in new[] { "/Tool", "/Bold", "/Italic" }) tag.Elements.Remove(k);
            content.Elements.Remove("/HisuiAnnot");
            content.Elements["/HisuiFreeText"] = tag;
            using var ms = new MemoryStream();
            doc.Save(ms);
            legacy = ms.ToArray();
        }

        var placed = Assert.Single(await _sut.ReadPlacedAsync(legacy, 0));
        Assert.Equal(AnnotationTool.FreeText, placed.Tool);
        Assert.Equal("Legacy", placed.Text);
        Assert.Equal(rect, placed.Rect);
        Assert.Equal(14, placed.FontSizePoints);
        Assert.Equal("#FF0000", placed.ColorHex);
        Assert.Equal(12, placed.CharPitchPoints);
        Assert.False(placed.Background);

        var removed = await _sut.RemovePlacedAsync(legacy, 0, placed.Id);
        Assert.Empty(await _sut.ReadPlacedAsync(removed, 0));
        Assert.DoesNotContain("Legacy", (await new PdfTextExtractor().ExtractTextAsync(removed)).Replace(" ", ""));
    }

    // ── sticky note ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AddStickyNote_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.AddStickyNoteAsync(pdf, 0, 0.5, 0.5, "Review this section");
        Assert.True(IsValidPdf(result));
    }

    // ── chaining ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ChainMultipleAnnotations_PreservesPageCount()
    {
        var pdf = PdfFixtureBuilder.Create(3);
        var step1 = await _sut.AddTextWatermarkAsync(pdf, "DRAFT");
        var step2 = await _sut.AddRectangleAsync(step1, 1, new PdfRect(0.1, 0.1, 0.9, 0.2));
        var step3 = await _sut.AddHighlightAsync(step2, 2, new PdfRect(0.2, 0.3, 0.7, 0.4));
        Assert.Equal(3, PageCount(step3));
    }

    // ── editable watermark ───────────────────────────────────────────────────

    /// <summary>The page's content streams joined, as a viewer reads them.</summary>
    private static string PageContent(byte[] pdf, int page = 0)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return string.Join("\n", doc.Pages[page].Contents.Elements
            .Select(e => (PdfSharp.Pdf.PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)e).Value)
            .Select(d => System.Text.Encoding.Latin1.GetString(d.Stream.UnfilteredValue)));
    }

    private static int Balance(string content) =>
        System.Text.RegularExpressions.Regex.Count(content, @"(?<!\S)q(?!\S)") -
        System.Text.RegularExpressions.Regex.Count(content, @"(?<!\S)Q(?!\S)");

    [Fact]
    public async Task Watermark_IsReplaced_ReadBack_AndRemoved()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 2);
        Assert.Null(await _sut.ReadWatermarkAsync(pdf));

        var first = await _sut.AddTextWatermarkAsync(pdf, "BOZZA");
        // A later mark-up wraps the earlier streams in q/Q: removing the watermark must keep the nesting balanced.
        var marked = await _sut.AddHighlightAsync(first, 0, new PdfRect(0.1, 0.1, 0.3, 0.2));
        var second = await _sut.AddTextWatermarkAsync(marked, "COPIA è", new WatermarkOptions { Opacity = 0.5, FontSizePoints = 40, RotationDegrees = 30, ColorHex = "#FF0000" });

        var info = await _sut.ReadWatermarkAsync(second);
        Assert.NotNull(info);
        Assert.Equal("COPIA è", info.Text);
        Assert.Equal(0.5, info.Options.Opacity, 3);
        Assert.Equal(40, info.Options.FontSizePoints, 3);
        Assert.Equal(30, info.Options.RotationDegrees, 3);
        Assert.Equal("#FF0000", info.Options.ColorHex);
        for (var p = 0; p < 2; p++)
        {
            var content = PageContent(second, p);
            Assert.DoesNotContain("(BOZZA)", content); // the old one is gone, not drawn underneath
            Assert.Equal(0, Balance(content));
        }

        var removed = await _sut.RemoveWatermarkAsync(second);
        Assert.Null(await _sut.ReadWatermarkAsync(removed));
        var left = PageContent(removed);
        Assert.Equal(0, Balance(left));
        Assert.Contains("Contratto", left);
        Assert.Contains(" re", left); // the highlight stays
    }

    // ── review markup: real annotations ──────────────────────────────────────

    /// <summary>A one-page A4 document laid out as <paramref name="frame"/>: plain, /Rotate 90, a CropBox off the origin,
    /// that crop plus /Rotate 270, or a MediaBox off the origin plus /Rotate 180.</summary>
    private static byte[] Framed(string frame)
    {
        using var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.Create(1)), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];
        PdfSharp.Pdf.PdfArray Box(params double[] v) => new(doc, v.Select(x => (PdfSharp.Pdf.PdfItem)new PdfSharp.Pdf.PdfReal(x)).ToArray());
        switch (frame)
        {
            case "rotate90": page.Rotate = 90; break;
            case "crop": page.Elements["/CropBox"] = Box(60, 80, 520, 760); break;
            case "crop270": page.Elements["/CropBox"] = Box(60, 80, 520, 760); page.Rotate = 270; break;
            case "media180": page.Elements["/MediaBox"] = Box(100, -50, 695, 792); page.Rotate = 180; break;
        }
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    private static async Task<(double W, double H)> VisualSize(byte[] pdf)
    {
        var size = (await new PdfiumRenderer().GetPageSizesAsync(pdf))[0];
        return (size.Width, size.Height);
    }

    /// <summary>Bounds (normalised) of the pixels that differ between two 72-dpi renders; null when none do.</summary>
    private static async Task<PdfRect?> ChangedArea(byte[] before, byte[] after)
    {
        var renderer = new PdfiumRenderer();
        var a = await renderer.RenderPageAsync(before, 0, 72);
        var b = await renderer.RenderPageAsync(after, 0, 72);
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
            {
                var i = y * a.Stride + x * 4;
                if (Math.Abs(a.Bgra[i] - b.Bgra[i]) + Math.Abs(a.Bgra[i + 1] - b.Bgra[i + 1]) + Math.Abs(a.Bgra[i + 2] - b.Bgra[i + 2]) < 30) continue;
                (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
            }
        return maxX < 0 ? null : new PdfRect((double)minX / a.Width, (double)minY / a.Height, (double)(maxX + 1) / a.Width, (double)(maxY + 1) / a.Height);
    }

    /// <summary>The page changed only inside <paramref name="expected"/> (grown by <paramref name="padPt"/>), and across at
    /// least most of its width (and height, when <paramref name="checkHeight"/>): the drawing is where it was placed.</summary>
    private static async Task AssertDrawnIn(byte[] before, byte[] after, PdfRect expected, double padPt, bool checkHeight, string because)
    {
        var (vw, vh) = await VisualSize(after);
        var changed = await ChangedArea(before, after);
        Assert.True(changed is not null, $"{because}: nothing was drawn");
        var c = changed.Value;
        var (px, py) = ((padPt + 1.5) / vw, (padPt + 1.5) / vh);
        Assert.True(c.Left >= expected.Left - px && c.Right <= expected.Right + px && c.Top >= expected.Top - py && c.Bottom <= expected.Bottom + py,
            $"{because}: drawn at {c}, expected inside {expected}");
        Assert.True(c.Width >= expected.Width * 0.8, $"{because}: drawn {c.Width * vw:0.#} pt wide, expected about {expected.Width * vw:0.#}");
        if (checkHeight) Assert.True(c.Height >= expected.Height * 0.8, $"{because}: drawn {c.Height * vh:0.#} pt high, expected about {expected.Height * vh:0.#}");
    }

    private static async Task AssertSamePoints(byte[] pdf, PdfStrokes expected, PdfStrokes? actual)
    {
        Assert.NotNull(actual);
        var (vw, vh) = await VisualSize(pdf);
        Assert.Equal(expected.Strokes.Count, actual.Strokes.Count);
        for (var s = 0; s < expected.Strokes.Count; s++)
        {
            Assert.Equal(expected.Strokes[s].Count, actual.Strokes[s].Count);
            for (var i = 0; i < expected.Strokes[s].Count; i++)
            {
                var (e, a) = (expected.Strokes[s][i], actual.Strokes[s][i]);
                Assert.True(Math.Abs(e.X - a.X) * vw <= 0.5 && Math.Abs(e.Y - a.Y) * vh <= 0.5, $"point {s}/{i}: wrote {e}, read {a}");
            }
        }
    }

    private static void AssertSameRect(PdfRect expected, PdfRect actual, (double W, double H) size)
    {
        Assert.True(Math.Abs(expected.Left - actual.Left) * size.W <= 0.5 && Math.Abs(expected.Right - actual.Right) * size.W <= 0.5
            && Math.Abs(expected.Top - actual.Top) * size.H <= 0.5 && Math.Abs(expected.Bottom - actual.Bottom) * size.H <= 0.5,
            $"wrote {expected}, read {actual}");
    }

    private static PdfSharp.Pdf.PdfDictionary SingleAnnot(byte[] pdf)
    {
        var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var annots = doc.Pages[0].Elements.GetArray("/Annots")!;
        return (PdfSharp.Pdf.PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)Assert.Single(annots.Elements)).Value;
    }

    private static PdfStrokes Quad(double l, double t, double r, double b) =>
        new([[new(l, t), new(r, t), new(l, b), new(r, b)]]);

    public static readonly TheoryData<string> Frames = new("plain", "rotate90", "crop", "crop270", "media180");

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task Underline_IsARealAnnotation_ReadBackAndDrawnInPlace(string frame)
    {
        var pdf = Framed(frame);
        var quads = new PdfStrokes([
            [new(0.20, 0.30), new(0.60, 0.30), new(0.20, 0.33), new(0.60, 0.33)],
            [new(0.10, 0.34), new(0.45, 0.34), new(0.10, 0.37), new(0.45, 0.37)]]);
        var result = await _sut.AddMarkupAsync(pdf, 0,
            new AnnotationInputModel { Tool = AnnotationTool.Underline, Strokes = quads, ColorHex = "#FF0000", Opacity = 0.8 }, "tester");

        var placed = Assert.Single(await _sut.ReadPlacedAsync(result, 0));
        Assert.Equal(AnnotationTool.Underline, placed.Tool);
        await AssertSamePoints(result, quads, placed.Strokes);
        AssertSameRect(new PdfRect(0.10, 0.30, 0.60, 0.37), placed.Rect, await VisualSize(result));
        Assert.Equal("#FF0000", placed.ColorHex);
        Assert.Equal(0.8, placed.Opacity, 3);

        var a = SingleAnnot(result);
        Assert.Equal("/Underline", a.Elements.GetName("/Subtype"));
        Assert.Equal(16, a.Elements.GetArray("/QuadPoints")!.Elements.Count);
        Assert.NotNull(a.Elements.GetDictionary("/AP")?.Elements.GetDictionary("/N"));
        Assert.Equal(placed.Id, a.Elements.GetString("/NM"));
        Assert.Equal("tester", a.Elements.GetString("/T"));
        Assert.StartsWith("D:", a.Elements.GetString("/M"));
        Assert.Equal(4, a.Elements.GetInteger("/F"));

        // The underlines sit along the bottom of each line: the drawing spans the lines' width, within their boxes.
        await AssertDrawnIn(pdf, result, placed.Rect, 1, checkHeight: false, frame);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task PolygonAndArrow_RoundTripAndDrawInPlace(string frame)
    {
        var pdf = Framed(frame);
        var vertices = new PdfStrokes([[new(0.20, 0.20), new(0.70, 0.25), new(0.55, 0.60), new(0.25, 0.50)]]);
        var polygon = await _sut.AddMarkupAsync(pdf, 0,
            new AnnotationInputModel { Tool = AnnotationTool.Polygon, Strokes = vertices, ColorHex = "#0000FF", FillHex = "#AADDFF", Opacity = 1, LineWidth = 3 });
        var p = Assert.Single(await _sut.ReadPlacedAsync(polygon, 0));
        Assert.Equal(AnnotationTool.Polygon, p.Tool);
        await AssertSamePoints(polygon, vertices, p.Strokes);
        Assert.Equal(3, p.LineWidth, 3);
        Assert.Equal("#AADDFF", p.FillHex);
        Assert.Equal("/Polygon", SingleAnnot(polygon).Elements.GetName("/Subtype"));
        await AssertDrawnIn(pdf, polygon, p.Rect, 3, checkHeight: true, frame);

        var ends = new PdfStrokes([[new(0.15, 0.80), new(0.75, 0.70)]]);
        var arrow = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Arrow, Strokes = ends, ColorHex = "#FF0000", Opacity = 1, LineWidth = 2 });
        var ar = Assert.Single(await _sut.ReadPlacedAsync(arrow, 0));
        Assert.Equal(AnnotationTool.Arrow, ar.Tool);
        await AssertSamePoints(arrow, ends, ar.Strokes);
        var a = SingleAnnot(arrow);
        Assert.Equal("/Line", a.Elements.GetName("/Subtype"));
        Assert.Equal(["/None", "/OpenArrow"], a.Elements.GetArray("/LE")!.Elements.Select(e => e.ToString()));
        Assert.Equal(2, a.Elements.GetDictionary("/BS")!.Elements.GetReal("/W"), 3);
        await AssertDrawnIn(pdf, arrow, ar.Rect, 6, checkHeight: true, frame); // the head reaches 4 pt off the shaft
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task Ink_RoundTripsAndDrawsInPlace(string frame)
    {
        var pdf = Framed(frame);
        // Zigzags: every point is a corner, so the simplification keeps them all.
        var strokes = new PdfStrokes([
            [new(0.30, 0.30), new(0.40, 0.45), new(0.50, 0.30), new(0.60, 0.45)],
            [new(0.30, 0.55), new(0.45, 0.65)]]);
        var result = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Ink, Strokes = strokes, ColorHex = "#008000", Opacity = 1, LineWidth = 2 });

        var placed = Assert.Single(await _sut.ReadPlacedAsync(result, 0));
        Assert.Equal(AnnotationTool.Ink, placed.Tool);
        await AssertSamePoints(result, strokes, placed.Strokes);
        Assert.Equal(2, SingleAnnot(result).Elements.GetArray("/InkList")!.Elements.Count);
        await AssertDrawnIn(pdf, result, placed.Rect, 2, checkHeight: true, frame);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task StampAndEllipse_RoundTripTheirRectAndDrawInIt(string frame)
    {
        var pdf = Framed(frame);
        var rect = new PdfRect(0.30, 0.40, 0.70, 0.48);
        var stamp = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel
        {
            Tool = AnnotationTool.Stamp, Rect = rect, StampName = "Approved", Text = "APPROVATO", Subtitle = "mario · 08/12/2026",
            ColorHex = "#008000", Opacity = 1,
        }, "mario");
        var s = Assert.Single(await _sut.ReadPlacedAsync(stamp, 0));
        Assert.Equal(AnnotationTool.Stamp, s.Tool);
        AssertSameRect(rect, s.Rect, await VisualSize(stamp));
        Assert.Equal(("Approved", "APPROVATO", "mario · 08/12/2026"), (s.StampName, s.Text, s.Subtitle));
        var a = SingleAnnot(stamp);
        Assert.Equal(("/Stamp", "/Approved"), (a.Elements.GetName("/Subtype"), a.Elements.GetName("/Name")));
        Assert.Equal("APPROVATO\nmario · 08/12/2026", a.Elements.GetString("/Contents"));
        await AssertDrawnIn(pdf, stamp, rect, 0, checkHeight: true, frame);

        var ellipse = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Ellipse, Rect = rect, ColorHex = "#FF0000", Opacity = 1, LineWidth = 2 });
        var e = Assert.Single(await _sut.ReadPlacedAsync(ellipse, 0));
        AssertSameRect(rect, e.Rect, await VisualSize(ellipse));
        Assert.Equal("/Circle", SingleAnnot(ellipse).Elements.GetName("/Subtype"));
        await AssertDrawnIn(pdf, ellipse, rect, 0, checkHeight: true, frame);
    }

    [Fact]
    public async Task Markup_ShowsInTheCommentsPanel()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        foreach (var (tool, strokes) in new (AnnotationTool, PdfStrokes?)[]
                 {
                     (AnnotationTool.StrikeOut, Quad(0.1, 0.1, 0.5, 0.12)), (AnnotationTool.Squiggly, Quad(0.1, 0.2, 0.5, 0.22)),
                     (AnnotationTool.Line, new([[new(0.1, 0.3), new(0.5, 0.3)]])), (AnnotationTool.Polyline, new([[new(0.1, 0.4), new(0.3, 0.45), new(0.5, 0.4)]])),
                 })
            pdf = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = tool, Strokes = strokes, ColorHex = "#FF0000", Opacity = 1 });
        pdf = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Stamp, Rect = new PdfRect(0.5, 0.5, 0.8, 0.6), StampName = "Draft", Text = "DRAFT", ColorHex = "#0000FF", Opacity = 1 });

        var comments = await new PdfCommentService().ReadCommentsAsync(pdf);
        Assert.Equal(["StrikeOut", "Squiggly", "Line", "PolyLine", "Stamp"], comments.Select(c => c.Subtype));
        Assert.Equal("DRAFT", comments[^1].Text);
        Assert.Equal([AnnotationTool.StrikeOut, AnnotationTool.Squiggly, AnnotationTool.Line, AnnotationTool.Polyline, AnnotationTool.Stamp],
            (await _sut.ReadPlacedAsync(pdf, 0)).Select(p => p.Tool));
    }

    [Fact]
    public async Task Markup_RedrawnWithItsId_IsRewrittenInPlace_KeepingItsReplies()
    {
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0,
            new AnnotationInputModel { Tool = AnnotationTool.Line, Strokes = new([[new(0.1, 0.1), new(0.4, 0.2)]]), ColorHex = "#FF0000", Opacity = 1 });
        var comments = new PdfCommentService();
        pdf = await comments.ReplyAsync(pdf, 0, 0, "ok", "reviewer");
        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));

        // A move: same id, the geometry shifted with the rect.
        var target = new PdfRect(0.5, 0.6, 0.5 + placed.Rect.Width, 0.6 + placed.Rect.Height);
        var moved = await _sut.AddMarkupAsync(pdf, 0, placed.ToInputModel().MovedTo(target), id: placed.Id);
        var after = Assert.Single(await _sut.ReadPlacedAsync(moved, 0));
        Assert.Equal(placed.Id, after.Id);
        AssertSameRect(target, after.Rect, (595, 842));
        await AssertSamePoints(moved, new PdfStrokes([[new(0.5, 0.6), new(0.8, 0.7)]]), after.Strokes);
        var thread = await comments.ReadCommentsAsync(moved);
        Assert.Equal(2, thread.Count);
        Assert.Equal(thread[0].AnnotIndex, thread[1].InReplyTo); // the reply still points at the moved line

        // Removing it takes the reply along.
        var removed = await _sut.RemovePlacedAsync(moved, 0, placed.Id);
        Assert.Empty(await _sut.ReadPlacedAsync(removed, 0));
        Assert.Empty(await comments.ReadCommentsAsync(removed));
    }

    [Fact]
    public async Task Markup_LeavesForeignAnnotationsAlone_AndRemoveTakesOnlyItsOwn()
    {
        var comments = new PdfCommentService();
        var pdf = await comments.AddCommentAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.1, 0.1, 0.1), "note", "someone");
        pdf = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Ellipse, Rect = new PdfRect(0.3, 0.3, 0.5, 0.4), ColorHex = "#FF0000", Opacity = 1 });
        pdf = await _sut.AddHighlightAsync(pdf, 0, new PdfRect(0.1, 0.5, 0.4, 0.55));

        var placed = await _sut.ReadPlacedAsync(pdf, 0);
        Assert.Equal([AnnotationTool.Highlight, AnnotationTool.Ellipse], placed.Select(p => p.Tool)); // the note is not ours
        Assert.Equal(await _sut.ReadPlacedAsync(pdf, 0), (await _sut.ReadAllPlacedAsync(pdf))[0]); // value equality, strokes included

        var removed = await _sut.RemovePlacedAsync(pdf, 0, placed[1].Id);
        Assert.Equal([AnnotationTool.Highlight], (await _sut.ReadPlacedAsync(removed, 0)).Select(p => p.Tool));
        Assert.Equal("note", Assert.Single(await comments.ReadCommentsAsync(removed)).Text);
    }

    [Fact]
    public async Task Ink_IsSimplified()
    {
        // 200 points on a straight line with sub-tolerance jitter: two points are enough.
        var points = Enumerable.Range(0, 200).Select(i => new PdfPoint(0.1 + i * 0.003, 0.5 + (i % 2) * 0.0002)).ToList();
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0,
            new AnnotationInputModel { Tool = AnnotationTool.Ink, Strokes = new([points]), ColorHex = "#000000", Opacity = 1 });
        var stroke = Assert.Single(Assert.Single(await _sut.ReadPlacedAsync(pdf, 0)).Strokes!.Strokes);
        Assert.Equal(2, stroke.Count);
    }

    [Fact]
    public async Task Markup_RejectsMissingGeometryAndNonMarkupTools()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Highlight }));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Polygon, Strokes = new([[new(0.1, 0.1), new(0.2, 0.2)]]) }));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Stamp, Rect = new PdfRect(0.1, 0.1, 0.3, 0.2) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.AddMarkupAsync(pdf, 3, new AnnotationInputModel { Tool = AnnotationTool.Ellipse, Rect = new PdfRect(0.1, 0.1, 0.3, 0.2) }));
    }

    [Fact]
    public void ForWords_SnapsADragToTheWordsUnderIt_OneQuadPerLine()
    {
        TextWord W(string t, double l, bool second, double r) =>
            new() { Text = t, BoundingBox = second ? new PdfRect(l, 0.34, r, 0.36) : new PdfRect(l, 0.30, r, 0.32) };
        var words = new[]
        {
            W("one", 0.10, false, 0.18), W("two", 0.20, false, 0.28), W("three", 0.30, false, 0.40),
            W("four", 0.10, true, 0.19), W("five", 0.21, true, 0.29), W("six", 0.31, true, 0.37),
        };

        // From "two" on the first line to "four" on the second: like a selection, the rest of line one and the start of two.
        var quads = PdfStrokes.ForWords(words, new PdfPoint(0.25, 0.31), new PdfPoint(0.12, 0.35));
        Assert.NotNull(quads);
        Assert.Equal(2, quads.Strokes.Count);
        Assert.Equal([new(0.20, 0.30), new(0.40, 0.30), new(0.20, 0.32), new(0.40, 0.32)], quads.Strokes[0]);
        Assert.Equal([new(0.10, 0.34), new(0.19, 0.34), new(0.10, 0.36), new(0.19, 0.36)], quads.Strokes[1]);

        // A flat drag along one line takes just the words it crosses.
        var flat = PdfStrokes.ForWords(words, new PdfPoint(0.21, 0.35), new PdfPoint(0.36, 0.35));
        Assert.Equal([new(0.21, 0.34), new(0.37, 0.34), new(0.21, 0.36), new(0.37, 0.36)], Assert.Single(flat!.Strokes));

        // Over empty space nothing is marked, even though some word is always "nearest".
        Assert.Null(PdfStrokes.ForWords(words, new PdfPoint(0.6, 0.7), new PdfPoint(0.8, 0.75), 0.005, 0.005));
    }

    [Fact]
    public void MovedTo_MapsTheStrokesWithTheRect()
    {
        var model = new AnnotationInputModel
        {
            Tool = AnnotationTool.Line, Rect = new PdfRect(0.1, 0.2, 0.3, 0.2), // a horizontal line: no height
            Strokes = new([[new(0.1, 0.2), new(0.3, 0.2)]]),
        };
        var moved = model.MovedTo(new PdfRect(0.5, 0.6, 0.9, 0.62));
        // Width doubled; no height to scale, so the line only follows the top edge.
        Assert.Equal([(0.5, 0.6), (0.9, 0.6)], moved.Strokes!.Points.Select(p => (Math.Round(p.X, 9), Math.Round(p.Y, 9))));
        Assert.Equal(new PdfRect(0.5, 0.6, 0.9, 0.62), moved.Rect);
        Assert.Null(new AnnotationInputModel { Tool = AnnotationTool.Rectangle }.MovedTo(new PdfRect(0, 0, 1, 1)).Strokes);
    }

    [Fact]
    public void GrownTo_GrowsOnlyShortSidesAboutTheCentre_AndKeepsThemOnThePage()
    {
        var thin = new PdfRect(0.1, 0.2, 0.3, 0.203);
        Assert.Equal(new PdfRect(0.1, 0.1975, 0.3, 0.2055), Round(thin.GrownTo(0.008, 0.008)));
        Assert.Equal(thin, thin.GrownTo(0.008, 0.002)); // long enough both ways: untouched, bit for bit
        Assert.Equal(new PdfRect(0.992, 0.5, 1, 0.5), Round(new PdfRect(0.999, 0.5, 0.999, 0.5).GrownTo(0.008, 0))); // at the edge: shifted back in
        Assert.Equal(new PdfRect(0, 0, 0.008, 0.008), Round(new PdfRect(0, 0, 0, 0).GrownTo(0.008, 0.008)));
    }

    private static PdfRect Round(PdfRect r) => new(Math.Round(r.Left, 9), Math.Round(r.Top, 9), Math.Round(r.Right, 9), Math.Round(r.Bottom, 9));

    private static IEnumerable<(double, double)> Rounded(AnnotationInputModel m) => m.Strokes!.Points.Select(p => (Math.Round(p.X, 9), Math.Round(p.Y, 9)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovedTo_TheBoxItWasShownIn_DoesNotStretchAThinStrokeIntoTheBox(bool vertical)
    {
        // A line 3 px off straight on a 1000 px page, shown in the 8 px minimum box (as the pending box and the placed
        // layer do). Flipping X and Y gives the near-vertical case.
        PdfPoint P(double along, double across) => vertical ? new(across, along) : new(along, across);
        PdfRect R(double a1, double c1, double a2, double c2) => vertical ? new(c1, a1, c2, a2) : new(a1, c1, a2, c2);
        var strokes = new PdfStrokes([[P(0.1, 0.2), P(0.3, 0.203)]]);
        var model = new AnnotationInputModel { Tool = AnnotationTool.Line, Rect = strokes.Bounds, Strokes = strokes };
        var shown = model.Rect.GrownTo(0.008, 0.008);
        Assert.Equal(R(0.1, 0.1975, 0.3, 0.2055), Round(shown));

        // Committed where it was shown: nothing moves.
        var same = model.MovedTo(shown, shown);
        Assert.Equal(Rounded(model), Rounded(same));
        Assert.Equal(Round(model.Rect), Round(same.Rect));

        // Made longer only: the cross axis is untouched, the long axis scales.
        var longer = model.MovedTo(R(0.1, 0.1975, 0.5, 0.2055), shown);
        Assert.Equal([ToTuple(P(0.1, 0.2)), ToTuple(P(0.5, 0.203))], Rounded(longer));
        Assert.Equal(R(0.1, 0.2, 0.5, 0.203), Round(longer.Rect));

        // Moved: a plain shift.
        var moved = model.MovedTo(R(0.4, 0.5975, 0.6, 0.6055), shown);
        Assert.Equal([ToTuple(P(0.4, 0.6)), ToTuple(P(0.6, 0.603))], Rounded(moved));

        // What the single-rect overload does with that box (the bug this overload exists for): the 3 px rise becomes 8.
        var stretched = model.MovedTo(shown);
        var rise = stretched.Strokes!.Strokes[0].Select(p => vertical ? p.X : p.Y).ToArray();
        Assert.Equal(0.008, Math.Round(rise[1] - rise[0], 9));

        static (double, double) ToTuple(PdfPoint p) => (Math.Round(p.X, 9), Math.Round(p.Y, 9));
    }

    [Fact]
    public void MovedTo_TheBoxItWasShownIn_KeepsADotADot()
    {
        var dot = new PdfStrokes([[new(0.5, 0.5)]]);
        var model = new AnnotationInputModel { Tool = AnnotationTool.Ink, Rect = dot.Bounds, Strokes = dot };
        var shown = model.Rect.GrownTo(0.008, 0.008);
        var bigger = model.MovedTo(new PdfRect(shown.Left, shown.Top, shown.Right + 0.008, shown.Bottom + 0.008), shown);
        Assert.Equal([(0.504, 0.504)], Rounded(bigger)); // the box doubled from its top-left corner: the dot stays its centre
        Assert.Equal(0, bigger.Rect.Width, 9);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task Ink_ADot_RoundTripsAndDraws(string frame)
    {
        var pdf = Framed(frame);
        var dot = new PdfStrokes([[new(0.4, 0.6)]]);
        var result = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.Ink, Strokes = dot, ColorHex = "#000000", Opacity = 1, LineWidth = 4 });
        var placed = Assert.Single(await _sut.ReadPlacedAsync(result, 0));
        await AssertSamePoints(result, dot, placed.Strokes);
        await AssertDrawnIn(pdf, result, placed.Rect, 3, checkHeight: false, frame);
    }

    [Fact]
    public async Task Stamp_OnAPageTurned90_ReadsUprightLikeOnAnUnturnedPage()
    {
        // The same 170 × 44 pt stamp at the same visual place (in points) on a plain page and on a /Rotate 90 page.
        async Task<(byte[] Gray, int W, int H)> StampPixels(string frame)
        {
            var pdf = Framed(frame);
            var (vw, vh) = await VisualSize(pdf);
            var rect = new PdfRect(100 / vw, 120 / vh, 270 / vw, 164 / vh);
            var stamped = await _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel
            {
                Tool = AnnotationTool.Stamp, Rect = rect, StampName = "Approved", Text = "APPROVED", Subtitle = "tester · 08/12/2026",
                ColorHex = "#000000", Opacity = 1,
            });
            var bmp = await new PdfiumRenderer().RenderPageAsync(stamped, 0, 72);
            var (x0, y0) = ((int)Math.Round(100 * bmp.Width / vw), (int)Math.Round(120 * bmp.Height / vh));
            var gray = new byte[170 * 44];
            for (var y = 0; y < 44; y++)
                for (var x = 0; x < 170; x++)
                {
                    var i = (y0 + y) * bmp.Stride + (x0 + x) * 4;
                    gray[y * 170 + x] = (byte)((bmp.Bgra[i] + bmp.Bgra[i + 1] + bmp.Bgra[i + 2]) / 3);
                }
            return (gray, 170, 44);
        }
        static double Diff(byte[] a, byte[] b) => a.Zip(b).Average(p => Math.Abs(p.First - p.Second));

        var plain = await StampPixels("plain");
        var turned = await StampPixels("rotate90");
        Assert.True(plain.Gray.Count(g => g < 128) > 300, "the stamp should leave dark text and frame pixels");
        var upsideDown = plain.Gray.Reverse().ToArray(); // the plain stamp turned 180°
        var (same, flipped) = (Diff(plain.Gray, turned.Gray), Diff(upsideDown, turned.Gray));
        Assert.True(same < flipped / 4, $"stamp on the turned page differs from the plain one by {same:0.0} (vs {flipped:0.0} if upside down)");
    }
}
