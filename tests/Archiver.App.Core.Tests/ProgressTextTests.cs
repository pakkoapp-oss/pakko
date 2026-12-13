using System.Globalization;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F303: the footer's speed and time left were hardcoded English ("54,5 MB/s", "~40:37 remaining")
// while sizes went through the localized units. The words come from the App's resources; the tests
// see the English defaults.
public sealed class ProgressTextTests
{
    [Theory]
    [InlineData(500, "500 B/s")]
    [InlineData(1_536, "1.5 KB/s")]
    [InlineData(57_147_392, "54.5 MB/s")]
    [InlineData(2_147_483_648, "2.0 GB/s")]
    public void Speed_UsesTheSizeUnitsPerSecond(double bytesPerSecond, string expected)
    {
        using var _ = new CultureScope("en-US");

        ProgressText.Speed(bytesPerSecond).Should().Be(expected);
    }

    [Fact]
    public void Speed_NumberFollowsTheUserFormat()
    {
        using var _ = new CultureScope("uk-UA");

        ProgressText.Speed(57_147_392).Should().Be("54,5 MB/s");
    }

    [Theory]
    [InlineData(0.5, 50, "")]          // under a second elapsed: no estimate yet
    [InlineData(10, 0, "")]            // nothing done: no estimate
    [InlineData(10, 75, "")]           // 3.3 s left: not worth showing
    [InlineData(10, 50, "~10 s remaining")]
    [InlineData(60, 50, "~1 min remaining")]
    [InlineData(2437, 50, "~41 min remaining")]
    [InlineData(18921, 50, "~5 h 15 min remaining")] // T-F601: was "315:21", read as hours
    public void Remaining_EstimatesFromElapsedAndPercent(double elapsedSeconds, int percent, string expected)
    {
        ProgressText.Remaining(TimeSpan.FromSeconds(elapsedSeconds), percent).Should().Be(expected);
    }

    // T-F307: after a tar archive's listing passes, the estimate counts only the time and percent
    // since they ended — 25 s of listing at 0% would otherwise inflate it — also when the tar part
    // starts partway up the bar (a mixed zip+tar selection).
    [Theory]
    [InlineData(10, 50, 0, "~10 s remaining")]
    [InlineData(10, 75, 50, "~10 s remaining")]
    [InlineData(10, 50, 50, "")]       // nothing done since the start point: no estimate
    public void Remaining_FromAStartPercent_UsesOnlyTheProgressSinceThen(double elapsedSeconds, int percent, int startPercent, string expected)
    {
        ProgressText.Remaining(TimeSpan.FromSeconds(elapsedSeconds), percent, startPercent).Should().Be(expected);
    }

    // On a 409 GB source one percent is 4 GB: the estimate starts within the first percent.
    [Fact]
    public void Remaining_WithinTheFirstPercent_EstimatesFromTheFraction()
    {
        ProgressText.Remaining(TimeSpan.FromSeconds(10), 0.25, 0).Should().Be("~1 h 7 min remaining");
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public CultureScope(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
