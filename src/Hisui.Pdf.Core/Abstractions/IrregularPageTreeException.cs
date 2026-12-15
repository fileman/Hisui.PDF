namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Thrown when a document's page tree is irregular: the pages PDFsharp would copy or leave out are not the pages PDFium
/// shows (thumbnails, the redaction render), or the tree can't be read safely at all (a /Kids cycle). The operation is
/// refused: done on the wrong page, a page the user deleted or redacted could be saved. The app shows its own text.
/// </summary>
public sealed class IrregularPageTreeException(string detail, Exception? innerException = null)
    : Exception("The document's page structure is irregular, so this can't be done safely (" + detail + ").", innerException);
