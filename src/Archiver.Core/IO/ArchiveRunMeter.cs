using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F636: the bar of a run over several archives, on a <see cref="WorkMeter"/>. The percent climbs across the archives and
/// reaches 100 only at the last one's end. One archive alone gives its bytes too, as one percent of 409 GB is 4 GB;
/// several have no common total before each one's directory is read.
/// </summary>
internal sealed class ArchiveRunMeter
{
    private readonly WorkMeter _work;
    private readonly int _archives;
    private readonly int _readings;
    private int _archive;
    private long _total;
    private bool _ended;

    // readings: how many times the run reads each archive in all.
    public ArchiveRunMeter(IProgress<ProgressReport>? progress, PauseGate? pause, int archives, CancellationToken token, int readings = 1)
    {
        (_archives, _readings, Token) = (archives, readings, token);
        _work = new WorkMeter(PausableProgress.For(pause, progress), pause, Step, token);
    }

    public CancellationToken Token { get; }

    public void Start(int archive, long total = 0)
    {
        (_archive, _total, _ended) = (archive, total, false);
        _work.Restart();
    }

    public void SetTotal(long total) => _total = total;

    /// <inheritdoc cref="WorkMeter.Read"/>
    public void Read(long bytes) => _work.Read(bytes);

    /// <summary>For an entry with no data to wait in: a folder, an empty file, one refused or left out. An entry with data
    /// waits where it is read, so that the walk goes on filling the readers' queue.</summary>
    public void WithoutData() => _work.Checkpoint();

    /// <summary>One whole reading of the archive, told by how far it is.</summary>
    public PassProgress Reading(int reading) => (done, total) =>
    {
        double share = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
        _work.MoveTo((long)((reading + share) * _total));
        _work.Read(0);
    };

    /// <summary>All the bytes too: those of entries refused or left out were never read.</summary>
    public void End()
    {
        _ended = true;
        _work.Report(0);
    }

    private WorkStep? Step(long done)
    {
        long read = _ended ? _total : Math.Clamp(done / _readings, 0, _total);
        double share = _total > 0 ? Math.Clamp((double)done / _readings / _total, 0, 1) : 0;
        int percent = _ended ? (_archive + 1) * 100 / _archives : Math.Min(99, (int)((_archive + share) * 100 / _archives));
        return _archives > 1 ? new WorkStep(percent) : new WorkStep(percent, read, _total);
    }
}
