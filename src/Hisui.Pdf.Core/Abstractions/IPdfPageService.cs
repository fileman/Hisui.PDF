using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Structural page operations over PDF byte buffers, built on PDFsharp page import/export.
/// </summary>
public interface IPdfPageService
{
    /// <summary>Number of pages in a document (cheap, structure-only).</summary>
    Task<int> GetPageCountAsync(byte[] pdf, CancellationToken cancellationToken = default);

    /// <summary>Concatenates several documents into one, preserving page order.</summary>
    Task<byte[]> MergeAsync(IReadOnlyList<byte[]> documents, CancellationToken cancellationToken = default);

    /// <summary>Produces a new document containing only the given zero-based pages, in the order given.
    /// <paramref name="report"/>: told when a kept page had to be copied with content of the pages left out that could
    /// not be checked.</summary>
    Task<byte[]> ExtractPagesAsync(byte[] pdf, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>Splits a document into chunks of at most <paramref name="pagesPerChunk"/> pages each.
    /// <paramref name="report"/>: as for <see cref="ExtractPagesAsync"/>, over every chunk.</summary>
    Task<IReadOnlyList<byte[]>> SplitEveryAsync(byte[] pdf, int pagesPerChunk, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>Splits a document into one file per entry of <paramref name="parts"/> (see <see cref="SplitPlan"/>), in
    /// that order; the entries may overlap or repeat. <paramref name="report"/>: as for <see cref="ExtractPagesAsync"/>,
    /// over every part.</summary>
    Task<IReadOnlyList<byte[]>> SplitRangesAsync(byte[] pdf, IReadOnlyList<PageSpan> parts, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>Splits a document into files of consecutive pages, each holding as many pages as fit in
    /// <paramref name="maxBytes"/> (the size of the file as this service writes it; pages are added while the file
    /// stays within the limit). A page that alone is larger than the limit gets a file of its own, over the limit.
    /// <paramref name="report"/>: as for <see cref="ExtractPagesAsync"/>, over every file made.</summary>
    Task<IReadOnlyList<SplitChunk>> SplitByMaxSizeAsync(byte[] pdf, long maxBytes, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>Materialises a <see cref="PdfDocumentSession"/> back into a single PDF, with each page's crop written as
    /// its /CropBox and the session's page labels as the catalog's /PageLabels. When the session is one source as
    /// is (<see cref="PdfDocumentSession.UnchangedSingleSource"/>), returns that source's bytes unchanged (same array),
    /// so the digital signatures in it stay valid. <paramref name="report"/>: as for <see cref="ExtractPagesAsync"/>, when
    /// pages of a source are left out (deleted).</summary>
    Task<byte[]> BuildFromSessionAsync(PdfDocumentSession session, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>The document as the preview shows it: <see cref="BuildFromSessionAsync"/> without the session's crops
    /// (the preview shows each page whole, with its crop only shaded), so positions measured on it (search hits, OCR
    /// and capture regions, comparison and redaction marks) line up with the preview. Each page keeps its source's own
    /// box. Not for saving.</summary>
    Task<byte[]> BuildUncroppedAsync(PdfDocumentSession session, CancellationToken cancellationToken = default);

    /// <summary>A stand-alone document of the session pages at <paramref name="pageIndices"/> (in that order) as the
    /// preview shows them: rotation applied, annotations and form widgets kept (form fields renamed to names unused in
    /// the session; widgets on other pages dropped), crop, page labels and outline left out. The independent copy behind
    /// a duplicated page. <paramref name="report"/>: as for <see cref="ExtractPagesAsync"/>, for the session's pages not
    /// copied; <see cref="LeftOutContentReport.OutputPagesKeptWhole"/> are then the copies (indices into the result) that
    /// may carry content of those.</summary>
    Task<byte[]> BuildPagesAsync(PdfDocumentSession session, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null);

    /// <summary>Number of pages and the page labels of the catalog's /PageLabels (normalized for that count; empty when
    /// there are none or they are plain numbers), read in one parse.</summary>
    Task<(int PageCount, IReadOnlyList<PageLabelRange> Labels)> ReadPageCountAndLabelsAsync(byte[] pdf, CancellationToken cancellationToken = default);

    /// <summary>Each page's MediaBox, visible box (CropBox clipped to the MediaBox) and /Rotate, inherited values included.</summary>
    Task<IReadOnlyList<SourcePageGeometry>> GetPageGeometryAsync(byte[] pdf, CancellationToken cancellationToken = default);

    /// <summary>A one-page document holding a blank page of <paramref name="width"/> × <paramref name="height"/> points.</summary>
    Task<byte[]> CreateBlankPageAsync(double width, double height, CancellationToken cancellationToken = default);
}
