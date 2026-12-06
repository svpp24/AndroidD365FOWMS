using HsMobileOps.TokenFunction.Counting;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

/// <summary>Items by location one page at a time (user, 4 Dec 2026: "add the pager to items by location").</summary>
public class LocationItemsTests
{
    private static CountBin Bin(string id, string loc, int rounds = 1) =>
        new() { BinId = id, Location = loc, Versions = Enumerable.Range(1, rounds).Select(n => new BinVersion { Number = n, Location = loc }).ToList() };

    private static CountLine L(string item, decimal qty, decimal? onHand, string loc = "", decimal? cost = 2m) =>
        new() { ItemId = item, Quantity = qty, OnHand = onHand, UnitCost = cost, WMSLocationId = loc };

    private static readonly CountBin B1 = Bin("B1", "A-2"), B2 = Bin("B2", "A-2", 2), B3 = Bin("B3", "A-10"), B4 = Bin("B4", "");

    private static List<LocationItemRow> Rows() => LocationItems.Build(
    [
        (B1, [L("I1", 3, 5), L("I2", 4, 4)]),
        (B2, [L("I1", 1, 5), L("I3", 2, null)]),
        (B3, [.. Enumerable.Range(1, 120).Select(i => L($"X{i}", 1, 0))]),
        (B4, [L("I9", 1, 0)]),
    ], new Dictionary<string, string> { ["I1"] = "First item" });

    [Fact]
    public void Bins_are_added_together_per_item_and_location()
    {
        var i1 = Rows().Single(r => r.ItemId == "I1");
        Assert.Equal(4, i1.Qty);
        Assert.Equal(-1, i1.Vq);
        Assert.Equal(-2, i1.Vv);
        Assert.Equal(2, i1.NBins);
        Assert.Equal("A-2", i1.Loc);
        Assert.Equal("First item", i1.Name);
    }

    [Fact]
    public void A_page_holds_its_rows_and_the_summaries_cover_every_row()
    {
        var bins = new List<CountBin> { B1, B2, B3, B4 };
        var p = LocationItems.Page(Rows(), bins, "all", null, null, "loc", 1, 2, 100, 100);
        Assert.Equal(124, p.Total);
        Assert.Equal(2, p.Pages);
        Assert.Equal(24, p.Rows.Count);
        Assert.Equal(["A-2", "A-10", ""], p.Locations!.Select(l => l.Loc));         // natural order, no location last
        Assert.Equal(120, p.Locations![1].Items);
        Assert.Equal(1, p.Locations![0].Bins.Single(b => b.BinId == "B2").Round);
        Assert.Equal(["B4"], p.NoLocationBins);
        Assert.Equal(1, p.FilterCounts["short"]);
        Assert.Equal(121, p.FilterCounts["over"]);
        Assert.Equal(1, p.FilterCounts["multi"]);
    }

    [Fact]
    public void Sorting_by_place_in_the_distinct_values_gives_the_natural_order()
    {
        // Mixed case, leading zeros and blanks: equal in natural order keeps the item order; blanks last both ways.
        var locs = new[] { "a-2", "A-10", "A-02", "", "b-1", "A-2", "a-1" };
        var rows = LocationItems.Build(locs.Select((l, i) => (Bin($"B{i}", l), (IReadOnlyList<CountLine>)[L($"I{i}", 1, 1, l)])), new Dictionary<string, string>());
        var bins = rows.Select((_, i) => Bin($"B{i}", locs[i])).ToList();
        foreach (var (sort, dir) in new[] { ("loc", 1), ("loc", -1), ("item", 1), ("item", -1) })
        {
            Func<LocationItemRow, string?> key = sort == "loc" ? r => r.Loc.Length == 0 ? null : r.Loc : r => r.ItemId;
            var want = dir > 0 ? rows.OrderBy(r => key(r) is null).ThenBy(key, LocationItems.Natural) : rows.OrderBy(r => key(r) is null).ThenByDescending(key, LocationItems.Natural);
            Assert.Equal(want.Select(r => r.Key), LocationItems.Page(rows, bins, "all", null, null, sort, dir, 1, 100, 100).Rows.Select(r => r.Key));
        }
    }

    [Fact]
    public void One_location_filter_search_and_sort_page_on_the_server()
    {
        var bins = new List<CountBin> { B1, B2, B3, B4 };
        Assert.Equal(3, LocationItems.Page(Rows(), bins, "all", null, "a-2", null, 1, 1, 100, 100).Total);
        Assert.Equal("I9", LocationItems.Page(Rows(), bins, "all", null, "", null, 1, 1, 100, 100).Rows.Single().ItemId);
        Assert.Equal("I1", LocationItems.Page(Rows(), bins, "all", "first", null, null, 1, 1, 100, 100).Rows.Single().ItemId);
        Assert.Equal("I1", LocationItems.Page(Rows(), bins, "short", null, null, null, 1, 1, 100, 100).Rows.Single().ItemId);
        var byVq = LocationItems.Page(Rows(), bins, "all", null, null, "vq", -1, 1, 100, 100).Rows;
        Assert.Equal(1, byVq[0].Vq);
        Assert.Equal("I3", LocationItems.Page(Rows(), bins, "all", null, null, "vq", 1, 2, 100, 100).Rows[^1].ItemId); // no on-hand: last
    }
}
