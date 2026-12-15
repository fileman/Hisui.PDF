using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Structural page operations built on PDFsharp page import. Each operation opens its inputs in
/// <see cref="PdfDocumentOpenMode.Import"/>, copies the wanted pages into a fresh document and saves
/// it to a byte buffer. Work runs on the thread pool.
/// </summary>
internal sealed class PdfPageService : IPdfPageService
{
    public Task<int> GetPageCountAsync(byte[] pdf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(
            () =>
            {
                using var doc = OpenImport(pdf);
                return doc.PageCount;
            },
            cancellationToken);
    }

    public Task<byte[]> MergeAsync(IReadOnlyList<byte[]> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return Task.Run(
            () =>
            {
                using var output = new PdfDocument();
                foreach (var bytes in documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var input = OpenImport(bytes);
                    if (output.PageCount == 0) output.Info.CopyFrom(input.Info);
                    for (var i = 0; i < input.PageCount; i++)
                        AddPageSafe(output, input.Pages[i]);
                }

                return Save(output);
            },
            cancellationToken);
    }

    public Task<byte[]> ExtractPagesAsync(byte[] pdf, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(pageIndices);
        return Task.Run(
            () =>
            {
                using var input = OpenImport(pdf);
                using var output = new PdfDocument();
                output.Info.CopyFrom(input.Info);
                foreach (var index in pageIndices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (index < 0 || index >= input.PageCount)
                        throw new ArgumentOutOfRangeException(
                            nameof(pageIndices), $"Page index {index} is out of range (0..{input.PageCount - 1}).");
                    AddPageSafe(output, input.Pages[index]);
                }

                return Save(output);
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<byte[]>> SplitEveryAsync(byte[] pdf, int pagesPerChunk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pagesPerChunk);
        return Task.Run<IReadOnlyList<byte[]>>(
            () =>
            {
                using var input = OpenImport(pdf);
                var chunks = new List<byte[]>();
                for (var start = 0; start < input.PageCount; start += pagesPerChunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var output = new PdfDocument();
                    output.Info.CopyFrom(input.Info);
                    var end = Math.Min(start + pagesPerChunk, input.PageCount);
                    for (var i = start; i < end; i++)
                        AddPageSafe(output, input.Pages[i]);
                    chunks.Add(Save(output));
                }

                return chunks;
            },
            cancellationToken);
    }

    public Task<byte[]> BuildFromSessionAsync(PdfDocumentSession session, CancellationToken cancellationToken = default) =>
        BuildAsync(session, applyCrops: true, cancellationToken);

    public Task<byte[]> BuildUncroppedAsync(PdfDocumentSession session, CancellationToken cancellationToken = default) =>
        BuildAsync(session, applyCrops: false, cancellationToken);

    private static Task<byte[]> BuildAsync(PdfDocumentSession session, bool applyCrops, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Task.Run(
            () =>
            {
                // The working document is one file as it is (its own pages, in order, unrotated): hand back those
                // bytes verbatim. Rewriting them would break every digital signature in the file for nothing.
                if (session.UnchangedSingleSource(ignoreCrops: !applyCrops) is { } unchanged) return unchanged;

                // One source, every page exactly once: edit it in place. Keeps everything page import loses —
                // tags (structure tree), XMP metadata, output intents, outline, links, JavaScript, attachments.
                if (TryBuildInPlace(session, applyCrops) is { } inPlace) return inPlace;

                return BuildByImport(session, session.Pages, applyCrops, wholeDocument: true, cancellationToken);
            },
            cancellationToken);
    }

    public Task<byte[]> BuildPagesAsync(PdfDocumentSession session, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(pageIndices);
        if (pageIndices.Count == 0) throw new ArgumentException("No pages.", nameof(pageIndices));
        var pages = new List<PdfPageRef>(pageIndices.Count);
        foreach (var index in pageIndices)
        {
            if ((uint)index >= (uint)session.Pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndices), $"Page index {index} is out of range (0..{session.Pages.Count - 1}).");
            pages.Add(session.Pages[index]);
        }
        if (pages.DistinctBy(p => (p.SourceDocumentId, p.SourcePageIndex)).Count() != pages.Count)
            throw new ArgumentException("A page is listed twice.", nameof(pageIndices));
        // Every source of the session (earlier copies too): the copied fields' new names must be new to all of them.
        var sources = session.SourceIds.ToDictionary(id => id, session.GetSource);
        return Task.Run(() => BuildByImport(session, pages, applyCrops: false, wholeDocument: false, cancellationToken, sources), cancellationToken);
    }

    /// <summary>
    /// Imports <paramref name="pages"/> (each source page at most once) into a new document. Internal links between
    /// them are kept; links to pages left out go inert. <paramref name="wholeDocument"/>: the session's page labels and
    /// its sources' outlines come along. <paramref name="copyOf"/> (the session's sources, by id): the pages are a copy
    /// to be added to that session, so their form fields become fields of their own (see <see cref="IsolateFormFields"/>).
    /// </summary>
    private static byte[] BuildByImport(PdfDocumentSession session, IReadOnlyList<PdfPageRef> pages, bool applyCrops,
        bool wholeDocument, CancellationToken cancellationToken, IReadOnlyDictionary<int, byte[]>? copyOf = null)
    {
        // Open each source document once and reuse it across all of its page refs.
        var importers = new Dictionary<int, PdfDocument>();
        // Page import drops the catalog's /AcroForm and with it the calculation order (/CO): its fields are tagged in
        // each source before the import, so the copies are found by identity afterwards (never by name).
        var calcKey = "/HisuiCalcOrder" + Guid.NewGuid().ToString("N");
        var calcRank = 0;
        try
        {
            using var output = new PdfDocument();
            var placed = new Dictionary<(int Source, int Page), PdfPage>(); // output page of each source page
            var pendingLinks = new List<(PdfPage Page, int AnnotIndex, int Source, int TargetPage)>();
            foreach (var pageRef in pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!importers.TryGetValue(pageRef.SourceDocumentId, out var source))
                {
                    source = OpenImport(session.GetSource(pageRef.SourceDocumentId));
                    importers[pageRef.SourceDocumentId] = source;
                    PdfFormService.MarkCalculationOrder(source, calcKey, ref calcRank);
                }

                if (output.PageCount == 0) output.Info.CopyFrom(source.Info); // metadata of the first page's document
                // Internal links point at page objects of the source: detach them before the import (which would
                // otherwise drag the target pages along) and re-point them at the output pages afterwards.
                var links = DetachInternalLinks(source, source.Pages[pageRef.SourcePageIndex]);
                var added = AddPageSafe(output, source.Pages[pageRef.SourcePageIndex]);
                if (pageRef.Rotation != PageRotation.None)
                    added.Rotate = (added.Rotate + (int)pageRef.Rotation) % 360;
                if (applyCrops && pageRef.Crop is { } crop) WriteCropBox(added, crop);
                placed.TryAdd((pageRef.SourceDocumentId, pageRef.SourcePageIndex), added);
                foreach (var (annot, target) in links) pendingLinks.Add((added, annot, pageRef.SourceDocumentId, target));
            }
            if (wholeDocument && session.PageLabels.Count > 0) WritePageLabels(output, session.PageLabels);

            foreach (var (page, annot, sourceId, target) in pendingLinks)
                if (page.Elements.GetArray("/Annots") is { } annots && annot < annots.Elements.Count &&
                    OutlineIO.Resolve(annots.Elements[annot]) is PdfDictionary link)
                {
                    // A target page left out of the output leaves the link inert.
                    if (placed.TryGetValue((sourceId, target), out var to))
                        link.Elements["/Dest"] = new PdfArray(output, to.Reference!, new PdfName("/Fit"));
                }

            // Outline: each source's bookmarks, in order of first appearance, re-targeted at the output pages.
            var outline = new List<PdfBookmark>();
            if (wholeDocument)
                foreach (var id in pages.Select(p => p.SourceDocumentId).Distinct())
                    outline.AddRange(Retarget(OutlineIO.Read(importers[id]), id));
            var flatPages = outline.Count == 0 ? [] : placed.Values.ToList();
            if (outline.Count > 0)
                OutlineIO.Write(output, outline, i => i >= 0 && i < flatPages.Count ? flatPages[i] : null);

            // Attached files (the catalog's /EmbeddedFiles) of every source with a page in the document: page import
            // leaves them behind, and the attachments panel lists them as the document's.
            if (wholeDocument)
                EmbeddedFileTree.CopyInto(output, pages.Select(p => p.SourceDocumentId).Distinct()
                    .SelectMany(id => EmbeddedFileTree.Entries(importers[id], cancellationToken)).ToList(),
                    EmbeddedFileTree.MaxCopyBytes, cancellationToken);

            IReadOnlyDictionary<string, string?>? renames = null;
            if (copyOf is not null)
                renames = IsolateFormFields(output, () => RootFieldNames(copyOf, importers, cancellationToken));

            return Save(output, calcRank > 0 ? calcKey : null, renames);

            // Bookmark page indices become indices into placed.Values (insertion order = output order).
            IEnumerable<PdfBookmark> Retarget(IEnumerable<PdfBookmark> items, int sourceId) => items.Select(b =>
            {
                var index = -1;
                if (b.PageIndex >= 0 && placed.TryGetValue((sourceId, b.PageIndex), out var target))
                    index = placed.Values.ToList().IndexOf(target);
                return new PdfBookmark(b.Title, index, Retarget(b.Children, sourceId).ToList());
            });
        }
        finally
        {
            foreach (var importer in importers.Values)
                importer.Dispose();
        }
    }

    /// <summary>The fast path: a single source whose pages each appear once (reordered, rotated, cropped and relabelled
    /// at most).</summary>
    private static byte[]? TryBuildInPlace(PdfDocumentSession session, bool applyCrops)
    {
        if (session.Pages.Count == 0 || session.Pages.Select(p => p.SourceDocumentId).Distinct().Count() != 1) return null;
        var sourceId = session.Pages[0].SourceDocumentId;
        var source = session.GetSource(sourceId);
        var order = session.Pages.Select(p => p.SourcePageIndex).ToList();
        try
        {
            using var stream = new MemoryStream(source, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Modify);
            if (order.Count != doc.PageCount || order.Distinct().Count() != order.Count) return null;
            var current = Enumerable.Range(0, doc.PageCount).ToList();
            for (var target = 0; target < order.Count; target++)
            {
                var at = current.IndexOf(order[target]);
                if (at == target) continue;
                doc.Pages.MovePage(at, target);
                current.RemoveAt(at);
                current.Insert(target, order[target]);
            }
            for (var i = 0; i < session.Pages.Count; i++)
            {
                if (session.Pages[i].Rotation != PageRotation.None)
                    doc.Pages[i].Rotate = (doc.Pages[i].Rotate + (int)session.Pages[i].Rotation) % 360;
                if (applyCrops && session.Pages[i].Crop is { } crop) WriteCropBox(doc.Pages[i], crop);
            }
            // The file's own /PageLabels stay while the labels are the ones it was opened with (nothing to rewrite).
            if (!session.PageLabelsUnchangedFor(sourceId)) WritePageLabels(doc, session.PageLabels);

            using var output = new MemoryStream();
            doc.SaveStamped(output);
            return output.ToArray();
        }
        catch (Exception)
        {
            return null; // unusual structure: fall back to the page-import path
        }
    }

    public Task<(int PageCount, IReadOnlyList<PageLabelRange> Labels)> ReadPageCountAndLabelsAsync(byte[] pdf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(
            () =>
            {
                using var doc = OpenImport(pdf);
                return (doc.PageCount, ReadPageLabels(doc));
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<SourcePageGeometry>> GetPageGeometryAsync(byte[] pdf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<IReadOnlyList<SourcePageGeometry>>(
            () =>
            {
                using var doc = OpenImport(pdf);
                var result = new List<SourcePageGeometry>(doc.PageCount);
                for (var i = 0; i < doc.PageCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = doc.Pages[i];
                    var media = MediaBoxOf(page);
                    var visible = InheritedBox(page, "/CropBox")?.Intersect(media) ?? media; // a degenerate crop box is ignored, as PDFium does
                    result.Add(new SourcePageGeometry(media, visible, InheritedRotate(page)));
                }
                return result;
            },
            cancellationToken);
    }

    public Task<byte[]> CreateBlankPageAsync(double width, double height, CancellationToken cancellationToken = default)
    {
        // PDF's own limits for a page side (1/72" to 200").
        if (!(width >= 3 && width <= 14400)) throw new ArgumentOutOfRangeException(nameof(width));
        if (!(height >= 3 && height <= 14400)) throw new ArgumentOutOfRangeException(nameof(height));
        return Task.Run(
            () =>
            {
                using var doc = new PdfDocument();
                var page = doc.AddPage();
                page.Elements["/MediaBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(Math.Round(width, 3)), new PdfReal(Math.Round(height, 3)));
                return Save(doc);
            },
            cancellationToken);
    }

    // ── Page boxes ───────────────────────────────────────────────────────────

    // A page with no MediaBox anywhere up its tree is US Letter for viewers (the pre-1.3 default).
    private static readonly PageBox Letter = new(0, 0, 612, 792);

    private static PageBox MediaBoxOf(PdfPage page) => InheritedBox(page, "/MediaBox") is { Width: > 0, Height: > 0 } m ? m : Letter;

    /// <summary>Writes <paramref name="crop"/>, clipped to the page's MediaBox, as its /CropBox; a crop outside the
    /// MediaBox (or thinner than <see cref="PageCrop.MinSide"/>) leaves the page as it is.</summary>
    private static void WriteCropBox(PdfPage page, PageBox crop)
    {
        if (crop.Intersect(MediaBoxOf(page)) is not { } box || box.Width < PageCrop.MinSide || box.Height < PageCrop.MinSide) return;
        page.Elements["/CropBox"] = new PdfArray(page.Owner,
            new PdfReal(Math.Round(box.X1, 3)), new PdfReal(Math.Round(box.Y1, 3)),
            new PdfReal(Math.Round(box.X2, 3)), new PdfReal(Math.Round(box.Y2, 3)));
    }

    /// <summary>A rectangle from the page or its ancestors, read from the raw dictionaries: PDFsharp's box getters write
    /// a box onto pages that lack one.</summary>
    private static PageBox? InheritedBox(PdfDictionary? node, string key)
    {
        for (var guard = 0; node is not null && guard < 32; guard++)
        {
            switch (OutlineIO.Resolve(node.Elements[key]))
            {
                case PdfRectangle r: return PageBox.FromCorners(r.X1, r.Y1, r.X2, r.Y2);
                case PdfArray { Elements.Count: 4 } a
                    when Number(a.Elements[0]) is { } x1 && Number(a.Elements[1]) is { } y1 && Number(a.Elements[2]) is { } x2 && Number(a.Elements[3]) is { } y2:
                    return PageBox.FromCorners(x1, y1, x2, y2);
            }
            node = OutlineIO.Resolve(node.Elements["/Parent"]) as PdfDictionary;
        }
        return null;
    }

    private static int InheritedRotate(PdfDictionary? node)
    {
        for (var guard = 0; node is not null && guard < 32; guard++)
        {
            if (Number(node.Elements["/Rotate"]) is { } rotate) return (((int)Math.Round(rotate) % 360) + 360) % 360;
            node = OutlineIO.Resolve(node.Elements["/Parent"]) as PdfDictionary;
        }
        return 0;
    }

    private static double? Number(PdfItem? item) => OutlineIO.Resolve(item) switch
    {
        PdfInteger i => i.Value,
        PdfReal r => r.Value,
        PdfIntegerObject i => i.Value,
        PdfRealObject r => r.Value,
        _ => null,
    };

    // ── Page labels ──────────────────────────────────────────────────────────

    /// <summary>The catalog's /PageLabels number tree as ranges, normalized for the document's page count. Labels are
    /// cosmetic: a malformed tree reads as none (plain numbers) rather than failing the open, and each node is visited
    /// once (a /Kids loop or a node shared between branches can't make the walk run away).</summary>
    private static IReadOnlyList<PageLabelRange> ReadPageLabels(PdfDocument doc)
    {
        try
        {
            if (OutlineIO.Resolve(doc.Internals.Catalog.Elements["/PageLabels"]) is not PdfDictionary root) return [];
            var ranges = new List<PageLabelRange>();
            var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<PdfDictionary>();
            pending.Push(root);
            while (pending.Count > 0 && visited.Count < MaxLabelTreeNodes)
            {
                var node = pending.Pop();
                if (!visited.Add(node)) continue;
                if (OutlineIO.Resolve(node.Elements["/Nums"]) is PdfArray nums)
                    for (var i = 0; i + 1 < nums.Elements.Count; i += 2)
                        if (Number(nums.Elements[i]) is { } start && start >= 0 && start < int.MaxValue &&
                            OutlineIO.Resolve(nums.Elements[i + 1]) is PdfDictionary range)
                            ranges.Add(new PageLabelRange((int)start, StyleOf(range), PrefixOf(range), FirstNumberOf(range)));
                if (OutlineIO.Resolve(node.Elements["/Kids"]) is PdfArray kids)
                    for (var k = kids.Elements.Count - 1; k >= 0; k--) // pushed in reverse: kids are walked in order
                        if (OutlineIO.Resolve(kids.Elements[k]) is PdfDictionary child && !visited.Contains(child)) pending.Push(child);
            }
            return PageLabelRanges.Normalize(ranges, doc.PageCount);
        }
        catch (Exception)
        {
            return [];
        }

        static PageLabelStyle StyleOf(PdfDictionary range) => (OutlineIO.Resolve(range.Elements["/S"]) as PdfName)?.Value switch
        {
            "/D" => PageLabelStyle.Decimal,
            "/R" => PageLabelStyle.RomanUpper,
            "/r" => PageLabelStyle.RomanLower,
            "/A" => PageLabelStyle.LettersUpper,
            "/a" => PageLabelStyle.LettersLower,
            _ => PageLabelStyle.None,
        };

        // Cut to PageLabelRanges.MaxPrefixLength (not inside a surrogate pair): every page carries its label.
        static string PrefixOf(PdfDictionary range)
        {
            var prefix = OutlineIO.Resolve(range.Elements["/P"]) switch
            {
                PdfString s => s.Value,
                PdfStringObject s => s.Value,
                _ => "",
            };
            if (prefix.Length <= PageLabelRanges.MaxPrefixLength) return prefix;
            var length = PageLabelRanges.MaxPrefixLength;
            if (char.IsHighSurrogate(prefix[length - 1])) length--;
            return prefix[..length];
        }

        // Outside 1..int.MaxValue (a broken /St) counts as 1, like no /St at all.
        static int FirstNumberOf(PdfDictionary range) =>
            Number(range.Elements["/St"]) is { } first && first >= 1 && first < int.MaxValue ? (int)first : 1;
    }

    // A label tree has one node per few hundred pages; anything near this is not a real one.
    private const int MaxLabelTreeNodes = 100_000;

    /// <summary>Writes <paramref name="labels"/> as the catalog's /PageLabels (a flat number tree); none removes it.</summary>
    private static void WritePageLabels(PdfDocument doc, IReadOnlyList<PageLabelRange> labels)
    {
        var catalog = doc.Internals.Catalog;
        if (labels.Count == 0)
        {
            catalog.Elements.Remove("/PageLabels");
            return;
        }
        var nums = new PdfArray(doc);
        foreach (var range in labels)
        {
            var entry = new PdfDictionary(doc);
            var style = range.Style switch
            {
                PageLabelStyle.Decimal => "/D",
                PageLabelStyle.RomanUpper => "/R",
                PageLabelStyle.RomanLower => "/r",
                PageLabelStyle.LettersUpper => "/A",
                PageLabelStyle.LettersLower => "/a",
                _ => null,
            };
            if (style is not null) entry.Elements.SetName("/S", style);
            if (range.Prefix.Length > 0)
                entry.Elements["/P"] = new PdfString(range.Prefix, range.Prefix.All(c => c < 128) ? PdfStringEncoding.PDFDocEncoding : PdfStringEncoding.Unicode);
            if (range.FirstNumber != 1) entry.Elements.SetInteger("/St", range.FirstNumber);
            nums.Elements.Add(new PdfInteger(range.StartIndex));
            nums.Elements.Add(entry);
        }
        var tree = new PdfDictionary(doc);
        tree.Elements["/Nums"] = nums;
        catalog.Elements["/PageLabels"] = tree;
    }

    // ── Form fields of a copy ────────────────────────────────────────────────

    /// <summary>
    /// Makes the form fields on <paramref name="copy"/>'s pages fields of their own. Two root fields with one fully
    /// qualified name are one field to the PDF specification (ISO 32000-1 12.7.3.2: one value), so each root field gets a
    /// new name, unused by every root field in <paramref name="takenNames"/> (read only when the copy has widgets) and by
    /// the other copied roots: "Name" becomes "Name_2" (or _3 …), an unnamed root "Field_2". A field whose widgets span
    /// other pages keeps only the widgets on the copied pages: its /Kids lose the rest (and with them anything pointing
    /// at a page not in the copy). A /Parent loop is cut where it closes. Returns the renames of named roots (old name to
    /// new; null where two roots had one name).
    /// </summary>
    private static Dictionary<string, string?> IsolateFormFields(PdfDocument copy, Func<HashSet<string>> takenNames)
    {
        var renames = new Dictionary<string, string?>(StringComparer.Ordinal);
        var widgets = new List<PdfDictionary>();
        foreach (var page in copy.Pages)
            if (OutlineIO.Resolve(page.Elements["/Annots"]) is PdfArray annots)
                foreach (var item in annots.Elements)
                    if (OutlineIO.Resolve(item) is PdfDictionary a && NameOf(a.Elements["/Subtype"]) == "/Widget") widgets.Add(a);
        if (widgets.Count == 0) return renames;

        // The widgets and every field above them: all the field tree the copy keeps.
        var kept = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var roots = new List<PdfDictionary>();
        foreach (var widget in widgets)
        {
            if (!kept.Add(widget)) continue;
            var chain = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance) { widget };
            var node = widget;
            while (true)
            {
                if (OutlineIO.Resolve(node.Elements["/Parent"]) is not PdfDictionary parent)
                {
                    roots.Add(node);
                    break;
                }
                if (chain.Contains(parent))
                {
                    node.Elements.Remove("/Parent"); // a loop: this node becomes the root
                    roots.Add(node);
                    break;
                }
                if (!kept.Add(parent)) break; // reached from another widget: the rest is known
                chain.Add(parent);
                node = parent;
            }
        }
        foreach (var node in kept)
            if (OutlineIO.Resolve(node.Elements["/Kids"]) is PdfArray kids)
            {
                // A check box or radio field's /Opt holds one export value per kid (ISO 32000-1 12.7.4.2.4): it loses
                // the same entries, so each kept widget keeps its own value. Not when a kept widget names its on state
                // by its position in /Kids (/0, /1 …, as Acrobat writes them): that name indexes the original /Opt.
                var opt = OutlineIO.Resolve(node.Elements["/Opt"]) is PdfArray o && o.Elements.Count == kids.Elements.Count &&
                          PdfTreeWalk.SelfAndAncestors(node).Select(f => NameOf(f.Elements["/FT"])).FirstOrDefault(ft => ft is not null) == "/Btn" &&
                          !kids.Elements.Select(OutlineIO.Resolve).OfType<PdfDictionary>().Any(k => kept.Contains(k) && HasIndexStates(k))
                    ? o
                    : null;
                for (var i = kids.Elements.Count - 1; i >= 0; i--)
                    if (OutlineIO.Resolve(kids.Elements[i]) is not PdfDictionary kid || !kept.Contains(kid))
                    {
                        kids.Elements.RemoveAt(i);
                        opt?.Elements.RemoveAt(i);
                    }
                if (kids.Elements.Count == 0) node.Elements.Remove("/Kids");
                if (opt is { Elements.Count: 0 }) node.Elements.Remove("/Opt");
            }

        var taken = takenNames();
        foreach (var root in roots)
        {
            var old = TextOf(root.Elements["/T"]) ?? "";
            var stem = old.Length > 0 ? old : "Field";
            var n = 2;
            while (taken.Contains($"{stem}_{n}")) n++;
            var name = $"{stem}_{n}";
            taken.Add(name);
            root.Elements["/T"] = new PdfString(name, name.All(c => c < 128) ? PdfStringEncoding.PDFDocEncoding : PdfStringEncoding.Unicode);
            if (old.Length > 0) renames[old] = renames.ContainsKey(old) ? null : name;
        }
        return renames;
    }

    /// <summary>The first part of every fully qualified field name in <paramref name="sources"/>: the name of each root
    /// field in /AcroForm /Fields, and of the topmost named field above each widget on a page.</summary>
    private static HashSet<string> RootFieldNames(IReadOnlyDictionary<int, byte[]> sources, IReadOnlyDictionary<int, PdfDocument> open,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, bytes) in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var doc = open.TryGetValue(id, out var already) ? already : OpenImport(bytes);
            try
            {
                if (OutlineIO.Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary acro &&
                    OutlineIO.Resolve(acro.Elements["/Fields"]) is PdfArray fields)
                    foreach (var item in fields.Elements)
                        if (OutlineIO.Resolve(item) is PdfDictionary field && TextOf(field.Elements["/T"]) is { Length: > 0 } t) names.Add(t);
                for (var p = 0; p < doc.PageCount; p++)
                {
                    if (OutlineIO.Resolve(doc.Pages[p].Elements["/Annots"]) is not PdfArray annots) continue;
                    foreach (var item in annots.Elements)
                        if (OutlineIO.Resolve(item) is PdfDictionary widget && NameOf(widget.Elements["/Subtype"]) == "/Widget" &&
                            TopmostName(widget) is { } top)
                            names.Add(top);
                }
            }
            finally
            {
                if (!ReferenceEquals(doc, already)) doc.Dispose();
            }
        }
        return names;

        static string? TopmostName(PdfDictionary widget)
        {
            string? top = null;
            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            for (PdfDictionary? node = widget; node is not null && seen.Add(node); node = OutlineIO.Resolve(node.Elements["/Parent"]) as PdfDictionary)
                if (TextOf(node.Elements["/T"]) is { Length: > 0 } t) top = t;
            return top;
        }
    }

    private static string? NameOf(PdfItem? item) => (OutlineIO.Resolve(item) as PdfName)?.Value;

    /// <summary>The widget's normal appearance has a state named by a number (/0, /1 …): a position in its field's /Kids.</summary>
    private static bool HasIndexStates(PdfDictionary widget) =>
        OutlineIO.Resolve(widget.Elements["/AP"]) is PdfDictionary ap && OutlineIO.Resolve(ap.Elements["/N"]) is PdfDictionary normal &&
        normal.Elements.Keys.Any(key => key.Length > 1 && key.Skip(1).All(char.IsAsciiDigit));

    private static string? TextOf(PdfItem? item) => OutlineIO.Resolve(item) switch
    {
        PdfString s => s.Value,
        PdfStringObject s => s.Value,
        _ => null,
    };

    /// <summary>Removes the internal (GoTo) destinations of <paramref name="page"/>'s links; returns (annot index, target page).</summary>
    private static List<(int Annot, int Target)> DetachInternalLinks(PdfDocument source, PdfPage page)
    {
        var result = new List<(int, int)>();
        if (page.Elements.GetArray("/Annots") is not { } annots) return result;
        Dictionary<PdfDictionary, int>? pages = null;
        for (var i = 0; i < annots.Elements.Count; i++)
        {
            if (OutlineIO.Resolve(annots.Elements[i]) is not PdfDictionary a || a.Elements.GetName("/Subtype") != "/Link") continue;
            var action = OutlineIO.Resolve(a.Elements["/A"]) as PdfDictionary;
            var dest = a.Elements["/Dest"] ?? OutlineIO.GoToDest(action);
            if (dest is null) continue;
            pages ??= OutlineIO.PageIndexMap(source);
            result.Add((i, OutlineIO.DestPage(source, dest, pages)));
            a.Elements.Remove("/Dest");
            if (OutlineIO.GoToDest(action) is not null) a.Elements.Remove("/A");
        }
        return result;
    }

    // PDFsharp's closure walk throws NullReferenceException when a page key (e.g. /Rotate) is an
    // indirect non-container object. Inline those values on the page before importing it.
    private static PdfPage AddPageSafe(PdfDocument output, PdfPage page)
    {
        foreach (var key in page.Elements.Keys.ToList())
        {
            if (page.Elements[key] is not PdfReference { Value: { } target } || target is PdfDictionary or PdfArray)
                continue;
            switch (target)
            {
                case PdfIntegerObject i: page.Elements[key] = new PdfInteger(i.Value); break;
                case PdfRealObject r: page.Elements[key] = new PdfReal(r.Value); break;
                case PdfBooleanObject b: page.Elements[key] = new PdfBoolean(b.Value); break;
                default: page.Elements.Remove(key); break;
            }
        }

        return output.AddPage(page);
    }

    private static PdfDocument OpenImport(byte[] bytes)
    {
        // A fresh, read-only buffer per open — PdfPig and PDFsharp must never share a stream handle.
        var stream = new MemoryStream(bytes, writable: false);
        return PdfReader.Open(stream, PdfDocumentOpenMode.Import);
    }

    /// <param name="calcKey">After a page import: the tag on the sources' calculation order fields (see
    /// <see cref="PdfFormService.MarkCalculationOrder"/>), to rebuild /CO from.</param>
    /// <param name="renames">The copy's root fields were renamed (see <see cref="IsolateFormFields"/>).</param>
    private static byte[] Save(PdfDocument document, string? calcKey = null, IReadOnlyDictionary<string, string?>? renames = null)
    {
        AcroFormRestorer.Restore(document); // page import drops /AcroForm; keep imported widgets fillable
        if (calcKey is not null) PdfFormService.RestoreCalculationOrder(document, calcKey, renames);
        using var stream = new MemoryStream();
        document.SaveStamped(stream);
        return stream.ToArray();
    }
}
