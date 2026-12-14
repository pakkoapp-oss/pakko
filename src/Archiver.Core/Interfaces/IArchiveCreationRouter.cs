using Archiver.Core.Models;

namespace Archiver.Core.Interfaces;

/// <summary>
/// Routes archive creation to IArchiveService (ZIP) or ITarService (tar-family) based on
/// ArchiveOptions.Format. Unlike IExtractionRouter, this needs no per-path format detection —
/// creation format is a single explicit choice for the whole operation.
/// </summary>
public interface IArchiveCreationRouter
{
    /// <summary>Creates an archive in the format given by <c>options.Format</c>. Never throws
    /// except OperationCanceledException on cancellation (T-F260).</summary>
    Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// T-F606: whether <see cref="ArchiveAsync"/> can write this archive into
    /// <see cref="ArchiveOptions.OutputStream"/> as it is made, with no file between: one archive, no
    /// recovery data, and a format Pakko writes in its own process (ZIP; tar, tar.gz and tar.zst
    /// where .NET writes them). Otherwise the caller stages it in a file. Never throws but on cancel.
    /// </summary>
    Task<bool> WritesToStreamAsync(ArchiveOptions options, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
