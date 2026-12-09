using HsMobileOps.TokenFunction.Hub;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

/// <summary>A middleware sync every so many days at a time of day (user, 9 Dec 2026).</summary>
public class RunTimesTests
{
    private static DateTimeOffset T(string s) => DateTimeOffset.Parse(s + "Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private const int At2100 = 21 * 60;

    [Fact]
    public void Without_a_time_it_is_the_last_run_plus_every()
    {
        Assert.Equal(T("2026-12-10T10:00:00"), RunTimes.Next(T("2026-12-09T10:00:00"), Day, null));
        Assert.Null(RunTimes.Next(T("2026-12-09T10:00:00"), TimeSpan.Zero, At2100));          // off
        Assert.Equal(DateTimeOffset.MinValue, RunTimes.Next(null, Day, At2100));              // never run: due now
    }

    [Fact]
    public void With_a_time_it_runs_then_and_does_not_drift()
    {
        Assert.Equal(T("2026-12-10T21:00:00"), RunTimes.Next(T("2026-12-09T21:07:00"), Day, At2100)); // the run was late
        Assert.Equal(T("2026-12-09T21:00:00"), RunTimes.Next(T("2026-12-09T10:00:00"), Day, At2100)); // a sync on demand: still tonight
        Assert.Equal(T("2026-12-10T02:00:00"), RunTimes.Next(T("2026-12-09T17:25:00"), Day, 120));    // every day at 02:00
        Assert.Equal(T("2026-12-16T21:00:00"), RunTimes.Next(T("2026-12-09T21:00:00"), 7 * Day, At2100));
        Assert.Equal(T("2026-12-10T00:30:00"), RunTimes.Next(T("2026-12-09T00:30:00"), Day, 30));
    }

    [Fact]
    public void A_time_goes_only_with_whole_days()
    {
        Assert.Equal(T("2026-12-09T16:00:00"), RunTimes.Next(T("2026-12-09T10:00:00"), TimeSpan.FromHours(6), At2100)); // ignored
        Assert.NotNull(new CopySchedule(360, 24, SyncAt: At2100).Problem());
        Assert.Null(new CopySchedule(1440, 48, SyncAt: At2100, FullAt: 120).Problem());
        Assert.NotNull(new CopySchedule(1440, 24, SyncAt: 1440).Problem());
    }
}
