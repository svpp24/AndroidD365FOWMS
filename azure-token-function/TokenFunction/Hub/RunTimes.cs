namespace HsMobileOps.TokenFunction.Hub;

/// <summary>
/// When a scheduled middleware sync runs next (user, 9 Dec 2026: "when we select every 1 day, not sure when sync will
/// happen"). Every N days may have a time of day: it then runs at that time, the first one N - 1 days (and an hour) after the last run,
/// instead of drifting with whenever the last one ran (a sync on demand at 10:00 moved a daily sync to 10:00).
/// </summary>
public static class RunTimes
{
    public const int DayMinutes = 24 * 60;

    /// <summary>A time of day only goes with every whole number of days.</summary>
    public static bool WholeDays(TimeSpan every) => every > TimeSpan.Zero && every.Ticks % TimeSpan.TicksPerDay == 0;

    /// <summary>"At" is minutes after midnight UTC: 0 to 1439.</summary>
    public static bool ValidAt(int? at) => at is null || at is >= 0 and < DayMinutes;

    /// <summary>
    /// Null: off (every 0). Never run: due now (MinValue). Otherwise the last run plus every - or, with a time of day,
    /// the first time of day at least every less one day (plus an hour) after the last run.
    /// </summary>
    public static DateTimeOffset? Next(DateTimeOffset? last, TimeSpan every, int? atUtcMinute)
    {
        if (every <= TimeSpan.Zero) return null;
        if (last is not { } done) return DateTimeOffset.MinValue;
        var due = done + every;
        if (atUtcMinute is not { } at || !WholeDays(every) || !ValidAt(at)) return due;
        // The first time of day after every less a day, and over an hour after the last run: every day at 02:00 after a
        // sync at 17:25 is 02:00 that night; a late run (21:07 for 21:00) is not run again until the next day's 21:00.
        var from = done + every - TimeSpan.FromDays(1) + TimeSpan.FromHours(1);
        var pick = new DateTimeOffset(from.UtcDateTime.Date.AddMinutes(at), TimeSpan.Zero);
        if (pick < from) pick = pick.AddDays(1);
        return pick;
    }

    /// <summary>Why a time of day can't be saved with <paramref name="every"/>, else null.</summary>
    public static string? AtProblem(string what, TimeSpan every, int? at) =>
        at is null ? null
        : !ValidAt(at) ? $"{what}: the time of day is 00:00 to 23:59."
        : !WholeDays(every) ? $"{what}: a time of day goes with every 1 day or more, in whole days."
        : null;
}
