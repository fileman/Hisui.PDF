using System.Diagnostics;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Limits for walks over a file's object graph. A broken or hostile file can make a /Parent chain or a /Kids tree loop,
/// or share one node between many branches, and every walk must still end without overflowing the stack. Two kinds of
/// walk are used:
/// <list type="bullet">
/// <item>Where meeting a node again adds nothing (a /Parent chain, a name-tree search, an outline, an action's /Next),
/// the walk visits each dictionary once (<see cref="SelfAndAncestors"/>, <see cref="NewVisited"/>) and stops at
/// <see cref="MaxDepth"/>.</item>
/// <item>Where a node reached by another route means something else (a field's full name depends on the route; a page
/// tree node listed twice lists its pages twice), <see cref="RouteWalk"/> stops only a loop on the current route, caps
/// the route at <see cref="MaxDepth"/> and the whole walk at a visit budget.</item>
/// </list>
/// Text removal through form XObjects has its own bound (ContentTextRemover.FormWalk).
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
    /// at most <see cref="MaxDepth"/> long, and the whole walk visits at most <paramref name="maxVisits"/> nodes (kids
    /// shared between many parents could otherwise multiply it). Running out of visits is traced as a warning: the walk
    /// is then incomplete.
    /// </summary>
    /// <param name="what">What is walked, for the warning.</param>
    public sealed class RouteWalk(string what, int maxVisits = RouteWalk.MaxVisits)
    {
        /// <summary>Default visit budget; real field trees have a few thousand nodes.</summary>
        public const int MaxVisits = 100_000;

        private readonly HashSet<PdfDictionary> _route = NewVisited();
        private int _visits;
        private long _scans;

        /// <summary>Counts a visit; false once the walk is over its budget.</summary>
        public bool Visit()
        {
            if (++_visits <= maxVisits) return true;
            if (_visits == maxVisits + 1)
                Trace.TraceWarning($"Hisui.Pdf: {what} walk stopped after {maxVisits} nodes (kids shared too often); the result is incomplete.");
            return false;
        }

        /// <summary>Counts one array entry looked at (named or not, so a /Kids array of a million unnamed entries reached
        /// by many routes costs what it scans); false once over ten times the visit budget.</summary>
        public bool Scan()
        {
            if (++_scans <= 10L * maxVisits) return true;
            if (_scans == 10L * maxVisits + 1)
                Trace.TraceWarning($"Hisui.Pdf: {what} walk stopped after {10L * maxVisits} entries; the result is incomplete.");
            return false;
        }

        /// <summary>The walk ran out of a budget, or left kids unvisited because the route was too deep: what it produced
        /// is incomplete. (A loop closing on the route is not a cut-off: those nodes were reached.)</summary>
        public bool Exhausted => _visits > maxVisits || _scans > 10L * maxVisits || _tooDeep;

        private bool _tooDeep;

        /// <summary>Steps into <paramref name="node"/>'s kids; false when it is already on the route or the route is too deep.</summary>
        public bool Enter(PdfDictionary node)
        {
            if (_route.Contains(node)) return false;
            if (_route.Count >= MaxDepth)
            {
                if (!_tooDeep) Trace.TraceWarning($"Hisui.Pdf: {what} walk stopped at depth {MaxDepth}; the result is incomplete.");
                _tooDeep = true;
                return false;
            }
            return _route.Add(node);
        }

        public void Leave(PdfDictionary node) => _route.Remove(node);
    }
}
