using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F579 step B: tar, tar.gz and a bare .gz are written by .NET in Pakko's process, and tar.zst where
/// neither the helper nor tar.exe writes Zstandard. The names of the research's set come back exact,
/// 7-Zip and tar.exe read the archives, a file that changes while it is read fails the archive, and
/// the bytes do not depend on the thread count.
/// </summary>
[Collection("TarSandbox")]
public sealed class DotNetTarCreationTests : IDisposable
{
    private static readonly GroupPolicyOptions Policy = new();
    private static readonly TarCapabilities NoZstd = new() { SupportsGzip = true, Version = "bsdtar 3.5.2" };
    private static readonly DateTime Mtime2001 = new(2001, 9, 9, 1, 46, 40, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Text(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    // The research's names: Japanese, Greek, Hebrew, an emoji, a decomposed accent.
    private static readonly string[] Names =
    [
        Text(0x65E5, 0x672C) + ".txt",
        Text(0x0391, 0x03B2) + ".txt",
        Text(0x05E9, 0x05DC, 0x05D5, 0x05DD) + ".txt",
        Text(0x1F600) + ".txt",
        "e" + Text(0x0301) + ".txt",
    ];

    private static TarSandboxedService Service(TarCapabilities? capabilities = null) =>
        capabilities is null ? new TarSandboxedService(Policy) : new TarSandboxedService(Policy, () => Task.FromResult(capabilities));

    private static string SevenZa => Path.Combine(ArchiveHelperBuild.RepoRoot, "tests", "Archiver.Core.PerformanceTests", "Tools", "7-Zip", "x64", "7za.exe");

    private static byte[] Pattern(int length, int seed = 7)
    {
        var random = new Random(seed);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)(random.Next(40) + 'A');
        return data;
    }

    // src\<names>, an empty file, an empty folder, a 220-byte path, all at 2001's mtime.
    private string WriteTree()
    {
        string root = Path.Combine(_temp.Path, "src");
        string deep = Path.Combine(root, new string('d', 100), new string('e', 100));
        Directory.CreateDirectory(deep);
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        foreach (string name in Names)
            File.WriteAllBytes(Path.Combine(root, name), System.Text.Encoding.UTF8.GetBytes(name));
        File.WriteAllBytes(Path.Combine(root, "zero.bin"), []);
        File.WriteAllBytes(Path.Combine(deep, "long-enough.bin"), Pattern(5000));
        foreach (string entry in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Append(root))
        {
            if (File.Exists(entry))
                File.SetLastWriteTimeUtc(entry, Mtime2001);
            else
                Directory.SetLastWriteTimeUtc(entry, Mtime2001);
        }
        return root;
    }

    private async Task<string> CreateAsync(
        TarSandboxedService sut, ArchiveContainerFormat format, IReadOnlyList<string> sources, string folder = "out",
        CompressionLevel level = CompressionLevel.Optimal, int maxThreads = 0)
    {
        ArchiveResult created = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = Path.Combine(_temp.Path, folder), Format = format, ArchiveName = "a",
            CompressionLevel = level, MaxThreads = maxThreads,
        });
        created.Errors.Should().BeEmpty(string.Join("; ", created.Errors.Select(e => e.Message)));
        return created.CreatedFiles.Should().ContainSingle().Subject;
    }

    private static Stream OpenTar(string archive, ArchiveContainerFormat format)
    {
        FileStream file = File.OpenRead(archive);
        return format switch
        {
            ArchiveContainerFormat.TarGz => new GZipStream(file, CompressionMode.Decompress),
            ArchiveContainerFormat.TarZst => new ZstandardStream(file, CompressionMode.Decompress),
            _ => file,
        };
    }

    private static List<TarEntry> Entries(string archive, ArchiveContainerFormat format)
    {
        using Stream tar = OpenTar(archive, format);
        using var reader = new TarReader(tar);
        var entries = new List<TarEntry>();
        while (reader.GetNextEntry(copyData: true) is { } entry)
            entries.Add(entry);
        return entries;
    }

    private static (int ExitCode, string Output) Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in arguments)
            start.ArgumentList.Add(a);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    // --- Happy path ---

    public static TheoryData<ArchiveContainerFormat> TarFormats => [ArchiveContainerFormat.Tar, ArchiveContainerFormat.TarGz, ArchiveContainerFormat.TarZst];

    [Theory]
    [MemberData(nameof(TarFormats))]
    public async Task RoundTrip_TheResearchNames_ComeBackExact_WithTheirTimes(ArchiveContainerFormat format)
    {
        string source = WriteTree();
        string archive = await CreateAsync(Service(NoZstd), format, [source]);

        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await Service().ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });

        back.Errors.Should().BeEmpty(string.Join("; ", back.Errors.Select(e => e.Message)));
        string root = Path.Combine(extracted, "src");
        foreach (string name in Names)
        {
            File.ReadAllBytes(Path.Combine(root, name)).Should().Equal(System.Text.Encoding.UTF8.GetBytes(name));
            File.GetLastWriteTimeUtc(Path.Combine(root, name)).Should().Be(Mtime2001);
        }
        new FileInfo(Path.Combine(root, "zero.bin")).Length.Should().Be(0);
        Directory.Exists(Path.Combine(root, "empty")).Should().BeTrue();
        File.ReadAllBytes(Path.Combine(root, new string('d', 100), new string('e', 100), "long-enough.bin")).Should().Equal(Pattern(5000));
    }

    [Theory]
    [MemberData(nameof(TarFormats))]
    public async Task SevenZip_ReadsTheArchive(ArchiveContainerFormat format)
    {
        string archive = await CreateAsync(Service(NoZstd), format, [WriteTree()]);

        (int exitCode, string output) = Run(SevenZa, "t", archive);
        exitCode.Should().Be(0, output);
    }

    // tar.exe skips names outside the ANSI page (T-F464); an ASCII tree is read whole.
    [Integration]
    public async Task TarExe_ListsATarGz()
    {
        string folder = Path.Combine(_temp.Path, "ascii");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "sub", "a.txt"), "a");
        string archive = await CreateAsync(Service(), ArchiveContainerFormat.TarGz, [folder]);

        (int exitCode, string output) = Run(@"C:\Windows\System32\tar.exe", "-tf", archive);

        exitCode.Should().Be(0, output);
        output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().BeEquivalentTo(["ascii/", "ascii/sub/", "ascii/sub/a.txt"]);
    }

    [Fact]
    public async Task Entries_AreMode644And755_OwnedByNobody()
    {
        string archive = await CreateAsync(Service(), ArchiveContainerFormat.Tar, [WriteTree()]);

        List<TarEntry> entries = Entries(archive, ArchiveContainerFormat.Tar);
        entries.Should().OnlyContain(e => e.Uid == 0 && e.Gid == 0 && e.Format == TarEntryFormat.Pax);
        entries.Where(e => e.EntryType == TarEntryType.Directory).Should().OnlyContain(e => (int)e.Mode == 0b111_101_101 && e.Name.EndsWith('/'));
        entries.Where(e => e.EntryType == TarEntryType.RegularFile).Should().OnlyContain(e => (int)e.Mode == 0b110_100_100);
        ((PaxTarEntry)entries[0]).ExtendedAttributes.Keys.Should().NotContain(["atime", "ctime"], "the time of archiving is not the user's");
    }

    // The chunk size is the codec's, so one thread and twelve write the same bytes; two runs agree too.
    [Theory]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    public async Task TheBytes_AreTheSame_OnOneThreadAndOnTwelve(ArchiveContainerFormat format)
    {
        string source = WriteTree();
        File.WriteAllBytes(Path.Combine(source, "big.bin"), Pattern(40 << 20));

        string one = await CreateAsync(Service(NoZstd), format, [source], "one", maxThreads: 1);
        string twelve = await CreateAsync(Service(NoZstd), format, [source], "twelve", maxThreads: 12);

        File.ReadAllBytes(twelve).Should().Equal(File.ReadAllBytes(one));
    }

    // A tar.zst Pakko writes is read in process again: its window is within .NET's bound (2^27).
    [Fact]
    public async Task ASmallestTarZst_StaysWithinTheReadersWindow()
    {
        string source = WriteTree();
        File.WriteAllBytes(Path.Combine(source, "big.bin"), Pattern(20 << 20));
        string archive = await CreateAsync(Service(NoZstd), ArchiveContainerFormat.TarZst, [source], level: CompressionLevel.SmallestSize);

        using var zstd = new ZstandardStream(File.OpenRead(archive), new ZstandardDecompressionOptions { MaxWindowLog2 = 27 });
        Action read = () => zstd.CopyTo(Stream.Null);
        read.Should().NotThrow();
    }

    // T-F413: one file's bytes, no name, no time; 7-Zip reads it.
    [Fact]
    public async Task ABareGzip_IsTheFilesBytes_WithNoNameAndNoTime()
    {
        string file = Path.Combine(_temp.Path, "one.log");
        byte[] data = Pattern(9 << 20);
        File.WriteAllBytes(file, data);

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.GZip, [file]);

        byte[] gz = File.ReadAllBytes(archive);
        gz[3].Should().Be(0);
        gz[4..8].Should().Equal(0, 0, 0, 0);
        using (var gzip = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
        {
            using var back = new MemoryStream();
            gzip.CopyTo(back);
            back.ToArray().Should().Equal(data);
        }
        Run(SevenZa, "t", archive).ExitCode.Should().Be(0);
    }

    // T-F608: one file's bytes in Zstandard frames, as a bare .gz holds them in gzip members; no
    // name (reading a bare .zst back is T-F579's, BareGzipEngine).
    [Fact]
    public async Task ABareZstd_IsTheFilesBytes_WithNoName()
    {
        string file = Path.Combine(_temp.Path, "one.log");
        byte[] data = Pattern(9 << 20);
        File.WriteAllBytes(file, data);

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.Zstd, [file]);

        Path.GetFileName(archive).Should().Be("a.zst");
        using (var zstd = new ZstandardStream(File.OpenRead(archive), CompressionMode.Decompress))
        {
            using var back = new MemoryStream();
            zstd.CopyTo(back);
            back.ToArray().Should().Equal(data);
        }
        File.ReadAllBytes(archive).AsSpan().IndexOf("one.log"u8).Should().Be(-1);
    }

    // T-F608: across 16 MiB frames, one of them random (T-F600 writes it at the cheapest level): two
    // runs are byte-identical, and Pakko's own extraction (BareGzipEngine, T-F579) gives the file back.
    [Fact]
    public async Task ABareZstd_AcrossFrames_IsTheSameEachRun_AndPakkoExtractsIt()
    {
        string file = Path.Combine(_temp.Path, "big.log");
        byte[] data = new byte[40 << 20];
        Pattern(24 << 20).CopyTo(data, 0);
        new Random(608).NextBytes(data.AsSpan(24 << 20));
        File.WriteAllBytes(file, data);

        string first = await CreateAsync(Service(), ArchiveContainerFormat.Zstd, [file], folder: "one");
        string second = await CreateAsync(Service(), ArchiveContainerFormat.Zstd, [file], folder: "two");

        File.ReadAllBytes(first).Should().Equal(File.ReadAllBytes(second));
        new FileInfo(first).Length.Should().BeInRange((16 << 20) + (12 << 20), data.Length, "the letters shrink to about two thirds, the random frame stays its size");
        var services = PakkoServices.Create(Policy);
        string extracted = Path.Combine(_temp.Path, "back");
        ArchiveResult back = await (await services.CreateExtractionRouterAsync()).ExtractAsync(
            new ExtractOptions { ArchivePaths = [first], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });
        back.Errors.Should().BeEmpty();
        File.ReadAllBytes(Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories).Single()).Should().Equal(data);
    }

    // Boundary: an empty file is one empty frame, read back as nothing.
    [Fact]
    public async Task ABareZstd_OfAnEmptyFile_IsReadBackEmpty()
    {
        string file = Path.Combine(_temp.Path, "empty.log");
        File.WriteAllBytes(file, []);

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.Zstd, [file]);

        using var zstd = new ZstandardStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var back = new MemoryStream();
        zstd.CopyTo(back);
        back.Length.Should().Be(0);
    }

    // tar.exe stores a second name of one file as a hard link (T-F392, refused); .NET stores both as files.
    [Fact]
    public async Task TwoNamesOfOneFile_AreBothStoredAsFiles()
    {
        string folder = Path.Combine(_temp.Path, "linked");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "same");
        HardLink.Create(Path.Combine(folder, "b.txt"), Path.Combine(folder, "a.txt"));

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.Tar, [folder]);

        Entries(archive, ArchiveContainerFormat.Tar).Where(e => e.EntryType != TarEntryType.Directory)
            .Select(e => (e.Name, e.EntryType, e.Length)).Should().BeEquivalentTo(
                [("linked/a.txt", TarEntryType.RegularFile, 4L), ("linked/b.txt", TarEntryType.RegularFile, 4L)]);
    }

    // The archive goes beside its sources, in the folder it archives: it never archives itself.
    [Fact]
    public async Task TheArchive_InsideItsOwnSource_IsNotInIt()
    {
        string source = WriteTree();

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.TarGz, [source], folder: "src");

        Path.GetDirectoryName(archive).Should().Be(source);
        Entries(archive, ArchiveContainerFormat.TarGz).Select(e => e.Name).Should().NotContain(name => name.EndsWith(".tar.gz", StringComparison.Ordinal) || name.Contains(".pakko", StringComparison.Ordinal));
    }

    // --- Security & Boundary: the size in the header is the size of the data ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileThatChangesWhileItIsRead_FailsTheArchive_NothingIsLeft(bool grows)
    {
        string folder = Path.Combine(_temp.Path, "changing");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "log.bin");
        // One worker reads two 4 MiB chunks ahead at most, so the first report comes with most of the file unread.
        File.WriteAllBytes(file, Pattern(16 << 20));
        bool changed = false;
        var progress = new SyncProgress(report =>
        {
            if (changed || report.BytesTransferred == 0)
                return;
            changed = true;
            using var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            writer.SetLength(grows ? (20 << 20) : (1 << 20));
        });
        string destination = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await Service().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder], DestinationFolder = destination, Format = ArchiveContainerFormat.TarGz, ArchiveName = "a",
            ReadFilesOpenForWriting = true, MaxThreads = 1,
        }, progress);

        changed.Should().BeTrue();
        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("changed while it was being archived");
        (Directory.Exists(destination) ? Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // --- Misuse & Fool ---

    [Fact]
    public async Task APassword_IsRefused_NothingIsWritten()
    {
        string file = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(file, "a");
        string destination = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await Service().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [file], DestinationFolder = destination, Format = ArchiveContainerFormat.TarGz, ArchiveName = "a",
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = "secret" }),
        });

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.PasswordOnlyForZip);
        Directory.Exists(destination).Should().BeFalse();
    }

    [Fact]
    public async Task GroupPolicy_DisableTarExtraction_StopsDotNetToo()
    {
        string file = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(file, "a");

        ArchiveResult result = await new TarSandboxedService(new GroupPolicyOptions { DisableTarExtraction = true }).CompressAsync(new ArchiveOptions
        {
            SourcePaths = [file], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.Tar, ArchiveName = "a",
        });

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.TarCreationDisabled);
    }

    // --- Error path ---

    [Fact]
    public async Task ALockedFile_IsAnError_TheRestIsArchived()
    {
        string folder = Path.Combine(_temp.Path, "locked");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");
        ArchiveResult result;
        using (new FileStream(Path.Combine(folder, "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await Service().CompressAsync(new ArchiveOptions
            {
                SourcePaths = [folder], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.Tar, ArchiveName = "a",
            });
        }

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().EndWith("b.txt");
        string archive = result.CreatedFiles.Should().ContainSingle().Subject;
        Entries(archive, ArchiveContainerFormat.Tar).Select(e => e.Name).Should().Equal("locked/", "locked/a.txt");
    }

    // T-F411: -sse - a source that cannot be read fails the archive; one it would replace stays.
    [Fact]
    public async Task StopOnUnreadableSource_ALockedFile_LeavesTheOldArchive()
    {
        string folder = Path.Combine(_temp.Path, "locked");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");
        string destination = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destination);
        string old = Path.Combine(destination, "a.tar.gz");
        File.WriteAllText(old, "OLD");
        ArchiveResult result;
        using (new FileStream(Path.Combine(folder, "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await Service().CompressAsync(new ArchiveOptions
            {
                SourcePaths = [folder], DestinationFolder = destination, Format = ArchiveContainerFormat.TarGz, ArchiveName = "a",
                StopOnUnreadableSource = true, OnConflict = ConflictBehavior.Overwrite,
            });
        }

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        File.ReadAllText(old).Should().Be("OLD");
        Directory.GetFileSystemEntries(destination).Should().Equal(old);
    }

    [Fact]
    public async Task Cancelled_WhileChunksAreInFlight_Throws_NothingIsLeft()
    {
        string folder = Path.Combine(_temp.Path, "big");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "big.bin"), Pattern(48 << 20));
        string destination = Path.Combine(_temp.Path, "out");
        using var cancel = new CancellationTokenSource();
        var progress = new PacedProgress(report =>
        {
            if (report.BytesTransferred > (20 << 20))
                cancel.Cancel();
        }, () => cancel.IsCancellationRequested);

        Func<Task> run = () => Service().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder], DestinationFolder = destination, Format = ArchiveContainerFormat.TarGz, ArchiveName = "a",
        }, progress, cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        (Directory.Exists(destination) ? Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task Paused_WaitsBetweenChunks_ThenFinishes()
    {
        string folder = Path.Combine(_temp.Path, "big");
        Directory.CreateDirectory(folder);
        byte[] data = Pattern(24 << 20);
        File.WriteAllBytes(Path.Combine(folder, "big.bin"), data);
        var gate = new PauseGate();
        bool sawCanPause = false, paused = false;
        long bytesWhenPaused = 0;
        var progress = new SyncProgress(report =>
        {
            sawCanPause |= report.CanPause;
            if (paused || report.BytesTransferred == 0)
                return;
            paused = true;
            bytesWhenPaused = report.BytesTransferred;
            gate.Pause();
        });

        Task<ArchiveResult> create = Service().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.TarGz, ArchiveName = "a",
            // One worker reads two 4 MiB chunks ahead at most: the pause finds the file half read.
            Pause = gate, MaxThreads = 1,
        }, progress);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            while (gate.WaitingCount < 1)
                await Task.Delay(10, deadline.Token);
        }
        create.IsCompleted.Should().BeFalse();
        gate.Resume();
        ArchiveResult result = await create;

        result.Errors.Should().BeEmpty();
        sawCanPause.Should().BeTrue();
        bytesWhenPaused.Should().BeLessThan(data.Length);
        Entries(result.CreatedFiles.Single(), ArchiveContainerFormat.TarGz).Single(e => e.Name == "big/big.bin").Length.Should().Be(data.Length);
    }

    // --- Routing: who writes tar.zst ---

    // T-F625: .NET writes tar.zst wherever it writes, also where tar.exe writes Zstandard (the user,
    // 2026-12-18: .NET first, the helper after). tar.exe's ustar has no pax header for an ASCII name;
    // TarWriter always writes one.
    [Integration]
    public async Task ATarZst_WhereTarExeWritesZstdToo_IsDotNets()
    {
        string file = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(file, "a");
        TarCapabilities real = await new TarSandboxedService(Policy).DetectCapabilitiesAsync();
        if (!real.SupportsZstd)
            return;

        string archive = await CreateAsync(Service(), ArchiveContainerFormat.TarZst, [file]);

        using Stream tar = OpenTar(archive, ArchiveContainerFormat.TarZst);
        byte[] header = new byte[512];
        tar.ReadExactly(header);
        ((char)header[156]).Should().Be('x');
    }

    // Off, as a test asks, tar.zst is tar.exe's again where it writes Zstandard.
    [Integration]
    public async Task ATarZst_InProcessWritingOff_IsTarExes()
    {
        string file = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(file, "a");
        TarCapabilities real = await new TarSandboxedService(Policy).DetectCapabilitiesAsync();
        if (!real.SupportsZstd)
            return;

        string archive = await CreateAsync(new TarSandboxedService(Policy) { InProcessWriting = false }, ArchiveContainerFormat.TarZst, [file]);

        using Stream tar = OpenTar(archive, ArchiveContainerFormat.TarZst);
        byte[] header = new byte[512];
        tar.ReadExactly(header);
        ((char)header[156]).Should().NotBe('x');
    }

    // Synchronous, not System.Progress<T>: its callback posts to the pool (T-F162).
    private sealed class SyncProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }
}
