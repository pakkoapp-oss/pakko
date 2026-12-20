using System.IO.Compression;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F260/T-F229/T-F245/T-F265: ArchiveResult.Sources is the only input to "Delete after
// operation". A source may be deleted only when it is Completed; cancellation throws instead of
// returning a result that looks finished.
public sealed class SourceOutcomeTests : IDisposable
{
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private readonly ZipArchiveService _sut = new(new GroupPolicyOptions());
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string WriteZip(string name, params string[] entryNames)
    {
        string path = Path.Combine(_temp.Path, name);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string entryName in entryNames)
        {
            using Stream stream = archive.CreateEntry(entryName).Open();
            stream.Write("data"u8);
        }
        return path;
    }

    private string Dest(string name) => Path.Combine(_temp.Path, name);

    // --- Extraction ---

    [Fact]
    public async Task ExtractAsync_CleanZip_SourceCompleted()
    {
        string zip = WriteZip("clean.zip", "a.txt", "b.txt");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = Dest("out") });

        result.Sources.Should().ContainSingle().Which.Should().Be(new SourceResult { Path = zip, Outcome = SourceOutcome.Completed });
        result.FullyProcessedSources.Should().Equal(zip);
    }

    [Fact]
    public async Task ExtractAsync_ReservedNameEntrySkipped_SourcePartialNotDeletable()
    {
        string zip = WriteZip("reserved.zip", "ok.txt", "CON.txt");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = Dest("out") });

        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Partial);
        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractAsync_EveryEntryConflictSkipped_SourceNotProcessed()
    {
        string zip = WriteZip("twice.zip", "a.txt", "b.txt");
        var options = new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = Dest("out"),
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Skip,
        };
        await _sut.ExtractAsync(options);

        ArchiveResult result = await _sut.ExtractAsync(options);

        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.NotProcessed);
        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractAsync_SomeEntriesConflictSkipped_SourcePartialNotDeletable()
    {
        // Re-extracting an updated archive over an older extraction with "skip existing": the
        // archive holding the newer a.txt must not be deleted.
        string zip = WriteZip("update.zip", "a.txt", "b.txt");
        string dest = Dest("out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "old");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Skip,
        });

        File.ReadAllText(Path.Combine(dest, "a.txt")).Should().Be("old");
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Partial);
    }

    [Fact]
    public async Task ExtractAsync_CancelledBetweenEntries_ThrowsAndCommitsNothing()
    {
        // 0.txt is extracted, then a.txt's conflict callback cancels and answers Skip — a Skip
        // returns without touching the token, so the next thing to see the cancel is the entry
        // loop's own check, which used to `break` and commit 0.txt as a finished result.
        string zip = WriteZip("entries.zip", "0.txt", "a.txt", "b.txt");
        string dest = Dest("out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "old");
        using var cts = new CancellationTokenSource();

        Func<Task<ArchiveResult>> act = () => _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ =>
            {
                cts.Cancel();
                return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip });
            },
        }, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(dest, "0.txt")).Should().BeFalse();
        File.ReadAllText(Path.Combine(dest, "a.txt")).Should().Be("old");
    }

    // T-F220 item 2: the App's "cancel all" ends the conflict prompt as cancelled — on the last
    // entry too, where nothing would look at the token again.
    [Fact]
    public async Task ExtractAsync_ConflictPromptCancelledOnTheLastEntry_ThrowsAndCommitsNothing()
    {
        string zip = WriteZip("last.zip", "0.txt", "a.txt");
        string dest = Dest("out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "old");
        using var cts = new CancellationTokenSource();

        Func<Task<ArchiveResult>> act = () => _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ =>
            {
                cts.Cancel();
                return Task.FromCanceled<ConflictDecision>(cts.Token);
            },
        }, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(dest, "0.txt")).Should().BeFalse();
        File.ReadAllText(Path.Combine(dest, "a.txt")).Should().Be("old");
        Directory.GetDirectories(dest, ".pakko-*").Should().BeEmpty();
    }

    // T-F638: a window that is closed answers its open question with Skip, and the run is cancelled: that answer is no go-ahead.
    [Fact]
    public async Task ExtractAsync_CancelledWhileTheLastEntrysConflictIsAnsweredSkip_ThrowsAndCommitsNothing()
    {
        string zip = WriteZip("last.zip", "0.txt", "a.txt");
        string dest = Dest("out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "old");
        using var cts = new CancellationTokenSource();

        Func<Task<ArchiveResult>> act = () => _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ =>
            {
                cts.Cancel();
                return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip });
            },
        }, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(dest, "0.txt")).Should().BeFalse();
        File.ReadAllText(Path.Combine(dest, "a.txt")).Should().Be("old");
        Directory.GetDirectories(dest, ".pakko-*").Should().BeEmpty();
    }

    // T-F636: each source has its own counter; one with no file to read still says where the run is.
    [Fact]
    public async Task ArchiveAsync_SeparateArchives_AnEmptyFolderAfterAFile_TakesNothingBack()
    {
        string file = _temp.CreateFile("a.txt", new string('a', 100_000));
        string last = _temp.CreateFile("z.txt", new string('z', 100_000));
        string empty = Directory.CreateDirectory(Path.Combine(_temp.Path, "empty")).FullName;
        var percents = new List<int>();

        await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [file, empty, last],
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
            CompressionLevel = System.IO.Compression.CompressionLevel.NoCompression,
            MaxThreads = 1,
        }, new RecordingProgress(r => { lock (percents) percents.Add(r.Percent); }));

        percents.Should().Contain(p => p >= 50).And.BeInAscendingOrder();
    }

    [Fact]
    public async Task ArchiveAsync_SingleArchive_CancelledBetweenSources_ThrowsAndCommitsNothing()
    {
        // Sequential single-archive writer (few files): cancel after the first source's progress
        // report; the loop used to `break` and commit a partial archive of all "sources".
        string[] files = new[] { _temp.CreateFile("a.txt", new string('a', 4096)), _temp.CreateFile("b.txt"), _temp.CreateFile("c.txt") };
        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<ProgressReport>(r => { if (r.BytesTransferred > 0) cts.Cancel(); });

        Func<Task<ArchiveResult>> act = () => _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = files,
            DestinationFolder = Dest("out"),
            ArchiveName = "partial",
        }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(Dest("out"), "partial.zip")).Should().BeFalse();
    }

    [Fact]
    public async Task ArchiveAsync_SingleArchive_ParallelWriter_CancelledMidway_ThrowsAndCommitsNothing()
    {
        // Above the parallel threshold (64 files): the producer loop used to `break` on cancel.
        string dir = Path.Combine(_temp.Path, "many");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 200; i++)
            File.WriteAllText(Path.Combine(dir, $"f{i:D3}.txt"), new string('x', 2048));
        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<ProgressReport>(r => { if (r.BytesTransferred > 0) cts.Cancel(); });

        Func<Task<ArchiveResult>> act = () => _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [dir],
            DestinationFolder = Dest("out"),
            ArchiveName = "many",
        }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(Dest("out"), "many.zip")).Should().BeFalse();
    }

    [Fact]
    public async Task ExtractAsync_SelectedEntriesOnly_SourcePartialNotDeletable()
    {
        string zip = WriteZip("subset.zip", "a.txt", "b.txt");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip],
            DestinationFolder = Dest("out"),
            SelectedEntryPaths = ["a.txt"],
        });

        result.Errors.Should().BeEmpty();
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Partial);
        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractAsync_CorruptZip_SourceNotProcessed()
    {
        string zip = Path.Combine(_temp.Path, "corrupt.zip");
        File.WriteAllBytes(zip, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5, 6, 7, 8]);

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = Dest("out") });

        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractAsync_OneGoodOneCorrupt_OnlyGoodCompleted()
    {
        string good = WriteZip("good.zip", "a.txt");
        string corrupt = Path.Combine(_temp.Path, "corrupt.zip");
        File.WriteAllBytes(corrupt, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4]);

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions { ArchivePaths = [good, corrupt], DestinationFolder = Dest("out") });

        result.FullyProcessedSources.Should().Equal(good);
    }

    [Fact]
    public async Task ExtractAsync_CancelledBetweenArchives_Throws()
    {
        string first = WriteZip("first.zip", "a.txt");
        string second = WriteZip("second.zip", "b.txt");
        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<ProgressReport>(r => { if (r.Percent >= 50) cts.Cancel(); });

        Func<Task<ArchiveResult>> act = () => _sut.ExtractAsync(
            new ExtractOptions { ArchivePaths = [first, second], DestinationFolder = Dest("out") }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ExtractAsync_AlreadyCancelledToken_Throws()
    {
        string zip = WriteZip("a.zip", "a.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task<ArchiveResult>> act = () => _sut.ExtractAsync(new ExtractOptions { ArchivePaths = [zip], DestinationFolder = Dest("out") }, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // --- Creation ---

    [Fact]
    public async Task ArchiveAsync_SeparateArchives_EverySourceCompleted()
    {
        string[] files = new[] { _temp.CreateFile("a.txt"), _temp.CreateFile("b.txt"), _temp.CreateFile("c.txt") };

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = files,
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.FullyProcessedSources.Should().BeEquivalentTo(files);
    }

    [Fact]
    public async Task ArchiveAsync_SeparateArchives_MissingSource_OnlyThatOneNotCompleted()
    {
        string a = _temp.CreateFile("a.txt");
        string missing = Path.Combine(_temp.Path, "missing.txt");

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [a, missing],
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.FullyProcessedSources.Should().Equal(a);
        result.Sources.Select(s => s.Path).Should().Equal(a);
    }

    [Fact]
    public async Task ArchiveAsync_SeparateArchives_TwentySourcesOneLocked_ExactlyOneNotCompleted()
    {
        var files = Enumerable.Range(1, 20).Select(i => _temp.CreateFile($"f{i:D2}.txt")).ToList();
        using var locked = new FileStream(files[7], FileMode.Open, FileAccess.Read, FileShare.None);

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = files,
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.FullyProcessedSources.Should().BeEquivalentTo(files.Where((_, i) => i != 7));
    }

    [Fact]
    public async Task ArchiveAsync_SeparateArchives_FolderWithOneLockedFile_ThatFolderPartialOthersCompleted()
    {
        // The archive for the folder is still committed (its other files made it in), so only the
        // worker's own issue count can mark it Partial — the shared bags hold every worker's issues.
        var dirs = Enumerable.Range(1, 4).Select(i =>
        {
            string dir = Path.Combine(_temp.Path, $"d{i}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
            return dir;
        }).ToList();
        using var locked = new FileStream(Path.Combine(dirs[2], "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None);

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = dirs,
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.CreatedFiles.Should().HaveCount(4);
        result.Sources.Single(s => s.Path == dirs[2]).Outcome.Should().Be(SourceOutcome.Partial);
        result.FullyProcessedSources.Should().BeEquivalentTo(dirs.Where((_, i) => i != 2));
    }

    [Theory]
    [InlineData(@"C:\src\dir", @"C:\src\dir\out\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"C:\src\dir", @"C:\src\DIR\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"C:\src\dir", @"C:\src\dir2\dir.zip", null)]
    [InlineData(@"C:\src\dir", @"C:\src\dir.zip", null)]
    [InlineData(@"C:\", @"C:\archive.zip", PartialCause.DriveRoot)]
    [InlineData(@"C:\src\dir.zip", @"C:\src\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"C:\src\dir\", @"C:\src\dir\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"C:/src/dir", @"C:\src\dir\a\b\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"C:\src\di", @"C:\src\dir\dir.zip", null)]
    [InlineData(@"C:\src\dir\out", @"C:\src\dir\dir.zip", null)]
    [InlineData(@"\\server\share\dir", @"\\server\share\dir\dir.zip", PartialCause.HoldsAnOutput)]
    [InlineData(@"\\server\share\dir", @"\\server\share\other\dir.zip", null)]
    public void DowngradeSourcesContainingOutputs_OnlySourcesContainingAnOutput(string source, string created, PartialCause? cause)
    {
        SourceResult[] sources = new[] { new SourceResult { Path = source, Outcome = SourceOutcome.Completed } };

        IReadOnlyList<SourceResult> result = SourceOutcomeRules.DowngradeSourcesContainingOutputs(sources, [created]);

        result.Single().Outcome.Should().Be(cause is null ? SourceOutcome.Completed : SourceOutcome.Partial);
        // T-F435: the App's not-deleted dialog names the reason a source is kept.
        result.Single().Cause.Should().Be(cause);
    }

    // T-F502: one archive per item compared every source with every output path (O(S x C)): 20,000
    // of each took 9 s on that alone, 60,000 well over a minute; the set takes a few seconds even under
    // the whole suite's load (a 20,000 / 5 s version failed there once). Paths that do not exist reach
    // only the path comparison and one Directory.Exists per source.
    // T-F516: on a pool thread (Task.Run) it waited for one behind the whole suite's blocking tests
    // and timed out at 45 s three runs in a row, while alone it took 3 s; it runs on its own thread.
    // It timed out once more on its own thread (2026-11-13, PR #235's last run), so it runs in the
    // nightly Slow tier, as the user decided: a time bound under the whole suite's load is no signal.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task DowngradeSourcesContainingOutputs_ManySourcesAndOutputs_IsNotQuadratic()
    {
        const int count = 60_000;
        string root = Path.Combine(_temp.Path, "missing");
        SourceResult[] sources = [.. Enumerable.Range(0, count).Select(i =>
            new SourceResult { Path = Path.Combine(root, "src", $"item-{i}"), Outcome = SourceOutcome.Completed })];
        string[] outputs = [.. Enumerable.Range(0, count).Select(i => Path.Combine(root, "src", $"item-{i}.zip"))];

        Task<IReadOnlyList<SourceResult>> run = Task.Factory.StartNew(
            () => SourceOutcomeRules.DowngradeSourcesContainingOutputs(sources, outputs),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        IReadOnlyList<SourceResult> result = await run.WaitAsync(TimeSpan.FromSeconds(45));

        result.Should().OnlyContain(s => s.Outcome == SourceOutcome.Completed);
    }

    // T-F419: an output that exists but cannot be resolved may lie anywhere, so every existing
    // source counts as holding it; one that resolves elsewhere holds none (T-F497 keeps both).
    [Theory]
    [InlineData(false, PartialCause.HoldsAnOutput)]
    [InlineData(true, null)]
    public void DowngradeSourcesContainingOutputs_AnOutputThatCannotBeResolved_KeepsEveryExistingSource(bool resolves, PartialCause? cause)
    {
        string source = _temp.CreateFile("source.txt", "s");
        Directory.CreateDirectory(Path.Combine(_temp.Path, "elsewhere"));
        string output = _temp.CreateFile(Path.Combine("elsewhere", "out.zip"), "zip");
        SourceResult[] sources = [new SourceResult { Path = source, Outcome = SourceOutcome.Completed }];

        IReadOnlyList<SourceResult> result = SourceOutcomeRules.DowngradeSourcesContainingOutputs(
            sources, [output], (path, folders) => resolves ? Archiver.Core.IO.PathIdentity.SelfAndAncestors(path, folders) : null);

        result.Single().Outcome.Should().Be(cause is null ? SourceOutcome.Completed : SourceOutcome.Partial);
        result.Single().Cause.Should().Be(cause);
    }

    [Fact]
    public async Task ArchiveAsync_SingleArchive_Clean_EverySourceCompleted()
    {
        string a = _temp.CreateFile("a.txt");
        string dir = Path.Combine(_temp.Path, "dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "inner.txt"), "x");

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [a, dir],
            DestinationFolder = Dest("out"),
            ArchiveName = "all",
        });

        result.FullyProcessedSources.Should().BeEquivalentTo([a, dir]);
    }

    [Fact]
    public async Task ArchiveAsync_SingleArchive_OneSourceMissing_NoSourceDeletable()
    {
        string a = _temp.CreateFile("a.txt");

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [a, Path.Combine(_temp.Path, "missing.txt")],
            DestinationFolder = Dest("out"),
            ArchiveName = "all",
        });

        result.CreatedFiles.Should().HaveCount(1);
        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveAsync_SourceWithTrailingSeparator_RecordedTrimmed()
    {
        string dir = Path.Combine(_temp.Path, "dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "inner.txt"), "x");

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [dir + Path.DirectorySeparatorChar],
            DestinationFolder = Dest("out"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.FullyProcessedSources.Should().Equal(dir);
    }

    [Fact]
    public async Task ArchiveAsync_DestinationInsideSource_SourceNotDeletable()
    {
        string dir = Path.Combine(_temp.Path, "dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "inner.txt"), "x");

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [dir],
            DestinationFolder = Path.Combine(dir, "archives"),
            Mode = ArchiveMode.SeparateArchives,
        });

        result.CreatedFiles.Should().ContainSingle();
        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveAsync_SingleArchiveSkippedAsExisting_NoSourceDeletable()
    {
        string a = _temp.CreateFile("a.txt");
        var options = new ArchiveOptions
        {
            SourcePaths = [a],
            DestinationFolder = Dest("out"),
            ArchiveName = "one",
            OnConflict = ConflictBehavior.Skip,
        };
        await _sut.ArchiveAsync(options);

        ArchiveResult result = await _sut.ArchiveAsync(options);

        result.FullyProcessedSources.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ArchiveMode.SeparateArchives)]
    [InlineData(ArchiveMode.SingleArchive)]
    public async Task ArchiveAsync_AlreadyCancelledToken_Throws(ArchiveMode mode)
    {
        string a = _temp.CreateFile("a.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task<ArchiveResult>> act = () => _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [a],
            DestinationFolder = Dest("out"),
            ArchiveName = "one",
            Mode = mode,
        }, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // --- Router ---

    [Fact]
    public async Task Router_MergesSourcesFromBothEngines_UnsupportedNeverDeletable()
    {
        string zip = WriteZip("a.zip", "x.txt");
        string tar = Path.Combine(_temp.Path, "b.tar");
        byte[] header = new byte[512];
        "ustar"u8.CopyTo(header.AsSpan(257));
        File.WriteAllBytes(tar, header);
        string rar = Path.Combine(_temp.Path, "c.rar");
        File.WriteAllBytes(rar, [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);

        var tarService = new SourcesTarService(new ArchiveResult
        {
            Sources = [new SourceResult { Path = tar, Outcome = SourceOutcome.Completed }],
        });
        var router = new ExtractionRouter(_sut, tarService, new TarCapabilities(), new GroupPolicyOptions());

        ArchiveResult result = await router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar, rar], DestinationFolder = Dest("out") });

        result.FullyProcessedSources.Should().BeEquivalentTo([zip, tar]);
    }

    [Fact]
    public async Task Router_TarEngineCancelled_PropagatesAfterZipPartRan()
    {
        string zip = WriteZip("a.zip", "x.txt");
        string tar = Path.Combine(_temp.Path, "b.tar");
        byte[] header = new byte[512];
        "ustar"u8.CopyTo(header.AsSpan(257));
        File.WriteAllBytes(tar, header);
        var router = new ExtractionRouter(_sut, new SourcesTarService(null), new TarCapabilities(), new GroupPolicyOptions());

        Func<Task<ArchiveResult>> act = () => router.ExtractAsync(new ExtractOptions { ArchivePaths = [zip, tar], DestinationFolder = Dest("out") });

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}

// Returns the given result, or throws OperationCanceledException when given null.
file sealed class SourcesTarService(ArchiveResult? result) : ITarService
{
    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<bool> CanCreateSevenZipAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<TarCapabilities> DetectCapabilitiesAsync() => Task.FromResult(new TarCapabilities());

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => result is null ? throw new OperationCanceledException() : Task.FromResult(result);

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<ArchiveResult> CompressAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
