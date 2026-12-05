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
}
