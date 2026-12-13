using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Services.Zip;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// Records the size of every write; BeforeWrite, when set, runs before each one.
internal sealed class RecordingStream : MemoryStream
{
    public List<int> Writes { get; } = [];
    public Func<int, Task>? BeforeWrite { get; init; }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Writes.Add(buffer.Length);
        if (BeforeWrite is not null)
            await BeforeWrite(Writes.Count).ConfigureAwait(false);
        await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }
}

// Keeps only a position, so a test of the writer's own allocations does not count a growing MemoryStream.
internal sealed class DiscardingStream : Stream
{
    private long _length;
    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position { get; set; }
    public override void Flush() { /* nothing is kept */ }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => Position + offset,
        _ => _length + offset,
    };
    public override void SetLength(long value) => _length = value;
    public override void Write(byte[] buffer, int offset, int count)
    {
        Position += count;
        _length = Math.Max(_length, Position);
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write([], 0, buffer.Length);
        return ValueTask.CompletedTask;
    }
}

// A source whose reads are counted.
internal sealed class ObservedSource(byte[] data) : MemoryStream(data, writable: false)
{
    public int ReadsStarted { get; private set; }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadsStarted++;
        return base.ReadAsync(buffer, cancellationToken);
    }
}

// T-F595: entries whose bytes already exist (a chunk file, or a Stored source) go into the archive in
// whole blocks, read then written, one at a time.
public sealed class ZipEntryWriterBlockCopyTests : IDisposable
{
    private const int Block = ZipEntryWriter.CopyBlockSize;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public ZipEntryWriterBlockCopyTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static byte[] Data(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static uint Crc(byte[] data) => Crc32.Compute(new MemoryStream(data));

    private string SourceFile(byte[] data)
    {
        string path = Path.Combine(_tempDir, Guid.NewGuid() + ".bin");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] ReadOnlyEntry(MemoryStream archive)
    {
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        using Stream entry = zip.Entries.Should().ContainSingle().Subject.Open();
        using var copy = new MemoryStream();
        entry.CopyTo(copy); // .NET checks the CRC at the end of the entry
        return copy.ToArray();
    }

    public static TheoryData<int> Sizes() => new(1, Block - 1, Block, Block + 1, 3 * Block + 7);

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task StoredFromSource_AnySizeAroundTheBlock_ArchivesTheSameBytesInWholeBlocks(int size)
    {
        byte[] data = Data(size, size);
        var output = new RecordingStream();
        await using (var writer = new ZipEntryWriter(output))
        {
            using var source = new FileStream(SourceFile(data), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
            await writer.WriteStoredEntryFromSourceAsync("a.bin", source, size, Crc(data), DateTime.Now, CancellationToken.None);
        }

        ReadOnlyEntry(new MemoryStream(output.ToArray())).Should().Equal(data);
        output.Writes.Max().Should().Be(Math.Min(size, Block));
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task FromChunkStream_AnySizeAroundTheBlock_CopiesTheSameBytesInWholeBlocks(int size)
    {
        byte[] data = Data(size, size + 1);
        var output = new RecordingStream();
        await using (var writer = new ZipEntryWriter(output))
        {
            using var source = new MemoryStream(data, writable: false);
            await writer.WriteCompressedEntryFromStreamAsync(
                "a.bin", source, size, size, Crc(data), new ZipEntryWriter.EntryMethod(ZipEntryWriter.StoredMethod),
                DateTime.Now, CancellationToken.None);
        }

        ReadOnlyEntry(new MemoryStream(output.ToArray())).Should().Equal(data);
        output.Writes.Max().Should().Be(Math.Min(size, Block));
    }

    // On a disk with a seek penalty a read during the write would move the head between them each block.
    [Fact]
    public async Task NoReadStartsWhileABlockIsWritten()
    {
        byte[] data = Data(3 * Block, 8);
        var source = new ObservedSource(data);
        // When block N starts to be written, only blocks 1..N have been asked for.
        var readsAskedForWhenAWriteStarts = new List<int>();
        var output = new RecordingStream
        {
            BeforeWrite = index =>
            {
                readsAskedForWhenAWriteStarts.Add(source.ReadsStarted - index);
                return Task.CompletedTask;
            },
        };

        await using (var writer = new ZipEntryWriter(output))
        {
            await writer.WriteCompressedEntryFromStreamAsync(
                "a.bin", source, data.Length, data.Length, Crc(data), new ZipEntryWriter.EntryMethod(ZipEntryWriter.StoredMethod),
                DateTime.Now, CancellationToken.None);
        }

        readsAskedForWhenAWriteStarts.Should().HaveCount(3).And.OnlyContain(extra => extra == 0);
    }

    [Fact]
    public async Task StoredFromSource_TheFileGrewPastItsSize_Throws()
    {
        byte[] data = Data(2 * Block + 10, 10);
        await using var writer = new ZipEntryWriter(new MemoryStream());
        using var source = new FileStream(SourceFile(data), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
        int size = 2 * Block;

        Func<Task> act = () => writer.WriteStoredEntryFromSourceAsync(
            "a.bin", source, size, Crc(data.AsSpan(0, size).ToArray()), DateTime.Now, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("*changed while it was being archived*");
    }

    [Fact]
    public async Task StoredFromSource_CancelledAfterTheFirstBlock_StopsThere()
    {
        byte[] data = Data(4 * Block, 11);
        using var cts = new CancellationTokenSource();
        var output = new RecordingStream();
        await using var writer = new ZipEntryWriter(output);
        using var source = new FileStream(SourceFile(data), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
        long reported = 0;

        Func<Task> act = () => writer.WriteStoredEntryFromSourceAsync(
            "a.bin", source, data.Length, Crc(data), DateTime.Now, cts.Token,
            bytes => { reported += bytes; cts.Cancel(); });

        await act.Should().ThrowAsync<OperationCanceledException>();
        reported.Should().Be(Block);
        output.Writes.Count(w => w == Block).Should().Be(1);
    }

    [Fact]
    public async Task StoredFromSource_ProgressAddsUpToTheSize()
    {
        byte[] data = Data(2 * Block + 123, 12);
        await using var writer = new ZipEntryWriter(new MemoryStream());
        using var source = new FileStream(SourceFile(data), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
        long reported = 0;

        await writer.WriteStoredEntryFromSourceAsync(
            "a.bin", source, data.Length, Crc(data), DateTime.Now, CancellationToken.None, bytes => reported += bytes);

        reported.Should().Be(data.Length);
    }
}

// GC.GetTotalAllocatedBytes counts the whole process, so this runs with no other test beside it.
[Collection("ProcessAllocationCount")]
public sealed class ZipEntryWriterBlockAllocationTests : IDisposable
{
    private const int Block = ZipEntryWriter.CopyBlockSize;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public ZipEntryWriterBlockAllocationTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    // The block buffer is the writer's, not each entry's: 4 MiB a file on 84,000 files was the alternative.
    [Fact]
    public async Task ManyEntries_AllocateTheBlockBufferOnce()
    {
        byte[] data = new byte[Block + 1];
        new Random(13).NextBytes(data);
        string path = Path.Combine(_tempDir, "a.bin");
        File.WriteAllBytes(path, data);
        uint crc = Crc32.Compute(new MemoryStream(data));
        await using var writer = new ZipEntryWriter(new DiscardingStream());
        async Task OneAsync(string name)
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
            await writer.WriteStoredEntryFromSourceAsync(name, source, data.Length, crc, DateTime.Now, CancellationToken.None);
        }
        await OneAsync("warm.bin");

        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < 10; i++)
            await OneAsync($"{i}.bin");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        allocated.Should().BeLessThan(Block);
    }
}
