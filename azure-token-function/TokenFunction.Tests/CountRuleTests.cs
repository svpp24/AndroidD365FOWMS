// Counting plan parts B and C (18 Dec 2026): count rules accept small differences and send large ones back once.
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class CountRuleTests
{
    private const string Co = "BSP", D365 = "https://contoso.operations.dynamics.com";
    private static readonly Actor Sup = new("SUPER", "Portal");
    private static Actor Worker(string w = "AISHA") => new(w, "Handheld TC52-0193");
    private static CountLine L(string item, decimal q, string loc = "SHELF") => new() { ItemId = item, Quantity = q, WMSLocationId = loc };
    private readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-18T08:00:00Z");

    private (CountService Svc, FakeD365Counting D365, MemoryCountStore Store) New()
    {
        var store = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        var svc = new CountService(store, d365, NullLogger.Instance, () => _now) { CountersOf = (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["AISHA", "BEN"]) };
        return (svc, d365, store);
    }

    private static async Task<string> Released(CountService svc, params (string Bin, string Loc)[] bins)
    {
        var r = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "test", null, bins.Select(b => new BinInput(b.Bin, b.Loc)).ToList(), true, Sup, default);
        Assert.True(r.Success, r.Message);
        return (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
    }

    private static async Task Send(CountService svc, string id, string bin, string w = "AISHA", params CountLine[] lines) =>
        Assert.True((await svc.SubmitBinAsync(Co, id, bin, Guid.NewGuid().ToString("N"), lines.Length == 0, lines, "TC52", Worker(w), default)).Success);

    private static async Task<CountBin> Bin(CountService svc, string id, string bin) => (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == bin);

    private static readonly RuleSetup Accept = new() { AcceptOn = true, AcceptValue = 5, AcceptPct = 10 };

    [Fact]
    public async Task Rules_are_checked_before_they_are_saved()
    {
        var (svc, _, _) = New();
        Assert.NotNull(await svc.SaveRulesAsync(Co, new RuleSetup { AcceptOn = true, AcceptValue = 5 }, "ADMIN", default));
        Assert.NotNull(await svc.SaveRulesAsync(Co, new RuleSetup { AcceptOn = true, AcceptValue = 5, AcceptPct = 2, RecountOn = true, RecountValue = 5 }, "ADMIN", default));
        Assert.Null(await svc.SaveRulesAsync(Co, new RuleSetup { AcceptOn = true, AcceptValue = 5, AcceptPct = 2, RecountOn = true, RecountValue = 5.01m }, "ADMIN", default));
        Assert.False((await new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance).RulesAsync(Co, default)).Any); // off until switched on
    }

    [Theory]
    [InlineData(10, 11, true)]     // 1 of 10: value 2.50, exactly 10% - just inside
    [InlineData(10, 12, false)]    // 20%: outside the %
    [InlineData(100, 102, true)]   // value 5.00 exactly, 2%
    [InlineData(100, 103, false)]  // value 7.50: outside the value
    [InlineData(10, 10, true)]     // no difference
    public async Task An_item_is_accepted_only_inside_both_limits(decimal onHand, decimal counted, bool accepted)
    {
        var (svc, d365, _) = New();
        await svc.SaveRulesAsync(Co, Accept, "ADMIN", default);
        d365.OnHandOf["A"] = (onHand, 2.5m);
        var id = await Released(svc, ("B1", "SHELF"));
        await Send(svc, id, "B1", lines: L("A", counted));
        var b = await Bin(svc, id, "B1");
        Assert.Equal(accepted ? BinStates.Accepted : BinStates.Counted, b.State);
        Assert.Equal(accepted, b.AcceptedByRules);
    }

    [Theory]
    [InlineData(0, 2.5)]    // no on-hand
    [InlineData(-3, 2.5)]   // below zero
    [InlineData(10, 0)]     // no cost price
    public async Task Never_automatic_without_on_hand_or_cost(decimal onHand, decimal cost)
    {
        var (svc, d365, _) = New();
        await svc.SaveRulesAsync(Co, Accept, "ADMIN", default);
        d365.OnHandOf["A"] = (onHand, cost);
        var id = await Released(svc, ("B1", "SHELF"));
        await Send(svc, id, "B1", lines: L("A", Math.Max(onHand, 1)));
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State);
    }

    [Fact]
    public async Task A_bin_with_one_item_inside_and_one_outside_waits_and_a_location_waits_for_all_its_bins()
    {
        var (svc, d365, _) = New();
        await svc.SaveRulesAsync(Co, Accept, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"), ("B2", "SHELF"), ("B3", "BACK"));
        await Send(svc, id, "B1", lines: [L("A", 6), L("B", 10)]);
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State); // B2 of the same location is not counted yet
        await Send(svc, id, "B2", lines: [L("A", 5)]);                       // A: 11 of 10 over both bins
        Assert.Equal(BinStates.Accepted, (await Bin(svc, id, "B1")).State);
        Assert.Equal(BinStates.Accepted, (await Bin(svc, id, "B2")).State);
        await Send(svc, id, "B3", lines: [L("A", 10, "BACK"), L("C", 20, "BACK")]); // C is 10 over: a person decides the bin
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B3")).State);
        var h = (await svc.ViewAsync(Co, id, default))!.Header;
        Assert.Contains(h.RuleDecisions, d => d.ItemId == "A" && d.Location == "BACK" && d.Kind == CountService.Accepted);
        Assert.DoesNotContain(h.RuleDecisions, d => d.ItemId == "C");
    }

    [Fact]
    public async Task Taken_back_works_until_the_journal_and_the_rules_leave_the_item_alone()
    {
        var (svc, _, store) = New();
        await svc.SaveRulesAsync(Co, Accept, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"));
        await Send(svc, id, "B1", lines: L("A", 11));
        var key = (await svc.ViewAsync(Co, id, default))!.Header.RuleDecisions.Single().Key;
        Assert.True((await svc.TakeBackAsync(Co, id, key, Sup, default)).Success);
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State);
        await svc.ApplyRulesAsync(Co, id, default);
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State);
        Assert.False((await svc.TakeBackAsync(Co, id, key, Sup, default)).Success);
        Assert.Contains((await store.GetLogAsync(Co, id, default)), e => e.What.Contains("Taken back from the count rules"));
    }

    [Fact]
    public async Task A_large_difference_in_two_bins_makes_one_recount_to_another_counter_then_waits_for_a_person()
    {
        var (svc, d365, _) = New();
        await svc.SaveRulesAsync(Co, new RuleSetup { AcceptOn = true, AcceptValue = 5, AcceptPct = 10, RecountOn = true, RecountValue = 20 }, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"), ("B2", "SHELF"));
        await Send(svc, id, "B1", lines: [L("A", 15), L("B", 10)]);
        await Send(svc, id, "B2", lines: [L("A", 5)]);                       // A: 20 of 10, worth 25
        foreach (var bin in new[] { "B1", "B2" })
        {
            var b = await Bin(svc, id, bin);
            Assert.Equal((BinStates.RecountRequested, "BEN", CountService.RuleActor), (b.State, b.AssignedTo, b.RecountAskedBy));
            Assert.Equal(["A"], b.RecountItems);                                // part C2: only the item goes back
        }
        var mid = (await svc.ViewAsync(Co, id, default))!.Header;
        Assert.Equal(1, mid.ItemRecounts["A"]);                                 // counts towards the per-item limit
        Assert.Contains(mid.RuleDecisions, d => d.ItemId == "B" && d.Kind == CountService.Accepted); // B keeps its decision
        await Send(svc, id, "B1", "BEN", [L("A", 14), L("B", 10)]);
        await Send(svc, id, "B2", "BEN", [L("A", 6)]);                         // still 20: no second recount
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State);
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B2")).State);
        Assert.Single((await svc.ViewAsync(Co, id, default))!.Header.RuleDecisions, d => d.Kind == CountService.Recount);
    }

    [Fact]
    public async Task Several_items_over_the_limit_in_one_bin_make_one_recount_listing_them_and_others_stay()
    {
        var (svc, _, store) = New();
        await svc.SaveRulesAsync(Co, new RuleSetup { RecountOn = true, RecountValue = 20 }, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"));
        await Send(svc, id, "B1", lines: [L("A", 20), L("B", 0.5m), L("C", 11)]); // A +10 (25), B -9.5 (23.75), C +1 (2.50)
        var b = await Bin(svc, id, "B1");
        Assert.Equal((BinStates.RecountRequested, 1), (b.State, b.RecountBase));
        Assert.Equal(["A", "B"], b.RecountItems);
        await Send(svc, id, "B1", "BEN", [L("A", 10), L("B", 10)]);
        var after = await Bin(svc, id, "B1");
        Assert.Equal(BinStates.Counted, after.State);                         // a person decides now
        var lines = await store.GetLinesAsync(Co, id, "B1", after.Latest!.Number, default);
        Assert.Equal(11, lines.Single(l => l.ItemId == "C").Quantity);         // C kept from the first count
    }

    [Fact]
    public async Task A_percent_of_on_hand_also_sends_an_item_back()
    {
        var (svc, _, _) = New();
        await svc.SaveRulesAsync(Co, new RuleSetup { RecountOn = true, RecountValue = 1000, RecountPct = 50 }, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"));
        await Send(svc, id, "B1", lines: L("A", 15));                          // +5 of 10 = 50%, worth only 12.50
        Assert.Equal(BinStates.RecountRequested, (await Bin(svc, id, "B1")).State);
        Assert.NotNull(await svc.SaveRulesAsync(Co, new RuleSetup { AcceptOn = true, AcceptValue = 5, AcceptPct = 10, RecountOn = true, RecountValue = 20, RecountPct = 10 }, "ADMIN", default));
    }

    [Fact]
    public async Task An_item_at_its_recount_limit_is_left_for_a_person()
    {
        var (svc, _, store) = New();
        await svc.SaveRulesAsync(Co, new RuleSetup { RecountOn = true, RecountValue = 20 }, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"));
        var h = (await svc.ViewAsync(Co, id, default))!.Header;
        h.ItemRecounts["A"] = await svc.MaxRecountsAsync(Co, default);
        await store.SaveCountAsync(h, default);
        await Send(svc, id, "B1", lines: L("A", 20));
        Assert.Equal(BinStates.Counted, (await Bin(svc, id, "B1")).State);
    }

    [Fact]
    public async Task Counts_opened_before_part_C2_keep_whole_bin_recounts()
    {
        var (svc, _, store) = New();
        await svc.SaveRulesAsync(Co, new RuleSetup { RecountOn = true, RecountValue = 20 }, "ADMIN", default);
        var id = await Released(svc, ("B1", "SHELF"));
        var h = (await svc.ViewAsync(Co, id, default))!.Header;
        h.RuleRecountsByItem = false;
        await store.SaveCountAsync(h, default);
        await Send(svc, id, "B1", lines: [L("A", 20), L("C", 10)]);
        var b = await Bin(svc, id, "B1");
        Assert.Equal((BinStates.RecountRequested, 0), (b.State, b.RecountItems.Count));
    }

    [Fact]
    public async Task Counts_opened_before_the_rules_carry_on_as_they_were()
    {
        var (svc, d365, store) = New();
        var id = await Released(svc, ("B1", "SHELF"));
        var later = new CountService(store, d365, NullLogger.Instance, () => _now.AddMinutes(5));
        await later.SaveRulesAsync(Co, Accept, "ADMIN", default);
        await Send(later, id, "B1", lines: L("A", 11));
        Assert.Equal(BinStates.Counted, (await Bin(later, id, "B1")).State);
        var id2 = await Released(later, ("B1", "SHELF"));
        await Send(later, id2, "B1", lines: L("A", 11));
        Assert.Equal(BinStates.Accepted, (await Bin(later, id2, "B1")).State);
    }
}
