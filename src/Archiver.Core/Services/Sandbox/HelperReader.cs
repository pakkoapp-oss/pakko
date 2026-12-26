using System.Globalization;
using System.Text;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Text;
using Microsoft.Win32.SafeHandles;
using static Archiver.Core.Services.TarSandboxedService;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F470: the archive helper's reader - Archiver.ArchiveHelper.exe over archiveint.dll, in the
/// scope's sandbox. Entries are addressed by their index in the archive, so a name never travels back to
/// the parser: names are the helper's exact UTF-16 ones, checked here. T-F658: the entries' data comes
/// through a pipe, one after another, and Pakko writes each file itself, once, cut by the listed sizes;
/// the helper writes no file. The helper is treated as compromised: every run's output is checked against
/// the protocol (<see cref="ArchiveHelperOutput"/>), every extraction against the scan's listing, the
/// selection and the bytes that came, and nothing is committed before that.
/// Same-named copies: each is extracted by its index and meets the conflict rule in archive order,
/// as duplicate ZIP entries do (T-F30); there is no first-copy pass.
/// </summary>
internal sealed class HelperReader : ISandboxedArchiveReader, IWritesInPlace
{
    private const int RegularFile = 0x8000;
    private const int FolderType = 0x4000;
    private const string ScanFirst = "ScanAsync comes first.";
    private const int CopyBufferSize = 1 << 17;

    private readonly TarSandboxScope _scope;
    private readonly IReadOnlyList<string> _formatArguments;
    // T-F576 stage C: the one file of a stream raw reads, named after the archive (raw calls it "data").
    private readonly string? _streamName;
    private string? _charset;
    private Listing? _listing;
    private int[]? _selected;
    private WorkRoot? _work;

    // T-F542: what the scan keeps of the helper's listing - one compact entry each, the archive's root
    // left out - and the listing's digest and length, which every later run's own listing must match.
    // Steps after the scan hold positions in Entries, never copies of them.
    private sealed record Listing(CatalogEntry[] Entries, byte[] Digest, long Count);

    /// <summary>One helper run into a pipe, as <see cref="TarSandboxScope.RunIntoPipeAsync"/>.</summary>
    internal delegate Task<(ArchiveHelperExit Exit, string LimitHit)> RunIntoPipe(
        ArchiveHelperMode mode, IReadOnlyList<string> arguments, IReadOnlyList<long>? selection,
        (SafeFileHandle Archive, SafeFileHandle DataPipe) handles, Action onStarted, ArchiveHelperOutput output, CancellationToken cancellationToken);

    /// <summary>The AppContainer the helper runs in; read by tests.</summary>
    internal string SandboxName => _scope.SandboxName;

    /// <summary>What runs an extraction; a test puts a helper that breaks its rules here.</summary>
    internal RunIntoPipe ExtractRun { get; set; }

    private HelperReader(TarSandboxScope scope, IReadOnlyList<string> formatArguments, string? streamName = null)
    {
        _scope = scope;
        ExtractRun = scope.RunIntoPipeAsync;
        _formatArguments = formatArguments;
        _streamName = streamName;
    }

    /// <summary>
    /// Opens a scope that may run the helper, then picks the reader by the archive's format - read
    /// while the scope holds the archive open against writes, so the bytes it names are the ones
    /// read. A format the helper does not read goes to tar.exe, before anything is read.
    /// T-F576 stage C: a bzip2, xz or lzip stream is first judged by its start (the helper's head,
    /// <see cref="BareGzip.Classify"/>): one file goes to raw, an archive inside the helper has no
    /// reader for to tar.exe, and the rest to the helper's containers as before.
    /// T-F658: the helper's scope is always under %TEMP% and has no folder it may write in; an archive that
    /// goes to tar.exe is opened again in a scope of tar.exe's own, whose quarantine goes to <paramref name="nearFolder"/>.
    /// </summary>
    internal static async Task<ISandboxedArchiveReader> OpenAsync(
        string archivePath, bool needsOutputDir, Encoding? outputEncoding, HelperSetup helper, CancellationToken cancellationToken,
        string? nearFolder = null)
    {
        TarSandboxScope scope = await TarSandboxScope.CreateAsync(archivePath, needsOutputDir: false, cancellationToken, outputEncoding, helper.HelperPath)
            .ConfigureAwait(false);
        try
        {
            ArchiveFormat format = ArchiveFormatDetector.Detect(archivePath);
            IReadOnlyList<string>? arguments = format == ArchiveFormat.GZip && !BareGzip.HoldsTarOrCpio(archivePath)
                ? null
                : HelperFormats.ArgumentsFor(format, helper.Capabilities);
            if (arguments is not null && HelperFormats.HeadArgumentsFor(format, helper.Capabilities) is { } raw
                && await HeadAsync(scope, raw, cancellationToken).ConfigureAwait(false) is { Head: { } head } run)
            {
                switch (BareGzip.Classify(head, run.HeadEnded))
                {
                    case BareGzip.StreamContent.Bare when HelperFormats.RawArgumentsFor(format, helper.Capabilities) is { } whole:
                        return new HelperReader(scope, whole, BareGzip.OutputName(archivePath, format));
                    case BareGzip.StreamContent.Bare:
                        throw new CoreTextIOException(CoreMessages.Text(MessageCode.SingleStreamWithoutChecksum,
                            Path.GetFileName(archivePath), HelperFormats.StreamFormatName(format)));
                    case BareGzip.StreamContent.OtherArchive when !HelperFormats.ContainersRead(head):
                        return await ThroughTarExeAsync().ConfigureAwait(false);
                }
            }
            return arguments is null ? await ThroughTarExeAsync().ConfigureAwait(false) : new HelperReader(scope, arguments);
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        // The helper's scope holds the archive open against writes until tar.exe's does.
        async Task<ISandboxedArchiveReader> ThroughTarExeAsync()
        {
            ISandboxedArchiveReader reader = await TarExeReader.OpenAsync(archivePath, needsOutputDir, outputEncoding, cancellationToken, nearFolder)
                .ConfigureAwait(false);
            scope.Dispose();
            return reader;
        }
    }

    // The stream's start, or null when the helper could not read one (damage from its first bytes):
    // the containers then read it as before and report it.
    private static async Task<ArchiveHelperOutput?> HeadAsync(TarSandboxScope scope, IReadOnlyList<string> raw, CancellationToken cancellationToken)
    {
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Head);
        (ArchiveHelperExit exit, _) = await scope.RunHelperAsync(ArchiveHelperMode.Head, raw, null, output, cancellationToken).ConfigureAwait(false);
        return exit == ArchiveHelperExit.Done ? output : null;
    }

    public void Dispose()
    {
        try
        {
            _work?.Dispose();
        }
        finally
        {
            _scope.Dispose();
        }
    }

    public async Task<ArchiveListSummary> ListAsync(Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken)
    {
        long passed = 0;
        void Pass(ArchiveHelperEntry e)
        {
            string path = EntryDiskName.StripLeadingDotSlash(e.Name!).TrimEnd('/');
            if (path.Length == 0)
                return;
            onEntry(new ArchiveEntryInfo
            {
                Path = path,
                Size = e.FileType == RegularFile ? e.Size ?? 0 : 0,
                Modified = ModifiedTimeOf(e)?.ToLocalTime(),
                IsDirectory = e.FileType == FolderType && e.Link is null,
            });
            passed++;
        }

        ArchiveListSummary unreadable = CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.Text(MessageCode.ListingInconsistent)));
        try
        {
            // T-F540: an entry passed on cannot be taken back, so the page names are read in is
            // settled first by listings that pass nothing on; then one listing in that page passes
            // each entry on as it comes (two passes, as tar.exe's "-t" and "-tv").
            string? charset = null;
            if (HelperFormats.NamesSetBy(_formatArguments) != HelperFormats.NameSetting.None)
            {
                if (await ListWithCharsetAsync(Discard, NothingToTakeBack, cancellationToken).ConfigureAwait(false) is null)
                    return unreadable;
                charset = _charset;
            }
            (_, bool anyNameless, _) = await ListOnceAsync(charset, Pass, cancellationToken).ConfigureAwait(false);
            if (anyNameless)
                return unreadable;
        }
        catch (CoreTextIOException failed)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(failed.Text));
        }
        return new ArchiveListSummary { Success = true, Count = passed };
    }

    private static void NothingToTakeBack()
    {
        // the settling listings passed nothing on
    }

    // The helper's selection goes by index, never back to tar.exe as names.
    public async Task<ReaderCatalog> ScanAsync(bool sendsNamesBack, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = await ScanEntriesAsync(refuseEncrypted: true, cancellationToken).ConfigureAwait(false);
        return new ReaderCatalog(
            entries.Where(e => !e.IsFolder).Sum(e => e.Size),
            entries.Select(e => e.Name),
            entries.Where(e => !e.IsFolder).Select(e => e.Name),
            // T-F620: the helper sees only composed names, so every composed name it repeats may be a pair.
            ComposedTwins: EntryDiskName.ComposedTwins(entries.Where(e => !e.IsFolder).Select(e => e.Name)));
    }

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
        throw new InvalidOperationException("The helper's files are written where the commit takes them (WriteSelectedAsync), never into a quarantine.");

    public IndexedQuarantine SelectedFiles()
    {
        CatalogEntry[] entries = Catalog();
        int[] selected = Selected();
        return new IndexedQuarantine(entries, IndexedCatalog.FilesAmong(entries, selected), [.. selected.Where(i => entries[i].IsFolder)]);
    }

    public Task WriteSelectedAsync(
        Action<int, CatalogEntry, Action<Stream?>> write, ExtractionPoll? poll, PauseGate? pause, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = Catalog();
        return InPlaceWrites.WriteAsync(IndexedCatalog.FilesAmong(entries, Selected()), PassOver(entries, cancellationToken), write, poll, pause, cancellationToken);
    }

    private int[] Selected() => _selected ?? throw new InvalidOperationException("SelectForExtractAsync comes first.");

    public Task<ScanQuarantine> ExtractForScanAsync(IReadOnlyList<string>? selectedEntryPaths, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = Catalog();
        return InPlaceWrites.ForScanAsync(entries, selectedEntryPaths, ScanFolder, PassOver(entries, cancellationToken), cancellationToken);
    }

    // Not the scope's folder: the helper still runs while the files before are on the disk.
    private string ScanFolder()
    {
        _work ??= WorkRoot.Near(Path.GetTempPath());
        return _work.Folder("q");
    }

    public Task<FirstCopiesForScan> ExtractFirstCopiesForScanAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The archive helper extracts every copy in its one pass.");

    public async Task<TestOutcome> TestAsync(
        IProgress<ProgressReport>? progress, Func<string, bool, bool>? entryFilter, PauseGate? pause, CancellationToken cancellationToken)
    {
        CatalogEntry[] entries = await ScanEntriesAsync(refuseEncrypted: false, cancellationToken).ConfigureAwait(false);
        int[] files = [.. Enumerable.Range(0, entries.Length).Where(i => !entries[i].IsFolder && (entryFilter is null || entryFilter(entries[i].Name, false)))];
        if (entryFilter is not null)
        {
            // T-F410: every name is asked, folders too, as on extraction.
            foreach (CatalogEntry folder in entries.Where(e => e.IsFolder))
                entryFilter(folder.Name, true);
        }
        if (files.Length == 0)
            return new TestOutcome(null, 0, NothingRead: true);
        long declared = IndexedCatalog.SizeOf(entries, files);
        if (files.Any(i => entries[i].Encrypted))
            return new TestOutcome(CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported), declared, false);

        Action<int> onBytes = ContentProgress(progress, declared);
        // T-F479: "P" says how far the entry under way got, its "K" where it ended; the bar takes the growth.
        long counted = 0;
        void Grow(long bytes)
        {
            onBytes((int)Math.Min(int.MaxValue, bytes - counted));
            counted = bytes;
        }
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Test,
            onRead: (_, bytes) => { Grow(bytes); counted = 0; },
            onReading: (_, bytes) => Grow(bytes),
            onEntry: Discard);
        try
        {
            await RunAsync(ArchiveHelperMode.Test, _charset, IndicesOf(entries, files), output, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreTextIOException failed)
        {
            return new TestOutcome(failed.Text, declared, false);
        }
        EnsureListingAndReadsAgree(entries, files, output);
        return new TestOutcome(null, declared, false);
    }

    private CatalogEntry[] Catalog() => _listing?.Entries ?? throw new InvalidOperationException(ScanFirst);

    private static long[] IndicesOf(CatalogEntry[] entries, int[] positions) => [.. positions.Select(i => entries[i].Index)];

    // A later run's entries: checked by the listing's digest, not kept.
    private static void Discard(ArchiveHelperEntry entry)
    {
        // nothing kept: ArchiveHelperOutput.ListingDigest stands for the entries
    }

    // --- Listing ---

    // T-F204's order: UTF-8 first; names stored in no charset that are not UTF-8 come back NULL
    // with a warning, and the archive is listed again in the page tar.exe reads raw names in.
    // Null: a name no charset reads, so the listing cannot name the entries.
    // T-F542: each entry goes to onEntry as it is read; restart is called before a second listing.
    // T-F576 stage C: ISO 9660 and ar names have no charset of their own; the C runtime's locale reads
    // them, UTF-8 first, then the ANSI page tar.exe reads them in. Under UTF-8 a name that is not UTF-8
    // comes back NULL (3.8) or with U+FFFD (3.5, measured): either lists the archive again.
    private async Task<ArchiveHelperOutput?> ListWithCharsetAsync(
        Action<ArchiveHelperEntry> onEntry, Action restart, CancellationToken cancellationToken)
    {
        HelperFormats.NameSetting names = HelperFormats.NamesSetBy(_formatArguments);
        if (names == HelperFormats.NameSetting.Locale)
        {
            (ArchiveHelperOutput utf8, bool notUtf8, _) = await ListOnceAsync(HelperFormats.Utf8Locale, onEntry, cancellationToken, replacementIsNameless: true)
                .ConfigureAwait(false);
            if (!notUtf8)
            {
                _charset = HelperFormats.Utf8Locale;
                return utf8;
            }
            restart();
            (ArchiveHelperOutput ansi, bool nameless, bool replaced) = await ListOnceAsync(HelperFormats.AnsiLocale, onEntry, cancellationToken)
                .ConfigureAwait(false);
            if (nameless || (TextBoundaries.ArchiveHelperRawNames(MachinePages.Current) is { } page && SilentReplacement(ansi, page, replaced)))
                return null;
            _charset = HelperFormats.AnsiLocale;
            return ansi;
        }
        bool charsetApplies = names == HelperFormats.NameSetting.HeaderCharset;
        string? charset = charsetApplies ? TextBoundaries.ArchiveHelperUtf8Names : null;
        (ArchiveHelperOutput output, bool anyNameless, _) = await ListOnceAsync(charset, onEntry, cancellationToken).ConfigureAwait(false);
        if (charsetApplies && anyNameless)
        {
            if (TextBoundaries.ArchiveHelperRawNames(MachinePages.Current) is not { } raw)
                return null;
            charset = raw.Charset;
            restart();
            bool anyReplacement;
            (output, anyNameless, anyReplacement) = await ListOnceAsync(charset, onEntry, cancellationToken).ConfigureAwait(false);
            if (SilentReplacement(output, raw, anyReplacement))
                return null;
        }
        if (anyNameless)
            return null;
        _charset = charset;
        return output;
    }

    // libarchive 3.5.2 decodes a sequence a multi-byte page lacks as U+30FB without a warning (3.8.9
    // warns): such a name cannot be told from a true one (docs/DECISIONS.md). T-F576 stage C: the same
    // holds for the ANSI page the C runtime's locale reads ISO and ar names in (not measured there).
    private static bool SilentReplacement(ArchiveHelperOutput output, (string Charset, TextBoundary Boundary) page, bool anyReplacement) =>
        anyReplacement && !page.Boundary.Strict.IsSingleByte
        && output.Version?.StartsWith("libarchive 3.5.", StringComparison.Ordinal) == true;

    // One listing; once an entry comes without a name (no charset read it) the rest are not passed on;
    // with replacementIsNameless, a name holding U+FFFD counts as one without.
    // T-F576 stage C: a stream's one entry is passed on after its read, named after the archive, with
    // the length the read found ("K"): raw declares none.
    private async Task<(ArchiveHelperOutput Output, bool AnyNameless, bool AnyReplacement)> ListOnceAsync(
        string? charset, Action<ArchiveHelperEntry> onEntry, CancellationToken cancellationToken, bool replacementIsNameless = false)
    {
        var tally = new ListingTally(replacementIsNameless, holdsStream: _streamName is not null, onEntry);
        var output = new ArchiveHelperOutput(ArchiveHelperMode.List, onEntry: tally.Take, readsLengths: _streamName is not null);
        await RunAsync(ArchiveHelperMode.List, charset, null, output, cancellationToken).ConfigureAwait(false);
        if (_streamName is not null && !tally.AnyNameless)
        {
            if (tally.Stream is not { } stream || output.EntryCount != 1 || output.Read is not [(0, long length)])
                throw new ArchiveHelperProtocolException("a stream's list that is not one entry and its length");
            onEntry(stream with { Name = _streamName, Size = length });
        }
        return (output, tally.AnyNameless, tally.AnyReplacement);
    }

    // What one listing saw. Once an entry comes without a name the rest are not passed on; a stream's
    // one entry is held for ListOnceAsync to pass on.
    private sealed class ListingTally(bool replacementIsNameless, bool holdsStream, Action<ArchiveHelperEntry> onEntry)
    {
        public bool AnyNameless { get; private set; }

        public bool AnyReplacement { get; private set; }

        public ArchiveHelperEntry? Stream { get; private set; }

        public void Take(ArchiveHelperEntry e)
        {
            AnyNameless |= e.Name is null || (replacementIsNameless && e.Name.Contains('\uFFFD', StringComparison.Ordinal));
            if (AnyNameless)
                return;
            AnyReplacement |= e.Name!.Contains('\u30FB', StringComparison.Ordinal);
            if (holdsStream)
                Stream = e;
            else
                onEntry(e);
        }
    }

    // One entry of the helper's listing as the shared scan judges it (T-F579).
    private static ListedEntry Listed(ArchiveHelperEntry e) =>
        new ListedEntry(e.Index, e.Name!, e.FileType switch { RegularFile => ListedKind.File, FolderType => ListedKind.Folder, _ => ListedKind.Other },
            e.Link is not null, e.Size, e.Encrypted == true, ModifiedTimeOf(e));

    // The whole archive, checked as tar.exe's scan checks it (T-F49, T-F420): a link or a special
    // entry, an unsafe name, an 8.3 alias of another name refuse it.
    private async Task<CatalogEntry[]> ScanEntriesAsync(bool refuseEncrypted, CancellationToken cancellationToken)
    {
        var scan = new CatalogScanChecks(refuseEncrypted);
        ArchiveHelperOutput output = await ListWithCharsetAsync(e => scan.Take(Listed(e)), scan.Restart, cancellationToken).ConfigureAwait(false)
            ?? throw new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarListingInconsistent));
        CatalogEntry[] entries = scan.Finish();
        _listing = new Listing(entries, output.ListingDigest.ToArray(), output.EntryCount);
        return entries;
    }

    // --- Runs and their checks ---

    private InPlaceWrites.Pass PassOver(CatalogEntry[] entries, CancellationToken cancellationToken) =>
        (files, write, onBytes, pause) => ReadFiles(entries, files, write, (onBytes, pause), cancellationToken);

    // One extraction: the helper sends the files' data one after another, each exactly its listed size.
    private void ReadFiles(CatalogEntry[] entries, int[] files, Action<int, CatalogEntry, Action<Stream?>> write,
        (Action<CatalogEntry, int>? OnBytes, PauseGate? Pause) run, CancellationToken cancellationToken)
    {
        try
        {
            using HelperDataStream data = StartExtract(entries, files, cancellationToken);
            byte[] buffer = new byte[CopyBufferSize];
            for (int n = 0; n < files.Length; n++)
            {
                CatalogEntry entry = entries[files[n]];
                write(n, entry, target => Copy(data, entry, target, buffer, run, cancellationToken));
            }
            // The end is what says the run was whole: nothing after the last file, "D", the same listing.
            if (data.Read(buffer.AsSpan(0, 1)) != 0)
                throw new ArchiveHelperProtocolException("data after the last entry's");
        }
        catch (SandboxStreamFailedException ex)
        {
            throw new CoreTextIOException(ex.Text, ex);
        }
    }

    private HelperDataStream StartExtract(CatalogEntry[] entries, int[] files, CancellationToken cancellationToken)
    {
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Extract, onEntry: Discard);
        long total = IndexedCatalog.SizeOf(entries, files);
        List<string> arguments = ArgumentsOf(_charset, ["--max-total", total.ToString(CultureInfo.InvariantCulture)]);
        return HelperDataStream.Start(_scope,
            (handles, onStarted, stop) => ExtractRun(
                ArchiveHelperMode.Extract, arguments, IndicesOf(entries, files), handles, onStarted, output, stop),
            (run, read) =>
            {
                (ArchiveHelperExit exit, string limitHit) = run();
                if (exit != ArchiveHelperExit.Done)
                    return FailureOf(ArchiveHelperMode.Extract, exit, limitHit, output);
                EnsureListingAndReadsAgree(entries, files, output);
                return read == total ? null : new ArchiveHelperProtocolException("other than the selected entries' bytes in the pipe");
            }, total, cancellationToken);
    }

    // Between chunks it waits while the run's gate is paused (T-F578); the helper waits on the full pipe.
    private static void Copy(HelperDataStream data, CatalogEntry entry, Stream? target, byte[] buffer,
        (Action<CatalogEntry, int>? OnBytes, PauseGate? Pause) run, CancellationToken cancellationToken)
    {
        // An empty file has no chunk to wait between.
        run.Pause?.Wait(cancellationToken);
        long left = entry.Size;
        while (left > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = data.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, left)));
            if (read == 0)
                throw new ArchiveHelperProtocolException("fewer bytes than the entry's size");
            target?.Write(buffer, 0, read);
            left -= read;
            run.OnBytes?.Invoke(entry, read);
            run.Pause?.Wait(cancellationToken);
        }
    }

    private List<string> ArgumentsOf(string? charset, IReadOnlyList<string> extra)
    {
        List<string> arguments = [.. _formatArguments];
        if (charset is not null)
            arguments.AddRange([HelperFormats.NamesSetBy(_formatArguments) == HelperFormats.NameSetting.Locale ? "--locale" : "--hdrcharset", charset]);
        arguments.AddRange(extra);
        return arguments;
    }

    private async Task RunAsync(
        ArchiveHelperMode mode, string? charset, IReadOnlyList<long>? selection, ArchiveHelperOutput output, CancellationToken cancellationToken)
    {
        // raw reads its stream whole in a list and a test too, bounded by the archive's ratio.
        List<string> arguments = ArgumentsOf(charset, _streamName is null
            ? [] : ["--max-total", _scope.DecompressedBound.ToString(CultureInfo.InvariantCulture)]);
        (ArchiveHelperExit exit, string limitHit) = await _scope.RunHelperAsync(mode, arguments, selection, output, cancellationToken)
            .ConfigureAwait(false);
        if (exit != ArchiveHelperExit.Done)
            throw FailureOf(mode, exit, limitHit, output);
    }

    private static CoreTextIOException FailureOf(ArchiveHelperMode mode, ArchiveHelperExit exit, string limitHit, ArchiveHelperOutput output)
    {
        string detail = Detail(exit, limitHit, output);
        if (IsLikelyEncryptionFailure(detail))
            return new CoreTextIOException(CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported));
        return new CoreTextIOException(mode == ArchiveHelperMode.Extract
            ? CoreMessages.Text(MessageCode.TarExtractionFailed, CoreText.Raw(detail))
            : CoreMessages.Text(MessageCode.CannotReadArchive, detail));
    }

    private static string Detail(ArchiveHelperExit exit, string limitHit, ArchiveHelperOutput output) =>
        limitHit.Length > 0 ? limitHit : output.Failure?.Message ?? "exit " + ((int)exit).ToString(CultureInfo.InvariantCulture);

    private void EnsureListingAndReadsAgree(CatalogEntry[] entries, int[] files, ArchiveHelperOutput output)
    {
        Listing listing = _listing ?? throw new InvalidOperationException(ScanFirst);
        EnsureListingAndReadsAgree(listing.Digest, listing.Count,
            [.. files.Select(i => (entries[i].Index, entries[i].Size))], output);
    }

    /// <summary>
    /// A test or an extraction lists the archive again as it reads: the same entries as the scan,
    /// field for field (<paramref name="digest"/> and <paramref name="count"/> are the scan's
    /// <see cref="ArchiveHelperOutput.ListingDigest"/> and <see cref="ArchiveHelperOutput.EntryCount"/>);
    /// then K lines for exactly the selection, each its entry's declared size, a sparse one's holes counted.
    /// </summary>
    internal static void EnsureListingAndReadsAgree(
        byte[] digest, long count, IReadOnlyList<(long Index, long Size)> files, ArchiveHelperOutput output)
    {
        if (output.EntryCount != count || !output.ListingDigest.SequenceEqual(digest))
            throw new ArchiveHelperProtocolException("a second listing differs from the first");
        if (!output.Read.Select(r => r.Index).SequenceEqual(files.Select(e => e.Index)))
            throw new ArchiveHelperProtocolException("the entries read are not the selection");
        foreach (((long _, long size), (long _, long bytes)) in files.Zip(output.Read))
        {
            if (bytes != size)
                throw new ArchiveHelperProtocolException("an entry read other than its declared size");
        }
    }

    private static DateTime? ModifiedTimeOf(ArchiveHelperEntry e) =>
        e.MtimeSeconds is { } seconds && seconds >= -62135596800L && seconds <= 253402300799L
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(e.MtimeNanoseconds / 100)
            : null;

}

/// <summary>
/// T-F470: which of the helper's formats and filter read an archive of a detected format, given
/// the probe's <c>support_*</c> results; null when the helper cannot read it (tar.exe then does).
/// </summary>
internal static class HelperFormats
{
    private const int ArchiveOk = 0;
    private static readonly string[] Containers = ["tar", "cpio", "7zip", "rar", "rar5", "cab"];
    private static readonly string[] CharsetFormats = ["tar", "cpio", "rar", "cab"];
    private static readonly string[] LocaleFormats = ["iso9660", "ar"];

    /// <summary>T-F576 stage C: the "--locale" values, the C runtime's ".UTF8" and ".ACP".</summary>
    internal const string Utf8Locale = "utf8";
    internal const string AnsiLocale = "acp";

    /// <summary>How a run's names are decoded: by no setting, libarchive's hdrcharset, or the C runtime's locale.</summary>
    internal enum NameSetting
    {
        None,
        HeaderCharset,
        Locale,
    }

    private const string FormatSwitch = "--format";

    /// <summary>The "--format" and "--filter" arguments for <paramref name="format"/>, or null.</summary>
    internal static IReadOnlyList<string>? ArgumentsFor(ArchiveFormat format, IReadOnlyDictionary<string, int?> capabilities)
    {
        (string[] formats, string? filter) = format switch
        {
            ArchiveFormat.Tar => (["tar"], null),
            ArchiveFormat.Cpio => (["cpio"], null),
            ArchiveFormat.SevenZip => (["7zip"], null),
            ArchiveFormat.Rar => (["rar", "rar5"], null),
            ArchiveFormat.Cab => (["cab"], null),
            ArchiveFormat.Iso => (["iso9660"], null),
            ArchiveFormat.Ar => (["ar"], null),
            // A gzip's content is checked first (OpenAsync); another stream's is not known before it
            // is read, so every container the helper has.
            ArchiveFormat.GZip => (["tar", "cpio"], "gzip"),
            ArchiveFormat.Bz2 => (Containers, "bzip2"),
            ArchiveFormat.Xz => (Containers, "xz"),
            ArchiveFormat.Zstd => (Containers, "zstd"),
            ArchiveFormat.Lzma => (Containers, "lzma"),
            ArchiveFormat.Compress => (Containers, "compress"),
            ArchiveFormat.Lzip => (Containers, "lzip"),
            _ => (Array.Empty<string>(), (string?)null),
        };
        if (formats.Length == 0 || (filter is not null && !Ok(capabilities, filter)) || !formats.All(f => Ok(capabilities, f)))
            return null;
        return filter is null
            ? [FormatSwitch, string.Join(',', formats)]
            : [FormatSwitch, string.Join(',', formats), "--filter", filter];
    }

    /// <summary>
    /// T-F576 stage C: how the names of a run with these arguments are decoded - ISO 9660 and ar by the
    /// C runtime's locale ("--locale"), which the helper takes only for them.
    /// </summary>
    internal static NameSetting NamesSetBy(IReadOnlyList<string> formatArguments)
    {
        int at = formatArguments.ToList().IndexOf(FormatSwitch);
        string[] formats = at >= 0 && at + 1 < formatArguments.Count ? formatArguments[at + 1].Split(',') : [];
        if (formats.Length > 0 && formats.All(LocaleFormats.Contains))
            return NameSetting.Locale;
        return formats.Any(CharsetFormats.Contains) ? NameSetting.HeaderCharset : NameSetting.None;
    }

    /// <summary>
    /// T-F576 stage C: "--format raw" over the stream's one filter, for a bzip2, xz or lzip stream of one
    /// file; null for another format or where the probe lacks raw or the filter. A single .Z or LZMA
    /// stream is not offered: neither carries a checksum (measured: a cut .Z reads short, without an error).
    /// </summary>
    internal static IReadOnlyList<string>? RawArgumentsFor(ArchiveFormat format, IReadOnlyDictionary<string, int?> capabilities) =>
        format is ArchiveFormat.Bz2 or ArchiveFormat.Xz or ArchiveFormat.Lzip ? HeadArgumentsFor(format, capabilities) : null;

    /// <summary>
    /// T-F576 stage C: raw over the stream's filter, for the helper's head of a compressed stream whose
    /// content is not known until it is read (bzip2, xz, lzip, .Z, LZMA); null where the probe lacks either.
    /// </summary>
    internal static IReadOnlyList<string>? HeadArgumentsFor(ArchiveFormat format, IReadOnlyDictionary<string, int?> capabilities)
    {
        string? filter = format switch
        {
            ArchiveFormat.Bz2 => "bzip2",
            ArchiveFormat.Xz => "xz",
            ArchiveFormat.Lzip => "lzip",
            ArchiveFormat.Compress => "compress",
            ArchiveFormat.Lzma => "lzma",
            _ => null,
        };
        return filter is not null && Ok(capabilities, "raw") && Ok(capabilities, filter) ? [FormatSwitch, "raw", "--filter", filter] : null;
    }

    /// <summary>The name a refusal gives a stream format of one file.</summary>
    internal static string StreamFormatName(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Compress => "compress (.Z)",
        ArchiveFormat.Lzma => "LZMA (.lzma)",
        _ => format.ToString(),
    };

    /// <summary>Whether the helper's containers read an archive that starts so: 7z, RAR, CAB or a binary cpio.</summary>
    internal static bool ContainersRead(ReadOnlySpan<byte> start) =>
        start.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) || start.StartsWith("Rar!\u001A\u0007"u8)
        || start.StartsWith("MSCF"u8) || start.StartsWith((ReadOnlySpan<byte>)[0xC7, 0x71]) || start.StartsWith((ReadOnlySpan<byte>)[0x71, 0xC7]);

    private static bool Ok(IReadOnlyDictionary<string, int?> capabilities, string name) =>
        capabilities.TryGetValue(name, out int? rc) && rc == ArchiveOk;
}
