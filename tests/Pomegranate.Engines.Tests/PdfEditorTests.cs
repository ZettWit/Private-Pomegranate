using System.Text;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.Engines.Tests;

/// <summary>Builds tiny PDFs by hand, so tests control exactly what's in the content stream.</summary>
internal static class MiniPdf
{
    public static byte[] Build(IReadOnlyList<string> bodies)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < bodies.Count; i++)
        {
            offsets.Add(Encoding.Latin1.GetByteCount(sb.ToString()));
            sb.Append($"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xref = Encoding.Latin1.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {bodies.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            sb.Append($"{offset:D10} 00000 n \n");
        }

        sb.Append($"trailer\n<< /Size {bodies.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    /// <summary>One Letter page with a content stream using Helvetica as /F1.</summary>
    public static byte[] Page(string content, string extraPage = "", params string[] extraObjects) => Build([
        "<< /Type /Catalog /Pages 2 0 R" + (extraObjects.Length > 0 && extraPage.Contains("/Annots") ? " /AcroForm << /Fields [6 0 R] /DA (/F1 12 Tf 0 g) /DR << /Font << /F1 5 0 R >> >> >>" : "") + " >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R {extraPage} >>",
        $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        .. extraObjects,
    ]);

    public static byte[] Pages(int count)
    {
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, count).Select(i => $"{4 + (i * 2)} 0 R"))}] /Count {count} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        };
        for (var i = 0; i < count; i++)
        {
            var content = $"BT /F1 24 Tf 72 700 Td (Page {i + 1}) Tj ET";
            bodies.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + (i * 2)} 0 R >>");
            bodies.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        return Build(bodies);
    }

    public const string Paragraph =
        "BT /F1 18 Tf 72 740 Td (Report title) Tj ET\n" +
        "BT /F1 12 Tf 14 TL 72 700 Td (The quick brown fox jumps over the lazy dog and keeps) Tj T* " +
        "(running across the wide field until the sun goes down) Tj T* (behind the hills.) Tj ET";
}

public sealed class PdfEditorTests
{
    private static Task<T> OnPdfium<T>(Func<T> work) => PdfiumThread.Run(work);

    private static string AllText(PdfDoc doc, int page = 0) => doc.Text(doc.Pages[page]).AllText();

    [Fact]
    public async Task Opens_renders_and_reads_text()
    {
        var (count, dark, text) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(MiniPdf.Paragraph), null)!;
            var pixels = doc.Render(doc.Pages[0], 1, 0, 0, 612, 792);
            var darkPixels = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] < 128)
                {
                    darkPixels++;
                }
            }

            return (doc.PageCount, darkPixels, AllText(doc));
        });

        Assert.Equal(1, count);
        Assert.True(dark > 200, $"only {dark} dark pixels");
        Assert.Contains("quick brown fox", text);
    }

    [Fact]
    public async Task Finds_paragraphs_and_titles()
    {
        var blocks = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(MiniPdf.Paragraph), null)!;
            var model = PageModel.Build(doc, doc.Pages[0]);
            return model.Blocks.Select(b => (b.State.Text, b.State.Align, b.Editable)).ToList();
        });

        Assert.Equal(2, blocks.Count);
        Assert.Contains(blocks, b => b.Text == "Report title");
        var paragraph = blocks.Single(b => b.Text.StartsWith("The quick", StringComparison.Ordinal));
        Assert.Equal("The quick brown fox jumps over the lazy dog and keeps running across the wide field until the sun goes down behind the hills.", paragraph.Text);
        Assert.True(paragraph.Editable);
    }

    [Fact]
    public async Task Deleting_a_word_rewraps_saves_and_undoes()
    {
        var (edited, undone, redone, saved) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(MiniPdf.Paragraph), null)!;
            var slot = doc.Pages[0];
            var block = PageModel.Build(doc, slot).Blocks.Single(b => b.State.Text.StartsWith("The quick", StringComparison.Ordinal));
            var session = TextEditSession.Start(doc, slot, block, null);
            var start = session.State.Text.IndexOf("brown ", StringComparison.Ordinal);
            session.Click(new PdfPoint(0, 0), false);
            for (var i = 0; i < start; i++)
            {
                session.MoveCaret(CaretMove.Right, false);
            }

            for (var i = 0; i < 6; i++)
            {
                session.MoveCaret(CaretMove.Right, true);
            }

            session.Delete(false);
            var afterEdit = AllText(doc);
            doc.History.Undo();
            var afterUndo = AllText(doc);
            doc.History.Redo();
            var afterRedo = AllText(doc);
            var bytes = doc.SaveToBytes();
            using var reopened = PdfDoc.Open(bytes, null)!;
            return (afterEdit, afterUndo, afterRedo, AllText(reopened));
        });

        static string Flat(string s) => string.Join(' ', s.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("The quick fox jumps over the lazy dog", Flat(edited));
        Assert.DoesNotContain("brown", edited);
        Assert.Contains("quick brown fox", Flat(undone));
        Assert.DoesNotContain("brown", redone);
        Assert.Contains("The quick fox jumps over the lazy dog", Flat(saved));
        Assert.Contains("behind the hills.", Flat(saved));
        Assert.DoesNotContain("brown", saved);
        Assert.Contains("Report title", saved);
    }

    [Fact]
    public async Task Other_text_keeps_its_spacing_when_the_page_is_rewritten()
    {
        const string content =
            "BT /F1 12 Tf 72 700 Td [(Hello) -3000 (World)] TJ ET\n" +
            "BT /F1 12 Tf 72 600 Td (Other text here) Tj ET";
        var (before, after, gone) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(content), null)!;
            var slot = doc.Pages[0];
            var text = doc.Text(slot);
            var w = Array.IndexOf(text.Chars, 'W');
            var originBefore = text.Origins[w].X;
            var block = PageModel.Build(doc, slot).Blocks.Single(b => b.State.Text.StartsWith("Other", StringComparison.Ordinal));
            var session = TextEditSession.Start(doc, slot, block, null);
            session.SelectAll();
            session.Insert("Changed");
            using var reopened = PdfDoc.Open(doc.SaveToBytes(), null)!;
            var text2 = reopened.Text(reopened.Pages[0]);
            var w2 = Array.IndexOf(text2.Chars, 'W');
            return (originBefore, text2.Origins[w2].X, !text2.AllText().Contains("Other", StringComparison.Ordinal));
        });

        Assert.Equal(before, after, 1);
        Assert.True(gone);
    }

    [Fact]
    public async Task Letters_missing_from_the_font_use_an_installed_one_and_stay_small()
    {
        var (text, size) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(MiniPdf.Paragraph), null)!;
            var slot = doc.Pages[0];
            var block = PageModel.Build(doc, slot).Blocks.Single(b => b.State.Text == "Report title");
            var session = TextEditSession.Start(doc, slot, block, null);
            session.Insert(" Ωmega ✓ Zürich");
            var bytes = doc.SaveToBytes();
            using var reopened = PdfDoc.Open(bytes, null)!;
            return (AllText(reopened), bytes.Length);
        });

        Assert.Contains("Report title Ωmega", text);
        Assert.Contains("Zürich", text);
        Assert.True(size < 400_000, $"saved PDF is {size} bytes; fonts weren't trimmed");
    }

    [Fact]
    public async Task Comments_survive_saving_and_deleting_them_works()
    {
        var (afterAdd, afterDelete, afterUndo, saved) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page(MiniPdf.Paragraph), null)!;
            var slot = doc.Pages[0];
            var text = doc.Text(slot);
            var start = text.AllText().IndexOf("quick", StringComparison.Ordinal);
            PdfAnnotations.Add(doc, slot, new AnnotSpec { Subtype = Pdfium.ANNOT_HIGHLIGHT, Quads = text.Rects(start, 5) });
            PdfAnnotations.Add(doc, slot, new AnnotSpec { Subtype = Pdfium.ANNOT_TEXT, Rect = new PdfBox(500, 700, 520, 720), Contents = "Check this" });
            PdfAnnotations.Add(doc, slot, new AnnotSpec { Subtype = Pdfium.ANNOT_INK, Color = 0xFFE81123, Strokes = [[new PdfPoint(100, 100), new PdfPoint(150, 140), new PdfPoint(200, 100)]] });
            var added = PdfAnnotations.List(doc, slot).Count;
            var note = PdfAnnotations.List(doc, slot).Single(a => a.Subtype == Pdfium.ANNOT_TEXT);
            PdfAnnotations.Delete(doc, slot, note.Name);
            var deleted = PdfAnnotations.List(doc, slot).Count;
            doc.History.Undo();
            var undone = PdfAnnotations.List(doc, slot).Count;
            doc.History.Redo();
            using var reopened = PdfDoc.Open(doc.SaveToBytes(), null)!;
            return (added, deleted, undone, PdfAnnotations.List(reopened, reopened.Pages[0]).Select(a => a.Subtype).Order().ToArray());
        });

        Assert.Equal(3, afterAdd);
        Assert.Equal(2, afterDelete);
        Assert.Equal(3, afterUndo);
        Assert.Equal([Pdfium.ANNOT_HIGHLIGHT, Pdfium.ANNOT_INK], saved);
    }

    [Fact]
    public async Task Page_operations_undo_and_redo()
    {
        var (afterOps, afterUndo, afterRedo, saved) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Pages(3), null)!;
            string Order(PdfDoc d) => string.Join(",", d.Pages.Select(p => d.Text(p).AllText().Trim().Replace("Page ", "", StringComparison.Ordinal)));
            PdfPages.Rotate(doc, [doc.Pages[0]], 1);
            PdfPages.Move(doc, [doc.Pages[2]], 0);
            PdfPages.Delete(doc, [doc.Pages[2]]);
            var ops = Order(doc) + $"|{doc.Pages[1].Width}";
            doc.History.Undo();
            doc.History.Undo();
            doc.History.Undo();
            var undone = Order(doc) + $"|{doc.Pages[0].Width}";
            doc.History.Redo();
            doc.History.Redo();
            doc.History.Redo();
            var redone = Order(doc);
            using var reopened = PdfDoc.Open(doc.SaveToBytes(), null)!;
            return (ops, undone, redone, Order(reopened));
        });

        Assert.Equal("3,1|792", afterOps);
        Assert.Equal("1,2,3|612", afterUndo);
        Assert.Equal("3,1", afterRedo);
        Assert.Equal("3,1", saved);
    }

    [Fact]
    public async Task Typing_in_a_form_field_changes_its_value()
    {
        const string field = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 600 300 624] /F 4 /P 3 0 R /DA (/F1 12 Tf 0 g) /MK << /BG [1 1 1] /BC [0 0 0] >> >>";
        var (changed, value) = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page("BT /F1 12 Tf 72 700 Td (Name:) Tj ET", "/Annots [6 0 R]", field), null)!;
            var slot = doc.Pages[0];
            var page = doc.Load(slot);
            var changes = 0;
            doc.FormChanged += () => changes++;
            Pdfium.FORM_OnLButtonDown(doc.Form, page, 0, 150, 612);
            Pdfium.FORM_OnLButtonUp(doc.Form, page, 0, 150, 612);
            foreach (var c in "Ada")
            {
                Pdfium.FORM_OnChar(doc.Form, page, c, 0);
            }

            using var reopened = PdfDoc.Open(doc.SaveToBytes(), null)!;
            var reopenedPage = reopened.Load(reopened.Pages[0]);
            var annot = Pdfium.FPDFPage_GetAnnot(reopenedPage, 0);
            var text = Pdfium.ReadUtf16((b, l) => FieldValue(reopened.Form, annot, b, l));
            Pdfium.FPDFPage_CloseAnnot(annot);
            return (changes, text);
        });

        Assert.True(changed > 0);
        Assert.Equal("Ada", value);
    }

    private static unsafe uint FieldValue(IntPtr form, IntPtr annot, IntPtr buffer, uint length) =>
        Pdfium.FPDFAnnot_GetFormFieldValue(form, annot, (char*)buffer, length);

    [Fact]
    public async Task Scanned_pages_become_searchable()
    {
        Assert.SkipUnless(PdfOcr.Available, "No OCR language is installed.");
        var source = await OnPdfium(() =>
        {
            using var doc = PdfDoc.Open(MiniPdf.Page("BT /F1 36 Tf 72 680 Td (Searchable scan) Tj ET"), null)!;
            var pixels = doc.Render(doc.Pages[0], 3, 0, 0, 612 * 3, 792 * 3);
            using var scan = PdfDoc.CreateEmpty();
            var slot = scan.InsertBlank(0, 612, 792);
            PdfObjects.InsertImage(scan, slot, pixels, 612 * 3, 792 * 3, new PdfBox(0, 0, 612, 792));
            return scan.SaveToBytes();
        });

        var doc = await OnPdfium(() => PdfDoc.Open(source, null)!);
        try
        {
            Assert.True(await PdfOcr.NeedsOcr(doc, doc.Pages[0]));
            var words = await PdfOcr.MakeSearchable(doc, doc.Pages[0], TestContext.Current.CancellationToken);
            var text = await OnPdfium(() => AllText(doc));
            Assert.True(words >= 2);
            Assert.Contains("Searchable", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await PdfiumThread.Run(doc.Dispose, cancellationToken: TestContext.Current.CancellationToken);
        }
    }
}
