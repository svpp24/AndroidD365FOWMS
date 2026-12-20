// Reasons for count differences (counting plan part C4, 20 Dec 2026).
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class CountReasonTests
{
    private static readonly Actor Sup = new("SUPER", "Portal");
    private readonly MemoryCountStore _store = new();
    private readonly CountService _counts;
    private readonly CountReasons _reasons;
    private readonly CountHeader _h = new() { Company = "BSP", Store = "S1", CountId = "S1-C-0001" };

    public CountReasonTests()
    {
        _counts = new CountService(_store, new FakeD365Counting(), NullLogger.Instance);
        _reasons = new CountReasons(new MemoryRows<ItemReason>(), _store, _counts);
    }

    private static ReasonSetup Setup(bool required, params string[] names) => new() { Required = required, Reasons = names.Select(n => new ReasonCode { Name = n }).ToList() };

    private static LocationItemRow Row(string item, decimal qty, decimal? onHand, string loc = "A1") =>
        new($"{loc}|{item}||||||", loc, item, "", "", "", "", "", "", "", qty, onHand, 2, new SortedDictionary<string, decimal> { ["B1"] = qty });

    [Fact]
    public void A_bad_list_is_refused()
    {
        Assert.Null(Setup(true, "Damaged").Problem());
        Assert.NotNull(Setup(true).Problem());
        Assert.NotNull(Setup(false, "Damaged", "damaged").Problem());
        Assert.NotNull(Setup(false, "").Problem());
        Assert.NotNull(Setup(false, "within tolerance").Problem());
        Assert.NotNull(Setup(false, new string('x', 61)).Problem());
        Assert.NotNull(new ReasonSetup { Reasons = [new() { Name = "A", Cause = "Made up" }] }.Problem());
        Assert.NotNull(new ReasonSetup { Reasons = [new() { Name = "A", Cause = Causes.WrongUnit }, new() { Name = "B", Cause = Causes.WrongUnit }] }.Problem());
    }

    [Fact]
    public async Task Only_a_reason_in_the_list_is_kept_it_is_logged_and_can_be_removed()
    {
        Assert.Null(await _reasons.SaveSetupAsync("BSP", Setup(false, " Damaged "), "ADMIN", default));
        Assert.Equal("NO_REASON", (await _reasons.SetAsync(_h, "I1||||", "Stolen", Sup, default)).ErrorCode);
        Assert.True((await _reasons.SetAsync(_h, "i1||||", "damaged", Sup, default)).Success);
        var given = Assert.Single(await _reasons.OfAsync("BSP", _h.CountId, default));
        Assert.Equal(("I1||||", "I1", "Damaged", "SUPER"), (given.Key, given.Value.ItemId, given.Value.Reason, given.Value.By));
        Assert.Contains(await _store.GetLogAsync("BSP", _h.CountId, default), l => l.What == "Reason for I1: Damaged");

        // Taken off the list: the item keeps it.
        Assert.Null(await _reasons.SaveSetupAsync("BSP", Setup(false, "Other"), "ADMIN", default));
        Assert.Single(await _reasons.OfAsync("BSP", _h.CountId, default));
        Assert.True((await _reasons.SetAsync(_h, "I1||||", "", Sup, default)).Success);
        Assert.Empty(await _reasons.OfAsync("BSP", _h.CountId, default));
    }

    [Fact]
    public async Task Not_after_the_journal()
    {
        await _reasons.SaveSetupAsync("BSP", Setup(false, "Damaged"), "ADMIN", default);
        _h.JournalRequested = true;
        Assert.Equal("JOURNAL_MADE", (await _reasons.SetAsync(_h, "I1||||", "Damaged", Sup, default)).ErrorCode);
    }

    [Fact]
    public async Task Required_holds_back_only_items_with_a_difference_and_no_reason()
    {
        List<LocationItemRow> rows = [Row("SAME", 5, 5), Row("SHORT", 3, 5), Row("OVER", 9, 5), Row("UNREAD", 4, null)];
        Task<List<LocationItemRow>> Read() => Task.FromResult(rows);
        await _reasons.SaveSetupAsync("BSP", Setup(false, "Damaged"), "ADMIN", default);
        Assert.Null(await _reasons.MissingAsync(_h, Read, default));

        await _reasons.SaveSetupAsync("BSP", Setup(true, "Damaged"), "ADMIN", default);
        Assert.Equal("2 items have a difference without a reason: SHORT, OVER.", (await _reasons.MissingAsync(_h, Read, default))!.Message);
        await _reasons.SetAsync(_h, ReviewItems.ItemKey(rows[1]), "Damaged", Sup, default);
        Assert.Equal("1 item has a difference without a reason: OVER.", (await _reasons.MissingAsync(_h, Read, default))!.Message);

        // Accepted by the count rules: "Within tolerance", until somebody takes the decision back.
        var line = new CountLine { ItemId = "OVER", WMSLocationId = "A1" };
        _h.RuleDecisions.Add(new RuleDecision { Key = CountService.RuleKey(line, "A1"), ItemId = "OVER", Location = "A1", Kind = CountService.Accepted });
        Assert.Equal([ReviewItems.ItemKey(rows[2])], CountReasons.Within(_h, rows));
        Assert.Null(await _reasons.MissingAsync(_h, Read, default));
        _h.RuleDecisions[0].TakenBackBy = "SUPER";
        Assert.NotNull(await _reasons.MissingAsync(_h, Read, default));
    }
}
