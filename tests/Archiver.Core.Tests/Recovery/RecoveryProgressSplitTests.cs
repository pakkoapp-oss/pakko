using Archiver.Core.Models;
using Archiver.Core.Recovery;
using FluentAssertions;

namespace Archiver.Core.Tests.Recovery;

public sealed class RecoveryProgressSplitTests
{
    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // T-F578: the archive part keeps the engine's CanPause; the PAR2 part awaits no gate, so Pause
    // turns off there.
    [Fact]
    public void Reports_KeepTheEnginesCanPauseAndTurnItOffForRecoveryData()
    {
        var reports = new List<ProgressReport>();
        var split = new RecoveryProgressSplit(new SynchronousProgress(reports.Add), recoveryPercent: 5);

        split.Archive!.Report(new ProgressReport { Percent = 50, CanPause = true });
        split.Recovery(0.5);
        split.Complete();

        reports.Select(r => r.CanPause).Should().Equal(true, false, false);
    }

    // T-F590: the PAR2 phase shows the moment it starts, not when its first percent changes: for
    // about 10 s of a 4 GiB set the status kept the archive's last speed.
    [Fact]
    public void FirstRecoveryReport_ShowsThePhaseAtOnce_AtTheSamePercent()
    {
        var reports = new List<ProgressReport>();
        var split = new RecoveryProgressSplit(new SynchronousProgress(reports.Add), recoveryPercent: 5);

        split.Archive!.Report(new ProgressReport { Percent = 100, BytesTransferred = 10, TotalBytes = 10, Phase = ProgressPhase.Transferring });
        split.Recovery(0);
        split.Recovery(0.001);

        reports.Should().HaveCount(2);
        reports[1].Phase.Should().Be(ProgressPhase.CreatingRecoveryData);
        reports[1].Percent.Should().Be(reports[0].Percent);
        reports[1].BytesTransferred.Should().Be(0, "the archive's bytes and speed are no longer the work in progress");
    }
}
