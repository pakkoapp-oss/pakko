using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

/// <summary>T-F624: a bzip2 chunk the helper wrote is read back into the stream's buffer, within
/// bzip2's own bound; a helper that wrote more is refused before a byte is read.</summary>
public sealed class HelperBzip2ChunksTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private FileStream Chunk(byte[] content)
    {
        string path = Path.Combine(_temp.Path, Path.GetRandomFileName());
        File.WriteAllBytes(path, content);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    [Fact]
    public void ReadBack_GivesTheChunksBytes()
    {
        byte[] content = [.. Enumerable.Range(0, 1000).Select(i => (byte)i)];
        using FileStream file = Chunk(content);
        byte[] output = new byte[1000];

        HelperBzip2Chunks.ReadBack(file.SafeFileHandle, output).Should().Be(1000);
        output.Should().Equal(content);
    }

    [Fact]
    public void ReadBack_AnEmptyChunk_IsNoBytes()
    {
        using FileStream file = Chunk([]);

        HelperBzip2Chunks.ReadBack(file.SafeFileHandle, new byte[10]).Should().Be(0);
    }

    // A compromised helper may write any length: the bound is the stream's, never the file's.
    [Fact]
    public void ReadBack_AChunkPastTheBound_IsRefused_AndNothingIsRead()
    {
        using FileStream file = Chunk(new byte[11]);
        byte[] output = new byte[10];
        Array.Fill(output, (byte)7);

        Action read = () => HelperBzip2Chunks.ReadBack(file.SafeFileHandle, output);

        read.Should().Throw<IOException>().WithMessage("*11 bytes*bound is 10*");
        output.Should().AllBeEquivalentTo((byte)7);
    }

    private static Dictionary<string, int?> Writers(params string[] names) => names.ToDictionary(n => "w-" + n, _ => (int?)0);

    // The second review: a chunk run is `create --format raw --filter bzip2`, so the chunks apply only
    // where the helper writes raw and bzip2, besides the archive's own format.
    [Theory]
    [InlineData(ArchiveContainerFormat.TarBz2, true, "pax_restricted", "raw", "bzip2")]
    [InlineData(ArchiveContainerFormat.BZip2, true, "raw", "bzip2")]
    [InlineData(ArchiveContainerFormat.TarBz2, false, "pax_restricted", "bzip2")]
    [InlineData(ArchiveContainerFormat.TarBz2, false, "pax_restricted", "raw", "gzip")]
    [InlineData(ArchiveContainerFormat.TarGz, false, "pax_restricted", "raw", "bzip2", "gzip")]
    public void Applies_OnlyWhereTheHelperWritesRawBzip2(ArchiveContainerFormat format, bool expected, params string[] writers) =>
        HelperBzip2Chunks.Applies(Writers(writers), format).Should().Be(expected);
}
