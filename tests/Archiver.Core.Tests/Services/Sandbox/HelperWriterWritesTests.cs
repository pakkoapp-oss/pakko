using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F576 batch 4b: the helper writes what its probe's writer lines say, on any libarchive the gate
// reads with, so Windows 10's zlib-only 3.5.2 writes tar, tar.gz and gzip through the helper. A 7z needs
// liblzma whatever its method (the xz writer: Pakko reads a 7z only with LZMA, TarVersionParser, and a
// 7z it could not open again is not made, T-F342), and its method's codec: BZip2 the bzip2 writer,
// Deflate zlib (the gzip writer).
public sealed class HelperWriterWritesTests
{
    // PakkoW10's probe, 2026-12-05.
    private static readonly Dictionary<string, int?> Windows10 = new()
    {
        ["w-pax_restricted"] = 0, ["w-7zip"] = 0, ["w-raw"] = 0, ["w-gzip"] = 0,
        ["w-bzip2"] = -20, ["w-xz"] = -30, ["w-lzma"] = -30, ["w-zstd"] = -20,
    };

    private static readonly Dictionary<string, int?> Windows11 = new()
    {
        ["w-pax_restricted"] = 0, ["w-7zip"] = 0, ["w-raw"] = 0, ["w-gzip"] = 0,
        ["w-bzip2"] = 0, ["w-xz"] = 0, ["w-lzma"] = 0, ["w-zstd"] = 0,
    };

    // --- Happy path ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Tar, true)]
    [InlineData(ArchiveContainerFormat.TarGz, true)]
    [InlineData(ArchiveContainerFormat.GZip, true)]
    [InlineData(ArchiveContainerFormat.TarBz2, false)]
    [InlineData(ArchiveContainerFormat.TarXz, false)]
    [InlineData(ArchiveContainerFormat.TarZst, false)]
    [InlineData(ArchiveContainerFormat.TarLzma, false)]
    [InlineData(ArchiveContainerFormat.BZip2, false)]
    [InlineData(ArchiveContainerFormat.Xz, false)]
    public void OnWindows10_TheFormatsItsCodecsWrite(ArchiveContainerFormat format, bool writes) =>
        HelperWriter.Writes(Windows10, format, SevenZipMethod.Lzma2, CompressionLevel.Optimal).Should().Be(writes);

    [Theory]
    [InlineData(SevenZipMethod.Deflate, CompressionLevel.Optimal)]
    [InlineData(SevenZipMethod.Copy, CompressionLevel.Optimal)]
    [InlineData(SevenZipMethod.Lzma2, CompressionLevel.NoCompression)]
    [InlineData(SevenZipMethod.Lzma2, CompressionLevel.Optimal)]
    [InlineData(SevenZipMethod.Lzma, CompressionLevel.SmallestSize)]
    [InlineData(SevenZipMethod.BZip2, CompressionLevel.Fastest)]
    public void OnWindows10_No7z_ItCouldNotReadBack(SevenZipMethod method, CompressionLevel level) =>
        HelperWriter.Writes(Windows10, ArchiveContainerFormat.SevenZip, method, level).Should().BeFalse();

    [Theory]
    [InlineData(SevenZipMethod.Copy, true)]
    [InlineData(SevenZipMethod.Lzma2, true)]
    [InlineData(SevenZipMethod.Deflate, false)]
    [InlineData(SevenZipMethod.BZip2, false)]
    public void WithLiblzmaButNotZlibOrBzip2_A7z_ByItsMethodsCodec(SevenZipMethod method, bool writes)
    {
        var lzmaOnly = new Dictionary<string, int?>(Windows11) { ["w-gzip"] = -30, ["w-bzip2"] = -20 };

        HelperWriter.Writes(lzmaOnly, ArchiveContainerFormat.SevenZip, method, CompressionLevel.Optimal).Should().Be(writes);
    }

    [Fact]
    public void OnWindows11_EveryFormatAndMethod()
    {
        foreach (ArchiveContainerFormat format in Enum.GetValues<ArchiveContainerFormat>().Where(f => f != ArchiveContainerFormat.Zip))
            foreach (SevenZipMethod method in Enum.GetValues<SevenZipMethod>())
                HelperWriter.Writes(Windows11, format, method, CompressionLevel.Optimal).Should().BeTrue($"{format} {method}");
    }

    // --- Security & Boundary ---

    [Fact]
    public void Zip_IsNeverTheHelpers() =>
        HelperWriter.Writes(Windows11, ArchiveContainerFormat.Zip, SevenZipMethod.Lzma2, CompressionLevel.Optimal).Should().BeFalse();

    [Fact]
    public void A7z_WithoutThe7zWriter_IsNot_EvenAsCopy()
    {
        var no7z = new Dictionary<string, int?>(Windows11) { ["w-7zip"] = -30 };

        HelperWriter.Writes(no7z, ArchiveContainerFormat.SevenZip, SevenZipMethod.Copy, CompressionLevel.Optimal).Should().BeFalse();
    }

    // --- Misuse & Fool ---

    [Fact]
    public void AProbeWithoutWriterLines_WritesNothing()
    {
        var readerOnly = new Dictionary<string, int?> { ["tar"] = 0, ["gzip"] = 0, ["7zip"] = 0 };

        foreach (ArchiveContainerFormat format in Enum.GetValues<ArchiveContainerFormat>())
            HelperWriter.Writes(readerOnly, format, SevenZipMethod.Copy, CompressionLevel.Optimal).Should().BeFalse($"{format}");
    }

    // --- Error path ---

    [Fact]
    public void AWriterLineWithoutAResult_IsNotAWriter()
    {
        var unanswered = new Dictionary<string, int?>(Windows11) { ["w-gzip"] = null };

        HelperWriter.Writes(unanswered, ArchiveContainerFormat.TarGz, SevenZipMethod.Lzma2, CompressionLevel.Optimal).Should().BeFalse();
        HelperWriter.Writes(unanswered, ArchiveContainerFormat.SevenZip, SevenZipMethod.Deflate, CompressionLevel.Optimal).Should().BeFalse();
        HelperWriter.Writes(new Dictionary<string, int?>(Windows11) { ["w-xz"] = null }, ArchiveContainerFormat.SevenZip, SevenZipMethod.Copy,
            CompressionLevel.Optimal).Should().BeFalse();
    }
}
