namespace Hisui.Pdf.Core.Model;

public enum FieldFormat { None, Number, Currency, Percent, Date }

public enum FieldAlignment { Left, Center, Right }

/// <summary>Editable properties of a form field (the common subset of field properties).</summary>
public sealed record FormFieldProperties
{
    public required string Name { get; init; }
    public PdfFormFieldType Type { get; init; }
    public string? Tooltip { get; init; }
    public bool Required { get; init; }
    public bool ReadOnly { get; init; }
    /// <summary>Text fields: allow several lines.</summary>
    public bool Multiline { get; init; }
    /// <summary>Text fields: maximum characters (null = unlimited).</summary>
    public int? MaxLength { get; init; }
    /// <summary>Standard font resource: "Helv" (Helvetica), "TiRo" (Times), "Cour" (Courier).</summary>
    public string FontName { get; init; } = "Helv";
    /// <summary>Points; 0 = auto-fit.</summary>
    public double FontSize { get; init; }
    public FieldAlignment Alignment { get; init; }
    /// <summary>Text fields: how the value is formatted (written as AcroForm AF* format/keystroke actions).</summary>
    public FieldFormat Format { get; init; }
    public int Decimals { get; init; } = 2;
    /// <summary>For <see cref="FieldFormat.Date"/>, an AcroForm date pattern such as "dd/mm/yyyy".</summary>
    public string DatePattern { get; init; } = "dd/mm/yyyy";
    /// <summary>Combo/list entries.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];
    /// <summary>Text fields: the standard calculation that computes the value (null = none). Ignored, and the field
    /// left as it is, when <see cref="HasScriptCalculation"/>.</summary>
    public FormCalculation? Calculation { get; init; }
    /// <summary>Read only: the field is computed by a calculate script the app does not run.</summary>
    public bool HasScriptCalculation { get; init; }
    /// <summary>Read only (text fields): the document's own scripts redefine the standard calculation function (or could
    /// not be checked), so the app neither runs nor defines a <see cref="Calculation"/> here; an existing one can still be
    /// removed.</summary>
    public bool CalculationRedefined { get; init; }
}
