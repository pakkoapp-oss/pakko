using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F603: an archive is tested before it is put in place, when asked or under Group Policy; the
// test seam damages the written temporary archive, as a writer's fault would.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ArchiveTestBeforeCommitTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Source(string name = "a.txt", int lines = 20_000)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "src")).FullName;
        string path = Path.Combine(folder, name);
        File.WriteAllLines(path, Enumerable.Range(0, lines).Select(i => $"line {i} of {name}, {i * 7919 % 10007}"));
        return path;
    }

    private string Output => Directory.CreateDirectory(Path.Combine(_temp.Path, "out")).FullName;

    private ArchiveOptions Options(params string[] sources) => new()
    {
        SourcePaths = sources,
        DestinationFolder = Output,
        ArchiveName = "made",
        Format = ArchiveContainerFormat.Zip,
        TestArchive = true,
    };

    private static void FlipMiddleByte(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        file.Position = file.Length / 2;
        int value = file.ReadByte();
        file.Position = file.Length / 2;
        file.WriteByte((byte)(value ^ 0xFF));
    }

    private static Task<ArchiveResult> Archive(ArchiveOptions options, GroupPolicyOptions? policy = null, IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default) =>
        PakkoServices.Create(policy ?? new GroupPolicyOptions()).CreationRouter.ArchiveAsync(options, progress, cancellationToken);

    private string[] LeftInOutput() => Directory.GetFileSystemEntries(Output, "*", SearchOption.AllDirectories);

    // --- Happy path ---

    [Fact]
    public async Task TestArchive_AWholeArchive_IsKept_AndTheTestShowsAsAPhase()
    {
        string source = Source();
        var progress = new RecordingProgress();

        ArchiveResult result = await Archive(Options(source), progress: progress);

        result.Errors.Should().BeEmpty();
        string archive = result.CreatedFiles.Should().ContainSingle().Subject;
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.Entries.Should().ContainSingle().Which.Name.Should().Be("a.txt");
        LeftInOutput().Should().Equal(archive);
        progress.Reports.Select(r => r.Percent).Should().BeInAscendingOrder();
        progress.Reports[^1].Percent.Should().Be(100);
        int firstTest = progress.Reports.FindIndex(r => r.Phase == ProgressPhase.TestingArchive);
        progress.Reports[firstTest].Percent.Should().BeInRange(66, 99);
        // T-F590: the phase shows as the test starts, at the percent the writing ended on.
        progress.Reports[firstTest].Percent.Should().Be(progress.Reports[firstTest - 1].Percent);
        progress.Reports.Where(r => r.Phase == ProgressPhase.TestingArchive).Should().OnlyContain(r => r.BytesTransferred == 0 && r.TotalBytes == 0);
    }

    // The opus review, 2026-12-16: the tar engines report 100 after their commit, which comes after the
    // test; the bar must not go back from "Testing" to the writing's phase.
    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.Tar)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    public async Task TestArchive_OnceTheTestShows_EveryLaterReportIsTheTests(ArchiveContainerFormat format)
    {
        string source = Source();
        var progress = new RecordingProgress();

        ArchiveResult result = await Archive(Options(source) with { Format = format }, progress: progress);

        result.Errors.Should().BeEmpty();
        int firstTest = progress.Reports.FindIndex(r => r.Phase == ProgressPhase.TestingArchive);
        firstTest.Should().BeGreaterThanOrEqualTo(0);
        progress.Reports.Skip(firstTest).Should().OnlyContain(r => r.Phase == ProgressPhase.TestingArchive);
    }

    // The test of an archive Pakko reads itself awaits the run's gate, so the busy button offers
    // Pause through it; the 100 the run ends on does not.
    [Theory]
    [InlineData(ArchiveContainerFormat.Zip, 400_000)]
    [InlineData(ArchiveContainerFormat.TarGz, 400_000)]
    public async Task TestArchive_WithAPauseGate_TheTestOffersPause(ArchiveContainerFormat format, int lines)
    {
        string source = Source(lines: lines);
        var progress = new RecordingProgress();

        ArchiveResult result = await Archive(Options(source) with { Format = format, Pause = new PauseGate() }, progress: progress);

        result.Errors.Should().BeEmpty();
        progress.Reports.Should().Contain(r => r.Phase == ProgressPhase.TestingArchive && r.CanPause);
        progress.Reports[^1].CanPause.Should().BeFalse();
    }

    [Fact]
    public async Task TestArchive_Encrypted_IsTestedWithThePasswordItWasWrittenWith_AskingOnce()
    {
        string source = Source();
        int asked = 0;
        ArchiveOptions options = Options(source) with
        {
            ResolvePasswordAsync = _ =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(new PasswordDecision { Password = "secret" });
            },
        };

        ArchiveResult result = await Archive(options);

        result.Errors.Should().BeEmpty();
        result.CreatedFiles.Should().ContainSingle();
        asked.Should().Be(1);
    }

    // --- Error path: a damaged archive is not kept ---

    [Fact]
    public async Task TestArchive_DamagedBeforeTheTest_IsNotKept_AndTheErrorNamesTheArchive()
    {
        string source = Source();
        ArchiveOptions options = Options(source) with { AfterWrittenBeforeTest = FlipMiddleByte };

        ArchiveResult result = await Archive(options);

        result.CreatedFiles.Should().BeEmpty();
        ArchiveError error = result.Errors.Should().ContainSingle().Subject;
        error.SourcePath.Should().Be(Path.Combine(Output, "made.zip"));
        error.Text!.Code.Should().Be(MessageCode.CannotCreateArchive);
        error.Message.Should().StartWith("Cannot create archive: it failed its test, so it was not kept: ");
        LeftInOutput().Should().BeEmpty();
    }

    // The opus review, 2026-12-16: a bare .gz or .zst is tested in Pakko's process too.
    [Theory]
    [InlineData(ArchiveContainerFormat.GZip)]
    [InlineData(ArchiveContainerFormat.Zstd)]
    public async Task TestArchive_OneFileCompressed_IsKeptWhole_AndNotKeptDamaged(ArchiveContainerFormat format)
    {
        string source = Source();

        ArchiveResult whole = await Archive(Options(source) with { Format = format });
        whole.Errors.Should().BeEmpty();
        string kept = whole.CreatedFiles.Should().ContainSingle().Subject;
        File.Delete(kept);
        ArchiveResult damaged = await Archive(Options(source) with { Format = format, AfterWrittenBeforeTest = FlipMiddleByte });

        damaged.CreatedFiles.Should().BeEmpty();
        damaged.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.CannotCreateArchive);
        LeftInOutput().Should().BeEmpty();
    }

    [Fact]
    public async Task TestArchive_DamagedOverAnExistingArchive_LeavesTheOldOneAsItWas()
    {
        string source = Source();
        string existing = Path.Combine(Output, "made.zip");
        byte[] old = [1, 2, 3, 4];
        File.WriteAllBytes(existing, old);
        ArchiveOptions options = Options(source) with { AfterWrittenBeforeTest = FlipMiddleByte, OnConflict = ConflictBehavior.Overwrite };

        ArchiveResult result = await Archive(options);

        result.Errors.Should().ContainSingle();
        File.ReadAllBytes(existing).Should().Equal(old);
        LeftInOutput().Should().Equal(existing);
    }

    [Fact]
    public async Task TestArchive_DamagedWithRecoveryData_WritesNoSetEither()
    {
        string source = Source();
        ArchiveOptions options = Options(source) with { AfterWrittenBeforeTest = FlipMiddleByte, RecoveryPercent = 5 };

        ArchiveResult result = await Archive(options);

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        LeftInOutput().Should().BeEmpty();
    }

    [Fact]
    public async Task TestArchive_OneArchivePerItem_OnlyTheDamagedOneIsLeftOut()
    {
        string first = Source("a.txt");
        string second = Source("b.txt");
        int written = 0;
        ArchiveOptions options = Options(first, second) with
        {
            Mode = ArchiveMode.SeparateArchives,
            ArchiveName = null,
            AfterWrittenBeforeTest = path =>
            {
                if (Interlocked.Increment(ref written) == 1)
                    FlipMiddleByte(path);
            },
        };

        ArchiveResult result = await Archive(options);

        written.Should().Be(2);
        result.Errors.Should().ContainSingle();
        result.CreatedFiles.Should().ContainSingle();
        LeftInOutput().Should().Equal(result.CreatedFiles);
    }

    // --- Concurrency/Recovery: a cancel during the test keeps nothing ---

    [Fact]
    public async Task TestArchive_CancelledDuringTheTest_ThrowsAndKeepsNothing()
    {
        string source = Source();
        using var cancel = new CancellationTokenSource();
        ArchiveOptions options = Options(source) with { AfterWrittenBeforeTest = _ => cancel.Cancel() };

        Func<Task> run = () => Archive(options, cancellationToken: cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        LeftInOutput().Should().BeEmpty();
    }

    // --- Security & Boundary: the policy turns it on; nothing is tested unless asked ---

    [Fact]
    public async Task NotAsked_NothingIsTested()
    {
        string source = Source();
        bool called = false;
        ArchiveOptions options = Options(source) with { TestArchive = false, AfterWrittenBeforeTest = _ => called = true };

        ArchiveResult result = await Archive(options);

        result.Errors.Should().BeEmpty();
        called.Should().BeFalse();
    }

    [Fact]
    public async Task Policy_TestsEvenWhenTheUserDidNotAsk()
    {
        string source = Source();
        ArchiveOptions options = Options(source) with { TestArchive = false, AfterWrittenBeforeTest = FlipMiddleByte };

        ArchiveResult result = await Archive(options, new GroupPolicyOptions { TestCreatedArchives = true });

        result.CreatedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("it failed its test");
    }

    // --- Misuse: a stream cannot be held back to test ---

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ToAStream_WhenTested_IsRefusedBeforeAnythingIsSent(bool asked, bool policy)
    {
        string source = Source();
        using var stream = new MemoryStream();
        ArchiveOptions options = Options(source) with { TestArchive = asked, OutputStream = stream };
        var services = PakkoServices.Create(new GroupPolicyOptions { TestCreatedArchives = policy });

        bool streams = await services.CreationRouter.WritesToStreamAsync(options);
        ArchiveResult result = await services.CreationRouter.ArchiveAsync(options);

        streams.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.ArchiveTestNeedsAFile);
        stream.Length.Should().Be(0);
    }
}
