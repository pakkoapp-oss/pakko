using System.Formats.Tar;
using System.Text;

namespace Archiver.Core.Services;

/// <summary>
/// T-F579: <c>TarWriter</c>'s output with each entry's pax extended header named
/// <c>&lt;dir&gt;/PaxHeader/&lt;name&gt;</c>, as libarchive names it, instead of .NET's
/// <c>&lt;dir&gt;/PaxHeaders.&lt;process id&gt;/&lt;name&gt;</c>: the same files then make the same
/// archive in every run, as the helper's and tar.exe's do. Readers take an entry's name from the
/// header's <c>path</c> record, never from this name. Each entry goes through
/// <see cref="WriteEntryAsync"/>; the first 512-byte block it writes must be a pax extended header,
/// or the write throws rather than renaming something else.
/// </summary>
internal sealed class PaxHeaderNameStream : Stream
{
    private const int Block = 512;
    private const int NameLength = 100;
    private const int ChecksumOffset = 148;
    private const int ChecksumLength = 8;
    private const int TypeOffset = 156;
    private const int MagicOffset = 257;

    private readonly Stream _output;
    private readonly bool _writeSynchronously;
    private readonly byte[] _header = new byte[Block];
    private string? _entryName;
    private int _held;

    /// <param name="output">Where the tar goes; not disposed here.</param>
    /// <param name="writeSynchronously">T-F602: <paramref name="output"/> is the archive's own synchronous
    /// <see cref="FileStream"/>, written synchronously: its <c>WriteAsync</c> moved each write to the
    /// thread pool, about 10 % of a tar of 3,000 small files. False for a stream whose writes wait for
    /// work (<see cref="IO.ChunkedCompressionStream"/>).</param>
    internal PaxHeaderNameStream(Stream output, bool writeSynchronously = false)
    {
        _output = output;
        _writeSynchronously = writeSynchronously;
    }

    /// <summary>
    /// Writes <paramref name="entry"/> through <paramref name="writer"/>, which writes into this stream,
    /// renaming the extended header it writes first.
    /// </summary>
    internal async Task WriteEntryAsync(TarWriter writer, TarEntry entry, CancellationToken cancellationToken)
    {
        _entryName = entry.Name;
        _held = 0;
        try
        {
            await writer.WriteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A cancelled or failed entry must not make the next blocks (the end records the writer's
            // dispose writes) its header.
            _entryName = null;
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Flush() => _output.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _output.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        int held = Hold(buffer);
        if (_entryName is null && held > 0)
            _output.Write(_header);
        _output.Write(buffer[held..]);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_writeSynchronously)
            return WriteThroughAsync(buffer, cancellationToken);
        try
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        catch (Exception ex) // a Stream's async write reports its failure in the task
        {
            return ValueTask.FromException(ex);
        }
    }

    private async ValueTask WriteThroughAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        int held = Hold(buffer.Span);
        if (_entryName is null && held > 0)
            await _output.WriteAsync(_header, cancellationToken).ConfigureAwait(false);
        if (held < buffer.Length)
            await _output.WriteAsync(buffer[held..], cancellationToken).ConfigureAwait(false);
    }

    // Takes what belongs to the expected header; when the block is whole, renames it and stops
    // expecting. Returns how many bytes of buffer it took.
    private int Hold(ReadOnlySpan<byte> buffer)
    {
        if (_entryName is null)
            return 0;
        int take = Math.Min(Block - _held, buffer.Length);
        buffer[..take].CopyTo(_header.AsSpan(_held));
        _held += take;
        if (_held == Block)
        {
            Rename(_entryName);
            _entryName = null;
        }
        return take;
    }

    private void Rename(string entryName)
    {
        Span<byte> header = _header;
        if (header[TypeOffset] != (byte)'x' || !header.Slice(MagicOffset, 6).SequenceEqual("ustar\0"u8))
            throw new InvalidDataException($"The tar writer did not write a pax extended header before '{entryName}'.");

        header[..NameLength].Clear();
        int written = Utf8Prefix(HeaderName(entryName), header[..NameLength]);
        if (written == 0)
            throw new InvalidDataException($"No name for the pax extended header of '{entryName}'.");

        header.Slice(ChecksumOffset, ChecksumLength).Fill((byte)' ');
        int checksum = 0;
        foreach (byte b in header)
            checksum += b;
        // As TarWriter writes it: six octal digits, a NUL, a space.
        Span<byte> field = header.Slice(ChecksumOffset, ChecksumLength);
        for (int i = 5; i >= 0; i--, checksum >>= 3)
            field[i] = (byte)('0' + (checksum & 7));
        field[6] = 0;
        field[7] = (byte)' ';
    }

    // libarchive's form: the entry's folder, "PaxHeader", the entry's last name.
    internal static string HeaderName(string entryName)
    {
        string trimmed = entryName.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        string folder = slash < 0 ? "." : trimmed[..slash];
        string last = slash < 0 ? trimmed : trimmed[(slash + 1)..];
        return $"{folder}/PaxHeader/{(last.Length == 0 ? "." : last)}";
    }

    // The longest prefix of whole characters that fits.
    private static int Utf8Prefix(string text, Span<byte> destination)
    {
        int written = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (written + rune.Utf8SequenceLength > destination.Length)
                break;
            written += rune.EncodeToUtf8(destination[written..]);
        }
        return written;
    }
}
