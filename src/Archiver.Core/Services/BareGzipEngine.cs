using System.Globalization;
using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// T-F413: extraction, test and listing of a gzip of one file (<see cref="BareGzip"/>), for the
/// routers, which hand it the gzip paths <see cref="BareGzip.IsBareStream"/> picks from the tar
/// route after Group Policy and tar.exe's capabilities have allowed the format. The one file is
/// named by <see cref="BareGzip.OutputName(string)"/> and lands in the destination folder itself, as a
/// single-file archive does (T-F154). The rules every engine keeps: the shared conflict resolver
/// and name registry (an automatic keep is <see cref="MessageCode.FileExistsAtDestination"/>, or
/// <see cref="MessageCode.FileWrittenEarlierInThisRun"/> when this run wrote the path), the whole
/// stream read once to check it and measure it before anything is written (the compression-ratio
/// check), a temporary file committed only when complete, the download mark, the name filter,
/// one SourceResult per archive looked at, and no exception but a cancel.
/// </summary>
internal sealed class BareGzipEngine(GroupPolicyOptions policy)
{
    public async Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        var errors = new List<ArchiveError>();
        var created = new List<string>();
        var skipped = new List<SkippedFile>();
        var sources = new List<SourceResult>();
        var conflictResolver = new ConflictResolver(options.OnConflict, options.ResolveConflictAsync);
        ExtractionNameRegistry names = options.SharedNames ?? new ExtractionNameRegistry();

        // Each stream is read whole twice: to measure it, then to write it.
        var meter = new RunMeter(progress, options.Pause, options.ArchivePaths.Count, readings: 2, cancellationToken);

        bool destinationExisted = Directory.Exists(options.DestinationFolder);
        if (DestinationFolder.TryCreate(options.DestinationFolder) is { } folderFailure)
            return DestinationFolder.ExtractionRefused(options.ArchivePaths, folderFailure);
        try
        {
            int total = options.ArchivePaths.Count;
            for (int i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string archivePath = options.ArchivePaths[i];
                meter.Start(i, archivePath);
                names.CurrentArchive = archivePath;
                int errorsBefore = errors.Count, skippedBefore = skipped.Count;
                string? landed = await ExtractOneAsync(archivePath, options, conflictResolver, names, (errors, skipped), meter, cancellationToken).ConfigureAwait(false);
                if (landed is not null)
                {
                    created.Add(options.DestinationFolder);
                    options.OnItemExtracted?.Invoke(landed);
                }
                // T-F265: a subset (the App's selection, a name filter) never makes the archive deletable.
                sources.Add(SourceOutcomeRules.Classify(archivePath, produced: landed is not null,
                    clean: errors.Count == errorsBefore && skipped.Count == skippedBefore // NOSONAR: S2589 - ExtractOneAsync adds to both
                        && options.SelectedEntryPaths is null && options.EntryFilter is null));
                meter.End();
            }
        }
        finally
        {
            // T-F309: a run that produced nothing does not leave the folder it created.
            if (!destinationExisted && created.Count == 0)
                ZipArchiveService.TryDeleteEmptyDirectory(options.DestinationFolder);
        }

        return new ArchiveResult
        {
            CreatedFiles = [.. created.Distinct(StringComparer.OrdinalIgnoreCase)],
            Errors = errors,
            SkippedFiles = skipped,
            UserSkippedEntryCount = conflictResolver.UserSkipCount,
            Sources = SourceOutcomeRules.DowngradeNotWhollyOnDisk(sources, names),
        };
    }

    // The path the one file landed at, or null when it was not written (the reason is in errors or skipped).
    private async Task<string?> ExtractOneAsync(
        string archivePath, ExtractOptions options, ConflictResolver conflictResolver, ExtractionNameRegistry names,
        (List<ArchiveError> Errors, List<SkippedFile> Skipped) lists, RunMeter meter, CancellationToken cancellationToken)
    {
        (List<ArchiveError> errors, List<SkippedFile> skipped) = lists;
        if (WantedName(archivePath, options, errors, skipped) is not { } name)
            return null;

        string? tempPath = null;
        try
        {
            BareGzip.ReadResult measured = await Task.Run(() => BareGzip.Inflate(archivePath, null, cancellationToken, onRead: meter.Reading(0)), cancellationToken).ConfigureAwait(false);
            if (measured.Damaged)
            {
                errors.Add(CoreMessages.Error(archivePath, Damaged(MessageCode.CannotExtractArchive)));
                return null;
            }
            if (!await PassesRatioCheckAsync(archivePath, measured.Length, options, skipped).ConfigureAwait(false))
                return null;

            // The file lands in the destination itself, never beside or above it.
            string target = Path.GetFullPath(Path.Combine(options.DestinationFolder, name));
            if (!string.Equals(Path.GetDirectoryName(target), Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.DestinationFolder)), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.UnsafeEntryPath, name)));
                return null;
            }
            if (await PlanAsync(new Landing(archivePath, target, name), measured, conflictResolver, names, errors, skipped)
                .ConfigureAwait(false) is not { } plan)
            {
                return null;
            }

            using WorkRoot work = ArchiveTempFile.WorkRootFor(plan.FinalPath);
            tempPath = ArchiveTempFile.NewPath(work);
            BareGzip.ReadResult written = await Task.Run(() => WriteTemp(archivePath, tempPath, measured.Length, meter.Reading(1), cancellationToken), cancellationToken).ConfigureAwait(false);
            if (written.Damaged || written.Length != measured.Length)
            {
                errors.Add(CoreMessages.Error(archivePath, Damaged(MessageCode.CannotExtractArchive)));
                return null;
            }
            if (written.ModifiedUtc is { } modified)
                FileTimes.TrySetFile(tempPath, modified);
            ArchiveEntrySecurity.TryPropagateMotw(archivePath, tempPath, policy.EffectiveMotwMode(options.ApplyDownloadMark));

            if (plan.RenameExistingTo is { } renamed)
                MoveAside(plan.FinalPath, renamed);
            string landed = await ArchiveTempFile.CommitAsync(tempPath, plan.FinalPath, plan.Replace, test: null, password: null, cancellationToken).ConfigureAwait(false);
            tempPath = null;
            return landed;
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Wrap(MessageCode.CannotExtractArchive, ex), ex));
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.AccessDeniedExtractingArchive, CoreMessages.Detail(ex)), ex));
            return null;
        }
        finally
        {
            if (tempPath is not null)
                TryDelete(tempPath);
        }
    }

    // The one file's name, or null when the path is refused (in errors), the run does not select it,
    // or Windows reserves it (in skipped). T-F440: split out of ExtractOneAsync (S3776).
    private static string? WantedName(string archivePath, ExtractOptions options, List<ArchiveError> errors, List<SkippedFile> skipped)
    {
        if (InputPaths.Problem(archivePath) is { } pathProblem)
        {
            errors.Add(CoreMessages.Error(archivePath, pathProblem));
            return null;
        }
        string name = BareGzip.OutputName(archivePath);
        if ((options.SelectedEntryPaths is { } selected && !selected.Contains(name, StringComparer.OrdinalIgnoreCase))
            || (options.EntryFilter is { } filter && !filter(name, false)))
        {
            return null;
        }
        if (ArchiveEntrySecurity.IsDeviceName(name))
        {
            skipped.Add(CoreMessages.Skip(name, CoreMessages.Text(MessageCode.EntryReservedName)));
            return null;
        }
        return name;
    }

    // The second read may not give more than the first measured: a file swapped in between stops.
    private static BareGzip.ReadResult WriteTemp(string archivePath, string tempPath, long measuredLength, PassProgress onRead, CancellationToken cancellationToken)
    {
        using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return BareGzip.Inflate(archivePath, output, cancellationToken, measuredLength, onRead);
    }

    // T-F94: the whole stream's real size against the file's, as for a tar.
    private static async Task<bool> PassesRatioCheckAsync(string archivePath, long length, ExtractOptions options, List<SkippedFile> skipped)
    {
        long compressed = new FileInfo(archivePath).Length;
        long free = ArchiveEntrySecurity.GetAvailableFreeSpace(options.DestinationFolder);
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            archivePath, length, compressed, free, options.ConfirmCompressionBombExtraction).ConfigureAwait(false);
        if (outcome == CompressionBombOutcome.InsufficientDiskSpace)
        {
            skipped.Add(CoreMessages.Skip(archivePath, MessageCode.InsufficientDiskSpace,
                length.ToString("N0", CultureInfo.CurrentCulture), free.ToString("N0", CultureInfo.CurrentCulture)));
            return false;
        }
        if (outcome == CompressionBombOutcome.UserDeclined)
        {
            long ratio = compressed > 0 ? length / compressed : 0;
            skipped.Add(CoreMessages.Skip(archivePath, MessageCode.TarBombDeclined,
                ratio.ToString(CultureInfo.CurrentCulture), length.ToString("N0", CultureInfo.CurrentCulture)));
            return false;
        }
        return true;
    }

    // Where the file goes and what happens to what is there: the conflict decision, as in the other engines.
    private sealed record Plan(string FinalPath, bool Replace, string? RenameExistingTo);

    // The archive, where its file would land, and the name messages show for it.
    private sealed record Landing(string ArchivePath, string FinalPath, string Name);

    private static async Task<Plan?> PlanAsync(
        Landing landing, BareGzip.ReadResult measured, ConflictResolver conflictResolver, ExtractionNameRegistry names,
        List<ArchiveError> errors, List<SkippedFile> skipped)
    {
        (string archivePath, string finalPath, string name) = landing;
        // Written straight to the destination, so a folder there is an error (-aot moves it aside).
        if (Directory.Exists(finalPath) && !conflictResolver.RenamesExisting)
        {
            errors.Add(CoreMessages.Error(archivePath, MessageCode.DestinationIsAFolder, name));
            return null;
        }

        // T-F570: placed by the run's ExtractionNameRegistry, as ZIP's and tar's files - so a name a
        // kept file or a trimmed name took is renamed apart here too (T-F569 item 1).
        bool aliasOfAnother = !string.Equals(name, Path.GetFileName(finalPath), StringComparison.OrdinalIgnoreCase);
        DateTimeOffset? modified = measured.ModifiedUtc is { } utc ? new DateTimeOffset(utc).ToLocalTime() : null;
        Placement placement = await names.PlaceAsync(
            new PlaceRequest(finalPath, EntryDiskName.Renames(name) || aliasOfAnother, EntryDiskName.Trims(name) || aliasOfAnother,
                () => (measured.Length, modified)),
            conflictResolver, staging: null).ConfigureAwait(false);
        if (placement.Path is null)
        {
            // T-F216: the user's own Skip answer is not listed; T-F415: this run's path is not one that was there.
            if (!placement.SkippedByUser)
                skipped.Add(CoreMessages.Skip(name, placement.SkippedInRun ? MessageCode.FileWrittenEarlierInThisRun : MessageCode.FileExistsAtDestination));
            return null;
        }
        bool replace = placement.Path == finalPath && placement.MovedAsideTo is null && File.Exists(finalPath);
        return new Plan(placement.Path, Replace: replace, RenameExistingTo: placement.MovedAsideTo);
    }

    // -aot: what is there - a file or a folder - keeps its content under the new name (T-F411, T-F419).
    private static void MoveAside(string path, string newPath)
    {
        if (Directory.Exists(path))
            Directory.Move(path, newPath);
        else if (File.Exists(path))
            File.Move(path, newPath);
    }

    /// <summary>
    /// T-F633: the run's bar and its pause, as ZIP's Test has: the percent climbs across the streams; one
    /// stream alone also gives its bytes in the archive, as how many it holds is known only at the end.
    /// </summary>
    private sealed class RunMeter(
        IProgress<ProgressReport>? progress, PauseGate? pause, int archives, int readings, CancellationToken cancellationToken)
    {
        private const long ReportIntervalMs = 100;
        private readonly IProgress<ProgressReport>? _progress = PausableProgress.For(pause, progress);
        private int _archive;
        private long _length;
        private double _shown;
        private long? _lastReportMs;

        public void Start(int archive, string path)
        {
            (_archive, _length, _shown, _lastReportMs) = (archive, 0, 0, null);
            if (progress is null || archives > 1 || InputPaths.Problem(path) is not null)
                return;
            try
            {
                _length = new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // only for the bar: the read that follows reports why the file cannot be opened
            }
        }

        public PassProgress Reading(int reading) => (done, total) =>
        {
            pause?.Wait(cancellationToken);
            long now = Environment.TickCount64;
            if (_progress is null || now - _lastReportMs < ReportIntervalMs)
                return;
            _lastReportMs = now;
            double share = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
            _shown = Math.Max(_shown, (reading + share) / readings);
            _progress.Report(At(Math.Min(99, (int)((_archive + _shown) * 100 / archives))));
        };

        public void End()
        {
            _shown = 1;
            _progress?.Report(At((_archive + 1) * 100 / archives));
        }

        private ProgressReport At(int percent) =>
            new() { Percent = percent, BytesTransferred = (long)(_shown * _length), TotalBytes = _length };
    }

    public static async Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths, Func<string, bool, bool>? entryFilter, IProgress<ProgressReport>? progress, PauseGate? pause,
        CancellationToken cancellationToken)
    {
        var meter = new RunMeter(progress, pause, archivePaths.Count, readings: 1, cancellationToken);
        var errors = new List<ArchiveError>();
        var sources = new List<SourceResult>();
        for (int i = 0; i < archivePaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string archivePath = archivePaths[i];
            meter.Start(i, archivePath);
            if (InputPaths.Problem(archivePath) is { } pathProblem)
            {
                errors.Add(CoreMessages.Error(archivePath, pathProblem));
                continue;
            }
            // T-F410: nothing passed the filter, so nothing is read.
            if (entryFilter is not null && !entryFilter(BareGzip.OutputName(archivePath), false))
                continue;
            try
            {
                BareGzip.ReadResult read = await Task.Run(() => BareGzip.Inflate(archivePath, null, cancellationToken, onRead: meter.Reading(0)), cancellationToken).ConfigureAwait(false);
                if (read.Damaged)
                    errors.Add(CoreMessages.Error(archivePath, Damaged(MessageCode.CannotReadArchive)));
                sources.Add(SourceOutcomeRules.Classify(archivePath, produced: true, clean: !read.Damaged));
            }
            catch (IOException ex)
            {
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex));
            }
            catch (UnauthorizedAccessException ex)
            {
                errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.CannotReadArchive, CoreMessages.Detail(ex)), ex));
            }
            meter.End();
        }
        return new ArchiveResult { Errors = errors, Sources = sources };
    }

    // The size is the whole stream decompressed: gzip's own size field holds only the last
    // member's, modulo 4 GiB.
    public static async Task<ArchiveListResult> ListAsync(string archivePath, CancellationToken cancellationToken)
    {
        if (InputPaths.Problem(archivePath) is { } pathProblem)
            return CoreMessages.ListFailure(pathProblem);
        try
        {
            BareGzip.ReadResult read = await Task.Run(() => BareGzip.Inflate(archivePath, null, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (read.Damaged)
                return CoreMessages.ListFailure(Damaged(MessageCode.CannotReadArchive));
            return new ArchiveListResult
            {
                Success = true,
                Entries =
                [
                    new ArchiveEntryInfo
                    {
                        Path = BareGzip.OutputName(archivePath),
                        Size = read.Length,
                        CompressedSize = new FileInfo(archivePath).Length,
                        Modified = read.ModifiedUtc?.ToLocalTime(),
                    },
                ],
            };
        }
        catch (IOException ex)
        {
            return CoreMessages.ListFailure(CoreMessages.Wrap(MessageCode.CannotReadArchive, ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            return CoreMessages.ListFailure(CoreMessages.Text(MessageCode.CannotReadArchive, CoreMessages.Detail(ex)));
        }
    }

    private static CoreText Damaged(MessageCode wrapper) =>
        CoreMessages.Text(wrapper, CoreMessages.Text(MessageCode.ContentDamaged));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort: the next run's sweep removes it */ }
    }
}
