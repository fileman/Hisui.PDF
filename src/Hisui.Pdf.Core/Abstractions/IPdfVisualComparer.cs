using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Visual comparison of two versions of a document ("Compare Files"): pages aligned by content, so an inserted or deleted
/// page does not shift every later pair; each matched pair rendered and compared pixel by pixel (with a tolerance for
/// anti-aliasing) and word by word. Read-only: neither document is changed.
/// </summary>
public interface IPdfVisualComparer
{
    /// <summary>Resolution pairs are compared at; lowered (to any fraction of a DPI) for a page whose union box would exceed
    /// <see cref="MaxPagePixels"/> or <see cref="MaxPageSide"/>, so every page with a usable size is pixel-compared.</summary>
    const int CompareDpi = 100;

    /// <summary>Most pixels one rendered page of a pair may have (two such pages are held at a time).</summary>
    const long MaxPagePixels = 6_000_000;

    /// <summary>Longest side, in pixels, of a rendered page (a very long, thin page stays a bounded strip).</summary>
    const int MaxPageSide = 16_384;

    /// <summary>Most changed areas reported per page; nearer areas are merged to stay within it.</summary>
    const int MaxRegions = 50;

    /// <summary>Most words listed per page and direction (removed / added); the counts stay exact.</summary>
    const int MaxListedWords = 200;

    /// <summary>Most differences a report shows page by page (the summary lists them all).</summary>
    const int MaxReportPages = 200;

    /// <summary>
    /// Compares <paramref name="older"/> with <paramref name="newer"/> and yields every aligned step in order: matched pairs
    /// (identical or changed), inserted and deleted pages. Every page's signature is read first (phase
    /// <see cref="VisualComparePhase.Reading"/>), then the pairs are compared one at a time (at most two page bitmaps are
    /// held); cancellation is checked between pages and inside each page's work. A page that can't be read or rendered
    /// does not end the comparison: its pair comes out <see cref="PageDiffKind.NotCompared"/>.
    /// </summary>
    IAsyncEnumerable<PageComparison> CompareAsync(byte[] older, byte[] newer, IProgress<VisualCompareProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>Page <paramref name="pageIndex"/> of size <paramref name="size"/> (as the comparison reported it) rendered
    /// for display, at <paramref name="maxDpi"/> or lower to stay within <see cref="MaxPagePixels"/>; null when the size is
    /// not usable.</summary>
    Task<RenderedPage?> RenderPageAsync(byte[] pdf, int pageIndex, PdfPageSize size, int maxDpi, CancellationToken ct = default);

    /// <summary>
    /// Writes a PDF report to <paramref name="output"/>: summary page(s) listing every difference, then, for each of the
    /// first <see cref="MaxReportPages"/> differences, a landscape page with the older and newer page images side by side
    /// and the changed areas highlighted. <paramref name="progress"/> gets the number of difference pages done.
    /// </summary>
    Task WriteReportAsync(byte[] older, byte[] newer, IReadOnlyList<PageComparison> differences, VisualCompareReportText text,
        Stream output, IProgress<int>? progress = null, CancellationToken ct = default);
}
