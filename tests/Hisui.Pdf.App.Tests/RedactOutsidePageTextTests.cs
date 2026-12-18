using System.Text;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>#83: find and redact searches the page text only; matches in comments (and fields, links, attachments) are
/// told, so "no matches" is not taken for "nothing left".</summary>
public class RedactOutsidePageTextTests(UiSession ui)
{
    /// <summary>One page showing <paramref name="pageText"/>, with a sticky note whose text is <paramref name="note"/>.</summary>
    private static byte[] Pdf(string pageText, string note)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        var content = $"BT /F1 12 Tf 20 200 Td ({pageText}) Tj ET";
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> /Annots [6 0 R] >>");
        Obj($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Obj($"<< /Type /Annot /Subtype /Text /Rect [10 10 30 30] /Contents ({note}) >>");
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static async Task<(MainViewModel Vm, List<string> Asked)> OpenAsync(ServiceProvider services, TempFolder temp, byte[] pdf)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("doc.pdf", pdf));
        Assert.True(vm.IsDocumentLoaded);
        var asked = new List<string>();
        vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<System.Text.RegularExpressions.Regex>?>([RedactionPatterns.Builtin["Email"]]);
        vm.ChooseAsync = (message, _) => { asked.Add(message); return Task.FromResult(0); }; // cancel
        return (vm, asked);
    }

    [Fact]
    public Task NoMatchOnThePages_ButOneInAComment_IsTold() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var (vm, asked) = await OpenAsync(services, temp, Pdf("Nothing to see", "mail ada@example.com"));
        try
        {
            await vm.RedactPatternsCommand.ExecuteAsync(null);
            var message = Assert.Single(asked);
            Assert.StartsWith("Redact.NoneFoundOnPages", message, StringComparison.Ordinal);
            Assert.Contains("Redact.Outside(Redact.Outside.Comments(1))", message, StringComparison.Ordinal);
            Assert.Equal("Redact.NoneFound", vm.StatusMessage);
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task MatchesOnThePageAndInAComment_TheConfirmationSaysTheCommentIsNotRedacted() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var (vm, asked) = await OpenAsync(services, temp, Pdf("Write to bob@example.com", "or ada@example.com"));
        try
        {
            await vm.RedactPatternsCommand.ExecuteAsync(null);
            var message = Assert.Single(asked);
            Assert.StartsWith("Redact.Confirm(1|1)", message, StringComparison.Ordinal);
            Assert.EndsWith("Redact.Outside(Redact.Outside.Comments(1))", message, StringComparison.Ordinal);
            Assert.False(vm.HasUnsavedChanges); // cancelled: nothing redacted
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task NothingAnywhere_SaysNoMatches_WithoutAsking() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var (vm, asked) = await OpenAsync(services, temp, Pdf("Nothing to see", "nothing either"));
        try
        {
            await vm.RedactPatternsCommand.ExecuteAsync(null);
            Assert.Empty(asked);
            Assert.Equal("Redact.NoneFound", vm.StatusMessage);
        }
        finally { vm.Close(); }
    });
}
