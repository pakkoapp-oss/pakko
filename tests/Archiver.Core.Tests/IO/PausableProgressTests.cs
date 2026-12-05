using Archiver.Core.IO;
using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

public sealed class PausableProgressTests
{
    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // T-F578: at 100 % only the central directory, the rename and the summary are left; no gate
    // stops them, so Pause turns off there.
    [Theory]
    [InlineData(0, ProgressPhase.Transferring, true)]
    [InlineData(99, ProgressPhase.Transferring, true)]
    [InlineData(100, ProgressPhase.Transferring, false)]
    [InlineData(40, ProgressPhase.CheckingArchive, false)]
    public void Report_OffersPauseOnlyWhileBytesAreStillToMove(int percent, ProgressPhase phase, bool canPause)
    {
        var reports = new List<ProgressReport>();
        IProgress<ProgressReport> sut = PausableProgress.For(new PauseGate(), new SynchronousProgress(reports.Add))!;

        sut.Report(new ProgressReport { Percent = percent, Phase = phase });

        reports.Should().ContainSingle().Which.CanPause.Should().Be(canPause);
    }
}
