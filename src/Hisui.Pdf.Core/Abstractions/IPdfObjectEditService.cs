using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Edits objects already on a page ("Edit PDF" for objects): lists a page's objects with their bounds, moves and resizes
/// image and form XObjects, deletes them (and text runs), and replaces an image's pixels. An XObject edit changes only the
/// operator that draws the object in the page's content stream (every other byte of every stream stays as it was); a text
/// deletion takes the run's glyphs out and writes the page's content again as one stream (other operators re-serialised,
/// not byte for byte). Each edit returns new document bytes, or a typed refusal and no bytes; the input array is never
/// changed.
/// <para>
/// Every edit is checked before it is returned: the edited page rendered before and after must be pixel-identical outside
/// the object's old and new bounds, the page's other objects must be listed unchanged, every other page's content streams
/// must be byte-identical, and the document must keep its pages and page sizes, annotations, form fields, bookmarks,
/// attachments and descriptive metadata. The file is rewritten as every other edit in the application rewrites it
/// (PDFsharp: no incremental history, a fresh XMP packet from /Info, this application as producer), so signatures stop
/// verifying (<see cref="PdfObjectEditResult.InvalidatesSignatures"/>).
/// </para>
/// <para>
/// Objects are addressed by page, index and the fingerprint they were listed with (<see cref="PdfObjectRef"/>); an edit
/// whose fingerprint no longer matches is refused. Encrypted input is refused: pass the session's decrypted bytes.
/// </para>
/// </summary>
public interface IPdfObjectEditService
{
    /// <summary>Most pixels a replacement image may have (as its header tells, and decoded).</summary>
    const long MaxReplacementPixels = 40_000_000;

    /// <summary>The page's objects (at most <see cref="PdfPageObjects.MaxListedObjects"/>), with the edits each accepts.</summary>
    Task<PdfPageObjects> ListObjectsAsync(byte[] pdf, int pageIndex, CancellationToken ct = default);

    /// <summary>
    /// Moves, resizes (or turns) an image or form XObject so that its matrix in page space becomes
    /// <paramref name="matrix"/> (see <see cref="PdfPageObjects.MatrixForBounds"/> to get it from new on-screen bounds).
    /// The clip and soft mask in force where it is drawn stay where they are (<see cref="PdfPageObject.IsClipped"/>,
    /// <see cref="PdfPageObject.HasSoftMask"/>): outside them the object shows partly or not at all. The object must stay
    /// at least partly on the visible page (the crop box).
    /// </summary>
    Task<PdfObjectEditResult> SetMatrixAsync(byte[] pdf, PdfObjectRef target, PdfMatrix matrix, CancellationToken ct = default);

    /// <summary>
    /// Deletes an image or form XObject's drawing operator (and its resource name from this page's own copy of its
    /// resources, when nothing else that can look the name up in the page's resources is proven to use it), or a text
    /// run's glyphs. This is not redaction: <see cref="PdfObjectEditResult.MayRetainRemovedData"/> tells when the removed
    /// data may still be in the file.
    /// </summary>
    Task<PdfObjectEditResult> DeleteAsync(byte[] pdf, PdfObjectRef target, CancellationToken ct = default);

    /// <summary>
    /// Draws <paramref name="encodedImage"/> (PNG or JPEG) where an image XObject was drawn, with the same placement (the
    /// new image fills the old one's box; its EXIF orientation is honoured). The new image is a new XObject used by this
    /// one drawing only: other pages and other drawings of the old image are untouched. A PNG's transparency becomes a
    /// soft mask; the old image's own masks, decode array and colour space are not carried over. A JPEG is decoded and
    /// stored as pixels (Flate) like a PNG, so nothing of its file but its pixels goes into the PDF (no EXIF or GPS
    /// position, XMP, IPTC, ICC profile, comment, or data after the image such as a motion-photo video). The old image
    /// leaves this page's resources as a deletion does.
    /// </summary>
    Task<PdfObjectEditResult> ReplaceImageAsync(byte[] pdf, PdfObjectRef target, byte[] encodedImage, CancellationToken ct = default);
}
