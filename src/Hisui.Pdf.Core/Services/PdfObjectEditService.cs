using System.Globalization;
using System.IO.Compression;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Native;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// <see cref="IPdfObjectEditService"/>. PDFium (through the renderer's gate and document cache) lists a page's objects
/// and renders the guard; the edit itself is a splice in the page's content stream, written with PDFsharp: the operator
/// that draws the object (<c>/Name Do</c>) is wrapped in <c>q … cm … Q</c>, removed, or pointed at a new image XObject,
/// and every other byte stays as it was. PDFium's own content regeneration is not used: it drops or blackens common
/// content (CMYK, ICC and separation colours, character and word spacing, Type3 text, inline images, shadings, soft
/// masks). Text runs are deleted through <see cref="ContentTextRemover"/>.
/// <para>
/// Which operator draws a PDFium object is proven, not assumed: the page's streams are walked
/// (<see cref="PageContentWalker"/>) and the object must match exactly one drawing, by kind, resource name and CTM (and
/// pixel size for an image), with no other object matching that drawing. Anything else is refused.
/// </para>
/// </summary>
internal sealed partial class PdfObjectEditService : IPdfObjectEditService
{
    private static readonly Lazy<PdfiumRenderer> DefaultRenderer = new(() => new PdfiumRenderer());

    private readonly PdfiumRenderer _renderer;

    public PdfObjectEditService() : this(DefaultRenderer.Value) { }

    public PdfObjectEditService(PdfiumRenderer renderer) => _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));

    /// <summary>Test seam: runs on the edited document after the edit and before it is saved, so a test can damage
    /// something the checks must catch.</summary>
    internal Action<PdfDocument, PdfPage>? AfterEditForTesting { get; set; }

    /// <summary>Test seam: how long the last edit's checks took (PDFium inventory, document checks and renders).</summary>
    internal TimeSpan LastCheckDuration { get; private set; }

    // ── listing ──────────────────────────────────────────────────────────────

    public Task<PdfPageObjects> ListObjectsAsync(byte[] pdf, int pageIndex, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() =>
        {
            var inventory = ReadInventory(pdf, pageIndex, ct);
            if (inventory.Status != PdfObjectEditStatus.Ok) return Failed(inventory);
            ct.ThrowIfCancellationRequested();
            using var doc = OpenPdfSharp(pdf);
            if (doc is null || doc.PageCount != inventory.PageSizes.Length)
                return Failed(inventory with { Status = PdfObjectEditStatus.DocumentUnreadable, Detail = "PDFsharp cannot read the document" });
            try
            {
                return Listing(inventory, Classify(inventory, doc.Pages[pageIndex], ct).Objects);
            }
            catch (RefusalException ex)
            {
                return Failed(inventory with { Status = ex.Status, Detail = ex.Message });
            }
            catch (Exception ex) when (IsStructureError(ex))
            {
                return Failed(inventory with { Status = PdfObjectEditStatus.DocumentUnreadable, Detail = StructureDetail(ex) });
            }
        }, ct);

        static PdfPageObjects Failed(Inventory inventory) =>
            new() { Status = inventory.Status, Detail = inventory.Detail, PageIndex = inventory.PageIndex, SignatureCount = inventory.SignatureCount };
    }

    private static PdfPageObjects Listing(Inventory inventory, List<Classified> classified) => new()
    {
        Status = PdfObjectEditStatus.Ok,
        PageIndex = inventory.PageIndex,
        Objects = classified.Select(c => c.Object).ToList(),
        TotalObjectCount = inventory.TotalObjectCount,
        Width = inventory.Width,
        Height = inventory.Height,
        PageToDisplay = inventory.PageToDisplay,
        SignatureCount = inventory.SignatureCount,
    };

    // ── edits ────────────────────────────────────────────────────────────────

    public Task<PdfObjectEditResult> SetMatrixAsync(byte[] pdf, PdfObjectRef target, PdfMatrix matrix, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return EditAsync(pdf, target, new Edit(EditKind.SetMatrix, matrix, null), ct);
    }

    public Task<PdfObjectEditResult> DeleteAsync(byte[] pdf, PdfObjectRef target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return EditAsync(pdf, target, new Edit(EditKind.Delete, default, null), ct);
    }

    public Task<PdfObjectEditResult> ReplaceImageAsync(byte[] pdf, PdfObjectRef target, byte[] encodedImage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(encodedImage);
        return EditAsync(pdf, target, new Edit(EditKind.ReplaceImage, default, encodedImage), ct);
    }

    private enum EditKind { SetMatrix, Delete, ReplaceImage }

    private sealed record Edit(EditKind Kind, PdfMatrix Matrix, byte[]? Image);

    /// <summary>What the edited page must list afterwards: <paramref name="Removed"/> the target gone, else its new matrix
    /// (and, for a replacement, pixel size).</summary>
    private sealed record Expectation(bool Removed, PdfMatrix Matrix, int PixelWidth, int PixelHeight);

    private Task<PdfObjectEditResult> EditAsync(byte[] pdf, PdfObjectRef target, Edit edit, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var inventory = ReadInventory(pdf, target.PageIndex, ct);
            var signed = inventory.SignatureCount > 0;
            if (inventory.Status != PdfObjectEditStatus.Ok) return PdfObjectEditResult.Fail(inventory.Status, inventory.Detail ?? "", signed);
            // The check after the edit compares every object of the page with what it was: unlisted ones can't be.
            if (inventory.TotalObjectCount > inventory.Objects.Count)
                return PdfObjectEditResult.Fail(PdfObjectEditStatus.TooComplex, $"the page has more than {PdfPageObjects.MaxListedObjects} objects", signed);
            if ((uint)target.ObjectIndex >= (uint)inventory.Objects.Count)
                return PdfObjectEditResult.Fail(PdfObjectEditStatus.ObjectChanged, $"no object {target.ObjectIndex} on page {target.PageIndex}", signed);
            ct.ThrowIfCancellationRequested();

            SourceImage? replacement = null;
            if (edit.Kind == EditKind.ReplaceImage)
            {
                var (image, status, detail) = DecodeReplacement(edit.Image!, ct);
                if (image is null) return PdfObjectEditResult.Fail(status, detail, signed);
                replacement = image;
            }

            byte[] output;
            Expectation expectation;
            DocSummary summaryBefore;
            Dictionary<int, byte[]> digestsBefore;
            var mayRetain = false;
            try
            {
            using (var doc = UnreliableRead.OpenForEdit(pdf, ct)) // as PDFium reads it (refused: up to the caller)
            {
                if (doc.PageCount != inventory.PageSizes.Length)
                    return PdfObjectEditResult.Fail(PdfObjectEditStatus.DocumentUnreadable, "PDFsharp cannot read the document", signed);
                var page = doc.Pages[target.PageIndex];
                var classification = Classify(inventory, page, ct);
                var subject = classification.Objects[target.ObjectIndex];
                if (subject.Object.Fingerprint != target.Fingerprint)
                    return PdfObjectEditResult.Fail(PdfObjectEditStatus.ObjectChanged, "the object is not the one listed", signed);

                var needed = edit.Kind switch
                {
                    EditKind.SetMatrix => PdfObjectEdits.Transform,
                    EditKind.Delete => PdfObjectEdits.Delete,
                    _ => PdfObjectEdits.ReplaceImage,
                };
                if ((subject.Object.Edits & needed) == 0)
                    return PdfObjectEditResult.Fail(subject.RefusalStatus ?? PdfObjectEditStatus.NotEditable,
                        subject.Object.NotEditableReason ?? $"a {subject.Object.Kind} object does not take this edit", signed);

                summaryBefore = Summarize(doc, ct);
                digestsBefore = ContentDigests(doc, target.PageIndex, ct);

                var applied = edit.Kind switch
                {
                    EditKind.SetMatrix => ApplyMatrix(doc, page, inventory, classification, subject, edit.Matrix),
                    EditKind.Delete when subject.Object.Kind == PdfPageObjectKind.Text => DeleteText(doc, page, classification, subject, ct),
                    EditKind.Delete => ApplyDelete(doc, page, classification, subject, ct),
                    _ => ApplyReplacement(doc, page, classification, subject, replacement!, ct),
                };
                if (applied.Failure is { } failure) return PdfObjectEditResult.Fail(failure.Status, failure.Detail, signed);
                expectation = applied.Expectation!;

                AfterEditForTesting?.Invoke(doc, page);
                ct.ThrowIfCancellationRequested();
                // False only when it is proven: nothing else refers to the removed objects, and no thumbnail, private
                // application data or structure tree may hold a copy or a description of what they drew.
                if (applied.Removed is { } removed)
                    mayRetain = removed.Undetermined || RetainedElsewhere(doc, page, removed.Objects) || StillReferenced(doc, removed.Objects, ct);
                using var stream = new MemoryStream();
                doc.SaveStamped(stream);
                output = stream.ToArray();
            }
            }
            catch (RefusalException ex)
            {
                return PdfObjectEditResult.Fail(ex.Status, ex.Message, signed);
            }
            catch (Exception ex) when (IsStructureError(ex))
            {
                return PdfObjectEditResult.Fail(PdfObjectEditStatus.DocumentUnreadable, StructureDetail(ex), signed);
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var checkedResult = await CheckAsync(pdf, output, target, inventory, expectation, summaryBefore, digestsBefore, ct)
                    .ConfigureAwait(false);
                if (checkedResult.Status != PdfObjectEditStatus.Ok)
                {
                    _renderer.Release(output);
                    return checkedResult with { InvalidatesSignatures = signed };
                }
                return checkedResult with { Pdf = output, InvalidatesSignatures = signed, MayRetainRemovedData = mayRetain };
            }
            catch
            {
                _renderer.Release(output);
                throw;
            }
            finally
            {
                LastCheckDuration = watch.Elapsed;
            }
        }, ct);

    private readonly record struct Failure(PdfObjectEditStatus Status, string Detail);

    /// <summary>What an edit took off the page, to tell whether its data still goes into the file:
    /// <paramref name="Objects"/> the removed objects, <paramref name="Undetermined"/> when that can't be told.</summary>
    private sealed record Removal(List<PdfObject> Objects, bool Undetermined);

    private readonly record struct Applied(Expectation? Expectation, Failure? Failure, Removal? Removed = null)
    {
        public static Applied Fail(PdfObjectEditStatus status, string detail) => new(null, new Failure(status, detail));
    }

    /// <summary>Wraps the target's <c>Do</c> in <c>q X cm … Q</c> so that its matrix becomes <paramref name="requested"/>.</summary>
    private static Applied ApplyMatrix(PdfDocument doc, PdfPage page, Inventory inventory, PageClassification classification,
        Classified subject, PdfMatrix requested)
    {
        var obj = subject.Object;
        if (!requested.IsFinite || new[] { requested.A, requested.B, requested.C, requested.D, requested.E, requested.F }.Any(v => Math.Abs(v) > MaxMatrixValue))
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the matrix is not finite or out of range");
        if (obj.Matrix.Inverse() is not { } oldInverse)
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the object's matrix is singular");
        var step = oldInverse * requested; // page space: old placement → new placement
        var scale = Math.Abs(step.Determinant);
        if (!(scale >= MinAreaScale && scale <= MaxAreaScale))
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the matrix collapses or blows up the object");
        var newBounds = obj.Kind == PdfPageObjectKind.Image ? new PdfPageBox(0, 0, 1, 1).Transformed(requested) : obj.PageBounds.Transformed(step);
        if (!SideKept(obj.PageBounds.Width, newBounds.Width) || !SideKept(obj.PageBounds.Height, newBounds.Height))
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the object would be thinner than half a point");
        var visible = inventory.Visible;
        var overlapW = Math.Min(newBounds.Right, visible.Right) - Math.Max(newBounds.Left, visible.Left);
        var overlapH = Math.Min(newBounds.Top, visible.Top) - Math.Max(newBounds.Bottom, visible.Bottom);
        if (!(overlapW > 0 && overlapH > 0))
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the object would be entirely off the visible page");

        // The drawing's CTM becomes newCtm with pre × newCtm = requested; the cm inserted is X with X × ctm = newCtm.
        var draw = subject.Draw!;
        if (subject.Pre.Inverse() is not { } preInverse || draw.Ctm.Inverse() is not { } ctmInverse)
            return Applied.Fail(PdfObjectEditStatus.InvalidMatrix, "the drawing's matrix is singular");
        var x = preInverse * requested * ctmInverse;
        var content = classification.Content;
        var src = content.Bytes[draw.Stream];
        var original = Encoding.Latin1.GetString(src, draw.Start, draw.End - draw.Start);
        Splice(doc, page, content, draw.Stream, draw.Start, draw.End, $" q {Fmt(x)} cm {original} Q ");
        return new Applied(new Expectation(false, requested, obj.PixelWidth, obj.PixelHeight), null);
    }

    private static bool SideKept(double before, double after) => after >= Math.Min(before, MinSidePoints) - 1e-9;

    /// <summary>Removes the target's <c>/Name Do</c>, and the name from (a copy of) the page's resources when nothing
    /// else on the page draws it.</summary>
    private static Applied ApplyDelete(PdfDocument doc, PdfPage page, PageClassification classification, Classified subject, CancellationToken ct)
    {
        var draw = subject.Draw!;
        var removal = DropXObject(doc, page, classification, draw, ct);
        Splice(doc, page, classification.Content, draw.Stream, draw.Start, draw.End, " ");
        return new Applied(new Expectation(true, default, 0, 0), null, removal);
    }

    /// <summary>Takes the text run's glyphs out of the content stream (keeping every other glyph where it was; the page's
    /// content streams are merged into one and written again by <see cref="ContentTextRemover"/>). It reads the content
    /// as decoded for the classification, within its budget, not decoded again; the remover's own bounds (tokens held,
    /// fonts' widths, the rewrite's size) and cancellation apply.</summary>
    private static Applied DeleteText(PdfDocument doc, PdfPage page, PageClassification classification, Classified subject,
        CancellationToken ct)
    {
        // What follows the damage is not in the bytes read: a rewrite from them would drop it, unseen when it is invisible
        // (an OCR layer) and so not caught by the check of the rendered result.
        if (classification.Content.Damaged)
            return Applied.Fail(PdfObjectEditStatus.TextNotRemovable, "a content stream of the page is damaged");
        var b = subject.Object.PageBounds;
        var removed = ContentTextRemover.Remove(page, [new ContentTextRemover.Region(b.Left, b.Bottom, b.Right, b.Top, 0)], 1,
            walkForms: false, decodedContent: Joined(classification.Content.Bytes), ct: ct);
        if (removed[0] == 0)
            return Applied.Fail(PdfObjectEditStatus.TextNotRemovable, "the text's glyphs cannot be taken out of the content stream");
        // The old content streams held the text: they stay in the file only if something else still refers to them. Its
        // characters may also be in the structure tree or in marked content.
        var old = classification.Content.Streams.Where(d => d is not null).Cast<PdfObject>().ToList();
        return new Applied(new Expectation(true, default, 0, 0), null, new Removal(old, TextCopiesMayStay(doc, page, classification.Content)));
    }

    /// <summary>A page's decoded content streams as one, a line break after each (PDF reads them as one stream with
    /// white space between), and where those between two streams are.</summary>
    private static ContentTextRemover.JoinedContent Joined(List<byte[]> streams)
    {
        using var joined = new MemoryStream(streams.Sum(s => s.Length + 1));
        var joins = new List<int>(streams.Count);
        foreach (var s in streams)
        {
            joined.Write(s);
            joins.Add((int)joined.Length);
            joined.WriteByte((byte)'\n');
        }
        if (joins.Count > 0) joins.RemoveAt(joins.Count - 1); // the last one ends the content
        return new ContentTextRemover.JoinedContent(joined.ToArray(), [.. joins]);
    }

    /// <summary>Adds the new image as an XObject of its own under a fresh name in a copy of the page's resources (the
    /// resources may be shared or inherited), and points the target's <c>Do</c> at it.</summary>
    private static Applied ApplyReplacement(PdfDocument doc, PdfPage page, PageClassification classification, Classified subject,
        SourceImage image, CancellationToken ct)
    {
        var draw = subject.Draw!;
        var removal = DropXObject(doc, page, classification, draw, ct);
        var xobject = PdfImageImporter.ImageXObject(doc, image, out _);
        var xobjects = OwnXObjects(doc, page);
        var name = "/HisuiIm1";
        for (var i = 2; xobjects.Elements.ContainsKey(name); i++) name = $"/HisuiIm{i}";
        xobjects.Elements[name] = xobject.Reference;

        // The EXIF orientation turns the image inside its box (as the importer places it), through one more cm.
        var orientation = Math.Clamp(image.Orientation, 1, 8);
        var o = PdfImageImporter.OrientationMatrix(orientation, 0, 0, 1, 1);
        var turn = new PdfMatrix(o[0], o[1], o[2], o[3], o[4], o[5]);
        var replacementText = orientation == 1 ? $" {name} Do " : $" q {Fmt(turn)} cm {name} Do Q ";
        Splice(doc, page, classification.Content, draw.Stream, draw.Start, draw.End, replacementText);
        var (w, h) = (image.Raster?.Width ?? image.Width, image.Raster?.Height ?? image.Height);
        return new Applied(new Expectation(false, turn * subject.Object.Matrix, w, h), null, removal);
    }

    // ── replacement image ────────────────────────────────────────────────────

    private static (SourceImage? Image, PdfObjectEditStatus Status, string Detail) DecodeReplacement(byte[] bytes, CancellationToken ct)
    {
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var isPng = bytes.AsSpan().StartsWith(pngSignature);
        if (!isPng && !JpegHeader.IsJpeg(bytes))
            return (null, PdfObjectEditStatus.ImageUnreadable, "the replacement is not a PNG or JPEG image");
        // The size the header claims, checked before anything is decoded.
        var (claimedW, claimedH) = isPng
            ? bytes.Length >= 24 && bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
                ? (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)))
                : (0u, 0u)
            : JpegHeader.Read(bytes) is { } jpeg ? ((uint)Math.Max(0, jpeg.Width), (uint)Math.Max(0, jpeg.Height)) : (0u, 0u);
        if ((ulong)claimedW * claimedH > IPdfObjectEditService.MaxReplacementPixels)
            return (null, PdfObjectEditStatus.ImageTooLarge, $"{claimedW}x{claimedH} pixels");
        try
        {
            // Decoded to pixels, a JPEG too: only its pixels go into the PDF, never its metadata segments (EXIF and its GPS
            // position, XMP, IPTC, comments) or what follows its image data (motion-photo video, secondary images).
            ct.ThrowIfCancellationRequested();
            var image = PdfImageImporter.DecodeWithSkia(bytes, "replacement", null);
            if (image.Raster is null)
                return (null, PdfObjectEditStatus.ImageUnreadable, "the replacement could not be decoded");
            if ((long)image.Width * image.Height > IPdfObjectEditService.MaxReplacementPixels)
                return (null, PdfObjectEditStatus.ImageTooLarge, $"{image.Width}x{image.Height} pixels");
            return (image, PdfObjectEditStatus.Ok, "");
        }
        catch (ImageImportException ex)
        {
            return ex.Reason == ImageImportError.TooManyPixels
                ? (null, PdfObjectEditStatus.ImageTooLarge, ex.Detail)
                : (null, PdfObjectEditStatus.ImageUnreadable, ex.Detail);
        }
    }

    // ── content streams ──────────────────────────────────────────────────────

    /// <summary>A page's content streams: each stream dictionary (null for an entry that is not a stream) and its
    /// decoded bytes, and whether /Contents is an array. <see cref="Damaged"/>: a stream's Flate data ended in damage (or a
    /// checksum that does not match), so its bytes may lack what PDFium reads past where they end.</summary>
    private sealed record PageContent(List<PdfDictionary?> Streams, List<byte[]> Bytes, bool IsArray)
    {
        public bool Damaged { get; init; }
    }

    /// <summary>The page's content, decoded within <see cref="PageContentWalker.MaxContentBytes"/> (all its streams, and
    /// every stage of their filters, together).</summary>
    private static PageContent LoadContent(PdfPage page, CancellationToken ct)
    {
        var budget = new DecodeBudget(PageContentWalker.MaxContentBytes, PageContentWalker.MaxContentBytes);
        var (streams, isArray) = ContentStreamsOf(page);
        var bytes = new List<byte[]>(streams.Count);
        foreach (var d in streams) bytes.Add(d is null ? [] : Decoded(d, budget, ct));
        return new PageContent(streams, bytes, isArray) { Damaged = budget.Damaged };
    }

    /// <summary>The page's content streams (null for an entry that is not a stream), and whether /Contents is an array.</summary>
    private static (List<PdfDictionary?> Streams, bool IsArray) ContentStreamsOf(PdfPage page)
    {
        var streams = new List<PdfDictionary?>();
        var resolved = Resolve(page.Elements["/Contents"]);
        if (resolved is PdfArray array)
            foreach (var item in array.Elements) streams.Add(Resolve(item) is PdfDictionary { Stream: not null } d ? d : null);
        else if (resolved is PdfDictionary { Stream: not null } single)
            streams.Add(single);
        return (streams, resolved is PdfArray);
    }

    /// <summary>
    /// Replaces [<paramref name="start"/>, <paramref name="end"/>) of stream <paramref name="index"/> with
    /// <paramref name="replacement"/>. The edited bytes go into a new stream object that only this page's /Contents
    /// refers to (the old one may be shared with other pages, or other entries); the other entries stay as they were.
    /// </summary>
    private static void Splice(PdfDocument doc, PdfPage page, PageContent content, int index, int start, int end, string replacement)
    {
        var src = content.Bytes[index];
        using var edited = new MemoryStream(src.Length + replacement.Length);
        edited.Write(src, 0, start);
        edited.Write(Encoding.Latin1.GetBytes(replacement));
        edited.Write(src, end, src.Length - end);

        var fresh = new PdfDictionary(doc);
        fresh.Elements.SetName("/Filter", "/FlateDecode");
        fresh.CreateStream(Deflate(edited.ToArray()));
        doc.Internals.AddObject(fresh);

        if (!content.IsArray)
        {
            page.Elements["/Contents"] = fresh.Reference;
            return;
        }
        var old = (PdfArray)Resolve(page.Elements["/Contents"])!;
        var copy = new PdfArray(doc);
        for (var i = 0; i < old.Elements.Count; i++) copy.Elements.Add(i == index ? fresh.Reference! : old.Elements[i]);
        page.Elements["/Contents"] = copy;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 4 + 64);
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return output.ToArray();
    }

    /// <summary>The page's resources: its own, else the nearest ancestor's (inherited).</summary>
    private static PdfDictionary? EffectiveResources(PdfPage page) =>
        PdfTreeWalk.SelfAndAncestors(page).Select(d => Resolve(d.Elements["/Resources"]) as PdfDictionary).FirstOrDefault(r => r is not null);

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    /// <summary>Exceptions PDFsharp throws on structures it does not expect (wrong types, unsupported filters): the
    /// document is reported unreadable instead of the exception reaching the caller.</summary>
    private static bool IsStructureError(Exception ex) =>
        ex is not (OperationCanceledException or OutOfMemoryException or RefusalException or IrregularPageTreeException);

    private static string StructureDetail(Exception ex) => $"the document's structure could not be read ({ex.GetType().Name})";

    private static string Fmt(PdfMatrix m) => string.Join(' ', new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(Fmt));

    private static string Fmt(double v)
    {
        var rounded = Math.Round(v, 9);
        return (rounded == 0 ? 0 : rounded).ToString("0.#########", CultureInfo.InvariantCulture);
    }

    /// <summary>A read-only PDFsharp open (Import only, no mode passed in), null when PDFsharp can't read it.</summary>
    private static PdfDocument? OpenPdfSharp(byte[] pdf)
    {
        try
        {
            return PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null; // damaged, encrypted, or a structure PDFsharp does not read
        }
    }

    // ── limits ───────────────────────────────────────────────────────────────

    /// <summary>Largest matrix entry accepted (points).</summary>
    private const double MaxMatrixValue = 1e6;

    /// <summary>Area scale an edit may apply to an object, either way.</summary>
    private const double MinAreaScale = 1e-6, MaxAreaScale = 1e8;

    /// <summary>Thinnest side an edit may leave (an object already thinner may stay so).</summary>
    private const double MinSidePoints = 0.5;
}
