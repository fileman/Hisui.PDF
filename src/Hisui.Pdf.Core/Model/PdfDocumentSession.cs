namespace Hisui.Pdf.Core.Model;

/// <summary>
/// In-memory, non-destructive editing model for an open PDF — or a composition of several. Source
/// documents are kept as byte buffers keyed by id; the visible document is the ordered
/// <see cref="Pages"/> list. Structural operations (move/remove/rotate/reorder/merge) edit the page
/// list; content operations (annotation/text-edit burn-in) replace a source's bytes via
/// <see cref="UpdateSource"/>. Both kinds are individually undoable: each snapshot captures the page
/// list and the source map together. The history is bounded by step count and by the source bytes it keeps alive; the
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
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Identifies the current content: changes with every edit, and returns to an earlier value when undo or
    /// redo returns to that state. Compare with a value remembered at save time to know whether there are unsaved changes.</summary>
    public long Version { get; private set; }
    private long _lastVersion;

    /// <summary>Registers a source document and appends all of its pages. Returns the new source id.</summary>
    public int AddSource(byte[] pdfBytes, int pageCount)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(pageCount);

        Snapshot();
        Touch();
        var id = _nextSourceId++;
        _sources[id] = pdfBytes;
        _sourcePageCounts[id] = pageCount;
        for (var i = 0; i < pageCount; i++)
            _pages.Add(new PdfPageRef(id, i));
        return id;
    }

    /// <summary>The bytes of the only source when the pages are exactly its own, in order and unrotated (so the working
    /// document is that file as is); null otherwise. Signing appends to these bytes instead of rebuilding the file.</summary>
    public byte[]? UnchangedSingleSource()
    {
        if (_sources.Count != 1 || _pages.Count == 0) return null;
        var (id, bytes) = _sources.First();
        if (_pages.Count != _sourcePageCounts[id]) return null;
        for (var i = 0; i < _pages.Count; i++)
            if (_pages[i].SourceDocumentId != id || _pages[i].SourcePageIndex != i || _pages[i].Rotation != PageRotation.None) return null;
        return bytes;
    }

    /// <summary>
    /// A new session holding this one's current document (pages, rotations, sources) and <see cref="Version"/>, with no
    /// undo history. Cheap (source bytes are shared, never edited in place), so it can be taken on the thread that edits
    /// this session and then built elsewhere while this one keeps changing.
    /// </summary>
    public PdfDocumentSession CopyCurrent()
    {
        var copy = new PdfDocumentSession(_maxUndoSteps, _maxHistoryBytes);
        foreach (var (id, bytes) in _sources) copy._sources[id] = bytes;
        foreach (var (id, count) in _sourcePageCounts) copy._sourcePageCounts[id] = count;
        copy._pages.AddRange(Clone(_pages));
        copy._nextSourceId = _nextSourceId;
        copy.Version = Version;
        copy._lastVersion = _lastVersion;
        return copy;
    }

    /// <summary>Bytes of a source document previously registered with <see cref="AddSource"/>.</summary>
    public byte[] GetSource(int sourceDocumentId) => _sources[sourceDocumentId];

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

    /// <summary>Removes the pages at the given indices (deduplicated).</summary>
    public void RemoveAt(params IReadOnlyList<int> indices)
    {
        Snapshot();
        Touch();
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

    // A snapshot captures the page list and the source map together. The page refs are cloned (they
    // are mutable — see Rotate); the source map is a shallow copy, which is enough because source
    // bytes are immutable (UpdateSource swaps the reference, never edits the array in place).
    private HistoryState Capture() => new(Clone(_pages), new Dictionary<int, byte[]>(_sources), Version);

    private void Restore(HistoryState state)
    {
        _pages.Clear();
        _pages.AddRange(state.Pages);
        _sources.Clear();
        foreach (var (id, bytes) in state.Sources)
            _sources[id] = bytes;
        Version = state.Version;
    }

    private static List<PdfPageRef> Clone(IEnumerable<PdfPageRef> pages) =>
        pages.Select(p => new PdfPageRef(p.SourceDocumentId, p.SourcePageIndex, p.Rotation)).ToList();

    private static PageRotation Combine(PageRotation current, PageRotation delta) =>
        (PageRotation)(((int)current + (int)delta + 360) % 360);

    private sealed record HistoryState(List<PdfPageRef> Pages, Dictionary<int, byte[]> Sources, long Version);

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
