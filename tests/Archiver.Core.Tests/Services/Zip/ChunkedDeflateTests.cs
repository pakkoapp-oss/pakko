using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F597: a large file is deflated in chunks across the workers, read once in order by the
// producer, and written into the archive without a chunk file.
public sealed class ChunkedDeflateTests : IDisposable
{
    private const int Chunk = 256 * 1024;
    private const string Password = "Corr3ct Horse~!";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public ChunkedDeflateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void Deflater_ChunksSideBySide_InflateToTheInput(CompressionLevel level)
    {
        byte[] data = DeflatableBytes.Create(3 * Chunk + 17, seed: 1);
        using var pool = new DeflateEncoderPool(level);
        DeflateEncoderPool.Deflater deflater = pool.Rent();
        deflater.Compress(DeflatableBytes.Create(5000, seed: 9));
        byte[] output = new byte[DeflateEncoderPool.Deflater.ChunkOutputBound(Chunk)];
        using var joined = new MemoryStream();
        for (int offset = 0; offset < data.Length; offset += Chunk)
        {
            int length = Math.Min(Chunk, data.Length - offset);
            int written = deflater.CompressChunk(data.AsSpan(offset, length), output, last: offset + length == data.Length);
            joined.Write(output, 0, written);
        }
        pool.Return(deflater);

        joined.Position = 0;
        using var inflate = new DeflateStream(joined, CompressionMode.Decompress);
        using var back = new MemoryStream();
        inflate.CopyTo(back);
        back.ToArray().Should().Equal(data);
    }

    [Fact]
    public void Deflater_AChunk_IsTheSameAfterAnyEarlierInput()
    {
        byte[] chunk = DeflatableBytes.Create(Chunk, seed: 2);
        using var pool = new DeflateEncoderPool(CompressionLevel.Optimal);
        DeflateEncoderPool.Deflater fresh = pool.Rent();
        DeflateEncoderPool.Deflater used = new(DeflateEncoderPool.QualityOf(CompressionLevel.Optimal));
        used.Compress(DeflatableBytes.Create(70_000, seed: 3));
        byte[] a = new byte[DeflateEncoderPool.Deflater.ChunkOutputBound(Chunk)];
        byte[] b = new byte[a.Length];

        int lengthA = fresh.CompressChunk(chunk, a, last: false);
        int lengthB = used.CompressChunk(chunk, b, last: false);
        used.Dispose();
        pool.Return(fresh);

        b.AsSpan(0, lengthB).ToArray().Should().Equal(a.AsSpan(0, lengthA).ToArray());
    }

    // T-F644: a chunk ran its 4 MiB to the end after a cancel; it is deflated in slices that look at the cancel.
    [Fact]
    public void Deflater_ACancelledChunk_StopsBeforeItsFirstSlice()
    {
        byte[] chunk = DeflatableBytes.Create(Chunk, seed: 4);
        using var pool = new DeflateEncoderPool(CompressionLevel.Optimal);
        DeflateEncoderPool.Deflater deflater = pool.Rent();
        byte[] output = new byte[DeflateEncoderPool.Deflater.ChunkOutputBound(Chunk)];
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Action compress = () => deflater.CompressChunk(chunk, output, last: true, cancelled.Token);

        compress.Should().Throw<OperationCanceledException>();
        output.Should().OnlyContain(b => b == 0);
        deflater.Dispose();
    }

    // T-F644: slices give the bytes of one call, so an archive does not depend on them.
    [Theory]
    [InlineData(CompressionLevel.Fastest, false)]
    [InlineData(CompressionLevel.Optimal, true)]
    [InlineData(CompressionLevel.SmallestSize, false)]
    public void Deflater_AChunkInSlices_IsTheSameAsInOneCall(CompressionLevel level, bool last)
    {
        byte[] chunk = DeflatableBytes.Create(4 * 1024 * 1024 + 5, seed: 5);
        int quality = DeflateEncoderPool.QualityOf(level);
        byte[] sliced = new byte[DeflateEncoderPool.Deflater.ChunkOutputBound(chunk.Length)];
        DeflateEncoderPool.Deflater deflater = new(quality);
        int slicedLength = deflater.CompressChunk(chunk, sliced, last);
        deflater.Dispose();

        using var encoder = new DeflateEncoder(quality);
        byte[] whole = new byte[sliced.Length];
        encoder.Compress(chunk, whole, out _, out int written, isFinalBlock: last);
        if (!last)
        {
            encoder.Flush(whole.AsSpan(written), out int flushed);
            written += flushed;
        }

        sliced.AsSpan(0, slicedLength).ToArray().Should().Equal(whole.AsSpan(0, written).ToArray());
    }

    [Theory]
    [InlineData(5 * Chunk)]
    [InlineData(5 * Chunk + 1)]
    [InlineData(5 * Chunk - 1)]
    public async Task LargeFile_IsDeflatedWithoutAChunkFile_AndReadsBack(int size)
    {
        byte[] data = DeflatableBytes.Create(size, seed: size);
        string source = Source("big.txt", data);
        var reports = new List<ProgressReport>();
        int chunksRead = 0;

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], CompressionLevel.Optimal,
            afterChunkRead: (_, _) => chunksRead++, progress: new Inline(reports.Add));

        errors.Should().BeEmpty();
        chunksRead.Should().Be((size + Chunk - 1) / Chunk);
        Directory.GetDirectories(_dir, ".pakko-*").Should().BeEmpty("no chunk folder is made for a deflated file");
        ReadBack(archive, "big.txt").Should().Equal(data);
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.GetEntry("big.txt")!.CompressedLength.Should().BeLessThan(size);
        reports.Should().OnlyContain(r => r.BytesTransferred <= r.TotalBytes);
        reports[^1].Percent.Should().Be(100);
    }

    [Fact]
    public async Task TwoRuns_WriteTheSameBytes()
    {
        string source = Source("big.txt", DeflatableBytes.Create(6 * Chunk + 3, seed: 4));
        string small = Source("small.txt", DeflatableBytes.Create(1000, seed: 5));

        (string first, _) = await WriteAsync([source, small], CompressionLevel.Optimal);
        (string second, _) = await WriteAsync([source, small], CompressionLevel.Optimal);

        File.ReadAllBytes(second).Should().Equal(File.ReadAllBytes(first));
    }

    // T-F31 across machines: a chunk's bytes depend on its input alone, not on how many workers ran.
    [Fact]
    public async Task OneWorkerAndFour_WriteTheSameBytes()
    {
        string source = Source("big.txt", DeflatableBytes.Create(7 * Chunk + 11, seed: 15));

        (string one, _) = await WriteAsync([source], CompressionLevel.Optimal, maxThreads: 1);
        (string four, _) = await WriteAsync([source], CompressionLevel.Optimal, maxThreads: 4);

        File.ReadAllBytes(four).Should().Equal(File.ReadAllBytes(one));
    }

    [Fact]
    public async Task FileThatShrinksWhileRead_IsLeftOutWithAnError_AndTheRestIsWhole()
    {
        string big = Source("big.txt", DeflatableBytes.Create(8 * Chunk, seed: 6));
        byte[] smallData = DeflatableBytes.Create(2000, seed: 7);
        string small = Source("small.txt", smallData);

        (string archive, List<ArchiveError> errors) = await WriteAsync([big, small], CompressionLevel.Optimal,
            afterChunkRead: (name, index) =>
            {
                if (name == "big.txt" && index == 2)
                    using (var fs = new FileStream(big, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(4 * Chunk + 5);
            });

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(big);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        zip.Entries.Select(e => e.FullName).Should().Equal("small.txt");
        ReadBack(archive, "small.txt").Should().Equal(smallData);
    }

    // The store probe reads samples from inside the file before any chunk: a read error there is that
    // file's error, as it was on the chunk-file path, not the whole archive's (independent review).
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task FileThatCannotBeProbed_IsLeftOutWithAnError_AndTheRestIsWhole()
    {
        string big = Source("big.txt", DeflatableBytes.Create(8 * Chunk, seed: 16));
        byte[] smallData = DeflatableBytes.Create(2000, seed: 17);
        string small = Source("small.txt", smallData);

        List<ArchiveError> errors;
        string archive;
        using (var holder = new FileStream(big, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            holder.Lock(0, holder.Length); // another process's byte-range lock: every read of the file fails
            (archive, errors) = await WriteAsync([big, small], CompressionLevel.Optimal);
        }

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(big);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        zip.Entries.Select(e => e.FullName).Should().Equal("small.txt");
        ReadBack(archive, "small.txt").Should().Equal(smallData);
    }

    [Fact]
    public async Task FileThatGrowsWhileRead_IsLeftOutWithAnError()
    {
        string big = Source("big.txt", DeflatableBytes.Create(5 * Chunk, seed: 8));

        (string archive, List<ArchiveError> errors) = await WriteAsync([big], CompressionLevel.Optimal,
            afterChunkRead: (_, index) =>
            {
                if (index == 1)
                    using (var fs = new FileStream(big, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) fs.Write(new byte[100]);
            });

        errors.Should().ContainSingle();
        using ZipArchive zip = ZipFile.OpenRead(archive);
        zip.Entries.Should().BeEmpty();
    }

    // The store probe reads eight samples; a file deflatable only there passes it, and its chunks
    // then grow: T-F299 stores the entry, copied from the source. T-F602: the samples sit where the
    // probe reads them; at their centres (before) half of each was random, the probe stored the file
    // and the fallback was never reached (a mutant throwing there passed).
    [Fact]
    public async Task ChunksThatDoNotShrink_StoreTheEntry()
    {
        const int size = 8 * Chunk;
        byte[] data = DeflatableOnlyWhereSampled(size, seed: 10);
        string source = Source("mixed.bin", data);

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], CompressionLevel.Fastest);

        errors.Should().BeEmpty();
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.GetEntry("mixed.bin")!.CompressedLength.Should().Be(size);
        ReadBack(archive, "mixed.bin").Should().Equal(data);
    }

    // T-F598: a file stored as it is goes through the same chunks, read once: before, a worker read it
    // whole for its CRC and the merge read it again to copy it (40 GiB, cache cold: 290 s, 154 s once).
    [Theory]
    [InlineData(CompressionLevel.Optimal, 5 * Chunk + 3)]
    [InlineData(CompressionLevel.Optimal, 5 * Chunk)]
    [InlineData(CompressionLevel.NoCompression, 5 * Chunk + 3)]
    [InlineData(CompressionLevel.NoCompression, 4 * Chunk + 1)]
    public async Task StoredFile_IsReadOnceInChunks_AndReadsBack(CompressionLevel level, int size)
    {
        byte[] data = RandomBytes(size, seed: size);
        string source = Source("photo.jpg", data);
        var reports = new List<ProgressReport>();
        int chunksRead = 0;

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], level,
            afterChunkRead: (_, _) => chunksRead++, progress: new Inline(reports.Add));

        errors.Should().BeEmpty();
        chunksRead.Should().Be((size + Chunk - 1) / Chunk, "each byte is read once, by the producer");
        Directory.GetDirectories(_dir, ".pakko-*").Should().BeEmpty();
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.GetEntry("photo.jpg")!.CompressedLength.Should().Be(size);
        ReadBack(archive, "photo.jpg").Should().Equal(data);
        reports.Should().OnlyContain(r => r.BytesTransferred <= r.TotalBytes);
        reports[^1].Percent.Should().Be(100);
    }

    // T-F598: a streamed entry decides Zip64 before its data, by its method: a stored one by its size
    // alone, as WriteStoredEntryFromSourceAsync did, so the stored bytes stay the same at 4 GiB - 1.
    // T-F599: an encrypted one counts the AES salt, verifier and code its data grows by.
    [Theory]
    [InlineData(ZipEntryWriter.StoredMethod, 0xFFFFFFFEL, false, false)]
    [InlineData(ZipEntryWriter.StoredMethod, 0xFFFFFFFFL, false, true)]
    [InlineData(ZipEntryWriter.DeflateMethod, 0xFFFFFFFEL, false, true)]
    [InlineData(ZipEntryWriter.DeflateMethod, 1L << 20, false, false)]
    [InlineData(ZipEntryWriter.StoredMethod, 0xFFFFFFFFL - 29, true, false)]
    [InlineData(ZipEntryWriter.StoredMethod, 0xFFFFFFFFL - 28, true, true)]
    [InlineData(ZipEntryWriter.DeflateMethod, 1L << 20, true, false)]
    public void StreamedEntry_DecidesZip64ByItsMethodAndEncryption(ushort method, long size, bool encrypted, bool zip64) =>
        ZipEntryWriter.StreamedNeedsZip64(method, size, encrypted).Should().Be(zip64);

    // T-F599: an encrypted file goes through the same chunks, deflated on the workers and encrypted
    // in the merge as one AE-2 stream: before, one worker deflated and encrypted it whole into a
    // chunk file (2 GiB of text: 119 s, unencrypted 12.5 s).
    [Theory]
    [InlineData(CompressionLevel.Optimal, false, 5 * Chunk + 3)]
    [InlineData(CompressionLevel.Optimal, true, 5 * Chunk + 3)]
    [InlineData(CompressionLevel.Optimal, false, 5 * Chunk)]
    [InlineData(CompressionLevel.NoCompression, false, 4 * Chunk + 1)]
    public async Task EncryptedFile_IsReadOnceInChunks_AndDecrypts(CompressionLevel level, bool random, int size)
    {
        byte[] data = random ? RandomBytes(size, seed: size) : DeflatableBytes.Create(size, seed: size);
        string source = Source("big.bin", data);
        var reports = new List<ProgressReport>();
        int chunksRead = 0;

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], level,
            afterChunkRead: (_, _) => chunksRead++, progress: new Inline(reports.Add), password: Password);

        errors.Should().BeEmpty();
        chunksRead.Should().Be((size + Chunk - 1) / Chunk, "each byte is read once, by the producer");
        Directory.GetDirectories(_dir, ".pakko-*").Should().BeEmpty("no chunk folder is made");
        ReadBack(archive, "big.bin", Password).Should().Equal(data);
        using (ZipArchive zip = ZipFile.OpenRead(archive))
        {
            ZipArchiveEntry entry = zip.GetEntry("big.bin")!;
            entry.IsEncrypted.Should().BeTrue();
            if (random || level == CompressionLevel.NoCompression)
                entry.CompressedLength.Should().Be(size + WinZipAesEncryptStream.Overhead);
            else
                entry.CompressedLength.Should().BeLessThan(size);
        }
        reports.Should().OnlyContain(r => r.BytesTransferred <= r.TotalBytes);
        reports[^1].Percent.Should().Be(100);
    }

    // The entry is cut back to its header's start: nothing of it, not even its authentication code,
    // stays before the next entry.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EncryptedFileThatChangesWhileRead_IsLeftOutWithAnError_AndTheNextEntryStartsAtItsPlace(bool random, bool grows)
    {
        string folder = Path.Combine(_dir, "src-" + Path.GetRandomFileName());
        Directory.CreateDirectory(folder);
        string big = Path.Combine(folder, "a.bin");
        File.WriteAllBytes(big, random ? RandomBytes(8 * Chunk, seed: 31) : DeflatableBytes.Create(8 * Chunk, seed: 31));
        byte[] smallData = DeflatableBytes.Create(2000, seed: 32);
        string small = Path.Combine(folder, "b.txt");
        File.WriteAllBytes(small, smallData);

        (string archive, List<ArchiveError> errors) = await WriteAsync([big, small], CompressionLevel.Optimal,
            afterChunkRead: (name, index) =>
            {
                if (name != "a.bin" || index != 2)
                    return;
                using var fs = new FileStream(big, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(grows ? 8 * Chunk + 100 : 4 * Chunk + 5);
            }, password: Password);

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(big);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes.AsSpan(0, 4).ToArray().Should().Equal((byte)'P', (byte)'K', (byte)3, (byte)4);
        System.Text.Encoding.ASCII.GetString(bytes, 30, 5).Should().Be("b.txt");
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.Entries.Select(e => e.FullName).Should().Equal("b.txt");
        ReadBack(archive, "b.txt", Password).Should().Equal(smallData);
    }

    // T-F299 with a password: chunks that did not shrink give a stored entry, encrypted from the source.
    [Fact]
    public async Task EncryptedChunksThatDoNotShrink_StoreTheEntry()
    {
        const int size = 8 * Chunk;
        byte[] data = DeflatableOnlyWhereSampled(size, seed: 33);
        string source = Source("mixed.bin", data);

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], CompressionLevel.Fastest, password: Password);

        errors.Should().BeEmpty();
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.GetEntry("mixed.bin")!.CompressedLength.Should().Be(size + WinZipAesEncryptStream.Overhead);
        ReadBack(archive, "mixed.bin", Password).Should().Equal(data);
    }

    // T-F602 (the independent review of T-F599): T-F299's fallback copies from the handle the chunks
    // were read through. Before, the merge opened the path again once the producer had closed it, so
    // a writer could change the file in between, where the one handle held since the open refuses it.
    [Theory]
    [InlineData(null)]
    [InlineData(Password)]
    public async Task ChunksThatDoNotShrink_AreStoredFromTheHandleTheyWereReadThrough(string? password)
    {
        const int size = 8 * Chunk;
        byte[] data = DeflatableOnlyWhereSampled(size, seed: 40);
        string folder = Path.Combine(_dir, "pair");
        Directory.CreateDirectory(folder);
        string first = Path.Combine(folder, "a.bin");
        File.WriteAllBytes(first, data);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), DeflatableBytes.Create(8 * Chunk, seed: 41));
        using var producerMovedOn = new ManualResetEventSlim();
        bool changed = false;

        // a.bin's last chunk waits until the producer reads b.bin, so the merge reaches the fallback after it.
        (string archive, List<ArchiveError> errors) = await WriteAsync([folder], CompressionLevel.Fastest, maxThreads: 4, password: password,
            readFilesOpenForWriting: false,
            beforeChunkDeflate: (name, index) =>
            {
                if (name == "pair/a.bin" && index == 7)
                    producerMovedOn.Wait(TimeSpan.FromSeconds(30));
            },
            afterChunkRead: (name, index) =>
            {
                if (name != "pair/b.bin" || index != 0)
                    return;
                try
                {
                    using var writer = new FileStream(first, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    writer.WriteByte((byte)~data[0]);
                    changed = true;
                }
                catch (IOException) { /* the handle the chunks were read through still holds it */ }
                producerMovedOn.Set();
            });

        producerMovedOn.IsSet.Should().BeTrue("the producer reached b.bin while a.bin's last chunk waited");
        changed.Should().BeFalse("the file stays open, sharing read only, until its entry is written");
        errors.Should().BeEmpty();
        ReadBack(archive, "pair/a.bin", password).Should().Equal(data);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        zip.GetEntry("pair/a.bin")!.CompressedLength.Should().Be(size + (password is null ? 0 : WinZipAesEncryptStream.Overhead));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.NoCompression)]
    public async Task StoredFile_OneWorkerAndFour_WriteTheSameBytes(CompressionLevel level)
    {
        string source = Source("photo.jpg", RandomBytes(7 * Chunk + 11, seed: 21));
        string small = Source("small.txt", DeflatableBytes.Create(1000, seed: 22));

        (string one, _) = await WriteAsync([source, small], level, maxThreads: 1);
        (string four, _) = await WriteAsync([source, small], level, maxThreads: 4);

        File.ReadAllBytes(four).Should().Equal(File.ReadAllBytes(one));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal, false)]
    [InlineData(CompressionLevel.Optimal, true)]
    [InlineData(CompressionLevel.NoCompression, false)]
    [InlineData(CompressionLevel.NoCompression, true)]
    public async Task StoredFileThatChangesWhileRead_IsLeftOutWithAnError_AndTheRestIsWhole(CompressionLevel level, bool grows)
    {
        string big = Source("photo.jpg", RandomBytes(8 * Chunk, seed: 23));
        byte[] smallData = DeflatableBytes.Create(2000, seed: 24);
        string small = Source("small.txt", smallData);

        (string archive, List<ArchiveError> errors) = await WriteAsync([big, small], level,
            afterChunkRead: (name, index) =>
            {
                if (name != "photo.jpg" || index != 2)
                    return;
                using var fs = new FileStream(big, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(grows ? 8 * Chunk + 100 : 4 * Chunk + 5);
            });

        errors.Should().ContainSingle().Which.SourcePath.Should().Be(big);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        zip.Entries.Select(e => e.FullName).Should().Equal("small.txt");
        ReadBack(archive, "small.txt").Should().Equal(smallData);
    }

    [Fact]
    public async Task ManyChunks_KeepNoMoreBuffersThanTheWindowNeeds()
    {
        string source = Source("big.txt", DeflatableBytes.Create(64 * Chunk, seed: 12));
        var buffers = new ChunkBufferPool(Chunk);

        (string archive, List<ArchiveError> errors) = await WriteAsync([source], CompressionLevel.Optimal, maxThreads: 4, buffers: buffers);

        errors.Should().BeEmpty();
        ReadBack(archive, "big.txt").Should().HaveCount(64 * Chunk);
        buffers.Created.Should().BeInRange(1, 2 * 4 + 2);
        buffers.Dispose();
    }

    // T-F630: a run's buffers are freed with the pool, the ones never given back included: each
    // archive of one window added its 120 MB to the last one's.
    [Fact]
    public void ADisposedPool_FreesEveryBufferItMade()
    {
        var buffers = new ChunkBufferPool(Chunk);
        Memory<byte> returned, kept;
        NativeBuffer first = buffers.Rent();
        returned = first.Memory;
        kept = buffers.Rent().Memory;
        buffers.Return(first);

        buffers.Dispose();

        foreach (Memory<byte> freed in new[] { returned, kept })
        {
            Action read = () => _ = freed.Span.Length;
            read.Should().Throw<ObjectDisposedException>();
        }
        buffers.Created.Should().Be(2);
    }

    // A worker that fails must fail the run: none of its chunk reaches the archive, and the caller
    // (ZipArchiveService) commits nothing, as for any exception from the writer. The run's buffers
    // stay bounded by the window and go with the run; the source is closed.
    [Fact]
    public async Task AWorkerThatFails_FailsTheRun_AndClosesTheSource()
    {
        string source = Source("big.txt", DeflatableBytes.Create(12 * Chunk, seed: 14));
        var buffers = new ChunkBufferPool(Chunk);

        Func<Task> act = async () => await WriteAsync([source], CompressionLevel.Optimal, maxThreads: 4, buffers: buffers,
            beforeChunkDeflate: (_, index) => { if (index == 5) throw new InvalidOperationException("worker failed"); })
            .WaitAsync(TimeSpan.FromSeconds(30)); // without the producer's stop, the run never ends

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("worker failed");
        buffers.Created.Should().BeLessThanOrEqualTo(2 * 4 + 2);
        using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { /* opens only once Pakko closed it */ }
    }

    // T-F599, T-F299 with a password: the copy from the source must give the size and CRC the chunks
    // gave; encrypted, the header comes after the data, so a source that changed in between is not
    // written and the next entry starts where it would have.
    [Theory]
    [InlineData("crc")]
    [InlineData("longer")]
    [InlineData("shorter")]
    public async Task EncryptedStoredCopy_OfASourceThatChanged_IsNotWritten(string change)
    {
        byte[] data = RandomBytes(3 * Chunk + 9, seed: 35);
        uint crc = Crc(data);
        byte[] changed = change switch
        {
            "crc" => [.. data.Take(Chunk), (byte)(data[Chunk] ^ 0xFF), .. data.Skip(Chunk + 1)],
            "longer" => [.. data, 1],
            _ => data[..^1],
        };
        string source = Source("a.bin", changed);
        byte[] next = RandomBytes(Chunk, seed: 36);
        string nextSource = Source("b.bin", next);
        string archive = Path.Combine(_dir, Path.GetRandomFileName() + ".zip");

        Exception? error;
        Exception? nextError;
        await using (var writer = new ZipEntryWriter(archive))
        {
            await using (FileStream fs = File.OpenRead(source))
                error = await writer.WriteEncryptedStoredEntryFromSourceAsync("a.bin", fs, data.Length, crc, DateTime.Now, Password, CancellationToken.None);
            await using (FileStream fs = File.OpenRead(nextSource))
                nextError = await writer.WriteEncryptedStoredEntryFromSourceAsync("b.bin", fs, next.Length, Crc(next), DateTime.Now, Password, CancellationToken.None);
        }

        error.Should().NotBeNull();
        nextError.Should().BeNull();
        byte[] bytes = File.ReadAllBytes(archive);
        bytes.AsSpan(0, 4).ToArray().Should().Equal((byte)'P', (byte)'K', (byte)3, (byte)4);
        System.Text.Encoding.ASCII.GetString(bytes, 30, 5).Should().Be("b.bin");
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.Entries.Select(e => e.FullName).Should().Equal("b.bin");
        ReadBack(archive, "b.bin", Password).Should().Equal(next);
    }

    // T-F602 (the independent review of T-F599): a source that fails to read during the encrypted
    // stored copy is that file's error, as it was when the copy went into a chunk file: the header
    // comes after the data, so the entry is cut back and the next one starts at its place.
    [Fact]
    public async Task EncryptedStoredCopy_OfASourceThatFailsToRead_IsItsError()
    {
        byte[] data = RandomBytes(ZipEntryWriter.CopyBlockSize + Chunk, seed: 50);
        byte[] next = RandomBytes(Chunk, seed: 51);
        string archive = Path.Combine(_dir, Path.GetRandomFileName() + ".zip");

        Exception? error;
        Exception? nextError;
        await using (var writer = new ZipEntryWriter(archive))
        {
            await using (var failing = new ReadFailsAfter(data, ZipEntryWriter.CopyBlockSize))
                error = await writer.WriteEncryptedStoredEntryFromSourceAsync("a.bin", failing, data.Length, Crc(data), DateTime.Now, Password, CancellationToken.None);
            await using (var source = new MemoryStream(next, writable: false))
                nextError = await writer.WriteEncryptedStoredEntryFromSourceAsync("b.bin", source, next.Length, Crc(next), DateTime.Now, Password, CancellationToken.None);
        }

        error.Should().BeOfType<IOException>().Which.Message.Should().Be(ReadFailsAfter.Message);
        nextError.Should().BeNull();
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            zip.Entries.Select(e => e.FullName).Should().Equal("b.bin");
        ReadBack(archive, "b.bin", Password).Should().Equal(next);
    }

    // A failure writing the archive is not the source's: it still fails the run.
    [Fact]
    public async Task EncryptedStoredCopy_IntoAnArchiveThatFailsToWrite_Throws()
    {
        byte[] data = RandomBytes(2 * Chunk, seed: 52);
        await using var writer = new ZipEntryWriter(new WriteFailsPast(Chunk));
        await using var source = new MemoryStream(data, writable: false);

        Func<Task> act = () => writer.WriteEncryptedStoredEntryFromSourceAsync("a.bin", source, data.Length, Crc(data), DateTime.Now, Password, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage(WriteFailsPast.Message);
    }

    // T-F599: one authentication code covers the whole entry, every chunk the merge encrypted: a byte
    // changed in the middle, or a wrong password, fails the read by the end of the entry.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptedEntryOfManyChunks_FailsToReadWhenChangedOrWithAWrongPassword(bool random)
    {
        int size = 8 * Chunk + 7;
        byte[] data = random ? RandomBytes(size, seed: 38) : DeflatableBytes.Create(size, seed: 38);
        string source = Source("big.bin", data);
        (string archive, List<ArchiveError> errors) = await WriteAsync([source], CompressionLevel.Optimal, password: Password);
        errors.Should().BeEmpty();

        Action wrongPassword = () => ReadBack(archive, "big.bin", "Wr0ng Horse~!");
        wrongPassword.Should().Throw<InvalidDataException>();

        byte[] bytes = File.ReadAllBytes(archive);
        int middle = 30 + "big.bin".Length + 11 + 16 + (int)(new FileInfo(archive).Length / 4);
        bytes[middle] ^= 0x01;
        File.WriteAllBytes(archive, bytes);
        Action changed = () => ReadBack(archive, "big.bin", Password);
        changed.Should().Throw<InvalidDataException>();
    }

    // T-F578 for the chunks (independent review): Pause stops the reading at the next chunk, not once
    // the window is full.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paused_StopsReadingAtTheNextChunk(bool random)
    {
        byte[] data = random ? RandomBytes(16 * Chunk, seed: 40) : DeflatableBytes.Create(16 * Chunk, seed: 40);
        string source = Source("big.bin", data);
        var gate = new PauseGate();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int chunksRead = 0;

        Task<(string Archive, List<ArchiveError> Errors)> run = WriteAsync([source], CompressionLevel.Optimal, maxThreads: 4,
            afterChunkRead: (_, index) =>
            {
                Interlocked.Increment(ref chunksRead);
                if (index != 0)
                    return;
                gate.Pause();
                paused.SetResult();
            }, pause: gate);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(60)); // a resume before the pause would leave it paused for good
        await Task.Delay(500);
        int whilePaused = Volatile.Read(ref chunksRead);
        gate.Resume();
        (string archive, List<ArchiveError> errors) = await run.WaitAsync(TimeSpan.FromSeconds(30));

        whilePaused.Should().Be(1);
        errors.Should().BeEmpty();
        ReadBack(archive, "big.bin").Should().Equal(data);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Password)]
    public async Task CancelMidFile_ClosesTheSource(string? password)
    {
        string source = Source("big.txt", DeflatableBytes.Create(16 * Chunk, seed: 13));
        using var cancel = new CancellationTokenSource();

        Func<Task> act = async () => await WriteAsync([source], CompressionLevel.Optimal,
            afterChunkRead: (_, index) => { if (index == 3) cancel.Cancel(); }, cancellationToken: cancel.Token, password: password);

        await act.Should().ThrowAsync<OperationCanceledException>();
        using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { /* opens only once Pakko closed it */ }
    }

    private string Source(string name, byte[] data)
    {
        string folder = Path.Combine(_dir, "src-" + Path.GetRandomFileName());
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private async Task<(string Archive, List<ArchiveError> Errors)> WriteAsync( // NOSONAR: S107 - test helper
        string[] sources, CompressionLevel level, Action<string, int>? afterChunkRead = null, int maxThreads = 0,
        ChunkBufferPool? buffers = null, IProgress<ProgressReport>? progress = null, Action<string, int>? beforeChunkDeflate = null,
        string? password = null, PauseGate? pause = null, bool readFilesOpenForWriting = true, CancellationToken cancellationToken = default)
    {
        string archive = Path.Combine(_dir, Path.GetRandomFileName() + ".zip");
        var errors = new List<ArchiveError>();
        var settings = new ParallelSingleArchiveWriter.CompressionSettings(level, password)
        {
            ChunkBytes = Chunk, AfterChunkRead = afterChunkRead, BeforeChunkDeflate = beforeChunkDeflate, MaxThreads = maxThreads, ChunkBuffers = buffers,
            ReadFilesOpenForWriting = readFilesOpenForWriting, Pause = pause,
        };
        long total = 0;
        foreach (string source in sources)
            total += Directory.Exists(source) ? Directory.EnumerateFiles(source).Sum(f => new FileInfo(f).Length) : new FileInfo(source).Length;
        await ParallelSingleArchiveWriter.WriteAsync(
            archive, [.. sources.Order(StringComparer.Ordinal)], settings, total,
            new ParallelSingleArchiveWriter.ReportCallbacks(_ => { }, e => { lock (errors) errors.Add(e); }), progress, cancellationToken);
        return (archive, errors);
    }

    private static uint Crc(byte[] data)
    {
        var acc = new Archiver.Core.IO.Crc32.Accumulator();
        acc.Update(data);
        return acc.Finish();
    }

    // Random but for deflatable bytes where the store probe's eight samples are read.
    private static byte[] DeflatableOnlyWhereSampled(int size, int seed)
    {
        byte[] data = RandomBytes(size, seed);
        byte[] deflatable = DeflatableBytes.Create(ZipStorePredictor.SampleBytes, seed: seed + 1);
        for (int i = 0; i < 8; i++)
            deflatable.CopyTo(data, ZipStorePredictor.SampleOffset(size, 8, i));
        return data;
    }

    private static byte[] RandomBytes(int size, int seed)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] ReadBack(string archive, string name, string? password = null)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        using Stream entry = password is null ? zip.GetEntry(name)!.Open() : zip.GetEntry(name)!.Open(password);
        using var back = new MemoryStream();
        entry.CopyTo(back);
        return back.ToArray();
    }

    // Its first goodBytes read, then every read fails, as a disk read error would.
    private sealed class ReadFailsAfter(byte[] data, int goodBytes) : MemoryStream(data, writable: false)
    {
        public const string Message = "the disk could not be read";

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position >= goodBytes ? throw new IOException(Message) : base.ReadAsync(buffer, cancellationToken);

        public override int Read(Span<byte> buffer) => Position >= goodBytes ? throw new IOException(Message) : base.Read(buffer);

        public override int ReadByte() => Position >= goodBytes ? throw new IOException(Message) : base.ReadByte();
    }

    // Fails every write that would take it past limit bytes, as a full disk would.
    private sealed class WriteFailsPast(int limit) : MemoryStream
    {
        public const string Message = "the disk is full";

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > limit)
                throw new IOException(Message);
            base.Write(buffer, offset, count);
        }

        // MemoryStream hands a span to Stream's own Write, which calls the array overload above.
        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }

    private sealed class Inline(Action<ProgressReport> report) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => report(value);
    }
}
