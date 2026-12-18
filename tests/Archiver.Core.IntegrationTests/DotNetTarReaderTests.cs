using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;
using static Archiver.Core.IntegrationTests.HelperReaderTests;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F579: tar, tar.gz and tar.zst read by .NET in Pakko's process. What every reader does alike is
/// in <see cref="HelperReaderTests"/>' shared table; here: archives tar.exe and TarWriter wrote, the
/// archives .NET leaves to another backend (and that backend reads them), damage found by the first
/// pass, the limits, the archive held against writes, cancellation, and where the formats are offered.
/// </summary>
[Collection("TarSandbox")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class DotNetTarReaderTests : IDisposable
{
    private const long Mtime2001 = 1_000_000_000;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // Names in Japanese, Greek, Hebrew, an emoji and a decomposed accent, built from code points.
    private static readonly string[] UnicodeNames =
    [
        Text(0x65E5, 0x672C, 0x8A9E) + ".txt",
        Text(0x0395, 0x03BB, 0x03BB, 0x03B7, 0x03BD, 0x03B9, 0x03BA, 0x03AC) + ".txt",
        Text(0x05E2, 0x05D1, 0x05E8, 0x05D9, 0x05EA) + ".txt",
        "emoji-" + Text(0x1F600) + ".txt",
        "cafe" + Text(0x0301) + ".txt",
    ];

    // --- Happy path: archives other writers made ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Tar)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    public async Task Extract_WhatTarExeWrote_LandsExactly(ArchiveContainerFormat format)
    {
        var tarExe = new TarSandboxedService(new GroupPolicyOptions()) { InProcessReading = false };
        if (format == ArchiveContainerFormat.TarZst && !(await tarExe.DetectCapabilitiesAsync()).SupportsZstd)
            return;
        string source = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(Path.Combine(source, "d", "e"));
        File.WriteAllText(Path.Combine(source, "d", "a.txt"), "A");
        File.WriteAllBytes(Path.Combine(source, "d", "e", "big.bin"), Pattern(3 << 20));
        File.WriteAllText(Path.Combine(source, "empty.txt"), string.Empty);
        File.SetLastWriteTimeUtc(Path.Combine(source, "d", "a.txt"), DateTimeOffset.FromUnixTimeSeconds(Mtime2001).UtcDateTime);
        ArchiveResult created = await tarExe.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = Path.Combine(_temp.Path, "out"), Format = format, ArchiveName = "a",
        });
        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        string archive = created.CreatedFiles.Single();
        await ShouldBeReadByAsync(DotNet, archive);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(dest, "src", "d", "a.txt")).Should().Be("A");
        File.ReadAllBytes(Path.Combine(dest, "src", "d", "e", "big.bin")).Should().Equal(Pattern(3 << 20));
        new FileInfo(Path.Combine(dest, "src", "empty.txt")).Length.Should().Be(0);
        File.GetLastWriteTimeUtc(Path.Combine(dest, "src", "d", "a.txt")).Should().Be(DateTimeOffset.FromUnixTimeSeconds(Mtime2001).UtcDateTime);
    }

    [Theory]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.GZip)]
    [InlineData(ArchiveFormat.Zstd)]
    public async Task Extract_WhatTarWriterWrote_NamesOutsideAnyPage_LandExactly(ArchiveFormat codec)
    {
        string deep = string.Join('/', Enumerable.Repeat("p", 110)) + "/x.txt";
        string archive = Write(codec, w =>
        {
            foreach (string name in UnicodeNames)
                w.WriteEntry(Entry(name, name));
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "folder/") { ModificationTime = DateTimeOffset.FromUnixTimeSeconds(Mtime2001) });
            w.WriteEntry(Entry(deep, "deep"));
            w.WriteEntry(Entry("zero.txt", string.Empty));
        });
        await ShouldBeReadByAsync(DotNet, archive);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        foreach (string name in UnicodeNames)
            File.ReadAllText(Path.Combine(dest, name)).Should().Be(name);
        File.ReadAllText(Path.Combine(dest, deep)).Should().Be("deep");
        Directory.GetLastWriteTimeUtc(Path.Combine(dest, "folder")).Should().Be(DateTimeOffset.FromUnixTimeSeconds(Mtime2001).UtcDateTime);
    }

    // git archive writes a global header holding the commit as a comment: nothing .NET reads differently.
    [Fact]
    public async Task AGlobalHeaderWithAComment_IsReadByDotNet()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "0123abcd" }));
            w.WriteEntry(Entry("a.txt", "A"));
        });

        await ShouldBeReadByAsync(DotNet, archive);
        (await Service(DotNet).ListEntriesAsync(archive)).Entries.Select(e => e.Path).Should().Equal("a.txt");
    }

    // A tar from macOS (NFD names): .NET keeps each name as stored, as ZIP and 7-Zip do; libarchive
    // composes it into NFC (T-F466). The NFC and NFD forms of one name are two names, and both land.
    [Fact]
    public async Task NfdAndNfcFormsOfOneName_LandAsStored_BothOfThem()
    {
        string nfd = "ka" + Text(0x0438, 0x0306) + ".txt";
        string nfc = "ka" + Text(0x0439) + ".txt";
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(Entry(nfd, "decomposed"));
            w.WriteEntry(Entry(nfc, "composed"));
        });

        await ShouldBeReadByAsync(DotNet, archive);
        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(dest, nfd)).Should().Be("decomposed");
        File.ReadAllText(Path.Combine(dest, nfc)).Should().Be("composed");
        Directory.GetFiles(dest).Should().HaveCount(2);
    }

    // --- Archives .NET leaves to another backend, which then reads them ---

    // A name stored in no charset that is not UTF-8: TarReader makes U+FFFD of it.
    [Fact]
    public async Task ARawNameNotUtf8_GoesToAnotherBackend()
    {
        byte[] raw = [0xE0, 0xE1, 0xE2, 0xE3, (byte)'.', (byte)'t', (byte)'x', (byte)'t'];
        string archive = Path.Combine(_temp.Path, "raw.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "x", NameBytes = raw, Content = "R"u8.ToArray() }]);

        await ShouldNotBeReadByDotNetAsync(archive);
        ArchiveListResult list = await Service(DotNet).ListEntriesAsync(archive);
        list.Success.Should().BeTrue(list.ErrorMessage);
        list.Entries.Should().ContainSingle().Which.Path.Should().NotContain("�");
    }

    // The backend after a decline must read the codec. Before T-F579 the policy refused a tar.zst on a
    // tar.exe without zstd (Windows 10's 3.5.2, Server 2022's 3.8.4); .NET now opens it, and one it
    // declines is refused with that same reason, never handed to a tar.exe that cannot read it.
    [Theory]
    [InlineData("list")]
    [InlineData("extract")]
    [InlineData("test")]
    public async Task ADeclinedTarZst_OnATarExeWithoutZstd_IsRefusedWithThePolicysReason(string operation)
    {
        byte[] raw = [0xE0, 0xE1, 0xE2, 0xE3, (byte)'.', (byte)'t', (byte)'x', (byte)'t'];
        string tar = Path.Combine(_temp.Path, "raw.tar");
        TarBuilder.WriteTar(tar, [new TarBuilder.Entry { Name = "x", NameBytes = raw, Content = "R"u8.ToArray() }]);
        string archive = Path.Combine(_temp.Path, "raw.tar.zst");
        using (FileStream target = File.Create(archive))
        using (var zstd = new ZstandardStream(target, new ZstandardCompressionOptions { AppendChecksum = true }))
            zstd.Write(File.ReadAllBytes(tar));
        TarCapabilities noZstd = TarVersionParser.Parse("bsdtar 3.8.4 - libarchive 3.8.4 zlib/1.2.5.f-ipp cng/2.0 libb2/bundled ");
        var sut = new TarSandboxedService(new GroupPolicyOptions(), () => Task.FromResult(noZstd));
        const string Reason = "Zstandard is not supported by this system's tar.exe (version 3.8.4).";
        string dest = Path.Combine(_temp.Path, "dest");

        string? message = operation switch
        {
            "list" => (await sut.ListEntriesAsync(archive)).ErrorMessage,
            "extract" => (await sut.ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder }))
                .Errors.Should().ContainSingle().Subject.Message,
            _ => (await sut.TestAsync([archive])).Errors.Should().ContainSingle().Subject.Message,
        };

        message.Should().Contain(Reason);
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // A ustar prefix ending in '/': TarReader joins it with another '/', libarchive as stored.
    [Fact]
    public async Task APrefixEndingInSlash_GoesToAnotherBackend()
    {
        string archive = Path.Combine(_temp.Path, "prefix.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "x.txt", Prefix = "dir/", Content = "X"u8.ToArray() }]);

        await ShouldNotBeReadByDotNetAsync(archive);
        ArchiveListResult list = await Service(DotNet).ListEntriesAsync(archive);
        list.Success.Should().BeTrue(list.ErrorMessage);
        list.Entries.Should().ContainSingle().Which.Path.Should().Be("dir/x.txt");
    }

    // The opus review, 2026-12-06: TarReader keeps a regular file named "d/" a file with its data;
    // libarchive reads an old tar's such entry as a folder.
    [Fact]
    public async Task ARegularFileNamedWithATrailingSlash_GoesToAnotherBackend()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "d/") { DataStream = new MemoryStream([1, 2, 3]) });
            w.WriteEntry(Entry("d/x.txt", "x"));
        });

        await ShouldNotBeReadByDotNetAsync(archive);
    }

    [Fact]
    public async Task AGnuSparseEntry_GoesToAnotherBackend()
    {
        string archive = Path.Combine(_temp.Path, "sparse.tar");
        TarBuilder.WriteTar(archive, [new TarBuilder.Entry { Name = "s.bin", TypeFlag = 'S', Content = "S"u8.ToArray() }], gnuMagic: true);

        await ShouldNotBeReadByDotNetAsync(archive);
    }

    [Fact]
    public async Task AGlobalHeaderNamingAPath_GoesToAnotherBackend()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["path"] = "elsewhere.txt" }));
            w.WriteEntry(Entry("a.txt", "A"));
        });

        await ShouldNotBeReadByDotNetAsync(archive);
    }

    // A zstd frame whose window is past libzstd's default bound is read by the helper, not in memory here;
    // where no other backend reads zstd (windows-2022) it is refused, as ArchiveFormatPolicy says. The frame
    // is compressed at 2^20 and its Window_Descriptor (RFC 8878, 3.1.1.1.2) set to 2^31 after: an encoder
    // at 2^31 takes about 2 GB however short the data, and failed with OutOfMemory beside other tests, as
    // BareZstdTests' Frame did (2026-12-18).
    [SkipIfFormatUnsupported("zstd")]
    public async Task AZstdWindowPastTheBound_GoesToAnotherBackend()
    {
        string tar = Write(ArchiveFormat.Tar, w => w.WriteEntry(Entry("a.txt", "A")));
        string archive = tar + ".zst";
        using (var compressed = new MemoryStream())
        {
            using (var zstd = new ZstandardStream(compressed, new ZstandardCompressionOptions { WindowLog2 = 20 }, leaveOpen: true))
            using (FileStream source = File.OpenRead(tar))
                source.CopyTo(zstd);
            byte[] frame = compressed.ToArray();
            ((frame[4] & 0x20) == 0 && (frame[4] & 0x03) == 0).Should().BeTrue("a streamed frame has a window descriptor right after its header byte");
            frame[5] = (31 - 10) << 3;
            File.WriteAllBytes(archive, frame);
        }

        await ShouldNotBeReadByDotNetAsync(archive);
    }

    // A decline anywhere wins over a refusal: the backend that reads the archive judges it, and refuses.
    [Fact]
    public async Task AnUnsafeNameAndARawName_TheOtherBackendRefuses_NothingLands()
    {
        string archive = Path.Combine(_temp.Path, "both.tar");
        TarBuilder.WriteTar(archive,
        [
            new TarBuilder.Entry { Name = "../evil.txt", Content = "E"u8.ToArray() },
            new TarBuilder.Entry { Name = "x", NameBytes = [0xE0, (byte)'.', (byte)'t'], Content = "R"u8.ToArray() },
        ]);

        await ShouldNotBeReadByDotNetAsync(archive);
        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().NotBeEmpty();
        File.Exists(Path.Combine(_temp.Path, "evil.txt")).Should().BeFalse();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // --- Security & boundary: what .NET itself refuses ---

    [Fact]
    public async Task AFifo_IsRefused_AsASpecialEntry()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(Entry("a.txt", "A"));
            w.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "f"));
        });
        await ShouldBeReadByAsync(DotNet, archive);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().ContainSingle();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task TheFirstPass_PastTheEntryLimit_Refuses()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            for (int i = 0; i < 3; i++)
                w.WriteEntry(Entry($"f{i}.txt", "x"));
        });

        Func<Task> open = () => DotNetTarReader.TryOpenAsync(archive, ArchiveFormat.Tar, _temp.Path, DotNetTarReader.FirstPassKeeps.Catalog, CancellationToken.None, new DotNetTarReader.OpenExtras(Limits: DotNetTarReader.OpenLimits.Default with { Entries = 2 }));

        (await open.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("2");
    }

    [Fact]
    public async Task TheFirstPass_PastTheNameLimit_Refuses()
    {
        string archive = Write(ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(Entry(new string('a', 40), "x"));
            w.WriteEntry(Entry(new string('b', 40), "x"));
        });

        Func<Task> open = () => DotNetTarReader.TryOpenAsync(archive, ArchiveFormat.Tar, _temp.Path, DotNetTarReader.FirstPassKeeps.Nothing, CancellationToken.None, new DotNetTarReader.OpenExtras(Limits: DotNetTarReader.OpenLimits.Default with { NameChars = 60 }));

        await open.Should().ThrowAsync<IOException>();
    }

    // What the first pass judged is what a later pass reads: nothing may rewrite the archive meanwhile.
    [Fact]
    public async Task TheArchive_CannotBeRewritten_WhileASessionHoldsIt()
    {
        string archive = Write(ArchiveFormat.Tar, w => w.WriteEntry(Entry("a.txt", "A")));
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(archive, true, new ReaderChoice(null, ThisTarExe), CancellationToken.None, destination: _temp.Path);
        await reader.ScanAsync(CancellationToken.None);

        Action rewrite = () => File.WriteAllText(archive, "replaced");

        rewrite.Should().Throw<IOException>();
        reader.Should().BeOfType<DotNetTarReader>();
    }

    // --- Error path: damage the first pass finds (no other backend: its damage is the answer) ---

    public static TheoryData<string> Damage =>
        ["cut in data", "cut in a header", "the last entry cut", "a header's checksum", "a gzip member's CRC", "a gzip member's data", "a zstd checksum", "a zstd frame's data", "a forged size"];

    // What .NET cannot parse while it walks the headers goes to another backend, which may read what
    // .NET does not (and finds the same damage when it is damage).
    public static TheoryData<string> HeaderDamage =>
        ["cut in data", "cut in a header", "the last entry cut", "a header's checksum", "a forged size", "a long name past 1 MiB", "a pax header past 1 MiB"];

    // What lies past the archive's end is final: libarchive checks no gzip CRC (measured on both tar
    // builds), so a fallback would pass the damage.
    public static TheoryData<string> FinalDamage => ["a gzip member's CRC", "a zstd checksum"];

    [Theory]
    [MemberData(nameof(HeaderDamage))]
    public async Task TheFirstPass_HeadersItCannotParse_LeavesTheArchive(string damage)
    {
        string archive = Damaged(damage);

        DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
            archive, ArchiveFormatDetector.Detect(archive), _temp.Path, DotNetTarReader.FirstPassKeeps.Catalog, CancellationToken.None);

        opening.Reader.Should().BeNull();
        opening.Damage.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(FinalDamage))]
    public async Task TheFirstPass_DamagePastTheArchivesEnd_IsFinal(string damage)
    {
        string archive = Damaged(damage);

        Func<Task> open = () => ISandboxedArchiveReader.OpenAsync(archive, true, new ReaderChoice(null, ThisTarExe), CancellationToken.None, destination: _temp.Path);

        await open.Should().ThrowAsync<IOException>();
    }

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task ADamagedArchive_IsAnError_NothingLands(string damage)
    {
        string archive = Damaged(damage);

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().NotBeEmpty();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // The opus review, 2026-12-06: InvalidOperationException escaped Extract, List and Test.
    [Theory]
    [InlineData("a long name past 1 MiB")]
    [InlineData("a pax header past 1 MiB")]
    public async Task AnOversizedHeader_IsAnAnswer_NotAnException(string damage)
    {
        string archive = Damaged(damage);

        Func<Task> extract = () => ExtractAsync(archive);

        await extract.Should().NotThrowAsync();
    }

    // The opus review, 2026-12-06: a time before 1601 is no Win32 file time; the file lands without it.
    [Fact]
    public async Task AnEntryDatedBefore1601_Lands_WithoutItsTime()
    {
        string archive = Write(ArchiveFormat.Tar, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "old.txt")
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes("old")),
            ModificationTime = new DateTimeOffset(1500, 1, 1, 0, 0, 0, TimeSpan.Zero),
        }));

        (ArchiveResult result, string dest) = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(dest, "old.txt")).Should().Be("old");
    }

    // T-F587: Test says the contents were checked only when every gzip trailer was read. GZipStream
    // ends without a word when the trailer is cut or other bytes follow the last member.
    [Theory]
    [InlineData("the trailer cut by 1")]
    [InlineData("the trailer cut by 4")]
    [InlineData("the trailer cut by 8")]
    [InlineData("bytes after the last member")]
    [InlineData("8 zero bytes after the last member")]
    [InlineData("512 zero bytes after the last member")]
    public async Task Test_ATarGzWhoseTrailerWasNotRead_SaysOnlyTheStructureWasChecked(string damage)
    {
        string archive = TwoEntries(ArchiveFormat.GZip);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes = damage switch
        {
            "the trailer cut by 1" => bytes[..^1],
            "the trailer cut by 4" => bytes[..^4],
            "the trailer cut by 8" => bytes[..^8],
            "8 zero bytes after the last member" => [.. bytes, .. new byte[8]],
            "512 zero bytes after the last member" => [.. bytes, .. new byte[512]],
            _ => [.. bytes, .. "PAKKO-JUNK"u8.ToArray()],
        };
        File.WriteAllBytes(archive, bytes);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Warnings.Should().Contain(w => w.Text != null && w.Text.Code == MessageCode.TestedStructureOnly);
    }

    // The same for a tar.zst: ZstandardStream ends without a word on bytes after the last frame.
    [Fact]
    public async Task Test_ATarZstWithBytesAfterItsLastFrame_SaysOnlyTheStructureWasChecked()
    {
        string archive = TwoEntries(ArchiveFormat.Zstd);
        File.WriteAllBytes(archive, [.. File.ReadAllBytes(archive), .. "PAKKO-JUNK"u8.ToArray()]);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Warnings.Should().Contain(w => w.Text != null && w.Text.Code == MessageCode.TestedStructureOnly);
    }

    [Fact]
    public async Task Test_ASoundTarZst_SaysItsContentsWereChecked()
    {
        string archive = TwoEntries(ArchiveFormat.Zstd);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Test_ASoundTarGz_OfOneOrTwoMembers_SaysItsContentsWereChecked(int members)
    {
        string archive = TwoEntries(ArchiveFormat.GZip);
        if (members == 2)
        {
            using FileStream file = new(archive, FileMode.Append);
            using var second = new GZipStream(file, CompressionLevel.Fastest);
            second.Write(new byte[1024]);
        }

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    // T-F610: Pakko writes a tar.gz as a gzip member per chunk (ChunkedCompressionStream), so the
    // file's last trailer holds only the last chunk. Every member's trailer is still checked.
    [Fact]
    public async Task Test_ASoundTarGzOfAMemberPerChunk_SaysItsContentsWereChecked()
    {
        (string archive, _) = MemberPerChunk(members: 5);
        await ShouldBeReadByAsync(DotNet, archive);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    // zlib checks a member's CRC-32 and size as it ends; a wrong one in a middle member is damage,
    // and damage .NET found is final: libarchive checks no gzip CRC.
    [Theory]
    [InlineData("crc", "test")]
    [InlineData("size", "test")]
    [InlineData("crc", "extract")]
    [InlineData("crc", "list")]
    public async Task AMiddleMembersTrailer_Wrong_IsAnError(string field, string operation)
    {
        (string archive, long[] memberEnds) = MemberPerChunk(members: 5);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes[memberEnds[1] - (field == "crc" ? 8 : 4)] ^= 0xFF;
        File.WriteAllBytes(archive, bytes);

        bool failed = operation switch
        {
            "test" => (await Service(DotNet).TestAsync([archive])).Errors.Count > 0,
            "extract" => (await ExtractAsync(archive)).Result.Errors.Count > 0,
            _ => !(await Service(DotNet).ListEntriesAsync(archive)).Success,
        };

        failed.Should().BeTrue();
    }

    // The same damage past an entry .NET declines ("d//a.bin": libarchive joins it as stored): the
    // archive goes to another backend, which checks no gzip CRC, so .NET reads the rest of the stream first.
    [Theory]
    [InlineData("test")]
    [InlineData("extract")]
    [InlineData("list")]
    public async Task AMiddleMembersTrailer_WrongPastADecline_IsAnError(string operation)
    {
        (string archive, long[] memberEnds) = MemberPerChunk(members: 5, first: "d//a.bin");
        await ShouldNotBeReadByDotNetAsync(archive);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes[memberEnds[2] - 8] ^= 0xFF;
        File.WriteAllBytes(archive, bytes);

        bool failed = operation switch
        {
            "test" => (await Service(DotNet).TestAsync([archive])).Errors.Count > 0,
            "extract" => (await ExtractAsync(archive)).Result.Errors.Count > 0,
            _ => !(await Service(DotNet).ListEntriesAsync(archive)).Success,
        };

        failed.Should().BeTrue();
    }

    [Theory]
    [InlineData("the trailer cut by 1")]
    [InlineData("the trailer cut by 8")]
    [InlineData("bytes after the last member")]
    [InlineData("8 zero bytes after the last member")]
    [InlineData("512 zero bytes after the last member")]
    public async Task Test_ATarGzOfAMemberPerChunk_LastTrailerNotRead_SaysOnlyTheStructureWasChecked(string damage)
    {
        (string archive, _) = MemberPerChunk(members: 5);
        byte[] bytes = File.ReadAllBytes(archive);
        bytes = damage switch
        {
            "the trailer cut by 1" => bytes[..^1],
            "the trailer cut by 8" => bytes[..^8],
            "8 zero bytes after the last member" => [.. bytes, .. new byte[8]],
            "512 zero bytes after the last member" => [.. bytes, .. new byte[512]],
            _ => [.. bytes, .. "PAKKO-JUNK"u8.ToArray()],
        };
        File.WriteAllBytes(archive, bytes);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Warnings.Should().Contain(w => w.Text != null && w.Text.Code == MessageCode.TestedStructureOnly);
    }

    // T-F610: a Test reads the archive once: the open's first pass reads the files too, with the
    // Test's progress and filter.
    [Fact]
    public async Task Test_InTheFirstPass_ReadsTheArchiveOnce()
    {
        (string archive, _) = MemberPerChunk(members: 3);
        var progress = new RecordingProgress();
        List<(string Name, bool IsFolder)> asked = [];
        bool Filter(string name, bool isFolder)
        {
            asked.Add((name, isFolder));
            return name != "b.bin";
        }

        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None,
            test: new DotNetTarReader.TestPass(progress, Filter, null));
        TestOutcome outcome = await reader.TestAsync(progress, Filter, null, CancellationToken.None);

        outcome.Should().Be(new TestOutcome(null, 80_000, NothingRead: false, ContentsChecked: true));
        asked.Should().BeEquivalentTo([("a.bin", false), ("b.bin", false), ("c.bin", false)]);
        progress.Reports.Should().NotBeEmpty();
        reader.Should().BeOfType<DotNetTarReader>().Which.Passes.Should().Be(1);
    }

    // T-F614: a List of an archive within the budget reads it once; its rows are the ones a second
    // pass gives, unsafe names, links and folders included.
    [Theory]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.GZip)]
    [InlineData(ArchiveFormat.Zstd)]
    public async Task List_WithinTheBudget_ReadsTheArchiveOnce_WithTheRowsASecondPassGives(ArchiveFormat codec)
    {
        string archive = OddEntries(codec);

        (List<ArchiveEntryInfo> once, int passesOnce) = await ListWithRowsAsync(archive, DotNetTarReader.OpenLimits.Default);
        (List<ArchiveEntryInfo> twice, int passesTwice) = await ListWithRowsAsync(archive, DotNetTarReader.OpenLimits.Default with { ListedRows = 0 });

        passesOnce.Should().Be(1);
        passesTwice.Should().Be(2);
        once.Should().Equal(twice);
        once.Select(r => r.Path).Should().Equal("../evil.txt", "/abs.txt", "d", "d/a.txt", "link");
    }

    // T-F614: past the budget, in rows or in name characters, the rows are dropped and the listing
    // reads the archive again: the same rows, in the same order.
    [Theory]
    [InlineData(4, DotNetTarReader.ListNameCharsKept)]
    [InlineData(DotNetTarReader.ListRowsKept, 12L)]
    public async Task List_PastTheBudget_ReadsTheArchiveAgain_WithTheSameRows(int rows, long nameChars)
    {
        string archive = OddEntries(ArchiveFormat.GZip);

        (List<ArchiveEntryInfo> kept, _) = await ListWithRowsAsync(archive, DotNetTarReader.OpenLimits.Default);
        (List<ArchiveEntryInfo> again, int passes) = await ListWithRowsAsync(
            archive, DotNetTarReader.OpenLimits.Default with { ListedRows = rows, ListedNameChars = nameChars });

        passes.Should().Be(2);
        again.Should().Equal(kept);
    }

    // T-F614: exactly at the budget the rows are still kept.
    [Fact]
    public async Task List_ExactlyAtTheBudget_ReadsTheArchiveOnce()
    {
        string archive = OddEntries(ArchiveFormat.Tar);
        int chars = "../evil.txt/abs.txtdd/a.txtlink".Length;

        (_, int passes) = await ListWithRowsAsync(archive, DotNetTarReader.OpenLimits.Default with { ListedRows = 5, ListedNameChars = chars });

        passes.Should().Be(1);
    }

    // T-F614: a cancel while the kept rows are handed out stops the listing, as it stops a pass.
    [Fact]
    public async Task List_CancelledWhileTheKeptRowsGoOut_Throws()
    {
        string archive = OddEntries(ArchiveFormat.GZip);
        DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
            archive, ArchiveFormat.GZip, _temp.Path, DotNetTarReader.FirstPassKeeps.ListRows, CancellationToken.None);
        using DotNetTarReader reader = opening.Reader!;
        using var cts = new CancellationTokenSource();
        List<string> seen = [];

        Func<Task> list = () => reader.ListAsync(row =>
        {
            seen.Add(row.Path);
            cts.Cancel();
        }, cts.Token);

        await list.Should().ThrowAsync<OperationCanceledException>();
        seen.Should().ContainSingle();
    }

    // T-F614: only a List's open keeps rows; an extraction's (with its catalog) and a Test's never hold
    // them as well.
    [Fact]
    public async Task OnlyAListsOpen_KeepsRows()
    {
        string archive = OddEntries(ArchiveFormat.GZip);

        using ISandboxedArchiveReader listing = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None, listing: true);
        using ISandboxedArchiveReader extracting = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: true, new ReaderChoice(null, ThisTarExe), CancellationToken.None, destination: _temp.Path);
        using ISandboxedArchiveReader testing = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None, test: new DotNetTarReader.TestPass(null, null, null));
        using ISandboxedArchiveReader plain = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None);

        listing.Should().BeOfType<DotNetTarReader>().Which.KeepsRows.Should().BeTrue();
        extracting.Should().BeOfType<DotNetTarReader>().Which.KeepsRows.Should().BeFalse();
        testing.Should().BeOfType<DotNetTarReader>().Which.KeepsRows.Should().BeFalse();
        plain.Should().BeOfType<DotNetTarReader>().Which.KeepsRows.Should().BeFalse();
    }

    // Misuse: a List's open with an extraction's or a Test's purpose means nothing; it is refused.
    [Fact]
    public async Task AListsOpen_WithAnotherPurpose_Throws()
    {
        string archive = OddEntries(ArchiveFormat.GZip);

        Func<Task> extracting = () => ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: true, new ReaderChoice(null, ThisTarExe), CancellationToken.None, listing: true);
        Func<Task> testing = () => ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None,
            test: new DotNetTarReader.TestPass(null, null, null), listing: true);

        await extracting.Should().ThrowAsync<ArgumentException>();
        await testing.Should().ThrowAsync<ArgumentException>();
    }

    // T-F614: rows kept before .NET declines the archive never reach the listing: it is the other
    // backend's alone, each entry once.
    [Fact]
    public async Task List_ADeclineAfterRowsWereKept_ListsEachEntryOnce()
    {
        string archive = Write(ArchiveFormat.GZip, w =>
        {
            w.WriteEntry(Entry("a.txt", "A"));
            w.WriteEntry(Entry("b.txt", "B"));
            w.WriteEntry(Entry("d//c.txt", "C"));
        });
        await ShouldNotBeReadByDotNetAsync(archive);

        ArchiveListResult list = await Service(DotNet).ListEntriesAsync(archive);

        list.Success.Should().BeTrue();
        list.Entries.Select(e => e.Path).Should().OnlyHaveUniqueItems().And.Contain(["a.txt", "b.txt"]);
    }

    // Misuse: a Test of a reader opened without its TestPass would read nothing; it is refused.
    [Fact]
    public async Task Test_OfAReaderOpenedWithoutTheTestPass_Throws()
    {
        (string archive, _) = MemberPerChunk(members: 3);
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None);

        Func<Task> test = () => reader.TestAsync(null, null, null, CancellationToken.None);

        await test.Should().ThrowAsync<InvalidOperationException>();
    }

    // T-F610: a decline after .NET read files in its first pass sends the archive to another backend,
    // which tests it from the start: the outcome is that backend's, the filter asked again by it.
    [Fact]
    public async Task Test_ADeclineAfterFilesWereRead_IsTestedByTheOtherBackend()
    {
        string archive = Write(ArchiveFormat.GZip, w =>
        {
            w.WriteEntry(Entry("a.txt", new string('a', 70_000)));
            w.WriteEntry(Entry("b.txt", "B"));
            w.WriteEntry(Entry("d//c.txt", "C"));
        });
        await ShouldNotBeReadByDotNetAsync(archive);
        List<string> asked = [];

        ArchiveResult result = await Service(DotNet).TestAsync([archive], entryFilter: (name, _) =>
        {
            asked.Add(name);
            return true;
        });

        result.Errors.Should().BeEmpty();
        asked.Should().Contain(["a.txt", "b.txt"]);
    }

    // T-F610: an unsafe name is refused by the Test as before; the first pass reading files before
    // it changes nothing.
    [Fact]
    public async Task Test_AnUnsafeNameAfterAFile_IsAnError()
    {
        string archive = Write(ArchiveFormat.GZip, w =>
        {
            w.WriteEntry(Entry("a.txt", new string('a', 70_000)));
            w.WriteEntry(Entry("../evil.txt", "E"));
        });

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Errors.Should().NotBeEmpty();
    }

    // T-F610: data damage found while a Test reads in the first pass is the Test's answer, never a
    // reason to leave the archive to another backend.
    [Theory]
    [InlineData("cut in data")]
    [InlineData("a gzip member's CRC")]
    public async Task Test_DamageInTheFirstPass_IsAnError(string damage)
    {
        string archive = Damaged(damage);

        ArchiveResult result = await Service(DotNet).TestAsync([archive]);

        result.Errors.Should().NotBeEmpty();
    }

    // --- Concurrency / recovery: a cancel mid-entry leaves nothing behind ---

    [Fact]
    public async Task Extract_CancelledMidEntry_Throws_NothingLands_NoWorkFolderLeft()
    {
        string archive = Write(ArchiveFormat.Zstd, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(Pattern(64 << 20)) }));
        string dest = Path.Combine(_temp.Path, "dest");
        using var cancel = new CancellationTokenSource();
        var progress = new CancelOnFirstBytes(cancel);

        Func<Task> extract = () => Service(DotNet).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        }, progress, cancel.Token);

        await extract.Should().ThrowAsync<OperationCanceledException>();
        progress.Cancelled.Should().BeTrue("the cancel came while the entry was being copied");
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
        Directory.GetDirectories(_temp.Path, Archiver.Core.IO.WorkRoot.Prefix + "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // T-F578's gate, as ZIP's extraction awaits it: the copy stops between chunks, the report says
    // it can pause while bytes move, and the run resumes to the whole file.
    [Fact]
    public async Task Extract_PausedMidEntry_StopsCopying_ThenResumesToTheWholeFile()
    {
        byte[] data = Pattern(64 << 20);
        string archive = Write(ArchiveFormat.Zstd, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(data) }));
        string dest = Path.Combine(_temp.Path, "dest");
        var gate = new PauseGate();
        var progress = new PauseOnFirstBytes(gate);

        Task<ArchiveResult> extract = Service(DotNet).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, Pause = gate,
        }, progress);
        await WaitForWaiterAsync(gate);
        long bytesWhenPaused = progress.Bytes;
        extract.IsCompleted.Should().BeFalse("the copy waits on the gate");
        gate.Resume();
        ArchiveResult result = await extract.WaitAsync(TimeSpan.FromMinutes(2));

        result.Errors.Should().BeEmpty();
        progress.SawCanPause.Should().BeTrue("bytes were moving under a gate the reader awaits");
        bytesWhenPaused.Should().BeLessThan(data.Length);
        File.ReadAllBytes(Path.Combine(dest, "big.bin")).Should().Equal(data);
    }

    [Fact]
    public async Task Extract_PausedThenCancelled_Throws_NothingLands()
    {
        string archive = Write(ArchiveFormat.Zstd, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(Pattern(64 << 20)) }));
        string dest = Path.Combine(_temp.Path, "dest");
        var gate = new PauseGate();
        using var cancel = new CancellationTokenSource();

        Task<ArchiveResult> extract = Service(DotNet).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, Pause = gate,
        }, new PauseOnFirstBytes(gate), cancel.Token);
        await WaitForWaiterAsync(gate);
        await cancel.CancelAsync();

        Func<Task> wait = () => extract;
        await wait.Should().ThrowAsync<OperationCanceledException>();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // T-F583: Test of an archive .NET reads awaits the gate as extraction does, through the router the
    // App and Explorer call.
    [Fact]
    public async Task Test_PausedMidEntry_StopsReading_ThenResumesAndPasses()
    {
        byte[] data = Pattern(64 << 20);
        string archive = Write(ArchiveFormat.Zstd, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(data) }));
        var gate = new PauseGate();
        var progress = new PauseOnFirstBytes(gate);
        IExtractionRouter router = await PakkoServices.Create(new GroupPolicyOptions()).CreateExtractionRouterAsync();

        Task<ArchiveResult> test = router.TestAsync([archive], progress, pause: gate);
        await WaitForWaiterAsync(gate);
        long bytesWhenPaused = progress.Bytes;
        test.IsCompleted.Should().BeFalse("the read waits on the gate");
        gate.Resume();
        ArchiveResult result = await test.WaitAsync(TimeSpan.FromMinutes(2));

        result.Errors.Should().BeEmpty();
        progress.SawCanPause.Should().BeTrue("bytes were read under a gate the reader awaits");
        bytesWhenPaused.Should().BeLessThan(data.Length);
    }

    // T-F622: a pause in a tar.xz leaves the helper blocked on the pipe it fills; its job limits processor
    // time, not the clock, so the read goes on after the pause.
    [Fact]
    public async Task Test_ATarXzPausedMidEntry_ResumesAndPasses()
    {
        HelperSetup helper = HelperReaderTests.SharedSetup;
        if (HelperFormats.HeadArgumentsFor(ArchiveFormat.Xz, helper.Capabilities) is null)
            return;
        // Bytes xz cannot shrink: progress follows the compressed file, which then has room for a pause.
        byte[] data = new byte[16 << 20];
        new Random(622).NextBytes(data);
        string tar = Write(ArchiveFormat.Tar, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(data) }));
        string archive = ExternalTarFixtureBuilder.CompressRaw(tar, "-J");
        var gate = new PauseGate();
        var progress = new PauseOnFirstBytes(gate);
        var service = new TarSandboxedService(new GroupPolicyOptions()) { Helper = helper, InProcessReading = true };

        Task<ArchiveResult> test = service.TestAsync([archive], progress, pause: gate);
        await WaitForWaiterAsync(gate);
        await Task.Delay(TimeSpan.FromSeconds(2));
        test.IsCompleted.Should().BeFalse("the read waits on the gate");
        gate.Resume();
        ArchiveResult result = await test.WaitAsync(TimeSpan.FromMinutes(2));

        result.Errors.Should().BeEmpty();
        progress.SawCanPause.Should().BeTrue(".NET reads the tar, so Pause stops the work");
    }

    [Fact]
    public async Task Test_PausedThenCancelled_Throws()
    {
        string archive = Write(ArchiveFormat.Zstd, w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "big.bin") { DataStream = new MemoryStream(Pattern(64 << 20)) }));
        var gate = new PauseGate();
        using var cancel = new CancellationTokenSource();
        IExtractionRouter router = await PakkoServices.Create(new GroupPolicyOptions()).CreateExtractionRouterAsync();

        Task<ArchiveResult> test = router.TestAsync([archive], new PauseOnFirstBytes(gate), pause: gate, cancellationToken: cancel.Token);
        await WaitForWaiterAsync(gate);
        await cancel.CancelAsync();

        Func<Task> wait = () => test;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task WaitForWaiterAsync(PauseGate gate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (gate.WaitingCount < 1)
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, deadline.Token);
        }
    }

    // --- Availability: offered on any Windows, Group Policy still first ---

    [Theory]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.GZip)]
    [InlineData(ArchiveFormat.Zstd)]
    public void TheFormatsDotNetReads_AreOpen_WithNoTarExeAtAll(ArchiveFormat format)
    {
        ArchiveFormatPolicy.GetRefusalReason(format, new TarCapabilities(), new GroupPolicyOptions()).Should().BeNull();
        ArchiveFormatPolicy.TarReadableRegistryNames(new TarCapabilities()).Should().Contain(ArchiveFormatRegistryNames.ToRegistryName(format));
        ArchiveFormatPolicy.GetRefusalReason(format, new TarCapabilities(), new GroupPolicyOptions { DisableTarExtraction = true }).Should().NotBeNull();
    }

    [Fact]
    public void TheFormatsDotNetDoesNotRead_StillNeedTarExe()
    {
        ArchiveFormatPolicy.GetRefusalReason(ArchiveFormat.Xz, new TarCapabilities(), new GroupPolicyOptions()).Should().NotBeNull();
        ArchiveFormatPolicy.GetTarCreationRefusalReason(ArchiveContainerFormat.TarXz, SevenZipMethod.Lzma2, new TarCapabilities())
            .Should().NotBeNull("xz is written by the helper or tar.exe only");
    }

    // --- Harness ---

    private static string Text(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    private static byte[] Pattern(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)((i * 31) ^ (i >> 9));
        return bytes;
    }

    private static PaxTarEntry Entry(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)), ModificationTime = DateTimeOffset.FromUnixTimeSeconds(Mtime2001) };

    private string Write(ArchiveFormat codec, Action<TarWriter> fill)
    {
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + codec switch
        {
            ArchiveFormat.GZip => ".tar.gz",
            ArchiveFormat.Zstd => ".tar.zst",
            _ => ".tar",
        });
        using FileStream file = File.Create(path);
        using Stream compressed = codec switch
        {
            ArchiveFormat.GZip => new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true),
            ArchiveFormat.Zstd => new ZstandardStream(file, new ZstandardCompressionOptions { AppendChecksum = true }, leaveOpen: true),
            _ => new MemoryStream(),
        };
        using (var writer = new TarWriter(codec == ArchiveFormat.Tar ? file : compressed, TarEntryFormat.Pax, leaveOpen: true))
            fill(writer);
        return path;
    }

    // A tar of three files cut into equal slices, each its own gzip member, as ChunkedCompressionStream
    // writes; with where each member ends in the file.
    private (string Path, long[] MemberEnds) MemberPerChunk(int members, string first = "a.bin")
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (string name in new[] { first, "b.bin", "c.bin" })
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Pattern(40_000)) });
        }
        byte[] all = tar.ToArray();
        string path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N")[..8] + ".tar.gz");
        long[] ends = new long[members];
        using (FileStream file = File.Create(path))
        {
            int slice = (all.Length + members - 1) / members;
            for (int i = 0; i < members; i++)
            {
                int start = Math.Min(i * slice, all.Length);
                using (var member = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                    member.Write(all, start, Math.Min(slice, all.Length - start));
                ends[i] = file.Position;
            }
        }
        return (path, ends);
    }

    // T-F614: what a listing shows as it is and what it skips: unsafe names, a link, a folder, a "./"
    // prefix, a global header with a harmless key, and "./" alone (an empty path).
    private string OddEntries(ArchiveFormat codec) => Write(codec, w =>
    {
        w.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "c" }));
        w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
        w.WriteEntry(Entry("../evil.txt", "E"));
        w.WriteEntry(Entry("/abs.txt", "A"));
        w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "d/") { ModificationTime = DateTimeOffset.FromUnixTimeSeconds(Mtime2001) });
        w.WriteEntry(Entry("./d/a.txt", new string('a', 3000)));
        w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "d/a.txt" });
    });

    private async Task<(List<ArchiveEntryInfo> Rows, int Passes)> ListWithRowsAsync(string archive, DotNetTarReader.OpenLimits limits)
    {
        DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
            archive, ArchiveFormatDetector.Detect(archive), _temp.Path, DotNetTarReader.FirstPassKeeps.ListRows, CancellationToken.None, new DotNetTarReader.OpenExtras(Limits: limits));
        opening.Reader.Should().NotBeNull(".NET reads {0}", archive);
        using DotNetTarReader reader = opening.Reader!;
        List<ArchiveEntryInfo> rows = [];
        ArchiveListSummary summary = await reader.ListAsync(rows.Add, CancellationToken.None);
        summary.Success.Should().BeTrue();
        summary.Count.Should().Be(rows.Count);
        return (rows, reader.Passes);
    }

    private string TwoEntries(ArchiveFormat codec) => Write(codec, w =>
    {
        w.WriteEntry(Entry("a.txt", new string('a', 5000)));
        w.WriteEntry(Entry("b.txt", "B"));
    });

    private string Damaged(string damage)
    {
        string sound = Write(damage.Contains("gzip", StringComparison.Ordinal) ? ArchiveFormat.GZip : damage.Contains("zstd", StringComparison.Ordinal) ? ArchiveFormat.Zstd : ArchiveFormat.Tar, w =>
        {
            w.WriteEntry(Entry("a.txt", new string('a', 5000)));
            w.WriteEntry(Entry("b.txt", "B"));
        });
        byte[] bytes = File.ReadAllBytes(sound);
        int second = SecondHeader(bytes);
        switch (damage)
        {
            // .NET 11 refuses a GNU long-name or pax header over 1 MiB with InvalidOperationException
            // (the opus review, 2026-12-06).
            case "a long name past 1 MiB":
                bytes = [.. OversizedHeader((byte)'L'), .. bytes];
                break;
            case "a pax header past 1 MiB":
                bytes = [.. OversizedHeader((byte)'x'), .. bytes];
                break;
            case "cut in data":
                bytes = bytes[..(second - 1024 - 100)];
                break;
            case "cut in a header":
                bytes = bytes[..(second + 100)];
                break;
            case "the last entry cut":
                bytes = bytes[..(second + 512)];
                break;
            case "a header's checksum":
                bytes[second + 148] = (byte)'7';
                break;
            case "a forged size":
                Encoding.ASCII.GetBytes("77777777777").CopyTo(bytes, second + 124);
                FixChecksum(bytes, second);
                break;
            case "a gzip member's CRC":
                bytes[^6] ^= 0xFF;
                break;
            case "a zstd checksum":
                bytes[^1] ^= 0xFF;
                break;
            default:
                bytes[bytes.Length / 2] ^= 0xFF;
                break;
        }
        string path = sound + ".damaged" + Path.GetExtension(sound);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // A header of the given type whose 2 MiB of data are all 'a', and the data.
    private static byte[] OversizedHeader(byte type)
    {
        const int size = 2 << 20;
        byte[] block = new byte[512 + size];
        Encoding.ASCII.GetBytes("././@LongLink").CopyTo(block, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(block, 100);
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0").CopyTo(block, 124);
        Encoding.ASCII.GetBytes(Convert.ToString(Mtime2001, 8).PadLeft(11, '0') + "\0").CopyTo(block, 136);
        block[156] = type;
        Encoding.ASCII.GetBytes(type == (byte)'L' ? "ustar  \0" : "ustar\000").CopyTo(block, 257);
        FixChecksum(block, 0);
        block.AsSpan(512).Fill((byte)'a');
        return block;
    }

    // The ustar header of b.txt (a plain tar's), or 0 in a compressed one.
    private static int SecondHeader(byte[] tar)
    {
        for (int at = 0; at + 512 <= tar.Length; at += 512)
        {
            if (tar[at + 156] == (byte)'0' && Encoding.ASCII.GetString(tar, at, 5) == "b.txt")
                return at;
        }
        return 0;
    }

    private static void FixChecksum(byte[] tar, int header)
    {
        for (int i = 0; i < 8; i++)
            tar[header + 148 + i] = (byte)' ';
        int sum = 0;
        for (int i = 0; i < 512; i++)
            sum += tar[header + i];
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, header + 148);
    }

    private static async Task ShouldNotBeReadByDotNetAsync(string archive)
    {
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, ThisTarExe), CancellationToken.None);
        reader.Should().NotBeOfType<DotNetTarReader>();
    }

    private async Task<(ArchiveResult Result, string Dest)> ExtractAsync(string archive)
    {
        string dest = Path.Combine(_temp.Path, "dest-" + Path.GetRandomFileName());
        ArchiveResult result = await Service(DotNet).ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
        });
        return (result, dest);
    }

    // Pauses once: a report after the test's Resume must not pause the run again, or it waits forever.
    // Synchronous (T-F162): every report lands before Report returns.
    private sealed class RecordingProgress : IProgress<ProgressReport>
    {
        public List<ProgressReport> Reports { get; } = [];

        public void Report(ProgressReport value) => Reports.Add(value);
    }

    private sealed class PauseOnFirstBytes(PauseGate gate) : IProgress<ProgressReport>
    {
        private bool _paused;
        public bool SawCanPause { get; private set; }
        public long Bytes { get; private set; }

        public void Report(ProgressReport value)
        {
            SawCanPause |= value.CanPause;
            Bytes = Math.Max(Bytes, value.BytesTransferred);
            if (!_paused && value.BytesTransferred > 0 && value.BytesTransferred < value.TotalBytes)
            {
                _paused = true;
                gate.Pause();
            }
        }
    }

    private sealed class CancelOnFirstBytes(CancellationTokenSource cancel) : IProgress<ProgressReport>
    {
        public bool Cancelled { get; private set; }

        public void Report(ProgressReport value)
        {
            if (Cancelled || value.BytesTransferred <= 0 || value.BytesTransferred >= value.TotalBytes)
                return;
            Cancelled = true;
            cancel.Cancel();
        }
    }
}
