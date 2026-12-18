using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Native;
using PdfSharp.Pdf;

namespace Hisui.Pdf.Core.Services;

internal sealed partial class PdfObjectEditService
{
    /// <summary>A page object as PDFium lists it (page level only).</summary>
    private sealed record PdfiumObject(
        int Index, int Type, PdfPageBox Bounds, bool HasBounds, PdfMatrix Matrix, bool HasMatrix,
        int PixelWidth, int PixelHeight, string? Text, long TextHash, bool Invisible, int FormChildren)
    {
        public static PdfiumObject Unreadable(int index) => new(index, 0, default, false, PdfMatrix.Identity, false, 0, 0, null, 0, false, 0);
    }

    /// <summary>What PDFium reads of the document and of one page, under one hold of the gate.</summary>
    private sealed record Inventory(PdfObjectEditStatus Status, string? Detail, int PageIndex)
    {
        public (double Width, double Height)[] PageSizes { get; init; } = [];
        public int SignatureCount { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
        public PdfMatrix PageToDisplay { get; init; } = PdfMatrix.Identity;
        /// <summary>The visible page (crop box) in page space.</summary>
        public PdfPageBox Visible { get; init; }
        public int TotalObjectCount { get; init; }
        public List<PdfiumObject> Objects { get; init; } = [];
    }

    /// <summary>A listed object, with the drawing that is proven to draw it (or why there is none).</summary>
    private sealed record Classified(PdfPageObject Object, PageContentWalker.Draw? Draw, PdfMatrix Pre, PdfObjectEditStatus? RefusalStatus);

    /// <summary>A page's listed objects, its drawings and its content.</summary>
    private sealed record PageClassification(List<Classified> Objects, PageContentWalker.Result Walk, PageContent Content);

    /// <summary>An edit or listing refused deep in the work (limits, unreadable structure), with its status.</summary>
    private sealed class RefusalException(PdfObjectEditStatus status, string detail) : Exception(detail)
    {
        public PdfObjectEditStatus Status { get; } = status;
    }

    private Inventory ReadInventory(byte[] pdf, int pageIndex, CancellationToken ct)
    {
        try
        {
            return _renderer.WithDocument(pdf, (doc, count) => ReadInventory(doc, count, pageIndex, ct));
        }
        catch (InvalidOperationException)
        {
            // PDFium does not open it: tell a password apart from damage.
            var check = PdfiumRenderer.CheckPassword(pdf, null);
            return check == PdfiumRenderer.PasswordCheck.PasswordRefused
                ? new Inventory(PdfObjectEditStatus.Encrypted, "the document needs a password", pageIndex)
                : new Inventory(PdfObjectEditStatus.DocumentUnreadable, "PDFium cannot read the document", pageIndex);
        }
    }

    /// <summary>Caller holds the PDFium gate (inside <see cref="IPdfiumDocumentHost.WithDocument{T}"/>).</summary>
    private static Inventory ReadInventory(IntPtr doc, int pageCount, int pageIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var signatures = Math.Max(0, PdfiumNative.FPDF_GetSignatureCount(doc));
        if (PdfiumNative.FPDF_GetSecurityHandlerRevision(doc) != -1)
            return new Inventory(PdfObjectEditStatus.Encrypted, "the document is encrypted", pageIndex) { SignatureCount = signatures };
        if ((uint)pageIndex >= (uint)pageCount)
            return new Inventory(PdfObjectEditStatus.PageUnavailable, $"no page {pageIndex}", pageIndex) { SignatureCount = signatures };

        var sizes = new (double, double)[pageCount];
        for (var i = 0; i < pageCount; i++)
            sizes[i] = PdfiumNative.FPDF_GetPageSizeByIndexF(doc, i, out var size) != 0 ? (size.Width, size.Height) : (double.NaN, double.NaN);

        var page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero)
            return new Inventory(PdfObjectEditStatus.PageUnavailable, $"PDFium cannot load page {pageIndex}", pageIndex) { SignatureCount = signatures };
        var textPage = IntPtr.Zero;
        try
        {
            double width = PdfiumNative.FPDF_GetPageWidthF(page), height = PdfiumNative.FPDF_GetPageHeightF(page);
            if (!(double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0))
                return new Inventory(PdfObjectEditStatus.PageUnavailable, "the page has no usable size", pageIndex) { SignatureCount = signatures };
            var toDisplay = PageToDisplay(page, width, height);
            // What shows: the rendered page (the crop box) mapped back to page space.
            var visible = toDisplay.Inverse() is { } back ? new PdfPageBox(0, 0, width, height).Transformed(back) : new PdfPageBox(0, 0, width, height);

            var total = Math.Max(0, PdfiumNative.FPDFPage_CountObjects(page));
            var listed = Math.Min(total, PdfPageObjects.MaxListedObjects);
            var objects = new List<PdfiumObject>(listed);
            var textObjects = new Dictionary<IntPtr, int>();
            for (var i = 0; i < listed; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                var obj = PdfiumNative.FPDFPage_GetObject(page, i);
                if (obj == IntPtr.Zero)
                {
                    objects.Add(PdfiumObject.Unreadable(i));
                    continue;
                }
                var type = PdfiumNative.FPDFPageObj_GetType(obj);
                var hasBounds = PdfiumNative.FPDFPageObj_GetBounds(obj, out var l, out var b, out var r, out var t) != 0
                                && float.IsFinite(l) && float.IsFinite(b) && float.IsFinite(r) && float.IsFinite(t);
                var bounds = hasBounds ? new PdfPageBox(l, b, r, t) : default;
                var hasMatrix = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var fm) != 0
                                && float.IsFinite(fm.A) && float.IsFinite(fm.B) && float.IsFinite(fm.C) && float.IsFinite(fm.D)
                                && float.IsFinite(fm.E) && float.IsFinite(fm.F);
                var matrix = hasMatrix ? new PdfMatrix(fm.A, fm.B, fm.C, fm.D, fm.E, fm.F) : PdfMatrix.Identity;
                int pw = 0, ph = 0, children = 0;
                var invisible = false;
                switch (type)
                {
                    case PdfiumNative.PageObjImage:
                        if (PdfiumNative.FPDFImageObj_GetImagePixelSize(obj, out var uw, out var uh) != 0)
                            (pw, ph) = ((int)Math.Min(uw, int.MaxValue), (int)Math.Min(uh, int.MaxValue));
                        break;
                    case PdfiumNative.PageObjForm:
                        children = Math.Max(0, PdfiumNative.FPDFFormObj_CountObjects(obj));
                        break;
                    case PdfiumNative.PageObjText:
                        textObjects[obj] = i;
                        invisible = PdfiumNative.FPDFTextObj_GetTextRenderMode(obj) == PdfiumNative.TextRenderModeInvisible;
                        break;
                }
                objects.Add(new PdfiumObject(i, type, bounds, hasBounds, matrix, hasMatrix, pw, ph, null, 0, invisible, children));
            }

            if (textObjects.Count > 0)
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage != IntPtr.Zero) ReadTexts(textPage, textObjects, objects, ct);
            }

            return new Inventory(PdfObjectEditStatus.Ok, null, pageIndex)
            {
                PageSizes = sizes, SignatureCount = signatures, Width = width, Height = height, PageToDisplay = toDisplay,
                Visible = visible, TotalObjectCount = total, Objects = objects,
            };
        }
        finally
        {
            if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>
    /// Page space → rendered page in points (crop box offset, /Rotate, y flipped). FPDF_PageToDevice only yields integers,
    /// so it is sampled at <c>scale</c> device units per point over a 1000 pt span (as <see cref="PdfTextExtractor"/> does).
    /// </summary>
    private static PdfMatrix PageToDisplay(IntPtr page, double width, double height)
    {
        var scale = Math.Max(width, height) * 1000 < int.MaxValue / 2 ? 1000 : 10;
        int sizeX = (int)Math.Round(width * scale), sizeY = (int)Math.Round(height * scale);
        PdfiumNative.FPDF_PageToDevice(page, 0, 0, sizeX, sizeY, 0, 0, 0, out var ox, out var oy);
        PdfiumNative.FPDF_PageToDevice(page, 0, 0, sizeX, sizeY, 0, 1000, 0, out var xx, out var xy);
        PdfiumNative.FPDF_PageToDevice(page, 0, 0, sizeX, sizeY, 0, 0, 1000, out var yx, out var yy);
        return new PdfMatrix(
            (xx - ox) / (1000.0 * scale), (xy - oy) / (1000.0 * scale),
            (yx - ox) / (1000.0 * scale), (yy - oy) / (1000.0 * scale),
            ox / (double)scale, oy / (double)scale);
    }

    /// <summary>
    /// Every listed text object's text (the first <see cref="PdfPageObjects.MaxTextLength"/> characters) and a hash of all
    /// of it, in one pass over the page's characters: asking PDFium object by object scans the whole page each time.
    /// </summary>
    private static void ReadTexts(IntPtr textPage, Dictionary<IntPtr, int> textObjects, List<PdfiumObject> objects, CancellationToken ct)
    {
        var texts = new Dictionary<int, (StringBuilder Text, long Hash)>(textObjects.Count);
        var count = Math.Max(0, PdfiumNative.FPDFText_CountChars(textPage));
        Span<char> pair = stackalloc char[2];
        for (var c = 0; c < count; c++)
        {
            if ((c & 4095) == 0) ct.ThrowIfCancellationRequested();
            var owner = PdfiumNative.FPDFText_GetTextObject(textPage, c);
            if (owner == IntPtr.Zero || !textObjects.TryGetValue(owner, out var index)) continue;
            var unicode = PdfiumNative.FPDFText_GetUnicode(textPage, c);
            var units = Rune.TryCreate(unicode, out var rune) ? rune.EncodeToUtf16(pair) : 0;
            if (!texts.TryGetValue(index, out var entry)) entry = (new StringBuilder(), unchecked((long)14695981039346656037UL));
            for (var u = 0; u < units; u++)
            {
                entry.Hash = unchecked((entry.Hash ^ pair[u]) * 1099511628211L);
                if (entry.Text.Length < PdfPageObjects.MaxTextLength) entry.Text.Append(pair[u]);
            }
            texts[index] = entry;
        }
        foreach (var index in textObjects.Values)
            objects[index] = texts.TryGetValue(index, out var entry)
                ? objects[index] with { Text = entry.Text.ToString(), TextHash = entry.Hash }
                : objects[index] with { Text = "", TextHash = 0 };
    }

    // ── classification ───────────────────────────────────────────────────────

    /// <summary>Most (image or form object × drawing) pairs compared on one page.</summary>
    private const long MaxMatchPairs = 50_000_000;

    /// <summary>
    /// The page's listed objects with their kind, the edits each takes and, for images and forms, the one drawing
    /// (<see cref="PageContentWalker.Draw"/>) that draws it. Throws <see cref="RefusalException"/> past the work limits.
    /// </summary>
    private static PageClassification Classify(Inventory inventory, PdfPage page, CancellationToken ct)
    {
        var content = LoadContent(page, ct);
        var resources = EffectiveResources(page);
        var states = Resolve(resources?.Elements["/ExtGState"]) as PdfDictionary;
        var colorSpaces = Resolve(resources?.Elements["/ColorSpace"]) as PdfDictionary;
        var walk = PageContentWalker.Walk(content.Bytes, name => SoftMaskOf(states, name), ct, name => ColorSpaceComponents(colorSpaces, name))
                   ?? throw new RefusalException(PdfObjectEditStatus.TooComplex, "the page's content is past the work limits");
        var draws = walk.Draws;
        var xobjects = Resolve(resources?.Elements["/XObject"]) as PdfDictionary;
        var infos = draws.Select(d => d.Kind == PageContentWalker.DrawKind.Inline ? XInfo.Inline : XInfo.Of(xobjects, d.Name)).ToList();

        var drawable = inventory.Objects.Where(o => o.Type is PdfiumNative.PageObjImage or PdfiumNative.PageObjForm).ToList();
        if ((long)drawable.Count * draws.Count > MaxMatchPairs)
            throw new RefusalException(PdfObjectEditStatus.TooComplex, "the page's content is past the work limits");

        // Every (object, drawing) match, and how many objects match each drawing.
        var matches = new Dictionary<int, List<(int Draw, PdfMatrix Pre)>>();
        var claims = new int[draws.Count];
        foreach (var o in drawable)
        {
            ct.ThrowIfCancellationRequested();
            var list = new List<(int, PdfMatrix)>();
            for (var d = 0; d < draws.Count; d++)
                if (Matches(o, draws[d], infos[d]) is { } pre)
                {
                    list.Add((d, pre));
                    claims[d]++;
                }
            matches[o.Index] = list;
        }

        var truncated = inventory.TotalObjectCount > inventory.Objects.Count;
        var result = new List<Classified>(inventory.Objects.Count);
        foreach (var o in inventory.Objects)
        {
            PdfPageObjectKind kind;
            var edits = PdfObjectEdits.None;
            string? reason = null;
            PdfObjectEditStatus? refusal = null;
            PageContentWalker.Draw? draw = null;
            PageContentWalker.Draw? drawnBy = null;
            var pre = PdfMatrix.Identity;
            switch (o.Type)
            {
                case PdfiumNative.PageObjText:
                    kind = PdfPageObjectKind.Text;
                    if (!o.HasBounds) reason = "the text has no bounds";
                    else if (walk.PageProblem is { } textProblem)
                    {
                        // The text remover reads the same content: where PDFium may read it otherwise, so may it.
                        reason = textProblem;
                        refusal = PdfObjectEditStatus.TextNotRemovable;
                    }
                    else edits = PdfObjectEdits.Delete;
                    break;
                case PdfiumNative.PageObjImage or PdfiumNative.PageObjForm:
                {
                    kind = o.Type == PdfiumNative.PageObjImage ? PdfPageObjectKind.Image : PdfPageObjectKind.Form;
                    var found = matches[o.Index];
                    if (found.Count == 1) drawnBy = draws[found[0].Draw];
                    if (found.Count == 1 && draws[found[0].Draw].Kind == PageContentWalker.DrawKind.Inline)
                    {
                        kind = PdfPageObjectKind.InlineImage;
                        reason = "an inline image is not editable";
                    }
                    else if (found.Count == 0)
                    {
                        reason = "the operator that draws it was not found at page level";
                        refusal = PdfObjectEditStatus.AmbiguousTarget;
                    }
                    else if (found.Count > 1 || claims[found[0].Draw] > 1)
                    {
                        reason = "more than one operator could draw it (the same object drawn the same way twice)";
                        refusal = PdfObjectEditStatus.AmbiguousTarget;
                    }
                    else if ((draws[found[0].Draw].Problem ?? walk.PageProblem) is { } problem)
                    {
                        reason = problem;
                        refusal = PdfObjectEditStatus.AmbiguousTarget;
                    }
                    else if (!o.HasBounds || !o.HasMatrix || o.Matrix.Inverse() is null)
                    {
                        reason = "it has no usable bounds or matrix";
                    }
                    else
                    {
                        (draw, pre) = (draws[found[0].Draw], found[0].Pre);
                        edits = PdfObjectEdits.Transform | PdfObjectEdits.Delete
                                | (kind == PdfPageObjectKind.Image ? PdfObjectEdits.ReplaceImage : PdfObjectEdits.None);
                    }
                    break;
                }
                case PdfiumNative.PageObjPath:
                    kind = PdfPageObjectKind.Path;
                    reason = "paths are not editable";
                    break;
                case PdfiumNative.PageObjShading:
                    kind = PdfPageObjectKind.Shading;
                    reason = "shadings are not editable";
                    break;
                default:
                    kind = PdfPageObjectKind.Other;
                    reason = "not an editable kind of object";
                    break;
            }

            if (truncated && edits != PdfObjectEdits.None)
            {
                // The check after an edit compares every object of the page with what it was: unlisted ones can't be.
                edits = PdfObjectEdits.None;
                reason = $"the page has more than {PdfPageObjects.MaxListedObjects} objects";
                refusal = PdfObjectEditStatus.TooComplex;
            }

            var bounds = o.HasBounds ? o.Bounds : default;
            var clip = drawnBy?.Clip ?? PageContentWalker.Clip.None;
            var clipped = clip.Any && !(clip.Exact && Covers(clip.Box, inventory.Visible));
            var detail = o.Type switch
            {
                PdfiumNative.PageObjImage => ((long)o.PixelWidth << 32) | (uint)o.PixelHeight,
                PdfiumNative.PageObjText => o.TextHash,
                PdfiumNative.PageObjForm => o.FormChildren,
                _ => 0,
            };
            var obj = new PdfPageObject
            {
                Index = o.Index,
                Kind = kind,
                Bounds = Normalised(inventory, bounds),
                PageBounds = bounds,
                Matrix = o.Matrix,
                Fingerprint = new PdfObjectFingerprint(kind, Hundredths(bounds.Left), Hundredths(bounds.Bottom),
                    Hundredths(bounds.Right), Hundredths(bounds.Top), detail),
                Edits = edits,
                NotEditableReason = edits == PdfObjectEdits.None ? reason : null,
                NotEditableStatus = edits == PdfObjectEdits.None ? refusal ?? PdfObjectEditStatus.NotEditable : null,
                IsClipped = clipped,
                ClipBounds = clipped && clip.Exact ? Normalised(inventory, clip.Box) : null,
                HasSoftMask = drawnBy?.SoftMask ?? false,
                Text = o.Text,
                IsInvisibleText = o.Invisible,
                PixelWidth = o.PixelWidth,
                PixelHeight = o.PixelHeight,
            };
            result.Add(new Classified(obj, draw, pre, refusal));
        }
        return new PageClassification(result, walk, content);
    }

    /// <summary>A page-space box on the rendered page, normalised (0..1, top-left origin).</summary>
    private static PdfRect Normalised(Inventory inventory, PdfPageBox box)
    {
        var display = box.Transformed(inventory.PageToDisplay);
        return new PdfRect(display.Left / inventory.Width, display.Bottom / inventory.Height,
            display.Right / inventory.Width, display.Top / inventory.Height);
    }

    /// <summary><paramref name="outer"/> holds <paramref name="inner"/> (within half a point).</summary>
    private static bool Covers(PdfPageBox outer, PdfPageBox inner) =>
        outer.Left <= inner.Left + 0.5 && outer.Bottom <= inner.Bottom + 0.5 && outer.Right >= inner.Right - 0.5 && outer.Top >= inner.Top - 0.5;

    /// <summary>What ExtGState <paramref name="name"/> does to the soft mask (see <see cref="PageContentWalker.Walk"/>).</summary>
    private static bool? SoftMaskOf(PdfDictionary? states, string name)
    {
        if (Resolve(states?.Elements[name]) is not PdfDictionary state) return null;
        return Resolve(state.Elements["/SMask"]) switch
        {
            null => null,
            PdfName { Value: "/None" } => false,
            _ => true,
        };
    }

    /// <summary>The components of colour space resource <paramref name="name"/> where PDFium's count is certain (a device
    /// colour space, or an indexed one over a device base with a lookup string or stream); else -1.</summary>
    internal static int ColorSpaceComponents(PdfDictionary? colorSpaces, string name)
    {
        return Resolve(colorSpaces?.Elements[name]) switch
        {
            PdfName n => Device(n.Value),
            PdfArray { Elements.Count: 4 } a when (Resolve(a.Elements[0]) as PdfName)?.Value == "/Indexed"
                                                  && Resolve(a.Elements[1]) is PdfName b && Device(b.Value) > 0
                                                  && Resolve(a.Elements[2]) is PdfInteger
                                                  && Resolve(a.Elements[3]) is PdfString or PdfDictionary { Stream: not null } => 1,
            _ => -1,
        };

        static int Device(string value) => value switch { "/DeviceGray" => 1, "/DeviceRGB" => 3, "/DeviceCMYK" => 4, _ => -1 };
    }

    private static int Hundredths(double v) => (int)Math.Clamp(Math.Round(v * 100), int.MinValue, int.MaxValue);

    /// <summary>The matrix the drawing's CTM is pre-multiplied by to give PDFium's object matrix (identity, or a form's
    /// /Matrix), when <paramref name="draw"/> can be what draws <paramref name="o"/>; else null.</summary>
    private static PdfMatrix? Matches(PdfiumObject o, PageContentWalker.Draw draw, XInfo info)
    {
        if (!o.HasMatrix) return null;
        if (o.Type == PdfiumNative.PageObjImage)
        {
            if (info.Kind is not (XKind.Image or XKind.Inline)) return null;
            if (info.Kind == XKind.Image && o.PixelWidth > 0 && o.PixelHeight > 0 && (info.Width != o.PixelWidth || info.Height != o.PixelHeight))
                return null;
            return Close(draw.Ctm, o.Matrix) ? PdfMatrix.Identity : null;
        }
        if (info.Kind != XKind.Form) return null;
        if (Close(draw.Ctm, o.Matrix)) return PdfMatrix.Identity;
        return Close(info.FormMatrix * draw.Ctm, o.Matrix) ? info.FormMatrix : null;
    }

    /// <summary>Equal within PDFium's float precision.</summary>
    private static bool Close(PdfMatrix ours, PdfMatrix pdfium) =>
        Near(ours.A, pdfium.A) && Near(ours.B, pdfium.B) && Near(ours.C, pdfium.C) && Near(ours.D, pdfium.D) &&
        Near(ours.E, pdfium.E) && Near(ours.F, pdfium.F);

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-3 + 1e-5 * Math.Abs(b);

    private enum XKind { None, Image, Form, Inline }

    /// <summary>What a drawing draws: an image XObject (its size), a form XObject (its /Matrix), an inline image.</summary>
    private readonly record struct XInfo(XKind Kind, int Width, int Height, PdfMatrix FormMatrix)
    {
        public static readonly XInfo Inline = new(XKind.Inline, 0, 0, PdfMatrix.Identity);

        public static XInfo Of(PdfDictionary? xobjects, string? name)
        {
            if (name is null || Resolve(xobjects?.Elements[name]) is not PdfDictionary x) return default;
            switch ((Resolve(x.Elements["/Subtype"]) as PdfName)?.Value)
            {
                case "/Image":
                    return new XInfo(XKind.Image, IntegerOf(x.Elements["/Width"]), IntegerOf(x.Elements["/Height"]), PdfMatrix.Identity);
                case "/Form":
                    var m = PdfMatrix.Identity;
                    if (Resolve(x.Elements["/Matrix"]) is PdfArray { Elements.Count: 6 } a)
                    {
                        var v = a.Elements.Select(e => Resolve(e) switch { PdfInteger i => i.Value, PdfReal r => r.Value, _ => double.NaN }).ToArray();
                        if (v.All(double.IsFinite)) m = new PdfMatrix(v[0], v[1], v[2], v[3], v[4], v[5]);
                    }
                    return new XInfo(XKind.Form, 0, 0, m);
                default:
                    return default;
            }
        }

        /// <summary>An integer entry; -1 when it is missing or of another type (no typed getter: they throw).</summary>
        private static int IntegerOf(PdfItem? item) => Resolve(item) switch
        {
            PdfInteger i => i.Value,
            PdfLongInteger l when l.Value is >= 0 and <= int.MaxValue => (int)l.Value,
            _ => -1,
        };
    }
}
