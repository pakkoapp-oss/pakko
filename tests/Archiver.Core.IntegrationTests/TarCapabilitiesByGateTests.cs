using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F576 batch 4b: where the gate reads with the archive helper, the service reports what the helper's
/// probe found (TarCapabilities, the 7z writer), so Windows 10's 3.5.2 is judged by its DLL, not by
/// tar.exe's version line; where the gate reads with tar.exe, or has not decided in time, tar.exe answers.
/// </summary>
[Collection("TarSandbox")]
public sealed class TarCapabilitiesByGateTests
{
    private const ushort Amd64 = 0x8664;

    private static readonly string[] Windows10Failing = ["bzip2", "xz", "lzma", "lzip", "zstd", "w-bzip2", "w-xz", "w-lzma", "w-zstd"];

    // --- Happy path ---

    [Fact]
    public async Task OnWindows10sDll_RarAnd7zRead_TheExternalCodecsDoNot_And7zWrites()
    {
        TarSandboxedService service = Service(Probe("libarchive 3.5.2 zlib/1.2.5.f-ipp", Windows10Failing), writerTrusted: true);

        TarCapabilities caps = await service.KnownCapabilitiesAsync();

        caps.Version.Should().Be("3.5.2");
        caps.SupportsRar.Should().BeTrue("the DLL's RAR readers answered, whatever tar.exe 3.5.2's version line implies");
        caps.Supports7z.Should().BeTrue("the container reads; an LZMA 7z is refused when it is read");
        caps.SupportsXz.Should().BeFalse("the DLL runs an external program for xz");
        (await service.AskSevenZipWriterAsync()).Should().BeTrue("Deflate and Copy");
        ArchiveFormatPolicy.CreatableSevenZipMethods(caps).Should().Equal(SevenZipMethod.Deflate, SevenZipMethod.Copy);
    }

    [Fact]
    public async Task OnWindows11sDll_WithATrustedWriter_Writes7z_ByTheHelpersProbe()
    {
        TarSandboxedService service = Service(Probe("libarchive 3.8.9 zlib/1.3.1 liblzma/5.4.3 bz2lib/1.0.8 libzstd/1.5.5"), writerTrusted: true);

        (await service.KnownCapabilitiesAsync()).Supports7z.Should().BeTrue();
        (await service.AskSevenZipWriterAsync()).Should().BeTrue();
    }

    // --- Security & Boundary ---

    [Fact]
    public async Task UnderGroupPolicy_NothingIsProbed()
    {
        int probes = 0;
        var gate = new ArchiveintGate(new GroupPolicyOptions { DisableTarExtraction = true }, typeof(TarCapabilitiesByGateTests).Assembly.Location,
            NativeAmd64, (_, _) => { probes++; return Task.FromResult(Probe("libarchive 3.8.9")); });
        var service = new TarSandboxedService(new GroupPolicyOptions { DisableTarExtraction = true }, gate);

        (await service.DetectCapabilitiesAsync()).Should().BeEquivalentTo(new TarCapabilities());
        probes.Should().Be(0);
    }

    // --- Misuse & Fool ---

    [Fact]
    public async Task WhereTheGateReadsWithTarExe_TarExeAnswers()
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), Path.Combine(Path.GetTempPath(), "no-helper-" + Guid.NewGuid().ToString("N") + ".exe"));
        var service = new TarSandboxedService(new GroupPolicyOptions(), gate);

        TarCapabilities caps = await service.DetectCapabilitiesAsync();

        caps.Should().BeEquivalentTo(await TarSandboxedService.DetectCapabilitiesAsync(TarSandboxedService.TarExecutablePath));
    }

    // --- Error path ---

    [Fact]
    public async Task AGateStillProbing_AfterTheFirstWindowsPatience_LeavesTheAnswerToTarExe()
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), typeof(TarCapabilitiesByGateTests).Assembly.Location, NativeAmd64,
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Probe("libarchive 3.8.9"); }, TimeSpan.FromSeconds(60));
        var service = new TarSandboxedService(new GroupPolicyOptions(), gate);

        TarCapabilities caps = await service.DetectCapabilitiesAsync().WaitAsync(TimeSpan.FromSeconds(30));

        caps.Should().BeEquivalentTo(await TarSandboxedService.DetectCapabilitiesAsync(TarSandboxedService.TarExecutablePath));
    }

    // --- Harness ---

    private static readonly ArchiveintGate.HostChecks NativeAmd64 = new(() => Amd64, _ => Amd64, _ => true);

    private static TarSandboxedService Service(ArchiveHelperOutput probe, bool writerTrusted)
    {
        var gate = new ArchiveintGate(new GroupPolicyOptions(), typeof(TarCapabilitiesByGateTests).Assembly.Location, NativeAmd64,
            (_, _) => Task.FromResult(probe), writerProbe: (_, _) => Task.FromResult(writerTrusted));
        return new TarSandboxedService(new GroupPolicyOptions(), gate);
    }

    private static ArchiveHelperOutput Probe(string version, params string[] failing)
    {
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Probe);
        output.Feed(Encoding.ASCII.GetBytes("V " + Convert.ToHexString(Encoding.UTF8.GetBytes(version))));
        foreach (string name in (string[])["tar", "cpio", "7zip", "rar", "rar5", "cab", "iso9660", "ar", "raw", "gzip", "bzip2", "compress", "xz", "lzma", "lzip", "zstd",
            "w-pax_restricted", "w-7zip", "w-raw", "w-gzip", "w-bzip2", "w-xz", "w-lzma", "w-zstd"])
            output.Feed(Encoding.ASCII.GetBytes("C " + name + (failing.Contains(name) ? " -20" : " 0")));
        output.Feed("D"u8);
        output.Finish(0);
        return output;
    }
}
