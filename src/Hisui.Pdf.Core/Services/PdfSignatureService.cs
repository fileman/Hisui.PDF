using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// PAdES signatures (ETSI.CAdES.detached, SHA-256, ESS signing-certificate-v2, optional RFC 3161 time-stamp) on top of
/// an incremental update written by hand, plus verification of the signatures a document carries.
/// Signing appends an incremental update, so the signatures already in the file stay valid. A certification (DocMDP)
/// is written in the same update as its signature; see PdfSignatureService.Certification.cs.
/// Long-term validation: the material a file embeds is reported (PdfSignatureService.Ltv.cs, offline); signing embeds none.
/// </summary>
internal sealed partial class PdfSignatureService : IPdfSignatureService
{
    private const string ByteRangePlaceholder = "0 0000000000 0000000000 0000000000";

    private readonly HttpClient _http;

    public PdfSignatureService(HttpClient http) => _http = http;

    public Task<byte[]> SignAsync(byte[] pdf, SignRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Certificate.HasPrivateKey) throw new ArgumentException("The certificate has no private key.", nameof(request));
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();

        return Task.Run(async () =>
        {
            try { return await SignIncrementalAsync(pdf, request, ct); }
            catch (InvalidDataException)
            {
                // Damaged cross-reference data: let PDFsharp rebuild the file, then append to that. Never for a
                // certification, nor when the rebuild would break signatures the file already carries.
                if (request.Certify is not null) throw Refused(SigningRefusal.UnsupportedFile);
                using var input = new MemoryStream(pdf, writable: false);
                using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
                if (MaySignatures(pdf, doc.Internals.Catalog, ct)) throw Refused(SigningRefusal.UnsupportedFile);
                using var output = new MemoryStream();
                doc.Save(output);
                return await SignIncrementalAsync(output.ToArray(), request, ct);
            }
        }, ct);
    }

    public Task<IReadOnlyList<string>> ListEmptySignatureFieldsAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            return EmptySignatureFields(doc.Internals.Catalog, ct).Select(f => f.Name).Distinct().ToList();
        }, ct);
    }

    /// <summary>
    /// The empty signature fields the app may sign into, with the widget that gets the appearance (null: none). A field
    /// signable on its own route (see <see cref="SignatureFields"/>) is still left out when
    /// another route gives it or one of its kids a value (a node shared with a signed field: signing it would overwrite
    /// that signer's appearance), or a kid's /Parent names another field. Nothing is offered when the walk was cut off:
    /// a route it did not reach could be such a one. (A kid reached only through a /Parent chain, not through /Fields,
    /// is not seen by the walk: the /Parent check covers it.)
    /// </summary>
    private static List<(string Name, PdfDictionary Field, PdfDictionary? Widget)> EmptySignatureFields(PdfDictionary catalog, CancellationToken ct)
    {
        if (catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields") is not { } fields) return [];
        var walk = new PdfTreeWalk.RouteWalk("signature field");
        var valued = PdfTreeWalk.NewVisited();
        var candidates = SignatureFields(fields, "", walk, ct, valuedNodes: valued).Where(f => f.Signable).ToList();
        if (walk.Exhausted) return [];
        var result = new List<(string Name, PdfDictionary Field, PdfDictionary? Widget)>();
        foreach (var (name, field, _) in candidates)
        {
            var kids = field.Elements.GetArray("/Kids")?.Elements.Select(Resolve).OfType<PdfDictionary>().ToList() ?? [];
            if (valued.Contains(field) || kids.Any(valued.Contains) || !kids.All(k => k.Elements["/Parent"] is null || ReferenceEquals(Resolve(k.Elements["/Parent"]), field)))
                continue;
            result.Add((name, field, field.Elements.GetName("/Subtype") == "/Widget" ? field : kids.FirstOrDefault()));
        }
        return result;
    }

    private async Task<byte[]> SignIncrementalAsync(byte[] pdf, SignRequest request, CancellationToken ct)
    {
        PdfIncrementalUpdate update;
        try { update = new PdfIncrementalUpdate(pdf); }
        catch (NotSupportedException) { throw Refused(SigningRefusal.UnsupportedFile); } // encrypted
        // Two readers: PDFsharp flattens the page tree as soon as Pages is touched, which rewrites /Parent and /Kids.
        // The objects written back come from `raw`, whose page tree is walked by hand; `geo` only measures pages.
        using var geoStream = new MemoryStream(pdf, writable: false);
        using var geo = PdfReader.Open(geoStream, PdfDocumentOpenMode.Import);
        using var rawStream = new MemoryStream(pdf, writable: false);
        using var raw = PdfReader.Open(rawStream, PdfDocumentOpenMode.Import);
        var catalog = raw.Internals.Catalog;
        // New objects get numbers above every object read, whatever the last trailer's /Size says.
        update.ReserveAbove(raw.Internals.GetAllObjects().Select(o => o.Reference?.ObjectNumber ?? 0).DefaultIfEmpty(0).Max());
        var refusal = Refusal(pdf, catalog, request.Certify is not null, ct);
        // A certification declaration the app cannot confirm is removed in this revision, only when the caller asked.
        var removeDeclaration = refusal == SigningRefusal.CertificationNotVerifiable && request.RemoveUnconfirmedCertification;
        if (refusal is { } refused && !removeDeclaration) throw Refused(refused);
        var pages = PageTree(catalog).ToList();
        var signer = request.Certificate.GetNameInfo(X509NameType.SimpleName, false);

        PdfDictionary? field = null, widget = null;
        PdfDictionary page;
        PdfRectangle rect;
        if (request.FieldName is { } fieldName)
        {
            if (EmptySignatureFields(catalog, ct).Where(f => f.Name == fieldName).Select(f => (f.Field, f.Widget)).FirstOrDefault() is not ({ } named, var kid))
                throw new ArgumentException($"No empty signature field named {fieldName}.", nameof(request));
            field = named;
            widget = kid ?? throw new ArgumentException("The signature field has no widget.", nameof(request));
            page = PageOf(widget, pages) ?? throw new ArgumentException("The signature field is not on a page.", nameof(request));
            rect = widget.Elements.GetRectangle("/Rect");
        }
        else
        {
            page = pages[request.PageIndex];
            rect = new PdfRectangle();
            if (request.Rect is { } r)
            {
                // The rectangle is measured on PDFsharp's page list: it must be the same page object (a malformed tree
                // could list pages differently), or the stamp would land on another page.
                var measured = geo.Pages[request.PageIndex];
                if (measured.Reference?.ObjectID != page.Reference?.ObjectID)
                    throw new ArgumentException("The page tree is malformed: the page to sign cannot be located.", nameof(request));
                rect = PageGeometry.ToRaw(measured, r);
            }
        }

        var visible = rect.Width > 0 && rect.Height > 0;
        var appearance = WriteAppearance(update, Math.Abs(rect.Width), Math.Abs(rect.Height),
            visible ? new Appearance(signer, request.Reason, request.Location, request.Image) : null);

        // Signature dictionary with room for the CMS; /ByteRange and /Contents are filled in once the file is complete.
        var size = request.TimestampServer is null ? 16_384 : 28_672;
        var sigNum = update.Allocate();
        var now = DateTimeOffset.Now;
        var date = $"D:{now:yyyyMMddHHmmss}{(now.Offset < TimeSpan.Zero ? '-' : '+')}{now.Offset:hh}'{now.Offset:mm}'";
        var sig = new StringBuilder("<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /ByteRange [")
            .Append(ByteRangePlaceholder).Append("] /Contents <").Append('0', size * 2).Append("> /M ")
            .Append(PdfIncrementalUpdate.Str(date))
            .Append(" /Name ").Append(PdfIncrementalUpdate.Str(signer));
        if (request.Reason is { Length: > 0 } reason) sig.Append(" /Reason ").Append(PdfIncrementalUpdate.Str(reason));
        if (request.Location is { Length: > 0 } location) sig.Append(" /Location ").Append(PdfIncrementalUpdate.Str(location));
        if (request.ContactInfo is { Length: > 0 } contact) sig.Append(" /ContactInfo ").Append(PdfIncrementalUpdate.Str(contact));
        if (request.Certify is { } level) sig.Append(" /Reference [").Append(DocMdpReference(level)).Append(']');
        sig.Append(" /Prop_Build << /App << /Name /HisuiPDF >> >> >>");
        var sigText = sig.ToString();
        var sigAt = update.WriteObject(sigNum, 0, sigText);
        var byteRangeAt = sigAt + sigText.IndexOf(ByteRangePlaceholder, StringComparison.Ordinal);
        var contentsAt = sigAt + sigText.IndexOf("/Contents <", StringComparison.Ordinal) + "/Contents ".Length;

        var form = catalog.Elements["/AcroForm"] is PdfReference formRef ? (PdfDictionary)formRef.Value : catalog.Elements["/AcroForm"] as PdfDictionary;
        if (form is null) catalog.Elements["/AcroForm"] = form = new PdfDictionary();
        form.Elements.SetInteger("/SigFlags", 3); // signatures exist, append only
        if (field is null)
        {
            // New field merged with its widget; printable (/F 4), as PDF/A requires.
            var fieldNum = update.Allocate();
            var name = UniqueFieldName(form);
            update.WriteObject(fieldNum, 0,
                $"<< /Type /Annot /Subtype /Widget /FT /Sig /T {PdfIncrementalUpdate.Str(name)} /F 4 " +
                $"/Rect {PdfIncrementalUpdate.Serialize(rect, PdfIncrementalUpdate.Identity)} /P {PdfIncrementalUpdate.Identity(page.Reference!)} " +
                $"/V {sigNum} 0 R /AP << /N {appearance} 0 R >> >>");
            var fieldRef = new PdfLiteral($"{fieldNum} 0 R");
            if (page.Elements["/Annots"] is PdfReference { Value: PdfArray sharedAnnots })
            {
                sharedAnnots.Elements.Add(fieldRef);
                update.Rewrite(sharedAnnots);
            }
            else
            {
                if (page.Elements["/Annots"] is not PdfArray annots) page.Elements["/Annots"] = annots = new PdfArray();
                annots.Elements.Add(fieldRef);
                update.Rewrite(page);
            }
            if (form.Elements["/Fields"] is PdfReference { Value: PdfArray sharedFields })
            {
                sharedFields.Elements.Add(fieldRef);
                update.Rewrite(sharedFields);
            }
            else
            {
                if (form.Elements["/Fields"] is not PdfArray list) form.Elements["/Fields"] = list = new PdfArray();
                list.Elements.Add(fieldRef);
            }
        }
        else
        {
            field.Elements["/V"] = new PdfLiteral($"{sigNum} 0 R");
            widget!.Elements["/AP"] = new PdfLiteral($"<< /N {appearance} 0 R >>");
            if (!widget.Elements.ContainsKey("/F")) widget.Elements.SetInteger("/F", 4);
            update.Rewrite(field);
            if (!ReferenceEquals(widget, field)) update.Rewrite(widget);
        }
        var rewriteCatalog = form.Reference is null;
        if (form.Reference is not null) update.Rewrite(form);
        if (request.Certify is not null)
        {
            // The catalog's permissions name the certification (existing entries kept; Refusal ruled out a /DocMDP).
            var docMdp = new PdfLiteral($"{sigNum} 0 R");
            if (catalog.Elements["/Perms"] is PdfReference { Value: PdfDictionary sharedPerms })
            {
                sharedPerms.Elements["/DocMDP"] = docMdp;
                update.Rewrite(sharedPerms);
            }
            else
            {
                if (catalog.Elements["/Perms"] is not PdfDictionary perms) catalog.Elements["/Perms"] = perms = new PdfDictionary();
                perms.Elements["/DocMDP"] = docMdp;
                rewriteCatalog = true;
            }
        }
        else if (catalog.Elements.ContainsKey("/Perms"))
        {
            // The signing revision's catalog is the one judged here, written back whole: a reader that would parse the
            // original differently (a /Perms key listed twice) reads what was checked. Without /DocMDP when removed.
            if (removeDeclaration) RemoveCertificationDeclaration(update, catalog);
            rewriteCatalog = true;
        }
        if (rewriteCatalog) update.Rewrite(catalog);

        // Sign everything but the /Contents hex string.
        var bytes = update.Finish();
        var a = (int)contentsAt;
        var b = a + size * 2 + 2;
        Encoding.ASCII.GetBytes($"0 {a:D10} {b:D10} {bytes.Length - b:D10}").CopyTo(bytes, byteRangeAt);
        var signed = new byte[a + bytes.Length - b];
        Array.Copy(bytes, 0, signed, 0, a);
        Array.Copy(bytes, b, signed, a, bytes.Length - b);
        var cms = await CreateCmsAsync(signed, request.Certificate, request.TimestampServer, ct);
        if (cms.Length > size) throw new InvalidOperationException("The signature does not fit the space reserved for it.");
        Encoding.ASCII.GetBytes(Convert.ToHexString(cms)).CopyTo(bytes, a + 1);
        return bytes;
    }

    /// <summary>Leaf pages in document order, read without letting PDFsharp restructure the tree. A page or a /Pages node
    /// listed twice comes out (with its pages) twice, as in PDFsharp's page list, which the request's page index counts;
    /// a /Kids loop stops where it closes and the walk is bounded (see <see cref="PdfTreeWalk.RouteWalk"/>).</summary>
    private static IEnumerable<PdfDictionary> PageTree(PdfDictionary catalog) =>
        Resolve(catalog.Elements["/Pages"]) is PdfDictionary root ? PageTree(root, new PdfTreeWalk.RouteWalk("page tree", MaxPageTreeVisits)) : [];

    // Real documents can have hundreds of thousands of pages: a larger budget than for field trees.
    private const int MaxPageTreeVisits = 5_000_000;

    private static IEnumerable<PdfDictionary> PageTree(PdfDictionary node, PdfTreeWalk.RouteWalk walk)
    {
        if (!walk.Visit()) yield break;
        if (node.Elements.GetName("/Type") == "/Page" || Resolve(node.Elements["/Kids"]) is not PdfArray kids)
        {
            yield return node;
            yield break;
        }
        if (!walk.Enter(node)) yield break;
        try
        {
            foreach (var kid in kids.Elements.Select(Resolve).OfType<PdfDictionary>())
                foreach (var page in PageTree(kid, walk)) yield return page;
        }
        finally { walk.Leave(node); }
    }

    private static PdfDictionary? PageOf(PdfDictionary widget, List<PdfDictionary> pages)
    {
        if (widget.Elements["/P"] is PdfReference p && pages.FirstOrDefault(x => x.Reference?.ObjectNumber == p.ObjectNumber) is { } byP) return byP;
        var id = widget.Reference?.ObjectNumber;
        return pages.FirstOrDefault(pg => Resolve(pg.Elements["/Annots"]) is PdfArray annots &&
            annots.Elements.Any(e => e is PdfReference r ? r.ObjectNumber == id : ReferenceEquals(e, widget)));
    }

    private static string UniqueFieldName(PdfDictionary form)
    {
        var taken = (Resolve(form.Elements["/Fields"]) as PdfArray)?.Elements.Select(Resolve).OfType<PdfDictionary>()
            .Select(f => f.Elements.GetString("/T")).ToHashSet() ?? [];
        for (var n = 1; ; n++)
            if (!taken.Contains($"Firma{n}")) return $"Firma{n}";
    }

    /// <summary>
    /// Writes the signature's appearance (a form XObject) and returns its object number. PDFsharp draws it on a scratch
    /// page; the page's content becomes the form's stream and its resources (fonts, images) are copied over.
    /// ponytail: drawn upright in raw page space, so on a rotated page it looks rotated (no /MK /R handling).
    /// </summary>
    private static int WriteAppearance(PdfIncrementalUpdate update, double width, double height, Appearance? look)
    {
        var num = update.Allocate();
        if (look is null || width <= 0 || height <= 0)
        {
            update.WriteObject(num, 0, "<< /Type /XObject /Subtype /Form /BBox [0 0 0 0] /Length 0 >>", []);
            return num;
        }
        using var scratchOut = new MemoryStream();
        using (var scratch = new PdfDocument())
        {
            var p = scratch.AddPage();
            p.Width = XUnit.FromPoint(width);
            p.Height = XUnit.FromPoint(height);
            using (var gfx = XGraphics.FromPdfPage(p)) look.DrawAppearance(gfx, new XRect(0, 0, width, height));
            scratch.Save(scratchOut);
        }
        scratchOut.Position = 0;
        using var doc = PdfReader.Open(scratchOut, PdfDocumentOpenMode.Import);
        var page = doc.Pages[0];
        var content = new MemoryStream();
        foreach (var part in page.Contents.Elements.Select(Resolve).OfType<PdfDictionary>())
        {
            content.Write(part.Stream.UnfilteredValue);
            content.WriteByte((byte)'\n');
        }

        // Objects of the scratch document get fresh numbers in the update, each written once.
        var numbers = new Dictionary<int, int>();
        var pending = new Queue<(int Num, PdfObject Obj)>();
        string Map(PdfReference r)
        {
            if (!numbers.TryGetValue(r.ObjectNumber, out var n))
            {
                numbers[r.ObjectNumber] = n = update.Allocate();
                pending.Enqueue((n, r.Value));
            }
            return $"{n} 0 R";
        }
        var resources = PdfIncrementalUpdate.Serialize(page.Elements["/Resources"], Map);
        update.WriteObject(num, 0,
            $"<< /Type /XObject /Subtype /Form /BBox [0 0 {PdfIncrementalUpdate.Num(width)} {PdfIncrementalUpdate.Num(height)}] /Resources {resources} /Length {content.Length} >>",
            content.ToArray());
        while (pending.TryDequeue(out var item))
        {
            var (body, stream) = PdfIncrementalUpdate.Serialize(item.Obj, Map);
            update.WriteObject(item.Num, 0, body, stream);
        }
        return num;
    }

    // ── signer ───────────────────────────────────────────────────────────────

    /// <summary>Detached CAdES over the signed bytes: SHA-256, ESS signing-certificate-v2, optional RFC 3161 time-stamp.</summary>
    private async Task<byte[]> CreateCmsAsync(byte[] data, X509Certificate2 cert, Uri? tsa, CancellationToken ct)
    {
        var cms = new SignedCms(new ContentInfo(data), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
            IncludeOption = X509IncludeOption.WholeChain,
        };
        // PAdES baseline: ESS signing-certificate-v2, and no CMS signing-time (the time is /M or the time-stamp).
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.47", SigningCertificateV2(cert)));
        cms.ComputeSignature(signer, silent: false); // smart cards may prompt for the PIN here

        if (tsa is not null)
        {
            var si = cms.SignerInfos[0];
            var request = Rfc3161TimestampRequest.CreateFromSignerInfo(si, HashAlgorithmName.SHA256, requestSignerCertificates: true,
                nonce: RandomNumberGenerator.GetBytes(8));
            using var content = new ByteArrayContent(request.Encode());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/timestamp-query");
            using var response = await _http.PostAsync(tsa, content, ct);
            response.EnsureSuccessStatusCode();
            var token = request.ProcessResponse(await response.Content.ReadAsByteArrayAsync(ct), out _);
            si.AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", token.AsSignedCms().Encode()));
        }
        return cms.Encode();
    }

    /// <summary>DER of SigningCertificateV2 { certs: SEQUENCE OF ESSCertIDv2 { certHash (SHA-256 default, so no algorithm) } }.</summary>
    private static byte[] SigningCertificateV2(X509Certificate2 c)
    {
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (w.PushSequence())
        using (w.PushSequence())
        using (w.PushSequence())
            w.WriteOctetString(SHA256.HashData(c.RawData));
        return w.Encode();
    }

    /// <summary>Visible signature: optional image on the left, signer / date / reason / location on the right.</summary>
    private sealed class Appearance(string signer, string? reason, string? location, byte[]? image) : IAnnotationAppearanceHandler
    {
        public void DrawAppearance(XGraphics gfx, XRect rect)
        {
            // PDFsharp passes the widget's page rectangle, but the graphics draw into the appearance's own box.
            rect = new XRect(0, 0, rect.Width, rect.Height);
            var text = rect;
            if (image is { Length: > 0 })
            {
                using var ms = new MemoryStream(image);
                using var img = XImage.FromStream(ms);
                var w = rect.Width * 0.45;
                var scale = Math.Min(w / img.PointWidth, rect.Height / img.PointHeight);
                var (iw, ih) = (img.PointWidth * scale, img.PointHeight * scale);
                gfx.DrawImage(img, rect.X + (w - iw) / 2, rect.Y + (rect.Height - ih) / 2, iw, ih);
                text = new XRect(rect.X + w + 4, rect.Y, rect.Width - w - 4, rect.Height);
            }
            var lines = new List<string> { "Firmato digitalmente da", signer, DateTime.Now.ToString("dd/MM/yyyy HH:mm") };
            if (!string.IsNullOrWhiteSpace(reason)) lines.Add(reason);
            if (!string.IsNullOrWhiteSpace(location)) lines.Add(location);
            var size = Math.Clamp(text.Height / (lines.Count * 1.25), 4, 10);
            var font = new XFont("Arial", size);
            for (var i = 0; i < lines.Count; i++)
                gfx.DrawString(lines[i], i == 1 ? new XFont("Arial", size, XFontStyleEx.Bold) : font, XBrushes.Black,
                    new XRect(text.X, text.Y + i * size * 1.25, text.Width, size * 1.25), XStringFormats.TopLeft);
        }
    }

    // ── verification ─────────────────────────────────────────────────────────

    public Task<IReadOnlyList<SignatureInfo>> VerifyAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null,
        bool longTermValidation = true)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() => Verify(pdf, signedFile ?? pdf, downloadCertificates: true, ct, longTermValidation ? new LtvWork() : null), ct);
    }

    public async Task<SignatureSummary?> SummarizeAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return await Task.Run(() =>
        {
            // A signature's /ByteRange must sit uncompressed in the file (the ranges are file offsets around its
            // /Contents), so a file without the key has no signature to check: skip the full parse.
            if (!HasByteRange(pdf) && (signedFile is null || !HasByteRange(signedFile))) return null;
            // Offline: the certificates come from the document, so fetching their issuers (AIA) would let any file
            // make the app contact a server of its choosing just by being opened.
            return SignatureSummary.From(Verify(pdf, signedFile ?? pdf, downloadCertificates: false, ct));
        }, ct);
    }

    private static bool HasByteRange(byte[] pdf) => pdf.AsSpan().IndexOf("/ByteRange"u8) >= 0;

    /// <summary>The signatures <paramref name="structure"/> lists, each checked against the bytes of
    /// <paramref name="signed"/> (the same array, or the encrypted file <paramref name="structure"/> was decrypted
    /// from). <paramref name="ltv"/> (not null): also report the long-term validation material (<see cref="SetLtvMaterial"/>).</summary>
    private static IReadOnlyList<SignatureInfo> Verify(byte[] structure, byte[] signed, bool downloadCertificates, CancellationToken ct, LtvWork? ltv = null)
    {
        List<SignatureInfo> result;
        using (var stream = new MemoryStream(structure, writable: false))
        using (var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import))
            result = Verify(structure, signed, doc.Internals.Catalog, downloadCertificates, ct, ltv);
        // "No signatures" must not be said of a file that has some only because its decrypted copy lost them.
        if (result.Count == 0 && !ReferenceEquals(structure, signed) && HasByteRange(signed))
            throw new InvalidDataException("The signatures of the encrypted file could not be read from its decrypted copy.");
        return result;
    }

    /// <summary>
    /// Every filled signature field of <paramref name="catalog"/> (read from <paramref name="structure"/>) checked against
    /// the bytes of <paramref name="signed"/>, and the certification confirmed (<see cref="Certify"/>) only when the walk
    /// of the field tree was complete (no budget or depth cut-off): a signature it did not reach could be one signed
    /// before the certification. A signature dictionary reached by several routes is checked once and listed under each
    /// name, with one <see cref="SignatureInfo.DictionaryId"/> (so it blocks a certification as a duplicate, see
    /// <see cref="Certify"/>).
    /// When <paramref name="signed"/> is not <paramref name="structure"/> (a decrypted copy checked against its encrypted
    /// file), the copy's object positions say nothing about the file's bytes: no dictionary can be tied to its gap
    /// (<see cref="HoldsGap"/>), so integrity is checked on the ranges alone, what the dictionary declares is shown only
    /// for an intact signature over the whole file (see <see cref="Check"/>), and no certification is reported.
    /// <paramref name="ltv"/> (not null): the long-term validation material is reported too (<see cref="SetLtvMaterial"/>), only
    /// when the dictionaries are tied to the bytes (not for a decrypted copy).
    /// </summary>
    private static List<SignatureInfo> Verify(byte[] structure, byte[] signed, PdfDictionary catalog, bool downloadCertificates, CancellationToken ct,
        LtvWork? ltv = null)
    {
        var result = new List<SignatureInfo>();
        if (catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields") is not { } fields) return result;
        var tied = ReferenceEquals(structure, signed);
        var certification = tied ? CertificationOf(catalog) : null;
        var declared = DeclaredCertifier(catalog);
        var dictionaries = new List<PdfDictionary>();
        var checkedOnce = new Dictionary<PdfDictionary, SignatureInfo>(ReferenceEqualityComparer.Instance);
        var certifying = -1;
        var walk = new PdfTreeWalk.RouteWalk("signature field");
        foreach (var (name, field, _) in SignatureFields(fields, "", walk, ct))
        {
            if (Resolve(field.Elements["/V"]) is not PdfDictionary sig) continue; // empty signature field
            // The signature the catalog's /Perms /DocMDP names (once, even if two fields share it) may certify the document.
            if (certifying < 0 && certification is { } c && ReferenceEquals(sig, c.Signature)) certifying = result.Count;
            if (!checkedOnce.TryGetValue(sig, out var info))
                checkedOnce[sig] = info = Check(signed, name, sig, downloadCertificates, tied) with
                {
                    DictionaryId = checkedOnce.Count,
                    CertificationDeclared = ReferenceEquals(sig, declared),
                };
            result.Add(info with { FieldName = name });
            dictionaries.Add(sig);
        }
        if (certifying >= 0 && !walk.Exhausted && Certify(signed, result, dictionaries, certifying, certification!.Value.Level, ct) is { } certified)
            result[certifying] = result[certifying] with { Certification = certified.Level, ChangesAfterCertification = certified.Changes };
        if (ltv is not null && tied) SetLtvMaterial(signed, catalog, result, dictionaries, ltv, ct);
        return result;
    }

    /// <summary>One signature's checks. What its dictionary declares (signer name, reason, location, time) is reported
    /// only once the dictionary is tied to the gap: a copy claiming another signature's bytes reads "cannot be verified"
    /// with nothing of its own shown. <paramref name="tie"/> false: <paramref name="sig"/> comes from a decrypted copy of
    /// <paramref name="pdf"/>, so it cannot be tied (its position is the copy's, its /Contents may have been rewritten by
    /// the decryption); the CMS in the gap is then checked over the ranges as such, and what the dictionary declares
    /// (reason, location, time; not /Name) is shown only for an intact signature over the whole file.</summary>
    private static SignatureInfo Check(byte[] pdf, string name, PdfDictionary sig, bool downloadCertificates, bool tie = true)
    {
        var info = new SignatureInfo { FieldName = name, SubFilter = sig.Elements.GetName("/SubFilter").TrimStart('/') };
        if (ByteRange(sig) is not { } r) return info with { Problem = "ByteRange" };
        // Each value within the file first, so no sum below can overflow (a wrapped sum would pass the checks and size
        // the buffer of signed bytes from a huge value).
        if (r.Any(v => v < 0 || v > pdf.Length) || checked(r[0] + r[1]) > pdf.Length || checked(r[2] + r[3]) > pdf.Length ||
            r[2] < checked(r[0] + r[1] + 2))
            return info with { Problem = "ByteRange" };
        info = info with { CoversWholeDocument = r[0] == 0 && r[2] + r[3] >= TrimmedLength(pdf), SignedUpTo = r[2] + r[3] };
        // The CMS checked must be this dictionary's: the gap between the ranges is a hex string, angle brackets
        // included, which is the very /Contents token of this dictionary's object in the file, and whose bytes (padding
        // too) are exactly its /Contents, a direct string. Otherwise the gap could carry another dictionary's signature,
        // lending it to this one (a copy appended later, under a name and reason of its author's choosing).
        if (pdf[r[0] + r[1]] != '<' || pdf[r[2] - 1] != '>' || (tie && !HoldsGap(pdf, sig, r[0] + r[1], r[2]))) return info with { Problem = "Contents" };

        try
        {
            var hex = Encoding.ASCII.GetString(pdf, (int)(r[0] + r[1] + 1), (int)(r[2] - r[0] - r[1] - 2));
            var gap = Convert.FromHexString(Regex.Replace(hex, @"\s", ""));
            if (tie)
            {
                if (sig.Elements["/Contents"] is not PdfString contents || !SameBytes(contents.Value, gap)) return info with { Problem = "Contents" };
                info = info with
                {
                    Reason = NullIfEmpty(sig.Elements.GetString("/Reason")),
                    Location = NullIfEmpty(sig.Elements.GetString("/Location")),
                    SigningTime = PdfCommentService.ParseDate(sig.Elements.GetString("/M")),
                    SignerName = sig.Elements.GetString("/Name"),
                };
            }
            var der = TrimDer(gap);
            var signed = new byte[r[1] + r[3]];
            Array.Copy(pdf, r[0], signed, 0, r[1]);
            Array.Copy(pdf, r[2], signed, r[1], r[3]);

            var detached = info.SubFilter is "adbe.pkcs7.detached" or "ETSI.CAdES.detached";
            var cms = detached ? new SignedCms(new ContentInfo(signed), detached: true) : new SignedCms();
            cms.Decode(der);
            var si = cms.SignerInfos[0];
            var cert = si.Certificate;
            var integrity = true;
            try { cms.CheckSignature(verifySignatureOnly: true); }
            catch (CryptographicException) { integrity = false; }
            if (!detached && integrity) // adbe.pkcs7.sha1: the CMS carries the SHA-1 of the ranges
                integrity = cms.ContentInfo.Content.AsSpan().SequenceEqual(SHA1.HashData(signed));
            // Untied (a decrypted copy): what the dictionary declares is shown only when the signed bytes are intact and
            // nothing follows them, so the copy's dictionary is the one in those signed bytes, decrypted.
            if (!tie && integrity && info.CoversWholeDocument)
                info = info with
                {
                    Reason = NullIfEmpty(sig.Elements.GetString("/Reason")),
                    Location = NullIfEmpty(sig.Elements.GetString("/Location")),
                    SigningTime = PdfCommentService.ParseDate(sig.Elements.GetString("/M")),
                };

            DateTime? stampTime = null;
            foreach (var attr in si.UnsignedAttributes)
                if (attr.Oid?.Value == "1.2.840.113549.1.9.16.2.14" && attr.Values.Count > 0 &&
                    Rfc3161TimestampToken.TryDecode(attr.Values[0].RawData, out var token, out _) &&
                    token.VerifySignatureForSignerInfo(si, out _))
                    stampTime = token.TokenInfo.Timestamp.LocalDateTime;

            string? problem = null;
            var trusted = false;
            if (cert is not null)
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // offline: no OCSP/CRL lookups
                chain.ChainPolicy.DisableCertificateDownloads = !downloadCertificates;
                chain.ChainPolicy.ExtraStore.AddRange(cms.Certificates);
                if (stampTime is { } t) chain.ChainPolicy.VerificationTime = t; // validity at signing time
                trusted = chain.Build(cert);
                if (!trusted) problem = string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation.Trim()).Where(s => s.Length > 0).Distinct());
            }
            return info with
            {
                SignerName = cert?.GetNameInfo(X509NameType.SimpleName, false) ?? info.SignerName,
                Issuer = cert?.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
                CertificateNotAfter = cert?.NotAfter,
                IntegrityChecked = true,
                IntegrityOk = integrity,
                CertificateTrusted = trusted,
                HasTimestamp = stampTime is not null,
                SigningTime = stampTime ?? info.SigningTime,
                Problem = problem,
            };
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return info with { Problem = ex.Message };
        }
    }

    /// <summary>A string PDFsharp read as bytes (one character per byte) holding exactly <paramref name="bytes"/>.</summary>
    private static bool SameBytes(string value, byte[] bytes)
    {
        if (value.Length != bytes.Length) return false;
        for (var i = 0; i < bytes.Length; i++)
            if (value[i] != bytes[i]) return false;
        return true;
    }

    /// <summary>Whether the hex string at pdf[<paramref name="from"/>..<paramref name="to"/>) is <paramref name="sig"/>'s own
    /// /Contents token: read from the bytes where the cross-reference data puts the object ("N G obj &lt;&lt; … &gt;&gt;", N G
    /// its own number), its dictionary has one /Contents key at the top level, whose value is a hex string starting at
    /// <paramref name="from"/> and ending at <paramref name="to"/>. A copy of the dictionary (another object, or the same
    /// number redefined in a later revision) does not hold the gap. False for a direct dictionary or one in an object
    /// stream (no file position of its own).</summary>
    private static bool HoldsGap(byte[] pdf, PdfDictionary sig, long from, long to)
    {
        if (sig.Reference is not { } reference || reference.Position < 0 || reference.Position >= pdf.Length) return false;
        var i = (int)reference.Position;
        if (!IsInteger(pdf, NextToken(pdf, ref i), reference.ObjectNumber) || !IsInteger(pdf, NextToken(pdf, ref i), reference.GenerationNumber) ||
            !IsWord(pdf, NextToken(pdf, ref i), "obj") || NextToken(pdf, ref i).Kind != Token.DictOpen)
            return false;
        var count = 0;
        (Token Kind, int Start, int End) contents = default;
        while (true)
        {
            var key = NextToken(pdf, ref i);
            if (key.Kind == Token.DictClose) break;
            if (key.Kind != Token.Name) return false;
            var value = NextToken(pdf, ref i);
            if (IsName(pdf, key, "Contents"))
            {
                count++;
                contents = value;
            }
            if (!SkipValue(pdf, ref i, value)) return false;
        }
        return count == 1 && contents.Kind == Token.HexString && contents.Start == from && contents.End == to;
    }

    private enum Token { End, Error, Number, Word, Name, LiteralString, HexString, DictOpen, DictClose, ArrayOpen, ArrayClose }

    /// <summary>The next token from <paramref name="i"/> (white space and comments skipped), as file offsets [Start, End).</summary>
    private static (Token Kind, int Start, int End) NextToken(byte[] pdf, ref int i)
    {
        while (i < pdf.Length && (IsWhite(pdf[i]) || pdf[i] == '%'))
        {
            if (pdf[i] != '%') i++;
            else while (i < pdf.Length && pdf[i] is not ((byte)'\r' or (byte)'\n')) i++;
        }
        if (i >= pdf.Length) return (Token.End, i, i);
        var start = i;
        switch (pdf[i])
        {
            case (byte)'<' when i + 1 < pdf.Length && pdf[i + 1] == '<':
                i += 2;
                return (Token.DictOpen, start, i);
            case (byte)'>' when i + 1 < pdf.Length && pdf[i + 1] == '>':
                i += 2;
                return (Token.DictClose, start, i);
            case (byte)'<':
                var close = Array.IndexOf(pdf, (byte)'>', i + 1);
                if (close < 0) return (Token.Error, start, start);
                i = close + 1;
                return (Token.HexString, start, i);
            case (byte)'[':
                i++;
                return (Token.ArrayOpen, start, i);
            case (byte)']':
                i++;
                return (Token.ArrayClose, start, i);
            case (byte)'(':
                for (var depth = 0; i < pdf.Length; i++)
                {
                    if (pdf[i] == '\\') i++;
                    else if (pdf[i] == '(') depth++;
                    else if (pdf[i] == ')' && --depth == 0)
                    {
                        i++;
                        return (Token.LiteralString, start, i);
                    }
                }
                return (Token.Error, start, start);
            case (byte)'/':
                i++;
                while (i < pdf.Length && IsRegular(pdf[i])) i++;
                return (Token.Name, start, i);
            default:
                while (i < pdf.Length && IsRegular(pdf[i])) i++;
                if (i == start) return (Token.Error, start, start); // a stray delimiter
                var numeric = true;
                for (var k = start; k < i && numeric; k++) numeric = pdf[k] is (>= (byte)'0' and <= (byte)'9') or (byte)'+' or (byte)'-' or (byte)'.';
                return (numeric ? Token.Number : Token.Word, start, i);
        }

        static bool IsWhite(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
        static bool IsRegular(byte c) => !IsWhite(c) && c is not ((byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%');
    }

    /// <summary>Skips the rest of a dictionary value that starts with <paramref name="first"/>: a nested dictionary or
    /// array to its closing token, "N G R" as one value; false on a malformed value.</summary>
    private static bool SkipValue(byte[] pdf, ref int i, (Token Kind, int Start, int End) first)
    {
        switch (first.Kind)
        {
            case Token.DictOpen or Token.ArrayOpen:
                for (var depth = 1; depth > 0;)
                {
                    var t = NextToken(pdf, ref i);
                    if (t.Kind is Token.End or Token.Error) return false;
                    if (t.Kind is Token.DictOpen or Token.ArrayOpen) depth++;
                    else if (t.Kind is Token.DictClose or Token.ArrayClose) depth--;
                }
                return true;
            case Token.Number:
                var after = i;
                if (NextToken(pdf, ref i).Kind != Token.Number || !IsWord(pdf, NextToken(pdf, ref i), "R")) i = after; // not a reference
                return true;
            case Token.Name or Token.Word or Token.LiteralString or Token.HexString:
                return true;
            default:
                return false;
        }
    }

    private static bool IsInteger(byte[] pdf, (Token Kind, int Start, int End) t, int value) =>
        t.Kind == Token.Number && Encoding.ASCII.GetString(pdf, t.Start, t.End - t.Start) == value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsWord(byte[] pdf, (Token Kind, int Start, int End) t, string word) =>
        t.Kind == Token.Word && pdf.AsSpan(t.Start, t.End - t.Start).SequenceEqual(Encoding.ASCII.GetBytes(word));

    /// <summary>The name token is /<paramref name="name"/>, #xx escapes decoded (/Cont#65nts is /Contents).</summary>
    private static bool IsName(byte[] pdf, (Token Kind, int Start, int End) t, string name)
    {
        var decoded = new StringBuilder();
        for (var k = t.Start + 1; k < t.End; k++)
        {
            if (pdf[k] == '#' && k + 2 < t.End && byte.TryParse(Encoding.ASCII.GetString(pdf, k + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            {
                decoded.Append((char)b);
                k += 2;
            }
            else decoded.Append((char)pdf[k]);
            if (decoded.Length > name.Length) return false;
        }
        return decoded.ToString() == name;
    }

    /// <summary>File length without the trailing end-of-line a writer may add after %%EOF.</summary>
    private static long TrimmedLength(byte[] pdf)
    {
        var n = pdf.Length;
        while (n > 0 && pdf[n - 1] is (byte)'\r' or (byte)'\n' or (byte)' ' or 0) n--;
        return n;
    }

    /// <summary>The CMS is zero-padded inside /Contents: keep only the outer DER element.</summary>
    private static byte[] TrimDer(byte[] data)
    {
        if (data.Length < 2 || data[0] != 0x30) return data;
        int len, header;
        if (data[1] < 0x80) { len = data[1]; header = 2; }
        else
        {
            var count = data[1] & 0x7F;
            len = 0;
            for (var i = 0; i < count; i++) len = (len << 8) | data[2 + i];
            header = 2 + count;
        }
        return header + len <= data.Length ? data[..(header + len)] : data;
    }

    /// <summary>
    /// The signature fields below <paramref name="fields"/> with their full names: every node whose field type, its own
    /// /FT or else the one inherited along the route (ISO 32000-1 Table 220), is /Sig, so that a signature value set on
    /// a widget kid is still verified. A field reached by two routes comes out under each name; a /Kids loop stops where
    /// it closes and the walk is bounded, every array entry counted (see <see cref="PdfTreeWalk.RouteWalk"/>).
    /// Signable: an empty terminal field the app may sign into: it has a name of its own (/T), no node on its route
    /// (itself included) has a value (/V), and its kids, if any, are plain widgets (no /T, /V or /Kids of their own). A
    /// widget kid only inherits its field's type: it is never signable itself, so a signed field's widget is not offered
    /// (nor written) as an empty field. Signable is decided on one route: see <see cref="EmptySignatureFields"/> for the
    /// other routes. <paramref name="valuedNodes"/>, when given, collects every dictionary (of any field type) reached on
    /// a route with a value.
    /// </summary>
    private static IEnumerable<(string Name, PdfDictionary Field, bool Signable)> SignatureFields(PdfArray fields, string prefix,
        PdfTreeWalk.RouteWalk walk, CancellationToken ct, string? inheritedType = null, bool valueOnRoute = false,
        HashSet<PdfDictionary>? valuedNodes = null)
    {
        foreach (var item in fields.Elements)
        {
            ct.ThrowIfCancellationRequested();
            if (!walk.Scan()) yield break;
            if (Resolve(item) is not PdfDictionary f) continue;
            if (!walk.Visit()) yield break;
            var t = f.Elements.GetString("/T");
            var name = t.Length == 0 ? prefix : prefix.Length == 0 ? t : prefix + "." + t;
            var type = f.Elements.ContainsKey("/FT") ? (Resolve(f.Elements["/FT"]) as PdfName)?.Value : inheritedType;
            var valued = valueOnRoute || f.Elements.ContainsKey("/V");
            if (valued) valuedNodes?.Add(f);
            var kids = f.Elements.GetArray("/Kids");
            if (type == "/Sig") yield return (name, f, !valued && t.Length > 0 && PlainWidgets(kids, walk));
            if (kids is null || !walk.Enter(f)) continue;
            try
            {
                foreach (var child in SignatureFields(kids, name, walk, ct, type, valued, valuedNodes)) yield return child;
            }
            finally { walk.Leave(f); }
        }
    }

    /// <summary>Every kid is a plain widget: no name, value or kids of its own (each entry counted against the walk).</summary>
    private static bool PlainWidgets(PdfArray? kids, PdfTreeWalk.RouteWalk walk)
    {
        if (kids is null) return true;
        foreach (var item in kids.Elements)
        {
            if (!walk.Scan()) return false;
            if (Resolve(item) is PdfDictionary kid &&
                (kid.Elements.ContainsKey("/T") || kid.Elements.ContainsKey("/V") || kid.Elements.ContainsKey("/Kids")))
                return false;
        }
        return true;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
}
