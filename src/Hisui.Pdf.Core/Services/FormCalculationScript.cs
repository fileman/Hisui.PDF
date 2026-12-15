using System.Text;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Reads and writes the one calculate script the app understands, Acrobat's standard
/// <c>AFSimple_Calculate("SUM", new Array("a", "b"));</c> (SUM, PRD, AVG, MIN, MAX). The script is never run: a small
/// hand-written scanner (one pass, no backtracking, capped lengths) accepts exactly one call of that function with string
/// literals, tolerating whitespace, either quote style, <c>new Array(…)</c> or <c>[…]</c> and an optional trailing
/// semicolon. Anything else (another function, more statements, an expression, a comment) is not recognised.
/// </summary>
internal static class FormCalculationScript
{
    /// <summary>Longest script read; longer ones are not recognised.</summary>
    public const int MaxScriptLength = 64 * 1024;
    /// <summary>Most field names in one calculation.</summary>
    public const int MaxOperands = 1000;
    /// <summary>Longest field name.</summary>
    public const int MaxNameLength = 1024;

    private const string Function = "AFSimple_Calculate";

    private static readonly (string Code, CalculationOperation Operation)[] Operations =
    [
        ("SUM", CalculationOperation.Sum), ("PRD", CalculationOperation.Product), ("AVG", CalculationOperation.Average),
        ("MIN", CalculationOperation.Minimum), ("MAX", CalculationOperation.Maximum),
    ];

    /// <summary>The calculation <paramref name="script"/> stands for; null when it is not exactly the standard form.</summary>
    public static FormCalculation? Parse(string? script)
    {
        if (script is null || script.Length > MaxScriptLength) return null;
        var s = new Scanner(script);
        s.SkipSpace();
        if (!s.Word(Function)) return null;
        s.SkipSpace();
        if (!s.Char('(')) return null;
        s.SkipSpace();
        if (s.String() is not { } code) return null;
        var operation = Operations.FirstOrDefault(o => o.Code == code);
        if (operation.Code is null) return null;
        s.SkipSpace();
        if (!s.Char(',')) return null;
        s.SkipSpace();

        char close;
        if (s.Char('[')) close = ']';
        else if (s.Word("new") && s.SkipSpace() > 0 && s.Word("Array") && SkipThen(ref s, '(')) close = ')';
        else return null;

        var names = new List<string>();
        s.SkipSpace();
        if (!s.Char(close))
        {
            while (true)
            {
                if (names.Count == MaxOperands || s.String() is not { Length: > 0 } name) return null;
                names.Add(name);
                s.SkipSpace();
                if (s.Char(close)) break;
                if (!s.Char(',')) return null;
                s.SkipSpace();
            }
        }
        s.SkipSpace();
        if (!s.Char(')')) return null;
        s.SkipSpace();
        if (s.Char(';')) s.SkipSpace();
        return s.AtEnd ? new FormCalculation(operation.Operation, names) : null;

        static bool SkipThen(ref Scanner s, char c)
        {
            s.SkipSpace();
            return s.Char(c);
        }
    }

    /// <summary>The standard script for <paramref name="calculation"/>, exactly as Acrobat's own form.</summary>
    /// <exception cref="ArgumentException">An operand name is empty, too long or holds a control character.</exception>
    public static string Write(FormCalculation calculation)
    {
        if (calculation.Operands.Count > MaxOperands)
            throw new ArgumentException($"A calculation can use at most {MaxOperands} fields.", nameof(calculation));
        var code = Operations.First(o => o.Operation == calculation.Operation).Code;
        var sb = new StringBuilder(Function).Append("(\"").Append(code).Append("\", new Array(");
        for (var i = 0; i < calculation.Operands.Count; i++)
        {
            var name = calculation.Operands[i];
            if (!IsValidName(name))
                throw new ArgumentException($"'{name}' is not a usable field name for a calculation.", nameof(calculation));
            if (i > 0) sb.Append(", ");
            sb.Append('"');
            foreach (var c in name)
            {
                if (c is '\\' or '"') sb.Append('\\');
                sb.Append(c);
            }
            sb.Append('"');
        }
        return sb.Append("));").ToString();
    }

    /// <summary>Longest value read as a number; longer ones count as non-numeric.</summary>
    public const int MaxNumberLength = 100;

    /// <summary>
    /// A field value as an operand: empty or non-numeric is 0. A plain invariant number ("1234.5", "-3", "1E-05", the form
    /// values are stored in) is read as is; otherwise the last of '.' and ',' is the decimal separator and the other
    /// groups thousands, a lone ',' is decimal unless <paramref name="commaGroups"/> (the field's number format writes
    /// "1,234.56"), and repeated separators only group. <paramref name="overflow"/>: a number out of
    /// <see cref="decimal"/>'s range (then the result is 0).
    /// </summary>
    public static decimal ParseNumber(string? text, bool commaGroups, out bool overflow)
    {
        TryParseNumber(text, commaGroups, out var value, out overflow);
        return value;
    }

    /// <summary><see cref="ParseNumber"/>, telling whether <paramref name="text"/> was a number at all (empty and
    /// non-numeric text read as 0 but are not numbers).</summary>
    public static bool TryParseNumber(string? text, bool commaGroups, out decimal value, out bool overflow)
    {
        value = 0;
        overflow = false;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxNumberLength) return false;
        var s = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray()); // white space groups digits (U+202F included)
        if (TryInvariant(s, out value, out overflow)) return true;
        if (overflow) return false;

        var (commas, dots) = (s.Count(c => c == ','), s.Count(c => c == '.'));
        char? dec, group;
        if (commas > 0 && dots > 0)
        {
            (dec, group) = s.LastIndexOf(',') > s.LastIndexOf('.') ? (',', '.') : ('.', ',');
            if ((dec == ',' ? commas : dots) > 1) return false;
        }
        else if (commas > 0) (dec, group) = commas == 1 && !commaGroups ? ((char?)',', (char?)null) : ((char?)null, (char?)',');
        else if (dots > 1) (dec, group) = (null, '.');
        else return false;

        var normalized = new string(s.Where(c => c != group).Select(c => c == dec ? '.' : c).ToArray());
        return TryInvariant(normalized, out value, out overflow);

        static bool TryInvariant(string s, out decimal value, out bool overflow)
        {
            overflow = false;
            if (decimal.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return true;
            // A well-formed number decimal cannot hold ("1E+40"): an error, not a zero. "Infinity"/"NaN" are not numbers here.
            overflow = !s.Any(c => char.IsLetter(c) && c is not ('e' or 'E')) &&
                       double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
            value = 0;
            return false;
        }
    }

    /// <summary>Significant digits a result keeps (Acrobat's doubles show about as many).</summary>
    public const int SignificantDigits = 15;

    /// <summary><paramref name="value"/> rounded to <see cref="SignificantDigits"/> significant digits (half away from
    /// zero). Throws <see cref="OverflowException"/> when rounding up leaves decimal's range.</summary>
    public static decimal RoundSignificant(decimal value)
    {
        if (value == 0) return 0;
        var abs = Math.Abs(value);
        var exponent = 0; // floor(log10(abs))
        if (abs >= 1)
            for (var t = Math.Truncate(abs / 10); t >= 1; t = Math.Truncate(t / 10)) exponent++;
        else
            for (var t = abs; t < 1; t *= 10) exponent--;
        var decimals = SignificantDigits - 1 - exponent;
        if (decimals >= 0) return Math.Round(value, Math.Min(decimals, 28), MidpointRounding.AwayFromZero);
        var scale = 1m;
        for (var i = 0; i < -decimals; i++) scale *= 10;
        return Math.Round(value / scale, MidpointRounding.AwayFromZero) * scale;
    }

    /// <summary>A result as stored in the field: the shortest invariant text ("1234.5", "-3", "0.333333333333333").</summary>
    public static string FormatNumber(decimal value) =>
        value.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A name the script can carry and <see cref="Parse"/> reads back: not empty, not too long, no control or
    /// line-break character.</summary>
    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= MaxNameLength && !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    /// <summary>Cursor over the script. Every method consumes only on success and moves forward, so a scan is linear.</summary>
    private ref struct Scanner(string text)
    {
        private readonly string _text = text;
        private int _at;

        public readonly bool AtEnd => _at == _text.Length;

        /// <summary>Skips JavaScript white space and line breaks; returns how many characters.</summary>
        public int SkipSpace()
        {
            var start = _at;
            while (_at < _text.Length && _text[_at] is ' ' or '\t' or '\n' or '\r' or '\v' or '\f' or '\u00A0' or '\uFEFF' or '\u2028' or '\u2029')
                _at++;
            return _at - start;
        }

        public bool Char(char c)
        {
            if (_at >= _text.Length || _text[_at] != c) return false;
            _at++;
            return true;
        }

        /// <summary><paramref name="word"/> as a whole identifier (not the start of a longer one).</summary>
        public bool Word(string word)
        {
            if (string.CompareOrdinal(_text, _at, word, 0, word.Length) != 0) return false;
            var end = _at + word.Length;
            if (end > _text.Length || (end < _text.Length && (char.IsLetterOrDigit(_text[end]) || _text[end] is '_' or '$'))) return false;
            _at = end;
            return true;
        }

        /// <summary>A string literal in single or double quotes; escapes \\ \" \' only. Null (nothing consumed) when
        /// there is none, it is unterminated, too long, or holds another escape or a line break.</summary>
        public string? String()
        {
            if (_at >= _text.Length || _text[_at] is not ('"' or '\'')) return null;
            var quote = _text[_at];
            var sb = new StringBuilder();
            for (var i = _at + 1; i < _text.Length; i++)
            {
                var c = _text[i];
                if (c == quote)
                {
                    _at = i + 1;
                    return sb.ToString();
                }
                if (c is '\n' or '\r' or '\u2028' or '\u2029' || sb.Length >= MaxNameLength) return null;
                if (c == '\\')
                {
                    if (++i >= _text.Length || _text[i] is not ('\\' or '"' or '\'')) return null;
                    c = _text[i];
                }
                sb.Append(c);
            }
            return null;
        }
    }
}
