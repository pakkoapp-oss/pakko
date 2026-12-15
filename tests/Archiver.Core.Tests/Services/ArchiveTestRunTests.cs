using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F603: the test before the commit shows on the one bar; whether the busy button offers Pause
// follows the test's own reports, even while the bar does not move.
public sealed class ArchiveTestRunTests
{
    private static readonly ArchiveOptions OneArchive = new()
    {
        SourcePaths = ["a.txt"],
        DestinationFolder = "out",
        ArchiveName = "made",
        Format = ArchiveContainerFormat.Zip,
        TestArchive = true,
    };

    [Fact]
    public async Task TestAsync_TestOffersPauseWithoutMovingTheBar_TheBarSaysSo()
    {
        var tester = new ReportingTester(
            new ProgressReport { Percent = 0, CanPause = true },
            new ProgressReport { Percent = 0, CanPause = false });
        var progress = new RecordingProgress();
        var run = new ArchiveTestRun(tester, OneArchive, progress);

        await run.TestAsync("made.tmp", "made.zip", password: null, CancellationToken.None);

        progress.Reports.Select(r => (r.Phase, r.Percent, r.CanPause)).Should().Equal(
            (ProgressPhase.TestingArchive, 66, false),
            (ProgressPhase.TestingArchive, 66, true),
            (ProgressPhase.TestingArchive, 66, false));
    }

    [Fact]
    public async Task TestAsync_SameReportTwice_SendsItOnce()
    {
        var tester = new ReportingTester(
            new ProgressReport { Percent = 30, CanPause = true },
            new ProgressReport { Percent = 30, CanPause = true });
        var progress = new RecordingProgress();
        var run = new ArchiveTestRun(tester, OneArchive, progress);

        await run.TestAsync("made.tmp", "made.zip", password: null, CancellationToken.None);

        progress.Reports.Select(r => (r.Percent, r.CanPause)).Should().Equal((66, false), (76, true));
    }

    private sealed class ReportingTester(params ProgressReport[] reports) : IExtractionRouter
    {
        public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null,
            Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null, bool verifyRecoveryData = false,
            Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
        {
            foreach (ProgressReport report in reports)
                progress?.Report(report);
            return Task.FromResult(new ArchiveResult());
        }
    }
}
