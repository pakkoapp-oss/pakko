using System.Globalization;
using Archiver.Core.Models;
using static Archiver.Core.Services.TarSandboxedService;

namespace Archiver.Core.Services.Sandbox;

/// <summary>What one listed entry is, as the scan judges it (T-F579: the archive helper's and .NET's readers alike).</summary>
internal enum ListedKind
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A folder.</summary>
    Folder,

    /// <summary>Anything else: a device, a FIFO, a socket.</summary>
    Other,
}

/// <summary>
/// T-F579: one entry as a reader that addresses entries by index lists it, before the scan judges it.
/// </summary>
/// <param name="Index">Its index in the archive.</param>
/// <param name="Name">Its name exactly as stored, "./" and a folder's '/' included.</param>
/// <param name="Kind">What it is.</param>
/// <param name="IsLink">A symbolic or a hard link.</param>
/// <param name="Size">A file's declared size; null when the listing gave none.</param>
/// <param name="Sparse">Stored sparse: its data is not its declared size.</param>
/// <param name="Encrypted">Its data is encrypted.</param>
/// <param name="ModifiedUtc">Its time, or null.</param>
internal readonly record struct ListedEntry(
    long Index, string Name, ListedKind Kind, bool IsLink, long? Size, bool Sparse, bool Encrypted, DateTime? ModifiedUtc);

/// <summary>One scanned entry: its index, its name without "./" (a folder ends in '/'), its declared size.</summary>
internal readonly record struct CatalogEntry(long Index, string Name, bool IsFolder, long Size, bool Sparse, bool Encrypted, DateTime? ModifiedUtc);

/// <summary>
/// T-F579: what the readers that address entries by index share (the archive helper's, .NET's):
/// the scan's checks, a selection by name, the quarantine of files named by index. Steps after the
/// scan hold positions in the catalog, never copies of its entries (T-F542).
/// </summary>
internal static class IndexedCatalog
{
    // tar.exe's scan rules (T-F49, T-F420), and a name with an unpaired surrogate: no file name a
    // reader of it can rely on (tar.exe's listing could never carry one).
    internal static bool IsUnsafeName(string rawName) => IsDangerousEntryName(rawName) || InputPaths.HoldsHalfCharacter(rawName);

    internal static int[] All(CatalogEntry[] entries) => [.. Enumerable.Range(0, entries.Length)];

    internal static int[] FilesAmong(CatalogEntry[] entries, int[] positions) => [.. positions.Where(i => !entries[i].IsFolder)];

    internal static long SizeOf(CatalogEntry[] entries, int[] positions) => positions.Sum(i => entries[i].Size);

    // ExpandSelection's rule (T-F05) by name: an entry named as requested, and everything below it.
    internal static int[] Expand(CatalogEntry[] entries, IReadOnlyList<string> requested)
    {
        bool[] picked = new bool[entries.Length];
        foreach (string path in requested)
        {
            string exact = path.TrimEnd('/');
            string folder = exact + "/";
            for (int i = 0; i < entries.Length; i++)
                picked[i] |= entries[i].Name.TrimEnd('/') == exact || entries[i].Name.StartsWith(folder, StringComparison.Ordinal);
        }
        return [.. Enumerable.Range(0, entries.Length).Where(i => picked[i])];
    }

    internal static string IndexName(long index) => index.ToString(CultureInfo.InvariantCulture);

    // The position among count increasing indices (indexAt) of the one an out\ file name spells; -1 if none.
    internal static int Find(int count, Func<int, long> indexAt, string indexName)
    {
        if (!long.TryParse(indexName, NumberStyles.None, CultureInfo.InvariantCulture, out long index) || IndexName(index) != indexName)
            return -1;
        int low = 0;
        int high = count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            long found = indexAt(middle);
            if (found == index)
                return middle;
            if (found < index)
                low = middle + 1;
            else
                high = middle - 1;
        }
        return -1;
    }
}

/// <summary>
/// T-F542: the scan's checks as the entries arrive, refused in the order a whole listing was: an
/// unsafe name among all of them first, an alias of another name next, then the first entry the
/// scan does not take. The listing's own names are held only until Finish, for the alias check.
/// T-F579: one owner for the archive helper's reader and .NET's.
/// </summary>
internal sealed class CatalogScanChecks(bool refuseEncrypted)
{
    private List<CatalogEntry> _entries = [];
    private List<string> _rawNames = [];
    private string? _firstUnsafe;
    private Exception? _firstRefusal;

    /// <summary>Takes one listed entry; returns it as the catalog keeps it, or null when it keeps none.</summary>
    public CatalogEntry? Take(ListedEntry e)
    {
        _rawNames.Add(e.Name);
        if (_firstUnsafe is null && IndexedCatalog.IsUnsafeName(e.Name))
            _firstUnsafe = e.Name;
        if (_firstRefusal is not null || Checked(e, refuseEncrypted, out _firstRefusal) is not { } entry)
            return null;
        _entries.Add(entry);
        return entry;
    }

    public void Restart()
    {
        _entries.Clear();
        _rawNames.Clear();
        _firstUnsafe = null;
        _firstRefusal = null;
    }

    public CatalogEntry[] Finish()
    {
        string? unsafeName = _firstUnsafe ?? EntryDiskName.ShortNameAliasOfAnother(_rawNames);
        if (unsafeName != null)
            throw new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarUnsafeEntryPath, unsafeName));
        if (_firstRefusal is { } refusal)
            throw refusal;
        CatalogEntry[] entries = [.. _entries];
        // Let go of the growing lists at once, not when whatever still holds these checks does.
        _entries = [];
        _rawNames = [];
        return entries;
    }

    // One listed entry as the scan takes it; null for the archive's root itself, or with the refusal
    // the entry earns (not thrown: the scan's other checks come first).
    private static CatalogEntry? Checked(ListedEntry e, bool refuseEncrypted, out Exception? refusal)
    {
        refusal = null;
        if (e.IsLink || e.Kind == ListedKind.Other)
        {
            refusal = new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarSpecialEntry));
            return null;
        }
        if (refuseEncrypted && e.Encrypted)
        {
            refusal = new CoreTextIOException(CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported));
            return null;
        }
        bool isFolder = e.Kind == ListedKind.Folder;
        string name = EntryDiskName.StripLeadingDotSlash(e.Name);
        // T-F455: a folder stored without its '/' is still a folder.
        if (isFolder && !name.EndsWith('/'))
            name += "/";
        if (name.TrimEnd('/').Length == 0)
            return null;
        if (!isFolder && e.Size is null)
        {
            refusal = new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarListingInconsistent));
            return null;
        }
        return new CatalogEntry(e.Index, name, isFolder, isFolder ? 0 : e.Size!.Value, e.Sparse, e.Encrypted, e.ModifiedUtc);
    }
}

/// <summary>
/// The byte progress of an extraction names the file under way by its index; the user sees the
/// entry's name, found among the files by that index (T-F542: no table of names).
/// </summary>
internal sealed class IndexedProgress(IProgress<ProgressReport> inner, CatalogEntry[] entries, int[] files) : IProgress<ProgressReport>
{
    public void Report(ProgressReport value) =>
        inner.Report(new ProgressReport
        {
            Percent = value.Percent,
            BytesTransferred = value.BytesTransferred,
            TotalBytes = value.TotalBytes,
            Phase = value.Phase,
            CanPause = value.CanPause,
            CurrentFile = value.CurrentFile is { } f ? NameOf(f) : null,
        });

    private string? NameOf(string indexName) =>
        IndexedCatalog.Find(files.Length, at => entries[files[at]].Index, indexName) is int at and >= 0 ? entries[files[at]].Name : null;
}

/// <summary>What an extraction left in out\: the files by index, placed under their entries' names. T-F655: a
/// null <paramref name="outDir"/> is .NET's selection before any of it is written.</summary>
internal sealed class IndexedQuarantine(string? outDir, CatalogEntry[] entries, int[] files, int[] folders) : IQuarantinedEntries
{
    public int ExpectedMoves => files.Length;

    public IEnumerable<QuarantinedFile> Files() => Enumerable.Range(0, files.Length).Select(File);

    /// <summary>The <paramref name="n"/>th of <see cref="Files"/>.</summary>
    public QuarantinedFile File(int n)
    {
        CatalogEntry e = entries[files[n]];
        return new QuarantinedFile(
            outDir is null ? string.Empty : Path.Combine(outDir, IndexedCatalog.IndexName(e.Index)),
            EntryDiskName.AsPakkoWrites(e.Name).Replace('/', Path.DirectorySeparatorChar),
            EntryDiskName.Renames(e.Name),
            EntryDiskName.Trims(e.Name),
            outDir is null ? (e.Size, e.ModifiedUtc) : null);
    }

    // The reader names each entry exactly, so the listing's root is the root on disk.
    public bool HoldsOneRoot() => true;

    // Every file was checked present in out\ before this quarantine was made.
    public void EnsureNoneMissing()
    {
        // nothing left to count: the reader accounted for every file in out\
    }

    public void RecordFolderTimesInto(FolderPlacement placement)
    {
        foreach (CatalogEntry folder in folders.Select(i => entries[i]))
        {
            if (folder.ModifiedUtc is { } utc && Placed(folder.Name, placement.StripRootPrefix) is { } relative)
                placement.Staging.RecordFolderTime(relative, utc);
        }
    }

    public IEnumerable<string> FolderEntryPaths(FolderPlacement placement)
    {
        foreach (CatalogEntry folder in folders.Select(i => entries[i]))
        {
            if (Placed(folder.Name, placement.StripRootPrefix) is { Length: > 0 } relative)
                yield return relative;
        }
    }

    // Where a folder entry lands below the destination; "" is the stripped root.
    private static string? Placed(string name, bool stripRootPrefix)
    {
        string relative = EntryDiskName.AsPakkoWrites(name).Replace('/', Path.DirectorySeparatorChar);
        if (!stripRootPrefix)
            return relative;
        int sep = relative.IndexOf(Path.DirectorySeparatorChar);
        return sep < 0 ? string.Empty : relative[(sep + 1)..];
    }
}
