using Archiver.Core.IO;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F656: the tar a first pass decompressed in the sandbox, kept in a file for the second pass, so a
/// tar.xz or tar.bz2 is decompressed once. Only a help: whenever it cannot be kept it is dropped, and the second
/// pass decompresses again. It is dropped when it would pass half the volume's free space (the other half
/// is for the files), or <see cref="ArchiveEntrySecurity.MaxCompressionRatio"/> times the archive - so the
/// compression-bomb question is never asked with a copy on the disk -, when the disk rather than the
/// decompression sets the pace, and when it cannot be written. It is read only after <see cref="Whole"/>, which the
/// helper's own account of the stream calls. The file is new, open to nobody else while it lives, and goes
/// with its one handle, however the process ends.
/// </summary>
internal sealed class FirstPassCopy : IDisposable
{
    /// <summary>How many bytes are written between two looks at whether the disk sets the pace.</summary>
    internal const long PaceWindowBytes = 64L << 20;

    // The helper decompresses on while a piece is written: only when writing takes nearly all of the time
    // is the pipe always full, so the disk is slower than the codec.
    private const double WritingShareOfASlowDisk = 0.9;
    private const int BufferBytes = 1 << 20;

    private readonly long _limit;
    private readonly TimeProvider _clock;
    private readonly WorkRoot? _root;
    private Stream? _file;
    private byte[]? _buffer = new byte[BufferBytes];
    private int _buffered;
    private long _length;
    private long _windowLength;
    private long _windowStart;
    private TimeSpan _windowWriting;
    private bool _whole;

    internal FirstPassCopy(Stream file, long limit, TimeProvider clock, WorkRoot? root = null)
    {
        _file = file;
        _limit = limit;
        _clock = clock;
        _root = root;
        _windowStart = clock.GetTimestamp();
    }

    /// <summary>Whether the copy is still there.</summary>
    public bool IsKept => _file is not null;

    /// <summary>A copy in a work folder near <paramref name="workNear"/>, or null where none can be made.</summary>
    /// <param name="workNear">The folder the work folder goes beside, as the files will.</param>
    /// <param name="decompressedBound"><see cref="TarSandboxScope.DecompressedBound"/>.</param>
    public static FirstPassCopy? TryCreate(string workNear, long decompressedBound)
    {
        long limit = LimitFor(decompressedBound, ArchiveEntrySecurity.GetAvailableFreeSpace(workNear));
        if (limit == 0)
            return null;
        var root = WorkRoot.ForArchiveNear(workNear);
        try
        {
            var file = new FileStream(root.NewFile("tar", ""), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.DeleteOnClose);
            return new FirstPassCopy(file, limit, TimeProvider.System, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            root.Dispose();
            return null;
        }
    }

    /// <summary>The most a copy may hold.</summary>
    internal static long LimitFor(long decompressedBound, long freeSpace) => Math.Min(decompressedBound, freeSpace / 2);

    /// <summary>Takes the next bytes of the stream.</summary>
    public void Add(ReadOnlySpan<byte> bytes)
    {
        if (_file is null)
            return;
        if (bytes.Length > _limit - _length)
        {
            Drop();
            return;
        }
        _length += bytes.Length;
        while (bytes.Length > 0 && _buffer is { } buffer)
        {
            int taken = Math.Min(bytes.Length, buffer.Length - _buffered);
            bytes[..taken].CopyTo(buffer.AsSpan(_buffered));
            _buffered += taken;
            bytes = bytes[taken..];
            if (_buffered == buffer.Length)
                Flush();
        }
    }

    /// <summary>The stream ended whole after <paramref name="length"/> bytes: a copy of all of them may be read.</summary>
    public void Whole(long length)
    {
        if (_file is not null && length == _length)
            Flush();
        if (_file is null || length != _length)
            Drop();
        _whole = _file is not null;
        _buffer = null;
    }

    /// <summary>The copy from its start, or null when there is none to read: one that is not whole is dropped.</summary>
    public Stream? Open()
    {
        if (!_whole)
            Drop();
        if (_file is null)
            return null;
        _file.Position = 0;
        return new BufferedStream(new Reading(_file), 1 << 16);
    }

    /// <summary>Drops the copy when the volume has no room beside it for <paramref name="bytes"/> of files.</summary>
    public void LeaveRoomFor(long bytes, long freeSpace)
    {
        if (freeSpace < bytes)
            Drop();
    }

    /// <summary>Deletes the copy; a later pass decompresses again.</summary>
    public void Drop()
    {
        _file?.Dispose();
        _file = null;
        _buffer = null;
        _whole = false;
        _root?.Dispose();
    }

    public void Dispose() => Drop();

    private void Flush()
    {
        if (_file is null || _buffer is null || _buffered == 0)
            return;
        long start = _clock.GetTimestamp();
        try
        {
            _file.Write(_buffer, 0, _buffered);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Drop();
            return;
        }
        long now = _clock.GetTimestamp();
        _windowWriting += _clock.GetElapsedTime(start, now);
        _windowLength += _buffered;
        _buffered = 0;
        if (_windowLength < PaceWindowBytes)
            return;
        if (_windowWriting > _clock.GetElapsedTime(_windowStart, now) * WritingShareOfASlowDisk)
        {
            Drop();
            return;
        }
        (_windowLength, _windowWriting, _windowStart) = (0, TimeSpan.Zero, now);
    }

    // What the second pass reads. A failure here is this file's, not damage of the archive: it leaves as a
    // CoreTextIOException, which the tar reader's callers pass on as it is.
    private sealed class Reading(Stream file) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return file.Read(buffer);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CoreTextIOException(CoreMessages.Detail(ex), ex);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void Flush() { /* read-only */ }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
