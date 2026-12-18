using System.IO.Compression;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

/// <summary>T-F592: the probe that stores a file Deflate would not shrink, before Deflate runs.</summary>
public sealed class ZipStorePredictorTests : IDisposable
{
    private const int Size = 3 * 1024 * 1024;
    private static readonly long Threshold = ParallelSingleArchiveWriter.InMemoryCompressByteThreshold;

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    public static TheoryData<CompressionLevel> Levels =>
        [CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize];

    // The user (2026-12-18): Best always compresses, so the probe runs at Fast and Normal only.
    public static TheoryData<CompressionLevel> ProbedLevels =>
        [CompressionLevel.Fastest, CompressionLevel.Optimal];

    internal static byte[] Random(int length, int seed = 592)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    internal static byte[] Text(int length)
    {
        byte[] line = "The quick brown fox jumps over the lazy dog. 0123456789\n"u8.ToArray();
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = line[i % line.Length];
        return bytes;
    }

    private bool ShouldStore(byte[] content, CompressionLevel level, long? claimedLength = null)
    {
        string path = Path.Combine(_temp.Path, Path.GetRandomFileName());
        File.WriteAllBytes(path, content);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
        return ZipStorePredictor.ShouldStore(fs.SafeFileHandle, claimedLength ?? content.Length, level);
    }

    // T-F600: bytes in memory (a gzip chunk of a tar.gz) are judged by the same rule as a file.
    [Theory]
    [MemberData(nameof(ProbedLevels))]
    public void BytesInMemory_GetTheFilesDecision(CompressionLevel level)
    {
        int quality = DeflateEncoderPool.QualityOf(level);
        byte[] mixed = [.. Random(Size / 2), .. Text(Size / 2)];
        foreach (byte[] content in new[] { Random(Size), Text(Size), mixed })
            ZipStorePredictor.ShouldStore(content, quality).Should().Be(ShouldStore(content, level));
    }

    [Fact]
    public void BytesInMemory_AtTheThresholdOrAtLevelZero_AreNotProbed()
    {
        ZipStorePredictor.ShouldStore(Random((int)Threshold), 6).Should().BeFalse();
        ZipStorePredictor.ShouldStore(Random(Size), 0).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(ProbedLevels))]
    public void RandomData_IsStored(CompressionLevel level) =>
        ShouldStore(Random(Size), level).Should().BeTrue();

    [Theory]
    [MemberData(nameof(Levels))]
    public void Text_IsCompressed(CompressionLevel level) =>
        ShouldStore(Text(Size), level).Should().BeFalse();

    // Firmware images and dictionaries in the research corpus: an incompressible head before a body
    // that halves. A probe of the head alone stored them.
    [Theory]
    [MemberData(nameof(Levels))]
    public void IncompressibleHeadBeforeACompressibleBody_IsCompressed(CompressionLevel level)
    {
        byte[] content = Text(Size);
        Random(512 * 1024).CopyTo(content, 0);

        ShouldStore(content, level).Should().BeFalse();
    }

    // MSI and nupkg in the research corpus: a compressible header and directory around a body that is
    // already compressed. A probe of the ends compressed them.
    [Theory]
    [MemberData(nameof(ProbedLevels))]
    public void CompressibleEndsAroundAnIncompressibleBody_AreStored(CompressionLevel level)
    {
        byte[] content = Random(Size);
        Text(64 * 1024).CopyTo(content, 0);
        Text(64 * 1024).CopyTo(content, Size - 64 * 1024);

        ShouldStore(content, level).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public void OneCompressibleSample_IsEnoughToCompress(CompressionLevel level)
    {
        byte[] content = Random(Size);
        int count = ZipStorePredictor.SampleCount(Size);
        long last = ZipStorePredictor.SampleOffset(Size, count, count - 1);
        Text(ZipStorePredictor.SampleBytes).CopyTo(content, (int)last);

        ShouldStore(content, level).Should().BeFalse();
    }

    [Theory]
    [InlineData(1024 * 1024 + 1, 8, 0)]
    [InlineData(64L * 1024 * 1024, 8, 0)]
    [InlineData(128L * 1024 * 1024, 16, 0)]
    [InlineData(256L * 1024 * 1024 - 1, 31, 0)]
    [InlineData(256L * 1024 * 1024, 32, 1)]
    [InlineData(1024L * 1024 * 1024, 128, 4)]
    [InlineData(2048L * 1024 * 1024, 256, 8)]
    [InlineData(long.MaxValue, 256, 8)]
    public void ALargerFile_GetsMoreSamples_AndToleratesOneInThirtyTwo(long length, int samples, int tolerated)
    {
        ZipStorePredictor.SampleCount(length).Should().Be(samples);
        ZipStorePredictor.ToleratedCompressible(samples).Should().Be(tolerated);
    }

    // 256 MiB: 32 samples, one may compress. Random everywhere but a sample or two of text.
    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void AtThirtyTwoSamples_OneCompressibleIsTolerated_TwoAreNot(int textSamples, bool stored)
    {
        const int length = 256 * 1024 * 1024;
        byte[] content = Random(length);
        int count = ZipStorePredictor.SampleCount(length);
        for (int i = 0; i < textSamples; i++)
            Text(ZipStorePredictor.SampleBytes).CopyTo(content, (int)ZipStorePredictor.SampleOffset(length, count, i * 7));

        ShouldStore(content, CompressionLevel.Fastest).Should().Be(stored);
    }

    [Fact]
    public void AFileAtTheInMemoryThreshold_IsNotProbed_OneByteMoreIs()
    {
        ShouldStore(Random((int)Threshold), CompressionLevel.Fastest).Should().BeFalse();
        ShouldStore(Random((int)Threshold - 1), CompressionLevel.Fastest).Should().BeFalse();
        ShouldStore(Random((int)Threshold + 1), CompressionLevel.Fastest).Should().BeTrue();
    }

    [Fact]
    public void NoCompression_IsNeverProbed() =>
        ZipStorePredictor.Probes(Size, CompressionLevel.NoCompression).Should().BeFalse();

    // The user (2026-12-18): at Best every file is compressed, so Best may still find what the samples
    // miss.
    [Fact]
    public void SmallestSize_IsNeverProbed_RandomDataIsCompressed()
    {
        ZipStorePredictor.Probes(Size, CompressionLevel.SmallestSize).Should().BeFalse();
        ShouldStore(Random(Size), CompressionLevel.SmallestSize).Should().BeFalse();
    }

    [Fact]
    public void AFileShorterThanItsLengthByNow_IsCompressedAsUsual() =>
        ShouldStore(Random(Size), CompressionLevel.Fastest, claimedLength: Size * 2L).Should().BeFalse();

    [Theory]
    [InlineData(1024 * 1024 + 1)]
    [InlineData(3 * 1024 * 1024)]
    [InlineData(5L * 1024 * 1024 * 1024)]
    [InlineData(long.MaxValue)]
    public void EverySample_LiesInsideTheFile_InOrder(long length)
    {
        int count = ZipStorePredictor.SampleCount(length);
        long previous = -1L;
        for (int i = 0; i < count; i++)
        {
            long offset = ZipStorePredictor.SampleOffset(length, count, i);
            offset.Should().BeGreaterThanOrEqualTo(0);
            (offset + ZipStorePredictor.SampleBytes).Should().BeLessThanOrEqualTo(length);
            offset.Should().BeGreaterThanOrEqualTo(previous);
            previous = offset;
        }
    }
}
