namespace Hisui.Pdf.Core.Model;

/// <summary>How an image becomes a page.</summary>
public enum ImagePageSize
{
    /// <summary>The page is the image at its own resolution (96 DPI when the file gives none).</summary>
    ImageSize,

    /// <summary>An A4 page (turned to the image's orientation) with margins; the image is shrunk to fit, never enlarged.</summary>
    FitA4,
}

/// <param name="PageSize">Page sizing.</param>
/// <param name="MarginPoints">Margin on each side for <see cref="ImagePageSize.FitA4"/>, in points.</param>
public sealed record ImageImportOptions(ImagePageSize PageSize = ImagePageSize.ImageSize, double MarginPoints = 36);

/// <summary>An image file to convert: its name (for messages) and how to read it (called off the UI thread, once).</summary>
public sealed record ImageInput(string Name, Func<byte[]> Read)
{
    /// <summary>Largest image file read.</summary>
    public const long MaxFileBytes = 512L * 1024 * 1024;

    /// <summary>Reads <paramref name="path"/> when the conversion gets to it; a file over <see cref="MaxFileBytes"/> fails
    /// with <see cref="ImageImportError.FileTooLarge"/> before anything is read.</summary>
    public static ImageInput FromFile(string path) => new(Path.GetFileName(path), () =>
    {
        var length = new FileInfo(path).Length;
        if (length > MaxFileBytes)
            throw new ImageImportException(ImageImportError.FileTooLarge, Path.GetFileName(path), $"{length} bytes");
        return File.ReadAllBytes(path);
    });
}

/// <summary>The PDF made from the images and its page count (a multi-page TIFF gives a page per frame).</summary>
public sealed record ImageImportResult(byte[] Pdf, int PageCount);

public enum ImageImportError
{
    /// <summary>Not an image format that can be read (or a variant of one that can't: see the detail).</summary>
    Unsupported,
    /// <summary>The file is damaged.</summary>
    Corrupt,
    /// <summary>More pixels than can be decoded safely.</summary>
    TooManyPixels,
    /// <summary>The file is bigger than <see cref="ImageInput.MaxFileBytes"/>.</summary>
    FileTooLarge,
    /// <summary>The images together are too much for one document.</summary>
    TotalTooLarge,
    /// <summary>The images together make more pages than one conversion makes (see <see cref="ImageImportLimits.MaxPages"/>).</summary>
    TooManyPages,
    /// <summary>The images together have more pixels to decode than one conversion decodes (see
    /// <see cref="ImageImportLimits.MaxDecodedPixels"/>).</summary>
    JobTooManyPixels,
}

/// <summary>What one conversion (all its images together) may take: a file of many frames can't make it run for hours.</summary>
public static class ImageImportLimits
{
    /// <summary>Most pages made.</summary>
    public const int MaxPages = 5_000;

    /// <summary>Most pixels decoded (JPEG and CCITT images embedded as they are are not decoded and not counted).</summary>
    public const long MaxDecodedPixels = 2_000_000_000;
}

/// <summary>Where a conversion is: <paramref name="File"/> (1-based) of <paramref name="Files"/> is being read, and
/// <paramref name="Pages"/> pages are made so far. Reported after every page made.</summary>
public readonly record struct ImageImportProgress(int File, int Files, int Pages);

/// <summary>An image that could not be converted; <see cref="FileName"/> names it, <see cref="Detail"/> says what is wrong
/// (English, technical).</summary>
public sealed class ImageImportException(ImageImportError reason, string fileName, string detail, Exception? inner = null)
    : Exception($"{fileName}: {detail}", inner)
{
    public ImageImportError Reason { get; } = reason;
    public string FileName { get; } = fileName;
    public string Detail { get; } = detail;
}

/// <summary>Formats a page can be exported as.</summary>
public enum PageImageFormat { Png, Jpeg, Tiff }

/// <summary>A page export at <paramref name="Dpi"/> would need more than the exporter's pixel limit.</summary>
public sealed class PageTooLargeException(int pageIndex, int dpi, long width, long height)
    : Exception($"Page {pageIndex + 1} at {dpi} DPI would be {width}x{height} pixels, too large to export.")
{
    public int PageIndex { get; } = pageIndex;
    public int Dpi { get; } = dpi;
}

/// <summary>Options of the HTML text export: the document title, the language of the text (lang attribute) and the
/// heading of each page's section (a format with {0} for the page number).</summary>
public sealed record HtmlExportOptions(string Title, string Language = "en", string PageHeading = "Page {0}");
