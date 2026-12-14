using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F579: a source file as an archive writer reads it: exactly the length it had when it was opened
/// (T-F357). A file that ends sooner, or has a byte past that length once it is read, throws, so an
/// archive never holds a header whose size disagrees with its data. Seekable only so that
/// <c>TarWriter</c> takes the length from it rather than copying the data into memory; it never seeks.
/// The copy stops between chunks while <see cref="PauseGate"/> is paused, and reports each chunk.
/// T-F602: the file is a synchronous <see cref="FileStream"/> (T-F600: overlapped reads were slower), and
/// <see cref="ReadAsync(Memory{byte}, CancellationToken)"/> reads it synchronously: its own
/// <c>ReadAsync</c> moved each read to the thread pool, a hop per file that cost a tar of 3,000 small
/// files about 5 %. The cancellation is checked before each read.
/// </summary>
internal sealed class FixedLengthSource : Stream
{
    private const int ChunkBytes = 1 << 20;

    private readonly FileStream _file;
    private readonly string _path;
    private readonly PauseGate? _pause;
    private readonly Action<int> _onBytes;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private long _position;

    /// <param name="file">The source, just opened synchronously; disposed with this stream.</param>
    /// <param name="path">The path an error about it names.</param>
    /// <param name="pause">The run's gate; null: no pause.</param>
    /// <param name="onBytes">Called with each chunk's size as it is read.</param>
    /// <param name="leaveOpen">T-F602: <paramref name="file"/> stays open after this stream.</param>
    internal FixedLengthSource(FileStream file, string path, PauseGate? pause, Action<int> onBytes, bool leaveOpen = false)
    {
        _file = file;
        _path = path;
        _pause = pause;
        _onBytes = onBytes;
        _leaveOpen = leaveOpen;
        _length = file.Length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { /* read-only */ }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position == _length)
        {
            EnsureEnded(_file.ReadByte());
            return 0;
        }
        int read = _file.Read(buffer[..(int)Math.Min(buffer.Length, _length - _position)]);
        return Counted(read);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        try
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }
        catch (Exception ex) // a Stream's async read reports its failure in the task
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>The whole file in chunks, each awaited at the gate and reported; it throws as <see cref="ReadAsync(Memory{byte}, CancellationToken)"/> does.</summary>
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
        PausableCopy.CopyBlocksAsync(
            this, destination, new byte[(int)Math.Clamp(_length - _position, 1, ChunkBytes)], long.MaxValue,
            new CopyHooks(_pause, OnCopied: _onBytes), cancellationToken);

    private int Counted(int read)
    {
        if (read == 0)
            throw Changed();
        _position += read;
        return read;
    }

    private void EnsureEnded(int nextByte)
    {
        if (nextByte != -1)
            throw Changed();
    }

    private IOException Changed() => new($"'{_path}' changed while it was being archived.");

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
            _file.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_leaveOpen)
            await _file.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
