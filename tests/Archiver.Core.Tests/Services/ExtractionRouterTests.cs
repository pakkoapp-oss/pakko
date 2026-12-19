using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// Hand-rolled fakes — no mocking library is used anywhere in this repo (matches existing
// convention). Each fake records the ExtractOptions it was called with and returns a
// caller-supplied ArchiveResult, so tests can assert both "was this called" and "with what".
file sealed class FakeArchiveService : IArchiveService
{
    public ExtractOptions? LastExtractOptions;
    public int ExtractCallCount;
    public ArchiveResult ExtractResult = new();
    // T-F306: what the engine reports while it runs.
    public IReadOnlyList<ProgressReport> ExtractProgressScript = [];
    // T-F142: records whether ExtractionRouter passed a real progress sink through, so tests can
    // assert the mixed-selection real-byte-progress suppression without needing an actual
    // IProgress<T> implementation.
    public bool LastExtractReceivedNonNullProgress;
    public SynchronizationContext? ContextSeen;

    public Task<ArchiveResult> ArchiveAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
    {
        ContextSeen = SynchronizationContext.Current;
        ExtractCallCount++;
        LastExtractOptions = options;
        LastExtractReceivedNonNullProgress = progress != null;
        foreach (ProgressReport report in ExtractProgressScript)
            progress?.Report(report);
        return Task.FromResult(ExtractResult);
    }

    // T-F261: what the router's TestAsync handed the ZIP engine.
    public IReadOnlyList<string>? LastTestedPaths;
    public int TestCallCount;
    public Func<PasswordPromptInfo, Task<PasswordDecision>>? LastTestResolver;
    public ArchiveResult TestResult = new();
    public IReadOnlyList<ProgressReport> TestProgressScript = [];

    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
    {
        ContextSeen = SynchronizationContext.Current;
        TestCallCount++;
        LastTestedPaths = archivePaths;
        LastTestResolver = resolvePasswordAsync;
        foreach (ProgressReport report in TestProgressScript)
            progress?.Report(report);
        return Task.FromResult(TestResult);
    }

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}

file sealed class FakeTarService : ITarService
{
    public ExtractOptions? LastExtractOptions;
    public int ExtractCallCount;
    public ArchiveResult ExtractResult = new();
    // T-F306: what the engine reports while it runs.
    public IReadOnlyList<ProgressReport> ExtractProgressScript = [];
    public bool LastExtractReceivedNonNullProgress;

    public Task<bool> CanCreateSevenZipAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);


    public Task<TarCapabilities> DetectCapabilitiesAsync() => Task.FromResult(new TarCapabilities());

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
    {
        ExtractCallCount++;
        LastExtractOptions = options;
        LastExtractReceivedNonNullProgress = progress != null;
        foreach (ProgressReport report in ExtractProgressScript)
            progress?.Report(report);
        return Task.FromResult(ExtractResult);
    }

    // T-F397
    public IReadOnlyList<string>? LastTestedPaths;
    public ArchiveResult? TestResult;
    public IReadOnlyList<ProgressReport> TestProgressScript = [];

    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastTestedPaths = archivePaths;
        foreach (ProgressReport report in TestProgressScript)
            progress?.Report(report);
        return Task.FromResult(TestResult ?? new ArchiveResult
        {
            Sources = [.. archivePaths.Select(p => new SourceResult { Path = p, Outcome = SourceOutcome.Completed })],
        });
    }

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<ArchiveResult> CompressAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}

public sealed class ExtractionRouterTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string WriteBytes(string name, byte[] bytes)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteZip(string name) => WriteBytes(name, [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);

    private string WriteTar(string name)
    {
        byte[] header = new byte[512];
        byte[] ustar = System.Text.Encoding.ASCII.GetBytes("ustar");
        Array.Copy(ustar, 0, header, 257, ustar.Length);
        return WriteBytes(name, header);
    }

    private string WriteRar(string name) => WriteBytes(name, [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);

    private static readonly TarCapabilities AllSupported = new()
    {
        SupportsRar = true,
        Supports7z = true,
        SupportsZstd = true,
        SupportsXz = true,
        SupportsLzma = true,
        SupportsBz2 = true,
        Version = "bsdtar 3.8.4",
    };

    // As ArchiveCreationRouter: an engine started on the App's UI thread runs its synchronous part
    // there (opening a large ZIP's directory) and the window stops responding (2026-12-04).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtractOrTest_CalledOnAUiContext_RunsTheEngineOffIt(bool test)
    {
        string zip = WriteZip("ui.zip");
        var zipService = new FakeArchiveService();
        var router = new ExtractionRouter(zipService, new FakeTarService(), AllSupported, new GroupPolicyOptions());
        var uiContext = new SynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<ArchiveResult> run;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            run = test
                ? router.TestAsync([zip])
                : router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = _temp.Path });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        await run;

        zipService.ContextSeen.Should().NotBeSameAs(uiContext);
    }

    [Fact]
    public async Task ExtractAsync_PureZipSelection_OnlyCallsZipService()
    {
        string zip = WriteBytes("only.zip", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(1);
        tarService.ExtractCallCount.Should().Be(0);
        zipService.LastExtractOptions!.ArchivePaths.Should().BeEquivalentTo([zip]);
        result.Success.Should().BeTrue();
    }

    // T-F496: keeping a damaged file is ZIP-only; each other archive is named in a warning, the ZIP
    // in none, and a policy that forbids keeping leaves nothing to warn about.
    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    public async Task ExtractAsync_KeepDamaged_WarnsForEachArchiveThatIsNotZip(bool keep, bool forbidden, int expectedWarnings)
    {
        string zip = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        string tar = WriteTar("b.tar");
        var router = new ExtractionRouter(new FakeArchiveService(), new FakeTarService(), AllSupported,
            new GroupPolicyOptions { DisableKeepDamagedFiles = forbidden });

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path, KeepDamagedFiles = keep });

        result.Warnings.Select(w => (w.SourcePath, w.Text!.Code)).Should()
            .Equal(Enumerable.Repeat((tar, MessageCode.KeepDamagedZipOnly), expectedWarnings));
    }

    [Fact]
    public async Task ExtractAsync_PureTarSelection_OnlyCallsTarService()
    {
        string tar = WriteTar("only.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [tar], DestinationFolder = _temp.Path });

        tarService.ExtractCallCount.Should().Be(1);
        zipService.ExtractCallCount.Should().Be(0);
        tarService.LastExtractOptions!.ArchivePaths.Should().BeEquivalentTo([tar]);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAsync_MixedSelection_CallsBothAndMergesResults()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");

        var zipService = new FakeArchiveService
        {
            ExtractResult = new ArchiveResult
            {
                CreatedFiles = ["zip-out"],
                Errors = [new ArchiveError { SourcePath = zip, Message = "zip error" }],
            }
        };
        var tarService = new FakeTarService
        {
            ExtractResult = new ArchiveResult
            {
                CreatedFiles = ["tar-out"],
                SkippedFiles = [new SkippedFile { Path = tar, Reason = "tar skip" }],
            }
        };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(1);
        tarService.ExtractCallCount.Should().Be(1);
        zipService.LastExtractOptions!.ArchivePaths.Should().BeEquivalentTo([zip]);
        tarService.LastExtractOptions!.ArchivePaths.Should().BeEquivalentTo([tar]);
        result.CreatedFiles.Should().BeEquivalentTo(["zip-out", "tar-out"]);
        result.Errors.Should().HaveCount(1);
        result.SkippedFiles.Should().HaveCount(1);
        result.Outcome.Should().Be(OperationOutcome.Failed, "an error from either engine fails the merged result");
    }

    // T-F280: a warning from either engine survives the merge, whatever the other engine reports.
    [Fact]
    public async Task ExtractAsync_MixedSelection_KeepsWarningsNextToTheOtherEnginesError()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService
        {
            ExtractResult = new ArchiveResult
            {
                CreatedFiles = ["zip-out"],
                Warnings = [new ArchiveWarning { SourcePath = zip, Message = "zip warning" }],
            }
        };
        var tarService = new FakeTarService
        {
            ExtractResult = new ArchiveResult
            {
                Errors = [new ArchiveError { SourcePath = tar, Message = "tar error" }],
                Warnings = [new ArchiveWarning { SourcePath = tar, Message = "tar warning" }],
            }
        };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        result.Warnings.Select(w => w.Message).Should().Equal("zip warning", "tar warning");
        result.Outcome.Should().Be(OperationOutcome.Failed);
    }

    // T-F313: the files an engine kept survive the merge too.
    [Fact]
    public async Task ExtractAsync_MixedSelection_KeepsTheKeptExistingFiles()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService
        {
            ExtractResult = new ArchiveResult
            {
                CreatedFiles = ["zip-out"],
                KeptExistingFiles = [new SkippedFile { Path = "kept.txt", Reason = "exists" }],
            }
        };
        var tarService = new FakeTarService { ExtractResult = new ArchiveResult { CreatedFiles = ["tar-out"] } };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        result.KeptExistingFiles.Select(k => k.Path).Should().Equal("kept.txt");
    }

    // T-F383: each engine asks through its own resolver; the merge adds the answers up.
    [Fact]
    public async Task ExtractAsync_MixedSelection_AddsUpTheUserSkips()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService { ExtractResult = new ArchiveResult { UserSkippedEntryCount = 2 } };
        var tarService = new FakeTarService { ExtractResult = new ArchiveResult { UserSkippedEntryCount = 3 } };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        result.UserSkippedEntryCount.Should().Be(5);
    }

    // T-F306: a mixed selection is one climb. ZIP runs first and tar second, each in its own
    // slice of the percent, sized by the archives' sizes on disk; tar's bytes continue from where
    // ZIP's ended, so neither the bar nor the byte count ever goes back. (T-F142 had left tar with
    // no progress at all here: the bar sat at 100% for the whole tar part.)
    [Fact]
    public async Task ExtractAsync_MixedSelection_OneClimbAcrossBothEngines()
    {
        string zip = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, .. new byte[1532]]); // 1536 bytes: 75%
        string tar = WriteTar("b.tar"); // 512 bytes: 25%
        var zipService = new FakeArchiveService
        {
            ExtractProgressScript =
            [
                new ProgressReport { Percent = 50, BytesTransferred = 150, TotalBytes = 300, CurrentFile = "z.txt" },
                new ProgressReport { Percent = 100, BytesTransferred = 300, TotalBytes = 300 },
            ],
        };
        var tarService = new FakeTarService
        {
            ExtractProgressScript =
            [
                new ProgressReport { Percent = 0, BytesTransferred = 0, TotalBytes = 80 },
                new ProgressReport { Percent = 50, BytesTransferred = 40, TotalBytes = 80, CurrentFile = "t.txt" },
                new ProgressReport { Percent = 100, BytesTransferred = 80, TotalBytes = 80 },
            ],
        };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path },
            new SynchronousProgress(reports.Add));

        reports.Select(r => (r.Percent, r.BytesTransferred, r.TotalBytes)).Should().Equal(
            (37, 150L, 300L), (75, 300L, 300L), (75, 300L, 380L), (87, 340L, 380L), (100, 380L, 380L));
        reports.Select(r => r.CurrentFile).Should().Equal("z.txt", null, null, "t.txt", null);
    }

    // T-F578: Pause works while the ZIP engine reports it can; the slice keeps that, so the tar part
    // (tar.exe or the archive helper, which no gate stops) turns the button off again.
    [Fact]
    public async Task ExtractAsync_MixedSelection_KeepsEachEnginesCanPause()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService { ExtractProgressScript = [new ProgressReport { Percent = 100, CanPause = true }] };
        var tarService = new FakeTarService { ExtractProgressScript = [new ProgressReport { Percent = 100 }] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path },
            new SynchronousProgress(reports.Add));

        reports.Select(r => r.CanPause).Should().Equal(true, false);
    }

    // Several archives of one kind report percent only (no byte total): the slice maps the percent
    // and keeps the report byte-less.
    [Fact]
    public async Task ExtractAsync_MixedSelection_PercentOnlyReportsStayByteless()
    {
        string zip = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, .. new byte[508]]);
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService { ExtractProgressScript = [new ProgressReport { Percent = 100 }] };
        var tarService = new FakeTarService { ExtractProgressScript = [new ProgressReport { Percent = 50 }, new ProgressReport { Percent = 100 }] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path },
            new SynchronousProgress(reports.Add));

        reports.Select(r => (r.Percent, r.BytesTransferred, r.TotalBytes)).Should().Equal((50, 0L, 0L), (75, 0L, 0L), (100, 0L, 0L));
    }

    // T-F307: tar's "checking the archive" phase survives the slice in a mixed selection.
    [Fact]
    public async Task ExtractAsync_MixedSelection_KeepsThePhase()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var tarService = new FakeTarService
        {
            ExtractProgressScript =
            [
                new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive },
                new ProgressReport { Percent = 0, TotalBytes = 80 },
            ],
        };
        var router = new ExtractionRouter(new FakeArchiveService(), tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path },
            new SynchronousProgress(reports.Add));

        reports.Select(r => r.Phase).Should().Equal(ProgressPhase.CheckingArchive, ProgressPhase.Transferring);
    }

    // One kind only: the engine's reports pass through untouched.
    [Fact]
    public async Task ExtractAsync_PureTarSelection_ReportsPassThroughUnchanged()
    {
        string tar = WriteTar("b.tar");
        var report = new ProgressReport { Percent = 40, BytesTransferred = 4, TotalBytes = 10, CurrentFile = "t.txt" };
        var tarService = new FakeTarService { ExtractProgressScript = [report] };
        var router = new ExtractionRouter(new FakeArchiveService(), tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [tar], DestinationFolder = _temp.Path }, new SynchronousProgress(reports.Add));

        reports.Should().Equal(report);
    }

    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // T-F142: the flip side of the mixed-selection test above — a PURE tar-only selection (no zip
    // bucket at all) must still get real progress, proving the mixed-selection suppression above is
    // scoped correctly and doesn't regress the common single-format case.
    [Fact]
    public async Task ExtractAsync_PureTarSelection_StillReceivesRealProgress()
    {
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        var progress = new Progress<ProgressReport>(_ => { });
        await router.ExtractAsync(
            new ExtractOptions { ArchivePaths = [tar], DestinationFolder = _temp.Path }, progress);

        tarService.LastExtractReceivedNonNullProgress.Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAsync_RarUnsupportedByCapabilities_SkipsWithoutCallingEitherService()
    {
        string rar = WriteRar("only.rar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        TarCapabilities noRar = AllSupported with { SupportsRar = false };
        var router = new ExtractionRouter(zipService, tarService, noRar, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [rar], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(0);
        tarService.ExtractCallCount.Should().Be(0);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == rar && s.Reason.Contains("RAR"));
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAsync_MixedSelection_SubOptionsNeverRequestOpenDestinationFolder()
    {
        // Deliberately leaves the top-level OpenDestinationFolder at its default (false) — the
        // router's own end-of-method Process.Start("explorer.exe", ...) is not under test here
        // (it would spawn a real window); this test only asserts the sub-options handed to each
        // service always force OpenDestinationFolder=false, which the code does unconditionally
        // regardless of the top-level value.
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        await router.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip, tar],
            DestinationFolder = _temp.Path,
        });

        zipService.LastExtractOptions!.OpenDestinationFolder.Should().BeFalse();
        tarService.LastExtractOptions!.OpenDestinationFolder.Should().BeFalse();
    }

    [Fact]
    public async Task ExtractAsync_DisableTarExtractionPolicy_SkipsTarButStillExtractsZip()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { DisableTarExtraction = true };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, policy);

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(1);
        tarService.ExtractCallCount.Should().Be(0);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == tar && s.Reason.Contains("Group Policy"));
    }

    [Fact]
    public async Task ExtractAsync_BlockedFormatsPolicy_SkipsBlockedFormatOnly()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { BlockedFormats = ["zip"] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, policy);

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(0);
        tarService.ExtractCallCount.Should().Be(1);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == zip && s.Reason.Contains("Group Policy"));
    }

    [Fact]
    public async Task ExtractAsync_AllowedFormatsPolicy_SkipsEverythingNotListed()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { AllowedFormats = ["tar"] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, policy);

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(0);
        tarService.ExtractCallCount.Should().Be(1);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == zip && s.Reason.Contains("Group Policy"));
    }

    [Fact]
    public async Task ExtractAsync_BlockedFormatsTakesPrecedenceOverAllowedFormats()
    {
        string rar = WriteRar("only.rar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { AllowedFormats = ["rar"], BlockedFormats = ["rar"] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, policy);

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [rar], DestinationFolder = _temp.Path });

        tarService.ExtractCallCount.Should().Be(0);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == rar && s.Reason.Contains("Group Policy"));
    }

    // --- T-F261: TestAsync goes through the router ---

    [Fact]
    public async Task TestAsync_ZipAndTar_EachGoesToItsOwnEngine_AndNothingIsExtracted()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.TestAsync([zip, tar]);

        zipService.LastTestedPaths.Should().Equal(zip);
        tarService.LastTestedPaths.Should().Equal(tar);
        tarService.ExtractCallCount.Should().Be(0);
        result.SkippedFiles.Should().BeEmpty();
        result.Success.Should().BeTrue();
    }

    // T-F397: what the tar engine found is in the result next to the ZIP engine's.
    [Fact]
    public async Task TestAsync_TarEngineResult_IsMergedIntoTheRouters()
    {
        string zip = WriteZip("a.zip");
        string good = WriteTar("good.tar");
        string bad = WriteTar("bad.tar");
        var tarService = new FakeTarService
        {
            TestResult = new ArchiveResult
            {
                Errors = [new ArchiveError { SourcePath = bad, Message = "damaged" }],
                Warnings = [new ArchiveWarning { SourcePath = good, Message = "structure only" }],
                Sources = [new SourceResult { Path = good, Outcome = SourceOutcome.Completed }, new SourceResult { Path = bad, Outcome = SourceOutcome.Partial }],
            },
        };
        var router = new ExtractionRouter(new FakeArchiveService(), tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.TestAsync([zip, good, bad]);

        tarService.LastTestedPaths.Should().Equal(good, bad);
        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(bad);
        result.Warnings.Should().ContainSingle().Which.SourcePath.Should().Be(good);
        result.Sources.Select(s => s.Path).Should().Contain([good, bad]);
        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task TestAsync_TarBlockedByPolicy_SkippedWithPolicyReasonAndEngineNotCalled()
    {
        string tar = WriteTar("a.tar");
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(new FakeArchiveService(), tarService, AllSupported, new GroupPolicyOptions { BlockedFormats = ["tar"] });

        ArchiveResult result = await router.TestAsync([tar]);

        tarService.LastTestedPaths.Should().BeNull();
        result.SkippedFiles.Should().ContainSingle(s => s.Path == tar && s.Reason.Contains("Group Policy"));
    }

    // One climb over both engines, as extraction has had since T-F306.
    [Fact]
    public async Task TestAsync_ZipAndTar_ProgressClimbsOnceThroughBoth()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var tarService = new FakeTarService { TestProgressScript = [new ProgressReport { Percent = 50 }, new ProgressReport { Percent = 100 }] };
        var router = new ExtractionRouter(new FakeArchiveService(), tarService, AllSupported, new GroupPolicyOptions());
        var seen = new List<int>();

        await router.TestAsync([zip, tar], new SynchronousProgress(r => seen.Add(r.Percent)));

        seen.Should().BeInAscendingOrder();
        seen[^1].Should().Be(100);
        seen.Should().Contain(p => p > 0 && p < 100, "the tar part has its own share of the climb");
    }

    // T-F632: a ZIP's Test reports its bytes, so the tar's go on from them, as on extraction.
    [Fact]
    public async Task TestAsync_ZipAndTar_TheBytesNeverGoBack()
    {
        string zip = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, .. new byte[1532]]); // 75%
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService { TestProgressScript = [new ProgressReport { Percent = 100, BytesTransferred = 300, TotalBytes = 300 }] };
        var tarService = new FakeTarService { TestProgressScript = [new ProgressReport { Percent = 100, BytesTransferred = 80, TotalBytes = 80 }] };
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());
        var reports = new List<ProgressReport>();

        await router.TestAsync([zip, tar], new SynchronousProgress(reports.Add));

        reports.Select(r => (r.Percent, r.BytesTransferred, r.TotalBytes)).Should().Equal((75, 300L, 300L), (100, 380L, 380L));
    }

    [Fact]
    public async Task TestAsync_CancelledInTheTarEngine_Throws()
    {
        string tar = WriteTar("a.tar");
        var router = new ExtractionRouter(new FakeArchiveService(), new FakeTarService(), AllSupported, new GroupPolicyOptions());
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Func<Task> test = () => router.TestAsync([tar], cancellationToken: cancel.Token);

        await test.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task TestAsync_ZipBlockedByPolicy_SkippedWithPolicyReasonAndEngineNotCalled()
    {
        string zip = WriteZip("a.zip");
        var zipService = new FakeArchiveService();
        var router = new ExtractionRouter(zipService, new FakeTarService(), AllSupported, new GroupPolicyOptions { BlockedFormats = ["zip"] });

        ArchiveResult result = await router.TestAsync([zip]);

        zipService.TestCallCount.Should().Be(0);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == zip && s.Reason.Contains("blocked by Group Policy"));
    }

    [Fact]
    public async Task TestAsync_TarDisabledByPolicy_NamesThePolicyNotTheMissingTestMode()
    {
        string rar = WriteRar("a.rar");
        var zipService = new FakeArchiveService();
        var router = new ExtractionRouter(zipService, new FakeTarService(), new TarCapabilities(), new GroupPolicyOptions { DisableTarExtraction = true });

        ArchiveResult result = await router.TestAsync([rar]);

        zipService.TestCallCount.Should().Be(0);
        result.SkippedFiles.Should().ContainSingle(s => s.Path == rar && s.Reason == "tar.exe-based extraction is disabled by Group Policy.");
    }

    [Fact]
    public async Task TestAsync_UnrecognizedFile_StillGoesToTheZipEngine()
    {
        string unknown = WriteBytes("notes.txt", "plain text"u8.ToArray());
        var zipService = new FakeArchiveService();
        var router = new ExtractionRouter(zipService, new FakeTarService(), AllSupported, new GroupPolicyOptions());

        await router.TestAsync([unknown]);

        zipService.LastTestedPaths.Should().Equal(unknown);
    }

    [Fact]
    public async Task TestAsync_PasswordCallback_ReachesTheZipEngineAndZipSkipsAreKept()
    {
        string zip = WriteZip("a.zip");
        string tar = WriteTar("b.tar");
        var zipSkip = new SkippedFile { Path = zip, Reason = "zip engine skip" };
        var zipError = new ArchiveError { SourcePath = zip, Message = "zip engine error" };
        var zipService = new FakeArchiveService { TestResult = new ArchiveResult { Errors = [zipError], SkippedFiles = [zipSkip] } };
        var router = new ExtractionRouter(zipService, new FakeTarService(), AllSupported, new GroupPolicyOptions());
        Func<PasswordPromptInfo, Task<PasswordDecision>> resolver = _ => Task.FromResult(new PasswordDecision());

        ArchiveResult result = await router.TestAsync([zip, tar], resolvePasswordAsync: resolver);

        zipService.LastTestResolver.Should().BeSameAs(resolver);
        result.Success.Should().BeFalse();
        result.SkippedFiles.Select(s => s.Path).Should().Equal(zip);
    }

    [Fact]
    public async Task TestAsync_OnlyTarFamily_NeverCallsTheZipEngine()
    {
        string tar = WriteTar("b.tar");
        var zipService = new FakeArchiveService();
        var router = new ExtractionRouter(zipService, new FakeTarService(), AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.TestAsync([tar]);

        zipService.TestCallCount.Should().Be(0);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAsync_EmptyPolicy_BehavesAsUnrestricted()
    {
        string zip = WriteZip("a.zip");
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ExtractionRouter(zipService, tarService, AllSupported, new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = _temp.Path });

        zipService.ExtractCallCount.Should().Be(1);
        result.Success.Should().BeTrue();
    }
}
