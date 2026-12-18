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

    public static TheoryData<string, ArchiveFormat> Codecs => new()
    {
        { "-J", ArchiveFormat.Xz },
        { "-j", ArchiveFormat.Bz2 },
        { "--lzma", ArchiveFormat.Lzma },
        { "--lzip", ArchiveFormat.Lzip },
        { "-Z", ArchiveFormat.Compress },
    };

    private static readonly string Composed = "caf" + Text(0x00E9) + ".txt";
    private static readonly string Decomposed = "cafe" + Text(0x0301) + ".txt";

    // --- Happy path ---

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Extract_NamesInBothForms_LandAsStored(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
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

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task List_GivesTheNamesAsStored(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
        string archive = Compressed(flag, (Decomposed, "nfd"), ("plain.txt", "plain"));

        ArchiveListResult listed = await Service().ListEntriesAsync(archive);

        listed.Success.Should().BeTrue(listed.ErrorMessage);
        listed.Entries.Select(e => e.Path).Should().Equal(Decomposed, "plain.txt");
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Test_Passes_AndSaysWhatItCouldNotCheck(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
        string archive = Compressed(flag, (Decomposed, "nfd"), ("big.bin", new string('x', 2 << 20)));
        var reports = new List<ProgressReport>();

        ArchiveResult result = await Service().TestAsync([archive], new SyncProgress(reports.Add));

        result.Errors.Should().BeEmpty();
        bool structureOnly = result.Warnings.Any(w => w.Message.Contains("structure", StringComparison.OrdinalIgnoreCase));
        structureOnly.Should().Be(format is ArchiveFormat.Lzma or ArchiveFormat.Compress, "lzma and .Z carry no checksum of the data");
        reports.Should().NotBeEmpty("the bar follows the compressed bytes the helper read");
    }

    [Fact]
    public async Task Extract_TheArchiveIsHeldAgainstWrites_WhileItIsRead()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string archive = Compressed("-J", ("a.txt", "A"));

        using ISandboxedArchiveReader reader = await OpenAsync(archive);

        reader.Should().BeOfType<DotNetTarReader>();
        Action write = () => File.WriteAllBytes(archive, [1, 2, 3]);
        write.Should().Throw<IOException>();
    }

    // --- Security & boundary ---

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Extract_ACutStream_FailsAndWritesNothing(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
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
    [Theory]
    [InlineData("--lzma", ArchiveFormat.Lzma)]
    [InlineData("-Z", ArchiveFormat.Compress)]
    public async Task Open_ATarCutAtAnEntrysBoundary_GoesToTheHelpersOwnReader(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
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

    [Theory]
    [InlineData("-J", ArchiveFormat.Xz)]
    [InlineData("-j", ArchiveFormat.Bz2)]
    [InlineData("--lzip", ArchiveFormat.Lzip)]
    public async Task Extract_AFlippedByte_FailsAndWritesNothing(string flag, ArchiveFormat format)
    {
        if (!Decompresses(format))
            return;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_PastTheBound_Throws(bool helperIgnoresIt)
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 1 << 20)));
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        using var stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), 64 * 1024, CancellationToken.None,
            helperBound: helperIgnoresIt ? long.MaxValue : null);

        Action read = () => stream.CopyTo(Stream.Null);

        read.Should().Throw<SandboxStreamFailedException>();
    }

    [Fact]
    public async Task Test_ATarOfOneVeryCompressibleFile_Passes()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string archive = Compressed("-J", ("zeros.bin", new string('\0', 16 << 20)));

        ArchiveResult result = await Service().TestAsync([archive]);

        new FileInfo(archive).Length.Should().BeLessThan((16 << 20) / ArchiveEntrySecurity.MaxCompressionRatio, "the archive is past the ratio a bare stream is held to");
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_WhatTheHelperWroteInFull_EndsCleanly_WithItsCount()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string tar = Tar(("a.txt", "A"));
        string archive = ExternalTarFixtureBuilder.CompressRaw(tar, "-J");
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        long? whole = null;
        using var stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), long.MaxValue, CancellationToken.None, length => whole = length);
        var copy = new MemoryStream();

        await Task.Run(() => stream.CopyTo(copy)).WaitAsync(TimeSpan.FromMinutes(1));

        copy.ToArray().Should().Equal(File.ReadAllBytes(tar));
        whole.Should().Be(copy.Length);
        stream.CompressedPosition.Should().Be(new FileInfo(archive).Length);
    }

    [Fact]
    public async Task Extract_ATraversalName_IsRefused_AndNothingLands()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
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

    [Fact]
    public async Task AntivirusScan_SeesEachFileUnderItsNameAsStored()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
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
    [Fact]
    public async Task TestAndExtract_ATarXzOfBytesThatDoNotCompress_ReadWhole()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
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
    [Fact]
    public async Task Read_NeverLoadsArchiveintIntoThisProcess()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string archive = Compressed("-J", ("a.txt", "A"));

        ArchiveListResult listed = await Service().ListEntriesAsync(archive);

        listed.Success.Should().BeTrue(listed.ErrorMessage);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        self.Modules.Cast<System.Diagnostics.ProcessModule>().Select(m => m.ModuleName)
            .Should().NotContain(name => string.Equals(name, "archiveint.dll", StringComparison.OrdinalIgnoreCase));
    }

    // --- Error path ---

    // The advisor's trap: a reader blocks for good on a pipe whose write end this process still holds.
    [Fact]
    public async Task Read_AHelperThatEndsAtOnce_FailsInsteadOfHanging()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string archive = Path.Combine(_temp.Path, "garbage.tar.xz");
        File.WriteAllBytes(archive, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, .. Encoding.ASCII.GetBytes(new string('g', 4096))]);
        using TarSandboxScope scope = await TarSandboxScope.CreateAsync(archive, needsOutputDir: false, CancellationToken.None, helperSource: SharedSetup.HelperPath);
        using var stream = HelperDecompression.Start(scope, RawArguments(ArchiveFormat.Xz), long.MaxValue, CancellationToken.None);

        Func<Task> read = () => Task.Run(() => stream.CopyTo(Stream.Null)).WaitAsync(TimeSpan.FromMinutes(1));

        await read.Should().ThrowAsync<SandboxStreamFailedException>();
    }

    [Fact]
    public async Task Open_ABareXz_GoesToTheHelpersOwnReader()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
        string file = Path.Combine(_temp.Path, "notes.txt");
        File.WriteAllText(file, "not a tar");
        string archive = ExternalTarFixtureBuilder.CompressRaw(file, "-J");

        using ISandboxedArchiveReader reader = await OpenAsync(archive);

        reader.Should().BeOfType<HelperReader>();
    }

    [Fact]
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

    [Fact]
    public async Task Open_TarGz_NeverAsksTheGate_AndTarXz_AsksItOnce()
    {
        int probes = 0;
        var gate = new ArchiveintGate(new GroupPolicyOptions(), SharedSetup.HelperPath,
            new ArchiveintGate.HostChecks(() => NativeMachine, _ => NativeMachine, _ => true),
            (_, _) =>
            {
                Interlocked.Increment(ref probes);
                return Task.FromResult(ProbeOf(SharedSetup));
            },
            writerProbe: (_, _) => Task.FromResult(false));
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

        if (!Decompresses(ArchiveFormat.Xz))
            return;
        using (ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            ExternalTarFixtureBuilder.CompressRaw(tar, "-J"), needsOutputDir: false, new ReaderChoice(null, ThisTarExe, Gate: gate), CancellationToken.None))
            reader.Should().BeOfType<DotNetTarReader>();
        probes.Should().Be(1);
    }

    // --- Cancellation ---

    [Fact]
    public async Task Extract_Cancelled_EndsTheHelperAndLeavesNoFolder()
    {
        if (!Decompresses(ArchiveFormat.Xz))
            return;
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

    private static async Task ShouldBeReadByDotNetAsync(string archive)
    {
        using ISandboxedArchiveReader reader = await OpenAsync(archive);
        reader.Should().BeOfType<DotNetTarReader>("the helper only decompresses; .NET reads the tar");
    }

    // Windows 10's archiveint.dll lacks raw and the xz-family filters: there .NET leaves these formats as before.
    private static bool Decompresses(ArchiveFormat format) => HelperFormats.HeadArgumentsFor(format, SharedSetup.Capabilities) is not null;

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
