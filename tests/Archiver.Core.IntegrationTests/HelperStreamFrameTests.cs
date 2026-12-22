using System.Buffers.Binary;
using System.IO.Compression;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F616: the archive helper's S frame, raw's one entry as length-prefixed chunks of a total nobody
/// knows beforehand, on the real helper in its sandbox. Raw gzip, which .NET reads back, stands for the
/// raw xz Pakko wraps into a 7z; every frame the helper must refuse fails the creation as a frame
/// error (-8) or a short input (-9).
/// </summary>
[Collection("TarSandbox")]
public sealed class HelperStreamFrameTests : IDisposable
{
    private const int HelperBufferBytes = 1 << 16;
    private static readonly string[] RawGzip = ["--format", "raw", "--filter", "gzip"];

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // --- Happy path ---

    [HelperWriterFact("raw", "gzip")]
    public async Task Stream_ChunksOfAnySize_BecomeOneEntry_InOrder()
    {
        byte[] first = "hello\n"u8.ToArray();
        byte[] full = Random(HelperBufferBytes);
        byte[] last = [0x42];

        (string? failure, string archive) = await CreateAsync(RawGzip, Head('S', "data"), Chunk(first), Chunk(full), Chunk(last), Chunk([]), [(byte)'Z']);

        failure.Should().BeNull();
        Inflate(archive).Should().Equal([.. first, .. full, .. last]);
    }

    // Boundary: a stream with no chunk at all is an empty entry.
    [HelperWriterFact("raw", "gzip")]
    public async Task Stream_WithNoChunk_IsAnEmptyEntry()
    {
        (string? failure, string archive) = await CreateAsync(RawGzip, Head('S', "data"), Chunk([]), [(byte)'Z']);

        failure.Should().BeNull();
        Inflate(archive).Should().BeEmpty();
    }

    // --- Misuse: what the helper refuses ---

    [HelperWriterFact("raw", "gzip")]
    public async Task Stream_ChunkLongerThanTheHelpersBuffer_IsRefused()
    {
        byte[] tooLong = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tooLong, HelperBufferBytes + 1);

        (string? failure, _) = await CreateAsync(RawGzip, Head('S', "data"), tooLong, new byte[HelperBufferBytes + 1], Chunk([]), [(byte)'Z']);

        failure.Should().EndWith("(-8)");
    }

    [HelperWriterFact("7zip")]
    public async Task Stream_IntoAFormatOtherThanRaw_IsRefused()
    {
        (string? failure, _) = await CreateAsync(["--format", "7zip"], Head('S', "data"), Chunk("x"u8.ToArray()), Chunk([]), [(byte)'Z']);

        failure.Should().EndWith("(-8)");
    }

    [HelperWriterFact("raw", "gzip")]
    public async Task Stream_AfterAFileFrame_IsRefused()
    {
        byte[] file = [.. HelperWriter.Header("a", DateTime.UnixEpoch, 1), 0x41];

        (string? failure, _) = await CreateAsync(RawGzip, file, Head('S', "data"), Chunk([]), [(byte)'Z']);

        failure.Should().EndWith("(-8)");
    }

    [HelperWriterTheory("raw", "gzip")]
    [InlineData("a second stream")]
    [InlineData("a file")]
    [InlineData("a folder")]
    public async Task AnythingButTheEnd_AfterAStream_IsRefused(string after)
    {
        byte[] next = after switch
        {
            "a second stream" => [.. Head('S', "more"), .. Chunk([])],
            "a file" => [.. HelperWriter.Header("a", DateTime.UnixEpoch, 1), 0x41],
            _ => HelperWriter.Header("d", DateTime.UnixEpoch, null),
        };

        (string? failure, _) = await CreateAsync(RawGzip, Head('S', "data"), Chunk("x"u8.ToArray()), Chunk([]), next, [(byte)'Z']);

        failure.Should().EndWith("(-8)", "{0} after the stream", after);
    }

    // --- Error path: a feed cut short is never a whole archive ---

    [HelperWriterTheory("raw", "gzip")]
    [InlineData("inside a chunk")]
    [InlineData("before the end chunk")]
    [InlineData("before the end frame")]
    public async Task Stream_CutShort_Fails(string where)
    {
        byte[] chunk = Chunk(Random(1000));
        byte[][] frames = where switch
        {
            "inside a chunk" => [Head('S', "data"), chunk[..500]],
            "before the end chunk" => [Head('S', "data"), chunk],
            _ => [Head('S', "data"), chunk, Chunk([])],
        };

        (string? failure, _) = await CreateAsync(RawGzip, frames);

        failure.Should().EndWith("(-9)", "the feed was cut {0}", where);
    }

    // --- Harness ---

    private static byte[] Random(int length)
    {
        byte[] data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    // An S frame's head: an F frame's without the size.
    private static byte[] Head(char kind, string name)
    {
        byte[] directory = HelperWriter.Header(name, DateTime.UnixEpoch, null);
        directory[0] = (byte)kind;
        return directory;
    }

    private static byte[] Chunk(byte[] data)
    {
        byte[] chunk = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)data.Length);
        data.CopyTo(chunk, 4);
        return chunk;
    }

    private static byte[] Inflate(string archive)
    {
        using var file = new FileStream(archive, FileMode.Open, FileAccess.Read);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var copy = new MemoryStream();
        gzip.CopyTo(copy);
        return copy.ToArray();
    }

    private async Task<(string? Failure, string Archive)> CreateAsync(string[] arguments, params byte[][] frames)
    {
        string archive = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".out");
        string? failure = await HelperWriter.CreateAsync(ArchiveHelperBuild.ExePath, arguments, (archive, null), MemoryBudget.Writer(MemoryBudget.DefaultCreation), async (pipe, ct) =>
        {
            try
            {
                foreach (byte[] frame in frames)
                    await pipe.WriteAsync(frame, ct);
                await pipe.FlushAsync(ct);
            }
            catch (IOException)
            {
                /* the helper refused and stopped reading: its "F" line says why */
            }
        }, CancellationToken.None);
        return (failure, archive);
    }
}
