using Hisui.Pdf.Core.Services;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Start-screen thumbnails share PDFium's process-wide gate with the document the user opens: they run only
/// while <see cref="ForegroundWork"/> is idle, and stop the moment foreground work begins.</summary>
public class ForegroundWorkTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static CancellationToken Done(Task<CancellationToken> task)
    {
        Assert.True(task.Wait(Wait), "did not become idle");
        return task.Result;
    }

    [Fact]
    public async Task WhenIdle_ReturnsAtOnce_WhenNothingRuns()
    {
        var work = new ForegroundWork();

        var idle = work.WhenIdleAsync();

        Assert.True(idle.IsCompletedSuccessfully);
        Assert.False((await idle).IsCancellationRequested);
        Assert.False(work.IsActive);
    }

    [Fact]
    public void Enter_CancelsTheIdleToken_BeforeItReturns()
    {
        var work = new ForegroundWork();
        var idle = Done(work.WhenIdleAsync());

        using var scope = work.Enter();

        Assert.True(idle.IsCancellationRequested);
        Assert.True(work.IsActive);
    }

    [Fact]
    public async Task WhenIdle_WaitsForEveryScope_ThenGivesAFreshToken()
    {
        var work = new ForegroundWork();
        var stale = Done(work.WhenIdleAsync());
        var open = work.Enter();
        var other = work.Enter(); // overlapping: a second tab opening a file

        var idle = work.WhenIdleAsync();
        Assert.False(idle.IsCompleted);
        open.Dispose();
        await Task.Delay(100);
        Assert.False(idle.IsCompleted, "resumed while foreground work still runs");
        other.Dispose();

        var token = Done(idle);
        Assert.False(token.IsCancellationRequested);
        Assert.True(stale.IsCancellationRequested);
        Assert.False(work.IsActive);
    }

    [Fact]
    public void Scope_DisposedTwice_EndsOnce()
    {
        var work = new ForegroundWork();
        var first = work.Enter();
        using var second = work.Enter();

        first.Dispose();
        first.Dispose(); // must not end the second scope too

        Assert.True(work.IsActive);
        Assert.False(work.WhenIdleAsync().IsCompleted);
    }

    [Fact]
    public async Task WhenIdle_CanBeCancelled()
    {
        var work = new ForegroundWork();
        using var scope = work.Enter();
        using var cts = new CancellationTokenSource();

        var idle = work.WhenIdleAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle.WaitAsync(Wait));
        Assert.True(idle.IsCanceled);
    }

    [Fact]
    public void EachIdlePeriod_HasItsOwnToken()
    {
        var work = new ForegroundWork();
        work.Enter().Dispose();
        var second = Done(work.WhenIdleAsync());

        Assert.False(second.IsCancellationRequested);
        work.Enter().Dispose();
        Assert.True(second.IsCancellationRequested);
        Assert.False(Done(work.WhenIdleAsync()).IsCancellationRequested);
    }
}
