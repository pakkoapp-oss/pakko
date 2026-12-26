using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// Unit tests for ArchiveEntrySecurity.EvaluateCompressionBombAsync (T-F94) — pure decision
/// logic, availableFreeSpaceBytes injected as a plain long so the insufficient-space branch
/// doesn't need a real full/near-full disk. See DECISIONS.md's T-F94 entry.
/// </summary>
public sealed class ArchiveEntrySecurityCompressionBombTests
{
    private const long AmpleSpace = long.MaxValue / 2;

    [Fact]
    public async Task EvaluateCompressionBombAsync_RatioUnderThreshold_ReturnsNotABomb()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 500, compressedSize: 100,
            availableFreeSpaceBytes: AmpleSpace, confirmCallback: null);

        outcome.Should().Be(CompressionBombOutcome.NotABomb);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_ZeroCompressedSize_ReturnsNotABomb()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 500, compressedSize: 0,
            availableFreeSpaceBytes: AmpleSpace, confirmCallback: null);

        outcome.Should().Be(CompressionBombOutcome.NotABomb);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_RatioOverThreshold_InsufficientSpace_ReturnsInsufficientDiskSpace()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 2_000_000, compressedSize: 100,
            availableFreeSpaceBytes: 1_000_000, confirmCallback: _ => Task.FromResult(true));

        outcome.Should().Be(CompressionBombOutcome.InsufficientDiskSpace);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_RatioOverThreshold_NullCallback_ReturnsUserDeclined()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 2_000_000, compressedSize: 100,
            availableFreeSpaceBytes: AmpleSpace, confirmCallback: null);

        outcome.Should().Be(CompressionBombOutcome.UserDeclined);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_RatioOverThreshold_CallbackReturnsFalse_ReturnsUserDeclined()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 2_000_000, compressedSize: 100,
            availableFreeSpaceBytes: AmpleSpace, confirmCallback: _ => Task.FromResult(false));

        outcome.Should().Be(CompressionBombOutcome.UserDeclined);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_RatioOverThreshold_CallbackReturnsTrue_ReturnsUserConfirmed()
    {
        CompressionBombOutcome outcome = await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "archive.zip", declaredUncompressedSize: 2_000_000, compressedSize: 100,
            availableFreeSpaceBytes: AmpleSpace, confirmCallback: _ => Task.FromResult(true));

        outcome.Should().Be(CompressionBombOutcome.UserConfirmed);
    }

    [Fact]
    public async Task EvaluateCompressionBombAsync_CallbackReceivesCorrectWarningDetails()
    {
        CompressionBombWarning? captured = null;

        await ArchiveEntrySecurity.EvaluateCompressionBombAsync(
            "bomb.tar.gz", declaredUncompressedSize: 5_000_000, compressedSize: 1_000,
            availableFreeSpaceBytes: AmpleSpace,
            confirmCallback: w => { captured = w; return Task.FromResult(true); });

        captured.Should().NotBeNull();
        captured!.ArchivePath.Should().Be("bomb.tar.gz");
        captured.DeclaredUncompressedSize.Should().Be(5_000_000);
        captured.CompressedSize.Should().Be(1_000);
        captured.Ratio.Should().Be(5_000);
    }

    // T-F656: the figure is the volume's the files go to, which a folder on the way may have mounted;
    // the drive of the path's first letter is another one. Skipped where no two drives differ by a GiB.
    [Theory]
    [InlineData("")]
    [InlineData(@"\not there\yet")]
    public void GetAvailableFreeSpace_ThroughAFolderThatLeadsToAnotherVolume_IsThatVolumes(string below)
    {
        string temp = Directory.CreateTempSubdirectory("pakko-free-").FullName;
        string link = Path.Combine(temp, "mounted");
        try
        {
            long here = new DriveInfo(temp).AvailableFreeSpace;
            DriveInfo? other = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Fixed && d.IsReady
                && d.Name != Path.GetPathRoot(temp) && Math.Abs(d.AvailableFreeSpace - here) > 1L << 30);
            if (other is null || !ZipArchiveServiceArchiveTests.TryCreateJunction(link, other.Name))
                return;

            long free = ArchiveEntrySecurity.GetAvailableFreeSpace(link + below);

            Math.Abs(free - other.AvailableFreeSpace).Should().BeLessThan(1L << 28);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(temp);
        }
    }

    [Theory]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\x")]
    [InlineData("")]
    public void GetAvailableFreeSpace_OfNoVolume_IsZero(string path) =>
        ArchiveEntrySecurity.GetAvailableFreeSpace(path).Should().Be(0);

    [Fact]
    public void GetAvailableFreeSpace_OfALongPathNotMadeYet_IsTheVolumes() =>
        ArchiveEntrySecurity.GetAvailableFreeSpace(Path.Combine([Path.GetTempPath(), .. Enumerable.Repeat(new string('x', 100), 5)]))
            .Should().BePositive();
}
