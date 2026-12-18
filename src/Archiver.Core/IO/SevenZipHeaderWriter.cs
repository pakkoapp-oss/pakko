using System.Buffers.Binary;

namespace Archiver.Core.IO;

/// <summary>
/// T-F616: the headers of a 7z whose one folder is LZMA2 data Pakko copied from the archive helper's
/// multithreaded xz. It stores what libarchive's 7z writer stores (docs/DECISIONS.md, "T-F616"): files
/// with data in the order fed, then empty files, then folders; kEmptyStream, kEmptyFile, kName, kMTime
/// and kAttributes as its make_header writes them. T-F629: the header is written plain into a spool,
/// then compressed into one more LZMA2 stream after the data, which <see cref="WriteEncodedHeader"/>
/// points at (kEncodedHeader), as libarchive and 7-Zip do.
/// </summary>
internal static class SevenZipHeaderWriter
{
    /// <summary>The signature header's size: where the packed data starts.</summary>
    internal const int SignatureHeaderBytes = 32;

    private const byte KEnd = 0x00;
    private const byte KHeader = 0x01;
    private const byte KEncodedHeader = 0x17;
    private const byte KMainStreamsInfo = 0x04;
    private const byte KFilesInfo = 0x05;
    private const byte KPackInfo = 0x06;
    private const byte KUnPackInfo = 0x07;
    private const byte KSubStreamsInfo = 0x08;
    private const byte KSize = 0x09;
    private const byte KCrc = 0x0A;
    private const byte KFolder = 0x0B;
    private const byte KCodersUnPackSize = 0x0C;
    private const byte KNumUnPackStream = 0x0D;
    private const byte KEmptyStream = 0x0E;
    private const byte KEmptyFile = 0x0F;
    private const byte KName = 0x11;
    private const byte KMTime = 0x14;
    private const byte KAttributes = 0x15;
    private const byte Lzma2Id = 0x21;

    // libarchive's attributes for a helper entry: ARCHIVE (0x20) or DIRECTORY (0x10), UNIX_EXTENSION
    // (0x8000), and the mode in the high half: 0100666 for a file, 040777 for a folder (main.c).
    internal const uint FileAttributes = 0x20 | 0x8000 | (0x81B6u << 16);
    internal const uint DirectoryAttributes = 0x10 | 0x8000 | (0x41FFu << 16);

    private static ReadOnlySpan<byte> Signature => [(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04];

    /// <summary>The 32 bytes at the start of the archive, pointing at a header of <paramref name="nextHeaderSize"/> bytes.</summary>
    internal static byte[] SignatureHeader(long nextHeaderOffset, long nextHeaderSize, uint nextHeaderCrc)
    {
        byte[] header = new byte[SignatureHeaderBytes];
        Signature.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12), nextHeaderOffset);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(20), nextHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), nextHeaderCrc);
        var crc = new Crc32.Accumulator();
        crc.Update(header.AsSpan(12, 20));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), crc.Finish());
        return header;
    }

    /// <summary>
    /// Writes the header for <paramref name="entries"/> to <paramref name="output"/>; one folder of
    /// <paramref name="packedBytes"/> LZMA2 bytes that decompress to <paramref name="unpackedBytes"/>, when
    /// any entry has data. Returns what <see cref="SignatureHeader"/> needs of it.
    /// </summary>
    internal static (long Bytes, uint Crc) WriteHeader(Stream output, SevenZipEntrySpool entries, long packedBytes, long unpackedBytes, byte dictionaryProperty)
    {
        var sink = new Sink(output);
        sink.Byte(KHeader);
        if (entries.Files > 0)
            WriteMainStreamsInfo(sink, entries, packedBytes, unpackedBytes, dictionaryProperty);

        long count = entries.Count;
        long empty = entries.EmptyFiles + entries.Directories;
        sink.Byte(KFilesInfo);
        sink.Number(count);
        if (empty > 0)
        {
            sink.Byte(KEmptyStream);
            sink.Number((count + 7) / 8);
            sink.Bits(count, i => i >= entries.Files);
        }
        if (entries.EmptyFiles > 0)
        {
            sink.Byte(KEmptyFile);
            sink.Number((empty + 7) / 8);
            sink.Bits(empty, i => i < entries.EmptyFiles);
        }

        sink.Byte(KName);
        sink.Number(entries.NameBytes + 1);
        sink.Byte(0); // External
        foreach (SevenZipEntry entry in All(entries))
        {
            sink.Bytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(entry.Name.AsSpan()));
            sink.Byte(0);
            sink.Byte(0);
        }

        sink.Byte(KMTime);
        sink.Number(2 + count * 8);
        sink.Byte(1); // all defined
        sink.Byte(0); // External
        Span<byte> time = stackalloc byte[8];
        foreach (SevenZipEntry entry in All(entries))
        {
            BinaryPrimitives.WriteInt64LittleEndian(time, entry.ModifiedUtc.ToFileTimeUtc());
            sink.Bytes(time);
        }

        sink.Byte(KAttributes);
        sink.Number(2 + count * 4);
        sink.Byte(1); // all defined
        sink.Byte(0); // External
        Span<byte> attributes = stackalloc byte[4];
        for (long i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(attributes, i < entries.Files + entries.EmptyFiles ? FileAttributes : DirectoryAttributes);
            sink.Bytes(attributes);
        }

        sink.Byte(KEnd);
        sink.Byte(KEnd);
        return (sink.Count, sink.Crc());
    }

    // The one folder of LZMA2 data, and each file's size (but the last's) and CRC32 in it.
    private static void WriteMainStreamsInfo(Sink sink, SevenZipEntrySpool entries, long packedBytes, long unpackedBytes, byte dictionaryProperty)
    {
        sink.Byte(KMainStreamsInfo);
        sink.Byte(KPackInfo);
        sink.Number(0);
        sink.Number(1);
        sink.Byte(KSize);
        sink.Number(packedBytes);
        sink.Byte(KEnd);

        sink.Byte(KUnPackInfo);
        sink.Byte(KFolder);
        sink.Number(1);
        sink.Byte(0); // External
        sink.Number(1); // one coder
        sink.Byte(0x20 | 1); // a one-byte id, with properties
        sink.Byte(Lzma2Id);
        sink.Number(1);
        sink.Byte(dictionaryProperty);
        sink.Byte(KCodersUnPackSize);
        sink.Number(unpackedBytes);
        sink.Byte(KEnd);

        sink.Byte(KSubStreamsInfo);
        if (entries.Files > 1)
        {
            sink.Byte(KNumUnPackStream);
            sink.Number(entries.Files);
            sink.Byte(KSize);
            long sizes = 0;
            foreach (SevenZipEntry file in entries.Read(SevenZipEntryKind.File))
            {
                if (++sizes == entries.Files)
                    break;
                sink.Number(file.Size);
            }
        }
        sink.Byte(KCrc);
        sink.Byte(1); // all defined
        Span<byte> crc = stackalloc byte[4];
        foreach (SevenZipEntry file in entries.Read(SevenZipEntryKind.File))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(crc, file.Crc);
            sink.Bytes(crc);
        }
        sink.Byte(KEnd);
        sink.Byte(KEnd);
    }

    /// <summary>
    /// T-F629: the header that points at the plain header's LZMA2 stream: <paramref name="packedBytes"/> at
    /// <paramref name="packPosition"/> (from the end of the signature header), decompressing to the
    /// <paramref name="unpackedBytes"/> of the plain header, whose CRC32 is <paramref name="headerCrc"/>. Laid
    /// out as libarchive's: PackInfo, then one folder of one LZMA2 coder, its size and its CRC. Returns what
    /// <see cref="SignatureHeader"/> needs of it.
    /// </summary>
    internal static (long Bytes, uint Crc) WriteEncodedHeader(Stream output, long packPosition, long packedBytes, long unpackedBytes, uint headerCrc, byte dictionaryProperty)
    {
        var sink = new Sink(output);
        sink.Byte(KEncodedHeader);
        sink.Byte(KPackInfo);
        sink.Number(packPosition);
        sink.Number(1);
        sink.Byte(KSize);
        sink.Number(packedBytes);
        sink.Byte(KEnd);

        sink.Byte(KUnPackInfo);
        sink.Byte(KFolder);
        sink.Number(1);
        sink.Byte(0); // External
        sink.Number(1); // one coder
        sink.Byte(0x20 | 1); // a one-byte id, with properties
        sink.Byte(Lzma2Id);
        sink.Number(1);
        sink.Byte(dictionaryProperty);
        sink.Byte(KCodersUnPackSize);
        sink.Number(unpackedBytes);
        sink.Byte(KCrc);
        sink.Byte(1); // all defined
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crc, headerCrc);
        sink.Bytes(crc);
        sink.Byte(KEnd);
        sink.Byte(KEnd);
        return (sink.Count, sink.Crc());
    }

    private static IEnumerable<SevenZipEntry> All(SevenZipEntrySpool entries) =>
        entries.Read(SevenZipEntryKind.File).Concat(entries.Read(SevenZipEntryKind.EmptyFile)).Concat(entries.Read(SevenZipEntryKind.Directory));

    /// <summary>7zFormat.txt's NUMBER: the first byte's leading 1 bits count the bytes after it.</summary>
    internal static int EncodeNumber(ulong value, Span<byte> into)
    {
        for (int extra = 0; extra < 8; extra++)
        {
            if (value < 1UL << (7 * (extra + 1)))
            {
                byte mask = (byte)(0xFF << (8 - extra));
                into[0] = (byte)(mask | (value >> (8 * extra)));
                for (int i = 0; i < extra; i++)
                    into[1 + i] = (byte)(value >> (8 * i));
                return 1 + extra;
            }
        }
        into[0] = 0xFF;
        BinaryPrimitives.WriteUInt64LittleEndian(into[1..], value);
        return 9;
    }

    // Writes to the output, counting the bytes and their CRC32.
    private sealed class Sink(Stream output)
    {
        private Crc32.Accumulator _crc = new();

        public long Count { get; private set; }

        public uint Crc() => _crc.Finish();

        public void Byte(byte value) => Bytes([value]);

        public void Number(long value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Span<byte> number = stackalloc byte[9];
            Bytes(number[..EncodeNumber((ulong)value, number)]);
        }

        public void Bits(long count, Func<long, bool> isSet)
        {
            byte current = 0;
            for (long i = 0; i < count; i++)
            {
                if (isSet(i))
                    current |= (byte)(0x80 >> (int)(i & 7));
                if ((i & 7) == 7)
                {
                    Byte(current);
                    current = 0;
                }
            }
            if ((count & 7) != 0)
                Byte(current);
        }

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            output.Write(bytes);
            _crc.Update(bytes);
            Count += bytes.Length;
        }
    }
}
