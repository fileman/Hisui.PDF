using System.Formats.Asn1;
using System.IO.Compression;
using System.Numerics;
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
/// Long-term validation material (<see cref="LtvMaterial"/>): fixtures signed with a throwaway test PKI (a root CA, a
/// signer and a time-stamp authority it issues), a /DSS appended in an incremental update, all built here.
/// </summary>
public class PdfSignatureServiceLtvTests
{
    private const string Sha1Oid = "1.3.14.3.2.26";
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";

    private static readonly Lazy<Pki> Test = new(() => new Pki());

    private readonly FakeTimeStampAuthority _tsa = new(Test.Value.Tsa);
    private readonly PdfSignatureService _sut;

    public PdfSignatureServiceLtvTests() => _sut = new PdfSignatureService(new HttpClient(_tsa));

    // ── fixtures ─────────────────────────────────────────────────────────────

    /// <summary>A root CA, the signer and time-stamp authority it issues, an unrelated root and a second certificate
    /// of the same root (for data that must not match).</summary>
    private sealed class Pki
    {
        public X509Certificate2 Root { get; }
        public X509Certificate2 Signer { get; }
        public X509Certificate2 Tsa { get; }
        public X509Certificate2 OtherRoot { get; }
        public X509Certificate2 Sibling { get; }
        /// <summary>A time-stamp authority of the other root.</summary>
        public X509Certificate2 OtherTsa { get; }
        /// <summary>A root with the test root's very name but another key (ECDSA).</summary>
        public X509Certificate2 Impostor { get; }

        public Pki()
        {
            Root = CreateRoot("Test Root CA");
            OtherRoot = CreateRoot("Other Root CA");
            Signer = Issue(Root, "Ada Lovelace", r =>
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true)));
            Sibling = Issue(Root, "Bea Bianchi", r =>
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true)));
            Tsa = Issue(Root, "Test TSA", r =>
            {
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                r.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], critical: true));
            });
            OtherTsa = Issue(OtherRoot, "Other TSA", r =>
            {
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                r.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], critical: true));
            });
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var impostor = new CertificateRequest(Root.SubjectName, ec, HashAlgorithmName.SHA256);
            impostor.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            impostor.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            impostor.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(impostor.PublicKey, false));
            using var impostorCert = impostor.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            Impostor = X509CertificateLoader.LoadPkcs12(impostorCert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
        }

        /// <summary>A root CA larger than <see cref="PdfSignatureService.MaxCertificateBytes"/> and a signer it issues:
        /// "extension", a 70 KB private extension in the root (the signer stays small); "name", a 70 KB common name, so
        /// the signer, which carries it as its issuer, is oversized too.</summary>
        public static (X509Certificate2 Root, X509Certificate2 Signer) Oversized(string kind)
        {
            var name = kind == "name"
                ? new X500DistinguishedName("CN=" + new string('a', 70_000) + ", O=Test")
                : new X500DistinguishedName("CN=Big Root CA, O=Test");
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            if (kind == "extension") req.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.99999.7", new byte[70_000], false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            var root = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
            return (root, Issue(root, "Big Signer", r =>
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true))));
        }

        /// <summary>A time-stamp authority of <paramref name="root"/> larger than
        /// <see cref="PdfSignatureService.MaxCertificateBytes"/> (a 70 KB private extension).</summary>
        public static X509Certificate2 OversizedTsa(X509Certificate2 root) => Issue(root, "Big TSA", r =>
        {
            r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            r.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], critical: true));
            r.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.99999.7", new byte[70_000], false));
        });

        /// <summary>A signer of <paramref name="root"/> whose serial number has its high bit set (DER: a leading zero byte).</summary>
        public static X509Certificate2 HighBitSerial(X509Certificate2 root) => Issue(root, "Hal Highbit", r =>
            r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true)),
            serial: [0x80, 1, 2, 3, 4, 5, 6, 7, 8]);

        /// <summary>A root CA (basic constraints, key usage, subject key identifier, then <paramref name="root"/>'s
        /// extensions) and a signer it issues (key usage, then <paramref name="signer"/>'s).</summary>
        public static (X509Certificate2 Root, X509Certificate2 Signer) Shaped(Action<CertificateRequest> root, Action<CertificateRequest> signer)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=Shaped Root CA, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            root(req);
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            var rootCert = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
            return (rootCert, Issue(rootCert, "Shaped Signer", r =>
            {
                r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                signer(r);
            }));
        }

        /// <summary>A signer of <paramref name="root"/> naming its key identifier (authority key identifier).</summary>
        public static X509Certificate2 WithAuthorityKeyId(X509Certificate2 root) => Issue(root, "Aki Signer", r =>
        {
            r.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
            r.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        });

        /// <summary>Two certificates each naming the other as issuer ("Loop A" by "Loop B", "Loop B" by "Loop A"), and a
        /// signer issued by "Loop A": a chain that never reaches a self-issued root.</summary>
        public static (X509Certificate2 Signer, byte[] A, byte[] B) Loop()
        {
            using var keyA = RSA.Create(2048);
            using var keyB = RSA.Create(2048);
            var nameA = new X500DistinguishedName("CN=Loop A, O=Test");
            var nameB = new X500DistinguishedName("CN=Loop B, O=Test");
            byte[] Make(X500DistinguishedName subject, RSA key, X500DistinguishedName issuer, RSA issuerKey, byte serial) =>
                new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                    .Create(issuer, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                        DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1), [serial]).RawData;
            using var rsa = RSA.Create(2048);
            using var signer = new CertificateRequest("CN=Looped Signer, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .Create(nameA, X509SignatureGenerator.CreateForRSA(keyA, RSASignaturePadding.Pkcs1),
                    DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1), [3]);
            using var withKey = signer.CopyWithPrivateKey(rsa);
            return (X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable),
                Make(nameA, keyA, nameB, keyB, 1), Make(nameB, keyB, nameA, keyA, 2));
        }

        /// <summary>Distinct self-signed certificates (no key kept) of about <paramref name="size"/> bytes each.</summary>
        public static byte[][] Large(int count, int size) => Enumerable.Range(0, count).Select(i =>
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN=Large {i}, O=Test", ec, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.99999.8", new byte[size - 400], false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            return cert.RawData;
        }).ToArray();

        /// <summary>Self-signed certificates (no key kept) named like the test root: candidates that are not its issuer.</summary>
        public byte[][] Decoys(int count) => Enumerable.Range(0, count).Select(_ =>
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var cert = new CertificateRequest(Root.SubjectName, ec, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            return cert.RawData;
        }).ToArray();

        private static X509Certificate2 CreateRoot(string name)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN={name}, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(2));
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
        }

        private static X509Certificate2 Issue(X509Certificate2 issuer, string name, Action<CertificateRequest> extensions, byte[]? serial = null)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN={name}, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            extensions(req);
            if (serial is null)
            {
                serial = RandomNumberGenerator.GetBytes(9);
                serial[0] = (byte)(serial[0] % 0x7F + 1); // positive, minimal
            }
            using var cert = req.Create(issuer, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1), serial);
            using var withKey = cert.CopyWithPrivateKey(rsa);
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Self Signed, O=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    /// <summary>An RFC 3161 time-stamp authority answering in memory: no network.</summary>
    private sealed class FakeTimeStampAuthority(X509Certificate2 tsa) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.True(Rfc3161TimestampRequest.TryDecode(body, out var query, out _));
            var token = TimeStampToken(query!.GetMessageHash().ToArray(), tsa, query.GetNonce()?.ToArray());
            var w = new AsnWriter(AsnEncodingRules.DER);
            using (w.PushSequence())
            {
                using (w.PushSequence()) w.WriteInteger(0); // granted
                w.WriteEncodedValue(token);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(w.Encode()) };
        }
    }

    /// <summary>A time-stamp token (SHA-256 message imprint <paramref name="hash"/>) signed by <paramref name="tsa"/>.</summary>
    internal static byte[] TimeStampToken(byte[] hash, X509Certificate2 tsa, byte[]? nonce = null, X509IncludeOption include = X509IncludeOption.EndCertOnly,
        int extraValues = 0)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteInteger(1);
            w.WriteObjectIdentifier("1.3.6.1.4.1.99999.1");
            using (w.PushSequence())
            {
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(Sha256Oid);
                    w.WriteNull();
                }
                w.WriteOctetString(hash);
            }
            w.WriteInteger(RandomNumberGenerator.GetInt32(1, int.MaxValue));
            w.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
            if (nonce is not null) w.WriteInteger(nonce);
        }
        var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), w.Encode()));
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, tsa)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = include,
        };
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.47", SigningCertificateV2(tsa)));
        if (extraValues > 0) signer.SignedAttributes.Add(Nulls(extraValues));
        cms.ComputeSignature(signer);
        return cms.Encode();
    }

    /// <summary>A private signed attribute holding <paramref name="count"/> NULL values.</summary>
    private static CryptographicAttributeObject Nulls(int count)
    {
        var nulls = new AsnEncodedDataCollection();
        for (var i = 0; i < count; i++) nulls.Add(new AsnEncodedData("1.3.6.1.4.1.99999.10", new byte[] { 5, 0 }));
        return new CryptographicAttributeObject(new Oid("1.3.6.1.4.1.99999.10"), nulls);
    }

    private static byte[] SigningCertificateV2(X509Certificate2 c)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        using (w.PushSequence())
        using (w.PushSequence())
            w.WriteOctetString(SHA256.HashData(c.RawData));
        return w.Encode();
    }

    private enum OcspStatus { Successful = 0, Unauthorized = 6 }

    /// <summary>A basic OCSP response from <paramref name="issuer"/> answering for <paramref name="cert"/>
    /// (<paramref name="status"/>: 0 good, 1 revoked, 2 unknown), plus <paramref name="padding"/> answers for other
    /// serial numbers. <paramref name="serialAsWritten"/>: the CertID's INTEGER contents written as given, instead of
    /// <paramref name="cert"/>'s serial number.</summary>
    private static byte[] Ocsp(X509Certificate2 cert, X509Certificate2 issuer, int status = 0, int padding = 0,
        OcspStatus responseStatus = OcspStatus.Successful, string hashOid = Sha1Oid, byte[]? serialAsWritten = null)
    {
        byte[] Hash(byte[] data) => hashOid == Sha1Oid ? SHA1.HashData(data) : SHA256.HashData(data);
        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                tbs.WriteOctetString(SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData));
            tbs.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
            using (tbs.PushSequence())
            {
                for (var i = 0; i <= padding; i++)
                {
                    var serial = i == 0 ? cert.SerialNumberBytes.ToArray() : new BigInteger(1_000_000_000 + i).ToByteArray(isUnsigned: true, isBigEndian: true);
                    using (tbs.PushSequence())
                    {
                        using (tbs.PushSequence())
                        {
                            using (tbs.PushSequence())
                            {
                                tbs.WriteObjectIdentifier(hashOid);
                                tbs.WriteNull();
                            }
                            tbs.WriteOctetString(Hash(cert.IssuerName.RawData));
                            tbs.WriteOctetString(Hash(issuer.PublicKey.EncodedKeyValue.RawData));
                            tbs.WriteInteger(i == 0 && serialAsWritten is not null ? serialAsWritten : serial[0] >= 0x80 ? [0, .. serial] : serial);
                        }
                        switch (i == 0 ? status : 0)
                        {
                            case 1:
                                using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                                    tbs.WriteGeneralizedTime(DateTimeOffset.UtcNow.AddDays(-1), omitFractionalSeconds: true);
                                break;
                            default:
                                tbs.WriteNull(new Asn1Tag(TagClass.ContextSpecific, i == 0 ? status : 0));
                                break;
                        }
                        tbs.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
                    }
                }
            }
        }
        var tbsBytes = tbs.Encode();
        var basic = new AsnWriter(AsnEncodingRules.DER);
        using (basic.PushSequence())
        {
            basic.WriteEncodedValue(tbsBytes);
            using (basic.PushSequence())
            {
                basic.WriteObjectIdentifier("1.2.840.113549.1.1.11");
                basic.WriteNull();
            }
            basic.WriteBitString(issuer.GetRSAPrivateKey()!.SignData(tbsBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteEnumeratedValue(responseStatus);
            if (responseStatus == OcspStatus.Successful)
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier("1.3.6.1.5.5.7.48.1.1");
                    w.WriteOctetString(basic.Encode());
                }
        }
        return w.Encode();
    }

    /// <summary>A successful basic OCSP response (signature not computed) answering good for <paramref name="cert"/>
    /// under SHA-1, then <paramref name="hostile"/> answers identical to it but for their CertID hash algorithm: an
    /// OBJECT IDENTIFIER of <paramref name="oidBytes"/> content bytes, one-byte arcs of 100 (1.2.100.100…).</summary>
    private static byte[] OcspWithLongAlgorithms(X509Certificate2 cert, X509Certificate2 issuer, int hostile, int oidBytes)
    {
        var content = new byte[oidBytes];
        content[0] = 0x2A;
        content.AsSpan(1).Fill(100);
        var asOctets = new AsnWriter(AsnEncodingRules.DER);
        asOctets.WriteOctetString(content);
        var longOid = asOctets.Encode();
        longOid[0] = 0x06; // the same length and contents, tagged OBJECT IDENTIFIER
        var serial = cert.SerialNumberBytes.ToArray();
        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                tbs.WriteOctetString(SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData));
            tbs.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
            using (tbs.PushSequence())
                for (var i = 0; i <= hostile; i++)
                    using (tbs.PushSequence())
                    {
                        using (tbs.PushSequence())
                        {
                            using (tbs.PushSequence())
                            {
                                if (i == 0) tbs.WriteObjectIdentifier(Sha1Oid);
                                else tbs.WriteEncodedValue(longOid);
                                tbs.WriteNull();
                            }
                            tbs.WriteOctetString(SHA1.HashData(cert.IssuerName.RawData));
                            tbs.WriteOctetString(SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData));
                            tbs.WriteInteger(serial[0] >= 0x80 ? [0, .. serial] : serial);
                        }
                        tbs.WriteNull(new Asn1Tag(TagClass.ContextSpecific, 0)); // good
                        tbs.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
                    }
        }
        var basic = new AsnWriter(AsnEncodingRules.DER);
        using (basic.PushSequence())
        {
            basic.WriteEncodedValue(tbs.Encode());
            using (basic.PushSequence())
            {
                basic.WriteObjectIdentifier("1.2.840.113549.1.1.11");
                basic.WriteNull();
            }
            basic.WriteBitString(new byte[256]);
        }
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteEnumeratedValue(OcspStatus.Successful);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier("1.3.6.1.5.5.7.48.1.1");
                w.WriteOctetString(basic.Encode());
            }
        }
        return w.Encode();
    }

    private static byte[] Crl(X509Certificate2 issuer)
    {
        using var rsa = issuer.GetRSAPublicKey();
        return new CertificateRevocationListBuilder().Build(issuer, BigInteger.One, DateTimeOffset.Now.AddDays(7), HashAlgorithmName.SHA256,
            rsa is null ? null : RSASignaturePadding.Pkcs1);
    }

    /// <summary>Writes a stream into the update being built and returns its reference.</summary>
    private delegate string StreamWriter(byte[] data, string dictionary = "");

    /// <summary>Appends a revision whose catalog carries /DSS <paramref name="dss"/> (built with the stream writer).</summary>
    private static byte[] AppendDss(byte[] pdf, Func<StreamWriter, string> dss)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var update = new PdfIncrementalUpdate(pdf);
        string Write(byte[] data, string dictionary = "")
        {
            var n = update.Allocate();
            update.WriteObject(n, 0, $"<< {dictionary} /Length {data.Length} >>", data);
            return $"{n} 0 R";
        }
        catalog.Elements["/DSS"] = new PdfLiteral(dss(Write));
        update.Rewrite(catalog);
        return update.Finish();
    }

    private static string Refs(StreamWriter write, params byte[][] items) => "[" + string.Join(" ", items.Select(i => write(i))) + "]";

    /// <summary>/DSS with the root's certificate, plus the given OCSP responses and CRLs (Flate-compressed when asked).</summary>
    private static byte[] AppendDss(byte[] pdf, byte[][]? ocsps = null, byte[][]? crls = null, bool flate = false)
    {
        return AppendDss(pdf, write =>
        {
            StreamWriter w = flate ? (data, _) => write(Compress(data), "/Filter /FlateDecode") : write;
            return $"<< /Certs {Refs(w, Test.Value.Root.RawData)} /OCSPs {Refs(w, ocsps ?? [])} /CRLs {Refs(w, crls ?? [])} >>";
        });
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal)) z.Write(data);
        return output.ToArray();
    }

    /// <summary>Appends a signature field whose dictionary is signed with <paramref name="sign"/> over its byte ranges
    /// (0 to the end of the file but its /Contents): an approval signature (ETSI.CAdES.detached) or, with
    /// <paramref name="documentTimeStamp"/>, a document time-stamp (ETSI.RFC3161).</summary>
    internal static byte[] AppendSigned(byte[] pdf, Func<byte[], byte[]> sign, bool documentTimeStamp = false, int size = 16_384)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        var page = doc.Pages[0];
        var update = new PdfIncrementalUpdate(pdf);
        const string placeholder = "0000000000 0000000000 0000000000 0000000000";
        var hexContents = "<" + new string('0', size * 2) + ">";
        var sigNum = update.Allocate();
        var sigText = documentTimeStamp
            ? $"<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 /ByteRange [{placeholder}] /Contents {hexContents} >>"
            : $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [{placeholder}] /Contents {hexContents} /M (D:20260101000000Z) >>";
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
        if (formRef is not null) update.Rewrite(form);
        else update.Rewrite(catalog);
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

    /// <summary>A document time-stamp by the test TSA over the whole file; <paramref name="wrongImprint"/>: over other
    /// bytes, so it does not hold.</summary>
    private static byte[] AppendDocumentTimeStamp(byte[] pdf, bool wrongImprint = false, X509Certificate2? tsa = null) =>
        AppendSigned(pdf, data => TimeStampToken(SHA256.HashData(wrongImprint ? [.. data, 1] : data), tsa ?? Test.Value.Tsa), documentTimeStamp: true);

    /// <summary>A plain approval signature by the test signer (its certificate only), in a small /Contents.</summary>
    private static byte[] AppendApproval(byte[] pdf, X509Certificate2? signer = null, int size = 4_096) =>
        AppendSigned(pdf, data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signer ?? Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            return cms.Encode();
        }, size: size);

    /// <summary>An approval signature by the test signer, its CMS carrying the root's certificate and, when given, an
    /// adbe-revocationInfoArchival signed attribute with <paramref name="crls"/> and <paramref name="ocsps"/>.</summary>
    private static byte[] AppendArchivalSignature(byte[] pdf, byte[][]? crls = null, byte[][]? ocsps = null, byte[]? rawArchival = null) =>
        AppendSigned(pdf, data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            signer.Certificates.Add(Test.Value.Root);
            if (rawArchival is not null || crls is not null || ocsps is not null)
                signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113583.1.1.8", rawArchival ?? Archival(crls ?? [], ocsps ?? [])));
            cms.ComputeSignature(signer);
            return cms.Encode();
        });

    private static byte[] Archival(byte[][] crls, byte[][] ocsps)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            if (crls.Length > 0)
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                using (w.PushSequence())
                    foreach (var crl in crls) w.WriteEncodedValue(crl);
            if (ocsps.Length > 0)
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                using (w.PushSequence())
                    foreach (var ocsp in ocsps) w.WriteEncodedValue(ocsp);
        }
        return w.Encode();
    }

    /// <summary>The /VRI key of the file's first signature: the upper-case hex SHA-1 of its /Contents bytes.</summary>
    private static string VriKey(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var fields = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!;
        var field = Assert.IsType<PdfDictionary>(((PdfReference)fields.Elements[0]).Value);
        var sig = Assert.IsType<PdfDictionary>(Assert.IsType<PdfReference>(field.Elements["/V"]).Value);
        var contents = Assert.IsType<PdfString>(sig.Elements["/Contents"]).Value;
        return Convert.ToHexString(SHA1.HashData(contents.Select(c => (byte)c).ToArray()));
    }

    private Task<byte[]> SignAsync(bool timeStamp = true, byte[]? pdf = null, X509Certificate2? certificate = null) =>
        _sut.SignAsync(pdf ?? PdfFixtureBuilder.Create(1), new SignRequest
        {
            Certificate = certificate ?? Test.Value.Signer,
            TimestampServer = timeStamp ? new Uri("http://tsa.invalid/") : null,
        });

    /// <summary>The material reported for the file's approval signature (document time-stamps aside), checked to be
    /// otherwise intact; the verification makes no request.</summary>
    private async Task<LtvMaterial> MaterialAsync(byte[] pdf)
    {
        var calls = _tsa.Calls;
        var infos = await _sut.VerifyAsync(pdf);
        Assert.Equal(calls, _tsa.Calls);
        Assert.All(infos.Where(i => i.SubFilter == "ETSI.RFC3161"), i => Assert.Equal(LtvMaterial.NotChecked, i.LtvMaterial));
        var signature = Assert.Single(infos, i => i.SubFilter != "ETSI.RFC3161");
        Assert.True(signature.IntegrityOk);
        return signature.LtvMaterial;
    }

    // ── tests ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NoValidationData_IsNone()
    {
        var signed = await SignAsync();
        Assert.Equal(1, _tsa.Calls);
        Assert.True(Assert.Single(await _sut.VerifyAsync(signed)).HasTimestamp);
        Assert.Equal(LtvMaterial.None, await MaterialAsync(signed));
    }

    [Fact]
    public async Task SelfSignedSigner_IsNone_WhateverTheDssHolds()
    {
        var signed = await SignAsync(certificate: SelfSigned());
        Assert.Equal(LtvMaterial.None, await MaterialAsync(AppendDss(signed, crls: [Crl(Test.Value.Root)])));
    }

    [Fact]
    public async Task DssWithoutMatchingData_IsNone()
    {
        var pki = Test.Value;
        var signed = await SignAsync();
        var dss = AppendDss(signed,
            ocsps:
            [
                Ocsp(pki.Sibling, pki.Root), // another certificate of the same CA
                Ocsp(pki.Signer, pki.Root, status: 2), // "unknown" is no answer
                Ocsp(pki.Signer, pki.OtherRoot), // right serial, another issuer's hashes
                Ocsp(pki.Signer, pki.Root, responseStatus: OcspStatus.Unauthorized),
            ],
            crls: [Crl(pki.OtherRoot), Crl(pki.Impostor)]); // the impostor's CRL: the root's name, another key identifier
        Assert.Equal(LtvMaterial.None, await MaterialAsync(dss));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrlAfterTheSignature_CoveringSignerAndTimeStamp_IsEmbedded(bool flate)
    {
        var signed = await SignAsync();
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(signed, crls: [Crl(Test.Value.Root)], flate: flate)));
    }

    [Fact]
    public async Task IssuerMissingOffline_WithACrlUnderItsName_IsPartial_NotNone()
    {
        // The root's certificate is nowhere in the file: the chain stops at the signer, whose issuer's CRL is embedded.
        var signed = await SignAsync();
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDss(signed, write => $"<< /CRLs {Refs(write, Crl(Test.Value.Root))} >>")));
        Assert.Equal(LtvMaterial.None, await MaterialAsync(AppendDss(signed, write => $"<< /CRLs {Refs(write, Crl(Test.Value.OtherRoot))} >>")));
    }

    [Fact]
    public async Task OcspForTheSignerOnly_IsPartial_UntilTheTimeStampAuthorityIsCoveredToo()
    {
        var pki = Test.Value;
        var signed = await SignAsync();
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDss(signed, ocsps: [Ocsp(pki.Signer, pki.Root)])));
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(signed,
            ocsps: [Ocsp(pki.Signer, pki.Root, hashOid: Sha256Oid), Ocsp(pki.Tsa, pki.Root, status: 1)])));
    }

    [Fact]
    public async Task WithoutATimeStamp_IsPartial_UntilAnIntactDocumentTimeStampFollows()
    {
        var signed = await SignAsync(timeStamp: false);
        var dss = AppendDss(signed, crls: [Crl(Test.Value.Root)]);
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(dss));
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDocumentTimeStamp(dss, wrongImprint: true)));
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDocumentTimeStamp(dss)));
        // A document time-stamp before the DSS covers the signature just as well.
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(AppendDocumentTimeStamp(signed), crls: [Crl(Test.Value.Root)])));
    }

    [Fact]
    public async Task DssOnlyInARevisionBeforeTheSignature_DoesNotCount()
    {
        var before = AppendDss(PdfFixtureBuilder.Create(1), crls: [Crl(Test.Value.Root)]);
        var signed = await SignAsync(pdf: before);
        Assert.Equal(LtvMaterial.None, await MaterialAsync(signed));
        // The same data written again after the signature does.
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(signed, crls: [Crl(Test.Value.Root)])));
    }

    [Fact]
    public async Task VriEntry_IsRead_OnlyUnderThisSignaturesKey()
    {
        var signed = await SignAsync();
        byte[] WithVri(string key) => AppendDss(signed, write =>
            $"<< /Certs {Refs(write, Test.Value.Root.RawData)} /VRI << /{key} << /CRL {Refs(write, Crl(Test.Value.Root))} >> >> >>");
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(WithVri(VriKey(signed))));
        Assert.Equal(LtvMaterial.None, await MaterialAsync(WithVri(new string('A', 40))));
    }

    [Fact]
    public async Task RevocationArchivalInTheCms_IsCounted()
    {
        var pki = Test.Value;
        var plain = PdfFixtureBuilder.Create(1);
        Assert.Equal(LtvMaterial.None, await MaterialAsync(AppendDocumentTimeStamp(AppendArchivalSignature(plain))));
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendArchivalSignature(plain, crls: [Crl(pki.Root)])));
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDocumentTimeStamp(AppendArchivalSignature(plain, crls: [Crl(pki.Root)]))));
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDocumentTimeStamp(AppendArchivalSignature(plain, ocsps: [Ocsp(pki.Signer, pki.Root)]))));
    }

    public static TheoryData<string> MalformedDss => new()
    {
        "dss-not-a-dictionary",
        "crls-not-an-array",
        "entry-not-a-stream",
        "garbage-crl",
        "garbage-ocsp",
        "garbage-certificate",
        "damaged-flate",
        "unknown-filter",
        "vri-not-a-dictionary",
        "vri-entry-not-a-dictionary",
        "trailing-bytes",
    };

    [Theory]
    [MemberData(nameof(MalformedDss))]
    public async Task MalformedDss_IsNotChecked_AndChangesNothingElse(string shape)
    {
        var signed = await SignAsync();
        var key = VriKey(signed);
        var crl = Crl(Test.Value.Root);
        var dss = AppendDss(signed, write => shape switch
        {
            "dss-not-a-dictionary" => "(DSS)",
            "crls-not-an-array" => $"<< /CRLs {write(crl)} >>",
            "entry-not-a-stream" => $"<< /CRLs [{write(crl)} 1] >>",
            "garbage-crl" => $"<< /CRLs {Refs(write, crl, "not a CRL"u8.ToArray())} >>",
            "garbage-ocsp" => $"<< /OCSPs {Refs(write, [0x30, 0x03, 0x0A, 0x01])} /CRLs {Refs(write, crl)} >>",
            "garbage-certificate" => $"<< /Certs {Refs(write, [0x30, 0x00])} /CRLs {Refs(write, crl)} >>",
            "damaged-flate" => $"<< /CRLs [{write(crl)} {write(RandomNumberGenerator.GetBytes(64), "/Filter /FlateDecode")}] >>",
            "unknown-filter" => $"<< /CRLs [{write(crl, "/Filter /JBIG2Decode")}] >>",
            "vri-not-a-dictionary" => $"<< /CRLs {Refs(write, crl)} /VRI [] >>",
            "vri-entry-not-a-dictionary" => $"<< /CRLs {Refs(write, crl)} /VRI << /{key} 5 >> >>",
            _ => $"<< /CRLs {Refs(write, [.. crl, 0])} >>",
        });
        var info = Assert.Single(await _sut.VerifyAsync(dss));
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
        Assert.True(info.IntegrityOk);
        Assert.True(info.HasTimestamp);
        Assert.False(info.CoversWholeDocument);
        Assert.Equal(1, (await _sut.SummarizeAsync(dss))!.Count);
    }

    [Fact]
    public async Task MalformedArchival_IsNotChecked()
    {
        var signed = AppendDocumentTimeStamp(AppendArchivalSignature(PdfFixtureBuilder.Create(1), rawArchival: [0x30, 0x03, 0x02, 0x01, 0x00]));
        Assert.Equal(LtvMaterial.NotChecked, await MaterialAsync(signed));
    }

    [Fact]
    public async Task EntriesUpToTheLimit_AreRead_OnePastIt_IsNotChecked()
    {
        var signed = await SignAsync();
        byte[] WithEntries(int crls) => AppendDss(signed, write =>
        {
            var crl = write(Crl(Test.Value.Root));
            return $"<< /Certs {Refs(write, Test.Value.Root.RawData)} /CRLs [{string.Join(" ", Enumerable.Repeat(crl, crls))}] >>";
        });
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(WithEntries(PdfSignatureService.MaxDssEntries - 1)));
        Assert.Equal(LtvMaterial.NotChecked, await MaterialAsync(WithEntries(PdfSignatureService.MaxDssEntries)));
    }

    [Fact]
    public async Task StreamDecodingPastTheLimit_IsNotChecked()
    {
        var signed = await SignAsync();
        var bomb = Compress(new byte[PdfSignatureService.MaxDssStreamBytes + 1]);
        var dss = AppendDss(signed, write =>
            $"<< /Certs {Refs(write, Test.Value.Root.RawData)} /CRLs [{write(Crl(Test.Value.Root))} {write(bomb, "/Filter /FlateDecode")}] >>");
        Assert.Equal(LtvMaterial.NotChecked, await MaterialAsync(dss));
    }

    [Fact]
    public async Task OcspAnswersPastTheLimit_AreNotChecked()
    {
        var pki = Test.Value;
        var signed = await SignAsync();
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDss(signed, ocsps: [Ocsp(pki.Signer, pki.Root, padding: PdfSignatureService.MaxOcspAnswers - 1)])));
        Assert.Equal(LtvMaterial.NotChecked, await MaterialAsync(AppendDss(signed, ocsps: [Ocsp(pki.Signer, pki.Root, padding: PdfSignatureService.MaxOcspAnswers)])));
    }

    [Fact]
    public async Task DecryptedCopyMode_IsNotChecked()
    {
        var dss = AppendDss(await SignAsync(), crls: [Crl(Test.Value.Root)]);
        var info = Assert.Single(await _sut.VerifyAsync(dss, signedFile: dss.ToArray()));
        Assert.True(info.IntegrityOk);
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
    }

    [Fact]
    public async Task BrokenSignature_IsNotChecked()
    {
        var dss = AppendDss(await SignAsync(), crls: [Crl(Test.Value.Root)]);
        var at = Encoding.Latin1.GetString(dss).IndexOf("/MediaBox", StringComparison.Ordinal);
        dss[at + 1] = (byte)'m'; // inside the signed bytes
        var info = Assert.Single(await _sut.VerifyAsync(dss));
        Assert.False(info.IntegrityOk);
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
    }

    [Fact]
    public async Task SignatureTimeStampWhoseChainIsIncomplete_IsPartial_UntilItsRootIsInTheFile()
    {
        var pki = Test.Value;
        var other = new PdfSignatureService(new HttpClient(new FakeTimeStampAuthority(pki.OtherTsa)));
        var signed = await other.SignAsync(PdfFixtureBuilder.Create(1), new SignRequest
        {
            Certificate = pki.Signer,
            TimestampServer = new Uri("http://tsa.invalid/"),
        });
        byte[] WithDss(params byte[][] certs) => AppendDss(signed, write =>
            $"<< /Certs {Refs(write, certs)} /CRLs {Refs(write, Crl(pki.Root), Crl(pki.OtherRoot))} >>");
        // The other root is nowhere: the time-stamp's chain stops at its TSA, covered by name alone.
        var incomplete = Assert.Single(await other.VerifyAsync(WithDss(pki.Root.RawData)));
        Assert.True(incomplete.HasTimestamp);
        Assert.Equal(LtvMaterial.Partial, incomplete.LtvMaterial);
        Assert.Equal(LtvMaterial.Embedded, Assert.Single(await other.VerifyAsync(WithDss(pki.Root.RawData, pki.OtherRoot.RawData))).LtvMaterial);
    }

    [Fact]
    public async Task DocumentTimeStamp_ByAnAuthorityWithoutRevocationData_StillGivesTheTime()
    {
        // Disclosed residual: a document time-stamp's authority is neither trusted nor covered (the UI says so).
        var signed = await SignAsync(timeStamp: false);
        var dss = AppendDss(signed, crls: [Crl(Test.Value.Root)]);
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDocumentTimeStamp(dss, tsa: Test.Value.OtherTsa)));
    }

    [Fact]
    public async Task Cancellation_DuringTheLtvPass_IsHonoured_NotReportedAsNotChecked()
    {
        var pdf = AppendDss(await SignAsync(), crls: [Crl(Test.Value.Root)]);
        var counted = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Embedded, Assert.Single(PdfSignatureService.VerifyForTesting(pdf, counted)).LtvMaterial);
        Assert.Equal(1, counted.Evaluated);

        using var cts = new CancellationTokenSource();
        var work = new PdfSignatureService.LtvWork { BeforeEvaluate = cts.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => PdfSignatureService.VerifyForTesting(pdf, work, cts.Token));
        Assert.Equal(1, work.Evaluated);
    }

    [Fact]
    public void ManySignatures_AndALargeDss_StayWithinTheWorkBounds()
    {
        var pki = Test.Value;
        const int signatures = PdfSignatureService.MaxLtvSignatures + 6;
        var pdf = PdfFixtureBuilder.Create(1);
        for (var i = 0; i < signatures; i++) pdf = AppendApproval(pdf);
        // The real root first, then decoys named like it: each one a possible issuer of every signer.
        var decoys = pki.Decoys(300);
        pdf = AppendDss(pdf, write => $"<< /Certs {Refs(write, [pki.Root.RawData, .. decoys])} /CRLs {Refs(write, Crl(pki.Root))} >>");

        var work = new PdfSignatureService.LtvWork();
        var infos = PdfSignatureService.VerifyForTesting(pdf, work);
        Assert.Equal(signatures, infos.Count);
        Assert.All(infos, i => Assert.True(i.IntegrityOk));
        // The first ones evaluated (no time-stamp: Partial), the rest past the limit.
        Assert.Equal(PdfSignatureService.MaxLtvSignatures, infos.Count(i => i.LtvMaterial == LtvMaterial.Partial));
        Assert.Equal(signatures - PdfSignatureService.MaxLtvSignatures, infos.Count(i => i.LtvMaterial == LtvMaterial.NotChecked));
        Assert.Equal(PdfSignatureService.MaxLtvSignatures, work.Evaluated);
        Assert.Equal(PdfSignatureService.MaxLtvSignatures, work.ChainBuilds);
        // Each chain build sees the issuer candidates of its certificate, never the whole store.
        Assert.Equal(PdfSignatureService.MaxIssuerCandidates, work.LargestCandidateSet);
        // Every /DSS certificate hashed once; per signature only its own certificate and its chain's.
        Assert.InRange(work.CertificateHashes, decoys.Length + 1, decoys.Length + 1 + PdfSignatureService.MaxLtvSignatures * 4);
    }

    [Theory]
    [InlineData("extension")]
    [InlineData("name")]
    public void OversizedCertificate_IsNeitherIndexedNorEvaluated(string kind)
    {
        var (root, signer) = Pki.Oversized(kind);
        Assert.True(root.RawData.Length > PdfSignatureService.MaxCertificateBytes);
        var pdf = AppendApproval(PdfFixtureBuilder.Create(1), signer, size: 200_000); // the CMS holds the huge name twice
        pdf = AppendDss(pdf, write => $"<< /Certs {Refs(write, root.RawData)} /CRLs {Refs(write, Crl(root))} >>");
        pdf = AppendDocumentTimeStamp(pdf);

        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work), i => i.SubFilter != "ETSI.RFC3161");
        Assert.True(info.IntegrityOk);
        if (kind == "extension")
        {
            // The root is left out of the index: the chain stops at the signer, covered by the CRL's name alone.
            Assert.Equal(LtvMaterial.Partial, info.LtvMaterial);
            Assert.Equal(1, work.Oversized);
        }
        else
        {
            // The signer itself carries the huge name: not evaluated at all.
            Assert.True(signer.RawData.Length > PdfSignatureService.MaxCertificateBytes);
            Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
            Assert.Equal(2, work.Oversized);
            Assert.Equal(0, work.ChainBuilds);
        }
    }

    [Fact]
    public async Task OcspAnswersUnderAnUnsupportedHashAlgorithm_AreNeitherKeptNorScanned()
    {
        // The reviewed attack's shape, scaled down: answers for the signer's own serial number, good, with the right
        // 20-byte hashes, but a 12 KB hash algorithm identifier (about 48 K characters once decoded).
        const int hostile = 2_000, oidBytes = 12_000;
        var pki = Test.Value;
        var signed = await SignAsync();
        var ocsp = OcspWithLongAlgorithms(pki.Signer, pki.Root, hostile, oidBytes);
        Assert.True(ocsp.Length > hostile * oidBytes);
        var pdf = AppendDss(signed, write =>
            $"<< /Certs {Refs(write, pki.Root.RawData)} /OCSPs [{write(Compress(ocsp), "/Filter /FlateDecode")}] >>");

        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work));
        // The one SHA-1 answer among them still covers the signer (the time-stamp authority is not covered).
        Assert.Equal(LtvMaterial.Partial, info.LtvMaterial);
        Assert.False(work.Exhausted);
        // Only that answer is kept: nothing of the others stays in memory (the stream decodes to 24 MB), and matching
        // is lookups, not a scan: two certificates checked (signer, time-stamp authority), each at most one CRL question
        // and two per digest, each asked of two indexes.
        Assert.Equal(1, work.OcspAnswers);
        Assert.InRange(work.PeakMemory, 1, 1L << 20);
        Assert.InRange(work.RevocationLookups, 1, 2 * (1 + 2 * 4) * 2);
        Assert.Equal(0, work.Memory);
    }

    [Fact]
    public void ObjectIdentifierPastTheLimit_IsSkippedUndecoded()
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        w.WriteObjectIdentifier(Sha256Oid);
        w.WriteObjectIdentifier("1.2." + string.Join('.', Enumerable.Repeat("100", PdfSignatureService.MaxOidBytes)));
        w.WriteInteger(7);
        var reader = new AsnReader(w.Encode(), AsnEncodingRules.BER);
        Assert.Equal(Sha256Oid, PdfSignatureService.ReadOid(reader));
        Assert.Null(PdfSignatureService.ReadOid(reader));
        Assert.Equal(7, (int)reader.ReadInteger());
        Assert.Throws<AsnContentException>(() => PdfSignatureService.ReadOid(new AsnReader(new byte[] { 0x02, 0x01, 0x07 }, AsnEncodingRules.BER)));
    }

    [Fact]
    public async Task IndexedCertificates_AreCappedInTotal_ByTheMemoryBudget()
    {
        var signed = await SignAsync();
        const int size = 60_000;
        var each = PdfSignatureService.CertificateMemoryFactor * (long)size + PdfSignatureService.EntryMemory;
        var fit = (int)(PdfSignatureService.MaxLtvMemory / each);
        var large = Pki.Large(fit + 2, size);
        Assert.All(large, c => Assert.InRange(c.Length, size - 1_000, PdfSignatureService.MaxCertificateBytes));
        byte[] WithLarge(int count) => AppendDss(signed, write =>
        {
            StreamWriter flate = (data, _) => write(Compress(data), "/Filter /FlateDecode");
            return $"<< /Certs {Refs(flate, [Test.Value.Root.RawData, .. large[..count]])} /CRLs {Refs(write, Crl(Test.Value.Root))} >>";
        });

        // Well within the budget: read as usual.
        var within = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Embedded, Assert.Single(PdfSignatureService.VerifyForTesting(WithLarge(fit - 8), within)).LtvMaterial);
        Assert.False(within.Exhausted);
        Assert.InRange(within.PeakMemory, (fit - 8) * each * 9 / 10, PdfSignatureService.MaxLtvMemory);

        // Past it: the /DSS does not fit, so nothing is decided.
        var past = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.NotChecked, Assert.Single(PdfSignatureService.VerifyForTesting(WithLarge(fit + 2), past)).LtvMaterial);
        Assert.Equal(1, past.MemoryOverruns);
        Assert.False(past.Exhausted);
        Assert.Equal(0, past.Evaluated);
        Assert.InRange(past.PeakMemory, PdfSignatureService.MaxLtvMemory + 1, PdfSignatureService.MaxLtvMemory + 2 * each);
    }

    [Fact]
    public void PastTheBudget_ThePassStops_AndOnlyTheSignaturesNotYetDecidedAreNotChecked()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        for (var i = 0; i < 3; i++) pdf = AppendApproval(pdf);
        pdf = AppendDss(pdf, crls: [Crl(Test.Value.Root)]);
        var starts = new List<long>();
        PdfSignatureService.LtvWork full = null!;
        full = new PdfSignatureService.LtvWork { BeforeEvaluate = () => starts.Add(full.Work) };
        LtvMaterial[] States(PdfSignatureService.LtvWork work) =>
            PdfSignatureService.VerifyForTesting(pdf, work).Select(i => i.LtvMaterial).ToArray();
        Assert.Equal([LtvMaterial.Partial, LtvMaterial.Partial, LtvMaterial.Partial], States(full));
        Assert.False(full.Exhausted);
        Assert.Equal(3, starts.Count);

        // Work: exactly what the pass needs is enough; up to where the third signature starts, only the first two.
        var exact = new PdfSignatureService.LtvWork { WorkLimit = full.Work };
        Assert.Equal([LtvMaterial.Partial, LtvMaterial.Partial, LtvMaterial.Partial], States(exact));
        Assert.False(exact.Exhausted);
        var cut = new PdfSignatureService.LtvWork { WorkLimit = starts[2] };
        Assert.Equal([LtvMaterial.Partial, LtvMaterial.Partial, LtvMaterial.NotChecked], States(cut));
        Assert.True(cut.Exhausted);
        Assert.Equal(3, cut.Evaluated);

        // Memory: what the pass held at most is enough; a byte less is not, for the signatures that reach it (each one
        // on its own: a memory overrun does not stop the pass).
        var held = new PdfSignatureService.LtvWork { MemoryLimit = full.PeakMemory };
        Assert.Equal([LtvMaterial.Partial, LtvMaterial.Partial, LtvMaterial.Partial], States(held));
        var tight = new PdfSignatureService.LtvWork { MemoryLimit = full.PeakMemory - 1 };
        Assert.Contains(LtvMaterial.NotChecked, States(tight));
        Assert.True(tight.MemoryOverruns >= 1);
        Assert.False(tight.Exhausted);
        Assert.Equal(3, tight.Evaluated);
        Assert.Equal(0, tight.Memory); // everything held was given back
    }

    [Fact]
    public void SignatureContents_AreChargedByTheirCms_TheirPaddingByItsBytes()
    {
        byte[] Signed(int attribute, int size) => AppendDss(AppendApproval(AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            if (attribute > 0)
            {
                var value = new AsnWriter(AsnEncodingRules.DER);
                value.WriteOctetString(new byte[attribute]);
                signer.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.99999.9", value.Encode()));
            }
            cms.ComputeSignature(signer);
            return cms.Encode();
        }, size: size)), crls: [Crl(Test.Value.Root)]);
        const long limit = 8L << 20;
        LtvMaterial[] States(byte[] pdf, PdfSignatureService.LtvWork work)
        {
            var infos = PdfSignatureService.VerifyForTesting(pdf, work);
            Assert.All(infos, i => Assert.True(i.IntegrityOk));
            return infos.Select(i => i.LtvMaterial).ToArray();
        }

        // A 2 MiB /Contents of a few KB of CMS and zero padding, then an ordinary signature: within an 8 MiB budget.
        var padded = new PdfSignatureService.LtvWork { MemoryLimit = limit };
        Assert.Equal([LtvMaterial.Partial, LtvMaterial.Partial], States(Signed(0, 1 << 20), padded));
        Assert.Equal(0, padded.MemoryOverruns);

        // A CMS of over 1 MiB, charged as what decoding it may hold: past the same budget. That signature only is
        // NotChecked; the pass goes on with the next one.
        var large = new PdfSignatureService.LtvWork { MemoryLimit = limit };
        Assert.Equal([LtvMaterial.NotChecked, LtvMaterial.Partial], States(Signed(1 << 20, (1 << 20) + 16_384), large));
        Assert.Equal(1, large.MemoryOverruns);
        Assert.False(large.Exhausted);
        Assert.Equal(2, large.Evaluated);
        Assert.Equal(0, large.Memory);
    }

    [Fact]
    public void OversizedSignatureTimeStampCertificate_LeavesTheSignatureNotChecked()
    {
        var bigTsa = Pki.OversizedTsa(Test.Value.Root);
        Assert.True(bigTsa.RawData.Length > PdfSignatureService.MaxCertificateBytes);
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            var si = cms.SignerInfos[0];
            si.AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", TimeStampToken(SHA256.HashData(si.GetSignature()), bigTsa)));
            return cms.Encode();
        }, size: 200_000);
        pdf = AppendDss(pdf, crls: [Crl(Test.Value.Root)]);

        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work));
        Assert.True(info.IntegrityOk);
        Assert.True(info.HasTimestamp);
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
        Assert.True(work.Oversized >= 1);
        Assert.Equal(0, work.ChainBuilds);
    }

    [Fact]
    public async Task SerialNumberWithALeadingZero_MatchesOnlyTheSameInteger()
    {
        var pki = Test.Value;
        var signer = Pki.HighBitSerial(pki.Root);
        var signed = await SignAsync(certificate: signer);
        // DER INTEGER 00 80 01 …: the leading zero in the certificate and in the OCSP CertID.
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(signed, ocsps: [Ocsp(signer, pki.Root), Ocsp(pki.Tsa, pki.Root)])));
        // The same bytes without it are another (negative) integer: not an answer for this certificate.
        byte[] negative = [0x80, 1, 2, 3, 4, 5, 6, 7, 8];
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDss(signed,
            ocsps: [Ocsp(signer, pki.Root, serialAsWritten: negative), Ocsp(pki.Tsa, pki.Root)])));
    }

    [Fact]
    public async Task CertificateStreamPastTheSizeLimit_IsNotParsed()
    {
        var signed = await SignAsync();
        var blob = new byte[PdfSignatureService.MaxCertificateBytes + 1]; // no certificate at all
        var pdf = AppendDss(signed, write => $"<< /Certs {Refs(write, Test.Value.Root.RawData, blob)} /CRLs {Refs(write, Crl(Test.Value.Root))} >>");
        var work = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Embedded, Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work)).LtvMaterial);
        Assert.Equal(1, work.Oversized);
    }

    [Fact]
    public async Task VerifyWithoutLongTermValidation_LeavesItNotChecked()
    {
        var pdf = AppendDss(await SignAsync(), crls: [Crl(Test.Value.Root)]);
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(pdf));
        var info = Assert.Single(await _sut.VerifyAsync(pdf, longTermValidation: false));
        Assert.True(info.IntegrityOk);
        Assert.True(info.HasTimestamp);
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
    }

    // ── round 5: certificate shapes, CMS walk, chain walk ───────────────────

    private static void PrivateExtensions(CertificateRequest request, int count)
    {
        for (var i = 0; i < count; i++) request.CertificateExtensions.Add(new X509Extension($"1.3.6.1.4.1.99999.20.{i}", new byte[] { 5, 0 }, false));
    }

    /// <summary>An extension of <paramref name="kind"/> (san, constraints, policies, mappings) with
    /// <paramref name="entries"/> entries.</summary>
    private static X509Extension Listing(string kind, int entries)
    {
        if (kind == "san")
        {
            var san = new SubjectAlternativeNameBuilder();
            for (var i = 0; i < entries; i++) san.AddDnsName($"name{i}.example.com");
            return san.Build();
        }
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            if (kind == "constraints")
            {
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    for (var i = 0; i < entries; i++)
                        using (w.PushSequence())
                            w.WriteCharacterString(UniversalTagNumber.IA5String, $"x{i}.example", new Asn1Tag(TagClass.ContextSpecific, 2));
            }
            else
                for (var i = 0; i < entries; i++)
                    using (w.PushSequence())
                    {
                        w.WriteObjectIdentifier($"1.3.6.1.4.1.99999.30.{i}");
                        if (kind == "mappings") w.WriteObjectIdentifier($"1.3.6.1.4.1.99999.31.{i}");
                    }
        }
        var oid = kind switch { "constraints" => "2.5.29.30", "policies" => "2.5.29.32", _ => "2.5.29.33" };
        return new X509Extension(oid, w.Encode(), false);
    }

    [Theory]
    [InlineData("extensions-at-the-limit", LtvMaterial.Embedded)]
    [InlineData("extensions-past-the-limit", LtvMaterial.Partial)]
    [InlineData("san-small", LtvMaterial.Embedded)]
    [InlineData("san-large", LtvMaterial.Partial)]
    [InlineData("constraints-small", LtvMaterial.Embedded)]
    [InlineData("constraints-large", LtvMaterial.Partial)]
    [InlineData("policies-small", LtvMaterial.Embedded)]
    [InlineData("policies-large", LtvMaterial.Partial)]
    [InlineData("mappings-small", LtvMaterial.Embedded)]
    [InlineData("mappings-large", LtvMaterial.Partial)]
    [InlineData("signer-extensions-past-the-limit", LtvMaterial.NotChecked)]
    public void CertificateExtensionsPastTheLimits_LeaveTheCertificateOut(string shape, LtvMaterial expected)
    {
        // The root carries the shape (3 extensions of its own), or the signer does (1 of its own).
        var (root, signer) = Pki.Shaped(r =>
        {
            switch (shape)
            {
                case "extensions-at-the-limit": PrivateExtensions(r, PdfSignatureService.MaxCertificateExtensions - 3); break;
                case "extensions-past-the-limit": PrivateExtensions(r, PdfSignatureService.MaxCertificateExtensions - 2); break;
                case "signer-extensions-past-the-limit": break;
                default:
                    var kind = shape[..shape.IndexOf('-')];
                    var extension = Listing(kind, shape.EndsWith("large") ? 500 : 10);
                    Assert.True(shape.EndsWith("large")
                        ? extension.RawData.Length > PdfSignatureService.MaxCertificateExtensionBytes
                        : extension.RawData.Length < PdfSignatureService.MaxCertificateExtensionBytes);
                    r.CertificateExtensions.Add(extension);
                    break;
            }
        }, r =>
        {
            if (shape == "signer-extensions-past-the-limit") PrivateExtensions(r, PdfSignatureService.MaxCertificateExtensions);
        });
        var pdf = AppendApproval(PdfFixtureBuilder.Create(1), signer, size: 32_768);
        pdf = AppendDss(pdf, write => $"<< /Certs {Refs(write, root.RawData)} /CRLs {Refs(write, Crl(root))} >>");
        pdf = AppendDocumentTimeStamp(pdf);

        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work), i => i.SubFilter != "ETSI.RFC3161");
        Assert.True(info.IntegrityOk);
        Assert.Equal(expected, info.LtvMaterial);
        // Left out: the root is no issuer (the chain stops at the signer, covered by the CRL's name alone); the signer
        // is not evaluated.
        Assert.Equal(expected == LtvMaterial.Embedded ? 0 : 1, work.Oversized);
    }

    [Fact]
    public void CmsCertificates_AreCountedBeforeAnyIsRead()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var extra = Enumerable.Range(0, PdfSignatureService.MaxDssEntries).Select(i =>
        {
            using var c = new CertificateRequest($"CN=Extra {i}", ec, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
            return X509CertificateLoader.LoadCertificate(c.RawData);
        }).ToArray();
        byte[] WithCertificates(int count) => AppendDss(AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            signer.Certificates.AddRange(extra[..(count - 1)]);
            cms.ComputeSignature(signer);
            return cms.Encode();
        }, size: 2 << 20), crls: [Crl(Test.Value.Root)]);

        // The signer's and the others up to the limit: all read.
        var within = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Partial, Assert.Single(PdfSignatureService.VerifyForTesting(WithCertificates(PdfSignatureService.MaxDssEntries), within)).LtvMaterial);
        Assert.Equal(1 + PdfSignatureService.MaxDssEntries, within.CertificateHashes); // the /DSS root and every CMS certificate
        // One more: none of them is read.
        var past = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(WithCertificates(PdfSignatureService.MaxDssEntries + 1), past));
        Assert.True(info.IntegrityOk);
        Assert.Equal(LtvMaterial.NotChecked, info.LtvMaterial);
        Assert.Equal(1, past.CertificateHashes); // the /DSS root only
    }

    [Fact]
    public async Task DocumentTimeStampWhoseTokenDoesNotVerify_IsNeitherHashedNorCounted()
    {
        var dss = AppendDss(await SignAsync(timeStamp: false), crls: [Crl(Test.Value.Root)]);
        var good = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Embedded,
            Assert.Single(PdfSignatureService.VerifyForTesting(AppendDocumentTimeStamp(dss), good), i => i.SubFilter != "ETSI.RFC3161").LtvMaterial);
        Assert.Equal(1, good.DocumentTimeStampHashes);

        // A token whose signature cannot be verified: damaged (its last byte; the token does not even decode), or
        // without the authority's certificate (it decodes, but its signer is not there). No time-stamp, and the file
        // is not hashed for it.
        foreach (var damage in new Func<byte[], byte[]>[]
                 {
                     data => { var token = TimeStampToken(SHA256.HashData(data), Test.Value.Tsa); token[^1] ^= 0xFF; return token; },
                     data => TimeStampToken(SHA256.HashData(data), Test.Value.Tsa, include: X509IncludeOption.None),
                 })
        {
            var work = new PdfSignatureService.LtvWork();
            var infos = PdfSignatureService.VerifyForTesting(AppendSigned(dss, damage, documentTimeStamp: true), work);
            Assert.Contains(infos, i => i.SubFilter == "ETSI.RFC3161" && i.IntegrityChecked);
            Assert.Equal(LtvMaterial.Partial, Assert.Single(infos, i => i.SubFilter != "ETSI.RFC3161").LtvMaterial);
            Assert.Equal(0, work.DocumentTimeStampHashes);
        }
    }

    [Fact]
    public void IssuersNamingEachOther_AreWalkedOnce()
    {
        var (signer, a, b) = Pki.Loop();
        var pdf = AppendApproval(PdfFixtureBuilder.Create(1), signer);
        pdf = AppendDss(pdf, write => $"<< /Certs {Refs(write, a, b)} >>");
        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work));
        Assert.True(info.IntegrityOk);
        Assert.Equal(LtvMaterial.None, info.LtvMaterial);
        Assert.Equal(1, work.ChainBuilds);
        // Signer → Loop A → Loop B, whose issuer (Loop A) is already in the chain: three lookups, the last one empty.
        Assert.Equal(3, work.ChainSteps);
    }

    [Fact]
    public async Task IssuerNamedAlike_WithAnotherKeyIdentifier_IsNotLinked()
    {
        var pki = Test.Value;
        var signed = await SignAsync(certificate: Pki.WithAuthorityKeyId(pki.Root));
        // The real root: linked by name and key identifier, the chain complete.
        Assert.Equal(LtvMaterial.Embedded, await MaterialAsync(AppendDss(signed, crls: [Crl(pki.Root)])));
        // Only a root of the same name with another key identifier (and its own CRL): not the signer's issuer, so the
        // signer's chain stops short (its CRL counts by name alone); the time-stamp authority names no key identifier.
        Assert.Equal(LtvMaterial.Partial, await MaterialAsync(AppendDss(signed, write =>
            $"<< /Certs {Refs(write, pki.Impostor.RawData)} /CRLs {Refs(write, Crl(pki.Impostor))} >>")));
    }

    [Fact]
    public void RevocationArchive_IsFoundWithoutVisitingOtherAttributesValues()
    {
        var pki = Test.Value;
        const int values = 200_000;
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, pki.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            signer.Certificates.Add(pki.Root);
            var nulls = new AsnEncodedDataCollection();
            for (var i = 0; i < values; i++) nulls.Add(new AsnEncodedData("1.3.6.1.4.1.99999.10", new byte[] { 5, 0 }));
            signer.SignedAttributes.Add(new CryptographicAttributeObject(new Oid("1.3.6.1.4.1.99999.10"), nulls));
            signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113583.1.1.8", Archival([Crl(pki.Root)], [])));
            cms.ComputeSignature(signer);
            return cms.Encode();
        }, size: 1 << 20);
        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work));
        Assert.True(info.IntegrityOk);
        Assert.Equal(LtvMaterial.Partial, info.LtvMaterial); // the archive's CRL covers the signer; no time-stamp
        // The other attribute's values are counted up to the limit only, then passed over whole.
        Assert.InRange(work.Work, 1, values * (long)PdfSignatureService.LookupWork);
    }

    // ── round 6 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task TimeStampTokenAttributeValues_AreCountedBeforeDotNetDecodesThem()
    {
        var dss = AppendDss(await SignAsync(timeStamp: false), crls: [Crl(Test.Value.Root)]);
        // Within the count (the token's own three attributes, one value each, plus these): a time-stamp, hashed.
        var within = new PdfSignatureService.LtvWork();
        var pdf = AppendSigned(dss, data => TimeStampToken(SHA256.HashData(data), Test.Value.Tsa, extraValues: PdfSignatureService.MaxDssEntries - 8),
            documentTimeStamp: true);
        Assert.Equal(LtvMaterial.Embedded, Assert.Single(PdfSignatureService.VerifyForTesting(pdf, within), i => i.SubFilter != "ETSI.RFC3161").LtvMaterial);
        Assert.Equal(1, within.DocumentTimeStampHashes);
        // Past it: the token is not handed to .NET at all (no time-stamp, nothing hashed).
        var past = new PdfSignatureService.LtvWork();
        pdf = AppendSigned(dss, data => TimeStampToken(SHA256.HashData(data), Test.Value.Tsa, extraValues: PdfSignatureService.MaxDssEntries),
            documentTimeStamp: true);
        var infos = PdfSignatureService.VerifyForTesting(pdf, past);
        Assert.Contains(infos, i => i.SubFilter == "ETSI.RFC3161" && i.IntegrityChecked);
        Assert.Equal(LtvMaterial.Partial, Assert.Single(infos, i => i.SubFilter != "ETSI.RFC3161").LtvMaterial);
        Assert.Equal(0, past.DocumentTimeStampHashes);
    }

    [Theory]
    [InlineData(100, LtvMaterial.Embedded)]
    [InlineData(PdfSignatureService.MaxDssEntries + 1, LtvMaterial.NotChecked)]
    public void SignatureAttributeValues_PastTheCount_AreNotDecodedForItsTimeStamp(int values, LtvMaterial expected)
    {
        var pdf = AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            signer.Certificates.Add(Test.Value.Root);
            signer.SignedAttributes.Add(Nulls(values));
            cms.ComputeSignature(signer);
            var si = cms.SignerInfos[0];
            si.AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", TimeStampToken(SHA256.HashData(si.GetSignature()), Test.Value.Tsa)));
            return cms.Encode();
        }, size: 65_536);
        pdf = AppendDss(pdf, crls: [Crl(Test.Value.Root)]);
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, new PdfSignatureService.LtvWork()));
        Assert.True(info.IntegrityOk);
        Assert.True(info.HasTimestamp);
        Assert.Equal(expected, info.LtvMaterial);
    }

    [Fact]
    public async Task DocumentTimeStampWithACounterSigner_IsVerifiedOnItsOwnSignature()
    {
        var dss = AppendDss(await SignAsync(timeStamp: false), crls: [Crl(Test.Value.Root)]);
        // A counter-signer whose certificate is not in the token: only the token signer's own signature is checked.
        var pdf = AppendSigned(dss, data =>
        {
            var cms = new SignedCms();
            cms.Decode(TimeStampToken(SHA256.HashData(data), Test.Value.Tsa));
            cms.SignerInfos[0].ComputeCounterSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Test.Value.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.None,
            });
            return cms.Encode();
        }, documentTimeStamp: true);
        var work = new PdfSignatureService.LtvWork();
        Assert.Equal(LtvMaterial.Embedded,
            Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work), i => i.SubFilter != "ETSI.RFC3161").LtvMaterial);
        Assert.Equal(1, work.DocumentTimeStampHashes);
    }

    [Fact]
    public void CrossCertificateListedFirst_TheSelfSignedVersionIsTheIssuer()
    {
        var pki = Test.Value;
        var signer = Pki.WithAuthorityKeyId(pki.Root);
        // The test root's name, key and key identifier, issued by another CA: a cross-certificate of it.
        using var crossKey = RSA.Create(2048);
        var crossRequest = new CertificateRequest("CN=Cross CA, O=Test", crossKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        crossRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var crossCa = crossRequest.CreateSelfSigned(DateTimeOffset.Now.AddDays(-3), DateTimeOffset.Now.AddYears(3));
        var request = new CertificateRequest(pki.Root.SubjectName, pki.Root.PublicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(pki.Root.Extensions["2.5.29.14"]!);
        using var cross = request.Create(crossCa, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1), [9, 9]);

        var pdf = AppendApproval(PdfFixtureBuilder.Create(1), signer);
        pdf = AppendDss(pdf, write => $"<< /Certs {Refs(write, cross.RawData, pki.Root.RawData)} /CRLs {Refs(write, Crl(pki.Root))} >>");
        pdf = AppendDocumentTimeStamp(pdf);
        var work = new PdfSignatureService.LtvWork();
        var info = Assert.Single(PdfSignatureService.VerifyForTesting(pdf, work), i => i.SubFilter != "ETSI.RFC3161");
        Assert.True(info.IntegrityOk);
        Assert.Equal(LtvMaterial.Embedded, info.LtvMaterial);
        Assert.Equal(1, work.ChainSteps); // signer → root
    }
}
