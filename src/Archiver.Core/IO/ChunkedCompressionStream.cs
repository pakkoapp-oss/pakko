using System.Buffers;
using System.IO.Compression;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;

namespace Archiver.Core.IO;

/// <summary>The codecs <see cref="ChunkedCompressionStream"/> writes.</summary>
internal enum ChunkCodec
{
    Gzip,
    Zstandard,
}

/// <summary>
/// T-F579: a write-only stream that cuts its input into chunks of a fixed size and compresses each,
/// as an independent gzip member or Zstandard frame (with its checksum), on the thread pool; one
/// writer writes them in order. At most <c>window</c> chunks are in flight, and a write waits for the
/// oldest when that many are, so memory follows the window, not the input. Chunks are cut at fixed
/// offsets of the input: neither the window nor the writes' sizes nor <see cref="Flush"/> change the
/// bytes. <see cref="CompleteAsync"/> writes the last chunk; a stream disposed without it waits for
/// its workers and writes nothing more, for a caller that is abandoning the output.
/// </summary>
internal sealed class ChunkedCompressionStream : Stream
{
    private const int GzipChunkBytes = 4 << 20;
    private const int ZstandardChunkBytes = 16 << 20;

    private readonly Stream _output;
    private readonly int _chunkBytes;
    private readonly int _window;
    private readonly Func<ReadOnlyMemory<byte>, ArraySegment<byte>> _compress;
    private readonly Queue<(Task<ArraySegment<byte>> Work, byte[] Input)> _inFlight = new();
    private byte[]? _chunk;
    private int _filled;
    private bool _wroteAny;
    private bool _completed;

    /// <param name="output">Where the compressed chunks go; not disposed here.</param>
    /// <param name="chunkBytes">The input bytes of each chunk but the last.</param>
    /// <param name="window">The most chunks compressing at once, at least one.</param>
    /// <param name="compress">One chunk's input to its compressed bytes; runs on the thread pool.</param>
    internal ChunkedCompressionStream(Stream output, int chunkBytes, int window, Func<ReadOnlyMemory<byte>, ArraySegment<byte>> compress)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 1);
        _output = output;
        _chunkBytes = chunkBytes;
        _window = window;
        _compress = compress;
    }

    /// <summary>A stream of <paramref name="codec"/> chunks at <paramref name="level"/>.</summary>
    internal static ChunkedCompressionStream Create(Stream output, ChunkCodec codec, int level, int window) =>
        new(output, ChunkBytes(codec), window, input => Compress(codec, level, input));

    /// <summary>A chunk's input size: a constant of the codec, so the bytes never depend on the machine.</summary>
    internal static int ChunkBytes(ChunkCodec codec) => codec switch
    {
        ChunkCodec.Gzip => GzipChunkBytes,
        ChunkCodec.Zstandard => ZstandardChunkBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    };

    /// <summary>
    /// T-F600: a chunk that does not compress, by T-F592's rule on its own bytes (so the choice never
    /// depends on the window), is written at the codec's cheapest level, its No compression (T-F627):
    /// gzip's 0 (stored blocks; zlib comes to them too, but only after searching every byte for
    /// matches), Zstandard's 1 (it has no stored level; at 1 such bytes pass as raw blocks, at 19 they
    /// cost 200 times the CPU). Zstandard's samples are judged at Deflate's Optimal quality.
    /// </summary>
    internal static int LevelFor(ChunkCodec codec, int level, ReadOnlyMemory<byte> input)
    {
        int cheapest = codec switch
        {
            ChunkCodec.Gzip => CompressionLevels.Level(LevelCodec.Deflate, CompressionLevel.NoCompression),
            ChunkCodec.Zstandard => CompressionLevels.Level(LevelCodec.Zstandard, CompressionLevel.NoCompression),
            _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
        };
        int sampledAt = codec == ChunkCodec.Gzip ? level : DeflateEncoderPool.QualityOf(CompressionLevel.Optimal);
        return level > cheapest && ZipStorePredictor.ShouldStore(input, sampledAt) ? cheapest : level;
    }

    // .NET's gzip header has no time and no name (T-F413's rule for a bare .gz).
    private static ArraySegment<byte> Compress(ChunkCodec codec, int level, ReadOnlyMemory<byte> input)
    {
        var compressed = new MemoryStream(input.Length / 2 + 4096);
        int chunkLevel = LevelFor(codec, level, input);
        using (Stream coder = codec == ChunkCodec.Gzip
            ? new GZipStream(compressed, new ZLibCompressionOptions { CompressionLevel = chunkLevel }, leaveOpen: true)
            : new ZstandardStream(compressed, new ZstandardCompressionOptions { Quality = chunkLevel, AppendChecksum = true }, leaveOpen: true))
        {
            coder.Write(input.Span);
        }
        return new ArraySegment<byte>(compressed.GetBuffer(), 0, (int)compressed.Length);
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
        cancellationToken.ThrowIfCancellationRequested();
        while (!buffer.IsEmpty)
        {
            _chunk ??= ArrayPool<byte>.Shared.Rent(_chunkBytes);
            int take = Math.Min(buffer.Length, _chunkBytes - _filled);
            buffer.Span[..take].CopyTo(_chunk.AsSpan(_filled));
            _filled += take;
            buffer = buffer[take..];
            if (_filled == _chunkBytes)
                await SubmitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the last chunk (an empty member or frame when nothing was written) and every one in flight.</summary>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (_completed)
            return;
        if (_filled > 0 || !_wroteAny)
            await SubmitAsync(cancellationToken).ConfigureAwait(false);
        while (_inFlight.Count > 0)
            await WriteOldestAsync(cancellationToken).ConfigureAwait(false);
        _completed = true;
    }

    private async Task SubmitAsync(CancellationToken cancellationToken)
    {
        if (_inFlight.Count >= _window)
            await WriteOldestAsync(cancellationToken).ConfigureAwait(false);
        byte[] input = _chunk ?? ArrayPool<byte>.Shared.Rent(_chunkBytes);
        int length = _filled;
        _chunk = null;
        _filled = 0;
        _wroteAny = true;
        _inFlight.Enqueue((Task.Run(() => _compress(input.AsMemory(0, length)), cancellationToken), input));
    }

    private async Task WriteOldestAsync(CancellationToken cancellationToken)
    {
        (Task<ArraySegment<byte>> work, byte[] input) = _inFlight.Peek();
        ArraySegment<byte> compressed = await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        _inFlight.Dequeue();
        ArrayPool<byte>.Shared.Return(input);
        await _output.WriteAsync(compressed, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Abandon();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        while (_inFlight.TryDequeue(out (Task<ArraySegment<byte>> Work, byte[] Input) item))
        {
            try
            {
                await item.Work.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the caller is abandoning the output; the failure that stopped it already reached it
            }
            ArrayPool<byte>.Shared.Return(item.Input);
        }
        ReturnChunk();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void Abandon()
    {
        while (_inFlight.TryDequeue(out (Task<ArraySegment<byte>> Work, byte[] Input) item))
        {
            try
            {
                item.Work.Wait();
            }
            catch (AggregateException)
            {
                // the caller is abandoning the output; the failure that stopped it already reached it
            }
            ArrayPool<byte>.Shared.Return(item.Input);
        }
        ReturnChunk();
    }

    private void ReturnChunk()
    {
        if (_chunk is not null)
            ArrayPool<byte>.Shared.Return(_chunk);
        _chunk = null;
        _filled = 0;
    }
}
