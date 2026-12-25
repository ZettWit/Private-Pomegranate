namespace Pomegranate.Engines.PdfEditing;

/// <summary>Comment types, as PDF numbers them.</summary>
public static class AnnotKinds
{
    public const int Text = Pdfium.ANNOT_TEXT;
    public const int FreeText = Pdfium.ANNOT_FREETEXT;
    public const int Square = Pdfium.ANNOT_SQUARE;
    public const int Circle = Pdfium.ANNOT_CIRCLE;
    public const int Highlight = Pdfium.ANNOT_HIGHLIGHT;
    public const int Underline = Pdfium.ANNOT_UNDERLINE;
    public const int Squiggly = Pdfium.ANNOT_SQUIGGLY;
    public const int StrikeOut = Pdfium.ANNOT_STRIKEOUT;
    public const int Ink = Pdfium.ANNOT_INK;
}

/// <summary>Mouse and keyboard for PDFium's form filling (page coordinates). PDFium thread only.</summary>
public static unsafe class PdfForms
{
    public static void MouseDown(PdfDoc doc, IntPtr page, int flags, PdfPoint at) => Pdfium.FORM_OnLButtonDown(doc.Form, page, flags, at.X, at.Y);

    public static void MouseUp(PdfDoc doc, IntPtr page, int flags, PdfPoint at) => Pdfium.FORM_OnLButtonUp(doc.Form, page, flags, at.X, at.Y);

    public static void MouseMove(PdfDoc doc, IntPtr page, int flags, PdfPoint at) => Pdfium.FORM_OnMouseMove(doc.Form, page, flags, at.X, at.Y);

    public static void DoubleClick(PdfDoc doc, IntPtr page, int flags, PdfPoint at) => Pdfium.FORM_OnLButtonDoubleClick(doc.Form, page, flags, at.X, at.Y);

    private static IntPtr FocusedPage(PdfDoc doc) => doc.FocusedFieldPage() is { } slot ? doc.Load(slot) : IntPtr.Zero;

    public static void Key(PdfDoc doc, int virtualKey, int flags, bool backspace)
    {
        var page = FocusedPage(doc);
        if (page == IntPtr.Zero)
        {
            return;
        }

        Pdfium.FORM_OnKeyDown(doc.Form, page, virtualKey, flags);
        if (backspace)
        {
            // PDFium deletes on the backspace character, as Windows sends it.
            Pdfium.FORM_OnChar(doc.Form, page, 8, flags);
        }

        Pdfium.FORM_OnKeyUp(doc.Form, page, virtualKey, flags);
    }

    public static void Char(PdfDoc doc, char c, int flags)
    {
        var page = FocusedPage(doc);
        if (page != IntPtr.Zero)
        {
            Pdfium.FORM_OnChar(doc.Form, page, c, flags);
        }
    }

    public static void ReplaceSelection(PdfDoc doc, string text)
    {
        var page = FocusedPage(doc);
        if (page == IntPtr.Zero)
        {
            return;
        }

        var value = text.Replace("\r\n", "\r") + "\0";
        fixed (char* p = value)
        {
            Pdfium.FORM_ReplaceSelection(doc.Form, page, p);
        }
    }

    public static string SelectedText(PdfDoc doc)
    {
        var page = FocusedPage(doc);
        return page == IntPtr.Zero ? "" : Pdfium.ReadUtf16((buffer, length) => Pdfium.FORM_GetSelectedText(doc.Form, page, (void*)buffer, length));
    }

    /// <summary>"selectall", "undo" or "redo" in the focused field.</summary>
    public static void Command(PdfDoc doc, string command)
    {
        var page = FocusedPage(doc);
        if (page == IntPtr.Zero)
        {
            return;
        }

        _ = command switch
        {
            "selectall" => Pdfium.FORM_SelectAllText(doc.Form, page),
            "undo" => Pdfium.FORM_Undo(doc.Form, page),
            _ => Pdfium.FORM_Redo(doc.Form, page),
        };
    }
}
