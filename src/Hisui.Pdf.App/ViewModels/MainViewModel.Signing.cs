using System.ComponentModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Certificate (PAdES) signing and signature verification.</summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: certificate, reason, time-stamp… for a signature (null = cancelled). The bool asks for an invisible signature.</summary>
    public Func<bool, Task<SignRequest?>>? PromptSignatureAsync { get; set; }

    /// <summary>Digital signature tool: the dragged area becomes the visible signature; then sign, save, reopen.</summary>
    private async Task SignAreaAsync(PdfRect area) => await SignCoreAsync(area);

    /// <summary>Signs an empty signature field of the document, or invisibly when there is none (or the user picks that).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task SignInvisibleAsync() => SignCoreAsync(null, chooseField: true);

    /// <summary>Certificate signature into a given empty signature field (from its "Sign here" box).</summary>
    private Task SignIntoFieldAsync(string fieldName) => SignCoreAsync(null, fieldName: fieldName);

    private async Task SignCoreAsync(PdfRect? area, bool chooseField = false, string? fieldName = null)
    {
        if (_session is null || SelectedPage is null || PromptSignatureAsync is null) return;
        await FlushFieldEditAsync();
        var pageIndex = Pages.IndexOf(SelectedPage);
        // The signature is appended to the file as opened, so the signatures already in it stay valid; edits made
        // since opening need the document rebuilt first, which invalidates them (warned below).
        var current = _session.UnchangedSingleSource();
        if (current is null)
            await RunBusyAsync(_loc["Status.Preparing"], async ct => current = await _pageService.BuildFromSessionAsync(_session, ct));
        if (current is null) return;

        var broken = (await _signatures.VerifyAsync(current)).Count(s => !s.IntegrityOk);
        if (broken > 0 && (ChooseAsync is null ||
            await ChooseAsync(_loc.Format("Sign.ExistingWarning", broken), [_loc["Dialog.Cancel"], _loc["Sign.Continue"]]) != 1)) return;

        var field = fieldName;
        if (chooseField && await _signatures.ListEmptySignatureFieldsAsync(current) is { Count: > 0 } empty)
        {
            if (ChooseAsync is null) return;
            var pick = await ChooseAsync(_loc["Sign.ChooseField"], [_loc["Dialog.Cancel"], .. empty, _loc["Sign.Invisible"]]);
            if (pick <= 0) return;
            if (pick <= empty.Count) field = empty[pick - 1];
        }

        if (await PromptSignatureAsync(area is null && field is null) is not { } request) return;
        // The tool's area is relative to the page as shown; the built document has the session rotation baked in.
        request = request with { PageIndex = pageIndex, Rect = area?.RotateClockwise(PageTurns), FieldName = field };

        var name = _currentPath is null ? "documento" : Path.GetFileNameWithoutExtension(_currentPath);
        var path = await _dialogs.SavePdfAsync(name + "-firmato.pdf");
        if (path is null) return;

        var ok = false;
        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        var outcome = OutputProtection.AsBefore;
        await RunBusyAsync(_loc["Sign.Signing"], async ct =>
        {
            var signed = await _signatures.SignAsync(current, request, ct);
            // Not encrypted (encrypting would rewrite the bytes the signature covers): the user is told.
            outcome = await WriteOutputAsync(path, zone, password, OutputKind.PdfUnencrypted, signed, ct); // marked: the signed file is reopened below with this zone
            ok = true;
        });
        if (!ok) return;
        await OpenPathAsync(path); // continue on the signed file: further edits would have to be signed again
        StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Sign.Done", Path.GetFileName(path)), outcome);
    }

    /// <summary>Lists the document's signatures with integrity, coverage, certificate trust and time-stamp.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task VerifySignaturesAsync()
    {
        if (_session is null) return;
        IReadOnlyList<SignatureInfo>? infos = null;
        var notChecked = false;
        await RunBusyAsync(_loc["Sign.Verifying"], async ct =>
        {
            // Verify the file as opened: rebuilding would rewrite it and break every signature. A decrypted copy, as
            // opened, is checked against the encrypted file it came from (the bytes the signatures cover).
            var unchanged = _session.UnchangedSingleSource();
            var bytes = unchanged ?? await _pageService.BuildFromSessionAsync(_session, ct);
            var file = SignedFileOf(unchanged);
            try { infos = await _signatures.VerifyAsync(bytes, ct, file); }
            catch (InvalidDataException) when (file is not null) { notChecked = true; } // the copy lost the signature fields
        });
        if (notChecked) { StatusMessage = _loc["Sign.NotCheckedDecrypted"]; return; }
        if (infos is null) return;
        if (infos.Count == 0) { StatusMessage = _loc["Sign.None"]; return; }

        var sb = new StringBuilder();
        foreach (var s in infos)
        {
            var valid = s.IntegrityOk && s.CoversWholeDocument && s.CertificateTrusted;
            sb.AppendLine((valid ? "✔ " : s.IntegrityOk ? "⚠ " : "✖ ") + _loc.Format("Sign.Line", s.SignerName, s.FieldName));
            if (s.SigningTime is { } t) sb.AppendLine("   " + _loc.Format(s.HasTimestamp ? "Sign.TimeStamped" : "Sign.TimeDeclared", t.ToString("g")));
            if (s.Issuer is not null) sb.AppendLine("   " + _loc.Format("Sign.Issuer", s.Issuer, s.CertificateNotAfter?.ToString("d") ?? "?"));
            if (s.Reason is not null) sb.AppendLine("   " + _loc.Format("Sign.Reason", s.Reason));
            sb.AppendLine("   " + _loc[s.IntegrityOk ? "Sign.IntegrityOk" : "Sign.IntegrityBad"]);
            if (s.IntegrityOk) sb.AppendLine("   " + _loc[s.CoversWholeDocument ? "Sign.Covers" : "Sign.ChangedAfter"]);
            sb.AppendLine("   " + (s.CertificateTrusted ? _loc["Sign.Trusted"] : _loc.Format("Sign.Untrusted", s.Problem ?? "")));
            sb.AppendLine("   " + _loc.Format("Sign.Format", s.SubFilter == "ETSI.CAdES.detached" ? "PAdES" : s.SubFilter));
            sb.AppendLine();
        }
        sb.AppendLine(_loc["Sign.VerifyNote"]);
        if (ShowReportAsync is not null) await ShowReportAsync(_loc["Sign.ReportTitle"], sb.ToString());
    }

    // ── Signature bar: shown above the page when the document carries signatures ──

    /// <summary>Outcome of the last background check: the bytes it checked (kept only when they hold, or may hold,
    /// signatures), the summary (null = no signatures), whether the check failed, whether the bytes were a decrypted
    /// copy (not the ones signed), and whether the signatures were then checked against the encrypted file as read.</summary>
    private sealed record SignatureCheck(byte[]? Bytes, SignatureSummary? Summary, bool Failed, bool Decrypted, bool FileChecked = false);

    /// <summary>The open document's bytes when they are a decrypted copy (open password, or permission restrictions
    /// PDFsharp would not apply), with the file as read they were decrypted from: what their signatures cover. Memory
    /// only, never written; dropped with the document and once it is saved.</summary>
    private (byte[] Copy, byte[] File)? _decryptedFrom;

    /// <summary>The encrypted file <paramref name="bytes"/> (the document unchanged) is a decrypted copy of; null when
    /// they are not such a copy.</summary>
    private byte[]? SignedFileOf(byte[]? bytes) =>
        bytes is not null && _decryptedFrom is { } d && ReferenceEquals(d.Copy, bytes) ? d.File : null;

    private SignatureCheck? _signatureCheck;
    private Task? _signatureCheckTask;
    private CancellationTokenSource? _signatureCts;
    private bool _signatureBarDismissed;
    // The user chose "Save anyway" for this document: later saves don't ask again.
    private bool _signatureLossAccepted;

    /// <summary>Forgets the previous document's signatures and stops a check still running for them.</summary>
    private void ResetSignatureBar()
    {
        _signatureCts?.Cancel();
        _signatureCts = null;
        _signatureCheck = null;
        _signatureCheckTask = null;
        _signatureBarDismissed = false;
        _signatureLossAccepted = false;
        RaiseSignatureBarChanged();
    }

    /// <summary>Starts checking the signatures of <paramref name="bytes"/> (the file just opened or saved) in the
    /// background; a decrypted copy's against <paramref name="signedFile"/>, the encrypted file as read.</summary>
    private void CheckSignatures(byte[] bytes, bool decrypted, byte[]? signedFile = null)
    {
        if (_closed) return;
        _signatureCheckTask = CheckSignaturesAsync(bytes, decrypted, signedFile);
    }

    /// <summary>
    /// Checks the signatures of <paramref name="bytes"/> off the UI thread. Latest wins: a newer check, another file or
    /// closing the tab cancels it, and a result for a document this tab no longer shows is dropped. A failure shows as
    /// "could not be checked" and is logged. Never throws.
    /// </summary>
    private async Task CheckSignaturesAsync(byte[] bytes, bool decrypted, byte[]? signedFile = null)
    {
        _signatureCts?.Cancel();
        var cts = _signatureCts = new CancellationTokenSource();
        var session = _session;
        _signatureCheck = null; // never keep the verdict on bytes that were just replaced
        RaiseSignatureBarChanged();

        SignatureCheck check;
        try
        {
            var summary = await _signatures.SummarizeAsync(bytes, cts.Token, signedFile);
            check = new SignatureCheck(summary is null ? null : bytes, summary, Failed: false, decrypted, FileChecked: signedFile is not null);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Checking the document's signatures failed");
            check = new SignatureCheck(bytes, null, Failed: true, decrypted);
        }
        if (cts.IsCancellationRequested || _closed || !ReferenceEquals(_session, session)) return; // superseded
        _signatureCheck = check;
        RaiseSignatureBarChanged();
    }

    /// <summary>True when the document would be written as exactly the bytes that were checked (one source as is, not a
    /// decrypted copy): then their signatures survive a save.</summary>
    private bool IsCheckedFileAsIs(SignatureCheck check) => !check.Decrypted && ShowsCheckedBytes(check);

    /// <summary>True while the document is still the bytes that were checked (one source as is).</summary>
    private bool ShowsCheckedBytes(SignatureCheck check) =>
        check.Bytes is not null && ReferenceEquals(_session?.UnchangedSingleSource(), check.Bytes);

    /// <summary>What the bar reports (null: hidden), and whether the document was edited here since that check.</summary>
    private (SignatureState State, bool EditedHere)? SignatureBarState
    {
        get
        {
            if (_signatureBarDismissed || _session is null || _signatureCheck is not { } check) return null;
            if (check.Failed) return (SignatureState.Unknown, false);
            if (check.Summary is not { } summary) return null;
            if (check.Decrypted && !check.FileChecked) return (SignatureState.Unknown, false);
            // Edited in this window: the document is no longer the checked file, so its signatures don't cover it. (A
            // decrypted copy checked against its file shows that file's verdict while unchanged; a save still asks.)
            if (!ShowsCheckedBytes(check) && summary.State is SignatureState.Valid or SignatureState.CertificateNotTrusted)
                return (SignatureState.Modified, true);
            return (summary.State, false);
        }
    }

    /// <summary>Longest a save waits for a signature check still running before asking anyway.</summary>
    private static readonly TimeSpan SignatureCheckWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Before writing the open file: null = cancelled, false = nothing to ask, true = the user chose to lose the
    /// signatures (record it with <see cref="NoteSignatureLoss"/> once the write succeeded). Asks when the document has
    /// (or may have) digital signatures and the output is not the signed file as is: edited, rebuilt or a decrypted
    /// copy, or always when <paramref name="asIsKeepsSignatures"/> is false (the output is transformed: compressed,
    /// encrypted, OCR, metadata). A check still running is awaited (bounded) rather than skipped; if it has not finished
    /// by then, the question is asked anyway.
    /// </summary>
    private async Task<bool?> ConfirmSignatureLossAsync(bool asIsKeepsSignatures = true)
    {
        if (_session is null || _signatureLossAccepted) return false;
        if (_signatureCheck is null && _signatureCheckTask is { IsCompleted: false } running)
            await Task.WhenAny(running, Task.Delay(SignatureCheckWait));

        string message;
        if (_signatureCheck is { } check)
        {
            if (check.Summary is null && !check.Failed) return false;          // no signatures
            if (asIsKeepsSignatures && IsCheckedFileAsIs(check)) return false; // written verbatim: they stay valid
            message = check.Summary is { } summary ? _loc.Format("Sign.SaveWarning", summary.Count) : _loc["Sign.SaveWarningUnknown"];
        }
        else if (_signatureCheckTask is { IsCompleted: false })
        {
            message = _loc["Sign.SaveWarningUnknown"]; // still checking: don't assume there is nothing to lose
        }
        else
        {
            return false; // never checked: no file was opened in this tab
        }

        if (ChooseAsync is null || await ChooseAsync(message, [_loc["Dialog.Cancel"], _loc["Sign.SaveAnyway"]]) != 1) return null;
        return true;
    }

    /// <summary>A tool writing a transformed copy to <paramref name="path"/>: asks about the signatures only when that is
    /// the open file itself (another path leaves the signed original untouched).</summary>
    private async Task<bool?> ConfirmOverwriteSignedAsync(string path) =>
        SamePath(_currentPath, path) ? await ConfirmSignatureLossAsync(asIsKeepsSignatures: false) : false;

    /// <summary>After a write the user accepted with "Save anyway" succeeded: don't ask again for this document.</summary>
    private void NoteSignatureLoss(bool accepted)
    {
        if (accepted) _signatureLossAccepted = true;
    }

    public bool ShowSignatureBar => SignatureBarState is not null;
    public bool SignatureBarIsValid => SignatureBarState?.State == SignatureState.Valid;
    public bool SignatureBarIsInvalid => SignatureBarState?.State == SignatureState.Invalid;

    /// <summary>Status symbol, as in the verification report: ✔ valid, ✖ invalid, ⚠ anything in between.</summary>
    public string SignatureBarGlyph => SignatureBarState?.State switch
    {
        SignatureState.Valid => "✔",
        SignatureState.Invalid => "✖",
        _ => "⚠",
    };

    public string SignatureBarText
    {
        get
        {
            if (SignatureBarState is not { } bar || _signatureCheck is not { } check) return "";
            if (check.Failed) return _loc["Sign.Bar.CheckFailed"];
            var summary = check.Summary!;
            var signer = string.IsNullOrWhiteSpace(summary.FirstSignerName) ? _loc["Sign.Bar.UnknownSigner"] : summary.FirstSignerName;
            var who = summary.Count == 1 ? _loc.Format("Sign.Bar.One", signer) : _loc.Format("Sign.Bar.Many", summary.Count, signer);
            var what = check.Decrypted && !check.FileChecked ? _loc["Sign.Bar.Encrypted"]
                : bar.EditedHere ? _loc["Sign.Bar.EditedHere"]
                : bar.State switch
                {
                    SignatureState.Valid => _loc["Sign.Bar.Valid"],
                    SignatureState.CertificateNotTrusted => _loc["Sign.Bar.NotTrusted"],
                    SignatureState.Modified => _loc["Sign.Bar.Modified"],
                    SignatureState.Invalid => _loc["Sign.Bar.Invalid"],
                    _ => _loc["Sign.Bar.Unknown"],
                };
            return _loc.Format("Sign.Bar.Text", who, what);
        }
    }

    private void RaiseSignatureBarChanged()
    {
        OnPropertyChanged(nameof(ShowSignatureBar));
        OnPropertyChanged(nameof(SignatureBarIsValid));
        OnPropertyChanged(nameof(SignatureBarIsInvalid));
        OnPropertyChanged(nameof(SignatureBarGlyph));
        OnPropertyChanged(nameof(SignatureBarText));
    }

    /// <summary>Edits raise <see cref="HasUnsavedChanges"/> (and most run as busy operations): re-evaluate the bar then,
    /// so a document edited here stops being reported as matching its signatures.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(HasUnsavedChanges) or nameof(IsBusy)) RaiseSignatureBarChanged();
    }

    /// <summary>Bar's "Details": the Sign panel, and the signature list with every check.</summary>
    [RelayCommand]
    private async Task ShowSignatureDetailsAsync()
    {
        RibbonTab = RibbonTab.Sign;
        IsToolPanelOpen = true;
        await VerifySignaturesCommand.ExecuteAsync(null);
    }

    /// <summary>Hides the bar for this document (it comes back with the next file opened in the tab).</summary>
    [RelayCommand]
    private void DismissSignatureBar()
    {
        _signatureBarDismissed = true;
        RaiseSignatureBarChanged();
    }
}
