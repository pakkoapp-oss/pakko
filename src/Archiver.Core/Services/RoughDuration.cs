using System.Globalization;
using System.Text;

namespace Archiver.Core.Services;

/// <summary>
/// T-F601: a duration as people read it, for the App's footer, its result line and the operation
/// window alike: seconds under a minute, whole minutes under an hour, then hours and minutes. A
/// clock read as an exact forecast, and "315:21" as hours; seconds on a five-hour estimate are
/// noise. The words come from each window's resources (<see cref="DurationWords"/>).
/// </summary>
/// <param name="Hours">Whole hours.</param>
/// <param name="Minutes">Minutes after the hours, 0-59.</param>
/// <param name="Seconds">Seconds, only when there are no hours or minutes.</param>
public readonly record struct RoughDuration(long Hours, int Minutes, int Seconds)
{
    /// <summary>A time-left estimate: under a minute in steps of five seconds, at least five, as
    /// the estimate moves by more than that between reports.</summary>
    public static RoughDuration Estimate(double seconds)
    {
        long fives = (long)Math.Round(seconds / 5, MidpointRounding.AwayFromZero);
        return fives < 12 ? new(0, 0, (int)Math.Max(fives, 1) * 5) : FromMinutes(seconds);
    }

    /// <summary>A measured duration: whole seconds under a minute, at least one, so a quick run
    /// never reads "0 s".</summary>
    public static RoughDuration Elapsed(double seconds)
    {
        long whole = Math.Max(1, (long)Math.Round(seconds, MidpointRounding.AwayFromZero));
        return whole < 60 ? new(0, 0, (int)whole) : FromMinutes(whole);
    }

    private static RoughDuration FromMinutes(double seconds)
    {
        long minutes = Math.Max(1, (long)Math.Round(seconds / 60, MidpointRounding.AwayFromZero));
        return new(minutes / 60, (int)(minutes % 60), 0);
    }

    /// <summary>The duration in <paramref name="words"/>, numbers in the current culture.</summary>
    public string Format(DurationWords words) => (Hours, Minutes) switch
    {
        (0, 0) => string.Format(CultureInfo.CurrentCulture, words.Seconds, Seconds),
        (0, _) => string.Format(CultureInfo.CurrentCulture, words.Minutes, Minutes),
        (_, 0) => string.Format(CultureInfo.CurrentCulture, words.Hours, Hours),
        _ => string.Format(CultureInfo.CurrentCulture, words.HoursMinutes, Hours, Minutes),
    };
}

/// <summary>A language's templates for a <see cref="RoughDuration"/>: "{0} s", "{0} min",
/// "{0} h" and "{0} h {1} min" in English; each carries its language's word order.</summary>
/// <param name="Seconds">Takes the seconds as {0}.</param>
/// <param name="Minutes">Takes the minutes as {0}.</param>
/// <param name="Hours">Takes the hours as {0}.</param>
/// <param name="HoursMinutes">Takes the hours as {0} and the minutes as {1}.</param>
public sealed record DurationWords(CompositeFormat Seconds, CompositeFormat Minutes, CompositeFormat Hours, CompositeFormat HoursMinutes)
{
    /// <summary>English, until a window sets its own.</summary>
    public static DurationWords English { get; } = Parse("{0} s", "{0} min", "{0} h", "{0} h {1} min");

    /// <summary>The four templates from resources.</summary>
    public static DurationWords Parse(string seconds, string minutes, string hours, string hoursMinutes) => new(
        CompositeFormat.Parse(seconds), CompositeFormat.Parse(minutes), CompositeFormat.Parse(hours), CompositeFormat.Parse(hoursMinutes));
}
