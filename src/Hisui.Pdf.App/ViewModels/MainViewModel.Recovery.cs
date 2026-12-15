using System.IO;
using Avalonia.Threading;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// Crash recovery. Every few minutes (one timer for the whole app) each tab whose document changed since its last copy
/// writes it to the <see cref="RecoveryStore"/>, built off the UI thread from a copy of the session; the next start
/// offers the copies a crashed, killed or powered-off process left behind. A tab's copy is deleted when it is saved,
/// closed clean or closed with "Don't save". A document that came from a password-protected file is never written:
/// the copy would hold it decrypted.
/// </summary>
public partial class MainViewModel
{
    // ── App-wide (UI thread) ─────────────────────────────────────────────────

    /// <summary>The store, once <see cref="StartRecovery"/> ran (null: recovery is not set up).</summary>
    internal static RecoveryStore? Recovery { get; private set; }

    private static ILogger? RecoveryLog;
    private static DispatcherTimer? RecoveryTimer;
    private static bool RecoveryPassRunning;
    // Store operations run one at a time on the thread pool, in the order the UI thread asked for them: a delete asked
    // for after a write always runs after it.
    private static Task RecoveryIo = Task.CompletedTask;
    private static readonly DateTime? ProcessStartUtc = RecoveryStore.CurrentProcessStartUtc();
    private static readonly string? AppVersion = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3);

    private static bool RecoveryEnabled => RecoveryTimer?.IsEnabled == true;

    /// <summary>Sets up the copies (App, once at startup); <paramref name="minutes"/> 0 = off.</summary>
    internal static void StartRecovery(RecoveryStore store, int minutes, ILogger log)
    {
        Recovery = store;
        RecoveryLog = log;
        SetRecoveryInterval(minutes);
    }

    /// <summary>Minutes between copies (Preferences), 0 = off. Turning it off also deletes this process's copies.</summary>
    internal static void SetRecoveryInterval(int minutes)
    {
        if (Recovery is null) return;
        minutes = Math.Clamp(minutes, 0, 60);
        if (minutes == 0)
        {
            RecoveryTimer?.Stop();
            foreach (var vm in LiveTabs()) vm.DeleteRecoveryEntry();
            return;
        }
        if (RecoveryTimer is null)
        {
            RecoveryTimer = new DispatcherTimer(DispatcherPriority.Background);
            RecoveryTimer.Tick += OnRecoveryTick;
        }
        RecoveryTimer.Interval = TimeSpan.FromMinutes(minutes);
        RecoveryTimer.Start();
    }

    /// <summary>On exit: stops the copies and waits (bounded) for the queued store operations, so the deletes of the
    /// tabs just closed reach the disk before the process ends.</summary>
    internal static void FlushRecovery(TimeSpan timeout)
    {
        RecoveryTimer?.Stop();
        try { RecoveryIo.Wait(timeout); }
        catch (Exception ex) { RecoveryLog?.LogWarning(ex, "Waiting for the recovery copies failed"); }
    }

    /// <summary>Deletes a recovered copy the user chose not to restore.</summary>
    internal static void DiscardRecovered(string id)
    {
        if (Recovery is { } store) _ = QueueRecoveryIo(() => store.Delete(id), false);
    }

    private static Task<T> QueueRecoveryIo<T>(Func<T> work, T failed)
    {
        var next = RecoveryIo.ContinueWith(_ =>
        {
            try { return work(); }
            catch (Exception ex)
            {
                RecoveryLog?.LogWarning(ex, "A recovery store operation failed");
                return failed;
            }
        }, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
        RecoveryIo = next;
        return next;
    }

    private static async void OnRecoveryTick(object? sender, EventArgs e)
    {
        if (RecoveryPassRunning) return; // the previous pass is still building: skip this one, don't queue it
        RecoveryPassRunning = true;
        try
        {
            foreach (var vm in LiveTabs()) await vm.SnapshotForRecoveryAsync(); // one build at a time
        }
        catch (Exception ex) { RecoveryLog?.LogWarning(ex, "A recovery pass failed"); }
        finally { RecoveryPassRunning = false; }
    }

    private static List<MainViewModel> LiveTabs() =>
        Live.Select(w => w.TryGetTarget(out var vm) ? vm : null).OfType<MainViewModel>().Where(vm => !vm._closed).ToList();

    // ── Per tab ──────────────────────────────────────────────────────────────

    /// <summary>Documents bigger than this get no recovery copy: writing it every few minutes would cost too much.</summary>
    private const long MaxRecoveryBytes = 200L * 1024 * 1024;

    private string? _recoveryId;                  // this tab's entry (null: none on disk)
    private PdfDocumentSession? _recoverySession; // session and version the entry holds
    private long _recoveryVersion;
    private CancellationTokenSource? _recoveryCts;
    private int _recoveryGeneration;              // bumped by each delete: a copy started before it is not written
    private PdfDocumentSession? _tooLargeLogged;  // session already logged as too large for a copy
    private string? _recoveredTitle;              // name of a restored document (its file name, or the untitled name)
    private string? _restoredFrom;                // original path of a restored document, even while Save won't use it
    private FileStamp? _originalStamp;            // _currentPath ?? _restoredFrom as this tab last read or wrote it
    private string? _restoreNote;                 // why Save of a restored document asks for a name
    private (PdfDocumentSession Session, long Version)? _discarded;

    private string DocumentName => _currentPath is { } path ? Path.GetFileName(path) : _recoveredTitle ?? _loc["Recovery.Untitled"];

    /// <summary>Name Save As suggests: the file's, a restored document's, or a default.</summary>
    private string SaveAsName => _currentPath is { } path ? Path.GetFileName(path)
        : _recoveredTitle is { } title ? (title.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? title : title + ".pdf")
        : "documento.pdf";

    /// <summary>Writes this tab's document to the store when it changed since its last copy. Skipped (not queued) while
    /// the tab is busy, when copies are off and for documents over <see cref="MaxRecoveryBytes"/>; deletes the copy when
    /// there is nothing unsaved or the document came from an encrypted file. Failures are logged, never shown.</summary>
    private async Task SnapshotForRecoveryAsync()
    {
        if (Recovery is not { } store || !RecoveryEnabled || _closed || IsBusy || _session is not { } session) return;
        // Field text still being typed is not in the session yet; it goes into the copy after the next edit.
        if (_openedFromEncrypted || session.Version == _savedVersion)
        {
            DeleteRecoveryEntry();
            return;
        }
        if (ReferenceEquals(_recoverySession, session) && _recoveryVersion == session.Version) return; // copy is current
        // Estimated before building (the sources the pages use), checked again on the result.
        var estimate = session.Pages.Select(p => p.SourceDocumentId).Distinct().Sum(id => (long)session.GetSource(id).Length);
        if (estimate > MaxRecoveryBytes)
        {
            SkipTooLarge(session, estimate);
            return;
        }

        var copy = session.CopyCurrent(); // built off this thread while edits go on here
        var version = session.Version;
        var generation = _recoveryGeneration;
        var id = _recoveryId ??= RecoveryStore.NewId();
        var info = new RecoveryInfo(_currentPath ?? _restoredFrom, DocumentName, Environment.ProcessId, ProcessStartUtc, AppVersion,
            _originalStamp, MostRestrictiveSourceZone()); // the zone the copy's content had: a restore is marked at once
        _recoveryCts?.Cancel();
        var cts = _recoveryCts = new CancellationTokenSource();
        try
        {
            // A page kept whole with content of a deleted page: the copy holds it as a save would, and a restore must
            // say so on its outputs as the save would have.
            var leftOut = new LeftOutContentReport();
            var bytes = await _pageService.BuildFromSessionAsync(copy, cts.Token, leftOut);
            info = info with { MayHoldLeftOutContent = leftOut.MayHoldLeftOutContent };
            // Closed, saved or replaced meanwhile (those cancel), copies turned off, or encrypted content merged in.
            if (cts.IsCancellationRequested || !RecoveryEnabled || _openedFromEncrypted) return;
            if (bytes.Length > MaxRecoveryBytes)
            {
                SkipTooLarge(session, bytes.Length);
                return;
            }
            var written = await QueueRecoveryIo(
                () => Volatile.Read(ref _recoveryGeneration) == generation && store.Write(id, bytes, info), false);
            if (written && generation == _recoveryGeneration && ReferenceEquals(_session, session))
            {
                _recoverySession = session;
                _recoveryVersion = version;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Building the recovery copy of {Name} failed", DocumentName);
        }
        finally
        {
            if (ReferenceEquals(_recoveryCts, cts)) _recoveryCts = null;
        }
    }

    /// <summary>No copy for a document this big; logged once per document. A copy written while it was smaller stays
    /// (older work is better than none; it shows when it was made, and goes on save or discard like any other).</summary>
    private void SkipTooLarge(PdfDocumentSession session, long bytes)
    {
        if (ReferenceEquals(_tooLargeLogged, session)) return;
        _tooLargeLogged = session;
        _log.LogInformation("No recovery copy of {Name}: {Size} MB is over the {Limit} MB limit",
            DocumentName, bytes / (1024 * 1024), MaxRecoveryBytes / (1024 * 1024));
    }

    /// <summary>Stops a copy in progress and deletes this tab's entry (saved, discarded, or no longer this document).</summary>
    private void DeleteRecoveryEntry()
    {
        _recoveryCts?.Cancel();
        _recoverySession = null;
        if (_recoveryId is not { } id || Recovery is not { } store) return;
        _recoveryId = null;
        Interlocked.Increment(ref _recoveryGeneration);
        _ = QueueRecoveryIo(() => store.Delete(id), false);
    }

    /// <summary>The tab now shows another document: its entry and what was known about a restored one no longer apply.</summary>
    private void ForgetRecoveryEntry()
    {
        DeleteRecoveryEntry();
        _recoveredTitle = null;
        _restoredFrom = null;
        _originalStamp = null; // set again by whoever names the new document's file (open, restore)
        _restoreNote = null;
    }

    /// <summary>The user chose "Don't save" for the changes as they are now; the copy goes when the tab closes.</summary>
    internal void MarkChangesDiscarded()
    {
        if (_session is { } session) _discarded = (session, session.Version);
    }

    /// <summary>Tab closing: the copy stays only when unsaved changes leave without anyone choosing to drop them (the
    /// window closed without asking, e.g. the Windows session ending); that is the copy to offer at the next start.</summary>
    private void CloseRecovery()
    {
        _recoveryCts?.Cancel();
        var discarded = _discarded is { } d && ReferenceEquals(d.Session, _session) && d.Version == _session?.Version;
        if (!HasUnsavedChanges || discarded) DeleteRecoveryEntry();
    }

    /// <summary>
    /// Opens a recovered copy in this (empty) tab as an unsaved document, keeping the entry as its own copy until it is
    /// saved or discarded. Save goes back to the original file only once <see cref="VerifyOriginal"/> found it as the
    /// tab that made the copy last read or wrote it (the stamp the copy carries) and not encrypted; until then, and
    /// otherwise, Save asks for a name (Save As).
    /// </summary>
    internal async Task RestoreRecoveredAsync(RecoveryEntry entry)
    {
        if (Recovery is not { } store || IsBusy) return;
        await RunBusyAsync(_loc["Status.Restoring"], async ct =>
        {
            var bytes = await QueueRecoveryIo(() => store.ReadPdf(entry.Id), null);
            if (bytes is null)
            {
                StatusMessage = _loc["Recovery.ReadFailed"];
                return;
            }
            var original = entry.Info.OriginalPath;
            await ShowNewDocumentAsync(bytes, () =>
            {
                // All of it with the swap, before VerifyOriginal starts: its result may arrive during the page-size load
                // and must find this state; and a restore cancelled from here on still leaves an unsaved document that
                // owns its entry and does not write over the original unchecked.
                SetOpenedFromEncrypted(false); // never written for an encrypted original
                _savedVersion = long.MinValue; // none of it is on disk: unsaved whatever is undone
                _currentPath = null; // set by VerifyOriginal once the original may be overwritten
                _restoredFrom = original;
                _originalStamp = entry.Info.OriginalStamp; // carried as it is: never the copy's time
                _recoveredTitle = entry.Info.Title;
                // The copy may hold content of pages deleted before it was made: every output of it says so.
                if (entry.Info.MayHoldLeftOutContent) _session!.NoteMayHoldContentOfPagesLeftOut(_firstSourceId);
                Title = $"Hisui PDF — {_loc.Format("Recovery.TitleSuffix", DocumentName)}";
                if (RecoveryEnabled)
                {
                    _recoveryId = entry.Id; // the entry already holds this content: the next pass leaves it until an edit
                    _recoverySession = _session;
                    _recoveryVersion = _session!.Version;
                }
                else
                {
                    DiscardRecovered(entry.Id); // copies are off: keep none
                }
                VerifyOriginal(original, entry.Info.OriginalStamp);
            }, ct, entry.Info.Zone is { } zone ? new SourceZone(zone) : null); // the copy's zone; none recorded: unknown
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SelectedPage = Pages.FirstOrDefault();
            await RenderThumbnailsAsync(ct);
            StatusMessage = _restoreNote ?? _loc.Format("Status.Restored", DocumentName);
        });
    }

    /// <summary>
    /// Off the UI thread (a dedicated thread: an unreachable share blocks for the SMB timeout), reads the original file of
    /// a restored document. If it is still there, still has <paramref name="baseline"/> (the stamp the tab that made the
    /// copy found when it last read or wrote it: see <see cref="RecoveryStore.CheckOriginal"/>) and is not encrypted, Save
    /// may write back to it: the path becomes the document's. Otherwise the status line says why Save asks for a name, so
    /// a changed original is never overwritten silently and an encrypted one never replaced by an unencrypted copy; and
    /// the tab stops naming the file in its later copies, so a restore of those can't take it for unchanged either. Its
    /// signatures are checked too, so saving over it (or choosing it in Save As) asks before losing them; a save waits
    /// for this (bounded), as for a file just opened. The original's Mark of the Web, read in the same trip while the
    /// file is there, joins the zone the copy recorded (the restored content's first source; the most restrictive of the
    /// two counts), so its attachments and the files made from it stay marked; when the file is gone or can't be read,
    /// its zone is not read (no second wait on an unreachable share) and the copy's zone stays as it is.
    /// </summary>
    private void VerifyOriginal(string? path, FileStamp? baseline)
    {
        if (path is null || _closed) return;
        var session = _session;
        var sourceId = _firstSourceId;
        _signatureCheckTask = VerifyAsync();

        async Task VerifyAsync()
        {
            var (check, zone) = await Task.Factory.StartNew(() =>
                {
                    var found = RecoveryStore.CheckOriginal(path, baseline);
                    return (found, found.State is OriginalState.Missing or OriginalState.Unreadable ? null : ReadZone(path));
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var encrypted = false;
            if (check.Bytes is { } read)
            {
                try { encrypted = await _security.IsEncryptedAsync(read); }
                catch (Exception ex) { check = new OriginalCheck(OriginalState.Unreadable, null, ex); }
            }
            if (check.State == OriginalState.Unreadable)
                _log.LogWarning(check.Error, "Reading {Path}, the original of a recovered document, failed", path);
            var problem = check.State switch
            {
                OriginalState.Unchanged => encrypted ? "Recovery.OriginalEncrypted" : null,
                OriginalState.Unknown => "Recovery.OriginalUnverified",
                OriginalState.Changed => "Recovery.OriginalNewer",
                OriginalState.Missing => "Recovery.OriginalMissing",
                _ => "Recovery.OriginalUnreadable",
            };
            if (_closed || !ReferenceEquals(_session, session)) return; // another document meanwhile
            // Merged, never lowered. Gated on the zone read with the file, not on check.State: a failed encryption check
            // above turns that into Unreadable after the zone was already read.
            if (zone is not null)
                _sourceZones[sourceId] = _sourceZones.TryGetValue(sourceId, out var recorded) ? ZoneIdentifier.MostRestrictive([recorded, zone]) : zone;

            // Neither branch if the user already saved it somewhere (Save As) meanwhile: that file is the document's now.
            if (problem is null)
            {
                if (_currentPath is null && _savedVersion == long.MinValue)
                {
                    _currentPath = path; // _originalStamp is already this file's
                    OnPropertyChanged(nameof(Title)); // the tab tooltip shows the path now
                }
            }
            else
            {
                if (_currentPath is null)
                {
                    _restoredFrom = null; // the title stays; the file and its stamp go out of the next copies
                    _originalStamp = null;
                }
                _restoreNote = _loc.Format(problem, Path.GetFileName(path));
                if (!IsBusy) StatusMessage = _restoreNote; // else the restore shows it when it ends
            }
            // A newer check (a save) started meanwhile: its result is the one that counts. An encrypted file can't be read.
            if (check.Bytes is { } bytes && !encrypted && _signatureCts is null)
                await CheckSignaturesAsync(bytes, decrypted: false);
        }
    }
}
