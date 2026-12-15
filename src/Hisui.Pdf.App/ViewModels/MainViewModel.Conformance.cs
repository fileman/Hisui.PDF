using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Save as a PDF version or standard (PDF/A, PDF/UA, PDF/X) after a preflight.</summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: profile picker with live preflight (initial profile, title, check) → choice or null.</summary>
    public Func<PdfProfile, string?, Func<PdfProfile, Task<ConformanceReport>>, Task<(PdfProfile, ConversionOptions)?>>? PromptProfileAsync { get; set; }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task SaveAsProfileAsync() => ConvertToProfileAsync(PdfProfile.PdfA2b);

    /// <summary>Accessibility check: the same dialog on PDF/UA-1.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task CheckAccessibilityAsync() => ConvertToProfileAsync(PdfProfile.PdfUA1);

    private async Task ConvertToProfileAsync(PdfProfile initial)
    {
        if (_session is null || PromptProfileAsync is null) return;
        if (!await FlushFieldEditAsync()) return; // a value typed not written: not converted over it
        byte[]? current = null;
        var leftOut = new LeftOutContentReport(); // deleted pages
        await RunBusyAsync(_loc["Status.Preparing"], async ct => current = await _pageService.BuildFromSessionAsync(_session, ct, leftOut));
        if (current is null) return;

        var title = _currentPath is null ? null : Path.GetFileNameWithoutExtension(_currentPath);
        if (await PromptProfileAsync(initial, title, p => _conformance.CheckAsync(current, p)) is not { } choice) return;
        var (profile, options) = choice;

        var suffix = profile.DisplayName().Replace("/", "").Replace(" ", "").Replace(".", "");
        var path = await _dialogs.SavePdfAsync($"{title ?? "documento"}-{suffix}.pdf");
        if (path is null) return;

        ConformanceReport? remaining = null;
        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc.Format("Conf.Converting", profile.DisplayName()), async ct =>
        {
            var (pdf, report) = await _conformance.ConvertAsync(current, profile, options, ct);
            var outcome = await WriteOutputAsync(path, zone, password, CanBeEncrypted(profile) ? OutputKind.Pdf : OutputKind.PdfUnencrypted, pdf, ct);
            remaining = report;
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc,
                _loc.Format(report.Passes ? "Conf.SavedPasses" : "Conf.SavedWithIssues", Path.GetFileName(path), profile.DisplayName()), outcome), leftOut);
        });
        if (remaining is { Passes: false } && ShowReportAsync is not null)
            await ShowReportAsync(_loc["Conf.Remaining"], Views.ConformanceDialog.Format(remaining));
    }

    /// <summary>Whether a file converted to <paramref name="profile"/> stays what it claims when it is encrypted with the
    /// app's cipher (AES-256, revision 6, a PDF 2.0 handler): PDF 2.0 only. PDF/A and PDF/X forbid encryption; versions 1.4
    /// to 1.7 predate the cipher. PDF/UA-1 allows it, but its identification (pdfuaid:part in the XMP packet) is patched
    /// into the bytes after PDFsharp's save, and the encrypting save replaces the packet with one PDFsharp writes without
    /// it (PDFsharp 6.2.4 PdfDocument.PrepareForSave sets a new /Metadata on every save): the file would no longer say it
    /// is PDF/UA.</summary>
    private static bool CanBeEncrypted(PdfProfile profile) => profile is PdfProfile.Pdf20;
}
