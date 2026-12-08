using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Limits for walks over a file's object graph. A broken or hostile file can make a /Parent chain or a /Kids tree loop,
/// or share one node between many branches: every walk visits each dictionary once (a shared set of visited nodes) and
/// goes no deeper than <see cref="MaxDepth"/>, so it ends, in time linear in the file, and a recursive one cannot
/// overflow the stack.
/// </summary>
internal static class PdfTreeWalk
{
    /// <summary>Deepest field tree, name tree or /Parent chain followed; real ones are a handful of levels.</summary>
    public const int MaxDepth = 256;

    /// <summary>A visited set for one walk (dictionaries compare by identity).</summary>
    public static HashSet<PdfDictionary> NewVisited() => new(ReferenceEqualityComparer.Instance);

    /// <summary><paramref name="node"/> and its /Parent ancestors, nearest first, each once: a loop ends where it closes.</summary>
    public static IEnumerable<PdfDictionary> SelfAndAncestors(PdfDictionary node)
    {
        var seen = NewVisited();
        for (PdfDictionary? d = node; d is not null && seen.Count < MaxDepth && seen.Add(d); d = Resolve(d.Elements["/Parent"]) as PdfDictionary)
            yield return d;
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    /// <summary>
    /// State of a depth-first /Kids walk that must reach a node once per route (a field listed in /Fields and under its
    /// parent has a name for each): a node is not entered again while it is on the current route (a loop), the route is
    /// at most <see cref="MaxDepth"/> long, and the whole walk visits at most <see cref="MaxVisits"/> nodes (kids shared
    /// between many parents could otherwise multiply it).
    /// </summary>
    public sealed class RouteWalk
    {
        /// <summary>Most nodes one walk visits; real field trees have a few thousand.</summary>
        public const int MaxVisits = 100_000;

        private readonly HashSet<PdfDictionary> _route = NewVisited();
        private int _visits;

        /// <summary>Counts a visit; false once the walk is over its budget.</summary>
        public bool Visit() => ++_visits <= MaxVisits;

        /// <summary>Steps into <paramref name="node"/>'s kids; false when it is already on the route or the route is too deep.</summary>
        public bool Enter(PdfDictionary node) => _route.Count < MaxDepth && _route.Add(node);

        public void Leave(PdfDictionary node) => _route.Remove(node);
    }
}
