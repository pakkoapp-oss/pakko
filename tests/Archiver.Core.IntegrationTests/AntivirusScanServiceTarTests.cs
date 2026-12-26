using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Antivirus;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

// Hand-rolled fake — no mocking library is used anywhere in this repo. Duplicated from
// Archiver.Core.Tests' own AntivirusScanServiceTests rather than shared: this project's fakes
// (TarBuilder aside) are consistently per-file, and a real cross-project shared test helper
// library doesn't exist in this repo yet.
internal sealed class FakeAmsiScanner : IAmsiScanner
{
    public HashSet<string> DetectedContentNames { get; } = [with(StringComparer.Ordinal)];
    // T-F171: same-named copies differ only in content.
    public string? DetectedText { get; set; }
    public List<string> ScannedContentNames { get; } = [];
    public bool Disposed { get; private set; }
    // T-F658: what happens on the disk while a file is scanned.
    public Action? OnScan { get; set; }

    public (ThreatVerdict Verdict, string? ThreatName) ScanBuffer(ReadOnlyMemory<byte> buffer, int length, string contentName)
    {
        // T-F247: the real AmsiScanBuffer rejects a zero-length buffer (E_INVALIDARG).
        if (length == 0)
            throw new InvalidOperationException("AmsiScanBuffer failed (HRESULT 0x80070057).");
        ScannedContentNames.Add(contentName);
        OnScan?.Invoke();
        bool textMatch = DetectedText is not null && Encoding.ASCII.GetString(buffer.Span[..length]).Contains(DetectedText, StringComparison.Ordinal);
        return DetectedContentNames.Contains(contentName) || textMatch
            ? (ThreatVerdict.ThreatDetected, "Fake-Test-Threat")
            : (ThreatVerdict.Clean, null);
    }

    public void Dispose() => Disposed = true;
}

/// <summary>
/// T-F146: exercises AntivirusScanService's tar-family path against the real system tar.exe inside
/// the real AppContainer sandbox (TarSandboxScope) — the same machinery T-F49/T-F52's extraction
/// tests already prove, but here stopping at the quarantine "out\" directory instead of moving
/// files to a real destination. [Collection("TarSandbox")] serializes this against every other
/// real-sandbox test class (T-F130) since they all share one AppContainer profile/quarantine root.
/// </summary>
[Collection("TarSandbox")]
public sealed class AntivirusScanServiceTarTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static AntivirusScanService CreateService(FakeAmsiScanner scanner) =>
        new(new TarCapabilities(), groupPolicyOptions: new GroupPolicyOptions(), () => scanner, providerState: () => AmsiProviderState.Usable);

    [Integration]
    public async Task ScanAsync_CleanTarArchive_ReturnsCleanAndScansEveryEntry()
    {
        string archivePath = Path.Combine(_temp.Path, "clean.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
            new TarBuilder.Entry { Name = "sub/b.txt", Content = Encoding.ASCII.GetBytes("world") },
        ]);

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(2);
        scanner.ScannedContentNames.Should().Contain(["a.txt", "sub/b.txt"]);
        scanner.Disposed.Should().BeTrue();
    }

    [Integration]
    public async Task ScanAsync_TarWithZeroByteEntry_ReportsItCleanAndScansTheRest()
    {
        string archivePath = Path.Combine(_temp.Path, "withempty.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
            new TarBuilder.Entry { Name = "empty.txt", Content = [] },
        ]);

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(2);
        scanner.ScannedContentNames.Should().Equal("a.txt");
    }

    // T-F196: a `tar -C dir .` archive used to come back Inconclusive for every entry — the same
    // "./: Can't stat existing object" sandbox failure extraction hit, since the scan extracts
    // into the quarantine exactly the same way.
    [Integration]
    public async Task ScanAsync_DotRootTarGz_ScansEveryFileClean()
    {
        string archivePath = Path.Combine(_temp.Path, "dotroot.tar.gz");
        ExternalTarFixtureBuilder.CreateCompressedTarOfDotRoot(archivePath, "-czf",
            [("a.txt", "hello"), ("sub/b.txt", "world")]);

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Clean);
        scanner.ScannedContentNames.Should().BeEquivalentTo(["a.txt", "sub/b.txt"]);
    }

    [Integration]
    public async Task ScanAsync_TarArchiveWithDetectedEntry_ReturnsThreatDetectedAndIdentifiesEntry()
    {
        string archivePath = Path.Combine(_temp.Path, "infected.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "clean.txt", Content = Encoding.ASCII.GetBytes("fine") },
            new TarBuilder.Entry { Name = "bad.txt", Content = Encoding.ASCII.GetBytes("eicar-like") },
        ]);

        var scanner = new FakeAmsiScanner();
        scanner.DetectedContentNames.Add("bad.txt");
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        result.Findings.Should().ContainSingle().Which.Should().Match<ThreatFinding>(f => f.EntryPath == "bad.txt" && f.Verdict == ThreatVerdict.ThreatDetected);
        result.CleanEntries.Should().Be(1);
        scanner.ScannedContentNames.Should().BeEquivalentTo(["clean.txt", "bad.txt"]);
    }

    // T-F171: extraction now also takes out the first of several same-named copies, so the scan
    // must see it too — a threat hidden behind a clean later copy is not missed.
    [Integration]
    public async Task ScanAsync_DuplicateNames_ScansTheFirstCopyToo()
    {
        string archivePath = Path.Combine(_temp.Path, "dup.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "dup.txt", Content = Encoding.ASCII.GetBytes("EVIL-first") },
            new TarBuilder.Entry { Name = "dup.txt", Content = Encoding.ASCII.GetBytes("fine-last") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected);
        scanner.ScannedContentNames.Should().HaveCount(2);
    }

    [Integration]
    public async Task ScanAsync_SelectedEntryPathsSubset_OnlyScansSelectedEntries()
    {
        string archivePath = Path.Combine(_temp.Path, "multi.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("1") },
            new TarBuilder.Entry { Name = "b.txt", Content = Encoding.ASCII.GetBytes("2") },
            new TarBuilder.Entry { Name = "c.txt", Content = Encoding.ASCII.GetBytes("3") },
        ]);

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions
        {
            ArchivePaths = [archivePath],
            SelectedEntryPaths = ["b.txt"],
        });

        result.Findings.Should().BeEmpty();
        result.CleanEntries.Should().Be(1);
        scanner.ScannedContentNames.Should().ContainSingle().Which.Should().Be("b.txt");
    }

    // T-F49's whole-archive pre-scan (symlink/traversal rejection) applies identically to the scan
    // path — reused directly (ScanForUnsafeEntriesAsync bumped to internal for exactly this), not
    // re-implemented. A rejected archive must become Inconclusive, never an unhandled throw.
    [Integration]
    public async Task ScanAsync_ArchiveWithSymlinkEntry_ReturnsInconclusiveInsteadOfThrowing()
    {
        string archivePath = Path.Combine(_temp.Path, "symlink.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "escape", LinkName = "../../outside.txt", TypeFlag = '2' },
        ]);

        var scanner = new FakeAmsiScanner();
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive);
        result.Findings.Should().ContainSingle(f => f.ArchivePath == archivePath && f.EntryPath == null);
        scanner.ScannedContentNames.Should().BeEmpty();
    }

    // T-F460: a folder entry whose name ends in a space or a dot is made by tar.exe as it is; its
    // files must be scanned, not skipped by a walk that asks Windows for the trimmed name.
    [TarIntegrationTheory]
    [InlineData("d /")]
    [InlineData("d./")]
    [InlineData("a/d /")]
    public async Task ScanAsync_FileInAFolderEndingInSpaceOrDot_IsScanned(string folder)
    {
        string archivePath = Path.Combine(_temp.Path, $"trailing-{folder.Length}-{(int)folder[^2]:x}.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = folder, TypeFlag = '5' },
            new TarBuilder.Entry { Name = folder + "x.txt", Content = Encoding.ASCII.GetBytes("EVIL") },
            new TarBuilder.Entry { Name = "clean.txt", Content = Encoding.ASCII.GetBytes("fine") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
        scanner.ScannedContentNames.Should().HaveCount(2);
    }

    // T-F460 (fresh review): the first of two same-named copies in such a folder is extracted by a
    // second pass, which must make the folder by tar.exe's name for it too, or it scans nothing.
    [TarIntegrationTheory]
    [InlineData("d /")]
    [InlineData("a/d /")]
    public async Task ScanAsync_FirstOfTwoCopiesInAFolderEndingInSpace_IsScanned(string folder)
    {
        string archivePath = Path.Combine(_temp.Path, $"twice-{folder.Length}.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = folder, TypeFlag = '5' },
            new TarBuilder.Entry { Name = folder + "x.txt", Content = Encoding.ASCII.GetBytes("EVIL") },
            new TarBuilder.Entry { Name = folder + "x.txt", Content = Encoding.ASCII.GetBytes("fine") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F460 (fresh review): a selection inside such a folder, as Extract Selected does it.
    [Integration]
    public async Task ScanAsync_SelectionInAFolderEndingInSpace_IsScanned()
    {
        string archivePath = Path.Combine(_temp.Path, "selected-space.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "d /", TypeFlag = '5' },
            new TarBuilder.Entry { Name = "d /x.txt", Content = Encoding.ASCII.GetBytes("EVIL") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        AntivirusScanService service = CreateService(scanner);

        ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath], SelectedEntryPaths = ["d /x.txt"] });

        result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F441's best-fit shapes after #169's first-copy exit check: "caf<e-acute>.txt" and "cafe.txt"
    // list as "cafe.txt" twice, so the scan sees a duplicate group the first-copy pass may not find.
    // Both files are in the main pass, so the threat in either must be found.
    [Integration]
    public async Task ScanAsync_AccentedAndPlainTwinListedAlike_FindsTheThreatInEither()
    {
        foreach (bool evilInAccented in new[] { true, false })
        {
            if (await CollapsingArchiveAsync(evilInAccented ? "acc" : "plain", (accented, plain) =>
                [
                    (accented, evilInAccented ? "EVIL" : "fine"),
                    (plain, evilInAccented ? "fine" : "EVIL"),
                ]) is not { } archivePath)
                return;

            var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
            ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

            result.OverallVerdict.Should().Be(ThreatVerdict.ThreatDetected, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
        }
    }

    // The same accented name stored twice: the first copy comes only from the first-copy pass, which
    // asks tar.exe for the listed (best-fit) name. Never Clean while the first copy holds the threat.
    [Integration]
    public async Task ScanAsync_AccentedNameTwice_ThreatInTheFirstCopy_IsNeverClean()
    {
        if (await CollapsingArchiveAsync("twice", (accented, _) =>
            [
                (accented, "EVIL"),
                (accented, "fine"),
            ]) is not { } archivePath)
            return;

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // Three copies of one name: tar.exe keeps the last, the first-copy pass the first; the middle
    // copy reaches neither. Its threat must not read as Clean (T-F462).
    [Integration]
    public async Task ScanAsync_ThreeCopies_ThreatInTheMiddle_IsNeverClean()
    {
        string archivePath = Path.Combine(_temp.Path, "three-copies.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "x.txt", Content = Encoding.ASCII.GetBytes("one") },
            new TarBuilder.Entry { Name = "x.txt", Content = Encoding.ASCII.GetBytes("EVIL") },
            new TarBuilder.Entry { Name = "x.txt", Content = Encoding.ASCII.GetBytes("three") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F462 (fresh review): tar.exe replaces the file "x" with the folder "x/" listed after it and
    // exits 0 (bsdtar 3.8.9), so the file is never scanned.
    [Integration]
    public async Task ScanAsync_FileReplacedByAFolderOfItsName_IsNeverClean()
    {
        string archivePath = Path.Combine(_temp.Path, "file-then-folder.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "x", Content = Encoding.ASCII.GetBytes("EVIL") },
            new TarBuilder.Entry { Name = "x/", TypeFlag = '5' },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F462 (fresh review): a folder "x /" is a folder of its own beside the file "x", which is
    // scanned; leaving "x" out of the count gave one file of slack, enough to hide the middle copy.
    [Integration]
    public async Task ScanAsync_FileBesideAFolderWithATrailingSpace_ThreatInTheMiddleCopy_IsNeverClean()
    {
        string archivePath = Path.Combine(_temp.Path, "space-folder-slack.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "x /", TypeFlag = '5' },
            new TarBuilder.Entry { Name = "x", Content = Encoding.ASCII.GetBytes("fine") },
            new TarBuilder.Entry { Name = "y.txt", Content = Encoding.ASCII.GetBytes("one") },
            new TarBuilder.Entry { Name = "y.txt", Content = Encoding.ASCII.GetBytes("EVIL") },
            new TarBuilder.Entry { Name = "y.txt", Content = Encoding.ASCII.GetBytes("three") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F462: a best-fit pair lists as one name twice, so the scan sees a duplicate group whose
    // first-copy pass returns a file the main pass already scanned. That copy must not pay for a file
    // lost elsewhere: with the old silent walk (T-F460) the threat in "d /" is never scanned.
    [Integration]
    public async Task ScanAsync_BestFitPairBesideALostFile_IsNeverClean()
    {
        if (await CollapsingArchiveAsync("slack", (accented, plain) =>
            [
                (accented, "fine"),
                (plain, "fine"),
                ("d /x.txt", "EVIL"),
            ]) is not { } archivePath)
            return;

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F462 (fresh review, accepted fail-closed): with any name listed by best fit, no first copy
    // is credited, so a duplicate group elsewhere is not shown to be scanned in full. Per-group
    // judgment is T-F464's; until then this shape is Inconclusive, never Clean.
    [Integration]
    public async Task ScanAsync_BestFitNameBesideADuplicateGroup_IsInconclusive()
    {
        if (await CollapsingArchiveAsync("beside-group", (accented, _) =>
            [
                (accented, "fine"),
                ("y.txt", "one"),
                ("y.txt", "two"),
            ]) is not { } archivePath)
            return;

        ThreatScanResult result = await CreateService(new FakeAmsiScanner()).ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        result.OverallVerdict.Should().Be(ThreatVerdict.Inconclusive, string.Join(" | ", result.Findings.Select(f => f.EntryPath + ": " + f.Verdict)));
    }

    // T-F463: tar.exe writes "a.txt." and "a.txt " as they are, beside "a.txt" (3.8.9 and 3.5.2,
    // measured); a finding names the file that holds the threat, never the clean one Windows'
    // path normalization would turn its name into.
    [Integration]
    public Task ScanAsync_ThreatInANameWithATrailingDot_NamesThatFile() => ThreatInANameWindowsTrimsAsync("a.txt.");

    [Integration]
    public Task ScanAsync_ThreatInANameWithATrailingSpace_NamesThatFile() => ThreatInANameWindowsTrimsAsync("a.txt ");

    private async Task ThreatInANameWindowsTrimsAsync(string trimmed)
    {
        string archivePath = Path.Combine(_temp.Path, "trimmed.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("fine") },
            new TarBuilder.Entry { Name = trimmed, Content = Encoding.ASCII.GetBytes("EVIL") },
        ]);

        var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };
        ThreatScanResult result = await CreateService(scanner)
            .ScanAsync(new AntivirusScanOptions { ArchivePaths = [archivePath] });

        string seen = string.Join(" | ", result.Findings.Select(f => "'" + f.EntryPath + "': " + f.Verdict));
        result.Findings.Should().ContainSingle(seen).Which.Should().Match<ThreatFinding>(f => f.EntryPath == trimmed && f.Verdict == ThreatVerdict.ThreatDetected);
        result.CleanEntries.Should().Be(1, seen);
        scanner.ScannedContentNames.Should().BeEquivalentTo(["a.txt", trimmed]);
    }

    // An archive whose accented name this machine's tar.exe lists by best fit, or null (then the
    // test has nothing to show here: the name fits the code page). A non-ASCII name goes in a pax
    // header, as TarSandboxedServiceBestFitNameTests writes it; the listing must hold no accent.
    // T-F622: two stored forms of one name list alike, and tar.exe writes them to one file; the first
    // reaches the scan only through the first-copy pass. Never Clean, whichever holds the threat; a
    // letter the system's page cannot hold may refuse the scan, never pass it.
    [Integration]
    public async Task ScanAsync_ANameStoredInBothForms_FindsTheThreatInEither()
    {
        foreach (string nfd in new[] { "cafe" + (char)0x301 + ".txt", "ka" + (char)0x438 + (char)0x306 + ".txt" })
        {
            string nfc = nfd.Normalize(NormalizationForm.FormC);
            foreach (bool evilFirst in new[] { true, false })
            {
                string path = Path.Combine(_temp.Path, $"forms-{nfd.Length}-{evilFirst}.tar");
                TarBuilder.WriteTar(path,
                [
                    TarBuilder.PaxPath(nfc),
                    new TarBuilder.Entry { Name = "x", Content = Encoding.ASCII.GetBytes(evilFirst ? "EVIL" : "fine") },
                    TarBuilder.PaxPath(nfd),
                    new TarBuilder.Entry { Name = "x", Content = Encoding.ASCII.GetBytes(evilFirst ? "fine" : "EVIL") },
                ]);
                var scanner = new FakeAmsiScanner { DetectedText = "EVIL" };

                // tar.exe's own handling: .NET reads a plain tar first in production, with both names exact.
                AntivirusScanService service = new(new TarCapabilities(), groupPolicyOptions: new GroupPolicyOptions(), () => scanner,
                    providerState: () => AmsiProviderState.Usable) { InProcessReading = false };

                ThreatScanResult result = await service.ScanAsync(new AntivirusScanOptions { ArchivePaths = [path] });

                result.OverallVerdict.Should().NotBe(ThreatVerdict.Clean, $"{nfc}, threat in the {(evilFirst ? "first" : "second")} copy");
            }
        }
    }

    private async Task<string?> CollapsingArchiveAsync(string tag, Func<string, string, (string Name, string Text)[]> entries)
    {
        foreach ((char accent, char plain) in new[] { ((char)0xE9, 'e'), ((char)0x101, 'a') })
        {
            string accented = "caf" + accent + ".txt", plainName = "caf" + plain + ".txt";
            string path = Path.Combine(_temp.Path, $"{tag}-{(int)accent:x}.tar");
            var written = new List<TarBuilder.Entry>();
            foreach ((string name, string text) in entries(accented, plainName))
            {
                bool ascii = name.All(c => c < 0x80);
                if (!ascii)
                    written.Add(TarBuilder.PaxPath(name));
                written.Add(new TarBuilder.Entry { Name = ascii ? name : "placeholder.txt", Content = Encoding.ASCII.GetBytes(text) });
            }
            TarBuilder.WriteTar(path, [.. written]);
            ArchiveListResult list = await new TarSandboxedService(new GroupPolicyOptions()).ListEntriesAsync(path);
            if (list.Success && list.Entries.Count == written.Count(e => e.TypeFlag != 'x')
                && list.Entries.Count(e => e.Path == plainName) >= 2 && !list.Entries.Any(e => e.Path.Contains(accent)))
                return path;
        }
        return null;
    }
}
