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
    /// <summary>Set by the view: certificate, reason, time-stamp, signature or certification… (null = cancelled). The bool
    /// asks for an invisible signature; the string, when set, is why certifying is refused (shown if the user picks it).</summary>
    public Func<bool, string?, Task<SignRequest?>>? PromptSignatureAsync { get; set; }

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
        if (!await FlushFieldEditAsync()) return; // a value typed not written: not signed over, the refusal stays shown
        var pageIndex = Pages.IndexOf(SelectedPage);
        // The signature is appended to the file as opened, so the signatures already in it stay valid; edits made
        // since opening need the document rebuilt first, which invalidates them (warned below).
        var current = _session.UnchangedSingleSource();
        if (current is null)
            await RunBusyAsync(_loc["Status.Preparing"], async ct => current = await _pageService.BuildFromSessionAsync(_session, ct));
        if (current is null) return;

        // A certification with no changes allowed takes no further signature; a file that cannot be extended as is is
        // not rebuilt over its signatures. Certifying is offered only to the document's first signature. Then the
        // signatures already in the file, for their integrity. One busy, cancellable step.
        SigningRefusal? refusal = null, notCertifiable = null;
        IReadOnlyList<SignatureInfo>? existing = null;
        IReadOnlyList<string>? offered = null;
        await RunBusyAsync(_loc["Sign.Verifying"], async ct =>
        {
            refusal = await _signatures.CheckSigningAsync(current, certify: false, ct);
            if (refusal is not (null or SigningRefusal.CertificationNotVerifiable)) return;
            notCertifiable = await _signatures.CheckSigningAsync(current, certify: true, ct);
            // Integrity only, and offline: nothing is fetched to check the signatures before signing.
            existing = await _signatures.VerifyWithRetrievalAsync(current, CertificateRetrieval.None, ct, longTermValidation: false);
            if (fieldName is not null) offered = await _signatures.ListEmptySignatureFieldsAsync(current, ct);
        });
        if (refusal is { } refused && refused != SigningRefusal.CertificationNotVerifiable)
        {
            if (ChooseAsync is not null) await ChooseAsync(RefusalText(refused), [_loc["Dialog.Close"]]);
            return;
        }
        if (existing is null) return; // cancelled or failed (the status says which)
        // A "Sign here" box the form shows as empty that signing would not accept (it shares a widget or a route with a
        // signed field, or the field tree is too large to check): said now, before any other question.
        if (fieldName is not null && offered?.Contains(fieldName) != true)
        {
            if (ChooseAsync is not null) await ChooseAsync(_loc["Sign.FieldNotSignable"], [_loc["Dialog.Close"]]);
            return;
        }
        // A declared certification that cannot be confirmed (planted, damaged, or broken by edits made here): signing
        // only with the user's consent, and the signed file no longer declares it. One question: that removal, then the
        // other signatures the changes break or that cannot be verified, each counted once (a signature reached through
        // several fields is one), the declared certifying signature left to the removal text. Document time-stamps that
        // fail or cannot be checked are said apart, never counted as signatures.
        var removeCertification = refusal == SigningRefusal.CertificationNotVerifiable;
        var certifyRefusal = notCertifiable is { } why ? RefusalText(why) : null;
        var others = existing.DistinctBy(s => s.DictionaryId).Where(s => !(removeCertification && s.CertificationDeclared)).ToList();
        var signaturesOnly = others.Where(s => !s.IsDocumentTimeStamp).ToList();
        var broken = signaturesOnly.Count(s => s.IntegrityChecked && !s.IntegrityOk);
        var unverifiable = signaturesOnly.Count(s => !s.IntegrityChecked);
        var stampsFailing = others.Count(s => s.IsDocumentTimeStamp && !(s.IntegrityChecked && s.IntegrityOk));
        var warning = (broken, unverifiable) switch
        {
            ( > 0, > 0) => _loc.Format("Sign.ExistingWarningBoth", broken, unverifiable),
            ( > 0, _) => _loc.Format("Sign.ExistingWarning", broken),
            (_, > 0) => _loc.Format("Sign.ExistingUnverifiable", unverifiable),
            _ => null,
        };
        if (stampsFailing > 0) warning = _loc.Format("Sign.ExistingStamps", stampsFailing) + "\n\n" + (warning ?? _loc["Sign.AskContinue"]);
        if (removeCertification) warning = _loc["Sign.RemoveCertification"] + "\n\n" + (warning ?? _loc["Sign.AskContinue"]);
        if (warning is not null && (ChooseAsync is null ||
            await ChooseAsync(warning, [_loc["Dialog.Cancel"], _loc["Sign.Continue"]]) != 1)) return;

        var field = fieldName;
        if (chooseField && await _signatures.ListEmptySignatureFieldsAsync(current) is { Count: > 0 } empty)
        {
            if (ChooseAsync is null) return;
            var pick = await ChooseAsync(_loc["Sign.ChooseField"], [_loc["Dialog.Cancel"], .. empty, _loc["Sign.Invisible"]]);
            if (pick <= 0) return;
            if (pick <= empty.Count) field = empty[pick - 1];
        }

        if (await PromptSignatureAsync(area is null && field is null, certifyRefusal) is not { } request) return;
        // The tool's area is relative to the page as shown; the built document has the session rotation baked in.
        request = request with
        {
            PageIndex = pageIndex, Rect = area?.RotateClockwise(PageTurns), FieldName = field, RemoveUnconfirmedCertification = removeCertification,
        };

        var name = _currentPath is null ? "documento" : Path.GetFileNameWithoutExtension(_currentPath);
        var path = await _dialogs.SavePdfAsync(name + "-firmato.pdf");
        if (path is null) return;

        var ok = false;
        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        var outcome = OutputProtection.AsBefore;
        await RunBusyAsync(_loc["Sign.Signing"], async ct =>
        {
            byte[] signed;
            try { signed = await _signatures.SignAsync(current, request, ct); }
            catch (SigningRefusedException ex)
            {
                // A refusal the check before could not foresee (a file found inconsistent only while writing).
                StatusMessage = RefusalText(ex.Refusal);
                return;
            }
            // Not encrypted (encrypting would rewrite the bytes the signature covers): the user is told.
            outcome = await WriteOutputAsync(path, zone, password, OutputKind.PdfUnencrypted, signed, ct); // marked: the signed file is reopened below with this zone
            ok = true;
        });
        if (!ok) return;
        await OpenPathAsync(path); // continue on the signed file: further edits would have to be signed again
        StatusMessage = OutputProtections.Notice(_loc,
            _loc.Format(request.Certify is null ? "Sign.Done" : "Sign.CertifyDone", Path.GetFileName(path)), outcome);
    }

    private string RefusalText(SigningRefusal refusal) => _loc[refusal switch
    {
        SigningRefusal.AlreadySigned => "Sign.Refused.AlreadySigned",
        SigningRefusal.AlreadyCertified => "Sign.Refused.AlreadyCertified",
        SigningRefusal.CertifiedNoChanges => "Sign.Refused.CertifiedNoChanges",
        // CertificationNotVerifiable is not a refusal here: the user is asked (Sign.RemoveCertification).
        _ => "Sign.Refused.UnsupportedFile",
    }];

    private string LevelText(CertificationLevel level) => _loc[level switch
    {
        CertificationLevel.NoChanges => "Sign.Cert.Level1",
        CertificationLevel.FormFillingAndSigning => "Sign.Cert.Level2",
        _ => "Sign.Cert.Level3",
    }];

    /// <summary>The certifying signature's own checks, shown wherever "Certified by" is. A chain that was not built gives
    /// no trust verdict either way.</summary>
    private string CertifierState(bool integrityOk, bool trusted, bool notChecked) =>
        _loc[!integrityOk ? "Sign.Cert.StateBroken" : trusted ? "Sign.Cert.StateTrusted" : notChecked ? "Sign.Cert.StateNotChecked" : "Sign.Cert.StateUntrusted"];

    private string ChangesText(CertificationChanges? changes) =>
        _loc[changes == CertificationChanges.None ? "Sign.Cert.NoChanges" : "Sign.Cert.NotChecked"];

    /// <summary>Lists the document's signatures with integrity, coverage, certificate trust and time-stamp. Nothing is
    /// fetched from an address the file names; when a chain stops at a certificate naming where its issuer can be
    /// downloaded, the panel says so and offers one check again that downloads the issuer certificates (for that check
    /// only: nothing is kept).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task VerifySignaturesAsync()
    {
        if (_session is null) return;
        IReadOnlyList<SignatureInfo>? infos = null;
        byte[]? bytes = null, file = null;
        var notChecked = false;
        await RunBusyAsync(_loc["Sign.Verifying"], async ct =>
        {
            // Verify the file as opened: rebuilding would rewrite it and break every signature. A decrypted copy, as
            // opened, is checked against the encrypted file it came from (the bytes the signatures cover).
            var unchanged = _session.UnchangedSingleSource();
            bytes = unchanged ?? await _pageService.BuildFromSessionAsync(_session, ct);
            file = SignedFileOf(unchanged);
            try { infos = await _signatures.VerifyAsync(bytes, ct, file); }
            catch (InvalidDataException) when (file is not null) { notChecked = true; } // the copy lost the signature fields
        });
        if (notChecked) { StatusMessage = _loc["Sign.NotCheckedDecrypted"]; return; }
        if (infos is null) return;
        if (infos.Count == 0) { StatusMessage = _loc["Sign.None"]; return; }

        var report = SignatureReport(infos);
        if (!infos.Any(s => s.IssuerCertificatesNotDownloaded) || ShowReportWithActionAsync is null)
        {
            if (ShowReportAsync is not null) await ShowReportAsync(_loc["Sign.ReportTitle"], report);
            return;
        }
        if (!await ShowReportWithActionAsync(_loc["Sign.ReportTitle"], report, _loc["Sign.IssuersNotice"], _loc["Sign.DownloadIssuers"])) return;

        // Asked for by the user, for this check only: the same bytes checked again, the issuer certificates downloaded.
        IReadOnlyList<SignatureInfo>? again = null;
        await RunBusyAsync(_loc["Sign.DownloadingIssuers"], async ct =>
        {
            try { again = await _signatures.VerifyWithRetrievalAsync(bytes!, CertificateRetrieval.DownloadIssuers, ct, file); }
            catch (InvalidDataException) when (file is not null) { notChecked = true; }
        });
        if (notChecked) { StatusMessage = _loc["Sign.NotCheckedDecrypted"]; return; }
        if (again is null || again.Count == 0) return;
        if (ShowReportAsync is not null) await ShowReportAsync(_loc["Sign.ReportTitle"], SignatureReport(again));
    }

    /// <summary>The verification panel's text for <paramref name="infos"/>.</summary>
    private string SignatureReport(IReadOnlyList<SignatureInfo> infos)
    {
        var sb = new StringBuilder();
        foreach (var s in infos)
        {
            var valid = s.IntegrityOk && s.CoversWholeDocument && s.CertificateTrusted;
            // A document time-stamp is headed as one, in its own words: it says when the bytes existed, not who approved
            // them (informational ℹ when every check holds, never ✔). An unreadable one is not named: its name could only
            // come from what its dictionary declares.
            var stamp = s.IsDocumentTimeStamp;
            var signer = string.IsNullOrWhiteSpace(s.SignerName) || (stamp && !s.IntegrityChecked)
                ? _loc[stamp ? "Sign.Bar.StampUnknownAuthority" : "Sign.Bar.UnknownSigner"] : s.SignerName;
            var glyph = valid ? (stamp ? "ℹ " : "✔ ") : s.IntegrityOk ? "⚠ " : s.IntegrityChecked ? "✖ " : "? ";
            sb.AppendLine(glyph + _loc.Format(stamp ? "Sign.StampLine" : "Sign.Line", signer, s.FieldName));
            if (!s.IntegrityChecked)
            {
                // Nothing was checked: no integrity, coverage or certificate verdict to give.
                sb.AppendLine("   " + _loc[stamp ? "Sign.StampNotCheckable" : "Sign.NotCheckable"]);
                sb.AppendLine();
                continue;
            }
            if (s.Certification is { } level)
            {
                sb.AppendLine("   " + _loc.Format("Sign.Cert.Line", LevelText(level), CertifierState(s.IntegrityOk, s.CertificateTrusted, s.CertificateNotChecked)));
                sb.AppendLine("   " + Capitalize(ChangesText(s.ChangesAfterCertification)));
            }
            // A time-stamp's time only when its token holds (never a date the dictionary merely declares).
            if (s.SigningTime is { } t && (!stamp || s.HasTimestamp))
                sb.AppendLine("   " + _loc.Format(stamp ? "Sign.StampTime" : s.HasTimestamp ? "Sign.TimeStamped" : "Sign.TimeDeclared", t.ToString("g")));
            if (s.Issuer is not null) sb.AppendLine("   " + _loc.Format("Sign.Issuer", s.Issuer, s.CertificateNotAfter?.ToString("d") ?? "?"));
            if (s.Reason is not null) sb.AppendLine("   " + _loc.Format("Sign.Reason", s.Reason));
            sb.AppendLine("   " + _loc[stamp ? (s.IntegrityOk ? "Sign.StampIntegrityOk" : "Sign.StampIntegrityBad")
                : s.IntegrityOk ? "Sign.IntegrityOk" : "Sign.IntegrityBad"]);
            if (s.IntegrityOk)
                sb.AppendLine("   " + _loc[stamp ? (s.CoversWholeDocument ? "Sign.StampCovers" : "Sign.StampChangedAfter")
                    : s.CoversWholeDocument ? "Sign.Covers" : "Sign.ChangedAfter"]);
            sb.AppendLine("   " + (s.CertificateTrusted ? _loc[stamp ? "Sign.StampTrusted" : "Sign.Trusted"]
                : s.CertificateNotChecked ? _loc[stamp ? "Sign.StampCertNotChecked" : "Sign.CertNotChecked"]
                : _loc.Format(stamp ? "Sign.StampUntrusted" : "Sign.Untrusted", s.Problem ?? "")));
            if (s.IssuerCertificatesNotDownloaded) sb.AppendLine("   " + _loc["Sign.IssuersNotDownloaded"]);
            sb.AppendLine("   " + _loc[s.LtvMaterial switch
            {
                LtvMaterial.Embedded => "Sign.Ltv.Embedded",
                LtvMaterial.Partial => "Sign.Ltv.Partial",
                LtvMaterial.None => "Sign.Ltv.None",
                _ => "Sign.Ltv.NotChecked",
            }]);
            sb.AppendLine("   " + _loc.Format("Sign.Format", s.SubFilter == "ETSI.CAdES.detached" ? "PAdES" : s.SubFilter));
            sb.AppendLine();
        }
        sb.AppendLine(_loc["Sign.VerifyNote"]);
        return sb.ToString();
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
            // decrypted copy checked against its file shows that file's verdict while unchanged; a save still asks.) Decided
            // on the signatures' own state, so a failed time-stamp beside them never lets "content unchanged since signing"
            // stand; with time-stamps only, on any state that says the content is unchanged (no failure, nothing appended).
            if (!ShowsCheckedBytes(check) && (summary.SignaturesState is { } own
                    ? own is SignatureState.Valid or SignatureState.CertificateNotTrusted
                    : summary.TimeStampFailure is null && summary.State is not SignatureState.Modified))
                return (summary.TimeStampFailure ?? SignatureState.Modified, true);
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
            message = check.Summary is not { } summary ? _loc["Sign.SaveWarningUnknown"]
                : summary.Certification is { } certification
                    ? summary.TimeStamps > 0
                        ? _loc.Format("Sign.SaveWarningCertifiedWithStamps", LevelText(certification.Level), summary.Count, summary.TimeStamps)
                        : _loc.Format("Sign.SaveWarningCertified", LevelText(certification.Level), summary.Count)
                    : summary.Count == 0 ? _loc.Format("Sign.SaveWarningStamps", summary.TimeStamps) // document time-stamps only
                    : summary.TimeStamps > 0 ? _loc.Format("Sign.SaveWarningWithStamps", summary.Count, summary.TimeStamps)
                    : _loc.Format("Sign.SaveWarning", summary.Count);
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

    /// <summary>Status symbol, as in the verification report: ✔ valid, ✖ invalid, ℹ time-stamps only (informational, no
    /// signature), ⚠ anything in between.</summary>
    public string SignatureBarGlyph => SignatureBarState?.State switch
    {
        SignatureState.Valid => "✔",
        SignatureState.Invalid => "✖",
        SignatureState.TimeStamped => "ℹ",
        _ => "⚠",
    };

    public string SignatureBarText
    {
        get
        {
            if (SignatureBarState is not { } bar || _signatureCheck is not { } check) return "";
            if (check.Failed) return _loc["Sign.Bar.CheckFailed"];
            var summary = check.Summary!;
            if (summary.Count == 0) return TimeStampBarText(summary, bar, check);
            var signer = string.IsNullOrWhiteSpace(summary.FirstSignerName) ? _loc["Sign.Bar.UnknownSigner"] : summary.FirstSignerName;
            var who = summary.Count == 1 ? _loc.Format("Sign.Bar.One", signer) : _loc.Format("Sign.Bar.Many", summary.Count, signer);
            // The signatures' own state in signature words; a failed document time-stamp is said in its own words, alone
            // when the signatures are valid, else after theirs (never hiding what the signatures' state says).
            var own = bar.EditedHere ? _loc["Sign.Bar.EditedHere"] : _loc[summary.SignaturesState switch
            {
                SignatureState.Valid => "Sign.Bar.Valid",
                SignatureState.CertificateNotTrusted => "Sign.Bar.NotTrusted",
                SignatureState.Modified => "Sign.Bar.Modified",
                SignatureState.Invalid => "Sign.Bar.Invalid",
                _ => "Sign.Bar.Unknown",
            }];
            var what = check.Decrypted && !check.FileChecked ? _loc["Sign.Bar.Encrypted"]
                : summary.TimeStampFailure is not { } failure ? own
                : summary.SignaturesState == SignatureState.Valid && !bar.EditedHere
                    ? _loc[failure == SignatureState.Invalid ? "Sign.Bar.StampInvalid" : "Sign.Bar.StampUnknown"]
                : own + " " + _loc[failure == SignatureState.Invalid ? "Sign.Bar.StampInvalidToo" : "Sign.Bar.StampUnknownToo"];
            var text = _loc.Format("Sign.Bar.Text", who, what);
            if (summary.Certification is not { } cert || check.Decrypted) return text;
            var certifier = string.IsNullOrWhiteSpace(cert.SignerName) ? _loc["Sign.Bar.UnknownSigner"] : cert.SignerName;
            // Edited here: what was appended in the file no longer describes the document shown.
            return text + " " + (bar.EditedHere
                ? _loc.Format("Sign.Bar.CertifiedShort", certifier, LevelText(cert.Level), CertifierState(cert.IntegrityOk, cert.CertificateTrusted, cert.CertificateNotChecked))
                : _loc.Format("Sign.Bar.Certified", certifier, LevelText(cert.Level), CertifierState(cert.IntegrityOk, cert.CertificateTrusted, cert.CertificateNotChecked),
                    ChangesText(cert.Changes)));
        }
    }

    /// <summary>The bar of a file whose only entries are document time-stamps, in their own words (never "Signed by",
    /// never the green state: a time-stamp is not a signature): a failure of any of them, with no authority named (the
    /// failed one's name is unverified, and the latest one's would pin the failure on it); else what the latest one says
    /// (content unchanged since it, or added after it, "the latest" when there are several), with its own authority
    /// named and that authority's trust (not trusted, or not checked).</summary>
    private string TimeStampBarText(SignatureSummary summary, (SignatureState State, bool EditedHere) bar, SignatureCheck check)
    {
        var authority = string.IsNullOrWhiteSpace(summary.TimeStampAuthority) ? _loc["Sign.Bar.StampUnknownAuthority"] : summary.TimeStampAuthority;
        var many = summary.TimeStamps > 1;
        var who = summary.TimeStampFailure is not null
            ? (many ? _loc.Format("Sign.Bar.StampManyNoName", summary.TimeStamps) : _loc["Sign.Bar.StampOneNoName"])
            : many ? _loc.Format("Sign.Bar.StampMany", summary.TimeStamps, authority) : _loc.Format("Sign.Bar.StampOne", authority);
        var latest = many ? "Latest" : "";
        var what = check.Decrypted && !check.FileChecked ? _loc["Sign.Bar.StampEncrypted"]
            : bar.EditedHere ? _loc["Sign.Bar.StampEditedHere"]
            : bar.State switch
            {
                SignatureState.TimeStamped => _loc["Sign.Bar.StampValid" + latest],
                SignatureState.CertificateNotTrusted => _loc["Sign.Bar.StampNotTrusted" + latest],
                SignatureState.Modified => _loc[(summary.TimeStampNotChecked ? "Sign.Bar.StampModifiedNotChecked"
                    : summary.TimeStampNotTrusted ? "Sign.Bar.StampModifiedNotTrusted" : "Sign.Bar.StampModified") + latest],
                SignatureState.Invalid => _loc["Sign.Bar.StampInvalid"],
                // Unknown: a time-stamp unreadable, else (all intact, the latest covering) the latest's chain not built.
                _ => _loc[summary.TimeStampFailure is null ? "Sign.Bar.StampNotChecked" + latest : "Sign.Bar.StampUnknown"],
            };
        return _loc.Format("Sign.Bar.Text", who, what);
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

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
