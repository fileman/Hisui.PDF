using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Glyphs of the review-markup tools, shared by the Annotate panel buttons and the placed-annotation list.</summary>
public static class MarkupGlyphs
{
    public static readonly Geometry Underline = StreamGeometry.Parse("M4 2v6a4 4 0 0 0 8 0V2 M3 14h10");
    public static readonly Geometry StrikeOut = StreamGeometry.Parse("M11.5 4.5C11 3 9.7 2.5 8 2.5 6 2.5 4.5 3.5 4.5 5c0 1 .6 1.7 1.8 2.2 M2 8.5h12 M5 11.5c.5 1.3 1.8 2 3.3 2 2 0 3.2-1 3.2-2.3");
    public static readonly Geometry Squiggly = StreamGeometry.Parse("M4 2v5a4 4 0 0 0 8 0V2 M2 14l1.5-1.5L5 14l1.5-1.5L8 14l1.5-1.5L11 14l1.5-1.5L14 14");
    public static readonly Geometry Line = StreamGeometry.Parse("M2.5 13.5l11-11");
    public static readonly Geometry Arrow = StreamGeometry.Parse("M2.5 13.5l11-11 M7.5 2.5h6v6");
    public static readonly Geometry Ellipse = StreamGeometry.Parse("M8 3c3.6 0 6.5 2.2 6.5 5S11.6 13 8 13 1.5 10.8 1.5 8 4.4 3 8 3z");
    public static readonly Geometry Polygon = StreamGeometry.Parse("M8 1.5l6 4.5-2.5 7.5h-7L2 6z");
    public static readonly Geometry Polyline = StreamGeometry.Parse("M1.5 12.5l4-8 4 6 5-8");
    public static readonly Geometry Ink = StreamGeometry.Parse("M1.5 11c2-3 3.5-6 5-6s.5 6 2 6 2.5-5 4-5 1.5 2 2 3");
    public static readonly Geometry Stamp = StreamGeometry.Parse("M6 2.5h4v3.5l-.8 2h-2.4L6 6z M2.5 8h11v3h-11z M3.5 13.5h9");
    public static readonly Geometry MeasureDistance = StreamGeometry.Parse("M2.5 8h11 M2.5 5v6 M13.5 5v6");
    public static readonly Geometry MeasurePerimeter = StreamGeometry.Parse("M2.5 12.5l3.5-8 4 6 3.5-7 M1 12.5h3 M12 3.5h3");
    public static readonly Geometry MeasureArea = StreamGeometry.Parse("M8 1.5l6 4.5-2.5 7.5h-7L2 6z M5.5 9.5l5-5 M7 11.5l4.5-4.5");

    public static Geometry? For(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Underline => Underline,
        AnnotationTool.StrikeOut => StrikeOut,
        AnnotationTool.Squiggly => Squiggly,
        AnnotationTool.Line => Line,
        AnnotationTool.Arrow => Arrow,
        AnnotationTool.Ellipse => Ellipse,
        AnnotationTool.Polygon => Polygon,
        AnnotationTool.Polyline => Polyline,
        AnnotationTool.Ink => Ink,
        AnnotationTool.Stamp => Stamp,
        AnnotationTool.MeasureDistance => MeasureDistance,
        AnnotationTool.MeasurePerimeter => MeasurePerimeter,
        AnnotationTool.MeasureArea => MeasureArea,
        _ => null,
    };
}

/// <summary>
/// The review-markup tools (real PDF annotations): drawing them on the annotation canvas. Text markup, line, arrow,
/// ellipse and stamp are one drag (a stamp also a click); polygon and polyline take a vertex per click, ink a stroke per
/// drag, both finished by Enter or a double-click and cancelled by Esc. While drawing, <see cref="Sketch"/> holds the shape
/// so far (normalised page coordinates) for the canvas to show. Finishing asks for the tool's options (the annotation
/// dialog), then places the shape as the pending box, committed like every other placed annotation.
/// </summary>
public partial class MainViewModel
{
    private const double TinyDragPx = 5;

    /// <summary>The markup being drawn, for the canvas preview; null when nothing is in progress.</summary>
    [ObservableProperty] private AnnotationInputModel? _sketch;

    private List<List<PdfPoint>>? _sketchStrokes; // the vertices (polygon) or strokes (ink) so far
    private Point _sketchStart;                   // where the drag of a one-drag tool began (canvas pixels)
    private bool _sketchDragging;
    private Size _sketchCanvas;

    /// <summary>True when the active tool is drawn through <see cref="Sketch"/> instead of the area drag.</summary>
    public bool IsMarkupToolActive => ActiveTool.IsMarkupAnnotation();

    /// <summary>The plain dashed drag rectangle: area tools and the stamp (the other markup tools draw their own preview).</summary>
    public bool ShowDragRect => IsDragging && (!IsMarkupToolActive || ActiveTool == AnnotationTool.Stamp);

    private bool IsMultiStepTool => ActiveTool.Shape() is AnnotationTool.Polygon or AnnotationTool.Polyline or AnnotationTool.Ink;

    /// <summary>True while a polygon, polyline or ink drawing is in progress (Enter finishes it, Esc cancels it).</summary>
    public bool HasOpenSketch => IsMultiStepTool && _sketchStrokes is { Count: > 0 };

    private void ClearSketch()
    {
        _sketchStrokes = null;
        _sketchDragging = false;
        Sketch = null;
        IsDragging = false;
        DragRect = default;
    }

    /// <summary>Esc while drawing: drops the polygon or ink in progress; the tool stays armed.</summary>
    public void CancelSketch()
    {
        ClearSketch();
        StatusMessage = CanvasTooltip;
    }

    private PdfPoint Norm(Point p) => new(
        Math.Clamp(p.X / _sketchCanvas.Width, 0, 1),
        Math.Clamp(p.Y / _sketchCanvas.Height, 0, 1));

    private Point Px(PdfPoint p) => new(p.X * _sketchCanvas.Width, p.Y * _sketchCanvas.Height);

    /// <summary>A press on the canvas with a markup tool. True when it finishes the drawing (double-click on a polygon or ink).</summary>
    public bool SketchPressed(Point pos, Size canvas, int clickCount)
    {
        if (_session is null || SelectedPage is null || canvas.Width <= 0 || canvas.Height <= 0) return false;
        _sketchCanvas = canvas;
        var p = Norm(pos);
        switch (ActiveTool.Shape())
        {
            case AnnotationTool.Polygon or AnnotationTool.Polyline:
                if (clickCount >= 2 && _sketchStrokes is { Count: > 0 }) return true;
                _sketchStrokes ??= [[]];
                var vertices = _sketchStrokes[0];
                // A second click on the same spot (the first half of a slow double-click) adds nothing.
                if (vertices.Count == 0 || Distance(Px(vertices[^1]), pos) >= TinyDragPx) vertices.Add(p);
                UpdateSketch(p);
                if (!ActiveTool.IsMeasure()) StatusMessage = _loc["Annotate.Markup.PolygonProgress"]; // a measurement shows its value
                return false;
            case AnnotationTool.Ink:
                if (clickCount >= 2 && _sketchStrokes is { Count: > 0 } done)
                {
                    // The first click of the double-click left a dot: it is part of the gesture, not of the drawing.
                    if (Extent(done[^1]) < TinyDragPx) done.RemoveAt(done.Count - 1);
                    UpdateSketch(null);
                    return true;
                }
                _sketchStrokes ??= [];
                _sketchStrokes.Add([p]);
                _sketchDragging = true;
                UpdateSketch(null);
                return false;
            default: // one drag: text markup, line, arrow, ellipse, stamp
                _sketchStart = pos;
                _sketchDragging = true;
                OnPointerPressed(pos); // the dashed rectangle for the stamp
                UpdateSketch(p);
                return false;
        }
    }

    /// <summary>Pointer moves over the canvas (button down or not: a polygon follows the pointer with its next edge).</summary>
    public void SketchMoved(Point pos)
    {
        if (_sketchCanvas.Width <= 0) return;
        var p = Norm(pos);
        switch (ActiveTool.Shape())
        {
            case AnnotationTool.Polygon or AnnotationTool.Polyline:
                if (_sketchStrokes is { Count: > 0 }) UpdateSketch(p);
                break;
            case AnnotationTool.Ink:
                if (!_sketchDragging || _sketchStrokes is not { Count: > 0 }) return;
                var stroke = _sketchStrokes[^1];
                if (Distance(Px(stroke[^1]), pos) < 1) return; // sub-pixel jitter adds nothing
                stroke.Add(p);
                // Publishing copies every point: at most once a frame, so a long stroke does not cost O(n²) per drag
                // (the release publishes the final state).
                if (Environment.TickCount64 - _sketchPublishedAt >= SketchFrameMs) UpdateSketch(null);
                break;
            default:
                if (!_sketchDragging) return;
                OnPointerMoved(pos);
                UpdateSketch(p);
                break;
        }
    }

    /// <summary>The button went up. True when that finishes the drawing (the one-drag tools).</summary>
    public bool SketchReleased(Point pos)
    {
        if (!_sketchDragging) return false;
        _sketchDragging = false;
        if (ActiveTool == AnnotationTool.Ink)
        {
            // A click is a dot and stays (pencil); only the click that ends the drawing with a double-click is dropped,
            // in SketchPressed.
            UpdateSketch(null);
            if (_sketchStrokes is { Count: > 0 }) StatusMessage = _loc["Annotate.Markup.InkProgress"];
            return false;
        }
        if (IsMultiStepTool) return false;
        IsDragging = false;
        DragRect = default;
        return true;
    }

    /// <summary>Ends the drawing: checks it is big enough, asks for the tool's options and places it as the pending box.</summary>
    public async Task FinishSketchAsync(Point pos, Func<AnnotationTool, Task<AnnotationInputModel?>> getInput)
    {
        var tool = ActiveTool;
        var geometry = BuildSketchGeometry(tool, pos);
        ClearSketch();
        if (geometry is not { } g || SelectedPage is null) return;
        if (tool.IsMeasure())
        {
            await FinishMeasureAsync(tool, g.Strokes!);
            return;
        }

        var model = await getInput(tool);
        if (model is null || model.Tool != tool || ActiveTool != tool) return; // cancelled, or the tool changed meanwhile
        var rect = g.Rect;
        if (tool == AnnotationTool.Stamp && g.Click)
        {
            // A click: the stamp's own size, centred on it (taller with a second line).
            var (w, h) = (StampWidthPt * PixelsPerPoint / _sketchCanvas.Width, (model.Subtitle is null ? 44 : 58) * PixelsPerPoint / _sketchCanvas.Height);
            var (cx, cy) = ((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
            rect = PdfRect.FromLTWH(Math.Clamp(cx - w / 2, 0, Math.Max(0, 1 - w)), Math.Clamp(cy - h / 2, 0, Math.Max(0, 1 - h)), Math.Min(w, 1), Math.Min(h, 1));
        }
        Pending = model with { Rect = rect, Strokes = g.Strokes };
        StatusMessage = _loc["Annotate.Markup.Placed"];
    }

    private const double StampWidthPt = 170;

    private (PdfRect Rect, PdfStrokes? Strokes, bool Click)? BuildSketchGeometry(AnnotationTool tool, Point pos)
    {
        if (_session is null || SelectedPage is null || _sketchCanvas.Width <= 0) return null;
        switch (tool.Shape())
        {
            case AnnotationTool.Polygon or AnnotationTool.Polyline:
            {
                var vertices = _sketchStrokes is { Count: > 0 } s ? s[0] : [];
                if (vertices.Count < (tool.Shape() == AnnotationTool.Polygon ? 3 : 2) || Extent(vertices) < TinyDragPx)
                {
                    StatusMessage = _loc["Annotate.Markup.TooFewPoints"];
                    return null;
                }
                var strokes = new PdfStrokes([vertices]);
                return (strokes.Bounds, strokes, false);
            }
            case AnnotationTool.Ink:
            {
                if (_sketchStrokes is not { Count: > 0 } s) return null;
                var strokes = new PdfStrokes(s);
                return (strokes.Bounds, strokes, false);
            }
        }

        var (from, to) = (Norm(_sketchStart), Norm(pos));
        var (dx, dy) = (Math.Abs(pos.X - _sketchStart.X), Math.Abs(pos.Y - _sketchStart.Y));
        var dragRect = new PdfRect(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Max(from.X, to.X), Math.Max(from.Y, to.Y));
        switch (tool.Shape())
        {
            case AnnotationTool.Stamp:
                // Exempt from the tiny-drag rule like the sticky note: a click places a default-size stamp.
                return (dragRect, null, dx < TinyDragPx || dy < TinyDragPx);
            case AnnotationTool.Line or AnnotationTool.Arrow:
            {
                if (Math.Sqrt(dx * dx + dy * dy) < TinyDragPx) return null;
                var strokes = new PdfStrokes([[from, to]]);
                return (strokes.Bounds, strokes, false);
            }
            case AnnotationTool.Ellipse:
                return dx < TinyDragPx || dy < TinyDragPx ? null : (dragRect, null, false);
            default: // text markup: a drag along the text, even a flat one; a click marks nothing
            {
                if (Math.Max(dx, dy) < TinyDragPx) return null;
                if (TextQuads(from, to) is { } quads) return (quads.Bounds, quads, false);
                // No text under the drag (a scan): mark the dragged area itself, when it is one.
                if (dx < TinyDragPx || dy < TinyDragPx)
                {
                    StatusMessage = _loc["Annotate.Markup.NoText"];
                    return null;
                }
                var area = new PdfStrokes([[new(dragRect.Left, dragRect.Top), new(dragRect.Right, dragRect.Top), new(dragRect.Left, dragRect.Bottom), new(dragRect.Right, dragRect.Bottom)]]);
                return (dragRect, area, false);
            }
        }
    }

    /// <summary>The quads of the words under a text-markup drag (a few pixels of slack around it).</summary>
    private PdfStrokes? TextQuads(PdfPoint from, PdfPoint to) =>
        SelectedPage is { } page && page.Words.Count > 0
            ? PdfStrokes.ForWords(page.Words, from, to, 3 / _sketchCanvas.Width, 3 / _sketchCanvas.Height)
            : null;

    /// <summary>Publishes the drawing so far; <paramref name="cursor"/> is where the pointer is (a drag's end, a polygon's next vertex).</summary>
    private void UpdateSketch(PdfPoint? cursor)
    {
        var tool = ActiveTool;
        PdfStrokes? strokes;
        var rect = default(PdfRect);
        switch (tool.Shape())
        {
            case AnnotationTool.Polygon or AnnotationTool.Polyline:
                var vertices = _sketchStrokes is { Count: > 0 } s ? s[0].ToList() : [];
                if (cursor is { } c) vertices.Add(c);
                strokes = new PdfStrokes([vertices]);
                break;
            case AnnotationTool.Ink:
                strokes = new PdfStrokes(_sketchStrokes ?? []);
                break;
            default:
                var (from, to) = (Norm(_sketchStart), cursor ?? Norm(_sketchStart));
                rect = new PdfRect(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Max(from.X, to.X), Math.Max(from.Y, to.Y));
                strokes = tool.Shape() switch
                {
                    AnnotationTool.Line or AnnotationTool.Arrow => new PdfStrokes([[from, to]]),
                    _ when tool.IsTextMarkup() => TextQuads(from, to),
                    _ => null,
                };
                break;
        }
        // A measurement shows its value as it is drawn: beside the shape and in the status bar.
        var live = tool.IsMeasure() && strokes is not null ? LiveMeasure(tool, strokes) : null;
        Sketch = tool == AnnotationTool.Stamp ? null : new AnnotationInputModel { Tool = tool, Rect = strokes?.Bounds ?? rect, Strokes = strokes, Text = live ?? string.Empty };
        if (live is not null) StatusMessage = live;
        _sketchPublishedAt = Environment.TickCount64;
    }

    private const long SketchFrameMs = 16;
    private long _sketchPublishedAt;

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>The larger side, in canvas pixels, of the box around some normalised points.</summary>
    private double Extent(IReadOnlyCollection<PdfPoint> points) => points.Count == 0
        ? 0
        : Math.Max((points.Max(p => p.X) - points.Min(p => p.X)) * _sketchCanvas.Width, (points.Max(p => p.Y) - points.Min(p => p.Y)) * _sketchCanvas.Height);

    /// <summary>
    /// Marks words <paramref name="from"/>..<paramref name="to"/> of <paramref name="page"/> (a text selection, in
    /// reading order) with <paramref name="tool"/> — highlight, underline or strike-out — in that tool's current
    /// look, with no dialog. Underline and strike-out are one annotation over every line; a highlight is one box per
    /// line. True when something was marked.
    /// </summary>
    public async Task<bool> MarkSelectedTextAsync(PageItemViewModel page, AnnotationTool tool, IReadOnlyList<TextWord> words, int from, int to)
    {
        if (tool is not (AnnotationTool.Highlight or AnnotationTool.Underline or AnnotationTool.StrikeOut)) return false;
        if (_session is null || from < 0 || to >= words.Count || from > to) return false;
        static PdfPoint Centre(PdfRect b) => new((b.Left + b.Right) / 2, (b.Top + b.Bottom) / 2);
        if (PdfStrokes.ForWords(words, Centre(words[from].BoundingBox), Centre(words[to].BoundingBox)) is not { Strokes.Count: > 0 } quads) return false;

        if (!ReferenceEquals(SelectedPage, page)) SelectedPage = page; // the annotation goes on the selected page
        var style = ToolStyles.For(tool);
        if (tool != AnnotationTool.Highlight)
        {
            await ApplyAnnotationAsync(style with { Rect = quads.Bounds, Strokes = quads });
            return true;
        }
        foreach (var line in quads.Strokes)
            await ApplyAnnotationAsync(style with { Rect = new PdfStrokes([line]).Bounds });
        return true;
    }

    /// <summary>Author (/T) of new markup, the same name the comments use.</summary>
    private static string MarkupAuthor => Environment.UserName;
}
