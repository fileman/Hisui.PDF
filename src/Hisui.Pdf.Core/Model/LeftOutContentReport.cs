namespace Hisui.Pdf.Core.Model;

/// <summary>
/// Filled by an operation that leaves pages out of its output (delete, extract, split): whether a kept page had to be
/// copied with something it shares with a page left out and whose use could not be checked (content that can't be read
/// as a viewer reads it, application private data such as /PieceInfo). Such a page is kept whole, so that it shows as
/// before; the output may then still hold objects of the pages left out, not shown but readable with a PDF tool.
/// </summary>
public sealed class LeftOutContentReport
{
    private int _pages;
    private long _work;
    private readonly HashSet<int> _outputPages = [];

    /// <summary>Kept pages copied with content of pages left out that could not be checked, over every output of the
    /// operation (a page may count once per step that copied it).</summary>
    public int PagesKeptWhole => Volatile.Read(ref _pages);

    /// <summary>The output may hold objects of the pages left out.</summary>
    public bool MayHoldLeftOutContent => PagesKeptWhole > 0;

    /// <summary>Of a document built from a session (<see cref="Abstractions.IPdfPageService.BuildFromSessionAsync"/>):
    /// the pages so kept, by index in that document, so that an operation taking some of its pages further (extract)
    /// tells only about those it takes.</summary>
    public IReadOnlyCollection<int> OutputPagesKeptWhole
    {
        get { lock (_outputPages) return [.. _outputPages]; }
    }

    /// <summary>Units of work the operation's cuts spent (tests: how the cost grows with the document).</summary>
    internal long Work => Interlocked.Read(ref _work);

    internal void Add(int pagesKeptWhole, long work, IEnumerable<int>? outputPages = null)
    {
        Interlocked.Add(ref _pages, pagesKeptWhole);
        Interlocked.Add(ref _work, work);
        if (outputPages is not null)
            lock (_outputPages) _outputPages.UnionWith(outputPages);
    }
}
