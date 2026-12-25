using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

/// <summary>
/// Page thumbnails: click to go to a page, drag to reorder, right-click to rotate, delete, insert or extract.
/// PDFs dropped from Explorer are inserted where they land.
/// </summary>
internal sealed class PagesPanel : Grid
{
    private const double ThumbWidth = 116;

    private readonly PdfHost _host;
    private readonly PdfView _view;
    private readonly ListBox _list = new()
    {
        SelectionMode = SelectionMode.Extended,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        AllowDrop = true,
        HorizontalContentAlignment = HorizontalAlignment.Center,
    };

    private readonly Canvas _overlay = new() { IsHitTestVisible = false };
    private readonly Rectangle _dropLine = new() { Height = 3, Width = ThumbWidth + 16, Fill = Ink.Frame, Visibility = Visibility.Collapsed };
    private readonly Dictionary<int, (ImageSource Image, double W, double H, bool Dark)> _cache = [];
    private readonly HashSet<int> _queued = [];
    private readonly HashSet<int> _stale = [];
    private readonly DispatcherTimer _refresh;
    private Point? _pressAt;
    private bool _syncing;
    private ScrollViewer? _scroll;

    public PagesPanel(PdfHost host, PdfView view)
    {
        _host = host;
        _view = view;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        Children.Add(_list);
        Children.Add(_overlay);
        _overlay.Children.Add(_dropLine);
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) => RefreshStale(), Dispatcher) { IsEnabled = false };

        _list.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _list.SelectedItems.Count == 1 && _list.SelectedItem is ListBoxItem { Tag: PageInfo page })
            {
                _view.GoToPage(_host.IndexOf(page.Id));
            }
        };
        _list.Loaded += (_, _) =>
        {
            _scroll = FindScroll(_list);
            if (_scroll is not null)
            {
                _scroll.ScrollChanged += (_, _) => RenderVisible();
            }

            RenderVisible();
        };
        _list.PreviewMouseLeftButtonDown += (_, e) => _pressAt = e.GetPosition(_list);
        _list.PreviewMouseMove += OnMouseMove;
        _list.DragOver += OnDragOver;
        _list.DragLeave += (_, _) => _dropLine.Visibility = Visibility.Collapsed;
        _list.Drop += OnDrop;
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete)
            {
                DeleteSelected();
                e.Handled = true;
            }
        };
        _list.ContextMenuOpening += (_, _) => _list.ContextMenu = BuildMenu();

        host.PagesChanged += Rebuild;
        host.Invalidated += (id, _) =>
        {
            _stale.Add(id);
            _refresh.Stop();
            _refresh.Start();
        };
        view.CurrentPageChanged += SyncSelection;
        Rebuild();
    }

    /// <summary>Asked before changing pages (permissions, signed PDFs).</summary>
    public Func<bool>? MayChange { get; set; }

    public event Action<string>? Status;

    /// <summary>Re-renders thumbnails (after dark pages were switched).</summary>
    public void Refresh()
    {
        _cache.Clear();
        Rebuild();
    }

    private void Rebuild()
    {
        var selected = _list.SelectedItems.OfType<ListBoxItem>().Select(i => ((PageInfo)i.Tag).Id).ToHashSet();
        _syncing = true;
        _list.Items.Clear();
        for (var i = 0; i < _host.Pages.Count; i++)
        {
            var page = _host.Pages[i];
            var height = ThumbWidth * page.Height / page.Width;
            var image = new Image { Width = ThumbWidth, Height = height, Stretch = Stretch.Fill };
            if (_cache.TryGetValue(page.Id, out var cached) && Math.Abs(cached.W - page.Width) < 0.5 && Math.Abs(cached.H - page.Height) < 0.5 && cached.Dark == _view.DarkPages)
            {
                image.Source = cached.Image;
            }

            var frame = new Border
            {
                Child = image,
                Background = Brushes.White,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var stack = new StackPanel { Margin = new Thickness(4, 6, 4, 2) };
            stack.Children.Add(frame);
            stack.Children.Add(new TextBlock { Text = (i + 1).ToString(System.Globalization.CultureInfo.CurrentCulture), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), Opacity = 0.8 });
            var item = new ListBoxItem { Content = stack, Tag = page };
            System.Windows.Automation.AutomationProperties.SetName(item, L.Format("Pdf_PageNumber", i + 1));
            _list.Items.Add(item);
            if (selected.Contains(page.Id))
            {
                item.IsSelected = true;
            }
        }

        _syncing = false;
        Dispatcher.BeginInvoke(RenderVisible, DispatcherPriority.Background);
    }

    private void SyncSelection()
    {
        var index = _view.CurrentPage;
        if (index < 0 || index >= _list.Items.Count || _list.SelectedItems.Count > 1)
        {
            return;
        }

        _syncing = true;
        _list.SelectedIndex = index;
        _list.ScrollIntoView(_list.Items[index]);
        _syncing = false;
    }

    private void RenderVisible()
    {
        if (_scroll is null)
        {
            return;
        }

        foreach (ListBoxItem item in _list.Items)
        {
            if (item.Tag is not PageInfo page || _queued.Contains(page.Id) || !item.IsLoaded)
            {
                continue;
            }

            var image = (Image)((Border)((StackPanel)item.Content).Children[0]).Child;
            if (image.Source is not null && !_stale.Contains(page.Id))
            {
                continue;
            }

            var top = item.TranslatePoint(new Point(0, 0), _scroll).Y;
            if (top > _scroll.ViewportHeight + 300 || top + item.ActualHeight < -300)
            {
                continue;
            }

            _ = Render(page, image);
        }
    }

    private void RefreshStale()
    {
        _refresh.Stop();
        foreach (var id in _stale.ToArray())
        {
            _cache.Remove(id);
        }

        RenderVisible();
    }

    private async Task Render(PageInfo page, Image image)
    {
        _queued.Add(page.Id);
        _stale.Remove(page.Id);
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var scale = ThumbWidth * dpi / page.Width;
            var w = Math.Max(1, (int)Math.Round(page.Width * scale));
            var h = Math.Max(1, (int)Math.Round(page.Height * scale));
            var dark = _view.DarkPages;
            var pixels = await _host.Run(doc => doc.SlotById(page.Id) is { } slot ? doc.Render(slot, scale, 0, 0, w, h) : null, background: true);
            if (pixels is null)
            {
                return;
            }

            if (dark)
            {
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = (byte)(255 - pixels[i]);
                    pixels[i + 1] = (byte)(255 - pixels[i + 1]);
                    pixels[i + 2] = (byte)(255 - pixels[i + 2]);
                }
            }

            var bitmap = BitmapSource.Create(w, h, 96 * dpi, 96 * dpi, PixelFormats.Bgr32, null, pixels, w * 4);
            bitmap.Freeze();
            _cache[page.Id] = (bitmap, page.Width, page.Height, dark);
            image.Source = bitmap;
        }
        catch (ObjectDisposedException)
        {
        }
        catch (PdfEditorException)
        {
        }
        finally
        {
            _queued.Remove(page.Id);
        }
    }

    // ---- Page operations ------------------------------------------------------------------------------

    private List<int> SelectedIds() => _list.SelectedItems.OfType<ListBoxItem>().Select(i => ((PageInfo)i.Tag).Id).OrderBy(_host.IndexOf).ToList();

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        var ids = SelectedIds();
        var any = ids.Count > 0;
        menu.Items.Add(Item(L.Get("Pdf_RotateLeft"), "", any, () => Run(doc => PdfPages.Rotate(doc, Slots(doc, ids), -1))));
        menu.Items.Add(Item(L.Get("Pdf_RotateRight"), "", any, () => Run(doc => PdfPages.Rotate(doc, Slots(doc, ids), 1))));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.Get("Pdf_InsertBlank"), "", true, InsertBlank));
        menu.Items.Add(Item(L.Get("Pdf_InsertFile"), "", true, () => _ = InsertFile(null, InsertionIndex())));
        menu.Items.Add(Item(L.Get("Pdf_ExtractPages"), "", any, () => _ = Extract(ids)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.Get("Pdf_DeletePages"), "", any && ids.Count < _host.Pages.Count, DeleteSelected));
        return menu;
    }

    private static MenuItem Item(string label, string glyph, bool enabled, Action click)
    {
        var item = new MenuItem
        {
            Header = label,
            IsEnabled = enabled,
            Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") },
        };
        item.Click += (_, _) => click();
        return item;
    }

    private static List<PageSlot> Slots(PdfDoc doc, IEnumerable<int> ids) => ids.Select(doc.SlotById).OfType<PageSlot>().ToList();

    private int InsertionIndex()
    {
        var ids = SelectedIds();
        return ids.Count > 0 ? _host.IndexOf(ids[^1]) + 1 : _host.Pages.Count;
    }

    private bool Allowed()
    {
        if (!_host.CanAssemble)
        {
            Status?.Invoke(L.Get("Pdf_PagesLocked"));
            return false;
        }

        return MayChange?.Invoke() ?? true;
    }

    private async void Run(Action<PdfDoc> work)
    {
        if (!Allowed())
        {
            return;
        }

        try
        {
            await _host.Run(work);
        }
        catch (PdfEditorException ex)
        {
            Status?.Invoke(ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DeleteSelected()
    {
        var ids = SelectedIds();
        if (ids.Count == 0)
        {
            return;
        }

        if (ids.Count >= _host.Pages.Count)
        {
            Status?.Invoke(L.Get("Pdf_LastPage"));
            return;
        }

        Run(doc => PdfPages.Delete(doc, Slots(doc, ids)));
    }

    private void InsertBlank()
    {
        var at = InsertionIndex();
        var near = _host.Pages.Count == 0 ? new PageInfo(-1, 612, 792) : _host.Pages[Math.Clamp(at - 1, 0, _host.Pages.Count - 1)];
        Run(doc => PdfPages.InsertBlank(doc, at, near.Width, near.Height));
    }

    /// <summary>Inserts every page of another PDF at <paramref name="at"/>.</summary>
    public async Task InsertFile(string? path, int at)
    {
        if (!Allowed())
        {
            return;
        }

        if (path is null)
        {
            var dialog = new OpenFileDialog { Filter = L.Get("Pdf_FileFilter") };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }

            path = dialog.FileName;
        }

        PdfHost? source = null;
        try
        {
            source = await PdfHost.OpenAsync(path, Window.GetWindow(this));
            if (source is null)
            {
                return;
            }

            var sourceDoc = source.Doc;
            var count = await _host.Run(doc => PdfPages.InsertFrom(doc, sourceDoc, at).Count);
            Status?.Invoke(L.Format("Pdf_PagesInserted", count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PdfEditorException)
        {
            PdfDialogs.Error(Window.GetWindow(this), L.Get("Pdf_InsertFailed"));
        }
        finally
        {
            source?.Dispose();
        }
    }

    private async Task Extract(List<int> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        if (!_host.CanCopy && !_host.CanAssemble)
        {
            Status?.Invoke(L.Get("Pdf_PagesLocked"));
            return;
        }

        var name = System.IO.Path.GetFileNameWithoutExtension(_host.Path ?? L.Get("Pdf_Untitled"));
        var dialog = new SaveFileDialog { Filter = L.Get("Pdf_FileFilter"), FileName = L.Format("Pdf_ExtractName", name), DefaultExt = ".pdf" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            var bytes = await _host.Run(doc => doc.Extract(Slots(doc, ids)));
            await File.WriteAllBytesAsync(dialog.FileName, bytes);
            Status?.Invoke(L.Format("Pdf_PagesExtracted", ids.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PdfEditorException)
        {
            PdfDialogs.Error(Window.GetWindow(this), L.Get("Pdf_SaveFailed"));
        }
    }

    // ---- Dragging ----------------------------------------------------------------------------------------

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressAt is not { } start || (e.GetPosition(_list) - start).Length < 8)
        {
            return;
        }

        _pressAt = null;
        var ids = SelectedIds();
        if (ids.Count == 0)
        {
            return;
        }

        DragDrop.DoDragDrop(_list, new DataObject("PomegranatePages", ids.ToArray()), DragDropEffects.Move);
        _dropLine.Visibility = Visibility.Collapsed;
    }

    /// <summary>The index between thumbnails nearest the pointer.</summary>
    private int DropIndex(DragEventArgs e, out double lineY)
    {
        lineY = 0;
        var index = _list.Items.Count;
        for (var i = 0; i < _list.Items.Count; i++)
        {
            var item = (ListBoxItem)_list.Items[i];
            if (!item.IsLoaded)
            {
                continue;
            }

            var top = item.TranslatePoint(new Point(0, 0), this).Y;
            var y = e.GetPosition(this).Y;
            if (y < top + (item.ActualHeight / 2))
            {
                lineY = top;
                return i;
            }

            lineY = top + item.ActualHeight;
        }

        return index;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var pages = e.Data.GetDataPresent("PomegranatePages");
        var files = e.Data.GetDataPresent(DataFormats.FileDrop) && ((string[])e.Data.GetData(DataFormats.FileDrop)).Any(IsPdf);
        if (!pages && !files)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = pages ? DragDropEffects.Move : DragDropEffects.Copy;
        DropIndex(e, out var lineY);
        Canvas.SetTop(_dropLine, lineY - 1.5);
        Canvas.SetLeft(_dropLine, (ActualWidth - _dropLine.Width) / 2);
        _dropLine.Visibility = Visibility.Visible;
        e.Handled = true;

        if (_scroll is not null)
        {
            var y = e.GetPosition(_list).Y;
            if (y < 30)
            {
                _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - 12);
            }
            else if (y > _list.ActualHeight - 30)
            {
                _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + 12);
            }
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        _dropLine.Visibility = Visibility.Collapsed;
        var index = DropIndex(e, out _);
        e.Handled = true;
        if (e.Data.GetData("PomegranatePages") is int[] ids)
        {
            // The destination counts pages without the moved ones.
            var before = ids.Count(id => _host.IndexOf(id) < index);
            var destination = index - before;
            Run(doc => PdfPages.Move(doc, Slots(doc, ids), destination));
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files.Where(IsPdf).Reverse())
            {
                await InsertFile(file, index);
            }
        }
    }

    private static bool IsPdf(string path) => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroll)
            {
                return scroll;
            }

            if (FindScroll(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

/// <summary>The PDF's bookmarks (outline); click one to go there.</summary>
internal sealed class BookmarksPanel : Grid
{
    private readonly TreeView _tree = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly TextBlock _empty = new() { Text = L.Get("Pdf_NoBookmarks"), Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };

    public BookmarksPanel(PdfHost host, PdfView view)
    {
        Children.Add(_tree);
        Children.Add(_empty);
        _tree.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is TreeViewItem { Tag: int page } && page >= 0)
            {
                view.GoToPage(page);
            }
        };
        _ = Load(host);
    }

    private async Task Load(PdfHost host)
    {
        try
        {
            var marks = await host.Run(doc => doc.Bookmarks(), background: true);
            foreach (var mark in marks)
            {
                _tree.Items.Add(Item(mark, 0));
            }

            _empty.Visibility = marks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static TreeViewItem Item(PdfBookmark mark, int depth)
    {
        var item = new TreeViewItem
        {
            Header = new TextBlock { Text = mark.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = mark.Title },
            Tag = mark.PageIndex,
            IsExpanded = depth == 0 && mark.Children.Count <= 12,
        };
        foreach (var child in mark.Children)
        {
            item.Items.Add(Item(child, depth + 1));
        }

        return item;
    }
}
