using Archiver.Core.Models;
using Archiver.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F622: where a tar.xz, tar.bz2, tar.lzma, tar.lz or tar.Z .NET reads is decompressed - in the
/// archive helper's sandbox (its "decompress" mode), never in Pakko's process. Holds the scope the
/// helper runs in for the reader's life; each pass opens a fresh <see cref="HelperDecompression"/>.
/// The first pass is bounded as libarchive's own reading of the archive is: by the job's processor time
/// and the entry limits, never by a ratio to the archive's size, which a legitimate tar of one compressible
/// file passes. Every later pass is bounded by the length the first one read to its end.
/// T-F656: with a <paramref name="copy"/> the first pass keeps what it decompressed, and a later one reads that.
/// </summary>
internal sealed class SandboxDecompressor(TarSandboxScope scope, IReadOnlyList<string> rawArguments, FirstPassCopy? copy) : IDisposable
{
    // The most "--max-total" says: the helper parses up to 19 digits.
    private const long FirstPassBound = long.MaxValue;

    private long? _wholeLength;

    /// <summary>T-F656: how many times the helper decompressed the archive.</summary>
    public int Runs { get; private set; }

    /// <summary>
    /// A scope on <paramref name="archivePath"/> that runs <paramref name="helper"/>, for the codecs
    /// <see cref="HelperFormats.HeadArgumentsFor"/> gives raw arguments for; null for any other format, or
    /// where the probe lacks raw or the codec's filter (Windows 10's archiveint.dll).
    /// <paramref name="copyNear"/>: where the first pass's copy goes, when a second pass will read the archive.
    /// </summary>
    public static async Task<SandboxDecompressor?> TryCreateAsync(
        string archivePath, ArchiveFormat format, HelperSetup helper, string? copyNear, CancellationToken cancellationToken)
    {
        if (!DotNetTarReader.DecompressedInSandbox(format) || HelperFormats.HeadArgumentsFor(format, helper.Capabilities) is not { } raw)
            return null;
        TarSandboxScope scope = await TarSandboxScope.CreateAsync(archivePath, needsOutputDir: false, cancellationToken, helperSource: helper.HelperPath)
            .ConfigureAwait(false);
        return new SandboxDecompressor(scope, raw, copyNear is null ? null : FirstPassCopy.TryCreate(copyNear, scope.DecompressedBound));
    }

    /// <summary>The archive's one stream from its start: the first pass's copy where it is whole, else decompressed.</summary>
    public Stream Open(CancellationToken cancellationToken)
    {
        bool first = Runs == 0;
        if (!first && copy?.Open() is { } kept)
            return kept;
        Runs++;
        return HelperDecompression.Start(scope, rawArguments, _wholeLength ?? FirstPassBound, cancellationToken, OnWhole, copy: first ? copy : null);
    }

    /// <summary>T-F656: before <paramref name="files"/> files of <paramref name="bytes"/> together are written near the copy.</summary>
    public void LeaveRoomFor(long bytes, int files, string writtenNear)
    {
        if (copy is { IsKept: true })
            copy.LeaveRoomFor(bytes, files, ArchiveEntrySecurity.GetAvailableFreeSpace(writtenNear));
    }

    /// <summary>T-F656: no later pass is expected: the copy's room is free again.</summary>
    public void DropCopy() => copy?.Drop();

    private void OnWhole(long length)
    {
        if (_wholeLength is not null)
            return;
        _wholeLength = length;
        copy?.Whole(length);
    }

    public void Dispose()
    {
        copy?.Dispose();
        scope.Dispose();
    }
}

/// <summary>
/// T-F622: the archive's one compressed stream as the helper decompressed it in its sandbox, read from a
/// pipe. The bytes are untrusted (SECURITY.md): only .NET's TarReader parses them, with the checks of a
/// plain tar. The stream ends (Read returns 0) only once the helper exited with "D" and its count of the
/// bytes written agrees with the bytes read; anything else - a damaged or cut stream, a sandbox limit, a
/// protocol breach, more than the bound it was started with - throws
/// <see cref="SandboxStreamFailedException"/>, so a stream cut short never reads as a tar's clean end.
/// Dispose and cancellation end the helper before they return. Reads block their thread on the pipe:
/// the readers call them off the pool's async paths (Task.Run), as they read a FileStream.
/// </summary>
internal sealed class HelperDecompression : Stream
{
    private readonly FileStream _data;
    private readonly Task<(ArchiveHelperExit Exit, string LimitHit)> _run;
    private readonly ArchiveHelperOutput _output;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _cancellation;
    private readonly long _bound;
    private readonly SafeFileHandle _archive;
    private readonly Action<long>? _onWhole;
    private readonly FirstPassCopy? _copy;
    private long _read;
    private bool _ended;
    private bool _disposed;

    private HelperDecompression(
        FileStream data, Task<(ArchiveHelperExit Exit, string LimitHit)> run, ArchiveHelperOutput output, CancellationTokenSource stop,
        (long Bound, SafeFileHandle Archive, Action<long>? OnWhole, FirstPassCopy? Copy) read, CancellationToken cancellation)
    {
        (_bound, _archive, _onWhole, _copy) = read;
        _data = data;
        _run = run;
        _output = output;
        _stop = stop;
        _cancellation = cancellation;
    }

    /// <summary>
    /// Starts the helper on <paramref name="scope"/>'s archive, which may write at most
    /// <paramref name="bound"/> bytes. <paramref name="onWhole"/> gets the length of a stream read whole.
    /// <paramref name="helperBound"/>: a higher bound for the helper than for Pakko's own count, only so a
    /// test can see that count stop a helper that writes past it. <paramref name="copy"/> takes every byte read.
    /// </summary>
    internal static HelperDecompression Start(
        TarSandboxScope scope, IReadOnlyList<string> rawArguments, long bound, CancellationToken cancellationToken,
        Action<long>? onWhole = null, long? helperBound = null, FirstPassCopy? copy = null)
    {
        SandboxedProcessLauncher.CreateDataPipe(out SafeFileHandle readEnd, out SafeFileHandle writeEnd);
        SafeFileHandle? archive = null;
        CancellationTokenSource? stop = null;
        try
        {
            archive = scope.ReopenArchiveForHelper();
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var output = new ArchiveHelperOutput(ArchiveHelperMode.Decompress);
            var data = new FileStream(readEnd, FileAccess.Read, 1 << 16, isAsync: false);
            Task<(ArchiveHelperExit Exit, string LimitHit)> run = scope.RunDecompressorAsync(
                rawArguments, (archive, writeEnd), helperBound ?? bound, writeEnd.Dispose, output, stop.Token);
            // Ours must close however the run ends, or a run that never started its helper leaves the
            // pipe open and a Read blocks for good.
            _ = run.ContinueWith(_ => writeEnd.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new HelperDecompression(data, run, output, stop, (bound, archive, onWhole, copy), cancellationToken);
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
                throw Failed(CoreMessages.Text(MessageCode.CannotReadArchive, "the decompressed stream is larger than the archive allows"));
            _copy?.Add(buffer[..n]);
            return n;
        }
        Finish();
        return 0;
    }

    // The pipe ended: the stream is whole only when the helper says so, and wrote what was read.
    private void Finish()
    {
        (ArchiveHelperExit exit, string limitHit) settled;
        try
        {
            settled = _run.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            _cancellation.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SandboxSetupException)
        {
            throw Failed(ex is ICoreTextSource source ? source.Text : CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex);
        }
        if (Verdict(settled, _output, _read) is { } failure)
            throw Failed(failure);
        _ended = true;
        _onWhole?.Invoke(_read);
    }

    /// <summary>
    /// Why a stream whose pipe ended is not whole, or null when it is: the helper exited with "D", and its
    /// one entry's "K" count is <paramref name="read"/>, the bytes that came through the pipe.
    /// </summary>
    internal static CoreText? Verdict((ArchiveHelperExit Exit, string LimitHit) settled, ArchiveHelperOutput output, long read)
    {
        if (settled.Exit != ArchiveHelperExit.Done)
        {
            string detail = settled.LimitHit;
            if (detail.Length == 0)
                detail = output.Failure?.Message is { Length: > 0 } said ? said : "exit " + ((int)settled.Exit).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return CoreMessages.Text(MessageCode.CannotReadArchive, detail);
        }
        return output.EntryCount != 1 || output.Read.Count != 1 || output.Read[0].Bytes != read
            ? new ArchiveHelperProtocolException("a decompressed stream that is not the bytes the helper wrote").Text
            : null;
    }

    private static SandboxStreamFailedException Failed(CoreText text, Exception? inner = null) => new(text, inner);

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

/// <summary>
/// T-F622: the sandbox's decompressed stream did not end whole. An IOException, so .NET's first pass
/// leaves the archive to the helper's own reader (its damage then speaks for itself); a later pass, which
/// read the same stream whole before, reports it as the archive's damage.
/// </summary>
internal sealed class SandboxStreamFailedException(CoreText text, Exception? innerException) // NOSONAR: S3871 — internal, caught and turned into an ArchiveError as the other sandbox exceptions are
    : IOException(text.English, innerException), ICoreTextSource
{
    public CoreText Text { get; } = text;
}
