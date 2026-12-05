
namespace Archiver.Core.Models;

/// <summary>
/// T-F578: the busy button's Pause/Resume for one run. Pause works only while the run's last report
/// says its work awaits the gate (<see cref="ProgressReport.CanPause"/>); a report from work no gate
/// stops means the run is moving, so a paused gate is resumed rather than shown as paused.
/// One caller at a time: the App's UI thread, or Explorer's session under its lock.
/// Shared by the App and Explorer's operation window (T-F578), so the rule has one owner.
/// </summary>
public sealed class OperationPause
{
    /// <summary>A new gate, or the one the run already took (Explorer's window started late, T-F356).</summary>
    public OperationPause(PauseGate? gate = null) => Gate = gate ?? new PauseGate();

    /// <summary>Handed to Core in the run's options.</summary>
    public PauseGate Gate { get; }

    private bool _canPause;
    private bool _released;

    /// <summary>The gate is paused: the button shows Resume.</summary>
    public bool IsPaused => Gate.IsPaused;

    /// <summary>The button shows Pause or Resume.</summary>
    public bool IsAvailable => _canPause || IsPaused;

    /// <summary>Takes a report; true when <see cref="IsAvailable"/> or <see cref="IsPaused"/> changed.</summary>
    public bool Report(ProgressReport report)
    {
        (bool available, bool paused) before = (IsAvailable, IsPaused);
        _canPause = report.CanPause && !_released;
        if (!_canPause)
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

    /// <summary>Sets the state asked for: Explorer's window asks for what it will show, so a second
    /// click before the answer does not undo the first. True when the gate changed.</summary>
    public bool Request(bool pause)
    {
        if (pause == IsPaused || (pause && !_canPause))
            return false;
        if (pause)
            Gate.Pause();
        else
            Gate.Resume();
        return true;
    }

    /// <summary>Nobody is left to resume the run (its window is gone): resumes, and Pause stays off.</summary>
    public void Release()
    {
        _released = true;
        _canPause = false;
        Gate.Resume();
    }
}
