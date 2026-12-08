using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// What the viewer relies on to keep paging live and memory bounded: a render superseded by a newer page is dropped
/// before PDFium opens or draws anything (latest wins), and a closed tab's documents can be closed in the shared
/// renderer (Release) so their pinned buffers are collected.
/// </summary>
public class PdfRendererLifetimeTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly PdfiumRenderer _sut = new();

    public void Dispose() => _sut.Dispose();

    [Fact]
    public async Task Release_ClosesTheDocument_AndARenderAfterwardsReopensIt()
    {
        var a = PdfFixtureBuilder.Create(1);
        var b = PdfFixtureBuilder.Create(1);
        await _sut.RenderPageAsync(a, 0, 36);
        await _sut.RenderPageAsync(b, 0, 36);
        Assert.Equal(2, _sut.OpenDocumentCount);

        _sut.Release(a);
        Assert.Equal(1, _sut.OpenDocumentCount);

        _sut.Release(a); // already closed: no-op
        _sut.Release(PdfFixtureBuilder.Create(1)); // never opened: no-op
        Assert.Equal(1, _sut.OpenDocumentCount);

        var page = await _sut.RenderPageAsync(a, 0, 36);
        Assert.True(page.Width > 0);
        Assert.Equal(2, _sut.OpenDocumentCount);
    }

    [Fact]
    public void Release_MatchesTheArrayNotItsContent()
    {
        var a = PdfFixtureBuilder.Create(1);
        var sameBytes = (byte[])a.Clone(); // another tab's copy of the same file
        _sut.WithDocument(a, (_, _) => 0);
        _sut.WithDocument(sameBytes, (_, _) => 0);

        _sut.Release(sameBytes);

        Assert.Equal(1, _sut.OpenDocumentCount);
        Assert.Equal(1, _sut.WithDocument(a, (_, count) => count)); // still open, not reopened
        Assert.Equal(1, _sut.OpenDocumentCount);
    }

    [Fact]
    public async Task Render_CancelledBeforeItStarts_OpensNothing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.RenderPageAsync(PdfFixtureBuilder.Create(1), 0, 72, cts.Token));
        Assert.Equal(0, _sut.OpenDocumentCount);
    }

    [Fact]
    public async Task Render_CancelledWhileWaitingForPdfium_IsDroppedWithoutOpeningItsDocument()
    {
        var busy = PdfFixtureBuilder.Create(1);
        var superseded = PdfFixtureBuilder.Create(1);
        using var inside = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();

        // Another render holds the PDFium gate (as a slow page does while the user pages on).
        var holder = Task.Run(() => _sut.WithDocument(busy, (_, _) =>
        {
            inside.Set();
            return finish.Wait(Wait);
        }));
        Assert.True(inside.Wait(Wait), "the gate holder did not start");

        using var cts = new CancellationTokenSource();
        var queued = _sut.RenderPageAsync(superseded, 0, 72, cts.Token);
        await Task.Delay(100); // let it reach the gate
        Assert.False(queued.IsCompleted);

        cts.Cancel(); // a newer page was selected
        finish.Set();

        Assert.True(await holder);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, _sut.OpenDocumentCount); // only the holder's document: the superseded one was never opened
    }
}
