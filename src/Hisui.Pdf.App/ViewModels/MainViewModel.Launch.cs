using System.IO;
using System.Text;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>The command line's file actions (Explorer's menu): merge files into a new document, and compress, OCR or
/// PDF/A-convert files into new files beside them.</summary>
public partial class MainViewModel
{
    /// <summary>
    /// Runs <paramref name="action"/> (<see cref="BatchAction.Compress"/>, <see cref="BatchAction.Ocr"/> or
    /// <see cref="BatchAction.PdfA"/>) on each file with the batch engine and writes the result beside it, as
    /// "name (suffix).pdf" (the localized <c>Launch.Suffix.*</c>), never over an existing file (<see cref="BesideFile"/>).
    /// No result is written where there is nothing to gain (no saving, no scanned page). Password-protected files are
    /// skipped as in a batch, and so are files with permission restrictions only (owner password): their result would
    /// have none, and the status points to Batch processing, which writes it with a note. One file: the outcome shows
    /// on the status line; several, or a failure: in a report.
    /// </summary>
    public async Task ProcessBesideAsync(IReadOnlyList<string> files, BatchAction action)
    {
        if (action is not (BatchAction.Compress or BatchAction.Ocr or BatchAction.PdfA))
            throw new ArgumentOutOfRangeException(nameof(action), action, "Only compress, OCR and PDF/A write beside the file.");
        if (files.Count == 0) return;

        var suffix = _loc["Launch.Suffix." + action];
        var lines = new List<string>();
        var done = 0;
        var failed = false;
        var ran = false;
        await RunBusyAsync(_loc["Batch.Running"], async ct =>
        {
            ran = true;
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[i];
                var name = Path.GetFileName(file);
                StatusMessage = _loc.Format("Batch.Progress", i + 1, files.Count, name);
                try
                {
                    var (skip, output, _, note, unchanged) = await RunBatchFileAsync(action, file, skipRestricted: true, ct);
                    if (skip == BatchFileSkip.Encrypted)
                    {
                        lines.Add("✖ " + name + ": " + _loc["Batch.Encrypted"]);
                        failed = true;
                        continue;
                    }
                    if (skip == BatchFileSkip.Restricted)
                    {
                        // One click from Explorer must not lift the file's restrictions: a batch run does, saying so.
                        lines.Add("– " + name + ": " + _loc["Launch.Restricted"]);
                        continue;
                    }
                    if (unchanged)
                    {
                        lines.Add("– " + name + ": " + _loc[action == BatchAction.Ocr ? "Launch.NoScans" : "Launch.NoGain"]);
                        continue;
                    }
                    // The result carries its input file's Mark of the Web (rebuilt), as in a batch.
                    var zone = await Task.Run(() => ReadZone(file), ct);
                    var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
                    var stem = Path.GetFileNameWithoutExtension(file) + suffix;
                    var target = await Task.Run(() => BesideFile.Write(folder, stem, ".pdf", output, temp => MarkFile(temp, zone)), ct);
                    lines.Add("✔ " + name + " → " + Path.GetFileName(target) + (note is null ? "" : "  (" + note + ")"));
                    done++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "{Action} of {File} beside it failed", action, file);
                    lines.Add("✖ " + name + ": " + ex.Message);
                    failed = true;
                }
            }
        });
        if (!ran || lines.Count < files.Count) return; // busy, or cancelled: RunBusyAsync said so

        if (files.Count == 1 && !failed)
        {
            StatusMessage = lines[0];
            return;
        }
        StatusMessage = _loc.Format("Batch.Done", done, files.Count);
        if (ShowReportAsync is not null) await ShowReportAsync(_loc["Batch.Action." + action], string.Join(Environment.NewLine, lines));
    }

    /// <summary>
    /// Shows the pages of <paramref name="paths"/>, in that order, as one new unsaved document in this (empty) tab: Save
    /// asks a name, recovery copies are kept as for any unsaved edit. Each file is read as by Open (a password is asked
    /// for), and keeps its own Mark of the Web and open password for the files written from the document. A file that
    /// can't be read, or whose password is not given, is left out and named on the status line.
    /// </summary>
    public async Task MergeFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        await RunBusyAsync(_loc["Status.Opening"], async ct =>
        {
            var parts = new List<(byte[] Bytes, int Count, int? Zone, SourcePassword? Password, bool WasEncrypted)>();
            var skipped = new List<string>();
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                StatusMessage = _loc.Format("Status.Adding", Path.GetFileName(path));
                try
                {
                    if (await ReadAndDecryptAsync(path, ct) is not { } loaded) { skipped.Add(Path.GetFileName(path)); continue; }
                    var (bytes, wasEncrypted, _, zone, _, _, _, password) = loaded;
                    var count = await _pageService.GetPageCountAsync(bytes, ct);
                    if (count == 0) { skipped.Add(Path.GetFileName(path)); continue; }
                    parts.Add((bytes, count, zone, password, wasEncrypted));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Reading {Path} to merge failed", path);
                    skipped.Add(Path.GetFileName(path));
                }
            }
            if (parts.Count == 0)
            {
                StatusMessage = _loc.Format("Launch.MergeSkipped", string.Join(", ", skipped));
                return;
            }

            var title = _loc.Format("Launch.MergedTitle", Path.GetFileNameWithoutExtension(paths[0]));
            await ShowNewDocumentAsync(parts[0].Bytes, () =>
            {
                // With the swap, as on open: a merge cancelled from here on must not leave decrypted content marked as
                // plain (recovery copies would write it to disk), nor a source without its password.
                SetOpenedFromEncrypted(parts.Any(p => p.WasEncrypted));
                _sourcePasswords[_firstSourceId] = parts[0].Password;
                for (var i = 1; i < parts.Count; i++)
                {
                    var sourceId = _session!.AddSource(parts[i].Bytes, parts[i].Count);
                    _sourceZones[sourceId] = parts[i].Zone;
                    _sourcePasswords[sourceId] = parts[i].Password;
                }
                _savedVersion = long.MinValue; // nothing of it is on disk: unsaved whatever is undone
                _currentPath = null;
                _recoveredTitle = title; // the name Save As suggests and recovery copies carry
                Title = $"Hisui PDF — {title}";
            }, ct, new SourceZone(parts[0].Zone));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SelectedPage = Pages.FirstOrDefault();
            await RenderThumbnailsAsync(ct);
            StatusMessage = skipped.Count == 0
                ? _loc.Format("Launch.Merged", parts.Count, Pages.Count)
                : _loc.Format("Launch.Merged", parts.Count, Pages.Count) + " " + _loc.Format("Launch.MergeSkipped", string.Join(", ", skipped));
        });
    }
}
