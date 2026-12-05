using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;

namespace Archiver.Core.Services;

// T-F576: creation through the archive helper where the gate trusts its writer. Pakko walks the
// sources with its own owners and feeds the helper; tar.exe's name list, its code page, its staging
// of renamed sources and its exclusion patterns are not needed on this path.
public sealed partial class TarSandboxedService
{
    /// <summary>Test seam: the writer this service creates with, whatever the gate says.</summary>
    internal HelperSetup? Writer { get; init; }

    // The helper writes the format where its writer is trusted (the gate, once per process) and the
    // probe's writer lines name the format and its filter; otherwise tar.exe does, as before. A 7z
    // also spools a copy of the archive, which the sandbox writes beside the destination
    // (TarSandboxScope.SpoolIn): only where the sandbox may write there (QuarantineLocation.HelperMayWriteNear).
    private async Task<HelperSetup?> WriterForAsync(ArchiveOptions options, CancellationToken cancellationToken)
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

    private async Task CompressWithHelperAsync(
        ArchiveOptions options, SourceEntryNames names, (string Path, bool ReplacesExisting) destination, ArchiveResultSink sink,
        IProgress<ProgressReport>? progress, (HelperSetup Writer, CancellationToken Token) run)
    {
        (List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles) = sink;
        (string destPath, bool replacesExisting) = destination;
        (HelperSetup writer, CancellationToken cancellationToken) = run;
        using WorkRoot work = ArchiveTempFile.WorkRootFor(destPath);
        if (NewTempArchive(work, destPath, errors) is not { } tempPath)
            return;

        string[] ownPaths = [Path.GetDirectoryName(tempPath)!, destPath];
        if (PlanFeed(options, names, new ArchiveResultLists(errors, skippedFiles), ownPaths) is not var (sources, totalBytes))
            return;

        IProgress<ProgressReport>? reports = PausableProgress.For(options.Pause, progress);
        long sent = 0;
        void OnBytes(long bytes, string entryName)
        {
            sent += bytes;
            reports?.Report(new ProgressReport
            {
                Percent = totalBytes > 0 ? (int)Math.Min(99, sent * 100 / totalBytes) : 0,
                BytesTransferred = Math.Min(sent, totalBytes),
                TotalBytes = totalBytes,
                CurrentFile = entryName,
            });
        }

        var fed = new FedCount();
        var feed = new HelperWriter.Feed(
            FeedItems(sources, errors, fed),
            options.Pause,
            options.ReadFilesOpenForWriting ? FileShare.ReadWrite : FileShare.Read,
            OnBytes,
            (item, ex) => { fed.Unopened++; errors.Add(UnopenedFileError(item.FilePath!, ex)); });

        try
        {
            ArchiveTempFile.RemoveOldArchiveInsideSources(destPath, options.SourcePaths);
            // T-F342: the 7z writer's spool stays in the destination's work root, never %TEMP%.
            string? spool = options.Format == ArchiveContainerFormat.SevenZip ? work.Folder("7z") : null;
            string? failure = await HelperWriter.CreateAsync(writer.HelperPath, HelperWriter.Arguments(options), tempPath, spool, feed.WriteAsync, cancellationToken)
                .ConfigureAwait(false);

            if (failure is not null || fed.Items == fed.Unopened)
            {
                TryDeleteBestEffort(tempPath);
                if (failure is not null)
                    errors.Add(CoreMessages.Error(destPath, MessageCode.CannotCreateArchive, failure));
                return;
            }

            createdFiles.Add(await ArchiveTempFile.CommitAsync(tempPath, destPath, replacesExisting, cancellationToken).ConfigureAwait(false));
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

    // The sources to feed and their bytes; null, with the reason added, when there is none to archive
    // or one is gone since the walk.
    private (List<HelperSource> Sources, long TotalBytes)? PlanFeed(
        ArchiveOptions options, SourceEntryNames names, ArchiveResultLists lists, string[] ownPaths)
    {
        var sortedSourcePaths = options.SourcePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        (List<HelperSource> sources, long totalBytes) = PlanHelperSources(sortedSourcePaths, names, lists, ownPaths);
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
        IReadOnlyList<string> sortedSourcePaths, SourceEntryNames names, ArchiveResultLists result, string[] ownPaths)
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
                totalBytes += PlanOne(sourcePath, fullSource, names.For(sourcePath), (names, own, taken), sources, result);
                continue;
            }
            if (DriveRootEntries(sourcePath, fullSource, ownPaths, result) is not { } entries)
                continue;
            foreach (FileSystemInfo entry in entries)
                totalBytes += PlanOne(sourcePath, entry.FullName, entry.Name, (names, own, taken), sources, result);
        }
        return (sources, totalBytes);
    }

    private static long PlanOne(
        string sourcePath, string fullSource, string name, (SourceEntryNames Names, HashSet<string> Own, HashSet<string> Taken) run,
        List<HelperSource> sources, ArchiveResultLists result)
    {
        (SourceEntryNames names, HashSet<string> own, HashSet<string> taken) = run;
        bool isFolder = Directory.Exists(fullSource);
        if (!names.Keeps(name, isFolder))
            return 0;

        Func<FileSystemInfo, bool>? filter = names.LeaveOutBelow(fullSource, name);
        bool LeaveOut(FileSystemInfo info) => own.Contains(info.FullName) || (filter?.Invoke(info) ?? false);
        var links = new List<FileSystemInfo>();
        var unopened = new List<WalkEntry>();
        (_, long bytes, _) = CountRecursiveEntriesAndBytes(fullSource, links, LeaveOut, leftOut: null, files: null, unopened);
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
    private static IEnumerable<HelperWriter.FeedItem> FeedItems(List<HelperSource> sources, List<ArchiveError> errors, FedCount fed)
    {
        foreach (HelperSource source in sources)
        {
            if (!source.IsFolder)
            {
                fed.Items++;
                yield return new HelperWriter.FeedItem(source.EntryName, source.Root, File.GetLastWriteTimeUtc(source.Root), source.SourcePath);
                continue;
            }
            foreach (WalkEntry entry in DirectoryWalker.Walk(source.Root, source.LeaveOut))
            {
                // The root by its path: the walk gives what it leaves out of a folder before the folder.
                string relative = DirectoryWalker.RelativePath(source.Root, entry.Info.FullName).Replace('\\', '/');
                string entryName = relative == "." ? source.EntryName : ZipArchiveService.EntryNameUnder(source.EntryName, relative);
                switch (entry.Kind)
                {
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
