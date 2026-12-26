using System.Diagnostics;
using System.Globalization;
using System.Text;
using Archiver.Core.Interfaces;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Text;

namespace Archiver.Core.Services;

/// <summary>
/// Extracts tar-family archives (tar, tar.gz, tar.bz2, tar.xz, tar.zst, tar.lzma, 7z, rar) via
/// the system's tar.exe, launched inside a Windows AppContainer (no network capability) with a
/// Job Object (ActiveProcessLimit = 1, RAM/CPU limits) — see TASKS.md's T-F52 entry for the full
/// design and DECISIONS.md for the empirical trail. Never throws to callers — all errors are
/// captured in ArchiveResult.Errors. Replaces the deleted TarProcessService.
/// </summary>
public sealed partial class TarSandboxedService : ITarService
{
    internal const string TarExecutablePath = @"C:\Windows\System32\tar.exe"; // NOSONAR: S1075 — CLAUDE.md's Hard Constraints mandate this exact absolute path, never PATH-resolved (PATH-hijack resistance); moving it to config would reopen that risk

    // The App's first window waits for DetectCapabilitiesAsync (App.xaml.cs starts it on the
    // thread pool, T-F347) — a hung tar.exe --version must not hang app launch indefinitely.
    private static readonly TimeSpan DetectionTimeout = TimeSpan.FromSeconds(5);

    // T-F342: nothing on screen waits for the 7z writer probe, and a timeout here used to read as
    // "this tar.exe has no 7z writer": on a loaded machine tar.exe can take longer than five
    // seconds to start. A run that gave no answer is asked once more before the caller is told so.
    private static readonly TimeSpan SevenZipWriterProbeTimeout = TimeSpan.FromSeconds(30);
    private const int SevenZipWriterProbeAttempts = 2;

    private readonly GroupPolicyOptions _policy;
    private readonly Func<Task<TarCapabilities>> _probe;
    private readonly Action? _beforeCreationLaunch;

    // T-F465: test seam - the page a scope reads tar.exe's output in, forced away from the system's so
    // the guard on names sent back to tar.exe can be seen working on any machine.
    internal System.Text.Encoding? ForcedTarOutputEncoding { get; init; }

    // T-F470: the archive helper this service reads with (tests); null leaves the choice to the gate.
    internal Sandbox.HelperSetup? Helper { get; init; }

    // T-F658: what a staged file is written through (tests: a disk that fails in the middle of one).
    internal Func<FileStream, Stream>? StagedThrough { get; init; }

    // T-F579: tar, tar.gz and tar.zst read by .NET first, T-F622 the tar in tar.xz and the rest too where the
    // helper decompresses them; false only in tests that pin the helper or tar.exe.
    internal bool InProcessReading { get; init; } = true;

    private Func<Task<TarCapabilities>>? ReadsInProcess => InProcessReading ? KnownCapabilitiesAsync : null;

    // T-F470: the process's one gate; null reads with tar.exe.
    private readonly Sandbox.ArchiveintGate? _gate;
    // The --version probe as the 7z writer question runs it: with the writer probe's patience.
    private readonly Func<Task<TarCapabilities>> _sevenZipReaderProbe;
    private readonly Func<Task<bool?>> _sevenZipWriterProbe;
    private readonly Lock _sevenZipWriterLock = new();
    private Task<bool?>? _sevenZipWriter;
    private readonly Lock _capabilitiesLock = new();
    private Task<TarCapabilities>? _knownCapabilities;

    /// <summary>Creates the service under the given Group Policy (T-F261: required, never defaulted).</summary>
    public TarSandboxedService(GroupPolicyOptions policy)
        : this(policy, () => DetectCapabilitiesAsync(TarExecutablePath))
    {
        _sevenZipReaderProbe = () => DetectCapabilitiesAsync(TarExecutablePath, SevenZipWriterProbeTimeout);
    }

    /// <summary>
    /// Creates the service reading through the process's <paramref name="gate"/> (T-F470). T-F576 batch 4b:
    /// where the gate reads with the archive helper, what this system reads and writes comes from the
    /// helper's probe of archiveint.dll, and whether it writes 7z from the helper's writer where that is
    /// trusted; tar.exe answers only where the helper does not.
    /// </summary>
    public TarSandboxedService(GroupPolicyOptions policy, Sandbox.ArchiveintGate gate)
        : this(policy)
    {
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
        _probe = () => CapabilitiesByGateAsync(gate, DetectionTimeout, () => DetectCapabilitiesAsync(TarExecutablePath));
        _sevenZipReaderProbe = () => CapabilitiesByGateAsync(gate, SevenZipWriterProbeTimeout,
            () => DetectCapabilitiesAsync(TarExecutablePath, SevenZipWriterProbeTimeout));
        _sevenZipWriterProbe = () => SevenZipWriterByGateAsync(gate);
    }

    // The App's first window waits for the capabilities (DetectionTimeout): a gate still probing by then
    // leaves this answer to tar.exe's version line, as before batch 4b.
    private static async Task<TarCapabilities> CapabilitiesByGateAsync(
        Sandbox.ArchiveintGate gate, TimeSpan patience, Func<Task<TarCapabilities>> byTarExe)
    {
        Sandbox.ArchiveintDecision decision;
        try
        {
            decision = await gate.DecideAsync().WaitAsync(patience).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return await byTarExe().ConfigureAwait(false);
        }
        return decision is { Helper: { } helper, DllVersion: { } version }
            ? Sandbox.HelperCapabilities.From(helper.Capabilities, version)
            : await byTarExe().ConfigureAwait(false);
    }

    // A trusted helper writer answers by its probe: a 7z writer at all, as tar.exe's empty archive asks;
    // which methods it writes is ArchiveFormatPolicy.CreatableSevenZipMethods'. Else tar.exe's run.
    private static async Task<bool?> SevenZipWriterByGateAsync(Sandbox.ArchiveintGate gate) =>
        await gate.WriterAsync(CancellationToken.None).ConfigureAwait(false) is { } writer
            ? Sandbox.HelperWriter.Writes(writer.Capabilities, ArchiveContainerFormat.SevenZip, SevenZipMethod.Copy, System.IO.Compression.CompressionLevel.Optimal)
            : await ProbeSevenZipWriterAsync(TarExecutablePath, SevenZipWriterProbeTimeout).ConfigureAwait(false);

    // T-F261: test seam for the unsandboxed tar.exe --version probe, so a unit test can prove it
    // never runs under DisableTarExtraction without starting tar.exe.
    // beforeCreationLaunch (T-F390) runs after the name list is final and before tar.exe starts,
    // so a test can remove a source inside that window.
    // sevenZipWriterProbe (T-F342) stands in for the run of tar.exe's 7z writer; null is a run
    // that gave no answer.
    internal TarSandboxedService(
        GroupPolicyOptions policy, Func<Task<TarCapabilities>> probe, Action? beforeCreationLaunch = null,
        Func<Task<bool?>>? sevenZipWriterProbe = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
        _probe = probe;
        _beforeCreationLaunch = beforeCreationLaunch;
        _sevenZipReaderProbe = probe;
        _sevenZipWriterProbe = sevenZipWriterProbe ?? (() => ProbeSevenZipWriterAsync(TarExecutablePath, SevenZipWriterProbeTimeout));
    }

    // T-F261: POLICIES.md promises DisableTarExtraction means tar.exe is never started — enforced
    // here, where tar.exe is launched, not only by the callers that route to this engine.
    private static CoreText TarDisabled => CoreMessages.Text(MessageCode.TarExtractionDisabled);

    /// <inheritdoc/>
    /// <remarks>Under DisableTarExtraction the probe never runs and all-false defaults are returned.</remarks>
    public Task<TarCapabilities> DetectCapabilitiesAsync() =>
        _policy.DisableTarExtraction ? Task.FromResult(new TarCapabilities()) : _probe();

    /// <inheritdoc/>
    public async Task<bool> CanCreateSevenZipAsync(CancellationToken cancellationToken = default) =>
        await AskSevenZipWriterAsync(cancellationToken).ConfigureAwait(false) == true;

    /// <inheritdoc/>
    /// <remarks>False under DisableTarExtraction, without starting anything.</remarks>
    public async Task<bool?> AskSevenZipWriterAsync(CancellationToken cancellationToken = default)
    {
        if (_policy.DisableTarExtraction)
            return false;

        Task<bool?> answer;
        lock (_sevenZipWriterLock)
        {
            // A run that gave no answer (or failed) is not kept: the next question asks again.
            if (_sevenZipWriter is null
                || (_sevenZipWriter.IsCompleted && (!_sevenZipWriter.IsCompletedSuccessfully || _sevenZipWriter.Result is null)))
            {
                _sevenZipWriter = AskSevenZipWriterWithRetryAsync();
            }
            answer = _sevenZipWriter;
        }
        return await answer.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // T-F403: the creation gate needs an answer, not a timeout: on a loaded machine the five-second
    // --version run can come back empty, which would read as a tar.exe without codecs. A run that
    // gave no version is asked again with the 7z writer probe's patience; a version, once given,
    // is kept for the service's lifetime (tar.exe does not change under a running process).
    // T-F450: PakkoServices (Shell, pakko) asks through here too.
    /// <inheritdoc/>
    public async Task<TarCapabilities> KnownCapabilitiesAsync()
    {
        Task<TarCapabilities> answer;
        lock (_capabilitiesLock)
        {
            if (_knownCapabilities is null
                || (_knownCapabilities.IsCompleted
                    && (!_knownCapabilities.IsCompletedSuccessfully || _knownCapabilities.Result.Version.Length == 0)))
            {
                _knownCapabilities = AskCapabilitiesAsync();
            }
            answer = _knownCapabilities;
        }
        return await answer.ConfigureAwait(false);
    }

    private async Task<TarCapabilities> AskCapabilitiesAsync()
    {
        TarCapabilities capabilities = await DetectCapabilitiesAsync().ConfigureAwait(false);
        return capabilities.Version.Length > 0 || _policy.DisableTarExtraction
            ? capabilities
            : await _sevenZipReaderProbe().ConfigureAwait(false);
    }

    private async Task<bool?> AskSevenZipWriterWithRetryAsync()
    {
        bool? answer = null;
        for (int attempt = 0; attempt < SevenZipWriterProbeAttempts && answer is null; attempt++)
            answer = await AskSevenZipWriterOnceAsync().ConfigureAwait(false);
        return answer;
    }

    private async Task<bool?> AskSevenZipWriterOnceAsync()
    {
        TarCapabilities capabilities = await _sevenZipReaderProbe().ConfigureAwait(false);
        // A 7z Pakko could not open again is not offered: reading needs what Supports7z reports (the
        // container; the methods offered are those this library also reads, CreatableSevenZipMethods).
        if (capabilities.Supports7z)
            return await _sevenZipWriterProbe().ConfigureAwait(false);
        // All-false with no version is what DetectCapabilitiesAsync returns when tar.exe gave no
        // answer; a tar.exe that did answer names its version.
        return capabilities.Version.Length == 0 ? null : false;
    }

    // The first six bytes of a 7z archive ('7' 'z' BC AF 27 1C), as Latin-1 text.
    private const string SevenZipSignature = "7z\u00BC\u00AF'\u001C";

    // libarchive's name for the bzip2 codec: its filter module, its 7z method, and the format's name.
    private const string Bzip2Name = "bzip2";

    // T-F342: no Windows or libarchive version says whether the 7z writer is there (the same
    // libarchive ships in different Windows releases), so tar.exe writes an empty archive to its
    // stdout: 32 bytes of 7z header, then padding. An unknown format exits 1 and writes nothing.
    // Latin-1 keeps every byte as one character. Unsandboxed like the version probe: no archive
    // is read. A tar.exe that fails the signature check is never run, so the answer is "no"; a
    // run that timed out or could not be started gave no answer (null).
    internal static async Task<bool?> ProbeSevenZipWriterAsync(string tarExecutablePath, TimeSpan timeout)
    {
        try
        {
            if (!TarSignatureVerifier.Verify(tarExecutablePath))
                return false;

            using var timeoutCts = new CancellationTokenSource(timeout);
            (int exitCode, string? output, _) = await SandboxedProcessLauncher.RunAsync(
                tarExecutablePath, ["--format=7zip", "-cf", "-", "-T", "NUL"],
                new ProcessLaunchOptions(OutputEncoding: Encoding.Latin1), timeoutCts.Token).ConfigureAwait(false);
            return IsSevenZipWriterOutput(exitCode, output);
        }
        catch (Exception) // No answer (its own timeout included): null. No caller's token; the probe is shared by the process
        {
            return null;
        }
    }

    // Exit 0 alone is not enough: the output has to start as a 7z archive does.
    internal static bool IsSevenZipWriterOutput(int exitCode, string latin1Output) =>
        exitCode == 0 && latin1Output.StartsWith(SevenZipSignature, StringComparison.Ordinal);

    private static ArchiveResult RefuseAll(IReadOnlyList<string> paths, CoreText text) => new()
    {
        Errors = [.. paths.Select(path => CoreMessages.Error(path, text))],
        Sources = [.. paths.Select(path => SourceOutcomeRules.Classify(path, produced: false, clean: false))],
    };

    // T-F182 (test-coverage audit): internal test-only overload — the const TarExecutablePath
    // stays hardcoded for every real caller (CLAUDE.md's PATH-hijack hard constraint), but this
    // lets Archiver.Core.Tests point the real detection logic at a path that doesn't exist, to
    // prove "tar.exe physically absent" hits the same documented all-false-defaults path as every
    // other failure mode here, without adding a public seam to the const itself.
    internal static Task<TarCapabilities> DetectCapabilitiesAsync(string tarExecutablePath) =>
        DetectCapabilitiesAsync(tarExecutablePath, DetectionTimeout);

    private static async Task<TarCapabilities> DetectCapabilitiesAsync(string tarExecutablePath, TimeSpan timeout)
    {
        try
        {
            // Deliberately unsandboxed (no AppContainer/Job Object) — this is a one-shot,
            // eagerly-resolved startup probe, not an untrusted-archive operation. Still gated on
            // the signature check: a tampered tar.exe should fail closed here via the same
            // all-false-defaults path used for "tar.exe absent", not silently run --version.
            if (!TarSignatureVerifier.Verify(tarExecutablePath))
                return new TarCapabilities();

            using var timeoutCts = new CancellationTokenSource(timeout);
            (_, string? output, _) = await SandboxedProcessLauncher.RunAsync(
                tarExecutablePath, ["--version"], new ProcessLaunchOptions(), timeoutCts.Token).ConfigureAwait(false);
            return TarVersionParser.Parse(output);
        }
        catch (Exception) // Fail closed to all-false (its own timeout included). No caller's token; the probe is shared by the process
        {
            return new TarCapabilities();
        }
    }

    /// <inheritdoc/>
    public async Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_policy.DisableTarExtraction)
            return RefuseAll(options.ArchivePaths, TarDisabled);

        var errors = new List<ArchiveError>();
        var createdFiles = new List<string>();
        var skippedFiles = new List<SkippedFile>();
        // T-F06: one instance for the whole call — see ZipArchiveService.ExtractAsync's identical
        // comment. Independent of ZipArchiveService's own resolver instance: Zip and tar-family
        // archives are handled by two separate ExtractionRouter calls, so "apply to all" does not
        // cross a mixed zip+tar-family selection (an accepted, documented scope cut).
        var conflictResolver = new ConflictResolver(options.OnConflict, options.ResolveConflictAsync);

        bool destinationExisted = Directory.Exists(options.DestinationFolder);
        if (DestinationFolder.TryCreate(options.DestinationFolder) is { } folderFailure)
            return DestinationFolder.ExtractionRefused(options.ArchivePaths, folderFailure);
        try
        {
            var extractSink = new ArchiveResultSink(errors, createdFiles, skippedFiles) { Names = options.SharedNames ?? new ExtractionNameRegistry() };
            return await ExtractArchivesAsync(options, conflictResolver, extractSink, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            // T-F309: as ZIP's T-F230 — a run that produced nothing (refused, cancelled) must not
            // leave behind the empty folder it created. Never one CreatedFiles names.
            if (!destinationExisted && createdFiles.Count == 0)
                ZipArchiveService.TryDeleteEmptyDirectory(options.DestinationFolder);
        }
    }

    private async Task<ArchiveResult> ExtractArchivesAsync(
        ExtractOptions options, ConflictResolver conflictResolver, ArchiveResultSink sink,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        (List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles) = sink;
        int total = options.ArchivePaths.Count;
        var sources = new List<SourceResult>();

        for (int i = 0; i < total; i++)
        {
            // T-F260/T-F245: a cancel between or inside archives throws — it used to end the loop
            // and return a result that looked finished, so "Delete after operation" deleted
            // archives that were never extracted.
            cancellationToken.ThrowIfCancellationRequested();

            int errorsBefore = errors.Count, skippedBefore = skippedFiles.Count, createdBefore = createdFiles.Count,
                userSkipsBefore = conflictResolver.UserSkipCount;
            sink.Names.CurrentArchive = options.ArchivePaths[i];
            await ExtractArchiveAtIndexAsync(
                options, i, total, conflictResolver, sink, progress, cancellationToken).ConfigureAwait(false);
            sink.Names.EndArchive();

            // T-F265: a subset extraction never makes the whole archive deletable.
            // T-F216: nor does an entry the user chose to skip, though it is not listed.
            sources.Add(SourceOutcomeRules.Classify(options.ArchivePaths[i],
                produced: createdFiles.Count > createdBefore,
                clean: errors.Count == errorsBefore && skippedFiles.Count == skippedBefore
                    && conflictResolver.UserSkipCount == userSkipsBefore
                    && options.SelectedEntryPaths is null && options.EntryFilter is null));
        }
        sources = [.. SourceOutcomeRules.DowngradeNotWhollyOnDisk(sources, sink.Names)];

        var result = new ArchiveResult
        {
            CreatedFiles = createdFiles,
            Errors = errors,
            SkippedFiles = skippedFiles,
            UserSkippedEntryCount = conflictResolver.UserSkipCount,
            Sources = sources,
        };

        if (result.Success && options.OpenDestinationFolder)
        {
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        }

        return result;
    }

    private static bool IsKnownEncryptedRar(string archivePath) =>
        ArchiveFormatDetector.Detect(archivePath) == ArchiveFormat.Rar
            && ArchiveFormatDetector.IsEncryptedRar(archivePath);

    // One iteration of ExtractAsync's per-archive loop — moved out so the loop itself reads as
    // "check cancellation, extract one" at a glance. Cancellation propagates as
    // OperationCanceledException (T-F260).
    private async Task ExtractArchiveAtIndexAsync(
        ExtractOptions options, int i, int total, ConflictResolver conflictResolver,
        ArchiveResultSink sink, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        // T-F142: real BytesTransferred/TotalBytes/CurrentFile only make sense for one archive at
        // a time (see ExtractSingleArchiveAsync's own polling-based reporting) — matches
        // ZipArchiveService.ExtractAsync's identical singleArchive convention for a multi-archive
        // selection, where per-archive percent-only progress (bytes = 0,0) is the existing,
        // already-accepted shape.
        bool singleArchive = total == 1;
        string archivePath = options.ArchivePaths[i];
        string destDir = options.Mode == ExtractMode.SeparateFolders
            ? Path.Combine(options.DestinationFolder,
                options.SeparateFolderName ?? ArchiveNaming.GetFolderName(archivePath))
            : options.DestinationFolder;

        // T-F113: cheap proactive check, no sandbox/tar.exe launch needed for a known-encrypted
        // RAR — mirrors ZipArchiveService.ExtractAsync's IsEncryptedZip placement. 7z and RAR's
        // rarer header-encrypted case aren't cheaply detectable this way (see ArchiveFormatDetector.
        // IsEncryptedRar's doc comment) — those are instead caught reactively below via
        // IsLikelyEncryptionFailure once tar.exe actually fails.
        if (IsKnownEncryptedRar(archivePath))
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, MessageCode.PasswordProtectedFormatNotSupported));
        }
        else
        {
            IProgress<ProgressReport>? archiveProgress = singleArchive ? progress : null;
            await ExtractOneArchiveAsync(
                archivePath, destDir, options, conflictResolver, sink, archiveProgress, cancellationToken).ConfigureAwait(false);
        }

        if (!singleArchive)
            progress?.Report(new ProgressReport { Percent = (i + 1) * 100 / total, BytesTransferred = 0, TotalBytes = 0 });
    }

    // The three List sinks ExtractOneArchiveAsync/ProcessSeparateArchivesAsync write into —
    // bundled to cut S107's parameter count, same reasoning as ZipArchiveService's own
    // (ConcurrentBag-typed, for its parallel workers) ArchiveResultSink; this one stays List-typed
    // since neither of this file's two call sites is itself parallelized across archives.
    private sealed record ArchiveResultSink(
        List<ArchiveError> Errors,
        List<string> CreatedFiles,
        List<SkippedFile> SkippedFiles)
    {
        // T-F419/T-F420: every path the extraction writes, over all its archives (as in ZIP).
        public ExtractionNameRegistry Names { get; init; } = new();
    }

    // The try/catch error-mapping body of ExtractAsync's per-archive loop, pulled out so the
    // loop itself reads as "known-encrypted-RAR short-circuit, else extract-and-map-errors" at a
    // glance. Every outcome except cancellation is recorded into errors/createdFiles; a cancel
    // propagates as OperationCanceledException (T-F260 — it used to be swallowed here, T-F245).
    private async Task ExtractOneArchiveAsync(
        string archivePath, string destDir, ExtractOptions options, ConflictResolver conflictResolver,
        ArchiveResultSink sink, IProgress<ProgressReport>? archiveProgress, CancellationToken cancellationToken)
    {
        if (InputPaths.Problem(archivePath) is { } pathProblem)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, pathProblem));
            return;
        }
        try
        {
            bool alreadyIsolated = options.Mode == ExtractMode.SeparateFolders;
            var context = new TarExtractionContext(
                conflictResolver, sink.SkippedFiles, options.ConfirmCompressionBombExtraction, _policy.EffectiveMotwMode(options.ApplyDownloadMark), archiveProgress, sink.Errors,
                options.EliminateDuplicateRootFolder, options.OnItemExtracted, options.EntryFilter, options.DuplicateRootName,
                sink.Names, ForcedTarOutputEncoding, Helper, _gate, ReadsInProcess, options.Pause, StagedThrough);
            (string? actualDest, bool anyExtracted) = await ExtractSingleArchiveAsync(
                archivePath, destDir, alreadyIsolated, options.DestinationFolder, options.SelectedEntryPaths, context, cancellationToken)
                .ConfigureAwait(false);

            // T-F87: an archive whose entries were all individually skipped (e.g. every entry
            // already exists at the destination with OnConflict=Skip) must not be reported as
            // CreatedFiles — MainViewModel uses this list to decide whether DeleteAfterOperation
            // may delete the source archive.
            if (anyExtracted)
                sink.CreatedFiles.Add(actualDest);
        }
        catch (TarArchiveRejectedException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, ex.Text));
        }
        catch (TarSignatureVerificationException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, ex.Text));
        }
        catch (SandboxSetupException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, ex.Text, ex));
        }
        catch (IOException ex)
        {
            // T-F113: covers 7z (both encryption modes) and RAR's header-encrypted case — the
            // proactive check above only catches RAR's more common data-only case before staging
            // even begins.
            // T-F470: the archive helper's reader names the encryption itself.
            bool passwordProtected = ex is CoreTextIOException { Text.Code: MessageCode.PasswordProtectedFormatNotSupported }
                || (ex is not TarArgumentEncodingException && IsLikelyEncryptionFailure(ex.Message));
            sink.Errors.Add(CoreMessages.Error(archivePath,
                passwordProtected
                    ? CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported)
                    : CoreMessages.Wrap(MessageCode.CannotExtractArchive, ex),
                ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            sink.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.AccessDeniedExtractingArchive, CoreMessages.Detail(ex)), ex));
        }
    }

    // T-F49: whole-archive pre-scan (name + type) runs before any -xf call. tar.exe does not
    // abort extraction on a single bad entry (confirmed: it logs an error and keeps writing the
    // rest of the archive, only returning a delayed nonzero exit code) and a symlink entry can
    // be created and then written through to escape the quarantine directory entirely before any
    // C# code gets a chance to inspect the result — see DECISIONS.md's T-F49 entry for the
    // reproduced exploit. Post-hoc validation of quarantine contents therefore cannot be the
    // primary defense; rejecting the whole archive before -xf runs is.
    //
    // T-F52: the scope (profile + ACLs + the open archive + Job Object + signature check) is
    // created FIRST, before the compression-bomb decision — unlike the pre-sandbox design, the
    // pre-scan itself must now run inside the sandbox too, reading the archive the scope holds
    // open (T-F233). This means a declined/blocked bomb no longer leaves
    // "nothing to clean up" the way it used to — the `using` on scope below disposes the
    // quarantine directory on every exit path, early or not.
    // Already split via TarExtractionContext/MoveOutAsync/WriteInPlaceAsync (T-F147, T-F655); the residual
    // complexity below is the whole-archive pre-scan/smart-foldering decision/compression-bomb
    // gate, all order-sensitive and security-relevant (T-F49/T-F52/T-F94 history) — further
    // splitting risks separating checks whose safety currently reads directly off this one method
    // body. Kept paired 1:1 with ZipArchiveService.ExtractWithSmartFolderingAsync (T-F118).
    private static async Task<(string ActualDest, bool AnyExtracted)> ExtractSingleArchiveAsync( // NOSONAR: S3776 — see comment above
        string archivePath,
        string destDir,
        bool alreadyIsolated,
        string unisolatedDestDir,
        IReadOnlyList<string>? selectedEntryPaths,
        TarExtractionContext context,
        CancellationToken cancellationToken)
    {
        List<SkippedFile> skippedFiles = context.SkippedFiles;
        Func<CompressionBombWarning, Task<bool>>? confirmCompressionBombExtraction = context.ConfirmCompressionBombExtraction;
        IProgress<ProgressReport>? progress = context.Progress;

        // T-F307: each listing pass decompresses the whole archive, so it gets its own phase; T-F590:
        // from before the open, whose .NET first pass reads the whole archive too.
        progress?.Report(new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive });
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
                archivePath, needsOutputDir: true, new ReaderChoice(context.TarOutputEncoding, context.InProcess, context.Helper, context.Gate), cancellationToken, destination: unisolatedDestDir)
            .ConfigureAwait(false);

        // T-F05: the whole-archive pre-scan below runs unconditionally, exactly as it did before
        // SelectedEntryPaths existed — it must NEVER be skipped or narrowed just because only a
        // subset will be extracted (see T-F49's exploit finding in DECISIONS.md: a symlink entry
        // can escape quarantine before any per-entry check runs, so the whole archive must be
        // validated regardless of what subset the caller eventually asks tar.exe to extract).
        // T-F550: a filter alone sends tar.exe no names (the move phase leaves out what fails it).
        ReaderCatalog catalog = await reader.ScanAsync(selectedEntryPaths is { Count: > 0 }, cancellationToken).ConfigureAwait(false);
        long declaredUncompressedSize = catalog.TotalDeclaredSize;

        // T-F118: mirrors ZipArchiveService.ExtractWithSmartFolderingAsync's identical algorithm
        // exactly — allNames already carries tar's own trailing '/' convention for directory
        // entries (see ScanForUnsafeEntriesAsync's comment), so "file entries" can be derived the
        // same way ZIP derives them from ZipArchiveEntry.FullName, with no second tar.exe call.
        // A selected subset (T-F05/T-F98 drill-down) has no single meaningful "root" to collapse,
        // same reasoning as ZIP's isSelectedSubset — always extract straight into destDir.
        bool isSelectedSubset = selectedEntryPaths is { Count: > 0 } || context.EntryFilter is not null;
        IEnumerable<string> rootNames = catalog.RootNames;

        // T-F142: a subset selection must progress-report against its OWN byte total, not
        // declaredUncompressedSize (deliberately whole-archive, for the T-F94 bomb check below).
        SelectionOutcome selection = await reader.SelectForExtractAsync(selectedEntryPaths, context.EntryFilter, cancellationToken)
            .ConfigureAwait(false);
        // A selection that names no entry selects nothing, as in ZIP. A filter that passes none:
        // 7-Zip's "No files to process", which creates no folder either (T-F410).
        if (selection.Kind == SelectionKind.EmptySelection)
        {
            Directory.CreateDirectory(destDir);
            return (destDir, true);
        }
        if (selection.Kind == SelectionKind.NothingPassesFilter)
            return (destDir, false);
        long progressTotalBytes = selection.DeclaredBytes;
        // Ended here, not by the byte poll: the poll does not run for an archive with no file bytes.
        // T-F655, T-F658: files Pakko writes itself are placed first, which for a great many is a moment of its own.
        var inPlace = reader as IWritesInPlace;
        if (inPlace is null)
            progress?.Report(new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = progressTotalBytes });

        // T-F541: walked, never copied; two different roots are enough to decide.
        bool isSingleRootFolder = !isSelectedSubset
            && rootNames.Any()
            && rootNames.All(n => n.Contains('/'))
            && rootNames
                .Select(n => n[..n.IndexOf('/')])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .Count() == 1;

        bool isSingleRootFile = !isSelectedSubset && rootNames.Take(2).ToList() is [string onlyRoot] && !onlyRoot.Contains('/');

        // T-F157: mirrors ZipArchiveService.ExtractWithSmartFolderingAsync exactly — the
        // actualDest/StripRootPrefix decision (T-F154's single-file unwrap, T-F156's multi-root-in-
        // SingleFolder-mode fix, and the pre-existing isSingleRootFolder strip) now lives in the
        // shared ExtractionDestinationPlanner instead of two hand-kept-in-sync copies (T-F118's own
        // comment called that sync a documentation-enforced promise) — see DECISIONS.md's T-F157
        // entry.
        // T-F411: -spe's root is decided over every entry, as in ZipArchiveService.
        bool namedRootDropped = context.DuplicateRootName is { } namedRoot
            && ExtractionDestinationPlanner.AllEntriesUnderRoot(rootNames, namedRoot);
        RootShape rootShape = namedRootDropped
            ? RootShape.SingleFolder
            : ExtractionDestinationPlanner.Classify(isSelectedSubset, isSingleRootFolder, isSingleRootFile);
        bool rootDuplicatesArchiveName = namedRootDropped || (context.EliminateDuplicateRootFolder && isSingleRootFolder
            && rootNames.First() is { } firstRoot && ExtractionDestinationPlanner.RootDuplicatesArchiveName(firstRoot[..firstRoot.IndexOf('/')], archivePath));
        (string? actualDest, bool stripRootPrefix) = ExtractionDestinationPlanner.Resolve(
            alreadyIsolated, rootShape, destDir, unisolatedDestDir, rootDuplicatesArchiveName);

        // T-F94: whole-archive compression-ratio decision. compressedFileSize reads archivePath —
        // the scope holds it open and unwritable, so this is the size tar.exe reads.
        long compressedFileSize = new FileInfo(archivePath).Length;
        CompressionBombOutcome bombOutcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            archivePath, declaredUncompressedSize, compressedFileSize,
            ArchiveEntrySecurity.GetAvailableFreeSpace(destDir),
            confirmCompressionBombExtraction).ConfigureAwait(false);

        if (bombOutcome == CompressionBombOutcome.InsufficientDiskSpace)
        {
            skippedFiles.Add(CoreMessages.Skip(archivePath, MessageCode.InsufficientDiskSpace,
                declaredUncompressedSize.ToString("N0", CultureInfo.CurrentCulture),
                ArchiveEntrySecurity.GetAvailableFreeSpace(destDir).ToString("N0", CultureInfo.CurrentCulture)));
            return (destDir, false);
        }

        if (bombOutcome == CompressionBombOutcome.UserDeclined)
        {
            long ratio = compressedFileSize > 0 ? declaredUncompressedSize / compressedFileSize : 0;
            skippedFiles.Add(CoreMessages.Skip(archivePath, MessageCode.TarBombDeclined,
                ratio.ToString(CultureInfo.CurrentCulture), declaredUncompressedSize.ToString("N0", CultureInfo.CurrentCulture)));
            return (destDir, false);
        }

        ProgressSplit split = ExtractionProgressSplit(selection.FileCount, progressTotalBytes, mergesIntoExisting: Directory.Exists(actualDest), movesOut: inPlace is null);
        // T-F142: real byte-level progress for a single-archive extraction (progress is only
        // non-null in that case — see ExtractAsync's singleArchive gate). tar.exe runs sandboxed
        // here (unlike CompressAsync's unsandboxed launch), so there is no per-entry stderr line
        // to hook the way T-F140 did for archiving — SandboxedProcessLauncher only returns
        // buffered output once the whole process exits, and adding a streaming channel out of the
        // AppContainer would mean touching security-critical sandbox code for a progress readout.
        // Instead, Pakko's own (unsandboxed) process polls how many bytes tar.exe has actually
        // written into the quarantine "out\" directory while extraction runs — real bytes landing
        // on disk, not an approximation. progressTotalBytes (computed above) is already the right
        // total for whatever is actually being extracted (whole archive or a selected subset), so
        // no second tar.exe listing pass is needed.
        // T-F655: .NET's reader has checked every name in its first pass and gives what is to be written; each
        // file then goes straight into the staging folder, as ZIP's does.
        ExtractionPoll? poll = progress != null && progressTotalBytes > 0 ? new ExtractionPoll(progress, progressTotalBytes, split.ExtractionEnd) : null;
        IQuarantinedEntries quarantine = inPlace is not null
            ? inPlace.SelectedFiles()
            : await reader.ExtractAsync(poll, skippedFiles, cancellationToken).ConfigureAwait(false);
        // T-F453: two true roots listed by one best-fit name are two roots: neither is dropped.
        stripRootPrefix = stripRootPrefix && quarantine.HoldsOneRoot();

        // T-F263: the same staging + commit as ZIP extraction (ExtractionStaging) — files move from
        // the quarantine into a staging folder on the destination's volume, and only a finished
        // archive is committed, so a cancel or failure partway through leaves no partial files.
        using var staging = ExtractionStaging.Create(unisolatedDestDir);
        var plan = new TarCommitPlan(staging, actualDest, stripRootPrefix,
            NameRegistry(catalog, actualDest, stripRootPrefix, context.Names ?? new ExtractionNameRegistry()),
            ArchiveEntrySecurity.ReadMotw(archivePath, context.MotwMode));
        var placement = new FolderPlacement(staging, actualDest, stripRootPrefix);
        quarantine.RecordFolderTimesInto(placement);
        // T-F575: as ZIP, every folder entry is claimed before a file is placed, so a numbered name
        // passes it; the same paths are created after the move.
        foreach (string folder in quarantine.FolderEntryPaths(placement))
            plan.Names.ClaimFolder(Path.GetFullPath(Path.Combine(actualDest, folder)), actualDest);

        // T-F216: see ZipArchiveService — to tell "the user skipped everything" apart.
        int userSkipsBefore = context.ConflictResolver.UserSkipCount;
        int skippedBefore = skippedFiles.Count, errorsBefore = context.Errors.Count;
        var run = new TarWriteRun(quarantine, plan, archivePath, context, split, progressTotalBytes);
        (int totalFiles, int extractedCount) = inPlace is null
            ? await MoveOutAsync(run, cancellationToken).ConfigureAwait(false)
            : await WriteInPlaceAsync(inPlace, run, cancellationToken).ConfigureAwait(false);
        quarantine.EnsureNoneMissing();

        foreach (string folder in quarantine.FolderEntryPaths(placement))
            Directory.CreateDirectory(Path.Combine(staging.Path, folder));

        cancellationToken.ThrowIfCancellationRequested();
        Action<string>? committed = context.OnItemExtracted;
        int expectedFiles = quarantine.ExpectedMoves;
        if (progress != null && expectedFiles > 0)
        {
            // T-F395: merging into an existing folder is one move per file, seconds for thousands.
            var commit = new WorkMeter(progress, null,
                files => new WorkStep(Math.Min(99, split.MoveEnd + (int)(files * (99 - split.MoveEnd) / expectedFiles)), progressTotalBytes, progressTotalBytes),
                cancellationToken);
            committed = landedPath =>
            {
                context.OnItemExtracted?.Invoke(landedPath);
                // Never stops here: a cancel in the middle would leave the user's folder half merged.
                commit.Report(1, Path.GetRelativePath(actualDest, landedPath));
            };
        }
        IReadOnlyList<ArchiveError> gone = staging.CommitStarts(plan.Names, archivePath, actualDest);
        context.Errors.AddRange(gone);
        extractedCount -= gone.Count;
        foreach (string relativePath in staging.CommitInto(actualDest, committed: committed))
        {
            context.Errors.Add(CoreMessages.Error(archivePath, MessageCode.DestinationFileLocked, relativePath));
        }
        foreach (string relativePath in staging.LeftOutThroughLink)
            skippedFiles.Add(CoreMessages.Skip(relativePath, CoreMessages.Text(MessageCode.EntryThroughReparsePoint)));
        foreach (string relativePath in staging.LeftOutUnreadable)
            skippedFiles.Add(CoreMessages.Skip(relativePath, CoreMessages.Text(MessageCode.AccessDenied, relativePath)));
        foreach (string relativePath in staging.BlockedByFolder)
            context.Errors.Add(CoreMessages.Error(archivePath, MessageCode.DestinationIsAFolder, relativePath));
        foreach (string relativePath in staging.PermissionsNotApplied)
            context.Errors.Add(CoreMessages.Error(archivePath, MessageCode.AccessDenied, relativePath));

        // T-F87: every extracted file was individually skipped (already existed at the
        // destination) — nothing was actually written, so the caller must not count this
        // archive as CreatedFiles (that list gates whether DeleteAfterOperation may delete
        // the source archive).
        bool onlyUserSkips = context.ConflictResolver.UserSkipCount > userSkipsBefore
            && skippedFiles.Count == skippedBefore && context.Errors.Count == errorsBefore;
        if (totalFiles > 0 && extractedCount == 0)
        {
            if (!onlyUserSkips)
            {
                skippedFiles.Add(CoreMessages.Skip(archivePath, MessageCode.AllEntriesSkipped));
            }
            progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = progressTotalBytes, TotalBytes = progressTotalBytes });
            return (actualDest, false);
        }

        progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = progressTotalBytes, TotalBytes = progressTotalBytes });
        return (actualDest, true);
    }

    // Where ExtractSingleArchiveAsync's move phase puts each file: into Staging under the path it
    // will have in ActualDest (T-F263). Names is the bookkeeping ZIP shares (T-F30's claimed set,
    // T-F419's twins kept apart, entries replaced in the run; T-F420).
    private sealed record TarCommitPlan(
        ExtractionStaging Staging, string ActualDest, bool StripRootPrefix, ExtractionNameRegistry Names,
        // T-F358, T-F655: the archive's Zone.Identifier, read once; null when there is none to write.
        byte[]? Motw);

    // What the two ways a file takes into the staging folder share (T-F655).
    private sealed record TarWriteRun(
        IQuarantinedEntries Files, TarCommitPlan Plan, string ArchivePath, TarExtractionContext Context, ProgressSplit Split, long TotalBytes);

    // Where one entry goes; FinalPath is null when it is skipped.
    // ReplacesOwnCopy: a file staged there is an earlier entry's of this archive (ExtractionNameRegistry).
    private readonly record struct EntryTarget(string? FinalPath, bool ReplacesOwnCopy = false);

    // tar.exe's files: from the quarantine, each checked as it moves.
    private static async Task<(int Total, int Extracted)> MoveOutAsync(TarWriteRun run, CancellationToken cancellationToken)
    {
        int totalFiles = 0;
        int extractedCount = 0;
        // The move phase (quarantine "out\" -> the staging folder) is not free — a cross-volume
        // move is a real copy, not a rename — so it gets its own slice of the percentage (split)
        // rather than leaving the dialog sitting at whatever the extraction-phase poll last saw.
        // The files of the selection only, as progressTotalBytes counts its bytes only.
        int totalFileEntries = run.Files.ExpectedMoves;
        // Files, not bytes: the bytes were all read by the extraction itself.
        WorkMeter? moved = run.Context.Progress is not { } progress || totalFileEntries == 0 ? null : new WorkMeter(progress, null,
            files => new WorkStep(
                Math.Min(run.Split.MoveEnd, run.Split.ExtractionEnd + 1 + (int)(files * (run.Split.MoveEnd - run.Split.ExtractionEnd - 1) / totalFileEntries)),
                run.TotalBytes, run.TotalBytes),
            cancellationToken);

        foreach (QuarantinedFile entry in run.Files.Files())
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalFiles++;
            if (RelativePathOf(entry, run.Plan.StripRootPrefix) is not { } relativePath)
                continue;
            EntryTarget target = await PlaceEntryAsync(entry, relativePath, run.Plan, run.Context).ConfigureAwait(false);
            if (target.FinalPath is not { } finalPath || !TryMoveOut(entry, relativePath, finalPath, run, cancellationToken))
                continue;
            extractedCount++;
            moved?.Count(1, relativePath);
        }
        moved?.Finish();
        return (totalFiles, extractedCount);
    }

    // T-F655: .NET's files. All of them are placed first - every conflict question is asked before the
    // archive is read again, so no helper waits on an answer - and then each is written once, where
    // the commit takes it. A target per file is a reference to the path the registry holds anyway.
    private static async Task<(int Total, int Extracted)> WriteInPlaceAsync(IWritesInPlace reader, TarWriteRun run, CancellationToken cancellationToken)
    {
        (_, TarCommitPlan plan, _, TarExtractionContext context, ProgressSplit split, long totalBytes) = run;
        var files = (IndexedQuarantine)run.Files;
        var targets = new EntryTarget[files.ExpectedMoves];
        for (int n = 0; n < targets.Length; n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QuarantinedFile entry = files.File(n);
            if (RelativePathOf(entry, plan.StripRootPrefix) is { } relativePath)
                targets[n] = await PlaceEntryAsync(entry, relativePath, plan, context).ConfigureAwait(false);
        }

        context.Progress?.Report(new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = totalBytes });
        int extractedCount = 0;
        await reader.WriteSelectedAsync((n, listed, copy) =>
        {
            if (targets[n].FinalPath is not { } finalPath
                || CreateStaged(targets[n], RelativePathOf(files.File(n), plan.StripRootPrefix)!, run) is not { } created)
            {
                copy(null);
                return;
            }
            string stagedPath = created.Name;
            Exception? failure;
            using (FileStream file = created)
            using (var target = new EntryTargetStream(context.StagedThrough?.Invoke(file) ?? file))
            {
                copy(target);
                failure = target.Failure;
                if (failure is null)
                    ArchiveEntrySecurity.MarkAndSetTime(file, stagedPath, listed.ModifiedUtc, plan.Motw, context.MotwMode);
            }
            if (failure is null)
            {
                extractedCount++;
                return;
            }
            // Not best-effort: half a file left here would be committed, so then the archive fails.
            File.Delete(stagedPath);
            EntryFailed(failure, RelativePathOf(files.File(n), plan.StripRootPrefix)!, stagedPath, finalPath, run);
        }, context.Progress is null ? null : new ExtractionPoll(context.Progress, totalBytes, split.ExtractionEnd), context.Pause, cancellationToken)
            .ConfigureAwait(false);
        return (targets.Length, extractedCount);
    }

    // T-F658: what a pass writes one entry through. A write that fails ends only that entry, as in ZIP's
    // WriteEntryAsync: the rest of its data is taken and dropped, since the next entry's follows it in the same
    // pass. A full disk fails the archive. The caller owns the file below.
    private sealed class EntryTargetStream(Stream file) : Stream
    {
        /// <summary>The first write that failed, or null.</summary>
        public Exception? Failure { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Failure is not null)
                return;
            try
            {
                file.Write(buffer);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException io && !CoreMessages.IsDiskFull(io)))
            {
                Failure = ex;
            }
        }

        public override void Flush() => file.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // T-F655: the new file an entry is written to, with ZIP's checks right before it; null when it cannot
    // be made, which fails only that entry (T-F170), as does a write in the middle of it (EntryTargetStream) - a full disk fails the archive. CreateNew: only a file
    // the registry says this archive staged is replaced, never one another name leads to (an 8.3 alias).
    private static FileStream? CreateStaged(EntryTarget target, string relativePath, TarWriteRun run)
    {
        ExtractionStaging staging = run.Plan.Staging;
        string stagedPath = staging.StagedPathOf(target.FinalPath!, run.Plan.ActualDest);
        if (!stagedPath.StartsWith(staging.FullPathWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new TarArchiveRejectedException(CoreMessages.Text(MessageCode.TarUnsafeEntryPath, relativePath));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
            if (ArchiveEntrySecurity.PathContainsReparsePoint(stagedPath, staging.FullPathWithSeparator))
            {
                run.Context.SkippedFiles.Add(CoreMessages.Skip(relativePath, CoreMessages.Text(MessageCode.EntryThroughReparsePoint)));
                run.Plan.Names.NotWritten(target.FinalPath!);
                return null;
            }
            if (target.ReplacesOwnCopy)
                File.Delete(stagedPath);
            var file = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.SequentialScan);
            run.Plan.Names.Written(target.FinalPath!);
            return file;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException io && !CoreMessages.IsDiskFull(io)))
        {
            EntryFailed(ex, relativePath, stagedPath, target.FinalPath!, run);
            return null;
        }
    }

    // T-F170: a file that cannot be written fails only itself. As ZIP's WriteEntryAsync, the message names
    // the destination, never the staging folder that mirrors it.
    private static void EntryFailed(Exception ex, string relativePath, string stagedPath, string finalPath, TarWriteRun run)
    {
        CoreText detail = CoreMessages.Detail(ex, text => text.Replace(
            Path.TrimEndingDirectorySeparator(run.Plan.Staging.Path), Path.TrimEndingDirectorySeparator(run.Plan.ActualDest), StringComparison.OrdinalIgnoreCase));
        run.Context.Errors.Add(CoreMessages.Error(run.ArchivePath, CoreMessages.Text(MessageCode.CannotExtractEntry, relativePath, detail), ex));
        NotWritten(run.Plan, stagedPath, finalPath);
    }

    // T-F419: the twins are known from the listing before anything moves - where two different
    // names land on one path only through Windows' trimming, they are kept apart as in ZIP; T-F620,
    // T-F622: so are two names libarchive composed into one, as the reader names them.
    private static ExtractionNameRegistry NameRegistry(
        ReaderCatalog catalog, string actualDest, bool stripRootPrefix, ExtractionNameRegistry names)
    {
        IEnumerable<string> twins = EntryDiskName.TrimmedTwins(catalog.FileEntryNames).Concat(catalog.ComposedTwins ?? []);
        foreach (string twin in twins)
        {
            string relative = twin;
            int sep = relative.IndexOf('/');
            if (stripRootPrefix)
            {
                if (sep < 0)
                    continue;
                relative = relative[(sep + 1)..];
            }
            names.KeepApart(Path.GetFullPath(Path.Combine(actualDest, relative)));
        }
        return names;
    }

    // T-F460: a quarantined file's folders by Pakko's names ("d \x.txt" lands in "d\x.txt", as in
    // ZIP and 7-Zip); Windows would not trim "d " in the middle of a path, and no "d " is made.
    // The file name is left as it is: PlaceEntryAsync sees its trim itself.
    private static string WithPakkoFolderNames(string relativePath)
    {
        int sep = relativePath.LastIndexOf(Path.DirectorySeparatorChar);
        if (sep < 0)
            return relativePath;
        string folders = EntryDiskName.AsPakkoWrites(relativePath[..sep].Replace(Path.DirectorySeparatorChar, '/') + "/");
        return folders.Replace('/', Path.DirectorySeparatorChar) + relativePath[sep..];
    }

    // The plumbing every call to ExtractSingleArchiveAsync shares, cut from that method's own
    // parameter list to fix S107 — same field names as ZipArchiveService.ZipExtractionContext
    // (T-F118: the two methods are deliberately kept algorithmically identical), though it's its
    // own record type since the two services share no common base to hang a single shared type on.
    private sealed record TarExtractionContext(
        ConflictResolver ConflictResolver,
        List<SkippedFile> SkippedFiles,
        Func<CompressionBombWarning, Task<bool>>? ConfirmCompressionBombExtraction,
        MotwMode MotwMode,
        IProgress<ProgressReport>? Progress,
        // T-F170: mirrors ZipExtractionContext's identical addition — a per-item failure to move
        // a file out of the quarantine (destination locked by another process), distinct from
        // SkippedFiles since data the user asked for genuinely failed to arrive.
        List<ArchiveError> Errors,
        // T-F205: ExtractOptions.EliminateDuplicateRootFolder.
        bool EliminateDuplicateRootFolder,
        // T-F408: ExtractOptions.OnItemExtracted.
        Action<string>? OnItemExtracted,
        // T-F410: ExtractOptions.EntryFilter.
        Func<string, bool, bool>? EntryFilter,
        // T-F411: ExtractOptions.DuplicateRootName.
        string? DuplicateRootName,
        // T-F420: see ArchiveResultSink.Names; null for one archive on its own.
        ExtractionNameRegistry? Names = null,
        // T-F465: ForcedTarOutputEncoding.
        System.Text.Encoding? TarOutputEncoding = null,
        // T-F470: TarSandboxedService.Helper and its gate.
        HelperSetup? Helper = null,
        ArchiveintGate? Gate = null,
        // T-F579: TarSandboxedService.InProcessReading, as ISandboxedArchiveReader.OpenAsync takes it.
        Func<Task<TarCapabilities>>? InProcess = null,
        // T-F579: ExtractOptions.Pause, which the .NET reader awaits.
        PauseGate? Pause = null,
        // T-F658: TarSandboxedService.StagedThrough.
        Func<FileStream, Stream>? StagedThrough = null);

    // Only feeds the conflict prompt's comparison, so an unreadable file just shows no details.
    private static (long? Size, DateTimeOffset? Modified) DescribeIncoming(QuarantinedFile entry)
    {
        if (entry.Listed is { } listed)
            return (listed.Size, listed.ModifiedUtc is { } utc ? new DateTimeOffset(utc) : null);
        try
        {
            FileInfo info = QuarantineFiles.Info(entry.Path);
            return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    // An entry's path below the destination. T-F118/T-F157: matches ZipArchiveService's identical strip
    // (via the shared ExtractionDestinationPlanner) — when the whole archive collapses to one root folder,
    // actualDest already stands in for that folder, so its own name is dropped from the path being written.
    // Null is defensive only: every file came from a name that was confirmed to contain '/' for the strip.
    private static string? RelativePathOf(QuarantinedFile entry, bool stripRootPrefix)
    {
        string relativePath = entry.RelativePath;
        if (stripRootPrefix)
        {
            int sep = relativePath.IndexOf(Path.DirectorySeparatorChar);
            if (sep < 0)
                return null;
            relativePath = relativePath[(sep + 1)..];
        }
        return WithPakkoFolderNames(relativePath);
    }

    // T-F570: where an entry goes, decided by the run's ExtractionNameRegistry, as for ZIP's entries.
    private static async Task<EntryTarget> PlaceEntryAsync(QuarantinedFile entry, string relativePath, TarCommitPlan plan, TarExtractionContext context)
    {
        string actualDest = plan.ActualDest;
        string finalFilePath = Path.GetFullPath(Path.Combine(actualDest, relativePath));

        // As ZIP's WriteEntryAsync: the file name Windows trims ("a.txt." in the quarantine), or an
        // 8.3 alias GetFullPath expands, is not the name of the file it lands on.
        bool trimmedHere = !string.Equals(Path.GetFileName(relativePath), Path.GetFileName(finalFilePath), StringComparison.OrdinalIgnoreCase);
        Placement placement = await plan.Names.PlaceAsync(
            new PlaceRequest(finalFilePath, entry.Renamed || trimmedHere, entry.Trimmed || trimmedHere, () => DescribeIncoming(entry)),
            context.ConflictResolver, plan.Staging).ConfigureAwait(false);
        if (placement.Path is not { } placed)
        {
            // T-F216: the user's own Skip answer is not listed (as in ZIP); only an automatic one.
            if (!placement.SkippedByUser)
                context.SkippedFiles.Add(CoreMessages.Skip(relativePath, placement.SkippedInRun
                    ? MessageCode.FileWrittenEarlierInThisRun : MessageCode.FileExistsAtDestination));
            return new EntryTarget(null);
        }
        plan.Names.ClaimParents(placed, actualDest);
        return new EntryTarget(placed, placement.ReplacesOwnCopy);
    }

    // One file of MoveOutAsync: from the quarantine to where the commit takes it (T-F263).
    private static bool TryMoveOut(QuarantinedFile entry, string relativePath, string finalFilePath, TarWriteRun run, CancellationToken cancellationToken)
    {
        string stagedFilePath = run.Plan.Staging.StagedPathOf(finalFilePath, run.Plan.ActualDest);

        // T-F170: a file that cannot be written fails only itself - a file of the archive standing
        // where its folder must be too (T-F470, as ZIP). A locked destination file is reported by the
        // commit (ExtractionStaging.CommitInto), the same way as for ZIP.
        // T-F470, T-F474: a second name would make two destinations share one file's data; a named
        // stream would move out with it, unseen by the scan; a link or an AppContainer's entry is not
        // what tar.exe or the helper may leave. None is a file that cannot be written: the sandbox broke
        // its rules, so the whole archive fails, outside the per-entry catch. Asked through the handle
        // that moves the file, for both readers.
        bool tookOut;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stagedFilePath)!);
            tookOut = QuarantineFiles.TakeOut(entry.Path, stagedFilePath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EntryFailed(ex, relativePath, stagedFilePath, finalFilePath, run);
            return false;
        }
        if (!tookOut)
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.CannotReadArchive, "the sandbox left a file with a second name, a named stream, a link or its own permissions"));

        if (!TryTakeDestinationPermissions(stagedFilePath, relativePath, run.ArchivePath, run.Context))
        {
            NotWritten(run.Plan, stagedFilePath, finalFilePath);
            return false;
        }

        // T-F45: propagate Zone.Identifier ADS from the archive the user chose to the extracted
        // file — MOTW must reflect the real source. The stream moves with the file at commit.
        ArchiveEntrySecurity.TryMarkKeepingTime(run.Plan.Motw, stagedFilePath, run.Context.MotwMode);
        return true;
    }

    // T-F655: as ZIP's WriteEntryAsync: an earlier copy of the name may still be staged.
    private static void NotWritten(TarCommitPlan plan, string stagedFilePath, string finalFilePath)
    {
        if (!File.Exists(stagedFilePath))
            plan.Names.NotWritten(finalFilePath);
    }

    // T-F389: tar.exe created the file inside the sandbox; the move kept the quarantine folder's
    // permissions on it. A file that cannot take the destination's is not delivered. Only a file
    // that carries them is touched: one copied to another volume, or on a volume without
    // permissions, has nothing of the sandbox's and must not fail here.
    private static bool TryTakeDestinationPermissions(string stagedFilePath, string relativePath, string archivePath, TarExtractionContext context)
    {
        try
        {
            if (QuarantineAcl.CarriesSandboxSecurity(stagedFilePath))
                QuarantineAcl.InheritFromParent(stagedFilePath);
            return true;
        }
        catch (IOException ex)
        {
            TryDeleteBestEffort(stagedFilePath);
            context.Errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.CannotExtractEntry, relativePath, CoreMessages.Detail(ex)), ex));
            return false;
        }
    }

    // T-F395: what one file costs after tar.exe exits, in bytes of tar.exe's own output that take as
    // long. Measured 2026-10-29 on a 6000 x 256 KiB tar.gz: tar.exe 11.7 s for 1.5 GiB (~7.8 ms per
    // MiB), then 6.4 s moving out of the quarantine (~1.07 ms per file, ~140 KiB) and, into an
    // existing folder, 3.7 s committing (~0.6 ms per file); a new folder is committed by one rename,
    // and since T-F565 so is each new folder inside an existing one, so the merge share overstates
    // most merges (a follow-up measures it again).
    private const long MoveBytesPerFile = 140 * 1024;
    private const long MergeBytesPerFile = 84 * 1024;
    private const int PostExtractionMinPercent = 5;
    private const int PostExtractionMaxPercent = 60;

    internal readonly record struct ProgressSplit(int ExtractionEnd, int MoveEnd);

    // The bar's split between tar.exe (0..ExtractionEnd), the move (..MoveEnd) and the commit (..99).
    // One large file keeps the old 94/97 split; thousands of small files give the per-file steps up
    // to 60 points, so the bar no longer stands near its end while they run.
    // T-F655: with nothing to move out (.NET's files), MoveEnd is where the writing ends.
    internal static ProgressSplit ExtractionProgressSplit(int fileCount, long totalBytes, bool mergesIntoExisting, bool movesOut = true)
    {
        double files = Math.Max(0, fileCount);
        double moveBytes = movesOut ? files * MoveBytesPerFile : 0;
        double postBytes = moveBytes + (mergesIntoExisting ? files * MergeBytesPerFile : 0);
        double share = postBytes / (Math.Max(0L, totalBytes) + postBytes + 1);
        int afterPoints = Math.Clamp((int)Math.Round(99 * share), movesOut ? PostExtractionMinPercent : 1, PostExtractionMaxPercent);
        int extractionEnd = 99 - afterPoints;
        if (!movesOut)
            return new ProgressSplit(extractionEnd, extractionEnd);
        int movePoints = mergesIntoExisting && postBytes > 0
            ? (int)Math.Round(afterPoints * moveBytes / postBytes)
            : afterPoints;
        return new ProgressSplit(extractionEnd, extractionEnd + Math.Clamp(movePoints, 1, afterPoints - 1));
    }

    // T-F142: polls how many bytes tar.exe has written into the quarantine output directory while
    // extractionTask runs, reporting real (not approximated) BytesTransferred against the known
    // declaredUncompressedSize total. Stops at extractionPhaseMaxPercent (94 for one large file) —
    // the rest belongs to the move and commit that run after tar.exe exits (ExtractionProgressSplit,
    // T-F395). Percent/BytesTransferred are clamped monotonic (never allowed to regress) since a
    // directory enumeration racing tar.exe's own writes can observe a transient dip (a file
    // renamed/replaced mid-write) — a real dip reported to the UI would look like a bug.
    //
    // The wait between polls is adaptive, not a fixed 250ms: a real measurement against a 20,000-
    // file tree found ComputeDirectoryByteSize's own full recursive walk+stat already costs
    // ~450-550ms on ordinary local storage — a fixed short interval would make this loop spend most
    // of its time re-walking the tree instead of waiting, competing with tar.exe's own I/O for no
    // real reporting benefit (the UI can't usefully show updates faster than a poll can produce
    // them anyway). Backing the next wait off to twice the last poll's own cost keeps the walk
    // itself bounded to roughly a third of this loop's time regardless of tree size, while still
    // polling every ~250ms for the common case of an archive small/fast enough that the walk itself
    // is cheap.
    // internal (not private) so a test can drive the polling loop directly against a real temp
    // directory with a controllable "extraction" Task, without needing a real tar.exe run (T-F143).
    internal static async Task PollExtractionProgressAsync(
        string outputDirectory, long totalBytes, IProgress<ProgressReport> progress,
        Task extractionTask, CancellationToken cancellationToken, int extractionPhaseMaxPercent = 94)
    {
        const int MinPollIntervalMs = 250;
        long lastReportedBytes = 0;
        int nextWaitMs = MinPollIntervalMs;

        while (!extractionTask.IsCompleted)
        {
            await Task.WhenAny(extractionTask, Task.Delay(nextWaitMs, cancellationToken)).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                break;
            if (extractionTask.IsCompleted)
                break;

            var pollStopwatch = System.Diagnostics.Stopwatch.StartNew();
            (long observedBytes, string? currentFile) = ComputeDirectoryStateSnapshot(outputDirectory);
            nextWaitMs = Math.Max(MinPollIntervalMs, (int)Math.Min(int.MaxValue, pollStopwatch.ElapsedMilliseconds * 2));

            long clampedBytes = Math.Max(lastReportedBytes, Math.Min(observedBytes, totalBytes));
            lastReportedBytes = clampedBytes;

            int percent = (int)Math.Min(extractionPhaseMaxPercent, clampedBytes * extractionPhaseMaxPercent / totalBytes);
            progress.Report(new ProgressReport
            {
                Percent = percent,
                BytesTransferred = clampedBytes,
                TotalBytes = totalBytes,
                CurrentFile = currentFile,
            });
        }
    }

    // Best-effort: the directory tree is actively being written to by a concurrently-running
    // tar.exe process, so a file can appear, grow, or vanish between being listed and being
    // stat'd — any such race is tolerated as a slightly stale progress reading, never a thrown
    // exception (this is a progress estimate, not a correctness-critical read).
    //
    // T-F142: also returns the most-recently-written file's relative path, as an approximate
    // "currently extracting" name — there is no real per-entry signal available during this phase
    // (see PollExtractionProgressAsync's own remarks on why), but tar.exe writes files roughly in
    // archive order and the one most recently modified is very likely the one it's actively
    // writing right now. Without this, Archiver.Shell's dialog would show a blank filename line for
    // the whole extraction phase (only the move phase afterward sets CurrentFile) — the same
    // missing-filename complaint T-F140 already fixed once, just arriving from a different code
    // path. FileInfo.LastWriteTimeUtc costs nothing extra here — it's read from the same stat
    // FileInfo.Length already performs, not a second syscall.
    // internal (not private) — same T-F143 rationale as PollExtractionProgressAsync above.
    internal static (long TotalBytes, string? MostRecentFileRelativePath) ComputeDirectoryStateSnapshot(string directory)
    {
        long total = 0;
        string? mostRecentRelativePath = null;
        DateTime mostRecentWriteTimeUtc = DateTime.MinValue;
        try
        {
            foreach (string file in QuarantineFiles.EnumerateFiles(directory))
            {
                try
                {
                    FileInfo info = QuarantineFiles.Info(file);
                    total += info.Length;
                    if (info.LastWriteTimeUtc > mostRecentWriteTimeUtc)
                    {
                        mostRecentWriteTimeUtc = info.LastWriteTimeUtc;
                        mostRecentRelativePath = QuarantineFiles.Relative(directory, file);
                    }
                }
                catch (IOException) { /* file mid-write or vanished since being listed — best-effort estimate */ }
                catch (UnauthorizedAccessException) { /* same */ }
            }
        }
        catch (IOException) { /* directory tree changing under us — best-effort estimate */ }
        catch (UnauthorizedAccessException) { /* same */ }
        return (total, mostRecentRelativePath);
    }

    /// <inheritdoc/>
    public Task<ArchiveListResult> ListEntriesAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        ListingCallback.CollectAsync(onEntry => ListEntriesAsync(archivePath, onEntry, cancellationToken));

    /// <inheritdoc/>
    public async Task<ArchiveListSummary> ListEntriesAsync(
        string archivePath,
        Action<ArchiveEntryInfo> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onEntry);
        if (_policy.DisableTarExtraction)
            return CoreMessages.Summary(CoreMessages.ListFailure(TarDisabled));
        if (InputPaths.Problem(archivePath) is { } pathProblem)
            return CoreMessages.Summary(CoreMessages.ListFailure(pathProblem));

        // T-F113: cheap proactive check for the header-encrypted case only (unlike ExtractAsync's
        // IsEncryptedRar check) — a data-only-encrypted RAR's filenames are still readable, so
        // listing should still succeed there, matching ZipArchiveService.ListEntriesAsync's and
        // 7z's own parity (only extraction refuses for data-only encryption, not browsing).
        if (IsHeaderEncryptedRar(archivePath))
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported)));
        }

        return await ListingCallback.RunAsync(onEntry, guarded => ListWithReaderAsync(archivePath, guarded, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ArchiveListSummary> ListWithReaderAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken)
    {
        try
        {
            using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
                    archivePath, needsOutputDir: false, new ReaderChoice(ForcedTarOutputEncoding, ReadsInProcess, Helper, _gate), cancellationToken, listing: true)
                .ConfigureAwait(false);
            ArchiveListSummary listed = await reader.ListAsync(onEntry, cancellationToken).ConfigureAwait(false);
            // T-F537: the caller resumes on a fresh stack, not on the frames that finished the listing -
            // those hold the names "-t" gave until they unwind, and a caller without a context (the
            // console) would run on them.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return listed;
        }
        catch (TarSignatureVerificationException ex)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(ex.Text));
        }
        catch (SandboxSetupException ex)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(ex.Text));
        }
        catch (IOException ex)
        {
            return CoreMessages.Summary(CoreMessages.ListFailure(CoreMessages.FromException(ex)));
        }
    }

    /// <inheritdoc/>
    public async Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default)
    {
        if (_policy.DisableTarExtraction)
            return RefuseAll(archivePaths, TarDisabled);

        var errors = new List<ArchiveError>();
        var warnings = new List<ArchiveWarning>();
        var sources = new List<SourceResult>();
        int total = archivePaths.Count;
        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string archivePath = archivePaths[i];
            int errorsBefore = errors.Count;
            // As ExtractAsync: bytes within the archive for one, a step for each of several.
            TestRun run = await TestOneArchiveAsync(archivePath, (total == 1 ? progress : null, pause), entryFilter, errors, new ReaderChoice(ForcedTarOutputEncoding, ReadsInProcess, Helper, _gate), cancellationToken).ConfigureAwait(false);
            if (run != TestRun.NoFile)
            {
                bool passed = errors.Count == errorsBefore;
                // T-F410: nothing passed the filter, so nothing was read, structure included.
                if (passed && (run == TestRun.ReadUnchecked || (run == TestRun.Read && !TarTestCoverage.VerifiesContents(archivePath))))
                    warnings.Add(CoreMessages.Warning(archivePath, CoreMessages.Text(MessageCode.TestedStructureOnly)));
                sources.Add(SourceOutcomeRules.Classify(archivePath, produced: true, clean: passed));
            }

            if (total > 1)
                progress?.Report(new ProgressReport { Percent = (i + 1) * 100 / total, BytesTransferred = 0, TotalBytes = 0 });
        }

        return new ArchiveResult { Errors = errors, Warnings = warnings, Sources = sources };
    }

    // What TestOneArchiveAsync did with one archive.
    private enum TestRun
    {
        // There was no file to look at.
        NoFile,
        // tar.exe read the archive, or it was refused or failed (errors says which).
        Read,
        // T-F579: read by a backend that checked what the files hold (.NET compares gzip's CRC-32).
        ReadAndChecked,
        // T-F587: read by a backend that knows a check was not read, whatever the format carries.
        ReadUnchecked,
        // T-F410: the filter passed no entry; tar.exe did not run.
        NothingPassed,
    }

    // One archive of TestAsync's loop. Every outcome but a cancel (T-F260) ends up in errors.
    private static async Task<TestRun> TestOneArchiveAsync(
        string archivePath, (IProgress<ProgressReport>? Progress, PauseGate? Pause) run, Func<string, bool, bool>? entryFilter,
        List<ArchiveError> errors, ReaderChoice readWith, CancellationToken cancellationToken)
    {
        // T-F509: "x.tar " opens a twin "x.tar"; its test then counted the twin done.
        if (InputPaths.Problem(archivePath) is { } pathProblem)
        {
            errors.Add(CoreMessages.Error(archivePath, pathProblem));
            return TestRun.NoFile;
        }
        if (!File.Exists(archivePath))
        {
            errors.Add(CoreMessages.Error(archivePath, MessageCode.SourceNotFound, archivePath));
            return TestRun.NoFile;
        }

        if (IsKnownEncryptedRar(archivePath))
        {
            errors.Add(CoreMessages.Error(archivePath, MessageCode.PasswordProtectedFormatNotSupported));
            return TestRun.Read;
        }

        (IProgress<ProgressReport>? progress, PauseGate? pause) = run;
        bool nothingRead = false;
        bool? contentsChecked = null;
        try
        {
            // T-F590: before the open, which another backend spends reading with nothing to report; .NET
            // tests in its open's one pass and reports as it reads (T-F610).
            progress?.Report(new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive });
            using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(archivePath, needsOutputDir: false, readWith, cancellationToken,
                    test: new DotNetTarReader.TestPass(progress, entryFilter, pause))
                .ConfigureAwait(false);

            (CoreText? failure, long declaredSize, nothingRead, contentsChecked) = await reader.TestAsync(progress, entryFilter, pause, cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                errors.Add(CoreMessages.Error(archivePath, failure));
                return TestRun.Read;
            }

            progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = declaredSize, TotalBytes = declaredSize });
        }
        catch (TarArchiveRejectedException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, ex.Text));
        }
        catch (TarSignatureVerificationException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, ex.Text));
        }
        catch (SandboxSetupException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, ex.Text, ex));
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(archivePath,
                ex is not TarArgumentEncodingException && IsLikelyEncryptionFailure(ex.Message)
                    ? CoreMessages.Text(MessageCode.PasswordProtectedFormatNotSupported)
                    : CoreMessages.FromException(ex),
                ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(CoreMessages.Error(archivePath, CoreMessages.Text(MessageCode.CannotOpenArchive, CoreMessages.Detail(ex)), ex));
        }

        if (nothingRead)
            return TestRun.NothingPassed;
        return contentsChecked switch { true => TestRun.ReadAndChecked, false => TestRun.ReadUnchecked, null => TestRun.Read };
    }

    // TestOneArchiveAsync's counter of the bytes tar.exe writes to stdout, as percents of the
    // entries' declared sizes.
    internal static Action<int> ContentProgress(IProgress<ProgressReport>? progress, long declaredSize)
    {
        // 99 at most: 100 is said once tar.exe has exited with no error. Counts only: a cancel ends the process.
        var meter = new WorkMeter(progress, null, read => WorkStep.Of(read, declaredSize, maxPercent: 99) ?? new WorkStep(0), CancellationToken.None);
        // T-F479 review: a helper's forged counts take nothing back, and a step never passes the declared size.
        return count => meter.Report(Math.Max(count, 0));
    }

    private static bool IsHeaderEncryptedRar(string archivePath) =>
        ArchiveFormatDetector.Detect(archivePath) == ArchiveFormat.Rar
            && ArchiveFormatDetector.IsRarHeaderEncrypted(archivePath);

    // Why tar.exe cannot write this archive here, or null.
    // What refuses an archive before any prompt or write.
    // T-F576: the archive helper's path skips tar.exe's own checks (its signature, its codecs, its 7z
    // writer); the helper's writer passed the gate's. T-F579: so does .NET's, which needs no tar.exe.
    private async Task<CoreText?> CreationRefusalAsync(ArchiveOptions options, CreationWriter writer, CancellationToken cancellationToken)
    {
        if (SingleFileRefusal(options) is { } singleFile)
            return singleFile;
        // T-F193: tar.exe/libarchive has no encrypting writer. Refuse outright — before any
        // prompt — rather than silently writing an unencrypted archive the user asked to protect.
        // T-F342: libarchive's 7z writer ignores --passphrase without a word, so it is never passed.
        if (options.ResolvePasswordAsync is not null)
            return CoreMessages.Text(options.Format == ArchiveContainerFormat.SevenZip
                ? MessageCode.SevenZipEncryptionNotSupported : MessageCode.PasswordOnlyForZip);
        return writer.Backend == CreationBackend.TarExe ? await TarExeRefusalAsync(options, cancellationToken).ConfigureAwait(false) : null;
    }

    // Why tar.exe cannot write this archive: its signature, its codecs, its 7z writer; null when it can.
    private async Task<CoreText?> TarExeRefusalAsync(ArchiveOptions options, CancellationToken cancellationToken)
    {
        if (!TarSignatureVerifier.Verify(TarExecutablePath))
            return CoreMessages.Text(MessageCode.TarSignatureInvalid);
        return await WriterRefusalAsync(options, cancellationToken).ConfigureAwait(false);
    }

    // T-F413: tar.exe's raw writer takes one regular file, and refuses another entry or a folder
    // only once it has created its output (measured on 3.8.9). One archive per source makes
    // several files several streams; a folder is never one.
    private static CoreText? SingleFileRefusal(ArchiveOptions options)
    {
        if (!ArchiveFormatPolicy.IsSingleFileFormat(options.Format))
            return null;
        bool oneEach = options.Mode == ArchiveMode.SeparateArchives || options.SourcePaths.Count == 1;
        return oneEach && !options.SourcePaths.Any(Directory.Exists)
            ? null
            : CoreMessages.Text(MessageCode.SingleFileFormatNeedsOneFile, SingleFileFormatName(options.Format));
    }

    private static string SingleFileFormatName(ArchiveContainerFormat format) => format switch
    {
        ArchiveContainerFormat.GZip => "gzip",
        ArchiveContainerFormat.BZip2 => Bzip2Name,
        ArchiveContainerFormat.Zstd => "zstd",
        _ => "xz",
    };

    private async Task<CoreText?> WriterRefusalAsync(ArchiveOptions options, CancellationToken cancellationToken)
    {
        // T-F403: a codec tar.exe lacks is refused before it starts. Without a built-in library,
        // tar.exe runs a program of that name from its working folder or PATH, outside any sandbox
        // (measured for zstd and bzip2 on zlib-only tar.exe builds).
        TarCapabilities capabilities = await KnownCapabilitiesAsync().ConfigureAwait(false);
        if (ArchiveFormatPolicy.TarExeCreationRefusal(options.Format, options.SevenZipMethod, capabilities) is { } refusal)
            return refusal;

        // T-F342: refused before anything is written; a plain "tar -cf name.7z" would write ustar.
        if (options.Format == ArchiveContainerFormat.SevenZip && !await CanCreateSevenZipAsync(cancellationToken).ConfigureAwait(false))
            return CoreMessages.Text(MessageCode.SevenZipWriterUnavailable);
        return null;
    }

    /// <inheritdoc/>
    // T-F105: deliberately unsandboxed — SourcePaths are trusted local files the user selected,
    // not an untrusted archive being parsed, so T-F52's threat model (a hostile archive driving
    // libarchive into misbehaving) does not apply. See SECURITY.md's tar.exe Trust Model section
    // for the extraction-vs-creation distinction. Still runs the same Authenticode signature
    // check as every other tar.exe launch site (SandboxedProcessLauncher.RunAsync,
    // DetectCapabilitiesAsync above) — cheap, not a substitute for the sandbox, but no launch
    // site should skip it.
    public async Task<ArchiveResult> CompressAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_policy.DisableTarExtraction)
            return new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.TarCreationDisabled)],
            };

        // T-F509: as the ZIP engine - tar.exe would read a twin, or fail the whole run through \\?\.
        // Two sources stay two for a single-file format, whatever happens to one of them.
        if (SingleFileRefusal(options) is { } singleFile)
            return new ArchiveResult { Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), singleFile)] };
        (ArchiveOptions kept, ArchiveResult? refused) = TrimmedSourceNames.Split(options, spelledAllowed: false);
        if (refused is null)
            return await CompressKeptSourcesAsync(options, progress, cancellationToken).ConfigureAwait(false);
        if (kept.SourcePaths.Count == 0)
            return refused;
        return TrimmedSourceNames.Merge(refused, await CompressKeptSourcesAsync(kept, progress, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ArchiveResult> CompressKeptSourcesAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        // T-F153: see ZipArchiveService.ArchiveAsync's identical normalization for the full
        // rationale — a trailing separator on a source path made Path.GetFileName(sourcePath)
        // return "" in AppendSourcesToNameList, which this class's own comment there already
        // treats as the drive-root case (tar.exe strips the drive letter itself) even for an
        // ordinary folder like "src\" — silently misrouting it through the wrong tar.exe argument
        // shape instead of the normal "-C <parent> <name>" one.
        options = options with { SourcePaths = [.. options.SourcePaths.Select(SourcePathNormalizer.Normalize)] };

        (SourceEntryNames names, ArchiveError? namesError) = SourceEntryNames.Create(options);
        if (namesError is not null)
            return new ArchiveResult { Errors = [namesError] };

        var errors = new List<ArchiveError>();
        var createdFiles = new List<string>();
        var skippedFiles = new List<SkippedFile>();
        var conflictResolver = new ConflictResolver(options.OnConflict, options.ResolveConflictAsync);

        // T-F576: decided once, so the refusals and every archive of the run see the same writer.
        CreationWriter writer = await WriterForAsync(options, cancellationToken).ConfigureAwait(false);
        if (await CreationRefusalAsync(options, writer, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            errors.Add(CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), refusal));
            return new ArchiveResult { CreatedFiles = createdFiles, Errors = errors, SkippedFiles = skippedFiles };
        }

        if (options.OutputStream is not null)
            return await CompressToStreamAsync(options, names, writer, progress, cancellationToken).ConfigureAwait(false);
        if (DestinationFolder.ReservedArchiveName(options) is { } reserved)
            return reserved;
        if (DestinationFolder.TryCreate(options.DestinationFolder) is { } folderFailure)
            return DestinationFolder.CreationRefused(options, folderFailure);
        IEnumerable<SourceResult> sources;

        if (options.Mode == ArchiveMode.SingleArchive)
        {
            // T-F99: same drive-root/empty-name fallback ZipArchiveService.ArchiveAsync already
            // uses for a single-source drive-root selection (e.g. "Z:\" via the shell extension's
            // Drive ItemType) instead of silently naming the archive after the bare extension.
            string destPath = Path.Combine(options.DestinationFolder, ArchiveNaming.SingleArchiveFileName(options));

            // T-F158: shared with ZipArchiveService's equivalent conflict decision — see
            // DestinationConflictResolver and DECISIONS.md's T-F158 entry.
            (DestinationConflictOutcome outcome, string? resolvedDestPath) = await DestinationConflictResolver.ResolveAsync(
                destPath, onDiskConflict: File.Exists(destPath), sameRunConflict: new RunSourceFiles(options.SourcePaths).Contains(destPath), // T-F421: never a source
                conflictResolver, renameCandidate: p => ArchiveNaming.GetUniqueFilePath(p)).ConfigureAwait(false);
            if (outcome == DestinationConflictOutcome.Skip)
            {
                return new ArchiveResult
                {
                    CreatedFiles = [],
                    Errors = [],
                    SkippedFiles = [.. options.SourcePaths.Select(p => CoreMessages.Skip(p, MessageCode.ArchiveAlreadyExists, Path.GetFileName(destPath)))],
                };
            }

            await CompressToArchiveAsync(options, names, (resolvedDestPath, outcome == DestinationConflictOutcome.ProceedReplacingExisting), new ArchiveResultSink(errors, createdFiles, skippedFiles), progress, (writer, cancellationToken))
                .ConfigureAwait(false);

            // T-F260/T-F434: one archive for every source - see ZipArchiveService.ArchiveAsync's same rule.
            sources = SourceOutcomeRules.ClassifyShared(options.SourcePaths, createdFiles.Count > 0, errors.Count > 0 || names.Filters, skippedFiles);
        }
        else // ArchiveMode.SeparateArchives — one archive per top-level source path
        {
            var sink = new ArchiveResultSink(errors, createdFiles, skippedFiles);
            sources = await ProcessSeparateArchivesAsync(options, names, conflictResolver, sink, progress, writer, cancellationToken)
                .ConfigureAwait(false);
        }

        var result = new ArchiveResult
        {
            CreatedFiles = createdFiles,
            Errors = errors,
            SkippedFiles = skippedFiles,
            Sources = SourceOutcomeRules.DowngradeSourcesContainingOutputs(sources, createdFiles),
        };

        if (result.Success && options.OpenDestinationFolder)
        {
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        }

        return result;
    }

    // Returns one SourceResult per source that reached CompressToArchiveAsync; a missing or
    // conflict-skipped source records none, so it stays not deletable (T-F260).
    private async Task<List<SourceResult>> ProcessSeparateArchivesAsync(
        ArchiveOptions options, SourceEntryNames names, ConflictResolver conflictResolver,
        ArchiveResultSink sink, IProgress<ProgressReport>? progress, CreationWriter writer, CancellationToken cancellationToken)
    {
        string extension = ArchiveNaming.GetExtension(options.Format);
        var sortedSourcePaths = options.SourcePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        // T-F410: as the ZIP engine, a source the filter leaves out gets no archive and no conflict prompt.
        sortedSourcePaths.RemoveAll(path => names.For(path) is { Length: > 0 } name && !names.Keeps(name, Directory.Exists(path)));
        var sources = new List<SourceResult>();
        // T-F419: as ZIP's claimedDestPaths (T-F158) - two sources of one base name never write one
        // archive under Overwrite, the second is numbered.
        var claimedDestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // T-F421: as ZIP's - "a.tar" alone maps to itself; a source is never replaced.
        var runSources = new RunSourceFiles(options.SourcePaths);

        foreach (string sourcePath in sortedSourcePaths)
        {
            // T-F260/T-F245: throw, never end the loop with a result that looks finished.
            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            {
                sink.Errors.Add(CoreMessages.Error(sourcePath, MessageCode.SourceNotFound, sourcePath));
                continue;
            }

            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            string destPath = Path.Combine(options.DestinationFolder, baseName + extension);
            // T-F475: as the ZIP engine - "CON.txt" makes a device name on Windows 10 and Server 2022.
            if (DestinationFolder.IsDevice(destPath))
            {
                sink.Errors.Add(CoreMessages.Error(sourcePath, MessageCode.ArchiveNameReserved, Path.GetFileName(destPath)));
                continue;
            }

            (DestinationConflictOutcome outcome, string? resolvedDestPath) = await DestinationConflictResolver.ResolveAsync(
                destPath, onDiskConflict: File.Exists(destPath), sameRunConflict: claimedDestPaths.Contains(destPath) || runSources.Contains(destPath),
                conflictResolver, renameCandidate: p => ArchiveNaming.GetUniqueFilePath(p, claimedDestPaths)).ConfigureAwait(false);
            if (outcome == DestinationConflictOutcome.Skip)
            {
                sink.SkippedFiles.Add(CoreMessages.Skip(sourcePath, MessageCode.ArchiveAlreadyExists, Path.GetFileName(destPath)));
                continue;
            }

            claimedDestPaths.Add(resolvedDestPath);
            ArchiveOptions singleOptions = options with { SourcePaths = [sourcePath] };
            int errorsBefore = sink.Errors.Count, skippedBefore = sink.SkippedFiles.Count, createdBefore = sink.CreatedFiles.Count;
            await CompressToArchiveAsync(singleOptions, names, (resolvedDestPath, outcome == DestinationConflictOutcome.ProceedReplacingExisting), sink, progress, (writer, cancellationToken))
                .ConfigureAwait(false);
            sources.Add(SourceOutcomeRules.Classify(sourcePath,
                produced: sink.CreatedFiles.Count > createdBefore,
                clean: sink.Errors.Count == errorsBefore && sink.SkippedFiles.Count == skippedBefore && !names.Filters));
        }

        return sources;
    }

    // Runs one tar.exe -cf invocation writing to an ArchiveTempFile path, then moves it to
    // destPath only if at least one entry was actually written — mirrors ZipArchiveService's
    // temp-then-commit pattern (no partial files on cancel or failure, CLAUDE.md hard
    // constraint). Reparse-point sources are skipped (T-F23 precedent); missing sources are
    // reported as ArchiveError, matching ZipArchiveService.ArchiveAsync's per-item handling.
    private Task CompressToArchiveAsync(
        ArchiveOptions options,
        SourceEntryNames names,
        (string Path, bool ReplacesExisting) destination,
        ArchiveResultSink sink,
        IProgress<ProgressReport>? progress,
        (CreationWriter Writer, CancellationToken Token) run) =>
        // T-F576, T-F579: the run's writer, decided before the refusals.
        run.Writer switch
        {
            { Backend: CreationBackend.DotNet } => CompressFromFeedAsync(options, names, destination, sink, progress, (WithDotNet(options, run.Writer.Helper), run.Token)),
            { Backend: CreationBackend.Helper, Helper: { } helper } => CompressFromFeedAsync(options, names, destination, sink, progress, (WithHelper(options, helper, SevenZipStreamWritten, SevenZipHeaderRunStarting), run.Token)),
            _ => CompressWithTarExeAsync(options, names, destination, sink, progress, run.Token),
        };

    private async Task CompressWithTarExeAsync(
        ArchiveOptions options,
        SourceEntryNames names,
        (string Path, bool ReplacesExisting) destination,
        ArchiveResultSink sink,
        IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        (List<ArchiveError> errors, List<string> createdFiles, List<SkippedFile> skippedFiles) = sink;
        // T-F321: from the conflict decision, not a second look at the disk - an archive that
        // appeared since then is another run's, and the commit must not replace it.
        (string destPath, bool replacesExisting) = destination;
        // T-F528: the temporary archive, the exclusion list and the 7z writer's folder share one root.
        using WorkRoot work = ArchiveTempFile.WorkRootFor(destPath);
        string tempPath;
        string excludeListPath;
        try
        {
            tempPath = ArchiveTempFile.NewPath(work);
            excludeListPath = work.NewFile("list", ".tmp");
        }
        catch (IOException ex)
        {
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(CoreMessages.Error(destPath, CoreMessages.Text(MessageCode.AccessDeniedCreatingArchive, CoreMessages.Detail(ex)), ex));
            return;
        }
        string workRoot = Path.GetDirectoryName(tempPath)!;
        // T-F342: libarchive's 7z writer keeps the whole compressed stream in a temporary file
        // and copies it into the archive at the end. Left in %TEMP%, that is a copy of the user's
        // data on the system drive; here it stays in the destination, in a folder of Pakko's own.
        bool sevenZip = options.Format == ArchiveContainerFormat.SevenZip;
        // T-F171: decided here, created only on the first collision, so the finally below cleans it
        // up even when staging stops partway through.
        TarCollisionStaging.SweepStale();
        string collisionStagingDir = TarCollisionStaging.NewDirectoryPath(Path.GetTempPath());
        var stagedJunctions = new List<string>();

        try
        {
            List<string> tarArgs = BuildCreationArgs(options, tempPath);

            var sortedSourcePaths = options.SourcePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var nameList = new List<ListedSource>();
            var scope = new NameListScope([workRoot, destPath], PackedFileList(options.Format), cancellationToken);
            (int entryCount, long totalEntriesForProgress, long totalBytesForProgress) =
                AppendSourcesToNameList(nameList, sortedSourcePaths, names, new ArchiveResultLists(errors, skippedFiles), collisionStagingDir, stagedJunctions, scope);

            if (entryCount == 0 || StopsBeforeLaunch(nameList, scope.PackedFiles, errors, destPath))
                return;

            int reportedFiles = 0;
            void OnVerboseLine(string line)
            {
                // T-F429: stderr carries tar.exe's errors too; only an "a <name>" line is an entry.
                // Each is reported, not one in 100 ms: the line names the file just begun, and no other comes until its end.
                if (ParseTarVerboseEntryName(line) is not { } entryName)
                    return;
                reportedFiles++;
                long denominator = Math.Max(totalEntriesForProgress, 1);
                long bytesTransferred = totalBytesForProgress > 0
                    ? Math.Min(totalBytesForProgress, totalBytesForProgress * reportedFiles / denominator)
                    : 0;
                progress?.Report(new ProgressReport
                {
                    Percent = Math.Min(99, (int)(reportedFiles * 100L / denominator)),
                    BytesTransferred = bytesTransferred,
                    TotalBytes = totalBytesForProgress,
                    CurrentFile = entryName,
                });
            }

            try
            {
                ArchiveTempFile.RemoveOldArchiveInsideSources(destPath, options.SourcePaths);
                WriteExcludeList(nameList, excludeListPath, tarArgs);
                byte[] nameListBytes = TarCommandLineEncoding.EncodeLines(nameList.SelectMany(source => source.Lines));
                _beforeCreationLaunch?.Invoke();
                Dictionary<string, string>? environment = sevenZip ? WriterEnvironment(work.Folder("7z")) : null;
                // T-F623: tar.exe writes in a job holding the creation's bound, as the helper does (T-F618).
                long writerBytes = CompressionThreads.Limit.BudgetFor(Environment.Is64BitProcess, MemoryBudget.Writer(options));
                using SandboxJobObject job = CreateWriterJob(writerBytes);
                (int exitCode, _, string? stdErr) = await RunUnsandboxedTarAsync(tarArgs, nameListBytes, OnVerboseLine, environment, job.Handle, cancellationToken).ConfigureAwait(false);

                if (exitCode != 0 || !File.Exists(tempPath))
                {
                    TryDeleteBestEffort(tempPath);
                    ReportCreationFailure(TarSandboxScope.DescribeLimitHit(job.ReadLimitHit(), writerBytes) + stdErr, nameList, errors, destPath);
                    return;
                }

                createdFiles.Add(await ArchiveTempFile.CommitAsync(tempPath, destPath, replacesExisting, options.TestBeforeCommit, password: null, cancellationToken)
                    .ConfigureAwait(false));
                progress?.Report(new ProgressReport { Percent = 100, BytesTransferred = totalBytesForProgress, TotalBytes = totalBytesForProgress });
            }
            catch (OperationCanceledException)
            {
                TryDeleteBestEffort(tempPath);
                throw;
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
        finally
        {
            // tar.exe has exited by now, also after a cancel, so its files in the work root are
            // closed; the root goes with them.
            if (Directory.Exists(collisionStagingDir))
                DeleteStagingDirectory(collisionStagingDir, stagedJunctions);
        }
    }

    private static List<string> BuildCreationArgs(ArchiveOptions options, string tempPath)
    {
        var tarArgs = new List<string>();
        if (options.Format == ArchiveContainerFormat.SevenZip)
            AppendSevenZipArgs(tarArgs, options.SevenZipMethod, options.CompressionLevel);
        else
            AppendCompressionFilterArgs(tarArgs, options.Format, options.CompressionLevel, CompressionThreads.Limit.ForCreation(options.MaxThreads, MemoryBudget.Writer(options)));
        // T-F316: tar.exe walks a source folder itself, and when the destination lies inside
        // one it would pack this run's own files. They are all in the work root (T-F528), whose
        // name is Pakko's own (ASCII, no pattern characters); tar.exe matches it at any depth.
        tarArgs.Add("--exclude");
        tarArgs.Add(Path.GetFileName(Path.GetDirectoryName(tempPath)!));
        tarArgs.Add("-v");
        tarArgs.Add("-cf");
        tarArgs.Add(tempPath);
        // T-F283/T-F273: the names go to tar.exe as a list on its stdin, never as arguments —
        // a selected name could otherwise be read as one of its options, and a long selection
        // would overflow the command line.
        tarArgs.Add("-T");
        tarArgs.Add("-");
        return tarArgs;
    }

    // T-F391: many links make many patterns, so they go in a file ("-X"), not on the command
    // line. The file is in the work root, which tar.exe leaves out (T-F316).
    // T-F392: 7z stores a file's second name as a file of its own; tar.exe's tar formats store a
    // link, so only they collect the files to check. Null: nothing to check.
    private static List<string>? PackedFileList(ArchiveContainerFormat format) =>
        format == ArchiveContainerFormat.SevenZip || ArchiveFormatPolicy.IsSingleFileFormat(format) ? null : [];

    // What ends a creation after the walk and before tar.exe starts. T-F390: counting a large source
    // takes time, and tar.exe prints a wrong name for a listed source that is gone - one gone since
    // it was listed never reaches tar.exe. T-F392: two names of one file are refused.
    private static bool StopsBeforeLaunch(List<ListedSource> nameList, List<string>? packedFiles, List<ArchiveError> errors, string destPath)
    {
        ReportVanished(nameList, errors);
        if (nameList.Count == 0)
            return true;
        if (packedFiles is null || TarHardLinkPairs.Find(packedFiles) is not { } pair)
            return false;
        errors.Add(CoreMessages.Error(destPath, MessageCode.TarHardLinkPair, pair.First, pair.Second));
        return true;
    }

    private static void WriteExcludeList(List<ListedSource> nameList, string excludeListPath, List<string> tarArgs)
    {
        string[] excludePatterns = [.. nameList.SelectMany(source => source.ExcludePatterns)];
        if (excludePatterns.Length == 0)
            return;
        File.WriteAllBytes(excludeListPath, TarCommandLineEncoding.EncodeLines(excludePatterns));
        tarArgs.InsertRange(0, ["-X", excludeListPath]);
    }

    // T-F342: both names, because libarchive asks GetTempPathW, which takes TMP and falls back to
    // TEMP only when TMP is not set (measured: a TMP that names no folder fails).
    // T-F344: what of a drive root is archived - each entry a source of its own, the OS's hidden
    // system entries and this run's own paths left out, a link skipped. Null when nothing is, with the
    // skip or the error saying why. Both creation paths (tar.exe's and the helper's, T-F576) ask here.
    private static List<FileSystemInfo>? DriveRootEntries(string sourcePath, string root, string[] ownPaths, ArchiveResultLists result)
    {
        const FileAttributes OsOwned = FileAttributes.Hidden | FileAttributes.System;
        FileSystemInfo[] children;
        try
        {
            children = new DirectoryInfo(root).GetFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Errors.Add(CoreMessages.Error(sourcePath, CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
            return null;
        }

        HashSet<string> own = new(ownPaths.Select(path => SubstDrive.Resolve(Path.GetFullPath(path))), StringComparer.OrdinalIgnoreCase);
        children = [.. children.Where(child => (child.Attributes & OsOwned) != OsOwned && !own.Contains(child.FullName))];
        if (children.Length == 0)
        {
            result.SkippedFiles.Add(CoreMessages.Skip(sourcePath, MessageCode.NothingToArchive, sourcePath));
            return null;
        }

        var entries = new List<FileSystemInfo>();
        foreach (FileSystemInfo child in children)
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                result.SkippedFiles.Add(CoreMessages.Skip(child.FullName, MessageCode.LinkNotArchived));
            else
                entries.Add(child);
        }
        return entries;
    }

    private static Dictionary<string, string> WriterEnvironment(string writerTempDir) =>
        new() { ["TMP"] = writerTempDir, ["TEMP"] = writerTempDir };

    // T-F390: the "Couldn't visit directory" line is never shown (DescribeCreationFailure); Pakko
    // names what is gone, or says a source could not be read when every listed one is still there.
    // T-F396: whether a source is gone is asked of the file system on every failure - tar.exe's
    // stale buffer overwrote even the "Couldn't visit directory" words in 13 of 200 runs, leaving
    // only an environment fragment and the errno text, which is then not shown either.
    internal static void ReportCreationFailure(string stdErr, List<ListedSource> nameList, List<ArchiveError> errors, string destPath)
    {
        bool vanished = ReportVanished(nameList, errors) > 0;
        if (!vanished && stdErr.Contains(UnvisitableSourceLine, StringComparison.Ordinal))
            errors.Add(CoreMessages.Error(destPath, MessageCode.TarSourceUnreadable));
        errors.Add(CoreMessages.Error(destPath, MessageCode.TarCreationFailed, DescribeCreationFailure(stdErr, dropMissingFileLines: vanished)));
    }

    // T-F171: each junction is removed on its own first (a non-recursive delete removes only the
    // link), and the staging folder is deleted recursively only once every junction is gone — a
    // recursive delete never reaches a folder that points at the user's own files.
    // T-F390: one source on tar.exe's "-T -" list. SourcePath is what an error about it names;
    // Origin is the item itself, which Parent and Name are not when it is staged under a new name.
    internal sealed record ListedSource(string SourcePath, string Parent, string Name, string Origin)
    {
        // T-F391: one pattern for each link inside the source.
        public IReadOnlyList<string> ExcludePatterns { get; init; } = [];

        // T-F283: in the list only an exact "-C" line is special, so a file of that name is written "./-C".
        public IEnumerable<string> Lines => ["-C", Parent, Name == "-C" ? "./-C" : Name];

        public bool Exists()
        {
            string path = Path.Combine(Parent, Name);
            return File.Exists(path) || Directory.Exists(path);
        }
    }

    // Takes every source that no longer exists off the list and records it; returns how many.
    internal static int ReportVanished(List<ListedSource> nameList, List<ArchiveError> errors)
    {
        List<ListedSource> vanished = [.. nameList.Where(source => !source.Exists())];
        foreach (ListedSource source in vanished)
        {
            errors.Add(CoreMessages.Error(source.SourcePath, MessageCode.SourceNotFound, source.SourcePath));
            nameList.Remove(source);
        }
        return vanished.Count;
    }

    private static void DeleteStagingDirectory(string stagingDir, List<string> junctions)
    {
        foreach (string junction in junctions)
        {
            try
            {
                Directory.Delete(junction, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // the staging folder stays in %TEMP% rather than risk the junction's target
            }
        }
        try { Directory.Delete(stagingDir, recursive: true); } catch { /* best-effort */ }
    }

    private static void TryDeleteBestEffort(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort */ }
    }

    // T-F140: the percent denominator used by CompressToArchiveAsync's OnVerboseLine must reflect
    // the real number of entries tar.exe will emit a "-v" line for (every file AND directory
    // recursed into), not just the count of top-level selected source paths — a source folder
    // tree with more than a handful of files made reportedFiles race past entryCount almost
    // instantly, clamping the dialog at 99% for the rest of a multi-minute operation.
    // TotalBytes is the real sum of source file sizes, used only to give the dialog a
    // "X GB / Y GB" readout matching ZIP's — tar.exe's "-v" output during creation carries no
    // per-file byte/throughput info (only "a <name>" once a whole entry is done), so
    // BytesTransferred in OnVerboseLine is deliberately entry-count-weighted, not a real running
    // byte total. See DECISIONS.md's T-F140 entry.
    // T-F168: tar.exe has no --transform on this bundled bsdtar build (confirmed empirically —
    // "Option --transform is not supported"), so unlike ZipArchiveService (which writes entries
    // programmatically and can just pick a different in-archive name), the only way to give a
    // colliding FILE source a distinct entry name is to stage a real renamed copy and point tar.exe
    // at that instead. T-F171: a colliding FOLDER source is staged as a junction under the new name
    // (no copy); a folder on a network share cannot be, and is refused with a message.
    // T-F283: every name is one line of tar.exe's "-T -" list. In that list only an exact "-C" line
    // is special (the next line is the folder to change to); no other line is read as an option.
    private static (int EntryCount, long TotalEntriesForProgress, long TotalBytesForProgress) AppendSourcesToNameList(
        List<ListedSource> nameList, IReadOnlyList<string> sortedSourcePaths, SourceEntryNames names, ArchiveResultLists result,
        string collisionStagingDir, List<string> stagedJunctions, NameListScope scope)
    {
        (string[] ownPaths, List<string>? files, CancellationToken cancellationToken) = scope;
        (List<ArchiveError> errors, List<SkippedFile> skippedFiles) = result;
        int entryCount = 0;
        long totalEntriesForProgress = 0;
        long totalBytesForProgress = 0;
        var claims = new SourceNameClaims(collisionStagingDir, stagedJunctions, names.NewTakenNames(), cancellationToken);

        foreach (string sourcePath in sortedSourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRefusedAtTop(sourcePath, result))
                continue;

            string fullSource = Path.GetFullPath(sourcePath);
            bool isDriveRoot = Path.GetDirectoryName(fullSource) is null;
            fullSource = SubstDrive.Resolve(fullSource);
            string name = names.For(sourcePath);
            // T-F410: a source the filter leaves out is not listed (a drive root has no name to ask about).
            if (!isDriveRoot && !names.Keeps(name, Directory.Exists(fullSource)))
                continue;

            // T-F266/T-F204: tar.exe receives this path and walks the folder itself, so every
            // name it will touch must survive its ANSI command line / path conversion. Refused
            // before tar.exe runs (U+2713 crashed it, U+FF02 injected options).
            var links = new List<FileSystemInfo>();
            var leftOut = new List<FileSystemInfo>();
            var sourceFiles = new List<string>();
            var unopened = new List<WalkEntry>();
            (long entries, long bytes, string? unrepresentable) = CountRecursiveEntriesAndBytes(
                fullSource, links, names.LeaveOutBelow(fullSource, isDriveRoot ? "" : name), leftOut, sourceFiles, unopened, cancellationToken);
            if (WalkRefusal(sourcePath, unopened, unrepresentable) is { } refusal)
            {
                errors.Add(refusal);
                continue;
            }

            int listedBefore = nameList.Count;
            bool appended = isDriveRoot
                ? claims.TryAppendDriveRootLines(nameList, sourcePath, fullSource, ownPaths, new ArchiveResultLists(errors, skippedFiles))
                : claims.TryAppendLines(nameList, sourcePath, fullSource, name, errors);
            RemoveLeftOutChildren(nameList, listedBefore, leftOut);
            if (!appended || nameList.Count == listedBefore)
                continue;

            LeaveOutFromLines(nameList, listedBefore, links, leftOut, skippedFiles);
            files?.AddRange(sourceFiles);
            entryCount++;
            totalEntriesForProgress += entries;
            totalBytesForProgress += bytes;
        }

        return (entryCount, totalEntriesForProgress, totalBytesForProgress);
    }

    // Why tar.exe must not get this source, from what Core's walk of it met; null when it may.
    // T-F509: tar.exe would read "a.txt " itself, but what Core checks of the names it meets (the
    // filter, links, the code page, hard-link pairs) opens them by their plain paths. T-F559: so does a name
    // Windows opens as a device, which by that path is no file ("not found", as T-F558 says of such a source).
    private static ArchiveError? WalkRefusal(string sourcePath, List<WalkEntry> unopened, string? unrepresentable)
    {
        if (unopened.Count > 0)
            return CoreMessages.Error(sourcePath,
                unopened[0].Kind == WalkEntryKind.DeviceName ? MessageCode.SourceNotFound : MessageCode.SourceNameTrimmed, unopened[0].Info.FullName);
        if (unrepresentable is null)
            return null;
        // T-F584: a name inside the source no archive can hold; the source's own name is refused before.
        return unrepresentable != sourcePath && InputPaths.HoldsHalfCharacter(Path.GetFileName(unrepresentable))
            ? CoreMessages.Error(sourcePath, MessageCode.SourceNameNotUnicode, unrepresentable)
            : CoreMessages.Error(sourcePath, TarArgumentEncodingException.Describe(unrepresentable, TarCommandLineEncoding.AnsiCodePage));
    }

    // The lines one source added, from listedBefore on: its links and what the filter leaves out excluded.
    private static void LeaveOutFromLines(
        List<ListedSource> nameList, int listedBefore, List<FileSystemInfo> links, List<FileSystemInfo> leftOut, List<SkippedFile> skippedFiles)
    {
        for (int i = listedBefore; i < nameList.Count; i++)
            nameList[i] = LeaveOutFiltered(LeaveOutLinks(nameList[i], links, skippedFiles), leftOut);
    }

    // T-F391: tar.exe follows a junction (packing files from outside the selection) and stores a
    // symbolic link with its absolute target path, which Pakko then refuses to extract. Each link
    // inside the source is excluded by an anchored pattern and reported, as the ZIP engine does
    // (T-F23). A link in a drive root itself belongs to no listed source and already has its skip.
    private static ListedSource LeaveOutLinks(ListedSource listed, List<FileSystemInfo> links, List<SkippedFile> skippedFiles)
    {
        string prefix = listed.Origin + Path.DirectorySeparatorChar;
        var patterns = new List<string>();
        foreach (FileSystemInfo link in links.Where(link => link.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            string relative = link.FullName[prefix.Length..];
            patterns.Add(TarExcludePattern.For(listed.Name, relative));
            skippedFiles.Add(CoreMessages.Skip(Path.Combine(listed.SourcePath, relative),
                link is DirectoryInfo ? MessageCode.FolderLinkNotFollowed : MessageCode.ReparsePointNotArchived));
        }
        return patterns.Count == 0 ? listed : listed with { ExcludePatterns = patterns };
    }

    // A link given as a source is skipped (T-F23), a missing one is an error; true for either.
    private static bool IsRefusedAtTop(string sourcePath, ArchiveResultLists result)
    {
        if (ArchiveEntrySecurity.IsReparsePoint(sourcePath))
        {
            result.SkippedFiles.Add(CoreMessages.Skip(sourcePath, MessageCode.LinkNotArchived));
            return true;
        }
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            result.Errors.Add(CoreMessages.Error(sourcePath, MessageCode.SourceNotFound, sourcePath));
            return true;
        }
        return false;
    }

    // T-F410: a drive root's own children the filter leaves out are not listed either.
    private static void RemoveLeftOutChildren(List<ListedSource> nameList, int listedBefore, List<FileSystemInfo> leftOut)
    {
        var leftOutPaths = new HashSet<string>(leftOut.Select(info => info.FullName), StringComparer.OrdinalIgnoreCase);
        for (int i = nameList.Count - 1; i >= listedBefore; i--)
        {
            if (leftOutPaths.Contains(nameList[i].Origin))
                nameList.RemoveAt(i);
        }
    }

    // T-F410: what the filter left out inside the source, by the same anchored patterns as the
    // links above; nothing is reported for it.
    private static ListedSource LeaveOutFiltered(ListedSource listed, List<FileSystemInfo> leftOut)
    {
        string prefix = listed.Origin + Path.DirectorySeparatorChar;
        string[] patterns = [.. leftOut
            .Where(info => info.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(info => TarExcludePattern.For(listed.Name, info.FullName[prefix.Length..]))];
        return patterns.Length == 0 ? listed : listed with { ExcludePatterns = [.. listed.ExcludePatterns, .. patterns] };
    }

    private sealed record ArchiveResultLists(List<ArchiveError> Errors, List<SkippedFile> SkippedFiles);

    // OwnPaths: this run's own files, never listed. PackedFiles (T-F392): every file tar.exe will
    // pack is added to it; null when nothing is to be checked.
    private sealed record NameListScope(string[] OwnPaths, List<string>? PackedFiles, CancellationToken CancellationToken);

    // T-F171: every source claims its name, file or folder. A clashing file is staged as a renamed
    // copy, a clashing folder as a junction under the new name; a clashing folder on a network share
    // cannot be, and is refused. Null means the source was refused and its error is recorded.
    // T-F414: claimed starts with every folder a source's name passes through.
    private sealed class SourceNameClaims(string stagingDir, List<string> stagedJunctions, HashSet<string> takenNames, CancellationToken cancellationToken)
    {
        private readonly HashSet<string> _claimed = takenNames;
        private bool _stagingMade;

        // False when the source was refused (its error is recorded).
        public bool TryAppendLines(List<ListedSource> nameList, string sourcePath, string fullSource, string name, List<ArchiveError> errors)
        {
            // T-F414: a name kept with its folders ("dir/sub") hangs under the folder above them.
            if (Claim(sourcePath, fullSource, SourceEntryNames.ParentOf(fullSource, name), name, errors) is not { } claimed)
                return false;

            nameList.Add(new ListedSource(sourcePath, claimed.Parent, claimed.Name, fullSource));
            return true;
        }

        // T-F285: tar.exe (bsdtar 3.8.8) cannot visit a drive root, as an argument or as "." under
        // "-C X:\" ("Couldn't visit directory"), on a real volume, a network drive and a subst drive
        // alike. What the root holds is listed name by name instead; the entries come out the same.
        // Each name is then a source of its own, so three kinds are left out: the OS's own entries
        // (Hidden and System, as in the App's browser, T-F324: tar.exe cannot read "System Volume
        // Information" and would fail the whole run), this run's archive and temporary file when
        // the destination is the root itself, and links, as for any selected source.
        public bool TryAppendDriveRootLines(List<ListedSource> nameList, string sourcePath, string root, string[] ownPaths, ArchiveResultLists result)
        {
            if (DriveRootEntries(sourcePath, root, ownPaths, result) is not { } children)
                return false;

            bool any = false;
            foreach (FileSystemInfo child in children)
            {
                if (Claim(sourcePath, child.FullName, root, child.Name, result.Errors) is not { } claimed)
                    continue;
                nameList.Add(new ListedSource(child.FullName, claimed.Parent, claimed.Name, child.FullName));
                any = true;
            }
            return any;
        }

        private (string Parent, string Name)? Claim(string sourcePath, string fullSource, string parent, string name, List<ArchiveError> errors)
        {
            if (_claimed.Add(name))
                return (parent, name);

            bool isFolder = Directory.Exists(fullSource);
            if (isFolder && DirectoryJunction.IsNetworkPath(fullSource))
            {
                errors.Add(CoreMessages.Error(sourcePath, MessageCode.TarSourceNameCollisionNotAdded));
                return null;
            }
            string uniqueName = GetUniqueEntryName(name, _claimed);
            string stagedPath = Path.Combine(stagingDir, uniqueName);
            try
            {
                // T-F659: private, so no other account reads or changes the copies before tar.exe packs them.
                if (!_stagingMade)
                    TempOwner.CreatePrivate(stagingDir);
                _stagingMade = true;
                Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
                if (isFolder)
                {
                    DirectoryJunction.Create(stagedPath, fullSource);
                    stagedJunctions.Add(stagedPath);
                }
                else
                {
                    FileCopy.Copy(fullSource, stagedPath, overwrite: false, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(CoreMessages.Error(sourcePath, isFolder
                    ? CoreMessages.Text(MessageCode.TarSourceNameCollisionNotAdded)
                    : CoreMessages.Wrap(MessageCode.CannotCreateArchive, ex), ex));
                return null;
            }
            _claimed.Add(uniqueName);
            return (stagingDir, uniqueName);
        }

        // Same "name (1)", "name (2)", ... convention as ArchiveNaming.GetUniqueFilePath, but checked against
        // an in-memory set of already-claimed entry names rather than disk existence — the candidate
        // doesn't exist on disk yet (it's about to be staged into a fresh temp directory).
        private static string GetUniqueEntryName(string name, HashSet<string> claimedNames) =>
            ArchiveNaming.GetUniqueEntryName(name, candidate => candidate == name || claimedNames.Contains(candidate));
    }

    // T-F140: real count of entries tar.exe will emit a "-v" line for when archiving this one
    // source path — a plain file is exactly 1; a directory is itself plus every file/subdirectory
    // recursed into. Only an approximation of the denominator used for the progress percentage
    // (not exact — e.g. it doesn't replicate tar.exe's own symlink-following rules), which is fine
    // since OnVerboseLine's Math.Min(99, ...) clamp already tolerates undercounting, and a rough
    // but roughly-linear percentage is a large improvement over the prior top-level-path-only count
    // that clamped to 99% almost instantly for any folder with more than a handful of files.
    // TotalBytes is the real sum of file sizes (directories contribute 0) — used only for the
    // dialog's "X GB / Y GB" readout (see OnVerboseLine's own remarks on why BytesTransferred is
    // entry-count-weighted, not a real running byte total).
    // T-F266: also returns the first path tar.exe would receive altered (null if none) — the
    // source's own full path, then every name beneath it, in the same single walk.
    // T-F391: every link met inside the source is added to links.
    // T-F410: what leaveOut leaves out is added to leftOut and neither counted nor entered.
    // T-F392: every file tar.exe will pack is added to files.
    // T-F509: every name Windows trims is added to unopened, and not entered; T-F559: every name it opens as a device too.
    internal static (long EntryCount, long TotalBytes, string? Unrepresentable) CountRecursiveEntriesAndBytes(
        string sourcePath, List<FileSystemInfo>? links = null, Func<FileSystemInfo, bool>? leaveOut = null, List<FileSystemInfo>? leftOut = null,
        List<string>? files = null, List<WalkEntry>? unopened = null, CancellationToken cancellationToken = default)
    {
        // T-F467: the page read once for the whole walk.
        uint commandLinePage = TarCommandLineEncoding.AnsiCodePage;
        string? unrepresentable = TarCommandLineEncoding.IsRepresentable(sourcePath, commandLinePage) ? null : sourcePath;

        if (!Directory.Exists(sourcePath))
        {
            files?.Add(sourcePath);
            return (1, FileLengthOrZero(sourcePath), unrepresentable); // plain file (or something that no longer exists by the time we get here)
        }

        // T-F237: the shared iterative walker (the root's own Directory entry is its tar entry).
        // Every name tar.exe will meet is checked, reparse points and unreadable folders included:
        // tar.exe receives those names even though the walk does not enter them. Unreadable
        // folders only make the progress estimate low — the Math.Min(99, ...) clamp tolerates it.
        long count = 0;
        long totalBytes = 0;
        foreach (WalkEntry entry in DirectoryWalker.Walk(sourcePath, leaveOut, cancellationToken: cancellationToken))
        {
            switch (entry.Kind)
            {
                case WalkEntryKind.LeftOut:
                    leftOut?.Add(entry.Info);
                    continue;
                case WalkEntryKind.TrimmedName:
                case WalkEntryKind.DeviceName:
                    unopened?.Add(entry);
                    break;
                case WalkEntryKind.File:
                    totalBytes += FileLengthOrZero((FileInfo)entry.Info);
                    files?.Add(entry.Info.FullName);
                    break;
                case WalkEntryKind.ReparsePoint:
                    links?.Add(entry.Info);
                    break;
                case WalkEntryKind.Directory:
                case WalkEntryKind.UnreadableDirectory:
                    break;
            }
            bool isRoot = count == 0; // the walk always starts with the root itself
            count++;
            if (unrepresentable is null && !isRoot && !TarCommandLineEncoding.IsRepresentable(entry.Info.Name, commandLinePage))
                unrepresentable = entry.Info.FullName;
        }

        return (count, totalBytes, unrepresentable);
    }

    // Anything unreadable or already gone counts 0 (best-effort estimate).
    private static long FileLengthOrZero(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) == 0 ? new FileInfo(path).Length : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private static long FileLengthOrZero(FileInfo file)
    {
        try { return file.Length; }
        catch (IOException) { return 0; }
    }

    // tar.exe's "-v" creation-mode output is "a <name>" per entry (confirmed empirically —
    // RunUnsandboxedTarAsync's own comment documents this), with no size/throughput info. Strips
    // the fixed "a " prefix so the dialog can show the real entry name instead of the raw line; // NOSONAR: prose, not commented-out code (S125 false positive)
    // falls back to the raw line unchanged if it doesn't match the expected shape, so a format
    // surprise degrades to "a slightly odd-looking filename shown", never a thrown exception.
    private static string? ParseTarVerboseEntryName(string verboseLine) =>
        verboseLine.StartsWith("a ", StringComparison.Ordinal) ? verboseLine[2..] : null;

    // Maps the selected container format + the existing ZIP CompressionLevel enum (reused as the
    // UI-facing knob rather than inventing a second one) to tar.exe's real
    // "--options <filter>:compression-level=N" mechanism — confirmed empirically during T-F105
    // planning that a bare "-9"-style flag does NOT work (exit 1), but --options does, for all
    // five write filters (gzip/bzip2/xz/zstd/lzma), and that "compression-level=0" is a real
    // store/no-compression mode (see DECISIONS.md's T-F105 entry for the raw command output).
    // Plain Tar gets no filter flag and no --options at all — passing --options without an
    // active filter fails with "Unknown module name", confirmed empirically the same round.
    // T-F342: always --format=7zip, never -a (the format would follow the temporary file's name),
    // and never a bare "-cf name.7z" (ustar under that name). The level is its own key:
    // "compression-level=0" is LZMA with a small dictionary, not "stored", so NoCompression is the
    // Copy method. Every method was measured with levels 1, 6 and 9 (docs/DECISIONS.md).
    internal static void AppendSevenZipArgs(List<string> tarArgs, SevenZipMethod method, System.IO.Compression.CompressionLevel level)
    {
        tarArgs.Add("--format=7zip");
        tarArgs.Add("--options");
        tarArgs.Add(SevenZipOptions(method, level));
    }

    // T-F576: the one place the 7z writer's options are spelled, for tar.exe and the archive helper alike.
    internal static string SevenZipOptions(SevenZipMethod method, System.IO.Compression.CompressionLevel level)
    {
        (string? compression, LevelCodec codec) = level == System.IO.Compression.CompressionLevel.NoCompression ? (null, LevelCodec.Lzma) : method switch
        {
            SevenZipMethod.Lzma2 => ("lzma2", LevelCodec.Lzma),
            SevenZipMethod.Lzma => ("lzma1", LevelCodec.Lzma),
            SevenZipMethod.BZip2 => (Bzip2Name, LevelCodec.Bzip2),
            SevenZipMethod.Deflate => ("deflate", LevelCodec.Deflate),
            SevenZipMethod.Copy => ((string?)null, LevelCodec.Lzma),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
        };
        return compression is null ? "7zip:compression=copy" : $"7zip:compression={compression},compression-level={CompressionLevels.Level(codec, level)}";
    }

    internal static void AppendCompressionFilterArgs(
        List<string> tarArgs, ArchiveContainerFormat format, System.IO.Compression.CompressionLevel level, CompressionThreads.Limit threadLimit)
    {
        if (CompressionFilter(format, level, threadLimit) is not { } filter)
            return;
        tarArgs.Add(filter.Flag);
        tarArgs.Add("--options");
        tarArgs.Add(filter.Options);
        // T-F413: the file's bytes alone, through the codec - no tar header, no name stored.
        if (ArchiveFormatPolicy.IsSingleFileFormat(format))
        {
            tarArgs.Add("--format");
            tarArgs.Add("raw");
        }
    }

    /// <summary>T-F576: a format's codec - tar.exe's switch, libarchive's filter name and its options -
    /// spelled once for tar.exe and the archive helper alike; null for plain tar.</summary>
    internal sealed record FilterChoice(string Flag, string Module, string Options);

    internal static FilterChoice? CompressionFilter(
        ArchiveContainerFormat format, System.IO.Compression.CompressionLevel level, CompressionThreads.Limit threadLimit)
    {
        (string? filterFlag, string? moduleName, LevelCodec codec) = format switch
        {
            ArchiveContainerFormat.Tar => ((string?)null, (string?)null, LevelCodec.Deflate),
            ArchiveContainerFormat.TarGz => ("-z", "gzip", LevelCodec.Deflate),
            ArchiveContainerFormat.TarBz2 => ("-j", Bzip2Name, LevelCodec.Bzip2),
            ArchiveContainerFormat.TarXz => ("-J", "xz", LevelCodec.Lzma),
            ArchiveContainerFormat.TarZst => ("--zstd", "zstd", LevelCodec.Zstandard),
            ArchiveContainerFormat.TarLzma => ("--lzma", "lzma", LevelCodec.Lzma),
            ArchiveContainerFormat.GZip => ("-z", "gzip", LevelCodec.Deflate),
            ArchiveContainerFormat.BZip2 => ("-j", Bzip2Name, LevelCodec.Bzip2),
            ArchiveContainerFormat.Xz => ("-J", "xz", LevelCodec.Lzma),
            ArchiveContainerFormat.Zstd => ("--zstd", "zstd", LevelCodec.Zstandard),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
        };

        if (filterFlag is null || moduleName is null)
            return null;

        int numericLevel = CompressionLevels.Level(codec, level);

        // T-F413: raw gzip would store the time of compression, not the file's (measured on
        // 3.8.9); no time is better than a wrong one for the reader that sets it on the file.
        // T-F565: xz and zstd on threads; one thread keeps the option out.
        string options = $"{moduleName}:compression-level={numericLevel}";
        int threads = CompressionThreads.For(moduleName, numericLevel, threadLimit);
        if (format == ArchiveContainerFormat.GZip)
            options += $",{moduleName}:!timestamp";
        else if (threads > 1)
            options += "," + CompressionThreads.Option(moduleName, threads);
        return new FilterChoice(filterFlag, moduleName, options);
    }

    /// <summary>
    /// T-F579: the codec and the level <see cref="IO.ChunkedCompressionStream"/> writes
    /// <paramref name="format"/> with; null for a plain tar. T-F627: the level is the codec's own,
    /// as every writer asks it (<see cref="CompressionLevels"/>).
    /// </summary>
    internal static (IO.ChunkCodec Codec, int Level)? ChunkChoice(ArchiveContainerFormat format, System.IO.Compression.CompressionLevel level) => format switch
    {
        ArchiveContainerFormat.Tar => null,
        ArchiveContainerFormat.TarGz or ArchiveContainerFormat.GZip => (IO.ChunkCodec.Gzip, CompressionLevels.Level(LevelCodec.Deflate, level)),
        ArchiveContainerFormat.TarZst or ArchiveContainerFormat.Zstd => (IO.ChunkCodec.Zstandard, CompressionLevels.Level(LevelCodec.Zstandard, level)),
        ArchiveContainerFormat.TarBz2 or ArchiveContainerFormat.BZip2 => (IO.ChunkCodec.Bzip2, CompressionLevels.Level(LevelCodec.Bzip2, level)),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    // Unsandboxed tar.exe launch for archive CREATION only (see CompressAsync's own comment for
    // why this is safe to run outside the AppContainer) — no AppContainer, a Job Object only for its memory (T-F623), but the
    // same launcher as every sandboxed run, so the child inherits only its own pipes (T-F244
    // item 5: a Process.Start child inherited every inheritable handle in this process).
    // onStdErrLine is invoked once per non-empty stderr line as it streams in — tar.exe's "-v"
    // writes each added entry's "a <name>" line to STDERR during creation (confirmed
    // empirically; NOT stdout), so this is how per-entry progress is derived.
    // A job Windows refuses to make fails this archive as a failed launch does (CreateOwnJob), never
    // CompressAsync itself.
    private static SandboxJobObject CreateWriterJob(long memoryLimitBytes)
    {
        try
        {
            return SandboxJobObject.Create(memoryLimitBytes, cpuTimeLimit: null);
        }
        catch (InvalidOperationException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static Task<(int ExitCode, string StdOut, string StdErr)> RunUnsandboxedTarAsync(
        IReadOnlyList<string> arguments,
        byte[] stdInData,
        Action<string>? onStdErrLine,
        IReadOnlyDictionary<string, string>? environment,
        SafeJobObjectHandle job,
        CancellationToken cancellationToken)
        => SandboxedProcessLauncher.RunAsync(
            TarExecutablePath, arguments,
            new ProcessLaunchOptions(Job: job, OnStdErrLine: onStdErrLine, OutputEncoding: TextBoundaries.TarExeMessages(MachinePages.Current).Lenient, StdInData: stdInData,
                EnvironmentOverrides: environment), cancellationToken);

    // T-F204: tar.exe's own words for a name it cannot show in the locale's code page (or an
    // empty one) — the archive is not damaged, this system just cannot name the file.
    private const string UnreadableNameMessage = "empty or unreadable filename";

    internal static CoreText DescribeFailure(string stdErr)
    {
        string text = stdErr.Trim();
        return text.Contains(UnreadableNameMessage, StringComparison.Ordinal)
            ? CoreMessages.Text(MessageCode.TarUnreadableNames, TextBoundaries.TarExeMessages(MachinePages.Current).CodePage.ToString(CultureInfo.InvariantCulture), text)
            : CoreText.Raw(text);
    }

    // T-F215: "-v" writes one "a <name>" progress line per entry to stderr, before any error —
    // the failure message keeps only the lines that say what went wrong.
    // T-F390: for a listed name that is gone tar.exe prints this with a name that is not the
    // missing one - empty, or bytes of its own environment (measured, docs/DECISIONS.md) - so the
    // line is dropped; "Cannot stat" and "Couldn't open" lines name the right file and stay.
    internal const string UnvisitableSourceLine = "Couldn't visit directory";

    internal static CoreText DescribeCreationFailure(string stdErr, bool dropMissingFileLines = false) =>
        CoreText.Raw(string.Join(Environment.NewLine, SplitLines(stdErr).Where(line =>
            !line.StartsWith("a ", StringComparison.Ordinal) && !line.Contains(UnvisitableSourceLine, StringComparison.Ordinal)
            && !(dropMissingFileLines && line.EndsWith(MissingFileErrno, StringComparison.Ordinal)))));

    private const string MissingFileErrno = ": No such file or directory";

    // Column 4 (0-based) of "tar -tvf" output: mode, link-count, owner, group, size, month, day,
    // time, name. Locale-independent (plain ASCII decimal), unlike the date columns — see
    // DECISIONS.md's T-F90 entry.
    // T-F545: digits only - a sign would make a size negative and a total smaller than its parts.
    // T-F554: null when the columns cannot be trusted - the owner or the group not digits (under
    // --numeric-owner they are on every line both builds print; a name there may hold spaces and move
    // the size column), or no size at all; the listing is then refused, never a size of 0.
    internal static long? ParseTarListingSize(string[] fields) =>
        HasNumericOwner(fields) && long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long size) ? size : null;

    /// <summary>T-F554: whether a <c>-tv --numeric-owner</c> line's owner and group are numbers, so its
    /// later columns are where they belong.</summary>
    internal static bool HasNumericOwner(string[] fields) =>
        fields.Length > 4 && IsDigits(fields[2]) && IsDigits(fields[3]);

    private static bool IsDigits(string field) => field.Length > 0 && field.All(char.IsAsciiDigit);

    // T-F419: only the line end is dropped - "a.txt " is an entry of its own, not "a.txt".
    internal static string[] SplitLines(string text)
        => [.. text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0)];

    internal static bool IsDangerousEntryName(string entryName)
    {
        if (string.IsNullOrEmpty(entryName))
            return false;

        // T-F49: path-traversal segment check (tar.exe itself also rejects a raw ".." entry,
        // but this is rejected here first regardless — defense-in-depth, not reliance on tar's
        // own behavior). Rooted paths (leading '/', UNC "\\server\share", or "C:/...") — tar.exe
        // strips the drive letter and keeps these contained (confirmed empirically), but reject
        // outright rather than trust that sanitization. T-F204 follow-up: both separators — this
        // used to split on '/' only, so "..\evil.txt" passed the pre-scan.
        if (ArchiveEntrySecurity.HasUnsafePath(entryName))
            return true;

        if (ArchiveEntrySecurity.HasAlternateDataStreamMarker(entryName))
            return true;

        if (ArchiveEntrySecurity.HasReservedName(entryName))
            return true;

        if (ArchiveEntrySecurity.HasControlCharacters(entryName))
            return true;

        return false;
    }

    // T-F113: reactive classification of a tar.exe/libarchive failure as encryption-related —
    // used for 7z (both data-only and header-encrypted) and RAR's rarer header-encrypted case,
    // where ArchiveFormatDetector.IsEncryptedRar's proactive byte check can't apply (RAR's
    // data-only case is caught proactively instead; see ExtractAsync/ListEntriesAsync). Unlike
    // the RAR byte check, 7z's header metadata is itself typically LZMA-compressed, so a
    // fixed-offset check isn't feasible without a partial 7z reader — see DECISIONS.md's T-F113
    // entry. T-F518: libarchive's own phrases, not the word "encrypt": tar.exe prefixes an error with
    // the entry it failed on ("encrypted_notes.txt: Decompression failed (9)"), so the word alone
    // called a damaged plain archive password-protected. The phrases are libarchive's
    // archive_set_error texts that say an entry or header is encrypted, the same in 3.5.2 (Windows 10)
    // and 3.8.1 (format_7zip.c, format_rar.c, format_rar5.c, format_zip.c; DECISIONS.md T-F518).
    // A name built to read as one of them only changes which error is shown.
    internal static bool IsLikelyEncryptionFailure(string stdErr)
        => Array.Exists(EncryptionFailures, phrase => stdErr.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] EncryptionFailures =
    [
        "The archive header is encrypted, but currently not supported",
        "The file content is encrypted, but currently not supported",
        "Reading encrypted data is not currently supported",
        "Encryption is not supported",
        "RAR encryption support unavailable",
        "Encrypted file is unsupported",
    ];

    // T-F146: internal (was private) — AntivirusScanService catches this the same way
    // ExtractSingleArchiveAsync's own callers do, to map a rejected archive to an Inconclusive
    // finding rather than an unhandled throw.
    internal sealed class TarArchiveRejectedException(CoreText text) : Exception(text.English), ICoreTextSource // NOSONAR: S3871 — deliberately internal, never escapes Archiver.Core's public surface (always caught and converted to ArchiveError/Inconclusive, per this project's "services never throw to callers" rule); public would be pure API-surface bloat
    {
        public CoreText Text { get; } = text;
    }
}
