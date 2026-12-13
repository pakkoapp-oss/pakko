using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F592: whether a ZIP file entry is stored before Deflate runs is ZipStorePredictor's decision.
// Every place in src that picks a file entry's method or level is listed with why, and the ones that
// can see a file above the in-memory threshold ask the predictor: a new writer path that picks a
// method without it is a failure here, not an archive that deflates a video again.
public sealed partial class ZipStorePredictorOwnerTests
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");

    private static readonly (string File, string Call, int Count, string Why)[] Allowed =
    [
        ("Archiver.Core/Services/Zip/ParallelSingleArchiveWriter.cs", "ZipEntryWriter.SelectMethod(", 1, "the chunk path, above the threshold: asks the predictor"),
        ("Archiver.Core/Services/Zip/ParallelSingleArchiveWriter.cs", "ZipEntryCompressor.Compress(", 2, "in memory, at or under the threshold: deflated whole, T-F299 stores what did not shrink"),
        ("Archiver.Core/Services/ZipArchiveService.cs", "CreateEntry(", 2, "ZipArchive: a file asks the predictor; the other is an empty folder's placeholder"),
    ];

    private static readonly (string File, int Count)[] Asks =
    [
        ("Archiver.Core/Services/Zip/ParallelSingleArchiveWriter.cs", 2), // T-F597: the chunk file (encrypted) and the chunked deflate
        ("Archiver.Core/Services/ZipArchiveService.cs", 1),
        ("Archiver.Core/IO/ChunkedCompressionStream.cs", 2), // T-F600: a gzip chunk (tar.gz, .gz) and a Zstandard one
    ];

    [Fact]
    public void EveryPlaceThatPicksAFileEntrysMethod_IsListed()
    {
        var found = new Dictionary<(string File, string Call), int>();
        foreach (string file in SourceFiles())
        {
            string code = Code(file);
            foreach (string call in new[] { "ZipEntryWriter.SelectMethod(", "ZipEntryCompressor.Compress(", "CreateEntry(" })
            {
                int count = Regex.Count(code, @"\b" + Regex.Escape(call));
                if (count > 0)
                    found[(file, call)] = count;
            }
        }

        found.Should().BeEquivalentTo(Allowed.ToDictionary(a => (a.File, a.Call), a => a.Count),
            "a new place that picks a ZIP file entry's method is judged against ZipStorePredictor (T-F592) and listed here");
    }

    [Fact]
    public void TheListedPlacesAboveTheThreshold_AskThePredictor()
    {
        foreach ((string file, int count) in Asks)
            ShouldStoreCall().Count(Code(file)).Should().Be(count, file);
    }

    [GeneratedRegex(@"ZipStorePredictor\.ShouldStore\(")]
    private static partial Regex ShouldStoreCall();

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal)
                && !f.EndsWith("/ZipStorePredictor.cs", StringComparison.Ordinal));

    // The file without its comment lines, so a remark about a call is not one.
    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "global.json")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("global.json not found above " + AppContext.BaseDirectory);
    }
}
