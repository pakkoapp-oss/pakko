using Archiver.Core.Models;
using Archiver.Core.Services;

namespace Archiver.App.Core;

/// <summary>
/// T-F107: what the Archive Browser's current folder path means. Archive: a '/'-separated path
/// inside the open archive. RealFileSystem: an absolute Windows folder. ThisPc: the drives list;
/// the path is unused.
/// </summary>
public enum ArchiveBrowseScope
{
    /// <summary>Inside the open archive.</summary>
    Archive,

    /// <summary>A real Windows folder.</summary>
    RealFileSystem,

    /// <summary>The "This PC" drives list.</summary>
    ThisPc,
}

/// <summary>Where Up goes from the current location.</summary>
public enum BrowseUpStep
{
    /// <summary>Nothing: "This PC" is the top.</summary>
    None,

    /// <summary>The parent folder inside the archive.</summary>
    ArchiveParentFolder,

    /// <summary>Back to the archive that holds this nested one (T-F98).</summary>
    PopNestedLevel,

    /// <summary>The real folder that holds the archive (T-F107).</summary>
    ContainingFolder,

    /// <summary>The parent of a real folder.</summary>
    RealParentFolder,

    /// <summary>The "This PC" drives list.</summary>
    ThisPc,
}

/// <summary>T-F319: where the browser goes when an archive that was just opened fails to list.</summary>
public enum BrowseListFailureStep
{
    /// <summary>Leave the browser for the pending list.</summary>
    PendingList,

    /// <summary>Stay in the real folder the archive was opened from.</summary>
    BackToRealFolder,
}

/// <summary>T-F112: the Archive Browser's Up decision, out of the WinUI view model so it is testable.</summary>
public static class BrowseNavigation
{
    /// <summary>
    /// Where Up goes. A nested level's root pops to its parent before the outermost archive's root
    /// climbs into real folders (T-F98 before T-F107).
    /// </summary>
    public static BrowseUpStep DecideUp(ArchiveBrowseScope scope, string currentFolderPath, int nestedDepth, string? archivePath) =>
        scope switch
        {
            ArchiveBrowseScope.Archive when currentFolderPath.Length > 0 => BrowseUpStep.ArchiveParentFolder,
            ArchiveBrowseScope.Archive when nestedDepth > 0 => BrowseUpStep.PopNestedLevel,
            ArchiveBrowseScope.Archive => Path.GetDirectoryName(archivePath) is null ? BrowseUpStep.ThisPc : BrowseUpStep.ContainingFolder,
            ArchiveBrowseScope.RealFileSystem => Path.GetDirectoryName(currentFolderPath) is null ? BrowseUpStep.ThisPc : BrowseUpStep.RealParentFolder,
            _ => BrowseUpStep.None,
        };

    /// <summary>
    /// T-F319: an archive opened from a browsed real folder keeps that folder when its listing
    /// fails. The state is the one from before the open.
    /// </summary>
    public static BrowseListFailureStep DecideListFailure(bool wasBrowsing, ArchiveBrowseScope priorScope) =>
        wasBrowsing && priorScope == ArchiveBrowseScope.RealFileSystem
            ? BrowseListFailureStep.BackToRealFolder
            : BrowseListFailureStep.PendingList;

    /// <summary>
    /// T-F275 step 3c: whether an archive whose listing failed stays open with nothing listed, so
    /// it can be tested against the PAR2 files next to it. Not when Group Policy refused the
    /// format: an administrator's block is not damage, and the App does not open what is blocked.
    /// </summary>
    public static bool KeepsOpenUnlisted(bool hasRecoveryFiles, MessageCode? listingError) =>
        hasRecoveryFiles && listingError is not (MessageCode.FormatBlocked or MessageCode.TarExtractionDisabled);

    /// <summary>
    /// Where a single file goes after the warning about its type (T-F109): a folder named after the open
    /// archive, next to it. T-F660: a nested archive is open as a temporary copy, whose folder goes with it, so
    /// there it is next to the outermost archive, the one the user has. Null when that has no folder.
    /// </summary>
    /// <param name="openArchivePath">The file the browser has open.</param>
    /// <param name="nestedName">The open archive's own name when it is nested; null when it is not.</param>
    /// <param name="outerArchives">The archives a nested one was opened from, the nearest first.</param>
    public static string? FolderBesideArchive(string openArchivePath, string? nestedName, IEnumerable<string?> outerArchives) =>
        Path.GetDirectoryName(outerArchives.LastOrDefault() ?? openArchivePath) is { } folder
            ? Path.Combine(folder, ArchiveNaming.GetFolderName(nestedName ?? openArchivePath))
            : null;
}
