using System.Globalization;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Removes the glyphs that fall inside given regions from a page's content stream, so replaced text is really
/// gone (not just painted over and still extractable). The stream is tokenised at byte level and only the
/// text-showing operators that lose glyphs are rewritten — as a TJ array whose numeric adjustments keep every
/// remaining glyph exactly where it was; all other bytes are copied unchanged.
/// <para>
/// Glyph advances come from the font's width tables: simple fonts with /Widths and Type0 fonts with an
/// Identity encoding are handled; text in other fonts is left alone — callers detect the shortfall through the
/// returned counts and fall back to covering it.
/// </para>
/// <para>
/// Form XObjects (running headers and footers are often one form shared by every page) are walked too. A form
/// that loses glyphs is never edited in place: the page gets an edited copy under a new resource name, so the
/// other pages showing the original form are untouched.
/// </para>
/// <para>
/// The work is bounded, whatever the content holds: content is decoded within <see cref="MaxPageContentBytes"/> (forms
/// within <see cref="FormWalk"/>'s limits), the tokens kept between two operators, the widths read from fonts and the
/// rewrite itself are capped, and cancellation is checked as it goes. Past a bound the page keeps its content and every
/// count is zero, so the callers cover the text (find and replace) or refuse (object editing).
/// </para>
/// </summary>
internal static class ContentTextRemover
{
    /// <summary>Most bytes the page's content streams may decode to (every stream, and every stage of their filters,
    /// together): what object editing reads of a page too.</summary>
    public const long MaxPageContentBytes = PageContentWalker.MaxContentBytes;

    /// <summary>Test seam: called, in the flow that set it, just before each check of cancellation during the walk.</summary>
    internal static readonly AsyncLocal<Action?> CheckingForTesting = new();

    /// <summary>Why the page's old text can't be taken out as PDFium reads it, so covering it would leave it extractable:
    /// find and replace refuses such a page instead (<see cref="PdfTextEditService"/>).</summary>
    public enum Refusal
    {
        None,
        /// <summary>Text shown in a simple font without /Widths (a standard-14 font without metrics): its glyph advances,
        /// so where its glyphs and those after it in the text object lie, are not known. Its glyphs are not removed; a
        /// shortfall in the counts may come from it.</summary>
        FontWithoutWidths,
        /// <summary>An inline image whose end can't be told as PDFium tells it (filtered data, CCITT among them, which
        /// PDFium decodes to find its end; a size that can't be told; data holding a delimited "EI"; no "EI" after it):
        /// what follows may be read otherwise. Nothing is removed and the page keeps its content.</summary>
        InlineImage,
    }

    /// <summary>A region in raw user space (origin bottom-left) and the group it counts towards.</summary>
    public readonly record struct Region(double X1, double Y1, double X2, double Y2, int Group);

    /// <summary>A page's content streams decoded and joined into one: the bytes, and the line feeds put between two
    /// streams (their offsets, ascending). PDFium joins them with a space instead: the same white space between two
    /// tokens, but not inside a comment (a line feed ends it, a space does not) or a literal string (one more byte).</summary>
    public sealed record JoinedContent(byte[] Bytes, int[] Joins);

    /// <summary>Removes the glyphs centred inside any region; returns how many glyphs each group lost. All counts are
    /// zero, and the page keeps its content, when the content can't be decoded within <see cref="MaxPageContentBytes"/>
    /// (or a stream's Flate data is damaged); all counts are zero too when a form XObject on the page could not be walked
    /// (it draws itself, or is past the work limits) or the page's walk went past its limits (or met content it does not
    /// read as PDFium does: a comment or a literal string running from one content stream into the next, a string longer
    /// than <see cref="Rewriter.MaxStringBytes"/>, a word longer than <see cref="Rewriter.MaxWordBytes"/>): glyphs may
    /// remain there, so the callers must cover the text. With <paramref name="walkForms"/> false the page's own stream
    /// only is edited: form XObjects are left as they are (and not counted as missed). <paramref name="decodedContent"/>,
    /// when given, is the page's content already decoded, read instead of decoding it again.</summary>
    public static int[] Remove(PdfPage page, IReadOnlyList<Region> regions, int groupCount, bool walkForms = true,
        JoinedContent? decodedContent = null, CancellationToken ct = default) =>
        Remove(page, regions, groupCount, out _, walkForms, decodedContent, ct);

    /// <summary><see cref="Remove(PdfPage, IReadOnlyList{Region}, int, bool, JoinedContent?, CancellationToken)"/>, also
    /// telling what of the page's content can't be read as PDFium reads it (<paramref name="refusal"/>): with
    /// <see cref="Refusal.InlineImage"/> every count is zero and the page keeps its content.</summary>
    public static int[] Remove(PdfPage page, IReadOnlyList<Region> regions, int groupCount, out Refusal refusal,
        bool walkForms = true, JoinedContent? decodedContent = null, CancellationToken ct = default)
    {
        refusal = Refusal.None;
        ct.ThrowIfCancellationRequested();
        var removed = new int[groupCount];
        var streams = ContentStreamsOf(page);
        if (regions.Count == 0 || streams.Count == 0) return removed;

        var content = decodedContent ?? Joined(streams, ct);
        if (content is null || content.Bytes.Length == 0) return removed;

        var initial = new GraphicsState { Ctm = Matrix.Identity, HScale = 1 };
        var walk = new FormWalk(page.Owner, ct);
        var rewritten = new Rewriter(content.Bytes, page.Resources, regions, removed, initial, depth: 0, walk, walkForms)
            { Joins = content.Joins }.Run();
        refusal = walk.InlineImageUnreadable ? Refusal.InlineImage : walk.FontWithoutWidths ? Refusal.FontWithoutWidths : Refusal.None;
        if (walk.Incomplete) Array.Clear(removed);
        if (refusal == Refusal.InlineImage) return removed; // what follows it may be read otherwise: nothing written
        if (rewritten is null) return removed;

        PdfContent single;
        if (page.Elements["/Contents"] is PdfContents)
        {
            // Read through PdfPage.Contents already (its streams decoded there): replaced the same way.
            page.Contents.Elements.Clear();
            single = page.Contents.AppendContent();
        }
        else
        {
            // As PdfPage.Contents would have it, without reading it: that decodes every stream whole (PdfContent's
            // constructor), past any bound.
            var contents = new PdfContents(page.Owner);
            single = contents.AppendContent();
            page.Elements["/Contents"] = contents;
        }
        if (single.Stream is null) single.CreateStream(rewritten);
        else single.Stream.Value = rewritten;
        return removed;
    }

    /// <summary>The page's /Contents entries (what <see cref="PdfPage.Contents"/> would hold), not decoded.</summary>
    private static List<PdfItem> ContentStreamsOf(PdfPage page) => (page.Elements["/Contents"] is PdfReference r ? r.Value : page.Elements["/Contents"]) switch
    {
        null => [],
        PdfArray array => [.. array.Elements],
        var single => [single],
    };

    /// <summary>The streams decoded within <see cref="MaxPageContentBytes"/> and joined as
    /// <see cref="PdfContents.CreateSingleContent"/> joins them (a line feed before each); null when an entry is not a
    /// stream, or a stream is not decoded within the limit or is damaged.</summary>
    private static JoinedContent? Joined(List<PdfItem> streams, CancellationToken ct)
    {
        var decoder = new PdfObjectEditService.ContentDecoder(MaxPageContentBytes, MaxPageContentBytes, ct);
        var parts = new List<byte[]>(streams.Count);
        long length = 0;
        foreach (var item in streams)
        {
            if ((item is PdfReference r ? r.Value : item) is not PdfDictionary { Stream: not null } stream || decoder.TryDecode(stream) is not { } bytes)
                return null;
            parts.Add(bytes);
            length += bytes.Length + 1;
        }
        if (length > Array.MaxLength) return null;
        var joined = new byte[length];
        var joins = new int[Math.Max(0, parts.Count - 1)];
        var at = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) joins[i - 1] = at;
            joined[at++] = (byte)'\n';
            parts[i].CopyTo(joined, at);
            at += parts[i].Length;
        }
        return new JoinedContent(joined, joins);
    }

    // ── matrices (PDF row-vector convention: p' = p × M) ─────────────────────

    private readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
    {
        public static readonly Matrix Identity = new(1, 0, 0, 1, 0, 0);
        public static Matrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);

        public static Matrix operator *(Matrix m, Matrix n) => new(
            m.A * n.A + m.B * n.C, m.A * n.B + m.B * n.D,
            m.C * n.A + m.D * n.C, m.C * n.B + m.D * n.D,
            m.E * n.A + m.F * n.C + n.E, m.E * n.B + m.F * n.D + n.F);

        public (double X, double Y) Point(double x, double y) => (x * A + y * C + E, x * B + y * D + F);
        public (double X, double Y) Vector(double x, double y) => (x * A + y * C, x * B + y * D);
    }

    private struct GraphicsState
    {
        public Matrix Ctm;
        public double CharSpacing, WordSpacing, HScale, Leading, Rise, FontSize;
        public string? Font;
    }

    // ── fonts ────────────────────────────────────────────────────────────────

    private sealed class FontMetrics(bool twoByte, Func<int, double> width)
    {
        public bool TwoByte { get; } = twoByte;
        /// <summary>Glyph width in thousandths of text space.</summary>
        public double Width(int code) => width(code);
    }

    /// <summary>The fonts one stream's resources name; each font dictionary is read once per page
    /// (<see cref="FormWalk.Font"/>).</summary>
    private sealed class FontTable(PdfDictionary? fonts, FormWalk walk)
    {
        private readonly Dictionary<string, FontMetrics?> _cache = [];

        public FontMetrics? Get(string? name)
        {
            if (name is null || fonts is null) return null;
            if (_cache.TryGetValue(name, out var cached)) return cached;
            FontMetrics? metrics;
            try { metrics = walk.Font(fonts.Elements.GetDictionary(name)); }
            catch (Exception ex) when (FontReader.IsMalformed(ex)) { metrics = null; }
            return _cache[name] = metrics;
        }

        /// <summary>Whether <paramref name="name"/> is a simple font without /Widths (a standard-14 font without metrics).</summary>
        public bool LacksWidths(string? name)
        {
            if (name is null || fonts is null) return false;
            try
            {
                return fonts.Elements.GetDictionary(name) is { } font
                       && font.Elements.GetName("/Subtype") is "/Type1" or "/TrueType" or "/MMType1"
                       && font.Elements.GetArray("/Widths") is null;
            }
            catch (Exception ex) when (FontReader.IsMalformed(ex)) { return false; }
        }
    }

    /// <summary>
    /// Reads fonts' widths within bounds, checking cancellation as it goes. A CID has 16 bits, so a font never holds more
    /// than <see cref="MaxWidths"/> distinct widths, nor needs more than half <see cref="MaxFontWork"/> groups read and
    /// widths written (a complete /W, one "CID [width]" or "CID CID width" per CID, takes 131,072; a full range followed
    /// by overrides of all of it as many); past either the font is unsupported. A page's fonts together may take <see cref="MaxPageFontWork"/>: sixteen complete tables in that worst
    /// form, many more as real fonts write them (ranges, and subsets listing only the glyphs used); a font read past it is
    /// unsupported. An unsupported font's glyphs are not removed: the callers see the shortfall and cover the text.
    /// </summary>
    private sealed class FontReader(Action tick)
    {
        public const int MaxWidths = 65_536;
        public const int MaxFontWork = 4 * MaxWidths;
        public const long MaxPageFontWork = 2L << 20;

        private long _pageWork;
        private int _fontWork;

        /// <summary>The font's metrics, or null when it is not supported (or malformed, or past the limits).</summary>
        public FontMetrics? Read(PdfDictionary? font)
        {
            if (font is null) return null;
            _fontWork = 0;
            try { return Load(font); }
            catch (Exception ex) when (IsMalformed(ex)) { return null; }
        }

        /// <summary>Whatever a malformed font dictionary makes PDFsharp throw (an entry of the wrong type, a missing
        /// descendant font, ...): the font is unsupported and its text covered. Only running out of memory and
        /// cancellation are not swallowed.</summary>
        public static bool IsMalformed(Exception ex) => ex is not (OutOfMemoryException or OperationCanceledException);

        /// <summary>One more item read or width written; false past a limit.</summary>
        private bool Spend()
        {
            tick();
            return ++_fontWork <= MaxFontWork && ++_pageWork <= MaxPageFontWork;
        }

        private FontMetrics? Load(PdfDictionary font)
        {
            switch (font.Elements.GetName("/Subtype"))
            {
                case "/Type0":
                {
                    // Only Identity-H/V: two bytes per code, code = CID.
                    if (font.Elements.GetName("/Encoding") is not ("/Identity-H" or "/Identity-V")) return null;
                    var cid = font.Elements.GetArray("/DescendantFonts")?.Elements.GetDictionary(0);
                    if (cid is null) return null;
                    var dw = cid.Elements.ContainsKey("/DW") ? Number(cid.Elements["/DW"]) : 1000;
                    var widths = new Dictionary<int, double>();
                    if (cid.Elements.GetArray("/W") is { } w)
                    {
                        var items = w.Elements;
                        for (var i = 0; i < items.Count;)
                        {
                            if (!Spend()) return null;
                            var first = (int)Number(items[i]);
                            if (i + 1 < items.Count && Resolve(items[i + 1]) is PdfArray list)
                            {
                                for (var k = 0; k < list.Elements.Count; k++)
                                {
                                    if (!Spend()) return null;
                                    widths[first + k] = Number(list.Elements[k]);
                                    if (widths.Count > MaxWidths) return null;
                                }
                                i += 2;
                            }
                            else if (i + 2 < items.Count)
                            {
                                var last = (int)Number(items[i + 1]);
                                var value = Number(items[i + 2]);
                                for (var c = first; c <= last && c - first < 65536; c++)
                                {
                                    if (!Spend()) return null;
                                    widths[c] = value;
                                    if (widths.Count > MaxWidths) return null;
                                }
                                i += 3;
                            }
                            else break;
                        }
                    }
                    return new FontMetrics(true, code => widths.TryGetValue(code, out var v) ? v : dw);
                }
                case "/Type1" or "/TrueType" or "/MMType1":
                {
                    var widthArray = font.Elements.GetArray("/Widths");
                    if (widthArray is null) return null; // standard 14 font without metrics
                    var firstChar = font.Elements.GetInteger("/FirstChar");
                    if (widthArray.Elements.Count > MaxWidths) return null; // one-byte codes: 256 are all a font has
                    var widths = new double[widthArray.Elements.Count];
                    for (var i = 0; i < widths.Length; i++)
                    {
                        if (!Spend()) return null;
                        widths[i] = Number(widthArray.Elements[i]);
                    }
                    var descriptor = font.Elements.GetDictionary("/FontDescriptor");
                    var missing = descriptor is not null && descriptor.Elements.ContainsKey("/MissingWidth")
                        ? Number(descriptor.Elements["/MissingWidth"]) : 0;
                    return new FontMetrics(false, code =>
                        code - firstChar is var i && (uint)i < (uint)widths.Length ? widths[i] : missing);
                }
                default:
                    return null; // Type3 (glyph-space matrix) and anything exotic
            }
        }

        private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

        private static double Number(PdfItem? item) => Resolve(item) switch
        {
            PdfInteger i => i.Value,
            PdfReal r => r.Value,
            PdfLongInteger l => l.Value,
            _ => 0,
        };
    }

    // ── tokens ───────────────────────────────────────────────────────────────

    private enum Kind { Number, String, Name, Array, Other, Operator }

    private sealed class Token
    {
        public Kind Kind;
        public int Start, End;
        public double Number;
        public byte[] Bytes = [];
        public string Text = "";
        /// <summary>An array's items (null for any other token).</summary>
        public List<Token>? Items;
        /// <summary>An inline image's dictionary as read so far ("BI" only).</summary>
        public InlineImageDictionary? Image;
    }

    /// <summary>
    /// The walk of one page: the form XObjects walked, the fonts read, the rewrite's size, cancellation. A form already
    /// being drawn (on the path from the page to here) is not entered again: a form that draws itself is a loop, not
    /// content, and would otherwise cost (draws per form)^depth. The same form drawn again after it finished (twice on a
    /// page, or by two other forms) is walked again, since it may sit in another place; its content is decoded once
    /// (within <see cref="MaxBytes"/> for all forms) and each font dictionary read once. The total work is capped. A form
    /// not entered (a loop, past the cap, too deep, not decoded within the limit) keeps its glyphs where an edited copy may
    /// still draw it, so the walk is <see cref="Incomplete"/>: the page's counts are then reported as zero and the callers
    /// cover the text. So it is when a stream's walk stops past its own limits.
    /// </summary>
    private sealed class FormWalk(PdfDocument document, CancellationToken ct)
    {
        private const int MaxForms = 100_000;
        private const long MaxBytes = 128L << 20;

        /// <summary>Most characters the operators written instead of the old ones may hold, all streams together, each
        /// counted with <see cref="SpliceOverhead"/>: a find and replace on a page rewrites a few thousand operators of a
        /// few dozen characters, a deletion one text run.</summary>
        private const long MaxRewrite = 32L << 20;

        /// <summary>What one rewritten operator costs besides its characters (its place in the list, the string).</summary>
        public const int SpliceOverhead = 64;

        private readonly HashSet<PdfDictionary> _active = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, byte[]?> _bodies = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, FontMetrics?> _fonts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, int> _nextName = new(ReferenceEqualityComparer.Instance);
        private readonly PdfObjectEditService.ContentDecoder _decoder = new(MaxBytes, MaxBytes, ct);
        private FontReader? _reader;
        private int _forms;
        private long _bytes, _rewrite, _ticks;

        public PdfDocument Document => document;

        /// <summary>Some form drawn on the page was not walked, or a stream's walk stopped: glyphs may remain.</summary>
        public bool Incomplete { get; set; }

        /// <summary>Text was shown in a simple font without /Widths (<see cref="Refusal.FontWithoutWidths"/>).</summary>
        public bool FontWithoutWidths { get; set; }

        /// <summary>An inline image's end could not be told as PDFium tells it (<see cref="Refusal.InlineImage"/>).</summary>
        public bool InlineImageUnreadable { get; set; }

        /// <summary>One more unit of work (a token, a glyph, a width): cancellation is checked every 4096.</summary>
        public void Tick()
        {
            if ((++_ticks & 4095) != 0) return;
            CheckingForTesting.Value?.Invoke();
            ct.ThrowIfCancellationRequested();
        }

        /// <summary>A form's decoded content, decoded once; null when not within the limit, or not as PDFium reads it.</summary>
        public byte[]? Body(PdfDictionary form)
        {
            if (!_bodies.TryGetValue(form, out var body)) _bodies[form] = body = _decoder.TryDecode(form);
            return body;
        }

        /// <summary>A font dictionary's metrics, read once per page.</summary>
        public FontMetrics? Font(PdfDictionary? font)
        {
            if (font is null) return null;
            if (!_fonts.TryGetValue(font, out var metrics)) _fonts[font] = metrics = (_reader ??= new FontReader(Tick)).Read(font);
            return metrics;
        }

        /// <summary>Room for a rewritten operator of <paramref name="length"/> characters; false (and the walk incomplete)
        /// past <see cref="MaxRewrite"/>.</summary>
        public bool TryRewrite(int length)
        {
            if (_rewrite + length + SpliceOverhead > MaxRewrite)
            {
                Incomplete = true;
                return false;
            }
            _rewrite += length + SpliceOverhead;
            return true;
        }

        /// <summary>Characters a rewritten operator may still hold.</summary>
        public long RewriteLeft => MaxRewrite - _rewrite - SpliceOverhead;

        /// <summary>The first /HisuiFm{n} not in <paramref name="dict"/>, looked for from the last one given (names are only
        /// added while walking, so it is the first free one from 1, found without trying every one before it).</summary>
        public string FreshName(PdfDictionary dict)
        {
            for (var i = _nextName.GetValueOrDefault(dict, 1); ; i++)
                if (!dict.Elements.ContainsKey($"/HisuiFm{i}"))
                {
                    _nextName[dict] = i + 1;
                    return $"/HisuiFm{i}";
                }
        }

        public bool TryEnter(PdfDictionary form, int length)
        {
            if (_forms >= MaxForms || _bytes + length > MaxBytes || !_active.Add(form))
            {
                Incomplete = true;
                return false;
            }
            _forms++;
            _bytes += length;
            return true;
        }

        public void Leave(PdfDictionary form) => _active.Remove(form);
    }

    /// <summary>
    /// Rewrites one content stream (a page's, or a form XObject's) against <paramref name="resources"/>, starting
    /// from the graphics state in force where it is drawn.
    /// </summary>
    private sealed class Rewriter(
        byte[] src, PdfDictionary? resources, IReadOnlyList<Region> regions, int[] removed,
        GraphicsState initial, int depth, FormWalk walk, bool walkForms = true)
    {
        private const int MaxFormDepth = 8; // forms can nest (or, in broken files, loop)

        /// <summary>Deepest array nesting read (PDFium's own parsing limit): deeper content stops the read, and the walk
        /// is incomplete.</summary>
        private const int MaxArrayNesting = 512;

        /// <summary>
        /// Most tokens kept at once: the operands read since the last operator and the items of the arrays among them
        /// (nested ones too). They are let go at each operator, so this caps what one operator holds, not the stream. PDFium
        /// keeps 16 operands per operator; the longest real operand is a TJ array, two items per glyph at most, so this
        /// lets one TJ show 131,000 glyphs (dozens of densely set pages). Past it the read stops and the walk is
        /// incomplete. Kept, a token takes about 100 bytes: this bounds them to about 26 MB.
        /// </summary>
        private const int MaxHeldTokens = 1 << 18;

        /// <summary>Longest string read (decoded bytes): PDFium keeps the first 32,767 bytes of a longer one (literal or
        /// hex, and shows only those), so past it the read stops. It bounds a string's memory too.</summary>
        public const int MaxStringBytes = 32_767;

        /// <summary>Longest word read (a name with its '/', a number, an operator): PDFium keeps the first 255 bytes of a
        /// longer one (a longer number is another number), so past it the read stops.</summary>
        public const int MaxWordBytes = 255;

        /// <summary>Where the page's content streams were joined (<see cref="JoinedContent.Joins"/>); none in a form.</summary>
        public int[] Joins { get; init; } = [];

        private readonly FontTable fonts = new(resources?.Elements.GetDictionary("/Font"), walk);
        private int _pos;
        private int _arrays;
        private int _held;

        /// <summary>The read stopped before the end (arrays nested too deep, too many tokens held, the rewrite past its
        /// size): the rest was not looked at, so nothing is rewritten and the walk is incomplete.</summary>
        private bool _stopped;

        /// <summary>What <see cref="Next"/> has open: arrays being read and inline images ("BI") whose "ID" is still to
        /// come, innermost on top.</summary>
        private readonly Stack<Token> _open = new();
        private readonly List<(int Start, int End, string Replacement)> _splices = [];
        private readonly Stack<GraphicsState> _stack = new();
        private GraphicsState _gs = initial;
        private Matrix _tm = Matrix.Identity, _tlm = Matrix.Identity;
        private bool _positionKnown = true;

        public byte[]? Run()
        {
            var operands = new List<Token>();
            while (Next() is { } token)
            {
                if (token.Kind != Kind.Operator)
                {
                    if (!Hold()) break;
                    operands.Add(token);
                    continue;
                }
                Execute(token, operands);
                operands.Clear();
                _held = 0;
            }
            // Stopped: the rest of the stream was not read, its glyphs not looked at.
            if (_stopped) walk.Incomplete = true;
            if (_stopped || _splices.Count == 0) return null;

            using var output = new MemoryStream(src.Length + 64);
            var at = 0;
            foreach (var (start, end, replacement) in _splices)
            {
                output.Write(src, at, start - at);
                output.Write(Encoding.ASCII.GetBytes(replacement));
                at = end;
            }
            output.Write(src, at, src.Length - at);
            return output.ToArray();
        }

        /// <summary>One more token kept; past <see cref="MaxHeldTokens"/> the read stops.</summary>
        private bool Hold()
        {
            if (++_held <= MaxHeldTokens) return true;
            Stop();
            return false;
        }

        /// <summary>Stops the read here: nothing more is read, nothing rewritten, the walk is incomplete.</summary>
        private void Stop()
        {
            _stopped = true;
            _pos = src.Length;
        }

        /// <summary>Replaces [<paramref name="start"/>, <paramref name="end"/>) with <paramref name="replacement"/>, within
        /// the page's rewrite budget (past it the read stops).</summary>
        private void Splice(int start, int end, string replacement)
        {
            if (walk.TryRewrite(replacement.Length)) _splices.Add((start, end, replacement));
            else Stop();
        }

        private void Execute(Token op, List<Token> args)
        {
            double N(int i) => i < args.Count && args[i].Kind == Kind.Number ? args[i].Number : 0;
            switch (op.Text)
            {
                case "q": _stack.Push(_gs); break;
                case "Q": if (_stack.Count > 0) _gs = _stack.Pop(); break;
                case "cm" when args.Count == 6:
                    _gs.Ctm = new Matrix(N(0), N(1), N(2), N(3), N(4), N(5)) * _gs.Ctm; break;
                case "BT": _tm = _tlm = Matrix.Identity; _positionKnown = true; break;
                case "Tf" when args.Count == 2:
                    _gs.Font = args[0].Kind == Kind.Name ? args[0].Text : null; _gs.FontSize = N(1); break;
                case "Tc": _gs.CharSpacing = N(0); break;
                case "Tw": _gs.WordSpacing = N(0); break;
                case "Tz": _gs.HScale = N(0) / 100; break;
                case "TL": _gs.Leading = N(0); break;
                case "Ts": _gs.Rise = N(0); break;
                case "Td": MoveLine(N(0), N(1)); break;
                case "TD": _gs.Leading = -N(1); MoveLine(N(0), N(1)); break;
                case "T*": MoveLine(0, -_gs.Leading); break;
                case "Tm" when args.Count == 6:
                    _tm = _tlm = new Matrix(N(0), N(1), N(2), N(3), N(4), N(5)); _positionKnown = true; break;
                case "Tj" when args.Count == 1:
                    Show(op, args, args, prefix: ""); break;
                case "'" when args.Count == 1:
                    MoveLine(0, -_gs.Leading);
                    Show(op, args, args, prefix: "T* "); break;
                case "\"" when args.Count == 3:
                    _gs.WordSpacing = N(0); _gs.CharSpacing = N(1);
                    MoveLine(0, -_gs.Leading);
                    Show(op, args, [args[2]], prefix: $"{Fmt(N(0))} Tw {Fmt(N(1))} Tc T* "); break;
                case "TJ" when args.Count == 1 && args[0].Kind == Kind.Array:
                    Show(op, args, args[0].Items!, prefix: ""); break;
                case "Do" when args.Count == 1 && args[0].Kind == Kind.Name:
                    DrawForm(op, args[0]); break;
            }
        }

        /// <summary>
        /// Walks a form XObject in the current graphics state. If it loses glyphs, an edited copy is added to this
        /// stream's resources under a fresh name and the Do is pointed at it; the original form stays as it was.
        /// </summary>
        private void DrawForm(Token op, Token name)
        {
            var xobjects = resources?.Elements.GetDictionary("/XObject");
            if (!walkForms) return;
            if (xobjects?.Elements.GetDictionary(name.Text) is not { } form || form.Elements.GetName("/Subtype") != "/Form") return;
            if (depth >= MaxFormDepth)
            {
                walk.Incomplete = true; // its glyphs were not looked at
                return;
            }
            if (form.Stream is null) return;
            if (walk.Body(form) is not { } body)
            {
                walk.Incomplete = true; // not decoded within the limit, or not as PDFium reads it: its glyphs not looked at
                return;
            }
            if (body.Length == 0) return;
            if (!walk.TryEnter(form, body.Length)) return; // drawing itself, or past the work cap (marks the walk incomplete)

            var state = _gs;
            if (form.Elements.GetArray("/Matrix") is { Elements.Count: 6 } m)
                state.Ctm = new Matrix(Num(m, 0), Num(m, 1), Num(m, 2), Num(m, 3), Num(m, 4), Num(m, 5)) * state.Ctm;
            // A form without its own resources uses those of the stream that draws it.
            var formResources = form.Elements.GetDictionary("/Resources") ?? resources;
            byte[]? edited;
            try { edited = new Rewriter(body, formResources, regions, removed, state, depth + 1, walk).Run(); }
            finally { walk.Leave(form); }
            if (edited is null) return;

            var fresh = walk.FreshName(xobjects);
            Splice(name.Start, op.End, $"{fresh} Do");
            if (_stopped) return;

            var document = walk.Document;
            var copy = new PdfDictionary(document);
            foreach (var key in form.Elements.Keys)
                if (key is not ("/Length" or "/Filter" or "/DecodeParms"))
                    copy.Elements[key] = form.Elements[key];
            if (formResources is not null && !form.Elements.ContainsKey("/Resources"))
                copy.Elements["/Resources"] = formResources;
            copy.CreateStream(edited);
            document.Internals.AddObject(copy);
            xobjects.Elements[fresh] = copy.Reference;
        }

        private static double Num(PdfArray array, int index) => (array.Elements[index] is PdfReference r ? r.Value : array.Elements[index]) switch
        {
            PdfInteger i => i.Value,
            PdfReal d => d.Value,
            _ => 0,
        };

        private void MoveLine(double tx, double ty) => _tm = _tlm = Matrix.Translate(tx, ty) * _tlm;

        /// <summary>
        /// Advances through <paramref name="items"/> (strings and TJ adjustments) glyph by glyph; if any glyph lies
        /// in a region, the operator (with its operands) is spliced out for an equivalent TJ without those glyphs.
        /// </summary>
        private void Show(Token op, List<Token> args, List<Token> items, string prefix)
        {
            var font = fonts.Get(_gs.Font);
            var fs = _gs.FontSize;
            if (font is null && fonts.LacksWidths(_gs.Font)) walk.FontWithoutWidths = true;
            if (font is null || fs == 0 || !_positionKnown) { _positionKnown = false; return; }

            var th = _gs.HScale;
            var parts = new StringBuilder();
            var kept = new List<byte>();
            var any = false;

            // The operator written instead must fit what is left of the rewrite budget; past it the read stops.
            var over = false;

            void FlushKept()
            {
                if (kept.Count == 0) return;
                if (parts.Length + 2L * kept.Count + 2 > walk.RewriteLeft) over = true;
                else parts.Append('<').Append(Convert.ToHexString(kept.ToArray())).Append('>');
                kept.Clear();
            }

            bool Fits()
            {
                if (!over && parts.Length <= walk.RewriteLeft) return true;
                walk.Incomplete = true;
                Stop();
                return false;
            }

            foreach (var item in items)
            {
                walk.Tick();
                if (item.Kind == Kind.Number)
                {
                    FlushKept();
                    parts.Append(' ').Append(Fmt(item.Number)).Append(' ');
                    if (!Fits()) return;
                    _tm = Matrix.Translate(-item.Number / 1000 * fs * th, 0) * _tm;
                    continue;
                }
                if (item.Kind != Kind.String) continue;

                var bytes = item.Bytes;
                var step = font.TwoByte ? 2 : 1;
                for (var i = 0; i + step <= bytes.Length; i += step)
                {
                    walk.Tick();
                    var code = step == 2 ? (bytes[i] << 8) | bytes[i + 1] : bytes[i];
                    var w0 = font.Width(code) / 1000;
                    var spacing = _gs.CharSpacing + (step == 1 && code == 32 ? _gs.WordSpacing : 0);
                    var tx = (w0 * fs + spacing) * th;

                    var group = RegionOf(w0 * fs * th, fs);
                    if (group >= 0)
                    {
                        any = true;
                        removed[group]++;
                        FlushKept();
                        // The same displacement the glyph had, so everything after it stays put.
                        parts.Append(' ').Append(Fmt(-tx * 1000 / (fs * th))).Append(' ');
                        if (!Fits()) return;
                    }
                    else
                    {
                        for (var k = 0; k < step; k++) kept.Add(bytes[i + k]);
                    }
                    _tm = Matrix.Translate(tx, 0) * _tm;
                }
            }
            FlushKept();

            if (!any || !Fits()) return;
            var start = args.Count > 0 ? args[0].Start : op.Start;
            Splice(start, op.End, $"{prefix}[{parts.ToString().Trim()}] TJ");
        }

        /// <summary>The group of the region holding the glyph about to be shown (centre test), or -1.</summary>
        private int RegionOf(double advance, double fs)
        {
            var trm = _tm * _gs.Ctm;
            var (bx, by) = trm.Point(advance / 2, _gs.Rise);  // middle of the baseline segment
            var (ux, uy) = trm.Vector(0, fs);                    // "up" at full font size
            var cx = bx + ux * 0.3;
            var cy = by + uy * 0.3;
            var tol = Math.Sqrt(ux * ux + uy * uy) * 0.15;
            foreach (var r in regions)
                if (cx >= r.X1 - tol && cx <= r.X2 + tol && cy >= r.Y1 - tol && cy <= r.Y2 + tol)
                    return r.Group;
            return -1;
        }

        private static string Fmt(double v) => Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

        // ── tokenizer ──────────────────────────────────────────────────────────

        private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
        private static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

        /// <summary>
        /// The next token, an array whole (its items read into it) and an inline image as one "BI" token reaching past
        /// its "EI". Nothing here recurses on what the content holds: what is open (arrays being read, inline images whose
        /// "ID" is still to come) is kept on <see cref="_open"/>, innermost last, and each token read goes to the
        /// innermost one (an array keeps it, an inline image's dictionary skips it) or, when nothing is open, is returned.
        /// The end of the stream closes what is open, innermost first. Arrays nested past
        /// <see cref="MaxArrayNesting"/>, and tokens kept (array items, inline images still open) past
        /// <see cref="MaxHeldTokens"/>, stop the read (<see cref="_stopped"/>).
        /// </summary>
        private Token? Next()
        {
            while (true)
            {
                walk.Tick();
                Token token;
                if (!SkipWhiteAndComments())
                {
                    if (_stopped || _open.Count == 0) return null;
                    token = Close(_open.Pop());
                }
                else if (src[_pos] == '[')
                {
                    if (_arrays >= MaxArrayNesting)
                    {
                        Stop();
                        return null;
                    }
                    _open.Push(new Token { Kind = Kind.Array, Start = _pos++, Items = [] });
                    _arrays++;
                    continue;
                }
                else
                {
                    token = Simple();
                    if (token.Kind == Kind.Operator && token.Text == "BI")
                    {
                        if (!Hold()) return null;
                        _open.Push(token);
                        continue;
                    }
                }

                // To the innermost open array or inline image; a "]" or an "ID" closes it, and it goes to the next.
                while (true)
                {
                    if (_open.Count == 0) return token;
                    var open = _open.Peek();
                    if (open.Kind == Kind.Array)
                    {
                        if (token.Kind == Kind.Other && token.Text == "]")
                        {
                            token = Close(_open.Pop());
                            continue;
                        }
                        if (!Hold()) return null;
                        open.Items!.Add(token);
                        break;
                    }
                    if (token.Kind == Kind.Operator && token.Text == "ID")
                    {
                        _open.Pop();
                        SkipImageData(open);
                        token = Close(open);
                        continue;
                    }
                    // The inline image's dictionary: read as it comes (nothing kept), to size its data as PDFium does.
                    (open.Image ??= new InlineImageDictionary()).Read(token, src, resources);
                    break;
                }
            }
        }

        /// <summary>Past white space and comments; false at the end of the stream.</summary>
        private bool SkipWhiteAndComments()
        {
            while (true)
            {
                while (_pos < src.Length && IsWhite(src[_pos])) _pos++;
                if (_pos >= src.Length) return false;
                if (src[_pos] != '%') return true;
                while (_pos < src.Length && src[_pos] is not (10 or 13)) _pos++;
                if (IsJoin(_pos))
                {
                    // PDFium reads on into the next stream (joined with a space): what follows is part of the comment
                    // there, and would show once the streams are written as one.
                    Stop();
                    return false;
                }
            }
        }

        /// <summary>An array or inline image ending here (after its "]" or "EI", or at the end of the stream).</summary>
        private Token Close(Token open)
        {
            if (open.Kind == Kind.Array) _arrays--;
            open.End = _pos;
            return open;
        }

        /// <summary>A token that is not an array (at <see cref="_pos"/>, past white space); "BI" is returned as read.</summary>
        private Token Simple()
        {
            var start = _pos;
            var c = src[_pos];
            switch (c)
            {
                case (byte)'(':
                    return new Token { Kind = Kind.String, Start = start, Bytes = LiteralString(), End = _pos };
                case (byte)'<' when _pos + 1 < src.Length && src[_pos + 1] == '<':
                    SkipDictionary();
                    return new Token { Kind = Kind.Other, Start = start, End = _pos };
                case (byte)'<':
                    return new Token { Kind = Kind.String, Start = start, Bytes = HexString(), End = _pos };
                case (byte)']' or (byte)'{' or (byte)'}' or (byte)'>' or (byte)')':
                    _pos++;
                    return new Token { Kind = Kind.Other, Start = start, End = _pos, Text = ((char)c).ToString() };
                case (byte)'/':
                    _pos++;
                    while (_pos < src.Length && !IsWhite(src[_pos]) && !IsDelimiter(src[_pos])) _pos++;
                    if (_pos - start > MaxWordBytes) return TooLong();
                    return new Token { Kind = Kind.Name, Start = start, End = _pos, Text = Encoding.Latin1.GetString(src, start, _pos - start) };
            }

            while (_pos < src.Length && !IsWhite(src[_pos]) && !IsDelimiter(src[_pos])) _pos++;
            if (_pos == start) _pos++; // stray byte: always make progress
            if (_pos - start > MaxWordBytes) return TooLong();
            var text = Encoding.Latin1.GetString(src, start, _pos - start);
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && (char.IsDigit(text[^1]) || text[^1] == '.'))
                return new Token { Kind = Kind.Number, Start = start, End = _pos, Number = number, Text = text };
            return new Token { Kind = Kind.Operator, Start = start, End = _pos, Text = text };
        }

        /// <summary>A token past <see cref="MaxWordBytes"/> or <see cref="MaxStringBytes"/>: the read stops here.</summary>
        private Token TooLong()
        {
            Stop();
            return new Token { Kind = Kind.Other, Start = src.Length, End = src.Length };
        }

        /// <summary>Whether a join between two of the page's streams is at <paramref name="at"/>.</summary>
        private bool IsJoin(int at) => Joins.Length > 0 && Array.BinarySearch(Joins, at) >= 0;

        /// <summary>Whether a join between two of the page's streams is in [<paramref name="from"/>, <paramref name="to"/>).</summary>
        private bool JoinIn(int from, int to)
        {
            if (Joins.Length == 0) return false;
            var i = Array.BinarySearch(Joins, from);
            if (i < 0) i = ~i;
            return i < Joins.Length && Joins[i] < to;
        }

        /// <summary>A literal string's bytes; past <see cref="MaxStringBytes"/>, or running from one of the page's streams
        /// into the next (PDFium reads a space there, the joined content a line feed), the read stops (empty bytes).</summary>
        private byte[] LiteralString()
        {
            var start = _pos;
            var bytes = new List<byte>();
            var depth = 0;
            _pos++; // (
            while (_pos < src.Length)
            {
                if (bytes.Count > MaxStringBytes)
                {
                    Stop();
                    return [];
                }
                var b = src[_pos++];
                if (b == '(') { depth++; bytes.Add(b); }
                else if (b == ')') { if (depth-- == 0) break; bytes.Add(b); }
                else if (b == '\\' && _pos < src.Length)
                {
                    var e = src[_pos++];
                    switch (e)
                    {
                        case (byte)'n': bytes.Add(10); break;
                        case (byte)'r': bytes.Add(13); break;
                        case (byte)'t': bytes.Add(9); break;
                        case (byte)'b': bytes.Add(8); break;
                        case (byte)'f': bytes.Add(12); break;
                        case 13: if (_pos < src.Length && src[_pos] == 10) _pos++; break; // line continuation
                        case 10: break;
                        case >= (byte)'0' and <= (byte)'7':
                        {
                            var value = e - '0';
                            for (var k = 0; k < 2 && _pos < src.Length && src[_pos] is >= (byte)'0' and <= (byte)'7'; k++)
                                value = value * 8 + (src[_pos++] - '0');
                            bytes.Add((byte)value);
                            break;
                        }
                        default: bytes.Add(e); break; // \( \) \\ and unknown escapes
                    }
                }
                else bytes.Add(b);
            }
            if (bytes.Count > MaxStringBytes || JoinIn(start, _pos))
            {
                Stop();
                return [];
            }
            return [.. bytes];
        }

        /// <summary>A hex string's bytes, decoded as they are read (white space and other bytes skipped, an odd last
        /// digit followed by 0); past <see cref="MaxStringBytes"/> the read stops (empty bytes).</summary>
        private byte[] HexString()
        {
            _pos++; // <
            var bytes = new List<byte>();
            var high = -1;
            while (_pos < src.Length && src[_pos] != '>')
            {
                var c = src[_pos++];
                var v = c is >= (byte)'0' and <= (byte)'9' ? c - '0' : c is >= (byte)'a' and <= (byte)'f' ? c - 'a' + 10
                    : c is >= (byte)'A' and <= (byte)'F' ? c - 'A' + 10 : -1;
                if (v < 0) continue;
                if (high < 0)
                {
                    high = v;
                    continue;
                }
                if (bytes.Count == MaxStringBytes)
                {
                    Stop();
                    return [];
                }
                bytes.Add((byte)(high << 4 | v));
                high = -1;
            }
            _pos++; // >
            if (high >= 0)
            {
                if (bytes.Count == MaxStringBytes)
                {
                    Stop();
                    return [];
                }
                bytes.Add((byte)(high << 4));
            }
            return [.. bytes];
        }

        private void SkipDictionary()
        {
            var depth = 0;
            while (_pos < src.Length)
            {
                if (src[_pos] == '<' && _pos + 1 < src.Length && src[_pos + 1] == '<') { depth++; _pos += 2; }
                else if (src[_pos] == '>' && _pos + 1 < src.Length && src[_pos + 1] == '>') { _pos += 2; if (--depth == 0) return; }
                else if (src[_pos] == '(') LiteralString();
                else _pos++;
            }
        }

        /// <summary>
        /// Skips an inline image's data and its "EI", after its "ID", as PDFium does (PageContentWalker.SkipInlineImage):
        /// PDFium skips unfiltered data of the size its dictionary tells (W × H × components × BPC) and reads "EI" next,
        /// and decodes filtered data to find its end. Where that size can't be told exactly here (filtered data, CCITT
        /// among them; a colour space whose components can't be told; an irregular dictionary), the data holds a
        /// delimited "EI" (another reader may stop there) or no "EI" follows it, the read stops and the page is refused
        /// (<see cref="Refusal.InlineImage"/>): what follows the image may be read otherwise.
        /// </summary>
        private void SkipImageData(Token image)
        {
            if (_pos < src.Length && IsWhite(src[_pos])) _pos++; // the single white-space byte after ID
            var dataStart = _pos;
            var size = (image.Image ?? new InlineImageDictionary()).DataSize();
            if (size < 0 || dataStart + size > src.Length || FindEndImage(dataStart, (int)(dataStart + size) - 1) >= 0)
            {
                RefuseImage();
                return;
            }
            var p = (int)(dataStart + size);
            while (p < src.Length && IsWhite(src[p])) p++;
            if (p + 1 < src.Length && src[p] == 'E' && src[p + 1] == 'I' && (p + 2 == src.Length || IsWhite(src[p + 2]) || IsDelimiter(src[p + 2])))
                _pos = p + 2;
            else RefuseImage();
        }

        private void RefuseImage()
        {
            walk.InlineImageUnreadable = true;
            walk.Incomplete = true;
            Stop();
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

    /// <summary>
    /// An inline image's dictionary, read token by token as PageContentWalker.SkipInlineImage reads it, keeping only what
    /// sizes its data: width, height, bits, image mask, colour space components, whether it is filtered, and whether it is
    /// regular (names as keys, each of those keys once, a value for every key). Constant size, whatever the dictionary holds.
    /// </summary>
    private sealed class InlineImageDictionary
    {
        private long _width = -1, _height = -1, _bits = -1;
        private bool? _imageMask;
        private bool _filtered, _irregular;
        private int _seen;
        private string? _key;
        private int _components; // 0: no colour space; -1: one whose components can't be told

        public void Read(Token token, byte[] src, PdfDictionary? resources)
        {
            if (_key is null)
            {
                if (token.Kind != Kind.Name) _irregular = true;
                _key = token.Text;
                return;
            }
            var bit = _key switch
            {
                "/W" or "/Width" => 1,
                "/H" or "/Height" => 2,
                "/BPC" or "/BitsPerComponent" => 4,
                "/IM" or "/ImageMask" => 8,
                "/F" or "/Filter" => 16,
                "/CS" or "/ColorSpace" => 32,
                _ => 0,
            };
            _key = null;
            if ((_seen & bit) != 0) _irregular = true; // which one PDFium keeps depends on its abbreviation pass
            _seen |= bit;
            var span = src.AsSpan(token.Start, token.End - token.Start);
            switch (bit)
            {
                case 1: _width = PageContentWalker.Integer(span); break;
                case 2: _height = PageContentWalker.Integer(span); break;
                case 4: _bits = PageContentWalker.Integer(span); break;
                case 8: _imageMask = span.SequenceEqual("true"u8) ? true : span.SequenceEqual("false"u8) ? false : null; break;
                case 16: _filtered = !(token.Kind == Kind.Array && token.Items!.Count == 0 || span.SequenceEqual("null"u8)); break;
                case 32:
                    _components = PageContentWalker.InlineColorSpaceComponents(span,
                        name => PdfObjectEditService.ColorSpaceComponents(resources?.Elements.GetDictionary("/ColorSpace"), name));
                    break;
            }
        }

        /// <summary>The bytes of the data as PDFium sizes it, or -1 when that can't be told here.</summary>
        public long DataSize() => _irregular || _key is not null || _filtered ? -1
            : PageContentWalker.InlineSampleBytes(_width, _height, _bits, _imageMask, _components);
    }
}
