using System.IO.Compression;
using System.Text;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Calculated fields (Acrobat's Calculate tab). A field listed in the form's calculation order (/CO) whose calculate
/// action (/AA /C) holds the standard <c>AFSimple_Calculate</c> script (see <see cref="FormCalculationScript"/>) is
/// evaluated natively, never run, after every change of field values, in /CO order, in one pass as Acrobat does (a cycle
/// between fields ends there). Any other calculate script is left untouched and not evaluated, and so is a standard one
/// in a document whose own document-level JavaScript mentions <c>AFSimple_Calculate</c> (it may redefine it) or cannot
/// be read within the script budget. Opening a document never recalculates: Acrobat does not either. Every read of the
/// file's objects is type-checked, every walk bounded, and the script text one pass reads (inflated streams included) is
/// capped in total (<see cref="MaxScriptBytesPerPass"/>).
/// </summary>
internal sealed partial class PdfFormService
{
    /// <summary>Most /CO entries recomputed in one pass; further ones are left and the result says so.</summary>
    internal const int MaxCalculationOrder = 10_000;
    /// <summary>Most operand names and values read in one pass (all calculations together).</summary>
    internal const int MaxOperandReads = 200_000;
    /// <summary>Most script text one pass reads, all scripts together: string lengths plus the bytes of streams, both as
    /// stored and as inflated.
    /// Past it a calculate script counts as a script not run, a number format as having no thousands grouping, and the
    /// document-level JavaScript as redefining the calculation.</summary>
    internal const int MaxScriptBytesPerPass = 16 * 1024 * 1024;
    /// <summary>Longest number-format script read (AFNumber_Format calls are a few dozen characters).</summary>
    internal const int MaxFormatScriptLength = 4096;

    public Task<FormCalculationResult> FillAndCalculateAsync(byte[] pdf, IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(values);
        return Task.Run(() =>
        {
            // A source with no form, as an edit reads it, is left as it is before anything refuses it (a merged
            // document's form data import is not refused for a source without fields whose page tree can't be edited).
            // A name asked for and not written (no form, or not a field of its /Fields tree: a widget only
            // listed in a page's /Annots) is told in NotFilled, so a caller never takes the value for written.
            using var doc = UnreliableRead.OpenForEditIf(pdf, bytes => HasForm(bytes, needsFields: true), ct); // as PDFium reads it
            if (doc is null ||
                Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro ||
                Resolve(acro.Elements["/Fields"]) is not PdfArray fields)
                return new FormCalculationResult(pdf) { NotFilled = [.. values.Keys] };

            var filled = values.Count > 0 ? FillValues(doc, fields, values, ct) : [];
            if (filled.Count > 0) DropXfa(doc, acro); // XFA's copy of the old values goes too
            IReadOnlyList<string> notFilled = [.. values.Keys.Where(k => !filled.Contains(k))];
            var outcome = Recalculate(doc, ct);
            if (filled.Count == 0 && outcome.Updated == 0) return outcome.ToResult(pdf) with { NotFilled = notFilled };
            acro.Elements.SetBoolean("/NeedAppearances", true);
            var mayRetain = MayRetainDropped(doc, ct);
            return outcome.ToResult(Save(doc)) with { NotFilled = notFilled, MayRetainRemovedData = mayRetain };
        }, ct);
    }

    /// <summary>Whether <paramref name="pdf"/> (an Import open, nothing flattened) has an /AcroForm dictionary,
    /// with a /Fields array when <paramref name="needsFields"/>: the condition the reset and the fill find nothing to do
    /// without. Unreadable: true, the edit then refuses it as before. So is a read PDFsharp may not make as
    /// PDFium does (<see cref="UnreliableRead.IsFlagged"/>: the raw bytes of a source with no checked copy), where it
    /// could miss an /AcroForm PDFium reads.</summary>
    private static bool HasForm(byte[] pdf, bool needsFields)
    {
        try
        {
            using var doc = UnreliableRead.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);
            if (UnreliableRead.IsFlagged(doc)) return true;
            return Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary acro &&
                   (!needsFields || Resolve(acro.Elements["/Fields"]) is PdfArray);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return true;
        }
    }

    private sealed record CalcOutcome(int Updated, IReadOnlyList<string> Overflowed, IReadOnlyList<string> Unresolved,
        IReadOnlyList<string> Locked, bool LimitReached)
    {
        public static readonly CalcOutcome None = new(0, [], [], [], false);

        public FormCalculationResult ToResult(byte[] pdf) => new(pdf)
        {
            Updated = Updated, Overflowed = Overflowed, Unresolved = Unresolved, Locked = Locked, LimitReached = LimitReached,
        };
    }

    /// <summary>
    /// Recomputes the calculated fields of <paramref name="doc"/> in /CO order, once each. Entries that are missing,
    /// repeated, of the wrong type, not in the field tree, not text fields or without a standard calculation are skipped.
    /// A field is left as it is (and listed) when a signature locks it (see <see cref="SignatureLocks"/>), when an operand
    /// names no field, or when the result is out of range. Sets /V only where the value changes numerically; the caller
    /// sets /NeedAppearances and saves. Called after every user edit of the document, never on open.
    /// </summary>
    private static CalcOutcome Recalculate(PdfDocument doc, CancellationToken ct)
    {
        if (Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro ||
            Resolve(acro.Elements["/CO"]) is not PdfArray { Elements.Count: > 0 } order ||
            Resolve(acro.Elements["/Fields"]) is not PdfArray fields)
            return CalcOutcome.None;

        var reader = new CalcReader(doc);
        var tree = new FieldIndex(fields, ct);
        if (tree.Exhausted) return CalcOutcome.None with { LimitReached = true }; // an incomplete index: compute nothing
        SignatureLocks? locks = null; // read once a calculation is to be computed

        var updated = 0;
        List<string> overflowed = [], unresolved = [], locked = [];
        var limit = order.Elements.Count > MaxCalculationOrder;
        var budget = MaxOperandReads;
        var done = PdfTreeWalk.NewVisited();
        Dictionary<PdfDictionary, List<PdfDictionary>>? byField = null;
        var count = Math.Min(order.Elements.Count, MaxCalculationOrder);
        for (var i = 0; i < count; i++)
        {
            if ((i & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            if (Resolve(order.Elements[i]) is not PdfDictionary field || !done.Add(field)) continue;
            if (!tree.NameOf.TryGetValue(field, out var name) || !tree.IsTerminal(field) || InheritedName(field, "/FT") != "/Tx") continue;
            if (reader.Read(field) is not (FieldCalculationKind.Standard, { } calculation)) continue;
            locks ??= SignatureLocks.Read(fields, tree, ct);
            // A field known by more than one name (two routes, or a /Parent chain other than its route) could be listed
            // in a lock under any of them: with any lock in the document it is not written.
            if (locks.IsLocked(name) || (locks.LocksAny && (tree.HasOtherNames(field) || FullName(field) != name)))
            {
                locked.Add(name);
                continue;
            }
            var (value, state) = Evaluate(calculation, tree, reader, ref budget, ct);
            if (state == EvaluationState.Exhausted)
            {
                limit = true;
                break;
            }
            if (state == EvaluationState.Unresolved)
            {
                unresolved.Add(name);
                continue;
            }
            if (state == EvaluationState.Overflow)
            {
                overflowed.Add(name);
                continue;
            }
            var stored = RawValue(field, reader.Values);
            if (FormCalculationScript.TryParseNumber(stored, reader.CommaGroups(field), out var current, out _) && current == value)
                continue; // the same number, maybe written differently: not rewritten
            DetachInheritedValue(field, reader.Values, byField ??= WidgetsByField(doc), ct); // nor kept by a parent's /V
            field.Elements.SetString("/V", FormCalculationScript.FormatNumber(value));
            DropValueCopies(field, byField ??= WidgetsByField(doc)); // the old total is not shown by its appearance
            updated++;
        }
        if (updated > 0) DropXfa(doc, acro); // nor by the XFA data
        return new CalcOutcome(updated, overflowed, unresolved, locked, limit || reader.LimitReached);
    }

    private enum EvaluationState { Done, Overflow, Unresolved, Exhausted }

    /// <summary>The value of <paramref name="calculation"/>, rounded to 15 significant digits. Overflow: out of range;
    /// Unresolved: an operand names no field (Acrobat's script stops there and the value stays); Exhausted: the operand
    /// budget ran out. A parent's name stands for every field under it; empty and non-numeric values count as 0 (AVG
    /// divides by every operand counted).</summary>
    private static (decimal Value, EvaluationState State) Evaluate(FormCalculation calculation, FieldIndex tree, CalcReader reader,
        ref int budget, CancellationToken ct)
    {
        var op = calculation.Operation;
        var acc = op == CalculationOperation.Product ? 1m : 0m;
        var n = 0;
        try
        {
            foreach (var operand in calculation.Operands)
            {
                if (--budget < 0) return (0, EvaluationState.Exhausted);
                if ((budget & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                if (!tree.ByName.TryGetValue(operand, out var node)) return (0, EvaluationState.Unresolved);
                var terminals = tree.TerminalsOf(operand, node, ref budget);
                if (terminals is null) return (0, EvaluationState.Exhausted);
                foreach (var terminal in terminals)
                {
                    if (--budget < 0) return (0, EvaluationState.Exhausted);
                    if ((budget & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    FormCalculationScript.TryParseNumber(RawValue(terminal, reader.Values), reader.CommaGroups(terminal), out var v, out var overflow);
                    if (overflow) return (0, EvaluationState.Overflow);
                    acc = op switch
                    {
                        CalculationOperation.Product => acc * v,
                        CalculationOperation.Minimum => n == 0 ? v : Math.Min(acc, v),
                        CalculationOperation.Maximum => n == 0 ? v : Math.Max(acc, v),
                        _ => acc + v,
                    };
                    n++;
                }
            }
            if (op == CalculationOperation.Average && n > 0) acc /= n;
            return (FormCalculationScript.RoundSignificant(acc), EvaluationState.Done);
        }
        catch (OverflowException)
        {
            return (0, EvaluationState.Overflow);
        }
    }

    /// <summary>A field's value as text: a string, a name (without the slash) or the first entry of an array.</summary>
    private static string RawValue(PdfDictionary field, FieldReads reads) => Inherited(field, "/V") switch
    {
        PdfString s => s.Value,
        PdfStringObject s => s.Value,
        PdfDictionary { Stream: not null } d => reads.TextValue(d) ?? "", // a text stream
        PdfName n => n.Value[1..],
        PdfArray a when a.Elements.Count > 0 => (Resolve(a.Elements[0]) as PdfString)?.Value ?? "",
        _ => "",
    };

    /// <summary>The most characters of a field value held in a text stream that are read.</summary>
    internal const int MaxStreamValueChars = 64 * 1024;

    /// <summary>
    /// What one pass over a document's fields (a listing, a fill, a
    /// recalculation, an export or a reset) reads of their values and of their trees, each read once: a field value held
    /// in a stream once per stream object, every one charged to one <see cref="ScriptBudget"/> for the pass; whether a
    /// /Kids array names a field once per array. A stream or a /Kids array shared by many fields, or a field reached by
    /// many routes, is not read again for each.
    /// </summary>
    private sealed partial class FieldReads
    {
        private readonly ScriptBudget _budget = new();
        private readonly Dictionary<PdfDictionary, string?> _streams = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfArray, bool> _namesFields = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, bool> _holdsAValue = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, Dictionary<PdfDictionary, (PdfDictionary? Owner, int Distance)>> _owners = new(StringComparer.Ordinal);
        private long _detachWork;

        /// <summary>The most steps (entries of /Kids arrays looked at, /Parent links followed
        /// for the nearest /V) one pass spends handing parents' values on (<see cref="DetachInheritedValue"/>).</summary>
        public const long MaxDetachWork = 10L * PdfTreeWalk.RouteWalk.MaxVisits;

        /// <summary>Counts one step of handing parents' values on; false once the pass is over
        /// <see cref="MaxDetachWork"/> (traced once: what is left of it is not handed on).</summary>
        public bool DetachStep()
        {
            if (++_detachWork <= MaxDetachWork) return true;
            if (_detachWork == MaxDetachWork + 1)
                System.Diagnostics.Trace.TraceWarning($"Hisui.Pdf: handing parents' field values on stopped after {MaxDetachWork} steps; the rest is not handed on.");
            return false;
        }

        /// <summary>The pass is over <see cref="MaxDetachWork"/>.</summary>
        public bool DetachExhausted => _detachWork > MaxDetachWork;

        /// <summary><paramref name="d"/> or the nearest of its /Parent ancestors that has
        /// <paramref name="key"/> (null: none within <see cref="PdfTreeWalk.MaxDepth"/>, or a loop), once per dictionary
        /// and key in the pass: every dictionary on the way is noted with the answer, so a long chain shared by many
        /// fields is followed once. /V changes as values are handed on: its answers are forgotten then
        /// (<see cref="ForgetValueOwners"/>); /FT and /Ff do not change in a pass. With <paramref name="charged"/>, each
        /// link followed is a <see cref="DetachStep"/> (null once over).
        /// As <see cref="PdfTreeWalk.SelfAndAncestors"/> reads it, for every
        /// dictionary: each answer is noted with how far up the holder is (one within reach of a dictionary below need not
        /// be of the one asked), and a walk stopped at the depth limit notes only the dictionary asked (the null noted for
        /// the whole chain made a field joining it lower lose its type, so a reset or an export skipped it).</summary>
        public PdfDictionary? Owner(PdfDictionary d, string key, bool charged = false)
        {
            if (!_owners.TryGetValue(key, out var memo)) _owners[key] = memo = new(ReferenceEqualityComparer.Instance);
            if (memo.TryGetValue(d, out var known)) return known.Owner;
            var chain = new List<PdfDictionary>();
            var seen = PdfTreeWalk.NewVisited();
            PdfDictionary? owner = null;
            var at = 0; // how far up from d the owner is
            var certain = true; // the walk ended (no parent, a loop, a holder or a known answer), not at the depth limit
            for (PdfDictionary? x = d; x is not null; x = Resolve(x.Elements["/Parent"]) as PdfDictionary)
            {
                if (seen.Count >= PdfTreeWalk.MaxDepth)
                {
                    certain = false;
                    break;
                }
                if (!seen.Add(x)) break; // a loop: no holder up from any of the chain
                if (charged && !DetachStep()) return null;
                if (memo.TryGetValue(x, out known))
                {
                    if (known.Owner is not null) (owner, at) = (known.Owner, chain.Count + known.Distance);
                    break;
                }
                chain.Add(x);
                if (x.Elements.ContainsKey(key))
                {
                    (owner, at) = (x, chain.Count - 1);
                    break;
                }
            }
            for (var i = 0; i < chain.Count; i++)
            {
                if (owner is not null)
                    memo[chain[i]] = at - i < PdfTreeWalk.MaxDepth ? (owner, at - i) : (null, 0); // beyond its reach: none
                else if (certain || i == 0)
                    memo[chain[i]] = (null, 0);
            }
            return owner is not null && at < PdfTreeWalk.MaxDepth ? owner : null;
        }

        /// <summary>The answers for /V are no longer true (a value was handed on or written).</summary>
        public void ForgetValueOwners() => _owners.Remove("/V");

        private PdfItem? Inherited(PdfDictionary d, string key) => Owner(d, key) is { } owner ? Resolve(owner.Elements[key]) : null;

        /// <summary>The field type (/FT, inherited), read once per dictionary in the pass.</summary>
        public string FieldType(PdfDictionary d) => (Inherited(d, "/FT") as PdfName)?.Value ?? "";

        /// <summary>The field flags (/Ff, inherited), read once per dictionary in the pass.</summary>
        public int FieldFlags(PdfDictionary d) => Inherited(d, "/Ff") switch
        {
            PdfInteger i => i.Value,
            PdfReal r => (int)r.Value,
            _ => 0,
        };

        /// <summary>Whether <paramref name="field"/> holds a value of its own: a terminal field (no kid with a
        /// name of its own, as <see cref="TerminalValues"/> reads it) that is not a signature or a push button. Once per dictionary in the pass.</summary>
        public bool HoldsAValue(PdfDictionary field)
        {
            if (_holdsAValue.TryGetValue(field, out var holds)) return holds;
            var ft = IsTerminalField(field) ? FieldType(field) : null;
            return _holdsAValue[field] = ft is not null && ft != "/Sig" && !(ft == "/Btn" && (FieldFlags(field) & PushButtonFlag) != 0);
        }

        /// <summary>A text value as PDFium reads it: a string, direct or indirect, or a text
        /// stream (unfiltered or Flate, at most <see cref="MaxStreamValueChars"/> characters). Null for anything else, or a
        /// stream that cannot be read so, or not within the pass's budget (it is then counted as a copy of the value:
        /// <see cref="HoldsValueCopies"/>).</summary>
        public string? TextValue(PdfItem? value)
        {
            switch (value)
            {
                case PdfString s:
                    return s.Value;
                case PdfStringObject s:
                    return s.Value;
                case PdfDictionary { Stream: not null } stream:
                    if (!_streams.TryGetValue(stream, out var text))
                        _streams[stream] = text = ReadScript(stream, MaxStreamValueChars, _budget);
                    return text;
                default:
                    return null;
            }
        }

        /// <summary>A field with no kid that has a name of its own (a parent of named fields holds no value).</summary>
        public bool IsTerminalField(PdfDictionary field)
        {
            if (field.Elements.GetArray("/Kids") is not { } kids) return true;
            if (!_namesFields.TryGetValue(kids, out var names))
                _namesFields[kids] = names = kids.Elements.Select(Resolve).OfType<PdfDictionary>().Any(k => StringEntry(k, "/T").Length > 0);
            return !names;
        }
    }

    /// <summary>A number-format script writes "1,234.56" (AFNumber_Format separator style 0): a lone comma in the field's
    /// value groups thousands rather than marking decimals.</summary>
    private static bool CommaGroupsThousands(string js)
    {
        const string Call = "AFNumber_Format(";
        var at = js.IndexOf(Call, StringComparison.Ordinal);
        if (at < 0) return false;
        var i = at + Call.Length;
        // AFNumber_Format(nDec, sepStyle, …): skip the decimals argument, read the separator style.
        while (i < js.Length && (char.IsWhiteSpace(js[i]) || char.IsAsciiDigit(js[i]))) i++;
        if (i >= js.Length || js[i] != ',') return false;
        i++;
        while (i < js.Length && char.IsWhiteSpace(js[i])) i++;
        return i < js.Length && js[i] == '0' && (i + 1 >= js.Length || !char.IsAsciiDigit(js[i + 1]));
    }

    // ── reading and writing a field's calculation ────────────────────────────

    /// <summary>
    /// How the fields of one document are calculated, as reported to the app: a field counts as calculated only when it
    /// is in the calculation order (/CO), as viewers treat it; its standard script counts as a script the app does not
    /// run when the document's own scripts may redefine the function (<see cref="Redefined"/>). Scripts are parsed once
    /// per script object, number formats read once per script object, and all script text read is charged to one
    /// <see cref="ScriptBudget"/>.
    /// </summary>
    private sealed class CalcReader
    {
        private readonly PdfDocument _doc;
        private readonly HashSet<PdfDictionary> _order = PdfTreeWalk.NewVisited();
        private readonly ScriptBudget _budget = new();
        private readonly Dictionary<object, FormCalculation?> _parsed = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<object, bool> _commaGroups = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<object, string> _formats = new(ReferenceEqualityComparer.Instance);
        private bool? _redefined;

        /// <summary>The field values (and trees) this pass reads, each once (<see cref="FieldReads"/>).</summary>
        public FieldReads Values { get; } = new();

        public CalcReader(PdfDocument doc)
        {
            _doc = doc;
            if (Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary acro && Resolve(acro.Elements["/CO"]) is PdfArray order)
                foreach (var item in order.Elements.Take(MaxCalculationOrder))
                    if (Resolve(item) is PdfDictionary field) _order.Add(field);
        }

        /// <summary>The document's own scripts may redefine <c>AFSimple_Calculate</c> (see
        /// <see cref="DocumentScriptsRedefine"/>): standard calculations are then neither run nor defined. Read on first
        /// use.</summary>
        public bool Redefined => _redefined ??= DocumentScriptsRedefine(_doc, _budget);

        /// <summary>The widget's (inherited) number or date format script, /AA /F /JS: a string as it is; a stream read
        /// like a calculate script (see <see cref="ReadScript"/>: at most <see cref="MaxFormatScriptLength"/> characters,
        /// charged to the budget, once per stream); "" for anything else, or a stream that cannot be read.</summary>
        public string FormatScript(PdfDictionary widget)
        {
            if ((Inherited(widget, "/AA") as PdfDictionary)?.Elements.GetDictionary("/F") is not { } format) return "";
            if (Resolve(format.Elements["/JS"]) is not PdfDictionary { Stream: not null } script) return StringEntry(format, "/JS");
            if (!_formats.TryGetValue(script, out var text))
                _formats[script] = text = ReadScript(script, MaxFormatScriptLength, _budget) ?? "";
            return text;
        }

        /// <summary>The script budget ran out: some scripts were not read.</summary>
        public bool LimitReached => _budget.Exhausted;

        /// <summary>The field's calculation as the app runs it: a standard one only when it is in /CO and the document
        /// does not redefine the function.</summary>
        public (FieldCalculationKind Kind, FormCalculation? Calculation) Read(PdfDictionary field)
        {
            var (kind, calculation) = ReadDefined(field);
            return kind == FieldCalculationKind.Standard && Redefined ? (FieldCalculationKind.Script, null) : (kind, calculation);
        }

        /// <summary>The field's calculation as the file defines it: its calculate action when it is in /CO, whatever the
        /// document's own scripts do.</summary>
        public (FieldCalculationKind Kind, FormCalculation? Calculation) ReadDefined(PdfDictionary field) =>
            _order.Contains(field) ? ReadRaw(field) : (FieldCalculationKind.None, null);

        /// <summary>The field's calculate action (/AA /C), whether or not it is in /CO: the standard calculation, another
        /// script (also one that cannot be read within the budget), or nothing.</summary>
        public (FieldCalculationKind Kind, FormCalculation? Calculation) ReadRaw(PdfDictionary field)
        {
            if (Resolve(field.Elements["/AA"]) is not PdfDictionary aa || Resolve(aa.Elements["/C"]) is not PdfDictionary action)
                return (FieldCalculationKind.None, null);
            // A chained action (/Next) would run more than the calculation: not something the app evaluates.
            if (Resolve(action.Elements["/S"]) is not PdfName { Value: "/JavaScript" } || action.Elements.ContainsKey("/Next"))
                return (FieldCalculationKind.Script, null);
            var item = Resolve(action.Elements["/JS"]);
            if (item is null) return (FieldCalculationKind.Script, null);
            if (!_parsed.TryGetValue(item, out var calculation))
                _parsed[item] = calculation = FormCalculationScript.Parse(ReadScript(item, FormCalculationScript.MaxScriptLength, _budget));
            return calculation is null ? (FieldCalculationKind.Script, null) : (FieldCalculationKind.Standard, calculation);
        }

        /// <summary>The field's number format writes "1,234.56" (see <see cref="CommaGroupsThousands(string)"/>); a
        /// format script longer than <see cref="MaxFormatScriptLength"/> or past the budget does not.</summary>
        public bool CommaGroups(PdfDictionary field)
        {
            if (Resolve(field.Elements["/AA"]) is not PdfDictionary aa || Resolve(aa.Elements["/F"]) is not PdfDictionary format ||
                Resolve(format.Elements["/JS"]) is not { } item)
                return false;
            if (!_commaGroups.TryGetValue(item, out var groups))
                _commaGroups[item] = groups = ReadScript(item, MaxFormatScriptLength, _budget) is { } js && CommaGroupsThousands(js);
            return groups;
        }
    }

    /// <summary>Script text one pass may still read (<see cref="MaxScriptBytesPerPass"/>), charged as it is read.</summary>
    private sealed class ScriptBudget
    {
        private long _left;

        /// <summary>A budget of <paramref name="bytes"/> (the XFA reads have one of their own).</summary>
        public ScriptBudget(long bytes = MaxScriptBytesPerPass) => _left = bytes;

        public long Left => _left;

        /// <summary>A read went past the budget.</summary>
        public bool Exhausted { get; private set; }

        /// <summary>Takes <paramref name="bytes"/> from the budget; false (and <see cref="Exhausted"/>) when they are not
        /// there.</summary>
        public bool Charge(long bytes)
        {
            if (bytes <= _left)
            {
                _left -= bytes;
                return true;
            }
            _left = 0;
            Exhausted = true;
            return false;
        }
    }

    /// <summary>
    /// The document's own scripts may redefine <c>AFSimple_Calculate</c>, so a value computed here could differ from the
    /// viewer's: its document-level JavaScript (the /Names /JavaScript tree and the /OpenAction, each action with its
    /// /Next chain) contains that identifier, or cannot be read in full within <paramref name="budget"/> (too long,
    /// damaged, an unsupported filter, a malformed or oversized tree). Fail-closed. Not looked at (a known limit): page,
    /// catalog and field additional actions, and XFA.
    /// </summary>
    private static bool DocumentScriptsRedefine(PdfDocument doc, ScriptBudget budget)
    {
        const int MaxSteps = 100_000; // name-tree nodes and entries plus actions
        var catalog = doc.Internals.Catalog;
        HashSet<PdfDictionary> nodesSeen = PdfTreeWalk.NewVisited(), actionsSeen = PdfTreeWalk.NewVisited();
        var cleared = new HashSet<object>(ReferenceEqualityComparer.Instance); // scripts read that do not mention it
        var steps = 0;

        if (Resolve(catalog.Elements["/OpenAction"]) is PdfDictionary open && Redefines(open)) return true; // an array: a destination
        if (Resolve(catalog.Elements["/Names"]) is not PdfDictionary names || !names.Elements.ContainsKey("/JavaScript")) return false;
        if (Resolve(names.Elements["/JavaScript"]) is not PdfDictionary root) return true;
        var nodes = new Stack<(PdfDictionary Node, int Depth)>();
        nodes.Push((root, 0));
        while (nodes.Count > 0)
        {
            var (node, depth) = nodes.Pop();
            if (depth >= PdfTreeWalk.MaxDepth) return true;
            if (!nodesSeen.Add(node)) continue;
            if (++steps > MaxSteps) return true;
            if (node.Elements.ContainsKey("/Names"))
            {
                if (Resolve(node.Elements["/Names"]) is not PdfArray pairs) return true;
                for (var i = 1; i < pairs.Elements.Count; i += 2) // key, value, key, value...
                    if (++steps > MaxSteps || Redefines(pairs.Elements[i])) return true;
            }
            if (node.Elements.ContainsKey("/Kids"))
            {
                if (Resolve(node.Elements["/Kids"]) is not PdfArray kids) return true;
                foreach (var kid in kids.Elements)
                {
                    if (++steps > MaxSteps || Resolve(kid) is not PdfDictionary child) return true;
                    nodes.Push((child, depth + 1));
                }
            }
        }
        return false;

        // An action and the actions it chains (/Next): a JavaScript one that mentions the function or cannot be read.
        bool Redefines(PdfItem? first)
        {
            var pending = new Stack<PdfItem?>();
            pending.Push(first);
            while (pending.Count > 0)
            {
                if (++steps > MaxSteps) return true;
                switch (Resolve(pending.Pop()))
                {
                    case null or PdfNull or PdfNullObject:
                        continue;
                    case PdfDictionary { Stream: null } action:
                        if (!actionsSeen.Add(action)) continue;
                        if ((Resolve(action.Elements["/S"]) as PdfName)?.Value == "/JavaScript" && action.Elements.ContainsKey("/JS") &&
                            Mentions(action.Elements["/JS"]))
                            return true;
                        if (!action.Elements.ContainsKey("/Next")) continue;
                        switch (Resolve(action.Elements["/Next"]))
                        {
                            case PdfDictionary next: pending.Push(next); break;
                            case PdfArray list: foreach (var next in list.Elements) pending.Push(next); break;
                            default: return true;
                        }
                        break;
                    case var script: // a script where an action belongs (a string or a stream): read as one
                        if (Mentions(script)) return true;
                        break;
                }
            }
            return false;
        }

        // Each script object is read once: many actions (or name-tree values) sharing one stream cost one read.
        bool Mentions(PdfItem? js)
        {
            var item = Resolve(js);
            if (item is not null && cleared.Contains(item)) return false;
            if (ReadScript(item, int.MaxValue / 4, budget) is not { } text || text.Contains("AFSimple_Calculate", StringComparison.Ordinal))
                return true;
            if (item is not null) cleared.Add(item);
            return false;
        }
    }

    /// <summary>
    /// A JavaScript action's /JS: a string of at most <paramref name="maxChars"/> characters, or a stream (unfiltered or
    /// Flate only) of at most 3 × <paramref name="maxChars"/> + 3 bytes once inflated, every character, stored byte and
    /// inflated byte read charged to <paramref name="budget"/>. Null when it is none of these, damaged, too long or past
    /// the budget.
    /// </summary>
    private static string? ReadScript(PdfItem? item, int maxChars, ScriptBudget budget)
    {
        switch (Resolve(item))
        {
            case PdfString s:
                return Text(s.Value);
            case PdfStringObject s:
                return Text(s.Value);
            case PdfDictionary { Stream: not null } d:
                var data = StreamBytes(d, Math.Min(3L * maxChars + 3, int.MaxValue), budget); // UTF-8 with a BOM at worst
                if (data is null) return null;
                var text = data switch
                {
                    [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2),
                    [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(data, 3, data.Length - 3),
                    _ => Encoding.Latin1.GetString(data),
                };
                return text.Length <= maxChars ? text : null;
            default:
                return null;
        }

        string? Text(string value) => value.Length <= maxChars && budget.Charge(value.Length) ? value : null;
    }

    /// <summary>The bytes of stream <paramref name="d"/> (unfiltered or Flate only), at most
    /// <paramref name="cap"/> once inflated, every stored and inflated byte charged to <paramref name="budget"/>. Null
    /// when it is neither, damaged, longer or past the budget (moved out of <see cref="ReadScript"/>).</summary>
    private static byte[]? StreamBytes(PdfDictionary d, long cap, ScriptBudget budget)
    {
        var filter = Resolve(d.Elements["/Filter"]) switch
        {
            null => "",
            PdfName n => n.Value,
            PdfArray { Elements.Count: 1 } a => (Resolve(a.Elements[0]) as PdfName)?.Value,
            PdfArray { Elements.Count: 0 } => "",
            _ => null,
        };
        if (d.Stream is not { } stream) return null;
        var raw = stream.Value;
        return filter switch
        {
            "" => raw.Length <= cap && budget.Charge(raw.Length) ? raw : null,
            // The compressed input is charged too: a stream of empty deflate blocks inflates to nothing at full cost.
            "/FlateDecode" or "/Fl" when !d.Elements.ContainsKey("/DecodeParms") =>
                budget.Charge(raw.Length) ? InflateCapped(raw, cap, budget) : null,
            _ => null,
        };
    }

    /// <summary>Inflated <paramref name="data"/>; null when damaged, longer than <paramref name="cap"/> or past
    /// <paramref name="budget"/> (it stops there). Every inflated byte is charged, those of a stream given up too.</summary>
    private static byte[]? InflateCapped(byte[] data, long cap, ScriptBudget budget)
    {
        try
        {
            using var z = new ZLibStream(new MemoryStream(data, writable: false), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[(int)Math.Min(16 * 1024, cap + 1)];
            int read;
            while ((read = z.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (!budget.Charge(read) || output.Length + read > cap) return null;
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>A JavaScript action running <paramref name="script"/> (a Unicode string when it is not plain ASCII).</summary>
    private static PdfDictionary ScriptAction(PdfDocument doc, string script)
    {
        var action = new PdfDictionary(doc);
        action.Elements.SetName("/S", "/JavaScript");
        action.Elements["/JS"] = new PdfString(script, script.All(c => c < 128) ? PdfStringEncoding.PDFDocEncoding : PdfStringEncoding.Unicode);
        return action;
    }

    /// <summary>Removes the field's calculate action, and /AA when nothing else is left in it.</summary>
    private static void RemoveCalculateAction(PdfDictionary field)
    {
        if (Resolve(field.Elements["/AA"]) is not PdfDictionary aa) return;
        aa.Elements.Remove("/C");
        if (aa.Elements.Count == 0) field.Elements.Remove("/AA");
    }

    /// <summary>
    /// Gives <paramref name="field"/> (named <paramref name="name"/>) the calculation <paramref name="calculation"/>, or
    /// removes it (null): the calculate action and the /CO entry together. Compared with what the file defines
    /// (<paramref name="reader"/>): a field computed by another script is never touched, an unchanged calculation is not
    /// rewritten. A standard calculation can always be removed, also where the document's own scripts redefine the
    /// function; it cannot be defined there. True when something changed.
    /// </summary>
    /// <exception cref="ArgumentException">No operand, an unusable operand name, the field among its own operands, or a
    /// document whose scripts redefine the calculation function.</exception>
    private static bool SetCalculation(PdfDocument doc, PdfDictionary acro, PdfDictionary field, string name, FormCalculation? calculation,
        CalcReader reader)
    {
        var (kind, current) = reader.ReadDefined(field);
        if (kind == FieldCalculationKind.Script || Equals(current, calculation)) return false;

        if (calculation is null)
        {
            RemoveCalculateAction(field);
            RemoveFromCalculationOrder(doc, field);
            return true;
        }

        if (reader.Redefined)
            throw new ArgumentException("This document's own scripts redefine the calculation function: a calculation cannot be defined here.",
                nameof(calculation));
        if (calculation.Operands.Count == 0)
            throw new ArgumentException("Choose at least one field to calculate from.", nameof(calculation));
        if (calculation.Operands.Any(o => o == name || name.StartsWith(o + ".", StringComparison.Ordinal)))
            throw new ArgumentException($"The field '{name}' cannot be calculated from itself.", nameof(calculation));
        var script = FormCalculationScript.Write(calculation); // validates the names
        if (field.Reference is null)
            throw new ArgumentException($"The field '{name}' cannot hold a calculation.", nameof(calculation));

        if (Resolve(field.Elements["/AA"]) is not PdfDictionary actions)
        {
            actions = new PdfDictionary(doc);
            field.Elements["/AA"] = actions;
        }
        actions.Elements["/C"] = ScriptAction(doc, script);

        if (Resolve(acro.Elements["/CO"]) is not PdfArray order)
        {
            order = new PdfArray(doc);
            acro.Elements["/CO"] = order;
        }
        var count = Math.Min(order.Elements.Count, MaxCalculationOrder);
        var listed = false;
        var before = -1; // the first calculation that uses this field: computed after it
        for (var i = 0; i < count; i++)
        {
            if (Resolve(order.Elements[i]) is not PdfDictionary entry) continue;
            if (ReferenceEquals(entry, field)) { listed = true; break; }
            if (before < 0 && reader.ReadRaw(entry) is (FieldCalculationKind.Standard, { } other) &&
                other.Operands.Any(o => o == name || name.StartsWith(o + ".", StringComparison.Ordinal)))
                before = i;
        }
        if (!listed)
        {
            if (before >= 0) order.Elements.Insert(before, field.Reference);
            else order.Elements.Add(field.Reference);
        }
        return true;
    }

    /// <summary>After <paramref name="oldName"/> was renamed <paramref name="newName"/>: every standard calculation that
    /// uses it, or a field under it, uses the new name (same rewrite, so the same undo step). A script whose new names it
    /// cannot carry (a control character the reader tolerated, or too long once renamed) is left as it is.</summary>
    private static void RenameOperands(PdfDocument doc, PdfArray fields, string oldName, string newName, CalcReader reader)
    {
        var done = PdfTreeWalk.NewVisited();
        foreach (var (_, field) in WalkFields(fields, ""))
        {
            if (!done.Add(field) || reader.ReadRaw(field) is not (FieldCalculationKind.Standard, { } calculation)) continue;
            var operands = calculation.Operands.Select(o =>
                o == oldName ? newName : o.StartsWith(oldName + ".", StringComparison.Ordinal) ? newName + o[oldName.Length..] : o).ToList();
            if (operands.SequenceEqual(calculation.Operands, StringComparer.Ordinal) || !operands.All(FormCalculationScript.IsValidName))
                continue;
            ((PdfDictionary)Resolve(field.Elements["/AA"])!).Elements["/C"] =
                ScriptAction(doc, FormCalculationScript.Write(calculation with { Operands = operands }));
        }
    }

    /// <summary>Takes <paramref name="node"/> out of the calculation order; drops an order left empty.</summary>
    private static void RemoveFromCalculationOrder(PdfDocument doc, PdfDictionary node)
    {
        if (Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro || Resolve(acro.Elements["/CO"]) is not PdfArray order) return;
        for (var i = order.Elements.Count - 1; i >= 0; i--)
            if (ReferenceEquals(Resolve(order.Elements[i]), node)) order.Elements.RemoveAt(i);
        if (order.Elements.Count == 0) acro.Elements.Remove("/CO");
    }

    // ── calculation order through a page import ──────────────────────────────

    /// <summary>
    /// Before a page import, which drops the catalog's /AcroForm: tags every field of <paramref name="source"/>'s /CO with
    /// <paramref name="key"/> and its rank (numbering on from <paramref name="rank"/>). The tag travels with the imported
    /// copy of the field, so <see cref="RestoreCalculationOrder"/> finds the copies by identity, not by name. The source is
    /// open for import only and never saved.
    /// </summary>
    internal static void MarkCalculationOrder(PdfDocument source, string key, ref int rank)
    {
        if (Resolve(source.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro || Resolve(acro.Elements["/CO"]) is not PdfArray order)
            return;
        foreach (var item in order.Elements.Take(MaxCalculationOrder))
            if (Resolve(item) is PdfDictionary field && field.Reference is not null && !field.Elements.ContainsKey(key))
                field.Elements[key] = new PdfInteger(rank++);
    }

    /// <summary>
    /// After a page import: removes every <paramref name="key"/> tag and gives the new form a /CO of the tagged fields
    /// that are in its field tree and still have a calculate action, in the sources' order. With
    /// <paramref name="renames"/> (the copy's root fields were renamed to stand beside the originals: old → new, null when
    /// ambiguous), a standard calculation whose operands are all fields of the copy is pointed at them; one using a field
    /// outside the copy loses its calculate action (an ordinary field); a script is left out of /CO.
    /// </summary>
    internal static void RestoreCalculationOrder(PdfDocument doc, string key, IReadOnlyDictionary<string, string?>? renames)
    {
        var tagged = new List<(int Rank, PdfDictionary Field)>();
        foreach (var obj in doc.Internals.GetAllObjects())
            if (obj is PdfDictionary d && d.Elements.ContainsKey(key))
            {
                if (Resolve(d.Elements[key]) is PdfInteger rank) tagged.Add((rank.Value, d));
                d.Elements.Remove(key);
            }
        if (tagged.Count == 0 ||
            Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro || acro.Elements.ContainsKey("/CO") ||
            Resolve(acro.Elements["/Fields"]) is not PdfArray fields)
            return;

        var tree = new FieldIndex(fields, CancellationToken.None);
        var reader = new CalcReader(doc); // no /CO yet: read for the scripts and their budget only
        var order = new PdfArray(doc);
        foreach (var (_, field) in tagged.OrderBy(t => t.Rank))
        {
            if (!tree.NameOf.ContainsKey(field) || Resolve(field.Elements["/AA"]) is not PdfDictionary aa ||
                Resolve(aa.Elements["/C"]) is not PdfDictionary)
                continue;
            if (renames is not null)
            {
                var (kind, calculation) = reader.ReadRaw(field);
                if (kind != FieldCalculationKind.Standard) continue; // a script (or past the budget): kept, but not run
                if (!TryMapOperands(calculation!, renames, tree, out var mapped))
                {
                    RemoveCalculateAction(field);
                    continue;
                }
                if (!mapped.Equals(calculation)) aa.Elements["/C"] = ScriptAction(doc, FormCalculationScript.Write(mapped));
            }
            order.Elements.Add(field.Reference!);
        }
        if (order.Elements.Count > 0) acro.Elements["/CO"] = order;
    }

    /// <summary>The operands of a copied calculation renamed like the copy's root fields; false when one is not a field
    /// of the copy.</summary>
    private static bool TryMapOperands(FormCalculation calculation, IReadOnlyDictionary<string, string?> renames, FieldIndex tree,
        out FormCalculation mapped)
    {
        mapped = calculation;
        var operands = new List<string>(calculation.Operands.Count);
        foreach (var operand in calculation.Operands)
        {
            var dot = operand.IndexOf('.');
            var root = dot < 0 ? operand : operand[..dot];
            if (!renames.TryGetValue(root, out var newRoot) || newRoot is null) return false;
            var name = newRoot + (dot < 0 ? "" : operand[dot..]);
            if (!tree.ByName.ContainsKey(name) || !FormCalculationScript.IsValidName(name)) return false;
            operands.Add(name);
        }
        mapped = calculation with { Operands = operands };
        return true;
    }

    // ── field tree and signature locks ───────────────────────────────────────

    /// <summary>
    /// The named fields of one form, walked once (bounded, see <see cref="WalkFields(PdfArray, string)"/>), each field
    /// once in <see cref="Terminals"/>. Kid scans for terminal status are done once per field and charged to a budget, and
    /// the names kept are capped in total: past either, or past the walk's own budgets, the index is
    /// <see cref="Exhausted"/> (incomplete, so nothing is computed from it).
    /// </summary>
    private sealed class FieldIndex
    {
        private const int MaxKidScans = 2_000_000;
        private const long MaxNameChars = 8_000_000;

        public readonly Dictionary<string, PdfDictionary> ByName = new(StringComparer.Ordinal);
        public readonly Dictionary<PdfDictionary, string> NameOf = new(ReferenceEqualityComparer.Instance);
        public readonly List<(string Name, PdfDictionary Field)> Terminals = [];
        private readonly Dictionary<PdfDictionary, bool> _terminal = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, List<PdfDictionary>> _expanded = new(StringComparer.Ordinal);
        private readonly HashSet<PdfDictionary> _otherNames = PdfTreeWalk.NewVisited();
        private long _kidScans, _nameChars;

        public bool Exhausted { get; private set; }

        public FieldIndex(PdfArray fields, CancellationToken ct)
        {
            var walk = new PdfTreeWalk.RouteWalk("form field");
            var n = 0;
            foreach (var (name, field) in WalkFields(fields, "", walk))
            {
                if ((++n & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                if (ByName.TryAdd(name, field) && (_nameChars += name.Length) > MaxNameChars) Exhausted = true;
                if (NameOf.TryAdd(field, name)) { if (IsTerminal(field)) Terminals.Add((name, field)); }
                else if (NameOf[field] != name) _otherNames.Add(field);
                if (Exhausted) break;
            }
            if (walk.Exhausted) Exhausted = true;
        }

        /// <summary>The field is reached by more than one route under different names (only a broken or hostile file).</summary>
        public bool HasOtherNames(PdfDictionary field) => _otherNames.Contains(field);

        /// <summary>A field holding a value: none of its kids is a named field. Worked out once per field.</summary>
        public bool IsTerminal(PdfDictionary field)
        {
            if (_terminal.TryGetValue(field, out var terminal)) return terminal;
            terminal = true;
            if (Resolve(field.Elements["/Kids"]) is PdfArray kids)
            {
                _kidScans += kids.Elements.Count;
                if (_kidScans > MaxKidScans)
                {
                    Exhausted = true;
                    terminal = false;
                }
                else terminal = !kids.Elements.Any(k => Resolve(k) is PdfDictionary d && PartialName(d).Length > 0);
            }
            _terminal[field] = terminal;
            return terminal;
        }

        /// <summary>The value-holding fields <paramref name="name"/> stands for; null when the budget ran out.</summary>
        public IReadOnlyList<PdfDictionary>? TerminalsOf(string name, PdfDictionary node, ref int budget)
        {
            if (IsTerminal(node)) return [node];
            if (_expanded.TryGetValue(name, out var cached)) return cached;
            budget -= Terminals.Count; // the scan below
            if (budget < 0) return null;
            var prefix = name + ".";
            var list = Terminals.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(t => t.Field).ToList();
            _expanded[name] = list;
            return list;
        }
    }

    /// <summary>
    /// Which fields a recalculation must not change: those a signature locks, by its field's /Lock or a FieldMDP transform
    /// of the signature (/Reference). Nothing document-wide locks a total (a certification, usage rights, /SigFlags): the
    /// edit that triggers the recalculation already changes the file, and the app asks before signatures are lost.
    /// Fail-closed: a signed signature (a /Sig node with /V, named or not, found by a complete walk of the field tree) that
    /// the field index does not hold as a named value field, a malformed signature node, lock or transform, an unknown
    /// transform, too many locks, or a walk over its bounds locks every calculated field. Signature, reference and lock
    /// dictionaries are read once each.
    /// </summary>
    private sealed class SignatureLocks
    {
        private const int MaxReferences = 16, MaxLocks = 64, MaxLockNames = 10_000;

        private bool _all;
        private int _names;
        private readonly List<(bool Include, HashSet<string> Names)> _locks = [];
        private readonly HashSet<PdfDictionary> _seen = PdfTreeWalk.NewVisited();

        /// <summary>Walks the whole field tree (named and unnamed nodes, each dictionary once per signature context, /FT
        /// inherited down /Kids and, for a node without its own, up its /Parent chain) and reads the locks of every signed
        /// signature node.</summary>
        public static SignatureLocks Read(PdfArray fields, FieldIndex tree, CancellationToken ct)
        {
            var locks = new SignatureLocks();
            var seen = new[] { PdfTreeWalk.NewVisited(), PdfTreeWalk.NewVisited() }; // outside / inside a /Sig field
            var parentType = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance); // 0 other, 1 /Sig, 2 malformed
            var stack = new Stack<(PdfArray Kids, bool Sig, int Depth)>();
            stack.Push((fields, false, 0));
            long visits = 0, scans = 0;
            while (stack.Count > 0 && !locks._all)
            {
                var (kids, inherited, depth) = stack.Pop();
                if (depth >= PdfTreeWalk.MaxDepth) return locks.LockAll();
                foreach (var item in kids.Elements)
                {
                    if (++scans > 10L * PdfTreeWalk.RouteWalk.MaxVisits) return locks.LockAll();
                    if (Resolve(item) is not PdfDictionary node) continue;
                    var sig = inherited;
                    if (node.Elements.ContainsKey("/FT"))
                    {
                        if (Resolve(node.Elements["/FT"]) is not PdfName ft) return locks.LockAll();
                        sig = ft.Value == "/Sig";
                    }
                    else if (!sig)
                    {
                        // Reached by a route that does not pass its /Parent (listed in /Fields itself): the type it
                        // inherits there still makes it a signature. Worked out once per node.
                        if (!parentType.TryGetValue(node, out var type))
                            parentType[node] = type = Inherited(node, "/FT") switch
                            {
                                null => 0,
                                PdfName { Value: "/Sig" } => 1,
                                PdfName => 0,
                                _ => 2,
                            };
                        if (type == 2) return locks.LockAll();
                        sig = type == 1;
                    }
                    if (!seen[sig ? 1 : 0].Add(node)) continue;
                    if (++visits > PdfTreeWalk.RouteWalk.MaxVisits) return locks.LockAll();
                    if ((visits & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                    if (sig && Resolve(node.Elements["/V"]) is not (null or PdfNull or PdfNullObject))
                    {
                        locks.AddSignature(node, tree);
                        if (locks._all) return locks;
                    }
                    if (!node.Elements.ContainsKey("/Kids")) continue;
                    if (Resolve(node.Elements["/Kids"]) is PdfArray children) stack.Push((children, sig, depth + 1));
                    else if (sig) return locks.LockAll();
                }
            }
            return locks;
        }

        private SignatureLocks LockAll()
        {
            _all = true;
            return this;
        }

        /// <summary>Some signature locks a field (or all of them).</summary>
        public bool LocksAny => _all || _locks.Count > 0;

        /// <summary>A signed signature node: its signature's transforms and its /Lock. One the index does not hold as a
        /// named value field (unnamed, a value on an unnamed widget, a parent of named fields) locks everything: its locks
        /// could name any field.</summary>
        private void AddSignature(PdfDictionary node, FieldIndex tree)
        {
            if (!tree.NameOf.ContainsKey(node) || !tree.IsTerminal(node) || Resolve(node.Elements["/V"]) is not PdfDictionary signature)
            {
                _all = true;
                return;
            }
            if (_seen.Add(signature)) AddReferences(signature);
            if (_all || !node.Elements.ContainsKey("/Lock")) return;
            if (Resolve(node.Elements["/Lock"]) is not PdfDictionary lockDict) _all = true;
            else if (_seen.Add(lockDict)) AddLock(lockDict);
        }

        /// <summary>The signature's transforms: a FieldMDP one locks the fields it lists; DocMDP (a certification) and UR
        /// (usage rights) are document-wide and lock no field; an unknown or malformed one locks everything.</summary>
        private void AddReferences(PdfDictionary signature)
        {
            if (!signature.Elements.ContainsKey("/Reference")) return;
            if (Resolve(signature.Elements["/Reference"]) is not PdfArray references || references.Elements.Count > MaxReferences)
            {
                _all = true;
                return;
            }
            foreach (var item in references.Elements)
            {
                if (Resolve(item) is not PdfDictionary reference) { _all = true; return; }
                if (!_seen.Add(reference)) continue;
                switch ((Resolve(reference.Elements["/TransformMethod"]) as PdfName)?.Value)
                {
                    case "/DocMDP" or "/UR" or "/UR3":
                        continue;
                    case "/FieldMDP" when Resolve(reference.Elements["/TransformParams"]) is PdfDictionary parameters:
                        if (_seen.Add(parameters)) AddLock(parameters);
                        if (_all) return;
                        continue;
                    default:
                        _all = true; // an unknown transform, or FieldMDP without its parameters
                        return;
                }
            }
        }

        private void AddLock(PdfDictionary lockDict)
        {
            var action = (Resolve(lockDict.Elements["/Action"]) as PdfName)?.Value;
            if (action is not ("/Include" or "/Exclude") || _locks.Count >= MaxLocks ||
                Resolve(lockDict.Elements["/Fields"]) is not PdfArray fields || (_names += fields.Elements.Count) > MaxLockNames)
            {
                _all = true; // /All, missing or unknown action, malformed list, or too much to check
                return;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in fields.Elements)
            {
                switch (Resolve(item))
                {
                    case PdfString s: names.Add(s.Value); break;
                    case PdfStringObject s: names.Add(s.Value); break;
                    default: _all = true; return;
                }
            }
            _locks.Add((action == "/Include", names));
        }

        public bool IsLocked(string name)
        {
            if (_all) return true;
            foreach (var (include, names) in _locks)
                if (include == Listed(names, name)) return true;
            return false;

            // The name itself or a parent of it ("a" lists "a.b").
            static bool Listed(HashSet<string> names, string name)
            {
                for (var dot = name.IndexOf('.'); dot >= 0; dot = name.IndexOf('.', dot + 1))
                    if (names.Contains(name[..dot])) return true;
                return names.Contains(name);
            }
        }
    }
}
