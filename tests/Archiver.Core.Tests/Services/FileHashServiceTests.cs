using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F128. The folder DataSum/NamesSum expected values below are real, cross-checked against the
// vendored 7za.exe (`h -scrcCRC32`/`h -scrcSHA256`, T-F114's tool — 7-Zip's own "h" command runs
// the same NanaZip/HashCalc.cpp algorithm this feature reproduces) run against an identical fixture
// (a.txt="hello world", b.txt="second file content here", built with File.WriteAllText's UTF-8-no-BOM
// encoding, byte-identical to the plain-ASCII content hashed via 7za). This is the actual
// external-tool parity proof for the feature, not just internal consistency.
public sealed class FileHashServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task ComputeStreamDigestAsync_Crc32_MatchesRealValue()
    {
        using var stream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes("hello world"));

        string hash = await FileHashService.ComputeStreamDigestAsync(stream, HashAlgorithmKind.Crc32, CancellationToken.None);

        hash.Should().Be("0D4A1185");
    }

    [Fact]
    public async Task ComputeStreamDigestAsync_Sha256_MatchesRealValue()
    {
        using var stream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes("hello world"));

        string hash = await FileHashService.ComputeStreamDigestAsync(stream, HashAlgorithmKind.Sha256, CancellationToken.None);

        hash.Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Fact]
    public async Task ComputeAsync_SingleFile_Crc32_MatchesRealValue()
    {
        string file = _temp.CreateFile("a.txt", "hello world");

        HashResult result = await FileHashService.ComputeAsync([file], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder.Should().BeNull();
        result.Entries.Should().ContainSingle();
        result.Entries[0].Error.Should().BeNull();
        result.Entries[0].Hash.Should().Be("0D4A1185");
    }

    [Fact]
    public async Task ComputeAsync_SingleFile_Sha256_MatchesRealValue()
    {
        string file = _temp.CreateFile("a.txt", "hello world");

        HashResult result = await FileHashService.ComputeAsync([file], HashAlgorithmKind.Sha256, null, CancellationToken.None);

        result.Entries[0].Hash.Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Fact]
    public async Task ComputeAsync_MultipleFiles_HashesEachIndependently_NoFolderSummary()
    {
        string fileA = _temp.CreateFile("a.txt", "hello world");
        string fileB = _temp.CreateFile("b.txt", "second file content here");

        HashResult result = await FileHashService.ComputeAsync([fileA, fileB], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder.Should().BeNull();
        result.Entries.Should().HaveCount(2);
        result.Entries.Should().Contain(e => e.SourcePath == fileA && e.Hash == "0D4A1185");
        result.Entries.Should().Contain(e => e.SourcePath == fileB && e.Hash == "8D7BD707");
    }

    [Fact]
    public async Task ComputeAsync_FlatFolder_Crc32_DataSumAndNamesSumMatchSevenZip()
    {
        string folder = FixedNameFolder("flat");
        _temp.CreateFile(Path.Combine("flat", "a.txt"), "hello world");
        _temp.CreateFile(Path.Combine("flat", "b.txt"), "second file content here");

        HashResult result = await FileHashService.ComputeAsync([folder], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder.Should().NotBeNull();
        result.Folder!.FileCount.Should().Be(2);
        result.Folder.DataSum.Should().Be("9AC5E88C-00000000");
        result.Folder.NamesSum.Should().Be("3D93BD2A-00000001");
        result.Folder.TotalBytes.Should().Be("hello world".Length + "second file content here".Length);
        result.Entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task ComputeAsync_FlatFolder_ProgressReportsAggregateAcrossAllFiles()
    {
        // T-F128 follow-up: proves the folder-hash progress bug is fixed. Before the fix, each
        // file's own ProgressStream reported TotalBytes = that file's own size (varying per
        // report, resetting for each new file); AggregateProgressTracker reports the whole
        // folder's combined size on every single report, regardless of which file is currently
        // being read — a broken version would fail the OnlyContain assertion below.
        _temp.CreateFile("a.txt", new string('a', 50_000));
        _temp.CreateFile("b.txt", new string('b', 100_000));
        _temp.CreateFile("c.txt", new string('c', 150_000));
        const long expectedTotal = 50_000 + 100_000 + 150_000;

        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(r => { lock (reports) reports.Add(r); });

        HashResult result = await FileHashService.ComputeAsync([_temp.Path], HashAlgorithmKind.Crc32, progress, CancellationToken.None);

        result.Folder!.TotalBytes.Should().Be(expectedTotal);
        reports.Should().NotBeEmpty();
        reports.Should().OnlyContain(r => r.TotalBytes == expectedTotal);
        reports.Max(r => r.BytesTransferred).Should().Be(expectedTotal);
    }

    [Fact]
    public async Task ComputeAsync_FlatFolder_Sha256_DataSumAndNamesSumMatchSevenZip()
    {
        string folder = FixedNameFolder("flat");
        _temp.CreateFile(Path.Combine("flat", "a.txt"), "hello world");
        _temp.CreateFile(Path.Combine("flat", "b.txt"), "second file content here");

        HashResult result = await FileHashService.ComputeAsync([folder], HashAlgorithmKind.Sha256, null, CancellationToken.None);

        result.Folder!.DataSum.Should().Be("0a35b54db7b00ca46cb11a48e4f9501b70314d256b2e5eb38c44095b6d80709e-00000001");
        result.Folder.NamesSum.Should().Be("ced1ff46b29634dce01fdfe2c50afd1dd59c04278dc477e4e1ac59e8c8e56c22-00000001");
    }

    [Fact]
    public async Task ComputeAsync_NestedFolder_DataSumAndNamesSumMatchSevenZip()
    {
        string folder = FixedNameFolder("nested");
        _temp.CreateFile(Path.Combine("nested", "a.txt"), "hello world");
        _temp.CreateFile(Path.Combine("nested", "b.txt"), "second file content here");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        _temp.CreateFile(Path.Combine("nested", "sub", "c.txt"), "nested file");

        HashResult result = await FileHashService.ComputeAsync([folder], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder!.FileCount.Should().Be(3);
        result.Folder.DataSum.Should().Be("33F43426-00000001");
        // T-F225: includes the "nested" and "nested/sub" directory items, as 7-Zip does.
        result.Folder.NamesSum.Should().Be("04C42D7B-00000003");
    }

    // T-F225: NamesSum hashes the folder's own name, so a parity value needs a fixed name, not
    // the random temp-directory name.
    private string FixedNameFolder(string name) =>
        Directory.CreateDirectory(Path.Combine(_temp.Path, name)).FullName;

    [Fact]
    public async Task ComputeAsync_ManyFilesInFolder_ParallelHashingIsDeterministicAndRaceFree()
    {
        // Enough files to force real concurrency (MaxDegreeOfParallelism = Environment.ProcessorCount)
        // through Parallel.ForEachAsync — this is the actual proof the shared HashDigestAccumulator/
        // entries-list locking is correct: a race would show up as a result that differs between runs
        // or fails to match the known-correct combine value, not as a crash.
        const int fileCount = 50;
        for (int i = 0; i < fileCount; i++)
            _temp.CreateFile($"file{i:D3}.txt", $"content number {i}");

        HashResult first = await FileHashService.ComputeAsync([_temp.Path], HashAlgorithmKind.Sha256, null, CancellationToken.None);
        HashResult second = await FileHashService.ComputeAsync([_temp.Path], HashAlgorithmKind.Sha256, null, CancellationToken.None);

        first.Folder!.FileCount.Should().Be(fileCount);
        first.Entries.Should().HaveCount(fileCount);
        first.Entries.Should().OnlyContain(e => e.Error == null && e.Hash != null);
        second.Folder!.DataSum.Should().Be(first.Folder.DataSum);
        second.Folder.NamesSum.Should().Be(first.Folder.NamesSum);
    }

    [Fact]
    public async Task ComputeAsync_MultiSelectionIncludingFolder_SkipsFolderGracefully()
    {
        string file = _temp.CreateFile("a.txt", "hello world");
        string folder = Path.Combine(_temp.Path, "sub");
        Directory.CreateDirectory(folder);

        HashResult result = await FileHashService.ComputeAsync([file, folder], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder.Should().BeNull();
        result.Entries.Should().HaveCount(2);
        result.Entries.Should().Contain(e => e.SourcePath == file && e.Hash == "0D4A1185");
        result.Entries.Should().Contain(e => e.SourcePath == folder && e.Error != null);
    }

    [Fact]
    public async Task ComputeAsync_MissingFile_RecordsError()
    {
        string missing = Path.Combine(_temp.Path, "does-not-exist.txt");

        HashResult result = await FileHashService.ComputeAsync([missing], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Entries.Should().ContainSingle();
        result.Entries[0].Hash.Should().BeNull();
        result.Entries[0].Error.Should().NotBeNull();
    }

    [Fact]
    public async Task ComputeAsync_Cancelled_ThrowsOperationCanceledException()
    {
        string file = _temp.CreateFile("a.txt", "hello world");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task<HashResult>> act = () => FileHashService.ComputeAsync([file], HashAlgorithmKind.Crc32, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // --- T-F128 follow-up: parallel intra-file CRC-32 (files >= 8 MiB split into chunks, folded
    // back together via Crc32.Combine) ---

    [Fact]
    public async Task ComputeAsync_LargeFile_ParallelCrc32MatchesSequentialGroundTruth()
    {
        byte[] content = RandomBytes(seed: 1, sizeBytes: 12 * 1024 * 1024); // well above the 8 MiB threshold
        string path = System.IO.Path.Combine(_temp.Path, "large.dat");
        File.WriteAllBytes(path, content);
        uint expected = SequentialCrc32(content);

        HashResult result = await FileHashService.ComputeAsync([path], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Entries.Should().ContainSingle();
        result.Entries[0].Error.Should().BeNull();
        result.Entries[0].Hash.Should().Be(expected.ToString("X8"));
    }

    [Theory]
    [InlineData(8 * 1024 * 1024)]       // exactly at the threshold
    [InlineData(8 * 1024 * 1024 + 1)]   // just past it
    [InlineData(10 * 1024 * 1024 - 3)]  // deliberately not a multiple of the 4 MiB chunk size
    [InlineData(17 * 1024 * 1024)]      // spans more chunks than a typical core count
    public async Task ComputeAsync_VariousSizesNearThreshold_ParallelCrc32MatchesSequentialGroundTruth(int sizeBytes)
    {
        byte[] content = RandomBytes(seed: sizeBytes, sizeBytes);
        string path = System.IO.Path.Combine(_temp.Path, "sized.dat");
        File.WriteAllBytes(path, content);
        uint expected = SequentialCrc32(content);

        HashResult result = await FileHashService.ComputeAsync([path], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Entries[0].Hash.Should().Be(expected.ToString("X8"));
    }

    [Fact]
    public async Task ComputeAsync_LargeFileInFolder_ParallelCrc32ContributesCorrectlyToDataSum()
    {
        byte[] largeContent = RandomBytes(seed: 2, sizeBytes: 9 * 1024 * 1024);
        File.WriteAllBytes(System.IO.Path.Combine(_temp.Path, "large.dat"), largeContent);
        _temp.CreateFile("small.txt", "hello world");
        uint expectedLargeCrc = SequentialCrc32(largeContent);
        uint expectedSmallCrc = SequentialCrc32(System.Text.Encoding.ASCII.GetBytes("hello world"));
        // DataSum combines files via commutative addition (HashDigestAccumulator.Add), not CRC
        // combine — see the class doc comment — so compute the expected value the same way.
        var acc = new Archiver.Core.IO.HashDigestAccumulator(4);
        acc.Add(BitConverter.GetBytes(expectedLargeCrc));
        acc.Add(BitConverter.GetBytes(expectedSmallCrc));

        HashResult result = await FileHashService.ComputeAsync([_temp.Path], HashAlgorithmKind.Crc32, null, CancellationToken.None);

        result.Folder!.FileCount.Should().Be(2);
        result.Folder.DataSum.Should().Be(acc.ToDisplayString());
        result.Entries.Should().Contain(e => e.Hash == expectedLargeCrc.ToString("X8"));
    }

    // T-F634: each core's part of a 397 GB file was 33 GB, and Cancel was looked at only between parts.
    [Fact]
    public async Task ComputeAsync_LargeFileCancelledWhileRead_StopsReadingIt()
    {
        const long size = 128 * 1024 * 1024;
        string path = System.IO.Path.Combine(_temp.Path, "cancel.dat");
        using (FileStream file = File.Create(path))
            file.SetLength(size);
        using var cts = new CancellationTokenSource();
        long read = 0;
        var progress = new SynchronousProgress<ProgressReport>(r =>
        {
            Volatile.Write(ref read, r.BytesTransferred);
            cts.Cancel();
        });

        Func<Task<HashResult>> act = () => FileHashService.ComputeAsync([path], HashAlgorithmKind.Crc32, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Volatile.Read(ref read).Should().BeLessThan(size / 2);
    }

    // T-F634: each file reported its own 0 to 100 %, several at once, so the bar of a selection jumped.
    [Theory]
    [InlineData(HashAlgorithmKind.Crc32)]
    [InlineData(HashAlgorithmKind.Sha256)]
    public async Task ComputeAsync_SeveralFiles_OneClimbOverAllTheirBytes(HashAlgorithmKind algorithm)
    {
        string[] paths = [.. new[] { 300_000, 9 * 1024 * 1024, 700_000 }.Select((size, i) =>
        {
            string path = System.IO.Path.Combine(_temp.Path, $"{i}.dat");
            File.WriteAllBytes(path, new byte[size]);
            return path;
        })];
        long total = paths.Sum(p => new FileInfo(p).Length);
        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(r => { lock (reports) reports.Add(r); });

        await FileHashService.ComputeAsync(paths, algorithm, progress, CancellationToken.None);

        reports.Should().OnlyContain(r => r.TotalBytes == total);
        reports.Select(r => r.BytesTransferred).Should().BeInAscendingOrder();
        reports[^1].BytesTransferred.Should().Be(total);
    }

    // T-F634: a failed read inside the parallel part came out as an AggregateException nobody catches.
    [Fact]
    public async Task ComputeFileCrc32Parallel_FileShorterThanItsLength_ThrowsTheReadsOwnError()
    {
        string path = System.IO.Path.Combine(_temp.Path, "shrank.dat");
        File.WriteAllBytes(path, new byte[9 * 1024 * 1024]);

        Func<Task<byte[]>> act = () => FileHashService.ComputeFileCrc32ParallelAsync(
            path, 64 * 1024 * 1024, tracker: null, "shrank.dat", CancellationToken.None);

        (await act.Should().ThrowAsync<CoreTextIOException>()).Which.Text.Code.Should().Be(MessageCode.HashFileChanged);
    }

    [Fact]
    public async Task ComputeAsync_LargeFile_ProgressReportsReachFullSize()
    {
        byte[] content = RandomBytes(seed: 3, sizeBytes: 12 * 1024 * 1024);
        string path = System.IO.Path.Combine(_temp.Path, "large.dat");
        File.WriteAllBytes(path, content);

        var reports = new List<ProgressReport>();
        var progress = new SynchronousProgress<ProgressReport>(r => { lock (reports) reports.Add(r); });

        await FileHashService.ComputeAsync([path], HashAlgorithmKind.Crc32, progress, CancellationToken.None);

        reports.Should().NotBeEmpty();
        reports.Should().OnlyContain(r => r.TotalBytes == content.Length);
        reports.Max(r => r.BytesTransferred).Should().Be(content.Length);
    }

    // T-F162 pattern: System.Progress<T> posts to the thread pool, racing the assertions (a CI-style
    // flake seen 2026-09-26); reports arrive on the hashing threads here, so the list is locked.
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static byte[] RandomBytes(int seed, int sizeBytes)
    {
        byte[] bytes = new byte[sizeBytes];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static uint SequentialCrc32(byte[] data)
    {
        var acc = new Archiver.Core.IO.Crc32.Accumulator();
        acc.Update(data);
        return acc.Finish();
    }
}
