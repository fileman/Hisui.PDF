using System.Security.Cryptography;
using System.Text;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

internal sealed partial class PdfObjectEditService
{
    /// <summary>Scale the guard renders the edited page at (108 DPI), lowered for a page that would pass
    /// <see cref="MaxGuardPixels"/>.</summary>
    internal const double GuardPixelsPerPoint = 1.5;

    internal const long MaxGuardPixels = 6_000_000;

    /// <summary>Pixels around the old and new bounds where the renders may differ (anti-aliased edges).</summary>
    internal const int GuardMarginPixels = 2;

    /// <summary>Most outline items counted.</summary>
    private const int MaxOutlineItems = 100_000;

    /// <summary>
    /// The checks every edit passes before its bytes are returned, cheapest first: PDFium opens the result with the same
    /// pages and page sizes; the edited page lists the same objects except the edited one, which is where it was asked to
    /// be (or gone); every other page's content streams are byte-identical; the document keeps its annotations, form fields,
    /// bookmarks, attachments and descriptive metadata; the edited page renders pixel-identical outside the object's old
    /// and new bounds.
    /// </summary>
    private async Task<PdfObjectEditResult> CheckAsync(byte[] input, byte[] output, PdfObjectRef target, Inventory before,
        Expectation expectation, DocSummary summaryBefore, Dictionary<int, byte[]> digestsBefore, CancellationToken ct)
    {
        var after = ReadInventory(output, target.PageIndex, ct);
        if (after.Status != PdfObjectEditStatus.Ok)
            return Lost($"PDFium does not read the edited document ({after.Status})");
        if (after.PageSizes.Length != before.PageSizes.Length) return Lost("the page count changed");
        for (var i = 0; i < before.PageSizes.Length; i++)
            if (!SameSize(before.PageSizes[i], after.PageSizes[i])) return Lost($"page {i} changed size");

        if (InventoryChange(before, after, target.ObjectIndex, expectation) is { } change) return Altered(change);
        ct.ThrowIfCancellationRequested();

        PdfPageObject? edited = null;
        try
        {
            using var doc = OpenPdfSharp(output, PdfDocumentOpenMode.Import);
            if (doc is null) return Lost("PDFsharp does not read the edited document");
            var summaryAfter = Summarize(doc, ct);
            if (summaryAfter.Difference(summaryBefore) is { } lost) return Lost(lost);
            var digestsAfter = ContentDigests(doc, target.PageIndex, ct);
            var differing = digestsBefore.Where(p => !digestsAfter.TryGetValue(p.Key, out var other) || !p.Value.AsSpan().SequenceEqual(other))
                .Select(p => p.Key).ToList();
            if (differing.Count > 0 && DecodedContentChange(input, doc, differing, ct) is { } changed) return Altered(changed);
            if (!expectation.Removed) edited = Classify(after, doc.Pages[target.PageIndex], ct).Objects[target.ObjectIndex].Object;
        }
        catch (RefusalException ex)
        {
            return PdfObjectEditResult.Fail(ex.Status, ex.Message);
        }
        catch (Exception ex) when (IsStructureError(ex))
        {
            return Lost($"the edited document could not be checked ({ex.GetType().Name})");
        }

        var allowed = new List<PdfPageBox> { before.Objects[target.ObjectIndex].Bounds };
        if (!expectation.Removed) allowed.Add(after.Objects[target.ObjectIndex].Bounds);
        if (await PixelChangeAsync(input, output, before, allowed, target.PageIndex, ct).ConfigureAwait(false) is { } pixels)
            return Altered(pixels);

        return new PdfObjectEditResult { Status = PdfObjectEditStatus.Ok, Object = edited };

        static PdfObjectEditResult Lost(string detail) => PdfObjectEditResult.Fail(PdfObjectEditStatus.WouldLoseDocumentContent, detail);
        static PdfObjectEditResult Altered(string detail) => PdfObjectEditResult.Fail(PdfObjectEditStatus.WouldAlterOtherContent, detail);
    }

    private static bool SameSize((double W, double H) a, (double W, double H) b) =>
        Math.Abs(a.W - b.W) < 0.01 && Math.Abs(a.H - b.H) < 0.01 || double.IsNaN(a.W) && double.IsNaN(b.W);

    /// <summary>How the edited page's objects differ from what the edit should leave, or null when they don't.</summary>
    private static string? InventoryChange(Inventory before, Inventory after, int index, Expectation expectation)
    {
        // Edits are refused on such pages; an object not listed could not be compared.
        if (before.TotalObjectCount > before.Objects.Count || after.TotalObjectCount > after.Objects.Count)
            return "the page has objects that are not listed";
        var expectedTotal = before.TotalObjectCount - (expectation.Removed ? 1 : 0);
        if (after.TotalObjectCount != expectedTotal)
            return $"the page has {after.TotalObjectCount} objects instead of {expectedTotal}";
        var expected = before.Objects.ToList();
        if (expectation.Removed) expected.RemoveAt(index);
        var count = Math.Min(expected.Count, after.Objects.Count);
        for (var i = 0; i < count; i++)
        {
            var (was, now) = (expected[i], after.Objects[i]);
            if (!expectation.Removed && i == index)
            {
                if (now.Type != was.Type || !now.HasMatrix || !Close(expectation.Matrix, now.Matrix))
                    return "the edited object is not where it was asked to be";
                var (w, h) = expectation.PixelWidth > 0 ? (expectation.PixelWidth, expectation.PixelHeight) : (was.PixelWidth, was.PixelHeight);
                if (now.PixelWidth != w || now.PixelHeight != h) return "the edited image does not have the expected size";
                continue;
            }
            if (now.Type != was.Type || now.HasBounds != was.HasBounds || Key(now.Bounds) != Key(was.Bounds)
                || now.HasMatrix != was.HasMatrix || now.HasMatrix && !Close(was.Matrix, now.Matrix)
                || now.TextHash != was.TextHash || now.PixelWidth != was.PixelWidth || now.PixelHeight != was.PixelHeight
                || now.FormChildren != was.FormChildren)
                return $"object {i} of the page changed";
        }
        return null;

        static (int, int, int, int) Key(PdfPageBox b) => (Hundredths(b.Left), Hundredths(b.Bottom), Hundredths(b.Right), Hundredths(b.Top));
    }

    /// <summary>
    /// Renders the page from both documents and compares every pixel outside <paramref name="allowed"/> (page space,
    /// grown by <see cref="GuardMarginPixels"/>): they must be identical. Null when they are.
    /// </summary>
    private async Task<string?> PixelChangeAsync(byte[] input, byte[] output, Inventory page, List<PdfPageBox> allowed, int pageIndex,
        CancellationToken ct)
    {
        var scale = Math.Min(GuardPixelsPerPoint, Math.Sqrt(MaxGuardPixels / (page.Width * page.Height)));
        var a = await _renderer.RenderPageIntoAsync(input, pageIndex, scale, MaxGuardPixels * 2, null, ct).ConfigureAwait(false);
        var b = await _renderer.RenderPageIntoAsync(output, pageIndex, scale, MaxGuardPixels * 2, null, ct).ConfigureAwait(false);
        if (a.Width != b.Width || a.Height != b.Height) return "the page renders at another size";

        // Allowed rectangles in pixels, clamped to the render (an object may lie partly or wholly off the visible page).
        var rects = allowed.Select(box => box.Transformed(page.PageToDisplay)).Select(d => (
            L: Pixel(Math.Floor(d.Left / page.Width * a.Width) - GuardMarginPixels, a.Width),
            T: Pixel(Math.Floor(d.Bottom / page.Height * a.Height) - GuardMarginPixels, a.Height),
            R: Pixel(Math.Ceiling(d.Right / page.Width * a.Width) + GuardMarginPixels, a.Width),
            B: Pixel(Math.Ceiling(d.Top / page.Height * a.Height) + GuardMarginPixels, a.Height))).ToList();

        var rowBytes = a.Width * 4;
        var spans = new List<(int From, int To)>();
        for (var y = 0; y < a.Height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var rowA = a.Bgra.AsSpan(y * a.Stride, rowBytes);
            var rowB = b.Bgra.AsSpan(y * b.Stride, rowBytes);
            if (rowA.SequenceEqual(rowB)) continue;
            // Columns outside every allowed rect crossing this row must match.
            spans.Clear();
            foreach (var r in rects)
                if (y >= r.T && y < r.B && r.L < r.R) spans.Add((r.L, r.R));
            spans.Sort();
            var x = 0;
            foreach (var (from, to) in spans)
            {
                if (from > x && !rowA[(x * 4)..(from * 4)].SequenceEqual(rowB[(x * 4)..(from * 4)]))
                    return $"pixels outside the object changed (row {y})";
                x = Math.Max(x, to);
            }
            if (x < a.Width && !rowA[(x * 4)..].SequenceEqual(rowB[(x * 4)..]))
                return $"pixels outside the object changed (row {y})";
        }
        return null;

        static int Pixel(double v, int size) => double.IsNaN(v) ? 0 : (int)Math.Clamp(v, 0, size);
    }

    // ── document-level checks (PDFsharp: no content is parsed) ────────────────

    /// <summary>What an edit must keep of the whole document.</summary>
    private sealed record DocSummary(int Pages, string Annotations, string Fields, int Outlines, string Attachments, string[] Info)
    {
        public string? Difference(DocSummary before) =>
            Pages != before.Pages ? "the page count changed"
            : Annotations != before.Annotations ? "annotations changed"
            : Fields != before.Fields ? "form fields changed"
            : Outlines != before.Outlines ? "bookmarks changed"
            : Attachments != before.Attachments ? "attachments changed"
            : InfoChange(before.Info, Info) is { } info ? $"document metadata changed ({info})"
            : null;
    }

    /// <summary>The /Info entry that changed, or null. A /Creator or /CreationDate the input did not have may be filled in:
    /// PDFsharp writes one on every save, as it does for every other edit in the application.</summary>
    private static string? InfoChange(string[] before, string[] after)
    {
        for (var i = 0; i < InfoKeys.Length; i++)
        {
            if (before[i] == after[i]) continue;
            if (before[i].Length == 0 && InfoKeys[i] is "/Creator" or "/CreationDate") continue;
            return InfoKeys[i];
        }
        return null;
    }

    /// <summary>Descriptive /Info entries compared (the producer and modification date are restamped on every save).</summary>
    private static readonly string[] InfoKeys = ["/Title", "/Author", "/Subject", "/Keywords", "/Creator", "/CreationDate"];

    private static DocSummary Summarize(PdfDocument doc, CancellationToken ct)
    {
        var annotations = new StringBuilder();
        for (var i = 0; i < doc.PageCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            annotations.Append(Resolve(doc.Pages[i].Elements["/Annots"]) is PdfArray a ? a.Elements.Count : 0).Append(',');
        }
        var catalog = doc.Internals.Catalog;
        var fields = Resolve(catalog.Elements["/AcroForm"]) is PdfDictionary form && Resolve(form.Elements["/Fields"]) is PdfArray f
            ? string.Join('\n', PdfFormService.WalkFields(f, "").Select(x => x.Name).Order(StringComparer.Ordinal))
            : "";
        var attachments = string.Join('\n', EmbeddedFileTree.Entries(doc, ct).Select(e => e.Key));
        var info = InfoKeys.Select(k => doc.Info.Elements.GetString(k)).ToArray();
        return new DocSummary(doc.PageCount, annotations.ToString(), fields, CountOutlines(catalog), attachments, info);
    }

    private static int CountOutlines(PdfDictionary catalog)
    {
        if (Resolve(catalog.Elements["/Outlines"]) is not PdfDictionary root) return 0;
        var seen = PdfTreeWalk.NewVisited();
        var pending = new Stack<PdfDictionary>();
        if (Resolve(root.Elements["/First"]) is PdfDictionary first) pending.Push(first);
        var count = 0;
        while (pending.Count > 0 && count < MaxOutlineItems)
        {
            for (var item = pending.Pop(); item is not null && count < MaxOutlineItems && seen.Add(item);
                 item = Resolve(item.Elements["/Next"]) as PdfDictionary)
            {
                count++;
                if (Resolve(item.Elements["/First"]) is PdfDictionary child) pending.Push(child);
            }
        }
        return count;
    }

    /// <summary>Most content bytes decoded, all pages together, when a page's stored content differs after the edit.</summary>
    private const long MaxDecodedCheckBytes = 1L << 30;

    /// <summary>
    /// A SHA-256 of each page's content streams as stored (filter and parameters, resolved, and encoded bytes; nothing
    /// is decoded), except page <paramref name="skip"/>. A stream several pages share is hashed once.
    /// </summary>
    private static Dictionary<int, byte[]> ContentDigests(PdfDocument doc, int skip, CancellationToken ct)
    {
        var digests = new Dictionary<int, byte[]>();
        var byStream = new Dictionary<PdfDictionary, byte[]>(ReferenceEqualityComparer.Instance);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < doc.PageCount; i++)
        {
            if (i == skip) continue;
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
            foreach (var entry in ContentStreamsOf(doc.Pages[i]).Streams)
            {
                if (entry is not { } stream)
                {
                    hash.AppendData([0]);
                    continue;
                }
                if (!byStream.TryGetValue(stream, out var digest))
                {
                    ct.ThrowIfCancellationRequested();
                    using var one = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    one.AppendData(Encoding.UTF8.GetBytes(Canonical(stream.Elements["/Filter"]) + "|" + Canonical(stream.Elements["/DecodeParms"]) + "|"));
                    one.AppendData(stream.Stream!.Value ?? []);
                    byStream[stream] = digest = one.GetHashAndReset();
                }
                hash.AppendData([1]);
                hash.AppendData(digest);
            }
            digests[i] = hash.GetHashAndReset();
        }
        return digests;
    }

    /// <summary>Most items written by <see cref="Canonical"/>.</summary>
    private const int MaxCanonicalItems = 256;

    /// <summary>
    /// An entry written with references resolved (object numbers change on save; what they point at must not), so the
    /// same filters and parameters give the same text in the input and the output. An entry too large to write gives a
    /// text of its own, so the stream is compared decoded.
    /// </summary>
    private static string Canonical(PdfItem? item)
    {
        var text = new StringBuilder();
        var items = 0;
        return Write(item, 0) ? text.ToString() : "?" + Guid.NewGuid().ToString("N");

        bool Write(PdfItem? entry, int depth)
        {
            if (++items > MaxCanonicalItems || depth > 16) return false;
            switch (Resolve(entry))
            {
                case null or PdfNull:
                    text.Append("null ");
                    return true;
                case PdfArray array:
                    text.Append("[ ");
                    foreach (var e in array.Elements)
                        if (!Write(e, depth + 1)) return false;
                    text.Append("] ");
                    return true;
                case PdfDictionary dict:
                    text.Append("<< ");
                    foreach (var key in dict.Elements.Keys.Order(StringComparer.Ordinal))
                    {
                        text.Append(key).Append(' ');
                        if (!Write(dict.Elements[key], depth + 1)) return false;
                    }
                    text.Append(">> ");
                    return true;
                case var other:
                    text.Append(other.GetType().Name).Append(':').Append(other).Append(' ');
                    return true;
            }
        }
    }

    /// <summary>
    /// For pages whose stored content differs after the edit (PDFsharp may store a stream otherwise): their decoded
    /// content compared with the input's, stream by stream and chunk by chunk (each pair of streams once), within
    /// <see cref="MaxDecodedCheckBytes"/> all together and <see cref="PageContentWalker.MaxContentBytes"/> per stream.
    /// Null when it is the same; past the limits, a <see cref="RefusalException"/>.
    /// </summary>
    private static string? DecodedContentChange(byte[] input, PdfDocument output, List<int> pages, CancellationToken ct)
    {
        using var original = OpenPdfSharp(input, PdfDocumentOpenMode.Import);
        if (original is null) return "the input could not be read again";
        var budget = new DecodeBudget(MaxDecodedCheckBytes, PageContentWalker.MaxContentBytes);
        var compared = new HashSet<(PdfDictionary, PdfDictionary)>(PairComparer.Instance);
        foreach (var p in pages)
        {
            var before = ContentStreamsOf(original.Pages[p]).Streams;
            var after = ContentStreamsOf(output.Pages[p]).Streams;
            if (before.Count != after.Count) return $"the content of page {p} changed";
            for (var i = 0; i < before.Count; i++)
            {
                var (a, b) = (before[i], after[i]);
                if (a is not null && b is not null && !compared.Add((a, b))) continue;
                if (!SameDecoded(a, b, budget, ct)) return $"the content of page {p} changed";
            }
        }
        return null;
    }

    /// <summary>Whether two content streams (null: not a stream, read as empty) decode to the same bytes, read a chunk at
    /// a time from both (each counted against <paramref name="budget"/> as it is decoded).</summary>
    private static bool SameDecoded(PdfDictionary? a, PdfDictionary? b, DecodeBudget budget, CancellationToken ct)
    {
        using var x = a is null ? Stream.Null : OpenDecoded(a, budget, ct);
        using var y = b is null ? Stream.Null : OpenDecoded(b, budget, ct);
        var (bufferA, bufferB) = (new byte[64 * 1024], new byte[64 * 1024]);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = ReadFull(x, bufferA), m = ReadFull(y, bufferB);
            if (n != m || !bufferA.AsSpan(0, n).SequenceEqual(bufferB.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }

        static int ReadFull(Stream s, byte[] buffer)
        {
            var total = 0;
            int n;
            while (total < buffer.Length && (n = s.Read(buffer, total, buffer.Length - total)) > 0) total += n;
            return total;
        }
    }
}
