using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>Where else than the page text the patterns of "find and redact" occur (#83): how many comments, fields,
/// links and attached files hold at least one match.</summary>
public sealed record OutsideTextMatches(int Comments, int FieldValues, int Links, int Attachments)
{
    public static readonly OutsideTextMatches None = new(0, 0, 0, 0);

    public int Total => Comments + FieldValues + Links + Attachments;

    public static OutsideTextMatches operator +(OutsideTextMatches a, OutsideTextMatches b) =>
        new(a.Comments + b.Comments, a.FieldValues + b.FieldValues, a.Links + b.Links, a.Attachments + b.Attachments);
}

/// <summary>
/// "Find and redact" searches the text the pages show. This reads, without changing anything, the places it does not
/// search, and counts the matches of the same patterns there (#83, option B in design/issue-83-redaction-search-options.md):
/// comments and other annotations (their text, rich text and subject), form field values and choice options, link
/// addresses (web and launched files), and attached files' names and descriptions (not their content). Bounded: each
/// dictionary once, field trees at most <see cref="PdfTreeWalk.MaxDepth"/> deep, at most <see cref="MaxStrings"/>
/// strings read; cancellable. A pattern that times out on a string counts no match there.
/// </summary>
public static class PatternsOutsidePageText
{
    /// <summary>Most strings tested in one document.</summary>
    public const int MaxStrings = 200_000;

    public static Task<OutsideTextMatches> FindAsync(byte[] pdf, IReadOnlyList<Regex> patterns, CancellationToken ct = default) =>
        Task.Run(() => Find(pdf, patterns, ct), ct);

    public static OutsideTextMatches Find(byte[] pdf, IReadOnlyList<Regex> patterns, CancellationToken ct = default)
    {
        if (patterns.Count == 0) return OutsideTextMatches.None;
        using var doc = UnreliableRead.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);
        var budget = MaxStrings;
        int Count(PdfItem? item)
        {
            if (budget <= 0 || EmbeddedFileTree.TextOf(item) is not { Length: > 0 } text) return 0;
            budget--;
            var n = 0;
            foreach (var p in patterns)
            {
                try { n += p.Matches(text).Count; }
                catch (RegexMatchTimeoutException) { /* counts nothing here */ }
            }
            return n;
        }

        int comments = 0, fields = 0, links = 0, attachments = 0;
        var visited = PdfTreeWalk.NewVisited();

        // Annotations, page by page. Widgets are counted through the field tree below (a widget's value is its field's).
        for (var p = 0; p < doc.PageCount && budget > 0; p++)
        {
            ct.ThrowIfCancellationRequested();
            if (Resolve(doc.Pages[p].Elements["/Annots"]) is not PdfArray annots) continue;
            foreach (var item in annots.Elements)
            {
                if (Resolve(item) is not PdfDictionary annot || !visited.Add(annot)) continue;
                switch (annot.Elements.GetName("/Subtype"))
                {
                    case "/Widget":
                        break;
                    case "/Link":
                        links += Has(ActionTargets(annot, Count, visited));
                        break;
                    case "/FileAttachment":
                        attachments += Has(FileSpec(Resolve(annot.Elements["/FS"]), Count));
                        comments += Has(Count(annot.Elements["/Contents"]));
                        break;
                    default:
                        comments += Has(Count(annot.Elements["/Contents"]) + Count(annot.Elements["/RC"]) + Count(annot.Elements["/Subj"]));
                        break;
                }
            }
        }

        // Form fields: values (/V, a string or an array of strings) and choice options (/Opt), the whole tree.
        if (Resolve(doc.Internals.Catalog.Elements["/AcroForm"]) is PdfDictionary acro && Resolve(acro.Elements["/Fields"]) is PdfArray roots)
        {
            var seen = PdfTreeWalk.NewVisited();
            var pending = new Stack<(PdfDictionary Field, int Depth)>();
            for (var i = roots.Elements.Count - 1; i >= 0; i--)
                if (Resolve(roots.Elements[i]) is PdfDictionary root) pending.Push((root, 0));
            while (pending.Count > 0 && budget > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (field, depth) = pending.Pop();
                if (depth >= PdfTreeWalk.MaxDepth || !seen.Add(field)) continue;
                fields += Has(Strings(field.Elements["/V"], Count) + Strings(field.Elements["/Opt"], Count));
                if (Resolve(field.Elements["/Kids"]) is PdfArray kids)
                    for (var k = kids.Elements.Count - 1; k >= 0; k--)
                        if (Resolve(kids.Elements[k]) is PdfDictionary kid) pending.Push((kid, depth + 1));
            }
        }

        // Attached files listed in the catalog's name tree.
        foreach (var entry in EmbeddedFileTree.Entries(doc, ct))
        {
            if (budget <= 0) break;
            if (!visited.Add(entry.Spec)) continue; // also the file of a /FileAttachment counted above
            attachments += Has(Count(entry.KeyItem) + FileSpec(entry.Spec, Count));
        }

        return new OutsideTextMatches(comments, fields, links, attachments);
    }

    private static PdfItem? Resolve(PdfItem? item) => EmbeddedFileTree.Resolve(item);

    private static int Has(int matches) => matches > 0 ? 1 : 0;

    /// <summary>A string, or the strings of an array (an /Opt entry may itself be a [export, shown] pair).</summary>
    private static int Strings(PdfItem? item, Func<PdfItem?, int> count) => Resolve(item) switch
    {
        PdfArray array => array.Elements.Sum(e => Resolve(e) is PdfArray pair ? pair.Elements.Sum(count) : count(e)),
        var single => count(single),
    };

    /// <summary>A file specification: a string, or a dictionary's names (/F, /UF) and description (/Desc).</summary>
    private static int FileSpec(PdfItem? spec, Func<PdfItem?, int> count) => Resolve(spec) switch
    {
        PdfDictionary d => count(d.Elements["/F"]) + count(d.Elements["/UF"]) + count(d.Elements["/Desc"]),
        var s => count(s),
    };

    /// <summary>A link's action chain (/A and its /Next actions): web addresses (/URI) and launched or remote files (/F).</summary>
    private static int ActionTargets(PdfDictionary link, Func<PdfItem?, int> count, HashSet<PdfDictionary> visited)
    {
        var n = 0;
        var pending = new Stack<PdfItem?>();
        pending.Push(link.Elements["/A"]);
        var steps = 0;
        while (pending.Count > 0 && steps++ < 1000)
        {
            switch (Resolve(pending.Pop()))
            {
                case PdfArray array:
                    foreach (var e in array.Elements) pending.Push(e);
                    break;
                case PdfDictionary action when visited.Add(action):
                    n += count(action.Elements["/URI"]) + FileSpec(action.Elements["/F"], count);
                    pending.Push(action.Elements["/Next"]);
                    break;
            }
        }
        return n;
    }
}
