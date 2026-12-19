using System.Diagnostics;
using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// A read/write stream wrapper that counts bytes transferred and reports
/// progress as a percentage of a known total.
/// </summary>
internal sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly long _totalBytes;
    private readonly IProgress<ProgressReport> _progress;
    private readonly string? _currentFile;
    private readonly long _startOffset;
    private readonly int _passes;
    private long _counted;
    private long _bytesTransferred;
    private int _lastReported;
    private long _lastReportTimestamp;

    private static readonly long ThrottleTicks = Stopwatch.Frequency / 10;

    public ProgressStream(Stream inner, long totalBytes, IProgress<ProgressReport> progress)
        : this(inner, totalBytes, startOffset: 0, progress) { }

    // T-F634: passes is how many times the same bytes are read in all, each pass a share of them.
    public ProgressStream(Stream inner, long totalBytes, long startOffset, IProgress<ProgressReport> progress,
        string? currentFile = null, int passes = 1)
    {
        _startOffset = startOffset;
        _passes = passes;
        _inner = inner;
        _totalBytes = totalBytes;
        _bytesTransferred = startOffset;
        _progress = progress;
        _currentFile = currentFile;
        _lastReported = startOffset > 0 ? (int)Math.Min(100, startOffset * 100L / totalBytes) : -1;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = _inner.Read(buffer, offset, count);
        Report(read);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Report(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Report(read);
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        Report(count);
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Report(count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Report(buffer.Length);
    }

    /// <summary>Counts bytes another pass over the same data read (T-F634).</summary>
    internal void Report(long bytes)
    {
        if (bytes <= 0 || _totalBytes <= 0) return;
        _counted += bytes;
        _bytesTransferred = _startOffset + _counted / _passes;
        int pct = (int)Math.Min(100, _bytesTransferred * 100L / _totalBytes);
        // A new percent, or new bytes once the window passed: on a 409 GB total a percent is 4 GB.
        long now = Stopwatch.GetTimestamp();
        if (pct != _lastReported || now - _lastReportTimestamp >= ThrottleTicks)
        {
            _lastReported = pct;
            _lastReportTimestamp = now;
            _progress.Report(new ProgressReport
            {
                Percent          = pct,
                BytesTransferred = _bytesTransferred,
                TotalBytes       = _totalBytes,
                CurrentFile      = _currentFile
            });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
