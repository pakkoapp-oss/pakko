using System.Collections.Concurrent;
using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Archiver.Shell;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Shell.Tests;

// T-F642: plays the shared window over its real named pipe: the window's own server and row model
// (OperationListModel), driven on one lock as the window's UI thread drives them. What it decides is sent and its
// connections ended exactly as SharedWindowApp does; the tests read the rows.
internal sealed class FakeSharedWindow : IDisposable
{
    private readonly Lock _lock = new();
    private readonly SharedWindowServer _server;
    private readonly ConcurrentQueue<(int Id, ProtocolMessage? Message)> _received = new();

    private readonly bool _exitAfterRefusing;
    private readonly Task _uiRuns;

    private FakeSharedWindow(string pipeName, Func<int, ProtocolMessage?>? answer, bool exitAfterRefusing, TimeSpan uiStartsAfter)
    {
        _uiRuns = Task.Delay(uiStartsAfter);
        _exitAfterRefusing = exitAfterRefusing;
        _server = SharedWindowServer.Start(pipeName, _ => true, id => OnConnected(id, answer), OnReceived);
    }

    public OperationListModel List { get; } = new();

    /// <summary>Each row shows as soon as its Begin arrives, as if the host's show timer had run.</summary>
    public bool ShowAtOnce { get; set; }

    /// <summary>Each row is cancelled the moment it connects, before its Begin.</summary>
    public bool CancelOnConnect { get; set; }

    /// <summary>Messages from every Shell, in the order the server reported them.</summary>
    public IReadOnlyCollection<(int Id, ProtocolMessage? Message)> Received => _received;

    private int _connections;

    public int Connections => Volatile.Read(ref _connections);

    private int _lastConnected;

    /// <summary>The newest connection's row; a test that connects one Shell at a time reads its own here.</summary>
    public int LastConnected => Volatile.Read(ref _lastConnected);

    /// <summary>A window that runs its row model; <paramref name="answer"/> replaces its handshake (Refused, silence).</summary>
    /// <param name="exitAfterRefusing">As SharedWindowApp on its way out: it takes no more Shells once it refused one.</param>
    /// <param name="uiStartsAfter">Its pipe is there at once, but it answers nobody before this: WinUI starting.</param>
    public static FakeSharedWindow Start(string pipeName, Func<int, ProtocolMessage?>? answer = null, bool exitAfterRefusing = false,
        TimeSpan uiStartsAfter = default) =>
        new(pipeName, answer, exitAfterRefusing, uiStartsAfter);

    public T Locked<T>(Func<OperationListModel, T> read)
    {
        lock (_lock)
            return read(List);
    }

    /// <summary>What a person does in a row, as SharedOperationWindow reports it.</summary>
    public void Act(int id, RowAction action)
    {
        lock (_lock)
            Execute(List.Act(id, action));
    }

    public void ShowDelayElapsed(int id)
    {
        lock (_lock)
            Execute(List.ShowDelayElapsed(id));
    }

    public void CloseAll(bool confirm)
    {
        lock (_lock)
        {
            ListUpdate update = List.CloseAll();
            Execute(update);
            if (update.Command == ListCommand.AskCloseAll && confirm)
                Execute(List.ConfirmCloseAll());
        }
    }

    public void Dispose() => _server.Dispose();

    private void OnConnected(int id, Func<int, ProtocolMessage?>? answer)
    {
        Interlocked.Increment(ref _connections);
        Volatile.Write(ref _lastConnected, id);
        if (_uiRuns.IsCompleted)
            Answer(id, answer);
        else
            _ = _uiRuns.ContinueWith(_ => Answer(id, answer), TaskScheduler.Default);
    }

    private void Answer(int id, Func<int, ProtocolMessage?>? answer)
    {
        lock (_lock)
        {
            if (answer is null)
            {
                Execute(List.Connect(id));
                if (CancelOnConnect)
                    Execute(List.CloseRow(id));
                return;
            }
            if (answer(id) is { } message)
            {
                _server.Send(id, message);
                if (message is Refused)
                {
                    _server.End(id);
                    if (_exitAfterRefusing)
                        _server.StopAccepting();
                }
            }
        }
    }

    private void OnReceived(int id, ProtocolMessage? message)
    {
        _received.Enqueue((id, message));
        lock (_lock)
        {
            if (message is null)
            {
                Execute(List.Disconnected(id));
                return;
            }
            Execute(List.Receive(id, message));
            if (message is Begin && ShowAtOnce)
                Execute(List.ShowDelayElapsed(id));
        }
    }

    private void Execute(ListUpdate update)
    {
        foreach (Outgoing outgoing in update.Send)
            _server.Send(outgoing.Row, outgoing.Message);
        foreach (int id in update.EndConnections)
            _server.End(id);
    }
}

/// <summary>What the launcher gets back from starting a window: whether it already exited, nothing to dispose.</summary>
internal sealed class StartedFake(Func<bool> hasExited) : IStartedWindow
{
    public bool WaitForExit(TimeSpan timeout) => SpinWait.SpinUntil(hasExited, timeout);

    public void Dispose()
    {
        // The test owns the fake window; the launcher only lets go of its handle.
    }
}

/// <summary>
/// The product's launcher for a test that expects its Shells to join the window (T-F663). The fake window and every
/// Shell share this process's thread pool, so a loaded runner can hold the window's answer past the product's limits,
/// and the Shell then rightly takes its own window. A test of a limit passes its own.
/// </summary>
internal static class PatientLauncher
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static SharedWindowLauncher Create(string pipeName, string startMutexName, Func<IStartedWindow> startWindow, IHelperLauncher ownWindow,
        Func<SafePipeHandle, bool>? isWindow = null, TimeSpan? handshake = null, TimeSpan? startMutex = null) =>
        new(pipeName, startMutexName, startWindow, isWindow ?? (_ => true), ownWindow)
        {
            StartMutexTimeout = startMutex ?? Limit,
            BusyTimeout = Limit,
            StartedConnectTimeout = TimeSpan.FromSeconds(2),
            HandshakeTimeout = handshake ?? Limit,
        };
}
