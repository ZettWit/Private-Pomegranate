using System.Collections.Concurrent;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>
/// PDFium isn't thread-safe, so every call into it happens on this one thread. Work comes in two queues:
/// interactive work (typing, clicks, edits) always runs before rendering, so a page full of thumbnails never
/// makes a keystroke wait.
/// </summary>
public static class PdfiumThread
{
    private static readonly ConcurrentQueue<Action> Urgent = new();
    private static readonly ConcurrentQueue<Action> Background = new();
    private static readonly AutoResetEvent Signal = new(false);
    private static readonly Lazy<Thread> Worker = new(Start, LazyThreadSafetyMode.ExecutionAndPublication);
    private static Exception? _initError;

    /// <summary>True when the caller is already on the PDFium thread.</summary>
    public static bool IsCurrent => Worker.IsValueCreated && Thread.CurrentThread == Worker.Value;

    /// <summary>Runs <paramref name="work"/> on the PDFium thread. <paramref name="background"/> work waits for urgent work.</summary>
    public static Task<T> Run<T>(Func<T> work, bool background = false, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsCurrent)
        {
            // Nested call from PDFium work: run inline, queuing would deadlock.
            Execute(work, completion, cancellationToken);
            return completion.Task;
        }

        Enqueue(() => Execute(work, completion, cancellationToken), background);
        return completion.Task;
    }

    public static Task Run(Action work, bool background = false, CancellationToken cancellationToken = default) =>
        Run(() =>
        {
            work();
            return true;
        }, background, cancellationToken);

    /// <summary>Queues work without waiting for it (timer ticks from PDFium's form engine).</summary>
    public static void Post(Action work) => Enqueue(() =>
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"PDFium posted work failed: {ex}");
        }
    }, background: false);

    /// <summary>Throws unless called on the PDFium thread.</summary>
    internal static void Assert()
    {
        if (!IsCurrent)
        {
            throw new InvalidOperationException("PDFium may only be used on its own thread.");
        }
    }

    private static void Execute<T>(Func<T> work, TaskCompletionSource<T> completion, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            completion.TrySetCanceled(cancellationToken);
            return;
        }

        if (_initError is not null)
        {
            completion.TrySetException(new PdfEditorException("The PDF engine couldn't start.", _initError));
            return;
        }

        try
        {
            completion.TrySetResult(work());
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private static void Enqueue(Action action, bool background)
    {
        (background ? Background : Urgent).Enqueue(action);
        _ = Worker.Value;
        Signal.Set();
    }

    private static Thread Start()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "PDFium" };
        thread.Start();
        return thread;
    }

    private static unsafe void Loop()
    {
        try
        {
            var config = new Pdfium.LibraryConfig { Version = 2 };
            Pdfium.FPDF_InitLibraryWithConfig(&config);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _initError = ex;
        }

        while (true)
        {
            if (Urgent.TryDequeue(out var work) || Background.TryDequeue(out work))
            {
                work();
                continue;
            }

            Signal.WaitOne();
        }
    }
}

/// <summary>A problem the PDF editor reports to the user in plain words.</summary>
public sealed class PdfEditorException : Exception
{
    public PdfEditorException(string message) : base(message)
    {
    }

    public PdfEditorException(string message, Exception inner) : base(message, inner)
    {
    }
}
