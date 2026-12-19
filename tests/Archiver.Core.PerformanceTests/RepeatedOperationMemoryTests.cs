using System.Diagnostics;
using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Recovery;
using Archiver.Core.Services;
using Archiver.Core.Services.Antivirus;
using FluentAssertions;
using Xunit.Abstractions;

namespace Archiver.Core.PerformanceTests;

// T-F630: an operation repeated in one process, as the App's window repeats it, gives its large buffers
// back each time. Two counters: what it allocates on the managed heap (an array left to the garbage
// collector shows here at once, whenever a collection runs), and the process's private memory after a full
// collection (a native buffer its owner forgot shows there). Alone in its collection: both count the process.
[Collection("CatalogMemory")]
public sealed class RepeatedOperationMemoryTests(ITestOutputHelper output) : IDisposable
{
    private const int FileBytes = 48 << 20;
    private const int Repeats = 5;
    private const long MiB = 1 << 20;
    private readonly string _folder = Directory.CreateTempSubdirectory("pakko-repeat-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    public async Task Creating_LeavesNoLargeBufferBehind(ArchiveContainerFormat format)
    {
        string source = RandomFile();
        var services = PakkoServices.Create(new GroupPolicyOptions());

        await RepeatAsync(async run =>
        {
            ArchiveResult result = await services.CreationRouter.ArchiveAsync(new ArchiveOptions
            {
                SourcePaths = [source],
                DestinationFolder = _folder,
                ArchiveName = $"a{run}",
                Format = format,
            });
            result.Errors.Should().BeEmpty();
            result.Success.Should().BeTrue();
        });
    }

    // One input and one output of 16 MiB: the buffers of a large PAR2 slice, without its minutes of arithmetic.
    [Fact]
    public async Task CombiningRecoverySlices_LeavesNoLargeBufferBehind()
    {
        var shape = new Par2CombineShape(SliceSize: 16 * MiB, InputCount: 1, OutputCount: 1);

        await RepeatAsync(_ =>
        {
            long wrote = 0;
            Par2SliceCombiner.Combine(shape, (_, _) => 1, (_, _, buffer) => buffer.Fill(1), (_, _, data) => wrote += data.Length, null, CancellationToken.None);
            wrote.Should().Be(shape.SliceSize);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Scanning_LeavesNoLargeBufferBehind()
    {
        string zip = Path.Combine(_folder, "scan.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(RandomFile(), "big.bin", CompressionLevel.NoCompression);
        var service = new AntivirusScanService(
            new TarCapabilities(), new GroupPolicyOptions(), () => new CleanScanner(), () => AmsiProviderState.Usable);

        await RepeatAsync(async _ =>
        {
            ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });
            result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
            result.CleanEntries.Should().Be(1);
        });
    }

    private async Task RepeatAsync(Func<int, Task> operation)
    {
        await operation(0); // what a process makes once: the thread pool, the shared array pool, statics
        long before = PrivateAfterCollection();
        long allocated = GC.GetTotalAllocatedBytes(precise: true);

        for (int run = 1; run <= Repeats; run++)
            await operation(run);

        long perRun = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / Repeats;
        long kept = PrivateAfterCollection() - before;
        output.WriteLine($"managed allocations a run: {perRun / (double)MiB:F1} MiB; private memory kept after {Repeats} runs: {kept / (double)MiB:F1} MiB");
        perRun.Should().BeLessThan(PerRunBudget, "a buffer by the megabyte is NativeBuffer's, not an array the collector finds later");
        kept.Should().BeLessThan(KeptBudget, "each run frees what it took");
    }

    private const long PerRunBudget = 12 * MiB;
    private const long KeptBudget = 48 * MiB;

    private static long PrivateAfterCollection()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    private string RandomFile()
    {
        string path = Path.Combine(_folder, "big.bin");
        byte[] block = new byte[1 << 20];
        var random = new Random(630);
        using FileStream file = File.Create(path);
        for (int written = 0; written < FileBytes; written += block.Length)
        {
            random.NextBytes(block);
            file.Write(block);
        }
        return path;
    }

    private sealed class CleanScanner : IAmsiScanner
    {
        public (ThreatVerdict Verdict, string? ThreatName) ScanBuffer(ReadOnlyMemory<byte> buffer, int length, string contentName) => (ThreatVerdict.Clean, null);

        public void Dispose() { /* nothing held */ }
    }
}
