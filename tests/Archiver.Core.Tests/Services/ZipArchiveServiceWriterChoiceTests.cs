using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F352: which writer a <c>SingleArchive</c> run takes, and that a few large files behave on the
/// parallel writer as they did on the sequential one. Large files here hold random bytes, which both
/// writers store (T-F299, T-F592); the entry's external attributes tell which writer ran: the
/// parallel writer marks a file FILE_ATTRIBUTE_ARCHIVE, <c>ZipArchive</c> writes none.
/// </summary>
public sealed class ZipArchiveServiceWriterChoiceTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private const int LargeFileBytes = 9 * 1024 * 1024;
    private const int ArchiveAttribute = 0x20;

    private static readonly ParallelSingleArchiveWriter.CompressionSettings Optimal = new(CompressionLevel.Optimal);

    // The disk answer is pinned: these tests are about the rule, not about the machine's disk.
    private readonly ZipArchiveService _sut = new(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => true };
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(1, 300, 300, false)]   // one file: nothing to run beside it
    [InlineData(2, 301, 300, false)]   // a large file and a small one
    [InlineData(2, 116, 100, false)]   // 16 MiB beside 100: under a quarter of the largest
    [InlineData(2, 14, 7, false)]      // 7 MiB beside the largest: under the floor
    [InlineData(2, 16, 8, true)]       // 8 MiB beside the largest
    [InlineData(3, 300, 100, true)]
    [InlineData(2, 125, 100, true)]    // exactly a quarter
    [InlineData(64, 640, 10, true)]
    public void UsesParallelWriter_FewFiles_DependsOnTheBytesBesideTheLargest(
        int fileCount, long totalMiB, long largestMiB, bool expected)
    {
        ZipArchiveService.UsesParallelWriter(Optimal, fileCount, totalMiB * MiB, largestMiB * MiB, freeBytes: long.MaxValue, () => true)
            .Should().Be(expected);
    }

    [Fact]
    public void UsesParallelWriter_NotEnoughRoomForTheChunkFiles_StaysSequential()
    {
        ZipArchiveService.UsesParallelWriter(Optimal, 3, 300 * MiB, 100 * MiB, freeBytes: 600 * MiB, () => true).Should().BeTrue();
        ZipArchiveService.UsesParallelWriter(Optimal, 3, 300 * MiB, 100 * MiB, freeBytes: 600 * MiB - 1, () => true).Should().BeFalse();
    }

    [Fact]
    public void UsesParallelWriter_DiskWithASeekPenaltyOrUnknown_StaysSequential()
    {
        ZipArchiveService.UsesParallelWriter(Optimal, 3, 300 * MiB, 100 * MiB, long.MaxValue, () => false).Should().BeFalse();
    }

    [Fact]
    public void UsesParallelWriter_NoCompression_StaysSequential()
    {
        // Nothing to compute in parallel; the chunk files would only add a second copy.
        ZipArchiveService.UsesParallelWriter(new(CompressionLevel.NoCompression), 3, 300 * MiB, 100 * MiB, long.MaxValue, () => true)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(65, CompressionLevel.Optimal, null)]
    [InlineData(65, CompressionLevel.NoCompression, null)]
    [InlineData(1, CompressionLevel.Fastest, null)]
    [InlineData(1, CompressionLevel.Optimal, "secret")]
    public void UsesParallelWriter_ManyFilesPasswordOrFastest_AlwaysParallel(int fileCount, CompressionLevel level, string? password)
    {
        // What shipped before T-F352 does not depend on the disk, and does not ask about it.
        ZipArchiveService.UsesParallelWriter(new(level, password), fileCount, 1024, 1024, freeBytes: 0,
            () => throw new InvalidOperationException("the disk must not be asked")).Should().BeTrue();
    }

    [Theory]
    [InlineData("out")]    // the destination
    [InlineData("large")]  // the sources
    public async Task ArchiveAsync_TwoLargeFilesOnADiskWithASeekPenalty_StaysOnTheSequentialWriter(string slowFolder)
    {
        string[] sources = [CreateRandomFile("a.bin", 1), CreateRandomFile("b.bin", 2)];
        string slowRoot = Path.Combine(_temp.Path, slowFolder);
        var sut = new ZipArchiveService(new GroupPolicyOptions())
        {
            HasNoSeekPenalty = path => !path.StartsWith(slowRoot, StringComparison.OrdinalIgnoreCase),
        };

        ArchiveResult result = await sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = Path.Combine(_temp.Path, "out"), ArchiveName = "slow",
        });

        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        zip.Entries.Should().HaveCount(2).And.OnlyContain(e => e.ExternalAttributes == 0, "ZipArchive wrote them");
        zip.Entries.Should().OnlyContain(e => e.CompressedLength == e.Length, "the probe stores random bytes there too (T-F592)");
    }

    [Fact]
    public async Task ArchiveAsync_TwoLargeFiles_TakesTheParallelWriterAndRoundTrips()
    {
        string[] sources = [CreateRandomFile("a.bin", 1), CreateRandomFile("b.bin", 2)];

        ArchiveResult result = await ArchiveAsync(sources, "two");

        result.Errors.Should().BeEmpty();
        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        zip.Entries.Select(e => e.FullName).Should().Equal("a.bin", "b.bin");
        zip.Entries.Should().OnlyContain(e => e.ExternalAttributes == ArchiveAttribute, "the parallel writer wrote them");
        zip.Entries.Should().OnlyContain(e => e.CompressedLength == e.Length, "the parallel writer stores random bytes");
        foreach (string source in sources)
            ReadEntry(zip, Path.GetFileName(source)).Should().Equal(File.ReadAllBytes(source));
        Directory.GetFileSystemEntries(_temp.Path, ".pakko-*").Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveAsync_OneLargeFileAndASmallOne_StaysOnTheSequentialWriter()
    {
        string[] sources = [CreateRandomFile("a.bin", 1), _temp.CreateFile("note.txt")];

        ArchiveResult result = await ArchiveAsync(sources, "one");

        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        ZipArchiveEntry large = zip.GetEntry("a.bin")!;
        large.ExternalAttributes.Should().Be(0, "ZipArchive wrote it");
        large.CompressedLength.Should().Be(large.Length, "the probe stores random bytes there too (T-F592)");
    }

    [Fact]
    public async Task ArchiveAsync_FolderWithOneLargeFileAndASmallOne_StaysOnTheSequentialWriter()
    {
        string folder = Path.GetDirectoryName(CreateRandomFile("a.bin", 1))!;
        CreateFileIn("large", "note.txt", [1]);

        ArchiveResult result = await ArchiveAsync([folder], "folder");

        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        ZipArchiveEntry large = zip.GetEntry("large/a.bin")!;
        large.ExternalAttributes.Should().Be(0, "ZipArchive wrote it");
        large.CompressedLength.Should().Be(large.Length);
    }

    [Fact]
    public async Task ArchiveAsync_LargeFilesWithTheSameName_AreNamedAsTheSequentialWriterNamesThem()
    {
        string[] small = [CreateFileIn("x", "report.dat", [1]), CreateFileIn("y", "report.dat", [2])];
        string[] large = [CreateRandomFile("report.dat", 1, "p"), CreateRandomFile("report.dat", 2, "q")];

        ArchiveResult sequential = await ArchiveAsync(small, "small");
        ArchiveResult parallel = await ArchiveAsync(large, "large");

        EntryNames(parallel).Should().Equal(EntryNames(sequential));
        EntryNames(parallel).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ArchiveAsync_LockedFileAmongLargeFiles_ReportsItAsTheSequentialWriterDoes()
    {
        string[] small = [CreateFileIn("s", "a.bin", [1]), CreateFileIn("s", "b.bin", [2]), CreateFileIn("s", "c.bin", [3])];
        string[] large = [CreateRandomFile("a.bin", 1), CreateRandomFile("b.bin", 2), CreateRandomFile("c.bin", 3)];

        ArchiveResult sequential = await ArchiveWithLockedAsync(small, small[1], "small");
        ArchiveResult parallel = await ArchiveWithLockedAsync(large, large[1], "large");

        ArchiveError error = parallel.Errors.Should().ContainSingle().Subject;
        error.SourcePath.Should().Be(large[1]);
        error.Text!.Code.Should().Be(sequential.Errors.Single().Text!.Code);
        EntryNames(parallel).Should().Equal("a.bin", "c.bin");
    }

    [Fact]
    public async Task ArchiveAsync_LinkAmongLargeFiles_IsSkippedAsTheSequentialWriterSkipsIt()
    {
        string[] large = [CreateRandomFile("a.bin", 1), CreateRandomFile("b.bin", 2)];
        string smallTarget = _temp.CreateFile("t.txt");
        string link = Path.Combine(_temp.Path, "link.bin");
        try
        {
            File.CreateSymbolicLink(link, large[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // symbolic links are not available on this machine
        }

        ArchiveResult sequential = await ArchiveAsync([smallTarget, link], "small");
        ArchiveResult parallel = await ArchiveAsync([.. large, link], "large");

        SkippedFile skipped = parallel.SkippedFiles.Should().ContainSingle().Subject;
        skipped.Path.Should().Be(link);
        skipped.Reason.Should().Be(sequential.SkippedFiles.Single().Reason);
        EntryNames(parallel).Should().Equal("a.bin", "b.bin");
    }

    [Fact]
    public async Task ArchiveAsync_LargeFilesCancelledMidway_LeavesNoArchiveAndNoChunkFolder()
    {
        string[] sources = [CreateRandomFile("a.bin", 1), CreateRandomFile("b.bin", 2), CreateRandomFile("c.bin", 3)];
        string destination = Path.Combine(_temp.Path, "out");
        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress(report => { if (report.Percent > 0) cts.Cancel(); });

        Func<Task> act = () => _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = destination, ArchiveName = "cancelled",
        }, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.EnumerateFileSystemEntries(destination).Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveAsync_LargeFiles_ProgressNeverGoesBackAndEndsAtOneHundred()
    {
        // T-F592: random bytes are stored without Deflate now, and on a fast runner (ARM64 canary,
        // 2026-12-12) both files were done before a report between 0 and 100 came.
        string[] sources =
        [
            CreateFileIn("large", "a.txt", DeflatableBytes.Create(LargeFileBytes, 1)),
            CreateFileIn("large", "b.txt", DeflatableBytes.Create(LargeFileBytes, 2)),
        ];
        var percents = new List<int>();
        var progress = new SynchronousProgress(report => { lock (percents) percents.Add(report.Percent); });

        await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = Path.Combine(_temp.Path, "out"), ArchiveName = "progress",
        }, progress);

        percents.Should().BeInAscendingOrder();
        percents[^1].Should().Be(100);
        percents.Should().Contain(p => p > 0 && p < 100, "the bar moves while the files are compressed");
    }

    // T-F359: one question per folder the sources sit in, not one per path - an Explorer selection
    // can be thousands of files, and each question opens the volume.
    [Fact]
    public void AnyDiskHasSeekPenalty_ManySourcesInOneFolder_AsksOncePerFolder()
    {
        var asked = new List<string>();
        string[] sources = [.. Enumerable.Range(0, 500).Select(i => $@"C:\data\f{i}.bin"), @"D:\other\g.bin"];

        bool any = ZipArchiveService.AnyDiskHasSeekPenalty(path => { asked.Add(path); return false; }, @"E:\out", sources);

        any.Should().BeFalse();
        asked.Should().BeEquivalentTo(@"E:\out", @"C:\data", @"D:\other");
    }

    [Theory]
    [InlineData(@"E:\out")]
    [InlineData(@"D:\other")]
    public void AnyDiskHasSeekPenalty_DestinationOrAnySource_IsEnough(string slow)
    {
        ZipArchiveService.AnyDiskHasSeekPenalty(path => path == slow, @"E:\out", [@"C:\data\a.bin", @"D:\other\g.bin"])
            .Should().BeTrue();
    }

    [Fact]
    public void AnyDiskHasSeekPenalty_DriveRootAsASource_IsAskedAboutItself()
    {
        var asked = new List<string>();

        ZipArchiveService.AnyDiskHasSeekPenalty(path => { asked.Add(path); return false; }, @"E:\out", [@"C:\"]);

        asked.Should().BeEquivalentTo(@"E:\out", @"C:\");
    }

    // T-F595: a disk that does not answer may spin, so the copy overlaps only where every disk said "none".
    [Theory]
    [InlineData(@"E:\out", false)]
    [InlineData(@"D:\other", false)]
    [InlineData("", true)]
    public void EveryDiskHasNoSeekPenalty_OneDiskThatDoesNotSayNone_IsEnoughToSayNo(string silent, bool expected)
    {
        ZipArchiveService.EveryDiskHasNoSeekPenalty(path => path != silent, @"E:\out", [@"C:\data\a.bin", @"D:\other\g.bin"])
            .Should().Be(expected);
    }

    [Fact]
    public void EveryDiskHasNoSeekPenalty_ManySourcesInOneFolder_AsksOncePerFolder()
    {
        var asked = new List<string>();
        string[] sources = [.. Enumerable.Range(0, 500).Select(i => $@"C:\data\f{i}.bin")];

        ZipArchiveService.EveryDiskHasNoSeekPenalty(path => { asked.Add(path); return true; }, @"E:\out", sources).Should().BeTrue();

        asked.Should().BeEquivalentTo(@"E:\out", @"C:\data");
    }

    // T-F595: the copy into the archive overlaps on an SSD and not elsewhere; the archive is the same.
    [Fact]
    public async Task ArchiveAsync_StoredFilesCopiedWithAndWithoutOverlap_TheArchiveIsTheSame()
    {
        for (int i = 0; i < 70; i++)
            CreateFileIn("stored", $"s{i:D2}.txt", [(byte)i]);
        for (int i = 0; i < 3; i++)
        {
            byte[] noise = new byte[2 * ZipEntryWriterBlockSize + 4321 * i];
            new Random(i).NextBytes(noise);
            CreateFileIn("stored", $"noise{i}.bin", noise);
        }
        string folder = Path.Combine(_temp.Path, "stored");
        var overlapped = new ZipArchiveService(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => true };
        var serial = new ZipArchiveService(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => false };
        ArchiveOptions Options(string outFolder) => new()
        {
            SourcePaths = [folder], DestinationFolder = Path.Combine(_temp.Path, outFolder), ArchiveName = "stored",
            CompressionLevel = CompressionLevel.Fastest,
        };

        ArchiveResult a = await overlapped.ArchiveAsync(Options("overlap"));
        ArchiveResult b = await serial.ArchiveAsync(Options("serial"));

        File.ReadAllBytes(a.CreatedFiles.Single()).Should().Equal(File.ReadAllBytes(b.CreatedFiles.Single()));
        using ZipArchive zip = ZipFile.OpenRead(a.CreatedFiles.Single());
        zip.Entries.Where(e => e.Name.StartsWith("noise", StringComparison.Ordinal))
            .Should().HaveCount(3).And.OnlyContain(e => e.CompressedLength == e.Length);
        foreach (ZipArchiveEntry entry in zip.Entries)
            entry.Open().CopyTo(Stream.Null); // .NET checks each CRC
    }

    private const int ZipEntryWriterBlockSize = Archiver.Core.Services.Zip.ZipEntryWriter.CopyBlockSize;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveAsync_ManyFilesOnADiskWithASeekPenalty_LargeFilesTakeTurnsAndTheArchiveIsTheSame(bool singleArchive)
    {
        string folder = Path.Combine(_temp.Path, "many");
        for (int i = 0; i < 70; i++)
            CreateFileIn("many", $"s{i:D2}.txt", [(byte)i]);
        foreach (int i in Enumerable.Range(0, 4))
            CreateCompressibleFile("many", $"large{i}.log", i);
        // The first large file to report holds its worker inside the report; any other large file
        // that reports meanwhile was being compressed beside it.
        string? held = null;
        using var anotherLargeFileReported = new ManualResetEventSlim();
        bool overlapped = false;
        var progress = new SynchronousProgress(report =>
        {
            if (report.CurrentFile is not { } file || !file.Contains("large", StringComparison.Ordinal))
                return;
            if (Interlocked.CompareExchange(ref held, file, null) is null)
                overlapped = anotherLargeFileReported.Wait(TimeSpan.FromSeconds(1));
            else if (held != file)
                anotherLargeFileReported.Set();
        });
        var slow = new ZipArchiveService(new GroupPolicyOptions()) { HasSeekPenalty = _ => true };
        var fast = new ZipArchiveService(new GroupPolicyOptions()) { HasSeekPenalty = _ => false };
        ArchiveOptions Options(string outFolder) => new()
        {
            SourcePaths = [folder], DestinationFolder = Path.Combine(_temp.Path, outFolder), ArchiveName = "many",
            Mode = singleArchive ? ArchiveMode.SingleArchive : ArchiveMode.SeparateArchives,
            // SeparateArchives takes the parallel writer only where ZipArchive cannot write the archive.
            ResolvePasswordAsync = singleArchive ? null : _ => Task.FromResult(new PasswordDecision { Password = "secret" }),
        };

        ArchiveResult onSlow = await slow.ArchiveAsync(Options("slow"), progress);
        ArchiveResult onFast = await fast.ArchiveAsync(Options("fast"));

        held.Should().NotBeNull("a large file reports progress");
        overlapped.Should().BeFalse();
        // An encrypted archive has a random salt per entry, so only the plain one can be compared.
        if (singleArchive)
            File.ReadAllBytes(onSlow.CreatedFiles.Single()).Should().Equal(File.ReadAllBytes(onFast.CreatedFiles.Single()));
        else
            new FileInfo(onSlow.CreatedFiles.Single()).Length.Should().Be(new FileInfo(onFast.CreatedFiles.Single()).Length);
    }

    private string CreateCompressibleFile(string folder, string name, int seed)
    {
        // Text-like: Deflate has real work to do, so the files stay open long enough to overlap.
        var random = new Random(seed);
        byte[] content = new byte[LargeFileBytes];
        for (int i = 0; i < content.Length; i++)
            content[i] = (byte)('a' + random.Next(0, 16));
        return CreateFileIn(folder, name, content);
    }

    // T-F503: one archive per item at Optimal and SmallestSize goes through the hand-rolled writer and
    // the run's shared deflaters, as Fastest does (T-F497); ZipArchive built a DeflateStream per
    // archive (T-F318's page-fault storm). Seen through what only that writer does: it stores an entry
    // Deflate grew, where ZipArchive keeps the grown stream.
    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public async Task ArchiveAsync_SeparateArchives_DeflatingLevels_TakeTheHandRolledWriter(CompressionLevel level)
    {
        string[] sources = [.. Enumerable.Range(0, 6).Select(i =>
        {
            byte[] content = new byte[64 * 1024];
            new Random(i).NextBytes(content);
            return CreateFileIn("small", $"r{i}.bin", content);
        })];

        ArchiveResult result = await _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ArchiveMode.SeparateArchives, CompressionLevel = level,
        });

        result.Errors.Should().BeEmpty();
        result.CreatedFiles.Should().HaveCount(6);
        foreach (string created in result.CreatedFiles)
        {
            using ZipArchive zip = ZipFile.OpenRead(created);
            ZipArchiveEntry entry = zip.Entries.Single();
            entry.CompressedLength.Should().Be(entry.Length, "the hand-rolled writer stores what Deflate did not shrink");
            ReadEntry(zip, entry.FullName).Should().Equal(File.ReadAllBytes(sources.Single(s => Path.GetFileName(s) == entry.FullName)));
        }
    }

    // T-F500: each archive of one archive per item gets the run's deflaters and large-file gate, a
    // folder its share of workers and a file one.
    [Theory]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 0)]
    [InlineData(4, true, 4)]
    [InlineData(4, false, 1)]
    public void SeparateArchiveSettings_SplitsWorkersAndKeepsTheRunsSharedState(int workersPerFolder, bool isFolder, int expectedThreads)
    {
        using var pool = new DeflateEncoderPool(CompressionLevel.Fastest);
        using var gate = new SemaphoreSlim(1, 1);
        ParallelSingleArchiveWriter.CompressionSettings run = new(CompressionLevel.Fastest) { Deflaters = pool, LargeFileGate = gate };

        ParallelSingleArchiveWriter.CompressionSettings settings = ZipArchiveService.SeparateArchiveSettings(run, workersPerFolder, isFolder);

        settings.MaxThreads.Should().Be(expectedThreads);
        settings.Deflaters.Should().BeSameAs(pool);
        settings.LargeFileGate.Should().BeSameAs(gate);
    }

    // T-F500: a source that cannot be read, on the chunk path (over 1 MiB, then stored from the
    // source since Deflate grew it) and in memory, costs only its own archive.
    [Theory]
    [InlineData(CompressionLevel.Fastest, null)]
    [InlineData(CompressionLevel.Optimal, "pw-500")]
    public async Task ArchiveAsync_SeparateArchives_UnreadableSources_CostOnlyTheirOwnArchives(CompressionLevel level, string? password)
    {
        string bigLocked = CreateRandomFile("big-locked.bin", 1);
        string bigOk = CreateRandomFile("big-ok.bin", 2);
        string smallLocked = CreateFileIn("small", "small-locked.txt", [1, 2, 3]);
        string smallOk = CreateFileIn("small", "small-ok.txt", [4, 5, 6]);
        string output = Path.Combine(_temp.Path, "out");

        ArchiveResult result;
        using (new FileStream(bigLocked, FileMode.Open, FileAccess.Read, FileShare.None))
        using (new FileStream(smallLocked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await _sut.ArchiveAsync(new ArchiveOptions
            {
                SourcePaths = [bigLocked, bigOk, smallLocked, smallOk], DestinationFolder = output,
                Mode = ArchiveMode.SeparateArchives, CompressionLevel = level,
                ResolvePasswordAsync = password is null ? null : _ => Task.FromResult(new PasswordDecision { Password = password }),
            });
        }

        result.Errors.Select(e => e.SourcePath).Should().BeEquivalentTo([bigLocked, smallLocked]);
        result.CreatedFiles.Select(Path.GetFileName).Should().BeEquivalentTo(["big-ok.zip", "small-ok.zip"]);
        Directory.GetFileSystemEntries(output, ".pakko-*").Should().BeEmpty();
        Directory.GetDirectories(_temp.Path, ".pakko-*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // T-F500: a cancel in the middle of one archive per item throws, leaves no temp file or chunk
    // folder, and every archive it left is a whole one.
    [Fact]
    public async Task ArchiveAsync_SeparateArchives_CancelledMidway_LeavesOnlyWholeArchives()
    {
        string[] sources = [.. Enumerable.Range(0, 6).Select(i => CreateRandomFile($"f{i}.bin", 10 + i))];
        string output = Path.Combine(_temp.Path, "out");
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnFirstReport(cts);

        Func<Task> run = () => _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = output,
            Mode = ArchiveMode.SeparateArchives, CompressionLevel = CompressionLevel.Fastest,
        }, progress, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFileSystemEntries(output, ".pakko-*").Should().BeEmpty();
        Directory.GetDirectories(_temp.Path, ".pakko-*", SearchOption.AllDirectories).Should().BeEmpty();
        string[] left = Directory.GetFiles(output, "*.zip");
        left.Length.Should().BeLessThan(sources.Length);
        foreach (string zip in left)
        {
            using ZipArchive archive = ZipFile.OpenRead(zip);
            ZipArchiveEntry entry = archive.Entries.Single();
            ReadEntry(archive, entry.FullName).Should().Equal(File.ReadAllBytes(sources.Single(s => Path.GetFileName(s) == entry.FullName)));
        }
    }

    private sealed class CancelOnFirstReport(CancellationTokenSource cts) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value)
        {
            if (value.Percent > 0)
                cts.Cancel();
        }
    }

    private Task<ArchiveResult> ArchiveAsync(string[] sources, string name) =>
        _sut.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = Path.Combine(_temp.Path, "out"), ArchiveName = name,
        });

    private async Task<ArchiveResult> ArchiveWithLockedAsync(string[] sources, string locked, string name)
    {
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            return await ArchiveAsync(sources, name);
        }
    }

    private static List<string> EntryNames(ArchiveResult result)
    {
        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        using Stream stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private string CreateRandomFile(string name, int seed, string folder = "large")
    {
        byte[] content = new byte[LargeFileBytes];
        new Random(seed).NextBytes(content);
        return CreateFileIn(folder, name, content);
    }

    private string CreateFileIn(string folder, string name, byte[] content)
    {
        string directory = Path.Combine(_temp.Path, folder);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // T-F497: one archive per item through the hand-rolled writer (Fastest, a password) used to
    // divide the budget by the window - one archive at a time on any machine up to 16 cores.
    [Theory]
    [InlineData(12, 2000, 0, 12, 12)]   // thousands of files: twelve archives at once
    [InlineData(12, 2, 2, 2, 6)]        // two folders share the budget
    [InlineData(12, 1, 1, 1, 12)]       // one folder: as before
    [InlineData(12, 101, 1, 12, 12)]    // a folder beside 100 files keeps all twelve
    [InlineData(1, 50, 3, 1, 1)]        // -mmt1
    [InlineData(32, 3, 3, 3, 10)]
    [InlineData(12, 0, 0, 1, 12)]
    public void HandRolledSeparateParallelism_SplitsTheBudgetBetweenArchivesAndFolders(
        int budget, int archives, int folders, int expectedArchives, int expectedWorkersPerFolder)
    {
        ZipArchiveService.HandRolledSeparateParallelism(budget, archives, folders, budgetIsALimit: false)
            .Should().Be((expectedArchives, expectedWorkersPerFolder));
    }

    // T-F497 review: with -mmt the budget is a limit the user set, so the archives written at once
    // and the folders' extra workers together stay within it (with the core count the folders may
    // take up to the budget again: at most twice the cores, measured faster).
    [Theory]
    [InlineData(4, 50, 1, 4, 1)]      // a folder beside many files: no worker to spare
    [InlineData(4, 1, 1, 1, 4)]       // the folder alone takes the limit
    [InlineData(12, 2, 2, 2, 6)]
    [InlineData(12, 5, 2, 5, 4)]      // 5 + 2 x 3 extra = 11
    [InlineData(1, 50, 3, 1, 1)]
    [InlineData(12, 0, 0, 1, 12)]
    public void HandRolledSeparateParallelism_UnderMmt_NeverRunsMoreWorkersThanTheLimit(
        int budget, int archives, int folders, int expectedArchives, int expectedWorkersPerFolder)
    {
        (int a, int w) = ZipArchiveService.HandRolledSeparateParallelism(budget, archives, folders, budgetIsALimit: true);
        (a, w).Should().Be((expectedArchives, expectedWorkersPerFolder));
        int foldersAtOnce = Math.Min(folders, a);
        (a + foldersAtOnce * (w - 1)).Should().BeLessThanOrEqualTo(budget);
    }
}
