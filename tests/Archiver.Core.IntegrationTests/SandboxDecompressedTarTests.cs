using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Antivirus;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;
using static Archiver.Core.IntegrationTests.HelperReaderTests;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F622: tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z decompressed by the archive helper in its sandbox
/// (<see cref="HelperDecompression"/>) and read by .NET's TarReader, so a name keeps the form the archive
/// stores it in, which libarchive's own reader composes. Damage, a cut stream, the bound on what a stream
/// decompresses to, a helper that ends early, cancellation, and where .NET leaves the archive.
/// </summary>
[Collection("TarSandbox")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SandboxDecompressedTarTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // Only the codecs the helper decompresses here: Windows 10's archiveint.dll lacks raw and the xz-family
    // filters, and a row it cannot run is left out rather than passed (HelperDecompressesTheory skips a
    // theory none of whose codecs run).
    public static TheoryData<string> Codecs => Decompressed(
        ("-J", ArchiveFormat.Xz), ("-j", ArchiveFormat.Bz2), ("--lzma", ArchiveFormat.Lzma), ("--lzip", ArchiveFormat.Lzip), ("-Z", ArchiveFormat.Compress));

    public static TheoryData<string> Unchecked => Decompressed(("--lzma", ArchiveFormat.Lzma), ("-Z", ArchiveFormat.Compress));

    public static TheoryData<string> Checked => Decompressed(("-J", ArchiveFormat.Xz), ("-j", ArchiveFormat.Bz2), ("--lzip", ArchiveFormat.Lzip));

    private static TheoryData<string> Decompressed(params (string Flag, ArchiveFormat Format)[] codecs)
    {
        var data = new TheoryData<string>();
        foreach ((string flag, _) in codecs.Where(c => HelperDecompressesAvailability.Decompresses(c.Format)))
            data.Add(flag);
        return data;
    }

    private static readonly string Composed = "caf" + Text(0x00E9) + ".txt";
    private static readonly string Decomposed = "cafe" + Text(0x0301) + ".txt";

    // --- Happy path ---

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzma, ArchiveFormat.Lzip, ArchiveFormat.Compress)]
    [MemberData(nameof(Codecs))]
    public async Task Extract_NamesInBothForms_LandAsStored(string flag)
    {
        string archive = Compressed(flag, (Composed, "nfc"), (Decomposed, "nfd"), ("dir/plain.txt", "plain"));

        await ShouldBeReadByDotNetAsync(archive);
        string dest = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [Composed] = "nfc",
            [Decomposed] = "nfd",
            ["dir/plain.txt"] = "plain",
        });
    }

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzma, ArchiveFormat.Lzip, ArchiveFormat.Compress)]
    [MemberData(nameof(Codecs))]
    public async Task List_GivesTheNamesAsStored(string flag)
    {
        string archive = Compressed(flag, (Decomposed, "nfd"), ("plain.txt", "plain"));

        ArchiveListResult listed = await Service().ListEntriesAsync(archive);

        listed.Success.Should().BeTrue(listed.ErrorMessage);
        listed.Entries.Select(e => e.Path).Should().Equal(Decomposed, "plain.txt");
    }

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzma, ArchiveFormat.Lzip, ArchiveFormat.Compress)]
    [MemberData(nameof(Codecs))]
    public async Task Test_Passes_AndSaysWhatItCouldNotCheck(string flag)
    {
        string archive = Compressed(flag, (Decomposed, "nfd"), ("big.bin", new string('x', 2 << 20)));
        var reports = new List<ProgressReport>();

        ArchiveResult result = await Service().TestAsync([archive], new SyncProgress(reports.Add));

        result.Errors.Should().BeEmpty();
        bool structureOnly = result.Warnings.Any(w => w.Message.Contains("structure", StringComparison.OrdinalIgnoreCase));
        structureOnly.Should().Be(flag is "--lzma" or "-Z", "lzma and .Z carry no checksum of the data");
        reports.Should().NotBeEmpty("the bar follows the compressed bytes the helper read");
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_TheArchiveIsHeldAgainstWrites_WhileItIsRead()
    {
        string archive = Compressed("-J", ("a.txt", "A"));

        using ISandboxedArchiveReader reader = await OpenAsync(archive);

        reader.Should().BeOfType<DotNetTarReader>();
        Action write = () => File.WriteAllBytes(archive, [1, 2, 3]);
        write.Should().Throw<IOException>();
    }

    // --- T-F656: the first pass's copy ---

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzma, ArchiveFormat.Lzip, ArchiveFormat.Compress)]
    [MemberData(nameof(Codecs))]
    public async Task Extract_DecompressesTheArchiveOnce_AndLeavesNoCopy(string flag)
    {
        string archive = Compressed(flag, (Composed, "nfc"), ("dir/big.txt", Noise(3 << 20)), ("empty.txt", ""));
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "near")).FullName;
        var read = new Dictionary<string, long>();

        using (ISandboxedArchiveReader reader = await OpenAsync(archive, near))
        {
            DotNetTarReader dotNet = reader.Should().BeOfType<DotNetTarReader>().Subject;
            Directory.GetFiles(near, "*", SearchOption.AllDirectories).Should().ContainSingle("the second pass reads the copy");
            await reader.ScanAsync(CancellationToken.None);
            await reader.SelectForExtractAsync(null, null, CancellationToken.None);
            await dotNet.WriteSelectedAsync((_, entry, copy) =>
            {
                var data = new MemoryStream();
                copy(data);
                read[entry.Name] = data.Length;
            }, null, null, CancellationToken.None);

            dotNet.Decompressions.Should().Be(1);
            Directory.GetFileSystemEntries(near).Should().BeEmpty("the room is free before the files are put in place");
        }

        read.Should().BeEquivalentTo(new Dictionary<string, long> { [Composed] = 3, ["dir/big.txt"] = 3 << 20, ["empty.txt"] = 0 });
    }

    // The antivirus scan reads through the copy too, and it is gone before the files are scanned.
    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task ExtractForScan_DecompressesTheArchiveOnce_AndLeavesNoCopy()
    {
        string noise = Noise(3 << 20);
        string archive = Compressed("-J", ("a.txt", "A"), ("dir/big.txt", noise));
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "scan")).FullName;

        using (ISandboxedArchiveReader reader = await OpenAsync(archive, near))
        {
            await reader.ScanAsync(CancellationToken.None);
            ScanQuarantine scan = await reader.ExtractForScanAsync(null, CancellationToken.None);

            scan.Failure.Should().BeNull();
            scan.Files.ToDictionary(f => f.Name, f => File.ReadAllText(f.Path)).Should().BeEquivalentTo(
                new Dictionary<string, string> { ["a.txt"] = "A", ["dir/big.txt"] = noise });
            reader.Should().BeOfType<DotNetTarReader>().Which.Decompressions.Should().Be(1);
            Directory.GetFiles(near, "tar-*", SearchOption.AllDirectories).Should().BeEmpty();
        }

        Directory.GetFileSystemEntries(near).Should().BeEmpty();
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_NoCopyCanBeMade_DecompressesAgain()
    {
        string archive = Compressed("-J", ("a.txt", "A"), ("b.txt", "B"));
        // A volume that is not there: no copy can be made.
        int files = 0;

        using ISandboxedArchiveReader reader = await OpenAsync(archive, @"\\?\Volume{00000000-0000-0000-0000-000000000000}\x");
        DotNetTarReader dotNet = reader.Should().BeOfType<DotNetTarReader>().Subject;
        await reader.ScanAsync(CancellationToken.None);
        await reader.SelectForExtractAsync(null, null, CancellationToken.None);
        await dotNet.WriteSelectedAsync((_, _, copy) =>
        {
            copy(Stream.Null);
            files++;
        }, null, null, CancellationToken.None);

        files.Should().Be(2);
        dotNet.Decompressions.Should().Be(2);
    }

    // The copy passes its limit in the middle of the first pass: it goes, and the second decompresses.
    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_ACopyDroppedOnTheWay_DecompressesAgain_WithTheSameContent()
    {
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 16 << 20)), ("z.txt", "last"));
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "dropped")).FullName;
        var read = new Dictionary<string, byte[]>();

        using ISandboxedArchiveReader reader = await OpenAsync(archive, near);
        DotNetTarReader dotNet = reader.Should().BeOfType<DotNetTarReader>().Subject;
        await reader.ScanAsync(CancellationToken.None);
        await reader.SelectForExtractAsync(null, null, CancellationToken.None);
        await dotNet.WriteSelectedAsync((_, listed, copy) =>
        {
            var content = new MemoryStream();
            copy(content);
            read[listed.Name] = content.ToArray();
        }, null, null, CancellationToken.None);

        dotNet.Decompressions.Should().Be(2);
        read["zeros.bin"].Should().HaveCount(16 << 20).And.OnlyContain(b => b == 0);
        read["z.txt"].Should().Equal("last"u8.ToArray());
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_ATarPastTheBombRatio_KeepsNoCopy_AndAsksAsBefore()
    {
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 16 << 20)));
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "near")).FullName;
        CompressionBombWarning? asked = null;

        using (await OpenAsync(archive, near))
            Directory.GetFileSystemEntries(near).Should().BeEmpty();
        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = near, Mode = ExtractMode.SingleFolder,
            ConfirmCompressionBombExtraction = warning =>
            {
                asked = warning;
                Directory.GetFileSystemEntries(near).Should().BeEmpty();
                return Task.FromResult(false);
            },
        });

        asked.Should().NotBeNull();
        result.SkippedFiles.Should().ContainSingle();
        Directory.GetFileSystemEntries(near).Should().BeEmpty();
    }

    [HelperDecompressesTheory(ArchiveFormat.Xz)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListAndTest_ReadOnce_AndKeepNoCopy(bool test)
    {
        string archive = Compressed("-J", ("a.txt", "A"));
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "near")).FullName;

        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(archive, needsOutputDir: false,
            new ReaderChoice(null, ThisTarExe, SharedSetup), CancellationToken.None, near,
            test: test ? new DotNetTarReader.TestPass(null, null, null) : null, listing: !test);

        Directory.GetFileSystemEntries(near).Should().BeEmpty();
        reader.Should().BeOfType<DotNetTarReader>().Which.Decompressions.Should().Be(1);
    }

    // What the first pass refuses or leaves to another reader: no copy outlives it.
    [HelperDecompressesTheory(ArchiveFormat.Xz)]
    [InlineData("traversal")]
    [InlineData("cut")]
    [InlineData("not a tar")]
    public async Task Extract_AnArchiveTheFirstPassTurnsDown_LeavesNoCopy(string what)
    {
        string archive = Compressed("-J", ("a.bin", Noise(400_000)), (what == "traversal" ? "../evil.txt" : "b.txt", "E"));
        if (what == "cut")
            File.WriteAllBytes(archive, File.ReadAllBytes(archive)[..200_000]);
        if (what == "not a tar")
        {
            string bare = Path.Combine(_temp.Path, "notes.txt");
            File.WriteAllText(bare, "not a tar");
            archive = ExternalTarFixtureBuilder.CompressRaw(bare, "-J");
        }
        string near = Directory.CreateDirectory(Path.Combine(_temp.Path, "near")).FullName;

        await Service().ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = near, Mode = ExtractMode.SingleFolder });

        Directory.GetFileSystemEntries(near).Select(Path.GetFileName).Should().BeEquivalentTo(what == "not a tar" ? ["notes.txt"] : Array.Empty<string>());
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_CancelledWhileFilesAreWritten_LeavesNoCopy()
    {
        string archive = Compressed("-J", ("a.bin", Noise(4 << 20)), ("b.bin", Noise(4 << 20)));
        string dest = Directory.CreateDirectory(Path.Combine(_temp.Path, "out")).FullName;
        using var cancel = new CancellationTokenSource();
        var progress = new SyncProgress(r =>
        {
            if (r.BytesTransferred > 0)
                cancel.Cancel();
        });

        Func<Task> extract = () => Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        }, progress, cancel.Token).WaitAsync(TimeSpan.FromMinutes(2));

        await extract.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFileSystemEntries(dest).Should().BeEmpty();
    }

    // --- Security & boundary ---

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzma, ArchiveFormat.Lzip, ArchiveFormat.Compress)]
    [MemberData(nameof(Codecs))]
    public async Task Extract_ACutStream_FailsAndWritesNothing(string flag)
    {
        string archive = Compressed(flag, ("a.bin", Noise(400_000)), ("b.bin", Noise(400_000)));
        byte[] bytes = File.ReadAllBytes(archive);
        File.WriteAllBytes(archive, bytes[..(bytes.Length * 6 / 10)]);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().NotBeEmpty();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // lzma and .Z carry no check, and libarchive reads a tar cut at an entry's boundary as whole (measured,
    // DECISIONS T-F622). .NET refuses it - it wants the end marker - and leaves the archive to the helper's
    // reader, so such an archive reads as it did before T-F622, never more leniently.
    [HelperDecompressesTheory(ArchiveFormat.Lzma, ArchiveFormat.Compress)]
    [MemberData(nameof(Unchecked))]
    public async Task Open_ATarCutAtAnEntrysBoundary_GoesToTheHelpersOwnReader(string flag)
    {
        string tar = Tar(("a.txt", "A"), ("b.txt", "B"));
        byte[] whole = File.ReadAllBytes(tar);
        const int firstEntry = 4 * 512; // its pax header and record, its header, its one data block
        whole.Length.Should().BeGreaterThan(firstEntry);
        whole[firstEntry].Should().NotBe(0, "the second entry starts there");
        File.WriteAllBytes(tar, whole[..firstEntry]);
        string archive = ExternalTarFixtureBuilder.CompressRaw(tar, flag);

        using ISandboxedArchiveReader reader = await OpenAsync(archive);

        reader.Should().BeOfType<HelperReader>();
    }

    [HelperDecompressesTheory(ArchiveFormat.Xz, ArchiveFormat.Bz2, ArchiveFormat.Lzip)]
    [MemberData(nameof(Checked))]
    public async Task Extract_AFlippedByte_FailsAndWritesNothing(string flag)
    {
        string archive = Compressed(flag, ("a.bin", Noise(400_000)), ("b.bin", Noise(400_000)));
        byte[] bytes = File.ReadAllBytes(archive);
        bytes[bytes.Length / 2] ^= 0x55;
        File.WriteAllBytes(archive, bytes);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().NotBeEmpty();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // A later pass may not read more than the first one did: the helper stops at its bound, and Pakko's
    // own count stops a helper that would write past it.
    [HelperDecompressesTheory(ArchiveFormat.Xz)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_PastTheBound_Throws(bool helperIgnoresIt)
    {
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 1 << 20)));
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        using HelperDataStream stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), 64 * 1024, CancellationToken.None,
            helperBound: helperIgnoresIt ? long.MaxValue : null);

        Action read = () => stream.CopyTo(Stream.Null);

        read.Should().Throw<SandboxStreamFailedException>();
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Test_ATarOfOneVeryCompressibleFile_Passes()
    {
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 16 << 20)));

        ArchiveResult result = await Service().TestAsync([archive]);

        new FileInfo(archive).Length.Should().BeLessThan((16 << 20) / ArchiveEntrySecurity.MaxCompressionRatio, "the archive is past the ratio a bare stream is held to");
        result.Errors.Should().BeEmpty();
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Read_WhatTheHelperWroteInFull_EndsCleanly_WithItsCount()
    {
        string tar = Tar(("a.txt", "A"));
        string archive = ExternalTarFixtureBuilder.CompressRaw(tar, "-J");
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        long? whole = null;
        using HelperDataStream stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), long.MaxValue, CancellationToken.None, length => whole = length);
        var copy = new MemoryStream();

        await Task.Run(() => stream.CopyTo(copy)).WaitAsync(TimeSpan.FromMinutes(1));

        copy.ToArray().Should().Equal(File.ReadAllBytes(tar));
        whole.Should().Be(copy.Length);
        stream.CompressedPosition.Should().Be(new FileInfo(archive).Length);
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_ATraversalName_IsRefused_AndNothingLands()
    {
        string archive = Compressed("-J", ("ok.txt", "O"), ("../evil.txt", "E"));
        string dest = Path.Combine(_temp.Path, "out");

        await ShouldBeReadByDotNetAsync(archive);
        ArchiveResult result = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().NotBeEmpty();
        File.Exists(Path.Combine(_temp.Path, "evil.txt")).Should().BeFalse();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task AntivirusScan_SeesEachFileUnderItsNameAsStored()
    {
        string archive = Compressed("-J", (Composed, "clean"), (Decomposed, "EVIL"));
        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        var antivirus = new AntivirusScanService(await ThisTarExe(), groupPolicyOptions: new GroupPolicyOptions(), () => scanner,
            providerState: () => AmsiProviderState.Usable)
        {
            Helper = SharedSetup,
            InProcessReading = true,
        };

        ThreatScanResult result = await antivirus.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archive] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle(f => f.Verdict == ThreatVerdict.ThreatDetected).Which.EntryPath.Should().Be(Decomposed);
    }

    // Progress asks where the helper stands in the archive it reads; asking must not move it. Bytes xz
    // cannot shrink make the helper read the archive in many steps while .NET reads its output.
    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task TestAndExtract_ATarXzOfBytesThatDoNotCompress_ReadWhole()
    {
        byte[] data = new byte[16 << 20];
        new Random(622).NextBytes(data);
        string tar = Path.Combine(_temp.Path, "random.tar");
        using (FileStream file = File.Create(tar))
        using (var writer = new System.Formats.Tar.TarWriter(file, System.Formats.Tar.TarEntryFormat.Pax))
            writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(data) });
        string archive = ExternalTarFixtureBuilder.CompressRaw(tar, "-J");
        string dest = Path.Combine(_temp.Path, "out");

        await ShouldBeReadByDotNetAsync(archive);
        ArchiveResult tested = await Service().TestAsync([archive]);
        ArchiveResult extracted = await Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });

        tested.Errors.Should().BeEmpty();
        extracted.Errors.Should().BeEmpty();
        File.ReadAllBytes(Path.Combine(dest, "big.bin")).Should().Equal(data);
    }

    // The codec runs in the helper's sandbox: Windows' library never loads into Pakko's process.
    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Read_NeverLoadsArchiveintIntoThisProcess()
    {
        string archive = Compressed("-J", ("a.txt", "A"));

        ArchiveListResult listed = await Service().ListEntriesAsync(archive);

        listed.Success.Should().BeTrue(listed.ErrorMessage);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        self.Modules.Cast<System.Diagnostics.ProcessModule>().Select(m => m.ModuleName)
            .Should().NotContain(name => string.Equals(name, "archiveint.dll", StringComparison.OrdinalIgnoreCase));
    }

    // --- Error path ---

    // The advisor's trap: a reader blocks for good on a pipe whose write end this process still holds.
    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Read_AHelperThatEndsAtOnce_FailsInsteadOfHanging()
    {
        string archive = Path.Combine(_temp.Path, "garbage.tar.xz");
        File.WriteAllBytes(archive, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, .. Encoding.ASCII.GetBytes(new string('g', 4096))]);
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        using HelperDataStream stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), long.MaxValue, CancellationToken.None);

        Func<Task> read = () => Task.Run(() => stream.CopyTo(Stream.Null)).WaitAsync(TimeSpan.FromMinutes(1));

        await read.Should().ThrowAsync<SandboxStreamFailedException>();
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Open_ABareXz_GoesToTheHelpersOwnReader()
    {
        string file = Path.Combine(_temp.Path, "notes.txt");
        File.WriteAllText(file, "not a tar");
        string archive = ExternalTarFixtureBuilder.CompressRaw(file, "-J");

        using ISandboxedArchiveReader reader = await OpenAsync(archive);

        reader.Should().BeOfType<HelperReader>();
    }

    [SkipIfFormatUnsupported("xz")]
    public async Task Open_AHelperWithoutRaw_LeavesTheArchiveToIt()
    {
        string archive = Compressed("-J", ("a.txt", "A"));
        var withoutRaw = new HelperSetup(SharedSetup.HelperPath,
            SharedSetup.Capabilities.Where(c => c.Key != "raw").ToDictionary(c => c.Key, c => c.Value));

        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe, withoutRaw), CancellationToken.None);

        reader.Should().NotBeOfType<DotNetTarReader>();
    }

    // --- Misuse ---

    // On any Windows: tar.gz is .NET's alone, the helper never asked.
    [Fact]
    public async Task Open_TarGz_NeverAsksTheGate()
    {
        int probes = 0;
        ArchiveintGate gate = CountingGate(() => Interlocked.Increment(ref probes));
        string tar = Tar(("a.txt", "A"));
        string tarGz = Path.Combine(_temp.Path, "a.tar.gz");
        using (FileStream input = File.OpenRead(tar))
        using (FileStream output = File.Create(tarGz))
        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest))
            input.CopyTo(gzip);

        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            tarGz, needsOutputDir: false, new ReaderChoice(null, ThisTarExe, Gate: gate), CancellationToken.None))
            reader.Should().BeOfType<DotNetTarReader>();
        probes.Should().Be(0, "tar, tar.gz and tar.zst never start the helper while .NET reads them");
    }

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Open_TarXz_AsksTheGateOnce()
    {
        int probes = 0;
        ArchiveintGate gate = CountingGate(() => Interlocked.Increment(ref probes));
        string tar = Tar(("a.txt", "A"));

        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            ExternalTarFixtureBuilder.CompressRaw(tar, "-J"), needsOutputDir: false, new ReaderChoice(null, ThisTarExe, Gate: gate), CancellationToken.None))
            reader.Should().BeOfType<DotNetTarReader>();
        probes.Should().Be(1);
    }

    private static ArchiveintGate CountingGate(Action probed) =>
        new(new GroupPolicyOptions(), SharedSetup.HelperPath,
            new ArchiveintGate.HostChecks(() => NativeMachine, _ => NativeMachine, _ => true),
            (_, _) =>
            {
                probed();
                return Task.FromResult(ProbeOf(SharedSetup));
            },
            writerProbe: (_, _) => Task.FromResult(false));

    // --- Cancellation ---

    [HelperDecompressesFact(ArchiveFormat.Xz)]
    public async Task Extract_Cancelled_EndsTheHelperAndLeavesNoFolder()
    {
        string archive = Compressed("-J", ("big.bin", Noise(48 << 20)));
        string dest = Path.Combine(_temp.Path, "out");
        using var cancel = new CancellationTokenSource();
        var progress = new SyncProgress(_ => cancel.Cancel());

        Func<Task> extract = () => Service().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        }, progress, cancel.Token).WaitAsync(TimeSpan.FromMinutes(2));

        await extract.Should().ThrowAsync<OperationCanceledException>();
        (Directory.Exists(dest) ? Directory.GetFileSystemEntries(dest) : []).Should().BeEmpty();
    }

    // --- Harness ---

    // IMAGE_FILE_MACHINE_AMD64 or _ARM64: the helper is built for the machine the tests run on.
    private static readonly ushort NativeMachine =
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? (ushort)0xAA64 : (ushort)0x8664;

    private static TarSandboxedService Service() =>
        new(new GroupPolicyOptions()) { Helper = SharedSetup, InProcessReading = true };

    private static Task<ISandboxedArchiveReader> OpenAsync(string archive) =>
        ISandboxedArchiveReader.OpenAsync(archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe, SharedSetup), CancellationToken.None);

    // As an extraction opens it, its work beside "near".
    private static Task<ISandboxedArchiveReader> OpenAsync(string archive, string near) =>
        ISandboxedArchiveReader.OpenAsync(archive, needsOutputDir: true, new ReaderChoice(null, ThisTarExe, SharedSetup), CancellationToken.None, near);

    private static async Task ShouldBeReadByDotNetAsync(string archive)
    {
        using ISandboxedArchiveReader reader = await OpenAsync(archive);
        reader.Should().BeOfType<DotNetTarReader>("the helper only decompresses; .NET reads the tar");
    }

    private static IReadOnlyList<string> RawArguments(ArchiveFormat format) => HelperFormats.HeadArgumentsFor(format, SharedSetup.Capabilities)!;

    private static ArchiveHelperOutput ProbeOf(HelperSetup setup)
    {
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Probe);
        output.Feed(Encoding.ASCII.GetBytes("V " + Convert.ToHexString(Encoding.UTF8.GetBytes("libarchive 3.8.9"))));
        foreach (string name in (string[])["tar", "cpio", "7zip", "rar", "rar5", "cab", "iso9660", "ar", "raw", "gzip", "bzip2", "compress", "xz", "lzma", "lzip", "zstd",
            "w-pax_restricted", "w-7zip", "w-raw", "w-gzip", "w-bzip2", "w-xz", "w-lzma", "w-zstd"])
        {
            int? code = setup.Capabilities.GetValueOrDefault(name);
            output.Feed(Encoding.ASCII.GetBytes("C " + name + " " + (code is { } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")));
        }
        output.Feed("D"u8);
        output.Finish(0);
        return output;
    }

    // A pax tar, each name stored as given (UTF-8 in a "path" record), compressed on its own by tar.exe.
    private string Compressed(string flag, params (string Name, string Content)[] entries) =>
        ExternalTarFixtureBuilder.CompressRaw(Tar(entries), flag);

    private string Tar(params (string Name, string Content)[] entries)
    {
        string folder = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "a.tar");
        TarBuilder.WriteTar(path, entries.SelectMany(e => new[]
        {
            TarBuilder.PaxPath(e.Name),
            new TarBuilder.Entry { Name = "x", Content = Encoding.UTF8.GetBytes(e.Content), ModifiedUnixSeconds = 1700000000 },
        }));
        return path;
    }

    private static Dictionary<string, string> Tree(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText);

    // Text that compresses poorly, so a cut or a flipped byte lands inside the data.
    private static string Noise(int length)
    {
        var random = new Random(622);
        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = (char)random.Next('!', '~' + 1);
        return new string(chars);
    }

    private static string Text(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    private sealed class SyncProgress(Action<ProgressReport> report) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => report(value);
    }
}

/// <summary>T-F622: a test that needs the archive helper to decompress a codec, which Windows 10's
/// archiveint.dll (no raw, zlib only) does not; skipped there instead of passing.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class HelperDecompressesFactAttribute : FactAttribute
{
    public HelperDecompressesFactAttribute(params ArchiveFormat[] formats) => Skip = HelperDecompressesAvailability.SkipReason(formats);
}

/// <summary>A theory over codecs; see <see cref="HelperDecompressesFactAttribute"/>. Skipped where the helper
/// decompresses none of them; its data leaves out the ones it does not.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class HelperDecompressesTheoryAttribute : TheoryAttribute
{
    public HelperDecompressesTheoryAttribute(params ArchiveFormat[] formats) => Skip = HelperDecompressesAvailability.SkipReason(formats);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class HelperDecompressesAvailability
{
    internal static bool Decompresses(ArchiveFormat format) => HelperFormats.HeadArgumentsFor(format, SharedSetup.Capabilities) is not null;

    internal static string? SkipReason(IReadOnlyList<ArchiveFormat> formats) =>
        formats.Any(Decompresses) ? null : "the archive helper decompresses none of " + string.Join(", ", formats) + " here";
}
