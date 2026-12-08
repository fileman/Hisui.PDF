namespace Hisui.Pdf.Core.Model;

public enum AnnotationTool
{
    None,
    Highlight,
    Rectangle,
    FreeText,
    StickyNote,
    TextEdit,
    ImageOverlay,
    Signature,
    Watermark,
    OcrSelection,
    FormText,
    FormCheckBox,
    FormComboBox,
    FormRadio,
    FormListBox,
    FormSignature,
    /// <summary>A real sticky-note comment (/Text annotation), editable and replyable.</summary>
    Comment,
    /// <summary>A link area to a page or a web address.</summary>
    Link,
    /// <summary>A certificate (PAdES) signature in the dragged area.</summary>
    DigitalSignature,
    /// <summary>Saves the dragged area of the page as a PNG image.</summary>
    CaptureArea,

    // Review markup: real PDF annotations (see AnnotationToolExtensions.IsMarkupAnnotation), not burned into the page.

    /// <summary>/Underline over the words under the drag.</summary>
    Underline,
    /// <summary>/StrikeOut over the words under the drag.</summary>
    StrikeOut,
    /// <summary>/Squiggly over the words under the drag.</summary>
    Squiggly,
    /// <summary>/Line between two points.</summary>
    Line,
    /// <summary>/Line ending in an open arrow head.</summary>
    Arrow,
    /// <summary>/Circle inscribed in the dragged rectangle.</summary>
    Ellipse,
    /// <summary>Closed /Polygon, one vertex per click.</summary>
    Polygon,
    /// <summary>Open /PolyLine, one vertex per click.</summary>
    Polyline,
    /// <summary>Freehand /Ink, one or more strokes.</summary>
    Ink,
    /// <summary>/Stamp with a standard or custom label.</summary>
    Stamp,
}

public static class AnnotationToolExtensions
{
    /// <summary>Tools written as real /Annots entries with an appearance stream (the others are burned into the page).</summary>
    public static bool IsMarkupAnnotation(this AnnotationTool tool) => tool is AnnotationTool.Underline or AnnotationTool.StrikeOut
        or AnnotationTool.Squiggly or AnnotationTool.Line or AnnotationTool.Arrow or AnnotationTool.Ellipse or AnnotationTool.Polygon
        or AnnotationTool.Polyline or AnnotationTool.Ink or AnnotationTool.Stamp;

    /// <summary>Text markup: marks the words under the drag (one quadrilateral per line).</summary>
    public static bool IsTextMarkup(this AnnotationTool tool) => tool is AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Squiggly;
}
