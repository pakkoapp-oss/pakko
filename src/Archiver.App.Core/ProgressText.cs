using System.Globalization;
using System.Text;
using Archiver.Core.Services;

namespace Archiver.App.Core;

/// <summary>
/// The footer's speed and time left during an operation (T-F303), in the same localized units as
/// the list's sizes (<see cref="DisplayText"/>). App.Core has no resource loader, so the App sets
/// the words once at startup; until then they are English, which is what the tests see.
/// </summary>
public static class ProgressText
{
    private static CompositeFormat _perSecond = CompositeFormat.Parse("{0}/s");
    private static CompositeFormat _remaining = CompositeFormat.Parse("~{0} remaining");
    private static DurationWords _durations = DurationWords.English;

    /// <summary>Called once by the App: the per-second template takes a size as {0}, the remaining
    /// template a <see cref="RoughDuration"/> written in <paramref name="durations"/>.</summary>
    public static void Configure(string perSecond, string remaining, DurationWords durations)
    {
        _perSecond = CompositeFormat.Parse(perSecond);
        _remaining = CompositeFormat.Parse(remaining);
        _durations = durations;
    }

    /// <summary>A transfer speed, e.g. "54,5 MB/s".</summary>
    public static string Speed(double bytesPerSecond) =>
        string.Format(CultureInfo.CurrentCulture, _perSecond, DisplayText.FormatSize((long)bytesPerSecond));

    /// <summary>
    /// The time left estimated from the time so far and the percent done; empty before the first
    /// second, before any progress, and when under four seconds are left.
    /// </summary>
    public static string Remaining(TimeSpan elapsed, int percent) => Remaining(elapsed, percent, 0);

    /// <summary>As <see cref="Remaining(TimeSpan, int)"/>, with <paramref name="elapsed"/> measured
    /// from the moment the bar stood at <paramref name="startPercent"/> (T-F307).</summary>
    public static string Remaining(TimeSpan elapsed, double percent, double startPercent)
    {
        if (elapsed.TotalSeconds < 1.0 || percent <= startPercent)
            return string.Empty;
        double remaining = elapsed.TotalSeconds * (100 - percent) / (percent - startPercent);
        return remaining < 4
            ? string.Empty
            : string.Format(CultureInfo.CurrentCulture, _remaining, RoughDuration.Estimate(remaining).Format(_durations));
    }

    /// <summary>How long a finished operation took (T-F601), e.g. "1 h 2 min".</summary>
    public static string Took(int seconds) => RoughDuration.Elapsed(seconds).Format(_durations);
}
