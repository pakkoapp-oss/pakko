using System.Collections.Concurrent;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F597: the buffers of one archive's chunked deflate, each large enough for a chunk read from a
/// source or deflated from one. The compute gate and the pipeline's window bound how many are out
/// at once (a chunk being read or compressed, a deflated one waiting to be written), so the pool
/// holds at most about twice the window, whatever the size of the files.
/// </summary>
internal sealed class ChunkBufferPool
{
    private readonly ConcurrentBag<byte[]> _idle = [];
    private int _created;

    public ChunkBufferPool(int chunkBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);
        ChunkBytes = chunkBytes;
        BufferSize = DeflateEncoderPool.Deflater.ChunkOutputBound(chunkBytes);
    }

    /// <summary>How much of a source each chunk holds.</summary>
    public int ChunkBytes { get; }

    /// <summary>Each buffer's length: room for a chunk deflated, which can be a little longer than the chunk.</summary>
    public int BufferSize { get; }

    /// <summary>How many buffers this pool has made.</summary>
    internal int Created => Volatile.Read(ref _created);

    public byte[] Rent()
    {
        if (_idle.TryTake(out byte[]? idle))
            return idle;
        Interlocked.Increment(ref _created);
        return new byte[BufferSize];
    }

    public void Return(byte[] buffer) => _idle.Add(buffer);
}
