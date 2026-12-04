using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F143: TarSandboxedService.PollExtractionProgressAsync / ComputeDirectoryStateSnapshot
// (T-F142's real byte-progress-poll implementation) had no direct tests -- CLAUDE.md's T-F142
// entry only flagged the visible *rendering* as needing an on-device look, but the underlying
// math (monotonic clamping, the 94% extraction-phase ceiling, most-recent-file detection) is
// independently unit-testable without tar.exe or real subprocess timing, since
// PollExtractionProgressAsync already takes its "extraction" Task as a plain parameter. Bumped
// from private to internal static for this (T-F94/T-F114 precedent).
public sealed class TarSandboxedServiceProgressPollingTests
{
    // System.Progress<T> posts its callback via SynchronizationContext/ThreadPool, which would
    // race against this test's own assertions after the polling loop completes.
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    [Fact]
    public void ComputeDirectoryStateSnapshot_EmptyDirectory_ReturnsZeroAndNoFile()
    {
        using var temp = new TempDirectory();

        (long totalBytes, string? mostRecentFile) = TarSandboxedService.ComputeDirectoryStateSnapshot(temp.Path);

        totalBytes.Should().Be(0);
        mostRecentFile.Should().BeNull();
    }

    [Fact]
    public void ComputeDirectoryStateSnapshot_FilesAcrossSubdirectories_SumsAllBytes()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("a.txt", "12345");
        Directory.CreateDirectory(Path.Combine(temp.Path, "sub"));
        File.WriteAllText(Path.Combine(temp.Path, "sub", "b.txt"), "1234567890");

        (long totalBytes, _) = TarSandboxedService.ComputeDirectoryStateSnapshot(temp.Path);

        totalBytes.Should().Be(5 + 10);
    }

    [Fact]
    public void ComputeDirectoryStateSnapshot_MultipleFiles_ReturnsMostRecentlyWrittenAsCurrentFile()
    {
        using var temp = new TempDirectory();
        string older = temp.CreateFile("older.txt", "x");
        string newer = temp.CreateFile("newer.txt", "y");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);

        (_, string? mostRecentFile) = TarSandboxedService.ComputeDirectoryStateSnapshot(temp.Path);

        mostRecentFile.Should().Be("newer.txt");
    }

    // T-F463: tar.exe writes "d " and "a.txt." as they are; the snapshot sees them and names the
    // file as written.
    [Fact]
    public void ComputeDirectoryStateSnapshot_NamesWindowsTrims_CountedAndNamedAsWritten()
    {
        using var temp = new TempDirectory();
        string folder = @"\\?\" + Path.Combine(temp.Path, "d ");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt."), "1234");

        (long totalBytes, string? mostRecentFile) = TarSandboxedService.ComputeDirectoryStateSnapshot(temp.Path);

        totalBytes.Should().Be(4);
        mostRecentFile.Should().Be(Path.Combine("d ", "a.txt."));
    }

    // T-F463: the snapshot walks as the scan does - a junction in the quarantine is not followed out.
    [Fact]
    public void ComputeDirectoryStateSnapshot_Junction_IsNotFollowed()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        File.WriteAllText(Path.Combine(outside.Path, "big.bin"), "1234567890");
        Directory.CreateDirectory(Path.Combine(temp.Path, "q"));
        temp.CreateFile(Path.Combine("q", "a.txt"), "12");
        string link = Path.Combine(temp.Path, "q", "link");
        DirectoryJunction.Create(link, outside.Path);
        try
        {
            File.Exists(Path.Combine(link, "big.bin")).Should().BeTrue("the junction must reach outside, or the test passes for the wrong reason");
            (long totalBytes, _) = TarSandboxedService.ComputeDirectoryStateSnapshot(Path.Combine(temp.Path, "q"));

            totalBytes.Should().Be(2);
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public async Task PollExtractionProgressAsync_RunsUntilExtractionTaskCompletes_ReportsAtLeastOnce()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("partial.bin", new string('a', 40));
        var reports = new List<ProgressReport>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SynchronousProgress<ProgressReport>(r =>
        {
            reports.Add(r);
            firstReport.TrySetResult();
        });

        // A fixed Task.Delay(400) raced CI scheduling jitter (the first 250ms tick landing after
        // the delay had already ended). Ending on the first report removes the race; the delay is
        // only a cap so a poller that never reports fails instead of hanging.
        using var delayCancel = new CancellationTokenSource();
        Task<Task> extractionTask = Task.WhenAny(firstReport.Task, Task.Delay(TimeSpan.FromSeconds(10), delayCancel.Token));

        await TarSandboxedService.PollExtractionProgressAsync(
            temp.Path, totalBytes: 100, progress, extractionTask, CancellationToken.None);
        await delayCancel.CancelAsync();

        reports.Should().NotBeEmpty();
        reports.Should().OnlyContain(r => r.TotalBytes == 100);
        reports.Should().OnlyContain(r => r.CurrentFile == "partial.bin");
    }

    [Fact]
    public async Task PollExtractionProgressAsync_PercentNeverExceedsExtractionPhaseCeiling()
    {
        using var temp = new TempDirectory();
        // More bytes on disk than totalBytes -- simulates the declared total being an
        // underestimate; the real clamp should still cap percent at 94, never reach 100.
        temp.CreateFile("overshoot.bin", new string('a', 500));
        var reports = new List<ProgressReport>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SynchronousProgress<ProgressReport>(r =>
        {
            reports.Add(r);
            firstReport.TrySetResult();
        });

        // Ends on the first report, not after a fixed margin: a fixed Task.Delay raced CI
        // scheduling jitter (zero reports intermittently on GitHub Actions runners).
        using var delayCancel = new CancellationTokenSource();
        Task<Task> extractionTask = Task.WhenAny(firstReport.Task, Task.Delay(TimeSpan.FromSeconds(10), delayCancel.Token));

        await TarSandboxedService.PollExtractionProgressAsync(
            temp.Path, totalBytes: 100, progress, extractionTask, CancellationToken.None);
        await delayCancel.CancelAsync();

        reports.Should().NotBeEmpty();
        reports.Should().OnlyContain(r => r.Percent <= 94);
    }

    [Fact]
    public async Task PollExtractionProgressAsync_ReportedPercentIsMonotonicNonDecreasing()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("growing.bin", new string('a', 10));
        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(r => reports.Add(r));

        var extractionTask = Task.Delay(400);

        await TarSandboxedService.PollExtractionProgressAsync(
            temp.Path, totalBytes: 1000, progress, extractionTask, CancellationToken.None);

        reports.Select(r => r.Percent).Should().BeInAscendingOrder();
        reports.Select(r => r.BytesTransferred).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task PollExtractionProgressAsync_AlreadyCancelled_StopsWithoutReporting()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("a.bin", "data");
        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(r => reports.Add(r));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var extractionTask = Task.Delay(5000, CancellationToken.None);

        await TarSandboxedService.PollExtractionProgressAsync(
            temp.Path, totalBytes: 100, progress, extractionTask, cts.Token);

        reports.Should().BeEmpty();
    }

    // T-F395: 6000 files of 256 KiB stood at 95-99% for 10 of 22 s, the move and the commit
    // after tar.exe having only those points.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtractionProgressSplit_ManySmallFiles_GivesThePerFileStepsAboutHalfTheBar(bool mergesIntoExisting)
    {
        TarSandboxedService.ProgressSplit split = TarSandboxedService.ExtractionProgressSplit(6000, 6000L * 256 * 1024, mergesIntoExisting);

        split.ExtractionEnd.Should().BeInRange(45, 70);
        split.MoveEnd.Should().BeInRange(split.ExtractionEnd + 15, 98);
    }

    // A new folder is committed by one rename, so the commit gets no share of its own.
    [Fact]
    public void ExtractionProgressSplit_NewFolder_GivesTheCommitOnePoint_AnExistingOneItsShare()
    {
        TarSandboxedService.ProgressSplit fresh = TarSandboxedService.ExtractionProgressSplit(6000, 6000L * 256 * 1024, mergesIntoExisting: false);
        TarSandboxedService.ProgressSplit merge = TarSandboxedService.ExtractionProgressSplit(6000, 6000L * 256 * 1024, mergesIntoExisting: true);

        fresh.MoveEnd.Should().Be(98);
        (99 - merge.MoveEnd).Should().BeGreaterThan(10);
    }

    [Fact]
    public void ExtractionProgressSplit_OneLargeFile_KeepsTheOldSplit()
    {
        TarSandboxedService.ProgressSplit split = TarSandboxedService.ExtractionProgressSplit(1, 1L << 30, mergesIntoExisting: true);

        split.Should().Be(new TarSandboxedService.ProgressSplit(94, 97));
    }

    [Theory]
    [InlineData(0, 0L, false)]
    [InlineData(100_000, 1L, true)]
    [InlineData(-1, -1L, true)]
    [InlineData(int.MaxValue, long.MaxValue, false)]
    public void ExtractionProgressSplit_AnyInput_StaysOrderedWithinTheBar(int fileCount, long totalBytes, bool mergesIntoExisting)
    {
        TarSandboxedService.ProgressSplit split = TarSandboxedService.ExtractionProgressSplit(fileCount, totalBytes, mergesIntoExisting);

        split.ExtractionEnd.Should().BeInRange(39, 94);
        split.MoveEnd.Should().BeGreaterThan(split.ExtractionEnd).And.BeLessThan(99);
    }

    // T-F395: the byte poll stood at its ceiling once half the bytes were written; it scales to it.
    [Fact]
    public async Task PollExtractionProgressAsync_HalfTheBytes_ReportsHalfTheCeiling()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("half.bin", new string('a', 50));
        var reports = new List<ProgressReport>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SynchronousProgress<ProgressReport>(r =>
        {
            reports.Add(r);
            firstReport.TrySetResult();
        });
        using var delayCancel = new CancellationTokenSource();
        Task<Task> extractionTask = Task.WhenAny(firstReport.Task, Task.Delay(TimeSpan.FromSeconds(10), delayCancel.Token));

        await TarSandboxedService.PollExtractionProgressAsync(
            temp.Path, totalBytes: 100, progress, extractionTask, CancellationToken.None, extractionPhaseMaxPercent: 60);
        await delayCancel.CancelAsync();

        reports.Should().NotBeEmpty();
        reports[0].Percent.Should().Be(30);
    }

    // T-F479 review: a compromised archive helper may list ~2^61 bytes and then report reads in
    // int.MaxValue steps (a "P" line each); the count times 100 must not wrap into a negative or
    // oversized percent before the listing check rejects the run.
    [Fact]
    public void ContentProgress_HugeCounts_StayWithinTheBar()
    {
        var percents = new List<int>();
        Action<int> onBytes = TarSandboxedService.ContentProgress(new SynchronousProgress<ProgressReport>(r => percents.Add(r.Percent)), long.MaxValue / 4);

        for (int i = 0; i < 50_000_000; i++)
            onBytes(int.MaxValue);

        percents.Should().NotBeEmpty().And.OnlyContain(p => p >= 0 && p <= 99);
    }

    // On a 409 GB archive one percent is 4 GB: bytes that stay within it still reach the dialog,
    // once the throttle window has passed (on-device, 2026-12-04).
    [Fact]
    public async Task ContentProgress_SamePercentAfterTheThrottleWindow_ReportsTheNewBytes()
    {
        var bytes = new List<long>();
        Action<int> onBytes = TarSandboxedService.ContentProgress(new SynchronousProgress<ProgressReport>(r => bytes.Add(r.BytesTransferred)), 1_000_000);

        onBytes(1);
        await Task.Delay(250);
        onBytes(1);

        bytes.Should().Equal(1, 2);
    }
}
