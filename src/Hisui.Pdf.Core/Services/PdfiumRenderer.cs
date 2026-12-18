using System.Runtime.InteropServices;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Native;
using SkiaSharp;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// <see cref="IPdfRenderer"/> backed by PDFium. Opened documents are kept in a small LRU cache keyed by
/// the <c>byte[]</c> reference (session sources are immutable arrays that are swapped, never edited in
/// place), so a document is parsed once and each page render only pays for rasterisation.
/// </summary>
/// <remarks>
/// PDFium is not thread-safe, so every native call in the process runs under <see cref="Gate"/>.
/// Rendering is CPU-bound and runs on the thread pool to keep the UI thread free. Other Core services (text
/// extraction) reach PDFium only through <see cref="WithDocument{T}"/>, which holds the same gate, or the one-off
/// <see cref="CheckPassword"/>, <see cref="IsEncryptedWithEmptyOpenPassword"/> and <see cref="SaveWithoutSecurity"/> (document security). Nothing else in Core
/// may call PDFium (or PDFtoImage, which wraps the same library) outside this class.
/// </remarks>
internal sealed class PdfiumRenderer : IPdfRenderer, IPdfiumDocumentHost, IPdfPageBufferRenderer, IDisposable
{
    /// <summary>Maximum number of simultaneously open documents; the least recently used is closed first.</summary>
    internal const int MaxOpenDocuments = 8;

    private const uint White = 0xFFFFFFFF;

    // PDFium keeps process-global state, so the gate and library initialisation are static even though
    // the document cache is per instance.
    private static readonly object Gate = new();
    private static bool _libraryInitialized;

    // Guarded by Gate. Most recently used at the front.
    private readonly LinkedList<PdfiumDocument> _lru = new();
    private readonly Dictionary<byte[], LinkedListNode<PdfiumDocument>> _byBuffer = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    /// <summary>Number of documents currently open in this renderer (diagnostics and tests).</summary>
    internal int OpenDocumentCount
    {
        get { lock (Gate) return _lru.Count; }
    }

    public Task<int> GetPageCountAsync(byte[] pdf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate)
                {
                    // Checked again once the gate is ours: a caller that gave up meanwhile (and may have released the
                    // buffer) must not have it opened, and pinned, again.
                    cancellationToken.ThrowIfCancellationRequested();
                    return GetDocument(pdf).PageCount;
                }
            },
            cancellationToken);
    }

    public async Task<byte[]> RenderPageToPngAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default)
    {
        var page = await RenderPageAsync(pdf, pageIndex, dpi, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => EncodePng(page), cancellationToken).ConfigureAwait(false);
    }

    public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default) =>
        RenderPageAsync(pdf, pageIndex, dpi, PdfRenderOptions.Default, cancellationToken);

    public Task<IReadOnlyList<PdfPageSize>> GetPageSizesAsync(byte[] pdf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<IReadOnlyList<PdfPageSize>>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate)
                {
                    cancellationToken.ThrowIfCancellationRequested(); // as in GetPageCountAsync
                    return GetDocument(pdf).PageSizes();
                }
            },
            cancellationToken);
    }

    public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi, PdfRenderOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        return RenderCoreAsync(pdf, pageIndex, options, doc => doc.Render(pageIndex, dpi, 0, options, null, long.MaxValue), cancellationToken);
    }

    /// <inheritdoc />
    public Task<RenderedPage> RenderPageIntoAsync(byte[] pdf, int pageIndex, double pixelsPerPoint, long maxPixels, byte[]? reuse,
        CancellationToken cancellationToken = default)
    {
        if (!(double.IsFinite(pixelsPerPoint) && pixelsPerPoint > 0)) throw new ArgumentOutOfRangeException(nameof(pixelsPerPoint));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixels);
        return RenderCoreAsync(pdf, pageIndex, PdfRenderOptions.Default,
            doc => doc.Render(pageIndex, 0, pixelsPerPoint, PdfRenderOptions.Default, reuse, maxPixels), cancellationToken);
    }

    /// <summary>
    /// Stride and byte length of a BGRA bitmap of <paramref name="width"/> × <paramref name="height"/> pixels, with the same
    /// overflow-safe arithmetic every render had before the scaled path: a stride past an int throws
    /// <see cref="OverflowException"/>, a length past an array (or more than <paramref name="maxPixels"/> pixels) throws
    /// <see cref="InvalidOperationException"/>. Nothing is allocated before it passes.
    /// </summary>
    internal static (int Stride, long Length) BitmapLayout(int width, int height, long maxPixels)
    {
        var stride = checked(width * 4);
        var length = (long)stride * height; // int × int: can't overflow a long
        if (length > Array.MaxLength || (long)width * height > maxPixels)
            throw new InvalidOperationException($"A page of {width}x{height} pixels is too large to render.");
        return (stride, length);
    }

    /// <summary>Pixels a side of <paramref name="points"/> gets at <paramref name="pixelsPerPoint"/> in
    /// <see cref="RenderPageIntoAsync"/>: whole points, scaled, truncated, at least 1.</summary>
    internal static long PixelsAt(double points, double pixelsPerPoint) =>
        Math.Max(1, (long)Math.Min(Math.Floor(Math.Round(points) * pixelsPerPoint), int.MaxValue));

    private Task<RenderedPage> RenderCoreAsync(byte[] pdf, int pageIndex, PdfRenderOptions options, Func<PdfiumDocument, RenderedPage> render,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);

        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return render(GetDocument(pdf));
                }
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public T WithDocument<T>(byte[] pdf, Func<IntPtr, int, T> work)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(work);
        lock (Gate)
        {
            var doc = GetDocument(pdf);
            return work(doc.Handle, doc.PageCount);
        }
    }

    public void Release(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        lock (Gate)
        {
            if (!_byBuffer.Remove(pdf, out var node)) return;
            _lru.Remove(node);
            node.Value.Dispose();
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _disposed = true;
            foreach (var doc in _lru) doc.Dispose();
            _lru.Clear();
            _byBuffer.Clear();
        }
    }

    /// <summary>What PDFium answers when it opens a file with a password: see <see cref="CheckPassword"/>.</summary>
    internal enum PasswordCheck
    {
        /// <summary>It opens.</summary>
        Opens,

        /// <summary>It needs another password (<c>FPDF_ERR_PASSWORD</c>).</summary>
        PasswordRefused,

        /// <summary>It can't be read for another reason (damaged, not a PDF, unsupported security handler).</summary>
        Failed,
    }

    /// <summary>
    /// Whether PDFium opens <paramref name="pdf"/> with <paramref name="password"/> (null: none, PDFium then tries the empty
    /// open password, so a file with permissions only opens). A one-off open under the gate, outside any document cache,
    /// closed before returning. The password is passed to PDFium as UTF-8 and the copy is cleared afterwards.
    /// </summary>
    internal static PasswordCheck CheckPassword(byte[] pdf, string? password)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return WithOneOffDocument(pdf, password,
            static _ => PasswordCheck.Opens,
            static error => error == PdfiumNative.ErrPassword ? PasswordCheck.PasswordRefused : PasswordCheck.Failed);
    }

    /// <summary>
    /// Whether <paramref name="pdf"/> is encrypted and PDFium opens it without a password (the empty open password: a file
    /// with permissions only). False when it is not encrypted, needs a password or can't be read. A one-off open, as
    /// <see cref="CheckPassword"/>.
    /// </summary>
    internal static bool IsEncryptedWithEmptyOpenPassword(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return WithOneOffDocument(pdf, null,
            static document => PdfiumNative.FPDF_GetSecurityHandlerRevision(document) != -1,
            static _ => false);
    }

    /// <summary>
    /// <paramref name="pdf"/> opened with <paramref name="password"/> (the open or the permissions password) and written by
    /// PDFium without its security handler: every string and stream decrypted, nothing else left out. Null when PDFium
    /// refuses the password; <see cref="InvalidOperationException"/> when the file can't be read or written.
    /// </summary>
    internal static byte[]? SaveWithoutSecurity(byte[] pdf, string password)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(password);
        return WithOneOffDocument<byte[]?>(pdf, password,
            static document => SaveCopy(document),
            static error => error == PdfiumNative.ErrPassword
                ? null
                : throw new InvalidOperationException($"PDFium could not open the document ({PdfiumDocument.DescribeError(error)})."));
    }

    /// <summary><see cref="SaveWithoutSecurity"/> with no password, and the number of pages PDFium reads in
    /// <paramref name="pdf"/> (what its thumbnails and renders are indexed by). The count is read first: a
    /// copy PDFium can't write is null, the count still told.</summary>
    internal static (byte[]? Copy, int PageCount)? SaveWithPageCount(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return WithOneOffDocument<(byte[]? Copy, int PageCount)?>(pdf, "",
            static document =>
            {
                var count = PdfiumNative.FPDF_GetPageCount(document);
                try
                {
                    return (SaveCopy(document), count);
                }
                catch (InvalidOperationException)
                {
                    return (null, count);
                }
            },
            static error => error == PdfiumNative.ErrPassword
                ? null
                : throw new InvalidOperationException($"PDFium could not open the document ({PdfiumDocument.DescribeError(error)})."));
    }

    /// <summary>PDFium's full save of <paramref name="document"/>, without its security handler.</summary>
    private static byte[] SaveCopy(IntPtr document)
    {
        using var output = new MemoryStream();
        var handle = GCHandle.Alloc(output);
        try
        {
            unsafe
            {
                var writer = new PdfiumNative.FileWrite { Version = 1, WriteBlock = &WriteBlock, Output = GCHandle.ToIntPtr(handle) };
                if (PdfiumNative.FPDF_SaveAsCopy(document, &writer, new CULong(PdfiumNative.FpdfRemoveSecurity)) == 0)
                    throw new InvalidOperationException("PDFium could not write the document without its encryption.");
            }
        }
        finally
        {
            handle.Free();
        }
        return PdfSecurityService.WithReadableHeader(output.ToArray());
    }

    /// <summary><c>FPDF_FILEWRITE.WriteBlock</c>: appends a block to the stream <see cref="PdfiumNative.FileWrite.Output"/>
    /// holds. Nothing may be thrown back into PDFium: a failure returns 0, which fails the save.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int WriteBlock(PdfiumNative.FileWrite* self, void* data, CULong size)
    {
        try
        {
            var output = (MemoryStream)GCHandle.FromIntPtr(self->Output).Target!;
            output.Write(new ReadOnlySpan<byte>(data, checked((int)size.Value)));
            return 1;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Opens <paramref name="pdf"/> with <paramref name="password"/> under the gate, runs <paramref name="opened"/>
    /// on the document and closes it, or gives <paramref name="failed"/> PDFium's error code. The buffer is pinned only for
    /// this call (the document is closed before it is unpinned).</summary>
    private static T WithOneOffDocument<T>(byte[] pdf, string? password, Func<IntPtr, T> opened, Func<nuint, T> failed)
    {
        byte[]? secret = null;
        if (password is not null)
        {
            secret = new byte[System.Text.Encoding.UTF8.GetByteCount(password) + 1]; // NUL-terminated
            System.Text.Encoding.UTF8.GetBytes(password, secret);
        }
        try
        {
            lock (Gate)
            {
                EnsureLibrary();
                unsafe
                {
                    fixed (byte* data = pdf)
                    fixed (byte* pw = secret)
                    {
                        var document = PdfiumNative.FPDF_LoadMemDocument64((IntPtr)data, (nuint)pdf.Length, (IntPtr)pw);
                        if (document == IntPtr.Zero) return failed(PdfiumNative.FPDF_GetLastError());
                        try
                        {
                            return opened(document);
                        }
                        finally
                        {
                            PdfiumNative.FPDF_CloseDocument(document);
                        }
                    }
                }
            }
        }
        finally
        {
            if (secret is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>Initialises PDFium once per process. Caller holds <see cref="Gate"/>.</summary>
    private static void EnsureLibrary()
    {
        if (_libraryInitialized) return;
        PdfiumNative.FPDF_InitLibrary();
        _libraryInitialized = true;
    }

    /// <summary>Returns the cached document for <paramref name="pdf"/>, opening (and evicting) as needed. Caller holds <see cref="Gate"/>.</summary>
    private PdfiumDocument GetDocument(byte[] pdf)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_byBuffer.TryGetValue(pdf, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value;
        }

        EnsureLibrary();

        var doc = PdfiumDocument.Open(pdf);
        _byBuffer[pdf] = _lru.AddFirst(doc);

        while (_lru.Count > MaxOpenDocuments)
        {
            var last = _lru.Last!;
            _lru.RemoveLast();
            _byBuffer.Remove(last.Value.Buffer);
            last.Value.Dispose();
        }
        return doc;
    }

    internal static byte[] EncodePng(RenderedPage page)
    {
        var info = new SKImageInfo(page.Width, page.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var image = SKImage.FromPixelCopy(info, page.Bgra, page.Stride);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// A PDF held open in PDFium. The source array stays pinned for the document's lifetime because
    /// PDFium reads from the buffer lazily rather than copying it.
    /// </summary>
    private sealed class PdfiumDocument : IDisposable
    {
        // FPDF_FORMFILLINFO is a large struct of optional callbacks; version 1 plus all-null callbacks
        // is a valid "no host integration" environment. Oversized and zeroed so layout drift is harmless.
        private const int FormFillInfoSize = 512;

        private readonly GCHandle _pin;
        private IntPtr _document;
        private IntPtr _formInfo;
        private IntPtr _form;

        private PdfiumDocument(byte[] buffer, GCHandle pin, IntPtr document, int pageCount)
        {
            Buffer = buffer;
            _pin = pin;
            _document = document;
            PageCount = pageCount;
        }

        public byte[] Buffer { get; }

        public int PageCount { get; }

        public IntPtr Handle => _document;

        public static PdfiumDocument Open(byte[] buffer)
        {
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var document = PdfiumNative.FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (nuint)buffer.Length, IntPtr.Zero);
            if (document == IntPtr.Zero)
            {
                var error = PdfiumNative.FPDF_GetLastError();
                pin.Free();
                throw new InvalidOperationException($"PDFium could not open the document ({DescribeError(error)}).");
            }

            var result = new PdfiumDocument(buffer, pin, document, PdfiumNative.FPDF_GetPageCount(document));
            result.InitFormFill();
            return result;
        }

        /// <summary>
        /// Sets up the form-fill environment so AcroForm widgets are drawn (as PDFtoImage's
        /// <c>WithFormFill</c> did). Failure is non-fatal: pages still render, minus field widgets.
        /// </summary>
        private void InitFormFill()
        {
            _formInfo = Marshal.AllocHGlobal(FormFillInfoSize);
            unsafe { new Span<byte>((void*)_formInfo, FormFillInfoSize).Clear(); }
            Marshal.WriteInt32(_formInfo, 1); // FPDF_FORMFILLINFO.version
            _form = PdfiumNative.FPDFDOC_InitFormFillEnvironment(_document, _formInfo);
            if (_form != IntPtr.Zero) PdfiumNative.FPDF_RemoveFormFieldHighlight(_form);
        }

        public PdfPageSize[] PageSizes()
        {
            var sizes = new PdfPageSize[PageCount];
            for (var i = 0; i < sizes.Length; i++)
            {
                // Falls back to A4 for a page whose box can't be read, so layout never divides by zero.
                sizes[i] = PdfiumNative.FPDF_GetPageSizeByIndexF(_document, i, out var size) != 0 && size.Width > 0 && size.Height > 0
                    ? new PdfPageSize(size.Width, size.Height)
                    : new PdfPageSize(595.276, 841.89);
            }
            return sizes;
        }

        /// <summary>Renders the page at <paramref name="dpi"/> or, when that is 0, at <paramref name="pixelsPerPoint"/>, into
        /// <paramref name="reuse"/> when it is large enough (pinned for the call), else into a new pinned array; the result's
        /// buffer may then be longer than <c>Stride * Height</c>. More than <paramref name="maxPixels"/> pixels is refused
        /// before anything is allocated.</summary>
        public RenderedPage Render(int pageIndex, int dpi, double pixelsPerPoint, PdfRenderOptions options, byte[]? reuse, long maxPixels)
        {
            if ((uint)pageIndex >= (uint)PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), $"Page index {pageIndex} is out of range (0..{PageCount - 1}).");

            var page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"PDFium could not load page {pageIndex} ({DescribeError(PdfiumNative.FPDF_GetLastError())}).");

            var pin = default(GCHandle);
            try
            {
                // Page size is in points and already honours /Rotate. The point size is rounded to whole
                // points and then scaled (truncating) to the requested DPI, which reproduces the pixel
                // dimensions PDFtoImage used, so switching renderers never shifts layout by a pixel.
                // A fractional scale (dpi 0) sizes the same way, without the whole-DPI step.
                var (pointsW, pointsH) = (PdfiumNative.FPDF_GetPageWidthF(page), PdfiumNative.FPDF_GetPageHeightF(page));
                if (dpi <= 0 && !(float.IsFinite(pointsW) && float.IsFinite(pointsH)))
                    throw new InvalidOperationException($"Page {pageIndex} has no usable size.");
                var width = dpi > 0 ? ScaleToPixels(pointsW, dpi) : (int)PixelsAt(pointsW, pixelsPerPoint);
                var height = dpi > 0 ? ScaleToPixels(pointsH, dpi) : (int)PixelsAt(pointsH, pixelsPerPoint);
                var (stride, length) = BitmapLayout(width, height, maxPixels);

                // PDFium draws straight into this (pinned) array, so there is no copy-out step. A caller's buffer that
                // is large enough is reused (pinned for this call only), so rendering page after page allocates nothing.
                byte[] pixels;
                if (reuse is not null && reuse.Length >= length)
                {
                    pixels = reuse;
                    pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                }
                else
                {
                    pixels = GC.AllocateUninitializedArray<byte>((int)length, pinned: true);
                }
                var bitmap = PdfiumNative.FPDFBitmap_CreateEx(
                    width, height, PdfiumNative.BitmapBgra, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), stride);
                if (bitmap == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium could not initialize the rendering bitmap.");

                var flags = PdfiumNative.FpdfAnnot;
                if (options.ColorMode == PdfRenderColorMode.Grayscale) flags |= PdfiumNative.FpdfGrayscale;
                if (options.ForPrinting) flags |= PdfiumNative.FpdfPrinting;

                // Recolouring edits only this transient page object tree (no content is regenerated), and
                // the page is closed below, so the document itself never changes.
                if (options.ColorMode == PdfRenderColorMode.BlackText)
                    BlackenText(page, PdfiumNative.FPDFPage_CountObjects(page), static (owner, i) => PdfiumNative.FPDFPage_GetObject(owner, i));

                try
                {
                    PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, White);
                    PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, flags);
                    if (_form != IntPtr.Zero)
                        PdfiumNative.FPDF_FFLDraw(_form, bitmap, page, 0, 0, width, height, 0, flags);
                }
                finally
                {
                    PdfiumNative.FPDFBitmap_Destroy(bitmap);
                }

                return new RenderedPage(width, height, stride, pixels);
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                PdfiumNative.FPDF_ClosePage(page);
            }
        }

        public void Dispose()
        {
            if (_document == IntPtr.Zero) return;

            if (_form != IntPtr.Zero)
            {
                PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_form);
                _form = IntPtr.Zero;
            }
            PdfiumNative.FPDF_CloseDocument(_document);
            _document = IntPtr.Zero;
            if (_formInfo != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_formInfo);
                _formInfo = IntPtr.Zero;
            }
            _pin.Free();
        }

        /// <summary>
        /// Sets the fill and stroke of every text object to black (keeping its opacity), descending into
        /// form XObjects, where headers and footers often live.
        /// </summary>
        private static void BlackenText(IntPtr owner, int count, Func<IntPtr, int, IntPtr> getObject)
        {
            for (var i = 0; i < count; i++)
            {
                var obj = getObject(owner, i);
                if (obj == IntPtr.Zero) continue;

                switch (PdfiumNative.FPDFPageObj_GetType(obj))
                {
                    case PdfiumNative.PageObjText:
                        var fillAlpha = PdfiumNative.FPDFPageObj_GetFillColor(obj, out _, out _, out _, out var fa) != 0 ? fa : 255;
                        var strokeAlpha = PdfiumNative.FPDFPageObj_GetStrokeColor(obj, out _, out _, out _, out var sa) != 0 ? sa : 255;
                        PdfiumNative.FPDFPageObj_SetFillColor(obj, 0, 0, 0, fillAlpha);
                        PdfiumNative.FPDFPageObj_SetStrokeColor(obj, 0, 0, 0, strokeAlpha);
                        break;
                    case PdfiumNative.PageObjForm:
                        BlackenText(obj, PdfiumNative.FPDFFormObj_CountObjects(obj),
                            static (form, j) => PdfiumNative.FPDFFormObj_GetObject(form, (uint)j));
                        break;
                }
            }
        }

        private static int ScaleToPixels(float points, int dpi) =>
            Math.Max(1, (int)(Math.Round((double)points) * dpi / 72.0));

        internal static string DescribeError(nuint code) => code switch
        {
            1 => "unknown error",
            2 => "file not found or could not be opened",
            3 => "file not in PDF format or corrupted",
            4 => "password required or incorrect password",
            5 => "unsupported security scheme",
            6 => "page not found or content error",
            _ => $"error {code}",
        };
    }
}

/// <summary>
/// Renders page after page into one caller-owned buffer (for work that renders many pages in turn, such as a comparison),
/// under the renderer's PDFium gate and document cache.
/// </summary>
internal interface IPdfPageBufferRenderer
{
    /// <summary>
    /// The page rendered (default options) at <paramref name="pixelsPerPoint"/> (any positive scale, so a huge page still
    /// fits a pixel budget: each side is its whole points × the scale, truncated, at least 1; see
    /// <see cref="PdfiumRenderer.PixelsAt"/>), drawn into <paramref name="reuse"/> when it holds the page (else into a new
    /// array, which the caller can keep for the next page). The result's <see cref="RenderedPage.Bgra"/> is that buffer,
    /// possibly longer than <c>Stride * Height</c>; it is overwritten by the next render into it, so the caller must be done
    /// with the result first. A page that would exceed <paramref name="maxPixels"/> (its real size, read under the gate) is
    /// refused with <see cref="InvalidOperationException"/> before anything is allocated.
    /// </summary>
    Task<RenderedPage> RenderPageIntoAsync(byte[] pdf, int pageIndex, double pixelsPerPoint, long maxPixels, byte[]? reuse,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Lets other Core services run native PDFium work against the renderer's already-open document
/// for a buffer, under the process-wide PDFium gate.
/// </summary>
internal interface IPdfiumDocumentHost
{
    /// <summary>
    /// Runs <paramref name="work"/> with the raw <c>FPDF_DOCUMENT</c> handle and page count of
    /// <paramref name="pdf"/> (opened on demand and cached like a render would). The gate is held for
    /// the duration, so keep it short, and neither keep the handle nor close it after returning.
    /// </summary>
    T WithDocument<T>(byte[] pdf, Func<IntPtr, int, T> work);
}
