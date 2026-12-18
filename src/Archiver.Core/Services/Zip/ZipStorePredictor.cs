using System.IO.Compression;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// T-F592: decides, before Deflate runs, that a file is not worth compressing, so a ZIP entry is
/// written Stored without spending the compression first. It deflates a few samples from inside the
/// file at the archive's own level; only when every one keeps at least 98% of its size is the file
/// stored. Samples sit inside the file, not at its ends: a container's header or directory (MSI, a
/// ZIP's central directory) compresses while its body does not, and a body that compresses can sit
/// behind a header that does not (docs/DECISIONS.md, "T-F592").
/// A large file gets more samples, one per 8 MiB up to 256: eight samples all landing in a disk
/// image's incompressible regions stored it in 0.7 % of placements; from 16 up, none did. Up to
/// one sample in 32 may compress, so a compressed stream with a few stored blocks inside (a
/// tar.gz) is still stored; under 32 samples (files under 256 MiB) none may.
/// A file no larger than <see cref="ParallelSingleArchiveWriter.InMemoryCompressByteThreshold"/> is
/// never probed: deflating it whole costs about what the samples would, and the writers' own rule
/// (T-F299) stores it when that did not shrink it. Neither is a file at Best (the user, 2026-12-18):
/// Best always compresses: a file above the threshold is then Deflate even when it does not shrink.
/// </summary>
internal static class ZipStorePredictor
{
    internal const int SampleBytes = 16 * 1024;
    private const long BytesPerSample = 8L * 1024 * 1024;
    private const int MinSamples = 8;
    private const int MaxSamples = 256;

    // A sample is incompressible when Deflate keeps at least 49/50 of it.
    private const int KeptNumerator = 49;
    private const int KeptDenominator = 50;

    internal static bool Probes(long length, CompressionLevel level) =>
        level is not (CompressionLevel.NoCompression or CompressionLevel.SmallestSize)
        && length > ParallelSingleArchiveWriter.InMemoryCompressByteThreshold;

    internal static int SampleCount(long length) => (int)Math.Clamp(length / BytesPerSample, MinSamples, MaxSamples);

    /// <summary>How many of <paramref name="count"/> samples may compress in a file still stored.</summary>
    internal static int ToleratedCompressible(int count) => count / 32;

    /// <summary>The start of sample <paramref name="index"/> of <paramref name="count"/>: centred at
    /// (index + 1/2) / count of the file, kept inside it.</summary>
    internal static long SampleOffset(long length, int count, int index)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, (long)SampleBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);
        UInt128 centre = (UInt128)(ulong)length * (ulong)(2 * index + 1) / (ulong)(2 * count);
        long start = (long)centre - SampleBytes / 2;
        return Math.Clamp(start, 0, length - SampleBytes);
    }

    /// <summary>
    /// True when the file behind <paramref name="source"/> should be stored. Reads by offset, so the
    /// handle's own position does not move; a read error propagates to the writer's per-file handling.
    /// A file shorter than its <paramref name="length"/> by now is compressed as usual.
    /// </summary>
    internal static bool ShouldStore(SafeFileHandle source, long length, CompressionLevel level) =>
        Probes(length, level) && SamplesKeepTheirSize(length, DeflateEncoderPool.QualityOf(level), (offset, sample) =>
        {
            int filled = 0;
            while (filled < sample.Length)
            {
                int read = RandomAccess.Read(source, sample[filled..], offset + filled);
                if (read == 0)
                    return false;
                filled += read;
            }
            return true;
        });

    /// <summary>
    /// T-F600: the same decision over bytes in memory, a gzip chunk of a tar.gz or .gz, at zlib's
    /// <paramref name="quality"/> (0-9); it depends on nothing but those bytes and that quality.
    /// </summary>
    internal static bool ShouldStore(ReadOnlyMemory<byte> data, int quality) =>
        quality > 0 && data.Length > ParallelSingleArchiveWriter.InMemoryCompressByteThreshold
        && SamplesKeepTheirSize(data.Length, quality, (offset, sample) =>
        {
            data.Span.Slice((int)offset, sample.Length).CopyTo(sample);
            return true;
        });

    // Fills a sample from offset; false when the source ended before it.
    private delegate bool FillSample(long offset, Span<byte> sample);

    private static bool SamplesKeepTheirSize(long length, int quality, FillSample fill)
    {
        int count = SampleCount(length);
        int tolerated = ToleratedCompressible(count);
        int compressible = 0;
        byte[] sample = new byte[SampleBytes];
        using var deflater = new DeflateEncoderPool.Deflater(quality);
        for (int i = 0; i < count; i++)
        {
            if (!fill(SampleOffset(length, count, i), sample))
                return false;

            int packed = deflater.Compress(sample).Length;
            if ((long)packed * KeptDenominator < (long)SampleBytes * KeptNumerator && ++compressible > tolerated)
                return false;
        }
        return true;
    }
}
