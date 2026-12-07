using HsMobileOps.TokenFunction.Counting;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

/// <summary>Journal lines one page at a time (user, 4 Dec 2026: large counts took long to load).</summary>
public class JournalLinesTests
{
    private static JournalLineRow R(string item, string loc, decimal counted, decimal? onHand, decimal? cost = 2m, bool notFound = false) =>
        new(item, "", "", "", "", "", "", loc, counted, onHand, cost, [], notFound);

    private static readonly List<JournalLineRow> Rows =
    [
        .. Enumerable.Range(1, 250).Select(i => R($"I{i:000}", "A-01", i, i % 5 == 0 ? i + 1 : i)),   // every 5th has a variance of -1
        R("I251", "B-01", 3, null),                                                                // on-hand not read
        R("GONE", "", 0, null, null, notFound: true),                                              // cycle count: not found
    ];

    [Fact]
    public void A_page_holds_its_lines_and_the_count_of_all()
    {
        var p = JournalLines.Page(Rows, 2, 100, 100, false, null);
        Assert.Equal(251, p.Total);
        Assert.Equal(3, p.Pages);
        Assert.Equal(100, p.Rows.Count);
        Assert.Equal("I101", p.Rows[0].ItemId);
        Assert.Equal(51, JournalLines.Page(Rows, 3, 100, 100, false, null).Rows.Count);
        Assert.Equal(3, JournalLines.Page(Rows, 99, 100, 100, false, null).Page);                  // past the end: the last page
    }

    [Fact]
    public void Filters_cover_every_line_and_the_summary_ignores_them()
    {
        var v = JournalLines.Page(Rows, 1, 25, 100, true, null);
        Assert.Equal(50, v.Total);
        Assert.All(v.Rows, r => Assert.True(r.HasVariance));
        Assert.Equal(251, v.Summary.Lines);
        Assert.Equal(50, v.Summary.VarianceLines);
        Assert.Equal(1, v.Summary.NotRead);
        Assert.Equal(-100m, v.Summary.VarianceValue);                                                // 50 lines x -1 x cost 2
        Assert.Equal(1, v.Summary.MissingCount);
        Assert.Equal(["I251"], JournalLines.Page(Rows, 1, 25, 100, false, "b-01").Rows.Select(r => r.ItemId));
    }

    [Fact]
    public void A_page_size_out_of_range_is_the_default()
    {
        Assert.Equal(100, JournalLines.ClampSize(5, 100));
        Assert.Equal(100, JournalLines.ClampSize(5000, 100));
        Assert.Equal(250, JournalLines.ClampSize(250, 100));
        Assert.Equal(100, JournalLines.ClampSize(null, 100));
    }
    [Fact]
    public void Not_found_lines_page_as_their_own_grid_with_on_hand_and_value()
    {
        // User, 7 Dec 2026: not found as a grid with item name and on-hand. "other": an item counted by batch, the rest of its stock.
        List<JournalLineRow> rows =
        [
            R("A", "L1", 5, 5),
            new("B", "", "", "", "", "", "", "L1", 0, 4, 3m, [], true, "Beans"),
            new("C", "", "", "", "", "", "", "L1", 0, null, null, [], true, "Cocoa"),
            new("A", "", "", "", "", "", "", "L1", 0, 2, 2m, [], true),
        ];
        var missing = JournalLines.Page(rows, 1, 25, 100, false, null, "missing");
        Assert.Equal(["B", "C"], missing.Rows.Select(r => r.ItemId));
        Assert.Equal(["B"], JournalLines.Page(rows, 1, 25, 100, false, "bean", "missing").Rows.Select(r => r.ItemId));
        Assert.Equal(["A"], JournalLines.Page(rows, 1, 25, 100, false, null, "other").Rows.Select(r => r.ItemId));
        Assert.Equal(6m, missing.Summary.NotFoundOnHand);
        Assert.Equal(-16m, missing.Summary.NotFoundValue);                                           // -(4 x 3) - (2 x 2); C not known
        Assert.Equal(["A"], JournalLines.Page(rows, 1, 25, 100, false, null).Rows.Select(r => r.ItemId));
    }
}
