using System.IO.Compression;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// The catalog's /Names /EmbeddedFiles name tree: a bounded walk (each node once, at most
/// <see cref="PdfTreeWalk.MaxDepth"/> deep, at most <see cref="MaxEntries"/> entries, so a cyclic or shared /Kids tree
/// ends), rewriting it as one sorted leaf, decoding an embedded file with a size limit, and copying entries between
/// documents (page import leaves them behind).
/// </summary>
internal static class EmbeddedFileTree
{
    /// <summary>Most entries read from one tree.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>A name-tree entry: the key as written (string object), its text, the value as written (usually a
    /// reference) and the file specification it resolves to.</summary>
    public sealed record Entry(PdfItem KeyItem, string Key, PdfItem Value, PdfDictionary Spec);

    public static PdfDictionary? Root(PdfDocument doc) =>
        Resolve(doc.Internals.Catalog.Elements["/Names"]) is PdfDictionary names ? Resolve(names.Elements["/EmbeddedFiles"]) as PdfDictionary : null;

    /// <summary>The entries in tree order (depth first, /Names before /Kids). Values that are not dictionaries are skipped.</summary>
    public static List<Entry> Entries(PdfDocument doc, CancellationToken ct = default)
    {
        var result = new List<Entry>();
        if (Root(doc) is not { } root) return result;
        var visited = PdfTreeWalk.NewVisited();
        var pending = new Stack<(PdfDictionary Node, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0 && result.Count < MaxEntries)
        {
            ct.ThrowIfCancellationRequested();
            var (node, depth) = pending.Pop();
            if (depth >= PdfTreeWalk.MaxDepth || !visited.Add(node)) continue;
            if (Resolve(node.Elements["/Names"]) is PdfArray names)
                for (var i = 0; i + 1 < names.Elements.Count && result.Count < MaxEntries; i += 2)
                    if (TextOf(names.Elements[i]) is { } key && Resolve(names.Elements[i + 1]) is PdfDictionary spec)
                        result.Add(new Entry(names.Elements[i], key, names.Elements[i + 1], spec));
            if (Resolve(node.Elements["/Kids"]) is PdfArray kids)
                for (var k = kids.Elements.Count - 1; k >= 0; k--) // pushed in reverse: kids are walked in order
                    if (Resolve(kids.Elements[k]) is PdfDictionary kid && !visited.Contains(kid))
                        pending.Push((kid, depth + 1));
        }
        return result;
    }

    /// <summary>Replaces the tree with one leaf holding <paramref name="entries"/> sorted by key (as the specification
    /// orders them: by the key's bytes); removes it when there are none.</summary>
    public static void Write(PdfDocument doc, IEnumerable<(PdfItem KeyItem, string Key, PdfItem Value)> entries)
    {
        var sorted = entries.OrderBy(e => KeyBytes(e.Key), ByteComparer.Instance).ToList();
        var catalog = doc.Internals.Catalog;
        var names = Resolve(catalog.Elements["/Names"]) as PdfDictionary;
        if (sorted.Count == 0)
        {
            names?.Elements.Remove("/EmbeddedFiles");
            if (names is { Elements.Count: 0 }) catalog.Elements.Remove("/Names");
            return;
        }
        if (names is null)
        {
            names = new PdfDictionary(doc);
            catalog.Elements["/Names"] = names;
        }
        var array = new PdfArray(doc);
        foreach (var (keyItem, _, value) in sorted)
        {
            array.Elements.Add(keyItem);
            array.Elements.Add(value);
        }
        var root = new PdfDictionary(doc);
        root.Elements["/Names"] = array;
        doc.Internals.AddObject(root);
        names.Elements["/EmbeddedFiles"] = root.Reference;
    }

    /// <summary>A key or name as a PDF text string (ASCII as PDFDocEncoding, anything else as UTF-16).</summary>
    public static PdfString TextString(string text) =>
        new(text, text.All(c => c is >= ' ' and < (char)127) ? PdfStringEncoding.PDFDocEncoding : PdfStringEncoding.Unicode);

    private static byte[] KeyBytes(string key) => key.All(c => c < 128)
        ? Encoding.ASCII.GetBytes(key)
        : [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(key)];

    /// <summary><paramref name="name"/>, or "name (2).ext", "name (3).ext" … when a key is taken. With
    /// <paramref name="next"/> (kept across calls on the same <paramref name="taken"/>) each name goes on from the number
    /// it got last, so many entries of one name cost one try each rather than one per entry before them.</summary>
    public static string UniqueKey(string name, ISet<string> taken, Dictionary<string, int>? next = null)
    {
        if (taken.Add(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        for (var n = next is not null && next.TryGetValue(name, out var from) ? from : 2; ; n++)
        {
            var candidate = $"{stem} ({n}){ext}";
            if (!taken.Add(candidate)) continue;
            if (next is not null) next[name] = n + 1;
            return candidate;
        }
    }

    // ── File specifications ──────────────────────────────────────────────────

    /// <summary>The name a file specification gives the file (/UF, else /F), else <paramref name="key"/>.</summary>
    public static string FileName(PdfDictionary spec, string key) =>
        TextOf(spec.Elements["/UF"]) is { Length: > 0 } uf ? uf : TextOf(spec.Elements["/F"]) is { Length: > 0 } f ? f : key;

    /// <summary>The embedded file stream of a specification (/EF /UF, else /EF /F).</summary>
    public static PdfDictionary? FileStream(PdfDictionary spec) =>
        Resolve(spec.Elements["/EF"]) is PdfDictionary ef &&
        (Resolve(ef.Elements["/UF"]) as PdfDictionary ?? Resolve(ef.Elements["/F"]) as PdfDictionary) is { Stream: not null } file
            ? file
            : null;

    // Raw data larger than this is not handed to PDFsharp's own (whole-buffer) decoders. Only filters whose output is
    // bounded by a small multiple of their input go there (RunLength at most 64 times; the ASCII ones shrink; one Flate
    // pass with a predictor about a thousand times), so one decode stays within tens of megabytes.
    private const int MaxOtherFilterInput = 64 * 1024;

    // Flate filters chained in one stream that are decoded (streaming) one after the other.
    private const int MaxFlateChain = 4;

    /// <summary>
    /// The decoded content of <paramref name="file"/> (named <paramref name="name"/> in errors) as a stream to read once.
    /// Unfiltered data and Flate without a predictor (also chained) stream through without being held decoded: each Flate
    /// layer reads its input through a guard that checks <paramref name="ct"/> on every read and fails
    /// (<see cref="AttachmentError.TooLarge"/>) past <paramref name="maxLayerBytes"/>, so a layer that consumes input without
    /// producing any (a long run of empty blocks) still stops and can be cancelled. A single RunLength, ASCIIHex, ASCII85 or
    /// Flate-with-predictor filter goes through PDFsharp for small inputs only; anything else is refused
    /// (<see cref="AttachmentError.UnsupportedEncoding"/>). Readers must stop at their own limit for the decoded output.
    /// </summary>
    public static Stream OpenDecoded(PdfDictionary file, string name = "", long maxLayerBytes = IPdfAttachmentService.MaxFileBytes,
        CancellationToken ct = default)
    {
        var raw = file.Stream!.Value;
        var filters = Resolve(file.Elements["/Filter"]) switch
        {
            PdfName n => new List<string> { n.Value },
            PdfArray a => a.Elements.Select(Resolve).OfType<PdfName>().Select(n => n.Value).ToList(),
            _ => new List<string>(),
        };
        if (filters.Count == 0) return new MemoryStream(raw, writable: false);
        var parms = Resolve(file.Elements["/DecodeParms"]) switch
        {
            PdfDictionary d => [d],
            PdfArray a => a.Elements.Select(e => Resolve(e) as PdfDictionary).ToList(),
            _ => new List<PdfDictionary?>(),
        };
        var predictor = parms.Any(p => p is not null && Resolve(p.Elements["/Predictor"]) is PdfInteger { Value: > 1 });
        if (!predictor && filters.Count <= MaxFlateChain && filters.All(f => f is "/FlateDecode" or "/Fl"))
        {
            Stream stream = new MemoryStream(raw, writable: false);
            foreach (var _ in filters)
                stream = new ZLibStream(new GuardedStream(stream, maxLayerBytes, name, ct), CompressionMode.Decompress);
            return stream;
        }
        if (filters is not [("/FlateDecode" or "/Fl" or "/RunLengthDecode" or "/RL" or "/ASCIIHexDecode" or "/AHx" or "/ASCII85Decode" or "/A85")])
            throw new AttachmentException(AttachmentError.UnsupportedEncoding, name, 0,
                $"Embedded file encoded with {string.Join(", ", filters)} can't be decoded safely.");
        if (raw.Length > MaxOtherFilterInput)
            throw new AttachmentException(AttachmentError.UnsupportedEncoding, name, 0,
                $"Embedded file encoded with {filters[0]} is too large to decode safely.");
        return new MemoryStream(file.Stream.UnfilteredValue, writable: false);
    }

    /// <summary>A read-once stream over <paramref name="inner"/> that checks <paramref name="ct"/> on every read and fails
    /// once more than <paramref name="max"/> bytes went through.</summary>
    private sealed class GuardedStream(Stream inner, long max, string name, CancellationToken ct) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            var n = inner.Read(buffer);
            _read += n;
            if (_read > max)
                throw new AttachmentException(AttachmentError.TooLarge, name, max / (1024 * 1024),
                    $"Embedded file decodes to more than {max / (1024 * 1024)} MB.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The file's size as the document declares it (/Params /Size), else the length of its data as stored (the
    /// second value is then true). Nothing is decoded: a hostile document can't make listing its files expensive.</summary>
    public static (long? Size, bool Stored) Size(PdfDictionary file)
    {
        if (Resolve(file.Elements["/Params"]) is PdfDictionary parms && Number(parms.Elements["/Size"]) is { } size && size >= 0) return (size, false);
        return file.Stream is { } stream ? (stream.Length, true) : (null, false);
    }

    /// <summary>The modification date in /Params /ModDate.</summary>
    public static DateTimeOffset? Modified(PdfDictionary file)
    {
        if (Resolve(file.Elements["/Params"]) is not PdfDictionary parms || !parms.Elements.ContainsKey("/ModDate")) return null;
        try
        {
            var date = parms.Elements.GetDateTime("/ModDate", DateTime.MinValue);
            return date == DateTime.MinValue ? null : new DateTimeOffset(date);
        }
        catch (Exception) { return null; } // a malformed date is just not shown
    }

    // ── Copying between documents ────────────────────────────────────────────

    /// <summary>Most embedded-file data (as stored) copied into one document; past it the copy fails rather than drop files.</summary>
    public const long MaxCopyBytes = 1L << 30;

    /// <summary>
    /// Adds copies of <paramref name="entries"/> (file specification and embedded file, raw data as it is) to
    /// <paramref name="target"/>'s tree, keys made unique. Specifications without an embedded file are left out, and so
    /// is a key listed again for the same specification. Each source specification and each source stream is copied once
    /// however many keys point at it (keys sharing one stream share its copy), and the data copied may not pass
    /// <paramref name="maxBytes"/>. A specification its document lists as associated (the catalog's /AF, PDF/A-3) is
    /// listed in the target's /AF too.
    /// </summary>
    /// <exception cref="AttachmentException">The attached files together are over <paramref name="maxBytes"/>
    /// (<see cref="AttachmentError.TotalTooLarge"/>).</exception>
    public static void CopyInto(PdfDocument target, IEnumerable<Entry> entries, long maxBytes = MaxCopyBytes, CancellationToken ct = default)
    {
        var existing = Entries(target, ct);
        var taken = new HashSet<string>(existing.Select(e => e.Key), StringComparer.Ordinal);
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        var all = existing.Select(e => (e.KeyItem, e.Key, e.Value)).ToList();
        var streams = new Dictionary<PdfDictionary, PdfReference>(ReferenceEqualityComparer.Instance);
        var specs = new Dictionary<PdfDictionary, PdfReference>(ReferenceEqualityComparer.Instance);
        var keysOfSpec = new Dictionary<PdfDictionary, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var associatedBy = new Dictionary<PdfDocument, HashSet<PdfDictionary>>(ReferenceEqualityComparer.Instance);
        var associated = new List<PdfReference>();
        long copied = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (FileStream(entry.Spec) is not { } file) continue;
            if (!keysOfSpec.TryGetValue(entry.Spec, out var keys)) keysOfSpec[entry.Spec] = keys = new HashSet<string>(StringComparer.Ordinal);
            if (!keys.Add(entry.Key)) continue; // the same key for the same file again: one entry is all a reader finds
            if (!specs.TryGetValue(entry.Spec, out var specRef))
            {
                if (!streams.TryGetValue(file, out var fileRef))
                {
                    copied += file.Stream!.Length;
                    if (copied > maxBytes)
                        throw new AttachmentException(AttachmentError.TotalTooLarge, "", maxBytes / (1024 * 1024),
                            $"The attached files take more than {maxBytes / (1024 * 1024)} MB together: the document can't be built with them.");
                    var copy = new PdfDictionary(target);
                    foreach (var key in new[] { "/Type", "/Subtype", "/Filter", "/DecodeParms", "/Params" })
                        if (Copy(file.Elements[key], target, 0) is { } value) copy.Elements[key] = value;
                    copy.CreateStream(file.Stream.Value);
                    target.Internals.AddObject(copy);
                    streams[file] = fileRef = copy.Reference!;
                }

                var spec = new PdfDictionary(target);
                foreach (var key in new[] { "/Type", "/F", "/UF", "/Desc", "/AFRelationship" })
                    if (Copy(entry.Spec.Elements[key], target, 0) is { } value) spec.Elements[key] = value;
                var ef = new PdfDictionary(target);
                ef.Elements["/F"] = fileRef;
                ef.Elements["/UF"] = fileRef;
                spec.Elements["/EF"] = ef;
                target.Internals.AddObject(spec);
                specs[entry.Spec] = specRef = spec.Reference!;
                if (entry.Spec.Owner is { } owner && Associated(owner, associatedBy).Contains(entry.Spec)) associated.Add(specRef);
            }

            var name = UniqueKey(entry.Key, taken, next);
            all.Add((TextString(name), name, specRef));
        }
        if (all.Count > existing.Count) Write(target, all);
        if (associated.Count > 0)
        {
            var catalog = target.Internals.Catalog;
            if (Resolve(catalog.Elements["/AF"]) is not PdfArray af)
            {
                af = new PdfArray(target);
                catalog.Elements["/AF"] = af;
            }
            foreach (var reference in associated) af.Elements.Add(reference);
        }
    }

    /// <summary>The specifications <paramref name="doc"/>'s catalog lists in /AF (associated files).</summary>
    private static HashSet<PdfDictionary> Associated(PdfDocument doc, Dictionary<PdfDocument, HashSet<PdfDictionary>> cache)
    {
        if (cache.TryGetValue(doc, out var set)) return set;
        set = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        if (Resolve(doc.Internals.Catalog.Elements["/AF"]) is PdfArray af)
            foreach (var item in af.Elements.Take(MaxEntries))
                if (Resolve(item) is PdfDictionary spec) set.Add(spec);
        return cache[doc] = set;
    }

    /// <summary>A copy of a simple value (numbers, names, strings, booleans; dictionaries and arrays of those, two levels
    /// deep) for another document; null for anything else (streams, references to other objects).</summary>
    private static PdfItem? Copy(PdfItem? item, PdfDocument target, int depth)
    {
        switch (Resolve(item))
        {
            case PdfString or PdfName or PdfInteger or PdfReal or PdfBoolean or PdfLongInteger:
                return Resolve(item);
            case PdfStringObject s: return new PdfString(s.Value);
            case PdfNameObject n: return new PdfName(n.Value);
            case PdfIntegerObject i: return new PdfInteger(i.Value);
            case PdfRealObject r: return new PdfReal(r.Value);
            case PdfBooleanObject b: return new PdfBoolean(b.Value);
            case PdfDictionary d when d.Stream is null && depth < 2:
                var dict = new PdfDictionary(target);
                foreach (var key in d.Elements.Keys)
                    if (Copy(d.Elements[key], target, depth + 1) is { } v) dict.Elements[key] = v;
                return dict;
            case PdfArray a when depth < 2:
                var array = new PdfArray(target);
                foreach (var element in a.Elements)
                    if (Copy(element, target, depth + 1) is { } v) array.Elements.Add(v);
                return array;
            default:
                return null;
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    public static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    public static string? TextOf(PdfItem? item) => Resolve(item) switch
    {
        PdfString s => s.Value,
        PdfStringObject s => s.Value,
        _ => null,
    };

    private static long? Number(PdfItem? item) => Resolve(item) switch
    {
        PdfInteger i => i.Value,
        PdfLongInteger l => l.Value,
        PdfIntegerObject i => i.Value,
        PdfReal r when r.Value >= 0 && r.Value < long.MaxValue => (long)r.Value,
        _ => null,
    };

    private sealed class ByteComparer : IComparer<byte[]>
    {
        public static readonly ByteComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
