using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;

namespace Archiver.Core.Services;

// T-F576: creation through the archive helper where the gate trusts its writer. Pakko walks the
// sources with its own owners and feeds the helper; tar.exe's name list, its code page, its staging
// of renamed sources and its exclusion patterns are not needed on this path. T-F579: .NET writes
// from the same feed, in process.
public sealed partial class TarSandboxedService
{
    /// <summary>Test seam: the writer this service creates with, whatever the gate says.</summary>
    internal HelperSetup? Writer { get; init; }

    /// <summary>
    /// T-F579: whether .NET creates tar, tar.gz, tar.zst and a bare .gz or .zst (T-F625: tar.zst too where
    /// the helper or tar.exe writes Zstandard, the user's choice of 2026-12-18); off, creation is the
    /// helper's or tar.exe's as before. A test seam, as <see cref="InProcessReading"/>.
    /// </summary>
    internal bool InProcessWriting { get; init; } = true;

    /// <summary>T-F629: called when Pakko's own 7z writer (<see cref="SevenZipStreamWriter"/>) makes an
    /// archive, which no byte of it tells from libarchive's any longer. A test seam.</summary>
    internal Action? SevenZipStreamWritten { get; init; }

    /// <summary>T-F629: called with the plain header's spool file right before the run that compresses it.
    /// A test seam, for a cancel or a failure in that second run.</summary>
    internal Action<string>? SevenZipHeaderRunStarting { get; init; }

    private enum CreationBackend
    {
        DotNet,
        Helper,
        TarExe,
    }

    // Who writes every archive of one run, decided once. T-F624: .NET with a helper compresses a tar.bz2
    // or .bz2 in chunks, one helper run a chunk.
    private sealed record CreationWriter(CreationBackend Backend, HelperSetup? Helper = null);

    // T-F579: .NET writes tar, tar.gz and a bare .gz (T-F608: and a bare .zst; T-F625: and tar.zst). Then
    // the helper where its writer is trusted (T-F624: a tar.bz2 or .bz2 .NET writes around the helper's
    // bzip2 chunks), else tar.exe.
    private async Task<CreationWriter> WriterForAsync(ArchiveOptions options, CancellationToken cancellationToken)
    {
        if (InProcessWriting && ArchiveFormatPolicy.DotNetWrites(options.Format))
            return new CreationWriter(CreationBackend.DotNet);
        if (await HelperWriterForAsync(options, cancellationToken).ConfigureAwait(false) is { } helper)
        {
            return InProcessWriting && HelperBzip2Chunks.Applies(helper.Capabilities, options.Format)
                ? new CreationWriter(CreationBackend.DotNet, helper)
                : new CreationWriter(CreationBackend.Helper, helper);
        }
        return new CreationWriter(CreationBackend.TarExe);
    }

    // The helper writes the format where its writer is trusted (the gate, once per process) and the
    // probe's writer lines name the format and its filter. A 7z also spools a copy of the archive,
    // which the sandbox writes beside the destination (TarSandboxScope.SpoolIn): only where the sandbox
    // may write there (QuarantineLocation.HelperMayWriteNear).
    private async Task<HelperSetup?> HelperWriterForAsync(ArchiveOptions options, CancellationToken cancellationToken)
    {
        ArchiveContainerFormat format = options.Format;
        if (format == ArchiveContainerFormat.SevenZip && (!OperatingSystem.IsWindows() || !QuarantineLocation.HelperMayWriteNear(options.DestinationFolder, new Win32RegistryReader())))
            return null;
        HelperSetup? writer = Writer ?? (_gate is null ? null : await _gate.WriterAsync(cancellationToken).ConfigureAwait(false));
        return writer is not null && HelperWriter.Writes(writer.Capabilities, format, options.SevenZipMethod, options.CompressionLevel) ? writer : null;
    }

    // One source as the helper gets it: Root is walked, its entries named under EntryName ("" for a
    // drive root, whose entries have no prefix, T-F344).
    private sealed record HelperSource(string SourcePath, string Root, bool IsFolder, string EntryName, Func<FileSystemInfo, bool>? LeaveOut)
    {
        public bool Exists() => IsFolder ? Directory.Exists(Root) : File.Exists(Root);
    }

    // One archive from the feed: the helper writes it in its sandbox, or .NET in this process.
    private delegate Task<string?> FeedWriter(
        string tempPath, WorkRoot work, IEnumerable<HelperWriter.FeedItem> items, DotNetTarWriter.SourceReading reading, CancellationToken cancellationToken);

    private static FeedWriter WithHelper(ArchiveOptions options, HelperSetup writer, Action? streamWritten, Action<string>? headerRunStarting) =>
        (tempPath, work, items, reading, cancellationToken) =>
        {
            HelperWorkEstimate? estimate = WorkEstimate(options, writer, reading);
            Action<long, string> onBytes = estimate is null ? reading.OnBytes : estimate.Accept;
            // T-F616: LZMA2 on several threads: the helper's raw xz, the 7z around it Pakko's.
            if (SevenZipStreamWriter.Applies(options, writer.Capabilities))
            {
                streamWritten?.Invoke();
                return SevenZipStreamWriter.CreateAsync(writer.HelperPath, options, (tempPath, work.Folder("7z")),
                    entries => new HelperWriter.Feed(items, reading.Pause, reading.Share, onBytes, reading.OnUnopened, entries),
                    cancellationToken, headerRunStarting, estimate);
            }
            var feed = new HelperWriter.Feed(items, reading.Pause, reading.Share, onBytes, reading.OnUnopened);
            // T-F342: the 7z writer's spool stays in the destination's work root, never %TEMP%.
            string? spool = options.Format == ArchiveContainerFormat.SevenZip ? work.Folder("7z") : null;
            return HelperWriter.CreateAsync(writer.HelperPath, HelperWriter.Arguments(options), (tempPath, spool), MemoryBudget.Writer(options), feed.WriteAsync, cancellationToken, estimate);
        };

    // T-F647: the formats the helper writes as an xz on several threads; every other takes a byte in as it works on it.
    private static HelperWorkEstimate? WorkEstimate(ArchiveOptions options, HelperSetup writer, DotNetTarWriter.SourceReading reading) =>
        options.Format is ArchiveContainerFormat.TarXz or ArchiveContainerFormat.Xz || SevenZipStreamWriter.Applies(options, writer.Capabilities)
            ? HelperWorkEstimate.ForXz(CompressionLevels.Level(LevelCodec.Lzma, options.CompressionLevel), SevenZipStreamWriter.Threads(options), reading.Pause, reading.OnBytes)
            : null;

    // T-F624: with bzip2Helper, a tar.bz2's or .bz2's chunks go to the helper, in one sandbox for the
    // archive; each chunk's output is a file of the operation's work root, never %TEMP% (T-F342).
    private static FeedWriter WithDotNet(ArchiveOptions options, HelperSetup? bzip2Helper) =>
        async (tempPath, work, items, reading, cancellationToken) =>
        {
            int window = ChunkChoice(options.Format, options.CompressionLevel) is { } choice
                ? CompressionThreads.ForChunks(choice.Codec, choice.Level, CompressionThreads.Limit.ForCreation(options.MaxThreads, MemoryBudget.Creation(options)))
                : 1;
            if (bzip2Helper is null)
            {
                await DotNetTarWriter.WriteAsync(tempPath, options, window, items, reading, bzip2: null, cancellationToken).ConfigureAwait(false);
                return null;
            }
            using var chunks = new HelperBzip2Chunks(bzip2Helper.HelperPath, options, () => work.NewFile("bz2", ".bz2"), CompressionThreads.Bzip2HelperRunBytes);
            await DotNetTarWriter.WriteAsync(tempPath, options, window, items, reading, chunks.CompressAsync, cancellationToken).ConfigureAwait(false);
            return null;
        };

    private async Task CompressFromFeedAsync(
        ArchiveOptions options, SourceEntryNames names, (string Path, bool ReplacesExisting) destination, ArchiveResultSink sink,
        IProgress<ProgressReport>? progress, (FeedWriter Write, CancellationToken Token) run)
    {
        (List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles) = sink;
        (string destPath, bool replacesExisting) = destination;
        (FeedWriter write, CancellationToken cancellationToken) = run;
        using WorkRoot work = ArchiveTempFile.WorkRootFor(destPath);
        if (NewTempArchive(work, destPath, errors) is not { } tempPath)
            return;

        string[] ownPaths = [Path.GetDirectoryName(tempPath)!, destPath];
        if (PrepareFeed(options, names, new ArchiveResultLists(errors, skippedFiles), ownPaths, progress, cancellationToken) is not var (sources, totalBytes, reading, fed))
            return;

        try
        {
            ArchiveTempFile.RemoveOldArchiveInsideSources(destPath, options.SourcePaths);
            int errorsBeforeWriting = errors.Count;
            string? failure = await write(tempPath, work, FeedItems(sources, errors, fed, cancellationToken), reading, cancellationToken).ConfigureAwait(false);

            // T-F411: -sse - a source that could not be read fails the archive, as on ZIP's path.
            bool stoppedAtUnreadable = options.StopOnUnreadableSource && errors.Count > errorsBeforeWriting;
            if (failure is not null || fed.Items == fed.Unopened || stoppedAtUnreadable)
            {
                TryDeleteBestEffort(tempPath);
                if (failure is not null)
                    errors.Add(CoreMessages.Error(destPath, MessageCode.CannotCreateArchive, failure));
                return;
            }

            createdFiles.Add(await ArchiveTempFile.CommitAsync(tempPath, destPath, replacesExisting, options.TestBeforeCommit, password: null, cancellationToken)
                .ConfigureAwait(false));
            progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = totalBytes, TotalBytes = totalBytes });
        }
        catch (OperationCanceledException)
        {
            TryDeleteBestEffort(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is TarSignatureVerificationException or SandboxSetupException)
        {
            TryDeleteBestEffort(tempPath);
            errors.Add(CoreMessages.Error(destPath, ((ICoreTextSource)ex).Text, ex));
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
    }

    // The sources to feed, their bytes, how they are read (progress reported, an unopened file left
    // out with its error) and what was fed; null, with the reason added, when there is nothing to feed.
    private (List<HelperSource> Sources, long TotalBytes, DotNetTarWriter.SourceReading Reading, FedCount Fed)? PrepareFeed(
        ArchiveOptions options, SourceEntryNames names, ArchiveResultLists lists, string[] ownPaths, IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        if (PlanFeed(options, names, lists, ownPaths, cancellationToken) is not var (sources, totalBytes))
            return null;

        // Counts only: the feed waits for the gate and stops on the token itself.
        var sent = new WorkMeter(PausableProgress.For(options.Pause, progress), null,
            done => WorkStep.Of(done, totalBytes, maxPercent: 99) ?? new WorkStep(0), CancellationToken.None);

        var fed = new FedCount();
        List<ArchiveError> errors = lists.Errors;
        var reading = new DotNetTarWriter.SourceReading(
            options.Pause,
            options.ReadFilesOpenForWriting ? FileShare.ReadWrite : FileShare.Read,
            sent.Report,
            (item, ex) => { fed.Unopened++; errors.Add(UnopenedFileError(item.FilePath!, ex)); });
        return (sources, totalBytes, reading, fed);
    }

    /// <summary>
    /// T-F606: whether .NET writes this run's one archive, which can then be sent to a stream as it
    /// is written: tar, tar.gz and tar.zst. A bare .gz or .zst is not: it is a series of complete
    /// members, so one cut short by a failure still reads as a whole, shorter file.
    /// </summary>
    public async Task<bool> WritesToStreamAsync(ArchiveOptions options, CancellationToken cancellationToken = default) =>
        options.Mode == ArchiveMode.SingleArchive
        && options.Format is ArchiveContainerFormat.Tar or ArchiveContainerFormat.TarGz or ArchiveContainerFormat.TarZst
        && (await WriterForAsync(options, cancellationToken).ConfigureAwait(false)).Backend == CreationBackend.DotNet;

    /// <summary>
    /// T-F606: the run's one archive, written by .NET into <see cref="ArchiveOptions.OutputStream"/>
    /// with the bytes it would have in a file. A failure part way leaves the stream without tar's end.
    /// </summary>
    private async Task<ArchiveResult> CompressToStreamAsync(
        ArchiveOptions options, SourceEntryNames names, CreationWriter writer, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        var errors = new List<ArchiveError>();
        var skippedFiles = new List<SkippedFile>();
        string label = Path.Combine(options.DestinationFolder, ArchiveNaming.SingleArchiveFileName(options));
        bool streamed = false;
        if (writer.Backend != CreationBackend.DotNet || writer.Helper is not null || options.Mode != ArchiveMode.SingleArchive || ArchiveFormatPolicy.IsSingleFileFormat(options.Format))
        {
            errors.Add(CoreMessages.Error(label, MessageCode.UnexpectedError, "this archive cannot be sent to a stream as it is written"));
        }
        else if (PrepareFeed(options, names, new ArchiveResultLists(errors, skippedFiles), [], progress, cancellationToken) is var (sources, totalBytes, reading, fed))
        {
            int window = ChunkChoice(options.Format, options.CompressionLevel) is { } choice
                ? CompressionThreads.ForChunks(choice.Codec, choice.Level, CompressionThreads.Limit.ForCreation(options.MaxThreads, MemoryBudget.Creation(options)))
                : 1;
            // T-F411: -sse - in a file the archive is then not committed; here it must not be finished.
            DotNetTarWriter.SourceReading stopping = !options.StopOnUnreadableSource ? reading : reading with
            {
                OnUnopened = (item, ex) =>
                {
                    reading.OnUnopened(item, ex);
                    throw new StoppedAtUnreadableSourceException();
                },
            };
            try
            {
                await DotNetTarWriter.WriteToStreamAsync(options.OutputStream!, options, window, FeedItems(sources, errors, fed, cancellationToken), stopping, cancellationToken)
                    .ConfigureAwait(false);
                streamed = fed.Items > fed.Unopened;
                progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = totalBytes, TotalBytes = totalBytes });
            }
            catch (StoppedAtUnreadableSourceException)
            {
                // the source's own error is reported
            }
            catch (IOException ex)
            {
                errors.Add(CoreMessages.Error(label, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
            }
            catch (UnauthorizedAccessException ex)
            {
                errors.Add(CoreMessages.Error(label, CoreMessages.Text(MessageCode.AccessDeniedCreatingArchive, CoreMessages.Detail(ex)), ex));
            }
        }

        IEnumerable<SourceResult> outcomes = SourceOutcomeRules.ClassifyShared(options.SourcePaths, streamed, errors.Count > 0 || names.Filters, skippedFiles);
        return new ArchiveResult { Errors = errors, SkippedFiles = skippedFiles, Sources = [.. outcomes], StreamedArchive = streamed };
    }

    // T-F606: -sse's stop in an archive sent to a stream, thrown once from the unopened-file callback.
    private sealed class StoppedAtUnreadableSourceException : Exception; // NOSONAR: S3871 - private on purpose: caught in this class, never seen outside it

    // The sources to feed and their bytes; null, with the reason added, when there is none to archive
    // or one is gone since the walk.
    private (List<HelperSource> Sources, long TotalBytes)? PlanFeed(
        ArchiveOptions options, SourceEntryNames names, ArchiveResultLists lists, string[] ownPaths, CancellationToken cancellationToken)
    {
        var sortedSourcePaths = options.SourcePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        (List<HelperSource> sources, long totalBytes) = PlanHelperSources(sortedSourcePaths, names, lists, ownPaths, cancellationToken);
        if (sources.Count == 0)
            return null;
        // T-F390, as on tar.exe's path: a source gone between the walk and the start fails the archive
        // and is named; nothing is written.
        _beforeCreationLaunch?.Invoke();
        List<HelperSource> gone = [.. sources.Where(source => !source.Exists())];
        lists.Errors.AddRange(gone.Select(source => CoreMessages.Error(source.SourcePath, MessageCode.SourceNotFound, source.SourcePath)));
        return gone.Count > 0 ? null : (sources, totalBytes);
    }

    // The temporary archive in the run's work root; null, with the error added, when it cannot be made.
    private static string? NewTempArchive(WorkRoot work, string destPath, List<ArchiveError> errors)
    {
        try
        {
            return ArchiveTempFile.NewPath(work);
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Text(MessageCode.AccessDeniedCreatingArchive, CoreMessages.Detail(ex)), ex));
        }
        return null;
    }

    private sealed class FedCount
    {
        public int Items { get; set; }

        public int Unopened { get; set; }
    }

    private static ArchiveError UnopenedFileError(string path, Exception ex) =>
        CoreMessages.Error(path,
            CoreMessages.Text(ex is UnauthorizedAccessException ? MessageCode.AccessDenied : MessageCode.CannotAccessFile, CoreMessages.Detail(ex)), ex);

    // Each source as tar.exe's path refuses or skips it (T-F23, T-F410, T-F509, T-F559), named as
    // SourceEntryNames names it; a name two sources share is numbered, as the ZIP engine does. Links
    // inside a source are reported here, once; this run's own files are left out of every walk. A drive
    // root has no name (T-F344): each of its entries is a source of its own, as on tar.exe's path
    // (TryAppendDriveRootLines) - the OS's own entries and links at the root left out.
    private static (List<HelperSource> Sources, long TotalBytes) PlanHelperSources(
        IReadOnlyList<string> sortedSourcePaths, SourceEntryNames names, ArchiveResultLists result, string[] ownPaths, CancellationToken cancellationToken)
    {
        var own = new HashSet<string>(ownPaths.Select(path => SubstDrive.Resolve(Path.GetFullPath(path))), StringComparer.OrdinalIgnoreCase);
        HashSet<string> taken = names.NewTakenNames();
        var sources = new List<HelperSource>();
        long totalBytes = 0;
        foreach (string sourcePath in sortedSourcePaths)
        {
            if (IsRefusedAtTop(sourcePath, result))
                continue;
            string fullSource = Path.GetFullPath(sourcePath);
            bool isDriveRoot = Path.GetDirectoryName(fullSource) is null;
            fullSource = SubstDrive.Resolve(fullSource);
            if (!isDriveRoot)
            {
                totalBytes += PlanOne(sourcePath, fullSource, names.For(sourcePath), (names, own, taken), sources, result, cancellationToken);
                continue;
            }
            if (DriveRootEntries(sourcePath, fullSource, ownPaths, result) is not { } entries)
                continue;
            foreach (FileSystemInfo entry in entries)
                totalBytes += PlanOne(sourcePath, entry.FullName, entry.Name, (names, own, taken), sources, result, cancellationToken);
        }
        return (sources, totalBytes);
    }

    private static long PlanOne(
        string sourcePath, string fullSource, string name, (SourceEntryNames Names, HashSet<string> Own, HashSet<string> Taken) run,
        List<HelperSource> sources, ArchiveResultLists result, CancellationToken cancellationToken)
    {
        (SourceEntryNames names, HashSet<string> own, HashSet<string> taken) = run;
        bool isFolder = Directory.Exists(fullSource);
        if (!names.Keeps(name, isFolder))
            return 0;

        Func<FileSystemInfo, bool>? filter = names.LeaveOutBelow(fullSource, name);
        bool LeaveOut(FileSystemInfo info) => own.Contains(info.FullName) || (filter?.Invoke(info) ?? false);
        var links = new List<FileSystemInfo>();
        var unopened = new List<WalkEntry>();
        (_, long bytes, _) = CountRecursiveEntriesAndBytes(fullSource, links, LeaveOut, leftOut: null, files: null, unopened, cancellationToken);
        if (WalkRefusal(sourcePath, unopened, unrepresentable: null) is { } refusal)
        {
            result.Errors.Add(refusal);
            return 0;
        }
        foreach (FileSystemInfo link in links)
            result.SkippedFiles.Add(ZipArchiveService.ReparsePointSkipped(link));

        if (!taken.Add(name))
        {
            string first = name;
            name = ArchiveNaming.GetUniqueEntryName(first, candidate => candidate == first || taken.Contains(candidate));
            taken.Add(name);
        }
        sources.Add(new HelperSource(sourcePath, fullSource, isFolder, name, LeaveOut));
        return bytes;
    }



    // The entries, walked again as they are fed: nothing input-sized is held. A folder that cannot be
    // listed is one error and the rest is archived (T-F236, as the ZIP engine); a name that turned
    // into one Windows trims or opens as a device since the plan is left out with its error.
    private static IEnumerable<HelperWriter.FeedItem> FeedItems(List<HelperSource> sources, List<ArchiveError> errors, FedCount fed, CancellationToken cancellationToken)
    {
        foreach (HelperSource source in sources)
        {
            if (!source.IsFolder)
            {
                fed.Items++;
                yield return new HelperWriter.FeedItem(source.EntryName, source.Root, File.GetLastWriteTimeUtc(source.Root), source.SourcePath);
                continue;
            }
            foreach (WalkEntry entry in DirectoryWalker.Walk(source.Root, source.LeaveOut, cancellationToken: cancellationToken))
            {
                // The root by its path: the walk gives what it leaves out of a folder before the folder.
                string relative = DirectoryWalker.RelativePath(source.Root, entry.Info.FullName).Replace('\\', '/');
                string entryName = relative == "." ? source.EntryName : ZipArchiveService.EntryNameUnder(source.EntryName, relative);
                switch (entry.Kind)
                {
                    // T-F584: the writers would put U+FFFD in its place; below such a folder every name holds it.
                    case WalkEntryKind.Directory or WalkEntryKind.File when InputPaths.HoldsHalfCharacter(entryName):
                        errors.Add(ZipArchiveService.HalfCharacterNameError(entry.Info.FullName));
                        break;
                    case WalkEntryKind.Directory:
                        fed.Items++;
                        yield return new HelperWriter.FeedItem(entryName, null, entry.Info.LastWriteTimeUtc, source.SourcePath);
                        break;
                    case WalkEntryKind.File:
                        fed.Items++;
                        yield return new HelperWriter.FeedItem(entryName, entry.Info.FullName, entry.Info.LastWriteTimeUtc, source.SourcePath);
                        break;
                    case WalkEntryKind.UnreadableDirectory:
                        errors.Add(ZipArchiveService.UnreadableDirectoryError(entry.Info.FullName, entry.Error!));
                        break;
                    case WalkEntryKind.TrimmedName:
                        errors.Add(ZipArchiveService.TrimmedNameError(entry.Info.FullName));
                        break;
                    case WalkEntryKind.DeviceName:
                        errors.Add(ZipArchiveService.DeviceNameError(entry.Info.FullName));
                        break;
                    case WalkEntryKind.ReparsePoint: // reported once, by the plan
                    case WalkEntryKind.LeftOut:
                        break;
                }
            }
        }
    }
}
