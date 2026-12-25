using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

internal enum PdfMode
{
    View,
    Edit,
    Comment,
    Fill,
}

/// <summary>One open PDF in the window: toolbars for the four modes, the pages, search, and saving.</summary>
internal sealed class DocumentTab : DockPanel
{
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private static readonly (string Name, uint Argb)[] TextColors =
    [
        ("Pdf_ColorBlack", 0xFF000000), ("Pdf_ColorGray", 0xFF595959), ("Pdf_ColorRed", 0xFFC42B1C), ("Pdf_ColorOrange", 0xFFCA5010),
        ("Pdf_ColorGreen", 0xFF107C10), ("Pdf_ColorBlue", 0xFF0F5BBF), ("Pdf_ColorPurple", 0xFF7A3FB5), ("Pdf_ColorWhite", 0xFFFFFFFF),
    ];

    private static readonly (string Name, uint Argb)[] MarkerColors =
    [
        ("Pdf_ColorYellow", 0xFFFFD400), ("Pdf_ColorGreen", 0xFF7FE07F), ("Pdf_ColorBlue", 0xFF7FC8FF), ("Pdf_ColorPink", 0xFFFF9ED2), ("Pdf_ColorOrange", 0xFFFFB45A),
    ];

    private static readonly (string Name, uint Argb)[] PenColors =
    [
        ("Pdf_ColorRed", 0xFFE81123), ("Pdf_ColorBlue", 0xFF0F5BBF), ("Pdf_ColorBlack", 0xFF000000), ("Pdf_ColorGreen", 0xFF107C10), ("Pdf_ColorOrange", 0xFFCA5010),
    ];

    private readonly PdfWindow _window;
    private readonly Grid _center = new();
    private readonly StackPanel _modes = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _tools = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly StackPanel _right = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _formatBar = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 6), Visibility = Visibility.Collapsed };
    private readonly StackPanel _infoBars = new();
    private readonly Border _searchBar = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(12, 6, 12, 6) };
    private readonly TextBox _searchBox = new() { Width = 260, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _searchCount = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0), MinWidth = 90 };
    private readonly CheckBox _matchCase = new() { Content = L.Get("Pdf_MatchCase"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _wholeWord = new() { Content = L.Get("Pdf_WholeWord"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85 };
    private readonly TextBox _pageBox = new() { Width = 48, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _pageCount = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0) };
    private readonly Button _zoomButton = new() { MinWidth = 70, Focusable = false };
    private readonly Button _undo;
    private readonly Button _redo;
    private readonly Button _save;
    private readonly Grid _side = new() { Width = 172 };
    private readonly ColumnDefinition _sideColumn = new() { Width = new GridLength(172) };
    private readonly DispatcherTimer _statusTimer;
    private readonly List<ToggleButton> _modeButtons = [];
    private readonly List<ToggleButton> _toolButtons = [];
    private readonly List<(int PageId, IReadOnlyList<PdfBox> Rects)> _hits = [];

    private ComboBox? _fontBox;
    private ComboBox? _sizeBox;
    private ToggleButton? _boldButton;
    private ToggleButton? _italicButton;
    private readonly List<(ToggleButton Button, TextAlign Align)> _alignButtons = [];
    private bool _updatingFormat;
    private PdfMode _mode = PdfMode.View;
    private uint _markerColor = 0xFFFFD400;
    private uint _penColor = 0xFFE81123;
    private uint _inkColor = 0xFF000000;
    private int _currentHit = -1;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _ocrCts;
    private string _lastQuery = "";
    private bool _closed;

    public DocumentTab(PdfHost host, PdfWindow window)
    {
        Host = host;
        _window = window;
        View = new PdfView(host);
        LastChildFill = true;

        _undo = Icon("", L.Get("Pdf_Undo") + " (Ctrl+Z)", () => _ = UndoRedo(false));
        _redo = Icon("", L.Get("Pdf_Redo") + " (Ctrl+Y)", () => _ = UndoRedo(true));
        _save = Icon("", L.Get("Pdf_Save") + " (Ctrl+S)", () => _ = Save(false));
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(7), DispatcherPriority.Background, (_, _) => ClearStatus(), Dispatcher) { IsEnabled = false };

        BuildTop();
        BuildBottom();
        BuildCenter();

        host.StateChanged += UpdateState;
        host.PagesChanged += () =>
        {
            UpdatePageLabel();
            ClearSearchHits();
        };
        host.GoToRequested += index => View.GoToPage(index);
        host.UriRequested += uri => PdfDialogs.OpenLink(Window.GetWindow(this), uri);
        View.CurrentPageChanged += UpdatePageLabel;
        View.ZoomChanged += () => _zoomButton.Content = string.Format(CultureInfo.CurrentCulture, "{0:0}%", View.Zoom * 100);
        View.SearchOverlay = DrawHits;
        PreviewKeyDown += OnPreviewKeyDown;

        SetMode(PdfMode.View);
        UpdateState();
        UpdatePageLabel();
        Loaded += (_, _) => View.FocusDocument();
        _ = CheckScanned();
    }

    public PdfHost Host { get; }

    public PdfView View { get; }

    public PdfMode Mode => _mode;

    /// <summary>The tab's title (file name, with a dot when there are unsaved changes).</summary>
    public string Header => (Host.IsDirty ? "● " : "") + Host.Title;

    public event Action? HeaderChanged;

    // ---- Layout -----------------------------------------------------------------------------------------

    private void BuildTop()
    {
        foreach (var (mode, glyph, key) in new[]
        {
            (PdfMode.View, "", "Pdf_ModeView"),
            (PdfMode.Edit, "", "Pdf_ModeEdit"),
            (PdfMode.Comment, "", "Pdf_ModeComment"),
            (PdfMode.Fill, "", "Pdf_ModeFill"),
        })
        {
            var button = new ToggleButton { Content = IconLabel(glyph, L.Get(key)), Margin = new Thickness(0, 0, 2, 0), Focusable = false, Tag = mode, Padding = new Thickness(10, 5, 10, 5) };
            System.Windows.Automation.AutomationProperties.SetName(button, L.Get(key));
            button.Click += (_, _) => SetMode(mode);
            _modeButtons.Add(button);
            _modes.Children.Add(button);
        }

        _right.Children.Add(_undo);
        _right.Children.Add(_redo);
        _right.Children.Add(Gap());
        _right.Children.Add(Icon("", L.Get("Pdf_ZoomOut") + " (Ctrl+−)", () => View.ZoomBy(0.9)));
        _zoomButton.Click += (_, _) => ZoomMenu().IsOpen = true;
        _right.Children.Add(_zoomButton);
        _right.Children.Add(Icon("", L.Get("Pdf_ZoomIn") + " (Ctrl++)", () => View.ZoomBy(1.1)));
        _right.Children.Add(Gap());
        _right.Children.Add(Icon("", L.Get("Pdf_ShowPages"), ToggleSide));
        _right.Children.Add(Icon("", L.Get("Pdf_Find") + " (Ctrl+F)", ShowSearch));
        _right.Children.Add(_save);
        var more = Icon("", L.Get("Pdf_More"), () => { });
        more.Click += (_, _) => MoreMenu(more).IsOpen = true;
        _right.Children.Add(more);

        var bar = new Grid { Margin = new Thickness(12, 8, 12, 8) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_tools, 1);
        Grid.SetColumn(_right, 2);
        bar.Children.Add(_modes);
        bar.Children.Add(_tools);
        bar.Children.Add(_right);

        BuildFormatBar();
        BuildSearchBar();

        var top = new StackPanel();
        top.Children.Add(bar);
        top.Children.Add(_formatBar);
        top.Children.Add(_searchBar);
        top.Children.Add(_infoBars);
        SetDock(top, Dock.Top);
        Children.Add(top);
    }

    private void BuildBottom()
    {
        var bar = new DockPanel { Margin = new Thickness(12, 4, 12, 6), LastChildFill = true };
        var pages = new StackPanel { Orientation = Orientation.Horizontal };
        pages.Children.Add(new TextBlock { Text = L.Get("Pdf_Page"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        pages.Children.Add(_pageBox);
        pages.Children.Add(_pageCount);
        _pageBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && int.TryParse(_pageBox.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var n))
            {
                View.GoToPage(Math.Clamp(n, 1, Host.Pages.Count) - 1);
                View.FocusDocument();
                e.Handled = true;
            }
        };
        _pageBox.LostKeyboardFocus += (_, _) => UpdatePageLabel();
        SetDock(pages, Dock.Right);
        bar.Children.Add(pages);
        bar.Children.Add(_status);
        SetDock(bar, Dock.Bottom);
        Children.Add(bar);
    }

    private void BuildCenter()
    {
        var tabs = new TabControl { BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = L.Get("Pdf_Pages"), Content = new PagesPanel(Host, View) { MayChange = () => MayChange(Need.Assemble) } });
        tabs.Items.Add(new TabItem { Header = L.Get("Pdf_Bookmarks"), Content = new BookmarksPanel(Host, View) });
        ((PagesPanel)((TabItem)tabs.Items[0]).Content).Status += SetStatus;
        _side.Children.Add(tabs);

        _center.ColumnDefinitions.Add(_sideColumn);
        _center.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(View, 1);
        _center.Children.Add(_side);
        _center.Children.Add(View);
        View.SetResourceReference(BackgroundProperty, "ControlFillColorSecondaryBrush");
        Children.Add(_center);

        if (Host.Pages.Count <= 1)
        {
            ToggleSide();
        }
    }

    private void ToggleSide()
    {
        var show = _side.Visibility != Visibility.Visible;
        _side.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _sideColumn.Width = show ? new GridLength(172) : new GridLength(0);
    }

    private PagesPanel? PagesPanel => _side.Children.OfType<TabControl>().FirstOrDefault()?.Items.OfType<TabItem>().Select(t => t.Content).OfType<PagesPanel>().FirstOrDefault();

    // ---- Modes and tools --------------------------------------------------------------------------------

    public void SetMode(PdfMode mode)
    {
        _mode = mode;
        foreach (var button in _modeButtons)
        {
            button.IsChecked = (PdfMode)button.Tag == mode;
        }

        _tools.Children.Clear();
        _toolButtons.Clear();
        switch (mode)
        {
            case PdfMode.View:
                AddTool("", L.Get("Pdf_ToolSelect"), () => new SelectTool(), first: true);
                AddTool("", L.Get("Pdf_ToolHand"), () => new HandTool());
                break;

            case PdfMode.Edit:
                AddTool("", L.Get("Pdf_ToolEdit"), () => new EditTool(addText: false), first: true, need: Need.Edit);
                AddTool("", L.Get("Pdf_ToolAddText"), () => new EditTool(addText: true), need: Need.Edit);
                AddAction("", L.Get("Pdf_ToolAddImage"), AddImage, Host.CanEdit);
                if (PdfOcr.Available)
                {
                    AddAction("", L.Get("Pdf_MakeSearchable"), () => _ = MakeSearchable(), Host.CanEdit);
                }

                break;

            case PdfMode.Comment:
                AddTool("", L.Get("Pdf_ToolSelectComments"), () => new SelectTool(comments: true), first: true);
                AddTool("", L.Get("Pdf_ToolHighlight"), () => new SelectTool(true, AnnotKinds.Highlight) { MarkupColor = _markerColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolUnderline"), () => new SelectTool(true, AnnotKinds.Underline) { MarkupColor = _penColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolStrike"), () => new SelectTool(true, AnnotKinds.StrikeOut) { MarkupColor = _penColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolNote"), () => new NoteTool { Color = _markerColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolPen"), () => new ShapeTool(ShapeKind.Pen) { Color = _penColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolRectangle"), () => new ShapeTool(ShapeKind.Rectangle) { Color = _penColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolEllipse"), () => new ShapeTool(ShapeKind.Ellipse) { Color = _penColor }, need: Need.Annotate);
                AddTool("", L.Get("Pdf_ToolArrow"), () => new ShapeTool(ShapeKind.Arrow) { Color = _penColor }, need: Need.Annotate);
                _tools.Children.Add(Gap());
                _tools.Children.Add(ColorButton(L.Get("Pdf_MarkerColor"), MarkerColors, () => _markerColor, c =>
                {
                    _markerColor = c;
                    RefreshTool();
                }));
                _tools.Children.Add(ColorButton(L.Get("Pdf_PenColor"), PenColors, () => _penColor, c =>
                {
                    _penColor = c;
                    RefreshTool();
                }));
                break;

            case PdfMode.Fill:
                AddTool("", L.Get("Pdf_ToolFillText"), () => new EditTool(addText: true, placedOnly: true), first: true, need: Need.Fill);
                AddTool("", L.Get("Pdf_ToolCheck"), () => Placer(new Placement.Mark(MarkKind.Check)), need: Need.Edit);
                AddTool("", L.Get("Pdf_ToolCross"), () => Placer(new Placement.Mark(MarkKind.Cross)), need: Need.Edit);
                AddTool("●", L.Get("Pdf_ToolDot"), () => Placer(new Placement.Mark(MarkKind.Dot)), need: Need.Edit);
                AddTool("", L.Get("Pdf_ToolDate"), () => Placer(new Placement.Date()), need: Need.Edit);
                var sign = new Button { Content = IconLabel("", L.Get("Pdf_ToolSign")), Margin = new Thickness(0, 0, 4, 0), Focusable = false, IsEnabled = Host.CanEdit };
                sign.Click += (_, _) => SignMenu(sign).IsOpen = true;
                _tools.Children.Add(sign);
                _tools.Children.Add(Gap());
                _tools.Children.Add(ColorButton(L.Get("Pdf_InkColor"), TextColors.Take(6).ToArray(), () => _inkColor, c =>
                {
                    _inkColor = c;
                    RefreshTool();
                }));
                break;
        }

        _formatBar.Visibility = Visibility.Collapsed;
        UpdateInfoBars();
        View.FocusDocument();
    }

    private enum Need
    {
        None,
        Edit,
        Annotate,
        Fill,
        Assemble,
    }

    private void AddTool(string glyph, string label, Func<PdfTool> create, bool first = false, Need need = Need.None)
    {
        var allowed = need switch
        {
            Need.Edit => Host.CanEdit,
            Need.Annotate => Host.CanAnnotate,
            Need.Fill => Host.CanEdit || Host.CanFillForms,
            _ => true,
        };
        var button = new ToggleButton
        {
            Content = glyph.Length > 0 ? IconLabel(glyph, label) : new TextBlock { Text = label, TextDecorations = TextDecorations.Strikethrough },
            Margin = new Thickness(0, 0, 4, 0),
            Focusable = false,
            IsEnabled = allowed,
            ToolTip = allowed ? label : L.Get("Pdf_Locked"),
            Tag = (create, need),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => UseTool(button);
        _toolButtons.Add(button);
        _tools.Children.Add(button);
        if (first)
        {
            UseTool(allowed ? button : null);
        }
    }

    private void AddAction(string glyph, string label, Action click, bool enabled)
    {
        var button = new Button { Content = IconLabel(glyph, label), Margin = new Thickness(0, 0, 4, 0), Focusable = false, IsEnabled = enabled };
        button.Click += (_, _) => click();
        _tools.Children.Add(button);
    }

    private void UseTool(ToggleButton? button)
    {
        foreach (var other in _toolButtons)
        {
            other.IsChecked = ReferenceEquals(other, button);
        }

        if (button?.Tag is not (Func<PdfTool> create, Need need))
        {
            SetTool(new SelectTool());
            return;
        }

        var tool = create();
        tool.MayChange = () => MayChange(need);
        SetTool(tool);
    }

    /// <summary>Re-creates the current tool (after a colour change).</summary>
    private void RefreshTool() => UseTool(_toolButtons.FirstOrDefault(b => b.IsChecked == true));

    private void SetTool(PdfTool tool)
    {
        if (View.Tool is EditTool old)
        {
            old.SessionChanged -= UpdateFormat;
        }

        View.SetTool(tool);
        switch (tool)
        {
            case EditTool edit:
                edit.SessionChanged += UpdateFormat;
                edit.Notify = SetStatus;
                if (tool is EditTool { AddsText: true } && _mode == PdfMode.Fill)
                {
                    SetStatus(L.Get("Pdf_FillHint"));
                }

                break;
            case SelectTool select:
                select.Status += SetStatus;
                break;
            case PlaceTool place:
                place.Color = _inkColor;
                SetStatus(L.Get("Pdf_PlaceHint"));
                break;
        }

        UpdateFormat(null);
        View.FocusDocument();
    }

    private PlaceTool Placer(Placement what) => new(what, (pageId, items) =>
    {
        // After placing something, go back to the main tool with it selected so it can be moved or resized.
        var main = _toolButtons.FirstOrDefault();
        UseTool(main);
        if (View.Tool is EditTool edit)
        {
            edit.SelectPlaced(pageId, items);
        }
    })
    { Color = _inkColor };

    /// <summary>Checks the PDF allows a change, and warns once before changing a signed PDF.</summary>
    private bool MayChange(Need need)
    {
        var allowed = need switch
        {
            Need.Edit => Host.CanEdit,
            Need.Annotate => Host.CanAnnotate,
            Need.Fill => Host.CanEdit || Host.CanFillForms,
            Need.Assemble => Host.CanAssemble,
            _ => true,
        };
        if (!allowed)
        {
            SetStatus(L.Get("Pdf_Locked"));
            return false;
        }

        if (Host.IsSigned && !Host.SignedChangeAccepted)
        {
            if (!PdfDialogs.ConfirmSignedChange(Window.GetWindow(this)))
            {
                return false;
            }

            Host.SignedChangeAccepted = true;
        }

        return true;
    }

    private ContextMenu SignMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var signature in SignatureStore.Load())
        {
            var item = new MenuItem { Header = new Image { Source = SignatureStore.Preview(signature), Height = 36, MaxWidth = 220, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left } };
            item.Click += (_, _) => UseSignature(signature);
            var remove = new MenuItem { Header = L.Get("Pdf_SignatureRemove") };
            remove.Click += (_, _) => SignatureStore.Remove(signature.Id);
            item.ContextMenu = new ContextMenu { Items = { remove } };
            menu.Items.Add(item);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        var add = new MenuItem { Header = L.Get("Pdf_SignatureAdd") };
        add.Click += (_, _) =>
        {
            var dialog = new SignatureDialog(Window.GetWindow(this));
            if (dialog.ShowDialog() == true && dialog.Result is { } signature)
            {
                if (dialog.Remember)
                {
                    SignatureStore.Add(signature);
                }

                UseSignature(signature);
            }
        };
        menu.Items.Add(add);
        return menu;
    }

    private void UseSignature(Signature signature)
    {
        try
        {
            signature.Prepare();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException)
        {
            SetStatus(L.Get("Pdf_ImageUnreadable"));
            return;
        }

        foreach (var button in _toolButtons)
        {
            button.IsChecked = false;
        }

        var tool = Placer(new Placement.Sign(signature));
        tool.MayChange = () => MayChange(Need.Edit);
        SetTool(tool);
        SetStatus(L.Get("Pdf_SignHint"));
    }

    private void AddImage()
    {
        var dialog = new OpenFileDialog { Filter = L.Get("Pdf_ImageFilter") };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            byte[]? jpeg = null;
            var ext = System.IO.Path.GetExtension(dialog.FileName).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" && new FileInfo(dialog.FileName).Length < 30_000_000)
            {
                jpeg = File.ReadAllBytes(dialog.FileName);
            }

            var (bgra, width, height) = Pictures.LoadBgra(dialog.FileName, jpeg is null ? 3000 : int.MaxValue);
            foreach (var button in _toolButtons)
            {
                button.IsChecked = false;
            }

            var tool = Placer(new Placement.Picture(bgra, width, height, jpeg));
            tool.MayChange = () => MayChange(Need.Edit);
            SetTool(tool);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or ArgumentException)
        {
            PdfDialogs.Error(Window.GetWindow(this), L.Get("Pdf_ImageUnreadable"));
        }
    }

    // ---- Formatting bar (editing text) --------------------------------------------------------------------

    private void BuildFormatBar()
    {
        _fontBox = new ComboBox { IsEditable = true, Width = 190, Margin = new Thickness(0, 0, 6, 0), IsTextSearchEnabled = true };
        _fontBox.DropDownOpened += (_, _) => FillFonts();
        _fontBox.SelectionChanged += (_, _) =>
        {
            if (!_updatingFormat && _fontBox.SelectedItem is string family && View.Tool is EditTool edit)
            {
                edit.SetFontFamily(family);
                View.FocusDocument();
            }
        };
        _fontBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && View.Tool is EditTool edit && _fontBox.Text.Trim().Length > 0)
            {
                edit.SetFontFamily(_fontBox.Text.Trim());
                View.FocusDocument();
                e.Handled = true;
            }
        };

        _sizeBox = new ComboBox { IsEditable = true, Width = 72, Margin = new Thickness(0, 0, 10, 0) };
        foreach (var size in new[] { 6, 7, 8, 9, 10, 10.5, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 60, 72 })
        {
            _sizeBox.Items.Add(size.ToString(CultureInfo.CurrentCulture));
        }

        _sizeBox.SelectionChanged += (_, _) =>
        {
            if (!_updatingFormat && _sizeBox.SelectedItem is string text)
            {
                ApplySize(text);
            }
        };
        _sizeBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplySize(_sizeBox.Text);
                e.Handled = true;
            }
        };

        _boldButton = FormatToggle("", L.Get("Pdf_Bold") + " (Ctrl+B)", () => (View.Tool as EditTool)?.ToggleBold());
        _italicButton = FormatToggle("", L.Get("Pdf_Italic") + " (Ctrl+I)", () => (View.Tool as EditTool)?.ToggleItalic());
        _formatBar.Children.Add(_fontBox);
        _formatBar.Children.Add(_sizeBox);
        _formatBar.Children.Add(_boldButton);
        _formatBar.Children.Add(_italicButton);
        _formatBar.Children.Add(ColorButton(L.Get("Pdf_TextColor"), TextColors, () => 0xFF000000, c => (View.Tool as EditTool)?.SetColor(c)));
        _formatBar.Children.Add(Gap());
        foreach (var (glyph, key, align) in new[]
        {
            ("", "Pdf_AlignLeft", TextAlign.Left),
            ("", "Pdf_AlignCenter", TextAlign.Center),
            ("", "Pdf_AlignRight", TextAlign.Right),
            ("", "Pdf_AlignJustify", TextAlign.Justify),
        })
        {
            var button = FormatToggle(glyph, L.Get(key), () => (View.Tool as EditTool)?.SetAlign(align));
            _alignButtons.Add((button, align));
            _formatBar.Children.Add(button);
        }
    }

    private void FillFonts()
    {
        if (_fontBox is null || _fontBox.Items.Count > 0)
        {
            return;
        }

        var current = _fontBox.Text;
        _updatingFormat = true;
        var families = new List<string>();
        if (View.Tool is EditTool edit)
        {
            families.AddRange(edit.PageFonts.Select(f => f.Family).Where(f => f.Length > 0));
        }

        families.AddRange(InstalledFonts.Families);
        foreach (var family in families.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _fontBox.Items.Add(family);
        }

        _fontBox.Text = current;
        _updatingFormat = false;
    }

    private void ApplySize(string text)
    {
        if (View.Tool is EditTool edit && double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var size) && size is >= 1 and <= 400)
        {
            edit.SetSize(size);
            View.FocusDocument();
        }
    }

    private ToggleButton FormatToggle(string glyph, string tooltip, Action click)
    {
        var button = new ToggleButton
        {
            Content = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14 },
            ToolTip = tooltip,
            Margin = new Thickness(0, 0, 2, 0),
            Focusable = false,
            Padding = new Thickness(8, 5, 8, 5),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) =>
        {
            click();
            View.FocusDocument();
        };
        return button;
    }

    private void UpdateFormat(SessionView? state)
    {
        var editing = state is not null && View.Tool is EditTool;
        _formatBar.Visibility = editing || (View.Tool is EditTool && _mode == PdfMode.Edit) ? Visibility.Visible : Visibility.Collapsed;
        _formatBar.IsEnabled = editing;
        if (state is null || _fontBox is null || _sizeBox is null)
        {
            return;
        }

        _updatingFormat = true;
        _fontBox.Items.Clear();
        _fontBox.Text = state.Style.Font.Family;
        _sizeBox.SelectedItem = null;
        _sizeBox.Text = Math.Round(state.Style.VisualSize * 2, MidpointRounding.AwayFromZero) / 2 is var size ? size.ToString("0.#", CultureInfo.CurrentCulture) : "";
        _boldButton!.IsChecked = state.Style.Font.Bold;
        _italicButton!.IsChecked = state.Style.Font.Italic;
        foreach (var (button, align) in _alignButtons)
        {
            button.IsChecked = state.Align == align;
        }

        _updatingFormat = false;
    }

    // ---- Menus ---------------------------------------------------------------------------------------------

    private ContextMenu ZoomMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _zoomButton, Placement = PlacementMode.Bottom };
        var fitWidth = new MenuItem { Header = L.Get("Pdf_FitWidth"), InputGestureText = "Ctrl+2" };
        fitWidth.Click += (_, _) => View.SetMode(ZoomMode.FitWidth);
        var fitPage = new MenuItem { Header = L.Get("Pdf_FitPage"), InputGestureText = "Ctrl+0" };
        fitPage.Click += (_, _) => View.SetMode(ZoomMode.FitPage);
        menu.Items.Add(fitWidth);
        menu.Items.Add(fitPage);
        menu.Items.Add(new Separator());
        foreach (var percent in new[] { 50, 75, 100, 125, 150, 200, 300, 400 })
        {
            var item = new MenuItem { Header = $"{percent}%", InputGestureText = percent == 100 ? "Ctrl+1" : "" };
            item.Click += (_, _) => View.SetZoom(percent / 100.0);
            menu.Items.Add(item);
        }

        return menu;
    }

    private ContextMenu MoreMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        menu.Items.Add(Menu(L.Get("Pdf_SaveAs"), "Ctrl+Shift+S", () => _ = Save(true)));
        menu.Items.Add(Menu(L.Get("Pdf_Print"), "Ctrl+P", Print, Host.CanPrint));
        menu.Items.Add(new Separator());
        var dark = Menu(L.Get("Pdf_DarkPages"), "", () =>
        {
            View.ToggleDarkPages();
            PagesPanel?.Refresh();
        });
        dark.IsCheckable = true;
        dark.IsChecked = View.DarkPages;
        menu.Items.Add(dark);
        if (PdfOcr.Available)
        {
            menu.Items.Add(Menu(L.Get("Pdf_MakeSearchable"), "", () => _ = MakeSearchable(), Host.CanEdit));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Menu(L.Get("Pdf_ShowInFolder"), "", ShowInFolder, Host.Path is not null));
        return menu;
    }

    private static MenuItem Menu(string label, string gesture, Action click, bool enabled = true)
    {
        var item = new MenuItem { Header = label, InputGestureText = gesture, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    private Button ColorButton(string tooltip, (string Name, uint Argb)[] colors, Func<uint> current, Action<uint> chosen)
    {
        var swatch = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray, Background = new SolidColorBrush(Ink.ToColor(current())) };
        var button = new Button { Content = swatch, ToolTip = tooltip, Margin = new Thickness(0, 0, 4, 0), Focusable = false, Padding = new Thickness(8, 6, 8, 6) };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            foreach (var (name, argb) in colors)
            {
                var item = new MenuItem
                {
                    Header = L.Get(name),
                    Icon = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray, Background = new SolidColorBrush(Ink.ToColor(argb)) },
                    IsCheckable = true,
                    IsChecked = current() == argb,
                };
                item.Click += (_, _) =>
                {
                    swatch.Background = new SolidColorBrush(Ink.ToColor(argb));
                    chosen(argb);
                    View.FocusDocument();
                };
                menu.Items.Add(item);
            }

            menu.IsOpen = true;
        };
        return button;
    }

    // ---- Info bars -------------------------------------------------------------------------------------------

    private void UpdateInfoBars()
    {
        _infoBars.Children.Clear();
        if (Host.IsSigned)
        {
            _infoBars.Children.Add(InfoBar("", L.Get("Pdf_InfoSigned"), null, null));
        }

        var locked = _mode switch
        {
            PdfMode.Edit => !Host.CanEdit,
            PdfMode.Comment => !Host.CanAnnotate,
            PdfMode.Fill => !Host.CanEdit && !Host.CanFillForms,
            _ => false,
        };
        if (locked)
        {
            _infoBars.Children.Add(InfoBar("", L.Get("Pdf_InfoLocked"), null, null));
        }

        if (_scanned && _mode is PdfMode.View or PdfMode.Edit && PdfOcr.Available && Host.CanEdit)
        {
            _infoBars.Children.Add(InfoBar("", L.Get("Pdf_InfoScanned"), L.Get("Pdf_MakeSearchable"), () => _ = MakeSearchable()));
        }

        if (Host.HasForm && _mode == PdfMode.View && Host.CanFillForms)
        {
            _infoBars.Children.Add(InfoBar("", L.Get("Pdf_InfoForm"), null, null));
        }
    }

    private static Border InfoBar(string glyph, string text, string? action, Action? click)
    {
        var row = new DockPanel { LastChildFill = true };
        var icon = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        row.Children.Add(icon);
        if (action is not null && click is not null)
        {
            var button = new Button { Content = action, Margin = new Thickness(12, 0, 0, 0), Focusable = false };
            button.Click += (_, _) => click();
            SetDock(button, Dock.Right);
            row.Children.Add(button);
        }

        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        var border = new Border { Child = row, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(12, 0, 12, 6), CornerRadius = new CornerRadius(4) };
        border.SetResourceReference(Border.BackgroundProperty, "SystemFillColorAttentionBackgroundBrush");
        return border;
    }

    private bool _scanned;

    private async Task CheckScanned()
    {
        try
        {
            var count = Math.Min(3, Host.Pages.Count);
            var scanned = 0;
            for (var i = 0; i < count; i++)
            {
                var id = Host.Pages[i].Id;
                var slot = await Host.Run(doc => doc.SlotById(id), background: true);
                if (slot is not null && await PdfOcr.NeedsOcr(Host.Doc, slot))
                {
                    scanned++;
                }
            }

            _scanned = count > 0 && scanned == count;
            if (_scanned)
            {
                UpdateInfoBars();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (PdfEditorException)
        {
        }
    }

    /// <summary>Reads scanned pages with Windows' OCR and adds hidden text, so they can be searched and copied.</summary>
    private async Task MakeSearchable()
    {
        if (_ocrCts is not null || !MayChange(Need.Edit))
        {
            return;
        }

        _ocrCts = new CancellationTokenSource();
        var done = 0;
        try
        {
            var pages = Host.Pages.ToArray();
            for (var i = 0; i < pages.Length; i++)
            {
                SetStatus(L.Format("Pdf_OcrProgress", i + 1, pages.Length), sticky: true);
                var id = pages[i].Id;
                var slot = await Host.Run(doc => doc.SlotById(id));
                if (slot is null || !await PdfOcr.NeedsOcr(Host.Doc, slot))
                {
                    continue;
                }

                if (await PdfOcr.MakeSearchable(Host.Doc, slot, _ocrCts.Token) > 0)
                {
                    done++;
                }
            }

            _scanned = false;
            UpdateInfoBars();
            SetStatus(done > 0 ? L.Format("Pdf_OcrDone", done) : L.Get("Pdf_OcrNothing"));
        }
        catch (OperationCanceledException)
        {
            ClearStatus();
        }
        catch (Exception ex) when (ex is PdfEditorException or InvalidOperationException or ObjectDisposedException)
        {
            Log.Error("Making a PDF searchable failed.", ex);
            SetStatus(L.Get("Pdf_OcrFailed"));
        }
        finally
        {
            _ocrCts = null;
        }
    }

    // ---- Search ------------------------------------------------------------------------------------------------

    private void BuildSearchBar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "", FontFamily = Icons, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        row.Children.Add(_searchBox);
        row.Children.Add(_searchCount);
        row.Children.Add(Icon("", L.Get("Pdf_FindPrevious") + " (Shift+F3)", () => NextHit(-1)));
        row.Children.Add(Icon("", L.Get("Pdf_FindNext") + " (F3)", () => NextHit(1)));
        row.Children.Add(_matchCase);
        row.Children.Add(_wholeWord);
        row.Children.Add(Icon("", L.Get("Pdf_Close"), HideSearch));
        _searchBar.Child = row;
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                if (_searchBox.Text != _lastQuery)
                {
                    _ = Search();
                }
                else
                {
                    NextHit(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                }

                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HideSearch();
                e.Handled = true;
            }
        };
        _matchCase.Click += (_, _) => _ = Search();
        _wholeWord.Click += (_, _) => _ = Search();
    }

    public void ShowSearch()
    {
        _searchBar.Visibility = Visibility.Visible;
        _searchBox.Focus();
        _searchBox.SelectAll();
    }

    private void HideSearch()
    {
        _searchBar.Visibility = Visibility.Collapsed;
        _searchCts?.Cancel();
        ClearSearchHits();
        _lastQuery = "";
        View.FocusDocument();
    }

    private void ClearSearchHits()
    {
        _hits.Clear();
        _currentHit = -1;
        _searchCount.Text = "";
        View.RefreshOverlays();
    }

    private async Task Search()
    {
        _searchCts?.Cancel();
        ClearSearchHits();
        var query = _searchBox.Text;
        _lastQuery = query;
        if (query.Trim().Length == 0)
        {
            return;
        }

        var cts = _searchCts = new CancellationTokenSource();
        var (matchCase, whole) = (_matchCase.IsChecked == true, _wholeWord.IsChecked == true);
        var start = View.CurrentPage;
        var pages = Host.Pages.ToArray();
        _searchCount.Text = L.Get("Pdf_Searching");
        try
        {
            foreach (var page in pages)
            {
                var id = page.Id;
                var found = await Host.Run(doc =>
                {
                    if (doc.SlotById(id) is not { } slot)
                    {
                        return [];
                    }

                    var text = doc.Text(slot);
                    var hits = text.Find(query, matchCase, whole)
                        .Select(f => (IReadOnlyList<PdfBox>)text.Rects(f.Start, f.Length).Select(slot.ToDisplay.Apply).ToArray())
                        .ToArray();
                    doc.TrimPages();
                    return hits;
                }, background: true);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                foreach (var rects in found)
                {
                    _hits.Add((id, rects));
                }

                if (_currentHit < 0 && found.Length > 0 && Host.IndexOf(id) >= start)
                {
                    _currentHit = _hits.Count - found.Length;
                    ShowHit();
                }

                _searchCount.Text = L.Format("Pdf_Matches", _hits.Count);
                View.RefreshOverlay(id);
            }

            if (_currentHit < 0 && _hits.Count > 0)
            {
                _currentHit = 0;
                ShowHit();
            }

            _searchCount.Text = _hits.Count == 0 ? L.Get("Pdf_NoMatches") : L.Format("Pdf_MatchOf", _currentHit + 1, _hits.Count);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void NextHit(int direction)
    {
        if (_hits.Count == 0)
        {
            if (_searchBox.Text.Trim().Length > 0)
            {
                _ = Search();
            }

            return;
        }

        _currentHit = ((_currentHit + direction) % _hits.Count + _hits.Count) % _hits.Count;
        ShowHit();
        _searchCount.Text = L.Format("Pdf_MatchOf", _currentHit + 1, _hits.Count);
    }

    private void ShowHit()
    {
        if (_currentHit < 0 || _currentHit >= _hits.Count)
        {
            return;
        }

        var (pageId, rects) = _hits[_currentHit];
        var box = rects.Aggregate(PdfBox.Empty, (a, b) => a.IsEmpty ? b : a.Union(b));
        View.Reveal(pageId, box);
        View.RefreshOverlays();
    }

    private IEnumerable<UIElement> DrawHits(PageVisual page)
    {
        for (var i = 0; i < _hits.Count; i++)
        {
            if (_hits[i].PageId != page.Page.Id)
            {
                continue;
            }

            foreach (var rect in _hits[i].Rects)
            {
                yield return Ink.Box(page, rect.Inflate(0.5), i == _currentHit ? Ink.SearchCurrent : Ink.SearchHit);
            }
        }
    }

    // ---- Keyboard ------------------------------------------------------------------------------------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var inTextBox = Keyboard.FocusedElement is TextBox or PasswordBox || (Keyboard.FocusedElement as DependencyObject)?.GetType().Name == "ComboBox";
        var fieldFocused = View.Tool?.HasFieldFocus == true;

        if (ctrl && key == Key.S)
        {
            _ = Save(shift);
        }
        else if (ctrl && key == Key.P)
        {
            Print();
        }
        else if (ctrl && key == Key.F)
        {
            ShowSearch();
        }
        else if (key == Key.F3)
        {
            if (_searchBar.Visibility != Visibility.Visible)
            {
                ShowSearch();
            }
            else
            {
                NextHit(shift ? -1 : 1);
            }
        }
        else if (inTextBox)
        {
            return;
        }
        else if (ctrl && (key == Key.Z || key == Key.Y) && !fieldFocused)
        {
            _ = UndoRedo(key == Key.Y || shift);
        }
        else if (ctrl && key is Key.OemPlus or Key.Add)
        {
            View.ZoomBy(1.1);
        }
        else if (ctrl && key is Key.OemMinus or Key.Subtract)
        {
            View.ZoomBy(0.9);
        }
        else if (ctrl && key is Key.D0 or Key.NumPad0)
        {
            View.SetMode(ZoomMode.FitPage);
        }
        else if (ctrl && key is Key.D1 or Key.NumPad1)
        {
            View.SetZoom(1);
        }
        else if (ctrl && key is Key.D2 or Key.NumPad2)
        {
            View.SetMode(ZoomMode.FitWidth);
        }
        else if (ctrl && key == Key.C)
        {
            _ = Copy();
        }
        else if (ctrl && key == Key.X && View.Tool?.Cut() == true)
        {
        }
        else if (ctrl && key == Key.V && Clipboard.ContainsText() && View.Tool?.Paste(Clipboard.GetText()) == true)
        {
        }
        else if (ctrl && key == Key.A && View.Tool?.SelectAll() == true)
        {
        }
        else if (!ctrl && View.Tool is not EditTool { Editing: true } && !fieldFocused && key is Key.PageDown or Key.PageUp or Key.Home or Key.End or Key.Space)
        {
            if (key is Key.Home or Key.End)
            {
                View.HomeEnd(key == Key.End);
            }
            else
            {
                View.PageUpDown(key == Key.PageUp || (key == Key.Space && shift) ? -1 : 1);
            }
        }
        else if (!ctrl && View.Tool is not EditTool { Editing: true } && View.Tool is not EditTool { HasObjectSelection: true } && !fieldFocused && key is Key.Up or Key.Down)
        {
            View.ScrollBy(0, key == Key.Up ? -48 : 48);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    private async Task Copy()
    {
        var text = View.Tool is null ? null : await View.Tool.CopyAsync();
        if (!string.IsNullOrEmpty(text))
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
            }
        }
    }

    // ---- Undo, save, print ---------------------------------------------------------------------------------

    public async Task UndoRedo(bool redo)
    {
        if (!(redo ? Host.CanRedo : Host.CanUndo))
        {
            return;
        }

        try
        {
            int pageId;
            if (View.Tool is EditTool edit)
            {
                pageId = await edit.UndoRedo(redo);
            }
            else
            {
                pageId = await Host.Run(doc => (redo ? doc.History.Redo() : doc.History.Undo())?.PageId ?? -1);
            }

            if (pageId >= 0 && Host.IndexOf(pageId) is var index and >= 0)
            {
                var page = Host.Pages[index];
                View.RenderRegion(pageId, new PdfBox(0, 0, page.Width, page.Height));
                View.RefreshOverlay(pageId);
                if (View.Tool is SelectTool select)
                {
                    select.ForgetAnnotations(pageId);
                }
            }
        }
        catch (PdfEditorException ex)
        {
            SetStatus(ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Saves (over the file, or Save As). False if it didn't save.</summary>
    public async Task<bool> Save(bool saveAs)
    {
        if (View.Tool is EditTool edit)
        {
            await edit.EndSession();
        }

        var path = Host.Path;
        if (saveAs || path is null || IsReadOnly(path))
        {
            var dialog = new SaveFileDialog
            {
                Filter = L.Get("Pdf_FileFilter"),
                DefaultExt = ".pdf",
                FileName = path is null ? L.Get("Pdf_Untitled") : System.IO.Path.GetFileName(path),
                InitialDirectory = path is null ? null : System.IO.Path.GetDirectoryName(path),
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                return false;
            }

            path = dialog.FileName;
        }

        try
        {
            SetStatus(L.Get("Pdf_Saving"), sticky: true);
            await Host.SaveAsync(path);
            RecentPdfs.Add(path);
            SetStatus(L.Get("Pdf_Saved"));
            HeaderChanged?.Invoke();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PdfEditorException)
        {
            Log.Error("Saving a PDF failed.", ex);
            ClearStatus();
            PdfDialogs.Error(Window.GetWindow(this), L.Get("Pdf_SaveFailed"));
            return false;
        }
    }

    private static bool IsReadOnly(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).IsReadOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public void Print()
    {
        if (Window.GetWindow(this) is { } owner)
        {
            PdfPrint.Print(owner, Host, View.CurrentPage);
        }
    }

    private void ShowInFolder()
    {
        if (Host.Path is { } path && File.Exists(path))
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
    }

    /// <summary>Asks about unsaved changes. True if the tab may close.</summary>
    public async Task<bool> ConfirmClose()
    {
        if (View.Tool is EditTool edit)
        {
            await edit.EndSession();
        }

        if (!Host.IsDirty)
        {
            return true;
        }

        return PdfDialogs.AskSave(Window.GetWindow(this), Host.Title) switch
        {
            SaveChoice.Save => await Save(false),
            SaveChoice.DontSave => true,
            _ => false,
        };
    }

    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _searchCts?.Cancel();
        _ocrCts?.Cancel();
        View.Tool?.Deactivate();
        Host.Dispose();
    }

    // ---- State ------------------------------------------------------------------------------------------------

    private void UpdateState()
    {
        _undo.IsEnabled = Host.CanUndo;
        _redo.IsEnabled = Host.CanRedo;
        HeaderChanged?.Invoke();
    }

    private void UpdatePageLabel()
    {
        if (!_pageBox.IsKeyboardFocused)
        {
            _pageBox.Text = (View.CurrentPage + 1).ToString(CultureInfo.CurrentCulture);
        }

        _pageCount.Text = L.Format("Pdf_OfPages", Host.Pages.Count);
    }

    public void SetStatus(string text) => SetStatus(text, sticky: false);

    private void SetStatus(string text, bool sticky)
    {
        _status.Text = text;
        _statusTimer.Stop();
        if (!sticky)
        {
            _statusTimer.Start();
        }
    }

    private void ClearStatus()
    {
        _statusTimer.Stop();
        _status.Text = "";
    }

    // ---- Small helpers ------------------------------------------------------------------------------------------

    private static StackPanel IconLabel(string glyph, string label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    private static Button Icon(string glyph, string tooltip, Action click)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 15 },
            ToolTip = tooltip,
            Margin = new Thickness(0, 0, 4, 0),
            Focusable = false,
            Padding = new Thickness(9, 6, 9, 6),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => click();
        return button;
    }

    private static FrameworkElement Gap() => new Border { Width = 1, Margin = new Thickness(6, 4, 10, 4), Background = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)) };
}
