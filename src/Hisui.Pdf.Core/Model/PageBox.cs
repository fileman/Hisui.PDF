namespace Hisui.Pdf.Core.Model;

/// <summary>
/// A rectangle in a page's raw (unrotated) default user space, in points: (X1, Y1) lower-left, (X2, Y2) upper-right,
/// the way /MediaBox and /CropBox are written.
/// </summary>
public readonly record struct PageBox(double X1, double Y1, double X2, double Y2)
{
    public double Width => X2 - X1;
    public double Height => Y2 - Y1;

    /// <summary>The box spanned by two opposite corners, in any order.</summary>
    public static PageBox FromCorners(double ax, double ay, double bx, double by) =>
        new(Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));

    /// <summary>The overlap of the two boxes; null when they do not overlap.</summary>
    public PageBox? Intersect(PageBox other)
    {
        var box = new PageBox(Math.Max(X1, other.X1), Math.Max(Y1, other.Y1), Math.Min(X2, other.X2), Math.Min(Y2, other.Y2));
        return box.Width > 0 && box.Height > 0 ? box : null;
    }
}

/// <summary>Margins in points measured from the page's edges as it is displayed (its rotation applied).</summary>
public readonly record struct PageMargins(double Left, double Top, double Right, double Bottom);

/// <summary>
/// A source page's own geometry: its MediaBox, the box a viewer shows (its CropBox clipped to the MediaBox, or the
/// MediaBox when it has none) and its /Rotate (0, 90, 180 or 270).
/// </summary>
public sealed record SourcePageGeometry(PageBox MediaBox, PageBox VisibleBox, int Rotate);

/// <summary>
/// Maps a crop given as margins in the displayed orientation to a raw crop box and back. A page shown with rotation r
/// (clockwise) has its displayed top edge on the raw left edge at 90, the raw bottom edge at 180, the raw right edge
/// at 270.
/// </summary>
public static class PageCrop
{
    /// <summary>Smallest side, in points, a crop may leave.</summary>
    public const double MinSide = 1;

    /// <summary>
    /// The raw crop box that leaves <paramref name="margins"/> (points, displayed orientation) off
    /// <paramref name="visible"/> on a page displayed at <paramref name="rotation"/> degrees; null when the margins
    /// leave less than <see cref="MinSide"/> either way. Negative margins count as 0 (a crop never grows the page).
    /// </summary>
    public static PageBox? FromMargins(PageBox visible, int rotation, PageMargins margins)
    {
        double l = Math.Max(0, margins.Left), t = Math.Max(0, margins.Top), r = Math.Max(0, margins.Right), b = Math.Max(0, margins.Bottom);
        // Insets on the raw left (x1), bottom (y1), right (x2) and top (y2) edges.
        var (x1, y1, x2, y2) = Normalize(rotation) switch
        {
            90 => (t, l, b, r),
            180 => (r, t, l, b),
            270 => (b, r, t, l),
            _ => (l, b, r, t),
        };
        var box = new PageBox(visible.X1 + x1, visible.Y1 + y1, visible.X2 - x2, visible.Y2 - y2);
        return box.Width >= MinSide && box.Height >= MinSide ? box : null;
    }

    /// <summary>Inverse of <see cref="FromMargins"/>: the displayed-orientation margins <paramref name="crop"/> leaves
    /// off <paramref name="visible"/> (the part of the crop outside <paramref name="visible"/> ignored).</summary>
    public static PageMargins ToMargins(PageBox visible, int rotation, PageBox crop)
    {
        var c = crop.Intersect(visible) ?? visible;
        double x1 = c.X1 - visible.X1, y1 = c.Y1 - visible.Y1, x2 = visible.X2 - c.X2, y2 = visible.Y2 - c.Y2;
        return Normalize(rotation) switch
        {
            90 => new PageMargins(Left: y1, Top: x1, Right: y2, Bottom: x2),
            180 => new PageMargins(Left: x2, Top: y1, Right: x1, Bottom: y2),
            270 => new PageMargins(Left: y2, Top: x2, Right: y1, Bottom: x1),
            _ => new PageMargins(Left: x1, Top: y2, Right: x2, Bottom: y1),
        };
    }

    /// <summary>
    /// Where <paramref name="crop"/> lies on the page rendered from <paramref name="visible"/> at
    /// <paramref name="rotation"/>, as a normalized top-left rect (0..1) of that render.
    /// </summary>
    public static PdfRect ToFraction(PageBox visible, int rotation, PageBox crop)
    {
        var m = ToMargins(visible, rotation, crop);
        var sideways = Normalize(rotation) is 90 or 270;
        var w = sideways ? visible.Height : visible.Width;
        var h = sideways ? visible.Width : visible.Height;
        if (w <= 0 || h <= 0) return new PdfRect(0, 0, 1, 1);
        return new PdfRect(
            Math.Clamp(m.Left / w, 0, 1), Math.Clamp(m.Top / h, 0, 1),
            Math.Clamp(1 - m.Right / w, 0, 1), Math.Clamp(1 - m.Bottom / h, 0, 1));
    }

    /// <summary>Displayed width and height of <paramref name="box"/> at <paramref name="rotation"/>.</summary>
    public static (double Width, double Height) DisplayedSize(PageBox box, int rotation) =>
        Normalize(rotation) is 90 or 270 ? (box.Height, box.Width) : (box.Width, box.Height);

    private static int Normalize(int rotation) => ((rotation % 360) + 360) % 360;
}
