using System.IO.Compression;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Every content stream object editing reads (the page's, forms', glyphs', patterns', soft-mask groups', other pages'
/// in the checks) is decoded here, within a <see cref="DecodeBudget"/>: a cap on the bytes one stream may produce and on
/// the bytes all the streams of one piece of work (a page's content, the name-use walk, the checks) may produce. Both
/// count every stage of a filter chain, intermediate ones too, so a small stream expanding through chained filters
/// stops at the cap however its expansion is split between them.
/// </summary>
internal sealed partial class PdfObjectEditService
{
    /// <summary>Most filters chained on one stream.</summary>
    private const int MaxFilterChain = 8;

    /// <summary>Most a single filter decoded whole by PDFsharp (Flate with a predictor) can expand its data (Flate's worst
    /// case is about 1032×): such a stream is decoded only when even that fits the budget.</summary>
    private const long MaxFilterExpansion = 4096;

    /// <summary>Filters a content stream may use that PDFsharp decodes.</summary>
    private static readonly HashSet<string> ContentFilters = ["/FlateDecode", "/LZWDecode", "/ASCIIHexDecode", "/ASCII85Decode", "/RunLengthDecode"];

    /// <summary>What one piece of work may decode: <see cref="PerStream"/> bytes for one stream (every stage of its
    /// filters together) and <see cref="Remaining"/> for all of them. Past either, a <see cref="RefusalException"/>
    /// (<see cref="PdfObjectEditStatus.TooComplex"/>).</summary>
    private sealed class DecodeBudget(long total, long perStream)
    {
        public long Remaining { get; private set; } = total;

        public long PerStream { get; } = perStream;

        /// <summary>Flate data whose zlib header is valid is inflated without checking its checksum, as PDFsharp and
        /// PDFium read it (a wrong checksum loses nothing). Set only by <see cref="ContentDecoder"/>.</summary>
        public bool IgnoreChecksum { get; init; }

        /// <summary>Set when Flate data turned out damaged: what was read is not all PDFium shows.</summary>
        public bool Damaged { get; set; }

        public void Charge(long bytes)
        {
            Remaining -= bytes;
            if (Remaining < 0) throw new RefusalException(PdfObjectEditStatus.TooComplex, "the page's content is past the work limits");
        }
    }

    /// <summary>One stream's share of a <see cref="DecodeBudget"/>; cancellation is checked on every read.</summary>
    private sealed class StreamMeter(DecodeBudget budget, CancellationToken ct)
    {
        private long _used;

        public DecodeBudget Budget => budget;

        public void Add(long bytes)
        {
            ct.ThrowIfCancellationRequested();
            _used += bytes;
            if (_used > budget.PerStream) throw new RefusalException(PdfObjectEditStatus.TooComplex, "a content stream is past the work limits");
            budget.Charge(bytes);
        }
    }

    /// <summary>
    /// The decoder here, for the text remover (<see cref="ContentTextRemover"/>: find and replace, and object editing's text
    /// delete): a stream's decoded bytes within a budget shared by every stream it decodes, or null when they do not fit
    /// it, a filter can't be read, or Flate data is damaged (a rewrite from what was read would lose the rest). Flate's
    /// checksum is not checked, as PDFsharp and PDFium don't. Object editing's own decoding is unchanged.
    /// </summary>
    internal sealed class ContentDecoder(long total, long perStream, CancellationToken ct)
    {
        private readonly DecodeBudget _budget = new(total, perStream) { IgnoreChecksum = true };

        public byte[]? TryDecode(PdfDictionary stream)
        {
            _budget.Damaged = false;
            try
            {
                var bytes = Decoded(stream, _budget, ct);
                return _budget.Damaged ? null : bytes;
            }
            catch (RefusalException)
            {
                return null;
            }
        }
    }

    /// <summary>A stream's decoded bytes, within <paramref name="budget"/>.</summary>
    private static byte[] Decoded(PdfDictionary stream, DecodeBudget budget, CancellationToken ct)
    {
        var raw = stream.Stream?.Value ?? [];
        var filters = FiltersOf(stream);
        if (filters.Count == 0)
        {
            new StreamMeter(budget, ct).Add(raw.LongLength);
            return raw;
        }
        if (!Streamable(filters)) return DecodedByPdfSharp(stream, filters, budget, ct);
        return ReadAll(OpenChain(raw, filters, new StreamMeter(budget, ct)), raw.LongLength, Math.Min(budget.PerStream, budget.Remaining));
    }

    /// <summary>All of <paramref name="decoded"/> (disposed after), into a buffer first sized from the encoded length
    /// (filters here mostly expand) within <paramref name="limit"/>; returned without a copy when it is filled exactly.
    /// The first size is a power of two, so the buffer, doubling as it fills, reaches the per-stream limit (a power of
    /// two) exactly instead of up to twice it.</summary>
    private static byte[] ReadAll(Stream decoded, long encodedLength, long limit)
    {
        using (decoded)
        {
            var capacity = (int)Math.Clamp(1L << System.Numerics.BitOperations.Log2((ulong)Math.Max(1, Math.Min(encodedLength * 2, limit))),
                4096, Array.MaxLength);
            using var output = new MemoryStream(capacity);
            decoded.CopyTo(output, 64 * 1024);
            return output.TryGetBuffer(out var buffer) && buffer.Offset == 0 && buffer.Count == buffer.Array!.Length
                ? buffer.Array
                : output.ToArray();
        }
    }

    /// <summary>Test seam: <paramref name="raw"/> decoded through <paramref name="filters"/> (names, in decoding order)
    /// by the stages here, within <paramref name="limit"/> bytes.</summary>
    internal static byte[] DecodeForTesting(byte[] raw, IReadOnlyList<string> filters, long limit = 1L << 30,
        IReadOnlyList<PdfDictionary?>? parms = null)
    {
        var chain = filters.Select((f, i) => new Filter(f, parms?[i])).ToList();
        if (!Streamable(chain)) throw new ArgumentException("a chain not decoded here", nameof(filters));
        return ReadAll(OpenChain(raw, chain, new StreamMeter(new DecodeBudget(limit, limit), CancellationToken.None)), raw.LongLength, limit);
    }

    /// <summary>The same bytes as <see cref="Decoded"/>, to read a chunk at a time: unfiltered data and the filters
    /// decoded here are not held whole.</summary>
    private static Stream OpenDecoded(PdfDictionary stream, DecodeBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var raw = stream.Stream?.Value ?? [];
        var filters = FiltersOf(stream);
        var meter = new StreamMeter(budget, ct);
        if (filters.Count == 0) return new MeteredStream(new MemoryStream(raw, writable: false), meter);
        if (!Streamable(filters)) return new MemoryStream(DecodedByPdfSharp(stream, filters, budget, ct), writable: false);
        return OpenChain(raw, filters, meter);
    }

    /// <summary>A filter (resolved name; "?" for an entry that is not a name) and its decode parameters (null when there
    /// are none; <see cref="PdfNull"/> standing for an entry that is not a dictionary).</summary>
    private readonly record struct Filter(string Name, PdfItem? Parms);

    /// <summary>A stream's filters, in the order they are applied to decode.</summary>
    private static List<Filter> FiltersOf(PdfDictionary stream)
    {
        var names = Resolve(stream.Elements["/Filter"]) switch
        {
            null or PdfNull => [],
            PdfName n => [n.Value],
            PdfArray a => a.Elements.Select(e => (Resolve(e) as PdfName)?.Value ?? "?").ToArray(),
            _ => new[] { "?" },
        };
        var parms = Resolve(stream.Elements["/DecodeParms"]);
        var filters = new List<Filter>(names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            PdfItem? p = parms switch
            {
                null or PdfNull => null,
                // One dictionary for several filters: which one it belongs to is not certain.
                PdfDictionary d => names.Length == 1 ? d : PdfNull.Value,
                PdfArray a => i < a.Elements.Count ? Resolve(a.Elements[i]) switch { null or PdfNull => null, PdfDictionary d => d, _ => PdfNull.Value } : null,
                _ => PdfNull.Value,
            };
            filters.Add(new Filter(names[i], p));
        }
        return filters;
    }

    /// <summary>Whether every filter is one decoded here, a chunk at a time: Flate and LZW without a predictor, ASCIIHex,
    /// ASCII85 and RunLength, at most <see cref="MaxFilterChain"/> of them.</summary>
    private static bool Streamable(List<Filter> filters) =>
        filters.Count <= MaxFilterChain && filters.All(f => f.Name switch
        {
            "/FlateDecode" or "/LZWDecode" => f.Parms is null || f.Parms is PdfDictionary d && Resolve(d.Elements["/Predictor"]) is null or PdfInteger { Value: 1 },
            "/ASCIIHexDecode" or "/ASCII85Decode" or "/RunLengthDecode" => f.Parms is null or PdfDictionary,
            _ => false,
        });

    /// <summary>
    /// The decoded data, a stage per filter, each stage's output counted by <paramref name="meter"/> as it is read.
    /// Flate falls back to raw deflate when its data is not zlib from the first byte (reading its input again from the
    /// start, counted again), and damaged Flate data ends where the damage starts, as PDFium renders it.
    /// </summary>
    private static Stream OpenChain(byte[] raw, List<Filter> filters, StreamMeter meter)
    {
        Func<Stream> open = () => new MemoryStream(raw, writable: false);
        foreach (var filter in filters)
        {
            var upstream = open;
            open = filter.Name switch
            {
                "/FlateDecode" => () => new MeteredStream(new InflateStream(upstream, meter.Budget), meter),
                "/ASCIIHexDecode" => () => new MeteredStream(new AsciiHexStream(upstream()), meter),
                "/ASCII85Decode" => () => new MeteredStream(new Ascii85Stream(upstream()), meter),
                "/LZWDecode" => () => new MeteredStream(new LzwStream(upstream(), EarlyChange(filter.Parms)), meter),
                _ => () => new MeteredStream(new RunLengthStream(upstream()), meter),
            };
        }
        return open();
    }

    /// <summary>LZW's /EarlyChange as PDFium reads it: 0 when it is 0, 1 otherwise (and by default).</summary>
    private static int EarlyChange(PdfItem? parms) =>
        parms is PdfDictionary d && Resolve(d.Elements["/EarlyChange"]) is PdfInteger { Value: 0 } ? 0 : 1;

    /// <summary>
    /// A single filter not decoded here (Flate with a predictor), decoded whole by PDFsharp when even its worst expansion
    /// fits the budget; LZW with a predictor is refused. A filter PDFsharp does not decode, or a chain holding one, is refused: its data would
    /// come back as it is, and be read as operators PDFium never sees.
    /// </summary>
    private static byte[] DecodedByPdfSharp(PdfDictionary stream, List<Filter> filters, DecodeBudget budget, CancellationToken ct)
    {
        var names = string.Join(' ', filters.Select(f => f.Name));
        if (filters.Any(f => !ContentFilters.Contains(f.Name)))
            throw new RefusalException(PdfObjectEditStatus.DocumentUnreadable, $"a content stream in {names} cannot be read");
        if (filters.Count != 1)
            throw new RefusalException(PdfObjectEditStatus.TooComplex, $"a content stream in {names} cannot be decoded within the work limits");
        // PDFsharp's LZW drops a byte at each code defined by the code just read: not the bytes PDFium shows.
        if (filters[0].Name == "/LZWDecode")
            throw new RefusalException(PdfObjectEditStatus.DocumentUnreadable, "a content stream in LZW with a predictor cannot be read");
        var raw = stream.Stream?.Value ?? [];
        if (raw.LongLength * MaxFilterExpansion > Math.Min(budget.PerStream, budget.Remaining))
            throw new RefusalException(PdfObjectEditStatus.TooComplex, $"a content stream with {names} too large to decode safely");
        byte[] decoded;
        try
        {
            decoded = stream.Stream!.UnfilteredValue;
        }
        catch (Exception ex) when (IsStructureError(ex))
        {
            throw new RefusalException(PdfObjectEditStatus.DocumentUnreadable, $"a content stream cannot be decoded ({names})");
        }
        new StreamMeter(budget, ct).Add(decoded.LongLength);
        return decoded;
    }

    // ── decoding stages ──────────────────────────────────────────────────────

    /// <summary>A read-once stream over another, closing it when done.</summary>
    private abstract class ReadOnlyStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public abstract override int Read(Span<byte> buffer);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stage's output, counted by <paramref name="meter"/> as it is read.</summary>
    private sealed class MeteredStream(Stream inner, StreamMeter meter) : ReadOnlyStream
    {
        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            meter.Add(n);
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Zlib data inflated as it is read; raw deflate when it is not zlib from its first byte (the input opened
    /// again); damaged data ends where the damage starts (and <see cref="DecodeBudget.Damaged"/> is set). With
    /// <see cref="DecodeBudget.IgnoreChecksum"/>, the deflate data past a valid zlib header is read as raw deflate, so the
    /// checksum after it is not read.</summary>
    private sealed class InflateStream : ReadOnlyStream
    {
        private readonly Func<Stream> _open;
        private readonly DecodeBudget _budget;
        private Stream _inflater;
        private bool _zlib = true, _done;
        private long _produced;

        public InflateStream(Func<Stream> open, DecodeBudget budget)
        {
            (_open, _budget) = (open, budget);
            _inflater = budget.IgnoreChecksum ? PastZlibHeader(open()) : new ZLibStream(open(), CompressionMode.Decompress);
        }

        /// <summary>Raw deflate past a valid zlib header (deflate, a window PDFium accepts, no preset dictionary); raw
        /// deflate from the start without one.</summary>
        private Stream PastZlibHeader(Stream input)
        {
            var cmf = input.ReadByte();
            var flg = input.ReadByte();
            if (cmf >= 0 && flg >= 0 && (cmf & 0x0F) == 8 && cmf >> 4 <= 7 && (cmf << 8 | flg) % 31 == 0 && (flg & 0x20) == 0)
                return new DeflateStream(input, CompressionMode.Decompress);
            input.Dispose();
            _zlib = false;
            return new DeflateStream(_open(), CompressionMode.Decompress);
        }

        public override int Read(Span<byte> buffer)
        {
            while (!_done)
            {
                try
                {
                    var n = _inflater.Read(buffer);
                    if (n == 0) _done = true;
                    _produced += n;
                    return n;
                }
                catch (InvalidDataException)
                {
                    if (_zlib && _produced == 0)
                    {
                        _inflater.Dispose();
                        _inflater = new DeflateStream(_open(), CompressionMode.Decompress);
                        _zlib = false;
                        continue;
                    }
                    _budget.Damaged = true;
                    _done = true;
                }
            }
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inflater.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>A stage reading its input a byte at a time (buffered) and writing as much as the caller asks for.</summary>
    private abstract class ByteFilterStream(Stream input) : ReadOnlyStream
    {
        private readonly byte[] _in = new byte[16 * 1024];
        private int _inPos, _inLength;
        private bool _inEnded;

        /// <summary>The next input byte, or -1 at its end.</summary>
        protected int Next()
        {
            if (_inPos == _inLength)
            {
                if (_inEnded) return -1;
                _inLength = input.Read(_in, 0, _in.Length);
                _inPos = 0;
                if (_inLength == 0)
                {
                    _inEnded = true;
                    return -1;
                }
            }
            return _in[_inPos++];
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>ASCIIHexDecode as PDFium reads it: white space and other non-hex bytes skipped, '&gt;' ends the data, an
    /// odd last digit is followed by 0.</summary>
    private sealed class AsciiHexStream(Stream input) : ByteFilterStream(input)
    {
        private int _high = -1;
        private bool _done;

        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            while (n < buffer.Length && !_done)
            {
                var c = Next();
                if (c < 0 || c == '>')
                {
                    if (_high >= 0) buffer[n++] = (byte)(_high << 4);
                    _done = true;
                    break;
                }
                var v = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
                if (v < 0) continue;
                if (_high < 0) _high = v;
                else
                {
                    buffer[n++] = (byte)(_high << 4 | v);
                    _high = -1;
                }
            }
            return n;
        }
    }

    /// <summary>ASCII85Decode as PDFium reads it (A85Decode): space, tab, CR and LF skipped; 'z' is four zeros, and
    /// inside a group drops the characters of the group read so far; anything else outside '!'..'u' (the "~&gt;" end
    /// marker, NUL, form feed, damage) ends the data; a last partial group of n characters gives n - 1 bytes.</summary>
    private sealed class Ascii85Stream(Stream input) : ByteFilterStream(input)
    {
        private readonly byte[] _group = new byte[4];
        private int _groupPos, _groupLength;
        private uint _value;
        private int _count;
        private bool _done;

        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            while (n < buffer.Length)
            {
                if (_groupPos < _groupLength)
                {
                    buffer[n++] = _group[_groupPos++];
                    continue;
                }
                if (_done) break;
                var c = Next();
                if (c is ' ' or '\t' or '\r' or '\n') continue;
                if (c is >= '!' and <= 'u')
                {
                    _value = unchecked(_value * 85 + (uint)(c - '!'));
                    if (++_count == 5) Emit(4);
                }
                else if (c == 'z')
                {
                    _value = 0;
                    Emit(4);
                }
                else
                {
                    // The end: a partial group is padded with 'u'.
                    if (_count > 1)
                    {
                        var bytes = _count - 1;
                        for (; _count < 5; _count++) _value = unchecked(_value * 85 + 84);
                        Emit(bytes);
                    }
                    _done = true;
                }
            }
            return n;
        }

        private void Emit(int bytes)
        {
            for (var i = 0; i < 4; i++) _group[i] = (byte)(_value >> (24 - 8 * i));
            (_groupPos, _groupLength, _value, _count) = (0, bytes, 0, 0);
        }
    }

    /// <summary>
    /// LZWDecode, a code at a time, as PDFium reads it: 9- to 12-bit codes, most significant bit first; 256 clears the
    /// table, 257 (or the end of the data, a last partial code ignored) ends it; the code length grows one code earlier
    /// with <paramref name="earlyChange"/> 1; a full table stays as it is until cleared. A code the table does not have
    /// yet (past the one being defined, or a table code right after a clear) is damage PDFium does not read the same way
    /// everywhere: the stream is refused (<see cref="PdfObjectEditStatus.DocumentUnreadable"/>). It holds the table
    /// (4096 codes) and one code's bytes (at most 3,840), whatever the data.
    /// </summary>
    private sealed class LzwStream(Stream input, int earlyChange) : ByteFilterStream(input)
    {
        private const int Clear = 256, End = 257, First = 258, TableSize = 4096;

        private readonly ushort[] _prefix = new ushort[TableSize];
        private readonly byte[] _suffix = new byte[TableSize];

        /// <summary>The current code's bytes, last first; <see cref="_pending"/> of them still to give.</summary>
        private readonly byte[] _string = new byte[TableSize];
        private int _pending;

        private int _next = First, _codeLength = 9, _previous = -1;
        private uint _bits;
        private int _bitCount;
        private bool _done;

        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            while (n < buffer.Length)
            {
                if (_pending > 0)
                {
                    var k = Math.Min(_pending, buffer.Length - n);
                    for (var i = 0; i < k; i++) buffer[n++] = _string[--_pending];
                    continue;
                }
                if (_done) break;
                var code = NextCode();
                if (code is < 0 or End)
                {
                    _done = true;
                    break;
                }
                if (code == Clear)
                {
                    (_next, _codeLength, _previous) = (First, 9, -1);
                    continue;
                }
                Decode(code);
            }
            return n;
        }

        /// <summary>The next code, or -1 when the data ends before one is complete.</summary>
        private int NextCode()
        {
            while (_bitCount < _codeLength)
            {
                var b = Next();
                if (b < 0) return -1;
                _bits = _bits << 8 | (uint)b;
                _bitCount += 8;
            }
            _bitCount -= _codeLength;
            return (int)(_bits >> _bitCount) & ((1 << _codeLength) - 1);
        }

        private void Decode(int code)
        {
            if (_previous < 0)
            {
                if (code >= First) throw Damaged();
                _string[0] = (byte)code;
                (_pending, _previous) = (1, code);
                return;
            }
            if (code > _next) throw Damaged();
            // The code's bytes, last first; the one being defined (code == _next) is the previous code's and its first.
            var at = 0;
            if (code == _next) _string[at++] = FirstOf(_previous);
            for (var c = code == _next ? _previous : code; ; c = _prefix[c])
            {
                _string[at++] = c < Clear ? (byte)c : _suffix[c];
                if (c < Clear) break;
            }
            _pending = at;
            if (_next < TableSize)
            {
                _prefix[_next] = (ushort)_previous;
                _suffix[_next] = _string[at - 1];
                _next++;
                _codeLength = _next + earlyChange >= 2048 ? 12 : _next + earlyChange >= 1024 ? 11 : _next + earlyChange >= 512 ? 10 : 9;
            }
            _previous = code;
        }

        private byte FirstOf(int code)
        {
            while (code >= Clear) code = _prefix[code];
            return (byte)code;
        }

        private static RefusalException Damaged() =>
            new(PdfObjectEditStatus.DocumentUnreadable, "a content stream's LZW data is damaged");
    }

    /// <summary>RunLengthDecode: a length byte below 128 copies that many plus one bytes, above 128 repeats the next
    /// byte 257 minus it times, 128 (or the end of the data) ends it.</summary>
    private sealed class RunLengthStream(Stream input) : ByteFilterStream(input)
    {
        private int _copy, _repeat;
        private byte _repeated;
        private bool _done;

        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            while (n < buffer.Length)
            {
                if (_copy > 0)
                {
                    var c = Next();
                    if (c < 0)
                    {
                        (_copy, _done) = (0, true);
                        break;
                    }
                    buffer[n++] = (byte)c;
                    _copy--;
                    continue;
                }
                if (_repeat > 0)
                {
                    var k = Math.Min(_repeat, buffer.Length - n);
                    buffer.Slice(n, k).Fill(_repeated);
                    (n, _repeat) = (n + k, _repeat - k);
                    continue;
                }
                if (_done) break;
                var length = Next();
                if (length is < 0 or 128)
                {
                    _done = true;
                    break;
                }
                if (length < 128) _copy = length + 1;
                else
                {
                    var b = Next();
                    if (b < 0)
                    {
                        _done = true;
                        break;
                    }
                    (_repeat, _repeated) = (257 - length, (byte)b);
                }
            }
            return n;
        }
    }
}
