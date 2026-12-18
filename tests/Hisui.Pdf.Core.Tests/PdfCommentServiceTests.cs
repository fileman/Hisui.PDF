using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfCommentServiceTests
{
    private readonly PdfCommentService _sut = new();

    [Fact]
    public async Task AddReplyEditMoveDelete_RoundTrip()
    {
        var pdf = PdfFixtureBuilder.Create(2);
        pdf = await _sut.AddCommentAsync(pdf, 1, PdfRect.FromLTWH(0.2, 0.3, 0, 0), "Controllare", "Ada");

        var c = Assert.Single(await _sut.ReadCommentsAsync(pdf));
        Assert.Equal((1, "Text", "Controllare", "Ada"), (c.PageIndex, c.Subtype, c.Text, c.Author));
        Assert.Equal(0.2, c.Rect.Left, 3);

        pdf = await _sut.ReplyAsync(pdf, 1, c.AnnotIndex, "Fatto", "Bob");
        pdf = await _sut.SetTextAsync(pdf, 1, c.AnnotIndex, "Controllare totale");
        pdf = await _sut.MoveAsync(pdf, 1, c.AnnotIndex, 0.1, 0.05);

        var all = await _sut.ReadCommentsAsync(pdf);
        Assert.Equal(2, all.Count);
        Assert.Equal("Controllare totale", all[0].Text);
        Assert.Equal(0.3, all[0].Rect.Left, 3);
        Assert.Equal(0.35, all[0].Rect.Top, 3);
        Assert.Equal(all[0].AnnotIndex, all[1].InReplyTo);
        Assert.NotEmpty(await new PdfiumRenderer().RenderPageToPngAsync(pdf, 1, 72));

        pdf = await _sut.DeleteAsync(pdf, 1, c.AnnotIndex);
        Assert.Empty(await _sut.ReadCommentsAsync(pdf)); // the reply goes with it
    }

    /// <summary>A comment placed on selected text lands at that text on a page whose rendered box (the CropBox, or a
    /// MediaBox away from the origin) is not the MediaBox from (0, 0): text is measured in the rendered box, and the note
    /// was mapped over the MediaBox, so it showed off the text or off the page.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommentOnText_LandsAtTheText_WhenTheRenderedBoxIsNotTheMediaBoxAtTheOrigin(bool offsetMediaBox)
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        byte[] pdf;
        using (var doc = new PdfSharp.Pdf.PdfDocument())
        {
            var page = doc.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            using (var gfx = XGraphics.FromPdfPage(page))
                gfx.DrawString("Selected words here", new XFont("Arial", 14), XBrushes.Black, new XPoint(70, 120));
            if (offsetMediaBox) // the same page with its user space shifted: ShiftContent moves the content with it
                page.Elements.SetRectangle("/MediaBox", new PdfSharp.Pdf.PdfRectangle(new XPoint(100, 200), new XPoint(695, 1042)));
            else
                page.CropBox = new PdfSharp.Pdf.PdfRectangle(new XPoint(40, 40), new XPoint(500, 760));
            using var ms = new MemoryStream();
            doc.Save(ms);
            pdf = ms.ToArray();
        }
        if (offsetMediaBox) pdf = ShiftContent(pdf, 100, 200);

        var words = await new PdfTextExtractor().ExtractWordsAsync(pdf, 0);
        var at = PdfRect.FromLTWH(words.Max(w => w.BoundingBox.Right), words[0].BoundingBox.Top, 0, 0);
        pdf = await _sut.AddCommentAsync(pdf, 0, at, "on the text", "Ada");

        // Where the note is in user space, against where the text is: just right of the line's end, at its top.
        using var read = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var rect = read.Pages[0].Elements.GetArray("/Annots")!.Elements.OfType<PdfSharp.Pdf.Advanced.PdfReference>()
            .Select(r => (PdfSharp.Pdf.PdfDictionary)r.Value).Single().Elements.GetRectangle("/Rect");
        var (x0, yTop, w, h) = offsetMediaBox ? (100.0, 1042.0, 595.0, 842.0) : (40.0, 760.0, 460.0, 720.0);
        Assert.Equal(x0 + at.Left * w, rect.X1, 1);
        Assert.Equal(yTop - at.Top * h, rect.Y2, 1);
        Assert.InRange(rect.X1, 70 + (offsetMediaBox ? 100 : 0), 70 + 200 + (offsetMediaBox ? 100 : 0)); // after the text's start
        Assert.Equal(at.Left, Assert.Single(await _sut.ReadCommentsAsync(pdf)).Rect.Left, 3);
    }

    /// <summary>Prefixes the page content with a translation, so it sits where a MediaBox moved by (dx, dy) shows it.</summary>
    private static byte[] ShiftContent(byte[] pdf, double dx, double dy)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        var page = doc.Pages[0];
        var prefix = new PdfSharp.Pdf.PdfDictionary(doc);
        prefix.CreateStream(System.Text.Encoding.ASCII.GetBytes(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"1 0 0 1 {dx} {dy} cm\n")));
        doc.Internals.AddObject(prefix);
        var contents = new PdfSharp.Pdf.PdfArray(doc);
        contents.Elements.Add(prefix.Reference!);
        switch (page.Elements["/Contents"])
        {
            case PdfSharp.Pdf.PdfArray a: foreach (var item in a.Elements) contents.Elements.Add(item); break;
            case { } single: contents.Elements.Add(single); break;
        }
        page.Elements["/Contents"] = contents;
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>A comment on a line of text goes beside the line, centred on it: placed at its top-left on the line's end
    /// it covered the rest of the line and the line below. A line reaching the right margin gets it on its left.</summary>
    [Theory]
    [InlineData(1)] // a short line: after its end
    [InlineData(2)] // a line to the right edge: before its start
    public async Task ACommentOnALine_CoversNoText(int lineIndex)
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        string[] lines =
        [
            "Prima riga del paragrafo, abbastanza lunga.",
            "Seconda riga corta",
            "Terza riga che arriva fino al bordo destro della pagina senza lasciare spazio libero dopo",
            "Quarta riga sotto quella commentata, da non coprire.",
        ];
        byte[] pdf;
        using (var doc = new PdfSharp.Pdf.PdfDocument())
        {
            var page = doc.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            using (var gfx = XGraphics.FromPdfPage(page))
            {
                var font = new XFont("Arial", 12);
                for (var i = 0; i < lines.Length; i++)
                {
                    var x = i == 2 ? page.Width.Point - 8 - gfx.MeasureString(lines[i], font).Width : 30;
                    gfx.DrawString(lines[i], font, XBrushes.Black, new XPoint(x, 100 + i * 15));
                }
            }
            using var ms = new MemoryStream();
            doc.Save(ms);
            pdf = ms.ToArray();
        }
        var words = await new PdfTextExtractor().ExtractWordsAsync(pdf, 0);
        // The words of each drawn line, top to bottom: they share a baseline, 15 pt apart.
        var line = words.GroupBy(w => Math.Round((w.BoundingBox.Top + w.BoundingBox.Bottom) / 2 * 842 / 15))
            .OrderBy(g => g.Key).ElementAt(lineIndex).Select(w => w.BoundingBox)
            .Aggregate((a, b) => new PdfRect(Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom)));

        pdf = await _sut.AddCommentAsync(pdf, 0, line, "nota", "Ada");

        var note = Assert.Single(await _sut.ReadCommentsAsync(pdf)).Rect;
        // As drawn: PDFium drew its own 20 pt icon up from the rect's bottom whatever the rect, over the line above.
        using (var renderer = new PdfiumRenderer())
        {
            var px = await renderer.RenderPageAsync(pdf, 0, 144);
            int Yellow(PdfRect r)
            {
                var n = 0;
                for (var y = (int)(r.Top * px.Height); y < (int)Math.Ceiling(r.Bottom * px.Height); y++)
                for (var x = (int)(r.Left * px.Width); x < (int)Math.Ceiling(r.Right * px.Width); x++)
                {
                    var i = y * px.Stride + x * 4; // BGRA
                    if (px.Bgra[i + 2] > 200 && px.Bgra[i + 1] > 150 && px.Bgra[i] < 90) n++;
                }
                return n;
            }
            Assert.True(Yellow(note) > 0, "the note is not drawn in its rect");
            Assert.All(words, w => Assert.Equal(0, Yellow(w.BoundingBox)));
        }
        Assert.All(words, w => Assert.False(Overlaps(note, w.BoundingBox), $"the note {note} covers '{w.Text}' {w.BoundingBox}"));
        Assert.Equal((line.Top + line.Bottom) / 2, (note.Top + note.Bottom) / 2, 3); // centred on the line
        if (lineIndex == 2) Assert.True(note.Right <= line.Left); else Assert.True(note.Left >= line.Right);

        static bool Overlaps(PdfRect a, PdfRect b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
    }
}
