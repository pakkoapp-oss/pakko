using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F647: the bytes done of work that takes its input in long before it is through with it (xz's blocks,
/// <see cref="ChunkedCompressionStream"/>'s chunks), told onward only as they grow and never while paused: the blocks
/// already taken are finished then, but a paused bar that goes on moving looks as if Pause did not work. Not
/// thread-safe: its owner holds a lock.
/// </summary>
internal sealed class WorkDone(PauseGate? pause, Action<long, string> report)
{
    private long _reported;

    public void MoveUpTo(long done, string file)
    {
        if (done <= _reported || pause is { IsPaused: true })
            return;
        long more = done - _reported;
        _reported = done;
        report(more, file);
    }
}
