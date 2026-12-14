using System.IO.Compression;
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

    // T-F359: on a disk with a seek penalty the files that go through a chunk file take turns.
    [Fact]
    public async Task OneAtATime_FiveCompressionsStartedTogether_NeverOverlap()
    {
        int running = 0, most = 0;
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compress = async (item, ct) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref running);
            return WorkResult.ForDirectoryPlaceholder(item.EntryName, item.LastWriteTime);
        };
        using var gate = new SemaphoreSlim(1, 1);
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> gated = ParallelSingleArchiveWriter.OneAtATime(compress, gate);

        WorkResult[] results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            Task.Run(() => gated(new FileWorkItem($"s{i}", $"e{i}", FileWorkKind.File, 1, DateTime.Now), CancellationToken.None))));

        most.Should().Be(1);
        results.Select(r => r.EntryName).Should().BeEquivalentTo("e0", "e1", "e2", "e3", "e4");
    }

    [Fact]
    public async Task OneAtATime_CompressionThrows_TheNextOneStillRuns()
    {
        using var gate = new SemaphoreSlim(1, 1);
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> gated = ParallelSingleArchiveWriter.OneAtATime(
            (item, _) => item.EntryName == "bad"
                ? throw new IOException("boom")
                : Task.FromResult(WorkResult.ForDirectoryPlaceholder(item.EntryName, item.LastWriteTime)),
            gate);

        Func<Task> bad = () => gated(new FileWorkItem("s", "bad", FileWorkKind.File, 1, DateTime.Now), CancellationToken.None);
        await bad.Should().ThrowAsync<IOException>();

        WorkResult next = await gated(new FileWorkItem("s", "good", FileWorkKind.File, 1, DateTime.Now), CancellationToken.None);
        next.EntryName.Should().Be("good");
    }

    [Fact]
    public async Task OneAtATime_CancelledWhileWaitingForItsTurn_ThrowsAndDoesNotCompress()
    {
        using var gate = new SemaphoreSlim(0, 1);
        using var cts = new CancellationTokenSource();
        bool compressed = false;
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> gated = ParallelSingleArchiveWriter.OneAtATime(
            (item, _) => { compressed = true; return Task.FromResult(WorkResult.ForDirectoryPlaceholder(item.EntryName, item.LastWriteTime)); },
            gate);

        Task<WorkResult> waiting = gated(new FileWorkItem("s", "e", FileWorkKind.File, 1, DateTime.Now), cts.Token);
        cts.Cancel();

        Func<Task> act = () => waiting;
        await act.Should().ThrowAsync<OperationCanceledException>();
        compressed.Should().BeFalse();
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
            archivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity: 3,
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
            TempArchivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity,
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
            archivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity: 2,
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
            archivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity,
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
            archivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity: 3,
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
            archivePath, items, compressItem, NeverCalledTempFileCompressor, windowCapacity: 3,
            totalBytes: 100, progress: null, reportError: _ => { }, cts.Token);

        Func<Task> act = async () => await pipelineTask;
        await act.Should().ThrowAsync<OperationCanceledException>();

        await WaitUntilAsync(() => Volatile.Read(ref activeCount) == 0, TimeSpan.FromSeconds(2));
        activeCount.Should().Be(0, "no background compress task should still be running after the pipeline call returns");
        maxActiveObserved.Should().BeLessOrEqualTo(3);
    }

    // T-F352: with a few large files the writer spends seconds copying finished chunk files into
    // the archive (the bar stands at 99%). Cancel in that phase must end the run and leave no chunk.
    [Fact]
    public async Task RunPipelineAsync_CancelledWhileChunksAreCopiedIntoTheArchive_ThrowsAndLeavesNoChunkFile()
    {
        const int chunkBytes = 8 * 1024 * 1024;
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);
        FileWorkItem[] items = Enumerable.Range(0, 3)
            .Select(i => new FileWorkItem($"f{i}", $"f{i}.bin", FileWorkKind.File,
                ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1, DateTime.Now))
            .ToArray();
        using var cts = new CancellationTokenSource();
        int finished = 0;

        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToChunk = (item, _) => Task.Run(() =>
        {
            string chunkPath = Path.Combine(chunkDir, item.EntryName + ".tmp");
            File.WriteAllBytes(chunkPath, new byte[chunkBytes]);
            // Every chunk is on disk: from here on the pipeline only copies.
            if (Interlocked.Increment(ref finished) == items.Length)
                cts.Cancel();
            return WorkResult.ForTempFileCompressed(item.EntryName, chunkPath, 0, chunkBytes, chunkBytes, method: 0, item.LastWriteTime);
        });

        Func<Task> act = () => ParallelSingleArchiveWriter.RunPipelineAsync(
            TempArchivePath, items, NeverCalledTempFileCompressor, compressToChunk, windowCapacity: 3,
            totalBytes: 3L * chunkBytes, progress: null, reportError: _ => { }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(chunkDir).Should().BeEmpty();
    }

    [Fact]
    public async Task CompressToTempFileAsync_DeclaredSizeExceedsFreeSpace_ReturnsErrorWithoutTouchingDisk()
    {
        string sourceFile = Path.Combine(_tempDir, "small.bin");
        File.WriteAllBytes(sourceFile, BuildContent(1024));
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);

        // No real disk has this much free space — forces the insufficient-space branch without
        // needing to actually fill a disk. The source file itself is tiny and real.
        var item = new FileWorkItem(sourceFile, "small.bin", FileWorkKind.File, long.MaxValue / 2, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, chunkDir, CompressionLevel.Optimal, null, CancellationToken.None);

        result.Kind.Should().Be(WorkResultKind.Error);
        result.ErrorText!.Code.Should().Be(MessageCode.NotEnoughSpaceToCompress);
        result.ErrorText.English.Should().Contain("Not enough free disk space");
        Directory.GetFiles(chunkDir).Should().BeEmpty("no temp file should ever be created once the pre-check already fails");
    }

    // T-F143 covered the Stored branch; T-F357: a Stored entry is copied from its source in the
    // drain, so no chunk file is written for it at all.
    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)] // the probe passes it, Deflate does not shrink it (T-F299)
    [InlineData(CompressionLevel.Fastest)]
    public async Task CompressToTempFileAsync_StoredEntry_KeepsTheSourceOpenAndWritesNoChunk(CompressionLevel level)
    {
        string sourceFile = Path.Combine(_tempDir, "big.bin");
        byte[] content = ProbeMissContent();
        File.WriteAllBytes(sourceFile, content);
        using (SafeFileHandle probed = File.OpenHandle(sourceFile))
            ZipStorePredictor.ShouldStore(probed, content.Length, level).Should().BeFalse("T-F299's fallback is what this covers");
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);
        var item = new FileWorkItem(sourceFile, "big.bin", FileWorkKind.File, content.Length, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, chunkDir, level, null, CancellationToken.None);

        try
        {
            result.Kind.Should().Be(WorkResultKind.SourceStored);
            result.Method.Should().Be(ZipEntryWriter.StoredMethod);
            result.CompressedSize.Should().Be(content.Length);
            result.UncompressedSize.Should().Be(content.Length);
            result.Crc32.Should().Be(Archiver.Core.IO.Crc32.Compute(new MemoryStream(content)));
            Directory.GetFiles(chunkDir).Should().BeEmpty();
            // Held until the drain copies it: what the CRC above describes cannot change meanwhile.
            Action write = () => new FileStream(sourceFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
            write.Should().Throw<IOException>();
            Action delete = () => File.Delete(sourceFile);
            delete.Should().Throw<IOException>();
        }
        finally
        {
            result.Source?.Dispose();
        }
        File.Delete(sourceFile);
    }

    // T-F357: WriteStoredEntryFromSourceAsync writes its own header, Zip64 included. On demand only,
    // like ZipArchiveServiceZip64Tests' >4 GiB test (which takes ZipArchive, not this writer).
    [Fact]
    [Trait("Category", "VeryLarge")]
    public async Task WriteAsync_StoredFileOver4GiB_TakesTheSourcePathAndReadsBack()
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
    public async Task CompressToTempFileAsync_CompressibleFile_StillGoesThroughAChunkAndFreesTheSource()
    {
        string sourceFile = Path.Combine(_tempDir, "text.txt");
        File.WriteAllText(sourceFile, string.Concat(Enumerable.Repeat("The quick brown fox 0123456789\n", 100_000)));
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);
        var item = new FileWorkItem(sourceFile, "text.txt", FileWorkKind.File, new FileInfo(sourceFile).Length, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, chunkDir, CompressionLevel.Optimal, null, CancellationToken.None);

        result.Kind.Should().Be(WorkResultKind.TempFileCompressed);
        result.Method.Should().Be(ZipEntryWriter.DeflateMethod);
        result.Source.Should().BeNull();
        File.Exists(result.TempFilePath).Should().BeTrue();
        File.Delete(sourceFile);
    }

    // The AES salt and authentication code are made while the chunk is written, so an encrypted
    // entry Deflate did not shrink keeps T-F299's second pass into its chunk.
    [Fact]
    public async Task CompressToTempFileAsync_IncompressibleWithPassword_StaysOnTheChunkPath()
    {
        string sourceFile = Path.Combine(_tempDir, "big.bin");
        byte[] content = BuildContent(2 * 1024 * 1024);
        File.WriteAllBytes(sourceFile, content);
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);
        var item = new FileWorkItem(sourceFile, "big.bin", FileWorkKind.File, content.Length, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, chunkDir, new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal, "s3cret-pass"), null, CancellationToken.None);

        result.Kind.Should().Be(WorkResultKind.TempFileCompressed);
        result.Method.Should().Be(ZipEntryWriter.StoredMethod);
        result.IsAesEncrypted.Should().BeTrue();
        result.Source.Should().BeNull();
        result.CompressedSize.Should().Be(content.Length + WinZipAesEncryptStream.Overhead);
        File.Delete(sourceFile);
    }

    // T-F577: a stored file's CRC read ran a window ahead of the copy, so the bar stood while the
    // writer copied a large file and jumped when it finished (409 GB, E: to E:, on-device 2026-12-04).
    // T-F592: with nothing reported in the CRC read, the name and speed stood through it instead
    // (409 GB, E: to E:, 2.5 MB/s shown, 2026-12-09); each read now carries half of its bytes.
    [Fact]
    public async Task CompressToTempFileAsync_StoredFile_ReportsHalfInItsCrcReadAndLeavesTheRestToTheCopy()
    {
        string sourceFile = Path.Combine(_tempDir, "big.bin");
        byte[] content = BuildContent(2 * 1024 * 1024);
        File.WriteAllBytes(sourceFile, content);
        var reports = new List<ProgressReport>();
        var tracker = new ParallelSingleArchiveWriter.ProgressTracker(new InlineProgress(reports.Add), content.Length);
        var item = new FileWorkItem(sourceFile, "big.bin", FileWorkKind.File, content.Length, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, _tempDir, new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.NoCompression), tracker, CancellationToken.None);

        try
        {
            result.Kind.Should().Be(WorkResultKind.SourceStored);
            result.CopyProgressBytes.Should().Be(content.Length / 2);
            reports.Should().NotBeEmpty()
                .And.OnlyContain(r => r.BytesTransferred <= content.Length / 2 && r.CurrentFile == "big.bin");
        }
        finally
        {
            result.Source?.Dispose();
        }
    }

    // T-F592: a file the probe stores has no Deflate pass to report; like a NoCompression file, half
    // of its bytes count in its CRC read and half as the writer copies it (T-F577).
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public async Task CompressToTempFileAsync_ProbeStoredFile_ReportsHalfInItsCrcReadAndLeavesTheRestToTheCopy(CompressionLevel level)
    {
        string sourceFile = Path.Combine(_tempDir, "big.bin");
        byte[] content = BuildContent(2 * 1024 * 1024);
        File.WriteAllBytes(sourceFile, content);
        var reports = new List<ProgressReport>();
        var tracker = new ParallelSingleArchiveWriter.ProgressTracker(new InlineProgress(reports.Add), content.Length);
        var item = new FileWorkItem(sourceFile, "big.bin", FileWorkKind.File, content.Length, DateTime.Now);

        WorkResult result = await ParallelSingleArchiveWriter.CompressToTempFileAsync(
            item, _tempDir, new ParallelSingleArchiveWriter.CompressionSettings(level), tracker, CancellationToken.None);

        try
        {
            result.Kind.Should().Be(WorkResultKind.SourceStored);
            result.CopyProgressBytes.Should().Be(content.Length / 2);
            reports.Should().NotBeEmpty()
                .And.OnlyContain(r => r.BytesTransferred <= content.Length / 2 && r.CurrentFile == "big.bin");
        }
        finally
        {
            result.Source?.Dispose();
        }
    }

    [Theory]
    [InlineData(4096L)]
    [InlineData(2048L)]  // the CRC read reported the other half
    [InlineData(1001L)]  // spread over the copy's reads without losing a byte
    [InlineData(0L)]     // T-F299's fallback: the worker's Deflate pass reported these bytes already
    public async Task RunPipelineAsync_SourceStored_CountsWhatTheCopyCarries(long copyProgressBytes)
    {
        byte[] content = BuildContent(4096);
        string sourceFile = Path.Combine(_tempDir, "a.bin");
        File.WriteAllBytes(sourceFile, content);
        uint crc = Archiver.Core.IO.Crc32.Compute(new MemoryStream(content));
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile = (item, _) =>
            Task.FromResult(WorkResult.ForSourceStored(item.EntryName,
                new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read),
                crc, content.Length, item.LastWriteTime) with { CopyProgressBytes = copyProgressBytes });
        FileWorkItem[] items = [new("a", "a.bin", FileWorkKind.File, ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1, DateTime.Now)];
        long copied = 0;

        await ParallelSingleArchiveWriter.RunPipelineAsync(
            TempArchivePath, items, NeverCalledInMemoryCompressor, compressToTempFile, windowCapacity: 2,
            totalBytes: content.Length, progress: null, reportError: _ => { }, CancellationToken.None,
            onCopied: (bytes, _) => copied += bytes);

        copied.Should().Be(copyProgressBytes);
        File.Delete(sourceFile);
    }

    // T-F357: the drain copies exactly what the worker measured, or fails the archive - never an
    // entry whose header disagrees with its data.
    [Theory]
    [InlineData(1, 0)]  // CRC differs
    [InlineData(0, -1)] // the source has more bytes than measured
    [InlineData(0, 1)]  // the source has fewer bytes than measured
    public async Task RunPipelineAsync_SourceStoredThatDoesNotMatch_ThrowsAndReleasesTheSource(int crcDelta, int sizeDelta)
    {
        byte[] content = BuildContent(4096);
        string sourceFile = Path.Combine(_tempDir, "a.bin");
        File.WriteAllBytes(sourceFile, content);
        // The CRC of the bytes the declared size covers, so each case fails on its own check only.
        uint crc = Archiver.Core.IO.Crc32.Compute(new MemoryStream(content, 0, Math.Min(content.Length, content.Length + sizeDelta)));

        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile = (item, _) =>
            Task.FromResult(WorkResult.ForSourceStored(item.EntryName,
                new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read),
                crc + (uint)crcDelta, content.Length + sizeDelta, item.LastWriteTime));
        FileWorkItem[] items = [new("a", "a.bin", FileWorkKind.File, ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1, DateTime.Now)];

        Func<Task> act = () => ParallelSingleArchiveWriter.RunPipelineAsync(
            TempArchivePath, items, NeverCalledInMemoryCompressor, compressToTempFile, windowCapacity: 2,
            totalBytes: content.Length, progress: null, reportError: _ => { }, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        File.Delete(sourceFile);
    }

    [Fact]
    public async Task RunPipelineAsync_CancelledWhileSourcesWaitForTheDrain_ReleasesEverySource()
    {
        string[] sources = Enumerable.Range(0, 3).Select(i => Path.Combine(_tempDir, $"s{i}.bin")).ToArray();
        foreach (string s in sources) File.WriteAllBytes(s, BuildContent(4096));
        int opened = 0;
        using var cts = new CancellationTokenSource();

        // The first entry never finishes, so the drain waits on it while the others hold their sources.
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile = async (item, ct) =>
        {
            if (item.SourcePath == "blocker")
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            var source = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Interlocked.Increment(ref opened) == sources.Length) cts.Cancel();
            return WorkResult.ForSourceStored(item.EntryName, source, 0, 4096, item.LastWriteTime);
        };
        long size = ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1;
        FileWorkItem[] items = [new("blocker", "blocker.bin", FileWorkKind.File, size, DateTime.Now),
            .. sources.Select(s => new FileWorkItem(s, Path.GetFileName(s), FileWorkKind.File, size, DateTime.Now))];

        Func<Task> act = () => ParallelSingleArchiveWriter.RunPipelineAsync(
            TempArchivePath, items, NeverCalledInMemoryCompressor, compressToTempFile, windowCapacity: 4,
            totalBytes: 4 * size, progress: null, reportError: _ => { }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Volatile.Read(ref opened).Should().Be(sources.Length);
        foreach (string s in sources)
            File.Delete(s); // throws if a source were still held
        sources.Should().OnlyContain(s => !File.Exists(s));
    }

    [Fact]
    public async Task WriteAsync_FilesAboveInMemoryThreshold_UseTempFilePathAndCleanUpAfterSuccess()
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

        FindChunkDirectories().Should()
            .BeEmpty("the per-operation hidden chunk folder must be removed once every entry is consumed");
    }

    [Fact]
    public async Task WriteAsync_TempFileCompressionLockedFile_ReportsErrorCleansUpNoOrphanAndArchivesRest()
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

        FindChunkDirectories().Should()
            .BeEmpty("a failed temp-file compression must clean up its own partial temp file and folder");
    }

    [Fact]
    public async Task WriteAsync_CancelledMidFlight_NoOrphanedChunkTempFilesRemain()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        for (int i = 0; i < 6; i++)
            File.WriteAllBytes(Path.Combine(sourceDir, $"f{i}.bin"), DeflatableBytes.Create(4 * 1024 * 1024, i));

        using var cts = new CancellationTokenSource();
        string archivePath = TempArchivePath;

        Task task = ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], CompressionLevel.Optimal, totalBytes: 24 * 1024 * 1024,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress: null, cts.Token);

        await Task.Delay(15); // let some temp-file compression start
        cts.Cancel();

        try { await task; } catch (OperationCanceledException) { }

        await WaitUntilAsync(() => FindChunkDirectories().Length == 0, TimeSpan.FromSeconds(3));
        FindChunkDirectories().Should()
            .BeEmpty("cancellation must not leave an orphaned chunk folder behind");
    }

    [Fact]
    public async Task WriteAsync_WhileRunning_ChunkFolderIsHiddenAndNextToDestination()
    {
        string sourceDir = Path.Combine(_tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        for (int i = 0; i < 2; i++)
            File.WriteAllBytes(Path.Combine(sourceDir, $"f{i}.bin"), DeflatableBytes.Create(8 * 1024 * 1024, i));
        string shrinking = Path.Combine(sourceDir, "f1.bin");

        string archivePath = TempArchivePath;
        // T-F500: looked at from inside the run (a synchronous progress report while a file is
        // compressed through its chunk), not by polling a clock - a 2 s poll lost the race once under
        // the whole suite's load.
        string[] seenDuringRun = [];
        FileAttributes attributesDuringRun = 0;
        var progress = new InlineProgress(_ =>
        {
            if (seenDuringRun.Length > 0)
                return;
            seenDuringRun = FindChunkDirectories();
            if (seenDuringRun.Length == 1)
                attributesDuringRun = File.GetAttributes(seenDuringRun[0]);
        });
        // T-F597..T-F599: every file over 1 MiB, encrypted or not, goes through the chunks in memory; only
        // one that shrank to 1 MiB or less between the walk and its open still takes a chunk file. The
        // producer opens f1 after reading f0's first chunk, so shrinking it there is deterministic.
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal, "secret")
        {
            AfterChunkRead = (name, index) =>
            {
                if (name == "source/f0.bin" && index == 0)
                    using (var fs = new FileStream(shrinking, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(512 * 1024);
            },
            ReadFilesOpenForWriting = true,
        };
        await ParallelSingleArchiveWriter.WriteAsync(
            archivePath, [sourceDir], settings, totalBytes: 16 * 1024 * 1024,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, _ => { }), progress, CancellationToken.None);

        seenDuringRun.Should().ContainSingle("exactly one per-operation chunk folder should exist while archiving runs");
        string chunkDir = seenDuringRun[0];
        Path.GetDirectoryName(chunkDir).Should().Be(_tempDir.TrimEnd(Path.DirectorySeparatorChar),
            "the chunk folder must sit next to the destination archive, not in a shared system location");
        attributesDuringRun.HasFlag(FileAttributes.Hidden).Should().BeTrue(
            "the chunk folder must be hidden so it doesn't visibly flicker in Explorer by default");

        FindChunkDirectories().Should().BeEmpty("the folder must be gone once archiving completes");
        Path.GetFileName(chunkDir).Should().StartWith(".pakko-tmp-" + Archiver.Core.IO.TempOwner.CurrentTag + "-");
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

    // T-F140 regression: CompressToTempFileAsync's two ZipEntryWriter.CopyWithCrcAsync calls used
    // to pass progress: null (see DECISIONS.md's T-F140 entry) — a file streamed into its private
    // temp chunk reported nothing until fully done. This drives the real onBytesRead hook directly
    // against a real multi-chunk FileStream (deterministic, no wall-clock dependency, unlike the
    // WriteAsync-level test below) and proves every chunk read is actually observed.
    [Fact]
    public async Task CopyWithCrcAsync_MultiChunkFile_InvokesOnBytesReadPerChunkSummingToFileLength()
    {
        const int chunkSize = 81920; // matches ParallelSingleArchiveWriter.CopyBufferSize
        byte[] content = BuildContent(chunkSize * 3 + 1234); // spans 4 reads, last one partial
        string sourcePath = Path.Combine(_tempDir, "multi-chunk.bin");
        File.WriteAllBytes(sourcePath, content);

        var deltas = new List<long>();
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: chunkSize, useAsync: false);
        using var destination = new MemoryStream();

        (long total, _) = await ZipEntryWriter.CopyWithCrcAsync(
            source, destination, new byte[chunkSize], CancellationToken.None, onBytesRead: deltas.Add);

        total.Should().Be(content.Length);
        deltas.Should().HaveCountGreaterThan(1, "a file spanning several chunk-sized reads must report more than one delta");
        deltas.Sum().Should().Be(content.Length, "the sum of every reported delta must account for the whole file");
        deltas.Should().OnlyContain(d => d > 0, "a zero-byte delta would mean a phantom callback invocation");
    }

    // T-F140 end-to-end regression: proves the real production WriteAsync -> CompressToTempFileAsync
    // -> CopyWithCrcAsync -> ProgressTracker wiring actually reports progress WHILE a large file is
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
    public async Task ProgressTracker_BytesMovingWithinOnePercent_AreReportedOnceTheThrottleWindowPasses()
    {
        var reports = new List<ProgressReport>();
        var tracker = new ParallelSingleArchiveWriter.ProgressTracker(new InlineProgress(reports.Add), totalBytes: 1_000_000);

        tracker.ReportBytes(10, "first");
        await Task.Delay(250);
        tracker.ReportBytes(10, "second");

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
    public async Task ProgressTracker_TwoWorkers_NeverReportAtOnce_AndNeverStepBack()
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
        var tracker = new ParallelSingleArchiveWriter.ProgressTracker(sink, totalBytes: 1_000_000);

        var first = Task.Run(() => tracker.ReportBytes(100_000, "a"));
        firstEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first report reaches the sink");
        await Task.Delay(250); // past the throttle window, while the first report is held
        var second = Task.Run(() => tracker.ReportBytes(500_000, "b"));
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

    // T-F141 regression: the consumer's read-back of a finished chunk temp file used to open it
    // with FileShare.None (see DECISIONS.md's T-F141 entry), which had no correctness purpose --
    // the file was already fully written and closed by its worker. But it meant a transient
    // external reader (AV scanner, cloud-sync file watcher, Search Indexer) touching the file in
    // the window between the worker closing it and the writer reopening it would throw a sharing
    // violation IOException here, uncaught, aborting the whole archive operation. This drives that
    // exact window deterministically via RunPipelineAsync's injectable compressToTempFile seam --
    // no timing race, no real cloud-sync client needed -- by having the fake compressor open and
    // hold its own second FileShare.Read handle on the chunk file before returning, simulating
    // exactly that external reader.
    [Fact]
    public async Task RunPipelineAsync_ExternalReaderHoldsChunkFileOpen_WriterStillReadsItSuccessfully()
    {
        string chunkDir = Path.Combine(_tempDir, "chunks");
        Directory.CreateDirectory(chunkDir);
        byte[] content = BuildContent(4096);

        var externalHandles = new List<FileStream>();
        try
        {
            Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile = (item, ct) =>
            {
                string tempFilePath = Path.Combine(chunkDir, $"chunk-{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(tempFilePath, content);

                // Simulate an external process (AV real-time scanner, cloud-sync file watcher)
                // observing the finished chunk file and opening its own read handle on it, still
                // open when the writer thread below goes to read it back.
                externalHandles.Add(new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read));

                uint crc = Archiver.Core.IO.Crc32.Compute(new MemoryStream(content));
                return Task.FromResult(WorkResult.ForTempFileCompressed(
                    item.EntryName, tempFilePath, crc, content.Length, content.Length,
                    ZipEntryWriter.StoredMethod, item.LastWriteTime));
            };

            // Declared FileSize must exceed InMemoryCompressByteThreshold so RunPipelineAsync's own
            // producer routes this item to compressToTempFile (the seam this test targets) instead
            // of compressInMemory -- independent of the fake's real (small) on-disk content above.
            FileWorkItem[] items = new[]
            {
                new FileWorkItem("a", "a.bin", FileWorkKind.File,
                    ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1, DateTime.Now),
            };
            string archivePath = TempArchivePath;

            Func<Task> act = async () => await ParallelSingleArchiveWriter.RunPipelineAsync(
                archivePath, items, NeverCalledInMemoryCompressor, compressToTempFile, windowCapacity: 2,
                totalBytes: content.Length, progress: null, reportError: _ => { }, CancellationToken.None);

            await act.Should().NotThrowAsync(
                "the writer's read-back must tolerate a concurrent external reader holding a shared read handle");

            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            VerifyEntryContent(archive, "a.bin", content);
        }
        finally
        {
            foreach (FileStream handle in externalHandles) handle.Dispose();
        }
    }

    // The per-operation hidden chunk folder sits directly inside the destination directory,
    // named ".pakko-tmp-{guid}" (see ParallelSingleArchiveWriter.WriteAsync). Directory.GetDirectories
    // finds it regardless of the Hidden attribute (unlike Explorer's default view).
    private string[] FindChunkDirectories() =>
        Directory.GetDirectories(_tempDir, ".pakko-tmp-*");

    // T-F592: random bytes but for 1,500 zeros inside the probe's first sample: that sample deflates
    // under 0.98, so the probe passes the file on to Deflate, which saves less on the zeros than it
    // adds over 32 MiB of random bytes - the file then takes T-F299's Stored fallback.
    private static byte[] ProbeMissContent()
    {
        const int length = 32 * 1024 * 1024;
        byte[] content = BuildContent(length);
        int count = ZipStorePredictor.SampleCount(length);
        int zeros = (int)ZipStorePredictor.SampleOffset(length, count, 0) + ZipStorePredictor.SampleBytes / 2;
        Array.Clear(content, zeros, 1500);
        return content;
    }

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

    // All items in these tests use FileSize=10 (well below InMemoryCompressByteThreshold), so the
    // temp-file compressor should never be invoked — throwing here would fail any test that
    // violated that assumption instead of silently masking it.
    private static readonly Func<FileWorkItem, CancellationToken, Task<WorkResult>> NeverCalledTempFileCompressor =
        (_, _) => throw new InvalidOperationException("Temp-file compressor should not be invoked for small items in these tests.");

    private static readonly Func<FileWorkItem, CancellationToken, Task<WorkResult>> NeverCalledInMemoryCompressor =
        (_, _) => throw new InvalidOperationException("In-memory compressor should not be invoked for temp-file items in these tests.");

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }
}
