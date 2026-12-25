namespace Pomegranate.Engines.PdfEditing;

/// <summary>One undoable change. Commands are applied before they're recorded.</summary>
public abstract class PdfCommand
{
    /// <summary>The page to bring into view after undo or redo (slot id), or -1.</summary>
    public int PageId { get; protected set; } = -1;

    internal abstract void Undo(PdfDoc doc);

    internal abstract void Redo(PdfDoc doc);

    /// <summary>Frees anything the command holds. <paramref name="undone"/> says which side it's on.</summary>
    internal virtual void Discard(PdfDoc doc, bool undone)
    {
    }

    internal virtual bool TouchesPage(int pageId) => PageId == pageId;

    internal virtual bool TouchesAnnotation(string name) => false;
}

/// <summary>Undo and redo for one document, like a word processor's.</summary>
public sealed class PdfHistory
{
    private const int Limit = 300;
    private readonly PdfDoc _doc;
    private readonly List<PdfCommand> _commands = [];
    private int _position;
    private int _saved;

    internal PdfHistory(PdfDoc doc) => _doc = doc;

    public bool CanUndo => _position > 0;

    public bool CanRedo => _position < _commands.Count;

    /// <summary>Changes since the last save that undo would see (form typing is tracked by the document).</summary>
    public bool IsDirty => _position != _saved;

    /// <summary>The most recent command, if nothing has been undone since (for merging typing into one step).</summary>
    internal PdfCommand? Last => _position > 0 && _position == _commands.Count ? _commands[_position - 1] : null;

    public event Action? Changed;

    /// <summary>Records a command that has already been applied.</summary>
    internal void Push(PdfCommand command)
    {
        for (var i = _commands.Count - 1; i >= _position; i--)
        {
            _commands[i].Discard(_doc, undone: true);
        }

        if (_saved > _position)
        {
            _saved = -1;
        }

        _commands.RemoveRange(_position, _commands.Count - _position);
        _commands.Add(command);
        _position++;
        if (_commands.Count > Limit)
        {
            _commands[0].Discard(_doc, undone: false);
            _commands.RemoveAt(0);
            _position--;
            _saved = _saved > 0 ? _saved - 1 : -1;
        }

        Changed?.Invoke();
    }

    /// <summary>Tells listeners a recorded command changed (typing merged into it).</summary>
    internal void Touch() => Changed?.Invoke();

    public PdfCommand? Undo()
    {
        if (!CanUndo)
        {
            return null;
        }

        var command = _commands[--_position];
        command.Undo(_doc);
        Changed?.Invoke();
        return command;
    }

    public PdfCommand? Redo()
    {
        if (!CanRedo)
        {
            return null;
        }

        var command = _commands[_position++];
        command.Redo(_doc);
        Changed?.Invoke();
        return command;
    }

    public void MarkSaved()
    {
        _saved = _position;
        Changed?.Invoke();
    }

    /// <summary>Drops commands that can no longer be undone (their page or comment is gone for good).</summary>
    internal void Forget(Func<PdfCommand, bool> match)
    {
        var removedBeforeSaved = false;
        for (var i = _commands.Count - 1; i >= 0; i--)
        {
            if (!match(_commands[i]))
            {
                continue;
            }

            _commands[i].Discard(_doc, undone: i >= _position);
            _commands.RemoveAt(i);
            if (i < _position)
            {
                _position--;
            }

            removedBeforeSaved = true;
        }

        if (removedBeforeSaved)
        {
            _saved = -1;
            Changed?.Invoke();
        }
    }

    public void Clear()
    {
        for (var i = _commands.Count - 1; i >= 0; i--)
        {
            _commands[i].Discard(_doc, undone: i >= _position);
        }

        _commands.Clear();
        _position = 0;
        _saved = 0;
        Changed?.Invoke();
    }
}

/// <summary>
/// Swaps page objects: the old ones are switched off (they stay in the page, invisible and left out when
/// saving, so undo can switch them back on) and new ones go in where the first old one was.
/// </summary>
internal sealed class SwapObjectsCommand : PdfCommand
{
    private readonly List<IntPtr> _off;
    private List<IntPtr> _on;
    private bool _applied;

    public SwapObjectsCommand(PdfDoc doc, PageSlot slot, IReadOnlyList<IntPtr> off, IReadOnlyList<IntPtr> on, object? before = null, object? after = null)
    {
        PageId = slot.Id;
        _off = [.. off];
        _on = [.. on];
        Before = before;
        After = after;
        Apply(doc);
    }

    /// <summary>What the editor needs to pick up where it was (text block states), before and after.</summary>
    public object? Before { get; }

    public object? After { get; private set; }

    public IReadOnlyList<IntPtr> Added => _on;

    public IReadOnlyList<IntPtr> Removed => _off;

    /// <summary>For merging typing: replaces this command's new objects with newer ones.</summary>
    public void Replace(PdfDoc doc, IReadOnlyList<IntPtr> on, object? after)
    {
        var slot = Slot(doc);
        var page = doc.Load(slot);
        foreach (var obj in _on)
        {
            slot.TextStates.Remove(obj);
            if (Pdfium.FPDFPage_RemoveObject(page, obj) != 0)
            {
                Pdfium.FPDFPageObj_Destroy(obj);
            }
        }

        _on = [.. on];
        After = after;
        Insert(doc, page);
        doc.ContentChanged(Slot(doc));
    }

    internal override void Undo(PdfDoc doc)
    {
        var slot = Slot(doc);
        var page = doc.Load(slot);
        foreach (var obj in _on)
        {
            Pdfium.FPDFPage_RemoveObject(page, obj);
        }

        foreach (var obj in _off)
        {
            Pdfium.FPDFPageObj_SetIsActive(obj, 1);
        }

        _applied = false;
        doc.ContentChanged(slot);
    }

    internal override void Redo(PdfDoc doc) => Apply(doc);

    private void Apply(PdfDoc doc)
    {
        var slot = Slot(doc);
        var page = doc.Load(slot);
        foreach (var obj in _off)
        {
            Pdfium.FPDFPageObj_SetIsActive(obj, 0);
        }

        Insert(doc, page);
        _applied = true;
        doc.ContentChanged(slot);
    }

    private void Insert(PdfDoc doc, IntPtr page)
    {
        var index = _off.Count > 0 ? PdfDoc.ObjectIndex(page, _off[0]) + 1 : -1;
        if (index <= 0)
        {
            index = Pdfium.FPDFPage_CountObjects(page);
        }

        foreach (var obj in _on)
        {
            Pdfium.FPDFPage_InsertObjectAtIndex(page, obj, (nuint)index++);
        }
    }

    private PageSlot Slot(PdfDoc doc) => doc.SlotById(PageId) ?? throw new PdfEditorException("That page is no longer in the document.");

    internal override void Discard(PdfDoc doc, bool undone)
    {
        if (!_applied || undone)
        {
            var slot = doc.SlotById(PageId);
            foreach (var obj in _on)
            {
                slot?.TextStates.Remove(obj);
                Pdfium.FPDFPageObj_Destroy(obj);
            }

            _on.Clear();
        }
    }
}

/// <summary>Moves or resizes page objects (images, signatures, shapes).</summary>
internal sealed class TransformObjectsCommand : PdfCommand
{
    private readonly IntPtr[] _objects;
    private readonly Affine[] _before;
    private readonly Affine[] _after;

    public TransformObjectsCommand(PdfDoc doc, PageSlot slot, IReadOnlyList<IntPtr> objects, IReadOnlyList<Affine> before, IReadOnlyList<Affine> after)
    {
        PageId = slot.Id;
        _objects = [.. objects];
        _before = [.. before];
        _after = [.. after];
        Set(doc, _after);
    }

    internal override void Undo(PdfDoc doc) => Set(doc, _before);

    internal override void Redo(PdfDoc doc) => Set(doc, _after);

    private unsafe void Set(PdfDoc doc, Affine[] matrices)
    {
        var slot = doc.SlotById(PageId) ?? throw new PdfEditorException("That page is no longer in the document.");
        doc.Load(slot);
        for (var i = 0; i < _objects.Length; i++)
        {
            var m = matrices[i].ToFs();
            Pdfium.FPDFPageObj_SetMatrix(_objects[i], &m);
        }

        doc.ContentChanged(slot);
    }
}

/// <summary>Several commands as one undo step.</summary>
internal sealed class CompositeCommand : PdfCommand
{
    private readonly List<PdfCommand> _parts;

    public CompositeCommand(IReadOnlyList<PdfCommand> parts)
    {
        _parts = [.. parts];
        PageId = _parts.Count > 0 ? _parts[^1].PageId : -1;
    }

    internal override void Undo(PdfDoc doc)
    {
        for (var i = _parts.Count - 1; i >= 0; i--)
        {
            _parts[i].Undo(doc);
        }
    }

    internal override void Redo(PdfDoc doc)
    {
        foreach (var part in _parts)
        {
            part.Redo(doc);
        }
    }

    internal override void Discard(PdfDoc doc, bool undone)
    {
        foreach (var part in _parts)
        {
            part.Discard(doc, undone);
        }
    }

    internal override bool TouchesPage(int pageId) => _parts.Any(p => p.TouchesPage(pageId));

    internal override bool TouchesAnnotation(string name) => _parts.Any(p => p.TouchesAnnotation(name));
}
