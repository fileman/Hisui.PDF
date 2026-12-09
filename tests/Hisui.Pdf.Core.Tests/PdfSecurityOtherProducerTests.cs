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

    // The check opens the file in PDFium once, outside the renderer's document cache.
    [Fact]
    public void TheCheck_LeavesNoDocumentOpen()
    {
        var renderer = new PdfiumRenderer();
        Assert.Equal(PdfiumRenderer.PasswordCheck.PasswordRefused, PdfiumRenderer.CheckPassword(OtherProducerPdfs.Aes256, null));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Opens, PdfiumRenderer.CheckPassword(OtherProducerPdfs.Aes256, OtherProducerPdfs.OpenPassword));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Failed, PdfiumRenderer.CheckPassword("%PDF-1.7\n%garbage, no trailer"u8.ToArray(), null));
        Assert.Equal(0, renderer.OpenDocumentCount);
    }
}
