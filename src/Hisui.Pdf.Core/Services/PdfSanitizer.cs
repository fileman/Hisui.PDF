using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Inspection and removal of hidden information. Both work on the whole object graph reachable from the trailer, walked
/// once without recursion (<see cref="Graph"/>: every dictionary and array, each once, direct nesting capped at
/// <see cref="PdfTreeWalk.MaxDepth"/>), so a looping /Kids, /Next, /Parent or outline chain ends where it closes and a
/// category is found wherever the file keeps it, not only where it is expected. Removal unlinks what a category owns,
/// then drops every remaining reference to it from any dictionary or array (<see cref="Sweep"/>: a structure tree, an
/// /IRT, a popup's /Parent), and rewrites the file in full: PDFsharp writes only what is reachable, so nothing removed
/// is left in the bytes. The output is then inspected again and a category counts as removed only when none is left.
/// </summary>
internal sealed class PdfSanitizer(IPdfFormService forms) : IPdfSanitizer
{
    public Task<HiddenInfoReport> InspectAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() => Inspect(pdf, ct), ct);
    }

    public Task<SanitizeResult> SanitizeAsync(byte[] pdf, SanitizeOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(async () =>
        {
            var before = Inspect(pdf, ct);
            if (before.IsEncrypted)
                throw new SanitizeRefusedException(SanitizeRefusal.Encrypted,
                    "The document is encrypted with permission restrictions: it can't be rewritten without its permissions password.");
            // PDFsharp's writer reads /Info as a dictionary when it opens a file for changes, and fails on anything else.
            if (before.InfoDamaged)
                throw new SanitizeRefusedException(SanitizeRefusal.InfoDamaged,
                    "The document information entry (/Info) of this file is damaged (it is not a dictionary): the file can't be rewritten.");
            var chosen = options.Remove;
            var input = pdf;
            if (chosen.Contains(HiddenInfoCategory.FormFields) && options.Forms == FormFieldRemoval.Flatten)
            {
                // Values into the page; what is left goes below. The form service reads wrong-typed field entries as
                // absent; PDFsharp's own getters it still goes through (page boxes, a widget's appearance) can throw.
                try { input = await forms.FlattenFieldsAsync(input, names: null, ct); }
                catch (InvalidCastException ex)
                {
                    throw new SanitizeRefusedException(SanitizeRefusal.FormsNotFlattenable,
                        "The form fields of this file have entries of the wrong type and can't be flattened: remove the fields and their values instead.", ex);
                }
            }
            ct.ThrowIfCancellationRequested();

            byte[] output;
            // The first /ID is the file's permanent identifier: a copy without metadata must not be linkable to its
            // source. The fresh one carries nothing of the source, so the output's inspection does not count it.
            var freshId = chosen.Contains(HiddenInfoCategory.Metadata) ? NewDocumentId() : null;
            using (var stream = new MemoryStream(input, writable: false))
            using (var doc = OpenForChanges(stream)) // compacts: unreferenced objects go here
            {
                DropUnwritableInfo(doc.Info); // the save reads these
                var catalog = doc.Internals.Catalog;
                // The trailer is written back with every key it has, and what it refers to is kept: part of the graph.
                var trailer = TrailerOf(doc, forChanges: true);
                var graph = Graph.Walk([catalog, doc.Info], trailer);
                var doomed = new HashSet<PdfItem>(ReferenceEqualityComparer.Instance);
                foreach (var category in Enum.GetValues<HiddenInfoCategory>())
                {
                    if (!chosen.Contains(category)) continue;
                    ct.ThrowIfCancellationRequested();
                    Remove(category, doc, catalog, trailer, graph, doomed, ct);
                }
                Sweep(graph, doomed, ct);
                if (freshId is not null)
                {
                    doc.Internals.FirstDocumentID = freshId;
                    doc.Internals.SecondDocumentID = freshId;
                }
                ct.ThrowIfCancellationRequested();
                using var ms = new MemoryStream();
                doc.SaveStamped(ms);
                output = ms.ToArray();
            }

            var after = Inspect(output, ct, freshId);
            var outcomes = new Dictionary<HiddenInfoCategory, SanitizeOutcome>();
            foreach (var category in Enum.GetValues<HiddenInfoCategory>())
            {
                var was = before[category];
                var left = after[category];
                var none = was.Count == 0 && !was.Incomplete;
                outcomes[category] =
                    !was.CanRemove ? (none ? SanitizeOutcome.NothingFound : SanitizeOutcome.NotSupported) // can't be chosen
                    : !chosen.Contains(category) && category != HiddenInfoCategory.UnreferencedData ? SanitizeOutcome.NotSelected
                    : left.Count > 0 || left.Incomplete ? SanitizeOutcome.PartlyRemoved
                    : none ? SanitizeOutcome.NothingFound
                    // Pages cut to their visible area: what was drawn outside it shows nowhere, but its drawing
                    // operators are still in the content streams.
                    : category == HiddenInfoCategory.OutsideVisibleArea ? SanitizeOutcome.PartlyRemoved
                    : SanitizeOutcome.Removed;
            }
            return new SanitizeResult(output, before, after, outcomes);
        }, ct);
    }

    /// <summary>The file opened for changes. PDFsharp's reader casts some entries while it opens a file for changes (a
    /// page-tree node's /Type read as a name, PdfPages.GetKids; an inherited page box's numbers): a value of another type
    /// there is a damaged structure it can't rewrite, said as such rather than as a cast failure.</summary>
    private static PdfDocument OpenForChanges(Stream stream)
    {
        try { return PdfReader.Open(stream, PdfDocumentOpenMode.Modify); }
        catch (InvalidCastException ex)
        {
            throw new SanitizeRefusedException(SanitizeRefusal.StructureDamaged,
                "This file's structure is damaged (an entry of the wrong type): it can't be rewritten, so nothing was removed.", ex);
        }
    }

    // ── Inspection ──────────────────────────────────────────────────────────

    /// <param name="freshId">The first /ID a removal of metadata just issued: not counted (it is no source's).</param>
    /// <param name="trailerOf">How the trailer is read (<see cref="TrailerOf"/>); a test stands in a reader that
    /// fails, as it would if PDFsharp's internals changed.</param>
    internal static HiddenInfoReport Inspect(byte[] pdf, CancellationToken ct, string? freshId = null, Func<PdfDocument, PdfDictionary?>? trailerOf = null)
    {
        using var stream = new MemoryStream(pdf, writable: false);
        using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import); // no compaction: unreferenced objects stay countable
        var all = doc.Internals.GetAllObjects(); // before anything below can add one (a missing /Info is created on access)
        var trailer = (trailerOf ?? (d => TrailerOf(d, forChanges: false)))(doc);
        var catalog = doc.Internals.Catalog;
        var info = TryInfo(doc); // when it is no dictionary, what it holds counts as an object nothing refers to
        var roots = new List<PdfItem> { catalog };
        if (info is not null) roots.Add(info);
        // A file with permissions only (empty open password) keeps its /Encrypt dictionary: referenced by the trailer.
        var encrypted = Name(doc.SecurityHandler, "/Filter").Length > 0;
        if (encrypted) roots.Add(doc.SecurityHandler);
        var graph = Graph.Walk(roots, trailer);
        ct.ThrowIfCancellationRequested();

        var findings = new List<HiddenInfoFinding>();
        foreach (var category in Enum.GetValues<HiddenInfoCategory>())
        {
            ct.ThrowIfCancellationRequested();
            var details = new List<string>();
            var incomplete = false;
            var count = Count(category, doc, info, catalog, trailer, graph, all, pdf, freshId, details, ref incomplete, ct);
            findings.Add(new HiddenInfoFinding(category, count, details.Take(HiddenInfoFinding.MaxDetails).ToList())
            {
                Incomplete = graph.Incomplete || incomplete,
            });
        }
        return new HiddenInfoReport(findings)
        {
            IsEncrypted = encrypted, XfaScript = Xfa(catalog) is { } xfa && XfaScript(xfa) != false, InfoDamaged = info is null,
        };
    }

    /// <param name="incomplete">Set when a walk for this category stopped at a bound before its end.</param>
    private static int Count(HiddenInfoCategory category, PdfDocument doc, PdfDocumentInformation? info, PdfCatalog catalog, PdfDictionary? trailer,
        Graph graph, PdfObject[] all, byte[] pdf, string? freshId, List<string> details, ref bool incomplete, CancellationToken ct)
    {
        switch (category)
        {
            case HiddenInfoCategory.Metadata:
            {
                var count = 0;
                // The file identifier: the same in every copy saved from this file, so it links them to each other.
                if (doc.Internals.FirstDocumentID is { Length: > 0 } id && id != freshId)
                {
                    count++;
                    details.Add("ID");
                }
                // Trailer entries other than the file structure's (a checksum, a tracking string, a reference): written
                // back with the file, so they link a copy to its source as the /ID does. Unread, the trailer is unknown.
                if (trailer is null)
                {
                    count++;
                    details.Add("trailer: " + ImageMetadata.NotChecked);
                }
                else
                    foreach (var key in trailer.Elements.Keys)
                        if (!IsStructuralTrailerKey(trailer, key))
                        {
                            count++;
                            details.Add($"trailer: {key[1..]}");
                        }
                foreach (var key in info?.Elements.Keys.ToList() ?? [])
                {
                    var value = Text(info!.Elements[key]);
                    if (key is "/Producer" or "/Creator" && IsWriterValue(value)) continue; // written by every save
                    count++;
                    details.Add($"{key[1..]}: {Shorten(value)}");
                }
                var documentXmp = Resolve(catalog.Elements["/Metadata"]) as PdfDictionary;
                foreach (var xmp in XmpStreams(graph))
                {
                    if (ReferenceEquals(xmp, documentXmp) && IsWriterXmp(xmp)) continue;
                    count++;
                    details.Add(ReferenceEquals(xmp, documentXmp) ? "XMP (document)" : "XMP (object)");
                }
                foreach (var (_, kinds, _) in ImagesWithMetadata(graph, ct))
                {
                    count++;
                    details.Add($"image: {string.Join(" ", kinds)}");
                }
                foreach (var detail in UncheckedContent(graph, ct))
                {
                    count++;
                    details.Add(detail);
                }
                return count;
            }
            case HiddenInfoCategory.JavaScriptAndActions:
            {
                var kept = KeptNavigation(graph);
                var count = 0;
                foreach (var d in graph.Dictionaries)
                {
                    if (IsAction(d))
                    {
                        if (kept.Contains(d)) continue;
                        count++;
                        details.Add(Name(d, "/S") is { Length: > 0 } s ? s.TrimStart('/') : "action");
                    }
                    else if (d.Elements.ContainsKey("/JS"))
                    {
                        count++;
                        details.Add("JS");
                    }
                    if (d.Elements.ContainsKey("/OnInstantiate"))
                    {
                        count++;
                        details.Add("3D script");
                    }
                }
                if (catalog.Elements["/OpenAction"] is { } open && Resolve(open) is not PdfDictionary)
                {
                    count++; // a destination to open at, not an action dictionary
                    details.Add("OpenAction");
                }
                if (Xfa(catalog) is { } xfa && XfaScript(xfa) is var script && script != false)
                {
                    count++; // removed with the form fields only (see Remove)
                    details.Add(script == true ? "XFA script" : "XFA (not checked)");
                }
                return count;
            }
            case HiddenInfoCategory.EmbeddedFiles:
            {
                var (streams, names) = EmbeddedFileStreams(graph);
                details.AddRange(names);
                var af = graph.Dictionaries.Count(d => d.Elements.ContainsKey("/AF"));
                if (af > 0) details.Add($"AF ×{af}");
                var collection = catalog.Elements.ContainsKey("/Collection") ? 1 : 0;
                if (collection > 0) details.Add("Collection");
                return streams.Count + af + collection;
            }
            case HiddenInfoCategory.Annotations:
            {
                var comments = graph.Dictionaries.Select(graph.AnnotationKind).Where(s => s is not null and not "/Widget" and not "/Link").ToList();
                details.AddRange(comments.GroupBy(s => s).Select(g => $"{g.Key![1..]} ×{g.Count()}"));
                return comments.Count;
            }
            case HiddenInfoCategory.FormFields:
            {
                var widgets = graph.Dictionaries.Where(d => graph.AnnotationKind(d) == "/Widget").ToList();
                foreach (var w in widgets) details.Add(FieldName(w));
                var count = widgets.Count;
                if (catalog.Elements.ContainsKey("/AcroForm") && widgets.Count == 0)
                {
                    count++;
                    details.Add("AcroForm");
                }
                if (Xfa(catalog) is not null)
                {
                    count++;
                    details.Add("XFA");
                }
                if (catalog.Elements.ContainsKey("/Perms"))
                {
                    count++; // DocMDP / UR3: the certifying or usage-rights signature (signer, time, certificate)
                    details.Add("Perms");
                }
                if (catalog.Elements.ContainsKey("/DSS"))
                {
                    count++; // PAdES-LTV validation data: the signers' certificates (name, e-mail, ID numbers), OCSP, CRLs
                    details.Add("DSS");
                }
                return count;
            }
            case HiddenInfoCategory.HiddenLayers:
            {
                var hidden = HiddenLayers(catalog);
                details.AddRange(hidden.Select(o => Shorten(Text(o.Elements["/Name"]))));
                return hidden.Count;
            }
            case HiddenInfoCategory.OutsideVisibleArea:
            {
                var pages = CroppedPages(catalog, graph, out var capped);
                incomplete |= capped;
                foreach (var (_, media, crop) in pages)
                    details.Add($"{crop.Width:0.#}×{crop.Height:0.#} of {media.Width:0.#}×{media.Height:0.#} pt");
                return pages.Count;
            }
            case HiddenInfoCategory.Thumbnails:
                return graph.Dictionaries.Count(d => d.Elements.ContainsKey("/Thumb"));
            case HiddenInfoCategory.PrivateData:
            {
                var owners = graph.Dictionaries.Where(d => d.Elements.ContainsKey("/PieceInfo")).ToList();
                foreach (var o in owners)
                    if (Resolve(o.Elements["/PieceInfo"]) is PdfDictionary piece) details.AddRange(piece.Elements.Keys.Select(k => k[1..]));
                return owners.Count;
            }
            case HiddenInfoCategory.Bookmarks:
            {
                var items = graph.Dictionaries.Where(IsOutlineItem).ToList();
                foreach (var i in items) details.Add(Shorten(Text(i.Elements["/Title"])));
                return items.Count + (items.Count == 0 && catalog.Elements.ContainsKey("/Outlines") ? 1 : 0);
            }
            case HiddenInfoCategory.Links:
            {
                var links = graph.Dictionaries.Where(d => graph.AnnotationKind(d) == "/Link").ToList();
                foreach (var l in links)
                    details.Add(Resolve(l.Elements["/A"]) is PdfDictionary a && Name(a, "/S") == "/URI" ? Shorten(Text(a.Elements["/URI"])) : "→");
                return links.Count;
            }
            case HiddenInfoCategory.UnreferencedData:
            {
                var unreferenced = all.Count(o => !graph.Reaches(o) && !Structural(o));
                var sections = Math.Max(0, Occurrences(pdf, "startxref"u8) - 1);
                if (unreferenced > 0) details.Add($"objects ×{unreferenced}");
                if (sections > 0) details.Add($"xref sections +{sections}");
                return unreferenced + sections;
            }
            default:
                return 0;
        }
    }

    // ── Removal ─────────────────────────────────────────────────────────────

    private static void Remove(HiddenInfoCategory category, PdfDocument doc, PdfCatalog catalog, PdfDictionary? trailer, Graph graph,
        HashSet<PdfItem> doomed, CancellationToken ct)
    {
        switch (category)
        {
            case HiddenInfoCategory.Metadata:
                doc.Info.Elements.Clear(); // the writer adds back only its own /Producer and /Creator
                foreach (var xmp in XmpStreams(graph)) doomed.Add(xmp);
                foreach (var d in graph.Dictionaries) d.Elements.Remove("/Metadata");
                // The trailer keeps only the file structure's entries; what the others referred to goes with them. An
                // unread trailer (null) is left as it is, and the inspection of the output says so.
                if (trailer is not null)
                    foreach (var key in trailer.Elements.Keys.ToList())
                        if (!IsStructuralTrailerKey(trailer, key)) trailer.Elements.Remove(key);
                // Camera and editor metadata inside JPEG data, removed without re-encoding; images with other filters
                // or JPEG 2000, and inline images, are left as they are, and the inspection of the output still finds them.
                foreach (var (image, _, strippable) in ImagesWithMetadata(graph, ct))
                    if (strippable && ImageMetadata.StripJpeg(image.Stream!.Value) is { } stripped) image.Stream.Value = stripped;
                break; // the /ID: see SanitizeAsync
            case HiddenInfoCategory.JavaScriptAndActions:
            {
                var kept = KeptNavigation(graph);
                foreach (var d in graph.Dictionaries)
                    if (IsAction(d) && !kept.Contains(d)) doomed.Add(d);
                catalog.Elements.Remove("/OpenAction");
                (Resolve(catalog.Elements["/Names"]) as PdfDictionary)?.Elements.Remove("/JavaScript");
                // An XFA form's scripts are part of the form: the form goes with the form fields only, so a script in it
                // is still found in the output and the outcome says so.
                foreach (var d in graph.Dictionaries)
                {
                    d.Elements.Remove("/AA");
                    d.Elements.Remove("/JS"); // a script anywhere else: its text goes
                    d.Elements.Remove("/OnInstantiate"); // a 3D stream's script
                    foreach (var key in new[] { "/A", "/PA" })
                    {
                        // Only an action: /A is also a structure element's attributes and a measure's area formats.
                        if (Resolve(d.Elements[key]) is not PdfDictionary a || !IsAction(a)) continue;
                        if (kept.Contains(a) && IsLinkOrOutline(graph, d)) a.Elements.Remove("/Next");
                        else d.Elements.Remove(key);
                    }
                }
                break;
            }
            case HiddenInfoCategory.EmbeddedFiles:
            {
                var (streams, _) = EmbeddedFileStreams(graph);
                doomed.UnionWith(streams);
                (Resolve(catalog.Elements["/Names"]) as PdfDictionary)?.Elements.Remove("/EmbeddedFiles");
                catalog.Elements.Remove("/Collection");
                foreach (var d in graph.Dictionaries)
                {
                    d.Elements.Remove("/AF");
                    if (d.Elements.ContainsKey("/EF")) { d.Elements.Remove("/EF"); d.Elements.Remove("/RF"); }
                    if (graph.AnnotationKind(d) == "/FileAttachment") doomed.Add(d);
                }
                break;
            }
            case HiddenInfoCategory.Annotations:
                foreach (var d in graph.Dictionaries)
                    if (graph.AnnotationKind(d) is { } s && s is not "/Widget" and not "/Link") doomed.Add(d);
                break;
            case HiddenInfoCategory.FormFields:
                foreach (var d in graph.Dictionaries)
                    if (graph.AnnotationKind(d) == "/Widget") doomed.Add(d);
                catalog.Elements.Remove("/AcroForm");
                catalog.Elements.Remove("/NeedsRendering");
                catalog.Elements.Remove("/Perms"); // points at the signature dictionaries of the fields removed
                // The removed signatures' validation data; the certificate, OCSP and CRL streams go with it, also where
                // something else refers to them.
                if (Resolve(catalog.Elements["/DSS"]) is PdfDictionary dss)
                {
                    doomed.Add(dss);
                    foreach (var key in new[] { "/Certs", "/OCSPs", "/CRLs" })
                        foreach (var s in Dictionaries(dss.Elements[key])) doomed.Add(s);
                }
                catalog.Elements.Remove("/DSS");
                break;
            case HiddenInfoCategory.OutsideVisibleArea:
                // Each page cut down to what a viewer shows. What was drawn outside is then shown by nothing; its
                // operators stay in the content stream (deleting them means rewriting content streams).
                foreach (var (page, _, crop) in CroppedPages(catalog, graph, out _))
                {
                    page.Elements["/MediaBox"] = crop.ToArray(doc);
                    page.Elements["/CropBox"] = crop.ToArray(doc);
                }
                break;
            case HiddenInfoCategory.Thumbnails:
                foreach (var d in graph.Dictionaries)
                {
                    if (Resolve(d.Elements["/Thumb"]) is PdfDictionary thumb) doomed.Add(thumb);
                    d.Elements.Remove("/Thumb");
                }
                break;
            case HiddenInfoCategory.PrivateData:
                foreach (var d in graph.Dictionaries)
                {
                    if (Resolve(d.Elements["/PieceInfo"]) is PdfDictionary piece) doomed.Add(piece);
                    d.Elements.Remove("/PieceInfo");
                }
                break;
            case HiddenInfoCategory.Bookmarks:
                foreach (var d in graph.Dictionaries)
                    if (IsOutlineItem(d)) doomed.Add(d);
                if (Resolve(catalog.Elements["/Outlines"]) is PdfDictionary root) doomed.Add(root);
                catalog.Elements.Remove("/Outlines");
                if (Name(catalog, "/PageMode") == "/UseOutlines") catalog.Elements.Remove("/PageMode");
                break;
            case HiddenInfoCategory.Links:
                foreach (var d in graph.Dictionaries)
                    if (graph.AnnotationKind(d) == "/Link") doomed.Add(d);
                break;
            // HiddenLayers: reported only. UnreferencedData: the rewrite drops it.
        }
    }

    /// <summary>Drops every reference to a doomed object from every dictionary and array of <paramref name="graph"/>
    /// (the trailer included), and the /Annots arrays left empty. Linear in the size of the graph, and cancellable.</summary>
    private static void Sweep(Graph graph, HashSet<PdfItem> doomed, CancellationToken ct)
    {
        if (doomed.Count == 0) return;
        foreach (var d in graph.Dictionaries)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var key in d.Elements.Keys.ToList())
                if (Resolve(d.Elements[key]) is { } value && doomed.Contains(value)) d.Elements.Remove(key);
        }
        foreach (var a in graph.Arrays)
        {
            ct.ThrowIfCancellationRequested();
            RemoveWhere(a, item => Resolve(item) is { } value && doomed.Contains(value));
        }
        foreach (var d in graph.Dictionaries)
            if (Resolve(d.Elements["/Annots"]) is PdfArray { Elements.Count: 0 }) d.Elements.Remove("/Annots");
    }

    /// <summary>Drops the items of <paramref name="array"/> that <paramref name="drop"/> picks, in one pass: removing them
    /// one at a time shifts the rest each time, quadratic in a long array (an /Annots of a hostile file); returns how
    /// many went.</summary>
    internal static int RemoveWhere(PdfArray array, Func<PdfItem?, bool> drop)
    {
        var kept = new List<PdfItem>(array.Elements.Count);
        foreach (var item in array.Elements)
            if (!drop(item)) kept.Add(item);
        var removed = array.Elements.Count - kept.Count;
        if (removed == 0) return 0;
        array.Elements.Clear();
        foreach (var item in kept) array.Elements.Add(item);
        return removed;
    }

    // ── The object graph ────────────────────────────────────────────────────

    /// <summary>Every dictionary and array reachable from some roots, each once (by identity), walked with an explicit
    /// stack: references are followed once, so loops end; direct nesting deeper than <see cref="PdfTreeWalk.MaxDepth"/>
    /// is not entered and marks the walk <see cref="Incomplete"/>.</summary>
    private sealed class Graph
    {
        private readonly HashSet<PdfItem> _seen = new(ReferenceEqualityComparer.Instance);
        // Indirect objects reached, by their reference: PDFsharp swaps an object for a typed one under the same
        // reference when a typed accessor (Catalog, Info) first reads it, so an instance taken earlier is not the one met.
        private readonly HashSet<PdfReference> _references = new(ReferenceEqualityComparer.Instance);
        public List<PdfDictionary> Dictionaries { get; } = [];
        public List<PdfArray> Arrays { get; } = [];
        public bool Incomplete { get; private set; }

        /// <summary>Whether the indirect object <paramref name="o"/> was reached.</summary>
        public bool Reaches(PdfObject o) => o.Reference is { } r && _references.Contains(r);

        private Dictionary<PdfDictionary, string>? _annotations;

        /// <summary>The kind of annotation <paramref name="d"/> is ("/Text", "/Link", "/Widget"…), or null when it is
        /// none. Found by structure, not by what it claims to be: every dictionary in an /Annots array and every one with
        /// a /Rect is an annotation (a viewer draws it as one). A /Subtype that is no known annotation name (missing,
        /// mistyped, a string, a number) makes it <see cref="UnknownAnnotation"/>, or a widget when it has a field's /FT
        /// or /Parent: counted and removed like the rest, never let through as nothing.</summary>
        public string? AnnotationKind(PdfDictionary d)
        {
            _annotations ??= FindAnnotations();
            return _annotations.TryGetValue(d, out var kind) ? kind : null;
        }

        private Dictionary<PdfDictionary, string> FindAnnotations()
        {
            var result = new Dictionary<PdfDictionary, string>(ReferenceEqualityComparer.Instance);
            foreach (var d in Dictionaries)
            {
                if (d.Elements.ContainsKey("/Rect")) result.TryAdd(d, KindOf(d));
                if (Resolve(d.Elements["/Annots"]) is PdfArray annots)
                    foreach (var item in annots.Elements)
                        if (Resolve(item) is PdfDictionary a) result.TryAdd(a, KindOf(a));
            }
            return result;

            static string KindOf(PdfDictionary d) =>
                Name(d, "/Subtype") is var s && AnnotationSubtypes.Contains(s) ? s
                : d.Elements.ContainsKey("/FT") || d.Elements.ContainsKey("/Parent") ? "/Widget"
                : UnknownAnnotation;
        }

        /// <param name="trailer">The file's trailer, or null when it could not be read: itself part of the graph (it is
        /// written with the file), and its entries are roots, except /Root, /Info and /Encrypt, which come in through
        /// <paramref name="roots"/> when they are what they should be.</param>
        public static Graph Walk(IEnumerable<PdfItem> roots, PdfDictionary? trailer)
        {
            var graph = new Graph();
            var stack = new Stack<(PdfItem Item, int Depth)>();
            foreach (var root in roots) stack.Push((root, 0));
            if (trailer is not null && graph._seen.Add(trailer))
            {
                graph.Dictionaries.Add(trailer);
                if (trailer.Reference is { } own) graph._references.Add(own); // a cross-reference stream
                foreach (var (key, value) in trailer.Elements)
                    if (value is not null && key is not ("/Root" or "/Info" or "/Encrypt")) stack.Push((value, 1));
            }
            while (stack.Count > 0)
            {
                var (item, depth) = stack.Pop();
                if (item is PdfReference reference)
                {
                    if (reference.Value is not { } value) continue;
                    item = value;
                }
                if (item is PdfObject { IsIndirect: true }) depth = 0;
                if (item is not (PdfDictionary or PdfArray)) continue;
                if (depth > PdfTreeWalk.MaxDepth)
                {
                    graph.Incomplete = true;
                    continue;
                }
                if (!graph._seen.Add(item)) continue;
                if (item is PdfObject { Reference: { } own }) graph._references.Add(own);
                if (item is PdfDictionary d)
                {
                    graph.Dictionaries.Add(d);
                    foreach (var child in d.Elements.Values)
                        if (child is not null) stack.Push((child, depth + 1));
                }
                else
                {
                    var a = (PdfArray)item;
                    graph.Arrays.Add(a);
                    foreach (var child in a.Elements)
                        if (child is not null) stack.Push((child, depth + 1));
                }
            }
            return graph;
        }
    }

    // ── What belongs to which category ──────────────────────────────────────

    private static readonly HashSet<string> AnnotationSubtypes =
    [
        "/Text", "/Link", "/FreeText", "/Line", "/Square", "/Circle", "/Polygon", "/PolyLine", "/Highlight", "/Underline",
        "/Squiggly", "/StrikeOut", "/Caret", "/Stamp", "/Ink", "/Popup", "/FileAttachment", "/Sound", "/Movie", "/Screen",
        "/Widget", "/PrinterMark", "/TrapNet", "/Watermark", "/3D", "/Redact", "/Projection", "/RichMedia",
    ];

    private static readonly HashSet<string> ActionTypes =
    [
        "/GoTo", "/GoToR", "/GoToE", "/GoToDp", "/Launch", "/Thread", "/URI", "/Sound", "/Movie", "/Hide", "/Named",
        "/SubmitForm", "/ResetForm", "/ImportData", "/SetOCGState", "/Rendition", "/Trans", "/GoTo3DView", "/JavaScript",
        "/RichMediaExecute",
    ];

    // Navigation a link or a bookmark keeps (they belong to the Links and Bookmarks categories).
    private static readonly HashSet<string> NavigationTypes = ["/GoTo", "/GoToR", "/URI", "/Named"];

    /// <summary>The kind of an annotation whose /Subtype is no annotation name this app knows (see
    /// <see cref="Graph.AnnotationKind"/>): a comment as far as the categories go.</summary>
    private const string UnknownAnnotation = "/Unknown";

    private static bool IsAction(PdfDictionary d) =>
        ActionTypes.Contains(Name(d, "/S")) || (Name(d, "/Type") == "/Action" && d.Elements.ContainsKey("/S"));

    private static bool IsOutlineItem(PdfDictionary d) => d.Elements.ContainsKey("/Title") && d.Elements.ContainsKey("/Parent");

    private static bool IsLinkOrOutline(Graph graph, PdfDictionary d) => graph.AnnotationKind(d) == "/Link" || IsOutlineItem(d);

    /// <summary>The navigation actions (go to, URI, named) held by links and bookmarks: not JavaScript or actions.</summary>
    private static HashSet<PdfDictionary> KeptNavigation(Graph graph)
    {
        var kept = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var d in graph.Dictionaries)
        {
            if (!IsLinkOrOutline(graph, d)) continue;
            foreach (var key in new[] { "/A", "/PA" })
                if (Resolve(d.Elements[key]) is PdfDictionary a && NavigationTypes.Contains(Name(a, "/S"))) kept.Add(a);
        }
        return kept;
    }

    private static HashSet<PdfDictionary> XmpStreams(Graph graph)
    {
        var result = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var d in graph.Dictionaries)
        {
            if (Resolve(d.Elements["/Metadata"]) is PdfDictionary m) result.Add(m);
            if (Name(d, "/Type") == "/Metadata" && d.Stream is not null) result.Add(d);
        }
        return result;
    }

    /// <summary>The embedded file streams (by /EF of any file specification, or typed /EmbeddedFile) and their names.</summary>
    private static (HashSet<PdfDictionary> Streams, List<string> Names) EmbeddedFileStreams(Graph graph)
    {
        var streams = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var names = new List<string>();
        foreach (var d in graph.Dictionaries)
        {
            if (Name(d, "/Type") == "/EmbeddedFile") streams.Add(d);
            if (Resolve(d.Elements["/EF"]) is not PdfDictionary ef) continue;
            var added = false;
            foreach (var value in ef.Elements.Values)
                if (Resolve(value) is PdfDictionary s) added |= streams.Add(s);
            if (added) names.Add(Shorten(Text(d.Elements["/UF"]) is { Length: > 0 } uf ? uf : Text(d.Elements["/F"])));
        }
        return (streams, names);
    }

    private static PdfItem? Xfa(PdfCatalog catalog) =>
        (Resolve(catalog.Elements["/AcroForm"]) as PdfDictionary)?.Elements["/XFA"];

    /// <summary>Whether an XFA form (a stream, or an array of name/stream pairs) has a script element: true, false, or
    /// null when a part can't be read within <see cref="MaxScannedBytes"/> (a filter other than Flate, or more data).</summary>
    private static bool? XfaScript(PdfItem xfa)
    {
        IEnumerable<PdfItem?> parts = Resolve(xfa) is PdfArray array ? array.Elements : [xfa];
        var unknown = false;
        foreach (var part in parts)
        {
            if (Resolve(part) is not PdfDictionary { Stream: not null } stream) continue;
            switch (Scan(stream, MaxScannedBytes, ["<script"u8.ToArray(), ":script"u8.ToArray()]))
            {
                case true: return true;
                case null: unknown = true; break;
            }
        }
        return unknown ? null : false;
    }

    /// <summary>The optional content groups the default configuration hides.</summary>
    private static List<PdfDictionary> HiddenLayers(PdfCatalog catalog)
    {
        var result = new List<PdfDictionary>();
        if (Resolve(catalog.Elements["/OCProperties"]) is not PdfDictionary props) return result;
        var groups = Dictionaries(props.Elements["/OCGs"]);
        var config = Resolve(props.Elements["/D"]) as PdfDictionary;
        var on = new HashSet<PdfDictionary>(Dictionaries(config?.Elements["/ON"]), ReferenceEqualityComparer.Instance);
        var off = new HashSet<PdfDictionary>(Dictionaries(config?.Elements["/OFF"]), ReferenceEqualityComparer.Instance);
        var baseOff = config is not null && Name(config, "/BaseState") == "/OFF";
        foreach (var g in groups.Distinct(ReferenceEqualityComparer.Instance).Cast<PdfDictionary>())
            if (baseOff ? !on.Contains(g) : off.Contains(g)) result.Add(g);
        return result;
    }

    private static List<PdfDictionary> Dictionaries(PdfItem? array) =>
        Resolve(array) is PdfArray a ? a.Elements.Select(Resolve).OfType<PdfDictionary>().ToList() : [];

    private static string FieldName(PdfDictionary widget)
    {
        foreach (var node in PdfTreeWalk.SelfAndAncestors(widget))
            if (Text(node.Elements["/T"]) is { Length: > 0 } t) return Shorten(t);
        return "—";
    }

    /// <summary>Object streams, cross-reference streams and the linearization dictionary are file structure, not data.</summary>
    private static bool Structural(PdfObject o) =>
        o is PdfDictionary d && (Name(d, "/Type") is "/ObjStm" or "/XRef" || d.Elements.ContainsKey("/Linearized"));

    /// <summary>The image streams whose encoded data carries metadata (<see cref="ImageMetadata"/>), with its kinds, and
    /// whether it can be removed here: a JPEG with no other filter. A JPEG under other filters, or JPEG 2000, is found
    /// but kept; one whose data can't be read within bounds, or a JPEG that can't be walked to its end, counts as found
    /// ("not checked"), so its removal is never reported as complete. So does an image whose /Filter can't be read
    /// (neither a name nor an array of names, direct or indirect): what its data holds is unknown.</summary>
    private static List<(PdfDictionary Image, List<string> Kinds, bool Strippable)> ImagesWithMetadata(Graph graph, CancellationToken ct)
    {
        var result = new List<(PdfDictionary, List<string>, bool)>();
        foreach (var d in graph.Dictionaries)
        {
            if (d.Stream is null) continue;
            ct.ThrowIfCancellationRequested(); // each image can mean inflating up to MaxImageBytes
            var filters = Filters(d);
            if (filters.Count == 0) continue;
            if (filters.Contains(UnreadableFilter))
            {
                if (IsImage(d)) result.Add((d, [ImageMetadata.NotChecked], false));
                continue;
            }
            var codec = filters[^1];
            var jpeg = codec is "/DCTDecode" or "/DCT";
            if (!jpeg && codec != "/JPXDecode") continue;
            if (filters.Count == 1)
            {
                var kinds = jpeg ? ImageMetadata.InJpeg(d.Stream.Value) : ImageMetadata.InJpeg2000(d.Stream.Value);
                if (kinds.Count > 0) result.Add((d, kinds, jpeg));
                continue;
            }
            var data = Decoded(d, MaxImageBytes, skipLast: true);
            var found = data is null ? [ImageMetadata.NotChecked] : jpeg ? ImageMetadata.InJpeg(data) : ImageMetadata.InJpeg2000(data);
            if (found.Count > 0) result.Add((d, found, false));
        }
        return result;
    }

    /// <summary>An image XObject by structure: /Subtype /Image, or the /Width and /Height only images have.</summary>
    private static bool IsImage(PdfDictionary d) =>
        Name(d, "/Subtype") == "/Image" || (d.Elements.ContainsKey("/Width") && d.Elements.ContainsKey("/Height"));

    /// <summary>The content this app does not check for image metadata, one detail each: content that draws an inline
    /// JPEG or JPEG 2000 image (<see cref="ImageMetadata.HasJpegInlineImage"/>; never read or stripped here), and content
    /// it can't decode to tell (a filter other than Flate, or more than <see cref="MaxImageBytes"/>). Content by
    /// structure: a page's /Contents (its streams read as one, as a viewer does), every stream with a /BBox (form
    /// XObjects, tiling patterns, appearance streams) and every glyph procedure of a Type 3 font.</summary>
    private static List<string> UncheckedContent(Graph graph, CancellationToken ct)
    {
        var result = new List<string>();
        var seen = PdfTreeWalk.NewVisited();
        foreach (var d in graph.Dictionaries)
        {
            ct.ThrowIfCancellationRequested();
            switch (Resolve(d.Elements["/Contents"]))
            {
                case PdfDictionary { Stream: not null } s: Check([s]); break;
                case PdfArray a: Check(a.Elements.Select(Resolve).OfType<PdfDictionary>().Where(s => s.Stream is not null).ToList()); break;
            }
            if (d.Stream is not null && d.Elements.ContainsKey("/BBox")) Check([d]);
            if (Resolve(d.Elements["/CharProcs"]) is PdfDictionary procs)
                foreach (var proc in procs.Elements.Values)
                    if (Resolve(proc) is PdfDictionary { Stream: not null } p) Check([p]);
        }
        return result;

        void Check(List<PdfDictionary> streams)
        {
            if (streams.Count(seen.Add) == 0) return; // none, or all read already (content shared between pages)
            using var content = new MemoryStream();
            foreach (var s in streams)
            {
                ct.ThrowIfCancellationRequested();
                if (content.Length > MaxImageBytes || Decoded(s, MaxImageBytes) is not { } data)
                {
                    result.Add("content: " + ImageMetadata.NotChecked);
                    return;
                }
                content.Write(data);
                content.WriteByte((byte)' ');
            }
            if (ImageMetadata.HasJpegInlineImage(content.GetBuffer().AsSpan(0, (int)content.Length)))
                result.Add("inline image: " + ImageMetadata.NotChecked);
        }
    }

    /// <summary>The pages as a viewer finds them: every leaf of the page tree (a node with no /Kids array, whatever its
    /// /Type says; walked once per node, at most <see cref="PdfTreeWalk.MaxDepth"/> deep: <paramref name="capped"/> when
    /// the tree goes deeper), and any other dictionary typed /Page.</summary>
    private static List<PdfDictionary> Pages(PdfCatalog catalog, Graph graph, out bool capped)
    {
        capped = false;
        var result = new List<PdfDictionary>();
        var pages = PdfTreeWalk.NewVisited();
        var seen = PdfTreeWalk.NewVisited();
        var stack = new Stack<(PdfDictionary Node, int Depth)>();
        if (Resolve(catalog.Elements["/Pages"]) is PdfDictionary root) stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            if (depth > PdfTreeWalk.MaxDepth)
            {
                capped = true;
                continue;
            }
            if (!seen.Add(node)) continue;
            if (Resolve(node.Elements["/Kids"]) is PdfArray kids)
            {
                foreach (var kid in kids.Elements)
                    if (Resolve(kid) is PdfDictionary k) stack.Push((k, depth + 1));
            }
            else if (pages.Add(node)) result.Add(node);
        }
        foreach (var d in graph.Dictionaries)
            if (Name(d, "/Type") == "/Page" && pages.Add(d)) result.Add(d);
        return result;
    }

    /// <summary><paramref name="node"/> and its /Parent ancestors, nearest first, each once, at most
    /// <see cref="PdfTreeWalk.MaxDepth"/> of them (as <see cref="PdfTreeWalk.SelfAndAncestors"/>); <c>Capped</c> when the
    /// chain goes on past that.</summary>
    private static (List<PdfDictionary> Chain, bool Capped) SelfAndAncestors(PdfDictionary node)
    {
        var chain = new List<PdfDictionary>();
        var seen = PdfTreeWalk.NewVisited();
        for (PdfDictionary? d = node; d is not null && seen.Add(d); d = Resolve(d.Elements["/Parent"]) as PdfDictionary)
        {
            if (chain.Count == PdfTreeWalk.MaxDepth) return (chain, true);
            chain.Add(d);
        }
        return (chain, false);
    }

    /// <summary>The media box PDFium gives a page with none, or with one it can't read or that is empty: US Letter.</summary>
    private static readonly Box DefaultMediaBox = new(0, 0, 612, 792);

    /// <summary>Pages whose visible area (crop box, within the media box; inherited ones included) is smaller than the
    /// media box: what is drawn outside it is in the file but shown by no viewer. Boxes are read as PDFium, the app's
    /// renderer, reads them (CPDF_Page::UpdateDimensions): the nearest node that has the key decides; a missing, unreadable
    /// or empty media box is <see cref="DefaultMediaBox"/>; a missing, unreadable or empty crop box is no crop.
    /// <paramref name="capped"/> when the page tree or a /Parent chain was deeper than the walks follow: a page or a box
    /// may have been missed.</summary>
    private static List<(PdfDictionary Page, Box Media, Box Crop)> CroppedPages(PdfCatalog catalog, Graph graph, out bool capped)
    {
        var result = new List<(PdfDictionary, Box, Box)>();
        foreach (var d in Pages(catalog, graph, out capped))
        {
            bool mediaSeen = false, cropSeen = false;
            Box? media = null, crop = null;
            var (chain, chainCapped) = SelfAndAncestors(d);
            capped |= chainCapped;
            foreach (var node in chain)
            {
                if (!mediaSeen && node.Elements.ContainsKey("/MediaBox")) { mediaSeen = true; media = Box.Of(node.Elements["/MediaBox"]); }
                if (!cropSeen && node.Elements.ContainsKey("/CropBox")) { cropSeen = true; crop = Box.Of(node.Elements["/CropBox"]); }
            }
            var m = media is { IsEmpty: false } readable ? readable : DefaultMediaBox;
            if (crop is not { IsEmpty: false } c) continue;
            var visible = c.Within(m);
            if (visible.Width <= 0 || visible.Height <= 0) continue; // nothing shown at all: not this category's case
            if (visible.Left - m.Left > Tolerance || m.Right - visible.Right > Tolerance
                || visible.Bottom - m.Bottom > Tolerance || m.Top - visible.Top > Tolerance)
                result.Add((d, m, visible));
        }
        return result;
    }

    // Points: less than this is rounding, not hidden content.
    private const double Tolerance = 0.5;

    private readonly record struct Box(double Left, double Bottom, double Right, double Top)
    {
        public double Width => Right - Left;
        public double Height => Top - Bottom;

        /// <summary>No area (PDFium's CFX_FloatRect::IsEmpty).</summary>
        public bool IsEmpty => Width <= 0 || Height <= 0;

        /// <summary>The box <paramref name="item"/> holds, normalized, as PDFium reads it (CPDF_Array::GetRect): null when
        /// it is no array of four elements; an element that is no number (or not finite) is 0.</summary>
        public static Box? Of(PdfItem? item)
        {
            double[] v;
            // A file opened for changes holds the boxes PDFsharp copied down the page tree as its own PdfRectangle.
            if (Resolve(item) is PdfRectangle r) v = [r.X1, r.Y1, r.X2, r.Y2];
            else if (Resolve(item) is PdfArray { Elements.Count: 4 } a) v = a.Elements.Select(e => Number(e) ?? 0).ToArray();
            else return null;
            for (var i = 0; i < 4; i++)
                if (!double.IsFinite(v[i])) v[i] = 0;
            return new Box(Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]));
        }

        public Box Within(Box outer) =>
            new(Math.Max(Left, outer.Left), Math.Max(Bottom, outer.Bottom), Math.Min(Right, outer.Right), Math.Min(Top, outer.Top));

        public PdfArray ToArray(PdfDocument doc) =>
            new(doc, new PdfReal(Left), new PdfReal(Bottom), new PdfReal(Right), new PdfReal(Top));
    }

    // ── Writer-generated metadata ───────────────────────────────────────────

    /// <summary>A /Producer or /Creator value the writer puts in every file it saves: PDFsharp's name, followed by
    /// nothing or by this app's own stamp (another "Original:" producer is the source file's and counts).</summary>
    private static bool IsWriterValue(string value) =>
        value.StartsWith("PDFsharp", StringComparison.Ordinal) &&
        (!value.Contains("(Original:", StringComparison.Ordinal) || value.Contains("(Original: Hisui PDF", StringComparison.Ordinal));

    /// <summary>The XMP packet PDFsharp writes for a document with empty metadata, with its variable parts masked.</summary>
    private static readonly Lazy<string?> WriterXmpTemplate = new(() =>
    {
        try
        {
            using var doc = new PdfDocument();
            doc.AddPage();
            using var ms = new MemoryStream();
            doc.Save(ms);
            using var read = PdfReader.Open(new MemoryStream(ms.ToArray(), writable: false), PdfDocumentOpenMode.Import);
            return Resolve(read.Internals.Catalog.Elements["/Metadata"]) is PdfDictionary { Stream: { } s } && TryUnfiltered(s) is { } bytes
                ? MaskXmp(Encoding.UTF8.GetString(bytes))
                : null;
        }
        catch (Exception) { return null; }
    });

    /// <summary>True when <paramref name="xmp"/> is exactly the packet the writer generates from empty metadata (nothing
    /// in it but the writer's name, dates and fresh ids), so it carries nothing of the source.</summary>
    private static bool IsWriterXmp(PdfDictionary xmp)
    {
        if (Decoded(xmp, MaxXmpBytes) is not { } bytes) return false;
        return WriterXmpTemplate.Value is { } template && MaskXmp(Encoding.UTF8.GetString(bytes)) == template;
    }

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static string MaskXmp(string xmp)
    {
        try
        {
            xmp = Regex.Replace(xmp, "uuid:[0-9a-fA-F-]{36}", "uuid:*", RegexOptions.None, RegexTimeout);
            xmp = Regex.Replace(xmp, "<xmp:(CreateDate|ModifyDate)>[^<]*</xmp:(CreateDate|ModifyDate)>", "<xmp:$1>*</xmp:$1>", RegexOptions.None, RegexTimeout);
            return Regex.Replace(xmp, "<(pdf:Producer|xmp:CreatorTool)>([^<]*)</(pdf:Producer|xmp:CreatorTool)>",
                m => IsWriterValue(m.Groups[2].Value) ? $"<{m.Groups[1].Value}>*</{m.Groups[1].Value}>" : m.Value, RegexOptions.None, RegexTimeout);
        }
        catch (RegexMatchTimeoutException) { return "\0"; } // matches no template
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    // Every value is read through these: a reference resolved, and both forms of each simple type accepted, the direct
    // one (PdfName, PdfInteger, PdfString…) and the one PDFsharp makes of an indirect object (PdfNameObject,
    // PdfIntegerObject, PdfStringObject…). None throws on a value of another type (PDFsharp's typed getters do).

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    /// <summary>The name <paramref name="item"/> is ("/Name"), or "" when it is none or of another type.</summary>
    private static string NameOf(PdfItem? item) => Resolve(item) switch
    {
        PdfName n => n.Value,
        PdfNameObject n => n.Value,
        _ => "",
    };

    /// <summary>The name under <paramref name="key"/>, or "": a value can be an array where the spec allows it (a
    /// portfolio's /Sort /S) or anything at all in a hostile file, and one such value must not stop an inspection.</summary>
    private static string Name(PdfDictionary d, string key) => NameOf(d.Elements[key]);

    /// <summary>The number <paramref name="item"/> is, or null when it is none.</summary>
    private static double? Number(PdfItem? item) => Resolve(item) switch
    {
        PdfInteger n => n.Value,
        PdfLongInteger n => n.Value,
        PdfReal n => n.Value,
        PdfIntegerObject n => n.Value,
        PdfLongIntegerObject n => n.Value,
        PdfRealObject n => n.Value,
        _ => null,
    };

    private static string Text(PdfItem? item) => Resolve(item) switch
    {
        PdfString s => s.Value,
        PdfStringObject s => s.Value,
        PdfName n => n.Value.TrimStart('/'),
        PdfNameObject n => n.Value.TrimStart('/'),
        PdfItem other => other.ToString() ?? "",
        null => "",
    };

    /// <summary>The document information dictionary, or null when the trailer's /Info is no dictionary (an array, a
    /// number: a damaged or hostile file), which PDFsharp fails to cast on every access.</summary>
    private static PdfDocumentInformation? TryInfo(PdfDocument doc)
    {
        try { return doc.Info; }
        catch (InvalidCastException) { return null; }
    }

    /// <summary>PDFsharp's trailer (PdfDocument.Trailer, internal: PDFsharp has no public way to it). Null when it is not
    /// there any more (a PDFsharp update): the caller then reports the trailer as not checked.</summary>
    internal static readonly System.Reflection.PropertyInfo? TrailerProperty = typeof(PdfDocument).GetProperty(
        "Trailer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    /// <summary>
    /// The trailer of <paramref name="doc"/>, or null when PDFsharp's internals can't be read (then nothing of it is
    /// assumed). PDFsharp writes a classic trailer back with every key it has (PdfTrailer.WriteObject; only /Prev and
    /// /XRefStm go) and keeps every object it refers to; a cross-reference stream's dictionary, the trailer of such a file,
    /// is replaced at save by one with /Root, /Info, /Size and /ID only.
    /// <para>The trailer is read before the cross-reference sections it follows, so a reference in it to an object of an
    /// earlier section is a placeholder PDFsharp never links (it links /Root, /Info and /Encrypt only). It is linked here
    /// to the object read; in a file opened for changes the objects have been renumbered by then, so a placeholder can't
    /// be matched any more and goes (PDFsharp would write it pointing at whatever object took its number).</para>
    /// </summary>
    internal static PdfDictionary? TrailerOf(PdfDocument doc, bool forChanges)
    {
        PdfDictionary? trailer;
        try { trailer = TrailerProperty?.GetValue(doc) as PdfDictionary; }
        catch (Exception) { return null; } // reflection on another library's internals: any failure is "not read"
        if (trailer is null) return null;

        var stack = new Stack<(PdfItem Item, int Depth)>();
        stack.Push((trailer, 0));
        while (stack.Count > 0)
        {
            var (item, depth) = stack.Pop();
            if (depth > PdfTreeWalk.MaxDepth) continue; // the graph walk stops there too, and says so
            if (item is PdfDictionary d)
            {
                foreach (var key in d.Elements.Keys.ToList())
                {
                    if (depth == 0 && key is "/Root" or "/Info" or "/Encrypt") continue; // linked by PDFsharp
                    var value = d.Elements[key];
                    if (value is PdfReference { Value: null } placeholder)
                    {
                        if (Link(placeholder) is { } linked) d.Elements[key] = linked;
                        else d.Elements.Remove(key);
                    }
                    else if (value is PdfDictionary or PdfArray && value is PdfObject { IsIndirect: false }) stack.Push((value, depth + 1));
                }
            }
            else if (item is PdfArray a)
            {
                for (var i = 0; i < a.Elements.Count; i++)
                {
                    var value = a.Elements[i];
                    if (value is PdfReference { Value: null } placeholder) a.Elements[i] = Link(placeholder) ?? (PdfItem)PdfNull.Value;
                    else if (value is PdfDictionary or PdfArray && value is PdfObject { IsIndirect: false }) stack.Push((value, depth + 1));
                }
            }
        }
        return trailer;

        PdfReference? Link(PdfReference placeholder) => forChanges ? null : doc.Internals.GetObject(placeholder.ObjectID)?.Reference;
    }

    // The trailer entries that describe the file's structure (ISO 32000-1, 7.5.5 and, for a cross-reference stream's
    // dictionary, 7.5.8.2 and 7.3.8.2): anything else in a trailer is data the file carries.
    private static readonly HashSet<string> TrailerKeys = ["/Size", "/Prev", "/Root", "/Encrypt", "/Info", "/ID", "/XRefStm"];
    private static readonly HashSet<string> CrossReferenceStreamKeys =
        ["/Type", "/Index", "/W", "/Length", "/Filter", "/DecodeParms", "/F", "/FFilter", "/FDecodeParms", "/DL"];

    private static bool IsStructuralTrailerKey(PdfDictionary trailer, string key) =>
        TrailerKeys.Contains(key) || (trailer.Stream is not null && CrossReferenceStreamKeys.Contains(key));

    /// <summary>Drops the entries of <paramref name="info"/> PDFsharp can't read: every save writes an XMP packet from the
    /// text entries (read as strings) and the dates, and throws on a value of any other type. Such a value is no valid
    /// metadata, so it goes rather than stop the removal of what was chosen; it is never kept by mistake.</summary>
    private static void DropUnwritableInfo(PdfDocumentInformation info)
    {
        foreach (var key in info.Elements.Keys.ToList())
        {
            var value = Resolve(info.Elements[key]);
            var readable = key switch
            {
                "/CreationDate" or "/ModDate" => value is PdfDate or PdfString or PdfStringObject,
                "/Title" or "/Author" or "/Subject" or "/Keywords" or "/Creator" or "/Producer" =>
                    value is PdfString or PdfStringObject or PdfName or PdfNameObject,
                _ => true,
            };
            if (!readable) info.Elements.Remove(key);
        }
    }

    /// <summary>16 random bytes as a raw string, as PDFsharp keeps an /ID. Never starting with FE FF: read back, that
    /// prefix would make it a UTF-16 string, no longer equal to the value set.</summary>
    private static string NewDocumentId()
    {
        while (true)
        {
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            if (bytes[0] != 0xFE || bytes[1] != 0xFF) return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 60 ? line : line[..59] + "…";
    }

    private static byte[]? TryUnfiltered(PdfDictionary.PdfStream stream)
    {
        try { return stream.UnfilteredValue; }
        catch (Exception) { return null; } // a filter PDFsharp can't undo
    }

    // Bounds on what an inspection decompresses: a small stream can inflate to gigabytes.
    private const int MaxXmpBytes = 64 * 1024;
    private const int MaxImageBytes = 16 * 1024 * 1024;
    private const long MaxScannedBytes = 64L * 1024 * 1024;

    /// <summary>A /Filter entry that is no name (direct or indirect): its data can't be decoded or checked.</summary>
    private const string UnreadableFilter = "?";

    /// <summary>The names of a stream's /Filter (one name or an array, direct or indirect), in order; empty when it has
    /// none (or null); <see cref="UnreadableFilter"/> for an entry of another type, so the data counts as unchecked,
    /// never as unfiltered.</summary>
    private static List<string> Filters(PdfDictionary d) => Resolve(d.Elements["/Filter"]) switch
    {
        null or PdfNull or PdfNullObject => [],
        PdfArray a => a.Elements.Select(e => NameOf(e) is { Length: > 0 } n ? n : UnreadableFilter).ToList(),
        var single => [NameOf(single) is { Length: > 0 } n ? n : UnreadableFilter],
    };

    private static bool IsFlate(string filter) => filter is "/FlateDecode" or "/Fl";

    /// <summary>The decoded data of <paramref name="d"/> (all but the last filter with <paramref name="skipLast"/>), when
    /// every filter undone is Flate without parameters and the result is at most <paramref name="cap"/> bytes; null
    /// otherwise. Never holds more than about twice the cap.</summary>
    private static byte[]? Decoded(PdfDictionary d, int cap, bool skipLast = false)
    {
        if (d.Stream is not { } stream) return null;
        var filters = Filters(d);
        if (skipLast) filters.RemoveAt(filters.Count - 1);
        if (filters.Count > 0 && (d.Elements.ContainsKey("/DecodeParms") || !filters.All(IsFlate))) return null;
        var data = stream.Value;
        if (data.Length > cap && filters.Count == 0) return null;
        foreach (var _ in filters)
        {
            using var output = new MemoryStream();
            if (Inflate(data, output, cap) != true) return null;
            data = output.ToArray();
        }
        return data;
    }

    /// <summary>Whether any of <paramref name="needles"/> is in the decoded data of <paramref name="d"/>, read in chunks
    /// (memory stays small): null when the filters are not Flate only, or the data is damaged or longer than
    /// <paramref name="cap"/>.</summary>
    private static bool? Scan(PdfDictionary d, long cap, byte[][] needles)
    {
        if (d.Stream is not { } stream) return null;
        var filters = Filters(d);
        if (d.Elements.ContainsKey("/DecodeParms") || !filters.All(IsFlate) || filters.Count > 1) return null;
        if (filters.Count == 0) return needles.Any(n => stream.Value.AsSpan().IndexOf(n) >= 0);
        var keep = needles.Max(n => n.Length) - 1;
        var buffer = new byte[64 * 1024 + keep];
        var carried = 0;
        long total = 0;
        try
        {
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(stream.Value, writable: false), System.IO.Compression.CompressionMode.Decompress);
            int read;
            while ((read = z.Read(buffer, carried, buffer.Length - carried)) > 0)
            {
                total += read;
                if (total > cap) return null;
                var window = buffer.AsSpan(0, carried + read);
                foreach (var n in needles)
                    if (window.IndexOf(n) >= 0) return true;
                carried = Math.Min(keep, window.Length);
                window[^carried..].CopyTo(buffer);
            }
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return null; }
    }

    /// <summary>Inflates <paramref name="data"/> into <paramref name="output"/>: true when it all fits in
    /// <paramref name="cap"/> bytes, false when it is longer (stopped there), null when it is damaged.</summary>
    private static bool? Inflate(byte[] data, Stream output, long cap)
    {
        try
        {
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(data, writable: false), System.IO.Compression.CompressionMode.Decompress);
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = z.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > cap) return false;
                output.Write(buffer, 0, read);
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return null; }
    }

    private static int Occurrences(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        var count = 0;
        for (var at = haystack.IndexOf(needle); at >= 0; at = haystack.IndexOf(needle))
        {
            count++;
            haystack = haystack[(at + needle.Length)..];
        }
        return count;
    }
}
