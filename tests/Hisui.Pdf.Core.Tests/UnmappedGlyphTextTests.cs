using Hisui.Pdf.Core.Services;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Text drawn with an embedded Identity-H font that has no /ToUnicode: PDFium only knows the glyph ids, so the
/// characters come from the embedded font program (copying such text used to give "VL ULFRUGD" for "si ricorda").
/// </summary>
public class UnmappedGlyphTextTests
{
    private const string Line = "si ricorda che questa cooperativa non gode dell'art. 11 del dpr 601-1973 (esenzione è già così)";

    private static byte[] PdfWithoutToUnicode()
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        using (var gfx = XGraphics.FromPdfPage(page))
            gfx.DrawString(Line, new XFont("Arial", 10, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode)), XBrushes.Black, new XPoint(40, 100));
        using var ms = new MemoryStream();
        doc.Save(ms);

        using var reopened = PdfReader.Open(new MemoryStream(ms.ToArray()), PdfDocumentOpenMode.Modify);
        var removed = 0;
        foreach (var obj in reopened.Internals.GetAllObjects())
            if (obj is PdfDictionary d && d.Elements.GetName("/Type") == "/Font" && d.Elements.ContainsKey("/ToUnicode"))
            {
                d.Elements.Remove("/ToUnicode");
                removed++;
            }
        Assert.True(removed > 0);
        using var output = new MemoryStream();
        reopened.Save(output);
        return output.ToArray();
    }

    [Fact]
    public async Task Words_come_from_the_embedded_font_when_there_is_no_ToUnicode()
    {
        var words = await new PdfTextExtractor().ExtractWordsAsync(PdfWithoutToUnicode(), 0, TestContext.Current.CancellationToken);
        Assert.Equal(Line, string.Join(' ', words.Select(w => w.Text)));
    }

    [Fact]
    public async Task Page_text_comes_from_the_embedded_font_when_there_is_no_ToUnicode()
    {
        var text = await new PdfTextExtractor().ExtractTextAsync(PdfWithoutToUnicode(), 0, TestContext.Current.CancellationToken);
        Assert.Equal(Line, text.Trim());
    }

    [Fact]
    public void Standard_Macintosh_glyph_order_is_complete()
    {
        Assert.Equal(258, SfntGlyphUnicode.MacGlyphNames.Length);
        Assert.Equal('s', SfntGlyphUnicode.MacGlyphUnicode(Array.IndexOf(SfntGlyphUnicode.MacGlyphNames, "s")));
        Assert.Equal('s', SfntGlyphUnicode.MacGlyphUnicode('V')); // the shift of the bug report: code 'V' is glyph 's'
        Assert.Equal(0x111, SfntGlyphUnicode.MacGlyphUnicode(257));
        Assert.Equal(0xE8, SfntGlyphUnicode.NameToUnicode("egrave"));
        Assert.Equal(0x20AC, SfntGlyphUnicode.NameToUnicode("uni20AC"));
        Assert.Equal('a', SfntGlyphUnicode.NameToUnicode("a.sc"));
    }

    [Fact]
    public void A_full_font_maps_glyphs_through_its_cmap()
    {
        var font = new BundledFontResolver().GetFont("LiberationSans-Regular")!;
        var map = SfntGlyphUnicode.Read(font);
        Assert.NotNull(map);
        Assert.Equal('s', map[86]);
        Assert.Equal('è', map[170]); // Liberation goes on in Latin-1 order past ASCII
    }

    [Fact]
    public void What_is_no_font_program_gives_no_map()
    {
        Assert.Null(SfntGlyphUnicode.Read([]));
        Assert.Null(SfntGlyphUnicode.Read("not a font at all"u8));
        Assert.Null(SfntGlyphUnicode.Read([0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0x63, 0x6D, 0x61, 0x70])); // truncated table directory
    }
}
