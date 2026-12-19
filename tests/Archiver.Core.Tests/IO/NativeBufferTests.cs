using System.Buffers;
using System.Text.RegularExpressions;
using Archiver.Core.IO;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F630: a large buffer is freed by its owner, not by some later garbage collection.
public sealed partial class NativeBufferTests
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");
    private const string Owner = "Archiver.Core/IO/NativeBuffer.cs";

    [Fact]
    public void WhatIsWritten_IsReadBack_OverItsWholeLength()
    {
        using var buffer = new NativeBuffer(5);

        buffer.Memory.Span.Fill(7);

        buffer.Memory.ToArray().Should().Equal(7, 7, 7, 7, 7);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ALengthThatIsNotPositive_IsRefused(int length)
    {
        Action make = () => _ = new NativeBuffer(length);

        make.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void AfterDispose_EveryUseThrows_AndASecondDisposeDoesNothing()
    {
        IMemoryOwner<byte> buffer = new NativeBuffer(8);
        Memory<byte> memory = buffer.Memory;
        Memory<byte> slice = memory[2..4];

        buffer.Dispose();
        buffer.Dispose();

        Action[] uses = [() => _ = memory.Span.Length, () => _ = slice.Span.Length, () => memory.Pin().Dispose()];
        foreach (Action use in uses)
            use.Should().Throw<ObjectDisposedException>();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    public void APinOutsideTheBuffer_IsRefused(int index)
    {
        using var buffer = new NativeBuffer(8);

        Action pin = () => buffer.Pin(index).Dispose();

        pin.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void NativeMemory_AndUninitializedArrays_AreOnlyTheOwners()
    {
        string[] offenders = [.. Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal))
            .Where(f => f != Owner && Large().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("a buffer large enough to ask for is NativeBuffer's, freed by its owner (T-F630)");
        Large().IsMatch(Code(Owner)).Should().BeTrue("the scan must not pass vacuously");
    }

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    [GeneratedRegex(@"\bNativeMemory\.(Aligned)?(Alloc|Realloc)|\bGC\.Allocate(Uninitialized)?Array\b")]
    private static partial Regex Large();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
