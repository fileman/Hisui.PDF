namespace Hisui.Pdf.Core.Model;

/// <summary>Collects user-provided parameters for a single annotation operation.</summary>
public sealed record AnnotationInputModel
{
    public required AnnotationTool Tool { get; init; }
    public PdfRect Rect { get; init; }
    public string Text { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#FFFF00";
    public string? FillHex { get; init; }
    public double Opacity { get; init; } = 0.4;
    public double LineWidth { get; init; } = 2.0;
    public double FontSizePoints { get; init; } = 12;
    /// <summary>FreeText: cell width in points when every character gets its own cell (boxed forms, e.g. IBAN); 0 = normal text.</summary>
    public double CharPitchPoints { get; init; }
    /// <summary>FreeText: draw a light box behind the text; off when typing straight onto a form.</summary>
    public bool Background { get; init; } = true;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    /// <summary>Form tools: field name (blank = generated). Combo options come one per line in <see cref="Text"/>.</summary>
    public string? FieldName { get; init; }
    public byte[]? ImageBytes { get; init; }
    public WatermarkOptions? WatermarkOptions { get; init; }
    /// <summary>Markup tools: the point geometry (line ends, vertices, ink strokes, text-markup quads), inside <see cref="Rect"/>.</summary>
    public PdfStrokes? Strokes { get; init; }
    /// <summary>Stamp: the PDF stamp name (Approved, Draft, … or Custom); <see cref="Text"/> holds the label drawn on it.</summary>
    public string? StampName { get; init; }
    /// <summary>Stamp: an optional smaller second line (user name and/or date), fixed when the stamp is made.</summary>
    public string? Subtitle { get; init; }
    /// <summary>Measuring tools: the scale the shape is measured at (the value itself is worked out from the geometry).</summary>
    public MeasureScale? Measure { get; init; }

    /// <summary>This model placed in <paramref name="rect"/>, its <see cref="Strokes"/> moved and scaled along with it.</summary>
    public AnnotationInputModel MovedTo(PdfRect rect) =>
        this with { Rect = rect, Strokes = Strokes?.Map(Rect, rect) };

    /// <summary>
    /// This model carried along by an on-screen box that showed <paramref name="shown"/> and now shows
    /// <paramref name="rect"/>: <see cref="Rect"/> and <see cref="Strokes"/> keep their place inside the box. For a box
    /// larger than the geometry (grown to a minimum size around a thin line, a flat quad or a dot), so the growth is not
    /// stretched into the geometry: an unchanged box changes nothing, a wider one leaves the heights alone.
    /// </summary>
    public AnnotationInputModel MovedTo(PdfRect rect, PdfRect shown) =>
        this with { Rect = Rect.Map(shown, rect), Strokes = Strokes?.Map(shown, rect) };
}
