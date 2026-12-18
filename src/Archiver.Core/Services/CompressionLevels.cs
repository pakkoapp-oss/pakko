using System.IO.Compression;

namespace Archiver.Core.Services;

/// <summary>T-F627: the codec families a level word is given a number for.</summary>
internal enum LevelCodec
{
    /// <summary>ZIP's Deflate, gzip, and 7z's Deflate method.</summary>
    Deflate,

    /// <summary>bzip2, and 7z's BZip2 method.</summary>
    Bzip2,

    /// <summary>xz, lzma, and 7z's LZMA and LZMA2 methods.</summary>
    Lzma,

    /// <summary>Zstandard.</summary>
    Zstandard,
}

/// <summary>
/// T-F627: the one owner of what each level word means. Each word is, for every codec, the level that
/// codec's own tool is known for: Normal is what <c>gzip</c>, <c>bzip2</c>, <c>xz</c> and <c>zstd</c> do
/// given no level, Fast is 1 and Best is the top (the user, 2026-12-18). Every writer (.NET, the archive
/// helper, tar.exe) asks here; README.md's "Compression levels" table is the same table for users.
/// </summary>
internal static class CompressionLevels
{
    /// <summary>
    /// The number <paramref name="codec"/> is given for <paramref name="word"/>. NoCompression is 0 where
    /// the codec has it (zlib's stored blocks, xz's and lzma's preset 0); bzip2 and Zstandard have no level
    /// below 1 (libarchive reads bzip2's 0 as 1), so there it is their cheapest.
    /// </summary>
    internal static int Level(LevelCodec codec, CompressionLevel word) => (codec, word) switch
    {
        (LevelCodec.Bzip2 or LevelCodec.Zstandard, CompressionLevel.NoCompression) => 1,
        (_, CompressionLevel.NoCompression) => 0,
        (_, CompressionLevel.Fastest) => 1,
        // bzip2's level only sets its block size, at about the same speed, and bzip2's default is its top.
        (LevelCodec.Bzip2, CompressionLevel.Optimal) => 9,
        (LevelCodec.Zstandard, CompressionLevel.Optimal) => 3,
        (_, CompressionLevel.Optimal) => 6,
        (LevelCodec.Zstandard, CompressionLevel.SmallestSize) => 19,
        (_, CompressionLevel.SmallestSize) => 9,
        _ => throw new ArgumentOutOfRangeException(nameof(word), word, null),
    };
}
