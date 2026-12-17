// Counting plan phase 2 (18 Dec 2026): likely causes. One made-up case per cause is found; the same case the other way is not.
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Postings;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class CauseTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-17T09:30:00Z");
    private static readonly (string, decimal)[] Units = [("Pieces", 1), ("Pack", 6), ("Box", 24)];

    private static CauseLine Line(decimal counted, decimal onHand, string loc = "STOCK", string item = "CHP-1001") =>
        new($"{item}|{loc}", item, item, loc, counted, onHand);

    private static Posting Post(string type, string state, string warehouse, string item, decimal qty, string unit = "Pieces", string doc = "PO-161763") => new()
    {
        Company = "BSP", Key = Guid.NewGuid().ToString("N"), DocumentType = type, State = state, SourceId = doc, ReceivedUtc = At,
        Request = new JsonObject { ["LinesJson"] = new JsonArray(new JsonObject { ["ItemId"] = item, ["Quantity"] = qty, ["UnitId"] = unit, ["WarehouseId"] = warehouse }).ToJsonString() }.ToJsonString(),
    };

    private static Cause? Find(CauseLine l, IEnumerable<Posting>? postings = null, IReadOnlyList<CauseLine>? others = null) =>
        Causes.Find(l, Causes.Waiting(postings ?? [], "CHFT"), Units, others ?? [l]);

    [Theory]
    [InlineData(Causes.Receipt, Posting.Pending, Causes.ReceiptNotPosted)]
    [InlineData(Causes.Receipt, Posting.Failed, Causes.ReceiptNotPosted)]
    [InlineData(Causes.TransferIn, Posting.Sent, Causes.TransferNotReceived)]
    public void Goods_waiting_to_be_received_explain_a_count_higher_than_D365FO_never_lower(string type, string state, string cause)
    {
        var p = Post(type, state, "CHFT", "CHP-1001", 5);
        var higher = Find(Line(15, 10), [p])!;
        Assert.Equal((cause, Causes.Strong), (higher.Name, higher.Strength));
        Assert.Equal(p.Key, higher.Posting);
        Assert.Equal((cause, Causes.Possible), (Find(Line(13, 10), [p])!.Name, Find(Line(13, 10), [p])!.Strength)); // not the same quantity
        Assert.Equal(Causes.NoCause, Find(Line(5, 10), [p])!.Name);                                                  // lower: not this
        Assert.Equal(Causes.NoCause, Find(Line(15, 10), [Post(type, state, "CHGM", "CHP-1001", 5)])!.Name);         // another store
        Assert.Equal(Causes.NoCause, Find(Line(15, 10), [Post(type, Posting.Done, "CHFT", "CHP-1001", 5)])!.Name);  // posted already
    }

    [Fact]
    public void A_shipment_not_posted_explains_a_count_lower_than_D365FO_and_units_are_converted()
    {
        var p = Post(Causes.TransferOut, Posting.Pending, "CHFT", "CHP-1001", 1, "Box");
        Assert.Equal((Causes.TransferNotShipped, Causes.Strong), (Find(Line(6, 30), [p])!.Name, Find(Line(6, 30), [p])!.Strength));
        Assert.Equal(Causes.NoCause, Find(Line(54, 30), [p])!.Name);
    }

    [Fact]
    public void A_count_in_the_wrong_unit_is_found_both_ways_but_not_when_D365FO_has_none()
    {
        Assert.Equal((Causes.WrongUnit, Causes.Strong), (Find(Line(48, 2))!.Name, Find(Line(48, 2))!.Strength)); // 2 boxes counted as pieces... read as 48
        Assert.Equal(Causes.WrongUnit, Find(Line(2, 48))!.Name);                                                   // 2 counted where 48 pieces are
        Assert.Equal(Causes.NoCause, Find(Line(3, 0))!.Name);
        Assert.Equal(Causes.NoCause, Find(Line(49, 2))!.Name);
    }

    [Fact]
    public void Stock_put_in_another_location_is_found_from_the_opposite_difference_there()
    {
        var here = Line(14, 10, "STOCK");
        var there = Line(6, 10, "STOCK-CAGE");
        Assert.Equal((Causes.WrongLocation, Causes.Strong), (Find(here, others: [here, there])!.Name, Find(here, others: [here, there])!.Strength));
        Assert.Equal(Causes.Possible, Find(here, others: [here, Line(8, 10, "STOCK-CAGE")])!.Strength);
        Assert.Equal(Causes.NoCause, Find(here, others: [here, Line(16, 10, "STOCK-CAGE")])!.Name);  // both over: not a move
        Assert.Equal(Causes.NoCause, Find(here, others: [here, Line(6, 10, "STOCK", "CHP-1002")])!.Name);
    }

    [Fact]
    public void A_strong_match_wins_over_an_earlier_possible_one_and_no_difference_has_no_cause()
    {
        var p = Post(Causes.Receipt, Posting.Pending, "CHFT", "CHP-1001", 3); // possible: 3 against a gap of 4
        var here = Line(14, 10);
        var there = Line(6, 10, "STOCK-CAGE");
        Assert.Equal(Causes.WrongLocation, Find(here, [p], [here, there])!.Name);
        Assert.Equal(Causes.ReceiptNotPosted, Find(here, [p], [here])!.Name);
        Assert.Null(Find(Line(10, 10), [p]));
    }
}
