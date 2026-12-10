namespace Hisui.Pdf.Core.Model;

/// <summary>The standard calculations of a text field (Acrobat's "Value is the … of the following fields").</summary>
public enum CalculationOperation { Sum, Product, Average, Minimum, Maximum }

/// <summary>What computes a field's value.</summary>
public enum FieldCalculationKind
{
    /// <summary>Nothing: the user types the value.</summary>
    None,
    /// <summary>A standard calculation (<see cref="FormCalculation"/>) the app evaluates itself.</summary>
    Standard,
    /// <summary>A calculate script the app does not run: the value is left as it is.</summary>
    Script,
}

/// <summary>
/// A standard field calculation: <see cref="Operation"/> over the values of <see cref="Operands"/> (fully qualified field
/// names; a name of a parent field stands for all the fields under it). Stored in the PDF as the calculate action
/// <c>AFSimple_Calculate("SUM", new Array("a", "b"));</c> plus an entry in the form's calculation order (/CO).
/// </summary>
public sealed record FormCalculation(CalculationOperation Operation, IReadOnlyList<string> Operands)
{
    public bool Equals(FormCalculation? other) =>
        other is not null && Operation == other.Operation && Operands.SequenceEqual(other.Operands, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Operation);
        foreach (var name in Operands) hash.Add(name, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>Outcome of filling and/or recalculating a form.</summary>
/// <param name="Pdf">The updated document; the very array passed in when nothing changed.</param>
public sealed record FormCalculationResult(byte[] Pdf)
{
    /// <summary>Calculated fields whose value changed.</summary>
    public int Updated { get; init; }
    /// <summary>Calculated fields left unchanged because the result is out of range.</summary>
    public IReadOnlyList<string> Overflowed { get; init; } = [];
    /// <summary>Calculated fields left unchanged because an operand names no field (as Acrobat, whose script stops).</summary>
    public IReadOnlyList<string> Unresolved { get; init; } = [];
    /// <summary>Calculated fields left unchanged because a signature locks them (its /Lock or FieldMDP list, or a signature
    /// the app cannot check, which locks them all).</summary>
    public IReadOnlyList<string> Locked { get; init; } = [];
    /// <summary>The calculation order, the operands or the script text were too many: only part of the calculations ran.</summary>
    public bool LimitReached { get; init; }
}
