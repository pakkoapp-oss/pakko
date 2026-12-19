using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

file sealed class NoZip : IArchiveService
{
    public Task<ArchiveResult> ArchiveAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("the ZIP engine must not run");

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new ArchiveResult());

    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new ArchiveResult());

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("the ZIP engine must not run");
}

/// <summary>
/// T-F579: a Zstandard stream of one file (zstd(1), 7-Zip's -tzstd reading), read in process as a
/// gzip of one file is (T-F413). .NET's ZstandardStream checks a frame's data and its checksum,
/// but ends without a word on bytes after the last frame (measured), so the frames' end is
/// checked against the file's.
/// </summary>
public sealed class BareZstdTests : IDisposable
{
    private static readonly TarCapabilities NoZstdInTar = new() { SupportsGzip = true, Version = "bsdtar 3.5.2" };
    private static readonly byte[] Text = "plain text, no archive\n"u8.ToArray();
    private static readonly byte[] Skippable = [0x50, 0x2A, 0x4D, 0x18, 4, 0, 0, 0, 9, 9, 9, 9];

    private readonly TempDirectory _temp = new();
    private readonly BareGzipRecordingTar _tar = new();

    public void Dispose() => _temp.Dispose();

    // T-F634: the walk is one small read for every 128 KB at most, over the whole of a large file.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EndWithTheFile_CancelledDuringTheWalk_Stops(bool manyFrames)
    {
        byte[] data = manyFrames
            ? [.. Enumerable.Repeat(Skippable, 1000).SelectMany(frame => frame)]
            : Frame(new byte[16 * 1024 * 1024]);
        using var cancel = new CancellationTokenSource();
        using var file = new CancelOnReadStream(data, cancel);

        Action walk = () => ZstdFrames.EndWithTheFile(file, cancel.Token);

        walk.Should().Throw<OperationCanceledException>();
    }

    private sealed class CancelOnReadStream(byte[] data, CancellationTokenSource cancel) : MemoryStream(data)
    {
        public override int Read(Span<byte> buffer)
        {
            cancel.Cancel();
            return base.Read(buffer);
        }
    }

    private string Destination => Path.Combine(_temp.Path, "out");

    // A frame that declares a window of 2^windowLog. The encoder is not asked for that window: at 2^31 it
    // takes about 2 GB however short the data, and failed with OutOfMemory beside the suite's other
    // tests (three times by 2026-12-18). It compresses at 2^20, and the header's Window_Descriptor
    // (RFC 8878, 3.1.1.1.2) is then set to the window asked; the content checksum does not cover it.
    internal static byte[] Frame(byte[] data, bool checksum = true, int? windowLog = null)
    {
        using var output = new MemoryStream();
        var options = new ZstandardCompressionOptions { AppendChecksum = checksum };
        if (windowLog is not null)
            options.WindowLog2 = 20;
        using (var zstd = new ZstandardStream(output, options, leaveOpen: true))
            zstd.Write(data);
        byte[] frame = output.ToArray();
        if (windowLog is { } log)
        {
            byte descriptor = frame[4];
            ((descriptor & 0x20) == 0 && (descriptor & 0x03) == 0).Should().BeTrue("a streamed frame has a window descriptor right after its header byte");
            frame[5] = (byte)((log - 10) << 3);
        }
        return frame;
    }

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static (string Text, BareGzip.ReadResult Result) ReadText(string path)
    {
        using var output = new MemoryStream();
        BareGzip.ReadResult result = BareGzip.Inflate(path, output, CancellationToken.None);
        return (Encoding.ASCII.GetString(output.ToArray()), result);
    }

    private static byte[] Tar()
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "a.txt") { DataStream = new MemoryStream("hello"u8.ToArray()) });
        return stream.ToArray();
    }

    private static byte[] Incompressible(int length)
    {
        byte[] data = new byte[length];
        new Random(7).NextBytes(data);
        return data;
    }

    // --- What is a bare zstd ---

    [Fact]
    public void IsBareStream_TextInside_IsTrue() =>
        BareGzip.IsBareStream(Write("a.txt.zst", Frame(Text))).Should().BeTrue();

    [Fact]
    public void IsBareStream_AfterASkippableFrame_IsTrue() =>
        BareGzip.IsBareStream(Write("a.txt.zst", [.. Skippable, .. Frame(Text)])).Should().BeTrue();

    [Fact]
    public void IsBareStream_ATarInside_IsFalse() =>
        BareGzip.IsBareStream(Write("a.tar.zst", Frame(Tar()))).Should().BeFalse();

    [Fact]
    public void IsBareStream_AnEmptyTarInside_IsFalse() =>
        BareGzip.IsBareStream(Write("e.tar.zst", Frame(new byte[1024]))).Should().BeFalse();

    [Theory]
    [InlineData("070701")]
    [InlineData("PK\u0003\u0004")]
    [InlineData("!<arch>\n")]
    public void IsBareStream_AnotherFormatInside_IsFalse(string signature) =>
        BareGzip.IsBareStream(Write("o.zst", Frame([.. Encoding.ASCII.GetBytes(signature), .. Text]))).Should().BeFalse();

    [Fact]
    public void IsBareStream_ATarCutShort_IsStillATar() =>
        BareGzip.IsBareStream(Write("cut.tar.zst", Frame([.. Tar(), .. Incompressible(100_000)])[..20_000])).Should().BeFalse();

    [Fact]
    public void IsBareStream_NotZstd_IsFalse() =>
        BareGzip.IsBareStream(Write("x.zst", Text)).Should().BeFalse();

    [Fact]
    public void IsBareStream_TheMagicAlone_IsFalse() =>
        BareGzip.IsBareStream(Write("m.zst", [0x28, 0xB5, 0x2F, 0xFD])).Should().BeFalse();

    // --- The name inside: 7-Zip's zstd handler, "zst tzst" -> "" ".tar" ---

    [Theory]
    [InlineData("notes.txt.zst", "notes.txt")]
    [InlineData("NOTES.TXT.ZST", "NOTES.TXT")]
    [InlineData("x.tzst", "x.tar")]
    [InlineData("x.bin", "x")]
    [InlineData("x.tgz", "x")]
    [InlineData("noext", "noext~")]
    public void OutputName_IsSevenZipsDefaultName(string archive, string expected) =>
        BareGzip.OutputName(Write(archive, Frame(Text))).Should().Be(expected);

    [Fact]
    public void OutputName_OfAGzip_KeepsTheGzipNames() =>
        BareGzip.OutputName(Write("x.tzst", BareGzipTests.Member(Text))).Should().Be("x");

    // --- Reading ---

    [Fact]
    public void Read_OneFrame_IsItsBytes()
    {
        (string text, BareGzip.ReadResult result) = ReadText(Write("a.zst", Frame(Text)));

        text.Should().Be(Encoding.ASCII.GetString(Text));
        result.Should().Be(new BareGzip.ReadResult(Text.Length, Damaged: false, ModifiedUtc: null));
    }

    [Fact]
    public void Read_TwoFramesAndSkippableOnes_AreOneFile()
    {
        byte[] bytes = [.. Skippable, .. Frame(Text), .. Skippable, .. Frame("two\n"u8.ToArray(), checksum: false), .. Skippable];

        (string text, BareGzip.ReadResult result) = ReadText(Write("m.zst", bytes));

        text.Should().Be(Encoding.ASCII.GetString(Text) + "two\n");
        result.Damaged.Should().BeFalse();
    }

    [Fact]
    public void Read_LargeIncompressibleFile_IsWhole()
    {
        byte[] data = Incompressible(3 * 1024 * 1024 + 17);
        using var output = new MemoryStream();

        BareGzip.ReadResult result = BareGzip.Inflate(Write("big.zst", Frame(data)), output, CancellationToken.None);

        result.Damaged.Should().BeFalse();
        output.ToArray().Should().Equal(data);
    }

    [Fact]
    public void Read_EmptyContent_IsNoBytes() =>
        ReadText(Write("e.zst", Frame([]))).Result.Should().Be(new BareGzip.ReadResult(0, false, null));

    // --- Damage ---

    public static TheoryData<string> Damage => ["cut in the data", "cut in the checksum", "cut in a block header", "the checksum", "the data",
        "bytes after the last frame", "zeros after the last frame", "a skippable frame cut short", "a reserved block type", "the magic alone"];

    [Theory]
    [MemberData(nameof(Damage))]
    public void Read_Damaged_IsDamaged(string damage)
    {
        byte[] frame = Frame(Incompressible(5000));
        byte[] bytes = damage switch
        {
            "cut in the data" => frame[..(frame.Length / 2)],
            "cut in the checksum" => frame[..^2],
            "cut in a block header" => Frame(Text)[..7],
            "the checksum" => Flip(frame, frame.Length - 2),
            "the data" => Flip(frame, frame.Length / 2),
            "bytes after the last frame" => [.. frame, .. "garbage!"u8.ToArray()],
            "zeros after the last frame" => [.. frame, 0, 0, 0, 0],
            "a skippable frame cut short" => [.. frame, .. Skippable[..^2]],
            "a reserved block type" => ReservedBlock(),
            "the magic alone" => [0x28, 0xB5, 0x2F, 0xFD],
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };

        ReadText(Write("d.zst", bytes)).Result.Damaged.Should().BeTrue();
    }

    private static byte[] Flip(byte[] bytes, int at)
    {
        byte[] copy = (byte[])bytes.Clone();
        copy[at] ^= 0x40;
        return copy;
    }

    // A frame header (single segment, a one-byte content size of 1) and a last block of type 3.
    private static byte[] ReservedBlock() => [0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x01, 0x07, 0x00, 0x00, 0x41];

    // A window past what Pakko decodes (libzstd's own default bound, 2^27) is not damage: the
    // file is refused as one Pakko does not read, as zstd(1) refuses it without --long=31.
    [Fact]
    public void Read_AWindowPastTheBound_Throws()
    {
        string path = Write("w.zst", Frame(Incompressible(1000), windowLog: 31));

        Action read = () => BareGzip.Inflate(path, null, CancellationToken.None);

        read.Should().Throw<IOException>();
    }

    [Fact]
    public void Read_Cancelled_Throws()
    {
        string path = Write("c.zst", Frame(new byte[1024 * 1024]));

        Action read = () => BareGzip.Inflate(path, null, new CancellationToken(canceled: true));

        read.Should().Throw<OperationCanceledException>();
    }

    // --- Through the routers: x, t, l, on a tar.exe without zstd ---

    private ExtractionRouter Router() => new(new NoZip(), _tar, NoZstdInTar, new GroupPolicyOptions());

    [Fact]
    public async Task Extract_OneFile_LandsUnderTheArchivesNameWithoutZst()
    {
        string archive = Write("notes.txt.zst", Frame(Text));

        ArchiveResult result = await Router().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = Destination, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().BeEmpty();
        File.ReadAllBytes(Path.Combine(Destination, "notes.txt")).Should().Equal(Text);
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Completed);
        _tar.Extracted.Should().BeEmpty();
    }

    [Fact]
    public async Task Extract_TarZstAndBareZst_EachGoesItsOwnWay()
    {
        string tarZst = Write("x.tar.zst", Frame(Tar()));
        string bare = Write("a.txt.zst", Frame(Text));

        await Router().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [tarZst, bare], DestinationFolder = Destination, Mode = ExtractMode.SingleFolder,
        });

        _tar.Extracted.Should().Equal(tarZst);
        Directory.GetFiles(Destination).Select(Path.GetFileName).Should().Equal("a.txt");
    }

    [Fact]
    public async Task Extract_Damaged_IsAnError_NothingLands()
    {
        string archive = Write("a.txt.zst", [.. Frame(Text), .. "junk"u8.ToArray()]);

        ArchiveResult result = await Router().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = Destination, Mode = ExtractMode.SingleFolder,
        });

        result.Errors.Should().ContainSingle().Which.Text!.English.Should().Be("Cannot extract archive: The compressed data is damaged.");
        (Directory.Exists(Destination) ? Directory.GetFileSystemEntries(Destination) : []).Should().BeEmpty();
    }

    // Pakko cannot look inside such a window, so it cannot tell a tar from one file: the tar route
    // takes it, where the archive helper reads a window up to 2^31 (DotNetTarReader declines it).
    [Fact]
    public async Task Extract_AWindowPastTheBound_IsLeftToTheTarRoute()
    {
        string archive = Write("w.zst", Frame(Incompressible(1000), windowLog: 31));

        await Router().ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = Destination, Mode = ExtractMode.SingleFolder,
        });

        _tar.Extracted.Should().Equal(archive);
    }

    [Fact]
    public async Task Test_Intact_Passes_WithNoWarning()
    {
        ArchiveResult result = await Router().TestAsync([Write("a.txt.zst", Frame(Text))]);

        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty("the frame's checksum was compared");
        _tar.Tested.Should().BeEmpty();
    }

    [Fact]
    public async Task Test_ChecksumFlipped_Fails()
    {
        byte[] frame = Frame(Incompressible(5000));

        ArchiveResult result = await Router().TestAsync([Write("a.txt.zst", Flip(frame, frame.Length - 2))]);

        result.Errors.Should().ContainSingle().Which.Text!.English.Should().Be("Cannot read archive: The compressed data is damaged.");
    }

    [Fact]
    public async Task List_IsTheOneFile()
    {
        string archive = Write("a.txt.zst", Frame(Text));
        var router = new ArchiveListingRouter(new NoZip(), _tar, NoZstdInTar, new GroupPolicyOptions());

        ArchiveListResult result = await router.ListEntriesAsync(archive);

        result.Success.Should().BeTrue();
        ArchiveEntryInfo entry = result.Entries.Should().ContainSingle().Subject;
        entry.Path.Should().Be("a.txt");
        entry.Size.Should().Be(Text.Length);
        entry.Modified.Should().BeNull();
        _tar.Listed.Should().BeEmpty();
    }
}
