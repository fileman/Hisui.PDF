using System.Formats.Asn1;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

internal sealed partial class PdfSignatureService
{
    /// <summary>
    /// The latest catalog's document security store (/DSS, ETSI EN 319 142-1): its certificates and those of every /VRI
    /// entry (any revision: a certificate is not time-bound material), indexed in <see cref="Certificates"/> up front so
    /// that no signature's result depends on another's, and its OCSP responses and CRLs indexed in
    /// <see cref="Revocations"/> with the file position of each stream (a stream never sits in an object stream, so it
    /// always has one). Each stream is decoded once, through the bounded content decoder; a /DSS, array or entry of the
    /// wrong type (any /VRI entry included), a stream that cannot be decoded within the limits, or data that does not
    /// read as a certificate, an OCSP response or a CRL throws (the caller reports NotChecked). No /DSS: empty. Every
    /// byte decoded and walked, and every entry kept, is charged to the budget.
    /// </summary>
    private sealed class Dss : IDisposable
    {
        private readonly PdfObjectEditService.ContentDecoder _decoder;
        private readonly LtvWork _work;
        private readonly CancellationToken _ct;
        private readonly PdfDictionary? _vri;
        private readonly Dictionary<PdfDictionary, object> _read = new(ReferenceEqualityComparer.Instance);
        private int _entries;
        private int _answers;
        private long _held;

        public CertIndex Certificates { get; }

        public RevocationIndex Revocations { get; } = new();

        public Dss(PdfDictionary catalog, LtvWork work, CancellationToken ct)
        {
            _ct = ct;
            _work = work;
            Certificates = new CertIndex(work);
            _decoder = new PdfObjectEditService.ContentDecoder(MaxDssBytes, MaxDssStreamBytes, ct);
            try
            {
                var item = Resolve(catalog.Elements["/DSS"]);
                if (item is null or PdfNull or PdfNullObject) return;
                if (item is not PdfDictionary dss) throw new InvalidDataException("/DSS is not a dictionary.");
                ReadCertificates(dss.Elements["/Certs"]);
                foreach (var (position, revocation) in ReadRevocations(dss, "/OCSPs", "/CRLs")) Revocations.Add(position, revocation);
                var vri = Resolve(dss.Elements["/VRI"]);
                if (vri is null or PdfNull or PdfNullObject) return;
                _vri = vri as PdfDictionary ?? throw new InvalidDataException("/VRI is not a dictionary.");
                foreach (var key in _vri.Elements.Keys)
                {
                    ct.ThrowIfCancellationRequested();
                    if (++_entries > MaxDssEntries) throw new InvalidDataException("Too many validation data entries.");
                    ReadCertificates(VriEntry(Resolve(_vri.Elements[key]))?.Elements["/Cert"]);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Certificates.Dispose();
            _work.Release(_held);
            _held = 0;
        }

        /// <summary>Charges one cached stream, CRL or OCSP answer (<see cref="EntryMemory"/>), held until the store is
        /// disposed (an archive's, parsed for one signature, too: conservative).</summary>
        private void HoldEntry()
        {
            _held += EntryMemory;
            _work.Hold(EntryMemory);
        }

        private static PdfDictionary? VriEntry(PdfItem? entry) =>
            entry is null or PdfNull or PdfNullObject ? null
            : entry as PdfDictionary ?? throw new InvalidDataException("A /VRI entry is not a dictionary.");

        /// <summary>The revocation data the /VRI entry under the first of <paramref name="keys"/> present lists (no
        /// entry: none), with each stream's position; its certificates were indexed up front.</summary>
        public List<(long Position, Revocation Data)> Vri(string[] keys)
        {
            if (_vri is null) return [];
            foreach (var key in keys)
                if (VriEntry(Resolve(_vri.Elements["/" + key])) is { } entry)
                    return ReadRevocations(entry, "/OCSP", "/CRL");
            return [];
        }

        /// <summary>Indexes the certificates <paramref name="certs"/> lists (<see cref="ReadCertificate"/>: one larger than
        /// <see cref="MaxCertificateBytes"/> is left out before it is walked, counted as oversized).</summary>
        private void ReadCertificates(PdfItem? certs)
        {
            foreach (var (_, stream) in Streams(certs))
            {
                if (_read.ContainsKey(stream)) continue;
                HoldEntry();
                var cert = ReadCertificate(Decode(stream), _work);
                _read[stream] = cert is not null && Certificates.Add(cert) ? cert : stream;
            }
        }

        private List<(long Position, Revocation Data)> ReadRevocations(PdfDictionary from, string ocsps, string crls)
        {
            var revocations = new List<(long, Revocation)>();
            foreach (var (position, stream) in Streams(from.Elements[ocsps]))
                revocations.Add((position, (Revocation)Decoded(stream, Ocsp)));
            foreach (var (position, stream) in Streams(from.Elements[crls]))
                revocations.Add((position, (Revocation)Decoded(stream, Crl)));
            return revocations;
        }

        /// <summary>The streams an array lists, each with its file position (-1 when it has none); no array: none.</summary>
        private List<(long Position, PdfDictionary Stream)> Streams(PdfItem? item)
        {
            var result = new List<(long, PdfDictionary)>();
            var resolved = Resolve(item);
            if (resolved is null or PdfNull or PdfNullObject) return result;
            if (resolved is not PdfArray array) throw new InvalidDataException("A validation data entry is not an array.");
            foreach (var entry in array.Elements)
            {
                _ct.ThrowIfCancellationRequested();
                if (++_entries > MaxDssEntries) throw new InvalidDataException("Too many validation data entries.");
                if (entry is not PdfReference { Value: PdfDictionary { Stream: not null } stream } reference)
                    throw new InvalidDataException("A validation data entry is not a stream.");
                result.Add((reference.Position, stream));
            }
            return result;
        }

        private byte[] Decode(PdfDictionary stream)
        {
            var bytes = _decoder.TryDecode(stream) ?? throw new InvalidDataException("A validation data stream cannot be decoded within the limits.");
            _work.Charge(bytes.Length);
            return bytes;
        }

        private object Decoded(PdfDictionary stream, Func<ReadOnlyMemory<byte>, object> parse)
        {
            if (_read.TryGetValue(stream, out var done)) return done;
            HoldEntry();
            return _read[stream] = parse(Decode(stream));
        }

        /// <summary>The CRLs and OCSP responses of an adbe-revocationInfoArchival value: SEQUENCE { crl [0] EXPLICIT
        /// SEQUENCE OF CertificateList OPTIONAL, ocsp [1] EXPLICIT SEQUENCE OF OCSPResponse OPTIONAL, otherRevInfo [2]
        /// (skipped) }. Entries count against <see cref="MaxDssEntries"/>.</summary>
        public List<Revocation> Archival(ReadOnlyMemory<byte> value)
        {
            _work.Charge(value.Length); // walked
            var result = new List<Revocation>();
            var outer = new AsnReader(value, AsnEncodingRules.BER);
            var archival = outer.ReadSequence();
            if (outer.HasData) throw new AsnContentException("Data after the revocation archival value.");
            while (archival.HasData)
            {
                var tag = archival.PeekTag();
                if (tag.TagClass != TagClass.ContextSpecific) throw new AsnContentException("Unexpected revocation archival entry.");
                var wrapper = archival.ReadSequence(tag);
                if (tag.TagValue is not (0 or 1)) continue;
                var list = wrapper.ReadSequence();
                while (list.HasData)
                {
                    _ct.ThrowIfCancellationRequested();
                    if (++_entries > MaxDssEntries) throw new InvalidDataException("Too many revocation entries.");
                    var item = list.ReadEncodedValue();
                    result.Add(tag.TagValue == 0 ? Crl(item) : Ocsp(item));
                }
            }
            return result;
        }

        /// <summary>The key of a CRL's issuer name and the key of the key identifier of its authority key identifier
        /// extension: CertificateList { tbsCertList { version OPTIONAL, signature, issuer, thisUpdate, nextUpdate
        /// OPTIONAL, revokedCertificates OPTIONAL, crlExtensions [0] EXPLICIT OPTIONAL }, … }.</summary>
        private Revocation Crl(ReadOnlyMemory<byte> bytes)
        {
            _work.Charge(2L * bytes.Length); // walked, extension values copied out, the issuer name hashed
            HoldEntry();
            var reader = new AsnReader(bytes, AsnEncodingRules.BER);
            var list = reader.ReadSequence();
            if (reader.HasData) throw new AsnContentException("Data after the revocation data.");
            var tbs = list.ReadSequence();
            if (tbs.PeekTag().HasSameClassAndValue(Asn1Tag.Integer)) tbs.ReadIntegerBytes();
            tbs.ReadSequence(); // signature algorithm
            if (!tbs.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence)) throw new AsnContentException("A CRL issuer is not a name.");
            var issuer = Key(tbs.ReadEncodedValue().Span);
            tbs.ReadEncodedValue(); // thisUpdate
            byte[]? keyId = null;
            var extensionsTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
            while (tbs.HasData)
            {
                if (!tbs.PeekTag().HasSameClassAndValue(extensionsTag))
                {
                    tbs.ReadEncodedValue(); // nextUpdate, revokedCertificates
                    continue;
                }
                var extensions = tbs.ReadSequence(extensionsTag).ReadSequence();
                while (extensions.HasData)
                {
                    var extension = extensions.ReadSequence();
                    var oid = ReadOid(extension);
                    if (extension.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean)) extension.ReadBoolean();
                    var value = extension.ReadOctetString();
                    if (oid != AuthorityKeyIdOid) continue;
                    var aki = new AsnReader(value, AsnEncodingRules.BER).ReadSequence();
                    var keyIdTag = new Asn1Tag(TagClass.ContextSpecific, 0);
                    if (aki.HasData && aki.PeekTag().HasSameClassAndValue(keyIdTag)) keyId = aki.ReadOctetString(keyIdTag);
                }
            }
            return new Revocation(issuer, keyId is { Length: <= MaxKeyIdBytes } ? Key(keyId) : null, []);
        }

        /// <summary>The CertIDs a successful basic OCSP response (RFC 6960) answers good or revoked for, under one of the
        /// four digests with hashes of its length (others dropped: they can match nothing); none for another status or
        /// response type. Answers count against <see cref="MaxOcspAnswers"/>; each one kept is fixed-size.</summary>
        private Revocation Ocsp(ReadOnlyMemory<byte> bytes)
        {
            _work.Charge(2L * bytes.Length); // walked, the basic response copied out
            HoldEntry();
            var reader = new AsnReader(bytes, AsnEncodingRules.BER);
            var response = reader.ReadSequence();
            if (reader.HasData) throw new AsnContentException("Data after the revocation data.");
            var answers = new List<OcspAnswer>();
            if (response.ReadEnumeratedBytes().Span is not [0] || !response.HasData) return new Revocation(null, null, answers); // not successful
            var responseBytes = response.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0)).ReadSequence();
            if (ReadOid(responseBytes) != OcspBasicOid) return new Revocation(null, null, answers);
            var basic = new AsnReader(responseBytes.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
            var data = basic.ReadSequence();
            if (data.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))) data.ReadEncodedValue(); // version
            data.ReadEncodedValue(); // responderID
            data.ReadEncodedValue(); // producedAt
            var responses = data.ReadSequence();
            while (responses.HasData)
            {
                _ct.ThrowIfCancellationRequested();
                if (++_answers > MaxOcspAnswers) throw new InvalidDataException("Too many OCSP answers.");
                var single = responses.ReadSequence();
                var id = single.ReadSequence();
                var digest = DigestOf(ReadOid(id.ReadSequence())); // the algorithm's parameters are not read
                var nameHash = id.ReadOctetString();
                var keyHash = id.ReadOctetString();
                var serial = id.ReadIntegerBytes();
                var status = single.PeekTag();
                // good [0] or revoked [1]: an answer about this certificate; unknown [2] is none. Under another digest, or
                // with hashes of another length, it can match nothing and is not kept.
                if (status.TagClass != TagClass.ContextSpecific || status.TagValue is not (0 or 1) ||
                    digest is not { } d || nameHash.Length != LengthOf(d) || keyHash.Length != LengthOf(d))
                    continue;
                HoldEntry();
                _work.OcspAnswers++;
                var serialKey = Key(serial.Span);
                answers.Add(new OcspAnswer(d, serialKey, AnswerKey(d, serialKey, nameHash, keyHash)));
            }
            return new Revocation(null, null, answers);
        }
    }
}
