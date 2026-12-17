namespace HsMobileOps.TokenFunction.Counting;

/// <summary>One item at one location on Items by location: the latest round of every bin, added together.</summary>
public sealed record LocationItemRow(
    string Key, string Loc, string ItemId, string Name, string ConfigId, string InventSizeId, string InventColorId, string InventStyleId,
    string InventBatchId, string InventSerialId, decimal Qty, decimal? OnHand, decimal? Cost, SortedDictionary<string, decimal> Bins,
    bool AtReview = false)
{
    // AtReview: on-hand was read when the review opened, not when the bin was sent, so sales since can show as short (phase 1).
    public decimal? Vq => OnHand is { } h ? Qty - h : null;
    public decimal? Vv => Vq is { } v && Cost is { } c ? v * c : null;
    public int NBins => Bins.Count;
    public string Dims => string.Join(" · ", new[] { ConfigId, InventSizeId, InventColorId, InventStyleId, InventBatchId, InventSerialId }.Where(d => d.Length > 0));
}

/// <summary>A bin counted at a location, with the index of its latest round (0 = first count).</summary>
public sealed record LocationBin(string BinId, int Round);

/// <summary>A location's totals for the grouped view: every item there, whatever the filter.</summary>
public sealed record LocationSummary(string Loc, int Items, List<LocationBin> Bins, decimal? OnHand, decimal? Counted, decimal? Variance, decimal? VarianceValue);

public sealed record LocationItemsTotals(int Items, decimal Counted, decimal OnHand, decimal VarianceValue);

/// <summary>One page of Items by location, with what the page header needs over every row.</summary>
public sealed record LocationItemsPage(
    List<LocationItemRow> Rows, int Total, int Page, int Size, int Pages, int DefaultSize,
    List<LocationSummary>? Locations, Dictionary<string, int> FilterCounts, LocationItemsTotals Totals, List<string> NoLocationBins);

/// <summary>
/// Items by location on the server (user, 4 Dec 2026: "add the pager to items by location"): the rows are built
/// once from the latest round of every live bin, and the browser loads one page of them.
/// </summary>
public static class LocationItems
{
    public static readonly string[] Filters = ["all", "over", "short", "multi"];

    /// <summary>Where a bin is: its latest round's location, else the bin's.</summary>
    public static string BinLocation(CountBin b) => ((b.Shown?.Location is { Length: > 0 } l ? l : b.Location) ?? "").Trim();

    /// <summary>The bins the page shows: not deleted and counted at least once.</summary>
    public static List<CountBin> LiveBins(IEnumerable<CountBin> bins) => bins.Where(b => !b.IsDeleted && b.Versions.Count > 0).ToList();

    public static List<LocationItemRow> Build(IEnumerable<(CountBin Bin, IReadOnlyList<CountLine> Lines)> bins, IReadOnlyDictionary<string, string> names)
    {
        var by = new Dictionary<string, (string Loc, CountLine Row, decimal Qty, decimal? OnHand, decimal? Cost, SortedDictionary<string, decimal> Bins, bool AtReview)>();
        foreach (var (bin, lines) in bins)
            foreach (var l in lines)
            {
                var loc = (l.WMSLocationId is { Length: > 0 } w ? w : BinLocation(bin)).Trim();
                var key = string.Join("|", loc, l.ItemId, l.ConfigId, l.InventSizeId, l.InventColorId, l.InventStyleId, l.InventBatchId, l.InventSerialId).ToUpperInvariant();
                var r = by.TryGetValue(key, out var x) ? x : (loc, l, 0m, null, null, new SortedDictionary<string, decimal>(StringComparer.Ordinal), false);
                r.Qty += l.Quantity;
                r.Bins[bin.BinId] = r.Bins.GetValueOrDefault(bin.BinId) + l.Quantity;
                r.OnHand ??= l.OnHand;
                r.Cost ??= l.UnitCost;
                r.AtReview |= l.OnHand is not null && bin.Shown?.OnHandAtCount != true;
                by[key] = r;
            }
        return by.Select(kv => new LocationItemRow(kv.Key, kv.Value.Loc, kv.Value.Row.ItemId, names.GetValueOrDefault(kv.Value.Row.ItemId) ?? "",
                kv.Value.Row.ConfigId, kv.Value.Row.InventSizeId, kv.Value.Row.InventColorId, kv.Value.Row.InventStyleId, kv.Value.Row.InventBatchId,
                kv.Value.Row.InventSerialId, kv.Value.Qty, kv.Value.OnHand, kv.Value.Cost, kv.Value.Bins, kv.Value.AtReview))
            .OrderBy(r => r.ItemId, Natural).ThenBy(r => r.Dims, StringComparer.Ordinal).ToList();
    }

    public static bool Passes(LocationItemRow r, string filter) => filter switch
    {
        "over" => r.Vq > 0,
        "short" => r.Vq < 0,
        "multi" => r.NBins > 1,
        _ => true,
    };

    public static bool Matches(LocationItemRow r, string? q) =>
        string.IsNullOrWhiteSpace(q) || $"{r.ItemId} {r.Name} {r.Dims}".Contains(q.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Page <paramref name="page"/> of the rows that pass the filter and search, at location <paramref name="loc"/> when
    /// given ("" is "no location"), sorted by <paramref name="sort"/> (blanks last). Summaries and counts cover every row.
    /// </summary>
    public static LocationItemsPage Page(IReadOnlyList<LocationItemRow> rows, IReadOnlyList<CountBin> bins, string? filter, string? q, string? loc,
        string? sort, int dir, int page, int size, int defaultSize)
    {
        var f = Filters.Contains(filter) ? filter! : "all";
        var memo = Memos.GetValue(rows, _ => new Memo());
        // Sorted once per order and kept with the rows; filtering a sorted list keeps its order (performance test
        // 6 Dec 2026: sorting and summing 500,000 rows for every page took 4-5 s).
        List<LocationItemRow> ordered;
        var d = dir < 0 ? -1 : 1;
        // No sort is the location order: one sorted copy for both (the grouped view sends none, One list sends "loc").
        if (string.IsNullOrEmpty(sort)) sort = "loc";
        lock (memo)
            if (!memo.Sorted.TryGetValue((sort ?? "", d), out ordered!))
                memo.Sorted[(sort ?? "", d)] = ordered = Sort(rows, sort, d).ToList();
        var sorted = ordered.Where(r => Passes(r, f) && Matches(r, q) && (loc is null || string.Equals(r.Loc, loc, StringComparison.OrdinalIgnoreCase))).ToList();
        var pages = Math.Max(1, (sorted.Count + size - 1) / size);
        var at = Math.Clamp(page, 1, pages);
        lock (memo)
        {
            // Once per rows: the portal builds new rows whenever a bin changes, so the bins are the same for them.
            if (memo.Summaries is null)
            {
                memo.Summaries = Summaries(rows, bins);
                memo.Counts = Filters.ToDictionary(x => x, x => rows.Count(r => Passes(r, x)));
                memo.Totals = new LocationItemsTotals(rows.Select(r => r.ItemId.ToUpperInvariant()).Distinct().Count(), rows.Sum(r => r.Qty),
                    rows.Sum(r => r.OnHand ?? 0), rows.Sum(r => r.Vv ?? 0));
                var noLoc = bins.Where(b => b.Shown is { Empty: false } && BinLocation(b).Length == 0).Select(b => b.BinId).ToList();
                memo.NoLoc = noLoc.Count > 0 && rows.Any(r => r.Loc.Length == 0) ? noLoc : [];
            }
        }
        return new LocationItemsPage(sorted.Skip((at - 1) * size).Take(size).ToList(), sorted.Count, at, size, pages, defaultSize,
            memo.Summaries!, memo.Counts!, memo.Totals!, memo.NoLoc!);
    }

    private sealed class Memo
    {
        public readonly Dictionary<(string, int), List<LocationItemRow>> Sorted = [];
        public List<LocationSummary>? Summaries;
        public Dictionary<string, int>? Counts;
        public LocationItemsTotals? Totals;
        public List<string>? NoLoc;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<LocationItemRow>, Memo> Memos = new();

    /// <summary>Every location with counted items or bins, in natural order; "" (no location) last.</summary>
    public static List<LocationSummary> Summaries(IReadOnlyList<LocationItemRow> rows, IReadOnlyList<CountBin> bins)
    {
        // Grouped once (was every row for every location).
        var rowsAt = rows.GroupBy(r => r.Loc.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.ToList());
        var binsAt = bins.GroupBy(b => BinLocation(b).ToUpperInvariant()).ToDictionary(g => g.Key, g => g.ToList());
        var locs = rows.Select(r => r.Loc).Concat(bins.Select(BinLocation)).GroupBy(l => l.ToUpperInvariant()).Select(g => g.First())
            .OrderBy(l => l.Length == 0).ThenBy(l => l, Natural).ToList();
        return locs.Select(l =>
        {
            var at = rowsAt.GetValueOrDefault(l.ToUpperInvariant()) ?? [];
            var bs = (binsAt.GetValueOrDefault(l.ToUpperInvariant()) ?? []).Select(b => new LocationBin(b.BinId, b.Versions.Count - 1)).ToList();
            return new LocationSummary(l, at.Count, bs, at.Count > 0 ? at.Sum(r => r.OnHand ?? 0) : null, at.Count > 0 ? at.Sum(r => r.Qty) : null,
                at.Count > 0 ? at.Sum(r => r.Vq ?? 0) : null, at.Count > 0 ? at.Sum(r => r.Vv ?? 0) : null);
        }).Where(s => s.Loc.Length > 0 || s.Items > 0).ToList();
    }

    private static IEnumerable<LocationItemRow> Sort(IEnumerable<LocationItemRow> rows, string? sort, int dir) => sort switch
    {
        "item" => By(rows, r => r.ItemId, dir),
        "onhand" => By(rows, r => r.OnHand, dir),
        "qty" => By(rows, r => (decimal?)r.Qty, dir),
        "vq" => By(rows, r => r.Vq, dir),
        "vv" => By(rows, r => r.Vv, dir),
        _ => By(rows, r => r.Loc.Length == 0 ? null : r.Loc, dir),
    };

    // Blanks always last, whatever the direction; ties keep the item order. The distinct values are put in natural order
    // once and the rows sorted by their place in it (user, 6 Dec 2026: "make items by location page 2 faster too" -
    // comparing 500,000 names character by character took seconds; a few thousand locations take milliseconds).
    private static IEnumerable<LocationItemRow> By(IEnumerable<LocationItemRow> rows, Func<LocationItemRow, string?> key, int dir)
    {
        var list = rows as IReadOnlyList<LocationItemRow> ?? rows.ToList();
        var values = list.Select(key).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        values.Sort(Natural);
        var place = new Dictionary<string, int>(values.Count, StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
            place[values[i]] = i > 0 && Natural.Compare(values[i - 1], values[i]) == 0 ? place[values[i - 1]] : i; // equal by natural order: one place
        int At(LocationItemRow r) => key(r) is { } k ? place[k] : -1;
        return dir > 0 ? list.OrderBy(r => key(r) is null).ThenBy(At) : list.OrderBy(r => key(r) is null).ThenByDescending(At);
    }

    private static IEnumerable<LocationItemRow> By(IEnumerable<LocationItemRow> rows, Func<LocationItemRow, decimal?> key, int dir) =>
        dir > 0 ? rows.OrderBy(r => key(r) is null).ThenBy(key) : rows.OrderBy(r => key(r) is null).ThenByDescending(key);

    /// <summary>A-2 before A-10, case ignored.</summary>
    public static readonly IComparer<string?> Natural = Comparer<string?>.Create((a, b) =>
    {
        if (a is null || b is null) return a is null ? (b is null ? 0 : 1) : -1;
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var x = a[si..i].TrimStart('0'); var y = b[sj..j].TrimStart('0');
                var c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    });
}
