using System.Text.RegularExpressions;
using Archiver.Core.Models;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

// T-F642: Progress<T> hands each report to the thread pool where there is no synchronization context, as in Shell and
// pakko, and under load the pool runs them out of order: the bar went back.
public sealed partial class InOrderProgressTests
{
    [Fact]
    public void Reports_AreTakenInOrder_BeforeReportReturns()
    {
        var seen = new List<int>();
        var progress = new InOrderProgress(r => seen.Add(r.Percent));

        for (int percent = 0; percent <= 100; percent++)
        {
            progress.Report(new ProgressReport { Percent = percent });
            seen.Should().HaveCount(percent + 1);
        }

        seen.Should().BeInAscendingOrder();
    }

    [Theory]
    [InlineData("Archiver.Shell")]
    [InlineData("Archiver.CLI")]
    [InlineData("Archiver.Core")]
    public void NoReportOutsideTheUiThread_GoesThroughThePool(string project)
    {
        string root = Path.Combine(FindRepoRoot(), "src", project);
        string[] files = [.. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).StartsWith("obj", StringComparison.OrdinalIgnoreCase))];

        files.Should().NotBeEmpty();
        files.Where(f => PoolProgress().IsMatch(File.ReadAllText(f))).Should().BeEmpty();
    }

    [GeneratedRegex(@"new Progress<")]
    private static partial Regex PoolProgress();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
