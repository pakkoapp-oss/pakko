using System.Buffers.Binary;
using Archiver.Core.IO;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F616: the LZMA2 data of the multithreaded xz the archive helper wrote, for the one folder of a 7z
/// Pakko writes around it (docs/DECISIONS.md, "T-F616"). The xz is the output of Pakko's own sandbox,
/// so it is parsed as untrusted: every size is checked against what is left of the file, every CRC32
/// is checked, and anything but one LZMA2 filter with both sizes in each block header fails.
/// </summary>
internal static class XzLzma2Reader
{
    private const int StreamHeaderBytes = 12;
    private const int StreamFooterBytes = 12;
    private const int CopyBufferBytes = 1 << 20;
    private const byte Lzma2FilterId = 0x21;
    private const byte MaxLzma2DictionaryProperty = 40;
    private static ReadOnlySpan<byte> HeaderMagic => [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0x00];

    /// <summary>What the copied LZMA2 stream is.</summary>
    /// <param name="DictionaryProperty">LZMA2's property byte for the folder: the largest any block asked.</param>
    /// <param name="PackedBytes">The bytes written to the destination, the end marker included.</param>
    /// <param name="UnpackedBytes">What the stream decompresses to.</param>
    internal sealed record Lzma2Data(byte DictionaryProperty, long PackedBytes, long UnpackedBytes);

    // The stream header: its magic, its flags (returned) and their CRC32.
    private static byte[] ReadStreamFlags(SafeFileHandle handle)
    {
        byte[] head = new byte[StreamHeaderBytes];
        ReadAll(RandomAccess.Read(handle, head, 0), head.Length, "the stream header");
        if (!head.AsSpan(0, 6).SequenceEqual(HeaderMagic))
            throw Bad("no xz stream header");
        byte[] flags = head[6..8];
        if (flags[0] != 0 || (flags[1] & 0xF0) != 0)
            throw Bad("reserved stream flags set");
        if (Crc(flags) != BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)))
            throw Bad("the stream header's CRC32");
        return flags;
    }

    // The stream footer, which must repeat the header's flags: where the index starts.
    private static long IndexStart(SafeFileHandle handle, long length, ReadOnlySpan<byte> flags)
    {
        byte[] foot = new byte[StreamFooterBytes];
        ReadAll(RandomAccess.Read(handle, foot, length - StreamFooterBytes), foot.Length, "the stream footer");
        if (foot[10] != (byte)'Y' || foot[11] != (byte)'Z')
            throw Bad("no xz stream footer");
        if (Crc(foot.AsSpan(4, 6)) != BinaryPrimitives.ReadUInt32LittleEndian(foot))
            throw Bad("the stream footer's CRC32");
        if (!foot.AsSpan(8, 2).SequenceEqual(flags))
            throw Bad("the footer's flags differ from the header's");
        long indexBytes = ((long)BinaryPrimitives.ReadUInt32LittleEndian(foot.AsSpan(4)) + 1) * 4;
        long indexStart = length - StreamFooterBytes - indexBytes;
        if (indexStart < StreamHeaderBytes)
            throw Bad("an index larger than the file");
        return indexStart;
    }

    /// <summary>
    /// Copies the LZMA2 data of <paramref name="xzPath"/> to <paramref name="destination"/>: each block's
    /// data without its end marker, one end marker after the last block. The blocks' uncompressed sizes
    /// must add up to <paramref name="expectedUnpacked"/>, the bytes Pakko fed.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not such an xz; the message says what is wrong.</exception>
    internal static async Task<Lzma2Data> CopyAsync(string xzPath, Stream destination, long expectedUnpacked, CancellationToken cancellationToken)
    {
        using SafeFileHandle handle = File.OpenHandle(xzPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        long length = RandomAccess.GetLength(handle);
        if (length < StreamHeaderBytes + StreamFooterBytes)
            throw Bad("shorter than a stream header and footer");

        byte[] flags = ReadStreamFlags(handle);
        int checkBytes = CheckBytes(flags[1] & 0x0F);
        long indexStart = IndexStart(handle, length, flags);

        var blocks = new Cursor(handle, StreamHeaderBytes, indexStart);
        var index = new Cursor(handle, indexStart, length - StreamFooterBytes);
        var indexCrc = new Crc32.Accumulator();
        if (index.ReadByte(ref indexCrc) != 0)
            throw Bad("no index indicator where the footer points");
        ulong records = index.ReadVarint(ref indexCrc);

        byte dictionary = 0;
        long packed = 0;
        long unpacked = 0;
        ulong blockCount = 0;
        byte[] buffer = new byte[CopyBufferBytes];
        while (blocks.Left > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Block block = ReadBlockHeader(blocks);
            if (blockCount >= records)
                throw Bad("more blocks than the index lists");
            blockCount++;
            MatchIndexRecord(index, ref indexCrc, block, checkBytes, blockCount);
            // Before the sum, which the declared sizes could carry past a long's range.
            if (block.UncompressedBytes > expectedUnpacked - unpacked)
                throw Bad($"block {blockCount} holds more than the {expectedUnpacked} bytes fed");

            dictionary = Math.Max(dictionary, block.DictionaryProperty);
            ResetsTheDictionary(blocks, blockCount);
            await blocks.CopyOutAsync(destination, block.CompressedBytes - 1, buffer, cancellationToken).ConfigureAwait(false);
            if (blocks.ReadByte() != 0x00)
                throw Bad($"block {blockCount} has no LZMA2 end marker");
            blocks.SkipZeros(Padding(block.CompressedBytes), "block padding");
            blocks.Skip(checkBytes);

            packed = checked(packed + block.CompressedBytes - 1);
            unpacked = checked(unpacked + block.UncompressedBytes);
        }
        if (blockCount != records)
            throw Bad("fewer blocks than the index lists");
        if (unpacked != expectedUnpacked)
            throw Bad($"{unpacked} bytes in the blocks, {expectedUnpacked} fed");

        index.SkipZeros(Padding(index.Position - indexStart), "index padding", ref indexCrc);
        if (index.Left != 4 || index.ReadUInt32() != indexCrc.Finish())
            throw Bad("the index's CRC32");

        destination.WriteByte(0x00);
        return new Lzma2Data(dictionary, packed + 1, unpacked);
    }

    // A block's index record: its unpadded size and its uncompressed size, as its header declared them.
    private static void MatchIndexRecord(Cursor index, ref Crc32.Accumulator indexCrc, Block block, int checkBytes, ulong blockNumber)
    {
        long unpadded = checked(block.HeaderBytes + block.CompressedBytes + checkBytes);
        if (index.ReadVarint(ref indexCrc) != (ulong)unpadded || index.ReadVarint(ref indexCrc) != (ulong)block.UncompressedBytes)
            throw Bad($"block {blockNumber} differs from its index record");
    }

    // Each block is a 7z folder's stretch on its own: its first LZMA2 chunk resets the dictionary.
    private static void ResetsTheDictionary(Cursor blocks, ulong blockNumber)
    {
        byte first = blocks.PeekByte();
        if (first != 0x01 && first < 0xE0)
            throw Bad($"block {blockNumber} does not start by resetting the dictionary");
    }

    private readonly record struct Block(long HeaderBytes, long CompressedBytes, long UncompressedBytes, byte DictionaryProperty);

    private static Block ReadBlockHeader(Cursor blocks)
    {
        long at = blocks.Position;
        byte sizeByte = blocks.PeekByte();
        if (sizeByte == 0)
            throw Bad($"an index indicator before the index, at {at}");
        int headerBytes = (sizeByte + 1) * 4;
        byte[] header = new byte[headerBytes];
        blocks.Read(header);
        if (Crc(header.AsSpan(0, headerBytes - 4)) != BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(headerBytes - 4)))
            throw Bad($"the block header's CRC32, at {at}");

        byte flags = header[1];
        if ((flags & 0x3C) != 0)
            throw Bad($"reserved block flags set, at {at}");
        if ((flags & 0x03) != 0)
            throw Bad($"more than one filter, at {at}");
        if ((flags & 0xC0) != 0xC0)
            throw Bad($"a block header without both sizes, at {at}");

        var fields = new HeaderFields(header.AsSpan(2, headerBytes - 6));
        ulong compressed = fields.Varint();
        ulong uncompressed = fields.Varint();
        if (fields.Varint() != Lzma2FilterId || fields.Varint() != 1)
            throw Bad($"a filter other than LZMA2, at {at}");
        byte dictionary = fields.Byte();
        if (dictionary > MaxLzma2DictionaryProperty)
            throw Bad($"an LZMA2 dictionary property past 40, at {at}");
        if (!fields.RestIsZero())
            throw Bad($"block header padding that is not zero, at {at}");

        // At least a chunk's control byte and the end marker; the data, its padding and a check must fit.
        if (compressed < 2 || uncompressed == 0 || compressed > (ulong)blocks.Left || uncompressed > long.MaxValue)
            throw Bad($"a block's sizes do not fit the file, at {at}");
        return new Block(headerBytes, (long)compressed, (long)uncompressed, dictionary);
    }

    private static int Padding(long bytes) => (int)((4 - (bytes & 3)) & 3);

    // The check's size by its ID (xz-file-format 2.1.1.2): 0, then 4, 8, 16, 32 and 64 bytes per three IDs.
    private static int CheckBytes(int id) => id == 0 ? 0 : 4 << ((id - 1) / 3);

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = new Crc32.Accumulator();
        crc.Update(bytes);
        return crc.Finish();
    }

    private static InvalidDataException Bad(string what) => new("The archive helper's xz stream is not what Pakko asked for: " + what + ".");

    private static void ReadAll(int read, int wanted, string what)
    {
        if (read != wanted)
            throw Bad("the file ended inside " + what);
    }

    // Fields inside one block header, never past it.
    private ref struct HeaderFields(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _at;

        public byte Byte()
        {
            if (_at >= _bytes.Length)
                throw Bad("a block header cut short");
            return _bytes[_at++];
        }

        public ulong Varint()
        {
            ulong value = 0;
            for (int i = 0; i < 9; i++)
            {
                byte b = Byte();
                value |= (ulong)(b & 0x7F) << (7 * i);
                if ((b & 0x80) == 0)
                    return i > 0 && b == 0 ? throw Bad("a number with a needless zero byte") : value;
            }
            throw Bad("a number longer than nine bytes");
        }

        public readonly bool RestIsZero() => !_bytes[_at..].ContainsAnyExcept((byte)0);
    }

    // Reads one region of the file, [start, end), never past its end.
    private sealed class Cursor(SafeFileHandle handle, long start, long end)
    {
        private readonly byte[] _one = new byte[1];

        public long Position { get; private set; } = start;

        public long Left => end - Position;

        public byte PeekByte()
        {
            Need(1);
            ReadAll(RandomAccess.Read(handle, _one, Position), 1, "a block");
            return _one[0];
        }

        public byte ReadByte()
        {
            byte b = PeekByte();
            Position++;
            return b;
        }

        public byte ReadByte(ref Crc32.Accumulator crc)
        {
            byte b = ReadByte();
            crc.Update([b]);
            return b;
        }

        public void Read(Span<byte> into)
        {
            Need(into.Length);
            ReadAll(RandomAccess.Read(handle, into, Position), into.Length, "a block header");
            Position += into.Length;
        }

        public ulong ReadVarint(ref Crc32.Accumulator crc)
        {
            ulong value = 0;
            for (int i = 0; i < 9; i++)
            {
                byte b = ReadByte(ref crc);
                value |= (ulong)(b & 0x7F) << (7 * i);
                if ((b & 0x80) == 0)
                    return i > 0 && b == 0 ? throw Bad("a number with a needless zero byte") : value;
            }
            throw Bad("a number longer than nine bytes");
        }

        public uint ReadUInt32()
        {
            Span<byte> four = stackalloc byte[4];
            Read(four);
            return BinaryPrimitives.ReadUInt32LittleEndian(four);
        }

        public void Skip(long bytes)
        {
            Need(bytes);
            Position += bytes;
        }

        public void SkipZeros(int bytes, string what)
        {
            var ignored = new Crc32.Accumulator();
            SkipZeros(bytes, what, ref ignored);
        }

        public void SkipZeros(int bytes, string what, ref Crc32.Accumulator crc)
        {
            for (int i = 0; i < bytes; i++)
            {
                if (ReadByte(ref crc) != 0)
                    throw Bad(what + " that is not zero");
            }
        }

        public async ValueTask CopyOutAsync(Stream destination, long bytes, byte[] buffer, CancellationToken cancellationToken)
        {
            Need(bytes);
            long at = Position;
            long left = bytes;
            while (left > 0)
            {
                int read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), at, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    throw Bad("the file ended inside a block");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                at += read;
                left -= read;
            }
            Position = at;
        }

        private void Need(long bytes)
        {
            if (bytes < 0 || bytes > Left)
                throw Bad("a size past the end of its part of the file");
        }
    }
}
