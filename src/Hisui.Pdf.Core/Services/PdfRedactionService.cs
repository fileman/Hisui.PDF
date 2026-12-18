using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Secure redaction via rasterisation: each affected page is rendered to a high-DPI PNG by PDFium,
/// black filled rectangles are drawn over the sensitive regions with SkiaSharp, and the page is
/// replaced in the output PDF with the processed image — removing all underlying vector/text content.
/// </summary>
internal sealed class PdfRedactionService : IPdfRedactionService
{
    private readonly IPdfRenderer _renderer;

    public PdfRedactionService(IPdfRenderer renderer) => _renderer = renderer;

    public async Task<byte[]> RedactAsync(
        byte[] pdf,
        IReadOnlyList<(int PageIndex, PdfRect Rect)> regions,
        int renderDpi = 300,
        CancellationToken ct = default,
        ISet<int>? imagePages = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(renderDpi);

        if (regions.Count == 0) return pdf;

        // Group rectangles by page index and validate.
        var byPage = regions
            .GroupBy(r => r.PageIndex)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PdfRect>)g.Select(r => r.Rect).ToList());

        var pageCount = await _renderer.GetPageCountAsync(pdf, ct);
        foreach (var idx in byPage.Keys)
        {
            if ((uint)idx >= (uint)pageCount)
                throw new ArgumentOutOfRangeException(nameof(regions),
                    $"Page index {idx} is out of range (0..{pageCount - 1}).");
        }

        // Render each affected page and burn black rectangles.
        var processedImages = new Dictionary<int, byte[]>(byPage.Count);
        foreach (var (pageIdx, rects) in byPage)
        {
            ct.ThrowIfCancellationRequested();
            var pngBytes = await _renderer.RenderPageToPngAsync(pdf, pageIdx, renderDpi, ct);
            processedImages[pageIdx] = BurnRegions(pngBytes, rects);
        }

        // Build the output PDF: copy unchanged pages, replace redacted pages with image pages. A kept page that would bring
        // along resources it shares with a redacted page and may not draw (what it draws can't be told) is rebuilt from
        // its render too, without boxes. Each round only adds pages; from MaxRasteriseRounds on, every such page goes at once.
        for (var round = 1; ; round++)
        {
            var (output, alsoRasterise) = await Task.Run(() => BuildRedactedPdf(pdf, processedImages, ct), ct);
            if (output is not null)
            {
                imagePages?.UnionWith(processedImages.Keys);
                return output;
            }
            foreach (var pageIdx in round < MaxRasteriseRounds ? alsoRasterise.Leaky : alsoRasterise.Undetermined)
            {
                ct.ThrowIfCancellationRequested();
                if (!processedImages.ContainsKey(pageIdx))
                    processedImages[pageIdx] = await _renderer.RenderPageToPngAsync(pdf, pageIdx, renderDpi, ct);
            }
        }
    }

    /// <summary>Rounds in which only the kept pages found leaking are rebuilt from their render (rebuilding one may make
    /// another leak, through what they shared); after them, every kept page with resources it may not draw is.</summary>
    private const int MaxRasteriseRounds = 3;

    private static byte[] BurnRegions(byte[] pngBytes, IReadOnlyList<PdfRect> rects)
    {
        using var bitmap = SKBitmap.Decode(pngBytes)
            ?? throw new InvalidOperationException("Failed to decode rendered page PNG.");
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill };

        foreach (var rect in rects)
        {
            canvas.DrawRect(
                SKRect.Create(
                    (float)(rect.Left * bitmap.Width),
                    (float)(rect.Top * bitmap.Height),
                    (float)(rect.Width * bitmap.Width),
                    (float)(rect.Height * bitmap.Height)),
                paint);
        }

        canvas.Flush();
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>The redacted file, or (null and) the kept pages to rebuild from their render first: those whose import
    /// would bring along something a redacted page reaches (<see cref="PageImport.Cut.LeakyPages"/>), and every kept page
    /// whose resources could not all be pruned to what it draws.</summary>
    private static (byte[]? Pdf, (IReadOnlyCollection<int> Leaky, IReadOnlyCollection<int> Undetermined) AlsoRasterise) BuildRedactedPdf(
        byte[] originalPdf,
        Dictionary<int, byte[]> processedImages,
        CancellationToken ct)
    {
        // PDFium's own save of the file, read by PDFsharp (the pages and objects PDFium renders from).
        using var sourceDoc = UnreliableRead.OpenAsPdfiumReads(originalPdf, PdfDocumentOpenMode.Import, ct);
        using var outputDoc = new PdfDocument();

        // A kept page must not bring a redacted page's original back into the file (page import copies all a page
        // reaches): its links are re-pointed at the output pages afterwards, every other path to a redacted page is cut,
        // and the resources it shares with one are pruned to what it draws.
        var kept = Enumerable.Range(0, sourceDoc.PageCount).Where(i => !processedImages.ContainsKey(i)).ToList();
        var links = kept.ToDictionary(i => i, i => PageImport.DetachInternalLinks(sourceDoc, sourceDoc.Pages[i]));
        // Application private data (/PieceInfo: e.g. every artboard's text) is never drawn: cut rather than checked.
        using var cut = PageImport.CutPathsToPagesLeftOut(sourceDoc, kept, ct, dropPrivateData: true);
        if (cut.LeakyPages.Count > 0) return (null, (cut.LeakyPages, cut.UndeterminedPages));
        // Optional content: the source's configuration, for the groups the kept pages hold (page import drops it).
        var layers = new PageImport.OptionalContentCarrier();
        using var mark = layers.Mark(sourceDoc, cut, ct);

        for (var i = 0; i < sourceDoc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (!processedImages.TryGetValue(i, out var pngBytes))
            {
                outputDoc.AddPage(sourceDoc.Pages[i]);
                continue;
            }

            // Replace page with the rasterised (text-free) image.
            var srcPage = sourceDoc.Pages[i];
            var newPage = outputDoc.AddPage();
            // The image is the page as PDFium renders it (CropBox ∩ MediaBox, /Rotate applied): the new page is that box,
            // upright, so the image fills it unstretched (MainViewModel.CropOnImage relies on it for a duplicate made an image).
            var geometry = PdfPageService.GeometryOf(srcPage);
            var (visualWidth, visualHeight) = PageCrop.DisplayedSize(geometry.VisibleBox, geometry.Rotate);
            newPage.Width = XUnit.FromPoint(visualWidth);
            newPage.Height = XUnit.FromPoint(visualHeight);

            using var gfx = XGraphics.FromPdfPage(newPage);
            using var imgStream = new MemoryStream(pngBytes);
            var xImg = XImage.FromStream(imgStream);
            try
            {
                gfx.DrawImage(xImg, new XRect(0, 0, newPage.Width.Point, newPage.Height.Point));
            }
            finally
            {
                xImg.Dispose();
            }
        }

        // The output keeps the page order: a link goes to the page now at its target's place (the rebuilt one included).
        foreach (var (pageIndex, pageLinks) in links)
            foreach (var (annot, target) in pageLinks)
                if ((uint)target < (uint)outputDoc.PageCount &&
                    outputDoc.Pages[pageIndex].Elements.GetArray("/Annots") is { } annots && annot < annots.Elements.Count &&
                    OutlineIO.Resolve(annots.Elements[annot]) is PdfDictionary link)
                    link.Elements["/Dest"] = new PdfArray(outputDoc, outputDoc.Pages[target].Reference!, new PdfName("/Fit"));

        layers.Carry(outputDoc);
        // Page import carries the kept pages' widgets but not the catalog's /AcroForm (#84): without it they would show
        // but no longer be fillable.
        AcroFormRestorer.Restore(outputDoc);
        using var output = new MemoryStream();
        outputDoc.SaveStamped(output);
        return (output.ToArray(), ([], []));
    }
}
