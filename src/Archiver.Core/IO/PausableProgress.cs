using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F578: the one place a report says <see cref="ProgressReport.CanPause"/>: an engine that awaits
/// the run's <see cref="PauseGate"/> in its byte loops hands its progress through this, so only the
/// work it does itself, while it transfers, offers Pause.
/// </summary>
internal sealed class PausableProgress(IProgress<ProgressReport> inner) : IProgress<ProgressReport>
{
    /// <summary><paramref name="progress"/> marked pausable when the run has a gate; unchanged otherwise.</summary>
    public static IProgress<ProgressReport>? For(PauseGate? pause, IProgress<ProgressReport>? progress) =>
        pause is null || progress is null ? progress : new PausableProgress(progress);

    public void Report(ProgressReport value) => inner.Report(new ProgressReport
    {
        Percent = value.Percent,
        BytesTransferred = value.BytesTransferred,
        TotalBytes = value.TotalBytes,
        CurrentFile = value.CurrentFile,
        Phase = value.Phase,
        // At 100 % only the central directory, the rename and the summary are left, which no gate stops.
        CanPause = value.Phase == ProgressPhase.Transferring && value.Percent < 100,
    });
}
