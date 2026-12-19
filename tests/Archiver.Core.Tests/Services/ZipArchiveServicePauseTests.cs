using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using Archiver.Core.Tests.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F578: every ZIP path the App's buttons start stops on a paused gate, finishes on resume, and
// ends on Cancel while paused. A run is seen parked by the gate's own count, never by a clock.
public sealed class ZipArchiveServicePauseTests : IDisposable
{
    private const int SourceBytes = 3 * 1024 * 1024; // several copy chunks, above the in-memory threshold
    private const int InMemoryBytes = 1024 * 1024;     // at the in-memory threshold: ZipArchive's
    private readonly TempDirectory _temp = new();
    private readonly ZipArchiveService _sut = new(new GroupPolicyOptions());

    public void Dispose() => _temp.Dispose();

    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    private (string Folder, byte[] Content) WriteSource(int bytes = SourceBytes)
    {
        string folder = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(folder);
        byte[] content = new byte[bytes];
        new Random(578).NextBytes(content);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), content);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), content);
        return (folder, content);
    }

    // T-F597/T-F598: a file over 1 MiB takes the parallel writer at any level; ZipArchive keeps a few
    // files of 1 MiB or less (ZipArchiveService.UsesParallelWriter).
    public static TheoryData<CompressionLevel, ArchiveMode, int> CreatePaths => new()
    {
        { CompressionLevel.Fastest, ArchiveMode.SingleArchive, SourceBytes },       // the parallel writer
        { CompressionLevel.Optimal, ArchiveMode.SingleArchive, SourceBytes },       // the parallel writer, deflated chunks
        { CompressionLevel.NoCompression, ArchiveMode.SingleArchive, SourceBytes }, // the parallel writer, stored chunks
        { CompressionLevel.Optimal, ArchiveMode.SingleArchive, InMemoryBytes },     // ZipArchive, few files
        { CompressionLevel.NoCompression, ArchiveMode.SingleArchive, InMemoryBytes }, // ZipArchive, stored
        { CompressionLevel.Optimal, ArchiveMode.SeparateArchives, SourceBytes },
        { CompressionLevel.Fastest, ArchiveMode.SeparateArchives, SourceBytes },
    };

    [Theory]
    [MemberData(nameof(CreatePaths))]
    public async Task ArchiveAsync_Paused_StopsUntilResumedThenWritesTheArchive(CompressionLevel level, ArchiveMode mode, int bytes)
    {
        (string folder, byte[] content) = WriteSource(bytes);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        var reports = new List<ProgressReport>();
        var options = new ArchiveOptions
        {
            SourcePaths = [Path.Combine(folder, "a.bin"), Path.Combine(folder, "b.bin")],
            DestinationFolder = destination, ArchiveName = "paused", CompressionLevel = level, Mode = mode, Pause = gate,
        };

        Task<ArchiveResult> run = _sut.ArchiveAsync(options, new SynchronousProgress(r => { lock (reports) reports.Add(r); }));
        await PauseGateTests.WaitForWaitersAsync(gate, 1);

        run.IsCompleted.Should().BeFalse();
        Directory.Exists(destination).Should().BeTrue();
        Directory.GetFiles(destination, "*.zip").Should().BeEmpty("nothing is committed while paused");
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
        result.CreatedFiles.Should().NotBeEmpty();
        foreach (string archive in result.CreatedFiles)
        {
            using ZipArchive zip = ZipFile.OpenRead(archive);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                using var read = new MemoryStream();
                using (Stream data = entry.Open())
                    await data.CopyToAsync(read);
                read.ToArray().Should().Equal(content);
            }
        }
        lock (reports)
            reports.Should().Contain(r => r.CanPause);
    }

    [Theory]
    [MemberData(nameof(CreatePaths))]
    public async Task ArchiveAsync_CancelledWhilePaused_EndsReleasingTheSourcesAndWritesNothing(CompressionLevel level, ArchiveMode mode, int bytes)
    {
        (string folder, _) = WriteSource(bytes);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();
        var options = new ArchiveOptions
        {
            SourcePaths = [Path.Combine(folder, "a.bin"), Path.Combine(folder, "b.bin")],
            DestinationFolder = destination, ArchiveName = "paused", CompressionLevel = level, Mode = mode, Pause = gate,
        };

        Task<ArchiveResult> run = _sut.ArchiveAsync(options, progress: null, cts.Token);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        await cts.CancelAsync();

        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
        File.Delete(Path.Combine(folder, "a.bin")); // throws if a source were still held
        File.Delete(Path.Combine(folder, "b.bin"));
        Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // Files below the in-memory threshold are compressed without a copy loop; the writer's drain
    // stops between them, and the full window then stops their workers.
    [Fact]
    public async Task ArchiveAsync_PausedOnSmallFilesOnly_StopsAtTheDrain()
    {
        string folder = Path.Combine(_temp.Path, "small");
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), $"file {i}");
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [folder], DestinationFolder = destination, CompressionLevel = CompressionLevel.Fastest, Pause = gate,
        });
        await PauseGateTests.WaitForWaitersAsync(gate, 1);

        run.IsCompleted.Should().BeFalse();
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Should().ContainSingle().Subject);
        zip.Entries.Count(e => e.Length > 0).Should().Be(40);
    }

    [Fact]
    public async Task ExtractAsync_Paused_StopsUntilResumedThenWritesTheFiles()
    {
        (string folder, byte[] content) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        var reports = new List<ProgressReport>();

        Task<ArchiveResult> run = _sut.ExtractAsync(
            new ExtractOptions { ArchivePaths = [archive], DestinationFolder = destination, Pause = gate },
            new SynchronousProgress(r => { lock (reports) reports.Add(r); }));
        await PauseGateTests.WaitForWaitersAsync(gate, 1);

        run.IsCompleted.Should().BeFalse();
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
        string[] written = Directory.GetFiles(destination, "*.bin", SearchOption.AllDirectories);
        written.Should().HaveCount(2);
        foreach (string file in written)
            File.ReadAllBytes(file).Should().Equal(content);
        lock (reports)
            reports.Should().Contain(r => r.CanPause);
    }

    [Fact]
    public async Task ExtractAsync_CancelledWhilePaused_EndsAndCommitsNothing()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task<ArchiveResult> run = _sut.ExtractAsync(
            new ExtractOptions { ArchivePaths = [archive], DestinationFolder = destination, Pause = gate }, progress: null, cts.Token);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        await cts.CancelAsync();

        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
        File.Delete(archive); // throws if the archive were still held
        (Directory.Exists(destination) ? Directory.GetFiles(destination, "*.bin", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // T-F578: Test reads every entry; a 400 GB archive's Test pauses as its extraction does.
    [Fact]
    public async Task TestAsync_Paused_StopsUntilResumedThenPasses()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        var gate = new PauseGate();
        gate.Pause();
        var reports = new List<ProgressReport>();

        Task<ArchiveResult> run = _sut.TestAsync([archive],
            new SynchronousProgress(r => { lock (reports) reports.Add(r); }), pause: gate);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);

        run.IsCompleted.Should().BeFalse();
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
        lock (reports)
        {
            reports.Should().Contain(r => r.CanPause);
            reports.Where(r => r.Percent == 100).Should().NotContain(r => r.CanPause);
        }
    }

    [Fact]
    public async Task TestAsync_CancelledWhilePaused_EndsAndReleasesTheArchive()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task<ArchiveResult> run = _sut.TestAsync([archive], progress: null, pause: gate, cancellationToken: cts.Token);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        await cts.CancelAsync();

        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
        File.Delete(archive); // throws if the archive were still held
    }

    // One archive's Test moved the bar only at its end: Pause never showed, and the bar stood at 0 %.
    [Fact]
    public async Task TestAsync_OneArchive_ReportsWithinIt()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        var reports = new List<ProgressReport>();

        await _sut.TestAsync([archive], new SynchronousProgress(r => { lock (reports) reports.Add(r); }));

        lock (reports)
        {
            reports.Should().Contain(r => r.Percent < 100);
            reports.Select(r => r.Percent).Should().BeInAscendingOrder();
            reports[^1].Percent.Should().Be(100);
            reports.Should().NotContain(r => r.CanPause, "no gate was given");
        }
    }

    // T-F632: one percent of a 409 GB archive is 4 GB: with the percent alone the last one stood still.
    [Fact]
    public async Task TestAsync_OneArchive_ReportsItsBytes()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        long total = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        var reports = new List<ProgressReport>();

        await _sut.TestAsync([archive], new SynchronousProgress(r => { lock (reports) reports.Add(r); }));

        lock (reports)
        {
            List<ProgressReport> transferring = [.. reports.Where(r => r.Phase == ProgressPhase.Transferring)];
            transferring.Should().OnlyContain(r => r.TotalBytes == total);
            transferring.Select(r => r.BytesTransferred).Should().BeInAscendingOrder();
            (transferring[^1].Percent, transferring[^1].BytesTransferred).Should().Be((100, total));
        }
    }

    // The bytes of several archives have no common total before each one's directory is read.
    [Fact]
    public async Task TestAsync_SeveralArchives_ReportsNoByteTotal()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        var reports = new List<ProgressReport>();

        await _sut.TestAsync([archive, archive], new SynchronousProgress(r => { lock (reports) reports.Add(r); }));

        lock (reports)
            reports.Should().OnlyContain(r => r.TotalBytes == 0 && r.BytesTransferred == 0);
    }

    // T-F632: until its first bytes were read a Test reported nothing, so the window showed nothing.
    [Fact]
    public async Task TestAsync_BeforeAnyEntryIsRead_SaysTheArchiveIsBeingChecked()
    {
        (string folder, _) = WriteSource();
        string archive = Path.Combine(_temp.Path, "in.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        var reports = new List<ProgressReport>();

        await _sut.TestAsync([archive, archive], new SynchronousProgress(r => { lock (reports) reports.Add(r); }), pause: new PauseGate());

        lock (reports)
        {
            (reports[0].Phase, reports[0].Percent, reports[0].CanPause).Should().Be((ProgressPhase.CheckingArchive, 0, false));
            reports.Skip(1).Should().OnlyContain(r => r.Phase == ProgressPhase.Transferring,
                "the time left starts over at each check, so several archives say it once");
        }
    }

    [Fact]
    public async Task ArchiveAsync_NoGate_ReportsNothingPausable()
    {
        (string folder, _) = WriteSource();
        var reports = new List<ProgressReport>();

        await _sut.ArchiveAsync(
            new ArchiveOptions { SourcePaths = [folder], DestinationFolder = Path.Combine(_temp.Path, "out") },
            new SynchronousProgress(r => { lock (reports) reports.Add(r); }));

        lock (reports)
        {
            reports.Should().NotBeEmpty();
            reports.Should().NotContain(r => r.CanPause);
        }
    }
}
