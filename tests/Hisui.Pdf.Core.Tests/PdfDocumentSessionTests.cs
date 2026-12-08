using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Tests.Fixtures;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfDocumentSessionTests
{
    // ── AddSource / GetSource ─────────────────────────────────────────────────

    [Fact]
    public void AddSource_RegistersSourceAndPages()
    {
        var session = new PdfDocumentSession();
        var bytes = PdfFixtureBuilder.Create(3);

        var id = session.AddSource(bytes, 3);

        Assert.Equal(0, id);
        Assert.Equal(3, session.Pages.Count);
        Assert.Equal(bytes, session.GetSource(id));
    }

    [Fact]
    public void AddSource_PushesUndoSnapshot()
    {
        var session = new PdfDocumentSession();
        Assert.False(session.CanUndo);

        session.AddSource(PdfFixtureBuilder.Create(1), 1);

        Assert.True(session.CanUndo);
    }

    // ── UpdateSource ──────────────────────────────────────────────────────────

    [Fact]
    public void UpdateSource_ReplacesBytes()
    {
        var session = new PdfDocumentSession();
        var original = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(original, 1);

        var updated = PdfFixtureBuilder.Create(1);
        session.UpdateSource(id, updated);

        Assert.Equal(updated, session.GetSource(id));
        Assert.NotEqual(original, session.GetSource(id));
    }

    [Fact]
    public void UpdateSource_DoesNotChangePageList()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource(PdfFixtureBuilder.Create(2), 2);
        var pageCountBefore = session.Pages.Count;
        var undoCountBefore = session.CanUndo;

        session.UpdateSource(id, PdfFixtureBuilder.Create(2));

        Assert.Equal(pageCountBefore, session.Pages.Count);
    }

    [Fact]
    public void UpdateSource_PushesUndoSnapshot()
    {
        var session = new PdfDocumentSession();
        var original = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(original, 1);

        session.UpdateSource(id, PdfFixtureBuilder.Create(1));

        // Content edits (annotation/text burn-in) are undoable: one undo reverts the edit while the
        // source stays registered — proving UpdateSource recorded a snapshot distinct from AddSource's.
        Assert.True(session.Undo());
        Assert.Same(original, session.GetSource(id));
    }

    [Fact]
    public void UpdateSource_ThrowsForUnknownId()
    {
        var session = new PdfDocumentSession();
        Assert.Throws<KeyNotFoundException>(() => session.UpdateSource(99, [0x25, 0x50, 0x44, 0x46]));
        // Failed validation runs before Snapshot(), so it must not record a phantom undo entry.
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void UpdateSource_ThrowsForNullBytes()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource(PdfFixtureBuilder.Create(1), 1);
        Assert.Throws<ArgumentNullException>(() => session.UpdateSource(id, null!));
    }

    // ── content undo / redo (annotation & text-edit burn-in) ──────────────────

    [Fact]
    public void Undo_AfterUpdateSource_RestoresOriginalBytes()
    {
        var session = new PdfDocumentSession();
        var original = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(original, 1);
        var annotated = PdfFixtureBuilder.Create(2);
        session.UpdateSource(id, annotated);
        Assert.Same(annotated, session.GetSource(id));

        Assert.True(session.Undo());

        Assert.Same(original, session.GetSource(id));
    }

    [Fact]
    public void Redo_AfterUndoOfUpdateSource_RestoresUpdatedBytes()
    {
        var session = new PdfDocumentSession();
        var original = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(original, 1);
        var annotated = PdfFixtureBuilder.Create(2);
        session.UpdateSource(id, annotated);
        session.Undo();

        Assert.True(session.Redo());

        Assert.Same(annotated, session.GetSource(id));
    }

    [Fact]
    public void Undo_AfterUpdateSource_PreservesPageList()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource(PdfFixtureBuilder.Create(3), 3);
        var pages = session.Pages.ToList();
        session.UpdateSource(id, PdfFixtureBuilder.Create(3));

        session.Undo();

        // A content edit never touches the page list — undoing it must leave the pages intact.
        Assert.Equal(3, session.Pages.Count);
        Assert.Equal(pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex)),
                     session.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex)));
    }

    [Fact]
    public void UpdateSource_ClearsRedoStack()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource(PdfFixtureBuilder.Create(1), 1);
        session.UpdateSource(id, PdfFixtureBuilder.Create(1));
        session.Undo();
        Assert.True(session.CanRedo);

        session.UpdateSource(id, PdfFixtureBuilder.Create(2));

        // A fresh content edit invalidates the redo branch.
        Assert.False(session.CanRedo);
    }

    [Fact]
    public void UpdateSource_WithoutTransaction_AreSeparateUndoSteps()
    {
        var session = new PdfDocumentSession();
        var v0 = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(v0, 1);
        var v1 = PdfFixtureBuilder.Create(1);
        var v2 = PdfFixtureBuilder.Create(2);
        session.UpdateSource(id, v1);
        session.UpdateSource(id, v2);

        session.Undo();
        Assert.Same(v1, session.GetSource(id));
        session.Undo();
        Assert.Same(v0, session.GetSource(id));
    }

    // ── transactions (coalesced undo) ──────────────────────────────────────────

    [Fact]
    public void BeginTransaction_CoalescesUpdatesIntoSingleUndoStep()
    {
        var session = new PdfDocumentSession();
        var a0 = PdfFixtureBuilder.Create(1);
        var b0 = PdfFixtureBuilder.Create(1);
        var idA = session.AddSource(a0, 1);
        var idB = session.AddSource(b0, 1);

        var a1 = PdfFixtureBuilder.Create(2);
        var b1 = PdfFixtureBuilder.Create(2);
        using (session.BeginTransaction())
        {
            session.UpdateSource(idA, a1);
            session.UpdateSource(idB, b1);
        }
        Assert.Same(a1, session.GetSource(idA));
        Assert.Same(b1, session.GetSource(idB));

        // One undo reverts BOTH edits…
        Assert.True(session.Undo());
        Assert.Same(a0, session.GetSource(idA));
        Assert.Same(b0, session.GetSource(idB));

        // …and one redo re-applies BOTH, proving it was a single coalesced step.
        Assert.True(session.Redo());
        Assert.Same(a1, session.GetSource(idA));
        Assert.Same(b1, session.GetSource(idB));
    }

    [Fact]
    public void BeginTransaction_NestedScopes_CoalesceIntoSingleUndoStep()
    {
        var session = new PdfDocumentSession();
        var v0 = PdfFixtureBuilder.Create(1);
        var id = session.AddSource(v0, 1);
        var v1 = PdfFixtureBuilder.Create(2);
        var v2 = PdfFixtureBuilder.Create(3);
        var v3 = PdfFixtureBuilder.Create(4);

        using (session.BeginTransaction())
        {
            session.UpdateSource(id, v1);
            using (session.BeginTransaction()) { session.UpdateSource(id, v2); }
            // The inner dispose must NOT reset the snapshot flag while the outer scope is open.
            session.UpdateSource(id, v3);
        }

        // All three edits across both nesting levels collapse into one undo step.
        Assert.True(session.Undo());
        Assert.Same(v0, session.GetSource(id));
        Assert.True(session.Redo());
        Assert.Same(v3, session.GetSource(id));
    }

    [Fact]
    public void BeginTransaction_WithNoMutations_PushesNothing()
    {
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(1), 1);
        session.Undo(); // drain the AddSource snapshot
        Assert.False(session.CanUndo);

        using (session.BeginTransaction()) { /* no mutations */ }

        Assert.False(session.CanUndo);
    }

    // ── multi-source composition ──────────────────────────────────────────────

    [Fact]
    public void MultipleSources_PagesAreConcatenated()
    {
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(2), 2);
        session.AddSource(PdfFixtureBuilder.Create(3), 3);

        Assert.Equal(5, session.Pages.Count);
        Assert.Equal(2, session.SourceCount);
    }

    [Fact]
    public void Version_ChangesOnEdit_AndUndoReturnsToSavedVersion()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 2);
        var saved = session.Version;

        session.Rotate(0, PageRotation.Clockwise90);
        Assert.NotEqual(saved, session.Version);

        session.Undo();
        Assert.Equal(saved, session.Version);

        session.Redo();
        Assert.NotEqual(saved, session.Version);
    }

    // ── bounded history ────────────────────────────────────────────────────────

    [Fact]
    public void History_KeepsAtMostMaxUndoSteps_DroppingTheOldest()
    {
        var session = new PdfDocumentSession(maxUndoSteps: 3, maxHistoryBytes: long.MaxValue);
        session.AddSource([1], 1);
        var versions = new List<long> { session.Version };
        for (var i = 0; i < 5; i++)
        {
            session.Rotate(0, PageRotation.Clockwise90);
            versions.Add(session.Version);
        }

        // Only the three newest steps survive: undo walks back to the state after the second rotation, then stops.
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Equal(versions[2], session.Version);
        Assert.Equal(PageRotation.UpsideDown, session.Pages[0].Rotation);
        Assert.False(session.CanUndo);
        Assert.False(session.Undo());

        // Redo still reaches the newest state, with its own version.
        Assert.True(session.Redo());
        Assert.True(session.Redo());
        Assert.True(session.Redo());
        Assert.False(session.CanRedo);
        Assert.Equal(versions[5], session.Version);
    }

    [Fact]
    public void History_ByteBudget_DropsTheOldestStepsAndKeepsTheCurrentState()
    {
        // Each version is a distinct 100-byte buffer; the history may keep 250 bytes beyond the current document.
        var session = new PdfDocumentSession(maxUndoSteps: 50, maxHistoryBytes: 250);
        byte[] v0 = new byte[100], v1 = new byte[100], v2 = new byte[100], v3 = new byte[100];
        var id = session.AddSource(v0, 1);
        session.UpdateSource(id, v1);
        var afterV1 = session.Version;
        session.UpdateSource(id, v2);
        session.UpdateSource(id, v3);
        var afterV3 = session.Version;

        // Keeping v0 too would hold 300 bytes: the steps back to v0 and to the empty session are dropped.
        Assert.Same(v3, session.GetSource(id));
        Assert.Equal(afterV3, session.Version);
        Assert.True(session.Undo());
        Assert.Same(v2, session.GetSource(id));
        Assert.True(session.Undo());
        Assert.Same(v1, session.GetSource(id));
        Assert.Equal(afterV1, session.Version);
        Assert.False(session.CanUndo);

        Assert.True(session.Redo());
        Assert.True(session.Redo());
        Assert.Same(v3, session.GetSource(id));
        Assert.Equal(afterV3, session.Version);
        Assert.False(session.CanRedo);
    }

    [Fact]
    public void History_ByteBudget_CountsASharedBufferOnceAndNotTheCurrentDocument()
    {
        // The document alone is bigger than the budget, yet structural steps that share its buffer cost nothing extra.
        var session = new PdfDocumentSession(maxUndoSteps: 50, maxHistoryBytes: 150);
        byte[] v0 = new byte[100], v1 = new byte[400];
        var id = session.AddSource(v0, 1);
        session.UpdateSource(id, v1);
        for (var i = 0; i < 10; i++) session.Rotate(0, PageRotation.Clockwise90);

        Assert.Equal(12, UndoAll(session));
        Assert.Equal(0, session.SourceCount);
    }

    [Fact]
    public void History_ByteBudget_TransactionIsOneStepAndKeepsNoIntermediateBuffers()
    {
        var session = new PdfDocumentSession(maxUndoSteps: 50, maxHistoryBytes: 100);
        var v0 = new byte[100];
        var id = session.AddSource(v0, 1);
        using (session.BeginTransaction())
        {
            session.UpdateSource(id, new byte[100]);
            session.UpdateSource(id, new byte[100]);
            session.UpdateSource(id, new byte[100]);
        }

        // Only v0 is history-only (100 bytes, within budget): both steps stay.
        Assert.True(session.Undo());
        Assert.Same(v0, session.GetSource(id));
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void History_ByteBudget_AlwaysKeepsTheNewestStep()
    {
        // Each replaced buffer alone exceeds the budget: older steps go, but the edit just made stays undoable.
        var session = new PdfDocumentSession(maxUndoSteps: 50, maxHistoryBytes: 50);
        byte[] v0 = new byte[100], v1 = new byte[100], v2 = new byte[100];
        var id = session.AddSource(v0, 1);
        session.UpdateSource(id, v1);
        var afterV1 = session.Version;

        Assert.True(session.Undo());
        Assert.Same(v0, session.GetSource(id));
        Assert.False(session.CanUndo);
        Assert.True(session.Redo());
        Assert.Equal(afterV1, session.Version);

        session.UpdateSource(id, v2);
        Assert.True(session.Undo());
        Assert.Same(v1, session.GetSource(id));
        Assert.Equal(afterV1, session.Version);
        Assert.False(session.CanUndo);
    }

    private static int UndoAll(PdfDocumentSession session)
    {
        var steps = 0;
        while (session.Undo()) steps++;
        return steps;
    }

    [Fact]
    public void UnchangedSingleSource_OnlyWhilePagesAreTheFileAsIs()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var session = new PdfDocumentSession();
        session.AddSource(bytes, 3);
        Assert.Same(bytes, session.UnchangedSingleSource());

        session.Rotate(1, PageRotation.Clockwise90);
        Assert.Null(session.UnchangedSingleSource());
        session.Undo();
        session.Move(0, 2);
        Assert.Null(session.UnchangedSingleSource());
        session.Undo();
        session.RemoveAt(2);
        Assert.Null(session.UnchangedSingleSource());
        session.Undo();
        session.AddSource([4], 1);
        Assert.Null(session.UnchangedSingleSource());
    }

    // ── CopyCurrent (crash-recovery snapshots build a copy off the UI thread) ──

    [Fact]
    public void CopyCurrent_HoldsTheCurrentDocument_AndIsNotChangedByLaterEdits()
    {
        var a = new byte[] { 1 };
        var b = new byte[] { 2 };
        var session = new PdfDocumentSession();
        session.AddSource(a, 3);
        session.AddSource(b, 1);
        session.Rotate(0, PageRotation.Clockwise90);
        session.Move(3, 0);

        var copy = session.CopyCurrent();

        Assert.Equal(session.Version, copy.Version);
        Assert.False(copy.CanUndo);
        Assert.Equal(
            session.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex, p.Rotation)),
            copy.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex, p.Rotation)));
        Assert.Same(a, copy.GetSource(0));
        Assert.Same(b, copy.GetSource(1));

        // The original keeps changing (on the UI thread) while the copy is being built.
        var pagesBefore = copy.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex, p.Rotation)).ToList();
        session.Rotate(1, PageRotation.Clockwise90);
        session.RemoveAt(0);
        session.UpdateSource(0, [9]);
        Assert.Equal(pagesBefore, copy.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex, p.Rotation)));
        Assert.Same(a, copy.GetSource(0));
    }

    [Fact]
    public void CopyCurrent_OfAnUnchangedFile_IsStillThatFileAsIs()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var session = new PdfDocumentSession();
        session.AddSource(bytes, 2);

        Assert.Same(bytes, session.CopyCurrent().UnchangedSingleSource());
    }

    [Fact]
    public async Task CopyCurrent_BuildsTheSameDocument()
    {
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(3), 3);
        session.Rotate(2, PageRotation.Clockwise90);
        session.RemoveAt(0);

        var service = new Hisui.Pdf.Core.Services.PdfPageService();
        var built = await service.BuildFromSessionAsync(session.CopyCurrent());

        Assert.Equal(2, await service.GetPageCountAsync(built));
    }
}
