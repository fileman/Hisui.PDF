namespace Hisui.Pdf.Core.Model;

/// <summary>The cipher a file's standard security handler uses, as its /V, /Length and crypt filter state it.</summary>
public enum PdfEncryptionMethod
{
    None,
    /// <summary>RC4 with a 40-bit key (/V 1, or /V 2 with /Length 40).</summary>
    Rc4With40Bits,
    /// <summary>RC4 with a key of more than 40 bits (/V 2 or /V 4 with /CFM /V2); <see cref="PdfSecurityInfo.KeyLengthBits"/> says how many.</summary>
    Rc4,
    /// <summary>AES with a 128-bit key (/V 4, /CFM /AESV2).</summary>
    Aes128,
    /// <summary>AES with a 256-bit key (/V 5, /CFM /AESV3; revision 5 or 6).</summary>
    Aes256,
    /// <summary>A handler or version this app does not describe.</summary>
    Other,
}

/// <summary>The user access permissions of an encrypted file (its /P value, read for its revision).</summary>
[Flags]
public enum PdfPermissions
{
    None = 0,
    Print = 1,
    HighQualityPrint = 2,
    Modify = 4,
    Copy = 8,
    Annotate = 16,
    FillForms = 32,
    AccessibilityExtract = 64,
    Assemble = 128,
    All = Print | HighQualityPrint | Modify | Copy | Annotate | FillForms | AccessibilityExtract | Assemble,
}

/// <summary>
/// The encryption and permission state of a PDF file as it is on disk. The permissions are what the file states; they
/// are advisory (this app, like any viewer, decides whether to honour them).
/// </summary>
public sealed record PdfSecurityInfo
{
    /// <summary>A file with no encryption.</summary>
    public static PdfSecurityInfo NotEncrypted { get; } = new();

    /// <summary>False when the file could not be read for this (damaged, or a handler PDFsharp does not support): the
    /// other properties then say nothing, except <see cref="RequiresOpenPassword"/>.</summary>
    public bool Known { get; init; } = true;

    public bool IsEncrypted { get; init; }

    /// <summary>The file does not open with an empty password (it has a non-empty user password).</summary>
    public bool RequiresOpenPassword { get; init; }

    public PdfEncryptionMethod Method { get; init; }

    /// <summary>/Filter of the security handler (e.g. "Standard").</summary>
    public string? Handler { get; init; }

    /// <summary>/V and /R of the security handler.</summary>
    public int? Version { get; init; }
    public int? Revision { get; init; }

    /// <summary>Key length in bits, where the method fixes or the file states one.</summary>
    public int? KeyLengthBits { get; init; }

    /// <summary>False when the file leaves its XMP metadata unencrypted (/EncryptMetadata false).</summary>
    public bool EncryptMetadata { get; init; } = true;

    /// <summary>The raw /P value (as an unsigned 32-bit number); null when not encrypted.</summary>
    public uint? RawPermissions { get; init; }

    /// <summary>The permissions /P grants, read for <see cref="Revision"/> (revision 2 has no separate bits for form
    /// filling, assembly, accessibility and high-quality printing: they follow annotate, modify, copy and print).
    /// <see cref="PdfPermissions.All"/> when not encrypted.</summary>
    public PdfPermissions Permissions { get; init; } = PdfPermissions.All;

    /// <summary>The permissions of a /P value for a security handler revision.</summary>
    public static PdfPermissions FromP(uint p, int revision)
    {
        static bool Bit(uint value, int bit) => (value & (1u << (bit - 1))) != 0;
        var result = PdfPermissions.None;
        if (Bit(p, 3)) result |= PdfPermissions.Print;
        if (Bit(p, 4)) result |= PdfPermissions.Modify;
        if (Bit(p, 5)) result |= PdfPermissions.Copy;
        if (Bit(p, 6)) result |= PdfPermissions.Annotate;
        if (revision < 3)
        {
            if (Bit(p, 3)) result |= PdfPermissions.HighQualityPrint;
            if (Bit(p, 4)) result |= PdfPermissions.Assemble;
            if (Bit(p, 5)) result |= PdfPermissions.AccessibilityExtract;
            if (Bit(p, 6)) result |= PdfPermissions.FillForms;
            return result;
        }
        if (Bit(p, 3) && Bit(p, 12)) result |= PdfPermissions.HighQualityPrint; // without bit 3 there is no printing at all
        if (Bit(p, 9) || Bit(p, 6)) result |= PdfPermissions.FillForms; // bit 9 grants it even where bit 6 is clear
        if (Bit(p, 10)) result |= PdfPermissions.AccessibilityExtract;
        if (Bit(p, 11)) result |= PdfPermissions.Assemble;
        return result;
    }
}
