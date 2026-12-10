namespace Hisui.Pdf.Core.Model;

/// <summary>An affine matrix in PDF's row-vector convention: a point (x, y) maps to (x·A + y·C + E, x·B + y·D + F).</summary>
public readonly record struct PdfMatrix(double A, double B, double C, double D, double E, double F)
{
    public static readonly PdfMatrix Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary><paramref name="m"/> then <paramref name="n"/> (as PDF concatenates: p × m × n).</summary>
    public static PdfMatrix operator *(PdfMatrix m, PdfMatrix n) => new(
        m.A * n.A + m.B * n.C, m.A * n.B + m.B * n.D,
        m.C * n.A + m.D * n.C, m.C * n.B + m.D * n.D,
        m.E * n.A + m.F * n.C + n.E, m.E * n.B + m.F * n.D + n.F);

    public double Determinant => A * D - B * C;

    public bool IsFinite =>
        double.IsFinite(A) && double.IsFinite(B) && double.IsFinite(C) && double.IsFinite(D) && double.IsFinite(E) && double.IsFinite(F);

    /// <summary>The inverse, or null when the matrix is singular (or not finite).</summary>
    public PdfMatrix? Inverse()
    {
        var det = Determinant;
        if (!IsFinite || !double.IsFinite(det) || Math.Abs(det) < 1e-12) return null;
        var a = D / det;
        var b = -B / det;
        var c = -C / det;
        var d = A / det;
        return new PdfMatrix(a, b, c, d, -(E * a + F * c), -(E * b + F * d));
    }

    public (double X, double Y) Transform(double x, double y) => (x * A + y * C + E, x * B + y * D + F);

    /// <summary>Translation by (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static PdfMatrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);
}

/// <summary>A rectangle in page space: points, origin bottom-left, y up (unrotated, as the content stream draws).</summary>
public readonly record struct PdfPageBox(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;

    /// <summary>The bounding box of this box's corners mapped through <paramref name="m"/>.</summary>
    public PdfPageBox Transformed(PdfMatrix m)
    {
        var (x1, y1) = m.Transform(Left, Bottom);
        var (x2, y2) = m.Transform(Right, Bottom);
        var (x3, y3) = m.Transform(Left, Top);
        var (x4, y4) = m.Transform(Right, Top);
        return new PdfPageBox(Math.Min(Math.Min(x1, x2), Math.Min(x3, x4)), Math.Min(Math.Min(y1, y2), Math.Min(y3, y4)),
            Math.Max(Math.Max(x1, x2), Math.Max(x3, x4)), Math.Max(Math.Max(y1, y2), Math.Max(y3, y4)));
    }

    /// <summary>The smallest box holding both.</summary>
    public PdfPageBox Union(PdfPageBox other) =>
        new(Math.Min(Left, other.Left), Math.Min(Bottom, other.Bottom), Math.Max(Right, other.Right), Math.Max(Top, other.Top));
}

/// <summary>What a page object is, as far as editing is concerned.</summary>
public enum PdfPageObjectKind
{
    /// <summary>A text-showing operator (one run of glyphs).</summary>
    Text,

    /// <summary>An image XObject drawn by <c>Do</c>.</summary>
    Image,

    /// <summary>A form XObject drawn by <c>Do</c> (its content is not listed: only the page level is).</summary>
    Form,

    /// <summary>An image written inline (<c>BI … EI</c>).</summary>
    InlineImage,

    /// <summary>A path (lines, shapes, fills).</summary>
    Path,

    /// <summary>A shading painted by <c>sh</c>.</summary>
    Shading,

    /// <summary>Anything else (or an image whose drawing operator could not be told).</summary>
    Other,
}

/// <summary>The edits an object accepts.</summary>
[Flags]
public enum PdfObjectEdits
{
    None = 0,

    /// <summary>Move and resize (<see cref="Abstractions.IPdfObjectEditService.SetMatrixAsync"/>).</summary>
    Transform = 1,

    /// <summary><see cref="Abstractions.IPdfObjectEditService.DeleteAsync"/>.</summary>
    Delete = 2,

    /// <summary><see cref="Abstractions.IPdfObjectEditService.ReplaceImageAsync"/>.</summary>
    ReplaceImage = 4,
}

/// <summary>
/// What an object looked like when it was listed: its kind, its bounds (hundredths of a point) and a detail (image pixel
/// size, a hash of a text object's text). An edit addressed with a fingerprint the object no longer has is refused.
/// </summary>
public readonly record struct PdfObjectFingerprint(PdfPageObjectKind Kind, int Left, int Bottom, int Right, int Top, long Detail);

/// <summary>An object to edit: its page, its index in the page's object list (as listed) and its fingerprint.</summary>
public readonly record struct PdfObjectRef(int PageIndex, int ObjectIndex, PdfObjectFingerprint Fingerprint);

/// <summary>One object of a page, as <see cref="Abstractions.IPdfObjectEditService.ListObjectsAsync"/> lists it.</summary>
public sealed record PdfPageObject
{
    public required int Index { get; init; }

    public required PdfPageObjectKind Kind { get; init; }

    /// <summary>Bounds on the rendered page, normalised (0..1, top-left origin, /Rotate applied): where to draw the handles.</summary>
    public required PdfRect Bounds { get; init; }

    /// <summary>Bounds in page space (points, y up).</summary>
    public required PdfPageBox PageBounds { get; init; }

    /// <summary>The object's matrix in page space: for an image the unit square's placement, for a form the CTM where it is
    /// drawn, for text its text matrix.</summary>
    public required PdfMatrix Matrix { get; init; }

    public required PdfObjectFingerprint Fingerprint { get; init; }

    /// <summary>The edits it accepts; <see cref="PdfObjectEdits.None"/> with <see cref="NotEditableReason"/> otherwise.</summary>
    public required PdfObjectEdits Edits { get; init; }

    /// <summary>Why no edit is offered (English, technical), or null.</summary>
    public string? NotEditableReason { get; init; }

    /// <summary>The status an edit of this object returns, when no edit is offered (<see cref="PdfObjectEditStatus.NotEditable"/>,
    /// <see cref="PdfObjectEditStatus.AmbiguousTarget"/>); null when some edit is.</summary>
    public PdfObjectEditStatus? NotEditableStatus { get; init; }

    /// <summary>
    /// An image or form drawn under a clip narrower than the visible page (a clip covering the whole page does not
    /// count). A move or resize keeps that clip: outside it the object shows only partly, or not at all.
    /// </summary>
    public bool IsClipped { get; init; }

    /// <summary>The clip, when <see cref="IsClipped"/> and it is one rectangle (normalised rendered-page coordinates, as
    /// <see cref="Bounds"/>); null when it is another shape or there is none.</summary>
    public PdfRect? ClipBounds { get; init; }

    /// <summary>An image or form drawn under a soft mask (an ExtGState /SMask): it stays at its place when the object
    /// moves, so the object may show differently, or not at all.</summary>
    public bool HasSoftMask { get; init; }

    /// <summary>A text object's text (at most <see cref="PdfPageObjects.MaxTextLength"/> characters).</summary>
    public string? Text { get; init; }

    /// <summary>Text drawn invisibly (render mode 3, an OCR layer over a scan).</summary>
    public bool IsInvisibleText { get; init; }

    /// <summary>An image's size in pixels (0 for other objects).</summary>
    public int PixelWidth { get; init; }

    public int PixelHeight { get; init; }

    /// <summary>The reference to edit this object with.</summary>
    public PdfObjectRef Ref(int pageIndex) => new(pageIndex, Index, Fingerprint);
}

/// <summary>The objects of one page (only those PDFium lists at page level: the content of form XObjects is not reachable
/// one object at a time).</summary>
public sealed record PdfPageObjects
{
    /// <summary>Most objects listed per page; the rest are counted in <see cref="TotalObjectCount"/> but not listed.</summary>
    public const int MaxListedObjects = 20_000;

    /// <summary>Longest <see cref="PdfPageObject.Text"/>.</summary>
    public const int MaxTextLength = 500;

    public required PdfObjectEditStatus Status { get; init; }

    public string? Detail { get; init; }

    public required int PageIndex { get; init; }

    public IReadOnlyList<PdfPageObject> Objects { get; init; } = [];

    /// <summary>Objects on the page, listed or not.</summary>
    public int TotalObjectCount { get; init; }

    public bool Truncated => TotalObjectCount > Objects.Count;

    /// <summary>The page as rendered, in points (/Rotate applied).</summary>
    public double Width { get; init; }

    public double Height { get; init; }

    /// <summary>Page space → rendered page in points (top-left origin, /Rotate and the crop box applied).</summary>
    public PdfMatrix PageToDisplay { get; init; } = PdfMatrix.Identity;

    /// <summary>Signature fields in the document: any edit invalidates their signatures.</summary>
    public int SignatureCount { get; init; }

    /// <summary>
    /// The matrix to pass to <see cref="Abstractions.IPdfObjectEditService.SetMatrixAsync"/> so that <paramref name="obj"/>
    /// fills <paramref name="newBounds"/> (normalised rendered-page coordinates, as <see cref="PdfPageObject.Bounds"/>):
    /// its current bounds are stretched and moved onto the new ones on the rendered page, which is a scale and a move in
    /// page space too (rotation is a multiple of 90°). Null when the bounds or the page have no extent.
    /// </summary>
    public PdfMatrix? MatrixForBounds(PdfPageObject obj, PdfRect newBounds)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (!(Width > 0 && Height > 0)) return null;
        var old = obj.Bounds;
        if (!(old.Width > 0 && old.Height > 0 && newBounds.Width > 0 && newBounds.Height > 0)) return null;
        // Display (normalised) → display (normalised): scale about the old box onto the new one.
        var sx = newBounds.Width / old.Width;
        var sy = newBounds.Height / old.Height;
        var displayStep = new PdfMatrix(sx, 0, 0, sy, (newBounds.Left - old.Left * sx) * Width, (newBounds.Top - old.Top * sy) * Height);
        // In points: normalised scale is the same, translation in points (computed above with the page size).
        if (PageToDisplay.Inverse() is not { } displayToPage) return null;
        var pageStep = PageToDisplay * displayStep * displayToPage;
        var result = obj.Matrix * pageStep;
        return result.IsFinite ? result : null;
    }
}

/// <summary>Why an edit (or a listing) did not happen, or <see cref="Ok"/>.</summary>
public enum PdfObjectEditStatus
{
    Ok,

    /// <summary>The document is encrypted (it needs a password, or it is still encrypted): pass decrypted bytes.</summary>
    Encrypted,

    /// <summary>PDFium (or PDFsharp, which writes the edit) cannot read the document.</summary>
    DocumentUnreadable,

    /// <summary>The page does not exist or cannot be loaded.</summary>
    PageUnavailable,

    /// <summary>The object at that index is no longer the one listed (its fingerprint differs) or is past the listing.</summary>
    ObjectChanged,

    /// <summary>That edit does not apply to this kind of object.</summary>
    NotEditable,

    /// <summary>The operator that draws the object cannot be told for certain (drawn twice the same way, inside a text
    /// object, split across content streams, …): nothing is changed rather than possibly the wrong thing.</summary>
    AmbiguousTarget,

    /// <summary>The matrix is not finite, degenerate, or puts the object entirely off the visible page (its crop box).</summary>
    InvalidMatrix,

    /// <summary>The replacement is not a PNG or JPEG image that can be read.</summary>
    ImageUnreadable,

    /// <summary>The replacement image has more pixels than <see cref="Abstractions.IPdfObjectEditService.MaxReplacementPixels"/>.</summary>
    ImageTooLarge,

    /// <summary>The text's glyphs cannot be taken out of the content stream (a font without width tables, an unknown
    /// position).</summary>
    TextNotRemovable,

    /// <summary>The page's content is past the work limits.</summary>
    TooComplex,

    /// <summary>The check after the edit found other content of the page (or other pages) changed: no bytes returned.</summary>
    WouldAlterOtherContent,

    /// <summary>The check after the edit found something of the document lost or changed (pages, page sizes, annotations,
    /// form fields, bookmarks, attachments, metadata): no bytes returned.</summary>
    WouldLoseDocumentContent,
}

/// <summary>The outcome of an edit: the new document bytes when <see cref="Status"/> is <see cref="PdfObjectEditStatus.Ok"/>.</summary>
public sealed record PdfObjectEditResult
{
    public required PdfObjectEditStatus Status { get; init; }

    /// <summary>The whole edited document (the input bytes are never changed); null unless <see cref="Status"/> is Ok.</summary>
    public byte[]? Pdf { get; init; }

    /// <summary>The document had signature fields: their signatures no longer verify (the file is rewritten). Set whatever
    /// the status, so the caller can ask before trying.</summary>
    public bool InvalidatesSignatures { get; init; }

    /// <summary>The edited object as listed in the result (new fingerprint and bounds), for a moved, resized or replaced
    /// object; null for a deletion or a failure.</summary>
    public PdfPageObject? Object { get; init; }

    /// <summary>What went wrong (English, technical), or null.</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// After a deletion or a replacement: the removed image (or form, or the text's old content stream) may still be in
    /// the file. True unless the opposite is proven: something else still refers to it or to an object it refers to
    /// directly, its use could not be told, the page has a thumbnail (/Thumb) that still shows it, the page (or a page
    /// tree node above it, or a removed object) carries private application data (/PieceInfo, where Illustrator and others
    /// keep a copy of the artwork), the page or a removed object carries metadata (/Metadata) or associated files (/AF), a
    /// removed image has alternates (/Alternates) or JBIG2 globals, the document has a structure tree (its alternate and
    /// actual text describe the content), a deleted form named
    /// resources (images, patterns, fonts) that are not followed, or a deleted text run's characters may also be in
    /// marked content (/ActualText, /Alt, /E). This is not redaction either way: the redaction tool is for content that
    /// must be gone.
    /// False when the edit moved an object, or when nothing in the saved file refers to the removed data any more
    /// (unreferenced objects are not written) and none of the above holds.
    /// </summary>
    public bool MayRetainRemovedData { get; init; }

    public bool Succeeded => Status == PdfObjectEditStatus.Ok;

    internal static PdfObjectEditResult Fail(PdfObjectEditStatus status, string detail, bool invalidatesSignatures = false) =>
        new() { Status = status, Detail = detail, InvalidatesSignatures = invalidatesSignatures };
}
