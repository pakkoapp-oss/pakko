using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Archiver.Core.IO;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services.Zip;
using Archiver.Core.Services.Zip.Decryption;

namespace Archiver.Core.Services;

/// <summary>
/// ZIP archive service using System.IO.Compression.
/// Never throws to callers — all errors are captured in ArchiveResult.Errors.
/// </summary>
public sealed class ZipArchiveService : IArchiveService
{
    private const int CopyBufferSize = 81920;        // 80 KB — CopyToAsync transfer buffer
    private const int FileStreamBufferSize = 262144; // 256 KB — FileStream read buffer (archiving)

    // T-F35: below this file count, SingleArchive mode uses the original, unmodified, always-
    // sequential ZipArchive-based path below (proven, low-risk, and the overwhelming majority of
    // real usage). Above it, ArchiveAsync routes into Zip.ParallelSingleArchiveWriter's hand-
    // rolled writer instead — a materially larger and newer code path, deliberately narrowed to
    // only the workload shape (many files, one shared archive) where T-F114 measured a real ~6x
    // regression against a 7z reference. See DECISIONS.md's T-F35 entry.
    private const int ParallelPipelineFileCountThreshold = 64;

    // T-F352: measured 2026-10-06 (12 cores, SSD, Release, sequential -> parallel writer): 3 x 100
    // MB of text 4.1 -> 1.7 s, of incompressible data 8.6 -> 3.6 s; 2 x 8 MB 0.23 -> 0.14 s;
    // 100 MB + 16 MB 3.3 -> 3.1 s; 100 MB + 4 MB and 300 MB + 1 KB 3-6% slower. Below 8 MiB beside
    // the largest file the gain is under 0.1 s.
    private const long ParallelPipelineBesideLargestBytesThreshold = 8L * 1024 * 1024;

    private readonly GroupPolicyOptions _policy;

    /// <summary>Creates the service under the given Group Policy (T-F261: required, never defaulted).</summary>
    public ZipArchiveService(GroupPolicyOptions policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
    }

    // T-F250: the engine refuses a blocked "zip" itself — Shell once called TestAsync directly, and
    // a ZIP the magic-byte detector calls Unknown (an empty archive, a self-extractor) reaches this
    // engine through the routers' Unknown bucket, which no router policy check sees.
    private bool IsZipBlocked => ArchiveFormatPolicy.IsBlockedByPolicy(ArchiveFormat.Zip, _policy);

    private static readonly CoreText ZipBlockedReason = ArchiveFormatPolicy.BlockedFormatReason(ArchiveFormat.Zip);

    // T-F234: the OEM/ANSI pages entry names without the UTF-8 flag are decoded with. Tests pin
    // them so expectations hold on a machine with other pages (the en-US CI runner).
    internal ZipNameCodePages NameCodePages { get; init; } = ZipNameCodePages.Current();

    // T-F352: whether the disk under a path is known to have no seek penalty. Tests pin it: a CI
    // runner's virtual disk may not answer.
    internal Func<string, bool> HasNoSeekPenalty { get; init; } = DiskSeekPenalty.IsKnownAbsent;

    // T-F359: whether the disk under a path is known to have one. Not the opposite of the above:
    // a share or a disk that does not answer is neither.
    internal Func<string, bool> HasSeekPenalty { get; init; } = DiskSeekPenalty.IsKnownPresent;

    // T-F609: a Test's entries go to its readers in runs of consecutive entries of one catalog batch,
    // up to this much declared content: every reader that reads an entry of a batch reads the whole
    // batch, so a batch of small entries goes to one reader, and a large entry goes alone. Tests make
    // it small, to get many runs from a small archive.
    internal long TestRunBytes { get; init; } = 16L << 20;

    // T-F497/T-F528: one archive per item makes one work root per destination folder for the run
    // (its first archive sweeps the folder). Tests count the calls.
    internal Func<string, WorkRoot> WorkRootFor { get; init; } = WorkRoot.Near;

    /// <inheritdoc/>
    public async Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // T-F509: a source whose name Windows trims is refused before anything reads it; T-F531: unless
        // written as \\?\, which names the file itself.
        IProgress<ProgressReport>? reported = PausableProgress.For(options.Pause, progress);
        (ArchiveOptions kept, ArchiveResult? refused) = TrimmedSourceNames.Split(options, spelledAllowed: true);
        if (refused is null)
            return await ArchiveKeptSourcesAsync(options, reported, cancellationToken).ConfigureAwait(false);
        if (kept.SourcePaths.Count == 0)
            return refused;
        return TrimmedSourceNames.Merge(refused, await ArchiveKeptSourcesAsync(kept, reported, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ArchiveResult> ArchiveKeptSourcesAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        // T-F153: a source path ending in a directory separator (e.g. "src/" or "src\" — common
        // from shell tab-completion or a manually-typed CLI argument) made every downstream
        // Path.GetFileName(sourcePath) call return "" instead of the real folder name, silently
        // producing entries rooted at the archive's own top level ("/binary.dat") instead of under
        // their real parent folder ("src/binary.dat"). Path.TrimEndingDirectorySeparator correctly
        // leaves a true drive root ("C:\") untouched — see ArchiveNaming's own drive-root handling
        // for why that distinction matters (T-F99). Normalized once here, at the top, so every
        // downstream Path.GetFileName call in this class already sees a clean path.
        options = options with { SourcePaths = [.. options.SourcePaths.Select(SourcePathNormalizer.Normalize)] };

        (SourceEntryNames names, ArchiveError? namesError) = SourceEntryNames.Create(options);
        if (namesError is not null)
            return new ArchiveResult { CreatedFiles = [], Errors = [namesError], SkippedFiles = [] };

        // T-F406: before any prompt, and both modes write into this folder. T-F606: a stream has none.
        bool toStream = options.OutputStream is not null;
        if (!toStream && DestinationFolder.ReservedArchiveName(options) is { } reserved)
            return reserved;
        if (!toStream && DestinationFolder.TryCreate(options.DestinationFolder) is { } folderFailure)
            return DestinationFolder.CreationRefused(options, folderFailure);

        var errors = new List<ArchiveError>();
        var createdFiles = new List<string>();
        var skippedFiles = new List<SkippedFile>();
        var conflictResolver = new ConflictResolver(options.OnConflict, options.ResolveConflictAsync);

        // T-F193: resolved before either mode runs, never after the destination-conflict step —
        // that step can already have deleted an existing archive the user chose to overwrite, and
        // a cancelled prompt afterward would leave them with neither the old archive nor a new one.
        (string? password, ArchiveError? passwordError) = await ResolveEncryptionPasswordAsync(options).ConfigureAwait(false);
        if (passwordError is not null)
            return new ArchiveResult { CreatedFiles = [], Errors = [passwordError], SkippedFiles = [] };
        var run = new ArchiveRunContext(conflictResolver, password, HasNoSeekPenalty, HasSeekPenalty, names, new RunSourceFiles(options.SourcePaths))
        {
            WorkRootFor = WorkRootFor,
        };
        IEnumerable<SourceResult> sources;
        bool streamed = false;

        if (toStream)
        {
            streamed = await ArchiveToStreamAsync(options, run, (errors, skippedFiles), progress, cancellationToken).ConfigureAwait(false);
            sources = SourceOutcomeRules.ClassifyShared(options.SourcePaths, streamed, errors.Count > 0 || names.Filters, skippedFiles); // NOSONAR: S2589 - ArchiveToStreamAsync fills errors through the tuple it takes
        }
        else if (options.Mode == ArchiveMode.SingleArchive)
        {
            ArchiveResult? skipResult = await ArchiveSingleArchiveModeAsync(
                options, run, errors, createdFiles, skippedFiles, progress, cancellationToken).ConfigureAwait(false);
            // T-F87: an already-exists+Skip conflict returns its own complete result immediately
            // (every source reported skipped) — bypasses OpenDestinationFolder below entirely,
            // matching this method's original behavior.
            if (skipResult is not null)
                return skipResult;

            // T-F260/T-F434: one archive for every source - a skip keeps the source it lies in, an
            // error or a filter keeps them all (SourceOutcomeRules.ClassifyShared).
            sources = SourceOutcomeRules.ClassifyShared(options.SourcePaths, createdFiles.Count > 0, errors.Count > 0 || names.Filters, skippedFiles);
        }
        else // SeparateArchives
        {
            sources = await ArchiveSeparateArchivesModeAsync(
                options, run, errors, createdFiles, skippedFiles, progress, cancellationToken).ConfigureAwait(false);
        }

        var result = new ArchiveResult
        {
            CreatedFiles = createdFiles,
            Errors = errors,
            SkippedFiles = skippedFiles,
            Sources = SourceOutcomeRules.DowngradeSourcesContainingOutputs(sources, createdFiles),
            StreamedArchive = streamed,
        };

        if (result.Success && options.OpenDestinationFolder && !toStream)
        {
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        }

        return result;
    }

    // The per-call state both archive modes share — bundled to keep S107's parameter count down.
    // Password is null for an ordinary unencrypted archive (T-F193).
    private sealed record ArchiveRunContext(
        ConflictResolver ConflictResolver, string? Password, Func<string, bool> HasNoSeekPenalty, Func<string, bool> HasSeekPenalty,
        SourceEntryNames Names, RunSourceFiles Sources)
    {
        public Func<string, WorkRoot> WorkRootFor { get; init; } = WorkRoot.Near;
    }

    // T-F193: one prompt per ArchiveAsync call, never retried — there is nothing to verify a new
    // password against, so a wrong attempt cannot exist (maxAttempts: 1). The App/CLI prompts ask
    // for a confirmation themselves; Core only refuses a cancelled or empty answer. No resolver: no password.
    private static async Task<(string? Password, ArchiveError? Error)> ResolveEncryptionPasswordAsync(ArchiveOptions options)
    {
        if (options.ResolvePasswordAsync is null)
            return (null, null);
        string archiveName = ArchiveNaming.SingleArchiveFileName(options with { Format = ArchiveContainerFormat.Zip });
        var resolver = new PasswordResolver(options.ResolvePasswordAsync, maxAttempts: 1);
        string? password = await resolver.ResolveAsync(archiveName, PasswordPurpose.Encrypt, verify: _ => true).ConfigureAwait(false);

        // User decision 2026-09-24 — see EncryptionPasswordRule for the 7-Zip sources.
        CoreText? failure = password is null
            ? CoreMessages.Text(MessageCode.PasswordNotEntered)
            : EncryptionPasswordRule.Check(password) switch
            {
                EncryptionPasswordProblem.None => null,
                EncryptionPasswordProblem.Empty => CoreMessages.Text(MessageCode.PasswordEmpty),
                EncryptionPasswordProblem.UnsupportedCharacters => CoreMessages.Text(MessageCode.PasswordUnsupportedCharacters),
                EncryptionPasswordProblem.TooLong =>
                    CoreMessages.Text(MessageCode.PasswordTooLong, EncryptionPasswordRule.MaxLength.ToString(CultureInfo.InvariantCulture)),
                var other => throw new System.Diagnostics.UnreachableException($"Unhandled {other}"),
            };
        return failure is null
            ? (password, null)
            : (null, CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), failure));
    }

    // Returns non-null only for the already-exists+Skip conflict case, which the caller must
    // return immediately as ArchiveAsync's own result (see the comment at that call site) — every
    // other outcome (including all errors) is recorded into errors/createdFiles/skippedFiles and
    // this returns null so the caller proceeds to its normal result assembly.
    /// <summary>
    /// T-F606: one archive of every source, sent to <see cref="ArchiveOptions.OutputStream"/> as it is
    /// written; true once it went whole. Nothing sent is taken back: a failure part way (a large file
    /// that changed between its chunks, a closed pipe, -sse's unreadable file) ends the run before the
    /// central directory, with the error.
    /// </summary>
    private static async Task<bool> ArchiveToStreamAsync(
        ArchiveOptions options, ArchiveRunContext run, (List<ArchiveError> Errors, List<SkippedFile> Skipped) sink,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        (List<ArchiveError> errors, List<SkippedFile> skippedFiles) = sink;
        string label = Path.Combine(options.DestinationFolder, ArchiveNaming.SingleArchiveFileName(options with { Format = ArchiveContainerFormat.Zip }));
        if (options.Mode != ArchiveMode.SingleArchive)
        {
            errors.Add(CoreMessages.Error(label, MessageCode.UnexpectedError, "one archive per source cannot be sent to one stream"));
            return false;
        }

        (long totalSourceBytes, _, _) = ComputeSingleArchiveTotals(options.SourcePaths);
        progress?.Report(new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = totalSourceBytes });
        List<string> sortedSourcePaths = [.. options.SourcePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)];
        var settings = new Zip.ParallelSingleArchiveWriter.CompressionSettings(options.CompressionLevel, run.Password)
        {
            EntryNames = run.Names,
            MaxThreads = ZipWorkers(options),
            ReadFilesOpenForWriting = options.ReadFilesOpenForWriting,
            Pause = options.Pause,
            Output = options.OutputStream,
            OneLargeFileAtATime = AnyDiskHasSeekPenalty(run.HasSeekPenalty, destinationFolder: null, sortedSourcePaths),
        };
        var callbacks = new Zip.ParallelSingleArchiveWriter.ReportCallbacks(skippedFiles.Add, error =>
        {
            errors.Add(error);
            // T-F411: in a file the archive is then not committed; here it must not be finished.
            if (options.StopOnUnreadableSource)
                throw new StoppedAtUnreadableSourceException();
        });

        try
        {
            int entries = await Zip.ParallelSingleArchiveWriter.WriteAsync(
                string.Empty, sortedSourcePaths, settings, totalSourceBytes, callbacks, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return entries > 0;
        }
        catch (StoppedAtUnreadableSourceException)
        {
            return false; // the source's own error is reported
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(label, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(CoreMessages.Error(label, CoreMessages.Text(MessageCode.AccessDeniedCreatingArchive, CoreMessages.Detail(ex)), ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(CoreMessages.Error(label, CoreMessages.Text(MessageCode.UnexpectedError, CoreMessages.Detail(ex)), ex));
        }
        return false;
    }

    // T-F606: -sse's stop in an archive sent to a stream, thrown once from the error callback.
    private sealed class StoppedAtUnreadableSourceException : Exception; // NOSONAR: S3871 - private on purpose: caught in this class, never seen outside it

    private static async Task<ArchiveResult?> ArchiveSingleArchiveModeAsync(
        ArchiveOptions options, ArchiveRunContext run,
        List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        // T-F99/T-F281: a drive root (e.g. "Z:\", reachable via the shell extension's Drive
        // ItemType) has no file name; ArchiveNaming names it after the drive letter ("Z.zip"), the
        // same way BuildAddToArchiveTitle does for the context-menu title text.
        string destPath = Path.Combine(options.DestinationFolder, ArchiveNaming.SingleArchiveFileName(options with { Format = ArchiveContainerFormat.Zip }));

        // T-F158: shared with TarSandboxedService's equivalent conflict decision — see
        // DestinationConflictResolver and DECISIONS.md's T-F158 entry.
        (DestinationConflictOutcome outcome, string? resolvedDestPath) = await DestinationConflictResolver.ResolveAsync(
            destPath, onDiskConflict: File.Exists(destPath), sameRunConflict: run.Sources.Contains(destPath), // T-F421: never a source
            run.ConflictResolver, renameCandidate: p => ArchiveNaming.GetUniqueFilePath(p)).ConfigureAwait(false);

        if (outcome == DestinationConflictOutcome.Skip)
        {
            // T-F87: report every source as skipped (not just a bare empty result) so
            // MainViewModel's DeleteAfterOperation cleanup can tell these sources were
            // never archived and must not be deleted.
            return new ArchiveResult
            {
                CreatedFiles = [],
                Errors = [],
                SkippedFiles = [.. options.SourcePaths.Select(p => CoreMessages.Skip(p, CoreMessages.Text(MessageCode.ArchiveAlreadyExists, Path.GetFileName(destPath))))],
            };
        }
        destPath = resolvedDestPath;

        // T-F321: from the conflict decision, not a second look at the disk - an archive that
        // appeared since then is another run's, and the commit must not replace it.
        bool replacesExisting = outcome == DestinationConflictOutcome.ProceedReplacingExisting;
        using WorkRoot work = ArchiveTempFile.WorkRootFor(destPath);
        // T-F528: naming it makes the work root, which can fail like any write; the catches below report it.
        string tempPath = "";

        // T-F35 profiling (2026-07-18) found ComputeTotalBytes and the gate's file count used to
        // walk the same directory tree in two separate passes (~193ms combined against a
        // 5,000-file fixture, ~20-25% of total archiving time) — merged into one combined walk.
        (long totalSourceBytes, int totalFileCount, long largestFileBytes) = ComputeSingleArchiveTotals(options.SourcePaths);
        progress?.Report(new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = totalSourceBytes });

        // T-F31/T-F32: Sort source paths for deterministic archive entry order (ordinal, case-insensitive).
        // This ensures identical inputs always produce identical archives regardless of the order
        // in which the caller supplies paths or the OS enumerates them.
        var sortedSourcePaths = options.SourcePaths
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var settings = new Zip.ParallelSingleArchiveWriter.CompressionSettings(options.CompressionLevel, run.Password)
        {
            EntryNames = run.Names,
            MaxThreads = ZipWorkers(options),
            ReadFilesOpenForWriting = options.ReadFilesOpenForWriting,
            Pause = options.Pause,
        };
        bool useParallelPipeline = UsesParallelWriter(settings, totalFileCount, totalSourceBytes, largestFileBytes,
            () => run.HasNoSeekPenalty(options.DestinationFolder) && sortedSourcePaths.TrueForAll(p => run.HasNoSeekPenalty(p)));

        try
        {
            tempPath = ArchiveTempFile.NewPath(work);
            ArchiveTempFile.RemoveOldArchiveInsideSources(destPath, sortedSourcePaths);
            int errorsBeforeWriting = errors.Count;
            if (useParallelPipeline)
            {
                settings = settings with
                {
                    OneLargeFileAtATime = AnyDiskHasSeekPenalty(run.HasSeekPenalty, options.DestinationFolder, sortedSourcePaths),
                };
                var callbacks = new Zip.ParallelSingleArchiveWriter.ReportCallbacks(skippedFiles.Add, errors.Add);
                await Zip.ParallelSingleArchiveWriter.WriteAsync(
                    tempPath, sortedSourcePaths, settings,
                    totalSourceBytes, callbacks, progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var sink = new ArchiveWorkSink(errors, skippedFiles);
                await WriteSequentialSingleArchiveAsync(
                    tempPath, sortedSourcePaths, settings, totalSourceBytes, sink, progress, cancellationToken)
                    .ConfigureAwait(false);
            }

            // T-F21: Commit the archive even when per-item errors occurred so that successfully
            // archived files are preserved. Fatal errors (IOException creating the archive
            // itself) are still caught below and delete the temp.
            // T-F60: Only commit if at least one entry was written. When every source path
            // failed (missing, locked, etc.) the temp is an empty ZIP — discard it so no
            // zero-entry archive and no leftover .tmp lands on disk.
            // T-F260: never commit after a cancel — several loops inside the writers end with a
            // `break` rather than a throw, which would otherwise leave a partial archive that
            // looks finished.
            // T-F411: -sse - a source that could not be read fails the archive, which is not written.
            cancellationToken.ThrowIfCancellationRequested();
            bool stoppedAtUnreadable = options.StopOnUnreadableSource && errors.Count > errorsBeforeWriting;
            if (!stoppedAtUnreadable && HasTempEntries(tempPath))
            {
                createdFiles.Add(await ArchiveTempFile.CommitAsync(tempPath, destPath, replacesExisting, options.TestBeforeCommit, run.Password, cancellationToken)
                    .ConfigureAwait(false));
            }
            else
            {
                TryDeleteBestEffort(tempPath);
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteBestEffort(tempPath);
            throw;
        }
        catch (IOException ex)
        {
            TryDeleteBestEffort(tempPath);
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeleteBestEffort(tempPath);
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Text(MessageCode.AccessDeniedCreatingArchive, CoreMessages.Detail(ex)), ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteBestEffort(tempPath);
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Text(MessageCode.UnexpectedError, CoreMessages.Detail(ex)), ex));
        }

        return null;
    }

    // The two List sinks WriteSequentialSingleArchiveAsync/AddDirectoryToArchiveAsync's callers
    // write into — bundled to cut S107's parameter count.
    private sealed record ArchiveWorkSink(List<ArchiveError> Errors, List<SkippedFile> SkippedFiles);

    private static async Task WriteSequentialSingleArchiveAsync(
        string tempPath, List<string> sortedSourcePaths, Zip.ParallelSingleArchiveWriter.CompressionSettings settings, long totalSourceBytes,
        ArchiveWorkSink sink, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        await Task.Run(async () =>
        {
            using ZipArchive archive = ZipFile.Open(tempPath, ZipArchiveMode.Create); // NOSONAR: S6966 — on a pool thread already; synchronous I/O on purpose (docs/CONVENTIONS.md)
            int total = sortedSourcePaths.Count;
            long byteOffset = 0;
            // T-F30: multiple top-level SourcePaths can share a basename (e.g. two selected
            // files both named "report.txt" from different folders) — track names already
            // claimed at the archive root and rename later occurrences, the same way
            // GetUniqueFilePath renames colliding output files on disk.
            HashSet<string> usedEntryNames = settings.Names.NewTakenNames();
            for (int i = 0; i < total; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                byteOffset += await AddOneSourcePathToArchiveAsync(
                    archive, sortedSourcePaths[i], settings,
                    new EntryWriteProgress(totalSourceBytes, byteOffset, progress, settings.Pause),
                    usedEntryNames, sink, cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    // One source path of WriteSequentialSingleArchiveAsync's loop. Returns pathSize (best-effort
    // size of the source), which the caller adds to its running byteOffset regardless of outcome
    // — matches the original inline loop's unconditional trailing `byteOffset += pathSize`.
    private static async Task<long> AddOneSourcePathToArchiveAsync(
        ZipArchive archive, string sourcePath, Zip.ParallelSingleArchiveWriter.CompressionSettings settings, EntryWriteProgress progressInfo,
        HashSet<string> usedEntryNames, ArchiveWorkSink sink, CancellationToken cancellationToken)
    {
        CompressionLevel compressionLevel = settings.Level;
        string ownName = settings.NameOf(sourcePath);
        long pathSize = ComputeSourceBytesBestEffort(sourcePath);
        if (!settings.Names.Keeps(ownName, Directory.Exists(sourcePath)))
            return pathSize;

        // T-F23: Skip top-level symlinks and NTFS junctions
        if (ArchiveEntrySecurity.IsReparsePoint(sourcePath))
        {
            sink.SkippedFiles.Add(CoreMessages.Skip(sourcePath, CoreMessages.Text(MessageCode.LinkNotArchived)));
            return pathSize;
        }

        try
        {
            if (Directory.Exists(sourcePath))
            {
                string entryName = GetUniqueEntryName(usedEntryNames, ownName);
                var context = new DirectoryArchiveContext(
                    sourcePath, entryName, compressionLevel, sink.SkippedFiles.Add, sink.Errors.Add, progressInfo.TotalBytes, progressInfo.Progress)
                {
                    Names = settings.Names,
                    SourceShare = settings.SourceShare,
                    Pause = settings.Pause,
                };
                await AddDirectoryToArchiveAsync(archive, sourcePath, context, progressInfo.StartOffset, cancellationToken).ConfigureAwait(false);
            }
            else if (File.Exists(sourcePath))
            {
                string entryName = GetUniqueEntryName(usedEntryNames, ownName);
                await AddEntryFromFileAsync(archive, sourcePath, entryName,
                    compressionLevel, progressInfo, settings.SourceShare, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                sink.Errors.Add(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.SourceNotFound, sourcePath)));
            }
        }
        catch (IOException ex)
        {
            sink.Errors.Add(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            sink.Errors.Add(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex));
        }

        return pathSize;
    }

    // A file's archive has one entry, so one worker; a folder's gets its share (T-F497). Everything
    // else - the run's deflaters, its large-file gate - is the run's (T-F500 tests that it carries).
    internal static Zip.ParallelSingleArchiveWriter.CompressionSettings SeparateArchiveSettings(
        Zip.ParallelSingleArchiveWriter.CompressionSettings run, int workersPerFolder, bool isFolder)
    {
        if (workersPerFolder == 0)
            return run;
        return run with { MaxThreads = isFolder ? workersPerFolder : 1 };
    }

    private static bool SeparateArchivesTakeHandRolledWriter(Zip.ParallelSingleArchiveWriter.CompressionSettings settings) =>
        settings.RequiresHandRolledWriter || settings.Level is CompressionLevel.Optimal or CompressionLevel.SmallestSize;

    // The run's shared deflaters are set only when one archive per item takes the hand-rolled writer (T-F503).
    private static bool TakesHandRolledWriter(Zip.ParallelSingleArchiveWriter.CompressionSettings settings, string sourcePath) =>
        (settings.RequiresHandRolledWriter || settings.Deflaters is not null) && (Directory.Exists(sourcePath) || File.Exists(sourcePath));

    private static async Task<IReadOnlyList<SourceResult>> ArchiveSeparateArchivesModeAsync(
        ArchiveOptions options, ArchiveRunContext run,
        List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        long totalSourceBytes = ComputeTotalBytes(options.SourcePaths);
        progress?.Report(new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = totalSourceBytes });

        // T-F260: an already-cancelled token throws, like a cancel mid-batch — the old graceful
        // empty result looked finished, so "Delete after operation" deleted every source.
        cancellationToken.ThrowIfCancellationRequested();

        // T-F31/T-F32: Sort source paths for deterministic archive entry order (ordinal, case-insensitive).
        var sortedSourcePaths = options.SourcePaths
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // T-F410: a source the filter leaves out gets no archive of its own.
        sortedSourcePaths.RemoveAll(path => !run.Names.Keeps(run.Names.For(path), Directory.Exists(path)));

        List<(string SourcePath, string? DestPath, bool ReplacesExisting)> plans = await ResolveSeparateArchivePlansAsync(
            sortedSourcePaths, options.DestinationFolder, run, errors, skippedFiles).ConfigureAwait(false);

        // T-F497/T-F528: one work root per destination folder for the whole run, made by its first
        // archive, which sweeps what a killed run left there; each archive then only names its file.
        var workRoots = plans.Where(p => p.DestPath is not null)
            .Select(p => ArchiveTempFile.FolderOf(p.DestPath!)).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(folder => folder, run.WorkRootFor, StringComparer.OrdinalIgnoreCase);

        var concurrentSink = new ArchiveResultSink([], [], [], []);
        var progressContext = new SeparateArchiveProgressContext(totalSourceBytes, [0], progress);

        // T-F193/T-F299: an archive written by ParallelSingleArchiveWriter already compresses with
        // up to its WindowCapacity workers of its own — divide the outer parallelism so the two
        // levels together stay near the core count (or -mmt's limit, T-F411) instead of multiplying.
        var settings = new Zip.ParallelSingleArchiveWriter.CompressionSettings(options.CompressionLevel, run.Password)
        {
            EntryNames = run.Names,
            MaxThreads = ZipWorkers(options),
            ReadFilesOpenForWriting = options.ReadFilesOpenForWriting,
            StopOnUnreadableSource = options.StopOnUnreadableSource,
            Pause = options.Pause,
            TestBeforeCommit = options.TestBeforeCommit,
        };
        // T-F503: Optimal and SmallestSize too - ZipArchive builds a DeflateStream per archive, which
        // with many small archives side by side is T-F318's page-fault storm; the hand-rolled writer
        // shares the run's deflaters. Stored archives keep ZipArchive: they deflate nothing.
        bool handRolled = SeparateArchivesTakeHandRolledWriter(settings);
        if (handRolled)
        {
            settings = settings with
            {
                OneLargeFileAtATime = AnyDiskHasSeekPenalty(run.HasSeekPenalty, options.DestinationFolder, sortedSourcePaths),
            };
        }
        CompressionThreads.Limit zipLimit = ZipLimit(options);
        int threadBudget = CompressionThreads.ForZip(zipLimit);
        int degreeOfParallelism = threadBudget;
        int workersPerFolder = 0;
        // T-F497: one set of deflaters for every archive of the run, not one per archive (T-F318's
        // page-fault storm, with many small archives written side by side), and one gate for T-F359's
        // one large file at a time. An undefined level gets no shared pool: each archive's writer
        // then reports it as that source's error, inside its catch, as before.
        using Zip.DeflateEncoderPool? deflaters = handRolled && Enum.IsDefined(settings.Level)
            ? new Zip.DeflateEncoderPool(settings.Level) : null;
        using SemaphoreSlim? largeFileGate = settings.OneLargeFileAtATime ? new SemaphoreSlim(1, 1) : null;
        if (handRolled)
        {
            settings = settings with { Deflaters = deflaters, LargeFileGate = largeFileGate };
            var written = plans.Where(p => p.DestPath is not null).ToList();
            (degreeOfParallelism, workersPerFolder) = HandRolledSeparateParallelism(
                threadBudget, written.Count, written.Count(p => Directory.Exists(p.SourcePath)),
                SeparateBudgetIsALimit(options.MaxThreads, threadBudget, zipLimit));
        }

        Zip.ParallelSingleArchiveWriter.CompressionSettings SettingsFor(string source) =>
            SeparateArchiveSettings(settings, workersPerFolder, Directory.Exists(source));

        try
        {
            await Parallel.ForEachAsync(
                plans.Where(p => p.DestPath is not null),
                new ParallelOptions { MaxDegreeOfParallelism = degreeOfParallelism, CancellationToken = cancellationToken },
                async (plan, token) => await ArchiveSingleSeparatePathAsync(
                    plan.SourcePath, (plan.DestPath!, plan.ReplacesExisting, workRoots[ArchiveTempFile.FolderOf(plan.DestPath!)]),
                    SettingsFor(plan.SourcePath), concurrentSink, progressContext, token).ConfigureAwait(false)
            ).ConfigureAwait(false);
        }
        finally
        {
            foreach (WorkRoot work in workRoots.Values)
                work.Dispose();
        }

        foreach (ArchiveError e in concurrentSink.Errors) errors.Add(e);
        foreach (string c in concurrentSink.CreatedFiles) createdFiles.Add(c);
        foreach (SkippedFile s in concurrentSink.SkippedFiles) skippedFiles.Add(s);

        // Concurrent workers report progress off a shared-but-approximate byte baseline (see
        // ArchiveSingleSeparatePathAsync) — force one final, exact 100% report here so callers
        // always observe a deterministic completion value regardless of how the parallel
        // workers' individual reports interleaved.
        progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = totalSourceBytes, TotalBytes = totalSourceBytes });

        // Plans skipped before the parallel pass (reparse point, conflict Skip) record no
        // SourceResult, so they stay not deletable.
        return [.. concurrentSink.Sources];
    }

    // T-F12: each SourcePath produces a fully independent .zip, so the whole batch can run in
    // parallel. But conflict/collision resolution (OnConflict, and two different SourcePaths
    // sharing a basename) must stay a SEQUENTIAL pre-pass: the original sequential loop relied on
    // File.Exists(destPath) reflecting every prior iteration's completed write, which parallel
    // execution can no longer guarantee (two workers could both observe "doesn't exist yet" and
    // race to write the same .tmp path). Resolving every path's final destination up front —
    // using an in-memory claimedDestPaths set alongside the on-disk check — reproduces the same
    // outcome deterministically before any parallel work starts. See DECISIONS.md's T-F12 entry
    // for the one behavior change this introduces (Overwrite + same-run collision).
    private static async Task<List<(string SourcePath, string? DestPath, bool ReplacesExisting)>> ResolveSeparateArchivePlansAsync(
        List<string> sortedSourcePaths, string destinationFolder, ArchiveRunContext run, List<ArchiveError> errors, List<SkippedFile> skippedFiles)
    {
        var claimedDestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plans = new List<(string SourcePath, string? DestPath, bool ReplacesExisting)>();

        foreach (string sourcePath in sortedSourcePaths)
        {
            // T-F23: Skip top-level symlinks and NTFS junctions
            if (ArchiveEntrySecurity.IsReparsePoint(sourcePath))
            {
                skippedFiles.Add(CoreMessages.Skip(sourcePath, CoreMessages.Text(MessageCode.LinkNotArchived)));
                plans.Add((sourcePath, null, false));
                continue;
            }

            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            string destPath = Path.Combine(destinationFolder, baseName + ArchiveNaming.GetExtension(ArchiveContainerFormat.Zip));
            // T-F475: "CON.txt" makes "CON.zip", a device on Windows 10 and Server 2022.
            if (DestinationFolder.IsDevice(destPath))
            {
                errors.Add(CoreMessages.Error(sourcePath, MessageCode.ArchiveNameReserved, Path.GetFileName(destPath)));
                plans.Add((sourcePath, null, false));
                continue;
            }
            bool onDiskConflict = File.Exists(destPath);
            // T-F421: "a.txt" and "a.zip" both map to "a.zip", and "a.zip" alone to itself - a
            // source of the run is never replaced, whatever the conflict choice.
            bool sameRunConflict = claimedDestPaths.Contains(destPath) || run.Sources.Contains(destPath);

            // T-F158: shared with ZipArchiveService.ArchiveSingleArchiveModeAsync and
            // TarSandboxedService's equivalent conflict decision — see DestinationConflictResolver
            // and DECISIONS.md's T-F158 entry. Overwrite's same-run-collision-renames-instead
            // behavior (two SourcePaths in this batch sharing a basename would otherwise race
            // under parallel execution) now lives in the shared resolver.
            (DestinationConflictOutcome outcome, string? resolvedDestPath) = await DestinationConflictResolver.ResolveAsync(
                destPath, onDiskConflict, sameRunConflict,
                run.ConflictResolver, renameCandidate: p => ArchiveNaming.GetUniqueFilePath(p, claimedDestPaths)).ConfigureAwait(false);

            if (outcome == DestinationConflictOutcome.Skip)
            {
                // T-F87: record the skip so DeleteAfterOperation cleanup (keyed off
                // SkippedFiles) doesn't delete a source that was never archived.
                skippedFiles.Add(CoreMessages.Skip(sourcePath, CoreMessages.Text(MessageCode.ArchiveAlreadyExists, Path.GetFileName(destPath))));
                plans.Add((sourcePath, null, false));
                continue;
            }
            destPath = resolvedDestPath;

            claimedDestPaths.Add(destPath);
            // T-F321: from the conflict decision, not a second look at the disk - an archive that
            // appeared since then is another run's, and the commit must not replace it.
            plans.Add((sourcePath, destPath, outcome == DestinationConflictOutcome.ProceedReplacingExisting));
        }

        return plans;
    }

    // T-F12: archives a single SourcePath (already assigned its final, collision-free destPath
    // by ArchiveAsync's sequential planning pass) into its own independent ZIP. Safe to run
    // concurrently with other calls to this method — each has its own ZipArchive instance and
    // its own destPath/tempPath, so there is no shared archive-writer state.
    //
    // Progress: completedBytesBox[0] is a shared byte counter (Interlocked-updated) across all
    // concurrent workers. Each worker reads a snapshot baseline before it starts and adds its
    // own path's bytes to the shared counter once it finishes — this gives a reasonable,
    // thread-safe approximation of overall progress without any concurrent worker needing to
    // touch another worker's per-entry state. It is not byte-exact when multiple workers are
    // mid-flight at once (their in-progress bytes briefly overlap in the reported total), which
    // is acceptable for a progress bar; ArchiveAsync reports an explicit final 100% after all
    // workers complete so callers always see a deterministic completion value.
    // The three ConcurrentBag sinks ArchiveSingleSeparatePathAsync's parallel workers all write
    // into — bundled to cut S107's parameter count; each worker still just calls .Add on the
    // field it needs, same as before.
    private sealed record ArchiveResultSink(
        ConcurrentBag<ArchiveError> Errors,
        ConcurrentBag<string> CreatedFiles,
        ConcurrentBag<SkippedFile> SkippedFiles,
        ConcurrentBag<SourceResult> Sources);

    // The progress-tracking trio ArchiveSingleSeparatePathAsync's parallel workers all share —
    // bundled to cut S107's parameter count. CompletedBytesBox stays a raw long[] (not e.g. a
    // single long field) since every worker mutates it via Interlocked on the same shared instance.
    private sealed record SeparateArchiveProgressContext(
        long TotalSourceBytes, long[] CompletedBytesBox, IProgress<ProgressReport>? Progress);

    // T-F623: a ZIP creation's workers, by the one equation every writer's count follows.
    private static CompressionThreads.Limit ZipLimit(ArchiveOptions options) =>
        CompressionThreads.Limit.ForCreation(options.MaxThreads, MemoryBudget.Creation(options));

    private static int ZipWorkers(ArchiveOptions options) => CompressionThreads.ForZip(ZipLimit(options));

    // T-F497: how one archive per item splits the thread budget (T-F623: the owner's count) between
    // archives written at once and the workers inside each. Dividing by the window alone left
    // thousands of one-file archives to one thread at a time; now as many archives as the budget
    // allows run at once. A file's archive has one entry, so one worker; the folders share the
    // budget (two on 12 cores: 6 each; one beside many files keeps all 12, as before). With -mmt the
    // budget is the user's limit: the folders get only the workers the archives leave over.
    // Whether the archives and their folders' workers must share the budget: under -mmt, when memory
    // capped it below the cores, or when memory would not hold what sharing it out per folder runs at
    // most (one worker per archive and the budget across the folders, two budgets).
    internal static bool SeparateBudgetIsALimit(int maxThreads, int threadBudget, CompressionThreads.Limit zipLimit) =>
        maxThreads > 0 || threadBudget < zipLimit.ProcessorCount
        || CompressionThreads.ForZip(zipLimit with { ProcessorCount = int.MaxValue }) < 2 * threadBudget;

    internal static (int Archives, int WorkersPerFolder) HandRolledSeparateParallelism(int threadBudget, int archiveCount, int folderCount, bool budgetIsALimit)
    {
        int budget = Math.Max(1, threadBudget);
        int archives = Math.Clamp(archiveCount, 1, budget);
        int folders = Math.Clamp(folderCount, 1, budget);
        int workersPerFolder = budgetIsALimit ? 1 + (budget - archives) / folders : budget / folders;
        return (archives, Math.Max(1, workersPerFolder));
    }

    private static async Task ArchiveSingleSeparatePathAsync(
        string sourcePath,
        (string Path, bool ReplacesExisting, WorkRoot Work) destination,
        Zip.ParallelSingleArchiveWriter.CompressionSettings settings,
        ArchiveResultSink sink,
        SeparateArchiveProgressContext progressContext,
        CancellationToken cancellationToken)
    {
        long totalSourceBytes = progressContext.TotalSourceBytes;
        long[] completedBytesBox = progressContext.CompletedBytesBox;
        IProgress<ProgressReport>? progress = progressContext.Progress;

        long pathSize = ComputeSourceBytesBestEffort(sourcePath);

        long baseOffset = Interlocked.Read(ref completedBytesBox[0]);
        (string destPath, bool replacesExisting, WorkRoot work) = destination;
        // T-F528: naming it makes the work root, which can fail like any write; the catches below report it.
        string separateTempPath = "";
        CompressionLevel compressionLevel = settings.Level;
        // T-F260: this worker's own issue count — the shared bags are written by every worker at
        // once, so a before/after delta on them would not attribute issues to this source.
        int issues = 0;
        int errorCount = 0;
        bool committed = false;
        // T-F497: whether the archive got an entry, known from writing it; null opens it again.
        bool? hasEntries;
        void AddSkipped(SkippedFile f) { Interlocked.Increment(ref issues); sink.SkippedFiles.Add(f); }
        void AddError(ArchiveError e) { Interlocked.Increment(ref issues); Interlocked.Increment(ref errorCount); sink.Errors.Add(e); }
        try
        {
            separateTempPath = ArchiveTempFile.NewPath(work);
            ArchiveTempFile.RemoveOldArchiveInsideSources(destPath, [sourcePath]);
            if (TakesHandRolledWriter(settings, sourcePath))
            {
                // T-F193/T-F299: the only writer that can encrypt or store an entry Deflate grew. A
                // one-source "single archive" of its own; WorkItemEnumerator names the entries
                // exactly as the branches below do.
                var callbacks = new Zip.ParallelSingleArchiveWriter.ReportCallbacks(AddSkipped, AddError);
                OffsetProgress? offsetProgress = progress is null ? null : new OffsetProgress(progress, baseOffset, totalSourceBytes);
                int entries = await Zip.ParallelSingleArchiveWriter.WriteAsync(
                    separateTempPath, [sourcePath], settings, pathSize, callbacks, offsetProgress, cancellationToken)
                    .ConfigureAwait(false);
                hasEntries = entries > 0;
            }
            else if (Directory.Exists(sourcePath))
            {
                using ZipArchive archive = ZipFile.Open(separateTempPath, ZipArchiveMode.Create); // NOSONAR: S6966 — on a pool thread already; synchronous I/O on purpose (docs/CONVENTIONS.md)
                var context = new DirectoryArchiveContext(
                    sourcePath, settings.NameOf(sourcePath), compressionLevel, AddSkipped, AddError, totalSourceBytes, progress)
                {
                    Names = settings.Names,
                    SourceShare = settings.SourceShare,
                    Pause = settings.Pause,
                };
                await AddDirectoryToArchiveAsync(archive, sourcePath, context, baseOffset, cancellationToken)
                    .ConfigureAwait(false);
                hasEntries = null; // a file that failed below the folder is reported, not thrown
            }
            else if (File.Exists(sourcePath))
            {
                using ZipArchive archive = ZipFile.Open(separateTempPath, ZipArchiveMode.Create); // NOSONAR: S6966 — on a pool thread already; synchronous I/O on purpose (docs/CONVENTIONS.md)
                await AddEntryFromFileAsync(archive, sourcePath, settings.NameOf(sourcePath),
                    compressionLevel, new EntryWriteProgress(totalSourceBytes, baseOffset, progress, settings.Pause), settings.SourceShare, cancellationToken)
                    .ConfigureAwait(false);
                hasEntries = true; // any failure of the one entry throws before the commit
            }
            else
            {
                AddError(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.SourceNotFound, sourcePath)));
                Interlocked.Add(ref completedBytesBox[0], pathSize);
                return;
            }

            // T-F60: Only commit if at least one entry was written (e.g. a directory
            // where all contained files failed would otherwise leave an empty archive).
            // T-F260: never commit after a cancel (see ArchiveSingleArchiveModeAsync's same gate).
            cancellationToken.ThrowIfCancellationRequested();
            bool stoppedAtUnreadable = settings.StopOnUnreadableSource && Interlocked.CompareExchange(ref errorCount, 0, 0) > 0;
            committed = await CommitSeparateIfWrittenAsync(
                separateTempPath, destPath, replacesExisting, stoppedAtUnreadable ? false : hasEntries, sink, settings, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteBestEffort(separateTempPath);
            Interlocked.Add(ref completedBytesBox[0], pathSize);
            throw;
        }
        catch (IOException ex)
        {
            TryDeleteBestEffort(separateTempPath);
            AddError(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeleteBestEffort(separateTempPath);
            AddError(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteBestEffort(separateTempPath);
            AddError(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.UnexpectedError, CoreMessages.Detail(ex)), ex));
        }

        Interlocked.Add(ref completedBytesBox[0], pathSize);
        // issues is counted through Interlocked by the callbacks above, so it is read the same way.
        bool clean = Interlocked.CompareExchange(ref issues, 0, 0) == 0 && !settings.Names.Filters;
        sink.Sources.Add(SourceOutcomeRules.Classify(sourcePath, committed, clean));
    }

    // hasEntries: false to discard the archive, null when only opening it can tell.
    private static async Task<bool> CommitSeparateIfWrittenAsync(
        string tempPath, string destPath, bool replacesExisting, bool? hasEntries,
        ArchiveResultSink sink, Zip.ParallelSingleArchiveWriter.CompressionSettings settings, CancellationToken cancellationToken)
    {
        if (hasEntries == false || (hasEntries is null && !HasTempEntries(tempPath)))
        {
            TryDeleteBestEffort(tempPath);
            return false;
        }
        sink.CreatedFiles.Add(await ArchiveTempFile.CommitAsync(tempPath, destPath, replacesExisting, settings.TestBeforeCommit, settings.Password, cancellationToken)
            .ConfigureAwait(false));
        return true;
    }

    // T-F193: maps one encrypted SeparateArchives worker's own 0..totalBytes progress onto the
    // whole operation's scale, from the same approximate shared baseline the unencrypted workers
    // use, capped at 99 so no single archive's own finish (including the inner writer's terminal
    // 100%) reads as the whole operation's: ArchiveSeparateArchivesModeAsync alone reports the
    // real 100% once every archive is done.
    private sealed class OffsetProgress(IProgress<ProgressReport> inner, long baseOffset, long totalBytes) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value)
        {
            if (totalBytes <= 0)
                return;
            long transferred = Math.Min(baseOffset + value.BytesTransferred, totalBytes);
            inner.Report(new ProgressReport
            {
                Percent = (int)Math.Min(99, transferred * 100L / totalBytes),
                BytesTransferred = transferred,
                TotalBytes = totalBytes,
                CurrentFile = value.CurrentFile,
            });
        }
    }

    private static void TryDeleteBestEffort(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort */ }
    }

    /// <inheritdoc/>
    public async Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // T-F06: one instance for the whole call, constructed before the loop below, so an
        // "apply to all" decision on one archive's conflict survives across every subsequent
        // archive in this same ArchivePaths batch, not just the current archive's entries.
        var conflictResolver = new ConflictResolver(options.OnConflict, options.ResolveConflictAsync);
        // T-F189: 3 attempts — wrong-password retries make sense for reading (unlike ArchiveAsync's
        // Encrypt direction, which passes 1; see PasswordResolver's own doc comment).
        var passwordResolver = new PasswordResolver(options.ResolvePasswordAsync, maxAttempts: 3);
        IProgress<ProgressReport>? reported = PausableProgress.For(options.Pause, progress);

        bool destinationExisted = Directory.Exists(options.DestinationFolder);
        if (DestinationFolder.TryCreate(options.DestinationFolder) is { } folderFailure)
            return DestinationFolder.ExtractionRefused(options.ArchivePaths, folderFailure);
        ArchiveResult? result = null;
        try
        {
            result = await ExtractArchivesAsync(options, conflictResolver, passwordResolver, reported, cancellationToken)
                .ConfigureAwait(false);
            return result;
        }
        finally
        {
            // T-F230: a run that produced nothing must not leave behind the (empty) folder it
            // created — e.g. Shell's fresh "Extract to <name>\" folder. Never one CreatedFiles names.
            if (!destinationExisted && (result is null || result.CreatedFiles.Count == 0))
                TryDeleteEmptyDirectory(options.DestinationFolder);
        }
    }

    internal static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch { /* best-effort */ }
    }

    private async Task<ArchiveResult> ExtractArchivesAsync(
        ExtractOptions options, ConflictResolver conflictResolver, PasswordResolver passwordResolver,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        var errors = new List<ArchiveError>();
        var createdFiles = new List<string>();
        var skippedFiles = new List<SkippedFile>();
        int total = options.ArchivePaths.Count;
        bool singleArchive = total == 1;
        var sources = new List<SourceResult>();
        // Entries skipped because they already exist at the destination — not reported in
        // SkippedFiles (the summary dialog stays as it was), but they make the archive Partial.
        var conflictSkipped = new List<(string Path, bool ByUser, bool InRun)>();
        var warnings = new List<ArchiveWarning>();
        // T-F419/T-F420: every path this extraction writes, over all its archives. An archive one of
        // whose entries a later one replaced (Overwrite) is not wholly on disk, so not deletable.
        // Not reported - 7-Zip's -y does the same, exit 0.
        ExtractionNameRegistry names = options.SharedNames ?? new ExtractionNameRegistry();

        for (int i = 0; i < total; i++)
        {
            // T-F260: a cancel between archives throws like a cancel inside one — never a result
            // that looks finished (T-F245).
            cancellationToken.ThrowIfCancellationRequested();

            string archivePath = options.ArchivePaths[i];
            int errorsBefore = errors.Count, skippedBefore = skippedFiles.Count, createdBefore = createdFiles.Count,
                conflictSkippedBefore = conflictSkipped.Count;
            names.CurrentArchive = archivePath;

            (bool rejected, ResolvedZipPassword? password) = await TryRejectUnsupportedOrEncryptedZipAsync(
                archivePath, errors, skippedFiles, passwordResolver, options.SelectedEntryPaths, options.EntryFilter, cancellationToken).ConfigureAwait(false);
            if (!rejected)
            {
                IProgress<ProgressReport>? archiveProgress = singleArchive ? progress : null;
                var sink = new ZipExtractResultSink(errors, createdFiles, skippedFiles, conflictSkipped, warnings, names);
                await ExtractOneZipWithErrorMappingAsync(
                    archivePath, options, conflictResolver, password, sink, archiveProgress, cancellationToken).ConfigureAwait(false);
            }

            // T-F265: a subset extraction never makes the whole archive deletable.
            sources.Add(SourceOutcomeRules.Classify(archivePath,
                produced: createdFiles.Count > createdBefore,
                clean: errors.Count == errorsBefore && skippedFiles.Count == skippedBefore
                    && conflictSkipped.Count == conflictSkippedBefore
                    && options.SelectedEntryPaths is null && options.EntryFilter is null));

            if (!singleArchive) progress?.Report(new ProgressReport { Percent = (i + 1) * 100 / total, BytesTransferred = 0, TotalBytes = 0 });
        }
        sources = SourceOutcomeRules.DowngradeNotWhollyOnDisk(sources, names);

        var result = new ArchiveResult
        {
            CreatedFiles = createdFiles,
            Errors = errors,
            SkippedFiles = skippedFiles,
            Warnings = warnings,
            KeptExistingFiles = [.. conflictSkipped.Where(skip => !skip.ByUser).Select(skip => CoreMessages.Skip(skip.Path,
                skip.InRun ? MessageCode.FileWrittenEarlierInThisRun : MessageCode.FileExistsAtDestination))],
            UserSkippedEntryCount = conflictResolver.UserSkipCount,
            Sources = sources,
        };

        if (result.Success && options.OpenDestinationFolder)
        {
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        }

        return result;
    }

    // T-F117: a known-but-unsupported format (RAR/7z/GZip/etc.) is a benign skip, but bytes
    // matching no known archive signature at all (empty file, garbage, a truncated-past-
    // recognition download) is not — it must surface as a real error, not a silent no-op, per
    // this project's "loud error always" convention. Returns (Rejected: true) when the archive
    // was rejected (recorded into errors/skippedFiles already) and extraction should not run at
    // all; otherwise (Rejected: false, Password) — Password is non-null only when the archive
    // contains at least one encrypted entry AND passwordResolver successfully resolved it (T-F189).
    private async Task<(bool Rejected, ResolvedZipPassword? Password)> TryRejectUnsupportedOrEncryptedZipAsync(
        string archivePath, List<ArchiveError> errors, List<SkippedFile> skippedFiles,
        PasswordResolver passwordResolver, IReadOnlyList<string>? selectedEntryPaths, Func<string, bool, bool>? entryFilter,
        CancellationToken cancellationToken)
    {
        // T-F509: "x.zip " opens a twin "x.zip"; extracting it, then recycling the archive, took the twin.
        if (InputPaths.ArchiveProblem(archivePath) is { } pathProblem)
        {
            errors.Add(CoreMessages.Error(archivePath, pathProblem));
            return (true, null);
        }

        if (!IsZipFile(archivePath))
        {
            CoreText? reason = GetKnownArchiveReason(archivePath);
            if (reason is not null)
                skippedFiles.Add(CoreMessages.Skip(archivePath, reason));
            else
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.NotAnArchiveExtract)));
            return (true, null);
        }

        if (IsZipBlocked)
        {
            skippedFiles.Add(CoreMessages.Skip(archivePath, ZipBlockedReason));
            return (true, null);
        }

        Func<string, bool>? passes = ExtractionPasses(selectedEntryPaths, entryFilter);
        if (NeedsPassword(archivePath, NameCodePages, passes, cancellationToken))
        {
            ZipPasswordResolution resolution = await ResolveArchivePasswordAsync(archivePath, passwordResolver, NameCodePages, passes, cancellationToken).ConfigureAwait(false);
            if (resolution.Password is not null)
                return (false, resolution.Password);

            errors.Add(CoreMessages.Error(archivePath, resolution.Unreadable ?? CoreMessages.Text(passwordResolver.RememberedPasswordRejected
                ? MessageCode.RememberedPasswordDoesNotFit : MessageCode.PasswordProtectedExtract), resolution.Cause));
            return (true, null);
        }

        return (false, null);
    }

    // T-F189: password is requested once per archive, here — before temp-dir creation or
    // destination planning, never lazily inside the per-entry extraction loop. Verifies the
    // candidate password against the FIRST encrypted entry only (a cheap, small read regardless
    // of that entry's real size) — good enough to decide "prompt again" vs "proceed"; a rare
    // per-entry-only failure later (a different password on a different entry, or corruption)
    // surfaces as a normal per-entry ArchiveError in the extraction loop instead.
    // T-F194: internal (not private) — AntivirusScanService resolves an archive's password through
    // this exact same verify-against-first-encrypted-entry path rather than a second copy.
    // T-F417: passes (a filter or selection, by decoded entry name) narrows the probe to the
    // encrypted entries that will be read; null means every entry is.
    // T-F521: the archive's structure is read before the password is asked for, outside the catch
    // below - a structure that cannot be read is damaged, and no password opens it.
    internal static async Task<ZipPasswordResolution> ResolveArchivePasswordAsync(
        string archivePath, PasswordResolver passwordResolver, ZipNameCodePages codePages, Func<string, bool>? passes = null,
        CancellationToken cancellationToken = default)
    {
        LocatedZipEntry? probe;
        try
        {
            // T-F243: the smallest encrypted entry, so the full check below stays cheap.
            probe = SmallestEncryptedEntryThatPasses(archivePath, codePages, passes, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return new ZipPasswordResolution(null, CoreMessages.Text(MessageCode.ZipCorrupted), ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ZipPasswordResolution(null, CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex);
        }
        if (probe is null)
            return new ZipPasswordResolution(null, null, null); // nothing encrypted passes: the callers ask NeedsPassword first, so defensive

        // T-F189 (advisor-caught): the verify callback below calls EncryptedZipEntryReader.TryOpen,
        // which can throw InvalidDataException for a structurally-odd entry (its own Zip64-sentinel
        // guard, corrupted extra field, etc.); caught here, never thrown to the callers, and
        // reported at the call site as "password-protected", as before T-F521.
        try
        {
            using FileStream fs = File.OpenRead(archivePath);
            string? text = await passwordResolver.ResolveAsync(
                Path.GetFileName(archivePath),
                PasswordPurpose.Decrypt,
                candidate => ChoosePasswordEncoding(fs, probe, candidate, codePages.Ansi) is not null).ConfigureAwait(false);
            if (text is null)
                return new ZipPasswordResolution(null, null, null);

            // A sticky "apply to remaining" answer skips verify; if it fits no encoding here, the
            // entries fail one by one, as they did before T-F244.
            Encoding encoding = ChoosePasswordEncoding(fs, probe, text, codePages.Ansi)
                ?? EncryptedZipEntryReader.PasswordEncodings(text, probe.CompressionMethod == 99, codePages.Ansi)[0];
            return new ZipPasswordResolution(new ResolvedZipPassword(text, encoding), null, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            return new ZipPasswordResolution(null, null, null);
        }
    }

    /// <summary>T-F521: the password, or why the archive could not be read before one was asked for
    /// (<see cref="Unreadable"/>, with its <see cref="Cause"/>); all null when none was resolved.</summary>
    internal sealed record ZipPasswordResolution(ResolvedZipPassword? Password, CoreText? Unreadable, Exception? Cause);

    /// <summary>T-F244: a resolved password plus the one encoding its bytes are taken in for every
    /// entry of the archive.</summary>
    internal sealed record ResolvedZipPassword(string Text, Encoding Encoding);

    // T-F417: as 7-Zip, whose filtered "t"/"x" asks for no password when no encrypted entry passes
    // (measured, DECISIONS.md). T-F243: the smallest, so the full check stays cheap. T-F529: one
    // walk, nothing held. Throws what a local header that cannot be read throws; callers decide.
    private static LocatedZipEntry? SmallestEncryptedEntryThatPasses(
        string archivePath, ZipNameCodePages codePages, Func<string, bool>? passes, CancellationToken cancellationToken)
    {
        using var catalog = ZipCatalog.Open(archivePath, codePages);
        LocatedZipEntry? smallest = null;
        foreach ((string name, LocatedZipEntry located) in catalog.Located())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (located.GeneralPurposeEncryptedBit && (passes is null || passes(name))
                && (smallest is null || located.CompressedSize < smallest.CompressedSize))
                smallest = located;
        }
        return smallest;
    }

    // T-F417: whether the archive's password must be asked for at all. An archive this cannot read
    // is asked about as before; the reading that follows reports what is wrong with it.
    private static bool NeedsPassword(string archivePath, ZipNameCodePages codePages, Func<string, bool>? passes, CancellationToken cancellationToken)
    {
        if (!IsEncryptedZip(archivePath))
            return false;
        // T-F571: the central directory's bit alone is not enough - an entry whose local header says
        // otherwise is refused, not decrypted - so the probe the password is checked on decides.
        try
        {
            return SmallestEncryptedEntryThatPasses(archivePath, codePages, passes, cancellationToken) is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // T-F417: the entries an extraction reads - the same rule as ExtractWithSmartFolderingCoreAsync's
    // selection (a name, or anything under a selected folder) and filter; null when it reads all.
    private static Func<string, bool>? ExtractionPasses(IReadOnlyList<string>? selectedEntryPaths, Func<string, bool, bool>? entryFilter)
    {
        HashSet<string>? selected = selectedEntryPaths is { Count: > 0 } ? new(selectedEntryPaths, StringComparer.Ordinal) : null;
        if (selected is null && entryFilter is null)
            return null;
        return name =>
            (selected is null || selected.Contains(name) || selected.Any(s => name.StartsWith(s + "/", StringComparison.Ordinal)))
            && (entryFilter is null || entryFilter(name, name.EndsWith('/')));
    }

    // T-F243 item 3 / T-F244 item 3: ZipCrypto's one-byte check accepts ~1 in 256 wrong passwords
    // — and ~1 in 256 wrong ENCODINGS of the right one. The encoding is therefore chosen once per
    // archive, here, by a full check of a small ZipCrypto probe entry (decrypted, CRC-32 checked),
    // never per entry; a colliding wrong password is rejected while the user can still be asked
    // again. A probe above the limit (compressed or declared size — a small entry can declare a
    // huge one) keeps the cheap check only; its later CRC failure stays a per-entry error.
    internal const long PasswordProbeFullCheckLimitBytes = 4L * 1024 * 1024;

    private static Encoding? ChoosePasswordEncoding(Stream zipStream, LocatedZipEntry probe, string password, Encoding ansi)
    {
        foreach (Encoding encoding in EncryptedZipEntryReader.PasswordEncodings(password, probe.CompressionMethod == 99, ansi))
        {
            if (EncryptedZipEntryReader.VerifyPassword(zipStream, probe, password, encoding) == EncryptedZipReadResult.Success
                && ProbeDecryptsIntact(zipStream, probe, password, encoding))
                return encoding;
        }
        return null;
    }

    private static bool ProbeDecryptsIntact(Stream zipStream, LocatedZipEntry probe, string password, Encoding encoding)
    {
        // AES: the 2-byte verifier decides (1 in 65,536); an HMAC failure after it means tampering,
        // which must stay "corrupted", never turn into "wrong password".
        if (probe.CompressionMethod == 99
            || probe.CompressedSize > PasswordProbeFullCheckLimitBytes || probe.UncompressedSize > PasswordProbeFullCheckLimitBytes)
            return true;

        (EncryptedZipReadResult result, Stream? content) = EncryptedZipEntryReader.TryOpen(zipStream, probe, password, encoding);
        if (result != EncryptedZipReadResult.Success)
            return result == EncryptedZipReadResult.UnsupportedCompressionMethod;
        try
        {
            using (content)
                content!.CopyTo(Stream.Null);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // The three List sinks ExtractOneZipWithErrorMappingAsync writes into — bundled to cut S107's
    // parameter count. Named distinctly from ArchiveSingleSeparatePathAsync's own ArchiveResultSink
    // (ConcurrentBag-typed, for its parallel workers) since this one is plain List-typed.
    private sealed record ZipExtractResultSink(
        List<ArchiveError> Errors,
        List<string> CreatedFiles,
        List<SkippedFile> SkippedFiles,
        List<(string Path, bool ByUser, bool InRun)> ConflictSkippedEntries,
        List<ArchiveWarning> Warnings,
        ExtractionNameRegistry Names);

    private async Task ExtractOneZipWithErrorMappingAsync(
        string archivePath, ExtractOptions options, ConflictResolver conflictResolver,
        ResolvedZipPassword? password, ZipExtractResultSink sink, IProgress<ProgressReport>? archiveProgress, CancellationToken cancellationToken)
    {
        try
        {
            bool alreadyIsolated = options.Mode == ExtractMode.SeparateFolders;
            string destDir = alreadyIsolated
                ? Path.Combine(options.DestinationFolder,
                    options.SeparateFolderName ?? ArchiveNaming.GetFolderName(archivePath))
                : options.DestinationFolder;
            var context = new ZipExtractionContext(
                conflictResolver, sink.SkippedFiles, options.ConfirmCompressionBombExtraction, _policy.EffectiveMotwMode(options.ApplyDownloadMark), archiveProgress, sink.Errors,
                sink.ConflictSkippedEntries, NameCodePages, password, options.EliminateDuplicateRootFolder, sink.Warnings, options.OnItemExtracted, options.EntryFilter,
                options.DuplicateRootName, sink.Names)
            {
                KeepDamaged = options.KeepDamagedFiles && !_policy.DisableKeepDamagedFiles,
                Pause = options.Pause,
            };
            (string? actualDest, bool anyExtracted) = await Task.Run(async () =>
                await ExtractWithSmartFolderingAsync(archivePath, destDir, alreadyIsolated,
                    options.DestinationFolder, options.SelectedEntryPaths, context, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            // T-F87: an archive whose entries were all individually skipped (e.g. every entry
            // already exists at the destination with OnConflict=Skip) must not be reported as
            // CreatedFiles — MainViewModel uses this list to decide whether DeleteAfterOperation
            // may delete the source archive.
            if (anyExtracted)
                sink.CreatedFiles.Add(actualDest);
        }
        catch (IOException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Wrap(MessageCode.CannotExtractArchive, ex), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.AccessDeniedExtractingArchive, CoreMessages.Detail(ex)), ex));
        }
        catch (InvalidDataException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.ZipCorrupted), ex));
        }
    }

    /// <inheritdoc/>
    public async Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<ArchiveError>();
        var skippedFiles = new List<SkippedFile>();
        var sources = new List<SourceResult>();
        var passwordResolver = new PasswordResolver(resolvePasswordAsync, maxAttempts: 3);

        int total = archivePaths.Count;
        var meter = new TestMeter(PausableProgress.For(pause, progress), pause, total, cancellationToken);
        for (int i = 0; i < total; i++)
        {
            // T-F268: was `break`, which returned Success = true for a cancelled Test (T-F260 contract).
            cancellationToken.ThrowIfCancellationRequested();

            meter.StartArchive(i);
            await TestOneArchiveAsync(archivePaths[i], passwordResolver, entryFilter, errors, skippedFiles, sources, meter)
                .ConfigureAwait(false);
            meter.EndArchive();
        }

        return new ArchiveResult
        {
            Errors = errors,
            SkippedFiles = skippedFiles,
            Sources = sources,
        };
    }

    // TestOneArchiveAsync's refusals of the archive as a whole, each added as an error or a skip.
    private bool RefusedBeforeEntries(string archivePath, List<ArchiveError> errors, List<SkippedFile> skippedFiles)
    {
        if (InputPaths.ArchiveProblem(archivePath) is { } pathProblem)
        {
            errors.Add(CoreMessages.Error(archivePath, pathProblem));
            return true;
        }

        if (!IsZipFile(archivePath))
        {
            // T-F117: see ExtractAsync's identical branch — unrecognized bytes are a real
            // error, not a silent no-op, distinct from a known-but-unsupported format skip.
            CoreText? reason = GetKnownArchiveReason(archivePath);
            if (reason is not null)
                skippedFiles.Add(CoreMessages.Skip(archivePath, reason));
            else
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.NotAnArchiveTest)));
            return true;
        }

        if (IsZipBlocked)
        {
            skippedFiles.Add(CoreMessages.Skip(archivePath, ZipBlockedReason));
            return true;
        }
        return false;
    }

    // One archive of TestAsync's loop.
    private async Task TestOneArchiveAsync(
        string archivePath, PasswordResolver passwordResolver, Func<string, bool, bool>? entryFilter, List<ArchiveError> errors,
        List<SkippedFile> skippedFiles, List<SourceResult> sources, TestMeter meter)
    {
        CancellationToken cancellationToken = meter.Token;
        if (RefusedBeforeEntries(archivePath, errors, skippedFiles))
            return;

        ResolvedZipPassword? password = null;
        Func<string, bool>? passes = entryFilter is null ? null : name => entryFilter(name, name.EndsWith('/'));
        if (NeedsPassword(archivePath, NameCodePages, passes, cancellationToken))
        {
            ZipPasswordResolution resolution = await ResolveArchivePasswordAsync(archivePath, passwordResolver, NameCodePages, passes, cancellationToken).ConfigureAwait(false);
            password = resolution.Password;
            if (password is null)
            {
                errors.Add(CoreMessages.Error(archivePath, resolution.Unreadable ?? CoreMessages.Text(passwordResolver.RememberedPasswordRejected
                    ? MessageCode.RememberedPasswordDoesNotFit : MessageCode.PasswordProtectedTest), resolution.Cause));
                return;
            }
        }

        // T-F274: a source is recorded only once its entries were actually read — a skipped or
        // refused archive leaves none, so a Test that read nothing reports NothingDone.
        int errorsBefore = errors.Count;
        try
        {
            // T-F609: every core where the archive's disk is known to have no seek penalty; one entry
            // at a time where it has one or does not answer, as the parallel writer decides (T-F352).
            // Asked only of an archive with more than one run of content.
            Func<int> readers = () => HasNoSeekPenalty(archivePath) ? Environment.ProcessorCount : 1;
            var run = new EntryTestRun(archivePath, password, NameCodePages, entryFilter, meter, TestRunBytes);
            await Task.Run(() => TestArchiveEntries(run, readers, errors), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex));
        }
        catch (InvalidDataException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.ZipCorrupted), ex));
        }
        sources.Add(SourceOutcomeRules.Classify(archivePath, produced: true, clean: errors.Count == errorsBefore));
    }

    /// <inheritdoc/>
    public Task<ArchiveListResult> ListEntriesAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        ListingCallback.CollectAsync(onEntry => ListEntriesAsync(archivePath, onEntry, cancellationToken));

    /// <inheritdoc/>
    public async Task<ArchiveListSummary> ListEntriesAsync(
        string archivePath,
        Action<ArchiveEntryInfo> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onEntry);
        if (IsZipBlocked)
            return CoreMessages.Summary(CoreMessages.ListFailure(ZipBlockedReason));
        if (InputPaths.ArchiveProblem(archivePath) is { } pathProblem)
            return CoreMessages.Summary(CoreMessages.ListFailure(pathProblem));
        return await ListingCallback.RunAsync(onEntry, guarded => StreamEntriesAsync(archivePath, guarded, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ArchiveListSummary> StreamEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken)
    {
        try
        {
            long passed = await Task.Run(() =>
            {
                using var catalog = ZipCatalog.Open(archivePath, NameCodePages);

                // T-F189: only paid for an archive that actually has an encrypted entry (the
                // Archive Browser calls ListEntriesAsync on every navigation — see docs/DECISIONS.md's
                // T-F189 entry for why this stays gated behind the cheap IsEncryptedZip check).
                // A batch whose local headers cannot be read is listed without the AE-2 Crc32=null
                // refinement: the Archive Browser could list such an archive before T-F189.
                ZipLocate locate = IsEncryptedZip(archivePath) ? ZipLocate.BestEffort : ZipLocate.None;
                // T-F540: what the walk would refuse, refused before the first entry is passed on;
                // then each entry goes to the caller as the walk reads it, never kept.
                catalog.Check(locate, cancellationToken);
                long count = 0;
                foreach (NamedZipEntry named in catalog.Entries(locate: locate, compareHeaders: false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    onEntry(ToEntryInfo(named));
                    count++;
                }
                return count;
            }, cancellationToken).ConfigureAwait(false);

            return new ArchiveListSummary { Success = true, Count = passed };
        }
        catch (InvalidDataException) when (!IsZipFile(archivePath))
        {
            // T-F221: .NET's own "Central Directory corrupt" for a file that was never a ZIP (an
            // empty or garbage stdin, a text file) said nothing useful.
            return CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.Text(MessageCode.NotAnArchiveList)));
        }
        catch (InvalidDataException ex) when (CoreMessages.IsUncoded(ex))
        {
            // T-F341: .NET's own reader text is English only; say what Test and Extract say.
            return CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.Text(MessageCode.ZipCorrupted)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.FromException(ex)));
        }
    }

    private static ArchiveEntryInfo ToEntryInfo(NamedZipEntry named)
    {
        ZipArchiveEntry e = named.Entry;
        // AE-2 zeroes the header CRC-32 by design (HMAC is the sole authority) — report
        // null rather than a misleading 0, consistent with ArchiveEntryInfo.Crc32's
        // existing nullable convention (0 is itself a legitimate CRC-32 for other entries).
        LocatedZipEntry? located = named.Located;
        bool isAe2WithZeroedCrc = located is { CompressionMethod: 99, AeVersion: 2 };

        bool isDirectory = named.FullName.EndsWith('/');
        return new ArchiveEntryInfo
        {
            Path = named.FullName.TrimEnd('/'),
            Size = e.Length,
            CompressedSize = e.CompressedLength,
            Modified = e.LastWriteTime.DateTime,
            IsDirectory = isDirectory,
            Crc32 = isDirectory || isAe2WithZeroedCrc ? null : e.Crc32,
            Encryption = EncryptionOf(e, located),
            AesVersion = located?.AeVersion,
        };
    }

    private static EntryEncryption EncryptionOf(ZipArchiveEntry entry, LocatedZipEntry? located)
    {
        if (!entry.IsEncrypted)
            return EntryEncryption.None;
        if (located is null || located.StrongEncryptionBit)
            return EntryEncryption.Unknown;
        if (located.CompressionMethod != 99)
            return EntryEncryption.ZipCrypto;
        return located.AesStrengthBits switch
        {
            128 => EntryEncryption.Aes128,
            192 => EntryEncryption.Aes192,
            256 => EntryEncryption.Aes256,
            _ => EntryEncryption.Unknown,
        };
    }

    /// <summary>
    /// T-F280: local file headers that disagree with the central directory, as one message per
    /// archive (a hostile archive must not flood the summary): how many entries, and the first one.
    /// Test reports it as an error; extraction, which reads by the central directory, as a warning.
    /// T-F632: gathered by the walk that reads the entries, never by a pass of its own over the archive.
    /// </summary>
    private sealed class HeaderMismatches
    {
        private int _count;
        private string _first = "";

        public CoreText? Summary => _count == 0 ? null
            : CoreMessages.Text(MessageCode.LocalHeaderMismatch, _count.ToString(CultureInfo.InvariantCulture), _first);

        public void Note(NamedZipEntry named)
        {
            if (named.HeaderMismatch && _count++ == 0)
                _first = named.FullName;
        }
    }

    // Reads every entry's decompressed bytes and compares a freshly computed CRC-32 against
    // the value declared in the entry's header — System.IO.Compression never validates this
    // itself on read, so a bit-flipped-but-structurally-valid entry would otherwise extract
    // "successfully" with silently wrong content. T-F189: password is non-null only when this
    // archive contains at least one encrypted entry and a password was already resolved once,
    // upfront, in TestAsync — same "once per archive" rule as ExtractAsync.
    private static void TestArchiveEntries(EntryTestRun run, Func<int> readers, List<ArchiveError> errors)
    {
        using var catalog = ZipCatalog.Open(run.ArchivePath, run.CodePages);
        // T-F529: the whole archive's checks, before any entry is reported.
        catalog.Check(run.Locate, run.Meter.Token);
        long tested = TestedBytes(catalog, run.Meter.Token);
        run.Meter.SetTotal(tested);

        // T-F609: no more readers than runs of content: a small archive (most of a selection of many)
        // is read one entry at a time, with no threads started for it.
        long runs = (tested / run.RunBytes) + 1;
        int useful = runs > 1 ? (int)Math.Min(readers(), runs) : 1;
        int archiveErrors = errors.Count;
        try
        {
            if (useful > 1)
                TestEntriesSideBySide(catalog, run, useful, errors);
            else
                TestEntriesOneAtATime(catalog, run, errors);
        }
        finally
        {
            // T-F280: as 7-Zip's Test reports "Headers Error"; ahead of the entries' own errors, and
            // also when a read that failed ended the Test.
            if (run.Headers.Summary is { } mismatch)
                errors.Insert(archiveErrors, CoreMessages.Error(run.ArchivePath, mismatch));
        }
    }

    // One archive's Test, as each entry's reader needs it.
    private sealed record EntryTestRun(
        string ArchivePath, ResolvedZipPassword? Password, ZipNameCodePages CodePages, Func<string, bool, bool>? EntryFilter, TestMeter Meter,
        long RunBytes)
    {
        public ZipLocate Locate => Password is not null ? ZipLocate.Required : ZipLocate.None;

        /// <summary>Noted by the one walk that decides every entry, filtered out or not.</summary>
        public HeaderMismatches Headers { get; } = new();

        public FileStream? OpenRawArchive() => Password is not null ? File.OpenRead(ArchivePath) : null;
    }

    private static void TestEntriesOneAtATime(ZipCatalog catalog, EntryTestRun run, List<ArchiveError> errors)
    {
        using FileStream? rawArchiveStream = run.OpenRawArchive();
        foreach (NamedZipEntry named in catalog.Entries(collisions: true, run.Locate))
        {
            // T-F279: was `break`, which reported a cancelled archive as tested with no errors.
            run.Meter.Token.ThrowIfCancellationRequested();
            run.Headers.Note(named);
            if (ReadsData(run, named, out ArchiveError? refusal))
                TestEntryData(run, named, rawArchiveStream, errors);
            else
            {
                run.Meter.WithoutData();
                if (refusal is not null)
                    errors.Add(refusal);
            }
        }
    }

    // ReadsData for TestEntriesSideBySide: a refusal kept with its entry's index.
    private static bool ReadsData(EntryTestRun run, NamedZipEntry named, List<(int Index, ArchiveError Error)> refusals)
    {
        if (ReadsData(run, named, out ArchiveError? refusal))
            return true;
        if (refusal is not null)
            refusals.Add((named.Index, refusal));
        return false;
    }

    // What a Test does with an entry before its data: true to read the data; otherwise the error the
    // entry is refused with, if any.
    private static bool ReadsData(EntryTestRun run, NamedZipEntry named, out ArchiveError? refusal)
    {
        refusal = null;
        bool isFolder = named.FullName.EndsWith('/');
        // T-F410: asked first, folders too, so a filter counts what it let through as on extraction.
        if (FilteredOut(run.EntryFilter, named.FullName, isFolder))
            return false;
        // T-F571: a folder too, as extraction reports it (7-Zip's Test reports one as well).
        if (named.HeadersDisagree)
        {
            refusal = CoreMessages.Error(run.ArchivePath, CoreMessages.Text(MessageCode.EntryHeadersDisagree, named.FullName));
            return false;
        }
        if (isFolder)
            return false; // directory entry — no data to verify
        if (named.CollidesAfterDecoding)
        {
            refusal = CoreMessages.Error(run.ArchivePath, CollisionMessage(named.FullName));
            return false;
        }
        return true;
    }

    private static void TestEntryData(EntryTestRun run, NamedZipEntry named, Stream? rawArchiveStream, List<ArchiveError> errors)
    {
        if (named.Encrypted is { } located)
            TestEncryptedEntry(run, named, located, rawArchiveStream!, errors);
        else
            TestPlainEntry(run.ArchivePath, named.FullName, named.Entry, errors, run.Meter);
    }

    /// <summary>
    /// T-F609: one Test's entries read on several cores. <see cref="QueueEntries"/> decides each entry
    /// as <see cref="TestEntriesOneAtATime"/> does; the entries with data to read go by their indices
    /// through a bounded queue to readers with catalogs of their own. The queue is first in, first out,
    /// so each reader's indices rise and its walk only moves forward, reading just the batches that hold
    /// its entries. Every error keeps its entry's index and goes into the list in the walk's order at
    /// the end. A failure that ends the Test (a read, the walk) keeps only the errors before the entry
    /// it came at and is thrown, as one at a time; a cancel is thrown as itself.
    /// </summary>
    private static void TestEntriesSideBySide(ZipCatalog catalog, EntryTestRun run, int readers, List<ArchiveError> errors)
    {
        CancellationToken token = run.Meter.Token;
        using var failures = new TestFailures(token);
        var refusals = new List<(int Index, ArchiveError Error)>();
        var readerTasks = new Task<List<(int Index, ArchiveError Error)>>[readers];
        using (var queue = new BlockingCollection<int[]>(boundedCapacity: 2 * readers))
        {
            for (int i = 0; i < readers; i++)
            {
                readerTasks[i] = Task.Factory.StartNew(() => ReadQueuedEntries(run, queue, failures),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            try
            {
                QueueEntries(catalog, run, queue, failures, refusals);
            }
            finally
            {
                queue.CompleteAdding();
                // The readers catch what they throw (ReadQueuedEntries); none is left to wait on.
                Task.WaitAll(readerTasks, CancellationToken.None);
            }
        }

        token.ThrowIfCancellationRequested(); // T-F279: a cancelled Test never reports what it tested
        int end = failures.FirstIndex;
        errors.AddRange(refusals.Concat(readerTasks.SelectMany(task => task.Result))
            .Where(found => found.Index < end)
            .OrderBy(found => found.Index)
            .Select(found => found.Error));
        failures.ThrowFirst();
    }

    // TestEntriesSideBySide's walk. A failure of its own comes at the entry after the last it met: what
    // it decided before goes to the readers first.
    private static void QueueEntries(ZipCatalog catalog, EntryTestRun run, BlockingCollection<int[]> queue, TestFailures failures,
        List<(int Index, ArchiveError Error)> refusals)
    {
        var pending = new List<int>();
        int pendingBatch = -1;
        long pendingBytes = 0;
        int next = 0;
        Exception? failure = null;
        try
        {
            foreach (NamedZipEntry named in catalog.Entries(collisions: true, run.Locate))
            {
                next = named.Index + 1;
                run.Meter.Token.ThrowIfCancellationRequested();
                run.Headers.Note(named);
                if (!ReadsData(run, named, refusals))
                {
                    run.Meter.WithoutData();
                    continue;
                }
                if (pending.Count > 0 && (named.BatchStart != pendingBatch || pendingBytes >= run.RunBytes))
                    Send();
                pending.Add(named.Index);
                pendingBatch = named.BatchStart;
                pendingBytes += Math.Max(0, named.Entry.Length);
            }
        }
        catch (OperationCanceledException) when (failures.Stopping.IsCancellationRequested)
        {
            return; // a reader failed or the Test was cancelled: TestEntriesSideBySide throws that
        }
        catch (Exception ex) // kept, and thrown by TestEntriesSideBySide once the readers are done
        {
            failure = ex;
        }

        try
        {
            Send();
        }
        catch (OperationCanceledException) when (failures.Stopping.IsCancellationRequested)
        {
            // A reader failed or the Test was cancelled meanwhile: TestEntriesSideBySide throws that.
        }
        if (failure is not null)
            failures.Fail(next, failure);

        void Send()
        {
            if (pending.Count == 0)
                return;
            queue.Add([.. pending], failures.Stopping);
            pending.Clear();
            pendingBytes = 0;
        }
    }

    // One reader of TestEntriesSideBySide: the errors of the entries it read, each with its index.
    private static List<(int Index, ArchiveError Error)> ReadQueuedEntries(
        EntryTestRun run, BlockingCollection<int[]> queue, TestFailures failures)
    {
        var found = new List<(int Index, ArchiveError Error)>();
        var entryErrors = new List<ArchiveError>();
        ZipCatalog? catalog = null;
        IEnumerator<NamedZipEntry>? walk = null;
        FileStream? rawArchiveStream = null;
        int wanted = -1;
        try
        {
            // No token: past a failure a reader still tests the queued entries before it, as one at a
            // time would have, and the producer's CompleteAdding ends the loop.
            foreach (int[] entries in queue.GetConsumingEnumerable()) // NOSONAR: S8949 - drained on purpose, see above
            {
                foreach (int index in entries)
                {
                    // Past a failure the queue is only emptied: its later entries were never reached.
                    if (index >= failures.FirstIndex)
                        break;
                    run.Meter.Token.ThrowIfCancellationRequested();
                    wanted = index;
                    if (catalog is null)
                    {
                        catalog = ZipCatalog.Open(run.ArchivePath, run.CodePages);
                        walk = catalog.Entries(locate: run.Locate, compareHeaders: false,
                            readsBatch: (first, count) => first + count > wanted).GetEnumerator();
                        rawArchiveStream = run.OpenRawArchive();
                    }
                    TestEntryData(run, WalkTo(walk!, index), rawArchiveStream, entryErrors);
                    found.AddRange(entryErrors.Select(error => (index, error)));
                    entryErrors.Clear();
                }
            }
        }
        catch (Exception ex) // kept, and thrown by TestEntriesSideBySide if it came first
        {
            failures.Fail(wanted, ex);
        }
        finally
        {
            walk?.Dispose();
            rawArchiveStream?.Dispose();
            catalog?.Dispose();
        }
        return found;
    }

    // A reader's walk to its next entry. The decision walk met the same entry in the same file.
    private static NamedZipEntry WalkTo(IEnumerator<NamedZipEntry> walk, int index)
    {
        while (walk.MoveNext())
        {
            if (walk.Current.Index == index)
                return walk.Current;
        }
        throw new InvalidDataException("The archive changed while it was being tested.");
    }

    // TestEntriesSideBySide's failures: the earliest entry's is the one thrown, as one at a time
    // would have met it first. Stopping ends the walk's wait on a full queue once one has failed.
    private sealed class TestFailures(CancellationToken token) : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        private int _firstIndex = int.MaxValue;
        private Exception? _first;

        public CancellationToken Stopping => _stop.Token;

        public int FirstIndex => Volatile.Read(ref _firstIndex);

        public void Fail(int index, Exception exception)
        {
            lock (_lock)
            {
                if (index < _firstIndex)
                    (_first, _firstIndex) = (exception, index);
            }
            _stop.Cancel();
        }

        public void ThrowFirst()
        {
            if (_first is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_first);
        }

        public void Dispose() => _stop.Dispose();
    }

    // T-F246/T-F231: the same wrapper extraction uses, so Test and Extract agree (a stored entry
    // longer than declared fails both).
    private static void TestPlainEntry(
        string archivePath, string name, ZipArchiveEntry entry, List<ArchiveError> errors, TestMeter meter)
    {
        try
        {
            using var verified = VerifyingReadStream.OpenEntry(entry);
            DrainForTest(verified, meter);
        }
        catch (InvalidDataException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryFailed, name, CoreMessages.FromException(ex)), ex));
        }
    }

    private static bool FilteredOut(Func<string, bool, bool>? entryFilter, string name, bool isFolder) =>
        entryFilter is not null && !entryFilter(name, isFolder);

    // T-F578: the bytes a Test reads, for its bar: the declared sizes of the archive's files. Only the
    // bar uses it, so an archive that lies about them moves the bar wrongly and nothing else. The
    // entry filter is not asked here: it is asked once per entry (the CLI counts with it), so with a
    // filter the bar stops short and the archive's end takes it the rest of the way.
    private static long TestedBytes(ZipCatalog catalog, CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (ZipCatalogName name in catalog.Names())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name.IsFolder)
                continue;
            long length = Math.Max(0, name.Length);
            total = length > long.MaxValue - total ? long.MaxValue : total + length;
        }
        return total;
    }

    /// <summary>
    /// T-F578: a Test's bar inside each archive and its pause. The bytes come from the entries'
    /// streams read synchronously (T-F279), on one pool thread or, since T-F609, on each reader's own
    /// thread, so the gate is waited for there without await. The
    /// percent climbs across the archives and reaches 100 only at the last one's end.
    /// </summary>
    private sealed class TestMeter(IProgress<ProgressReport>? progress, PauseGate? pause, int archiveCount, CancellationToken token)
    {
        private const long ReportIntervalMs = 100;
        private readonly Lock _reportLock = new();
        private int _archive;
        private long _total;
        private long _read;
        private long? _lastReportMs;

        public CancellationToken Token => token;

        /// <summary>T-F632: the first archive's directory is walked before any byte is read, seconds at
        /// 100,000 files: the window says so. Once a run: the time left starts over at each such report.</summary>
        public void StartArchive(int index)
        {
            (_archive, _total, _read, _lastReportMs) = (index, 0, 0, null);
            if (index == 0)
                progress?.Report(new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive });
        }

        public void SetTotal(long total) => _total = total;

        /// <summary>For an entry with no data to wait in: a folder, an empty file, one refused or left out. An entry with data
        /// waits where it is read, so that the walk goes on filling the readers' queue.</summary>
        public void WithoutData() => pause?.Wait(token);

        /// <summary>After each buffer: stops on cancel, waits while paused, reports at most every 100 ms.
        /// T-F609: called by every reader of a Test at once; a report is made under the lock, so the
        /// percent never goes back.</summary>
        public void Read(long bytes)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Add(ref _read, bytes);
            pause?.Wait(token);
            if (progress is null)
                return;
            long now = Environment.TickCount64;
            lock (_reportLock)
            {
                if (now - _lastReportMs < ReportIntervalMs)
                    return;
                _lastReportMs = now;
                double fraction = _total > 0 ? Math.Clamp((double)Interlocked.Read(ref _read) / _total, 0, 1) : 0;
                progress.Report(Moved(Math.Min(99, (int)((_archive + fraction) * 100 / archiveCount))));
            }
        }

        /// <summary>All the bytes too: those of entries refused or left out were never read.</summary>
        public void EndArchive()
        {
            Interlocked.Exchange(ref _read, _total);
            progress?.Report(Moved((_archive + 1) * 100 / archiveCount));
        }

        // T-F632: the bytes too, as one percent of a 409 GB archive is 4 GB. One archive only: several
        // have no common total before each one's directory is read.
        private ProgressReport Moved(int percent) => archiveCount > 1
            ? new ProgressReport { Percent = percent }
            : new ProgressReport { Percent = percent, BytesTransferred = Math.Min(Interlocked.Read(ref _read), _total), TotalBytes = _total };
    }

    // T-F279: reads an entry to the end, as CopyTo(Stream.Null) did, but stops on cancel instead of
    // finishing a multi-gigabyte entry first. T-F578: and waits while paused.
    // T-F634: passes as ProgressStream's: how many times the entry is read in all, each a share of its bytes.
    private static void DrainForTest(Stream stream, TestMeter meter, int passes = 1)
    {
        // Pooled, as CopyTo's own buffer: called once per entry of an archive with many small files.
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long total = 0, counted = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                meter.Read(total / passes - counted);
                counted = total / passes;
            }
            if (total == 0)
                meter.WithoutData();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // T-F189: reuses the exact same EncryptedZipEntryReader/VerifyingReadStream machinery as
    // extraction — draining the stream to Stream.Null triggers the lazy CRC-32 check for
    // ZipCrypto/AE-1 and the declared-size cap for all (throws InvalidDataException, caught here so one bad entry
    // doesn't abort testing the rest of the archive). AE-2 has no header CRC to check (zeroed by
    // design) — HMAC, already verified inside TryOpen before this method is even reached, is the
    // whole story there; draining just runs the decompression harmlessly.
    private static void TestEncryptedEntry(
        EntryTestRun run, NamedZipEntry named, LocatedZipEntry located, Stream rawArchiveStream, List<ArchiveError> errors)
    {
        (string archivePath, string entryName, TestMeter meter) = (run.ArchivePath, named.FullName, run.Meter);
        ResolvedZipPassword password = run.Password!;
        int passes = PassesOver(located);
        (EncryptedZipReadResult result, Stream? stream) = EncryptedZipEntryReader.TryOpen(
            rawArchiveStream, located, password.Text, password.Encoding, CountFirstPass(named.Entry.Length, passes, meter.Read));
        switch (result)
        {
            case EncryptedZipReadResult.WrongPassword:
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryWrongPassword, entryName)));
                return;
            case EncryptedZipReadResult.Corrupted:
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryAuthenticationFailed, entryName)));
                return;
            case EncryptedZipReadResult.UnsupportedCompressionMethod:
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryUnsupportedEncryptedMethod, entryName)));
                return;
        }

        try
        {
            using (stream)
                DrainForTest(stream!, meter, passes);
        }
        catch (InvalidDataException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryFailed, entryName, CoreMessages.FromException(ex)), ex));
        }
    }

    // T-F634: a WinZip AES entry is read twice, its HMAC first and its content after it; each pass counts
    // for half the entry's bytes, so the bar moves in both and the total stays the content's.
    private static int PassesOver(LocatedZipEntry? located) => located?.CompressionMethod == 99 ? 2 : 1;

    private static PassProgress CountFirstPass(long entryLength, int passes, Action<long> count)
    {
        long share = FirstPassShare(entryLength, passes);
        long counted = 0;
        return (done, total) =>
        {
            long now = total > 0 ? (long)((double)done / total * share) : share;
            count(now - counted);
            counted = now;
        };
    }

    private static long FirstPassShare(long entryLength, int passes)
    {
        long length = Math.Max(0, entryLength);
        return length - length / passes;
    }

    // T-F189: thin wrapper around ExtractWithSmartFolderingCoreAsync — owns the raw FileStream
    // used to positionally pair archive.Entries with RawZipEntryLocator.LocateAll's output, and
    // guarantees it's disposed even if the core method throws.
    private static async Task<(string ActualDest, bool AnyExtracted)> ExtractWithSmartFolderingAsync(
        string archivePath,
        string destDir,
        bool alreadyIsolated,
        string unisolatedDestDir,
        IReadOnlyList<string>? selectedEntryPaths,
        ZipExtractionContext context,
        CancellationToken cancellationToken)
    {
        using var catalog = ZipCatalog.Open(archivePath, context.NameCodePages);

        // T-F189: only paid for an archive that actually has a resolved password (i.e. contains
        // at least one encrypted entry) — a plain archive incurs zero extra parsing here. T-F529:
        // each entry's raw facts come with it, read by its batch.
        ZipLocate locate = context.Password is not null ? ZipLocate.Required : ZipLocate.None;
        Stream? rawArchiveStream = context.Password is not null ? File.OpenRead(archivePath) : null;

        try
        {
            return await ExtractWithSmartFolderingCoreAsync(
                catalog, locate, archivePath, destDir, alreadyIsolated, unisolatedDestDir, selectedEntryPaths,
                context, rawArchiveStream, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (rawArchiveStream is not null)
                await rawArchiveStream.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Already split via ZipExtractionContext/ExtractionPlan/TryExtractSingleEntryAsync (T-F147); // NOSONAR: prose, not commented-out code (S125 false positive)
    // the residual complexity below is the smart-foldering decision + whole-archive compression-
    // bomb gate, both order-sensitive and security-relevant (T-F94/T-F105 history) — further
    // splitting risks separating checks whose safety currently reads directly off this one method
    // body. Kept paired 1:1 with TarSandboxedService.ExtractSingleArchiveAsync (T-F118).
    private static async Task<(string ActualDest, bool AnyExtracted)> ExtractWithSmartFolderingCoreAsync( // NOSONAR: S3776 — see comment above
        ZipCatalog catalog,
        ZipLocate locate,
        string archivePath,
        string destDir,
        bool alreadyIsolated,
        string unisolatedDestDir,
        IReadOnlyList<string>? selectedEntryPaths,
        ZipExtractionContext context,
        Stream? rawArchiveStream,
        CancellationToken cancellationToken)
    {
        List<SkippedFile> skippedFiles = context.SkippedFiles;
        Func<CompressionBombWarning, Task<bool>>? confirmCompressionBombExtraction = context.ConfirmCompressionBombExtraction;

        // T-F05: restrict to just the selected entries (plus anything nested under a selected
        // folder path) before any of the smart-foldering logic below runs. O(entries × selected)
        // is fine here — selections are UI-driven (a user checking boxes), realistically dozens of
        // rows, not thousands, even against a 65,000-entry archive. The compression-bomb check
        // below deliberately still evaluates every file entry (the whole archive), not this subset —
        // see DECISIONS.md's T-F05 entry for why (conservative: may over-warn, never under-warns).
        // T-F410: each entry on its own, a folder does not bring its content.
        // T-F197: folder entries ("name/") are extracted too — an empty folder has nothing else
        // that would bring it back.
        bool isSelectedSubset = selectedEntryPaths is { Count: > 0 } || context.EntryFilter is not null;
        HashSet<string>? selectedSet = selectedEntryPaths is { Count: > 0 } ? new(selectedEntryPaths, StringComparer.Ordinal) : null;
        bool Passes(string name) =>
            (selectedSet is null
                || selectedSet.Contains(name)
                || selectedSet.Any(s => name.StartsWith(s + "/", StringComparison.Ordinal)))
            && (context.EntryFilter is not { } entryFilter || entryFilter(name, name.EndsWith('/')));

        // T-F529: the first walk gathers what the decisions below need of the whole archive - and,
        // walking it all, makes every check .NET's reader made before any entry is written. It asks
        // the selection and the filter once per entry and keeps the answer (a bit an entry), so the
        // second walk, which writes, asks nothing again.
        var passing = new System.Collections.BitArray(checked((int)catalog.DeclaredEntries));
        ArchiveShape shape = MeasureArchive(catalog, locate, Passes, passing, context.DuplicateRootName, cancellationToken);

        // T-F410: none passes: 7-Zip's "No files to process", which creates no folder either.
        if (context.EntryFilter is not null && shape.Passing == 0)
            return (destDir, false);

        if (shape.Passing == 0)
        {
            Directory.CreateDirectory(destDir);
            return (destDir, true);
        }

        // A selected subset has no single meaningful "root" to collapse — it may span multiple
        // top-level folders/files depending on what the user checked. Skip the whole-archive
        // smart-foldering decision entirely and always extract straight into destDir.
        // T-F197: folder entries count as roots too ("a.txt" + "empty/" is two roots).
        bool isSingleRootFolder = !isSelectedSubset && shape.AllUnderOneRoot;

        bool isSingleRootFile = !isSelectedSubset
            && shape.Passing == 1 && !shape.FirstPassing!.Contains('/');

        // T-F157: the actualDest/StripRootPrefix decision (T-F154's single-file unwrap, T-F156's
        // multi-root-in-SingleFolder-mode fix, and the pre-existing isSingleRootFolder strip) now
        // lives in ExtractionDestinationPlanner, shared with TarSandboxedService.
        // ExtractSingleArchiveAsync instead of hand-kept-in-sync per T-F118's own comment — see
        // DECISIONS.md's T-F157 entry.
        // T-F411: -spe's root is decided over every entry, so a selection or filter drops it too.
        bool namedRootDropped = context.DuplicateRootName is not null && shape.AllUnderNamedRoot;
        RootShape rootShape = namedRootDropped
            ? RootShape.SingleFolder
            : ExtractionDestinationPlanner.Classify(isSelectedSubset, isSingleRootFolder, isSingleRootFile);
        bool rootDuplicatesArchiveName = namedRootDropped || (context.EliminateDuplicateRootFolder && isSingleRootFolder
            && ExtractionDestinationPlanner.RootDuplicatesArchiveName(
                shape.FirstPassing![..shape.FirstPassing!.IndexOf('/')], archivePath));
        (string? actualDest, bool stripRootPrefix) = ExtractionDestinationPlanner.Resolve(
            alreadyIsolated, rootShape, destDir, unisolatedDestDir, rootDuplicatesArchiveName);

        // T-F94: whole-archive compression-ratio check, run BEFORE tempDest is created so a
        // declined/blocked bomb leaves nothing to clean up. Deliberately whole-archive rather
        // than the old per-entry model (see DECISIONS.md's T-F94 entry) — matches
        // TarProcessService's model and allows exactly one confirmation per archive. T-F05: every
        // file entry (not the filtered subset) even when extracting only a selection — see
        // DECISIONS.md's T-F05 entry for why this stays conservative rather than narrowed.
        long declaredUncompressedSize = shape.DeclaredFileBytes;
        long compressedFileSize = new FileInfo(archivePath).Length;
        CompressionBombOutcome bombOutcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            archivePath, declaredUncompressedSize, compressedFileSize,
            ArchiveEntrySecurity.GetAvailableFreeSpace(destDir),
            confirmCompressionBombExtraction).ConfigureAwait(false);

        if (bombOutcome == CompressionBombOutcome.InsufficientDiskSpace)
        {
            skippedFiles.Add(CoreMessages.Skip(archivePath, MessageCode.InsufficientDiskSpace,
                declaredUncompressedSize.ToString("N0", CultureInfo.CurrentCulture),
                ArchiveEntrySecurity.GetAvailableFreeSpace(destDir).ToString("N0", CultureInfo.CurrentCulture)));
            return (destDir, false);
        }

        if (bombOutcome == CompressionBombOutcome.UserDeclined)
        {
            long ratio = compressedFileSize > 0 ? declaredUncompressedSize / compressedFileSize : 0;
            skippedFiles.Add(CoreMessages.Skip(archivePath, MessageCode.ZipBombDeclined,
                ratio.ToString(CultureInfo.CurrentCulture), declaredUncompressedSize.ToString("N0", CultureInfo.CurrentCulture)));
            return (destDir, false);
        }

        // T-F227: a fresh, uniquely named staging folder owned by this run — never a fixed name
        // that could be a user's folder. Rooted in the caller's destination folder: it always
        // exists and shares the volume with actualDest, so the commit is a rename.
        using var staging = ExtractionStaging.Create(unisolatedDestDir);
        string tempDest = staging.Path;
        string fullTempDest = staging.FullPathWithSeparator;

        long totalUncompressedBytes = declaredUncompressedSize;
        long bytesRead = 0;
        int extractedCount = 0;

        // T-F30: ZIP format allows two entries with the identical name, and
        // System.IO.Compression does not reject them on read. The existing conflict check
        // below only looks at whether finalFilePath already exists in the FINAL destination —
        // it never sees an earlier duplicate entry from THIS SAME run, since nothing is
        // committed to the final destination until after the whole loop finishes. Tracking
        // claimed paths in memory closes that gap; without it, a duplicate entry would
        // silently overwrite the first one's file in tempDest. T-F420: that bookkeeping is shared
        // with the tar engine (ExtractionNameRegistry).
        ExtractionNameRegistry names = context.Names ?? new ExtractionNameRegistry();

        var plan = new ExtractionPlan(staging, tempDest, fullTempDest, actualDest, stripRootPrefix, totalUncompressedBytes, names,
            rawArchiveStream)
        {
            Motw = ArchiveEntrySecurity.ReadMotw(archivePath, context.MotwMode),
        };

        // T-F216: what this archive's loop adds, to tell "the user skipped everything" apart.
        int userSkipsBefore = context.ConflictResolver.UserSkipCount;
        int skippedBefore = skippedFiles.Count, errorsBefore = context.Errors.Count;
        var headers = new HeaderMismatches();

        // T-F161: `staging` is disposed on ANY exit, including a failure or cancellation partway
        // through — a leftover staging folder never stays on a real destination.
        foreach (NamedZipEntry entry in catalog.Entries(collisions: true, locate))
        {
            // T-F260: throw — a `break` here committed the entries extracted so far as if the
            // archive were finished.
            cancellationToken.ThrowIfCancellationRequested();
            headers.Note(entry);
            if (!passing[entry.Index])
                continue;

            (bool extracted, long bytesConsumed) = await TryExtractSingleEntryAsync(
                entry, archivePath, bytesRead, plan, context, cancellationToken)
                .ConfigureAwait(false);

            if (extracted)
                extractedCount++;
            bytesRead += bytesConsumed;
        }
        PlaceKeptFiles(plan, context, archivePath);

        foreach (string relativePath in staging.CommitInto(actualDest, committed: context.OnItemExtracted))
        {
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.DestinationFileLocked, relativePath)));
        }
        foreach (string relativePath in staging.LeftOutThroughLink)
            skippedFiles.Add(CoreMessages.Skip(relativePath, CoreMessages.Text(MessageCode.EntryThroughReparsePoint)));
        foreach (string relativePath in staging.LeftOutUnreadable)
            skippedFiles.Add(CoreMessages.Skip(relativePath, CoreMessages.Text(MessageCode.AccessDenied, relativePath)));
        foreach (string relativePath in staging.BlockedByFolder)
            context.Errors.Add(CoreMessages.Error(archivePath, MessageCode.DestinationIsAFolder, relativePath));
        foreach (string relativePath in staging.PermissionsNotApplied)
            context.Errors.Add(CoreMessages.Error(archivePath, MessageCode.AccessDenied, relativePath));

        // T-F87: every entry was individually skipped (conflict/ADS/reserved name/reparse point/
        // zip bomb) — nothing was actually extracted, so the caller must not count this archive
        // as CreatedFiles (that list gates whether DeleteAfterOperation may delete the source).
        // T-F216: no warning when every skip was the user's own conflict answer.
        bool onlyUserSkips = context.ConflictResolver.UserSkipCount > userSkipsBefore
            && skippedFiles.Count == skippedBefore && context.Errors.Count == errorsBefore;
        if (extractedCount == 0 && onlyUserSkips)
            return (actualDest, false);
        if (extractedCount == 0)
        {
            skippedFiles.Add(CoreMessages.Skip(archivePath, CoreMessages.Text(MessageCode.AllEntriesSkipped)));
            return (actualDest, false);
        }

        // T-F280: the entries were read by the central directory. When the local headers say
        // something else, another program may extract other names or data from this archive; the
        // user is told, and the extraction stands. Nothing extracted: the errors speak.
        if (headers.Summary is { } mismatch)
            context.Warnings?.Add(CoreMessages.Warning(archivePath, mismatch));
        return (actualDest, true);
    }

    // T-F529: what ExtractWithSmartFolderingCoreAsync decides from the whole archive, gathered in
    // one walk instead of from a list of every entry. Passing: the entries the selection and filter
    // let through; FirstPassing: the first of them; AllUnderOneRoot: every passing entry has a '/'
    // and all share one first segment (OrdinalIgnoreCase); AllUnderNamedRoot: T-F411's -spe root
    // holds every entry, not only the passing ones; DeclaredFileBytes: T-F94's sum over every file.
    internal sealed record ArchiveShape(
        int Passing, string? FirstPassing, bool AllUnderOneRoot, bool AllUnderNamedRoot, long DeclaredFileBytes);

    internal static ArchiveShape MeasureArchive(
        ZipCatalog catalog, ZipLocate locate, Func<string, bool> passes, System.Collections.BitArray passing, string? namedRoot,
        CancellationToken cancellationToken)
    {
        int passingCount = 0;
        string? firstPassing = null, firstRoot = null;
        bool allUnderOneRoot = true, allUnderNamedRoot = namedRoot is not null, anyEntry = false;
        long declaredFileBytes = 0;
        foreach (NamedZipEntry entry in catalog.Entries(locate: locate, compareHeaders: false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = entry.FullName;
            anyEntry = true;
            declaredFileBytes = AddDeclaredFileBytes(declaredFileBytes, entry);
            if (namedRoot is not null && !ExtractionDestinationPlanner.IsUnderRoot(name, namedRoot))
                allUnderNamedRoot = false;
            if (!passes(name))
                continue;
            passing[entry.Index] = true;
            passingCount++;
            firstPassing ??= name;
            int slash = name.IndexOf('/');
            if (slash < 0)
                allUnderOneRoot = false;
            else if (firstRoot is null)
                firstRoot = name[..slash];
            else if (!string.Equals(firstRoot, name[..slash], StringComparison.OrdinalIgnoreCase))
                allUnderOneRoot = false;
        }
        return new ArchiveShape(passingCount, firstPassing, allUnderOneRoot, allUnderNamedRoot && anyEntry, declaredFileBytes);
    }

    // Saturates: a crafted Zip64 size must make the bomb gate refuse, not wrap the sum.
    private static long AddDeclaredFileBytes(long sum, NamedZipEntry entry)
    {
        long length = entry.Entry.Length;
        if (entry.FullName.EndsWith('/') || length <= 0)
            return sum;
        return length > long.MaxValue - sum ? long.MaxValue : sum + length;
    }

    // The plumbing every entry of an ExtractWithSmartFolderingAsync call shares, cut from that
    // method's own parameter list to fix S107 — mirrors TarSandboxedService's identically-shaped
    // context for ExtractSingleArchiveAsync (T-F118: the two methods are deliberately kept
    // algorithmically identical).
    internal sealed record ZipExtractionContext(
        ConflictResolver ConflictResolver,
        List<SkippedFile> SkippedFiles,
        Func<CompressionBombWarning, Task<bool>>? ConfirmCompressionBombExtraction,
        MotwMode MotwMode,
        IProgress<ProgressReport>? Progress,
        // T-F170: a per-item failure to commit a file into actualDest (destination locked by
        // another process) — distinct from SkippedFiles (a deliberate, non-lossy decision like
        // Skip/ADS/reparse-point) since data the user asked for genuinely failed to arrive.
        List<ArchiveError> Errors,
        // T-F260: entries skipped because they already exist at the destination (see ExtractAsync).
        List<(string Path, bool ByUser, bool InRun)> ConflictSkippedEntries,
        // T-F234: see ZipArchiveService.NameCodePages.
        ZipNameCodePages NameCodePages,
        // T-F189: non-null only when this archive contains at least one encrypted entry and a
        // password was already resolved once, upfront, in TryRejectUnsupportedOrEncryptedZipAsync.
        ResolvedZipPassword? Password = null,
        // T-F205: ExtractOptions.EliminateDuplicateRootFolder.
        bool EliminateDuplicateRootFolder = false,
        // T-F280: null where the caller has nowhere to show a warning.
        List<ArchiveWarning>? Warnings = null,
        // T-F408: ExtractOptions.OnItemExtracted.
        Action<string>? OnItemExtracted = null,
        // T-F410: ExtractOptions.EntryFilter.
        Func<string, bool, bool>? EntryFilter = null,
        // T-F411: ExtractOptions.DuplicateRootName.
        string? DuplicateRootName = null,
        // T-F420: the operation's paths (see ExtractAsync); null for one archive on its own.
        ExtractionNameRegistry? Names = null)
    {
        // T-F496: ExtractOptions.KeepDamagedFiles, unless a policy forbids it.
        public bool KeepDamaged { get; init; }

        /// <summary>T-F578: <see cref="ExtractOptions.Pause"/>.</summary>
        public PauseGate? Pause { get; init; }
    }

    // The per-call setup ExtractWithSmartFolderingAsync computes once and every entry of its loop
    // reads unchanged — cut into its own type alongside ZipExtractionContext so
    // TryExtractSingleEntryAsync's own parameter count stays under S107's threshold.
    private sealed record ExtractionPlan(
        ExtractionStaging Staging,
        string TempDest,
        string FullTempDest,
        string ActualDest,
        bool StripRootPrefix,
        long TotalUncompressedBytes,
        ExtractionNameRegistry Names,
        // T-F189: null unless context.Password is set — see ExtractWithSmartFolderingAsync.
        Stream? RawArchiveStream = null)
    {
        // T-F358: the archive's Zone.Identifier, read once; null when there is none to write.
        public byte[]? Motw { get; init; }

        // T-F570: this archive's damaged entries held for PlaceKeptFiles.
        public List<KeptDamaged> Kept { get; } = [];
    }

    // One entry of ExtractWithSmartFolderingAsync's loop — every one of the 6 skip-gates below is
    // already commented with its own T-Fxx tag and is self-contained. Returns whether the entry
    // was actually written, and how many bytes to advance the caller's running bytesRead by
    // (always entry.Length, on every path, matching the original inline loop's per-branch
    // `bytesRead += entry.Length`) — kept as an explicit return rather than a ref/out parameter so
    // the caller's accumulation stays visibly in its own hands.
    private static async Task<(bool Extracted, long BytesConsumed)> TryExtractSingleEntryAsync(
        NamedZipEntry named, string archivePath, long bytesReadSoFar, ExtractionPlan plan,
        ZipExtractionContext context, CancellationToken cancellationToken)
    {
        // T-F234: two different raw names that decode to one name would overwrite each other.
        if (named.CollidesAfterDecoding)
        {
            context.Errors.Add(CoreMessages.Error(archivePath, CollisionMessage(named.FullName)));
            return (false, named.Entry.Length);
        }

        // T-F571: nothing of it is decoded, so nothing of it is kept either.
        if (named.HeadersDisagree)
        {
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryHeadersDisagree, named.FullName)));
            return (false, named.Entry.Length);
        }

        // T-F228: before the name checks — "C:/x" must read as unsafe, not as an ADS name.
        if (ArchiveEntrySecurity.HasUnsafePath(named.FullName))
        {
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.UnsafeEntryPath, named.FullName)));
            return (false, named.Entry.Length);
        }

        bool isFolder = named.FullName.EndsWith('/');

        // The stripped root folder itself: actualDest stands in for it (and takes its time, T-F298).
        if (RelativePathOf(named.FullName, isFolder, plan.StripRootPrefix) is not { } relativePath)
        {
            if (isFolder)
                plan.Staging.RecordFolderTime(string.Empty, named.ModifiedUtc);
            return (isFolder && !Directory.Exists(plan.ActualDest), named.Entry.Length);
        }

        // T-F38/T-F39: Reject ADS-marked, reserved-name, or control-character entry names
        // (a folder entry's trailing '/' would hide its last segment from the reserved-name check)
        CoreText? nameRejectionReason = GetEntryNameRejectionReason(named.FullName.TrimEnd('/'));
        if (nameRejectionReason != null)
        {
            context.SkippedFiles.Add(CoreMessages.Skip(named.FullName, nameRejectionReason));
            return (false, named.Entry.Length);
        }

        try
        {
            if (isFolder)
                return (TryCreateFolderEntry(named, relativePath, plan, context), named.Entry.Length);
            return await WriteEntryAsync(named, relativePath, archivePath, bytesReadSoFar, plan, context, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException
                                   || (ex is IOException io && !CoreMessages.IsDiskFull(io)))
        {
            // T-F230: an entry Windows cannot write (a name legal elsewhere, e.g. "What?.txt", or a
            // locked/denied path) fails only itself — as does corrupt content (T-F246: CRC-32,
            // T-F231: longer than declared). The message names the destination, never the
            // internal staging folder.
            CoreText detail = CoreMessages.Detail(ex, text => text.Replace(
                Path.TrimEndingDirectorySeparator(plan.FullTempDest),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.ActualDest)),
                StringComparison.OrdinalIgnoreCase));
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.CannotExtractEntry, named.FullName, detail), ex));
            return (false, named.Entry.Length);
        }
    }

    // T-F420: the entry's path as Pakko writes it (EntryDiskName) - a refused character as '_',
    // trailing dots and spaces dropped; a folder keeps its trailing separator. With the root strip,
    // the part below the root; null for the root folder itself.
    private static string? RelativePathOf(string fullName, bool isFolder, bool stripRoot)
    {
        string written = EntryDiskName.AsPakkoWrites(fullName).Replace('/', Path.DirectorySeparatorChar);
        string relativePath = written.Length > 0 && isFolder ? written + Path.DirectorySeparatorChar : written;
        if (!stripRoot)
            return relativePath;
        string below = relativePath[(relativePath.IndexOf(Path.DirectorySeparatorChar) + 1)..];
        return below.Length > 0 ? below : null;
    }

    // T-F197: a folder entry gets the same containment and reparse-point checks as a file entry,
    // then is created in staging; the commit carries it across even when it stays empty. Counts
    // as extracted only when the folder is new at the destination — otherwise re-extracting with
    // Skip would no longer report "nothing extracted" (T-F87).
    private static bool TryCreateFolderEntry(
        NamedZipEntry named, string relativePath, ExtractionPlan plan, ZipExtractionContext context)
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(plan.TempDest, relativePath)));

        if (!folder.StartsWith(plan.FullTempDest, StringComparison.OrdinalIgnoreCase))
            throw CoreMessages.InvalidData(CoreMessages.Text(MessageCode.UnsafeEntryPath, named.FullName));

        if (ArchiveEntrySecurity.PathContainsReparsePoint(folder, plan.FullTempDest))
        {
            context.SkippedFiles.Add(CoreMessages.Skip(named.FullName, CoreMessages.Text(MessageCode.EntryThroughReparsePoint)));
            return false;
        }

        Directory.CreateDirectory(folder);
        plan.Names.ClaimFolder(Path.GetFullPath(Path.Combine(plan.ActualDest, relativePath)), plan.ActualDest);
        plan.Staging.RecordFolderTime(relativePath, named.ModifiedUtc);
        return !Directory.Exists(Path.Combine(plan.ActualDest, relativePath));
    }

    // The write half of one entry: staging path, reparse-point check, conflict resolution, copy.
    // Every I/O failure in here is per entry (see the caller's catch).
    private static async Task<(bool Extracted, long BytesConsumed)> WriteEntryAsync(
        NamedZipEntry named, string relativePath, string archivePath, long bytesReadSoFar, ExtractionPlan plan,
        ZipExtractionContext context, CancellationToken cancellationToken)
    {
        string fullTempDest = plan.FullTempDest;
        string actualDest = plan.ActualDest;
        ExtractionNameRegistry names = plan.Names;

        string destFilePath = Path.GetFullPath(Path.Combine(plan.TempDest, relativePath));

        if (!destFilePath.StartsWith(fullTempDest, StringComparison.OrdinalIgnoreCase))
            throw CoreMessages.InvalidData(CoreMessages.Text(MessageCode.UnsafeEntryPath, named.FullName));

        Directory.CreateDirectory(Path.GetDirectoryName(destFilePath)!);

        // T-F37: Reject entries whose path traverses a reparse point (symlink/junction)
        if (ArchiveEntrySecurity.PathContainsReparsePoint(destFilePath, fullTempDest))
        {
            context.SkippedFiles.Add(CoreMessages.Skip(named.FullName, CoreMessages.Text(MessageCode.EntryThroughReparsePoint)));
            return (false, named.Entry.Length);
        }

        // T-F94: per-entry compression-ratio check removed — superseded by the whole-archive
        // check before tempDest was created.

        // Conflict check against the final destination, not the temp dir — plus T-F30: against
        // every finalFilePath already claimed earlier in this same run, which catches a
        // duplicate entry name inside this archive that File.Exists alone can't see (see
        // claimedFinalPaths' own comment at its declaration).
        // T-F228: from the path as it actually resolved inside staging, so the conflict check
        // and the commit always talk about the same file.
        string finalFilePath = Path.GetFullPath(Path.Combine(actualDest, Path.GetRelativePath(fullTempDest, destFilePath)));
        // T-F419: a name Windows writes as another - a part's trailing dot or space dropped, or
        // an 8.3 alias ("LONGFI~1.TXT") that resolves to an earlier entry's long name.
        bool aliasOfAnother = !string.Equals(Path.GetFileName(relativePath), Path.GetFileName(finalFilePath), StringComparison.OrdinalIgnoreCase);
        bool trimmedByWindows = EntryDiskName.Renames(named.FullName) || aliasOfAnother;
        string entryFinalPath = finalFilePath;
        // T-F419: "a.txt." and "a.txt" are two entries Windows writes under one name; neither may
        // overwrite the other, -y or not (7-Zip keeps both, as "a.txt_"). T-F420 review: nor a file
        // already on disk, which a trimmed name or an 8.3 alias does not name.
        Placement placement = await names.PlaceAsync(
            new PlaceRequest(finalFilePath, trimmedByWindows, EntryDiskName.Trims(named.FullName) || aliasOfAnother,
                () => (named.Entry.Length, new DateTimeOffset(named.ModifiedUtc).ToLocalTime())),
            context.ConflictResolver, plan.Staging).ConfigureAwait(false);
        if (placement.Path is null)
        {
            // T-F216: the user's own Skip answer is not reported back; only an automatic one (T-F313).
            context.ConflictSkippedEntries.Add((relativePath, placement.SkippedByUser, placement.SkippedInRun));
            return (false, named.Entry.Length);
        }
        if (!placement.Path.Equals(finalFilePath, StringComparison.Ordinal))
        {
            destFilePath = Path.Combine(Path.GetDirectoryName(destFilePath)!, Path.GetFileName(placement.Path));
            finalFilePath = placement.Path;
        }
        names.ClaimParents(finalFilePath, actualDest);

        // T-F189: entry names are never encrypted by the ZIP format itself, so every check above
        // (ADS/reserved-name, traversal, reparse-point, conflict) already ran unmodified before
        // this point — decryption plugs in only here, exactly where entry.Open() used to be
        // called directly. See the ZIP Password Support design's "no second extraction path"
        // invariant in docs/TASKS.md's T-F189 entry.
        (bool opened, Stream? entryStream, CoreText? decryptError) = OpenEntryContentStream(named, plan, bytesReadSoFar, context, cancellationToken);
        if (!opened)
        {
            context.Errors.Add(CoreMessages.Error(archivePath, decryptError!));
            return (false, named.Entry.Length);
        }

        InvalidDataException? damage = await CopyEntryToDestinationAsync(named, entryStream!, destFilePath, plan,
            bytesReadSoFar, context, cancellationToken).ConfigureAwait(false);
        KeepIfDamaged(damage, named, relativePath, destFilePath, entryFinalPath, plan);

        return (true, named.Entry.Length);
    }

    // T-F496: what a damaged entry decoded is held out of staging (T-F570) until every entry of the
    // archive is placed; it then becomes "name.damaged" after the entry's own name, not the one a
    // conflict gave it (PlaceKeptFiles). The good name stays unwritten, so a file -aot was to rename
    // away stays: the commit renames one only for a staged file of its name.
    private static void KeepIfDamaged(InvalidDataException? damage, NamedZipEntry named, string relativePath,
        string destFilePath, string finalFilePath, ExtractionPlan plan)
    {
        if (damage is null)
            return;
        string held;
        try
        {
            held = plan.Staging.HoldAside(destFilePath);
        }
        catch
        {
            TryDeleteBestEffort(destFilePath);
            throw;
        }
        plan.Kept.Add(new KeptDamaged(held, Path.GetDirectoryName(destFilePath)!, finalFilePath,
            Path.GetDirectoryName(relativePath)!, named.FullName, CoreMessages.Detail(damage)));
    }

    // T-F570: one damaged entry's held bytes and where its kept file goes. Only what the message
    // needs is kept, never the exception: the list grows with the damaged entries of one archive.
    private sealed record KeptDamaged(string HeldPath, string StagedFolder, string FinalPath, string RelativeFolder,
        string EntryName, CoreText Detail);

    // T-F570: after the archive's last entry, before the commit and before its outcome is counted, so
    // a later file or folder of the kept name always keeps its own name and the archive stays Partial.
    private static void PlaceKeptFiles(ExtractionPlan plan, ZipExtractionContext context, string archivePath)
    {
        foreach (KeptDamaged kept in plan.Kept)
        {
            string keptName = plan.Names.PlaceKept(kept.FinalPath, candidate =>
                File.Exists(Path.Combine(kept.StagedFolder, candidate)) || Directory.Exists(Path.Combine(kept.StagedFolder, candidate)));
            try
            {
                Directory.CreateDirectory(kept.StagedFolder);
                File.Move(kept.HeldPath, Path.Combine(kept.StagedFolder, keptName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Errors.Add(CoreMessages.Error(archivePath,
                    CoreMessages.Text(MessageCode.CannotExtractEntry, kept.EntryName, CoreMessages.Detail(ex)), ex));
                continue;
            }
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.EntryKeptDamaged,
                kept.EntryName, Path.Combine(kept.RelativeFolder, keptName), kept.Detail)));
        }
        plan.Kept.Clear();
    }

    // T-F189: the encrypted-ZIP plug-in point — everything else about extraction (destination
    // planning, conflict resolution, security checks, temp-dir/atomic-commit) stays exactly as it
    // was, unaware this entry was ever encrypted. Returns entry.Open() itself unchanged for the
    // overwhelming majority of entries (NamedZipEntry.Located is null whenever no password was
    // resolved for the archive).
    private static (bool Success, Stream? Stream, CoreText? Error) OpenEntryContentStream(
        NamedZipEntry named, ExtractionPlan plan, long bytesReadSoFar, ZipExtractionContext context, CancellationToken cancellationToken)
    {
        if (named.Encrypted is { } located)
        {
            // Located is only read after a password resolved (ExtractWithSmartFolderingAsync).
            ResolvedZipPassword password = context.Password
                ?? throw new InvalidOperationException("An entry was located without a resolved password.");
            (EncryptedZipReadResult result, Stream? stream) = EncryptedZipEntryReader.TryOpen(
                plan.RawArchiveStream!, located, password.Text, password.Encoding,
                FirstPassOnExtraction(named, plan, bytesReadSoFar, context, cancellationToken));
            return result switch
            {
                EncryptedZipReadResult.Success => (true, stream, null),
                EncryptedZipReadResult.WrongPassword =>
                    (false, null, CoreMessages.Text(MessageCode.EntryWrongPassword, named.FullName)),
                EncryptedZipReadResult.UnsupportedCompressionMethod =>
                    (false, null, CoreMessages.Text(MessageCode.EntryUnsupportedEncryptedMethod, named.FullName)),
                _ => (false, null, CoreMessages.Text(MessageCode.EntryAuthenticationFailed, named.FullName)),
            };
        }

        // T-F246: a corrupted entry must never be written and reported as success; since .NET 11 the
        // runtime detects CRC-32 and size errors and VerifyingReadStream names them (T-F492).
        return (true, VerifyingReadStream.OpenEntry(named.Entry), null);
    }

    private static PassProgress FirstPassOnExtraction(
        NamedZipEntry named, ExtractionPlan plan, long bytesReadSoFar, ZipExtractionContext context, CancellationToken cancellationToken)
    {
        ProgressStream? reported = context.Progress is { } progress && plan.TotalUncompressedBytes > 0
            ? new ProgressStream(Stream.Null, plan.TotalUncompressedBytes, bytesReadSoFar, progress, Path.GetFileName(named.FullName))
            : null;
        return CountFirstPass(named.Entry.Length, PassesOver(named.Encrypted), bytes =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            context.Pause?.Wait(cancellationToken);
            reported?.Report(bytes);
        });
    }

    private static CoreText CollisionMessage(string entryName) => CoreMessages.Text(MessageCode.EntryNameCollision, entryName);

    private static CoreText? GetEntryNameRejectionReason(string entryFullName)
    {
        if (ArchiveEntrySecurity.HasAlternateDataStreamMarker(entryFullName))
            return CoreMessages.Text(MessageCode.EntryAlternateDataStream);
        if (ArchiveEntrySecurity.HasReservedName(entryFullName))
            return CoreMessages.Text(MessageCode.EntryReservedName);
        if (ArchiveEntrySecurity.HasControlCharacters(entryFullName))
            return CoreMessages.Text(MessageCode.EntryControlCharacters);
        return null;
    }

    // T-F189: entryStream is already open — either entry.Open() (the overwhelming majority) or a
    // decrypting stream from OpenEntryContentStream — so ProgressStream/CopyToAsync wrap it
    // identically either way. This is what gives an encrypted entry real byte-accurate T-F16
    // progress with no special-casing (see docs/DECISIONS.md's T-F189 streaming design point).
    // T-F496: null when the entry was written whole; with keepFrom, the damage its kept bytes carry.
    private static async Task<InvalidDataException?> CopyEntryToDestinationAsync(
        NamedZipEntry named, Stream entryStream, string destFilePath, ExtractionPlan plan,
        long bytesReadSoFar, ZipExtractionContext context, CancellationToken cancellationToken)
    {
        try
        {
            return await CopyEntryStreamAsync(named, entryStream, destFilePath, plan, bytesReadSoFar, context, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // T-F230: a half-written file must never be committed.
            TryDeleteBestEffort(destFilePath);
            throw;
        }
    }

    private static async Task<InvalidDataException?> CopyEntryStreamAsync(
        NamedZipEntry named, Stream entryStream, string destFilePath, ExtractionPlan plan,
        long bytesReadSoFar, ZipExtractionContext context, CancellationToken cancellationToken)
    {
        // T-F496: only a plain entry's damage can keep a file: an encrypted one's cannot be told
        // from a wrong password that passed the check value.
        bool plain = named.IsPlain;
        VerifyingReadStream? keepFrom = context.KeepDamaged && plain ? entryStream as VerifyingReadStream : null;
        long totalUncompressedBytes = plan.TotalUncompressedBytes;
        if (context.Progress != null && totalUncompressedBytes > 0)
        {
            int passes = PassesOver(named.Encrypted);
            await using var ps = new ProgressStream(entryStream, totalUncompressedBytes, bytesReadSoFar + FirstPassShare(named.Entry.Length, passes),
                context.Progress, Path.GetFileName(named.FullName), passes);
            using var fileStream = new FileStream(
                destFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 0, // T-F505: CopyToAsync writes in its own 80 KiB chunks; a FileStream buffer was 80 KiB more per file
                useAsync: false); // T-F505: MarkAndSetTime's Flush is synchronous; on an async handle it waits per write
            InvalidDataException? damage = await CopyKeepingDamageAsync(ps, fileStream, keepFrom, context.Pause, cancellationToken).ConfigureAwait(false);
            MarkAndSetTime(fileStream, destFilePath, named.ModifiedUtc, plan.Motw, context.MotwMode);
            return damage;
        }
        else
        {
            using (entryStream)
            {
                using var fileStream = new FileStream(
                    destFilePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 0,
                    useAsync: false);
                InvalidDataException? damage = await CopyKeepingDamageAsync(entryStream, fileStream, keepFrom, context.Pause, cancellationToken).ConfigureAwait(false);
                MarkAndSetTime(fileStream, destFilePath, named.ModifiedUtc, plan.Motw, context.MotwMode);
                return damage;
            }
        }
    }

    // T-F496: only damage to the entry's content keeps what was written (a cancel, a full disk or a
    // denied write still fail it), and only when something was decoded.
    private static async Task<InvalidDataException?> CopyKeepingDamageAsync(
        Stream source, FileStream file, VerifyingReadStream? keepFrom, PauseGate? pause, CancellationToken cancellationToken)
    {
        try
        {
            await PausableCopy.CopyAsync(source, file, CopyBufferSize, pause, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (InvalidDataException ex) when (keepFrom is not null && CoreMessages.IsContentDamage(ex)
                                              && (file.Position > 0 || keepFrom.DamagedTail.Length > 0))
        {
            await file.WriteAsync(keepFrom.DamagedTail, CancellationToken.None).ConfigureAwait(false);
            return ex;
        }
    }

    // T-F45, T-F298: the archive's mark, then the entry's own time, as 7-Zip restores it - the
    // mark changes the time, so the time goes last; the commit's moves keep both. T-F358: both
    // before the file's one close. Each file used to be opened three times (content, mark, time),
    // and under an antivirus filter the opens and closes are most of a small file's cost.
    private static void MarkAndSetTime(FileStream fileStream, string destFilePath, DateTime modifiedUtc, byte[]? motw, MotwMode motwMode)
    {
        // NTFS keeps a time set through a handle when that handle writes later; a file system that
        // does not (a share) would take the time of the buffered tail written at the close.
        fileStream.Flush();
        if (motw is not null)
            ArchiveEntrySecurity.TryWriteMotw(motw, destFilePath, motwMode);
        FileTimes.TrySetFile(fileStream.SafeFileHandle, modifiedUtc);
    }

    // The progress-tracking values and the pause gate AddEntryFromFileAsync's 3 call sites all pass —
    // bundled to cut S107's parameter count.
    private sealed record EntryWriteProgress(long TotalBytes, long StartOffset, IProgress<ProgressReport>? Progress, PauseGate? Pause);

    private static async Task AddEntryFromFileAsync(
        ZipArchive archive,
        string sourcePath,
        string entryName,
        CompressionLevel compressionLevel,
        EntryWriteProgress progressInfo,
        FileShare sourceShare,
        CancellationToken cancellationToken)
    {
        // T-F21: Open the source file BEFORE creating the archive entry.
        // If the file has been deleted or locked since it was discovered by
        // Directory.EnumerateFiles, the IOException propagates to the caller
        // without leaving an orphaned 0-byte entry in the archive.
        using var fileStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            sourceShare,
            bufferSize: FileStreamBufferSize,
            useAsync: false);
        // T-F592: ZipArchive has no Stored fallback, so the probe decides before the entry exists;
        // it reads by offset, before the stream's first read.
        CompressionLevel entryLevel = ZipStorePredictor.ShouldStore(fileStream.SafeFileHandle, fileStream.Length, compressionLevel)
            ? CompressionLevel.NoCompression
            : compressionLevel;
        ZipArchiveEntry entry = archive.CreateEntry(entryName, entryLevel);
        // T-F31: Pin LastWriteTime to the source file's actual timestamp so that two
        // archive runs over identical inputs produce byte-identical ZIPs.
        // Without this, ZipArchiveEntry defaults to DateTimeOffset.UtcNow (creation time),
        // which makes the archive non-deterministic.
        try { entry.LastWriteTime = File.GetLastWriteTime(sourcePath); } catch { /* best-effort */ }

        if (progressInfo.Progress != null && progressInfo.TotalBytes > 0)
        {
            Stream entryStream = entry.Open(); // NOSONAR: S6966 — on a pool thread already; synchronous I/O on purpose (docs/CONVENTIONS.md)
            await using var ps = new ProgressStream(entryStream, progressInfo.TotalBytes, progressInfo.StartOffset, progressInfo.Progress, entryName);
            await PausableCopy.CopyAsync(fileStream, ps, CopyBufferSize, progressInfo.Pause, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            using Stream entryStream = entry.Open(); // NOSONAR: S6966 — on a pool thread already; synchronous I/O on purpose (docs/CONVENTIONS.md)
            await PausableCopy.CopyAsync(fileStream, entryStream, CopyBufferSize, progressInfo.Pause, cancellationToken).ConfigureAwait(false);
        }
    }

    // T-F75's fixed rootDir/entryPrefix plus the report-sink/progress plumbing — bundled so both
    // top-level call sites of AddDirectoryToArchiveAsync don't repeat an 11-parameter list.
    private sealed record DirectoryArchiveContext(
        string RootDir,
        string EntryPrefix,
        CompressionLevel CompressionLevel,
        Action<SkippedFile> ReportSkipped,
        Action<ArchiveError> ReportError,
        long TotalBytes,
        IProgress<ProgressReport>? Progress)
    {
        /// <summary>T-F410: which entries below <see cref="RootDir"/> are kept.</summary>
        public SourceEntryNames Names { get; init; } = SourceEntryNames.OwnNames;

        /// <summary>T-F411: how each file below <see cref="RootDir"/> is opened (-ssw).</summary>
        public FileShare SourceShare { get; init; } = FileShare.Read;

        /// <summary>T-F578: <see cref="ArchiveOptions.Pause"/>.</summary>
        public PauseGate? Pause { get; init; }
    }

    // T-F21: errors list receives per-file ArchiveErrors so that a single inaccessible file
    // does not abort the rest of the directory — operation continues for all remaining files.
    // T-F75: rootDir is the original top-level directory being archived and stays FIXED — relative
    // paths (and therefore ZIP entry names) are always computed against it. See DECISIONS.md.
    // T-F236/T-F237: walks through the shared iterative DirectoryWalker (same order as the
    // parallel path's WorkItemEnumerator) — an unreadable subfolder is one error and the walk goes
    // on; depth no longer costs thread stack. Returns the updated startOffset for progress tracking.
    private static async Task<long> AddDirectoryToArchiveAsync(
        ZipArchive archive,
        string sourceDir,
        DirectoryArchiveContext context,
        long startOffset = 0,
        CancellationToken cancellationToken = default)
    {
        string fullRoot = Path.GetFullPath(sourceDir);
        // T-F531: a name Windows trims is read by its literal path and named as spelled.
        foreach (WalkEntry entry in DirectoryWalker.Walk(sourceDir, context.Names.LeaveOutBelow(sourceDir, context.Names.For(sourceDir)), spelledBelow: true))
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            if (TempOwner.IsOwnBelow(fullRoot, entry.Info.FullName))
                continue;
            switch (entry.Kind)
            {
                // T-F66: A directory with no files and no subdirectories writes no entry at all
                // otherwise — for a top-level empty folder, that leaves HasTempEntries() false and
                // the whole archive gets silently discarded, so archiving an empty folder produced
                // no output file. An explicit directory entry preserves the folder.
                case WalkEntryKind.Directory when entry.IsEmptyDirectory:
                    string emptyEntryName = EmptyDirectoryEntryName(context.RootDir, entry.Info.FullName, context.EntryPrefix);
                    if (emptyEntryName.Length == 0)
                    {
                        context.ReportSkipped(CoreMessages.Skip(context.RootDir, MessageCode.NothingToArchive, context.RootDir));
                        break;
                    }
                    if (ZipEntryWriter.NameProblem(emptyEntryName, entry.Info.FullName) is { } emptyNameProblem)
                        context.ReportError(CoreMessages.Error(entry.Info.FullName, emptyNameProblem));
                    else
                        archive.CreateEntry(emptyEntryName);
                    break;
                case WalkEntryKind.File:
                    startOffset = await AddFileFromWalkAsync(archive, (FileInfo)entry.Info, context, startOffset, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case WalkEntryKind.ReparsePoint:
                    context.ReportSkipped(ReparsePointSkipped(entry.Info));
                    break;
                case WalkEntryKind.UnreadableDirectory:
                    context.ReportError(UnreadableDirectoryError(entry.Info.FullName, entry.Error!));
                    break;
                // T-F557: a spelled walk never yields it; one that did is not dropped in silence.
                case WalkEntryKind.TrimmedName:
                    context.ReportError(TrimmedNameError(entry.Info.FullName));
                    break;
                case WalkEntryKind.DeviceName:
                    context.ReportError(DeviceNameError(entry.Info.FullName));
                    break;
                case WalkEntryKind.Directory:
                case WalkEntryKind.LeftOut:
                    break;
            }
        }

        return startOffset;
    }

    private static async Task<long> AddFileFromWalkAsync(
        ZipArchive archive, FileInfo file, DirectoryArchiveContext context, long startOffset, CancellationToken cancellationToken)
    {
        string filePath = file.FullName;
        long fileSize = 0;
        try { fileSize = file.Length; } catch { /* best-effort */ }

        string relativePath = DirectoryWalker.RelativePath(context.RootDir, filePath).Replace('\\', '/');
        string entryName = EntryNameUnder(context.EntryPrefix, relativePath);

        // T-F243 item 6: ZipArchive.CreateEntry throws on a name over 65,535 UTF-8 bytes.
        if (ZipEntryWriter.NameProblem(entryName, filePath) is { } nameProblem)
        {
            context.ReportError(CoreMessages.Error(filePath, nameProblem));
            return startOffset + fileSize;
        }

        // T-F21: Catch per-file IO failures. A file may be deleted or locked between
        // discovery and the FileStream.Open inside AddEntryFromFileAsync — both
        // FileNotFoundException and sharing-violation IOException are subclasses of IOException.
        try
        {
            await AddEntryFromFileAsync(archive, filePath, entryName, context.CompressionLevel,
                new EntryWriteProgress(context.TotalBytes, startOffset, context.Progress, context.Pause), context.SourceShare, cancellationToken);
        }
        catch (IOException ex)
        {
            context.ReportError(CoreMessages.Error(filePath, CoreMessages.Text(MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            context.ReportError(CoreMessages.Error(filePath, CoreMessages.Text(MessageCode.AccessDenied, CoreMessages.Detail(ex)), ex));
        }

        return startOffset + fileSize;
    }

    // T-F66: the directory entry written for an empty folder — shared by the sequential writer
    // above and the parallel path's WorkItemEnumerator so both name it identically.
    internal static string EmptyDirectoryEntryName(string rootDir, string directory, string entryPrefix)
    {
        string relativeDir = DirectoryWalker.RelativePath(rootDir, directory);
        // An empty drive root has no name to write: "" tells the caller to write nothing (T-F345).
        if (relativeDir == ".")
            return entryPrefix.Length == 0 ? string.Empty : entryPrefix + "/";
        return EntryNameUnder(entryPrefix, relativeDir.Replace('\\', '/')) + "/";
    }

    // T-F344: a drive root has no name, so its entries have no prefix - and no leading "/", which
    // makes a name rooted (Pakko refuses to extract one).
    internal static string EntryNameUnder(string entryPrefix, string relativePath) =>
        entryPrefix.Length == 0 ? relativePath : entryPrefix + "/" + relativePath;

    // T-F23: a reparse point met inside a source folder is reported and never followed.
    internal static SkippedFile ReparsePointSkipped(FileSystemInfo info) =>
        CoreMessages.Skip(info.FullName, info is DirectoryInfo ? MessageCode.FolderLinkNotFollowed : MessageCode.ReparsePointNotArchived);

    internal static ArchiveError TrimmedNameError(string path) => CoreMessages.Error(path, MessageCode.SourceNameTrimmed, path);

    // T-F559: as T-F558 refuses such a path given to Core, "not found": by it Windows opens no file.
    internal static ArchiveError DeviceNameError(string path) => CoreMessages.Error(path, MessageCode.SourceNotFound, path);

    // T-F584: an entry name UTF-8 cannot hold (ZipEntryWriter.NameProblem for the other writers).
    internal static ArchiveError HalfCharacterNameError(string path) => CoreMessages.Error(path, MessageCode.SourceNameNotUnicode, path);

    // T-F236: a subfolder that cannot be listed — one error; the rest of the tree is archived.
    internal static ArchiveError UnreadableDirectoryError(string directory, Exception ex) =>
        CoreMessages.Error(directory,
            CoreMessages.Text(ex is UnauthorizedAccessException ? MessageCode.AccessDenied : MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);

    // Size of one source for progress offsets; 0 when it is missing or unreadable.
    private static long ComputeSourceBytesBestEffort(string sourcePath)
    {
        if (File.Exists(sourcePath))
        {
            try { return new FileInfo(sourcePath).Length; } catch { /* best-effort */ }
            return 0;
        }
        return Directory.Exists(sourcePath) ? ComputeDirectoryBytes(sourcePath) : 0;
    }

    private static long ComputeTotalBytes(IReadOnlyList<string> paths)
    {
        long total = 0;
        foreach (string p in paths)
        {
            try
            {
                if (ArchiveEntrySecurity.IsReparsePoint(p)) continue;
                if (File.Exists(p)) total += new FileInfo(p).Length;
                else if (Directory.Exists(p)) total += ComputeDirectoryBytes(p);
            }
            catch { /* best-effort */ }
        }
        return total;
    }

    // T-F23: skips reparse points (no loops through junctions). T-F237: iterative, via the shared
    // DirectoryWalker — the recursive version overflowed the stack on a 2,000-deep folder.
    private static long ComputeDirectoryBytes(string dir) => ComputeDirectoryTotals(dir).TotalBytes;

    // T-F35: combined byte-total + file-count walk for ArchiveAsync's SingleArchive branch —
    // used for both the progress-report total and the parallel-pipeline gate decision in one
    // pass (profiling found the previous two-separate-walks approach cost ~193ms combined
    // against a 5,000-file fixture). Size and attributes come from the directory listing itself
    // (DirectoryWalker's FileInfo objects), not separate per-file stat calls.
    private static (long TotalBytes, int FileCount, long LargestFileBytes) ComputeSingleArchiveTotals(IReadOnlyList<string> paths)
    {
        long totalBytes = 0;
        int fileCount = 0;
        long largest = 0;
        foreach (string p in paths)
        {
            try
            {
                if (ArchiveEntrySecurity.IsReparsePoint(p)) continue;
                if (File.Exists(p))
                {
                    long length = new FileInfo(p).Length;
                    totalBytes += length;
                    fileCount++;
                    largest = Math.Max(largest, length);
                }
                else if (Directory.Exists(p))
                {
                    (long bytes, int count, long largestInside) = ComputeDirectoryTotals(p);
                    totalBytes += bytes;
                    fileCount += count;
                    largest = Math.Max(largest, largestInside);
                }
            }
            catch { /* best-effort */ }
        }
        return (totalBytes, fileCount, largest);
    }

    // Best-effort: an unreadable folder or file adds nothing here; the writers report it. The same
    // walk as FolderTotals.Measure, which does not track the largest file (T-F352).
    private static (long TotalBytes, int FileCount, long LargestFileBytes) ComputeDirectoryTotals(string dir)
    {
        long bytes = 0;
        int files = 0;
        long largest = 0;
        foreach (WalkEntry entry in DirectoryWalker.Walk(dir, spelledBelow: true))
        {
            if (!FolderTotals.IsCountedFile(entry.Kind))
                continue;
            try
            {
                long length = ((FileInfo)entry.Info).Length;
                bytes += length;
                files++;
                largest = Math.Max(largest, length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best-effort: a file gone since its folder was listed adds nothing
            }
        }
        return (bytes, files, largest);
    }

    // T-F35: gate the parallel pipeline behind a file-count threshold - see the constant's own
    // comment. T-F193/T-F299: a password or Fastest always takes the hand-rolled writer,
    // regardless of file count (see CompressionSettings.RequiresHandRolledWriter).
    // T-F359: asked once per folder the sources sit in - an Explorer selection can be thousands of
    // files, and each question opens the volume. A drive root has no parent and is asked itself.
    internal static bool AnyDiskHasSeekPenalty(
        Func<string, bool> hasSeekPenalty, string? destinationFolder, IEnumerable<string> sourcePaths)
    {
        IEnumerable<string> folders = sourcePaths.Select(path => Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : path);
        // T-F606: an archive sent to a stream has no destination folder.
        return (destinationFolder is null ? folders : folders.Prepend(destinationFolder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Any(hasSeekPenalty);
    }

    internal static bool UsesParallelWriter(
        Zip.ParallelSingleArchiveWriter.CompressionSettings settings, int fileCount, long totalBytes, long largestFileBytes,
        Func<bool> disksHaveNoSeekPenalty)
    {
        if (settings.RequiresHandRolledWriter || fileCount > ParallelPipelineFileCountThreshold)
            return true;

        // T-F597: a file larger than an in-memory entry is deflated in chunks on every core, read
        // once in order and written with no chunk file, so even one such file gains, on any disk;
        // at NoCompression it is stored through the same chunks (T-F598).
        if (largestFileBytes > Zip.ParallelSingleArchiveWriter.InMemoryCompressByteThreshold)
            return true;

        // Small stored files gain nothing.
        if (settings.Level == CompressionLevel.NoCompression)
            return false;

        // T-F352: only files compressed whole in memory are left, with no chunk files to make room
        // for. What the parallel writer can gain is the work beside the largest file, and only on
        // disks known to have no seek penalty: small files read side by side move a disk's head.
        return totalBytes - largestFileBytes >= ParallelPipelineBesideLargestBytesThreshold
            && disksHaveNoSeekPenalty();
    }

    private static bool IsZipFile(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            using FileStream fs = File.OpenRead(path);
            fs.ReadExactly(header);
            return header[0] == 0x50 && header[1] == 0x4B
                && header[2] == 0x03 && header[3] == 0x04;
        }
        catch // A file that cannot be read is not taken as a ZIP; the open that follows reports why
        {
            return false;
        }
    }

    // T-F189: the original first-local-header-only check stays as a fast path — it's also the
    // ONLY thing that can detect encryption on a file whose local header is valid but has no real
    // end-of-central-directory record at all (RawZipEntryLocator.HasAnyEncryptedEntry requires a
    // real EOCD to run at all; ExtractAsync_BareEncryptedLocalHeaderNoDirectory_ReportsDamaged's
    // fixture is exactly this — a bare 20-byte local header, nothing else; T-F521: then reported as
    // damaged, its structure read before any password is asked for). Falling through to the
    // full central-directory scan only when the cheap check says "no" additionally catches this
    // project's own mixed_encrypted_and_plain.zip fixture, whose plain entry comes first — a case
    // the cheap check alone would silently miss. See docs/DECISIONS.md's T-F189 entry.
    internal static bool IsEncryptedZip(string path) =>
        IsFirstLocalHeaderEncrypted(path) || HasAnyEncryptedEntryViaCentralDirectory(path);

    private static bool IsFirstLocalHeaderEncrypted(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            using FileStream fs = File.OpenRead(path);
            int read = fs.Read(header);
            if (read < 8) return false;
            // flags are at offset 6 (little-endian); bit 0 = encryption flag
            return (header[6] & 0x01) != 0;
        }
        catch // An unreadable header proves no encryption; the read that follows reports why
        {
            return false;
        }
    }

    private static bool HasAnyEncryptedEntryViaCentralDirectory(string path)
    {
        try
        {
            using FileStream fs = File.OpenRead(path);
            return RawZipEntryLocator.HasAnyEncryptedEntry(fs);
        }
        catch // An unreadable central directory proves no encryption; the read that follows reports why
        {
            return false;
        }
    }

    private static CoreText? GetKnownArchiveReason(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[6];
            using FileStream fs = File.OpenRead(path);
            int read = fs.Read(header);

            // GZIP: 1F 8B
            if (read >= 2 && header[0] == 0x1F && header[1] == 0x8B)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "GZip");

            // BZip2: 42 5A 68
            if (read >= 3 && header[0] == 0x42 && header[1] == 0x5A && header[2] == 0x68)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "BZip2");

            // RAR: 52 61 72 21
            if (read >= 4 && header[0] == 0x52 && header[1] == 0x61 && header[2] == 0x72 && header[3] == 0x21)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "RAR");

            // LZ4: 04 22 4D 18
            if (read >= 4 && header[0] == 0x04 && header[1] == 0x22 && header[2] == 0x4D && header[3] == 0x18)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "LZ4");

            // 7-Zip: 37 7A BC AF 27 1C
            if (read >= 6 && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC
                && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "7-Zip");

            // XZ: FD 37 7A 58 5A 00
            if (read >= 6 && header[0] == 0xFD && header[1] == 0x37 && header[2] == 0x7A
                && header[3] == 0x58 && header[4] == 0x5A && header[5] == 0x00)
                return CoreMessages.Text(MessageCode.UnsupportedByZipEngine, "XZ");

            return null;
        }
        catch // No other format recognised: the ZIP reader's own error stands
        {
            return null;
        }
    }

    // T-F38/T-F39/T-F23/T-F37/T-F45 checks moved to ArchiveEntrySecurity (T-F49) — shared with
    // TarProcessService so validation cannot drift between extractors.

    // T-F60: Returns true when the temp ZIP at path contains at least one entry.
    // Used to decide whether to commit or discard after an all-failures archive run.
    private static bool HasTempEntries(string path)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            return zip.Entries.Count > 0;
        }
        catch // An archive that cannot be opened has no entries: it is discarded, never committed
        {
            return false;
        }
    }

    // T-F30: same "name (1)", "name (2)", ... renaming convention as ArchiveNaming.GetUniqueFilePath, but
    // against an in-memory set of ZIP entry names already claimed at the archive root rather
    // than the filesystem — two top-level SourcePaths sharing a basename would otherwise become
    // two ZIP entries with the identical name (CreateEntry does not reject duplicates).
    // Internal (not private) so Zip.WorkItemEnumerator (T-F35's parallel SingleArchive path) can
    // reuse the exact same T-F30 collision-renaming rule instead of duplicating it.
    internal static string GetUniqueEntryName(HashSet<string> usedNames, string proposedName)
    {
        if (usedNames.Add(proposedName))
            return proposedName;

        string candidate = ArchiveNaming.GetUniqueEntryName(proposedName, usedNames.Contains);
        usedNames.Add(candidate);
        return candidate;
    }

}
