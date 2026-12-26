using FluentAssertions;

namespace Archiver.App.Core.Tests;

public sealed class NestedArchiveCacheTests : IDisposable
{
    public void Dispose() => NestedArchiveCache.DeleteOwn();

    [Fact]
    public void CreateScope_ReturnsNewExistingDirectoryInTemp()
    {
        string scope = NestedArchiveCache.CreateScope();

        Directory.Exists(scope).Should().BeTrue();
        Path.GetDirectoryName(scope).Should().Be(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
    }

    [Fact]
    public void CreateScope_CalledTwice_ReturnsDistinctDirectories()
    {
        string first = NestedArchiveCache.CreateScope();
        string second = NestedArchiveCache.CreateScope();

        first.Should().NotBe(second);
        Directory.Exists(first).Should().BeTrue();
        Directory.Exists(second).Should().BeTrue();
    }

    [Fact]
    public void DeleteScope_RemovesOnlyThatScope()
    {
        string first = NestedArchiveCache.CreateScope();
        string second = NestedArchiveCache.CreateScope();
        File.WriteAllText(Path.Combine(first, "inner.rar"), "content");

        NestedArchiveCache.DeleteScope(first);

        Directory.Exists(first).Should().BeFalse();
        Directory.Exists(second).Should().BeTrue();
    }

    [Fact]
    public void DeleteScope_ScopeDoesNotExist_DoesNotThrow()
    {
        Action act = () => NestedArchiveCache.DeleteScope(Path.Combine(Path.GetTempPath(), "nonexistent"));

        act.Should().NotThrow();
    }

    [Fact]
    public void DeleteOwn_RemovesTheScope()
    {
        string scope = NestedArchiveCache.CreateScope();
        File.WriteAllText(Path.Combine(scope, "inner.rar"), "content");

        NestedArchiveCache.DeleteOwn();

        Directory.Exists(scope).Should().BeFalse();
    }

    [Fact]
    public void DeleteOwn_DirectoryDoesNotExist_DoesNotThrow()
    {
        NestedArchiveCache.DeleteOwn();

        Action act = () => NestedArchiveCache.DeleteOwn();

        act.Should().NotThrow();
    }
}
