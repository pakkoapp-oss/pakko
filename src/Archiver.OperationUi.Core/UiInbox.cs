namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642: holds what the shared window's pipe reports until the window's UI thread exists. The pipe is created in
/// <c>Main</c>, before WinUI starts, so a Shell can connect before there is anyone to hand its messages to; once
/// attached, each item goes to <c>deliver</c> in the order it was posted. <c>deliver</c> only queues work on the UI
/// thread: it runs under this inbox's lock.
/// </summary>
public sealed class UiInbox<T>
{
    private readonly Lock _lock = new();
    // Grows only while WinUI starts (well under a second), from at most MostRows Shells.
    private readonly Queue<T> _waiting = new();
    private Action<T>? _deliver;

    public void Post(T item)
    {
        lock (_lock)
        {
            if (_deliver is null)
                _waiting.Enqueue(item);
            else
                _deliver(item);
        }
    }

    /// <summary>Delivers what waited, then every later item as it comes. Once only.</summary>
    public void Attach(Action<T> deliver)
    {
        lock (_lock)
        {
            if (_deliver is not null)
                throw new InvalidOperationException("The inbox is already attached.");
            while (_waiting.TryDequeue(out T? item))
                deliver(item);
            _deliver = deliver;
        }
    }
}
