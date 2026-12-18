using System.Text;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// Cancelling a replace says it was cancelled, and nothing else: a replace cancelled while it runs reports no
/// "replaced N" (nothing was replaced, and the document is unchanged). Release version: the replace
/// theory only; the search-cancel facts test code not in this release.
/// </summary>
public class FindReplaceCancelTests(UiSession ui)
{
    /// <summary>One page with "alpha" on it four times (Helvetica, no font resolver needed).</summary>
    private static byte[] TextPdf()
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        const string Content = "BT /F1 12 Tf 60 700 Td (alpha alpha) Tj 0 -20 Td (alpha alpha) Tj ET";
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        Obj($"<< /Length {Content.Length} >>\nstream\n{Content}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    /// <summary>Text edits that wait, once entered, until they are cancelled.</summary>
    private sealed class StuckTextEdit : IPdfTextEditService
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<byte[]> ReplaceWordAsync(byte[] pdf, int pageIndex, PdfRect wordBounds, string newText, double fontSizePoints,
            CancellationToken ct = default) => Stuck(ct);

        public async Task<TextReplacementResult> ApplyReplacementsAsync(byte[] pdf, IReadOnlyList<TextReplacement> replacements,
            CancellationToken ct = default) => new(await Stuck(ct), replacements.Count, []);

        private async Task<byte[]> Stuck(CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("not reached");
        }
    }

    private static async Task<MainViewModel> OpenAsync(ServiceProvider services, TempFolder temp)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("alpha.pdf", TextPdf()));
        Assert.True(vm.IsDocumentLoaded);
        return vm;
    }

    /// <summary>Waits (on the UI thread, letting it run) for <paramref name="entered"/>, then cancels.</summary>
    private static async Task CancelOnce(MainViewModel vm, Task entered)
    {
        await entered.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(vm.IsBusy);
        vm.CancelCommand.Execute(null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReplaceCancelledWhileItRuns_SaysCancelled_NotReplaced_AndChangesNothing(bool all) => ui.RunAsync(async () =>
    {
        var edit = new StuckTextEdit();
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton<IPdfTextEditService>(edit);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            vm.SearchQuery = "alpha";
            vm.ReplaceText = "omega";
            if (!all) await vm.SearchCommand.ExecuteAsync(null); // a single replace needs the match it replaces
            Assert.False(vm.HasUnsavedChanges);

            var run = all ? vm.ReplaceAllCommand.ExecuteAsync(null) : vm.ReplaceCommand.ExecuteAsync(null);
            await CancelOnce(vm, edit.Entered.Task);
            await run;

            Assert.Equal("Status.Canceled", vm.StatusMessage);
            Assert.False(vm.HasUnsavedChanges);
            Assert.False(vm.UndoCommand.CanExecute(null));
        }
        finally
        {
            vm.Close();
        }
    });
}
