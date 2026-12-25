using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Pomegranate.App.Infrastructure;
using Pomegranate.Engines.PdfEditing;

namespace Pomegranate.App.Pdf;

/// <summary>A page as the UI knows it: stable id and displayed size in points.</summary>
internal sealed record PageInfo(int Id, double Width, double Height);

/// <summary>
/// One open PDF, seen from the UI thread. The document itself lives on the PDFium thread; this keeps a
/// snapshot of what the UI needs (pages, undo state) and turns PDFium's events into UI-thread events.
/// </summary>
internal sealed class PdfHost : IDisposable
{
    private readonly Dispatcher _ui;
    private bool _disposed;

    private PdfHost(PdfDoc doc, string? path, Dispatcher ui)
    {
        Doc = doc;
        Path = path;
        _ui = ui;
        CanEdit = doc.CanEdit;
        CanAnnotate = doc.CanAnnotate;
        CanFillForms = doc.CanFillForms;
        CanAssemble = doc.CanAssemble;
        CanCopy = doc.CanCopy;
        CanPrint = doc.CanPrint;
        IsSigned = doc.IsSigned;
        IsEncrypted = doc.IsEncrypted;
        HasForm = doc.HasForm;
        Pages = Snapshot(doc);

        doc.Invalidated += (slot, box) =>
        {
            var display = slot.ToDisplay.Apply(box);
            var id = slot.Id;
            Post(() => Invalidated?.Invoke(id, display));
        };
        doc.FormChanged += () => Post(() =>
        {
            FormDirty = true;
            StateChanged?.Invoke();
        });
        doc.PagesChanged += () =>
        {
            var pages = Snapshot(doc);
            Post(() =>
            {
                Pages = pages;
                PagesChanged?.Invoke();
            });
        };
        doc.CursorRequested += cursor => Post(() => CursorRequested?.Invoke(cursor));
        doc.GoToRequested += page => Post(() => GoToRequested?.Invoke(page));
        doc.UriRequested += uri => Post(() => UriRequested?.Invoke(uri));
        doc.History.Changed += () =>
        {
            var (undo, redo, dirty) = (doc.History.CanUndo, doc.History.CanRedo, doc.History.IsDirty);
            Post(() =>
            {
                CanUndo = undo;
                CanRedo = redo;
                HistoryDirty = dirty;
                StateChanged?.Invoke();
            });
        };
    }

    public PdfDoc Doc { get; }

    public string? Path { get; private set; }

    public string Title => Path is null ? L.Get("Pdf_Untitled") : System.IO.Path.GetFileName(Path);

    public IReadOnlyList<PageInfo> Pages { get; private set; }

    public bool CanEdit { get; }

    public bool CanAnnotate { get; }

    public bool CanFillForms { get; }

    public bool CanAssemble { get; }

    public bool CanCopy { get; }

    public bool CanPrint { get; }

    public bool IsSigned { get; }

    public bool IsEncrypted { get; }

    public bool HasForm { get; }

    public bool CanUndo { get; private set; }

    public bool CanRedo { get; private set; }

    public bool FormDirty { get; private set; }

    private bool HistoryDirty { get; set; }

    public bool IsDirty => FormDirty || HistoryDirty;

    /// <summary>The user agreed to change a signed PDF (asked once per document).</summary>
    public bool SignedChangeAccepted { get; set; }

    /// <summary>Objects placed with Fill &amp; Sign this session; only these can be picked up and moved there.</summary>
    public HashSet<IntPtr> Placed { get; } = [];

    public event Action<int, PdfBox>? Invalidated;

    public event Action? StateChanged;

    public event Action? PagesChanged;

    public event Action<int>? CursorRequested;

    public event Action<int>? GoToRequested;

    public event Action<string>? UriRequested;

    /// <summary>Runs work against the document on the PDFium thread.</summary>
    public Task<T> Run<T>(Func<PdfDoc, T> work, bool background = false) => PdfiumThread.Run(() =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return work(Doc);
    }, background);

    public Task Run(Action<PdfDoc> work, bool background = false) => PdfiumThread.Run(() =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        work(Doc);
    }, background);

    public int IndexOf(int pageId)
    {
        for (var i = 0; i < Pages.Count; i++)
        {
            if (Pages[i].Id == pageId)
            {
                return i;
            }
        }

        return -1;
    }

    private void Post(Action action)
    {
        if (!_disposed)
        {
            _ui.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
    }

    private static IReadOnlyList<PageInfo> Snapshot(PdfDoc doc) => doc.Pages.Select(p => new PageInfo(p.Id, p.Width, p.Height)).ToArray();

    // ---- Opening and saving ---------------------------------------------------------------------------

    /// <summary>Opens a PDF, asking for its password if it has one. Returns null if the user gave up.</summary>
    public static async Task<PdfHost?> OpenAsync(string path, Window owner)
    {
        var bytes = await Task.Run(() => File.ReadAllBytes(path));
        string? password = null;
        var wrong = false;
        while (true)
        {
            var pw = password;
            var doc = await PdfiumThread.Run(() => PdfDoc.Open(bytes, pw));
            if (doc is not null)
            {
                Log.Info($"Opened a PDF in the editor ({doc.PageCount} pages{(doc.IsEncrypted ? ", protected" : "")}).");
                return new PdfHost(doc, path, owner.Dispatcher);
            }

            password = PdfDialogs.AskPassword(owner, System.IO.Path.GetFileName(path), wrong);
            if (password is null)
            {
                return null;
            }

            wrong = true;
        }
    }

    /// <summary>Saves to <paramref name="path"/> (the same file or a new one) safely: a temporary file, then a swap.</summary>
    public async Task SaveAsync(string path)
    {
        var folder = System.IO.Path.GetDirectoryName(path) ?? ".";
        var temp = System.IO.Path.Combine(folder, $".{System.IO.Path.GetFileNameWithoutExtension(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await Run(doc =>
            {
                PdfAnnotations.PurgeDeleted(doc);
                using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                doc.Save(stream, incremental: doc.IsSigned);
            });

            await Task.Run(() =>
            {
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temp, path);
                }
            });
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }

        await Run(doc => doc.History.MarkSaved());
        Path = path;
        FormDirty = false;
        HistoryDirty = false;
        StateChanged?.Invoke();
        Log.Info("Saved a PDF from the editor.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ = PdfiumThread.Run(Doc.Dispose);
    }
}

/// <summary>Recently opened PDFs for the start page (paths only, kept in the data folder).</summary>
internal static class RecentPdfs
{
    private const int Max = 12;
    private static string File => System.IO.Path.Combine(AppPaths.DataFolder, "recent-pdfs.json");

    public static IReadOnlyList<string> Load()
    {
        try
        {
            return System.IO.File.Exists(File)
                ? (JsonSerializer.Deserialize<string[]>(System.IO.File.ReadAllText(File)) ?? []).Where(System.IO.File.Exists).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Add(string path) => Save([path, .. Load().Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase))]);

    public static void Remove(string path) => Save(Load().Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray());

    private static void Save(IReadOnlyList<string> paths)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataFolder);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(paths.Take(Max).ToArray()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Couldn't remember the recent PDF.", ex);
        }
    }
}
