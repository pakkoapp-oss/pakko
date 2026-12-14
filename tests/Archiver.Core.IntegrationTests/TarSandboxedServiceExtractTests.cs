using System.Text;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// Exercises TarSandboxedService.ExtractAsync (T-F49, sandboxed since T-F52) against the real
/// system tar.exe. Fixtures are self-generated via TarBuilder (raw USTAR bytes) rather than a
/// prebuilt corpus — T-F50 owns the full multi-format fixture set later. The reject-case tests
/// reproduce the exploit documented in DECISIONS.md's T-F49 entry, most importantly the
/// symlink-escape test, which is a regression test for a confirmed sandbox escape found while
/// designing this pipeline.
/// </summary>
[Collection("TarSandbox")]
public sealed class TarSandboxedServiceExtractTests : IDisposable
{
    // T-F162: System.Progress<T> posts its callback via SynchronizationContext/ThreadPool, which
    // races against this test's own assertions right after ExtractAsync returns -- under a CI
    // runner's heavier ThreadPool contention (many other tests' subprocesses/tasks queued ahead
    // of it) that post can be delayed well past any bounded wait, not just a handful of
    // milliseconds. Reporting synchronously on the calling thread instead removes the race
    // entirely; matches the same-named helper already used this way across Archiver.Core.Tests
    // (e.g. TarSandboxedServiceProgressPollingTests).
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private readonly TarSandboxedService _sut = new(new GroupPolicyOptions());
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // T-F118: "a.txt" (root file) + "sub/b.txt" (nested) is a multi-root archive — no single
    // common containing folder — so this now lands under a "valid" subfolder named after the
    // archive, matching ZipArchiveService's smart-foldering for the identical shape.
    [Integration]
    public async Task ExtractAsync_ValidTar_ExtractsFilesWithContent()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
            new TarBuilder.Entry { Name = "sub/b.txt", Content = Encoding.ASCII.GetBytes("world") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        // T-F156: "a.txt" and "sub/b.txt" have no common containing folder — SingleFolder mode no
        // longer wraps this in a "valid" subfolder (T-F118 used to); see DECISIONS.md's T-F156 entry.
        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("hello");
        File.ReadAllText(Path.Combine(destDir, "sub", "b.txt")).Should().Be("world");
    }

    // T-F196, found 2026-09-24 during T-F195's on-device smoke test: an archive made the most
    // common real-world way (`tar -czf x.tar.gz -C dir .`) starts with a bare "./" entry and
    // prefixes every member with "./". Two independent failures: the sandbox couldn't stat "./"
    // ("Can't stat existing object: Permission denied"), and the root-shape decision read "." as a
    // single root folder — silently dropping root-level files. Must produce the exact same tree as
    // the same content archived without the "./" prefix, for every root shape.
    [Integration]
    public async Task ExtractAsync_DotRootMultiRoot_MatchesPlainArchiveTree()
        => await AssertDotRootParityAsync([("a.txt", "hello"), ("sub/b.txt", "world")]);

    [Integration]
    public async Task ExtractAsync_DotRootSingleFolder_MatchesPlainArchiveTree()
        => await AssertDotRootParityAsync([("proj/a.txt", "hello"), ("proj/sub/b.txt", "world")]);

    [Integration]
    public async Task ExtractAsync_DotRootSingleFile_MatchesPlainArchiveTree()
        => await AssertDotRootParityAsync([("only.txt", "hello")]);

    // T-F335: tar.exe lists an older entry with its year and no time; the listing must say so
    // instead of passing midnight off as the time.
    [Integration]
    public async Task ListEntriesAsync_OldAndRecentEntries_SayWhetherTheTimeIsKnown()
    {
        var old = new DateTime(2020, 2, 3, 12, 0, 0, DateTimeKind.Local);
        DateTime recent = DateTime.Now.AddDays(-1);
        string archivePath = Path.Combine(_temp.Path, "dates.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "old.txt", Content = [1], ModifiedUnixSeconds = new DateTimeOffset(old).ToUnixTimeSeconds() },
            new TarBuilder.Entry { Name = "recent.txt", Content = [1], ModifiedUnixSeconds = new DateTimeOffset(recent).ToUnixTimeSeconds() },
        ]);

        ArchiveListResult listing = await new TarSandboxedService(new GroupPolicyOptions()) { InProcessReading = false }.ListEntriesAsync(archivePath);
        ArchiveListResult inProcess = await _sut.ListEntriesAsync(archivePath);

        listing.Success.Should().BeTrue();
        ArchiveEntryInfo oldEntry = listing.Entries.Single(e => e.Path == "old.txt");
        oldEntry.Modified.Should().Be(old.Date);
        oldEntry.ModifiedHasTime.Should().BeFalse();
        listing.Entries.Single(e => e.Path == "recent.txt").ModifiedHasTime.Should().BeTrue();
        // T-F579: .NET reads the header's time to the second, whatever its age.
        inProcess.Entries.Single(e => e.Path == "old.txt").Modified.Should().Be(old);
        inProcess.Entries.Single(e => e.Path == "old.txt").ModifiedHasTime.Should().BeTrue();
    }

    // T-F470: browsing lists what extraction refuses (T-F49) - a link and a name leaving the root show
    // in the listing, so the user sees why the archive is refused instead of an empty view.
    [Integration]
    public async Task ListEntriesAsync_LinkAndParentEntries_StillList()
    {
        string archivePath = Path.Combine(_temp.Path, "unsafe.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = [1] },
            new TarBuilder.Entry { Name = "link", TypeFlag = '2', LinkName = "a.txt" },
            new TarBuilder.Entry { Name = "../evil.txt", Content = [2] },
        ]);

        ArchiveListResult listing = await _sut.ListEntriesAsync(archivePath);

        listing.Success.Should().BeTrue();
        listing.Entries.Select(e => e.Path).Should().BeEquivalentTo(["a.txt", "link", "../evil.txt"]);
    }

    // T-F196: the Archive Browser path. Listing used to report tar's own "./"-prefixed names
    // verbatim, so the browser's root showed a lone folder named "." (confirmed on device). The
    // listing now reports the same paths as the plain archive, and a subset extraction using
    // exactly those listed paths must still map back to the real "./"-prefixed members.
    [Integration]
    public async Task ListThenExtractSelected_DotRootTarGz_ExtractsTheSelectedFile()
    {
        string archivePath = Path.Combine(_temp.Path, "dotroot_subset.tar.gz");
        ExternalTarFixtureBuilder.CreateCompressedTarOfDotRoot(archivePath, "-czf",
            [("a.txt", "hello"), ("sub/b.txt", "world")]);

        ArchiveListResult listing = await _sut.ListEntriesAsync(archivePath);
        listing.Success.Should().BeTrue();
        listing.Entries.Select(e => e.Path).Should().BeEquivalentTo(["a.txt", "sub", "sub/b.txt"]);
        string listedB = "sub/b.txt";

        string destDir = Path.Combine(_temp.Path, "out_subset");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            SelectedEntryPaths = [listedB],
        });

        result.Errors.Should().BeEmpty();
        Directory.GetFiles(destDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(destDir, f))
            .Should().Equal([Path.Combine("sub", "b.txt")]);
    }

    private async Task AssertDotRootParityAsync((string Name, string Content)[] entries)
    {
        string plainArchive = Path.Combine(_temp.Path, "plain.tar.gz");
        string dotArchive = Path.Combine(_temp.Path, "dot.tar.gz");
        ExternalTarFixtureBuilder.CreateCompressedTar(plainArchive, "-czf", entries);
        ExternalTarFixtureBuilder.CreateCompressedTarOfDotRoot(dotArchive, "-czf", entries);

        async Task<string[]> ExtractTreeAsync(string archive, string dest)
        {
            ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archive],
                DestinationFolder = dest,
                Mode = ExtractMode.SingleFolder,
            });
            result.Errors.Should().BeEmpty();
            result.Success.Should().BeTrue();
            return [.. Directory.GetFiles(dest, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dest, f) + "=" + File.ReadAllText(f))
                .Order(StringComparer.Ordinal)];
        }

        string[] plainTree = await ExtractTreeAsync(plainArchive, Path.Combine(_temp.Path, "out_plain"));
        string[] dotTree = await ExtractTreeAsync(dotArchive, Path.Combine(_temp.Path, "out_dot"));

        dotTree.Should().Equal(plainTree);
        dotTree.Should().HaveCount(entries.Length);
    }

    // T-F169: mirrors ZipArchiveServiceArchiveTests.ArchiveAsync_CancelMidArchive_
    // NoUnhandledException's tolerant shape (cancellation may land before/during/after the real
    // sandboxed subprocess) — no prior test in this repo cancelled a real in-flight
    // TarSandboxedService.ExtractAsync call; only test-harness-local cancellations existed
    // (TarSandboxedServiceProgressPollingTests cancels just the progress-polling sub-component).
    // Also confirms no orphaned quarantine directory survives: TarSandboxScope is IDisposable and
    // disposed via `using` even when the call is cancelled, so its Guid-named quarantine root
    // under %TEMP%\PakkoTarSandbox\ should never linger — snapshot the parent directory's real
    // subfolders before/after rather than reaching into TarSandboxScope's private naming (the
    // scope instance itself never escapes ExtractSingleArchiveAsync to a caller).
    [Integration]
    public async Task ExtractAsync_CancelMidExtraction_NoUnhandledExceptionNoOrphanedQuarantineDir()
    {
        string sandboxParent = Path.Combine(Path.GetTempPath(), "PakkoTarSandbox");
        HashSet<string> quarantineDirsBefore = Directory.Exists(sandboxParent)
            ? Directory.GetDirectories(sandboxParent).ToHashSet()
            : [];

        string archivePath = Path.Combine(_temp.Path, "cancel_test.tar");
        TarBuilder.Entry[] entries = Enumerable.Range(1, 20)
            .Select(i => new TarBuilder.Entry
            {
                Name = $"file{i}.txt",
                Content = Encoding.ASCII.GetBytes(new string('x', 64 * 1024)),
            })
            .ToArray();
        TarBuilder.WriteTar(archivePath, entries);

        string destDir = Path.Combine(_temp.Path, "out");
        using var cts = new CancellationTokenSource();
        _ = Task.Delay(5).ContinueWith(_ => cts.Cancel());

        ArchiveResult? result = null;
        try
        {
            result = await _sut.ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archivePath],
                DestinationFolder = destDir,
                Mode = ExtractMode.SingleFolder,
            }, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation fires mid-operation.
        }

        result?.Errors.Should().BeEmpty();

        HashSet<string> quarantineDirsAfter = Directory.Exists(sandboxParent)
            ? Directory.GetDirectories(sandboxParent).ToHashSet()
            : [];
        quarantineDirsAfter.Except(quarantineDirsBefore).Should().BeEmpty(
            because: "TarSandboxScope's own quarantine directory must be cleaned up on cancellation, not just on success");
    }

    // T-F170: mirrors ZipArchiveServiceExtractTempDestResilienceTests.ExtractAsync_
    // DestinationFileLockedDuringCommitMerge_OtherEntriesStillExtractPerItemErrorRecorded —
    // TryMoveSingleEntryAsync's File.Move used to have no try/catch at all, so a single locked
    // destination file aborted every remaining file in ExtractSingleArchiveAsync's move-phase loop
    // too (uncaught UnauthorizedAccessException, confirmed empirically same as the ZIP side — see
    // DECISIONS.md's T-F170 entry).
    [Integration]
    public async Task ExtractAsync_DestinationFileLockedDuringMovePhase_OtherEntriesStillExtractPerItemErrorRecorded()
    {
        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        string lockedDestFile = Path.Combine(destDir, "conflict.txt");
        File.WriteAllText(lockedDestFile, "pre-existing locked content");

        string archivePath = Path.Combine(_temp.Path, "archive.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "conflict.txt", Content = Encoding.ASCII.GetBytes("new content that should overwrite") },
            new TarBuilder.Entry { Name = "safe.txt", Content = Encoding.ASCII.GetBytes("unrelated entry") },
        ]);

        using FileStream handle = File.Open(lockedDestFile, FileMode.Open, FileAccess.Read, FileShare.Read);

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Overwrite,
        });

        // T-F170 fix: a locked destination file is a per-item failure, not a whole-archive one —
        // safe.txt (no conflict) must still land, and the archive is NOT silently reported as a
        // full success (a file the user asked to overwrite did not arrive).
        result.Success.Should().BeFalse();
        File.ReadAllText(Path.Combine(destDir, "safe.txt")).Should().Be("unrelated entry");
        File.ReadAllText(lockedDestFile).Should().Be("pre-existing locked content",
            "the locked file could not be overwritten, so its original content must survive untouched");
    }

    // T-F263 (tar on the shared committer): the move phase used to write straight into the
    // destination, so a cancel partway through left the files moved so far — against the
    // hard constraint "no partial files on cancel or failure". Cancelling at the first move-phase
    // progress report must leave the destination without a single new file.
    [Integration]
    public async Task ExtractAsync_CancelDuringMovePhase_DestinationGetsNoFiles()
    {
        string archivePath = Path.Combine(_temp.Path, "many.tar");
        TarBuilder.WriteTar(archivePath, Enumerable.Range(0, 40)
            .Select(i => new TarBuilder.Entry { Name = $"f{i:D2}.txt", Content = Encoding.ASCII.GetBytes("x" + i) }));
        string destDir = Path.Combine(_temp.Path, "out");

        // T-F395: the move's points depend on the file count.
        TarSandboxedService.ProgressSplit split = TarSandboxedService.ExtractionProgressSplit(40, 40 * 2, mergesIntoExisting: false);
        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<ProgressReport>(r =>
        {
            if (r.Percent > split.ExtractionEnd && r.Percent <= split.MoveEnd)
                cts.Cancel();
        });

        Func<Task> act = () => _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath], DestinationFolder = destDir, Mode = ExtractMode.SingleFolder,
        }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        cts.IsCancellationRequested.Should().BeTrue("the move phase must have been reached");
        // T-F309: the destination this run created goes too, not only its files.
        Directory.Exists(destDir).Should().BeFalse();
    }

    // Rename on conflict picks "a (1).txt" by looking at the destination; with staging, an entry
    // of this archive already named "a (1).txt" (moved first — it sorts before "a.txt") must not
    // be overwritten by the renamed copy.
    [Integration]
    public async Task ExtractAsync_RenameOnConflict_DoesNotOverwriteAnEntryWithTheRenamedName()
    {
        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "already there");

        string archivePath = Path.Combine(_temp.Path, "names.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("archive a") },
            new TarBuilder.Entry { Name = "a (1).txt", Content = Encoding.ASCII.GetBytes("archive a (1)") },
        ]);

        // tar.exe's run lands the files in its own (sorted) order; the readers by index (helper,
        // .NET, T-F579) place them in archive order. Either way nothing is overwritten.
        ArchiveResult result = await new TarSandboxedService(new GroupPolicyOptions()) { InProcessReading = false }.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath], DestinationFolder = destDir, Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Rename,
        });

        result.Success.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("already there");
        File.ReadAllText(Path.Combine(destDir, "a (1).txt")).Should().Be("archive a (1)");
        File.ReadAllText(Path.Combine(destDir, "a (2).txt")).Should().Be("archive a");

        string inProcessDir = Path.Combine(_temp.Path, "out-dotnet");
        Directory.CreateDirectory(inProcessDir);
        File.WriteAllText(Path.Combine(inProcessDir, "a.txt"), "already there");
        ArchiveResult inProcess = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath], DestinationFolder = inProcessDir, Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Rename,
        });

        inProcess.Success.Should().BeTrue(string.Join("; ", inProcess.Errors.Select(e => e.Message)));
        Directory.GetFiles(inProcessDir).Select(File.ReadAllText)
            .Should().BeEquivalentTo(["already there", "archive a", "archive a (1)"]);
    }

    // T-F205: mirrors ZipArchiveServiceExtractTests.ExtractAsync_SingleRootFolder_KeepsRootFolder —
    // SingleFolder mode extracts with full paths, keeping the single root folder.
    [Integration]
    public async Task ExtractAsync_SingleRootFolder_KeepsRootFolder()
    {
        string archivePath = Path.Combine(_temp.Path, "wrapped.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "myFolder/a.txt", Content = Encoding.ASCII.GetBytes("hello") },
            new TarBuilder.Entry { Name = "myFolder/b.txt", Content = Encoding.ASCII.GetBytes("world") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "myFolder", "a.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "myFolder", "b.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "a.txt")).Should().BeFalse();
    }

    // T-F156: mirrors ZipArchiveServiceExtractTests.ExtractAsync_MultipleRootItems_
    // ExtractsFlatWithoutSubfolder — two root-level files with no common containing folder no
    // longer get wrapped in a subfolder named after the archive under SingleFolder mode (T-F118
    // used to) — reversed per a direct user decision; see DECISIONS.md's T-F156 entry.
    [Integration]
    public async Task ExtractAsync_MultipleRootItems_ExtractsFlatWithoutSubfolder()
    {
        string archivePath = Path.Combine(_temp.Path, "bundle.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "file1.txt", Content = Encoding.ASCII.GetBytes("one") },
            new TarBuilder.Entry { Name = "file2.txt", Content = Encoding.ASCII.GetBytes("two") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "file1.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "file2.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(destDir, "bundle")).Should().BeFalse();
    }

    // T-F118: SeparateFolders mode already isolates destDir per-archive (alreadyIsolated=true) —
    // smart-foldering must not double-wrap on top of that, matching ZIP's identical rule.
    [Integration]
    public async Task ExtractAsync_SeparateFoldersMode_MultiRootArchive_DoesNotDoubleWrap()
    {
        string archivePath = Path.Combine(_temp.Path, "bundle.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "file1.txt", Content = Encoding.ASCII.GetBytes("one") },
            new TarBuilder.Entry { Name = "file2.txt", Content = Encoding.ASCII.GetBytes("two") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SeparateFolders,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "bundle", "file1.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "bundle", "file2.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(destDir, "bundle", "bundle")).Should().BeFalse();
    }

    [Integration]
    public async Task ExtractAsync_RenameConflict_CreatesNumberedCopyWithoutOverwriting()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new content") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "original content");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Rename,
        });

        result.Success.Should().BeTrue();
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("original content");
        File.ReadAllText(Path.Combine(destDir, "a (1).txt")).Should().Be("new content");
    }

    // T-F87: an archive whose only entry conflict-skips must not appear in CreatedFiles, and
    // must record a whole-archive SkippedFile (Path == archivePath) — the signal MainViewModel
    // uses to avoid deleting a source that was never actually extracted when
    // DeleteAfterOperation is on.
    [Integration]
    public async Task ExtractAsync_AllEntriesConflictSkipped_ExcludesArchiveFromCreatedFilesAndRecordsWholeArchiveSkip()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new content") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "original content");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Skip,
        });

        result.CreatedFiles.Should().BeEmpty();
        result.SkippedFiles.Should().Contain(s => s.Path == archivePath);
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("original content");
    }

    // T-F383: as ZipArchiveServiceUserSkipTests' case of the same name, in the mode the App uses.
    [Integration]
    public async Task ExtractAsync_UserChoseSkipAll_SeparateFolders_NothingCreatedAndTheAnswersCounted()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new a") },
            new TarBuilder.Entry { Name = "b.txt", Content = Encoding.ASCII.GetBytes("new b") },
        ]);
        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(Path.Combine(destDir, "valid"));
        File.WriteAllText(Path.Combine(destDir, "valid", "a.txt"), "old");
        File.WriteAllText(Path.Combine(destDir, "valid", "b.txt"), "old");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SeparateFolders,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ => Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip, ApplyToAll = true }),
        });

        result.CreatedFiles.Should().BeEmpty();
        result.UserSkippedEntryCount.Should().Be(2);
        result.Outcome.Should().Be(OperationOutcome.Completed);
    }

    // T-F216: an explicit "Skip, apply to all" is the user's decision — no per-entry "already
    // exists" lines and no "every entry was skipped" warning, as for ZIP
    // (ZipArchiveServiceUserSkipTests). Nothing was extracted, so the source stays NotProcessed.
    [Integration]
    public async Task ExtractAsync_UserChoseSkipAll_NoSkipWarningsAndSourceNotProcessed()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new a") },
            new TarBuilder.Entry { Name = "b.txt", Content = Encoding.ASCII.GetBytes("new b") },
        ]);
        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "old");
        File.WriteAllText(Path.Combine(destDir, "b.txt"), "old");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ => Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip, ApplyToAll = true }),
        });

        result.SkippedFiles.Should().BeEmpty();
        result.CreatedFiles.Should().BeEmpty();
        result.UserSkippedEntryCount.Should().Be(2, "T-F383: unnamed, but counted");
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.NotProcessed);
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("old");
    }

    // T-F216: an unlisted user skip must still keep a partly extracted archive from counting as
    // fully processed ("Delete after operation" must not delete it).
    [Integration]
    public async Task ExtractAsync_UserSkippedOneEntry_SourcePartial()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new a") },
            new TarBuilder.Entry { Name = "b.txt", Content = Encoding.ASCII.GetBytes("new b") },
        ]);
        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "old");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ => Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip }),
        });

        result.SkippedFiles.Should().BeEmpty();
        result.UserSkippedEntryCount.Should().Be(1);
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Partial);
        File.ReadAllText(Path.Combine(destDir, "b.txt")).Should().Be("new b");
    }

    // T-F06: per-entry Ask conflict resolution against a real tar.exe extraction — mirrors
    // ZipArchiveServiceExtractTests' equivalent case.
    [Integration]
    public async Task ExtractAsync_ConflictAsk_RenameResolution_CreatesNumberedCopyWithoutOverwriting()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new content") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "original content");

        int callCount = 0;
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = _ =>
            {
                callCount++;
                return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Rename });
            }
        });

        result.Success.Should().BeTrue();
        callCount.Should().Be(1);
        File.ReadAllText(Path.Combine(destDir, "a.txt")).Should().Be("original content");
        File.ReadAllText(Path.Combine(destDir, "a (1).txt")).Should().Be("new content");
    }

    // T-F268 step 5: as for ZIP, the prompt gets the incoming file's size and time (from the
    // quarantined copy tar.exe wrote).
    [Integration]
    public async Task ExtractAsync_ConflictAsk_PassesTheIncomingFileSizeAndTime()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("new content") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(destDir, "a.txt"), "original content");

        ConflictInfo? asked = null;
        await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = info =>
            {
                asked = info;
                return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip });
            }
        });

        asked.Should().NotBeNull();
        asked!.IncomingSize.Should().Be("new content".Length);
        asked.IncomingModified.Should().NotBeNull();
    }

    [Integration]
    public async Task ExtractAsync_ArchiveHasZoneIdentifier_PropagatesMotwToExtractedFile()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
        ]);
        File.WriteAllText(archivePath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "a.txt") + ":Zone.Identifier").Should().BeTrue();
    }

    [Integration]
    public async Task ExtractAsync_MotwModeDisabled_DoesNotPropagateZoneIdentifier()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
        ]);
        File.WriteAllText(archivePath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        string destDir = Path.Combine(_temp.Path, "out");
        var sut = new TarSandboxedService(new GroupPolicyOptions { MotwMode = MotwMode.Disabled });
        ArchiveResult result = await sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "a.txt") + ":Zone.Identifier").Should().BeFalse();
    }

    // T-F360: through the router App and CLI use, so a copy of the options that drops the choice
    // would show here.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ExtractThroughRouter_DownloadMarkChoice_PolicyWinsOtherwiseTheChoice(
        bool applyMark, bool policySetsAllFiles, bool expectMarked)
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("hello") },
        ]);
        File.WriteAllText(archivePath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        GroupPolicyOptions policy = policySetsAllFiles
            ? new GroupPolicyOptions { MotwMode = MotwMode.AllFiles, MotwModeSetByPolicy = true }
            : new GroupPolicyOptions();

        string destDir = Path.Combine(_temp.Path, "out");
        IExtractionRouter router = await PakkoServices.Create(policy).CreateExtractionRouterAsync();
        ArchiveResult result = await router.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ApplyDownloadMark = applyMark,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "a.txt") + ":Zone.Identifier").Should().Be(expectMarked);
    }

    [Integration]
    public async Task ExtractAsync_MotwModeUnsafeExtensionsOnly_PropagatesOnlyToUnsafeExtensions()
    {
        string archivePath = Path.Combine(_temp.Path, "valid.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "payload.exe", Content = Encoding.ASCII.GetBytes("hello") },
        ]);
        File.WriteAllText(archivePath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        string destDir = Path.Combine(_temp.Path, "out");
        var sut = new TarSandboxedService(new GroupPolicyOptions { MotwMode = MotwMode.UnsafeExtensionsOnly });
        ArchiveResult result = await sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "payload.exe") + ":Zone.Identifier").Should().BeTrue();
    }

    [Integration]
    public async Task ExtractAsync_ArchiveWithParentTraversalEntry_RejectsWholeArchive()
    {
        string archivePath = Path.Combine(_temp.Path, "evil_traversal.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "innocent.txt", Content = Encoding.ASCII.GetBytes("fine") },
            new TarBuilder.Entry { Name = "../evil.txt", Content = Encoding.ASCII.GetBytes("payload") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle();
        File.Exists(Path.Combine(_temp.Path, "evil.txt")).Should().BeFalse();
    }

    [Integration]
    public async Task ExtractAsync_ArchiveWithAlternateDataStreamEntry_RejectsWholeArchive()
    {
        string archivePath = Path.Combine(_temp.Path, "evil_ads.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "file.txt:hidden", Content = Encoding.ASCII.GetBytes("payload") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle();
    }

    [Integration]
    public async Task ExtractAsync_ArchiveWithReservedDeviceNameEntry_RejectsWholeArchive()
    {
        string archivePath = Path.Combine(_temp.Path, "evil_reserved.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "CON.txt", Content = Encoding.ASCII.GetBytes("payload") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle();
    }

    // T-F50: a truncated/malformed tar - tar.exe's own "-tf" listing pass (the first half of
    // ScanForUnsafeEntriesAsync's pre-scan) fails with a nonzero exit code before any entry
    // name/type check runs, surfacing as an IOException -> ArchiveError, not an unhandled
    // exception or a silently-empty result.
    [Integration]
    public async Task ExtractAsync_TruncatedTar_ReportsErrorAndExtractsNothing()
    {
        string archivePath = Path.Combine(_temp.Path, "corrupted.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "a.txt", Content = Encoding.ASCII.GetBytes("this content will be cut off") },
        ]);
        byte[] truncated = File.ReadAllBytes(archivePath)[..300]; // cut mid-header/data, well short of the real length
        File.WriteAllBytes(archivePath, truncated);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle();
        result.CreatedFiles.Should().BeEmpty();
    }

    // T-F94: a tar.gz whose declared uncompressed content is a huge run of a single repeated
    // byte (compresses to a tiny fraction of its declared size) is skipped by default (no
    // confirm callback wired) rather than extracted — a SkippedFile, not an ArchiveError, since
    // T-F94 changed this from an auto-reject to a declined-by-default confirmation. See
    // DECISIONS.md's T-F94 entry (supersedes T-F90's original auto-reject-only design).
    [Integration]
    public async Task ExtractAsync_ArchiveWithExtremeCompressionRatio_NoCallback_SkipsWholeArchive()
    {
        string archivePath = Path.Combine(_temp.Path, "bomb.tar.gz");
        string bombContent = new string('A', 5_000_000);
        ExternalTarFixtureBuilder.CreateCompressedTar(archivePath, "-czf", [("bomb.txt", bombContent)]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.CreatedFiles.Should().BeEmpty();
        result.SkippedFiles.Should().Contain(s => s.Path == archivePath);
        File.Exists(Path.Combine(destDir, "bomb.txt")).Should().BeFalse();
    }

    // T-F94: the same bomb-shaped archive, but with a confirm callback that returns true and
    // ample real disk space — extraction proceeds normally.
    [Integration]
    public async Task ExtractAsync_ArchiveWithExtremeCompressionRatio_CallbackConfirms_ExtractsNormally()
    {
        string archivePath = Path.Combine(_temp.Path, "bomb.tar.gz");
        string bombContent = new string('A', 5_000_000);
        ExternalTarFixtureBuilder.CreateCompressedTar(archivePath, "-czf", [("bomb.txt", bombContent)]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ConfirmCompressionBombExtraction = _ => Task.FromResult(true),
        });

        result.Success.Should().BeTrue();
        result.SkippedFiles.Should().BeEmpty();
        result.CreatedFiles.Should().ContainSingle();
        File.ReadAllText(Path.Combine(destDir, "bomb.txt")).Should().Be(bombContent);
    }

    // T-F05: SelectedEntryPaths restricts extraction to just the named entries — used by the
    // archive browser's "Extract selected" command. Whole-archive pre-scan still runs
    // unconditionally (this is exercised implicitly: extraction would fail here if it didn't,
    // since ScanForUnsafeEntriesAsync is what produces the name list ExpandSelection consumes).
    [Integration]
    public async Task ExtractAsync_SelectedEntryPaths_FilesOnly_ExtractsOnlySelectedFiles()
    {
        string archivePath = Path.Combine(_temp.Path, "nested.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "root.txt", Content = Encoding.ASCII.GetBytes("root") },
            new TarBuilder.Entry { Name = "docs/readme.txt", Content = Encoding.ASCII.GetBytes("readme") },
            new TarBuilder.Entry { Name = "docs/manual.txt", Content = Encoding.ASCII.GetBytes("manual") },
            new TarBuilder.Entry { Name = "src/main.cs", Content = Encoding.ASCII.GetBytes("code") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            SelectedEntryPaths = ["root.txt", "docs/readme.txt"],
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "root.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "docs", "readme.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "docs", "manual.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(destDir, "src")).Should().BeFalse();
    }

    // T-F142 regression: the progress byte total for a SelectedEntryPaths extraction (Archive
    // Browser's "Extract Selected") must reflect only the subset actually being extracted, not
    // declaredUncompressedSize (deliberately whole-archive, for the T-F94 compression-bomb check).
    // Using the whole-archive total here would stall the poll well short of its ceiling and claim
    // in the terminal report that bytes were transferred that were never written — caught during
    // an advisor review before this ever shipped. "big.bin" is deliberately much larger than the
    // selected "small.bin" so a whole-archive-total bug would be obvious (TotalBytes far exceeding
    // the real extracted content) rather than accidentally matching by coincidence.
    [Integration]
    public async Task ExtractAsync_SelectedEntryPaths_ProgressReportsSubsetByteTotalNotWholeArchive()
    {
        string archivePath = Path.Combine(_temp.Path, "mixed_sizes.tar");
        byte[] smallContent = Encoding.ASCII.GetBytes("selected");
        byte[] bigContent = new byte[64 * 1024];
        new Random(20260804).NextBytes(bigContent);
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "small.bin", Content = smallContent },
            new TarBuilder.Entry { Name = "big.bin", Content = bigContent },
        ]);

        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(reports.Add);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            SelectedEntryPaths = ["small.bin"],
        }, progress);

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "small.bin")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "big.bin")).Should().BeFalse();

        reports.Should().NotBeEmpty();
        // T-F307: the checking-phase report comes before any total is known.
        reports.Where(r => r.Phase == ProgressPhase.Transferring).Should().OnlyContain(r => r.TotalBytes == smallContent.Length,
            "the progress total must be the SELECTED subset's byte size, not the whole archive's (which includes the much larger, unselected big.bin)");
        reports[^1].BytesTransferred.Should().Be(smallContent.Length);
    }

    // T-F05: a selected folder path pulls in every entry nested under it, expanded to explicit
    // descendant member names before the "-xf" call (see DECISIONS.md's T-F05 spike entry).
    [Integration]
    public async Task ExtractAsync_SelectedEntryPaths_FolderPath_ExtractsAllDescendants()
    {
        string archivePath = Path.Combine(_temp.Path, "nested.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "root.txt", Content = Encoding.ASCII.GetBytes("root") },
            new TarBuilder.Entry { Name = "docs/readme.txt", Content = Encoding.ASCII.GetBytes("readme") },
            new TarBuilder.Entry { Name = "docs/sub/appendix.txt", Content = Encoding.ASCII.GetBytes("appendix") },
            new TarBuilder.Entry { Name = "src/main.cs", Content = Encoding.ASCII.GetBytes("code") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            SelectedEntryPaths = ["docs"],
        });

        result.Success.Should().BeTrue();
        File.Exists(Path.Combine(destDir, "docs", "readme.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "docs", "sub", "appendix.txt")).Should().BeTrue();
        File.Exists(Path.Combine(destDir, "root.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(destDir, "src")).Should().BeFalse();
    }

    // Regression test for the confirmed exploit in DECISIONS.md's T-F49 entry: a symlink entry
    // named "link" targeting ".." followed by "link/escaped.txt" caused raw tar.exe to write
    // escaped.txt one directory level above the extraction root. This proves the pre-scan blocks
    // the whole archive before -xf ever runs, so the escape can never be attempted.
    [Integration]
    public async Task ExtractAsync_ArchiveWithSymlinkEntry_RejectsWholeArchiveAndDoesNotEscape()
    {
        string archivePath = Path.Combine(_temp.Path, "evil_symlink.tar");
        TarBuilder.WriteTar(archivePath,
        [
            new TarBuilder.Entry { Name = "innocent.txt", Content = Encoding.ASCII.GetBytes("fine") },
            new TarBuilder.Entry { Name = "link", TypeFlag = '2', LinkName = ".." },
            new TarBuilder.Entry { Name = "link/escaped.txt", Content = Encoding.ASCII.GetBytes("escaped payload") },
        ]);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        result.Success.Should().BeFalse();
        // T-F256: the pre-scan's own message, not just "some error" — the AppContainer also fails
        // the symlink on its own (T-F52), which kept this test green with the pre-scan disabled.
        // An escape would land in the quarantine root, which the scope deletes, so a file check
        // alone cannot prove the pre-scan ran.
        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Contain("symlink, hardlink, device");
        File.Exists(Path.Combine(_temp.Path, "escaped.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(destDir, "link")).Should().BeFalse();
    }

    // T-F142 regression: ExtractionRouter.AdaptProgress used to unconditionally hardcode
    // BytesTransferred = 0, TotalBytes = 0 when bridging TarSandboxedService's old
    // IProgress<int> into the shared ProgressReport shape — meaning MainViewModel's speed/ETA
    // feature (which guards on TotalBytes > 0) was silently non-functional for every tar-family
    // extraction. ITarService.ExtractAsync now takes IProgress<ProgressReport> directly (matching
    // IArchiveService's contract), with real bytes for a single-archive extraction. This exercises
    // the real TarSandboxedService.ExtractAsync -> ExtractSingleArchiveAsync ->
    // PollExtractionProgressAsync/move-phase-reporting path against real tar.exe, not a fake.
    [Integration]
    public async Task ExtractAsync_SingleArchive_ReportsRealBytesTransferredNotHardcodedZero()
    {
        string archivePath = Path.Combine(_temp.Path, "sized.tar");
        byte[] content = new byte[64 * 1024];
        new Random(20260804).NextBytes(content);
        TarBuilder.WriteTar(archivePath, [new TarBuilder.Entry { Name = "a.bin", Content = content }]);

        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(reports.Add);

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        }, progress);

        result.Success.Should().BeTrue();

        reports.Should().NotBeEmpty();
        reports.Should().Contain(r => r.TotalBytes == content.Length,
            "TotalBytes must reflect the archive's real declared uncompressed size, not the hardcoded 0 from before this fix");
        reports[^1].Percent.Should().Be(100, "the operation must end with an explicit terminal 100% report");
        reports[^1].BytesTransferred.Should().Be(content.Length);
        reports[^1].TotalBytes.Should().Be(content.Length);
    }

    // T-F307: the listing passes before -xf read the whole archive (seconds to minutes for a large
    // .tar.bz2); they are reported as their own phase first, and its end is reported explicitly —
    // the byte poll does not run for an archive with no file bytes, which would otherwise keep
    // "checking" on screen through the whole extraction.
    [Integration]
    public async Task ExtractAsync_SingleArchive_ReportsCheckingFirstThenTransferring()
    {
        string archivePath = Path.Combine(_temp.Path, "sized.tar");
        TarBuilder.WriteTar(archivePath, [new TarBuilder.Entry { Name = "a.bin", Content = new byte[4096] }]);
        var reports = new List<ProgressReport>();

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ExtractMode.SingleFolder,
        }, new SynchronousProgress<ProgressReport>(reports.Add));

        result.Success.Should().BeTrue();
        reports[0].Should().BeEquivalentTo(new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive });
        reports.Skip(1).Should().OnlyContain(r => r.Phase == ProgressPhase.Transferring);
        reports[1].Should().BeEquivalentTo(new ProgressReport { Percent = 0, TotalBytes = 4096 });
    }

    // T-F590: .NET's first pass reads a whole tar.gz inside the open, about 5 s of 4 GiB with
    // "Testing" alone; the checking phase shows from before it.
    [Integration]
    public async Task TestAsync_TarGz_ReportsCheckingFirstThenTransferring()
    {
        string tarPath = Path.Combine(_temp.Path, "inner.tar");
        TarBuilder.WriteTar(tarPath, [new TarBuilder.Entry { Name = "a.bin", Content = new byte[4096] }]);
        string archivePath = Path.Combine(_temp.Path, "sized.tar.gz");
        using (FileStream input = File.OpenRead(tarPath))
        using (FileStream output = File.Create(archivePath))
        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Optimal))
            input.CopyTo(gzip);
        var reports = new List<ProgressReport>();

        ArchiveResult result = await _sut.TestAsync([archivePath], new SynchronousProgress<ProgressReport>(reports.Add));

        result.Success.Should().BeTrue();
        reports[0].Should().BeEquivalentTo(new ProgressReport { Percent = 0, Phase = ProgressPhase.CheckingArchive });
        reports.Skip(1).Should().OnlyContain(r => r.Phase == ProgressPhase.Transferring);
    }

    [Integration]
    public async Task ExtractAsync_ArchiveWithNoFileBytes_StillEndsTheCheckingPhaseBeforeTheResult()
    {
        string archivePath = Path.Combine(_temp.Path, "folders.tar");
        TarBuilder.WriteTar(archivePath, [new TarBuilder.Entry { Name = "empty.txt", Content = [] }]);
        var reports = new List<ProgressReport>();

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ExtractMode.SingleFolder,
        }, new SynchronousProgress<ProgressReport>(reports.Add));

        result.Success.Should().BeTrue();
        reports.Take(2).Select(r => (r.Phase, r.Percent)).Should().Equal(
            (ProgressPhase.CheckingArchive, 0), (ProgressPhase.Transferring, 0));
        reports.Skip(1).Should().OnlyContain(r => r.Phase == ProgressPhase.Transferring);
    }
}
