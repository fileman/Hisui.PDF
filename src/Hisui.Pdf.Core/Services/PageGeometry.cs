using PdfSharp.Drawing;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Maps between the page as the user sees it (rendered orientation, /Rotate applied, top-left origin)
/// and the page's raw, unrotated user space that PDFsharp draws in.
/// </summary>
/// <remarks>
/// "As the user sees it" is the box PDFium renders and measures text in: the CropBox clipped to the MediaBox,
/// wherever its origin is. Mapping over the whole MediaBox from (0, 0) instead put a comment, a link or a form field
/// off from the text it was placed on in any PDF with a crop box or a MediaBox not at the origin.
/// Raw coordinates here are PDFsharp's drawing space: user-space x, and y flipped over the MediaBox height.
/// </remarks>
internal static class PageGeometry
{
    public static int Rotation(PdfPage page) => ((page.Rotate % 360) + 360) % 360;

    /// <summary>The rendered box in raw user space (origin bottom-left): CropBox ∩ MediaBox, inherited from the page
    /// tree; an absent, degenerate or disjoint crop box is ignored, as PDFium does.</summary>
    public static (double X1, double Y1, double X2, double Y2) VisibleBox(PdfPage page)
    {
        double x1 = 0, y1 = 0, x2 = page.Width.Point, y2 = page.Height.Point;
        if (InheritedRect(page, "/MediaBox") is { } m)
            (x1, y1, x2, y2) = (Math.Min(m[0], m[2]), Math.Min(m[1], m[3]), Math.Max(m[0], m[2]), Math.Max(m[1], m[3]));
        if (InheritedRect(page, "/CropBox") is { } c)
        {
            double cx1 = Math.Max(x1, Math.Min(c[0], c[2])), cy1 = Math.Max(y1, Math.Min(c[1], c[3]));
            double cx2 = Math.Min(x2, Math.Max(c[0], c[2])), cy2 = Math.Min(y2, Math.Max(c[1], c[3]));
            if (cx2 - cx1 > 0 && cy2 - cy1 > 0) (x1, y1, x2, y2) = (cx1, cy1, cx2, cy2);
        }
        return (x1, y1, Math.Max(x1 + 1, x2), Math.Max(y1 + 1, y2));
    }

    /// <summary>Page size in points as rendered (width/height swapped for 90°/270°).</summary>
    public static (double W, double H) VisualSize(PdfPage page)
    {
        var (x1, y1, x2, y2) = VisibleBox(page);
        var (w, h) = (x2 - x1, y2 - y1);
        return Rotation(page) is 90 or 270 ? (h, w) : (w, h);
    }

    /// <summary>Matrix taking visual top-left coordinates (points) to raw top-left coordinates (PDFsharp's drawing
    /// space); null when they are the same.</summary>
    public static XMatrix? VisualToRaw(PdfPage page)
    {
        var (x1, y1, x2, y2) = VisibleBox(page);
        var (w, h) = (x2 - x1, y2 - y1);
        // The rendered box's top-left corner in raw top-left coordinates.
        var (ox, oy) = (x1, page.Height.Point - y2);
        return Rotation(page) switch
        {
            90  => new XMatrix(0, -1, 1, 0, ox, oy + h),
            180 => new XMatrix(-1, 0, 0, -1, ox + w, oy + h),
            270 => new XMatrix(0, 1, -1, 0, ox + w, oy),
            _ when Math.Abs(ox) < 1e-9 && Math.Abs(oy) < 1e-9 => null,
            _   => new XMatrix(1, 0, 0, 1, ox, oy),
        };
    }

    /// <summary>A 4-number rectangle from the page or its ancestors, read from the raw dictionary: the PdfPage.CropBox
    /// getter writes a [0 0 0 0] CropBox onto pages that lack one. PDFsharp turns the boxes it reads into PdfRectangle.</summary>
    private static double[]? InheritedRect(PdfDictionary? node, string key)
    {
        for (var guard = 0; node is not null && guard < 32; guard++)
        {
            var value = node.Elements[key] is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : node.Elements[key];
            switch (value)
            {
                case PdfRectangle rect: return [rect.X1, rect.Y1, rect.X2, rect.Y2];
                case PdfArray { Elements.Count: 4 } a when a.Elements.All(e => Number(e) is not null):
                    return [Number(a.Elements[0])!.Value, Number(a.Elements[1])!.Value, Number(a.Elements[2])!.Value, Number(a.Elements[3])!.Value];
            }
            node = node.Elements.GetDictionary("/Parent");
        }
        return null;

        static double? Number(PdfItem? item) => (item is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : item) switch
        {
            PdfReal real => real.Value,
            PdfInteger integer => integer.Value,
            PdfLongInteger longInteger => longInteger.Value,
            _ => null,
        };
    }

    /// <summary>Visual (rendered, normalised) rect → raw PDF user space (origin bottom-left), honouring /Rotate.</summary>
    public static PdfRectangle ToRaw(PdfPage page, PdfRect rect)
    {
        var (vw, vh) = VisualSize(page);
        var corner1 = new XPoint(rect.Left * vw, rect.Top * vh);
        var corner2 = new XPoint(rect.Right * vw, rect.Bottom * vh);
        if (VisualToRaw(page) is { } toRaw)
        {
            corner1 = toRaw.Transform(corner1);
            corner2 = toRaw.Transform(corner2);
        }
        var pageH = page.Height.Point;
        return new PdfRectangle(
            new XPoint(Math.Min(corner1.X, corner2.X), pageH - Math.Max(corner1.Y, corner2.Y)),
            new XPoint(Math.Max(corner1.X, corner2.X), pageH - Math.Min(corner1.Y, corner2.Y)));
    }

    /// <summary>Inverse of <see cref="ToRaw"/>.</summary>
    public static PdfRect ToVisual(PdfPage page, PdfRectangle raw)
    {
        var (vw, vh) = VisualSize(page);
        var pageH = page.Height.Point;
        var p1 = new XPoint(raw.X1, pageH - raw.Y1);
        var p2 = new XPoint(raw.X2, pageH - raw.Y2);
        if (VisualToRaw(page) is { } toRaw)
        {
            var toVisual = toRaw;
            toVisual.Invert();
            p1 = toVisual.Transform(p1);
            p2 = toVisual.Transform(p2);
        }
        return new PdfRect(Math.Min(p1.X, p2.X) / vw, Math.Min(p1.Y, p2.Y) / vh,
                           Math.Max(p1.X, p2.X) / vw, Math.Max(p1.Y, p2.Y) / vh);
    }

    /// <summary>Graphics (append mode) whose coordinates are the rendered orientation.</summary>
    public static XGraphics OpenGraphics(PdfPage page)
    {
        var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
        if (VisualToRaw(page) is { } m) gfx.MultiplyTransform(m, XMatrixOrder.Prepend);
        return gfx;
    }

    /// <summary>
    /// PdfPig 0.1.x splits words on pages with /Rotate (letters come back in rotated coordinates but the
    /// word extractor assumes horizontal text). So words are read from a copy with the rotation removed,
    /// and boxes are rotated back to the rendered orientation by the caller. Returns the original bytes
    /// and no rotations when nothing is rotated or the document can't be rewritten.
    /// </summary>
    public static (byte[] Pdf, int[] Rotations) Unrotate(byte[] pdf)
    {
        try
        {
            using var input = new MemoryStream(pdf, writable: false);
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(input, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
            var rotations = new int[doc.PageCount];
            var any = false;
            for (var i = 0; i < rotations.Length; i++)
            {
                rotations[i] = ((doc.Pages[i].Rotate % 360) + 360) % 360;
                if (rotations[i] == 0) continue;
                any = true;
                doc.Pages[i].Rotate = 0;
            }
            if (!any) return (pdf, rotations);

            using var output = new MemoryStream();
            doc.SaveStamped(output);
            return (output.ToArray(), rotations);
        }
        catch (Exception)
        {
            return (pdf, []);
        }
    }
}
