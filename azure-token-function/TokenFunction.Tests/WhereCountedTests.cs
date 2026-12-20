// "Already counted?" on the handheld (idea G, 20 Dec 2026).
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class WhereCountedTests
{
    private static readonly Actor Sup = new("SAHMED", "Portal"), Aisha = new("Aisha", "Handheld 1"), Ben = new("Ben", "Handheld 2");
    private DateTimeOffset _now = DateTimeOffset.UtcNow.AddHours(-30);
    private readonly CountService _svc;

    public WhereCountedTests() => _svc = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance, () => _now);

    private async Task<string> Make(string type, params string[] bins)
    {
        var made = await _svc.CreateAsync("r", "BSP", "CHDC", type, "", "", null, bins.Select(b => new BinInput(b, "", "STOCK")).ToList(), true, Sup, default,
            cycleItems: type == CountTypes.Cycle ? ["I1", "I2"] : null);
        Assert.True(made.Success, made.Message);
        return (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
    }

    private async Task Count(string id, string bin, Actor who, params string[] items) =>
        Assert.True((await _svc.SubmitBinAsync("BSP", id, bin, Guid.NewGuid().ToString(), false,
            items.Select((i, n) => new CountLine { LineId = $"{n}", ItemId = i, Quantity = 7, UnitId = "PCS", WMSLocationId = "STOCK" }).ToList(), "D1", who, default)).Success);

    private Task<ItemSightings> Ask(string item, DateTimeOffset since, string user = "Aisha") => _svc.WhereCountedAsync("BSP", "CHDC", item, user, since, default);

    [Fact]
    public async Task Says_where_by_whom_and_when_today_but_not_yesterday_or_cancelled()
    {
        var id = await Make(CountTypes.Hazard, "A1", "A2", "A3");
        await Count(id, "A1", Aisha, "I1");
        var midnight = _now.AddHours(1);
        _now = _now.AddHours(5);
        await Count(id, "A2", Ben, "i1", "I2");
        await Count(id, "A3", Ben, "I2");

        var one = Assert.Single((await Ask("I1", midnight)).Counted);
        Assert.Equal((id, "A2", "STOCK", "Ben", false), (one.CountId, one.BinId, one.Location, one.By, one.InProgress));
        Assert.Equal(_now, one.At);
        Assert.Equal(2, (await Ask("I1", midnight.AddHours(-2))).Counted.Count);
        Assert.Empty((await Ask("I9", midnight)).Counted);

        Assert.True((await _svc.CancelAsync("BSP", id, Sup, default)).Success);
        Assert.Empty((await Ask("I1", midnight)).Counted);
    }

    [Fact]
    public async Task A_bin_being_counted_shows_and_an_open_cycle_count_says_where_it_is_still_to_count()
    {
        var id = await Make(CountTypes.Cycle, "B1", "B2", "B3");
        var claim = await _svc.ClaimBinAsync("BSP", id, "B1", Ben, default, "D2");
        var claimId = (string)claim.Payload!.GetType().GetProperty("ClaimId")!.GetValue(claim.Payload)!;
        Assert.True((await _svc.SaveProgressAsync("BSP", id, "B1", claimId, [new CountLine { LineId = "1", ItemId = "I1", Quantity = 3 }], "D2", Ben, default)).Success);
        await Count(id, "B2", Aisha, "I1");

        var r = await Ask("I1", _now.AddHours(-1));
        Assert.Equal([("B1", "Ben", true), ("B2", "Aisha", false)], r.Counted.OrderBy(c => c.BinId).Select(c => (c.BinId, c.By, c.InProgress)));
        Assert.Equal(["B3"], r.ToCount.Select(c => c.BinId));
        Assert.Empty((await Ask("I9", _now.AddHours(-1))).ToCount);
    }

    [Fact]
    public async Task The_handhelds_answer_never_has_a_quantity()
    {
        _now = DateTimeOffset.UtcNow;
        var id = await Make(CountTypes.Hazard, "A1");
        await Count(id, "A1", Aisha, "I1");
        async Task<JsonNode> Call(string extra)
        {
            var body = System.Text.Encoding.UTF8.GetBytes($"{{\"_request\":{{\"DataAreaId\":\"BSP\",\"WarehouseId\":\"CHDC\",\"UserName\":\"Ben\",\"ItemId\":\"I1\"{extra}}}}}");
            return JsonNode.Parse((await new CountBinApi(_svc).HandleAsync(new Session("D1", "r", DateTimeOffset.MaxValue), "whereCounted", body, default)).Body)!;
        }
        var ok = await Call($",\"Since\":\"{_now.AddHours(-1):o}\"");
        var payload = ok["PayloadJson"]!.ToString();
        Assert.Contains("\"By\":\"Aisha\"", payload);
        Assert.DoesNotContain("uantity", payload);
        Assert.Equal("INVALID_REQUEST", (await Call(""))["ErrorCode"]!.ToString());
    }
}
