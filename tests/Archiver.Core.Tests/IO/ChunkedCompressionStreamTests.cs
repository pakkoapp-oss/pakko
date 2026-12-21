using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

/// <summary>
/// T-F579: fixed chunks, each an independent gzip member or zstd frame, compressed on the thread pool
/// and written in order by one writer. The chunk size is the codec's, never the window's, so the bytes
/// do not depend on how many threads compress them.
/// </summary>
public sealed class ChunkedCompressionStreamTests
{
    private static byte[] Data(int length, int seed = 1)
    {
        var random = new Random(seed);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)(random.Next(32) + (i % 251 == 0 ? random.Next(200) : 0));
        return data;
    }

    private static async Task<byte[]> CompressAsync(
        byte[] data, ChunkCodec codec, int level, int window, int writeSize, CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        await using (var chunked = ChunkedCompressionStream.Create(output, codec, level, window))
        {
            for (int at = 0; at < data.Length; at += writeSize)
                await chunked.WriteAsync(data.AsMemory(at, Math.Min(writeSize, data.Length - at)), cancellationToken);
            await chunked.CompleteAsync(cancellationToken);
        }
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] compressed, ChunkCodec codec)
    {
        using var input = new MemoryStream(compressed);
        using Stream reader = codec == ChunkCodec.Gzip ? new GZipStream(input, CompressionMode.Decompress) : new ZstandardStream(input, CompressionMode.Decompress);
        using var result = new MemoryStream();
        reader.CopyTo(result);
        return result.ToArray();
    }

    // A fake coder: the chunk's bytes, prefixed by its length, so the tests see each chunk.
    private static int Framed(ReadOnlyMemory<byte> chunk, Memory<byte> output)
    {
        BitConverter.TryWriteBytes(output.Span, chunk.Length);
        chunk.Span.CopyTo(output.Span[4..]);
        return 4 + chunk.Length;
    }

    // The room Framed needs for a chunk of chunkBytes.
    private static int FramedBound(int chunkBytes) => 4 + chunkBytes;

    // A coder's worker is synchronous: it blocks for the time given, on an event nothing sets.
    private static void Busy(int milliseconds)
    {
        using var never = new ManualResetEventSlim();
        never.Wait(milliseconds);
    }

    private static List<int> ChunkLengths(byte[] framed)
    {
        var lengths = new List<int>();
        for (int at = 0; at < framed.Length; at += 4 + lengths[^1])
            lengths.Add(BitConverter.ToInt32(framed, at));
        return lengths;
    }

    // --- Happy path ---

    // T-F600: a gzip chunk that does not compress is written at level 0, by T-F592's rule on its own
    // bytes; zlib would come to stored blocks too, after searching every one for matches.
    [Fact]
    public void AGzipChunkThatDoesNotCompress_IsWrittenAtLevelZero()
    {
        byte[] random = new byte[ChunkedCompressionStream.ChunkBytes(ChunkCodec.Gzip)];
        new Random(600).NextBytes(random);

        ChunkedCompressionStream.LevelFor(ChunkCodec.Gzip, 4, random).Should().Be(0);
        ChunkedCompressionStream.LevelFor(ChunkCodec.Gzip, 4, Data(random.Length)).Should().Be(4);
        ChunkedCompressionStream.LevelFor(ChunkCodec.Gzip, 4, random.AsMemory(0, 1 << 20)).Should().Be(4, "a chunk of 1 MiB or less is not probed, as a ZIP entry");
    }

    // The user (2026-12-18): Best always compresses, in every format .NET writes: a chunk at the
    // codec's Smallest level is never sampled, so duplicates inside a chunk still shrink.
    [Fact]
    public void AChunkAtBest_IsCompressedAtBest_EvenWhenItDoesNotCompress()
    {
        foreach ((ChunkCodec codec, LevelCodec levelCodec) in new[] { (ChunkCodec.Gzip, LevelCodec.Deflate), (ChunkCodec.Zstandard, LevelCodec.Zstandard) })
        {
            byte[] random = new byte[ChunkedCompressionStream.ChunkBytes(codec)];
            new Random(600).NextBytes(random);
            int best = CompressionLevels.Level(levelCodec, CompressionLevel.SmallestSize);

            ChunkedCompressionStream.LevelFor(codec, best, random).Should().Be(best, codec.ToString());
        }
    }

    // T-F600: Zstandard has no stored level; at 19 it spent 340 CPU seconds on 512 MiB of random
    // bytes, at 1 it passes them through as raw blocks in 1.6.
    [Fact]
    public void AZstandardChunkThatDoesNotCompress_IsWrittenAtLevelOne()
    {
        byte[] random = new byte[ChunkedCompressionStream.ChunkBytes(ChunkCodec.Zstandard)];
        new Random(600).NextBytes(random);

        ChunkedCompressionStream.LevelFor(ChunkCodec.Zstandard, 9, random).Should().Be(1);
        ChunkedCompressionStream.LevelFor(ChunkCodec.Zstandard, 3, random).Should().Be(1);
        ChunkedCompressionStream.LevelFor(ChunkCodec.Zstandard, 19, Data(random.Length)).Should().Be(19);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 19)]
    public async Task ChunksStoredAndCompressed_ReadBackExactly_AndDoNotDependOnTheWindow(bool zstd, int level)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        int chunk = ChunkedCompressionStream.ChunkBytes(codec);
        byte[] random = new byte[2 * chunk];
        new Random(600).NextBytes(random);
        byte[] data = [.. Data(chunk + 777), .. random, .. Data(chunk / 2, seed: 2)];

        byte[] one = await CompressAsync(data, codec, level, window: 1, writeSize: 65536);
        byte[] eight = await CompressAsync(data, codec, level, window: 8, writeSize: 1 << 20);

        eight.Should().Equal(one);
        Decompress(one, codec).Should().Equal(data);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, 9)]
    [InlineData(true, 2)]
    [InlineData(true, 19)]
    public async Task RoundTrip_ManyChunks_ReadsBackExactly(bool zstd, int level)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        byte[] data = Data(2 * ChunkedCompressionStream.ChunkBytes(codec) + 12345);

        byte[] compressed = await CompressAsync(data, codec, level, window: 4, writeSize: 100_000);

        Decompress(compressed, codec).Should().Equal(data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBytes_DoNotDependOnTheWindowOrTheWriteSizes(bool zstd)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        byte[] data = Data(3 * ChunkedCompressionStream.ChunkBytes(codec) + 777);

        byte[] one = await CompressAsync(data, codec, 4, window: 1, writeSize: data.Length);
        byte[] twelve = await CompressAsync(data, codec, 4, window: 12, writeSize: 4099);

        twelve.Should().Equal(one);
    }

    // T-F644: a chunk is fed to its coder in slices, to see a cancel between them; the bytes are those of one write.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 9)]
    [InlineData(true, 3)]
    [InlineData(true, 19)]
    public async Task AChunk_IsTheSameAsItsBytesWrittenToTheCoderAtOnce(bool zstd, int level)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        byte[] data = Data(3 * 1024 * 1024 + 123);

        byte[] chunked = await CompressAsync(data, codec, level, window: 1, writeSize: data.Length);

        // The level the chunk is written at: T-F600 may store one that does not compress at the level asked.
        int written = ChunkedCompressionStream.LevelFor(codec, level, data);
        using var expected = new MemoryStream();
        using (Stream coder = zstd
            ? new ZstandardStream(expected, new ZstandardCompressionOptions { Quality = written, AppendChecksum = true }, leaveOpen: true)
            : new GZipStream(expected, new ZLibCompressionOptions { CompressionLevel = written }, leaveOpen: true))
        {
            coder.Write(data);
        }
        chunked.Should().Equal(expected.ToArray());
    }

    [Fact]
    public async Task Chunks_AreCutAtFixedOffsets_WhateverTheWrites()
    {
        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 10, window: 3, FramedBound(10), Framed))
        {
            foreach (int size in new[] { 3, 9, 1, 15, 2 })
                await chunked.WriteAsync(new byte[size]);
            await chunked.CompleteAsync(CancellationToken.None);
        }

        ChunkLengths(output.ToArray()).Should().Equal(10, 10, 10);
    }

    [Fact]
    public async Task Flush_DoesNotCutAChunk()
    {
        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 10, window: 2, FramedBound(10), Framed))
        {
            await chunked.WriteAsync(new byte[4]);
            await chunked.FlushAsync();
            chunked.Flush();
            await chunked.WriteAsync(new byte[8]);
            await chunked.CompleteAsync(CancellationToken.None);
        }

        ChunkLengths(output.ToArray()).Should().Equal(10, 2);
    }

    // gzip(1) and 7-Zip refuse an empty file as a gzip; an empty input is still one member or frame.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyInput_IsOneEmptyMemberOrFrame(bool zstd)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        byte[] compressed = await CompressAsync([], codec, 4, window: 2, writeSize: 1);

        compressed.Should().NotBeEmpty();
        Decompress(compressed, codec).Should().BeEmpty();
    }

    // T-F413: no time and no name in a member's header; the time would be the archiving's.
    [Fact]
    public async Task GzipMembers_CarryNoTimeAndNoName()
    {
        byte[] compressed = await CompressAsync(Data(1000), ChunkCodec.Gzip, 4, window: 1, writeSize: 1000);

        compressed[..3].Should().Equal(0x1F, 0x8B, 8);
        compressed[3].Should().Be(0, "FLG: no FNAME, no FCOMMENT, no FEXTRA");
        compressed[4..8].Should().Equal(0, 0, 0, 0);
    }

    [Fact]
    public async Task ZstandardFrames_CarryAChecksum()
    {
        byte[] compressed = await CompressAsync(Data(1000), ChunkCodec.Zstandard, 4, window: 1, writeSize: 1000);

        compressed[..4].Should().Equal(0x28, 0xB5, 0x2F, 0xFD);
        (compressed[4] & 0x04).Should().Be(4, "Content_Checksum_flag");
    }

    // --- Security & Boundary ---

    // The window bounds the memory: never more chunks compressing at once than it allows.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ChunksInFlight_NeverExceedTheWindow(int window)
    {
        int inFlight = 0, most = 0;
        Lock gate = new();
        int Slow(ReadOnlyMemory<byte> chunk, Memory<byte> output)
        {
            lock (gate)
                most = Math.Max(most, ++inFlight);
            Busy(20); // a worker that takes time, so several overlap
            lock (gate)
                inFlight--;
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 4, window, FramedBound(4), Slow))
        {
            for (int i = 0; i < 20; i++)
                await chunked.WriteAsync(new byte[4]);
            await chunked.CompleteAsync(CancellationToken.None);
        }

        most.Should().BeLessThanOrEqualTo(window);
        ChunkLengths(output.ToArray()).Should().HaveCount(20);
    }

    [Fact]
    public async Task Chunks_AreWrittenInOrder_WhenALaterOneFinishesFirst()
    {
        int FirstSlow(ReadOnlyMemory<byte> chunk, Memory<byte> output)
        {
            if (chunk.Span[0] == 0)
                Busy(100); // the first chunk ends last
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 4, FramedBound(1), FirstSlow))
        {
            for (byte i = 0; i < 4; i++)
                await chunked.WriteAsync(new[] { i });
            await chunked.CompleteAsync(CancellationToken.None);
        }

        byte[] written = output.ToArray();
        Enumerable.Range(0, 4).Select(i => written[i * 5 + 4]).Should().Equal(0, 1, 2, 3);
    }

    // T-F623: the stream keeps its own buffers, a window's worth and the chunk being filled, reused
    // chunk after chunk: memory follows the window, not the input, and leaves no garbage per chunk.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Buffers_AreAWindowsWorth_ReusedOverManyChunks(int window)
    {
        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 4, window, FramedBound(4), Framed);
        for (int i = 0; i < 64; i++)
            await chunked.WriteAsync(new byte[4]);
        await chunked.CompleteAsync(CancellationToken.None);

        chunked.BuffersMade.Should().BeLessThanOrEqualTo(2 * window + 1, "window inputs and outputs in flight, and the chunk being filled");
        ChunkLengths(output.ToArray()).Should().HaveCount(64);
    }

    // T-F630: disposed, the stream holds nothing for the garbage collector to find later: the second
    // archive of a window took its memory on top of the first one's.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Disposed_ItsBuffersAreFreedAtOnce(bool completed, bool asynchronously)
    {
        ReadOnlyMemory<byte> seenInput = default;
        Memory<byte> seenOutput = default;
        int Keep(ReadOnlyMemory<byte> chunk, Memory<byte> output)
        {
            seenInput = chunk;
            seenOutput = output;
            return Framed(chunk, output);
        }
        using var written = new MemoryStream();
        var chunked = new ChunkedCompressionStream(written, chunkBytes: 4, window: 1, FramedBound(4), Keep);
        await chunked.WriteAsync(new byte[12]);
        if (completed)
            await chunked.CompleteAsync(CancellationToken.None);
        seenOutput.Length.Should().Be(FramedBound(4), "a chunk was compressed");

        if (asynchronously)
            await chunked.DisposeAsync();
        else
            chunked.Dispose();

        Action readInput = () => _ = seenInput.Span.Length;
        Action readOutput = () => _ = seenOutput.Span.Length;
        readInput.Should().Throw<ObjectDisposedException>();
        readOutput.Should().Throw<ObjectDisposedException>();
    }

    // Real coders write into the stream's own buffer, sized to the codec's bound: a chunk that does
    // not compress, the worst case, fits it.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 9)]
    [InlineData(true, 1)]
    [InlineData(true, 19)]
    public async Task AChunkThatDoesNotCompress_FitsTheOutputBound(bool zstd, int level)
    {
        ChunkCodec codec = zstd ? ChunkCodec.Zstandard : ChunkCodec.Gzip;
        byte[] random = new byte[ChunkedCompressionStream.ChunkBytes(codec) + 1000];
        new Random(623).NextBytes(random);

        byte[] compressed = await CompressAsync(random, codec, level, window: 2, writeSize: 1 << 20);

        Decompress(compressed, codec).Should().Equal(random);
    }

    // --- Misuse & Fool ---

    [Fact]
    public async Task AWriteAfterComplete_IsRefused()
    {
        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 4, window: 1, FramedBound(4), Framed);
        await chunked.CompleteAsync(CancellationToken.None);

        Func<Task> write = async () => await chunked.WriteAsync(new byte[1]);

        await write.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void TheStream_CannotBeReadOrSought()
    {
        using var chunked = new ChunkedCompressionStream(Stream.Null, chunkBytes: 4, window: 1, FramedBound(4), Framed);

        chunked.CanRead.Should().BeFalse();
        chunked.CanSeek.Should().BeFalse();
        chunked.CanWrite.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AWindowBelowOne_IsRefused(int window)
    {
        Action create = () => _ = new ChunkedCompressionStream(Stream.Null, chunkBytes: 4, window, FramedBound(4), Framed);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    // --- Error path ---

    // T-F644: a chunk's coder ran its 4 or 16 MiB to the end after a cancel, and the stream's disposal waited for it:
    // over a second on a slow machine. Zstandard at its top level takes seconds over one chunk; a slice, a fraction.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedWhileAChunkCompresses_StopsWithinIt(bool asynchronously)
    {
        int best = CompressionLevels.Level(LevelCodec.Zstandard, CompressionLevel.SmallestSize);
        byte[] data = Data(ChunkedCompressionStream.ChunkBytes(ChunkCodec.Zstandard));
        using var output = new MemoryStream();
        var chunked = ChunkedCompressionStream.Create(output, ChunkCodec.Zstandard, best, window: 1);
        await chunked.WriteAsync(data); // a full chunk: its coder starts
        await Task.Delay(200);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (asynchronously)
            await chunked.DisposeAsync();
        else
            chunked.Dispose();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AWorkersFailure_SurfacesAndNothingFollowsIt()
    {
        int FailsOnSecond(ReadOnlyMemory<byte> chunk, Memory<byte> output) =>
            chunk.Span[0] == 1 ? throw new IOException("the coder failed") : Framed(chunk, output);

        using var output = new MemoryStream();
        Func<Task> run = async () =>
        {
            await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 2, FramedBound(1), FailsOnSecond);
            for (byte i = 0; i < 6; i++)
                await chunked.WriteAsync(new[] { i });
            await chunked.CompleteAsync(CancellationToken.None);
        };

        await run.Should().ThrowAsync<IOException>().WithMessage("the coder failed");
        ChunkLengths(output.ToArray()).Should().Equal(1);
    }

    [Fact]
    public async Task DisposedWithoutComplete_WritesNoLastChunk_AndWaitsForItsWorkers()
    {
        int running = 0;
        int Counted(ReadOnlyMemory<byte> chunk, Memory<byte> output)
        {
            Interlocked.Increment(ref running);
            Busy(30); // still running when the stream is disposed
            Interlocked.Decrement(ref running);
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 2, window: 4, FramedBound(2), Counted))
        {
            for (int i = 0; i < 3; i++)
                await chunked.WriteAsync(new byte[2]);
            await chunked.WriteAsync(new byte[1]);
        }

        Volatile.Read(ref running).Should().Be(0);
        output.Length.Should().Be(0, "an abandoned stream writes nothing more, not even the chunks still in flight");
    }

    // T-F624: a compressor that runs outside the process (the helper's bzip2) is awaited, not run on a
    // pool thread; the order is still the input's when a later chunk finishes first.
    [Fact]
    public async Task AnAsyncCompressor_ChunksAreWrittenInOrder_WhenALaterOneFinishesFirst()
    {
        var lastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> FirstWaitsForLast(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            if (chunk.Span[0] == 0)
                await lastDone.Task.WaitAsync(cancellationToken);
            int written = Framed(chunk, output);
            if (chunk.Span[0] == 3)
                lastDone.SetResult();
            return written;
        }

        using var output = new MemoryStream();
        await using (var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 4, FramedBound(1), FirstWaitsForLast))
        {
            for (byte i = 0; i < 4; i++)
                await chunked.WriteAsync(new[] { i });
            await chunked.CompleteAsync(CancellationToken.None);
        }

        byte[] written = output.ToArray();
        Enumerable.Range(0, 4).Select(i => written[i * 5 + 4]).Should().Equal(0, 1, 2, 3);
    }

    // T-F624: a helper run takes seconds; a stream abandoned (cancelled, failed) stops every chunk in
    // flight instead of waiting for them, so no helper outlives the archive it was writing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposed_CancelsTheChunksInFlight(bool synchronously)
    {
        int started = 0, cancelled = 0;
        async Task<int> Endless(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 3, FramedBound(1), Endless);
        for (byte i = 0; i < 3; i++)
            await chunked.WriteAsync(new[] { i });
        while (Volatile.Read(ref started) < 3)
            await Task.Yield();

        Task dispose = synchronously ? Task.Run(chunked.Dispose) : chunked.DisposeAsync().AsTask();
        await dispose.WaitAsync(TimeSpan.FromSeconds(30));

        Volatile.Read(ref cancelled).Should().Be(3);
        output.Length.Should().Be(0);
    }

    [Fact]
    public async Task AChunksFailure_CancelsTheOthersInFlight()
    {
        int started = 0, cancelled = 0;
        async Task<int> SecondFails(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            if (chunk.Span[0] == 0)
                throw new IOException("the helper failed");
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        Func<Task> run = async () =>
        {
            await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 3, FramedBound(1), SecondFails);
            for (byte i = 0; i < 3; i++)
                await chunked.WriteAsync(new[] { i });
            while (Volatile.Read(ref started) < 3)
                await Task.Yield();
            for (byte i = 3; i < 6; i++)
                await chunked.WriteAsync(new[] { i });
            await chunked.CompleteAsync(CancellationToken.None);
        };

        await run.Should().ThrowAsync<IOException>().WithMessage("the helper failed");
        Volatile.Read(ref cancelled).Should().Be(2, "the chunks behind the failed one are stopped, not awaited");
        output.Length.Should().Be(0);
    }

    // T-F624 review: a cancel while the window is full stops the chunks in flight there and then, not when
    // the stream is disposed; a write after it (TarWriter's end blocks as it is disposed) fails at once,
    // waiting for no chunk and starting none, with the cancel and not another error.
    [Fact]
    public async Task ACancelledWrite_StopsTheChunksInFlight_AndLaterWritesFailAtOnce()
    {
        int started = 0, cancelled = 0;
        async Task<int> Endless(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 3, FramedBound(1), Endless);
        for (byte i = 0; i < 3; i++)
            await chunked.WriteAsync(new[] { i });
        while (Volatile.Read(ref started) < 3)
            await Task.Yield();
        using var cancel = new CancellationTokenSource();
        Task blocked = chunked.WriteAsync(new byte[] { 3 }, cancel.Token).AsTask();
        await cancel.CancelAsync();
        await ((Func<Task>)(() => blocked)).Should().ThrowAsync<OperationCanceledException>();

        await Task.Run(async () => { while (Volatile.Read(ref cancelled) < 3) await Task.Delay(10); }).WaitAsync(TimeSpan.FromSeconds(30));
        Func<Task> later = () => chunked.WriteAsync(new byte[1024]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await later.Should().ThrowAsync<OperationCanceledException>();
        Volatile.Read(ref started).Should().Be(3, "nothing starts after the cancel");
    }

    // A write that comes already cancelled (a cancel the stream did not see, while a source was read) stops
    // the chunks in flight just as one cancelled while it waits.
    [Fact]
    public async Task AWriteCancelledBeforeItStarts_StopsTheChunksInFlight()
    {
        int started = 0, cancelled = 0;
        async Task<int> Endless(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 3, FramedBound(1), Endless);
        for (byte i = 0; i < 3; i++)
            await chunked.WriteAsync(new[] { i });
        while (Volatile.Read(ref started) < 3)
            await Task.Yield();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        Func<Task> early = () => chunked.WriteAsync(new byte[] { 3 }, cancel.Token).AsTask();
        await early.Should().ThrowAsync<OperationCanceledException>();

        await Task.Run(async () => { while (Volatile.Read(ref cancelled) < 3) await Task.Delay(10); }).WaitAsync(TimeSpan.FromSeconds(30));
        Func<Task> later = () => chunked.WriteAsync(new byte[1024]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await later.Should().ThrowAsync<OperationCanceledException>();
        Volatile.Read(ref started).Should().Be(3, "nothing starts after the cancel");
    }

    // A chunk's failure, once a write sees it, stops the chunks still in flight there and then, not when
    // the stream is disposed, and is kept: a later write or the completion rethrows it at once.
    [Fact]
    public async Task AFailedChunk_StopsTheOthersAtOnce_AndIsRethrownByLaterWrites()
    {
        int started = 0, cancelled = 0;
        async Task<int> FirstFails(ReadOnlyMemory<byte> chunk, Memory<byte> output, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            if (chunk.Span[0] == 0)
                throw new IOException("the helper failed");
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return Framed(chunk, output);
        }

        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 1, window: 2, FramedBound(1), FirstFails);
        for (byte i = 0; i < 2; i++)
            await chunked.WriteAsync(new[] { i });
        while (Volatile.Read(ref started) < 2)
            await Task.Yield();
        Func<Task> third = () => chunked.WriteAsync(new byte[] { 2 }).AsTask();
        await third.Should().ThrowAsync<IOException>().WithMessage("the helper failed");
        await Task.Run(async () => { while (Volatile.Read(ref cancelled) < 1) await Task.Delay(10); }).WaitAsync(TimeSpan.FromSeconds(30));

        Func<Task> again = () => chunked.WriteAsync(new byte[1024]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await again.Should().ThrowAsync<IOException>().WithMessage("the helper failed");
        Func<Task> complete = () => chunked.CompleteAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await complete.Should().ThrowAsync<IOException>().WithMessage("the helper failed");
        Volatile.Read(ref started).Should().Be(2, "nothing starts after the failure");
    }

    [Fact]
    public async Task Cancellation_StopsTheWrites()
    {
        using var cancellation = new CancellationTokenSource();
        using var output = new MemoryStream();
        await using var chunked = new ChunkedCompressionStream(output, chunkBytes: 2, window: 1, FramedBound(2), Framed);
        await chunked.WriteAsync(new byte[1], cancellation.Token);
        await cancellation.CancelAsync();

        Func<Task> write = async () => await chunked.WriteAsync(new byte[4], cancellation.Token);

        await write.Should().ThrowAsync<OperationCanceledException>();
    }

    // Disk full: the output's own failure reaches the caller.
    [Fact]
    public async Task AnOutputThatFails_Surfaces()
    {
        await using var chunked = new ChunkedCompressionStream(new FailingStream(), chunkBytes: 2, window: 1, FramedBound(2), Framed);

        Func<Task> run = async () =>
        {
            await chunked.WriteAsync(new byte[6]);
            await chunked.CompleteAsync(CancellationToken.None);
        };

        await run.Should().ThrowAsync<IOException>().WithMessage("There is not enough space on the disk.");
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { /* nothing buffered */ }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("There is not enough space on the disk.");
    }
}
