using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F600: a copy that waits at the pause gate between its blocks is PausableCopy.CopyBlocksAsync;
// every other wait in src is listed with why, so a new copy loop with its own rules is a failure here.
public sealed partial class PausableCopyOwnerTests
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");
    private const string Owner = "Archiver.Core/IO/PausableCopy.cs";

    private static readonly (string File, int Count, string Why)[] Allowed =
    [
        ("Archiver.Core/Services/Sandbox/HelperWriter.cs", 1, "the helper's feed: its pipe may refuse a write, which ends the feed"),
        ("Archiver.Core/Services/Zip/ParallelSingleArchiveWriter.cs", 2, "the merge, between entries; the chunk producer, before each chunk it reads"),
        ("Archiver.Core/Services/Zip/ZipEntryWriter.cs", 1, "between deflated chunks appended, not a copy"),
    ];

    [Fact]
    public void EveryWaitAtThePauseGate_IsTheOwnersOrListed()
    {
        var found = SourceFiles()
            .Where(f => f != Owner)
            .Select(f => (File: f, Count: PauseWait().Count(Code(f))))
            .Where(f => f.Count > 0)
            .ToDictionary(f => f.File, f => f.Count);

        found.Should().BeEquivalentTo(Allowed.ToDictionary(a => a.File, a => a.Count),
            "a copy that pauses between blocks goes through PausableCopy.CopyBlocksAsync (T-F600)");
    }

    [Fact]
    public void TheScan_SeesTheOwner() =>
        PauseWait().IsMatch(Code(Owner)).Should().BeTrue("the scan above must not pass vacuously");

    [GeneratedRegex(@"(?i)\w*pause\.WaitAsync\(")]
    private static partial Regex PauseWait();

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
