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
    [InlineData("/Filter /LZWDecode /DecodeParms << /Predictor 12 /Columns 1 >>")]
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
    private static int RemovedFromPlainText(string after, CancellationToken ct = default)
    {
        using var doc = PdfReader.Open(new MemoryStream(PageWith(PlainText + after)), PdfDocumentOpenMode.Modify);
        return ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1, ct: ct)[0];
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

    // ── text remover: exact output and bounds ────────────────────────────────

    /// <summary>A page whose two content streams mix what the text remover must copy unchanged around the glyphs it takes
    /// out: marked content with a property list holding a string with "&gt;&gt;", a TJ holding a nested array, hex and
    /// escaped strings, "BI"/"EI" in a comment and in a string, an inline image whose dictionary holds arrays, ' and ".</summary>
    private static byte[] GoldenPage() => PageWith(
        "/Span << /MCID 0 /Alt (a \\) [x] >> ) >> BDC\n" +
        "BT /F2 12 Tf 20 120 Td [(pla) -20 [(in) 5] <20776F> (r\\\\ds\\051) (tail words) 30] TJ ET EMC\n" +
        "% BI /W 1 /H 1 ID x EI inside a comment\n" +
        "q 10 0 0 10 300 300 cm BI /W 1 /H 1 /CS /G /BPC 8 /D [1 0] /DP << /K [-1] >> ID a EI Q\n",
        more: raw => raw
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R 11 0 R] " +
                    "/Resources << /Font << /F1 5 0 R /F2 10 0 R >> /XObject << /Im1 6 0 R >> /Shading << /Sh0 7 0 R >> >> >>")
            .Stream(11, "", "BT /F2 12 Tf 20 200 Td (keep BI and EI) Tj ET\nBT /F2 12 Tf 14 TL 20 134 Td (pl\\(ain\\)) ' 1 0.5 (ab) \" ET\n"));

    /// <summary>What the text remover wrote for <see cref="GoldenPage"/> before its work was bounded: the streams joined
    /// (a line feed before each), only the text-showing operators that lost glyphs rewritten.</summary>
    private const string GoldenRewrite =
        "\nq 100 0 0 80 50 250 cm /Im1 Do Q\n" +
        "/Span << /MCID 0 /Alt (a \\) [x] >> ) >> BDC\n" +
        "BT /F2 12 Tf 20 120 Td [-500  -500  -500  -20  -500  -500  -500  -500  -500  -500  -500  -500  -500  -500 <696C20776F726473> 30] TJ ET EMC\n" +
        "% BI /W 1 /H 1 ID x EI inside a comment\n" +
        "q 10 0 0 10 300 300 cm BI /W 1 /H 1 /CS /G /BPC 8 /D [1 0] /DP << /K [-1] >> ID a EI Q\n" +
        "\nBT /F2 12 Tf 20 200 Td (keep BI and EI) Tj ET\n" +
        "BT /F2 12 Tf 14 TL 20 134 Td T* [-500  -500  -500  -500  -500  -500  -500] TJ 1 Tw 0.5 Tc T* [-541.667  -541.667] TJ ET\n";

    [Fact]
    public void TextRemover_RewritesAMixedPageByteForByte()
    {
        using var doc = PdfReader.Open(new MemoryStream(GoldenPage()), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];

        var removed = ContentTextRemover.Remove(page, [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1);

        Assert.Equal(22, removed[0]);
        var single = Assert.Single(page.Contents.Elements);
        Assert.Equal(GoldenRewrite, Encoding.Latin1.GetString(((PdfDictionary)((PdfReference)single).Value).Stream.Value));
    }

    [Fact(Timeout = 60_000)]
    public async Task TextRemover_ALongTJ_IsRewritten_AndOnePastTheHeldTokenCap_IsNot()
    {
        await Task.Yield();
        var ct = TestContext.Current.CancellationToken;
        // 13 glyphs fall in the region: "plain words" and the first two "a". 100,000 glyphs with an adjustment after each
        // (200,002 items) is far past any real line, and under the cap; 150,000 (300,002 items) is past it: nothing removed.
        Assert.Equal(13, RemovedFromPlainText("BT /F2 12 Tf 20 120 Td [(plain words) " + Repeat("(a) 0 ", 100_000) + "] TJ ET\n", ct) - 11);
        Assert.Equal(0, RemovedFromPlainText("BT /F2 12 Tf 20 120 Td [(plain words) " + Repeat("(a) 0 ", 150_000) + "] TJ ET\n", ct));
    }

    [Fact(Timeout = 60_000)]
    public async Task TextRemover_ARewritePastItsBudget_RemovesNothing()
    {
        await Task.Yield();
        var ct = TestContext.Current.CancellationToken;
        // Every glyph shown on one spot (-6 Tc undoes the 6 pt advance) and in the region: each becomes " 0 " in the TJ
        // written instead. A million of them (40 strings of 25,000) fit the budget; 12 million (36 million characters) do
        // not, and the walk stops with nothing removed, so the callers cover the text.
        var show = "BT /F2 12 Tf -6 Tc 20 120 Td (" + new string('a', 25_000) + ") Tj ET\n";
        Assert.Equal(11 + 1_000_000, RemovedFromPlainText(Repeat(show, 40), ct));
        Assert.Equal(0, RemovedFromPlainText(Repeat(show, 480), ct));
    }

    /// <summary>A Type0 font (Identity-H, object 21, its CID font 22 and descriptor 23) whose /W is <paramref name="widths"/>.</summary>
    internal static RawPdf Type0Font(RawPdf raw, string widths) => raw
        .Obj(21, "<< /Type /Font /Subtype /Type0 /BaseFont /Arial /Encoding /Identity-H /DescendantFonts [22 0 R] >>")
        .Obj(22, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Arial /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
                 $"/FontDescriptor 23 0 R /DW 1000 /W [{widths}] >>")
        .Obj(23, "<< /Type /FontDescriptor /FontName /Arial /Flags 32 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 >>");

    [Fact(Timeout = 60_000)]
    public async Task TextRemover_AFormDrawnManyTimes_IsWalkedInLinearTime()
    {
        await Task.Yield();
        // Fm1 shows text in a Type0 font whose /W gives 65,536 widths, and loses a glyph on each of 50,000 drawings. Each
        // drawing loaded the font again (3.3 billion writes), and named its edited copy by trying /HisuiFm1, /HisuiFm2, …
        // from the first (1.25 billion tries).
        const int drawings = 50_000;
        var pdf = PageWith(Repeat("/Fm1 Do ", drawings) + "\n", "/Fm1 20 0 R", more: raw => Type0Font(raw, "0 65535 500")
            .Stream(20, FormDict + " /Resources << /Font << /F0 21 0 R /F2 10 0 R >> >>",
                "BT /F0 12 Tf 20 300 Td <00410042> Tj ET BT /F2 12 Tf 20 120 Td (a) Tj ET"));
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);

        var removed = ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(drawings, removed[0]);
        var xobjects = doc.Pages[0].Resources.Elements.GetDictionary("/XObject")!;
        Assert.True(xobjects.Elements.ContainsKey($"/HisuiFm{drawings}"));
        Assert.False(xobjects.Elements.ContainsKey($"/HisuiFm{drawings + 1}"));
    }

    [Theory]
    [InlineData("0 65535 500 65 [700] 66 [700]", 4)]    // a width for every CID, two of them overridden
    [InlineData("0 65535 500 0 65535 600 65 66 700", 4)] // the same CIDs written again: still 65,536 widths
    [InlineData("0 65535 500 65536 [700]", 0)]          // a 65,537th CID: not a font
    public void TextRemover_AWidthTable_IsBoundedByTheCidsItGivesWidthsTo(string widths, int expected)
    {
        // F2 is a Type0 font here; both shows of <00410042> fall in the region, two glyphs each.
        var pdf = PageWith("BT /F2 12 Tf 20 120 Td <00410042> Tj ET BT /F2 12 Tf 20 125 Td <00410042> Tj ET\n",
            more: raw => Type0Font(raw, widths)
                .Obj(10, "<< /Type /Font /Subtype /Type0 /BaseFont /Arial /Encoding /Identity-H /DescendantFonts [22 0 R] >>"));
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);

        Assert.Equal(expected, ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1,
            ct: TestContext.Current.CancellationToken)[0]);
    }

    [Theory]
    [InlineData("/Subtype 5")]                                               // GetName: not a name
    [InlineData("/Subtype /Type1 /FirstChar (x) /Widths [500]")]               // GetInteger: not an integer
    [InlineData("/Subtype /Type0 /Encoding /Identity-H /DescendantFonts []")] // no descendant font
    public void TextRemover_AFontOfWrongTypes_IsUnsupported(string entries)
    {
        // Text in it is left where it is (the callers cover it); the exception does not leave the remover.
        var pdf = PageWith(PlainText, more: raw => raw.Obj(10, $"<< /Type /Font {entries} >>"));
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);

        Assert.Equal(0, ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1)[0]);
    }

    /// <summary>Removes "plain words" from a page whose only content stream is <paramref name="stored"/>, Flate-filtered.</summary>
    private static (int Removed, string? Content) RemovedFromFlate(byte[] stored)
    {
        var pdf = PageWith("", more: raw => raw.Stream(4, "/Filter /FlateDecode", stored, flate: false));
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];
        var removed = ContentTextRemover.Remove(page, [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1, ct: TestContext.Current.CancellationToken)[0];
        return (removed, page.Elements["/Contents"] is PdfContents contents
            ? Encoding.Latin1.GetString(((PdfDictionary)((PdfReference)contents.Elements[0]).Value).Stream.Value)
            : null);
    }

    [Fact]
    public void TextRemover_FlateWithAWrongChecksum_IsReadWhole()
    {
        // As PDFsharp (and PDFium) read it: a zlib checksum check would lose the last chunk inflated, and the rewrite with it.
        var content = PlainText + Repeat("q Q\n", 25_000) + "BT /F2 12 Tf 20 300 Td (the last words) Tj ET\n";
        using var output = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(Encoding.Latin1.GetBytes(content));
        var stored = output.ToArray();
        stored[^1] ^= 0xFF;

        var (removed, rewritten) = RemovedFromFlate(stored);

        Assert.Equal(11, removed);
        Assert.EndsWith("(the last words) Tj ET\n", rewritten);
    }

    [Fact]
    public void TextRemover_DamagedFlateData_LeavesThePage()
    {
        // A zlib header, a stored block holding the text and 100 kB more, then a block of a type that does not exist: what
        // was read is not all there is (PDFium shows what precedes the damage; the last chunk read is lost here).
        var data = Encoding.Latin1.GetBytes(PlainText + Repeat("q Q\n", 25_000));
        var stored = new List<byte> { 0x78, 0x01 };
        for (var at = 0; at < data.Length; at += 65_535)
        {
            var n = Math.Min(65_535, data.Length - at);
            stored.AddRange([0x00, (byte)n, (byte)(n >> 8), (byte)~n, (byte)(~n >> 8)]);
            stored.AddRange(data.AsSpan(at, n).ToArray());
        }
        stored.AddRange([0x06, 0, 0, 0, 0]);

        var (removed, rewritten) = RemovedFromFlate([.. stored]);

        Assert.Equal(0, removed);
        Assert.Null(rewritten);
    }

    [Fact]
    public void TextRemover_ACancelledToken_StopsIt()
    {
        using var doc = PdfReader.Open(new MemoryStream(PageWith(PlainText)), PdfDocumentOpenMode.Modify);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1, ct: new CancellationToken(true)));
    }

    // ── tokens as PDFium reads them ──────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TextRemover_AStringPastPdfiumsLength_StopsTheWalk(bool hex)
    {
        // PDFium keeps the first 32,767 bytes of a string (literal or hex) and shows only those (rendered: the 32,768th
        // glyph is not drawn). -6 Tc shows every glyph on one spot, in the region: a string that long loses them all;
        // one byte more stops the walk, so nothing is taken out and the callers cover the text.
        string Show(int n) => "BT /F2 12 Tf -6 Tc 20 120 Td " + (hex ? $"<{Repeat("61", n)}>" : $"({new string('a', n)})") + " Tj ET\n";
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(11 + 32_767, RemovedFromPlainText(Show(32_767), ct));
        Assert.Equal(0, RemovedFromPlainText(Show(32_768), ct));
    }

    [Theory]
    [InlineData("BT /F2 12 Tf {0} 200 Td (more) Tj ET\n")]         // a number
    [InlineData("/Span{0} BMC EMC\n")]                              // a name
    [InlineData("{0} q Q\n")]                                       // an operator
    public void TextRemover_AWordPastPdfiumsLength_StopsTheWalk(string content)
    {
        // PDFium keeps the first 255 bytes of a word: 255 zeros and "20" are 0 to it (rendered at x = 0, not 20).
        var ct = TestContext.Current.CancellationToken;
        string Word(int length) => content.StartsWith('{')
            ? new string('x', length)
            : content.StartsWith("/Span") ? new string('x', length - 5) : new string('0', length - 2) + "20";
        Assert.Equal(11, RemovedFromPlainText(string.Format(content, Word(255)), ct));
        Assert.Equal(0, RemovedFromPlainText(string.Format(content, Word(256)), ct));
    }

    /// <summary>Removes "plain words" from a page whose content streams are <paramref name="streams"/>; the counts, and
    /// whether the page's content was rewritten.</summary>
    private static (int Removed, bool Rewritten) RemovedFromStreams(params string[] streams)
    {
        var raw = Common(new RawPdf()
            .Obj(10, $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 /Widths [{Repeat("500 ", 95)}] >>")
            .Obj(1, Catalog)
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [{string.Join(' ', streams.Select((_, i) => $"{40 + i} 0 R"))}] " +
                    "/Resources << /Font << /F2 10 0 R >> /XObject << /Im1 6 0 R >> >> >>"));
        for (var i = 0; i < streams.Length; i++) raw = raw.Stream(40 + i, "", streams[i]);
        using var doc = PdfReader.Open(new MemoryStream(raw.BuildClassic(1)), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];
        var removed = ContentTextRemover.Remove(page, [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1,
            ct: TestContext.Current.CancellationToken)[0];
        return (removed, page.Elements["/Contents"] is PdfContents);
    }

    [Fact]
    public void TextRemover_ACommentRunningIntoTheNextStream_LeavesThePage()
    {
        // PDFium joins a page's content streams with a space: a comment ending one stream goes on through the first line
        // of the next ("hidden" is not drawn). Joined with a line feed and written as one, that line would show.
        Assert.Equal((0, false), RemovedFromStreams(ImageDo + "% a comment", "BT /F2 12 Tf 20 200 Td (hidden) Tj ET\n" + PlainText));
        // Ended in its own stream (a line feed, or a carriage return): read as it is.
        Assert.Equal((11, true), RemovedFromStreams(ImageDo + "% a comment\r", "BT /F2 12 Tf 20 200 Td (shown) Tj ET\n" + PlainText));
        Assert.Equal((11, true), RemovedFromStreams(ImageDo + "% a comment\n", PlainText));
    }

    [Fact]
    public void TextRemover_AStringRunningIntoTheNextStream_LeavesThePage()
    {
        // PDFium reads "plain  words" (a space between the streams); joined with a line feed it would hold another byte.
        Assert.Equal((0, false), RemovedFromStreams("BT /F2 12 Tf 20 120 Td (plain", " words) Tj ET\n"));
        // A hex string skips white space: read as PDFium reads it.
        Assert.Equal((11, true), RemovedFromStreams("BT /F2 12 Tf 20 120 Td <706C61696E", "20776F726473> Tj ET\n"));
    }

    [Fact]
    public async Task TextDelete_OnAPageWhoseFlateDataIsDamaged_IsRefused()
    {
        // The text, 100 kB more, an invisible OCR layer (Tr 3), then damage: PDFium shows all that precedes the damage; the
        // decoding here loses its last chunk read, with the invisible layer. A rewrite from it would drop that layer, and
        // the check of the rendered result can't see it.
        var ct = TestContext.Current.CancellationToken;
        var data = Encoding.Latin1.GetBytes(PlainText + Repeat("q Q\n", 25_000) + "BT 3 Tr /F2 12 Tf 20 300 Td (invisible words) Tj ET\n");
        var stored = new List<byte> { 0x78, 0x01 };
        for (var at = 0; at < data.Length; at += 65_535)
        {
            var n = Math.Min(65_535, data.Length - at);
            stored.AddRange([0x00, (byte)n, (byte)(n >> 8), (byte)~n, (byte)(~n >> 8)]);
            stored.AddRange(data.AsSpan(at, n).ToArray());
        }
        stored.AddRange([0x06, 0, 0, 0, 0]);
        var pdf = PageWith("", more: raw => raw.Stream(4, "/Filter /FlateDecode", [.. stored], flate: false));
        Assert.Contains("invisible words", await new PdfTextExtractor().ExtractTextAsync(pdf, 0, ct)); // PDFium reads it
        var text = (await _sut.ListObjectsAsync(pdf, 0, ct)).Objects.First(o => o.Kind == PdfPageObjectKind.Text && o.PageBounds.Bottom < 200);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0), ct);

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, result.Status);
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

    internal static byte[] Ascii85(byte[] data)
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

    /// <summary>LZW as PDF writers encode it: a clear code first, codes of 9 to 12 bits (one code earlier with
    /// <paramref name="earlyChange"/> 1), the table cleared when <paramref name="clearAt"/> codes are defined, 257 last.</summary>
    internal static byte[] Lzw(byte[] data, int earlyChange = 1, int clearAt = 4093)
    {
        var output = new List<byte>();
        ulong bits = 0;
        int count = 0, next = 258, length = 9;
        var table = new Dictionary<int, int>();
        void Put(int code)
        {
            length = next + earlyChange > 2048 ? 12 : next + earlyChange > 1024 ? 11 : next + earlyChange > 512 ? 10 : 9;
            bits = bits << length | (uint)code;
            count += length;
            for (; count >= 8; count -= 8) output.Add((byte)(bits >> (count - 8)));
            bits &= (1UL << count) - 1;
        }
        Put(256);
        var w = -1;
        foreach (var b in data)
        {
            if (w < 0)
            {
                w = b;
                continue;
            }
            if (table.TryGetValue(w << 8 | b, out var code))
            {
                w = code;
                continue;
            }
            Put(w);
            if (next < 4096) table[w << 8 | b] = next++;
            if (next == clearAt)
            {
                Put(256);
                next = 258;
                table.Clear();
            }
            w = b;
        }
        if (w >= 0)
        {
            Put(w);
            next++; // read after the last code, as if it had defined one
        }
        Put(257);
        if (count > 0) output.Add((byte)(bits << (8 - count)));
        return [.. output];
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

    // ── LZW ──────────────────────────────────────────────────────────────────

    /// <summary>Random bytes (with runs of zeros), and data that compresses well: codes defined by the code just read,
    /// every code length, tables filled and cleared.</summary>
    public static TheoryData<string, int> LzwData()
    {
        var data = new TheoryData<string, int>();
        foreach (var kind in new[] { "empty", "one", "random", "zeros", "content" })
            foreach (var early in new[] { 0, 1 })
                data.Add(kind, early);
        return data;
    }

    private static byte[] LzwSample(string kind)
    {
        var random = new Random(kind.Length);
        switch (kind)
        {
            case "empty": return [];
            case "one": return [42];
            case "random":
                var bytes = new byte[60_001];
                random.NextBytes(bytes);
                for (var i = 0; i < bytes.Length; i += random.Next(1, 64))
                    bytes.AsSpan(i, Math.Min(random.Next(0, 24), bytes.Length - i)).Clear();
                return bytes;
            case "zeros": return new byte[200_000];
            default: return Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 4000).Select(i => $"BT /F2 12 Tf {i % 400} {i % 97} Td ({i}) Tj ET\n")));
        }
    }

    private static PdfDictionary EarlyChangeParms(int early)
    {
        var parms = new PdfDictionary();
        parms.Elements["/EarlyChange"] = new PdfInteger(early);
        return parms;
    }

    [Theory]
    [MemberData(nameof(LzwData))]
    public void Lzw_RoundTrips_WithEitherEarlyChange_AndATableLeftFull(string kind, int early)
    {
        var data = LzwSample(kind);

        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(Lzw(data, early), ["/LZWDecode"], parms: [EarlyChangeParms(early)]));
        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(Lzw(data, early, clearAt: 0), ["/LZWDecode"], parms: [EarlyChangeParms(early)]));
        // In a chain, a stage among others.
        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(Ascii85(Lzw(data, early)), ["/ASCII85Decode", "/LZWDecode"],
            parms: [null, EarlyChangeParms(early)]));
        if (early == 1) Assert.Equal(data, PdfObjectEditService.DecodeForTesting(Lzw(data), ["/LZWDecode"])); // the default
    }

    [Fact]
    public void Lzw_ReadsTheCodeBeingDefinedAsPdfiumDoes_WherePdfSharpLosesAByte()
    {
        // "aaaa…" is all codes defined by the code just read (the previous code's bytes and their first again). PDFsharp
        // writes only the previous code's bytes for them (it decoded find and replace's LZW content): 4,902 bytes of 5,000.
        var data = new byte[5000];
        Array.Fill(data, (byte)'a');
        var encoded = Lzw(data);

        Assert.Equal(data, PdfObjectEditService.DecodeForTesting(encoded, ["/LZWDecode"]));
        Assert.NotEqual(data.Length, new PdfSharp.Pdf.Filters.LzwDecode().Decode(encoded, (PdfSharp.Pdf.Filters.FilterParms?)null).Length);
    }

    /// <summary>A page whose one content stream is <paramref name="content"/> LZW-encoded (with
    /// <paramref name="early"/>, the table never cleared with <paramref name="neverCleared"/>).</summary>
    private static byte[] LzwPage(string content, int early = 1, bool neverCleared = false) => PageWith("", more: raw =>
        raw.Stream(4, $"/Filter /LZWDecode /DecodeParms << /EarlyChange {early} >>",
            Lzw(Encoding.Latin1.GetBytes(content), early, neverCleared ? 0 : 4093), flate: false));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Lzw_ContentIsReadAsPdfiumReadsIt(int early, bool neverCleared)
    {
        // Text everywhere in 150 kB of content (every code length, the table filled): PDFium shows each piece, and the
        // remover finds the glyphs where PDFium has them.
        var ct = TestContext.Current.CancellationToken;
        var content = PlainText + string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT /F2 1 Tf {150 + i % 20 * 12} {10 + i / 20 * 2} Td (w{i}) Tj ET\n"));
        var pdf = LzwPage(content, early, neverCleared);

        var text = await new PdfTextExtractor().ExtractTextAsync(pdf, 0, ct);
        Assert.Contains("plain words", text);
        Assert.Contains("w2999", text);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        Assert.Equal(11, ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1, ct: ct)[0]);
    }

    [Fact]
    public async Task Lzw_ContentOfAnySize_IsEdited()
    {
        // Over 64 kB stored: refused before (decoded whole by PDFsharp only within 4096 times its size).
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(7);
        var pdf = LzwPage(PlainText + string.Concat(Enumerable.Range(0, 20_000).Select(_ => $"{random.Next()} {random.Next()} m\n")) + "n\n");
        var listing = await _sut.ListObjectsAsync(pdf, 0, ct);
        Assert.Equal(PdfObjectEditStatus.Ok, listing.Status);

        var result = await _sut.DeleteAsync(pdf, listing.Objects.Single(o => o.Kind == PdfPageObjectKind.Text).Ref(0), ct);

        AssertOk(result);
        Assert.DoesNotContain("plain words", await new PdfTextExtractor().ExtractTextAsync(result.Pdf!, 0, ct));
    }

    /// <summary>Zeros LZW-encoded as tightly as LZW goes: each code the one being defined, so the n-th after a clear
    /// stands for n + 1 zeros; <paramref name="tables"/> tables filled (7,370,880 zeros each, from about 5 kB).</summary>
    internal static byte[] LzwZeros(int tables)
    {
        var output = new List<byte>();
        ulong bits = 0;
        var count = 0;
        void Put(int code, int length)
        {
            bits = bits << length | (uint)code;
            count += length;
            for (; count >= 8; count -= 8) output.Add((byte)(bits >> (count - 8)));
            bits &= (1UL << count) - 1;
        }
        static int Length(int next) => next + 1 > 2048 ? 12 : next + 1 > 1024 ? 11 : next + 1 > 512 ? 10 : 9;
        for (var t = 0; t < tables; t++)
        {
            Put(256, t == 0 ? 9 : 12);
            Put(0, 9);
            for (var m = 1; m <= 3838; m++) Put(257 + m, Length(258 + m));
        }
        Put(257, tables == 0 ? 9 : 12);
        if (count > 0) output.Add((byte)(bits << (8 - count)));
        return [.. output];
    }

    [Fact]
    public void Lzw_ABomb_StopsAtTheLimit()
    {
        var one = PdfObjectEditService.DecodeForTesting(LzwZeros(1), ["/LZWDecode"]);
        Assert.Equal(7_370_880, one.Length);
        Assert.DoesNotContain(one, b => b != 0);

        var ex = Assert.ThrowsAny<Exception>(() => PdfObjectEditService.DecodeForTesting(LzwZeros(40), ["/LZWDecode"], limit: 64L << 20));
        Assert.Contains("past the work limits", ex.Message);
    }

    [Theory]
    [InlineData(new byte[] { 0x80, 0x40, 0x80 })] // a clear, then a table code (258) with no previous code
    [InlineData(new byte[] { 0x80, 0x10, 0x60, 0x80 })] // a clear, 'A', then 260 with only 258 to be defined
    public void Lzw_CodesNotYetDefined_AreRefused(byte[] encoded)
    {
        var ex = Assert.ThrowsAny<Exception>(() => PdfObjectEditService.DecodeForTesting(encoded, ["/LZWDecode"]));
        Assert.Contains("LZW data is damaged", ex.Message);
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

    // ── the text remover, through object editing's text delete and through find and replace ──

    private const string PlainText = "BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n";

    private static string Repeat(string s, int times) => string.Concat(Enumerable.Repeat(s, times));

    /// <summary>One 400x400 page showing <paramref name="content"/> (stream 4, and stream 7 when given, in
    /// <paramref name="filters"/>), with <paramref name="resources"/>: /F2 is Helvetica with widths (object 10).</summary>
    private static byte[] TextPage(string content, Func<RawPdf, RawPdf>? more = null, byte[]? second = null, string filters = "",
        string resources = "/Font << /F2 10 0 R >>")
    {
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents [4 0 R{(second is null ? "" : " 7 0 R")}] " +
                    $"/Resources << {resources} >> >>")
            .Stream(4, "", content)
            .Obj(10, $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 /Widths [{Repeat("500 ", 95)}] >>");
        if (second is not null) raw.Stream(7, $"/Filter [{filters}]", second, flate: false);
        return (more is null ? raw : more(raw)).BuildClassic(1);
    }

    /// <summary>Replaces "plain words" of <see cref="PlainText"/> by "other".</summary>
    private static readonly TextReplacement PlainWords = new()
    {
        PageIndex = 0,
        Covers = [new PdfRect(18 / 400.0, 266 / 400.0, 88 / 400.0, 282 / 400.0)],
        NewText = "other",
        OriginalText = "plain words",
    };

    private static async Task<byte[]> FindAndReplace(byte[] pdf, CancellationToken ct)
    {
        PdfSharp.Fonts.GlobalFontSettings.FontResolver ??= new BundledFontResolver(); // the new text is typed in Arial
        return await new PdfTextEditService().ApplyReplacementsAsync(pdf, [PlainWords], ct);
    }

    /// <summary>The first content stream of page 0, decoded (the last one with <paramref name="last"/>).</summary>
    private static string FirstContent(byte[] pdf, bool last = false)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var elements = doc.Pages[0].Contents.Elements;
        return Encoding.Latin1.GetString(((PdfDictionary)((PdfReference)elements[last ? elements.Count - 1 : 0]).Value).Stream.UnfilteredValue);
    }

    /// <summary>8 million operands with no operator after them, or as many items of an array: kept as tokens, about
    /// 100 bytes each, 800 MB from 16 MB of content.</summary>
    public static TheoryData<string> PilingUp => ["] ", "0 ", "[ 0 "];

    private static string PiledUp(string unit) => PlainText + (unit == "[ 0 " ? "[ " + Repeat("0 ", 8_000_000) : Repeat(unit, 8_000_000));

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(PilingUp))]
    public async Task TextDelete_OperandsPilingUp_AreRefusedWithinMemory(string unit)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = TextPage(PiledUp(unit));
        var text = (await _sut.ListObjectsAsync(pdf, 0, ct)).Objects.Single(o => o.Kind == PdfPageObjectKind.Text);
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0), ct);

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, result.Status);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 256L << 20, $"{allocated >> 20} MB");
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(PilingUp))]
    public async Task FindAndReplace_OperandsPilingUp_CoverTheTextWithinMemory(string unit)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = TextPage(PiledUp(unit));
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await FindAndReplace(pdf, ct);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 256L << 20, $"{allocated >> 20} MB");
        Assert.Contains(PlainText, FirstContent(result)); // not taken out: painted over
        Assert.Matches(@"\sre\s", FirstContent(result, last: true));
    }

    /// <summary>/W making a font take a long time (the same 65,536 CIDs 200,000 times: 13 billion writes) or much memory
    /// (256 ranges of 65,536 CIDs: 16.7 million widths, about 800 MB) to read.</summary>
    public static TheoryData<string> WidthBombs => [Repeat("0 65535 1 ", 200_000), string.Concat(Enumerable.Range(0, 256).Select(k => $"{k << 16} {(k << 16) + 65535} 1 "))];

    private static byte[] Type0TextPage(string widths) =>
        TextPage(PlainText + "BT /F0 12 Tf 200 300 Td <00410042> Tj ET\n", raw => PdfObjectEditServiceTests.Type0Font(raw, widths),
            resources: "/Font << /F0 21 0 R /F2 10 0 R >>");

    [Theory(Timeout = 60_000)]
    [MemberData(nameof(WidthBombs))]
    public async Task TextDelete_AWidthTableBomb_IsRefusedInTimeAndMemory(string widths)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Type0TextPage(widths);
        var text = (await _sut.ListObjectsAsync(pdf, 0, ct)).Objects.Single(o => o.Kind == PdfPageObjectKind.Text && o.PageBounds.Left > 150);
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0), ct);

        Assert.Equal(PdfObjectEditStatus.TextNotRemovable, result.Status); // a font it can't read is one it can't edit
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        // The edit opens PDFium's save of the source, checked (two more PDFsharp reads of the 2 MB /W array,
        // ~60 MB each: 196 MB measured, was under 128), against the ~800 MB of reading the widths whole.
        Assert.True(allocated < 256L << 20, $"{allocated >> 20} MB");
    }

    [Theory(Timeout = 60_000)]
    [MemberData(nameof(WidthBombs))]
    public async Task FindAndReplace_AWidthTableBomb_IsReadInTimeAndMemory(string widths)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Type0TextPage(widths);
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await FindAndReplace(pdf, ct);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        // The replace opens PDFium's save of the source, checked (more PDFsharp reads of the 2 MB /W array):
        // 263 MB measured on the release tree (3 runs, alone; was under 256), against the ~800 MB of reading the widths whole.
        Assert.True(allocated < 384L << 20, $"{allocated >> 20} MB");
        Assert.DoesNotContain("plain words", FirstContent(result)); // its own font is read: taken out
    }

    [Fact(Timeout = 120_000)]
    public async Task TextRemover_AsFindAndReplaceCallsIt_StopsAContentBombAtTheBudget_AndLeavesThePage()
    {
        await Task.Yield();
        // 400 MB of spaces in a few kilobytes: PDFsharp inflated it whole (reading PdfPage.Contents), then copied it to
        // join the page's streams. (Find and replace's own cover step, through XGraphics, still reads PdfPage.Contents.)
        var pdf = TextPage(PlainText, second: SpacesDeflatedTwice(400), filters: "/FlateDecode /FlateDecode");
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];
        var before = GC.GetTotalAllocatedBytes(true);

        var removed = ContentTextRemover.Remove(page, [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1,
            ct: TestContext.Current.CancellationToken);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 640L << 20, $"{allocated >> 20} MB");
        Assert.Equal(0, removed[0]);
        Assert.IsNotType<PdfContents>(page.Elements["/Contents"]); // not read through PDFsharp, not rewritten
    }

    [Fact(Timeout = 120_000)]
    public async Task FindAndReplace_AFormBomb_StopsAtTheBudget_AndCoversTheText()
    {
        // The same 400 MB in a form XObject the page draws.
        var pdf = TextPage(PlainText + "/Fm1 Do\n", raw => raw.Stream(20,
            "/Type /XObject /Subtype /Form /BBox [0 0 400 400] /Filter [/FlateDecode /FlateDecode]", SpacesDeflatedTwice(400), flate: false),
            resources: "/Font << /F2 10 0 R >> /XObject << /Fm1 20 0 R >>");
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await FindAndReplace(pdf, TestContext.Current.CancellationToken);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 384L << 20, $"{allocated >> 20} MB");
        // The form was not read whole, so the walk is incomplete: the page's own glyphs are taken out, and all of the
        // text is painted over too (zero counts), as for a form that draws itself.
        Assert.DoesNotContain("plain words", FirstContent(result));
        Assert.Matches(@"\sre\s", FirstContent(result, last: true));
    }

    /// <summary>LZW from before compression went Flate: alone, or under ASCII85.</summary>
    public static TheoryData<string> LzwChains => ["/LZWDecode", "/ASCII85Decode /LZWDecode"];

    private static byte[] InChain(string filters, byte[] lzw) => filters.StartsWith("/ASCII85") ? PdfObjectEditServiceTests.Ascii85(lzw) : lzw;

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(LzwChains))]
    public async Task FindAndReplace_AnLzwFormBomb_StopsAtTheBudget_AndCoversTheText(string filters)
    {
        // 147 MB of zeros from 100 kB: the form's walk stops at its budget (128 MB), and the text is painted over.
        var pdf = TextPage(PlainText + "/Fm1 Do\n", raw => raw.Stream(20,
            $"/Type /XObject /Subtype /Form /BBox [0 0 400 400] /Filter [{filters}]", InChain(filters, PdfObjectEditServiceTests.LzwZeros(20)), flate: false),
            resources: "/Font << /F2 10 0 R >> /XObject << /Fm1 20 0 R >>");
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await FindAndReplace(pdf, TestContext.Current.CancellationToken);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 384L << 20, $"{allocated >> 20} MB");
        Assert.Matches(@"\sre\s", FirstContent(result, last: true));
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(LzwChains))]
    public async Task AnLzwContentBomb_StopsAtTheBudget(string filters)
    {
        // 295 MB of zeros from 200 kB, past a page's 256 MB: object editing refuses the page, the remover leaves it.
        var ct = TestContext.Current.CancellationToken;
        var bomb = InChain(filters, PdfObjectEditServiceTests.LzwZeros(40));
        var pdf = PageWithContent(filters, bomb);
        using var doc = PdfReader.Open(new MemoryStream(TextPage(PlainText, second: bomb, filters: filters)), PdfDocumentOpenMode.Modify);
        var before = GC.GetTotalAllocatedBytes(true);

        Assert.Equal(PdfObjectEditStatus.TooComplex, (await _sut.ListObjectsAsync(pdf, 0, ct)).Status);

        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 640L << 20, $"{allocated >> 20} MB");
        before = GC.GetTotalAllocatedBytes(true);

        Assert.Equal(0, ContentTextRemover.Remove(doc.Pages[0], [new ContentTextRemover.Region(15, 110, 95, 140, 0)], 1, ct: ct)[0]);

        allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 640L << 20, $"{allocated >> 20} MB");
        Assert.IsNotType<PdfContents>(doc.Pages[0].Elements["/Contents"]);
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(LzwChains))]
    public async Task FindAndReplace_LzwContentOfAnySize_IsTakenOut(string filters)
    {
        // Over 64 kB stored: find and replace painted the text over instead (decoded here only within 4096 times its size).
        var random = new Random(11);
        var content = PlainText + string.Concat(Enumerable.Range(0, 20_000).Select(_ => $"{random.Next()} {random.Next()} m\n")) + "n\n";
        var stored = InChain(filters, PdfObjectEditServiceTests.Lzw(Encoding.Latin1.GetBytes(content)));
        Assert.True(stored.Length > 64 << 10, $"{stored.Length} bytes");

        var result = await FindAndReplace(TextPage("", second: stored, filters: filters), TestContext.Current.CancellationToken);

        Assert.DoesNotContain("plain words", FirstContent(result));
        Assert.DoesNotMatch(@"\sre\s", FirstContent(result, last: true)); // taken out, not painted over
    }

    [Fact(Timeout = 120_000)]
    public async Task FindAndReplace_ACommentRunningIntoTheNextStream_KeepsWhatItHides()
    {
        // PDFium joins the streams with a space: "hidden" is in the comment. Written as one stream joined with a line feed,
        // it would show.
        var ct = TestContext.Current.CancellationToken;
        var pdf = TextPage(PlainText + "% a comment", second: Encoding.ASCII.GetBytes("BT /F2 12 Tf 20 200 Td (hidden) Tj ET\n"));
        Assert.DoesNotContain("hidden", await new PdfTextExtractor().ExtractTextAsync(pdf, 0, ct));

        var result = await FindAndReplace(pdf, ct);

        Assert.DoesNotContain("hidden", await new PdfTextExtractor().ExtractTextAsync(result, 0, ct));
        Assert.Matches(@"\sre\s", FirstContent(result, last: true)); // painted over instead
    }

    [Fact(Timeout = 120_000)]
    public async Task FindAndReplace_Cancelled_StopsInsideTheTextRemover()
    {
        // 2 million tokens after the text (about 500 checks of the token); cancelled at the 100th check, from inside the
        // remover's walk: it stops at that very check. Before, it went on to the end once started.
        var pdf = TextPage(PlainText + Repeat("0 n ", 1_000_000));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var checks = 0;
        ContentTextRemover.CheckingForTesting.Value = () =>
        {
            if (++checks == 100) cts.Cancel();
        };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FindAndReplace(pdf, cts.Token));
        }
        finally
        {
            ContentTextRemover.CheckingForTesting.Value = null;
        }
        Assert.Equal(100, checks);
    }
}
