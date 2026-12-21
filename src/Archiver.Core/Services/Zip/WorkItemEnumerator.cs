using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// Produces the exact same deterministic sequence of files/directory-placeholders that
/// <c>ZipArchiveService.AddDirectoryToArchiveAsync</c>/<c>AddEntryFromFileAsync</c> already walk
/// for <c>SingleArchive</c> mode (T-F31/T-F32 sorted order, T-F30 top-level basename collision
/// renaming, T-F23 reparse-point skip, T-F66 empty-directory placeholders, T-F75 fixed rootDir),
/// as a lazy sequence instead of an inline recursive write — used by
/// <see cref="ParallelSingleArchiveWriter"/> so entry ORDER is fixed by enumeration order alone,
/// independent of which worker finishes compressing which file first.
///
/// Traversal goes through <see cref="Archiver.Core.IO.DirectoryWalker"/>, which enumerates via
/// <see cref="DirectoryInfo.EnumerateFileSystemInfos()"/> (returning <see cref="FileSystemInfo"/>
/// objects) rather than the plain string-path <c>Directory.EnumerateFiles</c>/
/// <c>EnumerateDirectories</c> — on Windows both are backed by the same underlying
/// <c>FindNextFile</c> walk, which already returns a <c>WIN32_FIND_DATA</c> per entry containing
/// size, timestamps, and attributes; the <see cref="FileSystemInfo"/>-returning overloads cache
/// that data on the returned object, while the plain string overloads discard it. Reading
/// <c>Length</c>/<c>LastWriteTime</c>/<c>Attributes</c> off an already-enumerated
/// <see cref="FileInfo"/>/<see cref="DirectoryInfo"/> therefore costs zero extra stat calls,
/// versus three separate ones per file previously (<c>File.GetAttributes</c> for the reparse-point
/// check, <c>new FileInfo(path).Length</c>, <c>File.GetLastWriteTime(path)</c>) — real overhead at
/// thousands of files that a single large file never pays enough of to notice.
/// </summary>
internal static class WorkItemEnumerator
{
    public static IEnumerable<FileWorkItem> Enumerate(
        IReadOnlyList<string> sortedSourcePaths,
        SourceEntryNames names,
        Action<SkippedFile> reportSkipped,
        Action<ArchiveError> reportError,
        CancellationToken cancellationToken)
    {
        HashSet<string> usedEntryNames = names.NewTakenNames();

        foreach (string sourcePath in sortedSourcePaths)
        {
            if (!names.Keeps(names.For(sourcePath), Directory.Exists(sourcePath)))
                continue;

            if (ArchiveEntrySecurity.IsReparsePoint(sourcePath))
            {
                reportSkipped(CoreMessages.Skip(sourcePath, MessageCode.LinkNotArchived));
                continue;
            }

            if (Directory.Exists(sourcePath))
            {
                string entryName = ZipArchiveService.GetUniqueEntryName(usedEntryNames, names.For(sourcePath));
                foreach (FileWorkItem item in EnumerateDirectory(sourcePath, entryName, names.LeaveOutBelow(sourcePath, names.For(sourcePath)), reportSkipped, reportError, cancellationToken))
                    yield return item;
            }
            else if (File.Exists(sourcePath))
            {
                string entryName = ZipArchiveService.GetUniqueEntryName(usedEntryNames, names.For(sourcePath));
                yield return BuildFileItem(new FileInfo(sourcePath), entryName);
            }
            else
            {
                reportError(CoreMessages.Error(sourcePath, MessageCode.SourceNotFound, sourcePath));
            }
        }
    }

    // T-F236/T-F237: the shared iterative walker — an unreadable subfolder is one error, not an
    // exception out of the producer, and depth no longer costs thread stack. T-F531: a name Windows
    // trims is read by its literal path and named as spelled.
    private static IEnumerable<FileWorkItem> EnumerateDirectory(
        string rootDir, string entryPrefix, Func<FileSystemInfo, bool>? leaveOut, Action<SkippedFile> reportSkipped, Action<ArchiveError> reportError,
        CancellationToken cancellationToken)
    {
        string fullRoot = Path.GetFullPath(rootDir);
        foreach (WalkEntry entry in DirectoryWalker.Walk(rootDir, leaveOut, spelledBelow: true, cancellationToken: cancellationToken))
        {
            if (TempOwner.IsOwnBelow(fullRoot, entry.Info.FullName))
                continue;
            switch (entry.Kind)
            {
                case WalkEntryKind.Directory when entry.IsEmptyDirectory:
                    string emptyEntryName = ZipArchiveService.EmptyDirectoryEntryName(rootDir, entry.Info.FullName, entryPrefix);
                    if (emptyEntryName.Length > 0)
                        yield return new FileWorkItem(entry.Info.FullName, emptyEntryName, FileWorkKind.DirectoryPlaceholder, 0, DateTime.Now);
                    else
                        reportSkipped(CoreMessages.Skip(rootDir, MessageCode.NothingToArchive, rootDir));
                    break;
                case WalkEntryKind.File:
                    string relativePath = DirectoryWalker.RelativePath(rootDir, entry.Info.FullName).Replace('\\', '/');
                    yield return BuildFileItem((FileInfo)entry.Info, ZipArchiveService.EntryNameUnder(entryPrefix, relativePath));
                    break;
                case WalkEntryKind.ReparsePoint:
                    reportSkipped(ZipArchiveService.ReparsePointSkipped(entry.Info));
                    break;
                case WalkEntryKind.UnreadableDirectory:
                    reportError(ZipArchiveService.UnreadableDirectoryError(entry.Info.FullName, entry.Error!));
                    break;
                // T-F557: a spelled walk never yields it; one that did is not dropped in silence.
                case WalkEntryKind.TrimmedName:
                    reportError(ZipArchiveService.TrimmedNameError(entry.Info.FullName));
                    break;
                case WalkEntryKind.DeviceName:
                    reportError(ZipArchiveService.DeviceNameError(entry.Info.FullName));
                    break;
                case WalkEntryKind.Directory:
                case WalkEntryKind.LeftOut:
                    break;
            }
        }
    }

    private static FileWorkItem BuildFileItem(FileInfo fileInfo, string entryName)
    {
        long size = 0;
        try { size = fileInfo.Length; } catch { /* best-effort */ }

        // T-F31: pinned to the source file's real mtime, same as AddEntryFromFileAsync — kept
        // as local time (LastWriteTime, not LastWriteTimeUtc) to match the existing
        // ZipArchiveEntry.LastWriteTime convention exactly (DOS date/time has no timezone concept).
        DateTime lastWriteTime;
        try { lastWriteTime = fileInfo.LastWriteTime; } catch { lastWriteTime = DateTime.Now; } // best-effort: the entry's time only, as ZipArchive's own CreateEntryFromFile

        return new FileWorkItem(fileInfo.FullName, entryName, FileWorkKind.File, size, lastWriteTime);
    }
}
