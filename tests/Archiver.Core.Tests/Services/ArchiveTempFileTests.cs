using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F312: an archive is written to a temporary file next to it and renamed into place. A sync client,
/// a backup program or an antivirus scanner can hold either file for a moment, so the rename retries
/// briefly before it gives up.
/// </summary>
public sealed class ArchiveTempFileTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // T-F528: in the work root next to the archive, which goes with it.
    [Fact]
    public void NewPath_NamesAFileInTheWorkRootNextToTheArchive_WithoutCreatingIt()
    {
        string dest = Path.Combine(_temp.Path, "big3.zip");

        string temp;
        using (WorkRoot work = ArchiveTempFile.WorkRootFor(dest))
        {
            temp = ArchiveTempFile.NewPath(work);

            string root = Path.GetDirectoryName(temp)!;
            Path.GetDirectoryName(root).Should().Be(_temp.Path);
            Path.GetFileName(root).Should().StartWith(WorkRoot.Prefix + TempOwner.CurrentTag + "-");
            Path.GetFileName(temp).Should().MatchRegex("^a-[0-9a-f]{32}\\.tmp$");
            File.Exists(temp).Should().BeFalse();
        }
        Directory.GetFileSystemEntries(_temp.Path).Should().BeEmpty();
    }

    [Fact]
    public void NewPath_SweepsALeftoverOfADeadRunOnThisMachine()
    {
        string machine = TempOwner.CurrentTag.Split('-')[0];
        string leftover = _temp.CreateFile($".pakko-a-{machine}-{Environment.ProcessId}-1-0123456789abcdef0123456789abcdef.tmp");

        using WorkRoot work = ArchiveTempFile.WorkRootFor(Path.Combine(_temp.Path, "big3.zip"));
        ArchiveTempFile.NewPath(work);

        File.Exists(leftover).Should().BeFalse("a process id with another start time is a reused id: its owner is gone");
    }

    // T-F379: a killed run's chunk folder was removed only by a later run large enough to make one.
    [Fact]
    public void NewPath_SweepsTheChunkFolderOfADeadRun_AndKeepsALiveRuns()
    {
        string machine = TempOwner.CurrentTag.Split('-')[0];
        string dead = Path.Combine(_temp.Path, $".pakko-tmp-{machine}-{Environment.ProcessId}-1-0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(dead);
        File.WriteAllText(Path.Combine(dead, "chunk.bin"), "compressed");
        File.SetAttributes(dead, File.GetAttributes(dead) | FileAttributes.Hidden);
        string live = Path.Combine(_temp.Path, TempOwner.NewName(".pakko-tmp-"));
        Directory.CreateDirectory(live);

        using WorkRoot work = ArchiveTempFile.WorkRootFor(Path.Combine(_temp.Path, "small.zip"));
        ArchiveTempFile.NewPath(work);

        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(live).Should().BeTrue("its owner is this process");
    }

    // T-F497: the parallel writer no longer sweeps by itself; the work root of its temporary file does.
    [Fact]
    public async Task ArchiveAsync_ParallelWriterRun_RemovesTheChunkFolderOfADeadRun()
    {
        string machine = TempOwner.CurrentTag.Split('-')[0];
        string output = Path.Combine(_temp.Path, "out");
        string dead = Path.Combine(output, $".pakko-tmp-{machine}-{Environment.ProcessId}-1-0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(dead);
        File.WriteAllText(Path.Combine(dead, "chunk.bin"), "compressed");
        string sourceDir = Path.Combine(_temp.Path, "many");
        Directory.CreateDirectory(sourceDir);
        for (int i = 0; i < 100; i++)
            File.WriteAllText(Path.Combine(sourceDir, $"f{i}.txt"), $"file {i}");

        ArchiveResult result = await new ZipArchiveService(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => true }.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [sourceDir],
            DestinationFolder = output,
            ArchiveName = "many",
            Mode = ArchiveMode.SingleArchive,
        });

        result.Success.Should().BeTrue();
        Directory.GetFileSystemEntries(output).Select(Path.GetFileName).Should().Equal("many.zip");
    }

    [Fact]
    public async Task ArchiveAsync_SmallArchive_RemovesTheChunkFolderOfADeadRun()
    {
        string machine = TempOwner.CurrentTag.Split('-')[0];
        string output = Path.Combine(_temp.Path, "out");
        string dead = Path.Combine(output, $".pakko-tmp-{machine}-{Environment.ProcessId}-1-0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(dead);
        File.WriteAllText(Path.Combine(dead, "chunk.bin"), "compressed");
        string source = _temp.CreateFile("small.txt", "small");

        ArchiveResult result = await new ZipArchiveService(new GroupPolicyOptions()).ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [source],
            DestinationFolder = output,
            ArchiveName = "small",
            Mode = ArchiveMode.SingleArchive,
        });

        result.Success.Should().BeTrue();
        Directory.GetFileSystemEntries(output).Select(Path.GetFileName).Should().Equal("small.zip");
    }

    [Fact]
    public async Task CommitAsync_DestinationHeldBriefly_Commits()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = _temp.CreateFile("a.zip", "old archive");
        var held = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(300).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);

        await ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: true, test: null, password: null, CancellationToken.None);

        File.ReadAllText(dest).Should().Be("new archive");
        File.Exists(temp).Should().BeFalse();
    }

    [Fact]
    public async Task CommitAsync_TempHeldBriefly_Commits()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = Path.Combine(_temp.Path, "a.zip");
        var held = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(300).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);

        await ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: false, test: null, password: null, CancellationToken.None);

        File.ReadAllText(dest).Should().Be("new archive");
    }

    [Fact]
    public async Task CommitAsync_DestinationHeldThroughout_ThrowsAfterRetrying()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = _temp.CreateFile("a.zip", "old archive");
        using var held = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None);

        Func<Task> act = () => ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: true, test: null, password: null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>().Where(e => e is IOException || e is UnauthorizedAccessException);
        File.Exists(temp).Should().BeTrue("the caller removes the temporary file");
    }

    // T-F472: no clock. The cancellation is seen only by the wait between attempts, so a cancelled
    // token turns any retry into OperationCanceledException: the file's own error proves none happened.
    [Fact]
    public async Task CommitAsync_MissingTemp_ThrowsAtOnce()
    {
        string dest = Path.Combine(_temp.Path, "a.zip");

        Func<Task> act = () => ArchiveTempFile.CommitAsync(Path.Combine(_temp.Path, "none.tmp"), dest, replaceExisting: false, test: null, password: null, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<FileNotFoundException>("only a held file is worth waiting for");
    }

    [Fact]
    public async Task CommitAsync_CancelledWhileHeld_ThrowsInsteadOfWaiting()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = _temp.CreateFile("a.zip", "old archive");
        using var held = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None);
        Func<Task> act = () => ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: true, test: null, password: null, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // T-F321: two runs creating the same archive name at once both found the name free, and the
    // later commit silently replaced the earlier run's archive while both reported it as created.
    // Only an archive that existed when the run started (the Overwrite choice) may be replaced.
    [Fact]
    public async Task CommitAsync_ArchiveAppearedDuringTheRun_KeepsItAndCommitsUnderAFreeName()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = _temp.CreateFile("a.zip", "another run's archive");

        string committed = await ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: false, test: null, password: null, CancellationToken.None);

        committed.Should().Be(Path.Combine(_temp.Path, "a (1).zip"));
        File.ReadAllText(dest).Should().Be("another run's archive");
        File.ReadAllText(committed).Should().Be("new archive");
        File.Exists(temp).Should().BeFalse();
    }

    [Fact]
    public async Task CommitAsync_NameStillFree_CommitsAtThatName()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = Path.Combine(_temp.Path, "a.zip");

        string committed = await ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: false, test: null, password: null, CancellationToken.None);

        committed.Should().Be(dest);
        File.ReadAllText(dest).Should().Be("new archive");
    }

    [Fact]
    public async Task CommitAsync_ReplacingTheArchiveThatExistedAtTheStart_ReplacesIt()
    {
        string temp = _temp.CreateFile("t.tmp", "new archive");
        string dest = _temp.CreateFile("a.zip", "old archive");

        string committed = await ArchiveTempFile.CommitAsync(temp, dest, replaceExisting: true, test: null, password: null, CancellationToken.None);

        committed.Should().Be(dest);
        File.ReadAllText(dest).Should().Be("new archive");
        File.Exists(Path.Combine(_temp.Path, "a (1).zip")).Should().BeFalse();
    }
}
