using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Tests.Services.Zip;

// Reports run on the writer's own thread, so a test can look at the disk while the run is in that state.
file sealed class InlineProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
{
    public void Report(ProgressReport value) => onReport(value);
}

public sealed class ParallelSingleArchiveWriterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public ParallelSingleArchiveWriterTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private string TempArchivePath => Path.Combine(_tempDir, Guid.NewGuid() + ".zip");

    // T-F271: each in-memory entry used to get its own 64 KiB FileStream buffer (5,000 small files
    // = ~320 MB of gen0 churn per archive) although CopyWithCrc already reads in 8 KiB chunks.
    [Fact]
    public void CompressSmallFile_DoesNotAllocateAPerFileReadBuffer()
    {
        string path = Path.Combine(_tempDir, "small.dat");
        byte[] data = new byte[4096];
        new Random(42).NextBytes(data.AsSpan(0, 2048));
        File.WriteAllBytes(path, data);
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal);
        using var deflaters = new DeflateEncoderPool(settings.Level);
        ParallelSingleArchiveWriter.CompressSmallFile(path, settings, deflaters); // JIT and pool warm-up
        ParallelSingleArchiveWriter.CompressSmallFile(path, settings, deflaters); // the deflater's buffer grows once to its window (T-F499)

        long before = GC.GetAllocatedBytesForCurrentThread();
        CompressedEntryData result = ParallelSingleArchiveWriter.CompressSmallFile(path, settings, deflaters);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        result.UncompressedLength.Should().Be(data.Length);
        allocated.Should().BeLessThan(32 * 1024);
    }

    // T-F602: a file read in memory is never longer than the in-memory size: one that grew past it
    // between the walk and its open is that file's error, not read whole into memory.
    [Fact]
    public async Task CompressEligibleFileAsync_AFileThatGrewPastTheInMemorySize_IsItsError()
    {
        string path = Path.Combine(_tempDir, "grown.dat");
        File.WriteAllBytes(path, DeflatableBytes.Create(4 * 1024 * 1024, 3));
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal);
        using var deflaters = new DeflateEncoderPool(settings.Level);
        var item = new FileWorkItem(path, "grown.dat", FileWorkKind.File, 512 * 1024, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressEligibleFileAsync(item, settings, deflaters, meter: null, CancellationToken.None);

        result.Kind.Should().Be(WorkResultKind.Error);
        result.SourcePath.Should().Be(path);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
            // another thread moved it; look again
        }
    }

    [Fact]
    public async Task RunPipelineAsync_WritesEntries_InEnqueueOrderNotCompletionOrder()
    {
        FileWorkItem[] items = new[]
        {
            new FileWorkItem("a", "a.txt", FileWorkKind.File, 10, DateTime.Now),
            new FileWorkItem("b", "b.txt", FileWorkKind.File, 10, DateTime.Now),
            new FileWorkItem("c", "c.txt", FileWorkKind.File, 10, DateTime.Now),
        };

        // Item "a" (enqueued first) finishes LAST; "c" (enqueued last) finishes fastest —
        // proves write order follows enqueue order, not completion order.
        var writeOrder = new List<string>();
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = async (item, ct) =>
        {
            int delayMs = item.EntryName switch { "a.txt" => 60, "b.txt" => 30, _ => 0 };
            await Task.Delay(delayMs, ct);
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(item.EntryName);
            using var ms = new MemoryStream(bytes);
            CompressedEntryData compressed = ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression);
            return WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime);
        };

        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.RunPipelineAsync(
            archivePath, items, compressItem, windowCapacity: 3,
            totalBytes: 30, progress: null, reportError: _ => { }, CancellationToken.None);

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Select(e => e.Name).Should().Equal("a.txt", "b.txt", "c.txt");
    }

    // T-F501: every dispatched task stayed in a bag until the run ended, and a finished one holds
    // its entry's compressed bytes, so memory grew with the sum of every small file (2,000 files of
    // 900 KB peaked at 2.5 GB). An entry already written must be collectable while later ones are
    // still compressing; the window and the channel bound what may stay alive.
    [Fact]
    public async Task RunPipelineAsync_EntriesAlreadyWritten_AreNotKeptAliveByTheRun()
    {
        const int windowCapacity = 4;
        const int lag = 3 * windowCapacity + 4; // in flight + undrained in the channel + the one being written
        const int count = 60;
        var items = Enumerable.Range(0, count)
            .Select(i => new FileWorkItem($"s{i}", $"e{i:D2}.bin", FileWorkKind.File, 4096, DateTime.Now)).ToList();
        var written = new WeakReference?[count];
        int keptAlive = 0;
        int checkedCount = 0;
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = (item, ct) =>
        {
            int index = int.Parse(item.EntryName[1..3], System.Globalization.CultureInfo.InvariantCulture);
            if (index >= lag)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (Volatile.Read(ref written[index - lag]) is { } earlier)
                {
                    Interlocked.Increment(ref checkedCount);
                    if (earlier.IsAlive)
                        Interlocked.Increment(ref keptAlive);
                }
            }
            byte[] bytes = new byte[4096];
            Random.Shared.NextBytes(bytes);
            using var ms = new MemoryStream(bytes);
            CompressedEntryData compressed = ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression);
            Volatile.Write(ref written[index], new WeakReference(compressed.CompressedBytes));
            return Task.FromResult(WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime));
        };

        await ParallelSingleArchiveWriter.RunPipelineAsync(
            TempArchivePath, items, compressItem, windowCapacity,
            totalBytes: count * 4096L, progress: null, reportError: _ => { }, CancellationToken.None);

        checkedCount.Should().Be(count - lag);
        // At most a constant few: the output FileStream may keep the last array it wrote from
        // directly (an entry as large as its buffer). Before T-F501 every one was alive.
        keptAlive.Should().BeLessThanOrEqualTo(2, "an entry {0} places behind is written and its bytes are no longer needed", lag);
    }

    // T-F243 item 6: the ZIP name-length field is 16-bit. A longer UTF-8 name (reachable with
    // long paths and non-Latin names, e.g. 3-byte CJK) was written with a truncated length —
    // a corrupt archive. Now that one entry is an error and the rest of the archive is intact.
    [Fact]
    public async Task RunPipelineAsync_EntryNameOverSixtyFourKiBOfUtf8_IsOneErrorArchiveStaysValid()
    {
        string hugeName = new string('中', 22_000) + ".txt"; // 66,004 UTF-8 bytes
        FileWorkItem[] items = new[]
        {
            new FileWorkItem("a", "a.txt", FileWorkKind.File, 1, DateTime.Now),
            new FileWorkItem("huge", hugeName, FileWorkKind.File, 1, DateTime.Now),
            new FileWorkItem("dir", hugeName + "/", FileWorkKind.DirectoryPlaceholder, 0, DateTime.Now),
            new FileWorkItem("b", "b.txt", FileWorkKind.File, 1, DateTime.Now),
        };
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = (item, _) =>
        {
            using var ms = new MemoryStream("x"u8.ToArray());
            return Task.FromResult(WorkResult.ForCompressed(item.EntryName, ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression), item.LastWriteTime));
        };
        var errors = new List<ArchiveError>();

        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.RunPipelineAsync(
            archivePath, items, compressItem, windowCapacity: 2,
            totalBytes: 3, progress: null, reportError: errors.Add, CancellationToken.None);

        errors.Should().HaveCount(2).And.OnlyContain(e => e.Message.Contains("too long"));
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Select(e => e.FullName).Should().Equal("a.txt", "b.txt");
    }

    [Fact]
    public async Task ZipEntryWriter_NameOverSixtyFourKiB_ThrowsBeforeWritingAnything()
    {
        string archivePath = TempArchivePath;
        await using (var writer = new ZipEntryWriter(archivePath))
        {
            Func<Task> act = () => writer.WriteDirectoryPlaceholderAsync(new string('中', 22_000) + "/", DateTime.Now, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidDataException>();
            writer.EntryCount.Should().Be(0);
        }

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Should().BeEmpty();
    }

    // T-F411: 7-Zip's -mmt1 and -mmt=off give a window of one, below ComputeWindowCapacity's own floor of 2.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RunPipelineAsync_NeverStartsMoreThanWindowCapacityItemsConcurrently(int windowCapacity)
    {
        FileWorkItem[] items = Enumerable.Range(0, 5)
            .Select(i => new FileWorkItem($"f{i}", $"f{i}.txt", FileWorkKind.File, 10, DateTime.Now))
            .ToArray();

        int concurrentlyRunning = 0;
        int maxObservedConcurrency = 0;
        var releaseGate = new SemaphoreSlim(0);
        object lockObj = new object();

        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = async (item, ct) =>
        {
            lock (lockObj)
            {
                concurrentlyRunning++;
                maxObservedConcurrency = Math.Max(maxObservedConcurrency, concurrentlyRunning);
            }

            await releaseGate.WaitAsync(ct); // held open until the test releases it below

            lock (lockObj) { concurrentlyRunning--; }

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(item.EntryName);
            using var ms = new MemoryStream(bytes);
            CompressedEntryData compressed = ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression);
            return WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime);
        };

        string archivePath = TempArchivePath;
        Task pipelineTask = ParallelSingleArchiveWriter.RunPipelineAsync(
            archivePath, items, compressItem, windowCapacity,
            totalBytes: 50, progress: null, reportError: _ => { }, CancellationToken.None);

        // Give the producer time to race ahead as far as it's willing to (it should stop at
        // windowCapacity, never all 5) before releasing anything.
        await WaitUntilAsync(() => Volatile.Read(ref maxObservedConcurrency) >= windowCapacity, TimeSpan.FromSeconds(2));
        await Task.Delay(150); // settle window: prove it does NOT exceed capacity, not just reach it

        maxObservedConcurrency.Should().Be(windowCapacity,
            "the bounded channel should stop the producer from starting more than windowCapacity compress tasks at once");

        releaseGate.Release(items.Length); // let everything finish
        await pipelineTask;

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Should().HaveCount(items.Length);
    }

    // T-F411: ArchiveOptions.MaxThreads (7-Zip's -mmt); 0 or less leaves the core count's own window.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(16, 16)]
    [InlineData(17, 16)]
    [InlineData(int.MaxValue, 16)]
    public void ComputeWindowCapacity_WithAThreadLimit_IsThatLimitUpToSixteen(int maxThreads, int expected)
    {
        ParallelSingleArchiveWriter.ComputeWindowCapacity(maxThreads).Should().Be(expected);
        new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal) { MaxThreads = maxThreads }
            .WindowCapacity.Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ComputeWindowCapacity_WithoutAThreadLimit_FollowsTheCoreCount(int maxThreads)
    {
        ParallelSingleArchiveWriter.ComputeWindowCapacity(maxThreads)
            .Should().Be(Math.Clamp(Environment.ProcessorCount, 2, 16));
    }

    [Fact]
    public async Task WriteAsync_AlreadyCancelledToken_ProducesEmptyArchiveWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        string archivePath = TempArchivePath;
        Func<Task> act = async () => await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, sortedSourcePaths: ["C:\\does-not-matter.txt"], CompressionLevel.Optimal,
            totalBytes: 0, new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress: null, cts.Token);

        await act.Should().NotThrowAsync();

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task RunPipelineAsync_OneItemErrors_RestStillWrittenAndErrorReported()
    {
        FileWorkItem[] items = new[]
        {
            new FileWorkItem("a", "a.txt", FileWorkKind.File, 10, DateTime.Now),
            new FileWorkItem("bad", "bad.txt", FileWorkKind.File, 10, DateTime.Now),
            new FileWorkItem("c", "c.txt", FileWorkKind.File, 10, DateTime.Now),
        };

        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = (item, ct) =>
        {
            if (item.EntryName == "bad.txt")
                return Task.FromResult(WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.None, "simulated locked file"), null));

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(item.EntryName);
            using var ms = new MemoryStream(bytes);
            CompressedEntryData compressed = ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression);
            return Task.FromResult(WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime));
        };

        var reportedErrors = new List<ArchiveError>();
        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.RunPipelineAsync(
            archivePath, items, compressItem, windowCapacity: 3,
            totalBytes: 30, progress: null, reportError: reportedErrors.Add, CancellationToken.None);

        reportedErrors.Should().ContainSingle(e => e.SourcePath == "bad" && e.Message == "simulated locked file");

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        archive.Entries.Select(e => e.Name).Should().Equal("a.txt", "c.txt");
    }

    [Fact]
    public async Task RunPipelineAsync_CancelledMidFlight_NoTasksLeftRunningAfterwards()
    {
        FileWorkItem[] items = Enumerable.Range(0, 10)
            .Select(i => new FileWorkItem($"f{i}", $"f{i}.txt", FileWorkKind.File, 10, DateTime.Now))
            .ToArray();

        int activeCount = 0;
        int maxActiveObserved = 0;
        int startedCount = 0;
        using var cts = new CancellationTokenSource();

        // T-F451: cancel once three items are under way (seven still wait), never after a timer
        // that a loaded runner can outlast.
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressItem = async (item, ct) =>
        {
            int active = Interlocked.Increment(ref activeCount);
            int seen = Volatile.Read(ref maxActiveObserved);
            while (active > seen && Interlocked.CompareExchange(ref maxActiveObserved, active, seen) != seen)
                seen = Volatile.Read(ref maxActiveObserved);
            try
            {
                if (Interlocked.Increment(ref startedCount) >= 3)
                    await cts.CancelAsync();
                await Task.Delay(50, ct);
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(item.EntryName);
                using var ms = new MemoryStream(bytes);
                CompressedEntryData compressed = ZipEntryCompressor.Compress(ms, CompressionLevel.NoCompression);
                return WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime);
            }
            finally
            {
                Interlocked.Decrement(ref activeCount);
            }
        };

        string archivePath = TempArchivePath;
        Task pipelineTask = ParallelSingleArchiveWriter.RunPipelineAsync(
            archivePath, items, compressItem, windowCapacity: 3,
            totalBytes: 100, progress: null, reportError: _ => { }, cts.Token);

        Func<Task> act = async () => await pipelineTask;
        await act.Should().ThrowAsync<OperationCanceledException>();

        await WaitUntilAsync(() => Volatile.Read(ref activeCount) == 0, TimeSpan.FromSeconds(2));
        activeCount.Should().Be(0, "no background compress task should still be running after the pipeline call returns");
        maxActiveObserved.Should().BeLessOrEqualTo(3);
    }

    // T-F598: a stored file over 4 GiB goes through the chunks and its streamed header takes Zip64. On
    // demand only, like ZipArchiveServiceZip64Tests' >4 GiB test (which takes ZipArchive, not this writer).
    [Fact]
    [Trait("Category", "VeryLarge")]
    public async Task WriteAsync_StoredFileOver4GiB_GoesThroughTheChunksAndReadsBack()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        const long size = 4L * 1024 * 1024 * 1024 + 4096;
        using (var fs = new FileStream(Path.Combine(sourceDir, "big.bin"), FileMode.Create, FileAccess.Write))
        {
            fs.Seek(size - 1, SeekOrigin.Begin);
            fs.WriteByte(7);
        }
        string archivePath = TempArchivePath;

        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], CompressionLevel.NoCompression, size,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress: null, CancellationToken.None);

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry entry = archive.Entries.Should().ContainSingle(e => e.Name == "big.bin").Subject;
        entry.Length.Should().Be(size);
        entry.CompressedLength.Should().Be(size);
        using Stream data = entry.Open();
        data.CopyTo(Stream.Null); // .NET checks the CRC at the end of the entry
    }

    [Fact]
    public async Task WriteAsync_FilesAroundTheInMemorySize_ReadBack_AndNoChunkFolderIsMade()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        byte[] tinyContent = System.Text.Encoding.UTF8.GetBytes("tiny content");
        byte[] justAboveThresholdContent = DeflatableBytes.Create(1024 * 1024 + 1024, 1); // just over 1 MiB
        byte[] wellAboveThresholdContent = DeflatableBytes.Create(3 * 1024 * 1024, 2); // 3 MiB
        File.WriteAllBytes(Path.Combine(sourceDir, "tiny.bin"), tinyContent);
        File.WriteAllBytes(Path.Combine(sourceDir, "just-above.bin"), justAboveThresholdContent);
        File.WriteAllBytes(Path.Combine(sourceDir, "well-above.bin"), wellAboveThresholdContent);
        long totalBytes = tinyContent.Length + justAboveThresholdContent.Length + wellAboveThresholdContent.Length;

        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], CompressionLevel.Optimal, totalBytes,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress: null, CancellationToken.None);

        using (ZipArchive archive = ZipFile.OpenRead(archivePath))
        {
            VerifyEntryContent(archive, "tiny.bin", tinyContent);
            VerifyEntryContent(archive, "just-above.bin", justAboveThresholdContent);
            VerifyEntryContent(archive, "well-above.bin", wellAboveThresholdContent);
        }

        FindChunkDirectories().Should().BeEmpty("T-F602: nothing is written beside the archive");
    }

    [Fact]
    public async Task WriteAsync_ALockedLargeFile_IsItsError_AndTheRestIsArchived()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        byte[] okContent = DeflatableBytes.Create(2 * 1024 * 1024, 1);
        string lockedPath = Path.Combine(sourceDir, "locked.bin");
        File.WriteAllBytes(Path.Combine(sourceDir, "ok.bin"), okContent);
        File.WriteAllBytes(lockedPath, DeflatableBytes.Create(2 * 1024 * 1024, 2));

        var reportedErrors = new List<ArchiveError>();
        string archivePath = TempArchivePath;

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await ParallelSingleArchiveWriter.WriteAsync(
                archivePath, [sourceDir], CompressionLevel.Optimal, totalBytes: 4 * 1024 * 1024,
                new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, reportedErrors.Add), progress: null, CancellationToken.None);
        }

        reportedErrors.Should().ContainSingle(e => e.SourcePath == lockedPath);

        using (ZipArchive archive = ZipFile.OpenRead(archivePath))
            VerifyEntryContent(archive, "ok.bin", okContent);

        FindChunkDirectories().Should().BeEmpty("T-F602: nothing is written beside the archive");
    }

    // The opus review, 2026-12-16: the walk reports a missing source on the producer's thread and the merge a
    // file that failed on its own; the caller's sink is a plain List, so the two reports never overlap.
    [Fact]
    public async Task WriteAsync_ErrorsFromTheWalkAndTheMerge_AreReportedOneAtATime()
    {
        string lockedPath = Path.Combine(_tempDir, "a-locked.bin");
        File.WriteAllBytes(lockedPath, DeflatableBytes.Create(64 * 1024, 1));
        string missingPath = Path.Combine(_tempDir, "z-missing.bin");
        int inFlight = 0;
        int mostAtOnce = 0;
        using var second = new ManualResetEventSlim();
        var errors = new List<ArchiveError>();
        void Report(ArchiveError error)
        {
            int now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref mostAtOnce, now);
            if (now == 1)
                second.Wait(TimeSpan.FromSeconds(1));
            else
                second.Set();
            errors.Add(error);
            Interlocked.Decrement(ref inFlight);
        }

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await ParallelSingleArchiveWriter.WriteAsync(
                TempArchivePath, [lockedPath, missingPath], CompressionLevel.Optimal, totalBytes: 64 * 1024,
                new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, Report), progress: null, CancellationToken.None);
        }

        mostAtOnce.Should().Be(1);
        errors.Select(e => e.SourcePath).Should().BeEquivalentTo([lockedPath, missingPath]);
    }

    // T-F602: a file that shrank to the in-memory size between the walk and its open is read in memory
    // like any small file; it was the last to take a chunk file, so no chunk folder is made at all.
    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task WriteAsync_AFileThatShrankBeforeItsOpen_IsReadInMemory_WithoutAChunkFolder(string? password)
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        for (int i = 0; i < 3; i++)
            File.WriteAllBytes(Path.Combine(sourceDir, $"f{i}.bin"), DeflatableBytes.Create(8 * 1024 * 1024, i));
        string shrinking = Path.Combine(sourceDir, "f1.bin");
        byte[] shrunk = File.ReadAllBytes(shrinking)[..(512 * 1024)];

        // The producer opens f1 after reading f0's first chunk and f2 after f1, so both hooks are deterministic.
        string[]? seenDuringRun = null;
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal, password)
        {
            AfterChunkRead = (name, index) =>
            {
                if (name == "source/f0.bin" && index == 0)
                    using (var fs = new FileStream(shrinking, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(shrunk.Length);
                if (name == "source/f2.bin" && index == 0)
                    seenDuringRun = FindChunkDirectories();
            },
            ReadFilesOpenForWriting = true,
        };
        var errors = new List<ArchiveError>();
        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], settings, totalBytes: 24 * 1024 * 1024,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, errors.Add), progress: null, CancellationToken.None);

        errors.Should().BeEmpty();
        seenDuringRun.Should().NotBeNull().And.BeEmpty();
        FindChunkDirectories().Should().BeEmpty();
        using ZipArchive zip = ZipFile.OpenRead(archivePath);
        using Stream entry = password is null ? zip.GetEntry("source/f1.bin")!.Open() : zip.GetEntry("source/f1.bin")!.Open(password);
        using var back = new MemoryStream();
        entry.CopyTo(back);
        back.ToArray().Should().Equal(shrunk);
    }

    // T-F263's sweep of a killed run's chunk folder is the callers' (the work root of the temporary
    // file, once per destination folder per run, T-F528; ArchiveTempFileTests and
    // ZipArchiveServiceSeparateLeftoversTests). T-F497: the writer no longer lists the folder per
    // archive, and makes no chunk folder of its own for files compressed in memory.
    [Fact]
    public async Task WriteAsync_SmallFilesOnly_NeitherSweepsNorMakesAChunkFolder()
    {
        string leftover = Path.Combine(_tempDir, Helpers.DeadOwner.Name(".pakko-tmp-"));
        Directory.CreateDirectory(leftover);
        File.WriteAllBytes(Path.Combine(leftover, "chunk-1.tmp"), BuildContent(1024));
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Combine(sourceDir, "a.txt"), "a");

        await ParallelSingleArchiveWriter.WriteAsync(
            TempArchivePath, [sourceDir], CompressionLevel.Optimal, totalBytes: 1,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress: null, CancellationToken.None);

        Directory.GetDirectories(_tempDir, ".pakko-tmp-*").Should().Equal(leftover);
    }

    // T-F140 end-to-end regression: proves the real production WriteAsync -> chunk producer (T-F597;
    // the chunk file before T-F602) -> WorkMeter wiring actually reports progress WHILE a large file is
    // mid-compression, not only once it's fully done — the exact symptom from the real user report
    // (SICHER! B2 CD, a few large files, dialog frozen at 1% for an extended period). Uses a large
    // enough random (incompressible, so Deflate can't shortcut) file that compression takes long
    // enough to cross the tracker's ~100ms throttle window on ordinary hardware — tagged Slow like
    // this project's other real-wall-clock-cost tests (Zip64, T-F114) to keep the default run fast.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task WriteAsync_OneLargeFile_ReportsProgressDuringCompressionNotOnlyAtCompletion()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        byte[] content = DeflatableBytes.Create(48 * 1024 * 1024, 1); // large, and Deflate has real work in it
        File.WriteAllBytes(Path.Combine(sourceDir, "big.bin"), content);
        long totalBytes = content.Length;

        var reports = new List<ProgressReport>();
        var progress = new Progress<ProgressReport>(reports.Add);

        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], CompressionLevel.Optimal, totalBytes,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress, CancellationToken.None);

        // Progress<T> marshals callbacks onto a captured SynchronizationContext asynchronously —
        // give the final posted callbacks a moment to actually run before asserting on `reports`.
        await WaitUntilAsync(() => reports.Count > 0 && reports[^1].Percent == 100, TimeSpan.FromSeconds(5));

        reports.Should().NotBeEmpty();
        reports.Select(r => r.Percent).Should().BeInAscendingOrder("percent must never visibly jump backward");
        reports[^1].Percent.Should().Be(100, "the operation must end with an explicit terminal 100% report");
        reports[^1].BytesTransferred.Should().Be(totalBytes);

        reports.Should().Contain(
            r => r.BytesTransferred > 0 && r.BytesTransferred < totalBytes,
            "at least one report must land strictly mid-file — this is what distinguishes live " +
            "per-chunk reporting from the old bug (progress only updated once a whole file finished)");
        reports.Where(r => r.Percent < 100).Should().OnlyContain(r => r.Percent <= 99,
            "workers must clamp to 99% — only the final drain-loop report may claim 100");

        // Same-session follow-up to T-F140: the ZIP dialog showed real byte totals but no
        // filename, exactly like TAR's own initial gap — ReportBytes never received the entry
        // name being compressed. This must reach the dialog too, not just BytesTransferred/Percent.
        reports.Should().Contain(r => r.CurrentFile == "source/big.bin",
            "the real entry name being compressed must reach the dialog, matching TAR's own fix");
    }

    // A 409 GB folder: one percent is 4 GB, and a report gated on a new percent left the dialog at
    // "0% - 39 KB" and the first file's name while the chunk files grew past 1 GB (on-device, 2026-12-04).
    [Fact]
    public async Task WorkMeter_BytesMovingWithinOnePercent_AreReportedOnceTheThrottleWindowPasses()
    {
        var reports = new List<ProgressReport>();
        var tracker = new WorkMeter(new InlineProgress(reports.Add), null, done => WorkStep.Of(done, 1_000_000, maxPercent: 99), CancellationToken.None);

        tracker.Report(10, "first");
        await Task.Delay(250);
        tracker.Report(10, "second");

        reports.Select(r => r.BytesTransferred).Should().Equal(10, 20);
        reports.Should().OnlyContain(r => r.Percent == 0);
        reports[^1].CurrentFile.Should().Be("second");
    }

    // T-F586: two workers' reports. A worker that took the bytes to report could still be on its way to
    // Report while a later one reported more, so the percent stepped back (seen once in a loaded quiet
    // suite). The sink holds the first report until a second one starts, or 2 s pass: reports that can
    // overlap can arrive in any order. The second worker starts only once the first report is in the
    // sink: a late thread-pool start put both in one throttle window on a CI runner (2026-12-08).
    [Fact]
    public async Task WorkMeter_TwoWorkers_NeverReportAtOnce_AndNeverStepBack()
    {
        var reports = new List<long>();
        int inside = 0;
        int mostInside = 0;
        using var secondStarted = new ManualResetEventSlim();
        using var firstEntered = new ManualResetEventSlim();
        var sink = new InlineProgress(r =>
        {
            int now = Interlocked.Increment(ref inside);
            InterlockedMax(ref mostInside, now);
            lock (reports)
                reports.Add(r.BytesTransferred);
            if (now > 1)
                secondStarted.Set();
            else if (reports.Count == 1)
            {
                firstEntered.Set();
                secondStarted.Wait(TimeSpan.FromSeconds(2));
            }
            Interlocked.Decrement(ref inside);
        });
        var tracker = new WorkMeter(sink, null, done => WorkStep.Of(done, 1_000_000, maxPercent: 99), CancellationToken.None);

        var first = Task.Run(() => tracker.Report(100_000, "a"));
        firstEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first report reaches the sink");
        await Task.Delay(250); // past the throttle window, while the first report is held
        var second = Task.Run(() => tracker.Report(500_000, "b"));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        mostInside.Should().Be(1, "one owner reports at a time");
        reports.Should().BeInAscendingOrder().And.HaveCount(2);
    }

    // Fast, deterministic companion to the Slow "OneLargeFile" test above — proves the in-memory
    // small-file path (CompressEligibleFileAsync) also reports its entry name, not only the
    // temp-file path exercised there.
    [Fact]
    public async Task WriteAsync_SmallInMemoryFile_ReportsEntryNameOnCompletion()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        byte[] content = BuildContent(1024); // well below InMemoryCompressByteThreshold
        File.WriteAllBytes(Path.Combine(sourceDir, "small.bin"), content);

        var reports = new List<ProgressReport>();
        var progress = new Progress<ProgressReport>(reports.Add);

        string archivePath = TempArchivePath;
        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], CompressionLevel.Optimal, totalBytes: content.Length,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress, CancellationToken.None);

        await WaitUntilAsync(() => reports.Count > 0 && reports[^1].Percent == 100, TimeSpan.FromSeconds(5));

        reports.Should().Contain(r => r.CurrentFile == "source/small.bin");
    }

    // A chunk folder (".pakko-tmp-", hidden, beside the destination) was made up to T-F602; a killed
    // run of an older build can still leave one. Directory.GetDirectories finds it although hidden.
    private string[] FindChunkDirectories() =>
        Directory.GetDirectories(_tempDir, ".pakko-tmp-*");

    private static byte[] BuildContent(int length)
    {
        var rng = new Random(20260719);
        byte[] bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }

    private static void VerifyEntryContent(ZipArchive archive, string entryName, byte[] expected)
    {
        ZipArchiveEntry entry = archive.Entries.Should().ContainSingle(e => e.Name == entryName).Subject;
        using Stream stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.ToArray().Should().Equal(expected);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }
}
