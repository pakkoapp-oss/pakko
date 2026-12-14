using System.Security.Cryptography;
using Archiver.Core.Services.Zip.Decryption;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F599: the keystream is XORed in vectors, a batch at a time; the bytes must stay those of
// WinZip AE's AES-CTR (a little-endian counter from 1 through AES-ECB), however the input is split.
public sealed class AesCtrKeystreamTests
{
    private static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)(i * 7))];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(33)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(300_001)]
    public void Apply_InOneCall_IsTheReferenceCtr(int length)
    {
        byte[] input = RandomBytes(length, seed: length);
        byte[] output = new byte[length];

        using (var keystream = new AesCtrKeystream(Key))
            keystream.Apply(input, output);

        output.Should().Equal(Reference(input));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(31)]
    [InlineData(4096)]
    [InlineData(70_000)]
    public void Apply_InPieces_AndInPlace_IsTheReferenceCtr(int piece)
    {
        byte[] data = RandomBytes(200_003, seed: piece);
        byte[] expected = Reference(data);

        using (var keystream = new AesCtrKeystream(Key, data.Length))
        {
            for (int offset = 0; offset < data.Length; offset += piece)
            {
                Span<byte> part = data.AsSpan(offset, Math.Min(piece, data.Length - offset));
                keystream.Apply(part, part);
            }
        }

        data.Should().Equal(expected);
    }

    private static byte[] Reference(byte[] input)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        byte[] counter = new byte[16];
        byte[] block = new byte[16];
        byte[] output = new byte[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            if (i % 16 == 0)
            {
                for (int c = 0; c < 16 && ++counter[c] == 0; c++) { /* carry */ }
                aes.EncryptEcb(counter, block, PaddingMode.None);
            }
            output[i] = (byte)(input[i] ^ block[i % 16]);
        }
        return output;
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
