namespace Archiver.Core.Models;

/// <summary>
/// T-F578: pauses a running operation where it moves bytes. The caller (the App's Pause button) calls
/// <see cref="Pause"/> and <see cref="Resume"/>; the engine's byte loops await the gate between
/// chunks. Cancel still ends a paused run: a waiter wakes on its token. Only the engines that report
/// <see cref="ProgressReport.CanPause"/> await it.
/// </summary>
public sealed class PauseGate
{
    private readonly Lock _lock = new();
    private volatile TaskCompletionSource? _resumed;
    private int _waiting;

    /// <summary>True between <see cref="Pause"/> and <see cref="Resume"/>.</summary>
    public bool IsPaused => _resumed is not null;

    /// <summary>The loops stop at their next chunk; calling it again changes nothing.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            // Continuations off the resuming thread: Resume comes from the UI thread, and a waiter
            // run inline there would move the run's next chunk onto it.
            _resumed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>The loops go on; calling it when not paused changes nothing.</summary>
    public void Resume()
    {
        TaskCompletionSource? resumed;
        lock (_lock)
        {
            resumed = _resumed;
            _resumed = null;
        }
        resumed?.TrySetResult();
    }

    /// <summary>How many loops are parked now; for tests, which must not wait on a clock.</summary>
    internal int WaitingCount => Volatile.Read(ref _waiting);

    /// <summary>
    /// The synchronous <see cref="WaitAsync"/>, for a loop that reads synchronously (ZIP's Test, T-F279,
    /// on a pool thread or on each of its readers' threads, T-F609): blocks that thread while paused,
    /// returns on resume, throws on the token.
    /// </summary>
    internal void Wait(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_resumed is not { } resumed)
            return;
        Interlocked.Increment(ref _waiting);
        try
        {
            resumed.Task.Wait(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>Completes at once when not paused (one volatile read); otherwise on resume, or throws on the token.</summary>
    internal ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource? resumed = _resumed;
        return resumed is null ? ValueTask.CompletedTask : WaitForResumeAsync(resumed.Task, cancellationToken);
    }

    private async ValueTask WaitForResumeAsync(Task resumed, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            // T-F638: off the cancelling thread too, as Resume does above. A plain WaitAsync ends on the thread
            // that cancels: the App's UI thread, or the one Explorer's window is read on.
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (cancellationToken.UnsafeRegister(static (state, token) => ((TaskCompletionSource)state!).TrySetCanceled(token), cancelled).ConfigureAwait(false))
                await (await Task.WhenAny(resumed, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}
