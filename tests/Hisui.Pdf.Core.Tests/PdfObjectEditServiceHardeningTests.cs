using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Object editing, second part: clips and soft masks, tokenizer edge cases, page boxes, what a deletion leaves
/// in the file, and hostile input (each test fails without the fix it covers).</summary>
public sealed partial class PdfObjectEditServiceTests
{
    /// <summary>A red 8x8 image XObject, number 8.</summary>
    private static RawPdf Red(RawPdf raw)
    {
        var img = new byte[8 * 8 * 3];
        for (var i = 0; i < img.Length; i += 3) img[i] = 220;
        return raw.Stream(8, ImageDict, img);
    }

    // ── clips and soft masks ─────────────────────────────────────────────────

    [Fact]
    public async Task AClipNarrowerThanThePage_IsReported_AndTheMoveStillHappens()
    {
        var pdf = OnePage("q 60 260 60 60 re W n " + ImageDo + "Q\n");
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.True(image.IsClipped);
        var clip = image.ClipBounds!.Value;
        Assert.Equal(60 / 400.0, clip.Left, 6);
        Assert.Equal(80 / 400.0, clip.Top, 6);
        Assert.Equal(120 / 400.0, clip.Right, 6);
        Assert.Equal(140 / 400.0, clip.Bottom, 6);
        Assert.False(image.HasSoftMask);
        AssertOk(await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250)));
    }

    [Fact]
    public async Task AClipCoveringThePage_IsNotReported()
    {
        var image = await Single(OnePage("q 0 0 400 400 re W n " + ImageDo + "Q\n"), PdfPageObjectKind.Image);

        Assert.False(image.IsClipped);
        Assert.Null(image.ClipBounds);
    }

    [Fact]
    public async Task AClipOfAnotherShape_IsReportedWithoutBounds()
    {
        var image = await Single(OnePage("q 50 250 m 150 250 l 100 330 l h W n " + ImageDo + "Q\n"), PdfPageObjectKind.Image);

        Assert.True(image.IsClipped);
        Assert.Null(image.ClipBounds);
    }

    [Fact]
    public async Task ASoftMask_IsReported_UntilItIsCleared()
    {
        const string resources = "<< /XObject << /Im1 6 0 R /Im2 8 0 R >> /ExtGState << /GS1 << /SMask << /S /Luminosity /G 11 0 R >> >> /GS0 << /SMask /None >> >> >>";
        var pdf = OnePage("q /GS1 gs " + ImageDo + "/GS0 gs q 100 0 0 80 250 250 cm /Im2 Do Q Q\n", resources,
            raw => Red(raw).Stream(11, "/Type /XObject /Subtype /Form /Group << /S /Transparency /CS /DeviceGray >> /BBox [0 0 400 400]",
                "1 g 0 0 400 400 re f"));
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var images = listing.Objects.Where(o => o.Kind == PdfPageObjectKind.Image).ToList();

        Assert.Equal(2, images.Count);
        Assert.True(images[0].HasSoftMask);
        Assert.False(images[1].HasSoftMask);
    }

    // ── tokenizer edge cases ─────────────────────────────────────────────────

    [Fact]
    public async Task DoInStringsCommentsAndInlineData_IsNotTakenForADrawing()
    {
        var content =
            "BT /F1 12 Tf 20 20 Td (q 9 0 0 9 0 0 cm /Im1 Do Q) Tj <2F496D3120446F> Tj ET\n" +
            "% /Im1 Do q 2 0 0 2 0 0 cm\n" +
            "q 40 0 0 40 250 20 cm BI /W 4 /H 1 /CS /G /BPC 8 ID Do D EI Q\n" +
            "q 100 0 0 80 50 250 cm /Im#31 Do Q\n";
        var pdf = OnePage(content);
        var image = await Single(pdf, PdfPageObjectKind.Image);
        Assert.Equal(new PdfPageBox(50, 250, 150, 330), image.PageBounds);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        var before = await Render(pdf);
        var after = await Render(result.Pdf!);
        Assert.Equal((255, 255, 255), At(after, 100, 110));
        AssertSameRegion(before, after, 0, 330, 400, 400); // the text and the inline image
    }

    [Fact]
    public async Task AnOperandAndItsDoInTwoContentStreams_IsRefused()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 9 0 R] /Resources {PageResources()} >>")
                .Stream(4, "", "q 100 0 0 80 50 250 cm /Im1")
                .Stream(9, "", "Do Q"))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEdits.None, image.Edits);
        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, image.NotEditableStatus);
        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, (await _sut.DeleteAsync(pdf, image.Ref(0))).Status);
    }

    [Fact]
    public async Task NotEditableStatus_TellsWhyInAType()
    {
        var listing = await _sut.ListObjectsAsync(OnePage(Rich() + ImageDo + ImageDo), 0);

        Assert.Equal(PdfObjectEditStatus.NotEditable, listing.Objects.Single(o => o.Kind == PdfPageObjectKind.Path).NotEditableStatus);
        Assert.All(listing.Objects.Where(o => o.Kind == PdfPageObjectKind.Image), o => Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, o.NotEditableStatus));
        Assert.Null(listing.Objects.Single(o => o.Kind == PdfPageObjectKind.Text).NotEditableStatus); // delete is offered
    }

    // ── page boxes ───────────────────────────────────────────────────────────

    /// <summary>MediaBox [100 200 500 600], CropBox [150 250 450 550]; Im1 at (200,300)-(300,380), Im2 (red) at
    /// (455,300)-(495,340): inside the media box, right of the crop box.</summary>
    private static byte[] CroppedPage() => Red(Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [100 200 500 600] /CropBox [150 250 450 550] /Contents 4 0 R " +
                    "/Resources << /XObject << /Im1 6 0 R /Im2 8 0 R >> >> >>")
            .Stream(4, "", "q 100 0 0 80 200 300 cm /Im1 Do Q q 40 0 0 40 455 300 cm /Im2 Do Q\n")))
        .BuildClassic(1);

    [Fact]
    public async Task ACropBoxAndAMediaBoxOffTheOrigin_GiveRenderedBounds_AndMovesLandThere()
    {
        var pdf = CroppedPage();
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        var image = listing.Objects[0];

        Assert.Equal(300, listing.Width, 3);
        Assert.Equal(50 / 300.0, image.Bounds.Left, 4);
        Assert.Equal(170 / 300.0, image.Bounds.Top, 4);
        Assert.Equal(150 / 300.0, image.Bounds.Right, 4);
        Assert.Equal(250 / 300.0, image.Bounds.Bottom, 4);
        var same = listing.MatrixForBounds(image, image.Bounds)!.Value;
        Assert.Equal(image.Matrix.A, same.A, 6);
        Assert.Equal(image.Matrix.E, same.E, 6);
        Assert.Equal(image.Matrix.F, same.F, 6);

        var target = new PdfRect(0.5, 0.1, 0.8, 0.3);
        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), listing.MatrixForBounds(image, target)!.Value);

        AssertOk(result);
        Assert.Equal(target.Left, result.Object!.Bounds.Left, 4);
        Assert.Equal(target.Top, result.Object.Bounds.Top, 4);
        Assert.Equal(target.Right, result.Object.Bounds.Right, 4);
        Assert.Equal(target.Bottom, result.Object.Bounds.Bottom, 4);
    }

    [Fact]
    public async Task AMoveOutsideTheCropBox_IsRefused_EvenInsideTheMediaBox()
    {
        var pdf = CroppedPage();
        var image = (await _sut.ListObjectsAsync(pdf, 0)).Objects[0];

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(30, 0, 0, 30, 460, 210));

        Assert.Equal(PdfObjectEditStatus.InvalidMatrix, result.Status);
    }

    [Fact]
    public async Task AnObjectRightOfTheCropBox_MovedIntoView_IsChecked()
    {
        var pdf = CroppedPage();
        var hidden = (await _sut.ListObjectsAsync(pdf, 0)).Objects[1];
        Assert.True(hidden.Bounds.Left > 1);

        var result = await _sut.SetMatrixAsync(pdf, hidden.Ref(0), new PdfMatrix(40, 0, 0, 40, 380, 300));

        AssertOk(result);
        Assert.Equal((220, 0, 0), At(await Render(result.Pdf!), 250, 230));
    }

    // ── what a deletion or a replacement leaves in the file ──────────────────

    private static int ImagesIn(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return doc.Internals.GetAllObjects().OfType<PdfDictionary>().Count(d => d.Elements.GetName("/Subtype") == "/Image");
    }

    private static PdfDictionary? PageXObjects(byte[] pdf, int page)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var resources = doc.Pages[page].Elements.GetDictionary("/Resources") ?? doc.Internals.Catalog.Elements.GetDictionary("/Pages")!.Elements.GetDictionary("/Resources");
        return resources!.Elements.GetDictionary("/XObject");
    }

    [Fact]
    public async Task Delete_TakesTheImageOutOfTheFile()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal(0, ImagesIn(result.Pdf!));
    }

    [Fact]
    public async Task Delete_OfAnImageAnotherPageUses_SaysItStays()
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

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.True(PageXObjects(result.Pdf!, 1)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((0, 200, 0), At(await Render(result.Pdf!, 1), 100, 110));
    }

    [Fact]
    public async Task Delete_OfOneOfTwoDrawingsOfAnImage_KeepsTheName()
    {
        var pdf = OnePage(ImageDo + "q 100 0 0 80 250 250 cm /Im1 Do Q\n");
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        var result = await _sut.DeleteAsync(pdf, listing.Objects[0].Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    [Fact]
    public async Task Delete_OfAnImageAnAppearanceWithoutResourcesDraws_KeepsTheName()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} /Annots [20 0 R] >>")
                .Stream(4, "", ImageDo)
                .Obj(20, "<< /Type /Annot /Subtype /Stamp /Rect [300 20 350 70] /F 4 /AP << /N 21 0 R >> >>")
                .Stream(21, "/Type /XObject /Subtype /Form /BBox [0 0 50 50]", "q 50 0 0 50 0 0 cm /Im1 Do Q"))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    [Fact]
    public async Task Replace_TakesTheOldImageOutOfTheFile()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(2, 2, SKColors.Red));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal(1, ImagesIn(result.Pdf!));
    }

    [Fact]
    public async Task Delete_Text_LeavesNoOldContentStream()
    {
        var pdf = PdfFixtureBuilder.CreateDigitalLetterWithStrips();
        var text = (await _sut.ListObjectsAsync(pdf, 0)).Objects.First(o => o.Kind == PdfPageObjectKind.Text && o.Text!.Contains("office@example.org"));

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.DoesNotContain("office@example.org", Encoding.Latin1.GetString(result.Pdf!));
    }

    [Fact]
    public async Task Move_SaysNothingIsRetained()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.False((await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250))).MayRetainRemovedData);
    }

    // ── JPEG metadata ────────────────────────────────────────────────────────

    /// <summary>A JPEG with EXIF (orientation 6) and a comment segment.</summary>
    private static byte[] JpegWithMetadata()
    {
        var jpeg = ImageFixtures.WithExifOrientation(ImageFixtures.Jpeg(16, 8, c => c.Clear(new SKColor(30, 30, 220))), 6);
        var comment = "secret comment"u8.ToArray();
        var segment = new byte[4 + comment.Length];
        (segment[0], segment[1], segment[2], segment[3]) = (0xFF, 0xFE, 0, (byte)(comment.Length + 2));
        comment.CopyTo(segment, 4);
        return [.. jpeg[..2], .. segment, .. jpeg[2..]];
    }

    [Fact]
    public async Task Replace_WithAJpeg_LeavesItsMetadataOut_AndKeepsItsOrientation()
    {
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);
        var jpeg = JpegWithMetadata();
        Assert.Contains("Exif", Encoding.Latin1.GetString(jpeg));

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), jpeg);

        AssertOk(result);
        var stored = ((PdfDictionary)((PdfReference)PageXObjects(result.Pdf!, 0)!.Elements["/HisuiIm1"]!).Value).Stream.UnfilteredValue;
        var text = Encoding.Latin1.GetString(stored) + Encoding.Latin1.GetString(result.Pdf!);
        Assert.DoesNotContain("Exif", text);
        Assert.DoesNotContain("secret comment", text);
        Assert.Equal((16, 8), (result.Object!.PixelWidth, result.Object.PixelHeight));
        Assert.Equal(image.PageBounds, result.Object.PageBounds); // turned inside the same box
        var (r, g, b) = At(await Render(result.Pdf!), 100, 110);
        Assert.True(b > 180 && r < 80, $"{r},{g},{b}");
    }

    [Fact]
    public async Task Replace_WithAJpegCarryingATrailerOrDamagedSegments_StoresOnlyItsPixels()
    {
        // A motion photo's video after the image's end; a stray byte between segments (a marker walk gives up there).
        var jpeg = JpegWithMetadata();
        byte[] trailer = [.. jpeg, .. "ftypmp42 GPS 45.4642N 9.1900E trailer secret"u8.ToArray()];
        var afterComment = 4 + "secret comment".Length + 2;
        byte[] stray = [.. jpeg[..afterComment], 0x00, .. jpeg[afterComment..]];
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        foreach (var replacement in new[] { trailer, stray })
        {
            var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), replacement);

            AssertOk(result);
            var stored = (PdfDictionary)((PdfReference)PageXObjects(result.Pdf!, 0)!.Elements["/HisuiIm1"]!).Value;
            Assert.Equal("/FlateDecode", stored.Elements.GetName("/Filter"));
            var text = Encoding.Latin1.GetString(stored.Stream.UnfilteredValue) + Encoding.Latin1.GetString(result.Pdf!);
            Assert.DoesNotContain("trailer secret", text);
            Assert.DoesNotContain("Exif", text);
            Assert.DoesNotContain("secret comment", text);
        }
    }

    // ── hostile input ────────────────────────────────────────────────────────

    [Fact]
    public async Task TwoImagesWithTheSameBounds_OneSwappedBehindTheGuard_IsCaught()
    {
        // Im2 is drawn mirrored over Im1's box: same bounds, another matrix. The edit moves Im1; the damage un-mirrors
        // Im2, inside the box the pixel check allows. Only the objects' matrices tell.
        var pdf = OnePage(ImageDo + "q -100 0 0 80 150 250 cm /Im2 Do Q\n", PageResources("/Im2 8 0 R"), Red);
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        Assert.Equal(2, listing.Objects.Count(o => o.Edits != PdfObjectEdits.None));
        _sut.AfterEditForTesting = (_, page) =>
        {
            var stream = (PdfDictionary)((PdfReference)page.Elements["/Contents"]!).Value;
            var text = Encoding.Latin1.GetString(stream.Stream.UnfilteredValue).Replace("-100 0 0 80 150 250 cm", "100 0 0 80 50 250 cm");
            stream.Elements.Remove("/Filter");
            stream.Stream.Value = Encoding.Latin1.GetBytes(text);
        };

        var result = await _sut.SetMatrixAsync(pdf, listing.Objects[0].Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 50));

        Assert.Equal(PdfObjectEditStatus.WouldAlterOtherContent, result.Status);
        Assert.Contains("object", result.Detail);
    }

    [Fact]
    public async Task ANumberPdfiumReadsOtherwise_MakesThePageNotEditable()
    {
        var pdf = OnePage("1.2.3 w " + ImageDo);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, image.NotEditableStatus);
        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, (await _sut.DeleteAsync(pdf, image.Ref(0))).Status);
    }

    [Fact]
    public void Walker_ReadsNumbersAsPdfiumDoes()
    {
        // "1e2" is an operator to PDFium: the cm that follows has five operands.
        var walk = PageContentWalker.Walk([Encoding.ASCII.GetBytes("q 1e2 0 0 1 5 5 cm /X Do Q")])!;
        Assert.NotNull(walk.PageProblem);
        // Extra operands: PDFium uses the last six.
        walk = PageContentWalker.Walk([Encoding.ASCII.GetBytes("q 9 9 2 0 0 2 10 20 cm /X Do Q")])!;
        Assert.Null(walk.PageProblem);
        Assert.Equal(new PdfMatrix(2, 0, 0, 2, 10, 20), walk.Draws.Single().Ctm);
    }

    [Fact]
    public async Task InlineImageDataHoldingEI_MakesThePageNotEditable()
    {
        var pdf = OnePage("q 40 0 0 40 250 20 cm BI /W 4 /H 1 /CS /G /BPC 8 ID  EI EI Q\n" + ImageDo);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, (await _sut.DeleteAsync(pdf, image.Ref(0))).Status);
    }

    [Fact]
    public async Task ManyTextObjects_AreListedInLinearTime()
    {
        var text = new StringBuilder();
        for (var i = 0; i < 8000; i++) text.Append($"BT /F1 4 Tf {10 + i % 50 * 7} {10 + i / 50 * 2} Td (abcdefghijklmnopqrstuvwxyz0123) Tj ET\n");
        var pdf = OnePage(text + ImageDo);

        var watch = Stopwatch.StartNew();
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);
        Assert.Equal(8001, listing.TotalObjectCount);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz0123", listing.Objects[7999].Text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"{watch.Elapsed}"); // object by object: ~13 s
    }

    [Fact]
    public async Task QNestingPastTheLimit_IsTooComplex()
    {
        var pdf = OnePage(string.Concat(Enumerable.Repeat("q ", PageContentWalker.MaxDepth + 1)) + ImageDo);

        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.ListObjectsAsync(pdf, 0)).Status);
    }

    [Fact]
    public async Task WrongTypedEntries_GiveATypedResult()
    {
        var pdf = OnePage(ImageDo + "q 100 0 0 80 250 250 cm /Im2 Do Q q 100 0 0 80 250 50 cm /Im3 Do Q\n", PageResources("/Im2 8 0 R /Im3 9 0 R"),
            raw => raw
                .Stream(8, "/Type /XObject /Subtype /Image /Width /Eight /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8", new byte[192])
                .Stream(9, "/Type /XObject /Subtype 5 /Width 8 /Height 8", new byte[192]));
        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);
        AssertOk(await _sut.DeleteAsync(pdf, listing.Objects.First(o => o.Kind == PdfPageObjectKind.Image && o.Edits != PdfObjectEdits.None).Ref(0)));
    }

    [Fact]
    public async Task InfoThatIsNotADictionary_GivesATypedResult()
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>")
                .Stream(4, "", ImageDo)
                .Obj(50, "[1 2 3]"))
            .BuildClassic(1, info: 50);
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);

        // PDFsharp does not open it for editing: a typed refusal, nothing thrown.
        Assert.Equal(PdfObjectEditStatus.DocumentUnreadable, (await _sut.DeleteAsync(pdf, listing.Objects[0].Ref(0))).Status);
    }

    [Theory]
    [InlineData("/Filter /DCTDecode")]
    [InlineData("/Filter /LZWDecode")]
    [InlineData("/Filter /Foo")]
    [InlineData("/Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 1 >>")]
    public async Task ContentInFiltersThatCannotBeRead_GivesATypedResult(string filter)
    {
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 9 0 R] /Resources {PageResources()} >>")
                .Stream(4, "", ImageDo)
                .Stream(9, filter, "garbage that is not encoded", flate: false))
            .BuildClassic(1);

        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.Equal(PdfObjectEditStatus.DocumentUnreadable, listing.Status);
        Assert.Equal(PdfObjectEditStatus.DocumentUnreadable, (await _sut.DeleteAsync(pdf, new PdfObjectRef(0, 0, default))).Status);
    }

    // ── hostile input: nesting, inline images, form fan-out ──────────────────

    private static string Repeat(string s, int times) => string.Concat(Enumerable.Repeat(s, times));

    [Theory(Timeout = 30_000)]
    [InlineData("[")]
    [InlineData("<<")]
    [InlineData("[<<")]
    public async Task Walker_NestingPastPdfiumsLimit_IsAPageProblem_WithoutRecursion(string open)
    {
        await Task.Yield();
        // 100k levels: the recursive skipper overflowed the stack (a crash no handler catches) on "[<<".
        var walk = PageContentWalker.Walk([Encoding.ASCII.GetBytes(Repeat(open + " ", 100_000) + "/Im1 Do")], null, TestContext.Current.CancellationToken)!;
        Assert.Contains("nested deeper", walk.PageProblem);
        Assert.Empty(walk.Draws); // the rest of the stream is not walked

        // In an inline image's dictionary too.
        walk = PageContentWalker.Walk([Encoding.ASCII.GetBytes("BI /W 1 /H 1 /CS /G /BPC 8 /D " + Repeat(open, 100_000) + " ID a EI")], null, TestContext.Current.CancellationToken)!;
        Assert.Contains("nested deeper", walk.PageProblem);

        // At PDFium's limit nothing is wrong, and what follows is walked.
        var units = PageContentWalker.MaxNesting / (open == "[<<" ? 2 : 1);
        var atLimit = Repeat(open, units) + Repeat(open switch { "[" => "]", "<<" => ">>", _ => ">>]" }, units);
        walk = PageContentWalker.Walk([Encoding.ASCII.GetBytes(atLimit + " q 2 0 0 2 0 0 cm /Im1 Do Q")], null, TestContext.Current.CancellationToken)!;
        Assert.Null(walk.PageProblem);
        Assert.Equal(new PdfMatrix(2, 0, 0, 2, 0, 0), Assert.Single(walk.Draws).Ctm);
    }

    [Fact(Timeout = 60_000)]
    public async Task DeeplyNestedArrays_MakeTheImageNotEditable_AndTheTextNotRemovable_WithoutOverflowingTheStack()
    {
        // The text remover reads arrays recursively: 100k levels overflowed its stack.
        var pdf = PageWith("BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n" + Repeat("[", 100_000) + "\n");
        var listing = await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken);
        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);
        var image = Assert.Single(listing.Objects, o => o.Kind == PdfPageObjectKind.Image);
        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, image.NotEditableStatus);
        var text = Assert.Single(listing.Objects, o => o.Kind == PdfPageObjectKind.Text);

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, (await _sut.DeleteAsync(pdf, text.Ref(0), TestContext.Current.CancellationToken)).Status);
    }

    private const string PlainText = "BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n";

    /// <summary>The glyphs <see cref="ContentTextRemover"/> takes out of <see cref="PlainText"/> on a page holding it and
    /// then <paramref name="after"/>.</summary>
    private static int RemovedFromPlainText(string after)
    {
        using var doc = PdfReader.Open(new MemoryStream(PageWith(PlainText + after)), PdfDocumentOpenMode.Modify);
        return ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1)[0];
    }

    [Theory]
    [InlineData("BI ", true)]
    [InlineData("BI /W 1 ", true)]
    [InlineData("[ BI ", false)]
    [InlineData("BI [ ", false)]
    [InlineData("BI << ", true)]
    public void TextRemover_ManyInlineImagesWithoutData_DoNotOverflowTheStack(string unit, bool removable)
    {
        // Each "BI" read its dictionary through the tokenizer, which read the next "BI" the same way: 100k of them
        // overflowed the stack (a crash no handler catches). Arrays among them stop at the nesting limit: nothing removed.
        var removed = RemovedFromPlainText(Repeat(unit, 100_000));

        if (removable) Assert.Equal("plain words".Length, removed);
        else Assert.Equal(0, removed);
    }

    [Fact]
    public void TextRemover_InlineImagesAndArrays_ReadAsBefore()
    {
        // A "BI" inside an array is skipped with its data; an inline image's dictionary may hold arrays and dictionaries.
        Assert.Equal(11, RemovedFromPlainText("[ (x) BI /W 1 /H 1 /CS /G /BPC 8 ID a EI ] pop\n"));
        Assert.Equal(11, RemovedFromPlainText("BI /W 1 /H 1 /D [1 0] /DP << /K -1 >> /CS /G /BPC 8 ID a EI\n"));
        Assert.Equal(11, RemovedFromPlainText(""));
        // Text after an inline image whose data looks like a string is still read.
        using var doc = PdfReader.Open(new MemoryStream(PageWith("BI /W 3 /H 1 /CS /G /BPC 8 ID (a) EI\n" + PlainText)), PdfDocumentOpenMode.Modify);
        Assert.Equal(11, ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1)[0]);
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfTextBeforeManyInlineImagesWithoutData_IsRefused_WithoutOverflowingTheStack()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = PageWith(PlainText + Repeat("BI ", 100_000));
        var text = Assert.Single((await _sut.ListObjectsAsync(pdf, 0, ct)).Objects, o => o.Kind == PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0), ct);

        // The walk can't tell where the inline image ends: the text remover is not trusted with the page either.
        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, result.Status);
        Assert.Equal(PdfObjectEdits.None, text.Edits);
        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, text.NotEditableStatus);
    }

    [Fact(Timeout = 60_000)]
    public async Task FindAndReplace_OnAPageWithManyInlineImagesWithoutData_DoesNotOverflowTheStack()
    {
        // The same crash through find and replace (PdfTextEditService), which shipped before object editing.
        PdfSharp.Fonts.GlobalFontSettings.FontResolver ??= new BundledFontResolver(); // the new text is typed in Arial
        var pdf = PageWith(PlainText + Repeat("BI ", 100_000));
        var replacement = new TextReplacement
        {
            PageIndex = 0,
            Covers = [new PdfRect(18 / 400.0, 266 / 400.0, 88 / 400.0, 282 / 400.0)],
            NewText = "other",
            OriginalText = "plain words",
        };

        var result = await new PdfTextEditService().ApplyReplacementsAsync(pdf, [replacement], TestContext.Current.CancellationToken);

        using var doc = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        var content = Encoding.Latin1.GetString(doc.Pages[0].Contents.CreateSingleContent().Stream.UnfilteredValue);
        Assert.DoesNotContain("plain words", content);
        Assert.Contains("BI BI BI", content);
    }

    [Fact]
    public async Task ANumberPdfiumReadsOtherwise_MakesTheTextNotRemovableToo()
    {
        var pdf = PageWith("1.2.3 w " + PlainText);
        var text = await Single(pdf, PdfPageObjectKind.Text);

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, text.NotEditableStatus);
        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, (await _sut.DeleteAsync(pdf, text.Ref(0))).Status);
    }

    [Fact(Timeout = 120_000)]
    public async Task APagePastTheListedObjects_TakesNoEdit()
    {
        // 20,001 objects: the check after an edit can't compare the one not listed.
        var ct = TestContext.Current.CancellationToken;
        var pdf = OnePage(ImageDo + Repeat("0 0 1 1 re f\n", PdfPageObjects.MaxListedObjects));
        var listing = await _sut.ListObjectsAsync(pdf, 0, ct);
        Assert.True(listing.Truncated);
        var image = listing.Objects[0];
        Assert.Equal(PdfPageObjectKind.Image, image.Kind);

        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.DeleteAsync(pdf, image.Ref(0), ct)).Status);
        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 50), ct)).Status);
        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.ReplaceImageAsync(pdf, image.Ref(0), Png(2, 2, SKColors.Red), ct)).Status);
        Assert.Equal(PdfObjectEdits.None, image.Edits);
        Assert.Equal(PdfObjectEditStatus.TooComplex, image.NotEditableStatus);
    }

    [Fact(Timeout = 30_000)]
    public async Task Walker_ManyInlineImagesEndingWithoutWhiteSpaceBeforeEI_AreSkippedInLinearTime()
    {
        await Task.Yield();
        // Each image is exact (1 byte, then EI) but no "EI" in the stream follows white space: the search for one ran
        // to the end of the stream for every image (quadratic: hours for these 5 MB).
        var content = Encoding.ASCII.GetBytes(Repeat("BI /W 1 /H 1 /CS /G /BPC 8 ID aEI ", 150_000));
        var watch = Stopwatch.StartNew();

        var walk = PageContentWalker.Walk([content], null, TestContext.Current.CancellationToken)!;

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
        Assert.Null(walk.PageProblem);
        Assert.Equal(150_000, walk.Draws.Count);
        // Data holding EI is still told apart (the search covers the image's own data).
        Assert.NotNull(PageContentWalker.Walk([Encoding.ASCII.GetBytes("BI /W 4 /H 1 /CS /G /BPC 8 ID  EI EI")], null, TestContext.Current.CancellationToken)!.PageProblem);
    }

    [Fact(Timeout = 60_000)]
    public async Task FormsDrawingEachOtherOrThemselves_EndTheNameUseWalk()
    {
        // Fm1 draws Fm2 (its own /XObject), Fm2 draws Fm1, Fm3 (no /XObject of its own) draws itself through the page's.
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm1 Do Q q 1 0 0 1 200 0 cm /Fm3 Do Q\n", "/Fm1 20 0 R /Fm3 22 0 R",
            more: raw => raw
                .Stream(20, FormDict + " /Resources << /XObject << /Fm2 21 0 R >> >>", "/Fm2 Do")
                .Stream(21, FormDict + " /Resources << /XObject << /Fm1 20 0 R >> >>", "/Fm1 Do")
                .Stream(22, FormDict + " /Resources << /ProcSet [/PDF] >>", "/Fm3 Do"));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    [Fact(Timeout = 60_000)]
    public async Task FormsNestedPastTheDepthLimit_AreTooComplex()
    {
        // F0 → F1 → … → F69, each through its own /XObject: past MaxNameUseDepth (64) the walk stops.
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /F0 Do Q\n", "/F0 100 0 R", more: raw =>
        {
            for (var i = 0; i < 70; i++)
                raw.Stream(100 + i, FormDict + (i < 69 ? $" /Resources << /XObject << /N {101 + i} 0 R >> >>" : ""), i < 69 ? "/N Do" : "");
            return raw;
        });
        var image = await Single(pdf, PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken)).Status);
    }

    /// <summary>A page drawing Im1 and form F0, which draws <paramref name="children"/> forms, each with resources of its
    /// own (<paramref name="childResources"/>); the page's /Font is <paramref name="pageFonts"/>. Font 40 is a Type3 font
    /// whose /CharProcs list <paramref name="glyphs"/> entries (all the same glyph).</summary>
    private static byte[] FanOut(int children, int glyphs, string childResources, string pageFonts)
    {
        var drawsChildren = new StringBuilder();
        var childNames = new StringBuilder();
        for (var i = 0; i < children; i++)
        {
            drawsChildren.Append($"/C{i} Do ");
            childNames.Append($"/C{i} {1000 + i} 0 R ");
        }
        var procs = new StringBuilder("<< ");
        for (var g = 0; g < glyphs; g++) procs.Append($"/g{g} 42 0 R ");
        procs.Append(">>");
        var raw = Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R " +
                    $"/Resources << /Font << {pageFonts} >> /XObject << /Im1 6 0 R /F0 20 0 R >> >> >>")
            .Stream(4, "", ImageDo + "q 1 0 0 1 200 -200 cm /F0 Do Q\n")
            .Stream(20, FormDict + $" /Resources << /XObject << {childNames}>> >>", drawsChildren.ToString())
            .Obj(40, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs 41 0 R " +
                     "/Encoding << /Type /Encoding /Differences [97 /g0] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
            .Obj(41, procs.ToString())
            .Stream(42, "", "1000 0 d0"));
        for (var i = 0; i < children; i++)
            raw.Stream(1000 + i, "/Type /XObject /Subtype /Form /BBox [0 0 1 1] /Resources " + childResources, "");
        return raw.BuildClassic(1);
    }

    [Fact(Timeout = 120_000)]
    public async Task ManyFormsFallingBackToThePagesType3Font_EnumerateItsGlyphsOnce()
    {
        // 3000 forms without a /Font of their own × 100k glyphs of the page's: enumerated per form, 300 million steps.
        var pdf = FanOut(3000, 100_000, "<< /ProcSet [/PDF] >>", "/F1 5 0 R /T3 40 0 R");
        var image = await Single(pdf, PdfPageObjectKind.Image);
        var watch = Stopwatch.StartNew();

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact(Timeout = 120_000)]
    public async Task ManyFormsEachNamingAType3FontWithManyGlyphs_AreTooComplex()
    {
        // Each form's own /Font names the same font: its 100k glyphs would be looked at once per form.
        var pdf = FanOut(3000, 100_000, "<< /Font << /T3 40 0 R >> >>", "/F1 5 0 R");
        var image = await Single(pdf, PdfPageObjectKind.Image);
        var watch = Stopwatch.StartNew();

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        Assert.Equal(PdfObjectEditStatus.TooComplex, result.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    // ── content in filters decoded here ──────────────────────────────────────

    private static byte[] Ascii85(byte[] data)
    {
        var text = new StringBuilder();
        for (var i = 0; i < data.Length; i += 4)
        {
            var n = Math.Min(4, data.Length - i);
            uint value = 0;
            for (var k = 0; k < 4; k++) value = value << 8 | (k < n ? data[i + k] : 0u);
            if (n == 4 && value == 0)
            {
                text.Append('z');
                continue;
            }
            var group = new char[5];
            for (var k = 4; k >= 0; k--, value /= 85) group[k] = (char)('!' + value % 85);
            text.Append(group, 0, n + 1).Append(i % 60 == 56 ? "\n" : "");
        }
        return Encoding.ASCII.GetBytes(text.Append("~>").ToString());
    }

    private static byte[] RunLength(byte[] data)
    {
        using var output = new MemoryStream();
        var i = 0;
        while (i < data.Length)
        {
            var run = 1;
            while (i + run < data.Length && run < 128 && data[i + run] == data[i]) run++;
            if (run >= 3)
            {
                output.WriteByte((byte)(257 - run));
                output.WriteByte(data[i]);
                i += run;
                continue;
            }
            var n = Math.Min(128, data.Length - i);
            output.WriteByte((byte)(n - 1));
            output.Write(data, i, n);
            i += n;
        }
        output.WriteByte(128);
        return output.ToArray();
    }

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return output.ToArray();
    }

    public static TheoryData<string> ChainedFilters => ["/ASCII85Decode /FlateDecode", "/ASCIIHexDecode", "/RunLengthDecode",
        "/ASCIIHexDecode /RunLengthDecode", "/FlateDecode /FlateDecode", "/ASCII85Decode"];

    [Theory(Timeout = 60_000)]
    [MemberData(nameof(ChainedFilters))]
    public async Task ContentInFiltersDecodedHere_IsEditable(string filters)
    {
        // Encoded in the reverse order of decoding; the stream holds the rich content (text, inline image, shading).
        var data = Encoding.Latin1.GetBytes(Rich() + ImageDo + "    " + Repeat("0 0 m ", 40) + "n\n");
        foreach (var filter in filters.Split(' ').Reverse())
            data = filter switch
            {
                "/ASCII85Decode" => Ascii85(data),
                "/ASCIIHexDecode" => Encoding.ASCII.GetBytes(Convert.ToHexString(data) + ">"),
                "/RunLengthDecode" => RunLength(data),
                _ => Zlib(data),
            };
        var pdf = Common(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>")
                .Stream(4, $"/Filter [{filters}]", data, flate: false))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);
        Assert.Equal(PdfObjectEdits.Transform | PdfObjectEdits.Delete | PdfObjectEdits.ReplaceImage, image.Edits);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250), TestContext.Current.CancellationToken);

        AssertOk(result);
        AssertRichContentIntact(await Render(pdf), await Render(result.Pdf!));
    }

    /// <summary>A page whose content is ASCII85 <paramref name="encoded"/>; Im2 (red) is drawn at (250,50)-(350,130).</summary>
    private static byte[] Ascii85Page(byte[] encoded) => Red(Common(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources("/Im2 8 0 R")} >>")
            .Stream(4, "/Filter /ASCII85Decode", encoded, flate: false)))
        .BuildClassic(1);

    /// <summary><paramref name="text"/> padded with spaces to whole ASCII85 groups, encoded without its end marker.</summary>
    private static byte[] Ascii85Groups(string text) => Ascii85(Encoding.Latin1.GetBytes(text.PadRight((text.Length + 3) / 4 * 4)))[..^2];

    private const string Im2Do = "q 100 0 0 80 250 50 cm /Im2 Do Q\n";

    [Fact]
    public async Task Ascii85_AZInsideAGroup_IsReadAsPdfiumReadsIt()
    {
        // PDFium (A85Decode): 'z' gives four zeros and drops the two characters of the group begun; the data goes on.
        var pdf = Ascii85Page([.. Ascii85Groups(ImageDo), .. "!!z"u8.ToArray(), .. Ascii85Groups(Im2Do), .. "~>"u8.ToArray()]);
        Assert.Equal((220, 0, 0), At(await Render(pdf), 300, 310)); // PDFium draws Im2
        var listing = await _sut.ListObjectsAsync(pdf, 0);
        Assert.All(listing.Objects, o => Assert.NotEqual(PdfObjectEdits.None, o.Edits));

        var result = await _sut.SetMatrixAsync(pdf, listing.Objects[0].Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        AssertOk(result);
        Assert.Equal((220, 0, 0), At(await Render(result.Pdf!), 300, 310));
    }

    [Theory]
    [InlineData('\f')]
    [InlineData('\0')]
    public async Task Ascii85_AFormFeedOrANul_EndsTheDataAsInPdfium(char stop)
    {
        // White space to PDF, but not to PDFium's A85Decode (space, tab, CR and LF only): the data ends there.
        var pdf = Ascii85Page([.. Ascii85Groups(ImageDo), (byte)stop, .. Ascii85Groups(Im2Do), .. "~>"u8.ToArray()]);
        Assert.Equal((255, 255, 255), At(await Render(pdf), 300, 310)); // PDFium does not draw Im2
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        AssertOk(result); // read past the stop, the edited stream would draw Im2 too
        Assert.Equal((255, 255, 255), At(await Render(result.Pdf!), 300, 310));
    }

    public static TheoryData<int, int> RandomData => new() { { 1, 0 }, { 2, 1 }, { 3, 2 }, { 4, 3 }, { 5, 5 }, { 6, 7 }, { 7, 1001 }, { 8, 40_003 } };

    [Theory]
    [MemberData(nameof(RandomData))]
    public void Decoders_RoundTripRandomBytes_AsPdfSharpDoes(int seed, int length)
    {
        // Random bytes with runs of zeros (ASCII85 'z', RunLength repeats) here and there.
        var random = new Random(seed);
        var data = new byte[length];
        random.NextBytes(data);
        for (var i = 0; i < length; i += random.Next(1, 64))
            data.AsSpan(i, Math.Min(random.Next(0, 24), length - i)).Clear();

        foreach (var (name, filter) in new (string, PdfSharp.Pdf.Filters.Filter)[]
                 { ("/ASCII85Decode", PdfSharp.Pdf.Filters.Filtering.Ascii85Decode), ("/ASCIIHexDecode", PdfSharp.Pdf.Filters.Filtering.AsciiHexDecode),
                   ("/FlateDecode", PdfSharp.Pdf.Filters.Filtering.FlateDecode) })
        {
            var encoded = filter.Encode(data);
            Assert.Equal(data, PdfObjectEditService.DecodeForTesting(encoded, [name]));
            Assert.Equal(filter.Decode(encoded, (PdfSharp.Pdf.Filters.FilterParms?)null), PdfObjectEditService.DecodeForTesting(encoded, [name]));
        }
        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(RunLength(data), ["/RunLengthDecode"]));
        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(Ascii85(data), ["/ASCII85Decode"]));
        // A chain, decoded stage by stage.
        var chained = Encoding.ASCII.GetBytes(Convert.ToHexString(Ascii85(Zlib(data))) + ">");
        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(chained, ["/ASCIIHexDecode", "/ASCII85Decode", "/FlateDecode"]));
    }

    // ── JPEG colour spaces ───────────────────────────────────────────────────

    [Fact]
    public async Task Replace_WithAnAdobeCmykJpeg_StoresItsPixels_InTheirColours()
    {
        var jpeg = ImageFixtures.Bytes(ImageFixtures.AdobeCmyk16x8);
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), jpeg);

        AssertOk(result);
        var stored = (PdfDictionary)((PdfReference)PageXObjects(result.Pdf!, 0)!.Elements["/HisuiIm1"]!).Value;
        Assert.Equal("/FlateDecode", stored.Elements.GetName("/Filter"));
        Assert.Equal("/DeviceRGB", stored.Elements.GetName("/ColorSpace"));
        Assert.Equal((16, 8), (result.Object!.PixelWidth, result.Object.PixelHeight));
        // The image box is (50,250)-(150,330): display x 50..150, y 70..150. Left half cyan, right half yellow.
        var page = await Render(result.Pdf!);
        var (r, g, b) = At(page, 75, 110);
        Assert.True(r < 100 && g > 150 && b > 150, $"cyan half is {r},{g},{b}");
        (r, g, b) = At(page, 125, 110);
        Assert.True(r > 150 && g > 150 && b < 100, $"yellow half is {r},{g},{b}");
    }

    [Fact]
    public async Task Replace_WithAGreyscaleJpeg_StoresItsPixelsAsGrey()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(16, 8, SKColorType.Gray8, SKAlphaType.Opaque));
        bitmap.Erase(new SKColor(90, 90, 90));
        var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
        Assert.Equal(1, JpegHeader.Read(jpeg)!.Components);
        var pdf = RichPage();
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.ReplaceImageAsync(pdf, image.Ref(0), jpeg);

        AssertOk(result);
        var stored = (PdfDictionary)((PdfReference)PageXObjects(result.Pdf!, 0)!.Elements["/HisuiIm1"]!).Value;
        Assert.Equal("/FlateDecode", stored.Elements.GetName("/Filter"));
        Assert.Equal("/DeviceGray", stored.Elements.GetName("/ColorSpace"));
        Assert.Equal((16, 8), (result.Object!.PixelWidth, result.Object.PixelHeight));
        var (r, g, b) = At(await Render(result.Pdf!), 100, 110);
        Assert.True(Math.Abs(r - 90) < 12 && r == g && g == b, $"{r},{g},{b}");
    }
}

/// <summary>Memory bounds, measured alone (no other test allocating meanwhile).</summary>
[Collection(nameof(PdfObjectEditBudgetTests))]
[CollectionDefinition(nameof(PdfObjectEditBudgetTests), DisableParallelization = true)]
public sealed class PdfObjectEditBudgetTests : IDisposable
{
    private readonly PdfiumRenderer _renderer = new();
    private readonly PdfObjectEditService _sut;

    public PdfObjectEditBudgetTests() => _sut = new PdfObjectEditService(_renderer);

    public void Dispose() => _renderer.Dispose();

    private const string ImageDo = "q 100 0 0 80 50 250 cm /Im1 Do Q\n";

    private static RawPdf Image(RawPdf raw) =>
        raw.Stream(6, "/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8", new byte[192]);

    /// <summary><paramref name="megabytes"/> MB of spaces, Flate-compressed a chunk at a time.</summary>
    private static byte[] SpacesDeflated(int megabytes, CompressionLevel level = CompressionLevel.Fastest)
    {
        var chunk = new byte[1 << 20];
        Array.Fill(chunk, (byte)' ');
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, level, leaveOpen: true))
            for (var i = 0; i < megabytes; i++) z.Write(chunk);
        return output.ToArray();
    }

    /// <summary><paramref name="megabytes"/> MB of spaces through two Flate passes: a few kilobytes.</summary>
    private static byte[] SpacesDeflatedTwice(int megabytes)
    {
        var once = SpacesDeflated(megabytes, CompressionLevel.SmallestSize);
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(once);
        return output.ToArray();
    }

    /// <summary>One page drawing Im1, whose second content stream is <paramref name="data"/> in <paramref name="filters"/>.</summary>
    private static byte[] PageWithContent(string filters, byte[] data, string resources = "/XObject << /Im1 6 0 R >>", Func<RawPdf, RawPdf>? more = null)
    {
        var raw = Image(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 7 0 R] /Resources << {resources} >> >>")
            .Stream(4, "", ImageDo)
            .Stream(7, $"/Filter [{filters}]", data, flate: false));
        return (more is null ? raw : more(raw)).BuildClassic(1);
    }

    [Fact(Timeout = 120_000)]
    public async Task AFilterChainBomb_StopsAtTheBudget()
    {
        // 400 MB of spaces in a few kilobytes: the old per-stream estimate (stored size × 4096) let PDFsharp inflate it whole.
        var bomb = SpacesDeflatedTwice(400);
        Assert.True(bomb.Length * 4096L < PageContentWalker.MaxContentBytes, $"{bomb.Length} bytes");
        var pdf = PageWithContent("/FlateDecode /FlateDecode", bomb);
        var before = GC.GetTotalAllocatedBytes(true);

        var listing = await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken);

        Assert.Equal(PdfObjectEditStatus.TooComplex, listing.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 640L << 20, $"{allocated >> 20} MB"); // inflated whole: over 800 MB
    }

    [Fact(Timeout = 120_000)]
    public async Task AFilterChainStageExpandingIntoNothing_IsCountedAllTheSame()
    {
        // 400 MB of spaces, which ASCIIHex then reads as nothing: only the final output was counted (and it is empty).
        var pdf = PageWithContent("/FlateDecode /FlateDecode /ASCIIHexDecode", SpacesDeflatedTwice(400));
        var before = GC.GetTotalAllocatedBytes(true);

        var listing = await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken);

        Assert.Equal(PdfObjectEditStatus.TooComplex, listing.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 128L << 20, $"{allocated >> 20} MB"); // inflated whole: over 800 MB
    }

    [Fact(Timeout = 120_000)]
    public async Task AFilterChainBombInAnUnusedPattern_StopsTheNameUseWalkAtItsBudget()
    {
        // PDFium never draws the pattern; the walk that tells whether Im1 is still used reads every pattern.
        var pdf = PageWithContent("/FlateDecode", SpacesDeflated(1), "/XObject << /Im1 6 0 R >> /Pattern << /P1 20 0 R >>",
            raw => raw.Stream(20, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 50 50] /XStep 50 /YStep 50 " +
                                  "/Resources << >> /Filter [/FlateDecode /FlateDecode]", SpacesDeflatedTwice(200), flate: false));
        var image = (await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image);
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        Assert.Equal(PdfObjectEditStatus.TooComplex, result.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 256L << 20, $"{allocated >> 20} MB"); // inflated whole: over 400 MB
    }

    [Fact]
    public void OperandsWithoutOperators_DoNotPileUp()
    {
        var operands = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1 ", 10_000_000)));
        var before = GC.GetTotalAllocatedBytes(true);

        var walk = PageContentWalker.Walk([operands]);

        Assert.NotNull(walk);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 32L << 20, $"{allocated >> 20} MB"); // kept as a list: ~1250 MB
    }

    [Fact]
    public async Task AFlateBombSharedByManyPages_IsNotInflatedPerPage()
    {
        var raw = Image(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources << /XObject << /Im1 6 0 R >> >> >>")
            .Stream(4, "", ImageDo)
            .Stream(7, "/Filter /FlateDecode", SpacesDeflated(25), flate: false));
        var kids = new StringBuilder("3 0 R ");
        for (var p = 0; p < 40; p++)
        {
            raw.Obj(100 + p, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 7 0 R >>");
            kids.Append($"{100 + p} 0 R ");
        }
        var pdf = raw.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count 41 >>").BuildClassic(1);
        var image = (await _sut.ListObjectsAsync(pdf, 0)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image);
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));

        Assert.Equal(PdfObjectEditStatus.Ok, result.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 512L << 20, $"{allocated >> 20} MB"); // inflated per page, twice: ~7100 MB
    }

    /// <summary>Page 0 draws Im1; pages 1 to <paramref name="others"/> all show content stream 7, <paramref name="megabytes"/>
    /// MB of spaces.</summary>
    private static byte[] OtherPagesSharing(int others, int megabytes)
    {
        var raw = Image(new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources << /XObject << /Im1 6 0 R >> >> >>")
            .Stream(4, "", ImageDo)
            .Stream(7, "/Filter /FlateDecode", SpacesDeflated(megabytes), flate: false));
        var kids = new StringBuilder("3 0 R ");
        for (var p = 0; p < others; p++)
        {
            raw.Obj(100 + p, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 7 0 R >>");
            kids.Append($"{100 + p} 0 R ");
        }
        return raw.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {others + 1} >>").BuildClassic(1);
    }

    /// <summary>Test seam: the other pages' content stored otherwise (/Filter [/FlateDecode]: the same decoded bytes), so
    /// the check compares it decoded.</summary>
    private static void StoreOtherPagesOtherwise(PdfDocument doc, PdfPage edited)
    {
        foreach (var page in doc.Pages)
            if (!ReferenceEquals(page, edited) && page.Elements["/Contents"] is PdfReference { Value: PdfDictionary stream })
                stream.Elements["/Filter"] = new PdfArray(doc, new PdfName("/FlateDecode"));
    }

    private async Task<PdfObjectEditResult> MoveTheImage(byte[] pdf)
    {
        var image = (await _sut.ListObjectsAsync(pdf, 0)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image);
        return await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 250));
    }

    [Fact]
    public async Task OtherPagesSharingAStream_StoredOtherwise_AreDecodedOnce()
    {
        var pdf = OtherPagesSharing(40, 30);
        _sut.AfterEditForTesting = StoreOtherPagesOtherwise;

        var result = await MoveTheImage(pdf);

        Assert.True(result.Status == PdfObjectEditStatus.Ok, $"{result.Status}: {result.Detail}"); // per page: 40 × 60 MB, past 1 GiB
    }

    [Fact]
    public async Task AnOtherPagesStreamPastThePerStreamLimit_StoredOtherwise_IsTooComplex()
    {
        var pdf = OtherPagesSharing(1, 300);
        _sut.AfterEditForTesting = StoreOtherPagesOtherwise;

        Assert.Equal(PdfObjectEditStatus.TooComplex, (await MoveTheImage(pdf)).Status); // 2 × 300 MB fit the 1 GiB budget
    }

    [Fact]
    public async Task AnOtherPageStoredOtherwise_IsComparedAChunkAtATime()
    {
        var pdf = OtherPagesSharing(1, 200);
        _sut.AfterEditForTesting = StoreOtherPagesOtherwise;
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await MoveTheImage(pdf);

        Assert.True(result.Status == PdfObjectEditStatus.Ok, $"{result.Status}: {result.Detail}");
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 128L << 20, $"{allocated >> 20} MB"); // decoded whole, input and output: over 400 MB
    }

    [Fact]
    public async Task AFlateBombOnTheEditedPage_StopsAtTheBudget()
    {
        var pdf = Image(new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 7 0 R] /Resources << /XObject << /Im1 6 0 R >> >> >>")
                .Stream(4, "", ImageDo)
                .Stream(7, "/Filter /FlateDecode", SpacesDeflated(640), flate: false))
            .BuildClassic(1);
        var before = GC.GetTotalAllocatedBytes(true);

        var listing = await _sut.ListObjectsAsync(pdf, 0);

        Assert.Equal(PdfObjectEditStatus.TooComplex, listing.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 900L << 20, $"{allocated >> 20} MB"); // inflated whole: over 1280 MB
    }
}
