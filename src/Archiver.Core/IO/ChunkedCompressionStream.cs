using System.IO.Compression;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;

namespace Archiver.Core.IO;

/// <summary>The codecs <see cref="ChunkedCompressionStream"/> writes.</summary>
internal enum ChunkCodec
{
    Gzip,
    Zstandard,

    /// <summary>T-F624: independent bzip2 streams, each compressed by one run of the archive helper.</summary>
    Bzip2,
}

/// <summary>
/// T-F579: a write-only stream that cuts its input into chunks of a fixed size and compresses each,
/// as an independent gzip member or Zstandard frame (with its checksum), on the thread pool; one
/// writer writes them in order. At most <c>window</c> chunks are in flight, and a write waits for the
/// oldest when that many are, so memory follows the window, not the input. Chunks are cut at fixed
/// offsets of the input: neither the window nor the writes' sizes nor <see cref="Flush"/> change the
/// bytes. <see cref="CompleteAsync"/> writes the last chunk; a stream disposed without it waits for
/// its workers and writes nothing more, for a caller that is abandoning the output. T-F623: the stream
/// owns its buffers - at most a window of inputs and outputs in flight and the chunk being filled, each
/// output sized to the codec's bound - and reuses them chunk after chunk, so a chunk leaves no garbage
/// (a growing output doubled into the large object heap: gzip peaked at 300 MB for 96 MB of workers).
/// T-F624: a compressor may be asynchronous (the archive helper's bzip2, one run a chunk); the stream
/// owns the token its chunks run under. The first write or completion that fails or is cancelled
/// cancels it there and then and is kept: every later write or completion throws it again at once,
/// waiting for no chunk and starting none (TarWriter writes its end blocks as it is disposed). A chunk's
/// failure is seen when it is the oldest; disposing cancels the rest, so no chunk in flight outlives the
/// archive it was writing. T-F630: the buffers are native memory, freed as the stream is disposed, once
/// every worker has ended: the next archive of the same process does not pay for this one's.
/// </summary>
internal sealed class ChunkedCompressionStream : Stream
{
    private const int GzipChunkBytes = 4 << 20;
    private const int ZstandardChunkBytes = 16 << 20;
    private const int Bzip2ChunkBytes = 16 << 20;
    private const int SliceBytes = 256 << 10;

    private readonly Stream _output;
    private readonly int _chunkBytes;
    private readonly int _window;
    private readonly int _outputBytes;
    private readonly Func<ReadOnlyMemory<byte>, Memory<byte>, CancellationToken, Task<int>> _compress;
    private readonly ChunkProgress? _progress;
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<(Task<int> Work, NativeBuffer Input, NativeBuffer Output)> _inFlight = new();
    private readonly Stack<NativeBuffer> _idleInputs = new();
    private readonly Stack<NativeBuffer> _idleOutputs = new();
    private readonly List<NativeBuffer> _buffers = [];
    private NativeBuffer? _chunk;
    private int _filled;
    private bool _wroteAny;
    private bool _completed;
    private bool _abandoned;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _fault;

    /// <param name="output">Where the compressed chunks go; not disposed here.</param>
    /// <param name="chunkBytes">The input bytes of each chunk but the last.</param>
    /// <param name="window">The most chunks compressing at once, at least one.</param>
    /// <param name="outputBytes">The room one chunk's compressed bytes may take at most.</param>
    /// <param name="compress">One chunk's input compressed into the output buffer given, returning the
    /// bytes written; runs on the thread pool.</param>
    internal ChunkedCompressionStream(Stream output, int chunkBytes, int window, int outputBytes, Func<ReadOnlyMemory<byte>, Memory<byte>, int> compress)
        : this(output, chunkBytes, window, outputBytes, (input, compressed, _) => Task.FromResult(compress(input, compressed)))
    {
    }

    /// <summary>T-F624: as above, with a compressor that is awaited and stops on the token given,
    /// which the stream cancels when a write or the completion fails or is cancelled, or the stream is
    /// disposed before it completes.</summary>
    internal ChunkedCompressionStream(Stream output, int chunkBytes, int window, int outputBytes, Func<ReadOnlyMemory<byte>, Memory<byte>, CancellationToken, Task<int>> compress,
        ChunkProgress? progress = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputBytes, 1);
        _output = output;
        _chunkBytes = chunkBytes;
        _window = window;
        _outputBytes = outputBytes;
        _compress = compress;
        _progress = progress;
    }

    /// <summary>A stream of <paramref name="codec"/> chunks at <paramref name="level"/>; T-F647: <paramref name="progress"/> is
    /// told each slice compressed.</summary>
    internal static ChunkedCompressionStream Create(Stream output, ChunkCodec codec, int level, int window, ChunkProgress? progress = null) => codec == ChunkCodec.Bzip2
        ? throw new ArgumentOutOfRangeException(nameof(codec), codec, "bzip2 chunks are compressed by the archive helper")
        : new(output, ChunkBytes(codec), window, OutputBound(codec, ChunkBytes(codec)),
            (input, compressed, stop) => Task.FromResult(Compress((codec, level), input, compressed, progress, stop)), progress);

    /// <summary>T-F624: a stream of bzip2 chunks, each compressed by <paramref name="compress"/> (the archive
    /// helper's runs, <see cref="Services.Sandbox.HelperBzip2Chunks"/>), which tells <paramref name="progress"/> itself.</summary>
    internal static ChunkedCompressionStream CreateBzip2(
        Stream output, int window, Func<ReadOnlyMemory<byte>, Memory<byte>, CancellationToken, Task<int>> compress, ChunkProgress? progress = null) =>
        new(output, Bzip2ChunkBytes, window, OutputBound(ChunkCodec.Bzip2, Bzip2ChunkBytes), compress, progress);

    /// <summary>T-F623: how many buffers this stream has made; a window's worth however many chunks.</summary>
    internal int BuffersMade { get; private set; }

    /// <summary>The most a chunk of <paramref name="chunkBytes"/> compresses to, a member's or frame's
    /// header and trailer and the stream's last flush included.</summary>
    internal static int OutputBound(ChunkCodec codec, int chunkBytes) => checked((int)(codec switch
    {
        ChunkCodec.Gzip => GZipEncoder.GetMaxCompressedLength(chunkBytes),
        ChunkCodec.Zstandard => ZstandardEncoder.GetMaxCompressedLength(chunkBytes),
        // The bzip2 manual (1.0.8, 3.5.1): "allocate an output buffer of size 1% larger than the
        // uncompressed data, plus six hundred extra bytes".
        ChunkCodec.Bzip2 => chunkBytes + (long)chunkBytes / 100 + 1 + 600,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    }) + OutputSlack);

    private const int OutputSlack = 64;

    /// <summary>A chunk's input size: a constant of the codec, so the bytes never depend on the machine.</summary>
    internal static int ChunkBytes(ChunkCodec codec) => codec switch
    {
        ChunkCodec.Gzip => GzipChunkBytes,
        ChunkCodec.Zstandard => ZstandardChunkBytes,
        ChunkCodec.Bzip2 => Bzip2ChunkBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    };

    /// <summary>
    /// T-F600: a chunk that does not compress, by T-F592's rule on its own bytes (so the choice never
    /// depends on the window), is written at the codec's cheapest level, its No compression (T-F627):
    /// gzip's 0 (stored blocks; zlib comes to them too, but only after searching every byte for
    /// matches), Zstandard's 1 (it has no stored level; at 1 such bytes pass as raw blocks, at 19 they
    /// cost 200 times the CPU). Zstandard's samples are judged at Deflate's Optimal quality. A chunk at
    /// the codec's Best level is never sampled (the user, 2026-12-18): Best always compresses, as a
    /// ZIP entry at Best (<see cref="ZipStorePredictor.Probes"/>).
    /// </summary>
    internal static int LevelFor(ChunkCodec codec, int level, ReadOnlyMemory<byte> input)
    {
        LevelCodec levelCodec = codec switch
        {
            ChunkCodec.Gzip => LevelCodec.Deflate,
            ChunkCodec.Zstandard => LevelCodec.Zstandard,
            // bzip2 has no stored mode and costs the same on what does not compress: no shortcut.
            ChunkCodec.Bzip2 => throw new ArgumentOutOfRangeException(nameof(codec), codec, "bzip2 chunks are compressed by the archive helper"),
            _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
        };
        int cheapest = CompressionLevels.Level(levelCodec, CompressionLevel.NoCompression);
        int best = CompressionLevels.Level(levelCodec, CompressionLevel.SmallestSize);
        int sampledAt = codec == ChunkCodec.Gzip ? level : DeflateEncoderPool.QualityOf(CompressionLevel.Optimal);
        return level > cheapest && level < best && ZipStorePredictor.ShouldStore(input, sampledAt) ? cheapest : level;
    }

    // .NET's gzip header has no time and no name (T-F413's rule for a bare .gz). The output is the
    // stream's own buffer, of the codec's bound: a stream over it never grows.
    // T-F644: fed in slices, so a cancel stops a chunk within one: a whole chunk is seconds at the top levels.
    // A coder's output does not depend on how its input is cut.
    private static int Compress(
        (ChunkCodec Codec, int Level) choice, ReadOnlyMemory<byte> input, Memory<byte> output, ChunkProgress? progress, CancellationToken stop)
    {
        (ChunkCodec codec, int level) = choice;
        using UnmanagedMemoryStream compressed = NativeBuffer.OpenWrite(output);
        int chunkLevel = LevelFor(codec, level, input);
        using (Stream coder = codec == ChunkCodec.Gzip
            ? new GZipStream(compressed, new ZLibCompressionOptions { CompressionLevel = chunkLevel }, leaveOpen: true)
            : new ZstandardStream(compressed, new ZstandardCompressionOptions { Quality = chunkLevel, AppendChecksum = true }, leaveOpen: true))
        {
            for (int at = 0; at < input.Length; at += SliceBytes)
            {
                stop.ThrowIfCancellationRequested();
                int slice = Math.Min(SliceBytes, input.Length - at);
                coder.Write(input.Span.Slice(at, slice));
                progress?.Compressed(slice);
            }
        }
        return checked((int)compressed.Position);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_completed;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    // A flush never cuts a chunk: the bytes would then depend on who flushes.
    public override void Flush() { /* chunks are written as they finish; CompleteAsync writes the last */ }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Write asynchronously: a full chunk may wait for the window.");

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_completed)
            throw new InvalidOperationException("The stream is complete.");
        _fault?.Throw();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (!buffer.IsEmpty)
            {
                _chunk ??= Take(_idleInputs, _chunkBytes);
                int take = Math.Min(buffer.Length, _chunkBytes - _filled);
                buffer.Span[..take].CopyTo(_chunk.Memory.Span[_filled..]);
                _filled += take;
                _progress?.Taken(take);
                buffer = buffer[take..];
                if (_filled == _chunkBytes)
                    await SubmitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await StopAsync(ex).ConfigureAwait(false);
            throw;
        }
    }

    // Keeps the first failure or cancel and stops every chunk in flight with it.
    private async Task StopAsync(Exception ex)
    {
        _fault ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        await _stop.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>Writes the last chunk (an empty member or frame when nothing was written) and every one in flight.</summary>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (_completed)
            return;
        _fault?.Throw();
        try
        {
            if (_filled > 0 || !_wroteAny)
                await SubmitAsync(cancellationToken).ConfigureAwait(false);
            while (_inFlight.Count > 0)
                await WriteOldestAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await StopAsync(ex).ConfigureAwait(false);
            throw;
        }
        _completed = true;
    }

    private async Task SubmitAsync(CancellationToken cancellationToken)
    {
        if (_inFlight.Count >= _window)
            await WriteOldestAsync(cancellationToken).ConfigureAwait(false);
        NativeBuffer input = _chunk ?? Take(_idleInputs, _chunkBytes);
        NativeBuffer output = Take(_idleOutputs, _outputBytes);
        int length = _filled;
        _chunk = null;
        _filled = 0;
        _wroteAny = true;
        CancellationToken stop = _stop.Token;
        _inFlight.Enqueue((Task.Run(() => _compress(input.Memory[..length], output.Memory, stop), stop), input, output));
    }

    private async Task WriteOldestAsync(CancellationToken cancellationToken)
    {
        (Task<int> work, NativeBuffer input, NativeBuffer output) = _inFlight.Peek();
        int written = await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        _inFlight.Dequeue();
        _idleInputs.Push(input);
        await _output.WriteAsync(output.Memory[..written], cancellationToken).ConfigureAwait(false);
        _idleOutputs.Push(output);
    }

    // Only the writer's side takes and gives back buffers, so the stacks need no lock.
    private NativeBuffer Take(Stack<NativeBuffer> idle, int length)
    {
        if (idle.TryPop(out NativeBuffer? buffer))
            return buffer;
        NativeBuffer made = new(length);
        _buffers.Add(made);
        BuffersMade++;
        return made;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_abandoned)
        {
            Abandon();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_abandoned)
            await _stop.CancelAsync().ConfigureAwait(false);
        while (_inFlight.TryDequeue(out (Task<int> Work, NativeBuffer Input, NativeBuffer Output) item))
        {
            try
            {
                await item.Work.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the caller is abandoning the output; the failure that stopped it already reached it
            }
        }
        FreeBuffers();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void Abandon()
    {
        _stop.Cancel();
        while (_inFlight.TryDequeue(out (Task<int> Work, NativeBuffer Input, NativeBuffer Output) item))
        {
            try
            {
                item.Work.Wait(CancellationToken.None);
            }
            catch (AggregateException)
            {
                // the caller is abandoning the output; the failure that stopped it already reached it
            }
        }
        FreeBuffers();
        _abandoned = true;
    }

    // Every worker has ended, so nothing but this stream holds a buffer: they are freed here and now.
    private void FreeBuffers()
    {
        foreach (NativeBuffer buffer in _buffers)
            ((IDisposable)buffer).Dispose();
        _buffers.Clear();
        _idleInputs.Clear();
        _idleOutputs.Clear();
        _chunk = null;
        _filled = 0;
    }
}
