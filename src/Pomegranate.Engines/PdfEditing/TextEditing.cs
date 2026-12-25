using System.Text;

namespace Pomegranate.Engines.PdfEditing;

public enum CaretMove
{
    Left,
    Right,
    WordLeft,
    WordRight,
    Up,
    Down,
    LineStart,
    LineEnd,
    BlockStart,
    BlockEnd,
}

/// <summary>Writes laid-out text into the page as PDF text objects.</summary>
internal static class TextWriter
{
    public static unsafe List<IntPtr> Create(PdfDoc doc, PageSlot slot, BlockLayout layout)
    {
        var objects = new List<IntPtr>();
        var toPage = slot.ToPage;
        foreach (var run in layout.Runs)
        {
            var obj = Pdfium.FPDFPageObj_CreateTextObj(doc.Handle, run.Font.Handle, run.Style.Size);
            if (obj == IntPtr.Zero)
            {
                continue;
            }

            var text = run.Text + "\0";
            fixed (char* p = text)
            {
                Pdfium.FPDFText_SetText(obj, p);
            }

            var display = new Affine(run.Style.ScaleX, 0, 0, -run.Style.ScaleY, run.X, run.Baseline);
            var matrix = display.Then(toPage).ToFs();
            Pdfium.FPDFPageObj_SetMatrix(obj, &matrix);
            var fill = run.Style.Fill;
            Pdfium.FPDFPageObj_SetFillColor(obj, (fill >> 16) & 0xFF, (fill >> 8) & 0xFF, fill & 0xFF, fill >> 24);
            if (run.Style.Mode != Pdfium.TEXTRENDERMODE_FILL)
            {
                Pdfium.FPDFTextObj_SetTextRenderMode(obj, run.Style.Mode);
            }

            if (run.Style.Mode is 1 or 2)
            {
                var stroke = run.Style.Stroke;
                Pdfium.FPDFPageObj_SetStrokeColor(obj, (stroke >> 16) & 0xFF, (stroke >> 8) & 0xFF, stroke & 0xFF, stroke >> 24);
                Pdfium.FPDFPageObj_SetStrokeWidth(obj, run.Style.StrokeWidth);
            }

            objects.Add(obj);
        }

        return objects;
    }

    /// <summary>
    /// Reads back text written in the PDF's own fonts. A font that only has some letters (or maps them oddly)
    /// can draw the wrong glyph; those letters get marked so the next layout uses an installed font instead.
    /// </summary>
    public static unsafe bool FindBadLetters(PdfDoc doc, PageSlot slot, BlockLayout layout, IReadOnlyList<IntPtr> objects)
    {
        if (layout.Runs.All(r => r.Font.IsSystem))
        {
            return false;
        }

        var text = doc.Text(slot);
        var found = false;
        var count = Math.Min(objects.Count, layout.Runs.Count);
        for (var i = 0; i < count; i++)
        {
            var run = layout.Runs[i];
            if (run.Font.IsSystem)
            {
                continue;
            }

            var length = Pdfium.FPDFTextObj_GetText(objects[i], text.Handle, null, 0);
            var actual = "";
            if (length > 2)
            {
                var buffer = new char[(length + 1) / 2];
                fixed (char* p = buffer)
                {
                    Pdfium.FPDFTextObj_GetText(objects[i], text.Handle, p, length);
                }

                actual = new string(buffer).TrimEnd('\0');
            }

            var want = new string(run.Text.Where(c => !char.IsWhiteSpace(c)).ToArray());
            var got = new string(actual.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (want == got)
            {
                continue;
            }

            found = true;
            if (want.Length == got.Length)
            {
                doc.Fonts.MarkBad(run.Font, want.Where((c, k) => got[k] != c));
            }
            else
            {
                doc.Fonts.MarkBad(run.Font, want);
            }
        }

        return found;
    }
}

/// <summary>
/// Editing one block of text in place: caret, selection, typing, styles. Every change re-lays the block out
/// and swaps its text objects, as one undo step (typing in a burst merges into one step).
/// </summary>
public sealed class TextEditSession
{
    private readonly PdfDoc _doc;
    private IReadOnlyList<IntPtr> _current;
    private SwapObjectsCommand? _command;
    private string _lastKind = "";
    private DateTime _lastEdit;
    private TextStyle? _pendingStyle;
    private double? _goalX;

    private TextEditSession(PdfDoc doc, PageSlot slot, TextBlockState state, IReadOnlyList<IntPtr> objects, bool invisible)
    {
        _doc = doc;
        Slot = slot;
        State = state;
        _current = objects;
        Invisible = invisible;
        Layout = TextLayout.Compute(state, doc.Fonts);
        slot.Pinned = true;
    }

    public PageSlot Slot { get; }

    public TextBlockState State { get; private set; }

    public BlockLayout Layout { get; private set; }

    public int Caret { get; private set; }

    public int Anchor { get; private set; }

    public bool Invisible { get; }

    public bool HasSelection => Caret != Anchor;

    public int SelectionStart => Math.Min(Caret, Anchor);

    public int SelectionEnd => Math.Max(Caret, Anchor);

    /// <summary>The text objects drawing this block right now.</summary>
    public IReadOnlyList<IntPtr> Objects => _current;

    /// <summary>The box the text wraps in (display space), for the editing frame.</summary>
    public PdfBox Frame
    {
        get
        {
            var bounds = Layout.Bounds;
            return new PdfBox(Math.Min(State.Left, bounds.MinX), bounds.MinY, Math.Max(State.Right, bounds.MaxX), bounds.MaxY);
        }
    }

    // ---- Starting -------------------------------------------------------------------------------------

    public static TextEditSession Start(PdfDoc doc, PageSlot slot, TextBlock block, PdfPoint? click)
    {
        var state = slot.TextStates.TryGetValue(block.Objects[0], out var known) && block.Objects.All(o => slot.TextStates.TryGetValue(o, out var s) && s == known)
            ? known
            : block.State;
        var session = new TextEditSession(doc, slot, state, block.Objects, block.Invisible);
        if (click is { } p)
        {
            session.Caret = session.Anchor = session.Layout.HitTest(p);
        }
        else
        {
            session.Caret = session.Anchor = state.Text.Length;
        }

        return session;
    }

    /// <summary>Picks up editing at a state undo or redo brought back.</summary>
    internal static TextEditSession Resume(PdfDoc doc, PageSlot slot, TextBlockState state, IReadOnlyList<IntPtr> objects, int caret)
    {
        var session = new TextEditSession(doc, slot, state, objects, false);
        session.Caret = session.Anchor = Math.Clamp(caret, 0, state.Text.Length);
        return session;
    }

    /// <summary>
    /// After undo or redo of a text change, the session to continue editing that block (caret where the text
    /// changed), or null if the step wasn't a text change.
    /// </summary>
    public static TextEditSession? ResumeAfter(PdfDoc doc, PdfCommand? command, bool undone)
    {
        if (command is not SwapObjectsCommand swap || doc.SlotById(swap.PageId) is not { } slot)
        {
            return null;
        }

        var state = (undone ? swap.Before : swap.After) as TextBlockState;
        var other = (undone ? swap.After : swap.Before) as TextBlockState;
        if (state is null)
        {
            return null;
        }

        var caret = 0;
        if (other is not null)
        {
            var a = state.Text;
            var b = other.Text;
            while (caret < a.Length && caret < b.Length && a[caret] == b[caret])
            {
                caret++;
            }

            var tail = 0;
            while (tail < a.Length - caret && tail < b.Length - caret && a[a.Length - 1 - tail] == b[b.Length - 1 - tail])
            {
                tail++;
            }

            caret = a.Length - tail;
        }

        return Resume(doc, slot, state, undone ? swap.Removed : swap.Added, caret);
    }

    /// <summary>A new, empty text box whose first line's top is at <paramref name="at"/>.</summary>
    public static TextEditSession StartNew(PdfDoc doc, PageSlot slot, PdfPoint at, TextStyle style)
    {
        var (ascent, _) = doc.Fonts.Metrics(style.Font);
        var right = Math.Max(at.X + 72, slot.Width - 36);
        var state = new TextBlockState
        {
            Text = "",
            Styles = [],
            Left = at.X,
            Right = right,
            FirstBaseline = at.Y + (ascent * style.VisualSize),
            Leading = style.VisualSize * 1.2,
            BaseSize = style.VisualSize,
            Align = TextAlign.Left,
            EmptyStyle = style,
        };
        return new TextEditSession(doc, slot, state, [], false);
    }

    /// <summary>A default style for new text: Arial (or Segoe UI), black, at the given size.</summary>
    public static TextStyle DefaultStyle(PdfDoc doc, double size) =>
        new(doc.Fonts.Default(), (float)size, 1, 1, 0xFF000000, 0, 0xFF000000, 1, 0);

    // ---- Caret and selection -----------------------------------------------------------------------------

    public (PdfPoint Top, PdfPoint Bottom) CaretLine
    {
        get
        {
            var (x, lineIndex) = Layout.CaretAt(Caret);
            var line = Layout.Lines[Math.Clamp(lineIndex, 0, Layout.Lines.Length - 1)];
            return (new PdfPoint(x, line.Baseline - line.Ascent), new PdfPoint(x, line.Baseline + line.Descent));
        }
    }

    public IReadOnlyList<PdfBox> SelectionRects => Layout.SelectionRects(SelectionStart, SelectionEnd);

    public string SelectedText => HasSelection ? State.Text[SelectionStart..SelectionEnd].Replace("\t", "\t") : "";

    public string AllText => State.Text;

    /// <summary>The style new letters would get, for the toolbar.</summary>
    public TextStyle CurrentStyle => _pendingStyle ?? StyleAt(HasSelection ? SelectionStart + 1 : Caret);

    public void Click(PdfPoint p, bool extend)
    {
        Caret = Layout.HitTest(p);
        if (!extend)
        {
            Anchor = Caret;
        }

        Moved();
    }

    public void SelectWord(PdfPoint p)
    {
        var i = Layout.HitTest(p);
        var text = State.Text;
        var start = Math.Min(i, text.Length);
        var end = start;
        while (start > 0 && IsWordChar(text[start - 1]))
        {
            start--;
        }

        while (end < text.Length && IsWordChar(text[end]))
        {
            end++;
        }

        if (start == end && end < text.Length)
        {
            end++;
        }

        Anchor = start;
        Caret = end;
        Moved();
    }

    public void SelectParagraph(PdfPoint p)
    {
        var i = Math.Min(Layout.HitTest(p), State.Text.Length);
        var text = State.Text;
        var start = i > 0 ? text.LastIndexOf('\n', i - 1) + 1 : 0;
        var end = text.IndexOf('\n', i);
        Anchor = start;
        Caret = end < 0 ? text.Length : end;
        Moved();
    }

    public void SelectAll()
    {
        Anchor = 0;
        Caret = State.Text.Length;
        Moved();
    }

    public void MoveCaret(CaretMove move, bool extend)
    {
        var text = State.Text;
        var keepGoal = move is CaretMove.Up or CaretMove.Down;
        if (!extend && HasSelection && move is CaretMove.Left or CaretMove.Right)
        {
            Caret = Anchor = move == CaretMove.Left ? SelectionStart : SelectionEnd;
            Moved();
            return;
        }

        switch (move)
        {
            case CaretMove.Left:
                Caret = Math.Max(0, Caret - 1);
                break;
            case CaretMove.Right:
                Caret = Math.Min(text.Length, Caret + 1);
                break;
            case CaretMove.WordLeft:
                Caret = WordLeft(text, Caret);
                break;
            case CaretMove.WordRight:
                Caret = WordRight(text, Caret);
                break;
            case CaretMove.Up:
            case CaretMove.Down:
            {
                var (x, line) = Layout.CaretAt(Caret);
                _goalX ??= x;
                var target = line + (move == CaretMove.Up ? -1 : 1);
                if (target < 0)
                {
                    Caret = 0;
                }
                else if (target >= Layout.Lines.Length)
                {
                    Caret = text.Length;
                }
                else
                {
                    Caret = Layout.HitTestLine(target, _goalX.Value);
                }

                break;
            }

            case CaretMove.LineStart:
            {
                var (_, line) = Layout.CaretAt(Caret);
                Caret = Layout.Lines[line].Start;
                break;
            }

            case CaretMove.LineEnd:
            {
                var (_, line) = Layout.CaretAt(Caret);
                var l = Layout.Lines[line];
                var end = l.End;
                if (end > l.Start && end <= text.Length && (text[end - 1] == '\n' || (l.Wrapped && text[end - 1] == ' ')))
                {
                    end--;
                }

                Caret = end;
                break;
            }

            case CaretMove.BlockStart:
                Caret = 0;
                break;
            case CaretMove.BlockEnd:
                Caret = text.Length;
                break;
        }

        if (!extend)
        {
            Anchor = Caret;
        }

        if (!keepGoal)
        {
            _goalX = null;
        }

        _pendingStyle = null;
        EndTyping();
    }

    private void Moved()
    {
        _goalX = null;
        _pendingStyle = null;
        EndTyping();
    }

    /// <summary>Stops merging further typing into the current undo step.</summary>
    public void EndTyping() => _lastKind = "";

    // ---- Editing ----------------------------------------------------------------------------------------

    /// <summary>Types or pastes text at the caret, replacing any selection. Returns the area to redraw (display space).</summary>
    public PdfBox Insert(string input)
    {
        input = input.Replace("\r\n", "\n").Replace('\r', '\n');
        input = new string(input.Where(c => c == '\n' || c == '\t' || !char.IsControl(c)).ToArray());
        if (input.Length == 0 && !HasSelection)
        {
            return PdfBox.Empty;
        }

        var style = _pendingStyle ?? StyleAt(SelectionStart);
        var text = new StringBuilder(State.Text);
        var styles = State.Styles.ToList();
        text.Remove(SelectionStart, SelectionEnd - SelectionStart);
        styles.RemoveRange(SelectionStart, SelectionEnd - SelectionStart);
        text.Insert(SelectionStart, input);
        styles.InsertRange(SelectionStart, Enumerable.Repeat(style, input.Length));
        var caret = SelectionStart + input.Length;
        var kind = input.Length == 1 && !HasSelection && !char.IsWhiteSpace(input[0]) ? "type" : input.Length == 1 && !HasSelection ? "type" : "paste";
        _pendingStyle = null;
        return Commit(State.With(text.ToString(), [.. styles]), caret, kind);
    }

    public PdfBox Backspace(bool word)
    {
        if (HasSelection)
        {
            return DeleteRange(SelectionStart, SelectionEnd, "delete");
        }

        if (Caret == 0)
        {
            return PdfBox.Empty;
        }

        var start = word ? WordLeft(State.Text, Caret) : Caret - 1;
        if (!word && start > 0 && char.IsLowSurrogate(State.Text[start]))
        {
            start--;
        }

        return DeleteRange(start, Caret, "back");
    }

    public PdfBox Delete(bool word)
    {
        if (HasSelection)
        {
            return DeleteRange(SelectionStart, SelectionEnd, "delete");
        }

        if (Caret >= State.Text.Length)
        {
            return PdfBox.Empty;
        }

        var end = word ? WordRight(State.Text, Caret) : Caret + 1;
        if (!word && end < State.Text.Length && char.IsLowSurrogate(State.Text[end]))
        {
            end++;
        }

        return DeleteRange(Caret, end, "forward");
    }

    private PdfBox DeleteRange(int start, int end, string kind)
    {
        var text = State.Text.Remove(start, end - start);
        var styles = State.Styles.ToList();
        styles.RemoveRange(start, end - start);
        return Commit(State.With(text, [.. styles]), start, kind);
    }

    /// <summary>Changes the look of the selection, or of the next letters typed when nothing is selected.</summary>
    public PdfBox ApplyStyle(Func<TextStyle, TextStyle> change)
    {
        if (!HasSelection)
        {
            _pendingStyle = change(CurrentStyle);
            if (State.Text.Length == 0)
            {
                var empty = State.With("", []);
                State = new TextBlockState
                {
                    Text = "",
                    Styles = [],
                    Left = empty.Left,
                    Right = empty.Right,
                    FirstBaseline = empty.FirstBaseline,
                    FirstIndent = empty.FirstIndent,
                    OtherIndent = empty.OtherIndent,
                    Leading = Math.Max(empty.Leading, _pendingStyle.VisualSize * 1.15),
                    BaseSize = _pendingStyle.VisualSize,
                    Align = empty.Align,
                    Tabs = empty.Tabs,
                    EmptyStyle = _pendingStyle,
                };
                Layout = TextLayout.Compute(State, _doc.Fonts);
            }

            return PdfBox.Empty;
        }

        var styles = State.Styles.ToArray();
        for (var i = SelectionStart; i < SelectionEnd; i++)
        {
            styles[i] = change(styles[i]);
        }

        var caret = Caret;
        var anchor = Anchor;
        var box = Commit(State.With(State.Text, styles), caret, "style");
        Anchor = anchor;
        return box;
    }

    public PdfBox SetAlign(TextAlign align)
    {
        if (State.Align == align)
        {
            return PdfBox.Empty;
        }

        var (caret, anchor) = (Caret, Anchor);
        var state = State.With(State.Text, State.Styles).WithBox(State.Left, State.Right, State.FirstBaseline, align);
        var box = Commit(state, caret, "align");
        Anchor = anchor;
        return box;
    }

    /// <summary>Moves the whole block by a display-space offset.</summary>
    public PdfBox MoveBy(double dx, double dy)
    {
        var (caret, anchor) = (Caret, Anchor);
        var moved = State.With(State.Text, State.Styles).WithBox(State.Left + dx, State.Right + dx, State.FirstBaseline + dy, State.Align);
        var box = Commit(moved, caret, "move");
        Anchor = anchor;
        return box;
    }

    /// <summary>Changes the wrap width (dragging the frame's side).</summary>
    public PdfBox SetWidth(double right)
    {
        var (caret, anchor) = (Caret, Anchor);
        var state = State.With(State.Text, State.Styles).WithBox(State.Left, Math.Max(State.Left + 12, right), State.FirstBaseline, State.Align);
        var box = Commit(state, caret, "width");
        Anchor = anchor;
        return box;
    }

    /// <summary>Redraws the block from its state (turns scanned-text layers into real text).</summary>
    public PdfBox Rewrite(TextBlockState state) => Commit(state, Math.Min(Caret, state.Text.Length), "rewrite");

    private PdfBox Commit(TextBlockState state, int caret, string kind)
    {
        var before = Frame;
        var layout = TextLayout.Compute(state, _doc.Fonts);
        var objects = TextWriter.Create(_doc, Slot, layout);
        var merge = kind is "type" or "back" or "forward" && kind == _lastKind && _command is not null
            && _doc.History.Last == _command && (DateTime.UtcNow - _lastEdit).TotalSeconds < 2;
        Forget(_command is not null && merge ? _command.Added : []);
        if (merge)
        {
            _command!.Replace(_doc, objects, state);
            _doc.History.Touch();
        }
        else
        {
            _command = new SwapObjectsCommand(_doc, Slot, _current, objects, State, state);
            _doc.History.Push(_command);
        }

        if (TextWriter.FindBadLetters(_doc, Slot, layout, objects))
        {
            layout = TextLayout.Compute(state, _doc.Fonts);
            objects = TextWriter.Create(_doc, Slot, layout);
            _command.Replace(_doc, objects, state);
        }

        foreach (var obj in objects)
        {
            Slot.TextStates[obj] = state;
        }

        _current = objects;
        State = state;
        Layout = layout;
        Caret = Anchor = Math.Clamp(caret, 0, state.Text.Length);
        _lastKind = kind;
        _lastEdit = DateTime.UtcNow;
        _goalX = null;
        return before.Union(Frame).Inflate(2);
    }

    private void Forget(IReadOnlyList<IntPtr> objects)
    {
        foreach (var obj in objects)
        {
            Slot.TextStates.Remove(obj);
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------------------

    private TextStyle StyleAt(int index)
    {
        var styles = State.Styles;
        var text = State.Text;
        if (styles.Length == 0)
        {
            return State.EmptyStyle;
        }

        if (index > 0 && index <= text.Length && text[index - 1] != '\n')
        {
            return styles[index - 1];
        }

        if (index < text.Length)
        {
            return styles[index];
        }

        return styles[Math.Clamp(index - 1, 0, styles.Length - 1)];
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '\'' or '’';

    private static int WordLeft(string text, int i)
    {
        while (i > 0 && char.IsWhiteSpace(text[i - 1]))
        {
            i--;
        }

        if (i > 0 && !IsWordChar(text[i - 1]))
        {
            return i - 1;
        }

        while (i > 0 && IsWordChar(text[i - 1]))
        {
            i--;
        }

        return i;
    }

    private static int WordRight(string text, int i)
    {
        if (i < text.Length && !IsWordChar(text[i]) && !char.IsWhiteSpace(text[i]))
        {
            i++;
        }
        else
        {
            while (i < text.Length && IsWordChar(text[i]))
            {
                i++;
            }
        }

        while (i < text.Length && text[i] is ' ' or '\t')
        {
            i++;
        }

        return i;
    }
}
