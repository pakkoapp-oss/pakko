using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F579: how many chunks .NET compresses at once (the cores, -mmt, and the memory budget over a
/// worker's measured cost), and the .NET level each <see cref="CompressionLevel"/> maps to (T-F627:
/// the codec's own, <see cref="CompressionLevels"/>).
/// </summary>
public sealed class ChunkWindowAndLevelTests
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024 * MiB;

    private static CompressionThreads.Limit Machine(int cores, long budget, int maxThreads = 0) => new(maxThreads, cores, budget);

    // --- Happy path ---

    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, 9)]
    [InlineData(true, 2)]
    [InlineData(true, 9)]
    public void ForChunks_CheapLevels_TakeEveryCore(bool zstd, int level) =>
        CompressionThreads.ForChunks(zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip, level, Machine(cores: 12, budget: 2 * GiB)).Should().Be(12);

    // T-F623: beside Pakko's share and the margin, as every writer: (1024 - 256 - 128) / 128.
    [Fact]
    public void ForChunks_Zstd19_IsHeldByTheBudget() =>
        CompressionThreads.ForChunks(ChunkCodec.Zstandard, 19, Machine(cores: 12, budget: GiB)).Should().Be(5);

    [Fact]
    public void ForChunks_MaxThreads_Caps() =>
        CompressionThreads.ForChunks(ChunkCodec.Gzip, 9, Machine(cores: 12, budget: 4 * GiB, maxThreads: 3)).Should().Be(3);

    // T-F627: gzip's own levels (CompressionLevels).
    [Theory]
    [InlineData(CompressionLevel.NoCompression, 0)]
    [InlineData(CompressionLevel.Fastest, 1)]
    [InlineData(CompressionLevel.Optimal, 6)]
    [InlineData(CompressionLevel.SmallestSize, 9)]
    public void GzipLevels_AreGzipsOwn(CompressionLevel level, int expected) =>
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.TarGz, level).Should().Be((ChunkCodec.Gzip, expected));

    // T-F627: zstd has no stored level; NoCompression is its cheapest, 1 (the user, 2026-12-18).
    // T-F605: Optimal is zstd's default, 3.
    [Theory]
    [InlineData(CompressionLevel.NoCompression, 1)]
    [InlineData(CompressionLevel.Fastest, 1)]
    [InlineData(CompressionLevel.Optimal, 3)]
    [InlineData(CompressionLevel.SmallestSize, 19)]
    public void ZstdLevels_AreZstdsOwn(CompressionLevel level, int expected) =>
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.TarZst, level).Should().Be((ChunkCodec.Zstandard, expected));

    // T-F608: a bare .zst takes tar.zst's frames and levels.
    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void ABareZstd_IsTarZstsChoice(CompressionLevel level) =>
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.Zstd, level).Should().Be(TarSandboxedService.ChunkChoice(ArchiveContainerFormat.TarZst, level));

    // T-F624: bzip2's level is the codec's (T-F627), and a bare .bz2 is tar.bz2's choice.
    [Theory]
    [InlineData(CompressionLevel.Fastest, 1)]
    [InlineData(CompressionLevel.Optimal, 9)]
    [InlineData(CompressionLevel.SmallestSize, 9)]
    public void ATarBz2AndABareBz2_AreBzip2Chunks_AtTheCodecsLevel(CompressionLevel level, int expected)
    {
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.TarBz2, level).Should().Be((ChunkCodec.Bzip2, expected));
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.BZip2, level).Should().Be((ChunkCodec.Bzip2, expected));
    }

    // T-F624: a bzip2 worker is its chunk and bound in Pakko and the helper run's job beside them, so
    // the jobs' limits add up within the creation's budget with the rest.
    [Fact]
    public void ABzip2Worker_CountsItsHelpersJob()
    {
        long worker = CompressionThreads.ChunkWorkerBytes(ChunkCodec.Bzip2, 9);
        worker.Should().BeGreaterThanOrEqualTo(CompressionThreads.Bzip2HelperRunBytes + ChunkedCompressionStream.ChunkBytes(ChunkCodec.Bzip2)
            + ChunkedCompressionStream.OutputBound(ChunkCodec.Bzip2, ChunkedCompressionStream.ChunkBytes(ChunkCodec.Bzip2)));
    }

    [Fact]
    public void ABareGzip_IsGzipChunks() =>
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.GZip, CompressionLevel.Optimal).Should().Be((ChunkCodec.Gzip, 6));

    [Fact]
    public void APlainTar_HasNoCodec() =>
        TarSandboxedService.ChunkChoice(ArchiveContainerFormat.Tar, CompressionLevel.Optimal).Should().BeNull();

    // --- Security & Boundary ---

    [Fact]
    public void ForChunks_NoBudget_StillOne() =>
        CompressionThreads.ForChunks(ChunkCodec.Zstandard, 19, Machine(cores: 12, budget: 0)).Should().Be(1);

    [Fact]
    public void ForChunks_NoCores_StillOne() =>
        CompressionThreads.ForChunks(ChunkCodec.Gzip, 4, Machine(cores: 0, budget: GiB)).Should().Be(1);

    // --- Misuse & Fool ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.TarXz)]
    [InlineData(ArchiveContainerFormat.SevenZip)]
    public void FormatsDotNetDoesNotWrite_AreRefused(ArchiveContainerFormat format)
    {
        Action choose = () => TarSandboxedService.ChunkChoice(format, CompressionLevel.Optimal);

        choose.Should().Throw<ArgumentOutOfRangeException>();
    }
}
