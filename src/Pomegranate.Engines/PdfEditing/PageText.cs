namespace Pomegranate.Engines.PdfEditing;

/// <summary>A page's characters as PDFium extracts them: what they are, where they are, which object drew them.</summary>
public sealed unsafe class PageText : IDisposable
{
    private IntPtr _handle;

    private PageText(IntPtr handle)
    {
        _handle = handle;
        Count = Math.Max(0, Pdfium.FPDFText_CountChars(handle));
        Chars = new char[Count];
        Generated = new bool[Count];
        Objects = new IntPtr[Count];
        Boxes = new PdfBox[Count];
        Origins = new PdfPoint[Count];
        Broken = new bool[Count];
        for (var i = 0; i < Count; i++)
        {
            var code = Pdfium.FPDFText_GetUnicode(handle, i);
            Chars[i] = code <= 0xFFFF ? (char)code : '�';
            Generated[i] = Pdfium.FPDFText_IsGenerated(handle, i) == 1;
            Broken[i] = Pdfium.FPDFText_HasUnicodeMapError(handle, i) == 1;
            Objects[i] = Generated[i] ? IntPtr.Zero : Pdfium.FPDFText_GetTextObject(handle, i);
            Pdfium.FsRectF r;
            if (Pdfium.FPDFText_GetLooseCharBox(handle, i, &r) != 0)
            {
                Boxes[i] = new PdfBox(r.Left, r.Bottom, r.Right, r.Top).Normalized();
            }

            double x, y;
            if (Pdfium.FPDFText_GetCharOrigin(handle, i, &x, &y) != 0)
            {
                Origins[i] = new PdfPoint(x, y);
            }
        }
    }

    internal IntPtr Handle => _handle;

    public int Count { get; }

    public char[] Chars { get; }

    /// <summary>Spaces and line breaks PDFium inferred; they have no object.</summary>
    public bool[] Generated { get; }

    /// <summary>Characters whose font has no reliable Unicode mapping.</summary>
    public bool[] Broken { get; }

    public IntPtr[] Objects { get; }

    /// <summary>Loose boxes (full line height), page space.</summary>
    public PdfBox[] Boxes { get; }

    public PdfPoint[] Origins { get; }

    internal static PageText Load(IntPtr page)
    {
        var handle = Pdfium.FPDFText_LoadPage(page);
        if (handle == IntPtr.Zero)
        {
            throw new PdfEditorException("The page's text couldn't be read.");
        }

        return new PageText(handle);
    }

    /// <summary>The character nearest a point, or -1.</summary>
    public int HitTest(PdfPoint point, double tolerance) =>
        Pdfium.FPDFText_GetCharIndexAtPos(_handle, point.X, point.Y, tolerance, tolerance) is var i and >= 0 && i < Count ? i : -1;

    /// <summary>The best character for placing a selection end: the one under the point, else the closest on its line.</summary>
    public int Nearest(PdfPoint point)
    {
        var hit = HitTest(point, 2);
        if (hit >= 0)
        {
            return hit;
        }

        var best = -1;
        var bestScore = double.MaxValue;
        for (var i = 0; i < Count; i++)
        {
            var box = Boxes[i];
            if (box.IsEmpty)
            {
                continue;
            }

            var dy = point.Y > box.MaxY ? point.Y - box.MaxY : point.Y < box.MinY ? box.MinY - point.Y : 0;
            var dx = point.X > box.MaxX ? point.X - box.MaxX : point.X < box.MinX ? box.MinX - point.X : 0;
            var score = (dy * 4) + dx;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    /// <summary>Selection rectangles (page space) for a run of characters.</summary>
    public IReadOnlyList<PdfBox> Rects(int start, int count)
    {
        var rects = new List<PdfBox>();
        if (count <= 0 || start < 0 || start >= Count)
        {
            return rects;
        }

        count = Math.Min(count, Count - start);
        var n = Pdfium.FPDFText_CountRects(_handle, start, count);
        for (var i = 0; i < n; i++)
        {
            double l, t, r, b;
            if (Pdfium.FPDFText_GetRect(_handle, i, &l, &t, &r, &b) != 0)
            {
                rects.Add(new PdfBox(l, b, r, t).Normalized());
            }
        }

        return rects;
    }

    public string GetText(int start, int count)
    {
        if (count <= 0 || start < 0 || start >= Count)
        {
            return "";
        }

        count = Math.Min(count, Count - start);
        var buffer = new char[count + 1];
        fixed (char* p = buffer)
        {
            var written = Pdfium.FPDFText_GetText(_handle, start, count, p);
            return new string(buffer, 0, Math.Max(0, written - 1));
        }
    }

    public string AllText() => GetText(0, Count);

    /// <summary>Every match of <paramref name="query"/> on the page: (first character, length).</summary>
    public IReadOnlyList<(int Start, int Length)> Find(string query, bool matchCase, bool wholeWord)
    {
        var results = new List<(int, int)>();
        if (string.IsNullOrEmpty(query) || Count == 0)
        {
            return results;
        }

        var flags = (matchCase ? Pdfium.MATCHCASE : 0) | (wholeWord ? Pdfium.MATCHWHOLEWORD : 0);
        var what = query + "\0";
        fixed (char* q = what)
        {
            var search = Pdfium.FPDFText_FindStart(_handle, q, (uint)flags, 0);
            if (search == IntPtr.Zero)
            {
                return results;
            }

            try
            {
                while (Pdfium.FPDFText_FindNext(search) != 0 && results.Count < 10000)
                {
                    results.Add((Pdfium.FPDFText_GetSchResultIndex(search), Pdfium.FPDFText_GetSchCount(search)));
                }
            }
            finally
            {
                Pdfium.FPDFText_FindClose(search);
            }
        }

        return results;
    }

    /// <summary>The word around a character, for double-click.</summary>
    public (int Start, int Length) WordAt(int index)
    {
        if (index < 0 || index >= Count)
        {
            return (0, 0);
        }

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '\'' or '’';
        if (!IsWord(Chars[index]))
        {
            return (index, 1);
        }

        var start = index;
        while (start > 0 && IsWord(Chars[start - 1]))
        {
            start--;
        }

        var end = index;
        while (end + 1 < Count && IsWord(Chars[end + 1]))
        {
            end++;
        }

        return (start, end - start + 1);
    }

    /// <summary>The line around a character (between PDFium's inferred line breaks), for triple-click.</summary>
    public (int Start, int Length) LineAt(int index)
    {
        if (index < 0 || index >= Count)
        {
            return (0, 0);
        }

        var start = index;
        while (start > 0 && Chars[start - 1] is not ('\n' or '\r'))
        {
            start--;
        }

        var end = index;
        while (end + 1 < Count && Chars[end + 1] is not ('\n' or '\r'))
        {
            end++;
        }

        return (start, end - start + 1);
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            Pdfium.FPDFText_ClosePage(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
