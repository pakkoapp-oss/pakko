using System.Text;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F470: the archive helper's protocol, on the real helper and the real archiveint.dll, launched
/// as the product will: a copy in bin\ of a quarantine (bin and list read-execute, out modify) in
/// an AppContainer, with the archive as stdin. Measured behaviour: docs/DECISIONS.md, "T-F470".
/// </summary>
[Collection("TarSandbox")]
public sealed class ArchiveHelperProtocolTests : IDisposable
{
    private const long Mtime = 1700000000;
    private static readonly byte[] Hello = "hello\n"u8.ToArray();

    private readonly TempDirectory _temp = new();
    private readonly AppContainerProfile _profile = new("Pakko.TarSandbox.Test." + Guid.NewGuid());

    public void Dispose()
    {
        _temp.Dispose();
        try { _profile.Delete(); } catch { /* best-effort: a leftover test profile is harmless */ }
    }

    // --- Happy path ---

    [Fact]
    public async Task Probe_ReportsTheVersionAndEverySupportCall()
    {
        Run run = await RunAsync(null, ["probe"]);

        run.ExitCode.Should().Be(0);
        run.Lines[0].Should().StartWith("V ");
        Encoding.ASCII.GetString(Convert.FromHexString(run.Lines[0][2..])).Should().StartWith("libarchive 3.");
        run.Lines.Where(l => l.StartsWith("C ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1])
            .Should().Equal("tar", "cpio", "7zip", "rar", "rar5", "cab", "iso9660", "ar", "raw", "gzip", "bzip2", "compress", "xz", "lzma", "lzip", "zstd",
                "w-pax_restricted", "w-7zip", "w-raw", "w-gzip", "w-bzip2", "w-xz", "w-lzma", "w-zstd");
        run.Lines[^1].Should().Be("D");
    }

    [Fact]
    public async Task List_PaxNamesOutsideAnyAnsiPage_ComeBackExact()
    {
        string[] names = ["файл.txt", "日本語.txt", "\U0001F600.txt", "a€b.txt", "plain.txt"];
        string archive = Tar(names.SelectMany(n => new[] { TarBuilder.PaxPath(n), File("x") }));

        Run run = await RunAsync(archive, ["list", "--format", "tar"]);

        run.ExitCode.Should().Be(0);
        run.Entries.Select(e => e.Name).Should().Equal(names);
        run.Lines[^1].Should().Be("D");
    }

    [Fact]
    public async Task List_RawUstarName_IsReadInTheGivenPage_AndStrictUtf8RefusesIt()
    {
        byte[] raw = TarCodePage.Encoding(1251).GetBytes("ЖуК.txt");
        string archive = Tar([new TarBuilder.Entry { Name = "x", NameBytes = raw, Content = Hello, ModifiedUnixSeconds = Mtime }]);

        Run cp1251 = await RunAsync(archive, ["list", "--format", "tar", "--hdrcharset", "CP1251"]);
        Run utf8 = await RunAsync(archive, ["list", "--format", "tar", "--hdrcharset", "UTF-8"]);

        cp1251.Entries.Single().Name.Should().Be("ЖуК.txt");
        utf8.ExitCode.Should().Be(0);
        utf8.Lines.Should().Contain(l => l.StartsWith("W 0 ", StringComparison.Ordinal));
        utf8.Entries.Single().Name.Should().BeNull("a name that is not UTF-8 is NULL under hdrcharset=UTF-8");
    }

    [Fact]
    public async Task Extract_SendsOnlyTheSelectedFiles_OneAfterAnother()
    {
        string archive = Tar([File("a.txt", "A"), File("b.txt", "B"), File("c.txt", "CC")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000"], "0\n2\n");

        run.ExitCode.Should().Be(0);
        run.Lines.Should().Contain(["K 0 1", "K 2 2"]);
        run.Text.Should().Be("ACC");
    }

    [Fact]
    public async Task Extract_ASparseEntry_ComesWithItsHolesAsZeros()
    {
        string archive = Path.Combine(_temp.Path, "sparse.tar");
        System.IO.File.WriteAllBytes(archive, GnuSparseTar());

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000000"], "0\n");

        run.ExitCode.Should().Be(0);
        byte[] expected = new byte[3 * 65536];
        Array.Fill(expected, (byte)'A', 0, 512);
        Array.Fill(expected, (byte)'B', 131072, 512);
        byte[] actual = run.Data;
        run.Lines.Should().Contain($"K 0 {expected.Length}");
        actual.Length.Should().Be(expected.Length);
        Enumerable.Range(0, actual.Length).FirstOrDefault(i => actual[i] != expected[i], -1).Should().Be(-1, "the first differing offset");
    }

    // A hole costs the disk what data does: its zeros are written.
    [Theory]
    [InlineData(4096L, 8L << 30)]
    [InlineData(4L << 30, (4L << 30) + 512)]
    public async Task Extract_ASparseEntryClaimingMoreThanTheTotal_Stops(long secondOffset, long realSize)
    {
        string archive = Path.Combine(_temp.Path, "bomb.tar");
        System.IO.File.WriteAllBytes(archive, GnuSparseTar(secondOffset, realSize));

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000000"], "0\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain("F -3 .");
        run.Data.Length.Should().BeLessThanOrEqualTo(1000000);
    }

    [Fact]
    public async Task Test_ReadsTheSelectionWithoutWriting()
    {
        string archive = Tar([File("a.txt", "A"), File("b.txt", "B")]);

        Run run = await RunAsync(archive, ["test", "--format", "tar", "--select", @"list\sel.txt"], "0\n1\n");

        run.ExitCode.Should().Be(0);
        run.Lines.Should().Contain(["K 0 1", "K 1 1", "D"]);
        run.OutFiles.Should().BeEmpty();
    }

    // T-F479: Test reports a large entry's progress as it reads it; block boundaries are libarchive's
    // own (they may differ between 3.8.x and 3.5.2), so only the properties are pinned.
    [Fact]
    public async Task Test_ReportsALargeEntrysProgress_BeforeItsRead()
    {
        const int size = (3 << 20) + 1;
        string archive = Tar([new TarBuilder.Entry { Name = "big.bin", Content = new byte[size], ModifiedUnixSeconds = Mtime }]);

        Run run = await RunAsync(archive, ["test", "--format", "tar", "--select", @"list\sel.txt"], "0\n");

        run.ExitCode.Should().Be(0);
        long[] progress = [.. run.Lines.Where(l => l.StartsWith("P 0 ", StringComparison.Ordinal)).Select(l => long.Parse(l[4..], System.Globalization.CultureInfo.InvariantCulture))];
        progress.Should().HaveCountGreaterThanOrEqualTo(2);
        progress.Zip(progress.Skip(1)).Should().OnlyContain(p => p.Second - p.First >= 1 << 20, "a step is at least 1 MiB");
        progress[0].Should().BeGreaterThanOrEqualTo(1 << 20);
        progress[^1].Should().BeLessThanOrEqualTo(size);
        int read = Array.IndexOf(run.Lines, $"K 0 {size}");
        read.Should().BeGreaterThan(Array.LastIndexOf(run.Lines, $"P 0 {progress[^1]}"), "progress comes before the read");
    }

    [Fact]
    public async Task ProgressLines_AreTestsAlone_AndNotForASmallEntry()
    {
        string big = Tar([new TarBuilder.Entry { Name = "big.bin", Content = new byte[(2 << 20) + 1], ModifiedUnixSeconds = Mtime }]);
        string small = Tar([new TarBuilder.Entry { Name = "s.bin", Content = new byte[(1 << 20) - 1], ModifiedUnixSeconds = Mtime }]);

        Run extract = await RunAsync(big, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "10000000"], "0\n");
        Run test = await RunAsync(small, ["test", "--format", "tar", "--select", @"list\sel.txt"], "0\n");

        extract.ExitCode.Should().Be(0);
        extract.Lines.Should().NotContain(l => l.StartsWith("P ", StringComparison.Ordinal));
        test.Lines.Should().Contain($"K 0 {(1 << 20) - 1}").And.NotContain(l => l.StartsWith("P ", StringComparison.Ordinal));
    }

    // T-F479: a Test's lines reach Pakko as each is written, not when the run ends. Made, not timed:
    // the archive comes through a pipe that holds back everything after the first entry, so the
    // helper waits on stdin; its "K 0" either arrives now or (buffered) only after the rest is sent.
    // Held back: after the first entry and the next header (its "K"), or halfway through the first
    // entry (its "P", the one large file of a 7z).
    [Theory]
    [InlineData(512 + (2 << 20) + 512, "K 0 2097152")]
    [InlineData(512 + (3 << 19), "P 0 ")]
    public async Task Test_ALineArrives_WhileTheHelperStillReads(int firstPart, string awaited)
    {
        const int size = 2 << 20;
        string whole = Tar([new TarBuilder.Entry { Name = "a.bin", Content = new byte[size], ModifiedUnixSeconds = Mtime }, File("b.txt", "B")]);
        byte[] bytes = System.IO.File.ReadAllBytes(whole);

        using var stdin = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out, HandleInheritability.None);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        Task<Run> running = RunAsync(null, ["test", "--format", "tar", "--select", @"list\sel.txt"], "0\n1\n",
            new Microsoft.Win32.SafeHandles.SafeFileHandle(stdin.ClientSafePipeHandle.DangerousGetHandle(), ownsHandle: false), // NOSONAR: S3869 — the pipe outlives the run
            line =>
            {
                string text = Encoding.ASCII.GetString(line);
                lock (lines)
                    lines.Add(text);
                if (text.StartsWith(awaited, StringComparison.Ordinal))
                    firstRead.TrySetResult();
            },
            stdin.DisposeLocalCopyOfClientHandle);
        // The write blocks until the helper reads; a launch that failed would leave it blocked, so
        // the launch's own failure is awaited first (review of T-F479).
        var sent = Task.Run(async () =>
        {
            await stdin.WriteAsync(bytes.AsMemory(0, firstPart));
            await stdin.FlushAsync();
        });
        if (await Task.WhenAny(sent, running) == running)
            await running;
        await sent;

        using var delayCancel = new CancellationTokenSource();
        Task arrived = await Task.WhenAny(firstRead.Task, running, Task.Delay(TimeSpan.FromSeconds(60), delayCancel.Token));
        await delayCancel.CancelAsync();
        bool sawItEarly = arrived == firstRead.Task;
        await stdin.WriteAsync(bytes.AsMemory(firstPart));
        stdin.Dispose();
        Run run = await running;

        sawItEarly.Should().BeTrue("the helper writes each read line through, while it still waits for the rest");
        run.ExitCode.Should().Be(0);
        lines.Should().Contain(["K 0 " + size, "K 1 1", "D"]);
    }

    // --- Security & boundary ---

    [Fact]
    public async Task List_Links_CarryTheirTarget_AndAHardLinkHasNoFileType()
    {
        string archive = Tar([File("f.txt"), new TarBuilder.Entry { Name = "sym", TypeFlag = '2', LinkName = "f.txt" },
            new TarBuilder.Entry { Name = "hard", TypeFlag = '1', LinkName = "f.txt" }]);

        Run run = await RunAsync(archive, ["list", "--format", "tar"]);

        run.Entries[1].Should().Match<HelperEntry>(e => e.FileType == 0xA000 && e.Link == "f.txt");
        run.Entries[2].Should().Match<HelperEntry>(e => e.FileType == 0 && e.Link == "f.txt");
    }

    [Theory]
    [InlineData("1\n")]
    [InlineData("2\n")]
    public async Task Extract_ALinkInTheSelection_IsRefused(string selection)
    {
        string archive = Tar([File("f.txt"), new TarBuilder.Entry { Name = "sym", TypeFlag = '2', LinkName = "f.txt" },
            new TarBuilder.Entry { Name = "hard", TypeFlag = '1', LinkName = "f.txt" }]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000"], selection);

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain("F -5 .");
        run.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task Extract_NamesNeverBecomePaths()
    {
        string archive = Tar([File("../up.txt", "U"), File("/abs.txt", "A"), File("C:/drive.txt", "D"), File("a:stream", "S"), File("CON", "C")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000"], "0\n1\n2\n3\n4\n");

        run.ExitCode.Should().Be(0);
        run.Text.Should().Be("UADSC");
        Directory.EnumerateFileSystemEntries(run.Root).Select(Path.GetFileName).Should().BeEquivalentTo(["bin", "list", "out"]);
        Directory.EnumerateFileSystemEntries(_temp.Path).Select(Path.GetFileName).Should().NotContain(["up.txt", "abs.txt"]);
    }

    [Fact]
    public async Task Extract_TheTotalRunsAcrossEntries()
    {
        string archive = Tar([File("a.txt", "abc"), File("b.txt", "def")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "5"], "0\n1\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain(["K 0 3", "F -3 ."]);
        run.Lines.Should().NotContain(l => l.StartsWith("K 1 ", StringComparison.Ordinal));
    }

    // A time FILETIME cannot hold (before 1601, or past year 30828) is not a write failure: the
    // file comes whole (Pakko sets the times).
    [Theory]
    [InlineData("-20000000000")]
    [InlineData("4611686018427387904")]
    public async Task Extract_AnMtimeOutsideFileTime_StillLands(string mtime)
    {
        string archive = Tar([Pax("mtime", mtime), File("a.txt", "A")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "100"], "0\n");

        run.ExitCode.Should().Be(0);
        run.Lines.Should().Contain(["K 0 1", "D"]);
        run.Text.Should().Be("A");
    }

    [Fact]
    public async Task List_ACharsetLibarchiveRefuses_FailsWithItsCode()
    {
        string archive = Tar([File("a.txt")]);

        Run run = await RunAsync(archive, ["list", "--format", "tar", "--hdrcharset", "NOPE-XX"]);

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain(l => l.StartsWith("F -4 ", StringComparison.Ordinal));
        run.Lines.Should().NotContain(l => l.StartsWith("E ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Extract_PastTheTotal_Stops()
    {
        string archive = Tar([File("a.txt", "0123456789")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "5"], "0\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain("F -3 .");
    }

    [Fact]
    public async Task List_AFormatPakkoDidNotName_IsNotRead()
    {
        string archive = Path.Combine(_temp.Path, "a.cpio");
        System.IO.File.WriteAllBytes(archive, NewcCpio("a.txt", Hello));

        Run asTar = await RunAsync(archive, ["list", "--format", "tar"]);
        Run asCpio = await RunAsync(archive, ["list", "--format", "cpio"]);

        asTar.ExitCode.Should().Be(1);
        asTar.Lines.Should().Contain(l => l.StartsWith("F ", StringComparison.Ordinal));
        asCpio.Entries.Single().Name.Should().Be("a.txt");
    }

    // T-F576 stage C: a stream of one file, read whole by raw; its length comes as "K" even in a list.
    [Fact]
    public async Task List_RawStream_IsOneEntry_ItsLengthRead()
    {
        byte[] data = Bytes(100_000);
        string archive = Gzip(data);

        Run run = await RunAsync(archive, ["list", "--format", "raw", "--filter", "gzip", "--max-total", "1000000"]);

        run.ExitCode.Should().Be(0);
        run.Entries.Should().ContainSingle();
        run.Lines.Should().Contain("K 0 100000");
        run.Lines[^1].Should().Be("D");
    }

    [Fact]
    public async Task Extract_RawStream_SendsWhatItHolds()
    {
        byte[] data = Bytes(100_000);
        string archive = Gzip(data);

        Run run = await RunAsync(archive, ["extract", "--format", "raw", "--filter", "gzip", "--select", @"list\sel.txt", "--max-total", "1000000"], "0\n");

        run.ExitCode.Should().Be(0);
        run.Lines.Should().Contain("K 0 100000");
        run.Data.Should().Equal(data);
    }

    // The bound is the decompressed bytes, in a list as in an extract: a small stream of many zeros stops.
    [Theory]
    [InlineData("list")]
    [InlineData("extract")]
    public async Task RawStream_PastTheTotal_Stops(string mode)
    {
        string archive = Gzip(new byte[1 << 20]);
        string[] arguments = mode == "list"
            ? ["list", "--format", "raw", "--filter", "gzip", "--max-total", "1000"]
            : ["extract", "--format", "raw", "--filter", "gzip", "--select", @"list\sel.txt", "--max-total", "1000"];

        Run run = await RunAsync(archive, arguments, "0\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain("F -3 .");
        run.Lines.Should().NotContain("D");
    }

    [Fact]
    public async Task List_ACutRawStream_Fails()
    {
        byte[] whole = System.IO.File.ReadAllBytes(Gzip(Bytes(100_000)));
        string cut = Path.Combine(_temp.Path, "cut.gz");
        System.IO.File.WriteAllBytes(cut, whole[..(whole.Length / 2)]);

        Run run = await RunAsync(cut, ["list", "--format", "raw", "--filter", "gzip", "--max-total", "1000000"]);

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain(l => l.StartsWith("F ", StringComparison.Ordinal));
        run.Lines.Should().NotContain(l => l.StartsWith("K ", StringComparison.Ordinal));
    }

    // Pakko judges what a stream holds from its start, far enough for an ISO's volume descriptors.
    [Fact]
    public async Task Head_GivesTheStreamsStart()
    {
        byte[] data = Bytes(200_000);
        string archive = Gzip(data);

        Run run = await RunAsync(archive, ["head", "--format", "raw", "--filter", "gzip"]);

        run.ExitCode.Should().Be(0);
        run.Lines.Should().HaveCount(3);
        run.Lines[1].Should().StartWith("H ").And.EndWith(" 0", "the stream goes on past the head");
        Convert.FromHexString(run.Lines[1][2..^2]).Should().Equal(data[..65536]);
        run.Lines[^1].Should().Be("D");
    }

    [Fact]
    public async Task Head_OfAShortStream_GivesAllOfIt()
    {
        string archive = Gzip(Hello);

        Run run = await RunAsync(archive, ["head", "--format", "raw", "--filter", "gzip"]);

        run.ExitCode.Should().Be(0);
        run.Lines[1].Should().EndWith(" 1", "the stream ended within the head");
        Convert.FromHexString(run.Lines[1][2..^2]).Should().Equal(Hello);
    }

    // Damage after some bytes (here a lost trailer) keeps them, but says the stream did not end there.
    [Fact]
    public async Task Head_OfADamagedStream_NeverSaysItEnded()
    {
        byte[] whole = System.IO.File.ReadAllBytes(Gzip(new byte[40960]));
        string cut = Path.Combine(_temp.Path, "cut.gz");
        System.IO.File.WriteAllBytes(cut, whole[..^8]);

        Run run = await RunAsync(cut, ["head", "--format", "raw", "--filter", "gzip"]);

        // Before its first bytes libarchive fails the run; after them the head says the stream did not end.
        if (run.ExitCode == 0)
            run.Lines[1].Should().StartWith("H ").And.EndWith(" 0");
        else
            run.Lines.Should().Contain(l => l.StartsWith("F ", StringComparison.Ordinal)).And.NotContain(l => l.StartsWith("H ", StringComparison.Ordinal));
    }

    // Containers that find no archive say so with their own code, apart from damage.
    [Fact]
    public async Task List_AStreamNoContainerReads_FailsAsUnrecognized()
    {
        string archive = Gzip(Bytes(10_000));

        Run run = await RunAsync(archive, ["list", "--format", "tar,cpio", "--filter", "gzip"]);

        run.ExitCode.Should().Be(1);
        string failure = run.Lines.Should().ContainSingle(l => l.StartsWith("F -12 ", StringComparison.Ordinal)).Subject;
        Encoding.ASCII.GetString(Convert.FromHexString(failure[6..])).Should().Be("Unrecognized archive format");
    }

    // ISO and ar have no hdrcharset: the CRT locale decides their names, UTF-8 first, then the ANSI page.
    [Fact]
    public async Task List_ArNames_FollowTheLocale()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes("Жук.txt");
        int acp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        string archive = Ar(utf8, Hello);

        Run asUtf8 = await RunAsync(archive, ["list", "--format", "ar", "--locale", "utf8"]);
        Run asAcp = await RunAsync(archive, ["list", "--format", "ar", "--locale", "acp"]);

        asUtf8.ExitCode.Should().Be(0);
        asUtf8.Entries.Single().Name.Should().Be("Жук.txt");
        asAcp.ExitCode.Should().Be(0);
        asAcp.Entries.Single().Name.Should().Be(TarCodePage.Encoding(acp).GetString(utf8), "the ANSI page's reading, as tar.exe's");
    }

    [Fact]
    public async Task List_AnArNameThatIsNotUtf8_HasNoNameUnderUtf8()
    {
        byte[] raw = TarCodePage.Encoding(1251).GetBytes("ЖуК.txt");
        string archive = Ar(raw, Hello);

        Run run = await RunAsync(archive, ["list", "--format", "ar", "--locale", "utf8"]);

        run.ExitCode.Should().Be(0);
        run.Entries.Single().Name.Should().BeNull("a name that is not UTF-8 is NULL under the UTF-8 locale, never Latin-1");
    }

    // --- Misuse ---

    // One run's arguments per row, split on '|'; "" is no arguments at all.
    private static readonly string[] BadArgumentRows =
    [
        "",
        @"dump",
        @"probe|--format|tar",
        @"list",
        @"list|--format|",
        @"list|--format|tar,tar",
        @"list|--format|tar,",
        @"list|--format|mtree",
        @"list|--format|tar|--format|cpio",
        @"list|--format|tar|--hdrcharset|cp1251;x",
        @"list|--format|tar|--hdrcharset",
        @"list|--format|tar|--select|list\sel.txt",
        @"list|--format|gzip",
        @"list|--format|tar|--filter|cpio",
        @"list|--format|tar|--filter|",
        @"list|--format|tar|--filter|gzip|--filter|xz",
        @"extract|--format|tar|--select|list\sel.txt",
        @"extract|--format|tar|--max-total|10",
        @"extract|--format|tar|--select|list\sel.txt|--max-total|1e3",
        @"list|--format|raw|--filter|gzip",
        @"list|--format|raw|--max-total|10",
        @"list|--format|raw,tar|--filter|gzip|--max-total|10",
        @"list|--format|raw|--filter|gzip|--max-total|10|--hdrcharset|UTF-8",
        @"list|--format|tar|--max-total|10",
        @"list|--format|tar|--locale|utf8",
        @"list|--format|ar,tar|--locale|utf8",
        @"list|--format|ar|--locale|koi8",
        // Without a locale the "C" one would read their names as Latin-1, without a word.
        @"list|--format|ar",
        @"list|--format|iso9660",
        @"list|--format|ar|--locale|utf8|--hdrcharset|UTF-8",
        @"head|--format|tar|--filter|gzip",
        @"head|--format|raw",
        @"head|--format|raw|--filter|gzip|--max-total|10",
        @"head|--format|raw|--filter|gzip|--select|list\sel.txt",
    ];

    public static TheoryData<string[]> BadArguments => [.. BadArgumentRows.Select(r => r.Length == 0 ? [] : r.Split('|'))];

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task BadArguments_AreAUsageError(string[] arguments)
    {
        string archive = Tar([File("a.txt")]);

        Run run = await RunAsync(archive, arguments, "0\n");

        run.ExitCode.Should().Be(2);
        run.OutFiles.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("00\n")]
    [InlineData("01\n")]
    [InlineData("a\n")]
    [InlineData(" 0\n")]
    [InlineData("0\r\n")]
    [InlineData("1\n0\n")]
    [InlineData("0\n0\n")]
    [InlineData("\n")]
    public async Task AMalformedSelection_IsRefused(string selection)
    {
        string archive = Tar([File("a.txt"), File("b.txt")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "100"], selection);

        run.ExitCode.Should().Be(5);
        run.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task ASelectionPastTheLastEntry_IsRefused()
    {
        string archive = Tar([File("a.txt")]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "100"], "0\n7\n");

        run.ExitCode.Should().Be(5);
        run.Lines.Should().Contain("F -6 .");
    }

    // --- Error path ---

    [Fact]
    public async Task ATruncatedArchive_Fails()
    {
        string whole = Tar([File("a.txt", new string('x', 4000))]);
        string cut = Path.Combine(_temp.Path, "cut.tar");
        System.IO.File.WriteAllBytes(cut, System.IO.File.ReadAllBytes(whole)[..1500]);

        Run run = await RunAsync(cut, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "100000"], "0\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain(l => l.StartsWith("F ", StringComparison.Ordinal));
        run.Lines.Should().NotContain("D");
    }

    // --- T-F622: decompress ---
    // Each fixture is compressed by tar.exe, which may lack the codec (windows-2022's has no xz or lzip):
    // such a test is skipped there, never left to fail.

    [SkipIfFormatUnsupported("xz")]
    public async Task Decompress_WritesTheWholeStreamIntoThePipe_AndCountsIt()
    {
        byte[] content = Pattern(300_000);
        string xz = Raw(content, "-J");
        Decompression run = await DecompressAsync(xz, ["--format", "raw", "--filter", "xz", "--max-total", "1000000"]);

        run.Run.ExitCode.Should().Be(0);
        run.Run.Lines.Should().Contain(["K 0 300000", "D"]);
        run.Bytes.Should().Equal(content);
    }

    [SkipIfFormatUnsupported("xz")]
    public async Task Decompress_PastMaxTotal_StopsWithoutDone()
    {
        string xz = Raw(Pattern(300_000), "-J");
        Decompression run = await DecompressAsync(xz, ["--format", "raw", "--filter", "xz", "--max-total", "1000"]);

        run.Run.ExitCode.Should().Be(1);
        run.Run.Lines.Should().NotContain("D");
        run.Bytes.Length.Should().BeLessThanOrEqualTo(1000);
    }

    [SkipIfFormatUnsupported("xz")]
    public Task Decompress_ACutXz_EndsWithoutDone() => CutStreamEndsWithoutDoneAsync("-J", "xz");

    [SkipIfFormatUnsupported("bz2")]
    public Task Decompress_ACutBzip2_EndsWithoutDone() => CutStreamEndsWithoutDoneAsync("-j", "bzip2");

    [SkipIfFormatUnsupported("lzip")]
    public Task Decompress_ACutLzip_EndsWithoutDone() => CutStreamEndsWithoutDoneAsync("--lzip", "lzip");

    private async Task CutStreamEndsWithoutDoneAsync(string flag, string filter)
    {
        string whole = Raw(Pattern(300_000), flag);
        byte[] bytes = System.IO.File.ReadAllBytes(whole);
        System.IO.File.WriteAllBytes(whole, bytes[..(bytes.Length * 6 / 10)]);
        Decompression run = await DecompressAsync(whole, ["--format", "raw", "--filter", filter, "--max-total", "1000000"]);

        run.Run.ExitCode.Should().NotBe(0);
        run.Run.Lines.Should().NotContain("D");
    }

    [SkipIfFormatUnsupported("xz")]
    public async Task Decompress_IntoAFile_IsAUsageError()
    {
        string xz = Raw(Pattern(1000), "-J");
        string file = Path.Combine(_temp.Path, "not-a-pipe.bin");
        using (FileStream sink = new(file, FileMode.CreateNew, FileAccess.Write))
        {
            Run run = await RunAsync(xz, ["decompress", "--format", "raw", "--filter", "xz", "--max-total", "1000000"], stdErr: sink.SafeFileHandle);

            run.ExitCode.Should().Be(2);
        }
        new FileInfo(file).Length.Should().Be(0);
    }

    // T-F658: a file or a console is no place for the entries' data.
    [Fact]
    public async Task Extract_IntoAFile_IsAUsageError()
    {
        string file = Path.Combine(_temp.Path, "not-a-pipe.bin");
        using (FileStream sink = new(file, FileMode.CreateNew, FileAccess.Write))
        {
            Run run = await RunAsync(Tar([File("a.txt")]), ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000"], "0\n", stdErr: sink.SafeFileHandle);

            run.ExitCode.Should().Be(2);
        }
        new FileInfo(file).Length.Should().Be(0);
    }

    // T-F658: a hole at the end, an entry that is one hole, and what follows them: every entry is exactly
    // its listed size in the pipe, or the next one would start inside it.
    [Fact]
    public async Task Extract_HolesAtTheEnd_AreSentToo_AndTheNextFileFollows()
    {
        string archive = Path.Combine(_temp.Path, "tail.tar");
        byte[] plain = System.IO.File.ReadAllBytes(Tar([File("next.txt", "NEXT")]));
        System.IO.File.WriteAllBytes(archive, [.. GnuSparseTar(131072, 200000)[..^1024], .. plain]);

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000000"], "0\n1\n");

        run.ExitCode.Should().Be(0);
        run.Lines.Should().Contain(["K 0 200000", "K 1 4", "D"]);
        run.Data.Length.Should().Be(200004);
        run.Data[^4..].Should().Equal("NEXT"u8.ToArray());
        run.Data[131072..131584].Should().OnlyContain(b => b == (byte)'B');
        run.Data[131584..200000].Should().OnlyContain(b => b == 0);
    }

    // T-F658: a block before what was sent cannot be written into a pipe: the run fails, nothing of the block is sent.
    [Fact]
    public async Task Extract_ASparseMapGoingBackwards_Fails()
    {
        string archive = Path.Combine(_temp.Path, "back.tar");
        System.IO.File.WriteAllBytes(archive, GnuSparseTar(secondOffset: 0, firstOffset: 131072));

        Run run = await RunAsync(archive, ["extract", "--format", "tar", "--select", @"list\sel.txt", "--max-total", "1000000"], "0\n");

        run.ExitCode.Should().Be(1);
        run.Lines.Should().Contain("F -1 .").And.NotContain("D");
        run.Data.Length.Should().Be(131584);
        // Test refuses it too: an archive it passes must extract.
        Run test = await RunAsync(archive, ["test", "--format", "tar", "--select", @"list\sel.txt"], "0\n");
        test.ExitCode.Should().Be(1);
        test.Lines.Should().Contain("F -1 .");
    }

    [SkipIfFormatUnsupportedTheory("xz")]
    [InlineData("--format", "tar", "--max-total", "1000")]
    [InlineData("--format", "raw", "--filter", "xz")]
    public async Task Decompress_WithoutRawOrItsBound_IsAUsageError(params string[] arguments)
    {
        string xz = Raw(Pattern(1000), "-J");
        Decompression run = await DecompressAsync(xz, arguments);

        run.Run.ExitCode.Should().Be(2);
        run.Bytes.Should().BeEmpty();
    }

    private sealed record Decompression(Run Run, byte[] Bytes);

    private async Task<Decompression> DecompressAsync(string archive, string[] arguments)
    {
        Run run = await RunIntoPipeAsync(archive, ["decompress", .. arguments], null);
        return new Decompression(run, run.Data);
    }

    // The helper's stderr is the write end of a pipe this side reads on its own thread (T-F425) until the
    // helper's copy closes; the test's copy closes right after the launch.
    private async Task<Run> RunIntoPipeAsync(string? archive, string[] arguments, string? selection)
    {
        SandboxedProcessLauncher.CreateDataPipe(out Microsoft.Win32.SafeHandles.SafeFileHandle readEnd, out Microsoft.Win32.SafeHandles.SafeFileHandle writeEnd);
        using (readEnd)
        {
            using var data = new FileStream(readEnd, FileAccess.Read, 1, isAsync: false);
            var collected = new MemoryStream();
            var reader = new Thread(() => data.CopyTo(collected)) { IsBackground = true };
            reader.Start();
            Run run;
            using (writeEnd)
                run = await RunAsync(archive, arguments, selection, stdErr: writeEnd);
            reader.Join(TimeSpan.FromMinutes(1)).Should().BeTrue("the pipe ends once the helper exits");
            run.OutFiles.Should().BeEmpty("the helper writes no file, even where the sandbox may");
            return run with { Data = collected.ToArray() };
        }
    }

    // One file compressed on its own by tar.exe's raw writer (T-F413), as tar.exe writes the codec.
    private string Raw(byte[] content, string flag)
    {
        string folder = Path.Combine(_temp.Path, "raw-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes(Path.Combine(folder, "in.bin"), content);
        return ExternalTarFixtureBuilder.CompressRaw(Path.Combine(folder, "in.bin"), flag);
    }

    private static byte[] Pattern(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 % 251))];

    // --- Harness ---

    private static byte[] Bytes(int length)
    {
        byte[] data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    private string Gzip(byte[] data)
    {
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".gz");
        using (var file = new FileStream(path, FileMode.CreateNew))
        using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
            gzip.Write(data);
        return path;
    }

    // A System V ar with one member: its name (at most 15 bytes, GNU's '/' after it) and data.
    private string Ar(byte[] name, byte[] data)
    {
        static byte[] Field(string value, int width) => Encoding.ASCII.GetBytes(value.PadRight(width));
        byte[] member = [.. name, (byte)'/', .. Enumerable.Repeat((byte)' ', 15 - name.Length)];
        byte[] bytes =
        [
            .. "!<arch>\n"u8, .. member, .. Field(Mtime.ToString(System.Globalization.CultureInfo.InvariantCulture), 12),
            .. Field("0", 6), .. Field("0", 6), .. Field("100644", 8),
            .. Field(data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), 10), .. "`\n"u8, .. data,
            .. (data.Length % 2 == 1 ? "\n"u8.ToArray() : []),
        ];
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".a");
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    private static TarBuilder.Entry File(string name, string content = "hello\n") =>
        new() { Name = name, Content = Encoding.ASCII.GetBytes(content), ModifiedUnixSeconds = Mtime };

    // A pax extended header ('x') with one "key=value" record for the entry that follows it.
    private static TarBuilder.Entry Pax(string key, string value)
    {
        byte[] body = Encoding.UTF8.GetBytes(" " + key + "=" + value + "\n");
        int length = body.Length;
        while (length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + body.Length != length)
            length = length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + body.Length;
        return new TarBuilder.Entry
        {
            Name = "PaxHeader", TypeFlag = 'x',
            Content = [.. Encoding.ASCII.GetBytes(length.ToString(System.Globalization.CultureInfo.InvariantCulture)), .. body],
        };
    }

    private string Tar(IEnumerable<TarBuilder.Entry> entries)
    {
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".tar");
        TarBuilder.WriteTar(path, entries);
        return path;
    }

    // T-F658: extract sends the entries' data into a pipe (run.Data). out\ stays, a folder the sandbox may
    // write in: that nothing appears there shows the helper writes no file even where it could.
    private async Task<Run> RunAsync(string? archive, string[] arguments, string? selection = null,
        Microsoft.Win32.SafeHandles.SafeFileHandle? stdinPipe = null, StdOutLineHandler? onLine = null, Action? onStarted = null,
        Microsoft.Win32.SafeHandles.SafeFileHandle? stdErr = null)
    {
        if (stdErr is null && arguments is ["extract", ..])
            return await RunIntoPipeAsync(archive, arguments, selection);
        _profile.EnsureExists();
        using SafeSidHandle sid = _profile.GetSid();
        string root = Path.Combine(_temp.Path, "q-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (string sub in new[] { "bin", "list", "out" })
            Directory.CreateDirectory(Path.Combine(root, sub));
        QuarantineAcl.GrantTraverseOnly(_temp.Path, sid);
        QuarantineAcl.GrantTraverseListReadAttributes(root, sid);
        QuarantineAcl.GrantReadExecute(Path.Combine(root, "bin"), sid);
        QuarantineAcl.GrantReadExecute(Path.Combine(root, "list"), sid);
        QuarantineAcl.GrantModify(Path.Combine(root, "out"), sid);
        string helper = Path.Combine(root, "bin", "Archiver.ArchiveHelper.exe");
        System.IO.File.Copy(ArchiveHelperBuild.ExePath, helper);
        if (selection is not null)
            System.IO.File.WriteAllBytes(Path.Combine(root, "list", "sel.txt"), Encoding.ASCII.GetBytes(selection));

        using var job = SandboxJobObject.Create(1L << 30, TimeSpan.FromMinutes(1));
        using FileStream? stdin = archive is null ? null : new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (onLine is not null)
        {
            (int lineExit, _, _) = await SandboxedProcessLauncher.RunAsync(helper, arguments,
                new ProcessLaunchOptions(AppContainerSid: sid, Job: job.Handle, StdIn: stdinPipe, WorkingDirectory: root,
                    OutputEncoding: Encoding.Latin1, OnProcessStarted: _ => onStarted?.Invoke(),
                    StdOutLines: new StdOutLines(onLine, ArchiveHelperOutput.MaxLineBytes, 1L << 30)),
                CancellationToken.None);
            return new Run(lineExit, [], root);
        }
        byte[] stdout = [];
        (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(helper, arguments,
            new ProcessLaunchOptions(AppContainerSid: sid, Job: job.Handle, StdIn: stdin?.SafeFileHandle, WorkingDirectory: root,
                OutputEncoding: Encoding.Latin1, OnStdOutBytes: b => stdout = b, StdErrFile: stdErr),
            CancellationToken.None);
        stdout.All(b => b == (byte)'\n' || (b >= 0x20 && b < 0x7F)).Should().BeTrue("the helper's output is ASCII only");
        return new Run(exitCode, Encoding.ASCII.GetString(stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries), root);
    }

    private sealed record HelperEntry(long Index, uint FileType, string? Name, string? Link);

    private sealed record Run(int ExitCode, string[] Lines, string Root)
    {
        /// <summary>What came through the pipe of an extract or a decompress.</summary>
        public byte[] Data { get; init; } = [];

        public string Text => Encoding.ASCII.GetString(Data);

        public IReadOnlyList<string> OutFiles =>
            [.. Directory.EnumerateFileSystemEntries(Path.Combine(Root, "out")).Select(p => Path.GetFileName(p)!)];

        public IReadOnlyList<HelperEntry> Entries =>
            [.. Lines.Where(l => l.StartsWith("E ", StringComparison.Ordinal)).Select(l => l.Split(' '))
                .Select(p => new HelperEntry(long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture),
                    uint.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture), Hex16(p[8]), Hex16(p[9])))];

        private static string? Hex16(string field) => field switch
        {
            "-" => null,
            "." => string.Empty,
            _ => new string([.. Enumerable.Range(0, field.Length / 4).Select(i => (char)Convert.ToUInt16(field.Substring(i * 4, 4), 16))]),
        };
    }

    // A GNU old-style sparse entry: 'A' x 512 at 0 and 'B' x 512 at secondOffset, realSize long
    // (by default 192 KiB with the second block at 128 KiB).
    private static byte[] GnuSparseTar(long secondOffset = 131072, long realSize = 196608, long firstOffset = 0)
    {
        static string Octal(long v) => Convert.ToString(v, 8).PadLeft(11, '0') + "\0";
        byte[] header = new byte[512];
        void Field(int offset, string value) => Encoding.ASCII.GetBytes(value).CopyTo(header, offset);
        Field(0, "sparse.bin");
        Field(100, "0000644\0");
        Field(108, "0000000\0");
        Field(116, "0000000\0");
        Field(124, "00000002000\0");
        Field(136, Convert.ToString(Mtime, 8).PadLeft(11, '0') + "\0");
        header[156] = (byte)'S';
        Field(257, "ustar  \0");
        Field(386, Octal(firstOffset) + "00000001000\0");
        Field(410, Octal(secondOffset) + "00000001000\0");
        Field(483, Octal(realSize));
        Field(148, "        ");
        int sum = header.Sum(b => b);
        Field(148, Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
        byte[] data = [.. Enumerable.Repeat((byte)'A', 512), .. Enumerable.Repeat((byte)'B', 512)];
        return [.. header, .. data, .. new byte[1024]];
    }

    private static byte[] NewcCpio(string name, byte[] data)
    {
        static byte[] Entry(int ino, int mode, string name, byte[] data)
        {
            byte[] n = Encoding.ASCII.GetBytes(name + "\0");
            string h = "070701" + string.Concat(new[] { ino, mode, 0, 0, 1, (int)Mtime, data.Length, 0, 0, 0, 0, n.Length, 0 }.Select(v => v.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)));
            var b = new List<byte>(Encoding.ASCII.GetBytes(h));
            b.AddRange(n);
            while (b.Count % 4 != 0)
                b.Add(0);
            b.AddRange(data);
            while (b.Count % 4 != 0)
                b.Add(0);
            return [.. b];
        }
        return [.. Entry(1, 0x81A4, name, data), .. Entry(0, 0, "TRAILER!!!", [])];
    }
}
