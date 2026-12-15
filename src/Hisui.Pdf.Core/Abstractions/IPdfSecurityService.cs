using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Encryption, decryption and the security state of PDF documents. Writing always uses AES-256 (security handler V5,
/// revision 6: what PDFsharp 6.2.4 offers as its strongest; it also reads RC4 40/128-bit and AES-128 files).
/// Permissions follow Adobe's standard bit flags; see <see cref="PdfEncryptionOptions"/>.
/// </summary>
public interface IPdfSecurityService
{
    /// <summary>Returns <see langword="true"/> if the PDF byte stream needs a password to open (a file encrypted with an
    /// empty open password, permissions only, opens without one and counts as not encrypted here). Also true when PDFsharp
    /// opens the file without asking but PDFium, which renders it, needs a password (files whose /Encrypt dictionary
    /// PDFsharp does not apply, as MuPDF writes them).</summary>
    bool IsEncrypted(byte[] pdf);

    /// <summary>
    /// <see cref="IsEncrypted"/> on the thread pool: the check parses the whole file, which takes seconds on a large
    /// one, so the UI must not run it on its own thread.
    /// </summary>
    Task<bool> IsEncryptedAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>
    /// Encrypts <paramref name="pdf"/> with AES-256 using the supplied options. Throws <see cref="ArgumentException"/>
    /// (a fixed message, never a password) for options <see cref="PdfEncryptionOptions.Validate"/> refuses.
    /// </summary>
    Task<byte[]> EncryptAsync(byte[] pdf, PdfEncryptionOptions options, CancellationToken ct = default);

    /// <summary>
    /// Encrypts <paramref name="pdf"/>, a PDF made from the content of a file that needed an open password, with that
    /// same open password, through <see cref="EncryptAsync"/> (AES-256) and with the permissions the file stated. The
    /// permissions password is a new random one for every call, known to nobody and never kept: never empty, never the
    /// open password, never a constant, so the permissions are not lifted by the open password. The password is used for
    /// this write only and appears in no exception message.
    /// </summary>
    Task<byte[]> EncryptWithSourcePasswordAsync(byte[] pdf, SourcePassword password, CancellationToken ct = default);

    /// <summary>
    /// Removes encryption from <paramref name="pdf"/>. Accepts either the owner or the user password.
    /// When the owner password is provided the document structure is preserved in full (PDFsharp); with only
    /// the user password PDFium writes the decrypted copy, which keeps it in full too (form fields, annotations, properties,
    /// bookmarks, attachments); only when PDFium can't, a page-import rebuild is performed (annotations and forms are
    /// stripped).
    /// A file only PDFium sees as needing a password (see <see cref="IsEncrypted"/>) is decrypted by PDFium, with either
    /// password, and keeps its structure in full. A wrong password throws <see cref="PdfSharp.Pdf.IO.PdfReaderException"/>.
    /// </summary>
    Task<byte[]> DecryptAsync(byte[] pdf, string password, CancellationToken ct = default);

    /// <summary>
    /// For a file encrypted with an empty open password (permissions only, opened without a prompt) whose encryption
    /// PDFsharp does not apply, a decrypted copy every service can read and edit; null for any other file (not encrypted,
    /// needing an open password, encrypted as PDFsharp reads it, or unreadable), to be used as it is. PDFsharp 6.2.4
    /// applies /Encrypt only as an indirect reference; other writers (MuPDF) put the dictionary in the trailer itself,
    /// and PDFsharp then reads the still-encrypted strings and streams as plain ones, so any edit writes blank pages.
    /// The copy is PDFium's (see <see cref="DecryptAsync"/>): no encryption, so none of the file's restrictions; signatures
    /// in it no longer match their bytes. The file's own state stays what <see cref="ReadSecurityInfo"/> reads from it.
    /// </summary>
    Task<byte[]?> DecryptPermissionsOnlyAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>
    /// The encryption and permission state <paramref name="pdf"/> (the bytes as on disk, still encrypted) states.
    /// <see cref="PdfSecurityInfo.RequiresOpenPassword"/> agrees with <see cref="IsEncrypted"/>. When the file needs an
    /// open password and <paramref name="password"/> is not given, only that much is known; with it, a wrong password
    /// throws as <see cref="DecryptAsync"/> does. A file that can't be read is described as not known and not encrypted.
    /// The password is used for this read only and not kept.
    /// </summary>
    PdfSecurityInfo ReadSecurityInfo(byte[] pdf, string? password = null);

    /// <summary><see cref="ReadSecurityInfo"/> on the thread pool (a full parse).</summary>
    Task<PdfSecurityInfo> ReadSecurityInfoAsync(byte[] pdf, string? password = null, CancellationToken ct = default);
}
