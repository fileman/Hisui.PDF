using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// The look (colour, opacity, line width, fill) of the drawing tools that need nothing else from the user: kept per
/// tool for the running session, shown in the command bar while the tool is active and used for each drawing, so
/// drawing one doesn't stop at a dialog. The annotation dialog reads and writes the same values.
/// </summary>
internal static class ToolStyles
{
    private static readonly Dictionary<AnnotationTool, AnnotationInputModel> s_last = [];

    /// <summary>True for the tools whose only options are their look.</summary>
    public static bool Has(AnnotationTool tool) => tool is AnnotationTool.Highlight or AnnotationTool.Rectangle
        or AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Squiggly
        or AnnotationTool.Line or AnnotationTool.Arrow or AnnotationTool.Polyline or AnnotationTool.Ink
        or AnnotationTool.Ellipse or AnnotationTool.Polygon || tool.IsMeasure();

    public static bool HasOpacity(AnnotationTool tool) => Has(tool) && tool != AnnotationTool.Rectangle;

    public static bool HasLineWidth(AnnotationTool tool) => tool is AnnotationTool.Rectangle or AnnotationTool.Line
        or AnnotationTool.Arrow or AnnotationTool.Polyline or AnnotationTool.Ink or AnnotationTool.Ellipse or AnnotationTool.Polygon || tool.IsMeasure();

    public static bool HasFill(AnnotationTool tool) => tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.Polygon;

    /// <summary>The tool's look as last set, or its default.</summary>
    public static AnnotationInputModel For(AnnotationTool tool) => s_last.TryGetValue(tool, out var last) ? last : Default(tool);

    public static void Set(AnnotationInputModel style)
    {
        if (Has(style.Tool)) s_last[style.Tool] = Default(style.Tool) with
        {
            ColorHex = style.ColorHex, FillHex = style.FillHex, Opacity = style.Opacity, LineWidth = style.LineWidth,
        };
    }

    private static AnnotationInputModel Default(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Highlight => new() { Tool = tool, ColorHex = "#FFFF00", Opacity = 0.4 },
        AnnotationTool.Rectangle => new() { Tool = tool, ColorHex = "#FF0000", Opacity = 0.4 },
        AnnotationTool.Underline => new() { Tool = tool, ColorHex = "#0000FF", Opacity = 1.0 },
        AnnotationTool.Squiggly => new() { Tool = tool, ColorHex = "#00A000", Opacity = 1.0 },
        _ when tool.IsMeasure() => new() { Tool = tool, ColorHex = "#FF0000", Opacity = 1.0, LineWidth = 1 }, // a thin dimension line
        _ => new() { Tool = tool, ColorHex = "#FF0000", Opacity = 1.0 },
    };
}
