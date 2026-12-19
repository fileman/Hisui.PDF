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

    public Task<byte[]> ExtractPagesAsync(byte[] pdf, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(pageIndices);
        return Task.Run(
            () =>
            {
                using var input = OpenCutSource(pdf, cancellationToken);
                using var output = new PdfDocument();
                output.Info.CopyFrom(input.Info);
                using var cut = PageImport.CutPathsToPagesLeftOut(input, pageIndices, cancellationToken); // the others must not come along
                TraceLeaky(cut, report);
                var layers = new PageImport.OptionalContentCarrier();
                using (layers.Mark(input, cut, cancellationToken))
                    foreach (var index in pageIndices)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (index < 0 || index >= input.PageCount)
                            throw new ArgumentOutOfRangeException(
                                nameof(pageIndices), $"Page index {index} is out of range (0..{input.PageCount - 1}).");
                        AddPageSafe(output, input.Pages[index]);
                    }
                layers.Carry(output);

                return Save(output);
            },
            cancellationToken);
    }

    /// <summary>
    /// Pages whose drawings could not be told keep their resources whole here (never dropping what a page may draw), and
    /// a page's private data stays, so those may still carry objects of a page left out; redaction rebuilds such pages
    /// from their render instead. Told to <paramref name="report"/> (the user is shown a notice).
    /// </summary>
    private static void TraceLeaky(PageImport.Cut cut, LeftOutContentReport? report, IEnumerable<int>? outputPages = null)
    {
        report?.Add(cut.LeakyPages.Count, cut.Work, outputPages);
        if (cut.LeakyPages.Count > 0)
            System.Diagnostics.Trace.TraceWarning($"Hisui.Pdf: {cut.LeakyPages.Count} kept page(s) share content they may not use with a page left out; kept whole.");
    }

    /// <summary>Parts of at most this many pages share one reach map of the source (<see cref="PageImport.SourceIndex"/>),
    /// so a split costs what each part reaches; bigger parts are few and each walks the pages left out.</summary>
    private const int MaxPagesPerChunkWithWitnesses = 16;

    public Task<IReadOnlyList<byte[]>> SplitEveryAsync(byte[] pdf, int pagesPerChunk, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pagesPerChunk);
        return Task.Run<IReadOnlyList<byte[]>>(
            () =>
            {
                using var input = OpenCutSource(pdf, cancellationToken);
                var chunks = new List<byte[]>();
                // What the source's pages own and reach, read once for every part (not once per part: quadratic).
                var index = pagesPerChunk < input.PageCount
                    ? new PageImport.SourceIndex(input, pagesPerChunk <= MaxPagesPerChunkWithWitnesses ? pagesPerChunk + 1 : 0, cancellationToken)
                    : null;
                report?.Add(0, index?.Work ?? 0);
                // One configuration read for every part; each part tags the layers its pages reach.
                var layers = new PageImport.OptionalContentCarrier();
                for (var start = 0; start < input.PageCount; start += pagesPerChunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var output = new PdfDocument();
                    output.Info.CopyFrom(input.Info);
                    var end = Math.Min(start + pagesPerChunk, input.PageCount);
                    // The other chunks' pages must not come along; the cut is undone for the next chunk.
                    using var cut = PageImport.CutPathsToPagesLeftOut(input, Enumerable.Range(start, end - start), cancellationToken, index: index);
                    TraceLeaky(cut, report);
                    using (layers.Mark(input, cut, cancellationToken))
                        for (var i = start; i < end; i++)
                            AddPageSafe(output, input.Pages[i]);
                    layers.Carry(output);
                    chunks.Add(Save(output));
                }

                return chunks;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<byte[]>> SplitRangesAsync(byte[] pdf, IReadOnlyList<PageSpan> parts, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0) throw new ArgumentException("No parts.", nameof(parts));
        return Task.Run<IReadOnlyList<byte[]>>(
            () =>
            {
                using var input = OpenCutSource(pdf, cancellationToken);
                foreach (var part in parts)
                    if (part.First < 0 || part.Last >= input.PageCount || part.First > part.Last)
                        throw new ArgumentOutOfRangeException(
                            nameof(parts), $"Pages {part.First}..{part.Last} are out of range (0..{input.PageCount - 1}).");
                // One reach map for every part, with witnesses sized for the small parts (the others walk the pages left out).
                PageImport.SourceIndex? index = null;
                if (parts.Any(p => p.Count < input.PageCount))
                {
                    var small = parts.Where(p => p.Count <= MaxPagesPerChunkWithWitnesses).Select(p => p.Count).DefaultIfEmpty(-1).Max();
                    index = new PageImport.SourceIndex(input, small + 1, cancellationToken);
                    report?.Add(0, index.Work);
                }
                var layers = new PageImport.OptionalContentCarrier();
                var files = new List<byte[]>(parts.Count);
                foreach (var part in parts)
                {
                    var built = BuildPart(input, part, index, layers, cancellationToken);
                    TraceLeaky(built.KeptWhole, built.Work, report);
                    files.Add(built.Pdf);
                }
                return files;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<SplitChunk>> SplitByMaxSizeAsync(byte[] pdf, long maxBytes, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return Task.Run<IReadOnlyList<SplitChunk>>(
            () =>
            {
                using var input = OpenCutSource(pdf, cancellationToken);
                var count = input.PageCount;
                var index = count > 1 ? new PageImport.SourceIndex(input, MaxPagesPerChunkWithWitnesses + 1, cancellationToken) : null;
                report?.Add(0, index?.Work ?? 0);
                var layers = new PageImport.OptionalContentCarrier();
                var chunks = new List<SplitChunk>();
                // A file's size is not the sum of its pages' (they share fonts and images), so each candidate is built
                // and measured: doubling steps from the last page that fits, then a bisection up to the first that does not.
                (byte[] Pdf, int KeptWhole, long Work) Build(int first, int last)
                {
                    var built = BuildPart(input, new PageSpan(first, last), index, layers, cancellationToken);
                    report?.Add(0, built.Work);
                    return built;
                }
                for (var start = 0; start < count;)
                {
                    var best = Build(start, start); // a page alone, however large
                    var last = start;
                    if (best.Pdf.LongLength <= maxBytes)
                    {
                        var tooMany = count; // the first end known not to fit (count: none)
                        for (var step = 1; last + 1 < count; step *= 2)
                        {
                            var end = Math.Min(last + step, count - 1);
                            var trial = Build(start, end);
                            if (trial.Pdf.LongLength > maxBytes)
                            {
                                tooMany = end;
                                break;
                            }
                            (best, last) = (trial, end);
                        }
                        for (int low = last + 1, high = tooMany - 1; low <= high;)
                        {
                            var middle = low + (high - low) / 2;
                            var trial = Build(start, middle);
                            if (trial.Pdf.LongLength > maxBytes) high = middle - 1;
                            else
                            {
                                (best, last) = (trial, middle);
                                low = middle + 1;
                            }
                        }
                    }
                    TraceLeaky(best.KeptWhole, 0, report);
                    chunks.Add(new SplitChunk(new PageSpan(start, last), best.Pdf));
                    start = last + 1;
                }
                return chunks;
            },
            cancellationToken);
    }

    /// <summary>One file of a split: the pages of <paramref name="part"/> alone, the others cut off for the copy (the cut
    /// is undone before returning, so the next part starts from the source as it was).</summary>
    private static (byte[] Pdf, int KeptWhole, long Work) BuildPart(PdfDocument input, PageSpan part, PageImport.SourceIndex? index,
        PageImport.OptionalContentCarrier layers, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var output = new PdfDocument();
        output.Info.CopyFrom(input.Info);
        using var cut = PageImport.CutPathsToPagesLeftOut(input, Enumerable.Range(part.First, part.Count), cancellationToken, index: index);
        using (layers.Mark(input, cut, cancellationToken))
            for (var i = part.First; i <= part.Last; i++)
                AddPageSafe(output, input.Pages[i]);
        layers.Carry(output);
        return (Save(output), cut.LeakyPages.Count, cut.Work);
    }

    private static void TraceLeaky(int keptWhole, long work, LeftOutContentReport? report)
    {
        report?.Add(keptWhole, work);
        if (keptWhole > 0)
            System.Diagnostics.Trace.TraceWarning($"Hisui.Pdf: {keptWhole} kept page(s) share content they may not use with a page left out; kept whole.");
    }

    public Task<byte[]> BuildFromSessionAsync(PdfDocumentSession session, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null) =>
        BuildAsync(session, applyCrops: true, cancellationToken, report);

    public Task<byte[]> BuildUncroppedAsync(PdfDocumentSession session, CancellationToken cancellationToken = default) =>
        BuildAsync(session, applyCrops: false, cancellationToken);

    private static Task<byte[]> BuildAsync(PdfDocumentSession session, bool applyCrops, CancellationToken cancellationToken,
        LeftOutContentReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Task.Run(
            () =>
            {
                if (report is not null) ReportCopiesCarryingPagesLeftOut(session, report);
                // The working document is one file as it is (its own pages, in order, unrotated): hand back those
                // bytes verbatim. Rewriting them would break every digital signature in the file for nothing.
                if (session.UnchangedSingleSource(ignoreCrops: !applyCrops) is { } unchanged) return unchanged;

                // One source, every page exactly once: edit it in place. Keeps everything page import loses —
                // tags (structure tree), XMP metadata, output intents, outline, links, JavaScript, attachments.
                if (TryBuildInPlace(session, applyCrops, cancellationToken) is { } inPlace) return inPlace;

                return BuildByImport(session, session.Pages, applyCrops, wholeDocument: true, cancellationToken, report: report);
            },
            cancellationToken);
    }

    public Task<byte[]> BuildPagesAsync(PdfDocumentSession session, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default,
        LeftOutContentReport? report = null)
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
        return Task.Run(() =>
        {
            var carried = new HashSet<(int Source, int Page)>();
            var copy = BuildByImport(session, pages, applyCrops: false, wholeDocument: false, cancellationToken, sources, report, carried);
            // The copy becomes a source of the session: what of the pages not copied it may hold is told when they are
            // left out of an output (ReportCopiesCarryingPagesLeftOut).
            if (carried.Count > 0) session.NoteCopyMayHold(copy, carried);
            return copy;
        }, cancellationToken);
    }

    /// <summary>A source made by <see cref="BuildPagesAsync"/> (a duplicate) may hold content of pages it was copied
    /// beside (its pages kept whole); when one of those is not in the document any more, the output may hold parts of it
    /// through the copy: told to <paramref name="report"/>, as for the pages a build leaves out of a source.</summary>
    private static void ReportCopiesCarryingPagesLeftOut(PdfDocumentSession session, LeftOutContentReport report)
    {
        var output = session.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex)).ToHashSet();
        foreach (var source in session.Pages.Select((p, i) => (p.SourceDocumentId, Index: i)).GroupBy(p => p.SourceDocumentId))
            if (session.MayHoldContentOf(source.Key).Any(p => !output.Contains(p)))
                report.Add(source.Count(), 0, source.Select(p => p.Index));
    }

    /// <summary>
    /// Imports <paramref name="pages"/> (each source page at most once) into a new document. Internal links between
    /// them are kept; links to pages left out go inert. <paramref name="wholeDocument"/>: the session's page labels and
    /// its sources' outlines come along. <paramref name="copyOf"/> (the session's sources, by id): the pages are a copy
    /// to be added to that session, so their form fields become fields of their own (see <see cref="IsolateFormFields"/>).
    /// </summary>
    private static byte[] BuildByImport(PdfDocumentSession session, IReadOnlyList<PdfPageRef> pages, bool applyCrops,
        bool wholeDocument, CancellationToken cancellationToken, IReadOnlyDictionary<int, byte[]>? copyOf = null,
        LeftOutContentReport? report = null, HashSet<(int Source, int Page)>? carried = null)
    {
        // Open each source document once and reuse it across all of its page refs.
        var importers = new Dictionary<int, PdfDocument>();
        var cuts = new List<PageImport.Cut>();
        var cutOf = new Dictionary<int, PageImport.Cut>(); // each source's cut, by source id
        // Optional content: each source's configuration, for the groups its imported pages hold (tags removed in finally).
        var layers = new PageImport.OptionalContentCarrier();
        var marks = new List<IDisposable>();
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
                    source = OpenCutSource(session.GetSource(pageRef.SourceDocumentId), cancellationToken);
                    importers[pageRef.SourceDocumentId] = source;
                    // The pages the user picked from are the ones read (PDFium's, checked on open).
                    if (source.PageCount != session.SourcePageCount(pageRef.SourceDocumentId))
                        throw new IrregularPageTreeException(
                            $"{source.PageCount} pages read, {session.SourcePageCount(pageRef.SourceDocumentId)} shown");
                    // A page of this source left out (deleted, not copied) must not come back through a kept one.
                    var id = pageRef.SourceDocumentId;
                    var keptHere = pages.Where(p => p.SourceDocumentId == id).Select(p => p.SourcePageIndex).ToHashSet();
                    cuts.Add(PageImport.CutPathsToPagesLeftOut(source, keptHere, cancellationToken));
                    cutOf[id] = cuts[^1];
                    // Tags (keys no role reads) only once the leak check has run on the source.
                    PdfFormService.MarkCalculationOrder(source, calcKey, ref calcRank);
                    marks.Add(layers.Mark(source, cuts[^1], cancellationToken));
                    // Output pages in the order given (each source page at most once).
                    TraceLeaky(cuts[^1], report, Enumerable.Range(0, pages.Count)
                        .Where(i => pages[i].SourceDocumentId == id && cuts[^1].LeakyPages.Contains(pages[i].SourcePageIndex)));
                    if (carried is not null)
                    {
                        // What this output may hold of pages it leaves out: those of this source when a kept page was kept
                        // whole, and whatever the source (a copy itself) may hold already.
                        if (cuts[^1].LeakyPages.Count > 0)
                            for (var p = 0; p < source.PageCount; p++)
                                if (!keptHere.Contains(p)) carried.Add((id, p));
                        var already = session.MayHoldContentOf(id);
                        carried.UnionWith(already);
                        // Its copies may carry that too: told, so that they are made as images (the note goes with these bytes only).
                        if (already.Count > 0)
                        {
                            var outputs = Enumerable.Range(0, pages.Count).Where(i => pages[i].SourceDocumentId == id).ToList();
                            report?.Add(outputs.Count, 0, outputs);
                        }
                    }
                }

                if (output.PageCount == 0) output.Info.CopyFrom(source.Info); // metadata of the first page's document
                // Internal links point at page objects of the source: detach them before the import (which would
                // otherwise drag the target pages along) and re-point them at the output pages afterwards.
                var links = PageImport.DetachInternalLinks(source, source.Pages[pageRef.SourcePageIndex]);
                var added = AddPageSafe(output, source.Pages[pageRef.SourcePageIndex]);
                if (pageRef.Rotation != PageRotation.None)
                    added.Rotate = (added.Rotate + (int)pageRef.Rotation) % 360;
                if (applyCrops && pageRef.Crop is { } crop) WriteCropBox(added, crop);
                placed.TryAdd((pageRef.SourceDocumentId, pageRef.SourcePageIndex), added);
                foreach (var (annot, target) in links) pendingLinks.Add((added, annot, pageRef.SourceDocumentId, target));
            }
            if (wholeDocument && session.PageLabels.Count > 0) WritePageLabels(output, session.PageLabels);
            layers.Carry(output);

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
            Dictionary<PdfPage, int>? outputIndex = null; // each output page's index (Retarget), built once
            if (wholeDocument)
                foreach (var id in pages.Select(p => p.SourceDocumentId).Distinct())
                    // Read on the source as it was: the cut may have taken a bookmark to a page left out (and the
                    // links to its siblings) out of what a kept page reaches. A bookmark any of whose GoTos may lead to
                    // a page left out is not read.
                    outline.AddRange(Retarget(cutOf[id].Uncut(() => OutlineIO.Read(importers[id], page => placed.ContainsKey((id, page)),
                        cutOf[id].Names, cancellationToken).ToList()), id));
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

            // Bookmark page indices become indices into placed.Values (insertion order = output order). A bookmark to a page
            // left out goes with it (its title too); its children that remain move up to its place. One with no page
            // target stays as it was.
            IEnumerable<PdfBookmark> Retarget(IEnumerable<PdfBookmark> items, int sourceId) => items.SelectMany(b =>
            {
                var children = Retarget(b.Children, sourceId).ToList();
                if (b.PageIndex < 0) return [new PdfBookmark(b.Title, -1, children)];
                if (!placed.TryGetValue((sourceId, b.PageIndex), out var target)) return children;
                outputIndex ??= placed.Values.Select((page, i) => (page, i)).ToDictionary(x => x.page, x => x.i, (IEqualityComparer<PdfPage>)ReferenceEqualityComparer.Instance);
                return (IEnumerable<PdfBookmark>)[new PdfBookmark(b.Title, outputIndex[target], children)];
            });
        }
        finally
        {
            foreach (var mark in marks) mark.Dispose();
            foreach (var cut in cuts) cut.Dispose();
            foreach (var importer in importers.Values)
                importer.Dispose();
        }
    }

    /// <summary>The fast path: a single source whose pages each appear once (reordered, rotated, cropped and relabelled
    /// at most). Its output is cut again (extract, split) and saved, so it is built from what the cut paths read
    /// (<see cref="UnreliableRead.CheckedPdfiumCopy"/>: PDFium's save, its page tree checked, not flagged), never from the
    /// file as PDFsharp reads it, and only when that holds the pages the user was shown; else page import, which refuses
    /// what can't be cut safely.</summary>
    private static byte[]? TryBuildInPlace(PdfDocumentSession session, bool applyCrops, CancellationToken cancellationToken)
    {
        if (session.Pages.Count == 0 || session.Pages.Select(p => p.SourceDocumentId).Distinct().Count() != 1) return null;
        var sourceId = session.Pages[0].SourceDocumentId;
        var order = session.Pages.Select(p => p.SourcePageIndex).ToList();
        if (order.Count != session.SourcePageCount(sourceId) || order.Distinct().Count() != order.Count) return null;
        try
        {
            if (UnreliableRead.CheckedPdfiumCopy(session.GetSource(sourceId), cancellationToken) is not { } source) return null;
            using var stream = new MemoryStream(source, writable: false);
            using var doc = UnreliableRead.Open(stream, PdfDocumentOpenMode.Modify); // the bytes checked: flattens them alike
            if (UnreliableRead.IsFlagged(doc) || order.Count != doc.PageCount) return null;
            PdfSecurityService.KeepVersion(doc, PdfSecurityService.HeaderVersion(session.GetSource(sourceId))); // PDFium writes 2.0 as 1.0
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
        catch (Exception ex) when (ex is not OperationCanceledException)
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

    /// <summary>The page's MediaBox, visible box (CropBox clipped to it) and /Rotate, as <see cref="GetPageGeometryAsync"/>
    /// reads them.</summary>
    internal static SourcePageGeometry GeometryOf(PdfPage page)
    {
        var media = MediaBoxOf(page);
        return new SourcePageGeometry(media, InheritedBox(page, "/CropBox")?.Intersect(media) ?? media, InheritedRotate(page));
    }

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
    internal static bool HasIndexStates(PdfDictionary widget) =>
        OutlineIO.Resolve(widget.Elements["/AP"]) is PdfDictionary ap && OutlineIO.Resolve(ap.Elements["/N"]) is PdfDictionary normal &&
        normal.Elements.Keys.Any(key => key.Length > 1 && key.Skip(1).All(char.IsAsciiDigit));

    private static string? TextOf(PdfItem? item) => OutlineIO.Resolve(item) switch
    {
        PdfString s => s.Value,
        PdfStringObject s => s.Value,
        _ => null,
    };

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
        // Flagged when PDFsharp may not read it as PDFium does.
        return UnreliableRead.Open(stream, PdfDocumentOpenMode.Import);
    }

    /// <summary>A source pages are left out of (extract, split, page import): read as PDFium reads it, the page the user
    /// picks (PDFium's page) being the one kept and what PDFium shows of the others the one cut (<see cref="UnreliableRead.OpenAsPdfiumReads"/>).</summary>
    private static PdfDocument OpenCutSource(byte[] bytes, CancellationToken cancellationToken) =>
        UnreliableRead.OpenAsPdfiumReads(bytes, PdfDocumentOpenMode.Import, cancellationToken);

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
