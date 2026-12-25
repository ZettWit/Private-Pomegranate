using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

/// <summary>A signature: drawn (strokes), typed (text in a handwriting font) or a picture.</summary>
internal sealed class Signature
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>"drawn", "typed" or "image".</summary>
    public string Kind { get; init; } = "drawn";

    public string? Text { get; init; }

    public string? Font { get; init; }

    /// <summary>Drawn strokes, each a list of [x, y] with y from 0 (top) to 1 and x from 0 to <see cref="Aspect"/>.</summary>
    public double[][][]? Strokes { get; init; }

    /// <summary>Pen width as a share of the signature's height.</summary>
    public double Thickness { get; init; } = 0.035;

    /// <summary>A picture signature as PNG.</summary>
    public byte[]? Png { get; init; }

    /// <summary>Width divided by height.</summary>
    public double Aspect { get; init; } = 3;

    [JsonIgnore]
    public byte[]? Bgra { get; set; }

    [JsonIgnore]
    public int PixelWidth { get; set; }

    [JsonIgnore]
    public int PixelHeight { get; set; }

    /// <summary>Decodes a picture signature's pixels (UI thread), ready for placing.</summary>
    public void Prepare()
    {
        if (Kind != "image" || Png is null || Bgra is not null)
        {
            return;
        }

        var frame = BitmapDecoder.Create(new MemoryStream(Png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        PixelWidth = converted.PixelWidth;
        PixelHeight = converted.PixelHeight;
        Bgra = new byte[PixelWidth * PixelHeight * 4];
        converted.CopyPixels(Bgra, PixelWidth * 4, 0);
    }
}

/// <summary>Saved signatures (kept only on this PC, in the app's data folder) and placing one on a page.</summary>
internal static class SignatureStore
{
    private const string DefaultFont = "Segoe Script";

    private static string FilePath => Path.Combine(AppPaths.DataFolder, "signatures.json");

    public static List<Signature> Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Signature>>(File.ReadAllText(FilePath)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Error("Couldn't read the saved signatures.", ex);
            return [];
        }
    }

    public static void Add(Signature signature)
    {
        var all = Load();
        all.Insert(0, signature);
        Save(all.Take(6).ToList());
    }

    public static void Remove(string id) => Save(Load().Where(s => s.Id != id).ToList());

    private static void Save(List<Signature> signatures)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataFolder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(signatures));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Couldn't save the signature.", ex);
        }
    }

    /// <summary>Puts a signature on a page inside a display-space box. PDFium thread.</summary>
    public static IntPtr Place(PdfDoc doc, PageSlot slot, Signature signature, PdfBox rect, uint color)
    {
        switch (signature.Kind)
        {
            case "image" when signature.Bgra is { } pixels:
                return PdfObjects.InsertImage(doc, slot, pixels, signature.PixelWidth, signature.PixelHeight, rect);
            case "typed" when !string.IsNullOrWhiteSpace(signature.Text):
            {
                var face = InstalledFonts.Find(signature.Font ?? DefaultFont, false, false);
                var font = face is not null ? doc.Fonts.System(face) : doc.Fonts.Default(false, true);
                var (ascent, descent) = doc.Fonts.Metrics(font);
                var width = PdfObjects.MeasureText(doc, signature.Text, font, 1);
                var size = Math.Min(rect.Height / Math.Max(0.5, ascent - descent), rect.Width / Math.Max(0.1, width));
                var x = rect.MinX + ((rect.Width - (width * size)) / 2);
                var baseline = rect.MinY + ((rect.Height - ((ascent - descent) * size)) / 2) + (ascent * size);
                return PdfObjects.InsertText(doc, slot, signature.Text, font, size, new PdfPoint(x, baseline), color);
            }

            default:
            {
                var scale = rect.Height;
                var strokes = (signature.Strokes ?? [])
                    .Select(s => (IReadOnlyList<PdfPoint>)s.Select(p => new PdfPoint(rect.MinX + (p[0] * scale), rect.MinY + (p[1] * scale))).ToArray())
                    .ToArray();
                return PdfObjects.InsertStrokes(doc, slot, strokes, color, Math.Clamp(signature.Thickness * scale, 0.5, 4));
            }
        }
    }

    /// <summary>A picture of the signature for menus.</summary>
    public static ImageSource Preview(Signature signature, double height = 36)
    {
        var group = new DrawingGroup();
        var ink = new SolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x6B));
        switch (signature.Kind)
        {
            case "image":
                signature.Prepare();
                if (signature.Bgra is { } pixels)
                {
                    var bitmap = BitmapSource.Create(signature.PixelWidth, signature.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, signature.PixelWidth * 4);
                    group.Children.Add(new ImageDrawing(bitmap, new Rect(0, 0, signature.Aspect * height, height)));
                }

                break;
            case "typed":
            {
                var text = new FormattedText(signature.Text ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(signature.Font ?? DefaultFont), height * 0.62, ink, 1.0);
                group.Children.Add(new GeometryDrawing(ink, null, text.BuildGeometry(new Point(0, (height - text.Height) / 2))));
                break;
            }

            default:
            {
                var pen = new Pen(ink, Math.Max(1, signature.Thickness * height)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    foreach (var stroke in signature.Strokes ?? [])
                    {
                        if (stroke.Length == 0)
                        {
                            continue;
                        }

                        context.BeginFigure(new Point(stroke[0][0] * height, stroke[0][1] * height), false, false);
                        context.PolyLineTo(stroke.Skip(1).Select(p => new Point(p[0] * height, p[1] * height)).ToList(), true, true);
                    }
                }

                group.Children.Add(new GeometryDrawing(null, pen, geometry));
                break;
            }
        }

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}

/// <summary>Make a signature: type it, draw it, or pick a picture of it.</summary>
internal sealed class SignatureDialog : Window
{
    private readonly TabControl _tabs = new() { Width = 520, Height = 260 };
    private readonly TextBox _typed = new() { FontSize = 16, Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBlock _typedPreview = new() { FontFamily = new FontFamily("Segoe Script"), FontSize = 40, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly InkCanvas _ink = new() { Background = Brushes.White, Height = 170 };
    private readonly Image _picture = new() { Stretch = Stretch.Uniform, MaxHeight = 150 };
    private readonly CheckBox _remember = new() { IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private byte[]? _png;
    private int _pngWidth;
    private int _pngHeight;

    public SignatureDialog(Window? owner)
    {
        Title = L.Get("Pdf_SignatureTitle");
        Owner = owner is { IsLoaded: true } ? owner : null;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = Owner is null;
        UseLayoutRounding = true;

        // Type
        var typed = new StackPanel { Margin = new Thickness(12) };
        typed.Children.Add(_typed);
        var previewBorder = new Border { Background = Brushes.White, Height = 140, CornerRadius = new CornerRadius(4), Child = _typedPreview };
        _typedPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x6B));
        typed.Children.Add(previewBorder);
        _typed.TextChanged += (_, _) => _typedPreview.Text = _typed.Text;
        _tabs.Items.Add(new TabItem { Header = L.Get("Pdf_SignatureType"), Content = typed });

        // Draw
        _ink.DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(0x10, 0x2A, 0x6B), Width = 3, Height = 3, FitToCurve = true, IgnorePressure = false };
        var draw = new DockPanel { Margin = new Thickness(12) };
        var clear = new Button { Content = L.Get("Pdf_SignatureClear"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        clear.Click += (_, _) => _ink.Strokes.Clear();
        DockPanel.SetDock(clear, Dock.Bottom);
        draw.Children.Add(clear);
        draw.Children.Add(new Border { BorderThickness = new Thickness(1), BorderBrush = Brushes.LightGray, Child = _ink });
        _tabs.Items.Add(new TabItem { Header = L.Get("Pdf_SignatureDraw"), Content = draw });

        // Picture
        var picture = new DockPanel { Margin = new Thickness(12) };
        var choose = new Button { Content = L.Get("Pdf_SignatureChoose"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        choose.Click += (_, _) => ChoosePicture();
        DockPanel.SetDock(choose, Dock.Top);
        picture.Children.Add(choose);
        picture.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3)), Child = _picture });
        _tabs.Items.Add(new TabItem { Header = L.Get("Pdf_SignaturePicture"), Content = picture });

        var ok = new Button { Content = L.Get("Pdf_SignatureUse"), MinWidth = 96, IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.SetResourceReference(StyleProperty, "AccentButtonStyle");
        ok.Click += (_, _) =>
        {
            Result = Build();
            if (Result is not null)
            {
                Remember = _remember.IsChecked == true;
                DialogResult = true;
            }
        };
        var cancel = new Button { Content = L.Get("Editor_Cancel"), MinWidth = 96, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
        var rememberRow = new StackPanel { Orientation = Orientation.Horizontal };
        rememberRow.Children.Add(_remember);
        rememberRow.Children.Add(new TextBlock { Text = L.Get("Pdf_SignatureRemember"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        buttons.Children.Add(rememberRow);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(ok, Dock.Right);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(_tabs);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => _typed.Focus();
    }

    public Signature? Result { get; private set; }

    public bool Remember { get; private set; }

    private Signature? Build()
    {
        switch (_tabs.SelectedIndex)
        {
            case 0:
            {
                var text = _typed.Text.Trim();
                if (text.Length == 0)
                {
                    return null;
                }

                var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe Script"), 100, Brushes.Black, 1.0);
                return new Signature { Kind = "typed", Text = text, Font = "Segoe Script", Aspect = Math.Max(0.5, formatted.WidthIncludingTrailingWhitespace / formatted.Height) };
            }

            case 1:
            {
                if (_ink.Strokes.Count == 0)
                {
                    return null;
                }

                var bounds = _ink.Strokes.GetBounds();
                var height = Math.Max(bounds.Height, bounds.Width / 8);
                var top = bounds.Top - ((height - bounds.Height) / 2);
                var strokes = _ink.Strokes
                    .Select(s => s.StylusPoints.Select(p => new[] { (p.X - bounds.Left) / height, (p.Y - top) / height }).ToArray())
                    .ToArray();
                return new Signature
                {
                    Kind = "drawn",
                    Strokes = strokes,
                    Aspect = Math.Max(0.2, bounds.Width / height),
                    Thickness = 3 / height,
                };
            }

            default:
                return _png is null ? null : new Signature { Kind = "image", Png = _png, Aspect = (double)_pngWidth / _pngHeight };
        }
    }

    private void ChoosePicture()
    {
        var dialog = new OpenFileDialog { Filter = L.Get("Pdf_ImageFilter") };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var (png, width, height) = Pictures.Load(dialog.FileName, maxSide: 1200, clearWhite: true);
            _png = png;
            _pngWidth = width;
            _pngHeight = height;
            var preview = new BitmapImage();
            preview.BeginInit();
            preview.StreamSource = new MemoryStream(png);
            preview.CacheOption = BitmapCacheOption.OnLoad;
            preview.EndInit();
            _picture.Source = preview;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or ArgumentException)
        {
            PdfDialogs.Error(this, L.Get("Pdf_ImageUnreadable"));
        }
    }
}

/// <summary>Reading pictures for placing on pages.</summary>
internal static class Pictures
{
    /// <summary>
    /// Reads a picture as BGRA pixels, shrunk to at most <paramref name="maxSide"/>, optionally making a white
    /// background see-through (photos of signatures on paper). Returns it re-encoded as PNG too.
    /// </summary>
    public static (byte[] Png, int Width, int Height) Load(string path, int maxSide, bool clearWhite)
    {
        var (pixels, width, height) = LoadBgra(path, maxSide);
        if (clearWhite && pixels.Where((_, i) => i % 4 == 3).All(a => a == 255))
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var luma = ((pixels[i + 2] * 77) + (pixels[i + 1] * 150) + (pixels[i] * 29)) >> 8;
                pixels[i + 3] = (byte)Math.Clamp((235 - luma) * 255 / 75, 0, 255);
            }
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return (stream.ToArray(), width, height);
    }

    public static (byte[] Bgra, int Width, int Height) LoadBgra(string path, int maxSide)
    {
        BitmapSource frame;
        using (var file = File.OpenRead(path))
        {
            frame = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        }

        var scale = Math.Min(1.0, maxSide / (double)Math.Max(frame.PixelWidth, frame.PixelHeight));
        BitmapSource sized = scale < 1 ? new TransformedBitmap(frame, new ScaleTransform(scale, scale)) : frame;
        var converted = new FormatConvertedBitmap(sized, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return (pixels, converted.PixelWidth, converted.PixelHeight);
    }
}
