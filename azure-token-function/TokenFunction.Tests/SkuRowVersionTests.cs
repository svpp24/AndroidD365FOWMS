// Row versions next to modified dates (docs/row-version-sync-plan.md, phase 3, 16 Dec 2026).
using HsMobileOps.TokenFunction;
using HsMobileOps.TokenFunction.Sku;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public partial class SkuCacheTests
{
    private async Task<World> Compared()
    {
        var w = New(compare: true);
        w.Fake.Versions = [];
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        return w;
    }

    private static async Task<RowVersionState> State(World w) => (await w.Store.ReadAsync<RowVersionState>(Root + "/rowversion.json", default))!;

    /// <summary>The next read of the changes, an hour later, with D365FO's safe point moved on.</summary>
    private async Task<RowVersionRun> Incremental(World w, long safePoint)
    {
        _now += TimeSpan.FromHours(1);
        w.Fake.Now = _now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss");
        w.Fake.SafePoint = safePoint;
        await w.Builder.AskAsync(D365, "BSP", "incremental", "", "test", default);
        await RunAll(w);
        return (await State(w)).Log[0];
    }

    /// <summary>Half an hour after the last read.</summary>
    private string Modified() => _now.UtcDateTime.AddMinutes(30).ToString("yyyy-MM-ddTHH:mm:ss");

    [Fact]
    public async Task Row_versions_are_not_asked_unless_switched_on()
    {
        var w = New();
        w.Fake.Versions = [];
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        Assert.DoesNotContain(w.Fake.Calls, c => c.Feed is "CHANGEPOINT" or "CHANGEDITEMS");
        Assert.True(SkuBuildOptions.FromSettings(k => k == "SKU_ROW_VERSION" ? "compare" : null).CompareRowVersions);
        Assert.False(SkuBuildOptions.FromSettings(_ => null).CompareRowVersions);
    }

    [Fact]
    public async Task A_change_both_ways_find_is_no_miss_and_nothing_changed_costs_two_calls()
    {
        var w = await Compared();
        Assert.Equal((1000L, 1L), ((await State(w)).Point, (await State(w)).Runs));
        w.Fake.Items["I03"] = ("Item 3 & new", true, "Food", Modified());
        w.Fake.Versions!.Add((1500, "INVENTTABLE", "I03"));
        var run = await Incremental(w, 2000);
        Assert.Equal((1, 1, 0, 0, 1, 0), (run.Items, run.DateItems, run.OnlyRowVersion, run.OnlyDate, run.Checked, run.StaleCount));
        w.Fake.Calls.Clear();
        run = await Incremental(w, 2100);
        Assert.Equal((0, 0, 2), (run.Items, run.StaleCount, run.Calls));
        Assert.DoesNotContain(w.Fake.Calls, c => c.Request.ContainsKey("ItemIdsJson"));
        Assert.Empty((await State(w)).Pending);
    }

    [Fact]
    public async Task A_late_commit_the_dates_missed_is_reported_and_the_copy_stays_what_the_dates_made()
    {
        var w = await Compared();
        // Written before the last read, committed after it: an old modified date, a new row version.
        w.Fake.Items["I03"] = ("Renamed", true, "Food", "2026-12-01T09:00:00");
        w.Fake.Versions!.Add((1500, "INVENTTABLE", "I03"));
        var run = await Incremental(w, 2000);
        Assert.Equal((1, 0, 1, 1), (run.Items, run.DateItems, run.OnlyRowVersion, run.StaleCount));
        Assert.Equal(("I03", "ITEMS, ITEMINFO", "INVENTTABLE"), (run.Stale[0].Item, run.Stale[0].Areas, run.Stale[0].Tables));
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Item 3");
        Assert.Equal(1, (await State(w)).Stale);
    }

    [Fact]
    public async Task An_item_changed_again_while_the_read_ran_is_not_called_a_miss()
    {
        var w = await Compared();
        w.Fake.Items["I03"] = ("First", true, "Food", Modified());
        w.Fake.Versions!.Add((1500, "INVENTTABLE", "I03"));
        w.Fake.Before = feed =>
        {
            if (feed != "ITEMS/items") return;
            w.Fake.Before = null;
            w.Fake.Items["I03"] = ("Second", true, "Food", "2026-12-01T11:00:05");
            w.Fake.Versions!.Add((2500, "INVENTTABLE", "I03"));
            w.Fake.SafePoint = 3000;
        };
        Assert.Equal(0, (await Incremental(w, 2000)).StaleCount);
        Assert.Null(w.Fake.Before);
    }

    [Fact]
    public async Task Stopped_items_and_blocked_or_moved_barcodes_compare_as_the_copy_keeps_them()
    {
        var w = await Compared();
        w.Fake.Items["I04"] = ("Item 4", false, "Food", Modified());
        w.Fake.Barcodes[105] = ("B05", "I05", true, Modified());
        w.Fake.Barcodes[106] = ("B06", "I07", false, Modified());
        w.Fake.Versions!.AddRange([(1500, "INVENTTABLE", "I04"), (1501, "INVENTITEMBARCODE", "I05"), (1502, "INVENTITEMBARCODE", "I07")]);
        var run = await Incremental(w, 2000);
        Assert.Equal((3, 0), (run.Items, run.StaleCount));
    }

    [Fact]
    public async Task What_only_the_dates_find_is_a_miss_only_when_the_next_reads_do_not_give_it()
    {
        var w = await Compared();
        await Incremental(w, 1100);
        // I06: held back by a long transaction, comes later. I07: never comes.
        w.Fake.Items["I06"] = ("Six", true, "Food", Modified());
        w.Fake.Items["I07"] = ("Seven", true, "Food", Modified());
        Assert.Equal(2, (await Incremental(w, 1200)).OnlyDate);
        w.Fake.Versions!.Add((1250, "INVENTTABLE", "I06"));
        Assert.Empty((await Incremental(w, 1300)).Missed);
        Assert.Empty((await Incremental(w, 1400)).Missed);
        Assert.Equal(["I07"], (await Incremental(w, 1500)).Missed);
        Assert.Equal((1L, 0), ((await State(w)).Missed, (await State(w)).Pending.Count));
    }

    [Fact]
    public async Task An_older_D365FO_never_stops_the_read()
    {
        var w = New(compare: true); // knows no row version feeds
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        Assert.Equal(12, (await Download(w, "ZZZ"))["ITEMS"].Count);
        Assert.Contains("CHANGEPOINT", (await State(w)).Message);
        Assert.Equal((0L, false), ((await State(w)).Point, (await State(w)).Usable));
    }

    [Fact]
    public async Task A_busy_D365FO_part_way_leaves_the_read_done_and_the_changes_for_the_next_comparison()
    {
        var w = await Compared();
        w.Fake.Items["I03"] = ("Late", true, "Food", "2026-12-01T09:00:00");
        w.Fake.Versions!.Add((1500, "INVENTTABLE", "I03"));
        w.Fake.Before = feed => { if (feed == "BARCODES/items") throw new ThrottledException(30); };
        Assert.StartsWith("Not compared", (await Incremental(w, 2000)).Note);
        Assert.Equal(1000, (await State(w)).Point);
        w.Fake.Before = null;
        Assert.Equal(1, (await Incremental(w, 2100)).StaleCount);

        // Row versions switched off at D365FO: said so, and nothing more compared.
        var runs = (await State(w)).Runs;
        await Incremental(w, 0);
        Assert.Equal((false, runs), ((await State(w)).Usable, (await State(w)).Runs));
    }

    [Fact]
    public async Task A_restored_database_starts_again_instead_of_comparing()
    {
        var w = await Compared();
        Assert.Contains("replaced", (await Incremental(w, 500)).Note); // numbers went back
        Assert.Equal(500, (await State(w)).Point);
        w.Fake.Database = "2026-12-01T12:00:00";                        // or went on, in another database
        Assert.Contains("replaced", (await Incremental(w, 900)).Note);
        Assert.Equal((0, ""), ((await Incremental(w, 950)).StaleCount, (await State(w)).Log[0].Note));
    }
}
