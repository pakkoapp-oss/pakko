using System.Globalization;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F576 stage C: what the archive helper reads that tar.exe read before, or nothing did - a bzip2,
/// xz or lzip stream of one file (raw, after the helper's head says no archive is inside), and ISO
/// 9660 and ar names, which have no charset of their own (UTF-8 first, then the ANSI page). The
/// samples come from this system's tar.exe; a codec it lacks skips its tests (windows-2022's is zlib only).
/// </summary>
[Collection("TarSandbox")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class HelperStageCTests : IDisposable
{
    private const string TarExe = @"C:\Windows\System32\tar.exe";
    private static readonly byte[] Data = ReadOnlyTarFormatsTests.RandomBytes(300_000, 576);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static TarSandboxedService Service() => HelperReaderTests.Service(HelperReaderTests.Helper);

    // A file named name written by tar.exe as one stream ("--format raw") through flag's codec.
    private string Stream(string flag, string name, byte[]? content = null)
    {
        string source = Path.Combine(_temp.Path, "src-" + Path.GetRandomFileName());
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "b.bin"), content ?? Data);
        string archive = Path.Combine(_temp.Path, name);
        (int exit, string err) = ReadOnlyTarFormatsTests.Run(TarExe, source, "--format", "raw", flag, "-cf", archive, "b.bin");
        exit.Should().Be(0, err);
        return archive;
    }

    private string Folder(params (string Name, byte[] Content)[] files)
    {
        string source = Path.Combine(_temp.Path, "src-" + Path.GetRandomFileName());
        Directory.CreateDirectory(source);
        foreach ((string name, byte[] content) in files)
            File.WriteAllBytes(Path.Combine(source, name), content);
        return source;
    }

    private async Task<(ArchiveResult Result, string Dest)> ExtractAsync(string archive)
    {
        string dest = Path.Combine(_temp.Path, "dest-" + Path.GetRandomFileName());
        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
        });
        return (result, dest);
    }

    private static string[] Landed(string dest) =>
        Directory.Exists(dest) ? [.. Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dest, f))] : [];

    private static async Task ShouldBeReadByAsync<T>(string archive)
    {
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, null, inProcess: null, CancellationToken.None, HelperReaderTests.SharedSetup);
        reader.Should().BeOfType<T>();
    }

    // --- Happy path: a stream of one file ---

    [SkipIfFormatUnsupported("xz")]
    public async Task Extract_ASingleXz_GivesItsFile_NamedAfterTheArchive()
    {
        string archive = Stream("-J", "notes.bin.xz");

        await ShouldBeReadByAsync<HelperReader>(archive);
        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        string landed = Landed(dest).Should().ContainSingle().Subject;
        Path.GetFileName(landed).Should().Be("notes.bin");
        File.ReadAllBytes(Path.Combine(dest, landed)).Should().Equal(Data);
    }

    [SkipIfFormatUnsupported("bz2")]
    public async Task Extract_ASingleBzip2_GivesItsFile_ATbzATar()
    {
        string archive = Stream("-j", "x.tbz");

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        string landed = Landed(dest).Should().ContainSingle().Subject;
        Path.GetFileName(landed).Should().Be("x.tar");
        File.ReadAllBytes(Path.Combine(dest, landed)).Should().Equal(Data);
    }

    [SkipIfFormatUnsupported("lzip")]
    public async Task Extract_ASingleLzip_GivesItsFile()
    {
        string archive = Stream("--lzip", "data.bin.lz");

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        string landed = Landed(dest).Should().ContainSingle().Subject;
        Path.GetFileName(landed).Should().Be("data.bin");
        File.ReadAllBytes(Path.Combine(dest, landed)).Should().Equal(Data);
    }

    [SkipIfFormatUnsupported("xz")]
    public async Task List_ASingleXz_IsOneFileWithItsLength()
    {
        string archive = Stream("-J", "notes.bin.xz");

        ArchiveListResult list = await Service().ListEntriesAsync(archive);

        list.Success.Should().BeTrue();
        list.Entries.Select(e => (e.Path, e.Size, e.IsDirectory)).Should().Equal(("notes.bin", (long)Data.Length, false));
    }

    // xz checks its contents: Test says so, with no "structure only" warning.
    [SkipIfFormatUnsupported("xz")]
    public async Task Test_ASingleXz_Passes_AsContentsChecked()
    {
        string archive = Stream("-J", "notes.bin.xz");

        ArchiveResult result = await Service().TestAsync([archive]);

        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    // --- Boundaries: what is inside decides ---

    [SkipIfFormatUnsupported("xz")]
    public async Task Extract_ATarXz_StillGivesItsEntries()
    {
        string source = Folder(("a.txt", "A"u8.ToArray()), ("b.bin", Data));
        string archive = Path.Combine(_temp.Path, "t.tar.xz");
        ReadOnlyTarFormatsTests.Run(TarExe, source, "-cJf", archive, "a.txt", "b.bin").ExitCode.Should().Be(0);

        await ShouldBeReadByAsync<HelperReader>(archive);
        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        Landed(dest).Select(Path.GetFileName).Should().BeEquivalentTo(["a.txt", "b.bin"]);
    }

    // T-F457's rule for gzip, for xz too: an image's zero system area is not an empty tar.
    [SkipIfFormatUnsupported("xz")]
    public async Task Extract_AnIsoInsideXz_GivesTheImage()
    {
        string source = Folder(("a.txt", "A"u8.ToArray()));
        string iso = Path.Combine(_temp.Path, "disc.iso");
        ReadOnlyTarFormatsTests.Run(TarExe, source, "--format=iso9660", "-cf", iso, "a.txt").ExitCode.Should().Be(0);
        string archive = Stream("-J", "disc.iso.xz", File.ReadAllBytes(iso));

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        string landed = Landed(dest).Should().ContainSingle().Subject;
        Path.GetFileName(landed).Should().Be("disc.iso");
        File.ReadAllBytes(Path.Combine(dest, landed)).Should().Equal(File.ReadAllBytes(iso));
    }

    // An archive inside that the helper has no reader for goes to tar.exe, as a zip inside gzip does.
    [SkipIfFormatUnsupported("xz")]
    public async Task Open_AZipInsideXz_GoesToTarExe()
    {
        string zip = Path.Combine(_temp.Path, "inner.zip");
        using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            z.CreateEntry("a.txt");
        string archive = Stream("-J", "inner.zip.xz", File.ReadAllBytes(zip));

        await ShouldBeReadByAsync<TarExeReader>(archive);
    }

    // --- Error path ---

    [SkipIfFormatUnsupported("xz")]
    public async Task Extract_ACutSingleXz_IsAnError_NothingLands()
    {
        byte[] whole = File.ReadAllBytes(Stream("-J", "whole.bin.xz"));
        string cut = Path.Combine(_temp.Path, "cut.bin.xz");
        File.WriteAllBytes(cut, whole[..(whole.Length * 2 / 3)]);

        (ArchiveResult result, string dest) = await ExtractAsync(cut);

        result.Errors.Should().NotBeEmpty();
        Landed(dest).Should().BeEmpty();
    }

    [SkipIfFormatUnsupported("bz2")]
    public async Task Test_AFlippedSingleBzip2_Fails()
    {
        byte[] bytes = File.ReadAllBytes(Stream("-j", "f.bin.bz2"));
        bytes[bytes.Length / 2] ^= 0x40;
        string flipped = Path.Combine(_temp.Path, "flipped.bin.bz2");
        File.WriteAllBytes(flipped, bytes);

        ArchiveResult result = await Service().TestAsync([flipped]);

        result.Errors.Should().NotBeEmpty();
    }

    // A small stream of one repeated byte past the compression-bomb ratio stops; nothing of it lands.
    // (Not zeros: a zero block is an empty tar's start, which the containers read as one.)
    [SkipIfFormatUnsupported("xz")]
    public async Task Extract_ASingleXzPastTheRatio_Stops_NothingLands()
    {
        byte[] same = new byte[64 << 20];
        Array.Fill(same, (byte)'A');
        string archive = Stream("-J", "same.bin.xz", same);
        new FileInfo(archive).Length.Should().BeLessThan((64L << 20) / ArchiveEntrySecurity.MaxCompressionRatio);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().NotBeEmpty();
        Landed(dest).Should().BeEmpty();
    }

    // A .Z or LZMA stream of one file carries no checksum: it is refused, saying so, and nothing lands.
    [Fact]
    public async Task Extract_ASingleDotZ_IsRefused_NamingWhy()
    {
        string archive = Stream("-Z", "a.bin.Z");

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        // Extract names a reader's refusal inside its own "cannot extract", as for any other.
        CoreText error = result.Errors.Should().ContainSingle().Which.Text!;
        error.Code.Should().Be(MessageCode.CannotExtractArchive);
        error.Arguments.Should().ContainSingle().Which.Should().BeOfType<CoreText>()
            .Which.Code.Should().Be(MessageCode.SingleStreamWithoutChecksum);
        Landed(dest).Should().BeEmpty();
    }

    [SkipIfFormatUnsupported("lzma")]
    public async Task Test_ASingleLzma_IsRefused_NamingWhy()
    {
        string archive = Stream("--lzma", "a.bin.lzma");

        ArchiveResult result = await Service().TestAsync([archive]);

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.SingleStreamWithoutChecksum);
    }

    // A tar inside still reads: only one file is refused.
    [Fact]
    public async Task Extract_ATarZ_StillGivesItsEntries()
    {
        string source = Folder(("a.txt", "A"u8.ToArray()));
        string archive = Path.Combine(_temp.Path, "t.tar.Z");
        ReadOnlyTarFormatsTests.Run(TarExe, source, "-cZf", archive, "a.txt").ExitCode.Should().Be(0);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        Landed(dest).Select(Path.GetFileName).Should().Equal("a.txt");
    }

    // --- Names with no charset of their own: UTF-8 first, then the ANSI page, never Latin-1 ---

    private static string AnsiName()
    {
        int acp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        return acp == 1251 ? "\u0416\u0443\u043A.txt" : "caf\u00E9.txt";
    }

    [Fact]
    public async Task List_AnIsosRockRidgeNamesInTheAnsiPage_ComeBackRight()
    {
        string name = AnsiName();
        string source = Folder((name, "x"u8.ToArray()), ("plain.txt", "y"u8.ToArray()));
        string iso = Path.Combine(_temp.Path, "names.iso");
        ReadOnlyTarFormatsTests.Run(TarExe, source, "--format=iso9660", "-cf", iso, name, "plain.txt").ExitCode.Should().Be(0);

        await ShouldBeReadByAsync<HelperReader>(iso);
        ArchiveListResult list = await Service().ListEntriesAsync(iso);

        list.Success.Should().BeTrue();
        list.Entries.Where(e => !e.IsDirectory).Select(e => e.Path).Should().BeEquivalentTo([name, "plain.txt"]);
    }

    [Fact]
    public async Task Extract_AnArsNamesInTheAnsiPage_LandRight()
    {
        string name = AnsiName();
        string source = Folder((name, "x"u8.ToArray()), ("plain.txt", "y"u8.ToArray()));
        string ar = Path.Combine(_temp.Path, "names.a");
        ReadOnlyTarFormatsTests.Run(TarExe, source, "--format=ar", "-cf", ar, name, "plain.txt").ExitCode.Should().Be(0);

        await ShouldBeReadByAsync<HelperReader>(ar);
        (ArchiveResult result, string dest) = await ExtractAsync(ar);

        result.Errors.Should().BeEmpty();
        Landed(dest).Select(Path.GetFileName).Should().BeEquivalentTo([name, "plain.txt"]);
    }

    // A UTF-8 name, which tar.exe reads in the ANSI page as mojibake, comes back exact.
    [Fact]
    public async Task List_AnArsUtf8Name_ComesBackExact()
    {
        string ar = Path.Combine(_temp.Path, "utf8.a");
        byte[] name = Encoding.UTF8.GetBytes("\u65E5\u672C.txt");
        byte[] data = "hello\n"u8.ToArray();
        static byte[] Field(string value, int width) => Encoding.ASCII.GetBytes(value.PadRight(width));
        File.WriteAllBytes(ar,
        [
            .. "!<arch>\n"u8, .. name, (byte)'/', .. Enumerable.Repeat((byte)' ', 15 - name.Length),
            .. Field("1700000000", 12), .. Field("0", 6), .. Field("0", 6), .. Field("100644", 8),
            .. Field(data.Length.ToString(CultureInfo.InvariantCulture), 10), .. "`\n"u8, .. data,
        ]);

        ArchiveListResult list = await Service().ListEntriesAsync(ar);

        list.Success.Should().BeTrue();
        list.Entries.Select(e => e.Path).Should().Equal("\u65E5\u672C.txt");
    }
}
