// What marking a bin empty in the portal does when the bin has, had or gets items (user, 16 Dec 2026: "test all edge cases").
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class MarkEmptyTests
{
    private static readonly Actor Sup = new("SAHMED", "Portal"), Worker = new("Aisha", "Handheld 1"), Other = new("Ben", "Handheld 2");

    private static CountLine L(string item, decimal q) => new() { ItemId = item, Quantity = q, WMSLocationId = "A-01" };

    private static async Task<(CountService Svc, string Id)> New(string type = CountTypes.Hazard, ICountStore? store = null, FakeD365Counting? d365 = null, bool release = true)
    {
        var svc = new CountService(store ?? new MemoryCountStore(), d365 ?? new FakeD365Counting(), NullLogger.Instance);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", type, "", "", null, [new("F01", "A-01"), new("F02", "A-01")], release, Sup, default);
        Assert.True(made.Success, made.Message);
        return (svc, (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!);
    }

    private static string ClaimOf(CountResult r) => (string)r.Payload!.GetType().GetProperty("ClaimId")!.GetValue(r.Payload)!;
    private static async Task<CountBin> Bin(CountService svc, string id, string bin = "F01") => (await svc.ViewAsync("BSP", id, default))!.Bins.Single(b => b.BinId == bin);
    private static Task<CountResult> Empty(CountService svc, string id) => svc.MarkEmptyAsync("BSP", id, "F01", Sup, default);
    private static Task<CountResult> Count(CountService svc, string id, string sub, Actor who, string claim = "", params CountLine[] lines) =>
        svc.SubmitBinAsync("BSP", id, "F01", sub, lines.Length == 0, lines, who.Where, who, default, claim);

    [Fact]
    public async Task Refused_while_a_worker_has_items_in_it_and_after_it_was_counted()
    {
        var (svc, id) = await New();
        var claim = ClaimOf(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default));
        await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("A", 5)], "d1", Worker, default);
        Assert.Equal("BIN_LOCKED", (await Empty(svc, id)).ErrorCode);
        // The worker deleted every line again: still theirs.
        await svc.SaveProgressAsync("BSP", id, "F01", claim, [], "d1", Worker, default);
        Assert.Equal("BIN_LOCKED", (await Empty(svc, id)).ErrorCode);
        Assert.True((await Count(svc, id, "s1", Worker, claim, L("A", 5))).Success);
        Assert.Equal("BIN_COUNTED", (await Empty(svc, id)).ErrorCode);
        Assert.Equal(5, (await Bin(svc, id)).Latest!.Quantity);
    }

    [Fact]
    public async Task Refused_for_a_deleted_bin_and_for_a_count_not_released_or_cancelled()
    {
        var (svc, id) = await New();
        await svc.ClaimBinAsync("BSP", id, "F01", Worker, default);
        await svc.DeleteBinAsync("BSP", id, "F01", Sup, default);
        Assert.Equal("NO_BIN", (await Empty(svc, id)).ErrorCode);
        await svc.CancelAsync("BSP", id, Sup, default);
        Assert.Equal("COUNT_CLOSED", (await svc.MarkEmptyAsync("BSP", id, "F02", Sup, default)).ErrorCode);
        var (draft, d) = await New(release: false);
        Assert.Equal("NOT_RELEASED", (await Empty(draft, d)).ErrorCode);
    }

    [Fact]
    public async Task After_a_release_without_the_lines_the_old_handhelds_items_are_refused()
    {
        var (svc, id) = await New();
        var claim = ClaimOf(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default));
        await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("A", 5)], "d1", Worker, default);
        await svc.ReleaseBinAsync("BSP", id, "F01", false, Sup, default);
        Assert.True((await Empty(svc, id)).Success);
        Assert.Equal("BIN_RELEASED", (await Count(svc, id, "s1", Worker, claim, L("A", 5))).ErrorCode);
        Assert.Equal("BIN_COUNTED", (await svc.ClaimBinAsync("BSP", id, "F01", Other, default)).ErrorCode);
    }

    [Fact]
    public async Task On_a_recount_the_earlier_rounds_items_stay_and_can_still_be_accepted()
    {
        var (svc, id) = await New();
        await Count(svc, id, "s1", Worker, "", L("A", 5));
        await svc.RecountAsync("BSP", id, ["F01"], Sup, default);
        Assert.True((await Empty(svc, id)).Success);
        var b = await Bin(svc, id);
        Assert.Equal((2, true, 5m), (b.Versions.Count, b.Latest!.Empty, b.Versions[0].Quantity));
        await svc.AcceptAsync("BSP", id, "F01", 1, Sup, default);
        var totals = (await svc.JournalTotalsAsync("BSP", id, default)).Totals;
        Assert.Equal(5, Assert.Single(totals).Value.Quantity);
    }

    [Fact]
    public async Task Items_counted_offline_and_sent_later_replace_the_empty_round_until_it_is_accepted()
    {
        var (svc, id) = await New();
        await Empty(svc, id);
        Assert.True((await Count(svc, id, "offline", Worker, "", L("A", 5))).Success);
        var b = await Bin(svc, id);
        Assert.Equal((BinStates.Counted, 5m), (b.State, b.Latest!.Quantity));

        // Accepted as empty before they arrive: kept as a round, the accepted one stands.
        (svc, id) = await New();
        await Empty(svc, id);
        await svc.AcceptAllAsync("BSP", id, Sup, default);
        Assert.True((await Count(svc, id, "offline", Worker, "", L("A", 5))).Success);
        b = await Bin(svc, id);
        Assert.Equal((BinStates.Accepted, 1, 5m), (b.State, b.AcceptedVersion, b.Latest!.Quantity));
    }

    /// <summary>Runs an action just before one save of a bin: what another user does in the moment between reading and saving.</summary>
    public class Meanwhile : System.Reflection.DispatchProxy
    {
        public ICountStore Inner = null!;
        public Func<Task>? Then;
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            if (m!.Name == nameof(ICountStore.SaveBinAsync) && Then is { } then) { Then = null; then().GetAwaiter().GetResult(); }
            try { return m.Invoke(Inner, a); }
            catch (System.Reflection.TargetInvocationException e) { throw e.InnerException!; }
        }
    }

    [Theory]
    [InlineData("count")]
    [InlineData("claim")]
    [InlineData("empty")]
    public async Task In_the_same_moment_as_someone_else_the_other_one_stands(string other)
    {
        var inner = new MemoryCountStore();
        var proxy = System.Reflection.DispatchProxy.Create<ICountStore, Meanwhile>();
        var race = (Meanwhile)(object)proxy;
        race.Inner = inner;
        var (svc, id) = await New(store: proxy);
        race.Then = () => other switch
        {
            "count" => Count(svc, id, "s1", Worker, "", L("A", 5)),
            "claim" => svc.ClaimBinAsync("BSP", id, "F01", Worker, default),
            _ => Empty(svc, id),
        };
        var r = await Empty(svc, id);
        Assert.Equal(other == "claim" ? "BIN_LOCKED" : "BIN_COUNTED", r.ErrorCode);
        var b = await Bin(svc, id);
        Assert.Equal(other == "claim" ? 0 : 1, b.Versions.Count);
        if (other == "count") Assert.Equal(5, b.Latest!.Quantity);
    }

    [Fact]
    public async Task Stock_nobody_found_is_0_in_a_wall_to_wall_count_and_left_alone_in_a_hazard_count()
    {
        foreach (var type in new[] { CountTypes.WallToWall, CountTypes.Hazard })
        {
            var (svc, id) = await New(type);
            await Empty(svc, id);
            await svc.SubmitBinAsync("BSP", id, "F02", "s2", false, [L("A", 5)], "d1", Worker, default);
            var v = (await svc.ViewAsync("BSP", id, default))!;
            // Both bins are in A-01, where D365FO holds A and B: A was found in the other bin, B nowhere.
            var zero = CountService.HeldZeroLines(["A-01\tA", "A-01\tB"], [L("A", 5)], v.Bins).ToList();
            Assert.Equal("B", Assert.Single(zero).Key.ItemId);
            if (type == CountTypes.Hazard) Assert.Empty((await svc.NotFoundLinesAsync(v.Header, v.Bins, [], true, default))!);
        }
    }

    // ---------- the other supervisor actions ----------

    private static async Task<(CountService Svc, string Id, Meanwhile Race)> Racing()
    {
        var proxy = System.Reflection.DispatchProxy.Create<ICountStore, Meanwhile>();
        var race = (Meanwhile)(object)proxy;
        race.Inner = new MemoryCountStore();
        var (svc, id) = await New(store: proxy);
        return (svc, id, race);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("release")]
    [InlineData("assign")]
    public async Task A_handheld_saving_in_the_same_moment_is_no_error_and_loses_no_lines(string action)
    {
        var (svc, id, race) = await Racing();
        var claim = ClaimOf(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default));
        race.Then = () => svc.SaveProgressAsync("BSP", id, "F01", claim, [L("A", 5)], "d1", Worker, default);
        var r = action switch
        {
            "delete" => await svc.DeleteBinAsync("BSP", id, "F01", Sup, default),
            "release" => await svc.ReleaseBinAsync("BSP", id, "F01", true, Sup, default),
            _ => await svc.AssignAsync("BSP", id, ["F01"], "Ben", Sup, default),
        };
        Assert.True(r.Success, r.Message);
        var b = await Bin(svc, id);
        if (action == "release") Assert.Equal((BinStates.Counted, 5m), (b.State, b.Latest!.Quantity)); // the line that came just then is kept too
        else Assert.Equal((5m, "Aisha"), (b.ProgressQuantity, b.ClaimedBy));
    }

    [Fact]
    public async Task A_bin_opened_in_the_moment_it_is_deleted_is_marked_not_removed()
    {
        var (svc, id, race) = await Racing();
        var claim = "";
        race.Then = async () => claim = ClaimOf(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default));
        Assert.True((await svc.DeleteBinAsync("BSP", id, "F01", Sup, default)).Success);
        Assert.True((await Bin(svc, id)).IsDeleted);
        Assert.True((await svc.RestoreBinAsync("BSP", id, "F01", Sup, default)).Success);
        Assert.True((await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("A", 1)], "d1", Worker, default)).Success);
    }

    [Fact]
    public async Task Delete_and_restore_twice_and_a_count_with_every_bin_deleted()
    {
        var (svc, id) = await New();
        Assert.Equal("NOT_DELETED", (await svc.RestoreBinAsync("BSP", id, "F01", Sup, default)).ErrorCode);
        foreach (var bin in new[] { "F01", "F02" })
        {
            await svc.SubmitBinAsync("BSP", id, bin, "s-" + bin, false, [L("A", 5)], "d1", Worker, default);
            Assert.True((await svc.DeleteBinAsync("BSP", id, bin, Sup, default)).Success);
            Assert.Equal("NO_BIN", (await svc.DeleteBinAsync("BSP", id, bin, Sup, default)).ErrorCode);
        }
        // Nothing left to review: no journal of nothing.
        Assert.Equal(CountStates.Counting, (await svc.ViewAsync("BSP", id, default))!.State);
        Assert.False((await svc.CreateJournalAsync("BSP", id, Sup, default)).Success);
        Assert.True((await svc.RestoreBinAsync("BSP", id, "F01", Sup, default)).Success);
        Assert.Equal((BinStates.Counted, 5m), ((await Bin(svc, id)).State, (await Bin(svc, id)).Latest!.Quantity));
        Assert.Equal(CountStates.Review, (await svc.ViewAsync("BSP", id, default))!.State);
    }

    [Fact]
    public async Task A_bin_assigned_to_someone_else_while_counted_stays_with_its_counter_until_released()
    {
        var (svc, id) = await New();
        var claim = ClaimOf(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default));
        await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("A", 5)], "d1", Worker, default);
        await svc.AssignAsync("BSP", id, ["F01"], "Ben", Sup, default);
        Assert.Equal("BIN_LOCKED", (await svc.ClaimBinAsync("BSP", id, "F01", Other, default)).ErrorCode);
        Assert.True((await svc.ClaimBinAsync("BSP", id, "F01", Worker, default)).Success);
        await svc.ReleaseBinAsync("BSP", id, "F01", false, Sup, default);
        Assert.Contains("assigned to BEN", (await svc.ClaimBinAsync("BSP", id, "F01", Worker, default)).Message);
        Assert.True((await svc.ClaimBinAsync("BSP", id, "F01", Other, default)).Success);

        // Counted offline by someone it is not assigned to: kept, nothing counted is lost.
        await svc.AssignAsync("BSP", id, ["F02"], "Ben", Sup, default);
        Assert.True((await svc.SubmitBinAsync("BSP", id, "F02", "offline", false, [L("B", 2)], "d1", Worker, default)).Success);
        // The recount goes to the one it is assigned to.
        await svc.RecountAsync("BSP", id, ["F02"], Sup, default);
        Assert.Equal("BIN_LOCKED", (await svc.ClaimBinAsync("BSP", id, "F02", Worker, default)).ErrorCode);
        // Deleted bins are not assigned; blank: anyone again.
        Assert.Equal("NO_BIN", (await svc.AssignAsync("BSP", id, ["NOPE"], "Ben", Sup, default)).ErrorCode);
        await svc.AssignAsync("BSP", id, ["F02"], " ", Sup, default);
        Assert.True((await svc.ClaimBinAsync("BSP", id, "F02", Worker, default)).Success);
    }

    [Fact]
    public async Task A_location_marked_empty_in_a_count_without_bins_is_counted_as_0_by_its_own_name()
    {
        var svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", CountTypes.WallToWall, "", "", null, CountRules.LocationUnits(["A-01", "B-01"], "", "CHDC"), true, Sup, default, noBins: true);
        var id = (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
        Assert.True((await svc.MarkEmptyAsync("BSP", id, "A-01-ALL", Sup, default)).Success);
        var v = (await svc.ViewAsync("BSP", id, default))!;
        Assert.Equal("A-01", v.Bins.Single(b => b.BinId == "A-01-ALL").Latest!.Location);
        Assert.Equal(["A-01", "A-01"], CountService.HeldZeroLines(["A-01\tA", "A-01\tB"], [], v.Bins).Select(z => z.Key.WMSLocationId));
    }
}
