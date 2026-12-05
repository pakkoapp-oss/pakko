using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F578: the window shows the pause state Shell sends and only asks for a change.
public sealed class OperationWindowModelPauseTests
{
    private static OperationWindowModel Running(params ProtocolMessage[] then)
    {
        var model = new OperationWindowModel();
        model.Receive(new Hello(FrameCodec.ProtocolVersion, "en-US", RightToLeft: false, new Dictionary<string, string>
        {
            [WindowStrings.Pause] = "Pause",
            [WindowStrings.Resume] = "Resume",
            [WindowStrings.Paused] = "Paused",
        }));
        model.Receive(new Begin("Extracting", ProgressKind.Bytes));
        foreach (ProtocolMessage m in then)
            model.Receive(m);
        return model;
    }

    // --- Happy path ---

    [Fact]
    public void BeforeAnyState_NoButton()
    {
        OperationWindowModel model = Running(new Progress(10, null, "10%"));

        model.CanTogglePause.Should().BeFalse();
        model.TogglePause().Should().Be(WindowUpdate.Nothing);
    }

    [Fact]
    public void Available_ShowsPause()
    {
        OperationWindowModel model = Running(new PauseState(Available: true, Paused: false));

        model.CanTogglePause.Should().BeTrue();
        model.PauseLabel.Should().Be("Pause");
        model.IndicatorState.Should().Be(TaskbarProgressState.Normal);
    }

    [Fact]
    public void Paused_ShowsResume_YellowAndThePausedLine()
    {
        OperationWindowModel model = Running(new Progress(40, "a.txt", "40% · 4 GB of 10 GB"), new PauseState(Available: true, Paused: true));

        model.PauseLabel.Should().Be("Resume");
        model.IndicatorState.Should().Be(TaskbarProgressState.Paused);
        model.Status.Should().Be("40% · 4 GB of 10 GB  ·  Paused");
    }

    // The window asks; Shell, which owns the gate, answers with the state.
    [Fact]
    public void Toggle_AsksForTheOtherState_AndChangesNothingItself()
    {
        OperationWindowModel model = Running(new PauseState(Available: true, Paused: false));

        WindowUpdate update = model.TogglePause();

        update.Send.Should().Equal(new PauseRequested(Pause: true));
        model.IsPaused.Should().BeFalse();
        model.PauseLabel.Should().Be("Pause");
    }

    [Fact]
    public void Toggle_WhilePaused_AsksToResume()
    {
        OperationWindowModel model = Running(new PauseState(Available: true, Paused: true));

        model.TogglePause().Send.Should().Equal(new PauseRequested(Pause: false));
    }

    [Fact]
    public void Resumed_DropsThePausedLine()
    {
        OperationWindowModel model = Running(new Progress(40, null, "40%"), new PauseState(true, true), new PauseState(true, false));

        model.Status.Should().Be("40%");
        model.IndicatorState.Should().Be(TaskbarProgressState.Normal);
    }

    // --- Misuse ---

    // Shell turned Pause off (the run moved to work no gate stops): the button goes.
    [Fact]
    public void Unavailable_HidesTheButton()
    {
        OperationWindowModel model = Running(new PauseState(true, false), new PauseState(false, false));

        model.CanTogglePause.Should().BeFalse();
        model.TogglePause().Should().Be(WindowUpdate.Nothing);
    }

    [Fact]
    public void PauseState_BeforeBegin_IsIgnored()
    {
        var model = new OperationWindowModel();

        model.Receive(new PauseState(true, true)).Should().Be(WindowUpdate.Nothing);

        model.IsPaused.Should().BeFalse();
    }

    // --- Interaction ---

    // Cancel while paused ends the run as Cancel does now: Shell's token wakes the gate.
    [Fact]
    public void Cancel_WhilePaused_SendsCancel()
    {
        OperationWindowModel model = Running(new PauseState(true, true));

        WindowUpdate update = model.UserClosed();

        update.Command.Should().Be(WindowCommand.Close);
        update.Send.Should().Equal(new CancelRequested(), new WindowClosed());
    }

    [Fact]
    public void Result_WhilePaused_ShowsTheResultNotPaused()
    {
        OperationWindowModel model = Running(new PauseState(true, true),
            new Complete(new ResultText(ResultSeverity.Information, "Done", "ok")));

        model.CanTogglePause.Should().BeFalse();
        model.IndicatorState.Should().Be(TaskbarProgressState.None);
    }

    [Fact]
    public void Prompt_WhilePaused_StaysYellow_AndThePromptFirst()
    {
        OperationWindowModel model = Running(new PauseState(true, true),
            new AskConfirm(1, "Bomb?", "Big", "Extract", "Skip"));

        model.IndicatorState.Should().Be(TaskbarProgressState.Paused);
        model.Prompt.Should().NotBeNull();
    }
}
