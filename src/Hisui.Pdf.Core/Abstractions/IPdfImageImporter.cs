using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>Images to PDF pages.</summary>
public interface IPdfImageImporter
{
    /// <summary>
    /// A PDF with a page per image, in order: every frame of a multi-page TIFF, the first frame of an animated GIF or WebP.
    /// JPEG files are embedded as they are (no recompression); the EXIF orientation is honoured. Each image is read and
    /// decoded off the calling thread, one at a time; <paramref name="progress"/> hears of every page made (a multi-page TIFF
    /// reports each frame). One conversion is limited by <see cref="ImageImportLimits"/>.
    /// </summary>
    /// <exception cref="ImageImportException">An image could not be read or is too large; nothing is produced.</exception>
    Task<ImageImportResult> CreatePdfAsync(IReadOnlyList<ImageInput> images, ImageImportOptions options,
        IProgress<ImageImportProgress>? progress = null, CancellationToken ct = default);
}
