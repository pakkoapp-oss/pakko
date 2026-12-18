using System.Buffers.Binary;

namespace Archiver.Core.IO;

/// <summary>T-F616: what a 7z entry is, by where it goes in the header.</summary>
internal enum SevenZipEntryKind
{
    /// <summary>A file with data: one substream of the folder, in the order fed.</summary>
    File,

    /// <summary>A file of no bytes: no substream.</summary>
    EmptyFile,

    /// <summary>A folder.</summary>
    Directory,
}

/// <summary>One entry of a 7z Pakko writes (T-F616).</summary>
/// <param name="Name">Its name, parts joined by '/'.</param>
/// <param name="Size">Its bytes; 0 for a folder.</param>
/// <param name="ModifiedUtc">Its time.</param>
/// <param name="Crc">The CRC32 of its bytes; 0 without any.</param>
/// <param name="Kind">File, empty file or folder.</param>
internal sealed record SevenZipEntry(string Name, long Size, DateTime ModifiedUtc, uint Crc, SevenZipEntryKind Kind);

/// <summary>
/// T-F616: the entries of a 7z being written, in a file instead of memory, so a folder of a million
/// files costs the header writer no more memory than one of ten; it reads them back once per header
/// property, a kind at a time, in the order they were added.
/// </summary>
internal sealed class SevenZipEntrySpool : IDisposable
{
    private const int FixedRecordBytes = 1 + 8 + 8 + 4 + 4;
    private readonly FileStream _file;
    private readonly BufferedStream _writer;
    private bool _sealed;

    /// <summary>Starts an empty spool at <paramref name="path"/>, a new file deleted on dispose.</summary>
    public SevenZipEntrySpool(string path)
    {
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        _writer = new BufferedStream(_file, 1 << 16);
    }

    /// <summary>How many entries of each kind were added.</summary>
    public long Files { get; private set; }

    /// <inheritdoc cref="Files"/>
    public long EmptyFiles { get; private set; }

    /// <inheritdoc cref="Files"/>
    public long Directories { get; private set; }

    /// <summary>Every entry.</summary>
    public long Count => Files + EmptyFiles + Directories;

    /// <summary>The bytes of every name in UTF-16 with its terminator, as kName stores them.</summary>
    public long NameBytes { get; private set; }

    /// <summary>Adds an entry; a file of no bytes becomes an <see cref="SevenZipEntryKind.EmptyFile"/>.</summary>
    public void Add(string name, long size, DateTime modifiedUtc, uint crc, bool isDirectory)
    {
        ObjectDisposedException.ThrowIf(_sealed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (name.Length == 0 || name.Contains('\0'))
            throw new ArgumentException("A 7z name is not empty and holds no NUL.", nameof(name));
        SevenZipEntryKind kind = SevenZipEntryKind.Directory;
        if (!isDirectory)
            kind = size == 0 ? SevenZipEntryKind.EmptyFile : SevenZipEntryKind.File;
        Span<byte> fixedPart = stackalloc byte[FixedRecordBytes];
        fixedPart[0] = (byte)kind;
        BinaryPrimitives.WriteInt64LittleEndian(fixedPart[1..], isDirectory ? 0 : size);
        BinaryPrimitives.WriteInt64LittleEndian(fixedPart[9..], modifiedUtc.ToUniversalTime().Ticks);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedPart[17..], kind == SevenZipEntryKind.File ? crc : 0);
        BinaryPrimitives.WriteInt32LittleEndian(fixedPart[21..], name.Length);
        _writer.Write(fixedPart);
        _writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(name.AsSpan()));
        switch (kind)
        {
            case SevenZipEntryKind.File: Files++; break;
            case SevenZipEntryKind.EmptyFile: EmptyFiles++; break;
            default: Directories++; break;
        }
        NameBytes = checked(NameBytes + (name.Length + 1L) * 2);
    }

    /// <summary>The entries of <paramref name="kind"/>, in the order added. Adding ends with the first read.</summary>
    public IEnumerable<SevenZipEntry> Read(SevenZipEntryKind kind)
    {
        if (!_sealed)
        {
            _writer.Flush();
            _sealed = true;
        }
        return ReadIterator(kind);
    }

    private IEnumerable<SevenZipEntry> ReadIterator(SevenZipEntryKind kind)
    {
        var reader = new WindowReader(_file.SafeFileHandle, _file.Length);
        byte[] fixedPart = new byte[FixedRecordBytes];
        char[] name = [];
        long position = 0;
        while (position < reader.Length)
        {
            reader.Read(position, fixedPart);
            var entryKind = (SevenZipEntryKind)fixedPart[0];
            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(fixedPart.AsSpan(21));
            long nameAt = position + FixedRecordBytes;
            position = nameAt + nameLength * 2L;
            if (entryKind != kind)
                continue;
            if (name.Length < nameLength)
                name = new char[nameLength];
            reader.Read(nameAt, System.Runtime.InteropServices.MemoryMarshal.AsBytes(name.AsSpan(0, nameLength)));
            yield return new SevenZipEntry(
                new string(name, 0, nameLength),
                BinaryPrimitives.ReadInt64LittleEndian(fixedPart.AsSpan(1)),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(fixedPart.AsSpan(9)), DateTimeKind.Utc),
                BinaryPrimitives.ReadUInt32LittleEndian(fixedPart.AsSpan(17)),
                entryKind);
        }
    }

    // Reads the spool through a 64 KiB window, so a pass costs a read per window, not per record.
    private sealed class WindowReader(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long length)
    {
        private readonly byte[] _window = new byte[1 << 16];
        private long _windowAt = -1;
        private int _windowBytes;

        public long Length => length;

        public void Read(long at, Span<byte> into)
        {
            while (into.Length > 0)
            {
                if (_windowAt < 0 || at < _windowAt || at >= _windowAt + _windowBytes)
                {
                    _windowAt = at;
                    _windowBytes = RandomAccess.Read(handle, _window, at);
                    if (_windowBytes == 0)
                        throw new EndOfStreamException("The 7z entry spool ended inside a record.");
                }
                int offset = (int)(at - _windowAt);
                int take = Math.Min(into.Length, _windowBytes - offset);
                _window.AsSpan(offset, take).CopyTo(into);
                into = into[take..];
                at += take;
            }
        }
    }

    public void Dispose()
    {
        _sealed = true;
        _writer.Dispose();
        _file.Dispose();
    }
}
