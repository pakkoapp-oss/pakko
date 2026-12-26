using Archiver.Core.Models;
using Archiver.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// What the archive helper sends from its sandbox, read from a pipe: a compressed stream it decompressed
/// (T-F622, <see cref="HelperDecompression"/>) or the entries it extracts, one after another (T-F658,
/// <see cref="HelperReader"/>). The bytes are untrusted. The stream ends (Read returns 0) only once the helper
/// exited and the caller's settle step found the run whole; anything else throws what that step made of it, so
/// a run cut short never reads as a clean end. Dispose and cancellation end the helper before they return.
/// Reads block their thread on the pipe: callers run them off the pool's async paths (Task.Run). A pause
/// needs nothing more: while nobody reads, the pipe fills and the helper waits.
/// </summary>
internal sealed class HelperDataStream : Stream
{
    private readonly FileStream _data;
    private readonly Task<(ArchiveHelperExit Exit, string LimitHit)> _run;
    private readonly Settle _settle;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _cancellation;
    private readonly long _bound;
    private readonly SafeFileHandle _archive;
    private readonly Action<long>? _onWhole;
    private readonly FirstPassCopy? _copy;
    private long _read;
    private bool _ended;
    private bool _disposed;

    private HelperDataStream(
        FileStream data, Task<(ArchiveHelperExit Exit, string LimitHit)> run, Settle settle, CancellationTokenSource stop,
        (long Bound, SafeFileHandle Archive, Action<long>? OnWhole, FirstPassCopy? Copy) read, CancellationToken cancellation)
    {
        (_bound, _archive, _onWhole, _copy) = read;
        _data = data;
        _run = run;
        _settle = settle;
        _stop = stop;
        _cancellation = cancellation;
    }

    /// <summary>Starts one run of the helper: gets the handles it takes (the archive, the pipe's write end)
    /// and what to call once it holds its own copy of the pipe.</summary>
    internal delegate Task<(ArchiveHelperExit Exit, string LimitHit)> Launch(
        (SafeFileHandle Archive, SafeFileHandle DataPipe) handles, Action onStarted, CancellationToken cancellationToken);

    /// <summary>The run after its pipe ended, and the bytes read: null when it is whole, else why it is not.
    /// A failure of the run itself is thrown by awaiting it here.</summary>
    internal delegate Exception? Settle(Func<(ArchiveHelperExit Exit, string LimitHit)> run, long read);

    /// <summary>
    /// Starts the helper on <paramref name="scope"/>'s archive. More than <paramref name="bound"/> bytes end
    /// the reading. <paramref name="onWhole"/> gets the length of a stream read whole; <paramref name="copy"/>
    /// takes every byte read.
    /// </summary>
    internal static HelperDataStream Start(
        TarSandboxScope scope, Launch launch, Settle settle, long bound, CancellationToken cancellationToken,
        Action<long>? onWhole = null, FirstPassCopy? copy = null)
    {
        SandboxedProcessLauncher.CreateDataPipe(out SafeFileHandle readEnd, out SafeFileHandle writeEnd);
        SafeFileHandle? archive = null;
        CancellationTokenSource? stop = null;
        try
        {
            archive = scope.ReopenArchiveForHelper();
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var data = new FileStream(readEnd, FileAccess.Read, 1 << 16, isAsync: false);
            Task<(ArchiveHelperExit Exit, string LimitHit)> run = launch((archive, writeEnd), writeEnd.Dispose, stop.Token);
            // Ours must close however the run ends, or a run that never started its helper leaves the
            // pipe open and a Read blocks for good.
            _ = run.ContinueWith(_ => writeEnd.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new HelperDataStream(data, run, settle, stop, (bound, archive, onWhole, copy), cancellationToken);
        }
        catch
        {
            writeEnd.Dispose();
            readEnd.Dispose();
            archive?.Dispose();
            stop?.Dispose();
            throw;
        }
    }

    /// <summary>How far the helper has read the compressed archive, for progress: the file pointer of the
    /// handle it reads, which this stream holds until it is disposed.</summary>
    public long CompressedPosition
    {
        get
        {
            if (!_disposed && TarSandboxScope.PositionOf(_archive) is { } position)
                field = Math.Max(field, position);
            return field;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ended || buffer.IsEmpty)
            return 0;
        int n = _data.Read(buffer);
        if (n > 0)
        {
            _read += n;
            if (_read > _bound)
                throw new SandboxStreamFailedException(CoreMessages.Text(MessageCode.CannotReadArchive, "the decompressed stream is larger than the archive allows"), null);
            _copy?.Add(buffer[..n]);
            return n;
        }
        Finish();
        return 0;
    }

    // The pipe ended: the stream is whole only when the helper says so, and wrote what was read.
    private void Finish()
    {
        Exception? failure;
        try
        {
            failure = _settle(() => _run.GetAwaiter().GetResult(), _read);
        }
        catch (OperationCanceledException)
        {
            _cancellation.ThrowIfCancellationRequested();
            throw;
        }
        if (failure is not null)
            throw failure;
        _ended = true;
        _onWhole?.Invoke(_read);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (!_run.IsCompleted)
                _stop.Cancel();
            try
            {
                _run.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or SandboxSetupException)
            {
                // the run was ended here, or had failed: a Read already reported what it found
            }
            finally
            {
                // Any other failure of the run (the DLL's signature, the helper's copy) still propagates,
                // but never keeps the user's archive or the pipe open behind it.
                _data.Dispose();
                _archive.Dispose();
                _stop.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { /* read-only */ }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
