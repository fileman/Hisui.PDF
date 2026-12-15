using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Object editing, third part: which content can still look a removed resource name up in the page's resources,
/// when removed data may stay in the file, the checks on other pages, and content the walk must read as PDFium does
/// (each test fails without the fix it covers).</summary>
public sealed partial class PdfObjectEditServiceTests
{
    private const string Catalog = "<< /Type /Catalog /Pages 2 0 R >>";

    /// <summary>One 400x400 page drawing Im1 (green, at (50,250)-(150,330)) and <paramref name="content"/>, with the usual
    /// resources (and /F2, Helvetica with widths, whose text can be deleted) plus <paramref name="xobjects"/> and
    /// <paramref name="otherResources"/>, and <paramref name="pageEntries"/>.</summary>
    private static byte[] PageWith(string content, string xobjects = "", string otherResources = "", string pageEntries = "",
        Func<RawPdf, RawPdf>? more = null, string catalog = Catalog)
    {
        var raw = Common(new RawPdf()
            .Obj(10, $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 /Widths [{string.Join(' ', Enumerable.Repeat(500, 95))}] >>")
            .Obj(1, catalog)
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R " +
                    $"/Resources << /Font << /F1 5 0 R /F2 10 0 R >> /XObject << /Im1 6 0 R {xobjects} >> /Shading << /Sh0 7 0 R >> {otherResources} >> {pageEntries} >>")
            .Stream(4, "", ImageDo + content));
        return (more is null ? raw : more(raw)).BuildClassic(1);
    }

    private const string FormDict = "/Type /XObject /Subtype /Form /BBox [0 0 400 400]";

    // ── content that looks the name up in the page's resources ───────────────

    [Fact]
    public async Task Delete_OfAnImageAFormWithResourcesButNoXObjectsDraws_KeepsTheName()
    {
        // The form's /Resources have no /XObject: PDFium looks its "/Im1 Do" up in the page's.
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm1 Do Q\n", "/Fm1 20 0 R",
            more: raw => raw.Stream(20, FormDict + " /Resources << /ProcSet [/PDF] >>", "q 100 0 0 80 50 250 cm /Im1 Do Q"));
        Assert.Equal((0, 200, 0), At(await Render(pdf), 300, 310));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((0, 200, 0), At(await Render(result.Pdf!), 300, 310));
        Assert.Equal((255, 255, 255), At(await Render(result.Pdf!), 100, 110));
    }

    [Fact]
    public async Task Delete_OfAnImageAFormNestedInAFormWithItsOwnXObjectsDraws_KeepsTheName()
    {
        // Fm2 has its own /XObject (only Fm3); Fm3's /Resources have none: its "/Im1 Do" is the page's Im1.
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm2 Do Q\n", "/Fm2 20 0 R",
            more: raw => raw
                .Stream(20, FormDict + " /Resources << /XObject << /Fm3 21 0 R >> >>", "/Fm3 Do")
                .Stream(21, FormDict + " /Resources << /ProcSet [/PDF] >>", "q 100 0 0 80 50 250 cm /Im1 Do Q"));
        Assert.Equal((0, 200, 0), At(await Render(pdf), 300, 310));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((0, 200, 0), At(await Render(result.Pdf!), 300, 310));
    }

    [Theory]
    [InlineData("/N")]
    [InlineData("/D")]
    [InlineData("/R")]
    public async Task Delete_OfAnImageAnAppearanceWithResourcesButNoXObjectsDraws_KeepsTheName(string appearance)
    {
        // /D and /R are not rendered by the check: without the fallback rule the edit would pass and break them.
        var pdf = PageWith("", pageEntries: "/Annots [30 0 R]",
            more: raw => raw
                .Obj(30, $"<< /Type /Annot /Subtype /Stamp /Rect [250 50 350 150] /F 4 /AP << {appearance} 31 0 R >> >>")
                .Stream(31, "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /Font << /F1 5 0 R >> >>",
                    "q 100 0 0 100 0 0 cm /Im1 Do Q"));
        if (appearance == "/N") Assert.Equal((0, 200, 0), At(await Render(pdf), 300, 300));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    [Fact]
    public async Task Delete_OfAnImageATilingPatternWithResourcesButNoXObjectsDraws_KeepsTheName()
    {
        var pdf = PageWith("q /Pattern cs /P1 scn 200 20 100 100 re f Q\n", otherResources: "/Pattern << /P1 20 0 R >>",
            more: raw => raw.Stream(20,
                "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 50 50] /XStep 50 /YStep 50 /Resources << /ProcSet [/PDF] >>",
                "q 50 0 0 50 0 0 cm /Im1 Do Q"));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    [Fact]
    public async Task Delete_OfAnImage_WhileAFormDrawsItsOwnImageOfTheSameName_TakesThePageOneOut()
    {
        // The form's /Im1 is its own (red): the page's Im1 is not used by it.
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm1 Do Q\n", "/Fm1 20 0 R",
            more: raw => Red(raw).Stream(20, FormDict + " /Resources << /XObject << /Im1 8 0 R >> >>", "q 100 0 0 80 50 250 cm /Im1 Do Q"));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((220, 0, 0), At(await Render(result.Pdf!), 300, 310));
    }

    // ── what may stay in the file ────────────────────────────────────────────

    [Fact]
    public async Task Delete_OnAPageWithAThumbnail_SaysDataMayStay()
    {
        var pdf = PageWith("", pageEntries: "/Thumb 30 0 R",
            more: raw => raw.Stream(30, "/Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8", Green8x8()));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact]
    public async Task Delete_OfAFormWithItsOwnResources_SaysDataMayStay()
    {
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm1 Do Q\n", "/Fm1 20 0 R",
            more: raw => Red(raw).Stream(20, FormDict + " /Resources << /XObject << /Im9 8 0 R >> >>", "q 100 0 0 80 50 250 cm /Im9 Do Q"));
        var form = await Single(pdf, PdfPageObjectKind.Form);

        var result = await _sut.DeleteAsync(pdf, form.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact]
    public async Task Delete_OfAFormThatNamesNothing_SaysNothingStays()
    {
        var pdf = PageWith("q 1 0 0 1 200 -200 cm /Fm1 Do Q\n", "/Fm1 20 0 R",
            more: raw => raw.Stream(20, FormDict, "0 0 1 rg 50 250 100 80 re f"));
        var form = await Single(pdf, PdfPageObjectKind.Form);

        var result = await _sut.DeleteAsync(pdf, form.Ref(0));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
    }

    [Fact]
    public async Task Delete_OfTextInMarkedContentWithActualText_SaysDataMayStay()
    {
        var pdf = PageWith("/Span << /ActualText (secret words) >> BDC BT /F2 12 Tf 20 120 Td (secret words) Tj ET EMC\n");
        var text = await Single(pdf, PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact]
    public async Task Delete_OfTextInATaggedDocument_SaysDataMayStay()
    {
        var pdf = PageWith("BT /F2 12 Tf 20 120 Td (secret words) Tj ET\n", catalog: "<< /Type /Catalog /Pages 2 0 R /StructTreeRoot 40 0 R >>",
            more: raw => raw.Obj(40, "<< /Type /StructTreeRoot /K [] >>"));
        var text = await Single(pdf, PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact]
    public async Task Delete_OfPlainText_SaysNothingStays()
    {
        var pdf = PageWith("BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n");
        var text = await Single(pdf, PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0));

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
    }

    private const string PieceInfo = "/PieceInfo << /Hisui << /LastModified (D:20200101000000Z) /Private (a whole copy of the artwork) >> >>";

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImageOnAPageWithPrivateApplicationData_SaysDataMayStay()
    {
        var pdf = PageWith("", pageEntries: PieceInfo);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfTextOnAPageWithPrivateApplicationData_SaysDataMayStay()
    {
        var pdf = PageWith("BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n", pageEntries: PieceInfo);
        var text = await Single(pdf, PdfPageObjectKind.Text);

        var result = await _sut.DeleteAsync(pdf, text.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImageCarryingPrivateApplicationData_SaysDataMayStay()
    {
        var pdf = PageWith("q 100 0 0 80 250 250 cm /Im2 Do Q\n", "/Im2 30 0 R",
            more: raw => raw.Stream(30, ImageDict + " " + PieceInfo, Green8x8()));
        var image = (await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image && o.PageBounds.Left > 200);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImageInATaggedDocument_SaysDataMayStay()
    {
        // The figure's alternate text describes the image and stays in the structure tree.
        var pdf = PageWith("", catalog: "<< /Type /Catalog /Pages 2 0 R /StructTreeRoot 40 0 R >>",
            more: raw => raw
                .Obj(40, "<< /Type /StructTreeRoot /K [41 0 R] >>")
                .Obj(41, "<< /Type /StructElem /S /Figure /P 40 0 R /Alt (the secret diagram) >>"));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
    }

    /// <summary>Green8x8 with one byte changed: stored unlike Im1, so that no copy of the deleted image stays.</summary>
    private static byte[] OneByteOffGreen8x8()
    {
        var img = Green8x8();
        img[0] ^= 1;
        return img;
    }

    /// <summary>Deletes Im2 (green, at (250,250)-(350,330)), image XObject 30 with <paramref name="imageEntries"/>, on a page
    /// with <paramref name="pageEntries"/> and <paramref name="catalog"/>; objects 31 to 34 exist for them to refer to.</summary>
    private async Task<PdfObjectEditResult> DeleteImageWith(string imageEntries, string pageEntries = "", string catalog = Catalog,
        string object31 = "<< /Kept true >>")
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = PageWith("q 100 0 0 80 250 250 cm /Im2 Do Q\n", "/Im2 30 0 R", pageEntries: pageEntries, catalog: catalog,
            more: raw => raw
                .Stream(30, ImageDict + " " + imageEntries, OneByteOffGreen8x8())
                .Obj(31, object31)
                .Stream(32, "/Type /Metadata /Subtype /XML", "<x:xmpmeta>the photo's location</x:xmpmeta>")
                .Obj(33, "<< /Type /Filespec /F (source.psd) /EF << /F 32 0 R >> /AFRelationship /Source >>")
                .Stream(34, ImageDict, Green8x8()));
        var image = (await _sut.ListObjectsAsync(pdf, 0, ct)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image && o.PageBounds.Left > 200);
        var result = await _sut.DeleteAsync(pdf, image.Ref(0), ct);
        AssertOk(result);
        return result;
    }

    [Theory]
    [InlineData("/Metadata 32 0 R")]
    [InlineData("/AF [33 0 R]")]
    [InlineData("/Alternates [<< /Image 34 0 R /DefaultForPrinting true >>]")]
    [InlineData("/DecodeParms << /JBIG2Globals 32 0 R >>")]
    [InlineData("/DecodeParms [<< /JBIG2Globals 32 0 R >>]")]
    public async Task Delete_OfAnImageWithMetadataAssociatedFilesAlternatesOrGlobals_SaysDataMayStay(string entries) =>
        Assert.True((await DeleteImageWith(entries)).MayRetainRemovedData);

    [Theory]
    [InlineData("/Metadata 32 0 R")]
    [InlineData("/AF [33 0 R]")]
    public async Task Delete_OfAnImageOnAPageWithMetadataOrAssociatedFiles_SaysDataMayStay(string entries) =>
        Assert.True((await DeleteImageWith("", pageEntries: entries)).MayRetainRemovedData);

    [Theory]
    [InlineData("/Private 31 0 R", "<< /Kept true >>")]
    [InlineData("/Private 31 0 R", "[(a list) (kept)]")]
    [InlineData("/Private 31 0 R", "(a string kept)")]
    [InlineData("/Private << /Deeper [31 0 R] >>", "<< /Kept true >>")]
    public async Task Delete_OfAnImageReferringToAnObjectSharedElsewhere_SaysDataMayStay(string entries, string shared)
    {
        // Object 31 is also the catalog's: it stays in the file, whatever it is.
        Assert.True((await DeleteImageWith(entries, catalog: "<< /Type /Catalog /Pages 2 0 R /Other 31 0 R >>", object31: shared))
            .MayRetainRemovedData);
        // Referred to by the image only, it leaves with it.
        Assert.False((await DeleteImageWith(entries, object31: shared)).MayRetainRemovedData);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true, "")]
    [InlineData(true, " /Name /Copy /Interpolate true")] // other keys around the same bytes: they stay all the same
    [InlineData(true, " /Filter /ASCIIHexDecode")]       // even a filter reading them as something else
    [InlineData(false, "")]
    public async Task Delete_OfAnImageWhoseIdenticalCopyStaysUnderAnotherNumber_SaysDataMayStay(bool identical, string copyEntries)
    {
        // Object 35 is stored as the deleted Im2 is, byte for byte (pages imported or merged twice keep a copy each): its
        // data stays in the file. A stream of the same length holding other bytes is no copy. Im1 holds other
        // pixels (the edit is made on PDFium's save, which stores Im2 Flate-encoded as it stores Im1: the same green would
        // be a copy), and Im2's copy under a filter of its own is still found.
        var ct = TestContext.Current.CancellationToken;
        var deleted = OneByteOffGreen8x8();
        var copy = (byte[])deleted.Clone();
        if (!identical) copy[1] ^= 1;
        var pdf = PageWith("q 100 0 0 80 250 250 cm /Im2 Do Q\n", "/Im2 30 0 R", catalog: "<< /Type /Catalog /Pages 2 0 R /Other 35 0 R >>",
            more: raw => raw.Stream(30, ImageDict, deleted, flate: false).Stream(35, ImageDict + copyEntries, copy, flate: false));
        var image = (await _sut.ListObjectsAsync(pdf, 0, ct)).Objects.Single(o => o.Kind == PdfPageObjectKind.Image && o.PageBounds.Left > 200);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), ct);

        AssertOk(result);
        Assert.Equal(identical, result.MayRetainRemovedData);
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImageAnAppearanceStateNotShownDraws_KeepsTheName()
    {
        // /N holds states; the one shown (/AS /On) draws nothing, /Off draws Im1 through the page's resources.
        var pdf = PageWith("", pageEntries: "/Annots [30 0 R]",
            more: raw => raw
                .Obj(30, "<< /Type /Annot /Subtype /Widget /Rect [250 50 350 150] /F 4 /AS /On /AP << /N << /On 31 0 R /Off 32 0 R >> >> >>")
                .Stream(31, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", "0 0 1 rg 0 0 100 100 re f")
                .Stream(32, "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /Font << /F1 5 0 R >> >>",
                    "q 100 0 0 100 0 0 cm /Im1 Do Q"));
        var image = await Single(pdf, PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
    }

    /// <summary>A Type3 font (obj 40, no /Resources) whose glyph 'a' (obj 41, with <paramref name="glyphResources"/>)
    /// draws /Im1 over its 1000-unit box; the page shows it 100 pt wide at (200,50)-(300,150).</summary>
    private static byte[] PageWithType3Glyph(string glyphResources) =>
        PageWith("BT /T3 100 Tf 200 50 Td (a) Tj ET\n", otherResources: "",
            more: raw => Red(raw)
                .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R " +
                        "/Resources << /Font << /F1 5 0 R /F2 10 0 R /T3 40 0 R >> /XObject << /Im1 6 0 R >> >> >>")
                .Obj(40, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 41 0 R >> " +
                         "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
                .Stream(41, glyphResources, "1000 0 d0 q 1000 0 0 1000 0 0 cm /Im1 Do Q"));

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImage_WhileAType3GlyphDrawsItsOwnImageOfTheSameName_TakesThePageOneOut()
    {
        // The glyph's own /Resources name its own (red) Im1: as PDFium draws it, the page's Im1 is not used there.
        var pdf = PageWithType3Glyph("/Resources << /XObject << /Im1 8 0 R >> >>");
        Assert.Equal((220, 0, 0), At(await Render(pdf), 250, 300));
        var image = Assert.Single((await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken)).Objects, o => o.Kind == PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.False(result.MayRetainRemovedData);
        Assert.False(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((220, 0, 0), At(await Render(result.Pdf!), 250, 300));
    }

    [Fact(Timeout = 60_000)]
    public async Task Delete_OfAnImageAType3GlyphWithResourcesButNoXObjectsDraws_KeepsTheName()
    {
        // The glyph's /Resources have no /XObject and its font has no /Resources: its Im1 is the page's.
        var pdf = PageWithType3Glyph("/Resources << /ProcSet [/PDF] >>");
        Assert.Equal((0, 200, 0), At(await Render(pdf), 250, 300));
        var image = Assert.Single((await _sut.ListObjectsAsync(pdf, 0, TestContext.Current.CancellationToken)).Objects, o => o.Kind == PdfPageObjectKind.Image);

        var result = await _sut.DeleteAsync(pdf, image.Ref(0), TestContext.Current.CancellationToken);

        AssertOk(result);
        Assert.True(result.MayRetainRemovedData);
        Assert.True(PageXObjects(result.Pdf!, 0)!.Elements.ContainsKey("/Im1"));
        Assert.Equal((0, 200, 0), At(await Render(result.Pdf!), 250, 300));
    }

    // ── other pages ──────────────────────────────────────────────────────────

    [Fact]
    public async Task OtherPagesWithFiltersByReference_AreComparedAsStored()
    {
        // Object numbers change on save: the stored form must be compared with the reference resolved, else page 2 is
        // decoded (and here, as PDFsharp does not resolve the filter name, refused).
        var pdf = Common(new RawPdf()
                .Obj(1, Catalog)
                .Obj(2, "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>")
                .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R /Resources {PageResources()} >>")
                .Stream(4, "", ImageDo)
                .Obj(8, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 9 0 R /Resources {PageResources()} >>")
                .Stream(9, "/Filter [99 0 R]", Deflated(ImageDo), flate: false)
                .Obj(99, "/FlateDecode"))
            .BuildClassic(1);
        var image = await Single(pdf, PdfPageObjectKind.Image);

        AssertOk(await _sut.SetMatrixAsync(pdf, image.Ref(0), new PdfMatrix(100, 0, 0, 80, 200, 50)));
    }

    private static byte[] Deflated(string text)
    {
        using var output = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(Encoding.Latin1.GetBytes(text));
        return output.ToArray();
    }

    // ── reading content as PDFium does ───────────────────────────────────────

    private static PageContentWalker.Result Walk(string content, Func<string, int>? colorSpaces = null) =>
        PageContentWalker.Walk([Encoding.Latin1.GetBytes(content)], null, default, colorSpaces)!;

    [Theory]
    [InlineData("q 100 0 0 80 50 250 cm /Im#4z1 Do Q")]
    [InlineData("q 100 0 0 80 50 250 cm /Im#g01 Do Q")]
    public void Walker_ANameEscapePdfiumDecodesOtherwise_IsAPageProblem(string content) =>
        Assert.NotNull(Walk(content).PageProblem);

    [Fact]
    public void Walker_ATokenPdfiumCutsShort_IsAPageProblem()
    {
        Assert.NotNull(Walk($"q 100 0 0 80 50 250 cm /Im{new string('x', 300)} Do Q").PageProblem);
        Assert.NotNull(Walk($"q 1{new string('0', 300)} 0 0 80 50 250 cm /Im1 Do Q").PageProblem);
        Assert.Null(Walk($"q 100 0 0 80 50 250 cm /I{new string('x', 253)} Do Q").PageProblem); // 255 bytes: kept whole
    }

    [Fact]
    public void Walker_ACommentInsideAPropertyList_HidesNothing()
    {
        var walk = Walk("/Span << /A 1 % << not a dictionary\n >> BDC q 2 0 0 2 10 20 cm /X Do Q EMC");

        Assert.Null(walk.PageProblem);
        Assert.Equal(new PdfMatrix(2, 0, 0, 2, 10, 20), Assert.Single(walk.Draws).Ctm);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("null")]
    public void Walker_TrueFalseAndNull_AreOperands(string word)
    {
        // PDFium reads "true /X Do" as Do with two operands: not the one-name drawing the edit expects.
        Assert.NotNull(Assert.Single(Walk($"q {word} /X Do Q").Draws).Problem);
    }

    [Fact]
    public void Walker_ReadsEveryLegalNumberForm()
    {
        var walk = Walk("q -.5 +1 1. .5 -0 +0.0 cm /X Do Q");

        Assert.Null(walk.PageProblem);
        Assert.Equal(new PdfMatrix(-0.5, 1, 1, 0.5, 0, 0), Assert.Single(walk.Draws).Ctm);
    }

    [Theory]
    [InlineData(@"BT (a\) /Im1 Do (b) Tj ET")]
    [InlineData("BT ((/Im1 Do)) Tj ET")]
    [InlineData("/Span << /ActualText (/Im1 Do) /K [/Im1 Do] >> BDC EMC")]
    [InlineData("BT [(a) /Im1 Do (b)] TJ ET")]
    [InlineData("BT <2F496D3120446F> Tj ET")]
    public void Walker_DoInsideStringsArraysAndPropertyLists_IsNotADrawing(string content)
    {
        var walk = Walk(content);

        Assert.Empty(walk.Draws);
        Assert.Null(walk.PageProblem);
    }

    [Fact]
    public async Task AClipSetInsideAnInnerQ_IsReleasedByItsQ()
    {
        var image = await Single(OnePage("q q 60 260 60 60 re W n Q " + ImageDo + "Q\n"), PdfPageObjectKind.Image);

        Assert.False(image.IsClipped);
        Assert.Null(image.ClipBounds);
    }

    // ── inline images ────────────────────────────────────────────────────────

    /// <summary>An inline image (W 2, H 1) with colour space <paramref name="cs"/>, 8 bits, and six data bytes.</summary>
    private static string Inline(string cs, string data = "abcdef") => $"q 40 0 0 40 250 20 cm BI /W 2 /H 1 /CS {cs} /BPC 8 ID {data} EI Q\n";

    [Fact]
    public async Task AnInlineImageInAColourSpaceResource_IsSizedThroughIt()
    {
        // /CS0 is DeviceRGB: six bytes of data, which hold " EI " (PDFium skips them; a first-EI reader stops there).
        const string resources = "<< /XObject << /Im1 6 0 R >> /ColorSpace << /CS0 /DeviceRGB >> >>";
        var holding = await Single(OnePage(Inline("/CS0", "a EI b") + ImageDo, resources), PdfPageObjectKind.Image);
        var plain = await Single(OnePage(Inline("/CS0") + ImageDo, resources), PdfPageObjectKind.Image);

        Assert.Equal(PdfObjectEditStatus.AmbiguousTarget, holding.NotEditableStatus);
        Assert.NotEqual(PdfObjectEdits.None, plain.Edits);
    }

    [Fact]
    public void Walker_AnIndexedInlineColourSpaceWithoutSpaces_IsSized()
    {
        // One component of 8 bits: six bytes of data, which hold " EI ".
        Assert.NotNull(Walk("q BI /W 6 /H 1 /CS [/I/DeviceRGB 0<ff0000>] /BPC 8 ID a EI b EI Q /X Do").PageProblem);
        Assert.Null(Walk("q BI /W 2 /H 1 /CS [/I/DeviceRGB 0<ff0000>] /BPC 8 ID ab EI Q /X Do").PageProblem);
    }

    [Theory]
    [InlineData("q BI /W 2 /H 1 /BPC 8 ID ab EI Q")] // no colour space, not a mask
    [InlineData("q BI /W 2 /H 1 /CS /G /BPC 8 /F /AHx ID 6162> EI Q")] // filtered
    [InlineData("q BI /W 2 /H 1 /CS /G /BPC 3 ID ab EI Q")] // odd bits
    [InlineData("q BI /W 2 /H 1 /CS /G ID ab EI Q")] // no bits
    [InlineData("q BI /W 2 /H 1 /CS /CalGray /BPC 8 ID ab EI Q")] // a name that is no device colour space nor a known resource
    [InlineData("q BI /W 2 /H 1 /CS [/ICCBased 5 0 R] /BPC 8 ID ab EI Q")] // an array it can't size
    [InlineData("q BI /W 2 /H 1 /CS /G /BPC 8 ID ab)EI Q")] // "EI" right after a delimiter
    [InlineData("q BI /W 2 /H 1 /CS /G /BPC 8 ID ab x EI Q")] // something else before "EI"
    [InlineData("q BI /W 1000 /H 1000 /CS /G /BPC 8 ID ab EI Q")] // larger than the stream
    [InlineData("q BI /W 2 /W 2 /H 1 /CS /G /BPC 8 ID ab EI Q")] // a key twice
    [InlineData("q BI /W 2 4 /H 1 /CS /G /BPC 8 ID ab EI Q")] // not a name where a key goes
    public void Walker_AnInlineImageWhoseEndPdfiumFindsOtherwise_IsAPageProblem(string content) =>
        Assert.NotNull(Walk(content + " q 2 0 0 2 0 0 cm /X Do Q").PageProblem);

    [Theory]
    [InlineData("q BI /W 2 /H 1 /CS /G /BPC 8 ID ab EI Q")]
    [InlineData("q BI /Width 2 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 ID ab\nEI Q")]
    [InlineData("q BI /W 16 /H 1 /IM true ID ab EI Q")]
    [InlineData("q BI /W 1 /H 1 /CS /CMYK /BPC 8 /F [] ID abcd EI Q")]
    public void Walker_ARegularInlineImage_IsSkippedWhole(string content)
    {
        var walk = Walk(content + " q 2 0 0 2 0 0 cm /X Do Q");

        Assert.Null(walk.PageProblem);
        Assert.Equal(new PdfMatrix(2, 0, 0, 2, 0, 0), walk.Draws.Single(d => d.Kind == PageContentWalker.DrawKind.XObject).Ctm);
    }
}
