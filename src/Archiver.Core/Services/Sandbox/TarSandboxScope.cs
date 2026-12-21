using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// Disposable orchestration tying the AppContainer profile, quarantine ACLs and a Job Object
/// into one scope per archive operation. <see cref="ListNamesAsync"/> and <see cref="ExtractAsync"/>
/// are the only ways a sandboxed tar.exe runs — T-F49's whole-archive pre-scan and, only if that
/// passes, the extraction itself, within the same scope, and ListEntriesAsync with
/// <c>needsOutputDir: false</c> (no "out\" folder or ACE at all, since listing never writes).
/// T-F233: tar.exe reads the archive only as an inherited stdin handle ("-f -") that Pakko
/// opened itself. The AppContainer gets no path to the user's file and no ACE on it — the
/// hardlink staging this replaced rewrote the original's DACL — and the archive stays open
/// read-only, sharing read only, for the whole scope, so the bytes the pre-scan checked are the
/// bytes extraction reads.
/// </summary>
internal sealed partial class TarSandboxScope : IDisposable
{
    private const string TarExecutablePath = @"C:\Windows\System32\tar.exe"; // NOSONAR: S1075 — CLAUDE.md's Hard Constraints mandate this exact absolute path, never PATH-resolved (PATH-hijack resistance); moving it to config would reopen that risk
    // Per tar.exe process. A decoder allocates the whole dictionary up front (7-Zip allows up to
    // 1.5 GB, zstd --long=31 2 GB, RAR5 up to 4 GB), and single-threaded decompression of a
    // multi-GB .tar.xz takes well over the old 5 CPU minutes, so the old limits of 512 MB and
    // five minutes refused real archives. Raised on 2026-09-25 at the user's request. The limits
    // cap, they do not reserve, and cancellation stays the way out of a slow run.
    private static readonly long RamLimitBytes = MemoryBudget.ThisMachine;

    // Decompression time follows the data, so the CPU-time cap does too: at least an hour, plus a
    // minute per 10 MB of archive. It only stops a crafted archive that spins; archive creation
    // runs without this sandbox and has no time limit at all.
    private const long BytesPerCpuMinute = 10L * 1024 * 1024;
    private const int MinimumCpuMinutes = 60;

    /// <summary>At least 60 minutes, or one minute per 10 MiB of <paramref name="archiveBytes"/>.</summary>
    internal static TimeSpan CpuTimeLimitFor(long archiveBytes) =>
        TimeSpan.FromMinutes(Math.Max(MinimumCpuMinutes, archiveBytes / BytesPerCpuMinute));

    // tar.exe runs with the quarantine root as its current directory and extracts into this
    // relative folder — no user-profile path appears in its command line.
    private const string OutputFolderName = "out";
    // T-F171: the second, first-copy pass extracts beside "out", never into it.
    private const string FirstCopyFolderName = "first";
    // T-F410: the names an extraction is limited to, read by tar.exe ("-T"), beside "out".
    private const string MemberListFolderName = "list";

    // T-F470: the archive helper runs from a copy in "bin" (read-execute for the sandbox), reads
    // archiveint.dll by its absolute path, and takes its selection from "list".
    private const string ArchiveintPath = @"C:\Windows\System32\archiveint.dll"; // NOSONAR: S1075 — the helper loads exactly this system DLL by absolute path; its signature is checked here
    private const string HelperFolderName = "bin";
    private const string HelperFileName = "Archiver.ArchiveHelper.exe";
    private const string SelectionFileName = "sel.txt";
    // A listing of 4,000,000 entries with long names stays far below this; it bounds what a
    // compromised helper can make Pakko read.
    private const long MaxHelperStdOutBytes = 1L << 30;
    // T-F529: what a "-t" line holds besides its name ("\r\n"), and a "-tv" line besides its name
    // (type and mode, links, owner, group, size, date: about 45 bytes measured; 256 are allowed, from
    // when the owner and group were printed as names, before batch 5j's --numeric-owner).
    private const int PlainLineExtraBytes = 2;
    private const int VerboseLineExtraBytes = 256;
    // T-F529: one "-tv" line - a name Windows can write is at most 32,767 UTF-16 units: 3 UTF-8 bytes
    // each, 12 once tar.exe escapes every byte as \ooo, plus the columns before it. T-F543: an archive's
    // owner or group can be longer (libarchive 3.5.2 takes a 900 KiB one); such a line is refused as
    // a listing line too long (T-F549: its own text, not the names-in-total limit).
    private const int MaxVerboseLineBytes = 1 << 20;

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;

    // "tar:" scopes the option to the tar reader; 7z/rar/zip ignore it (confirmed 2026-09-25).
    private const string Utf8HeaderOption = "tar:hdrcharset=UTF-8";
    private const string NotUtf8HeaderMessage = "Pathname can't be converted from UTF-8";
    private const string UnreadableNameMessage = "empty or unreadable filename";

    private readonly SafeSidHandle _sid;
    // Null in a scope that writes an archive (T-F576): it reads none.
    private readonly FileStream? _archive;

    private FileStream Archive => _archive ?? throw new InvalidOperationException("This scope writes an archive; it reads none.");

    /// <summary>
    /// The most bytes the archive may decompress to: its length times the compression-bomb ratio
    /// (<see cref="ArchiveEntrySecurity.MaxCompressionRatio"/>), short of overflow.
    /// </summary>
    internal long DecompressedBound =>
        Math.Min(long.MaxValue / ArchiveEntrySecurity.MaxCompressionRatio, Archive.Length) * ArchiveEntrySecurity.MaxCompressionRatio;

    // Null until the first listing decides it (see ListAsync).
    private bool? _utf8Headers;

    // T-F470: the helper this scope may run (null: tar.exe only), and the SHA-256 of its copy in "bin".
    private readonly string? _helperSource;
    private byte[]? _helperHash;
    private readonly Lock _helperCopyGate = new();

    /// <summary>T-F470: the signature check archiveint.dll passes before the first helper run; a test may replace it.</summary>
    internal Func<string, bool> VerifyArchiveint { get; set; } = TarSignatureVerifier.Verify;

    // T-F550: the lines this scope's "-t" printed (T-F465 checks a name sent back against them); null
    // until a listing that kept them succeeds.
    private TarPrintedNames? _printedNames;

    /// <summary>
    /// T-F550: whether the next "-t" keeps its printed lines, so that sending names back to tar.exe
    /// (a selection, a filtered test) needs no second "-t". Set by the reader before its listing: a
    /// selection's extraction or scan, a filtered test. Off, a listing keeps only the names (T-F539), and
    /// a name sent back after all (the first copies of a duplicate) reads the lines with a second "-t".
    /// </summary>
    internal bool KeepsPrintedNames { get; set; }

    /// <summary>T-F550: how many "-t" runs this scope made; read by tests.</summary>
    internal int NameListingRuns { get; private set; }

    internal bool HoldsPrintedNames => _printedNames is not null;

    // T-F523: this scope's own AppContainer, deleted with it.
    private readonly AppContainerProfile _profile;

    // T-F524: the helper's copy stays under %TEMP% when the quarantine is next to the destination,
    // never in a folder of the user's. T-F546: and never in the quarantine at all - Windows can keep
    // the image open after the helper ends (an emulated x64 helper on ARM64 does, measured on the
    // canary), and a delete stopped at it kept the extracted files with it.
    /// <summary>The folder of the helper's copy, once a run made it (tests look at the copy).</summary>
    internal string? HelperRoot { get; private set; }

    internal const string SandboxNamePrefix = "Pakko.Tar.";

    /// <summary>
    /// T-F523: the name of the AppContainer profile of the scope rooted at <paramref name="quarantineRoot"/>:
    /// "Pakko.Tar." and 24 hex (96 bits) of the root's unique part, 34 characters. A packaged process
    /// (the installed app) may give a profile name 50 (measured: 51 is E_INVALIDARG), so the owner tag
    /// goes in the profile's display name, where <see cref="AppContainerProfile.SweepStale"/> reads it.
    /// </summary>
    internal static string SandboxNameFor(string quarantineRoot) =>
        SandboxNamePrefix + Path.GetFileName(quarantineRoot)[^32..^8];

    // Once per process, before its first scope: the profiles of runs that were killed. A failed sweep
    // is not remembered (PublicationOnly), so it never fails every later scope of the process.
    private static readonly Lazy<bool> StaleProfilesSwept = new(SweepStaleProfiles, LazyThreadSafetyMode.PublicationOnly);

    private static bool SweepStaleProfiles()
    {
        AppContainerProfile.SweepStale(SandboxNamePrefix, TempOwner.IsRunningHere);
        return true;
    }

    /// <summary>Null when this scope was created with needsOutputDir: false (listing only).</summary>
    public string? OutputDirectory { get; private set; }

    /// <summary>The operation-scoped quarantine directory (contains "out\" if present) — deleted whole by Dispose().</summary>
    public string QuarantineRoot { get; private set; }

    /// <summary>T-F555: this scope's AppContainer profile, named once from the root it was made with; after
    /// <see cref="MoveQuarantineToTemp"/> the root no longer names it.</summary>
    internal string SandboxName => _profile.Name;

    /// <summary>T-F524: the quarantine is next to the destination, not under %TEMP%.</summary>
    internal bool NearDestination { get; private set; }

    /// <summary>
    /// T-F441: tar.exe's output encoding, read once for this scope, so a listing's lines and the
    /// octal escapes inside them (T-F418) are decoded in the same code page.
    /// </summary>
    public System.Text.Encoding OutputEncoding { get; }

    // T-F467: the machine's pages, read once, so this scope's output, command line and raw header
    // names come from one snapshot.
    private readonly MachinePages _machine = MachinePages.Current;

    private uint CommandLinePage => (uint)TextBoundaries.TarExeCommandLine(_machine).CodePage;

    private TarSandboxScope( // NOSONAR: S107 — private, called once from CreateAsync with what it built; a parameter object would only rename the list
        SafeSidHandle sid, AppContainerProfile profile, string quarantineRoot, FileStream? archive, string? outputDirectory,
        System.Text.Encoding? outputEncoding, string? helperSource, bool nearDestination)
    {
        NearDestination = nearDestination;
        _profile = profile;
        _helperSource = helperSource;
        OutputEncoding = outputEncoding ?? TextBoundaries.TarExeOutput(_machine).Lenient;
        _sid = sid;
        QuarantineRoot = quarantineRoot;
        _archive = archive;
        OutputDirectory = outputDirectory;
    }

    // Extractions whose destination allows it are rooted next to it instead (T-F524,
    // QuarantineLocation); everything else here. No folder above a quarantine root needs an entry
    // for the sandbox: an AppContainer token keeps "Bypass traverse checking" (measured on Windows 11
    // 26300 and Windows 10 19045, T-F524; T-F52's reading that every ancestor needed one was wrong).
    private static readonly string SandboxParentDirectory = Path.Combine(Path.GetTempPath(), "PakkoTarSandbox");

    /// <summary>
    /// Opens the archive (read-only, sharing read only), then sets up a fresh operation-scoped
    /// quarantine directory beneath <see cref="SandboxParentDirectory"/> — with an "out\" folder
    /// if needed — ACL'd to a new AppContainer profile of this scope's own, deleted with it (T-F523).
    /// The final move
    /// from "out\" to the user's destination happens later, at Pakko's normal process identity.
    /// T-F470: a non-null helperSource is the archive helper this scope may run (<see cref="RunHelperAsync"/>).
    /// T-F524: a non-null <paramref name="nearFolder"/> (<see cref="QuarantineLocation.NearDestination"/>)
    /// holds the quarantine instead, in a new folder of the user's own.
    /// </summary>
    public static Task<TarSandboxScope> CreateAsync(
        string archivePath, bool needsOutputDir, CancellationToken cancellationToken, System.Text.Encoding? outputEncoding = null,
        string? helperSource = null, string? nearFolder = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Checked once per scope (covers every tar.exe run made through it — the pre-scan and
        // the extraction both use the same scope) rather than once per tar.exe launch. This is
        // the correct choke point: SandboxedProcessLauncher itself is generic (it also launches
        // plain cmd.exe in its own unit tests), so it cannot assume "the target is always
        // tar.exe" the way this scope — which always launches the one hardcoded TarExecutablePath
        // constant — can. Cheap, defense-in-depth only; TOCTOU between this check and the actual
        // launch means it is not load-bearing against a real attacker (see TASKS.md's T-F52 entry).
        if (!TarSignatureVerifier.Verify(TarExecutablePath))
            throw new TarSignatureVerificationException(TarExecutablePath);

        // Opened first: nothing is created on disk for an archive that cannot be opened.
        FileStream archive = OpenArchive(archivePath);

        // T-F442: tar.exe reads an ISO cut before its root directory as an empty archive, exit 0.
        // Checked on the handle tar.exe will read, so the verdict is about the same bytes. A read
        // error (a failing USB stick or share) must not leave the handle open until finalization.
        bool cut;
        try
        {
            cut = ArchiveFormatDetector.IsDiscImageCut(archive);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
        if (cut)
        {
            archive.Dispose();
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.CannotReadArchive,
                "the disc image ends before the end of the volume it declares (the file is incomplete)"));
        }

        return Task.FromResult(Build(archive, needsOutputDir, outputEncoding, helperSource, nearFolder));
    }

    /// <summary>
    /// T-F576: a scope for one creation by the archive helper: a new quarantine root under %TEMP% (the
    /// helper's working folder; nothing of the user's is written there), this scope's own AppContainer,
    /// and no archive to read. The helper gets the archive it writes as a handle Pakko opened
    /// (<see cref="RunWriterAsync"/>), so no folder of the user's gets an entry for the sandbox, but the
    /// 7z writer's spool folder (<see cref="SpoolIn"/>).
    /// </summary>
    public static TarSandboxScope CreateForWriter(string helperSource) =>
        Build(archive: null, needsOutputDir: false, outputEncoding: null, helperSource, nearFolder: null);

    // The quarantine root, its own AppContainer, and the output folder. Owns archive: a failure here
    // disposes it, since no Dispose() of the scope will ever run.
    private static TarSandboxScope Build(
        FileStream? archive, bool needsOutputDir, System.Text.Encoding? outputEncoding, string? helperSource, string? nearFolder)
    {
        // Owned by this method until the scope object exists (the very last statement) — any
        // failure before that must release them itself, since no Dispose() will ever run.
        SafeSidHandle? sid = null;
        string? quarantineRoot = null;
        AppContainerProfile? profile = null;
        try
        {
            _ = StaleProfilesSwept.Value;
            if (nearFolder is null)
            {
                quarantineRoot = NewRootInTemp();
            }
            else
            {
                TempOwner.SweepStale(nearFolder, QuarantineLocation.RootPrefix, "", TempScope.Destination with { TakeBack = true });
                string root = Path.Combine(nearFolder, TempOwner.NewName(QuarantineLocation.RootPrefix));
                QuarantineAcl.CreatePrivateFolder(root);
                quarantineRoot = root;
                new DirectoryInfo(root).Attributes |= FileAttributes.Hidden;
            }

            // T-F523: a sandbox of this scope's own; created last, so a failure above leaves no profile.
            var created = new AppContainerProfile(SandboxNameFor(quarantineRoot));
            created.Create(TempOwner.CurrentTag);
            profile = created;
            sid = profile.GetSid();
            QuarantineAcl.GrantTraverseListReadAttributes(quarantineRoot, sid);

            string? outDir = null;
            if (needsOutputDir)
            {
                outDir = Path.Combine(quarantineRoot, OutputFolderName);
                Directory.CreateDirectory(outDir);
                QuarantineAcl.GrantModify(outDir, sid);
            }

            return new TarSandboxScope(sid, profile, quarantineRoot, archive, outDir, outputEncoding, helperSource, nearFolder is not null);
        }
        catch (Exception ex)
        {
            // Found 2026-09-24: a setup failure used to leave a half-built quarantine behind.
            archive?.Dispose();
            sid?.Dispose();
            if (quarantineRoot is not null)
                try { Directory.Delete(quarantineRoot, recursive: true); } catch { /* best-effort cleanup */ }
            _ = profile?.TryDelete(); // only one this method created; the sweep takes it otherwise

            // AppContainer/ACL/attribute-list setup can fail at runtime (e.g. group policy
            // blocking profile creation) — fail closed as an ordinary per-archive error, never
            // an unhandled crash. Callers catch this the same way as TarSignatureVerificationException.
            if (ex is InvalidOperationException)
                throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
            throw;
        }
    }

    /// <summary>T-F576: makes <paramref name="folder"/> the sandbox's temporary folder, where the 7z
    /// writer spools the compressed stream until the end (T-F342): the sandbox may change it, and the
    /// profile's own temporary folder leads there (<see cref="AppContainerProfile.RedirectTemp"/>).</summary>
    internal void SpoolIn(string folder)
    {
        GrantOrFailSetup(() => QuarantineAcl.GrantModify(folder, _sid));
        try
        {
            _profile.RedirectTemp(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
    }

    // T-F628: the folder above the roots in %TEMP% is private as they are, so a %TEMP% other accounts may
    // write in lets them nothing beside the quarantines and the helper's copy. One an older Pakko made with
    // %TEMP%'s entries is given that DACL; one owned by neither the user, Administrators (an elevated
    // Pakko made it) nor SYSTEM is refused.
    private static void EnsureSandboxParent()
    {
        try
        {
            QuarantineAcl.CreatePrivateFolder(SandboxParentDirectory);
            return;
        }
        catch (IOException) when (Directory.Exists(SandboxParentDirectory))
        {
            // Made by an earlier run: its DACL is written below.
        }
        if (!OperatingSystem.IsWindows() || !QuarantineAcl.MakePrivateIfTrusted(SandboxParentDirectory))
            throw new IOException($"'{SandboxParentDirectory}' belongs to another account.");
    }

    private static string NewRootInTemp()
    {
        EnsureSandboxParent();
        // T-F263: a killed run's quarantine holds the archive's plaintext; the next one removes it.
        // Older quarantines are named by a GUID alone, so only their age can tell.
        TempOwner.SweepStale(SandboxParentDirectory, "", "", TempScope.LocalTemp(TimeSpan.FromDays(1)) with { TakeBack = true });
        string root = Path.Combine(SandboxParentDirectory, TempOwner.NewName(""));
        // T-F628: private as one next to a destination. %TEMP% moved to another drive gives the user only
        // Modify there: no WRITE_OWNER, so no file could leave with the sandbox's label taken off, and
        // whoever the drive lets in could write into the quarantine.
        QuarantineAcl.CreatePrivateFolder(root);
        return root;
    }

    /// <summary>
    /// T-F526: moves a quarantine next to the destination, whose out folder the sandbox was refused every
    /// write in (Controlled Folder Access, switched on by a channel <see cref="QuarantineLocation"/> cannot
    /// read), to a new root under %TEMP%, as one made there: the same sandbox, traverse on the root, Modify
    /// on a new out folder. The old root is removed. Only between runs: nothing of it is in use.
    /// </summary>
    internal void MoveQuarantineToTemp()
    {
        if (!NearDestination || OutputDirectory is null)
            throw new InvalidOperationException("Only an extraction's quarantine next to its destination moves.");
        string old = QuarantineRoot;
        string? root = null;
        try
        {
            root = NewRootInTemp();
            string outDir = Path.Combine(root, OutputFolderName);
            QuarantineAcl.GrantTraverseListReadAttributes(root, _sid);
            Directory.CreateDirectory(outDir);
            QuarantineAcl.GrantModify(outDir, _sid);
            QuarantineRoot = root;
            OutputDirectory = outDir;
            NearDestination = false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (root is not null)
                _ = TempOwner.TryRemoveQuarantine(root); // best-effort: swept with %TEMP%'s quarantines
            // An IOException, as the refusal it replaces: the extraction's own catch reports it.
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        _ = TempOwner.TryRemoveQuarantine(old); // false: held, swept by the next scope there
    }

    // Read-only, sharing read only: no writer can change the archive and no one can rename or
    // delete it while the scope holds it. A file another program is still writing (a download
    // in progress) cannot be opened this way — refused rather than read while it changes.
    private static FileStream OpenArchive(string archivePath)
    {
        try
        {
            var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (archive.CanSeek)
                return archive;
            // T-F475: a device (\\.\NUL) opens but is no file; tar.exe would read it as an empty archive.
            archive.Dispose();
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.SourceNotFound, archivePath));
        }
        catch (IOException ex) when (CoreMessages.IsSharingViolation(ex))
        {
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.ArchiveInUse, archivePath), ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.CannotOpenArchive, CoreMessages.Detail(ex)), ex);
        }
    }

    /// <summary>
    /// T-F513: the most entries a listing may name (one line each); more fails the run with
    /// <see cref="ArchiveLimits.TooManyEntries"/>. Lowered only by tests.
    /// </summary>
    internal int EntryLimit { get; set; } = ArchiveLimits.MaxEntries;

    /// <summary>
    /// T-F529: the most characters a listing's names may have together; more fails the run with
    /// <see cref="ArchiveLimits.CatalogTooLarge"/>. Lowered only by tests.
    /// </summary>
    internal int NameCharLimit { get; set; } = ArchiveLimits.MaxCatalogNameChars;

    /// <summary>
    /// Lists the archive's names ("-t", T-F418's <see cref="TarNames.ReadListing"/>: null when a line
    /// cannot be read back); its "-tv" lines come through <see cref="ListVerboseAsync"/>. T-F539: read
    /// a line at a time, only the names kept.
    /// </summary>
    public async Task<(int ExitCode, string[]? Names, string StdErr)> ListNamesAsync(CancellationToken cancellationToken)
    {
        if (_utf8Headers is not null)
            return await RunNameListingAsync(cancellationToken).ConfigureAwait(false);

        // T-F204: tar headers carry no charset; libarchive reads them as the OEM code page, so a
        // GNU tar or 7-Zip archive with UTF-8 names was extracted under mojibake names. 7-Zip's
        // rule: UTF-8 when every name is valid UTF-8, else the OEM page. libarchive reports
        // invalid UTF-8 under hdrcharset=UTF-8 with this exact message (a valid UTF-8 name it
        // merely cannot show gives only "unreadable filename" — confirmed 2026-09-25). Decided
        // once, on the first listing, and used for every later run of this scope.
        _utf8Headers = true;
        (int ExitCode, string[]? Names, string StdErr) result = await RunNameListingAsync(cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0)
            return result;

        // Valid UTF-8 names this code page cannot show: reading them as OEM would only produce
        // other, wrong names, so this failure is the answer. Any other failure — invalid UTF-8, or
        // a tar.exe (another Windows build's bsdtar) that rejects the option or words its errors
        // differently — falls back to the plain reading used before fix phase 4.
        // T-F305: under GNU magic ("ustar  \0", 7-Zip's and GNU tar's default) invalid UTF-8 gives
        // only "unreadable filename" too, so the tar's own header bytes decide — read directly, or
        // through gzip (T-F310). Under bzip2, xz or zstd it stays refused rather than risk mojibake.
        if (result.StdErr.Contains(UnreadableNameMessage, StringComparison.Ordinal)
            && !result.StdErr.Contains(NotUtf8HeaderMessage, StringComparison.Ordinal)
            && await Task.Run(() => AreHeaderNamesUtf8(cancellationToken), cancellationToken).ConfigureAwait(false) != false)
            return result;

        _utf8Headers = false;
        return await RunNameListingAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int ExitCode, string[]? Names, string StdErr)> RunNameListingAsync(CancellationToken cancellationToken)
    {
        var names = new TarNames.ListingNames(OutputEncoding);
        TarPrintedNames? printed = KeepsPrintedNames ? new TarPrintedNames() : null;
        _printedNames = null;
        (int exitCode, string stdErr) = await RunNameListingAsync(
            printed is null ? names.OnLine : line => { names.OnLine(line); printed.Add(line); }, cancellationToken).ConfigureAwait(false);
        if (exitCode == 0)
            _printedNames = printed;
        return (exitCode, exitCode == 0 ? names.ToNames() : [], stdErr);
    }

    private async Task<(int ExitCode, string StdErr)> RunNameListingAsync(StdOutLineHandler onLine, CancellationToken cancellationToken)
    {
        NameListingRuns++;
        (int exitCode, _, string stdErr) = await RunAsync("-t", [], cancellationToken, stdOutLines: ListingLines(onLine)).ConfigureAwait(false);
        return (exitCode, stdErr);
    }

    // The run's StdOutLimit counts every byte first; this reader's own total never comes into play.
    private static StdOutLines ListingLines(StdOutLineHandler onLine) =>
        new StdOutLines(onLine, MaxVerboseLineBytes, long.MaxValue, LastLineMayBeOpen: true,
            LineTooLong: () => ArchiveLimits.ListingLineTooLong(MaxVerboseLineBytes));

    /// <summary>
    /// T-F529: "-tv" handed over a line at a time (without its '\n'), never held as one text: at
    /// 1,000,000 entries the text and its lines were 300 MB of a list's peak. The header charset is
    /// the plain listing's, run first when nothing ran yet. Batch 5j: "--numeric-owner" prints the
    /// owner and group as numbers (3.8.9 and 3.5.2, every format, measured): as names, tar.exe prints
    /// them as they are, so a space moved the size and date columns (T-F94's total read 0) and a
    /// newline split an entry's line in two (T-F551).
    /// </summary>
    public async Task<(int ExitCode, string StdErr)> ListVerboseAsync(StdOutLineHandler onLine, CancellationToken cancellationToken)
    {
        if (_utf8Headers is null)
            await ListNamesAsync(cancellationToken).ConfigureAwait(false);
        (int exitCode, _, string stdErr) = await RunAsync("-tv", ["--numeric-owner"], cancellationToken, stdOutLines: ListingLines(onLine)).ConfigureAwait(false);
        return (exitCode, stdErr);
    }

    /// <summary>
    /// Extracts the archive, or only <paramref name="members"/>, into <see cref="OutputDirectory"/>;
    /// T-F561: stopped past <paramref name="declaredBytes"/>, what the listing says those entries hold.
    /// </summary>
    public async Task<(int ExitCode, string StdOut, string StdErr)> ExtractAsync(
        IReadOnlyList<string>? members, long declaredBytes, CancellationToken cancellationToken)
    {
        if (OutputDirectory is null)
            throw new InvalidOperationException("This scope was created without an output folder.");
        if (_utf8Headers is null)
            await ListNamesAsync(cancellationToken).ConfigureAwait(false);
        // T-F410: the names go in a file. Thousands of them would overflow the command line, and
        // "-T -" cannot carry them: stdin is the archive. No "-n": bsdtar 3.3.2 (Windows 10) takes it
        // only in c/r/u mode, and ExpandSelection lists every descendant of a folder anyway.
        string[] memberArguments = [];
        if (members is { Count: > 0 })
        {
            await EnsureSentAsListedAsync(members, cancellationToken).ConfigureAwait(false);
            memberArguments = ["-T", WriteMemberList(members)];
        }
        EnsureNotSealed(OutputDirectory);
        // T-F561: sealed also when the run is stopped past its limit; what it wrote stays, unreachable.
        try
        {
            return await RunAsync(
                "-x", ["-C", OutputFolderName, .. memberArguments], cancellationToken, writeLimit: declaredBytes).ConfigureAwait(false);
        }
        finally
        {
            Seal(OutputDirectory);
        }
    }

    /// <summary>
    /// T-F397: has tar.exe read every entry and write nothing ("-x -O": the contents go to its
    /// stdout, which is dropped). <paramref name="onContentBytes"/> gets the size of each piece.
    /// T-F410: non-empty <paramref name="members"/> reads only those entries ("-T", as
    /// <see cref="ExtractAsync"/>); non-empty <paramref name="excludedFiles"/> reads all but those
    /// files ("-X", each anchored to its whole name). The caller passes at most one of them.
    /// T-F561: stopped past <paramref name="declaredBytes"/>, what the listing says those files hold.
    /// </summary>
    public async Task<(int ExitCode, string StdErr)> TestAsync(
        Action<int> onContentBytes, IReadOnlyList<string>? members, IReadOnlyList<string>? excludedFiles, long declaredBytes,
        CancellationToken cancellationToken)
    {
        if (_utf8Headers is null)
            await ListNamesAsync(cancellationToken).ConfigureAwait(false);
        string[] subsetArguments = [];
        if (members is { Count: > 0 })
        {
            await EnsureSentAsListedAsync(members, cancellationToken).ConfigureAwait(false);
            subsetArguments = ["-T", WriteMemberList(members)];
        }
        else if (excludedFiles is { Count: > 0 })
        {
            await EnsureSentAsListedAsync(excludedFiles, cancellationToken).ConfigureAwait(false);
            subsetArguments = ["-X", WriteList("excludes.txt", excludedFiles.Select(TarExcludePattern.ForEntry))];
        }
        (int exitCode, _, string stdErr) = await RunAsync("-x", ["-O", .. subsetArguments], cancellationToken, onContentBytes,
            writeLimit: declaredBytes).ConfigureAwait(false);
        return (exitCode, stdErr);
    }

    /// <summary>
    /// T-F171: extracts the first entry matching each of <paramref name="members"/> ("-q") into a
    /// fresh folder beside <see cref="OutputDirectory"/>, and returns that folder. The main pass
    /// leaves only the last of several same-named entries; this recovers the first one.
    /// <paramref name="members"/> must be non-empty; each must be a validated pre-scan name.
    /// T-F561: stopped past <paramref name="declaredBytes"/>, the listed size of each first copy.
    /// </summary>
    public async Task<(string Directory, int ExitCode, string StdErr)> ExtractFirstOccurrencesAsync(
        IReadOnlyList<string> members, long declaredBytes, CancellationToken cancellationToken)
    {
        if (OutputDirectory is null)
            throw new InvalidOperationException("This scope was created without an output folder.");
        await EnsureSentAsListedAsync(members, cancellationToken).ConfigureAwait(false);
        string firstDir = Path.Combine(QuarantineRoot, FirstCopyFolderName);
        EnsureNotSealed(firstDir);
        Directory.CreateDirectory(firstDir);
        try
        {
            QuarantineAcl.GrantModify(firstDir, _sid);
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        // T-F52: libarchive cannot create a missing parent folder inside the AppContainer; T-F460:
        // by tar.exe's name for it ("d " keeps its space), as the main pass does.
        TarExeReader.PreCreateImplicitFolders(members, firstDir);
        try
        {
            (int exitCode, _, string stdErr) = await RunAsync(
                "-x", ["-q", "-C", FirstCopyFolderName, "--", .. members.Select(EscapeMemberPattern)], cancellationToken,
                writeLimit: declaredBytes).ConfigureAwait(false);
            return (firstDir, exitCode, stdErr);
        }
        finally
        {
            Seal(firstDir);
        }
    }

    /// <summary>
    /// T-F474: once a run that writes into <paramref name="folder"/> ends, the sandbox's entry comes off
    /// it and off everything in it, and nothing in it may keep one (<see cref="QuarantineFiles.EnsureSealed"/>).
    /// A later run of this scope (the first-copies run), or a process a run left behind, could otherwise
    /// rewrite a file, give it a second name or a named stream, or add a file, between the checks, the
    /// scan and the move. No run writes into a folder after this.
    /// </summary>
    private void Seal(string folder)
    {
        GrantOrFailSetup(() => QuarantineAcl.Revoke(folder, _sid));
        QuarantineFiles.EnsureSealed(folder);
        _sealed.Add(folder);
    }

    private void EnsureNotSealed(string folder)
    {
        if (_sealed.Contains(folder))
            throw new InvalidOperationException("The sandbox has already written this folder; it is sealed.");
    }

    private readonly HashSet<string> _sealed = [];

    /// <summary>
    /// T-F465: refuses unless every one of <paramref name="names"/> reaches tar.exe as the very bytes
    /// tar.exe printed for it in this scope's listing. A listed name decoded in another page than
    /// tar.exe's own can be another entry's name, and sending it takes that entry (measured: a
    /// selection extracted the other file, and a selection scan said Clean for a threat). The bytes,
    /// not the page, decide, so a later drift between the two pages is caught as well.
    /// </summary>
    /// <exception cref="TarArgumentEncodingException">A name tar.exe did not print in those bytes.</exception>
    private async Task EnsureSentAsListedAsync(IEnumerable<string> names, CancellationToken cancellationToken)
    {
        if (_utf8Headers is null)
            await ListNamesAsync(cancellationToken).ConfigureAwait(false);
        if (_printedNames is null)
        {
            // A scope that did not keep its listing's lines reads them now (T-F539's way); a listing
            // that fails gives none, and every name is then refused below.
            var printed = new TarPrintedNames();
            (int exitCode, _) = await RunNameListingAsync(printed.Add, cancellationToken).ConfigureAwait(false);
            _printedNames = exitCode == 0 ? printed : new TarPrintedNames();
        }
        string[] shown = [.. names];
        (string Key, byte[]? Sent)[] selection = [.. shown.Select(name => name.TrimEnd('/'))
            .Select(key => (key, TarCommandLineEncoding.Encode(key, CommandLinePage)))];
        if (TarNames.FirstUnreached(_printedNames, OutputEncoding, CommandLinePage, selection) is { } unreached)
            throw TarArgumentEncodingException.ListedNameUntrusted(EntryDiskName.StripLeadingDotSlash(shown[unreached]), CommandLinePage);
    }

    // The list in the quarantine, readable by the AppContainer, in the code page tar.exe reads
    // names in (T-F283's EncodeLines; measured 2026-10-17: UTF-8 or OEM bytes are "Not found in
    // archive"). A line starting with '-' is a name there, "-C" included (measured). Returns the
    // path relative to the quarantine root, tar.exe's working directory.
    private string WriteMemberList(IReadOnlyList<string> members) =>
        WriteList("members.txt", members.Select(EscapeMemberPattern));

    private string WriteList(string fileName, IEnumerable<string> lines)
    {
        string folder = Path.Combine(QuarantineRoot, MemberListFolderName);
        Directory.CreateDirectory(folder);
        try
        {
            QuarantineAcl.GrantReadExecute(folder, _sid);
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        string relativePath = Path.Combine(MemberListFolderName, fileName);
        File.WriteAllBytes(Path.Combine(QuarantineRoot, relativePath), TarCommandLineEncoding.EncodeLines(lines, CommandLinePage));
        return relativePath;
    }

    /// <summary>
    /// T-F284: tar.exe reads an extract member as a wildcard pattern, so the name "a[1].txt" selected
    /// "a1.txt". Each wildcard character goes into a one-character class, which matches only itself.
    /// '$' too: libarchive reads a trailing one as an end anchor ("cost$" took "cost"; measured
    /// 2026-10-18, T-F410's review). '^' needs nothing (measured). T-F418: '\' is doubled, since
    /// libarchive's pathmatch reads "\x" as x ("a\b.txt" named ab.txt); a class cannot hold it, as
    /// '\' escapes the closing ']' there ("a[\]b.txt" named nothing; measured on bsdtar 3.8.9).
    /// </summary>
    internal static string EscapeMemberPattern(string entryName)
    {
        if (entryName.AsSpan().IndexOfAny(@"[*?$\") < 0)
            return entryName;
        var escaped = new System.Text.StringBuilder(entryName.Length + 8);
        foreach (char c in entryName)
        {
            if (c is '[' or '*' or '?' or '$')
                escaped.Append('[').Append(c).Append(']');
            else if (c == '\\')
                escaped.Append(@"\\");
            else
                escaped.Append(c);
        }
        return escaped.ToString();
    }

    // One tar.exe run inside this scope's AppContainer, under a fresh Job Object (ActiveProcessLimit
    // = 1, RAM/CPU limits), reading the archive from its own handle with its own file position.
    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string mode, IReadOnlyList<string> arguments, CancellationToken cancellationToken, Action<int>? onStdOutDiscarded = null,
        StdOutLines? stdOutLines = null, long? writeLimit = null)
    {
        string[] headerCharset = _utf8Headers == true ? ["--options", Utf8HeaderOption] : [];
        bool plainListing = mode == "-t";
        int entryLimit = EntryLimit;
        int nameCharLimit = NameCharLimit;
        // T-F529: the names counted in bytes, never fewer than their characters.
        int lineExtraBytes = plainListing ? PlainLineExtraBytes : VerboseLineExtraBytes;
        long listingBytes = nameCharLimit + (long)entryLimit * lineExtraBytes;
        StdOutLimit? listingLimit = mode is "-t" or "-tv"
            ? new StdOutLimit(entryLimit, listingBytes,
                () => ArchiveLimits.TooManyEntries(entryLimit), () => ArchiveLimits.CatalogTooLarge(nameCharLimit))
            : null;
        SandboxJobObject job;
        try
        {
            job = SandboxJobObject.Create(RamLimitBytes, CpuTimeLimitFor(Archive.Length));
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }

        ByteCounter? stdErrRead = writeLimit is null ? null : new ByteCounter();
        using (job)
        using (SafeFileHandle stdIn = ReopenArchive())
        {
            using JobWriteLimit? written = writeLimit is { } limit ? JobWriteLimit.Start(job, limit, stdErrRead!) : null;
            (int exitCode, string? stdOut, string? stdErr) = await SandboxedProcessLauncher.RunAsync(
                TarExecutablePath,
                [mode, "-f", "-", .. headerCharset, .. arguments],
                new ProcessLaunchOptions(AppContainerSid: _sid, Job: job.Handle, StdIn: stdIn, WorkingDirectory: QuarantineRoot,
                    OutputEncoding: OutputEncoding, OnStdOutDiscarded: onStdOutDiscarded,
                    StdOutLimit: listingLimit,
                    StdOutLines: stdOutLines,
                    StdErrBytesRead: stdErrRead),
                cancellationToken)
                .ConfigureAwait(false);
            if (written is not null)
                EnsureWithinDeclared(written, FinishWatch(written));
            // T-F239: say which sandbox limit stopped tar.exe — its own words ("Cannot allocate
            // memory", or nothing at all for a CPU-time kill) blame the machine, not the sandbox.
            if (exitCode != 0)
                stdErr = DescribeLimitHit(job.ReadLimitHit(), RamLimitBytes, CpuTimeLimitFor(Archive.Length)) + stdErr;
            return (exitCode, stdOut, stdErr);
        }
    }

    private static bool FinishWatch(JobWriteLimit written)
    {
        try
        {
            return written.Finish();
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
    }

    // T-F561: an entry tar.exe listed smaller than its data (0 for a size that comes after the data).
    private static void EnsureWithinDeclared(JobWriteLimit written, bool over)
    {
        if (over)
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.ContentLargerThanDeclared,
                written.DeclaredBytes.ToString("N0", CultureInfo.CurrentCulture)));
    }

    /// <summary>
    /// T-F470: one archive helper run inside this scope's AppContainer, under a fresh Job Object, on
    /// the archive as stdin. <paramref name="output"/> takes every stdout line as it arrives and
    /// throws <see cref="ArchiveHelperProtocolException"/> at the first that breaks the protocol, which
    /// kills the helper. <paramref name="selection"/> (indices, increasing) goes to "list" as the
    /// helper's "--select". Returns the exit code, checked against the output, and which sandbox
    /// limit stopped the helper, if one did.
    /// </summary>
    public async Task<(ArchiveHelperExit Exit, string LimitHit)> RunHelperAsync(
        ArchiveHelperMode mode, IReadOnlyList<string> arguments, IReadOnlyList<long>? selection, ArchiveHelperOutput output,
        CancellationToken cancellationToken)
    {
        if (mode == ArchiveHelperMode.Extract && OutputDirectory is null)
            throw new InvalidOperationException("This scope was created without an output folder.");
        if (mode == ArchiveHelperMode.Extract)
            EnsureNotSealed(OutputDirectory!);
        string helper = EnsureHelperCopy();
        string[] selectArguments = [];
        if (selection is not null)
        {
            string folder = Path.Combine(QuarantineRoot, MemberListFolderName);
            Directory.CreateDirectory(folder);
            GrantOrFailSetup(() => QuarantineAcl.GrantReadExecute(folder, _sid));
            string relative = Path.Combine(MemberListFolderName, SelectionFileName);
            await File.WriteAllBytesAsync(Path.Combine(QuarantineRoot, relative), SelectionBytes(selection), cancellationToken).ConfigureAwait(false);
            selectArguments = ["--select", relative];
        }

        await using FileStream heldCopy = await HoldHelperCopyAsync(helper, cancellationToken).ConfigureAwait(false);

        SandboxJobObject job;
        try
        {
            job = SandboxJobObject.Create(RamLimitBytes, CpuTimeLimitFor(Archive.Length));
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        using (job)
        using (SafeFileHandle stdIn = ReopenArchive())
        {
            async Task<int> LaunchAsync()
            {
                (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
                    helper,
                    [mode.ToString().ToLowerInvariant(), .. arguments, .. selectArguments],
                    new ProcessLaunchOptions(AppContainerSid: _sid, Job: job.Handle, StdIn: stdIn, WorkingDirectory: QuarantineRoot,
                        StdOutLines: HelperLines(output.Feed),
                        DiscardStdErr: true),
                    cancellationToken)
                    .ConfigureAwait(false);
                return exitCode;
            }
            (ArchiveHelperExit Exit, string LimitHit) settled = await SettleHelperRunAsync(LaunchAsync(), output, job.ReadLimitHit, CpuTimeLimitFor(Archive.Length), RamLimitBytes).ConfigureAwait(false);
            if (mode == ArchiveHelperMode.Extract)
                Seal(OutputDirectory!);
            return settled;
        }
    }

    // The copy is read again right before each launch, through a handle held until the helper
    // ends and shared for reading only: it cannot be written, renamed or deleted between the
    // hash and the launch. bin\ itself is the sandbox's; a process of the same user can still
    // swap it, which is outside the threat model (SECURITY.md).
    private async Task<FileStream> HoldHelperCopyAsync(string helper, CancellationToken cancellationToken)
    {
        var heldCopy = new FileStream(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!(await SHA256.HashDataAsync(heldCopy, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(_helperHash))
                throw new CoreTextIOException(CoreMessages.Text(MessageCode.CannotReadArchive, "the archive helper's copy changed before it ran"));
            return heldCopy;
        }
        catch
        {
            await heldCopy.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// T-F622: one archive helper "decompress" run, as <see cref="RunHelperAsync"/> runs the others: this
    /// scope's AppContainer, a fresh Job Object with the same memory and processor-time limits, the archive
    /// as stdin (<paramref name="handles"/>' Archive, from <see cref="ReopenArchiveForHelper"/>, whose file
    /// pointer the helper's reads move). Raw's one stream, at most <paramref name="maxTotal"/> bytes, goes into
    /// the handles' DataPipe, the helper's stderr (<see cref="HelperDecompression"/> reads it).
    /// <paramref name="onStarted"/> runs once the helper holds its own copy of the pipe.
    /// </summary>
    public async Task<(ArchiveHelperExit Exit, string LimitHit)> RunDecompressorAsync(
        IReadOnlyList<string> rawArguments, (SafeFileHandle Archive, SafeFileHandle DataPipe) handles, long maxTotal, Action onStarted,
        ArchiveHelperOutput output, CancellationToken cancellationToken)
    {
        (SafeFileHandle stdIn, SafeFileHandle dataPipe) = handles;
        string helper = EnsureHelperCopy();
        await using FileStream heldCopy = await HoldHelperCopyAsync(helper, cancellationToken).ConfigureAwait(false);

        SandboxJobObject job;
        try
        {
            job = SandboxJobObject.Create(RamLimitBytes, CpuTimeLimitFor(Archive.Length));
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        using (job)
        {
            async Task<int> LaunchAsync()
            {
                (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
                    helper,
                    [ArchiveHelperMode.Decompress.ToString().ToLowerInvariant(), .. rawArguments,
                        "--max-total", maxTotal.ToString(CultureInfo.InvariantCulture)],
                    new ProcessLaunchOptions(AppContainerSid: _sid, Job: job.Handle, StdIn: stdIn, WorkingDirectory: QuarantineRoot,
                        StdOutLines: HelperLines(output.Feed), StdErrFile: dataPipe, OnProcessStarted: _ => onStarted()),
                    cancellationToken)
                    .ConfigureAwait(false);
                return exitCode;
            }
            return await SettleHelperRunAsync(LaunchAsync(), output, job.ReadLimitHit, CpuTimeLimitFor(Archive.Length), RamLimitBytes)
                .ConfigureAwait(false);
        }
    }

    /// <summary>T-F622: a handle of its own on the archive, for a helper's stdin its caller keeps.</summary>
    internal SafeFileHandle ReopenArchiveForHelper() => ReopenArchive();

    /// <summary>
    /// T-F622: where <paramref name="handle"/>'s file pointer stands, or null when Windows cannot say. Only
    /// a query: SetFilePointerEx reads the pointer and writes it back, and a read the helper makes in
    /// between, through the same file object, would be undone and its bytes read twice.
    /// </summary>
    internal static long? PositionOf(SafeFileHandle handle) =>
        NativeMethods.NtQueryInformationFile(handle, out _, out long position, sizeof(long), FilePositionInformation) >= 0 ? position : null;

    private const int FilePositionInformation = 14;

    /// <summary>
    /// T-F576: one archive helper "create" run in this scope's AppContainer, under a fresh Job Object
    /// with the memory limit and no processor-time limit: compressing takes the time the user's data
    /// takes, and a pause may hold the run for hours. <paramref name="archive"/> is the file the
    /// archive is written to, given to the helper as its stderr; <paramref name="feed"/> writes the
    /// entries to its stdin. Returns the exit code, checked against the output, and which sandbox
    /// limit stopped the helper, if one did. T-F647: <paramref name="onProcessorTime"/> is told, four times a
    /// second, the processor time the helper has used.
    /// </summary>
    public async Task<(ArchiveHelperExit Exit, string LimitHit)> RunWriterAsync(
        IReadOnlyList<string> arguments, SafeFileHandle archive, Func<Stream, CancellationToken, Task> feed, ArchiveHelperOutput output,
        long memoryLimitBytes, CancellationToken cancellationToken, Action<TimeSpan>? onProcessorTime = null)
    {
        string helper = EnsureHelperCopy();
        await using FileStream heldCopy = await HoldHelperCopyAsync(helper, cancellationToken).ConfigureAwait(false);

        SandboxJobObject job;
        try
        {
            job = SandboxJobObject.Create(memoryLimitBytes, cpuTimeLimit: null);
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
        using (job)
        {
            async Task<int> LaunchAsync()
            {
                (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
                    helper,
                    [ArchiveHelperMode.Create.ToString().ToLowerInvariant(), .. arguments],
                    new ProcessLaunchOptions(AppContainerSid: _sid, Job: job.Handle, WorkingDirectory: QuarantineRoot,
                        StdOutLines: HelperLines(output.Feed), StdInWriter: feed, StdErrFile: archive),
                    cancellationToken)
                    .ConfigureAwait(false);
                return exitCode;
            }
            using var ended = new CancellationTokenSource();
            Task telling = onProcessorTime is null ? Task.CompletedTask : TellProcessorTimeAsync(job, onProcessorTime, ended.Token);
            try
            {
                return await SettleHelperRunAsync(LaunchAsync(), output, job.ReadLimitHit, CpuTimeLimitFor(0), memoryLimitBytes).ConfigureAwait(false);
            }
            finally
            {
                // Before the job is closed: the telling reads it.
                await ended.CancelAsync().ConfigureAwait(false);
                await telling.ConfigureAwait(false);
            }
        }
    }

    private static async Task TellProcessorTimeAsync(SandboxJobObject job, Action<TimeSpan> tell, CancellationToken ended)
    {
        while (!ended.IsCancellationRequested)
        {
            await Task.Delay(ProcessorTimeInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!ended.IsCancellationRequested)
                tell(job.ProcessorTime());
        }
    }

    private static readonly TimeSpan ProcessorTimeInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>T-F549: the helper's stdout, a line at a time; a line over its protocol's limit is a
    /// breach of it, shown as the other breaches are (it was the launcher's English IOException).</summary>
    internal static StdOutLines HelperLines(StdOutLineHandler feed) =>
        new StdOutLines(feed, ArchiveHelperOutput.MaxLineBytes, MaxHelperStdOutBytes,
            LineTooLong: () => new ArchiveHelperProtocolException("an overlong line"));

    internal const string HelperProgram = "Archiver.ArchiveHelper.exe";

    /// <summary>
    /// How a helper run ended. A helper the job stopped leaves its output cut short or exits with a
    /// crash code: the job's record of the limit is then the cause, not a protocol breach. The job is
    /// asked once (reading its record consumes it), and only after a failed run.
    /// </summary>
    internal static async Task<(ArchiveHelperExit Exit, string LimitHit)> SettleHelperRunAsync(
        Task<int> run, ArchiveHelperOutput output, Func<SandboxJobObject.LimitHit> readLimitHit, TimeSpan cpuTimeLimit, long ramLimitBytes)
    {
        int exitCode;
        try
        {
            exitCode = await run.ConfigureAwait(false);
        }
        catch (IOException)
        {
            string killed = DescribeLimitHit(readLimitHit(), ramLimitBytes, cpuTimeLimit, HelperProgram);
            if (killed.Length == 0)
                throw;
            return (ArchiveHelperExit.Archive, killed);
        }
        if (exitCode == 0)
            return (output.Finish(exitCode), string.Empty);
        string limitHit = DescribeLimitHit(readLimitHit(), ramLimitBytes, cpuTimeLimit, HelperProgram);
        return limitHit.Length > 0 ? (ArchiveHelperExit.Archive, limitHit) : (output.Finish(exitCode), string.Empty);
    }

    // The first run copies the helper into "bin": the source is read once, and the copy is written
    // from the bytes that were hashed. archiveint.dll is checked the way tar.exe is (once per scope,
    // T-F401's catalog case included); Windows Update can replace it between two scopes. T-F624: runs
    // of one scope may start at once (bzip2's chunks), so the first copy is made under a lock.
    private string EnsureHelperCopy()
    {
        lock (_helperCopyGate)
            return EnsureHelperCopyLocked();
    }

    private string EnsureHelperCopyLocked()
    {
        string helperSource = _helperSource ?? throw new InvalidOperationException("This scope was created without the archive helper.");
        if (HelperRoot is null)
        {
            EnsureSandboxParent();
            HelperRoot = Path.Combine(SandboxParentDirectory, TempOwner.NewName(""));
        }
        string folder = Path.Combine(HelperRoot, HelperFolderName);
        string copy = Path.Combine(folder, HelperFileName);
        if (_helperHash is not null)
            return copy;
        if (!VerifyArchiveint(ArchiveintPath))
            throw new TarSignatureVerificationException(ArchiveintPath);
        byte[] bytes = File.ReadAllBytes(helperSource);
        Directory.CreateDirectory(folder);
        GrantOrFailSetup(() => QuarantineAcl.GrantReadExecute(folder, _sid));
        File.WriteAllBytes(copy, bytes);
        _helperHash = SHA256.HashData(bytes);
        return copy;
    }

    private static void GrantOrFailSetup(Action grant)
    {
        try
        {
            grant();
        }
        catch (InvalidOperationException ex)
        {
            throw new SandboxSetupException(CoreMessages.Text(MessageCode.SandboxSetupFailed, CoreMessages.Detail(ex)), ex);
        }
    }

    // ASCII decimal indices, one per line ending in '\n': the helper's selection file.
    internal static byte[] SelectionBytes(IReadOnlyList<long> selection)
    {
        var text = new System.Text.StringBuilder(selection.Count * 8);
        foreach (long index in selection)
            text.Append(index.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return System.Text.Encoding.ASCII.GetBytes(text.ToString());
    }

    internal static string DescribeLimitHit(SandboxJobObject.LimitHit hit, long ramLimitBytes, TimeSpan? cpuTimeLimit = null, string program = "tar.exe") => hit switch
    {
        SandboxJobObject.LimitHit.Memory =>
            $"The archive needs more memory than Pakko's sandbox allows {program} ({ramLimitBytes / (1024 * 1024)} MB). ",
        SandboxJobObject.LimitHit.CpuTime =>
            $"{program} used more processor time than Pakko's sandbox allows ({(cpuTimeLimit ?? CpuTimeLimitFor(0)).TotalMinutes:0} minutes). ",
        _ => string.Empty,
    };

    // Null when the header bytes cannot decide. A gzip stream is decompressed here, in Pakko's own
    // process, only to read the tar headers inside; nothing of it is kept or written. The bound is
    // the compression-bomb ratio: a longer expansion is left undecided, which keeps the refusal.
    private bool? AreHeaderNamesUtf8(CancellationToken cancellationToken)
    {
        Span<byte> magic = stackalloc byte[2];
        bool isGzip = RandomAccess.Read(Archive.SafeFileHandle, magic, 0) == magic.Length && magic[0] == 0x1F && magic[1] == 0x8B;
        if (!isGzip)
            return TarHeaderNames.AreAllUtf8(Archive.SafeFileHandle, cancellationToken);

        using var compressed = new FileStream(ReopenArchive(), FileAccess.Read);
        long maxDecompressedBytes = DecompressedBound;
        return TarHeaderNames.AreAllUtf8InGzip(compressed, maxDecompressedBytes, cancellationToken);
    }

    /// <summary>
    /// T-F441: a plain or gzip tar's names as its headers store them, decoded as this scope's
    /// listings read them (<see cref="TarHeaderNames.ReadNames(TarHeaderNames.ReadAt, bool, System.Text.Encoding, CancellationToken)"/>),
    /// to check tar.exe's listing against; null for another format, before the first listing, or
    /// when the headers cannot decide. The same bounded read as T-F305's: nothing is kept.
    /// </summary>
    public Task<IReadOnlyList<string>?> ReadHeaderNamesAsync(CancellationToken cancellationToken) =>
        _utf8Headers is not { } utf8Names
            ? Task.FromResult<IReadOnlyList<string>?>(null)
            : Task.Run(() => ReadHeaderNames(utf8Names, cancellationToken), cancellationToken);

    private IReadOnlyList<string>? ReadHeaderNames(bool utf8Names, CancellationToken cancellationToken)
    {
        System.Text.Encoding legacy = TextBoundaries.TarRawHeaderNames(_machine).Lenient;
        Span<byte> magic = stackalloc byte[2];
        bool isGzip = RandomAccess.Read(Archive.SafeFileHandle, magic, 0) == magic.Length && magic[0] == 0x1F && magic[1] == 0x8B;
        if (!isGzip)
            return TarHeaderNames.ReadNames(Archive.SafeFileHandle, utf8Names, legacy, cancellationToken);

        using var compressed = new FileStream(ReopenArchive(), FileAccess.Read);
        long maxDecompressedBytes = DecompressedBound;
        return TarHeaderNames.ReadNamesInGzip(compressed, maxDecompressedBytes, utf8Names, legacy, cancellationToken);
    }

    // A second handle to the same open file (not a new lookup by path), starting at offset 0 and
    // synchronous — the C runtime's stdin reads in tar.exe expect a non-overlapped handle.
    private SafeFileHandle ReopenArchive()
    {
        SafeFileHandle handle = NativeMethods.ReOpenFile(Archive.SafeFileHandle, GenericRead, FileShareRead, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.CannotReopenArchive, error.ToString(CultureInfo.InvariantCulture)));
        }
        return handle;
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _sid.Dispose();
        // T-F511's owner: links on their own; T-F527: what a run took from the user is taken back first.
        _ = TempOwner.TryRemoveQuarantine(QuarantineRoot); // false: held, swept by the next scope there
        if (HelperRoot is not null)
            try { if (Directory.Exists(HelperRoot)) Directory.Delete(HelperRoot, recursive: true); } catch { /* best-effort: swept with %TEMP%'s quarantines */ }
        // T-F523: every run of this scope has ended (each waits for its process, and its job kills
        // what is left when it closes), so nothing holds the profile's SID.
        _ = _profile.TryDelete(); // best-effort: the next process's sweep removes one Windows kept
    }

    private static partial class NativeMethods
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial SafeFileHandle ReOpenFile(
            SafeFileHandle hOriginalFile, uint dwDesiredAccess, uint dwShareMode, uint dwFlagsAndAttributes);

        [LibraryImport("ntdll.dll")]
        public static partial int NtQueryInformationFile(
            SafeFileHandle fileHandle, out IoStatusBlock ioStatusBlock, out long fileInformation, uint length, int fileInformationClass);

        [StructLayout(LayoutKind.Sequential)]
        public struct IoStatusBlock
        {
            public nint Status;
            public nuint Information;
        }
    }
}

/// <summary>
/// Thrown by <see cref="TarSandboxScope.CreateAsync"/> when tar.exe's Authenticode signature
/// check fails — fail-closed: this is treated as an ordinary per-archive error by callers, never
/// a silent fallback to running tar.exe unsandboxed or unverified.
/// </summary>
internal sealed class TarSignatureVerificationException(string tarExecutablePath) // NOSONAR: S3871 — deliberately internal, never escapes Archiver.Core's public surface (always caught and converted to ArchiveError, per this project's "services never throw to callers" rule); public would be pure API-surface bloat
    : Exception(CoreMessages.Text(MessageCode.TarSignatureVerificationFailed, tarExecutablePath).English), ICoreTextSource
{
    public CoreText Text { get; } = CoreMessages.Text(MessageCode.TarSignatureVerificationFailed, tarExecutablePath);
}

/// <summary>
/// Thrown by <see cref="TarSandboxScope.CreateAsync"/>/a scope's tar.exe run when
/// AppContainer profile/ACL/attribute-list/Job-Object setup fails (e.g. a Win32 security API
/// blocked by group policy) — fail-closed: treated as an ordinary per-archive error by callers,
/// never a silent fallback to unsandboxed extraction.
/// </summary>
internal sealed class SandboxSetupException(CoreText text, Exception innerException) // NOSONAR: S3871 — deliberately internal, never escapes Archiver.Core's public surface (see comment above)
    : Exception(text.English, innerException), ICoreTextSource
{
    public CoreText Text { get; } = text;
}
