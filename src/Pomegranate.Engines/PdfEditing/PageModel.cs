namespace Pomegranate.Engines.PdfEditing;

public enum TextAlign
{
    Left,
    Center,
    Right,
    Justify,
}

/// <summary>How a run of text looks. Size is the font size; ScaleX/ScaleY stretch it (display space, y up).</summary>
public sealed record TextStyle(FontRef Font, float Size, float ScaleX, float ScaleY, uint Fill, int Mode, uint Stroke, float StrokeWidth, float Rise)
{
    /// <summary>The size a reader would call it, in points.</summary>
    public double VisualSize => Size * ScaleY;

    public bool Invisible => Mode == Pdfium.TEXTRENDERMODE_INVISIBLE;

    public TextStyle WithFont(FontRef font) => this with { Font = font };
}

/// <summary>Where an original character sat, for the caret before the text is changed.</summary>
internal readonly record struct CharPlace(double X, double Width, int Line);

/// <summary>Everything needed to lay out and redraw a block of text. Display space: points, y down.</summary>
public sealed class TextBlockState
{
    public required string Text { get; init; }

    public required TextStyle[] Styles { get; init; }

    public double Left { get; init; }

    public double Right { get; init; }

    public double FirstBaseline { get; init; }

    public double FirstIndent { get; init; }

    public double OtherIndent { get; init; }

    public double Leading { get; init; }

    public double BaseSize { get; init; }

    public TextAlign Align { get; init; }

    /// <summary>Tab stops, as offsets from Left (columns inside one line of the original).</summary>
    public double[] Tabs { get; init; } = [];

    /// <summary>The style for typing into an empty block.</summary>
    public required TextStyle EmptyStyle { get; init; }

    /// <summary>The original characters' places and line baselines, until the text changes.</summary>
    internal CharPlace[]? Places { get; init; }

    internal double[]? LineBaselines { get; init; }

    public TextBlockState With(string text, TextStyle[] styles) => new()
    {
        Text = text,
        Styles = styles,
        Left = Left,
        Right = Right,
        FirstBaseline = FirstBaseline,
        FirstIndent = FirstIndent,
        OtherIndent = OtherIndent,
        Leading = Leading,
        BaseSize = BaseSize,
        Align = Align,
        Tabs = Tabs,
        EmptyStyle = styles.Length > 0 ? styles[^1] : EmptyStyle,
    };

    public TextBlockState WithBox(double left, double right, double firstBaseline, TextAlign align) => new()
    {
        Text = Text,
        Styles = Styles,
        Left = left,
        Right = right,
        FirstBaseline = firstBaseline,
        FirstIndent = FirstIndent,
        OtherIndent = OtherIndent,
        Leading = Leading,
        BaseSize = BaseSize,
        Align = align,
        Tabs = Tabs,
        EmptyStyle = EmptyStyle,
    };
}

/// <summary>A paragraph (or column of lines) of page text that can be edited as one box.</summary>
public sealed class TextBlock
{
    internal TextBlock(PdfBox bounds, IReadOnlyList<IntPtr> objects, TextBlockState state, bool editable, bool invisible)
    {
        Bounds = bounds;
        Objects = objects;
        State = state;
        Editable = editable;
        Invisible = invisible;
    }

    /// <summary>Display space.</summary>
    public PdfBox Bounds { get; }

    public IReadOnlyList<IntPtr> Objects { get; }

    public TextBlockState State { get; }

    public bool Editable { get; }

    /// <summary>A searchable-text layer (from OCR) over a scanned picture.</summary>
    public bool Invisible { get; }
}

public enum ItemKind
{
    Image,
    Shape,
    Group,
    Text,
}

/// <summary>A non-text page object that can be selected, moved, resized or deleted.</summary>
public sealed record PageItem(IntPtr Object, ItemKind Kind, PdfBox Bounds, Affine Matrix);

/// <summary>A page's text broken into editable blocks, plus the other objects that can be selected.</summary>
public sealed class PageModel
{
    internal PageModel(IReadOnlyList<TextBlock> blocks, IReadOnlyList<PageItem> items, IReadOnlyList<FontRef> fonts)
    {
        Blocks = blocks;
        Items = items;
        Fonts = fonts;
    }

    public IReadOnlyList<TextBlock> Blocks { get; }

    public IReadOnlyList<PageItem> Items { get; }

    /// <summary>The PDF's own fonts used on the page (for bold/italic switches).</summary>
    public IReadOnlyList<FontRef> Fonts { get; }

    public TextBlock? BlockAt(PdfPoint p, double tolerance = 2) =>
        Blocks.Where(b => b.Bounds.Contains(p, tolerance)).OrderBy(b => b.Bounds.Width * b.Bounds.Height).FirstOrDefault();

    public PageItem? ItemAt(PdfPoint p) =>
        Items.Where(i => i.Bounds.Contains(p, 2)).OrderBy(i => i.Bounds.Width * i.Bounds.Height).FirstOrDefault();

    // ---- Building --------------------------------------------------------------------------------

    private sealed class Piece
    {
        public required IntPtr Obj;
        public required TextStyle Style;
        public required bool Editable;
        public double Baseline;
        public readonly List<(char C, double X, double W)> Chars = [];

        public double Left => Chars.Count > 0 ? Chars[0].X : 0;

        public double Right => Chars.Count > 0 ? Chars[^1].X + Chars[^1].W : 0;

        public double Em => Math.Max(1, Style.VisualSize);

        public double Ascent;
        public double Descent;
    }

    private sealed class Line
    {
        public readonly List<Piece> Pieces = [];
        public double Baseline;
        public double Top;
        public double Bottom;

        public double Left => Pieces.Min(p => p.Left);

        public double Right => Pieces.Max(p => p.Right);

        public double Em => Dominant.Em;

        public Piece Dominant => Pieces.MaxBy(p => p.Chars.Count)!;

        public void Add(Piece piece)
        {
            Pieces.Add(piece);
            Top = Pieces.Count == 1 ? piece.Baseline - piece.Ascent : Math.Min(Top, piece.Baseline - piece.Ascent);
            Bottom = Pieces.Count == 1 ? piece.Baseline + piece.Descent : Math.Max(Bottom, piece.Baseline + piece.Descent);
        }
    }

    internal static unsafe PageModel Build(PdfDoc doc, PageSlot slot)
    {
        var page = doc.Load(slot);
        var text = doc.Text(slot);
        doc.Fonts.Observe(text);
        var toDisplay = slot.ToDisplay;
        var pageArea = slot.Width * slot.Height;

        var pieces = new Dictionary<IntPtr, Piece>();
        var items = new List<PageItem>();
        var fonts = new Dictionary<string, FontRef>();
        var count = Pdfium.FPDFPage_CountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = Pdfium.FPDFPage_GetObject(page, i);
            if (obj == IntPtr.Zero || !PdfDoc.IsActive(obj))
            {
                continue;
            }

            var type = Pdfium.FPDFPageObj_GetType(obj);
            float l, b, r, t;
            if (Pdfium.FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) == 0)
            {
                continue;
            }

            var bounds = toDisplay.Apply(new PdfBox(l, b, r, t));
            Pdfium.FsMatrix fm;
            Pdfium.FPDFPageObj_GetMatrix(obj, &fm);
            var matrix = Affine.FromFs(fm);
            switch (type)
            {
                case Pdfium.PAGEOBJ_TEXT:
                    var piece = TextPiece(doc, obj, matrix, toDisplay);
                    if (piece is not null)
                    {
                        pieces[obj] = piece;
                        fonts.TryAdd(piece.Style.Font.Key, piece.Style.Font);
                    }

                    break;
                case Pdfium.PAGEOBJ_IMAGE:
                    items.Add(new PageItem(obj, ItemKind.Image, bounds, matrix));
                    break;
                case Pdfium.PAGEOBJ_FORM:
                    if (bounds.Width * bounds.Height < pageArea * 0.8)
                    {
                        items.Add(new PageItem(obj, ItemKind.Group, bounds, matrix));
                    }

                    break;
                case Pdfium.PAGEOBJ_PATH:
                    // Skip page backgrounds, rules spanning the page and hairlines nobody means to grab.
                    if (bounds.Width * bounds.Height < pageArea * 0.5 && (bounds.Width > 3 || bounds.Height > 3))
                    {
                        items.Add(new PageItem(obj, ItemKind.Shape, bounds, matrix));
                    }

                    break;
            }
        }

        // Characters, in the order PDFium read them, go to the object that drew them.
        Piece? last = null;
        var pendingSpace = false;
        for (var i = 0; i < text.Count; i++)
        {
            var c = text.Chars[i];
            if (text.Generated[i])
            {
                pendingSpace |= c == ' ';
                continue;
            }

            if (!pieces.TryGetValue(text.Objects[i], out var piece))
            {
                last = null;
                pendingSpace = false;
                continue;
            }

            var origin = toDisplay.Apply(text.Origins[i]);
            var box = toDisplay.Apply(text.Boxes[i]);
            var width = Math.Max(0, box.MaxX - origin.X);
            if (width <= 0 || width > piece.Em * 4)
            {
                width = piece.Em * 0.5;
            }

            if (piece == last && pendingSpace && piece.Chars.Count > 0 && piece.Chars[^1].C != ' ' && c != ' ')
            {
                var gapStart = piece.Right;
                piece.Chars.Add((' ', gapStart, Math.Max(0, origin.X - gapStart)));
            }

            if (text.Broken[i] || c is '�' or '\0' or '\r' or '\n')
            {
                piece.Editable = false;
            }

            // Fix the previous character's advance now that this one's position is known.
            if (piece.Chars.Count > 0)
            {
                var (pc, px, pw) = piece.Chars[^1];
                var advance = origin.X - px;
                if (advance > 0 && advance < pw * 1.6 + 0.5)
                {
                    piece.Chars[^1] = (pc, px, advance);
                }
            }

            piece.Chars.Add((c, origin.X, width));
            last = piece;
            pendingSpace = false;
        }

        var lines = GroupLines(pieces.Values.Where(p => p.Chars.Count > 0));
        var blocks = GroupBlocks(lines);
        var margin = Math.Clamp(lines.Count > 0 ? lines.Min(l => l.Left) : 72, 18, 90);
        var result = blocks.Select(block => MakeBlock(block, slot.Width, margin)).ToList();
        return new PageModel(result, items, fonts.Values.ToList());
    }

    private static unsafe Piece? TextPiece(PdfDoc doc, IntPtr obj, Affine matrix, Affine toDisplay)
    {
        var font = Pdfium.FPDFTextObj_GetFont(obj);
        float size;
        if (font == IntPtr.Zero || Pdfium.FPDFTextObj_GetFontSize(obj, &size) == 0 || size <= 0)
        {
            return null;
        }

        var display = matrix.Then(toDisplay);
        var sx = display.A;
        var sy = -display.D;
        var upright = sx > 0 && sy > 0 && Math.Abs(display.B) < sx * 0.01 && Math.Abs(display.C) < sy * 0.01;
        if (!upright)
        {
            return null;
        }

        var mode = Pdfium.FPDFTextObj_GetTextRenderMode(obj);
        uint r, g, b, a;
        var fill = Pdfium.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a) != 0 ? (a << 24) | (r << 16) | (g << 8) | b : 0xFF000000;
        var stroke = Pdfium.FPDFPageObj_GetStrokeColor(obj, &r, &g, &b, &a) != 0 ? (a << 24) | (r << 16) | (g << 8) | b : 0xFF000000;
        float strokeWidth;
        if (Pdfium.FPDFPageObj_GetStrokeWidth(obj, &strokeWidth) == 0)
        {
            strokeWidth = 1;
        }

        var fontRef = doc.Fonts.FromPdf(font);
        var style = new TextStyle(fontRef, size, (float)sx, (float)sy, fill, Math.Max(0, mode), stroke, strokeWidth, 0);
        var (ascent, descent) = doc.Fonts.Metrics(fontRef);
        var origin = toDisplay.Apply(matrix.E, matrix.F);
        return new Piece
        {
            Obj = obj,
            Style = style,
            Editable = mode is >= 0 and <= 3,
            Baseline = origin.Y,
            Ascent = ascent * style.VisualSize,
            Descent = -descent * style.VisualSize,
        };
    }

    private static List<Line> GroupLines(IEnumerable<Piece> all)
    {
        var lines = new List<Line>();
        foreach (var piece in all.OrderBy(p => Math.Round(p.Baseline, 1)).ThenBy(p => p.Left))
        {
            Line? best = null;
            foreach (var line in lines)
            {
                var overlap = Math.Min(line.Bottom, piece.Baseline + piece.Descent) - Math.Max(line.Top, piece.Baseline - piece.Ascent);
                var height = Math.Min(line.Bottom - line.Top, piece.Ascent + piece.Descent);
                if (height <= 0 || overlap < height * 0.5)
                {
                    continue;
                }

                // Same baseline band: join if it continues the line rather than sitting on top of it.
                var em = Math.Max(line.Em, piece.Em);
                var gap = piece.Left >= line.Right ? piece.Left - line.Right : line.Left - piece.Right;
                var overlapsText = line.Pieces.Any(p => piece.Left < p.Right - em * 0.2 && piece.Right > p.Left + em * 0.2);
                if (gap <= em * 1.25 && !overlapsText)
                {
                    best = line;
                    break;
                }
            }

            if (best is null)
            {
                best = new Line();
                lines.Add(best);
            }

            best.Add(piece);
        }

        foreach (var line in lines)
        {
            line.Pieces.Sort((a, b) => a.Left.CompareTo(b.Left));
            line.Baseline = line.Dominant.Baseline;
        }

        return lines;
    }

    private static List<List<Line>> GroupBlocks(List<Line> lines)
    {
        var ordered = lines.OrderBy(l => l.Baseline).ThenBy(l => l.Left).ToList();
        var blocks = new List<List<Line>>();
        foreach (var line in ordered)
        {
            List<Line>? best = null;
            var bestGap = double.MaxValue;
            foreach (var block in blocks)
            {
                var prev = block[^1];
                var gap = line.Baseline - prev.Baseline;
                var em = Math.Max(prev.Em, line.Em);
                if (gap < em * 0.8 || gap > em * 2.2)
                {
                    continue;
                }

                var ratio = line.Em / prev.Em;
                if (ratio < 0.75 || ratio > 1.33)
                {
                    continue;
                }

                var overlap = Math.Min(prev.Right, line.Right) - Math.Max(prev.Left, line.Left);
                var minWidth = Math.Min(prev.Right - prev.Left, line.Right - line.Left);
                var aligned = Math.Abs(prev.Left - line.Left) < em * 0.5;
                if (!aligned && overlap < minWidth * 0.4)
                {
                    continue;
                }

                if (block.Count >= 2)
                {
                    var leading = block[^1].Baseline - block[^2].Baseline;
                    if (Math.Abs(gap - leading) > leading * 0.3 + 0.5)
                    {
                        continue;
                    }
                }

                // Nothing else may sit between the two lines.
                var between = ordered.Any(o => o != line && o != prev && o.Baseline > prev.Baseline + 0.5 && o.Baseline < line.Baseline - 0.5
                    && Math.Min(o.Right, line.Right) > Math.Max(o.Left, line.Left));
                if (between || gap >= bestGap)
                {
                    continue;
                }

                best = block;
                bestGap = gap;
            }

            if (best is null)
            {
                blocks.Add([line]);
            }
            else
            {
                best.Add(line);
            }
        }

        return blocks;
    }

    private static TextBlock MakeBlock(List<Line> lines, double pageWidth, double margin)
    {
        var objects = lines.SelectMany(l => l.Pieces).Select(p => p.Obj).ToList();
        var editable = lines.SelectMany(l => l.Pieces).All(p => p.Editable);
        var invisible = lines.SelectMany(l => l.Pieces).All(p => p.Style.Invisible);
        var dominant = lines.SelectMany(l => l.Pieces).GroupBy(p => p.Style).MaxBy(g => g.Sum(p => p.Chars.Count))!.First().Style;
        var baseSize = dominant.VisualSize;

        var left = lines.Min(l => l.Left);
        var right = lines.Max(l => l.Right);
        var top = lines.Min(l => l.Top);
        var bottom = lines.Max(l => l.Bottom);
        var leading = lines.Count >= 2
            ? Median(lines.Zip(lines.Skip(1), (a, b) => b.Baseline - a.Baseline))
            : baseSize * 1.2;

        // Line breaks: soft when the next line's first word wouldn't have fit on this one.
        var hard = new bool[lines.Count];
        for (var i = 0; i + 1 < lines.Count; i++)
        {
            var next = lines[i + 1];
            var firstWord = FirstWordWidth(next);
            var spaceWidth = lines[i].Em * 0.28;
            var lastChar = LastChar(lines[i]);
            var bullet = FirstChar(next) is '•' or '◦' or '▪' or '‣' or '–' or '-' or '*' || StartsNumbered(next);
            hard[i] = bullet || (lastChar != '-' && lines[i].Right + spaceWidth + firstWord < right - 1);
        }

        var firstLines = Enumerable.Range(0, lines.Count).Where(i => i == 0 || hard[i - 1]).ToHashSet();
        var otherLefts = lines.Where((_, i) => !firstLines.Contains(i)).Select(l => l.Left).ToList();
        var otherLeft = otherLefts.Count > 0 ? Median(otherLefts) : lines[0].Left;
        var firstIndent = lines[0].Left - left;
        var otherIndent = otherLeft - left;

        var align = TextAlign.Left;
        var tolerance = 1.5;
        if (lines.Count >= 2)
        {
            var lefts = lines.Where((_, i) => !firstLines.Contains(i) || Math.Abs(lines[i].Left - otherLeft) < tolerance).Select(l => l.Left).ToList();
            var leftAligned = lefts.Count == 0 || lefts.Max() - lefts.Min() < tolerance;
            var rights = lines.Select(l => l.Right).ToList();
            var centers = lines.Select(l => (l.Left + l.Right) / 2).ToList();
            var softRights = lines.Where((_, i) => i + 1 < lines.Count && !hard[i]).Select(l => l.Right).ToList();
            if (leftAligned && softRights.Count > 0 && softRights.All(r => right - r < tolerance) && lines.Any(l => right - l.Right > tolerance * 3))
            {
                align = TextAlign.Justify;
            }
            else if (!leftAligned && rights.Max() - rights.Min() < tolerance)
            {
                align = TextAlign.Right;
            }
            else if (!leftAligned && centers.Max() - centers.Min() < tolerance)
            {
                align = TextAlign.Center;
                var center = centers.Average();
                var half = lines.Max(l => (l.Right - l.Left) / 2);
                left = center - half;
                right = center + half;
                firstIndent = otherIndent = 0;
            }
            else if (leftAligned && softRights.Count > 0 && softRights.All(r => right - r < tolerance))
            {
                align = TextAlign.Justify;
            }
        }
        else
        {
            var line = lines[0];
            var center = (line.Left + line.Right) / 2;
            var rightLimit = pageWidth - margin;
            if (Math.Abs(center - (pageWidth / 2)) < 3 && line.Right - line.Left < pageWidth * 0.7)
            {
                align = TextAlign.Center;
                var half = Math.Max((line.Right - line.Left) / 2, Math.Min(center - margin, rightLimit - center));
                left = center - half;
                right = center + half;
            }
            else if (Math.Abs(line.Right - rightLimit) < 2 && line.Left > pageWidth / 2)
            {
                align = TextAlign.Right;
            }
            else
            {
                right = Math.Max(line.Right, rightLimit);
            }

            firstIndent = otherIndent = 0;
        }

        // The text, its styles, tab stops and where every original character was.
        var sb = new System.Text.StringBuilder();
        var styles = new List<TextStyle>();
        var places = new List<CharPlace>();
        var tabs = new List<double>();
        for (var li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            Piece? prevPiece = null;
            foreach (var piece in line.Pieces)
            {
                var style = piece.Style with { Rise = (float)(line.Baseline - piece.Baseline) };
                if (prevPiece is not null)
                {
                    var gap = piece.Left - prevPiece.Right;
                    var lastWasSpace = sb.Length > 0 && sb[^1] == ' ';
                    if (gap > piece.Em * 0.15 && !lastWasSpace && piece.Chars[0].C != ' ')
                    {
                        sb.Append(' ');
                        styles.Add(styles[^1]);
                        places.Add(new CharPlace(prevPiece.Right, gap, li));
                    }
                }

                for (var ci = 0; ci < piece.Chars.Count; ci++)
                {
                    var (c, x, w) = piece.Chars[ci];
                    if (c == ' ' && w > piece.Em * 1.25 && ci + 1 < piece.Chars.Count)
                    {
                        // A wide gap inside one object: a column, kept as a tab stop.
                        sb.Append('\t');
                        tabs.Add(piece.Chars[ci + 1].X - left);
                    }
                    else
                    {
                        sb.Append(c == '\t' ? ' ' : c);
                    }

                    styles.Add(style);
                    places.Add(new CharPlace(x, w, li));
                }

                prevPiece = piece;
            }

            if (li + 1 < lines.Count)
            {
                var endX = line.Right;
                if (hard[li])
                {
                    sb.Append('\n');
                    styles.Add(styles[^1]);
                    places.Add(new CharPlace(endX, 0, li));
                }
                else if (sb.Length > 0 && sb[^1] is not (' ' or '-'))
                {
                    sb.Append(' ');
                    styles.Add(styles[^1]);
                    places.Add(new CharPlace(endX, 0, li));
                }
            }
        }

        var state = new TextBlockState
        {
            Text = sb.ToString(),
            Styles = [.. styles],
            Left = left,
            Right = Math.Max(right, left + 1),
            FirstBaseline = lines[0].Baseline,
            FirstIndent = firstIndent,
            OtherIndent = otherIndent,
            Leading = Math.Max(leading, baseSize * 0.8),
            BaseSize = baseSize,
            Align = align,
            Tabs = [.. tabs],
            EmptyStyle = dominant,
            Places = [.. places],
            LineBaselines = lines.Select(l => l.Baseline).ToArray(),
        };

        var bounds = new PdfBox(Math.Min(left, lines.Min(l => l.Left)), top, Math.Max(right, lines.Max(l => l.Right)), bottom);
        if (lines.Count == 1 || align is TextAlign.Center)
        {
            // Single lines and centred titles: frame the text itself, not the room left to grow into.
            bounds = new PdfBox(lines.Min(l => l.Left), top, lines.Max(l => l.Right), bottom);
        }

        return new TextBlock(bounds, objects, state, editable, invisible);
    }

    private static double FirstWordWidth(Line line)
    {
        var piece = line.Pieces[0];
        var start = piece.Chars[0].X;
        foreach (var (c, x, _) in piece.Chars)
        {
            if (c == ' ')
            {
                return x - start;
            }
        }

        return piece.Right - start;
    }

    private static char LastChar(Line line)
    {
        var chars = line.Pieces[^1].Chars;
        for (var i = chars.Count - 1; i >= 0; i--)
        {
            if (chars[i].C != ' ')
            {
                return chars[i].C;
            }
        }

        return ' ';
    }

    private static char FirstChar(Line line) => line.Pieces[0].Chars[0].C;

    private static bool StartsNumbered(Line line)
    {
        var chars = line.Pieces[0].Chars;
        var i = 0;
        while (i < chars.Count && i < 3 && char.IsDigit(chars[i].C))
        {
            i++;
        }

        return i > 0 && i < chars.Count && chars[i].C is '.' or ')';
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }
}
