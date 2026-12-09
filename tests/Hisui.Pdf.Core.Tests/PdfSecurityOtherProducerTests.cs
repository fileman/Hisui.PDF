using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Files another program encrypted (<see cref="OtherProducerPdfs"/>, written by MuPDF): PDFsharp 6.2.4 does not see an
/// /Encrypt dictionary written directly in the trailer, opens such a file without asking for a password and reads its
/// encrypted content as it is. Whether a file needs its open password, and decrypting it, must follow PDFium, which
/// renders it.
/// </summary>
public class PdfSecurityOtherProducerTests
{
    private readonly PdfSecurityService _sut = new();

    public static TheoryData<string> Protected() => new() { "aes128", "aes256", "rc4", "aes256-objstm" };

    private static byte[] Fixture(string name) => name switch
    {
        "aes128" => OtherProducerPdfs.Aes128,
        "aes256" => OtherProducerPdfs.Aes256,
        "rc4" => OtherProducerPdfs.Rc4,
        "aes256-objstm" => OtherProducerPdfs.Aes256ObjectStreams,
        "owner-only" => OtherProducerPdfs.Aes256OwnerOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Protected))]
    public async Task AFileWithAnOpenPassword_NeedsIt(string name)
    {
        var pdf = Fixture(name);

        var info = _sut.ReadSecurityInfo(pdf);
        Assert.True(info.IsEncrypted);
        Assert.True(info.RequiresOpenPassword);
        Assert.True(_sut.IsEncrypted(pdf));
        Assert.True(await _sut.IsEncryptedAsync(pdf));
        Assert.True((await _sut.ReadSecurityInfoAsync(pdf)).RequiresOpenPassword);
    }

    [Theory]
    [InlineData("aes128", PdfEncryptionMethod.Aes128, 4, 4, 128)]
    [InlineData("aes256", PdfEncryptionMethod.Aes256, 5, 6, 256)]
    [InlineData("rc4", PdfEncryptionMethod.Rc4, 2, 3, 128)]
    public void WithTheOpenPassword_ItsSecurityIsDescribed(string name, PdfEncryptionMethod method, int v, int r, int bits)
    {
        var pdf = Fixture(name);

        foreach (var password in new[] { OtherProducerPdfs.OpenPassword, OtherProducerPdfs.OwnerPassword })
        {
            var info = _sut.ReadSecurityInfo(pdf, password);
            Assert.True(info.Known);
            Assert.True(info.IsEncrypted);
            Assert.True(info.RequiresOpenPassword);
            Assert.Equal(method, info.Method);
            Assert.Equal(v, info.Version);
            Assert.Equal(r, info.Revision);
            Assert.Equal(bits, info.KeyLengthBits);
        }
    }

    // PDFsharp can't parse it without decrypting its object streams: what is known is that it needs the password.
    [Fact]
    public void WithTheOpenPassword_AFilePdfSharpCannotRead_IsStillOneThatNeedsIt()
    {
        var info = _sut.ReadSecurityInfo(OtherProducerPdfs.Aes256ObjectStreams, OtherProducerPdfs.OpenPassword);
        Assert.True(info.IsEncrypted);
        Assert.True(info.RequiresOpenPassword);
    }

    [Theory]
    [MemberData(nameof(Protected))]
    public async Task AWrongPassword_IsRefused_WithoutNamingIt(string name)
    {
        var pdf = Fixture(name);
        const string wrong = "not-the-password";

        Assert.Throws<PdfReaderException>(() => _sut.ReadSecurityInfo(pdf, wrong));
        var error = await Assert.ThrowsAsync<PdfReaderException>(() => _sut.DecryptAsync(pdf, wrong));
        Assert.DoesNotContain(wrong, error.Message);
    }

    [Theory]
    [MemberData(nameof(Protected))]
    public async Task Decrypt_WithTheOpenOrTheOwnerPassword_GivesThePagesAsTheyLook(string name)
    {
        var pdf = Fixture(name);
        var renderer = new PdfiumRenderer();
        var expected = (await renderer.RenderPageAsync(OtherProducerPdfs.Plain, 0, 72)).Bgra;

        foreach (var password in new[] { OtherProducerPdfs.OpenPassword, OtherProducerPdfs.OwnerPassword })
        {
            var decrypted = await _sut.DecryptAsync(pdf, password);

            Assert.False(_sut.ReadSecurityInfo(decrypted).IsEncrypted);
            Assert.DoesNotContain("/Encrypt", System.Text.Encoding.Latin1.GetString(decrypted));
            using (var doc = PdfReader.Open(new MemoryStream(decrypted), PdfDocumentOpenMode.Modify)) // editable as a plain file
                Assert.Equal(1, doc.PageCount);
            Assert.Equal(expected, (await renderer.RenderPageAsync(decrypted, 0, 72)).Bgra);
        }
    }

    // As for a file the app protects with permissions only: no prompt, the file is kept as it is.
    [Fact]
    public void AFileWithPermissionsOnly_OpensWithoutAPassword()
    {
        var pdf = OtherProducerPdfs.Aes256OwnerOnly;

        var info = _sut.ReadSecurityInfo(pdf);
        Assert.True(info.IsEncrypted);
        Assert.False(info.RequiresOpenPassword);
        Assert.Equal(PdfEncryptionMethod.Aes256, info.Method);
        Assert.False(_sut.IsEncrypted(pdf));
    }

    [Fact]
    public void APlainFileOfTheSameProducer_IsNotEncrypted()
    {
        Assert.Equal(PdfSecurityInfo.NotEncrypted, _sut.ReadSecurityInfo(OtherProducerPdfs.Plain));
        Assert.False(_sut.IsEncrypted(OtherProducerPdfs.Plain));
    }

    // ── Permissions only (an empty open password), /Encrypt where PDFsharp does not apply it ──────────────────────────

    public static TheoryData<string> PermissionsOnly() => new() { "aes256", "aes128", "rc4", "aes256-objstm" };

    private static byte[] Restricted(string name) => name switch
    {
        "aes256" => OtherProducerPdfs.RestrictedAes256,
        "aes128" => OtherProducerPdfs.RestrictedAes128,
        "rc4" => OtherProducerPdfs.RestrictedRc4,
        "aes256-objstm" => OtherProducerPdfs.RestrictedAes256ObjectStreams,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    /// <summary>What the app's open does with a file (MainViewModel.ReadAndDecryptAsync): no prompt, then the bytes the
    /// session works on.</summary>
    private async Task<byte[]> OpenAsTheAppDoes(byte[] file)
    {
        Assert.False(_sut.ReadSecurityInfo(file).RequiresOpenPassword); // no password prompt
        return await _sut.DecryptPermissionsOnlyAsync(file) ?? file;
    }

    /// <summary>The page <paramref name="pdf"/> has (1 page) after <paramref name="edit"/> on a session of it, saved as the
    /// Save command builds it.</summary>
    private static async Task<byte[]> EditAndSave(byte[] pdf, Action<PdfDocumentSession> edit)
    {
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);
        edit(session);
        return await new PdfPageService().BuildFromSessionAsync(session);
    }

    public static TheoryData<string> Edits() => new() { "rotated", "merged", "unchanged" };

    private static void Apply(string edit, PdfDocumentSession session)
    {
        switch (edit)
        {
            case "rotated": // one source edited in place (PDFsharp, Modify)
                session.Rotate(0, PageRotation.Clockwise90);
                break;
            case "merged": // pages imported into a new document (PDFsharp, Import)
                session.AddSource(OtherProducerPdfs.Plain, 1);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(PermissionsOnly))]
    public async Task APermissionsOnlyFile_OpenedWithoutAPrompt_IsSavedWithItsPagesAndText(string name)
    {
        var renderer = new PdfiumRenderer();
        var text = new PdfTextExtractor();
        var opened = await OpenAsTheAppDoes(Restricted(name));

        foreach (var edit in Edits())
        {
            var saved = await EditAndSave(opened, s => Apply(edit, s));
            var expected = await EditAndSave(OtherProducerPdfs.RestrictedPage, s => Apply(edit, s));

            Assert.Equal((await renderer.RenderPageAsync(expected, 0, 72)).Bgra, (await renderer.RenderPageAsync(saved, 0, 72)).Bgra);
            Assert.Contains("Restricted by MuPDF", await text.ExtractTextAsync(saved, 0));
            // The user's decision: what the app saves has no encryption, hence none of the file's restrictions.
            Assert.False(_sut.ReadSecurityInfo(saved).IsEncrypted);
        }
    }

    [Theory]
    [MemberData(nameof(PermissionsOnly))]
    public async Task APermissionsOnlyFile_IsDecryptedWithTheEmptyOpenPassword_AndStatedAsItWas(string name)
    {
        var file = Restricted(name);

        var decrypted = await _sut.DecryptPermissionsOnlyAsync(file);

        Assert.NotNull(decrypted);
        Assert.DoesNotContain("/Encrypt", System.Text.Encoding.Latin1.GetString(decrypted));
        using (var doc = PdfReader.Open(new MemoryStream(decrypted), PdfDocumentOpenMode.Modify)) // editable as a plain file
            Assert.Equal(1, doc.PageCount);
        // The file's own state stays what the Security view shows (read from the bytes on disk).
        var info = _sut.ReadSecurityInfo(file);
        Assert.False(info.RequiresOpenPassword);
        if (name != "aes256-objstm") // PDFsharp can't read that one at all: its state is unknown, as before
        {
            Assert.True(info.IsEncrypted);
            Assert.False(info.Permissions.HasFlag(PdfPermissions.Copy));
        }
    }

    // Only files PDFsharp would misread are rewritten: every other file is used as it is, as before.
    [Fact]
    public async Task EveryOtherFile_IsNotRewritten()
    {
        var plain = PdfFixtureBuilder.Create(1);
        var options = new PdfEncryptionOptions { OwnerPassword = "owner456", PermitPrint = true };
        var appPermissionsOnly = await _sut.EncryptAsync(plain, options); // /Encrypt indirect: PDFsharp decrypts it
        var appWithPassword = await _sut.EncryptAsync(plain, new PdfEncryptionOptions { UserPassword = "u", OwnerPassword = "o" });
        byte[] damaged = [.. "%PDF-1.7\n%garbage, no trailer"u8];

        foreach (var pdf in new[] { plain, appPermissionsOnly, appWithPassword, OtherProducerPdfs.Plain, OtherProducerPdfs.RestrictedPage,
                     OtherProducerPdfs.Aes256, OtherProducerPdfs.Aes256ObjectStreams, damaged })
            Assert.Null(await _sut.DecryptPermissionsOnlyAsync(pdf));
        Assert.True(_sut.ReadSecurityInfo(appPermissionsOnly).IsEncrypted); // still a permissions-only file
    }

    // ── Signatures of a permissions-only file: they cover the encrypted file, not the decrypted copy ──────────────────

    /// <summary><paramref name="file"/> (MuPDF, direct /Encrypt) signed the way a signing tool that keeps the encryption
    /// does: an incremental update with the signature field (no strings but /Contents, which is never encrypted) and the
    /// same direct /Encrypt in its trailer. Detached PKCS#7 over the file's byte ranges.</summary>
    private static byte[] SignedEncrypted(byte[] file, X509Certificate2 cert)
    {
        var text = Encoding.Latin1.GetString(file);
        var at = text.LastIndexOf("/Encrypt", StringComparison.Ordinal) + "/Encrypt".Length;
        var encrypt = text[at..DictionaryEnd(text, at)];
        var id = Regex.Match(text, @"/ID\s*\[[^\]]*\]").Value;
        var size = int.Parse(Regex.Matches(text, @"/Size (\d+)")[^1].Groups[1].Value);
        var prev = Regex.Match(text, @"startxref\s+(\d+)\s+%%EOF\s*$").Groups[1].Value;
        int sigObj = size, fieldObj = size + 1;

        var update = new StringBuilder();
        long Offset() => file.Length + update.Length;
        var catalogAt = Offset();
        update.Append($"1 0 obj\n<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[{fieldObj} 0 R]/SigFlags 3>>>>\nendobj\n");
        var fieldAt = Offset();
        update.Append($"{fieldObj} 0 obj\n<</FT/Sig/V {sigObj} 0 R>>\nendobj\n");
        var sigAt = Offset();
        const string placeholder = "[0000000000 0000000000 0000000000 0000000000]";
        update.Append($"{sigObj} 0 obj\n<</Type/Sig/Filter/Adobe.PPKLite/SubFilter/adbe.pkcs7.detached/ByteRange{placeholder}/Contents<");
        var contentsAt = Offset() - 1; // the '<'
        update.Append('0', 8192).Append(">>>\nendobj\n");
        var contentsEnd = contentsAt + 8192 + 2; // after the '>'
        var xrefAt = Offset();
        update.Append($"xref\n0 2\n0000000000 65535 f \n{catalogAt:D10} 00000 n \n{sigObj} 2\n{sigAt:D10} 00000 n \n{fieldAt:D10} 00000 n \n");
        update.Append($"trailer\n<</Size {size + 2}/Root 1 0 R/Prev {prev}{id}/Encrypt{encrypt}>>\nstartxref\n{xrefAt}\n%%EOF\n");

        var signed = file.Concat(Encoding.Latin1.GetBytes(update.ToString())).ToArray();
        var range = $"[{0:D10} {contentsAt:D10} {contentsEnd:D10} {signed.Length - contentsEnd:D10}]";
        var rangeAt = Encoding.Latin1.GetString(signed).LastIndexOf(placeholder, StringComparison.Ordinal);
        Encoding.Latin1.GetBytes(range).CopyTo(signed, rangeAt);

        var covered = signed[..(int)contentsAt].Concat(signed[(int)contentsEnd..]).ToArray();
        var cms = new SignedCms(new ContentInfo(covered), detached: true);
        cms.ComputeSignature(new CmsSigner(cert));
        Encoding.Latin1.GetBytes(Convert.ToHexString(cms.Encode())).CopyTo(signed, contentsAt + 1);
        return signed;
    }

    /// <summary>Index just past the dictionary that starts at <paramref name="at"/> ("&lt;&lt;"), hex strings skipped.</summary>
    private static int DictionaryEnd(string text, int at)
    {
        var depth = 0;
        var i = at;
        do
        {
            if (string.CompareOrdinal(text, i, "<<", 0, 2) == 0) { depth++; i += 2; }
            else if (text[i] == '<') i = text.IndexOf('>', i) + 1;
            else if (string.CompareOrdinal(text, i, ">>", 0, 2) == 0) { depth--; i += 2; }
            else i++;
        } while (depth > 0);
        return i;
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Restricted Signer, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    [Fact]
    public async Task ASignedPermissionsOnlyFile_IsVerifiedAgainstTheFileAsRead_NotItsDecryptedCopy()
    {
        var signer = new PdfSignatureService(new HttpClient());
        var file = SignedEncrypted(OtherProducerPdfs.RestrictedAes256, SelfSigned());
        Assert.False(_sut.ReadSecurityInfo(file).RequiresOpenPassword); // opens without a prompt
        var copy = await _sut.DecryptPermissionsOnlyAsync(file);
        Assert.NotNull(copy); // what the session works on

        // The copy has other byte offsets: checked on its own, the untouched signature would read as altered.
        Assert.All(await signer.VerifyAsync(copy), s => Assert.False(s.IntegrityOk));

        var verified = Assert.Single(await signer.VerifyAsync(copy, default, signedFile: file));
        Assert.True(verified.IntegrityOk);
        Assert.True(verified.CoversWholeDocument);
        Assert.Equal("Restricted Signer", verified.SignerName);
        var summary = await signer.SummarizeAsync(copy, default, signedFile: file);
        Assert.NotNull(summary);
        Assert.Equal(1, summary.Count);
        Assert.Equal(SignatureState.CertificateNotTrusted, summary.State); // intact, self-signed certificate

        // A copy that lost the signature fields says so instead of "no signatures".
        var unsigned = await _sut.DecryptPermissionsOnlyAsync(OtherProducerPdfs.RestrictedAes256);
        await Assert.ThrowsAsync<InvalidDataException>(() => signer.VerifyAsync(unsigned!, default, signedFile: file));
        await Assert.ThrowsAsync<InvalidDataException>(() => signer.SummarizeAsync(unsigned!, default, signedFile: file));
    }

    // A file that needs its open password: the same, its copy being the one DecryptAsync gives with the password.
    [Fact]
    public async Task ASignedFileWithAnOpenPassword_IsVerifiedAgainstTheFileAsRead()
    {
        var signer = new PdfSignatureService(new HttpClient());
        var file = SignedEncrypted(OtherProducerPdfs.Aes256, SelfSigned());
        Assert.True(_sut.ReadSecurityInfo(file).RequiresOpenPassword);
        var copy = await _sut.DecryptAsync(file, OtherProducerPdfs.OpenPassword);

        var verified = Assert.Single(await signer.VerifyAsync(copy, default, signedFile: file));
        Assert.True(verified.IntegrityOk);
        Assert.True(verified.CoversWholeDocument);
    }

    // The three outcomes of the PDFium password check.
    [Fact]
    public void TheCheck_ReportsRefusedPasswordOpensAndFailure()
    {
        Assert.Equal(PdfiumRenderer.PasswordCheck.PasswordRefused, PdfiumRenderer.CheckPassword(OtherProducerPdfs.Aes256, null));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Opens, PdfiumRenderer.CheckPassword(OtherProducerPdfs.Aes256, OtherProducerPdfs.OpenPassword));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Failed, PdfiumRenderer.CheckPassword("%PDF-1.7\n%garbage, no trailer"u8.ToArray(), null));
    }
}
