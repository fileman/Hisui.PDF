using System.Globalization;

namespace Hisui.Pdf.Core.Model;

/// <summary>A unit of length for the measuring tools, on the page or in the real world.</summary>
public enum MeasureUnit
{
    Millimeter,
    Centimeter,
    Meter,
    Kilometer,
    Inch,
    Foot,
}

public static class MeasureUnits
{
    /// <summary>PDF points (1/72 inch) in one unit.</summary>
    public static double Points(this MeasureUnit unit) => unit switch
    {
        MeasureUnit.Millimeter => 72 / 25.4,
        MeasureUnit.Centimeter => 72 / 2.54,
        MeasureUnit.Meter => 7200 / 2.54,
        MeasureUnit.Kilometer => 7_200_000 / 2.54,
        MeasureUnit.Foot => 864,
        _ => 72, // Inch
    };

    public static string Symbol(this MeasureUnit unit) => unit switch
    {
        MeasureUnit.Millimeter => "mm",
        MeasureUnit.Centimeter => "cm",
        MeasureUnit.Meter => "m",
        MeasureUnit.Kilometer => "km",
        MeasureUnit.Foot => "ft",
        _ => "in",
    };

    /// <summary>A length converted from one unit to another.</summary>
    public static double Convert(double value, MeasureUnit from, MeasureUnit to) => value * from.Points() / to.Points();
}

/// <summary>
/// The scale of a drawing: <see cref="PageLength"/> <see cref="PageUnit"/> on the page stand for <see cref="RealLength"/>
/// <see cref="RealUnit"/> ("1 cm = 2 m"). Measured values come out in <see cref="RealUnit"/>.
/// </summary>
public sealed record MeasureScale(double PageLength, MeasureUnit PageUnit, double RealLength, MeasureUnit RealUnit)
{
    /// <summary>Real size: 1 cm on the page is 1 cm.</summary>
    public static MeasureScale Default { get; } = new(1, MeasureUnit.Centimeter, 1, MeasureUnit.Centimeter);

    public bool IsValid => double.IsFinite(PageLength) && double.IsFinite(RealLength) && PageLength > 0 && RealLength > 0;

    /// <summary><see cref="RealUnit"/>s one PDF point on the page stands for.</summary>
    public double UnitsPerPoint => RealLength / (PageLength * PageUnit.Points());

    /// <summary>The real length of <paramref name="points"/> PDF points on the page.</summary>
    public double Length(double points) => points * UnitsPerPoint;

    /// <summary>The real area of <paramref name="squarePoints"/> square PDF points on the page.</summary>
    public double Area(double squarePoints) => squarePoints * UnitsPerPoint * UnitsPerPoint;

    /// <summary>The scale at which a segment <paramref name="points"/> PDF points long on the page is
    /// <paramref name="realLength"/> <paramref name="realUnit"/> long (calibration on a known length).</summary>
    public static MeasureScale Calibrated(double points, double realLength, MeasureUnit realUnit, MeasureUnit pageUnit = MeasureUnit.Centimeter) =>
        new(points / pageUnit.Points(), pageUnit, realLength, realUnit);

    /// <summary>The scale as one settings value: "1,Centimeter,2,Meter" (invariant culture).</summary>
    public string Serialize() => string.Create(CultureInfo.InvariantCulture, $"{PageLength:R},{PageUnit},{RealLength:R},{RealUnit}");

    /// <summary>Reads <see cref="Serialize"/> back; null for anything else, or a scale that is not valid.</summary>
    public static MeasureScale? Parse(string? text)
    {
        var parts = (text ?? "").Split(',');
        if (parts.Length != 4
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pageLength)
            || !Enum.TryParse<MeasureUnit>(parts[1], out var pageUnit) || !Enum.IsDefined(pageUnit)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var realLength)
            || !Enum.TryParse<MeasureUnit>(parts[3], out var realUnit) || !Enum.IsDefined(realUnit))
            return null;
        var scale = new MeasureScale(pageLength, pageUnit, realLength, realUnit);
        return scale.IsValid ? scale : null;
    }

    /// <summary>"1 cm = 2 m".</summary>
    public string Ratio(IFormatProvider culture) =>
        $"{PageLength.ToString("0.###", culture)} {PageUnit.Symbol()} = {RealLength.ToString("0.###", culture)} {RealUnit.Symbol()}";

    /// <summary>A measured value with its unit: "12.5 m", or "12.5 m²" for an area.</summary>
    public string Format(double value, bool area, IFormatProvider culture) =>
        $"{value.ToString("0.##", culture)} {RealUnit.Symbol()}{(area ? "²" : "")}";

    /// <summary>What a measuring tool reads on a shape given in PDF points: the length of the line or polyline
    /// (<see cref="AnnotationTool.MeasureDistance"/>, <see cref="AnnotationTool.MeasurePerimeter"/>) or the area of the
    /// polygon (<see cref="AnnotationTool.MeasureArea"/>).</summary>
    public double Value(AnnotationTool tool, IReadOnlyList<(double X, double Y)> points) =>
        tool == AnnotationTool.MeasureArea ? Area(MeasureGeometry.Area(points)) : Length(MeasureGeometry.Length(points));

    /// <summary><see cref="Value"/> formatted with its unit.</summary>
    public string Describe(AnnotationTool tool, IReadOnlyList<(double X, double Y)> points, IFormatProvider? culture = null) =>
        Format(Value(tool, points), tool == AnnotationTool.MeasureArea, culture ?? CultureInfo.CurrentCulture);
}

/// <summary>Plane geometry of the measuring tools, in whatever unit the points are given in.</summary>
public static class MeasureGeometry
{
    /// <summary>The length of the open path through <paramref name="points"/>.</summary>
    public static double Length(IReadOnlyList<(double X, double Y)> points)
    {
        double sum = 0;
        for (var i = 1; i < points.Count; i++)
            sum += Math.Sqrt(Math.Pow(points[i].X - points[i - 1].X, 2) + Math.Pow(points[i].Y - points[i - 1].Y, 2));
        return sum;
    }

    /// <summary>The area of the polygon with vertices <paramref name="points"/> (shoelace formula; either winding).</summary>
    public static double Area(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 3) return 0;
        double sum = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var (a, b) = (points[i], points[(i + 1) % points.Count]);
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) / 2;
    }

    /// <summary>
    /// Where the centre of a measurement's label goes (same units as <paramref name="points"/>, y down): inside a polygon
    /// (the mean of its vertices), else beside the middle of the longest segment, on its upper side and clear of it by
    /// <paramref name="gap"/>, whatever the segment's slope.
    /// </summary>
    public static (double X, double Y) LabelCentre(bool polygon, IReadOnlyList<(double X, double Y)> points, double textWidth, double textHeight, double gap)
    {
        if (points.Count == 0) return default;
        if (polygon && points.Count >= 3) return (points.Average(p => p.X), points.Average(p => p.Y));

        var (a, b) = (points[0], points[^1]);
        double best = -1;
        for (var i = 1; i < points.Count; i++)
        {
            var d = Math.Sqrt(Math.Pow(points[i].X - points[i - 1].X, 2) + Math.Pow(points[i].Y - points[i - 1].Y, 2));
            if (d > best) (best, a, b) = (d, points[i - 1], points[i]);
        }
        var (mx, my) = ((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        if (best <= 0) return (mx, my - gap - textHeight / 2);
        // The unit normal pointing up the page (y down): the label sits on that side of the segment.
        var (nx, ny) = (-(b.Y - a.Y) / best, (b.X - a.X) / best);
        if (ny > 0 || (ny == 0 && nx < 0)) (nx, ny) = (-nx, -ny);
        var off = gap + Math.Abs(nx) * textWidth / 2 + Math.Abs(ny) * textHeight / 2;
        return (mx + nx * off, my + ny * off);
    }
}
