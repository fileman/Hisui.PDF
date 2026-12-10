using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Remove hidden information: an inspection that counts each category wherever the file keeps it, a removal that leaves
/// none of the removed data in the saved bytes (searched as text, as hex and inside every stream that inflates, object
/// streams included), and outcomes taken from inspecting the output, never assumed.
/// </summary>
public class PdfSanitizerTests
{
    private const int Timeout = 30_000;

    private readonly PdfSanitizer _sut = new(new PdfFormService(new PdfiumRenderer()));

    /// <summary>
    /// One page carrying every category, each with unique markers. Objects marked "packed" live in a Flate-compressed
    /// object stream (a byte search can't see them without inflating); the Info dictionary is replaced by an incremental
    /// update, so the first one (OLD_REVISION) is only in an earlier revision; 90 and 91 are referenced by nothing. Image 82
    /// is a JPEG whose EXIF, XMP and comment segments carry markers; the structure tree's table attributes and the
    /// viewport's area formats are /A entries that are no actions.
    /// </summary>
    internal static byte[] Everything()
    {
        var first = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Metadata 20 0 R /OpenAction 30 0 R /Names 31 0 R /AF [41 0 R] " +
                    "/AcroForm 50 0 R /Outlines 60 0 R /PageMode /UseOutlines " +
                    "/OCProperties << /OCGs [71 0 R] /D << /OFF [71 0 R] >> >> " +
                    "/Perms << /DocMDP 53 0 R >> /DSS 54 0 R " +
                    "/StructTreeRoot << /Type /StructTreeRoot /K [<< /S /Annot /K << /Type /OBJR /Obj 33 0 R >> >> 63 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 4 0 R " +
                    "/Resources << /Font << /F1 5 0 R >> /Properties << /oc1 71 0 R >> /XObject << /Im1 82 0 R >> >> " +
                    "/VP [<< /Type /Viewport /BBox [0 0 300 300] /Measure << /Type /Measure /Subtype /RL /R (1 in = 1 ft) " +
                    "/X [<< /U (ft) /C 1 >>] /D [<< /U (ft) /C 1 >>] /A [<< /U (HISUIMARK_MEASURE_AREA) /C 1 >>] >> >>] " +
                    "/Annots [33 0 R 36 0 R 42 0 R 43 0 R 44 0 R 51 0 R 47 0 R] /AA << /O 32 0 R >> /Thumb 80 0 R /PieceInfo 81 0 R /Metadata 21 0 R >>")
            .Stream(4, "", "BT /F1 12 Tf 20 250 Td (Visible) Tj ET /OC /oc1 BDC BT /F1 12 Tf 20 200 Td (HISUIMARK_LAYER_CONTENT) Tj ET EMC")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Packed(10, "<< /Title (HISUIMARK_OLD_REVISION) >>")
            .Stream(20, "/Type /Metadata /Subtype /XML", "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><dc>HISUIMARK_XMP_DOC</dc></x:xmpmeta>")
            .Stream(21, "/Type /Metadata /Subtype /XML", "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><dc>HISUIMARK_XMP_PAGE</dc></x:xmpmeta>")
            .Packed(30, "<< /S /JavaScript /JS (HISUIMARK_JS_OPEN) >>")
            .Packed(31, "<< /JavaScript 34 0 R /EmbeddedFiles 35 0 R >>")
            .Packed(32, "<< /S /JavaScript /JS (HISUIMARK_JS_PAGEAA) >>")
            .Packed(33, "<< /Type /Annot /Subtype /Text /Rect [10 10 30 30] /Contents (HISUIMARK_COMMENT) /P 3 0 R /Popup 36 0 R >>")
            .Packed(34, "<< /Names [(doc) 37 0 R] >>")
            .Packed(35, "<< /Names [(a.txt) 38 0 R] >>")
            .Packed(36, "<< /Type /Annot /Subtype /Popup /Rect [40 10 140 60] /Parent 33 0 R >>")
            .Packed(37, "<< /S /JavaScript /JS (HISUIMARK_JS_NAMES) >>")
            .Packed(38, "<< /Type /Filespec /F (HISUIMARK_EMBED_NAME.txt) /UF (HISUIMARK_EMBED_NAME.txt) /EF << /F 39 0 R >> >>")
            .Stream(39, "/Type /EmbeddedFile", "HISUIMARK_EMBED_CONTENT")
            .Stream(40, "/Type /EmbeddedFile", "HISUIMARK_AF_CONTENT")
            .Packed(41, "<< /Type /Filespec /F (af.xml) /AFRelationship /Data /EF << /F 40 0 R >> >>")
            .Packed(42, "<< /Type /Annot /Subtype /FileAttachment /Rect [50 50 60 60] /FS 45 0 R /Contents (paperclip) >>")
            .Packed(43, "<< /Type /Annot /Subtype /Link /Rect [100 100 150 120] /A << /S /URI /URI (https://example.invalid/HISUIMARK_LINK) >> >>")
            .Packed(44, "<< /Type /Annot /Subtype /Link /Rect [100 130 150 150] /A << /S /JavaScript /JS (HISUIMARK_JS_LINK) >> >>")
            .Packed(45, "<< /Type /Filespec /F (att.bin) /EF << /F 46 0 R >> >>")
            .Stream(46, "/Type /EmbeddedFile", "HISUIMARK_ATTACH_CONTENT")
            .Packed(47, "<< /Type /Annot /Subtype /3D /Rect [200 200 250 250] /3DD 48 0 R >>")
            .Stream(48, "/Type /3D /Subtype /U3D /OnInstantiate 49 0 R", "U3D")
            .Stream(49, "", "HISUIMARK_JS_3D")
            .Packed(50, "<< /Fields [51 0 R] /DA (/Helv 0 Tf 0 g) >>")
            .Packed(51, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (HISUIMARK_FIELD_NAME) /V (HISUIMARK_FIELD_VALUE) " +
                        "/Rect [20 150 280 170] /P 3 0 R /AA << /K 52 0 R >> /DA (/Helv 10 Tf 0 g) >>")
            .Packed(52, "<< /S /JavaScript /JS (HISUIMARK_JS_FIELD) >>")
            .Packed(53, "<< /Type /Sig /Filter /Adobe.PPKLite /Name (HISUIMARK_SIGNER) /M (D:20200101000000) >>")
            // PAdES-LTV validation data: the signer's certificate (subject name, e-mail, fiscal code) and its OCSP answer.
            .Packed(54, "<< /Type /DSS /Certs [55 0 R] /OCSPs [56 0 R] /VRI << /0A1B2C3D << /Cert [55 0 R] /OCSP [56 0 R] >> >> >>")
            .Stream(55, "", "CN=HISUIMARK_CERT_SUBJECT, E=ada@example.invalid")
            .Stream(56, "", "HISUIMARK_OCSP_RESPONSE")
            .Packed(60, "<< /Type /Outlines /First 62 0 R /Last 62 0 R /Count 1 >>")
            .Packed(62, "<< /Title (HISUIMARK_BOOKMARK) /Parent 60 0 R /Dest [3 0 R /Fit] >>")
            .Packed(63, "<< /Type /StructElem /S /TH /A << /O /Table /Scope /Column /Summary (HISUIMARK_TABLE_ATTR) >> >>")
            .Packed(71, "<< /Type /OCG /Name (HISUIMARK_LAYER_NAME) >>")
            .Stream(80, "/Type /XObject /Subtype /Image /Width 15 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", "HISUIMARK_THUMB")
            .Packed(81, "<< /HisuiTestApp << /Private (HISUIMARK_PIECEINFO) /LastModified (D:20200101000000) >> >>")
            .Stream(82, "/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                    JpegWithMetadata(ImageFixtures.Jpeg(8, 8, c => c.Clear(SKColors.Blue)), orientation: 1), flate: false)
            .Packed(90, "<< /Secret (HISUIMARK_ORPHAN) >>")
            .Obj(91, "<< /Secret (HISUIMARK_PLAINORPHAN) >>")
            .Build(root: 1, info: 10);
        return RawPdf.Update(first, root: 1, info: 10, (10, "<< /Title (HISUIMARK_INFO_TITLE) /Author (HISUIMARK_INFO_AUTHOR) /Producer (HISUIMARK_INFO_PRODUCER) >>"));
    }

    /// <summary><paramref name="jpeg"/> with what a phone camera adds: an EXIF block (orientation, and a description
    /// standing in for the GPS position), an XMP packet, IPTC data and a comment, each with a marker.</summary>
    internal static byte[] JpegWithMetadata(byte[] jpeg, int orientation)
    {
        var text = Encoding.ASCII.GetBytes("HISUIMARK_EXIF_GPS 45.4642N 9.1900E\0");
        var tiff = new List<byte> { (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 2 };
        tiff.AddRange([0x01, 0x0E, 0, 2, 0, 0, 0, (byte)text.Length, 0, 0, 0, 38]); // ImageDescription, at 38
        tiff.AddRange([0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0]); // Orientation
        tiff.AddRange([0, 0, 0, 0]); // no next IFD
        tiff.AddRange(text);
        byte[] Segment(byte marker, byte[] payload) => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];
        var segments = new List<byte>();
        segments.AddRange(Segment(0xE1, [.. "Exif\0\0"u8, .. tiff]));
        segments.AddRange(Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. "<x:xmpmeta><dc>HISUIMARK_JPEG_XMP</dc></x:xmpmeta>"u8]));
        segments.AddRange(Segment(0xED, [.. "Photoshop 3.0\0"u8, .. "8BIM HISUIMARK_JPEG_IPTC"u8]));
        segments.AddRange(Segment(0xFE, [.. "HISUIMARK_JPEG_COMMENT"u8]));
        // After the app's own JFIF segment, where a camera puts them.
        var at = jpeg[2] == 0xFF && jpeg[3] == 0xE0 ? 4 + ((jpeg[4] << 8) | jpeg[5]) : 2;
        return [.. jpeg[..at], .. segments, .. jpeg[at..]];
    }

    private static readonly string[] JpegMarkers = ["HISUIMARK_EXIF_GPS", "HISUIMARK_JPEG_XMP", "HISUIMARK_JPEG_IPTC", "HISUIMARK_JPEG_COMMENT"];

    private static readonly Dictionary<HiddenInfoCategory, string[]> Markers = new()
    {
        [HiddenInfoCategory.Metadata] = ["HISUIMARK_INFO_TITLE", "HISUIMARK_INFO_AUTHOR", "HISUIMARK_INFO_PRODUCER", "HISUIMARK_XMP_DOC", "HISUIMARK_XMP_PAGE", .. JpegMarkers],
        [HiddenInfoCategory.JavaScriptAndActions] = ["HISUIMARK_JS_OPEN", "HISUIMARK_JS_PAGEAA", "HISUIMARK_JS_NAMES", "HISUIMARK_JS_FIELD", "HISUIMARK_JS_LINK", "HISUIMARK_JS_3D"],
        [HiddenInfoCategory.EmbeddedFiles] = ["HISUIMARK_EMBED_CONTENT", "HISUIMARK_EMBED_NAME", "HISUIMARK_AF_CONTENT", "HISUIMARK_ATTACH_CONTENT"],
        [HiddenInfoCategory.Annotations] = ["HISUIMARK_COMMENT"],
        [HiddenInfoCategory.FormFields] = ["HISUIMARK_FIELD_NAME", "HISUIMARK_FIELD_VALUE", "HISUIMARK_SIGNER", "HISUIMARK_CERT_SUBJECT", "HISUIMARK_OCSP_RESPONSE"],
        [HiddenInfoCategory.Thumbnails] = ["HISUIMARK_THUMB"],
        [HiddenInfoCategory.PrivateData] = ["HISUIMARK_PIECEINFO"],
        [HiddenInfoCategory.Bookmarks] = ["HISUIMARK_BOOKMARK"],
        [HiddenInfoCategory.Links] = ["HISUIMARK_LINK"],
        [HiddenInfoCategory.UnreferencedData] = ["HISUIMARK_ORPHAN", "HISUIMARK_PLAINORPHAN", "HISUIMARK_OLD_REVISION"],
        [HiddenInfoCategory.HiddenLayers] = ["HISUIMARK_LAYER_NAME", "HISUIMARK_LAYER_CONTENT"],
    };

    // Removed in full when chosen: not hidden layers (reported only) nor content outside the visible area (clipped only).
    private static readonly HiddenInfoCategory[] Removable = Enum.GetValues<HiddenInfoCategory>()
        .Where(c => c is not HiddenInfoCategory.HiddenLayers and not HiddenInfoCategory.OutsideVisibleArea).ToArray();

    private static SanitizeOptions Choose(FormFieldRemoval forms, params HiddenInfoCategory[] categories) =>
        new() { Remove = categories.ToHashSet(), Forms = forms };

    [Fact]
    public void TheFixture_HasEveryMarker_SomeOnlyInsideCompressedStreams()
    {
        var pdf = Everything();
        foreach (var marker in Markers.Values.SelectMany(m => m))
            Assert.True(RawPdf.Contains(pdf, marker), marker);
        // Packed into the object stream: invisible to a plain byte search, found once inflated.
        foreach (var marker in new[] { "HISUIMARK_COMMENT", "HISUIMARK_BOOKMARK", "HISUIMARK_ORPHAN", "HISUIMARK_OLD_REVISION", "HISUIMARK_PIECEINFO" })
            Assert.False(RawPdf.Contains(pdf, marker, decompress: false), marker);
        Assert.True(RawPdf.Contains(pdf, "HISUIMARK_PLAINORPHAN", decompress: false));
    }

    [Fact(Timeout = Timeout)]
    public async Task Inspect_CountsEveryCategory()
    {
        var report = await _sut.InspectAsync(Everything(), TestContext.Current.CancellationToken);

        Assert.Equal(Enum.GetValues<HiddenInfoCategory>().Length, report.Findings.Count);
        Assert.Equal(6, report[HiddenInfoCategory.Metadata].Count); // 3 Info entries, 2 XMP streams, 1 JPEG
        Assert.Contains("Title: HISUIMARK_INFO_TITLE", report[HiddenInfoCategory.Metadata].Details);
        Assert.Contains("image: EXIF XMP IPTC COM", report[HiddenInfoCategory.Metadata].Details);
        Assert.Equal(6, report[HiddenInfoCategory.JavaScriptAndActions].Count); // open, page AA, names, field AA, JS link, 3D
        Assert.Equal(4, report[HiddenInfoCategory.EmbeddedFiles].Count); // 3 file streams + 1 /AF
        Assert.Contains("HISUIMARK_EMBED_NAME.txt", report[HiddenInfoCategory.EmbeddedFiles].Details);
        Assert.Equal(4, report[HiddenInfoCategory.Annotations].Count); // text, popup, file attachment, 3D
        // The field, the certification signature (/Perms), the signatures' validation data (/DSS).
        Assert.Equal(3, report[HiddenInfoCategory.FormFields].Count);
        Assert.Equal(["HISUIMARK_FIELD_NAME", "Perms", "DSS"], report[HiddenInfoCategory.FormFields].Details);
        Assert.Equal(0, report[HiddenInfoCategory.OutsideVisibleArea].Count);
        Assert.Equal(1, report[HiddenInfoCategory.HiddenLayers].Count);
        Assert.False(report[HiddenInfoCategory.HiddenLayers].CanRemove);
        Assert.Equal(1, report[HiddenInfoCategory.Thumbnails].Count);
        Assert.Equal(1, report[HiddenInfoCategory.PrivateData].Count);
        Assert.Equal(["HisuiTestApp"], report[HiddenInfoCategory.PrivateData].Details);
        Assert.Equal(1, report[HiddenInfoCategory.Bookmarks].Count);
        Assert.Equal(2, report[HiddenInfoCategory.Links].Count);
        // Two orphans and one earlier revision.
        Assert.Equal(3, report[HiddenInfoCategory.UnreferencedData].Count);
        Assert.All(report.Findings, f => Assert.False(f.Incomplete));
    }

    [Fact(Timeout = Timeout)]
    public async Task RemovingEverything_LeavesNoneOfItInTheBytes_ButReportsHiddenLayersAsNotRemoved()
    {
        var all = Enum.GetValues<HiddenInfoCategory>();
        var result = await _sut.SanitizeAsync(Everything(), Choose(FormFieldRemoval.Remove, all), TestContext.Current.CancellationToken);

        foreach (var (category, markers) in Markers)
            foreach (var marker in markers)
                Assert.Equal(category == HiddenInfoCategory.HiddenLayers, RawPdf.Contains(result.Pdf, marker));
        foreach (var category in Removable)
        {
            Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[category]);
            Assert.Equal(0, result.After[category].Count);
        }
        Assert.Equal(SanitizeOutcome.NotSupported, result.Outcomes[HiddenInfoCategory.HiddenLayers]);
        Assert.Equal(1, result.After[HiddenInfoCategory.HiddenLayers].Count);
        Assert.Equal(SanitizeOutcome.NothingFound, result.Outcomes[HiddenInfoCategory.OutsideVisibleArea]);

        // Still one readable page, written in full once (one cross-reference section).
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(1, doc.PageCount);
        Assert.Equal(1, CountOf(result.Pdf, "startxref"u8));
    }

    public static TheoryData<HiddenInfoCategory> RemovableCategories() => new(Removable);

    /// <summary>Markers of other categories a removal of <c>category</c> must leave alone.</summary>
    private static readonly Dictionary<HiddenInfoCategory, string[]> Witnesses = new()
    {
        [HiddenInfoCategory.Metadata] = ["HISUIMARK_COMMENT", "HISUIMARK_BOOKMARK", "HISUIMARK_PIECEINFO", "HISUIMARK_TABLE_ATTR"],
        [HiddenInfoCategory.JavaScriptAndActions] = ["HISUIMARK_LINK", "HISUIMARK_BOOKMARK", "HISUIMARK_FIELD_NAME", "HISUIMARK_COMMENT",
            "HISUIMARK_TABLE_ATTR", "HISUIMARK_MEASURE_AREA"], // /A that is no action: table attributes, area formats
        [HiddenInfoCategory.EmbeddedFiles] = ["HISUIMARK_COMMENT", "HISUIMARK_FIELD_NAME", "HISUIMARK_INFO_TITLE"],
        [HiddenInfoCategory.Annotations] = ["HISUIMARK_LINK", "HISUIMARK_FIELD_NAME", "HISUIMARK_EMBED_CONTENT", "HISUIMARK_BOOKMARK", "HISUIMARK_CERT_SUBJECT",
            "HISUIMARK_TABLE_ATTR"],
        [HiddenInfoCategory.FormFields] = ["HISUIMARK_COMMENT", "HISUIMARK_LINK", "HISUIMARK_JS_OPEN", "HISUIMARK_TABLE_ATTR"],
        [HiddenInfoCategory.Thumbnails] = ["HISUIMARK_PIECEINFO", "HISUIMARK_COMMENT"],
        [HiddenInfoCategory.PrivateData] = ["HISUIMARK_THUMB", "HISUIMARK_INFO_TITLE"],
        [HiddenInfoCategory.Bookmarks] = ["HISUIMARK_LINK", "HISUIMARK_COMMENT"],
        [HiddenInfoCategory.Links] = ["HISUIMARK_COMMENT", "HISUIMARK_BOOKMARK", "HISUIMARK_JS_OPEN", "HISUIMARK_TABLE_ATTR", "HISUIMARK_FIELD_NAME"],
        [HiddenInfoCategory.UnreferencedData] = ["HISUIMARK_COMMENT", "HISUIMARK_INFO_TITLE", "HISUIMARK_JS_OPEN"],
    };

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(RemovableCategories))]
    public async Task RemovingOneCategory_RemovesItsData_KeepsOthers_AndAlwaysDropsUnreferencedData(HiddenInfoCategory category)
    {
        var result = await _sut.SanitizeAsync(Everything(), Choose(FormFieldRemoval.Remove, category), TestContext.Current.CancellationToken);

        foreach (var marker in Markers[category].Concat(Markers[HiddenInfoCategory.UnreferencedData]))
            Assert.False(RawPdf.Contains(result.Pdf, marker), marker);
        foreach (var marker in Witnesses[category])
            Assert.True(RawPdf.Contains(result.Pdf, marker), marker);
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[category]);
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.UnreferencedData]);
        foreach (var other in Removable.Where(c => c != category && c != HiddenInfoCategory.UnreferencedData))
            Assert.Equal(SanitizeOutcome.NotSelected, result.Outcomes[other]);
        // Hidden layers can't be chosen: whatever is chosen, they are reported as not removed, never as kept by choice.
        Assert.Equal(SanitizeOutcome.NotSupported, result.Outcomes[HiddenInfoCategory.HiddenLayers]);
    }

    [Fact(Timeout = Timeout)]
    public async Task RemovingJavaScript_KeepsLinkAndBookmarkNavigation()
    {
        var result = await _sut.SanitizeAsync(Everything(), Choose(FormFieldRemoval.Remove, HiddenInfoCategory.JavaScriptAndActions), TestContext.Current.CancellationToken);

        Assert.Equal(2, result.After[HiddenInfoCategory.Links].Count); // the JavaScript link stays, without its action
        Assert.Equal(1, result.After[HiddenInfoCategory.Bookmarks].Count);
        Assert.True(RawPdf.Contains(result.Pdf, "https://example.invalid/HISUIMARK_LINK"));
    }

    [Fact(Timeout = Timeout)]
    public async Task FlatteningFields_DrawsTheValue_AndRemovesTheField()
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await _sut.SanitizeAsync(Everything(), Choose(FormFieldRemoval.Flatten, HiddenInfoCategory.FormFields), ct);

        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.FormFields]);
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_FIELD_NAME"));
        var text = await new PdfTextExtractor().ExtractTextAsync(result.Pdf, 0, ct);
        Assert.Contains("HISUIMARK_FIELD_VALUE", text);
    }

    [Fact(Timeout = Timeout)]
    public async Task RemovingAnnotations_AlsoDropsTheStructureTreesReferenceToThem()
    {
        // The comment is also the /Obj of a structure element: unlinking it from /Annots alone would keep it in the file.
        var result = await _sut.SanitizeAsync(Everything(), Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Annotations), TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_COMMENT"));
        Assert.Equal(0, result.After[HiddenInfoCategory.Annotations].Count);
    }

    [Fact(Timeout = Timeout)]
    public async Task ChoosingNothing_StillRewritesTheFile()
    {
        var result = await _sut.SanitizeAsync(Everything(), new SanitizeOptions(), TestContext.Current.CancellationToken);

        foreach (var marker in Markers[HiddenInfoCategory.UnreferencedData])
            Assert.False(RawPdf.Contains(result.Pdf, marker), marker);
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.UnreferencedData]);
        Assert.Equal(SanitizeOutcome.NotSelected, result.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.True(RawPdf.Contains(result.Pdf, "HISUIMARK_INFO_TITLE"));
    }

    [Fact(Timeout = Timeout)]
    public async Task ACleanFile_ReportsNothingFound_AndTheWritersOwnMetadataDoesNotCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PdfFixtureBuilder.Create(1);
        var report = await _sut.InspectAsync(plain, ct);
        var result = await _sut.SanitizeAsync(plain, Choose(FormFieldRemoval.Remove, Removable), ct);

        foreach (var category in Removable.Where(c => c != HiddenInfoCategory.Metadata))
            Assert.Equal(0, report[category].Count);
        Assert.All(Removable, c => Assert.Equal(0, result.After[c].Count));
        // The output has the writer's /Producer, /Creator and generated XMP: not counted as metadata left.
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.StartsWith("PDFsharp", doc.Info.Producer);
    }

    [Fact(Timeout = Timeout)]
    public async Task AnOriginalProducerBehindTheWritersName_CountsAsMetadata()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Obj(4, "<< /Producer (PDFsharp 6.2.4 \\(Original: Acme Secret Tool\\)) /Creator (PDFsharp 6.2.4) >>")
            .Build(root: 1, info: 4);

        var report = await _sut.InspectAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal(["Producer: PDFsharp 6.2.4 (Original: Acme Secret Tool)"], report[HiddenInfoCategory.Metadata].Details);
    }

    [Fact(Timeout = Timeout)]
    public async Task APermissionsOnlyFile_IsInspected_ButNotRewrittenWithoutItsOwnerPassword()
    {
        var ct = TestContext.Current.CancellationToken;
        var restricted = await new PdfSecurityService().EncryptAsync(Everything(),
            new PdfEncryptionOptions { OwnerPassword = "owner", PermitModifyDocument = false }, ct);

        var report = await _sut.InspectAsync(restricted, ct);
        Assert.True(report.IsEncrypted);
        Assert.Equal(1, report[HiddenInfoCategory.Bookmarks].Count);
        // Its /Encrypt dictionary counts as referenced, and Protect left no orphaned copy of the earlier XMP behind.
        Assert.Equal(0, report[HiddenInfoCategory.UnreferencedData].Count);
        var refused = await Assert.ThrowsAsync<SanitizeRefusedException>(() => _sut.SanitizeAsync(restricted, new SanitizeOptions(), ct));
        Assert.Equal(SanitizeRefusal.Encrypted, refused.Reason);
        Assert.False((await _sut.InspectAsync(Everything(), ct)).IsEncrypted);
    }

    [Fact]
    public async Task ACancelledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.InspectAsync(Everything(), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.SanitizeAsync(Everything(), new SanitizeOptions(), cts.Token));
    }

    // ── Metadata inside images ────────────────────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task APhotoMadeIntoAPdf_LosesItsCameraMetadata_AndLooksTheSame()
    {
        // "PDF from images" passes a JPEG through byte for byte, EXIF included; its orientation is applied by the page.
        var ct = TestContext.Current.CancellationToken;
        var photo = JpegWithMetadata(ImageFixtures.Jpeg(200, 100, c =>
        {
            c.Clear(SKColors.White);
            c.DrawRect(0, 0, 50, 50, new SKPaint { Color = SKColors.Red });
        }), orientation: 6);
        var pdf = (await new PdfImageImporter().CreatePdfAsync([new ImageInput("photo.jpg", () => photo)], new ImageImportOptions(), ct: ct)).Pdf;
        foreach (var marker in JpegMarkers) Assert.True(RawPdf.Contains(pdf, marker), marker);
        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Contains("image: EXIF XMP IPTC COM", report[HiddenInfoCategory.Metadata].Details);

        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        foreach (var marker in JpegMarkers) Assert.False(RawPdf.Contains(result.Pdf, marker), marker);
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.Equal(0, result.After[HiddenInfoCategory.Metadata].Count);
        // Same pixels: the page still turns the picture (the EXIF orientation was never the PDF's to apply).
        var renderer = new PdfiumRenderer();
        var before = await renderer.RenderPageAsync(pdf, 0, 72, ct);
        var after = await renderer.RenderPageAsync(result.Pdf, 0, 72, ct);
        Assert.True(before.Height > before.Width); // turned: 200x100 stored, shown upright
        Assert.Equal(before.Bgra, after.Bgra);
        // The image data itself is untouched: only the segments went.
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        var image = Assert.Single(Images(doc));
        Assert.Equal(ImageMetadata.StripJpeg(photo), image.Stream.Value);
    }

    [Fact(Timeout = Timeout)]
    public async Task ImageMetadataThatCantBeRemoved_IsFound_AndReportedAsLeft()
    {
        // A JPEG under Flate as well, and a JPEG 2000 file with an XML box: found, kept, and the outcome says so.
        var ct = TestContext.Current.CancellationToken;
        var jpeg = JpegWithMetadata(ImageFixtures.Jpeg(8, 8, c => c.Clear(SKColors.Blue)), orientation: 1);
        byte[] Box(string type, byte[] payload) => [0, 0, (byte)((payload.Length + 8) >> 8), (byte)(payload.Length + 8), .. Encoding.ASCII.GetBytes(type), .. payload];
        byte[] jp2 = [.. Box("jP  ", [0x0D, 0x0A, 0x87, 0x0A]), .. Box("ftyp", [.. "jp2 "u8, 0, 0, 0, 0, .. "jp2 "u8]),
            .. Box("xml ", [.. "<x>HISUIMARK_JPX_XML</x>"u8]), .. Box("jp2c", [0xFF, 0x4F, 0xFF, 0x90])]; // main header walked to its first tile part
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /XObject << /A 4 0 R /B 5 0 R >> >> >>")
            .Stream(4, "/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter [/FlateDecode /DCTDecode]", RawPdf.Deflate(jpeg), flate: false)
            .Stream(5, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /Filter /JPXDecode", jp2, flate: false)
            .Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Equal(2, report[HiddenInfoCategory.Metadata].Count);
        Assert.Contains("image: xml not checked", report[HiddenInfoCategory.Metadata].Details);
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.Equal(2, result.After[HiddenInfoCategory.Metadata].Count);
        Assert.True(RawPdf.Contains(result.Pdf, "HISUIMARK_JPX_XML")); // honest: still there, and said to be
    }

    [Fact]
    public void JpegStripping_KeepsWhatADecoderReads_AndStopsAtDamage()
    {
        byte[] Segment(byte marker, byte[] payload) => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];
        byte[] scan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0x3F, 0, 0x12, 0xFF, 0x00, 0x34, 0xFF, 0xD0, 0x56];
        byte[] jpeg = [0xFF, 0xD8, .. Segment(0xE0, [.. "JFIF\0"u8, 1, 1]), .. Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1]),
            .. Segment(0xEE, [.. "Adobe"u8, 0]), .. Segment(0xE2, [.. "MPF\0"u8, 9]), .. Segment(0xE1, [.. "Exif\0\0"u8, 7]),
            .. Segment(0xDB, [0, 1, 2]), .. scan, .. Segment(0xFE, [.. "between scans"u8]), .. scan, 0xFF, 0xD9, .. "second image"u8];
        byte[] expected = [0xFF, 0xD8, .. Segment(0xE0, [.. "JFIF\0"u8, 1, 1]), .. Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1]),
            .. Segment(0xEE, [.. "Adobe"u8, 0]), .. Segment(0xDB, [0, 1, 2]), .. scan, .. scan, 0xFF, 0xD9];

        Assert.Equal(["APP2", "EXIF", "COM", "trailing data"], ImageMetadata.InJpeg(jpeg));
        Assert.Equal(expected, ImageMetadata.StripJpeg(jpeg));
        Assert.Null(ImageMetadata.StripJpeg(expected)); // nothing left to remove
        // A length past the end: parsing stops there, nothing is read beyond the data, and what could not be walked
        // is reported as not checked (it may hold metadata), never as nothing.
        byte[] truncated = [0xFF, 0xD8, 0xFF, 0xE1, 0xFF, 0xFF, 1, 2];
        Assert.Equal(["not checked"], ImageMetadata.InJpeg(truncated));
        Assert.Equal(["not checked"], ImageMetadata.InJpeg([0xFF, 0xD8]));
        Assert.Equal(["not checked"], ImageMetadata.InJpeg2000([0, 0, 0, 1, (byte)'j', (byte)'P', 32, 32, 0, 0, 0, 0]));
    }

    // ── JPEG 2000: walked to its end, or not checked ──────────────────────────

    private static byte[] Jp2Box(string type, byte[] payload) =>
        [(byte)((payload.Length + 8) >> 24), (byte)((payload.Length + 8) >> 16), (byte)((payload.Length + 8) >> 8), (byte)(payload.Length + 8),
            .. Encoding.ASCII.GetBytes(type), .. payload];

    private static readonly byte[] Jp2Start = [.. Jp2Box("jP  ", [0x0D, 0x0A, 0x87, 0x0A]), .. Jp2Box("ftyp", [.. "jp2 "u8, 0, 0, 0, 0, .. "jp2 "u8])];

    public static TheoryData<string> UnwalkableJpeg2000s() => new() { "short-box", "box-past-end", "left-over", "no-signature", "header-stops", "codestream-stops" };

    private static byte[] UnwalkableJpeg2000(string kind) => kind switch
    {
        "short-box" => [.. Jp2Start, 0, 0, 0, 4, .. "xml "u8, .. "<x>HISUIMARK</x>"u8], // a length below its own header
        "box-past-end" => [.. Jp2Start, 0, 0, 0x10, 0, .. "jp2c"u8, 0xFF, 0x4F, 0xFF, 0x90],
        "left-over" => [.. Jp2Start, .. Jp2Box("jp2c", [0xFF, 0x4F, 0xFF, 0x90]), 1, 2, 3],
        "no-signature" => [.. "<x:xmpmeta>HISUIMARK</x:xmpmeta>"u8],
        // A main header with no first tile part: a marker segment then a byte that is no marker.
        "header-stops" => [.. Jp2Start, .. Jp2Box("jp2c", [0xFF, 0x4F, 0xFF, 0x51, 0, 2, 0x00, 0x64])],
        _ => [0xFF, 0x4F, 0xFF, 0x51, 0, 40], // a bare codestream cut inside a segment
    };

    [Theory]
    [MemberData(nameof(UnwalkableJpeg2000s))]
    public void AJpeg2000ThatCantBeWalkedToItsEnd_IsReportedAsNotChecked(string kind)
    {
        Assert.Equal("not checked", ImageMetadata.InJpeg2000(UnwalkableJpeg2000(kind))[^1]);
    }

    [Fact]
    public void AJpeg2000_IsNeverReportedClean_EvenWalkedToItsFirstTilePart()
    {
        // Comments in tile-part headers, boxes of other types and boxes nested in jp2h are never read: not checked.
        Assert.Equal(["not checked"], ImageMetadata.InJpeg2000([.. Jp2Start, .. Jp2Box("jp2c", [0xFF, 0x4F, 0xFF, 0x51, 0, 2, 0xFF, 0x90])]));
        Assert.Equal(["not checked"], ImageMetadata.InJpeg2000([0xFF, 0x4F, 0xFF, 0x90]));
        Assert.Equal(["COM", "not checked"], ImageMetadata.InJpeg2000([0xFF, 0x4F, 0xFF, 0x51, 0, 2, 0xFF, 0x64, 0, 4, 1, 2]));
        // A comment in a tile-part header, after SOT: a decoder skips it, this parser never reads it.
        byte[] tileComment = [0xFF, 0x4F, 0xFF, 0x90, 0, 10, 0, 0, 0, 0, 0, 0, 0, 1, 0xFF, 0x64, 0, 9, 0, 1, .. "HISUI"u8, 0xFF, 0x93, 0xFF, 0xD9];
        Assert.Equal(["not checked"], ImageMetadata.InJpeg2000(tileComment));
    }

    // ── The JFIF thumbnail ────────────────────────────────────────────────────

    /// <summary><paramref name="jpeg"/> with a JFIF segment that carries an 8×1 thumbnail whose bytes are a marker: a
    /// picture of the image as it was, which a decoder never shows.</summary>
    private static byte[] WithJfifThumbnail(byte[] jpeg)
    {
        var rest = jpeg[2] == 0xFF && jpeg[3] == 0xE0 ? jpeg[(4 + ((jpeg[4] << 8) | jpeg[5]))..] : jpeg[2..];
        byte[] payload = [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 8, 1, .. "HISUIMARK_JFIF_THUMBNAIL"u8]; // 24 bytes: 8×1 RGB
        return [0xFF, 0xD8, 0xFF, 0xE0, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload, .. rest];
    }

    [Fact(Timeout = Timeout)]
    public async Task AJfifThumbnail_IsRemoved_TheJfifHeaderKept_AndTheImageLooksTheSame()
    {
        var ct = TestContext.Current.CancellationToken;
        var jpeg = WithJfifThumbnail(ImageFixtures.Jpeg(16, 16, c => c.Clear(SKColors.Green)));
        Assert.Equal(["JFIF thumbnail"], ImageMetadata.InJpeg(jpeg));
        var stripped = ImageMetadata.StripJpeg(jpeg)!;
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE0, 0, 16, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0], stripped[..20]);
        Assert.Empty(ImageMetadata.InJpeg(stripped));

        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 5 0 R /Resources << /XObject << /A 4 0 R >> >> >>")
            .Stream(4, "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", jpeg, flate: false)
            .Stream(5, "", "q 100 0 0 100 0 0 cm /A Do Q")
            .Build(root: 1);
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Contains("image: JFIF thumbnail", result.Before[HiddenInfoCategory.Metadata].Details);
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_JFIF_THUMBNAIL"));
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.Metadata]);
        var renderer = new PdfiumRenderer();
        Assert.Equal((await renderer.RenderPageAsync(pdf, 0, 72, ct)).Bgra, (await renderer.RenderPageAsync(result.Pdf, 0, 72, ct)).Bgra);
    }

    /// <summary>JPEG data a decoder still reads but this parser can't walk to its end-of-image marker: bytes before the
    /// start marker (PDFium scans for it), stray bytes before a segment (libjpeg skips them), a 0xFF00 where a marker is
    /// due. Each hides an EXIF segment from a strict walk.</summary>
    public static TheoryData<string> UnwalkableJpegs() => new() { "before-soi", "stray-bytes", "ff00-marker" };

    private static byte[] UnwalkableJpeg(string kind)
    {
        byte[] Segment(byte marker, byte[] payload) => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];
        var exif = Segment(0xE1, [.. "Exif\0\0"u8, .. "HISUIMARK_HIDDEN_EXIF"u8]);
        byte[] scan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0x3F, 0, 0x12, 0x34, 0xFF, 0xD9];
        return kind switch
        {
            "before-soi" => [0x00, 0x0A, 0xFF, 0xD8, .. exif, .. scan],
            "stray-bytes" => [0xFF, 0xD8, 0x0D, 0x0A, .. exif, .. scan],
            // Read as a segment of length 0x0040, it would cover the EXIF segment that follows.
            _ => [0xFF, 0xD8, 0xFF, 0x00, 0x00, 0x40, .. exif, .. new byte[0x40], .. scan],
        };
    }

    [Theory]
    [MemberData(nameof(UnwalkableJpegs))]
    public void AJpegThatCantBeWalkedToItsEnd_IsReportedAsNotChecked(string kind)
    {
        var jpeg = UnwalkableJpeg(kind);

        Assert.Contains("not checked", ImageMetadata.InJpeg(jpeg));
        // Whatever is stripped, the result is still reported, so no outcome can claim it gone.
        Assert.Contains("not checked", ImageMetadata.InJpeg(ImageMetadata.StripJpeg(jpeg) ?? jpeg));
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(UnwalkableJpegs))]
    public async Task AnImageWhoseMetadataCantBeChecked_IsNeverReportedAsRemoved(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /XObject << /A 4 0 R >> >> >>")
            .Stream(4, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode",
                UnwalkableJpeg(kind), flate: false)
            .Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Contains("image: not checked", report[HiddenInfoCategory.Metadata].Details);
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.Metadata]);
    }

    private static IEnumerable<PdfDictionary> Images(PdfDocument doc) =>
        doc.Internals.GetAllObjects().OfType<PdfDictionary>().Where(d => d.Elements.GetName("/Subtype") == "/Image");

    // ── The file identifier ───────────────────────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task RemovingMetadata_GivesTheFileANewIdentifier()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = await new PdfMetadataService().WriteAsync(PdfFixtureBuilder.Create(1), new Model.PdfMetadata { Author = "Ada" }, ct);
        var original = FirstId(pdf);
        Assert.NotEmpty(original);

        var kept = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Links), ct);
        var fresh = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Equal(original, FirstId(kept.Pdf)); // the identifier is the file's, kept unless metadata goes
        Assert.NotEqual(original, FirstId(fresh.Pdf));
        Assert.NotEmpty(FirstId(fresh.Pdf));
    }

    [Fact(Timeout = Timeout)]
    public async Task AFileIdentifier_CountsAsMetadata_EvenWithNoOtherMetadata()
    {
        // The identifier links a copy to its source: a file with nothing else must still offer Metadata for removal.
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Build(root: 1, trailer: "/ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>]");
        var original = FirstId(pdf);
        Assert.NotEmpty(original);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Equal(["ID"], report[HiddenInfoCategory.Metadata].Details);
        Assert.Equal(1, report[HiddenInfoCategory.Metadata].Count);

        var removed = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);
        Assert.NotEqual(original, FirstId(removed.Pdf));
        Assert.Equal(SanitizeOutcome.Removed, removed.Outcomes[HiddenInfoCategory.Metadata]); // the fresh one is not the source's
        Assert.Equal(0, removed.After[HiddenInfoCategory.Metadata].Count);

        var kept = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Links), ct);
        Assert.Equal(original, FirstId(kept.Pdf));
        Assert.Contains("ID", kept.After[HiddenInfoCategory.Metadata].Details); // still there, and said to be
    }

    private static string FirstId(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return doc.Internals.FirstDocumentID;
    }

    // ── Content outside the visible page area ─────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task ContentOutsideTheCropBox_IsFound_TheMediaBoxCut_AndReportedAsStillInTheFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 2 /CropBox [0 0 300 150] >>") // inherited by page 3
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>")
            .Stream(4, "", "BT /F1 12 Tf 20 100 Td (Visible) Tj ET BT /F1 12 Tf 20 250 Td (HISUIMARK_CROPPED_AWAY) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Obj(6, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 150] >>") // crop = media: nothing hidden
            .Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Equal(1, report[HiddenInfoCategory.OutsideVisibleArea].Count);
        Assert.Equal(["300×150 of 300×300 pt"], report[HiddenInfoCategory.OutsideVisibleArea].Details);

        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.OutsideVisibleArea), ct);

        Assert.Equal(0, result.After[HiddenInfoCategory.OutsideVisibleArea].Count);
        // Not "removed": the operators are still in the content stream, and the outcome must not claim otherwise.
        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.OutsideVisibleArea]);
        Assert.True(RawPdf.Contains(result.Pdf, "HISUIMARK_CROPPED_AWAY"));
        var sizes = await new PdfiumRenderer().GetPageSizesAsync(result.Pdf, ct);
        Assert.All(sizes, size => Assert.Equal(150, size.Height, 1));
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(150, doc.Pages[0].MediaBox.Height, 1); // no tool shows the area outside any more
    }

    // ── XFA ───────────────────────────────────────────────────────────────────

    private static byte[] XfaForm(string xfa) => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] /XFA 4 0 R >> >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
        .Stream(4, "", xfa)
        .Build(root: 1);

    [Fact(Timeout = Timeout)]
    public async Task XfaScripts_GoOnlyWithTheFormFields_AndAreReportedAsLeftOtherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        var scripted = XfaForm("<xdp><template><field name=\"HISUIMARK_XFA_FIELD\"/><script>HISUIMARK_XFA_SCRIPT</script></template></xdp>");
        var report = await _sut.InspectAsync(scripted, ct);
        Assert.True(report.XfaScript);
        Assert.Contains("XFA script", report[HiddenInfoCategory.JavaScriptAndActions].Details);

        var jsOnly = await _sut.SanitizeAsync(scripted, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.JavaScriptAndActions), ct);
        Assert.True(RawPdf.Contains(jsOnly.Pdf, "HISUIMARK_XFA_FIELD")); // the form is not dropped behind the user's back
        Assert.Equal(SanitizeOutcome.PartlyRemoved, jsOnly.Outcomes[HiddenInfoCategory.JavaScriptAndActions]);
        Assert.Equal(["XFA script"], jsOnly.After[HiddenInfoCategory.JavaScriptAndActions].Details);

        var both = await _sut.SanitizeAsync(scripted, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.JavaScriptAndActions, HiddenInfoCategory.FormFields), ct);
        Assert.False(RawPdf.Contains(both.Pdf, "HISUIMARK_XFA_SCRIPT"));
        Assert.Equal(SanitizeOutcome.Removed, both.Outcomes[HiddenInfoCategory.JavaScriptAndActions]);

        // No script: removing JavaScript leaves the XFA form alone.
        var plain = XfaForm("<xdp><template><field name=\"HISUIMARK_XFA_FIELD\"/></template></xdp>");
        Assert.False((await _sut.InspectAsync(plain, ct)).XfaScript);
        var kept = await _sut.SanitizeAsync(plain, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.JavaScriptAndActions), ct);
        Assert.True(RawPdf.Contains(kept.Pdf, "HISUIMARK_XFA_FIELD"));
        Assert.Equal(["AcroForm", "XFA"], kept.After[HiddenInfoCategory.FormFields].Details);
        Assert.Equal(SanitizeOutcome.NothingFound, kept.Outcomes[HiddenInfoCategory.JavaScriptAndActions]);
    }

    // ── Decompression bombs ───────────────────────────────────────────────────

    /// <summary>A Flate stream of <paramref name="megabytes"/> MB of zeros (about 1/1000 of that compressed), written
    /// without ever holding the inflated data.</summary>
    private static byte[] ZeroBomb(int megabytes)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < megabytes; i++) z.Write(chunk);
        }
        return ms.ToArray();
    }

    public static TheoryData<string> BombPlaces() => new() { "xmp", "xfa" };

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(BombPlaces))]
    public void ADecompressionBomb_IsInspectedWithinAMemoryBound(string place)
    {
        var bomb = ZeroBomb(512);
        var pdf = new RawPdf()
            .Obj(1, place == "xmp"
                ? "<< /Type /Catalog /Pages 2 0 R /Metadata 4 0 R >>"
                : "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] /XFA 4 0 R >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Stream(4, (place == "xmp" ? "/Type /Metadata /Subtype /XML " : "") + "/Filter /FlateDecode", bomb, flate: false)
            .Build(root: 1);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var report = PdfSanitizer.Inspect(pdf, TestContext.Current.CancellationToken);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        // 512 MB inflated would be allocated at least once; the bound is far below that.
        Assert.True(allocated < 48L * 1024 * 1024, $"{allocated / (1024 * 1024)} MB allocated");
        if (place == "xmp") Assert.Contains("XMP (document)", report[HiddenInfoCategory.Metadata].Details); // not proven the writer's
        else Assert.Contains("XFA (not checked)", report[HiddenInfoCategory.JavaScriptAndActions].Details); // not proven script-free
    }

    // ── Hostile structures: every walk ends ────────────────────────────────────

    public static TheoryData<string> HostileKinds() => new() { "outline-loop", "names-loop", "next-loop", "array-self", "annots-loop" };

    private static byte[] Hostile(string kind) => kind switch
    {
        "outline-loop" => CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /Outlines 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>",
            "<< /Type /Outlines /First 5 0 R /Last 6 0 R >>",
            "<< /Title (A) /Parent 4 0 R /Next 6 0 R /First 6 0 R >>",
            "<< /Title (B) /Parent 5 0 R /Next 5 0 R /Prev 5 0 R /First 5 0 R >>"),
        "names-loop" => CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /Names << /JavaScript 4 0 R /EmbeddedFiles 4 0 R >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>",
            "<< /Kids [4 0 R 5 0 R] >>",
            "<< /Kids [4 0 R] /Names [(x) << /S /JavaScript /JS (1) >>] >>"),
        "next-loop" => CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /OpenAction 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /AA << /O 5 0 R >> >>",
            "<< /S /JavaScript /JS (a) /Next 5 0 R >>",
            "<< /S /JavaScript /JS (b) /Next [4 0 R 5 0 R] >>"),
        "array-self" => CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /PieceInfo << /X << /Private 4 0 R >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>",
            "[4 0 R 1 0 R 4 0 R]"),
        _ => CyclicStructureTests.Pdf( // annots-loop: a popup and its parent point at each other, an annotation at itself
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Annots [4 0 R 5 0 R 6 0 R] >>",
            "<< /Type /Annot /Subtype /Text /Rect [0 0 10 10] /Popup 5 0 R /IRT 4 0 R >>",
            "<< /Type /Annot /Subtype /Popup /Rect [0 0 10 10] /Parent 4 0 R >>",
            "<< /Type /Annot /Subtype /Link /Rect [0 0 10 10] /A << /S /GoTo /D [3 0 R /Fit] /Next 7 0 R >> >>",
            "<< /S /Launch /F (x.exe) /Next 7 0 R >>"),
    };

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(HostileKinds))]
    public async Task HostileLoops_End_AndEverythingChosenIsGone(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var report = await _sut.InspectAsync(Hostile(kind), ct);
        Assert.Contains(report.Findings, f => f.Count > 0);

        var result = await _sut.SanitizeAsync(Hostile(kind), Choose(FormFieldRemoval.Remove, Removable), ct);

        Assert.All(Removable, c => Assert.Equal(0, result.After[c].Count));
        Assert.DoesNotContain(SanitizeOutcome.PartlyRemoved, result.Outcomes.Values);
    }

    // ── Values of an unexpected type ──────────────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task APortfolioSortedByTwoFields_IsInspectedAndSanitized()
    {
        // /Sort /S may be a name or an array of names (ISO 32000-1, 12.3.5): legal, and found in real portfolios.
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(a.txt) 4 0 R] >> >> " +
                    "/Collection << /Type /Collection /View /D /Sort << /S [/Name /Size] /A [true false] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Obj(4, "<< /Type /Filespec /F (a.txt) /UF (a.txt) /EF << /F 5 0 R >> >>")
            .Stream(5, "/Type /EmbeddedFile", "HISUIMARK_PORTFOLIO_FILE")
            .Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Equal(2, report[HiddenInfoCategory.EmbeddedFiles].Count); // the file, the portfolio
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, Removable), ct);

        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.EmbeddedFiles]);
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_PORTFOLIO_FILE"));
    }

    [Fact(Timeout = Timeout)]
    public async Task NamesOfTheWrongType_AreReadAsNoName_AndNothingThrows()
    {
        // Every key the sanitizer reads as a name (/S, /Type, /Subtype, /Filter, /BaseState, /PageMode), holding a number,
        // a string, an array or a dictionary instead: a hostile file must still be inspected and sanitized.
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /PageMode 3 /Outlines 10 0 R " +
                    "/OCProperties << /OCGs [12 0 R] /D << /BaseState [/OFF] /OFF [12 0 R] >> >> " +
                    "/Names << /JavaScript << /Names [(x) << /S (JavaScript) /JS (HISUIMARK_JS_STRING_S) >>] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Annots [4 0 R 5 0 R 6 0 R] /Thumb 7 0 R " +
                    "/AA << /O << /Type [/Action] /S 1 >> >> /Resources << /XObject << /I 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Annot /Subtype 5 /Rect [0 0 10 10] /Contents (HISUIMARK_NUMBER_SUBTYPE) >>")
            .Obj(5, "<< /Type /Annot /Subtype /Link /Rect [0 0 10 10] /A << /S [/URI] /URI (https://example.invalid/) >> >>")
            .Obj(6, "<< /Type /Annot /Subtype (Text) /Rect [0 0 10 10] /A << /Type 2 /S << >> >> >>")
            .Stream(7, "/Type 7 /Subtype [/Image] /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", "T")
            .Stream(8, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter << /F /DCTDecode >>", "I", flate: false)
            .Obj(10, "<< /Type (Outlines) /First 11 0 R /Last 11 0 R /Count 1 >>")
            .Obj(11, "<< /Title (B) /Parent 10 0 R /A << /S 3 /D [3 0 R /Fit] >> >>")
            .Obj(12, "<< /Type 12 /Name (L) >>")
            .Obj(13, "<< /Type [/ObjStm] /Secret (HISUIMARK_ORPHAN_TYPED) >>")
            .Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Contains("JS", report[HiddenInfoCategory.JavaScriptAndActions].Details);
        Assert.Equal(1, report[HiddenInfoCategory.Links].Count);
        Assert.Equal(2, report[HiddenInfoCategory.Annotations].Count); // /Subtype 5 and (Text): annotations all the same
        Assert.Equal(1, report[HiddenInfoCategory.UnreferencedData].Count);
        Assert.Equal(["image: not checked"], report[HiddenInfoCategory.Metadata].Details); // a /Filter that is no name

        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, Removable), ct);

        Assert.All(Removable.Where(c => c != HiddenInfoCategory.Metadata), c => Assert.Equal(0, result.After[c].Count));
        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.Metadata]); // the image is kept, unchecked
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_NUMBER_SUBTYPE"));
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_JS_STRING_S"));
        Assert.False(RawPdf.Contains(result.Pdf, "HISUIMARK_ORPHAN_TYPED"));
    }

    /// <summary>
    /// Every place a hostile file can hide something behind a value of an unexpected form: an annotation's or a widget's
    /// /Subtype, an image's or an XFA form's /Filter, a crop box coordinate, a page's /Type. Each in its direct form, as an
    /// indirect object (PDFsharp reads those as PdfNameObject, PdfIntegerObject…), and of the wrong type or missing. The
    /// outcome is always honest: gone and said so, or said to be left (PartlyRemoved), or refused with a clear error;
    /// never "nothing found" or "removed" for something still there.
    /// </summary>
    public static TheoryData<string, string> Carriers() => new()
    {
        { "annotation", "direct" }, { "annotation", "indirect" }, { "annotation", "string" }, { "annotation", "number" }, { "annotation", "missing" },
        { "widget", "direct" }, { "widget", "indirect" }, { "widget", "string" }, { "widget", "number" }, { "widget", "missing" },
        { "image-filter", "direct" }, { "image-filter", "indirect" }, { "image-filter", "indirect-in-array" }, { "image-filter", "string" }, { "image-filter", "dictionary" },
        { "xfa-filter", "direct" }, { "xfa-filter", "indirect" }, { "xfa-filter", "string" },
        { "crop-number", "direct" }, { "crop-number", "indirect" }, { "crop-number", "string" },
        { "crop-first-coordinate", "string" },
        { "media-missing", "missing" }, { "media-missing", "string" }, { "media-missing", "empty" },
        { "page-type", "direct" }, { "page-type", "indirect" }, { "page-type", "missing" }, { "page-type", "string" },
    };

    private const string Carried = "HISUIMARK_CARRIED";

    /// <param name="Gone">Markers the removal must leave nowhere in the output.</param>
    /// <param name="BeforeDetail">A detail the inspection of the input must list.</param>
    /// <param name="PageHeight">The page height PDFium shows, before and after: the visible area found is the one shown.</param>
    private sealed record CarrierCase(byte[] Pdf, HiddenInfoCategory Category, SanitizeOutcome? Expected, string[] Gone,
        string? BeforeDetail = null, double? PageHeight = null);

    private static CarrierCase Carrier(string carrier, string form)
    {
        // The value under test, in the requested form; object 9 holds it when it is indirect.
        string Value(string direct, string wrong) => form switch
        {
            "direct" => direct,
            "indirect" => "9 0 R",
            "indirect-in-array" => "[9 0 R]",
            "missing" => "",
            "dictionary" => "<< /F " + direct + " >>",
            _ => wrong,
        };
        RawPdf Base(string catalogExtra = "", string pageExtra = "", string pageType = "/Type /Page", string media = "/MediaBox [0 0 300 300]") => new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< {pageType} /Parent 2 0 R {media} {pageExtra} >>");
        const string drawnOutside = $"BT /F1 12 Tf 20 250 Td ({Carried}) Tj ET";
        const string font = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
        switch (carrier)
        {
            case "annotation":
            {
                var raw = Base(pageExtra: "/Annots [4 0 R]")
                    .Obj(4, $"<< /Type /Annot {(form == "missing" ? "" : "/Subtype " + Value("/Text", form == "number" ? "5" : "(Text)"))} /Rect [0 0 10 10] /Contents ({Carried}) >>");
                if (form == "indirect") raw.Obj(9, "/Text");
                return new(raw.Build(root: 1), HiddenInfoCategory.Annotations, SanitizeOutcome.Removed, [Carried]);
            }
            case "widget":
            {
                var raw = Base(catalogExtra: "/AcroForm << /Fields [4 0 R] >>", pageExtra: "/Annots [4 0 R]")
                    .Obj(4, $"<< /Type /Annot {(form == "missing" ? "" : "/Subtype " + Value("/Widget", form == "number" ? "5" : "(Widget)"))} " +
                            $"/FT /Tx /T (field) /V ({Carried}) /Rect [0 0 10 10] /P 3 0 R >>");
                if (form == "indirect") raw.Obj(9, "/Widget");
                return new(raw.Build(root: 1), HiddenInfoCategory.FormFields, SanitizeOutcome.Removed, [Carried]);
            }
            case "image-filter":
            {
                var jpeg = JpegWithMetadata(ImageFixtures.Jpeg(8, 8, c => c.Clear(SKColors.Blue)), orientation: 1);
                var raw = Base(pageExtra: "/Resources << /XObject << /A 4 0 R >> >>")
                    .Stream(4, "/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter "
                               + Value("/DCTDecode", "(DCTDecode)"), jpeg, flate: false);
                if (form.StartsWith("indirect", StringComparison.Ordinal)) raw.Obj(9, "/DCTDecode");
                var readable = form is "direct" or "indirect" or "indirect-in-array";
                // The JPEG's own metadata segments are what goes; a filter that is no name: the data can't be checked,
                // so it is kept and said to be.
                return readable
                    ? new(raw.Build(root: 1), HiddenInfoCategory.Metadata, SanitizeOutcome.Removed, JpegMarkers, BeforeDetail: "image: EXIF XMP IPTC COM")
                    : new(raw.Build(root: 1), HiddenInfoCategory.Metadata, SanitizeOutcome.PartlyRemoved, [], BeforeDetail: "image: not checked");
            }
            case "xfa-filter":
            {
                var xfa = RawPdf.Deflate(Encoding.ASCII.GetBytes($"<xdp><template><script>{Carried}</script></template></xdp>"));
                var raw = Base(catalogExtra: "/AcroForm << /Fields [] /XFA 4 0 R >>")
                    .Stream(4, "/Filter " + Value("/FlateDecode", "(FlateDecode)"), xfa, flate: false);
                if (form == "indirect") raw.Obj(9, "/FlateDecode");
                // JavaScript only: the XFA form stays, and its script (found, or not checkable) is said to be left.
                return new(raw.Build(root: 1), HiddenInfoCategory.JavaScriptAndActions, SanitizeOutcome.PartlyRemoved, []);
            }
            case "crop-number":
            {
                var raw = Base(pageExtra: $"/CropBox [0 0 300 {Value("150", "(150)")}] /Contents 5 0 R /Resources << /Font << /F1 6 0 R >> >>")
                    .Stream(5, "", drawnOutside)
                    .Obj(6, font);
                if (form == "indirect") raw.Obj(9, "150");
                // PDFium reads a coordinate that is no number as 0: [0 0 300 0] is an empty crop box, no crop at all.
                return form == "string"
                    ? new(raw.Build(root: 1), HiddenInfoCategory.OutsideVisibleArea, SanitizeOutcome.NothingFound, [], PageHeight: 300)
                    : new(raw.Build(root: 1), HiddenInfoCategory.OutsideVisibleArea, SanitizeOutcome.PartlyRemoved, [], PageHeight: 150);
            }
            case "crop-first-coordinate":
            {
                // [(x) 0 300 150] is [0 0 300 150] to PDFium: the top half of the page is hidden.
                var raw = Base(pageExtra: "/CropBox [(x) 0 300 150] /Contents 5 0 R /Resources << /Font << /F1 6 0 R >> >>")
                    .Stream(5, "", drawnOutside)
                    .Obj(6, font);
                return new(raw.Build(root: 1), HiddenInfoCategory.OutsideVisibleArea, SanitizeOutcome.PartlyRemoved, [], PageHeight: 150);
            }
            case "media-missing":
            {
                // No media box, one that is no array, or an empty one: PDFium takes US Letter, and the crop box cuts it.
                var media = form switch { "missing" => "", "string" => "/MediaBox (300)", _ => "/MediaBox [0 0 0 0]" };
                var raw = Base(media: media, pageExtra: "/CropBox [0 0 300 150] /Contents 5 0 R /Resources << /Font << /F1 6 0 R >> >>")
                    .Stream(5, "", "BT /F1 12 Tf 20 700 Td (" + Carried + ") Tj ET")
                    .Obj(6, font);
                return new(raw.Build(root: 1), HiddenInfoCategory.OutsideVisibleArea, SanitizeOutcome.PartlyRemoved, [], PageHeight: 150);
            }
            default: // page-type
            {
                var raw = Base(pageExtra: "/CropBox [0 0 300 150] /Contents 5 0 R /Resources << /Font << /F1 6 0 R >> >>",
                        pageType: form == "missing" ? "" : "/Type " + Value("/Page", "(Page)"))
                    .Stream(5, "", drawnOutside)
                    .Obj(6, font);
                if (form == "indirect") raw.Obj(9, "/Page");
                // A page-tree node whose /Type is no name: PDFsharp can't open the file for changes (refused, null).
                return new(raw.Build(root: 1), HiddenInfoCategory.OutsideVisibleArea,
                    form == "string" ? null : SanitizeOutcome.PartlyRemoved, []);
            }
        }
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Carriers))]
    public async Task EveryCarrier_InEveryForm_IsFound_AndItsOutcomeIsHonest(string carrier, string form)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, category, expected, gone, beforeDetail, pageHeight) = Carrier(carrier, form);
        var report = await _sut.InspectAsync(pdf, ct);
        if (expected != SanitizeOutcome.NothingFound) Assert.True(report[category].Count > 0, $"{category} not found");
        if (beforeDetail is not null) Assert.Contains(beforeDetail, report[category].Details);
        if (carrier == "xfa-filter") Assert.True(report.XfaScript);
        var renderer = new PdfiumRenderer();
        if (pageHeight is { } height) Assert.Equal(height, Assert.Single(await renderer.GetPageSizesAsync(pdf, ct)).Height, 1);

        if (expected is not { } outcome)
        {
            var error = await Assert.ThrowsAsync<SanitizeRefusedException>(() => _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, category), ct));
            Assert.Equal(SanitizeRefusal.StructureDamaged, error.Reason);
            return;
        }
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, category), ct);

        Assert.Equal(outcome, result.Outcomes[category]);
        foreach (var marker in gone) Assert.False(RawPdf.Contains(result.Pdf, marker), marker);
        if (outcome == SanitizeOutcome.Removed) Assert.Equal(0, result.After[category].Count);
        if (category == HiddenInfoCategory.OutsideVisibleArea && outcome == SanitizeOutcome.PartlyRemoved)
            Assert.Equal(0, result.After[category].Count); // cut to the visible area; the operators stay
        if (pageHeight is { } shown) Assert.Equal(shown, Assert.Single(await renderer.GetPageSizesAsync(result.Pdf, ct)).Height, 1);
    }

    [Fact(Timeout = Timeout)]
    public async Task FlatteningAFieldWithAWrongTypedSubtype_RemovesItWithItsValue()
    {
        // The form service reads a /Subtype that is no name as absent: not a widget, so nothing of it is drawn (no viewer
        // shows it either), and the field goes with the rest of the form.
        var (pdf, _, _, _, _, _) = Carrier("widget", "string");

        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Flatten, HiddenInfoCategory.FormFields), TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(result.Pdf, Carried));
        Assert.Equal(0, result.After[HiddenInfoCategory.FormFields].Count);
        Assert.Equal(SanitizeOutcome.Removed, result.Outcomes[HiddenInfoCategory.FormFields]);
    }

    private static byte[] WithInfo(string info) => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
        .Obj(4, info)
        .Build(root: 1, info: 4);

    [Theory(Timeout = Timeout)]
    [InlineData("[(HISUIMARK_INFO_IN_ARRAY)]")]
    [InlineData("42")]
    public async Task AnInfoThatIsNoDictionary_IsInspected_AndRefusedWithAClearError(string info)
    {
        // PDFsharp casts /Info to a dictionary on every access, also inside PdfReader.Open for changes: such a file can be
        // inspected (Import mode) but not rewritten. The refusal says why, before any work, instead of a cast failure.
        var ct = TestContext.Current.CancellationToken;
        var pdf = WithInfo(info);

        var report = await _sut.InspectAsync(pdf, ct);

        Assert.True(report.InfoDamaged);
        Assert.Equal(1, report[HiddenInfoCategory.UnreferencedData].Count); // what it holds: an object nothing refers to
        Assert.DoesNotContain(report[HiddenInfoCategory.Metadata].Details, d => d.Contains("HISUIMARK", StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<SanitizeRefusedException>(() => _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, Removable), ct));
        Assert.Equal(SanitizeRefusal.InfoDamaged, error.Reason);
        Assert.Contains("/Info", error.Message);
    }

    [Fact(Timeout = Timeout)]
    public async Task DocumentInformationEntriesOfTheWrongType_AreInspectedAndSanitized()
    {
        // Every save writes an XMP packet from /Info, reading its text entries as strings and its dates as dates.
        var ct = TestContext.Current.CancellationToken;
        var pdf = WithInfo("<< /Title 5 /Author [(HISUIMARK_INFO_IN_ARRAY)] /Subject null /CreationDate 7 /ModDate << >> /Keywords (kept) >>");

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.False(report.InfoDamaged);
        var all = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, Removable), ct);
        var linksOnly = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Links), ct);

        Assert.All(Removable, c => Assert.Equal(0, all.After[c].Count));
        Assert.False(RawPdf.Contains(all.Pdf, "HISUIMARK_INFO_IN_ARRAY"));
        // Metadata not chosen: what can be written stays; a value PDFsharp can't write goes (never kept by mistake).
        Assert.False(RawPdf.Contains(linksOnly.Pdf, "HISUIMARK_INFO_IN_ARRAY"));
        Assert.Contains("Keywords: kept", linksOnly.After[HiddenInfoCategory.Metadata].Details);
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(CyclicStructureTests.Kinds), MemberType = typeof(CyclicStructureTests))]
    public async Task LoopingFieldTrees_End_WhenFlattenedOrRemoved(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var mode in new[] { FormFieldRemoval.Flatten, FormFieldRemoval.Remove })
        {
            var result = await _sut.SanitizeAsync(CyclicStructureTests.CyclicForm(kind), Choose(mode, HiddenInfoCategory.FormFields), ct);
            Assert.Equal(0, result.After[HiddenInfoCategory.FormFields].Count);
        }
    }

    [Fact(Timeout = Timeout)]
    public async Task DirectNestingDeeperThanTheLimit_EndsAndIsReportedIncomplete()
    {
        var deep = new string('[', 400) + "(HISUIMARK_DEEP)" + new string(']', 400);
        var pdf = CyclicStructureTests.Pdf(
            $"<< /Type /Catalog /Pages 2 0 R /PieceInfo << /X << /Private {deep} >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");

        var report = await _sut.InspectAsync(pdf, TestContext.Current.CancellationToken);

        Assert.True(report[HiddenInfoCategory.PrivateData].Incomplete);
        Assert.Equal(1, report[HiddenInfoCategory.PrivateData].Count);
    }

    // ── The trailer ───────────────────────────────────────────────────────────

    /// <summary>A classic-xref file whose trailer carries what Acrobat and tracking tools put there: a checksum, a
    /// string, and references to an XMP stream, an embedded file stream and an object that claims to be structure.</summary>
    private static byte[] TrailerCarrier() => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
        .Stream(4, "/Type /Metadata /Subtype /XML", "<x:xmpmeta><dc>HISUIMARK_TRAILER_XMP</dc></x:xmpmeta>")
        .Stream(5, "/Type /EmbeddedFile", "HISUIMARK_TRAILER_FILE")
        .Obj(6, "<< /Linearized 1 /Secret (HISUIMARK_TRAILER_LINEARIZED) >>")
        .BuildClassic(root: 1, trailer: "/DocChecksum /HISUIMARKCHECKSUM0123456789ABCDEF /Tracker (HISUIMARK_TRAILER_STRING) /X 4 0 R /Y 6 0 R /Z 5 0 R");

    private static readonly string[] TrailerMarkers =
        ["HISUIMARKCHECKSUM", "HISUIMARK_TRAILER_STRING", "HISUIMARK_TRAILER_XMP", "HISUIMARK_TRAILER_FILE", "HISUIMARK_TRAILER_LINEARIZED"];

    [Fact(Timeout = Timeout)]
    public async Task TrailerEntries_AreMetadata_AndWhatTheyReferToIsInspected()
    {
        // PDFsharp writes a classic trailer back with every key it has and keeps what it refers to.
        var ct = TestContext.Current.CancellationToken;
        var pdf = TrailerCarrier();
        var kept = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Links), ct);
        Assert.All(TrailerMarkers, m => Assert.True(RawPdf.Contains(kept.Pdf, m), m)); // so it is there to be found

        var report = await _sut.InspectAsync(pdf, ct);
        foreach (var key in new[] { "DocChecksum", "Tracker", "X", "Y", "Z" })
            Assert.Contains($"trailer: {key}", report[HiddenInfoCategory.Metadata].Details);
        Assert.Contains("XMP (object)", report[HiddenInfoCategory.Metadata].Details);
        Assert.Equal(1, report[HiddenInfoCategory.EmbeddedFiles].Count);
        Assert.Equal(0, report[HiddenInfoCategory.UnreferencedData].Count); // the trailer refers to them
        Assert.Contains("trailer: Tracker", kept.After[HiddenInfoCategory.Metadata].Details); // kept, and said to be

        var metadata = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);
        Assert.All(TrailerMarkers, m => Assert.False(RawPdf.Contains(metadata.Pdf, m), m));
        Assert.Equal(SanitizeOutcome.Removed, metadata.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.Equal(0, metadata.After[HiddenInfoCategory.Metadata].Count);

        // An embedded file only the trailer refers to is an embedded file: found, and gone when they are removed.
        var files = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.EmbeddedFiles), ct);
        Assert.False(RawPdf.Contains(files.Pdf, "HISUIMARK_TRAILER_FILE"));
        Assert.Equal(SanitizeOutcome.Removed, files.Outcomes[HiddenInfoCategory.EmbeddedFiles]);
        Assert.Contains("trailer: Tracker", files.After[HiddenInfoCategory.Metadata].Details);
    }

    [Fact(Timeout = Timeout)]
    public async Task ATrailerReferenceToAnEarlierRevisionsObject_IsFollowed_AndNeverWrittenDangling()
    {
        // The newest trailer is read before the section that defines object 4: PDFsharp leaves that reference unlinked.
        var ct = TestContext.Current.CancellationToken;
        var first = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Stream(4, "/Type /Metadata /Subtype /XML", "<x:xmpmeta><dc>HISUIMARK_TRAILER_XMP</dc></x:xmpmeta>")
            .BuildClassic(root: 1);
        var pdf = RawPdf.UpdateClassic(first, root: 1, info: 5, trailer: "/X 4 0 R", (5, "<< /Title (t) >>"));

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Contains("XMP (object)", report[HiddenInfoCategory.Metadata].Details);

        var links = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Links), ct);
        var metadata = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Equal(SanitizeOutcome.Removed, metadata.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.False(RawPdf.Contains(metadata.Pdf, "HISUIMARK_TRAILER_XMP"));
        using var doc = PdfReader.Open(new MemoryStream(links.Pdf), PdfDocumentOpenMode.Import);
        Assert.Null(PdfSanitizer.TrailerOf(doc, forChanges: false)!.Elements["/X"]); // an unmatched placeholder is not written
    }

    [Fact]
    public void TheTrailer_IsReadThroughPdfSharpsInternals()
    {
        // Fails when a PDFsharp update renames or removes PdfDocument.Trailer: the trailer would then go unchecked.
        Assert.NotNull(PdfSanitizer.TrailerProperty);
        using var doc = PdfReader.Open(new MemoryStream(TrailerCarrier()), PdfDocumentOpenMode.Import);
        var trailer = PdfSanitizer.TrailerOf(doc, forChanges: false);
        Assert.NotNull(trailer);
        Assert.True(trailer.Elements.ContainsKey("/Tracker"));
    }

    [Fact(Timeout = Timeout)]
    public void ATrailerThatCantBeRead_IsReportedNotChecked()
    {
        var report = PdfSanitizer.Inspect(TrailerCarrier(), TestContext.Current.CancellationToken, trailerOf: _ => null);

        Assert.Contains("trailer: not checked", report[HiddenInfoCategory.Metadata].Details);
        // What only the trailer refers to is unseen: counted as unreferenced (the /Linearized one is not, as structure),
        // and the trailer itself keeps the outcome from ever being "removed".
        Assert.Equal(2, report[HiddenInfoCategory.UnreferencedData].Count);
    }

    // ── Walks that stop at their bound ────────────────────────────────────────

    public static TheoryData<string> DeepPageStructures() => new() { "kids", "parent" };

    /// <summary>A page whose crop box hides half of it, beyond the depth the walks follow: at the bottom of a page tree
    /// deeper than that (and with no /Type, so only the tree finds it), or under a /Parent chain longer than that whose
    /// far end holds the crop box.</summary>
    private static byte[] DeepPages(string kind)
    {
        const int levels = PdfTreeWalk.MaxDepth + 44;
        var raw = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        if (kind == "kids")
        {
            for (var n = 2; n < 2 + levels; n++)
                raw.Obj(n, $"<< /Type /Pages /Kids [{n + 1} 0 R] /Count 1 {(n > 2 ? $"/Parent {n - 1} 0 R" : "")} >>");
            raw.Obj(2 + levels, $"<< /Parent {1 + levels} 0 R /MediaBox [0 0 300 300] /CropBox [0 0 300 150] >>");
        }
        else
        {
            raw.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, "<< /Type /Page /Parent 4 0 R /MediaBox [0 0 300 300] >>");
            for (var n = 4; n < 4 + levels; n++) raw.Obj(n, $"<< /Type /Pages /Parent {n + 1} 0 R >>");
            raw.Obj(4 + levels, "<< /Type /Pages /CropBox [0 0 300 150] >>");
        }
        return raw.Build(root: 1);
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(DeepPageStructures))]
    public async Task APageStructureDeeperThanTheWalks_IsReportedIncomplete_NeverNothingFound(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = DeepPages(kind);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.True(report[HiddenInfoCategory.OutsideVisibleArea].Incomplete);
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.OutsideVisibleArea), ct);

        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.OutsideVisibleArea]);
    }

    // ── A hostile file can't hang the removal ────────────────────────────────

    [Fact]
    public void DroppingEveryOtherItemOfAHugeArray_TakesOnePass()
    {
        // An /Annots array where removed and kept entries alternate: removing them one by one is quadratic.
        const int n = 400_000;
        var array = new PdfArray();
        for (var i = 0; i < n; i++) array.Elements.Add(new PdfInteger(i));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var removed = PdfSanitizer.RemoveWhere(array, item => item is PdfInteger { Value: var v } && v % 2 == 0);
        watch.Stop();

        Assert.Equal(n / 2, removed);
        Assert.Equal(n / 2, array.Elements.Count);
        Assert.Equal(1, ((PdfInteger)array.Elements[0]).Value);
        Assert.Equal(n - 1, ((PdfInteger)array.Elements[^1]).Value);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact(Timeout = Timeout)]
    public async Task CancellingDuringTheImageScan_StopsIt()
    {
        // Many images that each inflate to the scan's bound: without a check per image, Cancel waits for all of them.
        var bomb = ZeroBomb(16);
        const int images = 600;
        var names = string.Join(" ", Enumerable.Range(0, images).Select(i => $"/I{i} {10 + i} 0 R"));
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /XObject << {names} >> >> >>");
        for (var i = 0; i < images; i++)
            raw.Stream(10 + i, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /Filter [/FlateDecode /DCTDecode]", bomb, flate: false);
        var pdf = raw.Build(root: 1);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(1));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.InspectAsync(pdf, cts.Token));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"{watch.Elapsed.TotalSeconds:0.0} s");
    }

    // ── Disclosed, not cleaned: reported as not checked ───────────────────────

    private static byte[] JpegSegment(byte marker, byte[] payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    [Fact]
    public void KeptJpegSegmentsHoldingMoreThanTheirFormat_AreNotChecked()
    {
        byte[] scan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0x3F, 0, 0x12, 0x34, 0xFF, 0xD9];
        byte[] Jpeg(params byte[][] segments) => [0xFF, 0xD8, .. segments.SelectMany(s => s), .. scan];
        byte[] adobe = [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1];
        byte[] profile = [0, 0, 0, 8, 1, 2, 3, 4]; // a profile that declares its own 8 bytes
        byte[] Icc(byte sequence, byte count, byte[] data) => [.. "ICC_PROFILE\0"u8, sequence, count, .. data];

        Assert.Empty(ImageMetadata.InJpeg(Jpeg(JpegSegment(0xEE, adobe), JpegSegment(0xE2, Icc(1, 1, profile)))));
        Assert.Empty(ImageMetadata.InJpeg(Jpeg(JpegSegment(0xE2, Icc(1, 2, profile[..5])), JpegSegment(0xE2, Icc(2, 2, profile[5..])))));
        // Bytes appended to the Adobe segment, or behind the profile's declared end: kept, never read.
        Assert.Equal(["not checked"], ImageMetadata.InJpeg(Jpeg(JpegSegment(0xEE, [.. adobe, .. "HISUIMARK"u8]))));
        Assert.Equal(["not checked"], ImageMetadata.InJpeg(Jpeg(JpegSegment(0xE2, Icc(1, 1, [.. profile, .. "HISUIMARK"u8])))));
        Assert.Equal(["not checked"], ImageMetadata.InJpeg(Jpeg(JpegSegment(0xE2, Icc(2, 2, profile))))); // no first chunk: no size
    }

    [Theory]
    [InlineData("q 1 0 0 1 0 0 cm BI /W 1 /H 1 /CS /G /BPC 8 /F /DCT ID \xFF\xD8\xFF\xD9 EI Q", true)]
    [InlineData("BI /W 1 /H 1 /F [/AHx /DCTDecode] ID ffd8ffd9> EI", true)]
    [InlineData("BI /W 1 /H 1 /Filter /JPXDecode ID \x00\x00 EI", true)]
    [InlineData("BI /W 1 /H 1 /F /D#43T ID \x00 EI", true)] // a name with an escape, as a viewer decodes it
    [InlineData("BI /W 1 /H 1 /ID 1 /F /DCT ID \x00 EI", true)] // "/ID" is a name, not the operator
    [InlineData("BI /W 1 /H 1 /CS /G /BPC 8 /F /Fl ID \x78\x9C EI", false)]
    [InlineData("BT /F1 12 Tf (DCT) Tj ET", false)]
    public void InlineImages_AreFoundByTheirFilter(string content, bool jpeg)
    {
        Assert.Equal(jpeg, ImageMetadata.HasJpegInlineImage(Encoding.Latin1.GetBytes(content)));
    }

    public static TheoryData<string> UncheckedContents() => new() { "inline-jpeg", "inline-jpeg-split", "undecodable" };

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(UncheckedContents))]
    public async Task ContentThatMayDrawAJpeg_IsReportedNotChecked_AndMetadataNeverRemoved(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var jpeg = Encoding.Latin1.GetString(JpegWithMetadata(ImageFixtures.Jpeg(8, 8, c => c.Clear(SKColors.Blue)), orientation: 1));
        var image = $"q 100 0 0 100 0 0 cm BI /W 8 /H 8 /CS /RGB /BPC 8 /F /DCT ID {jpeg} EI Q";
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        switch (kind)
        {
            case "inline-jpeg":
                raw.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>").Stream(4, "", image);
                break;
            case "inline-jpeg-split": // the inline image's dictionary runs across two content streams of the page
                var at = image.IndexOf("/F /DCT", StringComparison.Ordinal);
                raw.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents [4 0 R 5 0 R] >>")
                    .Stream(4, "", image[..at]).Stream(5, "", image[at..]);
                break;
            default: // a filter this app doesn't undo, which a viewer does
                raw.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>")
                    .Stream(4, "/Filter /ASCIIHexDecode", Convert.ToHexString(Encoding.Latin1.GetBytes(image)) + ">", flate: false);
                break;
        }
        var pdf = raw.Build(root: 1);

        var report = await _sut.InspectAsync(pdf, ct);
        Assert.Contains(kind == "undecodable" ? "content: not checked" : "inline image: not checked", report[HiddenInfoCategory.Metadata].Details);
        var result = await _sut.SanitizeAsync(pdf, Choose(FormFieldRemoval.Remove, HiddenInfoCategory.Metadata), ct);

        Assert.Equal(SanitizeOutcome.PartlyRemoved, result.Outcomes[HiddenInfoCategory.Metadata]);
        Assert.True(RawPdf.Contains(result.Pdf, "HISUIMARK_EXIF_GPS") || kind == "undecodable"); // honest: still there, and said to be
    }

    private static int CountOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        var count = 0;
        for (var at = haystack.IndexOf(needle); at >= 0; at = haystack.IndexOf(needle))
        {
            count++;
            haystack = haystack[(at + needle.Length)..];
        }
        return count;
    }
}
