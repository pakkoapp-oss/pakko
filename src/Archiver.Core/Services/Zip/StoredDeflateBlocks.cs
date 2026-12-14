using System.Buffers.Binary;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F606: bytes as deflate's stored blocks (RFC 1951, 3.2.4: BTYPE 00, then LEN and NLEN) - what a
/// file that would be Stored becomes in an archive sent to a stream, as 7-Zip writes no Stored entry
/// there: a reader that streams finds the end of deflate data by itself, never that of Stored data.
/// Five bytes per 65,535; every block starts on a byte, so pieces written one after another are one
/// stream, as the deflated chunks are (T-F597).
/// </summary>
internal static class StoredDeflateBlocks
{
    private const int MaxBlock = ushort.MaxValue;
    private const int HeaderLength = 5;

    /// <summary>The room <see cref="Write"/> needs for <paramref name="inputLength"/> bytes.</summary>
    public static int Bound(int inputLength) =>
        checked(inputLength + (HeaderLength * Math.Max(1, (inputLength + MaxBlock - 1) / MaxBlock)));

    /// <summary>
    /// Writes <paramref name="input"/> into <paramref name="destination"/> as stored blocks, the last
    /// of them final when <paramref name="last"/>; returns the bytes written. Empty input is one
    /// empty block.
    /// </summary>
    public static int Write(ReadOnlySpan<byte> input, Span<byte> destination, bool last)
    {
        if (destination.Length < Bound(input.Length))
            throw new ArgumentException($"{destination.Length} bytes cannot hold {input.Length} bytes as stored blocks.", nameof(destination));
        int written = 0;
        int offset = 0;
        do
        {
            int length = Math.Min(MaxBlock, input.Length - offset);
            bool final = last && input.Length - offset <= MaxBlock;
            destination[written] = final ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(destination[(written + 1)..], (ushort)length);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[(written + 3)..], (ushort)~length);
            input.Slice(offset, length).CopyTo(destination[(written + HeaderLength)..]);
            written += HeaderLength + length;
            offset += length;
        }
        while (offset < input.Length);
        return written;
    }
}
