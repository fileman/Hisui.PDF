namespace Hisui.Pdf.Core.Model;

/// <summary>
/// Options for encrypting a PDF document. The file is always written with AES-256 (security handler V5, revision 6: the
/// PDF 2.0 standard handler, the strongest PDFsharp 6.2.4 writes). <see cref="UserPassword"/> (the open password; empty:
/// the file opens without one) and <see cref="OwnerPassword"/> (the permissions password) are separate. The permission
/// flags are advisory: only viewers that honour them enforce them, and anyone with the open password can decrypt the file.
/// Every permission defaults to granted; see <see cref="Validate"/> for the combinations that are refused.
/// </summary>
public sealed record PdfEncryptionOptions
{
    public string UserPassword { get; init; } = "";
    public string OwnerPassword { get; init; } = "";
    /// <summary>Printing (P bit 3).</summary>
    public bool PermitPrint { get; init; } = true;
    /// <summary>Printing at full quality (P bit 12); without <see cref="PermitPrint"/> it is not granted either.</summary>
    public bool PermitFullQualityPrint { get; init; } = true;
    /// <summary>Adding and changing comments, and filling forms (P bit 6).</summary>
    public bool PermitAnnotations { get; init; } = true;
    /// <summary>Filling existing form fields and signing, even without <see cref="PermitAnnotations"/> (P bit 9).</summary>
    public bool PermitFormsFill { get; init; } = true;
    /// <summary>Copying text and graphics (P bit 5).</summary>
    public bool PermitExtractContent { get; init; } = true;
    /// <summary>Changing the document other than by the operations of the other flags (P bit 4).</summary>
    public bool PermitModifyDocument { get; init; } = true;
    /// <summary>Inserting, rotating and deleting pages, bookmarks and thumbnails (P bit 11).</summary>
    public bool PermitAssembleDocument { get; init; } = true;

    // Not offered: P bit 10 (text extraction for accessibility). PDFsharp 6.2.4 sets it on every file it encrypts
    // (PdfStandardSecurityHandler.GetCorrectedPermissionsValue ORs it in), and PDF 2.0 deprecates clearing it.

    /// <summary>The record's text (<see cref="object.ToString"/>) without the passwords: whether each is set, and the
    /// permissions.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("UserPassword = ").Append(UserPassword.Length > 0 ? "(set)" : "(none)")
            .Append(", OwnerPassword = ").Append(OwnerPassword.Length > 0 ? "(set)" : "(none)")
            .Append(", PermitPrint = ").Append(PermitPrint)
            .Append(", PermitFullQualityPrint = ").Append(PermitFullQualityPrint)
            .Append(", PermitAnnotations = ").Append(PermitAnnotations)
            .Append(", PermitFormsFill = ").Append(PermitFormsFill)
            .Append(", PermitExtractContent = ").Append(PermitExtractContent)
            .Append(", PermitModifyDocument = ").Append(PermitModifyDocument)
            .Append(", PermitAssembleDocument = ").Append(PermitAssembleDocument);
        return true;
    }

    /// <summary>True when any permission is withheld.</summary>
    public bool RestrictsAnything =>
        !(PermitPrint && PermitFullQualityPrint && PermitAnnotations && PermitFormsFill && PermitExtractContent && PermitModifyDocument && PermitAssembleDocument);

    /// <summary>
    /// Why these options can't protect a file, or <see cref="PdfEncryptionProblem.None"/>: no password at all; a withheld
    /// permission without a permissions password (the open password would then also be the owner's and grant everything);
    /// or a permissions password equal to the open password (same reason).
    /// </summary>
    public PdfEncryptionProblem Validate()
    {
        if (UserPassword.Length == 0 && OwnerPassword.Length == 0) return PdfEncryptionProblem.NoPassword;
        if (!RestrictsAnything) return PdfEncryptionProblem.None;
        if (OwnerPassword.Length == 0) return PdfEncryptionProblem.OwnerPasswordRequired;
        if (string.Equals(OwnerPassword, UserPassword, StringComparison.Ordinal)) return PdfEncryptionProblem.OwnerPasswordSameAsUser;
        return PdfEncryptionProblem.None;
    }
}

/// <summary>What <see cref="PdfEncryptionOptions.Validate"/> refuses.</summary>
public enum PdfEncryptionProblem
{
    None,
    /// <summary>Neither an open nor a permissions password.</summary>
    NoPassword,
    /// <summary>A permission is withheld but there is no permissions password.</summary>
    OwnerPasswordRequired,
    /// <summary>A permission is withheld but the permissions password is the open password.</summary>
    OwnerPasswordSameAsUser,
}
