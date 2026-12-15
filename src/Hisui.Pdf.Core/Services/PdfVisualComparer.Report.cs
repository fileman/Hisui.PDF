using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using SkiaSharp;

namespace Hisui.Pdf.Core.Services;

/// <summary>The comparison report: summary page(s), then one landscape page per difference with the two page images side
/// by side (JPEG at <see cref="ReportDpi"/> DPI) and the changed areas highlighted. Written with PDFsharp, which keeps the
/// images until the save: at most <see cref="IPdfVisualComparer.MaxReportPages"/> difference pages bound that memory.</summary>
internal sealed partial class PdfVisualComparer
{
    internal const int ReportDpi = 90;
    private const int ReportJpegQuality = 70;
    private const long MaxReportPixels = 2_000_000;

    private const double PortraitWidth = 595.276, PortraitHeight = 841.89;
    private const double Margin = 36;

    private static readonly XColor Highlight = XColor.FromArgb(70, 230, 30, 30);
    private static readonly XPen HighlightPen = new(XColor.FromArgb(255, 210, 20, 20), 0.8);
    private static readonly XPen FramePen = new(XColor.FromArgb(255, 170, 170, 170), 0.5);

    public Task WriteReportAsync(byte[] older, byte[] newer, IReadOnlyList<PageComparison> differences, VisualCompareReportText text,
        Stream output, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(older);
        ArgumentNullException.ThrowIfNull(newer);
        ArgumentNullException.ThrowIfNull(differences);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(output);

        return Task.Run(async () =>
        {
            GlobalFontSettings.FontResolver ??= new BundledFontResolver();
            using var doc = new PdfDocument();
            doc.Info.Title = text.Title;
            var shown = Math.Min(differences.Count, IPdfVisualComparer.MaxReportPages);
            var buffers = new RenderBuffers();
            WriteSummary(doc, differences, shown, text);
            for (var k = 0; k < shown; k++)
            {
                ct.ThrowIfCancellationRequested();
                await WriteDifferencePageAsync(doc, older, newer, differences[k], text, buffers, ct).ConfigureAwait(false);
                progress?.Report(k + 1);
            }
            ct.ThrowIfCancellationRequested();
            doc.SaveStamped(output);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    private static void WriteSummary(PdfDocument doc, IReadOnlyList<PageComparison> differences, int shown, VisualCompareReportText text)
    {
        var title = new XFont("Arial", 16, XFontStyleEx.Bold);
        var body = new XFont("Arial", 10);
        var item = new XFont("Arial", 9);
        var width = PortraitWidth - 2 * Margin;

        PdfPage? page = null;
        XGraphics? gfx = null;
        var y = 0.0;
        void NewPage()
        {
            gfx?.Dispose();
            page = doc.AddPage();
            page.Width = XUnit.FromPoint(PortraitWidth);
            page.Height = XUnit.FromPoint(PortraitHeight);
            gfx = XGraphics.FromPdfPage(page);
            y = Margin;
        }
        void Line(string line, XFont font, double after = 0)
        {
            // Wrapped up front: a page break below disposes the graphics the measuring used.
            foreach (var wrapped in Wrap(gfx!, line, font, width).ToList())
            {
                var height = font.Size * 1.35;
                if (y + height > PortraitHeight - Margin) NewPage();
                gfx!.DrawString(wrapped, font, XBrushes.Black, new XRect(Margin, y, width, height), XStringFormats.TopLeft);
                y += height;
            }
            y += after;
        }

        NewPage();
        Line(text.Title, title, 8);
        foreach (var s in text.SummaryLines) Line(s, body);
        y += 10;
        foreach (var d in differences) Line("•  " + text.Caption(d), item);
        if (shown < differences.Count) { y += 8; Line(string.Format(text.MoreNotShown, differences.Count - shown), body); }
        gfx?.Dispose();
    }

    private async Task WriteDifferencePageAsync(PdfDocument doc, byte[] older, byte[] newer, PageComparison d,
        VisualCompareReportText text, RenderBuffers buffers, CancellationToken ct)
    {
        // Rendered (into one reused buffer) and encoded before the page is opened for drawing.
        var olderJpeg = d.OlderIndex is { } i ? await ReportImageAsync(older, i, d.OlderSize, buffers, ct).ConfigureAwait(false) : null;
        var newerJpeg = d.NewerIndex is { } j ? await ReportImageAsync(newer, j, d.NewerSize, buffers, ct).ConfigureAwait(false) : null;

        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(PortraitHeight); // landscape
        page.Height = XUnit.FromPoint(PortraitWidth);
        var (pageW, pageH) = (PortraitHeight, PortraitWidth);
        using var gfx = XGraphics.FromPdfPage(page);
        var heading = new XFont("Arial", 12, XFontStyleEx.Bold);
        var small = new XFont("Arial", 9);
        var label = new XFont("Arial", 9, XFontStyleEx.Bold);
        var width = pageW - 2 * Margin;

        var y = Margin - 8;
        gfx.DrawString(Fit(gfx, text.Caption(d), heading, width), heading, XBrushes.Black, new XRect(Margin, y, width, 16), XStringFormats.TopLeft);
        y += 18;
        foreach (var line in text.Details(d).Take(4))
        {
            gfx.DrawString(Fit(gfx, line, small, width), small, XBrushes.Black, new XRect(Margin, y, width, 12), XStringFormats.TopLeft);
            y += 12;
        }
        y += 4;

        var slotW = (width - Margin / 2) / 2;
        var slotH = pageH - Margin - y - 14;
        var union = (W: Math.Max(d.OlderSize?.Width ?? 0, d.NewerSize?.Width ?? 0), H: Math.Max(d.OlderSize?.Height ?? 0, d.NewerSize?.Height ?? 0));
        if (!(union.W > 0 && union.H > 0)) union = (PortraitWidth, PortraitHeight);
        var scale = Math.Min(slotW / union.W, slotH / union.H);

        DrawSide(Margin, text.OlderLabel, d.OlderIndex, d.OlderSize, olderJpeg, text.NotInOlder);
        DrawSide(Margin + slotW + Margin / 2, text.NewerLabel, d.NewerIndex, d.NewerSize, newerJpeg, text.NotInNewer);

        void DrawSide(double x, string caption, int? index, PdfPageSize? size, byte[]? jpeg, string missing)
        {
            var top = y + 14;
            var name = index is { } p ? $"{caption} — {p + 1}" : caption;
            gfx.DrawString(Fit(gfx, name, label, slotW), label, XBrushes.Black, new XRect(x, y, slotW, 12), XStringFormats.TopLeft);
            var frame = new XRect(x, top, union.W * scale, union.H * scale);
            gfx.DrawRectangle(FramePen, frame);
            if (index is null || size is null)
            {
                gfx.DrawString(missing, small, XBrushes.Gray, frame, XStringFormats.Center);
                return;
            }
            if (jpeg is not null)
            {
                using var stream = new MemoryStream(jpeg);
                using var image = XImage.FromStream(stream);
                gfx.DrawImage(image, new XRect(x, top, size.Value.Width * scale, size.Value.Height * scale));
            }
            var brush = new XSolidBrush(Highlight);
            foreach (var r in d.Regions)
                gfx.DrawRectangle(HighlightPen, brush, new XRect(x + r.Left * scale, top + r.Top * scale, r.Width * scale, r.Height * scale));
        }
    }

    /// <summary>The page (of <paramref name="size"/>, as the comparison read it: no page sizes are read again) as a JPEG
    /// at <see cref="ReportDpi"/> DPI or lower (within <see cref="MaxReportPixels"/>); null when its size is not usable or it
    /// can't be rendered (the slot then shows an empty frame: the difference's details say why).</summary>
    private async Task<byte[]?> ReportImageAsync(byte[] pdf, int pageIndex, PdfPageSize? size, RenderBuffers buffers, CancellationToken ct)
    {
        if (size is not { } s) return null;
        var scale = ScaleFor(s.Width, s.Height, ReportDpi, MaxReportPixels);
        if (scale == 0) return null;
        try
        {
            var page = await rasterizer.RenderPageIntoAsync(pdf, pageIndex, scale, MaxReportPixels, buffers.Older, ct).ConfigureAwait(false);
            buffers.Older = page.Bgra;
            return EncodeJpeg(page);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static byte[] EncodeJpeg(RenderedPage page)
    {
        var info = new SKImageInfo(page.Width, page.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        unsafe
        {
            fixed (byte* pixels = page.Bgra)
            {
                using var pixmap = new SKPixmap(info, (IntPtr)pixels, page.Stride);
                using var data = pixmap.Encode(SKEncodedImageFormat.Jpeg, ReportJpegQuality);
                return data?.ToArray() ?? throw new InvalidOperationException("The page could not be encoded as JPEG.");
            }
        }
    }

    /// <summary><paramref name="s"/> cut to <paramref name="width"/> with an ellipsis.</summary>
    private static string Fit(XGraphics gfx, string s, XFont font, double width)
    {
        if (gfx.MeasureString(s, font).Width <= width) return s;
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (gfx.MeasureString(s[..mid] + "…", font).Width <= width) lo = mid; else hi = mid - 1;
        }
        return s[..lo] + "…";
    }

    /// <summary><paramref name="s"/> broken into lines no wider than <paramref name="width"/> (at spaces; a word longer
    /// than a line is cut).</summary>
    private static IEnumerable<string> Wrap(XGraphics gfx, string s, XFont font, double width)
    {
        var line = "";
        foreach (var word in s.Split(' '))
        {
            var candidate = line.Length == 0 ? word : line + " " + word;
            if (gfx.MeasureString(candidate, font).Width <= width) { line = candidate; continue; }
            if (line.Length > 0) yield return line;
            line = word;
            while (line.Length > 1 && gfx.MeasureString(line, font).Width > width)
            {
                var cut = Fit(gfx, line, font, width);
                var keep = Math.Max(1, cut.Length - 1); // without the ellipsis
                yield return line[..keep];
                line = line[keep..];
            }
        }
        if (line.Length > 0) yield return line;
    }
}
