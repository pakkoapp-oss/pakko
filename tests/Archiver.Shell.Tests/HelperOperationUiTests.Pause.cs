using Archiver.Core.Models;
using Archiver.OperationUi.Protocol;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

// T-F578: Shell owns the run's pause; the window asks for a state and shows the one Shell sends back.
public sealed partial class HelperOperationUiTests
{
    private static readonly ProgressReport Pausable = new() { Percent = 10, CanPause = true };
    private static readonly ProgressReport NotPausable = new() { Percent = 10 };

    // --- Happy path ---

    [Fact]
    public async Task APausableReport_TellsTheWindowPauseIsAvailable()
    {
        using IOperationSession session = await BeginReadyAsync();

        session.Progress!.Report(Pausable);

        (await _helper.ReadUntilAsync<PauseState>()).Should().Be(new PauseState(Available: true, Paused: false));
    }

    [Fact]
    public async Task PauseRequested_PausesTheRunsGate_AndAnswersWithTheState()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(Pausable);
        await _helper.ReadUntilAsync<PauseState>();

        await _helper.SendAsync(new PauseRequested(Pause: true));

        (await _helper.ReadUntilAsync<PauseState>()).Should().Be(new PauseState(true, true));
        session.Pause!.IsPaused.Should().BeTrue();

        await _helper.SendAsync(new PauseRequested(Pause: false));

        (await _helper.ReadUntilAsync<PauseState>()).Should().Be(new PauseState(true, false));
        session.Pause.IsPaused.Should().BeFalse();
    }

    // The window started late (T-F356) pauses the same gate the run took at its start.
    [Fact]
    public async Task ADeferredWindow_PausesTheGateTheRunTookAtItsStart()
    {
        using IOperationSession session = CreateDeferredUi(TimeSpan.FromMilliseconds(100)).Begin("Extracting: a.zip", ProgressStyle.Bytes);
        PauseGate gate = session.Pause!;
        session.Progress!.Report(Pausable);
        await WaitUntilAsync(() => _helper.Launches == 1);
        await _helper.ReadUntilAsync<Begin>();
        await _helper.SendReadyAsync();
        await _helper.ReadUntilAsync<PauseState>();

        await _helper.SendAsync(new PauseRequested(Pause: true));
        await _helper.ReadUntilAsync<PauseState>();

        gate.IsPaused.Should().BeTrue();
    }

    // --- Misuse ---

    // A request the run cannot take (it moved to work no gate stops) changes nothing, and the
    // window is told so: it must not show "Paused" over a moving run.
    [Fact]
    public async Task PauseRequested_WhileTheRunCannotPause_IsRefusedWithTheState()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(NotPausable);

        await _helper.SendAsync(new PauseRequested(Pause: true));

        (await _helper.ReadUntilAsync<PauseState>()).Should().Be(new PauseState(false, false));
        session.Pause!.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task Paused_AReportThatCannotPause_ResumesAndTellsTheWindow()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(Pausable);
        await _helper.ReadUntilAsync<PauseState>();
        await _helper.SendAsync(new PauseRequested(Pause: true));
        await _helper.ReadUntilAsync<PauseState>();

        session.Progress.Report(NotPausable);

        session.Pause!.IsPaused.Should().BeFalse();
        (await _helper.ReadUntilAsync<PauseState>()).Should().Be(new PauseState(false, false));
    }

    // --- Interaction: the window that could resume the run is gone ---

    [Fact]
    public async Task HelperCrashWhilePaused_ResumesTheRun()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(Pausable);
        await _helper.SendAsync(new PauseRequested(Pause: true));
        await WaitUntilAsync(() => session.Pause!.IsPaused);

        _helper.Crash();
        await WaitUntilTakenOverAsync();

        session.Pause!.IsPaused.Should().BeFalse();
        session.Progress.Report(Pausable);
        session.Pause.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task WindowClosedWhilePaused_ResumesTheRun()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(Pausable);
        await _helper.SendAsync(new PauseRequested(Pause: true));
        await WaitUntilAsync(() => session.Pause!.IsPaused);

        await _helper.SendAsync(new WindowClosed());

        await WaitUntilAsync(() => !session.Pause!.IsPaused);
        session.Pause!.IsPaused.Should().BeFalse();
    }

    // Cancel while paused ends the run as Cancel does now: the gate wakes on the token.
    [Fact]
    public async Task CancelWhilePaused_CancelsTheRun()
    {
        using IOperationSession session = await BeginReadyAsync();
        session.Progress!.Report(Pausable);
        await _helper.SendAsync(new PauseRequested(Pause: true));
        await WaitUntilAsync(() => session.Pause!.IsPaused);

        await _helper.SendAsync(new CancelRequested());

        await WaitUntilAsync(() => session.Cancellation.IsCancellationRequested);
        session.Cancellation.IsCancellationRequested.Should().BeTrue();
    }
}
