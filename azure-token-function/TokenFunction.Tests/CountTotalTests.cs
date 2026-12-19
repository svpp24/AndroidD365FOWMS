// Counting plan phase 3 (18 Dec 2026): the Overview's daily totals and figures.
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class CountTotalTests
{
    private const string Co = "BSP";
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-18T08:00:00Z"); // a Friday; the week starts Monday 14 Dec

    private static ItemResult R(string day, string store, string item, decimal first, decimal qty, decimal onHand, string type = "WallToWall",
        string cause = "", string method = ResultMethods.AtCount, string count = "C1", decimal cost = 2) => new()
    {
        Company = Co, Day = day, Store = store, CountId = $"{store}-{count}", ItemId = item, Category = "Grocery", Location = "STOCK",
        FirstQuantity = first, Quantity = qty, OnHand = onHand, UnitCost = cost, CountType = type, Cause = cause, Method = method,
    };

    private (CountTotals Totals, MemoryRows<ItemResult> Results) New()
    {
        var store = new MemoryCountStore();
        var results = new MemoryRows<ItemResult>();
        var svc = new CountService(store, new FakeD365Counting(), NullLogger.Instance, () => _now);
        var totals = new CountTotals(new MemoryRows<DayTotal>(), new CountResults(results, svc, store, NullLogger.Instance, clock: () => _now), store, NullLogger.Instance, () => _now);
        return (totals, results);
    }

    private static async Task Keep(MemoryRows<ItemResult> rows, IEnumerable<ItemResult> list)
    {
        foreach (var r in list) await rows.SaveAsync(CountResults.Pk(Co), CountResults.Rk(r), r, CancellationToken.None);
    }

    [Fact]
    public void Accuracy_uses_the_first_round_and_values_never_cancel_out()
    {
        var t = CountTotals.Add([
            R("2026-12-15", "S1", "A", 9, 10, 10),            // recounted to match: still a miss the first time
            R("2026-12-15", "S1", "B", 10, 10, 10),
            R("2026-12-15", "S1", "C", 12, 12, 10, cause: Causes.WrongLocation),
            R("2026-12-15", "S1", "D", 8, 8, 10, cause: Causes.WrongLocation),
            new ItemResult { Day = "2026-12-15", Store = "S1", ItemId = "E", Quantity = 3, CountType = "WallToWall" }, // no on-hand: left out
        ]);
        Assert.Equal(4, t.Sum(x => x.Lines));
        Assert.Equal(1, t.Sum(x => x.FirstSame));
        Assert.Equal((4m, 4m), (t.Sum(x => x.OverValue), t.Sum(x => x.ShortValue)));
        Assert.Equal(Causes.WrongLocation, t.Single(x => x.Different == 2).Cause);
    }

    [Fact]
    public async Task The_overview_says_not_enough_counted_under_50_items_and_keeps_chosen_counts_apart()
    {
        var (totals, rows) = New();
        await Keep(rows, Enumerable.Range(1, 60).Select(i => R("2026-12-16", "S1", $"I{i}", i <= 6 ? 0 : 5, 5, 5))     // 54 of 60 right first time
            .Concat(Enumerable.Range(1, 30).Select(i => R("2026-12-16", "S2", $"I{i}", 5, 5, 5)))                        // too few for a figure
            .Concat([R("2026-12-17", "S1", "X", 1, 1, 9, type: "Cycle", cause: Causes.WrongUnit, count: "C2"), R("2026-12-02", "S1", "OLD", 0, 0, 5, method: ResultMethods.OldMethod, count: "C0")]));
        Assert.Equal("3 days added up", await totals.NightlyAsync(Co, 400, CancellationToken.None));
        var all = System.Text.Json.JsonSerializer.SerializeToNode(await totals.OverviewAsync(Co, null, null, 4, CancellationToken.None))!;
        Assert.Equal(93.3m, all["tiles"]!["accuracy"]!.GetValue<decimal>());           // 84 of 90 wall-to-wall lines right first time
        Assert.Equal(16m, all["tiles"]!["differenceValue"]!.GetValue<decimal>());      // the cycle count's 8 short x 2; the old count is left out
        var stores = all["perStore"]!.AsArray();
        Assert.Equal(["S1", "S2"], stores.Select(x => x!["store"]!.GetValue<string>()));
        Assert.Null(stores[1]!["per100"]);                                              // 30 lines: not enough counted
        var byWeek = all["storeWeeks"]!.AsArray();                                        // the heat map and the range of stores
        Assert.Equal(["S1", "S2"], byWeek.Select(x => x!["store"]!.GetValue<string>()));
        Assert.Equal(4, byWeek[0]!["weeks"]!.AsArray().Count);
        Assert.Equal(90m, byWeek[0]!["weeks"]!.AsArray().Select(x => x!["accuracy"]).Single(x => x is not null)!.GetValue<decimal>());
        Assert.All(byWeek[1]!["weeks"]!.AsArray(), x => Assert.Null(x!["accuracy"]));
        Assert.All(all["byCategory"]!.AsArray(), x => Assert.Equal(0m, x!["value"]!.GetValue<decimal>()));  // the cycle count's value is not in it
        Assert.Equal(Causes.WrongUnit, all["byCause"]![0]!["cause"]!.GetValue<string>());
        Assert.Equal(1, all["apart"]![0]!["lines"]!.GetValue<int>());
        var s2 = System.Text.Json.JsonSerializer.SerializeToNode(await totals.OverviewAsync(Co, ["S2"], null, 4, CancellationToken.None))!;
        Assert.Null(s2["tiles"]!["accuracy"]);                                           // a store user sees their own store only
        Assert.Single(s2["perStore"]!.AsArray());
        Assert.Equal("S2", Assert.Single(s2["storeWeeks"]!.AsArray())!["store"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_day_added_up_again_replaces_its_totals_and_items_different_twice_are_listed()
    {
        var (totals, rows) = New();
        await Keep(rows, [R("2026-12-16", "S1", "A", 4, 4, 5), R("2026-12-17", "S1", "A", 3, 3, 5, count: "C2"), R("2026-12-17", "S1", "B", 3, 3, 5, count: "C2")]);
        Assert.Equal(1, await totals.RebuildDayAsync(Co, "2026-12-17", CancellationToken.None));
        await rows.DeleteAsync(CountResults.Pk(Co), CountResults.Rk(R("2026-12-17", "S1", "B", 3, 3, 5, count: "C2")), CancellationToken.None);
        await totals.RebuildDayAsync(Co, "2026-12-17", CancellationToken.None);
        var day = await totals.ListAsync(Co, "2026-12-17", CancellationToken.None);
        Assert.Equal(1, day.Sum(t => t.Lines));
        await totals.NightlyAsync(Co, 400, CancellationToken.None);
        var repeated = Assert.Single(await totals.RepeatedAsync(Co, CancellationToken.None));
        Assert.Equal(("A", 2), (repeated.ItemId, repeated.Different));
    }
}
