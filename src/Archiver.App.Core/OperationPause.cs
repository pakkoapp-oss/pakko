using Archiver.Core.Models;

namespace Archiver.App.Core;

/// <summary>
/// T-F578: the busy button's Pause/Resume for one run. Pause works only while the run's last report
/// says its work awaits the gate (<see cref="ProgressReport.CanPause"/>); a report from work no gate
/// stops means the run is moving, so a paused gate is resumed rather than shown as paused.
/// Used on the UI thread only (the reports arrive through <see cref="Progress{T}"/>).
/// </summary>
public sealed class OperationPause
{
    /// <summary>Handed to Core in the run's options.</summary>
    public PauseGate Gate { get; } = new();

    private bool _canPause;

    /// <summary>The gate is paused: the button shows Resume.</summary>
    public bool IsPaused => Gate.IsPaused;

    /// <summary>The button shows Pause or Resume.</summary>
    public bool IsAvailable => _canPause || IsPaused;

    /// <summary>Takes a report; true when <see cref="IsAvailable"/> or <see cref="IsPaused"/> changed.</summary>
    public bool Report(ProgressReport report)
    {
        (bool available, bool paused) before = (IsAvailable, IsPaused);
        _canPause = report.CanPause;
        if (!report.CanPause)
            Gate.Resume();
        return before != (IsAvailable, IsPaused);
    }

    /// <summary>Pauses or resumes; false when Pause is not available now.</summary>
    public bool Toggle()
    {
        if (IsPaused)
        {
            Gate.Resume();
            return true;
        }
        if (!_canPause)
            return false;
        Gate.Pause();
        return true;
    }
}
