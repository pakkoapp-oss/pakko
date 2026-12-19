using System.Collections.Concurrent;
using Archiver.Core.IO;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F597: the buffers of one archive's chunked deflate, each large enough for a chunk read from a
/// source or deflated from one. The compute gate and the pipeline's window bound how many are out
/// at once (a chunk being read or compressed, a deflated one waiting to be written), so the pool
/// holds at most about twice the window, whatever the size of the files. T-F630: disposed once the
/// pipeline has ended, it frees every buffer it made, so the next archive does not pay for them.
/// </summary>
internal sealed class ChunkBufferPool : IDisposable
{
    private readonly ConcurrentBag<NativeBuffer> _idle = [];
    private readonly ConcurrentQueue<NativeBuffer> _made = [];
    private int _freed;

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
    internal int Created => _made.Count + _freed;

    public NativeBuffer Rent()
    {
        if (_idle.TryTake(out NativeBuffer? idle))
            return idle;
        NativeBuffer made = new(BufferSize);
        _made.Enqueue(made);
        return made;
    }

    public void Return(NativeBuffer buffer) => _idle.Add(buffer);

    /// <summary>Frees every buffer, returned or not: only once no worker and no merge uses one.</summary>
    public void Dispose()
    {
        _idle.Clear();
        while (_made.TryDequeue(out NativeBuffer? buffer))
        {
            ((IDisposable)buffer).Dispose();
            _freed++;
        }
    }
}
