using System.IO.Compression;
using System.Text.RegularExpressions;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F627: each level word means, for every codec, the level that codec's own tool is known for (the user,
/// 2026-12-18; README.md, "Compression levels"); <see cref="CompressionLevels"/> is the one place that says
/// so, and every writer asks it.
/// </summary>
public sealed partial class CompressionLevelsTests
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");
    private const string Owner = "Archiver.Core/Services/CompressionLevels.cs";

    private static readonly CompressionThreads.Limit OneCore = new(0, 1, 1L << 30);

    // --- Happy path: README's table ---

    [Theory]
    [InlineData("Deflate", CompressionLevel.NoCompression, 0)]
    [InlineData("Deflate", CompressionLevel.Fastest, 1)]
    [InlineData("Deflate", CompressionLevel.Optimal, 6)]
    [InlineData("Deflate", CompressionLevel.SmallestSize, 9)]
    [InlineData("Bzip2", CompressionLevel.NoCompression, 1)]
    [InlineData("Bzip2", CompressionLevel.Fastest, 1)]
    [InlineData("Bzip2", CompressionLevel.Optimal, 9)]
    [InlineData("Bzip2", CompressionLevel.SmallestSize, 9)]
    [InlineData("Lzma", CompressionLevel.NoCompression, 0)]
    [InlineData("Lzma", CompressionLevel.Fastest, 1)]
    [InlineData("Lzma", CompressionLevel.Optimal, 6)]
    [InlineData("Lzma", CompressionLevel.SmallestSize, 9)]
    [InlineData("Zstandard", CompressionLevel.NoCompression, 1)]
    [InlineData("Zstandard", CompressionLevel.Fastest, 1)]
    [InlineData("Zstandard", CompressionLevel.Optimal, 3)]
    [InlineData("Zstandard", CompressionLevel.SmallestSize, 19)]
    public void EachWord_IsTheCodecToolsKnownLevel(string codec, CompressionLevel word, int expected) =>
        CompressionLevels.Level(Enum.Parse<LevelCodec>(codec), word).Should().Be(expected);

    // --- Every writer asks the owner ---

    [Theory]
    [InlineData(ArchiveContainerFormat.TarGz, "Deflate")]
    [InlineData(ArchiveContainerFormat.GZip, "Deflate")]
    [InlineData(ArchiveContainerFormat.TarBz2, "Bzip2")]
    [InlineData(ArchiveContainerFormat.BZip2, "Bzip2")]
    [InlineData(ArchiveContainerFormat.TarXz, "Lzma")]
    [InlineData(ArchiveContainerFormat.Xz, "Lzma")]
    [InlineData(ArchiveContainerFormat.TarLzma, "Lzma")]
    [InlineData(ArchiveContainerFormat.TarZst, "Zstandard")]
    [InlineData(ArchiveContainerFormat.Zstd, "Zstandard")]
    public void LibarchivesFilter_TakesTheOwnersLevel(ArchiveContainerFormat format, string codec)
    {
        foreach (CompressionLevel word in Words)
        {
            TarSandboxedService.FilterChoice? filter = TarSandboxedService.CompressionFilter(format, word, OneCore);

            filter!.Options.Should().Contain($":compression-level={CompressionLevels.Level(Enum.Parse<LevelCodec>(codec), word)}", $"{format} at {word}");
        }
    }

    [Theory]
    [InlineData(ArchiveContainerFormat.TarGz, "Gzip", "Deflate")]
    [InlineData(ArchiveContainerFormat.GZip, "Gzip", "Deflate")]
    [InlineData(ArchiveContainerFormat.TarZst, "Zstandard", "Zstandard")]
    [InlineData(ArchiveContainerFormat.Zstd, "Zstandard", "Zstandard")]
    public void DotNetsChunks_TakeTheOwnersLevel(ArchiveContainerFormat format, string chunks, string codec)
    {
        foreach (CompressionLevel word in Words)
            TarSandboxedService.ChunkChoice(format, word).Should().Be((Enum.Parse<ChunkCodec>(chunks), CompressionLevels.Level(Enum.Parse<LevelCodec>(codec), word)), $"{format} at {word}");
    }

    [Theory]
    [InlineData(SevenZipMethod.Lzma2, "Lzma")]
    [InlineData(SevenZipMethod.Lzma, "Lzma")]
    [InlineData(SevenZipMethod.Deflate, "Deflate")]
    [InlineData(SevenZipMethod.BZip2, "Bzip2")]
    public void SevenZipsMethods_TakeTheOwnersLevel(SevenZipMethod method, string codec)
    {
        foreach (CompressionLevel word in Words.Where(w => w != CompressionLevel.NoCompression))
            TarSandboxedService.SevenZipOptions(method, word).Should().EndWith($",compression-level={CompressionLevels.Level(Enum.Parse<LevelCodec>(codec), word)}", $"{method} at {word}");
    }

    [Fact]
    public void ZipsDeflate_TakesTheOwnersLevel()
    {
        foreach (CompressionLevel word in Words)
            DeflateEncoderPool.QualityOf(word).Should().Be(CompressionLevels.Level(LevelCodec.Deflate, word), $"ZIP at {word}");
    }

    // --- Misuse & Fool ---

    [Fact]
    public void AWordThatIsNotOne_IsRefused()
    {
        Action level = () => CompressionLevels.Level(LevelCodec.Lzma, (CompressionLevel)42);

        level.Should().Throw<ArgumentOutOfRangeException>();
    }

    // --- The one owner ---

    [Fact]
    public void ALevelNumber_IsSpelledOnlyByTheOwner()
    {
        // Core alone writes archives; the App's and the CLI's own scales (a list's index, -mx) map to words.
        string[] offenders = [.. SourceFiles().Where(f => f.StartsWith("Archiver.Core/", StringComparison.Ordinal) && f != Owner && Spelled().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("a level word's number is CompressionLevels' (T-F627)");
    }

    [Fact]
    public void TheLevelScan_SeesTheOwner() =>
        Spelled().IsMatch(Code(Owner)).Should().BeTrue("the scan above must not pass vacuously");

    private static readonly CompressionLevel[] Words =
        [CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize];

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    // A word mapped to a number in a switch arm, or a number written into libarchive's level option.
    [GeneratedRegex(@"CompressionLevel\.(NoCompression|Fastest|Optimal|SmallestSize)\)?[ \t]*(=>|,)[ \t]*\d|compression-level=\d")]
    private static partial Regex Spelled();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
