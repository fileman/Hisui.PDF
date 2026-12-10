using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>Pages to raster images, rendered by the PDFium renderer as the document is (annotations and form fields
/// drawn, each page's crop box and rotation applied; no display colours).</summary>
public interface IPdfPageImageExporter
{
    /// <summary>Lowest and highest export resolution.</summary>
    const int MinDpi = 36, MaxDpi = 1200;

    /// <summary>Most pixels a page may have at the chosen resolution (about A4 at 600 DPI with room to spare).</summary>
    const long MaxPixels = 60_000_000;

    /// <summary>The page at <paramref name="pageIndex"/> as a PNG or JPEG file (<paramref name="jpegQuality"/> 1..100).</summary>
    /// <exception cref="PageTooLargeException">The page has more than <see cref="MaxPixels"/> pixels at that resolution.</exception>
    Task<byte[]> RenderPageAsync(byte[] pdf, int pageIndex, PageImageFormat format, int dpi, int jpegQuality = 90,
        CancellationToken ct = default);

    /// <summary>
    /// Renders the pages at <paramref name="pageIndices"/>, in that order, as PNG or JPEG files and hands each to
    /// <paramref name="write"/> (position in the list, file bytes) before rendering the next. Every page's size is checked
    /// first, once for the whole list: a page too large fails before anything is written.
    /// </summary>
    /// <exception cref="PageTooLargeException">A page has more than <see cref="MaxPixels"/> pixels at that resolution.</exception>
    Task WritePagesAsync(byte[] pdf, IReadOnlyList<int> pageIndices, PageImageFormat format, int dpi, int jpegQuality,
        Func<int, byte[], Task> write, CancellationToken ct = default);

    /// <summary>
    /// Writes the pages at <paramref name="pageIndices"/>, in that order, as one multi-page TIFF (baseline: 8-bit RGB,
    /// PackBits, resolution tags) to <paramref name="output"/> (seekable; written page by page, so only one page is in
    /// memory at a time). <paramref name="progress"/> gets the number of pages done.
    /// </summary>
    /// <exception cref="PageTooLargeException">A page has more than <see cref="MaxPixels"/> pixels at that resolution
    /// (checked for every page before anything is written).</exception>
    Task WriteTiffAsync(byte[] pdf, IReadOnlyList<int> pageIndices, int dpi, Stream output, IProgress<int>? progress = null,
        CancellationToken ct = default);
}
