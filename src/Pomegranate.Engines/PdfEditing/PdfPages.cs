namespace Pomegranate.Engines.PdfEditing;

/// <summary>Page operations (rotate, reorder, delete, insert) as undoable steps.</summary>
public static class PdfPages
{
    public static void Rotate(PdfDoc doc, IReadOnlyList<PageSlot> slots, int quarterTurns)
    {
        if (slots.Count == 0 || quarterTurns % 4 == 0)
        {
            return;
        }

        doc.Rotate(slots, quarterTurns);
        doc.History.Push(new RotatePagesCommand(slots.Select(s => s.Id).ToArray(), quarterTurns));
    }

    /// <summary>Moves pages so they start at <paramref name="destination"/> (an index in the order without them).</summary>
    public static void Move(PdfDoc doc, IReadOnlyList<PageSlot> slots, int destination)
    {
        var before = doc.Pages.Select(s => s.Id).ToArray();
        var moving = slots.OrderBy(doc.IndexOf).ToList();
        destination = Math.Clamp(destination, 0, doc.PageCount - moving.Count);
        doc.Move(moving, destination);
        var after = doc.Pages.Select(s => s.Id).ToArray();
        if (!before.SequenceEqual(after))
        {
            doc.History.Push(new PageOrderCommand(before, after));
        }
    }

    public static void Delete(PdfDoc doc, IReadOnlyList<PageSlot> slots)
    {
        if (slots.Count == 0 || slots.Count >= doc.PageCount)
        {
            throw new PdfEditorException("A PDF needs at least one page.");
        }

        var command = new DeletePagesCommand(doc, slots.OrderBy(doc.IndexOf).ToList());
        doc.History.Forget(c => slots.Any(s => c.TouchesPage(s.Id)) && c is not PageOrderCommand and not RotatePagesCommand);
        doc.History.Push(command);
    }

    /// <summary>Inserts pages from another PDF (all of them) at <paramref name="at"/>.</summary>
    public static IReadOnlyList<PageSlot> InsertFrom(PdfDoc doc, PdfDoc source, int at)
    {
        var command = new InsertPagesCommand(doc, source.Handle, Enumerable.Range(0, source.PageCount).ToArray(), at);
        doc.History.Push(command);
        return command.Inserted(doc);
    }

    public static PageSlot InsertBlank(PdfDoc doc, int at, double width, double height)
    {
        var slot = doc.InsertBlank(at, width, height);
        doc.History.Push(new BlankPageCommand(slot.Id, at, width, height));
        return slot;
    }
}

internal sealed class RotatePagesCommand(int[] ids, int quarterTurns) : PdfCommand
{
    internal override void Undo(PdfDoc doc) => doc.Rotate(Slots(doc), -quarterTurns);

    internal override void Redo(PdfDoc doc) => doc.Rotate(Slots(doc), quarterTurns);

    internal override bool TouchesPage(int pageId) => ids.Contains(pageId);

    private List<PageSlot> Slots(PdfDoc doc) => ids.Select(doc.SlotById).OfType<PageSlot>().ToList();
}

internal sealed class PageOrderCommand(int[] before, int[] after) : PdfCommand
{
    internal override void Undo(PdfDoc doc) => doc.SetOrder(before);

    internal override void Redo(PdfDoc doc) => doc.SetOrder(after);

    internal override bool TouchesPage(int pageId) => false;
}

internal sealed class DeletePagesCommand : PdfCommand
{
    private readonly int[] _ids;
    private readonly int[] _indices;
    private readonly int[] _stored;

    public DeletePagesCommand(PdfDoc doc, List<PageSlot> slots)
    {
        _ids = slots.Select(s => s.Id).ToArray();
        _indices = slots.Select(doc.IndexOf).ToArray();
        _stored = doc.Stash(slots);
        doc.Delete(slots);
    }

    internal override void Undo(PdfDoc doc)
    {
        for (var i = 0; i < _ids.Length; i++)
        {
            doc.Import(doc.Store, [_stored[i]], _indices[i], [_ids[i]]);
        }
    }

    internal override void Redo(PdfDoc doc) => doc.Delete(_ids.Select(doc.SlotById).OfType<PageSlot>().ToList());

    internal override bool TouchesPage(int pageId) => false;
}

internal sealed class InsertPagesCommand : PdfCommand
{
    private readonly int[] _stored;
    private readonly int _at;
    private int[] _ids;

    public InsertPagesCommand(PdfDoc doc, IntPtr source, int[] sourceIndices, int at)
    {
        _at = at;
        var slots = doc.Import(source, sourceIndices, at);
        _ids = slots.Select(s => s.Id).ToArray();
        _stored = doc.Stash(slots);
    }

    public IReadOnlyList<PageSlot> Inserted(PdfDoc doc) => _ids.Select(doc.SlotById).OfType<PageSlot>().ToList();

    internal override void Undo(PdfDoc doc) => doc.Delete(Inserted(doc));

    internal override void Redo(PdfDoc doc)
    {
        var slots = doc.Import(doc.Store, _stored, _at, _ids);
        _ids = slots.Select(s => s.Id).ToArray();
    }

    internal override bool TouchesPage(int pageId) => false;
}

internal sealed class BlankPageCommand(int id, int at, double width, double height) : PdfCommand
{
    internal override void Undo(PdfDoc doc)
    {
        if (doc.SlotById(id) is { } slot)
        {
            doc.Delete([slot]);
        }
    }

    internal override void Redo(PdfDoc doc) => doc.InsertBlank(at, width, height, id);

    internal override bool TouchesPage(int pageId) => false;
}
