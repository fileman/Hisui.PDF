using System.Globalization;
using System.Text;
using Hisui.Pdf.Core.Model;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Review markup (underline, strike-out, squiggly, line, arrow, ellipse, polygon, polyline, ink, stamp) written as real
/// /Annots entries with their own appearance stream, so every viewer draws them the same. Each carries /NM (its id) and a
/// /HisuiAnnot dictionary naming the tool, which is how they are told apart from annotations made elsewhere and read back
/// as <see cref="PlacedAnnotation"/>s. Geometry is read back from the standard keys (/QuadPoints, /L, /Vertices, /InkList,
/// /Rect), so a move made by another viewer, or by the comments panel, is picked up.
/// </summary>
internal sealed partial class PdfAnnotationService
{
    private const double InkTolerancePoints = 0.5; // Ramer–Douglas–Peucker tolerance for ink strokes

    public Task<byte[]> AddMarkupAsync(byte[] pdf, int pageIndex, AnnotationInputModel model, string? author = null, string? id = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(model);
        ValidateMarkup(model);
        return Task.Run(() => ModifyPage(pdf, pageIndex, (doc, page) => WriteMarkup(doc, page, model, author, id)), ct);
    }

    private static void ValidateMarkup(AnnotationInputModel m)
    {
        if (!m.Tool.IsMarkupAnnotation())
            throw new ArgumentException($"{m.Tool} is not a markup annotation tool.", nameof(m));
        var strokes = m.Strokes?.Strokes ?? [];
        var ok = m.Tool.Shape() switch
        {
            _ when m.Tool.IsTextMarkup() => strokes.Count > 0 && strokes.All(s => s.Count == 4),
            AnnotationTool.Line or AnnotationTool.Arrow => strokes.Count > 0 && strokes[0].Count >= 2,
            AnnotationTool.Polygon => strokes.Count > 0 && strokes[0].Count >= 3,
            AnnotationTool.Polyline => strokes.Count > 0 && strokes[0].Count >= 2,
            AnnotationTool.Ink => strokes.Count > 0,
            AnnotationTool.Stamp => !string.IsNullOrWhiteSpace(m.Text),
            _ => true, // Ellipse: the rect
        };
        if (!ok) throw new ArgumentException($"Not enough geometry for a {m.Tool} annotation.", nameof(m));
        if (m.Tool.IsMeasure() && m.Measure is not { IsValid: true })
            throw new ArgumentException($"A {m.Tool} annotation needs a valid scale.", nameof(m));
    }

    // ── Page frame ────────────────────────────────────────────────────────────

    /// <summary>
    /// The page as rendered: the box PDFium rasterises (CropBox ∩ MediaBox, origin anywhere) turned by /Rotate. Maps
    /// visual points (top-left origin, y down, in points) to raw user space and back.
    /// </summary>
    private readonly record struct PageFrame(double X0, double Y0, double W, double H, int Rotation)
    {
        public double VisualWidth => Rotation is 90 or 270 ? H : W;
        public double VisualHeight => Rotation is 90 or 270 ? W : H;

        public static PageFrame Of(PdfPage page)
        {
            var (x1, y1, x2, y2) = PageGeometry.VisibleBox(page);
            return new PageFrame(x1, y1, x2 - x1, y2 - y1, PageGeometry.Rotation(page));
        }

        /// <summary>Visual points → raw user space.</summary>
        public (double X, double Y) ToRaw(double vx, double vy)
        {
            var (tx, ty) = Rotation switch
            {
                90 => (vy, H - vx),
                180 => (W - vx, H - vy),
                270 => (W - vy, vx),
                _ => (vx, vy),
            };
            return (X0 + tx, Y0 + H - ty);
        }

        /// <summary>Raw user space → visual points.</summary>
        public (double X, double Y) ToVisual(double rx, double ry)
        {
            var (tx, ty) = (rx - X0, Y0 + H - ry);
            return Rotation switch
            {
                90 => (H - ty, tx),
                180 => (W - tx, H - ty),
                270 => (ty, W - tx),
                _ => (tx, ty),
            };
        }

        public (double X, double Y) Points(PdfPoint p) => (p.X * VisualWidth, p.Y * VisualHeight);

        public PdfPoint Normalized(double rx, double ry)
        {
            var (vx, vy) = ToVisual(rx, ry);
            return new PdfPoint(vx / VisualWidth, vy / VisualHeight);
        }

        /// <summary>The "cm" operands that make visual points the current coordinate system.</summary>
        public string Cm()
        {
            var (e, f) = ToRaw(0, 0);
            var (ax, ay) = ToRaw(1, 0);
            var (cx, cy) = ToRaw(0, 1);
            return $"{F(ax - e)} {F(ay - f)} {F(cx - e)} {F(cy - f)} {F(e)} {F(f)} cm";
        }

        /// <summary>Raw rectangle (x1 y1 x2 y2) holding a visual-points box.</summary>
        public double[] RawBox(double left, double top, double right, double bottom)
        {
            var (ax, ay) = ToRaw(left, top);
            var (bx, by) = ToRaw(right, bottom);
            return [Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by)];
        }
    }

    private static string F(double v) => Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

    // ── Write ─────────────────────────────────────────────────────────────────

    private static readonly string[] GeometryKeys = ["/QuadPoints", "/L", "/LE", "/Vertices", "/InkList", "/IC", "/Name", "/BS", "/Border", "/AP", "/RD", "/IT", "/Measure"];

    private static void WriteMarkup(PdfDocument doc, PdfPage page, AnnotationInputModel m, string? author, string? id)
    {
        var frame = PageFrame.Of(page);
        var annots = page.Elements.GetArray("/Annots");
        if (annots is null) { annots = new PdfArray(doc); page.Elements["/Annots"] = annots; }
        var nm = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
        var now = PdfDate(DateTime.Now);

        // Redrawn with its id (moved, resized, recoloured): rewritten in place, so replies, popups and a text set in the
        // comments panel stay attached to it.
        var a = FindMarkup(annots, nm);
        if (a is null)
        {
            a = new PdfDictionary(doc);
            doc.Internals.AddObject(a);
            annots.Elements.Add(a.Reference!);
            a.Elements.SetName("/Type", "/Annot");
            a.Elements.SetString("/NM", nm);
            a.Elements.SetString("/CreationDate", now);
            if (!string.IsNullOrWhiteSpace(author)) a.Elements["/T"] = new PdfString(author, PdfStringEncoding.Unicode);
            if (m.Tool == AnnotationTool.Stamp)
                a.Elements["/Contents"] = new PdfString(string.IsNullOrWhiteSpace(m.Subtitle) ? m.Text : m.Text + "\n" + m.Subtitle, PdfStringEncoding.Unicode);
        }
        foreach (var key in GeometryKeys) a.Elements.Remove(key);

        var shape = m.Tool.Shape();
        a.Elements.SetName("/Subtype", shape switch
        {
            AnnotationTool.Underline => "/Underline",
            AnnotationTool.StrikeOut => "/StrikeOut",
            AnnotationTool.Squiggly => "/Squiggly",
            AnnotationTool.Line or AnnotationTool.Arrow => "/Line",
            AnnotationTool.Ellipse => "/Circle",
            AnnotationTool.Polygon => "/Polygon",
            AnnotationTool.Polyline => "/PolyLine",
            AnnotationTool.Ink => "/Ink",
            _ => "/Stamp",
        });
        a.Elements.SetString("/M", now);
        a.Elements.SetInteger("/F", 4); // Print
        a.Elements["/P"] = page.Reference;
        var (r, g, b) = ParseHex(m.ColorHex);
        a.Elements["/C"] = RealArray(doc, r / 255.0, g / 255.0, b / 255.0);
        var opacity = Math.Clamp(m.Opacity, 0.05, 1);
        a.Elements["/CA"] = new PdfReal(opacity);
        var tag = new PdfDictionary();
        tag.Elements["/Tool"] = new PdfName("/" + m.Tool);
        if (m.Tool == AnnotationTool.Stamp)
        {
            tag.Elements["/Text"] = new PdfString(m.Text, PdfStringEncoding.Unicode);
            if (!string.IsNullOrWhiteSpace(m.Subtitle)) tag.Elements["/Sub"] = new PdfString(m.Subtitle, PdfStringEncoding.Unicode);
        }
        if (m.Measure is { } scale && m.Tool.IsMeasure())
        {
            tag.Elements["/Scale"] = new PdfArray(doc, Exact(scale.PageLength), Exact(scale.RealLength));
            tag.Elements["/PU"] = new PdfName("/" + scale.PageUnit);
            tag.Elements["/RU"] = new PdfName("/" + scale.RealUnit);
        }
        a.Elements[AnnotKey] = tag;

        var width = Math.Max(0.25, m.LineWidth);
        var rgb = $"{F(r / 255.0)} {F(g / 255.0)} {F(b / 255.0)}";
        var ap = new StringBuilder();
        ap.Append("q ").Append(frame.Cm()).Append(" /GS0 gs ").Append(rgb).Append(" RG ");
        double[] box; // visual points: left top right bottom
        var needsFont = false;
        IReadOnlyList<(double X, double Y)> measured = [];

        switch (shape)
        {
            case var t when t.IsTextMarkup():
            {
                var quads = m.Strokes!.Strokes.Select(q => q.Select(frame.Points).ToArray()).ToList();
                a.Elements["/QuadPoints"] = RealArray(doc, quads.SelectMany(q => q).SelectMany(p => Raw(frame, p)).ToArray());
                foreach (var q in quads) TextMarkupPath(ap, t, q);
                box = Bounds(quads.SelectMany(q => q), 1);
                break;
            }
            case AnnotationTool.Line or AnnotationTool.Arrow:
            {
                var s = m.Strokes!.Strokes[0];
                var (p1, p2) = (frame.Points(s[0]), frame.Points(s[^1]));
                a.Elements["/L"] = RealArray(doc, [.. Raw(frame, p1), .. Raw(frame, p2)]);
                var pts = new List<(double X, double Y)> { p1, p2 };
                ap.Append(F(width)).Append(" w 1 J 1 j ");
                ap.Append(F(p1.X)).Append(' ').Append(F(p1.Y)).Append(" m ").Append(F(p2.X)).Append(' ').Append(F(p2.Y)).Append(" l S ");
                if (m.Tool == AnnotationTool.Arrow)
                {
                    a.Elements["/LE"] = new PdfArray(doc, new PdfName("/None"), new PdfName("/OpenArrow"));
                    var head = ArrowHead(p1, p2, width);
                    ap.Append(F(head[0].X)).Append(' ').Append(F(head[0].Y)).Append(" m ").Append(F(p2.X)).Append(' ').Append(F(p2.Y))
                      .Append(" l ").Append(F(head[1].X)).Append(' ').Append(F(head[1].Y)).Append(" l S ");
                    pts.AddRange(head);
                }
                if (m.Tool.IsMeasure())
                {
                    // A dimension line: a short tick across each end.
                    measured = [p1, p2];
                    a.Elements["/LE"] = new PdfArray(doc, new PdfName("/Butt"), new PdfName("/Butt"));
                    foreach (var tick in EndTicks(p1, p2, Math.Max(6, width * 4)))
                    {
                        ap.Append(F(tick.From.X)).Append(' ').Append(F(tick.From.Y)).Append(" m ").Append(F(tick.To.X)).Append(' ').Append(F(tick.To.Y)).Append(" l S ");
                        pts.Add(tick.From);
                        pts.Add(tick.To);
                    }
                }
                a.Elements["/BS"] = Border(width);
                box = Bounds(pts, width / 2 + 1);
                break;
            }
            case AnnotationTool.Polygon or AnnotationTool.Polyline:
            {
                var pts = m.Strokes!.Strokes[0].Select(frame.Points).ToList();
                a.Elements["/Vertices"] = RealArray(doc, pts.SelectMany(p => Raw(frame, p)).ToArray());
                ap.Append(F(width)).Append(" w 1 J 1 j ");
                PolylinePath(ap, pts);
                var fill = shape == AnnotationTool.Polygon && m.FillHex is not null;
                if (fill) SetFill(doc, a, ap, m.FillHex!);
                ap.Append(shape == AnnotationTool.Polygon ? (fill ? "b " : "s ") : "S ");
                measured = pts;
                a.Elements["/BS"] = Border(width);
                box = Bounds(pts, width / 2 + 1);
                break;
            }
            case AnnotationTool.Ink:
            {
                var strokes = m.Strokes!.Strokes.Select(s => Simplify(s.Select(frame.Points).ToList(), InkTolerancePoints)).ToList();
                var ink = new PdfArray(doc);
                foreach (var s in strokes) ink.Elements.Add(RealArray(doc, s.SelectMany(p => Raw(frame, p)).ToArray()));
                a.Elements["/InkList"] = ink;
                ap.Append(F(width)).Append(" w 1 J 1 j ");
                foreach (var s in strokes)
                {
                    PolylinePath(ap, s.Count == 1 ? [s[0], s[0]] : s); // a lone point: a dot under the round cap
                    ap.Append("S ");
                }
                a.Elements["/BS"] = Border(width);
                box = Bounds(strokes.SelectMany(s => s), width / 2 + 1);
                break;
            }
            case AnnotationTool.Ellipse:
            {
                box = VisualBox(frame, m.Rect);
                ap.Append(F(width)).Append(" w ");
                EllipsePath(ap, box, width / 2);
                if (m.FillHex is not null) { SetFill(doc, a, ap, m.FillHex); ap.Append("b "); }
                else ap.Append("s ");
                a.Elements["/BS"] = Border(width);
                break;
            }
            default: // Stamp
            {
                box = VisualBox(frame, m.Rect);
                a.Elements.SetName("/Name", "/" + StampPdfName(m.StampName));
                StampAppearance(ap, box, m.Text, m.Subtitle, rgb);
                needsFont = true;
                break;
            }
        }
        if (m.Tool.IsMeasure())
        {
            box = WriteMeasure(doc, a, ap, m, measured, rgb, width, box);
            needsFont = true;
        }
        ap.Append('Q');

        var rect = frame.RawBox(box[0], box[1], box[2], box[3]);
        a.Elements["/Rect"] = RealArray(doc, rect);
        a.Elements["/AP"] = new PdfDictionary(doc) { Elements = { ["/N"] = Appearance(doc, rect, ap.ToString(), opacity, needsFont).Reference } };
    }

    // ── Measurements ──────────────────────────────────────────────────────────

    private const double MeasureLabelSize = 9; // points

    /// <summary>
    /// What makes a line, polyline or polygon a measurement other readers understand: the measured value as /Contents,
    /// the dimension intent (/IT) and the /Measure dictionary with the scale and the unit (ISO 32000-1, 12.9). The value is
    /// worked out from the geometry (<paramref name="points"/>, visual points) every time, so a moved or resized
    /// measurement reads right. It is also drawn beside the shape; returns <paramref name="box"/> grown to hold it.
    /// </summary>
    private static double[] WriteMeasure(PdfDocument doc, PdfDictionary a, StringBuilder ap, AnnotationInputModel m,
        IReadOnlyList<(double X, double Y)> points, string rgb, double width, double[] box)
    {
        var scale = m.Measure!;
        var polygon = m.Tool == AnnotationTool.MeasureArea;
        var label = scale.Describe(m.Tool, points);
        a.Elements["/Contents"] = new PdfString(label, PdfStringEncoding.Unicode);
        a.Elements.SetName("/IT", m.Tool switch
        {
            AnnotationTool.MeasureDistance => "/LineDimension",
            AnnotationTool.MeasurePerimeter => "/PolyLineDimension",
            _ => "/PolygonDimension",
        });

        PdfArray Format(string unit, double factor)
        {
            var nf = new PdfDictionary(doc);
            nf.Elements.SetName("/Type", "/NumberFormat");
            nf.Elements["/U"] = new PdfString(unit, PdfStringEncoding.Unicode);
            nf.Elements["/C"] = Exact(factor);
            nf.Elements.SetInteger("/D", 100); // two decimals
            return new PdfArray(doc, nf);
        }
        var symbol = scale.RealUnit.Symbol();
        var measure = new PdfDictionary(doc);
        measure.Elements.SetName("/Type", "/Measure");
        measure.Elements.SetName("/Subtype", "/RL");
        measure.Elements["/R"] = new PdfString(scale.Ratio(CultureInfo.InvariantCulture), PdfStringEncoding.Unicode);
        measure.Elements["/X"] = Format(symbol, scale.UnitsPerPoint); // user space (points) → the real unit
        measure.Elements["/D"] = Format(symbol, 1);
        measure.Elements["/A"] = Format(symbol + "²", 1);
        a.Elements["/Measure"] = measure;

        var text = WinAnsi(label);
        var textWidth = TextWidth(text) * MeasureLabelSize;
        var (cx, cy) = MeasureGeometry.LabelCentre(polygon, points, textWidth, MeasureLabelSize, width / 2 + 2);
        ap.Append(rgb).Append(" rg ");
        Text(ap, text, MeasureLabelSize, cx - textWidth / 2, cy + MeasureLabelSize * 0.36);
        return
        [
            Math.Min(box[0], cx - textWidth / 2 - 1), Math.Min(box[1], cy - MeasureLabelSize / 2 - 1),
            Math.Max(box[2], cx + textWidth / 2 + 1), Math.Max(box[3], cy + MeasureLabelSize / 2 + 1),
        ];
    }

    /// <summary>A number written with all the digits a scale needs (a <see cref="PdfReal"/> keeps only a few decimals).</summary>
    private static PdfLiteral Exact(double value) => new(value.ToString("0.############", CultureInfo.InvariantCulture));

    /// <summary>The ticks across the two ends of a dimension line, <paramref name="length"/> long.</summary>
    internal static ((double X, double Y) From, (double X, double Y) To)[] EndTicks((double X, double Y) from, (double X, double Y) to, double length)
    {
        var len = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
        if (len <= 0) return [];
        var (nx, ny) = (-(to.Y - from.Y) / len * length / 2, (to.X - from.X) / len * length / 2);
        return [((from.X - nx, from.Y - ny), (from.X + nx, from.Y + ny)), ((to.X - nx, to.Y - ny), (to.X + nx, to.Y + ny))];
    }

    private static MeasureScale? ReadScale(PdfDictionary tag)
    {
        if (Resolve(tag.Elements["/Scale"]) is not PdfArray { Elements.Count: 2 } s
            || !Enum.TryParse<MeasureUnit>(tag.Elements.GetName("/PU").TrimStart('/'), out var pageUnit)
            || !Enum.TryParse<MeasureUnit>(tag.Elements.GetName("/RU").TrimStart('/'), out var realUnit))
            return null;
        var scale = new MeasureScale(Number(s.Elements[0]), pageUnit, Number(s.Elements[1]), realUnit);
        return scale.IsValid ? scale : null;
    }

    /// <summary>The markup annotation of this service with /NM <paramref name="id"/>, if the page has it.</summary>
    private static PdfDictionary? FindMarkup(PdfArray annots, string id) =>
        annots.Elements.Select(Resolve).OfType<PdfDictionary>()
            .FirstOrDefault(a => a.Elements.GetDictionary(AnnotKey) is not null && a.Elements.GetString("/NM") == id);

    /// <summary>Removes the markup annotation <paramref name="id"/> with its popups and its reply thread.</summary>
    private static void RemoveMarkup(PdfPage page, string id)
    {
        if (page.Elements.GetArray("/Annots") is not { } annots || FindMarkup(annots, id) is not { } target) return;
        var doomed = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance) { target };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var d in annots.Elements.Select(Resolve).OfType<PdfDictionary>().ToList())
            {
                if (doomed.Contains(d)) continue;
                if ((Resolve(d.Elements["/IRT"]) is PdfDictionary irt && doomed.Contains(irt)) ||
                    (Resolve(d.Elements["/Parent"]) is PdfDictionary owner && doomed.Contains(owner) && d.Elements.GetName("/Subtype") == "/Popup"))
                    grew |= doomed.Add(d);
            }
        }
        for (var i = annots.Elements.Count - 1; i >= 0; i--)
            if (Resolve(annots.Elements[i]) is PdfDictionary d && doomed.Contains(d)) annots.Elements.RemoveAt(i);
    }

    private static PdfDictionary Appearance(PdfDocument doc, double[] bbox, string content, double opacity, bool font)
    {
        var gs = new PdfDictionary(doc);
        gs.Elements.SetName("/Type", "/ExtGState");
        gs.Elements["/CA"] = new PdfReal(opacity);
        gs.Elements["/ca"] = new PdfReal(opacity);
        var resources = new PdfDictionary(doc);
        resources.Elements["/ExtGState"] = new PdfDictionary(doc) { Elements = { ["/GS0"] = gs } };
        if (font)
        {
            var helv = new PdfDictionary(doc);
            helv.Elements.SetName("/Type", "/Font");
            helv.Elements.SetName("/Subtype", "/Type1");
            helv.Elements.SetName("/BaseFont", "/Helvetica-Bold");
            helv.Elements.SetName("/Encoding", "/WinAnsiEncoding");
            resources.Elements["/Font"] = new PdfDictionary(doc) { Elements = { ["/HeBo"] = helv } };
        }
        var form = new PdfDictionary(doc);
        form.Elements.SetName("/Type", "/XObject");
        form.Elements.SetName("/Subtype", "/Form");
        form.Elements["/BBox"] = RealArray(doc, bbox);
        form.Elements["/Resources"] = resources;
        form.CreateStream(Encoding.Latin1.GetBytes(content));
        doc.Internals.AddObject(form);
        return form;
    }

    private static PdfArray RealArray(PdfDocument doc, params double[] values) =>
        new(doc, values.Select(v => (PdfItem)new PdfReal(Math.Round(v, 4))).ToArray());

    private static double[] Raw(PageFrame frame, (double X, double Y) p)
    {
        var (x, y) = frame.ToRaw(p.X, p.Y);
        return [x, y];
    }

    private static PdfDictionary Border(double width)
    {
        var bs = new PdfDictionary();
        bs.Elements.SetName("/Type", "/Border");
        bs.Elements["/W"] = new PdfReal(width);
        bs.Elements.SetName("/S", "/S");
        return bs;
    }

    private static void SetFill(PdfDocument doc, PdfDictionary a, StringBuilder ap, string hex)
    {
        var (r, g, b) = ParseHex(hex);
        a.Elements["/IC"] = RealArray(doc, r / 255.0, g / 255.0, b / 255.0);
        ap.Append(F(r / 255.0)).Append(' ').Append(F(g / 255.0)).Append(' ').Append(F(b / 255.0)).Append(" rg ");
    }

    private static double[] VisualBox(PageFrame frame, PdfRect r) =>
        [r.Left * frame.VisualWidth, r.Top * frame.VisualHeight, r.Right * frame.VisualWidth, r.Bottom * frame.VisualHeight];

    private static double[] Bounds(IEnumerable<(double X, double Y)> points, double pad)
    {
        var list = points.ToList();
        return [list.Min(p => p.X) - pad, list.Min(p => p.Y) - pad, list.Max(p => p.X) + pad, list.Max(p => p.Y) + pad];
    }

    private static void PolylinePath(StringBuilder ap, IReadOnlyList<(double X, double Y)> pts)
    {
        ap.Append(F(pts[0].X)).Append(' ').Append(F(pts[0].Y)).Append(" m ");
        for (var i = 1; i < pts.Count; i++) ap.Append(F(pts[i].X)).Append(' ').Append(F(pts[i].Y)).Append(" l ");
    }

    /// <summary>The two outer points of an open arrow head at <paramref name="to"/> (30° each side of the shaft).</summary>
    internal static (double X, double Y)[] ArrowHead((double X, double Y) from, (double X, double Y) to, double width)
    {
        var len = Math.Max(8, width * 4);
        var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        (double X, double Y) Side(int side) => (to.X - len * Math.Cos(angle + side * Math.PI / 6), to.Y - len * Math.Sin(angle + side * Math.PI / 6));
        return [Side(-1), Side(1)];
    }

    /// <summary>One text line of an underline / strike-out / squiggly: <paramref name="q"/> is its top-left, top-right,
    /// bottom-left and bottom-right corner in visual points.</summary>
    private static void TextMarkupPath(StringBuilder ap, AnnotationTool tool, (double X, double Y)[] q)
    {
        double left = q.Min(p => p.X), right = q.Max(p => p.X), top = q.Min(p => p.Y), bottom = q.Max(p => p.Y);
        var h = Math.Max(1, bottom - top);
        var w = Math.Max(0.5, h / 14);
        ap.Append(F(w)).Append(" w ");
        switch (tool)
        {
            case AnnotationTool.Underline:
                ap.Append(F(left)).Append(' ').Append(F(bottom - w / 2)).Append(" m ").Append(F(right)).Append(' ').Append(F(bottom - w / 2)).Append(" l S ");
                break;
            case AnnotationTool.StrikeOut:
                var mid = (top + bottom) / 2;
                ap.Append(F(left)).Append(' ').Append(F(mid)).Append(" m ").Append(F(right)).Append(' ').Append(F(mid)).Append(" l S ");
                break;
            default: // Squiggly: a zigzag along the bottom of the line
                var amp = Math.Max(0.75, h / 10);
                var step = amp * 1.5;
                ap.Append(F(left)).Append(' ').Append(F(bottom - w / 2)).Append(" m ");
                var up = true;
                for (var x = left + step; x < right + step / 2; x += step, up = !up)
                    ap.Append(F(Math.Min(x, right))).Append(' ').Append(F(bottom - w / 2 - (up ? amp : 0))).Append(" l ");
                ap.Append("S ");
                break;
        }
    }

    /// <summary>An ellipse inscribed in <paramref name="box"/> (visual points), inset by <paramref name="inset"/>, as four Béziers.</summary>
    private static void EllipsePath(StringBuilder ap, double[] box, double inset)
    {
        const double k = 0.5523;
        double cx = (box[0] + box[2]) / 2, cy = (box[1] + box[3]) / 2;
        double rx = Math.Max(0, (box[2] - box[0]) / 2 - inset), ry = Math.Max(0, (box[3] - box[1]) / 2 - inset);
        string P(double x, double y) => F(x) + " " + F(y);
        ap.Append(P(cx + rx, cy)).Append(" m ")
          .Append(P(cx + rx, cy + k * ry)).Append(' ').Append(P(cx + k * rx, cy + ry)).Append(' ').Append(P(cx, cy + ry)).Append(" c ")
          .Append(P(cx - k * rx, cy + ry)).Append(' ').Append(P(cx - rx, cy + k * ry)).Append(' ').Append(P(cx - rx, cy)).Append(" c ")
          .Append(P(cx - rx, cy - k * ry)).Append(' ').Append(P(cx - k * rx, cy - ry)).Append(' ').Append(P(cx, cy - ry)).Append(" c ")
          .Append(P(cx + k * rx, cy - ry)).Append(' ').Append(P(cx + rx, cy - k * ry)).Append(' ').Append(P(cx + rx, cy)).Append(" c ");
    }

    // ── Stamp ─────────────────────────────────────────────────────────────────

    /// <summary>The /Name of a stamp: the standard ISO 32000 names where there is one, Acrobat's for Void and Sign here.</summary>
    private static string StampPdfName(string? name) => name switch
    {
        "Approved" or "Draft" or "Confidential" or "Final" or "NotApproved" => name,
        "Void" => "SBVoid",
        "SignHere" => "SHSignHere",
        _ => "Custom",
    };

    private static string StampName(string pdfName) => pdfName.TrimStart('/') switch
    {
        "SBVoid" => "Void",
        "SHSignHere" => "SignHere",
        var n => n,
    };

    /// <summary>A rounded frame with the label centred in it and the optional subtitle under it, Helvetica Bold.</summary>
    private static void StampAppearance(StringBuilder ap, double[] box, string label, string? subtitle, string rgb)
    {
        double w = box[2] - box[0], h = box[3] - box[1];
        var border = Math.Clamp(Math.Min(w, h) * 0.06, 1, 4);
        var radius = Math.Min(w, h) * 0.18;
        ap.Append(F(border)).Append(" w ");
        RoundedRect(ap, box[0] + border / 2, box[1] + border / 2, box[2] - border / 2, box[3] - border / 2, radius);
        ap.Append("s ").Append(rgb).Append(" rg "); // the text in the frame's colour

        double innerW = Math.Max(1, w - 2 * (border + h * 0.2)), innerH = Math.Max(1, h - 2 * (border + h * 0.08));
        var main = WinAnsi(label);
        var sub = string.IsNullOrWhiteSpace(subtitle) ? null : WinAnsi(subtitle);
        const double cap = 0.72; // cap height of Helvetica, em
        double s1, s2 = 0;
        if (sub is null) s1 = Math.Min(innerH / cap * 0.9, innerW / Math.Max(0.01, TextWidth(main)));
        else
        {
            s1 = Math.Min(innerH * 0.55 / cap, innerW / Math.Max(0.01, TextWidth(main)));
            s2 = Math.Min(innerH * 0.30 / cap, innerW / Math.Max(0.01, TextWidth(sub)));
            s2 = Math.Min(s2, s1 * 0.6);
        }
        var gap = sub is null ? 0 : s1 * 0.35;
        var block = cap * s1 + gap + cap * s2;
        var cx = (box[0] + box[2]) / 2;
        var y = (box[1] + box[3]) / 2 - block / 2 + cap * s1;
        Text(ap, main, s1, cx - TextWidth(main) * s1 / 2, y);
        if (sub is not null) Text(ap, sub, s2, cx - TextWidth(sub) * s2 / 2, y + gap + cap * s2);
    }

    private static void Text(StringBuilder ap, string text, double size, double x, double baseline) =>
        // The CTM has y going down: the text matrix flips it back so the glyphs stand upright.
        ap.Append("BT /HeBo ").Append(F(size)).Append(" Tf 1 0 0 -1 ").Append(F(x)).Append(' ').Append(F(baseline))
          .Append(" Tm (").Append(Escape(text)).Append(") Tj ET ");

    private static void RoundedRect(StringBuilder ap, double l, double t, double r, double b, double radius)
    {
        const double k = 0.5523;
        radius = Math.Min(radius, Math.Min(r - l, b - t) / 2);
        var c = radius * (1 - k);
        string P(double x, double y) => F(x) + " " + F(y);
        ap.Append(P(l + radius, t)).Append(" m ").Append(P(r - radius, t)).Append(" l ")
          .Append(P(r - c, t)).Append(' ').Append(P(r, t + c)).Append(' ').Append(P(r, t + radius)).Append(" c ")
          .Append(P(r, b - radius)).Append(" l ")
          .Append(P(r, b - c)).Append(' ').Append(P(r - c, b)).Append(' ').Append(P(r - radius, b)).Append(" c ")
          .Append(P(l + radius, b)).Append(" l ")
          .Append(P(l + c, b)).Append(' ').Append(P(l, b - c)).Append(' ').Append(P(l, b - radius)).Append(" c ")
          .Append(P(l, t + radius)).Append(" l ")
          .Append(P(l, t + c)).Append(' ').Append(P(l + c, t)).Append(' ').Append(P(l + radius, t)).Append(" c ");
    }

    private static XGraphics? s_measure;
    private static readonly object MeasureLock = new();

    /// <summary>Advance width at 1 pt of Helvetica Bold (Liberation Sans Bold, which the font resolver serves for Arial
    /// Bold, has the same metrics).</summary>
    private static double TextWidth(string text)
    {
        lock (MeasureLock)
        {
            s_measure ??= XGraphics.CreateMeasureContext(new XSize(2000, 2000), XGraphicsUnit.Point, XPageDirection.Downwards);
            return s_measure.MeasureString(text, new XFont("Arial", 100, XFontStyleEx.Bold)).Width / 100;
        }
    }

    private static readonly Dictionary<char, char> WinAnsiExtra = new()
    {
        ['€'] = '\x80', ['‚'] = '\x82', ['„'] = '\x84', ['…'] = '\x85', ['‘'] = '\x91', ['’'] = '\x92', ['“'] = '\x93',
        ['”'] = '\x94', ['•'] = '\x95', ['–'] = '\x96', ['—'] = '\x97', ['™'] = '\x99',
    };

    /// <summary>One line of the text with the characters WinAnsi (the standard font's encoding) lacks replaced by "?".</summary>
    private static string WinAnsi(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Replace("\r", "").Replace('\n', ' '))
            sb.Append(ch is >= ' ' and <= '~' or >= '\xA0' and <= '\xFF' || WinAnsiExtra.ContainsKey(ch) ? ch : '?');
        return sb.ToString();
    }

    /// <summary>A PDF string literal body: WinAnsi codes, non-ASCII as octal escapes.</summary>
    private static string Escape(string winAnsi)
    {
        var sb = new StringBuilder();
        foreach (var c in winAnsi)
        {
            var ch = WinAnsiExtra.TryGetValue(c, out var code) ? code : c;
            if (ch is '(' or ')' or '\\') sb.Append('\\').Append(ch);
            else if (ch is < ' ' or > '~') sb.Append('\\').Append(Convert.ToString(ch, 8).PadLeft(3, '0'));
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    // ── Ink simplification ────────────────────────────────────────────────────

    /// <summary>Ramer–Douglas–Peucker: drops the points closer than <paramref name="tolerance"/> to the simplified line.</summary>
    internal static List<(double X, double Y)> Simplify(List<(double X, double Y)> pts, double tolerance)
    {
        if (pts.Count <= 2) return pts;
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int From, int To)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (from, to) = stack.Pop();
            var (best, bestDist) = (-1, tolerance);
            for (var i = from + 1; i < to; i++)
            {
                var d = DistanceToSegment(pts[i], pts[from], pts[to]);
                if (d > bestDist) (best, bestDist) = (i, d);
            }
            if (best < 0) continue;
            keep[best] = true;
            stack.Push((from, best));
            stack.Push((best, to));
        }
        return pts.Where((_, i) => keep[i]).ToList();
    }

    private static double DistanceToSegment((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var len2 = dx * dx + dy * dy;
        var t = len2 <= 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        var (ex, ey) = (a.X + t * dx - p.X, a.Y + t * dy - p.Y);
        return Math.Sqrt(ex * ex + ey * ey);
    }

    // ── Read ──────────────────────────────────────────────────────────────────

    /// <summary>The markup annotations of this service on a page, in /Annots order.</summary>
    private static IEnumerable<PlacedAnnotation> PageMarkup(PdfPage page)
    {
        if (page.Elements.GetArray("/Annots") is not { } annots) yield break;
        PageFrame? frame = null;
        foreach (var a in annots.Elements.Select(Resolve).OfType<PdfDictionary>())
        {
            if (a.Elements.GetDictionary(AnnotKey) is not { } tag
                || !Enum.TryParse<AnnotationTool>(tag.Elements.GetName("/Tool").TrimStart('/'), out var tool)
                || !tool.IsMarkupAnnotation())
                continue;
            frame ??= PageFrame.Of(page);
            if (ReadMarkup(frame.Value, a, tag, tool) is { } placed) yield return placed;
        }
    }

    private static PlacedAnnotation? ReadMarkup(PageFrame frame, PdfDictionary a, PdfDictionary tag, AnnotationTool tool)
    {
        var e = a.Elements;
        List<PdfPoint> Points(PdfArray? arr)
        {
            var list = new List<PdfPoint>();
            if (arr is null) return list;
            for (var i = 0; i + 1 < arr.Elements.Count; i += 2)
                list.Add(frame.Normalized(Number(arr.Elements[i]), Number(arr.Elements[i + 1])));
            return list;
        }

        PdfStrokes? strokes = null;
        var shape = tool.Shape();
        var scale = tool.IsMeasure() ? ReadScale(tag) : null;
        if (tool.IsMeasure() && scale is null) return null; // not a measurement we can redraw
        if (tool.IsTextMarkup())
        {
            var pts = Points(Resolve(e["/QuadPoints"]) as PdfArray);
            strokes = new PdfStrokes(pts.Chunk(4).Where(q => q.Length == 4));
        }
        else if (shape is AnnotationTool.Line or AnnotationTool.Arrow) strokes = new PdfStrokes([Points(Resolve(e["/L"]) as PdfArray)]);
        else if (shape is AnnotationTool.Polygon or AnnotationTool.Polyline) strokes = new PdfStrokes([Points(Resolve(e["/Vertices"]) as PdfArray)]);
        else if (tool == AnnotationTool.Ink && Resolve(e["/InkList"]) is PdfArray ink)
            strokes = new PdfStrokes(ink.Elements.Select(Resolve).OfType<PdfArray>().Select(Points));

        PdfRect rect;
        if (strokes is not null)
        {
            if (strokes.Strokes.Count == 0) return null; // geometry gone: nothing to show or move
            rect = strokes.Bounds;
        }
        else
        {
            if (Resolve(e["/Rect"]) is not PdfArray { Elements.Count: 4 } r) return null;
            var p1 = frame.Normalized(Number(r.Elements[0]), Number(r.Elements[1]));
            var p2 = frame.Normalized(Number(r.Elements[2]), Number(r.Elements[3]));
            rect = new PdfRect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Max(p1.X, p2.X), Math.Max(p1.Y, p2.Y));
        }

        var bs = Resolve(e["/BS"]) as PdfDictionary;
        return new PlacedAnnotation
        {
            Id = e.GetString("/NM"),
            Tool = tool,
            Rect = rect,
            Strokes = strokes,
            ColorHex = Hex(Resolve(e["/C"]) as PdfArray) ?? "#000000",
            FillHex = Hex(Resolve(e["/IC"]) as PdfArray),
            Opacity = e.ContainsKey("/CA") ? Number(e["/CA"]) : 1,
            LineWidth = bs is not null && bs.Elements.ContainsKey("/W") ? Number(bs.Elements["/W"]) : 1,
            Text = tool.IsMeasure() ? e.GetString("/Contents") : tag.Elements.GetString("/Text"),
            Measure = scale,
            Subtitle = tag.Elements.ContainsKey("/Sub") ? tag.Elements.GetString("/Sub") : null,
            StampName = tool == AnnotationTool.Stamp && e.ContainsKey("/Name") ? StampName(e.GetName("/Name")) : null,
        };
    }

    private static double Number(PdfItem? item) => Resolve(item) switch
    {
        PdfReal r => r.Value,
        PdfInteger i => i.Value,
        PdfRealObject r => r.Value,
        PdfIntegerObject i => i.Value,
        _ => 0,
    };

    private static string? Hex(PdfArray? rgb)
    {
        if (rgb is not { Elements.Count: 3 }) return null;
        int C(int i) => (int)Math.Round(Math.Clamp(Number(rgb.Elements[i]), 0, 1) * 255);
        return $"#{C(0):X2}{C(1):X2}{C(2):X2}";
    }

    private static string PdfDate(DateTime t)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(t);
        return $"D:{t:yyyyMMddHHmmss}{(offset < TimeSpan.Zero ? '-' : '+')}{Math.Abs(offset.Hours):00}'{Math.Abs(offset.Minutes):00}'";
    }
}
