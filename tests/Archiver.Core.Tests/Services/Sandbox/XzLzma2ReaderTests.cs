using System.Buffers.Binary;
using Archiver.Core.IO;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

/// <summary>
/// T-F616: <see cref="XzLzma2Reader"/> on xz streams built here byte by byte, each block one
/// uncompressed LZMA2 chunk (control 0x01, which resets the dictionary) and the end marker. The xz
/// comes from Pakko's own sandbox, so every way it can be wrong must fail, never read past the file.
/// </summary>
public sealed class XzLzma2ReaderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("xzlzma2-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // --- Happy path ---

    [Fact]
    public async Task Blocks_AreJoined_WithoutTheirEndMarkers_AndOneEndMarkerAfterTheLast()
    {
        byte[] first = "first block "u8.ToArray();
        byte[] second = "second"u8.ToArray();
        XzBuilder xz = new XzBuilder().Block(first, dictionary: 22).Block(second, dictionary: 24);

        (byte[] copied, XzLzma2Reader.Lzma2Data data) = await CopyAsync(xz.Build(), first.Length + second.Length);

        copied.Should().Equal([.. Chunk(first), .. Chunk(second), 0x00]);
        data.DictionaryProperty.Should().Be(24, "the folder's dictionary is the largest a block asked");
        data.PackedBytes.Should().Be(copied.Length);
        data.UnpackedBytes.Should().Be(first.Length + second.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(10)]
    public async Task EveryCheckType_IsSkippedByItsSize(int check)
    {
        byte[] content = "abc"u8.ToArray();

        (byte[] copied, _) = await CopyAsync(new XzBuilder { Check = check }.Block(content).Block(content).Build(), 6);

        copied.Should().Equal([.. Chunk(content), .. Chunk(content), 0x00]);
    }

    // Boundary: a stream of no blocks is no data, as Pakko asks for a 7z of folders and empty files only.
    [Fact]
    public async Task NoBlocks_IsJustTheEndMarker()
    {
        (byte[] copied, XzLzma2Reader.Lzma2Data data) = await CopyAsync(new XzBuilder().Build(), 0);

        copied.Should().Equal([0x00]);
        data.UnpackedBytes.Should().Be(0);
    }

    // --- Misuse and error path: what the sandbox might have written instead ---

    public static TheoryData<string> Damages =>
    [
        "cut in the middle", "no magic", "reserved stream flags", "stream header CRC", "footer CRC", "footer flags differ",
        "footer magic", "index larger than the file", "block header CRC", "reserved block flags", "two filters",
        "no compressed size", "a delta filter", "two property bytes", "dictionary past 40", "block header padding",
        "compressed size past the index", "block data not resetting the dictionary", "no end marker", "block padding",
        "more blocks than records", "fewer blocks than records", "record's size differs", "index CRC",
        "index padding", "number with a trailing zero byte", "fed a different total",
        "sizes that overflow the total",
    ];

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task ADamagedStream_FailsWithInvalidData_NeverReadsPast(string damage)
    {
        byte[] content = "hello hello"u8.ToArray();
        XzBuilder xz = new XzBuilder().Block(content).Block(content);
        long fed = content.Length * 2;
        byte[] bytes;
        switch (damage)
        {
            case "fed a different total": bytes = xz.Build(); fed++; break;
            case "more blocks than records": xz.SkipRecords = 1; bytes = xz.Build(); break;
            case "fewer blocks than records": xz.ExtraRecord = true; bytes = xz.Build(); break;
            case "record's size differs": xz.RecordDelta = 1; bytes = xz.Build(); break;
            case "index CRC": xz.IndexCrcDelta = 1; bytes = xz.Build(); break;
            case "index padding": xz.IndexPaddingByte = 1; bytes = xz.Build(); break;
            case "reserved block flags": xz.BlockFlags = 0xC4; bytes = xz.Build(); break;
            case "two filters": xz.BlockFlags = 0xC1; bytes = xz.Build(); break;
            case "no compressed size": xz.BlockFlags = 0x80; bytes = xz.Build(); break;
            case "a delta filter": xz.FilterId = 0x03; bytes = xz.Build(); break;
            case "two property bytes": xz.PropertyBytes = 2; bytes = xz.Build(); break;
            case "dictionary past 40": xz = new XzBuilder().Block(content, dictionary: 41).Block(content); bytes = xz.Build(); break;
            case "block header padding": xz.HeaderPaddingByte = 1; bytes = xz.Build(); break;
            case "compressed size past the index": xz.CompressedDelta = 1000; bytes = xz.Build(); break;
            case "block data not resetting the dictionary": xz.FirstControl = 0x02; bytes = xz.Build(); break;
            case "no end marker": xz.EndMarker = 0x01; bytes = xz.Build(); break;
            case "block padding": xz.BlockPaddingByte = 1; bytes = xz.Build(); break;
            case "number with a trailing zero byte": xz.PaddedNumbers = true; bytes = xz.Build(); break;
            // Each block and its record declare 2^62 + 1 bytes: their sum passes a long's range.
            case "sizes that overflow the total": xz.DeclaredUncompressed = (1L << 62) + 1; bytes = xz.Build(); break;
            default: bytes = Damage(xz.Build(), damage); break;
        }

        Func<Task> copy = () => CopyAsync(bytes, fed);

        await copy.Should().ThrowAsync<InvalidDataException>("{0}", damage);
    }

    // Every cut of a valid stream fails: no prefix of it is taken for a whole one.
    [Fact]
    public async Task EveryCut_Fails()
    {
        byte[] content = "abc"u8.ToArray();
        byte[] whole = new XzBuilder().Block(content).Build();

        for (int length = 0; length < whole.Length; length++)
        {
            Func<Task> copy = () => CopyAsync(whole[..length], content.Length);
            await copy.Should().ThrowAsync<InvalidDataException>("a stream cut to {0} of {1} bytes", length, whole.Length);
        }
    }

    // --- Harness ---

    private static byte[] Damage(byte[] xz, string damage)
    {
        byte[] b = (byte[])xz.Clone();
        switch (damage)
        {
            case "cut in the middle": return b[..(b.Length / 2)];
            case "no magic": b[1] ^= 1; break;
            // Each with its CRCs right, so only the flags themselves can be what is refused.
            case "reserved stream flags":
                b[6] = 1;
                b[^4] = 1;
                WriteCrc(b.AsSpan(6, 2), b.AsSpan(8));
                WriteCrc(b.AsSpan(b.Length - 8, 6), b.AsSpan(b.Length - 12));
                break;
            case "stream header CRC": b[8] ^= 1; break;
            case "footer CRC": b[^12] ^= 1; break;
            case "footer flags differ":
                b[^3] ^= 1;
                WriteCrc(b.AsSpan(b.Length - 8, 6), b.AsSpan(b.Length - 12));
                break;
            case "footer magic": b[^1] = (byte)'X'; break;
            case "index larger than the file":
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(b.Length - 8), 0x00FFFFFF);
                WriteCrc(b.AsSpan(b.Length - 8, 6), b.AsSpan(b.Length - 12));
                break;
            case "block header CRC": b[12 + 2] ^= 1; break;
            default: throw new ArgumentOutOfRangeException(nameof(damage), damage, null);
        }
        return b;
    }

    private static void WriteCrc(ReadOnlySpan<byte> over, Span<byte> into)
    {
        var crc = new Crc32.Accumulator();
        crc.Update(over);
        BinaryPrimitives.WriteUInt32LittleEndian(into, crc.Finish());
    }

    // An uncompressed LZMA2 chunk that resets the dictionary: 0x01, size - 1 big-endian, the bytes.
    private static byte[] Chunk(byte[] data) => [0x01, (byte)((data.Length - 1) >> 8), (byte)(data.Length - 1), .. data];

    private async Task<(byte[] Copied, XzLzma2Reader.Lzma2Data Data)> CopyAsync(byte[] xz, long fed)
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".xz");
        await File.WriteAllBytesAsync(path, xz);
        using var output = new MemoryStream();
        XzLzma2Reader.Lzma2Data data = await XzLzma2Reader.CopyAsync(path, output, fed, CancellationToken.None);
        return (output.ToArray(), data);
    }

    /// <summary>An xz stream (xz-file-format 1.2.1) with damage knobs.</summary>
    private sealed class XzBuilder
    {
        private readonly List<(byte[] Data, byte Dictionary)> _blocks = [];

        public int Check { get; init; }
        public int SkipRecords { get; set; }
        public bool ExtraRecord { get; set; }
        public int RecordDelta { get; set; }
        public int IndexCrcDelta { get; set; }
        public byte IndexPaddingByte { get; set; }
        public byte BlockFlags { get; set; } = 0xC0;
        public byte FilterId { get; set; } = 0x21;
        public int PropertyBytes { get; set; } = 1;
        public byte HeaderPaddingByte { get; set; }
        public int CompressedDelta { get; set; }
        public byte FirstControl { get; set; } = 0x01;
        public byte EndMarker { get; set; }
        public byte BlockPaddingByte { get; set; }
        public bool PaddedNumbers { get; set; }
        public long DeclaredUncompressed { get; set; }

        public XzBuilder Block(byte[] data, byte dictionary = 22)
        {
            _blocks.Add((data, dictionary));
            return this;
        }

        public byte[] Build()
        {
            int checkBytes = Check == 0 ? 0 : 4 << ((Check - 1) / 3);
            byte[] flags = [0, (byte)Check];
            var output = new List<byte> { 0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0x00 };
            output.AddRange(flags);
            output.AddRange(Crc(flags));

            var records = new List<(long Unpadded, long Uncompressed)>();
            foreach ((byte[] data, byte dictionary) in _blocks)
            {
                byte[] chunk = [FirstControl, (byte)((data.Length - 1) >> 8), (byte)(data.Length - 1), .. data, EndMarker];
                var fields = new List<byte> { BlockFlags };
                if ((BlockFlags & 0x40) != 0)
                    fields.AddRange(Number(chunk.Length + CompressedDelta));
                if ((BlockFlags & 0x80) != 0)
                    fields.AddRange(Number(DeclaredUncompressed > 0 ? DeclaredUncompressed : data.Length));
                fields.AddRange(Number(FilterId));
                fields.AddRange(Number(PropertyBytes));
                fields.Add(dictionary);
                for (int i = 1; i < PropertyBytes; i++)
                    fields.Add(0);
                int headerBytes = (1 + fields.Count + 4 + 3) / 4 * 4;
                var header = new List<byte> { (byte)(headerBytes / 4 - 1) };
                header.AddRange(fields);
                while (header.Count < headerBytes - 4)
                    header.Add(HeaderPaddingByte);
                header.AddRange(Crc([.. header]));
                output.AddRange(header);
                output.AddRange(chunk);
                for (int i = 0; i < (4 - chunk.Length % 4) % 4; i++)
                    output.Add(BlockPaddingByte);
                output.AddRange(new byte[checkBytes]);
                records.Add((headerBytes + chunk.Length + checkBytes, DeclaredUncompressed > 0 ? DeclaredUncompressed : data.Length));
            }

            var index = new List<byte> { 0x00 };
            if (ExtraRecord)
                records.Add((16, 1));
            records = records.Skip(SkipRecords).ToList();
            index.AddRange(Number(records.Count));
            foreach ((long unpadded, long uncompressed) in records)
            {
                index.AddRange(Number(unpadded + RecordDelta));
                index.AddRange(Number(uncompressed));
            }
            while (index.Count % 4 != 0)
                index.Add(IndexPaddingByte);
            byte[] indexCrc = Crc([.. index]);
            indexCrc[0] += (byte)IndexCrcDelta;
            index.AddRange(indexCrc);
            output.AddRange(index);

            byte[] backward = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(backward, (uint)(index.Count / 4 - 1));
            byte[] footerBody = [.. backward, .. flags];
            output.AddRange(Crc(footerBody));
            output.AddRange(footerBody);
            output.Add((byte)'Y');
            output.Add((byte)'Z');
            return [.. output];
        }

        private byte[] Number(long value)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                bytes.Add(value != 0 ? (byte)(b | 0x80) : b);
            }
            while (value != 0);
            if (PaddedNumbers)
            {
                bytes[^1] |= 0x80;
                bytes.Add(0x00);
            }
            return [.. bytes];
        }

        private static byte[] Crc(byte[] bytes)
        {
            var crc = new Crc32.Accumulator();
            crc.Update(bytes);
            byte[] result = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(result, crc.Finish());
            return result;
        }
    }
}
