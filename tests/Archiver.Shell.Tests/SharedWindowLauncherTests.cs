using System.Diagnostics;
using Archiver.OperationUi.Protocol;
using Archiver.Shell;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Shell.Tests;

// T-F642 step 4: Shell joins the one shared window, starts it when there is none, and falls back to the operation's
// own window, over a real named pipe and a real start mutex.
public sealed class SharedWindowLauncherTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _pipe = "Pakko.Test.Launcher." + Guid.NewGuid().ToString("N");
    private readonly string _mutex = @"Local\Pakko.Test.Launcher." + Guid.NewGuid().ToString("N");
    private readonly FakeHelper _ownWindow = new();
    private readonly List<IDisposable> _owned = [];
    private int _starts;

    public void Dispose()
    {
        foreach (IDisposable item in _owned)
            item.Dispose();
        _ownWindow.Dispose();
    }

    private FakeSharedWindow Window(Func<int, ProtocolMessage?>? answer = null, bool exitAfterRefusing = false, TimeSpan uiStartsAfter = default)
    {
        var window = FakeSharedWindow.Start(_pipe, answer, exitAfterRefusing, uiStartsAfter);
        _owned.Add(window);
        return window;
    }

    private SharedWindowLauncher Launcher(Func<IStartedWindow>? start = null, Func<SafePipeHandle, bool>? isWindow = null,
        TimeSpan? handshake = null, TimeSpan? startMutex = null) => new(
        _pipe,
        _mutex,
        () =>
        {
            Interlocked.Increment(ref _starts);
            return (start ?? StartFake)();
        },
        isWindow ?? (_ => true),
        _ownWindow)
    {
        StartMutexTimeout = startMutex ?? TimeSpan.FromMilliseconds(500),
        BusyTimeout = TimeSpan.FromMilliseconds(500),
        StartedConnectTimeout = TimeSpan.FromSeconds(2),
        // Long enough for a loaded machine; the test of a window that never answers sets its own.
        HandshakeTimeout = handshake ?? TimeSpan.FromSeconds(5),
    };

    // Shells that race for one window wait for each other as long as the product lets them: with a shorter limit a loaded
    // runner sent five of eight to their own windows.
    private static readonly TimeSpan ProductStartMutexTimeout = TimeSpan.FromSeconds(4);

    private StartedFake StartFake()
    {
        Window();
        return new StartedFake(() => false);
    }

    private HelperConnection Own(HelperConnection connection)
    {
        _owned.Add(connection);
        return connection;
    }

    // Each Shell is a process; here Launch blocks its thread, and several on the thread pool starved the fake window's
    // server of the threads it accepts them on (a 4-core runner: three of five got no instance in time).
    private static Task<HelperConnection> LaunchAsAProcessOfItsOwn(SharedWindowLauncher launcher) =>
        Task.Factory.StartNew(launcher.Launch, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static async Task Within(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > Wait)
                throw new TimeoutException("The condition never held.");
            await Task.Delay(10);
        }
    }

    // --- Happy path ---

    [Fact]
    public void ARunningWindow_IsJoined_ReadyAtOnce_NothingStarted()
    {
        FakeSharedWindow window = Window();

        HelperConnection connection = Own(Launcher().Launch());

        connection.Ready.Should().BeTrue();
        _starts.Should().Be(0);
        _ownWindow.Launches.Should().Be(0);
        window.Locked(l => l.UnfinishedCount).Should().Be(1);
    }

    [Fact]
    public void NoWindow_StartsOne_AndJoinsIt_ItsAnswerLeftToTheSession()
    {
        HelperConnection connection = Own(Launcher().Launch());

        _starts.Should().Be(1);
        connection.Ready.Should().BeFalse("the operation does not wait for WinUI to start; the session reads HelperReady");
        FrameCodec.Read(connection.FromHelper).Should().Be(new HelperReady(FrameCodec.ProtocolVersion));
        _ownWindow.Launches.Should().Be(0);
    }

    // --- Error path: each step falls back to the own window, bounded in time ---

    [Fact]
    public void AFullWindow_GivesTheOwnWindow()
    {
        Window(_ => new Refused(RefusalReason.Full));

        Own(Launcher().Launch());

        _ownWindow.Launches.Should().Be(1);
        _starts.Should().Be(0);
    }

    [Fact]
    public void AClosingWindow_GivesOneNewWindow()
    {
        FakeSharedWindow closing = Window(_ => new Refused(RefusalReason.Closing), exitAfterRefusing: true);

        HelperConnection connection = Own(Launcher(start: () =>
        {
            closing.Dispose();
            return StartFake();
        }).Launch());

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(0);
        FrameCodec.Read(connection.FromHelper).Should().Be(new HelperReady(FrameCodec.ProtocolVersion));
    }

    // As SharedWindowApp exits: a Shell taken in just before gets the end of its connection, no Refused.
    [Fact]
    public void AWindowGoneWithoutAnAnswer_GivesOneNewWindow()
    {
        FakeSharedWindow? leaving = null;
        leaving = Window(_ =>
        {
            leaving!.Dispose();
            return null;
        });

        HelperConnection connection = Own(Launcher().Launch());

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(0);
        FrameCodec.Read(connection.FromHelper).Should().Be(new HelperReady(FrameCodec.ProtocolVersion));
    }

    // Cancel all was chosen there: it waits for its last rows and keeps the name, so a new window could not start.
    [Fact]
    public void AWindowClosingAllButStillListening_GivesTheOwnWindow()
    {
        Window(_ => new Refused(RefusalReason.Closing));

        Own(Launcher().Launch());

        _ownWindow.Launches.Should().Be(1);
        _starts.Should().Be(0);
    }

    [Fact]
    public void AWindowThatNeverAnswers_GivesTheOwnWindow_AfterTheHandshakeTimeout()
    {
        Window(_ => null);
        var took = Stopwatch.StartNew();

        Own(Launcher(handshake: TimeSpan.FromMilliseconds(500)).Launch());

        _ownWindow.Launches.Should().Be(1);
        took.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void AStartedWindowThatExitsAtOnce_IsStartedOnceMore_ThenTheOwnWindow()
    {
        var took = Stopwatch.StartNew();

        Own(Launcher(start: () => new StartedFake(() => true)).Launch());

        _starts.Should().Be(2);
        _ownWindow.Launches.Should().Be(1);
        took.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "an exited window is not waited for");
    }

    [Fact]
    public void AStartedWindowWithoutAPipe_GivesTheOwnWindow_AfterTheConnectTimeout()
    {
        var took = Stopwatch.StartNew();

        Own(Launcher(start: () => new StartedFake(() => false)).Launch());

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(1);
        took.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AStartThatThrows_GivesTheOwnWindow()
    {
        Own(Launcher(start: () => throw new System.ComponentModel.Win32Exception(2)).Launch());

        _ownWindow.Launches.Should().Be(1);
    }

    // --- Security & boundary ---

    [Fact]
    public async Task APipeServedByAnotherProgram_GetsNotAByte_AndNothingIsStarted()
    {
        FakeSharedWindow squatter = Window(_ => null);

        // Refused only once the squatter has taken the connection, so its read sees how the connection ends: a client
        // gone before the accept is dropped unread, which would make this test see nothing either way.
        Own(Launcher(isWindow: _ =>
        {
            SpinWait.SpinUntil(() => squatter.Connections == 1, Wait);
            return false;
        }).Launch());

        _ownWindow.Launches.Should().Be(1);
        _starts.Should().Be(0, "a program holding the name keeps it: a new window could not get it");
        await Within(() => squatter.Received.Count > 0);
        squatter.Received.Should().Equal((1, (ProtocolMessage?)null));
    }

    [Fact]
    public void TheServerCheck_SeesTheWindowsProgram()
    {
        Window();
        string? seen = null;

        Own(Launcher(isWindow: pipe =>
        {
            seen = PipePeer.ServerImage(pipe);
            return true;
        }).Launch());

        seen.Should().Be(Environment.ProcessPath);
    }

    // --- Concurrency & recovery ---

    [Fact]
    public async Task EightShellsWithoutAWindow_StartExactlyOne_AndAllJoinIt()
    {
        FakeSharedWindow? started = null;
        Func<IStartedWindow> start = () =>
        {
            // A loaded machine: the Shell that starts the window holds the mutex this long.
            Task.Delay(TimeSpan.FromMilliseconds(700)).Wait();
            started = Window();
            return new StartedFake(() => false);
        };

        HelperConnection[] connections = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => LaunchAsAProcessOfItsOwn(Launcher(start: start, startMutex: ProductStartMutexTimeout))));
        foreach (HelperConnection connection in connections)
            Own(connection);

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(0);
        await Within(() => started!.Locked(l => l.UnfinishedCount) == 8);
    }

    // WinUI may take seconds to start on a cold machine: the Shells that come meanwhile wait for the same window, and none
    // of them holds the start mutex while it waits for its answer.
    [Fact]
    public async Task FiveShellsWhileTheWindowStartsSlowly_AllJoinIt()
    {
        FakeSharedWindow? started = null;
        Func<IStartedWindow> start = () =>
        {
            started = Window(uiStartsAfter: TimeSpan.FromSeconds(1.5));
            return new StartedFake(() => false);
        };

        HelperConnection[] connections = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => LaunchAsAProcessOfItsOwn(Launcher(start: start, startMutex: ProductStartMutexTimeout))));
        foreach (HelperConnection connection in connections)
            Own(connection);

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(0);
        await Within(() => started!.Locked(l => l.UnfinishedCount) == 5);
    }

    [Fact]
    public void TheTimeLimits_LetEveryShellWaitAsLongAsTheOneThatStartedTheWindow()
    {
        var launcher = new SharedWindowLauncher(_pipe, _mutex, StartFake, _ => true, _ownWindow);

        launcher.HandshakeTimeout.Should().BeGreaterThanOrEqualTo(new HelperOperationUi(launcher, new Win32OperationUi()).ReadyTimeout);
        launcher.StartMutexTimeout.Should().BeGreaterThan(launcher.StartedConnectTimeout);
    }

    [Fact]
    public async Task AnAbandonedStartMutex_IsTakenOver()
    {
        var holder = new Thread(() =>
        {
            var mutex = new Mutex(initiallyOwned: false, _mutex);
            mutex.WaitOne();
            // Ends without releasing it: a Shell that died while starting the window.
        });
        holder.Start();
        holder.Join();

        HelperConnection connection = Own(await Task.Run(() => Launcher().Launch()));

        _starts.Should().Be(1);
        _ownWindow.Launches.Should().Be(0);
        connection.Ready.Should().BeFalse();
    }

    [Fact]
    public async Task AStartMutexHeldTooLong_GivesTheOwnWindow()
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: false, _mutex);
            mutex.WaitOne();
            held.Set();
            release.Wait(Wait);
            mutex.ReleaseMutex();
        });
        holder.Start();
        held.Wait(Wait);

        try
        {
            Own(await Task.Run(() => Launcher().Launch()));
        }
        finally
        {
            release.Set();
            holder.Join();
        }

        _ownWindow.Launches.Should().Be(1);
        _starts.Should().Be(0);
    }

    [Fact]
    public async Task KillingOneRowsConnection_EndsOnlyThatRow_NotTheWindow()
    {
        FakeSharedWindow window = Window();
        HelperConnection first = Own(Launcher().Launch());
        HelperConnection second = Own(Launcher().Launch());
        await Within(() => window.Locked(l => l.UnfinishedCount) == 2);

        first.Kill();

        await Within(() => window.Locked(l => l.UnfinishedCount) == 1);
        await new MessageWriter(second.ToHelper).WriteAsync(new Begin("b", ProgressKind.Bytes), CancellationToken.None);
        await Within(() => window.Received.Any(r => r.Message is Begin));
        window.Locked(l => l.UnfinishedCount).Should().Be(1);
    }
}
