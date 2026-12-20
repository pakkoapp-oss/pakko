using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.Models;

// T-F578: the gate a run's byte loops await. No test here waits on a clock: a waiter is seen by
// the gate's own count, and a resumed one by its task.
public sealed class PauseGateTests
{
    [Fact]
    public void WaitAsync_NotPaused_CompletesAtOnce()
    {
        var gate = new PauseGate();

        gate.WaitAsync(CancellationToken.None).AsTask().IsCompletedSuccessfully.Should().BeTrue();
        gate.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task WaitAsync_Paused_WaitsUntilResumed()
    {
        var gate = new PauseGate();
        gate.Pause();

        Task waiting = gate.WaitAsync(CancellationToken.None).AsTask();

        gate.IsPaused.Should().BeTrue();
        waiting.IsCompleted.Should().BeFalse();
        gate.WaitingCount.Should().Be(1);
        gate.Resume();
        await waiting;
        gate.WaitingCount.Should().Be(0);
        gate.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task WaitAsync_CancelledWhilePaused_Throws()
    {
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task waiting = gate.WaitAsync(cts.Token).AsTask();
        await cts.CancelAsync();

        await waiting.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        gate.WaitingCount.Should().Be(0);
        gate.IsPaused.Should().BeTrue("a cancel ends the run, it does not resume the gate");
    }

    [Fact]
    public async Task WaitAsync_TokenAlreadyCancelled_ThrowsEvenWhenNotPaused()
    {
        var gate = new PauseGate();

        await gate.Invoking(g => g.WaitAsync(new CancellationToken(canceled: true)).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();
    }

    // Resume is pressed on the App's UI thread: the waiters must not continue inline on it, or the
    // whole run's next chunk would run there.
    [Fact]
    public async Task Resume_DoesNotRunTheWaitersOnTheResumingThread()
    {
        var gate = new PauseGate();
        gate.Pause();
        int resumingThread = 0;
        int continuedOn = 0;
        var waiter = Task.Run(async () =>
        {
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            continuedOn = Environment.CurrentManagedThreadId;
        });
        await WaitForWaitersAsync(gate, 1);

        var resumer = new Thread(() =>
        {
            resumingThread = Environment.CurrentManagedThreadId;
            gate.Resume();
            Thread.SpinWait(1); // the waiter, were it inline, would have run before Resume returned
        });
        resumer.Start();
        resumer.Join();
        await waiter;

        continuedOn.Should().NotBe(resumingThread);
    }

    [Fact]
    public void PauseAndResume_Repeated_AreIdempotent()
    {
        var gate = new PauseGate();

        gate.Resume();
        gate.Pause();
        gate.Pause();
        gate.IsPaused.Should().BeTrue();
        gate.Resume();
        gate.Resume();

        gate.IsPaused.Should().BeFalse();
        gate.WaitAsync(CancellationToken.None).AsTask().IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Pause_AfterResume_ParksNewWaitersAgain()
    {
        var gate = new PauseGate();
        gate.Pause();
        gate.Resume();
        gate.Pause();

        Task waiting = gate.WaitAsync(CancellationToken.None).AsTask();

        waiting.IsCompleted.Should().BeFalse();
        gate.Resume();
        await waiting;
    }

    // The run's loops park on their own threads; a deadline only stops a broken gate hanging the suite.
    // ZIP's Test reads synchronously on a pool thread (T-F279), so it waits without await.
    [Fact]
    public async Task Wait_Paused_BlocksUntilResumed()
    {
        var gate = new PauseGate();
        gate.Pause();

        Task waiter = Task.Factory.StartNew(() => gate.Wait(CancellationToken.None), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await WaitForWaitersAsync(gate, 1);

        waiter.IsCompleted.Should().BeFalse();
        gate.Resume();
        await waiter;
        gate.WaitingCount.Should().Be(0);
    }

    [Fact]
    public async Task Wait_CancelledWhilePaused_Throws()
    {
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task waiter = Task.Factory.StartNew(() => gate.Wait(cts.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await WaitForWaitersAsync(gate, 1);
        await cts.CancelAsync();

        await waiter.Invoking(w => w).Should().ThrowAsync<OperationCanceledException>();
        gate.WaitingCount.Should().Be(0);
    }

    // T-F638: Explorer's window is read on the thread that cancels, and the App cancels on the UI thread: the
    // run's whole clean-up ran there, and in Explorer it waited for that same thread.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitAsync_TheRunGoesOn_OffTheThreadThatCancelsOrResumes(bool cancel)
    {
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();
        int wentOnOn = 0;
        async Task RunAsync()
        {
            try
            {
                await gate.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel)
            {
                // the cancelled run's clean-up starts here
            }
            wentOnOn = Environment.CurrentManagedThreadId;
        }
        Task run = RunAsync();
        int caller = 0;

        // A thread of its own: no pool thread can have its number while it lives.
        await Task.Factory.StartNew(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            if (cancel)
                cts.Cancel();
            else
                gate.Resume();
            run.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        wentOnOn.Should().NotBe(0).And.NotBe(caller);
    }

    [Fact]
    public void Wait_NotPaused_ReturnsAtOnce()
    {
        var gate = new PauseGate();

        gate.Wait(CancellationToken.None);

        gate.WaitingCount.Should().Be(0);
    }

    internal static async Task WaitForWaitersAsync(PauseGate gate, int count)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (gate.WaitingCount < count)
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }
}
