using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F342 (the App and Explorer wave): what the tar.exe probe found, left where the Explorer
// extension reads it, because the extension cannot run the probe.
public sealed class TarCapabilitySnapshotTests : IDisposable
{
    private const string FullName = "PavloRybchenko.Pakko_1.8.1.7_x64__9hkd8feqeqbr4";
    private const string FamilyName = "PavloRybchenko.Pakko_9hkd8feqeqbr4";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "PakkoVerdictTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _tar;

    public TarCapabilitySnapshotTests()
    {
        Directory.CreateDirectory(_root);
        _tar = Path.Combine(_root, "tar.exe");
        File.WriteAllBytes(_tar, new byte[1234]);
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string PackageData()
    {
        string data = Path.Combine(_root, "Packages", FamilyName);
        Directory.CreateDirectory(data);
        return data;
    }

    private string VerdictPath() => Path.Combine(PackageData(), "LocalCache", TarCapabilitySnapshot.FileName);

    private string Expected(bool canCreate) =>
        $"{new FileInfo(_tar).Length};{File.GetLastWriteTimeUtc(_tar).ToFileTimeUtc()};{(canCreate ? 1 : 0)}";

    // T-F511 PR 2: a run killed between writing its temp file and the move left it in the package's
    // LocalCache for good. The next write sweeps it once its owner is gone; v1.10's unowned
    // "<verdict>.<guid>.tmp" goes once it is a day old.
    [Fact]
    public void TryWrite_TempFileOfAKilledRun_IsSwept()
    {
        string path = VerdictPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string machine = TempOwner.CurrentTag.Split('-')[0];
        string dead = $"{path}.{machine}-{int.MaxValue}-1-{Guid.NewGuid():N}.tmp";
        string legacy = $"{path}.{Guid.NewGuid():N}.tmp";
        string young = $"{path}.{Guid.NewGuid():N}.tmp";
        foreach (string file in (string[])[dead, legacy, young])
            File.WriteAllText(file, "1;2;0");
        File.SetCreationTimeUtc(legacy, DateTime.UtcNow.AddDays(-2));

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true).Should().BeTrue();

        File.Exists(dead).Should().BeFalse();
        File.Exists(legacy).Should().BeFalse();
        File.Exists(young).Should().BeTrue("an unowned file is removed by age only: it may be a v1.10 run's, still writing");
        File.ReadAllText(path).Should().Be(Expected(canCreate: true));
    }

    [Fact]
    public void Format_IsSizeTimeAndOneDigit()
    {
        TarCapabilitySnapshot.Format(1234, 133_000_000_000_000_000, canCreate: false)
            .Should().Be("1234;133000000000000000;0");
        TarCapabilitySnapshot.Format(1, 2, canCreate: true).Should().Be("1;2;1");
    }

    // T-F403: the formats tar.exe reads follow, by their Group Policy names, for the Explorer menu.
    [Fact]
    public void Format_WithReadableFormats_AddsThemAsAFourthField() =>
        TarCapabilitySnapshot.Format(1, 2, canCreate: false, ["tar", "gzip", "rar"]).Should().Be("1;2;0;tar,gzip,rar");

    [Theory]
    [InlineData("bsdtar 3.5.2 - libarchive 3.5.2 zlib/1.2.5.f-ipp ", "tar,gzip,zstd,iso,cab,cpio,ar,compress")]
    [InlineData("bsdtar 3.8.4 - libarchive 3.8.4 zlib/1.2.5.f-ipp cng/2.0 libb2/bundled ", "tar,gzip,zstd,rar,sevenzip,iso,cab,cpio,ar,compress")]
    [InlineData("bsdtar 3.8.8 - libarchive 3.8.8 zlib/1.2.13 liblzma/5.8.1 bz2lib/1.0.8 libzstd/1.5.7",
        "tar,gzip,bz2,xz,zstd,lzma,rar,sevenzip,iso,cab,cpio,ar,compress,lzip")]
    public void ReadableNames_FollowCoresRule(string version, string expected) =>
        string.Join(',', ArchiveFormatPolicy.TarReadableRegistryNames(TarVersionParser.Parse(version))).Should().Be(expected);

    [Fact]
    public void TryWrite_WithCapabilities_RecordsWhatTarReads()
    {
        string path = TarCapabilitySnapshotPath();
        TarCapabilities zlibOnly = TarVersionParser.Parse("bsdtar 3.5.2 - libarchive 3.5.2 zlib/1.2.5.f-ipp ");

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: false, zlibOnly).Should().BeTrue();

        File.ReadAllText(path).Should().Be(Expected(false) + ";tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    private string TarCapabilitySnapshotPath() => Path.Combine(PackageData(), "LocalCache", TarCapabilitySnapshot.FileName);

    private static readonly TarCapabilities ZlibOnly = TarVersionParser.Parse("bsdtar 3.5.2 - libarchive 3.5.2 zlib/1.2.5.f-ipp ");

    // T-F403: the Shell and pakko leave what tar.exe reads without asking about the 7z writer;
    // "not asked" is "?", never "no", so the menu does not hide Add to name.7z on it.
    [Fact]
    public void TryWrite_NoAnswerButCapabilities_WritesAQuestionMark()
    {
        string path = TarCapabilitySnapshotPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null, ZlibOnly).Should().BeTrue();

        File.ReadAllText(path).Should().Be($"{new FileInfo(_tar).Length};{File.GetLastWriteTimeUtc(_tar).ToFileTimeUtc()};?;tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryWrite_NoAnswer_KeepsTheAnswerRecordedForThisTar(bool canCreate)
    {
        string path = TarCapabilitySnapshotPath();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: canCreate).Should().BeTrue();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null, ZlibOnly).Should().BeTrue();

        File.ReadAllText(path).Should().Be(Expected(canCreate) + ";tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    [Fact]
    public void TryWrite_NoAnswer_DoesNotKeepTheAnswerOfAnotherTar()
    {
        string path = TarCapabilitySnapshotPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "1;2;0;tar");

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null, ZlibOnly).Should().BeTrue();

        File.ReadAllText(path).Should().EndWith(";?;tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    // No version: tar.exe gave no answer, which says nothing about what it reads.
    [Fact]
    public void TryWrite_NoAnswerAndNoVersion_WritesNothing()
    {
        string path = TarCapabilitySnapshotPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null, new TarCapabilities()).Should().BeFalse();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null).Should().BeFalse();

        File.Exists(path).Should().BeFalse();
    }

    // A current snapshot costs no tar.exe run; a missing or stale one is written from a probe.
    [Fact]
    public async Task RecordIfStale_ProbesAndWritesOnlyWhenTheSnapshotIsNotCurrent()
    {
        string path = TarCapabilitySnapshotPath();
        int probes = 0;
        Task<TarCapabilities> Probe() { probes++; return Task.FromResult(ZlibOnly); }

        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions(), path, _tar, Probe)).Should().BeTrue();
        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions(), path, _tar, Probe)).Should().BeFalse();

        probes.Should().Be(1);
        File.ReadAllText(path).Should().EndWith(";?;tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    [Fact]
    public async Task RecordIfStale_TarDisabledOrNoPackage_DoesNotProbe()
    {
        int probes = 0;
        Task<TarCapabilities> Probe() { probes++; return Task.FromResult(ZlibOnly); }

        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions { DisableTarExtraction = true }, TarCapabilitySnapshotPath(), _tar, Probe))
            .Should().BeFalse();
        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions(), null, _tar, Probe)).Should().BeFalse();

        probes.Should().Be(0);
    }

    [Fact]
    public void IsCurrent_OnlyForASnapshotOfThisTarThatListsWhatItReads()
    {
        string path = TarCapabilitySnapshotPath();
        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeFalse();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true).Should().BeTrue();
        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeFalse("an older line has no list of formats");

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true, ZlibOnly).Should().BeTrue();
        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeTrue();

        File.WriteAllText(path, "1;2;1;tar,gzip");
        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeFalse("it names another tar.exe");
    }

    // T-F442: every tar.exe whose version line parses reads ISO, so a list without iso was written
    // by a Pakko before T-F442; kept, the menu would hide every new format until the App ran.
    [Fact]
    public async Task RecordIfStale_ListFromBeforeTheReadOnlyFormats_IsRewritten()
    {
        string path = TarCapabilitySnapshotPath();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true, ZlibOnly).Should().BeTrue();
        string current = File.ReadAllText(path);
        File.WriteAllText(path, current[..current.LastIndexOf(';')] + ";tar,gzip,bz2,xz,rar,sevenzip");
        int probes = 0;
        Task<TarCapabilities> Probe() { probes++; return Task.FromResult(ZlibOnly); }

        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeFalse();
        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions(), path, _tar, Probe)).Should().BeTrue();

        probes.Should().Be(1);
        File.ReadAllText(path).Should().EndWith(";1;tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    // T-F579: .NET reads tar, gzip and zstd on every Windows, so a list without zstd (Windows 10's
    // tar.exe 3.5.2, written by a Pakko before T-F579) would hide tar.zst from the menu until tar.exe changed.
    [Fact]
    public async Task RecordIfStale_ListFromBeforeDotNetReading_IsRewritten()
    {
        string path = TarCapabilitySnapshotPath();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true, ZlibOnly).Should().BeTrue();
        string current = File.ReadAllText(path);
        File.WriteAllText(path, current[..current.LastIndexOf(';')] + ";tar,gzip,iso,cab,cpio,ar,compress");

        TarCapabilitySnapshot.IsCurrent(path, _tar).Should().BeFalse();
        (await TarCapabilitySnapshot.RecordIfStaleAsync(new GroupPolicyOptions(), path, _tar, () => Task.FromResult(ZlibOnly))).Should().BeTrue();

        File.ReadAllText(path).Should().EndWith(";1;tar,gzip,zstd,iso,cab,cpio,ar,compress");
    }

    [Fact]
    public void PathFor_PackageFolder_IsTheFamilysLocalCache()
    {
        string data = PackageData();

        TarCapabilitySnapshot.PathFor(Path.Combine(@"C:\Program Files\WindowsApps", FullName), _root)
            .Should().Be(Path.Combine(data, "LocalCache", TarCapabilitySnapshot.FileName));
    }

    [Theory]
    [InlineData(@"C:\src\pakko\bin\Release")]
    [InlineData(@"C:\Program Files\WindowsApps\Name_1.0.0.0_x64_9hkd8feqeqbr4")]
    [InlineData(@"C:\Program Files\WindowsApps\_1.0.0.0_x64__9hkd8feqeqbr4")]
    [InlineData(@"C:\Program Files\WindowsApps\Name_1.0.0.0_x64__")]
    [InlineData(@"C:\Program Files\WindowsApps\Name_1.0.0.0_x64__a_b")]
    [InlineData(@"C:\Program Files\WindowsApps\..\.._1_x64__..")]
    [InlineData("")]
    public void PathFor_NotAPackageFolder_IsNull(string moduleDirectory)
    {
        PackageData();

        TarCapabilitySnapshot.PathFor(moduleDirectory, _root).Should().BeNull();
    }

    [Fact]
    public void PathFor_FamilyHasNoDataFolder_IsNull()
    {
        TarCapabilitySnapshot.PathFor(Path.Combine(@"C:\Program Files\WindowsApps", FullName), _root).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryWrite_WritesTheVerdictAndLeavesNoTempFile(bool canCreate)
    {
        string path = VerdictPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: canCreate).Should().BeTrue();

        File.ReadAllText(path).Should().Be(Expected(canCreate));
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().Equal(path);
    }

    [Fact]
    public void TryWrite_ReplacesAnOlderVerdict()
    {
        string path = VerdictPath();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: false).Should().BeTrue();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true).Should().BeTrue();

        File.ReadAllText(path).Should().Be(Expected(true));
    }

    // Under the policy CanCreateSevenZipAsync answers false without running tar.exe: recording that
    // would keep the menu item hidden after the policy is lifted.
    [Fact]
    public void TryWrite_TarDisabledByPolicy_WritesNothing()
    {
        string path = VerdictPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions { DisableTarExtraction = true }, path, _tar, answer: false)
            .Should().BeFalse();

        File.Exists(path).Should().BeFalse();
    }

    // No answer (a timeout on a busy machine) is not "no": an older verdict stays as it is.
    [Fact]
    public void TryWrite_NoAnswer_WritesNothingAndKeepsTheOlderVerdict()
    {
        string path = VerdictPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null).Should().BeFalse();
        File.Exists(path).Should().BeFalse();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true).Should().BeTrue();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: null).Should().BeFalse();
        File.ReadAllText(path).Should().Be(Expected(true));
    }

    [Fact]
    public void TryWrite_NoPath_WritesNothing()
    {
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), null, _tar, answer: true).Should().BeFalse();
    }

    [Fact]
    public void TryWrite_TarMissing_WritesNothing()
    {
        string path = VerdictPath();

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, Path.Combine(_root, "absent.exe"), answer: false)
            .Should().BeFalse();

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void TryWrite_VerdictIsReadOnly_ReturnsFalseAndKeepsIt()
    {
        string path = VerdictPath();
        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: false).Should().BeTrue();
        File.SetAttributes(path, FileAttributes.ReadOnly);

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), path, _tar, answer: true).Should().BeFalse();

        File.ReadAllText(path).Should().Be(Expected(false));
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().Equal(path);
    }

    [Fact]
    public void TryWrite_FolderIsAFile_ReturnsFalse()
    {
        string blocker = Path.Combine(PackageData(), "LocalCache");
        File.WriteAllText(blocker, "not a folder");

        TarCapabilitySnapshot.TryWrite(new GroupPolicyOptions(), Path.Combine(blocker, TarCapabilitySnapshot.FileName), _tar, answer: true)
            .Should().BeFalse();
    }
}
