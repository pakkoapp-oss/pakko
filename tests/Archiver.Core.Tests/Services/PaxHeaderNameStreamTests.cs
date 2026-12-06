using System.Formats.Tar;
using System.Text;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F579: each pax extended header TarWriter writes is renamed to libarchive's
/// <c>&lt;dir&gt;/PaxHeader/&lt;name&gt;</c>, without the process id, with a valid checksum.
/// </summary>
public sealed class PaxHeaderNameStreamTests
{
    private const int Block = 512;

    private static async Task<byte[]> WriteAsync(int chunk, params (string Name, TarEntryType Type, byte[]? Data)[] entries)
    {
        var output = new MemoryStream();
        var renaming = new PaxHeaderNameStream(output);
        var writer = new TarWriter(chunk > 0 ? new ChunkingStream(renaming, chunk) : renaming, TarEntryFormat.Pax, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            foreach ((string name, TarEntryType type, byte[]? data) in entries)
            {
                var entry = new PaxTarEntry(type, name) { ModificationTime = new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero) };
                if (data is not null)
                    entry.DataStream = new MemoryStream(data);
                await renaming.WriteEntryAsync(writer, entry, CancellationToken.None);
            }
        }
        return output.ToArray();
    }

    private static List<string> Headers(byte[] tar)
    {
        var found = new List<string>();
        int at = 0;
        while (at + Block <= tar.Length && tar[at] != 0)
        {
            ReadOnlySpan<byte> header = tar.AsSpan(at, Block);
            ChecksumHolds(header).Should().BeTrue($"the header at {at} has a valid checksum");
            long size = Convert.ToInt64(Encoding.ASCII.GetString(header.Slice(124, 12)).Trim('\0', ' '), 8);
            if (header[156] == (byte)'x')
                found.Add(Encoding.UTF8.GetString(header[..100]).TrimEnd('\0'));
            at += Block + (int)((size + Block - 1) / Block * Block);
        }
        return found;
    }

    private static bool ChecksumHolds(ReadOnlySpan<byte> header)
    {
        int sum = 0;
        for (int i = 0; i < Block; i++)
            sum += i is >= 148 and < 156 ? ' ' : header[i];
        return Convert.ToInt32(Encoding.ASCII.GetString(header.Slice(148, 6)), 8) == sum
            && header[154] == 0 && header[155] == (byte)' ';
    }

    private static async Task<List<string>> ReadNamesAsync(byte[] tar)
    {
        var names = new List<string>();
        await using var reader = new TarReader(new MemoryStream(tar));
        while (await reader.GetNextEntryAsync() is { } entry)
            names.Add(entry.Name);
        return names;
    }

    // --- Happy path ---

    [Fact]
    public async Task EachHeader_IsNamedLikeLibarchive_WithoutTheProcessId()
    {
        byte[] tar = await WriteAsync(0,
            ("a.txt", TarEntryType.RegularFile, [1, 2, 3]),
            ("dir/", TarEntryType.Directory, null),
            ("dir/b.txt", TarEntryType.RegularFile, [4]));

        Headers(tar).Should().Equal("./PaxHeader/a.txt", "./PaxHeader/dir", "dir/PaxHeader/b.txt");
        Encoding.ASCII.GetString(tar).Should().NotContain("PaxHeaders.");
    }

    [Fact]
    public async Task TheEntries_ReadBackUnchanged()
    {
        byte[] tar = await WriteAsync(0, ("a.txt", TarEntryType.RegularFile, [1, 2, 3]), ("dir/", TarEntryType.Directory, null));

        (await ReadNamesAsync(tar)).Should().Equal("a.txt", "dir/");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(511)]
    [InlineData(513)]
    public async Task WritesSplitAnywhere_GiveTheSameBytes(int chunk)
    {
        (string, TarEntryType, byte[]?)[] entries = [("a.txt", TarEntryType.RegularFile, new byte[1000]), ("dir/", TarEntryType.Directory, null)];

        (await WriteAsync(chunk, entries)).Should().Equal(await WriteAsync(0, entries));
    }

    // --- Security & Boundary ---

    [Fact]
    public async Task ALongName_IsCutAtAWholeCharacter_AndTheEntryKeepsItsFullName()
    {
        string name = "folder/" + new string('\u0436', 120) + ".txt";
        byte[] tar = await WriteAsync(0, (name, TarEntryType.RegularFile, [1]));

        string header = Headers(tar).Single();
        Encoding.UTF8.GetByteCount(header).Should().BeLessThanOrEqualTo(100);
        header.Should().StartWith("folder/PaxHeader/").And.NotContain("\uFFFD");
        (await ReadNamesAsync(tar)).Should().Equal(name);
    }

    [Theory]
    [InlineData("a.txt", "./PaxHeader/a.txt")]
    [InlineData("a/b/c.txt", "a/b/PaxHeader/c.txt")]
    [InlineData("a/b/", "a/PaxHeader/b")]
    [InlineData("/", "./PaxHeader/.")]
    public void HeaderName_IsFolderPaxHeaderLastName(string entry, string expected) =>
        PaxHeaderNameStream.HeaderName(entry).Should().Be(expected);

    // --- Misuse & Fool ---

    [Fact]
    public async Task ABlockThatIsNotAPaxHeader_FailsTheWrite()
    {
        var renaming = new PaxHeaderNameStream(new MemoryStream());
        var writer = new TarWriter(renaming, TarEntryFormat.Ustar, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            Func<Task> write = () => renaming.WriteEntryAsync(writer, new UstarTarEntry(TarEntryType.Directory, "a/"), CancellationToken.None);

            await write.Should().ThrowAsync<InvalidDataException>().WithMessage("*a/*");
        }
    }

    // --- Error path ---

    // The 2026-12-06 quiet suite: a cancelled entry left its expectation behind, and the end blocks
    // the writer's dispose wrote were taken for its header, turning the cancellation into a failure.
    [Fact]
    public async Task ACancelledEntry_StaysACancellation_AndTheEndBlocksPassUnchanged()
    {
        var output = new MemoryStream();
        var renaming = new PaxHeaderNameStream(output);
        var writer = new TarWriter(renaming, TarEntryFormat.Pax, leaveOpen: true);
        using var cancelled = new CancellationTokenSource();
        await renaming.WriteEntryAsync(writer, new PaxTarEntry(TarEntryType.Directory, "a/"), CancellationToken.None);
        int written = (int)output.Length;
        await cancelled.CancelAsync();

        Func<Task> write = () => renaming.WriteEntryAsync(writer, new PaxTarEntry(TarEntryType.Directory, "b/"), cancelled.Token);
        await write.Should().ThrowAsync<OperationCanceledException>();
        Func<Task> dispose = async () => await writer.DisposeAsync();

        await dispose.Should().NotThrowAsync();
        output.ToArray().Should().HaveCount(written + 2 * Block);
        output.ToArray()[written..].Should().OnlyContain(b => b == 0);
        (await ReadNamesAsync(output.ToArray())).Should().Equal("a/");
    }

    [Fact]
    public void NothingExpected_PassesBytesThrough()
    {
        var output = new MemoryStream();
        var renaming = new PaxHeaderNameStream(output);

        renaming.Write([1, 2, 3]);

        output.ToArray().Should().Equal(1, 2, 3);
    }

    // Splits each write into pieces of a fixed size, as a writer might.
    private sealed class ChunkingStream(Stream inner, int chunk) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            for (int at = 0; at < count; at += chunk)
                inner.Write(buffer, offset + at, Math.Min(chunk, count - at));
        }
    }
}
