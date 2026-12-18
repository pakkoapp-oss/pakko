using System.Buffers.Binary;
using System.Text;
using Archiver.Core.IO;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

/// <summary>
/// T-F616: the 7z headers Pakko writes around the helper's LZMA2, against 7zFormat.txt and
/// libarchive's make_header (docs/DECISIONS.md, "T-F616"); 7za and tar.exe read real archives in
/// the integration tests.
/// </summary>
public sealed class SevenZipHeaderWriterTests : IDisposable
{
    private static readonly DateTime Time = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    private readonly string _folder = Directory.CreateTempSubdirectory("7zheader-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // --- Happy path ---

    [Theory]
    [InlineData(0UL, new byte[] { 0x00 })]
    [InlineData(0x7FUL, new byte[] { 0x7F })]
    [InlineData(0x80UL, new byte[] { 0x80, 0x80 })]
    [InlineData(0x3FFFUL, new byte[] { 0xBF, 0xFF })]
    [InlineData(0x4000UL, new byte[] { 0xC0, 0x00, 0x40 })]
    [InlineData(0x1234_5678UL, new byte[] { 0xF0, 0x78, 0x56, 0x34, 0x12 })]
    [InlineData((1UL << 56) - 1, new byte[] { 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(ulong.MaxValue, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })]
    public void Number_IsEncodedAs7zFormatSays(ulong value, byte[] expected)
    {
        Span<byte> into = stackalloc byte[9];

        int length = SevenZipHeaderWriter.EncodeNumber(value, into);

        into[..length].ToArray().Should().Equal(expected);
    }

    [Fact]
    public void SignatureHeader_CarriesItsCrc_AndTheNextHeader()
    {
        byte[] header = SevenZipHeaderWriter.SignatureHeader(0x1000, 0x20, 0xDEADBEEF);

        header[..8].Should().Equal(0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04);
        BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(12)).Should().Be(0x1000);
        BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(20)).Should().Be(0x20);
        BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28)).Should().Be(0xDEADBEEF);
        BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)).Should().Be(Crc(header[12..32]));
    }

    // Files with data in the order fed, then empty files, then folders, whatever order they came in.
    [Fact]
    public void Header_HoldsWhatLibarchiveWrites_ForFilesEmptyFilesAndFolders()
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));
        spool.Add("d", 0, Time, 0, isDirectory: true);
        spool.Add("d/a.txt", 3, Time, 0x11111111, isDirectory: false);
        spool.Add("d/empty", 0, Time, 0, isDirectory: false);
        spool.Add("d/b.txt", 5, Time, 0x22222222, isDirectory: false);

        using var output = new MemoryStream();
        (long bytes, uint crc) = SevenZipHeaderWriter.WriteHeader(output, spool, packedBytes: 20, unpackedBytes: 8, dictionaryProperty: 24);

        byte[] names = [0x00, .. Name("d/a.txt"), .. Name("d/b.txt"), .. Name("d/empty"), .. Name("d")];
        long fileTime = Time.ToFileTimeUtc();
        byte[] expected =
        [
            0x01,
            0x04,
            0x06, 0x00, 0x01, 0x09, 20, 0x00,
            0x07, 0x0B, 0x01, 0x00, 0x01, 0x21, 0x21, 0x01, 24, 0x0C, 8, 0x00,
            0x08, 0x0D, 0x02, 0x09, 3, 0x0A, 0x01, .. U32(0x11111111), .. U32(0x22222222), 0x00,
            0x00,
            0x05, 0x04,
            0x0E, 0x01, 0b0011_0000,
            0x0F, 0x01, 0b1000_0000,
            0x11, (byte)names.Length, .. names,
            0x14, 2 + 4 * 8, 0x01, 0x00, .. U64(fileTime), .. U64(fileTime), .. U64(fileTime), .. U64(fileTime),
            0x15, 2 + 4 * 4, 0x01, 0x00, .. U32(0x81B68020), .. U32(0x81B68020), .. U32(0x81B68020), .. U32(0x41FF8010),
            0x00,
            0x00,
        ];
        output.ToArray().Should().Equal(expected);
        bytes.Should().Be(expected.Length);
        crc.Should().Be(Crc(expected));
    }

    // T-F629: the header as one more LZMA2 stream after the data, laid out as libarchive's (and 7-Zip's):
    // PackInfo at the data's end, one LZMA2 folder, its size and the plain header's CRC. The bytes are those
    // libarchive wrote for a 7z of 30,000 files (a 3,272,319-byte header packed to 77,106).
    [Fact]
    public void EncodedHeader_PointsAtItsLzma2Stream_AsLibarchiveLaysItOut()
    {
        using var output = new MemoryStream();

        (long bytes, uint crc) = SevenZipHeaderWriter.WriteEncodedHeader(output, packPosition: 0xD0, packedBytes: 0x12D32, unpackedBytes: 0x31EE7F, headerCrc: 0x8E3B8328, dictionaryProperty: 0x16);

        byte[] expected =
        [
            0x17,
            0x06, 0x80, 0xD0, 0x01, 0x09, 0xC1, 0x32, 0x2D, 0x00,
            0x07, 0x0B, 0x01, 0x00, 0x01, 0x21, 0x21, 0x01, 0x16, 0x0C, 0xE0, 0x7F, 0xEE, 0x31, 0x0A, 0x01, 0x28, 0x83, 0x3B, 0x8E, 0x00,
            0x00,
        ];
        output.ToArray().Should().Equal(expected);
        bytes.Should().Be(expected.Length);
        crc.Should().Be(Crc(expected));
    }

    // Boundary: no data at all, as libarchive: no MainStreamsInfo, and no kEmptyFile without empty files.
    [Fact]
    public void Header_OfFoldersOnly_HasNoStreams()
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));
        spool.Add("x", 0, Time, 0, isDirectory: true);

        using var output = new MemoryStream();
        SevenZipHeaderWriter.WriteHeader(output, spool, 0, 0, 0);

        byte[] header = output.ToArray();
        header[..5].Should().Equal(0x01, 0x05, 0x01, 0x0E, 0x01);
        header[5].Should().Be(0b1000_0000);
        header[6].Should().Be(0x11, "kName follows kEmptyStream, with no kEmptyFile");
    }

    // One file with data: no kNumUnPackStream and no kSize, as libarchive.
    [Fact]
    public void Header_OfOneFile_HasNoSubstreamSizes()
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));
        spool.Add("only", 4, Time, 0xAABBCCDD, isDirectory: false);

        using var output = new MemoryStream();
        SevenZipHeaderWriter.WriteHeader(output, spool, 9, 4, 16);

        byte[] header = output.ToArray();
        int substreams = Array.IndexOf(header, (byte)0x08);
        header[(substreams + 1)..(substreams + 8)].Should().Equal(0x0A, 0x01, 0xDD, 0xCC, 0xBB, 0xAA, 0x00);
    }

    // Memory follows no entry count: a spool of many entries reads back in order, one kind at a time.
    [Fact]
    public void Spool_ReadsBackEveryKind_InTheOrderAdded()
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));
        for (int i = 0; i < 10_000; i++)
            spool.Add("f" + i, i % 3, Time.AddSeconds(i), (uint)i, isDirectory: i % 7 == 0);

        spool.Read(SevenZipEntryKind.File).Select(e => e.Name).Should().Equal(
            Enumerable.Range(0, 10_000).Where(i => i % 7 != 0 && i % 3 != 0).Select(i => "f" + i));
        spool.Read(SevenZipEntryKind.Directory).Should().HaveCount(Enumerable.Range(0, 10_000).Count(i => i % 7 == 0));
        spool.Read(SevenZipEntryKind.File).First().Should().Be(new SevenZipEntry("f1", 1, Time.AddSeconds(1), 1, SevenZipEntryKind.File));
    }

    // --- Misuse ---

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    public void Spool_RefusesANameNo7zHolds(string name)
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));

        Action add = () => spool.Add(name, 1, Time, 0, isDirectory: false);

        add.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Spool_TakesNoEntryAfterTheFirstRead()
    {
        using var spool = new SevenZipEntrySpool(Path.Combine(_folder, "e.bin"));
        spool.Add("a", 1, Time, 0, isDirectory: false);
        _ = spool.Read(SevenZipEntryKind.File).ToList();

        Action add = () => spool.Add("b", 1, Time, 0, isDirectory: false);

        add.Should().Throw<ObjectDisposedException>();
    }

    // --- Harness ---

    private static byte[] Name(string name) => [.. Encoding.Unicode.GetBytes(name), 0, 0];

    private static byte[] U32(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64(long value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    private static uint Crc(byte[] bytes)
    {
        var crc = new Crc32.Accumulator();
        crc.Update(bytes);
        return crc.Finish();
    }
}
