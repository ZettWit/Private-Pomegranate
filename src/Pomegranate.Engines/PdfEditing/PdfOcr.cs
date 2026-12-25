using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>
/// Makes scanned pages searchable with Windows' own text recognition: the words go on the page as invisible
/// text exactly over the picture of each word, the way scanners' "searchable PDF" works.
/// </summary>
public static class PdfOcr
{
    public static bool Available => OcrEngine.TryCreateFromUserProfileLanguages() is not null;

    /// <summary>Whether a page has no real text (a scan or a picture).</summary>
    public static Task<bool> NeedsOcr(PdfDoc doc, PageSlot slot) => PdfiumThread.Run(() =>
    {
        var text = doc.Text(slot);
        return text.Chars.Count(c => !char.IsWhiteSpace(c)) < 4;
    });

    /// <summary>Recognises the text on one page and adds it as an invisible layer. Returns the number of words.</summary>
    public static async Task<int> MakeSearchable(PdfDoc doc, PageSlot slot, CancellationToken cancellationToken = default)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new PdfEditorException("Text recognition needs a language with OCR support. Add one in Windows Settings > Time & language > Language & region.");

        var max = (double)OcrEngine.MaxImageDimension;
        var scale = Math.Min(300.0 / 72, Math.Min(max / Math.Max(1, slot.Width), max / Math.Max(1, slot.Height)));
        var width = Math.Max(1, (int)Math.Floor(slot.Width * scale));
        var height = Math.Max(1, (int)Math.Floor(slot.Height * scale));
        var pixels = await PdfiumThread.Run(() => doc.Render(slot, scale, 0, 0, width, height), cancellationToken: cancellationToken);

        OcrResult result;
        using (var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height))
        {
            result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken);
        }

        var words = result.Lines.SelectMany(l => l.Words)
            .Select(w => (w.Text, Box: new PdfBox(w.BoundingRect.X / scale, w.BoundingRect.Y / scale, (w.BoundingRect.X + w.BoundingRect.Width) / scale, (w.BoundingRect.Y + w.BoundingRect.Height) / scale)))
            .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.Box.Width > 0.5 && w.Box.Height > 0.5)
            .ToList();
        if (words.Count == 0)
        {
            return 0;
        }

        return await PdfiumThread.Run(() =>
        {
            var font = doc.Fonts.Default();
            var (ascent, descent) = doc.Fonts.Metrics(font);
            var runs = new List<LayoutRun>();
            foreach (var (text, box) in words)
            {
                // Size the word so its letters span the box's height, then stretch it to the box's width.
                var size = box.Height / Math.Max(0.5, ascent - descent);
                var natural = text.Sum(c => doc.Fonts.Advance(doc.Fonts.ForChar(font, c), c)) * size;
                var scaleX = natural > 0 ? box.Width / natural : 1;
                var style = new TextStyle(font, (float)size, (float)scaleX, 1, 0xFF000000, Pdfium.TEXTRENDERMODE_INVISIBLE, 0xFF000000, 1, 0);
                var baseline = box.MaxY + (descent * size);
                runs.Add(new LayoutRun(style, doc.Fonts.ForChar(font, text[0]), text, box.MinX, baseline));
            }

            var layout = new BlockLayout("", [], [], [], [], runs);
            var objects = TextWriter.Create(doc, slot, layout);
            doc.History.Push(new SwapObjectsCommand(doc, slot, [], objects));
            return objects.Count;
        }, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// "Cover it and type": turns a recognised (invisible) block into real text on a patch matching the paper,
    /// so a word on a scan can be changed. Returns the editing session for the new text.
    /// </summary>
    public static TextEditSession EditScannedBlock(PdfDoc doc, PageSlot slot, TextBlock block)
    {
        var bounds = block.Bounds.Inflate(1);
        var paper = PdfObjects.BackgroundAround(doc, slot, bounds);
        PdfObjects.InsertCover(doc, slot, bounds, paper);

        var state = block.State;
        var styles = state.Styles.Select(s => s with
        {
            Mode = Pdfium.TEXTRENDERMODE_FILL,
            Fill = 0xFF000000,
            ScaleX = s.ScaleY,
            Font = doc.Fonts.Default(),
        }).ToArray();
        var visible = new TextBlockState
        {
            Text = state.Text,
            Styles = styles,
            Left = state.Left,
            Right = Math.Max(state.Right, bounds.MaxX + 40),
            FirstBaseline = state.FirstBaseline,
            FirstIndent = state.FirstIndent,
            OtherIndent = state.OtherIndent,
            Leading = state.Leading,
            BaseSize = state.BaseSize,
            Align = TextAlign.Left,
            EmptyStyle = styles.Length > 0 ? styles[0] : state.EmptyStyle with { Mode = 0 },
        };

        var session = TextEditSession.Start(doc, slot, block, null);
        session.Rewrite(visible);
        return session;
    }
}
