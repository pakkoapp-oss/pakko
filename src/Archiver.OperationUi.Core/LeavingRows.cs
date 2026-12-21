namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642, plan C: a row of the stack that ended clean while the pointer is over the window stays where it is, so the
/// rows under it do not move under a click already aimed at one of them (a Close could land on another row's
/// Overwrite). It goes once the pointer leaves the window, or <see cref="HoldAtMost"/> later at most. One operation
/// alone is never held: nothing else can move under the pointer. Driven on the window's UI thread.
/// </summary>
public sealed class LeavingRows
{
    public static readonly TimeSpan HoldAtMost = TimeSpan.FromSeconds(3);

    private readonly List<int> _held = [];

    public IReadOnlyList<int> Held => _held;

    /// <summary>
    /// A row ended clean. True when it is held in place; false when it goes now. Rows held before stay held either way:
    /// only <see cref="PointerMoved"/> and <see cref="Release"/> hand them back.
    /// </summary>
    public bool Leave(int id, bool stacked, bool pointerInside)
    {
        if (!stacked || !pointerInside)
            return false;
        _held.Add(id);
        return true;
    }

    /// <summary>The rows that go now: every held one once the pointer is outside.</summary>
    public IReadOnlyList<int> PointerMoved(bool inside) => inside ? [] : Release();

    /// <summary>The time limit, or the window emptied: every held row goes.</summary>
    public IReadOnlyList<int> Release()
    {
        int[] released = [.. _held];
        _held.Clear();
        return released;
    }
}
