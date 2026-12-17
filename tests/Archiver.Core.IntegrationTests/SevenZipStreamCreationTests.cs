using System.Buffers.Binary;
using System.Diagnostics;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F616: a 7z in LZMA2 on several threads, its LZMA2 from the helper's raw xz and its container
/// Pakko's. Which writer made an archive shows in its header's first byte: 0x01 (kHeader) is Pakko's,
/// 0x17 (kEncodedHeader) libarchive's, so no test here passes on the old path by accident.
/// </summary>
[Collection("TarSandbox")]
public sealed class SevenZipStreamCreationTests : IDisposable
{
    private const byte PakkosHeader = 0x01;
    private const byte LibarchivesHeader = 0x17;
    private static readonly Lazy<Archiver.Core.Services.Sandbox.ArchiveintGate> Gate = new(() => HelperBackend.Gate);
    private static readonly DateTime Time = new(2023, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static TarSandboxedService Service() => new(new GroupPolicyOptions(), Gate.Value) { InProcessWriting = false };

    private static string SevenZa => Path.Combine(ArchiveHelperBuild.RepoRoot, "tests", "Archiver.Core.PerformanceTests", "Tools", "7-Zip", "x64", "7za.exe");

    private const string TreeName = "\u0414\u0435\u0440\u0435\u0432\u043E";

    // A tree with every kind of entry: files with data, one over several 3 MiB xz blocks at Fastest,
    // empty files, an empty folder, nested folders, and names outside every ANSI page. ascii: the same
    // in ASCII names, for what goes through tar.exe, which takes only names its ANSI page holds.
    private string Tree(bool ascii = false)
    {
        if (ascii)
        {
            string plain = Path.Combine(_temp.Path, "src", "tree");
            Directory.CreateDirectory(Path.Combine(plain, "empty-folder"));
            Directory.CreateDirectory(Path.Combine(plain, "a", "b"));
            Write(Path.Combine(plain, "a", "b", "great.bin"), Bytes(7 << 20, 1));
            Write(Path.Combine(plain, "a", "empty.txt"), []);
            Write(Path.Combine(plain, "text.txt"), Bytes(5000, 2));
            return plain;
        }
        string root = Path.Combine(_temp.Path, "src", TreeName);
        Directory.CreateDirectory(Path.Combine(root, "\u043F\u043E\u0440\u043E\u0436\u043D\u044F"));
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Write(Path.Combine(root, "\u0442\u0435\u043A\u0441\u0442.txt"), System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\u041F\u0440\u0438\u0432\u0456\u0442, 7z! ", 5000))));
        Write(Path.Combine(root, "a", "b", "great.bin"), Bytes(7 << 20, 1));
        Write(Path.Combine(root, "a", "empty.txt"), []);
        Write(Path.Combine(root, "\u00FC" + char.ConvertFromUtf32(0x1F600) + ".dat"), Bytes(1000, 2));
        Write(Path.Combine(root, "zero"), []);
        return root;
    }

    private static void Write(string path, byte[] data)
    {
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, Time);
    }

    private static byte[] Bytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        for (int i = 0; i < data.Length; i += 4)
            data[i] = 0x41; // compressible, but not to nothing
        return data;
    }

    private ArchiveOptions Options(string source, System.IO.Compression.CompressionLevel level = System.IO.Compression.CompressionLevel.Fastest, int maxThreads = 0) => new()
    {
        SourcePaths = [source], DestinationFolder = Path.Combine(_temp.Path, "out"), ArchiveName = "a",
        Format = ArchiveContainerFormat.SevenZip, SevenZipMethod = SevenZipMethod.Lzma2, CompressionLevel = level, MaxThreads = maxThreads,
    };

    private static byte HeaderKind(string archive)
    {
        using var file = new FileStream(archive, FileMode.Open, FileAccess.Read);
        byte[] start = new byte[32];
        file.ReadExactly(start);
        file.Position = 32 + BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(12));
        return (byte)file.ReadByte();
    }

    // Each file's SHA-256: comparing megabytes as arrays element by element took half a minute.
    private static Dictionary<string, string> Files(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(root, p), p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))));

    private static (int ExitCode, string Output) Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in arguments)
            start.ArgumentList.Add(a);
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static async Task<string> CreateAsync(ArchiveOptions options)
    {
        ArchiveResult created = await Service().CompressAsync(options);
        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        return created.CreatedFiles.Should().ContainSingle().Subject;
    }

    // --- Happy path ---

    [HelperWriterTheory("raw", "xz", "7zip")]
    [InlineData(System.IO.Compression.CompressionLevel.Fastest)]
    [InlineData(System.IO.Compression.CompressionLevel.Optimal)]
    public async Task EveryKindOfEntry_ComesBackThroughPakko_AsWritten(System.IO.Compression.CompressionLevel level)
    {
        string source = Tree();

        string archive = await CreateAsync(Options(source, level));

        HeaderKind(archive).Should().Be(PakkosHeader, "Pakko wrote the container");
        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await Service().ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });
        back.Success.Should().BeTrue(string.Join("; ", back.Errors.Select(e => e.Message)));
        string root = Path.Combine(extracted, TreeName);
        Files(root).Should().BeEquivalentTo(Files(source));
        Directory.Exists(Path.Combine(root, "\u043F\u043E\u0440\u043E\u0436\u043D\u044F")).Should().BeTrue("an empty folder is kept");
        File.GetLastWriteTimeUtc(Path.Combine(root, "a", "b", "great.bin")).Should().Be(Time);
        Directory.GetDirectories(Path.Combine(_temp.Path, "out")).Should().BeEmpty("the spool and the work root are gone");
    }

    // T-F620: the archive keeps both names as written; libarchive reads both as one, and neither
    // file may replace the other, even under Overwrite.
    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task NamesThatDifferOnlyInUnicodeForm_BothComeBack()
    {
        string source = Path.Combine(_temp.Path, "src", "forms");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "e\u0301.txt"), "decomposed");
        File.WriteAllText(Path.Combine(source, "\u00e9.txt"), "composed");

        string archive = await CreateAsync(Options(source));

        HeaderKind(archive).Should().Be(PakkosHeader, "Pakko wrote the container");
        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder, OnConflict = ConflictBehavior.Overwrite,
        });
        back.Errors.Should().BeEmpty();
        Directory.GetFiles(Path.Combine(extracted, "forms")).Select(File.ReadAllText).Should().BeEquivalentTo("decomposed", "composed");
    }

    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task SevenZip_TestsAndExtractsIt_ByteForByte()
    {
        string source = Tree();
        string archive = await CreateAsync(Options(source));
        Run(SevenZa, "t", archive).ExitCode.Should().Be(0);
        string extracted = Path.Combine(_temp.Path, "7za");
        (int exit, string said) = Run(SevenZa, "x", archive, "-o" + extracted);
        exit.Should().Be(0, said);
        Files(Path.Combine(extracted, TreeName)).Should().BeEquivalentTo(Files(source));
        string listing = Run(SevenZa, "l", "-slt", archive).Output;
        listing.Should().Contain("Method = LZMA2:");
        listing.Should().Contain("Attributes = D drwxrwxrwx", "a folder carries libarchive's attributes");
        listing.Should().Contain("Attributes = A -rw-rw-rw-", "a file carries libarchive's attributes");
    }

    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task TarExe_ExtractsIt_ByteForByte()
    {
        string source = Tree(ascii: true);
        string archive = await CreateAsync(Options(source));
        HeaderKind(archive).Should().Be(PakkosHeader);
        string extracted = Path.Combine(_temp.Path, "tar");
        Directory.CreateDirectory(extracted);

        (int exit, string said) = Run(@"C:\Windows\System32\tar.exe", "-xf", archive, "-C", extracted);

        exit.Should().Be(0, said);
        Files(Path.Combine(extracted, "tree")).Should().BeEquivalentTo(Files(source));
        Directory.Exists(Path.Combine(extracted, "tree", "empty-folder")).Should().BeTrue();
    }

    // Test before keeping (T-F603): the archive is read back by the helper before it is put in place;
    // a damaged one is not kept. The router's test runs here through the same service.
    [HelperWriterTheory("raw", "xz", "7zip")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestBeforeCommit_KeepsAWholeArchive_AndNotADamagedOne(bool damage)
    {
        var tested = new List<byte>();
        ArchiveOptions options = Options(Tree()) with
        {
            TestBeforeCommit = async (tempPath, _, _, cancellationToken) =>
            {
                tested.Add(HeaderKind(tempPath));
                if (damage)
                {
                    await using var file = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite);
                    file.Position = file.Length / 2;
                    int value = file.ReadByte();
                    file.Position = file.Length / 2;
                    file.WriteByte((byte)(value ^ 0xFF));
                }
                ArchiveResult result = await Service().TestAsync([tempPath], cancellationToken: cancellationToken);
                if (!result.Success)
                    throw new IOException("the test failed: " + string.Join("; ", result.Errors.Select(e => e.Message)));
            },
        };

        ArchiveResult created = await Service().CompressAsync(options);

        tested.Should().Equal([PakkosHeader], "the test ran once, on Pakko's archive");
        created.Success.Should().Be(!damage, string.Join("; ", created.Errors.Select(e => e.Message)));
        created.CreatedFiles.Should().HaveCount(damage ? 0 : 1);
        if (damage)
            Directory.GetFileSystemEntries(Path.Combine(_temp.Path, "out")).Should().BeEmpty();
    }

    // --- Boundary: where libarchive's writer runs as before ---

    public static TheoryData<string> OldPath => ["one thread", "Copy", "LZMA", "store level"];

    [HelperWriterTheory("raw", "xz", "7zip")]
    [MemberData(nameof(OldPath))]
    public async Task OutsideItsCase_LibarchiveWritesTheArchive(string why)
    {
        ArchiveOptions options = Options(Tree());
        options = why switch
        {
            "one thread" => options with { MaxThreads = 1 },
            "Copy" => options with { SevenZipMethod = SevenZipMethod.Copy },
            "LZMA" => options with { SevenZipMethod = SevenZipMethod.Lzma },
            _ => options with { CompressionLevel = System.IO.Compression.CompressionLevel.NoCompression },
        };

        string archive = await CreateAsync(options);

        // libarchive leaves a Copy 7z's header plain, as Pakko's: there the method tells, which Pakko's writer never makes Copy.
        if (why is "Copy" or "store level")
            Run(SevenZa, "l", "-slt", archive).Output.Should().Contain("Method = Copy", why);
        else
            HeaderKind(archive).Should().Be(LibarchivesHeader, "{0}: libarchive's 7z writer", why);
    }

    // A folder of empty things only: no data, no folder in the 7z, and still Pakko's header.
    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task NothingButEmptyEntries_IsAnArchiveWithoutStreams()
    {
        string source = Path.Combine(_temp.Path, "src", "empty");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        Write(Path.Combine(source, "nothing.txt"), []);

        string archive = await CreateAsync(Options(source));

        HeaderKind(archive).Should().Be(PakkosHeader);
        Run(SevenZa, "t", archive).ExitCode.Should().Be(0);
        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await Service().ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });
        back.Success.Should().BeTrue(string.Join("; ", back.Errors.Select(e => e.Message)));
        File.Exists(Path.Combine(extracted, "empty", "nothing.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(extracted, "empty", "sub")).Should().BeTrue();
    }

    // --- Error path ---

    // A file that cannot be opened is left out of the archive and of its CRCs, and reported.
    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task AFileThatDoesNotOpen_IsLeftOut_AndTheRestIsWhole()
    {
        string source = Tree();
        string locked = Path.Combine(source, "\u0442\u0435\u043A\u0441\u0442.txt");

        ArchiveResult created;
        await using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            created = await Service().CompressAsync(Options(source));

        created.Errors.Should().ContainSingle().Which.Message.Should().Contain("\u0442\u0435\u043A\u0441\u0442.txt");
        string archive = created.CreatedFiles.Should().ContainSingle().Subject;
        HeaderKind(archive).Should().Be(PakkosHeader);
        Run(SevenZa, "t", archive).ExitCode.Should().Be(0);
        Run(SevenZa, "l", archive).Output.Should().NotContain("\u0442\u0435\u043A\u0441\u0442.txt");
    }

    [HelperWriterFact("raw", "xz", "7zip")]
    public async Task ACancel_LeavesNoArchive_AndNoSpool()
    {
        string source = Path.Combine(_temp.Path, "src", "big");
        Directory.CreateDirectory(source);
        Write(Path.Combine(source, "big.bin"), Bytes(64 << 20, 3));
        using var cancel = new CancellationTokenSource();
        var progress = new SynchronousProgress(r => { if (r.BytesTransferred > 0) cancel.Cancel(); });

        Func<Task> run = () => Service().CompressAsync(Options(source, System.IO.Compression.CompressionLevel.Optimal), progress, cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        string destination = Path.Combine(_temp.Path, "out");
        (Directory.Exists(destination) ? Directory.GetFileSystemEntries(destination) : []).Should().BeEmpty();
    }

    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }
}
