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
    public void AWriteStream_WritesIntoItsSlice_AndNeverPastIt()
    {
        using var buffer = new NativeBuffer(6);
        buffer.Memory.Span.Clear();
        using UnmanagedMemoryStream stream = NativeBuffer.OpenWrite(buffer.Memory[1..5]);

        stream.Write([1, 2, 3, 4]);
        Action past = () => stream.WriteByte(5);

        past.Should().Throw<NotSupportedException>();
        buffer.Memory.ToArray().Should().Equal(0, 1, 2, 3, 4, 0);
    }

    [Fact]
    public void AWriteStream_OverAnArrayOrAFreedBuffer_IsRefused()
    {
        IMemoryOwner<byte> freed = new NativeBuffer(4);
        Memory<byte> memory = freed.Memory;
        freed.Dispose();

        Action overArray = () => NativeBuffer.OpenWrite(new byte[4]).Dispose();
        Action overFreed = () => NativeBuffer.OpenWrite(memory).Dispose();

        overArray.Should().Throw<ArgumentException>();
        overFreed.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void UnsafeCode_IsOnlyTheOwners()
    {
        string[] offenders = [.. Sources("Archiver.Core").Where(f => f != Owner && UnsafeCode().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("Archiver.Core allows unsafe blocks for generated marshalling only (T-F148, T-F630)");
        UnsafeCode().IsMatch(Code(Owner)).Should().BeTrue("the scan must not pass vacuously");
    }

    [Fact]
    public void NativeMemory_AndUninitializedArrays_AreOnlyTheOwners()
    {
        string[] offenders = [.. Sources("").Where(f => f != Owner && Large().IsMatch(Code(f)))];

        offenders.Should().BeEmpty("a buffer large enough to ask for is NativeBuffer's, freed by its owner (T-F630)");
        Large().IsMatch(Code(Owner)).Should().BeTrue("the scan must not pass vacuously");
    }

    private static IEnumerable<string> Sources(string folder) =>
        Directory.EnumerateFiles(Path.Combine(SrcRoot, folder), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcRoot, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    [GeneratedRegex(@"\bNativeMemory\.(Aligned)?(Alloc|Realloc)|\bGC\.Allocate(Uninitialized)?Array\b")]
    private static partial Regex Large();

    [GeneratedRegex(@"\bunsafe\s+(\{|class|partial|struct|static|int|void|byte)|\bunsafe\s*$", RegexOptions.Multiline)]
    private static partial Regex UnsafeCode();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
