using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F579: gzip and Zstandard are written in process only by ChunkedCompressionStream, whose chunk size
// keeps the bytes the same on any thread count; a source is read at the length fixed at its open only
// by FixedLengthSource, apart from the two copies that predate it (listed, docs/ARCHITECTURE.md).
public sealed partial class ChunkedCompressionOwnerTests
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");
    private const string CodecOwner = "Archiver.Core/IO/ChunkedCompressionStream.cs";
    private const string LengthOwner = "Archiver.Core/IO/FixedLengthSource.cs";

    private static readonly string[] LengthBypasses =
    [
        "Archiver.Core/Services/Sandbox/HelperWriter.cs", // the helper's frames carry the size before the data
        "Archiver.Core/Services/Zip/ZipEntryWriter.cs", // a ZIP entry's local header and its descriptor
    ];

    [Fact]
    public void GzipAndZstdCompression_AreOnlyTheOwners()
    {
        string[] offenders = [.. SourceFiles().Where(f => f != CodecOwner && Compressing().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("gzip and Zstandard are written through ChunkedCompressionStream (T-F579)");
    }

    [Fact]
    public void TheCodecScan_SeesTheOwner() =>
        Compressing().IsMatch(Code(CodecOwner)).Should().BeTrue("the scan above must not pass vacuously");

    [Fact]
    public void ASourceReadAtItsLength_IsOnlyTheOwnersOrAListedCopy()
    {
        string[] offenders = [.. SourceFiles().Where(f => f != LengthOwner && !LengthBypasses.Contains(f) && Changed().IsMatch(Code(f)))];
        string[] stale = [.. LengthBypasses.Where(f => !Changed().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("a file read at the length fixed at its open is FixedLengthSource's (T-F579)");
        stale.Should().BeEmpty("a listed copy that is gone leaves room for a new one");
    }

    [Fact]
    public void TheLengthScan_SeesTheOwner() =>
        Changed().IsMatch(Code(LengthOwner)).Should().BeTrue("the scan above must not pass vacuously");

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    [GeneratedRegex(@"\bZLibCompressionOptions\b|\bZstandardCompressionOptions\b|\bZstandardEncoder\b|CompressionMode\.Compress\b|new GZipStream\([^)]*CompressionLevel")]
    private static partial Regex Compressing();

    [GeneratedRegex(@"' changed while it was being archived")]
    private static partial Regex Changed();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
