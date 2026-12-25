using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pomegranate.App.Infrastructure;

namespace Pomegranate.App.Pdf;

internal enum SaveChoice
{
    Save,
    DontSave,
    Cancel,
}

/// <summary>The small questions the PDF window asks: passwords, notes, links, unsaved changes.</summary>
internal static class PdfDialogs
{
    /// <summary>Asks for a PDF's password. Null if the user cancels. The password is never logged or kept.</summary>
    public static string? AskPassword(Window? owner, string fileName, bool wrong)
    {
        var box = new PasswordBox { Margin = new Thickness(0, 12, 0, 0), MinWidth = 320 };
        var body = new StackPanel();
        body.Children.Add(Text(L.Format("Pdf_PasswordText", fileName)));
        if (wrong)
        {
            var warning = Text(L.Get("Pdf_PasswordWrong"));
            warning.Margin = new Thickness(0, 8, 0, 0);
            warning.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            body.Children.Add(warning);
        }

        body.Children.Add(box);
        string? password = null;
        var result = Show(owner, L.Get("Pdf_PasswordTitle"), body, box, (L.Get("Pdf_Open"), 1, true), (L.Get("Editor_Cancel"), -1, false));
        if (result == 1)
        {
            password = box.Password;
        }

        box.Clear();
        return password;
    }

    /// <summary>Opens a web or email link from a PDF after the user agrees. Other kinds of links are refused.</summary>
    public static void OpenLink(Window? owner, string uri)
    {
        if (!Uri.TryCreate(uri.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https" or "mailto"))
        {
            Show(owner, L.Get("Pdf_LinkTitle"), Text(L.Get("Pdf_LinkRefused")), null, (L.Get("Pdf_Ok"), 0, true));
            return;
        }

        var body = new StackPanel();
        body.Children.Add(Text(L.Get("Pdf_LinkText")));
        var address = Text(parsed.AbsoluteUri);
        address.Margin = new Thickness(0, 8, 0, 0);
        address.FontWeight = FontWeights.SemiBold;
        body.Children.Add(address);
        if (Show(owner, L.Get("Pdf_LinkTitle"), body, null, (L.Get("Pdf_LinkOpen"), 1, true), (L.Get("Editor_Cancel"), -1, false)) != 1)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Error("Couldn't open a link from a PDF.", ex);
        }
    }

    /// <summary>Edits a sticky note's text. Null if cancelled (or read-only).</summary>
    public static string? EditNote(Window? owner, string text, bool readOnly)
    {
        var box = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Width = 380,
            Height = 160,
            IsReadOnly = readOnly,
        };
        box.Loaded += (_, _) =>
        {
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        var result = readOnly
            ? Show(owner, L.Get("Pdf_NoteTitle"), box, box, (L.Get("Pdf_Close"), -1, true))
            : Show(owner, L.Get("Pdf_NoteTitle"), box, box, (L.Get("Editor_Save"), 1, true), (L.Get("Editor_Cancel"), -1, false));
        return result == 1 ? box.Text.Replace("\r\n", "\n") : null;
    }

    public static bool Confirm(Window? owner, string title, string text, string ok) =>
        Show(owner, title, Text(text), null, (ok, 1, true), (L.Get("Editor_Cancel"), -1, false)) == 1;

    public static void Error(Window? owner, string text) =>
        Show(owner, L.Get("Pdf_AppName"), Text(text), null, (L.Get("Pdf_Ok"), 0, true));

    public static void Info(Window? owner, string title, string text) =>
        Show(owner, title, Text(text), null, (L.Get("Pdf_Ok"), 0, true));

    /// <summary>"Save changes to …?" when closing a changed PDF.</summary>
    public static SaveChoice AskSave(Window? owner, string fileName) =>
        Show(owner, L.Get("Pdf_AppName"), Text(L.Format("Pdf_SaveChangesText", fileName)), null,
            (L.Get("Editor_Save"), 1, true), (L.Get("Pdf_DontSave"), 2, false), (L.Get("Editor_Cancel"), -1, false)) switch
        {
            1 => SaveChoice.Save,
            2 => SaveChoice.DontSave,
            _ => SaveChoice.Cancel,
        };

    /// <summary>Warns once before changing a digitally signed PDF.</summary>
    public static bool ConfirmSignedChange(Window? owner) =>
        Confirm(owner, L.Get("Pdf_SignedTitle"), L.Get("Pdf_SignedText"), L.Get("Pdf_SignedOk"));

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };

    /// <summary>A small modal window. Returns the chosen button's value, or -1 when closed or cancelled.</summary>
    private static int Show(Window? owner, string title, UIElement body, IInputElement? focus, params (string Label, int Value, bool Accent)[] buttons)
    {
        owner = owner is { IsLoaded: true } ? owner : null;
        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = owner is null,
            MinWidth = 380,
            UseLayoutRounding = true,
        };

        var result = -1;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        foreach (var (label, value, accent) in buttons)
        {
            var button = new Button { Content = label, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0), IsDefault = accent, IsCancel = value == -1 };
            if (accent)
            {
                button.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
            }

            button.Click += (_, _) =>
            {
                result = value;
                window.DialogResult = true;
            };
            row.Children.Add(button);
        }

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        root.Children.Add(body);
        root.Children.Add(row);
        window.Content = root;
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
            }
        };
        if (focus is not null)
        {
            window.Loaded += (_, _) => Keyboard.Focus(focus);
        }

        window.ShowDialog();
        return result;
    }
}
