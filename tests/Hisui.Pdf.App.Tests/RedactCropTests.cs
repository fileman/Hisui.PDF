using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// Redaction rebuilds a page as an image of it: a page of the visible box's displayed size, upright, at 0,0. A crop
/// pending on an offset or rotated page is in the old page's raw coordinates; it is moved onto the image
/// (MainViewModel.CropOnImage, as a duplicate made an image has it), so the cropped page shows the same part of the
/// page after the redaction as before, and one undo brings back both the page and its crop.
/// </summary>
public class RedactCropTests(UiSession ui)
{
    /// <summary>One page, MediaBox offset (50,100)-(450,400), CropBox (60,110)-(440,390), turned by
    /// <paramref name="rotate"/>, painted in four colours and a dark mark, with "SECRET" written small near its middle.</summary>
    private static byte[] Painted(int rotate)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        const string paint = "1 0 0 rg 50 100 200 150 re f 0 1 0 rg 250 100 200 150 re f 0 0 1 rg 50 250 200 150 re f " +
                             "1 1 0 rg 250 250 200 150 re f 0 0 0 rg 300 300 40 30 re f 0.5 0 0.5 rg 130 170 20 60 re f " +
                             "0 0 0 rg BT /F1 6 Tf 200 262 Td (SECRET) Tj ET";
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [50 100 450 400] /CropBox [60 110 440 390] /Rotate {rotate} /Contents 4 0 R " +
            "/Resources << /Font << /F1 5 0 R >> >> >>");
        Obj($"<< /Length {paint.Length} >>\nstream\n{paint}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 0)]
    [InlineData(180, 0)]
    [InlineData(270, 0)]
    [InlineData(90, 90)] // the page's /Rotate and a turn made in the app
    public Task ACroppedPageRebuiltByRedaction_ShowsTheSamePartOfThePage(int rotate, int turn) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("painted.pdf", Painted(rotate)));
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var session = (PdfDocumentSession)typeof(MainViewModel).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            session.SetCrops([(0, new PageBox(120, 160, 380, 360))]); // raw: across every colour, off every edge
            session.Pages[0].Rotation = (PageRotation)turn;
            var pageService = services.GetRequiredService<IPdfPageService>();
            var renderer = services.GetRequiredService<IPdfRenderer>();
            var before = await renderer.RenderPageAsync(await pageService.BuildFromSessionAsync(session, ct), 0, 72, ct);

            vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>([new Regex("SECRET")]);
            vm.ChooseAsync = (_, _) => Task.FromResult(1);
            await vm.RedactPatternsCommand.ExecuteAsync(null);
            Assert.Equal("Redact.Done(1)", vm.StatusMessage);

            var after = await renderer.RenderPageAsync(await pageService.BuildFromSessionAsync(session, ct), 0, 72, ct);
            Assert.True(Math.Abs(before.Width - after.Width) <= 1 && Math.Abs(before.Height - after.Height) <= 1,
                $"before {before.Width}x{before.Height}, after {after.Width}x{after.Height}");
            var differ = new List<string>();
            for (var gx = 1; gx < 20; gx++)
                for (var gy = 1; gy < 20; gy++)
                {
                    int x = gx * before.Width / 20, y = gy * before.Height / 20;
                    var (a, b) = (Pixel(before, x, y), Pixel(after, Math.Min(x, after.Width - 1), Math.Min(y, after.Height - 1)));
                    if (Math.Abs(a.R - b.R) > 60 || Math.Abs(a.G - b.G) > 60 || Math.Abs(a.B - b.B) > 60) differ.Add($"({x},{y}) {a} vs {b}");
                }
            // A sample on a colour's edge or on the redacted word may differ: a few, never a region (a shifted crop moves
            // every colour boundary by tens of points).
            Assert.True(differ.Count <= 8, $"{differ.Count} of 361 samples differ: {string.Join("; ", differ.Take(10))}");

            await vm.UndoCommand.ExecuteAsync(null); // the redaction and the crop moved, in one step
            Assert.Equal(new PageBox(120, 160, 380, 360), session.Pages[0].Crop);
            var undone = await renderer.RenderPageAsync(await pageService.BuildFromSessionAsync(session, ct), 0, 72, ct);
            Assert.True(before.Bgra.AsSpan(0, before.Stride * before.Height).SequenceEqual(undone.Bgra.AsSpan(0, undone.Stride * undone.Height)),
                "the page renders differently after the undo");
        }
        finally { vm.Close(); }
    });

    private static (int R, int G, int B) Pixel(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }
}
