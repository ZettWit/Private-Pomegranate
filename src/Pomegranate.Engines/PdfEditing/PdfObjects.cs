using System.Runtime.InteropServices;

namespace Pomegranate.Engines.PdfEditing;

public enum MarkKind
{
    Check,
    Cross,
    Dot,
}

/// <summary>Pictures, drawn signatures, marks and covers placed on a page, and moving or deleting objects.</summary>
public static unsafe class PdfObjects
{
    /// <summary>Places a picture (BGRA pixels, top-down) in a display-space rectangle.</summary>
    public static IntPtr InsertImage(PdfDoc doc, PageSlot slot, byte[] bgra, int width, int height, PdfBox rect)
    {
        var page = doc.Load(slot);
        var image = Pdfium.FPDFPageObj_NewImageObj(doc.Handle);
        if (image == IntPtr.Zero)
        {
            throw new PdfEditorException("The picture couldn't be added.");
        }

        fixed (byte* p = bgra)
        {
            var bitmap = Pdfium.FPDFBitmap_CreateEx(width, height, Pdfium.BitmapBGRA, p, width * 4);
            try
            {
                if (Pdfium.FPDFImageObj_SetBitmap(&page, 1, image, bitmap) == 0)
                {
                    Pdfium.FPDFPageObj_Destroy(image);
                    throw new PdfEditorException("The picture couldn't be added.");
                }
            }
            finally
            {
                Pdfium.FPDFBitmap_Destroy(bitmap);
            }
        }

        Place(slot, image, rect);
        Add(doc, slot, image);
        return image;
    }

    /// <summary>Places a JPEG as it is (no re-compression).</summary>
    public static IntPtr InsertJpeg(PdfDoc doc, PageSlot slot, byte[] jpeg, PdfBox rect)
    {
        var page = doc.Load(slot);
        var image = Pdfium.FPDFPageObj_NewImageObj(doc.Handle);
        var handle = GCHandle.Alloc(jpeg, GCHandleType.Pinned);
        try
        {
            var access = new Pdfium.FileAccess
            {
                FileLen = (uint)jpeg.Length,
                GetBlock = &ReadBlock,
                Param = (void*)GCHandle.ToIntPtr(handle),
            };
            if (image == IntPtr.Zero || Pdfium.FPDFImageObj_LoadJpegFileInline(&page, 1, image, &access) == 0)
            {
                if (image != IntPtr.Zero)
                {
                    Pdfium.FPDFPageObj_Destroy(image);
                }

                throw new PdfEditorException("The picture couldn't be added.");
            }
        }
        finally
        {
            handle.Free();
        }

        Place(slot, image, rect);
        Add(doc, slot, image);
        return image;
    }

    [UnmanagedCallersOnly]
    private static int ReadBlock(void* param, uint position, byte* buffer, uint size)
    {
        var data = (byte[])GCHandle.FromIntPtr((IntPtr)param).Target!;
        if (position + (ulong)size > (ulong)data.Length)
        {
            return 0;
        }

        new ReadOnlySpan<byte>(data, (int)position, (int)size).CopyTo(new Span<byte>(buffer, (int)size));
        return 1;
    }

    private static void Place(PageSlot slot, IntPtr image, PdfBox rect)
    {
        // The unit square, picture top at the rectangle's top (display space is y down).
        var display = new Affine(rect.Width, 0, 0, -rect.Height, rect.MinX, rect.MaxY);
        var matrix = display.Then(slot.ToPage).ToFs();
        Pdfium.FPDFPageObj_SetMatrix(image, &matrix);
    }

    /// <summary>Freehand strokes (a drawn signature) as one smooth vector path, display space.</summary>
    public static IntPtr InsertStrokes(PdfDoc doc, PageSlot slot, IReadOnlyList<IReadOnlyList<PdfPoint>> strokes, uint color, double width)
    {
        var toPage = slot.ToPage;
        IntPtr path = IntPtr.Zero;
        foreach (var stroke in strokes.Where(s => s.Count > 0))
        {
            var points = stroke.Select(toPage.Apply).ToList();
            if (path == IntPtr.Zero)
            {
                path = Pdfium.FPDFPageObj_CreateNewPath((float)points[0].X, (float)points[0].Y);
            }
            else
            {
                Pdfium.FPDFPath_MoveTo(path, (float)points[0].X, (float)points[0].Y);
            }

            if (points.Count == 1)
            {
                Pdfium.FPDFPath_LineTo(path, (float)points[0].X + 0.01f, (float)points[0].Y);
                continue;
            }

            // Quadratic smoothing through the midpoints, written as cubic curves.
            var previous = points[0];
            for (var i = 1; i < points.Count - 1; i++)
            {
                var control = points[i];
                var mid = new PdfPoint((control.X + points[i + 1].X) / 2, (control.Y + points[i + 1].Y) / 2);
                var c1 = new PdfPoint(previous.X + ((control.X - previous.X) * 2 / 3), previous.Y + ((control.Y - previous.Y) * 2 / 3));
                var c2 = new PdfPoint(mid.X + ((control.X - mid.X) * 2 / 3), mid.Y + ((control.Y - mid.Y) * 2 / 3));
                Pdfium.FPDFPath_BezierTo(path, (float)c1.X, (float)c1.Y, (float)c2.X, (float)c2.Y, (float)mid.X, (float)mid.Y);
                previous = mid;
            }

            Pdfium.FPDFPath_LineTo(path, (float)points[^1].X, (float)points[^1].Y);
        }

        if (path == IntPtr.Zero)
        {
            throw new PdfEditorException("There's nothing to add.");
        }

        Pdfium.FPDFPageObj_SetStrokeColor(path, (color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF, color >> 24);
        Pdfium.FPDFPageObj_SetStrokeWidth(path, (float)width);
        Pdfium.FPDFPageObj_SetLineCap(path, Pdfium.LINECAP_ROUND);
        Pdfium.FPDFPageObj_SetLineJoin(path, Pdfium.LINEJOIN_ROUND);
        Pdfium.FPDFPath_SetDrawMode(path, Pdfium.FILLMODE_NONE, 1);
        Add(doc, slot, path);
        return path;
    }

    /// <summary>A check mark, cross or dot centred on a point, <paramref name="size"/> points across.</summary>
    public static IntPtr InsertMark(PdfDoc doc, PageSlot slot, MarkKind kind, PdfPoint center, double size, uint color)
    {
        var toPage = slot.ToPage;
        var h = size / 2;
        PdfPoint P(double dx, double dy) => toPage.Apply(center.X + (dx * h), center.Y + (dy * h));
        IntPtr path;
        switch (kind)
        {
            case MarkKind.Check:
            {
                var a = P(-0.8, 0.05);
                var b = P(-0.25, 0.65);
                var c = P(0.85, -0.7);
                path = Pdfium.FPDFPageObj_CreateNewPath((float)a.X, (float)a.Y);
                Pdfium.FPDFPath_LineTo(path, (float)b.X, (float)b.Y);
                Pdfium.FPDFPath_LineTo(path, (float)c.X, (float)c.Y);
                Stroke(path, color, size * 0.14);
                break;
            }

            case MarkKind.Cross:
            {
                var a = P(-0.7, -0.7);
                var b = P(0.7, 0.7);
                var c = P(0.7, -0.7);
                var d = P(-0.7, 0.7);
                path = Pdfium.FPDFPageObj_CreateNewPath((float)a.X, (float)a.Y);
                Pdfium.FPDFPath_LineTo(path, (float)b.X, (float)b.Y);
                Pdfium.FPDFPath_MoveTo(path, (float)c.X, (float)c.Y);
                Pdfium.FPDFPath_LineTo(path, (float)d.X, (float)d.Y);
                Stroke(path, color, size * 0.13);
                break;
            }

            default:
            {
                // A filled circle from four Bézier quarters.
                const double k = 0.5523;
                var r = 0.45;
                var start = P(r, 0);
                path = Pdfium.FPDFPageObj_CreateNewPath((float)start.X, (float)start.Y);
                (double X, double Y)[] quarter = [(r, 0), (0, r), (-r, 0), (0, -r), (r, 0)];
                for (var i = 0; i < 4; i++)
                {
                    var (x0, y0) = quarter[i];
                    var (x1, y1) = quarter[i + 1];
                    var c1 = P(x0 - (y0 * k), y0 + (x0 * k));
                    var c2 = P(x1 + (y1 * k), y1 - (x1 * k));
                    var end = P(x1, y1);
                    Pdfium.FPDFPath_BezierTo(path, (float)c1.X, (float)c1.Y, (float)c2.X, (float)c2.Y, (float)end.X, (float)end.Y);
                }

                Pdfium.FPDFPath_Close(path);
                Pdfium.FPDFPageObj_SetFillColor(path, (color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF, color >> 24);
                Pdfium.FPDFPath_SetDrawMode(path, Pdfium.FILLMODE_WINDING, 0);
                break;
            }
        }

        Add(doc, slot, path);
        return path;
    }

    private static void Stroke(IntPtr path, uint color, double width)
    {
        Pdfium.FPDFPageObj_SetStrokeColor(path, (color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF, color >> 24);
        Pdfium.FPDFPageObj_SetStrokeWidth(path, (float)width);
        Pdfium.FPDFPageObj_SetLineCap(path, Pdfium.LINECAP_ROUND);
        Pdfium.FPDFPageObj_SetLineJoin(path, Pdfium.LINEJOIN_ROUND);
        Pdfium.FPDFPath_SetDrawMode(path, Pdfium.FILLMODE_NONE, 1);
    }

    /// <summary>One line of text as a single object (a typed signature, a date), baseline-left at a display point.</summary>
    public static IntPtr InsertText(PdfDoc doc, PageSlot slot, string text, FontRef font, double size, PdfPoint baseline, uint color)
    {
        var obj = Pdfium.FPDFPageObj_CreateTextObj(doc.Handle, font.Handle, (float)size);
        if (obj == IntPtr.Zero)
        {
            throw new PdfEditorException("The text couldn't be added.");
        }

        var value = text + "\0";
        fixed (char* p = value)
        {
            Pdfium.FPDFText_SetText(obj, p);
        }

        var display = new Affine(1, 0, 0, -1, baseline.X, baseline.Y);
        var matrix = display.Then(slot.ToPage).ToFs();
        Pdfium.FPDFPageObj_SetMatrix(obj, &matrix);
        Pdfium.FPDFPageObj_SetFillColor(obj, (color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF, color >> 24);
        Add(doc, slot, obj);
        return obj;
    }

    /// <summary>The width of a line of text in a font, in points, at a size.</summary>
    public static double MeasureText(PdfDoc doc, string text, FontRef font, double size) =>
        text.Sum(c => doc.Fonts.Advance(font, c)) * size;

    /// <summary>A filled rectangle (to cover something up), display space.</summary>
    public static IntPtr InsertCover(PdfDoc doc, PageSlot slot, PdfBox rect, uint color)
    {
        var box = slot.ToPage.Apply(rect);
        var path = Pdfium.FPDFPageObj_CreateNewRect((float)box.MinX, (float)box.MinY, (float)box.Width, (float)box.Height);
        Pdfium.FPDFPageObj_SetFillColor(path, (color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF, 255);
        Pdfium.FPDFPath_SetDrawMode(path, Pdfium.FILLMODE_WINDING, 0);
        Add(doc, slot, path);
        return path;
    }

    private static void Add(PdfDoc doc, PageSlot slot, IntPtr obj) =>
        doc.History.Push(new SwapObjectsCommand(doc, slot, [], [obj]));

    /// <summary>Deletes page objects (undo puts them back).</summary>
    public static void Delete(PdfDoc doc, PageSlot slot, IReadOnlyList<IntPtr> objects)
    {
        if (objects.Count > 0)
        {
            doc.History.Push(new SwapObjectsCommand(doc, slot, objects, []));
        }
    }

    /// <summary>Moves or resizes objects by a display-space transform.</summary>
    public static void Transform(PdfDoc doc, PageSlot slot, IReadOnlyList<IntPtr> objects, Affine displayTransform)
    {
        var before = new List<Affine>();
        var after = new List<Affine>();
        var toPage = slot.ToPage;
        var toDisplay = slot.ToDisplay;
        foreach (var obj in objects)
        {
            Pdfium.FsMatrix m;
            Pdfium.FPDFPageObj_GetMatrix(obj, &m);
            var current = Affine.FromFs(m);
            before.Add(current);
            after.Add(current.Then(toDisplay).Then(displayTransform).Then(toPage));
        }

        doc.History.Push(new TransformObjectsCommand(doc, slot, objects, before, after));
    }

    /// <summary>The bounds of an object, display space.</summary>
    public static PdfBox Bounds(PageSlot slot, IntPtr obj)
    {
        float l, b, r, t;
        return Pdfium.FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) != 0 ? slot.ToDisplay.Apply(new PdfBox(l, b, r, t)) : PdfBox.Empty;
    }

    /// <summary>The average colour around a display-space rectangle's edge (for covering scanned words).</summary>
    public static uint BackgroundAround(PdfDoc doc, PageSlot slot, PdfBox rect)
    {
        const double scale = 2;
        var x = Math.Max(0, (int)Math.Floor(rect.MinX * scale) - 2);
        var y = Math.Max(0, (int)Math.Floor(rect.MinY * scale) - 2);
        var w = Math.Max(4, (int)Math.Ceiling(rect.Width * scale) + 4);
        var h = Math.Max(4, (int)Math.Ceiling(rect.Height * scale) + 4);
        var pixels = doc.Render(slot, scale, x, y, w, h);
        long r = 0, g = 0, b = 0, n = 0;
        for (var py = 0; py < h; py++)
        {
            for (var px = 0; px < w; px++)
            {
                if (py is > 1 && py < h - 2 && px > 1 && px < w - 2)
                {
                    continue;
                }

                var i = ((py * w) + px) * 4;
                b += pixels[i];
                g += pixels[i + 1];
                r += pixels[i + 2];
                n++;
            }
        }

        return n == 0 ? 0xFFFFFFFF : 0xFF000000 | (uint)(r / n) << 16 | (uint)(g / n) << 8 | (uint)(b / n);
    }
}
