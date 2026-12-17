// Counting plan phase 5 (18 Dec 2026): suggested counts.
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class SuggestionTests
{
    private const string Co = "BSP";
    private static readonly DateOnly Today = new(2026, 12, 18);
    private static StockRow S(string item, decimal onHand, decimal value, string loc = "STOCK") => new(item, loc, onHand, value, null);
    private static ItemResult R(string item, string day, bool different, string count) => new()
    {
        Company = Co, Store = "S1", ItemId = item, Day = day, CountId = count, Quantity = different ? 9 : 10, FirstQuantity = 10, OnHand = 10, CountType = "Cycle",
    };

    [Fact]
    public void The_rules_pick_in_order_and_leave_out_what_was_counted_lately_or_is_in_an_open_count()
    {
        var stock = new List<StockRow> { S("NEG", -2, 0), S("REP", 5, 10), S("RICH", 5, 900), S("OLD", 5, 10), S("FRESH", 5, 10), S("OPEN", -1, 0), S("RICHFRESH", 5, 800) };
        stock.AddRange(Enumerable.Range(1, 20).Select(i => S($"F{i:00}", 5, 50)));
        var history = new List<ItemResult>
        {
            R("REP", "2026-12-01", true, "C1"), R("REP", "2026-11-20", false, "C2"), R("REP", "2026-11-01", true, "C3"),
            R("RICH", "2026-11-01", false, "C3"), R("OLD", "2026-08-01", false, "C4"), R("FRESH", "2026-12-15", true, "C5"), R("RICHFRESH", "2026-12-01", false, "C1"),
        };
        foreach (var i in Enumerable.Range(1, 20)) history.Add(R($"F{i:00}", "2026-12-01", false, "C1"));
        var list = Suggestions.Pick(Co, "S1", Today, stock, history, new HashSet<string> { "OPEN" }, 5, new Random(1));
        Assert.Equal([SuggestReasons.BelowZero, SuggestReasons.KeepsDifferent, SuggestReasons.HighValue, SuggestReasons.NotCounted, SuggestReasons.Random], list.Select(i => i.Reason));
        Assert.Equal(["NEG", "REP", "RICH", "OLD"], list.Take(4).Select(i => i.ItemId));
        Assert.DoesNotContain(list, i => i.ItemId is "FRESH" or "OPEN" or "RICHFRESH");
        Assert.Equal(["STOCK"], list[0].Locations);
    }

    [Fact]
    public void A_new_store_with_no_history_gets_a_full_list_and_below_zero_is_always_in()
    {
        var stock = Enumerable.Range(1, 40).Select(i => S($"I{i:00}", i == 7 ? -3 : 5, i)).ToList();
        var list = Suggestions.Pick(Co, "S1", Today, stock, [], new HashSet<string>(), 20, new Random(2));
        Assert.Equal(20, list.Count);
        Assert.Equal("I07", list[0].ItemId);
        Assert.Equal(4, list.Count(i => i.Reason == SuggestReasons.Random));
        Assert.Equal(20, list.Select(i => i.ItemId).Distinct().Count());
        Assert.Equal(3, Suggestions.Pick(Co, "S1", Today, stock.Take(3).ToList(), [], new HashSet<string>(), 20, new Random(2)).Count); // fewer items than the list
    }

    [Fact]
    public async Task D365FO_not_reached_keeps_the_last_list_and_a_count_is_started_by_a_supervisor_only()
    {
        var store = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        var now = DateTimeOffset.Parse("2026-12-18T22:20:00Z");
        var svc = new CountService(store, d365, NullLogger.Instance, () => now);
        var results = new CountResults(new MemoryRows<ItemResult>(), svc, store, NullLogger.Instance, clock: () => now);
        var sug = new Suggestions(new MemoryRows<SuggestedItem>(), store, svc, results, d365, () => "https://contoso.operations.dynamics.com", NullLogger.Instance, () => now);
        Assert.Equal(0, await sug.NightlyAsync(Co, default)); // off for every store until switched on
        Assert.Null(await sug.SaveSetupAsync(Co, new SuggestionSetup { ItemsPerDay = 5, Stores = ["s1"] }, default));
        d365.Stock = [S("A", 5, 10, "STOCK"), S("B", -1, 0, "BACK"), S("C", 3, 2, "STOCK")];
        Assert.Equal(1, await sug.NightlyAsync(Co, default));
        Assert.Equal(3, (await sug.ListAsync(Co, null, default)).Count);
        d365.Stock = null;
        Assert.Equal(0, await sug.NightlyAsync(Co, default));
        Assert.Equal(3, (await sug.ListAsync(Co, null, default)).Count);
        Assert.False((await sug.RunsAsync(Co, default)).Single().Ok);
        Assert.True(await sug.RemoveAsync(Co, "S1", "C", true, default));
        var r = await sug.StartAsync(Co, "S1", new Actor("SUPER", "Portal"), default);
        Assert.True(r.Success, r.Message);
        var v = (await svc.ListAsync(Co, "S1", default)).Single();
        Assert.False(v.Header.Released);
        Assert.Equal((CountTypes.Cycle, true), (v.Header.Type, v.Header.NoBins));
        Assert.Equal(SuggestReasons.BelowZero, v.Header.SuggestedReasons["B"]);
        Assert.Equal(["A", "B"], (await store.GetItemsAsync(Co, v.Header.CountId, default)).Order());
        Assert.Equal(2, v.Bins.Count);                                                   // STOCK and BACK
        Assert.False((await sug.StartAsync(Co, "S1", new Actor("SUPER", "Portal"), default)).Success); // started already
    }
}
