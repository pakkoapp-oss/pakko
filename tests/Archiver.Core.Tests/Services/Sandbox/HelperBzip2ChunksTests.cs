using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

/// <summary>T-F624 review: a chunk run is <c>create --format raw --filter bzip2</c>, so the chunks apply only
/// where the helper writes raw and bzip2, besides the archive's own format.</summary>
public sealed class HelperBzip2ChunksTests
{
    private static Dictionary<string, int?> Writers(params string[] names) => names.ToDictionary(n => "w-" + n, _ => (int?)0);

    [Theory]
    [InlineData(ArchiveContainerFormat.TarBz2, true, "pax_restricted", "raw", "bzip2")]
    [InlineData(ArchiveContainerFormat.BZip2, true, "raw", "bzip2")]
    [InlineData(ArchiveContainerFormat.TarBz2, false, "pax_restricted", "bzip2")]
    [InlineData(ArchiveContainerFormat.TarBz2, false, "pax_restricted", "raw", "gzip")]
    [InlineData(ArchiveContainerFormat.TarGz, false, "pax_restricted", "raw", "bzip2", "gzip")]
    public void Applies_OnlyWhereTheHelperWritesRawBzip2(ArchiveContainerFormat format, bool expected, params string[] writers) =>
        HelperBzip2Chunks.Applies(Writers(writers), format).Should().Be(expected);
}
