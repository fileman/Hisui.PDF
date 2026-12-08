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
    /// <summary>Summary of <paramref name="signatures"/> (null when there are none). The first signer is the one whose
    /// signed bytes end earliest (signing order, not field order); the state is the worst one: Invalid, then Unknown,
    /// then Modified, then CertificateNotTrusted, else Valid.</summary>
    public static SignatureSummary? From(IReadOnlyList<SignatureInfo> signatures)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        if (signatures.Count == 0) return null;
        var state = signatures.Select(StateOf).Max(s => Rank(s));
        var first = signatures.OrderBy(s => s.SignedUpTo ?? long.MaxValue).First(); // stable: ties keep field order
        return new SignatureSummary(signatures.Count, first.SignerName, Ranked[state]);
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
