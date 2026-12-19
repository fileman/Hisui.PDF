using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Security;

namespace Hisui.Pdf.Core.Services;

internal sealed class PdfSecurityService : IPdfSecurityService
{
    /// <summary>What PDFsharp's own error says for a wrong password; a fixed text, never the password.</summary>
    private const string InvalidPassword = "The specified password is invalid.";

    // One decision for every caller: the same answer ReadSecurityInfo gives (PDFsharp, and PDFium when PDFsharp opens the
    // file without asking).
    public bool IsEncrypted(byte[] pdf) => ReadSecurityInfo(pdf).RequiresOpenPassword;

    public Task<bool> IsEncryptedAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() => IsEncrypted(pdf), ct);
    }

    public Task<byte[]> EncryptAsync(byte[] pdf, PdfEncryptionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        // Fixed messages: an exception text reaches the status line and the log, never a password.
        switch (options.Validate())
        {
            case PdfEncryptionProblem.NoPassword:
                throw new ArgumentException("Encryption needs an open password or a permissions password.", nameof(options));
            case PdfEncryptionProblem.OwnerPasswordRequired:
                throw new ArgumentException("Restricting permissions needs a permissions (owner) password.", nameof(options));
            case PdfEncryptionProblem.OwnerPasswordSameAsUser:
                throw new ArgumentException("The permissions password must differ from the open password.", nameof(options));
        }

        return Task.Run(() =>
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Modify);

            var handler = doc.SecurityHandler;
            handler.OwnerPassword = options.OwnerPassword; // empty: PDFsharp uses the open password (nothing is withheld then)
            handler.UserPassword = options.UserPassword;
            handler.SetEncryption(PdfDefaultEncryption.V5); // AES-256, revision 6

            var settings = doc.SecuritySettings;
            settings.PermitPrint = options.PermitPrint;
            settings.PermitFullQualityPrint = options.PermitPrint && options.PermitFullQualityPrint;
            settings.PermitAnnotations = options.PermitAnnotations;
            settings.PermitFormsFill = options.PermitFormsFill;
            settings.PermitExtractContent = options.PermitExtractContent;
            settings.PermitModifyDocument = options.PermitModifyDocument;
            settings.PermitAssembleDocument = options.PermitAssembleDocument;

            using var ms = new MemoryStream();
            doc.SaveStamped(ms);
            return ms.ToArray();
        }, ct);
    }

    public Task<byte[]> EncryptWithSourcePasswordAsync(byte[] pdf, SourcePassword password, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(password);
        var permissions = password.Permissions;
        var options = new PdfEncryptionOptions
        {
            UserPassword = password.OpenPassword,
            OwnerPassword = RandomOwnerPassword(password.OpenPassword),
            PermitPrint = permissions.HasFlag(PdfPermissions.Print),
            PermitFullQualityPrint = permissions.HasFlag(PdfPermissions.HighQualityPrint),
            PermitAnnotations = permissions.HasFlag(PdfPermissions.Annotate),
            PermitFormsFill = permissions.HasFlag(PdfPermissions.FillForms),
            PermitExtractContent = permissions.HasFlag(PdfPermissions.Copy),
            PermitModifyDocument = permissions.HasFlag(PdfPermissions.Modify),
            PermitAssembleDocument = permissions.HasFlag(PdfPermissions.Assemble),
        };
        return EncryptAsync(pdf, options, ct);
    }

    /// <summary>256 random bits as text (43 characters, well within revision 6's 127 UTF-8 bytes): a permissions password
    /// nobody knows, different from <paramref name="openPassword"/>.</summary>
    internal static string RandomOwnerPassword(string openPassword)
    {
        while (true)
        {
            var owner = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=');
            if (!string.Equals(owner, openPassword, StringComparison.Ordinal)) return owner;
        }
    }

    public PdfSecurityInfo ReadSecurityInfo(byte[] pdf, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);

        // First with no password (an aborting provider, which PDFsharp calls only when the file needs a password): a file
        // with an empty user password opens, and its /Encrypt dictionary is still in the trailer after the open.
        var providerInvoked = false;
        PdfSecurityInfo? withoutPassword = null;
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import,
                args => { providerInvoked = true; args.Abort = true; });
            if (doc is not null) withoutPassword = Describe(doc, requiresOpenPassword: false);
        }
        catch
        {
            // Damaged or unsupported (withoutPassword stays null), or the provider aborted.
        }

        var needsPassword = new PdfSecurityInfo { Known = false, IsEncrypted = true, RequiresOpenPassword = true };
        if (!providerInvoked)
        {
            // PDFsharp did not ask. PDFsharp 6.2.4 applies an /Encrypt entry only when it is an indirect reference; other
            // writers (MuPDF) put the dictionary in the trailer itself, and PDFsharp then opens the file with any password
            // or none, its strings and streams still encrypted (or fails on its encrypted object streams). PDFium, which
            // renders the file, decides then: if it opens without a password (or can't read the file either), PDFsharp's
            // answer stands, as before.
            if (PdfiumRenderer.CheckPassword(pdf, null) != PdfiumRenderer.PasswordCheck.PasswordRefused)
                return withoutPassword ?? new PdfSecurityInfo { Known = false }; // damaged or unsupported: not encrypted
            if (string.IsNullOrEmpty(password)) return needsPassword;
            if (PdfiumRenderer.CheckPassword(pdf, password) != PdfiumRenderer.PasswordCheck.Opens) throw new PdfReaderException(InvalidPassword);
            // What PDFsharp read of the /Encrypt dictionary: it reads it, it only does not apply it.
            return withoutPassword is { IsEncrypted: true } read ? read with { RequiresOpenPassword = true } : needsPassword;
        }

        // The open password is needed: without it nothing more can be read through PDFsharp.
        if (string.IsNullOrEmpty(password)) return needsPassword;
        using var s = new MemoryStream(pdf, writable: false);
        using var opened = PdfReader.Open(s, password, PdfDocumentOpenMode.Import); // a wrong password throws
        return Describe(opened, requiresOpenPassword: true);
    }

    public Task<PdfSecurityInfo> ReadSecurityInfoAsync(byte[] pdf, string? password = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() => ReadSecurityInfo(pdf, password), ct);
    }

    /// <summary>The security state the trailer's /Encrypt dictionary of an opened file states. Read without PDFsharp's
    /// typed getters, which throw on a value of another type: an entry of the wrong type makes the state unknown
    /// (<see cref="PdfSecurityInfo.Known"/> false), never an error.</summary>
    internal static PdfSecurityInfo Describe(PdfDocument doc, bool requiresOpenPassword)
    {
        // doc.SecurityHandler is the file's /Encrypt dictionary when it has one (opening keeps it, only switched off);
        // otherwise a new, empty one: no /Filter.
        var e = doc.SecurityHandler.Elements;
        if (Resolve(e["/Filter"]) is null or PdfNull) return PdfSecurityInfo.NotEncrypted;
        var unknown = new PdfSecurityInfo { Known = false, IsEncrypted = true, RequiresOpenPassword = requiresOpenPassword };
        if (NameOf(e["/Filter"]) is not { Length: > 0 } filter) return unknown;
        if (Integer(e["/V"]) is not { } v64 || Integer(e["/R"]) is not { } r64 || Integer(e["/P"]) is not { } p64) return unknown;
        if (v64 is < int.MinValue or > int.MaxValue || r64 is < int.MinValue or > int.MaxValue) return unknown;
        var (v, r) = ((int)v64, (int)r64);
        var p = unchecked((uint)p64); // some writers store /P unsigned
        int? length = null;
        if (e.ContainsKey("/Length"))
        {
            if (Integer(e["/Length"]) is not { } l || l is < 0 or > int.MaxValue) return unknown;
            length = (int)l;
        }
        var method = PdfEncryptionMethod.Other;
        int? bits = null;
        if (filter == "/Standard")
        {
            switch (v)
            {
                case 1:
                    (method, bits) = (PdfEncryptionMethod.Rc4With40Bits, 40);
                    break;
                case 2:
                    bits = length ?? 40;
                    method = bits <= 40 ? PdfEncryptionMethod.Rc4With40Bits : PdfEncryptionMethod.Rc4;
                    break;
                case 4:
                case 5:
                    if (StreamCryptFilterMethod(e) is not { } cfm) return unknown;
                    (method, bits) = cfm switch
                    {
                        "/AESV3" => (PdfEncryptionMethod.Aes256, 256),
                        "/AESV2" => (PdfEncryptionMethod.Aes128, 128),
                        "/V2" => (PdfEncryptionMethod.Rc4, 128),
                        _ => (PdfEncryptionMethod.Other, (int?)null),
                    };
                    break;
            }
        }
        return new PdfSecurityInfo
        {
            IsEncrypted = true,
            RequiresOpenPassword = requiresOpenPassword,
            Method = method,
            Handler = filter.TrimStart('/'),
            Version = v,
            Revision = r,
            KeyLengthBits = bits,
            EncryptMetadata = (e["/EncryptMetadata"] as PdfBoolean)?.Value ?? true,
            RawPermissions = p,
            Permissions = PdfSecurityInfo.FromP(p, r),
        };
    }

    /// <summary>/CFM of the crypt filter streams use (/StmF, default /Identity), from /CF; null when one of these entries
    /// has the wrong type.</summary>
    private static string? StreamCryptFilterMethod(PdfDictionary.DictionaryElements e)
    {
        if (Resolve(e["/StmF"]) is null or PdfNull) return "/None";
        var name = NameOf(e["/StmF"]);
        if (name.Length == 0) return null;
        if (name == "/Identity") return "/None";
        var cf = Resolve(e["/CF"]) as PdfDictionary;
        if (Resolve(cf?.Elements[name]) is not PdfDictionary filter) return "/None";
        if (Resolve(filter.Elements["/CFM"]) is null or PdfNull) return "/None";
        return NameOf(filter.Elements["/CFM"]) is { Length: > 0 } cfm ? cfm : null;
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : item;

    /// <summary>The name <paramref name="item"/> is, direct or indirect; "" when it is none.</summary>
    private static string NameOf(PdfItem? item) => Resolve(item) switch
    {
        PdfName n => n.Value,
        PdfNameObject n => n.Value,
        _ => "",
    };

    /// <summary>The integer <paramref name="item"/> is, direct or indirect; 0 when it is missing or null (as PDFsharp
    /// reads it), null when it is of another type.</summary>
    private static long? Integer(PdfItem? item) => Resolve(item) switch
    {
        null or PdfNull => 0,
        PdfInteger n => n.Value,
        PdfIntegerObject n => n.Value,
        PdfLongInteger n => n.Value,
        PdfLongIntegerObject n => n.Value,
        _ => null,
    };

    public Task<byte[]> DecryptAsync(byte[] pdf, string password, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(password);

        return Task.Run(() =>
        {
            // A file PDFium needs a password for and PDFsharp opens without asking (see ReadSecurityInfo): PDFsharp would
            // take any password and write its still-encrypted streams as plain ones, pages that render blank. PDFium
            // decrypts it (with the open or the permissions password; a wrong one throws as below), and PDFsharp writes
            // the result as it writes a decrypt with the permissions password. Unreferenced objects (PDFium copies the old
            // cross-reference stream, /Encrypt dictionary included, as one) are dropped by that save.
            if (PdfiumRenderer.CheckPassword(pdf, null) == PdfiumRenderer.PasswordCheck.PasswordRefused && !PdfSharpAsksForPassword(pdf))
                return DecryptWithPdfium(pdf, password) ?? throw new PdfReaderException(InvalidPassword);

            // Try Modify mode (requires owner password) for a full-fidelity decrypt.
            // Fall back to Import+rebuild if only the user password is available.
            RefuseUnboundedPageTree(pdf, password); // both flatten the page tree
            try
            {
                using var s = new MemoryStream(pdf, writable: false);
                using var doc = PdfReader.Open(s, password, PdfDocumentOpenMode.Modify);
                doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
                using var ms = new MemoryStream();
                doc.SaveStamped(ms);
                return ms.ToArray();
            }
            catch (PdfSharp.Pdf.IO.PdfReaderException)
            {
                // The open (user) password only: PDFsharp opens the file for reading but not for changes. PDFium decrypts
                // it with that password and keeps everything (form fields and values, annotations, properties and XMP,
                // bookmarks, attachments), as for the other producers' files above: a file written with a permissions
                // password nobody knows (Protect with restrictions, the PDFs written from a password-protected document)
                // opens whole. A wrong password is refused by PDFium too (null) and throws below, as before.
                byte[]? whole = null;
                try { whole = DecryptWithPdfium(pdf, password); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // PDFium can't write it, or PDFsharp can't read its copy: the page rebuild below, as before.
                }
                if (whole is not null) return whole;

                // Not through PDFium: open for reading and rebuild as a fresh unencrypted document (pages only).
                using var s = new MemoryStream(pdf, writable: false);
                using var src = PdfReader.Open(s, password, PdfDocumentOpenMode.Import);
                using var dst = new PdfSharp.Pdf.PdfDocument();
                for (var i = 0; i < src.PageCount; i++)
                    dst.AddPage(src.Pages[i]);
                using var ms = new MemoryStream();
                dst.SaveStamped(ms);
                return ms.ToArray();
            }
        }, ct);
    }

    public Task<byte[]?> DecryptPermissionsOnlyAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        // Decided by what the two engines do with the file, not by who wrote it. Most files stop at the first check (one
        // PDFium open, a few milliseconds): not encrypted, or needing a password (the prompt's case, see ReadSecurityInfo).
        return Task.Run(() =>
        {
            if (!PdfiumRenderer.IsEncryptedWithEmptyOpenPassword(pdf) || PdfSharpDecryptsWithoutPassword(pdf)) return null;
            try
            {
                return DecryptWithPdfium(pdf, "");
            }
            catch (Exception)
            {
                // PDFium can't write it, or PDFsharp can't read the copy either: the file is used as it is, as before (it
                // shows; edits fail or are wrong as they were).
                return null;
            }
        }, ct);
    }

    /// <summary>Whether PDFsharp reads <paramref name="pdf"/>, which PDFium opens without a password, decrypted. PDFsharp
    /// 6.2.4 applies the trailer's /Encrypt only when it is an indirect reference (PdfReader.Open), and then keeps that
    /// object as its security handler: a handler that is no indirect object is a dictionary written in the trailer (or
    /// cross-reference stream) itself, which it did not apply; one without /Filter is the empty handler PDFsharp makes
    /// when its trailer has no /Encrypt at all. A file it can't parse (MuPDF's encrypted object streams)
    /// is not read either. One it asks a password for is left to that path.</summary>
    private static bool PdfSharpDecryptsWithoutPassword(byte[] pdf)
    {
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import, args => args.Abort = true);
            if (doc is null) return true;
            // With no /Encrypt in the trailer PDFsharp's getter makes a new, empty (indirect) handler: no /Filter, and
            // nothing decrypted (PDFium found the encryption elsewhere).
            var handler = doc.SecurityHandler;
            return handler.IsIndirect && handler.Elements.ContainsKey("/Filter");
        }
        catch
        {
            return false; // not readable through PDFsharp as it is
        }
    }

    /// <summary>PDFium's decrypted copy of <paramref name="pdf"/> (opened with <paramref name="password"/>, the open or the
    /// permissions password), written again by PDFsharp: the save drops the unreferenced objects PDFium copies, among them
    /// the old cross-reference stream with its /Encrypt dictionary. Null when PDFium refuses the password.</summary>
    private static byte[]? DecryptWithPdfium(byte[] pdf, string password)
    {
        if (PdfiumRenderer.SaveWithoutSecurity(pdf, password) is not { } plain) return null;
        RefuseUnboundedPageTree(plain, null);
        using var input = new MemoryStream(plain, writable: false);
        using var rebuilt = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        // PDFium writes a PDF 2.0 file (every file PDFsharp encrypts with AES-256) as "%PDF-1.0": the file's own version
        // stays, never lowered.
        KeepVersion(rebuilt, HeaderVersion(pdf));
        using var output = new MemoryStream();
        rebuilt.SaveStamped(output);
        return output.ToArray();
    }

    /// <summary>A page tree PDFsharp's flattening (inside a Modify open, or on the first page of an Import one)
    /// recurses on until the stack overflows (a /Kids cycle), which no catch survives: refused
    /// (<see cref="IrregularPageTreeException"/>) on an Import open, which flattens nothing. A file that open can't read is
    /// left to the open that follows, as before.</summary>
    private static void RefuseUnboundedPageTree(byte[] pdf, string? password)
    {
        using var stream = new MemoryStream(pdf, writable: false);
        PdfDocument doc;
        try
        {
            doc = password is null
                ? PdfReader.Open(stream, PdfDocumentOpenMode.Import, args => args.Abort = true)
                : PdfReader.Open(stream, password, PdfDocumentOpenMode.Import);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }
        if (doc is null) return;
        using (doc) PageTreeCheck.RefuseUnbounded(doc);
    }

    /// <summary>PDF versions there are (1.2 to 1.7, 2.0; PDFsharp 6.2.4's Version setter takes 12 to 20 and throws an
    /// ArgumentException on anything else, 18 and 19 included although no such version exists).</summary>
    private static bool IsKnownVersion(int version) => version is >= 12 and <= 17 or 20;

    /// <summary><paramref name="pdf"/> (a copy PDFium has just written, changed in place) with a header PDFsharp reads.
    /// PDFium writes the source's own header version again, whatever it is: a version there is none of ("%PDF-2.1",
    /// "%PDF-9.9") is one PDFsharp refuses the whole file for ("not a valid PDF document"), so it becomes 2.0 (or 1.7,
    /// below 2.0). A known version, or a header of another form, is left as it is.</summary>
    internal static byte[] WithReadableHeader(byte[] pdf)
    {
        if (HeaderVersion(pdf) is not { } version || IsKnownVersion(version)) return pdf;
        var at = pdf.AsSpan(0, Math.Min(pdf.Length, 1024)).IndexOf("%PDF-"u8);
        (version >= 20 ? "2.0"u8 : "1.7"u8).CopyTo(pdf.AsSpan(at + 5));
        return pdf;
    }

    /// <summary>Gives <paramref name="doc"/> the version <paramref name="fileVersion"/> (the original file's header) when it
    /// is a known one above the document's own; otherwise, or if PDFsharp refuses it, the document stays as it is: a header
    /// that can't be kept never fails a decrypt.</summary>
    internal static void KeepVersion(PdfDocument doc, int? fileVersion)
    {
        if (fileVersion is not { } version || !IsKnownVersion(version) || version <= doc.Version) return;
        try { doc.Version = version; }
        catch (ArgumentException) { /* left as PDFium wrote it */ }
    }

    /// <summary>The version the header "%PDF-x.y" in the first kilobyte of <paramref name="pdf"/> states, as PDFsharp counts
    /// it (x * 10 + y), whatever its value; null when there is none or it is not of that form.</summary>
    internal static int? HeaderVersion(byte[] pdf)
    {
        var span = pdf.AsSpan(0, Math.Min(pdf.Length, 1024));
        var at = span.IndexOf("%PDF-"u8);
        if (at < 0 || at + 8 > span.Length) return null;
        var (major, dot, minor) = (span[at + 5], span[at + 6], span[at + 7]);
        if (major is < (byte)'1' or > (byte)'9' || dot != (byte)'.' || minor is < (byte)'0' or > (byte)'9') return null;
        return (major - '0') * 10 + (minor - '0');
    }

    /// <summary>Whether PDFsharp asks for a password to open <paramref name="pdf"/> (it stops right after the trailer, when
    /// it does).</summary>
    private static bool PdfSharpAsksForPassword(byte[] pdf)
    {
        var asked = false;
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import, args => { asked = true; args.Abort = true; });
        }
        catch
        {
            // Not readable without a password, or at all: whether it asked is what counts.
        }
        return asked;
    }
}
