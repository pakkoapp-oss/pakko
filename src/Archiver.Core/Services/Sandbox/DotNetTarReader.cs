using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Text;
using static Archiver.Core.Services.TarSandboxedService;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F579: tar, tar.gz and tar.zst read in Pakko's process through System.Formats.Tar, as ZIP is
/// (the user's choice, 2026-12-05); T-F622: and the tar inside tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z,
/// which the archive helper decompresses in its sandbox (<see cref="HelperDecompression"/>). The scan's checks are the archive helper's
/// (<see cref="CatalogScanChecks"/>), and the first pass makes them all before anything is written; T-F655:
/// an extraction then hands each file to TarSandboxedService, which writes it where the commit takes it,
/// and only the antivirus scan writes files by their index into a work folder.
/// The archive is held open against writes for the whole session, and every pass after the first
/// must list the same entries (a digest of each entry's index, type, names and size).
/// The first pass, in <see cref="TryOpenAsync"/>, decides whether .NET reads the archive at all: a
/// name .NET cannot decode exactly, a header it ignores, a sparse entry, a zstd window above
/// 2^<see cref="ZstdFrames.MaxWindowLog2"/> or anything it cannot parse leave the archive to the archive helper
/// or tar.exe, which then read it from the start.
/// </summary>
internal sealed class DotNetTarReader : ISandboxedArchiveReader
{
    private const int CopyBufferSize = 1 << 20;
    private const string ScanFirst = "ScanAsync comes first.";
    private const string Utf8Charset = "ISO-IR 10646 2000 UTF-8";
    private static readonly HashSet<string> HarmlessGlobalKeys = ["comment", "mtime", "atime", "ctime"];

    private readonly FileStream _archive;
    private readonly ArchiveFormat _codec;
    private readonly SandboxDecompressor? _sandbox;
    private readonly string _workNear;
    private readonly byte[] _digest;
    private readonly long _count;
    private CatalogScanChecks? _firstChecks;
    private readonly TestOutcome? _tested;
    private readonly WholeStreamCrc? _testedWhole;
    private List<ArchiveEntryInfo>? _rows;
    private CatalogEntry[]? _entries;
    private int[]? _selected;
    private WorkRoot? _work;

    private DotNetTarReader(
        FileStream archive, (ArchiveFormat Codec, SandboxDecompressor? Sandbox) decoding, string workNear, FirstPass pass, CatalogScanChecks? firstChecks)
    {
        _archive = archive;
        (_codec, _sandbox) = decoding;
        _workNear = workNear;
        _digest = pass.Digest;
        _count = pass.Count;
        _firstChecks = firstChecks;
        _tested = pass.Tested;
        _testedWhole = pass.Whole;
        _rows = pass.Rows;
    }

    /// <summary>T-F614: whether the first pass kept a List's rows, not yet listed.</summary>
    internal bool KeepsRows => _rows is not null;

    /// <summary>T-F610: how many times the archive was read from its start, the first pass included.</summary>
    internal int Passes { get; private set; } = 1;

    /// <summary>T-F656: how many times the sandbox decompressed the archive; 0 for a codec .NET has.</summary>
    internal int Decompressions => _sandbox?.Runs ?? 0;

    /// <summary>What the first pass found: a reader, or why .NET leaves the archive to another backend.</summary>
    /// <param name="Reader">The reader, when .NET reads the archive.</param>
    /// <param name="Damage">When .NET could not parse it: what failed, for when no other backend can read it.</param>
    internal sealed record Opening(DotNetTarReader? Reader, CoreText? Damage);

    /// <summary>Whether <paramref name="format"/>, read from the bytes, is one .NET may read.</summary>
    internal static bool Reads(ArchiveFormat format) => format is ArchiveFormat.Tar or ArchiveFormat.GZip or ArchiveFormat.Zstd;

    /// <summary>
    /// T-F622: whether .NET reads the tar inside <paramref name="format"/> only once the archive helper
    /// decompressed it in its sandbox (<see cref="HelperDecompression"/>): xz, bzip2, LZMA, lzip and .Z,
    /// whose codecs .NET lacks and Pakko never runs in-process.
    /// </summary>
    internal static bool DecompressedInSandbox(ArchiveFormat format) =>
        format is ArchiveFormat.Xz or ArchiveFormat.Bz2 or ArchiveFormat.Lzma or ArchiveFormat.Lzip or ArchiveFormat.Compress;

    /// <summary>What the open's first pass keeps for the operation that follows it.</summary>
    internal enum FirstPassKeeps
    {
        /// <summary>Nothing: a later pass reads what the operation needs.</summary>
        Nothing,

        /// <summary>The scan's checks, for the scan an extraction runs next.</summary>
        Catalog,

        /// <summary>T-F614: a List's rows, up to <see cref="OpenLimits.ListedRows"/> of them.</summary>
        ListRows,
    }

    /// <summary>T-F614: how many rows, and name characters in them, a List's first pass keeps at most.</summary>
    internal const int ListRowsKept = 65_536;

    /// <inheritdoc cref="ListRowsKept"/>
    internal const long ListNameCharsKept = 4L << 20;

    /// <summary>The open's bounds: the archive's (<see cref="ArchiveLimits"/>), and the rows a List keeps (T-F614).</summary>
    /// <summary>What an opening may also be given.</summary>
    /// <param name="Test">T-F610: the same pass reads every file's data as a Test does, so a Test reads the
    /// archive once; the catalog is kept, and <see cref="TestAsync"/> answers from the pass.</param>
    /// <param name="Limits">The pass's bounds; <see cref="OpenLimits.Default"/> when null.</param>
    /// <param name="Helper">T-F622: decompresses the formats <see cref="DecompressedInSandbox"/> names, in its
    /// sandbox; without it .NET leaves them.</param>
    internal sealed record OpenExtras(TestPass? Test = null, OpenLimits? Limits = null, HelperSetup? Helper = null);

    internal sealed record OpenLimits(int Entries, long NameChars, int ListedRows, long ListedNameChars)
    {
        public static OpenLimits Default { get; } = new OpenLimits(ArchiveLimits.MaxEntries, ArchiveLimits.MaxCatalogNameChars, ListRowsKept, ListNameCharsKept);
    }

    /// <summary>
    /// Opens the archive against writes and walks it once without its data. <paramref name="keeps"/>
    /// keeps the scan's checks of this pass for the scan an extraction runs next, or a List's rows (T-F614);
    /// a Test keeps its catalog (T-F610).
    /// <paramref name="workNear"/> is where the work folder of an antivirus scan goes.
    /// <paramref name="extras"/>: see <see cref="OpenExtras"/>.
    /// </summary>
    internal static async Task<Opening> TryOpenAsync(
        string archivePath, ArchiveFormat format, string workNear, FirstPassKeeps keeps, CancellationToken cancellationToken,
        OpenExtras? extras = null)
    {
        (TestPass? test, OpenLimits? limits, HelperSetup? helper) = extras ?? new OpenExtras();
        OpenLimits bounds = limits ?? OpenLimits.Default;
        if (format is ArchiveFormat.GZip or ArchiveFormat.Zstd && !BareGzip.HoldsTarOrCpio(archivePath))
            return new Opening(null, null);
        SandboxDecompressor? sandbox = null;
        // T-F656: only an extraction and an antivirus scan read the archive a second time, for its files.
        string? copyNear = keeps == FirstPassKeeps.Catalog && test is null ? workNear : null;
        if (!Reads(format)
            && (helper is null || (sandbox = await SandboxDecompressor.TryCreateAsync(archivePath, format, helper, copyNear, cancellationToken).ConfigureAwait(false)) is null))
            return new Opening(null, null);
        FileStream? archive = null;
        try
        {
            archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            FileStream opened = archive;
            CatalogScanChecks? checks = keeps == FirstPassKeeps.Catalog || test is not null ? new CatalogScanChecks(refuseEncrypted: true) : null;
            ListedRows? rows = keeps == FirstPassKeeps.ListRows && test is null ? new ListedRows(bounds.ListedRows, bounds.ListedNameChars) : null;
            FirstPass pass = await Task.Run(() => First(opened, (format, sandbox), (checks, test, rows), bounds, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            if (pass.Parsed)
                return new Opening(new DotNetTarReader(archive, (format, sandbox), workNear, pass, checks), null);
            await DisposeOpeningAsync(archive, sandbox).ConfigureAwait(false);
            return new Opening(null, pass.Damage);
        }
        catch
        {
            await DisposeOpeningAsync(archive, sandbox).ConfigureAwait(false);
            throw;
        }
    }

    // What an opening that ends without a reader holds.
    private static async Task DisposeOpeningAsync(FileStream? archive, SandboxDecompressor? sandbox)
    {
        if (archive is not null)
            await archive.DisposeAsync().ConfigureAwait(false);
        sandbox?.Dispose();
    }

    public void Dispose()
    {
        _archive.Dispose();
        _sandbox?.Dispose();
        _work?.Dispose();
    }

    // --- The first pass ---

    /// <summary>What a Test reads in the first pass (T-F610): its progress, its filter (T-F410), its pause.</summary>
    internal sealed record TestPass(IProgress<ProgressReport>? Progress, Func<string, bool, bool>? EntryFilter, PauseGate? Pause);

    private readonly record struct FirstPass(
        bool Parsed, CoreText? Damage, byte[] Digest, long Count, TestOutcome? Tested = null, WholeStreamCrc? Whole = null,
        List<ArchiveEntryInfo>? Rows = null);

    private static FirstPass First(
        FileStream archive, (ArchiveFormat Codec, SandboxDecompressor? Sandbox) decoding, (CatalogScanChecks? Checks, TestPass? Test, ListedRows? Rows) keep,
        OpenLimits bounds, CancellationToken cancellationToken)
    {
        (ArchiveFormat codec, SandboxDecompressor? sandbox) = decoding;
        (CatalogScanChecks? checks, TestPass? test, ListedRows? rows) = keep;
        (int entryLimit, long nameCharLimit) = (bounds.Entries, bounds.NameChars);
        long nameChars = 0;
        long index = 0;
        using var digest = new EntryDigest();
        WholeStreamCrc? whole = test is not null && codec == ArchiveFormat.GZip ? new WholeStreamCrc() : null;
        // T-F622: a stream the sandbox decompresses ends only when the helper ends: disposing it ends the
        // helper, here once the pass is done or .NET declines the archive.
        using Stream decompressed = sandbox is null ? Decompressed(archive, codec) : sandbox.Open(cancellationToken);
        FirstPassTest? testing = test is null ? null : new FirstPassTest(test, archive.Length, ReadSoFar(decompressed, archive));
        Stream observed = whole is null ? decompressed : whole.Over(decompressed);
        // T-F610: zlib checks each member's CRC-32 and size as it ends; such damage is final here too,
        // not a header another backend may read (libarchive checks no gzip CRC and would pass it).
        using Stream data = codec == ArchiveFormat.GZip ? new FinalDamage(observed) : observed;
        try
        {
            using var reader = new TarReader(data, leaveOpen: true);
            while (NextHeader(reader) is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The limit first: the entry past it is never kept (ArchiveHelperOutput's order).
                if (index >= entryLimit)
                    throw ArchiveLimits.TooManyEntries(entryLimit);
                nameChars = ArchiveLimits.CountName(nameChars, entry.Name.Length + entry.LinkName.Length, nameCharLimit);
                // A decline anywhere wins over a refusal: names .NET may have decoded wrongly are not judged.
                if (IsForeign(entry))
                {
                    ReadCodecToEnd(data, codec, cancellationToken);
                    return new FirstPass(false, null, [], 0);
                }
                digest.Add(index, entry);
                rows?.Add(entry);
                if (checks is not null && Listed(index, entry) is { } listed && checks.Take(listed) is { } taken)
                    testing?.Read(entry, taken, cancellationToken);
                index++;
            }
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            // Headers .NET could not parse: another backend may read them.
            ReadCodecToEnd(data, codec, cancellationToken);
            return new FirstPass(false, CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), [], 0);
        }
        // Past the archive's end: a gzip CRC, a zstd checksum. libarchive checks no gzip CRC (measured,
        // DECISIONS T-F579 step A), so damage found here is final, never left to it. (A cut tar fails
        // above: TarReader's seek past the file's end throws.)
        EnsureWhole(data, cancellationToken);
        return new FirstPass(true, null, digest.Finish(), index, testing?.Outcome(), whole, rows?.Kept);
    }

    // How far into the archive file the pass has read: the helper's position where it decompresses (T-F622).
    private static Func<long> ReadSoFar(Stream decompressed, FileStream archive) =>
        decompressed is HelperDecompression fromSandbox ? () => fromSandbox.CompressedPosition : () => archive.Position;

    // T-F614: a List's rows from the first pass, up to a fixed budget; past it they are dropped and the
    // listing reads the archive again, so what is kept never grows with the archive.
    private sealed class ListedRows(int maxRows, long maxNameChars)
    {
        private long _nameChars;

        public List<ArchiveEntryInfo>? Kept { get; private set; } = [];

        public void Add(TarEntry entry)
        {
            if (Kept is null || Row(entry) is not { } row)
                return;
            _nameChars += row.Path.Length;
            if (Kept.Count >= maxRows || _nameChars > maxNameChars)
                Kept = null;
            else
                Kept.Add(row);
        }
    }

    // T-F610: a Test's reading inside the first pass: each file the filter passes read in full and held
    // to its declared size (Copy), every name asked as before (T-F410), the bar moving with the archive's
    // bytes read, since what the files declare in all is known only at the end.
    private sealed class FirstPassTest(TestPass test, long archiveLength, Func<long> readSoFar)
    {
        private readonly byte[] _buffer = new byte[CopyBufferSize];
        private readonly Action<int> _onBytes = ContentProgress(PausableProgress.For(test.Pause, test.Progress), archiveLength);
        private long _reported;
        private long _declared;
        private long _files;

        public void Read(TarEntry entry, CatalogEntry taken, CancellationToken cancellationToken)
        {
            if (taken.IsFolder)
            {
                test.EntryFilter?.Invoke(taken.Name, true);
                return;
            }
            if (test.EntryFilter is { } filter && !filter(taken.Name, false))
                return;
            _files++;
            _declared += taken.Size;
            Copy(entry, taken, null, _buffer, (_ => Advance(), test.Pause), cancellationToken);
            Advance();
        }

        private void Advance()
        {
            long moved = Math.Max(0, readSoFar() - _reported);
            _reported += moved;
            _onBytes((int)Math.Min(int.MaxValue, moved));
        }

        public TestOutcome Outcome() => new TestOutcome(null, _declared, NothingRead: _files == 0);
    }

    // The stream read to its end: a gzip member's CRC and a zstd frame's checksum are checked only then.
    // T-F610: a tar.gz .NET declines goes to a backend that checks no gzip CRC (libarchive), so .NET reads
    // what is left of its stream first; damage there is final (FinalDamage). One more read, only for
    // the archives .NET declines.
    private static void ReadCodecToEnd(Stream data, ArchiveFormat codec, CancellationToken cancellationToken)
    {
        if (codec == ArchiveFormat.GZip)
            Drain(data, cancellationToken);
    }

    private static void EnsureWhole(Stream data, CancellationToken cancellationToken)
    {
        try
        {
            Drain(data, cancellationToken);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw Damaged(ex);
        }
    }

    // What .NET reads differently from libarchive, or not at all: the archive goes to another backend.
    private static bool IsForeign(TarEntry entry)
    {
        // TarReader decodes every name as UTF-8 with replacement: a name in another page loses its bytes.
        if (entry.Name.Contains('�', StringComparison.Ordinal) || entry.LinkName.Contains('�', StringComparison.Ordinal))
            return true;
        // A ustar prefix ending in '/' is joined with another '/' (libarchive joins it as stored).
        if (entry.Name.Contains("//", StringComparison.Ordinal))
            return true;
        // A file named with a trailing '/': libarchive reads an old tar's as a folder, .NET as a file.
        if (entry.Name.EndsWith('/') && KindOf(entry.EntryType) is { Kind: ListedKind.File })
            return true;
        switch (entry)
        {
            case PaxGlobalExtendedAttributesTarEntry global:
                return global.GlobalExtendedAttributes.Keys.Any(key => !HarmlessGlobalKeys.Contains(key));
            case PaxTarEntry pax:
                if (pax.ExtendedAttributes.TryGetValue("hdrcharset", out string? charset) && charset != Utf8Charset)
                    return true;
                if (pax.ExtendedAttributes.Keys.Any(key => key.StartsWith("GNU.sparse", StringComparison.Ordinal)))
                    return true;
                break;
        }
        return KindOf(entry.EntryType) is null;
    }

    // The entry types the scan judges; null for one .NET does not read as libarchive does.
    private static (ListedKind Kind, bool IsLink)? KindOf(TarEntryType type) => type switch
    {
        TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile => (ListedKind.File, false),
        TarEntryType.Directory => (ListedKind.Folder, false),
        TarEntryType.SymbolicLink or TarEntryType.HardLink => (ListedKind.File, true),
        TarEntryType.CharacterDevice or TarEntryType.BlockDevice or TarEntryType.Fifo => (ListedKind.Other, false),
        TarEntryType.GlobalExtendedAttributes => (ListedKind.Other, false),
        _ => null,
    };

    // One entry as the scan judges it; null for a global header, which names no file.
    private static ListedEntry? Listed(long index, TarEntry entry)
    {
        if (entry.EntryType == TarEntryType.GlobalExtendedAttributes || KindOf(entry.EntryType) is not { } kind)
            return null;
        return new ListedEntry(index, entry.Name, kind.Kind, kind.IsLink, kind.Kind == ListedKind.File ? entry.Length : 0,
            Sparse: false, Encrypted: false, ModifiedUtc(entry));
    }

    private static DateTime? ModifiedUtc(TarEntry entry) =>
        entry.ModificationTime == default ? null : entry.ModificationTime.UtcDateTime;

    // TarReader's failures on a damaged or unknown archive (DECISIONS, T-F579 step A): bad headers and
    // checksums, a cut stream, a gzip or zstd decoder's refusal (a window past the bound included), a
    // sparse entry, a size past what a stream can hold.
    private static bool IsDamage(Exception ex) =>
        ex is InvalidDataException or IOException or FormatException or NotSupportedException or ArgumentOutOfRangeException or OverflowException
        && ex is not CoreTextIOException;

    // --- Passes ---

    private Stream OpenPass(CancellationToken cancellationToken)
    {
        Passes++;
        if (_sandbox is { } sandbox)
            return sandbox.Open(cancellationToken);
        _archive.Position = 0;
        return Decompressed(_archive, _codec);
    }

    private static Stream Decompressed(FileStream archive, ArchiveFormat codec) => codec switch
    {
        ArchiveFormat.GZip => new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true),
        ArchiveFormat.Zstd => ZstdFrames.Decompressing(archive),
        _ => new NonClosingStream(archive),
    };

    private static void Drain(Stream data, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 * 1024];
        while (data.Read(buffer) > 0)
            cancellationToken.ThrowIfCancellationRequested();
    }

    // A later pass: each entry goes to onEntry with its index; the pass must list exactly what the
    // first one did. Damage throws CoreTextIOException; what onEntry throws reaches the caller as thrown.
    private void Walk(Action<long, TarEntry> onEntry, CancellationToken cancellationToken)
    {
        using var digest = new EntryDigest();
        Stream data;
        try
        {
            data = OpenPass(cancellationToken);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw Damaged(ex);
        }
        using (data)
        {
            using var reader = new TarReader(data, leaveOpen: true);
            long index = 0;
            while (Next(reader) is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (index >= _count)
                    throw Inconsistent();
                digest.Add(index, entry);
                onEntry(index, entry);
                index++;
            }
            EnsureWhole(data, cancellationToken);
            if (index != _count || !digest.Finish().AsSpan().SequenceEqual(_digest))
                throw Inconsistent();
        }
    }

    private static TarEntry? Next(TarReader reader)
    {
        try
        {
            return NextHeader(reader);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw Damaged(ex);
        }
    }

    // Every pass reads its headers here. .NET 11 refuses a pax or GNU long-name header over 1 MiB with
    // InvalidOperationException, which only the header read may throw as damage (the opus review,
    // 2026-12-06); a disposed reader stays a bug.
    private static TarEntry? NextHeader(TarReader reader)
    {
        try
        {
            return reader.GetNextEntry(copyData: false);
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    private static CoreTextIOException Damaged(Exception ex) => new CoreTextIOException(CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex);

    private static TarArchiveRejectedException Inconsistent() => new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarListingInconsistent));

    // --- ISandboxedArchiveReader ---

    public async Task<ArchiveListSummary> ListAsync(Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken)
    {
        // T-F614: the rows the first pass kept are the listing; the archive is not read again.
        if (_rows is { } kept)
        {
            _rows = null;
            await Task.Run(() =>
            {
                foreach (ArchiveEntryInfo row in kept)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    onEntry(row);
                }
            }, cancellationToken).ConfigureAwait(false);
            return new ArchiveListSummary { Success = true, Count = kept.Count };
        }

        long passed = 0;
        void Pass(long index, TarEntry entry)
        {
            if (Row(entry) is not { } row)
                return;
            onEntry(row);
            passed++;
        }

        try
        {
            await Task.Run(() => Walk(Pass, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (CoreTextIOException failed)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(failed.Text));
        }
        catch (TarArchiveRejectedException rejected)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(rejected.Text));
        }
        return new ArchiveListSummary { Success = true, Count = passed };
    }

    // What a listing shows of an entry (T-F540): every name, unsafe ones too; null for a global header
    // or an empty path. The first pass's kept rows and a later pass's alike (T-F614).
    private static ArchiveEntryInfo? Row(TarEntry entry)
    {
        if (entry.EntryType == TarEntryType.GlobalExtendedAttributes)
            return null;
        string path = EntryDiskName.StripLeadingDotSlash(entry.Name).TrimEnd('/');
        if (path.Length == 0)
            return null;
        return new ArchiveEntryInfo
        {
            Path = path,
            Size = KindOf(entry.EntryType) is (ListedKind.File, false) ? entry.Length : 0,
            Modified = ModifiedUtc(entry)?.ToLocalTime(),
            IsDirectory = entry.EntryType == TarEntryType.Directory,
        };
    }

    public async Task<ReaderCatalog> ScanAsync(bool sendsNamesBack, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = await CatalogAsync(refuseEncrypted: true, cancellationToken).ConfigureAwait(false);
        return new ReaderCatalog(
            entries.Where(e => !e.IsFolder).Sum(e => e.Size),
            entries.Select(e => e.Name),
            entries.Where(e => !e.IsFolder).Select(e => e.Name));
    }

    // The first pass's checks when it kept them, else a pass of its own. The kept ones refuse encryption,
    // which no tar entry .NET reads has, so they serve a Test's catalog too.
    private async Task<CatalogEntry[]> CatalogAsync(bool refuseEncrypted, CancellationToken cancellationToken)
    {
        if (_entries is { } known)
            return known;
        CatalogScanChecks checks;
        if (_firstChecks is { } kept)
        {
            checks = kept;
            _firstChecks = null;
        }
        else
        {
            checks = new CatalogScanChecks(refuseEncrypted);
            await Task.Run(() => Walk((index, entry) =>
            {
                if (Listed(index, entry) is { } listed)
                    checks.Take(listed);
            }, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        _entries = checks.Finish();
        return _entries;
    }

    private CatalogEntry[] Catalog() => _entries ?? throw new InvalidOperationException(ScanFirst);

    public Task<SelectionOutcome> SelectForExtractAsync(
        IReadOnlyList<string>? selectedEntryPaths, Func<string, bool, bool>? entryFilter, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = Catalog();
        int[] candidates = selectedEntryPaths is { Count: > 0 } ? IndexedCatalog.Expand(entries, selectedEntryPaths) : IndexedCatalog.All(entries);
        if (selectedEntryPaths is { Count: > 0 } && candidates.Length == 0)
            return Task.FromResult(new SelectionOutcome(SelectionKind.EmptySelection, 0, 0));
        if (entryFilter is not null)
        {
            candidates = [.. candidates.Where(i => entryFilter(entries[i].Name, entries[i].IsFolder))];
            if (candidates.Length == 0)
                return Task.FromResult(new SelectionOutcome(SelectionKind.NothingPassesFilter, 0, 0));
        }
        _selected = candidates;
        int[] files = IndexedCatalog.FilesAmong(entries, candidates);
        return Task.FromResult(new SelectionOutcome(SelectionKind.Entries, IndexedCatalog.SizeOf(entries, files), files.Length));
    }

    public Task<IQuarantinedEntries> ExtractAsync(ExtractionPoll? poll, List<SkippedFile> skippedFiles, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(".NET's files are written where the commit takes them (WriteSelectedAsync), never into a quarantine.");

    /// <summary>T-F655: what <see cref="SelectForExtractAsync"/> selected, before any of it is written: the first
    /// pass checked every name, so all of it is placed first and <see cref="WriteSelectedAsync"/> follows.</summary>
    public IndexedQuarantine SelectedFiles()
    {
        CatalogEntry[] entries = Catalog();
        int[] selected = Selected();
        return new IndexedQuarantine(null, entries, IndexedCatalog.FilesAmong(entries, selected), [.. selected.Where(i => entries[i].IsFolder)]);
    }

    /// <summary>
    /// T-F655: one pass over the archive that hands each selected file, in archive order, to
    /// <paramref name="write"/>: its number among <see cref="SelectedFiles"/>, its entry, and a copy to call once
    /// with the stream to write - or with null, which reads the data past and checks it all the same.
    /// Damage, and what <paramref name="write"/> throws, end the pass.
    /// </summary>
    public async Task WriteSelectedAsync(
        Action<int, CatalogEntry, Action<Stream?>> write, ExtractionPoll? poll, PauseGate? pause, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = Catalog();
        int[] files = IndexedCatalog.FilesAmong(entries, Selected());
        if (files.Length == 0)
            return;
        // Counts only: Copy waits for the gate and stops on the token itself. An archive of empty files
        // has no bytes to go by, so the files are counted.
        WorkMeter? meter = poll is null ? null : new WorkMeter(PausableProgress.For(pause, poll.Progress), null,
            done => poll.TotalBytes > 0
                ? new WorkStep((int)Math.Min(poll.ExtractionEnd, (double)done * poll.ExtractionEnd / poll.TotalBytes), Math.Min(done, poll.TotalBytes), poll.TotalBytes)
                : new WorkStep((int)((double)done * poll.ExtractionEnd / files.Length)),
            cancellationToken);
        await Task.Run(() => ReadFiles(entries, files, (n, entry, copy) =>
        {
            write(n, entry, copy);
            if (poll?.TotalBytes == 0)
                meter?.Report(1, entry.Name);
        }, (meter is null ? null : (entry, bytes) => meter.Report(bytes, entry.Name), pause), cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private int[] Selected() => _selected ?? throw new InvalidOperationException("SelectForExtractAsync comes first.");

    public async Task<ScanQuarantine> ExtractForScanAsync(IReadOnlyList<string>? selectedEntryPaths, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = Catalog();
        int[] files = IndexedCatalog.FilesAmong(entries, selectedEntryPaths is { Count: > 0 }
            ? IndexedCatalog.Expand(entries, selectedEntryPaths) : IndexedCatalog.All(entries));
        if (files.Length == 0)
            return new ScanQuarantine(null, [], 0, 0, false);
        string outDir = OutDir();
        try
        {
            await Task.Run(() => WriteForScan(entries, files, outDir, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (CoreTextIOException failed)
        {
            return new ScanQuarantine(failed.Text, [], files.Length, files.Length, false);
        }
        return new ScanQuarantine(null, files.Select(i => new ScanFile(Path.Combine(outDir, IndexedCatalog.IndexName(entries[i].Index)), entries[i].Name)),
            files.Length, files.Length, false);
    }

    public Task<FirstCopiesForScan> ExtractFirstCopiesForScanAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException(".NET's reader extracts every copy in its one pass.");

    public async Task<TestOutcome> TestAsync(
        IProgress<ProgressReport>? progress, Func<string, bool, bool>? entryFilter, PauseGate? pause, CancellationToken cancellationToken)
    {
        // The catalog's checks first, as before: an unsafe name refuses the Test.
        await CatalogAsync(refuseEncrypted: false, cancellationToken).ConfigureAwait(false);
        // T-F610: the first pass read the files, with this run's progress, filter and pause.
        if (_tested is not { } tested)
            throw new InvalidOperationException("A Test opens .NET's reader with its TestPass (ISandboxedArchiveReader.OpenAsync).");
        if (tested.NothingRead)
            return tested;
        bool? checkedByFormat = await Task.Run(() => EveryCheckRead(_testedWhole, cancellationToken), cancellationToken).ConfigureAwait(false);
        return tested with { ContentsChecked = checkedByFormat };
    }

    // T-F587: a gzip's CRC-32s were compared only when every member's trailer was there (which tar.exe
    // does not check at all); a zstd's checksums say nothing of bytes after its last frame, so those
    // make it unchecked, and otherwise its frames' checksum flag decides. A plain tar has no check.
    private bool? EveryCheckRead(WholeStreamCrc? whole, CancellationToken cancellationToken) => _codec switch
    {
        ArchiveFormat.GZip when whole is not null => BareGzip.EveryTrailerHolds(_archive, whole.Crc, whole.Length, whole.Tail(), cancellationToken),
        ArchiveFormat.Zstd => ZstdFrames.EndWithTheFile(_archive, cancellationToken) ? null : false,
        _ => null,
    };

    // The CRC-32 and length of everything a pass decompressed, read through it to the stream's end, and
    // its last bytes: as many as a chunk of Pakko's tar.gz holds, whose last member's trailer they answer
    // (T-F610). Memory follows that bound, not the archive.
    internal sealed class WholeStreamCrc
    {
        private readonly byte[] _ring = new byte[ChunkedCompressionStream.ChunkBytes(ChunkCodec.Gzip)];
        private Crc32.Accumulator _crc = new();

        public uint Crc => _crc.Finish();
        public long Length { get; private set; }

        public Stream Over(Stream data) => new Observed(data, this);

        // The last min(Length, ring) bytes, in order.
        public byte[] Tail()
        {
            int kept = (int)Math.Min(Length, _ring.Length);
            byte[] tail = new byte[kept];
            int start = (int)((Length - kept) % _ring.Length);
            int first = Math.Min(kept, _ring.Length - start);
            _ring.AsSpan(start, first).CopyTo(tail);
            _ring.AsSpan(0, kept - first).CopyTo(tail.AsSpan(first));
            return tail;
        }

        // The bytes just read, the last of Length: each goes to its position mod the ring's size.
        private void Keep(ReadOnlySpan<byte> read)
        {
            if (read.Length >= _ring.Length)
                read = read[^_ring.Length..];
            int at = (int)((Length - read.Length) % _ring.Length);
            int first = Math.Min(read.Length, _ring.Length - at);
            read[..first].CopyTo(_ring.AsSpan(at));
            read[first..].CopyTo(_ring);
        }

        private sealed class Observed(Stream inner, WholeStreamCrc owner) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                int read = inner.Read(buffer);
                owner._crc.Update(buffer[..read]);
                owner.Length += read;
                owner.Keep(buffer[..read]);
                return read;
            }

            public override void Flush() { /* read-only */ }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    // --- Reading entries' data ---

    private string OutDir()
    {
        _work ??= WorkRoot.Near(_workNear);
        return _work.Folder("q");
    }

    // For the antivirus scan: every selected file into outDir as its index, so no name becomes a path.
    private void WriteForScan(CatalogEntry[] entries, int[] files, string outDir, CancellationToken cancellationToken) =>
        ReadFiles(entries, files, (_, entry, copy) =>
        {
            string target = Path.Combine(outDir, IndexedCatalog.IndexName(entry.Index));
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan);
            copy(file);
        }, (null, null), cancellationToken);

    // One pass over the archive: each selected file's data read in full through the copy it is handed,
    // checked against its declared size; every other entry's data skipped by the reader.
    private void ReadFiles(CatalogEntry[] entries, int[] files, Action<int, CatalogEntry, Action<Stream?>> write,
        (Action<CatalogEntry, int>? OnBytes, PauseGate? Pause) run, CancellationToken cancellationToken)
    {
        int next = 0;
        byte[] buffer = new byte[CopyBufferSize];
        _sandbox?.LeaveRoomFor(IndexedCatalog.SizeOf(entries, files), files.Length, _workNear);
        Walk((index, entry) =>
        {
            if (next >= files.Length || entries[files[next]].Index != index)
                return;
            CatalogEntry wanted = entries[files[next]];
            write(next++, wanted, target => Copy(entry, wanted, target, buffer, (bytes => run.OnBytes?.Invoke(wanted, bytes), run.Pause), cancellationToken));
        }, cancellationToken);
        if (next != files.Length)
            throw Inconsistent();
        _sandbox?.DropCopy();
    }

    // Exactly the declared size: fewer bytes are a cut archive, more cannot come from the reader's
    // sub-stream (T-F561's bound by construction), and a read past them is checked anyway. Between
    // chunks it waits while the run's gate is paused (T-F578).
    private static void Copy(TarEntry entry, CatalogEntry wanted, Stream? target, byte[] buffer,
        (Action<int> OnBytes, PauseGate? Pause) run, CancellationToken cancellationToken)
    {
        (Action<int> onBytes, PauseGate? pause) = run;
        if (entry.Length != wanted.Size)
            throw Inconsistent();
        // An empty file has no chunk to wait between.
        pause?.Wait(cancellationToken);
        Stream? source = entry.DataStream;
        long left = wanted.Size;
        while (left > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source is null)
                throw Damaged(new EndOfStreamException());
            int read = ReadSome(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, left)));
            if (read == 0)
                throw Damaged(new EndOfStreamException());
            target?.Write(buffer, 0, read);
            left -= read;
            onBytes(read);
            pause?.Wait(cancellationToken);
        }
        if (source is not null && ReadSome(source, buffer.AsSpan(0, 1)) != 0)
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.ContentLargerThanDeclared, wanted.Size.ToString(System.Globalization.CultureInfo.CurrentCulture)));
    }

    private static int ReadSome(Stream source, Span<byte> buffer)
    {
        try
        {
            return source.Read(buffer);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw Damaged(ex);
        }
    }

    // Each entry's index, type, names and size, in order: what a later pass must list again.
    private sealed class EntryDigest : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Add(long index, TarEntry entry)
        {
            Span<byte> fixedPart = stackalloc byte[17];
            BitConverter.TryWriteBytes(fixedPart, index);
            fixedPart[8] = (byte)entry.EntryType;
            BitConverter.TryWriteBytes(fixedPart[9..], entry.Length);
            _hash.AppendData(fixedPart);
            AppendString(entry.Name);
            AppendString(entry.LinkName);
        }

        private void AppendString(string value)
        {
            Span<byte> length = stackalloc byte[4];
            BitConverter.TryWriteBytes(length, value.Length);
            _hash.AppendData(length);
            _hash.AppendData(Encoding.UTF8.GetBytes(value));
        }

        public byte[] Finish() => _hash.GetHashAndReset();

        public void Dispose() => _hash.Dispose();
    }

    // A decompressor whose damage leaves First as final (CoreTextIOException), not as a header .NET
    // could not parse.
    private sealed class FinalDamage(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                throw Damaged(ex);
            }
        }
        public override void Flush() { /* read-only */ }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // The plain tar's own file stream, which a pass must not close.
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush()
        {
            // read-only
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
