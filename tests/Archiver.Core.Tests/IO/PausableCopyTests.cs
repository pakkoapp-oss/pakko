using Archiver.Core.IO;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F600: the one block-copy loop. Its limit is what keeps a byte past a Stored entry's promised size
// out of the archive (T-F357): the caller then sees the rest still in the source.
public sealed class PausableCopyTests
{
    private static byte[] Bytes(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)i)];

    [Fact]
    public async Task CopyBlocks_StopsAtTheLimit_AndLeavesTheRestUnread()
    {
        using var source = new MemoryStream(Bytes(100));
        using var destination = new MemoryStream();

        long copied = await PausableCopy.CopyBlocksAsync(source, destination, new byte[16], 40, new CopyHooks(null), CancellationToken.None);

        copied.Should().Be(40);
        destination.ToArray().Should().Equal(Bytes(40));
        source.Position.Should().Be(40, "a byte past the limit is the caller's to find");
    }

    [Fact]
    public async Task CopyBlocks_ASourceShorterThanTheLimit_StopsAtItsEnd()
    {
        using var source = new MemoryStream(Bytes(30));
        using var destination = new MemoryStream();

        long copied = await PausableCopy.CopyBlocksAsync(source, destination, new byte[16], long.MaxValue, new CopyHooks(null), CancellationToken.None);

        copied.Should().Be(30);
        destination.ToArray().Should().Equal(Bytes(30));
    }

    [Fact]
    public async Task CopyBlocks_EachBlockIsInspectedBeforeItIsWritten_AndReportedAfter()
    {
        using var source = new MemoryStream(Bytes(40));
        using var destination = new MemoryStream();
        var events = new List<string>();

        await PausableCopy.CopyBlocksAsync(source, destination, new byte[16], long.MaxValue, new CopyHooks(
            null,
            bytes => events.Add($"inspect {bytes.Length} at {destination.Length}"),
            n => events.Add($"copied {n} at {destination.Length}")), CancellationToken.None);

        events.Should().Equal(
            "inspect 16 at 0", "copied 16 at 16",
            "inspect 16 at 16", "copied 16 at 32",
            "inspect 8 at 32", "copied 8 at 40");
    }
}
