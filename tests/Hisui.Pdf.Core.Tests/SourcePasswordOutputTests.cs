using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// A PDF made from the content of a file that needed an open password (an extract, a compressed copy, a report…) is
/// written with that same open password (<see cref="PdfSecurityService.EncryptWithSourcePasswordAsync"/>), and which
/// password applies when the content came from several files (<see cref="OutputPassword.Of"/>).
/// </summary>
public class SourcePasswordOutputTests
{
    // Throwaway test passwords.
    private const string Open = "src-open-7Qx";
    private const string Other = "src-other-4Kd";
    private const string Wrong = "not-the-one-9Zp";

    private readonly PdfSecurityService _sut = new();
    private readonly PdfiumRenderer _renderer = new();

    private static SourcePassword Source(PdfPermissions permissions = PdfPermissions.All) => new(Open, permissions);

    // ── The helper ───────────────────────────────────────────────────────────

    [Fact]
    public async Task TheOutput_NeedsTheOpenPassword_AndOpensWithIt_InBothEngines()
    {
        var plain = PdfFixtureBuilder.CreateWithText("Confidential", 2);

        var output = await _sut.EncryptWithSourcePasswordAsync(plain, Source(), TestContext.Current.CancellationToken);

        Assert.True(_sut.IsEncrypted(output));
        Assert.True(_sut.ReadSecurityInfo(output).RequiresOpenPassword);
        var info = _sut.ReadSecurityInfo(output, Open);
        Assert.Equal((PdfEncryptionMethod.Aes256, 5, 6), (info.Method, info.Version, info.Revision)); // the app's Protect: AES-256
        Assert.Equal(PdfiumRenderer.PasswordCheck.PasswordRefused, PdfiumRenderer.CheckPassword(output, null));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Opens, PdfiumRenderer.CheckPassword(output, Open));
    }

    [Fact]
    public async Task TheOutput_OpenedWithThePassword_HasTheSamePagesAndText()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PdfFixtureBuilder.CreateWithText("Confidential", 2);

        var output = await _sut.EncryptWithSourcePasswordAsync(plain, Source(), ct);
        var opened = await _sut.DecryptAsync(output, Open, ct);

        Assert.Equal(2, PageCount(opened));
        var text = await new PdfTextExtractor(_renderer).ExtractTextAsync(opened, null, ct);
        Assert.Contains("Confidential (p1)", text);
        Assert.Contains("Confidential (p2)", text);
        for (var i = 0; i < 2; i++)
            Assert.Equal((await _renderer.RenderPageAsync(plain, i, 72, ct)).Bgra, (await _renderer.RenderPageAsync(opened, i, 72, ct)).Bgra);
    }

    [Fact]
    public async Task AWrongPassword_IsRefused_WithoutNamingEitherPassword()
    {
        var output = await _sut.EncryptWithSourcePasswordAsync(PdfFixtureBuilder.Create(1), Source(), TestContext.Current.CancellationToken);

        var decrypt = await Assert.ThrowsAsync<PdfReaderException>(() => _sut.DecryptAsync(output, Wrong));
        var read = Assert.Throws<PdfReaderException>(() => _sut.ReadSecurityInfo(output, Wrong));
        Assert.Equal(PdfiumRenderer.PasswordCheck.PasswordRefused, PdfiumRenderer.CheckPassword(output, Wrong));
        foreach (var message in new[] { decrypt.Message, read.Message })
        {
            Assert.DoesNotContain(Open, message);
            Assert.DoesNotContain(Wrong, message);
        }
    }

    [Theory]
    [InlineData(PdfPermissions.All)]
    [InlineData(PdfPermissions.Print | PdfPermissions.HighQualityPrint)]
    [InlineData(PdfPermissions.Print | PdfPermissions.Copy | PdfPermissions.FillForms)]
    [InlineData(PdfPermissions.None)]
    public async Task TheFilesPermissions_AreKept(PdfPermissions permissions)
    {
        var output = await _sut.EncryptWithSourcePasswordAsync(PdfFixtureBuilder.Create(1), Source(permissions), TestContext.Current.CancellationToken);

        // PDFsharp always grants accessibility extraction (PDF 2.0 deprecates withholding it): not offered by Protect either.
        var read = _sut.ReadSecurityInfo(output, Open).Permissions;
        Assert.Equal(permissions & ~PdfPermissions.AccessibilityExtract, read & ~PdfPermissions.AccessibilityExtract);
    }

    [Fact]
    public async Task ThePermissionsPassword_IsNotTheOpenPassword()
    {
        var output = await _sut.EncryptWithSourcePasswordAsync(PdfFixtureBuilder.Create(1), Source(), TestContext.Current.CancellationToken);

        // PDFsharp opens for changes only with the permissions (owner) password: the open password is not it. (The file's
        // /O entry can't show more: revision 6 salts it at random, so it differs between writes even for one password.)
        var refused = Assert.Throws<PdfReaderException>(() => PdfReader.Open(new MemoryStream(output), Open, PdfDocumentOpenMode.Modify));
        Assert.DoesNotContain(Open, refused.Message);
    }

    [Fact]
    public void ThePermissionsPassword_IsNew_RandomAndLongEveryTime()
    {
        var made = Enumerable.Range(0, 50).Select(_ => PdfSecurityService.RandomOwnerPassword(Open)).ToList();

        Assert.Equal(made.Count, made.Distinct(StringComparer.Ordinal).Count()); // no constant, no repeat
        Assert.All(made, owner =>
        {
            Assert.Equal(43, owner.Length); // 256 bits as base64, padding dropped
            Assert.NotEqual(Open, owner);
        });
    }

    [Fact]
    public void EncryptionOptions_NeverShowTheirPasswords()
    {
        var options = new PdfEncryptionOptions { UserPassword = Open, OwnerPassword = Other, PermitPrint = false };

        var text = options.ToString();

        Assert.DoesNotContain(Open, text);
        Assert.DoesNotContain(Other, text);
        Assert.Contains("PermitPrint = False", text);
        Assert.Equal(options, options with { }); // equality still compares the passwords
        Assert.NotEqual(options, options with { UserPassword = Wrong });
    }

    [Fact]
    public void ASourcePassword_NeverShowsItsPassword()
    {
        Assert.DoesNotContain(Open, Source().ToString());
        Assert.DoesNotContain(Open, OutputPassword.Of([Source()]).ToString());
        var empty = Assert.Throws<ArgumentException>(() => new SourcePassword("", PdfPermissions.All));
        Assert.DoesNotContain(Open, empty.Message);
    }

    // ── Which password, for content from several files ───────────────────────

    [Fact]
    public void NoFileWithAPassword_GivesNone()
    {
        Assert.Same(OutputPassword.None, OutputPassword.Of([]));
        Assert.Same(OutputPassword.None, OutputPassword.Of([null, null]));
        Assert.Null(OutputPassword.None.Password);
    }

    [Fact]
    public void OnePasswordAmongEveryFile_IsUsed_WithThePermissionsTheyAllGrant()
    {
        var single = OutputPassword.Of([Source(PdfPermissions.Print | PdfPermissions.Copy), new SourcePassword(Open, PdfPermissions.Print | PdfPermissions.Annotate)]);

        Assert.Equal(OutputPasswordState.Single, single.State);
        Assert.Equal(Open, single.Password!.OpenPassword);
        Assert.Equal(PdfPermissions.Print, single.Password.Permissions);

        var one = Source(PdfPermissions.All);
        Assert.Same(one, OutputPassword.Of([one]).Password);
    }

    [Fact]
    public void DifferentPasswords_OrSomeFilesWithout_AreNotGuessed()
    {
        var different = OutputPassword.Of([Source(), new SourcePassword(Other, PdfPermissions.All)]);
        var some = OutputPassword.Of([Source(), null]);
        var someFirst = OutputPassword.Of([null, Source()]);

        foreach (var mixed in new[] { different, some, someFirst })
        {
            Assert.Equal(OutputPasswordState.Mixed, mixed.State);
            Assert.Null(mixed.Password);
        }
    }

    // ── Real write paths: what the app writes, then protected ────────────────

    [Fact]
    public async Task ExtractedPages_OfAFileWithAnOpenPassword_AreWrittenWithIt()
    {
        var ct = TestContext.Current.CancellationToken;
        // The source as the app opens it: protected by the app's own Protect, read with its open password.
        var file = await _sut.EncryptAsync(PdfFixtureBuilder.CreateWithText("Secret", 3),
            new PdfEncryptionOptions { UserPassword = Open, OwnerPassword = Other, PermitExtractContent = false }, ct);
        var info = await _sut.ReadSecurityInfoAsync(file, Open, ct);
        var session = await _sut.DecryptAsync(file, Open, ct);

        var extracted = await new PdfPageService().ExtractPagesAsync(session, [2, 0], ct);
        var output = await _sut.EncryptWithSourcePasswordAsync(extracted, new SourcePassword(Open, info.Permissions), ct);

        Assert.True(_sut.IsEncrypted(output));
        Assert.Equal(info.Permissions, _sut.ReadSecurityInfo(output, Open).Permissions); // copying still withheld
        Assert.False(_sut.ReadSecurityInfo(output, Open).Permissions.HasFlag(PdfPermissions.Copy));
        var opened = await _sut.DecryptAsync(output, Open, ct);
        Assert.Equal(2, PageCount(opened));
        var text = await new PdfTextExtractor(_renderer).ExtractTextAsync(opened, null, ct);
        Assert.Contains("Secret (p3)", text);
        Assert.Contains("Secret (p1)", text);
        Assert.DoesNotContain("Secret (p2)", text);
        await Assert.ThrowsAsync<PdfReaderException>(() => _sut.DecryptAsync(output, Wrong, ct));
    }

    [Fact]
    public async Task AComparisonReport_OfAFileWithAnOpenPassword_IsWrittenWithIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var older = PdfFixtureBuilder.CreateWithText("Alpha", 2);
        var newer = PdfFixtureBuilder.CreateWithText("Beta", 2);
        var comparer = new PdfVisualComparer(_renderer, new PdfTextExtractor(_renderer), _renderer);
        var differences = new List<PageComparison>();
        await foreach (var page in comparer.CompareAsync(older, newer, null, ct))
            if (page.IsDifference) differences.Add(page);
        Assert.NotEmpty(differences);
        using var report = new MemoryStream();
        await comparer.WriteReportAsync(older, newer, differences,
            new VisualCompareReportText("Comparison", ["a → b"], "Older", "Newer", "Not in older", "Not in newer", "{0} more",
                d => $"{d.Kind}", _ => []), report, null, ct);
        var plain = report.ToArray();

        var output = await _sut.EncryptWithSourcePasswordAsync(plain, Source(), ct);

        Assert.True(_sut.IsEncrypted(output));
        var opened = await _sut.DecryptAsync(output, Open, ct);
        Assert.Equal(PageCount(plain), PageCount(opened));
        Assert.Equal((await _renderer.RenderPageAsync(plain, 1, 50, ct)).Bgra, (await _renderer.RenderPageAsync(opened, 1, 50, ct)).Bgra);
        await Assert.ThrowsAsync<PdfReaderException>(() => _sut.DecryptAsync(output, Wrong, ct));
    }

    [Fact]
    public async Task ACompressedCopy_OfAnotherProducersProtectedFile_IsWrittenWithItsPassword()
    {
        var ct = TestContext.Current.CancellationToken;
        // MuPDF's AES-256 file (the /Encrypt PDFsharp does not apply): opened through PDFium's decrypted copy.
        var file = OtherProducerPdfs.Aes256;
        var info = await _sut.ReadSecurityInfoAsync(file, OtherProducerPdfs.OpenPassword, ct);
        var session = await _sut.DecryptAsync(file, OtherProducerPdfs.OpenPassword, ct);

        var compressed = await new PdfOptimizer().OptimizeAsync(session, null, ct);
        var output = await _sut.EncryptWithSourcePasswordAsync(compressed, new SourcePassword(OtherProducerPdfs.OpenPassword, info.Permissions), ct);

        Assert.True(_sut.IsEncrypted(output));
        Assert.Equal(PdfiumRenderer.PasswordCheck.Opens, PdfiumRenderer.CheckPassword(output, OtherProducerPdfs.OpenPassword));
        Assert.Equal(PdfiumRenderer.PasswordCheck.PasswordRefused, PdfiumRenderer.CheckPassword(output, Wrong));
        var opened = await _sut.DecryptAsync(output, OtherProducerPdfs.OpenPassword, ct);
        Assert.Equal((await _renderer.RenderPageAsync(compressed, 0, 72, ct)).Bgra, (await _renderer.RenderPageAsync(opened, 0, 72, ct)).Bgra);
    }

    [Fact]
    public async Task ACopyWithNewProperties_IsWrittenWithThePassword()
    {
        var ct = TestContext.Current.CancellationToken;
        var metadata = new PdfMetadataService();
        var updated = await metadata.WriteAsync(PdfFixtureBuilder.Create(1), new Hisui.Pdf.Core.Model.PdfMetadata { Title = "Quarterly" }, ct);

        var output = await _sut.EncryptWithSourcePasswordAsync(updated, Source(), ct);

        Assert.True(_sut.IsEncrypted(output));
        using (var read = PdfReader.Open(new MemoryStream(output), Open, PdfDocumentOpenMode.Import))
            Assert.Equal("Quarterly", read.Info.Title); // in the file, as a viewer reads it
        Assert.Equal("Quarterly", (await metadata.ReadAsync(await _sut.DecryptAsync(output, Open, ct), ct)).Title); // and reopened here
    }

    // ── Reopened with the open password only: whole ─────────────────────────

    public static TheoryData<string> OpenPasswordOnlyFiles() => new() { "protect-restricted", "derived" };

    /// <summary>A file whose permissions password the user does not have (Protect with a restriction, or a PDF written from
    /// a password-protected document: random permissions password), opened with its open password: the working copy keeps
    /// form fields and values, annotations, properties and XMP, bookmarks, attachments and the pages as they look
    /// (PDFium's decrypted copy; PDFsharp's page rebuild dropped all but the pages).</summary>
    [Theory]
    [MemberData(nameof(OpenPasswordOnlyFiles))]
    public async Task AFileOpenedWithItsOpenPasswordOnly_KeepsEverything(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var rich = await RichAsync(ct);
        var file = kind == "derived"
            ? await _sut.EncryptWithSourcePasswordAsync(rich, Source(), ct)
            : await _sut.EncryptAsync(rich, new PdfEncryptionOptions { UserPassword = Open, OwnerPassword = Other, PermitPrint = false }, ct);
        Assert.Throws<PdfReaderException>(() => PdfReader.Open(new MemoryStream(file), Open, PdfDocumentOpenMode.Modify)); // not the owner's

        var opened = await _sut.DecryptAsync(file, Open, ct);

        Assert.False(_sut.IsEncrypted(opened));
        Assert.Equal(20, PdfSecurityService.HeaderVersion(file)); // PDFsharp's AES-256 makes it PDF 2.0
        Assert.Equal(20, PdfSecurityService.HeaderVersion(opened)); // PDFium alone would write "%PDF-1.0"
        Assert.Equal(await DescribeAsync(rich, ct), await DescribeAsync(opened, ct));
        for (var i = 0; i < 2; i++)
            Assert.Equal((await _renderer.RenderPageAsync(rich, i, 72, ct)).Bgra, (await _renderer.RenderPageAsync(opened, i, 72, ct)).Bgra);
        using var editable = PdfReader.Open(new MemoryStream(opened), PdfDocumentOpenMode.Modify); // the tools can change it
        await Assert.ThrowsAsync<PdfReaderException>(() => _sut.DecryptAsync(file, Wrong, ct));
    }

    [Fact]
    public async Task AFileOpenedWithItsPermissionsPassword_StillKeepsEverything()
    {
        var ct = TestContext.Current.CancellationToken;
        var rich = await RichAsync(ct);
        var file = await _sut.EncryptAsync(rich, new PdfEncryptionOptions { UserPassword = Open, OwnerPassword = Other, PermitPrint = false }, ct);

        Assert.Equal(await DescribeAsync(rich, ct), await DescribeAsync(await _sut.DecryptAsync(file, Other, ct), ct));
    }

    /// <summary>Two pages of text with a filled text field, a rectangle comment, a title and author (also in the XMP
    /// PDFsharp writes from them), a bookmark and an attached file, made by the app's own services.</summary>
    private static async Task<byte[]> RichAsync(CancellationToken ct)
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Rich", 2);
        var forms = new PdfFormService(new PdfiumRenderer());
        pdf = await forms.AddFieldAsync(pdf, 0, new PdfRect(0.1, 0.5, 0.5, 0.55), PdfFormFieldType.Text, "customer", null, ct);
        pdf = await forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["customer"] = "ACME" }, ct);
        pdf = await new PdfAnnotationService().AddRectangleAsync(pdf, 1, new PdfRect(0.2, 0.2, 0.4, 0.4), "#FF0000", null, 2.0, "rect-1", ct);
        pdf = await new PdfMetadataService().WriteAsync(pdf, new Hisui.Pdf.Core.Model.PdfMetadata { Title = "Rich title", Author = "Rich author" }, ct);
        pdf = await new PdfNavigationService().WriteOutlineAsync(pdf, [new PdfBookmark("Chapter", 1)], ct);
        return await new PdfAttachmentService().AddAsync(pdf, "note.txt", "attached"u8.ToArray(), null, null, ct);
    }

    /// <summary>What <see cref="RichAsync"/> put in a document, as the app's services read it back.</summary>
    private static async Task<string> DescribeAsync(byte[] pdf, CancellationToken ct)
    {
        var fields = await new PdfFormService(new PdfiumRenderer()).ReadFieldsAsync(pdf, ct);
        var placed = await new PdfAnnotationService().ReadAllPlacedAsync(pdf, ct);
        var meta = await new PdfMetadataService().ReadAsync(pdf, ct);
        var outline = await new PdfNavigationService().ReadOutlineAsync(pdf, ct);
        var attachments = await new PdfAttachmentService().ListAsync(pdf, ct);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var xmp = doc.Internals.Catalog.Elements.GetDictionary("/Metadata")?.Stream?.UnfilteredValue;
        var described = $"pages={doc.PageCount} fields=[{string.Join(",", fields.Select(f => f.Name + "=" + f.Value))}] " +
            $"comments=[{string.Join(",", placed.SelectMany((p, i) => p.Select(a => $"{i}:{a.Id}")))}] title={meta.Title} author={meta.Author} " +
            $"outline=[{string.Join(",", outline.Select(b => b.Title + "@" + b.PageIndex))}] attachments=[{string.Join(",", attachments.Select(a => a.DisplayName))}] " +
            $"xmpTitle={xmp is not null && Encoding.UTF8.GetString(xmp).Contains("Rich title")}";
        Assert.Contains("customer=ACME", described); // the fixture itself has them all
        Assert.Contains("1:rect-1", described);
        Assert.Contains("xmpTitle=True", described);
        return described;
    }

    private static int PageCount(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return doc.PageCount;
    }

    // ── The file's version through PDFium's decrypted copy ───────────────────

    [Theory]
    [InlineData("%PDF-2.0\n1 0 obj", 20)]
    [InlineData("%PDF-1.7\r%\u00e2\u00e3", 17)]
    [InlineData("junk before it\r\n%PDF-1.4\n", 14)]
    [InlineData("%PDF-2.1\n", 21)] // read as written; whether it is kept is KeepVersion's call
    [InlineData("%PDF-x.7\n", null)]
    [InlineData("%PDF-17\n", null)]
    [InlineData("%PDF-1.", null)]
    [InlineData("no header at all", null)]
    [InlineData("", null)]
    public void TheHeadersVersion_IsReadAsWritten(string start, int? expected)
    {
        Assert.Equal(expected, PdfSecurityService.HeaderVersion(Encoding.Latin1.GetBytes(start)));
    }

    [Theory]
    [InlineData(20, 10, 20)]
    [InlineData(17, 10, 17)]
    [InlineData(14, 17, 17)] // never lowered
    [InlineData(21, 10, 10)] // not a PDF version: left as it is
    [InlineData(19, 10, 10)] // PDFsharp would take it, but there is no PDF 1.9
    [InlineData(99, 10, 10)]
    [InlineData(null, 10, 10)]
    public void OnlyAKnownHigherVersion_IsKept(int? fileVersion, int copyVersion, int expected)
    {
        // As PDFium's copy is read: its header gives the version (PDFsharp's setter itself refuses 1.0).
        var copy = WithHeader(PdfFixtureBuilder.Create(1), $"%PDF-{copyVersion / 10}.{copyVersion % 10}");
        using var doc = PdfReader.Open(new MemoryStream(copy), PdfDocumentOpenMode.Modify);
        Assert.Equal(copyVersion, doc.Version);

        PdfSecurityService.KeepVersion(doc, fileVersion);

        Assert.Equal(expected, doc.Version);
    }

    public static TheoryData<string, string> OddHeaders() => new()
    {
        { "user-password", "%PDF-2.1" }, { "user-password", "%PDF-9.9" }, { "user-password", "%PDF-1.9" },
        { "other-producer", "%PDF-2.1" }, { "other-producer", "%PDF-9.9" },
        { "permissions-only", "%PDF-2.1" }, { "permissions-only", "%PDF-9.9" },
    };

    /// <summary>A file whose header states a version PDFsharp can't take (or no PDF version at all) still decrypts on each
    /// PDFium path as it did before the version was kept: whole (not the pages-only rebuild), and with the version PDFium's
    /// copy has (KeepVersion leaves it).</summary>
    [Theory]
    [MemberData(nameof(OddHeaders))]
    public async Task AnOddHeader_NeverFailsTheDecrypt(string path, string header)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] input, decrypted;
        string password;
        switch (path)
        {
            case "user-password":
                var titled = await new PdfMetadataService().WriteAsync(PdfFixtureBuilder.CreateWithText("Odd", 2),
                    new Hisui.Pdf.Core.Model.PdfMetadata { Title = "Odd title" }, ct);
                (input, password) = (WithHeader(await _sut.EncryptWithSourcePasswordAsync(titled, Source(), ct), header), Open);
                decrypted = await _sut.DecryptAsync(input, password, ct);
                Assert.Equal(2, PageCount(decrypted));
                Assert.Equal("Odd title", (await new PdfMetadataService().ReadAsync(decrypted, ct)).Title); // PDFium's copy, not the rebuild
                break;
            case "other-producer":
                (input, password) = (WithHeader(OtherProducerPdfs.Aes256, header), OtherProducerPdfs.OpenPassword);
                decrypted = await _sut.DecryptAsync(input, password, ct);
                Assert.Equal(1, PageCount(decrypted));
                break;
            default:
                (input, password) = (WithHeader(OtherProducerPdfs.RestrictedAes256, header), "");
                decrypted = (await _sut.DecryptPermissionsOnlyAsync(input, ct))!;
                Assert.NotNull(decrypted); // not null: the blank-page fallback (bytes as they are) is not taken
                Assert.Contains("Restricted", await new PdfTextExtractor(_renderer).ExtractTextAsync(decrypted, null, ct));
                break;
        }
        Assert.False(_sut.IsEncrypted(decrypted));
        Assert.Equal(PdfSecurityService.HeaderVersion(PdfiumRenderer.SaveWithoutSecurity(input, password)!), PdfSecurityService.HeaderVersion(decrypted));
    }

    /// <summary><paramref name="pdf"/> with its "%PDF-x.y" header replaced by <paramref name="header"/> (same length: no
    /// offset moves).</summary>
    private static byte[] WithHeader(byte[] pdf, string header)
    {
        var copy = (byte[])pdf.Clone();
        var at = copy.AsSpan().IndexOf("%PDF-"u8);
        Assert.True(at >= 0 && header.Length == 8);
        Encoding.ASCII.GetBytes(header).CopyTo(copy, at);
        return copy;
    }

    // ── Conformance outputs ──────────────────────────────────────────────────

    /// <summary>A PDF 2.0 output (the only conversion target the app encrypts) keeps its version header, and checked again
    /// once opened with the password, has the issues the conversion reported on the bytes before encryption.</summary>
    [Fact]
    public async Task APdf20Output_WrittenWithThePassword_StaysPdf20_WithTheSameVerdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var conformance = new PdfConformanceService(new PdfFormService(new PdfiumRenderer()));
        var (converted, report) = await conformance.ConvertAsync(PdfFixtureBuilder.CreateWithText("Versioned", 2), PdfProfile.Pdf20, new ConversionOptions(), ct);

        var output = await _sut.EncryptWithSourcePasswordAsync(converted, Source(), ct);

        Assert.StartsWith("%PDF-2.0", Encoding.ASCII.GetString(output, 0, 8));
        using (var read = PdfReader.Open(new MemoryStream(output), Open, PdfDocumentOpenMode.Import))
            Assert.Equal(20, read.Version);
        var again = await conformance.CheckAsync(await _sut.DecryptAsync(output, Open, ct), PdfProfile.Pdf20, ct);
        Assert.Equal(Issues(report), Issues(again));
    }

    /// <summary>Why a PDF/UA-1 output is not encrypted (MainViewModel.CanBeEncrypted): its identification is patched into
    /// the XMP packet after the save, and an encrypting save writes PDFsharp's own packet without it.</summary>
    [Fact]
    public async Task APdfUaOutput_WouldLoseItsIdentification_IfEncrypted()
    {
        var ct = TestContext.Current.CancellationToken;
        var conformance = new PdfConformanceService(new PdfFormService(new PdfiumRenderer()));
        var (converted, report) = await conformance.ConvertAsync(PdfFixtureBuilder.CreateWithText("Accessible", 1), PdfProfile.PdfUA1,
            new ConversionOptions { Title = "Accessible" }, ct);
        Assert.DoesNotContain(report.Issues, i => i.Code == "Xmp");
        using (var plain = PdfReader.Open(new MemoryStream(converted), PdfDocumentOpenMode.Import))
            Assert.Contains("pdfuaid:part", Xmp(plain));

        var output = await _sut.EncryptWithSourcePasswordAsync(converted, Source(), ct);

        using var read = PdfReader.Open(new MemoryStream(output), Open, PdfDocumentOpenMode.Import);
        Assert.DoesNotContain("pdfuaid:part", Xmp(read));
    }

    private static string Issues(ConformanceReport report) =>
        string.Join("; ", report.Issues.Select(i => $"{i.Severity} {i.Code} {i.Detail}"));

    private static string Xmp(PdfDocument doc) =>
        doc.Internals.Catalog.Elements.GetDictionary("/Metadata")?.Stream?.UnfilteredValue is { } xmp ? Encoding.UTF8.GetString(xmp) : "";
}
