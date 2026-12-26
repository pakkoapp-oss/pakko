using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Antivirus;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F470: list, extract, test and the antivirus scan through ISandboxedArchiveReader under both
/// backends - tar.exe, and the archive helper over archiveint.dll - on the same archives; then
/// what only the helper does (exact names, every same-named copy) and what it refuses.
/// T-F579: the table every reader must pass (<see cref="AllBackends"/>) runs on .NET's in-process
/// reader too, which must be the one that read (<see cref="ShouldBeReadByAsync"/>).
/// </summary>
[Collection("TarSandbox")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class HelperReaderTests : IDisposable
{
    public const string TarExe = "tar.exe";
    public const string Helper = "helper";
    public const string DotNet = "dotnet";

    public static TheoryData<string> Backends => [TarExe, Helper];

    // T-F579: what every reader of tar does alike, .NET's in-process reader included.
    public static TheoryData<string> AllBackends => [TarExe, Helper, DotNet];

    private static readonly Lazy<HelperSetup> Setup = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static HelperSetup SharedSetup => Setup.Value;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // --- Both backends: happy path ---

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_GivesEveryFileAndFolder_WithItsContent(string backend)
    {
        string archive = Tar(("top/a.txt", "A"), ("top/sub/", null), ("top/b.txt", "BB"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        result.SkippedFiles.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["top/a.txt"] = "A", ["top/b.txt"] = "BB" });
        Directory.Exists(Path.Combine(dest, "top", "sub")).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_ASelectedFolder_GivesOnlyIt(string backend)
    {
        string archive = Tar(("a/x.txt", "X"), ("b/y.txt", "Y"), ("b/z/w.txt", "W"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive, selected: ["b"]);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["b/y.txt"] = "Y", ["b/z/w.txt"] = "W" });
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AFilter_DropsWhatItDoesNotPass(string backend)
    {
        string archive = Tar(("keep.txt", "K"), ("drop.log", "D"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive, filter: (name, _) => name.EndsWith(".txt", StringComparison.Ordinal));

        result.Errors.Should().BeEmpty();
        Tree(dest).Keys.Should().BeEquivalentTo(["keep.txt"]);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AGzipTar(string backend)
    {
        string archive = Gzip(Tar(("a.txt", "A"), ("b.txt", "B")));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        Tree(dest).Keys.Should().BeEquivalentTo(["a.txt", "b.txt"]);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_KeepsTheFolderEntrysTime(string backend)
    {
        string archive = Path.Combine(_temp.Path, "times.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "d/", TypeFlag = '5', ModifiedUnixSeconds = 1_000_000_000 },
            new TarBuilder.Entry { Name = "d/a.txt", Content = "A"u8.ToArray(), ModifiedUnixSeconds = 1_100_000_000 },
            new TarBuilder.Entry { Name = "e.txt", Content = "E"u8.ToArray(), ModifiedUnixSeconds = 1_100_000_000 },
        ]);

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        Directory.GetLastWriteTimeUtc(Path.Combine(dest, "d")).Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_000_000_000).UtcDateTime);
        File.GetLastWriteTimeUtc(Path.Combine(dest, "e.txt")).Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_100_000_000).UtcDateTime);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task List_GivesNamesSizesAndFolders(string backend)
    {
        string archive = Tar(("d/", null), ("d/a.txt", "AAA"));

        await ShouldBeReadByAsync(backend, archive);
        ArchiveListResult list = await Service(backend).ListEntriesAsync(archive);

        list.Success.Should().BeTrue();
        list.Entries.Select(e => (e.Path, e.Size, e.IsDirectory)).Should().BeEquivalentTo([("d", 0L, true), ("d/a.txt", 3L, false)]);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Test_ASoundArchivePasses_ACutOneFails(string backend)
    {
        string sound = Tar(("a.txt", new string('x', 5000)));
        string cut = Path.Combine(_temp.Path, "cut.tar");
        File.WriteAllBytes(cut, File.ReadAllBytes(sound)[..2048]);
        await ShouldBeReadByAsync(backend, sound);

        ArchiveResult good = await Service(backend).TestAsync([sound]);
        ArchiveResult bad = await Service(backend).TestAsync([cut]);

        good.Errors.Should().BeEmpty();
        bad.Errors.Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task AntivirusScan_NamesAFindingByItsEntry(string backend)
    {
        string archive = Tar(("dir/clean.txt", "clean"), ("dir/bad.txt", "EVIL"));
        await ShouldBeReadByAsync(backend, archive);
        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };

        ThreatScanResult result = await Antivirus(backend, scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archive] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle(f => f.Verdict == ThreatVerdict.ThreatDetected).Which.EntryPath.Should().Be("dir/bad.txt");
        scanner.ScannedContentNames.Should().BeEquivalentTo(["dir/clean.txt", "dir/bad.txt"]);
    }

    // --- Both backends: security & boundary ---

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_ATraversalName_IsRefused_AndNothingLands(string backend)
    {
        string archive = Tar(("ok.txt", "O"), ("../evil.txt", "E"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().NotBeEmpty();
        File.Exists(Path.Combine(_temp.Path, "evil.txt")).Should().BeFalse();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_ASymlink_IsRefused(string backend)
    {
        string archive = Path.Combine(_temp.Path, "link.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = "A"u8.ToArray() },
            new TarBuilder.Entry { Name = "l", TypeFlag = '2', LinkName = "a.txt" },
        ]);

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, _) = await ExtractAsync(backend, archive);

        result.Errors.Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AShortNameAliasOfAnother_IsRefused(string backend)
    {
        string archive = Tar(("longfilename.txt", "L"), ("LONGFI~1.TXT", "S"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, _) = await ExtractAsync(backend, archive);

        result.Errors.Should().NotBeEmpty();
    }

    // A name stored as raw bytes in no charset, not UTF-8: read in the page tar.exe reads such names
    // in (libarchive's OEM page), by both backends alike - the helper after its UTF-8 listing failed.
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task List_ARawNameNotUtf8_ReadsInTheRawNamePage(string backend)
    {
        byte[] raw = [0xE0, 0xE1, 0xE2, 0xE3, (byte)'.', (byte)'t', (byte)'x', (byte)'t'];
        string archive = Path.Combine(_temp.Path, "raw.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "x", NameBytes = raw, Content = "R"u8.ToArray() }]);
        string expected = new Archiver.Core.Text.TextBoundary(TarCodePage.RawNameOem).Strict.GetString(raw);
        // tar.exe prints names in the ANSI page: one that page cannot hold lists by best fit there.
        if (backend == TarExe && !RoundTripsThroughAnsi(expected))
            return;

        ArchiveListResult list = await Service(backend).ListEntriesAsync(archive);

        list.Success.Should().BeTrue();
        list.Entries.Select(e => e.Path).Should().Equal(expected);
    }

    // T-F540: a streamed listing passes each entry once, in archive order, as the list has them.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task ListStreamed_PassesEachEntryOnce_AsTheListHasThem(string backend)
    {
        string archive = Tar(("d/", null), ("d/a.txt", "AAA"), ("b.txt", "B"));
        await ShouldBeReadByAsync(backend, archive);
        var passed = new List<ArchiveEntryInfo>();

        ArchiveListSummary summary = await Service(backend).ListEntriesAsync(archive, passed.Add);

        summary.Success.Should().BeTrue(summary.ErrorMessage);
        summary.Count.Should().Be(3);
        passed.Should().Equal((await Service(backend).ListEntriesAsync(archive)).Entries);
    }

    // T-F540: the helper settles a raw name's page before it passes anything on - the entries its
    // UTF-8 listing read before the name it could not are not passed twice.
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task ListStreamed_ARawNameNotUtf8_PassesEachEntryOnce(string backend)
    {
        byte[] raw = [0xE0, 0xE1, 0xE2, 0xE3, (byte)'.', (byte)'t', (byte)'x', (byte)'t'];
        string archive = Path.Combine(_temp.Path, "raw2.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = "A"u8.ToArray() },
            new TarBuilder.Entry { Name = "x", NameBytes = raw, Content = "R"u8.ToArray() },
        ]);
        string expected = new Archiver.Core.Text.TextBoundary(TarCodePage.RawNameOem).Strict.GetString(raw);
        if (backend == TarExe && !RoundTripsThroughAnsi(expected))
            return;
        var passed = new List<string>();

        ArchiveListSummary summary = await Service(backend).ListEntriesAsync(archive, e => passed.Add(e.Path));

        summary.Success.Should().BeTrue(summary.ErrorMessage);
        passed.Should().Equal("a.txt", expected);
    }

    // T-F540: what the caller's callback throws reaches the caller as it was thrown, not as an
    // archive that cannot be read; the reader stops.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task ListStreamed_ACallbackThatThrows_ItsExceptionReachesTheCaller(string backend)
    {
        string archive = Tar(("a.txt", "A"), ("b.txt", "B"));
        await ShouldBeReadByAsync(backend, archive);
        var closed = new IOException("the pipe is being closed");
        int calls = 0;

        Func<Task> list = () => Service(backend).ListEntriesAsync(archive, _ =>
        {
            calls++;
            throw closed;
        });

        (await list.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(closed);
        calls.Should().Be(1);
        (await Service(backend).ListEntriesAsync(archive)).Success.Should().BeTrue("the archive is still listed after");
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task ListStreamed_CancelledMidway_ThrowsCancellation(string backend)
    {
        string archive = Tar(("a.txt", "A"), ("b.txt", "B"), ("c.txt", "C"));
        await ShouldBeReadByAsync(backend, archive);
        using var cancel = new CancellationTokenSource();
        int calls = 0;

        Func<Task> list = () => Service(backend).ListEntriesAsync(archive, _ =>
        {
            calls++;
            cancel.Cancel();
        }, cancel.Token);

        await list.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
    }

    // --- The readers by index (the helper; .NET, T-F579) ---

    public static TheoryData<string> IndexReaders => [Helper, DotNet];

    [Theory]
    [MemberData(nameof(IndexReaders))]
    public async Task Helper_NamesOutsideTheAnsiPage_LandExactly(string backend)
    {
        string[] names = ["日本語.txt", "Ελληνικά.txt", "עברית.txt", "emoji-\U0001F600.txt"];
        string archive = Tar([.. names.Select(n => (n, (string?)n))]);

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(names.ToDictionary(n => n, n => n));
    }

    [Theory]
    [InlineData(Helper, ConflictBehavior.Rename, "dup.txt=first", "dup (1).txt=second")]
    [InlineData(Helper, ConflictBehavior.Overwrite, "dup.txt=second")]
    [InlineData(Helper, ConflictBehavior.Skip, "dup.txt=first")]
    [InlineData(DotNet, ConflictBehavior.Rename, "dup.txt=first", "dup (1).txt=second")]
    [InlineData(DotNet, ConflictBehavior.Overwrite, "dup.txt=second")]
    [InlineData(DotNet, ConflictBehavior.Skip, "dup.txt=first")]
    public async Task Helper_SameNamedCopies_EachMeetTheConflictRule_InArchiveOrder(string backend, ConflictBehavior rule, params string[] expected)
    {
        string archive = Tar(("dup.txt", "first"), ("dup.txt", "second"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive, onConflict: rule);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(expected.Select(e => e.Split('=')).ToDictionary(p => p[0], p => p[1]));
    }

    // T-F620: libarchive puts every name it reads in NFC, so two names that differ only in their
    // Unicode form meet; neither file may replace the other. .NET keeps both names as they are.
    [Theory]
    [InlineData(Helper, "\u00e9.txt=decomposed", "\u00e9 (1).txt=composed")]
    [InlineData(DotNet, "e\u0301.txt=decomposed", "\u00e9.txt=composed")]
    public async Task Extract_NamesThatDifferOnlyInUnicodeForm_KeepBothFiles(string backend, params string[] expected)
    {
        string archive = Tar(("e\u0301.txt", "decomposed"), ("\u00e9.txt", "composed"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive, onConflict: ConflictBehavior.Overwrite);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(expected.Select(e => e.Split('=')).ToDictionary(p => p[0], p => p[1]));
    }

    // T-F620 (closing review): only a name that repeats in one archive is kept apart. The same
    // composed name in two archives of one extraction follows Overwrite, as an ASCII name does.
    [Theory]
    [InlineData(Helper)]
    [InlineData(DotNet)]
    public async Task Extract_AComposedNameInTwoArchives_FollowsOverwrite(string backend)
    {
        string first = Tar(("\u041a\u0438\u0457\u0432/\u0439.txt", "first"));
        string second = Tar(("\u041a\u0438\u0457\u0432/\u0439.txt", "second"));
        await ShouldBeReadByAsync(backend, first);
        string dest = Path.Combine(_temp.Path, "dest-two");

        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [first, second],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Overwrite,
        });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["\u041a\u0438\u0457\u0432/\u0439.txt"] = "second" });
    }

    [Theory]
    [MemberData(nameof(IndexReaders))]
    public async Task Helper_ATrailingDot_IsTrimmed_AndDoesNotReplaceTheFileItLandsOn(string backend)
    {
        string archive = Tar(("a.txt", "plain"), ("a.txt.", "dotted"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive, onConflict: ConflictBehavior.Overwrite);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["a.txt"] = "plain", ["a (1).txt"] = "dotted" });
    }

    // T-F420 review: a trimmed name does not name the file already at the destination it lands on.
    [Theory]
    [MemberData(nameof(IndexReaders))]
    public async Task Helper_ATrailingDot_DoesNotReplaceAFileAlreadyThere(string backend)
    {
        string archive = Tar(("a.txt.", "dotted"));
        await ShouldBeReadByAsync(backend, archive);
        string dest = Path.Combine(_temp.Path, "dest-existing");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "mine");

        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Overwrite,
        });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["a.txt"] = "mine", ["a (1).txt"] = "dotted" });
    }

    // T-F575: a folder entry is claimed before any file is placed, so a numbered name passes it.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_ARenamedFile_PassesAnEmptyFolderEntryOfThatName(string backend)
    {
        string archive = Tar(("x (1)/", null), ("x", "new"));
        await ShouldBeReadByAsync(backend, archive);
        string dest = Path.Combine(_temp.Path, "dest-folder-entry");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "x"), "mine");

        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Rename,
        });

        result.Errors.Should().BeEmpty();
        result.SkippedFiles.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["x"] = "mine", ["x (2)"] = "new" });
        Directory.Exists(Path.Combine(dest, "x (1)")).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(IndexReaders))]
    public async Task Helper_ContentIsByteExact(string backend)
    {
        byte[] data = RandomNumberGenerator.GetBytes(300_000);
        string archive = Path.Combine(_temp.Path, "bytes-" + backend + ".tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "r.bin", Content = data }]);

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        SHA256.HashData(File.ReadAllBytes(Path.Combine(dest, "r.bin"))).Should().Equal(SHA256.HashData(data));
    }

    [Fact]
    public async Task Helper_AnExtractionGoesThroughTheHelper_AndAZipInAGzipThroughTarExe()
    {
        string tar = Gzip(Tar(("a.txt", "A")));
        string zipInGzip = Path.Combine(_temp.Path, "z.gz");
        string zip = Path.Combine(_temp.Path, "inner.zip");
        using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            z.CreateEntry("a.txt");
        File.Move(Gzip(zip), zipInGzip);

        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(tar, false, new ReaderChoice(null, null, Setup.Value), CancellationToken.None))
            reader.Should().BeOfType<HelperReader>();
        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(zipInGzip, false, new ReaderChoice(null, null, Setup.Value), CancellationToken.None))
            reader.Should().BeOfType<TarExeReader>();
    }

    [Fact]
    public void HelperFormats_MapsEachFormat_AndRefusesWhatTheHelperLacks()
    {
        IReadOnlyDictionary<string, int?> all = Setup.Value.Capabilities;
        HelperFormats.ArgumentsFor(ArchiveFormat.Tar, all).Should().Equal("--format", "tar");
        HelperFormats.ArgumentsFor(ArchiveFormat.Rar, all).Should().Equal("--format", "rar,rar5");
        HelperFormats.ArgumentsFor(ArchiveFormat.GZip, all).Should().Equal("--format", "tar,cpio", "--filter", "gzip");
        // T-F576 stage C: ISO 9660 and ar through the helper, their names by the C runtime's locale.
        HelperFormats.ArgumentsFor(ArchiveFormat.Iso, all).Should().Equal("--format", "iso9660");
        HelperFormats.ArgumentsFor(ArchiveFormat.Ar, all).Should().Equal("--format", "ar");
        HelperFormats.NamesSetBy(["--format", "iso9660"]).Should().Be(HelperFormats.NameSetting.Locale);
        HelperFormats.NamesSetBy(["--format", "raw", "--filter", "xz"]).Should().Be(HelperFormats.NameSetting.None);
        foreach (ArchiveFormat refused in new[] { ArchiveFormat.Udf, ArchiveFormat.Zip, ArchiveFormat.Unknown })
            HelperFormats.ArgumentsFor(refused, all).Should().BeNull();
        HelperFormats.RawArgumentsFor(ArchiveFormat.Compress, all).Should().BeNull("a .Z carries no checksum");
        HelperFormats.RawArgumentsFor(ArchiveFormat.Lzma, all).Should().BeNull("nor does an LZMA stream");

        var noXz = all.ToDictionary(p => p.Key, p => p.Key == "xz" ? -20 : p.Value);
        HelperFormats.ArgumentsFor(ArchiveFormat.Xz, noXz).Should().BeNull();
        HelperFormats.NamesSetBy(["--format", "7zip"]).Should().Be(HelperFormats.NameSetting.None);
        HelperFormats.NamesSetBy(["--format", "rar,rar5"]).Should().Be(HelperFormats.NameSetting.HeaderCharset);
    }

    // --- Error path: a helper's output that disagrees with itself fails closed ---

    [Fact]
    public void Checks_ASecondListingThatDiffers_ASelectionNotRead_OrAWrongSize_Fail()
    {
        ArchiveHelperOutput first = Listed("E 0 32768 3 - 0 0 0 0061 -", "E 1 32768 2 - 0 0 0 0062 -");
        (long, long)[] both = [(0, 3), (1, 2)];
        byte[] digest = first.ListingDigest.ToArray();

        HelperReader.EnsureListingAndReadsAgree(digest, first.EntryCount, both, Run("E 0 32768 3 - 0 0 0 0061 -", "K 0 3", "E 1 32768 2 - 0 0 0 0062 -", "K 1 2"));

        Action renamed = () => HelperReader.EnsureListingAndReadsAgree(digest, first.EntryCount, both,
            Run("E 0 32768 3 - 0 0 0 0063 -", "K 0 3", "E 1 32768 2 - 0 0 0 0062 -", "K 1 2"));
        // T-F542: the digest stands for the listing; one entry more past the first's is a different listing.
        Action oneMore = () => HelperReader.EnsureListingAndReadsAgree(digest, first.EntryCount, both,
            Run("E 0 32768 3 - 0 0 0 0061 -", "K 0 3", "E 1 32768 2 - 0 0 0 0062 -", "K 1 2", "E 2 32768 1 - 0 0 0 0063 -"));
        Action oneMissing = () => HelperReader.EnsureListingAndReadsAgree(digest, first.EntryCount, both,
            Run("E 0 32768 3 - 0 0 0 0061 -", "K 0 3", "E 1 32768 2 - 0 0 0 0062 -"));
        Action shortRead = () => HelperReader.EnsureListingAndReadsAgree(digest, first.EntryCount, both,
            Run("E 0 32768 3 - 0 0 0 0061 -", "K 0 2", "E 1 32768 2 - 0 0 0 0062 -", "K 1 2"));
        renamed.Should().Throw<ArchiveHelperProtocolException>().WithMessage("*second listing*");
        oneMore.Should().Throw<ArchiveHelperProtocolException>().WithMessage("*second listing*");
        oneMissing.Should().Throw<ArchiveHelperProtocolException>().WithMessage("*not the selection*");
        shortRead.Should().Throw<ArchiveHelperProtocolException>().WithMessage("*declared size*");
    }

    // Batch 5i's reviewer: the rename's NT path was built from "\??\C:\..." as "\??\\??\C:\...", so
    // every file of a tar extracted to such a destination failed; each spelling lands on the file.
    [Theory]
    [InlineData(@"\??\")]
    [InlineData(@"\\?\")]
    [InlineData("")]
    public void TakeOut_ADestinationInEachSpelling_LandsOnTheFile(string prefix)
    {
        string file = Path.Combine(_temp.Path, "staged");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(file, "a");

        QuarantineFiles.TakeOut(file, prefix + dest).Should().BeTrue();

        File.ReadAllText(dest).Should().Be("a");
    }

    // A named stream would move out with its file, unseen by the scan; a hard link would make two
    // destinations share one file's data. Refused, and the file stays where it was.
    [Fact]
    public void TakeOut_ANamedStreamOrAHardLink_IsFalse_NothingMoves()
    {
        string zero = Path.Combine(_temp.Path, "0");
        string one = Path.Combine(_temp.Path, "1");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(zero, "a");
        File.WriteAllText(one, "b");
        File.WriteAllText(one + ":hidden", "payload");

        QuarantineFiles.TakeOut(one, dest).Should().BeFalse("a named stream");
        File.Exists(dest).Should().BeFalse();
        File.Exists(one).Should().BeTrue();

        File.Delete(one);
        RunCmd("mklink", "/H", one, zero);
        File.ReadAllText(one).Should().Be("a", "the link was made");
        QuarantineFiles.TakeOut(one, dest).Should().BeFalse("a second name");
        QuarantineFiles.TakeOut(zero, dest).Should().BeFalse("a second name");
        File.Exists(dest).Should().BeFalse();
    }

    [Fact]
    public void TakeOut_AnEmptyFile_Moves()
    {
        string empty = Path.Combine(_temp.Path, "0");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllBytes(empty, []);

        QuarantineFiles.TakeOut(empty, dest).Should().BeTrue();

        File.Exists(empty).Should().BeFalse();
        File.ReadAllBytes(dest).Should().BeEmpty();
    }

    // As File.Move(overwrite: true) did: what is at the destination is replaced.
    [Fact]
    public void TakeOut_OverAnExistingFile_ReplacesIt()
    {
        string file = Path.Combine(_temp.Path, "0");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(file, "new");
        File.WriteAllText(dest, "old");

        QuarantineFiles.TakeOut(file, dest).Should().BeTrue();

        File.ReadAllText(dest).Should().Be("new");
    }

    // tar.exe writes "a.txt." as it is (T-F460); the move takes that file, not a twin "a.txt".
    [Fact]
    public void TakeOut_ANameWindowsTrims_TakesThatFile()
    {
        string twin = Path.Combine(_temp.Path, "a.txt");
        string trimmed = twin + ".";
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(twin, "twin");
        File.WriteAllText(@"\\?\" + trimmed, "trimmed");

        QuarantineFiles.TakeOut(trimmed, dest).Should().BeTrue();

        File.ReadAllText(dest).Should().Be("trimmed");
        File.ReadAllText(twin).Should().Be("twin");
    }

    // A handle that may write, opened before the sandbox lost the folder, would outlive the checks:
    // the file cannot be opened past it, and is not moved.
    [Fact]
    public void TakeOut_AFileAnotherHandleMayWrite_Throws_NothingMoves()
    {
        string file = Path.Combine(_temp.Path, "0");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(file, "a");
        using var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        Action takeOut = () => QuarantineFiles.TakeOut(file, dest);

        takeOut.Should().Throw<IOException>();
        File.Exists(dest).Should().BeFalse();
    }

    // A reader that shares everything (an on-access scanner) does not stop the move.
    [Fact]
    public void TakeOut_AFileHeldByAReaderSharingAll_Moves()
    {
        string file = Path.Combine(_temp.Path, "0");
        string dest = Path.Combine(_temp.Path, "dest.txt");
        File.WriteAllText(file, "a");
        using var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        QuarantineFiles.TakeOut(file, dest).Should().BeTrue();

        File.ReadAllText(dest).Should().Be("a");
    }

    // The sandbox's entry left on the file itself (its own DACL, not inherited) would let a
    // concurrent sandboxed process open it again.
    [Fact]
    public void TakeOut_AFileThatStillLetsTheSandboxIn_IsFalse_NothingMoves()
    {
        var profile = new AppContainerProfile("Pakko.TarSandbox.Test." + Guid.NewGuid());
        profile.EnsureExists();
        try
        {
            using SafeSidHandle sid = profile.GetSid();
            string file = Path.Combine(_temp.Path, "0");
            string dest = Path.Combine(_temp.Path, "dest.txt");
            File.WriteAllText(file, "a");
            QuarantineAcl.GrantModify(file, sid);

            QuarantineFiles.TakeOut(file, dest).Should().BeFalse();

            File.Exists(dest).Should().BeFalse();
            File.Exists(file).Should().BeTrue();
        }
        finally
        {
            profile.Delete();
        }
    }

    // As File.Move did: the destination is normalized, so a rename and a copy land on one name.
    [Fact]
    public void TakeOut_ADestinationWindowsWouldTrim_LandsOnTheNormalizedName()
    {
        string file = Path.Combine(_temp.Path, "0");
        File.WriteAllText(file, "a");

        QuarantineFiles.TakeOut(file, Path.Combine(_temp.Path, "dest.txt.")).Should().BeTrue();

        File.ReadAllText(Path.Combine(_temp.Path, "dest.txt")).Should().Be("a");
        File.Exists(@"\\?\" + Path.Combine(_temp.Path, "dest.txt.")).Should().BeFalse();
    }

    // T-F474: the copy goes by path (CopyFile); a path that is not the checked handle's file copies nothing.
    [Fact]
    public void CopyOut_APathToAnotherFile_CopiesNothing()
    {
        string held = Path.Combine(_temp.Path, "held");
        string other = Path.Combine(_temp.Path, "other");
        string dest = Path.Combine(_temp.Path, "dest");
        File.WriteAllText(held, "checked");
        File.WriteAllText(other, "planted");
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(held, FileMode.Open, FileAccess.Read, FileShare.Read);

        QuarantineFiles.CopyOut(handle, other, dest, CancellationToken.None).Should().BeFalse();

        File.Exists(dest).Should().BeFalse();
        QuarantineFiles.CopyOut(handle, held, dest, CancellationToken.None).Should().BeTrue();
        File.ReadAllText(dest).Should().Be("checked");
    }

    // Staging sits in the destination's folder, the quarantine under %TEMP% (T-F263): a rename by
    // handle cannot cross volumes, so the file is copied (CopyFile, the path checked against the handle), keeping its time.
    [Fact]
    public void TakeOut_ToAnotherVolume_CopiesWithItsTime()
    {
        string tempRoot = Path.GetPathRoot(Path.GetTempPath())!;
        string? otherRoot = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !string.Equals(d.RootDirectory.FullName, tempRoot, StringComparison.OrdinalIgnoreCase))
            .Select(d => d.RootDirectory.FullName).FirstOrDefault();
        if (otherRoot is null)
            return; // one volume only: nothing to cross
        string folder = Path.Combine(otherRoot, "pakko-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string file = Path.Combine(_temp.Path, "0");
            string dest = Path.Combine(folder, "dest.txt");
            File.WriteAllText(file, "across");
            DateTime written = new(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, written);

            QuarantineFiles.TakeOut(file, dest).Should().BeTrue();

            File.ReadAllText(dest).Should().Be("across");
            File.GetLastWriteTimeUtc(dest).Should().Be(written);
            File.Exists(file).Should().BeFalse();

            // tar.exe makes a 0444 entry read-only: the copied-from file still goes.
            string readOnly = Path.Combine(_temp.Path, "1");
            File.WriteAllText(readOnly, "ro");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            QuarantineFiles.TakeOut(readOnly, Path.Combine(folder, "ro.txt")).Should().BeTrue();
            File.Exists(readOnly).Should().BeFalse();
            File.GetAttributes(Path.Combine(folder, "ro.txt")).Should().HaveFlag(FileAttributes.ReadOnly);
            File.SetAttributes(Path.Combine(folder, "ro.txt"), FileAttributes.Normal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // T-F263: the move phase used to write straight into the destination, so a cancel partway through
    // left the files moved so far. T-F655, T-F658: only tar.exe has such a phase; a cancel while the other
    // readers' files are written is ExtractionPathTableTests'.
    [Fact]
    public async Task TarExe_Extract_CancelledDuringTheMove_LeavesNothing()
    {
        const string backend = TarExe;
        string archive = Tar([.. Enumerable.Range(0, 40).Select(i => ($"f{i:D2}.txt", (string?)$"x{i:D2}"))]);
        await ShouldBeReadByAsync(backend, archive);
        string dest = Path.Combine(_temp.Path, "dest-cancelled");
        // T-F395: the move's points depend on the file count.
        TarSandboxedService.ProgressSplit split = TarSandboxedService.ExtractionProgressSplit(40, 40 * 3, mergesIntoExisting: false);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(r =>
        {
            if (r.Percent > split.ExtractionEnd && r.Percent <= split.MoveEnd)
                cts.Cancel();
        });

        Func<Task> act = () => Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        cts.IsCancellationRequested.Should().BeTrue("the move phase must have been reached");
        // T-F309: the destination this run created goes too, not only its files.
        Directory.Exists(dest).Should().BeFalse();
    }

    // Asked right before each move (T-F655, T-F658: only tar.exe's files move): a stream planted in the quarantine after the
    // run (here by the test, standing in for a sandbox that broke its rules) fails the whole archive
    // and nothing lands. The planted file is found by its unique content, never by the shared
    // PakkoTarSandbox folder's names, so a parallel run of another project is never touched.
    [Fact]
    public async Task TarExe_Extract_AStreamPlantedBeforeTheMove_FailsTheArchive_NothingLands()
    {
        const string backend = TarExe;
        string marker = Guid.NewGuid().ToString("N");
        string archive = Tar(("a.txt", "A"), ("b.txt", marker), ("c.txt", "C"));
        // T-F524: the quarantine is next to the destination (here, in this test's folder), or in %TEMP%.
        await ShouldBeReadByAsync(backend, archive);
        string tempSandboxes = Path.Combine(Path.GetTempPath(), "PakkoTarSandbox");
        bool planted = false;
        var progress = new SyncProgress(_ =>
        {
            if (planted)
                return;
            IEnumerable<string> sandboxes = Directory.GetDirectories(_temp.Path, QuarantineLocation.RootPrefix + "*", SearchOption.AllDirectories)
                .Concat(Directory.Exists(tempSandboxes) ? [tempSandboxes] : []);
            foreach (string file in sandboxes.SelectMany(folder =>
                         Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })))
            {
                try
                {
                    if (new FileInfo(file).Length != marker.Length || !HoldsMarker(file, marker))
                        continue;
                    File.WriteAllText(file + ":planted", "payload");
                    planted = true;
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // another run's file, or one still being written: not the one to plant on
                }
            }
        });
        string dest = Path.Combine(_temp.Path, "dest-planted");

        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
        }, progress);

        planted.Should().BeTrue("the test planted the stream before b.txt moved");
        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(archive);
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // The plain-file check runs before the mark is copied: a downloaded archive still extracts on both
    // readers, and each file gets the archive's mark.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AMarkedArchive_Lands_WithTheMark(string backend)
    {
        string archive = Tar(("a.txt", "A"), ("d/b.txt", "B"));
        File.WriteAllText(archive + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().Equal(new Dictionary<string, string> { ["a.txt"] = "A", ["d/b.txt"] = "B" });
        foreach (string file in Directory.GetFiles(dest, "*", SearchOption.AllDirectories))
            File.ReadAllText(file + ":Zone.Identifier").Should().Contain("ZoneId=3", file);
    }

    // Shares everything, so another run's file being read here can still be moved or deleted.
    private static bool HoldsMarker(string file, string marker)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd() == marker;
    }

    // T-F479: every backend moves the bar of every operation whose bar a reader drives, for many
    // entries and for one large one. Extract of one large entry is left out: its bar is a poll of
    // the output folder, so it moves only as fast as a clock (a size-poll test would be timed).
    public static TheoryData<string, string, bool> ProgressRows
    {
        get
        {
            var rows = new TheoryData<string, string, bool>();
            foreach (string backend in new[] { TarExe, Helper, DotNet })
            {
                rows.Add(backend, "Test", false);
                rows.Add(backend, "Test", true);
                rows.Add(backend, "Extract", false);
            }
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(ProgressRows))]
    public async Task Progress_MovesBetweenTheEnds(string backend, string operation, bool oneLargeEntry)
    {
        string archive = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".tar");
        TarBuilder.WriteTar(archive, oneLargeEntry
            ? [new TarBuilder.Entry { Name = "big.bin", Content = new byte[16 << 20], ModifiedUnixSeconds = 1700000000 }]
            : Enumerable.Range(0, 20).Select(i => new TarBuilder.Entry { Name = $"f{i:D2}.bin", Content = new byte[64 << 10], ModifiedUnixSeconds = 1700000000 }));
        var percents = new List<int>();
        bool between = false;
        var progress = new PacedProgress(r =>
        {
            lock (percents)
                percents.Add(r.Percent);
            between |= r.Percent is > 0 and < 99;
        }, () => between);

        ArchiveResult result = operation == "Test"
            ? await Service(backend).TestAsync([archive], progress)
            : await Service(backend).ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archive],
                DestinationFolder = Path.Combine(_temp.Path, "dest-" + Path.GetRandomFileName()),
                Mode = ExtractMode.SingleFolder,
            }, progress: progress);

        result.Errors.Should().BeEmpty();
        percents.Should().Contain(p => p > 0 && p < 99, "the bar moves between its ends, not only at them");
    }

    [Fact]
    public void ProgressRows_CoverEveryReader()
    {
        string[] readers = [.. typeof(ISandboxedArchiveReader).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ISandboxedArchiveReader).IsAssignableFrom(t))
            .Select(t => t.Name)];

        readers.Should().BeEquivalentTo(["TarExeReader", "HelperReader", "DotNetTarReader"],
            "a new reader gets its rows in ProgressRows (T-F479) and its name here");
    }

    private sealed class SyncProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // T-F463: the pre-scan refuses link entries, so a link in the quarantine means the sandbox broke
    // its rules; its target is not the archive's. The walk fails, and the scan never reads through it.
    [Fact]
    public void Walk_AFileThatIsALink_FailsTheWalk_AndIsNeverReadThrough()
    {
        string target = Path.Combine(_temp.Path, "target.txt");
        string folder = Path.Combine(_temp.Path, "q");
        string link = Path.Combine(folder, "link.txt");
        File.WriteAllText(target, "outside");
        Directory.CreateDirectory(folder);
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // no right to make a link here: nothing to walk
        }

        Action walk = () => _ = QuarantineFiles.Walk(folder).ToList();
        Action read = () => QuarantineFiles.OpenRead(link).Dispose();

        walk.Should().Throw<IOException>();
        read.Should().Throw<IOException>();
    }

    [Fact]
    public void Walk_Cancelled_Stops()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Action walk = () => _ = QuarantineFiles.Walk(_temp.Path, cancelled.Token).ToList();

        walk.Should().Throw<OperationCanceledException>();
    }

    // A file that is gone is that file's error (the per-entry catch), not the archive's.
    [Fact]
    public void TakeOut_OnAFileThatIsGone_ThrowsIOException()
    {
        Action takeOut = () => QuarantineFiles.TakeOut(Path.Combine(_temp.Path, "gone"), Path.Combine(_temp.Path, "dest.txt"));

        takeOut.Should().Throw<IOException>();
    }

    private static void RunCmd(params string[] arguments)
    {
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", .. arguments])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, string.Join(' ', arguments));
    }

    // --- Both backends: error path ---

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_ACutArchive_IsAnError_NotAThrow(string backend)
    {
        string sound = Tar(("a.txt", new string('x', 5000)), ("b.txt", "B"));
        string cut = Path.Combine(_temp.Path, "cut-" + backend + ".tar");
        File.WriteAllBytes(cut, File.ReadAllBytes(sound)[..2048]);

        (ArchiveResult result, string dest) = await ExtractAsync(backend, cut);

        result.Errors.Should().NotBeEmpty();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // The same through case and a trimmed dot: Windows makes one name of "X", "x." and "x".
    [Theory]
    [InlineData(Helper, "X")]
    [InlineData(Helper, "x.")]
    [InlineData(DotNet, "X")]
    [InlineData(DotNet, "x.")]
    public async Task Helper_AFileAndAFolderOfOneNameOnDisk_FailsOnlyTheEntryUnderIt(string backend, string fileName)
    {
        string archive = Tar((fileName, "file"), ("x/y.txt", "inside"), ("z.txt", "Z"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().ContainSingle().Which.Message.Should().NotContain(".pakko-");
        Tree(dest).Should().HaveCount(2).And.ContainKey("z.txt");
    }

    // A file and a folder of one name: they cannot both land; the operation reports it, never throws,
    // and never names Pakko's staging folder. tar.exe's run fails as a whole ("1 of 2"); the helper
    // fails only the entry under the file, as ZIP does, and the rest lands.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AFileAndAFolderOfOneName_IsReported_NotAThrow(string backend)
    {
        string archive = Tar(("x", "file"), ("x/y.txt", "inside"), ("z.txt", "Z"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        ArchiveError error = result.Errors.Should().ContainSingle().Which;
        error.SourcePath.Should().Be(archive);
        error.Message.Should().NotContain(".pakko-");
        if (backend == TarExe)
        {
            (Directory.Exists(dest) ? Tree(dest) : []).Should().BeEmpty("tar.exe's failed run leaves nothing at the destination");
        }
        else
        {
            error.Message.Should().Contain(Path.Combine(dest, "x"));
            Tree(dest).Should().Equal(new Dictionary<string, string> { ["x"] = "file", ["z.txt"] = "Z" });
        }
    }

    // The folder first, then the file of its name: the file fails alone, by its entry name.
    [Theory]
    [MemberData(nameof(IndexReaders))]
    public async Task Helper_AFolderThenAFileOfItsName_FailsOnlyTheFile(string backend)
    {
        string archive = Tar(("x/y.txt", "inside"), ("x", "file"), ("z.txt", "Z"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        ArchiveError error = result.Errors.Should().ContainSingle().Which;
        error.SourcePath.Should().Be(archive);
        error.Message.Should().NotContain(".pakko-").And.Contain("'x'");
        Tree(dest).Should().Equal(new Dictionary<string, string> { ["x/y.txt"] = "inside", ["z.txt"] = "Z" });
    }

    // --- Through the process's gate (T-F470 3b-ii): the services ask it, and read as it decided ---

    [NativeFact]
    public async Task Gate_ExtractionAndTheScan_ReadThroughTheBackendItChose()
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), ArchiveHelperBuild.ExePath);
        (await gate.DecideAsync()).UsesHelper.Should().BeTrue();
        string archive = Tar(("日本語.txt", "EVIL"), ("emoji-\U0001F600.txt", "fine"));
        string dest = Path.Combine(_temp.Path, "dest-gate");

        ArchiveResult result = await new TarSandboxedService(new GroupPolicyOptions(), gate).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
        });
        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult scan = await new AntivirusScanService(
            () => Task.FromResult(new TarCapabilities()), new GroupPolicyOptions(), () => scanner, () => AmsiProviderState.Usable, gate)
            .ScanAsync(new AntivirusScanOptions { ArchivePaths = [archive] });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["日本語.txt"] = "EVIL", ["emoji-\U0001F600.txt"] = "fine" });
        scan.Findings.Should().ContainSingle(f => f.Verdict == ThreatVerdict.ThreatDetected).Which.EntryPath.Should().Be("日本語.txt");
    }

    // The listing and Test take the gate too: names tar.exe prints only in the ANSI page come back exact.
    [NativeFact]
    public async Task Gate_ListingAndTest_ReadThroughTheBackendItChose()
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), ArchiveHelperBuild.ExePath);
        string[] names = ["日本語.txt", "emoji-\U0001F600.txt"];
        string archive = Tar([.. names.Select(n => (n, (string?)n))]);
        var service = new TarSandboxedService(new GroupPolicyOptions(), gate);
        var tested = new List<string>();

        ArchiveListResult list = await service.ListEntriesAsync(archive);
        ArchiveResult test = await service.TestAsync([archive], entryFilter: (name, isFolder) => { tested.Add(name); return true; });

        list.Entries.Select(e => e.Path).Should().BeEquivalentTo(names);
        test.Errors.Should().BeEmpty();
        tested.Should().BeEquivalentTo(names, "the filter is asked about the entries as the helper names them");
    }

    [Fact]
    public async Task Gate_ThatChoseTarExe_ReadsWithTarExe()
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), Path.Combine(_temp.Path, "no-helper.exe"));
        string archive = Tar(("a.txt", "A"));
        string dest = Path.Combine(_temp.Path, "dest-tar");

        ArchiveResult result = await new TarSandboxedService(new GroupPolicyOptions(), gate).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
        });

        (await gate.DecideAsync()).Cause.Should().Contain("no archive helper");
        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { ["a.txt"] = "A" });
    }

    // --- Both backends: what the sweep under the helper found (3b-ii) ---

    // A 7z's CRC mismatch is libarchive's ARCHIVE_WARN on the entry's data: a failure, never a pass.
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Test_ASevenZipWithAFlippedDataByte_Fails(string backend)
    {
        if (backend == TarExe && !await TarReadsSevenZipAsync())
            return;
        string archive = Path.Combine(_temp.Path, "damaged-" + backend + ".7z");
        byte[] bytes = File.ReadAllBytes(Fixture("valid.7z"));
        bytes[40] ^= 0x55;
        File.WriteAllBytes(archive, bytes);

        ArchiveResult result = await Service(backend).TestAsync([archive]);

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(archive);
    }

    [Theory]
    [InlineData(TarExe, "encrypted.7z")]
    [InlineData(Helper, "encrypted.7z")]
    [InlineData(TarExe, "encrypted_headers.7z")]
    [InlineData(Helper, "encrypted_headers.7z")]
    public async Task Extract_AnEncryptedSevenZip_SaysPasswordProtected(string backend, string fixture)
    {
        if (backend == TarExe && !await TarReadsSevenZipAsync())
            return;
        (ArchiveResult result, _) = await ExtractAsync(backend, Fixture(fixture));

        result.Errors.Should().ContainSingle().Which.Message.Should().Be(
            "This archive is password-protected. Passwords are supported for ZIP archives only.");
    }

    // T-F518: a plain 7z whose entry is named "encrypted_notes.txt", its data damaged: the error
    // names the entry, and is still no password.
    [Theory]
    [InlineData(TarExe)]
    [InlineData(Helper)]
    public async Task Extract_ADamagedPlainSevenZip_EntryNamedEncrypted_IsNoPassword(string backend)
    {
        if (backend == TarExe && !await TarReadsSevenZipAsync())
            return;
        (ArchiveResult result, string dest) = await ExtractAsync(backend, Fixture("damaged_data.7z"));

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().NotBe(MessageCode.PasswordProtectedFormatNotSupported);
        result.CreatedFiles.Should().BeEmpty();
        (Directory.Exists(dest) ? Directory.GetFileSystemEntries(dest) : []).Should().BeEmpty("the damage shows after the data was staged");
    }

    // --- T-F474: once a run ends, no sandboxed process can change what it wrote ---

    // The sandbox's SID is shared by every operation: another one's tar.exe or helper, running at the
    // same time, could otherwise rewrite a file, give it a second name or a named stream, or add a
    // file, between the checks and the move out.
    [Fact]
    public async Task TarExe_Extract_AfterTheRun_ASandboxedProcessCannotChangeTheQuarantine()
    {
        string archive = Tar(("a.txt", "A"), ("sub/b.txt", "B"));
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, true, new ReaderChoice(null, null), CancellationToken.None);
        await reader.ScanAsync(CancellationToken.None);
        await reader.SelectForExtractAsync(null, null, CancellationToken.None);
        IQuarantinedEntries quarantine = await reader.ExtractAsync(null, [], CancellationToken.None);

        string[] files = [.. quarantine.Files().Select(f => f.Path)];

        files.Should().HaveCount(2);
        foreach (string file in files)
            await ShouldResistTheSandboxAsync(file);
    }

    // --- T-F658: the entries' data through the pipe, and a helper that breaks its rules ---

    // T-F658: Pause stops the helper's extraction too: nobody reads the pipe, so it waits, and its job counts
    // processor time, not the clock. Cancel ends a paused run.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_PausedMidFile_StopsTheHelper_ThenResumesOrCancels(bool thenCancel)
    {
        string archive = Path.Combine(_temp.Path, "big.tar");
        byte[] data = new byte[32 << 20];
        new Random(658).NextBytes(data);
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "big.bin", Content = data, ModifiedUnixSeconds = 1700000000 }]);
        string destination = Path.Combine(_temp.Path, "dest");
        var gate = new PauseGate();
        using var cancel = new CancellationTokenSource();
        bool canPause = false;
        long bytes = 0;
        var progress = new SyncProgress(report =>
        {
            canPause |= report.CanPause;
            bytes = Math.Max(bytes, report.BytesTransferred);
            if (report.BytesTransferred > 0 && report.BytesTransferred < report.TotalBytes && !cancel.IsCancellationRequested && gate.WaitingCount == 0 && !_resumed)
                gate.Pause();
        });

        Task<ArchiveResult> extract = Service(Helper).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = destination, Mode = ExtractMode.SingleFolder, Pause = gate,
        }, progress, cancel.Token);
        while (gate.WaitingCount == 0 && !extract.IsCompleted)
            await Task.Delay(10);
        long atPause = bytes;
        await Task.Delay(TimeSpan.FromSeconds(1));

        extract.IsCompleted.Should().BeFalse("the extraction waits at the gate");
        bytes.Should().Be(atPause);
        canPause.Should().BeTrue();
        _resumed = true;
        if (thenCancel)
        {
            await cancel.CancelAsync();
            Func<Task> wait = () => extract.WaitAsync(TimeSpan.FromMinutes(1));
            await wait.Should().ThrowAsync<OperationCanceledException>();
            File.Exists(Path.Combine(destination, "big.bin")).Should().BeFalse();
        }
        else
        {
            gate.Resume();
            (await extract.WaitAsync(TimeSpan.FromMinutes(1))).Errors.Should().BeEmpty();
            File.ReadAllBytes(Path.Combine(destination, "big.bin")).Should().Equal(data);
        }
        Directory.GetFileSystemEntries(_temp.Path, ".pakko*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    private volatile bool _resumed;

    // Two files, "AAA" and "BB", and the lines the helper lists them with.
    private const string ListedA = "E 0 32768 3 1700000000 0 0 0 0061 -";
    private const string ListedB = "E 1 32768 2 1700000000 0 0 0 0062 -";

    private async Task<HelperReader> TwoFilesReadByAsync(HelperReader.RunIntoPipe? run)
    {
        string archive = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "a", Content = "AAA"u8.ToArray(), ModifiedUnixSeconds = 1700000000 },
            new TarBuilder.Entry { Name = "b", Content = "BB"u8.ToArray(), ModifiedUnixSeconds = 1700000000 },
        ]);
        ISandboxedArchiveReader opened = await HelperReader.OpenAsync(archive, needsOutputDir: true, null, Setup.Value, CancellationToken.None);
        HelperReader reader = opened.Should().BeOfType<HelperReader>().Subject;
        if (run is not null)
            reader.ExtractRun = run;
        await opened.ScanAsync(CancellationToken.None);
        await reader.SelectForExtractAsync(null, null, CancellationToken.None);
        return reader;
    }

    // A run of a helper that sends these bytes and lines and exits so.
    private static HelperReader.RunIntoPipe Sends(string data, string lines, int exit) => async (_, _, _, handles, onStarted, output, stop) =>
    {
        await Task.Run(() =>
        {
            using (var pipe = new FileStream(new SafeFileHandle(handles.DataPipe.DangerousGetHandle(), ownsHandle: false), FileAccess.Write, 1))
                pipe.Write(Encoding.ASCII.GetBytes(data));
            onStarted();
        }, stop);
        foreach (string line in lines.Split('|').Prepend("V 6C"))
            output.Feed(Encoding.ASCII.GetBytes(line));
        return (output.Finish(exit), string.Empty);
    };

    private static async Task<string> WriteAllAsync(HelperReader reader)
    {
        var written = new List<string>();
        await reader.WriteSelectedAsync((n, entry, copy) =>
        {
            using var target = new MemoryStream();
            copy(target);
            written.Add($"{n}:{entry.Name}={Encoding.ASCII.GetString(target.ToArray())}");
        }, null, null, CancellationToken.None);
        return string.Join(' ', written);
    }

    [Fact]
    public async Task Pipe_AHelperThatKeepsItsRules_GivesEachFile()
    {
        using HelperReader real = await TwoFilesReadByAsync(null);
        using HelperReader faked = await TwoFilesReadByAsync(Sends("AAABB", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 0));

        (await WriteAllAsync(real)).Should().Be("0:a=AAA 1:b=BB");
        (await WriteAllAsync(faked)).Should().Be("0:a=AAA 1:b=BB", "the lines above are the helper's own");
    }

    [Theory]
    [InlineData("AAAB", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 0)] // fewer bytes than listed
    [InlineData("", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 0)] // none
    [InlineData("AAABBX", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 0)] // more
    [InlineData("AAABB", $"{ListedA}|K 0 2|{ListedB}|K 1 3|D", 0)] // the right sum, cut elsewhere
    [InlineData("AAABB", $"{ListedA}|K 0 3|{ListedB}|D", 0)] // a file not accounted for
    [InlineData("AAABB", $"{ListedA}|K 0 3|E 1 32768 2 1700000000 0 0 0 0063 -|K 1 2|D", 0)] // another listing
    [InlineData("AAABB", $"{ListedA}|K 0 3|{ListedB}|K 1 2", 0)] // no "D"
    [InlineData("AAABB", $"{ListedA}|K 0 3|{ListedB}|F -3 .", 1)] // every byte, then a failure
    [InlineData("AAABB", $"{ListedA}|K 0 3|{ListedB}|K 1 2|F -3 .", 1)] // every file accounted for, then a failure
    [InlineData("AAABB", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 9)] // an exit code it does not have
    public async Task Pipe_AHelperThatBreaksItsRules_FailsTheRun(string data, string lines, int exit)
    {
        using HelperReader reader = await TwoFilesReadByAsync(Sends(data, lines, exit));

        Func<Task> write = () => WriteAllAsync(reader);

        await write.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task Pipe_AHelperThatBreaksItsRules_IsNoCleanScan()
    {
        using HelperReader reader = await TwoFilesReadByAsync(Sends("AAAB", $"{ListedA}|K 0 3|{ListedB}|K 1 2|D", 0));

        Func<Task> scan = () => reader.ExtractForScanAsync(null, CancellationToken.None);

        await scan.Should().ThrowAsync<ArchiveHelperProtocolException>();
    }

    // The disk's failure reaches the user, not the helper's complaint about the pipe Pakko then closed.
    [Fact]
    public async Task Pipe_AFailureToWriteMidFile_IsTheOneReported_AndTheHelperEnds()
    {
        string archive = Path.Combine(_temp.Path, "big.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "big", Content = new byte[8 << 20], ModifiedUnixSeconds = 1700000000 }]);
        using ISandboxedArchiveReader opened = await HelperReader.OpenAsync(archive, needsOutputDir: true, null, Setup.Value, CancellationToken.None);
        HelperReader reader = opened.Should().BeOfType<HelperReader>().Subject;
        await opened.ScanAsync(CancellationToken.None);
        await reader.SelectForExtractAsync(null, null, CancellationToken.None);
        HelperReader.RunIntoPipe real = reader.ExtractRun;
        Task? run = null;
        reader.ExtractRun = (mode, arguments, selection, handles, onStarted, output, stop) =>
        {
            Task<(ArchiveHelperExit, string)> started = real(mode, arguments, selection, handles, onStarted, output, stop);
            run = started;
            return started;
        };
        var full = new IOException("disk full");

        Func<Task> write = () => reader.WriteSelectedAsync((_, _, copy) => copy(new FailingStream(full, after: 1 << 20)), null, null, CancellationToken.None);

        (await write.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(full);
        run.Should().NotBeNull();
        run!.IsCompleted.Should().BeTrue("the run is over when the caller hears of it");
    }

    // Takes some bytes, then fails every write.
    private sealed class FailingStream(Exception failure, long after, Stream? to = null) : MemoryStream
    {
        private long _taken;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_taken >= after)
                throw failure;
            _taken += buffer.Length;
            to?.Write(buffer);
        }
    }

    // T-F170, T-F658: a file whose write fails in the middle fails only itself, and the rest of its data is read past,
    // so the next file gets its own; a full disk fails the archive.
    [Theory]
    [InlineData(Helper, false)]
    [InlineData(Helper, true)]
    [InlineData(DotNet, false)]
    [InlineData(DotNet, true)]
    public async Task Extract_AWriteFailsMidFile_OnlyThatFileFails_UnlessTheDiskIsFull(string backend, bool diskFull)
    {
        const int errorIoDevice = unchecked((int)0x8007045D);
        const int errorDiskFull = unchecked((int)0x80070070);
        string archive = Path.Combine(_temp.Path, "three.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = "AAA"u8.ToArray(), ModifiedUnixSeconds = 1700000000 },
            new TarBuilder.Entry { Name = "big.bin", Content = new byte[5 << 20], ModifiedUnixSeconds = 1700000000 },
            new TarBuilder.Entry { Name = "z.txt", Content = "ZZ"u8.ToArray(), ModifiedUnixSeconds = 1700000000 },
        ]);
        string dest = Path.Combine(_temp.Path, "dest");
        var failure = new IOException("the disk", diskFull ? errorDiskFull : errorIoDevice);
        var service = new TarSandboxedService(new GroupPolicyOptions())
        {
            Helper = backend == Helper ? Setup.Value : null,
            InProcessReading = backend == DotNet,
            StagedThrough = file => file.Name.EndsWith("big.bin", StringComparison.Ordinal) ? new FailingStream(failure, 1 << 20, file) : file,
        };

        ArchiveResult result = await service.ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder });

        result.Errors.Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        Dictionary<string, string> landed = Directory.Exists(dest) ? Tree(dest) : [];
        if (diskFull)
            landed.Should().BeEmpty();
        else
            landed.Should().Equal(new Dictionary<string, string> { ["a.txt"] = "AAA", ["z.txt"] = "ZZ" });
        result.Success.Should().BeFalse();
    }

    // An antivirus that empties a file in place, instead of deleting it, leaves nothing to call clean.
    [Theory]
    [InlineData(Helper)]
    [InlineData(DotNet)]
    public async Task Scan_AFileEmptiedBeforeItIsRead_IsNotClean(string backend)
    {
        const int marked = 6581;
        string archive = Tar(("a.txt", "A"), ("b.txt", new string('b', marked)));
        var scanner = new FakeAmsiScanner();
        scanner.OnScan = () =>
        {
            foreach (string file in Directory.EnumerateDirectories(Path.GetTempPath(), Archiver.Core.IO.WorkRoot.Prefix + "*")
                         .SelectMany(root => Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
                         .Where(f => new FileInfo(f) is { Exists: true, Length: marked }))
                File.WriteAllBytes(file, []);
        };

        ThreatScanResult scan = await Antivirus(backend, scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archive] });

        scanner.ScannedContentNames.Should().Equal("a.txt");
        scan.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        scan.Findings.Should().ContainSingle().Which.EntryPath.Should().Be("b.txt");
    }

    // As when an antivirus refuses the file Pakko writes for it: a reason, not an exception out of the scan.
    [Fact]
    public async Task ExtractForScan_ItsFolderRefusesAFile_IsAFailedScanOfThisArchive()
    {
        DirectoryInfo folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "refuses"));
        var denied = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        DirectorySecurity security = folder.GetAccessControl();
        security.AddAccessRule(denied);
        folder.SetAccessControl(security);
        CatalogEntry[] entries = [new CatalogEntry(0, "a.txt", false, 1, false, null)];
        InPlaceWrites.Pass pass = (_, write, _, _) => write(0, entries[0], _ => { });

        ScanQuarantine refused = await InPlaceWrites.ForScanAsync(entries, null, () => folder.FullName, pass, CancellationToken.None);
        ScanQuarantine noFolder = await InPlaceWrites.ForScanAsync(entries, null, () => throw new UnauthorizedAccessException("no"), pass, CancellationToken.None);

        refused.Failure.Should().NotBeNull();
        refused.Files.Should().BeEmpty();
        noFolder.Failure.Should().NotBeNull();
    }

    // A denied file is this archive's result, not an exception that loses the other archives' findings.
    [Theory]
    [InlineData(Helper)]
    [InlineData(DotNet)]
    public async Task Scan_AccessDenied_IsInconclusive_AndTheOtherArchivesKeepTheirFindings(string backend)
    {
        string first = Tar(("a.txt", "EVIL"));
        string denied = Tar(("b.txt", "B"));
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        scanner.OnScan = () =>
        {
            FileSecurity security = new FileInfo(denied).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadData, AccessControlType.Deny));
            new FileInfo(denied).SetAccessControl(security);
        };

        ThreatScanResult scan = await Antivirus(backend, scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [first, denied] });

        scan.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        scan.Findings.Should().HaveCount(2);
        scan.Findings.Should().ContainSingle(f => f.Verdict == ThreatVerdict.Inconclusive).Which.ArchivePath.Should().Be(denied);
    }

    // %TEMP% moved to another drive can let other accounts, or every app package, write (T-F628): the files the
    // antivirus scan reads are in a folder that takes nothing from it, or one could be swapped before it is read.
    [Theory]
    [InlineData(Helper)]
    [InlineData(DotNet)]
    public async Task ExtractForScan_ItsFolderTakesNothingFromTemp(string backend)
    {
        string archive = Tar(("a.txt", "A"));
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, true, new ReaderChoice(null, backend == DotNet ? ThisTarExe : null, backend == Helper ? Setup.Value : null), CancellationToken.None);
        await reader.ScanAsync(CancellationToken.None);

        ScanQuarantine scan = await reader.ExtractForScanAsync(null, CancellationToken.None);

        string file = scan.Files.Should().ContainSingle().Subject.Path;
        var root = new DirectoryInfo(Path.GetDirectoryName(Path.GetDirectoryName(file))!);
        root.Name.Should().StartWith(Archiver.Core.IO.WorkRoot.Prefix);
        root.GetAccessControl().AreAccessRulesProtected.Should().BeTrue("the root's entries are its own");
        string[] mayOpen = [WindowsIdentity.GetCurrent().User!.Value, "S-1-5-18", "S-1-5-32-544"];
        new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference.Value).Should().BeSubsetOf(mayOpen);
    }

    // The helper still runs while the files it sent are on the disk: its sandbox can neither change nor read them.
    [Fact]
    public async Task ExtractForScan_WhileTheHelperRuns_ItsSandboxCannotReachTheFiles()
    {
        string? sandbox = null;
        var codes = new List<int>();
        using HelperReader reader = await TwoFilesReadByAsync(async (_, _, _, handles, onStarted, output, _) =>
        {
            await Task.Run(() =>
            {
                using (var pipe = new FileStream(new SafeFileHandle(handles.DataPipe.DangerousGetHandle(), ownsHandle: false), FileAccess.Write, 1))
                {
                    pipe.Write("AAAB"u8);
                    pipe.Flush();
                }
            }, CancellationToken.None);
            string first = await FirstScanFileAsync();
            using (SafeSidHandle sid = new AppContainerProfile(sandbox!).GetSid())
            {
                foreach (string command in (string[])[$"echo x>> {first}", $"type {first}", $"echo x> {Path.GetDirectoryName(first)}\\added.txt"])
                {
                    (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(@"C:\Windows\System32\cmd.exe", ["/d", "/c", command],
                        new ProcessLaunchOptions(AppContainerSid: sid, WorkingDirectory: @"C:\Windows\System32"), CancellationToken.None);
                    codes.Add(exitCode);
                }
            }
            using (var pipe = new FileStream(new SafeFileHandle(handles.DataPipe.DangerousGetHandle(), ownsHandle: false), FileAccess.Write, 1))
                pipe.Write("B"u8);
            onStarted();
            foreach (string line in (string[])["V 6C", ListedA, "K 0 3", ListedB, "K 1 2", "D"])
                output.Feed(Encoding.ASCII.GetBytes(line));
            return (output.Finish(0), string.Empty);
        });
        sandbox = reader.SandboxName;

        ScanQuarantine scan = await reader.ExtractForScanAsync(null, CancellationToken.None);

        scan.Failure.Should().BeNull();
        codes.Should().HaveCount(3).And.NotContain(0);
        scan.Files.Select(f => File.ReadAllText(f.Path)).Should().Equal("AAA", "BB");
    }

    // The first scan file of this process's work folders, closed by Pakko and whole.
    private static async Task<string> FirstScanFileAsync()
    {
        while (true)
        {
            foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), Archiver.Core.IO.WorkRoot.Prefix + "*"))
            {
                try
                {
                    string? found = Directory.GetDirectories(folder, "q-*").Select(q => Path.Combine(q, "0")).FirstOrDefault(File.Exists);
                    if (found is not null && File.ReadAllText(found) == "AAA")
                        return found;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // still being written, or another run's
                }
            }
            await Task.Delay(20);
        }
    }

    // The sandbox's entry comes off a file deeper than MAX_PATH as well: the move does not refuse it.
    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task Extract_AFileDeeperThanMaxPath_Lands(string backend)
    {
        string deep = string.Join('/', Enumerable.Repeat(new string('d', 60), 5)) + "/a.txt";
        string archive = Tar((deep, "deep"));

        await ShouldBeReadByAsync(backend, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(backend, archive);

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { [deep] = "deep" });
    }

    [Fact]
    public async Task TarExe_ExtractForScan_AfterEachRun_ASandboxedProcessCannotChangeTheQuarantine()
    {
        string archive = Path.Combine(_temp.Path, "twice.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = "first"u8.ToArray() },
            new TarBuilder.Entry { Name = "a.txt", Content = "last"u8.ToArray() },
        ]);
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, true, new ReaderChoice(null, null), CancellationToken.None);
        await reader.ScanAsync(CancellationToken.None);

        ScanQuarantine main = await reader.ExtractForScanAsync(null, CancellationToken.None);
        FirstCopiesForScan firsts = main.HasFirstCopies ? await reader.ExtractFirstCopiesForScanAsync(CancellationToken.None) : new FirstCopiesForScan([], null, () => 0);

        string[] files = [.. main.Files.Concat(firsts.Files).Select(f => f.Path)];
        files.Should().NotBeEmpty();
        foreach (string file in files)
            await ShouldResistTheSandboxAsync(file);
    }

    // T-F474's closing review: Directory.Delete leaves a read-only file (and so its folders) behind,
    // which would keep the archive's plaintext in %TEMP% until the next day's sweep. tar.exe leaves a
    // 0444 entry writable (bsdtar 3.8.9 and 3.5.2); archiveint.dll on ARM64 does not (T-F546).
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task ExtractForScan_AReadOnlyEntry_TheQuarantineIsStillDeleted(string backend)
    {
        string archive = Path.Combine(_temp.Path, "ro.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "ro.txt", Content = "r"u8.ToArray(), Mode = "0000444" }]);
        string root;
        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, true, new ReaderChoice(null, null, backend == Helper ? Setup.Value : null), CancellationToken.None))
        {
            await reader.ScanAsync(CancellationToken.None);
            ScanQuarantine main = await reader.ExtractForScanAsync(null, CancellationToken.None);
            string file = main.Files.Single().Path;
            root = Path.GetDirectoryName(Path.GetDirectoryName(file))!;
        }

        Directory.Exists(root).Should().BeFalse($"the quarantine holds the archive's plaintext (left: {Leftovers(root)})");
    }

    // T-F546: on ARM64 the x64 helper runs emulated, and Windows keeps its image open for a while
    // after it exits (the canary, 2026-11-14 on): the copy cannot be deleted yet. Held here as that
    // does, it must not keep the archive's plaintext with it.
    [Fact]
    public async Task ExtractForScan_TheHelperCopyStillOpen_TheQuarantineIsStillDeleted()
    {
        string archive = Path.Combine(_temp.Path, "plain.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "a.txt", Content = "a"u8.ToArray() }]);
        DateTime started = DateTime.UtcNow.AddSeconds(-1);
        string root;
        var held = new List<FileStream>();
        try
        {
            using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
                archive, true, new ReaderChoice(null, null, Setup.Value), CancellationToken.None))
            {
                await reader.ScanAsync(CancellationToken.None);
                ScanQuarantine main = await reader.ExtractForScanAsync(null, CancellationToken.None);
                root = Path.GetDirectoryName(Path.GetDirectoryName(main.Files.Single().Path))!;
                foreach (string copy in Directory.EnumerateFiles(Path.Combine(Path.GetTempPath(), "PakkoTarSandbox"), TarSandboxScope.HelperProgram, SearchOption.AllDirectories))
                {
                    if (File.GetCreationTimeUtc(copy) >= started)
                        held.Add(new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
            }
            held.Should().NotBeEmpty("the helper ran from a copy of this scope's");

            Directory.Exists(root).Should().BeFalse($"the quarantine holds the archive's plaintext (left: {Leftovers(root)})");
        }
        finally
        {
            foreach (FileStream stream in held)
                await stream.DisposeAsync();
        }
    }

    // What a quarantine left behind holds and why a second delete fails: the ARM64 canary is the only
    // place T-F546 shows, so the failure itself has to say.
    private static string Leftovers(string root)
    {
        if (!Directory.Exists(root))
            return "nothing";
        var lines = new List<string>();
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
            foreach (FileSystemInfo item in new DirectoryInfo(@"\\?\" + root).EnumerateFileSystemInfos("*", options))
                lines.Add($"{item.FullName[(4 + root.Length)..]} [{item.Attributes}]");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Add($"listing: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            Directory.Delete(root, recursive: true);
            lines.Add("a second delete succeeded");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Add($"a second delete: {ex.GetType().Name}: {ex.Message}");
        }
        return string.Join("; ", lines);
    }

    private static async Task ShouldResistTheSandboxAsync(string file)
    {
        string folder = Path.GetDirectoryName(file)!;
        string name = Path.GetFileName(file);
        byte[] before = File.ReadAllBytes(file);

        (await SandboxedCmdAsync(folder, "echo ok")).Should().Be(0, "the sandboxed process itself runs");
        (await SandboxedCmdAsync(folder, $"echo x>> {name}")).Should().NotBe(0, "the data cannot be rewritten");
        (await SandboxedCmdAsync(folder, $"echo x> {name}:s")).Should().NotBe(0, "no named stream can be added");
        (await SandboxedCmdAsync(folder, $"mklink /h second.txt {name}")).Should().NotBe(0, "no second name can be made");
        (await SandboxedCmdAsync(folder, "echo x> added.txt")).Should().NotBe(0, "no file can be added");

        File.ReadAllBytes(file).Should().Equal(before);
        File.Exists(Path.Combine(folder, "added.txt")).Should().BeFalse();
    }

    // cmd.exe in the operation's own AppContainer (T-F523: each scope has one), as a process of its
    // run that outlived it would, in the quarantine folder (the launcher quotes an argument with
    // quotes in it, which cmd reads wrong).
    private static async Task<int> SandboxedCmdAsync(string folder, string command)
    {
        string root = folder;
        while (!string.Equals(Path.GetFileName(Path.GetDirectoryName(root)), "PakkoTarSandbox", StringComparison.OrdinalIgnoreCase)
               && !Path.GetFileName(root).StartsWith(QuarantineLocation.RootPrefix, StringComparison.Ordinal))
            root = Path.GetDirectoryName(root)!;
        using SafeSidHandle sid = new AppContainerProfile(TarSandboxScope.SandboxNameFor(root)).GetSid();
        (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe", ["/d", "/c", command], new ProcessLaunchOptions(AppContainerSid: sid, WorkingDirectory: folder), CancellationToken.None);
        return exitCode;
    }

    // --- Harness ---

    // SkipIfFormatUnsupported("7z")'s check, for the tar.exe leg of a theory.
    private static async Task<bool> TarReadsSevenZipAsync() =>
        (await new TarSandboxedService(new GroupPolicyOptions()).DetectCapabilitiesAsync()).Supports7z;

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", name);

    private static bool RoundTripsThroughAnsi(string name)
    {
        Encoding ansi = new Archiver.Core.Text.TextBoundary((int)TarCodePage.Ansi).Strict;
        try
        {
            return ansi.GetString(ansi.GetBytes(name)) == name;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static ArchiveHelperOutput Listed(params string[] entries) => Fed(ArchiveHelperMode.List, entries, 0);

    private static ArchiveHelperOutput Run(params string[] lines) => Fed(ArchiveHelperMode.Extract, lines, 0);

    private static ArchiveHelperOutput Fed(ArchiveHelperMode mode, string[] lines, int exit)
    {
        var output = new ArchiveHelperOutput(mode);
        foreach (string line in lines.Prepend("V 6C").Append("D"))
            output.Feed(Encoding.ASCII.GetBytes(line));
        output.Finish(exit);
        return output;
    }

    private static HelperSetup Probe()
    {
        string archive = Path.Combine(Path.GetTempPath(), "pakko-probe-" + Guid.NewGuid().ToString("N") + ".tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "p", Content = "p"u8.ToArray() }]);
        try
        {
            using TarSandboxScope scope = TarSandboxScope.CreateAsync(archive, false, CancellationToken.None, helperSource: ArchiveHelperBuild.ExePath)
                .GetAwaiter().GetResult();
            var output = new ArchiveHelperOutput(ArchiveHelperMode.Probe);
            scope.RunHelperAsync(ArchiveHelperMode.Probe, [], null, output, CancellationToken.None).GetAwaiter().GetResult();
            return new HelperSetup(ArchiveHelperBuild.ExePath, output.Capabilities);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    // T-F561: an entry whose size comes after its data (a ZIP written as a stream, inside a gzip)
    // writes nothing through either reader: tar.exe lists it as 0 bytes and is stopped past that.
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Extract_EntryLargerThanItsListedSize_FailsAndWritesNothing(string backend)
    {
        string archive = TarWriteLimitTests.StreamedZipInGzip(_temp.Path);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().ContainSingle();
        result.CreatedFiles.Should().BeEmpty();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // T-F579: the tar.exe and helper legs pin their backend; only the .NET leg reads in-process.
    // T-F579: what the backends after a .NET decline read here, as a service asks it.
    internal static readonly Func<Task<TarCapabilities>> ThisTarExe = () => new TarSandboxedService(new GroupPolicyOptions()).KnownCapabilitiesAsync();

    internal static TarSandboxedService Service(string backend) =>
        new(new GroupPolicyOptions()) { Helper = backend == Helper ? Setup.Value : null, InProcessReading = backend == DotNet };

    private static AntivirusScanService Antivirus(string backend, FakeAmsiScanner scanner) =>
        new(new TarCapabilities(), groupPolicyOptions: new GroupPolicyOptions(), () => scanner, providerState: () => AmsiProviderState.Usable)
        {
            Helper = backend == Helper ? Setup.Value : null,
            InProcessReading = backend == DotNet,
        };

    // T-F579: a test of the .NET leg proves nothing if .NET left the archive to another backend.
    internal static async Task ShouldBeReadByAsync(string backend, string archive)
    {
        if (backend != DotNet)
            return;
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None);
        reader.Should().BeOfType<DotNetTarReader>("the .NET leg must be read by .NET, not by a backend it fell back to");
    }

    private async Task<(ArchiveResult Result, string Dest)> ExtractAsync(
        string backend, string archive, IReadOnlyList<string>? selected = null, Func<string, bool, bool>? filter = null,
        ConflictBehavior onConflict = ConflictBehavior.Rename)
    {
        string dest = Path.Combine(_temp.Path, "dest-" + Path.GetRandomFileName());
        ArchiveResult result = await Service(backend).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = onConflict,
            SelectedEntryPaths = selected,
            EntryFilter = filter,
        });
        return (result, dest);
    }

    private static Dictionary<string, string> Tree(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText);

    // A pax tar, each name stored as UTF-8 in a "path" record; a null content is a folder.
    private string Tar(params (string Name, string? Content)[] entries)
    {
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".tar");
        TarBuilder.WriteTar(path, entries.SelectMany(e => new[]
        {
            TarBuilder.PaxPath(e.Name),
            e.Content is null
                ? new TarBuilder.Entry { Name = "x/", TypeFlag = '5', ModifiedUnixSeconds = 1700000000 }
                : new TarBuilder.Entry { Name = "x", Content = Encoding.UTF8.GetBytes(e.Content), ModifiedUnixSeconds = 1700000000 },
        }));
        return path;
    }

    private static string Gzip(string file)
    {
        string gz = file + ".gz";
        using (FileStream source = File.OpenRead(file))
        using (FileStream target = File.Create(gz))
        using (var gzip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionLevel.Fastest))
            source.CopyTo(gzip);
        return gz;
    }
}
