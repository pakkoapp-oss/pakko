using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F601: one rounding for every window's time left and time taken.
public sealed class RoughDurationTests
{
    [Theory]
    [InlineData(0.0, 0, 0, 5)]
    [InlineData(7.4, 0, 0, 5)]
    [InlineData(7.5, 0, 0, 10)]
    [InlineData(57.4, 0, 0, 55)]
    [InlineData(57.5, 0, 1, 0)]
    [InlineData(89.9, 0, 1, 0)]
    [InlineData(90, 0, 2, 0)]
    [InlineData(3_569, 0, 59, 0)]
    [InlineData(3_570, 1, 0, 0)]
    [InlineData(18_921, 5, 15, 0)]
    public void Estimate_RoundsToFiveSecondsThenMinutes(double seconds, long hours, int minutes, int wholeSeconds) =>
        RoughDuration.Estimate(seconds).Should().Be(new RoughDuration(hours, minutes, wholeSeconds));

    [Theory]
    [InlineData(0.0, 0, 0, 1)]
    [InlineData(2.4, 0, 0, 2)]
    [InlineData(59.4, 0, 0, 59)]
    [InlineData(59.5, 0, 1, 0)]
    [InlineData(3_725, 1, 2, 0)]
    [InlineData(1e9, 277_777, 47, 0)]
    public void Elapsed_KeepsWholeSecondsUnderAMinute(double seconds, long hours, int minutes, int wholeSeconds) =>
        RoughDuration.Elapsed(seconds).Should().Be(new RoughDuration(hours, minutes, wholeSeconds));

    [Theory]
    [InlineData(30, "30 s")]
    [InlineData(600, "10 min")]
    [InlineData(7_200, "2 h")]
    [InlineData(7_260, "2 h 1 min")]
    public void Format_PicksTheTemplateForTheParts(double seconds, string expected) =>
        RoughDuration.Elapsed(seconds).Format(DurationWords.English).Should().Be(expected);
}
