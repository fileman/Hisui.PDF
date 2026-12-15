using System.Globalization;
using System.Text;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Walks a page's content streams (in order, the graphics state carried from one to the next as PDF concatenates them)
/// and records every image drawn at page level, by <c>Do</c> or inline (<c>BI … EI</c>), with the CTM, the clip and the
/// soft mask in force there and where its bytes are: what <see cref="PdfObjectEditService"/> matches PDFium's page objects
/// against, so it edits the operator that draws an object, and nothing else. Only q/Q/cm, gs, the path, clip and paint
/// operators, BT/ET/Tr, Do and BI are interpreted; the content of form XObjects is not entered (their objects are not
/// listed at page level). Tokens are read as PDFium reads them: a token made only of digits, signs and dots is a number,
/// true, false and null are operands, anything else an operator, and an operator uses its last operands (PDFium keeps a
/// window of them). Where PDFium would read the content otherwise than this walk (a malformed number or name escape, a
/// token it cuts short, an inline image whose end it finds another way, nesting past its parsing limit),
/// <see cref="Result.PageProblem"/> says so. The walk is iterative and linear in the content's size, whatever it holds.
/// </summary>
internal static class PageContentWalker
{
    /// <summary>Most content bytes walked per page (all streams together).</summary>
    public const long MaxContentBytes = 256L << 20;

    /// <summary>Most drawings recorded per page.</summary>
    public const int MaxDraws = 200_000;

    /// <summary>Deepest q nesting walked.</summary>
    public const int MaxDepth = 4_096;

    /// <summary>Operands kept for the next operator (no operator interpreted here takes more).</summary>
    private const int OperandWindow = 6;

    public enum DrawKind { XObject, Inline }

    /// <summary>The resource dictionaries content names its resources in (ISO 32000-1 7.8.3).</summary>
    public enum ResourceKind { Font, XObject, ExtGState, ColorSpace, Pattern, Shading, Properties }

    /// <summary>The clip in force: <paramref name="Any"/> some clip was set; <paramref name="Exact"/> every clip set was
    /// one rectangle, axis-aligned on the page, so <paramref name="Box"/> (page space, their intersection) is the clip.</summary>
    public readonly record struct Clip(bool Any, bool Exact, PdfPageBox Box)
    {
        public static readonly Clip None = new(false, true, default);
    }

    /// <summary>
    /// One drawing: <paramref name="Name"/> the XObject's resource name as written (#xx decoded; null inline),
    /// <paramref name="Ctm"/> the CTM, <paramref name="Stream"/> the content stream it is in, [<paramref name="Start"/>,
    /// <paramref name="End"/>) its bytes there (the name operand to the end of <c>Do</c>, or <c>BI</c> to the end of
    /// <c>EI</c>), <paramref name="Clip"/> and <paramref name="SoftMask"/> what limits where it shows, and
    /// <paramref name="Problem"/> why it can't be edited safely, or null.
    /// </summary>
    public sealed record Draw(DrawKind Kind, string? Name, PdfMatrix Ctm, int Stream, int Start, int End, string? Problem,
        Clip Clip, bool SoftMask);

    /// <summary>The drawings, and <paramref name="PageProblem"/>: content PDFium may read otherwise than this walk (then
    /// no drawing on the page is a safe target).</summary>
    public sealed record Result(List<Draw> Draws, string? PageProblem);

    /// <summary>Longest token PDFium keeps whole (CPDF_StreamParser's word buffer): a longer one is cut there.</summary>
    public const int MaxTokenLength = 255;

    /// <summary>Deepest nesting of dictionaries and arrays (together) skipped: PDFium's own parsing limit
    /// (kMaxNestedParsingLevel). Deeper content PDFium reads otherwise; the rest of that stream is not walked.</summary>
    public const int MaxNesting = 512;

    /// <summary>
    /// The drawings, or null when the content is past <see cref="MaxContentBytes"/>, <see cref="MaxDraws"/> or
    /// <see cref="MaxDepth"/>. <paramref name="softMask"/> tells what an ExtGState (by resource name) does to the soft
    /// mask: true sets one, false clears it (/SMask /None), null leaves it. <paramref name="colorSpaceComponents"/> gives
    /// the components of a colour space resource (by name, as an inline image names it), or -1 when it can't be told.
    /// <paramref name="resourceNames"/> is told every resource name the content looks up, with its kind, as PDFium's
    /// operators take them (Tf, Do, gs, sh, cs/CS, scn/SCN, BDC/DP, an inline image's colour space); a lookup by
    /// something else than a name it reads otherwise (a string) is a <see cref="Result.PageProblem"/>.
    /// </summary>
    public static Result? Walk(IReadOnlyList<byte[]> streams, Func<string, bool?>? softMask = null, CancellationToken ct = default,
        Func<string, int>? colorSpaceComponents = null, Action<ResourceKind, string>? resourceNames = null)
    {
        if (streams.Sum(s => (long)s.Length) > MaxContentBytes) return null;
        var draws = new List<Draw>();
        var state = new State(softMask, colorSpaceComponents) { Streams = streams, ResourceNames = resourceNames };
        for (var s = 0; s < streams.Count; s++)
        {
            if (!new Tokenizer(streams[s], s, state, draws, ct).Run()) return null;
        }
        return new Result(draws, state.PageProblem);
    }

    /// <summary>What q saves.</summary>
    private readonly record struct Graphics(PdfMatrix Ctm, Clip Clip, bool SoftMask, bool TextClip);

    /// <summary>The state the walk carries across streams.</summary>
    private sealed class State(Func<string, bool?>? softMask, Func<string, int>? colorSpaceComponents)
    {
        public Graphics G = new(PdfMatrix.Identity, Clip.None, false, false);
        public readonly Stack<Graphics> Saved = new();
        public bool InText;
        public readonly Func<string, bool?>? SoftMaskOf = softMask;
        public readonly Func<string, int>? ColorSpaceComponents = colorSpaceComponents;
        public IReadOnlyList<byte[]> Streams = [];
        public Action<ResourceKind, string>? ResourceNames;
        public string? PageProblem;

        // The path being built (for the clip it may become).
        public int PathRects;
        public bool PathOther;
        public bool PathExact = true;
        public PdfPageBox PathBox;
        public bool ClipPending;

        /// <summary>The last <see cref="OperandWindow"/> operands (a ring) and how many were pushed since the last operator.</summary>
        public readonly Operand[] Window = new Operand[OperandWindow];
        public int Count;

        public void Push(Operand operand) => Window[Count++ % OperandWindow] = operand;

        /// <summary>The i-th last operand (0 = the last).</summary>
        public Operand Last(int i) => Window[(Count - 1 - i) % OperandWindow];
    }

    private enum Kind { Number, Name, Other }

    /// <summary>An operand: a number's value, or a name's bytes [Start, End) in its stream.</summary>
    private readonly record struct Operand(Kind Kind, double Number, int Stream, int Start, int End);

    private sealed class Tokenizer(byte[] src, int stream, State state, List<Draw> draws, CancellationToken ct)
    {
        private int _pos;

        /// <summary>What <see cref="SkipNested"/> has open (true: a dictionary), reused from one call to the next.</summary>
        private readonly Stack<bool> _open = new();

        public bool Run()
        {
            var steps = 0;
            while (true)
            {
                if ((++steps & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                SkipWhiteAndComments();
                if (_pos >= src.Length) return true;
                var start = _pos;
                var c = src[_pos];
                switch (c)
                {
                    case (byte)'(':
                        SkipLiteralString();
                        Push(Kind.Other, 0, start);
                        continue;
                    case (byte)'<' when _pos + 1 < src.Length && src[_pos + 1] == '<':
                    case (byte)'[':
                        SkipNested();
                        Push(Kind.Other, 0, start);
                        continue;
                    case (byte)'<':
                        while (_pos < src.Length && src[_pos] != '>') _pos++;
                        _pos++;
                        Push(Kind.Other, 0, start);
                        continue;
                    case (byte)']' or (byte)'>' or (byte)')' or (byte)'{' or (byte)'}':
                        _pos++;
                        Push(Kind.Other, 0, start);
                        continue;
                    case (byte)'/':
                        _pos++;
                        while (_pos < src.Length && !IsWhite(src[_pos]) && !IsDelimiter(src[_pos])) _pos++;
                        CheckLength(start);
                        Push(Kind.Name, 0, start);
                        continue;
                }

                while (_pos < src.Length && !IsWhite(src[_pos]) && !IsDelimiter(src[_pos])) _pos++;
                if (_pos == start) _pos++; // stray byte: always make progress
                CheckLength(start);
                var token = src.AsSpan(start, _pos - start);
                if (IsNumeric(token))
                {
                    Push(Kind.Number, NumberOf(token), start);
                    continue;
                }
                // Operands to PDFium, not operators.
                if (token.SequenceEqual("true"u8) || token.SequenceEqual("false"u8) || token.SequenceEqual("null"u8))
                {
                    Push(Kind.Other, 0, start);
                    continue;
                }
                if (!Execute(token, start)) return false;
                state.Count = 0;
            }
        }

        private void Push(Kind kind, double number, int start) => state.Push(new Operand(kind, number, stream, start, _pos));

        /// <summary>A token PDFium would cut short (and so read as another number, name or operator) makes the page's
        /// drawings unsafe targets.</summary>
        private void CheckLength(int start)
        {
            if (_pos - start > MaxTokenLength) state.PageProblem ??= $"a token longer than {MaxTokenLength} bytes";
        }

        /// <summary>As PDFium: only digits, '+', '-' and '.' make a number.</summary>
        private static bool IsNumeric(ReadOnlySpan<byte> token)
        {
            foreach (var b in token)
                if (!(b is >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'-' or (byte)'.')) return false;
            return true;
        }

        /// <summary>A number's value. One PDFium may read otherwise (several signs or dots, no digit) is read as well as
        /// can be, and makes the page's drawings unsafe targets.</summary>
        private double NumberOf(ReadOnlySpan<byte> token)
        {
            var body = token[0] is (byte)'+' or (byte)'-' ? token[1..] : token;
            var dot = body.IndexOf((byte)'.');
            var regular = body.Length > 0 && body.IndexOfAny((byte)'+', (byte)'-') < 0 && (dot < 0 || body[(dot + 1)..].IndexOf((byte)'.') < 0)
                          && body.IndexOfAnyInRange((byte)'0', (byte)'9') >= 0;
            if (regular && double.TryParse(token, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value))
                return value;
            state.PageProblem ??= "a number PDFium may read otherwise (" + Encoding.Latin1.GetString(token[..Math.Min(token.Length, 20)]) + ")";
            return 0;
        }

        private bool Execute(ReadOnlySpan<byte> op, int start)
        {
            if (state.ResourceNames is not null) ReportResourceName(op);
            switch (op.Length)
            {
                case 1:
                    switch (op[0])
                    {
                        case (byte)'q':
                            if (state.Saved.Count >= MaxDepth) return false;
                            state.Saved.Push(state.G);
                            return true;
                        case (byte)'Q':
                            if (state.Saved.Count > 0) state.G = state.Saved.Pop();
                            return true;
                        case (byte)'m' or (byte)'l' or (byte)'c' or (byte)'v' or (byte)'y' or (byte)'h':
                            state.PathOther = true;
                            return true;
                        case (byte)'W':
                            state.ClipPending = true;
                            return true;
                        case (byte)'S' or (byte)'s' or (byte)'f' or (byte)'F' or (byte)'B' or (byte)'b' or (byte)'n':
                            EndPath();
                            return true;
                    }
                    return true;
                case 2:
                    if (op.SequenceEqual("cm"u8))
                    {
                        if (state.Count >= 6 && AllNumbers(6))
                            state.G = state.G with
                            {
                                Ctm = new PdfMatrix(state.Last(5).Number, state.Last(4).Number, state.Last(3).Number, state.Last(2).Number,
                                    state.Last(1).Number, state.Last(0).Number) * state.G.Ctm,
                            };
                        else state.PageProblem ??= "cm without six numbers";
                    }
                    else if (op.SequenceEqual("re"u8)) Rectangle();
                    else if (op.SequenceEqual("W*"u8)) state.ClipPending = true;
                    else if (op.SequenceEqual("f*"u8) || op.SequenceEqual("B*"u8) || op.SequenceEqual("b*"u8)) EndPath();
                    else if (op.SequenceEqual("BT"u8)) state.InText = true;
                    else if (op.SequenceEqual("ET"u8))
                    {
                        state.InText = false;
                        if (state.G.TextClip) state.G = state.G with { Clip = state.G.Clip with { Any = true, Exact = false } };
                    }
                    else if (op.SequenceEqual("Tr"u8))
                    {
                        if (state.Count >= 1 && state.Last(0).Kind == Kind.Number)
                            state.G = state.G with { TextClip = state.Last(0).Number is >= 4 and <= 7 };
                    }
                    else if (op.SequenceEqual("gs"u8)) GraphicsState();
                    else if (op.SequenceEqual("Do"u8)) return DrawXObject(start);
                    else if (op.SequenceEqual("BI"u8)) return DrawInline(start);
                    return true;
                default:
                    return true;
            }
        }

        /// <summary>
        /// The resource an operator looks up, as PDFium takes its operand (CPDF_StreamContentParser): Tf the next to last,
        /// the others the last. Tf, Do, gs, sh and cs/CS read a string operand as the name too (GetString), so one that is
        /// not a name or a number can't be told here; scn/SCN and BDC/DP look up a name only.
        /// </summary>
        private void ReportResourceName(ReadOnlySpan<byte> op)
        {
            ResourceKind kind;
            var operand = 0;
            var nameOnly = false;
            if (op.SequenceEqual("Tf"u8)) (kind, operand) = (ResourceKind.Font, 1);
            else if (op.SequenceEqual("Do"u8)) kind = ResourceKind.XObject;
            else if (op.SequenceEqual("gs"u8)) kind = ResourceKind.ExtGState;
            else if (op.SequenceEqual("sh"u8)) kind = ResourceKind.Shading;
            else if (op.SequenceEqual("cs"u8) || op.SequenceEqual("CS"u8)) kind = ResourceKind.ColorSpace;
            else if (op.SequenceEqual("scn"u8) || op.SequenceEqual("SCN"u8)) (kind, nameOnly) = (ResourceKind.Pattern, true);
            else if (op.SequenceEqual("BDC"u8) || op.SequenceEqual("DP"u8)) (kind, nameOnly) = (ResourceKind.Properties, true);
            else return;
            if (state.Count <= operand) return;
            var o = state.Last(operand);
            if (o.Kind == Kind.Name)
            {
                var name = PageContentWalker.DecodeName(state.Streams[o.Stream].AsSpan(o.Start, o.End - o.Start), out var malformed);
                if (malformed) state.PageProblem ??= "a name with a malformed # escape";
                NoteNonAsciiName(name);
                state.ResourceNames!(kind, name);
            }
            else if (o.Kind == Kind.Other && !nameOnly) state.PageProblem ??= "a resource named by an operand that is not a name";
        }

        private bool AllNumbers(int n)
        {
            for (var i = 0; i < n; i++)
                if (state.Last(i).Kind != Kind.Number) return false;
            return true;
        }

        private void Rectangle()
        {
            if (state.Count < 4 || !AllNumbers(4))
            {
                state.PathOther = true;
                return;
            }
            double x = state.Last(3).Number, y = state.Last(2).Number, w = state.Last(1).Number, h = state.Last(0).Number;
            var m = state.G.Ctm;
            var axisAligned = Math.Abs(m.B) <= 1e-9 * Math.Abs(m.A) && Math.Abs(m.C) <= 1e-9 * Math.Abs(m.D)
                              || Math.Abs(m.A) <= 1e-9 * Math.Abs(m.B) && Math.Abs(m.D) <= 1e-9 * Math.Abs(m.C);
            if (!axisAligned) state.PathExact = false;
            var box = new PdfPageBox(Math.Min(x, x + w), Math.Min(y, y + h), Math.Max(x, x + w), Math.Max(y, y + h)).Transformed(m);
            if (state.PathRects++ == 0) state.PathBox = box;
            else state.PathOther = true; // several rectangles: not one box
        }

        /// <summary>A painting operator ends the path; after W/W* it becomes the clip (intersected with the one in force).</summary>
        private void EndPath()
        {
            if (state.ClipPending)
            {
                var clip = state.G.Clip;
                var exactRect = state.PathRects == 1 && !state.PathOther && state.PathExact;
                clip = !exactRect ? clip with { Any = true, Exact = false }
                    : !clip.Any ? new Clip(true, true, state.PathBox)
                    : clip.Exact ? clip with { Box = Intersect(clip.Box, state.PathBox) }
                    : clip;
                state.G = state.G with { Clip = clip };
            }
            state.ClipPending = false;
            state.PathRects = 0;
            state.PathOther = false;
            state.PathExact = true;
        }

        private static PdfPageBox Intersect(PdfPageBox a, PdfPageBox b)
        {
            var box = new PdfPageBox(Math.Max(a.Left, b.Left), Math.Max(a.Bottom, b.Bottom), Math.Min(a.Right, b.Right), Math.Min(a.Top, b.Top));
            return box.Width >= 0 && box.Height >= 0 ? box : new PdfPageBox(box.Left, box.Bottom, box.Left, box.Bottom);
        }

        private void GraphicsState()
        {
            if (state.Count < 1 || state.Last(0).Kind != Kind.Name || state.Last(0).Stream != stream)
            {
                state.G = state.G with { SoftMask = true }; // unknown: assume the worst
                return;
            }
            var name = DecodeName(state.Last(0).Start, state.Last(0).End);
            switch (state.SoftMaskOf?.Invoke(name))
            {
                case true: state.G = state.G with { SoftMask = true }; break;
                case false: state.G = state.G with { SoftMask = false }; break;
            }
        }

        private bool DrawXObject(int start)
        {
            string? problem = null;
            string? name = null;
            var from = start;
            if (state.Count != 1 || state.Last(0).Kind != Kind.Name) problem = "Do without exactly one name operand";
            else if (state.Last(0).Stream != stream) problem = "Do split across content streams";
            else if (state.InText) problem = "Do inside a text object (BT … ET)";
            if (state.Count >= 1 && state.Last(0).Kind == Kind.Name && state.Last(0).Stream == stream)
                name = DecodeName(state.Last(0).Start, state.Last(0).End);
            if (state.Count == 1 && state.Last(0).Stream == stream) from = state.Last(0).Start;
            return Add(new Draw(DrawKind.XObject, name, state.G.Ctm, stream, from, _pos, problem, state.G.Clip, state.G.SoftMask));
        }

        private bool DrawInline(int start)
        {
            SkipInlineImage();
            var problem = state.InText ? "inline image inside a text object" : null;
            return Add(new Draw(DrawKind.Inline, null, state.G.Ctm, stream, start, _pos, problem, state.G.Clip, state.G.SoftMask));
        }

        private bool Add(Draw draw)
        {
            if (draws.Count >= MaxDraws) return false;
            draws.Add(draw);
            return true;
        }

        /// <summary>
        /// A name as written (with its slash), #xx escapes decoded, as PDFsharp keys dictionaries. PDFium decodes a '#'
        /// followed by two more bytes whatever they are (PDF_NameDecode): one that is not followed by two hex digits is
        /// read otherwise here, so it makes the page's drawings unsafe targets.
        /// </summary>
        private string DecodeName(int start, int end)
        {
            var name = PageContentWalker.DecodeName(src.AsSpan(start, end - start), out var malformed);
            if (malformed) state.PageProblem ??= "a name with a malformed # escape";
            return name;
        }

        private void SkipWhiteAndComments()
        {
            while (_pos < src.Length)
            {
                if (IsWhite(src[_pos])) _pos++;
                else if (src[_pos] == '%') while (_pos < src.Length && src[_pos] is not (10 or 13)) _pos++;
                else return;
            }
        }

        private void SkipLiteralString()
        {
            var depth = 0;
            _pos++; // (
            while (_pos < src.Length)
            {
                var b = src[_pos++];
                if (b == '\\') _pos++;
                else if (b == '(') depth++;
                else if (b == ')' && depth-- == 0) return;
            }
        }

        /// <summary>
        /// A dictionary or an array (from its "&lt;&lt;" or "["), past the strings, comments, dictionaries and arrays
        /// inside it, without recursion: what is open is kept on a stack of its own (true for a dictionary), and only the
        /// closing delimiter of the innermost one closes anything (a stray "]" in a dictionary, or "&gt;&gt;" in an array,
        /// is skipped). Past <see cref="MaxNesting"/> the page has a problem and the rest of the stream is not walked.
        /// </summary>
        private void SkipNested()
        {
            var open = _open;
            open.Clear();
            while (_pos < src.Length)
            {
                var b = src[_pos];
                var dictionaryOpens = b == '<' && _pos + 1 < src.Length && src[_pos + 1] == '<';
                if (dictionaryOpens || b == '[')
                {
                    if (open.Count >= MaxNesting)
                    {
                        state.PageProblem ??= $"dictionaries or arrays nested deeper than {MaxNesting}";
                        _pos = src.Length;
                        return;
                    }
                    open.Push(dictionaryOpens);
                    _pos += dictionaryOpens ? 2 : 1;
                }
                else if (b == '>' && _pos + 1 < src.Length && src[_pos + 1] == '>' && open.Count > 0 && open.Peek())
                {
                    _pos += 2;
                    open.Pop();
                    if (open.Count == 0) return;
                }
                else if (b == ']' && open.Count > 0 && !open.Peek())
                {
                    _pos++;
                    open.Pop();
                    if (open.Count == 0) return;
                }
                else if (b == '<') SkipHexString();
                else if (b == '(') SkipLiteralString();
                else if (b == '%') SkipComment();
                else _pos++;
            }
        }

        /// <summary>A hex string, from its "&lt;" past its "&gt;".</summary>
        private void SkipHexString()
        {
            while (_pos < src.Length && src[_pos] != '>') _pos++;
            _pos++;
        }

        private void SkipComment()
        {
            while (_pos < src.Length && src[_pos] is not (10 or 13)) _pos++;
        }

        /// <summary>
        /// From after BI past "ID", the data and "EI". PDFium skips unfiltered data of the size the dictionary tells
        /// (W × H × components × BPC) and then reads "EI" as the next token; filtered data is decoded to find where it
        /// ends. The walk does the same where it can tell that size exactly: unfiltered, a size that fits the stream, a
        /// device colour space (written, or a resource naming one) or an indexed one over a device base, or an image
        /// mask; a regular dictionary; nothing but white space between the data and "EI". Anything else, or data that
        /// holds a delimited "EI" itself (another reader may stop there), makes the page's drawings unsafe targets; the
        /// walk then goes on after the first delimited "EI".
        /// </summary>
        private void SkipInlineImage()
        {
            long width = -1, height = -1, bits = -1;
            var components = 0; // 0: no colour space; -1: one whose components can't be told
            bool? imageMask = null;
            var filtered = false;
            var regular = true;
            var keysSeen = 0;
            string? key = null;
            while (_pos < src.Length)
            {
                SkipWhiteAndComments();
                if (_pos >= src.Length) break;
                var from = _pos;
                if (src[_pos] == '(') SkipLiteralString();
                else if (src[_pos] == '[' || _pos + 1 < src.Length && src[_pos] == '<' && src[_pos + 1] == '<') SkipNested();
                else if (src[_pos] == '<') SkipHexString();
                else
                {
                    _pos++;
                    while (_pos < src.Length && !IsWhite(src[_pos]) && !IsDelimiter(src[_pos])) _pos++;
                }
                var token = src.AsSpan(from, Math.Min(_pos, src.Length) - from);
                if (token.Length > MaxTokenLength) regular = false;
                if (token.SequenceEqual("ID"u8))
                {
                    if (key is not null) regular = false;
                    break;
                }
                if (key is null)
                {
                    // PDFium stops the dictionary (or the whole content) at anything else than a name here.
                    if (token.Length == 0 || token[0] != '/') regular = false;
                    key = Encoding.Latin1.GetString(token);
                    continue;
                }
                var bit = key switch
                {
                    "/W" or "/Width" => 1,
                    "/H" or "/Height" => 2,
                    "/BPC" or "/BitsPerComponent" => 4,
                    "/IM" or "/ImageMask" => 8,
                    "/F" or "/Filter" => 16,
                    "/CS" or "/ColorSpace" => 32,
                    _ => 0,
                };
                if ((keysSeen & bit) != 0) regular = false; // which one PDFium keeps depends on its abbreviation pass
                keysSeen |= bit;
                switch (bit)
                {
                    case 1: width = Integer(token); break;
                    case 2: height = Integer(token); break;
                    case 4: bits = Integer(token); break;
                    case 8: imageMask = token.SequenceEqual("true"u8) ? true : token.SequenceEqual("false"u8) ? false : null; break;
                    case 16: filtered = !token.SequenceEqual("[]"u8) && !token.SequenceEqual("null"u8); break;
                    case 32:
                        components = InlineColorSpaceComponents(token, state.ColorSpaceComponents);
                        if (state.ResourceNames is not null) ReportInlineColorSpace(token);
                        break;
                }
                key = null;
            }
            if (_pos < src.Length && IsWhite(src[_pos])) _pos++; // the single white-space byte after ID
            var dataStart = _pos;

            // Components and bits as PDFium sizes the data: those of the colour space, else an image mask's 1 and 1.
            var size = regular && !filtered ? InlineSampleBytes(width, height, bits, imageMask, components) : -1;
            // Every scan below covers bytes the walk then moves past (the image's own data, or what it skips to), so
            // the inline images of a stream cost one pass over it whatever their number.
            if (size < 0 || dataStart + size > src.Length)
            {
                state.PageProblem ??= "an inline image whose end can't be told as PDFium tells it";
                var firstEnd = FindEndImage(dataStart, src.Length);
                _pos = firstEnd >= 0 ? firstEnd : src.Length;
                return;
            }
            // A delimited "EI" whose 'E' lies inside the data (another reader may stop there).
            if (FindEndImage(dataStart, (int)(dataStart + size) - 1) >= 0) state.PageProblem ??= "inline image data holding EI";
            var p = (int)(dataStart + size);
            while (p < src.Length && IsWhite(src[p])) p++;
            if (p + 1 < src.Length && src[p] == 'E' && src[p + 1] == 'I' && (p + 2 == src.Length || IsWhite(src[p + 2]) || IsDelimiter(src[p + 2])))
            {
                _pos = p + 2;
                return;
            }
            state.PageProblem ??= "an inline image not followed by EI";
            var end = FindEndImage((int)(dataStart + size), src.Length);
            _pos = end >= 0 ? end : src.Length;
        }

        /// <summary>
        /// A resource name holding a byte above 0x7F: PDFsharp keys dictionaries by such a name decoded as UTF-8 (an
        /// invalid sequence as U+FFFD, so two names may share one key), this walk one byte to one character, so where it
        /// is found can't be told (test PdfSharp_KeysNamesWithBytesAbove0x7F).
        /// </summary>
        private void NoteNonAsciiName(string name)
        {
            foreach (var c in name)
                if (c > 0x7F)
                {
                    state.PageProblem ??= "a resource name with a byte above 0x7F";
                    return;
                }
        }

        /// <summary>Every name in an inline image's colour space (a name, or an array such as an indexed space over a
        /// named base), as written and with PDFium's inline abbreviations expanded: each may be looked up in the
        /// resources' /ColorSpace.</summary>
        private void ReportInlineColorSpace(ReadOnlySpan<byte> token)
        {
            for (var i = 0; i < token.Length; i++)
            {
                if (token[i] != '/') continue;
                var end = i + 1;
                while (end < token.Length && !IsWhite(token[end]) && !IsDelimiter(token[end])) end++;
                var name = PageContentWalker.DecodeName(token[i..end], out var malformed);
                if (malformed) state.PageProblem ??= "a name with a malformed # escape";
                NoteNonAsciiName(name);
                state.ResourceNames!(ResourceKind.ColorSpace, name);
                state.ResourceNames!(ResourceKind.ColorSpace, ExpandAbbreviation(name));
                i = end - 1;
            }
        }

        /// <summary>The end of the first delimited "EI" (preceded by white space) whose white space byte lies in
        /// [<paramref name="from"/> - 1, <paramref name="before"/>), or -1.</summary>
        private int FindEndImage(int from, int before)
        {
            for (var p = Math.Max(from - 1, 0); p < before && p + 2 < src.Length; p++)
            {
                if (IsWhite(src[p]) && src[p + 1] == 'E' && src[p + 2] == 'I' &&
                    (p + 3 >= src.Length || IsWhite(src[p + 3]) || IsDelimiter(src[p + 3])))
                    return p + 3;
            }
            return -1;
        }

    }
    internal static long Integer(ReadOnlySpan<byte> token) =>
        long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v < 1_000_000 ? v : -1;

    /// <summary>
    /// An inline image's colour space components, or -1 when they can't be told exactly: a device colour space (its
    /// abbreviation too), a resource of that name (PDFium looks a name up in the resources after expanding inline
    /// abbreviations: /I is /Indexed), or an indexed array over a device base with its high value and lookup string.
    /// </summary>
    internal static int InlineColorSpaceComponents(ReadOnlySpan<byte> token, Func<string, int>? resource)
    {
        if (token.Length > 1 && token[0] == '/')
        {
            var name = ExpandAbbreviation(DecodeName(token, out var malformed));
            if (malformed) return -1;
            return DeviceComponents(name) is var device and > 0 ? device
                : resource?.Invoke(name) is { } found and > 0 ? found
                : -1;
        }
        if (token.Length == 0 || token[0] != '[') return -1;
        // [/I /DeviceRGB 1 <…>] (names may touch: [/I/RGB 1<…>]).
        var parts = new List<string>();
        var i = 1;
        while (i < token.Length && parts.Count < 5)
        {
            while (i < token.Length && IsWhite(token[i])) i++;
            if (i >= token.Length || token[i] == ']') break;
            var start = i;
            if (token[i] is (byte)'(' or (byte)'<')
            {
                parts.Add(token[i] == '<' && i + 1 < token.Length && token[i + 1] == '<' ? "<<" : "string");
                break; // the lookup: the last part looked at
            }
            i++;
            while (i < token.Length && !IsWhite(token[i]) && !IsDelimiter(token[i])) i++;
            parts.Add(Encoding.Latin1.GetString(token[start..i]));
        }
        return parts is [var family, var b, var hival, "string"] && ExpandAbbreviation(family) == "/Indexed"
               && DeviceComponents(ExpandAbbreviation(b)) > 0 && Integer(Encoding.Latin1.GetBytes(hival)) >= 0
            ? 1
            : -1;
    }

    /// <summary>A name in a span (with its slash), #xx escapes decoded; <paramref name="malformed"/> for an escape
    /// PDFium reads otherwise.</summary>
    private static string DecodeName(ReadOnlySpan<byte> token, out bool malformed)
    {
        malformed = false;
        var sb = new StringBuilder(token.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] == '#' && i + 2 < token.Length)
            {
                if (Uri.IsHexDigit((char)token[i + 1]) && Uri.IsHexDigit((char)token[i + 2]))
                {
                    sb.Append((char)Convert.ToByte(Encoding.Latin1.GetString(token.Slice(i + 1, 2)), 16));
                    i += 2;
                    continue;
                }
                malformed = true;
            }
            sb.Append((char)token[i]);
        }
        return sb.ToString();
    }

    /// <summary>PDFium's inline image value abbreviations that name colour spaces.</summary>
    private static string ExpandAbbreviation(string name) => name switch
    {
        "/G" => "/DeviceGray",
        "/RGB" => "/DeviceRGB",
        "/CMYK" => "/DeviceCMYK",
        "/I" => "/Indexed",
        _ => name,
    };

    private static int DeviceComponents(string name) => name switch
    {
        "/DeviceGray" => 1,
        "/DeviceRGB" => 3,
        "/DeviceCMYK" => 4,
        _ => -1,
    };

    /// <summary>
    /// The bytes an unfiltered inline image's data takes, as PDFium sizes it, or -1 when that can't be told here.
    /// PDFium reads W × H samples of the colour space's components at its BPC (rendered: /IM is not looked at then; a
    /// missing BPC is 0), or of one component at one bit without a colour space (an unresolved name is none). Told here:
    /// <paramref name="components"/> of a colour space (an image mask must have none), or an image mask without one; a
    /// BPC of 1, 2, 4, 8 or 16; a width and height of at least 1.
    /// </summary>
    internal static long InlineSampleBytes(long width, long height, long bits, bool? imageMask, int components)
    {
        var (comps, bpc) = components switch
        {
            > 0 when imageMask != true => (components, bits),
            0 when imageMask == true => (1, 1),
            _ => (-1, -1),
        };
        return width > 0 && height > 0 && comps > 0 && bpc is 1 or 2 or 4 or 8 or 16 ? (width * comps * bpc + 7) / 8 * height : -1;
    }

    private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    private static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
}
