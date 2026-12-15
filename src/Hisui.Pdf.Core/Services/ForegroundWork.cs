namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Lets optional background work give way to work the user waits for. PDFium runs one call at a time in the whole
/// process (<see cref="PdfiumRenderer"/>'s gate), so a background render started just before an open delays that open.
/// Foreground work is announced with <see cref="Enter"/>; background work waits in <see cref="WhenIdleAsync"/> until no
/// such scope is open and gets a token that is cancelled the moment the next one begins. Thread-safe.
/// </summary>
public sealed class ForegroundWork
{
    /// <summary>The instance the app uses: one for every tab and window, as PDFium's gate is.</summary>
    public static ForegroundWork Shared { get; } = new();

    private readonly object _lock = new();
    private int _active;
    // The current idle period: cancelled when foreground work begins, replaced by a new one for the next period.
    private CancellationTokenSource _idlePeriod = new();
    // Completed when the last scope ends; a new one is made when the first scope begins.
    private TaskCompletionSource _idle = NewIdle(completed: true);

    /// <summary>True while any scope from <see cref="Enter"/> is open.</summary>
    public bool IsActive
    {
        get { lock (_lock) return _active > 0; }
    }

    /// <summary>Marks foreground work until the returned scope is disposed (scopes nest and may overlap). The token handed
    /// out by <see cref="WhenIdleAsync"/> for the idle period this ends is cancelled before this returns.</summary>
    public IDisposable Enter()
    {
        CancellationTokenSource? ended = null;
        lock (_lock)
        {
            if (_active++ == 0)
            {
                ended = _idlePeriod;
                _idlePeriod = new CancellationTokenSource();
                _idle = NewIdle(completed: false);
            }
        }
        ended?.Cancel(); // outside the lock: callbacks registered on the token run here
        return new Scope(this);
    }

    /// <summary>Waits until no foreground work runs, then gives a token that is cancelled as soon as the next foreground
    /// work begins. <paramref name="cancellationToken"/> ends the wait (<see cref="OperationCanceledException"/>).</summary>
    public async Task<CancellationToken> WhenIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task idle;
            lock (_lock)
            {
                if (_active == 0) return _idlePeriod.Token;
                idle = _idle.Task;
            }
            await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Exit()
    {
        TaskCompletionSource? idle = null;
        lock (_lock)
        {
            if (--_active == 0) idle = _idle;
        }
        idle?.TrySetResult();
    }

    private static TaskCompletionSource NewIdle(bool completed)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed) idle.SetResult();
        return idle;
    }

    private sealed class Scope(ForegroundWork owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Exit();
        }
    }
}
