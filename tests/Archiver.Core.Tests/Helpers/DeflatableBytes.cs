namespace Archiver.Core.Tests.Helpers;

/// <summary>
/// T-F592: random symbols from a 16-letter alphabet. Deflate halves them but has real work to do,
/// so a large file of them takes the Deflate path that the store probe skips for plain random bytes.
/// </summary>
internal static class DeflatableBytes
{
    internal static byte[] Create(int length, int seed)
    {
        var random = new Random(seed);
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)('a' + random.Next(16));
        return bytes;
    }
}
