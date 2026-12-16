using Archiver.Core.IO;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F606: the stream an archive sent to a pipe is written through. It counts what was written, so
/// the writer's offsets come from here and never from the pipe, which cannot tell them; and it
/// buffers, since the pipe has no buffer of its own (T-F419) and a header is written a field at a
/// time. It cannot seek or cut. Disposing it neither flushes nor closes the pipe: what a failed run
/// left in the buffer is not sent, and the pipe is its owner's.
/// </summary>
internal sealed class SequentialOutput : Stream
{
    private const int BufferSize = 1024 * 1024;

    // BufferedStream flushes and closes what it wraps when it is disposed; neither may reach the pipe.
    private readonly DetachableStream _pipe;
    private readonly BufferedStream _buffered;
    private long _written;

    public SequentialOutput(Stream pipe)
    {
        _pipe = new DetachableStream(pipe);
        _buffered = new BufferedStream(_pipe, BufferSize);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;

    public override long Position
    {
        get => _written;
        set => throw new NotSupportedException("An archive sent to a stream is written once, in order.");
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _buffered.Write(buffer);
        _written += buffer.Length;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _buffered.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _written += buffer.Length;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => _buffered.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _buffered.FlushAsync(cancellationToken);

    /// <summary>
    /// For a run that failed while a writer is still to be disposed: from here on nothing reaches the
    /// pipe, the ending that writer's dispose writes included.
    /// </summary>
    public void Abandon() => _pipe.Detach();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("An archive sent to a stream is written once, in order.");
    public override void SetLength(long value) => throw new NotSupportedException("An archive sent to a stream cannot be cut back.");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DropAndRelease();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        DropAndRelease();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void DropAndRelease()
    {
        // The buffer's flush on dispose then writes nowhere: unfinished bytes are not sent.
        _pipe.Detach();
        _buffered.Dispose();
    }
}
