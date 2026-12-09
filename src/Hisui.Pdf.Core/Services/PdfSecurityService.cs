using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Security;

namespace Hisui.Pdf.Core.Services;

internal sealed class PdfSecurityService : IPdfSecurityService
{
    public bool IsEncrypted(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);

        // Use a password provider that immediately aborts; PDFsharp calls it only when the file
        // requires a password, so if it fires we know the document is encrypted.
        var providerInvoked = false;
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import,
                args => { providerInvoked = true; args.Abort = true; });
            return doc.SecuritySettings.IsEncrypted;
        }
        catch
        {
            return providerInvoked;
        }
    }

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

    public PdfSecurityInfo ReadSecurityInfo(byte[] pdf, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);

        // First with no password (an aborting provider, as IsEncrypted): a file with an empty user password opens, and
        // its /Encrypt dictionary is still in the trailer after the open.
        var providerInvoked = false;
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import,
                args => { providerInvoked = true; args.Abort = true; });
            if (doc is not null) return Describe(doc, requiresOpenPassword: false);
        }
        catch
        {
            if (!providerInvoked) return new PdfSecurityInfo { Known = false }; // damaged or unsupported: as IsEncrypted, not encrypted
        }

        // The open password is needed: without it nothing more can be read through PDFsharp.
        if (string.IsNullOrEmpty(password)) return new PdfSecurityInfo { Known = false, IsEncrypted = true, RequiresOpenPassword = true };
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
            // Try Modify mode (requires owner password) for a full-fidelity decrypt.
            // Fall back to Import+rebuild if only the user password is available.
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
                // User password only: open for reading and rebuild as a fresh unencrypted document.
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
}
