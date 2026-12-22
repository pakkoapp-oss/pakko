using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.OperationUi.Protocol;
using BeginMessage = Archiver.OperationUi.Protocol.Begin;
using CompleteMessage = Archiver.OperationUi.Protocol.Complete;
using ProgressMessage = Archiver.OperationUi.Protocol.Progress;

namespace Archiver.Shell;

/// <summary>
/// <see cref="IOperationUi"/> in the WinUI operation window helper (T-F268 step 4), with
/// <paramref name="fallback"/> (the Win32 windows) whenever the helper is not there:
/// <list type="bullet">
/// <item>it cannot start, or is not ready within <see cref="ReadyTimeout"/> — the whole operation uses the fallback;</item>
/// <item>its pipe ends without <see cref="WindowClosed"/> (a crash) — a fallback session takes over the rest
/// of the operation's progress, cancel and result;</item>
/// <item>the user closed it — that is a cancel, never a failover.</item>
/// </list>
/// Conflict and password prompts are asked inside the window (step 5). A prompt still open when the
/// helper fails is asked again through the fallback; one open or raised after the user cancelled
/// gets the answer that writes nothing (Skip, no password) without asking, as the operation is ending.
/// </summary>
internal sealed class HelperOperationUi(IHelperLauncher launcher, IOperationUi fallback) : IOperationUi
{
    private static readonly ConflictDecision SafeConflict = new() { Resolution = ConflictResolution.Skip };
    private static readonly PasswordDecision SafePassword = new() { Password = null };

    private readonly IOperationUi _fallbackUi = fallback;

    /// <summary>Gate 0 measured 0.3–1.7 s from start to ready.</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a clean end waits for the helper to confirm it closed before ending it.</summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Progress is sent at most this often; the latest report wins.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// T-F356: the helper is a whole WinUI process, and most Explorer commands end before its
    /// window would show - so it starts only once the operation has run this long, or at once for
    /// a prompt or a result. Measured on 200 small files: 462 -> 370 ms, on two cores 761 -> 388 ms.
    /// </summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    // Test seam: HelperReady is read on another thread, and a test must know it was taken in.
    internal Action? HelperBecameReady { get; init; }

    // The same for WindowClosed.
    internal Action? WindowWasClosed { get; init; }

    public IOperationSession Begin(string title, ProgressStyle style, bool endsWithResult = false) =>
        endsWithResult || StartDelay <= TimeSpan.Zero
            ? StartWindow(title, style, TimeSpan.Zero, new PauseGate())
            : new DeferredOperationSession((elapsed, pause) => StartWindow(title, style, elapsed, pause), StartDelay);

    private IOperationSession StartWindow(string title, ProgressStyle style, TimeSpan elapsed, PauseGate pause)
    {
        HelperConnection connection;
        try
        {
            connection = launcher.Launch();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return _fallbackUi.Begin(title, style);
        }
        return new Session(this, connection, title, style, elapsed, pause);
    }

    public void ShowMessage(OperationMessage message) => _fallbackUi.ShowMessage(message);

    private sealed class Session : IOperationSession
    {
        private readonly HelperOperationUi _owner;
        private readonly HelperConnection _connection;
        private readonly MessageWriter _writer;
        private readonly string _title;
        private readonly ProgressStyle _style;
        private readonly CancellationTokenSource _cts = new();
        private ProgressSpeedSampler _speed = new();
        private ProgressTimeEstimate _timeLeft = new();
        private readonly Timer _readyTimer;

        // Signalled when the helper can no longer show anything: it confirmed its window closed,
        // or it failed. Complete waits on it the way MessageBoxW blocks until dismissed.
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Whether the result went out to the window; false once nothing more can be written.
        private readonly TaskCompletionSource<bool> _resultWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly Task _reading;

        // Everything below is guarded by _lock. The pump sends queued messages in order; progress
        // is coalesced into one pending slot so a slow helper never blocks the operation.
        private readonly Lock _lock = new();
        private readonly Queue<ProtocolMessage> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private ProgressMessage? _pendingProgress;
        private (string Name, int Index, int Count)? _item;
        private IOperationSession? _fallback;
        private readonly Dictionary<int, PendingConflict> _conflicts = [];
        private readonly Dictionary<int, PendingPassword> _passwords = [];
        private readonly Dictionary<int, PendingConfirm> _confirms = [];
        private int _nextRequestId;
        private bool _ready;
        private bool _cancelRequested;
        private bool _windowClosed;
        private bool _failed;
        private bool _completing;
        private bool _disposed;

        // T-F578: the run's pause; Shell owns it, the window asks (PauseRequested) and is told (PauseState).
        private readonly OperationPause _pause;

        public Session(HelperOperationUi owner, HelperConnection connection, string title, ProgressStyle style, TimeSpan elapsed, PauseGate pause)
        {
            _pause = new OperationPause(pause);
            _owner = owner;
            _connection = connection;
            // T-F642: a shared window already running answered while the launcher joined it.
            _ready = connection.Ready;
            _writer = new MessageWriter(connection.ToHelper);
            _title = title;
            _style = style;
            Progress = new HelperProgress(this);

            Enqueue(OperationWindowText.CreateHello());
            Enqueue(new BeginMessage(title, style == ProgressStyle.Percent ? ProgressKind.Percent : ProgressKind.Bytes,
                (int)Math.Min(int.MaxValue, elapsed.TotalMilliseconds)));
            // The operation's own token is not passed anywhere here: after Cancel the window still
            // has to be told to close, and its WindowClosed still has to be read.
            // T-F456: its own thread, as the pipe is synchronous and a pool thread would wait in it.
            // A task, not a bare Thread: an unexpected exception faults it as before instead of ending Shell.
            _reading = Task.Factory.StartNew(ReadFrames, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = Task.Run(PumpAsync, CancellationToken.None);
            _readyTimer = new Timer(_ => OnReadyTimeout(), null, owner.ReadyTimeout, Timeout.InfiniteTimeSpan);
        }

        public IProgress<ProgressReport>? Progress { get; }

        public CancellationToken Cancellation => _cts.Token;

        public PauseGate? Pause => _pause.Gate;

        public void BeginItem(string name, int index, int count)
        {
            IOperationSession? fallback;
            lock (_lock)
            {
                _item = (name, index, count);
                // Each archive's bytes start again from zero, which the old sampler ignores.
                _speed = new ProgressSpeedSampler();
                _timeLeft = new ProgressTimeEstimate();
                fallback = _fallback;
            }
            if (fallback is not null)
                fallback.BeginItem(name, index, count);
            else
                Enqueue(new Item(name, index, count));
        }

        public Task<ConflictDecision> AskConflictAsync(ConflictInfo info)
        {
            // Reads the existing file's size and date, so it stays outside the lock.
            AskConflict ask = OperationWindowText.CreateAskConflict(0, info);
            var pending = new PendingConflict(info, new TaskCompletionSource<ConflictDecision>(TaskCreationOptions.RunContinuationsAsynchronously));
            IOperationSession? fallback;
            lock (_lock)
            {
                fallback = _fallback;
                if (fallback is null)
                {
                    if (!CanAskLocked())
                        return Task.FromResult(SafeConflict);
                    int id = ++_nextRequestId;
                    _conflicts.Add(id, pending);
                    Enqueue(ask with { RequestId = id });
                }
            }
            return fallback is not null ? fallback.AskConflictAsync(info) : pending.Answer.Task;
        }

        public Task<PasswordDecision> AskPasswordAsync(PasswordPromptInfo info, bool canApplyToRemaining)
        {
            var pending = new PendingPassword(info, canApplyToRemaining, new TaskCompletionSource<PasswordDecision>(TaskCreationOptions.RunContinuationsAsynchronously));
            IOperationSession? fallback;
            lock (_lock)
            {
                fallback = _fallback;
                if (fallback is null)
                {
                    if (!CanAskLocked())
                        return Task.FromResult(SafePassword);
                    int id = ++_nextRequestId;
                    _passwords.Add(id, pending);
                    Enqueue(new AskPassword(id, info.ArchiveName, info.AttemptNumber, info.PreviousAttemptWasWrong, canApplyToRemaining));
                }
            }
            return fallback is not null ? fallback.AskPasswordAsync(info, canApplyToRemaining) : pending.Answer.Task;
        }

        public Task<bool> ConfirmAsync(ConfirmPrompt prompt)
        {
            var pending = new PendingConfirm(prompt, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            IOperationSession? fallback;
            lock (_lock)
            {
                fallback = _fallback;
                if (fallback is null)
                {
                    if (!CanAskLocked())
                        return Task.FromResult(false);
                    int id = ++_nextRequestId;
                    _confirms.Add(id, pending);
                    Enqueue(new AskConfirm(id, prompt.Title, prompt.Message, prompt.ConfirmLabel, prompt.DeclineLabel));
                }
            }
            return fallback is not null ? fallback.ConfirmAsync(prompt) : pending.Answer.Task;
        }

        public void Complete(OperationMessage? message)
        {
            IOperationSession? fallback;
            bool helperGone;
            bool helperStarting;
            bool dismissed;
            lock (_lock)
            {
                _completing = true;
                fallback = _fallback;
                helperGone = _failed || _windowClosed;
                helperStarting = !_ready;
                dismissed = _windowClosed && _cancelRequested;
            }

            if (fallback is not null)
            {
                fallback.Complete(message);
                return;
            }
            if (helperGone)
            {
                // Closed by the user as the operation finished, or failed before any takeover.
                ShowInFallback(message, dismissed);
                return;
            }

            if (message is null && helperStarting)
            {
                // T-F351: the helper reads nothing before it sends HelperReady, so no window is up
                // yet - a fast operation does not wait for the helper to finish starting.
                _connection.Kill();
                return;
            }

            Enqueue(new CompleteMessage(message is null ? null : ToResult(message)));
            if (message is null)
            {
                _ended.Task.Wait(_owner.CloseTimeout, CancellationToken.None);
                return;
            }

            _ended.Task.Wait(CancellationToken.None);
            bool failed;
            lock (_lock)
            {
                failed = _failed;
                dismissed = _windowClosed && _cancelRequested;
            }
            // T-F642: a window closed before the result reached it showed nobody that result.
            bool shown = !failed && _resultWritten.Task.Wait(_owner.CloseTimeout, CancellationToken.None) && _resultWritten.Task.Result;
            if (!shown)
                ShowInFallback(message, dismissed);
        }

        // Cancelled and closed, only what went wrong is still news (T-F642).
        private void ShowInFallback(OperationMessage? message, bool dismissed)
        {
            if (message is not null && !(dismissed && message.Severity == MessageSeverity.Information))
                _owner._fallbackUi.ShowMessage(message);
        }

        public void Dispose()
        {
            bool closeWindow;
            OpenPrompts open;
            lock (_lock)
            {
                if (_disposed)
                    return;
                open = TakePromptsLocked();
                // T-F351: before HelperReady there is no window to close; the helper is ended below.
                closeWindow = !_completing && !_failed && !_windowClosed && _ready;
                _completing = true;
                _pause.Release();
            }
            AnswerSafely(open);

            // Disposed without Complete: the operation was cancelled or threw; the window goes away.
            if (closeWindow)
            {
                Enqueue(new CompleteMessage(null));
                _ended.Task.Wait(_owner.CloseTimeout, CancellationToken.None);
            }

            IOperationSession? fallback;
            lock (_lock)
            {
                _disposed = true;
                fallback = _fallback;
            }
            _signal.Release();
            _readyTimer.Dispose();
            // Never waits for the reader: a blocked anonymous-pipe read may not wake on dispose,
            // but it does end once the helper is gone.
            _connection.Kill();
            _connection.Dispose();
            fallback?.Dispose();
            _cts.Dispose();
        }

        // Must hold _lock. No helper to ask and no fallback yet: failed while completing, cancelled
        // by the user, or ending.
        private bool CanAskLocked() => !_failed && !_cancelRequested && !_windowClosed && !_disposed;

        // Must hold _lock. Whoever takes a prompt out of the maps is the one who completes it.
        private OpenPrompts TakePromptsLocked()
        {
            var open = new OpenPrompts([.. _conflicts.Values], [.. _passwords.Values], [.. _confirms.Values]);
            _conflicts.Clear();
            _passwords.Clear();
            _confirms.Clear();
            return open;
        }

        private static void AnswerSafely(OpenPrompts open)
        {
            foreach (PendingConflict conflict in open.Conflicts)
                conflict.Answer.TrySetResult(SafeConflict);
            foreach (PendingPassword password in open.Passwords)
                password.Answer.TrySetResult(SafePassword);
            // T-F217: nobody left to ask means no — a suspected bomb is never extracted by default.
            foreach (PendingConfirm confirm in open.Confirms)
                confirm.Answer.TrySetResult(false);
        }

        // Off the calling thread: Fail runs on the pipe reader and the ready timer, and a Win32
        // dialog blocks its caller until dismissed.
        private static void AskAgain(OpenPrompts open, IOperationSession fallback)
        {
            foreach (PendingConfirm confirm in open.Confirms)
                _ = Task.Run(() => ForwardAsync(() => fallback.ConfirmAsync(confirm.Prompt), confirm.Answer), CancellationToken.None);
            foreach (PendingConflict conflict in open.Conflicts)
                _ = Task.Run(() => ForwardAsync(() => fallback.AskConflictAsync(conflict.Info), conflict.Answer), CancellationToken.None);
            foreach (PendingPassword password in open.Passwords)
                _ = Task.Run(() => ForwardAsync(() => fallback.AskPasswordAsync(password.Info, password.CanApplyToRemaining), password.Answer), CancellationToken.None);
        }

        private static async Task ForwardAsync<T>(Func<Task<T>> ask, TaskCompletionSource<T> answer)
        {
            try
            {
                answer.TrySetResult(await ask().ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                // The operation awaits this prompt; it gets the fallback's own failure.
                answer.TrySetException(ex);
            }
        }

        private void OnConflictAnswer(ConflictAnswer answer)
        {
            PendingConflict? pending;
            lock (_lock)
                _conflicts.Remove(answer.RequestId, out pending);
            pending?.Answer.TrySetResult(new ConflictDecision
            {
                // The helper is a separate process: anything but these two never overwrites.
                Resolution = answer.Choice switch
                {
                    ConflictChoice.Overwrite => ConflictResolution.Overwrite,
                    ConflictChoice.Rename => ConflictResolution.Rename,
                    _ => ConflictResolution.Skip,
                },
                ApplyToAll = answer.ApplyToAll,
            });
        }

        private void OnConfirmAnswer(ConfirmAnswer answer)
        {
            PendingConfirm? pending;
            lock (_lock)
                _confirms.Remove(answer.RequestId, out pending);
            pending?.Answer.TrySetResult(answer.Confirmed);
        }

        private void OnPasswordAnswer(PasswordAnswer answer)
        {
            PendingPassword? pending;
            lock (_lock)
                _passwords.Remove(answer.RequestId, out pending);
            pending?.Answer.TrySetResult(new PasswordDecision
            {
                Password = answer.Password,
                ApplyToRemaining = answer.ApplyToRemaining && pending.CanApplyToRemaining,
            });
        }

        // Cancel or X in the window, while it ran: the operation is ending, so an open prompt and
        // any later one are answered without asking.
        private void OnCancelRequested()
        {
            OpenPrompts open;
            lock (_lock)
            {
                _cancelRequested = true;
                open = TakePromptsLocked();
            }
            // T-F638: not here: the run would go on in Cancel, on the thread that reads the window, and wait for that thread.
            // The cancel first: a run that gets the answer before it goes on to write.
            _ = Task.Run(() =>
            {
                try
                {
                    CancelOperation();
                }
                finally
                {
                    AnswerSafely(open);
                }
            }, CancellationToken.None);
        }

        // The window asks for a state; it is told the state the run is in, taken or not.
        private void OnPauseRequested(PauseRequested request)
        {
            lock (_lock)
            {
                if (_failed || _completing || _windowClosed || _disposed)
                    return;
                bool wasPaused = _pause.IsPaused;
                _pause.Request(request.Pause);
                QueuePauseStateLocked(wasPaused);
            }
            _signal.Release();
        }

        // Must hold _lock. The paused time counts neither toward the speed nor the time left: both
        // start again on resume, as in the App.
        private void QueuePauseStateLocked(bool wasPaused)
        {
            if (wasPaused && !_pause.IsPaused)
            {
                _speed = _speed.AfterPause();
                _timeLeft = new ProgressTimeEstimate();
            }
            _queue.Enqueue(new PauseState(_pause.IsAvailable, _pause.IsPaused));
        }

        private void Enqueue(ProtocolMessage message)
        {
            lock (_lock)
            {
                if (_failed || _disposed)
                    return;
                if (_pendingProgress is { } progress)
                {
                    _queue.Enqueue(progress);
                    _pendingProgress = null;
                }
                _queue.Enqueue(message);
            }
            _signal.Release();
        }

        private void Report(ProgressReport report)
        {
            IOperationSession? fallback;
            bool signal;
            lock (_lock)
            {
                fallback = _fallback;
                if (fallback is null)
                {
                    if (_failed || _completing || _windowClosed || _disposed)
                        return;
                    string status = _style == ProgressStyle.Percent
                        ? $"{report.Percent}%"
                        : ProgressText.FormatStatus(report, _speed, _timeLeft);
                    signal = _pendingProgress is null;
                    _pendingProgress = new ProgressMessage(report.Percent, report.CurrentFile, status);
                    bool wasPaused = _pause.IsPaused;
                    if (_pause.Report(report))
                    {
                        QueuePauseStateLocked(wasPaused);
                        signal = true;
                    }
                    if (!signal)
                        return;
                }
            }

            if (fallback is not null)
                fallback.Progress?.Report(report);
            else
                _signal.Release();
        }

        // What waits to be written; null when nothing will be written any more.
        private List<ProtocolMessage>? TakeBatch()
        {
            lock (_lock)
            {
                if (_failed)
                    return null;
                List<ProtocolMessage> batch = [.. _queue];
                _queue.Clear();
                if (_pendingProgress is { } progress)
                {
                    batch.Add(progress);
                    _pendingProgress = null;
                }
                return batch.Count == 0 && _disposed ? null : batch;
            }
        }

        private async Task PumpAsync()
        {
            try
            {
                while (true)
                {
                    await _signal.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    if (TakeBatch() is not { } batch)
                        return;

                    foreach (ProtocolMessage message in batch)
                    {
                        await _writer.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
                        if (message is CompleteMessage)
                            _resultWritten.TrySetResult(true);
                    }
                    if (batch.Count > 0 && batch[^1] is ProgressMessage)
                        await Task.Delay(_owner.ProgressInterval, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _resultWritten.TrySetResult(false);
                // T-F642: the window may have said Cancel and closed just before; the reader still has that to read, and
                // it fails the session itself when it reads nothing of the kind.
                await Task.WhenAny(_reading, Task.Delay(_owner.CloseTimeout, CancellationToken.None)).ConfigureAwait(false);
                Fail();
            }
            finally
            {
                _resultWritten.TrySetResult(false);
            }
        }

        private void ReadFrames()
        {
            try
            {
                while (FrameCodec.Read(_connection.FromHelper) is { } message)
                {
                    switch (message)
                    {
                        case HelperReady ready when ready.ProtocolVersion == FrameCodec.ProtocolVersion:
                            lock (_lock)
                                _ready = true;
                            _owner.HelperBecameReady?.Invoke();
                            break;

                        case HelperReady:
                            Fail();
                            return;

                        // T-F642: a shared window just started, full already: this run goes on in the Win32 windows.
                        case Refused:
                            Fail();
                            return;

                        case CancelRequested:
                            OnCancelRequested();
                            break;

                        case PauseRequested request:
                            OnPauseRequested(request);
                            break;

                        case ConflictAnswer answer:
                            OnConflictAnswer(answer);
                            break;

                        case PasswordAnswer answer:
                            OnPasswordAnswer(answer);
                            break;

                        case ConfirmAnswer answer:
                            OnConfirmAnswer(answer);
                            break;

                        case WindowClosed:
                            OpenPrompts open;
                            lock (_lock)
                            {
                                _windowClosed = true;
                                _pause.Release();
                                open = TakePromptsLocked();
                            }
                            AnswerSafely(open);
                            _ended.TrySetResult();
                            _owner.WindowWasClosed?.Invoke();
                            return;
                    }
                }
            }
            catch (Exception ex) when (ex is ProtocolException or IOException or ObjectDisposedException)
            {
                // Garbage or a broken pipe: the same as a crash below.
            }
            Fail();
        }

        private void OnReadyTimeout()
        {
            bool ready;
            lock (_lock)
                ready = _ready;
            if (!ready)
                Fail();
        }

        // The helper is gone without closing its window. A fallback session carries the operation on
        // unless it is already ending; an open prompt is asked again there, never decided for the user.
        private void Fail()
        {
            OpenPrompts open;
            IOperationSession? takeover;
            lock (_lock)
            {
                if (_failed || _windowClosed || _disposed)
                    return;
                _failed = true;
                // The fallback's dialog has no Resume: a paused run would wait for ever.
                _pause.Release();
                open = TakePromptsLocked();
                _queue.Clear();
                _pendingProgress = null;
                // A cancelled run winding down shows nothing more: no fallback dialog takes it over.
                if (!_completing && !_cancelRequested)
                {
                    // Set up completely before it is published: a BeginItem racing this must not
                    // be overwritten by the replay of the archive it replaced.
                    IOperationSession fallback = _owner._fallbackUi.Begin(_title, _style);
                    fallback.Cancellation.Register(CancelOperation);
                    if (_item is { } item)
                        fallback.BeginItem(item.Name, item.Index, item.Count);
                    _fallback = fallback;
                }
                takeover = _fallback;
            }

            if (takeover is not null)
                AskAgain(open, takeover);
            else
                AnswerSafely(open);
            _signal.Release();
            _connection.Kill();
            _ended.TrySetResult();
        }

        private void CancelOperation()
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

        private static ResultText ToResult(OperationMessage message) => new(
            message.Severity switch
            {
                MessageSeverity.Error => ResultSeverity.Error,
                MessageSeverity.Warning => ResultSeverity.Warning,
                _ => ResultSeverity.Information,
            },
            message.Title,
            message.Text,
            message.Preformatted);

        private sealed record PendingConflict(ConflictInfo Info, TaskCompletionSource<ConflictDecision> Answer);

        private sealed record PendingPassword(PasswordPromptInfo Info, bool CanApplyToRemaining, TaskCompletionSource<PasswordDecision> Answer);

        private sealed record PendingConfirm(ConfirmPrompt Prompt, TaskCompletionSource<bool> Answer);

        private sealed record OpenPrompts(PendingConflict[] Conflicts, PendingPassword[] Passwords, PendingConfirm[] Confirms);

        private sealed class HelperProgress(Session session) : IProgress<ProgressReport>
        {
            public void Report(ProgressReport value) => session.Report(value);
        }
    }
}
