using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F576 batch 4b: where the gate reads with the archive helper, what this system reads and writes is
// what the helper's probe found in archiveint.dll (the library tar.exe runs too), not a version line.
// A codec counts when it both reads and writes, as TarCapabilities says; RAR and 7z by their readers
// (a 7z whose method the DLL lacks is refused when it is read, the user's call of 2026-12-05).
public sealed class HelperCapabilitiesTests
{
    // PakkoW10's tar.exe --version names the same: "bsdtar 3.5.2 - libarchive 3.5.2 zlib/1.2.5.f-ipp".
    private const string Windows10Version = "libarchive 3.5.2 zlib/1.2.5.f-ipp";

    // PakkoW10's probe, 2026-12-05: zlib only, its bzip2/xz/lzma/lzip/zstd run external programs (-20/-30).
    private static readonly Dictionary<string, int?> Windows10 = new()
    {
        ["tar"] = 0, ["cpio"] = 0, ["7zip"] = 0, ["rar"] = 0, ["rar5"] = 0, ["cab"] = 0, ["gzip"] = 0, ["compress"] = 0,
        ["bzip2"] = -20, ["xz"] = -20, ["lzma"] = -20, ["lzip"] = -20, ["zstd"] = -20,
        ["w-pax_restricted"] = 0, ["w-7zip"] = 0, ["w-raw"] = 0, ["w-gzip"] = 0,
        ["w-bzip2"] = -20, ["w-xz"] = -30, ["w-lzma"] = -30, ["w-zstd"] = -20,
    };

    private static Dictionary<string, int?> Windows11() => new()
    {
        ["tar"] = 0, ["cpio"] = 0, ["7zip"] = 0, ["rar"] = 0, ["rar5"] = 0, ["cab"] = 0, ["gzip"] = 0, ["compress"] = 0,
        ["bzip2"] = 0, ["xz"] = 0, ["lzma"] = 0, ["lzip"] = 0, ["zstd"] = 0,
        ["w-pax_restricted"] = 0, ["w-7zip"] = 0, ["w-raw"] = 0, ["w-gzip"] = 0,
        ["w-bzip2"] = 0, ["w-xz"] = 0, ["w-lzma"] = 0, ["w-zstd"] = 0,
    };

    // --- Happy path ---

    [Fact]
    public void Windows11_EverythingTarExe389Has() =>
        HelperCapabilities.From(Windows11(), "libarchive 3.8.9 zlib/1.3.1 liblzma/5.4.3 bz2lib/1.0.8 libzstd/1.5.5")
            .Should().BeEquivalentTo(new TarCapabilities
            {
                Version = "3.8.9", SupportsGzip = true, SupportsBz2 = true, SupportsXz = true, SupportsLzma = true, SupportsZstd = true,
                SupportsLzip = true, SupportsCab = true, SupportsRar = true, Supports7z = true, SupportsBuiltInReaders = true,
            });

    [Fact]
    public void Windows10_ByWhatItsDllDoes_NotByItsVersionLine()
    {
        TarCapabilities caps = HelperCapabilities.From(Windows10, Windows10Version);

        caps.Should().BeEquivalentTo(new TarCapabilities
        {
            Version = "3.5.2", SupportsGzip = true, SupportsCab = true, SupportsRar = true, Supports7z = true, SupportsBuiltInReaders = true,
        }, "RAR by the DLL's readers, not by tar.exe's 3.7.0 threshold");
    }

    // --- Security & Boundary ---

    [Theory]
    [InlineData("bzip2")]
    [InlineData("w-bzip2")]
    public void ACodecThatOnlyReadsOrOnlyWrites_IsNotSupported(string missing)
    {
        Dictionary<string, int?> caps = Windows11();
        caps[missing] = -30;

        HelperCapabilities.From(caps, "libarchive 3.8.9").SupportsBz2.Should().BeFalse();
    }

    [Theory]
    [InlineData("rar")]
    [InlineData("rar5")]
    public void Rar_NeedsBothReaders(string missing)
    {
        Dictionary<string, int?> caps = Windows11();
        caps[missing] = -30;

        HelperCapabilities.From(caps, "libarchive 3.8.9").SupportsRar.Should().BeFalse();
    }

    [Fact]
    public void SevenZip_ReadsItsContainer_WithoutLzma()
    {
        Dictionary<string, int?> caps = Windows11();
        caps["xz"] = -20;

        HelperCapabilities.From(caps, "libarchive 3.8.9").Supports7z.Should().BeTrue();
    }

    [Fact]
    public void SevenZip_NeedsItsReader()
    {
        Dictionary<string, int?> caps = Windows11();
        caps["7zip"] = -30;

        HelperCapabilities.From(caps, "libarchive 3.8.9").Supports7z.Should().BeFalse();
    }

    [Fact]
    public void TheBuiltInReaders_NeedCpioAndCompress()
    {
        Dictionary<string, int?> caps = Windows11();
        caps["compress"] = -30;

        HelperCapabilities.From(caps, "libarchive 3.8.9").SupportsBuiltInReaders.Should().BeFalse();
    }

    // --- Misuse & Fool ---

    [Fact]
    public void AProbeWithNoLines_SupportsNothing_ButKeepsItsVersion() =>
        HelperCapabilities.From(new Dictionary<string, int?>(), "libarchive 3.8.9")
            .Should().BeEquivalentTo(new TarCapabilities { Version = "3.8.9", SupportsGzip = false });

    // --- Error path ---

    [Fact]
    public void ALineWithoutAResult_IsNotSupport()
    {
        Dictionary<string, int?> caps = Windows11();
        caps["gzip"] = null;

        HelperCapabilities.From(caps, "libarchive 3.8.9").SupportsGzip.Should().BeFalse();
    }

    [Fact]
    public void AVersionLineWithoutAVersion_IsNoVersion() =>
        HelperCapabilities.From(Windows11(), "archiveint").Version.Should().BeEmpty();
}
