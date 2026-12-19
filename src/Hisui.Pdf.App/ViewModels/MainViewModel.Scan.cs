using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What the scanned pages become.</summary>
public enum ScanDestination
{
    /// <summary>A new unsaved document.</summary>
    NewDocument,

    /// <summary>Pages added at the end of the open document, as one undo step.</summary>
    Append,
}

/// <summary>What the scan dialog starts from: whether a document is open to append to, and the device and settings
/// last scanned with.</summary>
public sealed record ScanPrompt(bool CanAppend, string? DeviceId, ScanSettings Settings);

/// <summary>The scan dialog's answer: the pages kept (in order), what to make of them, whether to recognise their text,
/// and the device and settings used (remembered for the next scan).</summary>
public sealed record ScanChoice(IReadOnlyList<ScannedPage> Pages, ScanDestination Destination, bool Ocr, string? DeviceId, ScanSettings Settings);

/// <summary>
/// Acquisition from a scanner: the dialog scans and previews the pages, then they become a PDF through the same
/// conversion as "create PDF from images" (a page per image, at the scan resolution), optionally made searchable by the
/// OCR, and open as a new unsaved document or are appended to this one.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: the scan dialog (null = cancelled).</summary>
    public Func<IScannerService, ScanPrompt, Task<ScanChoice?>>? PromptScanAsync { get; set; }

    /// <summary>False on a platform with no scanner access: the command is disabled and the panel says why.</summary>
    public bool IsScannerSupported => _scanner.IsSupported;

    [RelayCommand(CanExecute = nameof(IsScannerSupported))]
    private async Task AcquireFromScannerAsync()
    {
        if (!_scanner.IsSupported)
        {
            StatusMessage = _loc["Scan.Unsupported"];
            return;
        }
        if (PromptScanAsync is null || IsBusy) return;

        var session = _session;
        var choice = await PromptScanAsync(_scanner, new ScanPrompt(session is not null, _settings.Settings.ScanDeviceId, LastScanSettings()));
        if (choice is null || choice.Pages.Count == 0) return;
        RememberScanSettings(choice);

        // Asked to append to a document that is no longer this tab's: a new document, nothing lost.
        var append = choice.Destination == ScanDestination.Append && session is not null && ReferenceEquals(_session, session);
        byte[]? created = null;
        string? ocrNotice = null;
        await RunBusyAsync(_loc["Status.ScanConverting"], async ct =>
        {
            var images = choice.Pages.Select((page, i) => new ImageInput(_loc.Format("Scan.PageName", i + 1), () => page.Image)).ToList();
            if (await ConvertImagesAsync(images, new ImageImportOptions(ImagePageSize.ImageSize), ct) is not { } result) return;
            var pdf = result.Pdf;
            if (choice.Ocr)
            {
                StatusMessage = _loc["Status.Ocr"];
                try
                {
                    pdf = await _ocr.MakeSearchableAsync(pdf, CurrentOcrOptions(), ct);
                }
                catch (Hisui.Pdf.Core.Abstractions.OcrUnavailableException ex)
                {
                    // The scan is not thrown away for a missing engine or language: it is kept without the text layer.
                    ocrNotice = _loc.Format("Scan.OcrSkipped", ex.Message);
                }
            }

            if (!append || !ReferenceEquals(_session, session))
            {
                created = pdf;
                return;
            }
            var at = session!.Pages.Count;
            session.InsertSource(pdf, result.PageCount, at);
            await ShowInsertedPagesAsync(Enumerable.Range(at, result.PageCount).ToList(), ct);
            StatusMessage = ocrNotice ?? _loc.Format(choice.Ocr ? "Status.ScanAppendedOcr" : "Status.ScanAppended", result.PageCount);
        });
        if (created is null) return;

        // The new document's own status line replaces this tab's: the skipped OCR is said in a message first.
        if (ocrNotice is not null && ChooseAsync is not null) await ChooseAsync(ocrNotice, ["OK"]);
        // After the busy state ended: an empty tab that is busy is not taken for the new document.
        _windows.OpenUnsaved(created, _loc.Format("Scan.DocumentName", DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)) + ".pdf");
    }

    private ScanSettings LastScanSettings()
    {
        var saved = _settings.Settings;
        var standard = ScanSettings.Default;
        return new ScanSettings(
            Enum.TryParse<ScanSource>(saved.ScanSource, out var source) && Enum.IsDefined(source) ? source : standard.Source,
            Enum.TryParse<ScanColorMode>(saved.ScanColor, out var color) && Enum.IsDefined(color) ? color : standard.Color,
            ScanSettings.Resolutions.Contains(saved.ScanDpi) ? saved.ScanDpi : standard.Dpi);
    }

    private void RememberScanSettings(ScanChoice choice)
    {
        var saved = _settings.Settings;
        saved.ScanDeviceId = choice.DeviceId;
        saved.ScanSource = choice.Settings.Source.ToString();
        saved.ScanColor = choice.Settings.Color.ToString();
        saved.ScanDpi = choice.Settings.Dpi;
        _settings.Save();
    }
}
