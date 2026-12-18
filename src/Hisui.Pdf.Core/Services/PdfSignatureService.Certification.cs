using System.Diagnostics;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Certification (DocMDP, ISO 32000-1 §12.8.2.2): written with its signature and read back on verification. What was
/// appended after it is not analysed: either nothing was (the certifying signature covers the whole file) or the file
/// changed after the certification and the app does not check whether the changes are within the allowed level.
/// </summary>
internal sealed partial class PdfSignatureService
{
    /// <summary>Most transforms read from one signature's /Reference (real ones hold one or two).</summary>
    private const int MaxReferences = 16;

    /// <summary>The signature reference dictionary of a certification at <paramref name="level"/>.</summary>
    private static string DocMdpReference(CertificationLevel level) =>
        $"<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P {(int)level} /V /1.2 >> >>";

    private static SigningRefusedException Refused(SigningRefusal refusal) => new(refusal, refusal switch
    {
        SigningRefusal.AlreadySigned => "The document is already signed: a certification must be its first signature.",
        SigningRefusal.AlreadyCertified => "The document is already certified.",
        SigningRefusal.CertifiedNoChanges => "The document is certified with no changes allowed: a further signature would invalidate the certification.",
        SigningRefusal.CertificationNotVerifiable =>
            "The document declares a certification that cannot be verified: no signature is added to it unless that declaration is removed.",
        _ => "The file cannot be extended without rewriting it (encrypted or damaged), which would invalidate what it carries.",
    });

    public Task<SigningRefusal?> CheckSigningAsync(byte[] pdf, bool certify, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() => CheckSigning(pdf, certify, ct), ct);
    }

    /// <summary>See <see cref="CheckSigningAsync"/>. <see cref="SigningRefusal.CertificationNotVerifiable"/> comes out only
    /// when signing with <see cref="SignRequest.RemoveUnconfirmedCertification"/> would go ahead.</summary>
    internal static SigningRefusal? CheckSigning(byte[] pdf, bool certify, CancellationToken ct)
    {
        try
        {
            bool incremental;
            try
            {
                _ = new PdfIncrementalUpdate(pdf);
                incremental = true;
            }
            catch (InvalidDataException) { incremental = false; }
            catch (NotSupportedException) { return SigningRefusal.UnsupportedFile; } // encrypted
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            var catalog = doc.Internals.Catalog;
            var refusal = Refusal(pdf, catalog, certify, ct);
            if (refusal is not (null or SigningRefusal.CertificationNotVerifiable)) return refusal;
            // A damaged file is rebuilt before signing only when that loses nothing: not for a certification, nor with signatures.
            return !incremental && (certify || MaySignatures(pdf, catalog, ct)) ? SigningRefusal.UnsupportedFile : refusal;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SigningRefusal.UnsupportedFile; // unreadable: signing would fail too
        }
    }

    /// <summary>Why a signature (<paramref name="certify"/>: a certification) cannot be added to the document as read.
    /// An approval signature: <see cref="SigningRefusal.CertificationNotVerifiable"/> when the catalog's /Perms /DocMDP
    /// names anything but a certification this app confirms (<see cref="Verify(byte[], byte[], PdfDictionary, CertificateRetrieval, CancellationToken, LtvWork)"/>,
    /// offline), so a signer's signature is never added under a planted or broken certification unless the declaration
    /// is removed in the same revision; refused at a confirmed level 1. A catalog with /Perms is rewritten by an approval
    /// signature too (see <see cref="SignIncrementalAsync"/>), so it must be writable as read.</summary>
    private static SigningRefusal? Refusal(byte[] pdf, PdfDictionary catalog, bool certify, CancellationToken ct)
    {
        if (!certify)
        {
            if (!catalog.Elements.ContainsKey("/Perms")) return null;
            if (!Rewritable(catalog)) return SigningRefusal.UnsupportedFile;
            if (Resolve(catalog.Elements["/Perms"]) is not PdfDictionary declared || !declared.Elements.ContainsKey("/DocMDP")) return null;
            var confirmed = Verify(pdf, pdf, catalog, CertificateRetrieval.None, ct)
                .FirstOrDefault(s => s.Certification is not null)?.Certification;
            return confirmed switch
            {
                null => SigningRefusal.CertificationNotVerifiable,
                CertificationLevel.NoChanges => SigningRefusal.CertifiedNoChanges,
                _ => null,
            };
        }
        if (catalog.Elements.ContainsKey("/Perms"))
        {
            if (Resolve(catalog.Elements["/Perms"]) is not PdfDictionary perms) return SigningRefusal.UnsupportedFile;
            if (perms.Elements.ContainsKey("/DocMDP")) return SigningRefusal.AlreadyCertified; // readable or not
        }
        if (MaySignatures(pdf, catalog, ct)) return SigningRefusal.AlreadySigned;
        // The update rewrites the catalog (or the permissions dictionary it points to): both must be writable as read.
        return Rewritable(catalog) ? null : SigningRefusal.UnsupportedFile;
    }

    /// <summary>The catalog, and the permissions dictionary when it is an object of its own, can be written back as read.</summary>
    private static bool Rewritable(PdfDictionary catalog)
    {
        try
        {
            _ = PdfIncrementalUpdate.Serialize(catalog, PdfIncrementalUpdate.Identity);
            if (catalog.Elements["/Perms"] is PdfReference { Value: PdfDictionary shared }) _ = PdfIncrementalUpdate.Serialize(shared, PdfIncrementalUpdate.Identity);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Removes /DocMDP from the catalog's permissions (the other entries stay; an inline /Perms left empty goes),
    /// writing the shared permissions object back when it is one. The catalog itself is written by the caller.</summary>
    private static void RemoveCertificationDeclaration(PdfIncrementalUpdate update, PdfDictionary catalog)
    {
        if (catalog.Elements["/Perms"] is PdfReference { Value: PdfDictionary shared })
        {
            shared.Elements.Remove("/DocMDP");
            update.Rewrite(shared);
        }
        else if (catalog.Elements["/Perms"] is PdfDictionary perms)
        {
            perms.Elements.Remove("/DocMDP");
            if (perms.Elements.Count == 0) catalog.Elements.Remove("/Perms");
        }
    }

    /// <summary>The file has, or may have, a signature: a signed signature field (an incomplete walk of the field tree
    /// counts as one), or a /ByteRange anywhere in its bytes.</summary>
    private static bool MaySignatures(byte[] pdf, PdfDictionary catalog, CancellationToken ct = default)
    {
        if (HasByteRange(pdf)) return true;
        if (Resolve(catalog.Elements["/AcroForm"]) is not PdfDictionary form || Resolve(form.Elements["/Fields"]) is not PdfArray fields) return false;
        var walk = new PdfTreeWalk.RouteWalk("signature field");
        return SignatureFields(fields, "", walk, ct).Any(f => Resolve(f.Field.Elements["/V"]) is not (null or PdfNull or PdfNullObject)) || walk.Exhausted;
    }

    /// <summary>The signature dictionary the catalog's /Perms /DocMDP points at, whether or not the declaration is
    /// readable as a certification (<see cref="CertificationOf"/>); null when there is none.</summary>
    private static PdfDictionary? DeclaredCertifier(PdfDictionary catalog) =>
        Resolve(catalog.Elements["/Perms"]) is PdfDictionary perms && perms.Elements["/DocMDP"] is PdfReference { Value: PdfDictionary signature }
            ? signature : null;

    /// <summary>The signature dictionary the catalog's /Perms /DocMDP names and the level of its DocMDP transform; null
    /// when the document declares no certification or the declaration cannot be read: /Perms not a dictionary, /DocMDP
    /// not a reference to a dictionary, its /Reference not an array of dictionaries (at most <see cref="MaxReferences"/>),
    /// none or two DocMDP transforms, /TransformParams not a dictionary, /P not 1–3.</summary>
    internal static (PdfDictionary Signature, CertificationLevel Level)? CertificationOf(PdfDictionary catalog) =>
        DeclaredCertifier(catalog) is { } signature && DocMdpLevel(signature) is { } level ? (signature, level) : null;

    private static CertificationLevel? DocMdpLevel(PdfDictionary signature)
    {
        if (Resolve(signature.Elements["/Reference"]) is not PdfArray references || references.Elements.Count > MaxReferences) return null;
        CertificationLevel? level = null;
        foreach (var item in references.Elements)
        {
            if (Resolve(item) is not PdfDictionary reference) return null;
            if ((Resolve(reference.Elements["/TransformMethod"]) as PdfName)?.Value != "/DocMDP") continue;
            if (level is not null) return null; // two DocMDP transforms
            var p = 2; // ISO 32000-1 Table 254: /P defaults to 2, and so do absent parameters
            if (reference.Elements.ContainsKey("/TransformParams"))
            {
                if (Resolve(reference.Elements["/TransformParams"]) is not PdfDictionary parameters) return null;
                if (parameters.Elements.ContainsKey("/P"))
                    p = Resolve(parameters.Elements["/P"]) switch { PdfInteger i => i.Value, PdfIntegerObject i => i.Value, _ => 0 };
            }
            if (p is < 1 or > 3) return null;
            level = (CertificationLevel)p;
        }
        return level;
    }

    /// <summary>
    /// Whether signatures[<paramref name="certifying"/>], which the latest catalog's /Perms /DocMDP names at
    /// <paramref name="declared"/>, certifies the document, and whether anything was appended after it. Null (not
    /// certified) unless its signed bytes are intact and start at offset 0, it is the earliest signature (every other one
    /// listed has readable byte ranges ending after it), and, when bytes follow it, the revision it signed and every
    /// revision a later listed signature signed declare the same certification
    /// (same signature object, same level) with a signature dictionary that reads alike: a later revision cannot turn a
    /// signature into a certification, nor restore one a signer removed. Changes, from the byte ranges alone:
    /// None when the signed bytes are the whole file but the gap between them, which <see cref="Check"/> has tied to the
    /// signature dictionary's own /Contents (an intact signature); otherwise NotChecked (what was appended, a later
    /// signature included, is not analysed).
    /// </summary>
    private static (CertificationLevel Level, CertificationChanges Changes)? Certify(byte[] pdf, List<SignatureInfo> signatures,
        List<PdfDictionary> dictionaries, int certifying, CertificationLevel declared, CancellationToken ct)
    {
        var certification = signatures[certifying];
        var signature = dictionaries[certifying];
        if (!certification.IntegrityOk || certification.SignedUpTo is not { } end || ByteRange(signature) is not { } range || range[0] != 0)
            return null;
        // Earliest among the signatures the field walk lists. A signature left out of the field tree is not seen; the raw
        // bytes are not searched for one: usage-rights dictionaries (/Perms /UR3) and literal text hold "/ByteRange" too,
        // and a valid certification must not read as unconfirmable (signing would then offer to remove it).
        for (var i = 0; i < signatures.Count; i++)
            if (i != certifying && !(signatures[i].SignedUpTo > end)) return null; // signed before or with it, or unreadable
        if (certification.CoversWholeDocument) return (declared, CertificationChanges.None);

        // The revision it signed declares it; so does every revision a later signature signed (a signer may have removed
        // the declaration with their signature, see SignRequest.RemoveUnconfirmedCertification: declaring it again
        // afterwards does not restore it). Each revision end is read once; past MaxLaterRevisions, not confirmed.
        var later = signatures.Select(s => s.SignedUpTo!.Value).Where(e => e > end).Distinct().ToList();
        if (later.Count > MaxLaterRevisions) return null;
        foreach (var revisionEnd in later.Prepend(end))
        {
            ct.ThrowIfCancellationRequested();
            if (!DeclaredIn(pdf, revisionEnd, signature, declared)) return null;
        }
        return (declared, CertificationChanges.NotChecked);
    }

    /// <summary>Most later signed revisions read to confirm a certification (real documents carry a handful).</summary>
    private const int MaxLaterRevisions = 64;

    /// <summary>Whether the revision ending at <paramref name="end"/> (pdf[0..end) read on its own) declares
    /// <paramref name="signature"/> as its certification at <paramref name="declared"/>: the same object number, a
    /// dictionary that reads alike (<see cref="SameObject"/>), the same level.</summary>
    private static bool DeclaredIn(byte[] pdf, long end, PdfDictionary signature, CertificationLevel declared)
    {
        using var stream = new MemoryStream(pdf, 0, (int)end, writable: false);
        try
        {
            using var revision = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            return CertificationOf(revision.Internals.Catalog) is { } signed && signed.Level == declared &&
                signed.Signature.Reference is { } signedRef && signature.Reference is { } latestRef &&
                signedRef.ObjectID == latestRef.ObjectID && SameObject(signed.Signature, signature);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"Hisui.Pdf: the certification cannot be confirmed in a revision it should be declared in: {ex.Message}");
            return false;
        }
    }

    /// <summary>The four /ByteRange values: a direct array of four direct integers; null otherwise (an indirect array or
    /// value could be redefined by a later revision without touching the signed bytes).</summary>
    private static long[]? ByteRange(PdfDictionary signature)
    {
        if (signature.Elements["/ByteRange"] is not PdfArray { Elements.Count: 4 } range) return null;
        var values = new long[4];
        for (var i = 0; i < 4; i++)
        {
            switch (range.Elements[i])
            {
                case PdfInteger n: values[i] = n.Value; break;
                case PdfLongInteger n: values[i] = n.Value; break;
                default: return null;
            }
        }
        return values;
    }

    /// <summary>Most items <see cref="SameObject"/> compares (a signature dictionary holds a few dozen).</summary>
    private const int MaxComparedItems = 100_000;

    /// <summary>Whether two objects read alike: dictionaries and arrays item by item, references by object number and
    /// generation (not followed), streams by their raw bytes, numbers by value as written (a rewritten "1.0" reads back as
    /// the integer 1). False past <see cref="PdfTreeWalk.MaxDepth"/> levels or <see cref="MaxComparedItems"/> items.</summary>
    private static bool SameObject(PdfItem? a, PdfItem? b)
    {
        var budget = MaxComparedItems;
        return Same(a, b, 0, ref budget);
    }

    private static bool Same(PdfItem? a, PdfItem? b, int depth, ref int budget)
    {
        if (depth > PdfTreeWalk.MaxDepth || --budget < 0) return false;
        if ((IsNumber(a) && IsNumber(b)) || a is PdfRectangle || b is PdfRectangle)
            return PdfIncrementalUpdate.Serialize(a, PdfIncrementalUpdate.Identity) == PdfIncrementalUpdate.Serialize(b, PdfIncrementalUpdate.Identity);
        switch (a)
        {
            case PdfReference ra:
                return b is PdfReference rb && ra.ObjectID == rb.ObjectID;
            case PdfDictionary da:
                if (b is not PdfDictionary db || da.Elements.Count != db.Elements.Count) return false;
                var (s, t) = (da.Stream?.Value, db.Stream?.Value);
                if (s is null || t is null ? s is not null || t is not null : !s.AsSpan().SequenceEqual(t)) return false;
                foreach (var key in da.Elements.Keys)
                    if (!db.Elements.ContainsKey(key) || !Same(da.Elements[key], db.Elements[key], depth + 1, ref budget)) return false;
                return true;
            case PdfArray aa:
                if (b is not PdfArray ab || aa.Elements.Count != ab.Elements.Count) return false;
                for (var i = 0; i < aa.Elements.Count; i++)
                    if (!Same(aa.Elements[i], ab.Elements[i], depth + 1, ref budget)) return false;
                return true;
            default:
                return b is not (PdfReference or PdfDictionary or PdfArray) && a?.GetType() == b?.GetType() &&
                    PdfIncrementalUpdate.Serialize(a, PdfIncrementalUpdate.Identity) == PdfIncrementalUpdate.Serialize(b, PdfIncrementalUpdate.Identity);
        }

        static bool IsNumber(PdfItem? item) =>
            item is PdfInteger or PdfIntegerObject or PdfLongInteger or PdfLongIntegerObject or PdfReal or PdfRealObject;
    }
}
