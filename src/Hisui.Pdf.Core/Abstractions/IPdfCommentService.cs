using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Real (non burnt-in) PDF markup annotations — comments other viewers list, edit and reply to. Comments are addressed
/// by page and /Annots index, valid until the document changes.
/// </summary>
public interface IPdfCommentService
{
    /// <summary>Every markup annotation of the document (sticky notes, highlights, shapes, ink, stamps…), replies included.</summary>
    Task<IReadOnlyList<PdfComment>> ReadCommentsAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>Adds a sticky-note comment (normalised, rendered orientation). An empty <paramref name="at"/> is the icon's
    /// top-left corner; one with a size is a line of text the comment is on: the icon goes just after it (before it when
    /// the page has no room there), centred on it, so it does not cover the text.</summary>
    Task<byte[]> AddCommentAsync(byte[] pdf, int pageIndex, PdfRect at, string text, string author, CancellationToken ct = default);

    /// <summary>Replies to a comment (a note linked to it with /IRT).</summary>
    Task<byte[]> ReplyAsync(byte[] pdf, int pageIndex, int annotIndex, string text, string author, CancellationToken ct = default);

    /// <summary>Changes a comment's text.</summary>
    Task<byte[]> SetTextAsync(byte[] pdf, int pageIndex, int annotIndex, string text, CancellationToken ct = default);

    /// <summary>Moves a comment by a normalised offset (its geometry — quads, vertices, ink — moves with it).</summary>
    Task<byte[]> MoveAsync(byte[] pdf, int pageIndex, int annotIndex, double dx, double dy, CancellationToken ct = default);

    /// <summary>Deletes a comment with its popup and its replies.</summary>
    Task<byte[]> DeleteAsync(byte[] pdf, int pageIndex, int annotIndex, CancellationToken ct = default);
}
