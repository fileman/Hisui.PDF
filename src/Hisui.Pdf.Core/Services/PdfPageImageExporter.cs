using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using SkiaSharp;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// <see cref="IPdfPageImageExporter"/> on the shared <see cref="IPdfRenderer"/> (so its PDFium gate and document cache
/// apply). Pages render with <see cref="PdfRenderOptions.Default"/>: the app's display colours never reach an export.
/// Encoding runs outside the renderer's gate, on the thread pool.
/// </summary>
internal sealed class PdfPageImageExporter(IPdfRenderer renderer) : IPdfPageImageExporter
{
    public async Task<byte[]> RenderPageAsync(byte[] pdf, int pageIndex, PageImageFormat format, int dpi, int jpegQuality = 90,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        if (format == PageImageFormat.Tiff) throw new ArgumentException("A TIFF is written with WriteTiffAsync.", nameof(format));
        CheckDpi(dpi);
        await CheckSizeAsync(pdf, [pageIndex], dpi, ct).ConfigureAwait(false);
        var page = await renderer.RenderPageAsync(pdf, pageIndex, dpi, PdfRenderOptions.Default, ct).ConfigureAwait(false);
        return await Task.Run(() => Encode(page, format, Math.Clamp(jpegQuality, 1, 100)), ct).ConfigureAwait(false);
    }

    public async Task WritePagesAsync(byte[] pdf, IReadOnlyList<int> pageIndices, PageImageFormat format, int dpi, int jpegQuality,
        Func<int, byte[], Task> write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(pageIndices);
        ArgumentNullException.ThrowIfNull(write);
        if (format == PageImageFormat.Tiff) throw new ArgumentException("A TIFF is written with WriteTiffAsync.", nameof(format));
        CheckDpi(dpi);
        await CheckSizeAsync(pdf, pageIndices, dpi, ct).ConfigureAwait(false);
        var quality = Math.Clamp(jpegQuality, 1, 100);
        for (var i = 0; i < pageIndices.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await renderer.RenderPageAsync(pdf, pageIndices[i], dpi, PdfRenderOptions.Default, ct).ConfigureAwait(false);
            var bytes = await Task.Run(() => Encode(page, format, quality), ct).ConfigureAwait(false);
            await write(i, bytes).ConfigureAwait(false);
        }
    }

    public async Task WriteTiffAsync(byte[] pdf, IReadOnlyList<int> pageIndices, int dpi, Stream output, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(pageIndices);
        ArgumentNullException.ThrowIfNull(output);
        if (pageIndices.Count == 0) throw new ArgumentException("No pages.", nameof(pageIndices));
        CheckDpi(dpi);
        await CheckSizeAsync(pdf, pageIndices, dpi, ct).ConfigureAwait(false);

        var writer = new TiffWriter(output);
        for (var i = 0; i < pageIndices.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await renderer.RenderPageAsync(pdf, pageIndices[i], dpi, PdfRenderOptions.Default, ct).ConfigureAwait(false);
            await Task.Run(() => writer.AddPage(page.Width, page.Height, dpi, page.Bgra, page.Stride, ct), ct).ConfigureAwait(false);
            progress?.Report(i + 1);
        }
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void CheckDpi(int dpi)
    {
        if (dpi is < IPdfPageImageExporter.MinDpi or > IPdfPageImageExporter.MaxDpi)
            throw new ArgumentOutOfRangeException(nameof(dpi), dpi, $"Between {IPdfPageImageExporter.MinDpi} and {IPdfPageImageExporter.MaxDpi} DPI.");
    }

    /// <summary>Fails before any rendering when a page would exceed <see cref="IPdfPageImageExporter.MaxPixels"/> (the
    /// pixel size as the renderer computes it: whole points, scaled and truncated).</summary>
    private async Task CheckSizeAsync(byte[] pdf, IReadOnlyList<int> pageIndices, int dpi, CancellationToken ct)
    {
        var sizes = await renderer.GetPageSizesAsync(pdf, ct).ConfigureAwait(false);
        foreach (var index in pageIndices)
        {
            if ((uint)index >= (uint)sizes.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndices), $"Page index {index} is out of range (0..{sizes.Count - 1}).");
            var w = Pixels(sizes[index].Width, dpi);
            var h = Pixels(sizes[index].Height, dpi);
            if (w * h > IPdfPageImageExporter.MaxPixels) throw new PageTooLargeException(index, dpi, w, h);
        }
    }

    internal static long Pixels(double points, int dpi) => Math.Max(1, (long)(Math.Round(points) * dpi / 72.0));

    private static byte[] Encode(RenderedPage page, PageImageFormat format, int quality)
    {
        var info = new SKImageInfo(page.Width, page.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        unsafe
        {
            fixed (byte* pixels = page.Bgra)
            {
                using var pixmap = new SKPixmap(info, (IntPtr)pixels, page.Stride);
                using var data = format == PageImageFormat.Jpeg
                    ? pixmap.Encode(SKEncodedImageFormat.Jpeg, quality)
                    : pixmap.Encode(SKEncodedImageFormat.Png, 100);
                return data?.ToArray() ?? throw new InvalidOperationException($"The page could not be encoded as {format}.");
            }
        }
    }
}
