using Archiver.Core.Models;

namespace Archiver.Core.Interfaces;

/// <summary>
/// ZIP archive/extract/test/list operations via <c>System.IO.Compression</c>. See
/// <see cref="Archiver.Core.Services.ZipArchiveService"/> for the real implementation.
/// </summary>
public interface IArchiveService
{
    /// <summary>
    /// Creates one or more ZIP archives from the provided options.
    /// Never throws — errors are captured in ArchiveResult.Errors.
    /// The one exception (T-F260): cancellation throws OperationCanceledException after cleanup,
    /// whether it lands inside one source or between two.
    /// </summary>
    Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts one or more ZIP archives.
    /// Never throws — errors are captured in ArchiveResult.Errors.
    /// The one exception (T-F260): cancellation throws OperationCanceledException after cleanup,
    /// whether it lands inside one archive or between two.
    /// </summary>
    Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies every entry's CRC-32 against its declared value without writing any files
    /// to disk. Never throws — errors are captured in ArchiveResult.Errors.
    /// The one exception (T-F260, T-F268): cancellation throws OperationCanceledException,
    /// whether it lands inside one archive or between two.
    /// </summary>
    /// <param name="archivePaths">The ZIP archives to verify.</param>
    /// <param name="progress">Optional overall-progress reporter.</param>
    /// <param name="resolvePasswordAsync">
    /// T-F189: invoked once per encrypted archive, mirroring
    /// <see cref="Models.ExtractOptions.ResolvePasswordAsync"/>. Null (the default — every
    /// existing caller until T-F191/T-F192 wire this) preserves the pre-T-F189 behavior exactly:
    /// "password-protected and cannot be tested." Not folded into an options record since
    /// TestAsync takes a flat path list rather than an Options type; placed before
    /// <paramref name="cancellationToken"/> (CA1068 — CancellationToken must be last).
    /// </param>
    /// <param name="entryFilter">
    /// T-F410: non-null tests only the entries it returns true for, asked as
    /// <see cref="Models.ExtractOptions.EntryFilter"/> is. An archive none of whose entries passes
    /// is opened and reported clean, with nothing read.
    /// </param>
    /// <param name="pause">
    /// T-F578: stops the reading between buffers while paused, as <see cref="Models.ExtractOptions.Pause"/>
    /// does for extraction; its progress then reports <see cref="Models.ProgressReport.CanPause"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists an archive's entries as a flat list, without extracting. Never throws — a failure
    /// (corrupted archive, IO error) is reported via ArchiveListResult.Success/ErrorMessage.
    /// </summary>
    Task<ArchiveListResult> ListEntriesAsync(
        string archivePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// T-F540: lists an archive's entries as they are read: each goes to <paramref name="onEntry"/>
    /// in archive order and is not kept; the summary says how the listing ended. When it failed, the
    /// caller discards every entry it was given. Never throws, except what <paramref name="onEntry"/>
    /// throws - it reaches the caller as it was thrown, and the listing stops - and
    /// <see cref="OperationCanceledException"/> on cancellation.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="onEntry"/> is null: a caller's bug, not an
    /// archive's (T-F545).</exception>
    Task<ArchiveListSummary> ListEntriesAsync(
        string archivePath,
        Action<ArchiveEntryInfo> onEntry,
        CancellationToken cancellationToken = default);
}
