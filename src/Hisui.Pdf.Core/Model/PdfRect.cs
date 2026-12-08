namespace Hisui.Pdf.Core.Model;

/// <summary>
/// A rectangle in normalized page coordinates where (0,0) is the top-left corner of the page
/// and (1,1) is the bottom-right corner. Y increases downward (screen convention), matching the
/// coordinate space of rendered page images returned by <see cref="Abstractions.IPdfRenderer"/>.
/// </summary>
public readonly record struct PdfRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;

    /// <summary>
    /// Re-expresses this rect after the page it lives on is rotated clockwise by <paramref name="degrees"/>
    /// (0/90/180/270; 360 - n undoes n). Normalised top-left coordinates stay normalised.
    /// </summary>
    public PdfRect RotateClockwise(int degrees) => (((degrees % 360) + 360) % 360) switch
    {
        90  => new PdfRect(1 - Bottom, Left, 1 - Top, Right),
        180 => new PdfRect(1 - Right, 1 - Bottom, 1 - Left, 1 - Top),
        270 => new PdfRect(Top, 1 - Right, Bottom, 1 - Left),
        _   => this,
    };

    /// <summary>
    /// This rect grown about its centre to at least <paramref name="minWidth"/> × <paramref name="minHeight"/> and, where
    /// it grew, shifted back onto the page (0..1): the on-screen box of a thin line or a dot. A side already long enough
    /// is left exactly as it is.
    /// </summary>
    public PdfRect GrownTo(double minWidth, double minHeight)
    {
        static (double Start, double End) Axis(double start, double end, double min)
        {
            if (end - start >= min) return (start, end);
            var s = Math.Clamp((start + end - min) / 2, 0, Math.Max(0, 1 - min));
            return (s, s + min);
        }
        var (l, r) = Axis(Left, Right, minWidth);
        var (t, b) = Axis(Top, Bottom, minHeight);
        return new PdfRect(l, t, r, b);
    }

    /// <summary>
    /// This rect carried along when <paramref name="from"/> becomes <paramref name="to"/> (a move, or a move and resize):
    /// it keeps its place relative to them. Along an axis where <paramref name="from"/> has no extent it only shifts.
    /// </summary>
    public PdfRect Map(PdfRect from, PdfRect to) => new(
        MapAxis(Left, from.Left, from.Width, to.Left, to.Width), MapAxis(Top, from.Top, from.Height, to.Top, to.Height),
        MapAxis(Right, from.Left, from.Width, to.Left, to.Width), MapAxis(Bottom, from.Top, from.Height, to.Top, to.Height));

    internal static double MapAxis(double v, double fromStart, double fromSize, double toStart, double toSize) =>
        fromSize > 1e-9 ? toStart + (v - fromStart) / fromSize * toSize : toStart + (v - fromStart);

    /// <summary>Creates a rect from a top-left corner and explicit size.</summary>
    public static PdfRect FromLTWH(double left, double top, double width, double height)
        => new(left, top, left + width, top + height);
}
