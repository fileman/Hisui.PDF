using System.Runtime.CompilerServices;
using PdfSharp.Pdf;
using ResourceKind = Hisui.Pdf.Core.Services.PageContentWalker.ResourceKind;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// PDFsharp's page import copies everything a page reaches. A kept page that reaches a page left out of the output (a
/// deleted page, a page not extracted, a page redacted and rebuilt from its render) through a link, an annotation's
/// /P, /IRT or /Popup, a field's /Kids or an article bead would bring that page's original content back into the file,
/// invisible to PDFium (which only reads the page tree). So would a resource dictionary a kept page shares with it
/// (one dictionary for every page, as LibreOffice writes; /Resources inherited from the page tree, which PDFsharp copies
/// into each page on open): the kept page would carry the forms and images only the other page draws. The rule: before
/// the import, no object reachable from a kept page may reference a page left out, or an object that belongs to one
/// (its annotations, its beads, a structure element marked on it, a popup or widget whose /P is that page, a node of a
/// widget's field chain whose widgets are all on such pages, a destination or GoTo action to it, explicit or named, also
/// chained by /Next or run by /AA);
/// and every resource dictionary a kept page draws through
/// holds only the names drawn (<see cref="ResourceUse"/>). References are cut (a dictionary entry is removed, an array
/// is rebuilt without the element; a destination to that page is removed whole) and resource dictionaries replaced by
/// pruned copies, all restored in the source afterwards (<see cref="Cut.Dispose"/>), so the same open source can serve
/// another output. Links are re-pointed at the output pages separately (<see cref="DetachInternalLinks"/>), before the
/// cut. What the kept pages still bring along is then checked against what the pages left out reach
/// (<see cref="FindLeakyPages"/>): <see cref="Cut.LeakyPages"/> lists the kept pages that would bring along something of
/// theirs (redaction rebuilds them from their render; the other operations tell the user).
/// </summary>
internal static partial class PageImport
{
    /// <summary>Cuts every path from the pages <paramref name="kept"/> (indices into <paramref name="source"/>) to the
    /// other pages and what belongs to them. Dispose to restore the source; on an exception the source is restored
    /// before it propagates. <paramref name="dropPrivateData"/> (redaction): every /PieceInfo (application private data,
    /// never drawn) reached is cut too. <paramref name="index"/>: what is known of the source's pages, shared by several
    /// cuts of one source (split parts), so that each cut costs what its kept pages reach, not the whole document.</summary>
    public static Cut CutPathsToPagesLeftOut(PdfDocument source, IEnumerable<int> kept, CancellationToken ct = default,
        bool dropPrivateData = false, SourceIndex? index = null)
    {
        var cut = new Cut();
        try
        {
            Fill(cut, source, kept, ct, dropPrivateData, index);
            return cut;
        }
        catch
        {
            cut.Dispose(); // pruned and cut entries back: the caller may go on with the source (another part, a retry)
            throw;
        }
    }

    /// <summary>Tests only: runs on the calling thread once the resources are pruned, before the references are cut.</summary>
    [ThreadStatic] internal static Action? AfterPruneForTests;

    /// <summary>Tests only: runs on the calling thread once the kept pages are walked, before the resources are pruned.</summary>
    [ThreadStatic] internal static Action? BeforePruneForTests;

    private static void Fill(Cut cut, PdfDocument source, IEnumerable<int> kept, CancellationToken ct, bool dropPrivateData, SourceIndex? index)
    {
        var keptSet = kept.Where(i => (uint)i < (uint)source.PageCount).ToHashSet();
        cut.Work += keptSet.Count;
        if (keptSet.Count == source.PageCount || keptSet.Count == 0) return;
        if (index is null)
        {
            index = new SourceIndex(source, ct: ct);
            cut.Work += index.Work;
        }
        // The outline is read with these (OutlineIO.Read), not a lookup per bookmark.
        cut.Names = new OutlineIO.DestinationNames(index.NamedDestinations, index.Incomplete || index.NamedDestinationsIncomplete);

        var keptPages = new HashSet<PdfObject>(keptSet.Select(i => index.Pages[i]), ReferenceEqualityComparer.Instance);
        // What a left-out page owns (SourceIndex): its annotations and beads, and the nodes of a widget's /Parent chain all
        // of whose widgets are on pages left out (their values, tooltips, options and actions). An annotation listed on a
        // kept page too is that page's, even when it claims, by its /P, to belong to a page left out. Found during the
        // walk: dictionaries that belong to a page left out by /P or /Pg, and destinations and GoTo actions to one.
        var goneFound = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var goneOwned = new Dictionary<PdfObject, bool>(ReferenceEqualityComparer.Instance);
        var listedKept = new Dictionary<PdfObject, bool>(ReferenceEqualityComparer.Instance); // a kept page lists it (cached)
        var dictOut = new Dictionary<PdfDictionary, bool>(ReferenceEqualityComparer.Instance); // LeadsOut of a dictionary (cached)
        var nameOut = new Dictionary<string, bool>(StringComparer.Ordinal); // a named destination leads out (cached)
        var textOut = new Dictionary<PdfItem, bool>(ReferenceEqualityComparer.Instance); // by name or string item (cached)
        var actionStack = new Stack<(PdfItem? Item, int Depth)>(); // ActionsOut's walk (reused)
        var actionSeen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var actionSteps = 0L; // every ActionsOut walk of this cut together

        // Each kept page's resources (at every level: forms, glyphs, patterns, soft masks, appearances) down to what it
        // draws, before the walk below, which then goes through the pruned copies.
        var use = new ResourceUse(ct, index.Names);
        foreach (var page in keptPages) use.WalkPage((PdfPage)page);
        BeforePruneForTests?.Invoke();
        use.Prune(cut, source);
        cut.Work += use.Work;
        AfterPruneForTests?.Invoke();

        // Never into the page tree (where PDFsharp keeps the source's page list) or the catalog: page import follows
        // neither, and cutting there would take pages out of the source.
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance) { source.Pages, source.Internals.Catalog };
        var work = new Stack<PdfObject>();
        var kidsOf = new Dictionary<PdfArray, PdfDictionary>(ReferenceEqualityComparer.Instance); // a field's /Kids → the field
        var nameTrees = new HashSet<PdfArray>(ReferenceEqualityComparer.Instance); // a name tree's /Names: [key value …]
        var strippedPages = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance); // kept pages reached by reference
        foreach (var page in keptPages)
        {
            seen.Add(page);
            work.Push(page);
        }
        while (work.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            cut.Work++;
            var container = work.Pop();
            if (container is PdfDictionary dict)
            {
                var isKeptPage = keptPages.Contains(dict);
                foreach (var key in dict.Elements.Keys.ToList())
                {
                    if (isKeptPage && !ImportedPageKeys.Contains(key)) continue; // not copied by the import (the page tree, /PieceInfo …)
                    var item = dict.Elements[key];
                    if (LeadsOut(item) ||
                        dropPrivateData && key == "/PieceInfo" ||
                        // Nothing is looked up in resources that are not a dictionary (PDFium, ISO 32000-1 7.8.3):
                        // what they reference is never drawn.
                        key == "/Resources" && item is not null && OutlineIO.Resolve(item) is not PdfDictionary)
                    {
                        cut.Remove(dict, key, item!);
                        continue;
                    }
                    if (key == "/Kids" && OutlineIO.Resolve(item) is PdfArray kids) kidsOf.TryAdd(kids, dict);
                    if (key == "/Names" && OutlineIO.Resolve(item) is PdfArray names) nameTrees.Add(names);
                    Visit(item);
                }
            }
            else if (container is PdfArray array)
            {
                var opt = kidsOf.TryGetValue(array, out var field) ? ExportValues(field, array) : null;
                List<int>? leadingOut = null;
                for (var i = 0; i < array.Elements.Count; i++)
                {
                    var item = array.Elements[i];
                    if (LeadsOut(item)) (leadingOut ??= []).Add(i);
                    else Visit(item);
                }
                if (leadingOut is null) continue;
                // A name tree's value goes with its key (a destination's name is the page's too).
                if (nameTrees.Contains(array))
                    leadingOut = leadingOut.SelectMany(i => i % 2 == 1 && OutlineIO.Resolve(array.Elements[i - 1]) is PdfString or PdfStringObject
                        ? new[] { i - 1, i } : [i]).Distinct().Order().ToList();
                cut.RemoveAll(array, leadingOut);
                if (opt is not null) cut.RemoveAll(opt, leadingOut);
            }
        }

        FindLeakyPages(source, cut, use, index, keptSet, keptPages, goneFound, AnyKept, ct);
        return;

        // A check box or radio field's /Opt holds one export value per kid (ISO 32000-1 12.7.4.2.4): a kid cut out takes
        // its value along, so each kept widget keeps its own. Not when a kept widget names its on state by its position
        // in /Kids (/0, /1 …): that name indexes the original /Opt (as in PdfPageService.IsolateFormFields).
        PdfArray? ExportValues(PdfDictionary field, PdfArray kids) =>
            OutlineIO.Resolve(field.Elements["/Opt"]) is PdfArray o && o.Elements.Count == kids.Elements.Count &&
            PdfTreeWalk.SelfAndAncestors(field).Select(f => (OutlineIO.Resolve(f.Elements["/FT"]) as PdfName)?.Value)
                .FirstOrDefault(ft => ft is not null) == "/Btn" &&
            !kids.Elements.Where(k => !LeadsOut(k)).Select(OutlineIO.Resolve).OfType<PdfDictionary>().Any(PdfPageService.HasIndexStates)
                ? o
                : null;

        void Visit(PdfItem? item)
        {
            if (OutlineIO.Resolve(item) is not PdfObject next || next is not (PdfDictionary or PdfArray)) return;
            // A page tree node, an object stream: never cut into (the leak check reports what reaches one).
            if (IsDocumentNode(source, next)) return;
            if (keptPages.Contains(next))
            {
                // Another kept page: imported on its own, its contents walked from it. But a reference to it (a
                // destination, a GoTo action, an annotation's /P) makes the import copy its dictionary whole, every key
                // (not /Parent): what the page's own import leaves behind (/PieceInfo, /Thumb, /AA, a private key …)
                // would come along there. Cut from it for the import; its own copy takes none of those anyway.
                if (strippedPages.Add(next)) StripNotImported((PdfDictionary)next);
                return;
            }
            if (seen.Add(next)) work.Push(next);
        }

        void StripNotImported(PdfDictionary page)
        {
            foreach (var key in page.Elements.Keys.ToList())
                if (!ImportedPageKeys.Contains(key) && key is not ("/Type" or "/Parent"))
                    cut.Remove(page, key, page.Elements[key]!);
        }

        bool IsGonePage(PdfObject? o) => o is not null && index.PageOf.TryGetValue(o, out var i) && !keptSet.Contains(i);

        bool AnyKept(HashSet<int> pages)
        {
            cut.Work += Math.Min(pages.Count, keptSet.Count);
            return pages.Count <= keptSet.Count ? pages.Any(keptSet.Contains) : keptSet.Any(pages.Contains);
        }

        bool IsGone(PdfObject o)
        {
            if (index.PageOf.TryGetValue(o, out var i)) return !keptSet.Contains(i);
            if (goneFound.Contains(o)) return true;
            // Annotations, fields, beads, threads, structure elements (Owners, Structure): of a page left out when no
            // kept page owns them.
            if (!index.TryGetOwners(o, out var owners)) return false;
            if (!goneOwned.TryGetValue(o, out var gone)) goneOwned[o] = gone = !AnyKept(owners);
            return gone;
        }

        // A page left out or something it owns; a destination to such a page; a dictionary that belongs to one by /P
        // (annotation, popup, bead) or /Pg (structure element), or leads to one by its /Dest (an outline item, a link), its
        // /A (a GoTo action) or /D (a GoTo action, a named destination's entry), explicit or named, whole (its title, its
        // siblings come with it otherwise), and is not a kept page's own annotation.
        bool LeadsOut(PdfItem? item)
        {
            var target = OutlineIO.Resolve(item);
            if (target is not PdfObject o) return false;
            if (IsGone(o)) return true;
            if (IsDestinationOut(o)) return true;
            if (o is not PdfDictionary d || keptPages.Contains(d)) return false;
            if (!dictOut.TryGetValue(d, out var leads))
                dictOut[d] = leads = !ListedOnKept(d) &&
                    (IsGonePage(OutlineIO.Resolve(d.Elements["/P"]) as PdfObject) ||
                     IsGonePage(OutlineIO.Resolve(d.Elements["/Pg"]) as PdfObject) ||
                     DestinationOut(d.Elements["/Dest"], byIndex: true) ||
                     ActionsOut(d) ||
                     DestinationOut(d.Elements["/D"], byIndex: NameOf(d.Elements["/S"]) == "/GoTo"));
            if (leads) goneFound.Add(d);
            return leads;
        }

        // A GoTo to a page left out among the actions a dictionary runs: its /A and each action of its /AA, each with the
        // actions it chains by /Next (a dictionary or an array of them, ISO 32000-1 12.6.2), each action once, to
        // PdfTreeWalk.MaxDepth levels. Fail-safe: deeper, or past the budget for all such walks of the cut, it counts as
        // leading out (the holder is cut whole, as for a GoTo).
        bool ActionsOut(PdfDictionary d)
        {
            var first = d.Elements["/A"];
            var additional = OutlineIO.Resolve(d.Elements["/AA"]) as PdfDictionary;
            if (first is null && additional is null) return false;
            actionStack.Clear();
            actionSeen.Clear();
            actionStack.Push((first, 0));
            if (additional is not null)
                foreach (var key in additional.Elements.Keys) actionStack.Push((additional.Elements[key], 0));
            while (actionStack.Count > 0)
            {
                var (item, depth) = actionStack.Pop();
                if (OutlineIO.Resolve(item) is not (PdfDictionary or PdfArray) || !actionSeen.Add((PdfObject)OutlineIO.Resolve(item)!)) continue;
                cut.Work++;
                if (++actionSteps > MaxGraphVisits || depth >= PdfTreeWalk.MaxDepth) return true;
                if (OutlineIO.Resolve(item) is PdfArray list)
                {
                    // Each element is a step, whatever it is (holders sharing an
                    // array of many numbers cost holders × elements otherwise, unspent).
                    foreach (var e in list.Elements)
                    {
                        cut.Work++;
                        if (++actionSteps > MaxGraphVisits) return true;
                        actionStack.Push((e, depth + 1));
                    }
                    continue;
                }
                var action = (PdfDictionary)OutlineIO.Resolve(item)!;
                if (NameOf(action.Elements["/S"]) == "/GoTo" && DestinationOut(action.Elements["/D"], byIndex: true)) return true;
                actionStack.Push((action.Elements["/Next"], depth + 1));
            }
            return false;
        }

        bool ListedOnKept(PdfDictionary d)
        {
            if (!index.Listed.TryGetValue(d, out var listed)) return false;
            if (!listedKept.TryGetValue(d, out var any)) listedKept[d] = any = AnyKept(listed);
            return any;
        }

        bool IsDestinationOut(PdfObject o) =>
            o is PdfArray { Elements.Count: > 0 } dest && IsGonePage(OutlineIO.Resolve(dest.Elements[0]) as PdfObject);

        // A destination to a page left out: an explicit one (its page, or with byIndex, where a GoTo reads one, a page
        // number, as PDFium does), or a name any of whose values leads to one (OutlineIO.DestPage on each); any name when
        // the names were not all read, and any name or string not read as PDFium looks it up (SourceIndex.IsPlainText).
        bool DestinationOut(PdfItem? dest, bool byIndex)
        {
            var d = OutlineIO.Resolve(dest);
            // << /D [...] >>, as OutlineIO.DestPage reads it (not an action, which /AA keeps under /D: walked as an action).
            if (d is PdfDictionary wrapped && wrapped.Elements["/S"] is null) d = OutlineIO.Resolve(wrapped.Elements["/D"]);
            if (d is PdfArray array) return IsDestinationOut(array) || byIndex && IsGoneIndex(OutlineIO.DestPage(source, array, index.PageMap));
            // A name or string item is read, checked and hashed once, however many
            // holders share it (work in its length once, counted).
            if (d is not null && textOut.TryGetValue(d, out var once)) return once;
            if (SourceIndex.TextOf(d) is not { } name) return false;
            cut.Work += 1 + name.Length / 64;
            return textOut[d!] = NameOut(d!, name);
        }

        bool NameOut(PdfItem d, string name)
        {
            // Before the cache, which is by the text read.
            if (!SourceIndex.IsPlainText(d)) return true;
            if (nameOut.TryGetValue(name, out var known)) return known;
            // Names not all read, any name may lead out (a value past those read), as the bookmark writer reads it
            // (the index too, which leaves the names unread).
            if (index.Incomplete || index.NamedDestinationsIncomplete) return nameOut[name] = true;
            if (!index.NamedDestinations.TryGetValue(name, out var values)) return nameOut[name] = false;
            var gone = false;
            foreach (var value in values)
            {
                cut.Work++;
                ct.ThrowIfCancellationRequested();
                if (OutlineIO.Resolve(value) is PdfArray or PdfDictionary && IsGoneIndex(OutlineIO.DestPage(source, value, index.PageMap)))
                {
                    gone = true;
                    break;
                }
            }
            return nameOut[name] = gone;
        }

        bool IsGoneIndex(int page) => page >= 0 && !keptSet.Contains(page);
    }

    /// <summary>
    /// What a source's pages own, read once for every cut of that source: the page objects, the annotations and beads
    /// each page lists, each widget's field chain (as far as Hisui inherits) with the pages of the widgets under it, the fields' full names, the structure
    /// elements by the page each is marked on (its /Pg, or its parent's), the named destinations, and the names each
    /// content stream looks up. With <paramref name="witnessCap"/> &gt; 0 (cuts keeping fewer pages than that, the parts of a
    /// split), also, for every object a page or an owned node reaches, up to that many of them (<see cref="Witnesses"/>)
    /// and the slots every page reaches it in (<see cref="Slots"/>), so that what the pages left out reach is told without
    /// walking every page left out again for each cut.
    /// </summary>
    internal sealed class SourceIndex
    {
        public SourceIndex(PdfDocument source, int witnessCap = 0, CancellationToken ct = default)
        {
            Pages = new PdfPage[source.PageCount];
            for (var i = 0; i < Pages.Length; i++)
            {
                Pages[i] = source.Pages[i];
                PageOf.TryAdd(Pages[i], i);
                PageMap.TryAdd(Pages[i], i);
                Work++;
            }
            // A source PDFsharp may not have read as PDFium does (UnreliableRead).
            Incomplete = UnreliableRead.IsFlagged(source);
            // What each page lists first: a widget's /Parent chain below does not make a note another page lists its own.
            // Every entry is spent (pages sharing one /Annots array of many notes would make pages × notes set
            // entries); past the budget nothing can be told (Incomplete).
            var listing = new GraphBudget(ct);
            for (var i = 0; i < Pages.Length && !Incomplete; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (OutlineIO.Resolve(Pages[i].Elements["/Annots"]) is PdfArray annots)
                    foreach (var item in annots.Elements)
                    {
                        if (!listing.Spend())
                        {
                            Incomplete = true;
                            break;
                        }
                        if (OutlineIO.Resolve(item) is PdfObject o) Add(Listed, o, i);
                    }
            }
            Work += listing.Visits;
            var budget = new GraphBudget(ct);
            if (!Incomplete) ReadFieldKids(source, budget);
            // Only a node of the kind a page owns is owned: an annotation (a dictionary, never a stream) its page lists;
            // that annotation's popup when the popup names it as /Parent; a widget's field chain (WidgetChain: a stream
            // widget's too); a bead its page lists and that bead's thread. Not a popup's or another annotation's /Parent
            // (nothing of it is drawn on the page). Structure elements: ReadStructure. Every entry is spent.
            var depthOnPage = new Dictionary<PdfObject, int>(ReferenceEqualityComparer.Instance);
            var climb = new Stack<(PdfDictionary Node, int Left)>();
            for (var i = 0; i < Pages.Length && !Incomplete; i++)
            {
                ct.ThrowIfCancellationRequested();
                depthOnPage.Clear();
                if (OutlineIO.Resolve(Pages[i].Elements["/Annots"]) is PdfArray annots)
                    foreach (var item in annots.Elements)
                    {
                        if (!budget.Spend())
                        {
                            Incomplete = true;
                            break;
                        }
                        if (OutlineIO.Resolve(item) is not PdfObject o || !IsNode(source, o)) continue;
                        var annot = (PdfDictionary)o;
                        if (IsOwnable(source, annot))
                        {
                            Add(Owners, annot, i);
                            if (OutlineIO.Resolve(annot.Elements["/Popup"]) is PdfObject popup && IsOwnable(source, popup) &&
                                ReferenceEquals(OutlineIO.Resolve(((PdfDictionary)popup).Elements["/Parent"]), annot))
                                Add(Owners, popup, i);
                        }
                        if (NameOf(annot.Elements["/Subtype"]) == "/Widget" && !WidgetChain(source, annot, i, depthOnPage, climb, budget))
                        {
                            Incomplete = true;
                            break;
                        }
                    }
                if (!Incomplete && OutlineIO.Resolve(Pages[i].Elements["/B"]) is PdfArray beads)
                    foreach (var item in beads.Elements)
                    {
                        if (!budget.Spend())
                        {
                            Incomplete = true;
                            break;
                        }
                        if (OutlineIO.Resolve(item) is PdfObject bead && IsOwnable(source, bead))
                        {
                            Add(Owners, bead, i);
                            if (OutlineIO.Resolve(((PdfDictionary)bead).Elements["/T"]) is PdfObject thread && IsOwnable(source, thread))
                                Add(Owners, thread, i);
                        }
                    }
            }
            if (!Incomplete) ReadFieldNames(source, budget);
            if (!Incomplete) ReadStructure(source, ct);
            if (!Incomplete) ReadNamedDestinations(source, budget);
            Work += budget.Visits;
            foreach (var (node, pages) in Owners) AllOwners[node] = pages;
            foreach (var (node, pages) in Structure)
                if (AllOwners.TryGetValue(node, out var had)) AllOwners[node] = [.. had, .. pages];
                else AllOwners[node] = pages;
            if (witnessCap > 0 && !Incomplete) ComputeWitnesses(source, witnessCap, ct);
            WitnessCap = witnessCap;
        }

        /// <summary>Levels above a widget it inherits field entries through: as far as Hisui's own inheritance climbs
        /// (<see cref="PdfTreeWalk.SelfAndAncestors"/>: the widget and <see cref="PdfTreeWalk.MaxDepth"/> − 1 ancestors).</summary>
        internal const int MaxFieldDepth = PdfTreeWalk.MaxDepth - 1;

        /// <summary>
        /// A widget on page <paramref name="page"/> (a dictionary or a stream: Hisui's PageWidgets lists both) owns, with
        /// that page, its field chain: every node up its /Parent (any dictionary or stream, as Hisui's
        /// <see cref="PdfTreeWalk.SelfAndAncestors"/> and PDFium inherit through it, whether or not it names a field type, a
        /// name, a value or kids) and every field whose /Kids lists a node of the chain (<see cref="KidParents"/>: a widget a
        /// field lists without a /Parent back to it is that field's), up to <see cref="MaxFieldDepth"/> levels. A note
        /// another page lists is climbed through but stays that page's (a kept widget can't claim a note of a page left out,
        /// which is then cut whole): it is in <see cref="Fields"/> only. Every node climbed is in <see cref="Fields"/>: one
        /// that widgets on a kept page and on a page left out share is the kept page's leak (<see cref="SpansCut"/>).
        /// Fail-safe: false, so the index is <see cref="Incomplete"/>, where the chain goes on
        /// but can't be followed: a /Parent that is a page or a document node, or a node past the cap that this page has
        /// not climbed already (a loop closing is no cut). <paramref name="depthOnPage"/>: the most levels left with which a
        /// node was already reached from this page, so each node is climbed from a page at most once per depth (N widgets
        /// under one chain cost N + D, not N × D). False past the budget too.
        /// </summary>
        private bool WidgetChain(PdfDocument source, PdfDictionary widget, int page, Dictionary<PdfObject, int> depthOnPage,
            Stack<(PdfDictionary Node, int Left)> climb, GraphBudget budget)
        {
            climb.Clear();
            climb.Push((widget, MaxFieldDepth));
            while (climb.Count > 0)
            {
                var (node, left) = climb.Pop();
                if (depthOnPage.TryGetValue(node, out var had) && had >= left) continue;
                depthOnPage[node] = left;
                if (!budget.Spend()) return false;
                Add(Fields, node, page);
                if (!ReferenceEquals(node, widget) &&
                    !(IsOwnable(source, node) && Listed.ContainsKey(node) && NameOf(node.Elements["/Subtype"]) != "/Widget"))
                    Add(Owners, node, page);
                if (OutlineIO.Resolve(node.Elements["/Parent"]) is PdfDictionary parent && !Up(parent, left)) return false;
                if (KidParents.TryGetValue(node, out var fields))
                    foreach (var field in fields)
                        if (!Up(field, left)) return false;
            }
            return true;

            bool Up(PdfDictionary up, int left)
            {
                if (PageOf.ContainsKey(up) || IsDocumentNode(source, up)) return false;
                if (left == 0) return depthOnPage.ContainsKey(up);
                climb.Push((up, left - 1));
                return true;
            }
        }

        /// <summary>The fields (and other nodes) whose /Kids list a node, read before any chain is climbed: from the form's
        /// /Fields and every widget a page lists, down /Kids and up /Parent, each node once, every entry spent. Pages and
        /// document nodes are never fields here.</summary>
        private Dictionary<PdfObject, List<PdfDictionary>> KidParents { get; } = new(ReferenceEqualityComparer.Instance);

        private void ReadFieldKids(PdfDocument source, GraphBudget budget)
        {
            var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<PdfDictionary>();
            void Push(PdfItem? item)
            {
                if (OutlineIO.Resolve(item) is PdfDictionary d && IsNode(source, d) && seen.Add(d)) stack.Push(d);
            }
            if (OutlineIO.Resolve(source.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary form &&
                OutlineIO.Resolve(form.Elements["/Fields"]) is PdfArray roots)
                foreach (var root in roots.Elements)
                {
                    budget.Poll();
                    Push(root);
                }
            foreach (var annot in Listed.Keys)
            {
                budget.Poll();
                if (annot is PdfDictionary d && NameOf(d.Elements["/Subtype"]) == "/Widget") Push(d);
            }
            while (stack.Count > 0)
            {
                if (!budget.Spend())
                {
                    Incomplete = true;
                    return;
                }
                var node = stack.Pop();
                Push(node.Elements["/Parent"]);
                if (OutlineIO.Resolve(node.Elements["/Kids"]) is not PdfArray kids) continue;
                foreach (var item in kids.Elements)
                {
                    if (!budget.Spend())
                    {
                        Incomplete = true;
                        return;
                    }
                    if (OutlineIO.Resolve(item) is not PdfDictionary kid || !IsNode(source, kid)) continue;
                    if (!KidParents.TryGetValue(kid, out var parents)) KidParents[kid] = parents = [];
                    // Every kid entry of a node is read in
                    // this one loop and the node is popped once, so the node is already among a kid's parents only as its
                    // last one: one comparison per entry (a scan of the list was quadratic in the fields sharing a kid).
                    if (parents.Count == 0 || !ReferenceEquals(parents[^1], node)) parents.Add(node);
                    Push(kid);
                }
            }
        }

        /// <summary>The full names of the field nodes (fields sharing a full name are one field
        /// for <see cref="SpansCut"/>, as Hisui's FillValues writes a value to each of them): every node of a chain with a
        /// name of its own, by its /T and its /Parent ancestors' (as Hisui's PageWidgets names it), and every field Hisui's
        /// <see cref="PdfFormService.WalkFields(PdfArray, string)"/> walks from /Fields, by its route. Each name is a
        /// sequence of the dot-separated parts, interned (two strings are equal when their parts are). The pages of each
        /// name (<see cref="Fields"/> and <see cref="Owners"/> of every node of it) are pooled. A walk Hisui cuts short
        /// (<see cref="PdfTreeWalk.RouteWalk.Exhausted"/>) leaves names unknown: Incomplete.</summary>
        private void ReadFieldNames(PdfDocument source, GraphBudget budget)
        {
            var parts = new List<string>();
            var seen = PdfTreeWalk.NewVisited();
            foreach (var node in Fields.Keys)
            {
                if (node is not PdfDictionary field || PdfFormService.PartialName(field).Length == 0) continue;
                parts.Clear();
                seen.Clear();
                var length = -1; // of the full name: the parts and a dot between each two
                for (PdfDictionary? d = field; d is not null && length <= PdfFormService.MaxFullNameLength && seen.Count < PdfTreeWalk.MaxDepth && seen.Add(d);
                     d = OutlineIO.Resolve(d.Elements["/Parent"]) as PdfDictionary)
                {
                    if (!budget.Spend())
                    {
                        Incomplete = true;
                        return;
                    }
                    if (PdfFormService.PartialName(d) is not { Length: > 0 } t) continue;
                    parts.Add(t);
                    length += 1 + t.Length;
                }
                // A full name longer than Hisui fills (FillValues walks no such name) is no
                // name here; the climb stops as soon as it is past that length, so a megabyte /T costs one step.
                if (length > PdfFormService.MaxFullNameLength) continue;
                var id = 0;
                for (var i = parts.Count - 1; i >= 0; i--)
                    if (!NameId(id, parts[i], budget, out id))
                    {
                        Incomplete = true;
                        return;
                    }
                Name(field, id);
            }
            if (OutlineIO.Resolve(source.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary form &&
                OutlineIO.Resolve(form.Elements["/Fields"]) is PdfArray roots)
            {
                var walk = new PdfTreeWalk.RouteWalk("page import field");
                foreach (var (name, field) in PdfFormService.WalkFields(roots, "", walk))
                {
                    if (!budget.Spend() || !NameId(0, name, budget, out var id))
                    {
                        Incomplete = true;
                        return;
                    }
                    Name(field, id);
                }
                if (walk.Exhausted)
                {
                    Incomplete = true;
                    return;
                }
            }
            // Pooled only where a name has more than one node: a node alone under its name spans the cut by its own pages.
            var nodesOf = new Dictionary<int, List<PdfObject>>();
            foreach (var (node, ids) in _namesOf)
                foreach (var id in ids)
                {
                    if (!nodesOf.TryGetValue(id, out var nodes)) nodesOf[id] = nodes = [];
                    nodes.Add(node);
                }
            foreach (var (id, nodes) in nodesOf)
            {
                if (nodes.Count < 2) continue;
                var pooled = _namePages[id] = [];
                foreach (var node in nodes)
                {
                    Fields.TryGetValue(node, out var widgetPages);
                    Owners.TryGetValue(node, out var owners);
                    foreach (var p in (widgetPages ?? []).Concat(owners ?? []))
                    {
                        if (!budget.Spend())
                        {
                            Incomplete = true;
                            return;
                        }
                        pooled.Add(p);
                    }
                }
            }

            void Name(PdfObject node, int id)
            {
                Work++;
                if (!_namesOf.TryGetValue(node, out var ids)) _namesOf[node] = ids = [];
                ids.Add(id);
            }
        }

        private readonly Dictionary<(int Parent, string Part), int> _nameIds = [];
        private readonly Dictionary<PdfObject, HashSet<int>> _namesOf = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, HashSet<int>> _namePages = [];

        /// <summary>Name parts interned (<see cref="NameId"/>), for tests.</summary>
        internal int NamePartCount => _nameIds.Count;

        /// <summary>The name <paramref name="parent"/> (0: none) followed by the dot-separated parts of <paramref name="part"/>
        /// (<paramref name="id"/>). Every segment is spent, and one more per
        /// <see cref="NameChunk"/> characters of it (what hashing it costs), so no /T layout interns more than the budget;
        /// false past the budget (the caller's index is Incomplete).</summary>
        private bool NameId(int parent, string part, GraphBudget budget, out int id)
        {
            id = parent;
            for (var start = 0; ; )
            {
                var end = part.IndexOf('.', start);
                if (end < 0) end = part.Length;
                for (var spent = 0; spent <= (end - start) / NameChunk; spent++)
                    if (!budget.Spend()) return false;
                var segment = part[start..end];
                if (!_nameIds.TryGetValue((id, segment), out var next)) _nameIds[(id, segment)] = next = _nameIds.Count + 1;
                id = next;
                if (end == part.Length) return true;
                start = end + 1;
            }
        }

        private const int NameChunk = 64;

        /// <summary>Every named destination of the source, by name: the catalog's /Dests and the /Names /Dests tree (to
        /// 32 levels, as <see cref="OutlineIO.DestPage"/> and PDFium look them up), each name with every value it is given
        /// (one may lead to a page left out where another does not). Read once, before any cut takes an entry out. Not all
        /// read (<see cref="NamedDestinationsIncomplete"/>): past the budget, each node and each pair of a /Names array
        /// spending one visit (nodes sharing one array would add it once each, unspent), or a name or string key
        /// not read as PDFium looks it up (<see cref="IsPlainText"/>).</summary>
        private void ReadNamedDestinations(PdfDocument source, GraphBudget budget)
        {
            var catalog = source.Internals.Catalog;
            if (OutlineIO.Resolve(catalog.Elements["/Dests"]) is PdfDictionary dests)
                foreach (var key in dests.Elements.Keys)
                {
                    budget.Poll();
                    if (!IsPlainName(key))
                    {
                        NamedDestinationsIncomplete = true; // two such keys may be one here (U+FFFD); NUL, 0x7F; long; #
                        return;
                    }
                    AddName(key[1..], dests.Elements[key]);
                }
            if (OutlineIO.Resolve(catalog.Elements["/Names"]) is not PdfDictionary names ||
                OutlineIO.Resolve(names.Elements["/Dests"]) is not PdfDictionary tree) return;
            var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<(PdfDictionary Node, int Depth)>();
            stack.Push((tree, 0));
            while (stack.Count > 0)
            {
                if (!budget.Spend())
                {
                    NamedDestinationsIncomplete = true;
                    return;
                }
                var (node, depth) = stack.Pop();
                if (depth > 32)
                {
                    // Not read: its parent, marked seen at level 32, is not walked again from a shorter path, so
                    // the names below may never be read. Before the seen check: a deep visit marks nothing.
                    NamedDestinationsIncomplete = true;
                    continue;
                }
                if (!seen.Add(node)) continue;
                if (OutlineIO.Resolve(node.Elements["/Names"]) is PdfArray pairs)
                    for (var i = 0; i + 1 < pairs.Elements.Count; i += 2)
                    {
                        if (!budget.Spend() || !IsPlainText(pairs.Elements[i]))
                        {
                            NamedDestinationsIncomplete = true;
                            return;
                        }
                        if (TextOf(pairs.Elements[i]) is { } name) AddName(name, pairs.Elements[i + 1]);
                    }
                if (OutlineIO.Resolve(node.Elements["/Kids"]) is PdfArray kids)
                    foreach (var kid in kids.Elements)
                        if (OutlineIO.Resolve(kid) is PdfDictionary k) stack.Push((k, depth + 1));
            }

            void AddName(string name, PdfItem? value)
            {
                Work++;
                if (value is null) return;
                if (!NamedDestinations.TryGetValue(name, out var list)) NamedDestinations[name] = list = [];
                list.Add(value);
            }
        }

        /// <summary>A destination name: a name (without its slash) or a string, direct or indirect.</summary>
        internal static string? TextOf(PdfItem? item) => OutlineIO.Resolve(item) switch
        {
            PdfString s => s.Value,
            PdfStringObject s => s.Value,
            PdfName n => n.Value[1..],
            PdfNameObject n => n.Value[1..],
            _ => null,
        };

        /// <summary>Whether a destination name or string reads here
        /// as PDFium looks it up: no character above 0x7F (PDFsharp decodes a name as UTF-8, an invalid sequence as U+FFFD,
        /// so /S#e9 and /S#ff are one key, and a string one byte to one character, where PDFium looks up the bytes) and,
        /// for a string, no byte order mark (one PDFsharp decodes as UTF-16 or UTF-8, as PDFium may not). Fail-safe: such a
        /// name may lead anywhere (test PdfSharp_ReadsDestinationNamesAndStringsAbove0x7F). Plain is every character in 0x20-0x7E (PDFium compares up to a NUL
        /// and reads 0x7F as U+0000; PDFsharp reads /S#zz as "S\0"), and anything not a name or string is not plain (a
        /// tree key PDFium reads as text: a stream's data, else ""). A name longer than <see cref="MaxPlainName"/> characters (PDFium keeps its first 255
        /// bytes after the slash, PDFsharp the whole name), and a string read from a hex literal (PDFium skips a byte that
        /// is no hex digit, PDFsharp reads it as 0: &lt;4z44&gt; is "D@" there, "@D" here) or indirect (PDFsharp does not
        /// keep that an indirect string was hex), are not plain. PDFsharp
        /// reads '#', a hex digit and a whitespace or delimiter as one byte, the latter as 0, and goes on with the name, where
        /// PDFium ends the name and keeps "#4" (/S#4 then a space is "S@" here, "S#4" there): a name or string with '#' is not
        /// plain. Such a source is not read at all (<see cref="UnreliableRead"/>, <see cref="Incomplete"/>); a
        /// '#' read here (/S#23, (S#4)) stays not plain, whatever opened the source.</summary>
        internal static bool IsPlainText(PdfItem? item) => OutlineIO.Resolve(item) switch
        {
            PdfString s => s.Encoding != PdfStringEncoding.Unicode && !s.HexLiteral && IsPlain(s.Value),
            PdfName n => IsPlainName(n.Value),
            PdfNameObject n => IsPlainName(n.Value),
            _ => false, // a PdfStringObject too
        };

        private static bool IsPlain(string text) => !text.AsSpan().ContainsAnyExceptInRange(' ', '~') && !text.Contains('#');

        /// <summary>Longest plain name, its slash not counted: 255 bytes, each character 3 as #xx.</summary>
        private const int MaxPlainName = 255 / 3;

        /// <summary>A name with its slash, as PDFsharp reads it (a name object's value, a dictionary key).</summary>
        private static bool IsPlainName(string name) => name.Length - 1 <= MaxPlainName && IsPlain(name);

        /// <summary>A node a page may own as an annotation, a popup or a bead: a dictionary (never a stream, an array, a
        /// page, a page tree node or the catalog).</summary>
        private bool IsOwnable(PdfDocument source, PdfObject o) =>
            o is PdfDictionary { Stream: null } && IsNode(source, o);

        /// <summary>A dictionary or a stream that is no page and no document node: what a structure element or a
        /// widget's field may be (a stream's dictionary reads as either).</summary>
        private bool IsNode(PdfDocument source, PdfObject o) =>
            o is PdfDictionary && !PageOf.ContainsKey(o) && !IsDocumentNode(source, o);

        public PdfPage[] Pages { get; }

        public Dictionary<PdfObject, int> PageOf { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary><see cref="PageOf"/> as <see cref="OutlineIO.DestPage"/> takes it.</summary>
        public Dictionary<PdfDictionary, int> PageMap { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Widgets and their /Parent chains (<see cref="WidgetChain"/>), by the pages of the widgets.</summary>
        public Dictionary<PdfObject, HashSet<int>> Fields { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Named destinations (<see cref="ReadNamedDestinations"/>).</summary>
        public Dictionary<string, List<PdfItem>> NamedDestinations { get; } = new(StringComparer.Ordinal);

        /// <summary>The name tree of destinations was larger than the budget, or deeper than 32 levels by some path: any
        /// name may lead anywhere (also one found, by a value not read).</summary>
        public bool NamedDestinationsIncomplete { get; private set; }

        /// <summary>Whether <paramref name="o"/>, which the kept pages bring along, is a widget or a node of a widget's
        /// field chain (<see cref="WidgetChain"/>) with a page left out among those of its widgets (<see cref="Fields"/>)
        /// and those owning it (a page listing it), or a field node whose full name (<see cref="ReadFieldNames"/>) is
        /// shared with such pages: a field spanning the cut. All of it is copied with the kept widget, the values the page
        /// left out was filled with included, however the kept widget is drawn and whether or not /Kids lists it (product
        /// decisions, rounds 11 and 12: leaky). <paramref name="work"/>: units spent (each page looked at).</summary>
        public bool SpansCut(PdfObject o, HashSet<int> kept, ref long work)
        {
            if (Fields.TryGetValue(o, out var widgetPages))
            {
                if (HasLeftOut(widgetPages, kept, ref work)) return true;
                if (Owners.TryGetValue(o, out var owners) && HasLeftOut(owners, kept, ref work)) return true;
            }
            if (_namesOf.TryGetValue(o, out var ids))
                foreach (var id in ids)
                    if (_namePages.TryGetValue(id, out var pooled) && HasLeftOut(pooled, kept, ref work)) return true;
            return false;
        }

        /// <summary>Whether <paramref name="pages"/> holds a page left out, in work at most the smaller set (counted).</summary>
        private static bool HasLeftOut(HashSet<int> pages, HashSet<int> kept, ref long work)
        {
            if (pages.Count > kept.Count) return true; // more pages than are kept: one is left out
            work += pages.Count;
            foreach (var p in pages)
                if (!kept.Contains(p)) return true;
            return false;
        }

        /// <summary>Annotations, by the pages whose /Annots list them.</summary>
        public Dictionary<PdfObject, HashSet<int>> Listed { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Annotations, their popups, a widget's /Parent chain, beads and their threads, by the pages of the
        /// annotations and beads at or under them: one that no kept page has belongs to the pages left out.</summary>
        public Dictionary<PdfObject, HashSet<int>> Owners { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Structure elements (and their marked-content and object references), by the page each is marked on:
        /// its own /Pg, else its parent element's (ISO 32000-1 14.7.2).</summary>
        public Dictionary<PdfObject, HashSet<int>> Structure { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary><see cref="Owners"/> and <see cref="Structure"/> together (a node in both: the pages of both).</summary>
        private Dictionary<PdfObject, HashSet<int>> AllOwners { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>What the pages own can't be told: the pages' /Annots or /B entries, the field chains and names, or the
        /// structure tree were larger than <see cref="MaxGraphVisits"/>, a field chain went on past where it can be
        /// followed (<see cref="WidgetChain"/>), or Hisui's own field walk was cut short (<see cref="ReadFieldNames"/>).
        /// Or PDFsharp may not have read the source as PDFium does (<see cref="UnreliableRead.IsFlagged"/>).</summary>
        public bool Incomplete { get; private set; }

        /// <summary>The resource names each content stream looks up (null: can't be told), read once.</summary>
        public Dictionary<PdfDictionary, List<(ResourceKind, string)>?> Names { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Every object some page reaches (not through /Parent or /P, not into other pages, the page tree or the
        /// catalog), with the sources reaching it, at most <see cref="WitnessCap"/> of them: a page's index, or
        /// <see cref="Pages"/>.Length + i for <see cref="SharedOwned"/>[i]. Null when not computed or past
        /// <see cref="MaxGraphVisits"/>.</summary>
        public Dictionary<PdfObject, List<int>>? Witnesses { get; private set; }

        /// <summary>With <see cref="Witnesses"/>: the slot every source reaches each object in (one slot, or
        /// <see cref="Slot.Unknown"/>).</summary>
        public Dictionary<PdfObject, Slot>? Slots { get; private set; }

        /// <summary>Owned nodes (<see cref="Owners"/>, <see cref="Structure"/>) of more than one page: each is a source
        /// of <see cref="Witnesses"/> of its own, left out when none of its pages is kept.</summary>
        public List<PdfObject> SharedOwned { get; } = [];

        public int WitnessCap { get; }

        /// <summary>Units of work spent building the index.</summary>
        public long Work { get; private set; }

        /// <summary>The pages owning <paramref name="o"/> (an annotation, a field node, a bead, a structure element).</summary>
        public bool TryGetOwners(PdfObject o, out HashSet<int> owners) => AllOwners.TryGetValue(o, out owners!);

        /// <summary>Whether a witness list holds as many pseudo-sources (<see cref="SharedOwned"/>) as the cap: another one,
        /// left out, may be missing from it. Page sources need no such clause: a full list of them holds a page left out
        /// (a cut with witnesses keeps fewer pages than the cap).</summary>
        public bool PseudoSourcesFull(List<int> sources) => sources.Count(s => s >= Pages.Length) >= WitnessCap;

        private void Add(Dictionary<PdfObject, HashSet<int>> map, PdfObject o, int page)
        {
            Work++;
            if (!map.TryGetValue(o, out var pages)) map[o] = pages = [];
            pages.Add(page);
        }

        // The structure tree from the catalog down its /K entries, each element with the page it is marked on.
        private void ReadStructure(PdfDocument source, CancellationToken ct)
        {
            if (OutlineIO.Resolve(source.Internals.Catalog.Elements["/StructTreeRoot"]) is not PdfDictionary root) return;
            var budget = new GraphBudget(ct);
            var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance) { root };
            var stack = new Stack<(PdfItem? Kids, int Page)>();
            stack.Push((root.Elements["/K"], -1));
            while (stack.Count > 0)
            {
                Work++;
                if (!budget.Spend())
                {
                    Incomplete = true;
                    return;
                }
                var (kids, page) = stack.Pop();
                if (OutlineIO.Resolve(kids) is not PdfObject o || PageOf.ContainsKey(o) || !seen.Add(o)) continue;
                if (o is PdfArray array)
                    foreach (var e in array.Elements) stack.Push((e, page));
                else if (IsNode(source, o))
                {
                    // Owned: a structure element (/S, typed /StructElem or not typed; a stream's dictionary reads as one, as
                    // a field's does), a marked-content reference, an object reference. Anything else under /K (a
                    // dictionary of another kind) is no one's.
                    var element = (PdfDictionary)o;
                    var type = NameOf(element.Elements["/Type"]);
                    if (type is not ("/MCR" or "/OBJR") && (type is not (null or "/StructElem") || NameOf(element.Elements["/S"]) is null)) continue;
                    var own = OutlineIO.Resolve(element.Elements["/Pg"]) is PdfObject pg && PageOf.TryGetValue(pg, out var p) ? p : page;
                    if (own >= 0) Add(Structure, element, own);
                    if (type is null or "/StructElem") stack.Push((element.Elements["/K"], own));
                }
            }
        }

        // Each source's reach, keeping at most `cap` sources per object. An object that has `cap` of them already is not
        // walked below again: everything under it has those sources too (each was walked below it when it was added).
        // The slot of every edge walked is the one the role walk over every page gives it (Slots).
        private void ComputeWitnesses(PdfDocument source, int cap, CancellationToken ct)
        {
            var budget = new GraphBudget(ct);
            bool IsStop(PdfObject o) => PageOf.ContainsKey(o) || ReferenceEquals(o, source.Pages) || ReferenceEquals(o, source.Internals.Catalog);
            var roles = new RoleReach();
            var complete = roles.Walk(Pages, null, budget, IsStop);
            Work += budget.Visits;
            if (!complete) return;
            var witnesses = new Dictionary<PdfObject, List<int>>(ReferenceEqualityComparer.Instance);
            var slots = new Dictionary<PdfObject, Slot>(ReferenceEqualityComparer.Instance);
            var ownedBy = new List<PdfObject>[Pages.Length];
            foreach (var (node, owners) in AllOwners)
            {
                if (owners.Count == 1) (ownedBy[owners.First()] ??= []).Add(node);
                else SharedOwned.Add(node);
            }
            var stack = new Stack<PdfObject>();
            for (var s = 0; s < Pages.Length + SharedOwned.Count; s++)
            {
                var pseudo = s >= Pages.Length;
                if (!pseudo)
                {
                    stack.Push(Pages[s]);
                    foreach (var node in ownedBy[s] ?? []) Witness(node, null);
                }
                else Witness(SharedOwned[s - Pages.Length], null);
                while (stack.Count > 0)
                {
                    if (!budget.Spend()) return;
                    Work++;
                    var from = stack.Pop();
                    foreach (var (key, i, to) in Edges(from))
                    {
                        budget.Poll();
                        // Up (/Parent, /P) never: what a source owns up there is a source of its own (seeded above).
                        // Every other edge enters what it leads to, whoever owns it.
                        if (IsStop(to) || key is "/Parent" or "/P" || !IsTracked(to)) continue;
                        Witness(to, roles.SlotOf(from, key, i, to));
                    }
                }

                // An owned node is a root (slot null): reached by no role, unless a page lists it (an annotation). Page
                // sources and pseudo-sources are capped apart (PseudoSourcesFull).
                void Witness(PdfObject o, Slot? slot)
                {
                    if (slot is { } reached) slots[o] = slots.TryGetValue(o, out var had) ? Combine(had, reached) : reached;
                    else if (!Listed.ContainsKey(o)) slots[o] = Slot.Unknown;
                    if (!witnesses.TryGetValue(o, out var list)) witnesses[o] = list = [];
                    Work += list.Count; // the list is scanned (at most twice the cap)
                    if (list.Contains(s)) return;
                    var same = 0;
                    foreach (var w in list)
                        if ((w >= Pages.Length) == pseudo) same++;
                    if (same >= cap) return;
                    list.Add(s);
                    stack.Push(o);
                }
            }
            Witnesses = witnesses;
            Slots = slots;
        }

        /// <summary>Whether witness source <paramref name="s"/> is left out of a cut keeping <paramref name="kept"/>.</summary>
        public bool IsLeftOut(int s, HashSet<int> kept, Func<HashSet<int>, bool> anyKept) =>
            s < Pages.Length ? !kept.Contains(s) : !(TryGetOwners(SharedOwned[s - Pages.Length], out var owners) && anyKept(owners));
    }

    /// <summary>The keys of a page that PDFsharp's page import copies (PdfPages.ImportExternalPage; test
    /// PdfSharp_PageImportCopiesOnlyTheBoxesRotateResourcesContentsAndAnnots): nothing else of a kept page comes along.</summary>
    private static readonly HashSet<string> ImportedPageKeys =
        ["/Resources", "/Contents", "/Annots", "/MediaBox", "/CropBox", "/BleedBox", "/TrimBox", "/ArtBox", "/Rotate"];

    /// <summary>What an object is to a renderer drawing a page (<see cref="ReadAsDrawn"/>): each role reads only the keys
    /// a renderer reads for that kind of object, and each such key gives the role of what it holds. A role reads only the
    /// kind of object it names: a dictionary role never a stream, a stream role only a stream (of its type where the type
    /// is a key: /FunctionType, /PatternType, /ShadingType, /HalftoneType, an ICC profile's /N).</summary>
    internal enum Role
    {
        /// <summary>A page: its /Resources, /Contents, /Annots, /Group and boxes.</summary>
        Page,
        /// <summary>A page's /Contents: a stream or an array of streams (<see cref="ContentPart"/>).</summary>
        Content, ContentPart,
        /// <summary>A stream read as data (a font file, a CMap, a lookup table, JBIG2 globals): its filter parameters only.</summary>
        Stream,
        /// <summary>Filter parameters, or an array of them.</summary>
        DecodeParms,
        /// <summary>An array of numbers or names (/BBox, /Matrix, /Widths, /ProcSet, /Decode, a dash pattern …), arrays
        /// nested in it included: a dictionary or stream referenced from it is not read.</summary>
        Numbers,
        /// <summary>A dictionary of numbers, names and strings (/CIDSystemInfo, /Style, usage entries): nothing below it.</summary>
        Leaf,
        Resources,
        // Maps of names (every key read): their entries.
        FontMap, XObjectMap, ExtGStateMap, ColorSpaceMap, PatternMap, ShadingMap, PropertiesMap,
        GlyphMap, ColorantMap, DescriptorMap, FunctionMap,
        XObject, Form, Glyph, Image, Group,
        Font, Fonts, FontDescriptor, Encoding,
        ExtGState, FontSetting, SoftMask, Halftone, HalftoneComponent, Function,
        Pattern, Shading, ColorSpace, Icc, CieParameters, DeviceNAttributes, Process, MixingHints,
        OptionalContent, OptionalContentList, Usage,
        /// <summary>A page's /Annots; an annotation; its /AP; one of /N, /R, /D (a stream, or states by name); /MK.</summary>
        Annots, Annotation, Appearances, Appearance, AppearanceCharacteristics,
        /// <summary>An indirect string or name, read where a role reads one (<see cref="ReadsString"/>, <see cref="ReadsName"/>).</summary>
        String, Name,
        /// <summary>Reached by a key or place no role reads (<see cref="Slot.Unknown"/>).</summary>
        Unknown,
    }

    /// <summary>
    /// How an object is reached: the role it is read in and the key (or place) it is read under. Each kind of key has a
    /// namespace of its own, told by how the key starts, so two kinds never give one slot: a dictionary key ("/X", a PDF
    /// name); a place in an array ("[i]") or an element of a list ("[]"); an entry of a map whose names are aliases
    /// (resources, colorants, /FD, /DotGain: "map " and the map's own key); a Type 3 glyph ("glyph " and its name) and an
    /// appearance state ("state " and its name), whose names select what is drawn; a type 5 halftone's component
    /// ("component"); an indirect string or name (roles <see cref="Role.String"/> and <see cref="Role.Name"/> only: the
    /// kind of its holder, <see cref="ValueSlot"/>, a space, the key or place). <see cref="Unknown"/>: through a key or place no role reads, or
    /// more than one slot.
    /// </summary>
    internal readonly record struct Slot(Role Role, string Key)
    {
        public static readonly Slot Unknown = new(Role.Unknown, "");
    }

    private const string ListSlot = "[]", ComponentSlot = "component";

    private static string PlaceSlot(int i) => $"[{i}]";

    private static string MapSlot(string mapKey) => "map " + mapKey;

    private static string GlyphSlot(string name) => "glyph " + name;

    private static string StateSlot(string name) => "state " + name;

    /// <summary>An indirect string or name: the kind of its holder (its role; for <see cref="Role.Leaf"/>, also the key
    /// the leaf is read under: a /CIDSystemInfo is no /User), a space, the key or place.</summary>
    private static string ValueSlot(Role holder, string? leafKey, string keyOrPlace) =>
        holder == Role.Leaf ? $"{holder}{leafKey} {keyOrPlace}" : $"{holder} {keyOrPlace}";

    /// <summary>The role <paramref name="node"/> is read in when reached in <paramref name="role"/>: an XObject as a form
    /// or an image, an appearance stream as a form, a dictionary in an optional content list as optional content.</summary>
    private static Role ReadRole(PdfObject node, Role role) => role switch
    {
        Role.XObject => node is PdfDictionary x && NameOf(x.Elements["/Subtype"]) == "/Image" ? Role.Image : Role.Form,
        Role.Appearance when node is PdfDictionary { Stream: not null } => Role.Form,
        Role.OptionalContentList when node is PdfDictionary => Role.OptionalContent,
        _ => role,
    };

    private static Slot Combine(Slot a, Slot b) => a == b ? a : Slot.Unknown;

    private static ulong Bit(Role role) => 1UL << (int)role;

    /// <summary>The entries of a map of names (<paramref name="map"/>), in the role they are read in; null for a role that
    /// is not a map.</summary>
    private static Role? EntryRole(Role map) => map switch
    {
        Role.FontMap => Role.Font,
        Role.XObjectMap => Role.XObject,
        Role.ExtGStateMap => Role.ExtGState,
        Role.ColorSpaceMap or Role.ColorantMap => Role.ColorSpace,
        Role.PatternMap => Role.Pattern,
        Role.ShadingMap => Role.Shading,
        Role.PropertiesMap => Role.OptionalContent,
        Role.GlyphMap => Role.Glyph,
        Role.DescriptorMap => Role.FontDescriptor,
        Role.FunctionMap => Role.Function,
        _ => null,
    };

    /// <summary>The slot key of every entry of a map whose names are aliases; null where the name is the key (glyphs).</summary>
    private static string? MapKey(Role map) => map switch
    {
        Role.FontMap => "/Font",
        Role.XObjectMap => "/XObject",
        Role.ExtGStateMap => "/ExtGState",
        Role.ColorSpaceMap => "/ColorSpace",
        Role.PatternMap => "/Pattern",
        Role.ShadingMap => "/Shading",
        Role.PropertiesMap => "/Properties",
        Role.ColorantMap => "/Colorants",
        Role.DescriptorMap => "/FD",
        Role.FunctionMap => "/DotGain",
        _ => null,
    };

    private static Role MapOf(ResourceKind kind) => kind switch
    {
        ResourceKind.Font => Role.FontMap,
        ResourceKind.XObject => Role.XObjectMap,
        ResourceKind.ExtGState => Role.ExtGStateMap,
        ResourceKind.ColorSpace => Role.ColorSpaceMap,
        ResourceKind.Pattern => Role.PatternMap,
        ResourceKind.Shading => Role.ShadingMap,
        _ => Role.PropertiesMap,
    };

    /// <summary>Usage entries a viewer reads (ISO 32000-1 8.11.4.4).</summary>
    private static readonly string[] UsageKeys = ["/CreatorInfo", "/Language", "/Export", "/Zoom", "/Print", "/View", "/User", "/PageElement"];

    /// <summary>
    /// Keys of an object read in <paramref name="role"/> whose string a viewer reads (to draw, or to show beside the page:
    /// a layer's name, a field's value, a font's name). A date (/LastModified, which ISO 32000 gives forms with
    /// /PieceInfo) is read on any object.
    /// </summary>
    private static bool ReadsString(Role role, string key, PdfDictionary holder, string? leafKey) => key == "/LastModified" || role switch
    {
        // Each leaf by the key it is read under (LeafKeys): a /CIDSystemInfo reads no /Name.
        Role.Leaf => key is "/Registry" or "/Ordering" or "/Panose" or "/Creator" or "/Lang" or "/Name" &&
                     leafKey is not null && LeafKeys.TryGetValue(leafKey, out var leaf) && leaf.Contains(key),
        // An optional content group's name (a membership dictionary or another property list has none).
        Role.OptionalContent or Role.OptionalContentList => key is "/Name" && NameOf(holder.Elements["/Type"]) == "/OCG",
        Role.FontDescriptor => key is "/CharSet" or "/FontFamily",
        Role.Halftone or Role.HalftoneComponent => key is "/HalftoneName",
        Role.Annotation => key is "/Contents" or "/T" or "/TU" or "/TM" or "/NM" or "/M" or "/CreationDate" or "/Subj" or "/DA" or "/DS" or "/RC" or "/V" or "/DV",
        Role.AppearanceCharacteristics => key is "/CA" or "/RC" or "/AC",
        _ => false,
    };

    /// <summary>A string in an array read in <paramref name="role"/>: only an indexed colour space's lookup table.</summary>
    private static bool ReadsStringAt(Role role, PdfArray array, int i) =>
        role == Role.ColorSpace && i == 3 && (OutlineIO.Resolve(array.Elements[0]) as PdfName)?.Value is "/Indexed" or "/I";

    /// <summary>Keys of an object read in <paramref name="role"/> under which any name is read (a font's name, a
    /// resource or colour space looked up by name, a CMap's, an appearance state, a field's state, a destination's name):
    /// ISO 32000 gives them no fixed set of values. Under any other key a name is read only when it is one of
    /// <see cref="NameDomains"/>.</summary>
    private static bool ReadsName(Role role, string key) => role switch
    {
        Role.Font => key is "/BaseFont" or "/Name" or "/Encoding",
        Role.FontDescriptor => key is "/FontName" or "/Lang",
        Role.Form => key is "/Name",
        Role.Image => key is "/Name" or "/ColorSpace",
        Role.Group => key is "/CS",
        Role.Icc => key is "/Alternate",
        Role.Shading or Role.Process => key is "/ColorSpace",
        Role.Stream or Role.Encoding => key is "/CMapName" or "/UseCMap",
        Role.DecodeParms => key is "/Name",
        Role.Annotation => key is "/AS" or "/Name" or "/V" or "/DV" or "/Dest" or "/3DV",
        _ => false,
    };

    // Before NameDomains, which reads it (static fields are set in the order written).
    private static readonly HashSet<string> ProcSetNames = ["/PDF", "/Text", "/ImageB", "/ImageC", "/ImageI"];

    private static readonly HashSet<string> FilterNames = ["/ASCIIHexDecode", "/ASCII85Decode", "/LZWDecode", "/FlateDecode",
        "/RunLengthDecode", "/CCITTFaxDecode", "/JBIG2Decode", "/DCTDecode", "/JPXDecode", "/Crypt", "/AHx", "/A85", "/LZW", "/Fl", "/RL",
        "/CCF", "/DCT"];

    private static HashSet<string> Names(params string[] names) => names.Select(n => "/" + n).ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> Intents = Names("AbsoluteColorimetric", "RelativeColorimetric", "Saturation", "Perceptual");
    private static readonly HashSet<string> BlendModes = Names("Normal", "Compatible", "Multiply", "Screen", "Overlay", "Darken", "Lighten",
        "ColorDodge", "ColorBurn", "HardLight", "SoftLight", "Difference", "Exclusion", "Hue", "Saturation", "Color", "Luminosity");
    private static readonly HashSet<string> OnOff = Names("ON", "OFF");
    private static readonly HashSet<string> OptionalContentIntents = Names("View", "Design", "All");
    private static readonly HashSet<string> ColorSpaceFamilies = Names("DeviceGray", "DeviceRGB", "DeviceCMYK", "CalGray", "CalRGB", "CalCMYK",
        "Lab", "ICCBased", "Indexed", "I", "Pattern", "Separation", "DeviceN", "G", "RGB", "CMYK");

    /// <summary>
    /// The names ISO 32000 lets a key hold where it holds one of a fixed set (types, subtypes, filters, intents, blend
    /// modes, transfer and halftone defaults, encodings, states, policies …; ISO 32000-1 tables 5, 33, 89, 93, 111, 114,
    /// 122, 130, 136, 144, 147, 164, 168, 174, 175, 184, 188, 189, 194, 218, 220, 252). A name outside the set is read by
    /// no viewer: it goes along unread (<see cref="UnreadScalar"/>).
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> NameDomains = new(StringComparer.Ordinal)
    {
        ["/Type"] = Names("XObject", "Font", "FontDescriptor", "Encoding", "CMap", "ExtGState", "Mask", "Halftone", "Pattern", "Group", "OCG",
            "OCMD", "Annot", "Metadata", "EmbeddedFile", "Ind", "Ttl", "Org", "CryptFilterDecodeParms", "3D"),
        ["/Subtype"] = Names("Form", "Image", "PS", "Type0", "Type1", "MMType1", "Type3", "TrueType", "CIDFontType0", "CIDFontType2",
            "Type1C", "CIDFontType0C", "OpenType", "XML", "Text", "Link", "FreeText", "Line", "Square", "Circle", "Polygon", "PolyLine",
            "Highlight", "Underline", "Squiggly", "StrikeOut", "Stamp", "Caret", "Ink", "Popup", "FileAttachment", "Sound", "Movie", "Widget",
            "Screen", "PrinterMark", "TrapNet", "Watermark", "3D", "Redact", "Projection", "RichMedia", "DeviceN", "NChannel", "Artwork",
            "Technical", "Trapping", "PrintersMarks", "HF", "FG", "BG", "L"),
        ["/S"] = Names("Transparency", "Alpha", "Luminosity", "A", "P"),
        ["/Filter"] = FilterNames,
        ["/FFilter"] = FilterNames,
        ["/Intent"] = [.. Intents, .. OptionalContentIntents],
        ["/RI"] = Intents,
        ["/BM"] = BlendModes,
        ["/TR"] = Names("Identity", "Default"),
        ["/TR2"] = Names("Identity", "Default"),
        ["/TransferFunction"] = Names("Identity", "Default"),
        ["/BG2"] = Names("Default"),
        ["/UCR2"] = Names("Default"),
        ["/HT"] = Names("Default"),
        ["/SMask"] = Names("None"),
        ["/BaseEncoding"] = Names("StandardEncoding", "MacRomanEncoding", "WinAnsiEncoding", "MacExpertEncoding"),
        ["/CIDToGIDMap"] = Names("Identity"),
        ["/ToUnicode"] = Names("Identity-H", "Identity-V"),
        ["/FontStretch"] = Names("UltraCondensed", "ExtraCondensed", "Condensed", "SemiCondensed", "Normal", "SemiExpanded", "Expanded",
            "ExtraExpanded", "UltraExpanded"),
        ["/SpotFunction"] = Names("SimpleDot", "InvertedSimpleDot", "DoubleDot", "InvertedDoubleDot", "CosineDot", "Double", "InvertedDouble",
            "Line", "LineX", "LineY", "Round", "Ellipse", "EllipseA", "InvertedEllipseA", "EllipseB", "EllipseC", "InvertedEllipseC", "Square",
            "Cross", "Rhomboid", "Diamond"),
        ["/P"] = Names("AllOn", "AnyOn", "AnyOff", "AllOff"),
        ["/UseBlackPtComp"] = Names("ON", "OFF", "Default"),
        ["/ViewState"] = OnOff,
        ["/PrintState"] = OnOff,
        ["/ExportState"] = OnOff,
        ["/Preferred"] = OnOff,
        ["/SW"] = Names("A", "B", "S", "N"),
        ["/H"] = Names("N", "I", "O", "P", "T"),
        ["/RT"] = Names("R", "Group"),
        ["/State"] = Names("Marked", "Unmarked", "Accepted", "Rejected", "Cancelled", "Completed", "None"),
        ["/StateModel"] = Names("Marked", "Review"),
        ["/LE"] = Names("None", "Square", "Circle", "Diamond", "OpenArrow", "ClosedArrow", "Butt", "ROpenArrow", "RClosedArrow", "Slash"),
        ["/FT"] = Names("Btn", "Tx", "Ch", "Sig"),
        ["/Sy"] = Names("P", "S", "None"),
        ["/CP"] = Names("Inline", "Top"),
        ["/IT"] = Names("FreeText", "FreeTextCallout", "FreeTextTypeWriter", "LineArrow", "LineDimension", "PolygonCloud", "PolyLineDimension",
            "PolygonDimension", "StampSnapshot", "StampImage", "Replace"),
    };

    /// <summary>Whether a name <paramref name="name"/> under <paramref name="key"/> of an object read in
    /// <paramref name="role"/> is read: any name where the key takes any (<see cref="ReadsName"/>), else one of the
    /// key's fixed set (<see cref="NameDomains"/>).</summary>
    private static bool NameRead(Role role, string key, string name) =>
        ReadsName(role, key) || NameDomains.TryGetValue(key, out var domain) && domain.Contains(name);

    /// <summary>A name at place <paramref name="i"/> of an array read in <paramref name="role"/> under
    /// <paramref name="slotKey"/>: in the arrays of names ISO 32000 gives (/Differences, a DeviceN space's colorants,
    /// /Components, /PrintingOrder; blend modes, an optional content group's intents), a colour space's family (one of
    /// its set), the places that name a family (<see cref="ColorSpaceNameAt"/>: one of the set) or a separation's colorant (any),
    /// a visibility expression's operator. Nowhere else.</summary>
    private static bool NameReadAt(Role role, PdfArray array, int i, string? slotKey, string name) => role switch
    {
        Role.Numbers => slotKey switch
        {
            "/Differences" or "[1]" or "/Components" or "/PrintingOrder" => true,
            "/BM" => BlendModes.Contains(name),
            "/Intent" => OptionalContentIntents.Contains(name),
            _ => false,
        },
        Role.ColorSpace => ColorSpaceNameAt(array, i) switch
        {
            NamePlace.Family => ColorSpaceFamilies.Contains(name),
            NamePlace.Any => true,
            _ => false,
        },
        Role.OptionalContentList => i == 0 && name is "/And" or "/Or" or "/Not",
        _ => false,
    };

    private enum NamePlace { None, Family, Any }

    /// <summary>What name a colour space array reads at place <paramref name="i"/> (ISO 32000-1 8.6), by its family: the
    /// family itself; an indexed space's base, a separation's alternate, a DeviceN space's alternate and a pattern
    /// space's underlying space, each a family by name; a separation's colorant, any name. Nowhere else (an ICC profile,
    /// a CIE dictionary, a lookup table, a number, DeviceN's colorants array, its attributes).</summary>
    private static NamePlace ColorSpaceNameAt(PdfArray array, int i) => i == 0 ? NamePlace.Family : (NameOf(array.Elements[0]), i) switch
    {
        ("/Indexed" or "/I", 1) or ("/Separation", 2) or ("/DeviceN", 2) or ("/Pattern", 1) => NamePlace.Family,
        ("/Separation", 1) => NamePlace.Any,
        _ => NamePlace.None,
    };

    /// <summary>An integer as PDFium's GetIntegerFor reads it (a real truncated); null when not a number.</summary>
    private static int? IntOf(PdfItem? item) => OutlineIO.Resolve(item) switch
    {
        PdfInteger i => i.Value,
        PdfIntegerObject i => i.Value,
        PdfReal r when double.IsFinite(r.Value) && Math.Abs(r.Value) < int.MaxValue => (int)r.Value,
        PdfRealObject r when double.IsFinite(r.Value) && Math.Abs(r.Value) < int.MaxValue => (int)r.Value,
        _ => null,
    };

    private static string? NameOf(PdfItem? item) => OutlineIO.Resolve(item) switch
    {
        PdfName n => n.Value,
        PdfNameObject n => n.Value,
        _ => null,
    };

    /// <summary>One value a role reads: <see cref="Item"/>, under <see cref="Key"/> of the dictionary <see cref="From"/>
    /// or at <see cref="Index"/> of the array <see cref="From"/>, read in <see cref="Role"/> under the slot key
    /// <see cref="SlotKey"/>.</summary>
    private readonly record struct Read(PdfItem? Item, Role Role, PdfObject From, string? Key, int Index, string SlotKey);

    /// <summary>A key of a dictionary, or a place in an array (<see cref="Key"/> null), compared by the container's
    /// identity.</summary>
    private readonly struct Edge(PdfObject from, string? key, int index) : IEquatable<Edge>
    {
        private readonly PdfObject _from = from;
        private readonly string? _key = key;
        private readonly int _index = index;

        public bool Equals(Edge other) => ReferenceEquals(_from, other._from) && _key == other._key && _index == other._index;

        public override bool Equals(object? obj) => obj is Edge other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_from), _key, _index);
    }

    /// <summary>
    /// What a role walk from some pages finds (<see cref="ReadAsDrawn"/>, every walk iterative and bounded): the roles
    /// each object is read in, and the slot each edge read gives what it leads to (only where that object is read in
    /// that role: a value of another kind than its role reads is reached by a key no role reads).
    /// </summary>
    private sealed class RoleReach
    {
        private readonly Dictionary<PdfObject, ulong> _roles = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Edge, Slot> _edges = [];
        private readonly Dictionary<PdfObject, string> _leafKeys = new(ReferenceEqualityComparer.Instance); // "" when read under several

        /// <summary>False past the budget.</summary>
        public bool Walk(IEnumerable<PdfDictionary> pages, ResourceUse? use, GraphBudget budget, Func<PdfObject, bool> isStop)
        {
            var pushed = new Dictionary<PdfObject, ulong>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<(PdfObject Node, Role Role)>();
            var reads = new List<(Edge Edge, Slot Slot, PdfObject To)>();
            var next = new List<Read>();
            foreach (var page in pages) Push(page, Role.Page);
            while (pending.Count > 0)
            {
                if (!budget.Spend()) return false;
                var (node, role) = pending.Pop();
                next.Clear();
                if (!ReadAsDrawn(node, role, use, next)) continue;
                _roles[node] = _roles.GetValueOrDefault(node) | Bit(role);
                foreach (var read in next)
                    if (OutlineIO.Resolve(read.Item) is PdfObject o and (PdfDictionary or PdfArray) && !isStop(o))
                    {
                        reads.Add((new Edge(read.From, read.Key, read.Index), new Slot(read.Role, read.SlotKey), o));
                        if (read.Role == Role.Leaf)
                            _leafKeys[o] = _leafKeys.TryGetValue(o, out var leafKey) && leafKey != read.SlotKey ? "" : read.SlotKey;
                        Push(o, read.Role);
                    }
            }
            foreach (var (edge, slot, to) in reads)
                if ((_roles.GetValueOrDefault(to) & Bit(slot.Role)) != 0)
                    _edges[edge] = _edges.TryGetValue(edge, out var had) ? Combine(had, slot) : slot;
            return true;

            void Push(PdfObject o, Role role)
            {
                var bits = pushed.GetValueOrDefault(o);
                if ((bits & Bit(role)) != 0) return;
                pushed[o] = bits | Bit(role);
                pending.Push((o, role));
            }
        }

        /// <summary>The slot the edge (<paramref name="from"/>, <paramref name="key"/> or <paramref name="index"/>) gives
        /// <paramref name="to"/>: a dictionary or array where a role read it, an indirect string or name where a role
        /// <paramref name="from"/> is read in reads one there; else <see cref="Slot.Unknown"/>.</summary>
        public Slot SlotOf(PdfObject from, string? key, int index, PdfObject to)
        {
            if (to is PdfDictionary or PdfArray)
                return _edges.TryGetValue(new Edge(from, key, index), out var read) ? read : Slot.Unknown;
            var roles = _roles.GetValueOrDefault(from);
            Slot? slot = null;
            for (var r = 0; roles != 0 && r < 64; r++)
            {
                if ((roles & (1UL << r)) == 0) continue;
                var role = ReadRole(from, (Role)r);
                var leafKey = role == Role.Leaf ? _leafKeys.GetValueOrDefault(from) : null;
                var reads = to is PdfStringObject
                    ? key is not null ? ReadsString(role, key, (PdfDictionary)from, leafKey) : ReadsStringAt(role, (PdfArray)from, index)
                    // An indirect name: where any name is read (a set of names is checked on direct ones only): in a
                    // colour space, a separation's colorant only (ColorSpaceNameAt).
                    : key is not null ? ReadsName(role, key) : role == Role.ColorSpace && ColorSpaceNameAt((PdfArray)from, index) == NamePlace.Any;
                if (!reads) continue;
                var s = new Slot(to is PdfStringObject ? Role.String : Role.Name, ValueSlot(role, leafKey, key ?? PlaceSlot(index)));
                slot = slot is { } had ? Combine(had, s) : s;
            }
            return slot ?? Slot.Unknown;
        }
    }

    /// <summary>
    /// Reads <paramref name="node"/> as a renderer drawing a page reads an object in <paramref name="role"/>: adds to
    /// <paramref name="next"/> what it then reads (the value, where it is, its role and slot key). False when the node is
    /// not what the role reads (a stream where a dictionary is read, a dictionary where numbers are read, a stream of
    /// another type …). Every appearance of every annotation in every state and every icon is read, and a stream read as
    /// a form or an image whatever its /Subtype (PDFium draws an appearance, a soft mask's group and an image's mask
    /// without one: test Pdfium_DrawsAppearancesSoftMaskGroupsAndImageMasksWithoutASubtype); whether a viewer shows it is
    /// not told. With <paramref name="use"/> (the kept pages): the /Resources of a page or holder are read only when
    /// determined (pruned to, or found to hold only, what is drawn); a holder's frozen resources are reached by no role.
    /// </summary>
    private static bool ReadAsDrawn(PdfObject node, Role role, ResourceUse? use, List<Read> next)
    {
        var d = node as PdfDictionary;
        var a = node as PdfArray;
        if (EntryRole(role) is { } entry)
        {
            if (!Dict()) return false;
            var map = MapKey(role);
            foreach (var key in d!.Elements.Keys) Add(d, key, entry, map is null ? GlyphSlot(key) : MapSlot(map));
            return true;
        }
        switch (role)
        {
            case Role.Page:
                if (!Dict()) return false;
                if (use is null || use.IsDetermined(d!)) Keys(Role.Resources, "/Resources");
                return Keys(Role.Content, "/Contents") && Keys(Role.Annots, "/Annots") && Keys(Role.Group, "/Group") &&
                       Keys(Role.Numbers, "/MediaBox", "/CropBox", "/BleedBox", "/TrimBox", "/ArtBox");
            case Role.Content:
                if (a is not null) return Elements(Role.ContentPart);
                return Stream();
            case Role.ContentPart:
            case Role.Stream:
                return Stream();
            case Role.DecodeParms:
                if (a is not null) return Elements(Role.DecodeParms);
                return Dict() && Keys(Role.Stream, "/JBIG2Globals");
            case Role.Numbers:
                return a is not null && Elements(Role.Numbers);
            case Role.Leaf:
                return Dict();
            case Role.Resources:
                if (!Dict()) return false;
                foreach (var key in d!.Elements.Keys)
                    if (key == "/ProcSet") Add(d, key, Role.Numbers);
                    else if (KindOf(key) is { } kind) Add(d, key, MapOf(kind));
                return true;
            case Role.XObject:
                // PDFium draws an XObject of these two subtypes only (CPDF_StreamContentParser::Handle_ExecuteXObject);
                // any other stream is read as a form.
                return d is not null && ReadAsDrawn(d, NameOf(d.Elements["/Subtype"]) == "/Image" ? Role.Image : Role.Form, use, next);
            case Role.Form:
                // Also an appearance stream and a soft mask's group: form XObjects (ISO 32000-1 12.5.5, 11.6.5.2).
                return Stream() && Keys(Role.Numbers, "/BBox", "/Matrix") && Keys(Role.Group, "/Group") &&
                       Keys(Role.OptionalContent, "/OC") && OwnResources();
            case Role.Glyph:
                // A Type 3 glyph: a content stream, no XObject (ISO 32000-1 9.6.5).
                return Stream() && OwnResources();
            case Role.Image:
                if (!Stream()) return false;
                Keys(Role.ColorSpace, "/ColorSpace");
                Keys(Role.Numbers, "/Decode", "/Matte");
                Keys(Role.Image, "/SMask");
                Keys(Role.OptionalContent, "/OC");
                // A stencil mask (an image) or a colour key mask (numbers).
                return Keys(OutlineIO.Resolve(d!.Elements["/Mask"]) is PdfDictionary ? Role.Image : Role.Numbers, "/Mask");
            case Role.Group:
                return Dict() && Keys(Role.ColorSpace, "/CS");
            case Role.Font:
                if (!Dict()) return false;
                Keys(Role.Numbers, "/Widths", "/W", "/W2", "/DW2", "/FontBBox", "/FontMatrix");
                Keys(Role.FontDescriptor, "/FontDescriptor");
                Keys(Role.Encoding, "/Encoding");
                Keys(Role.Stream, "/ToUnicode", "/CIDToGIDMap");
                Keys(Role.Fonts, "/DescendantFonts");
                Keys(Role.Leaf, "/CIDSystemInfo");
                Keys(Role.GlyphMap, "/CharProcs"); // a Type 3 font's glyphs
                return OwnResources();
            case Role.Fonts:
                return a is not null && Elements(Role.Font);
            case Role.FontDescriptor:
                return Dict() && Keys(Role.Stream, "/FontFile", "/FontFile2", "/FontFile3", "/CIDSet") &&
                       Keys(Role.Numbers, "/FontBBox") && Keys(Role.Leaf, "/Style") && Keys(Role.DescriptorMap, "/FD");
            case Role.Encoding:
                if (Dict()) return Keys(Role.Numbers, "/Differences");
                return Stream() && Keys(Role.Leaf, "/CIDSystemInfo") && Keys(Role.Encoding, "/UseCMap"); // a CMap
            case Role.ExtGState:
                return Dict() && Keys(Role.FontSetting, "/Font") && Keys(Role.Numbers, "/D", "/BM") &&
                       Keys(Role.Function, "/TR", "/TR2", "/BG", "/BG2", "/UCR", "/UCR2") && Keys(Role.Halftone, "/HT") &&
                       Keys(Role.SoftMask, "/SMask");
            case Role.FontSetting:
                if (a is null) return false;
                At(0, Role.Font); // [font size]
                return true;
            case Role.SoftMask:
                return Dict() && Keys(Role.Form, "/G") && Keys(Role.Numbers, "/BC") && Keys(Role.Function, "/TR");
            case Role.Halftone:
            case Role.HalftoneComponent:
                // ISO 32000-1 10.5: types 1, 6, 10, 16; type 5 holds one of those per colorant (never another type 5).
                switch (IntOf(d?.Elements["/HalftoneType"]))
                {
                    case 1:
                        return Dict() && Keys(Role.Function, "/SpotFunction", "/TransferFunction");
                    case 6 or 10 or 16:
                        return Stream() && Keys(Role.Function, "/TransferFunction");
                    case 5 when role == Role.Halftone && Dict():
                        foreach (var key in d!.Elements.Keys)
                            if (key is not ("/Type" or "/HalftoneType" or "/HalftoneName")) Add(d, key, Role.HalftoneComponent, ComponentSlot);
                        return true;
                    default:
                        return false;
                }
            case Role.Function:
                if (a is not null) return Elements(Role.Function); // one function per component
                // ISO 32000-1 7.10: types 0 and 4 are streams, 2 and 3 dictionaries.
                if (IntOf(d?.Elements["/FunctionType"]) switch { 0 or 4 => !Stream(), 2 or 3 => !Dict(), _ => true }) return false;
                return Keys(Role.Function, "/Functions") &&
                       Keys(Role.Numbers, "/Domain", "/Range", "/Size", "/Encode", "/Decode", "/C0", "/C1", "/Bounds");
            case Role.Pattern:
                switch (IntOf(d?.Elements["/PatternType"]))
                {
                    case 1: // tiling: a content stream drawn in each cell
                        return Stream() && Keys(Role.Numbers, "/BBox", "/Matrix") && OwnResources();
                    case 2: // shading
                        return Dict() && Keys(Role.Numbers, "/Matrix") && Keys(Role.Shading, "/Shading") && Keys(Role.ExtGState, "/ExtGState");
                    default:
                        return false;
                }
            case Role.Shading:
                // ISO 32000-1 8.7.4.5: types 1 to 3 are dictionaries, 4 to 7 streams.
                if (IntOf(d?.Elements["/ShadingType"]) switch { >= 1 and <= 3 => !Dict(), >= 4 and <= 7 => !Stream(), _ => true }) return false;
                return Keys(Role.ColorSpace, "/ColorSpace") && Keys(Role.Function, "/Function") &&
                       Keys(Role.Numbers, "/Background", "/BBox", "/Coords", "/Domain", "/Extend", "/Decode", "/Matrix");
            case Role.ColorSpace:
                // [family parameters …]: each parameter by its place (ISO 32000-1 8.6).
                if (a is null || a.Elements.Count == 0) return false;
                switch (NameOf(a.Elements[0]))
                {
                    case "/ICCBased": At(1, Role.Icc); break;
                    case "/Indexed" or "/I": At(1, Role.ColorSpace); At(3, Role.Stream); break;
                    case "/Separation": At(2, Role.ColorSpace); At(3, Role.Function); break;
                    case "/DeviceN": At(1, Role.Numbers); At(2, Role.ColorSpace); At(3, Role.Function); At(4, Role.DeviceNAttributes); break;
                    case "/Pattern": At(1, Role.ColorSpace); break;
                    case "/CalGray" or "/CalRGB" or "/CalCMYK" or "/Lab": At(1, Role.CieParameters); break;
                }
                return true;
            case Role.Icc:
                return Stream() && IntOf(d!.Elements["/N"]) is not null && Keys(Role.ColorSpace, "/Alternate") && Keys(Role.Numbers, "/Range");
            case Role.CieParameters:
                return Dict() && Keys(Role.Numbers, "/WhitePoint", "/BlackPoint", "/Gamma", "/Matrix", "/Range");
            case Role.DeviceNAttributes:
                return Dict() && Keys(Role.ColorantMap, "/Colorants") && Keys(Role.Process, "/Process") &&
                       Keys(Role.MixingHints, "/MixingHints");
            case Role.Process:
                return Dict() && Keys(Role.ColorSpace, "/ColorSpace") && Keys(Role.Numbers, "/Components");
            case Role.MixingHints:
                return Dict() && Keys(Role.Leaf, "/Solidities") && Keys(Role.Numbers, "/PrintingOrder") &&
                       Keys(Role.FunctionMap, "/DotGain");
            case Role.OptionalContent:
                // An optional content group, membership dictionary, or another property list (none of its keys drawn).
                return Dict() && Keys(Role.OptionalContentList, "/OCGs", "/VE") && Keys(Role.Usage, "/Usage") && Keys(Role.Numbers, "/Intent");
            case Role.OptionalContentList:
                if (d is not null) return ReadAsDrawn(d, Role.OptionalContent, use, next);
                return a is not null && Elements(Role.OptionalContentList);
            case Role.Usage:
                return Dict() && Keys(Role.Leaf, UsageKeys);
            case Role.Annots:
                return a is not null && Elements(Role.Annotation);
            case Role.Annotation:
                // Its appearances, icons, colours and geometry. Not its actions, popup, reply, field, border style or
                // effect, file, media, nor any key of the producer's own.
                return Dict() && Keys(Role.Appearances, "/AP") && Keys(Role.AppearanceCharacteristics, "/MK") &&
                       Keys(Role.OptionalContent, "/OC") &&
                       Keys(Role.Numbers, "/Rect", "/Border", "/C", "/IC", "/QuadPoints", "/InkList", "/Vertices", "/L", "/RD");
            case Role.Appearances:
                return Dict() && Keys(Role.Appearance, "/N", "/R", "/D");
            case Role.Appearance:
                // A form, or forms by state name (ISO 32000-1 12.5.5).
                if (d is { Stream: not null }) return ReadAsDrawn(d, Role.Form, use, next);
                if (!Dict()) return false;
                foreach (var key in d!.Elements.Keys) Add(d, key, Role.Form, StateSlot(key));
                return true;
            case Role.AppearanceCharacteristics:
                return Dict() && Keys(Role.Numbers, "/BG", "/BC") && Keys(Role.Leaf, "/IF") && Keys(Role.XObject, "/I", "/RI", "/IX");
            default:
                return false;
        }

        bool Dict() => d is { Stream: null };

        bool Stream()
        {
            if (d?.Stream is null) return false;
            return Keys(Role.Numbers, "/Filter") && Keys(Role.DecodeParms, "/DecodeParms");
        }

        bool OwnResources() => use is not null && !use.IsDetermined(d!) || Keys(Role.Resources, "/Resources");

        void Add(PdfDictionary from, string key, Role r, string? slotKey = null)
        {
            if (from.Elements[key] is { } value) next.Add(new Read(value, r, from, key, -1, slotKey ?? key));
        }

        bool Keys(Role r, params string[] keys)
        {
            foreach (var key in keys) Add(d!, key, r);
            return true;
        }

        bool Elements(Role r)
        {
            for (var i = 0; i < a!.Elements.Count; i++) next.Add(new Read(a.Elements[i], r, a, null, i, ListSlot));
            return true;
        }

        void At(int i, Role r)
        {
            if (i < a!.Elements.Count) next.Add(new Read(a.Elements[i], r, a, null, i, PlaceSlot(i)));
        }
    }

    /// <summary>
    /// The rule: every object the kept pages bring along that a page left out also reaches is suspect. It is
    /// taken back as shared only when every kept page reaches it in one slot (<see cref="Slot"/>: the same role, the same
    /// key), every page left out reaches it in that same slot, and it holds no value its role does not read there
    /// (<see cref="HoldsUnreadValue"/>). Anything else (another slot, a key no role reads, more than one slot) makes the
    /// kept pages reaching it <see cref="Cut.LeakyPages"/>; so does a widget or field chain node with widgets on a page
    /// left out, or a field sharing its full name with one (<see cref="SourceIndex.SpansCut"/>, rounds 11 and 12), and the
    /// catalog, a page tree node or an object stream; and every kept page when the index can't tell what the pages own
    /// (<see cref="SourceIndex.Incomplete"/>). The kept side is read on the cut source (what the import copies: the pruned resources, the frozen
    /// ones reached by no role); the side left out on the source as it was before the cut (<see cref="Cut.Uncut{T}"/>),
    /// from the pages left out and the structure elements and other nodes they own (<see cref="LeftOutReach"/>). Every
    /// walk here is iterative and bounded by <see cref="MaxGraphVisits"/>; past it, every kept page counts as leaking.
    /// </summary>
    private static void FindLeakyPages(PdfDocument source, Cut cut, ResourceUse use, SourceIndex index, HashSet<int> keptSet,
        HashSet<PdfObject> keptPages, HashSet<PdfObject> goneFound, Func<HashSet<int>, bool> anyKept, CancellationToken ct)
    {
        var budget = new GraphBudget(ct, cut);
        bool IsStop(PdfObject o) => index.PageOf.ContainsKey(o) || ReferenceEquals(o, source.Pages) || ReferenceEquals(o, source.Internals.Catalog);
        var all = index.Incomplete;

        // The kept side: every object the import copies, with the slot the kept pages reach it in.
        var keptRoles = new RoleReach();
        all = all || !keptRoles.Walk(keptPages.Cast<PdfDictionary>(), use, budget, IsStop);
        var kept = new Dictionary<PdfObject, Slot>(ReferenceEqualityComparer.Instance);
        var parents = new Dictionary<PdfObject, List<PdfObject>>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<PdfObject>();
        // What reaches the page tree, the catalog or an object stream: the import copies it, and through it the whole
        // document (test PdfSharp_PageImportOfAReferenceToTheDocument_CopiesEveryPage).
        var leaking = new List<PdfObject>();
        foreach (var page in keptPages) pending.Push(page);
        // Walked even when the index can't tell what the pages own (every kept page is leaky then): what the import copies
        // is still known (Cut.Reached), so a split part tags only the layers it brings along. Null only past the budget,
        // after the cut has spent as much as tagging every layer would cost.
        var walked = true;
        while (pending.Count > 0)
        {
            if (!budget.Spend()) { all = true; walked = false; break; }
            var from = pending.Pop();
            foreach (var (key, i, to) in Edges(from))
            {
                budget.Poll();
                if (key is not null && keptPages.Contains(from) && !ImportedPageKeys.Contains(key)) continue;
                if (IsDocumentNode(source, to))
                {
                    leaking.Add(from);
                    continue;
                }
                if (keptPages.Contains(to) || IsStop(to) || !IsTracked(to)) continue;
                var slot = keptRoles.SlotOf(from, key, i, to);
                var had = kept.TryGetValue(to, out var before);
                kept[to] = had ? Combine(before, slot) : slot;
                if (!parents.TryGetValue(to, out var list)) parents[to] = list = [];
                list.Add(from);
                if (!had) pending.Push(to);
            }
        }
        pending.Clear();
        cut.Reached = walked ? kept.Keys : null;
        // A field spanning the cut (widgets on a kept page and on a page left out, or a full name shared with one): leaky as such.
        if (!all)
        {
            var spanWork = 0L;
            foreach (var o in kept.Keys)
                if (index.SpansCut(o, keptSet, ref spanWork)) leaking.Add(o);
            cut.Work += spanWork;
        }
        if (!all && kept.Count == 0 && leaking.Count == 0) return;

        // The side left out, and the rule.
        var unknown = new List<PdfObject>();
        if (!all)
        {
            Func<PdfObject, Slot?> leftOut;
            if (index.Witnesses is { } witnesses && index.Slots is { } slots && index.WitnessCap > keptSet.Count)
            {
                // What this cut found belongs to a page left out (a note by its /P only, …) is no witness's: walked here.
                var found = goneFound.Count == 0 ? []
                    : cut.Uncut(() => LeftOutReach(source, index, keptSet, goneFound, anyKept, budget, IsStop, foundOnly: true));
                if (found is null) all = true;
                leftOut = o =>
                {
                    if (witnesses.TryGetValue(o, out var listed)) cut.Work += listed.Count; // the list is scanned below
                    Slot? l = witnesses.TryGetValue(o, out var sources) &&
                              (index.PseudoSourcesFull(sources) || sources.Exists(s => index.IsLeftOut(s, keptSet, anyKept)))
                        ? slots.GetValueOrDefault(o, Slot.Unknown)
                        : null;
                    return found is not null && found.TryGetValue(o, out var f) ? l is { } w ? Combine(w, f) : f : l;
                };
            }
            else if (cut.Uncut(() => LeftOutReach(source, index, keptSet, goneFound, anyKept, budget, IsStop)) is { } reach)
                leftOut = o => reach.TryGetValue(o, out var s) ? s : null;
            else
            {
                all = true;
                leftOut = _ => null;
            }
            foreach (var (o, k) in kept)
            {
                if (k == Slot.Unknown) unknown.Add(o);
                if (leftOut(o) is not { } l) continue;
                if (k != Slot.Unknown && k == l && !HoldsUnreadValue(o, k)) continue; // shared as what it is
                leaking.Add(o);
            }
        }
        if (!all && leaking.Count == 0) return;

        KeptPagesReaching(leaking, cut.LeakyPages);
        KeptPagesReaching(unknown, cut.UndeterminedPages);
        if (all) cut.LeakyPages.UnionWith(keptSet);
        cut.UndeterminedPages.UnionWith(cut.LeakyPages);

        // The kept pages from which those objects are reached (the import walk's edges, reversed).
        void KeptPagesReaching(IEnumerable<PdfObject> objects, HashSet<int> pages)
        {
            var reached = new HashSet<PdfObject>(objects, ReferenceEqualityComparer.Instance);
            foreach (var o in reached) pending.Push(o);
            while (pending.Count > 0 && !all)
            {
                if (!budget.Spend()) { all = true; break; }
                var node = pending.Pop();
                if (index.PageOf.TryGetValue(node, out var i) && keptSet.Contains(i)) pages.Add(i);
                if (parents.TryGetValue(node, out var list))
                    foreach (var parent in list)
                        if (reached.Add(parent)) pending.Push(parent);
            }
            pending.Clear();
        }
    }

    /// <summary>What the pages left out reach, with the slot (<see cref="Slot.Unknown"/> where more than one) they reach
    /// each object in; null past the budget. Roots: the pages left out and the structure elements and dictionaries
    /// (<paramref name="goneFound"/>) they own. Through /Parent or /P only into a node they own and no kept page owns (a
    /// widget's /Parent chain all of whose widgets are on them, a structure element marked on them) or one the cut found
    /// to be theirs; every other edge into anything, whoever owns it. With <paramref name="foundOnly"/> (a split's
    /// witnesses cover the rest), from <paramref name="goneFound"/> only, every slot unknown.</summary>
    private static Dictionary<PdfObject, Slot>? LeftOutReach(PdfDocument source, SourceIndex index, HashSet<int> keptSet,
        HashSet<PdfObject> goneFound, Func<HashSet<int>, bool> anyKept, GraphBudget budget, Func<PdfObject, bool> isStop,
        bool foundOnly = false)
    {
        var gonePages = foundOnly ? [] : index.Pages.Where((_, i) => !keptSet.Contains(i)).ToList();
        var roles = new RoleReach();
        if (!roles.Walk(gonePages, null, budget, isStop)) return null;
        var reach = new Dictionary<PdfObject, Slot>(ReferenceEqualityComparer.Instance);
        var leftOwned = new Dictionary<PdfObject, bool>(ReferenceEqualityComparer.Instance); // owned, and by no kept page
        var stack = new Stack<PdfObject>();
        foreach (var page in gonePages) stack.Push(page);
        if (!foundOnly)
            foreach (var (node, pages) in index.Structure)
                if (!anyKept(pages)) Enter(node, Slot.Unknown);
        foreach (var node in goneFound) Enter(node, Slot.Unknown);
        while (stack.Count > 0)
        {
            if (!budget.Spend()) return null;
            var from = stack.Pop();
            foreach (var (key, i, to) in Edges(from))
            {
                budget.Poll();
                if (isStop(to) || !IsTracked(to)) continue;
                // Up (/Parent, /P: a field, a page, a parent element) only into what the pages left out own or the cut found
                // to be theirs. Every other edge enters what it leads to, whoever owns it.
                if (key is "/Parent" or "/P" && !goneFound.Contains(to) && !LeftOwned(to)) continue;
                Enter(to, roles.SlotOf(from, key, i, to));
            }
        }
        return reach;

        bool LeftOwned(PdfObject o)
        {
            if (leftOwned.TryGetValue(o, out var left)) return left;
            return leftOwned[o] = index.TryGetOwners(o, out var owners) && !anyKept(owners);
        }

        void Enter(PdfObject o, Slot slot)
        {
            if (reach.TryGetValue(o, out var had)) reach[o] = Combine(had, slot);
            else
            {
                reach[o] = slot;
                stack.Push(o);
            }
        }
    }

    /// <summary>The page tree (any node of it), the catalog, an object stream or a cross-reference stream: what PDFsharp's
    /// page import copies whole when a kept page reaches it, and the source's pages with it.</summary>
    private static bool IsDocumentNode(PdfDocument source, PdfObject o) =>
        ReferenceEquals(o, source.Pages) || ReferenceEquals(o, source.Internals.Catalog) ||
        o is PdfDictionary d && NameOf(d.Elements["/Type"]) is "/Pages" or "/Catalog" or "/ObjStm" or "/XRef";

    /// <summary>Objects the rule looks at: dictionaries, arrays, indirect strings and names. An indirect number, boolean
    /// or null carries no content of its own; a direct value is part of its holder.</summary>
    private static bool IsTracked(PdfObject o) => o is PdfDictionary or PdfArray or PdfStringObject or PdfNameObject;

    /// <summary>
    /// Whether <paramref name="node"/>, reached in <paramref name="slot"/> by the kept pages and the pages left out alike,
    /// holds a value no role reads there: a key its role does not read (whatever its value: a name, a string, a number, a
    /// boolean, an array, a dictionary); a direct string under a key that reads none, or a name the key does not read
    /// (outside its fixed set, <see cref="NameRead"/>); a
    /// direct value in a map of names that is not an entry; an array longer or shorter than its key reads (numbers past
    /// a /BBox's four, a font's /Widths past its /LastChar, a function's arrays past its dimensions), or a value at a
    /// place that reads none. Such a holder is leaky: what it holds there goes along unread.
    /// </summary>
    private static bool HoldsUnreadValue(PdfObject node, Slot slot)
    {
        var role = ReadRole(node, slot.Role);
        switch (node)
        {
            case PdfDictionary d:
                if (MapValues(role, d, slot.Key) is { } entryValue)
                {
                    foreach (var key in d.Elements.Keys)
                    {
                        if (role is Role.Halftone && key is "/Type" or "/HalftoneType" or "/HalftoneName")
                        {
                            if (UnreadScalar(role, d, slot.Key, key, d.Elements[key])) return true;
                            continue;
                        }
                        var value = OutlineIO.Resolve(d.Elements[key]);
                        if (value is PdfDictionary or PdfArray) continue; // an entry, checked as what it is
                        if (!entryValue(value)) return true;
                    }
                    return false;
                }
                if (KeysOf(role, d, slot.Key) is not { } keys) return true;
                foreach (var key in d.Elements.Keys)
                    if (!keys.Contains(key) || UnreadScalar(role, d, slot.Key, key, d.Elements[key])) return true;
                return !InDimensions(role, d);
            case PdfArray a:
                return HoldsUnreadPlace(role, a, slot.Key);
            default:
                return false; // an indirect string or name: its slot is all there is
        }
    }

    /// <summary>A direct string under a key no role reads a string under, or a name the key does not read (none of its
    /// fixed set, <see cref="NameRead"/>), in <paramref name="holder"/> read in <paramref name="role"/> (a leaf under
    /// <paramref name="slotKey"/>).</summary>
    private static bool UnreadScalar(Role role, PdfDictionary holder, string slotKey, string key, PdfItem? value) => value switch
    {
        PdfString => !ReadsString(role, key, holder, slotKey),
        PdfName n => !NameRead(role, key, n.Value),
        _ => false,
    };

    /// <summary>For a map of names read in <paramref name="role"/> (every key is a name an entry is looked up by): what a
    /// value other than a dictionary or array may be. Null when the dictionary is no map.</summary>
    private static Func<PdfItem?, bool>? MapValues(Role role, PdfDictionary d, string slotKey) => role switch
    {
        // A colour space by its family name (ISO 32000-1 8.6.3).
        Role.ColorSpaceMap => v => v is PdfName n && n.Value is "/DeviceGray" or "/DeviceRGB" or "/DeviceCMYK" or "/Pattern",
        _ when EntryRole(role) is not null => _ => false,
        Role.Appearance when d.Stream is null => _ => false, // states: forms
        Role.Halftone when d.Stream is null && IntOf(d.Elements["/HalftoneType"]) == 5 => _ => false, // components by colorant
        Role.Leaf when slotKey == "/Solidities" => v => v is PdfInteger or PdfReal or PdfIntegerObject or PdfRealObject,
        _ => null,
    };

    private static readonly string[] StreamKeys = ["/Length", "/Filter", "/DecodeParms", "/F", "/FFilter", "/FDecodeParms", "/DL"];

    private static HashSet<string> Keys(params string[][] parts) => parts.SelectMany(p => p).ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> StreamOnly = Keys(StreamKeys);
    private static readonly HashSet<string> DataStreamKeys = Keys(StreamKeys,
        ["/Length1", "/Length2", "/Length3", "/Subtype", "/Metadata", "/Type", "/CMapName", "/CIDSystemInfo", "/WMode", "/UseCMap"]);
    private static readonly HashSet<string> FilterParmsKeys = Keys(["/Predictor", "/Colors", "/BitsPerComponent", "/Columns",
        "/EarlyChange", "/K", "/EndOfLine", "/EncodedByteAlign", "/Rows", "/EndOfBlock", "/BlackIs1", "/DamagedRowsBeforeError",
        "/JBIG2Globals", "/ColorTransform", "/Type", "/Name"]);
    private static readonly HashSet<string> ResourceKeys = Keys(["/ExtGState", "/ColorSpace", "/Pattern", "/Shading", "/XObject", "/Font", "/ProcSet", "/Properties"]);
    private static readonly HashSet<string> FormKeys = Keys(StreamKeys, ["/Type", "/Subtype", "/FormType", "/BBox", "/Matrix", "/Resources",
        "/Group", "/Ref", "/Metadata", "/PieceInfo", "/LastModified", "/StructParent", "/StructParents", "/OPI", "/OC", "/Name", "/AF",
        "/Measure", "/PtData"]);
    private static readonly HashSet<string> GlyphKeys = Keys(StreamKeys, ["/Resources"]);
    private static readonly HashSet<string> ImageKeys = Keys(StreamKeys, ["/Type", "/Subtype", "/Width", "/Height", "/ColorSpace",
        "/BitsPerComponent", "/Intent", "/ImageMask", "/Mask", "/Decode", "/Interpolate", "/Alternates", "/SMask", "/SMaskInData", "/Name",
        "/StructParent", "/ID", "/OPI", "/Metadata", "/OC", "/AF", "/Measure", "/PtData", "/Matte"]);
    private static readonly HashSet<string> GroupKeys = Keys(["/Type", "/S", "/CS", "/I", "/K"]);
    private static readonly HashSet<string> FontKeys = Keys(["/Type", "/Subtype", "/Name", "/BaseFont", "/FirstChar", "/LastChar", "/Widths",
        "/FontDescriptor", "/Encoding", "/ToUnicode", "/DescendantFonts", "/CIDSystemInfo", "/DW", "/W", "/DW2", "/W2", "/CIDToGIDMap",
        "/FontBBox", "/FontMatrix", "/CharProcs", "/Resources"]);
    private static readonly HashSet<string> DescriptorKeys = Keys(["/Type", "/FontName", "/FontFamily", "/FontStretch", "/FontWeight", "/Flags",
        "/FontBBox", "/ItalicAngle", "/Ascent", "/Descent", "/Leading", "/CapHeight", "/XHeight", "/StemV", "/StemH", "/AvgWidth",
        "/MaxWidth", "/MissingWidth", "/FontFile", "/FontFile2", "/FontFile3", "/CharSet", "/Style", "/Lang", "/FD", "/CIDSet"]);
    private static readonly HashSet<string> EncodingKeys = Keys(["/Type", "/BaseEncoding", "/Differences"]);
    private static readonly HashSet<string> CMapKeys = Keys(StreamKeys, ["/Type", "/CMapName", "/CIDSystemInfo", "/WMode", "/UseCMap"]);
    private static readonly HashSet<string> ExtGStateKeys = Keys(["/Type", "/LW", "/LC", "/LJ", "/ML", "/D", "/RI", "/OP", "/op", "/OPM",
        "/Font", "/BG", "/BG2", "/UCR", "/UCR2", "/TR", "/TR2", "/HT", "/FL", "/SM", "/SA", "/BM", "/SMask", "/CA", "/ca", "/AIS", "/TK",
        "/UseBlackPtComp", "/HTO"]);
    private static readonly HashSet<string> SoftMaskKeys = Keys(["/Type", "/S", "/G", "/BC", "/TR"]);
    private static readonly string[] HalftoneBase = ["/Type", "/HalftoneType", "/HalftoneName", "/TransferFunction"];
    private static readonly HashSet<string> Halftone1Keys = Keys(HalftoneBase, ["/Frequency", "/Angle", "/SpotFunction", "/AccurateScreens"]);
    private static readonly HashSet<string> Halftone6Keys = Keys(StreamKeys, HalftoneBase, ["/Width", "/Height"]);
    private static readonly HashSet<string> Halftone10Keys = Keys(StreamKeys, HalftoneBase, ["/Xsquare", "/Ysquare"]);
    private static readonly HashSet<string> Halftone16Keys = Keys(StreamKeys, HalftoneBase, ["/Width", "/Height", "/Width2", "/Height2"]);
    private static readonly string[] FunctionBase = ["/FunctionType", "/Domain", "/Range"];
    private static readonly HashSet<string> Function0Keys = Keys(StreamKeys, FunctionBase, ["/Size", "/BitsPerSample", "/Order", "/Encode", "/Decode"]);
    private static readonly HashSet<string> Function2Keys = Keys(FunctionBase, ["/C0", "/C1", "/N"]);
    private static readonly HashSet<string> Function3Keys = Keys(FunctionBase, ["/Functions", "/Bounds", "/Encode"]);
    private static readonly HashSet<string> Function4Keys = Keys(StreamKeys, FunctionBase);
    private static readonly HashSet<string> Pattern1Keys = Keys(StreamKeys, ["/Type", "/PatternType", "/PaintType", "/TilingType", "/BBox",
        "/XStep", "/YStep", "/Resources", "/Matrix"]);
    private static readonly HashSet<string> Pattern2Keys = Keys(["/Type", "/PatternType", "/Shading", "/Matrix", "/ExtGState"]);
    private static readonly string[] ShadingBase = ["/ShadingType", "/ColorSpace", "/Background", "/BBox", "/AntiAlias"];
    private static readonly HashSet<string> Shading1Keys = Keys(ShadingBase, ["/Domain", "/Matrix", "/Function"]);
    private static readonly HashSet<string> Shading23Keys = Keys(ShadingBase, ["/Coords", "/Domain", "/Function", "/Extend"]);
    private static readonly HashSet<string> ShadingMeshKeys = Keys(StreamKeys, ShadingBase,
        ["/BitsPerCoordinate", "/BitsPerComponent", "/BitsPerFlag", "/Decode", "/Function", "/VerticesPerRow"]);
    private static readonly HashSet<string> IccKeys = Keys(StreamKeys, ["/N", "/Alternate", "/Range", "/Metadata"]);
    private static readonly HashSet<string> CieKeys = Keys(["/WhitePoint", "/BlackPoint", "/Gamma", "/Matrix", "/Range"]);
    private static readonly HashSet<string> DeviceNKeys = Keys(["/Subtype", "/Colorants", "/Process", "/MixingHints"]);
    private static readonly HashSet<string> ProcessKeys = Keys(["/ColorSpace", "/Components"]);
    private static readonly HashSet<string> MixingHintsKeys = Keys(["/Solidities", "/PrintingOrder", "/DotGain"]);
    private static readonly HashSet<string> OptionalContentKeys = Keys(["/Type", "/Name", "/Intent", "/Usage", "/OCGs", "/P", "/VE"]);
    private static readonly HashSet<string> UsageEntryKeys = Keys(UsageKeys);
    private static readonly HashSet<string> AppearancesKeys = Keys(["/N", "/R", "/D"]);
    private static readonly HashSet<string> CharacteristicsKeys = Keys(["/R", "/BC", "/BG", "/CA", "/RC", "/AC", "/I", "/RI", "/IX", "/IF", "/TP"]);
    /// <summary>ISO 32000-2 12.5.2, 12.5.6 (every subtype), 12.7.4 (fields merged with their widget).</summary>
    private static readonly HashSet<string> AnnotationKeys = Keys(["/Type", "/Subtype", "/Rect", "/Contents", "/P", "/NM", "/M", "/F", "/AP",
        "/AS", "/Border", "/C", "/StructParent", "/OC", "/AF", "/ca", "/CA", "/BM", "/Lang", "/T", "/Popup", "/RC", "/CreationDate", "/IRT",
        "/Subj", "/RT", "/IT", "/ExData", "/Open", "/Name", "/State", "/StateModel", "/A", "/Dest", "/H", "/PA", "/QuadPoints", "/BS", "/DA",
        "/Q", "/DS", "/CL", "/BE", "/RD", "/LE", "/L", "/IC", "/LL", "/LLE", "/Cap", "/LLO", "/CP", "/Measure", "/CO", "/Vertices", "/Path",
        "/InkList", "/Sy", "/FS", "/Sound", "/Movie", "/MK", "/AA", "/Parent", "/FT", "/Kids", "/TU", "/TM", "/Ff", "/V", "/DV", "/RV",
        "/MaxLen", "/Opt", "/TI", "/I", "/SV", "/Lock", "/MN", "/LastModified", "/Version", "/AnnotStates", "/FontFauxing", "/FixedPrint",
        "/3DD", "/3DV", "/3DA", "/3DI", "/3DB", "/3DU", "/RO", "/OverlayText", "/Repeat", "/RichMediaSettings", "/RichMediaContent", "/PMD"]);
    /// <summary>The dictionaries read as <see cref="Role.Leaf"/>, by the key they are read under.</summary>
    private static readonly Dictionary<string, HashSet<string>> LeafKeys = new(StringComparer.Ordinal)
    {
        ["/CIDSystemInfo"] = Keys(["/Registry", "/Ordering", "/Supplement"]),
        ["/Style"] = Keys(["/Panose"]),
        ["/IF"] = Keys(["/SW", "/S", "/A", "/FB"]),
        ["/CreatorInfo"] = Keys(["/Creator", "/Subtype"]),
        ["/Language"] = Keys(["/Lang", "/Preferred"]),
        ["/Export"] = Keys(["/ExportState"]),
        ["/Zoom"] = Keys(["/min", "/max"]),
        ["/Print"] = Keys(["/Subtype", "/PrintState"]),
        ["/View"] = Keys(["/ViewState"]),
        ["/User"] = Keys(["/Type", "/Name"]),
        ["/PageElement"] = Keys(["/Subtype"]),
    };

    /// <summary>The keys a renderer or viewer reads on a dictionary (or stream) read in <paramref name="role"/> (its
    /// type where the role has several: ISO 32000-1 7.10, 8.7.3, 8.7.4.5, 10.5); null when the role reads no dictionary.</summary>
    private static HashSet<string>? KeysOf(Role role, PdfDictionary d, string slotKey) => role switch
    {
        Role.Content or Role.ContentPart => StreamOnly,
        Role.Stream => DataStreamKeys,
        Role.DecodeParms => FilterParmsKeys,
        Role.Leaf => LeafKeys.GetValueOrDefault(slotKey),
        Role.Resources => ResourceKeys,
        Role.Form => FormKeys,
        Role.Glyph => GlyphKeys,
        Role.Image => ImageKeys,
        Role.Group => GroupKeys,
        Role.Font => FontKeys,
        Role.FontDescriptor => DescriptorKeys,
        Role.Encoding => d.Stream is null ? EncodingKeys : CMapKeys,
        Role.ExtGState => ExtGStateKeys,
        Role.SoftMask => SoftMaskKeys,
        Role.Halftone or Role.HalftoneComponent => IntOf(d.Elements["/HalftoneType"]) switch
        {
            1 => Halftone1Keys, 6 => Halftone6Keys, 10 => Halftone10Keys, 16 => Halftone16Keys, _ => null,
        },
        Role.Function => IntOf(d.Elements["/FunctionType"]) switch { 0 => Function0Keys, 2 => Function2Keys, 3 => Function3Keys, 4 => Function4Keys, _ => null },
        Role.Pattern => IntOf(d.Elements["/PatternType"]) switch { 1 => Pattern1Keys, 2 => Pattern2Keys, _ => null },
        Role.Shading => IntOf(d.Elements["/ShadingType"]) switch
        {
            1 => Shading1Keys, 2 or 3 => Shading23Keys, >= 4 and <= 7 => ShadingMeshKeys, _ => null,
        },
        Role.Icc => IccKeys,
        Role.CieParameters => CieKeys,
        Role.DeviceNAttributes => DeviceNKeys,
        Role.Process => ProcessKeys,
        Role.MixingHints => MixingHintsKeys,
        Role.OptionalContent => OptionalContentKeys,
        Role.Usage => UsageEntryKeys,
        Role.Annotation => AnnotationKeys,
        Role.Appearances => AppearancesKeys,
        Role.AppearanceCharacteristics => CharacteristicsKeys,
        _ => null,
    };

    /// <summary>Whether the arrays a font or function holds are as long as the rest of it reads (ISO 32000-1 9.6.2,
    /// 7.10): a font's /Widths has /LastChar − /FirstChar + 1 widths; a function of m inputs and n outputs has 2m in
    /// /Domain, 2n in /Range, m sizes, 2m or 2k encodings, 2n decodings, n values in /C0 and /C1, k − 1 bounds.</summary>
    private static bool InDimensions(Role role, PdfDictionary d)
    {
        int? Count(string key) => (OutlineIO.Resolve(d.Elements[key]) as PdfArray)?.Elements.Count;
        bool Is(string key, int? expected) => Count(key) is not { } c || expected is null || c == expected;
        switch (role)
        {
            case Role.Font:
                return IntOf(d.Elements["/FirstChar"]) is not { } first || IntOf(d.Elements["/LastChar"]) is not { } last ||
                       Is("/Widths", last - first + 1);
            case Role.Function:
                var domain = Count("/Domain");
                var range = Count("/Range");
                if (domain is { } dm && dm % 2 != 0 || range is { } rn && rn % 2 != 0) return false;
                var m = domain / 2;
                var n = range / 2;
                switch (IntOf(d.Elements["/FunctionType"]))
                {
                    case 0:
                        return Is("/Size", m) && Is("/Encode", 2 * m) && Is("/Decode", 2 * n);
                    case 2:
                        var c0 = Count("/C0") ?? 1;
                        var c1 = Count("/C1") ?? 1;
                        return c0 == c1 && (n is null || c0 == n);
                    case 3:
                        var k = Count("/Functions");
                        return Is("/Bounds", k - 1) && Is("/Encode", 2 * k);
                    default:
                        return true;
                }
            default:
                return true;
        }
    }

    /// <summary>The number of places of a number array read under <paramref name="key"/> (ISO 32000-1 7.9.5, 8.3.4,
    /// 8.7.4.5, 12.5.2, 12.5.6, 8.6.5); null when it varies with what else is read.</summary>
    private static int[]? PlacesOf(string key) => key switch
    {
        "/BBox" or "/Rect" or "/FontBBox" or "/MediaBox" or "/CropBox" or "/BleedBox" or "/TrimBox" or "/ArtBox" or "/L" or "/RD" => [4],
        "/Matrix" => [6, 9], // a form's, a pattern's, a shading's; a CalRGB space's
        "/FontMatrix" => [6],
        "/WhitePoint" or "/BlackPoint" => [3],
        "/Coords" => [4, 6],
        _ => null,
    };

    /// <summary>Whether an array read in <paramref name="role"/> under <paramref name="slotKey"/> has more or fewer places
    /// than that reads, or a value at a place that reads none (a number where an entry is read, a string where a name
    /// is …).</summary>
    private static bool HoldsUnreadPlace(Role role, PdfArray a, string slotKey)
    {
        var count = a.Elements.Count;
        switch (role)
        {
            case Role.Numbers when PlacesOf(slotKey) is { } places:
                if (!places.Contains(count)) return true;
                foreach (var e in a.Elements)
                    if (OutlineIO.Resolve(e) is not (PdfInteger or PdfReal or PdfIntegerObject or PdfRealObject)) return true;
                return false;
            case Role.Numbers when slotKey is "/ProcSet" or "/Filter":
                var names = slotKey == "/ProcSet" ? ProcSetNames : FilterNames;
                foreach (var e in a.Elements)
                    if (OutlineIO.Resolve(e) is not PdfName n || !names.Contains(n.Value)) return true;
                return false;
            case Role.Numbers:
                break;
            case Role.FontSetting:
                return count != 2 || OutlineIO.Resolve(a.Elements[1]) is not (PdfInteger or PdfReal or PdfIntegerObject or PdfRealObject);
            case Role.ColorSpace:
                // ISO 32000-1 8.6: [/ICCBased stream], [/Indexed base hival lookup], [/Separation name alternate tint],
                // [/DeviceN names alternate tint attributes?], [/Pattern base?], [/CalRGB dict] …: a place more is unread.
                var most = NameOf(a.Elements[0]) switch
                {
                    "/Indexed" or "/I" or "/Separation" => 4,
                    "/DeviceN" => 5,
                    "/ICCBased" or "/Pattern" or "/CalGray" or "/CalRGB" or "/CalCMYK" or "/Lab" => 2,
                    _ => 1,
                };
                if (count > most) return true;
                break;
            case Role.DecodeParms or Role.OptionalContentList:
                break;
            default:
                // Lists of entries (content streams, fonts, annotations, functions): any other value is unread.
                foreach (var e in a.Elements)
                    if (OutlineIO.Resolve(e) is not (PdfDictionary or PdfArray or null or PdfNull)) return true;
                return false;
        }
        for (var i = 0; i < count; i++)
            switch (a.Elements[i])
            {
                case PdfString when !ReadsStringAt(role, a, i):
                case PdfName n when !NameReadAt(role, a, i, slotKey, n.Value):
                    return true;
            }
        return false;
    }

    /// <summary>The edges of an object: each key of a dictionary, each place of an array, with what it holds (directly,
    /// or through a reference) when that is an object.</summary>
    private static IEnumerable<(string? Key, int Index, PdfObject To)> Edges(PdfObject node)
    {
        switch (node)
        {
            case PdfDictionary d:
                foreach (var key in d.Elements.Keys)
                    if (OutlineIO.Resolve(d.Elements[key]) is PdfObject o) yield return (key, -1, o);
                break;
            case PdfArray a:
                for (var i = 0; i < a.Elements.Count; i++)
                    if (OutlineIO.Resolve(a.Elements[i]) is PdfObject o) yield return (null, i, o);
                break;
        }
    }

    /// <summary>Most objects the leak check visits (all its walks together).</summary>
    private const int MaxGraphVisits = 5_000_000;

    private sealed class GraphBudget(CancellationToken ct, Cut? cut = null)
    {
        private int _polls;

        public int Visits { get; private set; }

        /// <summary>Inside a loop over one object's edges (an array of a million elements is one visit).</summary>
        public void Poll()
        {
            if ((++_polls & 4095) == 0) ct.ThrowIfCancellationRequested();
        }

        public bool Spend()
        {
            if ((++Visits & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (cut is not null) cut.Work++;
            return Visits <= MaxGraphVisits;
        }
    }

    /// <summary>Removes the internal (GoTo) destinations of <paramref name="page"/>'s links; returns (annot index, target
    /// page, -1 when unknown) so they can be re-pointed at the output pages after the import.</summary>
    public static List<(int Annot, int Target)> DetachInternalLinks(PdfDocument source, PdfPage page)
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

    /// <summary>The references taken out by <see cref="CutPathsToPagesLeftOut"/> and the resource dictionaries it
    /// replaced; disposing puts them back.</summary>
    public sealed class Cut : IDisposable
    {
        /// <summary>Each change, with how to make it again and how to undo it.</summary>
        private readonly List<(Action Redo, Action Undo)> _changes = [];

        public int Count => _changes.Count;

        /// <summary>Units of work the cut spent (pages, objects walked, names looked up and kept): what it costs grows
        /// with what the kept pages reach, plus the source's pages when no <see cref="SourceIndex"/> was given.</summary>
        internal long Work { get; set; }

        /// <summary>Kept pages (source indices) whose import would bring along something a page left out reaches, not
        /// shared as what it is (<see cref="FindLeakyPages"/>).</summary>
        public HashSet<int> LeakyPages { get; } = [];

        /// <summary>When <see cref="LeakyPages"/> is not empty: every kept page that reaches something through a key no
        /// role reads (or in more than one slot), leaking or not (those included).</summary>
        public HashSet<int> UndeterminedPages { get; } = [];

        /// <summary>Every object the import of the kept pages copies (the leak check's kept walk); null when not walked
        /// (every page kept, none kept, past the budget).</summary>
        internal IReadOnlyCollection<PdfObject>? Reached { get; set; }

        /// <summary>The source's named destinations, as the cut read them (<see cref="SourceIndex.NamedDestinations"/>);
        /// null when nothing was cut (every page kept, or none).</summary>
        internal OutlineIO.DestinationNames? Names { get; set; }

        internal void Remove(PdfDictionary dict, string key, PdfItem item)
        {
            dict.Elements.Remove(key);
            _changes.Add((() => dict.Elements.Remove(key), () => dict.Elements[key] = item));
        }

        internal void Set(PdfDictionary dict, string key, PdfItem value)
        {
            var before = dict.Elements[key];
            dict.Elements[key] = value;
            _changes.Add((() => dict.Elements[key] = value, () =>
            {
                if (before is null) dict.Elements.Remove(key);
                else dict.Elements[key] = before;
            }));
        }

        /// <summary>Rebuilds <paramref name="array"/> once without the elements at <paramref name="indices"/>
        /// (ascending); one snapshot restores it.</summary>
        internal void RemoveAll(PdfArray array, List<int> indices)
        {
            var before = array.Elements.ToList();
            array.Elements.Clear();
            var next = 0;
            for (var i = 0; i < before.Count; i++)
            {
                if (next < indices.Count && indices[next] == i) { next++; continue; }
                array.Elements.Add(before[i]);
            }
            var after = array.Elements.ToList();
            _changes.Add((() => Fill(after), () => Fill(before)));

            void Fill(List<PdfItem> items)
            {
                array.Elements.Clear();
                foreach (var item in items) array.Elements.Add(item);
            }
        }

        /// <summary>Runs <paramref name="read"/> on the source as it was before this cut (every change undone), then
        /// makes the changes again, also when it throws (what the pages left out reach is read on the whole graph, not on
        /// what the cut left of it).</summary>
        internal T Uncut<T>(Func<T> read)
        {
            for (var i = _changes.Count - 1; i >= 0; i--) _changes[i].Undo();
            try
            {
                return read();
            }
            finally
            {
                foreach (var (redo, _) in _changes) redo();
            }
        }

        public void Dispose()
        {
            for (var i = _changes.Count - 1; i >= 0; i--) _changes[i].Undo();
            _changes.Clear();
        }
    }

    /// <summary>
    /// Page import copies a page's objects, never the catalog: an output made of imported pages has no /OCProperties, and
    /// content a kept page draws under an optional content group the source's default configuration hides (or shows only
    /// for some usage) is drawn by every viewer. This carries the source's optional content configuration over to the
    /// groups the imported pages hold, and to those only: a group only pages left out use is not in the output, nor is its
    /// /Name. The configuration is read once per source (<see cref="Read"/>, bounded, cancellable). <see cref="Mark"/>
    /// tags, after the cut and its leak check (the tag is a key no role reads) and before the import, the groups the import
    /// copies (<see cref="Cut.Reached"/>; every group when the cut walked nothing); the copies carry the tag;
    /// <see cref="Carry"/> then finds them in the output, removes every tag and writes a default configuration with the
    /// source's state for each (ISO 32000-1 8.11.4.3: /BaseState, /ON, /OFF, /AS, /Intent, /Order, /Locked, /RBGroups,
    /// each filtered to those groups; /Order without its labels, which name groups the output may not hold, and, in a
    /// merge, the groups of a source without /Order listed flat after it). The source's
    /// tags are removed when the mark is disposed.
    /// </summary>
    internal sealed class OptionalContentCarrier
    {
        /// <summary>At most this many groups per source are carried (the rest of a larger list is shown, as before).</summary>
        private const int MaxGroups = 100_000;

        /// <summary>At most this many entries of a source's configuration are read (/ON, /OFF, every /AS application's
        /// /OCGs, /Order, /Locked, /RBGroups together); past it the rest is not carried.</summary>
        internal const int MaxEntries = 4 * MaxGroups;

        private const int MaxOrderDepth = 32;

        private readonly string _key = "/HisuiOcg" + Guid.NewGuid().ToString("N");
        private readonly List<bool> _hidden = [];
        private readonly List<(string Event, List<string> Category, List<int> Groups)> _usage = [];
        private readonly List<object> _order = []; // a group's tag, or a nested list
        private readonly List<int> _unordered = []; // the groups of sources without /Order (a merge): listed flat after it
        private readonly List<int> _locked = [];
        private readonly List<List<int>> _radio = [];
        private bool _hasOrder;
        private List<string>? _intent; // the configuration's /Intent: a name, or names
        private readonly Dictionary<PdfDocument, Dictionary<PdfObject, int>> _sources = new(ReferenceEqualityComparer.Instance);

        /// <summary>Units of work spent reading configurations and tagging groups (tests: what it costs).</summary>
        internal long Work { get; private set; }

        /// <summary>Tags the groups of <paramref name="source"/> that the import after <paramref name="cut"/> copies (all of
        /// them without a cut, or when it walked nothing). Read once per source, whatever the number of marks (a split
        /// marks once per part, each part tagging what it reaches).</summary>
        public IDisposable Mark(PdfDocument source, Cut? cut = null, CancellationToken ct = default)
        {
            if (!_sources.TryGetValue(source, out var tags)) _sources[source] = tags = Read(source, ct);
            var tagged = new List<PdfDictionary>();
            if (tags.Count > 0)
                foreach (var o in cut?.Reached ?? tags.Keys)
                {
                    Spend(ct);
                    if (o is PdfDictionary group && tags.TryGetValue(group, out var tag) && !group.Elements.ContainsKey(_key))
                    {
                        group.Elements[_key] = new PdfInteger(tag);
                        tagged.Add(group);
                    }
                }
            return new Unmark(tagged, _key);
        }

        private void Spend(CancellationToken ct)
        {
            if ((++Work & 4095) == 0) ct.ThrowIfCancellationRequested();
        }

        /// <summary>The source's groups (by tag) and its default configuration, read once.</summary>
        private Dictionary<PdfObject, int> Read(PdfDocument source, CancellationToken ct)
        {
            var tags = new Dictionary<PdfObject, int>(ReferenceEqualityComparer.Instance);
            if (OutlineIO.Resolve(source.Internals.Catalog.Elements["/OCProperties"]) is not PdfDictionary properties ||
                OutlineIO.Resolve(properties.Elements["/OCGs"]) is not PdfArray groups) return tags;
            var entries = MaxEntries;
            var config = OutlineIO.Resolve(properties.Elements["/D"]) as PdfDictionary;
            var on = Members(config?.Elements["/ON"]);
            var off = Members(config?.Elements["/OFF"]);
            // PDFium's CPDF_OCContext::LoadOCGStateFromConfig: the base state, then /ON, then /OFF.
            var baseOff = NameOf(config?.Elements["/BaseState"]) == "/OFF";
            foreach (var item in groups.Elements.Take(MaxGroups))
            {
                Spend(ct);
                if (OutlineIO.Resolve(item) is PdfDictionary { Reference: not null } group && !tags.ContainsKey(group))
                {
                    tags[group] = _hidden.Count;
                    _hidden.Add(off.Contains(group) || baseOff && !on.Contains(group));
                }
            }
            if (OutlineIO.Resolve(config?.Elements["/AS"]) is PdfArray applications)
            {
                var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance); // one application listed many times: read once
                foreach (var item in applications.Elements.Take(MaxGroups))
                {
                    Spend(ct);
                    if (OutlineIO.Resolve(item) is PdfDictionary application && seen.Add(application) &&
                        NameOf(application.Elements["/Event"]) is { } name)
                        _usage.Add((name,
                            (OutlineIO.Resolve(application.Elements["/Category"]) as PdfArray)?.Elements.Take(16).Select(NameOf).OfType<string>().ToList() ?? [],
                            Tagged(Members(application.Elements["/OCGs"]))));
                }
            }
            _intent ??= OutlineIO.Resolve(config?.Elements["/Intent"]) switch
            {
                PdfName n => [n.Value],
                PdfArray a => a.Elements.Take(16).Select(NameOf).OfType<string>().ToList(),
                _ => null,
            };
            if (OutlineIO.Resolve(config?.Elements["/Order"]) is PdfArray order)
            {
                _hasOrder = true;
                ReadOrder(order, _order, 0, new HashSet<PdfObject>(ReferenceEqualityComparer.Instance));
            }
            else _unordered.AddRange(tags.Values); // shown by a layers panel only if another source's /Order lists them
            _locked.AddRange(Tagged(Members(config?.Elements["/Locked"])));
            if (OutlineIO.Resolve(config?.Elements["/RBGroups"]) is PdfArray radio)
                foreach (var item in radio.Elements.Take(MaxGroups))
                {
                    Spend(ct);
                    if (Tagged(Members(item)) is { Count: > 0 } set) _radio.Add(set);
                }
            return tags;

            List<int> Tagged(HashSet<PdfObject> members) => members.Where(tags.ContainsKey).Select(g => tags[g]).ToList();

            // The groups an array lists, within what is left of the entries to read.
            HashSet<PdfObject> Members(PdfItem? list)
            {
                var set = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
                if (OutlineIO.Resolve(list) is PdfArray array)
                    foreach (var e in array.Elements)
                    {
                        if (entries-- <= 0) break;
                        Spend(ct);
                        if (OutlineIO.Resolve(e) is PdfObject o) set.Add(o);
                    }
                return set;
            }

            // /Order: groups and nested arrays (a nested array's first string is its label: not carried).
            void ReadOrder(PdfArray array, List<object> into, int depth, HashSet<PdfObject> seenArrays)
            {
                if (depth > MaxOrderDepth || !seenArrays.Add(array)) return;
                foreach (var e in array.Elements)
                {
                    if (entries-- <= 0) return;
                    Spend(ct);
                    switch (OutlineIO.Resolve(e))
                    {
                        case PdfDictionary group when tags.TryGetValue(group, out var tag):
                            into.Add(tag);
                            break;
                        case PdfArray nested:
                            var list = new List<object>();
                            ReadOrder(nested, list, depth + 1, seenArrays);
                            if (list.Count > 0) into.Add(list);
                            break;
                    }
                }
            }
        }

        /// <summary>After the import, before the output is saved.</summary>
        public void Carry(PdfDocument output)
        {
            var copies = new SortedDictionary<int, PdfDictionary>();
            foreach (var o in output.Internals.GetAllObjects())
                if (o is PdfDictionary d && d.Elements.ContainsKey(_key))
                {
                    if (OutlineIO.Resolve(d.Elements[_key]) is PdfInteger tag && (uint)tag.Value < (uint)_hidden.Count && d.Reference is not null)
                        copies.TryAdd(tag.Value, d);
                    d.Elements.Remove(_key);
                }
            if (copies.Count == 0 || output.Internals.Catalog.Elements.ContainsKey("/OCProperties")) return;
            PdfArray Refs(IEnumerable<int> tags) =>
                new(output, tags.Where(copies.ContainsKey).Distinct().Select(t => (PdfItem)copies[t].Reference!).ToArray());
            var config = new PdfDictionary(output);
            config.Elements["/BaseState"] = new PdfName("/ON");
            config.Elements["/OFF"] = Refs(copies.Keys.Where(t => _hidden[t]));
            if (_hasOrder) config.Elements["/Order"] = Order([.. _order, .. _unordered]);
            if (_locked.Any(copies.ContainsKey)) config.Elements["/Locked"] = Refs(_locked);
            var radio = new PdfArray(output);
            foreach (var set in _radio)
                if (set.Any(copies.ContainsKey)) radio.Elements.Add(Refs(set));
            if (radio.Elements.Count > 0) config.Elements["/RBGroups"] = radio;
            if (_intent is not null) config.Elements["/Intent"] = new PdfArray(output, _intent.Select(v => (PdfItem)new PdfName(v)).ToArray());
            var applications = new PdfArray(output);
            foreach (var (name, category, groups) in _usage)
            {
                if (!groups.Any(copies.ContainsKey)) continue;
                var application = new PdfDictionary(output);
                application.Elements["/Event"] = new PdfName(name);
                application.Elements["/Category"] = new PdfArray(output, category.Select(c => (PdfItem)new PdfName(c)).ToArray());
                application.Elements["/OCGs"] = Refs(groups);
                applications.Elements.Add(application);
            }
            if (applications.Elements.Count > 0) config.Elements["/AS"] = applications;
            var properties = new PdfDictionary(output);
            properties.Elements["/OCGs"] = Refs(copies.Keys);
            properties.Elements["/D"] = config;
            output.Internals.Catalog.Elements["/OCProperties"] = properties;

            // The source's /Order, of the groups copied only (a nested list left empty goes too).
            PdfArray Order(List<object> items)
            {
                var array = new PdfArray(output);
                foreach (var item in items)
                    if (item is int tag)
                    {
                        if (copies.TryGetValue(tag, out var copy)) array.Elements.Add(copy.Reference!);
                    }
                    else if (Order((List<object>)item) is { Elements.Count: > 0 } nested) array.Elements.Add(nested);
                return array;
            }
        }

        private sealed class Unmark(List<PdfDictionary> tagged, string key) : IDisposable
        {
            public void Dispose()
            {
                foreach (var group in tagged) group.Elements.Remove(key);
                tagged.Clear();
            }
        }
    }
}
