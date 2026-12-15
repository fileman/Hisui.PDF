using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// <see cref="IPdfVisualComparer"/> on the shared renderer and text extractor (so the PDFium gate and document cache apply).
/// <para>Alignment: every page gets a signature (size in whole points + the SHA-256 of its text with whitespace collapsed;
/// for a page without text, of a 16×16 grey thumbnail rendered at <see cref="ThumbDpi"/> DPI); equal signatures are
/// matched in order by <see cref="PageAligner.Align"/>, and the unmatched pages between matches are paired by
/// similarity (shared words, or thumbnail ink overlap) by <see cref="PageAligner.PairGap"/>.</para>
/// <para>Each matched pair is then rendered at <see cref="IPdfVisualComparer.CompareDpi"/> DPI (at any lower, fractional
/// resolution for a page too large for <see cref="IPdfVisualComparer.MaxPagePixels"/>) and compared by
/// <see cref="VisualDiff"/>; when the text differs, the words are compared too. Pages render into buffers reused page after
/// page (<see cref="RenderBuffers"/>): two page bitmaps and one thumbnail at a time, however long the documents; what is
/// kept per page is its small signature.</para>
/// <para>A page that can't be read or rendered never ends the comparison: its pair comes out
/// <see cref="PageDiffKind.NotCompared"/> with the reason, and counts as a difference.</para>
/// </summary>
internal sealed partial class PdfVisualComparer(IPdfRenderer renderer, IPdfTextExtractor text, IPdfPageBufferRenderer rasterizer)
    : IPdfVisualComparer
{
    /// <summary>Resolution of the thumbnails that stand in for the text of a page without any.</summary>
    internal const int ThumbDpi = 12;

    /// <summary>Thumbnail side in cells (16×16 grey levels).</summary>
    internal const int ThumbSide = 16;

    /// <summary>Most pixels a thumbnail render may have (a larger page gets a lower scale).</summary>
    internal const long MaxThumbPixels = 1_000_000;

    /// <summary>Largest word LCS per page (older words × newer words); past it the words are compared as bags (order ignored).</summary>
    internal const long MaxWordDiffCells = 1_000_000;

    /// <summary>Most distinct words a page contributes to the similarity of unmatched pages (bounds the memory of a stretch
    /// of pages with huge texts).</summary>
    internal const int MaxSimilarityWords = 2_000;

    /// <summary>The pixel buffers one comparison (or report) renders into, reused page after page: they grow to the largest
    /// page and are never allocated again.</summary>
    private sealed class RenderBuffers
    {
        public byte[]? Older { get; set; }
        public byte[]? Newer { get; set; }
        public byte[]? Thumb { get; set; }
    }

    /// <summary>What is kept of a page between the reading and the comparing phase.</summary>
    private sealed class PageInfo
    {
        public required PdfPageSize Size { get; init; }
        public required bool HasText { get; init; }
        public required byte[]? TextHash { get; init; }
        public required ulong Key { get; init; }

        /// <summary>The page's text could not be read (it may still render).</summary>
        public required bool TextFailed { get; init; }

        public byte[]? Thumb { get; set; }
        public bool ThumbTried { get; set; }

        /// <summary>The page could not be read at all for its signature or similarity (text or thumbnail).</summary>
        public bool Failed { get; set; }

        public HashSet<string>? Words { get; set; }
    }

    public async IAsyncEnumerable<PageComparison> CompareAsync(byte[] older, byte[] newer, IProgress<VisualCompareProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(older);
        ArgumentNullException.ThrowIfNull(newer);

        var sizesA = await renderer.GetPageSizesAsync(older, ct).ConfigureAwait(false);
        var sizesB = await renderer.GetPageSizesAsync(newer, ct).ConfigureAwait(false);
        var total = sizesA.Count + sizesB.Count;
        var buffers = new RenderBuffers();
        var infoA = await ReadPagesAsync(older, 0, sizesA, 0, total, buffers, progress, ct).ConfigureAwait(false);
        var infoB = await ReadPagesAsync(newer, 1, sizesB, sizesA.Count, total, buffers, progress, ct).ConfigureAwait(false);

        var aligned = await Task.Run(() => PageAligner.Align(infoA.Select(p => p.Key).ToList(), infoB.Select(p => p.Key).ToList(), ct), ct)
            .ConfigureAwait(false);
        var steps = await ResolveGapsAsync(aligned, older, newer, infoA, infoB, buffers, ct).ConfigureAwait(false);

        for (var k = 0; k < steps.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            var (ia, ib) = steps[k];
            var result = (ia, ib) switch
            {
                (null, { } j) => new PageComparison(null, j, PageDiffKind.Inserted) { NewerSize = infoB[j].Size },
                ({ } i, null) => new PageComparison(i, null, PageDiffKind.Deleted) { OlderSize = infoA[i].Size },
                ({ } i, { } j) => await ComparePairAsync(older, newer, i, j, infoA[i], infoB[j], buffers, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Empty alignment step."),
            };
            progress?.Report(new VisualCompareProgress(VisualComparePhase.Comparing, k + 1, steps.Count));
            yield return result;
        }
    }

    public async Task<RenderedPage?> RenderPageAsync(byte[] pdf, int pageIndex, PdfPageSize size, int maxDpi, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        var scale = ScaleFor(size.Width, size.Height, Math.Clamp(maxDpi, 1, 600), IPdfVisualComparer.MaxPagePixels);
        if (scale == 0) return null;
        return await rasterizer.RenderPageIntoAsync(pdf, pageIndex, scale, IPdfVisualComparer.MaxPagePixels, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The scale (pixels per point) at which a <paramref name="width"/> × <paramref name="height"/> point page renders at
    /// <paramref name="maxDpi"/>, or lower, so that it stays within <paramref name="maxPixels"/> and
    /// <see cref="IPdfVisualComparer.MaxPageSide"/> per side (sized as <see cref="PdfiumRenderer.PixelsAt"/> does). Any
    /// finite, non-empty page gets one; 0 for a size that is not a number or not positive.
    /// </summary>
    internal static double ScaleFor(double width, double height, double maxDpi, long maxPixels)
    {
        if (!(double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0 && maxDpi > 0 && maxPixels > 0)) return 0;
        double w = Math.Max(1, Math.Round(width)), h = Math.Max(1, Math.Round(height));
        var scale = Math.Min(maxDpi / 72, Math.Min(Math.Sqrt(maxPixels / (w * h)), IPdfVisualComparer.MaxPageSide / Math.Max(w, h)));
        // Truncation and the 1-pixel minimum per side can still overshoot by a hair: step down until it fits.
        while (scale > 0 && PdfiumRenderer.PixelsAt(width, scale) * PdfiumRenderer.PixelsAt(height, scale) > maxPixels) scale *= 0.99;
        return scale > 0 && double.IsFinite(scale) ? scale : 0;
    }

    // ── Reading ──────────────────────────────────────────────────────────────

    private async Task<PageInfo[]> ReadPagesAsync(byte[] pdf, int side, IReadOnlyList<PdfPageSize> sizes, int doneBefore, int total,
        RenderBuffers buffers, IProgress<VisualCompareProgress>? progress, CancellationToken ct)
    {
        var pages = new PageInfo[sizes.Count];
        for (var i = 0; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var textFailed = false;
            var normalized = "";
            try { normalized = Normalize(await text.ExtractTextAsync(pdf, i, ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { textFailed = true; }
            var hasText = normalized.Length > 0;

            byte[]? thumb = null;
            var failed = textFailed;
            if (!hasText)
            {
                try { thumb = await ThumbnailAsync(pdf, i, sizes[i], buffers, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { failed = true; }
            }

            var textHash = hasText ? TextHash(normalized) : null;
            // A page that could not be read signs itself with its own place, so it never matches a page by signature (it can
            // still be paired with its counterpart between two matches, and then comes out not compared).
            var key = textFailed || (failed && thumb is null) ? KeyOf(sizes[i], 3, [(byte)side, .. BitConverter.GetBytes(i)])
                : hasText ? KeyOf(sizes[i], 1, textHash!)
                : KeyOf(sizes[i], 2, thumb is null ? [] : ThumbHash(thumb));
            pages[i] = new PageInfo
            {
                Size = sizes[i], HasText = hasText, TextHash = textHash, Key = key, TextFailed = textFailed,
                Thumb = thumb, ThumbTried = !hasText, Failed = failed,
            };
            progress?.Report(new VisualCompareProgress(VisualComparePhase.Reading, doneBefore + i + 1, total));
        }
        return pages;
    }

    /// <summary>The page's text with every run of whitespace (and control characters) made one space, trimmed.</summary>
    internal static string Normalize(string pageText)
    {
        var sb = new StringBuilder(pageText.Length);
        var space = false;
        foreach (var c in pageText)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>SHA-256 of the normalised text (UTF-8): two texts that hash alike are the same text, even when crafted.</summary>
    internal static byte[] TextHash(string normalized) => SHA256.HashData(Encoding.UTF8.GetBytes(normalized));

    /// <summary>The alignment signature: the first 8 bytes of the SHA-256 of the size in whole points, the kind of content
    /// (1 text, 2 thumbnail, 3 unreadable) and its hash. Only decides which pages are matched; a matched pair is always
    /// compared in full.</summary>
    private static ulong KeyOf(PdfPageSize size, byte kind, ReadOnlySpan<byte> content)
    {
        var data = new byte[17 + content.Length];
        BinaryPrimitives.WriteInt64LittleEndian(data, (long)Math.Round(Finite(size.Width)));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), (long)Math.Round(Finite(size.Height)));
        data[16] = kind;
        content.CopyTo(data.AsSpan(17));
        return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(data));

        static double Finite(double v) => double.IsFinite(v) ? Math.Clamp(v, -1e15, 1e15) : -1;
    }

    /// <summary>16×16 grey levels (average of each cell) of the page rendered at <see cref="ThumbDpi"/> DPI or lower (within
    /// <see cref="MaxThumbPixels"/>); null when the page has no usable size.</summary>
    private async Task<byte[]?> ThumbnailAsync(byte[] pdf, int pageIndex, PdfPageSize size, RenderBuffers buffers, CancellationToken ct)
    {
        var scale = ScaleFor(size.Width, size.Height, ThumbDpi, MaxThumbPixels);
        if (scale == 0) return null;
        var page = await rasterizer.RenderPageIntoAsync(pdf, pageIndex, scale, MaxThumbPixels, buffers.Thumb, ct).ConfigureAwait(false);
        buffers.Thumb = page.Bgra;
        return Downsample(page);
    }

    internal static byte[] Downsample(RenderedPage page)
    {
        var sums = new long[ThumbSide * ThumbSide];
        var counts = new int[ThumbSide * ThumbSide];
        for (var y = 0; y < page.Height; y++)
        {
            var cy = (int)((long)y * ThumbSide / page.Height);
            for (var x = 0; x < page.Width; x++)
            {
                var i = y * page.Stride + x * 4;
                var grey = (page.Bgra[i] * 29 + page.Bgra[i + 1] * 150 + page.Bgra[i + 2] * 77) >> 8;
                var cell = cy * ThumbSide + (int)((long)x * ThumbSide / page.Width);
                sums[cell] += grey;
                counts[cell]++;
            }
        }
        var thumb = new byte[ThumbSide * ThumbSide];
        for (var k = 0; k < thumb.Length; k++) thumb[k] = counts[k] == 0 ? (byte)255 : (byte)(sums[k] / counts[k]);
        return thumb;
    }

    /// <summary>The thumbnail quantised to 16 levels, hashed: a re-encoded scan with slight noise mostly keeps it.</summary>
    private static byte[] ThumbHash(byte[] thumb)
    {
        var levels = new byte[thumb.Length];
        for (var k = 0; k < thumb.Length; k++) levels[k] = (byte)(thumb[k] >> 4);
        return SHA256.HashData(levels);
    }

    // ── Gaps ─────────────────────────────────────────────────────────────────

    /// <summary>Replaces every stretch of unmatched pages (between two matches) with its pairing by similarity.</summary>
    private async Task<List<(int? A, int? B)>> ResolveGapsAsync(List<(int? A, int? B)> aligned, byte[] older, byte[] newer,
        PageInfo[] infoA, PageInfo[] infoB, RenderBuffers buffers, CancellationToken ct)
    {
        var steps = new List<(int? A, int? B)>(aligned.Count);
        var k = 0;
        while (k < aligned.Count)
        {
            if (aligned[k] is { A: not null, B: not null })
            {
                steps.Add(aligned[k++]);
                continue;
            }
            var gapA = new List<int>();
            var gapB = new List<int>();
            for (; k < aligned.Count && aligned[k] is not { A: not null, B: not null }; k++)
            {
                if (aligned[k].A is { } a) gapA.Add(a);
                if (aligned[k].B is { } b) gapB.Add(b);
            }
            if (gapA.Count > 0 && gapB.Count > 0 && gapA.Count <= PageAligner.MaxGapForSimilarity && gapB.Count <= PageAligner.MaxGapForSimilarity)
            {
                var needThumbs = gapA.Any(i => !infoA[i].HasText) || gapB.Any(j => !infoB[j].HasText);
                foreach (var i in gapA) await PrepareAsync(older, i, infoA[i], needThumbs, buffers, ct).ConfigureAwait(false);
                foreach (var j in gapB) await PrepareAsync(newer, j, infoB[j], needThumbs, buffers, ct).ConfigureAwait(false);
            }
            steps.AddRange(await Task.Run(() => PageAligner.PairGap(gapA, gapB, (i, j) => Similarity(infoA[i], infoB[j]), ct), ct)
                .ConfigureAwait(false));
            foreach (var i in gapA) infoA[i].Words = null; // only needed for this stretch
            foreach (var j in gapB) infoB[j].Words = null;
        }
        return steps;
    }

    private async Task PrepareAsync(byte[] pdf, int pageIndex, PageInfo info, bool needThumb, RenderBuffers buffers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (info.HasText && info.Words is null && !info.Failed)
                info.Words = WordSet(Normalize(await text.ExtractTextAsync(pdf, pageIndex, ct).ConfigureAwait(false)), MaxSimilarityWords);
            if (needThumb && !info.ThumbTried)
            {
                info.ThumbTried = true;
                info.Thumb = await ThumbnailAsync(pdf, pageIndex, info.Size, buffers, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            info.Failed = true;
        }
    }

    /// <summary>The distinct words of <paramref name="normalized"/> (space-separated), the first <paramref name="cap"/> only.</summary>
    internal static HashSet<string> WordSet(string normalized, int cap)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var rest = normalized.AsSpan();
        while (rest.Length > 0 && words.Count < cap)
        {
            var end = rest.IndexOf(' ');
            var word = end < 0 ? rest : rest[..end];
            if (word.Length > 0) words.Add(word.ToString());
            rest = end < 0 ? [] : rest[(end + 1)..];
        }
        return words;
    }

    /// <summary>0..1: shared words over all words (Jaccard) when both pages have text; otherwise how much of the
    /// thumbnails' ink overlaps (two blank pages are alike, a blank and an inked one are not). A page that could not be
    /// read gets the least similarity that still pairs: paired with its counterpart when nothing fits better, so it comes
    /// out "not compared" rather than deleted and inserted.</summary>
    private static double Similarity(PageInfo a, PageInfo b)
    {
        if (a.Failed || b.Failed || a.TextFailed || b.TextFailed) return PageAligner.MinPairSimilarity;
        if (a.HasText && b.HasText && a.Words is { } wa && b.Words is { } wb)
        {
            var union = wa.Count + wb.Count;
            if (union == 0) return 1;
            var shared = wa.Count < wb.Count ? wa.Count(wb.Contains) : wb.Count(wa.Contains);
            return (double)shared / (union - shared);
        }
        if (a.Thumb is { } ta && b.Thumb is { } tb)
        {
            long overlap = 0, all = 0;
            for (var k = 0; k < ta.Length; k++)
            {
                int inkA = 255 - ta[k], inkB = 255 - tb[k];
                overlap += Math.Min(inkA, inkB);
                all += Math.Max(inkA, inkB);
            }
            return all == 0 ? 1 : (double)overlap / all;
        }
        return 0;
    }

    // ── Comparing ────────────────────────────────────────────────────────────

    private async Task<PageComparison> ComparePairAsync(byte[] older, byte[] newer, int ia, int ib, PageInfo a, PageInfo b,
        RenderBuffers buffers, CancellationToken ct)
    {
        var sizeChanged = Math.Abs(Math.Round(a.Size.Width) - Math.Round(b.Size.Width)) >= 1
                          || Math.Abs(Math.Round(a.Size.Height) - Math.Round(b.Size.Height)) >= 1;
        var pair = new PageComparison(ia, ib, PageDiffKind.NotCompared) { OlderSize = a.Size, NewerSize = b.Size, SizeChanged = sizeChanged };

        var scale = ScaleFor(Math.Max(a.Size.Width, b.Size.Width), Math.Max(a.Size.Height, b.Size.Height),
            IPdfVisualComparer.CompareDpi, IPdfVisualComparer.MaxPagePixels);
        if (scale == 0) return pair with { Reason = NotComparedReason.InvalidSize };

        IReadOnlyList<DiffRegion> regions;
        double ratio;
        try
        {
            var ra = await rasterizer.RenderPageIntoAsync(older, ia, scale, IPdfVisualComparer.MaxPagePixels, buffers.Older, ct).ConfigureAwait(false);
            buffers.Older = ra.Bgra;
            var rb = await rasterizer.RenderPageIntoAsync(newer, ib, scale, IPdfVisualComparer.MaxPagePixels, buffers.Newer, ct).ConfigureAwait(false);
            buffers.Newer = rb.Bgra;
            (regions, ratio) = await Task.Run(() => VisualDiff.Compare(ra, rb, scale, IPdfVisualComparer.MaxRegions, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return pair with { Reason = NotComparedReason.RenderFailed };
        }

        PageTextDiff? textDiff = null;
        var textUnreadable = a.TextFailed || b.TextFailed;
        if (!textUnreadable)
        {
            // Order-only text changes may be ignored only where pixels could have shown any change: none found, at full resolution.
            var looksIdentical = regions.Count == 0 && !PageComparison.IsReduced(scale * 72);
            try { textDiff = await TextDiffAsync(older, newer, ia, ib, a, b, looksIdentical, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { textUnreadable = true; }
        }

        var changed = regions.Count > 0 || sizeChanged || textDiff is not null;
        return pair with
        {
            // Unreadable text on a pair that otherwise looks the same: not "identical", since its text was not compared.
            Kind = changed ? PageDiffKind.Changed : textUnreadable ? PageDiffKind.NotCompared : PageDiffKind.Identical,
            Reason = textUnreadable ? NotComparedReason.TextUnreadable : null,
            Regions = regions,
            ChangedAreaRatio = ratio,
            ComparedDpi = scale * 72,
            Text = textDiff,
        };
    }

    /// <summary>
    /// The text changes of a pair, or null when its text is the same.
    /// <para>INVARIANT: once the two pages' text hashes differ, null (so an Identical pair) comes from ONE path only: the
    /// pair is pixel-identical at full resolution (<paramref name="looksIdentical"/>), AND every word keeps its text and
    /// its place with no place holding two different texts (<see cref="SamePlacedWords"/>), AND the pages carry the same
    /// characters (<see cref="SameCharacters"/>: nothing outside the words changed). That is another producer's content
    /// order, nothing more. Every other outcome (word cap exceeded, reduced scale, words moved or stacked, only order or
    /// hidden characters changed) is a text change, with counts 0/0 when no word was added or removed; a page whose text
    /// can't be read comes out not compared (<see cref="ComparePairAsync"/>). Never add another null return below the hash
    /// check.</para>
    /// </summary>
    private async Task<PageTextDiff?> TextDiffAsync(byte[] older, byte[] newer, int ia, int ib, PageInfo a, PageInfo b, bool looksIdentical,
        CancellationToken ct)
    {
        if (a.HasText != b.HasText) return new PageTextDiff([], [], 0, 0, a.HasText ? TextLayerState.OnlyOlder : TextLayerState.OnlyNewer);
        if (!a.HasText || a.TextHash!.AsSpan().SequenceEqual(b.TextHash)) return null;

        var wordsA = await text.ExtractWordsAsync(older, ia, ct).ConfigureAwait(false);
        var wordsB = await text.ExtractWordsAsync(newer, ib, ct).ConfigureAwait(false);
        if (looksIdentical && SamePlacedWords(wordsA, a.Size, wordsB, b.Size))
        {
            var textA = Normalize(await text.ExtractTextAsync(older, ia, ct).ConfigureAwait(false));
            var textB = Normalize(await text.ExtractTextAsync(newer, ib, ct).ConfigureAwait(false));
            if (SameCharacters(textA, textB)) return null; // the one Identical path (see the invariant)
        }
        // A change, whatever the word diff finds: over the cap (bags) or with every word in place, it may list none.
        return await Task.Run(() => WordDiff(wordsA, wordsB, ct), ct).ConfigureAwait(false);
    }

    /// <summary>The same words at the same places (bounding box in whole points), as many times each, in any order, and
    /// no place holding two different words on either page (stacked words could trade their order unseen).</summary>
    internal static bool SamePlacedWords(IReadOnlyList<TextWord> a, PdfPageSize sizeA, IReadOnlyList<TextWord> b, PdfPageSize sizeB)
    {
        if (a.Count != b.Count) return false;
        var bag = new Dictionary<(string, long, long, long, long), int>();
        var placesA = new Dictionary<(long, long, long, long), string>();
        foreach (var w in a)
        {
            var key = Placed(w, sizeA);
            if (!OnePlaceOneText(placesA, key)) return false;
            bag[key] = bag.GetValueOrDefault(key) + 1;
        }
        var placesB = new Dictionary<(long, long, long, long), string>();
        foreach (var w in b)
        {
            var key = Placed(w, sizeB);
            if (!OnePlaceOneText(placesB, key)) return false;
            if (!bag.TryGetValue(key, out var n) || n == 0) return false;
            bag[key] = n - 1;
        }
        return true;

        static bool OnePlaceOneText(Dictionary<(long, long, long, long), string> places, (string Text, long, long, long, long) key)
        {
            var place = (key.Item2, key.Item3, key.Item4, key.Item5);
            if (places.TryGetValue(place, out var other)) return string.Equals(other, key.Text, StringComparison.Ordinal);
            places[place] = key.Text;
            return true;
        }

        // Normalised box back to points, rounded: the same place survives float noise, a swapped word does not.
        static (string Text, long, long, long, long) Placed(TextWord w, PdfPageSize size) => (w.Text,
            Points(w.BoundingBox.Left * size.Width), Points(w.BoundingBox.Top * size.Height),
            Points(w.BoundingBox.Right * size.Width), Points(w.BoundingBox.Bottom * size.Height));

        static long Points(double v) => double.IsFinite(v) ? (long)Math.Round(Math.Clamp(v, -1e15, 1e15)) : long.MinValue;
    }

    /// <summary>The same characters, as many times each, spaces aside (covers what the words leave out, such as a glyph
    /// PDFium can't place).</summary>
    internal static bool SameCharacters(string a, string b)
    {
        var counts = new Dictionary<char, int>();
        foreach (var c in a) if (c != ' ') counts[c] = counts.GetValueOrDefault(c) + 1;
        foreach (var c in b)
        {
            if (c == ' ') continue;
            if (!counts.TryGetValue(c, out var n) || n == 0) return false;
            counts[c] = n - 1;
        }
        return counts.Values.All(n => n == 0);
    }

    /// <summary>Removed and added words in reading order (LCS); as bags (order ignored) past <see cref="MaxWordDiffCells"/>.</summary>
    internal static PageTextDiff WordDiff(IReadOnlyList<TextWord> a, IReadOnlyList<TextWord> b, CancellationToken ct = default)
    {
        var removed = new List<string>();
        var added = new List<string>();
        int removedCount = 0, addedCount = 0;
        void Remove(string w) { removedCount++; if (removed.Count < IPdfVisualComparer.MaxListedWords) removed.Add(w); }
        void Add(string w) { addedCount++; if (added.Count < IPdfVisualComparer.MaxListedWords) added.Add(w); }

        if ((long)a.Count * b.Count <= MaxWordDiffCells)
        {
            foreach (var (kind, fromA, fromB) in PdfCompareService.Diff(a, b))
            {
                ct.ThrowIfCancellationRequested();
                if (kind == '-') foreach (var w in fromA) Remove(w.Text);
                else foreach (var w in fromB) Add(w.Text);
            }
        }
        else
        {
            var bag = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var w in b) bag[w.Text] = bag.GetValueOrDefault(w.Text) + 1;
            foreach (var w in a)
            {
                if (bag.TryGetValue(w.Text, out var n) && n > 0) bag[w.Text] = n - 1;
                else Remove(w.Text);
            }
            ct.ThrowIfCancellationRequested();
            var left = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var w in a) left[w.Text] = left.GetValueOrDefault(w.Text) + 1;
            foreach (var w in b)
            {
                if (left.TryGetValue(w.Text, out var n) && n > 0) left[w.Text] = n - 1;
                else Add(w.Text);
            }
        }
        return new PageTextDiff(removed, added, removedCount, addedCount, TextLayerState.Both);
    }
}
