using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>Certificate-based (PAdES) digital signatures: sign, and verify the signatures in a document.</summary>
public interface IPdfSignatureService
{
    /// <summary>Signs the document and returns the signed file. Appended as an incremental update: signatures already present stay valid.</summary>
    Task<byte[]> SignAsync(byte[] pdf, SignRequest request, CancellationToken ct = default);

    /// <summary>Names of the signature fields still waiting for a signature.</summary>
    Task<IReadOnlyList<string>> ListEmptySignatureFieldsAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>Checks every filled signature field: integrity, coverage, certificate trust, time-stamp.
    /// <paramref name="signedFile"/>: the encrypted file <paramref name="pdf"/> is a decrypted copy of (signatures cover
    /// the file as on disk; a decrypted copy has other byte offsets). The fields and signature dictionaries are then read
    /// from <paramref name="pdf"/> (strings decrypted), the signed byte ranges and the signature itself (/Contents, never
    /// encrypted) from <paramref name="signedFile"/>. Throws <see cref="InvalidDataException"/> when
    /// <paramref name="signedFile"/> holds signatures the copy no longer has (a rebuild that dropped its form).</summary>
    Task<IReadOnlyList<SignatureInfo>> VerifyAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null);

    /// <summary>
    /// Count, first signer and overall state of the filled signature fields (the checks of <see cref="VerifyAsync"/>),
    /// or null when the document has none. Cheap for unsigned files (no parse). Never contacts a server: certificate
    /// issuers missing from the document are not downloaded. Throws when the file cannot be read.
    /// <paramref name="signedFile"/>: as in <see cref="VerifyAsync"/>.
    /// </summary>
    Task<SignatureSummary?> SummarizeAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null);
}
