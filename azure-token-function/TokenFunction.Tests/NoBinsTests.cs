// Counts without bins, and the review's items (user, 15 Dec 2026).
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class NoBinsTests
{
    private static readonly Actor Sup = new("SAHMED", "Portal"), Worker = new("Aisha", "Handheld 1"), Other = new("Ben", "Handheld 2");

    [Fact]
    public void One_unit_per_location_whose_id_is_never_a_location()
    {
        var units = CountRules.LocationUnits(["A-01", "Cold room", "A-01-ALL", "A-VERY-LONG-LOCATION-1", "A-VERY-LONG-LOCATION-2"], "", "CHDC");
        Assert.Equal(["A-01-ALL2", "COLD-ROOM-ALL", "A-01-ALL-ALL", "A-VERY-LONG-LOCA-ALL", "A-VERY-LONG-LOC-ALL2"], units.Select(u => u.BinId));
        Assert.Equal("Cold room", units[1].Location);
        var add = CountRules.Add([], units);
        Assert.Empty(add.Errors);
        Assert.Equal(5, add.Added.Count);
        Assert.Equal(["A-01"], CountRules.LocationUnits(["A-01", "B-01"], "A-01", "CHDC").Select(u => u.Location));
        Assert.Equal(new BinInput("CHDC-ALL"), Assert.Single(CountRules.LocationUnits([], "", "CHDC")));
    }

    [Fact]
    public async Task Counted_by_location_and_every_message_says_location()
    {
        var svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", CountTypes.WallToWall, "", "", null, CountRules.LocationUnits(["A-01", "B-01"], "", "CHDC"), true, Sup, default, noBins: true);
        Assert.True(made.Success, made.Message);
        var id = (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
        Assert.Equal("NO_BINS_HERE", (await svc.AddBinsAsync("BSP", id, [new BinInput("X1")], 1, Sup, default)).ErrorCode);

        Assert.True((await svc.ClaimBinAsync("BSP", id, "A-01-ALL", Worker, default)).Success);
        var locked = await svc.ClaimBinAsync("BSP", id, "A-01-ALL", Other, default);
        var v = (await svc.ViewAsync("BSP", id, default))!;
        Assert.True(v.Header.NoBins);
        Assert.Equal("Location A-01 is being counted by Aisha. Your supervisor can release it in the portal.", CountRules.Words(v.Header, v.Bins, locked.Message!));
        Assert.Equal("A-01 v1 marked empty - arrived after the location was closed", CountRules.Words(v.Header, v.Bins, "A-01-ALL v1 marked empty - arrived after the bin was closed"));
        v.Header.NoBins = false;
        Assert.Equal(locked.Message, CountRules.Words(v.Header, v.Bins, locked.Message!));
    }

    private static async Task<System.Text.Json.Nodes.JsonNode> Ask(CountBinApi api, string op, string user, string count = "")
    {
        var body = System.Text.Encoding.UTF8.GetBytes($"{{\"_request\":{{\"DataAreaId\":\"BSP\",\"WarehouseId\":\"CHDC\",\"UserName\":\"{user}\",\"CountId\":\"{count}\"}}}}");
        var a = await api.HandleAsync(new Session("D1", "r", DateTimeOffset.MaxValue), op, body, default);
        var o = System.Text.Json.Nodes.JsonNode.Parse(a.Body)!;
        return System.Text.Json.Nodes.JsonNode.Parse(o["PayloadJson"]!.ToString())!;
    }

    [Fact]
    public async Task An_assigned_bin_is_only_its_counters_until_the_supervisor_changes_it()
    {
        var svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance);
        var api = new CountBinApi(svc);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", CountTypes.Hazard, "", "", null, [new("F01", "", "", "aisha"), new("F02", "", "", "BEN"), new("F03")], true, Sup, default);
        var id = (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;

        var mine = await Ask(api, "getCount", "Aisha", id);
        Assert.Equal(["F01", "F03"], mine["BinList"]!.AsArray().Select(b => b!["BinId"]!.ToString()));
        Assert.Equal(("F02", "BEN"), (mine["Others"]![0]!["BinId"]!.ToString(), mine["Others"]![0]!["AssignedTo"]!.ToString()));
        Assert.Equal(2, (int)(await Ask(api, "listCounts", "Aisha"))[0]!["ToCount"]!);
        var refused = await svc.ClaimBinAsync("BSP", id, "F02", Worker, default);
        Assert.Equal(("BIN_LOCKED", "Bin F02 is assigned to BEN. Your supervisor can change that in the portal."), (refused.ErrorCode, refused.Message));

        // Nothing left for Aisha: the count leaves her list, and stays on Ben's.
        foreach (var bin in new[] { "F01", "F03" }) Assert.True((await svc.SubmitBinAsync("BSP", id, bin, "S" + bin, true, [], "D1", Worker, default)).Success);
        Assert.Empty((await Ask(api, "listCounts", "Aisha")).AsArray());
        Assert.Single((await Ask(api, "listCounts", "Ben")).AsArray());

        Assert.True((await svc.AssignAsync("BSP", id, ["f02"], "AISHA", Sup, default)).Success);
        Assert.True((await svc.ClaimBinAsync("BSP", id, "F02", Worker, default)).Success);
        // Being counted: it stays with her though it is given to Ben now.
        Assert.True((await svc.AssignAsync("BSP", id, ["F02"], "BEN", Sup, default)).Success);
        Assert.Contains("F02", (await Ask(api, "getCount", "Aisha", id))["BinList"]!.AsArray().Select(b => b!["BinId"]!.ToString()));
        Assert.True((await svc.ClaimBinAsync("BSP", id, "F02", Worker, default)).Success);
        Assert.Contains("is being counted by Aisha", (await svc.ClaimBinAsync("BSP", id, "F02", Other, default)).Message);
    }

    [Fact]
    public async Task A_bin_is_marked_empty_in_the_portal_only_while_it_waits_for_a_count()
    {
        var svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", CountTypes.Hazard, "", "", null, [new("F01"), new("F02")], true, Sup, default);
        var id = (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
        Assert.True((await svc.MarkEmptyAsync("BSP", id, "F01", Sup, default)).Success);
        var f01 = (await svc.ViewAsync("BSP", id, default))!.Bins.Single(b => b.BinId == "F01");
        Assert.Equal((BinStates.Empty, "SAHMED", true), (f01.State, f01.Latest!.CountedBy, f01.Latest.Empty));
        Assert.Equal("BIN_COUNTED", (await svc.MarkEmptyAsync("BSP", id, "F01", Sup, default)).ErrorCode);
        await svc.ClaimBinAsync("BSP", id, "F02", Worker, default);
        Assert.Equal("BIN_LOCKED", (await svc.MarkEmptyAsync("BSP", id, "F02", Sup, default)).ErrorCode);
    }

    [Fact]
    public async Task A_bin_deleted_while_counted_tells_the_worker_and_restored_is_theirs_with_its_lines()
    {
        var svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance);
        var made = await svc.CreateAsync("r", "BSP", "CHDC", CountTypes.Hazard, "", "", null, [new("F01"), new("F02")], true, Sup, default);
        var id = (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
        var claim = (string)(await svc.ClaimBinAsync("BSP", id, "F01", Worker, default)).Payload!.GetType().GetProperty("ClaimId")!.GetValue((await svc.ClaimBinAsync("BSP", id, "F01", Worker, default)).Payload)!;
        Assert.True((await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("I1", 2, null, "")], "D1", Worker, default)).Success);
        Assert.True((await svc.DeleteBinAsync("BSP", id, "F01", Sup, default)).Success);
        Assert.Equal("BIN_DELETED", (await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("I1", 3, null, "")], "D1", Worker, default)).ErrorCode);
        Assert.Equal("BIN_DELETED", (await svc.SubmitBinAsync("BSP", id, "F01", "S1", false, [L("I1", 3, null, "")], "D1", Worker, default, claim)).ErrorCode);
        Assert.True((await svc.RestoreBinAsync("BSP", id, "F01", Sup, default)).Success);
        Assert.Equal("BIN_LOCKED", (await svc.ClaimBinAsync("BSP", id, "F01", Other, default)).ErrorCode);
        Assert.True((await svc.SaveProgressAsync("BSP", id, "F01", claim, [L("I1", 3, null, "")], "D1", Worker, default)).Success);
    }

    private static CountLine L(string item, decimal qty, decimal? onHand, string loc, string batch = "") =>
        new() { ItemId = item, Quantity = qty, OnHand = onHand, UnitCost = 2m, WMSLocationId = loc, InventBatchId = batch };

    [Fact]
    public void An_item_adds_its_locations_and_opens_into_them_and_their_bins()
    {
        var rows = LocationItems.Build(
        [
            (new CountBin { BinId = "B1", Location = "A-2" }, [L("I1", 3, 5, "A-2"), L("I2", 4, 4, "A-2")]),
            (new CountBin { BinId = "B2", Location = "A-2" }, [L("I1", 1, 5, "A-2")]),
            (new CountBin { BinId = "B3", Location = "A-10" }, [L("I1", 9, 2, "A-10", "X"), L("I3", 1, null, "A-10")]),
        ], new Dictionary<string, string> { ["I1"] = "First item" });

        var p = ReviewItems.Page(rows, null, null, null, 1, 1, 2);
        Assert.Equal((3, 2), (p.Total, p.Pages));
        var i1 = p.Rows[0];
        Assert.Equal(("I1", "First item", 13m, 7m, 6m, 12m, 2, 3), (i1.ItemId, i1.Name, i1.Qty, i1.OnHand, i1.Vq, i1.Vv, i1.Places, i1.Bins));
        Assert.Equal((3, 1, 0), (p.FilterCounts["all"], p.FilterCounts["over"], p.FilterCounts["short"]));
        Assert.Equal("I3", ReviewItems.Page(rows, null, null, "onhand", -1, 2, 2).Rows.Single().ItemId); // on-hand not read: last
        Assert.Equal("I1", Assert.Single(ReviewItems.Page(rows, "all", "first", null, 1, 1, 100).Rows).ItemId);

        var places = ReviewItems.Places(rows, i1.Key);
        Assert.Equal(["A-2", "A-10"], places.Select(x => x.Loc));
        Assert.Equal((4m, -1m, 3m, 1m), (places[0].Qty, places[0].Vq, places[0].Bins["B1"], places[0].Bins["B2"]));
        Assert.Equal("X", places[1].Batch);
    }
}
