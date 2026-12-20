using System.Diagnostics;
using Archiver.Core.IO;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F634: File.Copy reads a large file to its end whatever the token says.
public sealed class FileCopyTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string At(string name) => Path.Combine(_temp.Path, name);

    [Fact]
    public void FileDotCopy_IsCalledNowhereInCore()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "windows-archiver-wrapper.sln")))
            root = root.Parent;
        string core = Path.Combine(root!.FullName, "src", "Archiver.Core");
        string[] sources = [.. Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(core, f).StartsWith("obj", StringComparison.Ordinal))];

        sources.Should().Contain(f => f.EndsWith("FileCopy.cs", StringComparison.Ordinal), "the scan must not pass vacuously");
        sources.Where(f => File.ReadLines(f).Any(line => line.Contains("File.Copy(", StringComparison.Ordinal)
                && !line.TrimStart().StartsWith("//", StringComparison.Ordinal)))
            .Should().BeEmpty("FileCopy.Copy stops on cancel inside the file");
    }

    [Fact]
    public void Copy_AFile_KeepsItsBytesAndTime()
    {
        File.WriteAllText(At("a"), "data");
        DateTime time = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(At("a"), time);

        FileCopy.Copy(At("a"), At("b"), overwrite: false, CancellationToken.None);

        File.ReadAllText(At("b")).Should().Be("data");
        File.GetLastWriteTimeUtc(At("b")).Should().Be(time);
    }

    [Fact]
    public void Copy_OverAFile_OnlyWhenAsked()
    {
        File.WriteAllText(At("a"), "new");
        File.WriteAllText(At("b"), "old");

        Action refused = () => FileCopy.Copy(At("a"), At("b"), overwrite: false, CancellationToken.None);

        refused.Should().Throw<IOException>();
        File.ReadAllText(At("b")).Should().Be("old");
        FileCopy.Copy(At("a"), At("b"), overwrite: true, CancellationToken.None);
        File.ReadAllText(At("b")).Should().Be("new");
    }

    // The copy's own file appears first, so the cancel comes inside it. A busy machine may finish the copy
    // before the cancel (a CI run did): such a try says nothing and is made again. A volume that clones
    // blocks has nothing to stop: a copy it makes at once passes.
    [Fact]
    public void Copy_CancelledInsideTheFile_StopsAndLeavesNoCopy()
    {
        using (FileStream source = File.Create(At("a")))
            source.SetLength(1024L * 1024 * 1024);
        TimeSpan fastest = TimeSpan.MaxValue;
        for (int i = 0; i < 8; i++)
        {
            using var cancel = new CancellationTokenSource();
            Exception? thrown = null;
            TimeSpan took = default;
            var copy = new Thread(() =>
            {
                var clock = Stopwatch.StartNew();
                thrown = Record.Exception(() => FileCopy.Copy(At("a"), At("b"), overwrite: false, cancel.Token));
                took = clock.Elapsed;
            });
            copy.Start();
            while (!File.Exists(At("b")) && copy.IsAlive)
                Thread.Yield();
            cancel.Cancel();
            copy.Join();

            if (thrown is not null)
            {
                thrown.Should().BeAssignableTo<OperationCanceledException>();
                File.Exists(At("b")).Should().BeFalse();
                return;
            }
            fastest = took < fastest ? took : fastest;
            File.Delete(At("b"));
        }
        fastest.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "no cancel stopped any of the copies");
    }

    [Fact]
    public void Copy_AMissingOrLockedFile_ThrowsWhatTheCallersCatch()
    {
        Action missing = () => FileCopy.Copy(At("none"), At("b"), overwrite: false, CancellationToken.None);
        missing.Should().Throw<IOException>();

        File.WriteAllText(At("a"), "data");
        using FileStream held = File.Open(At("a"), FileMode.Open, FileAccess.Read, FileShare.None);
        Action locked = () => FileCopy.Copy(At("a"), At("b"), overwrite: false, CancellationToken.None);
        locked.Should().Throw<IOException>();
    }
}
