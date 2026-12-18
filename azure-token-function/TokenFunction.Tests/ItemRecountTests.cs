// One item counted again from the review (user, 19 Dec 2026): only it goes back, the rest of the bin stays as counted.
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class ItemRecountTests
{
    private const string Co = "BSP", D365 = "https://contoso.operations.dynamics.com";
    private static readonly Actor Sup = new("SUPER", "Portal");
    private static Actor Worker() => new("W1", "Handheld");
    private static CountLine L(string item, decimal q, string loc = "B-01") => new() { ItemId = item, Quantity = q, WMSLocationId = loc };

    private static async Task<(CountService Svc, MemoryCountStore Store, string Id)> Counted(params string[] bins)
    {
        var store = new MemoryCountStore();
        var svc = new CountService(store, new FakeD365Counting(), NullLogger.Instance, () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var r = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "test", null, bins.Select(b => new BinInput(b)).ToList(), true, Sup, default);
        var id = (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
        foreach (var b in bins) Assert.True((await svc.SubmitBinAsync(Co, id, b, b + "1", false, [L("A", 5), L("B", 7)], "d", Worker(), default)).Success);
        return (svc, store, id);
    }

    [Fact]
    public async Task Only_the_item_goes_back_and_the_bins_round_keeps_the_rest()
    {
        var (svc, store, id) = await Counted("F01", "F02");
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        var r = await svc.RecountItemAsync(Co, id, "a", ["F01"], Sup, default);
        Assert.True(r.Success, r.Message);
        var v = (await svc.ViewAsync(Co, id, default))!;
        var f01 = v.Bins.Single(b => b.BinId == "F01");
        Assert.Equal((BinStates.RecountRequested, 0, 1), (f01.State, f01.AcceptedVersion, f01.RecountBase)); // the bin waits
        Assert.Equal(["A"], f01.RecountItems);
        Assert.Equal(BinStates.Accepted, v.Bins.Single(b => b.BinId == "F02").State);
        // The handheld counts A again; B sent too by an older app is left out.
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "F01-2", false, [L("A", 9), L("B", 99)], "d", Worker(), default)).Success);
        var lines = await store.GetLinesAsync(Co, id, "F01", 2, default);
        Assert.Equal([("A", 9m), ("B", 7m)], lines.Select(l => (l.ItemId, l.Quantity)).OrderBy(x => x.ItemId));
        f01 = (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01");
        Assert.Equal((BinStates.Counted, 0), (f01.State, f01.RecountItems.Count));
        Assert.Equal(["A"], f01.Latest!.ItemsRecounted);
    }

    [Fact]
    public async Task Item_not_found_leaves_the_rest_and_the_limit_is_per_item()
    {
        var (svc, store, id) = await Counted("F01");
        Assert.Null(await svc.SaveMaxRecountsAsync(Co, 1, default));
        Assert.True((await svc.RecountItemAsync(Co, id, "A", ["F01"], Sup, default)).Success);
        Assert.Equal("MAX_RECOUNTS", (await svc.RecountItemAsync(Co, id, "A", ["F01"], Sup, default)).ErrorCode);
        Assert.True((await svc.RecountItemAsync(Co, id, "B", ["F01"], Sup, default)).Success); // its own limit; joins the same recount
        Assert.Equal(["A", "B"], (await svc.ViewAsync(Co, id, default))!.Bins[0].RecountItems);
        // Nothing found: the bin is sent as empty, so both items are 0 and the round is empty.
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "F01-2", true, [], "d", Worker(), default)).Success);
        Assert.Empty(await store.GetLinesAsync(Co, id, "F01", 2, default));
        // A whole-bin recount still works after item recounts (bin limit: 1 recount so far).
        Assert.Equal("MAX_RECOUNTS", (await svc.RecountAsync(Co, id, ["F01"], Sup, default)).ErrorCode);
    }

    [Fact]
    public async Task Item_not_found_with_other_items_keeps_them()
    {
        var (svc, store, id) = await Counted("F01");
        Assert.True((await svc.RecountItemAsync(Co, id, "A", ["F01"], Sup, default)).Success);
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "F01-2", true, [], "d", Worker(), default)).Success);
        var lines = await store.GetLinesAsync(Co, id, "F01", 2, default);
        Assert.Equal([("B", 7m)], lines.Select(l => (l.ItemId, l.Quantity)));
        Assert.False((await svc.ViewAsync(Co, id, default))!.Bins[0].Latest!.Empty);
    }
}
