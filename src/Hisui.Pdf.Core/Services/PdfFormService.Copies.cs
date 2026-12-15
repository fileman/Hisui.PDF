using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using PdfSharp.Pdf;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Which copies of a field's value beside /V count
/// (<see cref="HoldsValueCopies"/>). The app writes a field shown empty that holds one when the user leaves it, so a copy
/// that cannot show a value would only add an edit: an appearance that draws no text and paints nothing it refers to,
/// and the document's XFA data when it holds no value under the field's name, do not count. What cannot be read (past a
/// limit, damaged, filtered otherwise than Flate) counts.
/// </summary>
internal sealed partial class PdfFormService
{
    /// <summary>The most bytes of one appearance stream read (inflated); a longer one counts as a copy.</summary>
    internal const int MaxAppearanceBytes = 1024 * 1024;

    /// <summary>The most appearance streams of one widget read (its /N, /R and /D, each a stream or one per
    /// state); a widget with more counts as holding a copy. Every entry of the /AP and of its
    /// state dictionaries counts, an empty state dictionary too.</summary>
    internal const int MaxAppearanceStreams = 64;

    /// <summary>The most characters of one XFA packet read; a longer one counts as holding every value.</summary>
    internal const int MaxXfaChars = 8 * 1024 * 1024;

    /// <summary>The most bytes (stored and inflated) of XFA packets one pass reads, a budget
    /// of their own: a large XFA no longer uses up the one stream values and appearances are read with.</summary>
    internal const long MaxXfaBytesPerPass = 4L * MaxXfaChars;

    /// <summary>The most strings an appearance shows that are compared with a list box's
    /// options; one showing more counts as a copy.</summary>
    internal const int MaxShownStrings = 256;

    /// <summary>The most options of a list box its appearance's strings are compared with; more: it counts.</summary>
    internal const int MaxComparedOptions = 4096;

    /// <summary>The most shown strings looked up among options in one pass; past it, an appearance that shows
    /// text counts as a copy. Characters, not strings: each option read and
    /// each string looked up is charged its length plus one (100 000 list boxes sharing an appearance that shows a 1 MiB
    /// string were 10^11 character steps within 10^7 strings).</summary>
    internal const long MaxOptionChars = 32L * 1024 * 1024;

    /// <summary>The deepest element of an XFA packet read; deeper, the XFA counts as
    /// unreadable (every field holding a copy).</summary>
    internal const int MaxXfaDepth = 256;

    /// <summary>The most attributes of one XFA element read; more, the XFA counts as
    /// unreadable.</summary>
    internal const int MaxXfaAttributes = 1024;

    private const string XfaDataNamespace = "http://www.xfa.org/schema/xfa-data/1.0/";

    private static readonly Regex XfaIndex = new(@"\[\d+\]$", RegexOptions.CultureInvariant);

    private sealed partial class FieldReads
    {
        private readonly ScriptBudget _appearanceBudget = new(); // apart from stream values'
        private readonly ScriptBudget _xfaBudget = new(MaxXfaBytesPerPass);
        private readonly Dictionary<PdfDictionary, Shown> _contents = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, Shown> _appearances = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, Shown> _stateSets = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfArray, HashSet<string>?> _options = new(ReferenceEqualityComparer.Instance);
        private long _optionChars;
        private XfaValues? _xfa;

        /// <summary>Whether <paramref name="widget"/>'s appearance (/AP) may show a value:
        /// one of its streams (/N, /R, /D, each a stream or a dictionary of states) shows text (Tj, TJ, ', "), paints an
        /// XObject (Do) or an inline image (BI), or cannot be read; or the /AP is not a dictionary of those. Each stream
        /// is read once per pass, charged to the pass's budget. Each /AP dictionary and each
        /// dictionary of states is looked at once per pass (an /AP shared by 100 000 widgets, with 100 000 empty state
        /// dictionaries, was 10^10 steps); a pattern set for painting (/P scn, /P SCN)
        /// and a shading painted (sh) count too; with <paramref name="options"/> (a list box with no value
        /// and nothing selected: <see cref="BlankListOptions"/>), text that only draws those options does not.</summary>
        public bool AppearanceShows(PdfDictionary widget, PdfArray? options = null)
        {
            if (!widget.Elements.ContainsKey("/AP")) return false;
            if (Resolve(widget.Elements["/AP"]) is not PdfDictionary ap) return true;
            var shown = Appearance(ap);
            if (shown.Always) return true;
            if (shown.Strings.Count == 0) return false;
            // A list box appearance that marks a line (a filled area, or text in another colour
            // than the rest, as viewers mark the selected option) may show the old choice: it counts.
            if (options is null || shown.Marks) return true;
            // Once per appearance and options (shared by many list boxes).
            shown.AmongOptions ??= new Dictionary<PdfArray, bool>(ReferenceEqualityComparer.Instance);
            if (!shown.AmongOptions.TryGetValue(options, out var among))
                shown.AmongOptions[options] = among = AllAmongOptions(shown.Strings, options);
            return !among;
        }

        private Shown Appearance(PdfDictionary ap)
        {
            if (_appearances.TryGetValue(ap, out var known)) return known;
            var result = new Shown();
            var entries = 0;
            foreach (var key in ap.Elements.Keys)
            {
                switch (Resolve(ap.Elements[key]))
                {
                    case PdfDictionary { Stream: not null } stream:
                        result.Add(Content(stream));
                        break;
                    case PdfDictionary states:
                        entries += states.Elements.Count;
                        if (entries < MaxAppearanceStreams) result.Add(States(states));
                        break;
                    default:
                        result.Always = true;
                        break;
                }
                if (++entries > MaxAppearanceStreams) result.Always = true;
                if (result.Always) break;
            }
            return _appearances[ap] = result;
        }

        private Shown States(PdfDictionary states)
        {
            if (_stateSets.TryGetValue(states, out var known)) return known;
            var result = new Shown { Always = states.Elements.Count > MaxAppearanceStreams };
            if (!result.Always)
                foreach (var state in states.Elements.Values)
                {
                    if (Resolve(state) is PdfDictionary { Stream: not null } stream) result.Add(Content(stream));
                    else result.Always = true;
                    if (result.Always) break;
                }
            return _stateSets[states] = result;
        }

        private Shown Content(PdfDictionary stream)
        {
            if (!_contents.TryGetValue(stream, out var shown))
                _contents[stream] = shown = StreamBytes(stream, MaxAppearanceBytes, _appearanceBudget) is { } bytes
                    ? ShownBy(bytes)
                    : new Shown { Always = true };
            return shown;
        }

        /// <summary>Whether every string in <paramref name="strings"/> is an option of
        /// <paramref name="opt"/> (as shown or exported) or blank. False when that cannot be told: options that are not
        /// strings, more than <see cref="MaxComparedOptions"/>, or the pass past <see cref="MaxOptionChars"/>.</summary>
        private bool AllAmongOptions(List<string> strings, PdfArray opt)
        {
            if (!_options.TryGetValue(opt, out var texts)) _options[opt] = texts = OptionTexts(opt);
            if (texts is null) return false;
            foreach (var s in strings) _optionChars += s.Length + 1L; // charged before any is read
            if (_optionChars > MaxOptionChars) return false;
            return strings.All(s => string.IsNullOrWhiteSpace(s) || texts.Contains(s) || texts.Contains(s.Trim()));
        }

        private HashSet<string>? OptionTexts(PdfArray opt)
        {
            if (opt.Elements.Count > MaxComparedOptions) return null;
            var texts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in opt.Elements)
            {
                switch (Resolve(item))
                {
                    case PdfString s:
                        if (!Charge(s.Value)) return null;
                        texts.Add(s.Value);
                        break;
                    case PdfArray { Elements.Count: 2 } pair when Resolve(pair.Elements[0]) is PdfString export && Resolve(pair.Elements[1]) is PdfString display:
                        if (!Charge(export.Value) || !Charge(display.Value)) return null;
                        texts.Add(export.Value);
                        texts.Add(display.Value);
                        break;
                    default:
                        return null;
                }
            }
            return texts;

            // An option (one string object can be the option of many lists) is charged as it is hashed.
            bool Charge(string text) => (_optionChars += text.Length + 1L) <= MaxOptionChars;
        }

        /// <summary>Whether the XFA data of <paramref name="doc"/> (the datasets packet) may
        /// hold a value of <paramref name="field"/>: an element or attribute named as the field (its /T without an XFA
        /// index "[0]") with text. Any value at all when the template binds fields to data by reference (match="dataRef":
        /// names need not agree), or when the XFA cannot be read. Read once per pass. Text counts for every element it is in within the data (rich text: the field's element holds
        /// &lt;body&gt;&lt;p&gt;); a value in the form packet (a field not bound to data) counts for every field; a
        /// binding is read as XML (a character reference in it is read as the character).</summary>
        public bool XfaHolds(PdfDocument doc, PdfDictionary field)
        {
            _xfa ??= ReadXfa(doc);
            if (_xfa.All) return true;
            return _xfa.Names.Count > 0 && _xfa.Names.Contains(XfaIndex.Replace(PartialName(field), ""));
        }

        private XfaValues ReadXfa(PdfDocument doc)
        {
            var result = new XfaValues();
            if (Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is not PdfDictionary acro || !acro.Elements.ContainsKey("/XFA"))
                return result;
            switch (Resolve(acro.Elements["/XFA"]))
            {
                case PdfDictionary { Stream: not null } whole: // one XDP document
                    if (XfaText(whole) is not { } text || !CollectXfa(text, result)) return result.Unreadable();
                    break;
                case PdfArray packets: // (name) stream pairs
                    if (packets.Elements.Count % 2 != 0) return result.Unreadable();
                    for (var i = 0; i < packets.Elements.Count; i += 2)
                    {
                        if (Resolve(packets.Elements[i]) is not PdfString { Value: var name }) return result.Unreadable();
                        if (name is not ("datasets" or "template" or "form")) continue;
                        if (Resolve(packets.Elements[i + 1]) is not PdfDictionary { Stream: not null } packet || XfaText(packet) is not { } packetText ||
                            !CollectXfa(packetText, result))
                            return result.Unreadable();
                    }
                    break;
                default:
                    return result.Unreadable();
            }
            if ((result.DataRef && result.Names.Count > 0) || result.FormValue) result.All = true;
            return result;
        }

        private string? XfaText(PdfDictionary stream) =>
            StreamBytes(stream, 3L * MaxXfaChars, _xfaBudget) is { } bytes ? Encoding.UTF8.GetString(bytes).TrimStart('﻿') : null;
    }

    /// <summary>What an appearance (a stream, a dictionary of states, an /AP) shows.</summary>
    internal sealed class Shown
    {
        /// <summary>It may show a value whatever it is compared with: it cannot be read, is past a limit, or paints
        /// something other than text (an XObject, an image, a shading, a pattern).</summary>
        public bool Always { get; set; }

        /// <summary>The strings it shows as text (Tj, ', ": the string; TJ: its strings joined), Latin-1.</summary>
        public List<string> Strings { get; } = [];

        /// <summary>It fills an area (a line marked as selected: re f) or shows text in more
        /// than one colour (the selected line in white): it may show which option was chosen.</summary>
        public bool Marks { get; set; }

        /// <summary>Whether its strings are all among a list box's options, per options array.</summary>
        public Dictionary<PdfArray, bool>? AmongOptions { get; set; }

        public void Add(Shown other)
        {
            Marks |= other.Marks;
            if (other.Always || Strings.Count + other.Strings.Count > MaxShownStrings) Always = true;
            else Strings.AddRange(other.Strings);
        }

        public void AddText(string? text)
        {
            if (text is null || Strings.Count >= MaxShownStrings) Always = true;
            else Strings.Add(text);
        }
    }

    internal sealed class XfaValues
    {
        /// <summary>Every field counts as held by the XFA data.</summary>
        public bool All { get; set; }

        /// <summary>The names of the data elements and attributes holding text.</summary>
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        /// <summary>A template binds a field to data by reference (match="dataRef").</summary>
        public bool DataRef { get; set; }

        /// <summary>The form packet holds text (a value of a field not bound to data).</summary>
        public bool FormValue { get; set; }

        public XfaValues Unreadable()
        {
            All = true;
            return this;
        }
    }

    /// <summary>Adds to <paramref name="result"/>'s names the name of every element inside a datasets element
    /// of <paramref name="xml"/> that holds text, and of every attribute there with a value (namespace declarations and
    /// the XFA data namespace's own attributes aside); false when <paramref name="xml"/> is not well-formed. Text counts for every element it is in, up to the datasets element (each element credited once); text in a form
    /// packet (an element "form" outside the datasets) is noted, as is a binding by reference (an attribute match whose
    /// value, read as XML, is dataRef). False too for an element deeper than
    /// <see cref="MaxXfaDepth"/> or with more than <see cref="MaxXfaAttributes"/> attributes. The attributes are counted before the reader runs (<see cref="XfaTagTooWide"/>).</summary>
    internal static bool CollectXfa(string xml, XfaValues result)
    {
        if (XfaTagTooWide(xml)) return false; // the reader reads every attribute of a tag before counting them
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            ConformanceLevel = ConformanceLevel.Fragment,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var path = new List<string>();
            var credited = new List<bool>(); // the element at that depth is in the names (and so are those above it)
            var datasets = -1; // the depth of the datasets element the reader is in
            var form = -1; // the depth of the form packet the reader is in
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        var local = reader.LocalName;
                        var depth = reader.Depth;
                        if (depth > MaxXfaDepth || reader.AttributeCount > MaxXfaAttributes) return false;
                        if (depth < path.Count)
                        {
                            path[depth] = local;
                            credited[depth] = false;
                        }
                        else
                        {
                            path.Add(local);
                            credited.Add(false);
                        }
                        if (reader.MoveToFirstAttribute())
                        {
                            do
                            {
                                if (reader.LocalName == "match" && reader.Value.Trim().Equals("dataRef", StringComparison.OrdinalIgnoreCase))
                                    result.DataRef = true;
                                if (datasets >= 0 && reader.Prefix != "xmlns" && reader.LocalName != "xmlns" && reader.NamespaceURI != XfaDataNamespace &&
                                    !string.IsNullOrWhiteSpace(reader.Value))
                                    result.Names.Add(reader.LocalName);
                            } while (reader.MoveToNextAttribute());
                            reader.MoveToElement();
                        }
                        if (datasets < 0 && form < 0 && !reader.IsEmptyElement)
                        {
                            if (local == "datasets") datasets = depth;
                            else if (local == "form") form = depth;
                        }
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace:
                        if (string.IsNullOrWhiteSpace(reader.Value)) break;
                        if (form >= 0 && reader.Depth > form) result.FormValue = true;
                        else if (datasets >= 0 && reader.Depth > datasets)
                            for (var k = reader.Depth - 1; k > datasets && !credited[k]; k--)
                            {
                                result.Names.Add(path[k]);
                                credited[k] = true;
                            }
                        break;
                    case XmlNodeType.EndElement:
                        if (reader.Depth == datasets) datasets = -1;
                        if (reader.Depth == form) form = -1;
                        break;
                }
            }
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>Whether a tag of <paramref name="xml"/> holds more than
    /// <see cref="MaxXfaAttributes"/> attributes, counted as equals signs outside quoted values, in one pass: comments,
    /// CDATA sections and processing instructions skipped as XML reads them. Anything else XML refuses (a DOCTYPE, a stray
    /// '&lt;') stops the reader at that point, before what follows; counting past it only counts more.</summary>
    internal static bool XfaTagTooWide(string xml)
    {
        for (var i = 0; i < xml.Length; i++)
        {
            if (xml[i] != '<') continue;
            var rest = xml.AsSpan(i);
            if (rest.StartsWith("<!--")) i = SkipPast(xml, i + 4, "-->");
            else if (rest.StartsWith("<![CDATA[")) i = SkipPast(xml, i + 9, "]]>");
            else if (rest.StartsWith("<?")) i = SkipPast(xml, i + 2, "?>");
            else
            {
                var attributes = 0;
                var quote = '\0';
                for (i++; i < xml.Length; i++)
                {
                    var c = xml[i];
                    if (quote != '\0')
                    {
                        if (c == quote) quote = '\0';
                    }
                    else if (c is '"' or '\'') quote = c;
                    else if (c == '=' && ++attributes > MaxXfaAttributes) return true;
                    else if (c == '>') break;
                }
            }
        }
        return false;

        // The index of the last character of the first `end` at or after `from` (the end of the text when none).
        static int SkipPast(string xml, int from, string end)
        {
            var at = xml.IndexOf(end, Math.Min(from, xml.Length), StringComparison.Ordinal);
            return at < 0 ? xml.Length : at + end.Length - 1;
        }
    }

    /// <summary>Whether content stream <paramref name="content"/> shows text (Tj, TJ, ',
    /// "), paints an XObject (Do) or holds an inline image (BI): the operators an appearance could show a value with
    /// (strings, names, comments and dictionaries skipped). Or paints a
    /// shading (sh) or sets a pattern to paint with (a name operand to scn or SCN: a tiling pattern can draw text); and
    /// what text it shows is kept. Whether it fills an area or shows text in
    /// more than one fill colour, text rendering mode or graphics state (<see cref="Shown.Marks"/>). Each operation setting one is numbered once, the same operation the same number; text
    /// operators compare numbers (a look rebuilt as a string per text operator cost the length of the operation each).</summary>
    internal static Shown ShownBy(ReadOnlySpan<byte> content)
    {
        var shown = new Shown();
        var operands = new List<string>(); // the strings among the operands since the last operator
        var nameLast = false; // the last operand is a name (scn/SCN: a pattern)
        var operandsAt = 0; // where the operands of the next operator start
        var looks = new Dictionary<string, int>(StringComparer.Ordinal) { [""] = 0 }; // the operations, numbered
        int Look(ReadOnlySpan<byte> operation)
        {
            var text = Operation(operation);
            if (!looks.TryGetValue(text, out var number)) looks[text] = number = looks.Count;
            return number;
        }
        int fill = 0, render = 0, state = 0; // the fill colour, text rendering mode and graphics state set
        (int, int, int)? textLook = null; // fill, render and state of the first text shown
        var saved = new Stack<(int, int, int)>(); // q ... Q
        var i = 0;
        while (i < content.Length && !shown.Always)
        {
            var c = content[i];
            if (c == '%')
            {
                while (i < content.Length && content[i] is not ((byte)'\n' or (byte)'\r')) i++;
                continue;
            }
            if (c == '(')
            {
                operands.Add(LiteralString(content, ref i));
                nameLast = false;
                continue;
            }
            if (c == '<' && i + 1 < content.Length && content[i + 1] == '<')
            {
                i += 2; // a dictionary
                continue;
            }
            if (c == '<')
            {
                operands.Add(HexString(content, ref i));
                nameLast = false;
                continue;
            }
            if (c == '/')
            {
                i++;
                while (i < content.Length && IsRegular(content[i])) i++;
                nameLast = true;
                continue;
            }
            if (!IsRegular(c))
            {
                i++;
                continue;
            }
            var start = i;
            while (i < content.Length && IsRegular(content[i])) i++;
            var token = content[start..i];
            if (token[0] is (byte)'+' or (byte)'-' or (byte)'.' or >= (byte)'0' and <= (byte)'9')
            {
                nameLast = false; // a number
                continue;
            }
            var isText = token.SequenceEqual("Tj"u8) || token.SequenceEqual("'"u8) || token.SequenceEqual("\""u8) || token.SequenceEqual("TJ"u8);
            if (token.SequenceEqual("Tj"u8) || token.SequenceEqual("'"u8) || token.SequenceEqual("\""u8))
                shown.AddText(operands.Count > 0 ? operands[^1] : null);
            else if (token.SequenceEqual("TJ"u8))
                shown.AddText(operands.Count > 0 ? string.Concat(operands) : null);
            else if (token.SequenceEqual("Do"u8) || token.SequenceEqual("BI"u8) || token.SequenceEqual("sh"u8) ||
                     (nameLast && (token.SequenceEqual("scn"u8) || token.SequenceEqual("SCN"u8))))
                shown.Always = true;
            // What marks a line as selected.
            else if (token.SequenceEqual("f"u8) || token.SequenceEqual("F"u8) || token.SequenceEqual("f*"u8) || token.SequenceEqual("B"u8) ||
                     token.SequenceEqual("B*"u8) || token.SequenceEqual("b"u8) || token.SequenceEqual("b*"u8))
                shown.Marks = true;
            // Once a mark is found, the look no longer matters.
            else if (shown.Marks)
            {
            }
            else if (token.SequenceEqual("g"u8) || token.SequenceEqual("rg"u8) || token.SequenceEqual("k"u8) || token.SequenceEqual("sc"u8) ||
                     token.SequenceEqual("scn"u8) || token.SequenceEqual("cs"u8))
                fill = Look(content[operandsAt..i]);
            else if (token.SequenceEqual("Tr"u8))
                render = Look(content[operandsAt..i]);
            else if (token.SequenceEqual("gs"u8))
                state = Look(content[operandsAt..i]);
            else if (token.SequenceEqual("q"u8))
                saved.Push((fill, render, state));
            else if (token.SequenceEqual("Q"u8) && saved.Count > 0)
                (fill, render, state) = saved.Pop();
            if (isText && !shown.Marks)
            {
                var look = (fill, render, state);
                if (textLook is null) textLook = look;
                else if (textLook != look) shown.Marks = true;
            }
            operands.Clear();
            nameLast = false;
            operandsAt = i;
        }
        return shown;
    }

    /// <summary>An operator with its operands, white space between them made one space.</summary>
    private static string Operation(ReadOnlySpan<byte> operation) =>
        string.Join(' ', Encoding.Latin1.GetString(operation).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsRegular(byte b) => b is not (0 or 9 or 10 or 12 or 13 or 32 or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or
        (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%');

    /// <summary>The literal string at <paramref name="i"/> (its '('), escapes read, as Latin-1;
    /// <paramref name="i"/> past its ')'.</summary>
    private static string LiteralString(ReadOnlySpan<byte> content, ref int i)
    {
        var text = new StringBuilder();
        var depth = 0;
        for (; i < content.Length; i++)
        {
            var b = content[i];
            if (b == '\\' && i + 1 < content.Length)
            {
                var e = content[++i];
                switch (e)
                {
                    case (byte)'n': text.Append('\n'); break;
                    case (byte)'r': text.Append('\r'); break;
                    case (byte)'t': text.Append('\t'); break;
                    case (byte)'b': text.Append('\b'); break;
                    case (byte)'f': text.Append('\f'); break;
                    case (byte)'\r':
                        if (i + 1 < content.Length && content[i + 1] == '\n') i++;
                        break;
                    case (byte)'\n':
                        break;
                    case >= (byte)'0' and <= (byte)'7':
                        var code = e - '0';
                        for (var n = 0; n < 2 && i + 1 < content.Length && content[i + 1] is >= (byte)'0' and <= (byte)'7'; n++)
                            code = code * 8 + (content[++i] - '0');
                        text.Append((char)(code & 0xFF));
                        break;
                    default:
                        text.Append((char)e);
                        break;
                }
                continue;
            }
            if (b == '(')
            {
                if (depth++ > 0) text.Append('(');
                continue;
            }
            if (b == ')')
            {
                if (--depth == 0)
                {
                    i++;
                    break;
                }
                text.Append(')');
                continue;
            }
            text.Append((char)b);
        }
        return text.ToString();
    }

    /// <summary>The hex string at <paramref name="i"/> (its '&lt;'), as Latin-1; <paramref name="i"/> past
    /// its '&gt;'.</summary>
    private static string HexString(ReadOnlySpan<byte> content, ref int i)
    {
        var text = new StringBuilder();
        var high = -1;
        for (i++; i < content.Length && content[i] != '>'; i++)
        {
            var v = content[i] switch
            {
                >= (byte)'0' and <= (byte)'9' => content[i] - '0',
                >= (byte)'a' and <= (byte)'f' => content[i] - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => content[i] - 'A' + 10,
                _ => -1,
            };
            if (v < 0) continue;
            if (high < 0) high = v;
            else
            {
                text.Append((char)(high * 16 + v));
                high = -1;
            }
        }
        if (high >= 0) text.Append((char)(high * 16));
        i++;
        return text.ToString();
    }
}
