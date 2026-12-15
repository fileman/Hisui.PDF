using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What the Security view shows: the file the document was opened from and its encryption and permission
/// state as on disk (null when the document was not opened from a file: made in the app, or restored), and whether the
/// working copy is a decrypted one. <paramref name="FileChanged"/>: the document's file (<paramref name="FileName"/>)
/// is no longer the file as opened (saved under another name, or written since), so its state is not described
/// (<paramref name="Info"/> null). <paramref name="RestrictionsRemoved"/>: a file with permissions only that the working
/// copy is a decrypted copy of (PDFsharp would not read it decrypted), so even an unchanged save has no restrictions.</summary>
public sealed record SecuritySummary(string? FileName, PdfSecurityInfo? Info, bool WorkingCopyDecrypted, bool FileChanged = false,
    bool RestrictionsRemoved = false);

/// <summary>
/// Document security: protect with separate open and permissions passwords (AES-256), the read-only Security view, and
/// "remove hidden information". Like Compress and the earlier Protect, protect and sanitize write a new file the user
/// names, through the shared writer (WriteOutputAsync, with the Mark of the Web taken on the UI thread), and leave the
/// open document as it is; over the open file itself, they ask first when that loses signatures. Passwords live only in
/// the options handed from the dialog to the encryption, never in settings, recovery copies or the log.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: asks for passwords and permissions (null when cancelled).</summary>
    public Func<Task<PdfEncryptionOptions?>>? PromptProtectAsync { get; set; }

    /// <summary>Set by the view: shows the Security view.</summary>
    public Func<SecuritySummary, Task>? ShowSecurityAsync { get; set; }

    /// <summary>Set by the view: lists what an inspection found and asks what to remove (null when cancelled). The flag:
    /// the document was opened from an encrypted file (the output is not encrypted).</summary>
    public Func<HiddenInfoReport, bool, Task<SanitizeOptions?>>? PromptSanitizeAsync { get; set; }

    /// <summary>Set by the view: shows what a removal did and what the output, inspected again, still has.</summary>
    public Func<SanitizeResult, Task>? ShowSanitizeResultAsync { get; set; }

    /// <summary>The file this tab opened, as read: its path, its stamp, and its encryption and permission state; whether
    /// the document is a decrypted copy of a file with permissions only.</summary>
    private sealed record OpenedFileSecurity(string Path, FileStamp Stamp, PdfSecurityInfo Info, bool RestrictionsRemoved);

    /// <summary>The file this tab opened and its security as read; null when it was not opened from a file. Set with the
    /// document swap.</summary>
    private OpenedFileSecurity? _openedSecurity;

    // ── Protect ───────────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ProtectAsync()
    {
        if (!HasDocument || PromptProtectAsync is null) return;
        var options = await PromptProtectAsync();
        if (options is null || options.Validate() != PdfEncryptionProblem.None) return; // the dialog validates already

        var path = await _dialogs.SavePdfAsync("documento-protetto.pdf");
        if (path is null) return;
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        await RunBusyAsync(_loc["Status.Protecting"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            var encrypted = await _security.EncryptAsync(current, options, ct);
            await WriteOutputAsync(path, zone, OutputPassword.None, OutputKind.PdfAsChosen, encrypted, ct); // the passwords just chosen
            NoteSignatureLoss(lossAccepted);
            StatusMessage = LeftOutNotice(_loc.Format("Status.Protected", Path.GetFileName(path)), leftOut);
        });
    }

    // ── Security view ─────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ShowSecurityPropertiesAsync()
    {
        if (!HasDocument || ShowSecurityAsync is null) return;
        if (_openedSecurity is not { } opened)
        {
            await ShowSecurityAsync(new SecuritySummary(null, null, _openedFromEncrypted));
            return;
        }
        // Described only while the document's file is still the file as opened: a save (Save As another name, or any
        // write over it: Save, Protect, Remove password, Remove hidden information) or another program changes what is
        // on disk, and the state read at open would then describe a file that is no longer there.
        var unchanged = SamePath(_currentPath, opened.Path) && await Task.Run(() => FileStamp.TryOf(opened.Path)) == opened.Stamp;
        if (!ReferenceEquals(_openedSecurity, opened)) return; // another document came in meanwhile
        await ShowSecurityAsync(unchanged
            ? new SecuritySummary(Path.GetFileName(opened.Path), opened.Info, _openedFromEncrypted, RestrictionsRemoved: opened.RestrictionsRemoved)
            : new SecuritySummary(DocumentName, null, _openedFromEncrypted, FileChanged: true));
    }

    // ── Remove hidden information ─────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task RemoveHiddenInformationAsync()
    {
        if (!HasDocument || PromptSanitizeAsync is null || _session is not { } session) return;

        var version = 0L;
        byte[]? built = null;
        HiddenInfoReport? report = null;
        var builtLeftOut = new LeftOutContentReport(); // deleted pages
        await RunBusyAsync(_loc["Status.Inspecting"], async ct =>
        {
            version = session.Version; // here: RunBusyAsync has committed a pending field edit by now
            built = await _pageService.BuildFromSessionAsync(session, ct, builtLeftOut);
            report = await _sanitizer.InspectAsync(built, ct);
        });
        if (report is null || built is null) return; // cancelled or failed: the status line says so
        if (report.IsEncrypted || report.InfoDamaged)
        {
            StatusMessage = _loc[report.IsEncrypted ? "Sanitize.Encrypted" : "Sanitize.Damaged"];
            return;
        }

        var options = await PromptSanitizeAsync(report, _openedFromEncrypted);
        if (options is null) return;
        var path = await _dialogs.SavePdfAsync(Path.GetFileNameWithoutExtension(SaveAsName) + "-sanitized.pdf");
        if (path is null) return;
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        SanitizeResult? result = null;
        await RunBusyAsync(_loc["Status.Sanitizing"], async ct =>
        {
            // The document inspected, rebuilt if it changed meanwhile (SanitizeAsync inspects what it is given again).
            var leftOut = builtLeftOut;
            var input = session.Version == version ? built : await _pageService.BuildFromSessionAsync(session, ct, leftOut = new LeftOutContentReport());
            SanitizeResult sanitized;
            try { sanitized = await _sanitizer.SanitizeAsync(input, options, ct); }
            catch (SanitizeRefusedException ex)
            {
                StatusMessage = RefusalText(ex.Reason); // nothing written
                return;
            }
            // Not encrypted (as before): the user is told.
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.PdfUnencrypted, sanitized.Pdf, ct);
            NoteSignatureLoss(lossAccepted);
            result = sanitized; // only once written
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.Sanitized", Path.GetFileName(path)), outcome), leftOut);
        });
        if (result is not null && ShowSanitizeResultAsync is not null) await ShowSanitizeResultAsync(result);
    }

    /// <summary>Why a document can't be sanitized, in the user's language (the exception's own message is English).</summary>
    private string RefusalText(SanitizeRefusal reason) => reason switch
    {
        SanitizeRefusal.Encrypted => _loc["Sanitize.Encrypted"],
        SanitizeRefusal.InfoDamaged => _loc["Sanitize.Damaged"],
        SanitizeRefusal.FormsNotFlattenable => _loc.Format("Sanitize.FlattenFailed", _loc["Sanitize.FormsRemove"]),
        _ => _loc["Sanitize.StructureDamaged"],
    };

    private void RaiseSecurityCanExecute()
    {
        ProtectCommand.NotifyCanExecuteChanged();
        ShowSecurityPropertiesCommand.NotifyCanExecuteChanged();
        RemoveHiddenInformationCommand.NotifyCanExecuteChanged();
    }
}
