using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F35: the parallel-compress, single-threaded-write path for <c>SingleArchive</c> mode (see
/// <c>ZipArchiveService.UsesParallelWriter</c>). A file of at most
/// <see cref="InMemoryCompressByteThreshold"/> is compressed whole in memory on a worker; a larger one
/// is read once, in order, by the producer in chunks, each deflated (or, stored, only checksummed) on a
/// worker and appended by the merge (T-F597..T-F599). Nothing is written beside the archive. The merge
/// writes results strictly in the order they were queued, not as they finish, so T-F31/T-F32
/// determinism holds whatever the thread count. Progress (T-F140) is reported as bytes are read, not
/// as entries are written: see <see cref="ProgressTracker"/>.
/// </summary>
internal static class ParallelSingleArchiveWriter
{
    // Files at or below this size are compressed whole in memory (a `byte[]`); a larger one goes
    // through the chunks, so a worker's memory never follows a file's size (T-F35, T-F597).
    public const long InMemoryCompressByteThreshold = 1L * 1024 * 1024;

    /// <summary>
    /// T-F597: a deflated file larger than <see cref="InMemoryCompressByteThreshold"/> is read in
    /// chunks of this size and each is deflated on its own worker. Measured on .NET 11 (T-F597): 4 MiB
    /// costs +0.001 % on a 208 MB PDF and +0.07 % on 11 MiB of text at level 6 against one stream; 1 MiB
    /// costs +0.4 % on the text.
    /// </summary>
    public const int DefaultChunkBytes = 4 * 1024 * 1024;

    /// <summary>T-F411: the window for <paramref name="maxThreads"/> workers - one is allowed (the
    /// compute gate is released as each file's compression ends, not when it is written). T-F623: the
    /// count is <see cref="CompressionThreads.ForZip"/>'s, which ZipArchiveService gives; 0 or less (a
    /// writer given only a level) is the owner's count at the default bound, at least two.</summary>
    public static int ComputeWindowCapacity(int maxThreads) => maxThreads > 0
        ? Math.Min(maxThreads, 16)
        : Math.Clamp(CompressionThreads.ForZip(CompressionThreads.Limit.ForCreation(0, MemoryBudget.DefaultCreation)), 2, 16);

    /// <summary>
    /// How each file entry is encoded. A non-null <see cref="Password"/> (T-F193) wraps every file
    /// entry in WinZip AES-256 (AE-2); directory placeholders carry no data and stay unencrypted.
    /// Converts implicitly from a bare <see cref="CompressionLevel"/> for the unencrypted case.
    /// </summary>
    internal readonly record struct CompressionSettings(CompressionLevel Level, string? Password = null)
    {
        public static implicit operator CompressionSettings(CompressionLevel level) => new(level);

        /// <summary>
        /// True when <c>ZipArchive</c> cannot write this archive: it has no encrypting API
        /// (T-F193), and it cannot store an entry its Deflate grew — at Fastest (zlib-ng level 1)
        /// incompressible data grows by ~5.5% (T-F299).
        /// </summary>
        public bool RequiresHandRolledWriter => Password is not null || Level == CompressionLevel.Fastest || Output is not null;

        /// <summary>
        /// T-F606: the archive goes into this stream, written once from start to end (a pipe), and
        /// not to the path <see cref="WriteAsync"/> is given; null writes the file. Only this writer
        /// can: <c>ZipArchive</c> stores into a stream with no sizes before the data.
        /// </summary>
        public Stream? Output { get; init; }

        /// <summary>
        /// T-F359: files over <see cref="InMemoryCompressByteThreshold"/> are read one at a time - for
        /// a disk with a seek penalty, where several read side by side cost head movement. Their chunks
        /// and the files compressed in memory stay parallel; the archive's bytes do not depend on this.
        /// </summary>
        public bool OneLargeFileAtATime { get; init; }

        /// <summary>T-F414: the name each source takes in the archive; null names it after itself.</summary>
        public SourceEntryNames? EntryNames { get; init; }

        public SourceEntryNames Names => EntryNames ?? SourceEntryNames.OwnNames;

        /// <summary>T-F411, T-F623: the workers <see cref="CompressionThreads.ForZip"/> allows (the cores,
        /// <see cref="ArchiveOptions.MaxThreads"/> and the memory budget); 0 is the owner's default.</summary>
        public int MaxThreads { get; init; }

        public int WindowCapacity => ComputeWindowCapacity(MaxThreads);

        /// <summary>T-F497: deflaters shared by every archive of a one-archive-per-item run, owned
        /// and disposed by that run; null makes each <see cref="WriteAsync"/> build its own.</summary>
        public DeflateEncoderPool? Deflaters { get; init; }

        /// <summary>T-F497: <see cref="OneLargeFileAtATime"/>'s gate shared by every archive of a
        /// one-archive-per-item run, owned by that run; null makes each <see cref="WriteAsync"/>
        /// use its own.</summary>
        public SemaphoreSlim? LargeFileGate { get; init; }

        /// <summary>T-F411: <see cref="ArchiveOptions.ReadFilesOpenForWriting"/>.</summary>
        public bool ReadFilesOpenForWriting { get; init; }

        /// <summary>T-F578: <see cref="ArchiveOptions.Pause"/>; awaited where this writer moves bytes.</summary>
        public PauseGate? Pause { get; init; }

        /// <summary>How every source file is opened: 7-Zip's OpenShared - writers allowed only with -ssw.</summary>
        public FileShare SourceShare => ReadFilesOpenForWriting ? FileShare.ReadWrite : FileShare.Read;

        /// <summary>T-F597: how much of a large file each chunk holds; tests set it small.</summary>
        internal int ChunkBytes { get; init; } = DefaultChunkBytes;

        /// <summary>T-F597, tests: the buffers of the run's chunks; null makes the run its own.</summary>
        internal ChunkBufferPool? ChunkBuffers { get; init; }

        /// <summary>T-F597, tests: called after a chunk is read, with the entry's name and the chunk's index.</summary>
        internal Action<string, int>? AfterChunkRead { get; init; }

        /// <summary>T-F597, tests: called on the worker before a chunk is deflated, with the entry's name and the chunk's index.</summary>
        internal Action<string, int>? BeforeChunkDeflate { get; init; }

        /// <summary>T-F595, tests: called while a file of at most <see cref="InMemoryCompressByteThreshold"/>
        /// is open for its read, before its bytes are read, with its path.</summary>
        internal Action<string>? WhileSmallFileRead { get; init; }

        /// <summary>T-F411: <see cref="ArchiveOptions.StopOnUnreadableSource"/>; read by the
        /// one-archive-per-source loop, which commits each archive itself.</summary>
        public bool StopOnUnreadableSource { get; init; }

        /// <summary>T-F603: <see cref="ArchiveOptions.TestBeforeCommit"/>; read by the
        /// one-archive-per-source loop, which commits each archive itself.</summary>
        public ArchiveTest? TestBeforeCommit { get; init; }

        public string NameOf(string sourcePath) => Names.For(sourcePath);
    }

    /// <summary>
    /// T-F140: thread-safe, time-throttled, monotonic byte-progress reporting shared across every
    /// concurrent compression worker. Workers call <see cref="ReportBytes"/> as they read chunks
    /// (or once, for a small in-memory file compressed in a single shot) — this is what makes the
    /// dialog move DURING compression of a large file instead of only once it's fully done. Reports
    /// are throttled to roughly every 100ms (not every chunk) to avoid flooding
    /// <c>IProgressDialog</c>'s COM/UI-thread marshaling under up to 16 concurrent workers, and are
    /// clamped to 99% here — the single writer thread can still be appending the last chunks
    /// (or a skipped/errored source can leave a permanent byte-count gap) after every worker
    /// has finished, so the real 100% is only ever reported once, directly via
    /// <c>IProgress&lt;ProgressReport&gt;.Report</c>, after the whole pipeline actually finishes
    /// draining.
    /// </summary>
    internal sealed class ProgressTracker
    {
        private static readonly long ThrottleTicks = Stopwatch.Frequency / 10;

        private readonly IProgress<ProgressReport>? _progress;
        private readonly long _totalBytes;
        // T-F586: the bytes last reported and the report itself, one at a time: a worker that won the
        // right to report could still be on its way to Report while a later one reported more.
        private readonly Lock _reporting = new();
        private long _processedBytes;
        private long _lastReportedBytes;

        // Backdated by a full throttle window so the very first ReportBytes call is never
        // swallowed just because it happens quickly after the tracker was constructed — an
        // operation dominated by small/fast files could otherwise complete inside the first
        // throttle window and emit no worker-side report at all (only the terminal 100%).
        private long _lastReportTimestamp = Stopwatch.GetTimestamp() - ThrottleTicks;
        private string? _currentFile;

        public ProgressTracker(IProgress<ProgressReport>? progress, long totalBytes)
        {
            _progress = progress;
            _totalBytes = totalBytes;
        }

        // currentFile is whichever entry the calling worker is compressing — with up to 16 workers
        // reporting concurrently, the name shown in a given throttled report is simply whichever one
        // last called this before the throttle window elapsed (a plain, non-Interlocked reference
        // write is fine here: string reference assignment is already atomic, and which of several
        // simultaneously-compressing files' names appears is cosmetic, not a correctness concern —
        // unlike Percent/BytesTransferred, which must be exact and monotonic).
        public void ReportBytes(long delta, string? currentFile = null)
        {
            if (currentFile != null) _currentFile = currentFile;
            if (_progress == null || _totalBytes <= 0 || delta == 0) return;

            Interlocked.Add(ref _processedBytes, delta);

            long now = Stopwatch.GetTimestamp();
            long lastReport = Volatile.Read(ref _lastReportTimestamp);
            if (now - lastReport < ThrottleTicks) return;
            if (Interlocked.CompareExchange(ref _lastReportTimestamp, now, lastReport) != lastReport) return;

            // Gated on new bytes, not a new percent: on a 409 GB source one percent is 4 GB of work.
            // At most one report per throttle window reaches the lock, so it is rarely contended.
            lock (_reporting)
            {
                long processed = Volatile.Read(ref _processedBytes);
                if (processed <= _lastReportedBytes)
                    return;
                _lastReportedBytes = processed;
                _progress.Report(new ProgressReport
                {
                    Percent = (int)Math.Min(99, processed * 100L / _totalBytes),
                    BytesTransferred = Math.Min(processed, _totalBytes),
                    TotalBytes = _totalBytes,
                    CurrentFile = _currentFile,
                });
            }
        }
    }

    // The two report-sink callbacks WriteAsync's caller (ZipArchiveService) provides — bundled to
    // cut S107's parameter count on this public entry point.
    public sealed record ReportCallbacks(Action<SkippedFile> ReportSkipped, Action<ArchiveError> ReportError);

    /// <returns>T-F497: how many entries the archive holds - what a second open of it would read.</returns>
    public static async Task<int> WriteAsync(
        string tempPath,
        IReadOnlyList<string> sortedSourcePaths,
        CompressionSettings settings,
        long totalBytes,
        ReportCallbacks callbacks,
        IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        // T-F12 lesson: an already-cancelled token must produce a graceful, empty result (no
        // throw) — Channel/Task.Run both behave differently than a cooperative `for` loop's
        // top-of-iteration check when handed a token that's already cancelled, so this must be
        // guarded before any of that machinery is entered, same as SeparateArchives mode's guard.
        if (cancellationToken.IsCancellationRequested)
        {
            // T-F606: a stream is sent nothing, as a run with no entry sends nothing.
            if (settings.Output is null)
            {
                await using var _ = new ZipEntryWriter(tempPath);
            }
            return 0;
        }

        // The walk reports on the producer's thread, the merge on its own: the caller's sink sees one at a time.
        Lock reporting = new();
        void ReportSkipped(SkippedFile skipped) { lock (reporting) callbacks.ReportSkipped(skipped); }
        void ReportError(ArchiveError error) { lock (reporting) callbacks.ReportError(error); }
        IEnumerable<FileWorkItem> items = WorkItemEnumerator.Enumerate(sortedSourcePaths, settings.Names, ReportSkipped, ReportError);

        var tracker = new ProgressTracker(progress, totalBytes);

        // All disposed only after RunPipelineAsync, which waits for every compression it started;
        // a shared pool is its run's to dispose.
        if (settings.Deflaters is { } shared && shared.Level != settings.Level)
            throw new ArgumentException($"A {shared.Level} pool for a {settings.Level} archive.", nameof(settings));
        using DeflateEncoderPool? own = settings.Deflaters is null ? new DeflateEncoderPool(settings.Level) : null;
        DeflateEncoderPool deflaters = settings.Deflaters ?? own!;
        using SemaphoreSlim? ownGate = settings.OneLargeFileAtATime && settings.LargeFileGate is null ? new SemaphoreSlim(1, 1) : null;
        SemaphoreSlim? largeFileGate = settings.OneLargeFileAtATime ? settings.LargeFileGate ?? ownGate : null;
        // T-F598: at NoCompression every large file goes through the chunks, stored. T-F599: an
        // encrypted one too, encrypted by the merge as it appends the chunks.
        using ChunkBufferPool? ownBuffers = settings.ChunkBuffers is null ? new ChunkBufferPool(settings.ChunkBytes) : null;
        var chunked = new ChunkedDeflate(
            settings.ChunkBuffers ?? ownBuffers!, deflaters, settings.SourceShare,
            (handle, length) => settings.Level == CompressionLevel.NoCompression || ZipStorePredictor.ShouldStore(handle, length, settings.Level),
            tracker.ReportBytes, settings.AfterChunkRead, settings.BeforeChunkDeflate, largeFileGate, settings.Password, settings.Pause,
            (item, read, ct) => CompressReadFileAsync(item, read, settings, deflaters, tracker, ct), settings.WhileSmallFileRead)
        {
            StoredAsDeflate = settings.Output is not null,
        };
        return await RunPipelineAsync(
                new ArchiveTarget(tempPath, settings.Output), items,
                (item, ct) => CompressEligibleFileAsync(item, settings, deflaters, tracker, ct),
                settings.WindowCapacity, totalBytes, progress, ReportError, cancellationToken,
                pause: settings.Pause, chunked: chunked)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The core dispatch/drain pipeline, decoupled from real file compression so whitebox tests
    /// can inject a controllable <paramref name="compressInMemory"/> and a small
    /// <paramref name="windowCapacity"/> to prove backpressure actually engages (see
    /// ParallelSingleArchiveWriterTests) instead of only trusting the production numbers.
    /// </summary>
    // T-F147: complexity/param-count both left as-is deliberately — the switch's heaviest
    // case is already extracted (WriteChunkAsync), and every remaining branch here
    // exists because of a specific, previously-debugged race (the dispatchedTasks-await-before-
    // sweep ordering in the outer finally, the computeGate concurrency fix documented inline
    // above) — see CONVENTIONS.md's "Method Complexity & Parameter Count" section for why this
    // project doesn't force a split here. The parameters are the same "decoupled for whitebox
    // testing" design this method's own doc comment already explains, not accidental sprawl.
    internal static async Task<int> RunPipelineAsync( // NOSONAR: S3776, S107 — see comment above
        ArchiveTarget target,
        IEnumerable<FileWorkItem> items,
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressInMemory,
        int windowCapacity,
        long totalBytes,
        IProgress<ProgressReport>? progress,
        Action<ArchiveError> reportError,
        CancellationToken cancellationToken,
        PauseGate? pause = null,
        ChunkedDeflate? chunked = null)
    {
        var pipeline = Channel.CreateBounded<Task<WorkResult>>(
            new BoundedChannelOptions(windowCapacity) { SingleReader = true, SingleWriter = true });

        // The channel's bounded capacity alone only throttles how many completed-but-undrained
        // results may sit in the buffer — it does NOT stop the producer from starting the NEXT
        // compress task before the channel has room, since a compress task is already running by
        // the time WriteAsync is even called. A real concurrency gate is needed to bound how many
        // files are actively compressing at once (confirmed by a test that caught exactly this:
        // concurrency briefly exceeded windowCapacity before this gate was added).
        using var computeGate = new SemaphoreSlim(windowCapacity, windowCapacity);

        // Every dispatched compress task, tracked so the outer finally can wait for all of them to
        // finish and close a source handle a result still holds (T-F602: the last chunk's).
        // T-F501: only the tasks not yet written - a written one
        // has finished and its result holds the entry's compressed bytes, so keeping every one
        // until the end held the sum of all small files in memory (2,000 of 900 KB: 2.5 GB).
        var dispatchedTasks = new ConcurrentDictionary<Task<WorkResult>, byte>();

        // A merge that stops early (a failed write, a failed worker) must not leave the producer
        // waiting on a full window: the finally below cancels it before waiting for it.
        using var stopProducer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken producerToken = stopProducer.Token;
        var producer = Task.Run(async () =>
        {
            try
            {
                foreach (FileWorkItem item in items)
                {
                    if (producerToken.IsCancellationRequested) break;

                    Task<WorkResult> resultTask;
                    if (ZipEntryWriter.NameProblem(item.EntryName, item.SourcePath) is { } nameProblem)
                    {
                        resultTask = Task.FromResult(WorkResult.ForError(item.SourcePath, nameProblem, null));
                    }
                    else if (item.Kind == FileWorkKind.DirectoryPlaceholder)
                    {
                        resultTask = Task.FromResult(WorkResult.ForDirectoryPlaceholder(item.EntryName, item.LastWriteTime));
                    }
                    else if (chunked is not null && item.FileSize > InMemoryCompressByteThreshold
                        && await ProduceChunksAsync(item, chunked, computeGate, pipeline.Writer, dispatchedTasks, producerToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                    else
                    {
                        // T-F602: a file that shrank to the in-memory size since the walk comes here too.
                        await computeGate.WaitAsync(producerToken).ConfigureAwait(false);
                        resultTask = chunked?.LargeFileGate is { } oneReader
                            ? await ReadThenCompressAsync(item, chunked, oneReader, computeGate, producerToken).ConfigureAwait(false)
                            : RunGatedAsync(item, compressInMemory, computeGate, producerToken);
                        dispatchedTasks.TryAdd(resultTask, 0);
                    }

                    await pipeline.Writer.WriteAsync(resultTask, producerToken).ConfigureAwait(false);
                }
                pipeline.Writer.Complete();
            }
            catch (Exception ex) // The producer's failure, a cancel included, completes the pipeline; the consumer rethrows it
            {
                pipeline.Writer.Complete(ex);
            }
        }, producerToken);

        int entries;
        try
        {
            await using ZipEntryWriter writer = target.Open(pause);
            var streamed = new StreamedFile();

            await foreach (Task<WorkResult>? task in pipeline.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // T-F578: between entries too, so a run of small in-memory entries stops; their
                // workers then stop once the window is full.
                if (pause is not null)
                    await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
                WorkResult result = await task.ConfigureAwait(false);
                if (streamed.Open && result.Kind is not (WorkResultKind.Chunk or WorkResultKind.Error))
                    throw new InvalidOperationException($"'{result.EntryName}' came between the chunks of '{streamed.SourcePath}'.");

                switch (result.Kind)
                {
                    case WorkResultKind.Chunk:
                        if (await WriteChunkAsync(writer, result, streamed, chunked!, cancellationToken).ConfigureAwait(false) is { } failed)
                            reportError(CoreMessages.Error(failed.SourcePath, failed.ErrorText!, failed.ErrorException));
                        break;

                    case WorkResultKind.Compressed:
                        await writer.WriteCompressedEntryAsync(result.EntryName, result.Compressed, result.LastWriteTime, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case WorkResultKind.DirectoryPlaceholder:
                        await writer.WriteDirectoryPlaceholderAsync(result.EntryName, result.LastWriteTime, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case WorkResultKind.Error:
                        // T-F597: a file that failed between its chunks leaves nothing in the archive.
                        if (streamed.Open)
                        {
                            writer.AbandonStreamedEntry();
                            streamed.Open = false;
                        }
                        reportError(CoreMessages.Error(result.SourcePath,
                            result.ErrorText ?? CoreMessages.Text(MessageCode.UnknownArchivingError), result.ErrorException));
                        break;
                }
                dispatchedTasks.TryRemove(task, out _);
            }

            await producer.ConfigureAwait(false);
            if (writer.IsSequential)
                await writer.FinishArchiveAsync(cancellationToken).ConfigureAwait(false);
            entries = writer.EntryCount;

            // Real progress (see ProgressTracker) is reported live by the compression workers
            // themselves and clamped to 99% there — this is the only place that ever reports 100%,
            // once every entry has actually been drained and written, not merely once accumulated
            // compressed bytes reach totalBytes (a skipped/errored source file would otherwise leave
            // a permanent gap and the dialog would never reach 100).
            if (progress != null && totalBytes > 0)
            {
                progress.Report(new ProgressReport { Percent = 100, BytesTransferred = totalBytes, TotalBytes = totalBytes });
            }
        }
        finally
        {
            // Wait for the producer and every dispatched task to finish (the merge may have stopped
            // early, on cancellation or a failure), so none still runs or holds a source once this returns.
            await stopProducer.CancelAsync().ConfigureAwait(false);
            try { await producer.ConfigureAwait(false); } catch { /* best-effort */ }
            foreach (Task<WorkResult> dispatched in dispatchedTasks.Keys)
            {
                try { await dispatched.ConfigureAwait(false); } catch { /* best-effort */ }
                // T-F602: a last chunk's source never written (cancel, failure) is released here; a
                // written one was already disposed, and a second Dispose does nothing.
                if (dispatched.IsCompletedSuccessfully && dispatched.Result.Source is { } source)
                    await source.DisposeAsync().ConfigureAwait(false);
            }
        }
        return entries;
    }

    /// <summary>T-F606: where the archive goes - the file at <see cref="Path"/>, or <see cref="Stream"/> when there is one.</summary>
    internal readonly record struct ArchiveTarget(string Path, Stream? Stream = null)
    {
        public static implicit operator ArchiveTarget(string path) => new(path);

        public ZipEntryWriter Open(PauseGate? pause) =>
            Stream is null ? new ZipEntryWriter(Path) { Pause = pause } : ZipEntryWriter.ToStream(Stream, pause);
    }

    /// <summary>T-F597: what the pipeline needs to deflate a large file in chunks.</summary>
    internal sealed record ChunkedDeflate(
        ChunkBufferPool Buffers, DeflateEncoderPool Deflaters, FileShare SourceShare,
        Func<SafeFileHandle, long, bool> ShouldStore, Action<long, string>? OnRead, Action<string, int>? AfterChunkRead,
        Action<string, int>? BeforeChunkDeflate, SemaphoreSlim? LargeFileGate, string? Password, PauseGate? Pause,
        Func<FileWorkItem, ArraySegment<byte>, CancellationToken, Task<WorkResult>> CompressRead, Action<string>? WhileSmallFileRead)
    {
        /// <summary>T-F606: a file that would be stored is written as deflate's stored blocks: an
        /// archive sent to a stream has no Stored entry whose size comes after its data.</summary>
        public bool StoredAsDeflate { get; init; }
    }

    // T-F595: what a small file's read may hold - one byte past the in-memory size, so a file that
    // grew past it since the walk is still found by the compressor's length check (T-F602).
    private const int SmallReadLength = (int)InMemoryCompressByteThreshold + 1;

    /// <summary>
    /// T-F595: on a disk with a seek penalty, a small file is read here, by the producer, holding
    /// <paramref name="oneReader"/> (T-F359's gate, shared across archives by T-F497) for the read
    /// only; its compression then runs on a worker from memory. One file is read at a time, in walk
    /// order, and no worker ever waits on the gate: a worker that did would hold a compute slot the
    /// producer, holding the gate for a large file, waits for. The slot taken for the file is
    /// released here when the read fails, else when its compression ends.
    /// </summary>
    private static async Task<Task<WorkResult>> ReadThenCompressAsync(
        FileWorkItem item, ChunkedDeflate chunked, SemaphoreSlim oneReader, SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SmallReadLength);
        int length;
        try
        {
            await oneReader.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                length = ReadSmallFile(item.SourcePath, chunked.SourceShare, buffer.AsSpan(0, SmallReadLength), chunked.WhileSmallFileRead);
            }
            finally
            {
                oneReader.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            computeGate.Release();
            return Task.FromResult(ReadFailed(item, ex));
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            computeGate.Release();
            throw;
        }
        return CompressHeldAsync(item, buffer, length, chunked.CompressRead, computeGate, cancellationToken);
    }

    private static async Task<WorkResult> CompressHeldAsync(
        FileWorkItem item, byte[] buffer, int length, Func<FileWorkItem, ArraySegment<byte>, CancellationToken, Task<WorkResult>> compress,
        SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        try
        {
            return await compress(item, new ArraySegment<byte>(buffer, 0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            computeGate.Release();
        }
    }

    private static int ReadSmallFile(string sourcePath, FileShare share, Span<byte> buffer, Action<string>? whileRead)
    {
        using var file = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, share, bufferSize: 0, useAsync: false);
        whileRead?.Invoke(sourcePath);
        return file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    }

    // T-F597: the merge's state between the chunks of one file.
    private sealed class StreamedFile
    {
        public bool Open { get; set; }
        public string SourcePath { get; set; } = "";
        public uint Crc { get; set; }
        public long Compressed { get; set; }
        public long NextIndex { get; set; }
    }

    /// <summary>
    /// T-F597: reads <paramref name="item"/> in order, one chunk per compute slot, and queues a task
    /// that deflates each, or, T-F598, only takes its CRC when the store probe says the file is
    /// stored. Reading here, not on the workers, keeps one sequential read per file (scattered
    /// reads would move a disk head between them, T-F595), reads a stored file once (before, a
    /// worker read it for its CRC and the merge again to copy it), and puts the check that the file
    /// stayed the size it had when opened in one place. False when the file is no longer larger
    /// than one in-memory entry. T-F602: the handle goes with the file's last chunk to the merge,
    /// which needs it only to store a file its chunks did not shrink (T-F299); it stays open until
    /// then, so no writer can change the file in between without -ssw.
    /// </summary>
    private static async Task<bool> ProduceChunksAsync(
        FileWorkItem item, ChunkedDeflate chunked, SemaphoreSlim computeGate, ChannelWriter<Task<WorkResult>> pipeline,
        ConcurrentDictionary<Task<WorkResult>, byte> dispatchedTasks, CancellationToken cancellationToken)
    {
        // The open, the length and the store probe's reads are this file's to fail, as an in-memory
        // file's are: one error for it, the rest of the archive goes on.
        FileStream? file = null;
        FixedLengthSource source;
        long size;
        ushort method;
        try
        {
            file = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, chunked.SourceShare, bufferSize: 0, FileOptions.SequentialScan);
            // FixedLengthSource throws once the file is shorter or longer than it was at its open (T-F579).
            source = new FixedLengthSource(file, item.SourcePath, pause: null, onBytes: _ => { }, leaveOpen: true);
            size = source.Length;
            if (size <= InMemoryCompressByteThreshold)
            {
                await file.DisposeAsync().ConfigureAwait(false);
                return false;
            }
            method = chunked.ShouldStore(file.SafeFileHandle, size) ? ZipEntryWriter.StoredMethod : ZipEntryWriter.DeflateMethod;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (file is not null)
                await file.DisposeAsync().ConfigureAwait(false);
            await pipeline.WriteAsync(Task.FromResult(ReadFailed(item, ex)), cancellationToken).ConfigureAwait(false);
            return true;
        }

        bool handedOver = false;
        try
        {
            // T-F359: on a disk with a seek penalty, one large file is read at a time, across archives too (T-F497).
            if (chunked.LargeFileGate is { } largeFileGate)
                await largeFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                handedOver = await ProduceFileChunksAsync(item, file, source, size, method, chunked, computeGate, pipeline, dispatchedTasks, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                chunked.LargeFileGate?.Release();
            }
            return true;
        }
        finally
        {
            if (!handedOver)
                await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    // True once the last chunk's task holds the handle: it, or the pipeline's end, closes it.
    private static async Task<bool> ProduceFileChunksAsync( // NOSONAR: S107 - ProduceChunksAsync's state, split from it for its gate
        FileWorkItem item, FileStream file, FixedLengthSource source, long size, ushort method, ChunkedDeflate chunked, SemaphoreSlim computeGate,
        ChannelWriter<Task<WorkResult>> pipeline, ConcurrentDictionary<Task<WorkResult>, byte> dispatchedTasks, CancellationToken cancellationToken)
    {
        int chunkBytes = chunked.Buffers.ChunkBytes;
        long offset = 0;
        long index = 0;
        bool last = false;
        while (!last)
        {
            // T-F578: a pause stops the reading here, at the next chunk, not once the window is full.
            if (chunked.Pause is { } pause)
                await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
            await computeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            NativeBuffer input = chunked.Buffers.Rent();
            int wanted = (int)Math.Min(chunkBytes, size - offset);
            last = offset + wanted == size;
            WorkResult? failure = null;
            try
            {
                source.ReadExactly(input.Memory.Span[..wanted]);
                if (last)
                    source.ReadByte();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = ReadFailed(item, ex);
            }
            if (failure is not null)
            {
                chunked.Buffers.Return(input);
                computeGate.Release();
                await pipeline.WriteAsync(Task.FromResult(failure), cancellationToken).ConfigureAwait(false);
                return false;
            }

            chunked.OnRead?.Invoke(wanted, item.EntryName);
            chunked.AfterChunkRead?.Invoke(item.EntryName, (int)index);
            var piece = new ChunkPiece(item, size, index, input, wanted, last ? file : null);
            Task<WorkResult> task = method == ZipEntryWriter.StoredMethod
                ? StoreChunkAsync(piece, chunked, computeGate, cancellationToken)
                : DeflateChunkAsync(piece, chunked, computeGate, cancellationToken);
            dispatchedTasks.TryAdd(task, 0);
            await pipeline.WriteAsync(task, cancellationToken).ConfigureAwait(false);
            offset += wanted;
            index++;
        }
        return true;
    }

    /// <summary>One chunk as the producer read it; <see cref="Source"/> is the file's handle on its last chunk only.</summary>
    private sealed record ChunkPiece(FileWorkItem Item, long FileSize, long Index, NativeBuffer Input, int Length, FileStream? Source)
    {
        public bool IsLast => Source is not null;
    }

    private static WorkResult ReadFailed(FileWorkItem item, Exception ex) => ex is UnauthorizedAccessException
        ? WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex)
        : WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);

    // Releases the compute slot and the read buffer however the deflate ends, as RunGatedAsync does;
    // the last chunk's handle goes with its result, or is closed here when there is none.
    private static async Task<WorkResult> DeflateChunkAsync(
        ChunkPiece piece, ChunkedDeflate chunked, SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        bool handedOver = false;
        try
        {
            WorkResult chunk = await Task.Run(() =>
            {
                chunked.BeforeChunkDeflate?.Invoke(piece.Item.EntryName, (int)piece.Index);
                ReadOnlySpan<byte> input = piece.Input.Memory.Span[..piece.Length];
                var crc = new Crc32.Accumulator();
                crc.Update(input);
                NativeBuffer output = chunked.Buffers.Rent();
                DeflateEncoderPool.Deflater deflater = chunked.Deflaters.Rent();
                int written;
                try
                {
                    written = deflater.CompressChunk(input, output.Memory.Span, piece.IsLast);
                }
                catch
                {
                    deflater.Dispose();
                    throw;
                }
                chunked.Deflaters.Return(deflater);
                return WorkResult.ForChunk(piece.Item, piece.FileSize, piece.Index, output, written, piece.Length, crc.Finish(),
                    ZipEntryWriter.DeflateMethod, piece.Source);
            }, cancellationToken).ConfigureAwait(false);
            handedOver = true;
            return chunk;
        }
        finally
        {
            if (!handedOver && piece.Source is { } source)
                await source.DisposeAsync().ConfigureAwait(false);
            chunked.Buffers.Return(piece.Input);
            computeGate.Release();
        }
    }

    // T-F598: a stored chunk is its own read buffer, handed to the merge, which returns it once written.
    private static async Task<WorkResult> StoreChunkAsync(
        ChunkPiece piece, ChunkedDeflate chunked, SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        bool handedOver = false;
        try
        {
            WorkResult chunk = await Task.Run(() =>
            {
                chunked.BeforeChunkDeflate?.Invoke(piece.Item.EntryName, (int)piece.Index);
                var crc = new Crc32.Accumulator();
                ReadOnlySpan<byte> input = piece.Input.Memory.Span[..piece.Length];
                crc.Update(input);
                if (!chunked.StoredAsDeflate)
                {
                    return WorkResult.ForChunk(piece.Item, piece.FileSize, piece.Index, piece.Input, piece.Length, piece.Length, crc.Finish(),
                        ZipEntryWriter.StoredMethod, piece.Source);
                }
                NativeBuffer output = chunked.Buffers.Rent();
                int written = StoredDeflateBlocks.Write(input, output.Memory.Span, piece.IsLast);
                chunked.Buffers.Return(piece.Input);
                return WorkResult.ForChunk(piece.Item, piece.FileSize, piece.Index, output, written, piece.Length, crc.Finish(),
                    ZipEntryWriter.DeflateMethod, piece.Source);
            }, cancellationToken).ConfigureAwait(false);
            handedOver = true;
            return chunk;
        }
        finally
        {
            if (!handedOver)
            {
                chunked.Buffers.Return(piece.Input);
                if (piece.Source is { } source)
                    await source.DisposeAsync().ConfigureAwait(false);
            }
            computeGate.Release();
        }
    }

    /// <summary>
    /// T-F597: writes one deflated chunk. The first starts the entry, the last completes its header;
    /// a file whose chunks did not shrink it is stored instead (T-F299), copied from the handle its
    /// chunks were read through (T-F602), which the last chunk brings and this closes. Encrypted, a
    /// source that no longer matches the CRC its chunks gave, or cannot be read, is left out: the
    /// error is returned.
    /// </summary>
    private static async Task<WorkResult?> WriteChunkAsync(
        ZipEntryWriter writer, WorkResult chunk, StreamedFile streamed, ChunkedDeflate chunked, CancellationToken cancellationToken)
    {
        if (chunk.ChunkIndex == 0)
        {
            if (streamed.Open)
                throw new InvalidOperationException($"'{chunk.SourcePath}' started inside '{streamed.SourcePath}'.");
            writer.BeginStreamedEntry(chunk.EntryName, chunk.LastWriteTime, chunk.UncompressedSize, chunk.Method, chunked.Password);
            (streamed.Open, streamed.SourcePath, streamed.Crc, streamed.Compressed, streamed.NextIndex) = (true, chunk.SourcePath, chunk.Crc32, 0, 1);
        }
        else if (!streamed.Open || streamed.SourcePath != chunk.SourcePath || chunk.ChunkIndex != streamed.NextIndex)
        {
            // The one producer queues a file's chunks in order; anything else would put bytes out of place.
            throw new InvalidOperationException($"Chunk {chunk.ChunkIndex} of '{chunk.SourcePath}' came out of order.");
        }
        else
        {
            streamed.Crc = Crc32.Combine(streamed.Crc, chunk.Crc32, chunk.ChunkSourceLength);
            streamed.NextIndex++;
        }

        NativeBuffer buffer = chunk.ChunkBuffer!;
        await writer.AppendStreamedAsync(buffer.Memory[..chunk.ChunkLength], cancellationToken).ConfigureAwait(false);
        chunked.Buffers.Return(buffer);
        streamed.Compressed += chunk.ChunkLength;
        if (!chunk.IsLastChunk)
            return null;

        streamed.Open = false;
        FileStream source = chunk.Source ?? throw new InvalidOperationException($"The last chunk of '{chunk.SourcePath}' came without its source.");
        await using (source.ConfigureAwait(false))
        {
            // T-F606: sent to a stream, what is written stays, as 7-Zip's chunks do.
            if (writer.IsSequential || chunk.Method == ZipEntryWriter.StoredMethod || streamed.Compressed < chunk.UncompressedSize)
            {
                writer.FinishStreamedEntry(streamed.Crc);
                return null;
            }

            writer.AbandonStreamedEntry();
            source.Seek(0, SeekOrigin.Begin);
            // T-F599: encrypted, the header comes after the data, so a source that changed is left out with its error.
            if (chunked.Password is not null)
            {
                return await writer.WriteEncryptedStoredEntryFromSourceAsync(
                    chunk.EntryName, source, chunk.UncompressedSize, streamed.Crc, chunk.LastWriteTime, chunked.Password, cancellationToken)
                    .ConfigureAwait(false) is { } failed
                    ? ReadFailed(new FileWorkItem(chunk.SourcePath, chunk.EntryName, FileWorkKind.File, chunk.UncompressedSize, chunk.LastWriteTime), failed)
                    : null;
            }

            // As T-F357's stored copy: a failure while copying (the source changed under -ssw, the
            // archive's disk is full) fails the run, since the header before the data cannot be taken back.
            await writer.WriteStoredEntryFromSourceAsync(chunk.EntryName, source, chunk.UncompressedSize, streamed.Crc, chunk.LastWriteTime, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }
    }

    private static async Task<WorkResult> RunGatedAsync(
        FileWorkItem item, Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressor,
        SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        try
        {
            return await compressor(item, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            computeGate.Release();
        }
    }

    internal static Task<WorkResult> CompressEligibleFileAsync(
        FileWorkItem item, CompressionSettings settings, DeflateEncoderPool deflaters, ProgressTracker? tracker,
        CancellationToken cancellationToken) =>
        Task.Run(() => CompressInMemory(item, tracker, () => CompressSmallFile(item.SourcePath, settings, deflaters), cancellationToken), cancellationToken);

    // T-F595: a small file the producer already read.
    private static Task<WorkResult> CompressReadFileAsync(
        FileWorkItem item, ArraySegment<byte> read, CompressionSettings settings, DeflateEncoderPool deflaters, ProgressTracker? tracker,
        CancellationToken cancellationToken) =>
        Task.Run(() => CompressInMemory(item, tracker, () =>
        {
            using var stream = new MemoryStream(read.Array!, read.Offset, read.Count, writable: false); // ! - CompressHeldAsync builds it over its buffer
            return CompressStream(stream, settings, deflaters);
        }, cancellationToken), cancellationToken);

    private static WorkResult CompressInMemory(FileWorkItem item, ProgressTracker? tracker, Func<CompressedEntryData> compress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            CompressedEntryData compressed = compress();
            // In-memory files are small (<= InMemoryCompressByteThreshold) and compressed in one
            // shot, not chunked — a single report on completion is enough; they never cause the
            // "frozen mid-file" symptom the chunks' per-chunk reporting fixes.
            tracker?.ReportBytes(compressed.UncompressedLength, item.EntryName);
            return WorkResult.ForCompressed(item.EntryName, compressed, item.LastWriteTime);
        }
        catch (IOException ex)
        {
            return WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex);
        }
    }

    // T-F271: unbuffered — ZipEntryCompressor reads in its own 8 KiB chunks, so a FileStream buffer
    // only added a fresh 64 KiB array per file (gen0 churn across thousands of small files).
    // T-F318: a deflater whose compression threw is disposed, never returned to the pool.
    // T-F602: read at most the in-memory size: a file that grew past it since the walk, or grows while
    // read, is its error; memory never follows a file's size.
    internal static CompressedEntryData CompressSmallFile(string sourcePath, CompressionSettings settings, DeflateEncoderPool deflaters)
    {
        using var fileStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            settings.SourceShare, bufferSize: 0, useAsync: false);
        settings.WhileSmallFileRead?.Invoke(sourcePath);
        return CompressStream(fileStream, settings, deflaters);
    }

    private static CompressedEntryData CompressStream(Stream source, CompressionSettings settings, DeflateEncoderPool deflaters)
    {
        if (settings.Level == CompressionLevel.NoCompression)
            return ZipEntryCompressor.Compress(source, settings.Level, settings.Password, maxLength: InMemoryCompressByteThreshold);

        DeflateEncoderPool.Deflater deflater = deflaters.Rent();
        CompressedEntryData compressed;
        try
        {
            compressed = ZipEntryCompressor.Compress(source, settings.Level, settings.Password, deflater, InMemoryCompressByteThreshold);
        }
        catch
        {
            deflater.Dispose();
            throw;
        }
        deflaters.Return(deflater);
        return compressed;
    }
}
