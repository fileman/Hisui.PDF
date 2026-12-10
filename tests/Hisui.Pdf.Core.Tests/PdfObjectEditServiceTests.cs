using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Object editing (<see cref="PdfObjectEditService"/>): fixtures are written by hand (<see cref="RawPdf"/>) so the page
/// holds exactly the constructs PDFium's own content regeneration damages (CMYK fill, character and word spacing, an
/// inline image, a shading) next to the image that is edited; those must render pixel-identical afterwards.
/// </summary>
public sealed partial class PdfObjectEditServiceTests : IDisposable
{
    private readonly PdfiumRenderer _renderer = new();
    private readonly PdfObjectEditService _sut;

    public PdfObjectEditServiceTests() => _sut = new PdfObjectEditService(_renderer);

    public void Dispose() => _renderer.Dispose();

    // ── fixtures ─────────────────────────────────────────────────────────────

    /// <summary>Green 8x8 image XObject.</summary>
    private static byte[] Green8x8()
    {
        var img = new byte[8 * 8 * 3];
        for (var i = 0; i < img.Length; i += 3) img[i + 1] = 200;
        return img;
    }

    private const string ImageDict = "/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8";

    /// <summary>CMYK rect (20,20)-(80,60); Tc/Tw text near y 120; inline image (250,20)-(290,60); shading (250,100)-(350,160).</summary>
    private static string Rich()
    {
        var inline = "q 40 0 0 40 250 20 cm BI /W 2 /H 2 /CS /G /BPC 8 ID " + new string([(char)0, (char)255, (char)255, (char)0]) + " EI Q\n";
        return "q 0.1 0.7 0.2 0 k 20 20 60 40 re f Q\n" +
               "BT /F1 12 Tf 2 Tc 5 Tw 20 120 Td (spaced words here) Tj ET\n" +
               inline +
               "q 250 100 100 60 re W n /Sh0 sh Q\n";
    }

    /// <summary>The image drawn at (50,250)-(150,330).</summary>
    private const string ImageDo = "q 100 0 0 80 50 250 cm /Im1 Do Q\n";

    private static string PageResources(string extraXObjects = "") =>
        "<< /Font << /F1 5 0 R >> /XObject << /Im1 6 0 R " + extraXObjects + " >> /Shading << /Sh0 7 0 R >> >>";

    private static RawPdf Common(RawPdf raw) => raw
        .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
        .Stream(6, ImageDict, Green8x8())
        .Obj(7, "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [250 0 350 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >>");

    /// <summary>One 400x400 page: the rich content and the image.</summary>
    private static byte[] RichPage(int rotate = 0) => Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Rotate {rotate} /Contents 4 0 R /Resources {PageResources()} >>")
            .Stream(4, "", Rich() + ImageDo))
        .BuildClassic(1);

    private static byte[] OnePage(string content, string resources = "", Func<RawPdf, RawPdf>? more = null)
    {
        var raw = Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {(resources.Length > 0 ? resources : PageResources())} >>")
            .Stream(4, "", content));
        return (more is null ? raw : more(raw)).BuildClassic(1);
    }

    private async Task<PdfPageObject> Single(byte[] pdf, PdfPageObjectKind kind, int page = 0)
    {
        var listing = await _sut.ListObjectsAsync(pdf, page);
        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);
        return Assert.Single(listing.Objects, o => o.Kind == kind);
    }

    private static void AssertOk(PdfObjectEditResult result) =>
        Assert.True(result.Status == PdfObjectEditStatus.Ok, $"{result.Status}: {result.Detail}");

    private async Task<RenderedPage> Render(byte[] pdf, int page = 0) => await _renderer.RenderPageAsync(pdf, page, 72);

    /// <summary>The colour at display point (x, y) of a 72 DPI render.</summary>
    private static (int R, int G, int B) At(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }

    /// <summary>Display-space rectangle (72 DPI pixels) identical in both renders.</summary>
    private static void AssertSameRegion(RenderedPage a, RenderedPage b, int left, int top, int right, int bottom)
    {
        for (var y = top; y < bottom; y++)
            Assert.True(a.Bgra.AsSpan(y * a.Stride + left * 4, (right - left) * 4).SequenceEqual(b.Bgra.AsSpan(y * b.Stride + left * 4, (right - left) * 4)),
                $"row {y} differs in ({left},{top})-({right},{bottom})");
    }

    /// <summary>The CMYK rect, the spaced text, the inline image and the shading (display space of an unrotated 400x400 page).</summary>
    private static void AssertRichContentIntact(RenderedPage before, RenderedPage after)
    {
        AssertSameRegion(before, after, 15, 335, 85, 385);   // CMYK rect
        AssertSameRegion(before, after, 15, 260, 260, 290);  // Tc/Tw text
        AssertSameRegion(before, after, 245, 335, 295, 385); // inline image
        AssertSameRegion(before, after, 245, 235, 355, 305); // shading
    }

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    // ── listing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_TellsKindsBoundsAndEdits()
    {
        var listing = await _sut.ListObjectsAsync(RichPage(), 0);

        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);
        Assert.Equal(5, listing.TotalObjectCount);
        Assert.Equal([PdfPageObjectKind.Path, PdfPageObjectKind.Text, PdfPageObjectKind.InlineImage, PdfPageObjectKind.Shading, PdfPageObjectKind.Image],
            listing.Objects.Select(o => o.Kind));

        var image = listing.Objects[4];
        Assert.Equal(new PdfPageBox(50, 250, 150, 330), image.PageBounds);
        Assert.Equal(new PdfRect(50 / 400.0, 70 / 400.0, 150 / 400.0, 150 / 400.0), image.Bounds);
        Assert.Equal(PdfObjectEdits.Transform | PdfObjectEdits.Delete | PdfObjectEdits.ReplaceImage, image.Edits);
        Assert.Equal((8, 8), (image.PixelWidth, image.PixelHeight));

        var text = listing.Objects[1];
        Assert.Equal(PdfObjectEdits.Delete, text.Edits);
        Assert.Equal("spaced words here", text.Text);
        Assert.All(new[] { listing.Objects[0], listing.Objects[2], listing.Objects[3] }, o =>
        {
            Assert.Equal(PdfObjectEdits.None, o.Edits);
            Assert.NotNull(o.NotEditableReason);
        });
    }

    [Fact]
    public async Task List_RotatedPage_BoundsFollowTheRenderedOrientation()
    {
        var image = await Single(RichPage(rotate: 90), PdfPageObjectKind.Image);

        // /Rotate 90: page point (x, y) shows at (y, x) from the top-left of the 400x400 rendered page.
        Assert.Equal(250 / 400.0, image.Bounds.Left, 6);
        Assert.Equal(50 / 400.0, image.Bounds.Top, 6);
        Assert.Equal(330 / 400.0, image.Bounds.Right, 6);
        Assert.Equal(150 / 400.0, image.Bounds.Bottom, 6);
    }

    // ── move / resize ────────────────────────────────────────────────────────

    [Fact]
    public async Task Move_PutsTheImageThere_AndLeavesTheRestPixelIdentical()
    {
        var pdf = RichPage();
        var copy = pdf.ToArray();
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects[4];
        var target = new PdfRect(200 / 400.0, 70 / 400.0, 300 / 400.0, 150 / 400.0); // 150 pt to the right
        var matrix = listing.MatrixForBounds(image, target)!.Value;

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), matrix);

        AssertOk(result);
        Assert.Equal(copy, pdf); // the input is never changed: undo keeps it
        Assert.False(result.InvalidatesSignatures);
        var moved = Assert.Single((await _sut.ListObjectsAsync(result.Pdf!, 0)).Objects, o => o.Kind == PdfPageObjectKind.Image);
        Assert.Equal(new PdfPageBox(200, 250, 300, 330), moved.PageBounds);
        Assert.Equal(moved, result.Object);

        var before = await Render(pdf);
        var after = await Render(result.Pdf!);
        Assert.Equal((0, 200, 0), At(after, 250, 110));       // there now
        Assert.Equal((255, 255, 255), At(after, 100, 110));   // gone from where it was
        AssertRichContentIntact(before, after);
    }

    [Fact]
    public async Task Resize_StretchesTheImageToTheNewBounds()
    {
        var pdf = RichPage();
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects[4];
        var matrix = listing.MatrixForBounds(image, new PdfRect(0.1, 0.05, 0.9, 0.5))!.Value;

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), matrix);

        AssertOk(result);
        var resized = result.Object!;
        Assert.Equal(40, resized.PageBounds.Left, 2);
        Assert.Equal(360, resized.PageBounds.Right, 2);
        Assert.Equal(200, resized.PageBounds.Bottom, 2);
        Assert.Equal(380, resized.PageBounds.Top, 2);
        var after = await Render(result.Pdf!);
        Assert.Equal((0, 200, 0), At(after, 350, 30));
        AssertRichContentIntact(await Render(pdf), after);
    }

    [Fact]
    public async Task Move_OnARotatedPage_LandsAtTheRequestedRenderedBounds()
    {
        var pdf = RichPage(rotate: 90);
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects.Single(o => o.Kind == PdfPageObjectKind.Image);
        var target = new PdfRect(0.6, 0.55, 0.8, 0.8);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), listing.MatrixForBounds(image, target)!.Value);

        AssertOk(result);
        var bounds = result.Object!.Bounds;
        Assert.Equal(target.Left, bounds.Left, 4);
        Assert.Equal(target.Top, bounds.Top, 4);
        Assert.Equal(target.Right, bounds.Right, 4);
        Assert.Equal(target.Bottom, bounds.Bottom, 4);
        var after = await Render(result.Pdf!);
        Assert.Equal((0, 200, 0), At(after, 280, 270));
    }

    [Theory]
    [InlineData(double.NaN, 0, 0, 80, 50, 250)]
    [InlineData(100, 0, 0, double.PositiveInfinity, 50, 250)]
    [InlineData(0, 0, 0, 0, 50, 250)]          // degenerate
    [InlineData(1e-4, 0, 0, 80, 50, 250)]      // collapsed to a sliver
    [InlineData(100, 0, 0, 80, 900, 250)]      // entirely off the page
    [InlineData(100, 0, 0, 80, 50, -500)]      // entirely off the page
    public async Task SetMatrix_RefusesBadMatrices(double a, double b, double c, double d, double e, double f)
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(a, b, c, d, e, f));

        Assert.Equal(PdfObjectEditStatus.InvalidMatrix, result.Status);
        Assert.Null(result.Pdf);
    }

    [Fact]
    public async Task Move_PartlyOffThePage_IsAllowed()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 350, 250));

        AssertOk(result);
    }

    // ── delete ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_RemovesTheImageOnly()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        var listing = await _sut.ListObjectsAsync(result.Pdf!, 0);
        Assert.Equal(4, listing.TotalObjectCount);
        Assert.DoesNotContain(listing.Objects, o => o.Kind == PdfPageObjectKind.Image);
        var after = await Render(result.Pdf!);
        Assert.Equal((255, 255, 255), At(after, 100, 110));
        AssertRichContentIntact(await Render(pdf), after);
    }

    [Fact]
    public async Task Delete_Text_TakesItsGlyphsOutAndKeepsTheRest()
    {
        var pdf = PdfFixtureBuilder.CreateDigitalLetterWithStrips();
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var text = listing.Objects.First(o => o.Kind == PdfPageObjectKind.Text && o.Text!.Contains("office@example.org"));

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        AssertOk(result);
        var words = await new PdfTextExtractor(_renderer).ExtractTextAsync(result.Pdf!, 0);
        Assert.DoesNotContain("office@example.org", words);
        Assert.Contains("Opening line of the letter", words);
        Assert.Equal(listing.TotalObjectCount - 1, (await _sut.ListObjectsAsync(result.Pdf!, 0)).TotalObjectCount);
    }

    [Fact]
    public async Task Delete_TextInAFontWithoutWidths_IsRefused()
    {
        var pdf = RichPage(); // Helvetica without /Widths: the glyph advances are not known
        var text = await Single(pdf, PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, result.Status);
        Assert.Null(result.Pdf);
    }

    [Theory]
    [InlineData(PdfPageObjectKind.InlineImage)]
    [InlineData(PdfPageObjectKind.Shading)]
    [InlineData(PdfPageObjectKind.Path)]
    public async Task OtherObjects_AreNotEditable(PdfPageObjectKind kind)
    {
        var pdf = RichPage();
        var obj = await Single(pdf, kind);

        Assert.Equal(PdfObjectEditStatus.NotEditable, (await _sut.DeleteAsync(pdf, obj.Ref(0))).Status);
        Assert.Equal(PdfObjectEditStatus.NotEditable, (await _sut.SetMatrixAsync(pdf, obj.Ref(0), PdfMatrix.Identity)).Status);
    }

    // ── replace ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Replace_DrawsTheNewPixelsInTheSameBox()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(4, 3, new SKColor(220, 30, 30)));

        AssertOk(result);
        Assert.Equal(image.PageBounds, result.Object!.PageBounds);
        Assert.Equal((4, 3), (result.Object.PixelWidth, result.Object.PixelHeight));
        var after = await Render(result.Pdf!);
        Assert.Equal((220, 30, 30), At(after, 100, 110));
        AssertRichContentIntact(await Render(pdf), after);
    }

    [Fact]
    public async Task Replace_WithTransparency_GetsASoftMask()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(4, 4, new SKColor(0, 0, 255, 0)));

        AssertOk(result);
        Assert.Equal((255, 255, 255), At(await Render(result.Pdf!), 100, 110)); // fully transparent: the paper shows
    }

    [Fact]
    public async Task Replace_ImageSharedByTwoPages_LeavesTheOtherPageAlone()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>")
                .Stream(4, "", ImageDo)
                .Obj(8, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 9 0 R /Resources {PageResources()} >>")
                .Stream(9, "", ImageDo))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(2, 2, SKColors.Red));

        AssertOk(result);
        Assert.Equal((255, 0, 0), At(await Render(result.Pdf!), 100, 110));
        AssertSameRegion(await Render(pdf, 1), await Render(result.Pdf!, 1), 0, 0, 400, 400);
    }

    [Fact]
    public async Task Replace_OnPagesInheritingResources_DoesNotTouchTheSharedDictionary()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, $"<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 /Resources {PageResources()} >>")
                .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R >>")
                .Stream(4, "", ImageDo)
                .Obj(8, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 9 0 R >>")
                .Stream(9, "", Rich() + ImageDo))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(2, 2, SKColors.Red));

        AssertOk(result);
        AssertSameRegion(await Render(pdf, 1), await Render(result.Pdf!, 1), 0, 0, 400, 400);
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf!), PdfDocumentOpenMode.Import);
        var second = doc.Pages[1].Elements.GetDictionary("/Resources")
                     ?? doc.Internals.Catalog.Elements.GetDictionary("/Pages")!.Elements.GetDictionary("/Resources");
        Assert.DoesNotContain(second!.Elements.GetDictionary("/XObject")!.Elements.Keys, k => k.StartsWith("/HisuiIm"));
    }

    [Fact]
    public async Task Replace_RefusesWhatIsNotAPngOrJpeg_AndHugeImages()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEditStatus.ImageUnreadable, (await _sut.ReplaceImageAsync(pdf, image.Ref(0), "not an image"u8.ToArray())).Status);
        Assert.Equal(PdfObjectEditStatus.ImageUnreadable, (await _sut.ReplaceImageAsync(pdf, image.Ref(0), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2])).Status);
        Assert.Equal(PdfObjectEditStatus.ImageTooLarge, (await _sut.ReplaceImageAsync(pdf, image.Ref(0), PngHeaderOnly(10_000, 10_000))).Status);
    }

    /// <summary>A PNG signature and a valid IHDR claiming <paramref name="width"/> × <paramref name="height"/>, and no data.</summary>
    private static byte[] PngHeaderOnly(int width, int height)
    {
        var ihdr = new byte[17];
        "IHDR"u8.CopyTo(ihdr);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(8), height);
        ihdr[12] = 8; ihdr[13] = 2; // 8-bit RGB
        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13]);
        output.Write(ihdr);
        var crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(ihdr));
        output.Write(crc);
        return output.ToArray();
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    // ── identity and ambiguity ───────────────────────────────────────────────

    [Fact]
    public async Task AStaleFingerprint_IsRefused()
    {
        var pdf = RichPage();
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects[4];
        var moved = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));
        AssertOk(moved);

        // The old reference against the new bytes: same index, other bounds.
        var again = await _sut.DeleteAsync(moved.Pdf!, image.Ref(0));
        Assert.Equal(PdfObjectEditStatus.ObjectChanged, again.Status);
        // Another object's fingerprint under the image's index.
        Assert.Equal(PdfObjectEditStatus.ObjectChanged,
            (await _sut.DeleteAsync(pdf, new PdfObjectRef(0, 4, listing.Objects[0].Fingerprint))).Status);
        Assert.Equal(PdfObjectEditStatus.ObjectChanged, (await _sut.DeleteAsync(pdf, new PdfObjectRef(0, 99, image.Fingerprint))).Status);
        Assert.Equal(PdfObjectEditStatus.PageUnavailable, (await _sut.DeleteAsync(pdf, new PdfObjectRef(3, 4, image.Fingerprint))).Status);
    }

    [Fact]
    public async Task TheSameImageDrawnTwiceTheSameWay_IsRefused()
    {
        var pdf = OnePage(ImageDo + ImageDo);
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.Equal(2, listing.Objects.Count);
        Assert.All(listing.Objects, o => Assert.Equal(PdfObjectEdits.None, o.Edits));
        var result = await _sut.DeleteAsync(pdf, listing.Objects[0].Ref(0));
        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, result.Status);
        Assert.Null(result.Pdf);
    }

    [Fact]
    public async Task TheSameImageDrawnTwiceInTwoPlaces_EachIsEditable()
    {
        var pdf = OnePage(ImageDo + "q 100 0 0 80 250 250 cm /Im1 Do Q\n");
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        var result = await _sut.DeleteAsync(pdf, listing.Objects[1].Ref(0));

        AssertOk(result);
        var after = await Render(result.Pdf!);
        Assert.Equal((0, 200, 0), At(after, 100, 110));
        Assert.Equal((255, 255, 255), At(after, 300, 110));
    }

    [Fact]
    public async Task AnImageInsideAForm_IsNotReachable_TheFormIs()
    {
        var pdf = OnePage("q 1 0 0 1 10 20 cm /Fm1 Do Q\n" + Rich(), PageResources("/Fm1 10 0 R"),
            raw => raw.Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 400 400] /Matrix [1 0 0 1 5 5] /Resources << /XObject << /Im1 6 0 R >> >>",
                "q 100 0 0 80 50 250 cm /Im1 Do Q"));
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.DoesNotContain(listing.Objects, o => o.Kind == PdfPageObjectKind.Image);
        var form = Assert.Single(listing.Objects, o => o.Kind == PdfPageObjectKind.Form);
        Assert.Equal(PdfObjectEdits.Transform | PdfObjectEdits.Delete, form.Edits);
        Assert.Equal(PdfObjectEditStatus.NotEditable, (await _sut.ReplaceImageAsync(pdf, form.Ref(0), Png(2, 2, SKColors.Red))).Status);

        // The form as a whole moves (its /Matrix is honoured).
        var moved = await _sut.SetMatrixAsync(pdf, form.Ref(0), form.Matrix * PdfMatrix.Translate(150, 0));
        AssertOk(moved);
        var after = await Render(moved.Pdf!);
        Assert.Equal((0, 200, 0), At(after, 265, 100));
        Assert.Equal((255, 255, 255), At(after, 115, 100));
        AssertRichContentIntact(await Render(pdf), after);
    }

    [Fact]
    public async Task ADoInsideATextObject_IsRefused()
    {
        var pdf = OnePage("BT /F1 12 Tf 20 20 Td (x) Tj ET q 100 0 0 80 50 250 cm BT /Im1 Do ET Q\n");
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects.SingleOrDefault(o => o.Kind == PdfPageObjectKind.Image);
        Assert.NotNull(image); // PDFium draws it; the walk knows it sits inside BT … ET

        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, (await _sut.DeleteAsync(pdf, image.Ref(0))).Status);
    }

    // ── content streams ──────────────────────────────────────────────────────

    [Fact]
    public async Task ContentInTwoStreams_TheOtherStreamStaysByteIdentical()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 8 0 R] /Resources {PageResources()} >>")
                .Stream(4, "", Rich())
                .Stream(8, "", ImageDo))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        AssertOk(result);
        AssertRichContentIntact(await Render(pdf), await Render(result.Pdf!));
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf!), PdfDocumentOpenMode.Import);
        var contents = doc.Pages[0].Elements.GetArray("/Contents")!;
        Assert.Equal(2, contents.Elements.Count);
        var first = ((PdfReference)contents.Elements[0]).Value as PdfDictionary;
        Assert.Equal(Rich(), Encoding.Latin1.GetString(first!.Stream.UnfilteredValue));
    }

    [Fact]
    public async Task AContentStreamSharedWithAnotherPage_IsCopiedNotEdited()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>")
                .Stream(4, "", Rich() + ImageDo)
                .Obj(8, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>"))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.Equal((255, 255, 255), At(await Render(result.Pdf!), 100, 110));
        Assert.Equal((0, 200, 0), At(await Render(result.Pdf!, 1), 100, 110));
    }

    // ── the guard ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Guard_OtherContentOfThePageChanged_IsRefused()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);
        _sut.AfterEditForTesting = (doc, page) =>
        {
            // Recolour the CMYK rect in the edited stream: same objects, same bounds, other pixels.
            var contents = (PdfReference)page.Elements["/Contents"]!;
            var stream = (PdfDictionary)contents.Value;
            var text = Encoding.Latin1.GetString(stream.Stream.UnfilteredValue).Replace("0.1 0.7 0.2 0 k", "0.9 0.1 0.2 0 k");
            stream.Elements.Remove("/Filter");
            stream.Stream.Value = Encoding.Latin1.GetBytes(text);
        };

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        Assert.Equal(PdfObjectEditStatus.WouldAlterOtherContent, result.Status);
        Assert.Null(result.Pdf);
        Assert.Contains("pixels", result.Detail);
    }

    [Fact]
    public async Task Guard_AnObjectOfThePageChanged_IsRefused()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);
        _sut.AfterEditForTesting = (doc, page) =>
        {
            var stream = (PdfDictionary)((PdfReference)page.Elements["/Contents"]!).Value;
            var text = Encoding.Latin1.GetString(stream.Stream.UnfilteredValue).Replace("20 20 60 40 re", "20 20 70 40 re");
            stream.Elements.Remove("/Filter");
            stream.Stream.Value = Encoding.Latin1.GetBytes(text);
        };

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        Assert.Equal(PdfObjectEditStatus.WouldAlterOtherContent, result.Status);
        Assert.Contains("object 0", result.Detail);
    }

    [Fact]
    public async Task Guard_AnotherPageChanged_IsRefused()
    {
        var pdf = DocumentWithEverything();
        var image = await Single(pdf, PdfPageObjectKind.Image);
        _sut.AfterEditForTesting = (doc, _) =>
        {
            var other = doc.Pages[1];
            var stream = new PdfDictionary(doc);
            stream.CreateStream("BT /F1 30 Tf 20 200 Td (tampered) Tj ET"u8.ToArray());
            doc.Internals.AddObject(stream);
            other.Elements["/Contents"] = stream.Reference;
        };

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        Assert.Equal(PdfObjectEditStatus.WouldAlterOtherContent, result.Status);
        Assert.Contains("page 1", result.Detail);
    }

    [Theory]
    [InlineData("annotation")]
    [InlineData("field")]
    [InlineData("bookmark")]
    [InlineData("attachment")]
    [InlineData("metadata")]
    public async Task Guard_DocumentContentLost_IsRefused(string what)
    {
        var pdf = DocumentWithEverything();
        var image = await Single(pdf, PdfPageObjectKind.Image);
        _sut.AfterEditForTesting = (doc, page) =>
        {
            var catalog = doc.Internals.Catalog;
            switch (what)
            {
                case "annotation": page.Elements.GetArray("/Annots")!.Elements.RemoveAt(1); break;
                case "field": ((PdfDictionary)((PdfReference)catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements[0]).Value).Elements.SetString("/T", "renamed"); break;
                case "bookmark": catalog.Elements.Remove("/Outlines"); break;
                case "attachment": catalog.Elements.Remove("/Names"); break;
                case "metadata": doc.Info.Title = "Changed"; break;
            }
        };

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        Assert.Equal(PdfObjectEditStatus.WouldLoseDocumentContent, result.Status);
        Assert.Null(result.Pdf);
    }

    // ── the whole document ───────────────────────────────────────────────────

    /// <summary>Two pages; page 0 has the rich content, the image, a text field widget and a note; a bookmark, an
    /// attachment and /Info.</summary>
    private static byte[] DocumentWithEverything() => Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [20 0 R] >> /Outlines 30 0 R " +
                    "/Names << /EmbeddedFiles << /Names [(notes.txt) 40 0 R] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} /Annots [20 0 R 21 0 R] >>")
            .Stream(4, "", Rich() + ImageDo)
            .Obj(8, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 9 0 R /Resources {PageResources()} >>")
            .Stream(9, "", "BT /F1 20 Tf 20 200 Td (Second page) Tj ET")
            .Obj(20, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (customer) /V (ACME) /Rect [200 360 380 390] /P 3 0 R /F 4 >>")
            .Obj(21, "<< /Type /Annot /Subtype /Text /Rect [360 200 380 220] /Contents (a note) /F 4 >>")
            .Obj(30, "<< /Type /Outlines /First 31 0 R /Last 31 0 R /Count 1 >>")
            .Obj(31, "<< /Title (Chapter one) /Parent 30 0 R /Dest [3 0 R /XYZ 0 400 0] >>")
            .Obj(40, "<< /Type /Filespec /F (notes.txt) /UF (notes.txt) /EF << /F 41 0 R >> >>")
            .Stream(41, "/Type /EmbeddedFile", "hello")
            .Obj(50, "<< /Title (Quarterly report) /Author (Finance) /CreationDate (D:20260101120000Z) >>"))
        .BuildClassic(1, info: 50);

    [Fact]
    public async Task DocumentItems_AreKept()
    {
        var pdf = DocumentWithEverything();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        AssertOk(result);
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf!), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
        Assert.Equal(300, doc.Pages[1].Width.Point);
        Assert.Equal(2, doc.Pages[0].Elements.GetArray("/Annots")!.Elements.Count);
        var field = (PdfDictionary)((PdfReference)doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements[0]).Value;
        Assert.Equal("customer", field.Elements.GetString("/T"));
        Assert.Equal("Chapter one", ((PdfDictionary)((PdfReference)doc.Internals.Catalog.Elements.GetDictionary("/Outlines")!.Elements["/First"]!).Value).Elements.GetString("/Title"));
        Assert.Single(EmbeddedFileTree.Entries(doc));
        Assert.Equal("Quarterly report", doc.Info.Title);
        Assert.Equal("Finance", doc.Info.Author);
        AssertRichContentIntact(await Render(pdf), await Render(result.Pdf!));
    }

    [Fact]
    public async Task ASignedDocument_IsFlagged()
    {
        var pdf = OnePage(Rich() + ImageDo).AsSpan().ToArray();
        var signed = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [20 0 R] /SigFlags 3 >> >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} /Annots [20 0 R] >>")
                .Stream(4, "", ImageDo)
                .Obj(20, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Signature1) /Rect [0 0 0 0] /P 3 0 R /V 21 0 R >>")
                .Obj(21, "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 10 20 10] /Contents <00> >>"))
            .BuildClassic(1);
        Assert.Equal(0, (await _sut.ListObjectsAsync(pdf, 0)).SignatureCount);
        var listing = await _sut.ListObjectsAsync(signed, 0);
        Assert.Equal(1, listing.SignatureCount);

        var result = await _sut.SetMatrixAsync(signed, listing.Objects[0].Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        AssertOk(result);
        Assert.True(result.InvalidatesSignatures);
    }

    [Fact]
    public async Task EncryptedInput_IsRefused()
    {
        foreach (var pdf in new[] { OtherProducerPdfs.Aes128, OtherProducerPdfs.Aes256OwnerOnly })
        {
            var listing = await _sut.ListObjectsAsync(pdf, 0);
            Assert.Equal(PdfObjectEditStatus.Encrypted, listing.Status);
            Assert.Empty(listing.Objects);
            var result = await _sut.DeleteAsync(pdf, new PdfObjectRef(0, 0, default));
            Assert.Equal(PdfObjectEditStatus.Encrypted, result.Status);
        }
    }

    [Fact]
    public async Task UnreadableInput_IsATypedFailure()
    {
        var listing = await _sut.ListObjectsAsync("not a pdf"u8.ToArray(), 0);
        Assert.Equal(PdfObjectEditStatus.DocumentUnreadable, listing.Status);
        Assert.Equal(PdfObjectEditStatus.PageUnavailable, (await _sut.ListObjectsAsync(RichPage(), 5)).Status);
    }

    [Fact]
    public async Task Cancellation_IsHonoured()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.ListObjectsAsync(RichPage(), 0, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.DeleteAsync(RichPage(), default, cts.Token));
    }
}
