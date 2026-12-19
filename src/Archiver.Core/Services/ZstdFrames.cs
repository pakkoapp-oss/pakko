using System.Buffers.Binary;
using System.IO.Compression;

namespace Archiver.Core.Services;

/// <summary>
/// T-F579: what Pakko asks of a Zstandard stream (RFC 8878) beyond .NET's ZstandardStream: one
/// window bound for every reader, and where the frames end. ZstandardStream checks a frame's data
/// and checksum, and reports a frame cut short, but ends without a word on other bytes after the
/// last frame (measured on .NET 11), so a test would pass such a file.
/// </summary>
internal static class ZstdFrames
{
    /// <summary>libzstd's own default bound (ZSTD_WINDOWLOG_LIMIT_DEFAULT): a larger window is
    /// what zstd(1) also refuses without --long=31, and memory Pakko does not give an archive.</summary>
    internal const int MaxWindowLog2 = 27;

    private const uint FrameMagic = 0xFD2FB528;
    private const uint SkippableMagic = 0x184D2A50, SkippableMagicMask = 0xFFFFFFF0;
    private const int MagicLength = 4, BlockHeaderLength = 3, ChecksumLength = 4;
    private const int ReservedBlockType = 3, RleBlockType = 1;
    private const byte SingleSegmentFlag = 0x20, ReservedBit = 0x08, ChecksumFlag = 0x04;

    /// <summary>A decompressing stream over <paramref name="input"/>, held to <see cref="MaxWindowLog2"/>;
    /// a larger window throws <see cref="IOException"/> as it is read.</summary>
    internal static ZstandardStream Decompressing(Stream input) =>
        new(input, new ZstandardDecompressionOptions { MaxWindowLog2 = MaxWindowLog2 }, leaveOpen: true);

    /// <summary>True when <paramref name="head"/> starts a Zstandard frame or a skippable frame.</summary>
    internal static bool StartsAFrame(ReadOnlySpan<byte> head)
    {
        if (head.Length < MagicLength)
            return false;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(head);
        return magic == FrameMagic || (magic & SkippableMagicMask) == SkippableMagic;
    }

    /// <summary>
    /// True when the frames of <paramref name="file"/>, walked from its start by their headers
    /// and block headers (nothing is decoded), end exactly where the file does. False on a header
    /// that is not a frame's, a reserved bit or block type, or a frame that runs past the file.
    /// Every step moves forward at least three bytes, so the walk is bounded by the file's length.
    /// </summary>
    internal static bool EndWithTheFile(Stream file, CancellationToken cancellationToken)
    {
        long length = file.Length;
        long position = 0;
        Span<byte> field = stackalloc byte[MagicLength];
        while (position < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            file.Position = position;
            if (file.ReadAtLeast(field, MagicLength, throwOnEndOfStream: false) < MagicLength)
                return false;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(field);
            if ((magic & SkippableMagicMask) == SkippableMagic)
            {
                if (file.ReadAtLeast(field, MagicLength, throwOnEndOfStream: false) < MagicLength)
                    return false;
                position += 2 * MagicLength + BinaryPrimitives.ReadUInt32LittleEndian(field);
                continue;
            }
            if (magic != FrameMagic || FrameEnd(file, position, length, cancellationToken) is not { } end)
                return false;
            position = end;
        }
        return position == length;
    }

    // The end of the frame at start (RFC 8878, 3.1.1): its header, its blocks to the last, its checksum.
    private static long? FrameEnd(Stream file, long start, long length, CancellationToken cancellationToken)
    {
        int descriptor = file.ReadByte();
        if (descriptor < 0 || (descriptor & ReservedBit) != 0)
            return null;
        if (BlocksEnd(file, start + HeaderLength(descriptor), length, cancellationToken) is not { } position)
            return null;
        if ((descriptor & ChecksumFlag) != 0)
            position += ChecksumLength;
        return position <= length ? position : null;
    }

    // The frame header's length from its descriptor: magic, descriptor, window, dictionary id, content size.
    private static long HeaderLength(int descriptor)
    {
        bool singleSegment = (descriptor & SingleSegmentFlag) != 0;
        int dictionaryIdLength = (descriptor & 0x03) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        int contentSizeLength = (descriptor >> 6) switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        return MagicLength + 1 + (singleSegment ? 0 : 1) + dictionaryIdLength + contentSizeLength;
    }

    // Past the frame's last block, its blocks starting at position; null when one is reserved or runs past the file.
    private static long? BlocksEnd(Stream file, long position, long length, CancellationToken cancellationToken)
    {
        Span<byte> header = stackalloc byte[BlockHeaderLength];
        bool last;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            file.Position = position;
            if (file.ReadAtLeast(header, BlockHeaderLength, throwOnEndOfStream: false) < BlockHeaderLength)
                return null;
            int value = header[0] | (header[1] << 8) | (header[2] << 16);
            last = (value & 1) != 0;
            int type = (value >> 1) & 3;
            if (type == ReservedBlockType)
                return null;
            position += BlockHeaderLength + (type == RleBlockType ? 1 : value >> 3);
            if (position > length)
                return null;
        }
        while (!last);
        return position;
    }
}
