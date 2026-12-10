using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>Small deterministic PDFs built in memory (vector shapes only: no font resolver needed), as
/// Hisui.Pdf.Core.Tests' PdfFixtureBuilder does.</summary>
public static class TestPdf
{
    /// <summary>A4 portrait pages, each visually distinct; encrypted with <paramref name="openPassword"/> when given.</summary>
    public static byte[] Create(int pageCount, string? openPassword = null) => Create(Enumerable.Repeat(false, pageCount), openPassword);

    /// <summary>One A4 page per entry, landscape where the entry is true.</summary>
    public static byte[] Create(IEnumerable<bool> landscape, string? openPassword = null)
    {
        using var document = new PdfDocument();
        if (openPassword is not null)
        {
            document.SecuritySettings.UserPassword = openPassword;
            document.SecuritySettings.OwnerPassword = openPassword + "-owner";
        }
        var i = 0;
        foreach (var wide in landscape)
        {
            var page = document.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            page.Orientation = wide ? PdfSharp.PageOrientation.Landscape : PdfSharp.PageOrientation.Portrait;
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawRectangle(XBrushes.SteelBlue, 40, 40 + (i * 12 % 200), 160, 60);
            gfx.DrawRectangle(XPens.Black, 20, 20, page.Width.Point - 40, page.Height.Point - 40);
            i++;
        }
        using var stream = new MemoryStream();
        document.Save(stream);
        return stream.ToArray();
    }
}
