namespace Pomegranate.Engines.PdfEditing;

/// <summary>What to create: a comment, in page space.</summary>
public sealed class AnnotSpec
{
    public required int Subtype { get; init; }

    /// <summary>0xAARRGGBB; alpha below 255 becomes the comment's opacity.</summary>
    public uint Color { get; init; } = 0xFFFFD400;

    public uint? Interior { get; init; }

    public float Width { get; init; } = 1.5f;

    /// <summary>Text-markup boxes (highlight, underline, strike-out), page space.</summary>
    public IReadOnlyList<PdfBox> Quads { get; init; } = [];

    public PdfBox Rect { get; init; }

    public IReadOnlyList<IReadOnlyList<PdfPoint>> Strokes { get; init; } = [];

    public string? Contents { get; init; }

    public string Name { get; init; } = "pomegranate-" + Guid.NewGuid().ToString("N");
}

/// <summary>A comment on a page, as the viewer needs it.</summary>
public sealed record AnnotInfo(string Name, int Subtype, PdfBox Bounds, string Contents, uint Color, bool CanEdit);

/// <summary>Comments and markup: create, list, delete (by hiding until saved), edit a note's text.</summary>
public static unsafe class PdfAnnotations
{
    private static readonly byte[] NameKey = Pdfium.Bytes("NM");
    private static readonly byte[] ContentsKey = Pdfium.Bytes("Contents");
    private static readonly byte[] DateKey = Pdfium.Bytes("M");

    public static bool IsComment(int subtype) =>
        subtype is not (Pdfium.ANNOT_LINK or Pdfium.ANNOT_WIDGET or Pdfium.ANNOT_POPUP) && subtype > 0;

    /// <summary>Creates a comment and records it for undo.</summary>
    public static void Add(PdfDoc doc, PageSlot slot, AnnotSpec spec)
    {
        Create(doc, slot, spec);
        doc.History.Push(new AnnotCreateCommand(slot, spec));
    }

    internal static void Create(PdfDoc doc, PageSlot slot, AnnotSpec spec)
    {
        var page = doc.Load(slot);
        var annot = Pdfium.FPDFPage_CreateAnnot(page, spec.Subtype);
        if (annot == IntPtr.Zero)
        {
            throw new PdfEditorException("The comment couldn't be added.");
        }

        try
        {
            var c = spec.Color;
            Pdfium.FPDFAnnot_SetColor(annot, Pdfium.ANNOT_COLOR, (c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, c >> 24);
            if (spec.Interior is { } fill)
            {
                Pdfium.FPDFAnnot_SetColor(annot, Pdfium.ANNOT_INTERIOR_COLOR, (fill >> 16) & 0xFF, (fill >> 8) & 0xFF, fill & 0xFF, fill >> 24);
            }

            var rect = spec.Rect.Normalized();
            foreach (var q in spec.Quads)
            {
                var box = q.Normalized();
                // Acrobat's order: upper-left, upper-right, lower-left, lower-right.
                var quad = new Pdfium.FsQuadPoints
                {
                    X1 = (float)box.MinX, Y1 = (float)box.MaxY,
                    X2 = (float)box.MaxX, Y2 = (float)box.MaxY,
                    X3 = (float)box.MinX, Y3 = (float)box.MinY,
                    X4 = (float)box.MaxX, Y4 = (float)box.MinY,
                };
                Pdfium.FPDFAnnot_AppendAttachmentPoints(annot, &quad);
                rect = rect.IsEmpty ? box : rect.Union(box);
            }

            foreach (var stroke in spec.Strokes)
            {
                if (stroke.Count == 0)
                {
                    continue;
                }

                var points = stroke.Select(p => new Pdfium.FsPointF { X = (float)p.X, Y = (float)p.Y }).ToArray();
                fixed (Pdfium.FsPointF* p = points)
                {
                    Pdfium.FPDFAnnot_AddInkStroke(annot, p, (nuint)points.Length);
                }

                foreach (var point in stroke)
                {
                    var dot = new PdfBox(point.X, point.Y, point.X, point.Y);
                    rect = rect.Union(dot);
                }
            }

            if (spec.Strokes.Count > 0 || spec.Subtype is Pdfium.ANNOT_SQUARE or Pdfium.ANNOT_CIRCLE)
            {
                Pdfium.FPDFAnnot_SetBorder(annot, 0, 0, spec.Width);
                if (spec.Strokes.Count > 0)
                {
                    rect = rect.Inflate(spec.Width + 1);
                }
            }

            var fr = new Pdfium.FsRectF { Left = (float)rect.MinX, Bottom = (float)rect.MinY, Right = (float)rect.MaxX, Top = (float)rect.MaxY };
            Pdfium.FPDFAnnot_SetRect(annot, &fr);
            SetString(annot, NameKey, spec.Name);
            SetString(annot, DateKey, "D:" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture));
            if (spec.Contents is not null)
            {
                SetString(annot, ContentsKey, spec.Contents);
            }

            Pdfium.FPDFAnnot_SetFlags(annot, Pdfium.ANNOT_FLAG_PRINT);
        }
        finally
        {
            Pdfium.FPDFPage_CloseAnnot(annot);
        }

        doc.ContentChanged(slot);
    }

    /// <summary>The page's comments (not links or form fields), display space, skipping deleted ones.</summary>
    public static IReadOnlyList<AnnotInfo> List(PdfDoc doc, PageSlot slot)
    {
        var page = doc.Load(slot);
        var list = new List<AnnotInfo>();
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
                var subtype = Pdfium.FPDFAnnot_GetSubtype(annot);
                if (!IsComment(subtype) || (Pdfium.FPDFAnnot_GetFlags(annot) & Pdfium.ANNOT_FLAG_HIDDEN) != 0)
                {
                    continue;
                }

                Pdfium.FsRectF r;
                if (Pdfium.FPDFAnnot_GetRect(annot, &r) == 0)
                {
                    continue;
                }

                var name = GetString(annot, NameKey);
                if (string.IsNullOrEmpty(name))
                {
                    // Give it a name so undo can find it again.
                    name = "pomegranate-" + Guid.NewGuid().ToString("N");
                    SetString(annot, NameKey, name);
                }

                uint cr, cg, cb, ca;
                var color = Pdfium.FPDFAnnot_GetColor(annot, Pdfium.ANNOT_COLOR, &cr, &cg, &cb, &ca) != 0 ? (ca << 24) | (cr << 16) | (cg << 8) | cb : 0xFFFFD400;
                var bounds = slot.ToDisplay.Apply(new PdfBox(r.Left, r.Bottom, r.Right, r.Top));
                list.Add(new AnnotInfo(name, subtype, bounds, GetString(annot, ContentsKey), color, true));
            }
            finally
            {
                Pdfium.FPDFPage_CloseAnnot(annot);
            }
        }

        return list;
    }

    /// <summary>Deletes a comment. It's hidden until the next save so undo can bring it back.</summary>
    public static void Delete(PdfDoc doc, PageSlot slot, string name)
    {
        SetHidden(doc, slot, name, true);
        doc.History.Push(new AnnotHideCommand(slot, name));
    }

    public static void SetContents(PdfDoc doc, PageSlot slot, string name, string contents)
    {
        var before = WithAnnot(doc, slot, name, annot => GetString(annot, ContentsKey)) ?? "";
        if (before == contents)
        {
            return;
        }

        WriteContents(doc, slot, name, contents);
        doc.History.Push(new AnnotContentsCommand(slot, name, before, contents));
    }

    internal static void WriteContents(PdfDoc doc, PageSlot slot, string name, string contents) =>
        WithAnnot(doc, slot, name, annot =>
        {
            SetString(annot, ContentsKey, contents);
            SetString(annot, DateKey, "D:" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture));
            return true;
        });

    internal static void SetHidden(PdfDoc doc, PageSlot slot, string name, bool hidden)
    {
        WithAnnot(doc, slot, name, annot =>
        {
            var flags = Pdfium.FPDFAnnot_GetFlags(annot);
            Pdfium.FPDFAnnot_SetFlags(annot, hidden ? flags | Pdfium.ANNOT_FLAG_HIDDEN : flags & ~Pdfium.ANNOT_FLAG_HIDDEN);
            return true;
        });
        if (hidden)
        {
            doc.DeletedAnnotations.Add((slot.Id, name));
        }
        else
        {
            doc.DeletedAnnotations.Remove((slot.Id, name));
        }

        doc.ContentChanged(slot);
    }

    internal static void Remove(PdfDoc doc, PageSlot slot, string name)
    {
        var page = doc.Load(slot);
        var index = IndexOf(page, name);
        if (index >= 0)
        {
            Pdfium.FPDFPage_RemoveAnnot(page, index);
        }

        doc.ContentChanged(slot);
    }

    /// <summary>Before saving: really removes comments deleted since the last save. Their undo steps go too.</summary>
    internal static void PurgeDeleted(PdfDoc doc)
    {
        foreach (var (pageId, name) in doc.DeletedAnnotations.ToArray())
        {
            var slot = doc.SlotById(pageId);
            if (slot is not null)
            {
                Remove(doc, slot, name);
            }

            doc.History.Forget(c => c.TouchesAnnotation(name));
        }

        doc.DeletedAnnotations.Clear();
    }

    private static T? WithAnnot<T>(PdfDoc doc, PageSlot slot, string name, Func<IntPtr, T> action)
    {
        var page = doc.Load(slot);
        var index = IndexOf(page, name);
        if (index < 0)
        {
            return default;
        }

        var annot = Pdfium.FPDFPage_GetAnnot(page, index);
        try
        {
            return action(annot);
        }
        finally
        {
            Pdfium.FPDFPage_CloseAnnot(annot);
        }
    }

    private static int IndexOf(IntPtr page, string name)
    {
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
                if (GetString(annot, NameKey) == name)
                {
                    return i;
                }
            }
            finally
            {
                Pdfium.FPDFPage_CloseAnnot(annot);
            }
        }

        return -1;
    }

    private static string GetString(IntPtr annot, byte[] key)
    {
        fixed (byte* k = key)
        {
            var length = Pdfium.FPDFAnnot_GetStringValue(annot, k, null, 0);
            if (length <= 2)
            {
                return "";
            }

            var buffer = new char[(length + 1) / 2];
            fixed (char* p = buffer)
            {
                Pdfium.FPDFAnnot_GetStringValue(annot, k, p, length);
            }

            return new string(buffer).TrimEnd('\0');
        }
    }

    private static void SetString(IntPtr annot, byte[] key, string value)
    {
        var text = value + "\0";
        fixed (byte* k = key)
        fixed (char* v = text)
        {
            Pdfium.FPDFAnnot_SetStringValue(annot, k, v);
        }
    }
}

internal sealed class AnnotCreateCommand : PdfCommand
{
    private readonly AnnotSpec _spec;

    public AnnotCreateCommand(PageSlot slot, AnnotSpec spec)
    {
        PageId = slot.Id;
        _spec = spec;
    }

    internal override void Undo(PdfDoc doc) => PdfAnnotations.Remove(doc, Slot(doc), _spec.Name);

    internal override void Redo(PdfDoc doc) => PdfAnnotations.Create(doc, Slot(doc), _spec);

    internal override bool TouchesAnnotation(string name) => name == _spec.Name;

    private PageSlot Slot(PdfDoc doc) => doc.SlotById(PageId) ?? throw new PdfEditorException("That page is no longer in the document.");
}

internal sealed class AnnotHideCommand : PdfCommand
{
    private readonly string _name;

    public AnnotHideCommand(PageSlot slot, string name)
    {
        PageId = slot.Id;
        _name = name;
    }

    internal override void Undo(PdfDoc doc) => PdfAnnotations.SetHidden(doc, Slot(doc), _name, false);

    internal override void Redo(PdfDoc doc) => PdfAnnotations.SetHidden(doc, Slot(doc), _name, true);

    internal override bool TouchesAnnotation(string name) => name == _name;

    private PageSlot Slot(PdfDoc doc) => doc.SlotById(PageId) ?? throw new PdfEditorException("That page is no longer in the document.");
}

internal sealed class AnnotContentsCommand : PdfCommand
{
    private readonly string _name;
    private readonly string _before;
    private readonly string _after;

    public AnnotContentsCommand(PageSlot slot, string name, string before, string after)
    {
        PageId = slot.Id;
        _name = name;
        _before = before;
        _after = after;
    }

    internal override void Undo(PdfDoc doc) => PdfAnnotations.WriteContents(doc, Slot(doc), _name, _before);

    internal override void Redo(PdfDoc doc) => PdfAnnotations.WriteContents(doc, Slot(doc), _name, _after);

    internal override bool TouchesAnnotation(string name) => name == _name;

    private PageSlot Slot(PdfDoc doc) => doc.SlotById(PageId) ?? throw new PdfEditorException("That page is no longer in the document.");
}
