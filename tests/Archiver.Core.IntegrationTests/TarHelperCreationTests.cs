using System.Diagnostics;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F576: creation by the archive helper over archiveint.dll's writer, through the real gate (its
/// probe and its round trip), the real helper in its AppContainer and the real DLL. Names outside every
/// ANSI code page, which tar.exe cannot be given, come back exact through Pakko's own reader, and
/// 7-Zip reads every archive.
/// </summary>
[Collection("TarSandbox")]
public sealed class TarHelperCreationTests : IDisposable
{
    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    private static string Chars(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    // A German, a Greek, a Georgian name, a combining stress mark in a Ukrainian-style name, an emoji.
    private static readonly string[] OutsideNames =
    [
        Chars(0x00DC) + "ber.txt",
        Chars(0x0397, 0x03BB) + ".txt",
        Chars(0x10E6) + ".txt",
        "se" + Chars(0x0301) + "lo.txt",
        Chars(0x1F600) + ".txt",
    ];

    private static readonly string OutsideFolder = "d" + Chars(0x00E9) + "j" + Chars(0x00E0);

    private static readonly GroupPolicyOptions Policy = new();
    private static readonly Lazy<ArchiveintGate> Gate = new(() => HelperBackend.Gate);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // T-F579: .NET writes tar, tar.gz and a bare .gz by default; these are the helper's checks.
    private static TarSandboxedService HelperService() => new(Policy, Gate.Value) { InProcessWriting = false };

    private static string SevenZa => Path.Combine(ArchiveHelperBuild.RepoRoot, "tests", "Archiver.Core.PerformanceTests", "Tools", "7-Zip", "x64", "7za.exe");

    // The tree: src\<folder outside the page>\<five names>, each file its name's bytes repeated.
    private string WriteTree()
    {
        string folder = Path.Combine(_temp.Path, "src", OutsideFolder);
        Directory.CreateDirectory(folder);
        foreach (string name in OutsideNames)
            File.WriteAllBytes(Path.Combine(folder, name), Content(name));
        return Path.Combine(_temp.Path, "src");
    }

    private static byte[] Content(string name) =>
        [.. Enumerable.Repeat(System.Text.Encoding.UTF8.GetBytes(name), 2000).SelectMany(b => b)];

    private static int Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in arguments)
            start.ArgumentList.Add(a);
        using Process process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    // T-F647: xz on several threads and .NET's chunks take a small folder in at once, so counted by the bytes taken the
    // run stood at its first or its last percent for all of its time.
    [HelperWriterTheory("xz", "bzip2")]
    [InlineData(ArchiveContainerFormat.SevenZip, System.IO.Compression.CompressionLevel.Optimal)]
    [InlineData(ArchiveContainerFormat.TarXz, System.IO.Compression.CompressionLevel.Optimal)]
    [InlineData(ArchiveContainerFormat.TarZst, System.IO.Compression.CompressionLevel.SmallestSize)]
    [InlineData(ArchiveContainerFormat.Zstd, System.IO.Compression.CompressionLevel.SmallestSize)]
    [InlineData(ArchiveContainerFormat.TarBz2, System.IO.Compression.CompressionLevel.Optimal)]
    public async Task BlocksTakenAtOnce_AreReportedAsTheyAreCompressed(ArchiveContainerFormat format, System.IO.Compression.CompressionLevel level)
    {
        string source = Path.Combine(_temp.Path, "numbers.txt");
        var random = new Random(647);
        await File.WriteAllLinesAsync(source, Enumerable.Range(0, 900_000).Select(_ => random.Next(10_000).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var reports = new List<ProgressReport>();
        var clock = Stopwatch.StartNew();

        ArchiveResult result = await new TarSandboxedService(Policy, Gate.Value).CompressAsync(
            new ArchiveOptions { SourcePaths = [source], DestinationFolder = _temp.Path, ArchiveName = "a", Format = format, CompressionLevel = level },
            new SynchronousProgress(reports.Add));
        clock.Stop();

        result.Errors.Should().BeEmpty();
        reports.Select(r => r.Percent).Should().BeInAscendingOrder();
        // A run reports at most every 200 ms, and CI writes the bzip2 one in half a second.
        int due = (int)Math.Min(5, clock.Elapsed / TimeSpan.FromMilliseconds(600));
        reports.Count(r => r.Percent is > 0 and < 99).Should().BeGreaterThanOrEqualTo(due, $"the run took {clock.Elapsed.TotalSeconds:N1} s");
        reports[^1].Percent.Should().Be(100);
    }

    // --- Happy path ---

    [HelperWriterFact]
    public async Task TheGate_TrustsTheWriter_AfterItsRoundTrip()
    {
        HelperSetup? writer = await Gate.Value.WriterAsync(CancellationToken.None);
        writer.Should().NotBeNull("Windows 11 x64's libarchive 3.8 writer is measured");
        (await HelperWriterProbe.RoundTripAsync(writer!, CancellationToken.None)).Should().BeTrue();
    }

    public static TheoryData<ArchiveContainerFormat> TarFamily =>
    [
        ArchiveContainerFormat.Tar, ArchiveContainerFormat.TarGz, ArchiveContainerFormat.TarBz2, ArchiveContainerFormat.TarXz,
        ArchiveContainerFormat.TarZst, ArchiveContainerFormat.TarLzma, ArchiveContainerFormat.SevenZip,
    ];

    [HelperWriterTheory("bzip2", "xz", "zstd", "lzma", "7zip")]
    [MemberData(nameof(TarFamily))]
    public async Task CompressAsync_NamesOutsideTheCodePage_ComeBackExact_And7ZipReadsTheArchive(ArchiveContainerFormat format)
    {
        string source = WriteTree();
        string destination = Path.Combine(_temp.Path, "out");
        TarSandboxedService sut = HelperService();

        ArchiveResult created = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = format, ArchiveName = "a",
        });

        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        string archive = created.CreatedFiles.Should().ContainSingle().Subject;
        Run(SevenZa, "t", archive).Should().Be(0, "7-Zip reads what the helper wrote");
        Directory.GetDirectories(destination, "*", SearchOption.AllDirectories).Should().BeEmpty("the work root is gone");

        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await sut.ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });
        back.Success.Should().BeTrue(string.Join("; ", back.Errors.Select(e => e.Message)));
        // .NET reads tar, tar.gz and tar.zst back (T-F579), and the tar the helper decompressed from
        // tar.bz2, tar.xz and tar.lzma (T-F622), and keeps each name as stored, as ZIP does; libarchive,
        // reading a 7z, composes a name into NFC (T-F466).
        bool byDotNet = format is ArchiveContainerFormat.Tar or ArchiveContainerFormat.TarGz or ArchiveContainerFormat.TarZst
            || (format != ArchiveContainerFormat.SevenZip && HelperFormats.HeadArgumentsFor(ArchiveFormatDetector.Detect(archive), (await Gate.Value.HelperAsync(CancellationToken.None))!.Capabilities) is not null);
        string Landed(string name) => byDotNet ? name : name.Normalize(System.Text.NormalizationForm.FormC);
        string[] files = Directory.GetFiles(extracted, "*", SearchOption.AllDirectories);
        files.Select(Path.GetFileName).Should().BeEquivalentTo(OutsideNames.Select(Landed));
        foreach (string name in OutsideNames)
        {
            string file = Path.Combine(extracted, "src", OutsideFolder, Landed(name));
            File.ReadAllBytes(file).Should().Equal(Content(name));
        }
        if (format == ArchiveContainerFormat.Tar)
        {
            byte[] stored = File.ReadAllBytes(archive);
            foreach (string name in OutsideNames)
                stored.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(OutsideFolder + "/" + name)).Should().BeGreaterThanOrEqualTo(0, name);
        }
    }

    [HelperWriterFact]
    public async Task CompressAsync_OneFileToGzip_NameOutsideTheCodePage_IsCompressed()
    {
        string file = Path.Combine(_temp.Path, OutsideNames[0]);
        File.WriteAllBytes(file, Content(OutsideNames[0]));

        ArchiveResult created = await HelperService().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [file], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.GZip,
        });

        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        await using FileStream gz = File.OpenRead(created.CreatedFiles.Single());
        await using var inflated = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        await inflated.CopyToAsync(bytes);
        bytes.ToArray().Should().Equal(Content(OutsideNames[0]));
    }

    // T-F618: the helper's job holds the creation's own bound. xz 9 needs about 676 MiB on one thread
    // (measured): a creation held to the least bound (the writer's job 256 MiB) fails, naming that
    // limit, and leaves nothing; the default bound (768 MiB for the writer) writes it.
    [HelperWriterTheory("xz")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompressAsync_XzSmallest_TheWritersJobHoldsTheCreationsBound(bool leastBound)
    {
        string file = Path.Combine(_temp.Path, "data.bin");
        File.WriteAllBytes(file, Content("data.bin"));
        string destination = Path.Combine(_temp.Path, "out");

        ArchiveResult created = await HelperService().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [file], DestinationFolder = destination, Format = ArchiveContainerFormat.TarXz,
            CompressionLevel = System.IO.Compression.CompressionLevel.SmallestSize,
            MemoryLimitBytes = leastBound ? MemoryBudget.MinimumCreation : 0,
        });

        if (leastBound)
        {
            created.Success.Should().BeFalse();
            string.Join("; ", created.Errors.Select(e => e.Message)).Should().Contain("memory").And.Contain($"({MemoryBudget.Writer(MemoryBudget.MinimumCreation) >> 20} MB)");
            Directory.GetFileSystemEntries(destination).Should().BeEmpty();
        }
        else
        {
            created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        }
    }

    // The tar.exe that reads archives where the gate does not trust the helper reads the helper's too.
    [HelperWriterFact]
    public async Task CompressAsync_NamesInTheCodePage_TarExeReadsTheHelpersArchive_AtTarExesSize()
    {
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello\n");
        File.WriteAllBytes(Path.Combine(source, "sub", "b.bin"), new byte[70000]);
        var options = new ArchiveOptions { SourcePaths = [source], Format = ArchiveContainerFormat.Tar };

        ArchiveResult byHelper = await HelperService().CompressAsync(options with { DestinationFolder = Path.Combine(_temp.Path, "h") });
        ArchiveResult byTarExe = await new TarSandboxedService(Policy) { InProcessWriting = false }.CompressAsync(options with { DestinationFolder = Path.Combine(_temp.Path, "t") });

        byHelper.Success.Should().BeTrue();
        byTarExe.Success.Should().BeTrue();
        Run(@"C:\Windows\System32\tar.exe", "-tf", byHelper.CreatedFiles.Single()).Should().Be(0);
        new FileInfo(byHelper.CreatedFiles.Single()).Length.Should().Be(new FileInfo(byTarExe.CreatedFiles.Single()).Length);
    }

    [HelperWriterFact("zstd")]
    public async Task CompressAsync_Paused_StopsUntilResumed_OfferingPauseMeanwhile()
    {
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), new byte[3 * 1024 * 1024]);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        var reports = new List<ProgressReport>();

        Task<ArchiveResult> run = HelperService().CompressAsync(
            new ArchiveOptions { SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.TarZst, Pause = gate },
            new SynchronousProgress(r => { lock (reports) reports.Add(r); }));
        await WaitForWaiterAsync(gate);

        run.IsCompleted.Should().BeFalse();
        Directory.GetFiles(destination, "*.tar.zst").Should().BeEmpty("nothing is committed while paused");
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        lock (reports)
        {
            reports.Should().Contain(r => r.CanPause);
            reports.Where(r => r.Percent == 100).Should().NotContain(r => r.CanPause);
        }
    }

    // What tar.exe's path stages, junctions or refuses, the helper's path names itself.
    [HelperWriterFact("xz")]
    public async Task CompressAsync_TwoSourcesOneName_AFilter_AnEmptyFolder_AHardLinkPair()
    {
        string first = Path.Combine(_temp.Path, "one", "same");
        string second = Path.Combine(_temp.Path, "two", "same");
        Directory.CreateDirectory(Path.Combine(first, "empty"));
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(first, "a.txt"), "first");
        File.WriteAllText(Path.Combine(first, "skip.log"), "left out");
        File.WriteAllText(Path.Combine(second, "a.txt"), "second");
        HardLink.Create(Path.Combine(second, "b.txt"), Path.Combine(second, "a.txt"));
        TarSandboxedService sut = HelperService();

        ArchiveResult created = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [first, second], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.TarXz,
            ArchiveName = "a", EntryFilter = (name, _) => !name.EndsWith(".log", StringComparison.Ordinal),
        });

        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        string extracted = Path.Combine(_temp.Path, "x");
        (await sut.ExtractAsync(new ExtractOptions { ArchivePaths = [created.CreatedFiles.Single()], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder }))
            .Success.Should().BeTrue();
        string[] tops = [.. Directory.GetDirectories(extracted).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
        tops.Should().HaveCount(2).And.Contain("same");
        string renamed = tops.Single(t => t != "same");
        renamed.Should().StartWith("same");
        File.ReadAllText(Path.Combine(extracted, "same", "a.txt")).Should().Be("first");
        File.Exists(Path.Combine(extracted, "same", "skip.log")).Should().BeFalse();
        Directory.Exists(Path.Combine(extracted, "same", "empty")).Should().BeTrue();
        File.ReadAllText(Path.Combine(extracted, renamed, "a.txt")).Should().Be("second");
        File.ReadAllText(Path.Combine(extracted, renamed, "b.txt")).Should().Be("second", "a hard-link pair is two files, as in ZIP");
    }

    // The walk gives what it leaves out of a folder (here the run's own work root) before the folder:
    // the root is known by its path, not by coming first (found by the forced run, T-F576).
    [HelperWriterFact]
    public async Task CompressAsync_DestinationInsideTheSource_PacksOnlyTheUsersFiles_UnderTheSourcesName()
    {
        string folder = Path.Combine(_temp.Path, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "sub", "b.txt"), "b");

        ArchiveResult result = await HelperService().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder], DestinationFolder = folder, ArchiveName = "out", Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        string archive = result.CreatedFiles.Should().ContainSingle().Subject;
        TarList(archive).Should().BeEquivalentTo("folder/", "folder/a.txt", "folder/sub/", "folder/sub/b.txt");
    }

    // T-F390, as on tar.exe's path: a source gone between the walk and the start is named, and no
    // archive is written.
    [HelperWriterFact]
    public async Task CompressAsync_SourceRemovedJustBeforeTheHelperStarts_IsNamed_AndNothingIsWritten()
    {
        string vanishing = Path.Combine(_temp.Path, "folder");
        Directory.CreateDirectory(vanishing);
        File.WriteAllText(Path.Combine(vanishing, "inner.txt"), "i");
        string staying = Path.Combine(_temp.Path, "staying.txt");
        File.WriteAllText(staying, "s");
        string destination = Path.Combine(_temp.Path, "out");
        var sut = new TarSandboxedService(Policy, () => Task.FromResult(new TarCapabilities()),
            beforeCreationLaunch: () => Directory.Delete(vanishing, recursive: true))
        { Writer = await Gate.Value.WriterAsync(CancellationToken.None), InProcessWriting = false };

        ArchiveResult result = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [vanishing, staying], DestinationFolder = destination, ArchiveName = "out", Format = ArchiveContainerFormat.Tar,
        });

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Text!.Code == MessageCode.SourceNotFound && e.SourcePath == vanishing);
        Directory.GetFileSystemEntries(destination).Should().BeEmpty();
    }

    // T-F342: the 7z writer's copy of the archive is spooled beside the destination, never in the
    // sandbox profile's own temporary folder on the system drive (where GetTempPathW points inside an
    // AppContainer, whatever TMP says); after a cancel neither place keeps anything.
    [HelperWriterFact("7zip", "xz")]
    public async Task CompressAsync_SevenZip_SpoolsBesideTheDestination_AndACancelLeavesNothing()
    {
        string big = Path.Combine(_temp.Path, "big.bin");
        byte[] data = new byte[48 * 1024 * 1024];
        new Random(5).NextBytes(data);
        File.WriteAllBytes(big, data);
        string destination = Path.Combine(_temp.Path, "out");
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        string[] profilesBefore = Directory.GetDirectories(packages, "pakko.tar.*");
        using var cancellation = new CancellationTokenSource();
        bool besideDestination = false;
        bool inProfile = false;
        var watcher = Task.Run(async () =>
        {
            for (int i = 0; i < 600 && !besideDestination; i++)
            {
                await Task.Delay(25);
                try
                {
                    besideDestination = Directory.Exists(destination)
                        && Directory.EnumerateFiles(destination, "libarchive_*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Any();
                    inProfile |= Directory.GetDirectories(packages, "pakko.tar.*").Except(profilesBefore)
                        .Any(p => Directory.Exists(Path.Combine(p, "AC", "Temp"))
                            && !new DirectoryInfo(Path.Combine(p, "AC", "Temp")).Attributes.HasFlag(FileAttributes.ReparsePoint)
                            && Directory.EnumerateFiles(Path.Combine(p, "AC", "Temp"), "libarchive_*").Any());
                }
                catch (IOException) { /* a folder being created or removed */ }
                catch (UnauthorizedAccessException) { /* same */ }
            }
            await cancellation.CancelAsync();
        });

        // One thread: libarchive's 7z writer and its spool; on more, Pakko writes the 7z (T-F616).
        Func<Task> act = () => HelperService().CompressAsync(
            new ArchiveOptions { SourcePaths = [big], DestinationFolder = destination, ArchiveName = "out", Format = ArchiveContainerFormat.SevenZip, MaxThreads = 1 },
            progress: null, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await watcher;
        besideDestination.Should().BeTrue("the spool is in the destination's work root");
        inProfile.Should().BeFalse("never on the system drive's profile folder");
        Directory.GetFileSystemEntries(destination).Should().BeEmpty();
        Directory.GetDirectories(packages, "pakko.tar.*").Except(profilesBefore).Should().BeEmpty("the scope's profile is gone, its link first");
    }

    private static string[] TarList(string archive)
    {
        var start = new ProcessStartInfo(@"C:\Windows\System32\tar.exe") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-tf");
        start.ArgumentList.Add(archive);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // --- Error path ---

    [HelperWriterFact("7zip", "xz")]
    public async Task CompressAsync_CancelledWhilePaused_LeavesNothingAndReleasesTheSources()
    {
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(source);
        string big = Path.Combine(source, "big.bin");
        File.WriteAllBytes(big, new byte[3 * 1024 * 1024]);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task<ArchiveResult> run = HelperService().CompressAsync(
            new ArchiveOptions { SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.SevenZip, Pause = gate },
            progress: null, cts.Token);
        await WaitForWaiterAsync(gate);
        await cts.CancelAsync();

        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
        File.Delete(big); // throws if the source were still held
        Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [HelperWriterFact]
    public async Task CompressAsync_AFileThatGrowsWhileFed_FailsTheArchive()
    {
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(source);
        string big = Path.Combine(source, "big.bin");
        File.WriteAllBytes(big, new byte[3 * 1024 * 1024]);
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = HelperService().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.Tar, Pause = gate,
            ReadFilesOpenForWriting = true,
        });
        await WaitForWaiterAsync(gate);
        await using (var append = new FileStream(big, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            append.Write(new byte[10]);
        gate.Resume();
        ArchiveResult result = await run;

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("changed while it was being archived");
        Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // T-F21: a file that cannot be opened is one error; the rest is archived.
    [HelperWriterFact]
    public async Task CompressAsync_ALockedFile_IsOneError_TheRestIsArchived()
    {
        string source = WriteTree();
        string locked = Path.Combine(source, OutsideFolder, OutsideNames[1]);

        ArchiveResult result;
        await using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await HelperService().CompressAsync(new ArchiveOptions
            {
                SourcePaths = [source], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = ArchiveContainerFormat.TarGz,
            });
        }

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(locked);
        string archive = result.CreatedFiles.Should().ContainSingle().Subject;
        Run(SevenZa, "t", archive).Should().Be(0);
    }

    // Where the gate does not trust the writer (Windows 10's 3.5.2, ARM64, a failed round trip),
    // tar.exe creates, and a name outside the code page is refused as before T-F576. tar.xz: .NET writes
    // tar.zst everywhere (T-F625) and keeps the name.
    [SkipIfFormatUnsupported("xz")]
    public async Task CompressAsync_WriterNotTrusted_ANameOutsideTheCodePage_IsRefusedByTarExesPath()
    {
        if (TarCodePage.IsUtf8Ansi)
            return; // a UTF-8 ANSI page holds every name; tar.exe takes them
        string source = WriteTree();
        string destination = Path.Combine(_temp.Path, "out");
        var gate = new ArchiveintGate(Policy, ArchiveHelperBuild.ExePath, writerProbe: (_, _) => Task.FromResult(false));

        ArchiveResult result = await new TarSandboxedService(Policy, gate).CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.TarXz,
        });

        (await gate.WriterAsync(CancellationToken.None)).Should().BeNull();
        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("code page");
    }

    // T-F411: -sse - a file that cannot be opened fails the archive; one it would replace stays. The
    // helper's path committed the rest before T-F579 moved the decision into the feed's one owner.
    [HelperWriterFact]
    public async Task CompressAsync_StopOnUnreadableSource_ALockedFile_LeavesTheOldArchive()
    {
        string folder = Path.Combine(_temp.Path, "locked");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");
        string destination = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destination);
        string old = Path.Combine(destination, "a.tar.xz");
        File.WriteAllText(old, "OLD");
        ArchiveResult result;
        using (new FileStream(Path.Combine(folder, "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await HelperService().CompressAsync(new ArchiveOptions
            {
                SourcePaths = [folder], DestinationFolder = destination, Format = ArchiveContainerFormat.TarXz, ArchiveName = "a",
                StopOnUnreadableSource = true, OnConflict = ConflictBehavior.Overwrite,
            });
        }

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        File.ReadAllText(old).Should().Be("OLD");
        Directory.GetFileSystemEntries(destination).Should().Equal(old);
    }

    // --- Misuse ---

    [HelperWriterFact]
    public async Task CompressAsync_APassword_IsRefusedBeforeAnythingIsWritten()
    {
        string source = WriteTree();
        string destination = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await HelperService().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.SevenZip,
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = "secret" }),
        });

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        Directory.Exists(destination).Should().BeFalse();
    }

    private static async Task WaitForWaiterAsync(PauseGate gate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (gate.WaitingCount < 1)
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, deadline.Token);
        }
    }
}

/// <summary>T-F576: a test that needs the archive helper's writer, which the real gate trusts only on a
/// measured libarchive (3.8 on x64) after its round trip; skipped elsewhere (Windows 10, ARM64). The
/// writers named ("xz", "zstd", "7zip"...) must be in its probe too: windows-2022's libarchive is zlib only.</summary>
public sealed class HelperWriterFactAttribute : FactAttribute
{
    public HelperWriterFactAttribute(params string[] writers) => Skip = HelperWriterAvailability.SkipReason(writers);
}

/// <summary>A theory that needs the archive helper's writer; see <see cref="HelperWriterFactAttribute"/>.</summary>
public sealed class HelperWriterTheoryAttribute : TheoryAttribute
{
    public HelperWriterTheoryAttribute(params string[] writers) => Skip = HelperWriterAvailability.SkipReason(writers);
}

internal static class HelperWriterAvailability
{
    private static readonly Lazy<(string? Reason, IReadOnlyDictionary<string, int?>? Capabilities)> Writer = new(() =>
    {
        if (!File.Exists(@"C:\Windows\System32\tar.exe"))
            return ("tar.exe not present", null);
        return HelperBackend.Gate.WriterAsync(CancellationToken.None).GetAwaiter().GetResult() is { } setup
            ? (null, setup.Capabilities)
            : ("the gate does not trust the archive helper's writer on this system", null);
    });

    public static string? SkipReason(IReadOnlyList<string> writers)
    {
        (string? reason, IReadOnlyDictionary<string, int?>? capabilities) = Writer.Value;
        if (reason is not null)
            return reason;
        string[] missing = [.. writers.Where(w => !capabilities!.TryGetValue("w-" + w, out int? rc) || rc != 0)];
        return missing.Length == 0 ? null : "the archive helper does not write " + string.Join(", ", missing) + " here";
    }
}

/// <summary>T-F576: the process's gate over the built helper, as the App and the Shell have one: a
/// service made with it creates through the helper where the gate trusts the writer, else tar.exe.</summary>
internal static class HelperBackend
{
    public static ArchiveintGate Gate { get; } = new(new GroupPolicyOptions(), ArchiveHelperBuild.ExePath);
}
