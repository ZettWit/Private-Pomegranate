using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

internal enum ZoomMode
{
    Custom,
    FitWidth,
    FitPage,
}

/// <summary>
/// One page on screen: the rendered page (refreshed piece by piece as it changes), a sharper tile for the
/// visible part at high zoom, and an overlay for selections, carets and previews.
/// </summary>
internal sealed class PageVisual : Canvas
{
    private const double MaxBasePixels = 4_500_000;

    private readonly PdfView _view;
    private readonly Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Image _detail = new() { Stretch = Stretch.Fill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly object _gate = new();
    private WriteableBitmap? _bitmap;
    private double _bitmapScale;
    private int _version;
    private PdfBox _dirty = PdfBox.Empty;
    private bool _regionQueued;
    private bool _fullQueued;
    private int _detailVersion;

    public PageVisual(PdfView view, PageInfo page)
    {
        _view = view;
        Page = page;
        Background = Brushes.White;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Children.Add(_image);
        Children.Add(_detail);
        Children.Add(Overlay);
        Cursor = Cursors.IBeam;
    }

    public PageInfo Page { get; private set; }

    /// <summary>Screen units (DIPs) per point.</summary>
    public double Scale { get; private set; }

    public Canvas Overlay { get; } = new() { IsHitTestVisible = false };

    public PdfPoint ToPoint(Point p) => new(p.X / Scale, p.Y / Scale);

    public Point ToScreen(PdfPoint p) => new(p.X * Scale, p.Y * Scale);

    public Rect ToScreen(PdfBox box) => new(box.MinX * Scale, box.MinY * Scale, Math.Max(0, box.Width * Scale), Math.Max(0, box.Height * Scale));

    public void Update(PageInfo page, double scale)
    {
        var sizeChanged = page.Width != Page.Width || page.Height != Page.Height;
        Page = page;
        if (Math.Abs(scale - Scale) < 1e-9 && !sizeChanged)
        {
            return;
        }

        Scale = scale;
        Width = page.Width * scale;
        Height = page.Height * scale;
        _image.Width = Width;
        _image.Height = Height;
        Overlay.Width = Width;
        Overlay.Height = Height;
        _detail.Visibility = Visibility.Collapsed;
        if (sizeChanged)
        {
            _bitmap = null;
            _image.Source = null;
        }
    }

    /// <summary>Renders the whole page if what's shown is missing, blurry or stale.</summary>
    public void EnsureRendered(bool force = false)
    {
        var wanted = BaseScale();
        if (!force && _bitmap is not null && Math.Abs(wanted - _bitmapScale) < 0.01)
        {
            return;
        }

        if (_fullQueued && !force)
        {
            return;
        }

        _fullQueued = true;
        var version = ++_version;
        var host = _view.Host;
        var id = Page.Id;
        var dark = _view.DarkPages;
        var w = Math.Max(1, (int)Math.Round(Page.Width * wanted));
        var h = Math.Max(1, (int)Math.Round(Page.Height * wanted));
        _ = Run();

        async Task Run()
        {
            try
            {
                var pixels = await host.Run(doc => doc.SlotById(id) is { } slot ? doc.Render(slot, wanted, 0, 0, w, h) : null, background: true);
                if (pixels is null || version != _version)
                {
                    return;
                }

                if (dark)
                {
                    Invert(pixels);
                }

                var bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
                _bitmap = bitmap;
                _bitmapScale = wanted;
                _image.Source = bitmap;
                UpdateDetail();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (PdfEditorException)
            {
            }
            finally
            {
                if (version == _version)
                {
                    _fullQueued = false;
                }
            }
        }
    }

    /// <summary>Redraws part of the page (display space) after it changed.</summary>
    public void RenderRegion(PdfBox box)
    {
        if (_bitmap is null)
        {
            EnsureRendered(force: true);
            return;
        }

        lock (_gate)
        {
            _dirty = _dirty.IsEmpty ? box : _dirty.Union(box);
        }

        if (_regionQueued)
        {
            return;
        }

        _regionQueued = true;
        var bitmap = _bitmap;
        var scale = _bitmapScale;
        var host = _view.Host;
        var id = Page.Id;
        var dark = _view.DarkPages;
        var fullW = bitmap.PixelWidth;
        var fullH = bitmap.PixelHeight;
        _ = Run();

        async Task Run()
        {
            try
            {
                var result = await host.Run(doc =>
                {
                    PdfBox region;
                    lock (_gate)
                    {
                        region = _dirty;
                        _dirty = PdfBox.Empty;
                    }

                    var x0 = Math.Clamp((int)Math.Floor(region.MinX * scale) - 1, 0, fullW);
                    var y0 = Math.Clamp((int)Math.Floor(region.MinY * scale) - 1, 0, fullH);
                    var x1 = Math.Clamp((int)Math.Ceiling(region.MaxX * scale) + 1, 0, fullW);
                    var y1 = Math.Clamp((int)Math.Ceiling(region.MaxY * scale) + 1, 0, fullH);
                    if (x1 <= x0 || y1 <= y0 || doc.SlotById(id) is not { } slot)
                    {
                        return (Pixels: (byte[]?)null, X: 0, Y: 0, W: 0, H: 0);
                    }

                    return (doc.Render(slot, scale, x0, y0, x1 - x0, y1 - y0), x0, y0, x1 - x0, y1 - y0);
                });

                _regionQueued = false;
                if (result.Pixels is null || bitmap != _bitmap)
                {
                    return;
                }

                if (dark)
                {
                    Invert(result.Pixels);
                }

                bitmap.WritePixels(new Int32Rect(result.X, result.Y, result.W, result.H), result.Pixels, result.W * 4, 0);
                bool more;
                lock (_gate)
                {
                    more = !_dirty.IsEmpty;
                }

                if (more)
                {
                    RenderRegion(PdfBox.Empty);
                }

                UpdateDetail();
            }
            catch (ObjectDisposedException)
            {
                _regionQueued = false;
            }
            catch (PdfEditorException)
            {
                _regionQueued = false;
            }
        }
    }

    /// <summary>At high zoom the base image is capped; this draws the visible part at full sharpness.</summary>
    public void UpdateDetail()
    {
        var wanted = WantedScale();
        if (_bitmap is null || wanted <= _bitmapScale * 1.05)
        {
            _detail.Visibility = Visibility.Collapsed;
            return;
        }

        var visible = _view.VisibleRect(this);
        if (visible.IsEmpty || visible.Width < 1 || visible.Height < 1)
        {
            _detail.Visibility = Visibility.Collapsed;
            return;
        }

        var version = ++_detailVersion;
        var host = _view.Host;
        var id = Page.Id;
        var dark = _view.DarkPages;
        var pixelsPerDip = wanted / Scale;
        var x = (int)Math.Floor(visible.X * pixelsPerDip);
        var y = (int)Math.Floor(visible.Y * pixelsPerDip);
        var w = Math.Max(1, (int)Math.Ceiling(visible.Width * pixelsPerDip));
        var h = Math.Max(1, (int)Math.Ceiling(visible.Height * pixelsPerDip));
        _ = Run();

        async Task Run()
        {
            try
            {
                var pixels = await host.Run(doc => doc.SlotById(id) is { } slot ? doc.Render(slot, wanted, x, y, w, h) : null);
                if (pixels is null || version != _detailVersion)
                {
                    return;
                }

                if (dark)
                {
                    Invert(pixels);
                }

                var tile = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
                tile.Freeze();
                _detail.Source = tile;
                _detail.Width = w / pixelsPerDip;
                _detail.Height = h / pixelsPerDip;
                SetLeft(_detail, x / pixelsPerDip);
                SetTop(_detail, y / pixelsPerDip);
                _detail.Visibility = Visibility.Visible;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (PdfEditorException)
            {
            }
        }
    }

    /// <summary>Drops the image so the next render starts clean (dark pages toggled, page turned).</summary>
    public void Reset()
    {
        _version++;
        _detailVersion++;
        _fullQueued = false;
        _bitmap = null;
        _image.Source = null;
        _detail.Visibility = Visibility.Collapsed;
    }

    private double WantedScale() => Scale * _view.PixelsPerDip;

    private double BaseScale()
    {
        var wanted = WantedScale();
        var cap = Math.Sqrt(MaxBasePixels / Math.Max(1, Page.Width * Page.Height));
        return Math.Max(0.05, Math.Min(wanted, cap));
    }

    private static void Invert(byte[] pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // Invert lightness but keep hue roughly: swap luminance, not each channel blindly.
            var b = pixels[i];
            var g = pixels[i + 1];
            var r = pixels[i + 2];
            var luma = (r * 77 + g * 150 + b * 29) >> 8;
            var shift = 255 - (2 * luma);
            pixels[i] = (byte)Math.Clamp(b + shift, 0, 255);
            pixels[i + 1] = (byte)Math.Clamp(g + shift, 0, 255);
            pixels[i + 2] = (byte)Math.Clamp(r + shift, 0, 255);
        }
    }
}

/// <summary>
/// The scrolling document: pages one under another, only the visible ones built and rendered. Mouse and
/// keyboard go to the current tool.
/// </summary>
internal sealed class PdfView : Grid
{
    private const double Gap = 14;
    private const double Margin = 20;

    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Focusable = false,
        PanningMode = PanningMode.Both,
    };

    private readonly Canvas _sheet = new() { Background = Brushes.Transparent, Focusable = true, FocusVisualStyle = null };
    private readonly Dictionary<int, PageVisual> _visuals = [];
    private readonly List<(PageInfo Page, Rect Rect)> _layout = [];
    private readonly DispatcherTimer _settle;
    private double _zoom = 1;
    private int _currentPage;
    private bool _pendingFit = true;

    public PdfView(PdfHost host)
    {
        Host = host;
        _scroll.Content = _sheet;
        Children.Add(_scroll);
        _settle = new DispatcherTimer(TimeSpan.FromMilliseconds(140), DispatcherPriority.Background, (_, _) => Settle(), Dispatcher) { IsEnabled = false };

        _scroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0 && Mode != ZoomMode.Custom)
            {
                ApplyMode();
                return;
            }

            Realize();
            UpdateCurrentPage();
            _settle.Stop();
            _settle.Start();
        };
        _sheet.MouseDown += (_, _) => _sheet.Focus();
        PreviewMouseWheel += OnWheel;
        _sheet.KeyDown += (_, e) =>
        {
            if (Tool?.OnKey(e) == true)
            {
                e.Handled = true;
            }
        };
        _sheet.TextInput += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Text) && Tool?.OnText(e.Text) == true)
            {
                e.Handled = true;
            }
        };

        host.PagesChanged += () =>
        {
            Relayout();
            foreach (var visual in _visuals.Values)
            {
                visual.EnsureRendered(force: true);
            }

            PagesChanged?.Invoke();
        };
        host.Invalidated += (id, box) =>
        {
            if (_visuals.TryGetValue(id, out var visual))
            {
                visual.RenderRegion(box.Inflate(1));
            }
        };
        host.CursorRequested += cursor => FormCursor = cursor switch
        {
            1 or 2 => Cursors.Hand,
            3 => Cursors.IBeam,
            _ => null,
        };
        Loaded += (_, _) =>
        {
            Relayout();
            _sheet.Focus();
        };
        SizeChanged += (_, _) => Relayout();
    }

    public PdfHost Host { get; }

    public PdfTool? Tool { get; private set; }

    public ZoomMode Mode { get; private set; } = ZoomMode.FitWidth;

    public double Zoom => _zoom;

    public bool DarkPages { get; private set; }

    public double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    /// <summary>What PDFium asked the pointer to look like over a form field.</summary>
    public Cursor? FormCursor { get; private set; }

    public int CurrentPage => _currentPage;

    public IEnumerable<PageVisual> Visuals => _visuals.Values;

    public event Action? ZoomChanged;

    public event Action? CurrentPageChanged;

    public event Action? PagesChanged;

    public void SetTool(PdfTool tool)
    {
        Tool?.Deactivate();
        Tool = tool;
        tool.Activate(this);
        foreach (var visual in _visuals.Values)
        {
            visual.Cursor = tool.Cursor;
        }

        RefreshOverlays();
    }

    public void FocusDocument() => _sheet.Focus();

    // ---- Zoom and layout --------------------------------------------------------------------------------

    public void SetZoom(double zoom, Point? anchor = null)
    {
        zoom = Math.Clamp(zoom, 0.1, 8);
        Mode = ZoomMode.Custom;
        ApplyZoom(zoom, anchor);
    }

    public void SetMode(ZoomMode mode)
    {
        Mode = mode;
        ApplyMode();
    }

    public void ZoomBy(double factor, Point? anchor = null) => SetZoom(Steps(_zoom, factor), anchor);

    private static double Steps(double zoom, double factor)
    {
        double[] steps = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8];
        return factor > 1
            ? steps.FirstOrDefault(s => s > zoom + 0.001, 8)
            : steps.LastOrDefault(s => s < zoom - 0.001, 0.1);
    }

    private void ApplyMode()
    {
        var viewport = new Size(Math.Max(100, _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : ActualWidth - 18), Math.Max(100, _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : ActualHeight));
        if (Host.Pages.Count == 0)
        {
            return;
        }

        var page = Host.Pages[Math.Clamp(_currentPage, 0, Host.Pages.Count - 1)];
        var maxWidth = Host.Pages.Max(p => p.Width);
        var zoom = Mode switch
        {
            ZoomMode.FitWidth => (viewport.Width - (2 * Margin)) / (maxWidth * 4 / 3),
            ZoomMode.FitPage => Math.Min((viewport.Width - (2 * Margin)) / (page.Width * 4 / 3), (viewport.Height - (2 * Gap)) / (page.Height * 4 / 3)),
            _ => _zoom,
        };
        ApplyZoom(Math.Clamp(zoom, 0.1, 8), null);
    }

    private void ApplyZoom(double zoom, Point? anchor)
    {
        // Keep the point under the mouse (or the top-centre of the view) where it is.
        var viewAnchor = anchor ?? new Point(_scroll.ViewportWidth / 2, 0);
        var docX = (_scroll.HorizontalOffset + viewAnchor.X) / Math.Max(_sheet.Width, 1);
        var anchorPage = PageAtY(_scroll.VerticalOffset + viewAnchor.Y);
        var withinPage = anchorPage >= 0 ? (_scroll.VerticalOffset + viewAnchor.Y - _layout[anchorPage].Rect.Top) / _zoom : 0;

        _zoom = zoom;
        Relayout();
        if (anchorPage >= 0 && anchorPage < _layout.Count)
        {
            _scroll.ScrollToVerticalOffset(_layout[anchorPage].Rect.Top + (withinPage * _zoom) - viewAnchor.Y);
        }

        _scroll.ScrollToHorizontalOffset((docX * _sheet.Width) - viewAnchor.X);
        ZoomChanged?.Invoke();
    }

    /// <summary>Recomputes page positions (after zoom, resize, page changes) and rebuilds what's visible.</summary>
    public void Relayout()
    {
        if (_pendingFit && ActualWidth > 0)
        {
            _pendingFit = false;
            if (Mode != ZoomMode.Custom)
            {
                ApplyMode();
                return;
            }
        }

        var dipsPerPoint = _zoom * 4 / 3;
        var viewportWidth = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : ActualWidth;
        var maxWidth = Host.Pages.Count > 0 ? Host.Pages.Max(p => p.Width * dipsPerPoint) : 0;
        var sheetWidth = Math.Max(viewportWidth, maxWidth + (2 * Margin));
        _layout.Clear();
        var y = Gap;
        foreach (var page in Host.Pages)
        {
            var w = page.Width * dipsPerPoint;
            var h = page.Height * dipsPerPoint;
            _layout.Add((page, new Rect((sheetWidth - w) / 2, y, w, h)));
            y += h + Gap;
        }

        _sheet.Width = sheetWidth;
        _sheet.Height = y;

        foreach (var (id, visual) in _visuals.ToArray())
        {
            if (Host.IndexOf(id) < 0)
            {
                _sheet.Children.Remove(visual);
                _visuals.Remove(id);
            }
        }

        Realize();
    }

    /// <summary>Builds visuals for pages in or near the viewport and drops the rest.</summary>
    private void Realize()
    {
        var top = _scroll.VerticalOffset - 400;
        var bottom = _scroll.VerticalOffset + Math.Max(_scroll.ViewportHeight, ActualHeight) + 400;
        var keep = new HashSet<int>();
        var dipsPerPoint = _zoom * 4 / 3;
        foreach (var (page, rect) in _layout)
        {
            if (rect.Bottom < top || rect.Top > bottom)
            {
                continue;
            }

            keep.Add(page.Id);
            if (!_visuals.TryGetValue(page.Id, out var visual))
            {
                visual = new PageVisual(this, page) { Cursor = Tool?.Cursor ?? Cursors.Arrow };
                Hook(visual);
                _visuals[page.Id] = visual;
                _sheet.Children.Add(visual);
            }

            visual.Update(page, dipsPerPoint);
            Canvas.SetLeft(visual, rect.Left);
            Canvas.SetTop(visual, rect.Top);
            visual.EnsureRendered();
            DrawOverlay(visual);
        }

        foreach (var (id, visual) in _visuals.ToArray())
        {
            if (!keep.Contains(id))
            {
                _sheet.Children.Remove(visual);
                _visuals.Remove(id);
            }
        }
    }

    private void Settle()
    {
        _settle.Stop();
        foreach (var visual in _visuals.Values)
        {
            visual.EnsureRendered();
            visual.UpdateDetail();
        }
    }

    /// <summary>The part of a page inside the viewport, in the page's own screen units.</summary>
    public Rect VisibleRect(PageVisual visual)
    {
        var index = Host.IndexOf(visual.Page.Id);
        if (index < 0 || index >= _layout.Count)
        {
            return Rect.Empty;
        }

        var page = _layout[index].Rect;
        var viewport = new Rect(_scroll.HorizontalOffset, _scroll.VerticalOffset, _scroll.ViewportWidth, _scroll.ViewportHeight);
        var visible = Rect.Intersect(page, viewport);
        if (visible.IsEmpty)
        {
            return Rect.Empty;
        }

        visible.Offset(-page.Left, -page.Top);
        return visible;
    }

    public void ToggleDarkPages()
    {
        DarkPages = !DarkPages;
        foreach (var visual in _visuals.Values)
        {
            visual.Reset();
            visual.EnsureRendered(force: true);
        }
    }

    /// <summary>Re-renders everything (after undo of many things, or page geometry changes).</summary>
    public void RenderAll()
    {
        foreach (var visual in _visuals.Values)
        {
            visual.EnsureRendered(force: true);
        }
    }

    public void RenderRegion(int pageId, PdfBox box)
    {
        if (!box.IsEmpty && _visuals.TryGetValue(pageId, out var visual))
        {
            visual.RenderRegion(box);
        }
    }

    // ---- Navigation ---------------------------------------------------------------------------------------

    public void GoToPage(int index, double? yPoints = null)
    {
        if (index < 0 || index >= _layout.Count)
        {
            return;
        }

        var rect = _layout[index].Rect;
        var offset = yPoints is { } y ? rect.Top + (y * _zoom * 4 / 3) - 60 : rect.Top - Gap;
        _scroll.ScrollToVerticalOffset(offset);
        _currentPage = index;
        CurrentPageChanged?.Invoke();
    }

    /// <summary>Scrolls so a display-space box on a page is in view.</summary>
    public void Reveal(int pageId, PdfBox box)
    {
        var index = Host.IndexOf(pageId);
        if (index < 0)
        {
            return;
        }

        var rect = _layout[index].Rect;
        var dipsPerPoint = _zoom * 4 / 3;
        var target = new Rect(rect.Left + (box.MinX * dipsPerPoint), rect.Top + (box.MinY * dipsPerPoint), box.Width * dipsPerPoint, box.Height * dipsPerPoint);
        if (target.Top < _scroll.VerticalOffset + 20 || target.Bottom > _scroll.VerticalOffset + _scroll.ViewportHeight - 20)
        {
            _scroll.ScrollToVerticalOffset(target.Top - (_scroll.ViewportHeight / 3));
        }

        if (target.Left < _scroll.HorizontalOffset || target.Right > _scroll.HorizontalOffset + _scroll.ViewportWidth)
        {
            _scroll.ScrollToHorizontalOffset(target.Left - 40);
        }
    }

    public void ScrollBy(double dx, double dy)
    {
        _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset + dx);
        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + dy);
    }

    public void PageUpDown(int direction) => ScrollBy(0, direction * _scroll.ViewportHeight * 0.9);

    public void HomeEnd(bool end) => _scroll.ScrollToVerticalOffset(end ? _sheet.Height : 0);

    private int PageAtY(double y)
    {
        for (var i = 0; i < _layout.Count; i++)
        {
            if (y < _layout[i].Rect.Bottom + (Gap / 2))
            {
                return i;
            }
        }

        return _layout.Count - 1;
    }

    private void UpdateCurrentPage()
    {
        var page = PageAtY(_scroll.VerticalOffset + (_scroll.ViewportHeight / 3));
        if (page != _currentPage && page >= 0)
        {
            _currentPage = page;
            CurrentPageChanged?.Invoke();
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            ZoomBy(e.Delta > 0 ? 1.1 : 0.9, e.GetPosition(_scroll));
        }
    }

    // ---- Input and overlays -----------------------------------------------------------------------------

    private void Hook(PageVisual visual)
    {
        visual.MouseLeftButtonDown += (_, e) =>
        {
            _sheet.Focus();
            visual.CaptureMouse();
            Tool?.OnDown(visual, visual.ToPoint(e.GetPosition(visual)), e);
            e.Handled = true;
        };
        visual.MouseMove += (_, e) =>
        {
            Tool?.OnMove(visual, visual.ToPoint(e.GetPosition(visual)), e);
            var cursor = FormCursor is not null && Tool?.UsesForms == true ? FormCursor : Tool?.CursorAt(visual, visual.ToPoint(e.GetPosition(visual)));
            visual.Cursor = cursor ?? Tool?.Cursor ?? Cursors.Arrow;
        };
        visual.MouseLeftButtonUp += (_, e) =>
        {
            visual.ReleaseMouseCapture();
            Tool?.OnUp(visual, visual.ToPoint(e.GetPosition(visual)), e);
            e.Handled = true;
        };
        visual.MouseRightButtonUp += (_, e) =>
        {
            Tool?.OnContext(visual, visual.ToPoint(e.GetPosition(visual)), e);
        };
    }

    /// <summary>Asks the search and the tool to redraw what they show on every visible page.</summary>
    public void RefreshOverlays()
    {
        foreach (var visual in _visuals.Values)
        {
            DrawOverlay(visual);
        }
    }

    public void RefreshOverlay(int pageId)
    {
        if (_visuals.TryGetValue(pageId, out var visual))
        {
            DrawOverlay(visual);
        }
    }

    public Func<PageVisual, IEnumerable<UIElement>>? SearchOverlay { get; set; }

    private void DrawOverlay(PageVisual visual)
    {
        visual.Overlay.Children.Clear();
        if (SearchOverlay is not null)
        {
            foreach (var element in SearchOverlay(visual))
            {
                visual.Overlay.Children.Add(element);
            }
        }

        Tool?.Draw(visual);
    }

    public PageVisual? VisualFor(int pageId) => _visuals.GetValueOrDefault(pageId);
}
