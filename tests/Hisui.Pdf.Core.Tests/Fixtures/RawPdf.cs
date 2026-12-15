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
    /// or, with <paramref name="decompress"/>, inside any stream that inflates (Flate: content, object streams).
    /// </summary>
    public static bool Contains(byte[] pdf, string marker, bool decompress = true)
    {
        if (Found(pdf, marker)) return true;
        if (!decompress) return false;
        ReadOnlySpan<byte> all = pdf;
        var from = 0;
        while (true)
        {
            var at = all[from..].IndexOf("stream"u8);
            if (at < 0) return false;
            var start = from + at + 6;
            from = start;
            if (start >= all.Length) return false;
            if (all[start] == '\r') start++;
            if (start < all.Length && all[start] == '\n') start++;
            var end = all[start..].IndexOf("endstream"u8);
            if (end < 0) return false;
            if (Inflate(all.Slice(start, end).ToArray()) is { } inflated && Found(inflated, marker)) return true;
        }
    }

    private static bool Found(byte[] bytes, string marker)
    {
        ReadOnlySpan<byte> span = bytes;
        var hex = Convert.ToHexString(Encoding.Latin1.GetBytes(marker));
        return span.IndexOf(Encoding.Latin1.GetBytes(marker)) >= 0
               || span.IndexOf(Encoding.Latin1.GetBytes(hex)) >= 0
               || span.IndexOf(Encoding.Latin1.GetBytes(hex.ToLowerInvariant())) >= 0
               || span.IndexOf(Encoding.BigEndianUnicode.GetBytes(marker)) >= 0;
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
