using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// A page that is redacted (rebuilt from its render) or left out (deleted, not extracted) must not come back into the
/// output through something a kept page reaches: PDFsharp's page import copies every object a page references. Page 0
/// is kept; page 1 holds <see cref="Secret"/> (in its content, its annotations, its widget's appearance, its thumbnail);
/// each row adds one path from page 0 to page 1. The proof is a scan of the whole output: every object, every stream
/// inflated (object streams too), as text, hex and UTF-16 (<see cref="RawPdf.Contains"/>).
/// </summary>
public sealed class PageImportLeakTests : IDisposable
{
    private const string Secret = "IT60X0542811101000000123456";

    /// <summary>A row's long names: {X300} is 300 X, {#58 86} is 86 times #58.</summary>
    private static string Repeated(string text) => Regex.Replace(text, @"\{(#[0-9A-Fa-f]{2} |[A-Z])(\d+)\}",
        m => string.Concat(Enumerable.Repeat(m.Groups[1].Value.TrimEnd(), int.Parse(m.Groups[2].Value))));

    private readonly PdfiumRenderer _renderer = new();

    public void Dispose() => _renderer.Dispose();

    public static TheoryData<string> Paths => new()
    {
        "none", "link /Dest", "link /A GoTo", "annotation /P", "annotation /IRT", "annotation /Popup", "field /Kids",
        "field sibling", "outline and named destination", "structure tree", "article beads", "all",
    };

    /// <summary>Two pages; page 0 reaches page 1 by <paramref name="path"/>.</summary>
    private static byte[] TwoPages(string path)
    {
        bool On(string p) => path == p || path == "all";
        var annots0 = new List<string>();
        var catalog = "/Type /Catalog /Pages 2 0 R";
        var page0 = "";
        var pdf = new RawPdf()
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Stream(5, "", "BT /F2 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(6, "", $"BT /F2 12 Tf 20 200 Td (IBAN {Secret}) Tj ET\n")
            .Obj(10, $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 /Widths [{string.Concat(Enumerable.Repeat("556 ", 95))}] >>")
            // Page 1's own: a note, a widget whose appearance shows the secret, a thumbnail.
            .Obj(63, $"<< /Type /Annot /Subtype /Text /P 4 0 R /Rect [20 250 40 270] /Contents (Note {Secret}) >>")
            .Obj(34, "<< /Type /Annot /Subtype /Widget /Parent 30 0 R /P 4 0 R /Rect [20 100 200 120] /AP << /N 35 0 R >> >>")
            .Stream(35, "/Type /XObject /Subtype /Form /BBox [0 0 180 20] /Resources << /Font << /F2 10 0 R >> >>", $"BT /F2 10 Tf 2 5 Td ({Secret}) Tj ET")
            .Stream(70, "/Width 4 /Height 4 /BitsPerComponent 8 /ColorSpace /DeviceGray", Secret + new string(' ', 16 - Secret.Length % 16), flate: false)
            .Obj(30, "<< /FT /Tx /T (F) /V (shared) /Kids [" + (On("field /Kids") || On("field sibling") ? "33 0 R " : "") + "34 0 R" +
                     (On("field sibling") ? " 36 0 R" : "") + "] >>");
        var annots1 = "63 0 R 34 0 R";

        if (On("link /Dest")) { pdf.Obj(60, "<< /Type /Annot /Subtype /Link /Rect [0 0 50 50] /Border [0 0 0] /Dest [4 0 R /Fit] >>"); annots0.Add("60 0 R"); }
        if (On("link /A GoTo")) { pdf.Obj(61, "<< /Type /Annot /Subtype /Link /Rect [60 0 110 50] /Border [0 0 0] /A << /S /GoTo /D [4 0 R /XYZ 0 300 0] >> >>"); annots0.Add("61 0 R"); }
        if (On("annotation /P")) { pdf.Obj(62, "<< /Type /Annot /Subtype /Square /Rect [120 0 170 50] /P 4 0 R >>"); annots0.Add("62 0 R"); }
        if (On("annotation /IRT")) { pdf.Obj(64, "<< /Type /Annot /Subtype /Text /Rect [180 0 200 20] /P 3 0 R /IRT 63 0 R /Contents (Reply) >>"); annots0.Add("64 0 R"); }
        if (On("annotation /Popup"))
        {
            pdf.Obj(66, "<< /Type /Annot /Subtype /Text /Rect [210 0 230 20] /P 3 0 R /Popup 65 0 R /Contents (Note) >>")
               .Obj(65, "<< /Type /Annot /Subtype /Popup /Rect [0 0 1 1] /P 4 0 R /Parent 63 0 R >>");
            annots0.Add("66 0 R");
        }
        if (On("field /Kids") || On("field sibling"))
        {
            pdf.Obj(33, "<< /Type /Annot /Subtype /Widget /Parent 30 0 R /P 3 0 R /Rect [20 100 200 120] >>");
            annots0.Add("33 0 R");
        }
        if (On("field sibling"))
        {
            // A field of its own under the shared root, its only widget on page 1: the value is page 1's alone.
            pdf.Obj(36, $"<< /T (iban) /V ({Secret}) /DV ({Secret}) /TU (IBAN {Secret}) /Parent 30 0 R /Kids [37 0 R] >>")
               .Obj(37, "<< /Type /Annot /Subtype /Widget /Parent 36 0 R /P 4 0 R /Rect [20 150 200 170] >>");
            annots1 += " 37 0 R";
        }
        if (On("outline and named destination"))
        {
            catalog += " /Outlines 20 0 R /Names << /Dests 21 0 R >>";
            pdf.Obj(20, "<< /Type /Outlines /First 22 0 R /Last 22 0 R /Count 1 >>")
               .Obj(22, "<< /Title (Page two) /Parent 20 0 R /Dest [4 0 R /Fit] >>")
               .Obj(21, "<< /Names [(two) [4 0 R /Fit]] >>");
            pdf.Obj(67, "<< /Type /Annot /Subtype /Link /Rect [0 60 50 110] /Border [0 0 0] /Dest (two) >>");
            annots0.Add("67 0 R");
        }
        if (On("structure tree"))
        {
            catalog += " /StructTreeRoot 40 0 R /MarkInfo << /Marked true >>";
            page0 += " /StructParents 0";
            pdf.Obj(40, "<< /Type /StructTreeRoot /K [41 0 R 42 0 R] /ParentTree << /Nums [0 [41 0 R]] >> >>")
               .Obj(41, "<< /Type /StructElem /S /P /P 40 0 R /Pg 3 0 R /K 0 >>")
               .Obj(42, $"<< /Type /StructElem /S /P /P 40 0 R /Pg 4 0 R /ActualText ({Secret}) /K 0 >>");
        }
        if (On("article beads"))
        {
            catalog += " /Threads [50 0 R]";
            page0 += " /B [51 0 R]";
            pdf.Obj(50, "<< /Type /Thread /F 51 0 R >>")
               .Obj(51, "<< /Type /Bead /T 50 0 R /P 3 0 R /N 52 0 R /V 52 0 R /R [0 0 100 100] >>")
               .Obj(52, "<< /Type /Bead /T 50 0 R /P 4 0 R /N 51 0 R /V 51 0 R /R [0 0 100 100] >>");
        }
        catalog += " /AcroForm << /Fields [30 0 R] >>";

        var annots = annots0.Count == 0 ? "" : $" /Annots [{string.Join(" ", annots0)}]";
        return pdf
            .Obj(1, $"<< {catalog} >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F2 10 0 R >> >>{annots}{page0} >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F2 10 0 R >> >> " +
                    $"/Annots [{annots1}] /Thumb 70 0 R >>")
            .BuildClassic(1);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void TheFixture_HoldsTheSecretOnlyOnPageOne(string path)
    {
        var pdf = TwoPages(path);
        Assert.True(RawPdf.Contains(pdf, Secret));
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
    }

    /// <summary>Redacting page 1, as drawn (an area: the whole page) and as found (the IBAN pattern, as the app does).</summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task ARedactedPage_LeavesNothingOfItselfInTheFile(string path)
    {
        var pdf = TwoPages(path);
        var redaction = new PdfRedactionService(_renderer);

        var drawn = await redaction.RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))]);
        Assert.False(RawPdf.Contains(drawn, Secret), $"{path}: the secret is still in the file (area redaction)");

        var hits = await new PdfTextExtractor(_renderer).SearchPatternAsync(pdf, new Regex(@"IT\d{2}[A-Z]\d{22}"));
        var found = await redaction.RedactAsync(pdf, hits.SelectMany(h => h.Boxes.Select(b => (h.PageIndex, b))).ToList());
        Assert.False(RawPdf.Contains(found, Secret), $"{path}: the secret is still in the file (pattern redaction)");
        // Field 30 has widgets on page 0 and on page 1 ("field /Kids", "field sibling",
        // "all"): page 0 is leaky, so it is rebuilt from its render (an image, no annotations, no links).
        var spans = path is "field /Kids" or "field sibling" or "all";
        if (!spans)
        {
            await AssertRendersAlike(pdf, drawn, $"{path}: area redaction");
            await AssertRendersAlike(pdf, found, $"{path}: pattern redaction");
        }

        using var doc = PdfReader.Open(new MemoryStream(drawn), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
        if (spans)
        {
            // An image: no fonts, one image XObject, no annotations.
            var resources = Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"]));
            Assert.Null(resources.Elements["/Font"]);
            var xobjects = Assert.IsType<PdfDictionary>(Resolve(resources.Elements["/XObject"]));
            var image = Assert.IsType<PdfDictionary>(Resolve(Assert.Single(xobjects.Elements.Values)), exactMatch: false);
            Assert.Equal("/Image", image.Elements.GetName("/Subtype"));
            Assert.Empty(Annots(doc.Pages[0]));
        }
        // A link of page 0 to the redacted page now goes to the page that replaced it.
        // The link to a named destination too: resolved in the source, it becomes an explicit one.
        var dests = Annots(doc.Pages[0]).Where(a => a.Elements.GetName("/Subtype") == "/Link")
            .Select(link => link.Elements.GetArray("/Dest") ?? link.Elements.GetDictionary("/A")?.Elements.GetArray("/D"))
            .OfType<PdfArray>().ToList();
        Assert.Equal(spans ? 0 : path switch { "link /Dest" or "link /A GoTo" or "outline and named destination" => 1, _ => 0 }, dests.Count);
        foreach (var dest in dests)
            Assert.Equal(doc.Pages[1].Reference!.ObjectID, Assert.IsType<PdfReference>(dest.Elements[0]).ObjectID);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task ADeletedPage_IsNotDraggedBackIntoTheSavedDocument(string path)
    {
        var session = new PdfDocumentSession();
        session.AddSource(TwoPages(path), 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session);

        Assert.False(RawPdf.Contains(saved, Secret), $"{path}: the deleted page is still in the file");
        await AssertRendersAlike(TwoPages(path), saved, $"{path}: delete");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task APageNotExtracted_IsNotDraggedIntoTheExtractOrTheSplit(string path)
    {
        var pages = new PdfPageService();
        var extract = await pages.ExtractPagesAsync(TwoPages(path), [0]);
        Assert.False(RawPdf.Contains(extract, Secret), $"{path}: extract");
        var split = await pages.SplitEveryAsync(TwoPages(path), 1);
        Assert.False(RawPdf.Contains(split[0], Secret), $"{path}: split, first part");
        Assert.True(RawPdf.Contains(split[1], Secret), $"{path}: split, second part holds page 1");
        await AssertRendersAlike(TwoPages(path), extract, $"{path}: extract");
        await AssertRendersAlike(TwoPages(path), split[0], $"{path}: split, first part");
        // (Page 1's widget is drawn by the form filler in the source, whose /AcroForm page import leaves behind: its
        // render is not compared.)
    }

    /// <summary>Each part of a split is cut for its own pages, from the same open source: the cuts made for one part
    /// are undone before the next, so a field spanning the parts keeps, in each, the widget on that part's page.</summary>
    [Fact]
    public async Task ASplit_GivesEachPartItsOwnWidgetsOfAFieldThatSpansThem()
    {
        var split = await new PdfPageService().SplitEveryAsync(TwoPages("field /Kids"), 1);

        Assert.Equal(2, split.Count);
        foreach (var part in split)
        {
            using var doc = PdfReader.Open(new MemoryStream(part), PdfDocumentOpenMode.Import);
            var widget = Assert.Single(Annots(doc.Pages[0]), a => a.Elements.GetName("/Subtype") == "/Widget");
            var field = Assert.IsType<PdfDictionary>(widget.Elements.GetDictionary("/Parent"));
            var kid = Assert.Single(field.Elements.GetArray("/Kids")!.Elements);
            Assert.Same(widget, ((PdfReference)kid).Value);
        }
    }

    /// <summary>The scan finds the secret however a string writes it.</summary>
    [Theory]
    [InlineData("plain")]
    [InlineData("hex")]
    [InlineData("hex utf-16")]
    [InlineData("octal")]
    [InlineData("octal utf-16")]
    [InlineData("utf-16 in a stream")]
    [InlineData("ascii85 stream")]
    [InlineData("lzw stream")]
    [InlineData("ascii85 over flate stream")]
    [InlineData("split across TJ strings")]
    [InlineData("glyph ids with a ToUnicode CMap")]
    public void TheScan_FindsTheSecretHoweverAStringWritesIt(string encoding)
    {
        var utf16 = System.Text.Encoding.BigEndianUnicode.GetBytes(Secret);
        static string Octal(IEnumerable<byte> bytes) => string.Concat(bytes.Select(b => "\\" + Convert.ToString(b, 8).PadLeft(3, '0')));
        var value = encoding switch
        {
            "plain" => $"({Secret})",
            "hex" => "<" + string.Join(" ", Convert.ToHexString(System.Text.Encoding.Latin1.GetBytes(Secret)).Chunk(6).Select(c => new string(c))) + ">",
            "hex utf-16" => "<FEFF" + Convert.ToHexString(utf16).ToLowerInvariant() + ">",
            "octal" => $"({Octal(System.Text.Encoding.Latin1.GetBytes(Secret))})",
            "octal utf-16" => $"(\\376\\377{Octal(utf16)})",
            _ => "",
        };
        var latin = System.Text.Encoding.Latin1.GetBytes(Secret);
        // Glyph IDs: digits by a bfrange (<0010> is '0'), letters by bfchar entries.
        var glyphs = string.Concat(Secret.Select(c => char.IsDigit(c) ? $"{0x10 + c - '0':X4}" : c switch { 'I' => "0001", 'T' => "0002", _ => "0003" }));
        const string cmap = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <0000> <FFFF> endcodespacerange " +
                            "3 beginbfchar <0001> <0049> <0002> <0054> <0003> <0058> endbfchar 1 beginbfrange <0010> <0019> <0030> endbfrange endcmap end end";
        var (dict, data, flate) = encoding switch
        {
            "utf-16 in a stream" => ("", utf16, true),
            "ascii85 stream" => ("/Filter /ASCII85Decode", RawPdf.Ascii85(latin), false),
            "lzw stream" => ("/Filter /LZWDecode", RawPdf.Lzw(latin), false),
            "ascii85 over flate stream" => ("/Filter [/ASCII85Decode /FlateDecode]", RawPdf.Ascii85(RawPdf.Deflate(latin)), false),
            "split across TJ strings" => ("", System.Text.Encoding.Latin1.GetBytes(
                $"BT /F1 12 Tf [({Secret[..8]}) -20 ({Secret[8..16]}) 15 <{Convert.ToHexString(latin[16..26])}> ({Secret[26..]})] TJ ET"), true),
            "glyph ids with a ToUnicode CMap" => ("", System.Text.Encoding.Latin1.GetBytes($"BT /F1 12 Tf <{glyphs}> Tj ET"), true),
            _ => ("", "x"u8.ToArray(), true),
        };
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .Obj(3, $"<< /Value {(value.Length > 0 ? value : "(x)")} >>")
            .Stream(4, dict, data, flate)
            .Stream(5, "", cmap)
            .BuildClassic(1);
        Assert.True(RawPdf.Contains(pdf, Secret));
        Assert.False(RawPdf.Contains(pdf, "IT60X0542811101000000123457"));
    }

    /// <summary>A link to a page left out loses its whole GoTo action, never only the action's /D (a GoTo without a
    /// destination is malformed).</summary>
    [Fact]
    public async Task ALinkToAPageLeftOut_LosesItsWholeGoToAction()
    {
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(TwoPages("link /A GoTo"), 2);
        session.RemoveAt(1);
        foreach (var output in new[]
                 {
                     await pages.ExtractPagesAsync(TwoPages("link /A GoTo"), [0]),
                     (await pages.SplitEveryAsync(TwoPages("link /A GoTo"), 1))[0],
                     await pages.BuildFromSessionAsync(session),
                 })
        {
            using var doc = PdfReader.Open(new MemoryStream(output), PdfDocumentOpenMode.Import);
            var link = Assert.Single(Annots(doc.Pages[0]), a => a.Elements.GetName("/Subtype") == "/Link");
            var action = link.Elements.GetDictionary("/A");
            Assert.True(action is null || action.Elements.GetName("/S") != "/GoTo" || action.Elements["/D"] is not null,
                "a GoTo action without /D was written");
        }
    }

    // ── Resources a kept page shares with a page left out ───────────────────────────────────────────────────────────

    /// <summary>Not Helvetica: PDFium draws text whose font is missing in Helvetica, so dropping that would not show.</summary>
    private const string Courier = "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>";

    /// <summary>What page 1 draws from the dictionary it shares with page 0, holding the secret; page 0 never draws it.</summary>
    public static TheoryData<string> SharedKinds => new()
    {
        "form", "image", "font", "extgstate soft mask", "pattern", "shading", "colorspace", "properties",
        "nested form resources", "inherited from /Pages",
    };

    /// <summary>
    /// Two pages with one /Resources dictionary (7), as LibreOffice writes them. Page 0 draws from it: a form whose font
    /// falls back to the page's /Font, an image, a Type 3 glyph drawing an image (/ImG) the page's content never names,
    /// an annotation appearance without resources drawing another (/ImK), and one resource of every other kind. Page 1
    /// draws <paramref name="kind"/>'s resource, which holds the secret (and, except for a form, the secret as text of
    /// its own, so the pattern search finds the page). <paramref name="undetermined"/>: page 0's content also holds an
    /// inline image whose end can't be told as PDFium tells it, so what page 0 draws can't be determined.
    /// </summary>
    private static byte[] SharedResources(string kind, bool undetermined = false)
    {
        string font9 = "", xobject9 = "", gs9 = "", cs9 = "", pattern9 = "", shading9 = "", properties9 = "";
        var page0Extra = undetermined ? "q 10 0 0 10 280 280 cm BI /W 1 /H 1 /CS /G /BPC 8 /F /AHx ID 00> EI Q\n" : "";
        var secretText = $"BT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n";
        string page1;
        var pdf = new RawPdf()
            .Obj(10, Courier)
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /XObject << >> >>", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET")
            .Stream(11, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8", Rgb(0, 0, 255, 4))
            .Stream(20, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8", Rgb(255, 0, 0, 4))
            .Stream(21, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8", Rgb(0, 160, 0, 4))
            // A Type 3 font without resources: its glyph draws /ImG from the resources of the content that uses it.
            .Obj(17, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 18 0 R >> " +
                     "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
            .Stream(18, "", "1000 0 d0 q 1000 0 0 1000 0 0 cm /ImG Do Q")
            // An annotation appearance without resources: it draws /ImK from the page's.
            .Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 4 /AP << /N 31 0 R >> >>")
            .Stream(31, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "q 40 0 0 40 0 0 cm /ImK Do Q")
            .Stream(32, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>", "1 0 0 rg 0 0 5 5 re f")
            // An image whose colour space is a resource name (/CS2): looked up in the page's /ColorSpace.
            .Stream(33, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /CS2 /BitsPerComponent 8", new byte[] { 1 });
        var page0 = "q 60 0 0 60 150 150 cm /Im1 Do Q /Fm1 Do BT /T3 30 Tf 20 20 Td (a) Tj ET\n" +
                    "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q q /CS1 cs 1 sc 140 20 30 30 re f Q\n" +
                    "q 250 100 30 30 re W n 1 0 0 1 250 100 cm /Sh1 sh Q /OC /MC1 BDC 0 1 0 rg 250 150 20 20 re f EMC\n" +
                    "q /Pattern cs /P1 scn 200 200 40 40 re f Q q 20 0 0 20 100 60 cm /ImC Do Q\n" + page0Extra;
        switch (kind)
        {
            case "form" or "inherited from /Pages":
                xobject9 = "/Fm2 9 0 R";
                pdf.Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>", secretText);
                page1 = "/Fm2 Do\n";
                break;
            case "image":
                xobject9 = "/Im2 12 0 R";
                pdf.Stream(12, "/Type /XObject /Subtype /Image /Width 9 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8", Secret, flate: false);
                page1 = "q 270 0 0 30 10 10 cm /Im2 Do Q\n" + secretText;
                break;
            case "font":
                font9 = "/F9 22 0 R";
                pdf.Obj(22, "<< /Type /Font /Subtype /TrueType /BaseFont /Embedded /FirstChar 32 /LastChar 32 /Widths [500] /FontDescriptor 23 0 R >>")
                   .Obj(23, "<< /Type /FontDescriptor /FontName /Embedded /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 900 " +
                            "/Descent -100 /CapHeight 700 /StemV 80 /FontFile2 24 0 R >>")
                   .Stream(24, "", Secret);
                page1 = "BT /F9 12 Tf 20 150 Td ( ) Tj ET\n" + secretText;
                break;
            case "extgstate soft mask":
                gs9 = "/GS9 << /Type /ExtGState /SMask << /S /Luminosity /G 25 0 R >> >>";
                pdf.Stream(25, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Group << /S /Transparency /CS /DeviceGray >> " +
                               "/Resources << /Font << /F1 10 0 R >> >>", "1 g " + secretText);
                page1 = "q /GS9 gs 0 0 300 300 re f Q\n" + secretText;
                break;
            case "pattern":
                pattern9 = "/P9 26 0 R";
                pdf.Stream(26, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 300 300] /XStep 300 /YStep 300 " +
                               "/Resources << /Font << /F1 10 0 R >> >>", secretText);
                page1 = "q /Pattern cs /P9 scn 0 0 300 300 re f Q\n" + secretText;
                break;
            case "shading":
                shading9 = "/Sh9 << /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 300 0] /Function 27 0 R >>";
                pdf.Stream(27, "/FunctionType 0 /Domain [0 1] /Range [0 1] /Size [27] /BitsPerSample 8", Secret, flate: false);
                page1 = "q 0 0 300 100 re W n /Sh9 sh Q\n" + secretText;
                break;
            case "colorspace":
                cs9 = $"/CS9 [/Indexed /DeviceRGB 8 ({Secret})]";
                page1 = "q /CS9 cs 1 sc 0 0 100 100 re f Q\n" + secretText;
                break;
            case "properties":
                properties9 = $"/MC9 << /Type /OCG /Name ({Secret}) >>";
                page1 = "/OC /MC9 BDC 0 0 10 10 re f EMC\n" + secretText;
                break;
            case "nested form resources":
                // Forms A (page 0) and B (page 1) share one /Resources (30): B's image holds the secret.
                xobject9 = "/FmA 28 0 R /FmB 29 0 R";
                pdf.Stream(28, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources 30 0 R", "q 30 0 0 30 250 250 cm /ImA Do Q")
                   .Stream(29, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources 30 0 R", "q 270 0 0 30 10 10 cm /ImB Do Q")
                   .Obj(30, "<< /XObject << /ImA 11 0 R /ImB 12 0 R >> >>")
                   .Stream(12, "/Type /XObject /Subtype /Image /Width 9 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8", Secret, flate: false);
                page0 += "/FmA Do\n";
                page1 = "/FmB Do\n" + secretText;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var resources = "<< /ProcSet [/PDF /Text /ImageC] " +
                        $"/Font << /F1 10 0 R /T3 17 0 R {font9} >> " +
                        $"/XObject << /Fm1 8 0 R /Im1 11 0 R /ImG 20 0 R /ImK 21 0 R /ImC 33 0 R {xobject9} >> " +
                        $"/ExtGState << /GS1 << /Type /ExtGState /CA 0.5 /ca 0.5 >> {gs9} >> " +
                        $"/ColorSpace << /CS1 [/Indexed /DeviceRGB 1 <FF000000FF00>] /CS2 [/Indexed /DeviceRGB 1 <FFFF0000FFFF>] {cs9} >> " +
                        $"/Pattern << /P1 32 0 R {pattern9} >> " +
                        $"/Shading << /Sh1 << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 30 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> {shading9} >> " +
                        $"/Properties << /MC1 << /Type /OCG /Name (Visible) >> {properties9} >> >>";
        var inherited = kind == "inherited from /Pages";
        return pdf
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2" + (inherited ? " /Resources 7 0 R" : "") + " >>")
            .Obj(7, resources)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Annots [19 0 R]" + (inherited ? "" : " /Resources 7 0 R") + " >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R" + (inherited ? "" : " /Resources 7 0 R") + " >>")
            .Stream(5, "", page0)
            .Stream(6, "", page1)
            .BuildClassic(1);

        static byte[] Rgb(byte r, byte g, byte b, int pixels) => Enumerable.Repeat(new[] { r, g, b }, pixels).SelectMany(p => p).ToArray();
    }

    [Theory]
    [MemberData(nameof(SharedKinds))]
    public async Task TheSharedResourcesFixture_HoldsTheSecretAndPageZeroDrawsThroughEveryFallback(string kind)
    {
        var pdf = SharedResources(kind);
        Assert.True(RawPdf.Contains(pdf, Secret));
        // Page 0 shows the Type 3 glyph's red image and the annotation's green one: both are looked up in the page's
        // resources by something other than the page's content.
        var page = await _renderer.RenderPageAsync(pdf, 0, 72, TestContext.Current.CancellationToken);
        Assert.Equal((255, 0, 0), Pixel(page, 35, 300 - 35));
        Assert.Equal((0, 160, 0), Pixel(page, 220, 300 - 40));
        Assert.Equal((0, 255, 255), Pixel(page, 110, 300 - 70)); // the image whose colour space is named in the resources
        var hits = await new PdfTextExtractor(_renderer).SearchPatternAsync(pdf, new Regex(@"IT\d{2}[A-Z]\d{22}"), TestContext.Current.CancellationToken);
        Assert.Equal([1], hits.Select(h => h.PageIndex).Distinct());
    }

    /// <summary>What PDFsharp does on open with /Resources on the /Pages node: it copies the dictionary into each page
    /// (a copy per page, the objects in it shared), so every page owns all the names of the shared dictionary.</summary>
    [Fact]
    public void PdfSharp_GivesEachPageACopyOfResourcesInheritedFromThePageTree()
    {
        using var doc = PdfReader.Open(new MemoryStream(SharedResources("inherited from /Pages")), PdfDocumentOpenMode.Import);
        var r0 = Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"]));
        var r1 = Assert.IsType<PdfDictionary>(Resolve(doc.Pages[1].Elements["/Resources"]));
        Assert.NotSame(r0, r1);
        var x0 = Assert.IsType<PdfDictionary>(Resolve(r0.Elements["/XObject"]));
        Assert.True(x0.Elements.ContainsKey("/Fm2")); // page 1's form is among page 0's names
        Assert.Same(Resolve(x0.Elements["/Fm2"]), Resolve(Assert.IsType<PdfDictionary>(Resolve(r1.Elements["/XObject"])).Elements["/Fm2"]));
    }

    [Theory]
    [MemberData(nameof(SharedKinds))]
    public async Task ARedactedPage_LeavesNothingInResourcesItSharedWithAKeptPage(string kind)
    {
        var pdf = SharedResources(kind);
        var redaction = new PdfRedactionService(_renderer);

        var drawn = await redaction.RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(drawn, Secret), $"{kind}: the secret is still in the file (area redaction)");
        await AssertRendersAlike(pdf, drawn, $"{kind}: area redaction");

        var hits = await new PdfTextExtractor(_renderer).SearchPatternAsync(pdf, new Regex(@"IT\d{2}[A-Z]\d{22}"), TestContext.Current.CancellationToken);
        var found = await redaction.RedactAsync(pdf, hits.SelectMany(h => h.Boxes.Select(b => (h.PageIndex, b))).ToList(), ct: TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(found, Secret), $"{kind}: the secret is still in the file (pattern redaction)");
        await AssertRendersAlike(pdf, found, $"{kind}: pattern redaction");
    }

    [Theory]
    [MemberData(nameof(SharedKinds))]
    public async Task APageLeftOut_LeavesNothingInResourcesItSharedWithAKeptPage(string kind)
    {
        var pages = new PdfPageService();
        var pdf = SharedResources(kind);

        var extract = await pages.ExtractPagesAsync(pdf, [0], TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(extract, Secret), $"{kind}: extract");
        await AssertRendersAlike(pdf, extract, $"{kind}: extract");

        var split = await pages.SplitEveryAsync(pdf, 1, TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(split[0], Secret), $"{kind}: split, first part");
        await AssertRendersAlike(pdf, split[0], $"{kind}: split, first part");
        Assert.True(RawPdf.Contains(split[1], Secret), $"{kind}: split, second part holds page 1");
        await AssertRendersAlike(pdf, split[1], $"{kind}: split, second part", sourcePage: 1);

        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);
        var saved = await pages.BuildFromSessionAsync(session, TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(saved, Secret), $"{kind}: delete");
        await AssertRendersAlike(pdf, saved, $"{kind}: delete");
    }

    /// <summary>A kept page sharing its resources is copied with only what it draws, never with less: nothing it draws
    /// is shared with a page left out here, yet the output shows it whole (the fallbacks: a form's font, a Type 3 glyph's
    /// image, an annotation appearance's image), and the dictionaries' objects are not duplicated.</summary>
    [Fact]
    public async Task AKeptPage_KeepsEverythingItDraws_AndItsObjectsStayShared()
    {
        var pdf = SharedResources("form");
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], TestContext.Current.CancellationToken);
        await AssertRendersAlike(pdf, extract, "extract");
        using var doc = PdfReader.Open(new MemoryStream(extract), PdfDocumentOpenMode.Import);
        var resources = Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"]));
        var xobjects = Assert.IsType<PdfDictionary>(Resolve(resources.Elements["/XObject"]));
        Assert.Equal(["/Fm1", "/Im1", "/ImC", "/ImG", "/ImK"], xobjects.Elements.Keys.Order(StringComparer.Ordinal));
        var colorSpaces = Assert.IsType<PdfDictionary>(Resolve(resources.Elements["/ColorSpace"]));
        Assert.Equal(["/CS1", "/CS2"], colorSpaces.Elements.Keys.Order(StringComparer.Ordinal));
        // /F1 is named only by the form, which has no /Font of its own; /T3 by the page.
        var fonts = Assert.IsType<PdfDictionary>(Resolve(resources.Elements["/Font"]));
        Assert.Equal(["/F1", "/T3"], fonts.Elements.Keys.Order(StringComparer.Ordinal));
        Assert.All(xobjects.Elements.Values, v => Assert.IsType<PdfReference>(v)); // the objects, not copies of them
    }

    /// <summary>
    /// Hostile shapes end, and the kept page still renders as before: a chain of 20,000 colour spaces each naming the
    /// next (followed a few levels, the rest kept whole), and 200 forms each drawing the next (followed to the depth
    /// limit, then the page's resources kept whole).
    /// </summary>
    [Theory]
    [InlineData("colour spaces")]
    [InlineData("forms")]
    public async Task HostileNesting_EndsAndKeepsThePageWhole(string shape)
    {
        const int n = 20_000, forms = 200;
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>").Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        string resources, content;
        if (shape == "colour spaces")
        {
            var spaces = new System.Text.StringBuilder();
            for (var i = 0; i < n; i++) spaces.Append($"/C{i} [/Indexed /C{i + 1} 0 <00>] ");
            spaces.Append($"/C{n} [/Indexed /DeviceRGB 0 <00FF00>] /Unused [/Indexed /DeviceRGB 0 <FF0000>]");
            resources = $"<< /ColorSpace << {spaces} >> >>";
            content = "/C0 cs 0 sc 20 20 100 100 re f";
        }
        else
        {
            for (var i = 0; i < forms; i++)
                pdf.Stream(100 + i, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources " +
                                    (i + 1 < forms ? $"<< /XObject << /X {101 + i} 0 R >> >>" : "<< >>"),
                    i + 1 < forms ? "/X Do" : "0 0 1 rg 20 20 100 100 re f");
            resources = "<< /XObject << /X 100 0 R /Unused 100 0 R >> >>";
            content = "/X Do";
        }
        var bytes = pdf
            .Obj(5, resources)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources 5 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources 5 0 R >>")
            .Stream(6, "", content)
            .Stream(7, "", "")
            .BuildClassic(1);

        var extract = await new PdfPageService().ExtractPagesAsync(bytes, [0], TestContext.Current.CancellationToken);
        await AssertRendersAlike(bytes, extract, shape);
        // Redaction ends too (page 0, whose drawings can't all be told and which shares its resources, is rebuilt).
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(bytes, [(1, new PdfRect(0, 0, 1, 1))], ct: TestContext.Current.CancellationToken);
        using var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
    }

    /// <summary>
    /// What page 0 draws can't be determined (an inline image whose end PDFium finds otherwise), and it shares its
    /// resources with page 1. Redaction may not keep anything of page 1 it can't prove unused: page 0 is rebuilt from its
    /// render too. Extract, split and delete keep page 0's resources whole (they never drop what a page may draw), so
    /// page 0 renders as before.
    /// </summary>
    [Fact]
    public async Task AKeptPageWhoseDrawingsCantBeDetermined_IsRasterisedByRedaction_AndKeptWholeElsewhere()
    {
        var pdf = SharedResources("form", undetermined: true);
        var redaction = new PdfRedactionService(_renderer);

        var redacted = await redaction.RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(redacted, Secret), "the secret is still in the file");
        using (var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import))
        {
            Assert.Equal(2, doc.PageCount);
            var resources = Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"]));
            Assert.Null(resources.Elements["/Font"]); // page 0 is an image now
        }

        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], TestContext.Current.CancellationToken);
        await AssertRendersAlike(pdf, extract, "extract");
    }

    private const string SecretImage = "/Type /XObject /Subtype /Image /Width 9 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8";
    private const string GreenImage = "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8";
    private static readonly byte[] Green = [0, 160, 0, 0, 160, 0, 0, 160, 0, 0, 160, 0];

    /// <summary>
    /// Page 0 draws through <paramref name="holder"/> (a tiling pattern, a soft mask's group, a Type 3 glyph, a Type 3
    /// glyph without resources of its own or its font's used in a form), whose content draws /Im5 (for "colour space in
    /// a tiling pattern", an image whose colour space is /CS9, as below). The holder's own
    /// resources (the font's, for the glyph; the form's, for the glyph used in a form) hold /Im5 as another image than
    /// the one the page's resources (shared with page 1) hold, page 1's secret one; or, <paramref name="anotherObject"/>
    /// false, their /XObject lacks /Im5; or, <paramref name="lacksKind"/>, they have no /XObject (no /ColorSpace) at all.
    /// PDFium never draws the secret on page 0.
    /// </summary>
    private static byte[] OverApproximated(string holder, bool anotherObject, bool lacksKind = false)
    {
        var ownResources = lacksKind ? "<< /Font << /F1 10 0 R >> >>" : $"<< /XObject << {(anotherObject ? "/Im5" : "/Other")} 13 0 R >> >>";
        var pdf = new RawPdf()
            .Obj(10, Courier)
            .Stream(12, SecretImage, Secret, flate: false)
            .Stream(13, GreenImage, Green);
        string page0, extra = "", type3 = "";
        switch (holder)
        {
            case "tiling pattern":
                pdf.Stream(26, $"/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources {ownResources}",
                    "q 10 0 0 10 0 0 cm /Im5 Do Q");
                extra = "/Pattern << /P5 26 0 R >>";
                page0 = "q /Pattern cs /P5 scn 20 20 100 100 re f Q\n";
                break;
            case "soft-mask group":
                pdf.Stream(25, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Group << /S /Transparency /CS /DeviceGray >> /Resources {ownResources}",
                    "q 300 0 0 300 0 0 cm /Im5 Do Q");
                extra = "/ExtGState << /GS5 << /Type /ExtGState /SMask << /S /Luminosity /G 25 0 R >> >> >>";
                page0 = "q /GS5 gs 0 0 1 rg 20 20 100 100 re f Q\n";
                break;
            case "Type 3 glyph":
                pdf.Obj(17, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 18 0 R >> " +
                            $"/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] /Resources {ownResources} >>")
                   .Stream(18, "", "1000 0 d0 q 1000 0 0 1000 0 0 cm /Im5 Do Q");
                type3 = "/T5 17 0 R";
                page0 = "BT /T5 60 Tf 20 20 Td (a) Tj ET\n";
                break;
            case "colour space in a tiling pattern":
                // The pattern draws an image whose colour space is named /CS9: its own /ColorSpace holds a green one,
                // or (lacking it) some viewers take the page's, page 1's secret one.
                pdf.Stream(14, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /CS9 /BitsPerComponent 8", new byte[] { 0 })
                   .Stream(26, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 " +
                               (lacksKind ? "/Resources << /XObject << /ImC 14 0 R >> >>"
                                   : $"/Resources << /XObject << /ImC 14 0 R >> /ColorSpace << {(anotherObject ? "/CS9" : "/Other")} [/Indexed /DeviceRGB 0 <00A000>] >> >>"),
                       "q 10 0 0 10 0 0 cm /ImC Do Q");
                extra = $"/Pattern << /P5 26 0 R >> /ColorSpace << /CS9 [/Indexed /DeviceRGB 8 ({Secret})] >>";
                page0 = "q /Pattern cs /P5 scn 20 20 100 100 re f Q\n";
                break;
            case "Type 3 glyph in a form":
                // Neither the glyph nor its font has resources: where a viewer looks /Im5 up (the form's, the page's) differs.
                pdf.Obj(17, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 18 0 R >> " +
                            "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
                   .Stream(18, "", "1000 0 d0 q 1000 0 0 1000 0 0 cm /Im5 Do Q")
                   .Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /T5 17 0 R >> /XObject << {(anotherObject ? "/Im5" : "/Other")} 13 0 R >> >>",
                       "BT /T5 60 Tf 20 20 Td (a) Tj ET");
                extra = "";
                page0 = "/Fm8 Do\n";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(holder));
        }
        return pdf
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(7, $"<< /Font << /F1 10 0 R {type3} >> /XObject << /Im5 12 0 R{(holder == "Type 3 glyph in a form" ? " /Fm8 8 0 R" : "")} >> {extra} >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources 7 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources 7 0 R >>")
            .Stream(5, "", page0 + "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(6, "", $"q 270 0 0 30 10 10 cm /Im5 Do Q\nBT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
    }

    public static TheoryData<string, bool> OverApproximatedHolders => new()
    {
        { "tiling pattern", true }, { "tiling pattern", false }, { "soft-mask group", true }, { "soft-mask group", false },
        { "Type 3 glyph", true }, { "Type 3 glyph", false }, { "Type 3 glyph in a form", true }, { "Type 3 glyph in a form", false },
        { "colour space in a tiling pattern", true }, { "colour space in a tiling pattern", false },
    };

    /// <summary>Finding 1: a name an over-approximated lookup would keep in the page's resources, where it is another
    /// object than the one drawn, is not kept there. Where every viewer takes it from the holder's own resources, the
    /// page's object is pruned away (page 0 stays as it is, without page 1's image). Where the holder's own kind of
    /// resource lacks the name, or where viewers differ (the glyph in a form), the page's resources are left whole and
    /// checked: redaction rebuilds page 0 from its render, and the other operations say so.</summary>
    [Theory]
    [MemberData(nameof(OverApproximatedHolders))]
    public async Task ANameLookedUpInTheHoldersOwnResources_DoesNotKeepThePagesObjectOfThatName(string holder, bool anotherObject)
    {
        var pdf = OverApproximated(holder, anotherObject);
        var ct = TestContext.Current.CancellationToken;
        Assert.True(RawPdf.Contains(pdf, Secret));
        var hits = await new PdfTextExtractor(_renderer).SearchPatternAsync(pdf, new Regex(@"IT\d{2}[A-Z]\d{22}"), ct);
        Assert.Equal([1], hits.Select(h => h.PageIndex).Distinct());

        var redaction = new PdfRedactionService(_renderer);
        var drawn = await redaction.RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(drawn, Secret), $"{holder}: the secret is still in the file (area redaction)");
        var found = await redaction.RedactAsync(pdf, hits.SelectMany(h => h.Boxes.Select(b => (h.PageIndex, b))).ToList(), ct: ct);
        Assert.False(RawPdf.Contains(found, Secret), $"{holder}: the secret is still in the file (pattern redaction)");

        var keptWhole = !anotherObject || holder == "Type 3 glyph in a form";
        using (var doc = PdfReader.Open(new MemoryStream(drawn), PdfDocumentOpenMode.Import))
            Assert.Equal(keptWhole, Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"] is null); // an image?

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        await AssertRendersAlike(pdf, extract, $"{holder}: extract");
        Assert.Equal(keptWhole, report.MayHoldLeftOutContent);
        if (!keptWhole) Assert.False(RawPdf.Contains(extract, Secret), $"{holder}: extract");
    }

    public static TheoryData<string> HoldersLackingTheKind => new() { "tiling pattern", "soft-mask group", "Type 3 glyph", "colour space in a tiling pattern" };

    /// <summary>The holder's own resources (the Type 3 font's) exist but have no /XObject (no
    /// /ColorSpace) at all. Every viewer looks the name up there only (ISO 32000-1 8.7.3.3, 9.6.5), so the page's object
    /// of that name (page 1's secret image) is never drawn on page 0: it is not kept as drawn. The page's resources are
    /// left whole and checked, as when the kind is there and lacks the name: redaction rebuilds page 0 from its render,
    /// extract says so.</summary>
    [Theory]
    [MemberData(nameof(HoldersLackingTheKind))]
    public async Task AHolderWhoseOwnResourcesLackTheKind_DoesNotKeepThePagesObjectOfThatName(string holder)
    {
        var pdf = OverApproximated(holder, anotherObject: false, lacksKind: true);
        var ct = TestContext.Current.CancellationToken;
        Assert.True(RawPdf.Contains(pdf, Secret));
        var hits = await new PdfTextExtractor(_renderer).SearchPatternAsync(pdf, new Regex(@"IT\d{2}[A-Z]\d{22}"), ct);
        Assert.Equal([1], hits.Select(h => h.PageIndex).Distinct());

        var drawn = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(drawn, Secret), $"{holder}: the secret is still in the file (area redaction)");

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        await AssertRendersAlike(pdf, extract, $"{holder}: extract");
        Assert.True(report.MayHoldLeftOutContent, $"{holder}: extract does not say page 0 was kept whole");
        using var doc = PdfReader.Open(new MemoryStream(drawn), PdfDocumentOpenMode.Import);
        Assert.Null(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]); // an image
    }

    /// <summary>Page 1 draws an image holding the secret from resources of its own; page 0 reaches it, or page 1's
    /// content, by <paramref name="shape"/>, never by drawing. A shape ending in one of <see cref="Holders"/>: 6 0 R is
    /// not page 1's content (16 0 R) but a stream page 1 holds otherwise, holding the secret: its thumbnail (an
    /// image no page draws), its private data (/PieceInfo) or an embedded file of its annotation (carrying the
    /// type keys data roles check), or its font's /ToUnicode (a stream page 1 reads as data only).</summary>
    private static byte[] PrivateReferences(string shape)
    {
        var holder = Holders.FirstOrDefault(h => shape.EndsWith(h, StringComparison.Ordinal));
        if (holder is not null) shape = shape[..^holder.Length];
        var content1Extra = "";
        var pdf = new RawPdf().Obj(10, Courier).Stream(12, SecretImage, Secret, flate: false);
        var resources0 = "<< /Font << /F1 10 0 R >> >>";
        var page0Extra = "";
        var content0 = "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n";
        var contentDict0 = "";
        var resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> >>";
        var contentDict1 = "";
        var page1Extra = "";
        var catalogExtra = "";
        var bothDrawTheForm = false; // page 1 draws form 8 too
        string? contents1 = null; // page 1's /Contents, when not its content stream itself
        const string mark = " /HisuiPrivate 6 0 R"; // page 1's content, by a key no viewer reads
        switch (shape)
        {
            case "private key on a form":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>" + mark, "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "private key on an image":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Im1 8 0 R >> >>";
                pdf.Stream(8, GreenImage + mark, Green);
                content0 += "q 20 0 0 20 100 100 cm /Im1 Do Q\n";
                break;
            case "private key on a font":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                pdf.Obj(8, Courier[..^2] + mark + " >>");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                break;
            case "private key on a font descriptor":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /FontDescriptor 9 0 R >>")
                   .Obj(9, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                           "/Descent -157 /CapHeight 562 /StemV 51" + mark + " >>");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                break;
            case "private key on a pattern":
                resources0 = "<< /Font << /F1 10 0 R >> /Pattern << /P1 8 0 R >> >>";
                pdf.Stream(8, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>" + mark,
                    "1 0 0 rg 0 0 5 5 re f");
                content0 += "q /Pattern cs /P1 scn 20 20 50 50 re f Q\n";
                break;
            case "private key on an ExtGState":
                resources0 = $"<< /Font << /F1 10 0 R >> /ExtGState << /GS1 << /Type /ExtGState /CA 0.5 /ca 0.5{mark} >> >> >>";
                content0 += "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                break;
            case "private key on a shading":
                resources0 = "<< /Font << /F1 10 0 R >> /Shading << /Sh1 << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 30 0] " +
                             $"/Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >>{mark} >> >> >>";
                content0 += "q 250 100 30 30 re W n 1 0 0 1 250 100 cm /Sh1 sh Q\n";
                break;
            case "private key on a colour space":
                resources0 = $"<< /Font << /F1 10 0 R >> /ColorSpace << /CS1 [/CalRGB << /WhitePoint [0.9505 1 1.089]{mark} >>] >> >>";
                content0 += "q /CS1 cs 1 0 0 sc 140 20 30 30 re f Q\n";
                break;
            case "private key on a content stream":
                contentDict0 = mark.Trim();
                break;
            case "private key on an appearance stream":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 4 /AP << /N 8 0 R >> >>")
                   .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]" + mark, "0 0 1 rg 0 0 40 40 re f");
                break;
            case "page /PieceInfo and private key":
                // Not copied by PDFsharp's page import (only the boxes, /Rotate, /Resources, /Contents, /Annots are).
                page0Extra = " /PieceInfo << /Illustrator << /LastModified (D:20240101) /Private 40 0 R >> >> /HisuiPrivate 6 0 R";
                pdf.Obj(40, "<< /AIPrivateData1 6 0 R /AIPrivateData2 12 0 R >>");
                break;
            case "/PieceInfo on a form":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /PieceInfo << /Illustrator << /LastModified (D:20240101) /Private 40 0 R >> >>",
                       "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Obj(40, "<< /AIPrivateData1 6 0 R /AIPrivateData2 12 0 R >>");
                content0 += "/Fm1 Do\n";
                break;
            case "private key on an annotation":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 2 /HisuiPrivate 6 0 R >>");
                break;
            case "/Resources array":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources [<< /XObject << /Im2 12 0 R >> >>]",
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "category not a dictionary":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject [12 0 R] >>";
                break;
            // Keys and arrays a renderer does not read on a drawn form, whatever their name.
            case var named when named.StartsWith("private key named ", StringComparison.Ordinal):
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> {named.Split(' ')[3]} 6 0 R",
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "private key on a form with /HalftoneType 5":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HalftoneType 5" + mark,
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "reference in a form's /BBox":
            case "reference in a form's /Matrix":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /Resources << /Font << /F1 10 0 R >> >> " +
                              (shape.EndsWith("/BBox", StringComparison.Ordinal) ? "/BBox [0 0 300 300 6 0 R]" : "/BBox [0 0 300 300] /Matrix [1 0 0 1 0 0 6 0 R]"),
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "reference in /ProcSet":
                resources0 = "<< /Font << /F1 10 0 R >> /ProcSet [/PDF /Text 6 0 R] >>";
                break;
            // What an annotation holds that is not drawn (actions, files, media, popups and replies
            // outside /Annots, border style, a signature's value).
            case "private key on an action":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /Link /Rect [200 20 240 60] /Border [0 0 0] /A << /S /URI /URI (https://example.invalid){mark} >> >>");
                break;
            case "private key on a /Next action":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Link /Rect [200 20 240 60] /Border [0 0 0] /A << /S /URI /URI (https://example.invalid) " +
                            $"/Next << /S /URI /URI (https://example.invalid/2){mark} >> >> >>");
                break;
            case "private key on a widget's /AA":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (b) /Rect [200 20 240 60] /AA << /U << /S /JavaScript /JS (1) >>{mark} >> >>");
                break;
            case "private key on a file spec":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /FileAttachment /Rect [200 20 240 60] /F 2 /FS << /Type /Filespec /F (a.txt){mark} >> >>");
                break;
            case "private key on an orphan popup's /AP":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Text /Rect [200 20 220 40] /F 2 /Popup 21 0 R >>")
                   .Obj(21, "<< /Type /Annot /Subtype /Popup /Rect [200 60 280 100] /Parent 19 0 R /AP << /N 8 0 R >> >>")
                   .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 80 40]" + mark, "0 0 1 rg 0 0 80 40 re f");
                break;
            case "private key on a reply target outside /Annots":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Text /Rect [200 20 220 40] /F 2 /IRT 21 0 R >>")
                   .Obj(21, $"<< /Type /Annot /Subtype /Text /Rect [200 60 220 80] /F 2{mark} >>");
                break;
            case "private key on /RichMediaContent":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /RichMedia /Rect [200 20 240 60] /F 2 /RichMediaContent << /Assets << /Names [] >>{mark} >> >>");
                break;
            case "private key on /3DD":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /3D /Rect [200 20 240 60] /F 2 /3DD 8 0 R >>")
                   .Stream(8, "/Type /3D /Subtype /U3D" + mark, "");
                break;
            case "private key on a border style":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 2 /BS << /W 1{mark} >> >>");
                break;
            case "private key on a signature value":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (s) /Rect [0 0 0 0] /F 2 /V << /Type /Sig /Filter /Adobe.PPKLite{mark} >> >>");
                break;
            // Page 1's content (a stream with no /Subtype, /FunctionType, /PatternType, /ShadingType
            // or /N) where a kept page reads a dictionary, or an object of another kind.
            case "page 1's content as a form's /Group":
            case "page 1's content as a form's /OC":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> {(shape.EndsWith("/Group", StringComparison.Ordinal) ? "/Group" : "/OC")} 6 0 R",
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "page 1's content as an image's /SMask":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Im1 8 0 R >> >>";
                pdf.Stream(8, GreenImage + " /SMask 6 0 R", Green);
                content0 += "q 20 0 0 20 100 100 cm /Im1 Do Q\n";
                break;
            case "page 1's content under a private key of an OCG's /Usage":
                resources0 = "<< /Font << /F1 10 0 R >> /Properties << /OC1 8 0 R >> >>";
                pdf.Obj(8, "<< /Type /OCG /Name (Layer) /Usage << /Print << /PrintState /ON >> /HisuiPrivate 6 0 R >> >>");
                content0 += "/OC /OC1 BDC 0 1 0 rg 250 150 20 20 re f EMC\n";
                break;
            case "page 1's content under a private key of a type 5 halftone":
            case "page 1's content as an ExtGState's /TR":
                resources0 = "<< /Font << /F1 10 0 R >> /ExtGState << /GS1 8 0 R >> >>";
                pdf.Obj(8, shape.EndsWith("/TR", StringComparison.Ordinal)
                    ? "<< /Type /ExtGState /CA 0.5 /TR 6 0 R >>"
                    : "<< /Type /ExtGState /CA 0.5 /HT << /Type /Halftone /HalftoneType 5 " +
                      "/Default << /Type /Halftone /HalftoneType 1 /Frequency 60 /Angle 45 /SpotFunction /Round >> /HisuiPrivate 6 0 R >> >>");
                content0 += "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                break;
            case "page 1's content as a font descriptor's /Style":
            case "page 1's content as a font file":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                pdf.Obj(8, $"<< /Type /Font /Subtype /TrueType /BaseFont /Courier /FirstChar 32 /LastChar 126 /Widths [{string.Concat(Enumerable.Repeat("600 ", 95))}] " +
                           "/Encoding /WinAnsiEncoding /FontDescriptor 9 0 R >>")
                   .Obj(9, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                           $"/Descent -157 /CapHeight 562 /StemV 51 {(shape.EndsWith("/Style", StringComparison.Ordinal) ? "/Style" : "/FontFile2")} 6 0 R >>");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                break;
            case "page 1's content as a CIDFont's /CIDSystemInfo":
            case "page 1's content as a CMap":
            case "page 1's content as a /ToUnicode":
            case "page 1's content as a /CIDToGIDMap":
            case "page 1's content as a /CIDSet":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /DescendantFonts [9 0 R] " +
                           (shape.EndsWith("CMap", StringComparison.Ordinal) ? "/Encoding 6 0 R" : "/Encoding /Identity-H") +
                           (shape.EndsWith("/ToUnicode", StringComparison.Ordinal) ? " /ToUnicode 6 0 R" : "") + " >>")
                   .Obj(9, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /DW 600 /FontDescriptor 13 0 R " +
                           (shape.EndsWith("/CIDToGIDMap", StringComparison.Ordinal) ? "/CIDToGIDMap 6 0 R " : "/CIDToGIDMap /Identity ") +
                           (shape.EndsWith("/CIDSystemInfo", StringComparison.Ordinal) ? "/CIDSystemInfo 6 0 R" : "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >>") + " >>")
                   .Obj(13, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                            "/Descent -157 /CapHeight 562 /StemV 51" + (shape.EndsWith("/CIDSet", StringComparison.Ordinal) ? " /CIDSet 6 0 R" : "") + " >>");
                content0 += "BT /F3 12 Tf 20 150 Td <00410042> Tj ET\n";
                break;
            case "page 1's content as /JBIG2Globals of a stream not JBIG2-encoded":
                contentDict0 = "/DecodeParms << /JBIG2Globals 6 0 R >>";
                break;
            case "page 1's content as /JBIG2Globals":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Im1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode " +
                              "/DecodeParms << /JBIG2Globals 6 0 R >>", new byte[] { 0 }, flate: false);
                content0 += "q 20 0 0 20 100 100 cm /Im1 Do Q\n";
                break;
            case "page 1's content as an indexed lookup":
                resources0 = "<< /Font << /F1 10 0 R >> /ColorSpace << /CS1 [/Indexed /DeviceRGB 1 6 0 R] >> >>";
                content0 += "q /CS1 cs 1 sc 140 20 30 30 re f Q\n";
                break;
            case "page 1's content as an XObject with no /Subtype":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fx 6 0 R >> >>";
                content0 += "/Fx Do\n";
                break;
            case "page 1's content as a pattern":
                resources0 = "<< /Font << /F1 10 0 R >> /Pattern << /P1 6 0 R >> >>";
                content0 += "q /Pattern cs /P1 scn 20 20 50 50 re f Q\n";
                break;
            case "page 1's content as a shading":
                resources0 = "<< /Font << /F1 10 0 R >> /Shading << /Sh1 6 0 R >> >>";
                content0 += "q 250 100 30 30 re W n /Sh1 sh Q\n";
                break;
            case "page 1's content as an ICC profile":
                resources0 = "<< /Font << /F1 10 0 R >> /ColorSpace << /CS1 [/ICCBased 6 0 R] >> >>";
                content0 += "q /CS1 cs 1 0 0 sc 140 20 30 30 re f Q\n";
                break;
            // Page 1's content made a form (/Subtype /Form, /BBox), as an appearance no viewer draws.
            case "page 1's content as a hidden annotation's appearance":
            case "page 1's content as a NoView annotation's appearance":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, $"<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F {(shape.Contains("hidden", StringComparison.Ordinal) ? 2 : 36)} /AP << /N 6 0 R >> >>");
                break;
            case "page 1's content as an appearance state /AS does not select":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 4 /AS /Off /AP << /N << /Off 83 0 R /Zz 6 0 R >> >> >>")
                   .Stream(83, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 1 rg 0 0 40 40 re f");
                break;
            case "page 1's content as a check box's third state":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c) /Rect [200 20 240 60] /F 4 /AS /On /AP << /N << /On 82 0 R /Off 83 0 R /Zz 6 0 R >> >> >>")
                   .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 1 rg 0 0 40 40 re f")
                   .Stream(83, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "");
                break;
            // A string under a key no viewer reads, on a form both pages draw.
            case "a string under a private key of a form both pages draw":
            case "a string in the /BBox of a form both pages draw":
            // A name that needs #xx escapes, as a value or as a key no viewer reads.
            case "a #xx name under a private key of a form both pages draw":
            case "a #xx name as a private key of a form both pages draw":
            // Any value under a key no viewer reads, a name needing no escape, a number; numbers past a /BBox's four;
            // and (kind checks) a stream where the /BBox's numbers are read.
            case "a name under a private key of a form both pages draw":
            case "a name as a private key of a form both pages draw":
            case "integers under private keys of a form both pages draw":
            case "ASCII codes in the /BBox of a form both pages draw":
            case "a stream as the /BBox of a form both pages draw":
            case "a name in the /ProcSet of a form both pages draw":
                if (shape.Contains("/ProcSet", StringComparison.Ordinal)) pdf.Obj(86, $"[/PDF /IBAN-{Secret}]");
                bothDrawTheForm = true;
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /Resources << /Font << /F1 10 0 R >>" +
                              (shape.Contains("/ProcSet", StringComparison.Ordinal) ? " /ProcSet 86 0 R" : "") + " >> " + shape switch
                    {
                        "a string in the /BBox of a form both pages draw" => $"/BBox [0 0 300 300 (IBAN {Secret})]",
                        "a #xx name under a private key of a form both pages draw" => $"/BBox [0 0 300 300] /HisuiPrivate /IBAN#20{Secret}",
                        "a #xx name as a private key of a form both pages draw" => $"/BBox [0 0 300 300] /IBAN#20{Secret} true",
                        "a name under a private key of a form both pages draw" => $"/BBox [0 0 300 300] /HisuiPrivate /IBAN-{Secret}",
                        "a name as a private key of a form both pages draw" => $"/BBox [0 0 300 300] /IBAN-{Secret} true",
                        "integers under private keys of a form both pages draw" =>
                            "/BBox [0 0 300 300]" + string.Concat(Secret.Select((c, i) => $" /IBANCodes{i} {(int)c}")),
                        "ASCII codes in the /BBox of a form both pages draw" => $"/BBox [0 0 300 300 {SecretCodes}]",
                        "a stream as the /BBox of a form both pages draw" => "/BBox 61 0 R",
                        "a name in the /ProcSet of a form both pages draw" => "/BBox [0 0 300 300]",
                        _ => $"/BBox [0 0 300 300] /HisuiPrivate (IBAN {Secret})",
                    },
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                if (shape.Contains("a stream as", StringComparison.Ordinal)) pdf.Stream(61, "", $"IBAN {Secret}");
                content0 += "/Fm1 Do\n";
                break;
            // An object both pages read in one slot, of another kind than its role reads (a function
            // or a shading of a dictionary type written as a stream, an ICC profile without /N), holding the secret.
            case "a type 2 function written as a stream, as the /TR of an ExtGState both pages set":
            case "a type 2 shading written as a stream, both pages paint":
            case "an ICC profile without /N, both pages paint in it":
                var (category, entry, use) = shape switch
                {
                    "a type 2 function written as a stream, as the /TR of an ExtGState both pages set" =>
                        ("/ExtGState", "/GS1 << /Type /ExtGState /CA 0.5 /TR 61 0 R >>", "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n"),
                    "a type 2 shading written as a stream, both pages paint" => ("/Shading", "/Sh1 61 0 R", "q 250 100 30 30 re W n /Sh1 sh Q\n"),
                    _ => ("/ColorSpace", "/CS1 [/ICCBased 61 0 R]", "q /CS1 cs 1 0 0 sc 140 20 30 30 re f Q\n"),
                };
                resources0 = $"<< /Font << /F1 10 0 R >> {category} << {entry} >> >>";
                resources1 = $"<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> {category} << {entry} >> >>";
                content0 += use;
                content1Extra = use;
                pdf.Stream(61, shape switch
                {
                    "a type 2 function written as a stream, as the /TR of an ExtGState both pages set" => "/FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1",
                    "a type 2 shading written as a stream, both pages paint" => "/ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 30 0] /Function 62 0 R",
                    _ => "/Alternate /DeviceRGB",
                }, $"IBAN {Secret}");
                pdf.Obj(62, "<< /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >>");
                break;
            case "a usage entry no viewer reads, holding a string of page 1's":
                resources0 = "<< /Font << /F1 10 0 R >> /Properties << /OC1 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /Properties << /P9 41 0 R >> >>";
                pdf.Obj(8, "<< /Type /OCG /Name (Layer) /Usage << /Print << /PrintState /ON >> /HisuiPrivate 41 0 R >> >>")
                   .Obj(41, $"<< /Lang (IBAN {Secret}) >>");
                content0 += "/OC /OC1 BDC 0 1 0 rg 250 150 20 20 re f EMC\n";
                break;
            case "page 1's content as an annotation's appearance":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 4 /AP << /N 6 0 R >> >>");
                break;
            case "page 1's content as a Type 3 glyph":
            // Page 0's font names page 1's glyph by another name (/z, never shown), page 1 shows it as /a.
            case "page 1's content as a Type 3 glyph of another name":
                if (shape.EndsWith("another name", StringComparison.Ordinal))
                {
                    resources0 = "<< /Font << /F1 10 0 R /T3 8 0 R >> >>";
                    pdf.Obj(8, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 83 0 R /z 6 0 R >> " +
                               "/Encoding << /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
                       .Stream(83, "", "1000 0 d0 0 0 1000 1000 re f");
                    content0 += "BT /T3 12 Tf 100 60 Td (a) Tj ET\n";
                    break;
                }
                resources0 = "<< /Font << /F1 10 0 R /T3 8 0 R >> >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> " +
                           "/Encoding << /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>");
                content0 += "BT /T3 12 Tf 100 60 Td (a) Tj ET\n";
                break;
            case "page 1's hidden appearance as a /ToUnicode":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                page1Extra = " /Annots [20 0 R]";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 14 0 R >>")
                   .Obj(20, "<< /Type /Annot /Subtype /Square /Rect [0 0 300 300] /F 2 /AP << /N 14 0 R >> >>")
                   .Stream(14, "/Type /XObject /Subtype /Form", // the page's /F1; nothing else below it (a /BBox would be unused)
                       $"BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                break;
            // An icon or a button state no viewer draws (Pdfium_DrawsAnIconOrAButtonStateOnlyWhereItIsUsed).
            case "page 1's content as an icon on a Square":
            case "page 1's content as an icon on a check box":
            case "page 1's content as an icon on a push button with an appearance":
            case "page 1's content as a push button's rollover icon":
            case "page 1's content as a push button's icon with /TP 0":
            case "page 1's content as a hidden push button's icon":
            case "page 1's content as a push button's icon on a Square":
            case "page 1's content as /Off of a Square with /FT /Btn":
            case "page 1's content as /Off of a read-only check box":
            // The down and rollover appearances, and /Off where /V names a state the dictionary has.
            case "page 1's content as an annotation's /D appearance":
            case "page 1's content as an annotation's /R appearance":
            case "page 1's content as /Off where /V names a state":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Rect [200 20 240 60] " + (shape.Contains("hidden", StringComparison.Ordinal) ? "/F 6 " : "/F 4 ") + shape switch
                    {
                        "page 1's content as an icon on a Square" => "/Subtype /Square /MK << /I 6 0 R /TP 1 >>",
                        "page 1's content as an icon on a check box" => "/Subtype /Widget /FT /Btn /T (c) /AS /Off /MK << /I 6 0 R /TP 1 >>",
                        "page 1's content as an icon on a push button with an appearance" => "/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /MK << /I 6 0 R /TP 1 >> /AP << /N 82 0 R >>",
                        "page 1's content as a push button's rollover icon" => "/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /MK << /RI 6 0 R /IX 6 0 R /TP 1 >>",
                        "page 1's content as a push button's icon with /TP 0" => "/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /MK << /I 6 0 R /TP 0 >>",
                        "page 1's content as a hidden push button's icon" => "/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /MK << /I 6 0 R /TP 1 >>",
                        "page 1's content as a push button's icon on a Square" => "/Subtype /Square /FT /Btn /Ff 65536 /T (b) /MK << /I 6 0 R /TP 1 >>",
                        "page 1's content as /Off of a Square with /FT /Btn" => "/Subtype /Square /FT /Btn /AS /X /AP << /N << /X 82 0 R /Off 6 0 R >> >>",
                        "page 1's content as an annotation's /D appearance" => "/Subtype /Square /AP << /N 82 0 R /D 6 0 R >>",
                        "page 1's content as an annotation's /R appearance" => "/Subtype /Square /AP << /N 82 0 R /R 6 0 R >>",
                        "page 1's content as /Off where /V names a state" => "/Subtype /Square /V /Zz /AP << /N << /Zz 82 0 R /Off 6 0 R >> >>",
                        _ => "/Subtype /Widget /FT /Btn /Ff 1 /T (c) /AS /On /AP << /N << /On 82 0 R /Off 6 0 R >> >>",
                    } + " >>")
                   .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 1 rg 0 0 40 40 re f");
                break;
            // A name in the page's resources only something no viewer draws looks up there.
            case "an XObject only an unshown Type 3 glyph names":
            case "an XObject only a Type 3 glyph shown with another font names":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                resources0 = "<< /Font << /F1 10 0 R /T3 8 0 R >> /XObject << /Fx 6 0 R >> >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 83 0 R /b 84 0 R >> " +
                           "/Encoding << /Differences [97 /a /b] >> /FirstChar 97 /LastChar 98 /Widths [1000 1000] >>")
                   .Stream(83, "", "1000 0 d0 0 0 1000 1000 re f")
                   .Stream(84, "", "1000 0 d0 /Fx Do");
                content0 += "BT /T3 12 Tf 100 60 Td (a) Tj ET\n" + (shape.Contains("another font", StringComparison.Ordinal) ? "BT /F1 12 Tf 100 40 Td (b) Tj ET\n" : "");
                break;
            case "an XObject only a hidden appearance names":
            case "an XObject only a check box's icon names":
            case "an XObject only a hidden push button's icon names":
                contentDict1 = "/Type /XObject /Subtype /Form /BBox [0 0 300 300]";
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fx 6 0 R >> >>";
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, shape switch
                    {
                        "an XObject only a hidden appearance names" => "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 2 /AP << /N 85 0 R >> >>",
                        "an XObject only a hidden push button's icon names" => "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (b) /Rect [200 20 240 60] /F 2 /MK << /I 85 0 R /TP 1 >> >>",
                        _ => "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c) /Rect [200 20 240 60] /F 4 /AS /Off /MK << /I 85 0 R /TP 1 >> /AP << /N << /Off 82 0 R >> >> >>",
                    })
                   .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 1 rg 0 0 40 40 re f")
                   .Stream(85, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "/Fx Do");
                break;
            // A stream page 1 draws without a /Subtype (PDFium draws it) as a kept font's /ToUnicode.
            case "page 1's appearance without /Subtype as a /ToUnicode":
            case "page 1's soft mask group without /Subtype as a /ToUnicode":
            case "page 1's image soft mask without /Subtype as a /ToUnicode":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 14 0 R >>");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                if (shape.StartsWith("page 1's appearance", StringComparison.Ordinal))
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(20, "<< /Type /Annot /Subtype /Square /Rect [0 0 300 300] /F 4 /AP << /N 14 0 R >> >>")
                       .Stream(14, "", $"BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET"); // no /BBox: an array /ToUnicode does not read
                }
                else if (shape.StartsWith("page 1's soft mask", StringComparison.Ordinal))
                {
                    resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /ExtGState << /GS9 << /Type /ExtGState /SMask << /S /Luminosity /G 14 0 R >> >> >> >>";
                    content1Extra = "q /GS9 gs 0 0 1 rg 0 0 300 100 re f Q\n";
                    pdf.Stream(14, "", $"1 g BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET");
                }
                else
                {
                    resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R /Im9 47 0 R >> >>";
                    content1Extra = "q 270 0 0 30 10 120 cm /Im9 Do Q\n";
                    pdf.Stream(47, "/Type /XObject /Subtype /Image /Width 27 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /SMask 14 0 R", new byte[27], flate: false)
                       .Stream(14, "/Width 27 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", Secret, flate: false);
                }
                break;
            // Page 1's soft mask names page 1 by /P, so page 0's cut takes it out of the ExtGState
            // both reach (as page 0's font descriptor's /Style); page 0's font reads the mask's group as its /ToUnicode.
            case "page 1's soft mask group, cut from an ExtGState page 0 reaches, as a /ToUnicode":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /ExtGState << /GS9 50 0 R >> >>";
                content1Extra = "q /GS9 gs 0 0 1 rg 0 0 300 100 re f Q\n";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /FontDescriptor 9 0 R /ToUnicode 45 0 R >>")
                   .Obj(9, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox 48 0 R /ItalicAngle 0 /Ascent 629 " +
                           "/Descent -157 /CapHeight 562 /StemV 51 /Style 50 0 R >>")
                   .Obj(48, "[-23 -250 715 805]")
                   .Obj(50, "<< /Type /ExtGState /SMask 51 0 R >>")
                   .Obj(51, "<< /Type /Mask /S /Luminosity /G 45 0 R /P 4 0 R >>")
                   // Nothing below the group but what page 0 uses (its /BBox is the descriptor's /FontBBox): only the group
                   // itself tells (it is drawn by page 1, through the edge page 0's cut takes out).
                   .Stream(45, "/Type /XObject /Subtype /Form /BBox 48 0 R", $"1 g 0 0 300 100 re f % IBAN {Secret}");
                content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                break;
            // JBIG2 globals in the parameters of another filter of a filter array are not read.
            case "page 1's content as /JBIG2Globals of the filter before /JBIG2Decode":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Im1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter [/FlateDecode /JBIG2Decode] " +
                              "/DecodeParms [<< /JBIG2Globals 6 0 R >> null]", ZlibOfZero, flate: false);
                content0 += "q 20 0 0 20 100 100 cm /Im1 Do Q\n";
                break;
            // An indirect string or name page 1 holds, under a key no viewer reads of a form page 0 draws.
            case "an indirect string page 1's note shows, under a private key of a form page 0 draws":
            case "an indirect name page 1 holds, under a private key of a form page 0 draws":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 50 0 R",
                       "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Obj(50, shape.Contains("string", StringComparison.Ordinal) ? $"(IBAN {Secret})" : $"/IBAN#20{Secret}")
                   .Obj(20, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 " +
                            (shape.Contains("string", StringComparison.Ordinal) ? "/Contents" : "/HisuiName") + " 50 0 R >>");
                page1Extra = " /Annots [20 0 R]";
                content0 += "/Fm1 Do\n";
                break;
            // An indirect string page 1's note shows, under a key a viewer reads a string under on page 0.
            case "an indirect string page 1's note shows, as a font's /Registry":
            case "an indirect string page 1's note shows, as a form's /LastModified":
                if (shape.EndsWith("/Registry", StringComparison.Ordinal))
                {
                    resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                    pdf.Obj(8, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /Encoding /Identity-H /DescendantFonts [9 0 R] >>")
                       .Obj(9, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /DW 600 /CIDToGIDMap /Identity " +
                               "/CIDSystemInfo << /Registry 50 0 R /Ordering (Identity) /Supplement 0 >> /FontDescriptor 13 0 R >>")
                       .Obj(13, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                                "/Descent -157 /CapHeight 562 /StemV 51 >>");
                    content0 += "BT /F3 12 Tf 20 150 Td <00410042> Tj ET\n";
                }
                else
                {
                    resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                    pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /LastModified 50 0 R",
                        "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                    content0 += "/Fm1 Do\n";
                }
                pdf.Obj(50, $"(IBAN {Secret})")
                   .Obj(20, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 /Contents 50 0 R >>");
                page1Extra = " /Annots [20 0 R]";
                break;
            // A value page 1 owns through its widget's /Parent (a field all of whose widgets are on
            // page 1), and the /ActualText of a structure element under one marked on page 1.
            case "page 1's field value, owned through /Parent, under a private key of a form page 0 draws":
            case "page 1's field value stream, owned through /Parent, as a /ToUnicode":
            case "page 1's structure element's child's /ActualText under a private key of a form page 0 draws":
            // The same field written as a stream (a viewer reads a stream's dictionary as the field), and the
            // same field also a kid of a structure element marked on page 0 (no structure element, so not page 0's).
            case "page 1's field value, its field a stream, under a private key of a form page 0 draws":
            case "page 1's field value, its field a stream page 0 lists as an annotation, under a private key of a form page 0 draws":
            case "page 1's field value, its field a kid of a tag marked on page 0, under a private key of a form page 0 draws":
                if (shape.Contains("/ToUnicode", StringComparison.Ordinal))
                {
                    resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                    pdf.Obj(8, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 55 0 R >>");
                    content0 += "BT /F3 12 Tf 20 150 Td (Font) Tj ET\n";
                }
                else
                {
                    resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                    pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 55 0 R",
                        "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                    content0 += "/Fm1 Do\n";
                }
                if (shape.Contains("structure", StringComparison.Ordinal))
                {
                    catalogExtra = " /StructTreeRoot 22 0 R /MarkInfo << /Marked true >>";
                    pdf.Obj(22, "<< /Type /StructTreeRoot /K 23 0 R >>")
                       .Obj(23, "<< /Type /StructElem /S /P /P 22 0 R /Pg 4 0 R /K 24 0 R >>")
                       .Obj(24, "<< /Type /StructElem /S /Span /P 23 0 R /ActualText 55 0 R /K 0 >>")
                       .Obj(55, $"(IBAN {Secret})");
                }
                else
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(20, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R >>");
                    if (shape.Contains("page 0 lists", StringComparison.Ordinal)) page0Extra = " /Annots [21 0 R]";
                    if (shape.Contains("a stream", StringComparison.Ordinal)) pdf.Stream(21, "/FT /Tx /T (iban) /V 55 0 R /Kids [20 0 R]", "", flate: false);
                    // Under the structure element, without /Kids: what is read from the field's own entries, not from its kids.
                    else pdf.Obj(21, "<< /FT /Tx /T (iban) /V 55 0 R" + (shape.Contains("marked on page 0", StringComparison.Ordinal) ? "" : " /Kids [20 0 R]") + " >>");
                    if (shape.Contains("marked on page 0", StringComparison.Ordinal))
                    {
                        catalogExtra = " /StructTreeRoot 22 0 R";
                        pdf.Obj(22, "<< /Type /StructTreeRoot /K 23 0 R >>")
                           .Obj(23, "<< /Type /StructElem /S /P /P 22 0 R /Pg 3 0 R /K 21 0 R >>");
                    }
                    if (shape.Contains("stream", StringComparison.Ordinal)) pdf.Stream(55, "", $"IBAN {Secret}", flate: false);
                    else pdf.Obj(55, $"(IBAN {Secret})");
                }
                break;
            // Page 0 sets as a font (and shows text in) the stream page 1 sets as a font: one slot on both sides,
            // but a stream is no font (the role's kind check fails), so the slot is unknown and the stream leaky.
            // A note whose /P is page 1 and that page 1 does not list (found by the cut, from a form page 0 draws):
            // its string, under another private key of that form, is page 1's.
            case "a string of a note page 1 owns by /P only, under a private key of a form page 0 draws":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 55 0 R /HisuiNote 20 0 R",
                        "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Obj(20, "<< /Type /Annot /Subtype /Text /Rect [0 0 10 10] /P 4 0 R /Contents 55 0 R >>")
                   .Obj(55, $"(IBAN {Secret})");
                content0 += "/Fm1 Do\n";
                break;
            case "page 1's content set by both pages as a font":
                resources0 = "<< /Font << /F1 10 0 R /F9 6 0 R >> >>";
                content0 += "BT /F9 12 Tf 20 150 Td (x) Tj ET\n";
                break;
            // What a kept page claims to own: only a
            // dictionary of an owned kind is owned, and only through links its owner gives back.
            case "page 0's annotation whose /Parent is page 1's content":
                page0Extra = " /Annots [19 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 /Parent 6 0 R >>");
                break;
            case "page 1's content listed as page 0's annotation":
                page0Extra = " /Annots [6 0 R]";
                break;
            case "private key on a form, page 1's content under a structure element marked on page 0":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>" + mark, "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Obj(22, "<< /Type /StructTreeRoot /K 23 0 R >>")
                   .Obj(23, "<< /Type /StructElem /S /P /P 22 0 R /Pg 3 0 R /K 6 0 R >>");
                catalogExtra = " /StructTreeRoot 22 0 R";
                content0 += "/Fm1 Do\n";
                break;
            case "a popup page 0 lists, whose /Parent is page 1's note":
            case "a popup page 0 lists, whose /Parent is page 1's note naming it its /Popup":
            // A widget's /Parent chain goes up fields only.
            case "a widget page 0 lists, whose /Parent is page 1's note":
                page0Extra = " /Annots [19 0 R]";
                page1Extra = " /Annots [20 0 R]";
                pdf.Obj(19, shape.Contains("widget", StringComparison.Ordinal)
                    ? "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /Rect [0 0 20 20] /F 4 /Parent 20 0 R >>"
                    : "<< /Type /Annot /Subtype /Popup /Rect [0 0 20 20] /Parent 20 0 R >>")
                   .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 /Contents (IBAN {Secret})" +
                            (shape.EndsWith("/Popup", StringComparison.Ordinal) ? " /Popup 19 0 R" : "") + " >>");
                break;
            // A node only page 1 owns, under a private key of a form page 0 draws: a structure element marked on
            // page 1 (IsGone reads the structure tree), a thread whose beads are on page 1 (its /I is the thread's).
            case "a structure element marked on page 1, under a private key of a form page 0 draws":
            case "a thread of page 1's beads, under a private key of a form page 0 draws":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                var structure = shape.StartsWith("a structure", StringComparison.Ordinal);
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate " +
                              (structure ? "24 0 R" : "31 0 R"), "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                if (structure)
                {
                    catalogExtra = " /StructTreeRoot 22 0 R";
                    pdf.Obj(22, "<< /Type /StructTreeRoot /K 23 0 R >>")
                       .Obj(23, "<< /Type /StructElem /S /P /P 22 0 R /Pg 4 0 R /K 24 0 R >>")
                       .Obj(24, $"<< /Type /StructElem /S /Span /P 23 0 R /ActualText (IBAN {Secret}) /K 0 >>");
                }
                else
                {
                    catalogExtra = " /Threads [31 0 R]";
                    page1Extra = " /B [30 0 R]";
                    pdf.Obj(30, "<< /Type /Bead /T 31 0 R /P 4 0 R /R [0 0 10 10] /N 30 0 R /V 30 0 R >>")
                       .Obj(31, $"<< /Type /Thread /F 30 0 R /I << /Title (IBAN {Secret}) >> >>");
                }
                content0 += "/Fm1 Do\n";
                break;
            // Slot namespaces. An appearance state named /G and a soft mask's group; a usage's /User
            // name and a layer's name.
            case "page 1's soft mask group as page 0's appearance state /G":
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /ExtGState << /GS9 << /Type /ExtGState /SMask << /S /Luminosity /G 14 0 R >> >> >> >>";
                content1Extra = "q /GS9 gs 0 0 1 rg 0 0 300 100 re f Q\n";
                page0Extra = " /Annots [19 0 R]";
                pdf.Stream(14, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>", $"1 g BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET")
                   .Obj(19, "<< /Type /Annot /Subtype /Square /Rect [200 20 240 60] /F 4 /AS /Off /AP << /N << /Off 82 0 R /G 14 0 R >> >> >>")
                   .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 1 rg 0 0 40 40 re f");
                break;
            case "page 1's appearance state /G as page 0's soft mask group":
                resources0 = "<< /Font << /F1 10 0 R >> /ExtGState << /GS1 << /Type /ExtGState /SMask << /S /Luminosity /G 14 0 R >> >> >> >>";
                content0 += "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                page1Extra = " /Annots [20 0 R]";
                pdf.Obj(20, "<< /Type /Annot /Subtype /Square /Rect [0 0 300 300] /F 4 /AS /G /AP << /N << /G 14 0 R >> >> >>")
                   .Stream(14, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>", $"BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET");
                break;
            case "page 1's layer name as the /User name of page 0's layer usage":
            case "page 1's /User name as page 0's layer name":
                var userFirst = shape.StartsWith("page 1's layer", StringComparison.Ordinal);
                resources0 = "<< /Font << /F1 10 0 R >> /Properties << /OC1 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /Properties << /OC9 41 0 R >> >>";
                content0 += "/OC /OC1 BDC 0 1 0 rg 250 150 20 20 re f EMC\n";
                content1Extra = "/OC /OC9 BDC 0 0 1 rg 0 0 10 10 re f EMC\n";
                const string usage = "<< /Type /OCG /Name (Layer) /Usage << /User << /Type /Ind /Name 55 0 R >> >> >>";
                pdf.Obj(8, userFirst ? usage : "<< /Type /OCG /Name 55 0 R >>")
                   .Obj(41, userFirst ? "<< /Type /OCG /Name 55 0 R >>" : usage)
                   .Obj(55, $"(IBAN {Secret})");
                break;
            // A field whose widgets are all on page 1, as the /Parent of a note page 0 lists (a widget's field is
            // its page's too: PDFium draws the widget with the value it inherits, /Kids or not): page 1's, cut whole.
            case "page 0's note whose /Parent is page 1's field":
                page0Extra = " /Annots [19 0 R]";
                page1Extra = " /Annots [20 0 R]";
                pdf.Obj(19, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 /Parent 21 0 R >>")
                   .Obj(20, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R /P 4 0 R >>")
                   .Obj(21, $"<< /FT /Tx /T (iban) /V (IBAN {Secret}) /Kids [20 0 R] >>");
                break;
            // A value no viewer reads in a map of names (a glyph map), past a font's /LastChar, under a key
            // of a type 1 halftone.
            case "a name as a glyph name of a Type 3 font both pages use":
            case "widths past /LastChar of a font both pages use":
            case "a #xx name as a key of a type 1 halftone both pages set":
            case "a #xx name as a key of a type 1 halftone, holding a dictionary, both pages set":
                var (fonts, use3) = shape switch
                {
                    "a name as a glyph name of a Type 3 font both pages use" => ("/T3 57 0 R", "BT /T3 12 Tf 100 60 Td (a) Tj ET\n"),
                    "widths past /LastChar of a font both pages use" => ("/F8 58 0 R", "BT /F8 12 Tf 100 60 Td ( ) Tj ET\n"),
                    _ => ("", "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n"),
                };
                var gs = shape.Contains("halftone", StringComparison.Ordinal) ? " /ExtGState << /GS1 59 0 R >>" : "";
                resources0 = $"<< /Font << /F1 10 0 R {fonts} >>{gs} >>";
                resources1 = $"<< /Font << /F1 10 0 R {fonts} >> /XObject << /Im2 12 0 R >>{gs} >>";
                content0 += use3;
                content1Extra = use3;
                pdf.Obj(57, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] " +
                            $"/CharProcs << /a 83 0 R /IBAN-{Secret} 0 >> /Encoding << /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
                   .Stream(83, "", "1000 0 d0 0 0 1000 1000 re f")
                   .Obj(58, $"<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 32 /Widths [600 {SecretCodes}] >>")
                   .Obj(59, "<< /Type /ExtGState /HT 87 0 R >>")
                   .Obj(87, $"<< /Type /Halftone /HalftoneType 1 /Frequency 60 /Angle 45 /SpotFunction /Round /IBAN#20{Secret} " +
                            (shape.Contains("holding", StringComparison.Ordinal) ? "<< /HalftoneType 1 >>" : "true") + " >>");
                break;
            // PDFsharp copies the catalog and the page tree whole, every page with them
            // (PdfSharp_PageImportOfAReferenceToTheDocument_CopiesEveryPage).
            case "private key on a form, to the catalog":
            case "private key on a form, to the page tree":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate " +
                              (shape.EndsWith("catalog", StringComparison.Ordinal) ? "1 0 R" : "2 0 R"), "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            // The role half of the slot. Page 1's content (an array of one stream, typed as
            // a type 4 function) is read at a list place, as page 0's transfer functions are: one key ("[]"), two roles.
            case "page 1's content as the /TR functions of an ExtGState page 0 sets":
                contents1 = "[6 0 R]";
                contentDict1 = "/FunctionType 4";
                resources0 = "<< /Font << /F1 10 0 R >> /ExtGState << /GS1 << /Type /ExtGState /CA 0.5 /TR [6 0 R 6 0 R 6 0 R 6 0 R] >> >> >>";
                content0 += "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                break;
            // A structure element written as a stream (its dictionary reads as one, as a
            // field's does), marked on page 1; its child, with no /Pg of its own, is page 1's too.
            case "a structure element under a stream element marked on page 1, under a private key of a form page 0 draws":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 24 0 R",
                       "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Stream(23, "/Type /StructElem /S /P /Pg 4 0 R /K 24 0 R", "", flate: false)
                   .Obj(24, $"<< /Type /StructElem /S /Span /ActualText (IBAN {Secret}) /K 0 >>")
                   .Obj(22, "<< /Type /StructTreeRoot /K 23 0 R >>");
                catalogExtra = " /StructTreeRoot 22 0 R";
                content0 += "/Fm1 Do\n";
                break;
            // An indirect string's slot names the kind of its holder, not only its role. A
            // layer usage's /User name is no font's /CIDSystemInfo (which reads no /Name), and a property list that is no
            // optional content group has no name.
            case "page 1's /User name as the /Name of page 0's font's /CIDSystemInfo":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /Properties << /OC9 41 0 R >> >>";
                content1Extra = "/OC /OC9 BDC 0 0 1 rg 0 0 10 10 re f EMC\n";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /Encoding /Identity-H /DescendantFonts [9 0 R] >>")
                   .Obj(9, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /DW 600 /CIDToGIDMap /Identity " +
                           "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 /Name 55 0 R >> /FontDescriptor 13 0 R >>")
                   .Obj(13, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                            "/Descent -157 /CapHeight 562 /StemV 51 >>")
                   .Obj(41, "<< /Type /OCG /Name (Layer) /Usage << /User << /Type /Ind /Name 55 0 R >> >> >>")
                   .Obj(55, $"(IBAN {Secret})");
                content0 += "BT /F3 12 Tf 20 150 Td <00410042> Tj ET\n";
                break;
            case "page 1's layer name as the /Name of a property list page 0 marks content with":
                resources0 = "<< /Font << /F1 10 0 R >> /Properties << /P0 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /Properties << /OC9 41 0 R >> >>";
                content0 += "/Span /P0 BDC 0 1 0 rg 250 150 20 20 re f EMC\n";
                content1Extra = "/OC /OC9 BDC 0 0 1 rg 0 0 10 10 re f EMC\n";
                pdf.Obj(8, "<< /Name 55 0 R >>")
                   .Obj(41, "<< /Type /OCG /Name 55 0 R >>")
                   .Obj(55, $"(IBAN {Secret})");
                break;
            // A field with widgets on page 0 and page 1 is leaky, however page 0's widget is
            // drawn and whether or not the field's /Kids lists it. Page 1's widget is the
            // field itself, or a kid of it.
            case "page 1's filled-in field, the /Parent of a hidden widget page 0 lists":
            case "page 1's filled-in field, the /Parent of a hidden widget page 0 lists, not in its /Kids":
                page0Extra = " /Annots [41 0 R]";
                if (shape.EndsWith("/Kids", StringComparison.Ordinal))
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(20, "<< /Type /Annot /Subtype /Widget /Rect [20 20 200 40] /F 4 /Parent 40 0 R >>")
                       .Obj(40, $"<< /FT /Tx /T (iban) /V (IBAN {Secret}) /TU (IBAN {Secret}) /Kids [20 0 R] >>");
                }
                else
                {
                    page1Extra = " /Annots [40 0 R]";
                    pdf.Obj(40, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (iban) /V (IBAN {Secret}) /Rect [20 20 200 40] /F 4 >>");
                }
                pdf.Obj(41, "<< /Type /Annot /Subtype /Widget /Parent 40 0 R /Rect [0 0 0 0] /F 2 >>");
                catalogExtra = " /AcroForm << /Fields [40 0 R] >>";
                break;
            // Page 0 lists page 1's field (no widget) as an annotation of its own: page 1's widget inherits from it,
            // so it spans the cut whoever owns it.
            case "page 1's field, listed as an annotation by page 0":
                page0Extra = " /Annots [40 0 R]";
                page1Extra = " /Annots [20 0 R]";
                pdf.Obj(20, "<< /Type /Annot /Subtype /Widget /Rect [20 20 200 40] /F 4 /Parent 40 0 R >>")
                   .Obj(40, $"<< /FT /Tx /T (iban) /V (IBAN {Secret}) /Kids [20 0 R] >>");
                catalogExtra = " /AcroForm << /Fields [40 0 R] >>";
                break;
            // A widget inherits through any /Parent, a field or not (PDFium, 32
            // levels): page 1's widget's /Parent holding only /Opt is page 1's.
            case "page 1's widget's /Parent holding only /Opt, under a private key of a form page 0 draws":
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                pdf.Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 41 0 R",
                       "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
                   .Obj(40, "<< /Type /Annot /Subtype /Widget /FT /Ch /T (c) /Rect [20 20 200 40] /F 4 /Parent 41 0 R >>")
                   .Obj(41, $"<< /Opt [(IBAN {Secret})] >>");
                page1Extra = " /Annots [40 0 R]";
                content0 += "/Fm1 Do\n";
                break;
            // A name under a key ISO 32000 gives a fixed set of names, outside that
            // set; a name in an array of numbers.
            case "a /Type outside its names on a form both pages draw":
                bothDrawTheForm = true;
                resources0 = "<< /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R /Fm1 8 0 R >> >>";
                pdf.Stream(8, $"/Type /IBAN-{Secret} /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>",
                    "BT /F1 12 Tf 20 100 Td (Form) Tj ET");
                content0 += "/Fm1 Do\n";
                break;
            case "a blend mode outside its names on an ExtGState both pages set":
            case "a name in the dash array of an ExtGState both pages set":
                resources0 = "<< /Font << /F1 10 0 R >> /ExtGState << /GS1 59 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /ExtGState << /GS1 59 0 R >> >>";
                content0 += "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                content1Extra = "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q\n";
                pdf.Obj(59, shape.Contains("blend", StringComparison.Ordinal)
                    ? $"<< /Type /ExtGState /BM /IBAN-{Secret} >>"
                    : $"<< /Type /ExtGState /D [[3 2] 0 /IBAN-{Secret}] >>");
                break;
            // Page 1's widget reaches the field
            // that page 0's hidden widget names as /Parent the way Hisui's own inheritance climbs (PdfTreeWalk:
            // any dictionary or stream, 255 levels): through a note page 1 lists, through a node typed as a document node
            // (fail-safe: the index can't be told), far up, from a stream widget, or past the cap (fail-safe).
            case var chain when chain.StartsWith("page 1's filled-in field, ", StringComparison.Ordinal) && chain.EndsWith(" the /Parent of a hidden widget page 0 lists", StringComparison.Ordinal):
            // One field by full name, or by /Kids alone.
            case "page 1's filled-in field, sharing its full name with a hidden widget page 0 lists":
            case "page 1's filled-in field, sharing its full name by its /Kids route with a hidden widget page 0 lists":
            case "page 1's widget, in the /Kids of the filled-in field of a hidden widget page 0 lists, without /Parent back":
                page0Extra = " /Annots [41 0 R]";
                catalogExtra = " /AcroForm << /Fields [40 0 R] >>";
                var field = $"/FT /Tx /T (iban) /V (IBAN {Secret}) /TU (IBAN {Secret})";
                if (shape.StartsWith("page 1's filled-in field, sharing its full name", StringComparison.Ordinal))
                {
                    // Two fields, each its own widget: page 0's hidden one, page 1's; Hisui fills both by the name.
                    page1Extra = " /Annots [20 0 R]";
                    if (shape.Contains("/Kids route", StringComparison.Ordinal))
                    {
                        // 41 is "a.iban" by its own /T; 20 is "a.iban" only by the route /Fields → 40 → 20 (no /Parent).
                        pdf.Obj(41, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (a.iban) /V (IBAN {Secret}) /Rect [0 0 0 0] /F 2 >>")
                           .Obj(40, "<< /T (a) /Kids [20 0 R] >>")
                           .Obj(20, $"<< /Type /Annot /Subtype /Widget {field} /Rect [20 20 200 40] /F 4 >>");
                        catalogExtra = " /AcroForm << /Fields [40 0 R 41 0 R] >>";
                    }
                    else
                    {
                        pdf.Obj(41, $"<< /Type /Annot /Subtype /Widget {field} /Rect [0 0 0 0] /F 2 >>")
                           .Obj(20, $"<< /Type /Annot /Subtype /Widget {field} /Rect [20 20 200 40] /F 4 >>");
                        catalogExtra = " /AcroForm << /Fields [20 0 R 41 0 R] >>";
                    }
                    break;
                }
                pdf.Obj(41, "<< /Type /Annot /Subtype /Widget /Parent 40 0 R /Rect [0 0 0 0] /F 2 >>");
                if (shape.Contains("without /Parent back", StringComparison.Ordinal))
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(20, "<< /Type /Annot /Subtype /Widget /Rect [20 20 200 40] /F 4 >>")
                       .Obj(40, $"<< {field} /Kids [41 0 R 20 0 R] >>");
                    break;
                }
                pdf.Obj(40, $"<< {field} /Kids [41 0 R] >>");
                const string widget1 = "/Type /Annot /Subtype /Widget /Rect [20 20 200 40] /F 4";
                if (shape.Contains("above page 1's note", StringComparison.Ordinal))
                {
                    page1Extra = " /Annots [21 0 R 20 0 R]";
                    pdf.Obj(21, "<< /Type /Annot /Subtype /Text /Rect [0 0 0 0] /F 2 /Parent 40 0 R >>")
                       .Obj(20, $"<< {widget1} /Parent 21 0 R >>");
                }
                else if (shape.Contains("above a /Type /", StringComparison.Ordinal))
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(21, $"<< /Type {(shape.Contains("/ObjStm", StringComparison.Ordinal) ? "/ObjStm" : "/Pages")} /Parent 40 0 R >>")
                       .Obj(20, $"<< {widget1} /Parent 21 0 R >>");
                }
                else if (shape.Contains(" levels above its widget", StringComparison.Ordinal))
                {
                    // Page 1's widget (level 0), then levels 1 .. levels - 1, then the field.
                    var levels = int.Parse(shape.Split(' ')[4], System.Globalization.CultureInfo.InvariantCulture);
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Obj(20, $"<< {widget1} /Parent {(levels == 1 ? 40 : 1_000)} 0 R >>");
                    for (var level = 1; level < levels; level++)
                        pdf.Obj(999 + level, $"<< /Parent {(level + 1 < levels ? 1_000 + level : 40)} 0 R >>");
                }
                else // a stream widget
                {
                    page1Extra = " /Annots [20 0 R]";
                    pdf.Stream(20, "/Type /Annot /Subtype /Widget /Rect [20 20 200 40] /Parent 40 0 R", "", flate: false); // no /F: a stream's file
                }
                break;
            // A colour space both pages paint in, holding a name of page 1's at a place
            // ISO 32000 reads no name at (an ICC profile, a CIE dictionary, an indexed space's high value or base, DeviceN's
            // colorants), or an indirect one there.
            case var space when space.StartsWith("a name in a colour space both pages paint in, ", StringComparison.Ordinal):
                var (array, paint) = space["a name in a colour space both pages paint in, ".Length..] switch
                {
                    "as an ICC profile" => ($"[/ICCBased /IBAN-{Secret}]", "1 0 0 sc"),
                    "as Lab parameters" => ($"[/Lab /IBAN-{Secret}]", "50 0 0 sc"),
                    "as CalRGB parameters" => ($"[/CalRGB /IBAN-{Secret}]", "1 0 0 sc"),
                    "as an indexed space's high value" => ($"[/Indexed /DeviceRGB /IBAN-{Secret} <FF0000>]", "0 sc"),
                    "as an indexed space's base" => ($"[/Indexed /IBAN-{Secret} 0 <FF0000>]", "0 sc"),
                    "as DeviceN colorants" => ($"[/DeviceN /IBAN-{Secret} /DeviceRGB 92 0 R]", "1 sc"),
                    "indirect, as an ICC profile" => ("[/ICCBased 61 0 R]", "1 0 0 sc"),
                    _ => throw new ArgumentOutOfRangeException(nameof(shape)),
                };
                pdf.Obj(60, array)
                   .Obj(61, $"/IBAN-{Secret}")
                   .Stream(92, "/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1]", "{ dup dup }");
                resources0 = "<< /Font << /F1 10 0 R >> /ColorSpace << /CS0 60 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> /ColorSpace << /CS0 60 0 R >> >>";
                content0 += $"q /CS0 cs {paint} 140 20 30 30 re f Q\n";
                content1Extra = $"q /CS0 cs {paint} 140 20 30 30 re f Q\n";
                break;
            // One indirect string as the /Name of the /CIDSystemInfo of two fonts, one each
            // page uses (one slot on both sides, holder kind included): only the read check of the leaf key keeps it out.
            case "page 1's string as the /Name of the /CIDSystemInfo of a font each page uses":
                resources0 = "<< /Font << /F1 10 0 R /F3 8 0 R >> >>";
                resources1 = "<< /Font << /F1 10 0 R /F4 46 0 R >> /XObject << /Im2 12 0 R >> >>";
                const string cidSystemInfo = "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 /Name 55 0 R >>";
                pdf.Obj(8, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /Encoding /Identity-H /DescendantFonts [9 0 R] >>")
                   .Obj(9, $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /DW 600 /CIDToGIDMap /Identity {cidSystemInfo} /FontDescriptor 13 0 R >>")
                   .Obj(46, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /Encoding /Identity-H /DescendantFonts [47 0 R] >>")
                   .Obj(47, $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /DW 600 /CIDToGIDMap /Identity {cidSystemInfo} /FontDescriptor 13 0 R >>")
                   .Obj(13, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                            "/Descent -157 /CapHeight 562 /StemV 51 >>")
                   .Obj(55, $"(IBAN {Secret})");
                content0 += "BT /F3 12 Tf 20 150 Td <00410042> Tj ET\n";
                content1Extra = "BT /F4 12 Tf 20 150 Td <00410042> Tj ET\n";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
        var page1Holds = holder switch
        {
            Thumbnail => " /Thumb 6 0 R",
            PrivateData => " /PieceInfo << /Hisui << /LastModified (D:20240101) /Private 6 0 R >> >>",
            EmbeddedFile => " /Annots [47 0 R]",
            _ => "",
        };
        if (holder == EmbeddedFile)
            pdf.Obj(47, "<< /Type /Annot /Subtype /FileAttachment /Rect [0 0 10 10] /F 4 /FS << /Type /Filespec /F (a.txt) /EF << /F 6 0 R >> >> >>");
        switch (holder)
        {
            case ShownGlyph:
                pdf.Obj(57, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> " +
                            "/Encoding << /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>");
                resources1 = resources1.Replace("/Font << ", "/Font << /T9 57 0 R ", StringComparison.Ordinal);
                content1Extra += "BT /T9 12 Tf 20 120 Td (a) Tj ET\n";
                break;
            case MeshShading:
                resources1 = resources1[..^2] + "/Shading << /Sh9 6 0 R >> >>";
                content1Extra += "q 0 0 300 50 re W n /Sh9 sh Q\n";
                break;
            case SampledFunction:
                resources1 = resources1[..^2] + "/Shading << /Sh9 << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 300 0] /Function 6 0 R >> >> >>";
                content1Extra += "q 0 0 300 50 re W n /Sh9 sh Q\n";
                break;
            case MisreadFont:
                resources1 = resources1.Replace("/Font << ", "/Font << /F9 6 0 R ", StringComparison.Ordinal);
                content1Extra += "BT /F9 12 Tf 20 120 Td (x) Tj ET\n";
                break;
            case TintTransform:
                resources1 = resources1[..^2] + "/ColorSpace << /CS9 [/Separation /Spot /DeviceRGB 6 0 R] >> >>";
                content1Extra += "q /CS9 cs 1 sc 0 0 300 50 re f Q\n";
                break;
            case FontFile:
                pdf.Obj(58, "<< /Type /Font /Subtype /TrueType /BaseFont /Courier /Encoding /WinAnsiEncoding /FontDescriptor 59 0 R >>")
                   .Obj(59, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 " +
                            "/Descent -157 /CapHeight 562 /StemV 51 /FontFile2 6 0 R >>");
                resources1 = resources1.Replace("/Font << ", "/Font << /F8 58 0 R ", StringComparison.Ordinal);
                content1Extra += "BT /F8 12 Tf 20 120 Td (x) Tj ET\n";
                break;
        }
        if (holder == FontData)
        {
            pdf.Obj(46, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 6 0 R >>");
            resources1 = resources1.Replace("/Font << ", "/Font << /F9 46 0 R ", StringComparison.Ordinal);
            content1Extra += "BT /F9 12 Tf 20 100 Td (x) Tj ET\n";
        }
        pdf
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R{catalogExtra} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources {resources0}{page0Extra} >>")
            .Obj(4, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents {contents1 ?? (holder is null ? "6 0 R" : "16 0 R")}{page1Holds} /Resources {resources1}{page1Extra} >>")
            .Stream(5, contentDict0, content0)
            .Stream(holder is null ? 6 : 16, contentDict1, $"q 270 0 0 30 10 10 cm /Im2 Do Q\nBT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n" +
                                                (bothDrawTheForm ? "/Fm1 Do\n" : "") + content1Extra);
        if (holder is not null)
            pdf.Stream(6, holder switch
            {
                Thumbnail => "/Width 9 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8",
                EmbeddedFile => "/Type /EmbeddedFile " + DataTypeKeys,
                PrivateData => DataTypeKeys,
                // Type keys only, as DataTypeKeys: an array here would be checked on its own (no data role reads it).
                MeshShading => "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 /BitsPerFlag 8",
                SampledFunction or TintTransform => "/FunctionType 0 /BitsPerSample 8",
                _ => "",
            }, holder == ShownGlyph ? $"1000 0 d0 0 0 10 10 re f % IBAN {Secret}" : Secret, flate: false);
        return pdf.BuildClassic(1);
    }

    /// <summary>The shapes of finding 1 again, with 6 0 R page 1's thumbnail, a stream no page draws as
    /// content: only reading each key as its kind keeps it out (the earlier rule on content read as data does not).
    /// The data roles on it are caught by the stream being reached through a key no role reads.</summary>
    private const string Thumbnail = " (its thumbnail)";

    /// <summary>6 0 R is page 1's /PieceInfo private data, or its annotation's embedded file, typed so
    /// every data role takes it (an ICC profile's /N, a sampled function's, a type 4 shading's, a type 6 halftone's
    /// keys): no page draws it, some page reaches it through a key no role reads.</summary>
    private const string PrivateData = " (its private data)", EmbeddedFile = " (its embedded file)";

    /// <summary>6 0 R is page 1's font's /ToUnicode, a stream page 1 reads only as data and draws nowhere: page
    /// 0 reaching it where a role checks the kind of what it reads is kept out by that check alone.</summary>
    private const string FontData = " (its font's /ToUnicode)";

    /// <summary>6 0 R is a stream page 1 draws other than as content (a Type 3 glyph it shows, a mesh
    /// shading it paints, the sampled function of a shading it paints), or its font's font file: page 0 reading it in
    /// another role, or under another key, brings it along as something of page 1's.</summary>
    private const string ShownGlyph = " (its shown Type 3 glyph)", MeshShading = " (its mesh shading)",
        SampledFunction = " (its shading's sampled function)", FontFile = " (its font file)";

    /// <summary>6 0 R is the tint transform of a separation colour space page 1 paints in: at place 3 of the
    /// colour space array, where page 0's indexed space reads its lookup table (one key, another role).</summary>
    private const string TintTransform = " (its tint transform)";

    /// <summary>6 0 R is a stream page 1 sets as a font (a stream is no font: what it is goes unread).</summary>
    private const string MisreadFont = " (a stream it sets as a font)";

    private static readonly string[] Holders = [Thumbnail, PrivateData, EmbeddedFile, FontData, ShownGlyph, MeshShading, SampledFunction, FontFile, TintTransform, MisreadFont];

    /// <summary>Type keys only (no array or dictionary, which a data role does not read and would be checked on their
    /// own: the rows test the stream).</summary>
    private const string DataTypeKeys = "/N 3 /FunctionType 0 /BitsPerSample 8 /ShadingType 4 /HalftoneType 6 /Width 9 /Height 1";

    /// <summary>One zero byte, zlib-compressed (a /FlateDecode stream).</summary>
    private static readonly byte[] ZlibOfZero = [0x78, 0x9C, 0x63, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01];

    public static TheoryData<string> PrivateShapes => new()
    {
        "page /PieceInfo and private key", "/PieceInfo on a form", "private key on an annotation", "/Resources array", "category not a dictionary",
        "private key on a form", "private key on an image", "private key on a font", "private key on a font descriptor", "private key on a pattern",
        "private key on an ExtGState", "private key on a shading", "private key on a colour space", "private key on a content stream",
        "private key on an appearance stream",
        "private key named /D on a form", "private key named /A on a form", "private key named /P on a form", "private key named /Page on a form",
        "private key named /Names on a form", "private key named /Thumb on a form", "private key named /EF on a form",
        "private key on a form with /HalftoneType 5", "reference in a form's /BBox", "reference in a form's /Matrix", "reference in /ProcSet",
        "private key on an action", "private key on a /Next action", "private key on a widget's /AA", "private key on a file spec",
        "private key on an orphan popup's /AP", "private key on a reply target outside /Annots", "private key on /RichMediaContent",
        "private key on /3DD", "private key on a border style", "private key on a signature value",
        "page 1's content as a form's /Group", "page 1's content as a form's /OC", "page 1's content as an image's /SMask",
        "page 1's content under a private key of an OCG's /Usage", "page 1's content under a private key of a type 5 halftone",
        "page 1's content as an ExtGState's /TR", "page 1's content as a font descriptor's /Style", "page 1's content as a CIDFont's /CIDSystemInfo",
        "page 1's content as /JBIG2Globals of a stream not JBIG2-encoded", "page 1's content as an XObject with no /Subtype",
        "page 1's content as a pattern", "page 1's content as a shading", "page 1's content as an ICC profile",
        "page 1's content as a font file", "page 1's content as a CMap", "page 1's content as a /ToUnicode", "page 1's content as /JBIG2Globals",
        "page 1's content as an indexed lookup",
        "page 1's content as a hidden annotation's appearance", "page 1's content as a NoView annotation's appearance",
        "page 1's content as an appearance state /AS does not select", "page 1's content as a check box's third state",
        "a string under a private key of a form both pages draw", "a string in the /BBox of a form both pages draw",
        "a usage entry no viewer reads, holding a string of page 1's", "page 1's content as an annotation's appearance",
        "page 1's content as a Type 3 glyph", "page 1's hidden appearance as a /ToUnicode",
        "page 1's content as a form's /Group" + Thumbnail, "page 1's content as a form's /OC" + Thumbnail,
        "page 1's content as an image's /SMask" + Thumbnail, "page 1's content under a private key of an OCG's /Usage" + Thumbnail,
        "page 1's content under a private key of a type 5 halftone" + Thumbnail, "page 1's content as an ExtGState's /TR" + Thumbnail,
        "page 1's content as a font descriptor's /Style" + Thumbnail, "page 1's content as a CIDFont's /CIDSystemInfo" + Thumbnail,
        "page 1's content as /JBIG2Globals of a stream not JBIG2-encoded" + Thumbnail, "page 1's content as an XObject with no /Subtype" + Thumbnail,
        "page 1's content as a pattern" + Thumbnail, "page 1's content as a shading" + Thumbnail, "page 1's content as an ICC profile" + Thumbnail,
        "page 1's content as an annotation's appearance" + Thumbnail,
        "reference in a form's /BBox" + Thumbnail, "reference in a form's /Matrix" + Thumbnail, "reference in /ProcSet" + Thumbnail,
        // Data roles on a stream page 1 holds but draws nowhere (thumbnail, private data, embedded file).
        "page 1's content as a /CIDToGIDMap", "page 1's content as a /CIDSet",
        "page 1's content as a font file" + Thumbnail, "page 1's content as a CMap" + Thumbnail, "page 1's content as a /ToUnicode" + Thumbnail,
        "page 1's content as /JBIG2Globals" + Thumbnail, "page 1's content as an indexed lookup" + Thumbnail,
        "page 1's content as a Type 3 glyph" + Thumbnail, "page 1's content as a /CIDToGIDMap" + Thumbnail, "page 1's content as a /CIDSet" + Thumbnail,
        "page 1's content as a font file" + PrivateData, "page 1's content as a CMap" + PrivateData, "page 1's content as a /ToUnicode" + PrivateData,
        "page 1's content as /JBIG2Globals" + PrivateData, "page 1's content as an indexed lookup" + PrivateData,
        "page 1's content as a Type 3 glyph" + PrivateData, "page 1's content as a /CIDToGIDMap" + PrivateData, "page 1's content as a /CIDSet" + PrivateData,
        "page 1's content as an ICC profile" + PrivateData, "page 1's content as an ExtGState's /TR" + PrivateData, "page 1's content as a shading" + PrivateData,
        "page 1's content as a font file" + EmbeddedFile, "page 1's content as a CMap" + EmbeddedFile, "page 1's content as a /ToUnicode" + EmbeddedFile,
        "page 1's content as /JBIG2Globals" + EmbeddedFile, "page 1's content as an indexed lookup" + EmbeddedFile,
        "page 1's content as a Type 3 glyph" + EmbeddedFile, "page 1's content as a /CIDToGIDMap" + EmbeddedFile, "page 1's content as a /CIDSet" + EmbeddedFile,
        "page 1's content as an ICC profile" + EmbeddedFile, "page 1's content as an ExtGState's /TR" + EmbeddedFile, "page 1's content as a shading" + EmbeddedFile,
        // The kind checks of an earlier version on a stream page 1 reads as data only (each check alone keeps it out).
        "page 1's content as a form's /Group" + FontData, "page 1's content as a form's /OC" + FontData, "page 1's content as an image's /SMask" + FontData,
        "page 1's content under a private key of an OCG's /Usage" + FontData, "page 1's content under a private key of a type 5 halftone" + FontData,
        "page 1's content as an ExtGState's /TR" + FontData, "page 1's content as a font descriptor's /Style" + FontData,
        "page 1's content as a CIDFont's /CIDSystemInfo" + FontData, "page 1's content as /JBIG2Globals of a stream not JBIG2-encoded" + FontData,
        "page 1's content as an XObject with no /Subtype" + FontData, "page 1's content as a pattern" + FontData, "page 1's content as a shading" + FontData,
        "page 1's content as an ICC profile" + FontData, "page 1's content as an annotation's appearance" + FontData,
        "page 1's content as /JBIG2Globals of the filter before /JBIG2Decode", "page 1's content as /JBIG2Globals of the filter before /JBIG2Decode" + FontData,
        "reference in a form's /BBox" + FontData, "reference in a form's /Matrix" + FontData, "reference in /ProcSet" + FontData,
        // Icons and button states no viewer draws, names only they (or an unshown glyph) look up.
        "page 1's content as an icon on a Square", "page 1's content as an icon on a check box",
        "page 1's content as an icon on a push button with an appearance", "page 1's content as a push button's rollover icon",
        "page 1's content as a push button's icon with /TP 0", "page 1's content as a hidden push button's icon",
        "page 1's content as /Off of a Square with /FT /Btn",
        "page 1's content as /Off of a read-only check box", "page 1's content as a push button's icon on a Square",
        "an XObject only a hidden push button's icon names",
        "an XObject only an unshown Type 3 glyph names", "an XObject only a Type 3 glyph shown with another font names",
        "an XObject only a hidden appearance names", "an XObject only a check box's icon names",
        // Drawn without a /Subtype; an edge the cut removed.
        "page 1's appearance without /Subtype as a /ToUnicode", "page 1's soft mask group without /Subtype as a /ToUnicode",
        "page 1's image soft mask without /Subtype as a /ToUnicode",
        "page 1's soft mask group, cut from an ExtGState page 0 reaches, as a /ToUnicode",
        // Indirect strings and names.
        "an indirect string page 1's note shows, under a private key of a form page 0 draws",
        "an indirect name page 1 holds, under a private key of a form page 0 draws",
        // A stream page 1 draws as a glyph, a mesh shading or a sampled function, read as data on page 0;
        // page 1's font file as page 0's /ToUnicode (one role, another key).
        "page 1's content as a /ToUnicode" + ShownGlyph, "page 1's content as a font file" + ShownGlyph, "page 1's content as a CMap" + ShownGlyph,
        "page 1's content as a /CIDToGIDMap" + ShownGlyph, "page 1's content as a /CIDSet" + ShownGlyph,
        "page 1's content as /JBIG2Globals" + ShownGlyph, "page 1's content as an indexed lookup" + ShownGlyph,
        "page 1's content as a /ToUnicode" + MeshShading, "page 1's content as a font file" + MeshShading, "page 1's content as a CMap" + MeshShading,
        "page 1's content as a /CIDToGIDMap" + MeshShading, "page 1's content as a /CIDSet" + MeshShading,
        "page 1's content as /JBIG2Globals" + MeshShading, "page 1's content as an indexed lookup" + MeshShading,
        "page 1's content as a /ToUnicode" + SampledFunction, "page 1's content as a font file" + SampledFunction,
        "page 1's content as a CMap" + SampledFunction, "page 1's content as a /CIDToGIDMap" + SampledFunction,
        "page 1's content as a /CIDSet" + SampledFunction, "page 1's content as /JBIG2Globals" + SampledFunction,
        "page 1's content as an indexed lookup" + SampledFunction,
        "page 1's content as a /ToUnicode" + FontFile, "page 1's content as a CMap" + FontFile, "page 1's content as a /CIDToGIDMap" + FontFile,
        // One key under another role; one role under another glyph name.
        "page 1's content as an indexed lookup" + TintTransform, "page 1's content as a Type 3 glyph of another name" + ShownGlyph,
        // One slot on both sides, but not what the role reads (unknown is leaky).
        "page 1's content set by both pages as a font" + MisreadFont,
        // Owned-node seeding (what the cut found belongs to page 1).
        "a string of a note page 1 owns by /P only, under a private key of a form page 0 draws",
        // What page 1 owns through /Parent and /Pg.
        "page 1's field value, owned through /Parent, under a private key of a form page 0 draws",
        "page 1's field value stream, owned through /Parent, as a /ToUnicode",
        "page 1's field value, its field a stream, under a private key of a form page 0 draws",
        "page 1's field value, its field a stream page 0 lists as an annotation, under a private key of a form page 0 draws",
        "page 1's field value, its field a kid of a tag marked on page 0, under a private key of a form page 0 draws",
        "page 1's structure element's child's /ActualText under a private key of a form page 0 draws",
        // Appearances PDFium does not draw on a static page.
        "page 1's content as an annotation's /D appearance", "page 1's content as an annotation's /R appearance",
        "page 1's content as /Off where /V names a state",
        // Indirect strings under keys a viewer reads a string under; names that need #xx escapes.
        "an indirect string page 1's note shows, as a font's /Registry", "an indirect string page 1's note shows, as a form's /LastModified",
        "a #xx name under a private key of a form both pages draw", "a #xx name as a private key of a form both pages draw",
        // Ownership a kept page claims (a-d), and nodes only page 1 owns.
        "page 0's annotation whose /Parent is page 1's content", "page 1's content listed as page 0's annotation",
        "private key on a form, page 1's content under a structure element marked on page 0",
        "a popup page 0 lists, whose /Parent is page 1's note", "a popup page 0 lists, whose /Parent is page 1's note naming it its /Popup",
        "a structure element marked on page 1, under a private key of a form page 0 draws",
        "a thread of page 1's beads, under a private key of a form page 0 draws",
        "page 0's note whose /Parent is page 1's field", "a widget page 0 lists, whose /Parent is page 1's note",
        // Slot namespaces.
        "page 1's soft mask group as page 0's appearance state /G", "page 1's appearance state /G as page 0's soft mask group",
        "page 1's layer name as the /User name of page 0's layer usage", "page 1's /User name as page 0's layer name",
        // Values under keys no viewer reads, as a class; places past what a key reads.
        "a name under a private key of a form both pages draw", "a name as a private key of a form both pages draw",
        "integers under private keys of a form both pages draw", "ASCII codes in the /BBox of a form both pages draw",
        "a name as a glyph name of a Type 3 font both pages use", "widths past /LastChar of a font both pages use",
        "a #xx name as a key of a type 1 halftone both pages set",
        "a #xx name as a key of a type 1 halftone, holding a dictionary, both pages set", "a name in the /ProcSet of a form both pages draw",
        // References to the catalog and the page tree.
        "private key on a form, to the catalog", "private key on a form, to the page tree",
        // Kind checks (coverage: reported before already). Reverted alone, the ICC /N check turns its row
        // red; the function, shading and /BBox kind checks do not (equivalent: a stream carries /Length, which none of
        // those roles' key sets holds, so HoldsUnreadValue reports the stream anyway).
        "a stream as the /BBox of a form both pages draw", "a type 2 function written as a stream, as the /TR of an ExtGState both pages set",
        "a type 2 shading written as a stream, both pages paint", "an ICC profile without /N, both pages paint in it",
        // The role half of a slot; a structure element written as a stream; an
        // indirect string's holder kind.
        "page 1's content as the /TR functions of an ExtGState page 0 sets",
        "a structure element under a stream element marked on page 1, under a private key of a form page 0 draws",
        "page 1's /User name as the /Name of page 0's font's /CIDSystemInfo",
        "page 1's layer name as the /Name of a property list page 0 marks content with",
        // A field spanning the cut is leaky.
        "page 1's filled-in field, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, the /Parent of a hidden widget page 0 lists, not in its /Kids",
        "page 1's field, listed as an annotation by page 0",
        // Inheritance through any /Parent; names outside their key's set.
        "page 1's widget's /Parent holding only /Opt, under a private key of a form page 0 draws",
        "a /Type outside its names on a form both pages draw", "a blend mode outside its names on an ExtGState both pages set",
        "a name in the dash array of an ExtGState both pages set",
        // The field chain as Hisui climbs it.
        "page 1's filled-in field, above page 1's note in its widget's chain, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, above a /Type /Pages node in its widget's chain, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, above a /Type /ObjStm node in its widget's chain, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, 33 levels above its widget, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, 255 levels above its widget, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, 256 levels above its widget, the /Parent of a hidden widget page 0 lists",
        "page 1's filled-in field, the /Parent of its stream widget and the /Parent of a hidden widget page 0 lists",
        // Field identity by full name and by /Kids.
        "page 1's filled-in field, sharing its full name with a hidden widget page 0 lists",
        "page 1's filled-in field, sharing its full name by its /Kids route with a hidden widget page 0 lists",
        "page 1's widget, in the /Kids of the filled-in field of a hidden widget page 0 lists, without /Parent back",
        // Colour space names by place; a leaf's string by the leaf key's reads.
        "a name in a colour space both pages paint in, as an ICC profile", "a name in a colour space both pages paint in, as Lab parameters",
        "a name in a colour space both pages paint in, as CalRGB parameters",
        "a name in a colour space both pages paint in, as an indexed space's high value",
        "a name in a colour space both pages paint in, as an indexed space's base",
        "a name in a colour space both pages paint in, as DeviceN colorants",
        "a name in a colour space both pages paint in, indirect, as an ICC profile",
        "page 1's string as the /Name of the /CIDSystemInfo of a font each page uses",
    };

    /// <summary>The secret as ASCII codes (numbers a key reads past its places).</summary>
    private static readonly string SecretCodes = string.Join(" ", Secret.Select(c => (int)c));

    /// <summary>Shapes whose path to page 1 the cut takes out (page 0 keeps nothing of page 1, nothing is told).</summary>
    private static readonly HashSet<string> CutWhole =
    [
        "a popup page 0 lists, whose /Parent is page 1's note",
        "a structure element marked on page 1, under a private key of a form page 0 draws",
        "a thread of page 1's beads, under a private key of a form page 0 draws",
        "page 0's note whose /Parent is page 1's field",
        "a widget page 0 lists, whose /Parent is page 1's note",
        "a structure element under a stream element marked on page 1, under a private key of a form page 0 draws",
        "page 1's widget's /Parent holding only /Opt, under a private key of a form page 0 draws",
    ];

    /// <summary>Shapes whose redaction keeps page 0 as it is (what reaches page 1 is cut or never copied); every other
    /// shape may rebuild page 0 from its render.</summary>
    private static readonly HashSet<string> KeptAsIs = ["page /PieceInfo and private key", "/PieceInfo on a form", "/Resources array", "category not a dictionary", .. CutWhole];

    /// <summary>Finding 2, redaction: nothing reached other than by drawing comes along (a form's /PieceInfo is cut,
    /// resources that are not a dictionary are dropped, an annotation's private key is checked and the page rebuilt from
    /// its render; a page's own /PieceInfo and private keys are not copied by the import at all).</summary>
    [Theory]
    [MemberData(nameof(PrivateShapes))]
    public async Task ARedactedPage_IsNotBroughtBackByAReferenceThatDoesNotDraw(string shape)
    {
        var pdf = PrivateReferences(shape);
        Assert.True(RawPdf.Contains(pdf, Secret));
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: TestContext.Current.CancellationToken);
        Assert.False(RawPdf.Contains(redacted, Secret), $"{shape}: the secret is still in the file");
        // The secret written as numbers, or as keys holding its codes.
        Assert.False(RawPdf.Contains(redacted, SecretCodes) || RawPdf.Contains(redacted, "IBANCodes"), $"{shape}: the secret's codes are still in the file");
        if (!KeptAsIs.Contains(shape)) return; // page 0 rebuilt from its render: allowed
        await AssertRendersAlike(pdf, redacted, $"{shape}: redaction");
        using var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import);
        Assert.NotNull(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]); // not an image
    }

    /// <summary>Finding 2 and 3, extract, split and delete: resources that are not a dictionary are dropped; private data
    /// that comes along and reaches a page left out stays (the page is kept as it is) and the operation tells so; a
    /// page's own private data does not come along, and nothing is told.</summary>
    [Theory]
    [MemberData(nameof(PrivateShapes))]
    public async Task APageLeftOut_IsNotBroughtBackByAReferenceThatDoesNotDraw_OrTheOperationSaysSo(string shape)
    {
        var pdf = PrivateReferences(shape);
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();
        var dropped = shape is "/Resources array" or "category not a dictionary" or "page /PieceInfo and private key" || CutWhole.Contains(shape);

        var extractReport = new LeftOutContentReport();
        var extract = await pages.ExtractPagesAsync(pdf, [0], ct, extractReport);
        var splitReport = new LeftOutContentReport();
        var split = await pages.SplitEveryAsync(pdf, 1, ct, splitReport);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);
        var deleteReport = new LeftOutContentReport();
        var saved = await pages.BuildFromSessionAsync(session, ct, deleteReport);

        foreach (var (what, output, report) in new[] { ("extract", extract, extractReport), ("split", split[0], splitReport), ("delete", saved, deleteReport) })
        {
            await AssertRendersAlike(pdf, output, $"{shape}: {what}");
            if (dropped)
            {
                Assert.False(RawPdf.Contains(output, Secret), $"{shape}: {what}");
                // The split's report covers page 1's part too, where page 0 is the page left out and reaches page
                // 1's image or content by a key no role reads (the rule reports that part): page 0's part is checked alone.
                if (what != "split") Assert.False(report.MayHoldLeftOutContent, $"{shape}: {what} reports a page kept whole");
            }
            else Assert.True(report.PagesKeptWhole >= 1, $"{shape}: {what} does not tell that page 0 was kept whole");
        }
        if (dropped)
        {
            using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            var index = new PageImport.SourceIndex(doc, 2, ct); // as the split builds it
            using var part = PageImport.CutPathsToPagesLeftOut(doc, [0], ct, index: index);
            Assert.True(part.LeakyPages.Count == 0, $"{shape}: split, page 0's part reports a page kept whole");
        }
    }

    /// <summary>Objects a kept page draws and shares with the page left out, with only
    /// keys ISO 32000 gives them (an embedded font with its descriptor, file, ToUnicode and CID parts, an image with a
    /// soft mask, an ExtGState with a soft-mask group and a transfer function, a shading, a CIE colour space, an optional
    /// content group, a type 5 halftone keyed by colorant, check boxes' appearance states), are used: nothing is reported,
    /// page 0 is not rasterised. Used = drawn: also an ICC profile, an indexed space's lookup stream, a tint
    /// transform stream, DeviceN colorants, a tiling pattern with resources, a Type 3 font's glyphs, encoding and widths,
    /// a stencil mask, a button's icon.</summary>
    [Fact]
    public async Task ObjectsSharedWithAPageLeftOut_HavingOnlyIsoKeys_AreNotReported()
    {
        const string resources = "<< /Font << /F1 10 0 R /F3 30 0 R /T3 95 0 R >> /ExtGState << /GS1 50 0 R >> " +
                                 "/Shading << /Sh1 60 0 R >> " +
                                 "/Properties << /OC1 70 0 R >> " +
                                 "/ColorSpace << /CS1 [/CalRGB << /WhitePoint [0.9505 1 1.089] /Gamma [1 1 1] >>] /CS2 [/ICCBased 90 0 R] " +
                                 "/CS3 [/Indexed /DeviceRGB 1 91 0 R] /CS4 [/Separation /Spot /DeviceCMYK 92 0 R] " +
                                 "/CS5 [/DeviceN [/Spot] /DeviceCMYK 92 0 R << /Subtype /NChannel /Colorants 93 0 R " +
                                 "/Process << /ColorSpace /DeviceCMYK /Components [/Cyan /Magenta /Yellow /Black] >> >>] >> " +
                                 "/Pattern << /P1 94 0 R >> /XObject << /Im1 40 0 R /Im2 100 0 R >> >>";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(30, "<< /Type /Font /Subtype /Type0 /BaseFont /Courier /Encoding /Identity-H /DescendantFonts [31 0 R] /ToUnicode 33 0 R >>")
            .Obj(31, "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Courier /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
                     "/FontDescriptor 32 0 R /DW 600 /W [0 [600]] /CIDToGIDMap /Identity >>")
            .Obj(32, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox [-23 -250 715 805] /ItalicAngle 0 /Ascent 629 /Descent -157 " +
                     "/CapHeight 562 /StemV 51 /Style << /Panose <0105020000000000000000> >> /CIDSet 34 0 R >>")
            .Stream(33, "", "/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <0000> <FFFF> endcodespacerange endcmap end end")
            .Stream(34, "", new byte[] { 0x80 })
            .Stream(40, GreenImage + " /SMask 41 0 R /Decode [0 1 0 1 0 1] /Interpolate false", Green)
            .Stream(41, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Matte [0 0 0]", new byte[] { 255, 255, 255, 255 })
            .Obj(50, "<< /Type /ExtGState /CA 1 /ca 1 /TR /Identity /UseBlackPtComp /ON /SMask << /Type /Mask /S /Luminosity /G 51 0 R /BC [1] >> " +
                     "/HT << /Type /Halftone /HalftoneType 5 /Default 52 0 R /Cyan 52 0 R >> >>")
            .Stream(51, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Group << /Type /Group /S /Transparency /CS /DeviceGray /I false /K false >>",
                "1 g 0 0 300 300 re f")
            .Obj(52, "<< /Type /Halftone /HalftoneType 1 /Frequency 60 /Angle 45 /SpotFunction /Round >>")
            .Obj(60, "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 30 0] /Extend [true true] " +
                     "/Function << /FunctionType 3 /Domain [0 1] /Functions [61 0 R] /Bounds [] /Encode [0 1] >> >>")
            .Obj(61, "<< /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >>")
            .Obj(70, "<< /Type /OCG /Name (Layer) /Intent /View /Usage << /CreatorInfo << /Creator (App) /Subtype /Artwork >> /Print << /PrintState /ON >> >> >>")
            // Check boxes on both pages sharing their appearance streams, by state name.
            .Obj(80, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c0) /Rect [200 200 220 220] /AS /On /AP << /N << /On 82 0 R /Off 83 0 R >> >> /MK << /CA (4) >> >>")
            .Obj(81, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c1) /Rect [200 200 220 220] /AS /On /AP << /N << /On 82 0 R /Off 83 0 R >> >> /MK << /CA (4) >> >>")
            // Push buttons on both pages sharing their icon, which PDFium draws (no /AP, /TP 1; a check box's icon
            // is never drawn, so it is not used).
            .Obj(103, "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (p0) /Rect [230 230 250 250] /MK << /I 101 0 R /TP 1 >> >>")
            .Obj(104, "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (p1) /Rect [230 230 250 250] /MK << /I 101 0 R /TP 1 >> >>")
            .Stream(90, "/N 3 /Alternate /DeviceRGB /Range [0 1 0 1 0 1]", new byte[] { 0 })
            .Stream(91, "", new byte[] { 255, 0, 0, 0, 0, 255 })
            .Stream(92, "/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1 0 1]", "{ dup 0 exch 0 exch 0 exch }")
            .Obj(93, "<< /Spot [/Separation /Spot /DeviceCMYK 92 0 R] >>")
            .Stream(94, "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << /Font << /F1 10 0 R >> >>",
                "BT /F1 8 Tf 0 2 Td (p) Tj ET")
            .Obj(95, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs 96 0 R " +
                     "/Encoding 98 0 R /FirstChar 97 /LastChar 97 /Widths 99 0 R >>")
            .Obj(96, "<< /a 97 0 R >>")
            .Stream(97, "", "1000 0 0 0 1000 1000 d1 0 0 1000 1000 re f")
            .Obj(98, "<< /Type /Encoding /Differences [97 /a] >>")
            .Obj(99, "[1000]")
            .Stream(100, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Mask 102 0 R", Green)
            .Stream(101, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "1 0 0 rg 0 0 20 20 re f")
            .Stream(102, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ImageMask true /BitsPerComponent 1", new byte[] { 0x40, 0x80 })
            .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "0 0 1 rg 0 0 20 20 re f")
            .Stream(83, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources {resources} /Annots [80 0 R 103 0 R] >>")
            .Obj(4, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources {resources} /Annots [81 0 R 104 0 R] >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET BT /F3 12 Tf 20 180 Td <0001> Tj ET q 20 0 0 20 100 100 cm /Im1 Do Q " +
                           "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q q 250 100 30 30 re W n 1 0 0 1 250 100 cm /Sh1 sh Q " +
                           "q /CS1 cs 1 0 0 sc 140 20 30 30 re f Q /OC /OC1 BDC 0 1 0 rg 250 150 20 20 re f EMC " +
                           "q /CS2 cs 1 0 0 sc 10 60 10 10 re f Q q /CS3 cs 1 sc 25 60 10 10 re f Q q /CS4 cs 1 sc 40 60 10 10 re f Q " +
                           "q /CS5 cs 1 sc 55 60 10 10 re f Q q /Pattern cs /P1 scn 70 60 20 20 re f Q BT /T3 12 Tf 100 60 Td (a) Tj ET " +
                           "q 10 0 0 10 120 60 cm /Im2 Do Q\n")
            .Stream(6, "", $"BT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET BT /F3 12 Tf 20 180 Td <0001> Tj ET q 20 0 0 20 100 100 cm /Im1 Do Q " +
                           "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q /Sh1 sh /CS1 cs 1 0 0 sc 0 0 1 1 re f /OC /OC1 BDC EMC " +
                           "/CS2 cs /CS3 cs /CS4 cs /CS5 cs /Pattern cs /P1 scn BT /T3 12 Tf (a) Tj ET /Im2 Do\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.False(report.MayHoldLeftOutContent, "a shared object with ISO keys only was reported");
        Assert.False(RawPdf.Contains(extract, Secret));
        await AssertRendersAlike(pdf, extract, "extract");

        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        using var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import);
        Assert.NotNull(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]); // not an image

        // Pages written by PDFsharp itself, sharing an embedded TrueType font.
        var text = PdfFixtureBuilder.CreateWithText("Shared font", 3);
        var textReport = new LeftOutContentReport();
        await new PdfPageService().ExtractPagesAsync(text, [0], ct, textReport);
        Assert.False(textReport.MayHoldLeftOutContent, "PDFsharp's own embedded font was reported");
    }

    /// <summary>What PDFium draws of an annotation (on screen, and for a printer), by its flags and
    /// appearance states. Hidden (2) is never drawn; NoView (32) not on screen, but for a printer when Print (4) is set;
    /// a state dictionary draws the state /AS names, without /AS the state /V names, else /Off, else nothing. The leak check no longer tells what is drawn (every appearance is read in its slot); kept as a record of PDFium.</summary>
    [Theory]
    [InlineData("/F 4 /AP << /N 21 0 R >>", false, "red")]
    [InlineData("/F 6 /AP << /N 21 0 R >>", false, "none")]
    [InlineData("/F 6 /AP << /N 21 0 R >>", true, "none")]
    [InlineData("/F 36 /AP << /N 21 0 R >>", false, "none")]
    [InlineData("/F 36 /AP << /N 21 0 R >>", true, "red")]
    [InlineData("/F 4 /AS /Off /AP << /N << /Off 22 0 R /Zz 21 0 R >> >>", false, "green")]
    [InlineData("/F 4 /V /Zz /AP << /N << /Off 22 0 R /Zz 21 0 R >> >>", false, "red")]
    [InlineData("/F 4 /AP << /N << /Off 22 0 R /Zz 21 0 R >> >>", false, "green")]
    [InlineData("/F 4 /AP << /N << /Zz 21 0 R >> >>", false, "none")]
    public async Task Pdfium_DrawsAnAnnotationsAppearanceByItsFlagsAndState(string annotation, bool printing, string drawn)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [20 0 R] >>")
            .Obj(20, $"<< /Type /Annot /Subtype /Square /Rect [100 100 200 200] {annotation} >>")
            .Stream(21, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", "1 0 0 rg 0 0 100 100 re f")
            .Stream(22, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", "0 1 0 rg 0 0 100 100 re f")
            .BuildClassic(1);
        var page = await _renderer.RenderPageAsync(pdf, 0, 72, new PdfRenderOptions(ForPrinting: printing), TestContext.Current.CancellationToken);
        Assert.Equal(drawn, Pixel(page, 150, 150) switch { (255, 0, 0) => "red", (0, 255, 0) => "green", (255, 255, 255) => "none", var p => p.ToString() });
    }

    private static string Colour((int R, int G, int B) p) => p switch
    {
        (255, 0, 0) => "red", (0, 255, 0) => "green", (255, 255, 255) => "none", _ => p.ToString(),
    };

    /// <summary>What PDFium draws without a /Subtype. An appearance stream (CPDF_Annot's GetAPForm
    /// takes any stream), a soft mask's group (/G), an image's /SMask: each is drawn (or masks) with or without its
    /// /Subtype, so the leak check reads them as what they are either way. Left half / right half of the page.</summary>
    [Theory]
    [InlineData("appearance", true, "red", "red")]
    [InlineData("appearance", false, "red", "red")]
    [InlineData("soft mask group", true, "red", "none")]
    [InlineData("soft mask group", false, "red", "none")]
    [InlineData("image soft mask", true, "red", "none")]
    [InlineData("image soft mask", false, "red", "none")]
    public async Task Pdfium_DrawsAppearancesSoftMaskGroupsAndImageMasksWithoutASubtype(string what, bool subtype, string left, string right)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        switch (what)
        {
            case "appearance":
                pdf.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [20 0 R] >>")
                   .Obj(20, "<< /Type /Annot /Subtype /Square /Rect [0 0 300 300] /F 4 /AP << /N 21 0 R >> >>")
                   .Stream(21, (subtype ? "/Type /XObject /Subtype /Form " : "") + "/BBox [0 0 300 300]", "1 0 0 rg 0 0 300 300 re f");
                break;
            case "soft mask group":
                pdf.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R " +
                           "/Resources << /ExtGState << /GS1 << /Type /ExtGState /SMask << /Type /Mask /S /Luminosity /G 21 0 R >> >> >> >> >>")
                   .Stream(5, "", "q /GS1 gs 1 0 0 rg 0 0 300 300 re f Q")
                   .Stream(21, (subtype ? "/Type /XObject /Subtype /Form " : "") + "/BBox [0 0 300 300] /Group << /S /Transparency /CS /DeviceGray >>",
                       "1 g 0 0 150 300 re f");
                break;
            default:
                pdf.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Im1 20 0 R >> >> >>")
                   .Stream(5, "", "q 300 0 0 300 0 0 cm /Im1 Do Q")
                   .Stream(20, "/Type /XObject /Subtype /Image /Width 2 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask 21 0 R",
                       new byte[] { 255, 0, 0, 255, 0, 0 })
                   .Stream(21, (subtype ? "/Type /XObject /Subtype /Image " : "") + "/Width 2 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8",
                       new byte[] { 255, 0 });
                break;
        }
        var page = await _renderer.RenderPageAsync(pdf.BuildClassic(1), 0, 72, TestContext.Current.CancellationToken);
        Assert.Equal((left, right), (Colour(Pixel(page, 75, 150)), Colour(Pixel(page, 225, 150))));
    }

    /// <summary>Where PDFium (with the form-fill environment the app sets up) draws a form from an
    /// annotation's /MK icon or from an appearance state /AS does not name. 21 0 R draws red, 22 0 R green; 25 0 R is a
    /// form without /Subtype, 26 0 R a red image, 23 0 R a dictionary, 27 0 R a green form without /Subtype. The icon
    /// (/I only; /RI and /IX are for the mouse) is drawn as an XObject (an image too, a stream without /Subtype not), on
    /// a push button (/FT /Btn, /Ff bit 17, inherited; listed in /Fields or not, read-only or not) that is not hidden,
    /// has no /AP dictionary (/AP absent or not a dictionary) and a /TP of 1 to 6; never on a check box or another
    /// annotation. On an annotation that is not a widget only the state /AS names is drawn, whatever its /FT. The
    /// leak check no longer tells which icon or state is drawn (each is read in its slot); kept as a record of PDFium.</summary>
    [Theory]
    [InlineData("/Subtype /Square /F 4 /MK << /I 21 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Square /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >>", "red")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 6 >>", "red")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65537 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >>", "red")]
    [InlineData("/Subtype /Widget /Parent 24 0 R /F 4 /MK << /I 21 0 R /TP 1 >>", "red")]
    [InlineData("NOTLISTED /Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >>", "red")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP 5", "red")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 26 0 R /TP 1 >>", "red")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 25 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 0 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 7 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 6 /MK << /I 21 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /RI 21 0 R /IX 21 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP << /N 22 0 R >>", "green")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP << /N 27 0 R >>", "green")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP << /D 22 0 R >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP << /N 23 0 R >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP << >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /Ff 65536 /T (b) /F 4 /MK << /I 21 0 R /TP 1 >> /AP 22 0 R", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /T (b) /F 4 /AS /Off /MK << /I 21 0 R /TP 1 >>", "none")]
    [InlineData("/Subtype /Widget /FT /Btn /T (b) /F 4 /AS /On /MK << /I 21 0 R /TP 1 >> /AP << /N << /On 22 0 R /Off 22 0 R >> >>", "green")]
    [InlineData("/Subtype /Square /F 4 /MK << /I 21 0 R /TP 1 >> /AP << /N 22 0 R >>", "green")]
    [InlineData("/Subtype /Square /FT /Btn /F 4 /AS /X /AP << /N << /X 22 0 R /Off 21 0 R >> >>", "green")]
    [InlineData("/Subtype /Square /FT /Btn /F 4 /AS /Off /AP << /N << /X 22 0 R /Off 21 0 R >> >>", "red")]
    public async Task Pdfium_DrawsAnIconOrAButtonStateOnlyWhereItIsUsed(string annotation, string drawn)
    {
        var pdf = new RawPdf()
            .Obj(1, annotation.StartsWith("NOTLISTED", StringComparison.Ordinal) ? "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>" : "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [20 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [20 0 R] >>")
            .Obj(20, $"<< /Type /Annot /Rect [100 100 200 200] /P 3 0 R {annotation.Replace("NOTLISTED", "", StringComparison.Ordinal)} >>")
            .Obj(23, "<< /Foo 1 >>")
            .Obj(24, "<< /FT /Btn /Ff 65536 /T (p) /Kids [20 0 R] >>")
            .Stream(25, "/BBox [0 0 100 100]", "1 0 0 rg 0 0 100 100 re f")
            .Stream(26, "/Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8", new byte[] { 255, 0, 0 })
            .Stream(27, "/BBox [0 0 100 100]", "0 1 0 rg 0 0 100 100 re f")
            .Stream(21, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", "1 0 0 rg 0 0 100 100 re f")
            .Stream(22, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", "0 1 0 rg 0 0 100 100 re f")
            .BuildClassic(1);
        var page = await _renderer.RenderPageAsync(pdf, 0, 72, TestContext.Current.CancellationToken);
        Assert.Equal(drawn, Colour(Pixel(page, 150, 150)));
    }

    /// <summary>Objects both pages use, as ISO 32000 gives them, are not reported. Strings a viewer
    /// reads or shows (a font's /CharSet and /FontFamily, a layer's name, a check box's caption, a date), a stream a kept
    /// page reads as data that no page draws as content (JBIG2 globals, a sampled function, a type 6 halftone), a
    /// check box's off state while it is on, and a state chosen by /V when there is no /AS. JBIG2 globals of a
    /// filter array, in /JBIG2Decode's place; a /ToUnicode page 1 also reaches through a font of an appearance without
    /// /Subtype (PDFium draws it: the font is read), JBIG2 globals page 1 also reaches through an image's soft mask without
    /// /Subtype (PDFium uses it: its parameters are read); an indirect string a layer's /Name reads, an indirect number; a
    /// Type 3 glyph shown through the font an ExtGState sets, drawing an image both pages' resources name; a font only the
    /// appearance state a check box shows looks up (/F7).</summary>
    [Fact]
    public async Task ObjectsSharedWithAPageLeftOut_ReadAsTheirKind_AreNotReported()
    {
        const string resources = "<< /Font << /F1 10 0 R /F3 30 0 R /F7 91 0 R >> /XObject << /Im1 40 0 R /Fm1 41 0 R /Im3 44 0 R /ImG 98 0 R /Im9 99 0 R /Im4 38 0 R >> " +
                                 "/ExtGState << /GS1 50 0 R /GS2 << /Font [95 0 R 12] >> >> " +
                                 "/Properties << /OC1 70 0 R >> /ColorSpace << /CS1 [/Separation /Spot /DeviceRGB 60 0 R] >> >>";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(30, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /FontDescriptor 31 0 R /ToUnicode 94 0 R >>")
            .Obj(31, "<< /Type /FontDescriptor /FontName /Courier /FontFamily (Courier) /CharSet (/K/e/p/t) /Flags 33 /FontBBox [-23 -250 715 805] " +
                     "/ItalicAngle 0 /Ascent 629 /Descent -157 /CapHeight 562 /StemV 51 >>")
            .Stream(44, "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter [/FlateDecode /JBIG2Decode] " +
                        "/DecodeParms [null << /JBIG2Globals 43 0 R >>]", ZlibOfZero, flate: false)
            .Stream(43, "", new byte[] { 0, 0, 0, 1 })
            // Page 1's square, drawn from an appearance without /Subtype whose own font shares page 0's font's /ToUnicode.
            .Obj(89, "<< /Type /Annot /Subtype /Square /Rect [230 230 250 250] /F 4 /AP << /N 90 0 R >> >>")
            .Stream(90, "/BBox [0 0 20 20] /Resources << /Font << /F5 93 0 R >> >>", "BT /F5 8 Tf 0 5 Td (k) Tj ET")
            .Obj(93, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 94 0 R >>")
            .Stream(94, "", "/CIDInit /ProcSet findresource begin 12 dict begin begincmap endcmap end end")
            // A Type 3 font set by /GS2's /Font: its glyph draws /ImG from the page's resources.
            .Obj(95, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 96 0 R >> " +
                     "/Encoding << /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>")
            .Stream(96, "", "1000 0 d0 q 1000 0 0 1000 0 0 cm /ImG Do Q")
            .Stream(98, GreenImage, Green)
            // Page 1's image whose soft mask has no /Subtype (PDFium uses it): the mask's JBIG2 globals are page 0's.
            .Stream(99, "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /SMask 97 0 R", new byte[8], flate: false)
            .Stream(97, "/Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 42 0 R >>",
                new byte[] { 0 }, flate: false)
            .Stream(40, "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode " +
                        "/DecodeParms << /JBIG2Globals 42 0 R >>", new byte[] { 0 }, flate: false)
            .Stream(41, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /LastModified (D:20240101)", "0 0 1 rg 10 10 5 5 re f")
            .Stream(42, "", new byte[] { 0, 0, 0, 0 })
            .Obj(50, "<< /Type /ExtGState /CA 73 0 R /HT 51 0 R >>")
            .Obj(73, "1")
            .Stream(51, "/Type /Halftone /HalftoneType 6 /Width 2 /Height 2", new byte[] { 0, 128, 255, 64 })
            .Stream(60, "/FunctionType 0 /Domain [0 1] /Range [0 1 0 1 0 1] /Size [2] /BitsPerSample 8", new byte[] { 255, 0, 0, 0, 0, 255 })
            .Obj(70, "<< /Type /OCG /Name 71 0 R >>")
            .Obj(71, "(Layer)")
            // Page 1's transparency group names the ICC profile of the image both pages draw.
            .Stream(38, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace [/ICCBased 39 0 R] /BitsPerComponent 8", new byte[] { 0, 128, 255 }, flate: false)
            .Stream(39, "/N 3 /Alternate /DeviceRGB", new byte[] { 0 }, flate: false)
            // Check boxes on both pages sharing their appearance streams: one on, one off with no /AS (its /V chooses).
            .Obj(80, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c0) /Rect [200 200 220 220] /F 4 /AS /Off /MK 88 0 R " +
                     "/AP << /N << /On 82 0 R /Off 83 0 R >> /D << /Off 83 0 R >> >> >>")
            .Obj(81, "<< /Type /Annot /Subtype /Square /Rect [230 200 250 220] /F 4 /V /On /AP << /N << /On 85 0 R /Off 86 0 R >> >> >>")
            .Obj(84, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (c1) /Rect [200 200 220 220] /AS /On /MK 88 0 R /AP << /N << /On 82 0 R /Off 83 0 R >> >> >>")
            .Obj(88, "<< /CA (4) >>") // shared by both check boxes
            .Obj(87, "<< /Type /Annot /Subtype /Square /Rect [230 200 250 220] /F 4 /AS /Off /AP << /N << /On 85 0 R /Off 86 0 R >> >> >>")
            .Stream(82, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "0 0 1 rg 0 0 20 20 re f")
            .Stream(83, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "BT /F7 8 Tf 2 5 Td (o) Tj ET") // /F7: only this state
            .Obj(91, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Stream(85, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "1 0 0 rg 0 0 20 20 re f")
            .Stream(86, "/Type /XObject /Subtype /Form /BBox [0 0 20 20]", "")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources {resources} /Annots [80 0 R 81 0 R] >>")
            .Obj(4, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources {resources} /Annots [84 0 R 87 0 R 89 0 R] " +
                    "/Group << /S /Transparency /CS [/ICCBased 39 0 R] >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET BT /F3 12 Tf 20 180 Td (Kept) Tj ET q 20 0 0 20 100 100 cm /Im1 Do Q /Fm1 Do " +
                           "q /GS1 gs 0 0 1 rg 100 20 30 30 re f Q /OC /OC1 BDC 0 1 0 rg 250 150 20 20 re f EMC q /CS1 cs 1 sc 40 60 10 10 re f Q " +
                           "q 20 0 0 20 150 100 cm /Im3 Do Q q /GS2 gs BT 1 0 0 1 20 40 Tm (a) Tj ET Q q 10 0 0 10 200 100 cm /Im4 Do Q\n")
            .Stream(6, "", $"BT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET BT /F3 12 Tf 20 180 Td (Kept) Tj ET q 20 0 0 20 100 100 cm /Im1 Do Q /Fm1 Do " +
                           "/GS1 gs /OC /OC1 BDC EMC /CS1 cs /Im3 Do /ImG Do q 20 0 0 20 150 150 cm /Im9 Do Q /Im4 Do\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.False(report.MayHoldLeftOutContent, "a shared object read as its kind was reported");
        Assert.False(RawPdf.Contains(extract, Secret));
        await AssertRendersAlike(pdf, extract, "extract");

        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        using var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import);
        Assert.NotNull(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]); // not an image
    }

    /// <summary>An image both pages draw carries XMP /Metadata, which
    /// no renderer reads. The metadata is not used by page 0, and page 1 reaches it (through the image it draws), so the
    /// extract says page 0 was kept with something of page 1's, and redaction makes page 0 an image. An earlier version counted
    /// /Metadata as used.</summary>
    [Fact]
    public async Task ASharedImagesMetadata_IsNotDrawn_SoItIsCheckedLikeAnythingElse()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Stream(11, GreenImage + " /Metadata 13 0 R", Green)
            .Stream(13, "/Type /Metadata /Subtype /XML", "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Im1 11 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Im1 11 0 R >> >> >>")
            .Stream(5, "", "q 20 0 0 20 100 100 cm /Im1 Do Q BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(6, "", $"q 20 0 0 20 100 100 cm /Im1 Do Q BT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.True(report.MayHoldLeftOutContent, "the shared image's metadata counted as drawn");
        await AssertRendersAlike(pdf, extract, "extract");

        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(redacted, Secret));
        using var doc = PdfReader.Open(new MemoryStream(redacted), PdfDocumentOpenMode.Import);
        Assert.Null(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]); // an image
    }

    /// <summary>Three pages, 0 and 1 kept, 2 left out. Page 0 reaches page 1 (a kept page)
    /// by <paramref name="path"/>, and page 1 carries a /PieceInfo (and a private key) reaching page 2's image. If the
    /// import copied page 1's dictionary whole through that reference, page 2's image would come along.</summary>
    [Theory]
    [InlineData("widget /A GoTo")]
    [InlineData("annotation /P")]
    [InlineData("link /Dest")]
    public async Task AKeptPageReachedFromAnotherKeptPage_DoesNotBringItsPrivateDataAlong(string path)
    {
        var annot = path switch
        {
            "widget /A GoTo" => "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (go) /Rect [20 20 60 40] /A << /S /GoTo /D [4 0 R /Fit] >> >>",
            "annotation /P" => "<< /Type /Annot /Subtype /Square /Rect [20 20 60 40] /P 4 0 R >>",
            _ => "<< /Type /Annot /Subtype /Link /Rect [20 20 60 40] /Border [0 0 0] /Dest [4 0 R /Fit] >>",
        };
        var pdf = new RawPdf()
            .Obj(1, path == "widget /A GoTo" ? "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [19 0 R] >> >>" : "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 8 0 R] /Count 3 >>")
            .Obj(10, Courier)
            .Stream(12, SecretImage, Secret, flate: false)
            .Obj(19, annot)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> >> /Annots [19 0 R] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> >> " +
                    "/PieceInfo << /Illustrator << /LastModified (D:20240101) /Private << /AIPrivateData1 12 0 R /Text 7 0 R >> >> >> /HisuiPrivate 7 0 R >>")
            .Obj(8, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Im2 12 0 R >> >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Page zero) Tj ET\n")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Page one) Tj ET\n")
            .Stream(7, "", $"q 270 0 0 30 10 10 cm /Im2 Do Q\nBT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();

        var report = new LeftOutContentReport();
        var extract = await pages.ExtractPagesAsync(pdf, [0, 1], ct, report);
        var split = await pages.SplitEveryAsync(pdf, 2, ct, report);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 3);
        session.RemoveAt(2);
        var saved = await pages.BuildFromSessionAsync(session, ct, report);
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(2, new PdfRect(0, 0, 1, 1))], ct: ct);
        var leaking = new[] { ("extract", extract), ("split", split[0]), ("delete", saved), ("redact", redacted) }
            .Where(o => RawPdf.Contains(o.Item2, Secret)).Select(o => o.Item1).ToList();
        Assert.True(leaking.Count == 0, $"{path}: the secret is in {string.Join(", ", leaking)}");
    }

    /// <summary>A Type 3 glyph with /Resources of its own (not in ISO 32000: PDFium reads them, pdf.js and
    /// MuPDF read only the font's) draws /Im5, which both hold as different images. Neither is pruned away: the font's
    /// keeps its /Im5 for the viewers that look there.</summary>
    [Fact]
    public async Task AType3GlyphWithResourcesOfItsOwn_LeavesTheFontsResourcesWhole()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Stream(13, GreenImage, Green)
            .Stream(14, GreenImage, Green)
            .Obj(17, "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 18 0 R >> " +
                     "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] /Resources << /XObject << /Im5 13 0 R /Other 13 0 R >> >> >>")
            .Stream(18, "/Resources << /XObject << /Im5 14 0 R >> >>", "1000 0 d0 q 1000 0 0 1000 0 0 cm /Im5 Do Q")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R /T5 17 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> >> >>")
            .Stream(5, "", "BT /T5 60 Tf 20 20 Td (a) Tj ET\nBT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(6, "", "BT /F1 12 Tf 20 250 Td (Page left out) Tj ET\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct);
        await AssertRendersAlike(pdf, extract, "extract");
        using var doc = PdfReader.Open(new MemoryStream(extract), PdfDocumentOpenMode.Import);
        var fonts = Assert.IsType<PdfDictionary>(Resolve(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]));
        var font = Assert.IsType<PdfDictionary>(Resolve(fonts.Elements["/T5"]));
        var xobjects = Assert.IsType<PdfDictionary>(Resolve(Assert.IsType<PdfDictionary>(Resolve(font.Elements["/Resources"])).Elements["/XObject"]));
        Assert.NotNull(xobjects.Elements["/Im5"]);
    }

    /// <summary>The pruning checks for cancellation as it goes (every 1,024 holders and 4,096 names), not
    /// only the walks before and after it. Page 0 draws 10,000 names of a dictionary it shares with page 1.</summary>
    [Fact]
    public void APruneOfManyNames_StopsWhenCancelled()
    {
        const int names = 10_000;
        var xobjects = new System.Text.StringBuilder();
        var content = new System.Text.StringBuilder();
        for (var i = 0; i < names; i++)
        {
            xobjects.Append($"/X{i} 11 0 R ");
            content.Append($"/X{i} Do ");
        }
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Stream(11, GreenImage, Green)
            .Obj(7, $"<< /XObject << {xobjects}/Unused 11 0 R >> >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 5 0 R /Resources 7 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 6 0 R /Resources 7 0 R >>")
            .Stream(5, "", content.ToString())
            .Stream(6, "", "")
            .BuildClassic(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var before = doc.Pages[0].Elements["/Resources"];
        using var cts = new CancellationTokenSource();
        var pruned = false;
        PageImport.BeforePruneForTests = cts.Cancel; // the walk is done: only the pruning is left to stop
        PageImport.AfterPruneForTests = () => pruned = true;
        try
        {
            Assert.ThrowsAny<OperationCanceledException>(() => PageImport.CutPathsToPagesLeftOut(doc, [0], cts.Token));
        }
        finally
        {
            PageImport.BeforePruneForTests = null;
            PageImport.AfterPruneForTests = null;
        }
        Assert.False(pruned, "the pruning ran to its end");
        Assert.Same(before, doc.Pages[0].Elements["/Resources"]); // nothing left pruned
    }

    /// <summary>Content that sets its graphics state 100,000 times, with text shown after
    /// each (an earlier version chained every gs onto the font in force and hashed the chain: a stack overflow, and quadratic time).
    /// The walk keeps no chain: one name per operator, in time and memory linear in the content.</summary>
    [Fact]
    public void AHundredThousandGraphicsStates_AreWalkedInBoundedTimeAndMemory()
    {
        var content = System.Text.Encoding.ASCII.GetBytes("BT /F1 12 Tf " + string.Concat(Enumerable.Repeat("/G gs (x) Tj ", 100_000)) + "ET");
        var names = 0;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var walk = PageContentWalker.Walk([content], null, TestContext.Current.CancellationToken, null, (_, _) => names++);
        clock.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.NotNull(walk);
        Assert.Null(walk.PageProblem);
        Assert.Equal(100_001, names); // /F1 once, /G each time
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed}");
        Assert.True(allocated < 64L << 20, $"{allocated} bytes");
    }

    /// <summary>A kept page whose content sets 100,000 graphics
    /// states and then shows text (the process died of a stack overflow while hashing the font chain).</summary>
    [Fact]
    public async Task AKeptPageSettingAHundredThousandGraphicsStates_IsCutInBoundedTime()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> /ExtGState << /G << /CA 1 >> >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td " + string.Concat(Enumerable.Repeat("/G gs ", 100_000)) + "(Kept page) Tj ET\n")
            .Stream(6, "", $"BT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], TestContext.Current.CancellationToken, report);
        clock.Stop();
        Assert.False(RawPdf.Contains(extract, Secret));
        Assert.False(report.MayHoldLeftOutContent);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"{clock.Elapsed}");
    }

    /// <summary>A field whose widgets are on pages 1 and 2 holds the secret as its value, and a form page 0 draws
    /// holds that string under a private key. Page 0's part of a split must see the field as left out (a node several
    /// pages own is a witness of its own), or it carries the value without a word.</summary>
    [Fact]
    public async Task ASplitPart_SeesAFieldItsPagesLeaveOut()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [21 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>")
            .Obj(10, Courier)
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 55 0 R",
                "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
            .Obj(21, "<< /FT /Tx /T (iban) /V 55 0 R /Kids [22 0 R 23 0 R] >>")
            .Obj(22, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R /P 4 0 R >>")
            .Obj(23, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R /P 5 0 R >>")
            .Obj(55, $"(IBAN {Secret})")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [22 0 R] >>")
            .Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [23 0 R] >>")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /Fm1 Do\n")
            .Stream(7, "", "")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var parts = await new PdfPageService().SplitEveryAsync(pdf, 1, ct, report);
        Assert.Equal(3, parts.Count);
        Assert.True(!RawPdf.Contains(parts[0], Secret) || report.PagesKeptWhole > 0,
            "page 0's part carries the field's value without a word");
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        using var part = PageImport.CutPathsToPagesLeftOut(doc, [0], ct, index: new PageImport.SourceIndex(doc, 2, ct));
        Assert.Equal([0], part.LeakyPages);
    }

    /// <summary>The parts of a split share what is known of the source (<see cref="PageImport.SourceIndex"/>),
    /// and what some page draws is read once for all of them. Page 0's part comes first: its cut takes page 2's soft mask
    /// (whose /P names page 2) out of the ExtGState page 0's font descriptor names as /Style, and its font's /ToUnicode,
    /// which page 1 shares, makes that read happen there. Page 1's part comes next: its font's /ToUnicode is the soft
    /// mask's group, which draws the secret on page 2. Read on what part 1's cut left of the source, page 2 would not
    /// draw it, and page 1's part would carry it without a word.</summary>
    [Fact]
    public async Task ASplitPart_SeesWhatAnEarlierPartsCutTookOut()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>")
            .Obj(10, Courier)
            .Obj(20, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /FontDescriptor 21 0 R /ToUnicode 46 0 R >>")
            .Obj(21, "<< /Type /FontDescriptor /FontName /Courier /Flags 33 /FontBBox 47 0 R /ItalicAngle 0 /Ascent 629 " +
                     "/Descent -157 /CapHeight 562 /StemV 51 /Style 50 0 R >>")
            .Obj(47, "[-23 -250 715 805]")
            .Obj(22, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 45 0 R >>")
            .Stream(46, "", "/CIDInit /ProcSet findresource begin 12 dict begin begincmap endcmap end end")
            .Obj(50, "<< /Type /ExtGState /SMask 51 0 R >>")
            .Obj(51, "<< /Type /Mask /S /Luminosity /G 45 0 R /P 5 0 R >>")
            // Nothing below the group but what pages 0 and 1 use (its /BBox is FA's /FontBBox): only the group tells.
            .Stream(45, "/Type /XObject /Subtype /Form /BBox 47 0 R", $"1 g 0 0 300 100 re f % IBAN {Secret}")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /FA 20 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /FA 20 0 R /FK 22 0 R >> >> >>")
            .Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 8 0 R /Resources << /ExtGState << /GS9 50 0 R >> >> >>")
            .Stream(6, "", "BT /FA 12 Tf 20 200 Td (Page A) Tj ET")
            .Stream(7, "", "BT /FA 12 Tf 20 200 Td (Page K) Tj ET BT /FK 12 Tf 20 150 Td (K) Tj ET")
            .Stream(8, "", "q /GS9 gs 0 0 1 rg 0 0 300 300 re f Q")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var parts = await new PdfPageService().SplitEveryAsync(pdf, 1, ct, report);
        Assert.Equal(3, parts.Count);
        Assert.True(RawPdf.Contains(parts[1], Secret)); // page 1 is kept whole …
        Assert.True(report.PagesKeptWhole >= 1); // … and the split says so
        await AssertRendersAlike(pdf, parts[1], "split, page 1's part", sourcePage: 1);
        Assert.False(RawPdf.Contains(parts[0], Secret));
        // Page 0's and page 2's parts are reported too (page 0 reads page 2's ExtGState as its descriptor's
        // /Style, page 2 draws as a soft mask the group pages 0 and 1 read as a /ToUnicode): the parts one by one, on
        // one index, in the split's order, with and without witnesses.
        foreach (var cap in new[] { 2, 0 })
        {
            using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            var index = new PageImport.SourceIndex(doc, cap, ct);
            using (PageImport.CutPathsToPagesLeftOut(doc, [0], ct, index: index)) { }
            using var second = PageImport.CutPathsToPagesLeftOut(doc, [1], ct, index: index);
            Assert.Equal([1], second.LeakyPages);
        }

        // Extract (one cut, no shared index) and redaction see it too.
        var extractReport = new LeftOutContentReport();
        await new PdfPageService().ExtractPagesAsync(pdf, [1], ct, extractReport);
        Assert.Equal(1, extractReport.PagesKeptWhole);
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(2, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(redacted, Secret), "the secret is still in the file");
    }

    /// <summary>A kept page that reaches the
    /// catalog, the page tree or an object stream makes PDFsharp's page import copy it, and through it every page of the
    /// source (or, for an object stream, the bytes of every object packed in it). Probed on PDFsharp alone (no cut): page
    /// 1's content or note is in the output. The cut cannot take such an edge out (it is the document's), so the kept
    /// page is leaky: kept whole and told, or rebuilt from its render.</summary>
    [Theory]
    [InlineData("the catalog")]
    [InlineData("the page tree")]
    [InlineData("an object stream")]
    public async Task PdfSharp_PageImportOfAReferenceToTheDocument_CopiesEveryPage(string target)
    {
        var raw = new RawPdf()
            .Obj(10, Courier)
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> >> /Annots [20 0 R] >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /Fm1 Do\n")
            .Stream(6, "", "BT /F1 12 Tf 20 250 Td (Page one) Tj ET\n")
            .Obj(40, "<< >>"); // the object stream is 41 (RawPdf.Build numbers it after the highest object)
        var to = target switch { "the catalog" => "1 0 R", "the page tree" => "2 0 R", _ => "41 0 R" };
        raw.Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate {to}", "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
           .Packed(20, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /F 4 /Contents 21 0 R >>")
           .Packed(21, $"(IBAN {Secret})");
        var pdf = raw.Build(1);
        var ct = TestContext.Current.CancellationToken;

        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        using (var output = new PdfDocument())
        {
            output.AddPage(doc.Pages[0]);
            using var bytes = new MemoryStream();
            output.Save(bytes);
            Assert.True(RawPdf.Contains(bytes.ToArray(), Secret), $"{target}: PDFsharp did not copy page 1's note");
        }
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        using (var cut = PageImport.CutPathsToPagesLeftOut(doc, [0], ct))
            Assert.Equal([0], cut.LeakyPages);
        var report = new LeftOutContentReport();
        await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.Equal(1, report.PagesKeptWhole);
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(redacted, Secret), $"{target}: redaction");
    }

    /// <summary>The witness cap counts page sources and pseudo-sources (fields of several pages)
    /// apart. A field with widgets on pages 0 and 1 (TwoPages "field /Kids") makes no split part leaky that an extract of
    /// the same pages does not report (a widget with witnesses [page 1, the field] filled the cap of 2, so it
    /// was taken as reached by a page left out).</summary>
    [Fact]
    public void ASplitPart_ReportsAFieldSpanningItsPagesAsAnExtractDoes()
    {
        var pdf = TwoPages("field /Kids");
        var ct = TestContext.Current.CancellationToken;
        foreach (var page in new[] { 0, 1 })
        {
            using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            using var extract = PageImport.CutPathsToPagesLeftOut(doc, [page], ct);
            var expected = extract.LeakyPages.Order().ToList();
            extract.Dispose();
            using var part = PageImport.CutPathsToPagesLeftOut(doc, [page], ct, index: new PageImport.SourceIndex(doc, 2, ct));
            Assert.Equal(expected, part.LeakyPages.Order().ToList());
        }
    }

    /// <summary>Fields with widgets on pages 0 and 2 (one, or two with
    /// <paramref name="twoOnPageZero"/>) and a field with widgets on pages 1 and 2 hold one value; a form page 0 draws
    /// holds it under a private key. In page 0's part of a split by 1 (cap 2), the value's witnesses are page 0 and the
    /// fields: with two fields of page 0 first, the pseudo-sources fill the cap and the third field (left out) is not
    /// recorded, so a full list of pseudo-sources counts as reached by a page left out.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASplitPart_SeesAFieldLeftOutPastTheWitnessCap(bool twoOnPageZero)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [21 0 R 24 0 R" + (twoOnPageZero ? " 27 0 R" : "") + "] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>")
            .Obj(10, Courier)
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> /HisuiPrivate 55 0 R",
                "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
            .Obj(21, "<< /FT /Tx /T (a) /V 55 0 R /Kids [22 0 R 23 0 R] >>")
            .Obj(22, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R /P 3 0 R >>")
            .Obj(23, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 21 0 R /P 5 0 R >>")
            .Obj(27, "<< /FT /Tx /T (c) /V 55 0 R /Kids [28 0 R 29 0 R] >>")
            .Obj(28, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 27 0 R /P 3 0 R >>")
            .Obj(29, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 27 0 R /P 5 0 R >>")
            .Obj(24, "<< /FT /Tx /T (b) /V 55 0 R /Kids [25 0 R 26 0 R] >>")
            .Obj(25, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 24 0 R /P 4 0 R >>")
            .Obj(26, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 24 0 R /P 5 0 R >>")
            .Obj(55, $"(IBAN {Secret})")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >> " +
                    $"/Annots [22 0 R{(twoOnPageZero ? " 28 0 R" : "")}] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [25 0 R] >>")
            .Obj(5, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [23 0 R 26 0 R{(twoOnPageZero ? " 29 0 R" : "")}] >>")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /Fm1 Do\n")
            .Stream(7, "", "")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        using (var part = PageImport.CutPathsToPagesLeftOut(doc, [0], ct, index: new PageImport.SourceIndex(doc, 2, ct)))
            Assert.Equal([0], part.LeakyPages);
        var report = new LeftOutContentReport();
        var parts = await new PdfPageService().SplitEveryAsync(pdf, 1, ct, report);
        Assert.True(!RawPdf.Contains(parts[0], Secret) || report.PagesKeptWhole > 0, "page 0's part carries the fields' value without a word");
    }

    /// <summary>The side left out is read on the source before the cut. Form 8, drawn
    /// by both pages, lists in its resources an XObject no one draws (61, the secret); page 0's font reads 61 as its
    /// /ToUnicode. The cut gives form 8 a pruned copy of its resources (without 61): read on what the cut left, page 1
    /// would not reach 61, and page 0 would carry it without a word.</summary>
    [Fact]
    public async Task WhatThePagesLeftOutReach_IsReadOnTheSourceBeforeTheCut()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(9, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding /ToUnicode 61 0 R >>")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> /XObject << /Unused 61 0 R >> >>",
                "BT /F1 12 Tf 20 100 Td (Form) Tj ET")
            .Stream(61, "/Type /XObject /Subtype /Form /BBox [0 0 300 300]", $"BT /F1 12 Tf 20 50 Td (IBAN {Secret}) Tj ET")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R /F3 9 0 R >> /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /Fm1 8 0 R >> >> >>")
            .Stream(5, "", "BT /F3 12 Tf 20 200 Td (Kept page) Tj ET /Fm1 Do\n")
            .Stream(6, "", "/Fm1 Do\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        using (var cut = PageImport.CutPathsToPagesLeftOut(doc, [0], ct))
            Assert.Equal([0], cut.LeakyPages);
        var report = new LeftOutContentReport();
        await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.Equal(1, report.PagesKeptWhole);
    }

    /// <summary>N pages, each with one widget of one text field (its /Kids lists all N), page i's widget first in
    /// page <paramref name="firstWidgetPage"/>.. on: pages before it have none.</summary>
    private static byte[] OneFieldOnManyPages(int pages, int firstWidgetPage = 0)
    {
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [9 0 R] >> >>").Stream(7, "", "0 0 1 rg 0 0 10 10 re f");
        var pageKids = new System.Text.StringBuilder();
        var fieldKids = new System.Text.StringBuilder();
        for (var i = 0; i < pages; i++)
        {
            pageKids.Append($"{100 + 2 * i} 0 R ");
            var widget = i >= firstWidgetPage;
            if (widget)
            {
                fieldKids.Append($"{101 + 2 * i} 0 R ");
                pdf.Obj(101 + 2 * i, $"<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 9 0 R /P {100 + 2 * i} 0 R >>");
            }
            pdf.Obj(100 + 2 * i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 7 0 R{(widget ? $" /Annots [{101 + 2 * i} 0 R]" : "")} >>");
        }
        return pdf.Obj(2, $"<< /Type /Pages /Kids [{pageKids}] /Count {pages} >>")
            .Obj(9, $"<< /FT /Tx /T (f) /V (value) /Kids [{fieldKids}] >>")
            .BuildClassic(1);
    }

    /// <summary>A field with a widget on each of many pages, split into parts of
    /// 16 pages. An earlier version checked, on each edge of the field's own walk as a source of the split index, the overlap of
    /// the widget's owners with the field's (every page): quadratic in the pages, in one pop of /Kids with no
    /// cancellation check. The index is built in work linear in the pages. Counted in units
    /// of work, every edge looked at included (<see cref="PageImport.SourceIndex.Work"/>), not timed.</summary>
    [Fact]
    public void AFieldWithAWidgetOnEveryPage_IsIndexedForASplitInLinearTime()
    {
        var ct = TestContext.Current.CancellationToken;
        long IndexWork(int pages)
        {
            using var doc = PdfReader.Open(new MemoryStream(OneFieldOnManyPages(pages)), PdfDocumentOpenMode.Import);
            var index = new PageImport.SourceIndex(doc, 17, ct); // as a split into parts of 16 builds it
            Assert.NotNull(index.Witnesses);
            return index.Work;
        }
        var small = IndexWork(2_500);
        var smallTime = Timed(5_000);
        var large = IndexWork(40_000); // 16 times the pages: linear 16 times the work, quadratic 256 times
        var largeTime = Timed(40_000);
        Assert.True(large <= 17 * small, $"2,500 pages: {small} units, 40,000 pages: {large} units");
        Assert.True(large < 200L * 40_000, $"40,000 pages: {large} units");
        // A cost the work counter does not see (the overlap of owner sets on each edge) shows in the time: the fastest of five runs of 5,000 and of 40,000 pages. 8
        // times the pages, linear 8 times, quadratic 64 times; bound 16 (plus 0.1 s), a factor 2 from each.
        Assert.True(largeTime < 16 * smallTime + TimeSpan.FromMilliseconds(100), $"5,000 pages: {smallTime}, 40,000 pages: {largeTime}");

        TimeSpan Timed(int pages)
        {
            var bytes = OneFieldOnManyPages(pages);
            var best = TimeSpan.MaxValue;
            for (var run = 0; run < 5; run++)
            {
                using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                _ = new PageImport.SourceIndex(doc, 17, ct);
                if (watch.Elapsed < best) best = watch.Elapsed;
            }
            return best;
        }
    }

    /// <summary>3,000 pages (or one page), each with a
    /// widget whose /Parent is the head of one chain of <paramref name="depth"/> dictionaries. An earlier version climbed the whole
    /// chain from every widget (widgets × depth work, one set entry per step: gigabytes at 20,000 of each, on every
    /// delete, extract, split, duplicate and redaction); a node is climbed once per page, so the index costs work linear
    /// in the widgets times the levels climbed. A widget inherits as far as Hisui's own inheritance climbs (PdfTreeWalk, 255 levels above the widget),
    /// owned up to there; a chain that goes on past that, or into a page or a document node, can't be told, and the
    /// index says so (Incomplete: every kept page is leaky), where an earlier version stopped at 32 levels and copied the rest. A
    /// /Parent loop closing on itself is no cut.</summary>
    [Theory]
    [InlineData(false, PdfTreeWalk.MaxDepth - 1, "")]
    [InlineData(true, PdfTreeWalk.MaxDepth - 1, "")]
    [InlineData(false, PdfTreeWalk.MaxDepth, "")]
    [InlineData(true, PdfTreeWalk.MaxDepth, "")]
    [InlineData(false, 3, "loop")]
    [InlineData(false, 3, "page")]
    [InlineData(false, 3, "page tree node")]
    public void AWidgetsParentChain_IsIndexedInWorkLinearInTheWidgets(bool allOnOnePage, int depth, string top)
    {
        const int widgets = 3_000;
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>").Stream(7, "", "");
        var kids = new System.Text.StringBuilder();
        var annots = new System.Text.StringBuilder();
        var topParent = top switch { "loop" => " /Parent 100000 0 R", "page" => " /Parent 10 0 R", "page tree node" => " /Parent 2 0 R", _ => "" };
        for (var level = 1; level <= depth; level++)
            pdf.Obj(99_999 + level, level < depth ? $"<< /T (f{level}) /Parent {100_000 + level} 0 R >>" : $"<< /T (root){topParent} >>");
        for (var i = 0; i < widgets; i++)
        {
            var page = allOnOnePage ? 0 : i;
            pdf.Obj(200_000 + i, $"<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /F 4 /Parent 100000 0 R /P {10 + page} 0 R >>");
            if (allOnOnePage) annots.Append($"{200_000 + i} 0 R ");
            else pdf.Obj(10 + i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 7 0 R /Annots [{200_000 + i} 0 R] >>");
        }
        var pages = allOnOnePage ? 1 : widgets;
        if (allOnOnePage) pdf.Obj(10, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 7 0 R /Annots [{annots}] >>");
        for (var i = 0; i < pages; i++) kids.Append($"{10 + i} 0 R ");
        pdf.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages} >>");
        var ct = TestContext.Current.CancellationToken;
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);

        var index = new PageImport.SourceIndex(doc, 0, ct);

        var cutShort = depth >= PdfTreeWalk.MaxDepth || top is "page" or "page tree node"; // Hisui inherits through 255 levels above a widget
        Assert.Equal(cutShort, index.Incomplete);
        if (cutShort) return;
        var perWidget = 6L * (depth + 1);
        var bound = allOnOnePage ? 12L * widgets + perWidget * depth : perWidget * widgets + 4L * pages; // one page: the chain climbed once
        Assert.True(index.Work < bound, $"{index.Work} units for {widgets} widgets under {depth} levels");
        // What a widget inherits from, it owns: the chain head, and the top level (255 up).
        PdfObject Chain(int level) => doc.Internals.GetObject(new PdfObjectID(99_999 + level))!;
        Assert.True(index.TryGetOwners(Chain(1), out _));
        Assert.True(index.TryGetOwners(Chain(depth), out _));
    }

    /// <summary><c>pages</c> pages sharing one /Annots array of as many
    /// notes, or one /B array of as many beads (a few hundred kilobytes for millions of page-entry pairs). An earlier version put
    /// every pair in a set (pages × entries), spending nothing. Every entry is spent now: past the budget the index says
    /// it can't tell (every kept page leaky), its work and memory bounded.</summary>
    [Theory]
    [InlineData("/Annots")]
    [InlineData("/B")]
    public void PagesSharingOneArrayOfManyAnnotations_AreIndexedInBoundedWork(string key)
    {
        const int pages = 2_400; // 5.76 million pairs, past the 5 million visits of the budget
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>").Stream(7, "", "");
        var kids = new System.Text.StringBuilder();
        var entries = new System.Text.StringBuilder();
        for (var i = 0; i < pages; i++)
        {
            pdf.Obj(200_000 + i, key == "/B"
                ? $"<< /Type /Bead /T 9 0 R /P {10 + i} 0 R /R [0 0 1 1] >>"
                : $"<< /Type /Annot /Subtype /Text /Rect [0 0 1 1] /F 2 >>");
            entries.Append($"{200_000 + i} 0 R ");
            pdf.Obj(10 + i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 7 0 R {key} 8 0 R >>");
            kids.Append($"{10 + i} 0 R ");
        }
        pdf.Obj(8, $"[{entries}]").Obj(9, "<< /Type /Thread >>").Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages} >>");
        var ct = TestContext.Current.CancellationToken;
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);

        var index = new PageImport.SourceIndex(doc, 0, ct);

        Assert.True(index.Incomplete, "the index claims to know who owns every entry");
        Assert.True(index.Work < 4L * 5_000_000, $"{index.Work} units"); // the visits, and up to two set entries each
        var pairs = index.Listed.Values.Sum(p => (long)p.Count) + index.Owners.Values.Sum(p => (long)p.Count);
        Assert.True(pairs <= 2L * 5_000_000, $"{pairs} page-entry pairs held");
    }

    /// <summary>One widget under a
    /// /Parent chain of 255 fields, each with the same /T, one megabyte of "a." (or of dots) in an indirect string, plain
    /// or in a compressed object stream (about a kilobyte on disk). An earlier version interned every part of every node's full name,
    /// unspent (hundreds of millions of entries: gigabytes or minutes on every delete, extract, split, duplicate and
    /// redaction). A full name longer than Hisui fills (<see cref="PdfFormService.MaxFullNameLength"/>) is no name for
    /// the index, and the climb stops past that length: the index is built in a few units per level.</summary>
    [Theory]
    [InlineData("a.", false)]
    [InlineData("a.", true)]
    [InlineData(".", true)]
    public void AFieldNameOfAMegabyteSharedByEveryLevelOfAChain_IsNotInterned(string unit, bool packed)
    {
        const int levels = PdfTreeWalk.MaxDepth - 1;
        var name = $"({string.Concat(Enumerable.Repeat(unit, 1_000_000 / unit.Length))})";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Annots [10 0 R] >>")
            .Obj(10, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /Parent 100 0 R >>");
        for (var level = 0; level < levels; level++)
            pdf.Obj(100 + level, level + 1 < levels ? $"<< /T 7 0 R /Parent {101 + level} 0 R >>" : "<< /T 7 0 R >>");
        if (packed) pdf.Packed(7, name);
        else pdf.Obj(7, name);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // an earlier version runs out of memory or for minutes: red, not a hang
        using var doc = PdfReader.Open(new MemoryStream(pdf.Build(1)), PdfDocumentOpenMode.Import);

        var index = new PageImport.SourceIndex(doc, 0, deadline.Token);

        Assert.False(index.Incomplete);
        Assert.True(index.NamePartCount == 0, $"{index.NamePartCount} name parts interned");
        Assert.True(index.Work < 20L * levels, $"{index.Work} units");
        Assert.True(index.TryGetOwners(doc.Internals.GetObject(new PdfObjectID(100 + levels - 1))!, out _));
    }

    /// <summary>Every part a full name is interned with is spent, and one more per 64
    /// characters of it. Widgets on one page, each its own field named by one string of 1,000 characters: 12,000 of them
    /// in 500 parts each (6 million parts), or 300,000 (direct) in one part each (17 units each, 5.1 million): past the 5
    /// million visits of the budget, where an earlier version spent two units a widget. The index says it can't tell (every kept
    /// page leaky).</summary>
    [Theory]
    [InlineData(12_000, 500)]
    [InlineData(300_000, 1)]
    public void FieldNamesOfManyOrLongParts_AreInternedWithinTheBudget(int widgets, int parts)
    {
        var annots = new System.Text.StringBuilder(widgets * 60);
        var part = new string('a', 1_000 / parts - (parts > 1 ? 1 : 0));
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(7, $"({string.Join('.', Enumerable.Repeat(part, parts))})");
        for (var i = 0; i < widgets; i++)
            if (parts > 1)
            {
                pdf.Obj(100 + i, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /T 7 0 R >>");
                annots.Append($"{100 + i} 0 R ");
            }
            else annots.Append("<< /Subtype /Widget /T 7 0 R >> ");
        pdf.Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Annots [{annots}] >>");
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);

        var index = new PageImport.SourceIndex(doc, 0, TestContext.Current.CancellationToken);

        Assert.True(index.Incomplete, "the index interned more name parts than its budget");
        // Incomplete because the budget (5 million visits) was spent, not before it, and it
        // stops there (plus about 5 units a widget listing them; interning on past it would spend 6 million in the first row).
        Assert.InRange(index.Work, 5_000_000L, 5_000_000L + 8L * widgets);
    }

    /// <summary>300,000 direct fields in /Fields, each
    /// with /Kids 5 0 R, one array of one widget (a few megabytes). An earlier version looked for each field among the widget's
    /// parents already read, a scan of that list for each entry (4.5·10^10 comparisons); the field is compared with the
    /// last parent only. Counted: the index's work is linear in the fields (the deadline only turns a reintroduced uncounted
    /// scan red instead of hanging).</summary>
    [Fact]
    public void ManyFieldsSharingOneKid_AreIndexedInWorkLinearInTheFields()
    {
        const int fields = 300_000;
        var roots = new System.Text.StringBuilder(fields * 20);
        for (var i = 0; i < fields; i++) roots.Append("<< /Kids 5 0 R >> ");
        var pdf = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{roots}] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Annots [6 0 R] >>")
            .Obj(5, "[6 0 R]")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /FT /Tx >>");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // an earlier version takes minutes: red, not a hang

        var index = new PageImport.SourceIndex(doc, 0, deadline.Token);

        Assert.False(index.Incomplete);
        Assert.True(index.Work < 8L * fields, $"{index.Work} units for {fields} fields");
    }

    /// <summary>2,000 dictionaries a form page 0 draws reaches, each with /A 9 0 R,
    /// one array of 5,000 numbers. An earlier version spent one step for the array and pushed its elements unspent, for each
    /// holder again (holders × elements). Each element is a step now: the cut counts them up to the budget of its action
    /// walks, and past it the holders count as leading out (cut whole, fail-safe).</summary>
    [Fact]
    public async Task ManyHoldersOfOneLongActionArray_AreCutInBoundedCountedWork()
    {
        const int holders = 2_000, elements = 5_000; // 10 million elements, past the 5 million steps of the budget
        var list = new System.Text.StringBuilder();
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(9, $"[{string.Concat(Enumerable.Repeat("0 ", elements))}]")
            .Stream(5, "", "/Fm1 Do\n");
        for (var i = 0; i < holders; i++)
        {
            pdf.Obj(1000 + i, "<< /A 9 0 R >>");
            list.Append($"{1000 + i} 0 R ");
        }
        pdf.Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate [{list}]", "0 0 1 rg 0 0 10 10 re f");
        var report = new LeftOutContentReport();

        await new PdfPageService().ExtractPagesAsync(pdf.BuildClassic(1), [0], TestContext.Current.CancellationToken, report);

        Assert.True(report.Work >= 5_000_000, $"{report.Work} units: the elements walked are not counted");
        Assert.True(report.Work < 20_000_000, $"{report.Work} units");
    }

    /// <summary>An annotation no page lists, reached from a form page 0 draws, that runs
    /// a GoTo to page 1 by its additional actions or as the /Next of another action (a dictionary, or an array of them):
    /// it belongs to page 1 as a link to it does, and is cut whole (an earlier version cut only the GoTo, keeping the note and its
    /// text).</summary>
    [Theory]
    [InlineData("/AA << /U << /S /GoTo /D [4 0 R /Fit] >> >>")]
    [InlineData("/A << /S /URI /URI (https://example.invalid) /Next << /S /GoTo /D [4 0 R /Fit] >> >>")]
    [InlineData("/A << /S /URI /URI (https://example.invalid) /Next [<< /S /URI /URI (https://example.invalid/2) >> << /S /GoTo /D [4 0 R /Fit] >>] >>")]
    [InlineData("/A << /S /GoTo /D << /D [4 0 R /Fit] >> >>")]
    public async Task ANoteRunningAGoToToADeletedPage_ByAnyOfItsActions_IsNotSaved(string actions)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Chapter {Secret}) {actions} >>")
            .Stream(5, "", "/Fm1 Do\n")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate 20 0 R", "0 0 1 rg 0 0 10 10 re f")
            .BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(saved, Secret), "the note running a GoTo to the deleted page is still in the file");
    }

    /// <summary>The pages left out list one array of 5,000 numbers each, 1,000 of
    /// them: the 5 million visits of the budget the index shares with the name tree, so the tree is not read while the
    /// index is otherwise complete. The catalog's /Dests gives (X) the kept page, the tree the extracted page's neighbour.
    /// A note page 0 draws runs a GoTo to (X): with the names not all read, (X) may lead out (an earlier version trusted the partial
    /// map and kept the note, its text included).</summary>
    [Fact]
    public async Task ANoteRunningAGoToToAName_IsNotSaved_WhenTheNamesWereNotAllRead()
    {
        const int pagesLeftOut = 1_000, entries = 5_000; // 5 million visits: the budget, spent before the name tree
        var kids = new System.Text.StringBuilder("3 0 R ");
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Dests << /X [3 0 R /Fit] >> /Names << /Dests 25 0 R >> >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R >> >> >>")
            .Obj(9, $"[{string.Concat(Enumerable.Repeat("0 ", entries))}]")
            .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Chapter {Secret}) /A << /S /GoTo /D (X) >> >>")
            .Obj(25, "<< /Names [(X) [100 0 R /Fit]] >>")
            .Stream(5, "", "/Fm1 Do\n")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate 20 0 R", "0 0 1 rg 0 0 10 10 re f");
        for (var i = 0; i < pagesLeftOut; i++)
        {
            pdf.Obj(100 + i, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots 9 0 R >>");
            kids.Append($"{100 + i} 0 R ");
        }
        var bytes = pdf.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pagesLeftOut + 1} >>").BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        using (var source = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import))
        {
            var index = new PageImport.SourceIndex(source, 0, ct);
            Assert.False(index.Incomplete, "the budget ran out before the name tree: the row tests nothing");
            Assert.True(index.NamedDestinationsIncomplete, "the name tree was read: the row tests nothing");
        }

        var saved = await new PdfPageService().ExtractPagesAsync(bytes, [0], ct);

        Assert.False(RawPdf.Contains(saved, Secret), "the note running a GoTo to a name the cut could not read is still in the file");
    }

    /// <summary>A note page 0 draws runs a GoTo to a name
    /// or string PDFsharp reads otherwise than PDFium looks it up (test PdfSharp_ReadsDestinationNamesAndStringsAbove0x7F):
    /// /S#e9, "S\uFFFD" here, given the deleted page by the tree's (S\351), "Sé" here, or by /S#e9 in the catalog's /Dests,
    /// one key here with /S#ff, the kept page (its value read); (two), given the deleted page by a tree key with a language
    /// escape, "\u001B\u656E\u001Btwo" here (PDFium, as read, drops the escape: not run); and a string with a byte order
    /// mark, though PDFium reads it as (K), the kept page (a false positive the decision accepts). An earlier version looked the
    /// text up as read and kept the note, its text included. <paramref name="indexIncomplete"/>: a kept
    /// widget's /Parent is a page, so the index is not complete and the names are not read: (two) may lead out.</summary>
    [Theory]
    [InlineData("/Names << /Dests << /Names [(S\\351) [4 0 R /Fit]] >> >>", "/S#e9")]
    [InlineData("/Dests << /S#e9 [4 0 R /Fit] /S#ff [3 0 R /Fit] >>", "/S#e9")]
    [InlineData("/Names << /Dests << /Names [<FEFF001B656E001B00740077006F> [4 0 R /Fit]] >> >>", "(two)")]
    [InlineData("/Dests << /K [3 0 R /Fit] >>", "<FEFF004B>")]
    [InlineData("/Names << /Dests << /Names [(two) [4 0 R /Fit]] >> >>", "(two)", true)]
    // A tree key that is no string or
    // name, which PDFium reads as text (a stream's data, else ""; not run), was skipped and the map read as complete.
    [InlineData("/Names << /Dests << /Names [0 [4 0 R /Fit]] >> >>", "()")]
    [InlineData("/Names << /Dests << /Names [null [4 0 R /Fit]] >> >>", "()")]
    [InlineData("/Names << /Dests << /Names [9 0 R [4 0 R /Fit]] >> >>", "(two)")]
    // PDFium compares up to a NUL (wcsncmp) and reads
    // 0x7F as U+0000 (not run), so (A\000x) and (A\000y) are one key there, and (S\177) is (S\000) and /S#7F; plain text is
    // now 0x20-0x7E only. (K\000) and (K\177), not found here, lead out too (a false positive the decision accepts).
    [InlineData("/Names << /Dests << /Names [(A\\000x) [4 0 R /Fit] (A\\000y) [3 0 R /Fit]] >> >>", "(A\\000y)")]
    [InlineData("/Names << /Dests << /Names [(S\\177) [4 0 R /Fit]] >> >>", "(S\\000)")]
    [InlineData("/Names << /Dests << /Names [(S\\177) [4 0 R /Fit]] >> >>", "/S#7F")]
    [InlineData("/Dests << /K [3 0 R /Fit] >>", "(K\\000)")]
    [InlineData("/Dests << /K [3 0 R /Fit] >>", "(K\\177)")]
    // PDFium keeps a name's first 255 bytes after its slash, run
    ///X300 is the tree's (X255), /#58 x 86 its (X85), a tree key /X300 is (X255),
    // a /Dests key /X300A is (X255), and two /Dests keys sharing their first 255 bytes are one (the later's value).
    // PDFsharp keeps the whole name. A name longer than 85 characters (3 bytes each as #xx) is not plain.
    [InlineData("/Names << /Dests << /Names [({X254}) [3 0 R /Fit] ({X255}) [4 0 R /Fit]] >> >>", "/{X300}")]
    [InlineData("/Names << /Dests << /Names [({X85}) [4 0 R /Fit]] >> >>", "/{#58 86}")]
    [InlineData("/Names << /Dests << /Names [/{X300} [4 0 R /Fit]] >> >>", "({X255})")]
    [InlineData("/Dests << /{X300}A [3 0 R /Fit] /{X300}B [4 0 R /Fit] >>", "/{X300}A")]
    [InlineData("/Dests << /{X300}A [4 0 R /Fit] >>", "({X255})")]
    // PDFium skips a byte of a hex string that is no hex digit,
    // PDFsharp reads it as 0 (run: <4z44> is (D@) in PDFium, "@D" here); a string read from a hex literal is not plain,
    // and an indirect string too, as PDFsharp does not keep that it was hex.
    [InlineData("/Names << /Dests << /Names [(D@) [4 0 R /Fit]] >> >>", "<4z44>")]
    [InlineData("/Names << /Dests << /Names [<4z44> [4 0 R /Fit]] >> >>", "(D@)")]
    [InlineData("/Names << /Dests << /Names [11 0 R [4 0 R /Fit]] >> >>", "(D@)")]
    [InlineData("/Names << /Dests << /Names [(D@) [4 0 R /Fit]] >> >>", "11 0 R")]
    // PDFsharp reads '#', a hex digit and a whitespace or
    // delimiter as one byte (the latter as 0) and goes on with the name; PDFium ends the name there and keeps "#4". /S#4
    // then a space is "S@" here, "S#4" there; /S#4 then "%x" and a newline is "S@x" here, "S#4" there (the comment
    // dropped). A name or string with '#' is not plain, and a name key with a character such a byte can be (' ', '0', '@',
    // 'P', '`', 'p') leaves the names not all read.
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit]] >> >>", "/S#4")]
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit]] >> >>", "/S#4 null")]
    [InlineData("/Dests << /S#4 [4 0 R /Fit] >>", "(S#4)")]
    [InlineData("/Names << /Dests << /Names [/S#4 [4 0 R /Fit]] >> >>", "(S#4)")]
    [InlineData("/Dests << /S#40 [4 0 R /Fit] /S#4 [3 0 R /Fit] >>", "/S@")]
    [InlineData("/Dests << /S#4%x\n[4 0 R /Fit] >>", "/S#4")]
    [InlineData("/Names << /Dests << /Names [/S#4%x\n[4 0 R /Fit]] >> >>", "/S#4")]
    public async Task ANoteRunningAGoToToANameNotReadAsPdfiumLooksItUp_IsNotSaved(string names, string name, bool indexIncomplete = false)
    {
        names = Repeated(names);
        name = Repeated(name);
        var pdf = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R {names} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R >> >>{(indexIncomplete ? " /Annots [30 0 R]" : "")} >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Chapter {Secret}) /A << /S /GoTo /D {name} >> >>")
            .Obj(11, (names + name).Contains("11 0 R") ? "<4z44>" : "(D@)") // a tree key or a name, in some rows (only there, else not read, UnreliableRead)
            .Obj(30, "<< /Type /Annot /Subtype /Widget /Rect [0 0 1 1] /Parent 3 0 R >>")
            .Stream(5, "", "/Fm1 Do\n")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate 20 0 R", "0 0 1 rg 0 0 10 10 re f")
            .Stream(9, "", "two") // a tree key, in some rows
            .BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(saved, Secret), "the note running a GoTo to a name not read as PDFium looks it up is still in the file");
    }

    /// <summary>A name tree key that is no
    /// string or name (PDFium reads it as text: not run), or a key, in the tree or the catalog's /Dests, with a character
    /// outside 0x20-0x7E (PDFium compares up to a NUL and reads 0x7F as U+0000; PDFsharp reads /S#zz as "S\0"), leaves the names not all read; a plain key, a space included, does not.</summary>
    [Theory]
    [InlineData("/Names << /Dests << /Names [0 [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [1.5 [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [null [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [true [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [[(two)] [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [<< >> [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [9 0 R [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [(A\\000x) [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [(S\\177) [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [(a\\nb) [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [(a\\tb) [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [/S#7F [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [/S#zz [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Dests << /S#7F [3 0 R /Fit] >>", true)]
    [InlineData("/Dests << /S#00 [3 0 R /Fit] >>", true)]
    [InlineData("/Dests << /S#0A [3 0 R /Fit] >>", true)]
    // A name longer than 85 characters (PDFium keeps its first 255
    // bytes, 3 each as #xx), a string read from a hex literal (PDFium skips what is no hex digit, PDFsharp reads it as 0),
    // and an indirect string (PDFsharp does not keep that it was hex). 85 characters, as #xx too, are plain.
    [InlineData("/Names << /Dests << /Names [/{X86} [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Dests << /{X86} [3 0 R /Fit] >>", true)]
    [InlineData("/Dests << /{#58 86} [3 0 R /Fit] >>", true)]
    [InlineData("/Names << /Dests << /Names [<4z44> [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [<41> [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [10 0 R [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [({X300}) [3 0 R /Fit] /{X85} [3 0 R /Fit]] >> >>", false)]
    [InlineData("/Dests << /{X85} [3 0 R /Fit] /{#58 84}Y [3 0 R /Fit] >>", false)]
    [InlineData("/Names << /Dests << /Names [(two) [3 0 R /Fit] /two [3 0 R /Fit] (a b) [3 0 R /Fit] (~ !) [3 0 R /Fit]] >> >>", false)]
    // A key with '#' (PDFium may read a name as "S#4" that
    // PDFsharp reads as "S@") is not plain. A source with '#' and a byte that is no hex digit (/S#4 then a space,
    // "S@" here) is not read at all (UnreliableRead; test ASourceWithAByteNotAHexDigitWhereOneIsRead_IsFlagged), so round
    // 19's name keys holding ' ', '0', '@', 'P', '`' or 'p' are plain again (the r18 control /S#20x, and /pa).
    [InlineData("/Names << /Dests << /Names [(S#4) [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Names << /Dests << /Names [/S#23 [3 0 R /Fit]] >> >>", true)]
    [InlineData("/Dests << /S#23 [3 0 R /Fit] >>", true)]
    [InlineData("/Dests << /two [3 0 R /Fit] /S#20x [3 0 R /Fit] /pa [3 0 R /Fit] /S#40 [3 0 R /Fit] /P0 [3 0 R /Fit] >>", false)]
    [InlineData("/Dests << /two [3 0 R /Fit] /S~ [3 0 R /Fit] /S#41 [3 0 R /Fit] /Kx [3 0 R /Fit] >>", false)]
    [InlineData("/Names << /Dests << /Names [(S@) [3 0 R /Fit] (p0 P`) [3 0 R /Fit] /two [3 0 R /Fit]] >> >>", false)]
    [InlineData("/Dests << /two [3 0 R /Fit] /S~ [3 0 R /Fit] >>", false)]
    public void ANameKeyNotPlainText_LeavesTheNamesNotAllRead(string names, bool incomplete)
    {
        names = Repeated(names);
        var pdf = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R {names} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(10, "(~ !)")
            .Stream(9, "", "two")
            .BuildClassic(1);
        using var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var index = new PageImport.SourceIndex(source, 0, TestContext.Current.CancellationToken);

        Assert.False(index.Incomplete);
        Assert.Equal(incomplete, index.NamedDestinationsIncomplete);
    }

    /// <summary>2,000 notes on the kept page and 2,000 kept bookmarks go, each through
    /// its own << /D 9 0 R >>, to one long string. An earlier version read, checked and hashed its text once per holder (holders
    /// times its length); now once per string item, in the cut and in the bookmark writer: a string 4,096 times longer
    /// costs about its length more, not that times the holders.</summary>
    [Fact]
    public async Task ManyHoldersOfOneLongNamedDestination_CostItsLengthOnce()
    {
        const int holders = 2_000;
        async Task<(long Cut, long Outline)> WorkFor(int length)
        {
            var annots = new System.Text.StringBuilder();
            var raw = new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /Dests << /K [3 0 R /Fit] >> >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
                .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
                .Obj(9, $"({new string('a', length)})")
                .Obj(20, $"<< /Type /Outlines /First 1000 0 R /Last {999 + holders} 0 R /Count {holders} >>");
            for (var i = 0; i < holders; i++)
            {
                raw.Obj(10_000 + i, "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /A << /S /GoTo /D << /D 9 0 R >> >> >>");
                annots.Append($"{10_000 + i} 0 R ");
                raw.Obj(1000 + i, $"<< /Title (B{i}) /Parent 20 0 R{(i > 0 ? $" /Prev {999 + i} 0 R" : "")}{(i < holders - 1 ? $" /Next {1001 + i} 0 R" : "")} /Dest << /D 9 0 R >> >>");
            }
            var pdf = raw.Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [{annots}] >>").BuildClassic(1);
            var report = new LeftOutContentReport();
            var outline = new StrongBox<long>();
            OutlineIO.ReadWorkForTests.Value = outline;
            try
            {
                var session = new PdfDocumentSession();
                session.AddSource(pdf, 2);
                session.RemoveAt(1);
                await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken, report);
            }
            finally
            {
                OutlineIO.ReadWorkForTests.Value = null;
            }
            return (report.Work, outline.Value);
        }
        var (shortCut, shortOutline) = await WorkFor(64);
        var (longCut, longOutline) = await WorkFor(64 * 4_096); // 256 KiB: once 4,096 units, once per holder 8 million
        Assert.True(longCut - shortCut < 100_000, $"cut: {shortCut} units, {longCut} with the long string");
        Assert.True(longOutline - shortOutline < 100_000, $"bookmark writer: {shortOutline} units, {longOutline} with the long string");
    }

    /// <summary>Two notes page 0 draws and two bookmarks go, each through its own << /D 9 0 R >>,
    /// to one name or string the tree gives the deleted page. The decision is kept per name or string item, so
    /// the second holder takes the first's: each must be left out (a name, found plain; a string, indirect so not plain).</summary>
    [Theory]
    [InlineData("/two")]
    [InlineData("(two)")]
    public async Task TwoHoldersOfOneNameToADeletedPage_AreBothNotSaved(string obj9)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 30 0 R /Names << /Dests << /Names [(two) [4 0 R /Fit]] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R /Fm2 10 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(9, obj9)
            .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Note A {Secret}) /A << /S /GoTo /D << /D 9 0 R >> >> >>")
            .Obj(21, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Note B {Secret}) /A << /S /GoTo /D << /D 9 0 R >> >> >>")
            .Obj(30, "<< /Type /Outlines /First 31 0 R /Last 33 0 R /Count 3 >>")
            .Obj(31, $"<< /Title (Bookmark A {Secret}) /Parent 30 0 R /Next 32 0 R /Dest << /D 9 0 R >> >>")
            .Obj(32, $"<< /Title (Bookmark B {Secret}) /Parent 30 0 R /Prev 31 0 R /Next 33 0 R /Dest << /D 9 0 R >> >>")
            .Obj(33, "<< /Title (Kept) /Parent 30 0 R /Prev 32 0 R /Dest [3 0 R /Fit] >>")
            .Stream(5, "", "/Fm1 Do /Fm2 Do\n")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate 20 0 R", "0 0 1 rg 0 0 10 10 re f")
            .Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate 21 0 R", "0 0 1 rg 0 0 10 10 re f")
            .BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(saved, Secret), "a second note or bookmark sharing the first's name is still in the file");
        using var doc = PdfReader.Open(new MemoryStream(saved), PdfDocumentOpenMode.Import);
        Assert.Equal(["Kept"], OutlineIO.Read(doc).Select(b => b.Title));
    }

    /// <summary>1,000 name tree nodes share one /Names array of
    /// 6,000 pairs, (a) to no page each. An earlier version spent one visit per node and none per pair: (a) got 6 million values
    /// (with 20,000 nodes and 50,000 pairs, 10^9: out of memory). Each pair now spends one: past the budget the names are
    /// not all read, so a bookmark to (a) is dropped (any name may lead out), title included.</summary>
    [Fact]
    public async Task NameTreeNodesSharingOneNamesArray_SpendTheBudgetPerPair()
    {
        const int nodes = 1_000, pairs = 6_000; // 6 million pairs read: past the 5 million visits of the budget
        var kids = new System.Text.StringBuilder();
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /Names << /Dests 25 0 R >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(9, $"[{string.Concat(Enumerable.Repeat("(a) 0 ", pairs))}]")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 21 0 R /Count 1 >>")
            .Obj(21, $"<< /Title (Chapter {Secret}) /Parent 20 0 R /Dest (a) >>");
        for (var i = 0; i < nodes; i++)
        {
            raw.Obj(100 + i, "<< /Names 9 0 R >>");
            kids.Append($"{100 + i} 0 R ");
        }
        var pdf = raw.Obj(25, $"<< /Kids [{kids}] >>").BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        using (var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        {
            var index = new PageImport.SourceIndex(source, 0, ct);
            Assert.False(index.Incomplete);
            Assert.True(index.NamedDestinationsIncomplete, "the shared array was read once per node, unspent");
            Assert.True(index.NamedDestinations.Values.Sum(v => (long)v.Count) <= 5_000_000, "more values than the budget");
        }
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, ct);

        Assert.False(RawPdf.Contains(saved, Secret), "the bookmark to a name the cut could not all read is still in the file");
    }

    /// <summary>A field whose widgets are all on the pages left out (the second
    /// half), seen from each of them through /Parent. An earlier version asked, on every such edge, whether a kept page owns the
    /// field (a walk over its owners, none kept): quadratic in the pages. Now asked once per node: the cut's work grows
    /// about linearly with the document.</summary>
    [Fact]
    public async Task AFieldOfThePagesLeftOut_IsCutInWorkLinearInTheDocument()
    {
        async Task<long> WorkFor(int pages)
        {
            var report = new LeftOutContentReport();
            await new PdfPageService().ExtractPagesAsync(OneFieldOnManyPages(pages, pages / 2), Enumerable.Range(0, pages / 2).ToList(),
                TestContext.Current.CancellationToken, report);
            return report.Work;
        }
        var small = await WorkFor(500);
        var large = await WorkFor(4_000); // 8 times the pages
        Assert.True(large < 16 * small, $"500 pages: {small} units, 4,000 pages: {large}");
    }

    /// <summary>Page import copies no catalog entry, so an output made
    /// of imported pages had no /OCProperties and drew what a kept page draws under a layer the source hides. The
    /// outputs now carry the source's configuration for the layers their pages hold: page 0 renders as before in an
    /// extract, a split, a delete, a duplicate and a redaction of page 1; page 1's own layer (its name, the secret) is
    /// not carried.</summary>
    [Fact]
    public async Task AKeptPagesContentUnderALayerSwitchedOff_StaysHidden()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [30 0 R 31 0 R 32 0 R] /D << /BaseState /ON /OFF [30 0 R 31 0 R] /Order [30 0 R 31 0 R 32 0 R] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(30, "<< /Type /OCG /Name (Hidden on page 0) >>")
            .Obj(31, $"<< /Type /OCG /Name (IBAN {Secret}) >>")
            .Obj(32, "<< /Type /OCG /Name (Shown on page 0) >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> /Properties << /L0 30 0 R /L2 32 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /Properties << /L1 31 0 R >> >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /OC /L0 BDC 1 0 0 rg 20 20 100 100 re f EMC /OC /L2 BDC 0 0 1 rg 150 20 100 100 re f EMC\n")
            .Stream(6, "", $"BT /F1 12 Tf 20 250 Td (Page one) Tj ET /OC /L1 BDC 0 1 0 rg 20 20 100 100 re f EMC\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        var duplicate = await pages.BuildPagesAsync(session, [0], ct);
        session.RemoveAt(1);
        var outputs = new (string What, byte[] Output)[]
        {
            ("extract", await pages.ExtractPagesAsync(pdf, [0], ct)),
            ("split", (await pages.SplitEveryAsync(pdf, 1, ct))[0]),
            ("delete", await pages.BuildFromSessionAsync(session, ct)),
            ("duplicate", duplicate),
            ("redaction", await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct)),
        };
        foreach (var (what, output) in outputs)
        {
            await AssertRendersAlike(pdf, output, $"{what}: page 0 under its layers");
            Assert.False(RawPdf.Contains(output, Secret), $"{what}: page 1's layer is in the file");
            Assert.False(RawPdf.Contains(output, "HisuiOcg"), $"{what}: a tag is left in the file");
        }
    }

    /// <summary>The configuration carried is the source's, filtered to the layers the output
    /// holds: its /Order (nesting kept, labels and the layers of page 1 dropped; no /Order where the source has none),
    /// its /Locked and its /RBGroups (a locked layer stays locked; radio-button groups stay exclusive).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLayerConfigurationCarried_IsTheSourcesFilteredToTheLayersKept(bool withOrder)
    {
        var order = withOrder ? $" /Order [32 0 R [(Group {Secret}) 30 0 R 31 0 R] [(Only page 1) 31 0 R]]" : "";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [30 0 R 31 0 R 32 0 R] /D << /BaseState /ON /OFF [30 0 R]" + order +
                    " /Locked [30 0 R 31 0 R] /RBGroups [[30 0 R 32 0 R] [31 0 R]] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(30, "<< /Type /OCG /Name (A) >>")
            .Obj(31, $"<< /Type /OCG /Name (IBAN {Secret}) >>")
            .Obj(32, "<< /Type /OCG /Name (C) >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> /Properties << /L0 30 0 R /L2 32 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> /Properties << /L1 31 0 R >> >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /OC /L0 BDC 1 0 0 rg 20 20 100 100 re f EMC /OC /L2 BDC 0 0 1 rg 150 20 100 100 re f EMC\n")
            .Stream(6, "", "/OC /L1 BDC 0 1 0 rg 20 20 100 100 re f EMC\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct);

        Assert.False(RawPdf.Contains(extract, Secret));
        using var doc = PdfReader.Open(new MemoryStream(extract), PdfDocumentOpenMode.Import);
        var config = doc.Internals.Catalog.Elements.GetDictionary("/OCProperties")!.Elements.GetDictionary("/D")!;
        string Names(PdfItem? item) => OutlineIO.Resolve(item) switch
        {
            PdfArray a => "[" + string.Join(" ", a.Elements.Select(Names)) + "]",
            PdfDictionary d => ((PdfString)d.Elements["/Name"]!).Value,
            var other => other?.ToString() ?? "",
        };
        if (withOrder) Assert.Equal("[C [A]]", Names(config.Elements["/Order"]));
        else Assert.Null(config.Elements["/Order"]);
        Assert.Equal("[A]", Names(config.Elements["/Locked"]));
        Assert.Equal("[[A C]]", Names(config.Elements["/RBGroups"]));
        Assert.Equal("[A]", Names(config.Elements["/OFF"]));
    }

    /// <summary>A merge of a source with /Order and one without. The layers of the second are
    /// listed after the first's /Order (an earlier version left them out of it, so a layers panel did not show them).</summary>
    [Fact]
    public async Task AMergedSourceWithoutLayerOrder_HasItsLayersListedAfterTheOthers()
    {
        static byte[] Source(string name, bool withOrder) => new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [30 0 R] /D << /BaseState /ON" + (withOrder ? " /Order [30 0 R]" : "") + " >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(30, $"<< /Type /OCG /Name ({name}) >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 5 0 R /Resources << /Properties << /L 30 0 R >> >> >>")
            .Stream(5, "", "/OC /L BDC 0 0 1 rg 0 0 10 10 re f EMC\n")
            .BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(Source("A", withOrder: true), 1);
        session.AddSource(Source("B", withOrder: false), 1);

        var merged = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        using var doc = PdfReader.Open(new MemoryStream(merged), PdfDocumentOpenMode.Import);
        var order = doc.Internals.Catalog.Elements.GetDictionary("/OCProperties")!.Elements.GetDictionary("/D")!.Elements.GetArray("/Order")!;
        Assert.Equal(["A", "B"], order.Elements.Select(e => ((PdfString)((PdfDictionary)OutlineIO.Resolve(e)!).Elements["/Name"]!).Value));
    }

    /// <summary>The configuration is read once per source, within a budget, and
    /// the read stops when cancelled. <paramref name="distinct"/>: the /AS lists <c>applications</c> usage applications,
    /// each listing every one of the source's layers; one application listed that many times (an earlier version read it each
    /// time: applications × layers), or that many applications (no bound on what all of them list).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheLayerConfiguration_IsReadInBoundedWork_AndStopsWhenCancelled(bool distinct)
    {
        const int groups = 20_000, applications = 2_000;
        var pdf = new RawPdf().Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");
        var list = new System.Text.StringBuilder();
        for (var i = 0; i < groups; i++)
        {
            pdf.Obj(100_000 + i, $"<< /Type /OCG /Name (L{i}) >>");
            list.Append($"{100_000 + i} 0 R ");
        }
        pdf.Obj(9, $"[{list}]");
        var apps = new System.Text.StringBuilder();
        for (var i = 0; i < applications; i++)
        {
            var n = distinct ? 10_000 + i : 10_000;
            if (distinct || i == 0) pdf.Obj(n, "<< /Event /Print /Category [/Print] /OCGs 9 0 R >>");
            apps.Append($"{n} 0 R ");
        }
        pdf.Obj(1, $"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs 9 0 R /D << /AS [{apps}] >> >> >>");
        var bytes = pdf.BuildClassic(1);

        using (var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import))
        {
            var layers = new PageImport.OptionalContentCarrier();
            using (layers.Mark(doc, ct: TestContext.Current.CancellationToken)) { }
            using (layers.Mark(doc, ct: TestContext.Current.CancellationToken)) { } // a second part: read once
            var bound = distinct ? 4L * groups + applications + PageImport.OptionalContentCarrier.MaxEntries : 5L * groups + applications;
            Assert.True(layers.Work < bound, $"{layers.Work} units ({groups} layers, {applications} applications)");
        }
        using (var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import))
        {
            var layers = new PageImport.OptionalContentCarrier();
            Assert.Throws<OperationCanceledException>(() => layers.Mark(doc, ct: new CancellationToken(true)));
        }
    }

    /// <summary>A split marks the layers once per part. An earlier version tagged every layer
    /// of the source for every part (parts × layers); a part now tags only the layers its cut found its pages bring along.
    /// Also when the index can't tell what the pages own (<paramref name="incomplete"/>: page
    /// 0's widget has a page as /Parent), where an earlier version tagged every layer for every part (parts × layers): what each
    /// part's import copies is walked all the same.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASplitPart_TagsOnlyTheLayersItsPagesReach(bool incomplete)
    {
        const int pages = 1_500;
        var pdf = new RawPdf().Obj(10, Courier);
        var kids = new System.Text.StringBuilder();
        var groups = new System.Text.StringBuilder();
        for (var i = 0; i < pages; i++)
        {
            pdf.Obj(100_000 + i, $"<< /Type /OCG /Name (L{i}) >>")
               .Stream(200_000 + i, "", $"/OC /L BDC 0 0 1 rg 0 0 10 10 re f EMC")
               .Obj(300_000 + i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {200_000 + i} 0 R /Resources << /Properties << /L {100_000 + i} 0 R >> >>" +
                                 (incomplete && i == 0 ? " /Annots [9 0 R]" : "") + " >>");
            kids.Append($"{300_000 + i} 0 R ");
            groups.Append($"{100_000 + i} 0 R ");
        }
        pdf.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages} >>")
           .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [{groups}] /D << /OFF [{groups}] >> >> >>");
        var ct = TestContext.Current.CancellationToken;
        if (incomplete) pdf.Obj(9, "<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /Parent 300001 0 R >>");
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);
        var index = new PageImport.SourceIndex(doc, 2, ct); // as the split builds it
        Assert.Equal(incomplete, index.Incomplete);
        var layers = new PageImport.OptionalContentCarrier();
        var tagged = 0;
        for (var i = 0; i < pages; i++)
        {
            using var cut = PageImport.CutPathsToPagesLeftOut(doc, [i], ct, index: index);
            using (layers.Mark(doc, cut, ct))
                tagged += Enumerable.Range(0, pages).Count(g => doc.Internals.GetObject(new PdfObjectID(100_000 + g)) is PdfDictionary d &&
                                                                 d.Elements.Keys.Any(k => k.StartsWith("/HisuiOcg", StringComparison.Ordinal)));
        }
        Assert.Equal(pages, tagged); // each part: its own layer
        Assert.True(layers.Work < 16L * pages, $"{layers.Work} units for {pages} parts of {pages} layers");
    }

    /// <summary>A copy of page 0 is made with page 1's content (page 0 is kept whole: its form's
    /// /PieceInfo reaches page 1's content). While page 1 is in the document that is nothing new; once the originals
    /// are deleted, the saved file holds page 1's content through the copy, and the save says so.</summary>
    [Fact]
    public async Task ACopyOfAPageKeptWithContentOfAnother_IsNoticedOnceTheOtherIsLeftOut()
    {
        var pdf = PrivateReferences("/PieceInfo on a form");
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        var copy = await pages.BuildPagesAsync(session, [0], ct);
        Assert.True(RawPdf.Contains(copy, Secret)); // the copy carries page 1's content
        session.Duplicate([0], copy, 1); // page 0, its copy, page 1

        var whole = new LeftOutContentReport();
        await pages.BuildFromSessionAsync(session, ct, whole);
        Assert.False(whole.MayHoldLeftOutContent, "every page is in the document");

        session.RemoveAt(0, 2); // the originals: the copy alone is left
        var report = new LeftOutContentReport();
        var saved = await pages.BuildFromSessionAsync(session, ct, report);
        Assert.True(RawPdf.Contains(saved, Secret));
        Assert.True(report.MayHoldLeftOutContent, "the copy holds page 1's content and the save says nothing");

        // So does a copy of the copy, and a session copied for building elsewhere (the recovery copy).
        var again = await pages.BuildPagesAsync(session, [0], ct);
        session.Duplicate([0], again, 1);
        session.RemoveAt(0);
        var second = new LeftOutContentReport();
        await pages.BuildFromSessionAsync(session.CopyCurrent(), ct, second);
        Assert.True(second.MayHoldLeftOutContent, "a copy of the copy");
    }

    /// <summary>A restored copy noted as holding content of pages left out before it was made. Every
    /// build of it with a report says so, the unchanged document (returned as is) and a copy made in the session included;
    /// a copy of one of its pages is told to the duplicate (which makes it an image), and the note goes with the copy.</summary>
    [Fact]
    public async Task ASourceNotedAsHoldingContentOfPagesLeftOut_IsReportedByEveryOutput()
    {
        // Two pages sharing nothing but a font (the rule now reports a page reaching the other's content by a
        // private key, so that only the note tells).
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 10 0 R >> >> >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 10 0 R >> >> >>")
            .Stream(5, "", "BT /F1 12 Tf 20 200 Td (Page 0) Tj ET")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Page 1) Tj ET")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        var id = session.AddSource(pdf, 2);

        var before = new LeftOutContentReport();
        await pages.BuildFromSessionAsync(session, ct, before);
        Assert.False(before.MayHoldLeftOutContent, "nothing is noted yet");

        session.NoteMayHoldContentOfPagesLeftOut(id);
        var unchanged = new LeftOutContentReport();
        Assert.Same(pdf, await pages.BuildFromSessionAsync(session, ct, unchanged));
        Assert.True(unchanged.MayHoldLeftOutContent, "the document as restored");
        var copied = new LeftOutContentReport();
        await pages.BuildFromSessionAsync(session.CopyCurrent(), ct, copied);
        Assert.True(copied.MayHoldLeftOutContent, "a session copied for building elsewhere (the next recovery copy)");

        var duplicate = new LeftOutContentReport();
        var copy = await pages.BuildPagesAsync(session, [1], ct, duplicate); // page 1 shares nothing with page 0
        Assert.Equal([0], duplicate.OutputPagesKeptWhole);
        session.Duplicate([1], copy, 1);
        session.RemoveAt(0, 1); // the restored pages: the copy alone is left
        var saved = new LeftOutContentReport();
        await pages.BuildFromSessionAsync(session, ct, saved);
        Assert.True(saved.MayHoldLeftOutContent, "the copy of a restored page");
    }

    /// <summary>Not reachable through PDFsharp 6.2.4.
    /// A page (or a /Pages node above it) whose /Resources is there but is not a dictionary, below a /Pages node whose
    /// /Resources is one, makes PDFsharp throw while it reads the page tree (PdfPage.InheritValues casts it), so no
    /// operation gets that far. (A page with such /Resources and no dictionary above it has nothing to fall back to.)</summary>
    [Theory]
    [InlineData("[]", false)]
    [InlineData("12", false)]
    [InlineData("null", false)]
    [InlineData("99 0 R", false)]
    [InlineData("[]", true)]
    public void PdfSharp_RefusesAPageTreeWithResourcesThatAreNotADictionaryBelowOnesThatAre(string value, bool onTheNode)
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [8 0 R 4 0 R] /Count 2 /Resources << /Font << /F1 10 0 R >> >> >>")
            .Obj(8, $"<< /Type /Pages /Parent 2 0 R /Kids [3 0 R] /Count 1{(onTheNode ? $" /Resources {value}" : "")} >>")
            .Obj(10, Courier)
            .Obj(3, $"<< /Type /Page /Parent 8 0 R /MediaBox [0 0 300 300]{(onTheNode ? "" : $" /Resources {value}")} >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .BuildClassic(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        Assert.Throws<InvalidCastException>(() => doc.Pages[0]);
    }

    /// <summary>The same, hardened for a PDFsharp that would read such a tree: page 0's own /Resources is not a
    /// dictionary (PDFium then looks nothing up, not in the /Pages node's resources either: CPDF_Page's GetPageAttr takes
    /// the nearest /Resources whatever it is), so the cut does not give page 0 a copy of the /Pages node's resources,
    /// which name page 1's secret image as page 0's content does.</summary>
    [Fact]
    public void APageWhoseOwnResourcesAreNotADictionary_IsNotGivenThoseOfThePageTree()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(10, Courier)
            .Stream(12, SecretImage, Secret, flate: false)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R >>")
            .Stream(5, "", "q 270 0 0 30 10 100 cm /Im5 Do Q\n")
            .Stream(6, "", $"q 270 0 0 30 10 10 cm /Im5 Do Q\nBT /F1 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        // The tree PDFsharp refuses to read, made after it has read it.
        var image = Assert.IsType<PdfDictionary>(doc.Internals.GetObject(new PdfObjectID(12)));
        var shared = new PdfDictionary(doc);
        var xobjects = new PdfDictionary(doc);
        xobjects.Elements["/Im5"] = image.Reference!;
        xobjects.Elements["/Other"] = image.Reference!; // so that a pruned copy differs
        shared.Elements["/XObject"] = xobjects;
        doc.Pages.Elements["/Resources"] = shared;
        doc.Pages[1].Elements["/Resources"] = shared;
        doc.Pages[0].Elements["/Resources"] = new PdfArray(doc);

        using var cut = PageImport.CutPathsToPagesLeftOut(doc, [0]);
        Assert.IsNotType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"]));
    }

    /// <summary>Finding 7: a kept page drawing a font by a name with a byte above 0x7F (escaped as UTF-8) from resources
    /// it shares with page 1 renders as before (its resources are kept whole: where the name is found can't be told).</summary>
    [Fact]
    public async Task AKeptPageDrawingANonAsciiResourceName_RendersAsBefore()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(7, "<< /Font << /F#c3#a9 10 0 R >> /XObject << /Im2 12 0 R >> >>")
            .Obj(10, Courier)
            .Stream(12, SecretImage, Secret, flate: false)
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources 7 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources 7 0 R >>")
            .Stream(5, "", "BT /F#c3#a9 24 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(6, "", $"q 270 0 0 30 10 10 cm /Im2 Do Q\nBT /F#c3#a9 12 Tf 20 250 Td (IBAN {Secret}) Tj ET\n")
            .BuildClassic(1);
        var ct = TestContext.Current.CancellationToken;

        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        await AssertRendersAlike(pdf, extract, "extract");
        Assert.True(report.MayHoldLeftOutContent);

        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
        Assert.False(RawPdf.Contains(redacted, Secret), "redaction");
    }

    /// <summary>Finding 5: a bookmark to a deleted page goes with it, title included; its children that remain move up,
    /// and a bookmark with no page target stays. Also when a form the kept page draws reaches the
    /// outline (<paramref name="reached"/>: the deleted page's bookmark, a kept one beside it, the outline's root) or a
    /// name tree of destinations whose entry goes to the deleted page: the bookmark, the entry and its name are the
    /// deleted page's, cut whole. The deleted page's bookmark goes to it by
    /// <paramref name="dest"/>: an explicit destination, a GoTo action, a name (resolved as OutlineIO.DestPage resolves
    /// it), a GoTo action to a name.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("22 0 R")]
    [InlineData("21 0 R")]
    [InlineData("20 0 R")]
    [InlineData("25 0 R")]
    [InlineData("22 0 R", "/A GoTo")]
    [InlineData("22 0 R", "named /Dest")]
    [InlineData("22 0 R", "/A GoTo to a name")]
    [InlineData("20 0 R", "/A GoTo")]
    [InlineData("20 0 R", "named /Dest")]
    // A destination dictionary; a GoTo chained by /Next.
    [InlineData("22 0 R", "/Dest dictionary")]
    [InlineData("20 0 R", "/Dest dictionary")]
    [InlineData("", "/A URI /Next GoTo")]
    [InlineData("22 0 R", "/A URI /Next GoTo")]
    [InlineData("20 0 R", "/A URI /Next GoTo")]
    // A bookmark is dropped when any GoTo
    // of its chain goes to a page left out, when its chain goes on past what is walked (actions, or numbers in an array,
    // each a step), and when a /Dest that is no destination stands beside such an /A.
    [InlineData("", "/A GoTo kept /Next GoTo")]
    [InlineData("22 0 R", "/A GoTo kept /Next GoTo")]
    [InlineData("", "a chain past the cap before GoTo")]
    [InlineData("22 0 R", "a chain past the cap before GoTo")]
    [InlineData("", "/Next numbers past the cap before GoTo kept")]
    [InlineData("", "/Dest 0 beside /A GoTo")]
    [InlineData("22 0 R", "/Dest 0 beside /A GoTo")]
    // A name the catalog's /Dests gives the
    // kept page and the name tree the deleted one, or the tree gives twice, the kept page first: any of its values counts.
    [InlineData("", "/Dest name, /Dests kept, tree out")]
    [InlineData("", "/Dest string, /Dests kept, tree out")]
    [InlineData("", "/A GoTo string, /Dests kept, tree out")]
    [InlineData("", "/Dest string, tree key duplicated")]
    // A name in a destination dictionary (as the cut reads it), and names the cut could not read (its index is incomplete:
    // a kept widget's /Parent is a page), where the first value goes to the kept page: any name may lead out.
    [InlineData("", "/Dest dictionary to a name")]
    [InlineData("", "/Dest string, /Dests kept, tree out, names not read")]
    // The tree's leaf is reached first 33 levels down (past what is read), then 3 levels
    // down through another branch: the names are not all read, so (two) may lead out (the bookmark, and the cut's walk).
    [InlineData("", "/Dest string, tree leaf first reached too deep")]
    [InlineData("22 0 R", "/Dest string, tree leaf first reached too deep")]
    // A name with a byte above 0x7F, which PDFium looks
    // up by its bytes and PDFsharp reads as UTF-8 (U+FFFD): the tree's (S\351) is "Sé" here, /S#e9 "S\uFFFD", so it was not
    // found; /S#e9 and /S#ff are one key here (the later's value, the kept page). A string with a byte order mark leads out
    // too, though PDFium reads <FEFF004B> as (K), the kept page (a false positive the decision accepts).
    [InlineData("", "/Dest name above 0x7F, tree string above 0x7F")]
    [InlineData("", "/Dest name above 0x7F, /Dests keys one here")]
    [InlineData("", "/Dest string with a byte order mark")]
    // A tree key that is no string or name
    // (PDFium reads a stream's data, else ""; not run) was skipped and the names read as complete; (A\000x) and (A\000y)
    // are one key in PDFium (it compares up to a NUL), (S\177) is (S\000) there (0x7F reads as U+0000); (K\000), not found
    // here, leads out too (a false positive the decision accepts).
    [InlineData("", "/Dest string, tree key a stream")]
    [InlineData("", "/Dest empty string, tree key a number")]
    [InlineData("", "/Dest string with NUL, tree keys one in PDFium")]
    [InlineData("", "/Dest string with NUL, tree key with 0x7F")]
    [InlineData("", "/Dest string with NUL, /Dests kept")]
    // PDFium
    // keeps a name's first 255 bytes after its slash, so /X300 is the tree's (X255), /#58 x 86 its (X85), a /Dests key
    // /X300A is (X255), and two /Dests keys sharing those bytes are one (the later's value); PDFium skips what is no hex digit in a hex string, PDFsharp
    // reads it as 0 (<4z44> is (D@) there, "@D" here), and an indirect string may have been hex (PDFsharp does not keep it).
    [InlineData("", "/Dest long name, tree key PDFium cuts it to")]
    [InlineData("", "/A GoTo long #xx name, tree key PDFium cuts it to")]
    [InlineData("", "/Dest long name, /Dests keys one in PDFium")]
    [InlineData("", "/Dest string, /Dests key PDFium cuts to it")]
    [InlineData("", "/Dest hex string, tree key read otherwise")]
    [InlineData("", "/Dest string, tree key hex")]
    [InlineData("", "/Dest string, tree key indirect hex")]
    // /S#4 then a space is "S#4" in PDFium, "S@" here; /S#4
    // then "%x" and a newline "S#4" there, "S@x" here; /S#40 and /S#4 are one /Dests key here (the later's value), two there.
    [InlineData("", "/Dest name #4, tree key with #")]
    [InlineData("", "/Dest string with #, /Dests key #4")]
    [InlineData("", "/Dest string with #, tree key #4")]
    [InlineData("", "/Dest name, /Dests keys #40 #4 one here")]
    [InlineData("", "/Dest name #4, /Dests key #4%")]
    [InlineData("", "/Dest name #4, tree key #4%")]
    public async Task ABookmarkToADeletedPage_IsNotSaved(string reached, string dest = "explicit")
    {
        var toPage1 = dest switch
        {
            "/Dest name, /Dests kept, tree out" => "/Dest /two",
            "/Dest string, /Dests kept, tree out" or "/Dest string, tree key duplicated" or
                "/Dest string, /Dests kept, tree out, names not read" or "/Dest string, tree leaf first reached too deep" => "/Dest (two)",
            "/A GoTo string, /Dests kept, tree out" => "/A << /S /GoTo /D (two) >>",
            "/Dest dictionary to a name" => "/Dest << /D (two) >>",
            "/Dest name above 0x7F, tree string above 0x7F" or "/Dest name above 0x7F, /Dests keys one here" => "/Dest /S#e9",
            "/Dest string with a byte order mark" => "/Dest <FEFF004B>",
            "/Dest string, tree key a stream" => "/Dest (two)",
            "/Dest empty string, tree key a number" => "/Dest ()",
            "/Dest string with NUL, tree keys one in PDFium" => "/Dest (A\\000y)",
            "/Dest string with NUL, tree key with 0x7F" => "/Dest (S\\000)",
            "/Dest string with NUL, /Dests kept" => "/Dest (K\\000)",
            "/Dest long name, tree key PDFium cuts it to" => Repeated("/Dest /{X300}"),
            "/A GoTo long #xx name, tree key PDFium cuts it to" => Repeated("/A << /S /GoTo /D /{#58 86} >>"),
            "/Dest long name, /Dests keys one in PDFium" => Repeated("/Dest /{X300}A"),
            "/Dest string, /Dests key PDFium cuts to it" => Repeated("/Dest ({X255})"),
            "/Dest hex string, tree key read otherwise" => "/Dest <4z44>",
            "/Dest string, tree key hex" or "/Dest string, tree key indirect hex" => "/Dest (D@)",
            "/Dest name #4, tree key with #" or "/Dest name #4, /Dests key #4%" or "/Dest name #4, tree key #4%" => "/Dest /S#4",
            "/Dest string with #, /Dests key #4" or "/Dest string with #, tree key #4" => "/Dest (S#4)",
            "/Dest name, /Dests keys #40 #4 one here" => "/Dest /S@",
            "/A GoTo kept /Next GoTo" => "/A << /S /GoTo /D [3 0 R /Fit] /Next << /S /GoTo /D [4 0 R /Fit] >> >>",
            "a chain past the cap before GoTo" => "/A 1000 0 R",
            "/Next numbers past the cap before GoTo kept" =>
                $"/A << /S /URI /URI (https://example.invalid) /Next [{string.Concat(Enumerable.Repeat("0 ", PdfTreeWalk.MaxDepth))}<< /S /GoTo /D [3 0 R /Fit] >>] >>",
            "/Dest 0 beside /A GoTo" => "/Dest 0 /A << /S /GoTo /D [4 0 R /Fit] >>",
            "/Dest dictionary" => "/Dest << /D [4 0 R /Fit] >>",
            "/A URI /Next GoTo" => "/A << /S /URI /URI (https://example.invalid) /Next << /S /GoTo /D [4 0 R /Fit] >> >>",
            "/A GoTo" => "/A << /S /GoTo /D [4 0 R /Fit] >>",
            "named /Dest" => "/Dest (two)",
            "/A GoTo to a name" => "/A << /S /GoTo /D (two) >>",
            _ => "/Dest [4 0 R /Fit]",
        };
        var page0 = reached == "" ? "" : " /Contents 5 0 R /Resources << /XObject << /Fm1 8 0 R >> >>";
        if (dest == "/Dest string, /Dests kept, tree out, names not read") page0 += " /Annots [30 0 R]";
        var dests = dest switch
        {
            _ when dest.Contains("/Dests kept") => " /Dests << /two [3 0 R /Fit] >>",
            "/Dest name above 0x7F, /Dests keys one here" => " /Dests << /S#e9 [4 0 R /Fit] /S#ff [3 0 R /Fit] >>",
            "/Dest string with a byte order mark" or "/Dest string with NUL, /Dests kept" => " /Dests << /K [3 0 R /Fit] >>",
            "/Dest long name, /Dests keys one in PDFium" => Repeated(" /Dests << /{X300}A [3 0 R /Fit] /{X300}B [4 0 R /Fit] >>"),
            "/Dest string, /Dests key PDFium cuts to it" => Repeated(" /Dests << /{X300}A [4 0 R /Fit] >>"),
            "/Dest string with #, /Dests key #4" => " /Dests << /S#4 [4 0 R /Fit] >>",
            "/Dest name, /Dests keys #40 #4 one here" => " /Dests << /S#40 [4 0 R /Fit] /S#4 [3 0 R /Fit] >>",
            "/Dest name #4, /Dests key #4%" => " /Dests << /S#4%x\n[4 0 R /Fit] >>",
            _ => "",
        };
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /Names << /Dests 25 0 R >>{dests} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 24 0 R /Count 4 >>")
            .Obj(21, "<< /Title (Kept) /Parent 20 0 R /Next 22 0 R /Dest [3 0 R /Fit] >>")
            .Obj(22, $"<< /Title (Chapter {Secret}) /Parent 20 0 R /Prev 21 0 R /Next 24 0 R /First 23 0 R /Last 23 0 R /Count 1 {toPage1} >>")
            .Obj(23, "<< /Title (Back to start) /Parent 22 0 R /Dest [3 0 R /Fit] >>")
            .Obj(24, "<< /Title (Notes) /Parent 20 0 R /Prev 22 0 R >>")
            .Obj(25, $"<< /Names [(Chapter {Secret}) 26 0 R {(dest == "/Dest string, tree key duplicated" ? "(two) [3 0 R /Fit] " : "")}(two) 26 0 R] >>")
            .Obj(26, "<< /D [4 0 R /Fit] >>")
            .Obj(30, "<< /Type /Annot /Subtype /Widget /Rect [0 0 1 1] /Parent 3 0 R >>")
            .Stream(5, "", "/Fm1 Do\n")
            .Stream(8, $"/Type /XObject /Subtype /Form /BBox [0 0 300 300] /HisuiPrivate {(reached == "" ? "null" : reached)}", "0 0 1 rg 0 0 10 10 re f")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300]{page0} >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>");
        if (dest == "a chain past the cap before GoTo")
            for (var i = 0; i <= PdfTreeWalk.MaxDepth; i++)
                raw.Obj(1000 + i, i < PdfTreeWalk.MaxDepth
                    ? $"<< /S /URI /URI (https://example.invalid/{i}) /Next {1001 + i} 0 R >>"
                    : "<< /S /GoTo /D [4 0 R /Fit] >>");
        if (dest == "/Dest string, tree leaf first reached too deep")
        {
            // Root 25 /Kids [40 41]: 41 to 71, a chain, puts 72 at level 32 and its kid 73, holding (two), at 33; 40 puts
            // 72 at level 2. The chain is pushed last, so walked first.
            raw.Obj(25, "<< /Kids [40 0 R 41 0 R] >>").Obj(40, "<< /Kids [72 0 R] >>").Obj(73, "<< /Names [(two) 26 0 R] >>");
            for (var i = 41; i <= 72; i++) raw.Obj(i, $"<< /Kids [{i + 1} 0 R] >>");
        }
        if (dest == "/Dest name above 0x7F, tree string above 0x7F") raw.Obj(25, $"<< /Names [(Chapter {Secret}) 26 0 R (S\\351) 26 0 R] >>");
        var key = dest switch
        {
            "/Dest string, tree key a stream" => "9 0 R 26 0 R",
            "/Dest empty string, tree key a number" => "0 26 0 R",
            "/Dest string with NUL, tree keys one in PDFium" => "(A\\000x) 26 0 R (A\\000y) [3 0 R /Fit]",
            "/Dest string with NUL, tree key with 0x7F" => "(S\\177) 26 0 R",
            "/Dest long name, tree key PDFium cuts it to" => Repeated("({X254}) [3 0 R /Fit] ({X255}) 26 0 R"),
            "/A GoTo long #xx name, tree key PDFium cuts it to" => Repeated("({X85}) 26 0 R"),
            "/Dest hex string, tree key read otherwise" => "(D@) 26 0 R",
            "/Dest string, tree key hex" => "<4z44> 26 0 R",
            "/Dest string, tree key indirect hex" => "11 0 R 26 0 R",
            "/Dest name #4, tree key with #" => "(S#4) 26 0 R",
            "/Dest string with #, tree key #4" => "/S#4 [4 0 R /Fit]", // not "/S#4 26 0 R": PDFsharp reads "S@26", then fails
            "/Dest name #4, tree key #4%" => "/S#4%x\n26 0 R",
            _ => null,
        };
        if (key is not null) raw.Obj(25, $"<< /Names [(Chapter {Secret}) 26 0 R {key}] >>").Stream(9, "", "two");
        if (dest == "/Dest string, tree key indirect hex") raw.Obj(11, "<4z44>"); // else every row is not read (UnreliableRead)
        if (dest == "/Dest string with NUL, /Dests kept") raw.Obj(25, $"<< /Names [(Chapter {Secret}) 26 0 R] >>");
        var pdf = raw.BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(saved, Secret), "the deleted page's bookmark title is still in the file");
        using var doc = PdfReader.Open(new MemoryStream(saved), PdfDocumentOpenMode.Import);
        var outline = OutlineIO.Read(doc);
        // A source with '#' or a hex string and a byte that is no hex digit (no bookmark kept) is read
        // through PDFium's save (UnreliableRead.OpenAsPdfiumReads): its bookmarks are PDFium's, the one to page 1 gone.
        Assert.Equal(["Kept", "Back to start", "Notes"], outline.Select(b => b.Title));
        Assert.Equal([0, 0, -1], outline.Select(b => b.PageIndex));
    }

    /// <summary>A kept bookmark to a name whose first value (the catalog's /Dests) goes to no
    /// page and whose next (the tree's) goes to the kept page: it goes to the kept page (an earlier version took the first value).</summary>
    [Fact]
    public async Task AKeptBookmarkToAName_GoesToTheFirstOfItsValuesThatGoesToAPage()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /Dests << /two [null /Fit] >> /Names << /Dests 25 0 R >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 21 0 R /Count 1 >>")
            .Obj(21, "<< /Title (Kept) /Parent 20 0 R /Dest (two) >>")
            .Obj(25, "<< /Names [(two) [3 0 R /Fit]] >>")
            .BuildClassic(1);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        using var doc = PdfReader.Open(new MemoryStream(saved), PdfDocumentOpenMode.Import);
        var outline = OutlineIO.Read(doc);
        Assert.Equal(["Kept"], outline.Select(b => b.Title));
        Assert.Equal([0], outline.Select(b => b.PageIndex));
    }

    /// <summary>2,000 bookmarks, each /A 9 0 R, one array
    /// of 255 GoTo actions to (zz), and a name tree of 200,000 pairs (in an object stream, <paramref name="packed"/>), where
    /// (zz) is the first 1,000 (<paramref name="named"/>, all to the kept page) or none. An earlier version looked each GoTo up in
    /// the tree (10^11 comparisons, not counted, not cancellable); the outline is read with the cut's names, each
    /// destination and each name once: the counted work is linear in the outline (a lookup of every value per GoTo would
    /// be 5·10^8), and the deadline turns an uncounted scan red instead of hanging.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ManyBookmarksOfManyNamedGoTos_AreReadInBoundedCountedWork(bool packed, bool named)
    {
        const int items = 2_000, pairs = 200_000, duplicates = 1_000;
        var tree = new System.Text.StringBuilder(pairs * 24).Append("<< /Names [");
        for (var i = 0; i < pairs; i++) tree.Append(named && i < duplicates ? "(zz) [3 0 R /Fit] " : $"(n{i:D6}) [3 0 R /Fit] ");
        tree.Append("] >>");
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /Names << /Dests 25 0 R >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>")
            .Obj(9, $"[{string.Concat(Enumerable.Repeat("<< /S /GoTo /D (zz) >> ", PdfTreeWalk.MaxDepth - 1))}]")
            .Obj(20, $"<< /Type /Outlines /First 1000 0 R /Last {999 + items} 0 R /Count {items} >>");
        for (var i = 0; i < items; i++)
            pdf.Obj(1000 + i, $"<< /Title (B{i}) /Parent 20 0 R{(i + 1 < items ? $" /Next {1001 + i} 0 R" : "")} /A 9 0 R >>");
        if (packed) pdf.Packed(25, tree.ToString());
        else pdf.Obj(25, tree.ToString());
        var session = new PdfDocumentSession();
        session.AddSource(packed ? pdf.Build(1) : pdf.BuildClassic(1), 2);
        session.RemoveAt(1);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // an earlier version runs for many minutes: red, not a hang
        var work = new StrongBox<long>();
        OutlineIO.ReadWorkForTests.Value = work;

        byte[] saved;
        try
        {
            saved = await new PdfPageService().BuildFromSessionAsync(session, deadline.Token);
        }
        finally { OutlineIO.ReadWorkForTests.Value = null; }

        Assert.True(work.Value >= items, $"{work.Value} units: the read was not counted");
        Assert.True(work.Value < 3L * items * PdfTreeWalk.MaxDepth, $"{work.Value} units");
        using var doc = PdfReader.Open(new MemoryStream(saved), PdfDocumentOpenMode.Import);
        var outline = OutlineIO.Read(doc);
        Assert.Equal(items, outline.Count);
        Assert.All(outline, b => Assert.Equal(named ? 0 : -1, b.PageIndex));
    }

    /// <summary>Finding 8: an exception after the resources were pruned leaves the source as it was.</summary>
    [Fact]
    public void ACutThatFails_LeavesTheSourceAsItWas()
    {
        using var doc = PdfReader.Open(new MemoryStream(SharedResources("form")), PdfDocumentOpenMode.Import);
        var before = doc.Pages[0].Elements["/Resources"];
        PageImport.AfterPruneForTests = () => throw new InvalidOperationException("after pruning");
        try
        {
            Assert.Throws<InvalidOperationException>(() => PageImport.CutPathsToPagesLeftOut(doc, [0]));
        }
        finally { PageImport.AfterPruneForTests = null; }
        Assert.Same(before, doc.Pages[0].Elements["/Resources"]);
    }

    /// <summary><paramref name="pages"/> pages sharing one /Resources; page i draws /X{i} (a /XObject of
    /// <paramref name="names"/> names, all one image) or, <paramref name="sameName"/>, /X0. <paramref name="unreadable"/>:
    /// that many pages also hold an inline image whose end can't be told as PDFium tells it.</summary>
    private static byte[] ManyPages(int pages, int names, bool sameName = false, int unreadable = 0)
    {
        var pdf = new RawPdf().Stream(11, GreenImage, Green).Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        var xobjects = new System.Text.StringBuilder();
        for (var i = 0; i < names; i++) xobjects.Append($"/X{i} 11 0 R ");
        pdf.Obj(7, $"<< /XObject << {xobjects}>> >>");
        var kids = new System.Text.StringBuilder();
        for (var i = 0; i < pages; i++)
        {
            kids.Append($"{100 + 2 * i} 0 R ");
            pdf.Obj(100 + 2 * i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {101 + 2 * i} 0 R /Resources 7 0 R >>")
               .Stream(101 + 2 * i, "", $"q 50 0 0 50 10 10 cm /X{(sameName ? 0 : i)} Do Q\n" +
                                       (i < unreadable ? "q 10 0 0 10 80 80 cm BI /W 1 /H 1 /CS /G /BPC 8 /F /AHx ID 00> EI Q\n" : ""));
        }
        return pdf.Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages} >>").BuildClassic(1);
    }

    /// <summary>Finding 4: pruning costs what the kept pages draw, not the names their shared dictionary holds.</summary>
    [Fact]
    public async Task PagesSharingADictionaryOfManyNames_ArePrunedInTimeLinearInWhatTheyDraw()
    {
        const int pages = 150;
        var pdf = ManyPages(pages, names: 20_000);
        var report = new LeftOutContentReport();
        var extract = await new PdfPageService().ExtractPagesAsync(pdf, Enumerable.Range(0, pages - 1).ToList(), TestContext.Current.CancellationToken, report);
        Assert.True(report.Work < 100 * pages, $"the cut spent {report.Work} units");
        await AssertRendersAlike(pdf, extract, "extract");
    }

    /// <summary>Finding 9: splitting into single pages costs about the same per page whatever the document's size, with
    /// one page or every page whose drawings can't be told.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task SplittingIntoSinglePages_CostsLinearlyInTheDocument(int unreadable)
    {
        async Task<long> WorkFor(int pages)
        {
            var pdf = ManyPages(pages, names: unreadable < 0 ? 4 : pages, sameName: unreadable < 0, unreadable: unreadable < 0 ? pages : unreadable);
            var report = new LeftOutContentReport();
            var parts = await new PdfPageService().SplitEveryAsync(pdf, 1, TestContext.Current.CancellationToken, report);
            Assert.Equal(pages, parts.Count);
            Assert.True(report.MayHoldLeftOutContent); // the unreadable page shares its resources
            return report.Work;
        }
        var small = await WorkFor(30);
        var large = await WorkFor(240); // 8 times the pages
        Assert.True(large < 16 * small, $"30 pages: {small} units, 240 pages: {large}");
    }

    /// <summary>
    /// The keys of a page PDFsharp 6.2.4's page import copies into the output page: the boxes, /Rotate, /Resources,
    /// /Contents and /Annots, nothing else (each other key probed holds a reference to a dictionary of its own; none
    /// is in the output, so /PieceInfo, /Thumb, /Metadata, /AA, /B, a private key … on a page never come along).
    /// </summary>
    [Fact]
    public void PdfSharp_PageImportCopiesOnlyTheBoxesRotateResourcesContentsAndAnnots()
    {
        string[] referenced = ["/PieceInfo", "/HisuiPrivate", "/Group", "/Thumb", "/Metadata", "/AA", "/B", "/Trans", "/SeparationInfo", "/AF", "/VP",
            "/BoxColorInfo", "/Resources", "/Annots", "/ID", "/PZ", "/PresSteps", "/OutputIntents", "/DPart"];
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /CropBox [0 0 290 290] /BleedBox [0 0 280 280] /TrimBox [0 0 270 270] " +
                    "/ArtBox [0 0 260 260] /Rotate 90 /UserUnit 1 /Tabs /S /StructParents 0 /Dur 5 /LastModified (D:2024) /Contents 19 0 R " +
                    string.Concat(referenced.Select((k, i) => $"{k} {(k == "/Annots" ? $"[{20 + i} 0 R]" : $"{20 + i} 0 R")} ")) + ">>")
            .Stream(19, "", "");
        for (var i = 0; i < referenced.Length; i++) pdf.Obj(20 + i, referenced[i] == "/Annots" ? "<< /Type /Annot /Subtype /Square /Rect [0 0 1 1] >>" : $"<< /Marker (probe{i}) >>");
        using var source = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1)), PdfDocumentOpenMode.Import);
        using var output = new PdfDocument();
        var page = output.AddPage(source.Pages[0]);
        var copied = referenced.Concat(["/MediaBox", "/CropBox", "/BleedBox", "/TrimBox", "/ArtBox", "/Rotate", "/UserUnit", "/Tabs", "/StructParents",
            "/Dur", "/LastModified", "/Contents"]).Where(k => page.Elements[k] is not null).Order(StringComparer.Ordinal);
        Assert.Equal("/Annots /ArtBox /BleedBox /Contents /CropBox /MediaBox /Resources /Rotate /TrimBox", string.Join(" ", copied));
        // Nor anywhere else in the saved file: only what /Resources references is there.
        using var saved = new MemoryStream();
        output.Save(saved);
        var bytes = saved.ToArray();
        for (var i = 0; i < referenced.Length; i++)
            if (referenced[i] != "/Annots")
                Assert.Equal(referenced[i] == "/Resources", RawPdf.Contains(bytes, $"(probe{i})"));
    }

    /// <summary>How PDFsharp keys a dictionary by a name holding bytes above 0x7F (escaped one byte, escaped as UTF-8,
    /// written raw): decoded as UTF-8, an invalid sequence as U+FFFD. The content walk decodes one byte to one character
    /// (/Fé, /GÃ©, /Hé), so such a name can't be matched to its key.</summary>
    [Fact]
    public void PdfSharp_KeysNamesWithBytesAbove0x7F()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Resources << /Font << /F#e9 10 0 R /G#c3#a9 10 0 R /Hé 10 0 R >> >> >>")
            .Obj(10, Courier)
            .BuildClassic(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var fonts = Assert.IsType<PdfDictionary>(Resolve(Assert.IsType<PdfDictionary>(Resolve(doc.Pages[0].Elements["/Resources"])).Elements["/Font"]));
        var keys = string.Join(" ", fonts.Elements.Keys.Order(StringComparer.Ordinal).Select(k => string.Join(",", k.Select(c => ((int)c).ToString("x")))));
        Assert.Equal("2f,46,fffd 2f,47,e9 2f,48,fffd", keys);
    }

    /// <summary>How PDFsharp reads destination names and strings with bytes above
    /// 0x7F, where PDFium looks up the bytes: a name as UTF-8, an invalid sequence as U+FFFD (/S#e9 and /S#ff are one
    /// /Dests key, the later's value read); a string one byte to one character (each byte above 0x7F a character above
    /// 0x7F), or, after a byte order mark (UTF-16 or UTF-8), decoded, escape sequences kept. What
    /// PageImport.SourceIndex.IsPlainText tells apart.</summary>
    [Fact]
    public void PdfSharp_ReadsDestinationNamesAndStringsAbove0x7F()
    {
        var every = string.Concat(Enumerable.Range(0x80, 0x80).Select(b => $"<53{b:x2}> "));
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Dests << /S#e9 [3 0 R /Fit] /S#ff [3 0 R /XYZ] >> /Probe 9 0 R /Every 10 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(9, "[/S#e9 /S#c3#a9 (S\\351) <53e9> <FEFF0053> <EFBBBF53> <FEFF001B656E001B00740077006F>]")
            .Obj(10, $"[{every}]")
            .BuildClassic(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var dests = Assert.IsType<PdfDictionary>(Resolve(catalog.Elements["/Dests"]));
        Assert.Equal(["/S\uFFFD"], dests.Elements.Keys);
        Assert.Equal("/XYZ", Assert.IsType<PdfName>(Assert.IsType<PdfArray>(Resolve(dests.Elements["/S\uFFFD"])).Elements[1]).Value);
        var probe = Assert.IsType<PdfArray>(Resolve(catalog.Elements["/Probe"])).Elements;
        Assert.Equal("/S\uFFFD", Assert.IsType<PdfName>(probe[0]).Value);
        Assert.Equal("/S\u00e9", Assert.IsType<PdfName>(probe[1]).Value);
        string[] strings = ["S\u00e9", "S\u00e9", "S", "S", "\u001B\u656E\u001Btwo"];
        PdfStringEncoding[] encodings = [PdfStringEncoding.RawEncoding, PdfStringEncoding.RawEncoding, PdfStringEncoding.Unicode,
            PdfStringEncoding.Unicode, PdfStringEncoding.Unicode];
        for (var i = 0; i < strings.Length; i++)
        {
            var s = Assert.IsType<PdfString>(probe[2 + i]);
            Assert.Equal(strings[i], s.Value);
            Assert.Equal(encodings[i], s.Encoding);
        }
        var each = Assert.IsType<PdfArray>(Resolve(catalog.Elements["/Every"])).Elements;
        for (var b = 0x80; b <= 0xFF; b++)
            Assert.Equal($"S{(char)b}", Assert.IsType<PdfString>(each[b - 0x80]).Value);
    }

    /// <summary>A bookmark source (pages 3 and 4, page 1 deleted) with <paramref name="entry"/> on its only
    /// bookmark (title <see cref="Secret"/>) and <paramref name="dests"/> in the catalog; <paramref name="packed"/>: the
    /// bookmark in an object stream.</summary>
    internal static byte[] DesyncSource(string entry, string dests = "", bool packed = false)
    {
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R {dests} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 21 0 R /Count 1 >>");
        var bookmark = $"<< /Title (Chapter {Secret}) /Parent 20 0 R {entry}>>";
        return packed ? raw.Packed(21, bookmark).Build(1) : raw.Obj(21, bookmark).BuildClassic(1);
    }

    /// <summary>PDFsharp
    /// reads '#', a hex digit and a whitespace or delimiter as one byte and goes on with the name, where PDFium ends it; past
    /// a '%' the two read other entries (PDFium a comment). Here PDFium takes the bookmark to page 1 (deleted), PDFsharp to
    /// page 0 (/Dest, a GoTo's /D, a /Dests key /K overridden only here; /S#40 and /S#4 one key here, two there), so no name
    /// or destination rule can tell. An earlier version kept the bookmark, its title included. A source PDFsharp logged such
    /// a byte for (<see cref="UnreliableRead"/>) kept no bookmark, every kept page told kept whole. The source is
    /// read through PDFium's save (<see cref="UnreliableRead.OpenAsPdfiumReads"/>), so the bookmark goes to page 1, and goes.</summary>
    [Theory]
    [InlineData("/Dest [4 0 R /Fit] /X /a#4%/Dest [3 0 R /Fit]\n", "", false)]
    [InlineData("/Dest [4 0 R /Fit] /X /a#4%/Dest [3 0 R /Fit]\n", "", true)]
    [InlineData("/A << /S /GoTo /D [4 0 R /Fit] /X /a#4%/D [3 0 R /Fit]\n>> ", "", false)]
    [InlineData("/Dest /K ", "/Dests << /K [4 0 R /Fit] /Z /x#4%/K [3 0 R /Fit]\n>>", false)]
    [InlineData("/Dest /S@ ", "/Dests << /S#40 [4 0 R /Fit] /S#4 [3 0 R /Fit] >>", false)]
    public async Task ABookmarkOfASourceNotReadAsPdfiumReadsIt_IsNotSaved(string entry, string dests, bool packed)
    {
        var session = new PdfDocumentSession();
        session.AddSource(DesyncSource(entry, dests, packed), 2);
        session.RemoveAt(1);
        var report = new LeftOutContentReport();

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken, report);

        Assert.False(RawPdf.Contains(saved, Secret), "the bookmark PDFium takes to the deleted page is still in the file");
    }

    /// <summary>The same sources with every '#' followed by two hex digits are read alike, and keep
    /// the bookmark to the kept page (nothing told).</summary>
    [Theory]
    [InlineData("/Dest [3 0 R /Fit] /X /a#41 /Y [4 0 R /Fit]\n")]
    [InlineData("/Dest /K ", "/Dests << /K [3 0 R /Fit] /Z /x#40 /S#40 [4 0 R /Fit] /S#20x [4 0 R /Fit] /pa [4 0 R /Fit] >>")]
    public async Task ABookmarkOfASourceReadAlike_IsKept(string entry, string dests = "")
    {
        var session = new PdfDocumentSession();
        session.AddSource(DesyncSource(entry, dests), 2);
        session.RemoveAt(1);
        var report = new LeftOutContentReport();

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken, report);

        Assert.True(RawPdf.Contains(saved, Secret), "the bookmark to the kept page is gone");
        Assert.False(report.MayHoldLeftOutContent);
    }

    /// <summary>PDFsharp logs "Illegal character {char} in hex string." for each byte it takes as a hex digit
    /// and is none (a name escape, or a hex string, where it also takes the closing '&gt;' as one), and a document opened
    /// by <see cref="UnreliableRead.Open"/> while it was logged is flagged, its source index not complete. Every probe
    /// that opens, in the catalog or in an object stream; '#' with two
    /// hex digits, and a hex string of hex digits and spaces, are not.</summary>
    [Theory]
    [InlineData("/Dests << /S#4 [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C0
    [InlineData("/Dests << /S#40 [3 0 R /Fit] /S#4 [4 0 R /Fit] >>", "/Dest /S@ ", true)] // C1
    [InlineData("/Dests << /S#4%x\n[4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C2
    [InlineData("/Dests << /S#4/x [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C3
    [InlineData("/Dests << /S#4{x [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C6
    [InlineData("/Dests << /S#4}x [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C7
    [InlineData("/Dests << /S#4]x [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C8
    [InlineData("/Dests << /S#4>x [4 0 R /Fit] >>", "/Dest /S#4 ", true)] // C9
    [InlineData("/Dests << /S#4 [4 0 R /Fit] >>", "/Dest /S#4 1 ", true)] // C11
    [InlineData("/Dests << /K [4 0 R /Fit] /Z /x#4%/K [3 0 R /Fit]\n>>", "/Dest /K ", true)] // C12
    [InlineData("", "/A << /S /GoTo /D [4 0 R /Fit] /X /a#4%/D [3 0 R /Fit]\n>> ", true)] // C14
    [InlineData("", "/Dest [4 0 R /Fit] /X /a#4%/Dest [3 0 R /Fit]\n", true)] // C15
    [InlineData("/Names << /Dests << /Names [/S#4 [4 0 R /Fit]] >> >>", "/Dest (S#4) ", true)] // C16
    [InlineData("/Names << /Dests << /Names [/S#4%x\n[4 0 R /Fit]] >> >>", "/Dest /S#4 ", true)] // C17
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit]] >> >>", "/Dest /S#4 null ", true)] // C18
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit]] >> >>", "/Dest /S#4%x\n", true)] // C19
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit]] >> >>", "/Dest /S#4/x ", true)] // C20
    [InlineData("/Dests << /S#2 [4 0 R /Fit] >>", "/Dest /S#2 ", true)] // C21
    [InlineData("/Dests << /S#3 [4 0 R /Fit] /S#5 [4 0 R /Fit] /S#6 [4 0 R /Fit] /S#7 [4 0 R /Fit] >>", "/Dest /S#7 ", true)] // C22
    [InlineData("/Dests << /S#4 [4 0 R /Fit] >>", "/Dest (S#4) ", true)] // C26
    [InlineData("/Dests << /S#4%x\n[4 0 R /Fit] >>", "/Dest /S@x ", true)] // C27
    [InlineData("/Names << /Dests << /Names [(S@) [3 0 R /Fit]] >> >>", "/Dest /S#4\r\n", true)] // C28
    [InlineData("/Dests << /S#zz [4 0 R /Fit] >>", "/Dest /S ", true)]
    [InlineData("/Names << /Dests << /Names [<4z44> [4 0 R /Fit]] >> >>", "/Dest (D@) ", true)]
    [InlineData("/Names << /Dests << /Names [<4\n>> [4 0 R /Fit]] >> >>", "/Dest (D@) ", true)]
    [InlineData("/Dests << /S#40 [4 0 R /Fit] /S#20x [4 0 R /Fit] /pa [4 0 R /Fit] /two [4 0 R /Fit] /S#23 [4 0 R /Fit] >>", "/Dest /S#41 ", false)]
    [InlineData("/Names << /Dests << /Names [(S#4) [4 0 R /Fit] <41 42> [4 0 R /Fit] <4142> [4 0 R /Fit]] >> >>", "/Dest (S#4) ", false)]
    public void ASourceWithAByteNotAHexDigitWhereOneIsRead_IsFlagged(string dests, string entry, bool flagged)
    {
        foreach (var packed in new[] { false, true })
        {
            var pdf = DesyncSource(entry, dests, packed);
            using var doc = UnreliableRead.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);
            Assert.Equal(flagged, UnreliableRead.IsFlagged(doc));
            Assert.Equal(flagged, new PageImport.SourceIndex(doc, 0, TestContext.Current.CancellationToken).Incomplete);
        }
    }

    /// <summary>Opens running at once (each with its own scope: an AsyncLocal) flag only the documents whose
    /// open logged; none is missed.</summary>
    [Fact]
    public async Task SourcesOpenedAtOnce_AreFlaggedEachByItsOwnRead()
    {
        var quirky = DesyncSource("/Dest [4 0 R /Fit] /X /a#4%/Dest [3 0 R /Fit]\n");
        var clean = DesyncSource("/Dest [3 0 R /Fit] /X /a#41 /Y [4 0 R /Fit]\n");
        var start = new Barrier(Environment.ProcessorCount);
        var results = await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount).Select(t => Task.Run(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            var wrong = 0;
            for (var i = 0; i < 200; i++)
            {
                var isQuirky = (i + t) % 2 == 0;
                using var doc = UnreliableRead.Open(new MemoryStream(isQuirky ? quirky : clean, writable: false), PdfDocumentOpenMode.Import);
                if (UnreliableRead.IsFlagged(doc) != isQuirky) wrong++;
            }
            return wrong;
        }, TestContext.Current.CancellationToken)));
        Assert.All(results, wrong => Assert.Equal(0, wrong));
    }

    /// <summary>Every operation that leaves pages out opens its source through <see cref="UnreliableRead"/>. A
    /// note page 0 lists, with a GoTo PDFium takes to page 1 and PDFsharp to page 0 (C14). An earlier version told extract, split and
    /// delete kept page 0 whole and rebuilt it from its render in redaction. The source is read through PDFium's
    /// save, so each path does what it does with the note as PDFium reads it (<paramref name="asPdfium"/>, a GoTo to page
    /// 1). The control (read alike, a GoTo to page 0) is its own reading.</summary>
    [Theory]
    [InlineData("/A << /S /GoTo /D [4 0 R /Fit] /X /a#4%/D [3 0 R /Fit]\n>>", "/A << /S /GoTo /D [4 0 R /Fit] >>")]
    [InlineData("/A << /S /GoTo /D [3 0 R /Fit] /X /a#41 >>", "/A << /S /GoTo /D [3 0 R /Fit] >>")]
    public async Task ANoteOfASourceNotReadAsPdfiumReadsIt_IsCutAsPdfiumReadsItOnEveryPath(string action, string asPdfium)
    {
        var expected = await Outcomes(asPdfium);
        Assert.Equal(expected, await Outcomes(action));
        // Neither reading saves page 1's note (alike would pass with a leak in both).
        // Alike could hide a leak in both. The note is page 0's own (kept, its secret with it);
        // page 1's own content is in no output.
        Assert.Equal((false, false, false, true, true, false, false), expected);

        async Task<(bool Extract, bool Split, bool Delete, bool Redacted, bool Saved, bool RedactedPage1, bool SavedPage1)> Outcomes(string a)
        {
            var ct = TestContext.Current.CancellationToken;
            var pdf = new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
                .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [20 0 R] >>")
                .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R >>")
                .Stream(5, "", "BT /Helvetica 12 Tf 20 200 Td (PageOneOwnContent) Tj ET\n")
                .Obj(20, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /Contents (Note {Secret}) {a} >>")
                .BuildClassic(1);
            var pages = new PdfPageService();
            var extractReport = new LeftOutContentReport();
            await pages.ExtractPagesAsync(pdf, [0], ct, extractReport);
            var splitReport = new LeftOutContentReport();
            await pages.SplitEveryAsync(pdf, 1, ct, splitReport);
            var session = new PdfDocumentSession();
            session.AddSource(pdf, 2);
            session.RemoveAt(1);
            var deleteReport = new LeftOutContentReport();
            var deleted = await pages.BuildFromSessionAsync(session, ct, deleteReport);
            var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);
            return (extractReport.MayHoldLeftOutContent, splitReport.MayHoldLeftOutContent, deleteReport.MayHoldLeftOutContent,
                RawPdf.Contains(redacted, Secret), RawPdf.Contains(deleted, Secret),
                RawPdf.Contains(redacted, "PageOneOwnContent"), RawPdf.Contains(deleted, "PageOneOwnContent"));
        }
    }

    /// <summary>A two-page source (page 1 left out) whose object 30 PDFsharp and PDFium read from different
    /// cross-reference entries. <paramref name="note"/>: page 0 lists the note 30 0 R
    /// (PDFium: a note of its own; PDFsharp: a copy of page 1's note, <see cref="Secret"/>); otherwise the only bookmark
    /// (title <see cref="Secret"/>) has /Dest 30 0 R (PDFium: page 1; PDFsharp: page 0). <paramref name="kind"/>: A1 the
    /// newest section has 30 1 obj, an older one 30 0 obj (PDFsharp keys by generation, PDFium by number); A2 the same in
    /// two subsections of one table; C an older classic entry, the newest xref stream packs 30 in an object stream
    /// (PDFsharp keeps the classic one); B and D 30 only in the /XRefStm of a hybrid file (packed; plain), which PDFsharp
    /// never reads.</summary>
    internal static byte[] CrossReferenceSource(string kind, bool note)
    {
        var w = new XrefWriter();
        var rows = new List<(int N, int Off, int Gen)>
        {
            (1, w.Obj(1, note ? "<< /Type /Catalog /Pages 2 0 R >>" : "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R >>"), 0),
            (2, w.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>"), 0),
            (3, w.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300]" + (note ? " /Annots [30 0 R]" : "") + " >>"), 0),
            (4, w.Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300]" + (note ? " /Annots [31 0 R]" : "") + " >>"), 0),
        };
        if (note) rows.Add((31, w.Obj(31, $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /P 4 0 R /Contents (Note {Secret}) >>"), 0));
        else
        {
            rows.Add((20, w.Obj(20, "<< /Type /Outlines /First 21 0 R /Last 21 0 R /Count 1 >>"), 0));
            rows.Add((21, w.Obj(21, $"<< /Title (Chapter {Secret}) /Parent 20 0 R /Dest 30 0 R >>"), 0));
        }
        // sharp: what PDFsharp reads as 30; pdfium: what PDFium reads.
        var sharp = note ? $"<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /P 3 0 R /Contents (Note {Secret}) >>" : "[3 0 R /Fit]";
        var pdfium = note ? "<< /Type /Annot /Subtype /Text /Rect [0 0 20 20] /P 3 0 R /Contents (Kept) >>" : "[4 0 R /Fit]";
        switch (kind)
        {
            case "A1":
            {
                rows.Add((30, w.Obj(30, sharp), 0));
                var older = w.Classic(rows, "/Size 31 /Root 1 0 R");
                var at = w.Obj(30, pdfium, gen: 1);
                w.Classic([(30, at, 1)], $"/Size 31 /Root 1 0 R /Prev {older}", withZero: false);
                break;
            }
            case "A2":
                rows.Add((30, w.Obj(30, sharp), 0));
                rows.Add((30, w.Obj(30, pdfium, gen: 1), 1));
                w.Classic(rows, "/Size 31 /Root 1 0 R");
                break;
            case "C":
            {
                rows.Add((30, w.Obj(30, sharp), 0));
                var older = w.Classic(rows, "/Size 31 /Root 1 0 R");
                var stm = w.ObjStm(40, (30, pdfium));
                w.XrefStream(41, [(30, 2, 40, 0), (40, 1, stm, 0)], $"/Size 42 /Root 1 0 R /Prev {older}", last: true);
                break;
            }
            case "B":
            {
                var stm = w.ObjStm(40, (30, pdfium));
                rows.Add((40, stm, 0));
                var xs = w.XrefStream(41, [(30, 2, 40, 0), (40, 1, stm, 0)], "/Size 42", last: false);
                w.Classic(rows, $"/Size 42 /Root 1 0 R /XRefStm {xs}");
                break;
            }
            case "D":
            {
                var at = w.Obj(30, pdfium);
                var xs = w.XrefStream(41, [(30, 1, at, 0)], "/Size 42", last: false);
                w.Classic(rows, $"/Size 42 /Root 1 0 R /XRefStm {xs}");
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return w.Bytes;
    }

    /// <summary>Writes a file object by object with the cross-reference sections a row needs (classic tables,
    /// one subsection per row, free entries at offset -1; xref streams, W [1 4 2]); <see cref="RawPdf"/> writes one.</summary>
    private sealed class XrefWriter
    {
        private readonly MemoryStream _bytes = new();

        public XrefWriter() => Put("%PDF-1.7\n%âãÏÓ\n");

        public byte[] Bytes => _bytes.ToArray();

        private int Position => (int)_bytes.Position;

        private void Put(string text) => _bytes.Write(System.Text.Encoding.Latin1.GetBytes(text));

        public int Obj(int n, string body, int gen = 0)
        {
            var at = Position;
            Put($"{n} {gen} obj\n{body}\nendobj\n");
            return at;
        }

        private int Stream(int n, string dict, byte[] data)
        {
            var at = Position;
            Put($"{n} 0 obj\n<< {dict} /Length {data.Length} >>\nstream\n");
            _bytes.Write(data);
            Put("\nendstream\nendobj\n");
            return at;
        }

        public int ObjStm(int n, params (int N, string Body)[] objects)
        {
            var header = string.Concat(objects.Select((o, i) => $"{o.N} {objects.Take(i).Sum(p => p.Body.Length + 1)} "));
            var body = string.Concat(objects.Select(o => o.Body + "\n"));
            return Stream(n, $"/Type /ObjStm /N {objects.Length} /First {header.Length}", System.Text.Encoding.Latin1.GetBytes(header + body));
        }

        public int Classic(IEnumerable<(int N, int Off, int Gen)> rows, string trailer, bool withZero = true)
        {
            var at = Position;
            var table = new System.Text.StringBuilder("xref\n");
            if (withZero) table.Append("0 1\n0000000000 65535 f\r\n");
            foreach (var (n, off, gen) in rows)
                table.Append(off < 0 ? $"{n} 1\n0000000000 {gen:00000} f\r\n" : $"{n} 1\n{off:0000000000} {gen:00000} n\r\n");
            Put(table.Append($"trailer\n<< {trailer} >>\nstartxref\n{at}\n%%EOF\n").ToString());
            return at;
        }

        public int XrefStream(int n, IEnumerable<(int N, int Type, int F2, int F3)> rows, string dict, bool last)
        {
            var at = Position;
            var all = rows.Append((n, 1, at, 0)).OrderBy(r => r.Item1).ToList();
            var data = new MemoryStream();
            foreach (var (_, type, f2, f3) in all)
                data.Write([(byte)type, (byte)(f2 >> 24), (byte)(f2 >> 16), (byte)(f2 >> 8), (byte)f2, (byte)(f3 >> 8), (byte)f3]);
            Stream(n, $"/Type /XRef /W [1 4 2] /Index [{string.Join(" ", all.Select(r => $"{r.Item1} 1"))}] {dict}", data.ToArray());
            if (last) Put($"startxref\n{at}\n%%EOF\n");
            return at;
        }
    }

    /// <summary>PDFsharp resolved object 30 from another cross-reference entry than PDFium
    /// (A1, A2: the older generation; C: a classic entry a later xref stream replaces) and logged nothing, so an earlier version kept
    /// page 1's note on page 0, and the bookmark PDFium takes to page 1, on every path (probe: secret saved). Every
    /// operation that leaves pages out now reads PDFium's own save of the source: nothing of page 1 is saved.</summary>
    [Theory]
    [InlineData("A1", false)]
    [InlineData("A1", true)]
    [InlineData("A2", false)]
    [InlineData("A2", true)]
    [InlineData("C", false)]
    [InlineData("C", true)]
    public async Task AnObjectPdfiumReadsFromAnotherCrossReferenceEntry_IsReadAsPdfiumReadsIt(string kind, bool note)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = CrossReferenceSource(kind, note);
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.RemoveAt(1);

        var deleted = await pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport());
        var extracted = await pages.ExtractPagesAsync(pdf, [0], ct);
        var split = await pages.SplitEveryAsync(pdf, 1, ct);
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct);

        Assert.False(RawPdf.Contains(deleted, Secret), "delete");
        Assert.False(RawPdf.Contains(extracted, Secret), "extract");
        Assert.False(RawPdf.Contains(split[0], Secret), "split");
        Assert.False(RawPdf.Contains(redacted, Secret), "redaction");
        if (note) Assert.True(RawPdf.Contains(deleted, "Kept"), "page 0's own note (as PDFium reads it) is gone");
    }

    /// <summary>Object 30 only in the /XRefStm of a hybrid file, which PDFsharp never reads (B packed, D plain:
    /// the reference dangles for it). The PDFium build shipped reads no destination either (probe), so the bookmark is
    /// kept as one with no page, as PDFium shows it; a note list with a reference that dangles fails the operation (as
    /// before) or saves nothing of page 1.</summary>
    [Theory]
    [InlineData("B")]
    [InlineData("D")]
    public async Task AnObjectOnlyInAHybridFilesXRefStm_IsReadAsPdfiumReadsIt(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(CrossReferenceSource(kind, note: false), 2);
        session.RemoveAt(1);
        var saved = await pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport());
        using (var doc = PdfReader.Open(new MemoryStream(saved, writable: false), PdfDocumentOpenMode.Import))
            Assert.Equal([(Secret, -1)], OutlineIO.Read(doc).Select(b => (b.Title[^Secret.Length..], b.PageIndex)));

        var note = CrossReferenceSource(kind, note: true);
        session = new PdfDocumentSession();
        session.AddSource(note, 2);
        session.RemoveAt(1);
        foreach (var run in new Func<Task<byte[]>>[]
                 {
                     () => pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport()),
                     () => pages.ExtractPagesAsync(note, [0], ct),
                     async () => (await pages.SplitEveryAsync(note, 1, ct))[0],
                     () => new PdfRedactionService(_renderer).RedactAsync(note, [(1, new PdfRect(0, 0, 1, 1))], ct: ct),
                 })
        {
            byte[]? output = null;
            if (await Record.ExceptionAsync(async () => output = await run()) is null) Assert.False(RawPdf.Contains(output!, Secret));
        }
    }

    /// <summary>A source read through PDFium's save keeps its bookmarks (re-targeted), the fields
    /// of its kept pages, its page labels and its document info, and the pages picked are the ones kept, in order.</summary>
    [Fact]
    public async Task ASourceReadThroughPdfiumsSave_KeepsItsPagesBookmarksFieldsAndLabels()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 20 0 R /AcroForm << /Fields [30 0 R] >> /PageLabels << /Nums [0 << /S /r >>] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>")
            .Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 400] /Annots [30 0 R] >>")
            .Stream(6, "", "0 0 1 rg 0 0 100 100 re f")
            .Obj(9, "<< /Title (The info title) >>")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 22 0 R /Count 2 >>")
            .Obj(21, "<< /Title (To page one) /Parent 20 0 R /Next 22 0 R /Dest [3 0 R /Fit] >>")
            .Obj(22, "<< /Title (To page three) /Parent 20 0 R /Prev 21 0 R /Dest [5 0 R /Fit] >>")
            .Obj(30, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Ada) /Rect [10 10 150 30] /P 5 0 R >>")
            .Build(1, info: 9);
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        var (count, labels) = await pages.ReadPageCountAndLabelsAsync(pdf, ct);
        session.AddSource(pdf, count);
        session.SetPageLabels(labels);
        session.RemoveAt(1);

        var saved = await pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport());

        using var doc = PdfReader.Open(new MemoryStream(saved, writable: false), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
        Assert.Equal([300.0, 200.0], doc.Pages.Cast<PdfPage>().Select(p => p.Width.Point));
        Assert.Equal([("To page one", 0), ("To page three", 1)], OutlineIO.Read(doc).Select(b => (b.Title, b.PageIndex)));
        Assert.Equal("The info title", doc.Info.Title);
        var widget = Assert.Single(Annots(doc.Pages[1]));
        Assert.Equal("name", widget.Elements.GetString("/T"));
        Assert.Equal("Ada", widget.Elements.GetString("/V"));
        Assert.Equal("/r", Assert.IsType<PdfDictionary>(Resolve(Assert.IsType<PdfArray>(Resolve(Assert.IsType<PdfDictionary>(
            Resolve(doc.Internals.Catalog.Elements["/PageLabels"])).Elements["/Nums"])).Elements[1])).Elements.GetName("/S"));
        await AssertRendersAlike(pdf, saved, "page one");
    }

    /// <summary>Two or three pages, the one at LeftOut drawing <see cref="Secret"/> and Kept
    /// "Kept page", as PDFium reads them (the thumbnails, the redaction render). Read apart by PDFsharp: pageWithKids (r21
    /// review F1: page 0 is a /Page with /Kids, drawing the secret; PDFium shows its kid), pageWithKids2 (both are), wrongParent (page 0 is listed under a node whose /X0 is the secret form, its /Parent has a public one),
    /// mergedCategory (page 0's own /Resources has no /XObject, the root's /X0 is the secret form), lowCountHidden (root
    /// /Count 2, a third leaf PDFium hides draws the secret), highCount (root /Count 3, two leaves), pagesNodeWithoutKids (a
    /// page for PDFium, PDFsharp's flattening fails on it), danglingNodeResources (PDFium climbs past a node's /Resources to
    /// nothing, to the root's; PDFsharp stops there), danglingPageRotate (PDFium climbs past page 0's /Rotate to nothing,
    /// to the root's 90; PDFsharp copies the null). PageWithKidsCount3 (root /Count 3, its
    /// first kid a /Page with /Kids [U V]; PDFium shows U, V and the secret page, PDFsharp's flattening two pages), and
    /// nameEscapeContents (a regular tree; page 0's dictionary is read apart by the lexers, PDFium's page 0 draws
    /// "Kept page", PDFsharp's the secret). Read alike: flat, nested
    /// (inherited the normal way, from the node it is listed under and its /Parent), ownIndirectResources (PDFsharp merges
    /// into a copy of an indirect /Resources, which it drops), procSetAncestor, noParentNothingInherited, and (an empty category added to page 0's own /Resources before PDFsharp merges) mergedCategory.</summary>
    internal static (byte[] Pdf, int LeftOut, int Kept) PageTreeSource(string kind)
    {
        const string font = "/Font << /F1 10 0 R >>";
        const string res = "/Resources << " + font + " >>";
        const string form = "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << " + font + " >>";
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Stream(7, "", $"BT /F1 12 Tf 20 200 Td ({Secret}) Tj ET\n")
            .Stream(11, form, $"BT /F1 12 Tf 20 100 Td ({Secret}) Tj ET\n")
            .Stream(12, form, "BT /F1 12 Tf 20 100 Td (Public form) Tj ET\n")
            .Stream(13, "", "/X0 Do\n")
            .Stream(14, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n/X0 Do\n");
        var (leftOut, kept) = (1, 0);
        switch (kind)
        {
            case "flat":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "nested":
                pdf.Obj(2, "<< /Type /Pages /Kids [8 0 R 9 0 R] /Count 2 /MediaBox [0 0 300 300] >>")
                    .Obj(8, $"<< /Type /Pages /Parent 2 0 R /Kids [3 0 R] /Count 1 {res} /Rotate 90 >>")
                    .Obj(9, "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R] /Count 1 /Resources << /Font << /F1 10 0 R >> /XObject << /X0 11 0 R >> >> >>")
                    .Obj(3, "<< /Type /Page /Parent 8 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 9 0 R /Contents 13 0 R >>");
                break;
            case "ownIndirectResources":
                pdf.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> /XObject << /X0 11 0 R >> >> >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Resources 15 0 R /Contents 14 0 R >>")
                    .Obj(15, "<< " + font + " >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 13 0 R >>");
                break;
            case "procSetAncestor":
                pdf.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /ProcSet [/PDF /Text] >> >>")
                    .Obj(3, $"<< /Type /Page /Parent 2 0 R {res} /Contents 6 0 R >>")
                    .Obj(4, $"<< /Type /Page /Parent 2 0 R {res} /Contents 7 0 R >>");
                break;
            case "noParentNothingInherited":
                pdf.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>")
                    .Obj(3, $"<< /Type /Page /MediaBox [0 0 300 300] {res} /Contents 6 0 R >>")
                    .Obj(4, $"<< /Type /Page /MediaBox [0 0 300 300] {res} /Contents 7 0 R >>");
                break;
            case "pageWithKids":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Kids [5 0 R] /Count 1 /Contents 7 0 R >>")
                    .Obj(5, "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "pageWithKids2":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Kids [5 0 R] /Count 1 /Contents 7 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Kids [8 0 R] /Count 1 /Contents 6 0 R >>")
                    .Obj(5, "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>")
                    .Obj(8, "<< /Type /Page /Parent 4 0 R /Contents 7 0 R >>");
                break;
            case "wrongParent":
                pdf.Obj(2, "<< /Type /Pages /Kids [8 0 R] /Count 2 /MediaBox [0 0 300 300] >>")
                    .Obj(8, "<< /Type /Pages /Parent 2 0 R /Kids [3 0 R 4 0 R] /Count 2 /Resources << /Font << /F1 10 0 R >> /XObject << /X0 11 0 R >> >> >>")
                    .Obj(9, "<< /Type /Pages /Parent 2 0 R /Kids [] /Count 0 /Resources << /Font << /F1 10 0 R >> /XObject << /X0 12 0 R >> >> >>")
                    .Obj(3, "<< /Type /Page /Parent 9 0 R /Contents 13 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 8 0 R /Contents 13 0 R >>");
                break;
            case "mergedCategory":
                pdf.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> /XObject << /X0 11 0 R >> >> >>")
                    .Obj(3, $"<< /Type /Page /Parent 2 0 R {res} /Contents 14 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 13 0 R >>");
                break;
            case "lowCountHidden":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
                    .Obj(5, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "pagesNodeWithoutKids":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Pages /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "danglingNodeResources":
                pdf.Obj(2, $"<< /Type /Pages /Kids [8 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(8, "<< /Type /Pages /Parent 2 0 R /Kids [3 0 R 4 0 R] /Count 2 /Resources 99 0 R >>")
                    .Obj(3, "<< /Type /Page /Parent 8 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 8 0 R /Contents 7 0 R >>");
                break;
            case "danglingPageRotate":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} /Rotate 90 >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Rotate 99 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "highCount":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 3 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            case "pageWithKidsCount3":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 3 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Kids [5 0 R 8 0 R] /Count 2 /Contents 6 0 R >>")
                    .Obj(5, "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>")
                    .Obj(8, "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                leftOut = 2;
                break;
            case "nameEscapeContents":
                pdf.Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] {res} >>")
                    .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R /X /a#4%/Contents 7 0 R\n>>")
                    .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return (pdf.BuildClassic(1), leftOut, kept);
    }

    /// <summary>Before, the secret page (or the node drawing it, or its form) was saved on delete, extract, split
    /// and redaction, or the operation failed with an index out of range. Now every
    /// path refuses it.</summary>
    [Theory]
    [InlineData("pageWithKids")]
    [InlineData("pageWithKids2")]
    [InlineData("wrongParent")]
    [InlineData("lowCountHidden")]
    [InlineData("highCount")]
    [InlineData("pagesNodeWithoutKids")]
    [InlineData("danglingNodeResources")]
    [InlineData("danglingPageRotate")]
    [InlineData("pageWithKidsCount3")] // delete+save went through the in-place build, the secret page saved
    public async Task APageTreePdfiumAndPdfsharpReadApart_IsRefusedOnEveryPath(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, leftOut, kept) = PageTreeSource(kind);
        var pages = new PdfPageService();
        var (count, _) = await pages.ReadPageCountAndLabelsAsync(pdf, ct); // as the app registers it
        var session = new PdfDocumentSession();
        session.AddSource(pdf, count);
        session.RemoveAt(leftOut);

        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport()));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.BuildPagesAsync(session, [kept], ct, new LeftOutContentReport()));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.ExtractPagesAsync(pdf, [kept], ct));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.SplitEveryAsync(pdf, 1, ct));
        Task Redact() => new PdfRedactionService(_renderer).RedactAsync(pdf, [(leftOut, new PdfRect(0, 0, 1, 1))], ct: ct);
        if (kind == "pagesNodeWithoutKids") await Assert.ThrowsAnyAsync<Exception>(Redact); // PDFium can't load that page to render it
        else await Assert.ThrowsAsync<IrregularPageTreeException>(Redact);
    }

    /// <summary>Page trees PDFsharp and PDFium read alike are cut as before on every path.</summary>
    [Theory]
    [InlineData("flat")]
    [InlineData("nested")]
    [InlineData("ownIndirectResources")]
    [InlineData("procSetAncestor")]
    [InlineData("noParentNothingInherited")]
    [InlineData("mergedCategory")] // refused before (an ancestor's /XObject merged into page 0's own /Resources)
    public async Task ARegularPageTree_IsCutOnEveryPath(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, leftOut, kept) = PageTreeSource(kind);
        var pages = new PdfPageService();
        var (count, _) = await pages.ReadPageCountAndLabelsAsync(pdf, ct);
        Assert.Equal(2, count);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, count);
        session.RemoveAt(leftOut);

        var outputs = new Dictionary<string, byte[]>
        {
            ["delete"] = await pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport()),
            ["duplicate"] = await pages.BuildPagesAsync(session, [0], ct, new LeftOutContentReport()),
            ["extract"] = await pages.ExtractPagesAsync(pdf, [kept], ct),
            ["split"] = (await pages.SplitEveryAsync(pdf, 1, ct))[kept],
            ["redaction"] = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(leftOut, new PdfRect(0, 0, 1, 1))], ct: ct),
        };
        foreach (var (path, output) in outputs)
        {
            Assert.False(RawPdf.Contains(output, Secret), path);
            Assert.True(RawPdf.Contains(output, "Kept page"), path);
        }
        await AssertRendersAlike(pdf, outputs["extract"], kind, kept);
    }

    /// <summary>A /Kids cycle made PDFsharp's flattening recurse until the stack overflowed, which ended the
    /// process when the document was read. It is refused when PDFsharp has read it.</summary>
    [Fact]
    public async Task AKidsCycle_IsRefusedWhenTheDocumentIsRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R >>")
            .Obj(8, "<< /Type /Pages /Parent 2 0 R /Kids [2 0 R] /Count 1 >>")
            .BuildClassic(1);
        var pages = new PdfPageService();
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.GetPageGeometryAsync(pdf, ct)); // flattens it
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.ReadPageCountAndLabelsAsync(pdf, ct));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => pages.ExtractPagesAsync(pdf, [0], ct));
    }

    /// <summary>A build whose source reads as more or fewer pages than it was registered with (the pages the
    /// user was shown) is refused.</summary>
    [Fact]
    public async Task ASourceReadWithAnotherPageCountThanTheUserWasShown_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new PdfDocumentSession();
        session.AddSource(PageTreeSource("flat").Pdf, 3);
        session.RemoveAt(2);
        session.RemoveAt(1); // not every page: no in-place build
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => new PdfPageService().BuildFromSessionAsync(session, ct, new LeftOutContentReport()));
        // As many pages kept as the file holds, but not every page shown: no in-place build either.
        session = new PdfDocumentSession();
        session.AddSource(PageTreeSource("flat").Pdf, 3);
        session.RemoveAt(2);
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => new PdfPageService().BuildFromSessionAsync(session, ct, new LeftOutContentReport()));
    }

    /// <summary>When PDFium's save of a source fails, the file is read as it is, flagged (every
    /// kept page told, redaction rebuilding them from their render), and its page tree is still checked.</summary>
    [Fact]
    public async Task WhenPdfiumCannotSaveTheSource_ItIsReadAsItIsFlaggedAndItsPageTreeChecked()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = TwoPages("none");
        using (var control = UnreliableRead.OpenAsPdfiumReads(pdf, PdfDocumentOpenMode.Import))
            Assert.False(UnreliableRead.IsFlagged(control));
        var controlReport = new LeftOutContentReport();
        await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, controlReport);
        Assert.False(controlReport.MayHoldLeftOutContent);

        UnreliableRead.PdfiumSaveFailsForTests.Value = true; // this flow only
        using (var doc = UnreliableRead.OpenAsPdfiumReads(pdf, PdfDocumentOpenMode.Import))
            Assert.True(UnreliableRead.IsFlagged(doc));
        var report = new LeftOutContentReport();
        var extracted = await new PdfPageService().ExtractPagesAsync(pdf, [0], ct, report);
        Assert.True(report.MayHoldLeftOutContent);
        Assert.False(RawPdf.Contains(extracted, Secret));
        var images = new HashSet<int>();
        var redacted = await new PdfRedactionService(_renderer).RedactAsync(pdf, [(1, new PdfRect(0, 0, 1, 1))], ct: ct, imagePages: images);
        Assert.Contains(0, images); // the kept page rebuilt from its render
        Assert.False(RawPdf.Contains(redacted, Secret));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => new PdfPageService().ExtractPagesAsync(PageTreeSource("pageWithKids").Pdf, [0], ct));
        // PDFium opened the file and counted its pages, only its save failed: that count is
        // still checked (root /Count 2, a third page PDFium hides would go into a part of its own).
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => new PdfPageService().SplitEveryAsync(PageTreeSource("lowCountHidden").Pdf, 1, ct));
    }

    /// <summary>A build that keeps every page of one source (rotated, reordered, cropped) was
    /// made in place on the file as PDFsharp reads it (no lexer flag, no PDFium save, no page-tree check), and extract and
    /// split cut that build: the content of a page left out came back (probe). It is now
    /// made on what the cut paths read; a source that can't be read so is refused.</summary>
    [Theory]
    [InlineData("wrongParent", true)]
    [InlineData("pageWithKids", true)]
    [InlineData("pageWithKidsCount3", true)]
    [InlineData("mergedCategory", false)]
    [InlineData("nameEscapeContents", false)]
    [InlineData("xrefA1", false)]
    [InlineData("xrefC", false)]
    public async Task ABuildOfEveryPageThatIsCutAfterwards_SavesNothingOfAPageLeftOut(string kind, bool refused)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, leftOut, kept) = kind.StartsWith("xref", StringComparison.Ordinal)
            ? (CrossReferenceSource(kind[4..], note: true), 1, 0)
            : PageTreeSource(kind);
        var pages = new PdfPageService();
        var (count, _) = await pages.ReadPageCountAndLabelsAsync(pdf, ct);
        PdfDocumentSession Session(Action<PdfDocumentSession> edit)
        {
            var session = new PdfDocumentSession();
            session.AddSource(pdf, count);
            edit(session);
            return session;
        }
        var rotated = Session(s => s.Rotate(kept, PageRotation.Clockwise90));
        var reordered = Session(s => s.Move(count - 1, 0));
        var keptThere = reordered.Pages.ToList().FindIndex(p => p.SourcePageIndex == kept);
        var runs = new Dictionary<string, Func<Task<byte[]>>>
        {
            ["rotate+extract"] = async () => await pages.ExtractPagesAsync(await pages.BuildFromSessionAsync(rotated, ct, new LeftOutContentReport()), [kept], ct),
            ["rotate+split"] = async () => (await pages.SplitEveryAsync(await pages.BuildFromSessionAsync(rotated, ct, new LeftOutContentReport()), 1, ct))[kept],
            ["reorder+extract"] = async () => await pages.ExtractPagesAsync(await pages.BuildFromSessionAsync(reordered, ct, new LeftOutContentReport()), [keptThere], ct),
        };
        foreach (var (path, run) in runs)
        {
            if (refused)
            {
                await Assert.ThrowsAsync<IrregularPageTreeException>(run);
                continue;
            }
            var output = await run();
            Assert.False(RawPdf.Contains(output, Secret), path);
            if (path == "reorder+extract") await AssertRendersAlike(pdf, output, kind, kept);
        }
        Assert.NotEqual(leftOut, kept);
    }

    /// <summary>An edit of a source (attachment, outline, annotation, watermark, comment, link,
    /// field, text) opened it raw in Modify mode, and PDFsharp's flattening wrote its own reading of the page tree (the
    /// secret form, the secret content) onto the page kept as that page's own entries, in a regular tree every later check
    /// passed: "edit, delete the secret page, save" saved the secret. The edit is now made
    /// on the source as PDFium reads it (what the thumbnails showed), or refused, nothing edited.</summary>
    [Theory]
    [MemberData(nameof(SourceEdits))]
    public async Task AnEditOfASource_IsMadeOnThePagesShown_OrRefused(string kind, bool refused, string edit)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, leftOut, kept) = kind.StartsWith("xref", StringComparison.Ordinal)
            ? (CrossReferenceSource(kind[4..], note: true), 1, 0)
            : PageTreeSource(kind);
        var run = SourceEdit(edit, pdf, kept, ct);
        if (refused)
        {
            await Assert.ThrowsAsync<IrregularPageTreeException>(run);
            return;
        }
        var edited = await run();
        if (edit is "attach" or "bookmark") await AssertRendersAlike(pdf, edited, $"{kind}, {edit}", kept, kept); // as shown

        var pages = new PdfPageService();
        var (count, _) = await pages.ReadPageCountAndLabelsAsync(pdf, ct);
        PdfDocumentSession Session()
        {
            var session = new PdfDocumentSession();
            session.UpdateSource(session.AddSource(pdf, count), edited);
            return session;
        }
        var deleted = Session();
        deleted.RemoveAt(leftOut);
        var outputs = new Dictionary<string, byte[]>
        {
            ["delete+save"] = await pages.BuildFromSessionAsync(deleted, ct, new LeftOutContentReport()),
            ["delete+recovery"] = await pages.BuildFromSessionAsync(deleted.CopyCurrent(), ct, new LeftOutContentReport()),
            ["extract"] = await pages.ExtractPagesAsync(await pages.BuildFromSessionAsync(Session(), ct, new LeftOutContentReport()), [kept], ct),
            ["split"] = (await pages.SplitEveryAsync(await pages.BuildFromSessionAsync(Session(), ct, new LeftOutContentReport()), 1, ct))[kept],
        };
        foreach (var (path, output) in outputs) Assert.False(RawPdf.Contains(output, Secret), $"{kind}, {edit}, {path}");
    }

    /// <summary>A source PDFsharp reads with another page count than PDFium (the root /Pages object from
    /// different cross-reference entries: PDFsharp the older 2 0 obj, two pages; PDFium the newest 2 1 obj, three) is
    /// registered with PDFsharp's count; PDFium's copy of it is regular, so the edit is refused on the count.</summary>
    [Fact]
    public async Task AnEditOfASourceReadWithAnotherPageCount_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = new XrefWriter();
        var rows = new List<(int N, int Off, int Gen)>
        {
            (1, w.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>"), 0),
            (2, w.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>"), 0),
            (3, w.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>"), 0),
            (4, w.Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>"), 0),
            (5, w.Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>"), 0),
        };
        var older = w.Classic(rows, "/Size 6 /Root 1 0 R");
        var at = w.Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>", gen: 1);
        w.Classic([(2, at, 1)], $"/Size 6 /Root 1 0 R /Prev {older}", withZero: false);
        var pdf = w.Bytes;
        Assert.Equal(2, (await new PdfPageService().ReadPageCountAndLabelsAsync(pdf, ct)).PageCount); // the pages shown
        Assert.Equal(3, PdfiumRenderer.SaveWithPageCount(pdf)!.Value.PageCount);
        Assert.NotNull(UnreliableRead.CheckedPdfiumCopy(pdf, ct)); // PDFium's copy alone reads alike

        foreach (var edit in SourceEditNames)
            await Assert.ThrowsAsync<IrregularPageTreeException>(SourceEdit(edit, pdf, 0, ct));
    }

    /// <summary>An object edit (listed on the page shown) is made on the source as PDFium reads it, or refused as
    /// irregular (not reported as an unreadable document).</summary>
    [Theory]
    [InlineData("regular", false)]
    [InlineData("wrongParent", true)]
    public async Task AnObjectEdit_IsMadeOnThePagesShown_OrRefused(string kind, bool refused)
    {
        var ct = TestContext.Current.CancellationToken;
        var (pdf, _, kept) = kind == "regular" ? (FormOnPageZero(), 1, 0) : PageTreeSource(kind);
        var service = new PdfObjectEditService(_renderer);
        var listed = await service.ListObjectsAsync(pdf, kept, ct);
        var target = listed.Objects.First(o => (o.Edits & PdfObjectEdits.Transform) != 0);
        var moved = target.Matrix with { E = target.Matrix.E + 10 };
        if (refused)
        {
            await Assert.ThrowsAsync<IrregularPageTreeException>(() => service.SetMatrixAsync(pdf, target.Ref(kept), moved, ct));
            return;
        }
        var result = await service.SetMatrixAsync(pdf, target.Ref(kept), moved, ct);
        Assert.True(result.Succeeded, result.Detail);
        Assert.Contains((await service.ListObjectsAsync(result.Pdf!, kept, ct)).Objects, o => Math.Abs(o.Matrix.E - moved.E) < 0.01);
    }

    /// <summary>Page 0 draws a (public) form, page 1 the secret; read alike.</summary>
    private static byte[] FormOnPageZero() => new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        .Stream(7, "", $"BT /F1 12 Tf 20 200 Td ({Secret}) Tj ET\n")
        .Stream(12, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>", "BT /F1 12 Tf 20 100 Td (Public form) Tj ET\n")
        .Stream(13, "", "/X0 Do\n")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 13 0 R /Resources << /Font << /F1 10 0 R >> /XObject << /X0 12 0 R >> >> >>")
        .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>")
        .BuildClassic(1);

    public static TheoryData<string, bool, string> SourceEdits()
    {
        var data = new TheoryData<string, bool, string>();
        (string Kind, bool Refused)[] kinds =
        [
            ("flat", false), ("nested", false), ("nameEscapeContents", false), ("xrefA1", false), ("xrefC", false),
            ("wrongParent", true), ("pageWithKidsCount3", true),
            ("mergedCategory", true), // strict: PDFsharp's flattening merges the root's /XObject into page 0's own /Resources
        ];
        foreach (var (kind, refused) in kinds)
            foreach (var edit in SourceEditNames)
                data.Add(kind, refused, edit);
        return data;
    }

    private static readonly string[] SourceEditNames =
        ["attach", "bookmark", "annotate", "watermark", "comment", "link", "field", "text"];

    private static readonly PdfRect EditBox = new(0.05, 0.05, 0.2, 0.1);

    private static Func<Task<byte[]>> SourceEdit(string edit, byte[] pdf, int page, CancellationToken ct) => edit switch
    {
        "attach" => () => new PdfAttachmentService().AddAsync(pdf, "a.txt", Encoding.ASCII.GetBytes("attached"), ct: ct),
        "bookmark" => () => new PdfNavigationService().WriteOutlineAsync(pdf, [new PdfBookmark("B", page, [])], ct),
        "annotate" => () => new PdfAnnotationService().AddRectangleAsync(pdf, page, EditBox, ct: ct),
        "watermark" => () => new PdfAnnotationService().AddTextWatermarkAsync(pdf, "W", ct: ct),
        "comment" => () => new PdfCommentService().AddCommentAsync(pdf, page, EditBox, "c", "me", ct),
        "link" => () => new PdfNavigationService().AddLinkAsync(pdf, page, EditBox, null, "https://example.org", ct),
        "field" => () => new PdfFormService(new PdfiumRenderer()).AddFieldAsync(pdf, page, EditBox, PdfFormFieldType.Text, "f", null, ct),
        "text" => () =>
        {
            PdfSharp.Fonts.GlobalFontSettings.FontResolver ??= new BundledFontResolver(); // as the app sets it
            return new PdfTextEditService().ReplaceWordAsync(pdf, page, new PdfRect(0.06, 0.29, 0.3, 0.34), "Other", 12, ct);
        },
        _ => throw new ArgumentOutOfRangeException(nameof(edit)),
    };

    /// <summary>An edit of a regular source still does what it did, and keeps the file's PDF version
    /// (PDFium writes a 2.0 file as "%PDF-1.0"; the edit is made on its save).</summary>
    [Theory]
    [MemberData(nameof(EditNames))]
    public async Task AnEditOfARegularSource_IsMade_AndKeepsItsVersion(string edit)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf20(PageTreeSource("flat").Pdf);
        Assert.Equal(20, PdfSecurityService.HeaderVersion(pdf));

        var edited = await SourceEdit(edit, pdf, 0, ct)();

        Assert.Equal(20, PdfSecurityService.HeaderVersion(edited));
        switch (edit)
        {
            case "attach": Assert.Equal("a.txt", Assert.Single(await new PdfAttachmentService().ListAsync(edited, ct)).Key); break;
            case "bookmark":
                var bookmark = Assert.Single(await new PdfNavigationService().ReadOutlineAsync(edited, ct));
                Assert.Equal(("B", 0), (bookmark.Title, bookmark.PageIndex));
                break;
            case "annotate": Assert.Single(await new PdfAnnotationService().ReadPlacedAsync(edited, 0, ct)); break;
            case "watermark": Assert.Equal("W", (await new PdfAnnotationService().ReadWatermarkAsync(edited, ct))?.Text); break;
            case "comment": Assert.Equal("c", Assert.Single(await new PdfCommentService().ReadCommentsAsync(edited, ct)).Text); break;
            case "link": Assert.Equal("https://example.org", Assert.Single(await new PdfNavigationService().ReadLinksAsync(edited, ct)).Uri); break;
            case "field": Assert.Equal("f", Assert.Single(await new PdfFormService(new PdfiumRenderer()).ReadFieldsAsync(edited, ct)).Name); break;
            case "text": Assert.NotEmpty(await new PdfTextExtractor().SearchAsync(edited, "Other", ct: ct)); break;
        }
    }

    public static TheoryData<string> EditNames() => new(SourceEditNames);

    /// <summary>The in-place build saves PDFium's copy, which writes a 2.0 header as
    /// "%PDF-1.0"; the source's version is kept.</summary>
    [Fact]
    public async Task AnInPlaceBuildOfAPdf20Source_KeepsItsVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf20(new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R /Lang (it-IT) >>")
            .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
            .BuildClassic(1));
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.Rotate(0, PageRotation.Clockwise90);

        var built = await new PdfPageService().BuildFromSessionAsync(session, ct, new LeftOutContentReport());

        Assert.Equal(20, PdfSecurityService.HeaderVersion(built));
        using var doc = PdfReader.Open(new MemoryStream(built), PdfDocumentOpenMode.Import);
        Assert.Equal("it-IT", doc.Internals.Catalog.Elements.GetString("/Lang")); // built in place (page import drops /Lang)
        Assert.Equal(90, doc.Pages[0].Rotate);
    }

    /// <summary><paramref name="pdf"/> (written "%PDF-1.7") as a PDF 2.0 file.</summary>
    private static byte[] Pdf20(byte[] pdf)
    {
        var copy = (byte[])pdf.Clone();
        Assert.True(copy.AsSpan(0, 8).SequenceEqual("%PDF-1.7"u8));
        "%PDF-2.0"u8.CopyTo(copy);
        return copy;
    }

    /// <summary>A source with two annotations of <paramref name="annot"/> kind on
    /// page 0 (Alpha, Beta). nameEscape: page 0's /Annots is read apart by the lexers (PDFium lists Alpha and Beta,
    /// PDFsharp, past "/X /a#4%", only Beta); regular: read alike.</summary>
    internal static byte[] AnnotatedSource(string kind, string annot)
    {
        string Annot(string name, string rect) => annot switch
        {
            "comment" => $"<< /Type /Annot /Subtype /Text /Rect [{rect}] /Contents ({name}) /P 3 0 R >>",
            "link" => $"<< /Type /Annot /Subtype /Link /Rect [{rect}] /A << /S /URI /URI (https://{name}.example) >> /P 3 0 R >>",
            "field" => $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /V ({name}) /Rect [{rect}] /P 3 0 R >>",
            _ => throw new ArgumentOutOfRangeException(nameof(annot)),
        };
        var annots = kind switch
        {
            "nameEscape" => "/Annots [20 0 R 21 0 R] /X /a#4%/Annots [21 0 R]\n",
            "regular" => "/Annots [20 0 R 21 0 R]",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R" + (annot == "field" ? " /AcroForm << /Fields [20 0 R 21 0 R] >>" : "") + " >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >> >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Contents 6 0 R {annots}>>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>")
            .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Stream(6, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n")
            .Obj(20, Annot("Alpha", "20 20 120 40"))
            .Obj(21, Annot("Beta", "20 60 120 80"))
            .BuildClassic(1);
    }

    /// <summary>The items <paramref name="annot"/>'s panel lists for page 0 of <paramref name="pdf"/> (index, name) and
    /// the deletion of one by its index, as the app makes them.</summary>
    private async Task<IReadOnlyList<(int Index, string Name)>> ListedAsync(string annot, byte[] pdf, CancellationToken ct) => annot switch
    {
        "comment" => (await new PdfCommentService().ReadCommentsAsync(pdf, ct)).Where(c => c.PageIndex == 0).Select(c => (c.AnnotIndex, c.Text ?? "")).ToList(),
        "link" => (await new PdfNavigationService().ReadLinksAsync(pdf, ct)).Where(l => l.PageIndex == 0).Select(l => (l.AnnotIndex, l.Uri ?? "")).ToList(),
        _ => (await new PdfFormService(_renderer).ReadAllWidgetsAsync(pdf, ct))[0].Select(w => (w.AnnotIndex, w.Name)).ToList(),
    };

    private Task<byte[]> DeleteListedAsync(string annot, byte[] pdf, int index, CancellationToken ct) => annot switch
    {
        "comment" => new PdfCommentService().DeleteAsync(pdf, 0, index, ct),
        "link" => new PdfNavigationService().DeleteLinkAsync(pdf, 0, index, ct),
        _ => new PdfFormService(_renderer).DeleteWidgetsAsync(pdf, 0, [index], ct),
    };

    /// <summary>A panel listed comments, links and fields from PDFsharp's raw read
    /// while an edit by index (delete, move, set text, properties) is made on PDFium's checked copy. On a source
    /// the two read apart, deleting listed item k removed another item, and the one listed stayed. The panels now list
    /// from the bytes the edit opens (UnreliableRead.ForListing): what PDFium shows, and deleting listed item k removes it
    /// and nothing else.</summary>
    [Theory]
    [InlineData("nameEscape", "comment")]
    [InlineData("nameEscape", "link")]
    [InlineData("nameEscape", "field")]
    [InlineData("regular", "comment")]
    [InlineData("regular", "link")]
    [InlineData("regular", "field")]
    public async Task DeletingAListedItem_RemovesThatItem(string kind, string annot)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = AnnotatedSource(kind, annot);
        var listed = await ListedAsync(annot, pdf, ct);
        Assert.Equal(2, listed.Count); // PDFium's reading, both shown
        Assert.Contains(listed, i => i.Name.Contains("Alpha", StringComparison.Ordinal));
        foreach (var item in listed)
        {
            var after = await DeleteListedAsync(annot, pdf, item.Index, ct);
            var left = (await ListedAsync(annot, after, ct)).Select(i => i.Name).Order().ToList();
            Assert.Equal(listed.Where(i => i != item).Select(i => i.Name).Order().ToList(), left);
        }
    }

    /// <summary>On the cross-reference sources (r21) the note listed is the note PDFium reads, the one an edit by
    /// its index changes (PDFsharp's raw read lists an older object, <see cref="Secret"/>).</summary>
    [Theory]
    [InlineData("A1")]
    [InlineData("C")]
    public async Task ACommentListed_IsTheCommentPdfiumReads(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = CrossReferenceSource(kind, note: true);
        var comments = new PdfCommentService();
        var listed = Assert.Single(await comments.ReadCommentsAsync(pdf, ct), c => c.PageIndex == 0);
        Assert.Equal("Kept", listed.Text);
        var edited = await comments.SetTextAsync(pdf, 0, listed.AnnotIndex, "Edited", ct);
        Assert.Equal("Edited", Assert.Single(await comments.ReadCommentsAsync(edited, ct), c => c.PageIndex == 0).Text);
    }

    /// <summary>What a panel lists from is a function of the bytes (PDFium's save is the same each time), so the
    /// list and a later edit read the same objects.</summary>
    [Fact]
    public void TheCopyListedFrom_IsTheCopyEdited()
    {
        var pdf = AnnotatedSource("nameEscape", "comment");
        var first = UnreliableRead.ForListing(pdf);
        Assert.NotSame(pdf, first);
        // Byte for byte but the trailer's /ID, which PDFium makes anew on each save (no object refers to it).
        static string WithoutId(byte[] b) => Regex.Replace(Encoding.Latin1.GetString(b), @"/ID\s*\[\s*<[0-9A-Fa-f]*>\s*<[0-9A-Fa-f]*>\s*\]", "/ID []");
        Assert.Equal(WithoutId(first), WithoutId(UnreliableRead.ForListing(pdf)));
        Assert.Equal(WithoutId(first), WithoutId(UnreliableRead.CheckedPdfiumCopy(pdf)!));
    }

    /// <summary>A form reset or data import over a merged document opened each source for an edit
    /// before looking for a form, so a source with no fields whose page tree can't be edited refused it for all. Without
    /// a form it is left as it is; with one it is still refused.</summary>
    [Fact]
    public async Task AFormResetOrFill_LeavesAnIrregularSourceWithoutAForm_AndRefusesOneWithAForm()
    {
        var ct = TestContext.Current.CancellationToken;
        var forms = new PdfFormService(_renderer);
        var (plain, _, _) = PageTreeSource("mergedCategory");
        Assert.Same(plain, (await forms.ResetAndCalculateAsync(plain, null, ct)).Pdf);
        Assert.Same(plain, (await forms.FillAndCalculateAsync(plain, new Dictionary<string, string> { ["name"] = "x" }, ct)).Pdf);

        // mergedCategory with a form (an empty /Fields: the fill finds no field, but the source has a form to edit).
        var withForm = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>")
            .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Stream(11, "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> >>", $"BT /F1 12 Tf 20 100 Td ({Secret}) Tj ET\n")
            .Stream(13, "", "/X0 Do\n")
            .Stream(14, "", "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET\n/X0 Do\n")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 10 0 R >> /XObject << /X0 11 0 R >> >> >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 10 0 R >> >> /Contents 14 0 R >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R /Contents 13 0 R >>")
            .BuildClassic(1);
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => forms.ResetAndCalculateAsync(withForm, null, ct));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => forms.FillAndCalculateAsync(withForm, new Dictionary<string, string> { ["name"] = "x" }, ct));
    }

    /// <summary>An architecture check. A PDFsharp Modify open flattens the page tree inside
    /// PdfReader.Open; a source edit must open through UnreliableRead.OpenForEdit. Every Modify open in src is
    /// one of these, by file and count; a new one breaks this test until it is classified.</summary>
    [Fact]
    public void EveryModifyOpenInSrc_IsAnAllowedOne()
    {
        var allowed = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Hisui.Pdf.Core/Services/PageGeometry.cs"] = 1, // read only, discarded
            ["Hisui.Pdf.Core/Services/PdfNavigationService.cs"] = 1, // read only (outline, links), of ForListing's bytes
            ["Hisui.Pdf.Core/Services/UnreliableRead.cs"] = 1, // OpenForEdit, on the checked copy
            ["Hisui.Pdf.Core/Services/PdfPageService.cs"] = 1, // in-place build, on the checked copy
            // Build output only (never a session source; no UpdateSource consumer):
            ["Hisui.Pdf.Core/Services/PdfConformanceService.cs"] = 2,
            ["Hisui.Pdf.Core/Services/PdfMetadataService.cs"] = 1,
            ["Hisui.Pdf.Core/Services/PdfOcrService.cs"] = 1,
            ["Hisui.Pdf.Core/Services/PdfOptimizer.cs"] = 1,
            ["Hisui.Pdf.Core/Services/PdfSanitizer.cs"] = 1,
            ["Hisui.Pdf.Core/Services/PdfSecurityService.cs"] = 3,
            ["Hisui.Pdf.Core/Services/PdfSignatureService.cs"] = 1,
        };
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Hisui.Pdf.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var src = Path.Combine(dir.FullName, "src");
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal)) continue;
            var count = Regex.Matches(File.ReadAllText(file), @"PdfDocumentOpenMode\s*\.\s*Modify\b").Count;
            if (count > 0) found[rel] = count;
        }
        Assert.Equal(allowed.OrderBy(p => p.Key).ToList(), found.OrderBy(p => p.Key).ToList());
    }

    /// <summary>The Modify count above sees only the literal, but PdfReader.Open
    /// with no mode opens for Modify, and a mode in a variable, a parameter, a cast or default(...) hides which one. Every
    /// PdfReader.Open, UnreliableRead.Open and UnreliableRead.OpenAsPdfiumReads in src names its mode literally (Import or
    /// Modify); no method or variable outside UnreliableRead.cs holds a PdfDocumentOpenMode; no cast, default or alias of
    /// it. UnreliableRead.cs passes its callers' literal on: exactly <see cref="UnreliableModeHops"/> such opens there.</summary>
    [Fact]
    public void EveryPdfsharpOpenInSrc_NamesItsModeLiterally()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Hisui.Pdf.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var src = Path.Combine(dir.FullName, "src");
        var bad = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal)) continue;
            bad.AddRange(ModeProblems(rel, File.ReadAllText(file)));
        }
        Assert.Empty(bad);

        // The check itself: each of these must be caught, the last two not.
        string[] caught =
        [
            "var d = PdfReader.Open(stream);",
            "var d = PdfReader.Open(path, password);",
            "var d = PdfReader.Open(s, default(PdfDocumentOpenMode));",
            "var d = PdfReader.Open(s, default);",
            "var d = PdfReader.Open(s, mode);",
            "var d = PdfReader.Open(s, (PdfDocumentOpenMode)0);",
            "static PdfDocument Open(byte[] b, PdfDocumentOpenMode mode) => null;",
            "using M = PdfSharp.Pdf.IO.PdfDocumentOpenMode;",
            "var d = UnreliableRead.Open(s, mode);",
            "var d = UnreliableRead.OpenAsPdfiumReads(b, m, ct);",
        ];
        foreach (var code in caught) Assert.NotEmpty(ModeProblems("x.cs", code));
        // A literal in a comment or a string is not a mode; a static import, an
        // alias or an instance of PdfReader, or Open as a method group, hides the call.
        string[] hidden =
        [
            "var d = PdfReader.Open(s /* PdfDocumentOpenMode.Import */);",
            "var d = PdfReader.Open(s, F(\"PdfDocumentOpenMode.Modify\"));",
            "var d = PdfReader.Open(s, F(@\"PdfDocumentOpenMode.Modify\"\"\"));",
            "var d = PdfReader.Open(s, F($\"{x}PdfDocumentOpenMode.Modify\"));",
            "var d = PdfReader.Open(s, F(\"\"\"\n PdfDocumentOpenMode.Modify \"\"\"));",
            "var d = PdfReader.Open(s, F('\"', \"PdfDocumentOpenMode.Import\"));",
            "var t = $\"{PdfReader.Open(s)}\";",
            "var t = $$\"\"\"{{PdfReader.Open(s)}}\"\"\";",
            "using static PdfSharp.Pdf.IO.PdfReader;",
            "using R = PdfSharp.Pdf.IO.PdfReader;",
            "using R = global::PdfSharp.Pdf.IO.PdfReader ;",
            "var r = new PdfReader(s);",
            "PdfReader r = Make();",
            "Func<Stream, PdfDocument> f = PdfReader.Open;",
            "Func<Stream, PdfDocument> f = UnreliableRead.Open;",
            "var t = typeof(PdfSharp.Pdf.IO.PdfReader);",
            // A literal nested in another expression passed to the open is no mode.
            "var d = PdfReader.Open(s, Pick(PdfDocumentOpenMode.Import));",
            "var d = PdfReader.Open(s, flag ? PdfDocumentOpenMode.Import : m);",
            "var d = PdfReader.Open(s, a => PdfDocumentOpenMode.Import == a);",
            "var d = UnreliableRead.Open(s, F(x, PdfDocumentOpenMode.Modify));",
        ];
        foreach (var code in hidden) Assert.NotEmpty(ModeProblems("x.cs", code));
        Assert.Empty(ModeProblems("x.cs", "var d = PdfReader.Open(s, PdfDocumentOpenMode.Import); // PdfReader.Open(s) /* x */"));
        Assert.Empty(ModeProblems("x.cs", "Log(\"PdfReader.Open(stream) failed\", $\"{n} using static PdfReader;\", '\"');"));
        Assert.Empty(ModeProblems("x.cs", "var d = PdfReader.Open(s, PdfDocumentOpenMode.Import, a => { a.Abort = (x); });"));
        Assert.Empty(ModeProblems("x.cs", "var d = PdfSharp.Pdf.IO.PdfReader.Open(s,\n    PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);"));
        Assert.Empty(ModeProblems("x.cs", "var d = PdfReader.Open(F(a, b), openmode: PdfDocumentOpenMode.Import);"));
        Assert.NotEmpty(ModeProblems(UnreliableReadFile, File.ReadAllText(Path.Combine(src, UnreliableReadFile)) + "\nvoid X(Stream s, PdfDocumentOpenMode mode) => Open(s, mode);"));
    }

    private const string UnreliableReadFile = "Hisui.Pdf.Core/Services/UnreliableRead.cs";

    /// <summary>The opens in UnreliableRead.cs that take their mode from a parameter, declarations included: Open and
    /// OpenAsPdfiumReads declared (2), Open's PdfReader.Open (1), OpenAsPdfiumReads's two Open calls (2).</summary>
    private const int UnreliableModeHops = 5;

    /// <summary>What hides a PdfDocumentOpenMode in <paramref name="text"/> (comments and the contents of
    /// string and character literals left out, the code of interpolation holes kept).</summary>
    private static List<string> ModeProblems(string rel, string text)
    {
        text = CodeOnly(text);
        var problems = new List<string>();
        var unreliable = rel == UnreliableReadFile;
        // The literal is one of the call's own arguments (named or not), not inside another
        // expression passed to it (a call, a conditional, a lambda): split at the commas outside any bracket.
        var literal = new Regex(@"^(\w+\s*:\s*)?(global\s*::\s*)?([\w]+\s*\.\s*)*PdfDocumentOpenMode\s*\.\s*(Import|Modify)$");
        List<string> Args(int open)
        {
            var args = new List<string>();
            var depth = 0;
            var start = open + 1;
            for (var i = open; i < text.Length; i++)
            {
                var c = text[i];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}' && --depth == 0) { args.Add(text[start..i].Trim()); return args; }
                else if (c == ',' && depth == 1) { args.Add(text[start..i].Trim()); start = i + 1; }
            }
            args.Add(text[start..].Trim());
            return args;
        }
        var call = unreliable
            ? @"(?<![\w])(Open|OpenAsPdfiumReads)\s*\("
            : @"\b(PdfReader|UnreliableRead)\s*\.\s*(Open|OpenAsPdfiumReads)\s*\(";
        var hops = 0;
        foreach (Match m in Regex.Matches(text, call))
        {
            if (m.Value.StartsWith("PdfReader", StringComparison.Ordinal) && m.Value.Contains("OpenAsPdfiumReads", StringComparison.Ordinal)) continue;
            if (Args(m.Index + m.Length - 1).Any(literal.IsMatch)) continue;
            if (unreliable) hops++;
            else problems.Add($"{rel}: {m.Value} without a literal mode");
        }
        if (unreliable && hops != UnreliableModeHops) problems.Add($"{rel}: {hops} opens take their mode from a parameter, {UnreliableModeHops} allowed");
        var holders = Regex.Matches(text, @"\bPdfDocumentOpenMode\??\s+@?[A-Za-z_]\w*").Count;
        if (holders != (unreliable ? 2 : 0)) problems.Add($"{rel}: {holders} parameters or variables of type PdfDocumentOpenMode");
        if (Regex.IsMatch(text, @"\bdefault\s*\(\s*[\w.]*PdfDocumentOpenMode\s*\)|\(\s*[\w.]*PdfDocumentOpenMode\s*\)\s*[\w(\-]"))
            problems.Add($"{rel}: default(PdfDocumentOpenMode) or a cast to it");
        if (Regex.IsMatch(text, @"\busing\s+(static\s+)?[\w\s=.]*PdfDocumentOpenMode\s*;"))
            problems.Add($"{rel}: an alias of PdfDocumentOpenMode");
        // PdfReader used other than as PdfReader.Open(...): a static import or an alias (bare Open(...) calls),
        // an instance or a variable, typeof, or Open as a method group (called later with no mode seen here).
        if (Regex.IsMatch(text, @"\busing\s+(static\s+)?[\w\s=.:]*\bPdfReader\s*;"))
            problems.Add($"{rel}: a static import or an alias of PdfReader");
        if (Regex.IsMatch(text, @"\bnew\s+[\w.:]*\bPdfReader\b|\bPdfReader\??\s+@?[A-Za-z_]\w*\s*[=;,)]|\btypeof\s*\(\s*[\w.:]*\bPdfReader\s*\)"))
            problems.Add($"{rel}: an instance, a variable or the type of PdfReader");
        if (Regex.IsMatch(text, @"\b(PdfReader|UnreliableRead)\s*\.\s*(Open|OpenAsPdfiumReads)\b(?!\s*\()"))
            problems.Add($"{rel}: an open as a method group");
        return problems;
    }

    /// <summary><paramref name="text"/> (C#) with comments and the contents of string and character literals
    /// replaced by spaces (regular, verbatim, raw, interpolated: the code in an interpolation's holes is kept).</summary>
    private static string CodeOnly(string text)
    {
        var output = new StringBuilder(text.Length);
        var i = 0;
        Code(0);
        return output.ToString();

        // Copies code until the end, or (in a hole) until the '}' that closes it.
        void Code(int holeBraces)
        {
            var depth = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (holeBraces > 0 && c == '}' && depth == 0) return;
                if (c == '{') depth++;
                else if (c == '}') depth--;
                if (c == '/' && At("//")) { Skip(text.IndexOf('\n', i) is var e && e < 0 ? text.Length : e); continue; }
                if (c == '/' && At("/*")) { Skip(text.IndexOf("*/", i + 2, StringComparison.Ordinal) is var e && e < 0 ? text.Length : e + 2); continue; }
                if (c == '\'') { CharLiteral(); continue; }
                if (c is '$' or '@' or '"' && StringStart() is { } literal) { literal(); continue; }
                output.Append(c);
                i++;
            }
        }

        bool At(string s) => string.CompareOrdinal(text, i, s, 0, s.Length) == 0;

        void Skip(int end) { while (i < end) output.Append(text[i++] == '\n' ? '\n' : ' '); }

        void CharLiteral()
        {
            var start = i++;
            while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
            i = Math.Min(i + 1, text.Length);
            output.Append(' ', i - start);
        }

        // The literal starting at i, if any: its reader.
        Action? StringStart()
        {
            var j = i;
            var dollars = 0;
            var verbatim = false;
            while (j < text.Length && (text[j] == '$' || text[j] == '@'))
            {
                if (text[j] == '$') dollars++; else verbatim = true;
                j++;
            }
            if (j >= text.Length || text[j] != '"') return null;
            var quotes = 0;
            while (j + quotes < text.Length && text[j + quotes] == '"') quotes++;
            var prefix = j - i;
            if (quotes >= 3) return () => Raw(prefix, quotes, dollars);
            return () => Quoted(prefix, verbatim, dollars > 0);
        }

        void Quoted(int prefix, bool verbatim, bool interpolated)
        {
            output.Append(' ', prefix + 1);
            i += prefix + 1;
            while (i < text.Length)
            {
                var c = text[i];
                if (c == '"')
                {
                    if (verbatim && At("\"\"")) { output.Append("  "); i += 2; continue; }
                    output.Append(' ');
                    i++;
                    return;
                }
                if (!verbatim && c == '\\') { output.Append("  "); i += 2; continue; }
                if (interpolated && c == '{')
                {
                    if (At("{{")) { output.Append("  "); i += 2; continue; }
                    output.Append(' ');
                    i++;
                    Hole(1);
                    continue;
                }
                if (!verbatim && c == '\n') return; // unterminated: the line ends it
                output.Append(c == '\n' ? '\n' : ' ');
                i++;
            }
        }

        void Raw(int prefix, int quotes, int dollars)
        {
            output.Append(' ', prefix + quotes);
            i += prefix + quotes;
            var close = new string('"', quotes);
            var open = dollars > 0 ? new string('{', dollars) : null;
            while (i < text.Length)
            {
                if (At(close)) { output.Append(' ', quotes); i += quotes; return; }
                if (open is not null && At(open))
                {
                    output.Append(' ', dollars);
                    i += dollars;
                    Hole(dollars);
                    continue;
                }
                output.Append(text[i] == '\n' ? '\n' : ' ');
                i++;
            }
        }

        void Hole(int closing)
        {
            Code(1);
            for (var k = 0; k < closing && i < text.Length && text[i] == '}'; k++) { output.Append(' '); i++; }
        }
    }

    /// <summary>A fill asked for a field that is not in the form's /Fields tree (a widget only
    /// listed in a page's /Annots, which the panel shows) or of a source with no form returned the source unchanged, and
    /// the app took the value for written. The names not written are told.</summary>
    [Fact]
    public async Task AFillOfAWidgetOutsideTheFieldTree_TellsItNotFilled()
    {
        var ct = TestContext.Current.CancellationToken;
        var forms = new PdfFormService(_renderer);
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [20 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [20 0 R 21 0 R] >>")
            .Obj(20, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Alpha) /V (Alpha) /Rect [20 20 120 40] /P 3 0 R >>")
            .Obj(21, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Beta) /V ({Secret}) /Rect [20 60 120 80] /P 3 0 R >>")
            .BuildClassic(1);
        Assert.Contains((await forms.ReadAllWidgetsAsync(pdf, ct))[0], w => w.Name == "Beta" && w.Value == Secret); // listed

        var outside = await forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["Beta"] = "" }, ct);
        Assert.Equal(new[] { "Beta" }, outside.NotFilled);
        Assert.Same(pdf, outside.Pdf);

        var both = await forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["Alpha"] = "x", ["Beta"] = "" }, ct);
        Assert.Equal(new[] { "Beta" }, both.NotFilled);
        Assert.True(RawPdf.Contains(both.Pdf, Secret));

        var inside = await forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["Alpha"] = "x" }, ct);
        Assert.Empty(inside.NotFilled);
        Assert.Equal("x", Assert.Single((await forms.ReadAllWidgetsAsync(inside.Pdf, ct))[0], w => w.Name == "Alpha").Value);

        var noForm = AnnotatedSource("regular", "comment");
        var none = await forms.FillAndCalculateAsync(noForm, new Dictionary<string, string> { ["name"] = "x" }, ct);
        Assert.Equal(new[] { "name" }, none.NotFilled);
        Assert.Same(noForm, none.Pdf);
    }

    /// <summary>With no checked copy, the form check read the raw bytes with PDFsharp; on a
    /// source PDFsharp may not read as PDFium does it could miss an /AcroForm PDFium reads, and the reset or fill returned
    /// the source unchanged (an earlier version refused it). Such a read counts as having a form: refused. An unflagged source
    /// without a form is still left as it is.</summary>
    [Fact]
    public async Task WithoutACheckedCopy_AFlaggedSourceIsRefused_NotTakenAsFormless()
    {
        var ct = TestContext.Current.CancellationToken;
        var forms = new PdfFormService(_renderer);
        var flagged = AnnotatedSource("nameEscape", "comment");
        var plain = AnnotatedSource("regular", "comment");
        UnreliableRead.PdfiumSaveFailsForTests.Value = true; // this flow only: no checked copy of either
        Assert.Null(UnreliableRead.CheckedPdfiumCopy(flagged));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => forms.ResetAndCalculateAsync(flagged, null, ct));
        await Assert.ThrowsAsync<IrregularPageTreeException>(() => forms.FillAndCalculateAsync(flagged, new Dictionary<string, string> { ["name"] = "x" }, ct));
        Assert.Same(plain, (await forms.ResetAndCalculateAsync(plain, null, ct)).Pdf);
        Assert.Same(plain, (await forms.FillAndCalculateAsync(plain, new Dictionary<string, string> { ["name"] = "x" }, ct)).Pdf);
    }

    /// <summary>A regular source is still built in place from PDFium's save of it, keeping what page
    /// import loses (language, structure tree, bookmarks, fields, a signature's dictionary) and its labels.</summary>
    [Fact]
    public async Task ARegularSource_IsStillBuiltInPlace_KeepingWhatPageImportLoses()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /Lang (it-IT) /StructTreeRoot 40 0 R /MarkInfo << /Marked true >> /Outlines 20 0 R " +
                    "/AcroForm << /Fields [30 0 R 31 0 R] /SigFlags 3 >> /PageLabels << /Nums [0 << /S /r >>] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 6 0 R /Annots [30 0 R 31 0 R] >>")
            .Obj(4, "<< /Type /Page /Parent 2 0 R >>")
            .Stream(6, "", "0 0 1 rg 0 0 100 100 re f")
            .Obj(20, "<< /Type /Outlines /First 21 0 R /Last 21 0 R /Count 1 >>")
            .Obj(21, "<< /Title (To page two) /Parent 20 0 R /Dest [4 0 R /Fit] >>")
            .Obj(30, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Ada) /Rect [10 10 150 30] /P 3 0 R >>")
            .Obj(31, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (sig) /V 32 0 R /Rect [0 0 0 0] /P 3 0 R >>")
            .Obj(32, "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 1 2 3] /Contents <0A0B0C0D> >>")
            .Obj(40, "<< /Type /StructTreeRoot >>")
            .BuildClassic(1);
        var pages = new PdfPageService();
        var (count, labels) = await pages.ReadPageCountAndLabelsAsync(pdf, ct);
        var session = new PdfDocumentSession();
        var id = session.AddSource(pdf, count);
        session.SetInitialPageLabels(id, labels);
        session.Rotate(0, PageRotation.Clockwise90);
        session.Move(1, 0);

        var saved = await pages.BuildFromSessionAsync(session, ct, new LeftOutContentReport());

        using var doc = PdfReader.Open(new MemoryStream(saved, writable: false), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        Assert.Equal("it-IT", catalog.Elements.GetString("/Lang")); // page import leaves the catalog's /Lang behind
        Assert.True(catalog.Elements.ContainsKey("/StructTreeRoot"));
        Assert.True(catalog.Elements.ContainsKey("/PageLabels"));
        Assert.Equal([0, 90], doc.Pages.Cast<PdfPage>().Select(p => p.Rotate));
        Assert.Equal([("To page two", 0)], OutlineIO.Read(doc).Select(b => (b.Title, b.PageIndex)));
        var widgets = Annots(doc.Pages[1]).ToList();
        Assert.Equal(["Ada", null], widgets.Select(w => w.Elements["/V"] is PdfString v ? v.Value : null));
        var signature = Assert.IsType<PdfDictionary>(Resolve(widgets[1].Elements["/V"]));
        Assert.Equal([0x0A, 0x0B, 0x0C, 0x0D], Encoding.Latin1.GetBytes(Assert.IsType<PdfString>(signature.Elements["/Contents"]).Value));
    }

    /// <summary>PDFium's /Parent climb was walked once per page and key, so a /Parent chain
    /// under many pages cost pages × chain length (a hang no token stopped). Each node's supplier is now found once per
    /// key; the work is counted and the token observed.</summary>
    [Fact]
    public void AParentChainUnderManyPages_IsCheckedInBoundedWorkThatCanBeCancelled()
    {
        const int chain = 1000, leaves = 3000;
        var pdf = ParentChainSource(chain, leaves);
        using (var doc = PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import))
        {
            var work = PageTreeCheck.RefuseUnlessAsPdfiumReads(doc, leaves, cancellationToken: TestContext.Current.CancellationToken);
            Assert.InRange(work, leaves, 10L * (chain + leaves)); // once per page and key it was 3 × 3000 × 1001
            Assert.Equal(leaves, doc.PageCount);
        }
        using (var doc = PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import))
            Assert.Throws<OperationCanceledException>(() => PageTreeCheck.RefuseUnlessAsPdfiumReads(doc, leaves, cancellationToken: new CancellationToken(true)));
    }

    /// <summary>A page's /Parent chain longer than <see cref="PageTreeCheck.MaxDepth"/> + 1
    /// nodes is refused (no page under its /Kids path is that deep); one as long is read.</summary>
    [Theory]
    [InlineData(PageTreeCheck.MaxDepth, false)]
    [InlineData(PageTreeCheck.MaxDepth + 1, true)]
    public void AParentChainLongerThanAnyPagePath_IsRefused(int chain, bool refused)
    {
        using var doc = PdfReader.Open(new MemoryStream(ParentChainSource(chain, 1), writable: false), PdfDocumentOpenMode.Import);
        var check = Record.Exception(() => PageTreeCheck.RefuseUnlessAsPdfiumReads(doc, 1, cancellationToken: TestContext.Current.CancellationToken));
        if (refused) Assert.IsType<IrregularPageTreeException>(check);
        else Assert.Null(check);
    }

    /// <summary>A /Kids tree with a node at depth <see cref="PageTreeCheck.MaxDepth"/> (PDFium's
    /// kMaxPageLevel) is refused when it is read; one a level less deep is not.</summary>
    [Theory]
    [InlineData(PageTreeCheck.MaxDepth, false)]
    [InlineData(PageTreeCheck.MaxDepth + 1, true)]
    public void AKidsTreeTooDeep_IsRefusedWhenItIsRead(int nodes, bool refused)
    {
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 100 0 R >>");
        for (var i = 0; i < nodes; i++) // node 100 + i, at depth i
            pdf.Obj(100 + i, $"<< /Type /Pages {(i > 0 ? $"/Parent {99 + i} 0 R " : "")}/Kids [{101 + i} 0 R] /Count 1 >>");
        pdf.Obj(100 + nodes, $"<< /Type /Page /Parent {99 + nodes} 0 R /MediaBox [0 0 300 300] >>");
        using var doc = PdfReader.Open(new MemoryStream(pdf.BuildClassic(1), writable: false), PdfDocumentOpenMode.Import);
        var check = Record.Exception(() => PageTreeCheck.RefuseUnbounded(doc));
        if (refused) Assert.IsType<IrregularPageTreeException>(check);
        else Assert.Null(check);
    }

    /// <summary><paramref name="leaves"/> pages listed under the root, whose /Parent is the bottom of a chain of
    /// <paramref name="chain"/> other nodes up to the root; nothing inheritable anywhere but each page's own /MediaBox.</summary>
    private static byte[] ParentChainSource(int chain, int leaves)
    {
        const int chainAt = 10, leavesAt = chainAt + 2000;
        var pdf = new RawPdf().Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(leavesAt, leaves).Select(n => $"{n} 0 R"))}] /Count {leaves} >>");
        for (var i = 0; i < chain; i++) // chainAt is the bottom, the last one's /Parent the root
            pdf.Obj(chainAt + i, $"<< /Type /Pages /Parent {(i == chain - 1 ? 2 : chainAt + i + 1)} 0 R /Kids [] /Count 0 >>");
        for (var i = 0; i < leaves; i++)
            pdf.Obj(leavesAt + i, $"<< /Type /Page /Parent {(chain > 0 ? chainAt : 2)} 0 R /MediaBox [0 0 300 300] >>");
        return pdf.BuildClassic(1);
    }

    /// <summary>Decrypting a file whose page tree has a /Kids cycle opened it in
    /// Modify mode, whose flattening recursed until the stack overflowed (the process ended). It is refused first.</summary>
    [Fact]
    public async Task AKidsCycleInAnEncryptedFile_IsRefusedWhenItIsDecrypted()
    {
        var ct = TestContext.Current.CancellationToken;
        var security = new PdfSecurityService();
        var encrypted = await security.EncryptAsync(PdfFixtureBuilder.Create(1), new PdfEncryptionOptions { UserPassword = "u", OwnerPassword = "o" }, ct);
        int catalog, pagesRoot, page;
        using (var doc = PdfReader.Open(new MemoryStream(encrypted, writable: false), "o", PdfDocumentOpenMode.Import))
        {
            catalog = doc.Internals.Catalog.Reference!.ObjectNumber;
            pagesRoot = ((PdfReference)doc.Internals.Catalog.Elements["/Pages"]!).ObjectNumber;
            page = ((PdfReference)((PdfArray)((PdfDictionary)((PdfReference)doc.Internals.Catalog.Elements["/Pages"]!).Value).Elements["/Kids"]!).Elements[0]).ObjectNumber;
        }
        var text = Encoding.Latin1.GetString(encrypted);
        var trailer = Regex.Match(text, @"/Encrypt\s*\d+\s+0\s+R").Value + " " + Regex.Match(text, @"/ID\s*\[[^\]]*\]").Value;
        var cycle = RawPdf.UpdateClassic(encrypted, catalog, null, trailer,
            (pagesRoot, $"<< /Type /Pages /Kids [{page} 0 R 9000 0 R] /Count 2 >>"),
            (9000, $"<< /Type /Pages /Parent {pagesRoot} 0 R /Kids [{pagesRoot} 0 R] /Count 1 >>"));

        await Assert.ThrowsAsync<IrregularPageTreeException>(() => security.DecryptAsync(cycle, "o", ct));
    }

    /// <summary>Kept pages render exactly as in the source (PDFium, 72 dpi, every pixel).</summary>
    private async Task AssertRendersAlike(byte[] source, byte[] output, string what, int sourcePage = 0, int outputPage = 0)
    {
        var before = await _renderer.RenderPageAsync(source, sourcePage, 72, TestContext.Current.CancellationToken);
        var after = await _renderer.RenderPageAsync(output, outputPage, 72, TestContext.Current.CancellationToken);
        Assert.Equal((before.Width, before.Height), (after.Width, after.Height));
        Assert.True(before.Bgra.AsSpan().SequenceEqual(after.Bgra), $"{what}: the kept page renders differently");
    }

    private static (int R, int G, int B) Pixel(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    private static IEnumerable<PdfDictionary> Annots(PdfPage page) =>
        page.Elements.GetArray("/Annots")?.Elements.Select(e => e is PdfReference r ? r.Value : e).OfType<PdfDictionary>() ?? [];
}

/// <summary>PDFsharp logs through the logger LogHost keeps (created once from its factory). One kept that is
/// not the hook's (another thread created it from the factory before the hook and stored it after) would read every
/// source unflagged for good: the open is flagged, and the logger dropped so the next opens are read through the hook.
/// Not run beside other tests: the logger is process-wide.</summary>
[Collection(nameof(UnreliableReadLoggerTests))]
[CollectionDefinition(nameof(UnreliableReadLoggerTests), DisableParallelization = true)]
public sealed class UnreliableReadLoggerTests
{
    private static readonly System.Reflection.FieldInfo CachedLogger =
        typeof(PdfSharp.Logging.LogHost).GetField("_logger", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

    /// <summary>A stream that, on its first read (PDFsharp opening it, the hook installed), stores a logger that is not
    /// the hook's in LogHost.</summary>
    private sealed class StalingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        private bool _staled;

        public override int Read(byte[] buffer, int offset, int count)
        {
            Stale();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Stale();
            return base.Read(buffer);
        }

        public override int ReadByte()
        {
            Stale();
            return base.ReadByte();
        }

        public override void CopyTo(Stream destination, int bufferSize)
        {
            Stale();
            base.CopyTo(destination, bufferSize);
        }

        private void Stale()
        {
            if (_staled) return;
            _staled = true;
            CachedLogger.SetValue(null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        }
    }

    [Fact]
    public void ALoggerKeptThatIsNotTheHooks_FlagsTheOpenAndIsDropped()
    {
        Assert.NotNull(CachedLogger);
        var quirky = PageImportLeakTests.DesyncSource("/Dest [4 0 R /Fit] /X /a#4%/Dest [3 0 R /Fit]\n");
        var clean = PageImportLeakTests.DesyncSource("/Dest [3 0 R /Fit] /X /a#41 /Y [4 0 R /Fit]\n");
        using (var first = UnreliableRead.Open(new MemoryStream(clean, writable: false), PdfDocumentOpenMode.Import))
            Assert.False(UnreliableRead.IsFlagged(first)); // the hook installed

        // Stored before the open (seen when the hook is installed) and while it runs (seen after it).
        CachedLogger.SetValue(null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        using (var before = UnreliableRead.Open(new MemoryStream(quirky, writable: false), PdfDocumentOpenMode.Import))
            Assert.True(UnreliableRead.IsFlagged(before));
        using (var during = UnreliableRead.Open(new StalingStream(quirky), PdfDocumentOpenMode.Import))
            Assert.True(UnreliableRead.IsFlagged(during));
        using (var duringClean = UnreliableRead.Open(new StalingStream(clean), PdfDocumentOpenMode.Import))
            Assert.True(UnreliableRead.IsFlagged(duringClean)); // could have been missed: flagged

        // Dropped: the opens after it are read through the hook again.
        using (var again = UnreliableRead.Open(new MemoryStream(quirky, writable: false), PdfDocumentOpenMode.Import))
            Assert.True(UnreliableRead.IsFlagged(again));
        using (var cleanAgain = UnreliableRead.Open(new MemoryStream(clean, writable: false), PdfDocumentOpenMode.Import))
            Assert.False(UnreliableRead.IsFlagged(cleanAgain));
    }
}
