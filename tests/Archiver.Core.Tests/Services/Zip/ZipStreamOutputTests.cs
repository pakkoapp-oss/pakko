using System.Buffers.Binary;
using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F606: a ZIP sent to a stream that cannot seek (a pipe, `a -so`) is written once, start to end:
// an entry whose sizes are not known before its data gets a descriptor after it, is never Stored,
// and nothing sent is taken back - a run that would have to ends with an error and no central
// directory.
public sealed class ZipStreamOutputTests : IDisposable
{
    private const int Chunk = 256 * 1024;
    private const uint LocalHeader = 0x04034b50;
    private const uint Descriptor = 0x08074b50;
    private const uint EndOfCentralDirectory = 0x06054b50;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zso-" + Path.GetRandomFileName());

    public ZipStreamOutputTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // --- Happy path ---

    [Fact]
    public async Task ALargeFile_HasADescriptor_SmallOnesTheirSizes_AndAllReadBack()
    {
        string source = Folder("happy");
        File.WriteAllBytes(Path.Combine(source, "a.txt"), DeflatableBytes.Create(20_000, 1));
        File.WriteAllBytes(Path.Combine(source, "m-large.bin"), DeflatableBytes.Create(6 * Chunk + 17, 2));
        File.WriteAllBytes(Path.Combine(source, "z.txt"), DeflatableBytes.Create(3_000, 3));

        (byte[] bytes, List<ArchiveError> errors) = await SendAsync(source);

        errors.Should().BeEmpty();
        ReadsBackAs(bytes, source);
        Dictionary<string, LocalEntry> local = LocalEntries(bytes);
        local["happy/m-large.bin"].HasDescriptor.Should().BeTrue();
        local["happy/m-large.bin"].Method.Should().Be(8);
        local["happy/m-large.bin"].Crc.Should().Be(0, "the descriptor carries it");
        local["happy/a.txt"].HasDescriptor.Should().BeFalse("its sizes are known before its header");
        local["happy/z.txt"].HasDescriptor.Should().BeFalse();
        CentralFlags(bytes)["happy/m-large.bin"].Should().HaveFlag(DescriptorFlag.Set, "the central record agrees with the local one");
    }

    [Fact]
    public async Task TheEntries_AreTheSameAsTheFilesArchive()
    {
        string source = Folder("same");
        File.WriteAllBytes(Path.Combine(source, "a.txt"), DeflatableBytes.Create(20_000, 4));
        File.WriteAllBytes(Path.Combine(source, "m-large.bin"), DeflatableBytes.Create(5 * Chunk + 3, 5));

        (byte[] sent, _) = await SendAsync(source);
        string file = Path.Combine(_dir, "same.zip");
        await ParallelSingleArchiveWriter.WriteAsync(file, [source], Settings(CompressionLevel.Optimal), Total(source), Callbacks([]), null, CancellationToken.None);

        Contents(sent).Should().BeEquivalentTo(Contents(File.ReadAllBytes(file)));
    }

    // --- Security & boundary: no Stored entry without its sizes; Zip64 decided before the data ---

    [Theory]
    [InlineData(CompressionLevel.Optimal)] // the store probe (T-F592) would store it
    [InlineData(CompressionLevel.NoCompression)] // -mx0 (T-F598)
    public async Task ALargeFileThatWouldBeStored_IsDeflatesStoredBlocks(CompressionLevel level)
    {
        string source = Folder("stored-" + level);
        byte[] random = new byte[4 * Chunk + 99];
        new Random(606).NextBytes(random);
        File.WriteAllBytes(Path.Combine(source, "r.bin"), random);

        (byte[] bytes, List<ArchiveError> errors) = await SendAsync(source, level);

        errors.Should().BeEmpty();
        LocalEntry entry = LocalEntries(bytes).Values.Single();
        entry.Method.Should().Be(8, "Stored data with a descriptor has no end a streaming reader can find");
        entry.HasDescriptor.Should().BeTrue();
        ReadsBackAs(bytes, source);
        int blocks = ((random.Length + ushort.MaxValue - 1) / ushort.MaxValue) + 4; // one partial block per chunk at most
        bytes.Length.Should().BeLessThan(random.Length + (5 * blocks) + 400);
    }

    [Fact]
    public async Task ADescriptor_OfAZip64Entry_HasEightByteSizes()
    {
        var output = new PipeLikeStream();
        await using (var writer = ZipEntryWriter.ToStream(output))
        {
            writer.BeginStreamedEntry("big.bin", DateTime.UtcNow, uint.MaxValue - 4096L, ZipEntryWriter.DeflateMethod);
            await writer.AppendStreamedAsync("tiny"u8.ToArray(), CancellationToken.None);
            writer.FinishStreamedEntry(crc32: 0x12345678);
            await writer.FinishArchiveAsync(CancellationToken.None);
        }

        byte[] bytes = output.ToArray();
        int descriptor = IndexOf(bytes, Descriptor);
        descriptor.Should().BePositive();
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(descriptor + 4)).Should().Be(0x12345678u);
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(descriptor + 8)).Should().Be(4, "the compressed size, in 8 bytes");
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(descriptor + 16)).Should().Be(uint.MaxValue - 4096UL);
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(descriptor + 24)).Should().Be(0x02014b50u, "the central directory follows");
    }

    // --- Misuse: what a file writer may do, a stream writer refuses ---

    [Fact]
    public async Task AStoredEntryWithoutItsSizes_IsRefused()
    {
        var output = new PipeLikeStream();
        await using var writer = ZipEntryWriter.ToStream(output);

        Action begin = () => writer.BeginStreamedEntry("s.bin", DateTime.UtcNow, 5_000_000, ZipEntryWriter.StoredMethod);

        begin.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task AnEntryAlreadySent_CannotBeTakenBack()
    {
        var output = new PipeLikeStream();
        await using var writer = ZipEntryWriter.ToStream(output);
        writer.BeginStreamedEntry("d.bin", DateTime.UtcNow, 5_000_000, ZipEntryWriter.DeflateMethod);
        await writer.AppendStreamedAsync(new byte[100], CancellationToken.None);

        Action abandon = writer.AbandonStreamedEntry;

        abandon.Should().Throw<IOException>();
    }

    // --- Error path ---

    [Fact]
    public async Task AFileThatShrinksBetweenItsChunks_FailsTheRun_AndSendsNoCentralDirectory()
    {
        string source = Folder("shrinks");
        string large = Path.Combine(source, "m-large.bin");
        File.WriteAllBytes(large, DeflatableBytes.Create(6 * Chunk + 17, 6));
        var output = new PipeLikeStream();
        ParallelSingleArchiveWriter.CompressionSettings settings = Settings(CompressionLevel.Optimal) with
        {
            Output = output,
            ReadFilesOpenForWriting = true,
            AfterChunkRead = (_, index) =>
            {
                if (index == 1)
                {
                    using var shrink = new FileStream(large, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    shrink.SetLength(Chunk);
                }
            },
        };

        Func<Task> run = () => ParallelSingleArchiveWriter.WriteAsync(
            Path.Combine(_dir, "unused.zip"), [source], settings, Total(source), Callbacks([]), null, CancellationToken.None);

        await run.Should().ThrowAsync<IOException>().WithMessage("*cannot be taken back*");
        IndexOf(output.ToArray(), EndOfCentralDirectory).Should().Be(-1, "what was sent must not read as a whole archive");
    }

    [Fact]
    public async Task NoEntry_SendsNothing()
    {
        string source = Path.Combine(_dir, "missing");

        (byte[] bytes, List<ArchiveError> errors) = await SendAsync(source);

        errors.Should().ContainSingle();
        bytes.Should().BeEmpty("a run that writes no entry sends no archive, as a file run commits none");
    }

    [Fact]
    public async Task AClosedPipe_FailsTheRun()
    {
        string source = Folder("closed");
        File.WriteAllBytes(Path.Combine(source, "m-large.bin"), DeflatableBytes.Create(6 * Chunk, 7));
        var output = new PipeLikeStream { FailAfter = 1000 };

        Func<Task> run = () => ParallelSingleArchiveWriter.WriteAsync(
            Path.Combine(_dir, "unused.zip"), [source], Settings(CompressionLevel.Optimal) with { Output = output }, Total(source), Callbacks([]), null, CancellationToken.None);

        await run.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task HeaderFields_AreBuffered_NotAWriteEach()
    {
        string source = Folder("buffered");
        for (int i = 0; i < 40; i++)
            File.WriteAllBytes(Path.Combine(source, $"f{i:D2}.txt"), DeflatableBytes.Create(500 + i, i));
        var output = new PipeLikeStream();

        await ParallelSingleArchiveWriter.WriteAsync(
            Path.Combine(_dir, "unused.zip"), [source], Settings(CompressionLevel.Optimal) with { Output = output }, Total(source), Callbacks([]), null, CancellationToken.None);

        output.Writes.Should().BeLessThan(10, "the stdout stream has no buffer of its own (T-F419)");
        ReadsBackAs(output.ToArray(), source);
    }

    // --- Cancellation ---

    [Fact]
    public async Task CancelledBeforeItStarts_SendsNothing()
    {
        string source = Folder("cancelled");
        File.WriteAllBytes(Path.Combine(source, "a.txt"), DeflatableBytes.Create(2_000, 8));
        var output = new PipeLikeStream();
        string unused = Path.Combine(_dir, "unused.zip");

        int entries = await ParallelSingleArchiveWriter.WriteAsync(
            unused, [source], Settings(CompressionLevel.Optimal) with { Output = output }, Total(source), Callbacks([]), null, new CancellationToken(canceled: true));

        entries.Should().Be(0);
        output.ToArray().Should().BeEmpty();
        File.Exists(unused).Should().BeFalse("nothing goes to the path when the archive goes to a stream");
    }

    private async Task<(byte[] Bytes, List<ArchiveError> Errors)> SendAsync(string source, CompressionLevel level = CompressionLevel.Optimal)
    {
        var errors = new List<ArchiveError>();
        var output = new PipeLikeStream();
        await ParallelSingleArchiveWriter.WriteAsync(
            Path.Combine(_dir, "unused.zip"), [source], Settings(level) with { Output = output }, Total(source), Callbacks(errors), null, CancellationToken.None);
        return (output.ToArray(), errors);
    }

    private static ParallelSingleArchiveWriter.CompressionSettings Settings(CompressionLevel level) =>
        new(level) { ChunkBytes = Chunk, MaxThreads = 4 };

    private static ParallelSingleArchiveWriter.ReportCallbacks Callbacks(List<ArchiveError> errors) =>
        new(_ => { }, e => { lock (errors) errors.Add(e); });

    private static long Total(string source) =>
        Directory.Exists(source) ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

    private string Folder(string name)
    {
        string folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void ReadsBackAs(byte[] archive, string source)
    {
        Dictionary<string, byte[]> contents = Contents(archive);
        string prefix = Path.GetFileName(source) + "/";
        foreach (string file in Directory.EnumerateFiles(source))
            contents[prefix + Path.GetFileName(file)].Should().Equal(File.ReadAllBytes(file));
        contents.Should().HaveCount(Directory.EnumerateFiles(source).Count());
    }

    private static Dictionary<string, byte[]> Contents(byte[] archive)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using Stream data = entry.Open();
            using var copy = new MemoryStream();
            data.CopyTo(copy);
            contents[entry.FullName] = copy.ToArray();
        }
        return contents;
    }

    private readonly record struct LocalEntry(ushort Flags, ushort Method, uint Crc)
    {
        public bool HasDescriptor => (Flags & 0x0008) != 0;
    }

    [Flags]
    private enum DescriptorFlag : ushort { Set = 0x0008 }

    // The local headers as a streaming reader meets them; a descriptor entry's data is skipped by
    // the central directory's sizes, which this reads first.
    private static Dictionary<string, LocalEntry> LocalEntries(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entries = new Dictionary<string, LocalEntry>(StringComparer.Ordinal);
        int at = 0;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)).Should().Be(LocalHeader);
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 6));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 8));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 14));
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 26));
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 28));
            entries[entry.FullName] = new LocalEntry(flags, method, crc);
            at += 30 + nameLength + extraLength + (int)entry.CompressedLength;
            if ((flags & 0x0008) != 0)
            {
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)).Should().Be(Descriptor, "the descriptor follows the data");
                at += 16;
            }
        }
        return entries;
    }

    private static Dictionary<string, DescriptorFlag> CentralFlags(byte[] bytes)
    {
        var flags = new Dictionary<string, DescriptorFlag>(StringComparer.Ordinal);
        for (int at = IndexOf(bytes, 0x02014b50); at >= 0 && at + 46 <= bytes.Length && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)) == 0x02014b50;)
        {
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 28));
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 30));
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 32));
            string name = System.Text.Encoding.UTF8.GetString(bytes, at + 46, nameLength);
            flags[name] = (DescriptorFlag)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 8)) & 0x0008);
            at += 46 + nameLength + extraLength + commentLength;
        }
        return flags;
    }

    private static int IndexOf(byte[] bytes, uint signature)
    {
        Span<byte> pattern = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pattern, signature);
        return bytes.AsSpan().IndexOf(pattern);
    }

    // A pipe as the writer sees one: it cannot seek or tell its position, and it can be closed.
    private sealed class PipeLikeStream : Stream
    {
        private readonly MemoryStream _bytes = new();

        public long FailAfter { get; init; } = long.MaxValue;
        public int Writes { get; private set; }

        public byte[] ToArray() => _bytes.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { /* nothing buffered */ }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes++;
            if (_bytes.Length + buffer.Length > FailAfter)
                throw new IOException("The pipe is being closed.");
            _bytes.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bytes.Dispose();
            base.Dispose(disposing);
        }
    }
}
