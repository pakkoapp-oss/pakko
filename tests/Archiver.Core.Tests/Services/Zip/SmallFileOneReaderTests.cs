using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F595: on a disk with a seek penalty (T-F359's OneLargeFileAtATime) a small file is read by the
// producer, one at a time and in walk order, and compressed on the workers from memory; elsewhere
// the workers read small files side by side, as before.
public sealed class SmallFileOneReaderTests : IDisposable
{
    private const int Chunk = 256 * 1024;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sfor-" + Path.GetRandomFileName());

    public SmallFileOneReaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // --- Happy path ---

    [Fact]
    public async Task SeekPenalty_SmallFilesAreReadOneAtATime()
    {
        string source = SmallFiles("one", 24);
        using var reads = new ReadCounter();

        (string archive, List<ArchiveError> errors) = await WriteAsync(source, oneLargeFileAtATime: true, reads.During);

        errors.Should().BeEmpty();
        reads.Started.Should().Be(24);
        reads.MostAtOnce.Should().Be(1);
        Entries(archive).Should().HaveCount(24);
    }

    // The counter sees reads side by side where nothing serializes them, so the test above can fail.
    [Fact]
    public async Task NoSeekPenalty_SmallFilesAreReadSideBySide()
    {
        string source = SmallFiles("many", 24);
        using var reads = new ReadCounter(waitForCompany: true);

        (_, List<ArchiveError> errors) = await WriteAsync(source, oneLargeFileAtATime: false, reads.During);

        errors.Should().BeEmpty();
        reads.MostAtOnce.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task OneReaderAndSideBySide_WriteTheSameBytes()
    {
        string source = SmallFiles("same", 16);
        Large(source, "m-large.bin");

        (string one, _) = await WriteAsync(source, oneLargeFileAtATime: true);
        (string many, _) = await WriteAsync(source, oneLargeFileAtATime: false);

        File.ReadAllBytes(one).Should().Equal(File.ReadAllBytes(many));
    }

    // --- Concurrency: small files and a large one share T-F359's gate on two workers, and every
    // entry is written. ---

    [Fact]
    public async Task SmallFilesAroundALargeOne_OnTwoWorkers_AreAllWritten()
    {
        string source = SmallFiles("around", 12);
        Large(source, "m-large.bin");
        for (int i = 0; i < 12; i++)
            File.WriteAllBytes(Path.Combine(source, $"z-{i:D2}.txt"), DeflatableBytes.Create(8 * 1024, 100 + i));

        // A run that waits on itself times out here instead of hanging the test run.
        (string archive, List<ArchiveError> errors) = await WriteAsync(source, oneLargeFileAtATime: true, maxThreads: 2).WaitAsync(TimeSpan.FromSeconds(60));
        errors.Should().BeEmpty();
        Entries(archive).Should().HaveCount(25);
    }

    // --- Error path ---

    [Fact]
    public async Task SeekPenalty_AnUnreadableSmallFile_IsItsError_AndTheRestIsWritten()
    {
        string source = SmallFiles("locked", 6);
        string locked = Path.Combine(source, "a-02.txt");

        List<ArchiveError> errors;
        string archive;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (archive, errors) = await WriteAsync(source, oneLargeFileAtATime: true, readFilesOpenForWriting: false);

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(locked);
        Entries(archive).Should().HaveCount(5).And.NotContain(e => e.EndsWith("a-02.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeekPenalty_ASmallFileThatGrewPastTheInMemorySize_IsItsError()
    {
        string source = SmallFiles("grown", 3);
        string grown = Path.Combine(source, "a-01.txt");
        using var reads = new ReadCounter(path =>
        {
            if (path == grown)
                File.WriteAllBytes(grown, DeflatableBytes.Create((int)ParallelSingleArchiveWriter.InMemoryCompressByteThreshold + 1, 9));
        });

        (string archive, List<ArchiveError> errors) = await WriteAsync(source, oneLargeFileAtATime: true, reads.During, readFilesOpenForWriting: true);

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(grown);
        Entries(archive).Should().HaveCount(2);
    }

    [Fact]
    public async Task SeekPenalty_CancelledWhileSmallFilesAreRead_IsACancellation()
    {
        string source = SmallFiles("cancel", 12);
        using var cancel = new CancellationTokenSource();
        using var reads = new ReadCounter(_ => cancel.Cancel());

        Func<Task> run = () => WriteAsync(source, oneLargeFileAtATime: true, reads.During, cancellationToken: cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class ReadCounter(Action<string>? onRead = null, bool waitForCompany = false) : IDisposable
    {
        private int _now;
        private int _most;
        private int _started;
        private int _waited;
        private readonly SemaphoreSlim _dwell = new(0, 1);

        public int MostAtOnce => Volatile.Read(ref _most);
        public int Started => Volatile.Read(ref _started);

        public void During(string path)
        {
            Interlocked.Increment(ref _started);
            int now = Interlocked.Increment(ref _now);
            int seen;
            while ((seen = Volatile.Read(ref _most)) < now && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
                // another read moved it; look again
            }
            onRead?.Invoke(path);
            _dwell.Wait(20); // a read that lasts a moment, so reads side by side meet
            // On a busy pool the next worker may start only after the pool adds a thread, half a second or more.
            // One read waits, so a writer that reads one at a time fails in 5 s, not in 24 times that.
            if (waitForCompany && Interlocked.Exchange(ref _waited, 1) == 0)
                SpinWait.SpinUntil(() => Volatile.Read(ref _most) > 1, TimeSpan.FromSeconds(5));
            Interlocked.Decrement(ref _now);
        }

        public void Dispose() => _dwell.Dispose();
    }

    private string SmallFiles(string name, int count)
    {
        string folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(folder);
        for (int i = 0; i < count; i++)
            File.WriteAllBytes(Path.Combine(folder, $"a-{i:D2}.txt"), DeflatableBytes.Create(16 * 1024 + i, i));
        return folder;
    }

    private static void Large(string folder, string name) =>
        File.WriteAllBytes(Path.Combine(folder, name), DeflatableBytes.Create(6 * Chunk + 17, 595));

    private static List<string> Entries(string archive)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using Stream data = entry.Open();
            data.CopyTo(Stream.Null);
        }
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    private async Task<(string Archive, List<ArchiveError> Errors)> WriteAsync( // NOSONAR: S107 - test helper
        string source, bool oneLargeFileAtATime, Action<string>? whileSmallFileRead = null, int maxThreads = 4,
        bool readFilesOpenForWriting = true, CancellationToken cancellationToken = default)
    {
        string archive = Path.Combine(_dir, Path.GetRandomFileName() + ".zip");
        var errors = new List<ArchiveError>();
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(CompressionLevel.Optimal)
        {
            ChunkBytes = Chunk, MaxThreads = maxThreads, OneLargeFileAtATime = oneLargeFileAtATime,
            WhileSmallFileRead = whileSmallFileRead, ReadFilesOpenForWriting = readFilesOpenForWriting,
        };
        long total = Directory.EnumerateFiles(source).Sum(f => new FileInfo(f).Length);
        await ParallelSingleArchiveWriter.WriteAsync(
            archive, [source], settings, total,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, e => { lock (errors) errors.Add(e); }), null, cancellationToken);
        return (archive, errors);
    }
}
