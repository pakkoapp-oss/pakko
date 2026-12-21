using System.Diagnostics;
using Archiver.Core.Models;

namespace Archiver.Shell;

/// <summary>
/// T-F356: an operation's window that is not started until it is needed — after
/// <paramref name="delay"/>, or at once for a prompt or a result. A fast clean operation ends
/// before that and never starts the window at all. Until then the archive name and the latest
/// progress are kept and handed over, so a window started late opens on the current state.
/// <paramref name="start"/> gets the time the operation has already run, and the run's pause gate,
/// which exists from the start because the run's options take it (T-F578).
/// </summary>
internal sealed class DeferredOperationSession : IOperationSession
{
    private readonly Func<TimeSpan, PauseGate, IOperationSession> _start;
    private readonly Stopwatch _running = Stopwatch.StartNew();
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _timer;
    private readonly DeferredProgress _progress;

    // Guards everything below. The window starts outside it (T-F642: joining the shared window waits for
    // its answer, and a report must not wait for that); it is published inside it, after the state kept so
    // far, so nothing reaches the window before that state has.
    private readonly Lock _lock = new();
    private IOperationSession? _window;
    private Task<IOperationSession>? _starting;
    private bool _disposed;
    private (string Name, int Index, int Count)? _item;
    private ProgressReport? _latest;
    private bool _ended;

    public DeferredOperationSession(Func<TimeSpan, PauseGate, IOperationSession> start, TimeSpan delay)
    {
        _start = start;
        _progress = new DeferredProgress(this);
        _timer = new Timer(_ => StartUnlessEnded(), null, delay, Timeout.InfiniteTimeSpan);
    }

    public IProgress<ProgressReport>? Progress => _progress;

    public CancellationToken Cancellation => _cts.Token;

    // Nothing pauses it before the window starts: the window is what has the button.
    public PauseGate Pause { get; } = new();

    public void BeginItem(string name, int index, int count)
    {
        lock (_lock)
        {
            _item = (name, index, count);
            // The next archive's bytes start again from zero.
            _latest = null;
            _window?.BeginItem(name, index, count);
        }
    }

    public Task<ConflictDecision> AskConflictAsync(ConflictInfo info) => Window().AskConflictAsync(info);

    public Task<PasswordDecision> AskPasswordAsync(PasswordPromptInfo info, bool canApplyToRemaining) =>
        Window().AskPasswordAsync(info, canApplyToRemaining);

    public Task<bool> ConfirmAsync(ConfirmPrompt prompt) => Window().ConfirmAsync(prompt);

    public void Complete(OperationMessage? message)
    {
        IOperationSession? window;
        if (message is null)
        {
            lock (_lock)
            {
                _ended = true;
                window = _window;
            }
        }
        else
        {
            window = Window();
        }
        // Outside the lock: showing a result waits until the user closes it.
        window?.Complete(message);
    }

    public void Dispose()
    {
        IOperationSession? window;
        lock (_lock)
        {
            _ended = true;
            _disposed = true;
            window = _window;
        }
        _timer.Dispose();
        window?.Dispose();
        _cts.Dispose();
    }

    private void StartUnlessEnded() => _ = Start(unlessEnded: true);

    private IOperationSession Window() => Start(unlessEnded: false)!;

    // One start at a time: whoever comes while it runs waits for that window.
    private IOperationSession? Start(bool unlessEnded)
    {
        TaskCompletionSource<IOperationSession>? mine = null;
        Task<IOperationSession> starting;
        TimeSpan elapsed;
        lock (_lock)
        {
            if (_window is not null)
                return _window;
            if (unlessEnded && _ended)
                return null;
            if (_starting is null)
            {
                mine = new TaskCompletionSource<IOperationSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                _starting = mine.Task;
            }
            starting = _starting;
            elapsed = _running.Elapsed;
        }
        if (mine is null)
            return starting.GetAwaiter().GetResult();

        IOperationSession window;
        try
        {
            window = _start(elapsed, Pause);
        }
        catch (Exception ex)
        {
            // Not expected (HelperOperationUi falls back instead of throwing); a waiter gets the same failure.
            lock (_lock)
                _starting = null;
            mine.SetException(ex);
            throw;
        }

        bool late;
        lock (_lock)
        {
            window.Cancellation.Register(Cancel);
            if (_item is { } item)
                window.BeginItem(item.Name, item.Index, item.Count);
            if (_latest is { } report)
                window.Progress?.Report(report);
            _window = window;
            late = _disposed;
        }
        mine.SetResult(window);
        // The run ended while its window started: nobody else will end that window.
        if (late)
            window.Dispose();
        return window;
    }

    private void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The session already ended.
        }
    }

    private void Report(ProgressReport report)
    {
        lock (_lock)
        {
            if (_window is null)
                _latest = report;
            else
                _window.Progress?.Report(report);
        }
    }

    private sealed class DeferredProgress(DeferredOperationSession session) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => session.Report(value);
    }
}
