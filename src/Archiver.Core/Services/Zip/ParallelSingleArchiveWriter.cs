using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F35: the gated, parallel-compress/single-threaded-write path for <c>SingleArchive</c> mode
/// (see <c>ZipArchiveService.ArchiveAsync</c>'s gate and DECISIONS.md's T-F35 entry). Small
/// files are compressed fully in memory on background workers; everything else is ALSO
/// compressed in parallel, but into a private temp file instead of a `byte[]` (T-F35 follow-up —
/// removes the earlier design's file-size ceiling, since a worker streaming a file into its own
/// temp file uses bounded memory regardless of file size, same as the original single-threaded
/// sequential path did). Chunk temp files live inside a per-operation, uniquely-named, hidden
/// subfolder created next to the destination archive (not scattered loose in that folder, and not
/// routed through the system-wide <c>%TEMP%</c> either) — on-device verification showed loose
/// chunk files visibly appearing/disappearing directly in the user's own destination folder
/// mid-operation, which reads as confusing rather than as an implementation detail; a shared
/// system <c>%TEMP%</c> location was considered and rejected in turn, since it can be on a
/// different, possibly smaller/fuller volume than the destination, and this design no longer has
/// any per-file size ceiling to keep that gap small. Same-volume-as-destination plus a hidden
/// folder gets both properties: natural disk-space locality and invisible-by-default in Explorer.
/// A single writer thread drains results strictly in enqueue order (not completion order), so
/// T-F31/T-F32 determinism holds by construction regardless of progress reporting. Progress itself
/// (T-F140 fix) is reported live, from every compression worker as it reads chunks — not only when
/// the single writer thread finishes draining a completed entry — since waiting for whole-file
/// completion left the reported percentage frozen for as long as a single large file took to
/// compress. This needs real <see cref="Interlocked"/> bookkeeping: see <see cref="ProgressTracker"/>.
/// </summary>
internal static class ParallelSingleArchiveWriter
{
    // Files at or below this size are compressed fully into memory (a `byte[]`); anything larger
    // is ALSO compressed in parallel, but streamed into a private temp file instead — bounding
    // per-worker memory to a fixed copy-buffer size regardless of file size. This is a memory-
    // shape boundary (buffer-in-RAM vs. buffer-on-disk), not a parallelism-eligibility boundary —
    // every non-placeholder file is compressed in parallel now. Lowered from an earlier 4 MiB once
    // the temp-file path removed the reason a size ceiling existed at all — see DECISIONS.md's
    // T-F35 follow-up entry.
    public const long InMemoryCompressByteThreshold = 1L * 1024 * 1024;

    /// <summary>
    /// T-F597: a deflated file larger than <see cref="InMemoryCompressByteThreshold"/> is read in
    /// chunks of this size and each is deflated on its own worker. Measured on .NET 11 (T-F597): 4 MiB
    /// costs +0.001 % on a 208 MB PDF and +0.07 % on 11 MiB of text at level 6 against one stream; 1 MiB
    /// costs +0.4 % on the text.
    /// </summary>
    public const int DefaultChunkBytes = 4 * 1024 * 1024;

    private const string ChunkFolderPrefix = ArchiveTempFile.ChunkFolderPrefix;
    private const int FileReadBufferSize = 65536;
    private const int CopyBufferSize = 81920;

    public static int ComputeWindowCapacity() => Math.Clamp(Environment.ProcessorCount, 2, 16);

    /// <summary>T-F411: <see cref="ArchiveOptions.MaxThreads"/>'s window - one is allowed (the
    /// compute gate is released as each file's compression ends, not when it is written).</summary>
    public static int ComputeWindowCapacity(int maxThreads) =>
        maxThreads > 0 ? Math.Min(maxThreads, 16) : ComputeWindowCapacity();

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
        public bool RequiresHandRolledWriter => Password is not null || Level == CompressionLevel.Fastest;

        /// <summary>
        /// T-F359: files that go through a chunk file are compressed one at a time - for a disk
        /// with a seek penalty, where several read and written side by side cost head movement.
        /// Files compressed in memory stay parallel, and the archive's bytes do not depend on this.
        /// </summary>
        public bool OneLargeFileAtATime { get; init; }

        /// <summary>T-F414: the name each source takes in the archive; null names it after itself.</summary>
        public SourceEntryNames? EntryNames { get; init; }

        public SourceEntryNames Names => EntryNames ?? SourceEntryNames.OwnNames;

        /// <summary>T-F411: <see cref="ArchiveOptions.MaxThreads"/>; 0 follows the core count.</summary>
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

        /// <summary>T-F411: <see cref="ArchiveOptions.StopOnUnreadableSource"/>; read by the
        /// one-archive-per-source loop, which commits each archive itself.</summary>
        public bool StopOnUnreadableSource { get; init; }

        public string NameOf(string sourcePath) => Names.For(sourcePath);
    }

    /// <summary>
    /// T-F140: thread-safe, time-throttled, monotonic byte-progress reporting shared across every
    /// concurrent compression worker. Workers call <see cref="ReportBytes"/> as they read chunks
    /// (or once, for a small in-memory file compressed in a single shot) — this is what makes the
    /// dialog move DURING compression of a large file instead of only once it's fully done. Reports
    /// are throttled to roughly every 100ms (not every chunk) to avoid flooding
    /// <c>IProgressDialog</c>'s COM/UI-thread marshaling under up to 16 concurrent workers, and are
    /// clamped to 99% here — the single writer thread can still be mid-copy on the last large temp
    /// file (or a skipped/errored source can leave a permanent byte-count gap) after every worker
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
            await using var _ = new ZipEntryWriter(tempPath);
            return 0;
        }

        IEnumerable<FileWorkItem> items = WorkItemEnumerator.Enumerate(sortedSourcePaths, settings.Names, callbacks.ReportSkipped, callbacks.ReportError);

        // A per-operation hidden subfolder next to the destination archive — not loose files
        // scattered in that folder (confusing, per on-device verification), and not the system
        // %TEMP% either (a different, possibly smaller/fuller volume than the destination, which
        // matters now that there's no per-file size ceiling). The unique part keeps two concurrent
        // archive operations targeting the same destination folder from colliding; the owner tag
        // lets the next run remove a folder a killed run left (T-F263): the callers sweep the folder
        // through ArchiveTempFile before they come here. T-F497: made only when a file needs it.
        string destinationDir = Path.GetDirectoryName(tempPath) is { Length: > 0 } dir ? dir : ".";
        var chunkDirectory = new Lazy<string>(() =>
        {
            string path = Path.Combine(destinationDir, TempOwner.NewName(ChunkFolderPrefix));
            Directory.CreateDirectory(path);
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            return path;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        var tracker = new ProgressTracker(progress, totalBytes);

        // Both disposed only after RunPipelineAsync, which waits for every compression it started;
        // a shared pool is its run's to dispose.
        if (settings.Deflaters is { } shared && shared.Level != settings.Level)
            throw new ArgumentException($"A {shared.Level} pool for a {settings.Level} archive.", nameof(settings));
        using DeflateEncoderPool? own = settings.Deflaters is null ? new DeflateEncoderPool(settings.Level) : null;
        DeflateEncoderPool deflaters = settings.Deflaters ?? own!;
        using SemaphoreSlim? ownGate = settings.OneLargeFileAtATime && settings.LargeFileGate is null ? new SemaphoreSlim(1, 1) : null;
        SemaphoreSlim? largeFileGate = settings.OneLargeFileAtATime ? settings.LargeFileGate ?? ownGate : null;
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile =
            (item, ct) => CompressToTempFileAsync(item, chunkDirectory.Value, settings, tracker, ct);
        if (largeFileGate is not null)
            compressToTempFile = OneAtATime(compressToTempFile, largeFileGate);

        // T-F598: at NoCompression every large file goes through the chunks, stored. T-F599: an
        // encrypted one too, encrypted by the merge as it appends the chunks.
        var chunked = new ChunkedDeflate(
            settings.ChunkBuffers ?? new ChunkBufferPool(settings.ChunkBytes), deflaters, settings.SourceShare,
            (handle, length) => settings.Level == CompressionLevel.NoCompression || ZipStorePredictor.ShouldStore(handle, length, settings.Level),
            tracker.ReportBytes, settings.AfterChunkRead, settings.BeforeChunkDeflate, largeFileGate, settings.Password, settings.Pause);

        try
        {
            return await RunPipelineAsync(
                    tempPath, items,
                    (item, ct) => CompressEligibleFileAsync(item, settings, deflaters, tracker, ct),
                    compressToTempFile,
                    settings.WindowCapacity, totalBytes, progress, callbacks.ReportError, cancellationToken,
                    onCopied: tracker.ReportBytes, pause: settings.Pause, chunked: chunked)
                .ConfigureAwait(false);
        }
        finally
        {
            // The inner pipeline already deletes every individual chunk file it created (see
            // RunPipelineAsync's own cleanup) — this just removes the now-empty per-operation
            // folder itself.
            if (chunkDirectory.IsValueCreated)
                await TryDeleteEmptyDirectoryWithRetryAsync(chunkDirectory.Value).ConfigureAwait(false);
        }
    }

    internal static Func<FileWorkItem, CancellationToken, Task<WorkResult>> OneAtATime(
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compress, SemaphoreSlim gate) =>
        async (item, cancellationToken) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await compress(item, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        };

    // A single-attempt Directory.Delete here regularly left an empty ".pakko-tmp-..." folder
    // behind next to the destination archive (real on-device report, 2026-08-08) — the same class
    // of transient handle-open race T-F96/T-F141 already documented (AV real-time scanner, cloud-
    // sync client, Search Indexer briefly touching a just-emptied folder). Three short-spaced
    // attempts absorbs that window; if the folder is still gone after them, leave it rather than
    // risk deleting content that isn't ours.
    private static async Task TryDeleteEmptyDirectoryWithRetryAsync(string directoryPath)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                Directory.Delete(directoryPath);
                return;
            }
            catch when (attempt < maxAttempts)
            {
                await Task.Delay(50 * attempt).ConfigureAwait(false);
            }
            catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// The core dispatch/drain pipeline, decoupled from real file compression so whitebox tests
    /// can inject a controllable <paramref name="compressInMemory"/> and a small
    /// <paramref name="windowCapacity"/> to prove backpressure actually engages (see
    /// ParallelSingleArchiveWriterTests) instead of only trusting the production numbers.
    /// </summary>
    // T-F147: complexity/param-count both left as-is deliberately — the switch's two heaviest
    // cases are already extracted (WriteTempFileResultAsync), and every remaining branch here
    // exists because of a specific, previously-debugged race (the dispatchedTasks-await-before-
    // sweep ordering in the outer finally, the computeGate concurrency fix documented inline
    // above) — see CONVENTIONS.md's "Method Complexity & Parameter Count" section for why this
    // project doesn't force a split here. The 9 parameters are the same "decoupled for whitebox
    // testing" design this method's own doc comment already explains, not accidental sprawl.
    internal static async Task<int> RunPipelineAsync( // NOSONAR: S3776, S107 — see comment above
        string tempPath,
        IEnumerable<FileWorkItem> items,
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressInMemory,
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressToTempFile,
        int windowCapacity,
        long totalBytes,
        IProgress<ProgressReport>? progress,
        Action<ArchiveError> reportError,
        CancellationToken cancellationToken,
        Action<long, string>? onCopied = null,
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

        // Temp files created by compressToTempFile workers, tracked so a cancelled/failed run
        // never leaves orphans behind — normal consumption removes an entry once the writer has
        // copied and deleted it; anything still here when the pipeline ends (any reason) is swept
        // in the outer finally below.
        var pendingTempFiles = new ConcurrentDictionary<string, byte>();

        // Every dispatched compress task, tracked so the outer finally can wait for all of them
        // to actually finish before sweeping pendingTempFiles. Without this, a straggler task
        // still writing its temp file at the moment the consumer loop exits (e.g. cancellation)
        // could add to pendingTempFiles AFTER the sweep already ran and returned — a real race
        // caught by a test that failed intermittently under full-suite parallel load, not just
        // in isolation, before this fix. T-F501: only the tasks not yet written - a written one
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
                        await computeGate.WaitAsync(producerToken).ConfigureAwait(false);
                        bool inMemory = item.FileSize <= InMemoryCompressByteThreshold;
                        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressor = inMemory ? compressInMemory : compressToTempFile;
                        resultTask = RunGatedAsync(item, compressor, computeGate, pendingTempFiles, producerToken);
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
            await using var writer = new ZipEntryWriter(tempPath) { Pause = pause };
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

                    case WorkResultKind.TempFileCompressed:
                        await WriteTempFileResultAsync(writer, result, pendingTempFiles, cancellationToken).ConfigureAwait(false);
                        break;

                    case WorkResultKind.SourceStored:
                        await WriteSourceStoredResultAsync(writer, result, onCopied, cancellationToken).ConfigureAwait(false);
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
            // Wait for the producer and every dispatched compress task to actually finish before
            // sweeping — otherwise a straggler task still writing its temp file at this exact
            // moment (e.g. the consumer loop exited early on cancellation, before draining
            // everything the producer had already dispatched) could add to pendingTempFiles AFTER
            // the sweep below already ran, leaving a real orphaned temp file on disk.
            await stopProducer.CancelAsync().ConfigureAwait(false);
            try { await producer.ConfigureAwait(false); } catch { /* best-effort */ }
            foreach (Task<WorkResult> dispatched in dispatchedTasks.Keys)
            {
                try { await dispatched.ConfigureAwait(false); } catch { /* best-effort */ }
                // T-F357: a source never copied (cancel, failure) is released here; a copied one
                // was already disposed, and a second Dispose does nothing.
                if (dispatched.IsCompletedSuccessfully && dispatched.Result.Source is { } source)
                    await source.DisposeAsync().ConfigureAwait(false);
            }

            // Best-effort sweep: anything still tracked here was produced by a worker but never
            // reached (or was fully processed by) the consumer loop above — e.g. cancellation or
            // an unhandled exception cut the operation short after some temp files were written.
            foreach (string leftoverPath in pendingTempFiles.Keys)
            {
                try { File.Delete(leftoverPath); } catch { /* best-effort */ }
            }
        }
        return entries;
    }

    /// <summary>T-F597: what the pipeline needs to deflate a large file in chunks.</summary>
    internal sealed record ChunkedDeflate(
        ChunkBufferPool Buffers, DeflateEncoderPool Deflaters, FileShare SourceShare,
        Func<SafeFileHandle, long, bool> ShouldStore, Action<long, string>? OnRead, Action<string, int>? AfterChunkRead,
        Action<string, int>? BeforeChunkDeflate, SemaphoreSlim? LargeFileGate, string? Password, PauseGate? Pause);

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
    /// than one in-memory entry.
    /// </summary>
    private static async Task<bool> ProduceChunksAsync(
        FileWorkItem item, ChunkedDeflate chunked, SemaphoreSlim computeGate, ChannelWriter<Task<WorkResult>> pipeline,
        ConcurrentDictionary<Task<WorkResult>, byte> dispatchedTasks, CancellationToken cancellationToken)
    {
        // The open, the length and the store probe's reads are this file's to fail, as on the
        // chunk-file path: one error for it, the rest of the archive goes on.
        FileStream? file = null;
        FixedLengthSource source;
        long size;
        ushort method;
        try
        {
            file = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, chunked.SourceShare, bufferSize: 0, FileOptions.SequentialScan);
            // FixedLengthSource throws once the file is shorter or longer than it was at its open (T-F579).
            source = new FixedLengthSource(file, item.SourcePath, pause: null, onBytes: _ => { });
            size = source.Length;
            if (size <= InMemoryCompressByteThreshold)
            {
                await source.DisposeAsync().ConfigureAwait(false);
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

        await using (source.ConfigureAwait(false))
        {
            // T-F359: on a disk with a seek penalty, one large file is read at a time, across archives too (T-F497).
            if (chunked.LargeFileGate is { } largeFileGate)
                await largeFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ProduceFileChunksAsync(item, source, size, method, chunked, computeGate, pipeline, dispatchedTasks, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                chunked.LargeFileGate?.Release();
            }
            return true;
        }
    }

    private static async Task ProduceFileChunksAsync( // NOSONAR: S107 - ProduceChunksAsync's state, split from it for its gate
        FileWorkItem item, FixedLengthSource source, long size, ushort method, ChunkedDeflate chunked, SemaphoreSlim computeGate,
        ChannelWriter<Task<WorkResult>> pipeline, ConcurrentDictionary<Task<WorkResult>, byte> dispatchedTasks, CancellationToken cancellationToken)
    {
        int chunkBytes = chunked.Buffers.ChunkBytes;
        long offset = 0;
        for (long index = 0; ; index++)
        {
            // T-F578: a pause stops the reading here, at the next chunk, not once the window is full.
            if (chunked.Pause is { } pause)
                await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
            await computeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            byte[] input = chunked.Buffers.Rent();
            int wanted = (int)Math.Min(chunkBytes, size - offset);
            bool last = offset + wanted == size;
            WorkResult? failure = null;
            try
            {
                source.ReadExactly(input.AsSpan(0, wanted));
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
                return;
            }

            chunked.OnRead?.Invoke(wanted, item.EntryName);
            chunked.AfterChunkRead?.Invoke(item.EntryName, (int)index);
            Task<WorkResult> task = method == ZipEntryWriter.StoredMethod
                ? StoreChunkAsync(item, size, index, last, input, wanted, chunked, computeGate, cancellationToken)
                : DeflateChunkAsync(item, size, index, last, input, wanted, chunked, computeGate, cancellationToken);
            dispatchedTasks.TryAdd(task, 0);
            await pipeline.WriteAsync(task, cancellationToken).ConfigureAwait(false);
            offset += wanted;
            if (last)
                return;
        }
    }

    private static WorkResult ReadFailed(FileWorkItem item, Exception ex) => ex is UnauthorizedAccessException
        ? WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex)
        : WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);

    // Releases the compute slot and the read buffer however the deflate ends, as RunGatedAsync does.
    private static async Task<WorkResult> DeflateChunkAsync( // NOSONAR: S107 - one chunk's independent fields
        FileWorkItem item, long fileSize, long index, bool last, byte[] input, int length,
        ChunkedDeflate chunked, SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() =>
            {
                chunked.BeforeChunkDeflate?.Invoke(item.EntryName, (int)index);
                var crc = new Crc32.Accumulator();
                crc.Update(input.AsSpan(0, length));
                byte[] output = chunked.Buffers.Rent();
                DeflateEncoderPool.Deflater deflater = chunked.Deflaters.Rent();
                int written;
                try
                {
                    written = deflater.CompressChunk(input.AsSpan(0, length), output, last);
                }
                catch
                {
                    deflater.Dispose();
                    throw;
                }
                chunked.Deflaters.Return(deflater);
                return WorkResult.ForChunk(item, fileSize, index, last, output, written, length, crc.Finish(), ZipEntryWriter.DeflateMethod);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            chunked.Buffers.Return(input);
            computeGate.Release();
        }
    }

    // T-F598: a stored chunk is its own read buffer, handed to the merge, which returns it once written.
    private static async Task<WorkResult> StoreChunkAsync( // NOSONAR: S107 - one chunk's independent fields
        FileWorkItem item, long fileSize, long index, bool last, byte[] input, int length,
        ChunkedDeflate chunked, SemaphoreSlim computeGate, CancellationToken cancellationToken)
    {
        bool handedOver = false;
        try
        {
            WorkResult chunk = await Task.Run(() =>
            {
                chunked.BeforeChunkDeflate?.Invoke(item.EntryName, (int)index);
                var crc = new Crc32.Accumulator();
                crc.Update(input.AsSpan(0, length));
                return WorkResult.ForChunk(item, fileSize, index, last, input, length, length, crc.Finish(), ZipEntryWriter.StoredMethod);
            }, cancellationToken).ConfigureAwait(false);
            handedOver = true;
            return chunk;
        }
        finally
        {
            if (!handedOver)
                chunked.Buffers.Return(input);
            computeGate.Release();
        }
    }

    /// <summary>
    /// T-F597: writes one deflated chunk. The first starts the entry, the last completes its header;
    /// a file whose chunks did not shrink it is stored from its source instead (T-F299), and if the
    /// source no longer matches the CRC its chunks gave, the entry is left out: the error is returned.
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

        byte[] buffer = chunk.ChunkBuffer!;
        await writer.AppendStreamedAsync(buffer.AsMemory(0, chunk.ChunkLength), cancellationToken).ConfigureAwait(false);
        chunked.Buffers.Return(buffer);
        streamed.Compressed += chunk.ChunkLength;
        if (!chunk.IsLastChunk)
            return null;

        streamed.Open = false;
        if (chunk.Method == ZipEntryWriter.StoredMethod || streamed.Compressed < chunk.UncompressedSize)
        {
            writer.FinishStreamedEntry(streamed.Crc);
            return null;
        }

        writer.AbandonStreamedEntry();
        var item = new FileWorkItem(chunk.SourcePath, chunk.EntryName, FileWorkKind.File, chunk.UncompressedSize, chunk.LastWriteTime);
        FileStream source;
        try
        {
            source = new FileStream(chunk.SourcePath, FileMode.Open, FileAccess.Read, chunked.SourceShare, bufferSize: 0, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReadFailed(item, ex);
        }

        await using (source.ConfigureAwait(false))
        {
            // T-F599: encrypted, the header comes after the data, so a source that changed is left out with its error.
            if (chunked.Password is not null)
            {
                return await writer.WriteEncryptedStoredEntryFromSourceAsync(
                    chunk.EntryName, source, chunk.UncompressedSize, streamed.Crc, chunk.LastWriteTime, chunked.Password, cancellationToken)
                    .ConfigureAwait(false) is { } changed ? ReadFailed(item, changed) : null;
            }

            // As T-F357's stored copy: a failure while copying (the source changed, the archive's disk
            // is full) fails the run, since a failed write to the archive is not this file's error.
            await writer.WriteStoredEntryFromSourceAsync(chunk.EntryName, source, chunk.UncompressedSize, streamed.Crc, chunk.LastWriteTime, cancellationToken)
                .ConfigureAwait(false);
        }
        return null;
    }


    // T-F141: FileShare.Read, not FileShare.None. This chunk file was already fully written and
    // closed by its worker (the write side's own FileShare.None, in CompressToTempFileAsync
    // below, is what actually prevents anyone from reading a half-written chunk) -- nothing about
    // this read-back needs exclusivity. Requesting it anyway meant a transient external reader
    // (AV real-time scanner, cloud-sync client's file watcher, Search Indexer -- the same class
    // of process T-F96 already documented racing AppPackages) touching a finished chunk in this
    // window threw a sharing-violation IOException here, uncaught, aborting the entire archive
    // operation instead of just this one entry. See DECISIONS.md's T-F141 entry.
    private static async Task WriteTempFileResultAsync(
        ZipEntryWriter writer, WorkResult result, ConcurrentDictionary<string, byte> pendingTempFiles, CancellationToken cancellationToken)
    {
        using (var tempStream = new FileStream(result.TempFilePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: CopyBufferSize, useAsync: false))
        {
            await writer.WriteCompressedEntryFromStreamAsync(
                    result.EntryName, tempStream, result.CompressedSize, result.UncompressedSize,
                    result.Crc32, new ZipEntryWriter.EntryMethod(result.Method, result.IsAesEncrypted),
                    result.LastWriteTime, cancellationToken)
                .ConfigureAwait(false);
        }
        TryDeleteTempFile(result.TempFilePath, pendingTempFiles);
    }

    private static async Task WriteSourceStoredResultAsync(
        ZipEntryWriter writer, WorkResult result, Action<long, string>? onCopied, CancellationToken cancellationToken)
    {
        using FileStream source = result.Source!;
        source.Seek(0, SeekOrigin.Begin);
        long copied = 0;
        long counted = 0;
        void CountCopied(long bytes)
        {
            copied += bytes;
            long due = (long)((UInt128)(ulong)copied * (ulong)result.CopyProgressBytes / (ulong)result.UncompressedSize);
            onCopied(due - counted, result.EntryName);
            counted = due;
        }
        Action<long>? onBytesWritten = result.CopyProgressBytes > 0 && result.UncompressedSize > 0 && onCopied is not null
            ? CountCopied
            : null;
        await writer.WriteStoredEntryFromSourceAsync(
                result.EntryName, source, result.UncompressedSize, result.Crc32, result.LastWriteTime, cancellationToken, onBytesWritten)
            .ConfigureAwait(false);
    }

    private static async Task<WorkResult> RunGatedAsync(
        FileWorkItem item, Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressor,
        SemaphoreSlim computeGate, ConcurrentDictionary<string, byte> pendingTempFiles, CancellationToken cancellationToken)
    {
        try
        {
            WorkResult result = await compressor(item, cancellationToken).ConfigureAwait(false);
            // A SourceStored result names a chunk only when its worker could not delete it.
            if (result.TempFilePath.Length > 0)
                pendingTempFiles.TryAdd(result.TempFilePath, 0);
            return result;
        }
        finally
        {
            computeGate.Release();
        }
    }

    internal static Task<WorkResult> CompressEligibleFileAsync(
        FileWorkItem item, CompressionSettings settings, DeflateEncoderPool deflaters, ProgressTracker? tracker,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CompressedEntryData compressed = CompressSmallFile(item.SourcePath, settings, deflaters);
                // In-memory files are small (<= InMemoryCompressByteThreshold) and compressed in one
                // shot, not chunked — a single report on completion is enough; they never cause the
                // "frozen mid-file" symptom the temp-file path's per-chunk reporting below fixes.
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
        }, cancellationToken);

    // T-F271: unbuffered — ZipEntryCompressor reads in its own 8 KiB chunks, so a FileStream buffer
    // only added a fresh 64 KiB array per file (gen0 churn across thousands of small files).
    // T-F318: a deflater whose compression threw is disposed, never returned to the pool.
    internal static CompressedEntryData CompressSmallFile(string sourcePath, CompressionSettings settings, DeflateEncoderPool deflaters)
    {
        using var fileStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            settings.SourceShare, bufferSize: 0, useAsync: false);
        if (settings.Level == CompressionLevel.NoCompression)
            return ZipEntryCompressor.Compress(fileStream, settings.Level, settings.Password);

        DeflateEncoderPool.Deflater deflater = deflaters.Rent();
        CompressedEntryData compressed;
        try
        {
            compressed = ZipEntryCompressor.Compress(fileStream, settings.Level, settings.Password, deflater);
        }
        catch
        {
            deflater.Dispose();
            throw;
        }
        deflaters.Return(deflater);
        return compressed;
    }

    // internal (not private) so a test can drive the disk-space pre-check directly with a
    // hand-crafted FileWorkItem (a real small source file, but an artificially huge declared
    // FileSize) — no real disk has enough free space to fail this check "for real" otherwise.
    internal static Task<WorkResult> CompressToTempFileAsync(
        FileWorkItem item, string chunkDirectory, CompressionSettings settings,
        ProgressTracker? tracker, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Best-effort guard against the disk filling up mid-batch: a temp chunk file can now
            // be as large as the source file itself (no size ceiling — see this class's own
            // remarks), which is new risk this design introduced (the old direct-streaming design
            // never needed any extra disk space beyond the final archive). Reuses the same
            // GetDiskFreeSpaceExW-based helper the extraction-side compression-bomb check (T-F94)
            // already uses — not airtight against several workers racing the same free-space
            // number down concurrently, but catches the common case (a file plainly too big for
            // what's left) before ever touching disk for it, instead of writing partway and
            // failing with a less clear IOException.
            long availableFreeSpace = ArchiveEntrySecurity.GetAvailableFreeSpace(chunkDirectory);
            if (availableFreeSpace < item.FileSize)
            {
                return WorkResult.ForError(item.SourcePath,
                    CoreMessages.Text(MessageCode.NotEnoughSpaceToCompress, item.FileSize.ToString("N0"), availableFreeSpace.ToString("N0")), null);
            }

            string tempFilePath = Path.Combine(chunkDirectory, $"chunk-{Guid.NewGuid():N}.tmp");
            FileStream? source = null;
            bool sourceHandedOver = false;

            try
            {
                source = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read,
                    settings.SourceShare, bufferSize: FileReadBufferSize, useAsync: false);
                WorkResult result = await CompressOpenSourceAsync(item, source, tempFilePath, settings, tracker, cancellationToken)
                    .ConfigureAwait(false);
                sourceHandedOver = result.Source is not null;
                return result;
            }
            catch (IOException ex)
            {
                TryDeleteTempFile(tempFilePath, pendingTempFiles: null);
                return WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                TryDeleteTempFile(tempFilePath, pendingTempFiles: null);
                return WorkResult.ForError(item.SourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex);
            }
            catch
            {
                // Cancellation or an unexpected failure — clean up the partial temp file (it was
                // never handed to pendingTempFiles since this method never returned normally) and
                // let the exception propagate, matching the in-memory path's behavior.
                TryDeleteTempFile(tempFilePath, pendingTempFiles: null);
                throw;
            }
            finally
            {
                if (!sourceHandedOver)
                    source?.Dispose();
            }
        }, cancellationToken);

    private static async Task<WorkResult> CompressOpenSourceAsync(
        FileWorkItem item, FileStream source, string tempFilePath, CompressionSettings settings,
        ProgressTracker? tracker, CancellationToken cancellationToken)
    {
        ushort method = ZipEntryWriter.SelectMethod(settings.Level);
        // T-F592: a file the probe calls incompressible is stored without deflating it first.
        if (method == ZipEntryWriter.DeflateMethod && ZipStorePredictor.ShouldStore(source.SafeFileHandle, source.Length, settings.Level))
            method = ZipEntryWriter.StoredMethod;
        byte[] buffer = new byte[CopyBufferSize];

        // T-F140: real live progress for this file comes from onBytesRead (per chunk, fed
        // into the shared ProgressTracker).
        void OnChunkRead(long delta) => tracker?.ReportBytes(delta, item.EntryName);

        // T-F357: an unencrypted entry stored as it is needs no chunk: one pass for its CRC,
        // and the drain copies it from this same handle, held until then (see WorkResult).
        // T-F577/T-F592: each pass counts half of the bytes, so the bar moves through both.
        if (method == ZipEntryWriter.StoredMethod && settings.Password is null)
        {
            long countedInCrcRead = 0;
            void CountHalf(long delta)
            {
                long half = delta / 2;
                countedInCrcRead += half;
                OnChunkRead(half);
            }
            (long size, uint storedCrc) = await ZipEntryWriter.CopyWithCrcAsync(
                source, Stream.Null, buffer, cancellationToken, CountHalf, settings.Pause).ConfigureAwait(false);
            return WorkResult.ForSourceStored(item.EntryName, source, storedCrc, size, item.LastWriteTime)
                with { CopyProgressBytes = size - countedInCrcRead };
        }

        long uncompressedTotal, compressedSize;
        uint crc;
        bool storeFromSource = false;
        using (var tempOut = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write,
            FileShare.None, bufferSize: CopyBufferSize, useAsync: false))
        {
            (uncompressedTotal, crc) = await WriteTempEntryAsync(
                source, tempOut, method, settings, buffer, item.EntryName, OnChunkRead, cancellationToken).ConfigureAwait(false);

            // T-F299: an entry Deflate did not shrink is stored instead (7-Zip's rule). T-F357:
            // unencrypted, it is copied from the source in the drain; encrypted, it is
            // rewritten into the chunk, since the AES salt and code are made there.
            long aesOverhead = settings.Password is null ? 0 : WinZipAesEncryptStream.Overhead;
            if (method == ZipEntryWriter.DeflateMethod && tempOut.Length - aesOverhead >= uncompressedTotal)
            {
                method = ZipEntryWriter.StoredMethod;
                storeFromSource = settings.Password is null;
                if (!storeFromSource)
                {
                    source.Seek(0, SeekOrigin.Begin);
                    tempOut.SetLength(0);
                    (uncompressedTotal, crc) = await WriteTempEntryAsync(
                        source, tempOut, method, settings, buffer, item.EntryName, onBytesRead: null, cancellationToken).ConfigureAwait(false);
                }
            }
            compressedSize = tempOut.Length;
        }

        if (storeFromSource)
        {
            TryDeleteTempFile(tempFilePath, pendingTempFiles: null);
            var stored = WorkResult.ForSourceStored(item.EntryName, source, crc, uncompressedTotal, item.LastWriteTime);
            return File.Exists(tempFilePath) ? stored with { TempFilePath = tempFilePath } : stored;
        }

        return WorkResult.ForTempFileCompressed(
            item.EntryName, tempFilePath, crc, compressedSize, uncompressedTotal, method, item.LastWriteTime,
            isAesEncrypted: settings.Password is not null);
    }

    // T-F193: dispose order matters — the compressor flushes its tail into the AES stream, whose
    // own dispose then appends the authentication code, and only after both is tempOut.Length the
    // entry's real compressed size. The progress/totalBytes/startOffset params stay unused
    // (null/0/0): they model a single-stream report shape that doesn't fit several concurrent
    // workers sharing one percentage (T-F140).
    private static async Task<(long Total, uint Crc32)> WriteTempEntryAsync( // NOSONAR: S107 — one call site pair, independent fields
        FileStream source, FileStream tempOut, ushort method, CompressionSettings settings, byte[] buffer,
        string entryName, Action<long>? onBytesRead, CancellationToken cancellationToken)
    {
        WinZipAesEncryptStream? aes = settings.Password is null ? null : new WinZipAesEncryptStream(tempOut, settings.Password);
        using (aes)
        {
            Stream target = (Stream?)aes ?? tempOut;
            if (method == ZipEntryWriter.StoredMethod)
            {
                return await ZipEntryWriter.CopyWithCrcAsync(
                    source, target, buffer, cancellationToken, onBytesRead, settings.Pause).ConfigureAwait(false);
            }

            var deflate = new DeflateStream(target, settings.Level, leaveOpen: true);
            await using (deflate.ConfigureAwait(false))
            {
                return await ZipEntryWriter.CopyWithCrcAsync(
                    source, deflate, buffer, cancellationToken, onBytesRead, settings.Pause).ConfigureAwait(false);
            }
        }
    }

    private static void TryDeleteTempFile(string path, ConcurrentDictionary<string, byte>? pendingTempFiles)
    {
        try { File.Delete(path); } catch { /* best-effort */ }
        pendingTempFiles?.TryRemove(path, out _);
    }
}
