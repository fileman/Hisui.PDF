using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>Certificate-based (PAdES) digital signatures: sign, and verify the signatures in a document.</summary>
public interface IPdfSignatureService
{
    /// <summary>Signs (or, with <see cref="SignRequest.Certify"/>, certifies) the document and returns the signed file.
    /// Appended as an incremental update: signatures already present stay valid.</summary>
    /// <exception cref="SigningRefusedException">The reason <see cref="CheckSigningAsync"/> reports (an encrypted or
    /// damaged file that cannot be extended as is: <see cref="SigningRefusal.UnsupportedFile"/>).</exception>
    Task<byte[]> SignAsync(byte[] pdf, SignRequest request, CancellationToken ct = default);

    /// <summary>Why <see cref="SignAsync"/> would refuse an approval signature (<paramref name="certify"/> false) or a
    /// certification (true) on this document; null when it would go ahead. Never throws for a malformed file: what
    /// cannot be read is refused as <see cref="SigningRefusal.UnsupportedFile"/> where signing would need it.
    /// <see cref="SigningRefusal.CertificationNotVerifiable"/> is reported only when signing with
    /// <see cref="SignRequest.RemoveUnconfirmedCertification"/> would go ahead: ask the user before setting it.</summary>
    Task<SigningRefusal?> CheckSigningAsync(byte[] pdf, bool certify, CancellationToken ct = default);

    /// <summary>Names of the signature fields still waiting for a signature.</summary>
    Task<IReadOnlyList<string>> ListEmptySignatureFieldsAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>Checks every filled signature field: integrity, coverage, certificate trust, time-stamp, and for the
    /// certifying signature the level and whether anything was appended after it (<see cref="CertificationChanges"/>).
    /// <paramref name="signedFile"/>: the encrypted file <paramref name="pdf"/> is a decrypted copy of (signatures cover
    /// the file as on disk; a decrypted copy has other byte offsets). The fields and signature dictionaries are then read
    /// from <paramref name="pdf"/> (strings decrypted), the signed byte ranges and the signature itself (/Contents, never
    /// encrypted) from <paramref name="signedFile"/>. A signature dictionary of the copy cannot be tied to its place in
    /// that file, so in this mode no certification is reported, and what a dictionary declares (reason, location, time)
    /// is shown only for an intact signature over the whole file; otherwise only the signature's own data (certificate,
    /// time-stamp) and integrity. Throws
    /// <see cref="InvalidDataException"/> when <paramref name="signedFile"/> holds signatures the copy no longer has (a
    /// rebuild that dropped its form). <paramref name="longTermValidation"/> false: the long-term validation material is
    /// not looked at (<see cref="SignatureInfo.LtvMaterial"/> stays <see cref="LtvMaterial.NotChecked"/>), for a caller
    /// that reads only the other checks.</summary>
    Task<IReadOnlyList<SignatureInfo>> VerifyAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null,
        bool longTermValidation = true);

    /// <summary>
    /// Count, first signer and overall state of the filled signature fields (the checks of <see cref="VerifyAsync"/>),
    /// or null when the document has none. Cheap for unsigned files (no parse). Never contacts a server: certificate
    /// issuers missing from the document are not downloaded. Throws when the file cannot be read.
    /// <paramref name="signedFile"/>: as in <see cref="VerifyAsync"/>.
    /// </summary>
    Task<SignatureSummary?> SummarizeAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null);
}
