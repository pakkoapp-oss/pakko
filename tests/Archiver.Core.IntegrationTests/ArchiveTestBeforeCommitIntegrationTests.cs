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

    [Theory]
    [InlineData(ArchiveContainerFormat.TarGz)]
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

    [Theory]
    [InlineData(ArchiveContainerFormat.TarGz)]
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
