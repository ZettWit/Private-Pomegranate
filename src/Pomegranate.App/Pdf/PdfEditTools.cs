using System.Windows;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

internal sealed record BlockView(PdfBox Bounds, bool Editable, bool Invisible);

internal sealed record ItemView(IntPtr Object, PdfBox Bounds);

/// <summary>What the UI shows of a text editing session (captured on the PDFium thread).</summary>
internal sealed record SessionView(PdfBox Frame, PdfPoint CaretTop, PdfPoint CaretBottom, IReadOnlyList<PdfBox> Selection, TextStyle Style, TextAlign Align, bool HasSelection)
{
    public static SessionView Of(TextEditSession s)
    {
        var (top, bottom) = s.CaretLine;
        return new SessionView(s.Frame, top, bottom, s.SelectionRects, s.CurrentStyle, s.State.Align, s.HasSelection);
    }
}

/// <summary>Selected page objects (pictures, signatures, shapes): move by dragging, resize by the corners, Delete.</summary>
internal sealed class ObjectSelection(PdfView view, Func<bool> mayChange)
{
    private int _mode;
    private int _handle;
    private PdfPoint _start;
    private PdfPoint _now;

    public int PageId { get; private set; } = -1;

    public IReadOnlyList<ItemView> Items { get; private set; } = [];

    public bool Any => Items.Count > 0;

    public bool Dragging => _mode != 0;

    private PdfBox Bounds => Items.Aggregate(PdfBox.Empty, (box, item) => box.Union(item.Bounds));

    private PdfHost Host => view.Host;

    public void Set(int pageId, IReadOnlyList<ItemView> items)
    {
        var old = PageId;
        PageId = pageId;
        Items = items;
        _mode = 0;
        if (old >= 0 && old != pageId)
        {
            view.RefreshOverlay(old);
        }

        view.RefreshOverlay(pageId);
    }

    public void Clear()
    {
        if (PageId >= 0)
        {
            var old = PageId;
            PageId = -1;
            Items = [];
            view.RefreshOverlay(old);
        }
    }

    /// <summary>Which corner handle is under a point (0 top-left, 1 top-right, 2 bottom-left, 3 bottom-right), or -1.</summary>
    public int HandleAt(int pageId, PdfPoint p, double scale)
    {
        if (pageId != PageId || !Any)
        {
            return -1;
        }

        var b = Bounds;
        var reach = 7 / scale;
        PdfPoint[] corners = [new(b.MinX, b.MinY), new(b.MaxX, b.MinY), new(b.MinX, b.MaxY), new(b.MaxX, b.MaxY)];
        for (var i = 0; i < 4; i++)
        {
            if (Math.Abs(corners[i].X - p.X) <= reach && Math.Abs(corners[i].Y - p.Y) <= reach)
            {
                return i;
            }
        }

        return -1;
    }

    public bool Contains(int pageId, PdfPoint p) => pageId == PageId && Bounds.Contains(p, 1);

    public void BeginMove(PdfPoint p)
    {
        _mode = 1;
        _start = _now = p;
    }

    public void BeginResize(int handle, PdfPoint p)
    {
        _mode = 2;
        _handle = handle;
        _start = _now = p;
    }

    public void Drag(PdfPoint p)
    {
        if (_mode != 0)
        {
            _now = p;
            view.RefreshOverlay(PageId);
        }
    }

    private Affine Preview()
    {
        if (_mode == 1)
        {
            return Affine.Translate(_now.X - _start.X, _now.Y - _start.Y);
        }

        if (_mode == 2)
        {
            var b = Bounds;
            PdfPoint[] corners = [new(b.MinX, b.MinY), new(b.MaxX, b.MinY), new(b.MinX, b.MaxY), new(b.MaxX, b.MaxY)];
            var anchor = corners[3 - _handle];
            var sx = Math.Abs(_now.X - anchor.X) / Math.Max(1, b.Width);
            var sy = Math.Abs(_now.Y - anchor.Y) / Math.Max(1, b.Height);
            var s = Math.Max(Math.Max(sx, sy), 6 / Math.Max(1, Math.Min(b.Width, b.Height)));
            return Affine.ScaleAbout(s, s, anchor);
        }

        return Affine.Identity;
    }

    public async Task End()
    {
        var mode = _mode;
        _mode = 0;
        var transform = Preview();
        if (mode == 0 || transform == Affine.Identity || (mode == 1 && Math.Abs(_now.X - _start.X) + Math.Abs(_now.Y - _start.Y) < 0.5))
        {
            view.RefreshOverlay(PageId);
            return;
        }

        if (!mayChange())
        {
            view.RefreshOverlay(PageId);
            return;
        }

        await Apply(transform);
    }

    public Task Nudge(double dx, double dy) => mayChange() ? Apply(Affine.Translate(dx, dy)) : Task.CompletedTask;

    private async Task Apply(Affine transform)
    {
        var pageId = PageId;
        var before = Bounds;
        var objects = Items.Select(i => i.Object).ToArray();
        try
        {
            var moved = await Host.Run(doc =>
            {
                if (doc.SlotById(pageId) is not { } slot)
                {
                    return [];
                }

                var live = objects.Where(o => doc.Contains(slot, o)).ToArray();
                PdfObjects.Transform(doc, slot, live, transform);
                return live.Select(o => new ItemView(o, PdfObjects.Bounds(slot, o))).ToArray();
            });
            Items = moved;
            view.RenderRegion(pageId, before.Union(Bounds).Inflate(3));
            view.RefreshOverlay(pageId);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task Delete()
    {
        if (!Any || !mayChange())
        {
            return;
        }

        var pageId = PageId;
        var area = Bounds;
        var objects = Items.Select(i => i.Object).ToArray();
        Clear();
        await Host.Run(doc =>
        {
            if (doc.SlotById(pageId) is { } slot)
            {
                PdfObjects.Delete(doc, slot, objects.Where(o => doc.Contains(slot, o)).ToArray());
            }
        });
        view.RenderRegion(pageId, area.Inflate(3));
    }

    public void Draw(PageVisual page)
    {
        if (page.Page.Id != PageId || !Any)
        {
            return;
        }

        var bounds = Bounds;
        page.Overlay.Children.Add(Ink.Box(page, bounds.Inflate(1), null, Ink.Frame, 1.5));
        foreach (var handle in Ink.Handles(page, bounds.Inflate(1)))
        {
            page.Overlay.Children.Add(handle);
        }

        if (_mode != 0)
        {
            page.Overlay.Children.Add(Ink.Box(page, Preview().Apply(bounds), null, Ink.Frame, 1.5, dashed: true));
        }
    }

    public Cursor? CursorAt(int pageId, PdfPoint p, double scale) => HandleAt(pageId, p, scale) switch
    {
        0 or 3 => Cursors.SizeNWSE,
        1 or 2 => Cursors.SizeNESW,
        _ => Contains(pageId, p) ? Cursors.SizeAll : null,
    };
}

/// <summary>
/// Editing the page itself, like a word processor: click text to type into it (it re-wraps as a paragraph),
/// click a picture or shape to move, resize or delete it, or click empty space to add a text box.
/// </summary>
internal sealed class EditTool : PdfTool
{
    private readonly bool _addText;
    private readonly bool _placedOnly;
    private readonly Dictionary<int, (IReadOnlyList<BlockView> Blocks, IReadOnlyList<ItemView> Items)> _models = [];
    private readonly DispatcherTimer _blink;
    private TextEditSession? _session;
    private IReadOnlyList<FontRef> _pageFonts = [];
    private int _sessionPage = -1;
    private SessionView? _state;
    private PdfBox? _hover;
    private int _hoverPage = -1;
    private bool _selecting;
    private PdfPoint? _frameDragStart;
    private PdfPoint _frameDragNow;
    private bool _caretOn = true;
    private ObjectSelection _objects = null!;

    public EditTool(bool addText, bool placedOnly = false)
    {
        _addText = addText;
        _placedOnly = placedOnly;
        _blink = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _blink.Tick += (_, _) =>
        {
            _caretOn = !_caretOn;
            if (_sessionPage >= 0 && _state is { HasSelection: false })
            {
                View.RefreshOverlay(_sessionPage);
            }
        };
    }

    /// <summary>The text box being edited changed (null when editing stops). For the font controls.</summary>
    public event Action<SessionView?>? SessionChanged;

    /// <summary>A short message for the status bar.</summary>
    public Action<string>? Notify { get; set; }

    public bool Editing => _session is not null;

    public SessionView? State => _state;

    public bool AddsText => _addText;

    public override Cursor Cursor => _addText ? Cursors.IBeam : Cursors.Arrow;

    public override bool UsesForms => _placedOnly;

    public override bool HasFieldFocus => _forms?.Focused == true;

    /// <summary>The PDF's own fonts on the page being edited, for the font list.</summary>
    public IReadOnlyList<FontRef> PageFonts => _pageFonts;

    public bool HasObjectSelection => _objects.Any;

    private FormRouter? _forms;

    protected override void OnActivated()
    {
        _objects = new ObjectSelection(View, Allowed);
        _forms = _placedOnly ? new FormRouter(View) : null;
        Host.PagesChanged += () => _models.Clear();
    }

    public override void Deactivate()
    {
        _ = EndSession();
        _objects.Clear();
        _forms?.KillFocus();
        _blink.Stop();
        SetHover(null, -1);
    }

    /// <summary>Selects objects just placed (a signature, a mark) so they can be moved straight away.</summary>
    public void SelectPlaced(int pageId, IReadOnlyList<ItemView> items)
    {
        _ = EndSession();
        _objects.Set(pageId, items);
    }

    public void Forget(int pageId) => _models.Remove(pageId);

    // ---- Mouse --------------------------------------------------------------------------------------------

    public override Cursor? CursorAt(PageVisual page, PdfPoint p)
    {
        var id = page.Page.Id;
        if (_objects.CursorAt(id, p, page.Scale) is { } cursor)
        {
            return cursor;
        }

        if (_session is not null && _sessionPage == id && _state is { } state)
        {
            if (state.Frame.Inflate(2).Contains(p))
            {
                return Cursors.IBeam;
            }

            if (state.Frame.Inflate(9 / page.Scale).Contains(p))
            {
                return Cursors.SizeAll;
            }
        }

        if (_forms is not null && _forms.IsField(id, p))
        {
            return View.FormCursor ?? Cursors.Arrow;
        }

        var model = Model(id);
        if (model is null)
        {
            return null;
        }

        if (model.Value.Items.Any(i => i.Bounds.Contains(p, 1)))
        {
            return Cursors.SizeAll;
        }

        if (model.Value.Blocks.Any(b => b.Bounds.Contains(p, 1)))
        {
            return Cursors.IBeam;
        }

        return _addText ? Cursors.IBeam : Cursors.Arrow;
    }

    public override async void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        var id = page.Page.Id;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        // In the box being edited: place the caret, select words or the paragraph.
        if (_session is not null && _sessionPage == id && _state is { } state)
        {
            if (state.Frame.Inflate(2).Contains(p))
            {
                _selecting = true;
                if (e.ClickCount == 2)
                {
                    Op(s => s.SelectWord(p));
                }
                else if (e.ClickCount >= 3)
                {
                    Op(s => s.SelectParagraph(p));
                }
                else
                {
                    Op(s => s.Click(p, shift));
                }

                return;
            }

            if (state.Frame.Inflate(9 / page.Scale).Contains(p))
            {
                _frameDragStart = _frameDragNow = p;
                return;
            }
        }

        // Form fields stay usable while signing.
        if (_forms is not null && _forms.IsField(id, p))
        {
            await EndSession();
            _objects.Clear();
            if (Allowed())
            {
                _forms.Mouse(id, p, e.ClickCount >= 2 ? 3 : 0);
            }

            return;
        }

        _forms?.KillFocus();

        // Selected objects: resize from a corner or move.
        var handle = _objects.HandleAt(id, p, page.Scale);
        if (handle >= 0)
        {
            _objects.BeginResize(handle, p);
            return;
        }

        if (_objects.Contains(id, p))
        {
            _objects.BeginMove(p);
            return;
        }

        await EndSession();
        _objects.Clear();
        var model = Model(id) ?? await LoadModel(id);
        var item = model.Items.Where(i => i.Bounds.Contains(p, 1)).OrderBy(i => i.Bounds.Width * i.Bounds.Height).FirstOrDefault();
        var block = model.Blocks.Where(b => b.Bounds.Contains(p, 1)).OrderBy(b => b.Bounds.Width * b.Bounds.Height).FirstOrDefault();
        if (item is not null && (block is null || item.Bounds.Width * item.Bounds.Height < block.Bounds.Width * block.Bounds.Height))
        {
            _objects.Set(id, [item]);
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _objects.BeginMove(p);
            }

            return;
        }

        if (block is not null && !_placedOnly)
        {
            if (!block.Editable)
            {
                Notify?.Invoke(L.Get("Pdf_TextNotEditable"));
                return;
            }

            if (block.Invisible && !PdfDialogs.Confirm(Window.GetWindow(View), L.Get("Pdf_ScanEditTitle"), L.Get("Pdf_ScanEditText"), L.Get("Pdf_ScanEditOk")))
            {
                return;
            }

            await StartSession(id, p, isNew: false);
            return;
        }

        if (_addText)
        {
            await StartSession(id, p, isNew: true);
        }
    }

    public override void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
        var id = page.Page.Id;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _selecting = false;
            if (_forms is not null && _forms.IsField(id, p))
            {
                _forms.Mouse(id, p, 2);
            }

            UpdateHover(id, p);
            return;
        }

        if (_objects.Dragging)
        {
            _objects.Drag(p);
        }
        else if (_frameDragStart is not null)
        {
            _frameDragNow = p;
            View.RefreshOverlay(id);
        }
        else if (_selecting && _session is not null && _sessionPage == id)
        {
            Op(s => s.Click(p, extend: true));
        }
    }

    public override async void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        _selecting = false;
        if (_forms is not null && _forms.Focused)
        {
            _forms.Mouse(page.Page.Id, p, 1);
        }

        if (_objects.Dragging)
        {
            await _objects.End();
            Forget(page.Page.Id);
            return;
        }

        if (_frameDragStart is { } start)
        {
            _frameDragStart = null;
            var (dx, dy) = (p.X - start.X, p.Y - start.Y);
            if (Math.Abs(dx) + Math.Abs(dy) > 0.5)
            {
                Op(s => s.MoveBy(dx, dy), change: true);
            }
            else
            {
                View.RefreshOverlay(page.Page.Id);
            }
        }
    }

    private void UpdateHover(int pageId, PdfPoint p)
    {
        var model = Model(pageId);
        if (model is null)
        {
            return;
        }

        PdfBox? hover = null;
        if (!(_session is not null && _sessionPage == pageId && _state is not null && _state.Frame.Inflate(2).Contains(p)))
        {
            hover = model.Value.Items.Where(i => i.Bounds.Contains(p, 1)).Select(i => (PdfBox?)i.Bounds).FirstOrDefault()
                ?? model.Value.Blocks.Where(b => b.Bounds.Contains(p, 1) && !_placedOnly).Select(b => (PdfBox?)b.Bounds).FirstOrDefault();
        }

        SetHover(hover, hover is null ? -1 : pageId);
    }

    private void SetHover(PdfBox? hover, int pageId)
    {
        if (hover == _hover && pageId == _hoverPage)
        {
            return;
        }

        var old = _hoverPage;
        _hover = hover;
        _hoverPage = pageId;
        if (old >= 0)
        {
            View.RefreshOverlay(old);
        }

        if (pageId >= 0 && pageId != old)
        {
            View.RefreshOverlay(pageId);
        }
    }

    // ---- Page models (what can be clicked) -----------------------------------------------------------------

    private (IReadOnlyList<BlockView> Blocks, IReadOnlyList<ItemView> Items)? Model(int pageId)
    {
        if (_models.TryGetValue(pageId, out var model))
        {
            return model;
        }

        _ = LoadModel(pageId);
        return null;
    }

    private async Task<(IReadOnlyList<BlockView> Blocks, IReadOnlyList<ItemView> Items)> LoadModel(int pageId)
    {
        var placedOnly = _placedOnly;
        var placed = Host.Placed.ToArray();
        try
        {
            var model = await Host.Run(doc =>
            {
                if (doc.SlotById(pageId) is not { } slot)
                {
                    return ((IReadOnlyList<BlockView>)[], (IReadOnlyList<ItemView>)[]);
                }

                if (placedOnly)
                {
                    var mine = placed.Where(o => doc.Contains(slot, o)).Select(o => new ItemView(o, PdfObjects.Bounds(slot, o))).ToArray();
                    return ([], mine);
                }

                var m = doc.Model(slot);
                return (
                    m.Blocks.Select(b => new BlockView(b.Bounds, b.Editable, b.Invisible)).ToArray(),
                    (IReadOnlyList<ItemView>)m.Items.Select(i => new ItemView(i.Object, i.Bounds)).ToArray());
            });
            _models[pageId] = model;
            return model;
        }
        catch (ObjectDisposedException)
        {
            return ([], []);
        }
    }

    // ---- Text sessions --------------------------------------------------------------------------------------

    private async Task StartSession(int pageId, PdfPoint p, bool isNew)
    {
        if (!Allowed())
        {
            return;
        }

        try
        {
            var (session, state, fonts) = await Host.Run(doc =>
            {
                if (doc.SlotById(pageId) is not { } slot)
                {
                    return (null, null, (IReadOnlyList<FontRef>)[]);
                }

                TextEditSession? s;
                if (isNew)
                {
                    s = TextEditSession.StartNew(doc, slot, p, TextEditSession.DefaultStyle(doc, 11));
                }
                else
                {
                    var model = doc.Model(slot);
                    var block = model.BlockAt(p);
                    if (block is null)
                    {
                        return (null, null, []);
                    }

                    s = block.Invisible ? PdfOcr.EditScannedBlock(doc, slot, block) : TextEditSession.Start(doc, slot, block, p);
                }

                return (s, SessionView.Of(s), doc.Model(slot).Fonts);
            });
            if (session is null)
            {
                return;
            }

            _session = session;
            _sessionPage = pageId;
            _state = state;
            _pageFonts = fonts;
            _objects.Clear();
            SetHover(null, -1);
            _caretOn = true;
            _blink.Start();
            Forget(pageId);
            View.RenderRegion(pageId, state!.Frame.Inflate(4));
            View.RefreshOverlay(pageId);
            SessionChanged?.Invoke(state);
        }
        catch (PdfEditorException ex)
        {
            Notify?.Invoke(ex.Message);
        }
    }

    /// <summary>Stops editing the current text box.</summary>
    public async Task EndSession()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        var page = _sessionPage;
        _session = null;
        _state = null;
        _sessionPage = -1;
        _blink.Stop();
        SessionChanged?.Invoke(null);
        Forget(page);
        View.RefreshOverlay(page);
        try
        {
            await Host.Run(_ => session.EndTyping());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Runs a session operation on the PDFium thread and redraws what changed.</summary>
    private async void Op(Func<TextEditSession, PdfBox> op, bool change = false)
    {
        var session = _session;
        if (session is null || (change && !Allowed()))
        {
            return;
        }

        var page = _sessionPage;
        try
        {
            var (box, state) = await Host.Run(_ => (op(session), SessionView.Of(session)));
            if (!box.IsEmpty)
            {
                View.RenderRegion(page, box);
            }

            if (session != _session)
            {
                return;
            }

            _state = state;
            _caretOn = true;
            _blink.Stop();
            _blink.Start();
            View.RefreshOverlay(page);
            SessionChanged?.Invoke(state);
        }
        catch (PdfEditorException ex)
        {
            Notify?.Invoke(ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Op(Action<TextEditSession> op) => Op(s =>
    {
        op(s);
        return PdfBox.Empty;
    });

    // ---- Formatting (from the toolbar) -------------------------------------------------------------------

    public void SetFontFamily(string family) => Op(s => s.ApplyStyle(st =>
    {
        var doc = Host.Doc;
        var own = _pageFonts.FirstOrDefault(f => !f.IsSystem && f.Bold == st.Font.Bold && f.Italic == st.Font.Italic && string.Equals(f.Family, family, StringComparison.OrdinalIgnoreCase));
        return st with { Font = own ?? doc.Fonts.Family(family, st.Font.Bold, st.Font.Italic) ?? st.Font };
    }), change: true);

    public void SetSize(double points) => Op(s => s.ApplyStyle(st => st with { Size = (float)(points / Math.Max(0.01, st.ScaleY)) }), change: true);

    public void ToggleBold() => Op(s =>
    {
        var bold = !s.CurrentStyle.Font.Bold;
        return s.ApplyStyle(st => st with { Font = Host.Doc.Fonts.Variant(st.Font, bold, st.Font.Italic, _pageFonts) });
    }, change: true);

    public void ToggleItalic() => Op(s =>
    {
        var italic = !s.CurrentStyle.Font.Italic;
        return s.ApplyStyle(st => st with { Font = Host.Doc.Fonts.Variant(st.Font, st.Font.Bold, italic, _pageFonts) });
    }, change: true);

    public void SetColor(uint argb) => Op(s => s.ApplyStyle(st => st with { Fill = argb | 0xFF000000 }), change: true);

    public void SetAlign(TextAlign align) => Op(s => s.SetAlign(align), change: true);

    // ---- Keyboard ----------------------------------------------------------------------------------------------

    public override bool OnKey(KeyEventArgs e)
    {
        if (_forms is not null && _forms.Key(e))
        {
            return true;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (_session is null)
        {
            if (!_objects.Any)
            {
                return false;
            }

            var step = shift ? 10 : 1;
            switch (e.Key)
            {
                case Key.Delete or Key.Back:
                    _ = DeleteObjects();
                    return true;
                case Key.Left:
                    _ = _objects.Nudge(-step, 0);
                    return true;
                case Key.Right:
                    _ = _objects.Nudge(step, 0);
                    return true;
                case Key.Up:
                    _ = _objects.Nudge(0, -step);
                    return true;
                case Key.Down:
                    _ = _objects.Nudge(0, step);
                    return true;
                case Key.Escape:
                    _objects.Clear();
                    return true;
            }

            return false;
        }

        switch (e.Key)
        {
            case Key.Left:
                Op(s => s.MoveCaret(ctrl ? CaretMove.WordLeft : CaretMove.Left, shift));
                return true;
            case Key.Right:
                Op(s => s.MoveCaret(ctrl ? CaretMove.WordRight : CaretMove.Right, shift));
                return true;
            case Key.Up:
                Op(s => s.MoveCaret(CaretMove.Up, shift));
                return true;
            case Key.Down:
                Op(s => s.MoveCaret(CaretMove.Down, shift));
                return true;
            case Key.Home:
                Op(s => s.MoveCaret(ctrl ? CaretMove.BlockStart : CaretMove.LineStart, shift));
                return true;
            case Key.End:
                Op(s => s.MoveCaret(ctrl ? CaretMove.BlockEnd : CaretMove.LineEnd, shift));
                return true;
            case Key.Back:
                Op(s => s.Backspace(ctrl), change: true);
                return true;
            case Key.Delete:
                Op(s => s.Delete(ctrl), change: true);
                return true;
            case Key.Enter:
                Op(s => s.Insert("\n"), change: true);
                return true;
            case Key.Tab:
                Op(s => s.Insert("\t"), change: true);
                return true;
            case Key.Escape:
                _ = EndSession();
                return true;
            case Key.B when ctrl:
                ToggleBold();
                return true;
            case Key.I when ctrl:
                ToggleItalic();
                return true;
            case Key.L when ctrl:
                SetAlign(TextAlign.Left);
                return true;
            case Key.E when ctrl:
                SetAlign(TextAlign.Center);
                return true;
            case Key.R when ctrl:
                SetAlign(TextAlign.Right);
                return true;
            case Key.J when ctrl:
                SetAlign(TextAlign.Justify);
                return true;
        }

        return false;
    }

    public override bool OnText(string text)
    {
        if (_forms is not null && _forms.Char(text))
        {
            return true;
        }

        if (_session is null)
        {
            return false;
        }

        var typed = new string(text.Where(c => !char.IsControl(c)).ToArray());
        if (typed.Length > 0)
        {
            Op(s => s.Insert(typed), change: true);
        }

        return true;
    }

    public override async Task<string?> CopyAsync()
    {
        if (_session is { } session)
        {
            if (!Host.CanCopy)
            {
                return null;
            }

            return await Host.Run(_ => session.SelectedText);
        }

        return null;
    }

    public override bool Cut()
    {
        if (_session is not { } session || _state is not { HasSelection: true })
        {
            return false;
        }

        _ = CutAsync(session);
        return true;
    }

    private async Task CutAsync(TextEditSession session)
    {
        var text = await Host.Run(_ => session.SelectedText);
        if (text.Length > 0)
        {
            Clipboard.SetText(text);
            Op(s => s.Insert(""), change: true);
        }
    }

    public override bool Paste(string text)
    {
        if (_forms is not null && _forms.Focused)
        {
            _forms.Replace(text);
            return true;
        }

        if (_session is null)
        {
            return false;
        }

        Op(s => s.Insert(text), change: true);
        return true;
    }

    public override bool SelectAll()
    {
        if (_session is null)
        {
            return false;
        }

        Op(s => s.SelectAll());
        return true;
    }

    private async Task DeleteObjects()
    {
        var page = _objects.PageId;
        await _objects.Delete();
        Forget(page);
    }

    // ---- Undo and redo --------------------------------------------------------------------------------------

    /// <summary>Undo or redo; text changes pick up editing where the text changed.</summary>
    public async Task<int> UndoRedo(bool redo)
    {
        var session = _session;
        if (session is not null)
        {
            await Host.Run(_ => session.EndTyping());
        }

        var (pageId, resumed, state, fonts) = await Host.Run(doc =>
        {
            var command = redo ? doc.History.Redo() : doc.History.Undo();
            if (command is null)
            {
                return (-1, null, null, (IReadOnlyList<FontRef>)[]);
            }

            var next = TextEditSession.ResumeAfter(doc, command, undone: !redo);
            var slot = doc.SlotById(command.PageId);
            return (command.PageId, next, next is null ? null : SessionView.Of(next), slot is null ? [] : doc.Model(slot).Fonts);
        });

        var oldPage = _sessionPage;
        _session = resumed;
        _state = state;
        _sessionPage = resumed is null ? -1 : pageId;
        _pageFonts = fonts;
        _objects.Clear();
        if (resumed is null)
        {
            _blink.Stop();
        }
        else
        {
            _blink.Start();
        }

        SessionChanged?.Invoke(state);
        _models.Clear();
        if (oldPage >= 0)
        {
            View.RefreshOverlay(oldPage);
        }

        return pageId;
    }

    // ---- Drawing --------------------------------------------------------------------------------------------

    public override void Draw(PageVisual page)
    {
        var id = page.Page.Id;
        if (_hover is { } hover && _hoverPage == id)
        {
            page.Overlay.Children.Add(Ink.Box(page, hover.Inflate(1.5), null, Ink.Hover, 1, dashed: true));
        }

        if (_session is not null && _sessionPage == id && _state is { } state)
        {
            var frame = state.Frame.Inflate(2);
            if (_frameDragStart is { } start)
            {
                frame = frame.Offset(_frameDragNow.X - start.X, _frameDragNow.Y - start.Y);
            }

            page.Overlay.Children.Add(Ink.Box(page, frame, null, Ink.Frame, 1));
            foreach (var rect in state.Selection)
            {
                page.Overlay.Children.Add(Ink.Box(page, rect, Ink.Selection));
            }

            if (!state.HasSelection && _caretOn)
            {
                var top = page.ToScreen(state.CaretTop);
                var bottom = page.ToScreen(state.CaretBottom);
                page.Overlay.Children.Add(new Line { X1 = top.X, Y1 = top.Y, X2 = bottom.X, Y2 = bottom.Y, Stroke = Ink.Caret, StrokeThickness = Math.Max(1, page.Scale * 0.6), IsHitTestVisible = false });
            }
        }

        _objects.Draw(page);
    }
}

/// <summary>What a click places on the page in Fill &amp; Sign (and pictures in Edit).</summary>
internal abstract record Placement
{
    public sealed record Mark(MarkKind Kind) : Placement;

    public sealed record Date : Placement;

    public sealed record Picture(byte[] Bgra, int Width, int Height, byte[]? Jpeg) : Placement;

    public sealed record Sign(Signature Signature) : Placement;
}

/// <summary>Click (or drag a box) to place a check mark, date, signature or picture.</summary>
internal sealed class PlaceTool(Placement what, Action<int, IReadOnlyList<ItemView>> placed) : PdfTool
{
    private PdfPoint? _start;
    private PdfPoint _now;
    private int _page = -1;

    public uint Color { get; set; } = 0xFF000000;

    public override Cursor Cursor => Cursors.Cross;

    public override void OnDown(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        _start = _now = p;
        _page = page.Page.Id;
    }

    public override void OnMove(PageVisual page, PdfPoint p, MouseEventArgs e)
    {
        if (_start is not null && e.LeftButton == MouseButtonState.Pressed && page.Page.Id == _page)
        {
            _now = p;
            View.RefreshOverlay(_page);
        }
    }

    public override async void OnUp(PageVisual page, PdfPoint p, MouseButtonEventArgs e)
    {
        if (_start is not { } start || page.Page.Id != _page)
        {
            return;
        }

        _start = null;
        var id = _page;
        var drag = PdfBox.FromPoints(start, p);
        if (!Allowed())
        {
            View.RefreshOverlay(id);
            return;
        }

        var color = Color;
        try
        {
            var items = await Host.Run(doc =>
            {
                var slot = doc.SlotById(id)!;
                var objects = new List<IntPtr>();
                switch (what)
                {
                    case Placement.Mark mark:
                        objects.Add(PdfObjects.InsertMark(doc, slot, mark.Kind, start, 10, color));
                        break;
                    case Placement.Date:
                    {
                        var font = doc.Fonts.Default();
                        var (ascent, _) = doc.Fonts.Metrics(font);
                        var text = DateTime.Now.ToString("d", System.Globalization.CultureInfo.CurrentCulture);
                        objects.Add(PdfObjects.InsertText(doc, slot, text, font, 11, new PdfPoint(start.X, start.Y + (ascent * 11)), color));
                        break;
                    }

                    case Placement.Picture picture:
                    {
                        var rect = Fit(drag, picture.Width, picture.Height, slot.Width * 0.5, start);
                        objects.Add(picture.Jpeg is { } jpeg
                            ? PdfObjects.InsertJpeg(doc, slot, jpeg, rect)
                            : PdfObjects.InsertImage(doc, slot, picture.Bgra, picture.Width, picture.Height, rect));
                        break;
                    }

                    case Placement.Sign sign:
                    {
                        var rect = Fit(drag, sign.Signature.Aspect * 100, 100, 150, start);
                        objects.Add(SignatureStore.Place(doc, slot, sign.Signature, rect, color));
                        break;
                    }
                }

                return objects.Select(o => new ItemView(o, PdfObjects.Bounds(slot, o))).ToArray();
            });

            foreach (var item in items)
            {
                Host.Placed.Add(item.Object);
            }

            var area = items.Aggregate(PdfBox.Empty, (box, item) => box.Union(item.Bounds));
            View.RenderRegion(id, area.Inflate(3));
            placed(id, items);
        }
        catch (PdfEditorException ex)
        {
            PdfDialogs.Error(Window.GetWindow(View), ex.Message);
        }
    }

    /// <summary>The dragged box, or a default-sized one at the click, keeping the picture's shape.</summary>
    private static PdfBox Fit(PdfBox drag, double width, double height, double defaultWidth, PdfPoint at)
    {
        var aspect = height <= 0 ? 1 : width / height;
        if (drag.Width > 6 || drag.Height > 6)
        {
            var w = Math.Max(drag.Width, drag.Height * aspect);
            return new PdfBox(drag.MinX, drag.MinY, drag.MinX + w, drag.MinY + (w / aspect));
        }

        var dw = Math.Min(defaultWidth, width);
        return new PdfBox(at.X, at.Y, at.X + dw, at.Y + (dw / aspect));
    }

    public override void Draw(PageVisual page)
    {
        if (_start is { } start && page.Page.Id == _page)
        {
            var box = PdfBox.FromPoints(start, _now);
            if (box.Width > 3 || box.Height > 3)
            {
                page.Overlay.Children.Add(Ink.Box(page, box, null, Ink.Frame, 1, dashed: true));
            }
        }
    }
}
