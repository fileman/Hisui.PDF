using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfSignatureServiceTests
{
    private readonly PdfSignatureService _sut = new(new HttpClient());

    private static X509Certificate2 SelfSigned(string name = "Ada Lovelace")
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    [Fact]
    public async Task Sign_ProducesValidPadesSignature_AndTamperingIsDetected()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 2);
        var rect = new PdfRect(0.6, 0.85, 0.95, 0.95);

        var signed = await _sut.SignAsync(pdf, new SignRequest { Certificate = SelfSigned(), PageIndex = 1, Rect = rect, Reason = "Approvazione", Location = "Ancona" });

        var info = Assert.Single(await _sut.VerifyAsync(signed));
        Assert.Equal("ETSI.CAdES.detached", info.SubFilter);
        Assert.True(info.IntegrityOk, info.Problem);
        Assert.True(info.CoversWholeDocument);
        Assert.False(info.CertificateTrusted); // self-signed
        Assert.Equal("Ada Lovelace", info.SignerName);
        Assert.Equal("Approvazione", info.Reason);
        Assert.Contains("ETSI.CAdES.detached", Encoding.Latin1.GetString(signed));

        // The visible widget sits where it was asked to.
        using (var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import))
        {
            var widget = doc.Pages[1].Elements.GetArray("/Annots")!.Elements
                .Select(e => e is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : e).OfType<PdfDictionary>()
                .Single(d => d.Elements.GetName("/Subtype") == "/Widget");
            var raw = widget.Elements.GetRectangle("/Rect");
            var h = doc.Pages[1].Height.Point;
            var w = doc.Pages[1].Width.Point;
            Assert.Equal(rect.Left, raw.X1 / w, 2);
            Assert.Equal(rect.Top, (h - raw.Y2) / h, 2);
        }
        // …and its appearance is actually drawn there (ink inside the box that the unsigned page lacks).
        using var before = SkiaSharp.SKBitmap.Decode(await new PdfiumRenderer().RenderPageToPngAsync(pdf, 1, 72));
        using var after = SkiaSharp.SKBitmap.Decode(await new PdfiumRenderer().RenderPageToPngAsync(signed, 1, 72));
        var changed = 0;
        for (var y = (int)(rect.Top * after.Height); y < (int)(rect.Bottom * after.Height); y++)
            for (var x = (int)(rect.Left * after.Width); x < (int)(rect.Right * after.Width); x++)
                if (before.GetPixel(x, y) != after.GetPixel(x, y)) changed++;
        Assert.True(changed > 50, $"only {changed} pixels changed in the signature box");

        // Changing one signed byte breaks the integrity check.
        var tampered = (byte[])signed.Clone();
        var at = Encoding.Latin1.GetString(tampered).IndexOf("/HisuiPDF", StringComparison.Ordinal) + 1; // in the signature dictionary
        tampered[at] = (byte)'h';
        Assert.False(Assert.Single(await _sut.VerifyAsync(tampered)).IntegrityOk);
    }

    [Fact]
    public async Task Invisible_SignatureAndNoSignatures()
    {
        Assert.Empty(await _sut.VerifyAsync(PdfFixtureBuilder.Create(1)));
        var signed = await _sut.SignAsync(PdfFixtureBuilder.Create(1), new SignRequest { Certificate = SelfSigned() });
        Assert.True(Assert.Single(await _sut.VerifyAsync(signed)).IntegrityOk);
    }

    [Fact]
    public async Task SecondSignature_IsAppended_AndFirstStaysValid()
    {
        var first = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2),
            new SignRequest { Certificate = SelfSigned(), PageIndex = 0, Rect = new PdfRect(0.05, 0.85, 0.4, 0.95), Reason = "Primo" });
        var second = await _sut.SignAsync(first,
            new SignRequest { Certificate = SelfSigned(), PageIndex = 1, Rect = new PdfRect(0.6, 0.85, 0.95, 0.95), Reason = "Secondo" });

        Assert.Equal(first, second[..first.Length]); // incremental: the first revision is untouched
        var infos = await _sut.VerifyAsync(second);
        Assert.Equal(2, infos.Count);
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        Assert.False(infos.Single(i => i.Reason == "Primo").CoversWholeDocument);
        Assert.True(infos.Single(i => i.Reason == "Secondo").CoversWholeDocument);
        Assert.Equal(["Firma1", "Firma2"], infos.Select(i => i.FieldName).Order());

        // Both widgets render and the file still opens cleanly in PDFsharp (and so its xref chain is sound).
        using var doc = PdfReader.Open(new MemoryStream(second), PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
        await new PdfiumRenderer().RenderPageToPngAsync(second, 1, 72);
    }

    [Fact]
    public async Task SignsIntoExistingEmptyField()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.5, 0.3, 0.9, 0.4), PdfFormFieldType.Signature, "Approvatore");
        Assert.Equal(["Approvatore"], await _sut.ListEmptySignatureFieldsAsync(pdf));

        var signed = await _sut.SignAsync(pdf, new SignRequest { Certificate = SelfSigned(), FieldName = "Approvatore" });

        var info = Assert.Single(await _sut.VerifyAsync(signed));
        Assert.Equal("Approvatore", info.FieldName);
        Assert.True(info.IntegrityOk, info.Problem);
        Assert.True(info.CoversWholeDocument);
        Assert.Empty(await _sut.ListEmptySignatureFieldsAsync(signed));
    }

    [Fact]
    public async Task Summary_UnsignedDocument_IsNull()
    {
        Assert.Null(await _sut.SummarizeAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2)));
        // An empty signature field is not a signature.
        var forms = new PdfFormService(new PdfiumRenderer());
        var withField = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.5, 0.3, 0.9, 0.4), PdfFormFieldType.Signature, "Approvatore");
        Assert.Null(await _sut.SummarizeAsync(withField));
    }

    [Fact]
    public async Task Summary_SignedDocument_IntactButSelfSignedCertificate()
    {
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), new SignRequest { Certificate = SelfSigned() });

        var summary = await _sut.SummarizeAsync(signed);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.Count);
        Assert.Equal("Ada Lovelace", summary.FirstSignerName);
        // Integrity and coverage hold, but a self-signed certificate does not chain to a trusted root.
        Assert.Equal(SignatureState.CertificateNotTrusted, summary.State);
    }

    [Fact]
    public async Task Summary_SignedThenModified_IsModified()
    {
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), new SignRequest { Certificate = SelfSigned() });
        // A later incremental update that is not a signature: the signed bytes stay intact, the file grew after them.
        var update = new PdfIncrementalUpdate(signed);
        update.WriteObject(update.Allocate(), 0, "<< /Producer (altered later) >>");
        var modified = update.Finish();

        var summary = await _sut.SummarizeAsync(modified);

        Assert.NotNull(summary);
        Assert.Equal(SignatureState.Modified, summary.State);
        Assert.True(Assert.Single(await _sut.VerifyAsync(modified)).IntegrityOk);
    }

    [Fact]
    public async Task Summary_TamperedSignedBytes_IsInvalid()
    {
        var signed = await _sut.SignAsync(PdfFixtureBuilder.Create(1), new SignRequest { Certificate = SelfSigned() });
        var tampered = (byte[])signed.Clone();
        var at = Encoding.Latin1.GetString(tampered).IndexOf("/HisuiPDF", StringComparison.Ordinal) + 1; // inside the signed range
        tampered[at] = (byte)'h';

        Assert.Equal(SignatureState.Invalid, (await _sut.SummarizeAsync(tampered))!.State);
    }

    [Fact]
    public async Task Summary_FileRewrittenAfterSigning_NeverReportsIntact()
    {
        // What every in-app edit does to the bytes: PDFsharp opens and saves the whole file again.
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), new SignRequest { Certificate = SelfSigned() });
        using var input = new MemoryStream(signed);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        doc.Pages[0].Rotate = 90;
        using var output = new MemoryStream();
        doc.Save(output);

        var summary = await _sut.SummarizeAsync(output.ToArray());

        Assert.NotNull(summary);
        Assert.Contains(summary.State, new[] { SignatureState.Invalid, SignatureState.Unknown });
    }

    [Theory]
    [InlineData(true, true, true, true, SignatureState.Valid)]
    [InlineData(true, true, true, false, SignatureState.CertificateNotTrusted)]
    [InlineData(true, true, false, true, SignatureState.Modified)]
    [InlineData(true, false, true, true, SignatureState.Invalid)]
    [InlineData(false, false, false, false, SignatureState.Unknown)]
    public void Summary_StateOfOneSignature(bool checkedOk, bool integrity, bool covers, bool trusted, SignatureState expected)
    {
        var info = new SignatureInfo { FieldName = "F", SignerName = "Ada", IntegrityChecked = checkedOk, IntegrityOk = integrity, CoversWholeDocument = covers, CertificateTrusted = trusted };
        Assert.Equal(expected, SignatureSummary.From([info])!.State);
    }

    [Fact]
    public void Summary_WorstSignatureWins_AndFirstSignerIsNamed()
    {
        var id = 0;
        SignatureInfo Sig(string name, bool integrity = true, bool covers = true, bool trusted = true, bool checkedOk = true) => new()
        {
            FieldName = name, SignerName = name, IntegrityChecked = checkedOk, IntegrityOk = integrity, CoversWholeDocument = covers, CertificateTrusted = trusted,
            DictionaryId = id++,
        };

        Assert.Null(SignatureSummary.From([]));
        var two = SignatureSummary.From([Sig("Ada", covers: false), Sig("Bob")])!;
        Assert.Equal((2, "Ada", SignatureState.Modified), (two.Count, two.FirstSignerName, two.State));
        var bob = Sig("Bob");
        Assert.Equal(2, SignatureSummary.From([Sig("Ada"), bob, bob with { FieldName = "Bob2" }])!.Count); // one dictionary, two fields
        Assert.Equal(SignatureState.Invalid, SignatureSummary.From([Sig("A", checkedOk: false, integrity: false), Sig("B", integrity: false)])!.State);
        Assert.Equal(SignatureState.Unknown, SignatureSummary.From([Sig("A", covers: false), Sig("B", checkedOk: false, integrity: false)])!.State);
        Assert.Equal(SignatureState.Modified, SignatureSummary.From([Sig("A", trusted: false), Sig("B", covers: false)])!.State);
    }

    [Fact]
    public async Task Summary_FirstSigner_IsTheEarliestSignature_NotTheFirstField()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.1, 0.4, 0.2), PdfFormFieldType.Signature, "A");
        pdf = await forms.AddFieldAsync(pdf, 0, new PdfRect(0.5, 0.1, 0.9, 0.2), PdfFormFieldType.Signature, "B");
        // Field B is signed first, field A (first in the form's field list) countersigns.
        var once = await _sut.SignAsync(pdf, new SignRequest { Certificate = SelfSigned("Bea Bianchi"), FieldName = "B" });
        var twice = await _sut.SignAsync(once, new SignRequest { Certificate = SelfSigned("Ada Lovelace"), FieldName = "A" });

        Assert.Equal(["A", "B"], (await _sut.VerifyAsync(twice)).Select(i => i.FieldName));
        var summary = await _sut.SummarizeAsync(twice);
        Assert.Equal((2, "Bea Bianchi"), (summary!.Count, summary.FirstSignerName));
    }

    [Fact]
    public async Task UnchangedSession_BuildsTheSignedBytesVerbatim_SignaturesStayValid()
    {
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), new SignRequest { Certificate = SelfSigned() });
        var session = new PdfDocumentSession();
        session.AddSource(signed, 2);

        var saved = await new PdfPageService().BuildFromSessionAsync(session);

        Assert.Equal(signed, saved);
        var info = Assert.Single(await _sut.VerifyAsync(saved));
        Assert.True(info.IntegrityOk && info.CoversWholeDocument, info.Problem);

        // Rotated and back is the file as is again; rotated is not (a real edit is rebuilt).
        session.Rotate(0, PageRotation.Clockwise90);
        Assert.NotEqual(signed, await new PdfPageService().BuildFromSessionAsync(session));
        session.Rotate(0, PageRotation.CounterClockwise90);
        Assert.Equal(signed, await new PdfPageService().BuildFromSessionAsync(session));
    }

    /// <summary>A 2-page file with a cross-reference stream and a nested page tree (pages inherit /MediaBox);
    /// <paramref name="secondPage"/> adds entries to the second page.</summary>
    private static byte[] XrefStreamNestedTree(string secondPage = "")
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 2 >>",
            "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R 5 0 R] /Count 2 /MediaBox [0 0 595 842] >>",
            "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>",
            $"<< /Type /Page /Parent 3 0 R {secondPage}>>",
            "<< /Length 25 >>\nstream\n10 10 m 200 200 l S 0 0 m\nendstream",
        ];
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xrefAt = sb.Length;
        offsets.Add(xrefAt);
        var data = new List<byte> { 0, 0, 0, 0xFF }; // object 0: free
        foreach (var o in offsets) data.AddRange([1, (byte)(o >> 8), (byte)o, 0]);
        sb.Append($"7 0 obj\n<< /Type /XRef /Size 8 /W [1 2 1] /Root 1 0 R /Length {data.Count} >>\nstream\n");
        var bytes = new List<byte>(Encoding.Latin1.GetBytes(sb.ToString()));
        bytes.AddRange(data);
        bytes.AddRange(Encoding.Latin1.GetBytes($"\nendstream\nendobj\nstartxref\n{xrefAt}\n%%EOF\n"));
        return [.. bytes];
    }

    [Fact]
    public async Task XrefStreamAndNestedPageTree_StayConsistent()
    {
        var pdf = XrefStreamNestedTree();
        var once = await _sut.SignAsync(pdf, new SignRequest { Certificate = SelfSigned(), PageIndex = 1, Rect = new PdfRect(0.1, 0.1, 0.5, 0.2) });
        var twice = await _sut.SignAsync(once, new SignRequest { Certificate = SelfSigned(), PageIndex = 0, Rect = new PdfRect(0.1, 0.1, 0.5, 0.2) });

        Assert.All(await _sut.VerifyAsync(twice), i => Assert.True(i.IntegrityOk, i.Problem));
        Assert.Equal(2, (await _sut.VerifyAsync(twice)).Count);
        // Pages were rewritten as they were: still children of the intermediate node, nothing inherited copied in.
        var text = Encoding.Latin1.GetString(twice, pdf.Length, twice.Length - pdf.Length);
        Assert.Contains("5 0 obj\n<</Type /Page /Parent 3 0 R /Annots [", text);
        Assert.DoesNotContain("/MediaBox", text);
        using var pig = UglyToad.PdfPig.PdfDocument.Open(twice);
        Assert.Equal(2, pig.NumberOfPages);
        Assert.Equal(2, pig.GetPage(2).ExperimentalAccess.GetAnnotations().Count() + pig.GetPage(1).ExperimentalAccess.GetAnnotations().Count());
    }

    // ── certification (DocMDP) ──────────────────────────────────────────────

    private Task<byte[]> CertifyAsync(byte[] pdf, CertificationLevel level, string? field = null) =>
        _sut.SignAsync(pdf, new SignRequest
        {
            Certificate = SelfSigned("Carla Certa"), Certify = level, FieldName = field,
            PageIndex = 0, Rect = field is null ? new PdfRect(0.05, 0.85, 0.4, 0.95) : null,
        });

    [Theory]
    [InlineData(CertificationLevel.NoChanges)]
    [InlineData(CertificationLevel.FormFillingAndSigning)]
    [InlineData(CertificationLevel.FormFillingSigningAndAnnotations)]
    public async Task Certify_EachLevel_IsReadBack_AndOtherReadersOpenIt(CertificationLevel level)
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 2);

        var certified = await CertifyAsync(pdf, level);

        Assert.Equal(pdf, certified[..pdf.Length]); // incremental
        var info = Assert.Single(await _sut.VerifyAsync(certified));
        Assert.True(info.IntegrityOk && info.CoversWholeDocument, info.Problem);
        Assert.Equal(level, info.Certification);
        Assert.Equal(CertificationChanges.None, info.ChangesAfterCertification);
        var summary = await _sut.SummarizeAsync(certified);
        Assert.Equal(new CertificationSummary(level, CertificationChanges.None, "Carla Certa", IntegrityOk: true, CertificateTrusted: false), summary!.Certification);
        var text = Encoding.Latin1.GetString(certified, pdf.Length, certified.Length - pdf.Length);
        Assert.Contains($"/Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P {(int)level} /V /1.2 >> >>]", text);

        // The catalog's /Perms /DocMDP is the signature field's value, and the catalog keeps what it had.
        using (var doc = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var docMdp = Assert.IsType<PdfSharp.Pdf.Advanced.PdfReference>(catalog.Elements.GetDictionary("/Perms")!.Elements["/DocMDP"]);
            var field = catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements
                .Select(e => ((PdfSharp.Pdf.Advanced.PdfReference)e).Value).OfType<PdfDictionary>().Single();
            Assert.Equal(docMdp.ObjectNumber, ((PdfSharp.Pdf.Advanced.PdfReference)field.Elements["/V"]!).ObjectNumber);
            Assert.Equal("/Catalog", catalog.Elements.GetName("/Type"));
            Assert.Equal(2, doc.PageCount);
        }
        using (var modify = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Modify)) Assert.Equal(2, modify.PageCount);
        await new PdfiumRenderer().RenderPageToPngAsync(certified, 0, 72);
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(certified)) Assert.Equal(2, pig.NumberOfPages);

        // A certification is the first signature only; level 1 takes no further signature.
        Assert.Equal(SigningRefusal.AlreadyCertified, await _sut.CheckSigningAsync(certified, certify: true));
        Assert.Equal(level == CertificationLevel.NoChanges ? SigningRefusal.CertifiedNoChanges : null,
            await _sut.CheckSigningAsync(certified, certify: false));
    }

    [Fact]
    public async Task Certify_RefusedWhenAlreadySigned()
    {
        var signed = await _sut.SignAsync(PdfFixtureBuilder.Create(1), new SignRequest { Certificate = SelfSigned() });

        Assert.Equal(SigningRefusal.AlreadySigned, await _sut.CheckSigningAsync(signed, certify: true));
        Assert.Null(await _sut.CheckSigningAsync(signed, certify: false));
        var ex = await Assert.ThrowsAsync<SigningRefusedException>(() => CertifyAsync(signed, CertificationLevel.FormFillingAndSigning));
        Assert.Equal(SigningRefusal.AlreadySigned, ex.Refusal);
        Assert.Null(await _sut.CheckSigningAsync(PdfFixtureBuilder.Create(1), certify: true));
    }

    [Fact]
    public async Task Certified_NoChanges_RefusesAFurtherSignature()
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.Create(1), CertificationLevel.NoChanges);

        var ex = await Assert.ThrowsAsync<SigningRefusedException>(() =>
            _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned() }));
        Assert.Equal(SigningRefusal.CertifiedNoChanges, ex.Refusal);
    }

    [Theory]
    [InlineData(CertificationLevel.FormFillingAndSigning)]
    [InlineData(CertificationLevel.FormFillingSigningAndAnnotations)]
    public async Task ApprovalSignatures_AfterCertification_KeepItShown_AsChangedNotChecked(CertificationLevel level)
    {
        // An empty field made before certifying, signed afterwards in place; then an invisible signature in a new field;
        // or a visible one in a new field. Each is a later revision: the app does not check it against the level.
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), 1, new PdfRect(0.5, 0.3, 0.9, 0.4),
            PdfFormFieldType.Signature, "Approvatore");
        var certified = await CertifyAsync(pdf, level);
        var once = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned("Bea Bianchi"), FieldName = "Approvatore" });
        var twice = await _sut.SignAsync(once, new SignRequest { Certificate = SelfSigned("Dario"), PageIndex = 1 });
        var visible = await _sut.SignAsync(once, new SignRequest { Certificate = SelfSigned("Dario"), PageIndex = 1, Rect = new PdfRect(0.1, 0.1, 0.5, 0.2) });

        foreach (var file in new[] { once, twice, visible })
        {
            var infos = await _sut.VerifyAsync(file);
            Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
            var certification = Assert.Single(infos, i => i.Certification is not null);
            Assert.Equal("Carla Certa", certification.SignerName);
            Assert.Equal((level, CertificationChanges.NotChecked), (certification.Certification!.Value, certification.ChangesAfterCertification!.Value));
            Assert.False(certification.CoversWholeDocument);
            Assert.All(infos.Where(i => i != certification), i => Assert.Null(i.ChangesAfterCertification));
            Assert.Equal(new CertificationSummary(level, CertificationChanges.NotChecked, "Carla Certa", IntegrityOk: true, CertificateTrusted: false),
                (await _sut.SummarizeAsync(file))!.Certification);
        }
    }

    [Fact]
    public async Task ApprovalSignatures_AfterCertification_XrefStreamFile_KeepItShown()
    {
        // The signed page is rewritten: its reals written as integers ("1.0" as "1") are the same values.
        var certified = await CertifyAsync(XrefStreamNestedTree("/UserUnit 1.0 /CropBox [0.0 0 595.0 842.00001] "), CertificationLevel.FormFillingAndSigning);
        var approved = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 1 }); // invisible: page 2 still rewritten

        Assert.Equal(CertificationChanges.None, Assert.Single(await _sut.VerifyAsync(certified)).ChangesAfterCertification);
        var cert = Assert.Single(await _sut.VerifyAsync(approved), i => i.Certification is not null);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.NotChecked), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        using var pig = UglyToad.PdfPig.PdfDocument.Open(approved);
        Assert.Equal(2, pig.NumberOfPages);
    }

    /// <summary>A 1-page file whose catalog and page tree root sit in an object stream (cross-reference stream).</summary>
    private static byte[] CatalogInObjectStream()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>", pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        var header = $"1 0 2 {catalog.Length + 1} ";
        var packed = header + catalog + " " + pages;
        string[] plain =
        [
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R >>",
            "<< /Length 25 >>\nstream\n10 10 m 200 200 l S 0 0 m\nendstream",
            $"<< /Type /ObjStm /N 2 /First {header.Length} /Length {packed.Length} >>\nstream\n{packed}\nendstream",
        ];
        var sb = new StringBuilder("%PDF-1.7\n");
        var data = new List<byte> { 0, 0, 0, 0xFF, 2, 0, 5, 0, 2, 0, 5, 1 }; // 0 free; 1 and 2 in object stream 5
        for (var i = 0; i < plain.Length; i++)
        {
            data.AddRange([1, (byte)(sb.Length >> 8), (byte)sb.Length, 0]);
            sb.Append($"{i + 3} 0 obj\n{plain[i]}\nendobj\n");
        }
        var xrefAt = sb.Length;
        data.AddRange([1, (byte)(xrefAt >> 8), (byte)xrefAt, 0]);
        sb.Append($"6 0 obj\n<< /Type /XRef /Size 7 /W [1 2 1] /Root 1 0 R /Length {data.Count} >>\nstream\n");
        var bytes = new List<byte>(Encoding.Latin1.GetBytes(sb.ToString()));
        bytes.AddRange(data);
        bytes.AddRange(Encoding.Latin1.GetBytes($"\nendstream\nendobj\nstartxref\n{xrefAt}\n%%EOF\n"));
        return [.. bytes];
    }

    [Fact]
    public async Task Certify_CatalogInObjectStream_IsRewrittenOutsideIt()
    {
        var pdf = CatalogInObjectStream();
        using (var check = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import)) Assert.Equal(1, check.PageCount);

        var certified = await CertifyAsync(pdf, CertificationLevel.FormFillingAndSigning);
        var approved = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 0 });

        Assert.Contains("1 0 obj\n<</Type /Catalog /Pages 2 0 R /AcroForm", Encoding.Latin1.GetString(certified, pdf.Length, certified.Length - pdf.Length));
        var cert = Assert.Single(await _sut.VerifyAsync(certified));
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.None), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        var later = Assert.Single(await _sut.VerifyAsync(approved), i => i.Certification is not null);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.NotChecked), (later.Certification!.Value, later.ChangesAfterCertification!.Value));
        foreach (var file in new[] { certified, approved })
        {
            using (var doc = PdfReader.Open(new MemoryStream(file), PdfDocumentOpenMode.Import))
                Assert.NotNull(doc.Internals.Catalog.Elements.GetDictionary("/Perms"));
            using (var pig = UglyToad.PdfPig.PdfDocument.Open(file)) Assert.Equal(1, pig.NumberOfPages);
            await new PdfiumRenderer().RenderPageToPngAsync(file, 0, 72);
        }
    }

    public static TheoryData<string> EditsAfterCertification => new()
    {
        "rotate", "junk", "annotation", "rebuild", "signature-and-rotate", "signature-and-form-flag",
    };

    [Theory]
    [MemberData(nameof(EditsAfterCertification))]
    public async Task EditsAfterCertification_AreChanged_NotChecked(string edit)
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 2), CertificationLevel.FormFillingSigningAndAnnotations);
        byte[] edited;
        if (edit == "rebuild")
        {
            // What an in-app edit does: PDFsharp opens and saves the whole file again.
            using var input = new MemoryStream(certified);
            using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
            doc.Pages[0].Rotate = 90;
            using var output = new MemoryStream();
            doc.Save(output);
            edited = output.ToArray();
        }
        else
        {
            var source = edit.StartsWith("signature-", StringComparison.Ordinal)
                ? await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 1 })
                : certified;
            using var doc = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Import);
            var page = doc.Pages[0];
            var update = new PdfIncrementalUpdate(source);
            switch (edit)
            {
                case "junk":
                    update.WriteObject(update.Allocate(), 0, "<< /Producer (altered later) >>");
                    break;
                case "annotation":
                {
                    var note = update.Allocate();
                    update.WriteObject(note, 0, "<< /Type /Annot /Subtype /Text /Rect [10 10 30 30] /Contents (later) >>");
                    var annots = page.Elements.GetArray("/Annots") ?? new PdfArray();
                    annots.Elements.Add(new PdfLiteral($"{note} 0 R"));
                    page.Elements["/Annots"] = annots;
                    update.Rewrite(page);
                    break;
                }
                case "signature-and-form-flag": // a form-wide flag set after an approval signature
                {
                    var catalog = doc.Internals.Catalog;
                    var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
                    var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
                    form.Elements["/NeedAppearances"] = new PdfBoolean(true);
                    update.Rewrite(formRef is null ? catalog : form);
                    break;
                }
                default: // a page turned in a later revision (alone, or after an approval signature)
                    page.Elements.SetInteger("/Rotate", 90);
                    update.Rewrite(page);
                    break;
            }
            edited = update.Finish();
        }

        var infos = await _sut.VerifyAsync(edited);
        var summary = await _sut.SummarizeAsync(edited);

        // Never "no later revision": the certification is unreadable, broken or changed-not-checked.
        if (infos.SingleOrDefault(i => i.Certification is not null) is { } cert)
            Assert.Equal(CertificationChanges.NotChecked, cert.ChangesAfterCertification);
        Assert.True(summary!.Certification is null || summary.Certification.Changes == CertificationChanges.NotChecked);
    }

    /// <summary>A one-page file with a signature field whose value is a (fake, unverifiable) signature dictionary with
    /// <paramref name="reference"/>, and the catalog's /Perms set to <paramref name="perms"/> (SIG = the signature).</summary>
    private static byte[] WithDeclaredCertification(string perms, string reference)
    {
        var pdf = PdfFixtureBuilder.Create(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        var sig = update.Allocate();
        var field = update.Allocate();
        update.WriteObject(sig, 0, $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [0 0 0 0] /Contents <00> {reference.Replace("SIG", $"{sig} 0 R")} >>");
        update.WriteObject(field, 0, $"<< /FT /Sig /T (Cert) /Subtype /Widget /Rect [0 0 0 0] /V {sig} 0 R >>");
        catalog.Elements["/AcroForm"] = new PdfLiteral($"<< /Fields [{field} 0 R] /SigFlags 3 >>");
        catalog.Elements["/Perms"] = new PdfLiteral(perms.Replace("SIG", $"{sig} 0 R"));
        update.Rewrite(catalog);
        return update.Finish();
    }

    [Theory]
    // Well-formed declarations: the level is read (/P defaults to 2), but the signature is fake, so not certified.
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 1 >> >>]", CertificationLevel.NoChanges)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP >>]", CertificationLevel.FormFillingAndSigning)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /FieldMDP /TransformParams << /Action /All >> >> << /TransformMethod /DocMDP /TransformParams << /P 3 >> >>]", CertificationLevel.FormFillingSigningAndAnnotations)]
    // Malformed: not certified.
    [InlineData("5", "/Reference [<< /TransformMethod /DocMDP >>]", null)]
    [InlineData("[SIG]", "/Reference [<< /TransformMethod /DocMDP >>]", null)]
    [InlineData("<< /DocMDP << /Type /Sig /Reference [<< /TransformMethod /DocMDP >>] >> >>", "", null)]
    [InlineData("<< /DocMDP 999 0 R >>", "/Reference [<< /TransformMethod /DocMDP >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference 7", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [7]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [SIG]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /FieldMDP >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 7 >> >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 0 >> >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP /TransformParams << /P (2) >> >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP /TransformParams 5 >>]", null)]
    [InlineData("<< /DocMDP SIG >>", "/Reference [<< /TransformMethod /DocMDP >> << /TransformMethod /DocMDP >>]", null)]
    public async Task DeclaredCertification_IsReadOrDegradesToNotCertified(string perms, string reference, CertificationLevel? expected)
    {
        var pdf = WithDeclaredCertification(perms, reference);

        var info = Assert.Single(await _sut.VerifyAsync(pdf));
        var summary = await _sut.SummarizeAsync(pdf);

        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
            Assert.Equal(expected, PdfSignatureService.CertificationOf(doc.Internals.Catalog)?.Level);
        Assert.False(info.IntegrityOk);
        Assert.Null(info.Certification); // a declaration alone, without an intact signature, certifies nothing
        Assert.Null(info.ChangesAfterCertification);
        Assert.Null(summary!.Certification);
        Assert.NotNull(await _sut.CheckSigningAsync(pdf, certify: true)); // signed, or /Perms present: never certified again
        // An approval signature is refused under any /Perms /DocMDP the app cannot confirm (here: a fake signature).
        Assert.Equal(perms.StartsWith("<<", StringComparison.Ordinal) ? SigningRefusal.CertificationNotVerifiable : null,
            await _sut.CheckSigningAsync(pdf, certify: false));
    }

    [Fact]
    public async Task Perms_WithoutSignature_StillRefusesCertification()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var withPerms = new PdfIncrementalUpdate(pdf);
        catalog.Elements["/Perms"] = new PdfLiteral("<< /DocMDP null >>");
        withPerms.Rewrite(catalog);
        var declared = withPerms.Finish();
        var notADictionary = new PdfIncrementalUpdate(pdf);
        catalog.Elements["/Perms"] = new PdfLiteral("(nonsense)");
        notADictionary.Rewrite(catalog);
        var junk = notADictionary.Finish();

        Assert.Equal(SigningRefusal.AlreadyCertified, await _sut.CheckSigningAsync(declared, certify: true));
        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(junk, certify: true));
        Assert.Equal(SigningRefusal.AlreadyCertified,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => CertifyAsync(declared, CertificationLevel.NoChanges))).Refusal);
        // An approval signature is still possible (and the junk is not read as a certification).
        Assert.Null(await _sut.CheckSigningAsync(junk, certify: false));
        Assert.Null(Assert.Single(await _sut.VerifyAsync(await _sut.SignAsync(junk, new SignRequest { Certificate = SelfSigned() }))).Certification);
    }

    [Fact]
    public async Task EncryptedFile_IsRefused()
    {
        var encrypted = await new PdfSecurityService().EncryptAsync(PdfFixtureBuilder.Create(1),
            new PdfEncryptionOptions { UserPassword = "user123", OwnerPassword = "owner456" });

        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(encrypted, certify: true));
        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(encrypted, certify: false));
        Assert.Equal(SigningRefusal.UnsupportedFile,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => CertifyAsync(encrypted, CertificationLevel.NoChanges))).Refusal);
        Assert.Equal(SigningRefusal.UnsupportedFile,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => _sut.SignAsync(encrypted, new SignRequest { Certificate = SelfSigned() }))).Refusal);
    }

    [Fact]
    public async Task DamagedCrossReference_NeverRebuiltForACertification_OrOverSignatures()
    {
        // startxref one byte early (on the line break before "xref"): PDFsharp reads it, the incremental writer does not.
        static byte[] Damage(byte[] pdf)
        {
            var text = Encoding.Latin1.GetString(pdf);
            var at = text.LastIndexOf("startxref", StringComparison.Ordinal) + "startxref".Length;
            var digits = Regex.Match(text[at..], @"^\s*(\d+)").Groups[1];
            var offset = long.Parse(digits.Value);
            Assert.Equal('\n', text[(int)offset - 1]);
            return Encoding.Latin1.GetBytes(text[..(at + digits.Index)] + (offset - 1) + text[(at + digits.Index + digits.Length)..]);
        }
        var plain = Damage(PdfFixtureBuilder.Create(1));
        var signed = Damage(await _sut.SignAsync(PdfFixtureBuilder.Create(1), new SignRequest { Certificate = SelfSigned() }));

        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(plain, certify: true));
        Assert.Equal(SigningRefusal.UnsupportedFile,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => CertifyAsync(plain, CertificationLevel.FormFillingAndSigning))).Refusal);
        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(signed, certify: false));
        Assert.Equal(SigningRefusal.UnsupportedFile,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => _sut.SignAsync(signed, new SignRequest { Certificate = SelfSigned() }))).Refusal);
        // Unsigned and an ordinary signature: rebuilt and signed, as before.
        Assert.Null(await _sut.CheckSigningAsync(plain, certify: false));
        Assert.True(Assert.Single(await _sut.VerifyAsync(await _sut.SignAsync(plain, new SignRequest { Certificate = SelfSigned() }))).IntegrityOk);
    }

    // ── hostile later revisions (another tool's or an attacker's) ───────────

    private const string DocMdp2 = "/Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P 2 /V /1.2 >> >>]";

    /// <summary>
    /// Appends a revision as another tool (or an attacker) could write it: a signature dictionary of type
    /// <paramref name="type"/> with an intact self-signed CMS over its byte ranges (starting at <paramref name="start"/>),
    /// or the existing signature object <paramref name="reuse"/>, as the value of one new merged widget per
    /// <paramref name="rects"/> on page 1, each painting a white box with a black bar (a zero-area one: an appearance with
    /// no data, as the app writes an invisible signature), listed in the page's /Annots and the form's /Fields.
    /// <paramref name="appearance"/> (dictionary, stream data) replaces that appearance. <paramref name="perms"/> also
    /// points the catalog's /Perms /DocMDP at the signature. <paramref name="inPlace"/>: no new widget, the document's
    /// first empty signature field (a merged field and widget) is signed with that appearance instead.
    /// <paramref name="shape"/>: how /ByteRange and /Contents are written: "direct" (as every producer does), "real-range"
    /// (the four values as reals), "indirect-range" (the array in an object of its own), "indirect-contents" (the hex
    /// string in an object of its own, which is then the gap the byte ranges leave). <paramref name="hex"/>: the /Contents
    /// digits "upper" (as the app writes them), "lower", or "wrapped" (upper, CR LF every 64 digits).
    /// </summary>
    private static byte[] AppendSignature(byte[] pdf, string[] rects, string type = "/Sig", string reference = "",
        bool perms = false, int start = 0, int? reuse = null, (string Dictionary, string Data)? appearance = null, bool inPlace = false,
        string shape = "direct", string hex = "upper")
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var page = doc.PageCount > 0 ? doc.Pages[0] : null; // no page: the widgets hang off the form only
        var update = new PdfIncrementalUpdate(pdf);
        const int size = 8192;
        const string placeholder = "0000000000 0000000000 0000000000 0000000000";
        var sigNum = reuse ?? update.Allocate();
        string Layout(string digits) => hex switch
        {
            "lower" => digits.ToLowerInvariant(),
            "wrapped" => string.Join("\r\n", digits.Chunk(64).Select(c => new string(c))),
            _ => digits,
        };
        var hexContents = $"<{Layout(new string('0', size * 2))}>";
        long rangeAt = -1, contentsAt = -1;
        var rangeText = $"[{placeholder}]";
        if (reuse is null && shape == "indirect-range")
        {
            var rangeNum = update.Allocate();
            rangeAt = update.WriteObject(rangeNum, 0, rangeText);
            rangeText = $"{rangeNum} 0 R";
        }
        var contentsText = hexContents;
        if (reuse is null && shape == "indirect-contents")
        {
            var contentsNum = update.Allocate();
            contentsAt = update.WriteObject(contentsNum, 0, hexContents);
            contentsText = $"{contentsNum} 0 R";
        }
        var sigText = $"<< /Type {type} /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange {rangeText} " +
                      $"/Contents {contentsText} /M (D:20260101000000Z) {reference} >>";
        var sigAt = reuse is null ? update.WriteObject(sigNum, 0, sigText) : -1;

        var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
        var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"] ?? (catalog.Elements["/AcroForm"] = new PdfDictionary()));
        var fieldsRef = form.Elements["/Fields"] as PdfSharp.Pdf.Advanced.PdfReference;
        var fields = (PdfArray)(fieldsRef?.Value ?? form.Elements["/Fields"] ?? (form.Elements["/Fields"] = new PdfArray()));
        var annotsRef = page?.Elements["/Annots"] as PdfSharp.Pdf.Advanced.PdfReference;
        var annots = page is null ? new PdfArray()
            : (PdfArray)(annotsRef?.Value ?? page.Elements["/Annots"] ?? (page.Elements["/Annots"] = new PdfArray()));
        for (var i = 0; i < (inPlace ? 0 : rects.Length); i++)
        {
            var invisible = rects[i].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var x1, var y1, var x2, var y2] && (x1 == x2 || y1 == y2);
            var (dictionary, ink) = appearance ?? (invisible
                ? ("<< /Type /XObject /Subtype /Form /BBox [0 0 0 0]", "")
                : ("<< /Type /XObject /Subtype /Form /BBox [0 0 300 60]", "1 1 1 rg 0 0 300 60 re f 0 0 0 rg 10 20 200 20 re f"));
            var ap = update.Allocate();
            update.WriteObject(ap, 0, $"{dictionary} /Length {ink.Length} >>", Encoding.Latin1.GetBytes(ink));
            var widget = update.Allocate();
            var onPage = page is null ? "" : $"/P {page.Reference!.ObjectNumber} 0 R ";
            update.WriteObject(widget, 0, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Extra{widget}) /F 4 /Rect [{rects[i]}] " +
                                          $"{onPage}/V {sigNum} 0 R /AP << /N {ap} 0 R >> >>");
            fields.Elements.Add(new PdfLiteral($"{widget} 0 R"));
            annots.Elements.Add(new PdfLiteral($"{widget} 0 R"));
        }
        if (inPlace)
        {
            var field = fields.Elements.Select(e => (e as PdfSharp.Pdf.Advanced.PdfReference)?.Value).OfType<PdfDictionary>()
                .First(f => f.Elements.GetName("/FT") == "/Sig" && f.Elements["/V"] is null);
            Assert.Equal("/Widget", field.Elements.GetName("/Subtype"));
            var (dictionary, ink) = appearance!.Value;
            var ap = update.Allocate();
            update.WriteObject(ap, 0, $"{dictionary} /Length {ink.Length} >>", Encoding.Latin1.GetBytes(ink));
            field.Elements["/V"] = new PdfLiteral($"{sigNum} 0 R");
            field.Elements["/AP"] = new PdfLiteral($"<< /N {ap} 0 R >>");
            update.Rewrite(field);
            if (perms)
            {
                catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {sigNum} 0 R >>");
                update.Rewrite(catalog);
            }
        }
        else
        {
            if (perms) catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {sigNum} 0 R >>");
            if (page is not null) update.Rewrite(annotsRef is null ? page : annots);
            if (fieldsRef is not null) update.Rewrite(fields);
            if (formRef is not null) update.Rewrite(form);
            if (formRef is null || perms) update.Rewrite(catalog);
        }
        var bytes = update.Finish();
        if (reuse is not null) return bytes;

        var a = contentsAt >= 0 ? (int)contentsAt : (int)sigAt + sigText.IndexOf("/Contents <", StringComparison.Ordinal) + "/Contents ".Length;
        var b = a + hexContents.Length;
        long[] values = [start, a - start, b, bytes.Length - b];
        Encoding.ASCII.GetBytes(string.Join(' ', values.Select(v => shape == "real-range" ? $"{v:D8}.0" : $"{v:D10}")))
            .CopyTo(bytes, rangeAt >= 0 ? (int)rangeAt + 1 : (int)sigAt + sigText.IndexOf(placeholder, StringComparison.Ordinal));
        var signed = bytes[start..a].Concat(bytes[b..]).ToArray();
        var cms = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(signed), detached: true);
        cms.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(SelfSigned("Mallory")) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1") });
        Encoding.ASCII.GetBytes(Layout(Convert.ToHexString(cms.Encode()).PadRight(size * 2, '0'))).CopyTo(bytes, a + 1);
        return bytes;
    }

    private async Task<SignatureInfo> CertificationOfAsync(byte[] pdf) =>
        Assert.Single(await _sut.VerifyAsync(pdf), i => i.Certification is not null);

    [Fact]
    public async Task LaterRevision_CannotTurnASignatureIntoACertification()
    {
        // Alice signs; a later revision redefines her signature dictionary with a DocMDP transform (byte ranges and CMS
        // copied, so her signature still verifies) and points the catalog's /Perms /DocMDP at it.
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), new SignRequest { Certificate = SelfSigned("Alice") });
        var text = Encoding.Latin1.GetString(signed);
        var match = Regex.Match(text, @"(\d+) 0 obj\n(<< /Type /Sig .*?)\nendobj", RegexOptions.Singleline);
        using var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(signed);
        update.WriteObject(int.Parse(match.Groups[1].Value), 0, match.Groups[2].Value.Replace(" /Prop_Build", $" {DocMdp2} /Prop_Build"));
        catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {match.Groups[1].Value} 0 R >>");
        update.Rewrite(catalog);
        var forged = update.Finish();

        // The redefined dictionary is a copy: its own /Contents is not the gap, so it cannot be verified (Alice's CMS is
        // not lent to it), and nothing it declares is shown.
        var alice = Assert.Single(await _sut.VerifyAsync(forged));
        Assert.False(alice.IntegrityChecked);
        Assert.Equal("Contents", alice.Problem);
        Assert.Null(alice.Certification);
        Assert.Null((await _sut.SummarizeAsync(forged))!.Certification);
    }

    [Fact]
    public async Task CertificationDictionary_RedefinedLater_IsNotACertification()
    {
        // The certified revision declares the certification; a later revision redefines its signature dictionary (byte
        // ranges and CMS copied, so it still verifies) with another reason.
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        var match = Regex.Match(Encoding.Latin1.GetString(certified), @"(\d+) 0 obj\n(<< /Type /Sig .*?)\nendobj", RegexOptions.Singleline);
        var update = new PdfIncrementalUpdate(certified);
        update.WriteObject(int.Parse(match.Groups[1].Value), 0, match.Groups[2].Value.Replace(" /Prop_Build", " /Reason (Approved by the board) /Prop_Build"));
        var redefined = update.Finish();

        var info = Assert.Single(await _sut.VerifyAsync(redefined));
        Assert.False(info.IntegrityChecked); // a copy: its /Contents is not the gap
        Assert.Null(info.Reason);             // what the copy declares is not shown
        Assert.Null(info.Certification);
    }

    [Fact]
    public async Task Certification_AfterAnotherSignature_IsNotACertification()
    {
        // Alice signs; Mallory edits the page and then certifies the whole file (another tool, past the app's refusal).
        var signed = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), new SignRequest { Certificate = SelfSigned("Alice") });
        using var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import);
        var page = doc.Pages[0];
        var edit = new PdfIncrementalUpdate(signed);
        page.Elements.SetInteger("/Rotate", 90);
        edit.Rewrite(page);
        var certifiedLater = AppendSignature(edit.Finish(), ["0 0 0 0"], reference: DocMdp2, perms: true);

        var infos = await _sut.VerifyAsync(certifiedLater);
        Assert.Equal(2, infos.Count);
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.Null((await _sut.SummarizeAsync(certifiedLater))!.Certification);
    }

    [Fact]
    public async Task Certification_FromAnotherTool_IsReadOnlyWhenItSignsFromTheFirstByte()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        var fromZero = AppendSignature(pdf, ["0 0 0 0"], reference: DocMdp2, perms: true);
        var fromTen = AppendSignature(pdf, ["0 0 0 0"], reference: DocMdp2, perms: true, start: 10);

        var good = Assert.Single(await _sut.VerifyAsync(fromZero));
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.None), (good.Certification!.Value, good.ChangesAfterCertification!.Value));
        var shifted = Assert.Single(await _sut.VerifyAsync(fromTen));
        Assert.True(shifted.IntegrityOk, shifted.Problem); // the CMS is right for the bytes it names
        Assert.Null(shifted.Certification);
    }

    [Fact]
    public async Task Certification_WithAlteredBytes_IsNotShownAsCertified()
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.Create(1), CertificationLevel.FormFillingAndSigning);
        var tampered = (byte[])certified.Clone();
        tampered[Encoding.Latin1.GetString(tampered).IndexOf("/HisuiPDF", StringComparison.Ordinal) + 1] = (byte)'h';

        var info = Assert.Single(await _sut.VerifyAsync(tampered));
        Assert.False(info.IntegrityOk);
        Assert.Null(info.Certification);
        Assert.Null((await _sut.SummarizeAsync(tampered))!.Certification);
    }

    [Fact]
    public async Task HugeTrailerSize_IsRefused_NotThrown()
    {
        var text = Encoding.Latin1.GetString(PdfFixtureBuilder.Create(1));
        var size = Regex.Matches(text, @"/Size \d+")[^1];
        var pdf = Encoding.Latin1.GetBytes(text[..size.Index] + "/Size 99999999999" + text[(size.Index + size.Length)..]);

        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(pdf, certify: true));
        var plain = await Record.ExceptionAsync(() => _sut.CheckSigningAsync(pdf, certify: false));
        Assert.Null(plain);
        Assert.Equal(SigningRefusal.UnsupportedFile,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => CertifyAsync(pdf, CertificationLevel.NoChanges))).Refusal);
    }

    /// <summary>The object number of the first page's (first) content stream.</summary>
    private static int FirstContents(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return doc.Pages[0].Elements["/Contents"] switch
        {
            PdfSharp.Pdf.Advanced.PdfReference r => r.ObjectNumber,
            PdfArray a => ((PdfSharp.Pdf.Advanced.PdfReference)a.Elements[0]).ObjectNumber,
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>Appends a revision whose classic section is empty and whose trailer's <paramref name="key"/> (/XRefStm,
    /// possibly name-escaped: a hybrid section) moves the first page's content object to new content: a reader honouring
    /// /XRefStm draws the new content.</summary>
    private static byte[] AppendHybridOverride(byte[] pdf, string key = "/XRefStm")
    {
        var contents = FirstContents(pdf);
        var text = Encoding.Latin1.GetString(pdf);
        var prev = Regex.Matches(text, @"startxref\s+(\d+)")[^1].Groups[1].Value;
        var root = Regex.Matches(text, @"/Root \d+ \d+ R")[^1].Value;
        var size = int.Parse(Regex.Matches(text, @"/Size (\d+)")[^1].Groups[1].Value);
        var tail = new List<byte>();
        void Add(string s) => tail.AddRange(Encoding.Latin1.GetBytes(s));
        const string ink = "0 0 1 rg 0 0 2000 2000 re f";
        var contentAt = pdf.Length;
        Add($"{contents} 0 obj\n<< /Length {ink.Length} >>\nstream\n{ink}\nendstream\nendobj\n");
        var xrefStmAt = pdf.Length + tail.Count;
        byte[] entry = [1, (byte)(contentAt >> 24), (byte)(contentAt >> 16), (byte)(contentAt >> 8), (byte)contentAt, 0, 0];
        Add($"{size} 0 obj\n<< /Type /XRef /Size {size + 1} /W [1 4 2] /Index [{contents} 1] /Length {entry.Length} >>\nstream\n");
        tail.AddRange(entry);
        Add("\nendstream\nendobj\n");
        var xrefAt = pdf.Length + tail.Count;
        Add($"xref\n0 1\n0000000000 65535 f\r\ntrailer\n<< /Size {size + 1} {root} /Prev {prev} {key} {xrefStmAt} >>\nstartxref\n{xrefAt}\n%%EOF\n");
        return [.. pdf, .. tail];
    }

    /// <summary>A 1-page hybrid-reference file: classic table for the page objects, catalog and page tree root in an
    /// object stream listed only by the trailer's /XRefStm.</summary>
    private static byte[] HybridFile()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>", pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        var header = $"1 0 2 {catalog.Length + 1} ";
        var packed = header + catalog + " " + pages;
        string[] plain =
        [
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R >>",
            "<< /Length 25 >>\nstream\n10 10 m 200 200 l S 0 0 m\nendstream",
            $"<< /Type /ObjStm /N 2 /First {header.Length} /Length {packed.Length} >>\nstream\n{packed}\nendstream",
        ];
        var bytes = new List<byte>(Encoding.Latin1.GetBytes("%PDF-1.5\n"));
        var offsets = new List<int>();
        for (var i = 0; i < plain.Length; i++)
        {
            offsets.Add(bytes.Count);
            bytes.AddRange(Encoding.Latin1.GetBytes($"{i + 3} 0 obj\n{plain[i]}\nendobj\n"));
        }
        var xrefStmAt = bytes.Count;
        byte[] data = [2, 0, 5, 0, 2, 0, 5, 1]; // 1 and 2 in object stream 5
        bytes.AddRange(Encoding.Latin1.GetBytes($"6 0 obj\n<< /Type /XRef /Size 7 /W [1 2 1] /Index [1 2] /Length {data.Length} >>\nstream\n"));
        bytes.AddRange(data);
        bytes.AddRange(Encoding.Latin1.GetBytes("\nendstream\nendobj\n"));
        var xrefAt = bytes.Count;
        var table = new StringBuilder("xref\n0 7\n0000000000 65535 f\r\n0000000000 00000 f\r\n0000000000 00000 f\r\n");
        foreach (var o in offsets.Append(xrefStmAt)) table.Append($"{o:D10} 00000 n\r\n");
        table.Append($"trailer\n<< /Size 7 /Root 1 0 R /XRefStm {xrefStmAt} >>\nstartxref\n{xrefAt}\n%%EOF\n");
        bytes.AddRange(Encoding.Latin1.GetBytes(table.ToString()));
        return [.. bytes];
    }

    [Fact]
    public async Task HybridFile_AsInput()
    {
        var pdf = HybridFile();
        await new PdfiumRenderer().RenderPageToPngAsync(pdf, 0, 72); // a valid file for the renderer

        // PDFsharp does not follow /XRefStm, so it cannot find this catalog: refused cleanly (signing would fail too).
        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(pdf, certify: true));
        Assert.Equal(SigningRefusal.UnsupportedFile, await _sut.CheckSigningAsync(pdf, certify: false));
        await Assert.ThrowsAnyAsync<Exception>(() => CertifyAsync(pdf, CertificationLevel.FormFillingAndSigning));
    }

    // ── what was appended after a certification: decided from byte coverage alone ──

    private const CertificationChanges NotChecked = CertificationChanges.NotChecked;

    /// <summary>The certifying signature's /ByteRange.</summary>
    private static long[] CertifyingRange(byte[] pdf)
    {
        var match = Regex.Match(Encoding.Latin1.GetString(pdf), @"/ByteRange \[\s*(\d+) (\d+) (\d+) (\d+)\s*\]");
        return [.. Enumerable.Range(1, 4).Select(i => long.Parse(match.Groups[i].Value))];
    }

    [Fact]
    public async Task NoLaterRevision_OnlyWhenTheSignedBytesAreTheWholeFileButContents()
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        // A writer's end of line after %%EOF is not a revision; a comment is appended bytes, so the file changed.
        byte[] endOfLine = [.. certified, .. "\r\n"u8];
        byte[] comment = [.. certified, .. "% later\n"u8];
        // The gap's delimiters turned into a literal string's: only hex digits inside, but those two unsigned bytes make
        // /Contents another value than the gap's bytes, so the gap is no longer this dictionary's signature.
        var range = CertifyingRange(certified);
        Assert.Equal(0, range[0]);
        Assert.Equal(certified.Length, range[2] + range[3]);
        var delimiters = (byte[])certified.Clone();
        (delimiters[range[1]], delimiters[range[2] - 1]) = ((byte)'(', (byte)')');

        Assert.Equal(CertificationChanges.None, (await CertificationOfAsync(certified)).ChangesAfterCertification);
        Assert.Equal(CertificationChanges.None, (await CertificationOfAsync(endOfLine)).ChangesAfterCertification);
        var unbracketed = Assert.Single(await _sut.VerifyAsync(delimiters));
        Assert.Equal("Contents", unbracketed.Problem);
        Assert.False(unbracketed.IntegrityChecked);
        Assert.Null(unbracketed.Certification);
        Assert.Null((await _sut.SummarizeAsync(delimiters))!.Certification);
        var cert = await CertificationOfAsync(comment);
        Assert.True(cert.IntegrityOk, cert.Problem);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, NotChecked), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        Assert.Equal(NotChecked, (await _sut.SummarizeAsync(comment))!.Certification!.Changes);
    }

    /// <summary>Paints far beyond any box it is drawn in.</summary>
    private const string Cover = "0 0 1 rg -2000 -2000 4000 4000 re f";

    /// <summary>A level 2 certification of a one-page text file, then the app's invisible approval signature.</summary>
    private async Task<byte[]> CertifiedAndApprovedAsync()
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        return await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 0 });
    }

    /// <summary>Appends a revision written by hand: <paramref name="objects"/> (number, generation, body) after the file,
    /// then a classic table with one single-entry subsection per item <paramref name="entries"/> gives (number,
    /// generation, 'n' or 'f', offset), in that order, from the offsets the objects were written at.</summary>
    private static byte[] AppendRawRevision(byte[] pdf, (int Num, int Gen, string Body)[] objects,
        Func<long[], (int Num, int Gen, char Kind, long Offset)[]> entries)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var prev = Regex.Matches(text, @"startxref\s+(\d+)")[^1].Groups[1].Value;
        var root = Regex.Matches(text, @"/Root \d+ \d+ R")[^1].Value;
        var size = int.Parse(Regex.Matches(text, @"/Size (\d+)")[^1].Groups[1].Value);
        var tail = new StringBuilder();
        var offsets = new long[objects.Length];
        for (var i = 0; i < objects.Length; i++)
        {
            offsets[i] = pdf.Length + tail.Length;
            tail.Append($"{objects[i].Num} {objects[i].Gen} obj\n{objects[i].Body}\nendobj\n");
        }
        var xrefAt = pdf.Length + tail.Length;
        tail.Append("xref\n");
        foreach (var (num, gen, kind, offset) in entries(offsets)) tail.Append($"{num} 1\n{offset:D10} {gen:D5} {kind}\r\n");
        tail.Append($"trailer\n<< /Size {size} {root} /Prev {prev} >>\nstartxref\n{xrefAt}\n%%EOF\n");
        return [.. pdf, .. Encoding.Latin1.GetBytes(tail.ToString())];
    }

    private static string InkStream(string dictionary = "")
    {
        const string ink = "0 0 1 rg 0 0 2000 2000 re f";
        return $"<< {dictionary}/Length {ink.Length} >>\nstream\n{ink}\nendstream";
    }

    /// <summary>What certified content stream 4 of <see cref="Contract"/> draws.</summary>
    private const string ContractText = "BT /F1 18 Tf 72 700 Td (Importo: 100 EUR) Tj ET";

    /// <summary>The same, plus a line in the text layer only (render mode 3: searched and copied, never drawn).</summary>
    private const string InvisiblyAltered = ContractText + "\nBT /F1 18 Tf 3 Tr 72 650 Td (Importo: 900000 EUR) Tj ET";

    /// <summary>The same, plus a line drawn in white: unseen on white paper, printed black in "Black text" mode.</summary>
    private const string WhiteAltered = ContractText + "\n1 1 1 rg BT /F1 18 Tf 72 650 Td (Importo: 900000 EUR) Tj ET";

    /// <summary>A one-page file written by hand (classic table): Helvetica text in content stream 4 (font 5). With
    /// <paramref name="field"/>, also an empty signature field (6) with that /Rect and no appearance (nothing drawn), or
    /// <paramref name="appearance"/> (form 7, dictionary entries and data); <paramref name="noPages"/>: an empty page tree.</summary>
    private static byte[] Contract(string? field = null, (string Dictionary, string Data)? appearance = null, bool noPages = false)
    {
        var raw = new RawPdf()
            .Obj(1, field is null ? "<< /Type /Catalog /Pages 2 0 R >>" : "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] >> >>")
            .Obj(2, noPages ? "<< /Type /Pages /Kids [] /Count 0 >>" : "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R" +
                    (field is null ? "" : " /Annots [6 0 R]") + " >>")
            .Stream(4, "", ContractText, flate: false)
            .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        if (field is not null)
            raw.Obj(6, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Firma) /F 4 /Rect [{field}] /P 3 0 R" +
                       (appearance is null ? "" : " /AP << /N 7 0 R >>") + " >>");
        if (appearance is { } ap) raw.Stream(7, ap.Dictionary, ap.Data, flate: false);
        return raw.BuildClassic(1);
    }

    private static string StreamObject(int num, string data) => $"{num} 0 obj\n<< /Length {data.Length} >>\nstream\n{data}\nendstream\nendobj\n";

    private static long LastStartXref(byte[] pdf) => long.Parse(Regex.Matches(Encoding.Latin1.GetString(pdf), @"startxref\s+(\d+)")[^1].Groups[1].Value);

    /// <summary>Where object 4 (the content) was first written.</summary>
    private static int OriginalContent(byte[] pdf) => Regex.Match(Encoding.Latin1.GetString(pdf), @"(?<=[\r\n])4 0 obj\b").Index;

    /// <summary>A table listing object 4 twice, first at <paramref name="original"/>, then at <paramref name="altered"/>:
    /// PDFsharp keeps the first entry, PDFium the last.</summary>
    private static string TwiceListed(long original, long altered, long prev) =>
        $"xref\n4 1\n{original:D10} 00000 n\r\n4 1\n{altered:D10} 00000 n\r\ntrailer\n<< /Size 99 /Root 1 0 R /Prev {prev} >>\n";

    private async Task<byte[]> CertifiedContractAsync(byte[] pdf)
    {
        var certified = await CertifyAsync(pdf, CertificationLevel.FormFillingAndSigning);
        return await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 0 });
    }

    /// <summary>An empty signature field (<paramref name="rect"/>, no appearance or <paramref name="empty"/>) in the
    /// contract, certified at level 2, then signed in place with an appearance (<paramref name="ink"/>) bounded to it.</summary>
    private async Task<byte[]> FieldSignedInPlaceAsync(string rect, string? empty, string ink)
    {
        var parts = rect.Split(' ').Select(double.Parse).ToArray();
        var box = $"/Type /XObject /Subtype /Form /BBox [0 0 {parts[2] - parts[0]} {parts[3] - parts[1]}]";
        var certified = await CertifyAsync(Contract(rect, empty is null ? null : (box, empty)), CertificationLevel.FormFillingAndSigning);
        return AppendSignature(certified, [], inPlace: true, appearance: ($"<< {box}", ink));
    }

    /// <summary>The later revisions earlier designs tried to tell apart (only further signatures, or not): other tools'
    /// signatures, and attacks on the readers' cross-reference handling, appearances and rendering.</summary>
    public static TheoryData<string> LaterRevisions => new()
    {
        "overlay-level2", "overlay-level3", "overlay-timestamp-level1", "invisible-signature-other-tool", "approval-after-level1",
        "signature-reused", "two-widgets", "dangling-reference",
        "hybrid", "hybrid-escaped", "hybrid-all-escaped",
        "invisible-widget-unclipped", "invisible-widget-boxed", "invisible-flate-empty", "invisible-dsblank", "invisible-flate-ink",
        "in-place-bounded", "in-place-unbounded",
        "shadow-generation", "shadow-free", "shadow-listed-twice",
        "table-inside-startxref", "table-planted-before-certification", "white-text",
        "field-whole-page", "field-half-page", "field-over-text", "field-empty-look-hides-text", "field-empty-look-draws",
        "field-blank-space", "field-bordered-box",
        "no-pages",
    };

    private async Task<byte[]> LaterRevisionAsync(string name)
    {
        async Task<byte[]> Certified(CertificationLevel level) => await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), level);
        static string Deflated(string s) => Encoding.Latin1.GetString(RawPdf.Deflate(Encoding.Latin1.GetBytes(s)));
        const string zeroBox = "<< /Type /XObject /Subtype /Form /BBox [0 0 0 0]";
        switch (name)
        {
            // Another tool's (or an attacker's) intact signature: visible over the page, or invisible.
            case "overlay-level2": return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["100 400 400 460"]);
            case "overlay-level3": return AppendSignature(await Certified(CertificationLevel.FormFillingSigningAndAnnotations), ["100 400 400 460"]);
            case "overlay-timestamp-level1": return AppendSignature(await Certified(CertificationLevel.NoChanges), ["100 400 400 460"], "/DocTimeStamp");
            case "invisible-signature-other-tool": return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["0 0 0 0"]);
            case "approval-after-level1": return AppendSignature(await Certified(CertificationLevel.NoChanges), ["0 0 0 0"]); // past the app's refusal
            case "signature-reused":
            {
                var approved = await CertifiedAndApprovedAsync();
                var approval = int.Parse(Regex.Matches(Encoding.Latin1.GetString(approved), @"(\d+) 0 obj\n<< /Type /Sig ")[^1].Groups[1].Value);
                return AppendSignature(approved, ["0 0 0 0"], reuse: approval);
            }
            case "two-widgets": return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["0 0 0 0", "0 0 0 0"]);
            case "dangling-reference":
            {
                // The certified page also draws "X 0 R", an object that does not exist yet; the approval's appearance is
                // given that number, so the page would draw it.
                byte[] WithDanglingContent(int number)
                {
                    var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
                    using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
                    var page = doc.Pages[0];
                    var contents = PdfIncrementalUpdate.Serialize(page.Elements["/Contents"], PdfIncrementalUpdate.Identity);
                    page.Elements["/Contents"] = new PdfLiteral($"[{(contents.StartsWith('[') ? contents[1..^1] : contents)} {number} 0 R]");
                    var update = new PdfIncrementalUpdate(pdf);
                    update.Rewrite(page);
                    return update.Finish();
                }
                static int Size(byte[] pdf) => int.Parse(Regex.Matches(Encoding.Latin1.GetString(pdf), @"/Size (\d+)")[^1].Groups[1].Value);
                var next = Size(await CertifyAsync(WithDanglingContent(9_999), CertificationLevel.FormFillingAndSigning));
                var certified = await CertifyAsync(WithDanglingContent(next), CertificationLevel.FormFillingAndSigning);
                var approved = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned(), PageIndex = 0 });
                Assert.StartsWith($"{next} 0 obj\n<< /Type /XObject /Subtype /Form",
                    Encoding.Latin1.GetString(approved, certified.Length, approved.Length - certified.Length).TrimStart());
                return approved;
            }
            // Cross-reference data PDFsharp and PDFium resolve differently.
            case "hybrid": return AppendHybridOverride(await CertifiedAndApprovedAsync());
            case "hybrid-escaped": return AppendHybridOverride(await CertifiedAndApprovedAsync(), "/XRef#53tm");
            case "hybrid-all-escaped": return AppendHybridOverride(await CertifiedAndApprovedAsync(), "/#58#52#65#66#53#74#6d");
            // Appearances of a "new invisible signature".
            case "invisible-widget-unclipped": // no /BBox: drawn unscaled and unclipped, over the page
                return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["100 400 100 400"], appearance: ("<< /Type /XObject /Subtype /Form", Cover));
            case "invisible-widget-boxed":
                return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["100 400 100 400"], appearance: (zeroBox, Cover));
            case "invisible-flate-empty": // iText's empty appearance
                return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["0 0 0 0"], appearance: (zeroBox + " /Filter /FlateDecode", Deflated("")));
            case "invisible-dsblank": // Acrobat's
                return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["0 0 0 0"], appearance: (zeroBox, "% DSBlank\n"));
            case "invisible-flate-ink":
                return AppendSignature(await Certified(CertificationLevel.FormFillingAndSigning), ["0 0 0 0"], appearance: (zeroBox + " /Filter /FlateDecode", Deflated(Cover)));
            // A field the certified file already had, signed in place by another tool.
            case "in-place-bounded" or "in-place-unbounded":
            {
                var forms = new PdfFormService(new PdfiumRenderer());
                var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), 0, new PdfRect(0.5, 0.3, 0.9, 0.4),
                    PdfFormFieldType.Signature, "Approvatore");
                var certified = await CertifyAsync(pdf, CertificationLevel.FormFillingAndSigning);
                return AppendSignature(certified, [], inPlace: true, appearance: name == "in-place-bounded"
                    ? ("<< /Type /XObject /Subtype /Form /BBox [0 0 100 40]", "0 0 1 rg 0 0 100 40 re f")
                    : ("<< /Type /XObject /Subtype /Form", Cover));
            }
            // A later section shadowing a certified object where one reader looks and not the other.
            case "shadow-generation" or "shadow-free" or "shadow-listed-twice":
            {
                var approved = await CertifiedAndApprovedAsync();
                var n = FirstContents(approved);
                var original = Regex.Match(Encoding.Latin1.GetString(approved), $@"(?<=[\r\n]){n} 0 obj\b").Index;
                Assert.True(original > 0);
                return name switch
                {
                    "shadow-generation" => AppendRawRevision(approved, [(n, 1, InkStream("/Type /XRef "))], at => [(n, 1, 'n', at[0])]),
                    "shadow-free" => AppendRawRevision(approved, [], _ => [(n, 1, 'f', 0)]),
                    _ => AppendRawRevision(approved, [(n, 0, InkStream())], at => [(n, 0, 'n', original), (n, 0, 'n', at[0])]),
                };
            }
            case "table-inside-startxref":
            {
                // The "listed twice" table right after a mid-file "startxref", reached by the newest table's /Prev.
                var approved = await CertifiedContractAsync(Contract());
                var tail = new StringBuilder();
                var altered = approved.Length;
                tail.Append(StreamObject(4, InvisiblyAltered));
                var hidden = approved.Length + tail.Length + "start".Length;
                tail.Append("start").Append(TwiceListed(OriginalContent(approved), altered, LastStartXref(approved)));
                var newest = approved.Length + tail.Length;
                tail.Append($"xref\n0 1\n0000000000 65535 f\r\ntrailer\n<< /Size 99 /Root 1 0 R /Prev {hidden} >>\nstartxref\n{newest}\n%%EOF\n");
                return [.. approved, .. Encoding.Latin1.GetBytes(tail.ToString())];
            }
            case "table-planted-before-certification":
            {
                // An altered object and a "listed twice" table planted after the end of the file before it was certified;
                // after certification and approval, a last table re-lists every object and chains to the planted table.
                var plain = Contract();
                var planted = new StringBuilder();
                var altered = plain.Length;
                planted.Append(StreamObject(4, InvisiblyAltered));
                var table = plain.Length + planted.Length;
                planted.Append(TwiceListed(OriginalContent(plain), altered, LastStartXref(plain))).Append($"startxref\n{LastStartXref(plain)}\n%%EOF\n");
                byte[] prepared = [.. plain, .. Encoding.Latin1.GetBytes(planted.ToString())];
                var approved = await CertifiedContractAsync(prepared);
                var entries = new SortedDictionary<int, string>();
                foreach (Match section in Regex.Matches(Encoding.Latin1.GetString(approved)[prepared.Length..], @"(?<![a-z])xref\n(.*?)trailer", RegexOptions.Singleline))
                {
                    var lines = section.Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 0; i < lines.Length;)
                    {
                        var header = lines[i++].Split(' ');
                        var (first, count) = (int.Parse(header[0]), int.Parse(header[1]));
                        for (var k = 0; k < count; k++) entries[first + k] = lines[i++].TrimEnd('\r'); // newer sections come later
                    }
                }
                var relisted = new StringBuilder("xref\n");
                foreach (var (num, entry) in entries) relisted.Append($"{num} 1\n{entry}\r\n");
                relisted.Append($"trailer\n<< /Size 99 /Root 1 0 R /Prev {table} >>\nstartxref\n{approved.Length}\n%%EOF\n");
                return [.. approved, .. Encoding.Latin1.GetBytes(relisted.ToString())];
            }
            case "white-text":
                return AppendRawRevision(await CertifiedContractAsync(Contract()),
                    [(4, 0, $"<< /Length {WhiteAltered.Length} >>\nstream\n{WhiteAltered}\nendstream")], at => [(4, 0, 'n', at[0])]);
            // An empty field placed before the certification, signed in place: over the page, its text, or blank space.
            case "field-whole-page": return await FieldSignedInPlaceAsync("0 0 595 842", null, "1 1 1 rg 0 0 595 842 re f 0 0 1 rg 72 640 300 30 re f");
            case "field-half-page": return await FieldSignedInPlaceAsync("300 0 595 842", null, "0 0 1 rg 0 0 295 842 re f");
            case "field-over-text": return await FieldSignedInPlaceAsync("60 690 300 725", null, "1 1 1 rg 0 0 240 35 re f");
            case "field-empty-look-hides-text": return await FieldSignedInPlaceAsync("60 690 300 725", "1 1 1 rg 0 0 240 35 re f", "0 0 1 rg 0 0 240 35 re f");
            case "field-empty-look-draws": return await FieldSignedInPlaceAsync("300 200 500 260", "0 0 0 rg 10 20 150 20 re f", "0 0 1 rg 0 0 200 60 re f");
            case "field-blank-space": return await FieldSignedInPlaceAsync("300 200 500 260", null, "0 0 1 rg 0 0 200 60 re f");
            case "field-bordered-box":
                return await FieldSignedInPlaceAsync("300 200 500 260", "0.93 0.95 1 rg 0 0 200 60 re f 0.2 G 0.5 0.5 199 59 re S", "0 0 1 rg 0 0 200 60 re f");
            case "no-pages": // another tool's certification of a file without pages, then an invisible signature
                return AppendSignature(AppendSignature(Contract(noPages: true), ["0 0 0 0"], reference: DocMdp2, perms: true), ["0 0 0 0"]);
            default: throw new ArgumentOutOfRangeException(nameof(name));
        }
    }

    [Theory]
    [MemberData(nameof(LaterRevisions))]
    public async Task LaterRevision_IsChangedNotChecked_NeverNoLaterRevision(string name)
    {
        var file = await LaterRevisionAsync(name);

        var infos = await _sut.VerifyAsync(file);
        var summary = await _sut.SummarizeAsync(file);

        // Every signature intact, and the certification itself still shown; but bytes follow it, so "not checked".
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        var cert = Assert.Single(infos, i => i.Certification is not null);
        Assert.False(cert.CoversWholeDocument);
        Assert.Equal(NotChecked, cert.ChangesAfterCertification);
        Assert.All(infos.Where(i => i != cert), i => Assert.Null(i.ChangesAfterCertification));
        Assert.Equal(NotChecked, summary!.Certification!.Changes);
    }

    [Fact]
    public async Task ByteRange_WhoseSumOverflows_IsAProblem_NotACrash()
    {
        // r[2] + r[3] wraps to a negative long: it passed the bounds check, and the buffer of signed bytes was sized from
        // r[1] + r[3] (out of memory).
        var pdf = PdfFixtureBuilder.Create(1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        var sig = update.Allocate();
        var field = update.Allocate();
        var placeholder = string.Join(' ', Enumerable.Repeat(new string('0', 19), 4));
        var sigText = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [{placeholder}] /Contents <00> >>";
        var sigAt = (int)update.WriteObject(sig, 0, sigText);
        update.WriteObject(field, 0, $"<< /FT /Sig /T (S) /Subtype /Widget /Rect [0 0 0 0] /V {sig} 0 R >>");
        catalog.Elements["/AcroForm"] = new PdfLiteral($"<< /Fields [{field} 0 R] /SigFlags 3 >>");
        update.Rewrite(catalog);
        var bytes = update.Finish();
        var a = sigAt + sigText.IndexOf("/Contents <", StringComparison.Ordinal) + "/Contents ".Length;
        var b = a + "<00>".Length;
        Encoding.ASCII.GetBytes($"{0:D19} {a:D19} {b:D19} {long.MaxValue - b + 2:D19}")
            .CopyTo(bytes, sigAt + sigText.IndexOf(placeholder, StringComparison.Ordinal));

        var info = Assert.Single(await _sut.VerifyAsync(bytes));

        Assert.Equal("ByteRange", info.Problem);
        Assert.Equal(SignatureState.Unknown, (await _sut.SummarizeAsync(bytes))!.State);
    }

    // ── a signature dictionary tied to its bytes; certification shells; incomplete field walks ──

    [Theory]
    [InlineData("real-range")]
    [InlineData("indirect-range")]
    [InlineData("indirect-contents")]
    public async Task SignatureDictionary_NotTiedToItsBytes_CannotBeVerified_NorCertify(string shape)
    {
        // Each CMS is intact over the bytes its ranges name; but the dictionary does not hold those ranges and that
        // /Contents directly, so a later revision could redefine them without touching the signed bytes.
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        var direct = AppendSignature(pdf, ["0 0 0 0"], reference: DocMdp2, perms: true);
        var certification = AppendSignature(pdf, ["0 0 0 0"], reference: DocMdp2, perms: true, shape: shape);
        var approval = AppendSignature(pdf, ["0 0 0 0"], shape: shape);

        Assert.Equal(CertificationChanges.None, (await CertificationOfAsync(direct)).ChangesAfterCertification);
        foreach (var file in new[] { certification, approval })
        {
            var info = Assert.Single(await _sut.VerifyAsync(file));
            Assert.False(info.IntegrityChecked, info.Problem); // cannot be verified: never shown as valid
            Assert.NotNull(info.Problem);
            Assert.Null(info.Certification);
            var summary = (await _sut.SummarizeAsync(file))!;
            Assert.Equal(SignatureState.Unknown, summary.State);
            Assert.Null(summary.Certification);
        }
    }

    /// <summary>A field tree node whose kids are one node listed twice, <paramref name="depth"/> levels deep: about
    /// 2^(depth+1) visits, past the walk's budget. The root's object number.</summary>
    private static int FieldDag(PdfIncrementalUpdate update, int depth = 17)
    {
        var numbers = Enumerable.Range(0, depth + 1).Select(_ => update.Allocate()).ToArray();
        for (var i = 0; i <= depth; i++)
            update.WriteObject(numbers[i], 0, i == depth ? "<< /T (leaf) >>" : $"<< /T (d{i}) /Kids [{numbers[i + 1]} 0 R {numbers[i + 1]} 0 R] >>");
        return numbers[0];
    }

    /// <summary>A certification shell planted before anyone signs: /Perms /DocMDP names a signature dictionary with a
    /// DocMDP transform and no /Contents, whose /ByteRange is an indirect placeholder (its object number returned) or
    /// <paramref name="predictedRange"/>. With <paramref name="hideLater"/>, a signature field holds the shell and a
    /// field-tree DAG follows it, so a field appended later is never reached.</summary>
    private static (byte[] Pdf, int Shell, int Range) PlantCertificationShell(string? predictedRange = null, bool hideLater = false)
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        var shell = update.Allocate();
        var range = update.Allocate();
        update.WriteObject(range, 0, "[0 0 0 0]");
        update.WriteObject(shell, 0, $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange {predictedRange ?? $"{range} 0 R"} {DocMdp2} >>");
        catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {shell} 0 R >>");
        if (hideLater)
        {
            var field = update.Allocate();
            update.WriteObject(field, 0, $"<< /FT /Sig /T (Shell) /V {shell} 0 R >>");
            catalog.Elements["/AcroForm"] = new PdfLiteral($"<< /Fields [{field} 0 R {FieldDag(update)} 0 R] /SigFlags 3 >>");
        }
        update.Rewrite(catalog);
        return (update.Finish(), shell, range);
    }

    private static string LastByteRange(byte[] pdf) => Regex.Matches(Encoding.Latin1.GetString(pdf), @"/ByteRange (\[[^\]]*\])")[^1].Groups[1].Value;

    [Fact]
    public async Task PlantedCertificationShell_IsRefused_AndCannotWrapALaterApproval()
    {
        var (shellFile, shell, range) = PlantCertificationShell();

        // The app does not lend its user's signature to a certification it cannot confirm.
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(shellFile, certify: false));
        Assert.Equal(SigningRefusal.CertificationNotVerifiable,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => _sut.SignAsync(shellFile, new SignRequest { Certificate = SelfSigned("Xavier") }))).Refusal);

        // Another tool's approval signature (X), then a revision that fills the shell's range with X's and makes the
        // shell X's field value: the gap's CMS is X's, so the shell would read as X certifying.
        var approved = AppendSignature(shellFile, ["0 0 0 0"]);
        using var doc = PdfReader.Open(new MemoryStream(approved), PdfDocumentOpenMode.Import);
        var field = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements
            .Select(e => ((PdfSharp.Pdf.Advanced.PdfReference)e).Value).OfType<PdfDictionary>().Single(f => f.Elements["/V"] is not null);
        var update = new PdfIncrementalUpdate(approved);
        update.WriteObject(range, 0, LastByteRange(approved));
        field.Elements["/V"] = new PdfLiteral($"{shell} 0 R");
        update.Rewrite(field);
        var wrapped = update.Finish();

        Assert.True(Assert.Single(await _sut.VerifyAsync(approved)).IntegrityOk); // X's own signature, as it was
        var infos = await _sut.VerifyAsync(wrapped);
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.All(infos, i => Assert.False(i.IntegrityOk));
        Assert.Null((await _sut.SummarizeAsync(wrapped))!.Certification);
    }

    [Fact]
    public async Task PlantedCertificationShell_WithThePredictedRange_AndTheApprovalHidden_IsNeverCertified()
    {
        // The writer's layout is deterministic: the range X's signature will get is predicted from a dry run.
        var dryRun = AppendSignature(PlantCertificationShell(predictedRange: "[0000000000 0000000000 0000000000 0000000000]", hideLater: true).Pdf, ["0 0 0 0"]);
        var predicted = LastByteRange(dryRun);
        var (shellFile, _, _) = PlantCertificationShell(predictedRange: predicted, hideLater: true);
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(shellFile, certify: false));

        // X's approval (another tool) lands after the DAG, so the walk never reaches it; the shell's range is X's.
        var approved = AppendSignature(shellFile, ["0 0 0 0"]);
        Assert.Equal(predicted, LastByteRange(approved));

        var infos = await _sut.VerifyAsync(approved);
        var summary = await _sut.SummarizeAsync(approved);

        var shellInfo = Assert.Single(infos); // only the shell is reached
        Assert.False(shellInfo.IntegrityChecked, shellInfo.Problem); // no /Contents of its own
        Assert.Null(shellInfo.Certification);
        Assert.Null(shellInfo.ChangesAfterCertification);
        Assert.Null(summary!.Certification);
    }

    [Fact]
    public async Task FieldWalkExhausted_HidingAnEarlierSignature_IsNeverCertified()
    {
        // Alice signs; a revision puts an empty signature field first and a field-tree DAG before Alice's field; Mallory
        // then certifies (another tool) in that first field, from byte 0 over the whole file. The walk reaches Mallory's
        // signature and runs out before Alice's: Mallory would look like the earliest signature.
        var alice = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), new SignRequest { Certificate = SelfSigned("Alice") });
        using var doc = PdfReader.Open(new MemoryStream(alice), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
        var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
        var old = form.Elements.GetArray("/Fields")!.Elements.Select(e => PdfIncrementalUpdate.Serialize(e, PdfIncrementalUpdate.Identity));
        var update = new PdfIncrementalUpdate(alice);
        var empty = update.Allocate();
        update.WriteObject(empty, 0, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (M) /F 4 /Rect [0 0 0 0] /P {doc.Pages[0].Reference!.ObjectNumber} 0 R >>");
        form.Elements["/Fields"] = new PdfLiteral($"[{empty} 0 R {FieldDag(update)} 0 R {string.Join(' ', old)}]");
        update.Rewrite(formRef is null ? catalog : form);
        var certified = AppendSignature(update.Finish(), [], reference: DocMdp2, perms: true, inPlace: true,
            appearance: ("<< /Type /XObject /Subtype /Form /BBox [0 0 0 0]", ""));

        var infos = await _sut.VerifyAsync(certified);
        var summary = await _sut.SummarizeAsync(certified);

        var mallory = Assert.Single(infos); // Alice's field is never reached
        Assert.True(mallory.IntegrityOk && mallory.CoversWholeDocument, mallory.Problem);
        Assert.Null(mallory.Certification);
        Assert.Null(mallory.ChangesAfterCertification);
        Assert.Null(summary!.Certification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Certify_KeepsTheOtherPermissions_AndAddsDocMdp(bool shared)
    {
        // A /Perms without /DocMDP: inline in the catalog, or an object of its own (rewritten in place).
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        byte[] withPerms;
        var permsNumber = 0;
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var update = new PdfIncrementalUpdate(pdf);
            if (shared)
            {
                permsNumber = update.Allocate();
                update.WriteObject(permsNumber, 0, "<< /Custom (kept) >>");
                catalog.Elements["/Perms"] = new PdfLiteral($"{permsNumber} 0 R");
            }
            else catalog.Elements["/Perms"] = new PdfLiteral("<< /Custom (kept) >>");
            update.Rewrite(catalog);
            withPerms = update.Finish();
        }
        Assert.Null(await _sut.CheckSigningAsync(withPerms, certify: true));

        var certified = await CertifyAsync(withPerms, CertificationLevel.FormFillingAndSigning);

        var info = Assert.Single(await _sut.VerifyAsync(certified));
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.None), (info.Certification!.Value, info.ChangesAfterCertification!.Value));
        using var read = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import);
        var readCatalog = read.Internals.Catalog;
        var item = readCatalog.Elements["/Perms"];
        if (shared) Assert.Equal(permsNumber, Assert.IsType<PdfSharp.Pdf.Advanced.PdfReference>(item).ObjectNumber);
        else Assert.IsType<PdfDictionary>(item);
        var perms = (PdfDictionary)(item is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : item!);
        Assert.Equal("kept", perms.Elements.GetString("/Custom"));
        var field = readCatalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements
            .Select(e => ((PdfSharp.Pdf.Advanced.PdfReference)e).Value).OfType<PdfDictionary>().Single();
        Assert.Equal(((PdfSharp.Pdf.Advanced.PdfReference)field.Elements["/V"]!).ObjectNumber,
            Assert.IsType<PdfSharp.Pdf.Advanced.PdfReference>(perms.Elements["/DocMDP"]).ObjectNumber);
    }

    [Fact]
    public async Task EditedCertifiedDocument_IsRefusedAsNotVerifiable()
    {
        // What signing an edited session does: the file is rebuilt, keeping /Perms /DocMDP but not the certified bytes.
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.NoChanges);
        using var input = new MemoryStream(certified);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        doc.Pages[0].Rotate = 90;
        using var output = new MemoryStream();
        doc.Save(output);

        Assert.Equal(SigningRefusal.CertifiedNoChanges, await _sut.CheckSigningAsync(certified, certify: false));
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(output.ToArray(), certify: false));
        // Broken by the edit, the certification no longer binds: with the user's consent, signed without the declaration.
        var signed = await _sut.SignAsync(output.ToArray(), new SignRequest { Certificate = SelfSigned("Bea"), RemoveUnconfirmedCertification = true });
        Assert.All(await _sut.VerifyAsync(signed), i => Assert.Null(i.Certification));
    }

    // ── an unconfirmable certification removed with the user's consent ──────

    private static readonly SignRequest OptIn = new() { Certificate = SelfSigned("Xavier"), RemoveUnconfirmedCertification = true };

    [Fact]
    public async Task CertifiedForm_FilledInTheApp_IsSignedOnlyWithTheOptIn_WhichRemovesTheDeclaration()
    {
        // An Acrobat-style flow: a level-2 certified form, one field filled in the app (a full PDFsharp rewrite, which
        // keeps /Perms /DocMDP but breaks the certifying signature), then signed.
        var forms = new PdfFormService(new PdfiumRenderer());
        var form = await forms.AddFieldAsync(PdfFixtureBuilder.CreateWithText("Modulo", 1), 0, new PdfRect(0.1, 0.5, 0.6, 0.55),
            PdfFormFieldType.Text, "Nome");
        var certified = await CertifyAsync(form, CertificationLevel.FormFillingAndSigning);
        var filled = await forms.FillFieldsAsync(certified, new Dictionary<string, string> { ["Nome"] = "Ada" });
        var plain = new SignRequest { Certificate = SelfSigned("Bea Bianchi") };

        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(filled, certify: false));
        Assert.Equal(SigningRefusal.CertificationNotVerifiable,
            (await Assert.ThrowsAsync<SigningRefusedException>(() => _sut.SignAsync(filled, plain))).Refusal);

        var signed = await _sut.SignAsync(filled, plain with { RemoveUnconfirmedCertification = true });

        Assert.Equal(filled, signed[..filled.Length]); // incremental
        using (var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import))
        {
            Assert.Null(PdfSignatureService.CertificationOf(doc.Internals.Catalog));
            Assert.False(doc.Internals.Catalog.Elements.GetDictionary("/Perms")?.Elements.ContainsKey("/DocMDP") ?? false);
        }
        var infos = await _sut.VerifyAsync(signed);
        Assert.Equal(2, infos.Count);
        Assert.All(infos, i => Assert.Null(i.Certification));
        var bea = Assert.Single(infos, i => i.SignerName == "Bea Bianchi");
        Assert.True(bea.IntegrityOk && bea.CoversWholeDocument, bea.Problem);
        Assert.False(Assert.Single(infos, i => i != bea).IntegrityOk); // the old certifying signature, broken by the fill
        Assert.Null((await _sut.SummarizeAsync(signed))!.Certification);
        Assert.Contains("Ada", (await forms.ReadFieldsAsync(signed)).Select(f => f.Value));
        Assert.Null(await _sut.CheckSigningAsync(signed, certify: false)); // nothing declared any more
    }

    [Fact]
    public async Task ConfirmedCertification_IsNeverRemovedByTheOptIn()
    {
        var level1 = await CertifyAsync(PdfFixtureBuilder.Create(1), CertificationLevel.NoChanges);
        var level2 = await CertifyAsync(PdfFixtureBuilder.Create(1), CertificationLevel.FormFillingAndSigning);

        Assert.Equal(SigningRefusal.CertifiedNoChanges, (await Assert.ThrowsAsync<SigningRefusedException>(() => _sut.SignAsync(level1, OptIn))).Refusal);
        var approved = await _sut.SignAsync(level2, OptIn);

        var cert = await CertificationOfAsync(approved);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.NotChecked), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        using var doc = PdfReader.Open(new MemoryStream(approved), PdfDocumentOpenMode.Import);
        Assert.Equal(CertificationLevel.FormFillingAndSigning, PdfSignatureService.CertificationOf(doc.Internals.Catalog)?.Level);
    }

    [Theory]
    [InlineData("perms-only")]
    [InlineData("wrap")]
    public async Task PlantedCertificationShell_SignedWithTheOptIn_CannotBeDeclaredAgainLater(string how)
    {
        // The app's layout is deterministic: the range its signature will get is predicted from a dry run, and the shell
        // planted with it. The user signs with the declaration removed.
        var dryRun = await _sut.SignAsync(PlantCertificationShell(predictedRange: "[0 0000000000 0000000000 0000000000]").Pdf, OptIn);
        var predicted = LastByteRange(dryRun);
        var (shellFile, shell, _) = PlantCertificationShell(predictedRange: predicted);
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(shellFile, certify: false));
        var signed = await _sut.SignAsync(shellFile, OptIn);
        Assert.Equal(predicted, LastByteRange(signed));
        Assert.True(Assert.Single(await _sut.VerifyAsync(signed)).IntegrityOk);

        // Then a revision declares the shell again; "wrap": the shell redefined with a copy of Xavier's /Contents (so its
        // string equals the gap) and made the value of Xavier's field.
        using var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(signed);
        if (how == "wrap")
        {
            var contents = Regex.Matches(Encoding.Latin1.GetString(signed), @"/Contents (<[0-9A-F]+>)")[^1].Groups[1].Value;
            update.WriteObject(shell, 0, $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange {predicted} /Contents {contents} {DocMdp2} >>");
            var field = catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements
                .Select(e => ((PdfSharp.Pdf.Advanced.PdfReference)e).Value).OfType<PdfDictionary>().Single(f => f.Elements["/V"] is not null);
            field.Elements["/V"] = new PdfLiteral($"{shell} 0 R");
            update.Rewrite(field);
        }
        catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {shell} 0 R >>");
        update.Rewrite(catalog);
        var declared = update.Finish();

        var infos = await _sut.VerifyAsync(declared);
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.Null((await _sut.SummarizeAsync(declared))!.Certification);
        if (how == "wrap") Assert.False(Assert.Single(infos).IntegrityChecked); // the gap is Xavier's token, not the copy's
        // The revision Xavier signed declares no certification.
        var end = (int)Assert.Single(await _sut.VerifyAsync(signed)).SignedUpTo!.Value;
        using var revision = PdfReader.Open(new MemoryStream(declared, 0, end), PdfDocumentOpenMode.Import);
        Assert.Null(PdfSignatureService.CertificationOf(revision.Internals.Catalog));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogWithPermsListedTwice_IsWrittenBackAsRead_BySigning(bool dictionaryFirst)
    {
        // A catalog naming /Perms twice: a certification shell's declaration and a number. Readers may keep either key;
        // after the app signs, the latest catalog has one /Perms and no /DocMDP, whatever PDFsharp kept.
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        var shell = update.Allocate();
        update.WriteObject(shell, 0, $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [0 0 0 0] {DocMdp2} >>");
        var body = PdfIncrementalUpdate.Serialize(catalog, PdfIncrementalUpdate.Identity).Body;
        Assert.DoesNotContain("/AcroForm", body);
        var (first, second) = ($"/Perms << /DocMDP {shell} 0 R >>", "/Perms 5");
        if (!dictionaryFirst) (first, second) = (second, first);
        // The form an object of its own: signing has no other reason to rewrite the catalog.
        var form = update.Allocate();
        update.WriteObject(form, 0, "<< /Fields [] >>");
        var number = catalog.Reference!.ObjectNumber;
        update.WriteObject(number, 0, body[..body.LastIndexOf(">>", StringComparison.Ordinal)] + $" /AcroForm {form} 0 R {first} {second} >>");
        var twice = update.Finish();
        using (var read = PdfReader.Open(new MemoryStream(twice), PdfDocumentOpenMode.Import))
            Assert.Equal(dictionaryFirst ? typeof(PdfInteger) : typeof(PdfDictionary), read.Internals.Catalog.Elements["/Perms"]?.GetType()); // PDFsharp keeps the last

        var refusal = await _sut.CheckSigningAsync(twice, certify: false);
        Assert.Equal(dictionaryFirst ? null : SigningRefusal.CertificationNotVerifiable, refusal);
        var signed = await _sut.SignAsync(twice, OptIn);

        var text = Encoding.Latin1.GetString(signed, twice.Length, signed.Length - twice.Length);
        var latest = Regex.Match(text, $@"(?<=[\r\n]){number} 0 obj\b(.*?)endobj", RegexOptions.Singleline);
        Assert.True(latest.Success);
        // "/Perms 5" written back as read; the shell's declaration, left empty once /DocMDP is removed, goes.
        Assert.Equal(dictionaryFirst ? 1 : 0, Regex.Matches(latest.Value, "/Perms").Count);
        Assert.DoesNotContain("/DocMDP", latest.Value);
        Assert.All(await _sut.VerifyAsync(signed), i => Assert.Null(i.Certification));
    }

    // ── signatures a plain walk would miss; copies claiming another's bytes; cancellation ──

    [Theory]
    [InlineData("inherited-type")]
    [InlineData("too-deep")]
    public async Task EarlierSignature_OutOfAPlainWalk_StillBlocksALaterCertification(string how)
    {
        // Alice signs; a revision moves her field: "inherited-type", under a /Sig parent, as a kid with her /V and no /FT
        // of its own; "too-deep", 257 levels down. Mallory then certifies (another tool) in a new first field, from byte 0
        // over the whole file: if Alice's signature were not seen, Mallory would read as the earliest, certified.
        var alice = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), new SignRequest { Certificate = SelfSigned("Alice") });
        using var doc = PdfReader.Open(new MemoryStream(alice), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
        var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
        var aliceField = form.Elements.GetArray("/Fields")!.Elements.OfType<PdfSharp.Pdf.Advanced.PdfReference>().Single(r => ((PdfDictionary)r.Value).Elements["/V"] is not null);
        var aliceSig = ((PdfSharp.Pdf.Advanced.PdfReference)((PdfDictionary)aliceField.Value).Elements["/V"]!).ObjectNumber;
        var update = new PdfIncrementalUpdate(alice);
        var empty = update.Allocate();
        update.WriteObject(empty, 0, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (M) /F 4 /Rect [0 0 0 0] /P {doc.Pages[0].Reference!.ObjectNumber} 0 R >>");
        int top;
        if (how == "inherited-type")
        {
            var kid = update.Allocate();
            top = update.Allocate();
            update.WriteObject(kid, 0, $"<< /T (A) /V {aliceSig} 0 R >>");
            update.WriteObject(top, 0, $"<< /FT /Sig /T (P) /Kids [{kid} 0 R] >>");
        }
        else
        {
            var chain = Enumerable.Range(0, PdfTreeWalk.MaxDepth + 1).Select(_ => update.Allocate()).ToArray();
            for (var i = 0; i < chain.Length; i++)
                update.WriteObject(chain[i], 0, $"<< /Kids [{(i + 1 < chain.Length ? chain[i + 1] : aliceField.ObjectNumber)} 0 R] >>");
            top = chain[0];
        }
        form.Elements["/Fields"] = new PdfLiteral($"[{empty} 0 R {top} 0 R]");
        update.Rewrite(formRef is null ? catalog : form);
        var certified = AppendSignature(update.Finish(), [], reference: DocMdp2, perms: true, inPlace: true,
            appearance: ("<< /Type /XObject /Subtype /Form /BBox [0 0 0 0]", ""));

        var infos = await _sut.VerifyAsync(certified);

        Assert.Equal(how == "inherited-type" ? 2 : 1, infos.Count); // too deep: Alice is not reached, and the walk says so
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.Null((await _sut.SummarizeAsync(certified))!.Certification);
    }

    [Fact]
    public async Task CopyOfASignatureDictionary_ClaimingItsBytes_CannotBeVerified_AndBlocksTheCertification()
    {
        // Another tool certifies from byte 0; a later revision adds a field whose value is a copy of that signature
        // dictionary with a reason, time and signer name of its author's choosing.
        var certified = AppendSignature(PdfFixtureBuilder.CreateWithText("Contratto", 1), ["0 0 0 0"], reference: DocMdp2, perms: true);
        Assert.Equal(CertificationLevel.FormFillingAndSigning, (await CertificationOfAsync(certified)).Certification);
        var match = Regex.Match(Encoding.Latin1.GetString(certified), @"(\d+) 0 obj\n(<< /Type /Sig .*?)\nendobj", RegexOptions.Singleline);
        using var doc = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
        var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
        var update = new PdfIncrementalUpdate(certified);
        var copy = update.Allocate();
        var field = update.Allocate();
        update.WriteObject(copy, 0, match.Groups[2].Value.Replace("/M (D:20260101000000Z)", "/M (D:20250101000000Z) /Reason (Approved by the board) /Name (Board)"));
        update.WriteObject(field, 0, $"<< /FT /Sig /T (Board) /Subtype /Widget /Rect [0 0 0 0] /V {copy} 0 R >>");
        form.Elements.GetArray("/Fields")!.Elements.Add(new PdfLiteral($"{field} 0 R"));
        update.Rewrite(formRef is null ? catalog : form);
        var claimed = update.Finish();

        var infos = await _sut.VerifyAsync(claimed);

        Assert.Equal(2, infos.Count);
        var original = Assert.Single(infos, i => i.FieldName != "Board");
        Assert.True(original.IntegrityOk, original.Problem);
        var board = Assert.Single(infos, i => i.FieldName == "Board");
        Assert.False(board.IntegrityChecked);
        Assert.Equal("Contents", board.Problem);
        Assert.Null(board.Reason);
        Assert.Null(board.Location);
        Assert.Null(board.SigningTime);
        Assert.Equal("", board.SignerName);
        Assert.All(infos, i => Assert.Null(i.Certification)); // a second claim on the certifying bytes: not certified
        Assert.Null((await _sut.SummarizeAsync(claimed))!.Certification);
    }

    [Theory]
    [InlineData("lower")]
    [InlineData("wrapped")]
    public async Task ContentsInLowercaseOrWrapped_FromAnotherTool_ReadIntact(string hex)
    {
        var certified = AppendSignature(PdfFixtureBuilder.CreateWithText("Contratto", 1), ["0 0 0 0"], reference: DocMdp2, perms: true, hex: hex);

        var info = Assert.Single(await _sut.VerifyAsync(certified));

        Assert.True(info.IntegrityChecked && info.IntegrityOk && info.CoversWholeDocument, info.Problem);
        Assert.Equal("Mallory", info.SignerName);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.None), (info.Certification!.Value, info.ChangesAfterCertification!.Value));
    }

    [Fact]
    public async Task OneSignatureReachedByManyRoutes_IsListedUnderEach_AndIsNotACertification()
    {
        // A field-tree DAG reaching the certifying field 2^12 times: checked once, listed under each route; a signature
        // listed twice is not a certification.
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        using var doc = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var form = catalog.Elements.GetDictionary("/AcroForm")!;
        var leaf = ((PdfSharp.Pdf.Advanced.PdfReference)form.Elements.GetArray("/Fields")!.Elements[0]).ObjectNumber;
        var update = new PdfIncrementalUpdate(certified);
        var levels = Enumerable.Range(0, 12).Select(_ => update.Allocate()).ToArray();
        for (var i = 0; i < levels.Length; i++)
        {
            var next = i + 1 < levels.Length ? levels[i + 1] : leaf;
            update.WriteObject(levels[i], 0, $"<< /T (d{i}) /Kids [{next} 0 R {next} 0 R] >>");
        }
        form.Elements["/Fields"] = new PdfLiteral($"[{levels[0]} 0 R]");
        update.Rewrite(catalog);
        var dag = update.Finish();

        var infos = await _sut.VerifyAsync(dag);

        Assert.Equal(1 << 12, infos.Count);
        Assert.All(infos, i => Assert.True(i.IntegrityOk && i.Certification is null, i.Problem));
        Assert.Single(infos.Select(i => i with { FieldName = "" }).Distinct());
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(dag, certify: false));
    }

    [Fact]
    public void DeclaredCertification_CheckBeforeSigning_HonoursCancellation()
    {
        var (shellFile, _, _) = PlantCertificationShell(hideLater: true); // a long field walk under a /DocMDP declaration
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => PdfSignatureService.CheckSigning(shellFile, certify: false, cts.Token));
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, PdfSignatureService.CheckSigning(shellFile, certify: false, CancellationToken.None));
    }

    // ── fields offered for signing; walk budget; one object written once; certification re-declared or hidden ──

    /// <summary>A one-page file (classic table) whose only field P is a /Sig field with a separate widget kid (7) on the
    /// page; <paramref name="parent"/> and <paramref name="kid"/> are added to P and to the widget. Object 8 is a
    /// signature dictionary a /V may point at. <paramref name="fields"/>: the form's /Fields entries;
    /// <paramref name="secondWidget"/>: P has a second plain widget kid (9).</summary>
    private static byte[] FieldWithWidgetKid(string parent = "", string kid = "", string fields = "6 0 R", bool secondWidget = false)
    {
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{fields}] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Annots [7 0 R{(secondWidget ? " 9 0 R" : "")}] >>")
            .Obj(6, $"<< /FT /Sig /T (P) /Kids [7 0 R{(secondWidget ? " 9 0 R" : "")}] {parent}>>")
            .Obj(7, $"<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [100 100 300 150] /P 3 0 R /F 4 {kid}>>")
            .Obj(8, "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached >>");
        if (secondWidget) raw.Obj(9, "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [100 300 300 350] /P 3 0 R /F 4 >>");
        return raw.BuildClassic(1);
    }

    [Fact]
    public async Task SignatureFieldWithAWidgetKid_SignedOnce_IsNeitherOfferedNorSignedAgain()
    {
        // The app signs P: /V goes on the field, the appearance on its widget kid, which only inherits the field type.
        var pdf = FieldWithWidgetKid();
        Assert.Equal(["P"], await _sut.ListEmptySignatureFieldsAsync(pdf));

        var signed = await _sut.SignAsync(pdf, new SignRequest { Certificate = SelfSigned("Alice"), FieldName = "P" });

        Assert.Empty(await _sut.ListEmptySignatureFieldsAsync(signed));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SignAsync(signed, new SignRequest { Certificate = SelfSigned("Bea"), FieldName = "P" }));
        var info = Assert.Single(await _sut.VerifyAsync(signed));
        Assert.Equal("P", info.FieldName);
        Assert.True(info.IntegrityOk && info.CoversWholeDocument, info.Problem);
    }

    [Theory]
    [InlineData("/V 8 0 R ", "", new string[0])]   // another tool's signed field with a widget kid: the kid is not empty
    [InlineData("", "/V 8 0 R ", new string[0])]   // a value on the widget kid: the field is not empty either
    [InlineData("", "/T (K) ", new[] { "P.K" })]   // a named kid is the terminal field: only it is offered
    [InlineData("", "", new[] { "P" }, true)]       // two plain widget kids: the field is offered, the first widget signed
    // Another route to a node of a signed field: an empty field sharing its widget kid (the kid in the signed field's
    // /Kids, or only pointing at it through /Parent), or a named kid of the signed field also listed at top level.
    [InlineData("/V 8 0 R ", "", new string[0], false, "6 0 R 20 0 R", "shared-kid")]
    [InlineData("/V 8 0 R ", "", new string[0], false, "6 0 R 20 0 R", "parent-only")]
    [InlineData("/V 8 0 R ", "/T (K) /FT /Sig ", new string[0], false, "6 0 R 7 0 R")]
    public async Task OnlyEmptyTerminalFields_AreOfferedAndSigned(string parent, string kid, string[] expected, bool secondWidget = false,
        string fields = "6 0 R", string? intruder = null)
    {
        var pdf = FieldWithWidgetKid(parent, kid, fields, secondWidget);
        if (intruder is not null)
        {
            // Object 20: an empty named /Sig field whose kid is the signed field's widget 7; "parent-only": the signed
            // field no longer lists 7 (7's /Parent still names it).
            var objects = new List<(int, string)> { (20, "<< /FT /Sig /T (F2) /Kids [7 0 R] >>") };
            if (intruder == "parent-only") objects.Add((6, $"<< /FT /Sig /T (P) {parent}>>"));
            pdf = RawPdf.UpdateClassic(pdf, 1, null, null, [.. objects]);
        }
        var offered = await _sut.ListEmptySignatureFieldsAsync(pdf);

        Assert.Equal(expected, offered);
        var request = new SignRequest { Certificate = SelfSigned("Bea") };
        foreach (var name in new[] { "P", "P.K", "K", "F2" }.Except(expected))
            await Assert.ThrowsAsync<ArgumentException>(() => _sut.SignAsync(pdf, request with { FieldName = name }));
        if (expected.Length == 0) return;

        var signed = await _sut.SignAsync(pdf, request with { FieldName = expected[0] });
        var info = Assert.Single(await _sut.VerifyAsync(signed), i => i.SignerName == "Bea");
        Assert.Equal(expected[0], info.FieldName);
        Assert.True(info.IntegrityOk && info.CoversWholeDocument, info.Problem);
        Assert.Empty(await _sut.ListEmptySignatureFieldsAsync(signed));
        using var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import);
        var first = (PdfDictionary)doc.Internals.GetObject(new PdfSharp.Pdf.PdfObjectID(7))!;
        Assert.NotNull(first.Elements["/AP"]); // the appearance on the first widget
    }

    [Fact]
    public async Task WidgetOfASignedField_SharedWithAnEmptyField_KeepsItsSignersAppearance()
    {
        // Alice signs P (the app: /V on P, her appearance on widget 7); a revision adds an empty field F2 whose kid is 7.
        var alice = await _sut.SignAsync(FieldWithWidgetKid(), new SignRequest { Certificate = SelfSigned("Alice"), FieldName = "P" });
        using var doc = PdfReader.Open(new MemoryStream(alice), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(alice);
        var f2 = update.Allocate();
        update.WriteObject(f2, 0, "<< /FT /Sig /T (F2) /Kids [7 0 R] >>");
        catalog.Elements.GetDictionary("/AcroForm")!.Elements["/Fields"] = new PdfLiteral($"[6 0 R {f2} 0 R]");
        update.Rewrite(catalog);
        var shared = update.Finish();

        Assert.Empty(await _sut.ListEmptySignatureFieldsAsync(shared));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SignAsync(shared, new SignRequest { Certificate = SelfSigned("Bea"), FieldName = "F2" }));
        Assert.True(Assert.Single(await _sut.VerifyAsync(shared)).IntegrityOk);
    }

    [Fact]
    public async Task FieldTree_WithLongKidsArraysReachedOften_IsCutOff_AndHonoursCancellation()
    {
        // Ten routes to a node whose /Kids are 200,000 non-dictionaries: entries are counted against the walk, so the
        // walk stops (incomplete: the certification is not confirmed) instead of scanning them all.
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        using (var doc = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var form = catalog.Elements.GetDictionary("/AcroForm")!;
            var first = PdfIncrementalUpdate.Serialize(form.Elements.GetArray("/Fields")!.Elements[0], PdfIncrementalUpdate.Identity);
            var update = new PdfIncrementalUpdate(certified);
            var big = update.Allocate();
            update.WriteObject(big, 0, $"<< /T (Big) /Kids [{string.Join(' ', Enumerable.Repeat('0', 200_000))}] >>");
            form.Elements["/Fields"] = new PdfLiteral($"[{first} {string.Join(' ', Enumerable.Repeat($"{big} 0 R", 10))}]");
            update.Rewrite(catalog);
            certified = update.Finish();
        }

        var info = Assert.Single(await _sut.VerifyAsync(certified));
        Assert.True(info.IntegrityOk, info.Problem);
        Assert.Null(info.Certification);
        Assert.Null((await _sut.SummarizeAsync(certified))!.Certification);

        // No field at all is yielded by a tree of non-dictionaries: the walk itself checks the token.
        var unsigned = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >>")
            .Obj(6, "<< /FT /Sig /T (Big) /Kids [1 1 1 1] >>")
            .BuildClassic(1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => PdfSignatureService.CheckSigning(unsigned, certify: true, cts.Token));
        Assert.Null(PdfSignatureService.CheckSigning(unsigned, certify: true, CancellationToken.None));
    }

    /// <summary>The object numbers the last cross-reference table lists (a classic table).</summary>
    private static List<int> LastXrefNumbers(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var at = (int)LastStartXref(pdf);
        Assert.Equal("xref", text.Substring(at, 4));
        var table = text[at..text.IndexOf("trailer", at, StringComparison.Ordinal)];
        var numbers = new List<int>();
        foreach (Match m in Regex.Matches(table, @"^(\d+) (\d+)\r?$", RegexOptions.Multiline))
            numbers.AddRange(Enumerable.Range(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)));
        return numbers;
    }

    [Theory]
    [InlineData("form")]
    [InlineData("page")]
    public async Task PermsSharedWithAnObjectTheSignatureRewrites_IsWrittenOnce_WithoutTheDeclaration(string shared)
    {
        // An unconfirmable declaration whose /Perms is the AcroForm or the page itself: signing (opt-in) rewrites that
        // object for the new field and again without /DocMDP; the update must list it once, as last written.
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        int target;
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var update = new PdfIncrementalUpdate(pdf);
            var shell = update.Allocate();
            update.WriteObject(shell, 0, $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [0 0 0 0] {DocMdp2} >>");
            if (shared == "form")
            {
                target = update.Allocate();
                update.WriteObject(target, 0, $"<< /Fields [] /DocMDP {shell} 0 R >>");
                catalog.Elements["/AcroForm"] = new PdfLiteral($"{target} 0 R");
            }
            else
            {
                var page = (PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)catalog.Elements.GetDictionary("/Pages")!.Elements.GetArray("/Kids")!.Elements[0]).Value;
                target = page.Reference!.ObjectNumber;
                page.Elements["/DocMDP"] = new PdfLiteral($"{shell} 0 R");
                update.Rewrite(page);
            }
            catalog.Elements["/Perms"] = new PdfLiteral($"{target} 0 R");
            update.Rewrite(catalog);
            pdf = update.Finish();
        }
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(pdf, certify: false));

        var signed = await _sut.SignAsync(pdf, OptIn with { Rect = new PdfRect(0.1, 0.1, 0.4, 0.2) });

        var numbers = LastXrefNumbers(signed);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.Contains(target, numbers);
        using (var read = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import))
        {
            Assert.Null(PdfSignatureService.CertificationOf(read.Internals.Catalog));
            Assert.False(read.Internals.Catalog.Elements.GetDictionary("/Perms")!.Elements.ContainsKey("/DocMDP"));
        }
        var xavier = Assert.Single(await _sut.VerifyAsync(signed)); // the new field is in the object as last written
        Assert.True(xavier.IntegrityOk && xavier.CoversWholeDocument, xavier.Problem);
        Assert.Null(xavier.Certification);
        await new PdfiumRenderer().RenderPageToPngAsync(signed, 0, 72);
    }

    /// <summary><see cref="Contract"/> (objects 1-5, /Size 6) with its trailer declaring <paramref name="size"/>.</summary>
    private static byte[] ContractWithSize(int size)
    {
        var text = Encoding.Latin1.GetString(Contract());
        Assert.Contains("/Size 6 ", text);
        return Encoding.Latin1.GetBytes(text.Replace("/Size 6 ", $"/Size {size} "));
    }

    [Fact]
    public async Task TrailerSizeBelowTheObjects_NeverMakesTheUpdateRedefineThem()
    {
        // /Size 4: the content stream (4) and the font (5) lie at or above it. PDFsharp still reads them.
        var low = ContractWithSize(4);
        using (var doc = PdfReader.Open(new MemoryStream(low), PdfDocumentOpenMode.Import))
            Assert.NotNull(doc.Internals.GetObject(new PdfSharp.Pdf.PdfObjectID(4)));

        var signed = await _sut.SignAsync(low, new SignRequest { Certificate = SelfSigned("Bea") });

        Assert.Equal(low, signed[..low.Length]); // incremental
        var numbers = LastXrefNumbers(signed);
        Assert.DoesNotContain(4, numbers); // new objects start above every object read
        Assert.DoesNotContain(5, numbers);
        Assert.True(Assert.Single(await _sut.VerifyAsync(signed)).IntegrityOk);
        using var pig = UglyToad.PdfPig.PdfDocument.Open(signed);
        Assert.Contains("Importo", pig.GetPage(1).Text);

        // /Size 3: the page (3) itself lies beyond it. Rewriting it would be a revision readers may read differently:
        // the update refuses, so the file is rebuilt (no signature in it) or the signature refused (one in it).
        var lower = ContractWithSize(3);
        using (var doc = PdfReader.Open(new MemoryStream(lower), PdfDocumentOpenMode.Import))
        {
            var page = (PdfDictionary)doc.Internals.GetObject(new PdfSharp.Pdf.PdfObjectID(3))!;
            Assert.Throws<InvalidDataException>(() => new PdfIncrementalUpdate(lower).Rewrite(page));
        }
        var rebuilt = await _sut.SignAsync(lower, new SignRequest { Certificate = SelfSigned("Bea") });
        Assert.NotEqual(lower, rebuilt[..lower.Length]);
        Assert.True(Assert.Single(await _sut.VerifyAsync(rebuilt)).IntegrityOk);
    }

    [Fact]
    public void AnObjectWrittenTwiceInOneUpdate_IsListedOnce_AtItsLastBody()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto", 1);
        var update = new PdfIncrementalUpdate(pdf);
        var n = update.Allocate();
        update.WriteObject(n, 0, "<< /Which (first) >>");
        var last = update.WriteObject(n, 0, "<< /Which (last) >>");
        var bytes = update.Finish();

        Assert.Equal([n], LastXrefNumbers(bytes));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Contains($"{last - $"{n} 0 obj\n".Length:D10} 00000 n", text);
        using var read = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        Assert.Equal("last", ((PdfDictionary)read.Internals.GetObject(new PdfSharp.Pdf.PdfObjectID(n))!).Elements.GetString("/Which"));
    }

    [Fact]
    public async Task CertificationRemovedInASignedRevision_DeclaredAgainLater_IsNotACertification()
    {
        // Mallory certifies (another tool) from byte 0; a revision lists that field twice, so the certification cannot
        // be confirmed; the user signs with the declaration removed; Mallory then restores the field list and declares
        // the certification again. The revision the user signed declares none: no certification.
        var certified = AppendSignature(PdfFixtureBuilder.CreateWithText("Contratto", 1), ["0 0 0 0"], reference: DocMdp2, perms: true);
        Assert.Equal(CertificationLevel.FormFillingAndSigning, (await CertificationOfAsync(certified)).Certification);
        string mallory;
        byte[] doubled;
        using (var doc = PdfReader.Open(new MemoryStream(certified), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
            var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
            mallory = PdfIncrementalUpdate.Serialize(form.Elements.GetArray("/Fields")!.Elements[^1], PdfIncrementalUpdate.Identity);
            var update = new PdfIncrementalUpdate(certified);
            form.Elements["/Fields"] = new PdfLiteral($"[{mallory} {mallory}]");
            update.Rewrite(formRef is null ? catalog : form);
            doubled = update.Finish();
        }
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, await _sut.CheckSigningAsync(doubled, certify: false));
        var signed = await _sut.SignAsync(doubled, OptIn);

        byte[] redeclared;
        using (var doc = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import))
        {
            var catalog = doc.Internals.Catalog;
            var formRef = catalog.Elements["/AcroForm"] as PdfSharp.Pdf.Advanced.PdfReference;
            var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"]!);
            var xavier = PdfIncrementalUpdate.Serialize(form.Elements.GetArray("/Fields")!.Elements[^1], PdfIncrementalUpdate.Identity);
            var update = new PdfIncrementalUpdate(signed);
            form.Elements["/Fields"] = new PdfLiteral($"[{mallory} {xavier}]");
            if (formRef is not null) update.Rewrite(form);
            var signature = Regex.Match(mallory, @"^(\d+)").Groups[1].Value;
            var malloryField = (PdfDictionary)doc.Internals.GetObject(new PdfSharp.Pdf.PdfObjectID(int.Parse(signature)))!;
            catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {PdfIncrementalUpdate.Serialize(malloryField.Elements["/V"], PdfIncrementalUpdate.Identity)} >>");
            update.Rewrite(catalog);
            redeclared = update.Finish();
        }

        var infos = await _sut.VerifyAsync(redeclared);

        Assert.Equal(2, infos.Count);
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.Null((await _sut.SummarizeAsync(redeclared))!.Certification);
    }

    private const string Ur3 = "/Reference [<< /Type /SigRef /TransformMethod /UR3 /TransformParams << /Type /TransformParams " +
                               "/Document [/FullSave] /Form [/Add /Delete /FillIn] /Signature [/Modify] /V /2.2 >> >>]";

    /// <summary>Appends a usage-rights signature (Reader extensions) as a server writes it: a signature dictionary in no
    /// field, named by the catalog's /Perms /UR3 next to what /Perms already holds.</summary>
    private static byte[] AppendUsageRights(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        var ur = update.Allocate();
        update.WriteObject(ur, 0, "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached " +
                                  $"/ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', 64)}> {Ur3} >>");
        if (catalog.Elements["/Perms"] is not PdfDictionary perms) catalog.Elements["/Perms"] = perms = new PdfDictionary();
        perms.Elements["/UR3"] = new PdfLiteral($"{ur} 0 R");
        update.Rewrite(catalog);
        return update.Finish();
    }

    [Fact]
    public async Task CertifiedThenReaderExtended_StaysCertified_AndAnApprovalKeepsBoth()
    {
        var certified = await CertifyAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), CertificationLevel.FormFillingAndSigning);
        var extended = AppendUsageRights(certified);

        var cert = await CertificationOfAsync(extended);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.NotChecked), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        Assert.Null(await _sut.CheckSigningAsync(extended, certify: false)); // signing does not ask to remove anything

        var approved = await _sut.SignAsync(extended, new SignRequest { Certificate = SelfSigned("Bea") });

        cert = await CertificationOfAsync(approved);
        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.NotChecked), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        using var doc = PdfReader.Open(new MemoryStream(approved), PdfDocumentOpenMode.Import);
        var perms = doc.Internals.Catalog.Elements.GetDictionary("/Perms")!;
        Assert.True(perms.Elements.ContainsKey("/DocMDP") && perms.Elements.ContainsKey("/UR3"));
    }

    [Theory]
    [InlineData("usage-rights")]   // Reader-extended first, then certified by another tool: the UR3 dictionary sits before
    [InlineData("literal")]        // an uncompressed content stream showing the text "/ByteRange"
    public async Task ByteRangeBeforeTheCertifier_ThatIsNoSignature_KeepsTheCertification(string before)
    {
        var pdf = before == "usage-rights"
            ? AppendUsageRights(PdfFixtureBuilder.CreateWithText("Contratto", 1))
            : new RawPdf()
                .Obj(1, "<< /Type /Catalog /Pages 2 0 R >>")
                .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
                .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>")
                .Stream(4, "", "BT /F1 12 Tf 72 700 Td (Signed bytes: see /ByteRange) Tj ET", flate: false)
                .Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>")
                .BuildClassic(1);
        var certified = AppendSignature(pdf, ["0 0 0 0"], reference: DocMdp2, perms: true);

        var cert = await CertificationOfAsync(certified);

        Assert.Equal((CertificationLevel.FormFillingAndSigning, CertificationChanges.None), (cert.Certification!.Value, cert.ChangesAfterCertification!.Value));
        Assert.Null(await _sut.CheckSigningAsync(certified, certify: false)); // no offer to remove a valid certification
    }

    [Fact]
    public async Task OneDictionaryListedTwice_SharesItsId_AndTheDeclaredCertifierIsMarked()
    {
        // A certified form signed once more; then a revision lists the certifying field twice (not confirmable).
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), 0, new PdfRect(0.5, 0.3, 0.9, 0.4),
            PdfFormFieldType.Signature, "Approvatore");
        var certified = await CertifyAsync(pdf, CertificationLevel.FormFillingAndSigning);
        var approved = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned("Bea"), FieldName = "Approvatore" });
        using var doc = PdfReader.Open(new MemoryStream(approved), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var form = catalog.Elements.GetDictionary("/AcroForm")!;
        var fields = form.Elements.GetArray("/Fields")!.Elements.Select(e => PdfIncrementalUpdate.Serialize(e, PdfIncrementalUpdate.Identity)).ToList();
        var update = new PdfIncrementalUpdate(approved);
        form.Elements["/Fields"] = new PdfLiteral($"[{string.Join(' ', fields)} {fields[^1]}]"); // the certifying field, last, twice
        update.Rewrite(form.Reference is null ? catalog : form);
        var twice = update.Finish();

        var infos = await _sut.VerifyAsync(twice);

        Assert.Equal(3, infos.Count);
        Assert.Equal(2, infos.Select(i => i.DictionaryId).Distinct().Count());
        var declared = infos.Where(i => i.CertificationDeclared).ToList();
        Assert.Equal(2, declared.Count);
        Assert.Single(declared.Select(i => i.DictionaryId).Distinct());
        Assert.Equal("Carla Certa", declared[0].SignerName);
        Assert.All(infos, i => Assert.Null(i.Certification));
        Assert.Equal("Bea", Assert.Single(infos, i => !i.CertificationDeclared).SignerName);
    }

    [Fact]
    public async Task CheckedAgainstTheFileItWasDecryptedFrom_NoCertification_DeclaredDataOnlyWhenIntactOverTheWholeFile()
    {
        // The signedFile mode (a decrypted copy checked against the file as read): the copy's object positions are not
        // the file's, so no dictionary can be tied to its gap. Here the "copy" is the same bytes in another array.
        var certified = await _sut.SignAsync(PdfFixtureBuilder.CreateWithText("Contratto", 1), new SignRequest
        {
            Certificate = SelfSigned("Carla Certa"), Certify = CertificationLevel.FormFillingAndSigning, Reason = "Certifico", Location = "Ancona",
        });
        Assert.Equal("Certifico", (await CertificationOfAsync(certified)).Reason);

        var info = Assert.Single(await _sut.VerifyAsync(certified.ToArray(), default, signedFile: certified));

        Assert.True(info.IntegrityChecked && info.IntegrityOk && info.CoversWholeDocument, info.Problem);
        Assert.Equal("Carla Certa", info.SignerName); // from the certificate in the CMS
        Assert.Equal(("Certifico", "Ancona"), (info.Reason, info.Location)); // intact, nothing after it
        Assert.NotNull(info.SigningTime);
        Assert.Null(info.Certification);
        Assert.Null(info.ChangesAfterCertification);
        var summary = (await _sut.SummarizeAsync(certified.ToArray(), default, signedFile: certified))!;
        Assert.Equal(SignatureState.CertificateNotTrusted, summary.State);
        Assert.Null(summary.Certification);

        // A later revision: the earlier signature's dictionary could be a copy redefined there, so nothing it declares.
        var approved = await _sut.SignAsync(certified, new SignRequest { Certificate = SelfSigned("Bea"), Reason = "Visto" });
        var infos = await _sut.VerifyAsync(approved.ToArray(), default, signedFile: approved);
        var carla = Assert.Single(infos, i => i.SignerName == "Carla Certa");
        Assert.True(carla.IntegrityOk && !carla.CoversWholeDocument, carla.Problem);
        Assert.Null(carla.Reason);
        Assert.Null(carla.Location);
        Assert.Null(carla.SigningTime);
        Assert.Equal("Visto", Assert.Single(infos, i => i.SignerName == "Bea").Reason);
        Assert.All(infos, i => Assert.Null(i.Certification));
    }
}
