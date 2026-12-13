using System.Diagnostics;
using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

/// <summary>
/// T-F596: in a folder with the NTFS "Compressed" attribute, Windows compresses every byte written
/// there again (17 s of kernel time for one 208 MB archive, saving 0.04 % on finished ZIPs). An
/// archive and the work files it is made from are written without it; what an extraction puts into
/// such a folder keeps the folder's choice.
/// </summary>
public sealed class NtfsCompressionTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _compressed;

    public NtfsCompressionTests()
    {
        _compressed = Path.Combine(_temp.Path, "compressed");
        Directory.CreateDirectory(_compressed);
        Compress(_compressed);
    }

    public void Dispose() => _temp.Dispose();

    private static void Compress(string folder)
    {
        using Process compact = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "compact.exe"), ["/c", folder])
        { RedirectStandardOutput = true, UseShellExecute = false })!;
        compact.StandardOutput.ReadToEnd();
        compact.WaitForExit();
        compact.ExitCode.Should().Be(0);
        IsCompressed(folder).Should().BeTrue("the test needs an NTFS-compressed folder");
    }

    private static bool IsCompressed(string path) => File.GetAttributes(path).HasFlag(FileAttributes.Compressed);

    private string SourceFile(string name, int size)
    {
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(source);
        string path = Path.Combine(source, name);
        File.WriteAllText(path, string.Concat(Enumerable.Repeat("compressible text ", size / 18 + 1))[..size]);
        return path;
    }

    [Fact]
    public void ArchiveWorkRoot_InACompressedFolder_ItsFilesAndFoldersAreNotCompressed()
    {
        using WorkRoot work = ArchiveTempFile.WorkRootFor(Path.Combine(_compressed, "a.zip"));
        string archive = ArchiveTempFile.NewPath(work);
        File.WriteAllText(archive, "archive bytes");
        string folder = work.Folder("7z");
        string inFolder = Path.Combine(folder, "chunk.tmp");
        File.WriteAllText(inFolder, "chunk bytes");

        IsCompressed(archive).Should().BeFalse();
        IsCompressed(folder).Should().BeFalse();
        IsCompressed(inFolder).Should().BeFalse();
    }

    [Fact]
    public void ExtractionWorkRoot_InACompressedFolder_KeepsTheFoldersCompression()
    {
        using var work = WorkRoot.Near(_compressed);
        string staging = work.Folder("x");
        string staged = Path.Combine(staging, "a.txt");
        File.WriteAllText(staged, "extracted bytes");

        IsCompressed(staged).Should().BeTrue();
    }

    [Fact]
    public void ArchiveWorkRoot_InAPlainFolder_ChangesNothing()
    {
        using WorkRoot work = ArchiveTempFile.WorkRootFor(Path.Combine(_temp.Path, "a.zip"));
        string archive = ArchiveTempFile.NewPath(work);
        File.WriteAllText(archive, "archive bytes");

        IsCompressed(archive).Should().BeFalse();
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal, 1000)]          // ZipArchive's path
    [InlineData(CompressionLevel.Fastest, 3 * 1024 * 1024)] // the parallel writer, through a chunk file
    public async Task Zip_IntoACompressedFolder_TheArchiveIsNotCompressed(CompressionLevel level, int size)
    {
        var sut = new ZipArchiveService(new GroupPolicyOptions());

        ArchiveResult result = await sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [SourceFile("a.txt", size)], DestinationFolder = _compressed, ArchiveName = "out",
            CompressionLevel = level,
        });

        result.Errors.Should().BeEmpty();
        IsCompressed(result.CreatedFiles.Single()).Should().BeFalse();
        Directory.GetFileSystemEntries(_compressed).Should().ContainSingle("the work root is gone");
    }

    [Fact]
    public async Task TarGz_IntoACompressedFolder_TheArchiveIsNotCompressed()
    {
        var sut = new TarSandboxedService(
            new GroupPolicyOptions(),
            () => Task.FromResult(TarVersionParser.Parse("bsdtar 3.8.8 - libarchive 3.8.8 zlib/1.2.13 liblzma/5.8.1 bz2lib/1.0.8 libzstd/1.5.7")),
            sevenZipWriterProbe: () => Task.FromResult<bool?>(true));

        ArchiveResult result = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [SourceFile("a.txt", 1000)], DestinationFolder = _compressed, ArchiveName = "out",
            Format = ArchiveContainerFormat.TarGz,
        });

        result.Errors.Should().BeEmpty();
        IsCompressed(result.CreatedFiles.Single()).Should().BeFalse();
    }

    [Fact]
    public async Task Extract_IntoACompressedFolder_TheFilesKeepTheFoldersCompression()
    {
        string archive = Path.Combine(_temp.Path, "in.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using StreamWriter writer = new(zip.CreateEntry("a.txt").Open());
            writer.Write("extracted text");
        }
        var sut = new ZipArchiveService(new GroupPolicyOptions());

        ArchiveResult result = await sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = _compressed, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().BeEmpty();
        string extracted = Directory.GetFiles(_compressed, "a.txt", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        IsCompressed(extracted).Should().BeTrue();
    }
}
