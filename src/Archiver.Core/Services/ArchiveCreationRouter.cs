using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Recovery;

namespace Archiver.Core.Services;

/// <inheritdoc cref="IArchiveCreationRouter"/>
public sealed class ArchiveCreationRouter(
    IArchiveService archiveService,
    ITarService tarService,
    GroupPolicyOptions groupPolicyOptions) : IArchiveCreationRouter
{
    private readonly GroupPolicyOptions _policy = groupPolicyOptions ?? throw new ArgumentNullException(nameof(groupPolicyOptions));

    /// <inheritdoc/>
    public Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // T-F51: AllowedFormats/BlockedFormats also govern which formats may be created, not
        // just extracted — no capability/whitelist check existed here before this.
        string registryName = ArchiveFormatRegistryNames.ToRegistryName(options.Format);
        if (!_policy.IsFormatAllowed(registryName))
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.CreationFormatBlocked, registryName)],
            });
        }

        // T-F51: DisableTarExtraction is documented (POLICIES.md) as stopping tar.exe from ever
        // being spawned at all, for either direction — not just extraction, despite its name.
        if (_policy.DisableTarExtraction && options.Format != ArchiveContainerFormat.Zip)
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.TarCreationDisabled)],
            });
        }

        // T-F275: refused before anything is written, like a blocked format.
        if (options.RecoveryPercent is < 0 or > 100)
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.RecoveryPercentInvalid, options.RecoveryPercent)],
            });
        }
        if (options.RecoveryPercent > 0 && _policy.DisableRecoveryData)
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.RecoveryDataDisabled)],
            });
        }

        // T-F606: PAR2 is computed over a finished file; a stream leaves none.
        if (options.OutputStream is not null && options.RecoveryPercent > 0)
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.UnexpectedError, "recovery data cannot be written for an archive sent to a stream")],
            });
        }

        // T-F603: a stream is sent as it is written, so nothing is held back to test.
        if (options.OutputStream is not null && TestsArchives(options))
        {
            return Task.FromResult(new ArchiveResult
            {
                Errors = [CoreMessages.Error(ArchiveNaming.RefusedArchivePath(options), MessageCode.ArchiveTestNeedsAFile)],
            });
        }

        if (options.RecoveryPercent > 0)
            return ArchiveWithRecoveryDataAsync(options, progress, cancellationToken);
        return _policy.DisableRecoveryData
            ? Engine(options, progress, cancellationToken)
            : ArchiveRemovingEarlierSetsAsync(options, progress, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> WritesToStreamAsync(ArchiveOptions options, CancellationToken cancellationToken = default)
    {
        if (options.RecoveryPercent != 0 || options.Mode != ArchiveMode.SingleArchive || TestsArchives(options))
            return false;
        if (options.Format == ArchiveContainerFormat.Zip)
            return true;
        return !_policy.DisableTarExtraction && await tarService.WritesToStreamAsync(options, cancellationToken).ConfigureAwait(false);
    }

    // T-F603: the user's choice, or the policy's for every run.
    private bool TestsArchives(ArchiveOptions options) => options.TestArchive || _policy.TestCreatedArchives;

    private async Task<ArchiveResult> Engine(ArchiveOptions options, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        // T-F603: tested with the same engines, under the same policy, as Test archive.
        ArchiveTestRun? testing = TestsArchives(options)
            ? new ArchiveTestRun(new ExtractionRouter(archiveService, tarService, tarService.KnownCapabilitiesAsync, _policy), options, progress)
            : null;
        ArchiveOptions run = testing is null ? options : options with { TestBeforeCommit = testing.TestAsync };
        IProgress<ProgressReport>? engineProgress = testing is null ? progress : testing.Archive;

        // On the thread pool: an engine runs synchronously up to its first real await (ZIP walks every
        // source for its totals first), which froze the App's window for seconds on a large folder.
        // CancellationToken.None: a cancelled run is the engine's to end, as before (T-F12).
        ArchiveResult result = await Task.Run(() => run.Format == ArchiveContainerFormat.Zip
            ? archiveService.ArchiveAsync(run, engineProgress, cancellationToken)
            : tarService.CompressAsync(run, engineProgress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        if (testing is not null)
        {
            result = testing.Warnings.Count == 0 ? result : result with { Warnings = [.. result.Warnings, .. testing.Warnings] };
            testing.Complete();
        }
        // Not cancellable: the archive is committed, and its time is metadata (best-effort).
        if (options.SetArchiveTimeFromNewestEntry && options.Mode == ArchiveMode.SingleArchive && result.CreatedFiles is [string archive])
            await Task.Run(() => SetTimeFromNewestSource(archive, options), CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    // T-F411: the sources as the engine read them - normalized, named and filtered the same way.
    // Best-effort like FileTimes: a source that cannot be read again leaves the written time.
    private static void SetTimeFromNewestSource(string archive, ArchiveOptions options)
    {
        try
        {
            ArchiveOptions normalized = options with { SourcePaths = [.. options.SourcePaths.Select(SourcePathNormalizer.Normalize)] };
            (SourceEntryNames names, ArchiveError? namesError) = SourceEntryNames.Create(normalized);
            // The engine refused the same names, so it wrote nothing; there is no archive to time.
            if (namesError is not null)
                return;
            if (NewestSourceTime.Find(normalized.SourcePaths, names) is { } newest)
                FileTimes.TrySetFile(archive, newest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { /* best-effort: the archive is written, only its time is not set */ }
    }

    // T-F275: a set left from the archive's earlier bytes goes before the folder opens; under the
    // policy no PAR2 file is read or touched (a test does not read sets then either).
    private async Task<ArchiveResult> ArchiveRemovingEarlierSetsAsync(ArchiveOptions options, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        ArchiveResult archived = await Engine(options with { OpenDestinationFolder = false }, progress, cancellationToken).ConfigureAwait(false);
        // CancellationToken.None: the archives are written, so a cancel this late finds a finished run. Only reading an
        // earlier set, which may be large, still stops on it.
        ArchiveResult result = archived.CreatedFiles.Count == 0
            ? archived
            : await Task.Run(() => RecoveryDataWriter.RemoveEarlierSets(archived, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        if (result.Success && options.OpenDestinationFolder)
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        return result;
    }

    // T-F275: the set is written after the engine has finished every archive. The folder opens
    // only then, so the user never moves an archive whose set is still being written; the PAR2 work
    // runs on the thread pool, since an engine may finish synchronously on the caller's (UI) thread.
    private async Task<ArchiveResult> ArchiveWithRecoveryDataAsync(ArchiveOptions options, IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        var split = new RecoveryProgressSplit(progress, options.RecoveryPercent);
        ArchiveResult archived = await Engine(options with { OpenDestinationFolder = false }, split.Archive, cancellationToken).ConfigureAwait(false);
        ArchiveResult result = await Task.Run(
            () => RecoveryDataWriter.AddTo(archived, options.RecoveryPercent, split.Recovery, cancellationToken), cancellationToken).ConfigureAwait(false);
        split.Complete();
        if (result.Success && options.OpenDestinationFolder)
            ExplorerLauncher.OpenFolder(options.DestinationFolder);
        return result;
    }
}
