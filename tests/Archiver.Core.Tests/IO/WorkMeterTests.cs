using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Tests.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F636: the one owner of progress, pause and cancel inside a long read.
public sealed class WorkMeterTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private sealed class Sink(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    private static WorkMeter Meter(List<ProgressReport> reports, long total, PauseGate? pause = null, CancellationToken token = default) =>
        new(new Sink(reports.Add), pause, done => WorkStep.Of(done, total), token);

    [Fact]
    public void Read_ReportsTheFirstBytes_AndFinishTheEnd()
    {
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 4);

        for (int i = 0; i < 4; i++)
            meter.Read(1, "f");
        meter.Finish();

        reports.Select(r => r.Percent).Should().Equal(25, 100);
        reports.Should().OnlyContain(r => r.TotalBytes == 4 && r.CurrentFile == "f");
    }

    [Fact]
    public void Read_OfManyBuffers_IsThrottled()
    {
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 100_000);

        for (int i = 0; i < 100_000; i++)
            meter.Read(1);

        reports.Count.Should().BeLessThan(50, "one report in 100 ms, not one per buffer");
    }

    [Fact]
    public async Task Read_WithinOnePercent_IsReportedOnceTheWindowPassed()
    {
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 1_000_000);

        meter.Read(10, "first");
        await Task.Delay(250);
        meter.Read(10); // no name: the last one stays

        reports.Select(r => r.BytesTransferred).Should().Equal(10, 20);
        reports[^1].CurrentFile.Should().Be("first");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Read_WithNoTotal_SaysNothing(long total)
    {
        var reports = new List<ProgressReport>();
        Meter(reports, total).Read(100);
        reports.Should().BeEmpty();
    }

    [Theory]
    [InlineData(long.MaxValue, 100)]
    [InlineData(long.MinValue, 0)]
    public void Read_ForgedCounts_StayInsideTheBar(long bytes, int percent)
    {
        var reports = new List<ProgressReport>();
        Meter(reports, total: long.MaxValue).Read(bytes);
        reports.Should().ContainSingle().Which.Percent.Should().Be(percent);
    }

    [Fact]
    public async Task Read_BytesTakenBack_NeverMoveTheBarBack()
    {
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 100);

        meter.Read(50);
        await Task.Delay(150);
        meter.Read(-30);
        meter.Read(40);

        reports.Select(r => r.Percent).Should().Equal(50, 60);
    }

    [Fact]
    public void Restart_StartsTheBytesOver_AndKeepsThePercent()
    {
        var reports = new List<ProgressReport>();
        int before = 0;
        var meter = new WorkMeter(new Sink(reports.Add), null, done => new WorkStep(before + (int)done / 2, done, 100), default);

        meter.Read(100);
        before = 50;
        meter.Restart();
        meter.Read(1);
        meter.Finish();
        meter.Read(99);
        meter.Finish();

        reports.Select(r => (r.Percent, r.BytesTransferred)).Should().Equal((50, 100), (50, 1), (100, 100));
    }

    [Fact]
    public void MoveTo_SetsWhereTheNextItemStarts_WithoutAReport()
    {
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 100);

        meter.MoveTo(40);
        reports.Should().BeEmpty();
        meter.Read(10);

        reports.Should().ContainSingle().Which.Percent.Should().Be(50);
    }

    [Fact]
    public void WithoutASink_StillStopsOnCancel()
    {
        using var cancel = new CancellationTokenSource();
        var meter = new WorkMeter(null, null, done => WorkStep.Of(done, 1), cancel.Token);
        meter.Read(1);
        cancel.Cancel();

        ((Action)(() => meter.Read(1))).Should().Throw<OperationCanceledException>();
        ((Action)(() => meter.Count(1))).Should().Throw<OperationCanceledException>();
        ((Action)meter.Checkpoint).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Report_NeitherStopsNorWaits()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var pause = new PauseGate();
        pause.Pause();
        var reports = new List<ProgressReport>();

        Meter(reports, total: 2, pause, cancel.Token).Report(1);

        reports.Should().ContainSingle().Which.Percent.Should().Be(50);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhilePaused_ReadAndCheckpointWait_AndGoOnOnResume(bool withData)
    {
        var pause = new PauseGate();
        pause.Pause();
        var reports = new List<ProgressReport>();
        WorkMeter meter = Meter(reports, total: 1, pause);

        Task run = Task.Factory.StartNew(() =>
        {
            if (withData)
                meter.Read(1);
            else
                meter.Checkpoint();
        }, TaskCreationOptions.LongRunning);
        await PauseGateTests.WaitForWaitersAsync(pause, 1).WaitAsync(Limit);
        reports.Should().BeEmpty("a paused run does not move");

        pause.Resume();
        await run.WaitAsync(Limit);
        reports.Should().HaveCount(withData ? 1 : 0);
    }

    [Fact]
    public async Task CancelledWhilePaused_Stops()
    {
        using var cancel = new CancellationTokenSource();
        var pause = new PauseGate();
        pause.Pause();
        WorkMeter meter = Meter([], total: 1, pause, cancel.Token);

        Task run = Task.Factory.StartNew(() => meter.Read(1), TaskCreationOptions.LongRunning);
        await PauseGateTests.WaitForWaitersAsync(pause, 1).WaitAsync(Limit);
        await cancel.CancelAsync();

        await ((Func<Task>)(() => run.WaitAsync(Limit))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ManyThreads_ReportOneAtATime_NeverBack_AndReachTheEnd()
    {
        const int threads = 16;
        const int reads = 20_000;
        var reports = new List<ProgressReport>();
        int inside = 0, mostInside = 0;
        var meter = new WorkMeter(new Sink(r =>
        {
            int now = Interlocked.Increment(ref inside);
            mostInside = Math.Max(mostInside, now);
            reports.Add(r);
            Thread.SpinWait(2000);
            Interlocked.Decrement(ref inside);
        }), null, done => WorkStep.Of(done, (long)threads * reads), default);

        await Task.WhenAll(Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < reads; i++)
                meter.Read(1);
        }, TaskCreationOptions.LongRunning))).WaitAsync(Limit);
        meter.Finish();

        mostInside.Should().Be(1);
        reports.Select(r => r.BytesTransferred).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        reports[^1].Percent.Should().Be(100);
    }
}
