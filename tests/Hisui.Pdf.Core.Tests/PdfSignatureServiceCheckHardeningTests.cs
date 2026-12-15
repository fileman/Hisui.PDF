using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// The signature check itself (PdfSignatureService.Check): document time-stamps verified as RFC 3161 tokens over their
/// byte ranges, the CMS's signers and counter-signers counted before .NET reads it, and the certificate chain builds
/// bounded per verification (count, certificate count, size and policy-extension bytes, cancellation).
/// </summary>
public class PdfSignatureServiceCheckHardeningTests
{
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";

    /// <summary>The time the test tokens carry (whole seconds), within the test TSA certificate's validity: .NET does not
    /// decode a token stamped outside it.</summary>
    private static readonly DateTimeOffset StampTime = new(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static readonly Lazy<X509Certificate2> Tsa = new(() => TsaCertificate("Test TSA"));

    /// <summary>A self-signed time-stamp authority certificate (digital signature, critical id-kp-timeStamping only).</summary>
    private static X509Certificate2 TsaCertificate(string name) => Certificate(name, r =>
    {
        r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        r.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], critical: true));
    });

    private static readonly Lazy<X509Certificate2> Signer = new(() => Certificate("Ada Lovelace", _ => { }));

    // ── fixtures ─────────────────────────────────────────────────────────────

    /// <summary>A self-signed RSA certificate with its private key, its extensions added by <paramref name="extensions"/>.</summary>
    private static X509Certificate2 Certificate(string name, Action<CertificateRequest> extensions)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        extensions(req);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    /// <summary>A certificate policies extension of <paramref name="count"/> policies 1.2.n.</summary>
    private static X509Extension Policies(int count)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
            for (var i = 1; i <= count; i++)
                using (w.PushSequence()) w.WriteObjectIdentifier($"1.2.{i}");
        return new X509Extension("2.5.29.32", w.Encode(), false);
    }

    /// <summary>Distinct small self-signed certificates (no key kept).</summary>
    private static X509Certificate2[] Extras(int count, Action<CertificateRequest>? extensions = null) => Enumerable.Range(0, count).Select(i =>
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=Extra {i}, O=Test", ec, HashAlgorithmName.SHA256);
        extensions?.Invoke(req);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        return X509CertificateLoader.LoadCertificate(cert.RawData);
    }).ToArray();

    /// <summary>A time-stamp token over <paramref name="data"/> hashed with <paramref name="hash"/>, signed by
    /// <paramref name="tsa"/> (the test TSA by default), its certificate set holding <paramref name="extra"/> too.</summary>
    private static byte[] TimeStampToken(byte[] data, HashAlgorithmName hash, bool wrongImprint = false, X509Certificate2? tsa = null,
        IEnumerable<X509Certificate2>? extra = null)
    {
        tsa ??= Tsa.Value;
        var oid = hash == HashAlgorithmName.SHA1 ? "1.3.14.3.2.26" : hash == HashAlgorithmName.SHA384 ? "2.16.840.1.101.3.4.2.2" : Sha256Oid;
        var imprint = CryptographicOperations.HashData(hash, wrongImprint ? [.. data, 1] : data);
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteInteger(1);
            w.WriteObjectIdentifier("1.3.6.1.4.1.99999.1");
            using (w.PushSequence())
            {
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(oid);
                    w.WriteNull();
                }
                w.WriteOctetString(imprint);
            }
            w.WriteInteger(RandomNumberGenerator.GetInt32(1, int.MaxValue));
            w.WriteGeneralizedTime(StampTime, omitFractionalSeconds: true);
        }
        var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), w.Encode()));
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, tsa)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        foreach (var c in extra ?? []) signer.Certificates.Add(c);
        var essw = new AsnWriter(AsnEncodingRules.DER);
        using (essw.PushSequence())
        using (essw.PushSequence())
        using (essw.PushSequence())
            essw.WriteOctetString(SHA256.HashData(tsa.RawData));
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.47", essw.Encode()));
        cms.ComputeSignature(signer);
        return cms.Encode();
    }

    /// <summary>A detached CMS by <paramref name="signer"/> (its certificate only, plus <paramref name="extra"/>).</summary>
    private static byte[] Approval(byte[] data, X509Certificate2? signer = null, IEnumerable<X509Certificate2>? extra = null)
    {
        var cms = new SignedCms(new ContentInfo(data), detached: true);
        var cmsSigner = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signer ?? Signer.Value)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        foreach (var c in extra ?? []) cmsSigner.Certificates.Add(c);
        cms.ComputeSignature(cmsSigner);
        return cms.Encode();
    }

    /// <summary>
    /// A detached CMS by the test signer whose signer carries <paramref name="breadth"/> counter-signatures, each the top of a
    /// chain <paramref name="depth"/> counter-signers deep (each one counter-signing the one above it: a signed
    /// message-digest attribute over its signature value, ECDSA P-256, identified by key identifier). Every signature is
    /// valid; the counter-signers' certificate is in the CMS.
    /// </summary>
    private static byte[] CounterSigned(byte[] data, int breadth, int depth)
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] keyId = [0x4B, 0x49, 0x44];
        var req = new CertificateRequest("CN=Counter Signer, O=Test", ec, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(keyId, false));
        using var counterCert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));

        var cms = new SignedCms(new ContentInfo(data), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Signer.Value)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        signer.Certificates.Add(X509CertificateLoader.LoadCertificate(counterCert.RawData));
        cms.ComputeSignature(signer);
        var parent = cms.SignerInfos[0].GetSignature();
        for (var b = 0; b < breadth; b++)
            cms.SignerInfos[0].AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.6", Chain(parent)));
        return cms.Encode();

        byte[] Chain(byte[] top)
        {
            // Signatures top-down (each over its message-digest attribute set), then the SignerInfos bottom-up.
            var attributes = new List<byte[]>();
            var signatures = new List<byte[]> { top };
            for (var k = 1; k <= depth; k++)
            {
                var a = new AsnWriter(AsnEncodingRules.DER);
                using (a.PushSetOf())
                using (a.PushSequence())
                {
                    a.WriteObjectIdentifier("1.2.840.113549.1.9.4");
                    using (a.PushSetOf()) a.WriteOctetString(SHA256.HashData(signatures[k - 1]));
                }
                var set = a.Encode();
                attributes.Add(set);
                signatures.Add(ec.SignData(set, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            }
            byte[]? inner = null;
            for (var k = depth; k >= 1; k--)
            {
                var w = new AsnWriter(AsnEncodingRules.DER);
                using (w.PushSequence())
                {
                    w.WriteInteger(3);
                    w.WriteOctetString(keyId, new Asn1Tag(TagClass.ContextSpecific, 0));
                    using (w.PushSequence()) w.WriteObjectIdentifier(Sha256Oid);
                    var signed = (byte[])attributes[k - 1].Clone();
                    signed[0] = 0xA0; // [0] IMPLICIT SET OF
                    w.WriteEncodedValue(signed);
                    using (w.PushSequence()) w.WriteObjectIdentifier("1.2.840.10045.4.3.2"); // ecdsa-with-SHA256
                    w.WriteOctetString(signatures[k]);
                    if (inner is not null)
                        using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                        using (w.PushSequence())
                        {
                            w.WriteObjectIdentifier("1.2.840.113549.1.9.6");
                            using (w.PushSetOf()) w.WriteEncodedValue(inner);
                        }
                }
                inner = w.Encode();
            }
            return inner!;
        }
    }

    /// <summary>Appends a signature field whose dictionary is signed with <paramref name="sign"/> over its byte ranges (0 to
    /// the end of the file but its /Contents): an approval signature (ETSI.CAdES.detached) or, with
    /// <paramref name="documentTimeStamp"/>, a document time-stamp (ETSI.RFC3161). <paramref name="certify"/>: its
    /// dictionary carries a DocMDP transform (level 2) and the catalog's /Perms /DocMDP names it.
    /// <paramref name="stampDeclaredTime"/>: a document time-stamp's dictionary also declares this /M.</summary>
    private static byte[] AppendSigned(byte[] pdf, Func<byte[], byte[]> sign, bool documentTimeStamp = false, int size = 16_384, bool certify = false,
        string? stampDeclaredTime = null)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var page = doc.Pages[0];
        var update = new PdfIncrementalUpdate(pdf);
        const string placeholder = "0000000000 0000000000 0000000000 0000000000";
        var hexContents = "<" + new string('0', size * 2) + ">";
        var sigNum = update.Allocate();
        var reference = certify ? " /Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P 2 /V /1.2 >> >>]" : "";
        var sigText = documentTimeStamp
            ? $"<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 /ByteRange [{placeholder}] /Contents {hexContents}{reference}" +
              (stampDeclaredTime is null ? "" : $" /M ({stampDeclaredTime})") + " >>"
            : $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [{placeholder}] /Contents {hexContents} /M (D:20260101000000Z){reference} >>";
        var sigAt = update.WriteObject(sigNum, 0, sigText);
        var widget = update.Allocate();
        update.WriteObject(widget, 0, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Extra{widget}) /F 4 /Rect [0 0 0 0] " +
                                      $"/P {page.Reference!.ObjectNumber} 0 R /V {sigNum} 0 R >>");
        var formRef = catalog.Elements["/AcroForm"] as PdfReference;
        var form = (PdfDictionary)(formRef?.Value ?? catalog.Elements["/AcroForm"] ?? (catalog.Elements["/AcroForm"] = new PdfDictionary()));
        var fieldsRef = form.Elements["/Fields"] as PdfReference;
        var fields = (PdfArray)(fieldsRef?.Value ?? form.Elements["/Fields"] ?? (form.Elements["/Fields"] = new PdfArray()));
        fields.Elements.Add(new PdfLiteral($"{widget} 0 R"));
        var annotsRef = page.Elements["/Annots"] as PdfReference;
        var annots = (PdfArray)(annotsRef?.Value ?? page.Elements["/Annots"] ?? (page.Elements["/Annots"] = new PdfArray()));
        annots.Elements.Add(new PdfLiteral($"{widget} 0 R"));
        update.Rewrite(annotsRef is null ? page : annots);
        if (fieldsRef is not null) update.Rewrite(fields);
        if (certify) catalog.Elements["/Perms"] = new PdfLiteral($"<< /DocMDP {sigNum} 0 R >>");
        if (formRef is not null) update.Rewrite(form);
        if (formRef is null || certify) update.Rewrite(catalog);
        var bytes = update.Finish();

        var a = (int)sigAt + sigText.IndexOf("/Contents <", StringComparison.Ordinal) + "/Contents ".Length;
        var b = a + hexContents.Length;
        Encoding.ASCII.GetBytes(string.Join(' ', new long[] { 0, a, b, bytes.Length - b }.Select(v => $"{v:D10}")))
            .CopyTo(bytes, (int)sigAt + sigText.IndexOf(placeholder, StringComparison.Ordinal));
        var cms = sign(bytes[..a].Concat(bytes[b..]).ToArray());
        Assert.True(cms.Length <= size);
        Encoding.ASCII.GetBytes(Convert.ToHexString(cms)).CopyTo(bytes, a + 1);
        return bytes;
    }

    private static IReadOnlyList<SignatureInfo> Verify(byte[] pdf, PdfSignatureService.CheckWork? work = null) =>
        PdfSignatureService.VerifyForTesting(pdf, work ?? new PdfSignatureService.CheckWork());

    // ── (1) document time-stamps ─────────────────────────────────────────────

    public static TheoryData<string> StampHashes => new() { "SHA1", "SHA256", "SHA384" };

    [Theory]
    [MemberData(nameof(StampHashes))]
    public void IntactDocumentTimeStamp_ReadsIntact_UnderItsOwnHashAlgorithm(string hash)
    {
        var name = new HashAlgorithmName(hash);
        var pdf = AppendSigned(AppendSigned(PdfFixtureBuilder.Create(1), d => Approval(d)), d => TimeStampToken(d, name), documentTimeStamp: true);

        var infos = Verify(pdf);
        var stamp = Assert.Single(infos, i => i.SubFilter == "ETSI.RFC3161");
        Assert.True(stamp.IsDocumentTimeStamp);
        Assert.False(Assert.Single(infos, i => i.SubFilter == "ETSI.CAdES.detached").IsDocumentTimeStamp);
        Assert.True(stamp.IntegrityChecked, stamp.Problem);
        Assert.True(stamp.IntegrityOk, stamp.Problem);
        Assert.True(stamp.CoversWholeDocument);
        Assert.True(stamp.HasTimestamp);
        Assert.Equal(StampTime.LocalDateTime, stamp.SigningTime);
        Assert.Equal("Test TSA", stamp.SignerName);
        Assert.Null(stamp.Certification);
        // The approval signature before it: intact, its own check unchanged.
        var approval = Assert.Single(infos, i => i.SubFilter == "ETSI.CAdES.detached");
        Assert.True(approval.IntegrityOk, approval.Problem);
        Assert.False(approval.CoversWholeDocument);
        // Nothing reads "altered" any more.
        Assert.NotEqual(SignatureState.Invalid, SignatureSummary.From(infos)!.State);
    }

    [Fact]
    public void DocumentTimeStampOverOtherBytes_IsChecked_AndReadsAltered()
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256, wrongImprint: true), documentTimeStamp: true);
        var stamp = Assert.Single(Verify(pdf));
        Assert.True(stamp.IntegrityChecked);
        Assert.False(stamp.IntegrityOk);
        Assert.False(stamp.HasTimestamp);
    }

    [Fact]
    public void DocumentTimeStampBytesChanged_AfterStamping_ReadsAltered()
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true);
        // One byte of the stamped revision changed: the header's version digit (%PDF-1.x).
        Assert.Equal("%PDF-1.", Encoding.ASCII.GetString(pdf, 0, 7));
        pdf[7] = pdf[7] == (byte)'7' ? (byte)'6' : (byte)'7';
        var stamp = Assert.Single(Verify(pdf));
        Assert.True(stamp.IntegrityChecked);
        Assert.False(stamp.IntegrityOk);
    }

    [Fact]
    public void DocumentTimeStamp_NamedByDocMdp_IsNeverACertification()
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true, certify: true);
        var stamp = Assert.Single(Verify(pdf));
        Assert.True(stamp.IntegrityOk, stamp.Problem);
        Assert.True(stamp.CertificationDeclared);
        Assert.Null(stamp.Certification);
        Assert.Null(SignatureSummary.From([stamp])!.Certification);
        // An approval signature is not offered to remove a certification the app never confirms (unchanged rule).
        Assert.Equal(SigningRefusal.CertificationNotVerifiable, PdfSignatureService.CheckSigning(pdf, certify: false, CancellationToken.None));
    }

    [Fact]
    public async Task CertifiedDocument_ThenDocumentTimeStamp_StaysCertified()
    {
        var sut = new PdfSignatureService(new HttpClient());
        var certified = await sut.SignAsync(PdfFixtureBuilder.Create(1),
            new SignRequest { Certificate = Signer.Value, Certify = CertificationLevel.FormFillingAndSigning }, TestContext.Current.CancellationToken);
        var pdf = AppendSigned(certified, d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true);

        var infos = Verify(pdf);
        var certification = Assert.Single(infos, i => i.Certification is not null);
        Assert.Equal("ETSI.CAdES.detached", certification.SubFilter);
        Assert.Equal(CertificationLevel.FormFillingAndSigning, certification.Certification);
        Assert.Equal(CertificationChanges.NotChecked, certification.ChangesAfterCertification);
        Assert.True(Assert.Single(infos, i => i.SubFilter == "ETSI.RFC3161").IntegrityOk);
        Assert.Null(PdfSignatureService.CheckSigning(pdf, certify: false, CancellationToken.None));
    }

    // ── (2) counter-signatures counted before .NET reads the CMS ─────────────

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(PdfSignatureService.MaxCmsSignerInfos - 1, 1, true)] // the signer and 15 counter-signers: 16
    [InlineData(PdfSignatureService.MaxCmsSignerInfos, 1, false)]
    [InlineData(1, PdfSignatureService.MaxCounterSignatureDepth, true)]
    [InlineData(1, PdfSignatureService.MaxCounterSignatureDepth + 1, false)]
    [InlineData(1, 2_000, false)] // 2,000 levels nested: counted and refused, never handed to .NET
    public void CounterSignatures_AreCountedBeforeDotNetReadsThem(int breadth, int depth, bool checkedOk)
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => CounterSigned(d, breadth, depth), size: 400_000);
        var info = Assert.Single(Verify(pdf));
        Assert.Equal(checkedOk, info.IntegrityChecked);
        if (checkedOk) Assert.True(info.IntegrityOk, info.Problem);
        else
        {
            Assert.False(info.IntegrityOk);
            Assert.Equal(PdfSignatureService.TooManySignerInfos, info.Problem); // the shape bound, not a .NET failure
            Assert.Equal(SignatureState.Unknown, SignatureSummary.From([info])!.State);
        }
    }

    // ── (3) chain builds bounded ─────────────────────────────────────────────

    [Fact]
    public void ChainBuilds_AreCappedPerVerification_TheRestNotChecked()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        for (var i = 0; i < PdfSignatureService.MaxChainBuilds; i++) pdf = AppendSigned(pdf, d => Approval(d), size: 4_096);

        // At the cap: every chain built, every verdict as before (self-signed: not trusted).
        var within = new PdfSignatureService.CheckWork();
        var infos = Verify(pdf, within);
        Assert.Equal(PdfSignatureService.MaxChainBuilds, within.ChainBuilds);
        Assert.Equal(0, within.ChainsNotBuilt);
        Assert.All(infos, i => Assert.True(i.IntegrityOk && !i.CertificateTrusted && !i.CertificateNotChecked && i.Problem is { Length: > 0 }));
        Assert.Equal(SignatureState.Modified, SignatureSummary.From(infos)!.State);

        // One more signature: its chain is not built, its trust is not checked (no verdict), its integrity is.
        pdf = AppendSigned(pdf, d => Approval(d), size: 4_096);
        var past = new PdfSignatureService.CheckWork();
        infos = Verify(pdf, past);
        Assert.Equal(PdfSignatureService.MaxChainBuilds, past.ChainBuilds);
        Assert.Equal(1, past.ChainsNotBuilt);
        var skipped = Assert.Single(infos, i => i.CertificateNotChecked);
        Assert.Same(infos[^1], skipped); // the last in field order
        Assert.True(skipped.IntegrityOk);
        Assert.False(skipped.CertificateTrusted);
        Assert.Contains("not checked", skipped.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SignatureState.Unknown, SignatureSummary.From(infos)!.State);
    }

    public static TheoryData<string, bool> ChainShapes => new()
    {
        { "plain", true },
        { "signer-policies-past-the-certificate-limit", false }, // one extension over 4 KiB: the reader's Oversized
        { "policies-within-the-total", true },                    // about 6.3 KiB of policies over two certificates
        { "policies-past-the-total", false },                     // about 9.5 KiB over three
        { "certificates-at-the-limit", true },
        { "certificates-past-the-limit", false },
    };

    [Theory]
    [MemberData(nameof(ChainShapes))]
    public void ChainBuild_IsSkipped_ForCertificatesTooLargeOrComplex(string shape, bool built)
    {
        // 480 policies 1.2.n: about 3.2 KiB, within the per-extension limit.
        X509Certificate2 signer = Signer.Value;
        X509Certificate2[] extra = [];
        switch (shape)
        {
            case "signer-policies-past-the-certificate-limit":
                signer = Certificate("Policy Signer", r => r.CertificateExtensions.Add(Policies(700)));
                break;
            case "policies-within-the-total":
                signer = Certificate("Policy Signer", r => r.CertificateExtensions.Add(Policies(480)));
                extra = Extras(1, r => r.CertificateExtensions.Add(Policies(480)));
                break;
            case "policies-past-the-total":
                signer = Certificate("Policy Signer", r => r.CertificateExtensions.Add(Policies(480)));
                extra = Extras(2, r => r.CertificateExtensions.Add(Policies(480)));
                break;
            case "certificates-at-the-limit":
                extra = Extras(PdfSignatureService.MaxChainCertificates - 1);
                break;
            case "certificates-past-the-limit":
                extra = Extras(PdfSignatureService.MaxChainCertificates);
                break;
        }
        Assert.True(Policies(480).RawData.Length is > 3_000 and < PdfSignatureService.MaxCertificateExtensionBytes);
        Assert.True(Policies(700).RawData.Length > PdfSignatureService.MaxCertificateExtensionBytes);
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => Approval(d, signer, extra), size: 65_536);
        var work = new PdfSignatureService.CheckWork();
        var info = Assert.Single(Verify(pdf, work));
        Assert.True(info.IntegrityOk, info.Problem);
        Assert.Equal(built ? 1 : 0, work.ChainBuilds);
        Assert.Equal(!built, info.CertificateNotChecked);
        Assert.False(info.CertificateTrusted);
        if (!built) Assert.Contains("not checked", info.Problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cancellation_IsHonouredBeforeEachChainBuild()
    {
        var pdf = AppendSigned(AppendSigned(PdfFixtureBuilder.Create(1), d => Approval(d), size: 4_096), d => Approval(d), size: 4_096);
        using var cts = new CancellationTokenSource();
        var work = new PdfSignatureService.CheckWork { BeforeChainBuild = cts.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => PdfSignatureService.VerifyForTesting(pdf, work, cts.Token));
        Assert.Equal(0, work.ChainBuilds);
    }

    // ── round 2 ──────────────────────────────────────────────────────────────

    /// <summary>A detached CMS by the test signer whose certificate set also holds <paramref name="copies"/> copies of one
    /// small certificate (spliced in by hand: .NET would not write duplicates).</summary>
    private static byte[] WithCertificateCopies(byte[] data, int copies)
    {
        var der = Approval(data);
        var extra = Extras(1)[0].RawData;
        var contentInfo = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
        contentInfo.ReadObjectIdentifier();
        var signedData = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)).ReadSequence();
        var version = signedData.ReadEncodedValue();
        var algorithms = signedData.ReadEncodedValue();
        var encapsulated = signedData.ReadEncodedValue();
        var own = signedData.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)).ReadEncodedValue();
        var signerInfos = signedData.ReadEncodedValue();
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier("1.2.840.113549.1.7.2");
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (w.PushSequence())
            {
                w.WriteEncodedValue(version.Span);
                w.WriteEncodedValue(algorithms.Span);
                w.WriteEncodedValue(encapsulated.Span);
                using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                {
                    w.WriteEncodedValue(own.Span);
                    for (var i = 0; i < copies; i++) w.WriteEncodedValue(extra);
                }
                w.WriteEncodedValue(signerInfos.Span);
            }
        }
        return w.Encode();
    }

    [Theory]
    [InlineData(PdfSignatureService.MaxCmsCertificates - 1, true)] // the signer's and the copies: at the limit
    [InlineData(PdfSignatureService.MaxCmsCertificates, false)]
    public void CertificateSet_IsCountedBeforeDotNetReadsIt(int copies, bool checkedOk)
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), d => WithCertificateCopies(d, copies), size: 3_600_000);
        var info = Assert.Single(Verify(pdf));
        Assert.Equal(checkedOk, info.IntegrityChecked);
        if (checkedOk)
        {
            Assert.True(info.IntegrityOk, info.Problem);
            Assert.True(info.CertificateNotChecked); // far past the chain's own limit
        }
        else Assert.Equal(PdfSignatureService.TooManyCertificates, info.Problem);
    }

    [Fact]
    public async Task Certifier_WhoseChainIsNotBuilt_IsNotReportedUntrusted()
    {
        var certifier = Certificate("Policy Certifier", r => r.CertificateExtensions.Add(Policies(700)));
        var sut = new PdfSignatureService(new HttpClient());
        var pdf = await sut.SignAsync(PdfFixtureBuilder.Create(1),
            new SignRequest { Certificate = certifier, Certify = CertificationLevel.FormFillingAndSigning }, TestContext.Current.CancellationToken);
        var info = Assert.Single(Verify(pdf));
        Assert.Equal(CertificationLevel.FormFillingAndSigning, info.Certification);
        Assert.True(info.CertificateNotChecked);
        var certification = SignatureSummary.From([info])!.Certification!;
        Assert.True(certification.IntegrityOk);
        Assert.False(certification.CertificateTrusted);
        Assert.True(certification.CertificateNotChecked);
        // An ordinary certifier: its chain built, the flag clear.
        var plain = await sut.SignAsync(PdfFixtureBuilder.Create(1),
            new SignRequest { Certificate = Signer.Value, Certify = CertificationLevel.FormFillingAndSigning }, TestContext.Current.CancellationToken);
        Assert.False(SignatureSummary.From(Verify(plain))!.Certification!.CertificateNotChecked);
    }

    // ── summaries with document time-stamps ─────────────────────────────────

    private static SignatureInfo Entry(int id, bool stamp, bool checkedOk = true, bool intact = true, bool covers = true, bool trusted = true,
        long end = 100, bool chainNotBuilt = false) => new()
    {
        FieldName = $"F{id}", SignerName = stamp ? "Public TSA" : "Ada", DictionaryId = id, IsDocumentTimeStamp = stamp,
        SubFilter = stamp ? "ETSI.RFC3161" : "ETSI.CAdES.detached", IntegrityChecked = checkedOk, IntegrityOk = checkedOk && intact,
        CoversWholeDocument = covers, CertificateTrusted = trusted && !chainNotBuilt, CertificateNotChecked = chainNotBuilt, SignedUpTo = end,
    };

    /// <summary>A document time-stamp of the given kind by <paramref name="name"/>, its bytes ending at <paramref name="end"/>.</summary>
    private static SignatureInfo Stamp(string kind, long end = 100, int id = 0, string name = "Public TSA") => (kind switch
    {
        "intact-trusted" => Entry(id, stamp: true, end: end),
        "intact-untrusted" => Entry(id, stamp: true, trusted: false, end: end),
        "intact-not-checked" => Entry(id, stamp: true, chainNotBuilt: true, end: end),
        "appended-after" => Entry(id, stamp: true, covers: false, end: end),
        "appended-after-untrusted" => Entry(id, stamp: true, covers: false, trusted: false, end: end),
        "appended-after-not-checked" => Entry(id, stamp: true, covers: false, chainNotBuilt: true, end: end),
        "altered" => Entry(id, stamp: true, intact: false, trusted: false, end: end),
        "unreadable" => Entry(id, stamp: true, checkedOk: false, trusted: false, end: end),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    }) with { SignerName = name };

    /// <summary>Kind, then the expected state, <see cref="SignatureSummary.TimeStampFailure"/>,
    /// <see cref="SignatureSummary.TimeStampNotTrusted"/> and <see cref="SignatureSummary.TimeStampNotChecked"/>.</summary>
    public static TheoryData<string, SignatureState, SignatureState?, bool, bool> StampOnly => new()
    {
        { "intact-trusted", SignatureState.TimeStamped, null, false, false }, // never Valid
        { "intact-untrusted", SignatureState.CertificateNotTrusted, null, true, false }, // a self-made authority says so
        { "intact-not-checked", SignatureState.Unknown, null, false, true },  // no verdict, but no failure either
        { "appended-after", SignatureState.Modified, null, false, false },    // content changed, no later time-stamp
        { "appended-after-untrusted", SignatureState.Modified, null, true, false },
        { "appended-after-not-checked", SignatureState.Modified, null, false, true },
        { "altered", SignatureState.Invalid, SignatureState.Invalid, false, false },
        { "unreadable", SignatureState.Unknown, SignatureState.Unknown, false, false },
    };

    [Theory]
    [MemberData(nameof(StampOnly))]
    public void Summary_TimeStampsOnly_NeverReadAsSigned(string kind, SignatureState expected, SignatureState? failure, bool notTrusted, bool notChecked)
    {
        var summary = SignatureSummary.From([Stamp(kind)])!;
        Assert.Equal((expected, failure, notTrusted, notChecked),
            (summary.State, summary.TimeStampFailure, summary.TimeStampNotTrusted, summary.TimeStampNotChecked));
        Assert.Equal(0, summary.Count);
        Assert.Equal("", summary.FirstSignerName);
        Assert.Null(summary.SignaturesState);
        Assert.Equal(1, summary.TimeStamps);
        Assert.Equal("Public TSA", summary.TimeStampAuthority);
        Assert.Null(summary.Certification);
    }

    /// <summary>An earlier time-stamp (its bytes end first, so it never covers the file) and a later one: the expected
    /// state, failure and the later one's trust flags. The later one is listed first in field order.</summary>
    public static TheoryData<string, string, SignatureState, SignatureState?, bool, bool> TwoStamps => new()
    {
        // An archive chain: changes after the earlier one, sealed by the later one.
        { "appended-after", "intact-trusted", SignatureState.TimeStamped, null, false, false },
        // The later one's authority not checked / not trusted: said of it, never lent the earlier one's trust.
        { "appended-after", "intact-not-checked", SignatureState.Unknown, null, false, true },
        { "appended-after", "intact-untrusted", SignatureState.CertificateNotTrusted, null, true, false },
        // Content changed after the later one too.
        { "appended-after", "appended-after", SignatureState.Modified, null, false, false },
        { "appended-after", "appended-after-not-checked", SignatureState.Modified, null, false, true },
        { "appended-after", "appended-after-untrusted", SignatureState.Modified, null, true, false },
        // An earlier untrusted or unchecked one does not weaken the latest's own claim.
        { "appended-after-untrusted", "intact-trusted", SignatureState.TimeStamped, null, false, false },
        { "appended-after-not-checked", "intact-trusted", SignatureState.TimeStamped, null, false, false },
        // Any failure wins, wherever it is.
        { "altered", "intact-trusted", SignatureState.Invalid, SignatureState.Invalid, false, false },
        { "unreadable", "intact-trusted", SignatureState.Unknown, SignatureState.Unknown, false, false },
        { "altered", "intact-not-checked", SignatureState.Invalid, SignatureState.Invalid, false, true },
        { "appended-after", "altered", SignatureState.Invalid, SignatureState.Invalid, false, false },
        { "appended-after", "unreadable", SignatureState.Unknown, SignatureState.Unknown, false, false },
        { "unreadable", "altered", SignatureState.Invalid, SignatureState.Invalid, false, false },
    };

    [Theory]
    [MemberData(nameof(TwoStamps))]
    public void Summary_TimeStampsOnly_TheLatestSpeaks_InItsOwnName(string earlier, string later, SignatureState expected,
        SignatureState? failure, bool notTrusted, bool notChecked)
    {
        var summary = SignatureSummary.From([Stamp(later, end: 100, id: 1, name: "Later TSA"), Stamp(earlier, end: 50, id: 0, name: "Earlier TSA")])!;
        Assert.Equal((expected, failure, notTrusted, notChecked),
            (summary.State, summary.TimeStampFailure, summary.TimeStampNotTrusted, summary.TimeStampNotChecked));
        Assert.Equal((0, 2, "Later TSA"), (summary.Count, summary.TimeStamps, summary.TimeStampAuthority));
    }

    [Fact]
    public void Summary_TimeStampsOnly_EndingTogether_TheLeastTrustedSpeaks()
    {
        SignatureInfo unchecked_ = Stamp("intact-not-checked", id: 0, name: "Unchecked TSA"), trusted = Stamp("intact-trusted", id: 1, name: "Trusted TSA");
        foreach (var order in new[] { new[] { unchecked_, trusted }, [trusted, unchecked_] })
        {
            var summary = SignatureSummary.From(order)!;
            Assert.Equal((SignatureState.Unknown, true, "Unchecked TSA"), (summary.State, summary.TimeStampNotChecked, summary.TimeStampAuthority));
        }
    }

    private static SignatureInfo Signature(string kind) => kind switch
    {
        "valid" => Entry(1, stamp: false),
        "untrusted" => Entry(1, stamp: false, trusted: false),
        "not-checked" => Entry(1, stamp: false, chainNotBuilt: true),
        "modified" => Entry(1, stamp: false, covers: false),
        "invalid" => Entry(1, stamp: false, intact: false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Every signature kind against every time-stamp kind: the expected state, the signatures' own state and
    /// <see cref="SignatureSummary.TimeStampFailure"/> (the trust flags are the time-stamp's, as with time-stamps only).</summary>
    public static TheoryData<string, string, SignatureState, SignatureState, SignatureState?> SignatureAndStamp
    {
        get
        {
            var data = new TheoryData<string, string, SignatureState, SignatureState, SignatureState?>();
            (string Kind, SignatureState State)[] signatures =
            [
                ("valid", SignatureState.Valid), ("untrusted", SignatureState.CertificateNotTrusted), ("not-checked", SignatureState.Unknown),
                ("modified", SignatureState.Modified), ("invalid", SignatureState.Invalid),
            ];
            foreach (var (signature, own) in signatures)
            {
                // An intact time-stamp, whatever its authority's trust or what follows it, leaves the signatures' state.
                foreach (var stamp in new[] { "intact-trusted", "intact-untrusted", "intact-not-checked", "appended-after" })
                    data.Add(signature, stamp, own, own, null);
                // A failed one is never hidden: the worse state wins; the signatures' own state is kept beside it.
                data.Add(signature, "altered", SignatureState.Invalid, own, SignatureState.Invalid);
                data.Add(signature, "unreadable", own == SignatureState.Invalid ? SignatureState.Invalid : SignatureState.Unknown, own, SignatureState.Unknown);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SignatureAndStamp))]
    public void Summary_SignatureAndTimeStamp_SpeaksOfTheSignature_ButShowsABrokenStamp(string signature, string stamp, SignatureState expected,
        SignatureState own, SignatureState? failure)
    {
        // The stamp listed first and ending earliest: it still never becomes the first signer.
        var summary = SignatureSummary.From([Stamp(stamp, end: 50), Signature(signature)])!;
        Assert.Equal((expected, own, failure), (summary.State, summary.SignaturesState, summary.TimeStampFailure));
        Assert.Equal(stamp is "intact-untrusted", summary.TimeStampNotTrusted);
        Assert.Equal(stamp is "intact-not-checked", summary.TimeStampNotChecked);
        Assert.Equal(1, summary.Count);
        Assert.Equal("Ada", summary.FirstSignerName);
        Assert.Equal(1, summary.TimeStamps);
    }

    [Fact]
    public void Summary_OfRealFiles_WithDocumentTimeStamps()
    {
        // Time-stamp only, by a self-made authority (the test TSA chains to no trusted root): the authority named, no
        // signer, and not trusted — never the informational "time-stamped" state.
        var stampOnly = SignatureSummary.From(Verify(AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true)))!;
        Assert.Equal((SignatureState.CertificateNotTrusted, 0, "", 1, "Test TSA"),
            (stampOnly.State, stampOnly.Count, stampOnly.FirstSignerName, stampOnly.TimeStamps, stampOnly.TimeStampAuthority));
        Assert.Equal(((SignatureState?)null, true, false), (stampOnly.TimeStampFailure, stampOnly.TimeStampNotTrusted, stampOnly.TimeStampNotChecked));
        // A broken one alone: Invalid, the time-stamp's failure.
        var broken = SignatureSummary.From(Verify(AppendSigned(PdfFixtureBuilder.Create(1),
            d => TimeStampToken(d, HashAlgorithmName.SHA256, wrongImprint: true), documentTimeStamp: true)))!;
        Assert.Equal((SignatureState.Invalid, 0, (SignatureState?)SignatureState.Invalid), (broken.State, broken.Count, broken.TimeStampFailure));
        // An approval then a time-stamp: the signature's state (content added after it: the stamp's revision).
        var signed = AppendSigned(PdfFixtureBuilder.Create(1), d => Approval(d));
        var both = SignatureSummary.From(Verify(AppendSigned(signed, d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true)))!;
        Assert.Equal((SignatureState.Modified, 1, "Ada Lovelace", 1, (SignatureState?)null),
            (both.State, both.Count, both.FirstSignerName, both.TimeStamps, both.TimeStampFailure));
        // …and with a broken time-stamp: Invalid, the time-stamp's failure beside the approval's own state.
        var bothBroken = SignatureSummary.From(Verify(AppendSigned(signed, d => TimeStampToken(d, HashAlgorithmName.SHA256, wrongImprint: true),
            documentTimeStamp: true)))!;
        Assert.Equal((SignatureState.Invalid, 1, "Ada Lovelace", (SignatureState?)SignatureState.Modified, (SignatureState?)SignatureState.Invalid),
            (bothBroken.State, bothBroken.Count, bothBroken.FirstSignerName, bothBroken.SignaturesState, bothBroken.TimeStampFailure));
    }

    // ── round 4 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Summary_OfRealFiles_TheLatestTimeStampSpeaks_InItsOwnName()
    {
        var first = AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256), documentTimeStamp: true);
        // A later time-stamp by another (self-made) authority: its name and its trust, never the first one's.
        var other = TsaCertificate("Other TSA");
        var infos = Verify(AppendSigned(first, d => TimeStampToken(d, HashAlgorithmName.SHA256, tsa: other), documentTimeStamp: true));
        Assert.All(infos, i => Assert.True(i.IntegrityOk, i.Problem));
        var plain = SignatureSummary.From(infos)!;
        Assert.Equal((SignatureState.CertificateNotTrusted, (SignatureState?)null, true, false, "Other TSA", 2),
            (plain.State, plain.TimeStampFailure, plain.TimeStampNotTrusted, plain.TimeStampNotChecked, plain.TimeStampAuthority, plain.TimeStamps));
        // The later one's chain not built (its token carries more certificates than a chain build takes): "not checked",
        // in its own name; the earlier one, intact but followed by it, is no failure.
        var padded = TsaCertificate("Padded TSA");
        infos = Verify(AppendSigned(first, d => TimeStampToken(d, HashAlgorithmName.SHA256, tsa: padded, extra: Extras(PdfSignatureService.MaxChainCertificates)),
            documentTimeStamp: true, size: 65_536));
        var later = Assert.Single(infos, i => i.SignerName == "Padded TSA");
        Assert.True(later.IntegrityOk && later.CoversWholeDocument && later.CertificateNotChecked, later.Problem);
        var unchecked_ = SignatureSummary.From(infos)!;
        Assert.Equal((SignatureState.Unknown, (SignatureState?)null, false, true, "Padded TSA", 2),
            (unchecked_.State, unchecked_.TimeStampFailure, unchecked_.TimeStampNotTrusted, unchecked_.TimeStampNotChecked, unchecked_.TimeStampAuthority,
                unchecked_.TimeStamps));
    }

    [Fact]
    public void DocumentTimeStamp_DeclaredTime_IsNeverItsTime()
    {
        // A failed token: no time at all, whatever /M the dictionary declares.
        var forged = Assert.Single(Verify(AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256, wrongImprint: true),
            documentTimeStamp: true, stampDeclaredTime: "D:20200101000000Z")));
        Assert.True(forged.IntegrityChecked);
        Assert.False(forged.IntegrityOk);
        Assert.False(forged.HasTimestamp);
        Assert.Null(forged.SigningTime);
        // A token that holds: its own time, not the declared one.
        var intact = Assert.Single(Verify(AppendSigned(PdfFixtureBuilder.Create(1), d => TimeStampToken(d, HashAlgorithmName.SHA256),
            documentTimeStamp: true, stampDeclaredTime: "D:20200101000000Z")));
        Assert.True(intact.HasTimestamp);
        Assert.Equal(StampTime.LocalDateTime, intact.SigningTime);
    }
}
