using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// A text or choice field's value is also held by its widget's appearance stream
/// (/AP /N, drawn by viewers that do not regenerate it), by a rich value (/RV) and by an XFA datasets packet. A fill, a
/// clear or a reset wrote only /V: the old value stayed in the saved file and was drawn by any viewer honouring the /AP.
/// Now no copy of the old value is left: not in the bytes (streams decoded), not in a render with or without
/// /NeedAppearances, not after a vector or raster flatten.
/// </summary>
public sealed class FormValueCopiesTests : IDisposable
{
    private const string Secret = "SecretValue";
    private readonly PdfiumRenderer _renderer = new();
    private readonly PdfFormService _forms;

    public FormValueCopiesTests() => _forms = new PdfFormService(_renderer);

    public void Dispose() => _renderer.Dispose();

    /// <summary>A 300 x 300 page with one field "name" holding <see cref="Secret"/> in /V, /RV and an /AP /N that draws it
    /// (no /NeedAppearances, as a filled form is usually saved). "text": a text field; "combo": an editable combo box
    /// whose value is not one of its options. With <paramref name="xfa"/>, an XFA datasets packet holds it too.
    /// <paramref name="catalogExtra"/> is written into the catalog as it is.</summary>
    private static byte[] Filled(string kind, bool xfa = false, string catalogExtra = "") => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g)" +
                (xfa ? " /XFA [(datasets) 8 0 R]" : "") + " >>" + (xfa ? " /NeedsRendering false" : "") + catalogExtra + " >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
        .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
        .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
        .Obj(6, "<< /Type /Annot /Subtype /Widget " +
                (kind == "text" ? "/FT /Tx /T (name)" : "/FT /Ch /Ff 393216 /T (name) /Opt [(Alpha) (Beta)]") +
                $" /V ({Secret}) /RV (<p>{Secret}</p>) /DA (/Helv 14 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /F 4 /AP << /N 7 0 R >> >>")
        .Stream(7, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ",
            $"/Tx BMC BT /Helv 14 Tf 0 g 4 14 Td ({Secret}) Tj ET EMC")
        .Stream(8, "", $"<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form><name>{Secret}</name></form></xfa:data></xfa:datasets>")
        .Build(1);

    private Task<byte[]> EditAsync(byte[] pdf, string kind, string operation) => operation switch
    {
        "reset" => _forms.ResetAndCalculateAsync(pdf, null, TestContext.Current.CancellationToken).ContinueWith(t => t.Result.Pdf),
        _ => _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["name"] = kind == "text" ? "" : "Alpha" },
            TestContext.Current.CancellationToken).ContinueWith(t => t.Result.Pdf),
    };

    [Theory]
    [InlineData("text", "fill")]
    [InlineData("text", "reset")]
    [InlineData("combo", "fill")]
    [InlineData("combo", "reset")]
    public async Task AFieldClearedFilledOrReset_KeepsNoCopyOfTheOldValue(string kind, string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = Filled(kind);
        Assert.True(RawPdf.Contains(original, Secret)); // the fixture holds it
        Assert.True(Assert.Single((await _forms.ReadAllWidgetsAsync(original, ct))[0]).HoldsValueCopies);

        var edited = await EditAsync(original, kind, operation);

        Assert.False(RawPdf.Contains(edited, Secret)); // bytes, decoded streams included
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(edited, ct))[0]);
        Assert.False(widget.HoldsValueCopies);
        Assert.Equal(operation == "reset" ? null : kind == "text" ? "" : "Alpha", widget.Value);

        // Drawn from /V whether or not the viewer regenerates appearances: the same pixels without /NeedAppearances.
        var shown = await WidgetPixelsAsync(edited);
        Assert.Equal(shown, await WidgetPixelsAsync(WithoutNeedAppearances(edited)));
        if (kind == "text") Assert.Equal(0, Dark(shown));

        // Flattened, as vectors (text extraction) or as an image: no old value either.
        var vector = await _forms.FlattenFieldsAsync(edited, null, ct);
        Assert.False(RawPdf.Contains(vector, Secret));
        Assert.DoesNotContain(Secret, await new PdfTextExtractor().ExtractTextAsync(vector, null, ct));
        var raster = await _forms.FlattenAsync(edited, ct);
        Assert.False(RawPdf.Contains(raster, Secret));
        if (kind == "text") Assert.Equal(0, Dark(await WidgetPixelsAsync(raster)));
    }

    /// <summary>The fixture as it was drawn before: PDFium shows the old /AP when /NeedAppearances is not set (what the
    /// check above relies on to tell a stale appearance from a regenerated one).</summary>
    [Fact]
    public async Task AnOldAppearance_IsDrawnWithoutNeedAppearances()
    {
        var stale = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(Filled("text")).Replace($"/V ({Secret})", "/V (OtherValue1)"));
        Assert.True(Dark(await WidgetPixelsAsync(stale)) > 50);
    }

    /// <summary>XFA data holds every value too: a fill drops the XFA (the form is the AcroForm edited), so the old value
    /// is not left in the datasets.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("combo")]
    public async Task AnXfaForm_KeepsNoCopyOfTheOldValue(string kind)
    {
        var original = Filled(kind, xfa: true);
        Assert.True(Assert.Single((await _forms.ReadAllWidgetsAsync(original, TestContext.Current.CancellationToken))[0]).HoldsValueCopies);

        var edited = await EditAsync(original, kind, "fill");

        Assert.False(RawPdf.Contains(edited, Secret));
        var text = Encoding.Latin1.GetString(edited);
        Assert.DoesNotContain("/XFA", text);
        Assert.DoesNotContain("/NeedsRendering", text);
        Assert.False(Assert.Single((await _forms.ReadAllWidgetsAsync(edited, TestContext.Current.CancellationToken))[0]).HoldsValueCopies);
    }

    /// <summary>A calculated total rewritten after an operand changed drops its old appearance too.</summary>
    [Fact]
    public async Task ARecalculatedTotal_KeepsNoCopyOfItsOldValue()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R] /CO [7 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (4) /RV (<p>{Secret}</p>) /Rect [0 20 50 30] /P 3 0 R /AP << /N 8 0 R >> " +
                    "/AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 50 10] /Resources << /Font << /F 5 0 R >> >> ", $"BT /F 8 Tf 1 1 Td ({Secret}) Tj ET")
            .Build(1);

        var result = await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["a"] = "5" }, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Updated);
        Assert.False(RawPdf.Contains(result.Pdf, Secret));
    }

    private const string SecretOption = "SecretOption";
    private static readonly Regex SelectedIndices = new(@"/I\s*\[");

    /// <summary>A list box ("list"), a multi-select list box ("multi") or a combo box ("combo") "name" whose
    /// /Opt holds <see cref="SecretOption"/>, chosen by /V <paramref name="v"/> and by the selected indices /I
    /// <paramref name="i"/> ("": none), with an /AP drawing it (<paramref name="ap"/>).</summary>
    private static byte[] Choice(string kind, string v, string i, bool ap = true, bool need = false) => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g)" +
                (need ? " /NeedAppearances true" : "") + " >> >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
        .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
        .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
        .Obj(6, $"<< /Type /Annot /Subtype /Widget /FT /Ch /Ff {kind switch { "multi" => 2097152, "combo" => 131072, _ => 0 }} /T (name) " +
                $"/Opt [(Alpha) (Beta) ({SecretOption})]" + (v.Length > 0 ? $" /V {v}" : "") + (i.Length > 0 ? $" /I {i}" : "") +
                " /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /F 4" + (ap ? " /AP << /N 7 0 R >>" : "") + " >>")
        .Stream(7, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ",
            $"/Tx BMC BT /Helv 12 Tf 0 g 4 14 Td ({SecretOption}) Tj ET EMC")
        .Build(1);

    /// <summary>A list or combo box's selected indices (/I) name the old choice through /Opt,
    /// and viewers may select by them: a fill or a reset left them. Now they go, the listing counts them as a copy, and
    /// PDFium draws the field as a form that never had them.</summary>
    [Theory]
    [InlineData("list", "fill")]
    [InlineData("list", "reset")]
    [InlineData("multi", "fill")]
    [InlineData("multi", "reset")]
    [InlineData("combo", "fill")]
    [InlineData("combo", "reset")]
    public async Task AChoiceFilledOrReset_KeepsNoSelectedIndexOfTheOldChoice(string kind, string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var (v, i) = kind == "multi" ? ($"[(Beta) ({SecretOption})]", "[1 2]") : ($"({SecretOption})", "[2]");
        var original = Choice(kind, v, i);
        Assert.Matches(SelectedIndices, Encoding.Latin1.GetString(original));
        Assert.True(Assert.Single((await _forms.ReadAllWidgetsAsync(original, ct))[0]).HoldsValueCopies);
        Assert.True(Assert.Single((await _forms.ReadAllWidgetsAsync(Choice(kind, v, i, ap: false), ct))[0]).HoldsValueCopies); // /I alone

        var edited = operation == "reset"
            ? (await _forms.ResetAndCalculateAsync(original, null, ct)).Pdf
            : (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["name"] = "Alpha" }, ct)).Pdf;

        Assert.DoesNotMatch(SelectedIndices, Encoding.Latin1.GetString(edited));
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(edited, ct))[0]);
        Assert.False(widget.HoldsValueCopies);
        Assert.Equal(operation == "reset" ? null : "Alpha", widget.Value);
        var clean = Choice(kind, operation == "reset" ? "" : "(Alpha)", "", ap: false, need: true);
        Assert.Equal(await WidgetPixelsAsync(clean), await WidgetPixelsAsync(edited));
    }

    /// <summary>A /V held as an indirect string or a text stream was listed as no value: the
    /// editor empty while PDFium draws the value, and clearing it was "unchanged". It is listed as PDFium reads it; a
    /// stream (written back as a string) counts as a copy, and one that cannot be read is listed as no value but as a
    /// copy, so any write replaces it.</summary>
    [Theory]
    [InlineData("indirect")]
    [InlineData("stream")]
    [InlineData("hex stream")]
    public async Task AValueHeldIndirectlyOrInAStream_IsListedAsDrawnAndCleared(string how)
    {
        var ct = TestContext.Current.CancellationToken;
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g) /NeedAppearances true >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
            .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V 8 0 R /DA (/Helv 14 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /F 4 >>");
        raw = how switch
        {
            "indirect" => raw.Obj(8, $"({Secret})"),
            "stream" => raw.Stream(8, "", Secret),
            _ => raw.Stream(8, "/Filter /ASCIIHexDecode ", Convert.ToHexString(Encoding.Latin1.GetBytes(Secret)) + ">", flate: false),
        };
        var original = raw.Build(1);
        Assert.True(Dark(await WidgetPixelsAsync(original)) > 50); // PDFium draws it

        var listed = Assert.Single((await _forms.ReadAllWidgetsAsync(original, ct))[0]);
        Assert.Equal(how == "hex stream" ? null : Secret, listed.Value);
        Assert.Equal(how != "indirect", listed.HoldsValueCopies);

        var edited = (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["name"] = "" }, ct)).Pdf;
        Assert.False(RawPdf.Contains(edited, Secret));
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(edited, ct))[0]);
        Assert.Equal("", widget.Value);
        Assert.False(widget.HoldsValueCopies);
        Assert.Equal(0, Dark(await WidgetPixelsAsync(edited)));
    }

    /// <summary>A widget whose /Parent is the field but which the field's /Kids do not list
    /// (PDFium finds it from the page) kept its appearance and rich value: they go too, and the listing counts them.</summary>
    [Theory]
    [InlineData("fill")]
    [InlineData("reset")]
    public async Task AWidgetTheFieldDoesNotList_KeepsNoCopyOfTheOldValue(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g) >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
            .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Obj(6, $"<< /FT /Tx /T (name) /V ({Secret}) /DA (/Helv 14 Tf 0 g) /Kids [7 0 R] >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R /F 4 /AP << /N 9 0 R >> >>")
            .Obj(8, $"<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R /F 4 /AP << /N 9 0 R >> /RV (<p>{Secret}</p>) >>")
            .Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ",
                $"/Tx BMC BT /Helv 14 Tf 0 g 4 14 Td ({Secret}) Tj ET EMC")
            .Build(1);
        Assert.All((await _forms.ReadAllWidgetsAsync(original, ct))[0], w => Assert.True(w.HoldsValueCopies));
        Assert.True(Dark(await WidgetPixelsAsync(original)) > 50); // the unlisted widget draws it

        var edited = operation == "reset"
            ? (await _forms.ResetAndCalculateAsync(original, null, ct)).Pdf
            : (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["name"] = "" }, ct)).Pdf;

        Assert.False(RawPdf.Contains(edited, Secret));
        var widgets = (await _forms.ReadAllWidgetsAsync(edited, ct))[0];
        Assert.Equal(2, widgets.Count);
        Assert.All(widgets, w => Assert.False(w.HoldsValueCopies));
        Assert.Equal(0, Dark(await WidgetPixelsAsync(edited)));
        Assert.Equal(0, Dark(await WidgetPixelsAsync(WithoutNeedAppearances(edited))));
    }

    /// <summary>A parent of named fields with a /V of its own gives it to every field under it
    /// without one: writing or resetting one such field left the old value in the parent (shown again by it once the
    /// field's own /V is gone). The parent's /V is handed to the other fields that showed it, and removed; a value for
    /// the parent itself is not written.</summary>
    [Theory]
    [InlineData("fill")]
    [InlineData("reset")]
    public async Task AParentsValue_IsNotKeptForTheFieldWritten(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g) /NeedAppearances true >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
            .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Obj(6, $"<< /FT /Tx /T (p) /V ({Secret}) /DA (/Helv 14 Tf 0 g) /Kids [7 0 R 8 0 R] >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /T (a) /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R /F 4 >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /T (b) /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R /F 4 >>")
            .Build(1);
        var before = (await _forms.ReadAllWidgetsAsync(original, ct))[0];
        Assert.All(before, w => Assert.Equal(Secret, w.Value));
        Assert.All(before, w => Assert.True(w.HoldsValueCopies)); // the parent's /V
        Assert.True(Dark(await WidgetPixelsAsync(original)) > 50);

        // The parent itself holds no value of its own to write.
        var parent = await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["p"] = "" }, ct);
        Assert.Equal(["p"], parent.NotFilled);
        Assert.Equal(original, parent.Pdf);

        var edited = operation == "reset"
            ? (await _forms.ResetAndCalculateAsync(original, ["p.a"], ct)).Pdf
            : (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["p.a"] = "" }, ct)).Pdf;

        var after = (await _forms.ReadAllWidgetsAsync(edited, ct))[0];
        var a = Assert.Single(after, w => w.Name == "p.a");
        var b = Assert.Single(after, w => w.Name == "p.b");
        Assert.Equal(operation == "reset" ? null : "", a.Value);
        Assert.Equal(Secret, b.Value); // the other field still shows what it showed
        Assert.False(a.HoldsValueCopies);
        Assert.False(b.HoldsValueCopies); // no parent's /V left
        Assert.Equal(0, Dark(await WidgetPixelsAsync(edited)));
        using var doc = PdfReader.Open(new MemoryStream(edited), PdfDocumentOpenMode.Import);
        var fields = doc.AcroForm!.Elements.GetArray("/Fields")!;
        var p = (PdfDictionary)((PdfReference)fields.Elements[0]).Value;
        Assert.False(p.Elements.ContainsKey("/V"));
    }

    /// <summary>A form data import (or any fill) naming a signature field or a push button
    /// wrote a string over the signature's /V and dropped its appearance. Neither is written; the names are told as not
    /// filled and the file is left as it was.</summary>
    [Theory]
    [InlineData("fill")]
    [InlineData("xfdf")]
    [InlineData("fdf")]
    public async Task ASignatureOrPushButtonNamedByAFill_IsLeftAsItWas(string how)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R] /SigFlags 3 >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R 7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (sig) /V 8 0 R /Rect [20 100 280 140] /P 3 0 R /F 4 /AP << /N 9 0 R >> >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (push) /Rect [20 160 280 200] /P 3 0 R /F 4 /AP << /N 9 0 R >> >>")
            .Obj(8, "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Contents <00> /ByteRange [0 0 0 0] >>")
            .Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] ", "0 0 m 260 40 l S")
            .Build(1);
        FormCalculationResult result = how switch
        {
            "fill" => await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["sig"] = "x", ["push"] = "y" }, ct),
            "xfdf" => await _forms.ImportDataAndCalculateAsync(original, Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><xfdf xmlns=\"http://ns.adobe.com/xfdf/\"><fields>" +
                "<field name=\"sig\"><value>x</value></field><field name=\"push\"><value>y</value></field></fields></xfdf>"),
                FormDataFormat.Xfdf, ct),
            _ => await _forms.ImportDataAndCalculateAsync(original, Encoding.Latin1.GetBytes(
                "%FDF-1.2\n1 0 obj\n<< /FDF << /Fields [<< /T (sig) /V (x) >> << /T (push) /V (y) >>] >> >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n"),
                FormDataFormat.Fdf, ct),
        };

        Assert.Equal(original, result.Pdf);
        if (how == "fill") Assert.Equal(["push", "sig"], result.NotFilled.Order());
    }

    /// <summary>A check box's and a radio group's on and off appearances are their states,
    /// not copies of a value: a fill and a reset keep every one of them.</summary>
    [Fact]
    public async Task CheckBoxAndRadioAppearances_SurviveFillAndReset()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R 8 0 R 11 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (tick) /V /Off /AS /Off /Rect [20 20 40 40] /P 3 0 R " +
                    "/AP << /N << /Yes 9 0 R /Off 10 0 R >> /D << /Yes 9 0 R /Off 10 0 R >> >> >>")
            .Obj(7, "<< /FT /Btn /Ff 49152 /T (choice) /V /Off /Kids [8 0 R 11 0 R] >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /Parent 7 0 R /AS /Off /Rect [60 20 80 40] /P 3 0 R /AP << /N << /A 9 0 R /Off 10 0 R >> >> >>")
            .Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", "0 0 m 20 20 l S")
            .Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", "")
            .Obj(11, "<< /Type /Annot /Subtype /Widget /Parent 7 0 R /AS /Off /Rect [100 20 120 40] /P 3 0 R /AP << /N << /B 9 0 R /Off 10 0 R >> >> >>")
            .Build(1);
        string[] states = ["N:/Off,/Yes D:/Off,/Yes", "N:/A,/Off", "N:/B,/Off"];
        Assert.Equal(states, Appearances(original));

        var filled = (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["tick"] = "true", ["choice"] = "B" }, ct)).Pdf;
        Assert.Equal(states, Appearances(filled));
        var listed = (await _forms.ReadAllWidgetsAsync(filled, ct))[0];
        Assert.Equal(["true", "B", "B"], listed.Select(w => w.Value));

        var reset = (await _forms.ResetAndCalculateAsync(filled, null, ct)).Pdf;
        Assert.Equal(states, Appearances(reset));
        Assert.Equal(["false", null, null], (await _forms.ReadAllWidgetsAsync(reset, ct))[0].Select(w => w.Value));

        static string[] Appearances(byte[] pdf)
        {
            using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            return doc.Pages[0].Elements.GetArray("/Annots")!.Elements
                .Select(item => (PdfDictionary)((PdfReference)item).Value)
                .Select(w => w.Elements.GetDictionary("/AP")!)
                .Select(ap => string.Join(" ", new[] { "/N", "/D" }.Where(ap.Elements.ContainsKey)
                    .Select(k => k[1..] + ":" + string.Join(",", ap.Elements.GetDictionary(k)!.Elements.Keys.Order(StringComparer.Ordinal)))))
                .ToArray();
        }
    }

    /// <summary>Deleting a field of an XFA form left its value in the XFA datasets, saved
    /// with the document. The XFA goes, as after a fill.</summary>
    [Fact]
    public async Task AFieldDeleted_LeavesNoValueInTheXfaData()
    {
        var original = Filled("text", xfa: true);

        var deleted = await _forms.DeleteWidgetsAsync(original, 0, [0], TestContext.Current.CancellationToken);

        Assert.False(RawPdf.Contains(deleted, Secret));
        var text = Encoding.Latin1.GetString(deleted);
        Assert.DoesNotContain("/XFA", text);
        Assert.DoesNotContain("/NeedsRendering", text);
    }

    /// <summary>A text stream value was inflated again for every widget listed,
    /// every operand of a calculation and every field exported or reset, each read with a budget of its own: one stream of
    /// empty deflate blocks (1 MB, inflating to nothing) shared as /V by thousands of fields cost minutes on every open
    /// and every edit. A stream is read once per pass.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AStreamValueSharedByManyFields_IsReadOncePerPass()
    {
        var ct = TestContext.Current.CancellationToken;
        const int Fields = 4000;
        var kids = new StringBuilder();
        var raw = new RawPdf();
        for (var i = 0; i < Fields; i++)
        {
            raw.Obj(100 + i, $"<< /Type /Annot /Subtype /Widget /T (k{i}) /Parent 6 0 R /V 9 0 R /Rect [0 0 10 10] /P 3 0 R >>");
            kids.Append($"{100 + i} 0 R ");
        }
        var pdf = raw
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R 8 0 R] /CO [8 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Annots [{kids}7 0 R 8 0 R] >>")
            .Obj(6, $"<< /FT /Tx /T (g) /Kids [{kids}] >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (x) /V (1) /Rect [0 20 10 30] /P 3 0 R >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (5) /Rect [0 40 10 50] /P 3 0 R " +
                    "/AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"g\", \"x\"\\)\\);) >> >> >>")
            .Stream(9, "/Filter /FlateDecode", FormCalculationTests.EmptyDeflateBlocks(200_000), flate: false)
            .Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var listed = (await _forms.ReadAllWidgetsAsync(pdf, ct))[0];
        var filled = await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["x"] = "2" }, ct);
        var exported = Encoding.UTF8.GetString(await _forms.ExportDataAsync(pdf, FormDataFormat.Csv, ct));
        var reset = await _forms.ResetAndCalculateAsync(pdf, ["x"], ct);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        var group = listed.Where(w => w.Name.StartsWith("g.", StringComparison.Ordinal)).ToList();
        Assert.Equal(Fields, group.Count);
        Assert.All(group, w => Assert.Equal("", w.Value)); // inflates to nothing
        Assert.All(group, w => Assert.True(w.HoldsValueCopies)); // a stream: written back as a string
        Assert.Equal((1, false), (filled.Updated, filled.LimitReached)); // 0 x 4000 + 2
        Assert.Equal((1, false), (reset.Updated, reset.LimitReached)); // 0 x 4000 + 0
        Assert.Contains("g.k3999", exported);
    }

    /// <summary>The stream values one pass reads share one budget (16 MB of input, stored and
    /// inflated): past it a value is listed as unreadable (null, counted as a copy: a write replaces it), not read at
    /// full cost again for every field.</summary>
    [Fact(Timeout = 120_000)]
    public async Task StreamValuesPastTheBudget_AreListedAsCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        const int Fields = 20; // 20 streams of about 1 MB each: past the 16 MB one pass reads
        var blocks = FormCalculationTests.EmptyDeflateBlocks(PdfFormService.MaxScriptBytesPerPass / 5 / 16);
        var raw = new RawPdf();
        var refs = new StringBuilder();
        for (var i = 0; i < Fields; i++)
        {
            raw.Obj(100 + i, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (f{i}) /V {200 + i} 0 R /Rect [0 0 10 10] /P 3 0 R >>")
               .Stream(200 + i, "/Filter /FlateDecode", blocks, flate: false);
            refs.Append($"{100 + i} 0 R ");
        }
        var pdf = raw
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{refs}] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Annots [{refs}] >>")
            .Build(1);

        var listed = (await _forms.ReadAllWidgetsAsync(pdf, ct))[0];

        Assert.Equal(Fields, listed.Count);
        Assert.Contains(listed, w => w.Value == ""); // read within the budget
        Assert.Contains(listed, w => w.Value is null); // past it
        Assert.All(listed, w => Assert.True(w.HoldsValueCopies));
    }

    /// <summary>Whether a field holds a value (no kid with a name of its own) rescanned its
    /// /Kids at every route reaching it. A field with 50 000 unnamed kids, reached by 20 000 routes that do not enter it
    /// (a loop: its kid lists it), was 10^9 entries looked at for an export or a reset. A /Kids array is read once per
    /// pass.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFieldReachedByManyRoutes_HasItsKidsReadOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var wide = string.Concat(Enumerable.Repeat("9 0 R ", 50_000));
        var routes = string.Concat(Enumerable.Repeat("6 0 R ", 20_000));
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 8 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [9 0 R 8 0 R] >>")
            .Obj(6, $"<< /FT /Tx /T (x) /Kids [{wide}7 0 R] >>")
            .Obj(7, $"<< /T (y) /Parent 6 0 R /Kids [{routes}] >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (z) /V (kept) /Rect [0 20 10 30] /P 3 0 R >>")
            .Obj(9, "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [0 0 10 10] /P 3 0 R >>")
            .Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var exported = Encoding.UTF8.GetString(await _forms.ExportDataAsync(pdf, FormDataFormat.Csv, ct));
        var reset = await _forms.ResetAndCalculateAsync(pdf, null, ct);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        Assert.Contains("kept", exported);
        Assert.Null(Assert.Single((await _forms.ReadAllWidgetsAsync(reset.Pdf, ct))[0], w => w.Name == "z").Value);
    }

    /// <summary>A field holding a value reached by many routes that do not enter it (it is
    /// at the walk's greatest depth) was written, or reset, once per route, each time through all its widgets: 10 000
    /// routes to a field of 30 000 widgets. It is written and reset once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFieldReachedByManyRoutes_IsWrittenAndResetOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        const int Chain = PdfTreeWalk.MaxDepth; // fields 10 .. 265, each the only kid of the one before
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [10 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [9 0 R] >>")
            .Obj(8, $"<< /FT /Tx /T (t) /V ({Secret}) /Kids [{string.Concat(Enumerable.Repeat("9 0 R ", 30_000))}] >>")
            .Obj(9, "<< /Type /Annot /Subtype /Widget /Parent 8 0 R /Rect [0 0 10 10] /P 3 0 R /AP << /N 7 0 R >> >>")
            .Stream(7, "/Type /XObject /Subtype /Form /BBox [0 0 10 10] ", $"BT /Helv 8 Tf 1 1 Td ({Secret}) Tj ET");
        for (var i = 0; i < Chain; i++)
            raw.Obj(10 + i, i + 1 < Chain
                ? $"<< /T (a) /Kids [{11 + i} 0 R] >>"
                : $"<< /T (a) /Kids [{string.Concat(Enumerable.Repeat("8 0 R ", 10_000))}] >>");
        var pdf = raw.Build(1);
        var name = string.Join(".", Enumerable.Repeat("a", Chain)) + ".t";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var filled = await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { [name] = "" }, ct);
        var reset = await _forms.ResetAndCalculateAsync(pdf, null, ct);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Empty(filled.NotFilled);
        Assert.False(RawPdf.Contains(filled.Pdf, Secret));
        Assert.False(RawPdf.Contains(reset.Pdf, Secret));
    }

    /// <summary>A widget with a /V of its own under a field with another. PDFium draws the
    /// field's value; the panel listed the widget's, and a write left the widget's in the file. Now the field's value is
    /// listed, the widget's own counts as a copy, and a write removes it.</summary>
    [Theory]
    [InlineData("field")]
    [InlineData("widget")]
    public async Task AWidgetsOwnValue_IsACopyAWriteRemoves(string holder)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 0 Tf 0 g) /NeedAppearances true >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>")
            .Stream(4, "", "BT /Helv 10 Tf 20 280 Td (Form) Tj ET")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Obj(6, $"<< /FT /Tx /T (name) /V ({(holder == "field" ? Secret : "")}) /DA (/Helv 14 Tf 0 g) /Kids [7 0 R] >>")
            .Obj(7, $"<< /Type /Annot /Subtype /Widget /Parent 6 0 R /V ({(holder == "widget" ? Secret : "")}) /Rect [20 100 280 140] /P 3 0 R /F 4 >>")
            .Build(1);
        var before = Assert.Single((await _forms.ReadAllWidgetsAsync(original, ct))[0]);
        Assert.Equal(holder == "field" ? Secret : "", before.Value);
        Assert.Equal(holder == "field", Dark(await WidgetPixelsAsync(original)) > 50); // PDFium draws the field's /V
        Assert.True(before.HoldsValueCopies);

        var edited = (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["name"] = "" }, ct)).Pdf;

        Assert.False(RawPdf.Contains(edited, Secret));
        var after = Assert.Single((await _forms.ReadAllWidgetsAsync(edited, ct))[0]);
        Assert.Equal("", after.Value);
        Assert.False(after.HoldsValueCopies);
    }

    /// <summary>A check box's widget that names the field as its /Parent without the field
    /// listing it in /Kids (PDFium finds widgets from the pages) kept its "on" state after a fill or a reset turned the
    /// box off.</summary>
    [Theory]
    [InlineData("fill")]
    [InlineData("reset")]
    public async Task ACheckBoxWidgetTheFieldDoesNotList_FollowsAFillAndAReset(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [7 0 R 8 0 R] >>")
            .Obj(6, "<< /FT /Btn /T (tick) /V /Yes /Kids [7 0 R] >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /AS /Yes /Rect [20 20 40 40] /P 3 0 R /AP << /N << /Yes 9 0 R /Off 10 0 R >> >> >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /AS /Yes /Rect [60 20 80 40] /P 3 0 R /AP << /N << /Yes 9 0 R /Off 10 0 R >> >> >>")
            .Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", "0 0 m 20 20 l S")
            .Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", "")
            .Build(1);
        Assert.Equal(["true", "true"], (await _forms.ReadAllWidgetsAsync(original, ct))[0].Select(w => w.Value));

        var edited = operation == "reset"
            ? (await _forms.ResetAndCalculateAsync(original, null, ct)).Pdf
            : (await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["tick"] = "false" }, ct)).Pdf;

        Assert.Equal(["false", "false"], (await _forms.ReadAllWidgetsAsync(edited, ct))[0].Select(w => w.Value));
    }

    /// <summary>An appearance or XFA data a write drops is gone from the file only when
    /// nothing else refers to it. Referred to from elsewhere (here a catalog entry), the write is kept and the result
    /// says the file may still hold it; deleting the field is refused. Not referred to: neither.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData(" /Extra 7 0 R", true)] // the old appearance
    [InlineData(" /Extra 8 0 R", true)] // the XFA datasets
    public async Task ADroppedCopyStillReferred_IsTold(string catalogExtra, bool retained)
    {
        var ct = TestContext.Current.CancellationToken;
        var original = Filled("text", xfa: true, catalogExtra);

        var result = await _forms.FillAndCalculateAsync(original, new Dictionary<string, string> { ["name"] = "" }, ct);

        Assert.Empty(result.NotFilled);
        Assert.Equal(retained, result.MayRetainRemovedData);
        Assert.Equal(retained, RawPdf.Contains(result.Pdf, Secret));
        var reset = await _forms.ResetAndCalculateAsync(original, null, ct);
        Assert.Equal(retained, reset.MayRetainRemovedData);
        if (catalogExtra.Contains("8 0 R"))
            await Assert.ThrowsAsync<FieldValueRetainedException>(() => _forms.DeleteWidgetsAsync(original, 0, [0], ct));
        else
            Assert.False(RawPdf.Contains(await _forms.DeleteWidgetsAsync(original, 0, [0], ct), Secret) && !retained);
    }

    /// <summary>A field "f" with 200 ancestors (/Parent) each holding a /V, whose /Kids also
    /// list the top of a binary DAG (18 levels, each node listing the next twice: 2^19 routes) ending at a field "k"
    /// whose /Parent chain is 255 dictionaries with no /FT or /V. Writing, resetting or recalculating "f" hands each
    /// ancestor's /V on: that walked each ancestor's /Kids again (100 000 visits each), every visit reading /FT, /Ff and
    /// the nearest /V up the 256-long chain: about 5·10^9 steps. "listed": the ancestors are the field's route from
    /// /Fields; "unlisted": only its /Parent chain (/Fields lists "f" itself, so a recalculation reaches it). Each
    /// operation finishes in a few seconds and no ancestor keeps the old value.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("listed", "fill")]
    [InlineData("listed", "reset")]
    [InlineData("unlisted", "fill")]
    [InlineData("unlisted", "reset")]
    [InlineData("unlisted", "recalc")]
    public async Task ManyValuedAncestorsOverAManyRouteTree_AreDetachedInBoundedTime(string shape, string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Ancestors = 200, Levels = 18, Chain = PdfTreeWalk.MaxDepth - 1;
        const int A = 100, F = A + Ancestors, Z = F + 1, D = 400, K = D + Levels, P = K + 1;
        var listed = shape == "listed";
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{Z} 0 R {(listed ? A : F)} 0 R] /CO [{F} 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R >>")
            .Obj(Z, "<< /FT /Tx /T (z) /V (5) >>")
            .Obj(F, $"<< /FT /Tx /T (f) /Parent {F - 1} 0 R " +
                    "/AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"z\"\\)\\);) >> >> >>")
            .Obj(K, $"<< /T (k) /Parent {P} 0 R >>");
        for (var i = 0; i < Ancestors; i++)
            raw.Obj(A + i, $"<< /T (a) /V ({Secret}) /Kids [{A + i + 1} 0 R {D} 0 R]" + (i > 0 ? $" /Parent {A + i - 1} 0 R" : "") + " >>");
        for (var j = 0; j < Levels; j++)
            raw.Obj(D + j, $"<< /T (d) /Kids [{D + j + 1} 0 R {D + j + 1} 0 R] >>");
        for (var c = 0; c < Chain; c++)
            raw.Obj(P + c, c + 1 < Chain ? $"<< /Parent {P + c + 1} 0 R >>" : "<< >>");
        var pdf = raw.Build(1);
        var name = listed ? string.Join(".", Enumerable.Repeat("a", Ancestors)) + ".f" : "f";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = operation switch
        {
            "reset" => await _forms.ResetAndCalculateAsync(pdf, [name], ct),
            "recalc" => await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["z"] = "6" }, ct),
            _ => await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { [name] = "7" }, ct),
        };

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{shape} {operation}: {elapsed.TotalMilliseconds:F0} ms");
        // ~1.5 s alone; 20 s leaves room for a loaded full-suite run while still failing the unbounded walk (>300 s).
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"{shape} {operation} took {elapsed}");
        Assert.Empty(result.NotFilled);
        if (operation == "recalc") Assert.Equal(1, result.Updated);
        Assert.False(RawPdf.Contains(result.Pdf, Secret)); // no ancestor keeps the old value
    }

    /// <summary>2 000 fields, each under a parent of its own with a /V, every parent's /Kids
    /// the same array of 500 000 unnamed entries. Each write, reset or recalculated total hands its parent's value on
    /// with a walk of that array: 10^9 entries for the pass. The pass's steps are capped: it finishes in a few seconds,
    /// and no parent keeps the old value.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("fill")]
    [InlineData("reset")]
    [InlineData("recalc")]
    public async Task ManyParentsSharingAHugeKidsArray_AreDetachedInBoundedTime(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Fields = 2_000, F = 10, P = F + Fields;
        var calc = "/AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"z\"\\)\\);) >> >>";
        var refs = string.Concat(Enumerable.Range(F, Fields).Select(n => $"{n} 0 R "));
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [7 0 R {refs}] /CO [{refs}] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R >>")
            .Obj(7, "<< /FT /Tx /T (z) /V (5) >>")
            .Obj(8, "<< /Subtype /Widget >>")
            .Obj(9, $"[{string.Concat(Enumerable.Repeat("8 0 R ", 500_000))}]");
        for (var i = 0; i < Fields; i++)
        {
            raw.Obj(F + i, $"<< /FT /Tx /T (f{i}) /Parent {P + i} 0 R {calc} >>");
            raw.Obj(P + i, $"<< /T (p) /V ({Secret}) /Kids 9 0 R >>");
        }
        var pdf = raw.Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = operation switch
        {
            "reset" => await _forms.ResetAndCalculateAsync(pdf, null, ct),
            "recalc" => await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["z"] = "6" }, ct),
            _ => await _forms.FillAndCalculateAsync(pdf, Enumerable.Range(0, Fields).ToDictionary(i => $"f{i}", _ => "7"), ct),
        };

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{operation}: {elapsed.TotalMilliseconds:F0} ms");
        // ~1.1 s alone, 5 s seen under full-suite load; 20 s still fails the unbounded walk (>300 s).
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"{operation} took {elapsed}");
        Assert.Empty(result.NotFilled);
        if (operation == "recalc") Assert.Equal(Fields, result.Updated);
        Assert.False(RawPdf.Contains(result.Pdf, Secret)); // no parent keeps the old value
    }

    private const string XfaData = "<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form>{0}</form></xfa:data></xfa:datasets>";

    /// <summary>A blank text field "name" (no /V, no appearance) of a hybrid XFA form
    /// counted as holding a copy merely because the form has XFA data, so the app wrote every blank field the user left,
    /// dropping all of the XFA. It counts only when the XFA data may hold a value of it: an element or attribute named as
    /// the field with text, any value when the template binds by reference, or XFA that cannot be read.</summary>
    [Theory]
    [InlineData("name", "<name/>", "", false)] // a blank form
    [InlineData("name", "<other>Kept</other><name> </name>", "", false)] // another field's value only
    [InlineData("name", "<name>SecretValue</name>", "", true)]
    [InlineData("name[0]", "<sub><name>SecretValue</name></sub>", "", true)] // an XFA index in the field's name
    [InlineData("name", "<entry name=\"SecretValue\"/>", "", true)] // held in an attribute
    [InlineData("name", "<other>SecretValue</other>", "<template><field name=\"name\"><bind match=\"dataRef\" ref=\"$.other\"/></field></template>", true)]
    [InlineData("name", "<other>SecretValue</other>", "<template><field name=\"name\"/></template>", false)]
    [InlineData("name", "<other>&undeclared;SecretValue</other>", "", true)] // not well-formed (before any value is read): counted
    [InlineData("name", "lzw", "", true)] // a filter not read: counted
    public async Task ABlankFieldOfAnXfaForm_HoldsACopyOnlyWhenTheXfaDataMayHoldItsValue(string partialName, string data, string template, bool holds)
    {
        var packets = data == "lzw" ? "(datasets) 9 0 R" : "(datasets) 8 0 R" + (template.Length > 0 ? " (template) 10 0 R" : "");
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /XFA [{packets}] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
            .Obj(6, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({partialName}) /Rect [20 100 280 140] /P 3 0 R >>")
            .Stream(8, "", string.Format(System.Globalization.CultureInfo.InvariantCulture, XfaData, data))
            .Stream(9, "/Filter /LZWDecode ", "unread", flate: false)
            .Stream(10, "", template);

        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(raw.Build(1), TestContext.Current.CancellationToken))[0]);

        Assert.Null(widget.Value);
        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>An appearance stream counted as a copy whatever it drew, so a blank field
    /// with the empty appearance forms are made with was written when left. An appearance counts only when one of its
    /// streams (/N, /R, /D) shows text (Tj, TJ, ', "), paints an XObject (Do) or an inline image (BI), or cannot be
    /// read; operators in strings and comments are not operators.</summary>
    [Theory]
    [InlineData("/N", "/Tx BMC EMC", false)]
    [InlineData("/N", "1 1 1 rg 0 0 260 40 re f 0 G 1 w 0.5 0.5 259 39 re S /Tx BMC q BT ET Q EMC", false)] // background, border, no text
    [InlineData("/N", "/Tx BMC % Tj Do\n(Tj) pop <54 6A> pop << /Do 1 >> pop EMC", false)]
    [InlineData("/N", "/Tx BMC BT /Helv 12 Tf 4 14 Td (SecretValue) Tj ET EMC", true)]
    [InlineData("/N", "BT /Helv 12 Tf [(Secret) -20 (Value)] TJ ET", true)]
    [InlineData("/N", "BT /Helv 12 Tf (SecretValue) ' ET", true)]
    [InlineData("/N", "BT /Helv 12 Tf 0 0 (SecretValue) \" ET", true)]
    [InlineData("/N", "q /Fm0 Do Q", true)]
    [InlineData("/N", "q BI /W 1 /H 1 /BPC 8 /CS /G ID \x00 EI Q", true)]
    [InlineData("/N", "lzw", true)] // a filter not read: counted
    [InlineData("/D", "BT /Helv 12 Tf (SecretValue) Tj ET", true)] // the empty /N aside, the down appearance shows it
    public async Task AnAppearance_IsACopyOnlyWhenItMayShowAValue(string key, string content, bool holds)
    {
        var ap = key == "/N" ? (content == "lzw" ? "/N 8 0 R" : "/N 7 0 R") : "/N 9 0 R /D 7 0 R";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Obj(6, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [20 100 280 140] /P 3 0 R /AP << {ap} >> >>")
            .Stream(7, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", content)
            .Stream(8, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Filter /LZWDecode ", "unread", flate: false)
            .Stream(9, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] ", "/Tx BMC EMC")
            .Build(1);

        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0]);

        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>A parent "p" whose direct /V is an array of 500 000 strings, with 50 000 named
    /// kids taking their value from it. A write, reset or recalculated total of one kid hands the value to the others:
    /// each got a whole copy of the array (10^10 strings, the memory filled). They now share one object for it: the file
    /// written holds the array once, the parent keeps no /V, and the operation finishes in seconds.</summary>
    [Theory(Timeout = 300_000)]
    [InlineData("fill")]
    [InlineData("reset")]
    [InlineData("recalc")]
    public async Task AParentsHugeValue_IsSharedByItsKidsNotCopiedForEach(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Kids = 50_000, Strings = 500_000, P = 10, K = 100;
        var value = "[(" + Secret + ") " + string.Concat(Enumerable.Repeat("(v) ", Strings - 1)) + "]";
        var kids = string.Concat(Enumerable.Range(K, Kids).Select(n => $"{n} 0 R "));
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [7 0 R {P} 0 R] /CO [{K} 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R >>")
            .Obj(7, "<< /FT /Tx /T (z) /V (5) >>")
            .Obj(P, $"<< /FT /Tx /T (p) /V {value} /Kids [{kids}] >>")
            .Obj(K, $"<< /T (k0) /Parent {P} 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"z\"\\)\\);) >> >> >>");
        for (var i = 1; i < Kids; i++) raw.Obj(K + i, $"<< /T (k{i}) /Parent {P} 0 R >>");
        var pdf = raw.Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = operation switch
        {
            "reset" => await _forms.ResetAndCalculateAsync(pdf, ["p.k0"], ct),
            "recalc" => await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["z"] = "6" }, ct),
            _ => await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["p.k0"] = "7" }, ct),
        };

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{operation}: {elapsed.TotalMilliseconds:F0} ms, {result.Pdf.Length} bytes (in: {pdf.Length})");
        Assert.True(elapsed < TimeSpan.FromSeconds(60), $"{operation} took {elapsed}"); // a copy per kid does not finish
        Assert.True(result.Pdf.Length < 2L * pdf.Length, $"{result.Pdf.Length} bytes"); // the array written once
        Assert.Empty(result.NotFilled);
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        var parent = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements.GetDictionary(1)!;
        Assert.False(parent.Elements.ContainsKey("/V")); // no parent keeps the old value
        var kidList = parent.Elements.GetArray("/Kids")!;
        var shared = Assert.IsType<PdfReference>(kidList.Elements.GetDictionary(1)!.Elements["/V"]);
        Assert.Equal(Strings, Assert.IsType<PdfArray>(shared.Value).Elements.Count);
        for (var i = 1; i < Kids; i++)
            Assert.Same(shared.Value, Assert.IsType<PdfReference>(kidList.Elements.GetDictionary(i)!.Elements["/V"]).Value);
        Assert.False(kidList.Elements.GetDictionary(0)!.Elements["/V"] is PdfReference { Value: PdfArray }); // the kid written
    }

    /// <summary>100 000 widgets on a page sharing one /AP of 100 000 entries, each an empty
    /// dictionary of states. The listing looked at every entry for every widget (10^10 steps; an empty state dictionary
    /// was never counted against the limit). Each /AP is looked at once, and every entry counts: the listing finishes in
    /// seconds and the appearance, past the limit, counts as a copy.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ASharedAppearanceOfManyEntries_IsListedInBoundedTime()
    {
        var ct = TestContext.Current.CancellationToken;
        const int Widgets = 100_000, Entries = 100_000;
        var annots = string.Concat(Enumerable.Range(0, Widgets).Select(n => $"<< /Subtype /Widget /FT /Tx /T (w{n}) /Rect [0 0 1 1] /AP 7 0 R >> "));
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Annots [{annots}] >>")
            .Obj(7, "<< " + string.Concat(Enumerable.Range(0, Entries).Select(n => $"/s{n} << >> ")) + ">>")
            .Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var widgets = (await _forms.ReadAllWidgetsAsync(pdf, ct))[0];

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{elapsed.TotalMilliseconds:F0} ms");
        Assert.True(elapsed < TimeSpan.FromSeconds(60), $"took {elapsed}");
        Assert.Equal(Widgets, widgets.Count);
        Assert.All(widgets, w => Assert.True(w.HoldsValueCopies));
    }

    /// <summary>An XFA datasets packet of 18 MB (past the 16 MiB budget stream
    /// values and appearances are read with) used that budget up: the XFA counted as unreadable (every field holding a
    /// copy), a text stream value after it listed as empty and every appearance as a copy. The XFA reads have a budget of
    /// their own.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ALargeXfa_DoesNotUseUpTheBudgetOfValuesAndAppearances()
    {
        var data = "<name/>" + string.Concat(Enumerable.Repeat("<p/>", 4_500_000));
        Assert.True(data.Length > MaxScriptBytes);
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 6 0 R 7 0 R] /XFA [(datasets) 8 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [5 0 R 6 0 R 7 0 R] >>")
            .Obj(5, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [20 100 280 140] /P 3 0 R >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (sv) /V 9 0 R /Rect [20 150 280 190] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (ap) /Rect [20 200 280 240] /P 3 0 R /AP << /N 10 0 R >> >>")
            .Stream(8, "", string.Format(System.Globalization.CultureInfo.InvariantCulture, XfaData, data))
            .Stream(9, "", Secret)
            .Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] ", "/Tx BMC EMC")
            .Build(1);

        var widgets = (await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0];

        Assert.False(widgets[0].HoldsValueCopies); // the XFA read: no value for "name"
        Assert.Equal(Secret, widgets[1].Value); // the stream value read
        Assert.False(widgets[2].HoldsValueCopies); // the empty appearance read
    }

    private const int MaxScriptBytes = 16 * 1024 * 1024;

    /// <summary>XFA data a blank field "name" did not count for: rich
    /// text (the field's element holds &lt;body&gt;&lt;p&gt;value&lt;/p&gt;&lt;/body&gt;: the text was credited to "p"
    /// only), a value in the form packet (a field not bound to data), a binding by reference written with a character
    /// reference (match="data&amp;#82;ef"), and a form packet inside one XDP stream. Each counts now; a form packet
    /// with no value does not.</summary>
    [Theory]
    [InlineData("<name><body xmlns=\"http://www.w3.org/1999/xhtml\"><p>SecretValue</p></body></name>", "", true)]
    [InlineData("<sub><name><body xmlns=\"http://www.w3.org/1999/xhtml\"><p>x<span>SecretValue</span></p></body></name></sub>", "", true)]
    [InlineData("<name/>", "form:<form xmlns=\"http://www.xfa.org/schema/xfa-form/2.8/\"><subform name=\"f\"><field name=\"other\"><value><text>SecretValue</text></value></field></subform></form>", true)]
    [InlineData("<name/>", "form:<form xmlns=\"http://www.xfa.org/schema/xfa-form/2.8/\" checksum=\"x\"><subform name=\"f\"><field name=\"name\"/></subform></form>", false)]
    [InlineData("<other>SecretValue</other>", "template:<template><field name=\"name\"><bind match=\"data&#82;ef\" ref=\"$.other\"/></field></template>", true)]
    [InlineData("<name/>", "xdp:<form xmlns=\"http://www.xfa.org/schema/xfa-form/2.8/\"><field name=\"name\"><value><text>SecretValue</text></value></field></form>", true)]
    [InlineData("<name/>", "xdp:<form xmlns=\"http://www.xfa.org/schema/xfa-form/2.8/\"><field name=\"name\"/></form>", false)]
    public async Task XfaDataOutsideTheFieldsElement_CountsAsACopy(string data, string other, bool holds)
    {
        var (kind, packet) = other.Length == 0 ? ("", "") : (other[..other.IndexOf(':')], other[(other.IndexOf(':') + 1)..]);
        var datasets = string.Format(System.Globalization.CultureInfo.InvariantCulture, XfaData, data);
        var xfa = kind switch
        {
            "form" => "[(datasets) 8 0 R (form) 10 0 R]",
            "template" => "[(template) 10 0 R (datasets) 8 0 R]",
            "xdp" => "11 0 R",
            _ => "[(datasets) 8 0 R]",
        };
        var pdf = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /XFA {xfa} >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [20 100 280 140] /P 3 0 R >>")
            .Stream(8, "", datasets)
            .Stream(10, "", packet)
            .Stream(11, "", $"<xdp:xdp xmlns:xdp=\"http://ns.adobe.com/xdp/\">{datasets}{packet}</xdp:xdp>")
            .Build(1);

        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0]);

        Assert.Null(widget.Value);
        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>The single widget of a page: a field "name" of <paramref name="field"/> (its type, flags, value, options)
    /// with an /AP /N drawing <paramref name="content"/>.</summary>
    private static byte[] WithAppearance(string field, string content) => new RawPdf()
        .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>")
        .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
        .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
        .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        .Obj(6, $"<< /Type /Annot /Subtype /Widget {field} /T (name) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>")
        .Stream(7, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", content)
        .Build(1);

    /// <summary>An appearance filling its box with a pattern (a tiling pattern
    /// can draw text) or painting a shading counted as empty. A pattern set with scn/SCN (a name operand) and sh count; a
    /// plain colour set with scn does not.</summary>
    [Theory]
    [InlineData("q /Pattern cs /P0 scn 0 0 260 40 re f Q", true)]
    [InlineData("q /Pattern CS /P0 SCN 0 0 260 40 re S Q", true)]
    [InlineData("q /CS1 cs 0.5 /P0 scn 0 0 260 40 re f Q", true)] // an uncoloured pattern: components, then its name
    [InlineData("q /Sh0 sh Q", true)]
    [InlineData("q /CS0 cs 0 0 0 scn 0 0 260 40 re f Q", false)] // a colour
    [InlineData("q /CS0 CS 1 0 0 SCN 0 0 260 40 re S Q", false)]
    public async Task AnAppearancePaintingAPatternOrAShading_IsACopy(string content, bool holds)
    {
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(WithAppearance("/FT /Tx", content), TestContext.Current.CancellationToken))[0]);

        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>A list box with no value and nothing selected whose appearance draws its options
    /// with Tj (as viewers draw a list box) counted as holding a copy, so tabbing through blank list boxes wrote each. Text
    /// drawing only its options (shown or exported, literal, hex or escaped) is no copy; any other text is, and so is a
    /// combo box drawing an option (its value shown), or a list box with a value or selected indices.</summary>
    [Theory]
    [InlineData("/FT /Ch /Opt [(Alpha) (Beta)]", "/Tx BMC BT /Helv 12 Tf 2 26 Td (Alpha) Tj 0 -14 Td (Beta) Tj ET EMC", false)]
    [InlineData("/FT /Ch /V () /Opt [[(a) (Alpha)] [(b) (Beta)]]", "BT /Helv 12 Tf (Alpha) Tj <42657461> Tj (Al\\160ha) ' ET", false)]
    [InlineData("/FT /Ch /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf [(Al) -20 (pha)] TJ ET", false)]
    [InlineData("/FT /Ch /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf (Alpha) Tj (SecretValue) Tj ET", true)]
    [InlineData("/FT /Ch /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf (Alpha) Tj ET q /Fm0 Do Q", true)]
    [InlineData("/FT /Ch /Ff 131072 /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf (Alpha) Tj ET", true)] // a combo box: its value
    [InlineData("/FT /Ch /I [0] /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf (Alpha) Tj (Beta) Tj ET", true)]
    [InlineData("/FT /Ch /V (Alpha) /Opt [(Alpha) (Beta)]", "BT /Helv 12 Tf (Alpha) Tj (Beta) Tj ET", true)]
    [InlineData("/FT /Ch /Opt [(Alpha) /Beta]", "BT /Helv 12 Tf (Alpha) Tj ET", true)] // an option not a string: unsure
    [InlineData("/FT /Tx", "BT /Helv 12 Tf (Alpha) Tj ET", true)]
    public async Task ABlankListBoxDrawingItsOptions_HoldsNoCopy(string field, string content, bool holds)
    {
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(WithAppearance(field, content), TestContext.Current.CancellationToken))[0]);

        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>A field "b" whose /Parent chain is 300 long, /FT /Tx at its top
    /// (beyond the 256 read), and a field "a" joining that chain 200 below its top. Asked for "b" first, the memo noted
    /// "no type" for the whole chain read, so "a" lost its type: a reset or an export skipped it while the listing showed
    /// its value. Only what is certain is noted: "a" is reset and exported. Asked for "a" first ("a-first"), "b" took
    /// the type noted for the chain though it is beyond its reach (the listing reads none): it is not exported.</summary>
    [Theory]
    [InlineData("reset", "b-first")]
    [InlineData("export", "b-first")]
    [InlineData("export", "a-first")]
    public async Task AFieldJoiningALongChainLower_KeepsItsType(string operation, string order)
    {
        var ct = TestContext.Current.CancellationToken;
        const int C = 100, Common = 200, B = 400, Private = 100, A = 600;
        var raw = new RawPdf()
            .Obj(1, order == "b-first"
                ? $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{B} 0 R {A} 0 R] >> >>"
                : $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{A} 0 R {B} 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R >>")
            .Obj(A, $"<< /T (a) /V ({Secret}) /Parent {C} 0 R >>");
        for (var i = 0; i < Common; i++) // C (nearest to "a") .. C + 199 (the top, with /FT)
            raw.Obj(C + i, i + 1 < Common ? $"<< /Parent {C + i + 1} 0 R >>" : "<< /FT /Tx >>");
        raw.Obj(B, $"<< /T (b) /V (OtherValue) /Parent {B + 1} 0 R >>");
        for (var i = 1; i < Private; i++)
            raw.Obj(B + i, $"<< /Parent {(i + 1 < Private ? B + i + 1 : C)} 0 R >>");
        var pdf = raw.Build(1);
        var listed = await _forms.ReadFieldsAsync(pdf, ct);
        Assert.Equal(2, listed.Count);

        if (operation == "reset")
        {
            Assert.False(RawPdf.Contains((await _forms.ResetAndCalculateAsync(pdf, ["a"], ct)).Pdf, Secret));
            return;
        }
        var csv = Encoding.UTF8.GetString(await _forms.ExportDataAsync(pdf, FormDataFormat.Csv, ct));
        Assert.Contains(Secret, csv);
        Assert.DoesNotContain("OtherValue", csv); // "b" has no type within reach
    }

    /// <summary>A parent "p" holding /V with a named kid "a" and unnamed widget kids drawing
    /// the parent's value ("parent": in its /Kids and on the page, in its /Kids only, and one the page lists with /Parent p
    /// only), or a field "q" between
    /// them with no /V of its own ("above": its unnamed widget drew the top's value). Writing or resetting "a" took the
    /// parent's /V away but left those appearances: the value stayed in the file and was drawn. They go too.</summary>
    [Theory]
    [InlineData("parent", "fill")]
    [InlineData("parent", "reset")]
    [InlineData("above", "fill")]
    [InlineData("above", "reset")]
    public async Task UnnamedWidgetsOfAParentsValue_DoNotKeepIt(string shape, string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var above = shape == "above";
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [10 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [11 0 R 12 0 R 14 0 R] >>")
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Obj(10, above
                ? $"<< /FT /Tx /T (p) /V ({Secret}) /Kids [16 0 R] >>"
                : $"<< /FT /Tx /T (p) /V ({Secret}) /Kids [11 0 R 12 0 R 17 0 R] >>")
            .Obj(16, "<< /T (q) /Parent 10 0 R /Kids [11 0 R 12 0 R 17 0 R] >>")
            .Obj(17, $"<< /Type /Annot /Subtype /Widget /Parent {(above ? 16 : 10)} 0 R /Rect [20 250 280 290] /AP << /N 18 0 R >> >>") // on no page
            .Stream(18, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", $"BT /Helv 12 Tf 0 -14 Td ({Secret}) Tj ET")
            .Obj(11, $"<< /Type /Annot /Subtype /Widget /T (a) /Parent {(above ? 16 : 10)} 0 R /Rect [20 100 280 140] /P 3 0 R >>")
            .Obj(12, $"<< /Type /Annot /Subtype /Widget /Parent {(above ? 16 : 10)} 0 R /Rect [20 150 280 190] /P 3 0 R /AP << /N 13 0 R >> >>")
            .Stream(13, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", $"BT /Helv 12 Tf ({Secret}) Tj ET")
            .Obj(14, $"<< /Type /Annot /Subtype /Widget /Parent {(above ? 16 : 10)} 0 R /Rect [20 200 280 240] /P 3 0 R /AP << /N 15 0 R >> >>")
            .Stream(15, "/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", $"BT /Helv 12 Tf [({Secret})] TJ ET");
        var pdf = raw.Build(1);
        var name = above ? "p.q.a" : "p.a";

        var result = operation == "reset"
            ? await _forms.ResetAndCalculateAsync(pdf, [name], ct)
            : await _forms.FillAndCalculateAsync(pdf, new Dictionary<string, string> { [name] = "7" }, ct);

        Assert.Empty(result.NotFilled);
        Assert.False(RawPdf.Contains(result.Pdf, Secret));
        Assert.All((await _forms.ReadAllWidgetsAsync(result.Pdf, ct))[0], w => Assert.False(w.HoldsValueCopies));
    }

    /// <summary>100 000 blank list boxes whose appearance (one, shared) shows
    /// a 1 000 000-character string. Each list box looked the string up among its options again: the limit counted
    /// strings, not characters (10^11 character steps). "shared": one /Opt array for all, holding that string, looked up
    /// once (the string is an option: no copy). "own": an /Opt array each, without it: the characters looked up are
    /// charged, and past the limit the appearance counts as a copy (it does anyway: the string is no option).</summary>
    [Theory(Timeout = 300_000)]
    [InlineData("shared")]
    [InlineData("own")]
    public async Task ManyBlankListBoxesShowingALongOption_AreListedInBoundedTime(string opt)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Widgets = 100_000;
        var option = new string('x', 1_000_000);
        var annots = string.Concat(Enumerable.Range(0, Widgets).Select(n =>
            $"<< /Subtype /Widget /FT /Ch /T (w{n}) /Opt {(opt == "shared" ? "8 0 R" : "[(Alpha)]")} /Rect [0 0 1 1] /AP 7 0 R >> "));
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Annots [{annots}] >>")
            .Obj(7, "<< /N 10 0 R >>")
            .Obj(8, $"[({option})]")
            .Stream(10, "/Type /XObject /Subtype /Form /BBox [0 0 1 1] ", $"BT ({option}) Tj ET")
            .Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var widgets = (await _forms.ReadAllWidgetsAsync(pdf, ct))[0];

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{elapsed.TotalMilliseconds:F0} ms");
        Assert.True(elapsed < TimeSpan.FromSeconds(30), $"took {elapsed}");
        Assert.Equal(Widgets, widgets.Count);
        if (opt == "shared") Assert.All(widgets, w => Assert.False(w.HoldsValueCopies));
        else Assert.All(widgets, w => Assert.True(w.HoldsValueCopies));
    }

    /// <summary>XFA data nested deeper than 256 elements, or an element with more than 1024
    /// attributes, was read to the end (8 million levels in 24 MiB: a node kept per level). Past either limit the XFA
    /// counts as unreadable: every field holds a copy. Within them it is read as before.</summary>
    [Theory]
    [InlineData(200, 0, false)]
    [InlineData(100_000, 0, true)]
    [InlineData(0, 1000, false)]
    [InlineData(0, 2000, true)]
    public async Task AnXfaPastItsDepthOrAttributeLimit_CountsAsUnreadable(int depth, int attributes, bool holds)
    {
        var nested = string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));
        var many = "<b " + string.Concat(Enumerable.Range(0, attributes).Select(n => $"x{n}=\"\" ")) + "/>";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /XFA [(datasets) 8 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [20 100 280 140] /P 3 0 R >>")
            .Stream(8, "", string.Format(System.Globalization.CultureInfo.InvariantCulture, XfaData, "<name/>" + nested + many))
            .Build(1);

        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0]);

        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>A blank list box whose appearance marks a line as selected, as viewers draw the
    /// chosen option (a filled area behind it, or its text in another colour), counted as no copy, as it draws only
    /// options: leaving it no longer cleaned it. Such marks count (fail-safe); options drawn alike do not.</summary>
    [Theory]
    [InlineData("0.6 0.75 0.86 rg 1 3 258 14 re f BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 0 -14 Td (Beta) Tj ET", true)]
    [InlineData("0.6 0.75 0.86 rg 1 3 258 14 re F BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 0 -14 Td (Beta) Tj ET", true)]
    [InlineData("BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 1 g 0 -14 Td (Beta) Tj ET", true)] // the chosen one in white
    [InlineData("q 1 g BT /Helv 12 Tf (Alpha) Tj ET Q BT /Helv 12 Tf (Beta) Tj ET", true)]
    [InlineData("BT /Helv 12 Tf 0 g (Alpha) Tj 3 Tr (Beta) Tj ET", true)]
    [InlineData("BT /Helv 12 Tf 0 g (Alpha) Tj 0  g (Beta) Tj ET", false)] // the same colour again
    [InlineData("q 1 g Q BT /Helv 12 Tf (Alpha) Tj (Beta) Tj ET", false)] // a colour set and restored
    [InlineData("0 G 0.5 0.5 259 39 re S BT /Helv 12 Tf 0 g (Alpha) Tj 0 -14 Td (Beta) Tj ET", false)] // a border stroked
    public async Task ABlankListBoxMarkingALine_HoldsACopy(string content, bool holds)
    {
        var widget = Assert.Single((await _forms.ReadAllWidgetsAsync(WithAppearance("/FT /Ch /Opt [(Alpha) (Beta)]", content),
            TestContext.Current.CancellationToken))[0]);

        Assert.Equal(holds, widget.HoldsValueCopies);
    }

    /// <summary>An appearance setting a fill "colour" of almost 1 MiB (a
    /// string operand of g), then showing 256 empty strings. Each text operator built the look (fill, rendering mode,
    /// graphics state) as one string and compared it with the first: 256 MiB of characters per appearance. Each
    /// operation setting a look is numbered once; text operators compare numbers. The look is one: no mark.</summary>
    [Fact]
    public void TextShownUnderAHugeColour_IsReadInLinearWork()
    {
        var content = HugeColourAppearance();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (var n = 0; n < 16; n++)
            Assert.False(PdfFormService.ShownBy(Encoding.Latin1.GetBytes(content)).Marks);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"{watch.Elapsed.TotalMilliseconds:F0} ms, {allocated >> 20} MiB");
        Assert.True(allocated < 1L << 30, $"allocated {allocated >> 20} MiB"); // 16 x 256 looks of 2 MiB each: 8 GiB
    }

    /// <summary>16 blank list boxes, each with its own such appearance,
    /// listed in bounded time.</summary>
    [Fact(Timeout = 300_000)]
    public async Task BlankListBoxesShowingTextUnderAHugeColour_AreListedInBoundedTime()
    {
        const int Widgets = 16;
        var appearance = HugeColourAppearance();
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [" + string.Concat(Enumerable.Range(0, Widgets).Select(n =>
                $"<< /Subtype /Widget /FT /Ch /T (w{n}) /Opt [(Alpha)] /Rect [0 0 1 1] /AP << /N {10 + n} 0 R >> >> ")) + "] >>");
        for (var n = 0; n < Widgets; n++) raw.Stream(10 + n, "/Type /XObject /Subtype /Form /BBox [0 0 1 1] ", appearance);
        var pdf = raw.Build(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var widgets = (await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0];

        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"{elapsed.TotalMilliseconds:F0} ms");
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"took {elapsed}");
        Assert.Equal(Widgets, widgets.Count);
        Assert.All(widgets, w => Assert.False(w.HoldsValueCopies)); // blank strings drawn in one look: options only
    }

    /// <summary>A fill colour operand of 1 MiB less 4 KiB (16 such streams fit the appearance budget of a
    /// pass, each its own limit), then 256 empty strings shown.</summary>
    private static string HugeColourAppearance() =>
        "(" + new string('x', (1 << 20) - 4096) + ") g BT " + string.Concat(Enumerable.Repeat("()Tj ", 256)) + "ET";

    /// <summary>An XFA element with 3 000 000 attributes (24 MB, within a packet's limit).
    /// The reader read and checked every attribute for duplicates before their count was looked at (about 0.5 GB). A
    /// start tag holding more than 1024 attributes is now refused by one scan before the reader runs: the XFA counts as
    /// unreadable (every field holds a copy).</summary>
    [Fact(Timeout = 300_000)]
    public async Task AnXfaTagWithMillionsOfAttributes_IsRefusedBeforeItIsRead()
    {
        const int Attributes = 3_000_000;
        const string Letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var tag = new StringBuilder("<b");
        for (var n = 0; n < Attributes; n++)
        {
            tag.Append(' ');
            for (var v = n; ; v /= Letters.Length)
            {
                tag.Append(Letters[v % Letters.Length]);
                if (v < Letters.Length) break;
            }
            tag.Append("=''");
        }
        var xml = string.Format(System.Globalization.CultureInfo.InvariantCulture, XfaData, "<name/>" + tag.Append("/>"));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.False(PdfFormService.CollectXfa(xml, new PdfFormService.XfaValues()));

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"{xml.Length} chars: {watch.Elapsed.TotalMilliseconds:F0} ms, {allocated >> 20} MiB");
        Assert.True(allocated < 16L << 20, $"allocated {allocated >> 20} MiB");

        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /XFA [(datasets) 8 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /Annots [6 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [20 100 280 140] /P 3 0 R >>")
            .Stream(8, "", xml)
            .Build(1);
        Assert.True(Assert.Single((await _forms.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken))[0]).HoldsValueCopies);
    }

    /// <summary>The scan counts attributes as XML reads them: an equals sign in a quoted
    /// value, a comment, a CDATA section or a processing instruction is none; a '>' or a quote inside a value does not
    /// end the tag or hide the attributes after it.</summary>
    [Theory]
    [InlineData("<b x='a=b'/>", 0, false)]
    [InlineData("<!-- {0} --><b/>", 1025, false)]
    [InlineData("<![CDATA[ {0} ]]><b/>", 1025, false)]
    [InlineData("<?pi {0}?><b/>", 1025, false)]
    [InlineData("<b q='>\"' {0}/>", 1025, true)]
    [InlineData("<!-- ' --><b {0}/>", 1025, true)]
    [InlineData("<![CDATA[ ' ]]><b {0}/>", 1025, true)]
    [InlineData("<?pi ' ?><b {0}/>", 1025, true)]
    [InlineData("<b {0}/>", 1024, false)]
    [InlineData("<b {0}/>", 1025, true)]
    public void AnXfaTagsAttributes_AreCountedAsXmlReadsThem(string shape, int attributes, bool refused)
    {
        var xml = string.Format(System.Globalization.CultureInfo.InvariantCulture, shape,
            string.Concat(Enumerable.Range(0, attributes).Select(n => $"x{n}=\"=\" ")));

        Assert.Equal(refused, PdfFormService.XfaTagTooWide(xml));
    }

    /// <summary>The field's box (points [20 100 280 140], 1 pixel per point), as grey levels.</summary>
    private async Task<byte[]> WidgetPixelsAsync(byte[] pdf)
    {
        var page = await _renderer.RenderPageAsync(pdf, 0, 72, TestContext.Current.CancellationToken);
        var pixels = new List<byte>();
        for (var y = page.Height - 140; y < page.Height - 100; y++)
            for (var x = 20; x < 280; x++)
            {
                var i = y * page.Stride + x * 4;
                pixels.Add((byte)((page.Bgra[i] + page.Bgra[i + 1] + page.Bgra[i + 2]) / 3));
            }
        return [.. pixels];
    }

    private static int Dark(byte[] pixels) => pixels.Count(p => p < 128);

    /// <summary>The file without /NeedAppearances (the key renamed, same length: the offsets stay valid), as a viewer that
    /// draws the stored appearances sees it.</summary>
    private static byte[] WithoutNeedAppearances(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/NeedAppearances true", text);
        return Encoding.Latin1.GetBytes(text.Replace("/NeedAppearances true", "/NeedAppearance0 true"));
    }
}
