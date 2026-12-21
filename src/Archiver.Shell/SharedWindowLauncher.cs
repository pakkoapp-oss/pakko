using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using Archiver.OperationUi.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Shell;

/// <summary>A started shared window process, as far as the Shell that started it needs to know.</summary>
internal interface IStartedWindow : IDisposable
{
    /// <summary>Waits for its end, <paramref name="timeout"/> at most; true when it has exited.</summary>
    bool WaitForExit(TimeSpan timeout);
}

/// <summary>
/// T-F642: the operation's row in the one shared operation window, joined over its named pipe, started when there is
/// none. Falls back to the operation's own window (<paramref name="ownWindow"/>, T-F268), whose own failure is the Win32
/// windows', so the order is shared window, own window, Win32 (decision 5):
/// <list type="bullet">
/// <item>the pipe's server must be Archiver.OperationUi.exe from this Shell's folder (decision 3): any other program of
/// the same user may hold the name (DECISIONS, step 0) and gets not a byte;</item>
/// <item>a window that is full gets the own window; one that is closing, one new window;</item>
/// <item>every wait is bounded, and only the exceptions <see cref="HelperOperationUi"/> catches leave
/// <see cref="Launch"/>.</item>
/// </list>
/// Synchronous on purpose: the start mutex is a Win32 mutex, owned by the thread that waited for it.
/// </summary>
internal sealed partial class SharedWindowLauncher(
    string pipeName,
    string startMutexName,
    Func<IStartedWindow> startWindow,
    Func<SafePipeHandle, bool> isWindow,
    IHelperLauncher ownWindow) : IHelperLauncher
{
    /// <summary>
    /// Another Shell starting the window holds the mutex for milliseconds, <see cref="StartedConnectTimeout"/> at most
    /// (the window makes its pipe first thing), and never while it waits for the window's answer.
    /// </summary>
    public TimeSpan StartMutexTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>From starting the window to its pipe: an AOT exe's Main, before WinUI.</summary>
    public TimeSpan StartedConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Every instance of a running window's pipe taken: one is free again within milliseconds.</summary>
    public TimeSpan BusyTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A running window answers a new row on its UI thread, within milliseconds; one another Shell just started, once
    /// WinUI runs, so as long as that Shell waits itself (<see cref="HelperOperationUi.ReadyTimeout"/>).
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ConnectStep = TimeSpan.FromMilliseconds(50);
    private const int ErrorFileNotFound = 2;

    /// <summary>The real one: the name from this process's culture, user, session and integrity level.</summary>
    public static IHelperLauncher ForThisProcess(IHelperLauncher ownWindow)
    {
        string culture = CultureInfo.CurrentUICulture.Name;
        string exe = Path.Combine(AppContext.BaseDirectory, HelperProcessLauncher.ExeName);
        string pipeName;
        string startMutexName;
        try
        {
            pipeName = SharedWindowName.ForThisProcess(culture);
            startMutexName = SharedWindowName.StartMutexForThisProcess(culture);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or SecurityException)
        {
            // This process's token could not be read: no name to meet at, so the operation's own window.
            return ownWindow;
        }
        return new SharedWindowLauncher(
            pipeName,
            startMutexName,
            () => StartProcess(exe, culture),
            pipe => PipePeer.IsProgram(PipePeer.ServerImage(pipe), exe),
            ownWindow);
    }

    public HelperConnection Launch()
    {
        HelperConnection? shared = null;
        try
        {
            shared = JoinOrStart();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException
            or Win32Exception or ProtocolException or WaitHandleCannotBeOpenedException)
        {
            // The shared window is not there for this operation; its own window is.
        }
        return shared ?? ownWindow.Launch();
    }

    private HelperConnection? JoinOrStart()
    {
        switch (TryConnect())
        {
            case Connected { Pipe: var pipe }:
                Joined joined = Handshake(pipe);
                if (joined.Connection is not null || joined.Refusal != RefusalReason.Closing)
                    return joined.Connection;
                // Closing, or gone without an answer: it is on its way out; one new window takes this row.
                break;
            case NotOurs or Busy:
                return null;
        }
        return StartAndConnect();
    }

    private HelperConnection? StartAndConnect()
    {
        // Outside the mutex: a window another Shell just started may take seconds to answer, and the others wait for it.
        if (JoinableOrStarted() is not var (pipe, started))
            return null;
        return started
            ? new HelperConnection(pipe, pipe, pipe.Dispose) { Ready = false }
            : Handshake(pipe).Connection;
    }

    private (NamedPipeClientStream Pipe, bool Started)? JoinableOrStarted()
    {
        using var mutex = new Mutex(initiallyOwned: false, startMutexName);
        bool owned;
        try
        {
            owned = mutex.WaitOne(StartMutexTimeout);
        }
        catch (AbandonedMutexException)
        {
            // A Shell ended while starting the window: the mutex is ours now, and what it guarded is checked again below.
            owned = true;
        }
        if (!owned)
            return null;

        try
        {
            // Another Shell may have started it while this one waited.
            switch (TryConnect())
            {
                case Connected { Pipe: var pipe }:
                    return (pipe, Started: false);
                case NotOurs or Busy:
                    return null;
            }

            return WaitForPipe() is { } connected ? (connected, Started: true) : null;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    // The new window makes its pipe in Main; its HelperReady comes once WinUI runs, read by the session as the own
    // window's is, so the operation does not wait for WinUI to start.
    private NamedPipeClientStream? WaitForPipe()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        IStartedWindow started = startWindow();
        bool restarted = false;
        try
        {
            while (true)
            {
                switch (TryConnect())
                {
                    case Connected { Pipe: var pipe }:
                        return pipe;
                    case NotOurs:
                        return null;
                }
                if (waited.Elapsed >= StartedConnectTimeout)
                    return null;
                // It exits at once when the name is taken: by a window on its way out (closing, or between two of
                // its instances). Once more, then the own window.
                if (started.WaitForExit(ConnectStep))
                {
                    if (restarted)
                        return null;
                    restarted = true;
                    started.Dispose();
                    started = startWindow();
                }
            }
        }
        finally
        {
            started.Dispose();
        }
    }

    // One attempt: a pipe that is not there means no window, at once. Only a busy one is waited for (decision 5):
    // every instance taken for a moment, between the window taking one Shell and listening for the next.
    private Attempt TryConnect()
    {
        uint busyWait = (uint)Math.Max(1, BusyTimeout.TotalMilliseconds);
        if (!WaitNamedPipeW(@"\\.\pipe\" + pipeName, busyWait))
            return Marshal.GetLastPInvokeError() == ErrorFileNotFound ? new NotThere() : new Busy();

        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            // Another Shell may take the instance just found: that is busy again, waited for the same.
            pipe.Connect((int)busyWait);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            pipe.Dispose();
            return new Busy();
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        if (!isWindow(pipe.SafePipeHandle))
        {
            pipe.Dispose();
            return new NotOurs();
        }
        if (ServerProcessId(pipe.SafePipeHandle) is { } id)
            _ = AllowSetForegroundWindow((int)id);
        return new Connected(pipe);
    }

    private Joined Handshake(NamedPipeClientStream pipe)
    {
        ProtocolMessage? answer;
        try
        {
            using var timeout = new CancellationTokenSource(HandshakeTimeout);
            answer = FrameCodec.ReadAsync(pipe, timeout.Token).GetAwaiter().GetResult();
        }
        catch (IOException)
        {
            // Broken before an answer: the same as its end below.
            answer = null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProtocolException)
        {
            pipe.Dispose();
            return new Joined(null, null);
        }

        switch (answer)
        {
            case HelperReady ready when ready.ProtocolVersion == FrameCodec.ProtocolVersion:
                return new Joined(new HelperConnection(pipe, pipe, pipe.Dispose) { Ready = true }, null);
            case null:
                // The window exited with this row's connection taken but not looked at yet.
                pipe.Dispose();
                return new Joined(null, RefusalReason.Closing);
            case Refused refused:
                pipe.Dispose();
                return new Joined(null, refused.Reason);
            default:
                pipe.Dispose();
                return new Joined(null, null);
        }
    }

    private static HandleListProcess StartProcess(string exe, string culture)
    {
        // No handle inherited: it may start while tar.exe's pipes are inheritable (T-F356).
        var process = HandleListProcess.Start(exe, ["--serve", "--culture", culture], []);
        _ = AllowSetForegroundWindow(process.Id);
        return process;
    }

    private static uint? ServerProcessId(SafePipeHandle pipe) =>
        GetNamedPipeServerProcessId(pipe, out uint id) ? id : null;

    private abstract record Attempt;

    private sealed record Connected(NamedPipeClientStream Pipe) : Attempt;

    private sealed record NotThere : Attempt;

    /// <summary>There, but no instance came free in time: the own window rather than a second shared one.</summary>
    private sealed record Busy : Attempt;

    /// <summary>The name is held by a program that is not Pakko's window: starting one would not get it.</summary>
    private sealed record NotOurs : Attempt;

    private sealed record Joined(HelperConnection? Connection, RefusalReason? Refusal);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipeW(string name, uint timeout);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
