using System.Security.Cryptography;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

internal sealed partial class PdfObjectEditService
{
    /// <summary>Most bytes of content decoded to tell whether a resource name is still used (every stream and every
    /// stage of its filters together; one stream may use all of it).</summary>
    private const long MaxNameUseBytes = 64L << 20;

    /// <summary>Most distinct (content stream, resource scope) pairs queued for the same purpose.</summary>
    private const int MaxNameUsePairs = 100_000;

    /// <summary>Most units of work the same walk may spend: one per dictionary entry, annotation, appearance or drawing
    /// looked at and per stream queued. Real pages need a few thousand.</summary>
    private const long MaxNameUseWork = 2_000_000;

    /// <summary>Deepest chain of content streams followed (a form in a form, a glyph in a pattern, …). PDFium draws no
    /// deeper than about 40 levels, so nothing it draws is past this.</summary>
    private const int MaxNameUseDepth = 64;

    /// <summary>Most items visited to tell whether removed objects are still referenced.</summary>
    private const int MaxReachabilityItems = 5_000_000;

    /// <summary>Largest removed stream (stored bytes) whose copies are looked for; a larger one may stay in the file.</summary>
    private const long MaxDigestStreamBytes = 64L << 20;

    /// <summary>Most stored bytes digested to find copies of removed streams (theirs and those of the same length).</summary>
    private const long MaxDigestBytes = 256L << 20;

    /// <summary>
    /// For a deleted or replaced XObject drawing: the objects it drew (the XObject and its masks) and, when the resource
    /// name is proven unused by everything else that can look it up in the page's resources, the name taken out of (a
    /// copy of) the page's resources, so that the saved file no longer carries the XObject unless something else refers
    /// to it. Other pages, and shared or inherited resource dictionaries, are never changed. Undetermined when the use
    /// could not be told (the name is then kept), or when the target is a form whose drawings are not followed.
    /// </summary>
    private static Removal DropXObject(PdfDocument doc, PdfPage page, PageClassification classification, PageContentWalker.Draw draw,
        CancellationToken ct)
    {
        var name = draw.Name!;
        var resources = EffectiveResources(page);
        var xobjects = Resolve(resources?.Elements["/XObject"]) as PdfDictionary;
        if (Resolve(xobjects?.Elements[name]) is not PdfDictionary target) return new Removal([], true);
        var objects = new List<PdfObject> { target };
        foreach (var key in new[] { "/SMask", "/Mask" })
            if (Resolve(target.Elements[key]) is PdfDictionary { Stream: not null } mask) objects.Add(mask);

        var formLeavesData = IsForm(target) && FormLeavesData(target, ct);
        var use = NameUseOf(page, resources!, xobjects!, classification, draw, name, ct);
        if (use == NameUse.Unused) OwnXObjects(doc, page).Elements.Remove(name);
        return new Removal(objects, formLeavesData || use == NameUse.Undetermined);
    }

    /// <summary>
    /// The page's own copy of its resources and of their /XObject dictionary (made now, from the effective, possibly
    /// inherited or shared ones), to change without touching anything another page may use.
    /// </summary>
    private static PdfDictionary OwnXObjects(PdfDocument doc, PdfPage page)
    {
        var resources = new PdfDictionary(doc);
        if (EffectiveResources(page) is { } current)
            foreach (var key in current.Elements.Keys) resources.Elements[key] = current.Elements[key];
        var xobjects = new PdfDictionary(doc);
        if (Resolve(resources.Elements["/XObject"]) is PdfDictionary currentXObjects)
            foreach (var key in currentXObjects.Elements.Keys) xobjects.Elements[key] = currentXObjects.Elements[key];
        resources.Elements["/XObject"] = xobjects;
        page.Elements["/Resources"] = resources;
        return xobjects;
    }

    private enum NameUse { Unused, Used, Undetermined }

    /// <summary>A content stream to look at: the /XObject dictionary its <c>Do</c> names resolve through
    /// (<paramref name="Scope"/>), the resources its Type3 fonts, patterns and soft masks come from
    /// (<paramref name="Resources"/>; null when they are its parent's, already looked at), and how many streams lead
    /// to it from the page (<paramref name="Depth"/>).</summary>
    private readonly record struct NameUseItem(PdfDictionary Stream, PdfDictionary Scope, PdfDictionary? Resources, int Depth);

    /// <summary>
    /// Whether resource name <paramref name="name"/> of the page's /XObject dictionary is drawn by anything but
    /// <paramref name="draw"/>. Every content stream that can resolve a <c>Do</c> through the page's /XObject is walked:
    /// the page's other drawings, forms at any depth, every annotation appearance (/N, /R, /D, every state), Type3 glyphs,
    /// tiling patterns and soft-mask groups. As PDFium (CPDF_StreamContentParser::FindResourceHolder), content falls back
    /// to the page's resources for each kind of resource on its own: a form whose /Resources have no /XObject looks its
    /// <c>Do</c> names up in the page's, one without /Resources in its parent's. Glyphs, patterns and soft-mask groups
    /// without an /XObject of their own are taken to look in both. <see cref="NameUse.Undetermined"/> when something could
    /// not be walked (a filter, a name or content the walk can't read as PDFium does).
    /// <para>
    /// The walk is breadth-first, each (stream, scope) pair queued once (a form drawing itself, or forms drawing each
    /// other, end there) and each resource dictionary enumerated once per scope. It is bounded by
    /// <see cref="MaxNameUseWork"/>, <see cref="MaxNameUsePairs"/>, <see cref="MaxNameUseDepth"/> and
    /// <see cref="MaxNameUseBytes"/>, and cancellation is checked as it goes: past a bound, a
    /// <see cref="RefusalException"/> (<see cref="PdfObjectEditStatus.TooComplex"/>) refuses the edit.
    /// </para>
    /// </summary>
    private static NameUse NameUseOf(PdfPage page, PdfDictionary pageResources, PdfDictionary pageXObjects,
        PageClassification classification, PageContentWalker.Draw draw, string name, CancellationToken ct)
    {
        var undetermined = false;
        var pending = new Queue<NameUseItem>();
        var queued = new HashSet<(PdfDictionary, PdfDictionary)>(PairComparer.Instance);
        var enumerated = new HashSet<(PdfDictionary, PdfDictionary)>(PairComparer.Instance);
        var walks = new Dictionary<PdfDictionary, List<string?>?>(ReferenceEqualityComparer.Instance);
        var budget = new DecodeBudget(MaxNameUseBytes, MaxNameUseBytes);
        long work = 0;

        void Spend()
        {
            if (++work > MaxNameUseWork) throw PastLimits();
            if ((work & 1023) == 0) ct.ThrowIfCancellationRequested();
        }

        void Enqueue(PdfDictionary stream, PdfDictionary scope, PdfDictionary? resources, int depth)
        {
            Spend();
            if (!queued.Add((stream, scope))) return;
            if (queued.Count > MaxNameUsePairs || depth > MaxNameUseDepth) throw PastLimits();
            pending.Enqueue(new NameUseItem(stream, scope, resources, depth));
        }

        // A form (or an appearance) drawn under `scope`: its own /XObject, the page's when its /Resources have none,
        // its parent's when it has no /Resources.
        void EnqueueForm(PdfDictionary form, PdfDictionary scope, int depth)
        {
            var own = Resolve(form.Elements["/Resources"]) as PdfDictionary;
            Enqueue(form, own is null ? scope : Resolve(own.Elements["/XObject"]) as PdfDictionary ?? pageXObjects, own, depth);
        }

        // A drawing of `drawn` through `scope`: true when it is the name; a form it draws is walked in turn.
        bool Draws(string? drawn, PdfDictionary scope, int depth)
        {
            Spend();
            if (drawn is null)
            {
                undetermined = true;
                return false;
            }
            if (ReferenceEquals(scope, pageXObjects) && drawn == name) return true;
            if (Resolve(scope.Elements[drawn]) is PdfDictionary x && IsForm(x)) EnqueueForm(x, scope, depth + 1);
            return false;
        }

        // A stream painted besides forms: through its own /XObject when it has one, else (over-approximated) through
        // both the page's and the scope of the content that paints it.
        void EnqueuePainted(PdfDictionary stream, PdfDictionary? resources, PdfDictionary? xobjects, PdfDictionary scope, int depth)
        {
            if (xobjects is not null)
            {
                Enqueue(stream, xobjects, resources, depth);
                return;
            }
            Enqueue(stream, pageXObjects, resources, depth);
            Enqueue(stream, scope, resources, depth);
        }

        // The content `resources` can paint besides forms (a kind it lacks taken from the page's, where PDFium looks
        // next): Type3 glyph procedures, tiling patterns and soft-mask groups, each kind's dictionary once per scope.
        void EnqueueSubContent(PdfDictionary resources, PdfDictionary scope, int depth)
        {
            PdfDictionary? Kind(string key)
            {
                var kind = Resolve(resources.Elements[key]) as PdfDictionary ?? Resolve(pageResources.Elements[key]) as PdfDictionary;
                return kind is not null && enumerated.Add((kind, scope)) ? kind : null;
            }

            if (Kind("/Font") is { } fonts)
                foreach (var item in fonts.Elements.Values)
                {
                    Spend();
                    if (Resolve(item) is not PdfDictionary font || (Resolve(font.Elements["/Subtype"]) as PdfName)?.Value != "/Type3"
                        || Resolve(font.Elements["/CharProcs"]) is not PdfDictionary procs)
                        continue;
                    // PDFium draws a glyph as a form with the glyph's own /Resources, else the font's, falling back
                    // kind by kind to the font's, else to the resources where the font is used.
                    var fontResources = Resolve(font.Elements["/Resources"]) as PdfDictionary;
                    var fontXObjects = Resolve(fontResources?.Elements["/XObject"]) as PdfDictionary;
                    foreach (var p in procs.Elements.Values)
                    {
                        Spend();
                        if (Resolve(p) is not PdfDictionary { Stream: not null } proc) continue;
                        var own = Resolve(proc.Elements["/Resources"]) as PdfDictionary;
                        EnqueuePainted(proc, own ?? fontResources, Resolve(own?.Elements["/XObject"]) as PdfDictionary ?? fontXObjects, scope, depth);
                    }
                }
            if (Kind("/Pattern") is { } patterns)
                foreach (var item in patterns.Elements.Values)
                {
                    Spend();
                    if (Resolve(item) is not PdfDictionary { Stream: not null } pattern) continue;
                    var own = Resolve(pattern.Elements["/Resources"]) as PdfDictionary;
                    EnqueuePainted(pattern, own, Resolve(own?.Elements["/XObject"]) as PdfDictionary, scope, depth);
                }
            if (Kind("/ExtGState") is { } states)
                foreach (var item in states.Elements.Values)
                {
                    Spend();
                    if (Resolve(item) is not PdfDictionary state || Resolve(state.Elements["/SMask"]) is not PdfDictionary mask
                        || Resolve(mask.Elements["/G"]) is not PdfDictionary { Stream: not null } group)
                        continue;
                    var own = Resolve(group.Elements["/Resources"]) as PdfDictionary;
                    EnqueuePainted(group, own, Resolve(own?.Elements["/XObject"]) as PdfDictionary, scope, depth);
                }
        }

        foreach (var d in classification.Walk.Draws)
        {
            if (ReferenceEquals(d, draw) || d.Kind != PageContentWalker.DrawKind.XObject) continue;
            if (Draws(d.Name, pageXObjects, 0)) return NameUse.Used;
        }
        EnqueueSubContent(pageResources, pageXObjects, 1);

        // Annotation appearances: PDFium draws them with the page's resources as their fallback.
        if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
            foreach (var item in annots.Elements)
            {
                Spend();
                if (Resolve(item) is not PdfDictionary annot || Resolve(annot.Elements["/AP"]) is not PdfDictionary ap) continue;
                foreach (var entry in ap.Elements.Values)
                {
                    Spend();
                    switch (Resolve(entry))
                    {
                        case PdfDictionary { Stream: not null } one:
                            EnqueueForm(one, pageXObjects, 1);
                            break;
                        case PdfDictionary states:
                            foreach (var s in states.Elements.Values)
                            {
                                Spend();
                                if (Resolve(s) is PdfDictionary { Stream: not null } state) EnqueueForm(state, pageXObjects, 1);
                            }
                            break;
                    }
                }
            }

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var item = pending.Dequeue();
            if (!walks.TryGetValue(item.Stream, out var names)) walks[item.Stream] = names = DrawnNames(item.Stream, budget, ct);
            if (names is null)
            {
                undetermined = true;
                continue;
            }
            foreach (var n in names)
                if (Draws(n, item.Scope, item.Depth)) return NameUse.Used;
            if (item.Resources is { } resources) EnqueueSubContent(resources, item.Scope, item.Depth + 1);
        }
        return undetermined ? NameUse.Undetermined : NameUse.Unused;

        static RefusalException PastLimits() =>
            new(PdfObjectEditStatus.TooComplex, "the content that may draw the object's resource is past the work limits");
    }

    /// <summary>The XObject names a content stream draws (null for one PDFium may read otherwise), or null when it can't
    /// be read (a filter, content PDFium may read otherwise). Past <paramref name="budget"/> or the walk's own limits, a
    /// <see cref="RefusalException"/> (<see cref="PdfObjectEditStatus.TooComplex"/>).</summary>
    private static List<string?>? DrawnNames(PdfDictionary stream, DecodeBudget budget, CancellationToken ct)
    {
        PageContentWalker.Result? walk;
        try
        {
            walk = PageContentWalker.Walk([Decoded(stream, budget, ct)], null, ct);
        }
        catch (RefusalException ex) when (ex.Status != PdfObjectEditStatus.TooComplex)
        {
            return null;
        }
        if (walk is null) throw new RefusalException(PdfObjectEditStatus.TooComplex, "a content stream that may draw the object's resource is past the work limits");
        if (walk.PageProblem is not null) return null;
        return walk.Draws.Where(d => d.Kind == PageContentWalker.DrawKind.XObject).Select(d => d.Name).ToList();
    }

    private static bool IsForm(PdfDictionary x) => x.Stream is not null && (Resolve(x.Elements["/Subtype"]) as PdfName)?.Value == "/Form";

    /// <summary>
    /// Whether a deleted form may leave what it drew in the file: what it names (images, patterns, fonts, in its own
    /// resources or the page's) is not followed, so only a form with no resources and no name in its content is known
    /// to take everything it drew with it.
    /// </summary>
    private static bool FormLeavesData(PdfDictionary form, CancellationToken ct)
    {
        if (form.Elements["/Resources"] is not null) return true;
        try
        {
            return Decoded(form, new DecodeBudget(MaxNameUseBytes, MaxNameUseBytes), ct).AsSpan().IndexOf((byte)'/') >= 0;
        }
        catch (RefusalException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a deleted text run's characters may still be in the file, outside the content streams that held its
    /// glyphs: in a structure tree (alternate text, actual text, attributes), or in marked content that may carry
    /// /ActualText, /Alt or /E (a property list written in the content, or one of the page's /Properties).
    /// </summary>
    private static bool TextCopiesMayStay(PdfDocument doc, PdfPage page, PageContent content)
    {
        if (doc.Internals.Catalog.Elements["/StructTreeRoot"] is not null) return true;
        if (Resolve(EffectiveResources(page)?.Elements["/Properties"]) is PdfDictionary properties &&
            properties.Elements.Values.Select(Resolve).OfType<PdfDictionary>()
                .Any(p => p.Elements.ContainsKey("/ActualText") || p.Elements.ContainsKey("/Alt") || p.Elements.ContainsKey("/E")))
            return true;
        return content.Bytes.Any(b => b.AsSpan().IndexOf("<<"u8) >= 0);
    }

    /// <summary>
    /// Whether what an edit took off the page may still be in the file outside the objects it removed, whatever they
    /// are: in a page thumbnail; in private application data (/PieceInfo, on the page, its page tree nodes or a removed
    /// object: Illustrator and others keep a whole editable copy of the artwork there); in a structure tree (alternate and
    /// actual text describe the content, and structure elements refer to it); in metadata or associated files of the page
    /// or of a removed object (/Metadata, /AF), in a removed image's alternates (/Alternates) or JBIG2 globals (shared
    /// symbol bitmaps, /DecodeParms /JBIG2Globals).
    /// </summary>
    private static bool RetainedElsewhere(PdfDocument doc, PdfPage page, List<PdfObject> removed)
    {
        if (page.Elements["/Thumb"] is not null || page.Elements["/StructParents"] is not null) return true;
        if (page.Elements["/Metadata"] is not null || page.Elements["/AF"] is not null) return true;
        if (doc.Internals.Catalog.Elements["/StructTreeRoot"] is not null) return true;
        if (PdfTreeWalk.SelfAndAncestors(page).Any(node => node.Elements["/PieceInfo"] is not null)) return true;
        return removed.OfType<PdfDictionary>().Any(o =>
            o.Elements["/PieceInfo"] is not null || o.Elements["/StructParent"] is not null || o.Elements["/Metadata"] is not null
            || o.Elements["/AF"] is not null || o.Elements["/Alternates"] is not null || HasJbig2Globals(o));

        static bool HasJbig2Globals(PdfDictionary o) => Resolve(o.Elements["/DecodeParms"]) switch
        {
            PdfDictionary d => d.Elements["/JBIG2Globals"] is not null,
            PdfArray a => a.Elements.Any(e => (Resolve(e) as PdfDictionary)?.Elements["/JBIG2Globals"] is not null),
            _ => false,
        };
    }

    /// <summary>
    /// Whether any of <paramref name="objects"/>, or any indirect object they refer to directly (from their own
    /// entries, through direct dictionaries and arrays only), is still reachable from the document's catalog or
    /// information dictionary (what PDFsharp writes; it leaves out objects nothing refers to): an object the removed ones
    /// share with anything else stays in the file. So does an identical copy of a removed stream under another object
    /// number (pages imported or merged twice keep one each): a reachable stream with the same stored bytes (length and
    /// SHA-256) is one, whatever its dictionary holds: the bytes, not the keys around them, are what stays in the file.
    /// True too when the document is too large to tell, a removed stream is larger than
    /// <see cref="MaxDigestStreamBytes"/>, or the bytes to compare pass <see cref="MaxDigestBytes"/>.
    /// </summary>
    internal static bool StillReferenced(PdfDocument doc, List<PdfObject> objects, CancellationToken ct)
    {
        if (objects.Count == 0) return false;
        var targets = new HashSet<PdfObject>(objects, ReferenceEqualityComparer.Instance);
        var visits = 0;

        // The removed streams' digests, by stored length.
        var copies = new Dictionary<long, List<byte[]>>();
        long digested = 0;
        byte[]? Digest(byte[] raw)
        {
            ct.ThrowIfCancellationRequested();
            if (raw.LongLength > MaxDigestStreamBytes || (digested += raw.LongLength) > MaxDigestBytes) return null;
            return SHA256.HashData(raw);
        }
        foreach (var o in objects)
        {
            if (o is not PdfDictionary { Stream: not null } removedStream) continue;
            var raw = removedStream.Stream.Value ?? [];
            if (Digest(raw) is not { } digest) return true;
            if (!copies.TryGetValue(raw.LongLength, out var list)) copies[raw.LongLength] = list = [];
            list.Add(digest);
            // The edit is made on PDFium's save of the source, which Flate-encodes a stream the source stored
            // unfiltered; a copy of those bytes under a filter of its own is kept as stored. Its decoded bytes count too.
            if (FiltersOf(removedStream) is not [{ Name: "/FlateDecode", Parms: null } flate]) continue;
            byte[] plain;
            try
            {
                var budget = new DecodeBudget(MaxDigestStreamBytes, MaxDigestStreamBytes);
                plain = ReadAll(OpenChain(raw, [flate], new StreamMeter(budget, ct)), raw.LongLength, MaxDigestStreamBytes);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                return true; // not decoded within the limit: it may stay
            }
            if (plain.Length == 0) continue;
            if (Digest(plain) is not { } plainDigest) return true;
            if (!copies.TryGetValue(plain.LongLength, out list)) copies[plain.LongLength] = list = [];
            list.Add(plainDigest);
        }

        // What the removed objects refer to directly.
        var direct = new Stack<PdfItem>();
        foreach (var o in objects)
            switch (o)
            {
                case PdfDictionary d:
                    foreach (var v in d.Elements.Values) if (v is not null) direct.Push(v);
                    break;
                case PdfArray a:
                    foreach (var v in a.Elements) if (v is not null) direct.Push(v);
                    break;
            }
        while (direct.Count > 0)
        {
            if (++visits > MaxReachabilityItems) return true;
            switch (direct.Pop())
            {
                case PdfReference r:
                    if (r.Value is { } referenced) targets.Add(referenced);
                    break;
                case PdfDictionary d:
                    foreach (var v in d.Elements.Values) if (v is not null) direct.Push(v);
                    break;
                case PdfArray a:
                    foreach (var v in a.Elements) if (v is not null) direct.Push(v);
                    break;
            }
        }

        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<PdfItem>();
        pending.Push(doc.Internals.Catalog);
        pending.Push(doc.Info);
        while (pending.Count > 0)
        {
            if (++visits > MaxReachabilityItems) return true;
            if ((visits & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (Resolve(pending.Pop()) is not PdfObject item || !seen.Add(item)) continue;
            if (targets.Contains(item)) return true;
            if (item is PdfDictionary { Stream.Value: { } stored } && copies.TryGetValue(stored.LongLength, out var candidates))
            {
                if (Digest(stored) is not { } digest) return true;
                if (candidates.Any(c => c.AsSpan().SequenceEqual(digest))) return true;
            }
            switch (item)
            {
                case PdfDictionary d:
                    foreach (var v in d.Elements.Values)
                        if (v is not null) pending.Push(v);
                    break;
                case PdfArray a:
                    foreach (var v in a.Elements)
                        if (v is not null) pending.Push(v);
                    break;
            }
        }
        return false;
    }

    /// <summary>Pairs of dictionaries compared by identity.</summary>
    private sealed class PairComparer : IEqualityComparer<(PdfDictionary, PdfDictionary)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((PdfDictionary, PdfDictionary) x, (PdfDictionary, PdfDictionary) y) =>
            ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((PdfDictionary, PdfDictionary) obj) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Item1),
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Item2));
    }
}
