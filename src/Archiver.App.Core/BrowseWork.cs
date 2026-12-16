namespace Archiver.App.Core;

/// <summary>
/// T-F199 step 6: counts browse work that runs without <c>IsBusy</c> (listing, nested drill-in,
/// preview). "Close archive" stays off while any is in flight, or the work would finish into a
/// closed browser (fill the index, push a nested level) after the user left; so does every other
/// operation the browser starts (T-F611).
/// </summary>
public sealed class BrowseWork
{
    private int _count;

    /// <summary>Raised when <see cref="InFlight"/> flips.</summary>
    public event Action? Changed;

    /// <summary>True while at least one scope is open.</summary>
    public bool InFlight => _count > 0;

    /// <summary>
    /// T-F611: whether an operation may start in the browser - none while a run is busy, and none while
    /// browse work is in flight, whose end would write its status over the run's.
    /// </summary>
    public bool AllowsOperation(bool isBusy) => !isBusy && !InFlight;

    /// <summary>Starts a unit of work; dispose the result when it ends.</summary>
    public IDisposable Begin()
    {
        if (++_count == 1)
            Changed?.Invoke();
        return new Scope(this);
    }

    private void End()
    {
        if (--_count == 0)
            Changed?.Invoke();
    }

    private sealed class Scope(BrowseWork owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.End();
        }
    }
}
