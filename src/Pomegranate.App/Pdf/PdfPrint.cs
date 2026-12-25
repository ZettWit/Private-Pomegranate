using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

/// <summary>Printing: Windows' print dialog, then each page rendered sharply (up to 300 dpi) to fit the paper.</summary>
internal static class PdfPrint
{
    public static void Print(Window owner, PdfHost host, int currentPage)
    {
        if (!host.CanPrint)
        {
            PdfDialogs.Info(owner, L.Get("Pdf_AppName"), L.Get("Pdf_PrintNotAllowed"));
            return;
        }

        var dialog = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            MinPage = 1,
            MaxPage = (uint)host.Pages.Count,
            PageRange = new PageRange(1, host.Pages.Count),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var pages = dialog.PageRangeSelection switch
        {
            PageRangeSelection.UserPages => Enumerable.Range(dialog.PageRange.PageFrom, Math.Max(0, dialog.PageRange.PageTo - dialog.PageRange.PageFrom + 1))
                .Select(p => p - 1).Where(i => i >= 0 && i < host.Pages.Count).ToArray(),
            PageRangeSelection.CurrentPage => [Math.Clamp(currentPage, 0, host.Pages.Count - 1)],
            _ => Enumerable.Range(0, host.Pages.Count).ToArray(),
        };
        if (pages.Length == 0)
        {
            return;
        }

        var capabilities = dialog.PrintQueue.GetPrintCapabilities(dialog.PrintTicket);
        var area = capabilities.PageImageableArea;
        var paper = new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
        var printable = area is null
            ? new Rect(paper)
            : new Rect(area.OriginWidth, area.OriginHeight, area.ExtentWidth, area.ExtentHeight);
        var dpi = Math.Min(300, dialog.PrintTicket.PageResolution?.X ?? 300);

        var previous = owner.Cursor;
        owner.Cursor = System.Windows.Input.Cursors.Wait;
        try
        {
            var paginator = new Paginator(host, pages.Select(i => host.Pages[i]).ToArray(), paper, printable, dpi);
            dialog.PrintDocument(paginator, host.Title);
            Log.Info($"Printed {pages.Length} PDF page(s).");
        }
        catch (Exception ex) when (ex is PrintQueueException or PrintSystemException or InvalidOperationException or PdfEditorException)
        {
            Log.Error("Printing failed.", ex);
            PdfDialogs.Error(owner, L.Get("Pdf_PrintFailed"));
        }
        finally
        {
            owner.Cursor = previous;
        }
    }

    private sealed class Paginator(PdfHost host, IReadOnlyList<PageInfo> pages, Size paper, Rect printable, double dpi) : DocumentPaginator
    {
        public override bool IsPageCountValid => true;

        public override int PageCount => pages.Count;

        public override Size PageSize { get; set; } = paper;

        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int pageNumber)
        {
            var page = pages[pageNumber];

            // Turn landscape pages to fit portrait paper (and the other way round).
            var turn = (page.Width > page.Height) != (printable.Width > printable.Height);
            var width = turn ? page.Height : page.Width;
            var height = turn ? page.Width : page.Height;
            var fit = Math.Min(printable.Width / (width * 96 / 72), printable.Height / (height * 96 / 72));
            fit = Math.Min(fit, 1.0);
            var drawW = width * 96 / 72 * fit;
            var drawH = height * 96 / 72 * fit;

            var scale = Math.Min(dpi / 72, Math.Sqrt(40_000_000 / Math.Max(1, page.Width * page.Height)));
            var w = Math.Max(1, (int)(page.Width * scale));
            var h = Math.Max(1, (int)(page.Height * scale));
            var pixels = host.Run(doc => doc.SlotById(page.Id) is { } slot ? doc.Render(slot, scale, 0, 0, w, h, printing: true) : null)
                .GetAwaiter().GetResult() ?? new byte[w * h * 4];
            var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
            bitmap.Freeze();

            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                var x = printable.X + ((printable.Width - drawW) / 2);
                var y = printable.Y + ((printable.Height - drawH) / 2);
                if (turn)
                {
                    context.PushTransform(new TranslateTransform(x + drawW, y));
                    context.PushTransform(new RotateTransform(90));
                    context.DrawImage(bitmap, new Rect(0, 0, drawH, drawW));
                    context.Pop();
                    context.Pop();
                }
                else
                {
                    context.DrawImage(bitmap, new Rect(x, y, drawW, drawH));
                }
            }

            return new DocumentPage(visual, paper, new Rect(paper), printable);
        }
    }
}
