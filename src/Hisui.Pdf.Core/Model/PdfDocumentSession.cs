namespace Hisui.Pdf.Core.Model;

/// <summary>
/// In-memory, non-destructive editing model for an open PDF — or a composition of several. Source
/// documents are kept as byte buffers keyed by id; the visible document is the ordered
/// <see cref="Pages"/> list. Structural operations (move/remove/rotate/crop/reorder/insert/duplicate/replace/merge)
/// edit the page list, and page labels are kept beside it; content operations (annotation/text-edit burn-in) replace a
/// source's bytes via <see cref="UpdateSource"/>. Both kinds are individually undoable: each snapshot captures the page
/// list, the labels and the source map together. The history is bounded by step count and by the source bytes it keeps alive; the
/// oldest steps go first. Turning the session back into bytes is the page-service's job
/// (BuildFromSession), which imports each referenced page in order and applies its rotation.
/// </summary>
public sealed class PdfDocumentSession
{
    /// <summary>Most undo steps kept; older ones are dropped first.</summary>
    internal const int DefaultMaxUndoSteps = 50;

    /// <summary>Most source bytes the history may keep alive beyond the current document (each distinct buffer counted
    /// once); older undo steps are dropped first.</summary>
    internal const long DefaultMaxHistoryBytes = 512L * 1024 * 1024;

    private readonly Dictionary<int, byte[]> _sources = new();
    private readonly Dictionary<int, int> _sourcePageCounts = new();
    private readonly List<PdfPageRef> _pages = new();
    // Page labels (positional ranges, normalized), and the ones the document arrived with (see SetInitialPageLabels).
    private IReadOnlyList<PageLabelRange> _labels = [];
    private IReadOnlyList<PageLabelRange> _initialLabels = [];
    private int? _initialLabelsSource;
    private readonly List<HistoryState> _undo = new(); // oldest first, newest last
    private readonly Stack<HistoryState> _redo = new();
    private readonly int _maxUndoSteps;
    private readonly long _maxHistoryBytes;
    private int _nextSourceId;
    private int _transactionDepth;
    private bool _transactionSnapshotted;

    public PdfDocumentSession() : this(DefaultMaxUndoSteps, DefaultMaxHistoryBytes) { }

    /// <summary>Test seam: a session with its own history limits.</summary>
    internal PdfDocumentSession(int maxUndoSteps, long maxHistoryBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxUndoSteps);
        ArgumentOutOfRangeException.ThrowIfNegative(maxHistoryBytes);
        _maxUndoSteps = maxUndoSteps;
        _maxHistoryBytes = maxHistoryBytes;
    }

    /// <summary>The ordered, visible pages of the working document.</summary>
    public IReadOnlyList<PdfPageRef> Pages => _pages;

    public int SourceCount => _sources.Count;

    /// <summary>Ids of the registered sources (not contiguous once an added source was undone and another added).</summary>
    public IReadOnlyCollection<int> SourceIds => _sources.Keys;

    /// <summary>The page label ranges (normalized: see <see cref="PageLabelRanges"/>); empty = plain page numbers.</summary>
    public IReadOnlyList<PageLabelRange> PageLabels => _labels;

    /// <summary>The label of the page at <paramref name="index"/> ("iii", "A-2", or "3" without labels).</summary>
    public string PageLabel(int index) => PageLabelRanges.Format(_labels, index);

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Identifies the current content: changes with every edit, and returns to an earlier value when undo or
    /// redo returns to that state. Compare with a value remembered at save time to know whether there are unsaved changes.</summary>
    public long Version { get; private set; }
    private long _lastVersion;

    /// <summary>
    /// Registers a source document and appends all of its pages. Returns the new source id. The first source of a session
    /// is the document it starts from (opened, restored or made in the app), not an edit: no undo step, and any history
    /// of the empty session before it is dropped, so undo never goes back to a document with no pages. Every later
    /// source (a merge) is one undo step.
    /// </summary>
    public int AddSource(byte[] pdfBytes, int pageCount)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(pageCount);

        if (_nextSourceId == 0)
        {
            _undo.Clear();
            _redo.Clear();
        }
        else Snapshot();
        Touch();
        var id = Register(pdfBytes, pageCount);
        for (var i = 0; i < pageCount; i++)
            _pages.Add(new PdfPageRef(id, i)); // appended pages continue the last label range: the labels stay as they are
        return id;
    }

    /// <summary>
    /// Registers a source document and inserts its pages <paramref name="sourcePages"/> (all of them when null, in
    /// order) before the page now at <paramref name="atIndex"/> (<see cref="Pages"/>.Count = at the end), as one undo
    /// step. Returns the new source id. Labels: see <see cref="PageLabelRanges.AfterInsert"/>.
    /// </summary>
    public int InsertSource(byte[] pdfBytes, int pageCount, int atIndex, IReadOnlyList<int>? sourcePages = null)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(pageCount);
        ArgumentOutOfRangeException.ThrowIfNegative(atIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(atIndex, _pages.Count);
        var pages = SourcePages(pageCount, sourcePages);

        Snapshot();
        Touch();
        var id = Register(pdfBytes, pageCount);
        _labels = PageLabelRanges.AfterInsert(_labels, atIndex, pages.Count, _pages.Count);
        _pages.InsertRange(atIndex, pages.Select(p => new PdfPageRef(id, p)));
        return id;
    }

    /// <summary>
    /// Replaces the <paramref name="count"/> pages from <paramref name="start"/> with the pages
    /// <paramref name="sourcePages"/> (all when null) of a newly registered source, as one undo step. Returns the new
    /// source id. Labels: see <see cref="PageLabelRanges.AfterReplace"/>.
    /// </summary>
    public int ReplacePages(int start, int count, byte[] pdfBytes, int pageCount, IReadOnlyList<int>? sourcePages = null)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(pageCount);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start + count, _pages.Count, nameof(count));
        var pages = SourcePages(pageCount, sourcePages);

        Snapshot();
        Touch();
        var id = Register(pdfBytes, pageCount);
        _labels = PageLabelRanges.AfterReplace(_labels, start, count, pages.Count, _pages.Count);
        _pages.RemoveRange(start, count);
        _pages.InsertRange(start, pages.Select(p => new PdfPageRef(id, p)));
        return id;
    }

    /// <summary>
    /// Inserts copies of the pages at <paramref name="indices"/> (in document order) right after the last of them, as
    /// one undo step; returns the copies' indices. <paramref name="copies"/> holds those pages, in that order, as a
    /// document of their own (<see cref="Abstractions.IPdfPageService.BuildPagesAsync"/>: rotation applied, uncropped);
    /// it becomes a new source, so each copy is an independent page (edits to one don't show on the other). A copy
    /// takes its original's crop, or the one given in <paramref name="crops"/> (in document order, in the copy's own
    /// coordinates: a copy made an image of its page has other boxes than its original).
    /// </summary>
    public IReadOnlyList<int> Duplicate(IReadOnlyList<int> indices, byte[] copies, int copiesPageCount, IReadOnlyList<PageBox?>? crops = null)
    {
        ArgumentNullException.ThrowIfNull(copies);
        var sorted = PageOrder.Validate(_pages.Count, indices);
        if (sorted.Count == 0) return [];
        if (copiesPageCount != sorted.Count)
            throw new ArgumentException($"{sorted.Count} pages to copy, {copiesPageCount} in the copy.", nameof(copiesPageCount));
        if (crops is not null && crops.Count != sorted.Count)
            throw new ArgumentException($"{sorted.Count} pages to copy, {crops.Count} crops.", nameof(crops));

        Snapshot();
        Touch();
        crops ??= sorted.Select(i => _pages[i].Crop).ToList();
        var id = Register(copies, copiesPageCount);
        var at = sorted[^1] + 1;
        _labels = PageLabelRanges.AfterInsert(_labels, at, sorted.Count, _pages.Count);
        _pages.InsertRange(at, crops.Select((crop, k) => new PdfPageRef(id, k, crop: crop)));
        return Enumerable.Range(at, sorted.Count).ToList();
    }

    /// <summary>
    /// Moves the pages at <paramref name="indices"/>, as one block in document order, to just before the page now at
    /// <paramref name="insertBefore"/> (<see cref="Pages"/>.Count = to the end), as one undo step; returns their new
    /// indices, with the order applied (<c>Order[i]</c> = former index of the page now at i). A move that changes
    /// nothing records no step. Labels stay (they label positions).
    /// </summary>
    public (IReadOnlyList<int> Order, IReadOnlyList<int> Moved) MovePages(IReadOnlyList<int> indices, int insertBefore)
    {
        var result = PageOrder.MoveBlock(_pages.Count, indices, insertBefore);
        if (!PageOrder.IsIdentity(result.Order)) Reorder(result.Order);
        return result;
    }

    /// <summary>Moves each page at <paramref name="indices"/> one place up (-1) or down (+1), as one undo step (none when
    /// nothing can move); returns the order applied and the pages' new indices.</summary>
    public (IReadOnlyList<int> Order, IReadOnlyList<int> Moved) ShiftPages(IReadOnlyList<int> indices, int offset)
    {
        var result = PageOrder.Shift(_pages.Count, indices, offset);
        if (!PageOrder.IsIdentity(result.Order)) Reorder(result.Order);
        return result;
    }

    /// <summary>
    /// Sets (or, with null, removes) the crop box of the given pages, as one undo step; entries that change nothing are
    /// skipped, and no step is recorded when none changes. See <see cref="PdfPageRef.Crop"/>.
    /// </summary>
    public void SetCrops(IReadOnlyList<(int Index, PageBox? Crop)> crops)
    {
        ArgumentNullException.ThrowIfNull(crops);
        foreach (var (index, _) in crops) ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_pages.Count, nameof(crops));
        var changes = crops.Where(c => _pages[c.Index].Crop != c.Crop).ToList();
        if (changes.Count == 0) return;

        Snapshot();
        Touch();
        foreach (var (index, crop) in changes) _pages[index].Crop = crop;
    }

    /// <summary>Replaces the page labels (normalized against the page count), as one undo step; none when they come
    /// out the same.</summary>
    public void SetPageLabels(IReadOnlyList<PageLabelRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var labels = PageLabelRanges.Normalize(ranges, _pages.Count);
        if (labels.SequenceEqual(_labels)) return;

        Snapshot();
        Touch();
        _labels = labels;
    }

    /// <summary>
    /// The page labels the document arrived with (read from <paramref name="sourceDocumentId"/>'s /PageLabels when it
    /// was opened): part of the opened document, not an edit, so no undo step and no new <see cref="Version"/>. A build
    /// leaves that source's own /PageLabels alone while the labels are still these.
    /// </summary>
    public void SetInitialPageLabels(int sourceDocumentId, IReadOnlyList<PageLabelRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (!_sources.ContainsKey(sourceDocumentId))
            throw new KeyNotFoundException($"Source {sourceDocumentId} not found.");
        _labels = _initialLabels = PageLabelRanges.Normalize(ranges, _pages.Count);
        _initialLabelsSource = sourceDocumentId;
    }

    /// <summary>
    /// True when a build of <paramref name="sourceDocumentId"/> as it is may keep that file's own /PageLabels: the
    /// labels are still those it arrived with (<see cref="SetInitialPageLabels"/>), or none were ever read or set.
    /// </summary>
    internal bool PageLabelsUnchangedFor(int sourceDocumentId) => _initialLabelsSource is { } source
        ? source == sourceDocumentId && _labels.SequenceEqual(_initialLabels)
        : _labels.Count == 0;

    private int Register(byte[] pdfBytes, int pageCount)
    {
        var id = _nextSourceId++;
        _sources[id] = pdfBytes;
        _sourcePageCounts[id] = pageCount;
        if (_copiesCarrying.TryGetValue(pdfBytes, out var carried)) _carried[id] = carried;
        return id;
    }

    // Sources made from this session's pages (BuildPagesAsync: a copy) that may hold content of other pages of it: the
    // copied pages had to be kept whole with something they share with those, which could not be checked. By source id,
    // the (source, page) whose content they may hold; noted on the copy's bytes, taken when they are registered.
    private readonly Dictionary<int, IReadOnlySet<(int Source, int Page)>> _carried = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], IReadOnlySet<(int Source, int Page)>> _copiesCarrying = new();

    /// <summary>Notes that <paramref name="copy"/>, pages of this session made into a document of their own, may hold
    /// content of the pages <paramref name="pages"/> (source id, source page) too. Any thread.</summary>
    internal void NoteCopyMayHold(byte[] copy, IReadOnlySet<(int Source, int Page)> pages) => _copiesCarrying.AddOrUpdate(copy, pages);

    /// <summary>The (source id, source page) whose content source <paramref name="sourceDocumentId"/> may hold besides
    /// its own pages: none unless it is a copy noted with <see cref="NoteCopyMayHold"/>.</summary>
    internal IReadOnlySet<(int Source, int Page)> MayHoldContentOf(int sourceDocumentId) =>
        _carried.TryGetValue(sourceDocumentId, out var pages) ? pages : NoPages;

    private static readonly IReadOnlySet<(int Source, int Page)> NoPages = new HashSet<(int Source, int Page)>();

    /// <summary>A page of no source of this session: what a source noted with <see cref="NoteMayHoldContentOfPagesLeftOut"/>
    /// may hold content of.</summary>
    private static readonly (int Source, int Page) PageNotInTheSession = (-1, -1);

    /// <summary>
    /// Notes that source <paramref name="sourceDocumentId"/> may hold content of pages that are not in this session: a
    /// recovery copy written after pages were left out of the document while a kept page carried something of theirs
    /// (<see cref="LeftOutContentReport"/>). Every output later built from it with a report says so, as the output the
    /// copy was made from would have. No undo step; kept by <see cref="CopyCurrent"/>.
    /// </summary>
    public void NoteMayHoldContentOfPagesLeftOut(int sourceDocumentId)
    {
        if (!_sources.ContainsKey(sourceDocumentId))
            throw new KeyNotFoundException($"Source {sourceDocumentId} not found.");
        _carried[sourceDocumentId] = new HashSet<(int Source, int Page)>(MayHoldContentOf(sourceDocumentId)) { PageNotInTheSession };
    }

    // A source page appears at most once in the document (a duplicate is a page of its own source, see Duplicate).
    private static IReadOnlyList<int> SourcePages(int pageCount, IReadOnlyList<int>? sourcePages)
    {
        if (sourcePages is null) return Enumerable.Range(0, pageCount).ToList();
        foreach (var p in sourcePages)
            if (p < 0 || p >= pageCount)
                throw new ArgumentOutOfRangeException(nameof(sourcePages), $"Source page {p} is out of range (0..{pageCount - 1}).");
        if (sourcePages.Distinct().Count() != sourcePages.Count)
            throw new ArgumentException("A source page is listed twice.", nameof(sourcePages));
        return sourcePages;
    }

    /// <summary>The bytes of the only source when the pages are exactly its own, in order, unrotated and uncropped, with
    /// the page labels it arrived with (so the working document is that file as is); null otherwise. Signing appends to
    /// these bytes instead of rebuilding the file.</summary>
    public byte[]? UnchangedSingleSource() => UnchangedSingleSource(ignoreCrops: false);

    /// <summary><see cref="UnchangedSingleSource()"/>; with <paramref name="ignoreCrops"/>, as if no page were cropped
    /// (for a build that leaves the crops out).</summary>
    internal byte[]? UnchangedSingleSource(bool ignoreCrops)
    {
        if (_sources.Count != 1 || _pages.Count == 0) return null;
        var (id, bytes) = _sources.First();
        if (_pages.Count != _sourcePageCounts[id] || !PageLabelsUnchangedFor(id)) return null;
        for (var i = 0; i < _pages.Count; i++)
            if (_pages[i].SourceDocumentId != id || _pages[i].SourcePageIndex != i || _pages[i].Rotation != PageRotation.None ||
                (!ignoreCrops && _pages[i].Crop is not null)) return null;
        return bytes;
    }

    /// <summary>
    /// A new session holding this one's current document (pages, rotations, crops, labels, sources) and
    /// <see cref="Version"/>, with no undo history. Cheap (source bytes are shared, never edited in place), so it can be
    /// taken on the thread that edits this session and then built elsewhere while this one keeps changing.
    /// </summary>
    public PdfDocumentSession CopyCurrent()
    {
        var copy = new PdfDocumentSession(_maxUndoSteps, _maxHistoryBytes);
        foreach (var (id, bytes) in _sources) copy._sources[id] = bytes;
        foreach (var (id, count) in _sourcePageCounts) copy._sourcePageCounts[id] = count;
        foreach (var (id, carried) in _carried) copy._carried[id] = carried;
        copy._pages.AddRange(Clone(_pages));
        copy._labels = _labels; // immutable lists: shared
        copy._initialLabels = _initialLabels;
        copy._initialLabelsSource = _initialLabelsSource;
        copy._nextSourceId = _nextSourceId;
        copy.Version = Version;
        copy._lastVersion = _lastVersion;
        return copy;
    }

    /// <summary>Bytes of a source document previously registered with <see cref="AddSource"/>.</summary>
    public byte[] GetSource(int sourceDocumentId) => _sources[sourceDocumentId];

    /// <summary>The page count a source was registered with (<see cref="AddSource"/>): the pages the user was shown.</summary>
    public int SourcePageCount(int sourceDocumentId) => _sourcePageCounts[sourceDocumentId];

    /// <summary>
    /// Replaces the bytes of an existing source (e.g. after burn-in annotation or text edit) and
    /// pushes an undo snapshot so the content change can be reverted. Inside a
    /// <see cref="BeginTransaction"/> scope several replacements coalesce into a single undo step.
    /// </summary>
    public void UpdateSource(int sourceDocumentId, byte[] newBytes)
    {
        ArgumentNullException.ThrowIfNull(newBytes);
        if (!_sources.ContainsKey(sourceDocumentId))
            throw new KeyNotFoundException($"Source {sourceDocumentId} not found.");
        Snapshot();
        Touch();
        _sources[sourceDocumentId] = newBytes;
        // The replaced buffer is now held only by the history: re-check the byte budget.
        TrimHistory();
    }

    /// <summary>
    /// Opens a scope in which several mutations collapse into one undo step. The snapshot is taken
    /// lazily on the first mutation inside the scope; dispose the returned token to close it. Used for
    /// document-wide operations (e.g. watermarking every source) so one user action is one undo.
    /// Nested scopes share the outermost snapshot.
    /// </summary>
    public IDisposable BeginTransaction() => new Transaction(this);

    /// <summary>Moves the page at <paramref name="fromIndex"/> to <paramref name="toIndex"/>.</summary>
    public void Move(int fromIndex, int toIndex)
    {
        Snapshot();
        Touch();
        var item = _pages[fromIndex];
        _pages.RemoveAt(fromIndex);
        _pages.Insert(toIndex, item);
    }

    /// <summary>Removes the pages at the given indices (deduplicated). Labels: see <see cref="PageLabelRanges.AfterRemove"/>.</summary>
    public void RemoveAt(params IReadOnlyList<int> indices)
    {
        Snapshot();
        Touch();
        _labels = PageLabelRanges.AfterRemove(_labels, indices, _pages.Count);
        foreach (var i in indices.Distinct().OrderByDescending(x => x))
            _pages.RemoveAt(i);
    }

    /// <summary>Applies <paramref name="delta"/> rotation (cumulative) to a single page.</summary>
    public void Rotate(int index, PageRotation delta)
    {
        Snapshot();
        Touch();
        _pages[index].Rotation = Combine(_pages[index].Rotation, delta);
    }

    /// <summary>Reorders the whole page list to match <paramref name="newOrder"/> (a permutation of indices).</summary>
    public void Reorder(IReadOnlyList<int> newOrder)
    {
        Snapshot();
        Touch();
        var reordered = newOrder.Select(i => _pages[i]).ToList();
        _pages.Clear();
        _pages.AddRange(reordered);
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Capture());
        var state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Restore(state);
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Add(Capture());
        Restore(_redo.Pop());
        return true;
    }

    private void Snapshot()
    {
        // Inside a transaction only the first mutation records a snapshot; the rest coalesce into it.
        if (_transactionDepth > 0)
        {
            if (_transactionSnapshotted) return;
            _transactionSnapshotted = true;
        }
        _undo.Add(Capture());
        _redo.Clear();
        TrimHistory();
    }

    /// <summary>
    /// Drops the oldest undo steps until at most <see cref="_maxUndoSteps"/> remain and the source buffers the history
    /// keeps alive beyond the current document fit in <see cref="_maxHistoryBytes"/>. Each buffer is counted once (by
    /// reference): steps that share a buffer with each other or with the current document cost nothing extra. The
    /// current state is never touched, and the newest step always stays (the edit just made remains undoable even when
    /// its own buffers exceed the budget, so the history may briefly hold up to one extra document). Called when
    /// history grows (new step, or a buffer replaced by UpdateSource).
    /// </summary>
    private void TrimHistory()
    {
        if (_undo.Count > _maxUndoSteps)
            _undo.RemoveRange(0, _undo.Count - _maxUndoSteps);

        var current = new HashSet<byte[]>(_sources.Values, ReferenceEqualityComparer.Instance);
        var counted = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        foreach (var state in _redo) bytes += Retained(state);

        // Newest first: the steps kept are the newest ones whose buffers together still fit, and at least the newest.
        for (var i = _undo.Count - 1; i >= 0; i--)
        {
            bytes += Retained(_undo[i]);
            if (bytes <= _maxHistoryBytes) continue;
            _undo.RemoveRange(0, Math.Min(i + 1, _undo.Count - 1));
            return;
        }

        long Retained(HistoryState state)
        {
            long added = 0;
            foreach (var buffer in state.Sources.Values)
                if (!current.Contains(buffer) && counted.Add(buffer))
                    added += buffer.Length;
            return added;
        }
    }

    // Every mutation (including the coalesced ones inside a transaction) gets a fresh version.
    private void Touch() => Version = ++_lastVersion;

    // A snapshot captures the page list, the labels and the source map together. The page refs are cloned (they
    // are mutable — see Rotate, SetCrops); the label list is never edited in place, so it is shared; the source map is
    // a shallow copy, which is enough because source bytes are immutable (UpdateSource swaps the reference, never edits
    // the array in place).
    private HistoryState Capture() => new(Clone(_pages), _labels, new Dictionary<int, byte[]>(_sources), Version);

    private void Restore(HistoryState state)
    {
        _pages.Clear();
        _pages.AddRange(state.Pages);
        _labels = state.Labels;
        _sources.Clear();
        foreach (var (id, bytes) in state.Sources)
            _sources[id] = bytes;
        Version = state.Version;
    }

    private static List<PdfPageRef> Clone(IEnumerable<PdfPageRef> pages) => pages.Select(p => p.Clone()).ToList();

    private static PageRotation Combine(PageRotation current, PageRotation delta) =>
        (PageRotation)(((int)current + (int)delta + 360) % 360);

    private sealed record HistoryState(List<PdfPageRef> Pages, IReadOnlyList<PageLabelRange> Labels, Dictionary<int, byte[]> Sources, long Version);

    private sealed class Transaction : IDisposable
    {
        private readonly PdfDocumentSession _session;
        private bool _disposed;

        public Transaction(PdfDocumentSession session)
        {
            _session = session;
            _session._transactionDepth++;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--_session._transactionDepth == 0)
                _session._transactionSnapshotted = false;
        }
    }
}
