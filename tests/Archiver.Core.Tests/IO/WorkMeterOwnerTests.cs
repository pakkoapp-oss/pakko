using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F636: how often a long read reports is WorkMeter's to decide. Each loop that measured the time since its last
// report itself also checked pause and cancel itself, and each got one of them wrong (T-F632 to T-F634).
public sealed partial class WorkMeterOwnerTests
{
    private static readonly string CoreRoot = Path.Combine(FindRepoRoot(), "src", "Archiver.Core");
    private const string Owner = "IO/WorkMeter.cs";

    private static readonly (string File, int Count, string Why)[] Allowed =
    [
        ("IO/TempOwner.cs", 2, "the age of a left temporary file"),
        ("Services/ProgressSpeedSampler.cs", 1, "the speed a frontend shows, from reports it was given"),
        ("Services/Sandbox/FirstPassCopy.cs", 3, "whether the disk or the decompression sets the pace, to drop the copy on a slow disk"),
        ("Services/TarSandboxedService.cs", 1, "how long one look at tar.exe's output folder took, to wait longer before the next"),
    ];

    [Fact]
    public void EveryClockInCore_IsTheOwnersOrListed()
    {
        var found = SourceFiles()
            .Where(f => f != Owner)
            .Select(f => (File: f, Count: Clock().Count(Code(f))))
            .Where(f => f.Count > 0)
            .ToDictionary(f => f.File, f => f.Count);

        found.Should().BeEquivalentTo(Allowed.ToDictionary(a => a.File, a => a.Count),
            "a loop that reports its progress tells a WorkMeter its bytes (T-F636)");
    }

    [Fact]
    public void TheScan_SeesTheOwner() =>
        Clock().IsMatch(Code(Owner)).Should().BeTrue("the scan above must not pass vacuously");

    [GeneratedRegex(@"Stopwatch\.(GetTimestamp|StartNew)\(|new Stopwatch\(|\.TickCount(64)?\b|\.UtcNow\b|\bTimeProvider\b|\bPeriodicTimer\b")]
    private static partial Regex Clock();

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(CoreRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(CoreRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.StartsWith("bin/", StringComparison.Ordinal) && !f.StartsWith("obj/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(CoreRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
