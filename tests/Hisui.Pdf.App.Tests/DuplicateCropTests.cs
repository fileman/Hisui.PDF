using System.Reflection;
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
/// A duplicate that would carry content of a page not copied is made as an image of its page: a page of the
/// visible box's displayed size, upright, at 0,0. The original's crop is in the original's raw coordinates (an offset
/// MediaBox and CropBox, a /Rotate, a turn in the session); on the image it is moved to the same part of the render, so
/// the copy shows what the original shows.
/// </summary>
public class DuplicateCropTests(UiSession ui)
{
    /// <summary>One page, MediaBox offset (50,100)-(450,400), CropBox (60,110)-(440,390), turned by
    /// <paramref name="rotate"/>, painted in four colours and a dark mark; it draws a form whose /PieceInfo reaches the
    /// second page's content (so a copy of it is made an image).</summary>
    private static byte[] Painted(int rotate)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        const string paint = "1 0 0 rg 50 100 200 150 re f 0 1 0 rg 250 100 200 150 re f 0 0 1 rg 50 250 200 150 re f " +
                             "1 1 0 rg 250 250 200 150 re f 0 0 0 rg 300 300 40 30 re f 0.5 0 0.5 rg 130 170 20 60 re f /Fm1 Do";
        const string left = "BT /F1 12 Tf 20 200 Td (Page left out) Tj ET";
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [50 100 450 400] /CropBox [60 110 440 390] /Rotate {rotate} /Contents 5 0 R " +
            "/Resources << /XObject << /Fm1 8 0 R >> >> >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
        Obj($"<< /Length {paint.Length} >>\nstream\n{paint}\nendstream");
        Obj($"<< /Length {left.Length} >>\nstream\n{left}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Obj("<< /Type /XObject /Subtype /Form /BBox [0 0 1 1] /PieceInfo << /X << /LastModified (D:20240101) /Private 6 0 R >> >> /Length 0 >>\nstream\n\nendstream");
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
    [InlineData(0, 270)]
    public Task ACroppedPageDuplicatedAsAnImage_ShowsWhatTheOriginalShows(int rotate, int turn) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("painted.pdf", Painted(rotate)));
        try
        {
            var session = (PdfDocumentSession)typeof(MainViewModel).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            session.SetCrops([(0, new PageBox(120, 160, 380, 360))]); // raw: across every colour, off every edge
            session.Pages[0].Rotation = (PageRotation)turn;
            vm.SelectedPage = vm.Pages[0];
            await vm.DuplicatePagesCommand.ExecuteAsync(null);
            Assert.Equal("Status.DuplicatedAsImages(1)", vm.StatusMessage);
            Assert.Equal(3, session.Pages.Count); // the page, its copy, the second page

            var built = await services.GetRequiredService<IPdfPageService>().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);
            var renderer = services.GetRequiredService<IPdfRenderer>();
            var original = await renderer.RenderPageAsync(built, 0, 72, TestContext.Current.CancellationToken);
            var copy = await renderer.RenderPageAsync(built, 1, 72, TestContext.Current.CancellationToken);
            Assert.True(Math.Abs(original.Width - copy.Width) <= 1 && Math.Abs(original.Height - copy.Height) <= 1,
                $"original {original.Width}x{original.Height}, copy {copy.Width}x{copy.Height}");
            var differ = new List<string>();
            for (var gx = 1; gx < 20; gx++)
                for (var gy = 1; gy < 20; gy++)
                {
                    int x = gx * original.Width / 20, y = gy * original.Height / 20;
                    var (a, b) = (Pixel(original, x, y), Pixel(copy, Math.Min(x, copy.Width - 1), Math.Min(y, copy.Height - 1)));
                    if (Math.Abs(a.R - b.R) > 60 || Math.Abs(a.G - b.G) > 60 || Math.Abs(a.B - b.B) > 60) differ.Add($"({x},{y}) {a} vs {b}");
                }
            // A sample on a colour's edge may differ (the copy is a 300 dpi render): a few, never a region.
            Assert.True(differ.Count <= 8, $"{differ.Count} of 361 samples differ: {string.Join("; ", differ.Take(10))}");
        }
        finally { vm.Close(); }
    });

    /// <summary>A cropped page whose copy is made an image is duplicated, crop moved onto the image, as one
    /// undo step (PdfDocumentSession.Duplicate takes the crops: one Snapshot). One undo leaves the document as it was:
    /// two pages, the original's crop and turn, rendered as before; nothing is left to undo but the crop set here.</summary>
    [Fact]
    public Task ACroppedDuplicateMadeAnImage_IsUndoneInOneStep() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("painted.pdf", Painted(90)));
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var session = (PdfDocumentSession)typeof(MainViewModel).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            session.SetCrops([(0, new PageBox(120, 160, 380, 360))]); // one undo step
            var pageService = services.GetRequiredService<IPdfPageService>();
            var renderer = services.GetRequiredService<IPdfRenderer>();
            var before = await renderer.RenderPageAsync(await pageService.BuildFromSessionAsync(session, ct), 0, 72, ct);

            vm.SelectedPage = vm.Pages[0];
            await vm.DuplicatePagesCommand.ExecuteAsync(null);
            Assert.Equal("Status.DuplicatedAsImages(1)", vm.StatusMessage);
            Assert.Equal(3, session.Pages.Count);
            Assert.NotNull(session.Pages[1].Crop); // the copy is an image, cropped

            await vm.UndoCommand.ExecuteAsync(null);
            Assert.Equal(2, session.Pages.Count);
            Assert.Equal(2, vm.Pages.Count);
            Assert.Equal(new PageBox(120, 160, 380, 360), session.Pages[0].Crop);
            var after = await renderer.RenderPageAsync(await pageService.BuildFromSessionAsync(session, ct), 0, 72, ct);
            Assert.True(before.Bgra.AsSpan(0, before.Stride * before.Height).SequenceEqual(after.Bgra.AsSpan(0, after.Stride * after.Height)),
                "the page renders differently after the undo");

            await vm.UndoCommand.ExecuteAsync(null); // the crop set above
            Assert.Null(session.Pages[0].Crop);
            Assert.False(session.CanUndo);
        }
        finally { vm.Close(); }
    });

    /// <summary>The status counts every copy made an image. Pages one and two are copied; page one's form
    /// reaches page three's content (/PieceInfo), so its copy is made an image; page two's form shares a private
    /// dictionary with page one's (not page three's), so once page one's copy is an image, redaction makes page two's
    /// copy one too (a second round). Both are counted.</summary>
    [Fact]
    public Task CopiesMadeImagesInALaterRound_AreCounted() => ui.RunAsync(async () =>
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        void Stream(string dict, string data) => Obj($"<< {dict} /Length {data.Length} >>\nstream\n{data}\nendstream");
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 9 0 R >> /XObject << /Fm1 10 0 R >> >> >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 9 0 R >> /XObject << /Fm2 11 0 R >> >> >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 8 0 R /Resources << /Font << /F1 9 0 R >> >> >>");
        Stream("", "BT /F1 12 Tf 20 200 Td (Page one) Tj ET /Fm1 Do");
        Stream("", "BT /F1 12 Tf 20 200 Td (Page two) Tj ET /Fm2 Do");
        Stream("", "BT /F1 12 Tf 20 200 Td (Page left out) Tj ET");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 1 1] /HisuiPrivate 12 0 R /PieceInfo << /X << /LastModified (D:20240101) /Private 8 0 R >> >>", "");
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 1 1] /HisuiPrivate 12 0 R", "");
        Obj("<< /Marker 1 >>");
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("three.pdf", Encoding.Latin1.GetBytes(sb.ToString())));
        try
        {
            vm.SelectedPage = vm.Pages[0];
            vm.SetPageSelection([vm.Pages[0], vm.Pages[1]]);
            await vm.DuplicatePagesCommand.ExecuteAsync(null);
            Assert.Equal(5, vm.Pages.Count);
            Assert.Equal("Status.DuplicatedAsImages(2)", vm.StatusMessage);
        }
        finally { vm.Close(); }
    });

    private static (int R, int G, int B) Pixel(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }
}
