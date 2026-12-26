using System.Globalization;
using Archiver.Core.IO;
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
/// <param name="Encrypted">Its data is encrypted.</param>
/// <param name="ModifiedUtc">Its time, or null.</param>
internal readonly record struct ListedEntry(
    long Index, string Name, ListedKind Kind, bool IsLink, long? Size, bool Encrypted, DateTime? ModifiedUtc);

/// <summary>One scanned entry: its index, its name without "./" (a folder ends in '/'), its declared size.</summary>
internal readonly record struct CatalogEntry(long Index, string Name, bool IsFolder, long Size, bool Encrypted, DateTime? ModifiedUtc);

/// <summary>
/// T-F579: what the readers that address entries by index share (the archive helper's, .NET's):
/// the scan's checks, a selection by name, the files as they are written. Steps after the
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
        return new CatalogEntry(e.Index, name, isFolder, isFolder ? 0 : e.Size!.Value, e.Encrypted, e.ModifiedUtc);
    }
}

/// <summary>
/// T-F658: a reader whose files Pakko itself writes, each once, where the commit takes it: .NET's (T-F655)
/// and the archive helper's. tar.exe writes into the quarantine instead.
/// </summary>
internal interface IWritesInPlace
{
    /// <summary>T-F655: what <see cref="ISandboxedArchiveReader.SelectForExtractAsync"/> selected, before any of it is
    /// written: the scan checked every name, so all of it is placed first and <see cref="WriteSelectedAsync"/> follows.</summary>
    IndexedQuarantine SelectedFiles();

    /// <summary>
    /// One pass over the archive that hands each selected file, in archive order, to
    /// <paramref name="write"/>: its number among <see cref="SelectedFiles"/>, its entry, and a copy to call once
    /// with the stream to write - or with null, which reads the data past and checks it all the same.
    /// Damage, and what <paramref name="write"/> throws, end the pass.
    /// </summary>
    Task WriteSelectedAsync(Action<int, CatalogEntry, Action<Stream?>> write, ExtractionPoll? poll, PauseGate? pause, CancellationToken cancellationToken);
}

/// <summary>T-F658: what the readers that write in place do alike, each around its own pass over the archive.</summary>
internal static class InPlaceWrites
{
    /// <summary>One pass over the archive: each of the files' data read in full through the copy it is handed.</summary>
    internal delegate void Pass(int[] files, Action<int, CatalogEntry, Action<Stream?>> write, Action<CatalogEntry, int>? onBytes, PauseGate? pause);

    internal static async Task WriteAsync(int[] files, Pass pass, Action<int, CatalogEntry, Action<Stream?>> write,
        ExtractionPoll? poll, PauseGate? pause, CancellationToken cancellationToken)
    {
        if (files.Length == 0)
            return;
        // Counts only: the pass waits for the gate and stops on the token itself. An archive of empty files
        // has no bytes to go by, so the files are counted.
        WorkMeter? meter = poll is null ? null : new WorkMeter(PausableProgress.For(pause, poll.Progress), null,
            done => poll.TotalBytes > 0
                ? new WorkStep((int)Math.Min(poll.ExtractionEnd, (double)done * poll.ExtractionEnd / poll.TotalBytes), Math.Min(done, poll.TotalBytes), poll.TotalBytes)
                : new WorkStep((int)((double)done * poll.ExtractionEnd / files.Length)),
            cancellationToken);
        await Task.Run(() => pass(files, (n, entry, copy) =>
        {
            write(n, entry, copy);
            if (poll?.TotalBytes == 0)
                meter?.Report(1, entry.Name);
        }, meter is null ? null : (entry, bytes) => meter.Report(bytes, entry.Name), pause), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>For the antivirus scan: every selected file into <paramref name="outDir"/> - Pakko's own folder,
    /// which no sandbox may open - as its index, so no name becomes a path.</summary>
    internal static async Task<ScanQuarantine> ForScanAsync(
        CatalogEntry[] entries, IReadOnlyList<string>? selectedEntryPaths, Func<string> outDir, Pass pass, CancellationToken cancellationToken)
    {
        int[] files = IndexedCatalog.FilesAmong(entries, selectedEntryPaths is { Count: > 0 }
            ? IndexedCatalog.Expand(entries, selectedEntryPaths) : IndexedCatalog.All(entries));
        if (files.Length == 0)
            return new ScanQuarantine(null, [], 0, 0, false);
        string folder;
        try
        {
            folder = outDir();
            await Task.Run(() => pass(files, (_, entry, copy) =>
            {
                string target = Path.Combine(folder, IndexedCatalog.IndexName(entry.Index));
                using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan);
                copy(file);
            }, null, null), cancellationToken).ConfigureAwait(false);
        }
        catch (CoreTextIOException failed)
        {
            return new ScanQuarantine(failed.Text, [], files.Length, files.Length, false);
        }
        catch (UnauthorizedAccessException denied)
        {
            // An antivirus may refuse the file as it is written: this archive's result, not the whole scan's end.
            return new ScanQuarantine(CoreMessages.Detail(denied), [], files.Length, files.Length, false);
        }
        return new ScanQuarantine(null, files.Select(i => new ScanFile(Path.Combine(folder, IndexedCatalog.IndexName(entries[i].Index)), entries[i].Name, entries[i].Size)),
            files.Length, files.Length, false);
    }
}

/// <summary>T-F655: the selection of a reader that writes in place (<see cref="IWritesInPlace"/>), before any
/// of it is written: the files, placed under their entries' names.</summary>
internal sealed class IndexedQuarantine(CatalogEntry[] entries, int[] files, int[] folders) : IQuarantinedEntries
{
    public int ExpectedMoves => files.Length;

    public IEnumerable<QuarantinedFile> Files() => Enumerable.Range(0, files.Length).Select(File);

    /// <summary>The <paramref name="n"/>th of <see cref="Files"/>.</summary>
    public QuarantinedFile File(int n)
    {
        CatalogEntry e = entries[files[n]];
        return new QuarantinedFile(
            string.Empty,
            EntryDiskName.AsPakkoWrites(e.Name).Replace('/', Path.DirectorySeparatorChar),
            EntryDiskName.Renames(e.Name),
            EntryDiskName.Trims(e.Name),
            (e.Size, e.ModifiedUtc));
    }

    // The reader names each entry exactly, so the listing's root is the root on disk.
    public bool HoldsOneRoot() => true;

    public void EnsureNoneMissing()
    {
        // nothing left to count: the pass that wrote the files accounted for every one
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
