using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Find and replace refuses a page whose old text it cannot take out of the content as PDFium reads it, instead of
/// painting a white box over text that would still extract: text in a font without widths (a standard-14 font without
/// metrics: its glyph advances are not known), and an inline image whose end can't be told as PDFium tells it (filtered
/// data, CCITT among them, or data holding "EI"). The page is left exactly as it was and reported; other pages are
/// replaced. As object editing refuses (PdfObjectEditServiceTests.Delete_TextInAFontWithoutWidths_IsRefused).
/// </summary>
public class FindReplaceRefusalTests
{
    private readonly PdfTextEditService _sut = new();

    public FindReplaceRefusalTests() =>
        PdfSharp.Fonts.GlobalFontSettings.FontResolver ??= new BundledFontResolver(); // the new text is typed in Arial

    /// <summary>"plain words" in /F2 (Helvetica with widths) at 20,120.</summary>
    private const string WithWidths = "BT /F2 12 Tf 20 120 Td (plain words) Tj ET\n";

    /// <summary>"plain words" in /F1 (Helvetica without widths) at 20,120.</summary>
    private const string WithoutWidths = "BT /F1 12 Tf 20 120 Td (plain words) Tj ET\n";

    /// <summary>Replaces "plain words" (at 20,120 on a 400x400 page) by "other".</summary>
    private static TextReplacement PlainWords(int page) => new()
    {
        PageIndex = page,
        Covers = [new PdfRect(18 / 400.0, 266 / 400.0, 88 / 400.0, 282 / 400.0)],
        NewText = "other",
        OriginalText = "plain words",
    };

    /// <summary>400x400 pages showing <paramref name="contents"/>; /F1 is Helvetica without widths, /F2 with them.</summary>
    private static byte[] Pages(params string[] contents)
    {
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Obj(2, $"<< /Type /Pages /Kids [{string.Join(" ", contents.Select((_, i) => $"{20 + 2 * i} 0 R"))}] /Count {contents.Length} >>")
            .Obj(10, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
            .Obj(11, $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 126 /Widths [{string.Concat(Enumerable.Repeat("500 ", 95))}] >>");
        for (var i = 0; i < contents.Length; i++)
            raw.Obj(20 + 2 * i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents {21 + 2 * i} 0 R " +
                                "/Resources << /Font << /F1 10 0 R /F2 11 0 R >> >> >>")
               .Stream(21 + 2 * i, "", contents[i]);
        return raw.BuildClassic(1);
    }

    private static string Content(byte[] pdf, int page)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return Encoding.Latin1.GetString(doc.Pages[page].Contents.CreateSingleContent().Stream.UnfilteredValue);
    }

    [Fact]
    public async Task TextInAFontWithoutWidths_RefusesThePage_AndChangesNothing()
    {
        var pdf = Pages(WithoutWidths);

        var result = await _sut.ApplyReplacementsAsync(pdf, [PlainWords(0)], TestContext.Current.CancellationToken);

        Assert.Equal([0], result.RefusedPages);
        Assert.Equal(0, result.Replaced);
        Assert.Same(pdf, result.Pdf); // not covered with a white box: the page is as it was
    }

    [Fact]
    public async Task ARefusedPage_IsLeftAsItWas_AndTheOthersAreReplaced()
    {
        var pdf = Pages(WithoutWidths, WithWidths);

        var result = await _sut.ApplyReplacementsAsync(pdf, [PlainWords(0), PlainWords(1)], TestContext.Current.CancellationToken);

        Assert.Equal([0], result.RefusedPages);
        Assert.Equal(1, result.Replaced);
        Assert.Equal(Content(pdf, 0), Content(result.Pdf, 0));
        Assert.DoesNotContain("plain words", Content(result.Pdf, 1));
        Assert.Contains("plain words", await new PdfTextExtractor().ExtractTextAsync(result.Pdf, 0));
        Assert.DoesNotContain("plain words", await new PdfTextExtractor().ExtractTextAsync(result.Pdf, 1));
    }

    [Fact]
    public async Task TextInAFontWithoutWidths_ElsewhereOnThePage_DoesNotRefuseIt()
    {
        // Its glyphs are not edited and the text replaced is in a font with widths: every glyph replaced is taken out.
        var pdf = Pages("BT /F1 12 Tf 20 300 Td (other line) Tj ET\n" + WithWidths);

        var result = await _sut.ApplyReplacementsAsync(pdf, [PlainWords(0)], TestContext.Current.CancellationToken);

        Assert.Empty(result.RefusedPages);
        Assert.Equal(1, result.Replaced);
        Assert.DoesNotContain("plain words", Content(result.Pdf, 0));
        Assert.Contains("other line", Content(result.Pdf, 0));
    }

    [Theory]
    // CCITT data: PDFium decodes it to find where it ends.
    [InlineData("BI /W 8 /H 2 /BPC 1 /IM true /F /CCF /DP << /K -1 /Columns 8 >> ID ÿEI \u0001 EI\n")]
    // Any filter: the same.
    [InlineData("BI /W 1 /H 1 /CS /G /BPC 8 /F /AHx ID 41> EI\n")]
    // Unfiltered data holding a delimited EI: another reader may stop there.
    [InlineData("BI /W 4 /H 1 /CS /G /BPC 8 ID  EI EI\n")]
    // No colour space and no image mask: its size can't be told.
    [InlineData("BI /W 1 /H 1 /BPC 8 /CS /Unknown ID a EI\n")]
    public async Task AnInlineImageWhoseEndCannotBeTold_RefusesThePage(string image)
    {
        var pdf = Pages("q 10 0 0 10 300 300 cm " + image + "Q\n" + WithWidths);

        var result = await _sut.ApplyReplacementsAsync(pdf, [PlainWords(0)], TestContext.Current.CancellationToken);

        Assert.Equal([0], result.RefusedPages);
        Assert.Same(pdf, result.Pdf);
    }

    [Fact]
    public async Task AnInlineImageOfAKnownSize_IsSkippedAsPdfiumSkipsIt()
    {
        // Three bytes of data that look like a string and an operator: PDFium skips W × H × components bytes.
        var pdf = Pages("q 10 0 0 10 300 300 cm BI /W 3 /H 1 /CS /G /BPC 8 ID (a) EI Q\n" + WithWidths);

        var result = await _sut.ApplyReplacementsAsync(pdf, [PlainWords(0)], TestContext.Current.CancellationToken);

        Assert.Empty(result.RefusedPages);
        Assert.Equal(1, result.Replaced);
        var content = Content(result.Pdf, 0);
        Assert.DoesNotContain("plain words", content);
        Assert.Contains("ID (a) EI", content);
    }
}
