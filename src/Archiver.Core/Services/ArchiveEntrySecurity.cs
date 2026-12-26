using System.Runtime.InteropServices;
using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// Entry-name and filesystem-path security checks shared by every archive extractor
/// (ZipArchiveService, TarProcessService). Kept in one place so ADS/reserved-name/reparse-point
/// validation cannot drift between extractors — see DECISIONS.md's T-F49 entry.
/// </summary>
internal static partial class ArchiveEntrySecurity
{
    // T-F94: single source of truth for both extractors' bomb-ratio threshold — previously
    // duplicated separately in ZipArchiveService and TarProcessService. See DECISIONS.md's
    // T-F94 entry.
    public const int MaxCompressionRatio = 1000;

    /// <summary>
    /// T-F237: the most folder levels an entry name may have. Windows parses the whole path again
    /// for every new level, so a chain costs depth squared, inside one uncancellable call (measured:
    /// 1,000 levels 5 s, 4,000 levels 91 s, from a 60 KB ZIP).
    /// </summary>
    public const int MaxEntryDepth = 256;
    // T-F39: Reject reserved Windows device names (with or without extension, case-insensitive).
    // T-F243: the full list from Microsoft's "Naming Files" page, incl. COM0/LPT0, the
    // superscript-digit ports and the console names.
    private static readonly HashSet<string> _reservedNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    ];

    // T-F228: a ".." segment (either separator — Windows honors both) or a rooted/drive-relative
    // name can leave the extraction folder, or leave and re-enter it under a name the conflict
    // check never sees. Rejected outright, never normalized. T-F237: so is a name deeper than
    // MaxEntryDepth; empty segments ("a//b") are not levels.
    public static bool HasUnsafePath(string entryPath)
    {
        if (Path.IsPathRooted(entryPath))
            return true;
        string[] segments = entryPath.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > MaxEntryDepth || segments.Contains("..");
    }

    private static readonly char[] PathSeparators = ['/', '\\'];

    // T-F38: Reject entries with ':' in name (Alternate Data Streams)
    public static bool HasAlternateDataStreamMarker(string entryPath)
        => entryPath.Contains(':');

    // T-F243: every segment (a folder named NUL is a device too), and the part before the FIRST
    // dot with trailing spaces dropped — how Windows itself reads "CON.a.b" or "NUL .txt".
    public static bool HasReservedName(string entryPath)
        => entryPath.Split(PathSeparators).Any(IsReservedSegment);

    // T-F419: a whole file name Windows reads as a device; "CON.zip" is not one on Windows 11.
    public static bool IsDeviceName(string fileName)
        => _reservedNames.Contains(fileName.TrimEnd(' ', '.'));

    private static bool IsReservedSegment(string segment)
    {
        int dot = segment.IndexOf('.');
        string stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
        return _reservedNames.Contains(stem);
    }

    // T-F39: Reject entries with control characters (0x00–0x1F) in name
    public static bool HasControlCharacters(string entryPath)
        => entryPath.Any(c => c < 0x20);

    // T-F23: Returns true when path itself carries the ReparsePoint attribute (symlink or junction).
    // Swallows all exceptions — returns false when attributes cannot be read.
    //
    // Filesystem compatibility:
    //   FAT32/exFAT : always false — these filesystems have no reparse points.
    //   ReFS        : correctly true for symlinks and junctions (same as NTFS).
    //   SMB/UNC     : true when the server propagates FILE_ATTRIBUTE_REPARSE_POINT; // NOSONAR: prose, not commented-out code (S125 false positive)
    //                 DFS junctions are followed transparently by the SMB redirector
    //                 and appear as normal directories (false) — not detected here.
    //   Linux/Samba : Linux symlinks are NOT exposed as reparse points to Windows
    //                 clients; they resolve to targets and appear as normal files/dirs.
    //   ISO 9660    : always false — no reparse points on optical media.
    //
    // TODO: Cloud storage stubs (OneDrive cloud-only files) carry FILE_ATTRIBUTE_REPARSE_POINT
    //       and are therefore incorrectly added to SkippedFiles rather than being downloaded
    //       and archived. Fixing this requires reading the reparse tag to distinguish
    //       IO_REPARSE_TAG_CLOUD_* from IO_REPARSE_TAG_SYMLINK / IO_REPARSE_TAG_MOUNT_POINT.
    //       Implement when OneDrive compatibility becomes a requirement.
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            // Cannot read attributes (unreachable network, permission denied, path vanished).
            // Return false — let the subsequent file-open produce an ArchiveError instead.
            return false;
        }
    }

    // T-F522: IsReparsePoint for a check that must not pass what it cannot see. A path that does not
    // exist is no link (the commit creates it); one whose attributes cannot be read is null: unknown.
    internal static bool? IsReparsePointOrUnknown(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // T-F37: Check whether any directory component of destFilePath (within rootPath) is a reparse point
    // (T-F166 covers it with a real junction.)
    public static bool PathContainsReparsePoint(string destFilePath, string rootPath)
    {
        // T-F244: a trailing separator on rootPath used to leave the root itself out of the walk.
        int rootLength = Path.TrimEndingDirectorySeparator(rootPath).Length;
        string? current = Path.GetDirectoryName(destFilePath);
        while (current != null && current.Length >= rootLength)
        {
            // T-F505: one query per folder - Exists and Attributes read the same snapshot (two
            // queries before, a quarter of extraction's CPU time on 20,000 small files).
            var info = new DirectoryInfo(current);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;
            string? parent = Path.GetDirectoryName(current);
            if (parent == current) break;
            current = parent;
        }
        return false;
    }

    // T-F51: files matching this list drive GroupPolicyOptions.MotwMode.UnsafeExtensionsOnly —
    // modeled on Windows Attachment Manager/SmartScreen's own known-executable extension set.
    private static readonly HashSet<string> _unsafeExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".exe", ".bat", ".cmd", ".com", ".cpl", ".msi", ".msp", ".scr", ".vbs", ".vbe", ".js",
        ".jse", ".ws", ".wsf", ".wsc", ".wsh", ".ps1", ".ps1xml", ".ps2", ".ps2xml", ".psc1",
        ".psc2", ".msh", ".mshxml", ".scf", ".lnk", ".inf", ".reg", ".hta"
    ];

    // T-F45: Propagate Zone.Identifier ADS from archive to extracted file.
    // Best-effort — swallows all exceptions. Never fatal.
    // Silently no-ops if the archive has no Zone.Identifier ADS, if mode is Disabled, or (under
    // UnsafeExtensionsOnly, T-F51) if destFilePath's extension isn't in the unsafe-extension list.
    public static void TryPropagateMotw(string archivePath, string destFilePath, MotwMode mode = MotwMode.AllFiles) =>
        TryMarkKeepingTime(ReadMotw(archivePath, mode), destFilePath, mode);

    // T-F655: the same for a run of files, with the archive's mark read once (T-F358).
    public static void TryMarkKeepingTime(byte[]? mark, string destFilePath, MotwMode mode)
    {
        if (mark is null || !MotwAppliesTo(destFilePath, mode))
            return;

        try
        {
            // T-F298: writing the stream updates the file's own modification time — confirmed on
            // device — which lost the archive's time for every downloaded archive, tar included.
            DateTime modifiedUtc = File.GetLastWriteTimeUtc(destFilePath);
            TryWriteMotw(mark, destFilePath, mode);
            FileTimes.TrySetFile(destFilePath, modifiedUtc);
        }
        catch
        {
            // MOTW propagation is best-effort — never surfaces to caller
        }
    }

    // T-F358: the archive's Zone.Identifier, read once per archive instead of once per extracted
    // file (for an archive without one that was a failed open and an exception per file). Null
    // when the mode is Disabled, the archive has none, or it cannot be read. Never throws.
    public static byte[]? ReadMotw(string archivePath, MotwMode mode)
    {
        if (mode == MotwMode.Disabled)
            return null;

        try
        {
            return File.ReadAllBytes(archivePath + ":Zone.Identifier");
        }
        catch
        {
            // MOTW propagation is best-effort — never surfaces to caller
            return null;
        }
    }

    // T-F358: writes the mark on one extracted file - the stream only. It changes the file's
    // modification time (T-F298), so the caller sets the time after it. Best-effort, never throws.
    public static void TryWriteMotw(byte[] mark, string destFilePath, MotwMode mode)
    {
        if (!MotwAppliesTo(destFilePath, mode))
            return;

        try
        {
            File.WriteAllBytes(destFilePath + ":Zone.Identifier", mark);
        }
        catch
        {
            // MOTW propagation is best-effort — never surfaces to caller
        }
    }

    // T-F45, T-F298: the archive's mark, then the entry's own time, as 7-Zip restores it - the
    // mark changes the time, so the time goes last; the commit's moves keep both. T-F358: both
    // before the file's one close. Each file used to be opened three times (content, mark, time),
    // and under an antivirus filter the opens and closes are most of a small file's cost.
    // T-F655: ZIP's and .NET's tar files alike; a null time leaves the file the time of its writing.
    public static void MarkAndSetTime(FileStream file, string destFilePath, DateTime? modifiedUtc, byte[]? mark, MotwMode mode)
    {
        // NTFS keeps a time set through a handle when that handle writes later; a file system that
        // does not (a share) would take the time of the buffered tail written at the close.
        file.Flush();
        if (mark is not null)
            TryWriteMotw(mark, destFilePath, mode);
        if (modifiedUtc is { } utc)
            FileTimes.TrySetFile(file.SafeFileHandle, utc);
    }

    private static bool MotwAppliesTo(string destFilePath, MotwMode mode) =>
        mode == MotwMode.AllFiles
        || (mode == MotwMode.UnsafeExtensionsOnly && _unsafeExtensions.Contains(Path.GetExtension(destFilePath)));

    // T-F94: replaces the old auto-reject-only model. An archive whose declared uncompressed
    // size exceeds MaxCompressionRatio against its compressed size is no longer always rejected —
    // if the destination has room for the declared size, the caller-supplied confirmCallback (if
    // any) decides; if there is not enough room, extraction is blocked regardless of the
    // callback. See DECISIONS.md's T-F94 entry for the full design trace.
    public static async Task<CompressionBombOutcome> EvaluateCompressionBombAsync(
        string archivePath,
        long declaredUncompressedSize,
        long compressedSize,
        long availableFreeSpaceBytes,
        Func<CompressionBombWarning, Task<bool>>? confirmCallback)
    {
        if (compressedSize <= 0 || declaredUncompressedSize <= 0)
            return CompressionBombOutcome.NotABomb;

        if (declaredUncompressedSize / compressedSize <= MaxCompressionRatio)
            return CompressionBombOutcome.NotABomb;

        if (availableFreeSpaceBytes < declaredUncompressedSize)
            return CompressionBombOutcome.InsufficientDiskSpace;

        if (confirmCallback is null)
            return CompressionBombOutcome.UserDeclined;

        bool proceed = await confirmCallback(new CompressionBombWarning
        {
            ArchivePath = archivePath,
            DeclaredUncompressedSize = declaredUncompressedSize,
            CompressedSize = compressedSize
        }).ConfigureAwait(false);

        return proceed ? CompressionBombOutcome.UserConfirmed : CompressionBombOutcome.UserDeclined;
    }

    // T-F94: GetDiskFreeSpaceExW instead of DriveInfo — DriveInfo's constructor throws on UNC
    // paths (\\server\share\...), which this app's destination folder picker can legitimately
    // point at. GetDiskFreeSpaceExW works uniformly for local drive letters and UNC shares.
    // Returns 0 (treated as "no room" by EvaluateCompressionBombAsync) if the call fails —
    // conservative default, consistent with this codebase's security-first posture on the
    // extraction path.
    public static long GetAvailableFreeSpace(string destinationPath)
    {
        try
        {
            // GetDiskFreeSpaceExW requires an existing directory, and the destination may not have been
            // created yet: the nearest folder above it answers. T-F656: not the path's root - a folder on
            // the way may be another volume's (a mount point, a junction) or have a quota of its own.
            // One step per part of the path, so the loop is bounded.
            for (string? folder = Path.GetFullPath(destinationPath); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                string asked = InputPaths.Literal(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar);
                if (GetDiskFreeSpaceExW(asked, out ulong freeBytesAvailable, out _, out _))
                    return checked((long)freeBytesAvailable);
            }
            return 0;
        }
        catch // No free-space figure: 0, which the callers read as no room (conservative, T-F94)
        {
            return 0;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}

internal enum CompressionBombOutcome
{
    NotABomb,
    InsufficientDiskSpace,
    UserDeclined,
    UserConfirmed
}
