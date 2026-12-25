using System.Runtime.InteropServices;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>
/// The parts of PDFium (pdfium.dll from bblanchon.PDFium.Win32) the PDF editor uses. Signatures follow the
/// headers shipped in that package. PDFium isn't thread-safe: call these only on <see cref="PdfiumThread"/>.
/// </summary>
internal static unsafe partial class Pdfium
{
    private const string Lib = "pdfium";

    // ---- Constants (fpdfview.h, fpdf_edit.h, fpdf_annot.h, fpdf_formfill.h, fpdf_save.h, fpdf_text.h) ----

    public const int ERR_PASSWORD = 4;

    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_PRINTING = 0x800;
    public const int FPDF_RENDER_LIMITEDIMAGECACHE = 0x200;

    public const int BitmapBGR = 2;
    public const int BitmapBGRA = 4;

    public const int PAGEOBJ_TEXT = 1;
    public const int PAGEOBJ_PATH = 2;
    public const int PAGEOBJ_IMAGE = 3;
    public const int PAGEOBJ_SHADING = 4;
    public const int PAGEOBJ_FORM = 5;

    public const int FILLMODE_NONE = 0;
    public const int FILLMODE_WINDING = 2;
    public const int LINECAP_ROUND = 1;
    public const int LINEJOIN_ROUND = 1;

    public const int FONT_TRUETYPE = 2;

    public const int TEXTRENDERMODE_FILL = 0;
    public const int TEXTRENDERMODE_INVISIBLE = 3;

    public const int ANNOT_TEXT = 1;
    public const int ANNOT_LINK = 2;
    public const int ANNOT_FREETEXT = 3;
    public const int ANNOT_SQUARE = 5;
    public const int ANNOT_CIRCLE = 6;
    public const int ANNOT_HIGHLIGHT = 9;
    public const int ANNOT_UNDERLINE = 10;
    public const int ANNOT_SQUIGGLY = 11;
    public const int ANNOT_STRIKEOUT = 12;
    public const int ANNOT_INK = 15;
    public const int ANNOT_POPUP = 16;
    public const int ANNOT_WIDGET = 20;

    public const int ANNOT_FLAG_HIDDEN = 1 << 1;
    public const int ANNOT_FLAG_PRINT = 1 << 2;

    public const int ANNOT_COLOR = 0;
    public const int ANNOT_INTERIOR_COLOR = 1;

    public const int FORMFIELD_TEXTFIELD = 6;

    public const int SAVE_INCREMENTAL = 1 << 0;
    public const int SAVE_NO_INCREMENTAL = 1 << 1;
    public const int SAVE_SUBSET_NEW_FONTS = 1 << 3;

    public const int MATCHCASE = 1;
    public const int MATCHWHOLEWORD = 2;

    public const int ACTION_GOTO = 1;
    public const int ACTION_URI = 3;

    // ---- Structs ---------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    public struct LibraryConfig
    {
        public int Version;
        public IntPtr UserFontPaths;
        public IntPtr Isolate;
        public uint V8EmbedderSlot;
        public IntPtr Platform;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsMatrix
    {
        public float A, B, C, D, E, F;

        public FsMatrix(double a, double b, double c, double d, double e, double f)
        {
            A = (float)a;
            B = (float)b;
            C = (float)c;
            D = (float)d;
            E = (float)e;
            F = (float)f;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsRectF
    {
        public float Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsSizeF
    {
        public float Width, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsPointF
    {
        public float X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsQuadPoints
    {
        public float X1, Y1, X2, Y2, X3, Y3, X4, Y4;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileWrite
    {
        public int Version;
        public delegate* unmanaged<FileWrite*, void*, uint, int> WriteBlock;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileAccess
    {
        public uint FileLen;
        public delegate* unmanaged<void*, uint, byte*, uint, int> GetBlock;
        public void* Param;
    }

    /// <summary>FPDF_FORMFILLINFO, version 2 (fpdf_formfill.h). Unused callbacks stay null.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FormFillInfo
    {
        public int Version;
        public IntPtr Release;
        public delegate* unmanaged<FormFillInfo*, IntPtr, double, double, double, double, void> Invalidate;
        public IntPtr OutputSelectedRect;
        public delegate* unmanaged<FormFillInfo*, int, void> SetCursor;
        public delegate* unmanaged<FormFillInfo*, int, IntPtr, int> SetTimer;
        public delegate* unmanaged<FormFillInfo*, int, void> KillTimer;
        public IntPtr GetLocalTime;
        public delegate* unmanaged<FormFillInfo*, void> OnChange;
        public delegate* unmanaged<FormFillInfo*, IntPtr, int, IntPtr> GetPage;
        public delegate* unmanaged<FormFillInfo*, IntPtr, IntPtr> GetCurrentPage;
        public delegate* unmanaged<FormFillInfo*, IntPtr, int> GetRotation;
        public IntPtr ExecuteNamedAction;
        public IntPtr SetTextFieldFocus;
        public delegate* unmanaged<FormFillInfo*, byte*, void> DoURIAction;
        public delegate* unmanaged<FormFillInfo*, int, int, float*, int, void> DoGoToAction;
        public IntPtr JsPlatform;
        public int XfaDisabled;
        public IntPtr DisplayCaret;
        public IntPtr GetCurrentPageIndex;
        public IntPtr SetCurrentPage;
        public IntPtr GotoURL;
        public IntPtr GetPageViewRect;
        public IntPtr PageEvent;
        public IntPtr PopupMenu;
        public IntPtr OpenFile;
        public IntPtr EmailTo;
        public IntPtr UploadTo;
        public IntPtr GetPlatform;
        public IntPtr GetLanguage;
        public IntPtr DownloadFromURL;
        public IntPtr PostRequestURL;
        public IntPtr PutRequestURL;
        public delegate* unmanaged<FormFillInfo*, IntPtr, int, void> OnFocusChange;
        public IntPtr DoURIActionWithKeyboardModifier;
    }

    // ---- Library and documents --------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial void FPDF_InitLibraryWithConfig(LibraryConfig* config);
    [LibraryImport(Lib)] public static partial IntPtr FPDF_LoadMemDocument64(void* data, nuint size, byte* password);
    [LibraryImport(Lib)] public static partial uint FPDF_GetLastError();
    [LibraryImport(Lib)] public static partial void FPDF_CloseDocument(IntPtr document);
    [LibraryImport(Lib)] public static partial IntPtr FPDF_CreateNewDocument();
    [LibraryImport(Lib)] public static partial int FPDF_GetPageCount(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageSizeByIndexF(IntPtr document, int index, FsSizeF* size);
    [LibraryImport(Lib)] public static partial uint FPDF_GetDocPermissions(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDF_GetSecurityHandlerRevision(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDF_GetSignatureCount(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDF_GetFormType(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDF_SaveAsCopy(IntPtr document, FileWrite* fileWrite, uint flags);
    [LibraryImport(Lib)] public static partial int FPDF_ImportPagesByIndex(IntPtr dest, IntPtr src, int* indices, uint length, int index);
    [LibraryImport(Lib)] public static partial int FPDF_MovePages(IntPtr document, int* indices, uint length, int destIndex);
    [LibraryImport(Lib)] public static partial uint FPDF_GetPageLabel(IntPtr document, int index, void* buffer, uint length);

    // ---- Pages and rendering ----------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial IntPtr FPDF_LoadPage(IntPtr document, int index);
    [LibraryImport(Lib)] public static partial void FPDF_ClosePage(IntPtr page);
    [LibraryImport(Lib)] public static partial float FPDF_GetPageWidthF(IntPtr page);
    [LibraryImport(Lib)] public static partial float FPDF_GetPageHeightF(IntPtr page);
    [LibraryImport(Lib)] public static partial int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, int* deviceX, int* deviceY);
    [LibraryImport(Lib)] public static partial IntPtr FPDFPage_New(IntPtr document, int index, double width, double height);
    [LibraryImport(Lib)] public static partial void FPDFPage_Delete(IntPtr document, int index);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetRotation(IntPtr page);
    [LibraryImport(Lib)] public static partial void FPDFPage_SetRotation(IntPtr page, int rotate);
    [LibraryImport(Lib)] public static partial int FPDFPage_GenerateContent(IntPtr page);

    [LibraryImport(Lib)] public static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);
    [LibraryImport(Lib)] public static partial IntPtr FPDFBitmap_Create(int width, int height, int alpha);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [LibraryImport(Lib)] public static partial void* FPDFBitmap_GetBuffer(IntPtr bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_GetStride(IntPtr bitmap);
    [LibraryImport(Lib)] public static partial void FPDFBitmap_Destroy(IntPtr bitmap);
    [LibraryImport(Lib)] public static partial void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    // ---- Text pages --------------------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial IntPtr FPDFText_LoadPage(IntPtr page);
    [LibraryImport(Lib)] public static partial void FPDFText_ClosePage(IntPtr textPage);
    [LibraryImport(Lib)] public static partial int FPDFText_CountChars(IntPtr textPage);
    [LibraryImport(Lib)] public static partial uint FPDFText_GetUnicode(IntPtr textPage, int index);
    [LibraryImport(Lib)] public static partial IntPtr FPDFText_GetTextObject(IntPtr textPage, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_IsGenerated(IntPtr textPage, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_HasUnicodeMapError(IntPtr textPage, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_GetLooseCharBox(IntPtr textPage, int index, FsRectF* rect);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharBox(IntPtr textPage, int index, double* left, double* right, double* bottom, double* top);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharOrigin(IntPtr textPage, int index, double* x, double* y);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharIndexAtPos(IntPtr textPage, double x, double y, double xTolerance, double yTolerance);
    [LibraryImport(Lib)] public static partial int FPDFText_GetText(IntPtr textPage, int start, int count, char* result);
    [LibraryImport(Lib)] public static partial int FPDFText_CountRects(IntPtr textPage, int start, int count);
    [LibraryImport(Lib)] public static partial int FPDFText_GetRect(IntPtr textPage, int index, double* left, double* top, double* right, double* bottom);
    [LibraryImport(Lib)] public static partial IntPtr FPDFText_FindStart(IntPtr textPage, char* what, uint flags, int start);
    [LibraryImport(Lib)] public static partial int FPDFText_FindNext(IntPtr search);
    [LibraryImport(Lib)] public static partial int FPDFText_GetSchResultIndex(IntPtr search);
    [LibraryImport(Lib)] public static partial int FPDFText_GetSchCount(IntPtr search);
    [LibraryImport(Lib)] public static partial void FPDFText_FindClose(IntPtr search);

    // ---- Page objects ------------------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial int FPDFPage_CountObjects(IntPtr page);
    [LibraryImport(Lib)] public static partial IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [LibraryImport(Lib)] public static partial int FPDFPage_InsertObjectAtIndex(IntPtr page, IntPtr obj, nuint index);
    [LibraryImport(Lib)] public static partial int FPDFPage_RemoveObject(IntPtr page, IntPtr obj);
    [LibraryImport(Lib)] public static partial void FPDFPageObj_Destroy(IntPtr obj);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetType(IntPtr obj);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetIsActive(IntPtr obj, int* active);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetIsActive(IntPtr obj, int active);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetStrokeColor(IntPtr obj, uint* r, uint* g, uint* b, uint* a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetStrokeWidth(IntPtr obj, float* width);
    [LibraryImport(Lib)] public static partial int FPDFPath_GetDrawMode(IntPtr path, int* fillMode, int* stroke);
    [LibraryImport(Lib)] public static partial int FPDFPath_CountSegments(IntPtr path);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetMatrix(IntPtr obj, FsMatrix* matrix);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetMatrix(IntPtr obj, FsMatrix* matrix);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetBounds(IntPtr obj, float* left, float* bottom, float* right, float* top);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetFillColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetFillColor(IntPtr obj, uint* r, uint* g, uint* b, uint* a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetStrokeColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetStrokeWidth(IntPtr obj, float width);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetLineJoin(IntPtr obj, int join);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetLineCap(IntPtr obj, int cap);

    [LibraryImport(Lib)] public static partial IntPtr FPDFPageObj_CreateNewPath(float x, float y);
    [LibraryImport(Lib)] public static partial IntPtr FPDFPageObj_CreateNewRect(float x, float y, float w, float h);
    [LibraryImport(Lib)] public static partial int FPDFPath_MoveTo(IntPtr path, float x, float y);
    [LibraryImport(Lib)] public static partial int FPDFPath_LineTo(IntPtr path, float x, float y);
    [LibraryImport(Lib)] public static partial int FPDFPath_BezierTo(IntPtr path, float x1, float y1, float x2, float y2, float x3, float y3);
    [LibraryImport(Lib)] public static partial int FPDFPath_Close(IntPtr path);
    [LibraryImport(Lib)] public static partial int FPDFPath_SetDrawMode(IntPtr path, int fillMode, int stroke);

    [LibraryImport(Lib)] public static partial IntPtr FPDFPageObj_NewImageObj(IntPtr document);
    [LibraryImport(Lib)] public static partial int FPDFImageObj_SetBitmap(IntPtr* pages, int count, IntPtr image, IntPtr bitmap);
    [LibraryImport(Lib)] public static partial int FPDFImageObj_LoadJpegFileInline(IntPtr* pages, int count, IntPtr image, FileAccess* access);
    [LibraryImport(Lib)] public static partial int FPDFImageObj_GetImagePixelSize(IntPtr image, uint* width, uint* height);

    [LibraryImport(Lib)] public static partial IntPtr FPDFText_LoadFont(IntPtr document, byte* data, uint size, int fontType, int cid);
    [LibraryImport(Lib)] public static partial IntPtr FPDFText_LoadStandardFont(IntPtr document, byte* name);
    [LibraryImport(Lib)] public static partial void FPDFFont_Close(IntPtr font);
    [LibraryImport(Lib)] public static partial IntPtr FPDFPageObj_CreateTextObj(IntPtr document, IntPtr font, float size);
    [LibraryImport(Lib)] public static partial int FPDFText_SetText(IntPtr textObject, char* text);
    [LibraryImport(Lib)] public static partial int FPDFTextObj_GetTextRenderMode(IntPtr textObject);
    [LibraryImport(Lib)] public static partial int FPDFTextObj_SetTextRenderMode(IntPtr textObject, int mode);
    [LibraryImport(Lib)] public static partial uint FPDFTextObj_GetText(IntPtr textObject, IntPtr textPage, char* buffer, uint length);
    [LibraryImport(Lib)] public static partial IntPtr FPDFTextObj_GetFont(IntPtr textObject);
    [LibraryImport(Lib)] public static partial int FPDFTextObj_GetFontSize(IntPtr textObject, float* size);

    [LibraryImport(Lib)] public static partial nuint FPDFFont_GetBaseFontName(IntPtr font, byte* buffer, nuint length);
    [LibraryImport(Lib)] public static partial nuint FPDFFont_GetFamilyName(IntPtr font, byte* buffer, nuint length);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetIsEmbedded(IntPtr font);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetFlags(IntPtr font);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetWeight(IntPtr font);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetItalicAngle(IntPtr font, int* angle);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetAscent(IntPtr font, float size, float* ascent);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetDescent(IntPtr font, float size, float* descent);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetGlyphWidth(IntPtr font, uint glyph, float size, float* width);

    // ---- Annotations -------------------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetAnnotCount(IntPtr page);
    [LibraryImport(Lib)] public static partial IntPtr FPDFPage_GetAnnot(IntPtr page, int index);
    [LibraryImport(Lib)] public static partial void FPDFPage_CloseAnnot(IntPtr annot);
    [LibraryImport(Lib)] public static partial int FPDFPage_RemoveAnnot(IntPtr page, int index);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetSubtype(IntPtr annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetColor(IntPtr annot, int type, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetColor(IntPtr annot, int type, uint* r, uint* g, uint* b, uint* a);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, FsQuadPoints* quad);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetRect(IntPtr annot, FsRectF* rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetRect(IntPtr annot, FsRectF* rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AddInkStroke(IntPtr annot, FsPointF* points, nuint count);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetBorder(IntPtr annot, float horizontalRadius, float verticalRadius, float width);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetStringValue(IntPtr annot, byte* key, char* value);
    [LibraryImport(Lib)] public static partial uint FPDFAnnot_GetStringValue(IntPtr annot, byte* key, char* buffer, uint length);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFlags(IntPtr annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetFlags(IntPtr annot, int flags);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_HasKey(IntPtr annot, byte* key);

    // ---- Forms -------------------------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr document, FormFillInfo* info);
    [LibraryImport(Lib)] public static partial void FPDFDOC_ExitFormFillEnvironment(IntPtr form);
    [LibraryImport(Lib)] public static partial void FORM_OnAfterLoadPage(IntPtr page, IntPtr form);
    [LibraryImport(Lib)] public static partial void FORM_OnBeforeClosePage(IntPtr page, IntPtr form);
    [LibraryImport(Lib)] public static partial void FPDF_FFLDraw(IntPtr form, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightColor(IntPtr form, int fieldType, uint color);
    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightAlpha(IntPtr form, byte alpha);
    [LibraryImport(Lib)] public static partial int FORM_OnMouseMove(IntPtr form, IntPtr page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDown(IntPtr form, IntPtr page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonUp(IntPtr form, IntPtr page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDoubleClick(IntPtr form, IntPtr page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnKeyDown(IntPtr form, IntPtr page, int keyCode, int modifier);
    [LibraryImport(Lib)] public static partial int FORM_OnKeyUp(IntPtr form, IntPtr page, int keyCode, int modifier);
    [LibraryImport(Lib)] public static partial int FORM_OnChar(IntPtr form, IntPtr page, int ch, int modifier);
    [LibraryImport(Lib)] public static partial int FORM_ForceToKillFocus(IntPtr form);
    [LibraryImport(Lib)] public static partial int FORM_GetFocusedAnnot(IntPtr form, int* pageIndex, IntPtr* annot);
    [LibraryImport(Lib)] public static partial int FORM_CanUndo(IntPtr form, IntPtr page);
    [LibraryImport(Lib)] public static partial int FORM_CanRedo(IntPtr form, IntPtr page);
    [LibraryImport(Lib)] public static partial int FORM_Undo(IntPtr form, IntPtr page);
    [LibraryImport(Lib)] public static partial int FORM_Redo(IntPtr form, IntPtr page);
    [LibraryImport(Lib)] public static partial int FORM_SelectAllText(IntPtr form, IntPtr page);
    [LibraryImport(Lib)] public static partial uint FORM_GetFocusedText(IntPtr form, IntPtr page, void* buffer, uint length);
    [LibraryImport(Lib)] public static partial void FORM_ReplaceSelection(IntPtr form, IntPtr page, char* text);
    [LibraryImport(Lib)] public static partial int FPDFPage_HasFormFieldAtPoint(IntPtr form, IntPtr page, double x, double y);
    [LibraryImport(Lib)] public static partial uint FPDFAnnot_GetFormFieldValue(IntPtr form, IntPtr annot, char* buffer, uint length);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldType(IntPtr form, IntPtr annot);

    // ---- Links and bookmarks -----------------------------------------------------------------------

    [LibraryImport(Lib)] public static partial uint FORM_GetSelectedText(IntPtr form, IntPtr page, void* buffer, uint length);

    [LibraryImport(Lib)] public static partial int FPDFLink_Enumerate(IntPtr page, int* startPos, IntPtr* link);
    [LibraryImport(Lib)] public static partial int FPDFLink_GetAnnotRect(IntPtr link, FsRectF* rect);
    [LibraryImport(Lib)] public static partial IntPtr FPDFLink_GetLinkAtPoint(IntPtr page, double x, double y);
    [LibraryImport(Lib)] public static partial IntPtr FPDFLink_GetDest(IntPtr document, IntPtr link);
    [LibraryImport(Lib)] public static partial IntPtr FPDFLink_GetAction(IntPtr link);
    [LibraryImport(Lib)] public static partial uint FPDFAction_GetType(IntPtr action);
    [LibraryImport(Lib)] public static partial uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, void* buffer, uint length);
    [LibraryImport(Lib)] public static partial IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);
    [LibraryImport(Lib)] public static partial int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);
    [LibraryImport(Lib)] public static partial IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] public static partial IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] public static partial uint FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, uint length);
    [LibraryImport(Lib)] public static partial IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] public static partial IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    // ---- Helpers -----------------------------------------------------------------------------------

    /// <summary>A NUL-terminated ASCII/UTF-8 string for FPDF_BYTESTRING parameters.</summary>
    public static byte[] Bytes(string text)
    {
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(text) + 1];
        System.Text.Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    /// <summary>Reads a UTF-16 string PDFium wrote with the usual "call twice" convention (length in bytes, with the NUL).</summary>
    public static string ReadUtf16(Func<IntPtr, uint, uint> read)
    {
        var length = read(IntPtr.Zero, 0);
        if (length <= 2)
        {
            return "";
        }

        var buffer = new char[(length + 1) / 2];
        fixed (char* p = buffer)
        {
            read((IntPtr)p, length);
        }

        return new string(buffer).TrimEnd('\0');
    }
}
