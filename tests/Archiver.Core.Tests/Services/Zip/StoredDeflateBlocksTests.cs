using System.IO.Compression;
using Archiver.Core.Services.Zip;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F606: stored deflate blocks, the shape of a would-be Stored file in an archive sent to a stream.
public sealed class StoredDeflateBlocksTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65_534)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(200_000)]
    public void OnePiece_InflatesToItsBytes(int length)
    {
        byte[] input = Bytes(length);
        byte[] output = new byte[StoredDeflateBlocks.Bound(length)];

        int written = StoredDeflateBlocks.Write(input, output, last: true);

        written.Should().Be(StoredDeflateBlocks.Bound(length), "the bound is exact for one piece");
        Inflate(output.AsSpan(0, written).ToArray()).Should().Equal(input);
    }

    [Fact]
    public void PiecesOneAfterAnother_AreOneStream()
    {
        byte[] input = Bytes(300_001);
        using var stream = new MemoryStream();
        int[] cuts = [0, 65_535, 65_536, 200_000, 300_001];
        for (int i = 0; i + 1 < cuts.Length; i++)
        {
            ReadOnlySpan<byte> piece = input.AsSpan(cuts[i], cuts[i + 1] - cuts[i]);
            byte[] output = new byte[StoredDeflateBlocks.Bound(piece.Length)];
            stream.Write(output, 0, StoredDeflateBlocks.Write(piece, output, last: i + 2 == cuts.Length));
        }

        Inflate(stream.ToArray()).Should().Equal(input);
    }

    [Fact]
    public void OnlyTheLastPiece_EndsTheStream()
    {
        byte[] output = new byte[StoredDeflateBlocks.Bound(10)];
        StoredDeflateBlocks.Write(Bytes(10), output, last: false);

        output[0].Should().Be(0, "a piece that is not the last leaves the stream open");
    }

    [Fact]
    public void ADestinationTooSmall_IsRefused()
    {
        byte[] output = new byte[StoredDeflateBlocks.Bound(70_000) - 1];

        Action write = () => StoredDeflateBlocks.Write(Bytes(70_000), output, last: true);

        write.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheChunkBuffers_HoldAChunkAsStoredBlocks()
    {
        foreach (int chunk in new[] { 256 * 1024, 4 * 1024 * 1024 })
            DeflateEncoderPool.Deflater.ChunkOutputBound(chunk).Should().BeGreaterThanOrEqualTo(StoredDeflateBlocks.Bound(chunk));
    }

    private static byte[] Bytes(int length)
    {
        byte[] bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Inflate(byte[] deflated)
    {
        using var inflate = new DeflateStream(new MemoryStream(deflated), CompressionMode.Decompress);
        using var result = new MemoryStream();
        inflate.CopyTo(result);
        return result.ToArray();
    }
}
