using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.Models;

// On a 409 GB source one percent is 4 GB, minutes of work: the time left needs the bytes' finer
// share, and showed nothing until the first whole percent (on-device, 2026-12-04).
public sealed class ProgressReportTests
{
    [Fact]
    public void ExactPercent_BytesAgreeWithThePercent_GivesTheBytesShare()
    {
        var report = new ProgressReport { Percent = 0, BytesTransferred = 1_000, TotalBytes = 400_000 };

        report.ExactPercent.Should().BeApproximately(0.25, 1e-12);
    }

    [Fact]
    public void ExactPercent_ABarThatIsNotTheBytesShare_GivesThePercent()
    {
        // An extraction's last phases: the bar stands past the bytes' share.
        var report = new ProgressReport { Percent = 97, BytesTransferred = 500, TotalBytes = 1_000 };

        report.ExactPercent.Should().Be(97);
    }

    [Fact]
    public void ExactPercent_NoByteTotal_GivesThePercent()
    {
        var report = new ProgressReport { Percent = 40, BytesTransferred = 0, TotalBytes = 0 };

        report.ExactPercent.Should().Be(40);
    }
}
