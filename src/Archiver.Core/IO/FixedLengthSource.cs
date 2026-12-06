using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F579: a source file as an archive writer reads it: exactly the length it had when it was opened
/// (T-F357). A file that ends sooner, or has a byte past that length once it is read, throws, so an
/// archive never holds a header whose size disagrees with its data. Seekable only so that
/// <c>TarWriter</c> takes the length from it rather than copying the data into memory; it never seeks.
/// The copy stops between chunks while <see cref="PauseGate"/> is paused, and reports each chunk.
/// </summary>
internal sealed class FixedLengthSource : Stream
{
    private const int ChunkBytes = 1 << 20;

    private readonly FileStream _file;
    private readonly string _path;
    private readonly PauseGate? _pause;
    private readonly Action<int> _onBytes;
    private readonly long _length;
    private long _position;

    /// <param name="file">The source, just opened; disposed with this stream.</param>
    /// <param name="path">The path an error about it names.</param>
    /// <param name="pause">The run's gate; null: no pause.</param>
    /// <param name="onBytes">Called with each chunk's size as it is read.</param>
    internal FixedLengthSource(FileStream file, string path, PauseGate? pause, Action<int> onBytes)
    {
        _file = file;
        _path = path;
        _pause = pause;
        _onBytes = onBytes;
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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position == _length)
        {
            byte[] probe = new byte[1];
            EnsureEnded(await _file.ReadAsync(probe, cancellationToken).ConfigureAwait(false) == 0 ? -1 : probe[0]);
            return 0;
        }
        int read = await _file.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _length - _position)], cancellationToken).ConfigureAwait(false);
        return Counted(read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>The whole file in chunks, each awaited at the gate and reported; it throws as <see cref="ReadAsync(Memory{byte}, CancellationToken)"/> does.</summary>
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[(int)Math.Clamp(_length - _position, 1, ChunkBytes)];
        int read;
        while ((read = await ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            _onBytes(read);
            if (_pause is not null)
                await _pause.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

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
        if (disposing)
            _file.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _file.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
