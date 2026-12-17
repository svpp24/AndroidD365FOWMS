// Counting plan phase 1 (18 Dec 2026): on-hand read when a bin is sent, and the results history of posted counts.
using HsMobileOps.TokenFunction.Cleanup;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class CountResultTests
{
    private const string Co = "BSP", D365 = "https://contoso.operations.dynamics.com";
    private static readonly Actor Sup = new("SUPER", "Portal");
    private static Actor Worker(string w = "Aisha") => new(w, "Handheld TC52-0193");
    private static CountLine L(string item, decimal q) => new() { ItemId = item, Quantity = q };
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-18T08:00:00Z");

    private (CountService Svc, FakeD365Counting D365, MemoryCountStore Store, CountResults Results, MemoryRows<ItemResult> Rows) New()
    {
        var store = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        var svc = new CountService(store, d365, NullLogger.Instance, () => _now);
        var rows = new MemoryRows<ItemResult>();
        var results = new CountResults(rows, svc, store, NullLogger.Instance, new Catalog(), () => _now);
        return (svc, d365, store, results, rows);
    }

    private sealed class Catalog : IItemCatalog
    {
        public Task<IReadOnlyList<CatalogItem>?> ItemsAsync(string resource, string company, string store, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogItem>?>([new("40115", "Milk", "Dairy"), new("40388", "Bread", "Bakery")]);
    }

    private static async Task<string> Released(CountService svc, params string[] bins)
    {
        var r = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "test", null, bins.Select(b => new BinInput(b)).ToList(), true, Sup, default);
        Assert.True(r.Success, r.Message);
        return (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
    }

    [Fact]
    public async Task On_hand_is_read_when_a_bin_is_sent_so_the_review_does_not_ask_again()
    {
        var (svc, d365, store, _, _) = New();
        var id = await Released(svc, "F01");
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 11), L("40388", 8)], "TC52", Worker(), default)).Success);
        Assert.Equal(1, d365.OnHandCalls);
        var line = (await store.GetLinesAsync(Co, id, "F01", 1, default))[0];
        Assert.Equal((10m, 2.5m, _now), (line.OnHand, line.UnitCost, line.OnHandAt));
        var ver = (await svc.ViewAsync(Co, id, default))!.Bins.Single().Versions[0];
        Assert.True(ver.OnHandAtCount);
        Assert.Equal((47.50m, -2.50m, 2), (ver.Value!.Value, ver.VarianceValue!.Value, ver.VarianceLines));
        // Sales after the count change nothing: the review keeps the figure read at the count.
        Assert.Equal(0, await svc.OnHandForReviewAsync(Co, id, default));
        Assert.Equal(1, d365.OnHandCalls);
    }

    [Fact]
    public async Task When_D365FO_is_down_at_the_count_the_review_reads_it_and_says_so()
    {
        var (svc, d365, store, _, _) = New();
        var id = await Released(svc, "F01");
        d365.Down = true;
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 11)], "TC52", Worker(), default)).Success); // the send is kept
        Assert.Null((await store.GetLinesAsync(Co, id, "F01", 1, default))[0].OnHand);
        d365.Down = false;
        _now = _now.AddHours(2);
        Assert.Equal(1, await svc.OnHandForReviewAsync(Co, id, default));
        var ver = (await svc.ViewAsync(Co, id, default))!.Bins.Single().Versions[0];
        Assert.False(ver.OnHandAtCount);
        Assert.Equal(_now, ver.OnHandAt);
        Assert.Equal(_now, (await store.GetLinesAsync(Co, id, "F01", 1, default))[0].OnHandAt);
    }

    [Fact]
    public async Task A_posted_count_keeps_one_row_per_item_and_location_without_the_worker()
    {
        var (svc, d365, _, results, rows) = New();
        var told = new List<string>();
        svc.Posted = async (h, ct) => { told.Add(h.CountId); await results.RecordAsync(h, ct); };
        var id = await Released(svc, "F01", "F02");
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 11), L("40388", 8)], "TC52", Worker(), default)).Success);
        Assert.True((await svc.SubmitBinAsync(Co, id, "F02", "s2", false, [L("40115", 4)], "TC52", Worker("Lena"), default)).Success);
        Assert.True((await svc.RecountAsync(Co, id, ["F01"], Sup, default)).Success);
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s3", false, [L("40115", 6), L("40388", 8)], "TC52", Worker("Ravi"), default)).Success);
        Assert.True((await svc.AcceptAsync(Co, id, "F01", 2, Sup, default)).Success);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);
        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        for (var i = 0; i < 50 && told.Count == 0; i++) await Task.Delay(20); // posting finishes in the background
        Assert.Equal([id], told);

        var kept = (await rows.ListAsync(CountResults.Pk(Co), default)).Select(r => r.Value).OrderBy(r => r.ItemId).ToList();
        Assert.Equal(["40115", "40388"], kept.Select(r => r.ItemId));
        var milk = kept[0];
        // F01 first said 11 and the recount 6; F02 said 4: first 15, in the journal 10, on-hand 10.
        Assert.Equal((15m, 10m, 10m, 0m), (milk.FirstQuantity, milk.Quantity, milk.OnHand!.Value, milk.Difference!.Value));
        Assert.Equal(("Dairy", ResultMethods.AtCount, "S0104", "2026-12-18"), (milk.Category, milk.Method, milk.Store, milk.Day));
        Assert.DoesNotContain(typeof(ItemResult).GetProperties(), p => p.Name.Contains("Worker") || p.Name.Contains("CountedBy"));

        // Seen posted again (the status timer): the same rows, not a second set.
        await results.RecordAsync((await svc.ViewAsync(Co, id, default))!.Header, default);
        Assert.Equal(2, (await rows.ListAsync(CountResults.Pk(Co), default)).Count);
    }

    [Fact]
    public async Task Counts_posted_before_results_were_kept_are_filled_once_as_old_method_and_old_rows_go()
    {
        var (svc, d365, store, results, rows) = New();
        svc.ReadOnHandAtCount = false;
        var id = await Released(svc, "F01");
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 7)], "TC52", Worker(), default)).Success);
        await svc.OnHandForReviewAsync(Co, id, default);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);
        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        for (var i = 0; i < 50 && (await svc.ViewAsync(Co, id, default))!.Header.Posted is null; i++) await Task.Delay(20);

        Assert.Equal(1, await results.BackfillOnceAsync(Co, default));
        Assert.Equal(ResultMethods.OldMethod, (await rows.ListAsync(CountResults.Pk(Co), default)).Single().Value.Method);
        Assert.Equal(0, await results.BackfillOnceAsync(Co, default)); // once

        Assert.Single(await results.ListAsync(Co, "2026-12-18", "S0104", default));
        Assert.Empty(await results.ListAsync(Co, "2026-12-19", null, default));
        _now = _now.AddDays(399);
        Assert.Equal(0, await results.CleanAsync(Co, new CleanupSetup().CountResultDays, default));
        _now = _now.AddDays(2);
        Assert.Equal(1, await results.CleanAsync(Co, new CleanupSetup().CountResultDays, default));
        Assert.Empty(await rows.ListAsync(CountResults.Pk(Co), default));
    }
}
