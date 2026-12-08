using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
        SignatureInfo Sig(string name, bool integrity = true, bool covers = true, bool trusted = true, bool checkedOk = true) => new()
        {
            FieldName = name, SignerName = name, IntegrityChecked = checkedOk, IntegrityOk = integrity, CoversWholeDocument = covers, CertificateTrusted = trusted,
        };

        Assert.Null(SignatureSummary.From([]));
        var two = SignatureSummary.From([Sig("Ada", covers: false), Sig("Bob")])!;
        Assert.Equal((2, "Ada", SignatureState.Modified), (two.Count, two.FirstSignerName, two.State));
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

    /// <summary>A 2-page file with a cross-reference stream and a nested page tree (pages inherit /MediaBox).</summary>
    private static byte[] XrefStreamNestedTree()
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 2 >>",
            "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R 5 0 R] /Count 2 /MediaBox [0 0 595 842] >>",
            "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>",
            "<< /Type /Page /Parent 3 0 R >>",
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
}
