using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Antivirus;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Antivirus;

// Hand-rolled fake — no mocking library is used anywhere in this repo (matches ExtractionRouterTests'
// own convention). Records every ScanBuffer call so tests can assert both "was this entry scanned"
// and "with what content name/length", and flags specific content names as ThreatDetected so tests
// don't need a real AV or a real EICAR buffer to exercise the ThreatDetected branch.
// Not file-scoped (unlike ExtractionRouterTests' fakes) — this class is used as an explicit
// parameter type in CreateService's signature below, which file-local types cannot be (CS9051).
internal sealed class FakeAmsiScanner : IAmsiScanner
{
    public HashSet<string> DetectedContentNames { get; } = [with(StringComparer.Ordinal)];
    public List<(string ContentName, int Length)> Calls { get; } = [];

    // T-F194: the exact bytes handed to AMSI — name+length alone would pass for same-length
    // garbage from a wrong-but-accepted ZipCrypto password, the exact bug class being guarded.
    public Dictionary<string, byte[]> ScannedContent { get; } = [with(StringComparer.Ordinal)];
    public bool Disposed { get; private set; }

    // T-F506: the buffer itself, to see what the service does with it after the scan.
    public Dictionary<string, ReadOnlyMemory<byte>> Buffers { get; } = [with(StringComparer.Ordinal)];

    // T-F247: entries whose scan fails the way a real AmsiScanBuffer failure surfaces.
    public HashSet<string> FailingContentNames { get; } = [with(StringComparer.Ordinal)];

    // T-F446: entries an administrator policy blocks, as AmsiScanner reports AMSI_RESULT_BLOCKED_BY_ADMIN.
    public HashSet<string> BlockedContentNames { get; } = [with(StringComparer.Ordinal)];

    // T-F427: AMSI stops being ready after this many scans, as it did on the dev machine.
    public int? NotReadyAfterCalls { get; init; }

    public (ThreatVerdict Verdict, string? ThreatName) ScanBuffer(ReadOnlyMemory<byte> buffer, int length, string contentName)
    {
        // T-F247: the real AmsiScanBuffer rejects a zero-length buffer with E_INVALIDARG, which
        // AmsiScanner turns into this exception — the fake does the same.
        if (length == 0 || FailingContentNames.Contains(contentName))
            throw new InvalidOperationException("AmsiScanBuffer failed (HRESULT 0x80070057).");
        if (Calls.Count >= NotReadyAfterCalls)
            throw new InvalidOperationException("AmsiScanBuffer failed (HRESULT 0x80070015).");
        Calls.Add((contentName, length));
        ScannedContent[contentName] = buffer[..length].ToArray();
        Buffers[contentName] = buffer;
        if (BlockedContentNames.Contains(contentName))
            return (ThreatVerdict.Inconclusive, null);
        return DetectedContentNames.Contains(contentName)
            ? (ThreatVerdict.ThreatDetected, "Fake-Test-Threat")
            : (ThreatVerdict.Clean, null);
    }

    public void Dispose() => Disposed = true;
}

public sealed class AntivirusScanServiceTests : IDisposable
{
    // System.Progress<T> posts its callback via SynchronizationContext/ThreadPool, so it can fire
    // after an assertion already ran — a synchronous fake avoids that race entirely (same fix
    // AggregateProgressStreamTests already established for this exact issue).
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static readonly TarCapabilities NoTarSupport = new();

    private string CreateZip(string name, params (string EntryName, string Content)[] entries)
    {
        string path = Path.Combine(_temp.Path, name);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string? entryName, string? content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName);
            using Stream stream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
        return path;
    }

    private string WriteRar(string name)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
        return path;
    }

    private static AntivirusScanService CreateService(
        FakeAmsiScanner scanner,
        TarCapabilities? tarCapabilities = null,
        GroupPolicyOptions? policy = null,
        bool providerRegistered = true)
        => new(tarCapabilities ?? NoTarSupport, policy ?? new GroupPolicyOptions(), () => scanner,
            () => providerRegistered ? AmsiProviderState.Usable : AmsiProviderState.None);

    // T-F506: the content handed to AMSI (the plaintext of an encrypted entry) does not stay in memory
    // after its scan - the buffer is zeroed before it goes back.
    [Fact]
    public async Task ScanAsync_AfterTheScan_TheEntrysBytesAreZeroed()
    {
        string zip = CreateZip("secret.zip", ("secret.txt", "plaintext that should not linger"));
        var scanner = new FakeAmsiScanner();

        await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        scanner.ScannedContent["secret.txt"].Should().NotBeEmpty();
        scanner.Buffers["secret.txt"][..scanner.Calls.Single().Length].ToArray().Should().OnlyContain(b => b == 0);
    }

    // T-F506: a large entry gets a buffer of its own size, not the shared pool's next power of two,
    // which the pool then kept (up to 256 MiB) after the scan.
    [Fact]
    public async Task ScanAsync_LargeEntry_GetsABufferOfItsOwnSize_FreedAfterItsScan()
    {
        const int size = 3 * 1024 * 1024 + 1;
        string zip = Path.Combine(_temp.Path, "large.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (Stream stream = archive.CreateEntry("large.bin", CompressionLevel.NoCompression).Open())
            stream.Write(new byte[size]);
        var scanner = new FakeAmsiScanner();

        await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        scanner.Buffers["large.bin"].Length.Should().Be(size);
        // T-F630: left to the garbage collector, such buffers piled up scan after scan.
        Action read = () => _ = scanner.Buffers["large.bin"].Span.Length;
        read.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task ScanAsync_CleanZipArchive_ReturnsClean()
    {
        string zip = CreateZip("clean.zip", ("a.txt", "hello"), ("b.txt", "world"));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        result.Findings.Should().BeEmpty("T-F544: a clean entry is counted, not kept");
        result.CleanEntries.Should().Be(2);
        scanner.Calls.Should().HaveCount(2);
        scanner.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task ScanAsync_ZipArchiveWithDetectedEntry_ReturnsThreatDetectedAndIdentifiesEntry()
    {
        string zip = CreateZip("infected.zip", ("clean.txt", "fine"), ("bad.txt", "eicar-like"));
        var scanner = new FakeAmsiScanner();
        scanner.DetectedContentNames.Add("bad.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle().Which.Should().Match<ThreatFinding>(f => f.EntryPath == "bad.txt" && f.Verdict == ThreatVerdict.ThreatDetected);
        result.CleanEntries.Should().Be(1);
        scanner.Calls.Select(c => c.ContentName).Should().BeEquivalentTo(["clean.txt", "bad.txt"]);
    }

    [Fact]
    public async Task ScanAsync_SelectedEntryPathsSubset_OnlyScansSelectedEntries()
    {
        string zip = CreateZip("multi.zip", ("a.txt", "1"), ("b.txt", "2"), ("c.txt", "3"));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [zip],
            SelectedEntryPaths = ["b.txt"],
        });

        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(1);
        scanner.Calls.Should().ContainSingle(c => c.ContentName == "b.txt");
    }

    [Fact]
    public async Task ScanAsync_ZipWithZeroByteEntry_ReportsItCleanWithoutScanningAndScansTheRest()
    {
        string zip = CreateZip("withempty.zip", ("a.txt", "hello"), ("empty.txt", ""));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(2, "the empty entry is clean without a scan, a.txt is scanned");
        scanner.Calls.Should().ContainSingle().Which.ContentName.Should().Be("a.txt");
    }

    // T-F492: on .NET 11 entry.Open() throws on the read that reaches the declared size when the
    // CRC-32 differs, so the last chunk is never handed to AMSI: that entry must not read as Clean.
    [Fact]
    public async Task ScanAsync_EntryWithWrongCrc_ThatEntryInconclusiveNeverClean()
    {
        string zip = CreateZip("badcrc.zip", ("ok.txt", "fine"), ("bad.txt", "content whose crc is patched"));
        byte[] bytes = File.ReadAllBytes(zip);
        byte[] name = Encoding.UTF8.GetBytes("bad.txt");
        for (int i = 0; i + 4 <= bytes.Length; i++)
        {
            uint sig = BitConverter.ToUInt32(bytes, i);
            if (sig == 0x04034b50 && bytes.AsSpan(i + 30).StartsWith(name))
                BitConverter.GetBytes(0xDEADBEEFu).CopyTo(bytes, i + 14);
            else if (sig == 0x02014b50 && bytes.AsSpan(i + 46).StartsWith(name))
                BitConverter.GetBytes(0xDEADBEEFu).CopyTo(bytes, i + 16);
        }
        File.WriteAllBytes(zip, bytes);
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle().Which.Should().Match<ThreatFinding>(f => f.EntryPath == "bad.txt" && f.Verdict == ThreatVerdict.Inconclusive);
        result.CleanEntries.Should().Be(1, "ok.txt");
    }

    [Fact]
    public async Task ScanAsync_ScannerFailsOnOneEntry_ThatEntryInconclusiveAndTheRestScanned()
    {
        string zip = CreateZip("fails.zip", ("a.txt", "hello"), ("bad.txt", "boom"), ("c.txt", "world"));
        var scanner = new FakeAmsiScanner();
        scanner.FailingContentNames.Add("bad.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        ThreatFinding failed = result.Findings.Should().ContainSingle(f => f.EntryPath == "bad.txt").Subject;
        failed.Verdict.Should().Be(ThreatVerdict.Inconclusive);
        failed.Reason.Should().Contain("0x80070057");
        result.CleanEntries.Should().Be(2);
        scanner.Calls.Select(c => c.ContentName).Should().BeEquivalentTo(["a.txt", "c.txt"]);
    }

    // T-F446: a policy block is no clean verdict; it is that entry's own Inconclusive, with its reason.
    [Fact]
    public async Task ScanAsync_PolicyBlocksOneEntry_ThatEntryInconclusiveWithItsReason()
    {
        string zip = CreateZip("blocked.zip", ("a.txt", "hello"), ("blocked.ps1", "x"), ("c.txt", "world"));
        var scanner = new FakeAmsiScanner();
        scanner.BlockedContentNames.Add("blocked.ps1");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        ThreatFinding blocked = result.Findings.Should().ContainSingle(f => f.EntryPath == "blocked.ps1").Subject;
        blocked.Verdict.Should().Be(ThreatVerdict.Inconclusive);
        blocked.ReasonText!.Code.Should().Be(MessageCode.ScanEntryBlockedByPolicy);
        blocked.Reason.Should().NotBeNullOrWhiteSpace();
        result.CleanEntries.Should().Be(2);
        scanner.Calls.Select(c => c.ContentName).Should().BeEquivalentTo(["a.txt", "blocked.ps1", "c.txt"]);
    }

    [Fact]
    public async Task ScanAsync_PolicyBlockBesideADetection_TheArchiveIsAThreat()
    {
        string zip = CreateZip("both.zip", ("blocked.ps1", "x"), ("threat.txt", "boom"));
        var scanner = new FakeAmsiScanner();
        scanner.BlockedContentNames.Add("blocked.ps1");
        scanner.DetectedContentNames.Add("threat.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "blocked.ps1").Which.Verdict.Should().Be(ThreatVerdict.Inconclusive);
    }

    [Fact]
    public async Task ScanAsync_AmsiStopsBeingReadyMidScan_TheThreatIsInconclusiveNeverClean()
    {
        string zip = CreateZip("notready.zip", ("a.txt", "hello"), ("threat.txt", "boom"), ("c.txt", "world"));
        var scanner = new FakeAmsiScanner { NotReadyAfterCalls = 1 };
        scanner.DetectedContentNames.Add("threat.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        ThreatFinding threat = result.Findings.Should().ContainSingle(f => f.EntryPath == "threat.txt").Subject;
        threat.Verdict.Should().Be(ThreatVerdict.Inconclusive);
        threat.ReasonText!.Code.Should().Be(MessageCode.ScanEntryFailed);
        threat.Reason.Should().Contain("0x80070015");
        result.Findings.Should().ContainSingle(f => f.EntryPath == "c.txt").Which.Verdict.Should().Be(ThreatVerdict.Inconclusive);
        scanner.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task ScanAsync_EntryLargerThanCap_ReturnsInconclusiveWithoutCallingScanner()
    {
        string zip = CreateZip("dummy.zip", ("placeholder.txt", "x"));
        // Overwrite with a real oversized entry rather than trying to synthesize AntivirusScanService's
        // internal constant from the test — write one entry whose declared Length exceeds the cap by
        // actually writing that many bytes (kept small enough not to slow the suite down: a 1-byte
        // over-cap write would work too, but a clearly-oversized value makes intent obvious).
        string oversizedZip = Path.Combine(_temp.Path, "oversized.zip");
        using (ZipArchive archive = ZipFile.Open(oversizedZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("huge.bin", CompressionLevel.NoCompression);
            using Stream stream = entry.Open();
            byte[] chunk = new byte[1024 * 1024];
            long remaining = AntivirusScanService.MaxScannableEntryBytes + 1;
            while (remaining > 0)
            {
                int toWrite = (int)Math.Min(chunk.Length, remaining);
                stream.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }
        }

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [oversizedZip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "huge.bin"
            && f.Verdict == ThreatVerdict.Inconclusive
            && f.Reason!.Contains("larger than"));
        scanner.Calls.Should().BeEmpty("an oversized entry must never be buffered into memory for scanning");
    }

    // T-F186 (test-coverage audit): the boundary companion to the over-cap test above — proves an
    // entry exactly AT the cap (MaxScannableEntryBytes itself; the real check is a strict `>`) is
    // still scanned, not skipped, closing the other side of T-F151's 64->256 MiB cap raise.
    // Real-bytes-written, matching the existing over-cap test's own established cost/precedent
    // (not tagged Slow there either) rather than a synthetic size that wouldn't exercise the real
    // comparison meaningfully.
    [Fact]
    public async Task ScanAsync_EntryExactlyAtCap_IsScannedNotSkipped()
    {
        string atCapZip = Path.Combine(_temp.Path, "at-cap.zip");
        using (ZipArchive archive = ZipFile.Open(atCapZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("at-cap.bin", CompressionLevel.NoCompression);
            using Stream stream = entry.Open();
            byte[] chunk = new byte[1024 * 1024];
            long remaining = AntivirusScanService.MaxScannableEntryBytes;
            while (remaining > 0)
            {
                int toWrite = (int)Math.Min(chunk.Length, remaining);
                stream.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }
        }

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [atCapZip] });

        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(1);
        scanner.Calls.Should().ContainSingle(c => c.ContentName == "at-cap.bin"
            && c.Length == AntivirusScanService.MaxScannableEntryBytes,
            "an entry exactly at the cap must still be buffered and scanned, not skipped");
    }

    // T-F449: a scan of no archives at all scanned nothing - Clean would be "nothing found" for it.
    [Fact]
    public async Task ScanAsync_NoArchives_IsInconclusiveNotClean()
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().BeEmpty();
        scanner.Calls.Should().BeEmpty();
    }

    // T-F449's other side: an archive that holds no entries was read whole, and nothing in it is a threat.
    [Fact]
    public async Task ScanAsync_ArchiveWithNoEntries_StaysClean()
    {
        string zip = CreateZip("nothing.zip");
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        scanner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanAsync_NoProviderRegistered_ReturnsInconclusiveForEveryArchiveWithoutScanning()
    {
        string zip = CreateZip("clean.zip", ("a.txt", "hello"));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner, providerRegistered: false);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.ArchivePath == zip
            && f.Verdict == ThreatVerdict.Inconclusive
            && f.Reason!.Contains("No antivirus"));
        scanner.Calls.Should().BeEmpty("no provider means AmsiScanBuffer must never be called at all");
    }

    // T-F448: the only registered provider is one measured to answer Clean for EICAR (Trend
    // Micro 17.9), so its Clean would be no verdict: every archive is Inconclusive, unscanned.
    [Fact]
    public async Task ScanAsync_OnlyNonReportingProvider_ReturnsInconclusiveForEveryArchiveWithoutScanning()
    {
        string zip = CreateZip("eicar.zip", ("a.txt", "hello"));
        string tar = Path.Combine(_temp.Path, "other.tar");
        byte[] header = new byte[512];
        "ustar"u8.CopyTo(header.AsSpan(257));
        File.WriteAllBytes(tar, header);
        var scanner = new FakeAmsiScanner();
        int scannersCreated = 0;
        var service = new AntivirusScanService(
            LazyTarProbeTests.EverythingSupported, new GroupPolicyOptions(),
            () => { scannersCreated++; return scanner; }, () => AmsiProviderState.OnlyNonReporting);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip, tar] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().HaveCount(2).And.OnlyContain(f => f.EntryPath == null
            && f.Verdict == ThreatVerdict.Inconclusive
            && f.ReasonText!.Code == MessageCode.ScanProviderDoesNotReport);
        result.Findings.Select(f => f.ArchivePath).Should().BeEquivalentTo([zip, tar]);
        result.Findings.Should().NotContain(f => f.Verdict == ThreatVerdict.Clean);
        scannersCreated.Should().Be(0, "no AMSI session is opened for a provider whose Clean means nothing");
        scanner.Calls.Should().BeEmpty();
    }

    // As ArchiveCreationRouter: a scan started on the App's UI thread ran its synchronous part there (2026-12-04).
    [Fact]
    public async Task ScanAsync_CalledOnAUiContext_RunsOffIt()
    {
        string zip = CreateZip("ui.zip", ("a.txt", "hello"));
        var scanner = new FakeAmsiScanner();
        SynchronizationContext? seen = null;
        var service = new AntivirusScanService(
            LazyTarProbeTests.EverythingSupported, new GroupPolicyOptions(),
            () => scanner, () => { seen ??= SynchronizationContext.Current; return AmsiProviderState.Usable; });
        var uiContext = new SynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<ThreatScanResult> run;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            run = service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        await run;

        scanner.Calls.Should().NotBeEmpty();
        seen.Should().NotBeSameAs(uiContext);
    }

    [Fact]
    public async Task ScanAsync_UsableProviderState_ScansAsBefore()
    {
        string zip = CreateZip("clean.zip", ("a.txt", "hello"));
        var scanner = new FakeAmsiScanner();
        var service = new AntivirusScanService(
            NoTarSupport, new GroupPolicyOptions(), () => scanner, () => AmsiProviderState.Usable);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        scanner.Calls.Should().ContainSingle(c => c.ContentName == "a.txt");
    }

    // T-F529 review: an archive refused by the counting walk was left open until the GC ran - the
    // user, told it cannot be read, could not delete it.
    [Fact]
    public async Task ScanAsync_ArchiveRefusedWhileCounted_IsClosedBeforeTheResult()
    {
        string zip = CreateZip("short.zip", ("a.txt", "hello"), ("b.txt", "world"));
        byte[] bytes = File.ReadAllBytes(zip);
        bytes[^14] = 3;
        bytes[^12] = 3;
        File.WriteAllBytes(zip, bytes);

        ThreatScanResult result = await CreateService(new FakeAmsiScanner()).ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        FluentActions.Invoking(() => File.Delete(zip)).Should().NotThrow();
    }

    [Fact]
    public async Task ScanAsync_BlockedFormatPolicy_ReturnsInconclusiveWithGroupPolicyReason()
    {
        string zip = CreateZip("blocked.zip", ("a.txt", "hello"));
        var scanner = new FakeAmsiScanner();
        var policy = new GroupPolicyOptions { BlockedFormats = ["zip"] };
        AntivirusScanService service = CreateService(scanner, policy: policy);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.ArchivePath == zip && f.Reason!.Contains("Group Policy"));
        scanner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanAsync_TarFormatWithoutCapabilities_ReturnsInconclusiveWithUnsupportedReason()
    {
        string rar = WriteRar("only.rar");
        var scanner = new FakeAmsiScanner();
        // T-F450: a tar.exe that named its version, too old for RAR; no version at all has its own reason.
        TarCapabilities windows10 = TarVersionParser.Parse("bsdtar 3.5.2 - libarchive 3.5.2 zlib/1.2.5.f-ipp ");
        AntivirusScanService service = CreateService(scanner, tarCapabilities: windows10);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [rar] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.ArchivePath == rar && f.Reason!.Contains("RAR"));
        scanner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanAsync_UnrecognizedFile_ReturnsInconclusiveInsteadOfThrowing()
    {
        string garbage = Path.Combine(_temp.Path, "not-an-archive.zip");
        File.WriteAllBytes(garbage, [1, 2, 3, 4, 5]);
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [garbage] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.ArchivePath == garbage && f.EntryPath == null);
    }

    [Fact]
    public async Task ScanAsync_ReportsProgressAsArchivesComplete()
    {
        string zip1 = CreateZip("a.zip", ("x.txt", "1"));
        string zip2 = CreateZip("b.zip", ("y.txt", "2"));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);
        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(reports.Add);

        await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip1, zip2] }, progress);

        reports.Should().NotBeEmpty();
        reports[^1].Percent.Should().Be(100);
        reports.Select(r => r.Percent).Should().BeInAscendingOrder(
            "progress must never regress between archives in a multi-archive selection");
    }

    // Regression test for a real UX gap: progress used to be reported once per ARCHIVE, so a
    // single-archive scan (the common case — Explorer single selection, Archive Browser's button)
    // produced exactly one report at the very end (100%) and nothing while it was actually
    // running. Confirmed failing against a revert of the per-entry reportProgress plumbing before
    // being left passing, per this project's own regression-test discipline.
    [Fact]
    public async Task ScanAsync_SingleArchiveWithMultipleEntries_ReportsRealIntermediateProgress()
    {
        string zip = CreateZip("multi.zip", ("a.txt", "1"), ("b.txt", "2"), ("c.txt", "3"), ("d.txt", "4"));
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);
        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(reports.Add);

        await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] }, progress);

        reports.Count.Should().BeGreaterThan(1,
            "a 4-entry single-archive scan must report progress as each entry finishes, not just once at the end");
        reports.Should().Contain(r => r.Percent > 0 && r.Percent < 100,
            "at least one report must show real intermediate progress, not just a jump from nothing to 100%");
        reports[^1].Percent.Should().Be(100);
        reports.Select(r => r.Percent).Should().BeInAscendingOrder();
    }

    // ── T-F194: password-protected ZIP entries ───────────────────────────────

    private const string RealPassword = "testpassword";

    private static Func<PasswordPromptInfo, Task<PasswordDecision>> FixedPassword(string password, bool applyToRemaining = false) =>
        _ => Task.FromResult(new PasswordDecision { Password = password, ApplyToRemaining = applyToRemaining });

    private static byte[] CompressibleBytes() =>
        File.ReadAllBytes(Path.Combine(FixtureHelper.FilesDir, "compressible.txt"));

    [Fact]
    public async Task ScanAsync_EncryptedZipNoResolver_ReportsPasswordProtectedInconclusiveWithoutScanning()
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "compressible.txt"
            && f.Verdict == ThreatVerdict.Inconclusive
            && f.Reason!.Contains("password-protected"));
        scanner.Calls.Should().BeEmpty();
    }

    // T-F521: a damaged encrypted ZIP is unreadable, not a reason to ask for a password.
    [Fact]
    public async Task ScanAsync_EncryptedLocalHeaderPastTheEnd_ReportsUnreadableWithoutAskingForAPassword()
    {
        string path = Path.Combine(_temp.Path, "damaged_encrypted.zip");
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("encrypted_aes256.zip"));
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 42), 0x7FFF_0000u);
        File.WriteAllBytes(path, bytes);
        int asked = 0;
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [path],
            ResolvePasswordAsync = _ => { asked++; return Task.FromResult(new PasswordDecision { Password = RealPassword }); },
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Select(f => f.ReasonText!.Code).Should().Equal(MessageCode.ScanCannotReadArchive, MessageCode.ScanCannotReadEntry);
        result.Findings[0].ReasonText!.English.Should().NotContain("past the end");
        asked.Should().Be(0);
        scanner.Calls.Should().BeEmpty();
    }

    // The reviewer of batch 5g: a damaged encrypted record must not hide what the plain entries hold.
    [Fact]
    public async Task ScanAsync_DamagedEncryptedRecordBesidePlainEntries_StillScansThePlainOnes()
    {
        string path = Path.Combine(_temp.Path, "damaged_mixed.zip");
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("mixed_encrypted_and_plain.zip"));
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        while ((System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 8)) & 1) == 0)
            central += 46 + System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 28))
                + System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 30))
                + System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 32));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 42), 0x7FFF_0000u);
        File.WriteAllBytes(path, bytes);
        int asked = 0;
        var scanner = new FakeAmsiScanner();
        scanner.DetectedContentNames.Add("readme.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [path],
            ResolvePasswordAsync = _ => { asked++; return Task.FromResult(new PasswordDecision { Password = RealPassword }); },
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        scanner.Calls.Select(c => c.ContentName).Should().Contain("readme.txt");
        asked.Should().Be(0);
        result.Findings.Should().Contain(f => f.ReasonText != null && f.ReasonText.Code == MessageCode.ScanCannotReadArchive);
        result.Findings.Select(f => f.ReasonText == null ? "" : f.ReasonText.English).Should().NotContain(r => r.Contains("past the end"));
    }

    [Theory]
    [InlineData("encrypted_aes256.zip")]
    [InlineData("encrypted_aes128.zip")]
    [InlineData("encrypted_aes256_ae1.zip")]
    [InlineData("encrypted_zipcrypto_real.zip")]
    [InlineData("encrypted_zipcrypto_store.zip")]
    public async Task ScanAsync_EncryptedZipCorrectPassword_ScansByteExactDecryptedPlaintext(string fixtureName)
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive(fixtureName)],
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        scanner.ScannedContent["compressible.txt"].Should().Equal(CompressibleBytes());
    }

    [Fact]
    public async Task ScanAsync_EncryptedZipCorrectPassword_ThreatInDecryptedEntryIsDetected()
    {
        var scanner = new FakeAmsiScanner();
        scanner.DetectedContentNames.Add("compressible.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "compressible.txt" && f.Verdict == ThreatVerdict.ThreatDetected);
    }

    [Fact]
    public async Task ScanAsync_MixedArchiveCorrectPassword_ScansBothEntriesAndPromptsOnce()
    {
        int prompts = 0;
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("mixed_encrypted_and_plain.zip")],
            ResolvePasswordAsync = _ =>
            {
                prompts++;
                return Task.FromResult(new PasswordDecision { Password = RealPassword });
            },
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        prompts.Should().Be(1);
        scanner.ScannedContent.Keys.Should().BeEquivalentTo(["readme.txt", "compressible.txt"]);
        scanner.ScannedContent["compressible.txt"].Should().Equal(CompressibleBytes());
    }

    [Fact]
    public async Task ScanAsync_WrongPasswordEveryAttempt_ReportsInconclusiveAfterThreePrompts()
    {
        int prompts = 0;
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            ResolvePasswordAsync = _ =>
            {
                prompts++;
                return Task.FromResult(new PasswordDecision { Password = "definitely-wrong" });
            },
        });

        prompts.Should().Be(3);
        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.Reason!.Contains("password-protected"));
        scanner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanAsync_UserCancelsPasswordPrompt_ReportsInconclusiveWithoutScanning()
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = null }),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        scanner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanAsync_ApplyToRemainingAcrossTwoArchives_PromptsOnce()
    {
        string a = Path.Combine(_temp.Path, "a.zip");
        string b = Path.Combine(_temp.Path, "b.zip");
        File.Copy(FixtureHelper.Archive("encrypted_aes256.zip"), a);
        File.Copy(FixtureHelper.Archive("encrypted_aes256.zip"), b);
        int prompts = 0;
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [a, b],
            ResolvePasswordAsync = _ =>
            {
                prompts++;
                return Task.FromResult(new PasswordDecision { Password = RealPassword, ApplyToRemaining = true });
            },
        });

        prompts.Should().Be(1);
        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        scanner.Calls.Should().HaveCount(2);
    }

    // ZipCrypto's password check is a single byte, so ~1 in 256 wrong passwords passes it and
    // decrypts to garbage. "wrong103" is such a collision for encrypted_zipcrypto_store.zip (found
    // offline by brute-forcing the check byte). Store method, deliberately: under Deflate, garbage
    // usually dies in DeflateStream and would pass this test by luck. Only the trailer CRC-32
    // (never reached if the scan stops at exactly entry.Length bytes) can tell — so this must
    // never come back Clean. T-F243: for this small entry the password is now rejected at prompt
    // time; the above-limit case that still reaches the scan is
    // ZipArchiveServiceZipCryptoCompatTests.ScanAsync_LargeEntry_CheckByteCollidingWrongPassword_IsNeverReportedClean.
    [Fact]
    public async Task ScanAsync_ZipCryptoCheckByteCollidingWrongPassword_IsNeverReportedClean()
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_zipcrypto_store.zip")],
            ResolvePasswordAsync = FixedPassword("wrong103"),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "compressible.txt"
            && f.Verdict == ThreatVerdict.Inconclusive);
    }

    [Fact]
    public async Task ScanAsync_Bzip2UnderAesCorrectPassword_ReportsInconclusiveWithoutThrowing()
    {
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_bzip2.zip")],
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.Reason!.Contains("unsupported compression method"));
        scanner.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData((ushort)200)]
    [InlineData((ushort)2)]
    public async Task ScanAsync_MalformedAesExtraRecord_ReportsInconclusiveWithoutThrowing(ushort declaredSize)
    {
        string path = MalformedAesExtraFixture.Create(_temp.Path, declaredSize);
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [path],
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        scanner.Calls.Should().BeEmpty();
    }

    // EncryptedZipEntryReader buffers the whole ciphertext sized by the LOCAL header's compressed
    // size — attacker-controlled independently of the central directory. A 300 MiB claim on a
    // ~41 KB file must end Inconclusive (never Clean, never a throw); the allocation bound itself
    // is pinned by EncryptedZipEntryReaderTests' own beyond-file-end test.
    [Fact]
    public async Task ScanAsync_EncryptedEntryLocalHeaderSizeBeyondFileEnd_ReportsInconclusiveWithoutScanning()
    {
        string patched = Path.Combine(_temp.Path, "oversized_local.zip");
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("encrypted_aes256.zip"));
        BitConverter.GetBytes(300u * 1024 * 1024).CopyTo(bytes, 18);
        File.WriteAllBytes(patched, bytes);
        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [patched],
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.Verdict == ThreatVerdict.Inconclusive);
        scanner.Calls.Should().BeEmpty();
    }
}

/// <summary>
/// T-F194: real EICAR, AES-256-encrypted (encrypted_aes256_eicar.zip — built with 7za from stdin
/// so no plaintext EICAR file ever touched disk; the committed ciphertext carries no EICAR
/// signature for Defender to quarantine). Proves the decrypted plaintext actually reaches the real
/// AMSI provider — the gap this task closes — and that without a password it stays Inconclusive.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AntivirusScanServiceEncryptedEicarTests
{
    // T-F247: against the real AMSI provider an empty entry used to throw out of ScanAsync
    // (AmsiScanBuffer E_INVALIDARG on a zero-length buffer).
    [SkipIfAmsiScanUnavailable]
    public async Task ScanAsync_RealAmsi_ZipWithZeroByteEntry_ReturnsCleanWithoutThrowing()
    {
        using var temp = new TempDirectory();
        string zip = Path.Combine(temp.Path, "withempty.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (StreamWriter writer = new(archive.CreateEntry("a.txt").Open()))
                writer.Write("hello");
            archive.CreateEntry("empty.txt");
        }
        var service = new AntivirusScanService(new TarCapabilities(), new GroupPolicyOptions());

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [zip] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(2);
    }

    [SkipIfAmsiScanUnavailable]
    public async Task ScanAsync_RealEicarInEncryptedZip_CorrectPassword_ReturnsThreatDetected()
    {
        var service = new AntivirusScanService(new TarCapabilities(), new GroupPolicyOptions());

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_eicar.zip")],
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = "testpassword" }),
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle(f => f.EntryPath == "eicar.txt" && f.Verdict == ThreatVerdict.ThreatDetected);
    }

    [SkipIfAmsiScanUnavailable]
    public async Task ScanAsync_RealEicarInEncryptedZip_NoPassword_ReturnsInconclusiveNeverClean()
    {
        var service = new AntivirusScanService(new TarCapabilities(), new GroupPolicyOptions());

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_eicar.zip")],
        });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
    }
}
