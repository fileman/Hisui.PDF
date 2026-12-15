using System.IO.Compression;
using System.Text;

namespace Hisui.Pdf.Core.Tests.Fixtures;

/// <summary>
/// Writes a PDF by hand, object by object: plain objects, Flate-compressed streams and objects packed into a compressed
/// object stream (/ObjStm), with a cross-reference stream; <see cref="Update"/> appends an incremental update (a second
/// xref stream with /Prev), so the replaced objects stay in the bytes as an earlier revision. What PDFsharp can't write,
/// for tests that need data hidden where a byte search can't see it without decompressing.
/// </summary>
internal sealed class RawPdf
{
    private readonly SortedDictionary<int, string> _plain = [];
    private readonly SortedDictionary<int, string> _packed = [];
    private readonly SortedDictionary<int, (string Dict, byte[] Data, bool Flate)> _streams = [];

    public RawPdf Obj(int n, string body) { _plain[n] = body; return this; }

    /// <summary>An object stored inside the (Flate-compressed) object stream.</summary>
    public RawPdf Packed(int n, string body) { _packed[n] = body; return this; }

    public RawPdf Stream(int n, string dict, string data, bool flate = true) => Stream(n, dict, Encoding.Latin1.GetBytes(data), flate);

    public RawPdf Stream(int n, string dict, byte[] data, bool flate = true) { _streams[n] = (dict, data, flate); return this; }

    /// <summary>The file, with /Root <paramref name="root"/>, optionally /Info <paramref name="info"/>, and
    /// <paramref name="trailer"/> (more trailer entries, such as an /ID) as written.</summary>
    public byte[] Build(int root, int? info = null, string? trailer = null)
    {
        var output = new MemoryStream();
        Write(output, "%PDF-1.7\n%âãÏÓ\n");
        var entries = new SortedDictionary<int, (int Type, long A, int B)>();
        WriteObjects(output, entries);
        var objStm = _packed.Count == 0 ? (int?)null : Math.Max(Max(), 0) + 1;
        if (objStm is { } os)
        {
            var header = new StringBuilder();
            var body = new StringBuilder();
            var index = 0;
            foreach (var (n, text) in _packed)
            {
                header.Append($"{n} {body.Length} ");
                body.Append(text).Append('\n');
                entries[n] = (2, os, index++);
            }
            var content = Encoding.Latin1.GetBytes(header.ToString() + body);
            entries[os] = (1, output.Position, 0);
            WriteStream(output, os, $"/Type /ObjStm /N {_packed.Count} /First {Encoding.Latin1.GetByteCount(header.ToString())}", content, flate: true);
        }
        var size = entries.Keys.Max() + 2;
        var xref = size - 1;
        WriteXref(output, entries, xref, size, root, info, prev: null, full: true, trailer);
        return output.ToArray();
    }

    /// <summary>Appends an incremental update to <paramref name="file"/> that redefines plain objects; /Prev points at
    /// the last cross-reference section, found through the file's startxref.</summary>
    public static byte[] Update(byte[] file, int root, int? info, params (int N, string Body)[] objects)
    {
        var text = Encoding.Latin1.GetString(file);
        var at = text.LastIndexOf("startxref", StringComparison.Ordinal);
        var prev = long.Parse(text[(at + 9)..].Trim().Split('\n')[0].Trim());
        var size = int.Parse(System.Text.RegularExpressions.Regex.Matches(text, @"/Size (\d+)")[^1].Groups[1].Value);
        var output = new MemoryStream();
        output.Write(file);
        var entries = new SortedDictionary<int, (int Type, long A, int B)>();
        foreach (var (n, body) in objects)
        {
            entries[n] = (1, output.Position, 0);
            Write(output, $"{n} 0 obj\n{body}\nendobj\n");
        }
        var xref = size;
        WriteXref(output, entries, xref, size + 1, root, info, prev, full: false);
        return output.ToArray();
    }

    /// <summary>The file with a classic cross-reference table and trailer dictionary (no object stream: packed objects
    /// are not allowed), whose trailer has /Size, /Root, optionally /Info, and <paramref name="trailer"/> as written.</summary>
    public byte[] BuildClassic(int root, int? info = null, string? trailer = null)
    {
        if (_packed.Count > 0) throw new InvalidOperationException("A classic cross-reference table can't list packed objects.");
        var output = new MemoryStream();
        Write(output, "%PDF-1.7\n%âãÏÓ\n");
        var entries = new SortedDictionary<int, (int Type, long A, int B)>();
        WriteObjects(output, entries);
        var size = entries.Keys.DefaultIfEmpty(0).Max() + 1;
        WriteClassicXref(output, Enumerable.Range(0, size).Select(n => (n, entries.TryGetValue(n, out var e) ? e.A : -1L)).ToList(),
            size, root, info, prev: null, trailer);
        return output.ToArray();
    }

    /// <summary>Appends a classic incremental update to <paramref name="file"/> (built by <see cref="BuildClassic"/>) that
    /// adds or redefines plain objects, with <paramref name="trailer"/> in its trailer.</summary>
    public static byte[] UpdateClassic(byte[] file, int root, int? info, string? trailer, params (int N, string Body)[] objects)
    {
        var text = Encoding.Latin1.GetString(file);
        var at = text.LastIndexOf("startxref", StringComparison.Ordinal);
        var prev = long.Parse(text[(at + 9)..].Trim().Split('\n')[0].Trim());
        var size = int.Parse(System.Text.RegularExpressions.Regex.Matches(text, @"/Size (\d+)")[^1].Groups[1].Value);
        var output = new MemoryStream();
        output.Write(file);
        var rows = new List<(int N, long Offset)>();
        foreach (var (n, body) in objects)
        {
            rows.Add((n, output.Position));
            Write(output, $"{n} 0 obj\n{body}\nendobj\n");
        }
        WriteClassicXref(output, rows, Math.Max(size, objects.Max(o => o.N) + 1), root, info, prev, trailer);
        return output.ToArray();
    }

    private static void WriteClassicXref(Stream output, List<(int N, long Offset)> rows, int size, int root, int? info, long? prev, string? trailer)
    {
        var offset = output.Position;
        var table = new StringBuilder("xref\n");
        foreach (var (n, at) in rows)
            table.Append($"{n} 1\n").Append(n == 0 ? "0000000000 65535 f\r\n" : at < 0 ? "0000000000 00000 f\r\n" : $"{at:0000000000} 00000 n\r\n");
        Write(output, table.ToString());
        Write(output, $"trailer\n<< /Size {size} /Root {root} 0 R" + (info is { } i ? $" /Info {i} 0 R" : "") +
                      (prev is { } p ? $" /Prev {p}" : "") + (trailer is null ? "" : " " + trailer) + " >>\n");
        Write(output, $"startxref\n{offset}\n%%EOF\n");
    }

    private int Max() => _plain.Keys.Concat(_packed.Keys).Concat(_streams.Keys).DefaultIfEmpty(0).Max();

    private void WriteObjects(Stream output, SortedDictionary<int, (int Type, long A, int B)> entries)
    {
        foreach (var n in _plain.Keys.Concat(_streams.Keys).Order())
        {
            entries[n] = (1, output.Position, 0);
            if (_plain.TryGetValue(n, out var body)) Write(output, $"{n} 0 obj\n{body}\nendobj\n");
            else
            {
                var (dict, data, flate) = _streams[n];
                WriteStream(output, n, dict, data, flate);
            }
        }
    }

    private static void WriteStream(Stream output, int n, string dict, byte[] data, bool flate)
    {
        var bytes = flate ? Deflate(data) : data;
        Write(output, $"{n} 0 obj\n<< {dict} /Length {bytes.Length}{(flate ? " /Filter /FlateDecode" : "")} >>\nstream\n");
        output.Write(bytes);
        Write(output, "\nendstream\nendobj\n");
    }

    private static void WriteXref(Stream output, SortedDictionary<int, (int Type, long A, int B)> entries, int xref, int size,
        int root, int? info, long? prev, bool full, string? trailer = null)
    {
        var offset = output.Position;
        entries[xref] = (1, offset, 0);
        var rows = new MemoryStream();
        var index = new StringBuilder();
        if (full)
        {
            for (var n = 0; n < size; n++)
            {
                var (type, a, b) = n == 0 ? (0, 0L, 65535) : entries.TryGetValue(n, out var e) ? e : (0, 0L, 0);
                Row(rows, type, a, b);
            }
            index.Append($"0 {size}");
        }
        else
        {
            foreach (var (n, (type, a, b)) in entries)
            {
                Row(rows, type, a, b);
                index.Append($"{n} 1 ");
            }
        }
        var dict = $"/Type /XRef /Size {size} /W [1 4 2] /Index [{index.ToString().Trim()}] /Root {root} 0 R" +
                   (info is { } i ? $" /Info {i} 0 R" : "") + (prev is { } p ? $" /Prev {p}" : "") + (trailer is null ? "" : " " + trailer);
        WriteStream(output, xref, dict, rows.ToArray(), flate: false);
        Write(output, $"startxref\n{offset}\n%%EOF\n");
    }

    private static void Row(Stream rows, int type, long a, int b)
    {
        rows.WriteByte((byte)type);
        rows.WriteByte((byte)(a >> 24)); rows.WriteByte((byte)(a >> 16)); rows.WriteByte((byte)(a >> 8)); rows.WriteByte((byte)a);
        rows.WriteByte((byte)(b >> 8)); rows.WriteByte((byte)b);
    }

    private static void Write(Stream output, string text) => output.Write(Encoding.Latin1.GetBytes(text));

    internal static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    /// <summary>
    /// Whether <paramref name="marker"/> is anywhere in <paramref name="pdf"/>: in its bytes as they are (as text or hex),
    /// or, with <paramref name="decompress"/>, inside any stream once decoded (its /Filter chain: Flate, ASCII85, ASCIIHex,
    /// LZW, RunLength; any stream that inflates as it is, too); in either, also in the strings shown one after another
    /// (a TJ array splits the text between its strings), and as character codes of a font whose /ToUnicode CMap (any in
    /// the file) maps them to the marker's characters (glyph IDs).
    /// </summary>
    public static bool Contains(byte[] pdf, string marker, bool decompress = true)
    {
        var pieces = new List<byte[]> { pdf };
        if (decompress) pieces.AddRange(DecodedStreams(pdf));
        var codes = decompress ? CodesFor(marker, pieces) : [];
        foreach (var piece in pieces)
        {
            if (Found(piece, marker)) return true;
            var shown = Strings(piece);
            if (Found(shown, marker)) return true;
            foreach (var code in codes)
                if (shown.AsSpan().IndexOf(code) >= 0) return true;
        }
        return false;
    }

    /// <summary>Every stream's data decoded through its /Filter chain (as far as the filters are known), and inflated as
    /// it is when that works (a /Filter this reading of the dictionary misses).</summary>
    private static List<byte[]> DecodedStreams(byte[] pdf)
    {
        var result = new List<byte[]>();
        ReadOnlySpan<byte> all = pdf;
        var text = Encoding.Latin1.GetString(pdf);
        var from = 0;
        while (true)
        {
            var at = all[from..].IndexOf("stream"u8);
            if (at < 0) return result;
            var keyword = from + at;
            var start = keyword + 6;
            from = start;
            if (keyword >= 3 && all.Slice(keyword - 3, 3).SequenceEqual("end"u8)) continue;
            if (start >= all.Length) return result;
            if (all[start] == '\r') start++;
            if (start < all.Length && all[start] == '\n') start++;
            var end = all[start..].IndexOf("endstream"u8);
            if (end < 0) return result;
            var data = all.Slice(start, end).ToArray();
            var dictStart = text.LastIndexOf(" obj", keyword, StringComparison.Ordinal);
            var dict = dictStart < 0 ? "" : text[dictStart..keyword];
            var filters = System.Text.RegularExpressions.Regex.Match(dict, @"/Filter\s*(\[(?<f>[^\]]*)\]|(?<f>/[A-Za-z0-9]+))");
            var decoded = data;
            if (filters.Success)
                foreach (System.Text.RegularExpressions.Match f in System.Text.RegularExpressions.Regex.Matches(filters.Groups["f"].Value, @"/[A-Za-z0-9]+"))
                {
                    var next = f.Value switch
                    {
                        "/FlateDecode" or "/Fl" => Inflate(decoded),
                        "/ASCII85Decode" or "/A85" => Ascii85Decode(decoded),
                        "/ASCIIHexDecode" or "/AHx" => AsciiHexDecode(decoded),
                        "/LZWDecode" or "/LZW" => LzwDecode(decoded),
                        "/RunLengthDecode" or "/RL" => RunLengthDecode(decoded),
                        _ => null,
                    };
                    if (next is null) break;
                    decoded = next;
                }
            result.Add(decoded);
            if (Inflate(data) is { } inflated) result.Add(inflated);
        }
    }

    /// <summary>The bytes of every literal and hex string in <paramref name="bytes"/>, escapes decoded, one after another.</summary>
    private static byte[] Strings(byte[] bytes)
    {
        var output = new List<byte>();
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == '(')
            {
                var depth = 1;
                var literal = new List<byte>();
                for (i++; i < bytes.Length && depth > 0; i++)
                {
                    var c = bytes[i];
                    if (c == '\\' && i + 1 < bytes.Length)
                    {
                        literal.Add(c);
                        literal.Add(bytes[++i]);
                        continue;
                    }
                    if (c == '(') depth++;
                    else if (c == ')' && --depth == 0) break;
                    literal.Add(c);
                }
                output.AddRange(Unescaped([.. literal]));
            }
            else if (bytes[i] == '<' && i + 1 < bytes.Length && bytes[i + 1] != '<')
            {
                var close = Array.IndexOf(bytes, (byte)'>', i + 1);
                if (close < 0) break;
                if (AsciiHexDecode(bytes[(i + 1)..close]) is { } hex) output.AddRange(hex);
                i = close;
            }
            else if (bytes[i] == '<') i++; // a dictionary opens
        }
        return [.. output];
    }

    /// <summary>The marker as character codes, one encoding per /ToUnicode CMap among <paramref name="pieces"/> that maps a
    /// code to each of its characters (bfchar and bfrange entries).</summary>
    private static List<byte[]> CodesFor(string marker, List<byte[]> pieces)
    {
        var result = new List<byte[]>();
        foreach (var piece in pieces)
        {
            var text = Encoding.Latin1.GetString(piece);
            if (!text.Contains("beginbf", StringComparison.Ordinal)) continue;
            var map = new Dictionary<string, byte[]>();
            foreach (System.Text.RegularExpressions.Match block in System.Text.RegularExpressions.Regex.Matches(text, @"beginbfchar(?<b>.*?)endbfchar", System.Text.RegularExpressions.RegexOptions.Singleline))
                foreach (System.Text.RegularExpressions.Match pair in System.Text.RegularExpressions.Regex.Matches(block.Groups["b"].Value, @"<(?<src>[0-9A-Fa-f\s]*)>\s*<(?<dst>[0-9A-Fa-f\s]*)>"))
                    map.TryAdd(Utf16(pair.Groups["dst"].Value), Convert.FromHexString(Hex(pair.Groups["src"].Value)));
            foreach (System.Text.RegularExpressions.Match block in System.Text.RegularExpressions.Regex.Matches(text, @"beginbfrange(?<b>.*?)endbfrange", System.Text.RegularExpressions.RegexOptions.Singleline))
                foreach (System.Text.RegularExpressions.Match range in System.Text.RegularExpressions.Regex.Matches(block.Groups["b"].Value, @"<(?<lo>[0-9A-Fa-f\s]*)>\s*<(?<hi>[0-9A-Fa-f\s]*)>\s*(<(?<dst>[0-9A-Fa-f\s]*)>|\[(?<list>[^\]]*)\])"))
                {
                    var lo = Convert.FromHexString(Hex(range.Groups["lo"].Value));
                    var count = (int)Math.Min(ToNumber(Convert.FromHexString(Hex(range.Groups["hi"].Value))) - ToNumber(lo) + 1, 65536);
                    var list = range.Groups["list"].Success
                        ? System.Text.RegularExpressions.Regex.Matches(range.Groups["list"].Value, @"<([0-9A-Fa-f\s]*)>").Select(m => Utf16(m.Groups[1].Value)).ToList()
                        : null;
                    var first = range.Groups["dst"].Success ? Utf16(range.Groups["dst"].Value) : "";
                    for (var k = 0; k < count; k++)
                    {
                        var dst = list is not null ? k < list.Count ? list[k] : null
                            : first.Length == 0 ? null : first[..^1] + (char)(first[^1] + k);
                        if (dst is null) continue;
                        var code = (byte[])lo.Clone();
                        var carry = k;
                        for (var b = code.Length - 1; b >= 0 && carry > 0; b--)
                        {
                            var sum = code[b] + carry;
                            code[b] = (byte)sum;
                            carry = sum >> 8;
                        }
                        map.TryAdd(dst, code);
                    }
                }
            var encoded = new List<byte>();
            foreach (var c in marker)
            {
                if (!map.TryGetValue(c.ToString(), out var code)) { encoded = null; break; }
                encoded.AddRange(code);
            }
            if (encoded is { Count: > 0 }) result.Add([.. encoded]);
        }
        return result;

        static string Hex(string s)
        {
            var digits = string.Concat(s.Where(Uri.IsHexDigit));
            return digits.Length % 2 == 1 ? digits + "0" : digits;
        }
        static string Utf16(string hex) => Encoding.BigEndianUnicode.GetString(Convert.FromHexString(Hex(hex)));
        static long ToNumber(byte[] b) => b.Aggregate(0L, (n, x) => n * 256 + x);
    }

    private static byte[]? Ascii85Decode(byte[] data)
    {
        var output = new List<byte>();
        var group = new List<int>(5);
        foreach (var b in data)
        {
            if (b is 0 or 9 or 10 or 12 or 13 or 32) continue;
            if (b == '~') break;
            if (b == 'z' && group.Count == 0) { output.AddRange(new byte[4]); continue; }
            if (b is < (byte)'!' or > (byte)'u') return null;
            group.Add(b - '!');
            if (group.Count == 5) { Flush(5); group.Clear(); }
        }
        if (group.Count > 1)
        {
            var n = group.Count;
            while (group.Count < 5) group.Add(84);
            Flush(n);
        }
        return [.. output];

        void Flush(int n)
        {
            long value = 0;
            foreach (var d in group) value = value * 85 + d;
            for (var k = 0; k < n - 1; k++) output.Add((byte)(value >> (24 - 8 * k)));
        }
    }

    private static byte[]? AsciiHexDecode(byte[] data)
    {
        var digits = new StringBuilder();
        foreach (var b in data)
        {
            if (b == '>') break;
            if (Uri.IsHexDigit((char)b)) digits.Append((char)b);
            else if (b is not (0 or 9 or 10 or 12 or 13 or 32)) return null;
        }
        if (digits.Length % 2 == 1) digits.Append('0');
        return Convert.FromHexString(digits.ToString());
    }

    /// <summary>LZW as PDF writes it (ISO 32000-1 7.4.4: 9 to 12 bit codes, early change).</summary>
    private static byte[]? LzwDecode(byte[] data)
    {
        var table = new List<byte[]>();
        void Reset() { table.Clear(); for (var i = 0; i < 256; i++) table.Add([(byte)i]); table.Add([]); table.Add([]); }
        Reset();
        var output = new List<byte>();
        int bits = 0, buffer = 0, width = 9;
        byte[]? previous = null;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= width)
            {
                var code = (buffer >> (bits - width)) & ((1 << width) - 1);
                bits -= width;
                if (code == 256) { Reset(); width = 9; previous = null; continue; }
                if (code == 257) return [.. output];
                byte[] entry;
                if (code < table.Count) entry = table[code];
                else if (code == table.Count && previous is not null) entry = [.. previous, previous[0]];
                else return null;
                output.AddRange(entry);
                if (previous is not null) table.Add([.. previous, entry[0]]);
                previous = entry;
                width = table.Count + 1 >= 4096 ? 12 : table.Count + 1 >= 2048 ? 12 : table.Count + 1 >= 1024 ? 11 : table.Count + 1 >= 512 ? 10 : 9;
            }
        }
        return [.. output];
    }

    private static byte[]? RunLengthDecode(byte[] data)
    {
        var output = new List<byte>();
        for (var i = 0; i < data.Length;)
        {
            var n = data[i++];
            if (n == 128) break;
            if (n < 128)
            {
                if (i + n + 1 > data.Length) return null;
                output.AddRange(data.AsSpan(i, n + 1).ToArray());
                i += n + 1;
            }
            else
            {
                if (i >= data.Length) return null;
                output.AddRange(Enumerable.Repeat(data[i++], 257 - n));
            }
        }
        return [.. output];
    }

    /// <summary>Tests: <paramref name="data"/> as ASCII85, with its end marker.</summary>
    internal static byte[] Ascii85(byte[] data)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < data.Length; i += 4)
        {
            var n = Math.Min(4, data.Length - i);
            long value = 0;
            for (var k = 0; k < 4; k++) value = value * 256 + (k < n ? data[i + k] : 0);
            var digits = new char[5];
            for (var k = 4; k >= 0; k--) { digits[k] = (char)('!' + value % 85); value /= 85; }
            sb.Append(digits, 0, n + 1);
        }
        return Encoding.Latin1.GetBytes(sb.Append("~>").ToString());
    }

    /// <summary>Tests: <paramref name="data"/> as LZW codes, each byte a code of its own (valid, not compressed): a clear
    /// code every 250 codes keeps them 9 bits wide.</summary>
    internal static byte[] Lzw(byte[] data)
    {
        var codes = new List<int> { 256 };
        for (var i = 0; i < data.Length; i++)
        {
            if (i > 0 && i % 250 == 0) codes.Add(256);
            codes.Add(data[i]);
        }
        codes.Add(257);
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var code in codes)
        {
            buffer = (buffer << 9) | code;
            bits += 9;
            while (bits >= 8) { output.Add((byte)(buffer >> (bits - 8))); bits -= 8; buffer &= (1 << bits) - 1; }
        }
        if (bits > 0) output.Add((byte)(buffer << (8 - bits)));
        return [.. output];
    }

    /// <summary>
    /// The marker as Latin-1 or UTF-16BE (a text string's encoding, its BOM aside), written as it is, inside a literal
    /// string with any of its bytes escaped (\ddd octal, \n, \(, …), or as a hex string (either case, white space
    /// anywhere between the digits).
    /// </summary>
    private static bool Found(byte[] bytes, string marker)
    {
        var latin = Encoding.Latin1.GetBytes(marker);
        var utf16 = Encoding.BigEndianUnicode.GetBytes(marker);
        bool In(ReadOnlySpan<byte> span) => span.IndexOf(latin) >= 0 || span.IndexOf(utf16) >= 0;
        if (In(bytes) || In(Unescaped(bytes))) return true;
        var digits = bytes.Where(b => b is not (0 or 9 or 10 or 12 or 13 or 32)).Select(b => (byte)char.ToLowerInvariant((char)b)).ToArray();
        return digits.AsSpan().IndexOf(Encoding.Latin1.GetBytes(Convert.ToHexString(latin).ToLowerInvariant())) >= 0
               || digits.AsSpan().IndexOf(Encoding.Latin1.GetBytes(Convert.ToHexString(utf16).ToLowerInvariant())) >= 0;
    }

    /// <summary>The bytes with every literal-string escape decoded (wherever it stands: a search oracle, not a parser).</summary>
    private static byte[] Unescaped(byte[] bytes)
    {
        var output = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '\\' || i + 1 >= bytes.Length)
            {
                output.Add(bytes[i]);
                continue;
            }
            var c = bytes[++i];
            if (c is >= (byte)'0' and <= (byte)'7')
            {
                var value = c - '0';
                for (var n = 1; n < 3 && i + 1 < bytes.Length && bytes[i + 1] is >= (byte)'0' and <= (byte)'7'; n++) value = value * 8 + (bytes[++i] - '0');
                output.Add((byte)value);
                continue;
            }
            switch (c)
            {
                case (byte)'n': output.Add(10); break;
                case (byte)'r': output.Add(13); break;
                case (byte)'t': output.Add(9); break;
                case (byte)'b': output.Add(8); break;
                case (byte)'f': output.Add(12); break;
                case 10: break; // a line continued
                case 13: if (i + 1 < bytes.Length && bytes[i + 1] == 10) i++; break;
                default: output.Add(c); break;
            }
        }
        return output.ToArray();
    }

    private static byte[]? Inflate(byte[] data)
    {
        try
        {
            using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return null; }
    }
}
