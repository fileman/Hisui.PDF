using System.Runtime.CompilerServices;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>Raw outline (bookmark) and destination handling, shared by the navigation service and the session build.</summary>
internal static class OutlineIO
{
    /// <summary>A source's named destinations, each name with every value it is given (the catalog's /Dests and every
    /// entry of the /Names /Dests tree, duplicates included: <see cref="PageImport.SourceIndex.NamedDestinations"/>).
    /// <paramref name="Incomplete"/>: they were not all read (past the budget), so any name may lead anywhere.</summary>
    internal sealed record DestinationNames(IReadOnlyDictionary<string, List<PdfItem>> Values, bool Incomplete);

    /// <summary>Tests only: each <see cref="Read"/> with kept pages adds the units of work it spent (an AsyncLocal, so it
    /// flows into the build's worker thread).</summary>
    internal static readonly AsyncLocal<StrongBox<long>?> ReadWorkForTests = new();

    /// <summary>The outline. With <paramref name="kept"/> (the pages an output keeps, by index), a bookmark that may lead
    /// to a page left out is not read, its title included, and its children move up to its place (as PageImport's ActionsOut cuts a holder whole): its /Dest, or any GoTo among its /A and the actions
    /// that chains by /Next, goes to a page not kept, or that chain goes on past what <see cref="ChainedGoToDests"/>
    /// walks. A named destination goes to a page not kept when any of its values does (as the cut's
    /// DestinationOut), looked up in <paramref name="names"/> (the cut's, read once; null: read here when a page is left
    /// out), each destination and each name once per read, so the work is linear in the outline and the names. None when <paramref name="doc"/> is <see cref="UnreliableRead.IsFlagged"/> and a page is left out.</summary>
    public static List<PdfBookmark> Read(PdfDocument doc, Func<int, bool>? kept = null, DestinationNames? names = null,
        CancellationToken ct = default)
    {
        var pages = PageIndexMap(doc);
        var root = doc.Internals.Catalog.Elements.GetDictionary("/Outlines");
        if (root is null) return [];
        var check = kept is null ? null : new KeptCheck(doc, pages, kept, names, ct);
        // In a source PDFsharp may not have read as PDFium does, any bookmark may lead
        // anywhere (a /Dest PDFium reads as page 1 is page 0 here): none is read (UnreliableRead).
        if (check is not null && UnreliableRead.IsFlagged(doc) && check.AnyOut()) return [];
        var result = ReadSiblings(doc, Resolve(root.Elements["/First"]) as PdfDictionary, pages, 0, PdfTreeWalk.NewVisited(), check);
        if (check is not null && ReadWorkForTests.Value is { } work) work.Value += check.Work;
        return result;
    }

    /// <summary>Each outline item is read once in the whole outline (<paramref name="seen"/>): an item shared between
    /// branches or a /First or /Next loop can't multiply the walk.</summary>
    private static List<PdfBookmark> ReadSiblings(PdfDocument doc, PdfDictionary? item, Dictionary<PdfDictionary, int> pages, int depth,
        HashSet<PdfDictionary> seen, KeptCheck? check)
    {
        var result = new List<PdfBookmark>();
        for (; item is not null && depth < 32 && seen.Add(item); item = Resolve(item.Elements["/Next"]) as PdfDictionary)
        {
            check?.Step();
            var (gotos, complete, steps) = ChainedGoToDests(item.Elements["/A"]);
            var dest = item.Elements["/Dest"] ?? (gotos.Count > 0 ? gotos[0] : null);
            var children = ReadSiblings(doc, Resolve(item.Elements["/First"]) as PdfDictionary, pages, depth + 1, seen, check);
            if (check is null)
            {
                result.Add(new PdfBookmark(item.Elements.GetString("/Title"), DestPage(doc, dest, pages), children));
                continue;
            }
            check.Work += steps;
            if (!complete || check.Out(item.Elements["/Dest"]) || gotos.Exists(check.Out))
            {
                result.AddRange(children);
                continue;
            }
            result.Add(new PdfBookmark(item.Elements.GetString("/Title"), check.Page(dest), children));
        }
        return result;
    }

    /// <summary>What <see cref="Read"/> checks a bookmark's destinations with when pages are left out: whether one may
    /// lead to a page not kept, each destination item (by identity) and each name once.</summary>
    private sealed class KeptCheck(PdfDocument doc, Dictionary<PdfDictionary, int> pages, Func<int, bool> kept,
        DestinationNames? names, CancellationToken ct)
    {
        private readonly Dictionary<PdfItem, bool> _out = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, bool> _nameOut = new(StringComparer.Ordinal);
        private readonly Dictionary<PdfItem, int> _page = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, int> _namePage = new(StringComparer.Ordinal);
        private bool? _anyOut;
        private DestinationNames? _names = names;

        public long Work { get; set; }

        /// <summary>One outline item.</summary>
        public void Step()
        {
            Work++;
            ct.ThrowIfCancellationRequested();
        }

        /// <summary>Whether <paramref name="to"/> (a /Dest or a GoTo's /D) may lead to a page left out: an explicit
        /// destination to one (its page, or a page number), or a name (also inside << /D … >>, as the cut reads it) any
        /// of whose values does; any name when the names were not all read, or not read as PDFium looks it up.</summary>
        public bool Out(PdfItem? to)
        {
            if (to is null) return false;
            Work++;
            if (_out.TryGetValue(to, out var known)) return known;
            var d = Resolve(to);
            if (d is PdfDictionary wrapped && wrapped.Elements["/S"] is null) d = Resolve(wrapped.Elements["/D"]);
            // A name or string item is read, checked and hashed once, however many
            // destinations share it (as the cut's DestinationOut; work in its length once, counted).
            if (d is PdfString or PdfStringObject or PdfName or PdfNameObject && _out.TryGetValue(d, out known)) return _out[to] = known;
            if (PageImport.SourceIndex.TextOf(d) is not { } name) return _out[to] = IsOut(DestPage(doc, d, pages));
            Work += name.Length / 64;
            // A name or string not read as PDFium looks it up may lead anywhere (as the cut's DestinationOut).
            return _out[to] = _out[d!] = PageImport.SourceIndex.IsPlainText(d) ? NameOut(name) : AnyOut();
        }

        /// <summary>The page a kept bookmark goes to, as <see cref="DestPage"/> tells it, a name looked up in the names
        /// read (each of its values goes to a kept page or nowhere, or the bookmark is not read: the first that goes to a
        /// page, each name once); each destination item once (bookmarks sharing one /A array share its first GoTo).</summary>
        public int Page(PdfItem? dest)
        {
            if (dest is null) return -1;
            if (_page.TryGetValue(dest, out var known)) return known;
            return _page[dest] = Lookup();

            int Lookup()
            {
                if (_names is { Incomplete: false } read && Resolve(dest) is PdfName or PdfString &&
                    PageImport.SourceIndex.TextOf(dest) is { } name)
                    return NamePage(read, name);
                return DestPage(doc, dest, pages);
            }
        }

        private int NamePage(DestinationNames read, string name)
        {
            if (_namePage.TryGetValue(name, out var known)) return known;
            if (read.Values.TryGetValue(name, out var values))
                foreach (var value in values)
                {
                    Work++;
                    ct.ThrowIfCancellationRequested();
                    if (Resolve(value) is PdfArray or PdfDictionary && DestPage(doc, value, pages) is >= 0 and var page)
                        return _namePage[name] = page;
                }
            return _namePage[name] = -1;
        }

        private bool NameOut(string name)
        {
            if (_nameOut.TryGetValue(name, out var known)) return known;
            if (!AnyOut()) return _nameOut[name] = false; // every page kept: no value can go elsewhere
            if (_names is null)
            {
                var index = new PageImport.SourceIndex(doc, ct: ct); // off the build (it passes the cut's)
                Work += index.Work;
                _names = new DestinationNames(index.NamedDestinations, index.Incomplete || index.NamedDestinationsIncomplete);
            }
            if (_names.Incomplete) return _nameOut[name] = true;
            if (!_names.Values.TryGetValue(name, out var values)) return _nameOut[name] = false;
            foreach (var value in values)
            {
                Work++;
                ct.ThrowIfCancellationRequested();
                if (Resolve(value) is PdfArray or PdfDictionary && IsOut(DestPage(doc, value, pages))) return _nameOut[name] = true;
            }
            return _nameOut[name] = false;
        }

        public bool AnyOut()
        {
            if (_anyOut is null)
            {
                Work += doc.PageCount;
                _anyOut = Enumerable.Range(0, doc.PageCount).Any(p => !kept(p));
            }
            return _anyOut.Value;
        }

        private bool IsOut(int page) => page >= 0 && !kept(page);
    }

    /// <summary>Replaces the outline. <paramref name="pageOf"/> maps a bookmark's page index to the page to target (null: no destination).</summary>
    public static void Write(PdfDocument doc, IReadOnlyList<PdfBookmark> bookmarks, Func<int, PdfPage?> pageOf)
    {
        doc.Internals.Catalog.Elements.Remove("/Outlines");
        if (bookmarks.Count == 0) return;
        var root = new PdfDictionary(doc);
        doc.Internals.AddObject(root);
        root.Elements.SetName("/Type", "/Outlines");
        var count = WriteChildren(doc, root, bookmarks, pageOf);
        root.Elements.SetInteger("/Count", count);
        doc.Internals.Catalog.Elements["/Outlines"] = root.Reference;
    }

    private static int WriteChildren(PdfDocument doc, PdfDictionary parent, IReadOnlyList<PdfBookmark> items, Func<int, PdfPage?> pageOf)
    {
        PdfDictionary? prev = null;
        var visible = 0;
        foreach (var b in items)
        {
            var item = new PdfDictionary(doc);
            doc.Internals.AddObject(item);
            item.Elements.SetString("/Title", b.Title);
            item.Elements["/Parent"] = parent.Reference;
            if (pageOf(b.PageIndex) is { Reference: { } pageRef })
                item.Elements["/Dest"] = new PdfArray(doc, pageRef, new PdfName("/Fit"));
            if (prev is null) parent.Elements["/First"] = item.Reference;
            else { prev.Elements["/Next"] = item.Reference; item.Elements["/Prev"] = prev.Reference; }
            parent.Elements["/Last"] = item.Reference;
            visible++;
            if (b.Children.Count > 0) visible += WriteChildren(doc, item, b.Children, pageOf); // open: children counted
            if (b.Children.Count > 0) item.Elements.SetInteger("/Count", CountAll(b.Children));
            prev = item;
        }
        return visible;

        static int CountAll(IReadOnlyList<PdfBookmark> list) => list.Sum(x => 1 + CountAll(x.Children));
    }

    public static Dictionary<PdfDictionary, int> PageIndexMap(PdfDocument doc)
    {
        var map = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < doc.PageCount; i++) map[doc.Pages[i]] = i;
        return map;
    }

    public static PdfItem? GoToDest(PdfDictionary? action) =>
        action is not null && action.Elements.GetName("/S") == "/GoTo" ? action.Elements["/D"] : null;

    /// <summary>The destinations of the GoTo actions among <paramref name="action"/> and the actions it chains by /Next (a
    /// dictionary or an array of them, ISO 32000-1 12.6.2), depth first, each action once, in at most
    /// <see cref="PdfTreeWalk.MaxDepth"/> steps: each item pushed is one (each element of an array too, a
    /// number included, so many bookmarks sharing one long array cost bookmarks × that cap at most). Complete is false
    /// where the chain goes on past that: what it leads to is not known. Steps: the items pushed.</summary>
    public static (List<PdfItem> Dests, bool Complete, int Steps) ChainedGoToDests(PdfItem? action)
    {
        var dests = new List<PdfItem>();
        if (action is null) return (dests, true, 0);
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<PdfItem?>();
        var steps = 0;
        if (!Push(action)) return (dests, false, steps);
        while (stack.Count > 0)
        {
            switch (Resolve(stack.Pop()))
            {
                case PdfArray list when seen.Add(list):
                    for (var i = list.Elements.Count - 1; i >= 0; i--)
                        if (!Push(list.Elements[i])) return (dests, false, steps);
                    break;
                case PdfDictionary a when seen.Add(a):
                    if (GoToDest(a) is { } dest) dests.Add(dest);
                    if (a.Elements["/Next"] is { } next && !Push(next)) return (dests, false, steps);
                    break;
            }
        }
        return (dests, true, steps);

        bool Push(PdfItem? item)
        {
            if (++steps > PdfTreeWalk.MaxDepth) return false;
            stack.Push(item);
            return true;
        }
    }

    /// <summary>Zero-based page an explicit or named destination points to; -1 when unknown.</summary>
    public static int DestPage(PdfDocument doc, PdfItem? dest, Dictionary<PdfDictionary, int> pages)
    {
        var d = Resolve(dest);
        if (d is PdfName or PdfString) d = Resolve(Named(doc, d is PdfName n ? n.Value[1..] : ((PdfString)d).Value));
        if (d is PdfDictionary dd) d = Resolve(dd.Elements["/D"]); // named destination stored as << /D [...] >>
        if (d is PdfArray { Elements.Count: > 0 } arr)
        {
            var first = Resolve(arr.Elements[0]);
            if (first is PdfDictionary page && pages.TryGetValue(page, out var index)) return index;
            if (first is PdfInteger number && number.Value >= 0 && number.Value < doc.PageCount) return number.Value; // remote-style index
        }
        return -1;
    }

    private static PdfItem? Named(PdfDocument doc, string name)
    {
        var catalog = doc.Internals.Catalog;
        if (catalog.Elements.GetDictionary("/Dests") is { } dests && dests.Elements.ContainsKey("/" + name)) return dests.Elements["/" + name];
        return catalog.Elements.GetDictionary("/Names")?.Elements.GetDictionary("/Dests") is { } tree
            ? FindInTree(tree, name, 0, PdfTreeWalk.NewVisited())
            : null;
    }

    /// <summary>Each name tree node is searched once (<paramref name="seen"/>): a kid shared between branches or a
    /// /Kids loop can't multiply the walk.</summary>
    private static PdfItem? FindInTree(PdfDictionary node, string name, int depth, HashSet<PdfDictionary> seen)
    {
        if (depth > 32 || !seen.Add(node)) return null;
        if (node.Elements.GetArray("/Names") is { } names)
            for (var i = 0; i + 1 < names.Elements.Count; i += 2)
                if ((Resolve(names.Elements[i]) as PdfString)?.Value == name) return names.Elements[i + 1];
        if (node.Elements.GetArray("/Kids") is { } kids)
            foreach (var kid in kids.Elements.Select(Resolve).OfType<PdfDictionary>())
                if (FindInTree(kid, name, depth + 1, seen) is { } hit) return hit;
        return null;
    }

    public static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
}
