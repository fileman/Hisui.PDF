using System.Diagnostics;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Long-term validation material (<see cref="LtvMaterial"/>), read offline: nothing is downloaded, no revocation
/// service is contacted. A chain is linked here by names and key identifiers only, never by the platform's path
/// building and never by checking a certificate's signature (the material's presence is reported, not its trust): from
/// the signing certificate up through certificates the file holds, to a self-issued root the file holds or this
/// computer's root stores hold. Every read is bounded:
/// <list type="bullet">
/// <item>one budget for the whole pass (<see cref="LtvWork"/>): the memory held on the file's behalf
/// (<see cref="MaxLtvMemory"/>: each certificate, CMS, cached stream and piece of revocation data, charged
/// conservatively while it is kept) and the work done on it (<see cref="MaxLtvWork"/>: each byte decoded, walked or
/// hashed, each index lookup and candidate visited). Past the work budget the pass stops and every signature not yet
/// decided is NotChecked; past the memory budget, the signature being evaluated is NotChecked (the whole pass when it
/// happens on the /DSS or a document time-stamp);</item>
/// <item>every certificate, CMS, CRL and OCSP response is read by a walk over its DER here, charged per byte, before
/// anything of it is kept or handed to .NET; every value kept is fixed-size (the SHA-256 of a name, key identifier,
/// serial number or OCSP CertID; an OCSP hash algorithm is one of four digests), length-capped
/// (<see cref="MaxKeyIdBytes"/>, <see cref="MaxOidBytes"/>), or a certificate within <see cref="MaxCertificateBytes"/>,
/// <see cref="MaxCertificateExtensions"/> and <see cref="MaxCertificateExtensionBytes"/> charged to the budget;
/// revocation data and issuers are found by key, never by scanning the file's data;</item>
/// <item>the /DSS entries (<see cref="MaxDssEntries"/>) and the bytes its streams decode to (<see cref="MaxDssBytes"/>,
/// through the content decoder), each stream decoded, and each certificate and piece of revocation data indexed, once
/// per verification;</item>
/// <item>the OCSP answers (<see cref="MaxOcspAnswers"/>), the document time-stamps checked
/// (<see cref="MaxDocumentTimeStamps"/>);</item>
/// <item>the signatures evaluated (<see cref="MaxLtvSignatures"/>, the first ones in field order, the others
/// NotChecked), and per evaluated signature two chain walks over at most <see cref="MaxChainCandidates"/> candidate
/// certificates (at most <see cref="MaxIssuerCandidates"/> per issuer name), at most <see cref="MaxChainLength"/>
/// certificates long.</item>
/// </list>
/// Anything that cannot be read within them, or that does not read as the structure it must be, gives
/// <see cref="LtvMaterial.NotChecked"/>, never an exception (cancellation aside).
/// </summary>
internal sealed partial class PdfSignatureService
{
    /// <summary>Most entries of one kind read in one pass or one structure: the /DSS array entries, its /VRI key visits
    /// and the CMS revocation archive entries, all together over the pass; and, per CMS (a signature's or a time-stamp
    /// token's), its certificates, its signers, its archive attribute values and its time-stamp attributes.</summary>
    internal const int MaxDssEntries = 4_096;

    /// <summary>Most bytes all /DSS streams may decode to, all together.</summary>
    internal const long MaxDssBytes = 128L << 20;

    /// <summary>Most bytes one /DSS stream may decode to (a large CA's CRL holds a few megabytes).</summary>
    internal const long MaxDssStreamBytes = 32L << 20;

    /// <summary>Largest certificate (DER) indexed or evaluated. Real certificates hold a few KiB; the largest standard
    /// ones, with a post-quantum SLH-DSA signature (up to about 49 KiB), still fit. A larger one is not material here: it
    /// is not indexed (so it never counts as embedded, nor as an issuer candidate) and not even walked, and a signing or
    /// time-stamp certificate larger than this leaves the signature NotChecked. Counted in
    /// <see cref="LtvWork.Oversized"/>, as are those past the extension limits below.</summary>
    internal const int MaxCertificateBytes = 64 << 10;

    /// <summary>Most extensions of a certificate indexed or evaluated (real ones hold about ten); one with more is left
    /// out as one larger than <see cref="MaxCertificateBytes"/>.</summary>
    internal const int MaxCertificateExtensions = 32;

    /// <summary>Largest value of a subject alternative name, name constraints, certificate policies or policy mappings
    /// extension in a certificate indexed or evaluated (real ones hold well under 1 KiB); a certificate with a larger one,
    /// or with more than <see cref="MaxCertificateExtensions"/> extensions, is left out as one larger than
    /// <see cref="MaxCertificateBytes"/>. Those are the extensions whose processing a platform's path building multiplies
    /// against each other.</summary>
    internal const int MaxCertificateExtensionBytes = 4 << 10;

    /// <summary>Longest CRL authority key identifier compared (real ones are a 20-byte SHA-1); a longer one matches
    /// nothing. An OCSP CertID's issuer name and key hashes are not kept at all: they must be exactly as long as their
    /// digest (at most 64 bytes, SHA-512) or the answer is dropped, and are then hashed into the answer's key.</summary>
    private const int MaxKeyIdBytes = 64;

    /// <summary>Longest OBJECT IDENTIFIER decoded, tag and length included (those compared here take at most 11 bytes):
    /// a longer one is skipped undecoded, as one that matches nothing.</summary>
    internal const int MaxOidBytes = 32;

    /// <summary>Most OCSP single responses read, all responses together.</summary>
    internal const int MaxOcspAnswers = 10_000;

    /// <summary>Longest certificate chain considered complete, root included (real ones hold three or four).</summary>
    internal const int MaxChainLength = 16;

    /// <summary>Most document time-stamps checked.</summary>
    internal const int MaxDocumentTimeStamps = 64;

    /// <summary>Most signature dictionaries whose material is evaluated in one verification: the first ones in field
    /// order (not signing order); the others are NotChecked.</summary>
    internal const int MaxLtvSignatures = 64;

    /// <summary>Most certificates gathered as possible issuers for one chain walk.</summary>
    internal const int MaxChainCandidates = 64;

    /// <summary>Most possible issuers taken for one certificate (those whose key identifier it names first), and most
    /// roots of one name looked at in this computer's stores.</summary>
    internal const int MaxIssuerCandidates = 8;

    /// <summary>Most certificates read from each of this computer's root stores.</summary>
    internal const int MaxStoreRoots = 4_096;

    /// <summary>
    /// Most memory one pass holds at once on the file's behalf, as charged (<see cref="LtvWork.Hold"/>): each indexed
    /// certificate at <see cref="CertificateMemoryFactor"/> times its size plus <see cref="EntryMemory"/>; each signature's
    /// /Contents, while it is evaluated, as <see cref="ContentsMemory"/>; each cached stream, CRL and OCSP answer at
    /// <see cref="EntryMemory"/>; each root kept from this computer's stores at its size plus <see cref="EntryMemory"/>.
    /// 64 MiB: a heavy real file (a few hundred 2 KiB certificates, ten thousand OCSP answers, a 1 MiB CMS) is charged
    /// about a third of it, an ordinary one well under 1 MiB, while what any file can make the pass keep stays a fixed
    /// amount, whatever its fields hold. A signature whose CMS is larger than about 5 MiB does not fit (NotChecked).
    /// </summary>
    internal const long MaxLtvMemory = 64L << 20;

    /// <summary>
    /// Most work one pass does, in byte-equivalents (<see cref="LtvWork.Charge"/>): each byte decoded, walked, copied or
    /// hashed; <see cref="LookupWork"/> per index lookup or candidate visited. 512 MiB, about a second of hashing and
    /// parsing. A /DSS at the decoder's own maximum (<see cref="MaxDssBytes"/>) is charged up to 384 MiB when its
    /// streams are CRLs and OCSP responses (decoded, then walked and copied out: 3× per byte), leaving the rest for the
    /// signatures; up to 512 MiB, the whole budget, when they are certificates (decoded, then walked, hashed and their
    /// names hashed: 4× per byte), which ends the pass with every signature NotChecked. An ordinary file (three signatures) is charged about
    /// 60 KB, one with 70 signatures and 301 /DSS certificates about 1.6 MB, reading this computer's root stores (when a
    /// chain's root is not in the file) under 1 MB.
    /// </summary>
    internal const long MaxLtvWork = 512L << 20;

    /// <summary>Memory charged per byte of an indexed certificate: the DER it keeps alive, its key identifier copies and
    /// what .NET holds where one is handed to it (a time-stamp authority's), with a margin.</summary>
    internal const int CertificateMemoryFactor = 8;

    /// <summary>Memory charged per byte of a signature's (or document time-stamp's) CMS while it is evaluated, on top of
    /// its /Contents bytes (padding included, one each; two per hex digit while the hex text is read): the DER copy, the
    /// decoded CMS's copy when .NET decodes it, and the attribute types it turns into dotted text up front (up to four
    /// characters, eight bytes, per byte).</summary>
    internal const int CmsMemoryFactor = 10;

    /// <summary>Memory charged per cached stream, certificate, CRL or OCSP answer, beyond its bytes: its fixed-size
    /// keys (64 hex characters each), the record and its index slots.</summary>
    internal const int EntryMemory = 512;

    /// <summary>Work charged per index lookup or candidate visited.</summary>
    internal const int LookupWork = 64;

    private const string RevocationArchivalOid = "1.2.840.113583.1.1.8"; // adbe-revocationInfoArchival
    private const string SignatureTimeStampOid = "1.2.840.113549.1.9.16.2.14"; // id-aa-signatureTimeStampToken
    private const string OcspBasicOid = "1.3.6.1.5.5.7.48.1.1"; // id-pkix-ocsp-basic
    private const string SignedDataOid = "1.2.840.113549.1.7.2";
    private const string SubjectKeyIdOid = "2.5.29.14";
    private const string AuthorityKeyIdOid = "2.5.29.35";

    /// <summary>What one verification's long-term validation pass did (counted, for the work bounds), its budget
    /// (<see cref="MemoryLimit"/>, <see cref="WorkLimit"/>: the constants unless a test sets them), and a test hook called
    /// before each signature is evaluated.</summary>
    internal sealed class LtvWork
    {
        public int Evaluated { get; set; }
        /// <summary>Chain walks (two per signature with a time-stamp, one without).</summary>
        public int ChainBuilds { get; set; }
        public int LargestCandidateSet { get; set; }
        /// <summary>Issuer lookups made by the chain walks, one per certificate above the first.</summary>
        public int ChainSteps { get; set; }
        public int CertificateHashes { get; set; }
        /// <summary>Certificates left out for their size or their extensions (<see cref="MaxCertificateBytes"/>).</summary>
        public int Oversized { get; set; }
        /// <summary>OCSP answers indexed (good or revoked, under one of the four digests, hashes of its length).</summary>
        public int OcspAnswers { get; set; }
        /// <summary>Lookups made in the revocation indexes.</summary>
        public int RevocationLookups { get; set; }
        /// <summary>Document time-stamps whose signed byte ranges were hashed.</summary>
        public int DocumentTimeStampHashes { get; set; }
        /// <summary>Self-issued certificates read from this computer's root stores.</summary>
        public int StoreRoots { get; set; }
        /// <summary>Times something did not fit the memory budget.</summary>
        public int MemoryOverruns { get; private set; }
        /// <summary>Memory held now, as charged.</summary>
        public long Memory { get; private set; }
        public long PeakMemory { get; private set; }
        /// <summary>Work done, as charged.</summary>
        public long Work { get; private set; }
        /// <summary>The work budget ran out: the pass stopped there.</summary>
        public bool Exhausted { get; private set; }
        public long MemoryLimit { get; init; } = MaxLtvMemory;
        public long WorkLimit { get; init; } = MaxLtvWork;
        public Action? BeforeEvaluate { get; init; }

        /// <summary>Charges <paramref name="bytes"/> of memory held until <see cref="Release"/> (counted even when it
        /// throws, so the holder releases it either way); past the limit, or once the work ran out, throws
        /// <see cref="LtvBudgetExceeded"/>.</summary>
        public void Hold(long bytes)
        {
            Memory += bytes;
            PeakMemory = Math.Max(PeakMemory, Memory);
            if (Exhausted) throw new LtvBudgetExceeded();
            if (Memory <= MemoryLimit) return;
            MemoryOverruns++;
            throw new LtvBudgetExceeded();
        }

        public void Release(long bytes) => Memory -= bytes;

        /// <summary>Charges <paramref name="units"/> of work; past the limit (from then on, for good) throws
        /// <see cref="LtvBudgetExceeded"/>.</summary>
        public void Charge(long units)
        {
            Work += units;
            if (!Exhausted && Work <= WorkLimit) return;
            Exhausted = true;
            throw new LtvBudgetExceeded();
        }
    }

    /// <summary>Something is past the pass's budget (<see cref="LtvWork"/>).</summary>
    private sealed class LtvBudgetExceeded() : Exception("The long-term validation pass is past its budget.");

    /// <summary>Test seam: the full verification of <paramref name="pdf"/> (offline) with its LTV pass counted in
    /// <paramref name="work"/>.</summary>
    internal static IReadOnlyList<SignatureInfo> VerifyForTesting(byte[] pdf, LtvWork work, CancellationToken ct = default) =>
        Verify(pdf, pdf, downloadCertificates: false, ct, work);

    /// <summary>The digests an OCSP CertID may use here; any other drops the answer.</summary>
    private enum Digest { Sha1, Sha256, Sha384, Sha512 }

    private static Digest? DigestOf(string? oid) => oid switch
    {
        "1.3.14.3.2.26" => Digest.Sha1,
        "2.16.840.1.101.3.4.2.1" => Digest.Sha256,
        "2.16.840.1.101.3.4.2.2" => Digest.Sha384,
        "2.16.840.1.101.3.4.2.3" => Digest.Sha512,
        _ => null,
    };

    private static int LengthOf(Digest digest) => digest switch
    {
        Digest.Sha1 => 20,
        Digest.Sha256 => 32,
        Digest.Sha384 => 48,
        _ => 64,
    };

    private static byte[] HashWith(Digest digest, ReadOnlySpan<byte> data) => digest switch
    {
        Digest.Sha1 => SHA1.HashData(data),
        Digest.Sha256 => SHA256.HashData(data),
        Digest.Sha384 => SHA384.HashData(data),
        _ => SHA512.HashData(data),
    };

    /// <summary>A CRL (<see cref="CrlIssuerKey"/>: the key of its issuer name; <see cref="CrlKeyIdKey"/>: the key of the
    /// key identifier of its authority key identifier extension, null when absent or longer than
    /// <see cref="MaxKeyIdBytes"/>) or an OCSP response (<see cref="Answers"/>: the certificates it answers good or
    /// revoked for).</summary>
    private sealed record Revocation(string? CrlIssuerKey, string? CrlKeyIdKey, IReadOnlyList<OcspAnswer> Answers);

    /// <summary>One OCSP CertID, kept fixed-size: its digest, the key of its serial number, and the key of the whole
    /// CertID (<see cref="AnswerKey"/>).</summary>
    private sealed record OcspAnswer(Digest Digest, string SerialKey, string Key);

    /// <summary>The fixed-size index key of a name, key identifier or serial number: its SHA-256, hex.</summary>
    private static string Key(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>The key of an OCSP CertID: the SHA-256 of its digest, its serial number's key and its two hashes (each
    /// exactly the digest's length, so the concatenation is unambiguous).</summary>
    private static string AnswerKey(Digest digest, string serialKey, ReadOnlySpan<byte> nameHash, ReadOnlySpan<byte> keyHash)
    {
        Span<byte> data = stackalloc byte[1 + 64 + 64 + 64];
        data[0] = (byte)digest;
        var n = 1 + Encoding.ASCII.GetBytes(serialKey, data[1..]);
        nameHash.CopyTo(data[n..]);
        n += nameHash.Length;
        keyHash.CopyTo(data[n..]);
        n += keyHash.Length;
        return Key(data[..n]);
    }

    /// <summary>A certificate as this pass reads it (<see cref="ReadCertificate"/>): its DER, its SHA-256 (hex), and the
    /// parts it is linked and matched on (slices of the DER, key identifiers at most its size), with the keys of its
    /// subject and issuer names.</summary>
    private sealed record Cert(ReadOnlyMemory<byte> Der, string Hash, ReadOnlyMemory<byte> Issuer, ReadOnlyMemory<byte> Subject,
        ReadOnlyMemory<byte> Serial, ReadOnlyMemory<byte> PublicKey, byte[]? KeyId, byte[]? AuthorityKeyId, string IssuerKey, string SubjectKey)
    {
        public bool SelfIssued => Subject.Span.SequenceEqual(Issuer.Span);
    }

    /// <summary>
    /// Reads an X.509 certificate by a walk over its DER (charged), never through the platform: Certificate { tbs {
    /// version [0] OPTIONAL, serialNumber, signature, issuer, validity, subject, subjectPublicKeyInfo, issuerUniqueID [1]
    /// OPTIONAL, subjectUniqueID [2] OPTIONAL, extensions [3] OPTIONAL }, signatureAlgorithm, signatureValue }; of the
    /// extensions, the subject and authority key identifiers (the first of each). Null, counted as oversized when
    /// <paramref name="counted"/> (a certificate of the file), when it is larger than <see cref="MaxCertificateBytes"/>
    /// (not walked at all), has more than <see cref="MaxCertificateExtensions"/> extensions, or a subject alternative
    /// name, name constraints, certificate policies or policy mappings value larger than
    /// <see cref="MaxCertificateExtensionBytes"/>. Throws when it does not read as a certificate.
    /// </summary>
    private static Cert? ReadCertificate(ReadOnlyMemory<byte> der, LtvWork work, bool counted = true)
    {
        if (der.Length > MaxCertificateBytes) return Oversized();
        work.Charge(3L * der.Length); // walked, hashed, its names hashed
        var outer = new AsnReader(der, AsnEncodingRules.BER);
        var certificate = outer.ReadSequence();
        if (outer.HasData) throw new AsnContentException("Data after the certificate.");
        var tbs = certificate.ReadSequence();
        certificate.ReadSequence(); // signatureAlgorithm
        certificate.ReadEncodedValue(); // signatureValue
        if (certificate.HasData) throw new AsnContentException("Data after the certificate's signature.");
        if (tbs.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))) tbs.ReadEncodedValue(); // version
        var serial = tbs.ReadIntegerBytes();
        tbs.ReadSequence(); // signature
        var issuer = ReadName(tbs);
        tbs.ReadSequence(); // validity
        var subject = ReadName(tbs);
        var spki = tbs.ReadSequence();
        spki.ReadSequence(); // algorithm
        ReadOnlyMemory<byte> publicKey = spki.TryReadPrimitiveBitString(out _, out var bits) ? bits : spki.ReadBitString(out _);
        byte[]? keyId = null, authorityKeyId = null;
        var extensionsTag = new Asn1Tag(TagClass.ContextSpecific, 3, isConstructed: true);
        var count = 0;
        while (tbs.HasData)
        {
            if (!tbs.PeekTag().HasSameClassAndValue(extensionsTag))
            {
                tbs.ReadEncodedValue(); // issuerUniqueID, subjectUniqueID
                continue;
            }
            var extensions = tbs.ReadSequence(extensionsTag).ReadSequence();
            while (extensions.HasData)
            {
                if (++count > MaxCertificateExtensions) return Oversized();
                var extension = extensions.ReadSequence();
                var oid = ReadOid(extension);
                if (extension.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean)) extension.ReadBoolean();
                ReadOnlyMemory<byte> value = extension.TryReadPrimitiveOctetString(out var primitive) ? primitive : extension.ReadOctetString();
                switch (oid)
                {
                    case "2.5.29.17" or "2.5.29.30" or "2.5.29.32" or "2.5.29.33" when value.Length > MaxCertificateExtensionBytes:
                        return Oversized(); // subject alternative name, name constraints, certificate policies, policy mappings
                    case SubjectKeyIdOid when keyId is null:
                        keyId = new AsnReader(value, AsnEncodingRules.BER).ReadOctetString();
                        break;
                    case AuthorityKeyIdOid when authorityKeyId is null:
                        var aki = new AsnReader(value, AsnEncodingRules.BER).ReadSequence();
                        var keyIdTag = new Asn1Tag(TagClass.ContextSpecific, 0);
                        authorityKeyId = aki.HasData && aki.PeekTag().HasSameClassAndValue(keyIdTag) ? aki.ReadOctetString(keyIdTag) : [];
                        break;
                }
            }
        }
        if (counted) work.CertificateHashes++;
        return new Cert(der, Convert.ToHexString(SHA256.HashData(der.Span)), issuer, subject, serial, publicKey, keyId,
            authorityKeyId is { Length: > 0 } ? authorityKeyId : null, Key(issuer.Span), Key(subject.Span));

        Cert? Oversized()
        {
            if (counted) work.Oversized++;
            return null;
        }
    }

    private static ReadOnlyMemory<byte> ReadName(AsnReader reader) =>
        reader.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence) ? reader.ReadEncodedValue() : throw new AsnContentException("Not a name.");

    /// <summary>What this pass reads of a CMS SignedData (RFC 5652), found by <see cref="ReadCms"/>: its certificates
    /// (the plain X.509 ones), how many signers it has, and of the first signer its identifier (issuer and serial number,
    /// or key identifier), the values of its revocation archival signed attribute, and the first value of each of its
    /// signature time-stamp unsigned attributes. <see cref="ManyAttributeValues"/>: its signers' attributes hold more than
    /// <see cref="MaxDssEntries"/> values all together (they were not all visited), so it must not be handed to .NET,
    /// which decodes every value as an object of its own.</summary>
    private sealed record CmsParts(List<ReadOnlyMemory<byte>> Certificates, int Signers, ReadOnlyMemory<byte>? SidIssuer,
        ReadOnlyMemory<byte> SidSerial, byte[]? SidKeyId, List<ReadOnlyMemory<byte>> Archival, List<ReadOnlyMemory<byte>> TimeStamps,
        bool ManyAttributeValues)
    {
        /// <summary>The certificate among <paramref name="certificates"/> the first signer names.</summary>
        public Cert? Signer(IEnumerable<Cert> certificates, LtvWork work)
        {
            foreach (var cert in certificates)
            {
                work.Charge(LookupWork);
                if (SidIssuer is { } issuer
                        ? cert.Serial.Span.SequenceEqual(SidSerial.Span) && cert.Issuer.Span.SequenceEqual(issuer.Span)
                        : SidKeyId is { } keyId && cert.KeyId is { } own && own.AsSpan().SequenceEqual(keyId))
                    return cert;
            }
            return null;
        }
    }

    /// <summary>
    /// Reads a CMS ContentInfo holding SignedData { version, digestAlgorithms, encapContentInfo, certificates [0]
    /// OPTIONAL, crls [1] OPTIONAL, signerInfos } by a walk over its DER (charged), before .NET loads any of it as
    /// certificates or attributes. Every value of every signer's signed and unsigned attributes is counted (charged
    /// each) up to <see cref="MaxDssEntries"/>, all signers together: past it, with <paramref name="strict"/> (a
    /// time-stamp token, which .NET always decodes) it throws <see cref="InvalidDataException"/>, otherwise
    /// <see cref="CmsParts.ManyAttributeValues"/> is set and the values of attributes other than the two read are
    /// skipped whole from then on. More than <see cref="MaxDssEntries"/> certificates, signers, archive values or
    /// time-stamp attributes throws <see cref="InvalidDataException"/>; a structure that is not SignedData throws
    /// <see cref="AsnContentException"/>.
    /// </summary>
    private static CmsParts ReadCms(ReadOnlyMemory<byte> der, LtvWork work, bool strict)
    {
        work.Charge(der.Length);
        var outer = new AsnReader(der, AsnEncodingRules.BER);
        var contentInfo = outer.ReadSequence();
        if (ReadOid(contentInfo) != SignedDataOid) throw new AsnContentException("Not signed data.");
        var signedData = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)).ReadSequence();
        signedData.ReadIntegerBytes(); // version
        signedData.ReadEncodedValue(); // digestAlgorithms
        signedData.ReadEncodedValue(); // encapContentInfo
        var certificates = new List<ReadOnlyMemory<byte>>();
        var certificatesTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
        if (signedData.PeekTag().HasSameClassAndValue(certificatesTag))
        {
            var set = signedData.ReadSetOf(certificatesTag);
            for (var n = 1; set.HasData; n++)
            {
                if (n > MaxDssEntries) throw new InvalidDataException("Too many certificates in a CMS.");
                work.Charge(LookupWork);
                var choice = set.ReadEncodedValue();
                if (choice.Span[0] == 0x30) certificates.Add(choice); // a certificate; the other choices are tagged
            }
        }
        if (signedData.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true))) signedData.ReadEncodedValue(); // crls
        var signerInfos = signedData.ReadSetOf();
        var values = 0;
        var many = false;
        var si = signerInfos.ReadSequence();
        si.ReadIntegerBytes(); // version
        ReadOnlyMemory<byte>? sidIssuer = null;
        ReadOnlyMemory<byte> sidSerial = default;
        byte[]? sidKeyId = null;
        if (si.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
        {
            var issuerAndSerial = si.ReadSequence();
            sidIssuer = ReadName(issuerAndSerial);
            sidSerial = issuerAndSerial.ReadIntegerBytes();
        }
        else sidKeyId = si.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0));
        si.ReadEncodedValue(); // digestAlgorithm
        var archival = new List<ReadOnlyMemory<byte>>();
        var signedTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
        if (si.PeekTag().HasSameClassAndValue(signedTag)) Attributes(si.ReadSetOf(signedTag), RevocationArchivalOid, archival, firstOnly: false);
        si.ReadEncodedValue(); // signatureAlgorithm
        si.ReadEncodedValue(); // signature
        var timeStamps = new List<ReadOnlyMemory<byte>>();
        var unsignedTag = new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true);
        if (si.HasData && si.PeekTag().HasSameClassAndValue(unsignedTag)) Attributes(si.ReadSetOf(unsignedTag), SignatureTimeStampOid, timeStamps, firstOnly: true);
        var signers = 1;
        for (; signerInfos.HasData; signers++)
        {
            if (signers == MaxDssEntries) throw new InvalidDataException("Too many signers in a CMS.");
            var other = signerInfos.ReadSequence();
            other.ReadIntegerBytes(); // version
            other.ReadEncodedValue(); // sid
            other.ReadEncodedValue(); // digestAlgorithm
            if (other.PeekTag().HasSameClassAndValue(signedTag)) Attributes(other.ReadSetOf(signedTag), null, null, firstOnly: false);
            other.ReadEncodedValue(); // signatureAlgorithm
            other.ReadEncodedValue(); // signature
            if (other.HasData && other.PeekTag().HasSameClassAndValue(unsignedTag)) Attributes(other.ReadSetOf(unsignedTag), null, null, firstOnly: false);
        }
        return new CmsParts(certificates, signers, sidIssuer, sidSerial, sidKeyId, archival, timeStamps, many);

        // The values of attribute type `type` go to `into` (only the first of each such attribute with `firstOnly`);
        // every value is counted.
        void Attributes(AsnReader attributes, string? type, List<ReadOnlyMemory<byte>>? into, bool firstOnly)
        {
            while (attributes.HasData)
            {
                work.Charge(LookupWork);
                var attribute = attributes.ReadSequence();
                var oid = ReadOid(attribute);
                var set = attribute.ReadSetOf();
                var taken = false;
                while (set.HasData)
                {
                    var wanted = into is not null && oid == type && !(firstOnly && taken);
                    if (many && !wanted) break; // past the count: skipped whole
                    work.Charge(LookupWork);
                    var value = set.ReadEncodedValue();
                    if (!many && ++values > MaxDssEntries)
                    {
                        if (strict) throw new InvalidDataException("Too many attribute values in a CMS.");
                        many = true;
                    }
                    if (!wanted) continue;
                    if (into!.Count == MaxDssEntries) throw new InvalidDataException("Too many attribute values in a CMS.");
                    into.Add(value);
                    taken = true;
                }
            }
        }
    }

    /// <summary>
    /// Sets <see cref="SignatureInfo.LtvMaterial"/> on every entry of <paramref name="signatures"/> (one computation per
    /// signature dictionary, at most <see cref="MaxLtvSignatures"/> of them). <paramref name="pdf"/> is the file the
    /// dictionaries were read from (tied). A /DSS that cannot be read (or does not fit the budget) leaves every entry
    /// <see cref="LtvMaterial.NotChecked"/>, as does a document time-stamp that does not fit; any failure for one
    /// signature, a memory overrun included, leaves that one NotChecked; past the work budget, every signature not yet
    /// decided.
    /// </summary>
    private static void SetLtvMaterial(byte[] pdf, PdfDictionary catalog, List<SignatureInfo> signatures, List<PdfDictionary> dictionaries,
        LtvWork work, CancellationToken ct)
    {
        if (signatures.Count == 0) return;
        Dss dss;
        try { dss = new Dss(catalog, work, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"Hisui.Pdf: the document's validation data (/DSS) cannot be read: {ex.Message}");
            return;
        }
        using (dss)
        using (var roots = new RootStore(work))
        {
            List<long> stamps;
            try { stamps = DocumentTimeStamps(pdf, signatures, dictionaries, work, ct); }
            catch (LtvBudgetExceeded ex)
            {
                Trace.TraceWarning($"Hisui.Pdf: {ex.Message}");
                return;
            }
            var done = new Dictionary<int, LtvMaterial>();
            for (var i = 0; i < signatures.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var s = signatures[i];
                if (!done.TryGetValue(s.DictionaryId, out var material))
                {
                    material = LtvMaterial.NotChecked;
                    // Only a signature whose bytes and CMS Check confirmed (tied to its dictionary, intact); a document
                    // time-stamp is not a signature with a chain of its own to report on here. Past the work budget, none.
                    if (s.IntegrityOk && s.SubFilter != "ETSI.RFC3161" && !work.Exhausted && work.Evaluated < MaxLtvSignatures)
                    {
                        work.Evaluated++;
                        work.BeforeEvaluate?.Invoke();
                        try { material = MaterialOf(pdf, dictionaries[i], s, dss, roots, stamps, work, ct); }
                        catch (LtvBudgetExceeded ex)
                        {
                            Trace.TraceWarning($"Hisui.Pdf: {ex.Message}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Trace.TraceWarning($"Hisui.Pdf: the validation material of a signature cannot be read: {ex.Message}");
                        }
                    }
                    done[s.DictionaryId] = material;
                }
                signatures[i] = s with { LtvMaterial = material };
            }
        }
    }

    /// <summary>One signature's material (see <see cref="LtvMaterial"/>). <paramref name="documentStamps"/>: where the
    /// signed bytes of each intact document time-stamp end.</summary>
    private static LtvMaterial MaterialOf(byte[] pdf, PdfDictionary sig, SignatureInfo info, Dss dss, RootStore roots, List<long> documentStamps,
        LtvWork work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (info.SignedUpTo is not { } end || ByteRange(sig) is not { } r) return LtvMaterial.NotChecked;
        long held = 0; // the /Contents, held while this signature is evaluated
        CertIndex? local = null;
        try
        {
            var (gap, der) = ReadContents(pdf, r, work, ref held);
            work.Charge((long)gap.Length + der.Length); // both hashed for the /VRI keys
            var parts = ReadCms(der, work, strict: false);
            // The CMS's own certificates (counted by the walk, at most MaxDssEntries), the signer named among them.
            local = new CertIndex(work);
            var own = new List<Cert>();
            foreach (var raw in parts.Certificates)
                if (ReadCertificate(raw, work) is { } cert)
                {
                    own.Add(cert);
                    local.Add(cert);
                }
            if (parts.Signer(own, work) is not { } signer) return LtvMaterial.NotChecked;

            // Revocation data: the CMS's own (signed, so as old as the signature), and /DSS streams written after the
            // signed bytes (a stream's body lies at its file position; one in a revision the signature covers is older).
            var revocations = new RevocationIndex();
            foreach (var value in parts.Archival)
                foreach (var revocation in dss.Archival(value))
                    revocations.Add(long.MaxValue, revocation);
            foreach (var (position, revocation) in dss.Vri(VriKeys(gap, der)))
                if (position >= end) revocations.Add(position, revocation);
            var sources = new Sources(dss.Revocations, end, revocations, work);

            // The signature time-stamp, verified as Check verifies it (its token's certificates counted first); its chain
            // needs revocation data too.
            Cert? stamp = null;
            if (parts.TimeStamps.Count > 0)
            {
                // .NET decodes every attribute value as an object of its own: not past the count.
                if (parts.ManyAttributeValues) throw new InvalidDataException("Too many attribute values in a CMS.");
                work.Charge(der.Length); // decoded by .NET for its signer
                var cms = new SignedCms();
                cms.Decode(der);
                var si = cms.SignerInfos[0];
                foreach (var token in parts.TimeStamps)
                {
                    CmsParts tokenParts;
                    try { tokenParts = ReadCms(token, work, strict: true); }
                    catch (AsnContentException) { continue; } // not a token: as one that does not decode
                    work.Charge(2L * token.Length); // decoded, and its signature verified
                    if (!Rfc3161TimestampToken.TryDecode(token, out var decoded, out _) || !decoded.VerifySignatureForSignerInfo(si, out var tsa))
                        continue;
                    using (tsa) stamp = tsa is null ? null : ReadCertificate(tsa.RawData, work);
                    if (stamp is null) return LtvMaterial.NotChecked;
                    foreach (var raw in tokenParts.Certificates) local.Add(ReadCertificate(raw, work));
                    break;
                }
            }

            var signerChain = Coverage(signer, local, dss.Certificates, roots, sources, work, ct);
            var stampChain = stamp is null ? new ChainCoverage(0, 0, true) : Coverage(stamp, local, dss.Certificates, roots, sources, work, ct);
            // A self-signed signing certificate has nothing revocation data could be about: None, whatever the time-stamp has.
            if (signerChain.Needed == 0 || signerChain.Covered + stampChain.Covered == 0) return LtvMaterial.None;
            var timed = stamp is not null || documentStamps.Any(e => e > end);
            return signerChain.Complete && stampChain.Complete && timed &&
                   signerChain.Covered == signerChain.Needed && stampChain.Covered == stampChain.Needed
                ? LtvMaterial.Embedded
                : LtvMaterial.Partial;
        }
        finally
        {
            local?.Dispose();
            work.Release(held);
        }
    }

    /// <summary>The bytes of a signature's /Contents (<see cref="Gap"/>) and its CMS (<see cref="TrimDer"/>), the memory
    /// they hold charged: two bytes per hex digit while the hex text is read, then <see cref="ContentsMemory"/>, all added
    /// to <paramref name="held"/> for the caller to release (even when this throws). The hex text is charged as work.</summary>
    private static (byte[] Gap, byte[] Der) ReadContents(byte[] pdf, long[] r, LtvWork work, ref long held)
    {
        var text = 2 * (r[2] - r[0] - r[1]);
        held += text;
        work.Hold(text);
        work.Charge(text / 2);
        var gap = Gap(pdf, r);
        var der = TrimDer(gap);
        held -= text;
        work.Release(text);
        var memory = ContentsMemory(gap.Length, der.Length);
        held += memory;
        work.Hold(memory);
        return (gap, der);
    }

    /// <summary>The memory charged for a /Contents of <paramref name="gap"/> bytes whose CMS is <paramref name="der"/>
    /// bytes long, while it is evaluated: its bytes, and <see cref="CmsMemoryFactor"/> per byte of CMS.</summary>
    private static long ContentsMemory(int gap, int der) => gap + (long)CmsMemoryFactor * der;

    /// <summary>The memory charged for an indexed certificate of <paramref name="length"/> bytes (see
    /// <see cref="CertificateMemoryFactor"/>).</summary>
    private static long CertificateMemory(int length) => (long)CertificateMemoryFactor * length + EntryMemory;

    /// <summary>The bytes of the hex string between the byte ranges (the signature's /Contents, padding included).</summary>
    private static byte[] Gap(byte[] pdf, long[] r)
    {
        var hex = Encoding.ASCII.GetString(pdf, (int)(r[0] + r[1] + 1), (int)(r[2] - r[0] - r[1] - 2));
        return Convert.FromHexString(Regex.Replace(hex, @"\s", ""));
    }

    /// <summary>The /VRI keys a validator may have used for this signature: the upper-case hex SHA-1 of its /Contents
    /// bytes, padding included (ETSI TS 102 778-4), or of the CMS alone (some writers hash it without the padding). Both
    /// are this signature's own bytes.</summary>
    private static string[] VriKeys(byte[] contents, byte[] der) =>
        [Convert.ToHexString(SHA1.HashData(contents)), Convert.ToHexString(SHA1.HashData(der))];

    /// <summary>Certificates by hash, by subject name and by subject name and key identifier, every key fixed-size; a
    /// duplicate is left out. Each certificate kept is charged to the budget (<see cref="CertificateMemory"/>) until the
    /// index is disposed.</summary>
    private sealed class CertIndex(LtvWork work) : IDisposable
    {
        private readonly HashSet<string> _hashes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Cert>> _bySubject = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Cert>> _byKeyId = new(StringComparer.Ordinal);
        private long _held;

        /// <summary>Indexes <paramref name="cert"/>; false when it is null (left out) or already in.</summary>
        public bool Add(Cert? cert)
        {
            if (cert is null || _hashes.Contains(cert.Hash)) return false;
            var cost = CertificateMemory(cert.Der.Length);
            _held += cost;
            work.Hold(cost);
            _hashes.Add(cert.Hash);
            Bucket(_bySubject, cert.SubjectKey).Add(cert);
            if (cert.KeyId is { } keyId)
            {
                work.Charge(keyId.Length);
                Bucket(_byKeyId, cert.SubjectKey + Key(keyId)).Add(cert);
            }
            return true;

            static List<Cert> Bucket(Dictionary<string, List<Cert>> map, string key) =>
                map.TryGetValue(key, out var list) ? list : map[key] = [];
        }

        public bool Contains(string hash) => _hashes.Contains(hash);

        /// <summary>Certificates named <paramref name="issuerKey"/> whose key identifier is keyed <paramref name="keyIdKey"/>.</summary>
        public IEnumerable<Cert> WithKeyId(string issuerKey, string? keyIdKey) =>
            keyIdKey is not null && _byKeyId.TryGetValue(issuerKey + keyIdKey, out var matching) ? matching : [];

        /// <summary>Certificates named <paramref name="issuerKey"/>.</summary>
        public IEnumerable<Cert> Named(string issuerKey) => _bySubject.TryGetValue(issuerKey, out var named) ? named : [];

        public void Dispose()
        {
            work.Release(_held);
            _held = 0;
        }
    }

    /// <summary>
    /// The self-issued certificates of this computer's root stores (current user, then local machine), read once per
    /// pass, the first time a chain's issuer is not in the file: <see cref="X509Store.Certificates"/> of each store, at
    /// most <see cref="MaxStoreRoots"/> from each, each read by <see cref="ReadCertificate"/> (charged, not counted as
    /// the file's), indexed by the key of its subject name. Its cost depends on the certificates installed on this
    /// computer only; a lookup is one dictionary access by the fixed-size key of the issuer name the file's certificate
    /// gives, whatever else that certificate holds. Each root kept is charged at its size plus
    /// <see cref="EntryMemory"/> until disposed.
    /// </summary>
    private sealed class RootStore(LtvWork work) : IDisposable
    {
        private Dictionary<string, List<Cert>>? _bySubject;
        private bool _failed;
        private long _held;

        /// <summary>The roots named <paramref name="subjectKey"/>, at most <see cref="MaxIssuerCandidates"/>. When the
        /// stores did not fit the budget, throws <see cref="LtvBudgetExceeded"/> (each time: what the failed read held is
        /// given back, and it is not tried again).</summary>
        public IEnumerable<Cert> Named(string subjectKey)
        {
            if (_failed) throw new LtvBudgetExceeded();
            if (_bySubject is null)
            {
                try { _bySubject = Load(); }
                catch (LtvBudgetExceeded)
                {
                    _failed = true;
                    Dispose();
                    throw;
                }
            }
            return _bySubject.TryGetValue(subjectKey, out var named) ? named.Take(MaxIssuerCandidates) : [];
        }

        private Dictionary<string, List<Cert>> Load()
        {
            var bySubject = new Dictionary<string, List<Cert>>(StringComparer.Ordinal);
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                X509Certificate2Collection certificates;
                try
                {
                    using var store = new X509Store(StoreName.Root, location);
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    certificates = store.Certificates;
                }
                catch (CryptographicException) { continue; }
                try
                {
                    for (var i = 0; i < certificates.Count && i < MaxStoreRoots; i++)
                    {
                        Cert? root;
                        try { root = ReadCertificate(certificates[i].RawData, work, counted: false); }
                        catch (AsnContentException) { continue; }
                        if (root is not { SelfIssued: true } || !hashes.Add(root.Hash)) continue;
                        var cost = (long)root.Der.Length + EntryMemory;
                        _held += cost;
                        work.Hold(cost);
                        work.StoreRoots++;
                        (bySubject.TryGetValue(root.SubjectKey, out var list) ? list : bySubject[root.SubjectKey] = []).Add(root);
                    }
                }
                finally
                {
                    foreach (var cert in certificates) cert.Dispose();
                }
            }
            return bySubject;
        }

        public void Dispose()
        {
            work.Release(_held);
            _held = 0;
        }
    }

    /// <summary>The revocation data present, by fixed-size key, each key with the latest file position it was found at:
    /// CRLs by the key of their issuer name, and by that and the key of their authority key identifier; OCSP answers by
    /// the key of their whole CertID (<see cref="AnswerKey"/>), and the digests answered under per serial number key. Each
    /// question is one lookup, whatever the file holds. A piece of revocation data listed twice is indexed once.</summary>
    private sealed class RevocationIndex
    {
        private readonly HashSet<Revocation> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, long> _crlsByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _crlsByKeyId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long[]> _digests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _answers = new(StringComparer.Ordinal);

        public void Add(long position, Revocation revocation)
        {
            if (!_seen.Add(revocation)) return;
            if (revocation.CrlIssuerKey is { } issuer)
            {
                Latest(_crlsByName, issuer, position);
                if (revocation.CrlKeyIdKey is { } keyId) Latest(_crlsByKeyId, issuer + keyId, position);
            }
            foreach (var answer in revocation.Answers)
            {
                if (!_digests.TryGetValue(answer.SerialKey, out var latest))
                    _digests[answer.SerialKey] = latest = [long.MinValue, long.MinValue, long.MinValue, long.MinValue];
                latest[(int)answer.Digest] = Math.Max(latest[(int)answer.Digest], position);
                Latest(_answers, answer.Key, position);
            }

            static void Latest(Dictionary<string, long> map, string key, long position) =>
                map[key] = map.TryGetValue(key, out var at) ? Math.Max(at, position) : position;
        }

        /// <summary>A CRL issued under the name keyed <paramref name="issuerKey"/>, at <paramref name="from"/> or later.</summary>
        public bool CrlNamed(string issuerKey, long from) => _crlsByName.TryGetValue(issuerKey, out var at) && at >= from;

        /// <summary>A CRL issued under the name keyed <paramref name="issuerKey"/> whose authority key identifier is keyed
        /// <paramref name="keyIdKey"/>, at <paramref name="from"/> or later.</summary>
        public bool CrlWithKeyId(string issuerKey, string keyIdKey, long from) =>
            _crlsByKeyId.TryGetValue(issuerKey + keyIdKey, out var at) && at >= from;

        /// <summary>Whether an answer for the serial number keyed <paramref name="serialKey"/> uses
        /// <paramref name="digest"/>, at <paramref name="from"/> or later.</summary>
        public bool AnswersUnder(string serialKey, Digest digest, long from) =>
            _digests.TryGetValue(serialKey, out var latest) && latest[(int)digest] >= from;

        /// <summary>An answer whose CertID is keyed <paramref name="key"/>, at <paramref name="from"/> or later.</summary>
        public bool Answer(string key, long from) => _answers.TryGetValue(key, out var at) && at >= from;
    }

    /// <summary>The revocation data a signature may use: the /DSS's from <see cref="From"/> on, and its own (CMS archive,
    /// its /VRI entry's, already filtered). Each question is one lookup in each index (counted and charged).</summary>
    private sealed record Sources(RevocationIndex Dss, long From, RevocationIndex Own, LtvWork Work)
    {
        public bool CrlNamed(string issuerKey) => Ask() && (Dss.CrlNamed(issuerKey, From) || Own.CrlNamed(issuerKey, long.MinValue));

        public bool CrlWithKeyId(string issuerKey, string keyIdKey) =>
            Ask() && (Dss.CrlWithKeyId(issuerKey, keyIdKey, From) || Own.CrlWithKeyId(issuerKey, keyIdKey, long.MinValue));

        public bool AnswersUnder(string serialKey, Digest digest) =>
            Ask() && (Dss.AnswersUnder(serialKey, digest, From) || Own.AnswersUnder(serialKey, digest, long.MinValue));

        public bool Answer(string key) => Ask() && (Dss.Answer(key, From) || Own.Answer(key, long.MinValue));

        private bool Ask()
        {
            Work.RevocationLookups += 2;
            Work.Charge(2 * LookupWork);
            return true;
        }
    }

    /// <summary>How many certificates of a chain need revocation data (all but a self-issued root; every one when the
    /// chain stops short of one, the last one's issuer being unknown), how many have it, and whether the chain is
    /// complete: linked up to a self-issued root within <see cref="MaxChainLength"/> certificates, every other
    /// certificate in the file.</summary>
    private sealed record ChainCoverage(int Needed, int Covered, bool Complete);

    /// <summary>
    /// The chain of <paramref name="leaf"/>, linked by names and key identifiers only (no certificate signature is
    /// checked): from each certificate to its issuer among the candidates gathered from the file (<see cref="Candidates"/>),
    /// else among this computer's roots (<see cref="RootStore"/>), see <see cref="IssuerOf"/>, each certificate at most
    /// once (a loop stops the walk), until a self-issued certificate or <see cref="MaxChainLength"/> certificates; then
    /// how much of it revocation data covers.
    /// </summary>
    private static ChainCoverage Coverage(Cert leaf, CertIndex local, CertIndex dss, RootStore roots, Sources sources, LtvWork work,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var candidates = Candidates(leaf, local, dss, work);
        work.ChainBuilds++;
        work.LargestCandidateSet = Math.Max(work.LargestCandidateSet, candidates.Count);
        var chain = new List<Cert> { leaf };
        var seen = new HashSet<string>(StringComparer.Ordinal) { leaf.Hash };
        var rooted = leaf.SelfIssued;
        while (!rooted && chain.Count < MaxChainLength)
        {
            work.ChainSteps++;
            var child = chain[^1];
            if ((IssuerOf(child, candidates, seen, work) ?? IssuerOf(child, roots.Named(child.IssuerKey), seen, work)) is not { } issuer) break;
            seen.Add(issuer.Hash);
            chain.Add(issuer);
            rooted = issuer.SelfIssued;
        }
        var n = chain.Count;
        // Every certificate but the root is in the file: the issuers taken from it are, by construction; the first one
        // must be too.
        var complete = rooted && (local.Contains(leaf.Hash) || dss.Contains(leaf.Hash));
        var needed = rooted ? n - 1 : n;
        var covered = 0;
        for (var i = 0; i < needed; i++)
            if (Covered(chain[i], i + 1 < n ? chain[i + 1] : null, sources, work)) covered++;
        return new ChainCoverage(needed, covered, complete);
    }

    /// <summary>The issuer of <paramref name="child"/> among <paramref name="candidates"/>, none of
    /// <paramref name="seen"/>: named as its issuer (exact name), and, when both give a key identifier (its authority key
    /// identifier, the candidate's subject key identifier), the same one. One whose key identifier matches comes first,
    /// a self-issued one before the others (the same CA's self-signed certificate before a cross-certificate of it: the
    /// walk never backtracks); otherwise the first one named so whose key identifier is not known on either side.</summary>
    private static Cert? IssuerOf(Cert child, IEnumerable<Cert> candidates, HashSet<string> seen, LtvWork work)
    {
        Cert? named = null, keyed = null;
        foreach (var candidate in candidates)
        {
            work.Charge(LookupWork);
            if (candidate.SubjectKey != child.IssuerKey || seen.Contains(candidate.Hash)) continue;
            if (child.AuthorityKeyId is not { } authorityKeyId || candidate.KeyId is not { } keyId)
            {
                named ??= candidate;
                continue;
            }
            work.Charge(keyId.Length);
            if (!authorityKeyId.AsSpan().SequenceEqual(keyId)) continue;
            if (candidate.SelfIssued) return candidate;
            keyed ??= candidate;
        }
        return keyed ?? named;
    }

    /// <summary>The certificates the chain walk of <paramref name="leaf"/> may link to: level by level from it, the
    /// certificates named as each one's issuer (at most <see cref="MaxIssuerCandidates"/> per certificate: first those
    /// with the key identifier it names, from both indexes, then the others of that name), at most
    /// <see cref="MaxChainLength"/> levels and <see cref="MaxChainCandidates"/> certificates.</summary>
    private static List<Cert> Candidates(Cert leaf, CertIndex local, CertIndex dss, LtvWork work)
    {
        var result = new List<Cert>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var level = new List<Cert> { leaf };
        for (var depth = 0; depth < MaxChainLength && level.Count > 0; depth++)
        {
            var next = new List<Cert>();
            foreach (var cert in level)
            {
                work.Charge(LookupWork);
                if (cert.SelfIssued) continue; // a root
                string? keyIdKey = null;
                if (cert.AuthorityKeyId is { } authorityKeyId)
                {
                    work.Charge(authorityKeyId.Length);
                    keyIdKey = Key(authorityKeyId);
                }
                var taken = 0;
                var named = local.WithKeyId(cert.IssuerKey, keyIdKey).Concat(dss.WithKeyId(cert.IssuerKey, keyIdKey))
                    .Concat(local.Named(cert.IssuerKey)).Concat(dss.Named(cert.IssuerKey));
                foreach (var entry in named)
                {
                    if (taken == MaxIssuerCandidates || result.Count == MaxChainCandidates) break;
                    work.Charge(LookupWork);
                    if (!seen.Add(entry.Hash)) continue;
                    taken++;
                    result.Add(entry);
                    next.Add(entry);
                }
            }
            level = next;
        }
        return result;
    }

    /// <summary>
    /// Whether revocation data is about <paramref name="cert"/>, looked up by key (a fixed number of lookups):
    /// <list type="bullet">
    /// <item>a CRL issued under its issuer name, whose authority key identifier is the subject key identifier of
    /// <paramref name="issuer"/> (both must be present; with the issuer unknown, the name alone, the chain being
    /// incomplete anyway);</item>
    /// <item>or an OCSP answer for its serial number whose issuer name and key hashes are <paramref name="issuer"/>'s
    /// (RFC 6960 CertID, under each digest answers for that serial number use; none without the issuer).</item>
    /// </list>
    /// Signatures and dates not checked.
    /// </summary>
    private static bool Covered(Cert cert, Cert? issuer, Sources sources, LtvWork work)
    {
        if (issuer is null) return sources.CrlNamed(cert.IssuerKey);
        if (issuer.KeyId is { } issuerKeyId)
        {
            work.Charge(issuerKeyId.Length);
            if (sources.CrlWithKeyId(cert.IssuerKey, Key(issuerKeyId))) return true;
        }
        work.Charge(cert.Serial.Length);
        var serialKey = Key(cert.Serial.Span);
        foreach (var digest in Enum.GetValues<Digest>())
        {
            if (!sources.AnswersUnder(serialKey, digest)) continue;
            work.Charge((long)cert.Issuer.Length + issuer.PublicKey.Length);
            if (sources.Answer(AnswerKey(digest, serialKey, HashWith(digest, cert.Issuer.Span), HashWith(digest, issuer.PublicKey.Span)))) return true;
        }
        return false;
    }

    /// <summary>Where the signed bytes of each intact document time-stamp (/SubFilter /ETSI.RFC3161) end: its byte
    /// ranges start at 0, Check tied its gap to its dictionary, and its RFC 3161 token verifies over those ranges
    /// (message imprint and token signature; the time-stamp authority's trust, and revocation data for its chain, are not
    /// checked). At most <see cref="MaxDocumentTimeStamps"/> are checked; one that cannot be read does not count; one
    /// that does not fit the budget ends the pass. Its /Contents is charged to the budget; the hash over its ranges is not
    /// (the same hash Check computes for it), and is computed only once the token's own signature verifies.</summary>
    private static List<long> DocumentTimeStamps(byte[] pdf, List<SignatureInfo> signatures, List<PdfDictionary> dictionaries, LtvWork work,
        CancellationToken ct)
    {
        var ends = new List<long>();
        var seen = new HashSet<int>();
        for (var i = 0; i < signatures.Count && seen.Count < MaxDocumentTimeStamps; i++)
        {
            var s = signatures[i];
            if (s.SubFilter != "ETSI.RFC3161" || !s.IntegrityChecked || s.SignedUpTo is not { } end || !seen.Add(s.DictionaryId)) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                if (DocumentTimeStampHolds(pdf, dictionaries[i], work)) ends.Add(end);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or LtvBudgetExceeded))
            {
                Trace.TraceWarning($"Hisui.Pdf: a document time-stamp cannot be read: {ex.Message}");
            }
        }
        return ends;
    }

    private static bool DocumentTimeStampHolds(byte[] pdf, PdfDictionary dictionary, LtvWork work)
    {
        if (ByteRange(dictionary) is not { } r || r[0] != 0 || r.Any(v => v < 0 || v > pdf.Length) || r[0] + r[1] > pdf.Length ||
            r[2] < r[0] + r[1] + 2 || r[2] + r[3] > pdf.Length)
            return false;
        long held = 0;
        try
        {
            var (_, der) = ReadContents(pdf, r, work, ref held);
            // Its certificates, signers and attribute values counted before .NET loads them: one signer, one signature to
            // verify.
            if (ReadCms(der, work, strict: true).Signers != 1) return false;
            work.Charge(der.Length); // the token decoded
            if (!Rfc3161TimestampToken.TryDecode(der, out var token, out _)) return false;
            var algorithm = token.TokenInfo.HashAlgorithmId;
            HashAlgorithmName? name = algorithm.Value switch
            {
                "1.3.14.3.2.26" => HashAlgorithmName.SHA1,
                "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
                "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
                "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
                _ => null,
            };
            if (name is not { } hashName) return false;
            // The token signer's own signature first (one public-key operation over its signed attributes; its
            // counter-signers, if any, are not checked): a token that does not verify is no time-stamp, and the file is
            // not hashed for it.
            try { token.AsSignedCms().SignerInfos[0].CheckSignature(verifySignatureOnly: true); }
            catch (CryptographicException) { return false; }
            work.DocumentTimeStampHashes++;
            using var hash = IncrementalHash.CreateHash(hashName);
            hash.AppendData(pdf, (int)r[0], (int)r[1]);
            hash.AppendData(pdf, (int)r[2], (int)r[3]);
            var holds = token.VerifySignatureForHash(hash.GetHashAndReset(), algorithm, out var tsa);
            tsa?.Dispose();
            return holds;
        }
        finally
        {
            work.Release(held);
        }
    }

    /// <summary>Reads an OBJECT IDENTIFIER: its dotted form, or null when it is longer than <see cref="MaxOidBytes"/>
    /// (skipped undecoded: none compared here is that long).</summary>
    internal static string? ReadOid(AsnReader reader)
    {
        if (!reader.PeekTag().HasSameClassAndValue(Asn1Tag.ObjectIdentifier)) throw new AsnContentException("Not an object identifier.");
        var encoded = reader.ReadEncodedValue();
        return encoded.Length <= MaxOidBytes ? new AsnReader(encoded, reader.RuleSet).ReadObjectIdentifier() : null;
    }
}
