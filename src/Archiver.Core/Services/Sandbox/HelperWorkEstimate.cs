using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F647: how far the archive helper is with what it was fed. xz on several threads takes a block for each thread at
/// once and is then silent until they are done: 72 MB in two seconds, nothing for the next thirty, and a small folder
/// was at 99 % for all of its run. So the bytes done are those accepted less the blocks still in work, and those blocks
/// count by the processor time the helper has used, which grows evenly.
/// </summary>
/// <param name="threads">The threads xz runs on.</param>
/// <param name="blockBytes">The block each takes.</param>
/// <param name="secondsPerByte">The processor time a byte costs, until the run's own blocks tell.</param>
/// <param name="pause">While paused nothing is reported, though the helper finishes the blocks it took.</param>
/// <param name="report">Told the bytes done since the last call, and the file last fed.</param>
internal sealed class HelperWorkEstimate(int threads, long blockBytes, double secondsPerByte, PauseGate? pause, Action<long, string> report)
{
    private const long MiB = 1024 * 1024;

    // Above this share of the blocks in work the estimate nears their end without reaching it: a byte that costs more
    // than expected slows the bar down and does not stop it.
    private const double SureShare = 0.8;

    // Processor time used between two accepted buffers from which on the feed was held by full blocks, not by the disk.
    private static readonly TimeSpan Held = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly WorkDone _done = new WorkDone(pause, report);
    private readonly long _mostInWork = threads * blockBytes;
    private double _secondsPerByte = secondsPerByte;
    private TimeSpan _used;
    private TimeSpan _usedAtLastAccept;
    private long _accepted;
    private string _file = "";

    /// <summary>
    /// The estimate for xz at <paramref name="level"/> on <paramref name="threads"/> threads; null on one, whose encoder
    /// takes a byte in as it compresses it (measured at 9). The block is liblzma's default, three dictionaries.
    /// </summary>
    internal static HelperWorkEstimate? ForXz(int level, int threads, PauseGate? pause, Action<long, string> report)
    {
        if (threads < 2)
            return null;
        long dictionary = level switch
        {
            0 => MiB / 4,
            1 => MiB,
            2 => 2 * MiB,
            <= 4 => 4 * MiB,
            <= 6 => 8 * MiB,
            7 => 16 * MiB,
            8 => 32 * MiB,
            _ => 64 * MiB,
        };
        // Measured on text (docs/DECISIONS.md, "T-F647"): 0.45 s a MiB at 1, 1.24 to 1.41 at 6, 1.26 at 9.
        double secondsPerMiB = level <= 1 ? 0.45 : 1.25;
        return new HelperWorkEstimate(threads, Math.Max(3 * dictionary, MiB), secondsPerMiB / MiB, pause, report);
    }

    /// <summary>The helper's stdin took <paramref name="bytes"/> of <paramref name="file"/>.</summary>
    public void Accept(long bytes, string file)
    {
        lock (_lock)
        {
            // Blocks ended and let the feed go on: about all that was accepted before is done.
            if (_accepted >= _mostInWork && _used - _usedAtLastAccept >= Held)
                _secondsPerByte = _used.TotalSeconds / _accepted;
            _accepted += bytes;
            _usedAtLastAccept = _used;
            _file = file;
            ReportDone();
        }
    }

    /// <summary>The processor time the helper has used so far.</summary>
    public void Used(TimeSpan processorTime)
    {
        lock (_lock)
        {
            _used = processorTime;
            ReportDone();
        }
    }

    /// <summary>The helper wrote its whole output: everything accepted is done.</summary>
    public void Finish()
    {
        lock (_lock)
            _done.MoveUpTo(_accepted, _file);
    }

    private void ReportDone()
    {
        long surelyDone = Math.Max(0, _accepted - _mostInWork);
        long inWork = _accepted - surelyDone;
        if (inWork == 0)
            return;
        double share = (_used.TotalSeconds / _secondsPerByte - surelyDone) / inWork;
        _done.MoveUpTo(surelyDone + (long)(inWork * Damped(share)), _file);
    }

    private static double Damped(double share) => share switch
    {
        <= 0 => 0,
        <= SureShare => share,
        _ => 1 - (1 - SureShare) * Math.Exp(-(share - SureShare) / (1 - SureShare)),
    };
}
