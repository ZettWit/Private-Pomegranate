using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

/// <summary>What the mouse and keyboard do on the pages: select text, edit, highlight, draw…</summary>
internal abstract class PdfTool
{
    protected PdfView View { get; private set; } = null!;

    protected PdfHost Host => View.Host;

    public virtual Cursor Cursor => Cursors.Arrow;

    /// <summary>Form fields respond to the mouse with this tool.</summary>
    public virtual bool UsesForms => false;

    /// <summary>A form field has the keyboard (its own undo and copy apply).</summary>
    public virtual bool HasFieldFocus => false;

    /// <summary>Asked before a change: false when the PDF is locked or the user backs out of changing a signed PDF.</summary>
    public Func<bool>? MayChange { get; set; }

    public void Activate(PdfView view)
    {
        View = view;
        OnActivated();
    }

    protected virtual void OnActivated()
    {
    }

    public virtual void Deactivate()
    {
    }

    public virtual Cursor? CursorAt(PageVisual page, PdfPoint p) => null;

    public virtual void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
    }

    public virtual void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
    }

    public virtual void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
    }

    public virtual void OnContext(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
    }

    public virtual bool OnKey(KeyEventArgs e) => false;

    public virtual bool OnText(string text) => false;

    public virtual void Draw(PageVisual page)
    {
    }

    public virtual Task<string?> CopyAsync() => Task.FromResult<string?>(null);

    public virtual bool Cut() => false;

    public virtual bool Paste(string text) => false;

    public virtual bool SelectAll() => false;

    protected bool Allowed() => MayChange?.Invoke() ?? true;

    /// <summary>Re-renders a display-space area of a page and its overlay.</summary>
    protected void Changed(int pageId, PdfBox box)
    {
        View.RenderRegion(pageId, box.Inflate(2));
        View.RefreshOverlay(pageId);
    }
}

/// <summary>Shared look of overlays.</summary>
internal static class Ink
{
    public static readonly Brush Selection = Frozen(Color.FromArgb(0x55, 0x22, 0x77, 0xEE));
    public static readonly Brush Hover = Frozen(Color.FromArgb(0xAA, 0x22, 0x77, 0xEE));
    public static readonly Brush Frame = Frozen(Color.FromArgb(0xFF, 0x22, 0x77, 0xEE));
    public static readonly Brush Caret = Frozen(Colors.Black);
    public static readonly Brush HandleFill = Frozen(Colors.White);
    public static readonly Brush SearchHit = Frozen(Color.FromArgb(0x66, 0xFF, 0xD4, 0x00));
    public static readonly Brush SearchCurrent = Frozen(Color.FromArgb(0x99, 0xFF, 0x8C, 0x00));
    public static readonly Brush FieldTint = Frozen(Color.FromArgb(0x30, 0x22, 0x77, 0xEE));

    public static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Rectangle Box(PageVisual page, PdfBox box, Brush? fill, Brush? stroke = null, double thickness = 1, bool dashed = false)
    {
        var rect = page.ToScreen(box);
        var shape = new Rectangle
        {
            Width = Math.Max(1, rect.Width),
            Height = Math.Max(1, rect.Height),
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = thickness,
            IsHitTestVisible = false,
        };
        if (dashed)
        {
            shape.StrokeDashArray = [4, 3];
        }

        Canvas.SetLeft(shape, rect.X);
        Canvas.SetTop(shape, rect.Y);
        return shape;
    }

    public static IEnumerable<UIElement> Handles(PageVisual page, PdfBox box)
    {
        var rect = page.ToScreen(box);
        foreach (var (x, y) in new[] { (rect.Left, rect.Top), (rect.Right, rect.Top), (rect.Left, rect.Bottom), (rect.Right, rect.Bottom) })
        {
            var handle = new Rectangle { Width = 9, Height = 9, Fill = HandleFill, Stroke = Frame, StrokeThickness = 1.5, IsHitTestVisible = false };
            Canvas.SetLeft(handle, x - 4.5);
            Canvas.SetTop(handle, y - 4.5);
            yield return handle;
        }
    }

    public static Color ToColor(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public static uint ToArgb(Color c) => ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
}

/// <summary>Talks to PDFium's form filling: clicks and keys on fields, links, and where fields are.</summary>
internal sealed class FormRouter
{
    private readonly PdfView _view;
    private readonly Dictionary<int, (IReadOnlyList<PdfBox> Fields, IReadOnlyList<PdfLink> Links)> _cache = [];

    public FormRouter(PdfView view)
    {
        _view = view;
        view.Host.PagesChanged += () => _cache.Clear();
    }

    /// <summary>A form field has the keyboard.</summary>
    public bool Focused { get; private set; }

    private PdfHost Host => _view.Host;

    public void Forget(int pageId) => _cache.Remove(pageId);

    private (IReadOnlyList<PdfBox> Fields, IReadOnlyList<PdfLink> Links) Get(int pageId)
    {
        if (_cache.TryGetValue(pageId, out var cached))
        {
            return cached;
        }

        _cache[pageId] = ([], []);
        _ = Load();
        return _cache[pageId];

        async Task Load()
        {
            try
            {
                var result = await Host.Run(doc =>
                {
                    if (doc.SlotById(pageId) is not { } slot)
                    {
                        return ((IReadOnlyList<PdfBox>)[], (IReadOnlyList<PdfLink>)[]);
                    }

                    var fields = doc.FieldRects(slot).Select(slot.ToDisplay.Apply).ToArray();
                    var links = doc.Links(slot).Select(l => l with { Rect = slot.ToDisplay.Apply(l.Rect) }).ToArray();
                    return ((IReadOnlyList<PdfBox>)fields, (IReadOnlyList<PdfLink>)links);
                }, background: true);
                _cache[pageId] = result;
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public bool IsField(int pageId, PdfPoint p) => Host.CanFillForms && Get(pageId).Fields.Any(f => f.Contains(p, 0.5));

    public PdfLink? LinkAt(int pageId, PdfPoint p) => Get(pageId).Links.FirstOrDefault(l => l.Rect.Contains(p, 0.5));

    public IReadOnlyList<PdfBox> Fields(int pageId) => Get(pageId).Fields;

    private static int Flags(ModifierKeys modifiers) =>
        (modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 0) | (modifiers.HasFlag(ModifierKeys.Control) ? 2 : 0) | (modifiers.HasFlag(ModifierKeys.Alt) ? 4 : 0);

    public async void Mouse(int pageId, PdfPoint p, int kind)
    {
        var flags = Flags(Keyboard.Modifiers);
        try
        {
            Focused = await Host.Run(doc =>
            {
                if (doc.SlotById(pageId) is not { } slot || doc.Form == IntPtr.Zero)
                {
                    return false;
                }

                var page = doc.Load(slot);
                var at = slot.ToPage.Apply(p);
                switch (kind)
                {
                    case 0:
                        PdfForms.MouseDown(doc, page, flags, at);
                        break;
                    case 1:
                        PdfForms.MouseUp(doc, page, flags, at);
                        break;
                    case 2:
                        PdfForms.MouseMove(doc, page, flags, at);
                        return Focused;
                    default:
                        PdfForms.DoubleClick(doc, page, flags, at);
                        break;
                }

                return doc.FocusedFieldPage() is not null;
            });
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Sends a key to the focused field. True if it was for the field.</summary>
    public bool Key(KeyEventArgs e)
    {
        if (!Focused)
        {
            return false;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && key is Key.C or Key.X)
        {
            _ = CopyFromField(cut: key == Key.X);
            return true;
        }

        if (ctrl && key == Key.V)
        {
            if (Clipboard.ContainsText())
            {
                Replace(Clipboard.GetText());
            }

            return true;
        }

        if (ctrl && key is Key.A or Key.Z or Key.Y)
        {
            Run(doc => PdfForms.Command(doc, key == Key.A ? "selectall" : key == Key.Z ? "undo" : "redo"));
            return true;
        }

        var vk = KeyInterop.VirtualKeyFromKey(key);
        var flags = Flags(Keyboard.Modifiers);
        var back = key == Key.Back;
        Run(doc => PdfForms.Key(doc, vk, flags, back));
        if (key == Key.Escape)
        {
            KillFocus();
        }

        return key is not (Key.PageUp or Key.PageDown) || Focused;
    }

    public bool Char(string text)
    {
        if (!Focused)
        {
            return false;
        }

        var chars = text.Where(c => c == '\r' || !char.IsControl(c)).ToArray();
        var flags = Flags(Keyboard.Modifiers);
        Run(doc =>
        {
            foreach (var c in chars)
            {
                PdfForms.Char(doc, c, flags);
            }
        });
        return true;
    }

    public void Replace(string text) => Run(doc => PdfForms.ReplaceSelection(doc, text));

    public async Task<string?> SelectedText()
    {
        try
        {
            return await Host.Run(PdfForms.SelectedText);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task CopyFromField(bool cut)
    {
        var text = await SelectedText();
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            if (cut)
            {
                Replace("");
            }
        }
    }

    public void KillFocus()
    {
        if (Focused)
        {
            Focused = false;
            Run(doc => doc.KillFormFocus());
        }
    }

    private async void Run(Action<PdfDoc> work)
    {
        try
        {
            await Host.Run(work);
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>Selecting page text with the mouse (in one page), as a viewer does.</summary>
internal sealed class TextSelection(PdfView view)
{
    private PdfPoint? _queued;
    private bool _busy;
    private int _version;

    public int PageId { get; private set; } = -1;

    public int Anchor { get; private set; } = -1;

    public int Focus { get; private set; } = -1;

    public bool Dragged { get; private set; }

    public IReadOnlyList<PdfBox> Rects { get; private set; } = [];

    public bool IsEmpty => PageId < 0 || Rects.Count == 0;

    private PdfHost Host => view.Host;

    public void Clear()
    {
        var page = PageId;
        PageId = -1;
        Anchor = Focus = -1;
        Rects = [];
        Dragged = false;
        _version++;
        if (page >= 0)
        {
            view.RefreshOverlay(page);
        }
    }

    public async void Begin(int pageId, PdfPoint p)
    {
        Clear();
        PageId = pageId;
        var version = _version;
        var index = await Safe(doc => doc.SlotById(pageId) is { } slot ? doc.Text(slot).Nearest(slot.ToPage.Apply(p)) : -1);
        if (version == _version)
        {
            Anchor = Focus = index;
        }
    }

    public void Extend(PdfPoint p)
    {
        if (PageId < 0)
        {
            return;
        }

        Dragged = true;
        if (_busy)
        {
            _queued = p;
            return;
        }

        _ = Update(p);
    }

    private async Task Update(PdfPoint p)
    {
        _busy = true;
        var pageId = PageId;
        var anchor = Anchor;
        var version = _version;
        var (focus, rects) = await Safe(doc =>
        {
            if (doc.SlotById(pageId) is not { } slot || anchor < 0)
            {
                return (-1, (IReadOnlyList<PdfBox>)[]);
            }

            var text = doc.Text(slot);
            var at = text.Nearest(slot.ToPage.Apply(p));
            if (at < 0)
            {
                return (-1, []);
            }

            var start = Math.Min(anchor, at);
            var count = Math.Abs(at - anchor) + 1;
            return (at, (IReadOnlyList<PdfBox>)text.Rects(start, count).Select(slot.ToDisplay.Apply).ToArray());
        });
        _busy = false;
        if (version != _version)
        {
            return;
        }

        if (focus >= 0)
        {
            Focus = focus;
            Rects = rects;
            view.RefreshOverlay(pageId);
        }

        if (_queued is { } next)
        {
            _queued = null;
            _ = Update(next);
        }
    }

    /// <summary>Selects the word (or with <paramref name="line"/>, the line) at a point.</summary>
    public async Task SelectAt(int pageId, PdfPoint p, bool line)
    {
        Clear();
        PageId = pageId;
        var version = _version;
        var (start, length, rects) = await Safe(doc =>
        {
            if (doc.SlotById(pageId) is not { } slot)
            {
                return (0, 0, (IReadOnlyList<PdfBox>)[]);
            }

            var text = doc.Text(slot);
            var at = text.HitTest(slot.ToPage.Apply(p), 3);
            if (at < 0)
            {
                return (0, 0, []);
            }

            var (s, l) = line ? text.LineAt(at) : text.WordAt(at);
            return (s, l, (IReadOnlyList<PdfBox>)text.Rects(s, l).Select(slot.ToDisplay.Apply).ToArray());
        });
        if (version != _version || length == 0)
        {
            return;
        }

        Anchor = start;
        Focus = start + length - 1;
        Rects = rects;
        Dragged = true;
        view.RefreshOverlay(pageId);
    }

    public async Task SelectPage(int pageId)
    {
        Clear();
        PageId = pageId;
        var version = _version;
        var (count, rects) = await Safe(doc =>
        {
            if (doc.SlotById(pageId) is not { } slot)
            {
                return (0, (IReadOnlyList<PdfBox>)[]);
            }

            var text = doc.Text(slot);
            return (text.Count, (IReadOnlyList<PdfBox>)text.Rects(0, text.Count).Select(slot.ToDisplay.Apply).ToArray());
        });
        if (version != _version || count == 0)
        {
            return;
        }

        Anchor = 0;
        Focus = count - 1;
        Rects = rects;
        Dragged = true;
        view.RefreshOverlay(pageId);
    }

    public async Task<string> TextAsync()
    {
        if (IsEmpty)
        {
            return "";
        }

        var (pageId, start, count) = (PageId, Math.Min(Anchor, Focus), Math.Abs(Focus - Anchor) + 1);
        return await Safe(doc => doc.SlotById(pageId) is { } slot ? doc.Text(slot).GetText(start, count) : "") ?? "";
    }

    /// <summary>The selection as page-space boxes, one per line (for highlight comments).</summary>
    public async Task<IReadOnlyList<PdfBox>> PageBoxesAsync()
    {
        if (IsEmpty)
        {
            return [];
        }

        var (pageId, start, count) = (PageId, Math.Min(Anchor, Focus), Math.Abs(Focus - Anchor) + 1);
        return await Safe(doc => doc.SlotById(pageId) is { } slot ? doc.Text(slot).Rects(start, count) : []) ?? [];
    }

    public void Draw(PageVisual page)
    {
        if (page.Page.Id != PageId)
        {
            return;
        }

        foreach (var rect in Rects)
        {
            page.Overlay.Children.Add(Ink.Box(page, rect, Ink.Selection));
        }
    }

    private async Task<T?> Safe<T>(Func<PdfDoc, T> work)
    {
        try
        {
            return await Host.Run(work);
        }
        catch (ObjectDisposedException)
        {
            return default;
        }
    }
}

/// <summary>
/// Reading: select and copy text, follow links, fill in forms. In comment mode it also picks comments, and
/// with a markup kind set it turns the selection into a highlight, underline or strike-through.
/// </summary>
internal class SelectTool : PdfTool
{
    private readonly bool _comments;
    private readonly Dictionary<int, IReadOnlyList<AnnotInfo>> _annotations = [];
    private PdfLink? _pressedLink;
    private bool _formPress;
    private Point _pressScreen;
    private AnnotInfo? _selectedAnnot;
    private int _selectedAnnotPage = -1;
    private PdfPoint _dragStart;
    private int _dragPage = -1;
    private PdfPoint _dragNow;

    public SelectTool(bool comments = false, int markup = 0)
    {
        _comments = comments;
        Markup = markup;
    }

    /// <summary>0 for plain selecting, else the comment subtype to make from the selection.</summary>
    public int Markup { get; }

    public uint MarkupColor { get; set; } = 0xFFFFD400;

    public TextSelection Selection { get; private set; } = null!;

    public FormRouter Forms { get; private set; } = null!;

    public override Cursor Cursor => Cursors.IBeam;

    public override bool UsesForms => Markup == 0;

    public override bool HasFieldFocus => Forms?.Focused == true;

    public event Action<string>? Status;

    protected override void OnActivated()
    {
        Selection = new TextSelection(View);
        Forms = new FormRouter(View);
        Host.PagesChanged += () => _annotations.Clear();
    }

    public override void Deactivate()
    {
        Forms.KillFocus();
        Selection.Clear();
    }

    public override Cursor? CursorAt(PageVisual page, PdfPoint p)
    {
        if (Markup == 0 && Forms.IsField(page.Page.Id, p))
        {
            return null;
        }

        if (Markup == 0 && !_comments && Forms.LinkAt(page.Page.Id, p) is not null)
        {
            return Cursors.Hand;
        }

        if (_comments && AnnotAt(page.Page.Id, p) is not null)
        {
            return Cursors.Arrow;
        }

        return Cursors.IBeam;
    }

    public override void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        var id = page.Page.Id;
        _pressScreen = e.GetPosition(page);
        _formPress = false;
        _pressedLink = null;

        if (Markup == 0 && Forms.IsField(id, p))
        {
            if (!Allowed())
            {
                return;
            }

            _formPress = true;
            Selection.Clear();
            Forms.Mouse(id, p, e.ClickCount >= 2 ? 3 : 0);
            return;
        }

        Forms.KillFocus();
        if (_comments && Markup == 0 && AnnotAt(id, p) is { } annot)
        {
            Select(annot, id);
            if (e.ClickCount >= 2 && annot.Subtype == AnnotKinds.Text)
            {
                EditNote(page, annot);
            }

            return;
        }

        Select(null, -1);
        if (Markup == 0 && !_comments && Forms.LinkAt(id, p) is { } link)
        {
            _pressedLink = link;
            return;
        }

        _dragStart = _dragNow = p;
        _dragPage = id;
        if (e.ClickCount == 2)
        {
            _ = Selection.SelectAt(id, p, line: false);
        }
        else if (e.ClickCount >= 3)
        {
            _ = Selection.SelectAt(id, p, line: true);
        }
        else
        {
            Selection.Begin(id, p);
        }
    }

    public override void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (Markup == 0)
            {
                Forms.Mouse(page.Page.Id, p, 2);
            }

            return;
        }

        if (_formPress)
        {
            Forms.Mouse(page.Page.Id, p, 2);
            return;
        }

        if (_pressedLink is not null && (e.GetPosition(page) - _pressScreen).Length > 4)
        {
            _pressedLink = null;
            Selection.Begin(page.Page.Id, p);
        }

        if (_dragPage == page.Page.Id)
        {
            _dragNow = p;
            Selection.Extend(p);
            if (Markup != 0)
            {
                View.RefreshOverlay(page.Page.Id);
            }
        }
    }

    public override async void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        var id = page.Page.Id;
        if (_formPress)
        {
            _formPress = false;
            Forms.Mouse(id, p, 1);
            return;
        }

        if (_pressedLink is { } link)
        {
            _pressedLink = null;
            Follow(link);
            return;
        }

        var dragPage = _dragPage;
        _dragPage = -1;
        if (Markup == 0 || dragPage != id)
        {
            return;
        }

        // Make the comment from the selected text, or from the dragged box where there's no text (scans).
        await Task.Delay(30);
        var boxes = await Selection.PageBoxesAsync();
        var drag = PdfBox.FromPoints(_dragStart, p);
        if (boxes.Count == 0 && drag.Width > 4 && drag.Height > 4)
        {
            boxes = await Host.Run(doc => doc.SlotById(id) is { } slot ? (IReadOnlyList<PdfBox>)[slot.ToPage.Apply(drag)] : []);
        }

        Selection.Clear();
        View.RefreshOverlay(id);
        if (boxes.Count == 0 || !Allowed())
        {
            return;
        }

        var color = Markup == AnnotKinds.Highlight ? MarkupColor : MarkupColor | 0xFF000000;
        var spec = new AnnotSpec { Subtype = Markup, Color = color, Quads = boxes };
        var area = await Host.Run(doc =>
        {
            var slot = doc.SlotById(id)!;
            PdfAnnotations.Add(doc, slot, spec);
            return boxes.Select(slot.ToDisplay.Apply).Aggregate((a, b) => a.Union(b));
        });
        _annotations.Remove(id);
        Changed(id, area.Inflate(3));
    }

    public override bool OnKey(KeyEventArgs e)
    {
        if (Forms.Key(e))
        {
            return true;
        }

        if (_comments && _selectedAnnot is { } annot && e.Key is Key.Delete or Key.Back && Allowed())
        {
            var page = _selectedAnnotPage;
            Select(null, -1);
            _ = Delete(page, annot);
            return true;
        }

        if (e.Key == Key.Escape && !Selection.IsEmpty)
        {
            Selection.Clear();
            return true;
        }

        return false;
    }

    public override bool OnText(string text) => Forms.Char(text);

    public override async Task<string?> CopyAsync()
    {
        if (Forms.Focused)
        {
            return await Forms.SelectedText();
        }

        if (!Host.CanCopy)
        {
            Status?.Invoke(L.Get("Pdf_CopyNotAllowed"));
            return null;
        }

        return await Selection.TextAsync();
    }

    public override bool Paste(string text)
    {
        if (!Forms.Focused)
        {
            return false;
        }

        Forms.Replace(text);
        return true;
    }

    public override bool SelectAll()
    {
        if (Forms.Focused)
        {
            return false;
        }

        _ = Selection.SelectPage(View.Host.Pages[View.CurrentPage].Id);
        return true;
    }

    public override void Draw(PageVisual page)
    {
        Selection.Draw(page);
        if (Markup != 0 && _dragPage == page.Page.Id && Selection.IsEmpty)
        {
            var box = PdfBox.FromPoints(_dragStart, _dragNow);
            if (box.Width > 2 && box.Height > 2)
            {
                page.Overlay.Children.Add(Ink.Box(page, box, Ink.Selection, Ink.Frame, 1, dashed: true));
            }
        }

        if (_comments && _selectedAnnot is { } annot && _selectedAnnotPage == page.Page.Id)
        {
            page.Overlay.Children.Add(Ink.Box(page, annot.Bounds.Inflate(2), null, Ink.Frame, 1.5, dashed: true));
        }
    }

    private void Follow(PdfLink link)
    {
        if (link.Uri is { } uri)
        {
            PdfDialogs.OpenLink(Window.GetWindow(View), uri);
        }
        else if (link.PageIndex >= 0)
        {
            View.GoToPage(link.PageIndex);
        }
    }

    private void Select(AnnotInfo? annot, int pageId)
    {
        var old = _selectedAnnotPage;
        _selectedAnnot = annot;
        _selectedAnnotPage = pageId;
        if (old >= 0)
        {
            View.RefreshOverlay(old);
        }

        if (pageId >= 0)
        {
            View.RefreshOverlay(pageId);
            Status?.Invoke(annot is { Contents.Length: > 0 } ? annot.Contents : L.Get("Pdf_CommentSelected"));
        }
    }

    private AnnotInfo? AnnotAt(int pageId, PdfPoint p)
    {
        if (!_annotations.TryGetValue(pageId, out var list))
        {
            _annotations[pageId] = [];
            _ = LoadAnnotations(pageId);
            return null;
        }

        return list.Where(a => a.Bounds.Contains(p, 2)).OrderBy(a => a.Bounds.Width * a.Bounds.Height).FirstOrDefault();
    }

    private async Task LoadAnnotations(int pageId)
    {
        try
        {
            _annotations[pageId] = await Host.Run(doc => doc.SlotById(pageId) is { } slot ? PdfAnnotations.List(doc, slot) : []);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void ForgetAnnotations(int pageId) => _annotations.Remove(pageId);

    private async Task Delete(int pageId, AnnotInfo annot)
    {
        await Host.Run(doc =>
        {
            if (doc.SlotById(pageId) is { } slot)
            {
                PdfAnnotations.Delete(doc, slot, annot.Name);
            }
        });
        _annotations.Remove(pageId);
        Changed(pageId, annot.Bounds.Inflate(4));
    }

    private async void EditNote(PageVisual page, AnnotInfo annot)
    {
        var text = PdfDialogs.EditNote(Window.GetWindow(View), annot.Contents, readOnly: !Host.CanAnnotate);
        if (text is null || text == annot.Contents || !Allowed())
        {
            return;
        }

        var id = page.Page.Id;
        await Host.Run(doc =>
        {
            if (doc.SlotById(id) is { } slot)
            {
                PdfAnnotations.SetContents(doc, slot, annot.Name, text);
            }
        });
        _annotations.Remove(id);
        Changed(id, annot.Bounds);
    }
}

/// <summary>Drag to scroll.</summary>
internal sealed class HandTool : PdfTool
{
    private Point? _last;

    public override Cursor Cursor => Cursors.Hand;

    public override void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e) => _last = e.GetPosition(View);

    public override void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
        if (_last is { } last && e.LeftButton == MouseButtonState.Pressed)
        {
            var now = e.GetPosition(View);
            View.ScrollBy(last.X - now.X, last.Y - now.Y);
            _last = now;
        }
    }

    public override void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e) => _last = null;
}

/// <summary>Click to drop a sticky note, type its text.</summary>
internal sealed class NoteTool : PdfTool
{
    public uint Color { get; set; } = 0xFFFFD400;

    public override Cursor Cursor => Cursors.Cross;

    public override async void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        if (!Allowed())
        {
            return;
        }

        var text = PdfDialogs.EditNote(Window.GetWindow(View), "", readOnly: false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var id = page.Page.Id;
        var icon = new PdfBox(p.X - 2, p.Y - 2, p.X + 18, p.Y + 18);
        var color = Color;
        await Host.Run(doc =>
        {
            var slot = doc.SlotById(id)!;
            PdfAnnotations.Add(doc, slot, new AnnotSpec { Subtype = AnnotKinds.Text, Rect = slot.ToPage.Apply(icon), Contents = text, Color = color });
        });
        Changed(id, icon.Inflate(4));
    }
}

public enum ShapeKind
{
    Pen,
    Rectangle,
    Ellipse,
    Line,
    Arrow,
}

/// <summary>Freehand pen and shapes, drawn as comments.</summary>
internal sealed class ShapeTool(ShapeKind kind) : PdfTool
{
    private readonly List<PdfPoint> _points = [];
    private int _page = -1;

    public uint Color { get; set; } = 0xFFE81123;

    public double Width { get; set; } = 2;

    public override Cursor Cursor => Cursors.Pen;

    public override void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        _points.Clear();
        _points.Add(p);
        _page = page.Page.Id;
    }

    public override void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
        if (_page != page.Page.Id || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (kind == ShapeKind.Pen)
        {
            var last = _points[^1];
            if (Math.Abs(last.X - p.X) + Math.Abs(last.Y - p.Y) < 0.6)
            {
                return;
            }

            _points.Add(p);
        }
        else if (_points.Count == 1)
        {
            _points.Add(p);
        }
        else
        {
            _points[1] = p;
        }

        View.RefreshOverlay(_page);
    }

    public override async void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        var id = _page;
        _page = -1;
        if (id != page.Page.Id || _points.Count < 2 || !Allowed())
        {
            _points.Clear();
            View.RefreshOverlay(page.Page.Id);
            return;
        }

        var points = _points.ToList();
        _points.Clear();
        var (color, width) = (Color, Width);
        var area = await Host.Run(doc =>
        {
            var slot = doc.SlotById(id)!;
            var toPage = slot.ToPage;
            var a = points[0];
            var b = points[^1];
            var box = PdfBox.FromPoints(a, b);
            AnnotSpec spec;
            switch (kind)
            {
                case ShapeKind.Rectangle or ShapeKind.Ellipse:
                    spec = new AnnotSpec
                    {
                        Subtype = kind == ShapeKind.Rectangle ? AnnotKinds.Square : AnnotKinds.Circle,
                        Rect = toPage.Apply(box.Inflate(width / 2)),
                        Color = color,
                        Width = (float)width,
                    };
                    break;
                case ShapeKind.Line or ShapeKind.Arrow:
                {
                    var strokes = new List<IReadOnlyList<PdfPoint>> { new[] { toPage.Apply(a), toPage.Apply(b) } };
                    if (kind == ShapeKind.Arrow)
                    {
                        var angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
                        var length = Math.Max(8, width * 5);
                        foreach (var side in new[] { -0.45, 0.45 })
                        {
                            var tip = new PdfPoint(b.X - (length * Math.Cos(angle + side)), b.Y - (length * Math.Sin(angle + side)));
                            strokes.Add([toPage.Apply(b), toPage.Apply(tip)]);
                        }
                    }

                    spec = new AnnotSpec { Subtype = AnnotKinds.Ink, Strokes = strokes, Color = color, Width = (float)width };
                    break;
                }

                default:
                    spec = new AnnotSpec { Subtype = AnnotKinds.Ink, Strokes = [points.Select(toPage.Apply).ToArray()], Color = color, Width = (float)width };
                    break;
            }

            PdfAnnotations.Add(doc, slot, spec);
            return points.Aggregate(PdfBox.Empty, (box2, pt) => box2.Union(new PdfBox(pt.X, pt.Y, pt.X, pt.Y)));
        });
        Changed(id, area.Inflate(width + 12));
    }

    public override void Draw(PageVisual page)
    {
        if (_page != page.Page.Id || _points.Count < 2)
        {
            return;
        }

        var stroke = new SolidColorBrush(Ink.ToColor(Color));
        var thickness = Width * page.Scale;
        switch (kind)
        {
            case ShapeKind.Pen:
                var line = new Polyline { Stroke = stroke, StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                foreach (var p in _points)
                {
                    line.Points.Add(page.ToScreen(p));
                }

                page.Overlay.Children.Add(line);
                break;
            case ShapeKind.Rectangle:
                page.Overlay.Children.Add(Ink.Box(page, PdfBox.FromPoints(_points[0], _points[1]), null, stroke, thickness));
                break;
            case ShapeKind.Ellipse:
            {
                var rect = page.ToScreen(PdfBox.FromPoints(_points[0], _points[1]));
                var ellipse = new Ellipse { Width = rect.Width, Height = rect.Height, Stroke = stroke, StrokeThickness = thickness };
                Canvas.SetLeft(ellipse, rect.X);
                Canvas.SetTop(ellipse, rect.Y);
                page.Overlay.Children.Add(ellipse);
                break;
            }

            default:
            {
                var a = page.ToScreen(_points[0]);
                var b = page.ToScreen(_points[1]);
                page.Overlay.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = stroke, StrokeThickness = thickness, StrokeEndLineCap = PenLineCap.Triangle });
                break;
            }
        }
    }
}
