using System.Security.Cryptography.X509Certificates;

namespace Hisui.Pdf.Core.Model;

/// <summary>What to sign with and how the signature looks.</summary>
public sealed record SignRequest
{
    /// <summary>Certificate with its private key (Windows store, smart card or a .pfx file).</summary>
    public required X509Certificate2 Certificate { get; init; }
    public int PageIndex { get; init; }
    /// <summary>Existing empty signature field to sign into; its widget gives page and box (PageIndex and Rect are ignored).</summary>
    public string? FieldName { get; init; }
    /// <summary>Visible signature box (normalised, rendered orientation); null = invisible signature.</summary>
    public PdfRect? Rect { get; init; }
    public string? Reason { get; init; }
    public string? Location { get; init; }
    public string? ContactInfo { get; init; }
    /// <summary>RFC 3161 time-stamp server (PAdES-B-T); null = no time-stamp (PAdES-B-B).</summary>
    public Uri? TimestampServer { get; init; }
    /// <summary>Optional handwritten-signature image (PNG/JPEG) drawn in the visible box.</summary>
    public byte[]? Image { get; init; }
    /// <summary>Certification (DocMDP) with the changes it allows; null = an ordinary (approval) signature. A
    /// certification must be the document's first signature.</summary>
    public CertificationLevel? Certify { get; init; }
    /// <summary>Approval signature on a document whose catalog declares a certification (/Perms /DocMDP) the app cannot
    /// confirm (<see cref="SigningRefusal.CertificationNotVerifiable"/>): true signs anyway and removes /DocMDP from the
    /// catalog's /Perms in the signing revision (other permissions kept), so the new signature is never attached to that
    /// declaration; false (the default) refuses. A confirmed certification is never removed, and its rules stay (no
    /// changes allowed: still refused).</summary>
    public bool RemoveUnconfirmedCertification { get; init; }
}

/// <summary>Changes a certification (DocMDP, ISO 32000-1 §12.8.2.2) allows after it: the /P value of its transform.</summary>
public enum CertificationLevel
{
    /// <summary>No changes: any change invalidates the certification.</summary>
    NoChanges = 1,
    /// <summary>Filling in forms, instantiating page templates and signing.</summary>
    FormFillingAndSigning = 2,
    /// <summary>As <see cref="FormFillingAndSigning"/>, plus annotations (comments).</summary>
    FormFillingSigningAndAnnotations = 3,
}

/// <summary>Whether anything was appended to a certified document after its certification, decided from the certifying
/// signature's byte ranges alone (what was appended is never analysed).</summary>
public enum CertificationChanges
{
    /// <summary>No later revision: the certifying signature's signed bytes are the whole file but the gap between its
    /// byte ranges, a hex string equal to its own /Contents (trailing end-of-line bytes after %%EOF aside).</summary>
    None,
    /// <summary>Changed after the certification (a later approval signature included): the app does not check whether
    /// the changes are within what the certification allows.</summary>
    NotChecked,
}

/// <summary>Why the app refuses to sign (or certify) a document.</summary>
public enum SigningRefusal
{
    /// <summary>Certify: the document already carries a signature (a certification must be the first one).</summary>
    AlreadySigned,
    /// <summary>Certify: the document already declares a certification (/Perms /DocMDP).</summary>
    AlreadyCertified,
    /// <summary>The document is certified with no changes allowed: a further signature would invalidate it.</summary>
    CertifiedNoChanges,
    /// <summary>Approval signature: the document declares a certification (/Perms /DocMDP) that the app cannot confirm
    /// (no intact certifying signature in a signature field: planted, incomplete, damaged, or broken by an edit). The
    /// only refusal a caller may override, with <see cref="SignRequest.RemoveUnconfirmedCertification"/>.</summary>
    CertificationNotVerifiable,
    /// <summary>The file cannot be extended by an incremental update (encrypted, damaged cross-reference data, or a
    /// catalog / permissions dictionary that cannot be rewritten), and rebuilding it would lose what it carries.</summary>
    UnsupportedFile,
}

/// <summary>The document cannot be signed as requested (see <see cref="Refusal"/>); nothing was written.</summary>
public sealed class SigningRefusedException(SigningRefusal refusal, string message) : InvalidOperationException(message)
{
    public SigningRefusal Refusal { get; } = refusal;
}

/// <summary>Result of checking one signature of a document.</summary>
public sealed record SignatureInfo
{
    public required string FieldName { get; init; }
    public string SignerName { get; init; } = "";
    public string? Issuer { get; init; }
    /// <summary>From the time-stamp when present, else the time the signer's computer declared (/M).</summary>
    public DateTime? SigningTime { get; init; }
    public bool HasTimestamp { get; init; }
    public string? Reason { get; init; }
    public string? Location { get; init; }
    public string SubFilter { get; init; } = "";
    /// <summary>The cryptographic check ran; false when the signature data could not be read (see <see cref="Problem"/>).</summary>
    public bool IntegrityChecked { get; init; }
    /// <summary>The signed bytes are unchanged and the cryptographic signature is valid.</summary>
    public bool IntegrityOk { get; init; }
    /// <summary>File offset where the bytes this signature covers end (its revision): smaller = signed earlier. Null
    /// when the byte ranges are unreadable.</summary>
    public long? SignedUpTo { get; init; }
    /// <summary>Nothing was appended after this signature (false: later incremental updates exist).</summary>
    public bool CoversWholeDocument { get; init; }
    /// <summary>The certificate chains to a root trusted by this computer.</summary>
    public bool CertificateTrusted { get; init; }
    /// <summary>Chain problems, or the reason the signature could not be checked.</summary>
    public string? Problem { get; init; }
    public DateTime? CertificateNotAfter { get; init; }
    /// <summary>This signature certifies the document, at this level: the catalog's /Perms /DocMDP names it and its
    /// /Reference holds a readable DocMDP transform, in the revision it signed as in the latest one; its signed bytes are
    /// intact and start at 0; it is the earliest signature. Null = an approval signature, or a certification that cannot
    /// be read or confirmed.</summary>
    public CertificationLevel? Certification { get; init; }
    /// <summary>For the certification signature: whether anything was appended after it (null for other signatures).</summary>
    public CertificationChanges? ChangesAfterCertification { get; init; }
    /// <summary>Which signature dictionary this is, within one verification result: entries with the same id are one
    /// signature reached through several fields (listed under each field name), so count signatures by it.</summary>
    public int DictionaryId { get; init; }
    /// <summary>The catalog's /Perms /DocMDP points at this signature: a declaration only, confirmed or not (see
    /// <see cref="Certification"/> for a certification the app confirms).</summary>
    public bool CertificationDeclared { get; init; }
    /// <summary>Long-term validation material the file embeds for this signature, found offline (see
    /// <see cref="Model.LtvMaterial"/>). Filled by the full verification only; NotChecked elsewhere.</summary>
    public LtvMaterial LtvMaterial { get; init; }
}

/// <summary>
/// Whether the file embeds the material a long-term validation of a signature needs (Acrobat's "LTV enabled"), decided
/// offline from the file's bytes alone. Revocation data counts when it is in the signature's own CMS (the signed
/// adbe-revocationInfoArchival attribute) or in a stream of the catalog's /DSS (or of its /VRI entry for this
/// signature) written after the bytes the signature covers. A certificate is covered by a CRL whose issuer name is the
/// certificate's issuer and whose authority key identifier is that issuer's subject key identifier, or by an OCSP
/// response answering good or revoked for its issuer name and key hashes and serial number. What the revocation data
/// says (good or revoked, its dates) and its signature are not checked, nor is a time-stamp authority's trust. The chain
/// is linked by issuer names and key identifiers only (no certificate's signature is checked) and may end at a root from
/// this computer's root stores. This tells whether the material is there, never that the
/// signature is valid, now or in the long term. At most a fixed number of signatures per document are evaluated.
/// </summary>
public enum LtvMaterial
{
    /// <summary>Not checked: a summary or signing check, a signature whose integrity is not confirmed, a decrypted copy,
    /// a document time-stamp, a signature past the first ones evaluated per document (the first 64 in field order, not
    /// signing order), a signing or time-stamp certificate larger than a sane size (64 KiB, 32 extensions, 4 KiB of
    /// alternative names, name constraints or policies), or validation data that cannot be read within the limits
    /// (malformed or too large).</summary>
    NotChecked,
    /// <summary>No revocation data for any certificate of the signature (or of its time-stamp) is embedded; always the
    /// case of a signing certificate that chains to nothing but itself (self-signed: nothing to check revocation of).</summary>
    None,
    /// <summary>Some revocation data is embedded, but not all of what <see cref="Embedded"/> requires.</summary>
    Partial,
    /// <summary>The signer's certificate chain, linked offline by issuer names and key identifiers only (no certificate's
    /// signature is checked), ends at a self-issued root (in the file or in this computer's root stores), and every
    /// certificate but the root is in the file; each of them is covered by revocation data; the same holds for the signature
    /// time-stamp's chain when it has one; and the signature has a time-stamp, or a later intact document time-stamp
    /// covers it.</summary>
    Embedded,
}

/// <summary>Overall outcome of the checks <see cref="SignatureInfo"/> reports, worst signature first.</summary>
public enum SignatureState
{
    /// <summary>Every signature: signed bytes intact, nothing appended after it, certificate chains to a root trusted by
    /// this computer (no revocation check).</summary>
    Valid,
    /// <summary>Signed bytes intact and nothing appended, but a certificate does not chain to a root trusted by this computer.</summary>
    CertificateNotTrusted,
    /// <summary>Signed bytes intact, but the file was extended after a signature (later incremental updates).</summary>
    Modified,
    /// <summary>A signature's cryptographic check ran and failed: the signed bytes were altered or the signature is wrong.</summary>
    Invalid,
    /// <summary>A signature could not be checked (unreadable signature data or byte ranges).</summary>
    Unknown,
}

/// <summary>Short summary of a document's signatures (for an information bar): how many, who signed first, overall state.</summary>
public sealed record SignatureSummary(int Count, string FirstSignerName, SignatureState State)
{
    /// <summary>The document's certification (level, whether it changed afterwards, certifier); null when it is not
    /// certified.</summary>
    public CertificationSummary? Certification { get; init; }

    /// <summary>Summary of <paramref name="signatures"/> (null when there are none), counted by signature dictionary
    /// (<see cref="SignatureInfo.DictionaryId"/>). The first signer is the one whose
    /// signed bytes end earliest (signing order, not field order); the state is the worst one: Invalid, then Unknown,
    /// then Modified, then CertificateNotTrusted, else Valid.</summary>
    public static SignatureSummary? From(IReadOnlyList<SignatureInfo> signatures)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        if (signatures.Count == 0) return null;
        var state = signatures.Select(StateOf).Max(s => Rank(s));
        var first = signatures.OrderBy(s => s.SignedUpTo ?? long.MaxValue).First(); // stable: ties keep field order
        var certifying = signatures.FirstOrDefault(s => s.Certification is not null);
        // One signature reached through several fields counts once.
        return new SignatureSummary(signatures.DistinctBy(s => s.DictionaryId).Count(), first.SignerName, Ranked[state])
        {
            Certification = certifying is null ? null : new CertificationSummary(certifying.Certification!.Value,
                certifying.ChangesAfterCertification ?? CertificationChanges.NotChecked, certifying.SignerName,
                certifying.IntegrityOk, certifying.CertificateTrusted),
        };
    }

    private static SignatureState StateOf(SignatureInfo s) =>
        !s.IntegrityChecked ? SignatureState.Unknown
        : !s.IntegrityOk ? SignatureState.Invalid
        : !s.CoversWholeDocument ? SignatureState.Modified
        : !s.CertificateTrusted ? SignatureState.CertificateNotTrusted
        : SignatureState.Valid;

    // Severity order, least severe first (the enum order is not the severity order).
    private static readonly SignatureState[] Ranked =
        [SignatureState.Valid, SignatureState.CertificateNotTrusted, SignatureState.Modified, SignatureState.Unknown, SignatureState.Invalid];

    private static int Rank(SignatureState s) => Array.IndexOf(Ranked, s);
}

/// <summary>A document's certification: the level it allows, whether anything was appended after it, who certified,
/// and the certifying signature's own checks (its signed bytes intact; its certificate chaining to a root this computer
/// trusts).</summary>
public sealed record CertificationSummary(CertificationLevel Level, CertificationChanges Changes, string SignerName,
    bool IntegrityOk, bool CertificateTrusted);
