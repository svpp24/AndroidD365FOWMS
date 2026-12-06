using HsMobileOps.TokenFunction.Hub;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class FeedbackRowsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static HubFeedback F(int i, string status = "New", string company = "BSP", string wh = "S1", string type = "Problem", string user = "U1") => new()
    {
        FeedbackId = $"F{i:D4}", Status = status, Company = company, WarehouseId = wh, FeedbackType = type, UserName = user, SubmittedUtc = T0.AddMinutes(i),
    };

    [Fact]
    public async Task Pages_come_newest_first_from_the_index_with_tallies_kept_on_every_change()
    {
        var rows = new FeedbackRows(new MemoryRows<HubFeedback>(), new MemoryRows<HubFeedback>(), new MemoryRows<FeedbackTally>(), ready: true);
        for (var i = 1; i <= 30; i++) await rows.SaveAsync(HubStores.FeedbackPk, $"F{i:D4}", F(i, wh: i % 2 == 0 ? "S1" : "S2"), default, "");
        await rows.SaveAsync(HubStores.FeedbackPk, "F0031", F(31, company: ""), default, "");   // no company: every company sees it
        await rows.SaveAsync(HubStores.FeedbackPk, "F0032", F(32, company: "DAT"), default, "");

        var page2 = await rows.NewestAsync("BSP", ["New"], _ => true, 10, 10, default);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"F{21 - i:D4}"), page2.Select(f => f.FeedbackId));
        Assert.Equal("F0031", (await rows.NewestAsync("BSP", ["New"], _ => true, 0, 1, default)).Single().FeedbackId);
        Assert.Equal(31, (await rows.TalliesAsync("BSP", default)).Sum(t => t.N));

        var f = (await rows.GetAsync(HubStores.FeedbackPk, "F0030", default))!;
        f.Value.Status = "Done";
        await rows.SaveAsync(HubStores.FeedbackPk, "F0030", f.Value, default, f.ETag);
        await rows.DeleteAsync(HubStores.FeedbackPk, "F0029", default);
        var t = await rows.TalliesAsync("BSP", default);
        Assert.Equal((29, 1), (t.Where(x => x.Status == "New").Sum(x => x.N), t.Where(x => x.Status == "Done").Sum(x => x.N)));
        Assert.Equal(["F0030"], (await rows.NewestAsync("BSP", ["Done"], _ => true, 0, 50, default)).Select(x => x.FeedbackId));
        Assert.DoesNotContain("F0029", (await rows.NewestAsync("BSP", FeedbackRows.Statuses, _ => true, 0, 50, default)).Select(x => x.FeedbackId));
        Assert.Equal(16, (await rows.NewestAsync("BSP", ["New", "Done"], x => x.WarehouseId == "S1", 0, 50, default)).Count);
        Assert.Equal("F0032", (await rows.OfUserAsync("u1", 1, default)).Single().FeedbackId);
        Assert.Equal(["F0001", "F0002"], (await rows.OlderThanAsync("BSP", T0.AddMinutes(2.5), default)).Select(x => x.FeedbackId));
    }

    [Fact]
    public async Task Feedback_saved_before_the_index_is_indexed_once_by_the_backfill()
    {
        var main = new MemoryRows<HubFeedback>();
        for (var i = 1; i <= 1203; i++) await main.SaveAsync(HubStores.FeedbackPk, $"F{i:D4}", F(i, status: i % 3 == 0 ? "Done" : "New"), default);
        var rows = new FeedbackRows(main, new MemoryRows<HubFeedback>(), new MemoryRows<FeedbackTally>());
        Assert.True((await rows.ReadyAsync(TimeSpan.FromSeconds(30), default)).Ready);
        var t = await rows.TalliesAsync("BSP", default);
        Assert.Equal((802, 401), (t.Where(x => x.Status == "New").Sum(x => x.N), t.Where(x => x.Status == "Done").Sum(x => x.N)));
        Assert.Equal("F1202", (await rows.NewestAsync("BSP", ["New"], _ => true, 0, 1, default)).Single().FeedbackId);

        // A second server finds it done; a save after it is indexed as usual.
        var again = new FeedbackRows(main, rows.Index, rows.Tallies);
        Assert.True((await again.ReadyAsync(TimeSpan.FromSeconds(5), default)).Ready);
        await again.SaveAsync(HubStores.FeedbackPk, "F9999", F(9999), default, "");
        Assert.Equal(803, (await again.TalliesAsync("BSP", default)).Where(x => x.Status == "New").Sum(x => x.N));
    }
}
