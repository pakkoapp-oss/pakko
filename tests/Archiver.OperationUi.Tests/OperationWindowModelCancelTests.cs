using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// After Cancel the window stays up and says the run is cancelling until Shell has wound it down: a
// large run takes seconds to stop and clean up, and a window gone at once looked like nothing more
// was happening. Closing it again still closes it at once.
public sealed class OperationWindowModelCancelTests
{
    private static readonly AskConflict Conflict = new(1, @"D:\звіт.pdf", "1 МБ", "2 МБ", IncomingIsNewer: true);
    private static readonly ResultText Done = new(ResultSeverity.Information, "Стиснення", "Готово");

    private static OperationWindowModel Shown(params ProtocolMessage[] then)
    {
        var model = new OperationWindowModel();
        model.Receive(new Hello(FrameCodec.ProtocolVersion, "uk-UA", RightToLeft: false, new Dictionary<string, string>
        {
            [WindowStrings.Cancel] = "Скасувати",
            [WindowStrings.Cancelling] = "Скасування...",
            [WindowStrings.Pause] = "Пауза",
            [WindowStrings.Resume] = "Продовжити",
            [WindowStrings.Paused] = "Призупинено",
        }));
        model.Receive(new Begin("Стиснення", ProgressKind.Bytes));
        model.ShowDelayElapsed();
        foreach (ProtocolMessage m in then)
            model.Receive(m);
        return model;
    }

    private static OperationWindowModel Cancelling(params ProtocolMessage[] before)
    {
        OperationWindowModel model = Shown(before);
        model.UserClosed();
        return model;
    }

    // --- Happy path ---

    [Fact]
    public void Cancel_AsksShellToCancelAndStaysUp()
    {
        OperationWindowModel model = Shown(new Progress(40, "a.txt", "40%"));

        WindowUpdate update = model.UserClosed();

        update.Command.Should().Be(WindowCommand.Refresh);
        update.Send.Should().Equal(new CancelRequested());
        model.Phase.Should().Be(WindowPhase.Cancelling);
        model.IsVisible.Should().BeTrue();
        model.Status.Should().Be("Скасування...");
        model.CurrentFile.Should().BeNull();
        model.Percent.Should().Be(40);
        model.CanCancel.Should().BeFalse();
    }

    [Fact]
    public void Running_CanCancel()
    {
        Shown().CanCancel.Should().BeTrue();
    }

    [Fact]
    public void Cancelling_ClosesWhenShellEndsTheRun()
    {
        OperationWindowModel model = Cancelling();

        WindowUpdate update = model.Receive(new Complete(null));

        update.Command.Should().Be(WindowCommand.Close);
        update.Send.Should().Equal(new WindowClosed());
        model.Phase.Should().Be(WindowPhase.Closed);
    }

    // Cancel came after the run had already finished: what it did is shown, as Shell sent it.
    [Fact]
    public void Cancelling_ShowsTheResultOfARunThatFinishedFirst()
    {
        OperationWindowModel model = Cancelling();

        model.Receive(new Complete(Done)).Command.Should().Be(WindowCommand.Refresh);

        model.Phase.Should().Be(WindowPhase.Result);
        model.Result.Should().Be(Done);
    }

    // --- Security & boundary ---

    [Fact]
    public void Cancelling_ShowsNoPauseAndClearsTheTaskbar()
    {
        OperationWindowModel model = Cancelling(new PauseState(Available: true, Paused: true));

        model.IsPaused.Should().BeFalse();
        model.CanTogglePause.Should().BeFalse();
        model.Status.Should().Be("Скасування...");
        model.IndicatorState.Should().Be(TaskbarProgressState.None);
        model.IndicatorPercent.Should().Be(0);
        model.TogglePause().Should().Be(WindowUpdate.Nothing);
    }

    [Fact]
    public void Cancelling_IgnoresWhatTheRunStillReports()
    {
        OperationWindowModel model = Cancelling(new Progress(40, "a.txt", "40%"));

        model.Receive(new Progress(90, "b.txt", "90%")).Should().Be(WindowUpdate.Nothing);
        model.Receive(new Item("b.zip", 2, 3)).Should().Be(WindowUpdate.Nothing);
        model.Receive(new PauseState(Available: true, Paused: true)).Should().Be(WindowUpdate.Nothing);
        model.Receive(Conflict).Should().Be(WindowUpdate.Nothing);

        model.Percent.Should().Be(40);
        model.CurrentFile.Should().BeNull();
        model.ItemLine.Should().BeNull();
        model.IsPaused.Should().BeFalse();
        model.Prompt.Should().BeNull();
        model.Status.Should().Be("Скасування...");
    }

    // --- Misuse & fool ---

    // A wind-down that never ends (a stalled read) must not leave a window nobody can close.
    [Fact]
    public void CloseAgain_WhileCancelling_ClosesAtOnceWithoutASecondCancel()
    {
        WindowUpdate update = Cancelling().UserClosed();

        update.Command.Should().Be(WindowCommand.Close);
        update.Send.Should().Equal(new WindowClosed());
    }

    [Fact]
    public void EscapeAgain_WhileCancelling_ClosesAtOnce()
    {
        WindowUpdate update = Cancelling().Escape(applyToAllChecked: true);

        update.Command.Should().Be(WindowCommand.Close);
        update.Send.Should().Equal(new WindowClosed());
    }

    // Shell answers an open prompt itself once it is told to cancel; the window drops it.
    [Fact]
    public void Cancel_DuringAPrompt_DropsThePrompt()
    {
        OperationWindowModel model = Shown(Conflict);

        WindowUpdate update = model.UserClosed();

        update.Send.Should().Equal(new CancelRequested());
        model.Prompt.Should().BeNull();
        model.Phase.Should().Be(WindowPhase.Cancelling);
    }

    // --- Error path ---

    [Fact]
    public void ShellGone_WhileCancelling_Closes()
    {
        WindowUpdate update = Cancelling().ShellDisconnected();

        update.Command.Should().Be(WindowCommand.Close);
        update.Send.Should().BeEmpty();
    }
}
