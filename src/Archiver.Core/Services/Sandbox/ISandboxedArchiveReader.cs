using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Text;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F470: the one handler through which every list, extract, test and antivirus scan of a
/// tar-family archive reads it. One session reads one archive for one operation, inside its own
/// sandbox, in the order <see cref="ScanAsync(CancellationToken)"/>, a select, an extract. The callers - placement,
/// the compression-bomb gate, staging and commit, MOTW, the antivirus scan of the files - never
/// see how the backend names or writes entries.
/// </summary>
internal interface ISandboxedArchiveReader : IDisposable
{
    /// <summary>
    /// Opens the backend this process reads with, on the archive. T-F579: with <see cref="ReaderChoice.InProcess"/>,
    /// .NET first, for tar, tar.gz and tar.zst (<see cref="DotNetTarReader"/>); T-F622: and for tar.xz, tar.bz2,
    /// tar.lzma, tar.lz and tar.Z where the archive helper decompresses them in its sandbox. An archive .NET
    /// leaves goes to the archive helper when <see cref="ReaderChoice.Helper"/> is given, or <see cref="ReaderChoice.Gate"/>
    /// chose it, and it reads the archive's format; tar.exe otherwise. The one place the gate's decision is
    /// asked for, once: before .NET for the codecs the helper decompresses, otherwise only once .NET left the
    /// archive (tar, tar.gz and tar.zst never start the helper while .NET reads them). <see cref="ReaderChoice.InProcess"/> gives what those
    /// backends read: one that cannot read the codec .NET left (a tar.zst on Windows 10) is never
    /// started, and the archive is refused with the reason the format policy gave before T-F579.
    /// T-F524: an extraction passes its <paramref name="destination"/>, and tar.exe's quarantine goes next to
    /// it where <see cref="QuarantineLocation"/> allows (.NET's work folder: next to it always).
    /// T-F610: a Test passes <paramref name="test"/>, and .NET reads the files in its first pass, keeping its
    /// catalog: the archive is read once. Other backends ignore it.
    /// T-F614: a List passes <paramref name="listing"/>, and .NET keeps the rows of its first pass up to a
    /// budget, so a List of an archive within it reads it once. Other backends ignore it.
    /// </summary>
    static async Task<ISandboxedArchiveReader> OpenAsync(
        string archivePath, bool needsOutputDir, ReaderChoice readWith, CancellationToken cancellationToken, string? destination = null,
        DotNetTarReader.TestPass? test = null, bool listing = false)
    {
        DotNetTarReader.FirstPassKeeps keeps = FirstPassKeepsFor(needsOutputDir, test, listing);
        CoreText? damage = null;
        HelperSetup? helper = readWith.Helper;
        bool helperDecided = helper is not null || readWith.Gate is null;
        if (readWith.InProcess is { } inProcess)
        {
            ArchiveFormat format = ArchiveFormatDetector.Detect(archivePath);
            // T-F622: the codecs .NET lacks are decompressed by the helper, so the gate decides first for them.
            if (!helperDecided && DotNetTarReader.DecompressedInSandbox(format))
            {
                helper = await readWith.Gate!.HelperAsync(cancellationToken).ConfigureAwait(false);
                helperDecided = true;
            }
            DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
                    archivePath, format, destination ?? Path.GetTempPath(), keeps, cancellationToken, new DotNetTarReader.OpenExtras(Test: test, Helper: helper))
                .ConfigureAwait(false);
            if (opening.Reader is { } reader)
                return reader;
            damage = opening.Damage;
            TarCapabilities others = await inProcess().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (ArchiveFormatPolicy.RefusalWithoutDotNet(format, others) is { } refusal)
                throw new CoreTextIOException(refusal);
        }
        if (!helperDecided)
            helper = await readWith.Gate!.HelperAsync(cancellationToken).ConfigureAwait(false);
        string? nearFolder = destination is null || !OperatingSystem.IsWindows() || QuarantineLocation.VolumesKeptInTemp is not { } keptInTemp
            ? null
            : QuarantineLocation.NearDestination(destination, keptInTemp);
        try
        {
            return helper is null
                ? await TarExeReader.OpenAsync(archivePath, needsOutputDir, readWith.OutputEncoding, cancellationToken, nearFolder).ConfigureAwait(false)
                : await HelperReader.OpenAsync(archivePath, needsOutputDir, readWith.OutputEncoding, helper, cancellationToken, nearFolder).ConfigureAwait(false);
        }
        catch (TarSignatureVerificationException) when (damage is not null)
        {
            // T-F579: .NET could not parse the archive and no other backend can read it: its damage is the answer.
            throw new CoreTextIOException(damage);
        }
    }

    // T-F614: what .NET's first pass keeps for the operation that opens: an extraction its catalog, a List
    // its rows; a Test keeps its own pass. A List's open with another purpose is the caller's mistake.
    private static DotNetTarReader.FirstPassKeeps FirstPassKeepsFor(bool needsOutputDir, DotNetTarReader.TestPass? test, bool listing)
    {
        if (listing && (needsOutputDir || test is not null))
            throw new ArgumentException("A List's open keeps rows, never an extraction's catalog or a Test's pass.", nameof(listing));
        if (needsOutputDir)
            return DotNetTarReader.FirstPassKeeps.Catalog;
        return listing ? DotNetTarReader.FirstPassKeeps.ListRows : DotNetTarReader.FirstPassKeeps.Nothing;
    }

    /// <summary>
    /// The entries for browsing, each passed to <paramref name="onEntry"/> as it is read (T-F540): an
    /// unsafe name or a link lists, as before; only extraction refuses it.
    /// </summary>
    Task<ArchiveListSummary> ListAsync(Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken);

    /// <summary>The whole archive, checked: throws <see cref="TarSandboxedService.TarArchiveRejectedException"/> on an unsafe entry.</summary>
    Task<ReaderCatalog> ScanAsync(CancellationToken cancellationToken) => ScanAsync(sendsNamesBack: false, cancellationToken);

    /// <summary>
    /// <see cref="ScanAsync(CancellationToken)"/>; T-F550: <paramref name="sendsNamesBack"/> when a selection
    /// will be sent to tar.exe, so the listing keeps the lines T-F465's check reads instead of a second "-t".
    /// </summary>
    Task<ReaderCatalog> ScanAsync(bool sendsNamesBack, CancellationToken cancellationToken);

    /// <summary>Resolves a selection and a filter against the scanned entries, for <see cref="ExtractAsync"/>.</summary>
    Task<SelectionOutcome> SelectForExtractAsync(
        IReadOnlyList<string>? selectedEntryPaths, Func<string, bool, bool>? entryFilter, CancellationToken cancellationToken);

    /// <summary>Extracts the selection into the quarantine; copies not extracted are reported into <paramref name="skippedFiles"/>.
    /// T-F655, T-F658: only tar.exe's; the other readers' files Pakko itself writes where the commit takes
    /// them (<see cref="IWritesInPlace"/>).</summary>
    Task<IQuarantinedEntries> ExtractAsync(ExtractionPoll? poll, List<SkippedFile> skippedFiles, CancellationToken cancellationToken);

    /// <summary>Extracts a selection (or everything) into the quarantine for the antivirus scan.</summary>
    Task<ScanQuarantine> ExtractForScanAsync(IReadOnlyList<string>? selectedEntryPaths, CancellationToken cancellationToken);

    /// <summary>After the main pass is scanned: the first of several same-named copies, for the scan too (T-F171).</summary>
    Task<FirstCopiesForScan> ExtractFirstCopiesForScanAsync(CancellationToken cancellationToken);

    /// <summary>Scans, then reads every entry the filter passes without writing it. T-F583: a reader that
    /// reads the bytes itself awaits <paramref name="pause"/> between chunks and says so in its reports
    /// (<see cref="IO.PausableProgress"/>); tar.exe and the helper ignore it.</summary>
    Task<TestOutcome> TestAsync(IProgress<ProgressReport>? progress, Func<string, bool, bool>? entryFilter, PauseGate? pause, CancellationToken cancellationToken);
}

/// <summary>T-F470: the archive helper a process reads with, and its probe's <c>support_*</c> results by name.</summary>
internal sealed record HelperSetup(string HelperPath, IReadOnlyDictionary<string, int?> Capabilities);

/// <summary>
/// What <see cref="ISandboxedArchiveReader.OpenAsync"/> may read an archive with: tar.exe's output
/// encoding (tests), what the backends .NET leaves an archive to read (null: no .NET first), the
/// archive helper given, or the gate that chooses it.
/// </summary>
internal sealed record ReaderChoice(
    Encoding? OutputEncoding, Func<Task<TarCapabilities>>? InProcess, HelperSetup? Helper = null, ArchiveintGate? Gate = null);

/// <summary>What placement and the compression-bomb gate need from a scan.</summary>
/// <param name="TotalDeclaredSize">Every file entry's declared size (T-F94).</param>
/// <param name="RootNames">Entry names as they land, folders included, for the root-shape decision.</param>
/// <param name="FileEntryNames">Every file entry's name, repeats included, for the trimmed twins (T-F419).</param>
/// <param name="ComposedTwins">File names, as Pakko writes them, two entries share only because the
/// reader composed two stored forms into one (T-F620, T-F622): each reader names its own, null for none.</param>
internal sealed record ReaderCatalog(
    long TotalDeclaredSize, IEnumerable<string> RootNames, IEnumerable<string> FileEntryNames, IReadOnlyList<string>? ComposedTwins = null);

internal enum SelectionKind
{
    /// <summary>Entries to extract.</summary>
    Entries,

    /// <summary>A selection naming no entry: nothing is extracted, as in ZIP.</summary>
    EmptySelection,

    /// <summary>A filter that passed no entry (T-F410).</summary>
    NothingPassesFilter,
}

/// <summary>A resolved selection: its declared bytes and file count drive progress (T-F142).</summary>
internal sealed record SelectionOutcome(SelectionKind Kind, long DeclaredBytes, int FileCount);

/// <summary>Byte progress while tar.exe writes the quarantine (T-F142), or Pakko the files (T-F655, T-F658).</summary>
internal sealed record ExtractionPoll(IProgress<ProgressReport> Progress, long TotalBytes, int ExtractionEnd);

/// <summary>One quarantined file and the path it lands at, relative to the archive root, before any root strip.</summary>
/// <param name="Path">The file in the quarantine; empty for a file Pakko has not written yet (T-F655, T-F658).</param>
/// <param name="RelativePath">Its path below the archive root, OS separators.</param>
/// <param name="Renamed">Its entry's name is one Windows writes as another (EntryDiskName).</param>
/// <param name="Trimmed">Its entry's name is one Windows trims (EntryDiskName).</param>
/// <param name="Listed">T-F655: for a file not written yet, the size and time the archive gives it.</param>
internal sealed record QuarantinedFile(string Path, string RelativePath, bool Renamed, bool Trimmed, (long Size, DateTime? ModifiedUtc)? Listed = null);

/// <summary>Where folder entries go: the staging folder, the destination it stands for, and the root strip.</summary>
internal sealed record FolderPlacement(ExtractionStaging Staging, string ActualDest, bool StripRootPrefix);

/// <summary>What an extraction left in the quarantine.</summary>
internal interface IQuarantinedEntries
{
    /// <summary>How many files <see cref="Files"/> yields at most, for the move phase's progress.</summary>
    int ExpectedMoves { get; }

    /// <summary>The files to move out, in the order they claim names (first copies first, T-F171).</summary>
    IEnumerable<QuarantinedFile> Files();

    /// <summary>T-F453: whether what was written has one top-level name, as the listing that chose to
    /// drop the root said; false when two true roots were listed as one.</summary>
    bool HoldsOneRoot();

    /// <summary>T-F462: throws when a file entry reached neither the quarantine nor a report.</summary>
    void EnsureNoneMissing();

    /// <summary>T-F298: records each folder entry's time before the move phase changes it.</summary>
    void RecordFolderTimesInto(FolderPlacement placement);

    /// <summary>T-F197, T-F575: each folder entry's path relative to the destination, never the
    /// stripped root; claimed before the files are placed and created in staging after they moved.</summary>
    IEnumerable<string> FolderEntryPaths(FolderPlacement placement);
}

/// <summary>What the main pass of an extraction for the antivirus scan left in the quarantine.</summary>
/// <param name="Failure">Why the main pass failed, or null.</param>
/// <param name="Files">The main pass's files and the entry names they are scanned under.</param>
/// <param name="TotalEntries">Files to scan, first copies included, for progress.</param>
/// <param name="ExpectedFiles">Files the scan must account for (T-F462).</param>
/// <param name="HasFirstCopies">Same-named copies wait for <see cref="ISandboxedArchiveReader.ExtractFirstCopiesForScanAsync"/>.</param>
internal sealed record ScanQuarantine(CoreText? Failure, IEnumerable<ScanFile> Files, int TotalEntries, int ExpectedFiles, bool HasFirstCopies);

/// <summary>A quarantined file for the antivirus scan, and the entry name a finding names (T-F470: not the file's own name).</summary>
/// <param name="Path">Where it is.</param>
/// <param name="Name">The entry's name.</param>
/// <param name="Size">The size it was written with (T-F658), or null when tar.exe wrote it: its files were compared already.</param>
internal sealed record ScanFile(string Path, string Name, long? Size = null);

/// <summary>The first-copy pass for the antivirus scan (T-F171).</summary>
/// <param name="Files">Its files and the entry names they are scanned under.</param>
/// <param name="Failure">Why it failed, or null.</param>
/// <param name="CreditedCopies">After the scan: the first copies that may count beside the main pass's files (T-F462).</param>
internal sealed record FirstCopiesForScan(IEnumerable<ScanFile> Files, CoreText? Failure, Func<int> CreditedCopies);

/// <summary>A test's result: why it failed, or null; the bytes read; whether the filter passed nothing (T-F410);
/// T-F579: whether the backend checked what the files hold beyond what <see cref="TarTestCoverage"/> says of the format.</summary>
/// <summary><paramref name="ContentsChecked"/>: true when the reader compared every check of the data, false
/// when it knows it did not (T-F587), null when it cannot tell and the format decides
/// (<see cref="TarTestCoverage"/>).</summary>
internal sealed record TestOutcome(CoreText? Failure, long DeclaredSize, bool NothingRead, bool? ContentsChecked = null);
