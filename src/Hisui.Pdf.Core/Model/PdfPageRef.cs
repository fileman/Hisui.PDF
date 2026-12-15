namespace Hisui.Pdf.Core.Model;

/// <summary>
/// A reference to a single page inside one of the source documents tracked by a
/// <see cref="PdfDocumentSession"/>. Page operations mutate these refs (order, rotation, crop, deletion)
/// without rewriting the underlying bytes until the session is materialised.
/// </summary>
public sealed class PdfPageRef
{
    public PdfPageRef(int sourceDocumentId, int sourcePageIndex, PageRotation rotation = PageRotation.None, PageBox? crop = null)
    {
        SourceDocumentId = sourceDocumentId;
        SourcePageIndex = sourcePageIndex;
        Rotation = rotation;
        Crop = crop;
    }

    /// <summary>Id of the owning source document within the session.</summary>
    public int SourceDocumentId { get; }

    /// <summary>Zero-based page index within the source document.</summary>
    public int SourcePageIndex { get; }

    /// <summary>Extra rotation applied on top of the source page's own rotation.</summary>
    public PageRotation Rotation { get; set; }

    /// <summary>
    /// Crop box in the source page's raw (unrotated) default user space, written as the page's /CropBox (clipped to its
    /// MediaBox) when the document is built; null keeps the source page's own box. Set through
    /// <see cref="PdfDocumentSession.SetCrops"/>, which records the undo step.
    /// </summary>
    public PageBox? Crop { get; internal set; }

    internal PdfPageRef Clone() => new(SourceDocumentId, SourcePageIndex, Rotation, Crop);
}
