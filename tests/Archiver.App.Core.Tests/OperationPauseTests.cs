using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F578: the busy button's Pause/Resume, driven by what the run reports.
public sealed class OperationPauseTests
{
    private static ProgressReport Pausable => new() { Percent = 10, CanPause = true };
    private static ProgressReport NotPausable => new() { Percent = 10 };

    [Fact]
    public void BeforeAnyReport_IsUnavailable()
    {
        var pause = new OperationPause();

        pause.IsAvailable.Should().BeFalse();
        pause.Toggle().Should().BeFalse();
        pause.Gate.IsPaused.Should().BeFalse();
    }

    [Fact]
    public void Toggle_WhileThePartCanPause_PausesThenResumes()
    {
        var pause = new OperationPause();
        pause.Report(Pausable);

        pause.Toggle().Should().BeTrue();
        pause.IsPaused.Should().BeTrue();
        pause.Gate.IsPaused.Should().BeTrue();
        pause.Toggle().Should().BeTrue();

        pause.IsPaused.Should().BeFalse();
        pause.Gate.IsPaused.Should().BeFalse();
    }

    // tar.exe, the archive helper and the PAR2 step await no gate: no button there.
    [Fact]
    public void Toggle_WhileThePartCannotPause_DoesNothing()
    {
        var pause = new OperationPause();
        pause.Report(NotPausable);

        pause.IsAvailable.Should().BeFalse();
        pause.Toggle().Should().BeFalse();
        pause.Gate.IsPaused.Should().BeFalse();
    }

    // A report from work no gate stops means the run is moving: a paused button would lie.
    [Fact]
    public void Paused_AReportThatCannotPause_ResumesTheGate()
    {
        var pause = new OperationPause();
        pause.Report(Pausable);
        pause.Toggle();

        pause.Report(NotPausable).Should().BeTrue();

        pause.IsPaused.Should().BeFalse();
        pause.Gate.IsPaused.Should().BeFalse();
        pause.IsAvailable.Should().BeFalse();
    }

    [Fact]
    public void Paused_ALateReportFromTheSamePart_StaysPaused()
    {
        var pause = new OperationPause();
        pause.Report(Pausable);
        pause.Toggle();

        pause.Report(Pausable).Should().BeFalse();

        pause.IsPaused.Should().BeTrue();
        pause.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void Report_ReturnsTrueOnlyWhenAvailabilityChanged()
    {
        var pause = new OperationPause();

        pause.Report(NotPausable).Should().BeFalse();
        pause.Report(Pausable).Should().BeTrue();
        pause.Report(Pausable).Should().BeFalse();
        pause.Report(NotPausable).Should().BeTrue();
    }
}
