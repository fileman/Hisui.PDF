using System.Runtime.InteropServices;

namespace Hisui.Pdf.Core.Native;

/// <summary>
/// Minimal P/Invoke surface over the PDFium binary shipped by the <c>bblanchon.PDFium.*</c> packages
/// (the same <c>pdfium</c> library PDFtoImage loads). Only what <see cref="Services.PdfiumRenderer"/>
/// and <see cref="Services.PdfTextExtractor"/> need is declared. PDFium is not thread-safe: every call must happen under
/// <see cref="Services.PdfiumRenderer"/>'s process-wide gate.
/// </summary>
internal static partial class PdfiumNative
{
    private const string Lib = "pdfium";

    /// <summary><c>FPDF_ANNOT</c>: render annotations as well as page content.</summary>
    public const int FpdfAnnot = 0x01;

    /// <summary><c>FPDF_GRAYSCALE</c>: render in shades of grey.</summary>
    public const int FpdfGrayscale = 0x08;

    /// <summary><c>FPDF_PRINTING</c>: render for printing (annotation print flags apply).</summary>
    public const int FpdfPrinting = 0x800;

    /// <summary><c>FPDF_PAGEOBJ_TEXT</c>.</summary>
    public const int PageObjText = 1;

    /// <summary><c>FPDF_PAGEOBJ_FORM</c>.</summary>
    public const int PageObjForm = 5;

    /// <summary><c>FPDFBitmap_BGRA</c>: 4 bytes per pixel, byte order B, G, R, A.</summary>
    public const int BitmapBgra = 4;

    [LibraryImport(Lib)]
    public static partial void FPDF_InitLibrary();

    [LibraryImport(Lib)]
    public static partial IntPtr FPDF_LoadMemDocument64(IntPtr dataBuf, nuint size, IntPtr password);

    [LibraryImport(Lib)]
    public static partial void FPDF_CloseDocument(IntPtr document);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageCount(IntPtr document);

    /// <summary><c>FPDF_ERR_PASSWORD</c>: the password is required or wrong.</summary>
    public const int ErrPassword = 4;

    /// <summary><c>FPDF_REMOVE_SECURITY</c> (fpdf_save.h): save without the security handler, decrypted.</summary>
    public const uint FpdfRemoveSecurity = 1 << 2;

    /// <summary>Writes <paramref name="document"/> through <paramref name="fileWrite"/>; non-zero on success.</summary>
    [LibraryImport(Lib)]
    public static unsafe partial int FPDF_SaveAsCopy(IntPtr document, FileWrite* fileWrite, CULong flags);

    /// <summary>
    /// <c>FPDF_FILEWRITE</c> (version 1: <c>version</c>, <c>WriteBlock</c>), then a field of this app's own: PDFium passes
    /// the struct's address back to <c>WriteBlock</c>, which finds where to write in <see cref="Output"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct FileWrite
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<FileWrite*, void*, CULong, int> WriteBlock;
        public IntPtr Output;
    }

    [LibraryImport(Lib)]
    public static partial nuint FPDF_GetLastError();

    /// <summary>Revision of the document's standard security handler; -1 when it is not encrypted.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_GetSecurityHandlerRevision(IntPtr document);

    [LibraryImport(Lib)]
    public static partial IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [LibraryImport(Lib)]
    public static partial void FPDF_ClosePage(IntPtr page);

    [LibraryImport(Lib)]
    public static partial float FPDF_GetPageWidthF(IntPtr page);

    [LibraryImport(Lib)]
    public static partial float FPDF_GetPageHeightF(IntPtr page);

    [LibraryImport(Lib)]
    public static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

    [LibraryImport(Lib)]
    public static partial int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [LibraryImport(Lib)]
    public static partial void FPDFBitmap_Destroy(IntPtr bitmap);

    [LibraryImport(Lib)]
    public static partial void FPDF_RenderPageBitmap(
        IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)]
    public static partial IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr document, IntPtr formInfo);

    [LibraryImport(Lib)]
    public static partial void FPDFDOC_ExitFormFillEnvironment(IntPtr formHandle);

    [LibraryImport(Lib)]
    public static partial void FPDF_RemoveFormFieldHighlight(IntPtr formHandle);

    [LibraryImport(Lib)]
    public static partial void FPDF_FFLDraw(
        IntPtr formHandle, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageSizeByIndexF(IntPtr document, int pageIndex, out FsSizeF size);

    /// <summary>FS_SIZEF: width, height in points.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FsSizeF
    {
        public float Width, Height;
    }

    // ── page objects (fpdf_edit.h) ───────────────────────────────────────────

    [LibraryImport(Lib)]
    public static partial int FPDFPage_CountObjects(IntPtr page);

    [LibraryImport(Lib)]
    public static partial IntPtr FPDFPage_GetObject(IntPtr page, int index);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetType(IntPtr pageObject);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetFillColor(IntPtr pageObject, out uint r, out uint g, out uint b, out uint a);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetStrokeColor(IntPtr pageObject, out uint r, out uint g, out uint b, out uint a);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetFillColor(IntPtr pageObject, uint r, uint g, uint b, uint a);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetStrokeColor(IntPtr pageObject, uint r, uint g, uint b, uint a);

    [LibraryImport(Lib)]
    public static partial int FPDFFormObj_CountObjects(IntPtr formObject);

    [LibraryImport(Lib)]
    public static partial IntPtr FPDFFormObj_GetObject(IntPtr formObject, uint index);

    /// <summary><c>FPDF_PAGEOBJ_PATH</c>.</summary>
    public const int PageObjPath = 2;

    /// <summary><c>FPDF_PAGEOBJ_IMAGE</c> (an image XObject or an inline image).</summary>
    public const int PageObjImage = 3;

    /// <summary><c>FPDF_PAGEOBJ_SHADING</c>.</summary>
    public const int PageObjShading = 4;

    /// <summary><c>FPDF_TEXTRENDERMODE_INVISIBLE</c>: text drawn with neither fill nor stroke (an OCR layer).</summary>
    public const int TextRenderModeInvisible = 3;

    /// <summary>FS_MATRIX: <c>|a c e| |b d f|</c>, floats.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FsMatrix
    {
        public float A, B, C, D, E, F;
    }

    /// <summary>The object's axis-aligned bounding box in page space (y up). Returns 0 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetBounds(IntPtr pageObject, out float left, out float bottom, out float right, out float top);

    /// <summary>The object's matrix (page space for page-level objects: the CTM at an image's or form's Do). Returns 0 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetMatrix(IntPtr pageObject, out FsMatrix matrix);

    /// <summary>Image size in pixels. Returns 0 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFImageObj_GetImagePixelSize(IntPtr imageObject, out uint width, out uint height);

    /// <summary>The page text object a character of the text page comes from (IntPtr.Zero for a generated character).</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr FPDFText_GetTextObject(IntPtr textPage, int index);

    /// <summary>The font of a text object (owned by the document; IntPtr.Zero on failure).</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr FPDFTextObj_GetFont(IntPtr textObject);

    /// <summary>
    /// The decoded font program embedded for <paramref name="font"/>. Call with an empty buffer for the size in
    /// <paramref name="outLength"/>. Returns 0 on failure (a font that is not embedded, for one).
    /// </summary>
    [LibraryImport(Lib)]
    public static unsafe partial int FPDFFont_GetFontData(IntPtr font, byte* buffer, nuint length, out nuint outLength);

    /// <summary>
    /// 1 when the character's font gives no Unicode for it (no /ToUnicode and no usable encoding), so PDFium fell
    /// back to reporting the raw character code; 0 when it is mapped, -1 on error.
    /// </summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_HasUnicodeMapError(IntPtr textPage, int index);

    /// <summary>One of <c>FPDF_TEXTRENDERMODE_*</c>, -1 when unknown.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFTextObj_GetTextRenderMode(IntPtr textObject);

    /// <summary>The page's /MediaBox in page space. Returns 0 when it has none.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFPage_GetMediaBox(IntPtr page, out float left, out float bottom, out float right, out float top);

    /// <summary>Number of signature fields in the document, -1 on error.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_GetSignatureCount(IntPtr document);

    // ── text API (fpdf_text.h) ───────────────────────────────────────────────

    [LibraryImport(Lib)]
    public static partial IntPtr FPDFText_LoadPage(IntPtr page);

    [LibraryImport(Lib)]
    public static partial void FPDFText_ClosePage(IntPtr textPage);

    [LibraryImport(Lib)]
    public static partial int FPDFText_CountChars(IntPtr textPage);

    [LibraryImport(Lib)]
    public static partial uint FPDFText_GetUnicode(IntPtr textPage, int index);

    [LibraryImport(Lib)]
    public static partial double FPDFText_GetFontSize(IntPtr textPage, int index);

    /// <summary>
    /// "Loose" glyph box: the glyph's advance by the font's ascent-to-descent, in unrotated page space, so it has
    /// the same height for every glyph of a font at a given size. Returns 0 on failure.
    /// </summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_GetLooseCharBox(IntPtr textPage, int index, out FsRectF rect);

    /// <summary>The glyph's fill colour, 0–255 per channel. Returns 0 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_GetFillColor(IntPtr textPage, int index, out uint r, out uint g, out uint b, out uint a);

    /// <summary>The glyph's font weight (400 normal, 700 bold), or -1 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_GetFontWeight(IntPtr textPage, int index);

    /// <summary>
    /// The glyph's font name (UTF-8, NUL-terminated) into <paramref name="buffer"/>, and its descriptor flags.
    /// Returns the buffer length needed; 0 on failure.
    /// </summary>
    [LibraryImport(Lib)]
    public static partial uint FPDFText_GetFontInfo(IntPtr textPage, int index, Span<byte> buffer, uint length, out int flags);

    /// <summary>FS_RECTF: left, top, right, bottom (page space, y up).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FsRectF
    {
        public float Left, Top, Right, Bottom;
    }

    /// <summary>Glyph box in unrotated page space (origin bottom-left, y up). Returns 0 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_GetCharBox(IntPtr textPage, int index, out double left, out double right, out double bottom, out double top);

    /// <summary>Rotation of the glyph's text matrix in radians, counter-clockwise in page space; -1 on failure.</summary>
    [LibraryImport(Lib)]
    public static partial float FPDFText_GetCharAngle(IntPtr textPage, int index);

    /// <summary>Copies up to <paramref name="count"/> UTF-16 units (plus a terminating NUL) into <paramref name="result"/>; returns units written including the NUL.</summary>
    [LibraryImport(Lib)]
    public static unsafe partial int FPDFText_GetText(IntPtr textPage, int startIndex, int count, char* result);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_GetRotation(IntPtr page);

    /// <summary>Maps page-space coordinates to device space (integers, hence the caller-chosen large size for precision).</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_PageToDevice(
        IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);
}
