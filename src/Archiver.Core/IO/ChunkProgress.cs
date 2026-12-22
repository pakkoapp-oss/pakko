using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F647: how much of the files read into a <see cref="ChunkedCompressionStream"/> is compressed. A window of chunks is
/// read at once, 16 MiB each for Zstandard: a small folder at the Best level was all read in a second and then compressed
/// for twenty. The files' bytes count in the share of the stream's bytes that its workers are through with, so tar's
/// headers, which no total counts, carry the bar neither ahead nor behind.
/// </summary>
internal sealed class ChunkProgress(PauseGate? pause, Action<long, string> report)
{
    private readonly Lock _lock = new();
    private readonly WorkDone _done = new(pause, report);
    private long _read;
    private long _taken;
    private long _compressed;
    private string _file = "";

    /// <summary><paramref name="bytes"/> of <paramref name="file"/> were read from the disk.</summary>
    public void Read(long bytes, string file)
    {
        lock (_lock)
        {
            _read += bytes;
            _file = file;
        }
    }

    /// <summary>The stream took <paramref name="bytes"/> in: files' data, or tar's headers and padding.</summary>
    public void Taken(int bytes)
    {
        lock (_lock)
            _taken += bytes;
    }

    /// <summary>A worker is through with <paramref name="bytes"/> of what was taken; from any thread.</summary>
    public void Compressed(int bytes)
    {
        lock (_lock)
        {
            _compressed += bytes;
            _done.MoveUpTo((long)(_read * ((double)_compressed / _taken)), _file);
        }
    }
}
