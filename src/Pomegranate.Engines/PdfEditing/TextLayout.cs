namespace Pomegranate.Engines.PdfEditing;

/// <summary>One laid-out line of a block. Start..End are character indices (End exclusive).</summary>
public readonly record struct LayoutLine(int Start, int End, double Baseline, double Ascent, double Descent, double Left, double Right, bool Wrapped);

/// <summary>A piece of text drawn as one PDF text object.</summary>
internal sealed record LayoutRun(TextStyle Style, FontRef Font, string Text, double X, double Baseline);

/// <summary>Where every character of a block goes (display space), and the text objects that draw it.</summary>
public sealed class BlockLayout
{
    internal BlockLayout(string text, double[] x, double[] width, int[] lineOf, LayoutLine[] lines, List<LayoutRun> runs)
    {
        Text = text;
        X = x;
        Width = width;
        LineOf = lineOf;
        Lines = lines;
        Runs = runs;
        var bounds = PdfBox.Empty;
        foreach (var line in lines)
        {
            var box = new PdfBox(line.Left, line.Baseline - line.Ascent, Math.Max(line.Right, line.Left + 1), line.Baseline + line.Descent);
            bounds = bounds.IsEmpty ? box : bounds.Union(box);
        }

        Bounds = bounds;
    }

    public string Text { get; }

    public double[] X { get; }

    public double[] Width { get; }

    public int[] LineOf { get; }

    public LayoutLine[] Lines { get; }

    public PdfBox Bounds { get; }

    internal List<LayoutRun> Runs { get; }

    /// <summary>The caret's x and line for a position between characters (0..Length).</summary>
    public (double X, int Line) CaretAt(int index)
    {
        var n = Text.Length;
        if (n == 0 || Lines.Length == 0)
        {
            return (Lines.Length > 0 ? Lines[0].Left : 0, 0);
        }

        index = Math.Clamp(index, 0, n);
        if (index < n)
        {
            var line = LineOf[index];
            // At a soft wrap the position belongs to the start of the next line.
            return (X[index], line);
        }

        if (Text[n - 1] == '\n')
        {
            var lastLine = Lines.Length - 1;
            return (Lines[lastLine].Left, lastLine);
        }

        return (X[n - 1] + Width[n - 1], LineOf[n - 1]);
    }

    /// <summary>The position nearest a point.</summary>
    public int HitTest(PdfPoint p)
    {
        if (Lines.Length == 0)
        {
            return 0;
        }

        var lineIndex = 0;
        var best = double.MaxValue;
        for (var i = 0; i < Lines.Length; i++)
        {
            var line = Lines[i];
            var top = line.Baseline - line.Ascent;
            var bottom = line.Baseline + line.Descent;
            var distance = p.Y < top ? top - p.Y : p.Y > bottom ? p.Y - bottom : 0;
            if (distance < best)
            {
                best = distance;
                lineIndex = i;
            }
        }

        return HitTestLine(lineIndex, p.X);
    }

    public int HitTestLine(int lineIndex, double x)
    {
        var line = Lines[Math.Clamp(lineIndex, 0, Lines.Length - 1)];
        for (var k = line.Start; k < line.End; k++)
        {
            if (Text[k] == '\n')
            {
                return k;
            }

            if (x < X[k] + (Width[k] / 2))
            {
                return k;
            }
        }

        if (line.End > line.Start && line.Wrapped && Text[line.End - 1] == ' ')
        {
            return line.End - 1;
        }

        return line.End;
    }

    /// <summary>Highlight rectangles for a selection.</summary>
    public IReadOnlyList<PdfBox> SelectionRects(int start, int end)
    {
        var rects = new List<PdfBox>();
        if (end <= start)
        {
            return rects;
        }

        foreach (var line in Lines)
        {
            var s = Math.Max(start, line.Start);
            var e = Math.Min(end, line.End);
            if (s >= e && !(line.Start == line.End && start <= line.Start && end > line.Start))
            {
                continue;
            }

            var x1 = s < Text.Length ? X[s] : line.Right;
            var x2 = e < Text.Length && e < line.End ? X[e] : LineEnd(line);
            if (e > s && Text[e - 1] == '\n')
            {
                x2 = Math.Max(x2, x1 + 4);
            }

            rects.Add(new PdfBox(Math.Min(x1, x2), line.Baseline - line.Ascent, Math.Max(x1, x2) + 0.5, line.Baseline + line.Descent));
        }

        return rects;
    }

    private double LineEnd(LayoutLine line)
    {
        for (var k = line.End - 1; k >= line.Start; k--)
        {
            if (Text[k] != '\n')
            {
                return X[k] + Width[k];
            }
        }

        return line.Left;
    }
}

/// <summary>Lays a block's text out in lines, like a word processor: word wrap, alignment, indents, tabs.</summary>
internal static class TextLayout
{
    public static BlockLayout Compute(TextBlockState state, PdfFonts fonts)
    {
        if (state.Places is { } places && state.LineBaselines is { } baselines && places.Length == state.Text.Length)
        {
            return FromOriginal(state, places, baselines, fonts);
        }

        var text = state.Text;
        var n = text.Length;
        var x = new double[n];
        var width = new double[n];
        var lineOf = new int[n];
        var resolved = new FontRef[n];
        var advance = new double[n];
        for (var i = 0; i < n; i++)
        {
            var style = state.Styles[i];
            var c = text[i];
            if (c is '\n' or '\t')
            {
                resolved[i] = style.Font;
                continue;
            }

            resolved[i] = fonts.ForChar(style.Font, c);
            advance[i] = fonts.Advance(resolved[i], c) * style.Size * style.ScaleX;
        }

        var lines = new List<LayoutLine>();
        var runs = new List<LayoutRun>();
        var baseline = state.FirstBaseline;
        var start = 0;
        while (true)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                end = n;
            }

            var first = true;
            var lineStart = start;
            do
            {
                var left = state.Left + (first ? state.FirstIndent : state.OtherIndent);
                var available = Math.Max(1, state.Right - left);
                var cursor = 0.0;
                var lastBreak = -1;
                var j = lineStart;
                var lineEnd = end;
                for (; j < end; j++)
                {
                    var c = text[j];
                    var w = advance[j];
                    if (c == '\t')
                    {
                        var position = left - state.Left + cursor;
                        var stop = state.Tabs.FirstOrDefault(t => t > position + 0.5, double.NaN);
                        w = double.IsNaN(stop) ? Math.Max(state.BaseSize * 0.28, 1) : stop - position;
                    }

                    if (c is not (' ' or '\t') && cursor + w > available + 0.01 && j > lineStart)
                    {
                        lineEnd = lastBreak >= lineStart ? lastBreak + 1 : j;
                        break;
                    }

                    x[j] = cursor;
                    width[j] = w;
                    cursor += w;
                    if (c is ' ' or '\t' or '-' or '/')
                    {
                        lastBreak = j;
                    }
                }

                if (j >= end)
                {
                    lineEnd = end;
                }

                var wrapped = lineEnd < end;
                var lastLineOfParagraph = !wrapped;

                // Visible width (trailing spaces hang past the margin).
                var visibleEnd = lineEnd;
                while (visibleEnd > lineStart && text[visibleEnd - 1] == ' ')
                {
                    visibleEnd--;
                }

                var lineWidth = visibleEnd > lineStart ? x[visibleEnd - 1] + width[visibleEnd - 1] - x[lineStart] : 0;
                var offset = state.Align switch
                {
                    TextAlign.Center => (available - lineWidth) / 2,
                    TextAlign.Right => available - lineWidth,
                    _ => 0,
                };

                var spaces = 0;
                if (state.Align == TextAlign.Justify && !lastLineOfParagraph)
                {
                    for (var k = lineStart; k < visibleEnd; k++)
                    {
                        if (text[k] == ' ')
                        {
                            spaces++;
                        }
                    }
                }

                var extra = spaces > 0 ? Math.Max(0, available - lineWidth) / spaces : 0;
                var origin = lineStart < n && lineEnd > lineStart ? x[lineStart] : 0;
                var shift = 0.0;
                var ascent = 0.0;
                var descent = 0.0;
                var maxSize = 0.0;
                for (var k = lineStart; k < lineEnd; k++)
                {
                    x[k] = left + offset + (x[k] - origin) + shift;
                    lineOf[k] = lines.Count;
                    if (text[k] == ' ' && k < visibleEnd)
                    {
                        width[k] += extra;
                        shift += extra;
                    }

                    var style = state.Styles[k];
                    var (a, d) = fonts.Metrics(resolved[k]);
                    ascent = Math.Max(ascent, (a * style.VisualSize) + Math.Max(0, style.Rise));
                    descent = Math.Max(descent, (-d * style.VisualSize) - Math.Min(0, style.Rise));
                    maxSize = Math.Max(maxSize, style.VisualSize);
                }

                if (lineEnd == lineStart)
                {
                    var style = lineStart < n ? state.Styles[lineStart] : lineStart > 0 ? state.Styles[lineStart - 1] : state.EmptyStyle;
                    var (a, d) = fonts.Metrics(style.Font);
                    ascent = a * style.VisualSize;
                    descent = -d * style.VisualSize;
                    maxSize = style.VisualSize;
                }

                if (lines.Count > 0)
                {
                    baseline += state.Leading * Math.Max(1, maxSize / Math.Max(1, state.BaseSize));
                }

                var lineLeft = left + offset;
                var lineRight = lineLeft + lineWidth;
                if (lineEnd < n && lineEnd == end && end < n)
                {
                    // The paragraph's newline sits at the end of its last line.
                    x[end] = lineRight;
                    width[end] = 0;
                    lineOf[end] = lines.Count;
                }

                lines.Add(new LayoutLine(lineStart, lineEnd == end && end < n ? end + 1 : lineEnd, baseline, ascent, descent, lineLeft, lineRight, wrapped));
                AddRuns(state, text, resolved, x, lineStart, lineEnd, baseline, runs, fonts);
                lineStart = lineEnd;
                first = false;
            }
            while (lineStart < end);

            if (end >= n)
            {
                break;
            }

            start = end + 1;
            if (start == n)
            {
                // Text ends with a newline: an empty last line for the caret.
                var style = state.Styles[n - 1];
                var (a, d) = fonts.Metrics(style.Font);
                baseline += state.Leading;
                lines.Add(new LayoutLine(n, n, baseline, a * style.VisualSize, -d * style.VisualSize, state.Left + state.FirstIndent, state.Left + state.FirstIndent, false));
                break;
            }
        }

        if (lines.Count == 0)
        {
            var style = state.EmptyStyle;
            var (a, d) = fonts.Metrics(style.Font);
            var left = state.Align switch
            {
                TextAlign.Center => (state.Left + state.Right) / 2,
                TextAlign.Right => state.Right,
                _ => state.Left + state.FirstIndent,
            };
            lines.Add(new LayoutLine(0, 0, state.FirstBaseline, a * style.VisualSize, -d * style.VisualSize, left, left, false));
        }

        return new BlockLayout(text, x, width, lineOf, [.. lines], runs);
    }

    private static void AddRuns(TextBlockState state, string text, FontRef[] resolved, double[] x, int start, int end, double baseline, List<LayoutRun> runs, PdfFonts fonts)
    {
        var splitWords = state.Align == TextAlign.Justify;
        var k = start;
        while (k < end)
        {
            var c = text[k];
            if (c is '\n' or '\t' || (c == ' ' && !fonts.CanUse(resolved[k], ' ')))
            {
                k++;
                continue;
            }

            var style = state.Styles[k];
            var font = resolved[k];
            var runStart = k;
            var sb = new System.Text.StringBuilder();
            while (k < end)
            {
                var ch = text[k];
                if (ch is '\n' or '\t' || state.Styles[k] != style || !resolved[k].Equals(font))
                {
                    break;
                }

                if (ch == ' ' && !fonts.CanUse(font, ' '))
                {
                    break;
                }

                sb.Append(ch);
                k++;
                if (ch == ' ' && splitWords)
                {
                    break;
                }
            }

            if (sb.Length == 0)
            {
                k++;
                continue;
            }

            var runText = sb.ToString();
            if (runText.Trim().Length > 0)
            {
                runs.Add(new LayoutRun(style, font, runText, x[runStart], baseline - style.Rise));
            }
        }
    }

    /// <summary>The block as it was drawn originally, so the caret sits on the real letters.</summary>
    private static BlockLayout FromOriginal(TextBlockState state, CharPlace[] places, double[] baselines, PdfFonts fonts)
    {
        var text = state.Text;
        var n = text.Length;
        var x = new double[n];
        var width = new double[n];
        var lineOf = new int[n];
        for (var i = 0; i < n; i++)
        {
            x[i] = places[i].X;
            width[i] = places[i].Width;
            lineOf[i] = places[i].Line;
        }

        var lines = new List<LayoutLine>();
        for (var li = 0; li < baselines.Length; li++)
        {
            var s = Array.IndexOf(lineOf, li);
            if (s < 0)
            {
                continue;
            }

            var e = s;
            while (e < n && lineOf[e] == li)
            {
                e++;
            }

            var ascent = 0.0;
            var descent = 0.0;
            var right = x[s];
            for (var k = s; k < e; k++)
            {
                var style = state.Styles[k];
                var (a, d) = fonts.Metrics(style.Font);
                ascent = Math.Max(ascent, (a * style.VisualSize) + Math.Max(0, style.Rise));
                descent = Math.Max(descent, (-d * style.VisualSize) - Math.Min(0, style.Rise));
                if (text[k] != '\n')
                {
                    right = Math.Max(right, x[k] + width[k]);
                }
            }

            var wrapped = e > s && e < n && text[e - 1] != '\n';
            lines.Add(new LayoutLine(s, e, baselines[li], ascent, descent, x[s], right, wrapped));
        }

        return new BlockLayout(text, x, width, lineOf, [.. lines], []);
    }
}
