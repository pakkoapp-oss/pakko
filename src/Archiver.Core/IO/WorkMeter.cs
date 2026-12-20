using System.Diagnostics;
using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>How far a run is: what a <see cref="WorkMeter"/>'s caller makes of the bytes done.</summary>
internal readonly record struct WorkStep(int Percent, long BytesTransferred = 0, long TotalBytes = 0)
{
    /// <summary><paramref name="done"/> of <paramref name="total"/> bytes, never past the total; the percent in double, so that
    /// no size wraps it. Null, nothing to say, without a total.</summary>
    public static WorkStep? Of(long done, long total, int maxPercent = 100)
    {
        if (total <= 0)
            return null;
        long shown = Math.Clamp(done, 0, total);
        return new WorkStep(Math.Min(maxPercent, (int)(shown * 100.0 / total)), shown, total);
    }
}

/// <summary>
/// T-F636: the one owner of progress, pause and cancel inside a long read. A loop says how many bytes it
/// moved; the paths differ only in <c>describe</c>, what those bytes mean for the run's bar. A report is made once
/// in 100 ms, the first at once, one at a time and never backwards, from any number of threads;
/// <see cref="Finish"/> says the end.
/// </summary>
internal sealed class WorkMeter
{
    private static readonly long Window = Stopwatch.Frequency / 10;

    private readonly IProgress<ProgressReport>? _progress;
    private readonly PauseGate? _pause;
    private readonly CancellationToken _token;
    private readonly Lock _reporting = new();
    private readonly Func<long, WorkStep?> _describe;
    private long _done;
    private string? _currentFile;
    private WorkStep _last = new(-1);
    private long _lastTimestamp;

    public WorkMeter(IProgress<ProgressReport>? progress, PauseGate? pause, Func<long, WorkStep?> describe, CancellationToken token)
    {
        _progress = progress;
        _pause = pause;
        _describe = describe;
        _token = token;
        _lastTimestamp = Stopwatch.GetTimestamp() - Window;
    }

    /// <summary>Starts the bytes over for the next part of the run, such as its next archive; the percent goes on.
    /// Not while another thread still counts the part before.</summary>
    public void Restart()
    {
        lock (_reporting)
        {
            MoveTo(0);
            _last = _last with { BytesTransferred = 0, TotalBytes = 0 };
            Volatile.Write(ref _lastTimestamp, Stopwatch.GetTimestamp() - Window);
        }
    }

    /// <summary>Sets the bytes done, without a report: where the next item starts, whatever the one before it read.</summary>
    public void MoveTo(long done) => Interlocked.Exchange(ref _done, done);

    /// <summary>For an item with no data to wait in, such as a folder: stops on cancel, waits while paused.</summary>
    public void Checkpoint()
    {
        _token.ThrowIfCancellationRequested();
        _pause?.Wait(_token);
    }

    /// <summary>After each buffer of a synchronous loop: stops on cancel, counts, waits while paused, reports.</summary>
    public void Read(long bytes, string? currentFile = null)
    {
        _token.ThrowIfCancellationRequested();
        Interlocked.Add(ref _done, bytes);
        _pause?.Wait(_token);
        Send(currentFile);
    }

    /// <summary>After each buffer of an asynchronous loop, which waits for the gate itself without holding a
    /// thread: stops on cancel, counts, reports.</summary>
    public void Count(long bytes, string? currentFile = null)
    {
        _token.ThrowIfCancellationRequested();
        Report(bytes, currentFile);
    }

    /// <summary>Counts and reports only, where an exception would be lost or would leave work half done: a
    /// commit into the user's folder, a process's output.</summary>
    public void Report(long bytes, string? currentFile = null)
    {
        Interlocked.Add(ref _done, bytes);
        Send(currentFile);
    }

    /// <summary>Reports where the run got to, however soon after the last report: at the end of a part or of the run.</summary>
    public void Finish() => Send(null, always: true);

    // Called at every buffer, so all it does between two reports is look at the clock.
    private void Send(string? currentFile, bool always = false)
    {
        if (currentFile is not null)
            _currentFile = currentFile; // whichever of several workers was last: the name is only shown
        if (_progress is null || !(always || WindowPassed()))
            return;
        lock (_reporting)
        {
            if (!(always || WindowPassed()) || _describe(Interlocked.Read(ref _done)) is not { } step || IsBehind(step) || (always && step == _last))
                return;
            _last = step;
            Volatile.Write(ref _lastTimestamp, Stopwatch.GetTimestamp());
            _progress.Report(new ProgressReport
            {
                Percent = step.Percent,
                BytesTransferred = step.BytesTransferred,
                TotalBytes = step.TotalBytes,
                CurrentFile = _currentFile,
            });
        }
    }

    private bool WindowPassed() => Stopwatch.GetTimestamp() - Volatile.Read(ref _lastTimestamp) >= Window;

    // Bytes are compared within one total only: a run of several archives starts them over at each.
    private bool IsBehind(WorkStep step) =>
        step.Percent < _last.Percent
        || (step.Percent == _last.Percent && step.TotalBytes == _last.TotalBytes && step.BytesTransferred < _last.BytesTransferred);
}
