using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

public sealed class ArchiveFormatDetectorTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string WriteBytes(string name, byte[] bytes)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Detect_ZipMagic_ReturnsZip()
    {
        string path = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Zip);
    }

    [Fact]
    public void Detect_GZipMagic_ReturnsGZip()
    {
        string path = WriteBytes("a.gz", [0x1F, 0x8B, 0x08, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.GZip);
    }

    [Fact]
    public void Detect_Bz2Magic_ReturnsBz2()
    {
        string path = WriteBytes("a.bz2", [0x42, 0x5A, 0x68, 0x39]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Bz2);
    }

    [Fact]
    public void Detect_RarMagic_ReturnsRar()
    {
        string path = WriteBytes("a.rar", [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Rar);
    }

    [Fact]
    public void Detect_SevenZipMagic_ReturnsSevenZip()
    {
        string path = WriteBytes("a.7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.SevenZip);
    }

    [Fact]
    public void Detect_XzMagic_ReturnsXz()
    {
        string path = WriteBytes("a.xz", [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Xz);
    }

    [Fact]
    public void Detect_ZstdMagic_ReturnsZstd()
    {
        string path = WriteBytes("a.zst", [0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Zstd);
    }

    [Fact]
    public void Detect_UstarMagicAtOffset257_ReturnsTar()
    {
        byte[] header = new byte[512];
        byte[] ustar = System.Text.Encoding.ASCII.GetBytes("ustar");
        Array.Copy(ustar, 0, header, 257, ustar.Length);
        string path = WriteBytes("a.tar", header);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Tar);
    }

    [Fact]
    public void Detect_UnrecognizedBytes_ReturnsUnknown()
    {
        string path = WriteBytes("a.bin", [1, 2, 3, 4, 5, 6, 7, 8]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Unknown);
    }

    [Fact]
    public void Detect_MissingFile_ReturnsUnknown()
    {
        ArchiveFormatDetector.Detect(Path.Combine(_temp.Path, "does_not_exist.zip")).Should().Be(ArchiveFormat.Unknown);
    }

    // T-F511: "x.zip " opens the twin "x.zip"; its type is not the named file's (-stx left the
    // named file out by the twin's type, where Core would refuse it by name).
    [Fact]
    public void Detect_NameWindowsTrims_DoesNotReadTheTwin()
    {
        File.WriteAllBytes(Path.Combine(_temp.Path, "x.zip"), [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);

        ArchiveFormatDetector.Detect(Path.Combine(_temp.Path, "x.zip ")).Should().Be(ArchiveFormat.Unknown);
    }

    // T-F180 (test-coverage audit): Detect() trusts only the leading signature bytes — by design,
    // per this file's own doc comment ("magic bytes only, no extension reliance"). A file with a
    // forged ZIP signature prepended to real 7z content therefore classifies as Zip, not SevenZip
    // — this test makes that known, accepted behavior explicit (not a bug) so a future reader
    // doesn't "fix" it into something inconsistent. The actual safety boundary this behavior
    // depends on is downstream, not here: ZipArchiveServiceExtractTests'
    // ExtractAsync_ZipMagicBytesButCorruptedContent_ReturnsArchiveError already proves the
    // unsandboxed ZIP path fails safely (ArchiveError, not a crash/hang/misbehavior) when content
    // behind a real ZIP signature isn't actually valid ZIP — so a format-confusion attempt never
    // gets to run 7z/rar content through the wrong (unsandboxed) extractor undetected.
    [Fact]
    public void Detect_ZipSignaturePrefixedOntoRealSevenZipContent_ClassifiesAsZipByDesignNotSevenZip()
    {
        byte[] sevenZipBody = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0, 1, 2, 3, 4];
        byte[] forged = [0x50, 0x4B, 0x03, 0x04, .. sevenZipBody];
        string path = WriteBytes("forged.zip", forged);

        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Zip,
            "detection reads only the leading signature by design — routing safety for mismatched " +
            "content is enforced downstream by the real ZIP parser rejecting non-ZIP bytes, not here");
    }

    // Complements Detect_UnrecognizedBytes_ReturnsUnknown: every existing signature test already
    // writes a magic-bytes-only fixture (no real archive body), so truncation-to-magic-bytes is
    // implicitly covered per format — this confirms a file that is ONLY a partial/ambiguous
    // signature (too short to complete any known check) still classifies deterministically to
    // Unknown rather than misfiring into a wrong format.
    [Fact]
    public void Detect_TooShortForAnySignatureCheck_ReturnsUnknown()
    {
        string path = WriteBytes("tiny.bin", [0x50, 0x4B]); // first 2 bytes of ZIP's 4-byte signature
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Unknown);
    }

    // T-F398: an .lzma (LZMA_Alone) stream has no magic number; the 13-byte header tar.exe's
    // --lzma writes (measured 2026-10-15): properties 0x5D, a 4 MiB dictionary, an unknown size.
    private static readonly byte[] LzmaAloneHeader =
        [0x5D, 0x00, 0x00, 0x40, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x33];

    [Theory]
    [InlineData("a.tar.lzma")]
    [InlineData("A.TAR.LZMA")]
    [InlineData("a.lzma")]
    [InlineData("slackware.tlz")] // T-F457: Slackware's .tlz is tar.lzma; an lzip .tlz has its magic
    public void Detect_LzmaAloneHeaderNamedLzma_ReturnsLzma(string name)
    {
        string path = WriteBytes(name, LzmaAloneHeader);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Lzma);
    }

    [Theory]
    [InlineData("a.bin")]
    [InlineData("a.zip")]
    [InlineData("a.lzma.bin")]
    public void Detect_LzmaAloneHeaderUnderAnotherName_ReturnsUnknown(string name)
    {
        string path = WriteBytes(name, LzmaAloneHeader);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Unknown);
    }

    [Fact]
    public void Detect_ZipNamedLzma_ReturnsZip()
    {
        string path = WriteBytes("renamed.tar.lzma", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Zip, "the bytes decide whenever they name a format");
    }

    [Fact]
    public void Detect_GZipNamedLzma_ReturnsGZip()
    {
        string path = WriteBytes("renamed.tar.lzma", [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.GZip);
    }

    // 225 = 9 * 5 * 5: lc, lp and pb cannot encode it, so no LZMA decoder accepts the stream.
    [Theory]
    [InlineData(0xE1)]
    [InlineData(0xFF)]
    public void Detect_NamedLzmaWithImpossibleProperties_ReturnsUnknown(byte properties)
    {
        byte[] bytes = [.. LzmaAloneHeader];
        bytes[0] = properties;
        string path = WriteBytes("a.tar.lzma", bytes);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Unknown);
    }

    [Fact]
    public void Detect_NamedLzmaShorterThanTheHeader_ReturnsUnknown()
    {
        string path = WriteBytes("a.tar.lzma", LzmaAloneHeader[..12]);
        ArchiveFormatDetector.Detect(path).Should().Be(ArchiveFormat.Unknown);
    }

    [Fact]
    public void Detect_MissingLzmaFile_ReturnsUnknown()
    {
        ArchiveFormatDetector.Detect(Path.Combine(_temp.Path, "missing.tar.lzma")).Should().Be(ArchiveFormat.Unknown);
    }

    [Theory]
    [InlineData("clip.zip")]
    [InlineData("clip.RAR")]
    [InlineData("clip.7z")]
    [InlineData("clip.tar")]
    [InlineData("clip.gz")]
    [InlineData("clip.tgz")]
    [InlineData("clip.bz2")]
    [InlineData("clip.tbz2")]
    [InlineData("clip.xz")]
    [InlineData("clip.txz")]
    [InlineData("clip.zst")]
    [InlineData("clip.tzst")]
    [InlineData("clip.lzma")]
    [InlineData("nested/path/clip.zip")]
    [InlineData("app.jar")]
    [InlineData("site.WAR")]
    [InlineData("enterprise.ear")]
    [InlineData("app.apk")]
    [InlineData("signed.asice")]
    [InlineData("signed.ASICS")]
    [InlineData("document.bdoc")]
    public void IsRecognizedArchiveExtension_RecognizedExtension_ReturnsTrue(string fileName)
    {
        ArchiveFormatDetector.IsRecognizedArchiveExtension(fileName).Should().BeTrue();
    }

    [Theory]
    [InlineData("clip.mp4")]
    [InlineData("clip.txt")]
    [InlineData("clip.exe")]
    [InlineData("clip")]
    [InlineData("")]
    public void IsRecognizedArchiveExtension_UnrecognizedExtension_ReturnsFalse(string fileName)
    {
        ArchiveFormatDetector.IsRecognizedArchiveExtension(fileName).Should().BeFalse();
    }

    // T-F212: the App decides whether Extract may run without reading the files.
    [Theory]
    [InlineData("a.zip", ArchiveFormat.Zip)]
    [InlineData("a.APK", ArchiveFormat.Zip)]
    [InlineData("a.tar", ArchiveFormat.Tar)]
    [InlineData("a.tar.gz", ArchiveFormat.GZip)]
    [InlineData("a.tgz", ArchiveFormat.GZip)]
    [InlineData("a.tbz2", ArchiveFormat.Bz2)]
    [InlineData("a.tbz", ArchiveFormat.Bz2)]
    [InlineData("a.txz", ArchiveFormat.Xz)]
    [InlineData("a.tzst", ArchiveFormat.Zstd)]
    [InlineData("a.lzma", ArchiveFormat.Lzma)]
    [InlineData("a.rar", ArchiveFormat.Rar)]
    [InlineData("a.7z", ArchiveFormat.SevenZip)]
    // T-F442: the read-only formats tar.exe opens.
    [InlineData("a.iso", ArchiveFormat.Iso)]
    [InlineData("a.CAB", ArchiveFormat.Cab)]
    [InlineData("a.cpio", ArchiveFormat.Cpio)]
    [InlineData("a.deb", ArchiveFormat.Ar)]
    [InlineData("a.ar", ArchiveFormat.Ar)]
    [InlineData("a.tar.Z", ArchiveFormat.Compress)]
    [InlineData("a.z", ArchiveFormat.Compress)]
    [InlineData("a.taz", ArchiveFormat.Compress)]
    [InlineData("a.tar.lz", ArchiveFormat.Lzip)]
    [InlineData("a.tlz", ArchiveFormat.Lzip)]
    [InlineData("a.lzip", ArchiveFormat.Lzip)]
    // The user, 2026-12-07: ".a" too - a static library is an ar archive.
    [InlineData("libc.a", ArchiveFormat.Ar)]
    [InlineData("installer.pkg", ArchiveFormat.Unknown)]
    [InlineData("a.txt", ArchiveFormat.Unknown)]
    [InlineData("folder", ArchiveFormat.Unknown)]
    public void FormatFromExtension_MapsEveryRecognizedExtension(string fileName, ArchiveFormat expected)
    {
        ArchiveFormatDetector.FormatFromExtension(fileName).Should().Be(expected);
    }

    [Fact]
    public void FormatFromExtension_KnowsEveryRecognizedExtension()
    {
        ArchiveFormatDetector.RecognizedExtensions
            .Should().OnlyContain(ext => ArchiveFormatDetector.FormatFromExtension("x" + ext) != ArchiveFormat.Unknown);
    }

    [Fact]
    public void IsRecognizedArchiveExtension_DoesNotTouchDisk()
    {
        // Unlike Detect(), this must work for a path that never existed on disk — it's used to
        // decide drill-down candidacy for an in-archive entry before anything is extracted.
        ArchiveFormatDetector.IsRecognizedArchiveExtension(Path.Combine(_temp.Path, "does_not_exist.zip")).Should().BeTrue();
    }

    // T-F113: synthetic, hand-crafted RAR5 block bytes — not full spec-valid archives, just
    // shaped exactly the way IsEncryptedRar reads them (verified field-by-field against real
    // WinRAR-encrypted fixtures via a throwaway Python probe; see DECISIONS.md's T-F113 entry).
    // Byte layout per block: CRC32(4, arbitrary) + HeaderSize(vint) + HeaderType(vint) + ...,
    // where HeaderSize counts bytes from HeaderType through the end of that block.
    private static readonly byte[] Rar5Sig = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    [Fact]
    public void IsEncryptedRar_PlainFileEntry_ReturnsFalse()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            // Main Archive Header (type 1): HeaderSize=1 covers just the HeaderType byte —
            // IsEncryptedRar never reads anything else from this block.
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
            // File Header (type 2): HeaderSize=6 (type+flags+extraAreaSize+3-byte extra area).
            // HeaderFlags=0x01 (extra area present). Extra area: one record, size=2 (type+data),
            // type=3 (arbitrary non-encryption type), data=0x00.
            0x00, 0x00, 0x00, 0x00, 0x06, 0x02, 0x01, 0x03, 0x02, 0x03, 0x00,
        ];
        string path = WriteBytes("plain.rar", bytes);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeFalse();
    }

    [Fact]
    public void IsEncryptedRar_FirstEntryHasEncryptionRecord_ReturnsTrue()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01, // Main Archive Header (type 1)
            // File Header (type 2), extra area's one record has type=1 (Encryption).
            0x00, 0x00, 0x00, 0x00, 0x06, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00,
        ];
        string path = WriteBytes("encrypted.rar", bytes);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeTrue();
    }

    [Fact]
    public void IsEncryptedRar_ArchiveEncryptionHeaderBlock_ReturnsTrue()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            // First block is type 4 (Archive encryption header) — presence alone means every
            // further header, including filenames, is encrypted. IsEncryptedRar returns true
            // without reading anything past the HeaderType field.
            0x00, 0x00, 0x00, 0x00, 0x01, 0x04,
        ];
        string path = WriteBytes("encrypted_headers.rar", bytes);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeTrue();
    }

    [Fact]
    public void IsRarHeaderEncrypted_DataOnlyEncryptionRecord_ReturnsFalse()
    {
        // Narrower than IsEncryptedRar — a data-only-encrypted first entry (Encryption record,
        // type 1) does not make headers/filenames unreadable, so this must return false even
        // though IsEncryptedRar(same bytes) returns true (see the test above).
        byte[] bytes =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01, // Main Archive Header (type 1)
            0x00, 0x00, 0x00, 0x00, 0x06, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00,
        ];
        string path = WriteBytes("data_only_encrypted.rar", bytes);
        ArchiveFormatDetector.IsRarHeaderEncrypted(path).Should().BeFalse();
    }

    [Fact]
    public void IsRarHeaderEncrypted_ArchiveEncryptionHeaderBlock_ReturnsTrue()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x04, // First block is type 4
        ];
        string path = WriteBytes("encrypted_headers2.rar", bytes);
        ArchiveFormatDetector.IsRarHeaderEncrypted(path).Should().BeTrue();
    }

    [Fact]
    public void IsRarHeaderEncrypted_PlainFileEntry_ReturnsFalse()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
            0x00, 0x00, 0x00, 0x00, 0x06, 0x02, 0x01, 0x03, 0x02, 0x03, 0x00,
        ];
        string path = WriteBytes("plain2.rar", bytes);
        ArchiveFormatDetector.IsRarHeaderEncrypted(path).Should().BeFalse();
    }

    [Fact]
    public void IsRarHeaderEncrypted_MissingFile_ReturnsFalse()
    {
        ArchiveFormatDetector.IsRarHeaderEncrypted(Path.Combine(_temp.Path, "does_not_exist.rar")).Should().BeFalse();
    }

    // T-F249: both checks read the whole file (File.ReadAllBytes) to parse a header in its first
    // bytes — a 1.5 GB RAR cost 1.5 GB of memory, and above 2 GB the read threw and the check
    // silently answered false. The file is extended with SetLength (no data written).
    [Fact]
    public void IsEncryptedRar_ArchiveOverTwoGiB_StillDetectedFromItsHeader()
    {
        byte[] header =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
            0x00, 0x00, 0x00, 0x00, 0x06, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00,
        ];
        string path = WriteBytes("huge.rar", header);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
            stream.SetLength(3L * 1024 * 1024 * 1024);

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool encrypted = ArchiveFormatDetector.IsEncryptedRar(path);
        bool headerEncrypted = ArchiveFormatDetector.IsRarHeaderEncrypted(path);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        encrypted.Should().BeTrue();
        headerEncrypted.Should().BeFalse();
        allocated.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public void IsEncryptedRar_VIntRunsPastTheData_ReturnsFalse()
    {
        // HeaderSize is a vint whose continuation bit never ends.
        string path = WriteBytes("vint.rar", [.. Rar5Sig, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF]);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeFalse();
    }

    // A hostile extra-area record size that overflows to a negative number used to move the
    // parse position backwards — a loop that never ends. Must answer (false) promptly.
    [Fact]
    public async Task IsEncryptedRar_NegativeRecordSize_ReturnsPromptly()
    {
        byte[] bytes =
        [
            .. Rar5Sig,
            0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
            // File Header: HeaderSize=10, type 2, flags 0x01, extra area size 7; the one record's
            // size is the 5-byte vint FB FF FF FF 0F = 0xFFFFFFFB, -5 as an int — exactly its own
            // length, so the next record starts where this one did.
            0x00, 0x00, 0x00, 0x00, 0x0A, 0x02, 0x01, 0x07, 0xFB, 0xFF, 0xFF, 0xFF, 0x0F, 0x03, 0x00,
        ];
        string path = WriteBytes("loop.rar", bytes);

        Task<bool> task = Task.Run(() => ArchiveFormatDetector.IsEncryptedRar(path));

        using var delayCancel = new CancellationTokenSource();
        (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5), delayCancel.Token))).Should().BeSameAs(task, "the parse must not loop");
        await delayCancel.CancelAsync();
        (await task).Should().BeFalse();
    }

    [Fact]
    public void IsEncryptedRar_TruncatedAfterSignature_ReturnsFalse()
    {
        string path = WriteBytes("truncated.rar", Rar5Sig);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeFalse();
    }

    [Fact]
    public void IsEncryptedRar_Rar4Signature_ReturnsFalse()
    {
        // Legacy RAR4 (7-byte signature, no version byte) is an accepted scope cut — not parsed.
        string path = WriteBytes("rar4.rar", [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0x00]);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeFalse();
    }

    [Fact]
    public void IsEncryptedRar_NotARarFile_ReturnsFalse()
    {
        string path = WriteBytes("a.zip", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        ArchiveFormatDetector.IsEncryptedRar(path).Should().BeFalse();
    }

    [Fact]
    public void IsEncryptedRar_MissingFile_ReturnsFalse()
    {
        ArchiveFormatDetector.IsEncryptedRar(Path.Combine(_temp.Path, "does_not_exist.rar")).Should().BeFalse();
    }
}
