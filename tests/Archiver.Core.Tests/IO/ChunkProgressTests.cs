using System.IO.Compression;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F647: a chunked creation's progress is what its workers compressed, not what was read into its window.
public sealed class ChunkProgressTests
{
    private long _done;

    private ChunkProgress Progress(PauseGate? pause = null) => new(pause, (more, _) =>
    {
        more.Should().BePositive();
        _done += more;
    });

    [Fact]
    public void BytesReadAndTaken_AreNotDone()
    {
        ChunkProgress progress = Progress();

        progress.Read(1000, "a");
        progress.Taken(1000);

        _done.Should().Be(0);
    }

    // 1 KB files take 2.5 KB of tar each: half of the tar compressed is half of the files.
    [Fact]
    public void TarsOwnBytes_CarryTheBarNeitherAheadNorBehind()
    {
        ChunkProgress progress = Progress();
        progress.Read(1000, "a");
        progress.Taken(2500);

        progress.Compressed(1250);
        _done.Should().Be(500);

        progress.Compressed(1250);
        _done.Should().Be(1000);
    }

    [Fact]
    public void MoreReadWithoutMoreCompressed_NeverMovesBack()
    {
        ChunkProgress progress = Progress();
        progress.Read(1000, "a");
        progress.Taken(1000);
        progress.Compressed(600);

        progress.Taken(9000);
        progress.Compressed(10);

        _done.Should().Be(600);
    }

    [Fact]
    public void WhilePaused_NothingIsReported_AndTheNextBytesShowAll()
    {
        var pause = new PauseGate();
        ChunkProgress progress = Progress(pause);
        progress.Read(1000, "a");
        progress.Taken(1000);

        pause.Pause();
        progress.Compressed(400);
        _done.Should().Be(0);

        pause.Resume();
        progress.Compressed(100);
        _done.Should().Be(500);
    }

    [Theory]
    [InlineData(nameof(ChunkCodec.Gzip))]
    [InlineData(nameof(ChunkCodec.Zstandard))]
    public async Task AStreamOfChunks_CountsEachSliceOnce(string codecName)
    {
        ChunkCodec codec = Enum.Parse<ChunkCodec>(codecName);
        byte[] data = new byte[ChunkedCompressionStream.ChunkBytes(codec) + 300_000];
        ChunkProgress progress = Progress();
        await using var chunked = ChunkedCompressionStream.Create(Stream.Null, codec, level: 1, window: 2, progress);

        progress.Read(data.Length, "a");
        await chunked.WriteAsync(data);
        await chunked.CompleteAsync(CancellationToken.None);

        _done.Should().Be(data.Length);
    }
}
