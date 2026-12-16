using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

// T-F603: the test before the commit for the formats that are not ZIP, through the real backends:
// .NET's tar.gz, the helper's tar.xz and 7z (tested in its sandbox), and a plain tar, which holds no
// checksum of its data, so only its structure is checked and the run warns.
[Collection("TarSandbox")]
public sealed class ArchiveTestBeforeCommitIntegrationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Source()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "src")).FullName;
        File.WriteAllLines(Path.Combine(folder, "a.txt"), Enumerable.Range(0, 40_000).Select(i => $"line {i}, {i * 7919 % 10007}"));
        byte[] noise = new byte[256 * 1024];
        new Random(603).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), noise);
        return folder;
    }

    private string Output => Directory.CreateDirectory(Path.Combine(_temp.Path, "out")).FullName;

    private ArchiveOptions Options(ArchiveContainerFormat format) => new()
    {
        SourcePaths = [Source()],
        DestinationFolder = Output,
        ArchiveName = "made",
        Format = format,
        TestArchive = true,
    };

    private static void FlipMiddleByte(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        file.Position = file.Length / 2;
        int value = file.ReadByte();
        file.Position = file.Length / 2;
        file.WriteByte((byte)(value ^ 0xFF));
    }

    private static Task<ArchiveResult> Archive(ArchiveOptions options) =>
        PakkoServices.Create(new GroupPolicyOptions()).CreationRouter.ArchiveAsync(options, null, CancellationToken.None);

    [Fact]
    public Task Whole_IsTestedAndKept_TarGz() => Whole_IsTestedAndKept(ArchiveContainerFormat.TarGz);

    [CreatedHereTheory(ArchiveContainerFormat.TarXz, ArchiveContainerFormat.SevenZip)]
    [InlineData(ArchiveContainerFormat.TarXz)]
    [InlineData(ArchiveContainerFormat.SevenZip)]
    public async Task Whole_IsTestedAndKept(ArchiveContainerFormat format)
    {
        ArchiveResult result = await Archive(Options(format));

        result.Errors.Should().BeEmpty();
        result.SkippedFiles.Should().BeEmpty();
        result.CreatedFiles.Should().ContainSingle();
        Directory.GetFiles(Output).Should().Equal(result.CreatedFiles);
    }

    [Fact]
    public Task Damaged_IsNotKept_TarGz() => Damaged_IsNotKept(ArchiveContainerFormat.TarGz);

    [CreatedHereTheory(ArchiveContainerFormat.TarXz, ArchiveContainerFormat.SevenZip)]
    [InlineData(ArchiveContainerFormat.TarXz)]
    [InlineData(ArchiveContainerFormat.SevenZip)]
    public async Task Damaged_IsNotKept(ArchiveContainerFormat format)
    {
        ArchiveResult result = await Archive(Options(format) with { AfterWrittenBeforeTest = FlipMiddleByte });

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.CannotCreateArchive);
        result.Errors[0].Message.Should().Contain("it failed its test, so it was not kept");
        Directory.GetFileSystemEntries(Output, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // A tar's data has no checksum: a flipped byte in it passes, and the run says only the
    // structure was checked (measured with `pakko t`, 2026-12-14).
    [Fact]
    public async Task Tar_IsKept_WithTheStructureOnlyWarning()
    {
        ArchiveResult result = await Archive(Options(ArchiveContainerFormat.Tar));

        result.Errors.Should().BeEmpty();
        result.CreatedFiles.Should().ContainSingle();
        result.Warnings.Should().Contain(w => w.Text != null && w.Text.Code == MessageCode.TestedStructureOnly);
    }
}

/// <summary>A theory over formats only the archive helper or tar.exe creates: skipped where Pakko itself
/// refuses one of them on this system (windows-2022's zlib-only libarchive writes no xz or LZMA 7z), the
/// answer taken from a plain creation, as the App would get it.</summary>
public sealed class CreatedHereTheoryAttribute : TheoryAttribute
{
    public CreatedHereTheoryAttribute(params ArchiveContainerFormat[] formats) =>
        Skip = formats.Select(CreatedHere.Refusal).FirstOrDefault(reason => reason is not null);
}

internal static class CreatedHere
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ArchiveContainerFormat, Lazy<string?>> Answers = new();

    public static string? Refusal(ArchiveContainerFormat format) =>
        Answers.GetOrAdd(format, f => new Lazy<string?>(() => Probe(f))).Value;

    private static string? Probe(ArchiveContainerFormat format)
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "probe.txt");
        File.WriteAllText(source, "probe");
        ArchiveResult result = PakkoServices.Create(new GroupPolicyOptions()).CreationRouter.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [source],
            DestinationFolder = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName,
            Format = format,
        }, null, CancellationToken.None).GetAwaiter().GetResult();
        return result.Errors.FirstOrDefault(e => e.Text?.Code == MessageCode.FormatNotSupportedByTar) is { } refused
            ? $"Pakko does not create {format} here: {refused.Message}"
            : null;
    }
}
