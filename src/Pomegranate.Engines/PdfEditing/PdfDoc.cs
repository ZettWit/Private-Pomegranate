using System.Runtime.InteropServices;
using System.Text;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>One page of an open document. Survives page moves; the PDFium page handle is loaded on demand.</summary>
public sealed class PageSlot
{
    internal PageSlot(int id, float width, float height)
    {
        Id = id;
        Width = width;
        Height = height;
    }

    /// <summary>Stable for the life of the open document, unlike the page's index.</summary>
    public int Id { get; }

    /// <summary>Displayed size in points (after the page's rotation).</summary>
    public float Width { get; internal set; }

    public float Height { get; internal set; }

    /// <summary>Page space to display space (points, origin top-left, y down). Valid once the page has loaded.</summary>
    public Affine ToDisplay { get; internal set; } = Affine.Identity;

    public Affine ToPage => ToDisplay.Invert();

    internal IntPtr Handle;
    internal long LastUse;

    /// <summary>Page objects were edited: the page stays loaded (closing it would drop the edits) until saved.</summary>
    internal bool Pinned;

    /// <summary>Page objects changed since the content stream was last written.</summary>
    internal bool ContentDirty;

    internal PageText? Text;
    internal PageModel? Model;
    internal bool MatrixKnown;

    /// <summary>Text objects Pomegranate wrote, and the block state that wrote them (to resume editing exactly).</summary>
    internal Dictionary<IntPtr, TextBlockState> TextStates { get; } = [];
}

/// <summary>Where a link goes: a page in this document or a web address.</summary>
public sealed record PdfLink(PdfBox Rect, int PageIndex, string? Uri);

public sealed record PdfBookmark(string Title, int PageIndex, IReadOnlyList<PdfBookmark> Children);

/// <summary>
/// An open PDF in PDFium: pages, rendering, form filling, saving and page operations. Every member must be
/// used on <see cref="PdfiumThread"/>. Events fire on that thread too.
/// </summary>
public sealed unsafe class PdfDoc : IDisposable
{
    private const int MaxLoadedPages = 24;

    private static readonly Dictionary<IntPtr, PdfDoc> ByFormInfo = [];
    private static readonly Dictionary<int, (Timer Timer, PdfDoc Doc, IntPtr Callback)> Timers = [];
    private static int _timerIds;

    [ThreadStatic]
    private static Stream? _saveTarget;

    private readonly List<PageSlot> _slots = [];
    private void* _data;
    private IntPtr _store;
    private Pdfium.FormFillInfo* _formInfo;
    private int _nextSlotId;
    private long _clock;
    private bool _disposed;

    private PdfDoc()
    {
        Fonts = new PdfFonts(this);
        History = new PdfHistory(this);
    }

    public IntPtr Handle { get; private set; }

    public IntPtr Form { get; private set; }

    public PdfFonts Fonts { get; }

    public PdfHistory History { get; }

    public IReadOnlyList<PageSlot> Pages => _slots;

    public int PageCount => _slots.Count;

    /// <summary>PDF permission bits (all set for unencrypted files).</summary>
    public uint Permissions { get; private set; }

    public bool IsEncrypted { get; private set; }

    public bool IsSigned { get; private set; }

    public bool HasForm { get; private set; }

    public bool CanEdit => (Permissions & 8) != 0;

    public bool CanAnnotate => (Permissions & 32) != 0;

    public bool CanFillForms => (Permissions & (32 | 256)) != 0;

    public bool CanAssemble => (Permissions & (8 | 1024)) != 0;

    public bool CanCopy => (Permissions & 16) != 0;

    public bool CanPrint => (Permissions & 4) != 0;

    /// <summary>Comments deleted since the last save (hidden so undo works; removed for real when saving).</summary>
    internal HashSet<(int PageId, string Name)> DeletedAnnotations { get; } = [];

    /// <summary>For PDFium's "current page" questions (form scripts); set by the viewer.</summary>
    public int CurrentPageIndex { get; set; }

    /// <summary>Pages were added, removed, reordered or turned. Fires on the PDFium thread.</summary>
    public event Action? PagesChanged;

    /// <summary>A form field changed. Fires on the PDFium thread.</summary>
    public event Action? FormChanged;

    /// <summary>Part of a page needs redrawing (page space). Fires on the PDFium thread.</summary>
    public event Action<PageSlot, PdfBox>? Invalidated;

    /// <summary>PDFium wants a cursor (FXCT_*: 0 arrow, 3 I-beam, 5 hand).</summary>
    public event Action<int>? CursorRequested;

    public event Action<int>? GoToRequested;

    /// <summary>A form button or link asked to open a web address. The viewer asks the user first.</summary>
    public event Action<string>? UriRequested;

    /// <summary>Opens a PDF from memory. Returns null when it needs a password and <paramref name="password"/> is wrong or missing.</summary>
    public static PdfDoc? Open(ReadOnlySpan<byte> bytes, string? password)
    {
        PdfiumThread.Assert();
        var doc = new PdfDoc();
        doc._data = NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(doc._data, bytes.Length));

        var pw = password is null ? null : Pdfium.Bytes(password);
        fixed (byte* p = pw)
        {
            doc.Handle = Pdfium.FPDF_LoadMemDocument64(doc._data, (nuint)bytes.Length, p);
        }

        if (doc.Handle == IntPtr.Zero)
        {
            var error = Pdfium.FPDF_GetLastError();
            NativeMemory.Free(doc._data);
            doc._data = null;
            if (error == Pdfium.ERR_PASSWORD)
            {
                return null;
            }

            throw new PdfEditorException(error switch
            {
                2 => "The file couldn't be read.",
                3 => "This file isn't a PDF, or it's damaged.",
                5 => "This PDF uses a kind of protection Pomegranate can't open.",
                _ => "This PDF couldn't be opened.",
            });
        }

        doc.Init();
        return doc;
    }

    public static PdfDoc CreateEmpty()
    {
        PdfiumThread.Assert();
        var doc = new PdfDoc { Handle = Pdfium.FPDF_CreateNewDocument() };
        doc.Init();
        return doc;
    }

    private void Init()
    {
        Permissions = Pdfium.FPDF_GetDocPermissions(Handle);
        IsEncrypted = Pdfium.FPDF_GetSecurityHandlerRevision(Handle) > 0;
        IsSigned = Pdfium.FPDF_GetSignatureCount(Handle) > 0;
        HasForm = Pdfium.FPDF_GetFormType(Handle) != 0;

        var count = Pdfium.FPDF_GetPageCount(Handle);
        for (var i = 0; i < count; i++)
        {
            _slots.Add(NewSlot(i));
        }

        _formInfo = (Pdfium.FormFillInfo*)NativeMemory.AllocZeroed((nuint)sizeof(Pdfium.FormFillInfo));
        _formInfo->Version = 2;
        _formInfo->XfaDisabled = 1;
        _formInfo->Invalidate = &OnInvalidate;
        _formInfo->SetCursor = &OnSetCursor;
        _formInfo->SetTimer = &OnSetTimer;
        _formInfo->KillTimer = &OnKillTimer;
        _formInfo->OnChange = &OnFormChange;
        _formInfo->GetPage = &OnGetPage;
        _formInfo->GetCurrentPage = &OnGetCurrentPage;
        _formInfo->GetRotation = &OnGetRotation;
        _formInfo->DoURIAction = &OnDoUriAction;
        _formInfo->DoGoToAction = &OnDoGoToAction;
        ByFormInfo[(IntPtr)_formInfo] = this;
        Form = Pdfium.FPDFDOC_InitFormFillEnvironment(Handle, _formInfo);
        if (Form != IntPtr.Zero)
        {
            // Acrobat's light blue behind fillable fields.
            Pdfium.FPDF_SetFormFieldHighlightColor(Form, 0, 0x00DDE7FF);
            Pdfium.FPDF_SetFormFieldHighlightAlpha(Form, 110);
        }
    }

    private PageSlot NewSlot(int index)
    {
        Pdfium.FsSizeF size;
        if (Pdfium.FPDF_GetPageSizeByIndexF(Handle, index, &size) == 0)
        {
            size = new Pdfium.FsSizeF { Width = 612, Height = 792 };
        }

        return new PageSlot(_nextSlotId++, size.Width, size.Height);
    }

    public int IndexOf(PageSlot slot) => _slots.IndexOf(slot);

    /// <summary>Where an object sits in a page's object list, or -1.</summary>
    internal static int ObjectIndex(IntPtr page, IntPtr obj)
    {
        var count = Pdfium.FPDFPage_CountObjects(page);
        for (var i = 0; i < count; i++)
        {
            if (Pdfium.FPDFPage_GetObject(page, i) == obj)
            {
                return i;
            }
        }

        return -1;
    }

    internal static bool IsActive(IntPtr obj)
    {
        int active;
        return Pdfium.FPDFPageObj_GetIsActive(obj, &active) == 0 || active != 0;
    }

    public PageSlot? SlotById(int id) => _slots.FirstOrDefault(s => s.Id == id);

    // ---- Pages -----------------------------------------------------------------------------------

    /// <summary>The PDFium page handle, loading the page if needed.</summary>
    public IntPtr Load(PageSlot slot)
    {
        PdfiumThread.Assert();
        slot.LastUse = ++_clock;
        if (slot.Handle != IntPtr.Zero)
        {
            return slot.Handle;
        }

        var index = _slots.IndexOf(slot);
        if (index < 0)
        {
            throw new PdfEditorException("That page is no longer in the document.");
        }

        slot.Handle = Pdfium.FPDF_LoadPage(Handle, index);
        if (slot.Handle == IntPtr.Zero)
        {
            throw new PdfEditorException($"Page {index + 1} couldn't be read.");
        }

        if (Form != IntPtr.Zero)
        {
            Pdfium.FORM_OnAfterLoadPage(slot.Handle, Form);
        }

        UpdateGeometry(slot);
        return slot.Handle;
    }

    /// <summary>Works out page space → display space the same way PDFium's renderer does.</summary>
    private void UpdateGeometry(PageSlot slot)
    {
        slot.Width = Pdfium.FPDF_GetPageWidthF(slot.Handle);
        slot.Height = Pdfium.FPDF_GetPageHeightF(slot.Handle);
        const int scale = 1024;
        var sx = Math.Max(1, (int)Math.Round(slot.Width * scale));
        var sy = Math.Max(1, (int)Math.Round(slot.Height * scale));
        int x0, y0, x1, y1, x2, y2;
        Pdfium.FPDF_PageToDevice(slot.Handle, 0, 0, sx, sy, 0, 0, 0, &x0, &y0);
        Pdfium.FPDF_PageToDevice(slot.Handle, 0, 0, sx, sy, 0, 1000, 0, &x1, &y1);
        Pdfium.FPDF_PageToDevice(slot.Handle, 0, 0, sx, sy, 0, 0, 1000, &x2, &y2);
        static double Snap(double v) => Math.Abs(v) < 0.02 ? 0 : Math.Abs(v - 1) < 0.02 ? 1 : Math.Abs(v + 1) < 0.02 ? -1 : v;
        slot.ToDisplay = new Affine(
            Snap((x1 - x0) / (1000.0 * scale) * (slot.Width * scale / sx)),
            Snap((y1 - y0) / (1000.0 * scale) * (slot.Height * scale / sy)),
            Snap((x2 - x0) / (1000.0 * scale) * (slot.Width * scale / sx)),
            Snap((y2 - y0) / (1000.0 * scale) * (slot.Height * scale / sy)),
            x0 * (double)slot.Width / sx,
            y0 * (double)slot.Height / sy);
        slot.MatrixKnown = true;
    }

    /// <summary>The page's text, loaded on demand and dropped whenever the page's content changes.</summary>
    public PageText Text(PageSlot slot)
    {
        var page = Load(slot);
        return slot.Text ??= PageText.Load(page);
    }

    /// <summary>The page's text blocks and selectable objects (built on demand, dropped when the page changes).</summary>
    public PageModel Model(PageSlot slot)
    {
        Load(slot);
        return slot.Model ??= PageModel.Build(this, slot);
    }

    /// <summary>Whether an object is (still) on the page and switched on. Safe with stale handles: it only compares.</summary>
    public bool Contains(PageSlot slot, IntPtr obj)
    {
        var page = Load(slot);
        return ObjectIndex(page, obj) >= 0 && IsActive(obj);
    }

    /// <summary>Call after changing a page's objects: drops cached text and marks the page for saving.</summary>
    internal void ContentChanged(PageSlot slot)
    {
        slot.Text?.Dispose();
        slot.Text = null;
        slot.Model = null;
        slot.ContentDirty = true;
        slot.Pinned = true;
    }

    /// <summary>Unloads pages nobody has looked at for a while, never edited ones.</summary>
    public void TrimPages(PageSlot? keep = null)
    {
        var loaded = _slots.Where(s => s.Handle != IntPtr.Zero && !s.Pinned && s != keep).OrderBy(s => s.LastUse).ToList();
        var excess = _slots.Count(s => s.Handle != IntPtr.Zero) - MaxLoadedPages;
        foreach (var slot in loaded.Take(Math.Max(0, excess)))
        {
            Unload(slot);
        }
    }

    private void Unload(PageSlot slot)
    {
        if (slot.Handle == IntPtr.Zero)
        {
            return;
        }

        slot.Text?.Dispose();
        slot.Text = null;
        slot.Model = null;
        slot.TextStates.Clear();
        if (Form != IntPtr.Zero)
        {
            Pdfium.FORM_OnBeforeClosePage(slot.Handle, Form);
        }

        Pdfium.FPDF_ClosePage(slot.Handle);
        slot.Handle = IntPtr.Zero;
    }

    // ---- Rendering ---------------------------------------------------------------------------------

    /// <summary>
    /// Renders part of a page: the device rectangle (x, y, w, h) of the page drawn at <paramref name="scale"/>
    /// pixels per point. Returns BGRA pixels, top-down, stride w·4.
    /// </summary>
    public byte[] Render(PageSlot slot, double scale, int x, int y, int w, int h, bool printing = false)
    {
        var page = Load(slot);
        var fullW = Math.Max(1, (int)Math.Round(slot.Width * scale));
        var fullH = Math.Max(1, (int)Math.Round(slot.Height * scale));
        var pixels = new byte[w * h * 4];
        var flags = Pdfium.FPDF_ANNOT | (printing ? Pdfium.FPDF_PRINTING : 0);
        fixed (byte* p = pixels)
        {
            var bitmap = Pdfium.FPDFBitmap_CreateEx(w, h, Pdfium.BitmapBGRA, p, w * 4);
            if (bitmap == IntPtr.Zero)
            {
                throw new PdfEditorException("Not enough memory to draw this page.");
            }

            try
            {
                Pdfium.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
                Pdfium.FPDF_RenderPageBitmap(bitmap, page, -x, -y, fullW, fullH, 0, flags);
                if (Form != IntPtr.Zero)
                {
                    Pdfium.FPDF_FFLDraw(Form, bitmap, page, -x, -y, fullW, fullH, 0, flags);
                }
            }
            finally
            {
                Pdfium.FPDFBitmap_Destroy(bitmap);
            }
        }

        return pixels;
    }

    // ---- Links, bookmarks, fields --------------------------------------------------------------------

    public IReadOnlyList<PdfLink> Links(PageSlot slot)
    {
        var page = Load(slot);
        var links = new List<PdfLink>();
        var position = 0;
        IntPtr link;
        while (Pdfium.FPDFLink_Enumerate(page, &position, &link) != 0 && links.Count < 5000)
        {
            Pdfium.FsRectF rect;
            if (Pdfium.FPDFLink_GetAnnotRect(link, &rect) == 0)
            {
                continue;
            }

            var box = new PdfBox(rect.Left, rect.Bottom, rect.Right, rect.Top).Normalized();
            var dest = Pdfium.FPDFLink_GetDest(Handle, link);
            if (dest != IntPtr.Zero)
            {
                links.Add(new PdfLink(box, Pdfium.FPDFDest_GetDestPageIndex(Handle, dest), null));
                continue;
            }

            var action = Pdfium.FPDFLink_GetAction(link);
            if (action == IntPtr.Zero)
            {
                continue;
            }

            switch (Pdfium.FPDFAction_GetType(action))
            {
                case Pdfium.ACTION_GOTO:
                    var target = Pdfium.FPDFAction_GetDest(Handle, action);
                    if (target != IntPtr.Zero)
                    {
                        links.Add(new PdfLink(box, Pdfium.FPDFDest_GetDestPageIndex(Handle, target), null));
                    }

                    break;
                case Pdfium.ACTION_URI:
                    var length = Pdfium.FPDFAction_GetURIPath(Handle, action, null, 0);
                    if (length > 1 && length < 8192)
                    {
                        var buffer = new byte[length];
                        fixed (byte* b = buffer)
                        {
                            Pdfium.FPDFAction_GetURIPath(Handle, action, b, length);
                        }

                        links.Add(new PdfLink(box, -1, Encoding.UTF8.GetString(buffer, 0, (int)length - 1)));
                    }

                    break;
            }
        }

        return links;
    }

    /// <summary>Rectangles of the form fields on a page (page space).</summary>
    public IReadOnlyList<PdfBox> FieldRects(PageSlot slot)
    {
        var page = Load(slot);
        var rects = new List<PdfBox>();
        var count = Pdfium.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            var annot = Pdfium.FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (Pdfium.FPDFAnnot_GetSubtype(annot) != Pdfium.ANNOT_WIDGET || (Pdfium.FPDFAnnot_GetFlags(annot) & Pdfium.ANNOT_FLAG_HIDDEN) != 0)
                {
                    continue;
                }

                Pdfium.FsRectF r;
                if (Pdfium.FPDFAnnot_GetRect(annot, &r) != 0)
                {
                    rects.Add(new PdfBox(r.Left, r.Bottom, r.Right, r.Top).Normalized());
                }
            }
            finally
            {
                Pdfium.FPDFPage_CloseAnnot(annot);
            }
        }

        return rects;
    }

    public IReadOnlyList<PdfBookmark> Bookmarks()
    {
        PdfiumThread.Assert();
        var budget = 5000;
        return Children(IntPtr.Zero, 0);

        IReadOnlyList<PdfBookmark> Children(IntPtr parent, int depth)
        {
            var list = new List<PdfBookmark>();
            if (depth > 32)
            {
                return list;
            }

            var seen = new HashSet<IntPtr>();
            for (var b = Pdfium.FPDFBookmark_GetFirstChild(Handle, parent);
                 b != IntPtr.Zero && budget-- > 0 && seen.Add(b);
                 b = Pdfium.FPDFBookmark_GetNextSibling(Handle, b))
            {
                var bookmark = b;
                var title = Pdfium.ReadUtf16((buffer, length) => Pdfium.FPDFBookmark_GetTitle(bookmark, (void*)buffer, length));
                var dest = Pdfium.FPDFBookmark_GetDest(Handle, b);
                if (dest == IntPtr.Zero)
                {
                    var action = Pdfium.FPDFBookmark_GetAction(b);
                    if (action != IntPtr.Zero && Pdfium.FPDFAction_GetType(action) == Pdfium.ACTION_GOTO)
                    {
                        dest = Pdfium.FPDFAction_GetDest(Handle, action);
                    }
                }

                var pageIndex = dest == IntPtr.Zero ? -1 : Pdfium.FPDFDest_GetDestPageIndex(Handle, dest);
                list.Add(new PdfBookmark(title.Trim(), pageIndex, Children(b, depth + 1)));
            }

            return list;
        }
    }

    // ---- Forms -------------------------------------------------------------------------------------

    /// <summary>The page of the form field that has the keyboard, or null.</summary>
    public PageSlot? FocusedFieldPage()
    {
        if (Form == IntPtr.Zero)
        {
            return null;
        }

        int index;
        IntPtr annot;
        if (Pdfium.FORM_GetFocusedAnnot(Form, &index, &annot) == 0 || annot == IntPtr.Zero)
        {
            return null;
        }

        Pdfium.FPDFPage_CloseAnnot(annot);
        return index >= 0 && index < _slots.Count ? _slots[index] : null;
    }

    public void KillFormFocus()
    {
        if (Form != IntPtr.Zero)
        {
            Pdfium.FORM_ForceToKillFocus(Form);
        }
    }

    // ---- Saving ------------------------------------------------------------------------------------

    /// <summary>Writes the document. Incremental saves keep a digital signature's signed bytes intact.</summary>
    public void Save(Stream output, bool incremental)
    {
        PdfiumThread.Assert();
        KillFormFocus();
        CommitContent();
        var write = new Pdfium.FileWrite { Version = 1, WriteBlock = &WriteBlock };
        var flags = incremental ? Pdfium.SAVE_INCREMENTAL : Pdfium.SAVE_NO_INCREMENTAL | Pdfium.SAVE_SUBSET_NEW_FONTS;
        _saveTarget = output;
        try
        {
            if (Pdfium.FPDF_SaveAsCopy(Handle, &write, (uint)flags) == 0)
            {
                throw new PdfEditorException("The PDF couldn't be written.");
            }
        }
        finally
        {
            _saveTarget = null;
        }
    }

    /// <summary>Writes edited page objects into the pages' content streams.</summary>
    public void CommitContent()
    {
        foreach (var slot in _slots.Where(s => s.ContentDirty && s.Handle != IntPtr.Zero))
        {
            Pdfium.FPDFPage_GenerateContent(slot.Handle);
            slot.ContentDirty = false;
        }
    }

    public byte[] SaveToBytes()
    {
        using var stream = new MemoryStream();
        Save(stream, incremental: false);
        return stream.ToArray();
    }

    [UnmanagedCallersOnly]
    private static int WriteBlock(Pdfium.FileWrite* self, void* data, uint size)
    {
        try
        {
            _saveTarget!.Write(new ReadOnlySpan<byte>(data, (int)size));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // ---- Page operations ---------------------------------------------------------------------------

    /// <summary>Turns pages by quarter turns clockwise.</summary>
    public void Rotate(IEnumerable<PageSlot> slots, int quarterTurns)
    {
        foreach (var slot in slots)
        {
            var page = Load(slot);
            var rotation = ((Pdfium.FPDFPage_GetRotation(page) + quarterTurns) % 4 + 4) % 4;
            Pdfium.FPDFPage_SetRotation(page, rotation);
            UpdateGeometry(slot);
            slot.Model = null;
            slot.ContentDirty = true;
            slot.Pinned = true;
        }

        PagesChanged?.Invoke();
    }

    /// <summary>Moves pages so the first of them lands at <paramref name="destination"/> (an index after removal).</summary>
    public void Move(IReadOnlyList<PageSlot> slots, int destination)
    {
        var indices = slots.Select(IndexOf).ToArray();
        fixed (int* p = indices)
        {
            if (Pdfium.FPDF_MovePages(Handle, p, (uint)indices.Length, destination) == 0)
            {
                throw new PdfEditorException("The pages couldn't be moved.");
            }
        }

        foreach (var slot in slots)
        {
            _slots.Remove(slot);
        }

        _slots.InsertRange(destination, slots);
        PagesChanged?.Invoke();
    }

    /// <summary>Puts the pages in exactly this order (slot ids).</summary>
    internal void SetOrder(IReadOnlyList<int> ids)
    {
        var indices = ids.Select(id => _slots.FindIndex(s => s.Id == id)).ToArray();
        if (indices.Length != _slots.Count || indices.Any(i => i < 0))
        {
            throw new PdfEditorException("The pages couldn't be put back in order.");
        }

        fixed (int* p = indices)
        {
            if (Pdfium.FPDF_MovePages(Handle, p, (uint)indices.Length, 0) == 0)
            {
                throw new PdfEditorException("The pages couldn't be put back in order.");
            }
        }

        var reordered = indices.Select(i => _slots[i]).ToList();
        _slots.Clear();
        _slots.AddRange(reordered);
        PagesChanged?.Invoke();
    }

    /// <summary>A hidden document holding copies of deleted or inserted pages, for undo and redo.</summary>
    internal IntPtr Store => _store != IntPtr.Zero ? _store : _store = Pdfium.FPDF_CreateNewDocument();

    /// <summary>Copies pages (with their edits) into <see cref="Store"/>; returns where they landed there.</summary>
    internal int[] Stash(IReadOnlyList<PageSlot> slots)
    {
        KillFormFocus();
        foreach (var slot in slots.Where(s => s.ContentDirty && s.Handle != IntPtr.Zero))
        {
            Pdfium.FPDFPage_GenerateContent(slot.Handle);
            slot.ContentDirty = false;
        }

        var store = Store;
        var start = Pdfium.FPDF_GetPageCount(store);
        var indices = slots.Select(IndexOf).ToArray();
        fixed (int* p = indices)
        {
            if (Pdfium.FPDF_ImportPagesByIndex(store, Handle, p, (uint)indices.Length, start) == 0)
            {
                throw new PdfEditorException("The pages couldn't be copied for undo.");
            }
        }

        return Enumerable.Range(start, indices.Length).ToArray();
    }

    /// <summary>Removes pages. Their slots are returned so an undo can put copies back.</summary>
    public void Delete(IReadOnlyList<PageSlot> slots)
    {
        foreach (var slot in slots.OrderByDescending(IndexOf))
        {
            var index = IndexOf(slot);
            Unload(slot);
            Pdfium.FPDFPage_Delete(Handle, index);
            _slots.RemoveAt(index);
        }

        PagesChanged?.Invoke();
    }

    /// <summary>Copies pages of <paramref name="source"/> in at <paramref name="at"/>. Returns the new slots.</summary>
    public IReadOnlyList<PageSlot> Import(IntPtr source, IReadOnlyList<int> sourceIndices, int at, IReadOnlyList<int>? reuseIds = null)
    {
        var indices = sourceIndices.ToArray();
        fixed (int* p = indices)
        {
            if (Pdfium.FPDF_ImportPagesByIndex(Handle, source, p, (uint)indices.Length, at) == 0)
            {
                throw new PdfEditorException("Those pages couldn't be added.");
            }
        }

        var added = new List<PageSlot>();
        for (var i = 0; i < indices.Length; i++)
        {
            var slot = NewSlot(at + i);
            if (reuseIds is not null && i < reuseIds.Count)
            {
                slot = new PageSlot(reuseIds[i], slot.Width, slot.Height);
            }

            _slots.Insert(at + i, slot);
            added.Add(slot);
        }

        PagesChanged?.Invoke();
        return added;
    }

    public PageSlot InsertBlank(int at, double width, double height, int? reuseId = null)
    {
        var page = Pdfium.FPDFPage_New(Handle, at, width, height);
        if (page == IntPtr.Zero)
        {
            throw new PdfEditorException("The page couldn't be added.");
        }

        Pdfium.FPDF_ClosePage(page);
        var slot = NewSlot(at);
        if (reuseId is { } id)
        {
            slot = new PageSlot(id, slot.Width, slot.Height);
        }

        _slots.Insert(at, slot);
        PagesChanged?.Invoke();
        return slot;
    }

    /// <summary>A new PDF with copies of the given pages (edits included).</summary>
    public byte[] Extract(IReadOnlyList<PageSlot> slots)
    {
        KillFormFocus();
        CommitContent();
        var target = Pdfium.FPDF_CreateNewDocument();
        try
        {
            var indices = slots.Select(IndexOf).ToArray();
            fixed (int* p = indices)
            {
                if (Pdfium.FPDF_ImportPagesByIndex(target, Handle, p, (uint)indices.Length, 0) == 0)
                {
                    throw new PdfEditorException("Those pages couldn't be copied.");
                }
            }

            using var stream = new MemoryStream();
            var write = new Pdfium.FileWrite { Version = 1, WriteBlock = &WriteBlock };
            _saveTarget = stream;
            try
            {
                if (Pdfium.FPDF_SaveAsCopy(target, &write, Pdfium.SAVE_NO_INCREMENTAL) == 0)
                {
                    throw new PdfEditorException("The new PDF couldn't be written.");
                }
            }
            finally
            {
                _saveTarget = null;
            }

            return stream.ToArray();
        }
        finally
        {
            Pdfium.FPDF_CloseDocument(target);
        }
    }

    // ---- Form-fill callbacks (PDFium calls these on its thread) ---------------------------------------

    private static PdfDoc? From(Pdfium.FormFillInfo* info) =>
        ByFormInfo.TryGetValue((IntPtr)info, out var doc) && !doc._disposed ? doc : null;

    [UnmanagedCallersOnly]
    private static void OnInvalidate(Pdfium.FormFillInfo* info, IntPtr page, double left, double top, double right, double bottom)
    {
        try
        {
            var doc = From(info);
            var slot = doc?._slots.FirstOrDefault(s => s.Handle == page);
            if (doc is not null && slot is not null)
            {
                doc.Invalidated?.Invoke(slot, new PdfBox(left, bottom, right, top).Normalized());
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSetCursor(Pdfium.FormFillInfo* info, int cursor)
    {
        try
        {
            From(info)?.CursorRequested?.Invoke(cursor);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static int OnSetTimer(Pdfium.FormFillInfo* info, int elapse, IntPtr callback)
    {
        try
        {
            var doc = From(info);
            if (doc is null || callback == IntPtr.Zero)
            {
                return 0;
            }

            var id = Interlocked.Increment(ref _timerIds);
            var period = Math.Max(50, elapse);
            var timer = new Timer(_ => PdfiumThread.Post(() =>
            {
                if (Timers.TryGetValue(id, out var entry) && !entry.Doc._disposed)
                {
                    ((delegate* unmanaged<int, void>)entry.Callback)(id);
                }
            }), null, period, period);
            Timers[id] = (timer, doc, callback);
            return id;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnKillTimer(Pdfium.FormFillInfo* info, int id)
    {
        try
        {
            if (Timers.Remove(id, out var entry))
            {
                entry.Timer.Dispose();
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnFormChange(Pdfium.FormFillInfo* info)
    {
        try
        {
            From(info)?.FormChanged?.Invoke();
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr OnGetPage(Pdfium.FormFillInfo* info, IntPtr document, int index)
    {
        try
        {
            var doc = From(info);
            return doc is not null && index >= 0 && index < doc._slots.Count ? doc.Load(doc._slots[index]) : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr OnGetCurrentPage(Pdfium.FormFillInfo* info, IntPtr document)
    {
        try
        {
            var doc = From(info);
            if (doc is null || doc._slots.Count == 0)
            {
                return IntPtr.Zero;
            }

            return doc.Load(doc._slots[Math.Clamp(doc.CurrentPageIndex, 0, doc._slots.Count - 1)]);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly]
    private static int OnGetRotation(Pdfium.FormFillInfo* info, IntPtr page) => 0;

    [UnmanagedCallersOnly]
    private static void OnDoUriAction(Pdfium.FormFillInfo* info, byte* uri)
    {
        try
        {
            var doc = From(info);
            if (doc is not null && uri is not null)
            {
                doc.UriRequested?.Invoke(Marshal.PtrToStringUTF8((IntPtr)uri) ?? "");
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDoGoToAction(Pdfium.FormFillInfo* info, int pageIndex, int zoomMode, float* positions, int count)
    {
        try
        {
            From(info)?.GoToRequested?.Invoke(pageIndex);
        }
        catch
        {
        }
    }

    // ---- Closing -----------------------------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        PdfiumThread.Assert();
        _disposed = true;
        foreach (var (id, entry) in Timers.Where(t => t.Value.Doc == this).ToArray())
        {
            entry.Timer.Dispose();
            Timers.Remove(id);
        }

        // Detached page objects (kept for undo) must go before the document they belong to.
        History.Clear();
        foreach (var slot in _slots)
        {
            Unload(slot);
        }

        if (Form != IntPtr.Zero)
        {
            Pdfium.FPDFDOC_ExitFormFillEnvironment(Form);
            Form = IntPtr.Zero;
        }

        Fonts.Dispose();
        if (Handle != IntPtr.Zero)
        {
            Pdfium.FPDF_CloseDocument(Handle);
            Handle = IntPtr.Zero;
        }

        if (_store != IntPtr.Zero)
        {
            Pdfium.FPDF_CloseDocument(_store);
            _store = IntPtr.Zero;
        }

        if (_formInfo is not null)
        {
            ByFormInfo.Remove((IntPtr)_formInfo);
            NativeMemory.Free(_formInfo);
            _formInfo = null;
        }

        if (_data is not null)
        {
            NativeMemory.Free(_data);
            _data = null;
        }
    }
}
