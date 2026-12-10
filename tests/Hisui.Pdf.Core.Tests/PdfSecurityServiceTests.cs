using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Security;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfSecurityServiceTests
{
    private readonly PdfSecurityService _sut = new();

    private static readonly PdfEncryptionOptions DefaultOptions = new()
    {
        UserPassword = "user123",
        OwnerPassword = "owner456",
    };

    [Fact]
    public void IsEncrypted_OnPlainPdf_ReturnsFalse()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        Assert.False(_sut.IsEncrypted(pdf));
    }

    [Fact]
    public async Task IsEncrypted_OnEncryptedPdf_ReturnsTrue()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var encrypted = await _sut.EncryptAsync(pdf, DefaultOptions);
        Assert.True(_sut.IsEncrypted(encrypted));
    }

    // Opening a file awaits this instead of parsing the whole PDF on the UI thread.
    [Fact]
    public async Task IsEncryptedAsync_AgreesWithIsEncrypted()
    {
        var plain = PdfFixtureBuilder.Create(1);
        var encrypted = await _sut.EncryptAsync(plain, DefaultOptions);

        Assert.False(await _sut.IsEncryptedAsync(plain));
        Assert.True(await _sut.IsEncryptedAsync(encrypted));
    }

    [Fact]
    public async Task IsEncryptedAsync_CancelledBeforeStart_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.IsEncryptedAsync(PdfFixtureBuilder.Create(1), cts.Token));
    }

    [Fact]
    public async Task EncryptAsync_ProducesValidPdf()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var result = await _sut.EncryptAsync(pdf, DefaultOptions);
        Assert.True(result[0] == '%' && result[1] == 'P' && result[2] == 'D' && result[3] == 'F');
    }

    [Fact]
    public async Task DecryptAsync_RoundTrip_ProducesPlainPdf()
    {
        var original = PdfFixtureBuilder.Create(2);
        var encrypted = await _sut.EncryptAsync(original, DefaultOptions);
        var decrypted = await _sut.DecryptAsync(encrypted, DefaultOptions.UserPassword);
        Assert.False(_sut.IsEncrypted(decrypted));
    }

    [Fact]
    public async Task EncryptDecrypt_RoundTrip_PreservesPageCount()
    {
        const int pages = 3;
        var original = PdfFixtureBuilder.Create(pages);
        var encrypted = await _sut.EncryptAsync(original, DefaultOptions);
        var decrypted = await _sut.DecryptAsync(encrypted, DefaultOptions.OwnerPassword);

        using var doc = PdfReader.Open(new MemoryStream(decrypted), PdfDocumentOpenMode.Import);
        Assert.Equal(pages, doc.PageCount);
    }

    // ── Separate open / permissions passwords, per-permission flags ──────────────

    private static PdfEncryptionOptions Restricted(string user, string owner) => new()
    {
        UserPassword = user,
        OwnerPassword = owner,
        PermitPrint = true,
        PermitFullQualityPrint = false,
        PermitAnnotations = false,
        PermitFormsFill = true,
        PermitExtractContent = false,
        PermitModifyDocument = false,
        PermitAssembleDocument = true,
    };

    [Fact]
    public async Task Encrypt_WritesAes256Revision6_WithTheChosenPermissions()
    {
        var encrypted = await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), Restricted("user123", "owner456"));

        var info = _sut.ReadSecurityInfo(encrypted, "user123");
        Assert.True(info.Known);
        Assert.True(info.IsEncrypted);
        Assert.True(info.RequiresOpenPassword);
        Assert.Equal(PdfEncryptionMethod.Aes256, info.Method);
        Assert.Equal(5, info.Version);
        Assert.Equal(6, info.Revision);
        Assert.Equal(256, info.KeyLengthBits);
        Assert.Equal("Standard", info.Handler);
        // Accessibility extraction is always granted: PDFsharp sets bit 10 on every file it encrypts.
        Assert.Equal(PdfPermissions.Print | PdfPermissions.FillForms | PdfPermissions.Assemble | PdfPermissions.AccessibilityExtract, info.Permissions);
        // The owner password reads the same state.
        Assert.Equal(info, _sut.ReadSecurityInfo(encrypted, "owner456"));
    }

    [Fact]
    public async Task Encrypt_TheOpenPasswordGivesUserAccess_ThePermissionsPasswordOwnerAccess()
    {
        var encrypted = await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), Restricted("user123", "owner456"));

        using (var owner = PdfReader.Open(new MemoryStream(encrypted), "owner456", PdfDocumentOpenMode.Modify))
            Assert.Equal(1, owner.PageCount);
        // PDFsharp refuses changes with the open password only: it is not the permissions password.
        Assert.Throws<PdfReaderException>(() => PdfReader.Open(new MemoryStream(encrypted), "user123", PdfDocumentOpenMode.Modify));
        Assert.Throws<PdfReaderException>(() => PdfReader.Open(new MemoryStream(encrypted), "wrong", PdfDocumentOpenMode.Import));
    }

    [Fact]
    public async Task Encrypt_NoPrinting_AlsoWithholdsHighQualityPrinting()
    {
        var options = new PdfEncryptionOptions { UserPassword = "u", OwnerPassword = "o", PermitPrint = false, PermitFullQualityPrint = true };
        var info = _sut.ReadSecurityInfo(await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), options), "u");
        Assert.Equal(0u, info.RawPermissions!.Value & 0x804u);
        Assert.False(info.Permissions.HasFlag(PdfPermissions.Print));
        Assert.False(info.Permissions.HasFlag(PdfPermissions.HighQualityPrint));
    }

    [Fact]
    public async Task Encrypt_OpenPasswordOnly_GrantsEverything()
    {
        var encrypted = await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), new PdfEncryptionOptions { UserPassword = "u" });
        var info = _sut.ReadSecurityInfo(encrypted, "u");
        Assert.True(info.RequiresOpenPassword);
        Assert.Equal(PdfPermissions.All, info.Permissions);
    }

    [Fact]
    public async Task Encrypt_PermissionsOnly_OpensWithoutAPassword_AndStatesItsRestrictions()
    {
        var encrypted = await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), Restricted("", "owner456"));

        var info = _sut.ReadSecurityInfo(encrypted);
        Assert.True(info.IsEncrypted);
        Assert.False(info.RequiresOpenPassword);
        Assert.Equal(PdfEncryptionMethod.Aes256, info.Method);
        Assert.False(info.Permissions.HasFlag(PdfPermissions.Copy));
        Assert.False(info.Permissions.HasFlag(PdfPermissions.Modify));
    }

    [Theory]
    [InlineData("", "", PdfEncryptionProblem.NoPassword)]
    [InlineData("u", "", PdfEncryptionProblem.OwnerPasswordRequired)]
    [InlineData("same", "same", PdfEncryptionProblem.OwnerPasswordSameAsUser)]
    public async Task Encrypt_RefusesOptionsThatWouldNotProtect_WithoutNamingThePassword(string user, string owner, PdfEncryptionProblem problem)
    {
        var options = Restricted(user, owner);
        Assert.Equal(problem, options.Validate());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => _sut.EncryptAsync(PdfFixtureBuilder.Create(1), options));
        if (user.Length > 0) Assert.DoesNotContain(user, error.Message);
    }

    [Fact]
    public void Validate_AcceptsAnOpenPasswordAlone_AndRestrictionsWithADifferentOwnerPassword()
    {
        Assert.Equal(PdfEncryptionProblem.None, new PdfEncryptionOptions { UserPassword = "u" }.Validate());
        Assert.Equal(PdfEncryptionProblem.None, new PdfEncryptionOptions { OwnerPassword = "o" }.Validate());
        Assert.Equal(PdfEncryptionProblem.None, Restricted("", "o").Validate());
        Assert.Equal(PdfEncryptionProblem.None, Restricted("u", "o").Validate());
        Assert.False(new PdfEncryptionOptions().RestrictsAnything);
    }

    // ── Reading the state of files written by other tools ─────────────────────

    [Theory]
    [InlineData(PdfDefaultEncryption.V1, PdfEncryptionMethod.Rc4With40Bits, 1, 2, 40)]
    [InlineData(PdfDefaultEncryption.V2With128Bits, PdfEncryptionMethod.Rc4, 2, 3, 128)]
    [InlineData(PdfDefaultEncryption.V4UsingRC4, PdfEncryptionMethod.Rc4, 4, 4, 128)]
    [InlineData(PdfDefaultEncryption.V4UsingAES, PdfEncryptionMethod.Aes128, 4, 4, 128)]
    public void ReadSecurityInfo_DescribesOlderHandlers(PdfDefaultEncryption encryption, PdfEncryptionMethod method, int v, int r, int bits)
    {
        var pdf = EncryptWithPdfSharp(encryption, s => { s.PermitExtractContent = false; s.PermitPrint = true; });

        var info = _sut.ReadSecurityInfo(pdf, "u");

        Assert.Equal(method, info.Method);
        Assert.Equal(v, info.Version);
        Assert.Equal(r, info.Revision);
        Assert.Equal(bits, info.KeyLengthBits);
        Assert.True(info.Permissions.HasFlag(PdfPermissions.Print));
        Assert.False(info.Permissions.HasFlag(PdfPermissions.Copy));
        if (r == 2) Assert.False(info.Permissions.HasFlag(PdfPermissions.AccessibilityExtract)); // follows copy in revision 2
    }

    [Fact]
    public void FromP_ReadsRevision2ExtendedPermissionsFromTheirBaseBits()
    {
        // Revision 2: bits 3-6 only.
        Assert.Equal(PdfPermissions.Print | PdfPermissions.HighQualityPrint, PdfSecurityInfo.FromP(0xFFFFFFC4, 2));
        Assert.Equal(PdfPermissions.Annotate | PdfPermissions.FillForms, PdfSecurityInfo.FromP(0xFFFFFFE0, 2) & (PdfPermissions.Annotate | PdfPermissions.FillForms));
        // Revision 3+: bit 12 without bit 3 grants no printing at all.
        Assert.False(PdfSecurityInfo.FromP(0xFFFFFFFB, 3).HasFlag(PdfPermissions.HighQualityPrint));
        Assert.Equal(PdfPermissions.All, PdfSecurityInfo.FromP(0xFFFFFFFC, 4));
        // Revision 3 on: bit 6 (annotate) also grants form filling; bit 9 grants it without bit 6.
        Assert.True(PdfSecurityInfo.FromP(0xFFFFFEFC, 4).HasFlag(PdfPermissions.FillForms)); // bit 9 clear, bit 6 set
        Assert.True(PdfSecurityInfo.FromP(0xFFFFFFDC, 4).HasFlag(PdfPermissions.FillForms)); // bit 6 clear, bit 9 set
        Assert.False(PdfSecurityInfo.FromP(0xFFFFFEDC, 4).HasFlag(PdfPermissions.FillForms)); // both clear
    }

    [Fact]
    public async Task ReadSecurityInfo_WithoutTheNeededPassword_SaysOnlyThatItIsNeeded_AndAWrongOneThrows()
    {
        var encrypted = await _sut.EncryptAsync(PdfFixtureBuilder.Create(1), DefaultOptions);

        var info = _sut.ReadSecurityInfo(encrypted);
        Assert.True(info.IsEncrypted);
        Assert.True(info.RequiresOpenPassword);
        Assert.False(info.Known);
        Assert.Throws<PdfReaderException>(() => _sut.ReadSecurityInfo(encrypted, "wrong"));
    }

    public static TheoryData<string> EncryptEntries() => new() { "/Filter", "/V", "/R", "/P", "/Length", "/StmF", "/CFM" };

    [Theory]
    [MemberData(nameof(EncryptEntries))]
    public void Describe_AnEncryptEntryOfTheWrongType_GivesAnUnknownState_NeverAnException(string key)
    {
        using var doc = new PdfSharp.Pdf.PdfDocument();
        var e = doc.SecurityHandler.Elements;
        var filter = new PdfSharp.Pdf.PdfDictionary(doc);
        filter.Elements["/CFM"] = new PdfSharp.Pdf.PdfName("/AESV3");
        var cf = new PdfSharp.Pdf.PdfDictionary(doc);
        cf.Elements["/StdCF"] = filter;
        e["/Filter"] = new PdfSharp.Pdf.PdfName("/Standard");
        e["/V"] = new PdfSharp.Pdf.PdfInteger(5);
        e["/R"] = new PdfSharp.Pdf.PdfInteger(6);
        e["/P"] = new PdfSharp.Pdf.PdfInteger(-4);
        e["/Length"] = new PdfSharp.Pdf.PdfInteger(256);
        e["/StmF"] = new PdfSharp.Pdf.PdfName("/StdCF");
        e["/CF"] = cf;
        var valid = PdfSecurityService.Describe(doc, requiresOpenPassword: false);
        Assert.True(valid.Known);
        Assert.Equal(PdfEncryptionMethod.Aes256, valid.Method);

        // A string, or a real where an integer is due: what a damaged or hostile /Encrypt dictionary holds.
        PdfSharp.Pdf.PdfItem wrong = key is "/R" or "/Length" ? new PdfSharp.Pdf.PdfReal(6.5) : new PdfSharp.Pdf.PdfString("x");
        if (key == "/CFM") filter.Elements[key] = wrong;
        else e[key] = wrong;
        var info = PdfSecurityService.Describe(doc, requiresOpenPassword: true);

        Assert.False(info.Known);
        Assert.True(info.IsEncrypted);
        Assert.True(info.RequiresOpenPassword);
    }

    [Fact]
    public async Task ReadSecurityInfo_AgreesWithIsEncrypted()
    {
        var plain = PdfFixtureBuilder.Create(1);
        var withPassword = await _sut.EncryptAsync(plain, DefaultOptions);
        var permissionsOnly = await _sut.EncryptAsync(plain, Restricted("", "owner456"));
        byte[] damaged = [.. "%PDF-1.7\n%garbage, no trailer"u8];

        foreach (var pdf in new[] { plain, withPassword, permissionsOnly, damaged })
            Assert.Equal(_sut.IsEncrypted(pdf), _sut.ReadSecurityInfo(pdf).RequiresOpenPassword);
        Assert.Equal(PdfSecurityInfo.NotEncrypted, _sut.ReadSecurityInfo(plain));
        Assert.False(_sut.ReadSecurityInfo(damaged).Known);
        Assert.False(_sut.ReadSecurityInfo(damaged).IsEncrypted);
    }

    // ── What the app does with a permissions-only file today (kept as it is) ──────

    [Fact]
    public async Task APermissionsOnlyFile_OpensWithoutAPrompt_AndAsItIsStaysEncrypted()
    {
        var permissionsOnly = await _sut.EncryptAsync(PdfFixtureBuilder.Create(2), Restricted("", "owner456"));

        // Open: no password prompt (IsEncrypted is false), the session holds the file's own (encrypted) bytes.
        Assert.False(_sut.IsEncrypted(permissionsOnly));
        var session = new PdfDocumentSession();
        session.AddSource(permissionsOnly, 2);
        var pages = new PdfPageService();

        // Saved unchanged: the bytes as they are, encryption and restrictions included.
        Assert.Same(permissionsOnly, await pages.BuildFromSessionAsync(session));

        // Saved after an edit: the in-place edit needs the owner password and is skipped, the page-import rebuild reads
        // with the empty open password and writes an unencrypted file (the restrictions are not carried over).
        session.Rotate(0, PageRotation.Clockwise90);
        var edited = await pages.BuildFromSessionAsync(session);
        Assert.False(_sut.ReadSecurityInfo(edited).IsEncrypted);
    }

    private static byte[] EncryptWithPdfSharp(PdfDefaultEncryption encryption, Action<PdfSecuritySettings> permissions)
    {
        using var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.Create(1)), PdfDocumentOpenMode.Modify);
        doc.SecurityHandler.SetEncryption(encryption);
        doc.SecuritySettings.UserPassword = "u";
        doc.SecuritySettings.OwnerPassword = "o";
        permissions(doc.SecuritySettings);
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }
}
