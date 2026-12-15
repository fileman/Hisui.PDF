using Hisui.Pdf.Core.Abstractions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// PDFsharp and PDFium read a page tree by different rules. PDFium (what the user sees:
/// thumbnails, the redaction render) takes a node with no /Kids key as a page, counts the root's /Count, and has a page
/// inherit /Resources, /MediaBox, /CropBox and /Rotate by climbing /Parent, its own /Resources used whole. PDFsharp's
/// import (PdfPages.FlattenPageTree) takes a /Type /Page node as a page even with /Kids, inherits along the /Kids path,
/// merges the categories a page's own (direct) /Resources lacks from the nearest ancestor's, and recurses on /Kids with
/// no visited set. Where they differ, the page cut is not the page the user picked (probe: the secret page saved on
/// delete, extract, split and redaction), and a flag can't put the right page there: the operation is refused
/// (<see cref="IrregularPageTreeException"/>). Read on the tree as PDFsharp parsed it, before anything flattens it.
/// </summary>
internal static class PageTreeCheck
{
    /// <summary>PDFium's kMaxPageLevel: it reads no page deeper than this.</summary>
    internal const int MaxDepth = 1024;

    private static readonly string[] Inheritable = ["/Resources", "/MediaBox", "/CropBox", "/Rotate"];

    /// <summary>A page under PDFium's rule, the node whose /Kids list it, and the nearest node on the /Kids path holding
    /// each <see cref="Inheritable"/> key (what PDFsharp copies onto it).</summary>
    private sealed record Leaf(PdfReference Reference, PdfDictionary Page, PdfDictionary?[] Suppliers);

    /// <summary>Refuses a page tree PDFsharp's flattening can't finish: a node reached twice (a /Kids cycle recurses until
    /// the stack overflows, which no catch survives; a shared one multiplies) or deeper than <see cref="MaxDepth"/>.
    /// Anything else is left to the reader as before.</summary>
    public static void RefuseUnbounded(PdfDocument doc) => Walk(doc, strict: false);

    /// <summary>Refuses <paramref name="doc"/> (not flattened yet) unless the pages PDFsharp makes of it are PDFium's: the
    /// same objects in the same order, <paramref name="pdfiumPageCount"/> of them (when known), each inheriting what PDFium
    /// gives it. Flattens it. <paramref name="fillOwnResources"/>: a category an ancestor's /Resources has and a
    /// page's own (direct) ones lack gets an empty dictionary there (PDFium reads the page alike; PDFsharp merges nothing
    /// into it), else such a page is refused. Returns the work done (nodes and keys looked at).</summary>
    public static long RefuseUnlessAsPdfiumReads(PdfDocument doc, int? pdfiumPageCount, bool fillOwnResources = false,
        CancellationToken cancellationToken = default)
    {
        var chains = new ParentChains(cancellationToken);
        var leaves = Walk(doc, strict: true, chains)!;
        if (pdfiumPageCount is { } count && count != leaves.Count)
            throw new IrregularPageTreeException($"PDFium counts {count} pages, the page tree holds {leaves.Count}");
        foreach (var leaf in leaves) CheckInherited(leaf, chains, fillOwnResources ? doc : null);

        PdfArray flat;
        try
        {
            flat = doc.Pages.PagesArray; // PDFsharp's flattening, on the tree checked above
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IrregularPageTreeException("PDFsharp can't read its page tree", ex);
        }
        if (flat.Elements.Count != leaves.Count || doc.PageCount != leaves.Count)
            throw new IrregularPageTreeException($"PDFsharp reads {flat.Elements.Count} pages, PDFium {leaves.Count}");
        for (var i = 0; i < leaves.Count; i++)
            if (flat.Elements[i] is not PdfReference page || !page.ObjectID.Equals(leaves[i].Reference.ObjectID))
                throw new IrregularPageTreeException($"page {i + 1} is another object for PDFsharp than for PDFium");
        return chains.Work;
    }

    /// <summary>The pages under PDFium's rule, in order (iterative: a deep tree can't overflow the stack here), and with
    /// <paramref name="strict"/> what each inherits along the /Kids path; a root that is a page is refused then (null
    /// otherwise). An entry that is no page object, or /Kids that is no array, is passed over: PDFsharp's flattening fails
    /// on it (refused) or PDFium counts other pages (refused).</summary>
    private static List<Leaf>? Walk(PdfDocument doc, bool strict, ParentChains? chains = null)
    {
        if (Resolve(doc.Internals.Catalog.Elements["/Pages"]) is not PdfDictionary root || !root.Elements.ContainsKey("/Kids"))
            return strict ? throw new IrregularPageTreeException("no page tree, or a root that is a page") : null;
        var leaves = new List<Leaf>();
        var nodes = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(PdfReference? Reference, PdfDictionary Node, int Depth, PdfDictionary?[] Suppliers)>();
        stack.Push((null, root, 0, new PdfDictionary?[Inheritable.Length]));
        while (stack.TryPop(out var item))
        {
            var (reference, node, depth, inherited) = item;
            chains?.Spend();
            if (!node.Elements.ContainsKey("/Kids"))
            {
                leaves.Add(new Leaf(reference!, node, inherited));
                continue;
            }
            if (!nodes.Add(node)) throw new IrregularPageTreeException("a page tree node is reached twice (a /Kids cycle)");
            if (depth >= MaxDepth) throw new IrregularPageTreeException("the page tree is too deep");
            var suppliers = inherited;
            if (strict)
            {
                suppliers = (PdfDictionary?[])inherited.Clone();
                for (var k = 0; k < Inheritable.Length; k++)
                    if (Has(node, Inheritable[k])) suppliers[k] = node;
            }
            if (Resolve(node.Elements["/Kids"]) is not PdfArray kids) continue;
            for (var i = kids.Elements.Count - 1; i >= 0; i--) // pushed backwards: popped in /Kids order
                if (kids.Elements[i] is PdfReference { Value: PdfDictionary kid } kidReference)
                    stack.Push((kidReference, kid, depth + 1, suppliers));
        }
        return leaves;
    }

    /// <summary>Each key <paramref name="leaf"/> inherits comes from the node PDFium finds up its /Parent chain (none when
    /// that chain has none), and a page with its own /Resources gets no category added to them.</summary>
    private static void CheckInherited(Leaf leaf, ParentChains chains, PdfDocument? fillIn)
    {
        for (var k = 0; k < Inheritable.Length; k++)
        {
            chains.Spend();
            if (Has(leaf.Page, Inheritable[k])) continue;
            if (!ReferenceEquals(chains.Supplier(Resolve(leaf.Page.Elements["/Parent"]) as PdfDictionary, k), leaf.Suppliers[k]))
                throw new IrregularPageTreeException($"a page inherits {Inheritable[k]} from another node than its /Parent");
        }
        // PDFsharp adds the ancestor's categories to a page's own direct /Resources (to a copy of an indirect one, which it
        // drops); PDFium uses the page's own whole. /ProcSet draws nothing. An empty category reads as a missing one.
        if (leaf.Page.Elements["/Resources"] is PdfDictionary own && leaf.Suppliers[0] is { } ancestor &&
            Resolve(ancestor.Elements["/Resources"]) is PdfDictionary inherited)
            foreach (var category in inherited.Elements.Keys.ToList())
            {
                chains.Spend();
                if (category == "/ProcSet" || own.Elements.ContainsKey(category)) continue;
                if (fillIn is null) throw new IrregularPageTreeException($"a page's own /Resources would get {category} of an ancestor");
                own.Elements[category] = new PdfDictionary(fillIn);
            }
    }

    /// <summary>For each <see cref="Inheritable"/> key, the nearest node up a /Parent chain holding it, as PDFium climbs it
    /// (stopping at a node seen before), memoised per node (once per leaf it was quadratic, a chain under many
    /// leaves). A climb past <see cref="MaxDepth"/> + 1 nodes is refused (a page that deep under its /Kids path is, so
    /// its /Parent chain is not that path). Counts the work and observes the token.</summary>
    private sealed class ParentChains(CancellationToken cancellationToken)
    {
        private readonly Dictionary<PdfDictionary, (PdfDictionary? Supplier, int Length)>[] _memo =
            [.. Inheritable.Select(_ => new Dictionary<PdfDictionary, (PdfDictionary?, int)>(ReferenceEqualityComparer.Instance))];

        public long Work { get; private set; }

        public void Spend()
        {
            if ((++Work & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>The nearest node from <paramref name="start"/> up its /Parent chain (itself included) holding key
        /// <paramref name="k"/>; null when none does.</summary>
        public PdfDictionary? Supplier(PdfDictionary? start, int k)
        {
            var memo = _memo[k];
            var path = new List<PdfDictionary>();
            var onPath = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            PdfDictionary? supplier = null;
            var tail = 0; // nodes climbed past the end of path (a memoised node's own climb)
            for (var node = start; node is not null; node = Resolve(node.Elements["/Parent"]) as PdfDictionary)
            {
                if (memo.TryGetValue(node, out var known))
                {
                    (supplier, tail) = known;
                    break;
                }
                if (!onPath.Add(node)) break; // a cycle: no node on it holds the key (the climb stopped at the first that does)
                if (path.Count > MaxDepth) throw new IrregularPageTreeException("a page's /Parent chain is too long");
                Spend();
                path.Add(node);
                if (Has(node, Inheritable[k]))
                {
                    supplier = node;
                    break;
                }
            }
            if (path.Count + tail > MaxDepth + 1) throw new IrregularPageTreeException("a page's /Parent chain is too long");
            for (var i = path.Count - 1; i >= 0; i--) memo[path[i]] = (supplier, path.Count - i + tail);
            return supplier;
        }
    }

    /// <summary>Whether <paramref name="node"/> holds <paramref name="key"/>; one whose value is null (PDFium climbs past a
    /// reference to nothing, PDFsharp doesn't) is refused.</summary>
    private static bool Has(PdfDictionary node, string key)
    {
        if (node.Elements[key] is not { } item) return false;
        if (Resolve(item) is null or PdfNull or PdfNullObject)
            throw new IrregularPageTreeException($"a page tree {key} is null");
        return true;
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference reference ? reference.Value : item;
}
