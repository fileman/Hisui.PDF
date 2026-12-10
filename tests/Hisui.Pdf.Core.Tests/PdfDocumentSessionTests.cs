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
    public void AddSource_FirstSourceIsTheOpenedDocument_NothingToUndo()
    {
        // Regression: the open (and a restore, and a document made in the app) used to leave one undo step that
        // emptied the document.
        var session = new PdfDocumentSession();
        var bytes = PdfFixtureBuilder.Create(2);

        var id = session.AddSource(bytes, 2);

        Assert.False(session.CanUndo);
        Assert.False(session.Undo());
        Assert.Equal(2, session.Pages.Count);
        Assert.Same(bytes, session.GetSource(id));

        // The first edit is the first undo step, and undoing it stops at the opened document.
        session.Rotate(0, PageRotation.Clockwise90);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Equal(2, session.Pages.Count);
        Assert.Same(bytes, session.UnchangedSingleSource());
    }

    [Fact]
    public void AddSource_IntoAnOpenDocument_IsOneUndoStep()
    {
        // A merge (a file added to the open document) stays undoable.
        var session = new PdfDocumentSession();
        var opened = PdfFixtureBuilder.Create(2);
        session.AddSource(opened, 2);
        var version = session.Version;

        var added = session.AddSource(PdfFixtureBuilder.Create(1), 1);

        Assert.Equal(3, session.Pages.Count);
        Assert.True(session.CanUndo);
        Assert.True(session.Undo());
        Assert.Equal(2, session.Pages.Count);
        Assert.Equal(version, session.Version);
        Assert.DoesNotContain(added, session.SourceIds);
        Assert.False(session.CanUndo);
        Assert.True(session.Redo());
        Assert.Equal(3, session.Pages.Count);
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
        session.AddSource(PdfFixtureBuilder.Create(1), 1); // the opened document: no step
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

        // Keeping v0 too would hold 300 bytes: the step back to v0 is dropped.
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

        Assert.Equal(11, UndoAll(session)); // the update and the ten rotations; the opened document is no step
        Assert.Same(v0, session.GetSource(id));
    }

    [Fact]
    public void History_ByteBudget_TransactionIsOneStepAndKeepsNoIntermediateBuffers()
    {
        var session = new PdfDocumentSession(maxUndoSteps: 50, maxHistoryBytes: 100);
        var v0 = new byte[100];
        var id = session.AddSource(v0, 1);
        session.Rotate(0, PageRotation.Clockwise90); // a step that holds v0 too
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
        Assert.Equal(PageRotation.None, session.Pages[0].Rotation);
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
    public void CopyCurrent_CarriesCropsAndLabels()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource([1], 3);
        session.SetInitialPageLabels(id, [new PageLabelRange(0, PageLabelStyle.RomanLower)]);
        session.SetCrops([(1, new PageBox(10, 10, 100, 100))]);
        session.SetPageLabels([new PageLabelRange(0, PageLabelStyle.LettersUpper)]);

        var copy = session.CopyCurrent();

        Assert.Equal(new PageBox(10, 10, 100, 100), copy.Pages[1].Crop);
        Assert.Equal(session.PageLabels, copy.PageLabels);
        Assert.Equal("B", copy.PageLabel(1));
        // The copy knows what the file arrived with: undoing the label edit in the original is still "as opened" there.
        Assert.False(copy.PageLabelsUnchangedFor(id));
        session.SetCrops([(1, null)]);
        Assert.NotNull(copy.Pages[1].Crop);
    }

    // ── page tools: insert / replace / duplicate / move / crop / labels ──────────

    private static (int Source, int Page)[] Refs(PdfDocumentSession s) =>
        [.. s.Pages.Select(p => (p.SourceDocumentId, p.SourcePageIndex))];

    [Fact]
    public void InsertSource_InsertsItsPagesAtTheIndex_AsOneUndoStep()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 3);
        var before = session.Version;

        var id = session.InsertSource([2], 2, 1);

        Assert.Equal([(0, 0), (id, 0), (id, 1), (0, 1), (0, 2)], Refs(session));
        Assert.NotEqual(before, session.Version);
        Assert.True(session.Undo());
        Assert.Equal([(0, 0), (0, 1), (0, 2)], Refs(session));
        Assert.Equal(before, session.Version);
        Assert.True(session.Redo());
        Assert.Equal(5, session.Pages.Count);
    }

    [Fact]
    public void InsertSource_ChosenPages_AtTheEnd_AndInvalidInputRecordsNothing()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 2); // the opened document: no history
        var id = session.InsertSource([2], 5, 2, [4, 0]);
        Assert.Equal([(0, 0), (0, 1), (id, 4), (id, 0)], Refs(session));

        var version = session.Version;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.InsertSource([3], 2, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.InsertSource([3], 2, 0, [2]));
        Assert.Equal(version, session.Version);
        Assert.True(session.Undo()); // the valid insert
        Assert.Equal(2, session.Pages.Count);
    }

    [Fact]
    public void SourceIds_StayValidAfterAnUndoneSourceAndANewOne()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 1);
        session.InsertSource([2], 1, 0);
        session.Undo();
        var id = session.InsertSource([3], 1, 0);

        Assert.Equal(2, id); // ids are never reused, so they are no longer 0..SourceCount-1
        Assert.Equal([0, 2], session.SourceIds.Order());
        Assert.All(session.SourceIds, i => Assert.NotNull(session.GetSource(i)));
    }

    [Fact]
    public void ReplacePages_RemovesTheRangeAndInsertsTheNewPages_AsOneUndoStep()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 5);

        var id = session.ReplacePages(1, 3, [2], 2);

        Assert.Equal([(0, 0), (id, 0), (id, 1), (0, 4)], Refs(session));
        Assert.True(session.Undo());
        Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 3), (0, 4)], Refs(session));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.ReplacePages(3, 3, [2], 1));
    }

    [Fact]
    public void Duplicate_InsertsIndependentCopiesFromTheirOwnSource_AfterTheLastSelectedPage_WithTheCrop()
    {
        var session = new PdfDocumentSession();
        var original = new byte[] { 1 };
        session.AddSource(original, 4);
        session.Rotate(0, PageRotation.Clockwise90);
        session.SetCrops([(2, new PageBox(1, 2, 3, 4))]);
        var copy = new byte[] { 2 }; // pages 0 and 2 as shown (rotation applied), uncropped

        var copies = session.Duplicate([2, 0], copy, 2);

        Assert.Equal([3, 4], copies);
        var id = session.Pages[3].SourceDocumentId;
        Assert.NotEqual(0, id);
        Assert.Same(copy, session.GetSource(id));
        Assert.Equal([(0, 0), (0, 1), (0, 2), (id, 0), (id, 1), (0, 3)], Refs(session));
        Assert.Equal(PageRotation.None, session.Pages[3].Rotation); // already in the copy
        Assert.Null(session.Pages[3].Crop);
        Assert.Equal(new PageBox(1, 2, 3, 4), session.Pages[4].Crop);
        // An edit of the original's source leaves the copies alone.
        session.UpdateSource(0, [9]);
        Assert.Same(copy, session.GetSource(id));

        session.Undo();
        Assert.True(session.Undo());
        Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 3)], Refs(session));
        Assert.Same(original, session.GetSource(0));
    }

    [Fact]
    public void Duplicate_RejectsACopyOfTheWrongSize_AndRecordsNothing()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 3);
        var version = session.Version;

        Assert.Throws<ArgumentException>(() => session.Duplicate([0, 1], [2], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Duplicate([3], [2], 1));
        Assert.Empty(session.Duplicate([], [2], 0));

        Assert.Equal(version, session.Version);
        Assert.Equal(3, session.Pages.Count);
    }

    [Fact]
    public void InsertSource_RejectsASourcePageListedTwice()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 2);

        Assert.Throws<ArgumentException>(() => session.InsertSource([2], 3, 0, [1, 1]));
        Assert.Throws<ArgumentException>(() => session.ReplacePages(0, 1, [2], 3, [0, 2, 0]));
        Assert.Equal(2, session.Pages.Count);
    }

    [Fact]
    public void UnchangedSingleSource_IgnoringCrops_IsTheFileWhenOnlyCropsChanged()
    {
        var session = new PdfDocumentSession();
        var bytes = new byte[] { 1 };
        session.AddSource(bytes, 2);
        session.SetCrops([(1, new PageBox(0, 0, 50, 50))]);

        Assert.Null(session.UnchangedSingleSource());
        Assert.Same(bytes, session.UnchangedSingleSource(ignoreCrops: true));
        session.Rotate(0, PageRotation.Clockwise90);
        Assert.Null(session.UnchangedSingleSource(ignoreCrops: true));
    }

    [Fact]
    public void MovePages_MovesTheSelectionAsOneBlock_AndANoOpRecordsNoStep()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 6);

        var (order, moved) = session.MovePages([4, 1], 0);

        Assert.Equal([0, 1], moved);
        Assert.Equal([1, 4, 0, 2, 3, 5], order);
        Assert.Equal([1, 4, 0, 2, 3, 5], session.Pages.Select(p => p.SourcePageIndex));
        var version = session.Version;
        Assert.Equal([0, 1], session.MovePages([0, 1], 2).Moved); // dropped where it already is
        Assert.Equal(version, session.Version);
        Assert.True(session.Undo());
        Assert.Equal([0, 1, 2, 3, 4, 5], session.Pages.Select(p => p.SourcePageIndex));
    }

    [Fact]
    public void ShiftPages_MovesEachSelectedPageOnePlace()
    {
        var session = new PdfDocumentSession();
        session.AddSource([1], 5);

        Assert.Equal([0, 2], session.ShiftPages([0, 3], -1).Moved);
        Assert.Equal([0, 1, 3, 2, 4], session.Pages.Select(p => p.SourcePageIndex));
        Assert.Equal([1, 4], session.ShiftPages([0, 4], +1).Moved);
        Assert.Equal([1, 0, 3, 2, 4], session.Pages.Select(p => p.SourcePageIndex));
    }

    [Fact]
    public void SetCrops_IsOneUndoStep_AndRemovingTheCropRestoresTheOwnBox()
    {
        var session = new PdfDocumentSession();
        var bytes = new byte[] { 1 };
        session.AddSource(bytes, 3);
        var crop = new PageBox(10, 20, 300, 400);

        session.SetCrops([(0, crop), (2, crop)]);
        Assert.Equal([crop, null, crop], session.Pages.Select(p => p.Crop));
        Assert.Null(session.UnchangedSingleSource());

        var version = session.Version;
        session.SetCrops([(0, crop)]); // nothing changes: no step
        Assert.Equal(version, session.Version);

        session.SetCrops([(0, null), (2, null)]);
        Assert.All(session.Pages, p => Assert.Null(p.Crop));
        Assert.Same(bytes, session.UnchangedSingleSource());
        session.Undo();
        Assert.Equal(crop, session.Pages[2].Crop);
        session.Undo();
        Assert.All(session.Pages, p => Assert.Null(p.Crop));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetCrops([(3, crop)]));
    }

    [Fact]
    public void PageLabels_InitialLabelsAreNoEdit_SetPageLabelsIsUndoable()
    {
        var bytes = new byte[] { 1 };
        var session = new PdfDocumentSession();
        var id = session.AddSource(bytes, 6);
        var version = session.Version;

        session.SetInitialPageLabels(id, [new PageLabelRange(0, PageLabelStyle.RomanLower), new PageLabelRange(2, PageLabelStyle.Decimal)]);

        Assert.Equal(version, session.Version);
        Assert.Equal(["i", "ii", "1", "2", "3", "4"], Enumerable.Range(0, 6).Select(session.PageLabel));
        Assert.Same(bytes, session.UnchangedSingleSource()); // the file's own labels: still the file as is

        session.SetPageLabels([new PageLabelRange(0, PageLabelStyle.Decimal, "A-")]);
        Assert.Equal("A-3", session.PageLabel(2));
        Assert.Null(session.UnchangedSingleSource());

        session.Undo();
        Assert.Equal("1", session.PageLabel(2));
        Assert.Same(bytes, session.UnchangedSingleSource());
        session.Redo();
        Assert.Equal("A-3", session.PageLabel(2));
    }

    [Fact]
    public void PageLabels_FollowDeletesInsertsAndDuplicates_ButNotMoves()
    {
        var session = new PdfDocumentSession();
        var id = session.AddSource([1], 6);
        // i ii | 1 2 3 4
        session.SetInitialPageLabels(id, [new PageLabelRange(0, PageLabelStyle.RomanLower), new PageLabelRange(2, PageLabelStyle.Decimal)]);
        string Labels() => string.Join(" ", Enumerable.Range(0, session.Pages.Count).Select(session.PageLabel));

        session.MovePages([5], 0);
        Assert.Equal("i ii 1 2 3 4", Labels()); // labels belong to positions
        session.Undo();

        session.RemoveAt(1);
        Assert.Equal("i 1 2 3 4", Labels()); // the body still starts on the same page
        session.Undo();

        session.RemoveAt(2);
        Assert.Equal("i ii 1 2 3", Labels()); // the body's first page gone: it starts on the next one
        session.Undo();

        session.InsertSource([2], 1, 2); // a blank after the front matter joins it
        Assert.Equal("i ii iii 1 2 3 4", Labels());
        session.Undo();

        session.Duplicate([0], [3], 1);
        Assert.Equal("i ii iii 1 2 3 4", Labels());
        session.Undo();

        session.InsertSource([2], 2, 0); // at the very start: the first range numbers them
        Assert.Equal("i ii iii iv 1 2 3 4", Labels());
        session.Undo();

        session.ReplacePages(2, 1, [2], 2); // the new pages take the positions' labels
        Assert.Equal("i ii 1 2 3 4 5", Labels());
        session.Undo();

        session.RemoveAt(0, 1, 2, 3, 4, 5);
        Assert.Empty(session.PageLabels);
        session.Undo();
        Assert.Equal("i ii 1 2 3 4", Labels());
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
