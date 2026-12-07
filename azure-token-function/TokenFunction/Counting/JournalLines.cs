namespace HsMobileOps.TokenFunction.Counting;

/// <summary>One line of a count's journal as the portal shows it: the stock, counted, D365FO on-hand and cost.</summary>
public sealed record JournalLineRow(
    string ItemId, string ConfigId, string InventSizeId, string InventColorId, string InventStyleId,
    string InventBatchId, string InventSerialId, string WMSLocationId,
    decimal Counted, decimal? OnHand, decimal? UnitCost, List<string> Bins, bool NotFound, string Name = "")
{
    public bool Known => OnHand is not null;
    public bool HasVariance => !NotFound && OnHand is { } h && Counted != h;
}

/// <summary>The totals of every line of a journal, worked out once on the server for the page header.</summary>
public sealed record JournalLinesSummary(
    int Lines, int VarianceLines, int NotRead, decimal CountedValue, decimal OnHandValue, decimal VarianceValue,
    int MissingCount, List<string> Missing, int OtherStockCount, List<string> OtherStock,
    decimal NotFoundOnHand = 0, decimal NotFoundValue = 0);

/// <summary>One page of a journal's lines (user, 4 Dec 2026: "add a parameter to control how many lines per page").</summary>
public sealed record JournalLinesPage(List<JournalLineRow> Rows, int Total, int Page, int Size, int Pages, int DefaultSize, JournalLinesSummary Summary);

/// <summary>
/// Pages a count's journal lines on the server, so the portal loads one page instead of every line
/// (500,000-line counts). Filters (variance only, search) and the summary cover every line.
/// </summary>
public static class JournalLines
{
    public const int DefaultPageSize = 100, MinPageSize = 25, MaxPageSize = 1000;
    /// <summary>The not-found item ids kept in the summary (older portals list them): the first this many.</summary>
    public const int ListedIds = 200;

    public static JournalLinesSummary Summarize(IReadOnlyList<JournalLineRow> all)
    {
        var lines = all.Where(l => !l.NotFound).ToList();
        var priced = all.Where(l => !l.NotFound && l.UnitCost is not null).ToList();
        var notFound = all.Where(l => l.NotFound).ToList();
        // An item counted by batch also gets a 0 on the item alone: its other stock here. Only the rest were not found at all.
        var countedItems = lines.Select(l => l.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = notFound.Where(l => !countedItems.Contains(l.ItemId)).Select(l => l.ItemId).ToList();
        // What going to 0 takes off (user, 7 Dec 2026: not found as a grid with its on-hand): only stock D365FO answered for.
        var other = notFound.Where(l => countedItems.Contains(l.ItemId)).Select(l => l.ItemId).ToList();
        return new JournalLinesSummary(
            Lines: lines.Count,
            VarianceLines: all.Count(l => l.HasVariance),
            NotRead: lines.Count(l => !l.Known),
            CountedValue: priced.Sum(l => l.Counted * l.UnitCost!.Value),
            OnHandValue: priced.Where(l => l.Known).Sum(l => l.OnHand!.Value * l.UnitCost!.Value),
            VarianceValue: priced.Where(l => l.HasVariance).Sum(l => (l.Counted - l.OnHand!.Value) * l.UnitCost!.Value),
            MissingCount: missing.Count, Missing: missing.Take(ListedIds).ToList(),
            OtherStockCount: other.Count, OtherStock: other.Take(ListedIds).ToList(),
            NotFoundOnHand: notFound.Sum(l => l.OnHand ?? 0m),
            NotFoundValue: notFound.Where(l => l.UnitCost is not null).Sum(l => -(l.OnHand ?? 0m) * l.UnitCost!.Value));
    }

    /// <summary>A page size in range: blank or wrong is <paramref name="fallback"/>.</summary>
    public static int ClampSize(int? size, int fallback) => size is { } s && s >= MinPageSize && s <= MaxPageSize ? s : fallback;

    /// <summary>
    /// Page <paramref name="page"/> (from 1; past the end is the last) of the lines that pass the filters: the found
    /// lines (not-found ones are listed under the table), only those with a variance when asked, and those whose
    /// item, location, batch or serial contains <paramref name="search"/>.
    /// </summary>
    public static JournalLinesPage Page(IReadOnlyList<JournalLineRow> all, int page, int size, int defaultSize, bool varianceOnly, string? search, string? notFound = null)
    {
        var q = (search ?? "").Trim();
        // notFound "missing" or "other": the lines of 0 instead, as their own grid (user, 7 Dec 2026).
        var kind = notFound is "missing" or "other" ? notFound : null;
        var countedItems = kind is null ? null : all.Where(l => !l.NotFound).Select(l => l.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shown = all.Where(l => (kind is null ? !l.NotFound && (!varianceOnly || l.HasVariance)
                : l.NotFound && countedItems!.Contains(l.ItemId) == (kind == "other"))
            && (q.Length == 0 || Has(l.ItemId, q) || Has(l.Name ?? "", q) || Has(l.WMSLocationId, q) || Has(l.InventBatchId, q) || Has(l.InventSerialId, q))).ToList();
        var pages = Math.Max(1, (shown.Count + size - 1) / size);
        var at = Math.Clamp(page, 1, pages);
        // The summary is over every line and kept with them (performance test 6 Dec 2026: summed again for every page of 500,000 lines).
        return new JournalLinesPage(shown.Skip((at - 1) * size).Take(size).ToList(), shown.Count, at, size, pages, defaultSize, Summaries.GetValue(all, Summarize));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<JournalLineRow>, JournalLinesSummary> Summaries = new();

    private static bool Has(string value, string q) => value.Contains(q, StringComparison.OrdinalIgnoreCase);
}
