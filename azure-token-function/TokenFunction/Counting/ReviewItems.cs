namespace HsMobileOps.TokenFunction.Counting;

/// <summary>One item of a count's review: every location, batch and serial number of it together.</summary>
public sealed record ReviewItem(string Key, string ItemId, string Name, string Variant, decimal Qty, decimal? OnHand, decimal? Cost, decimal? Vq, decimal? Vv, int Places, int Bins,
    bool AtReview = false);

public sealed record ReviewItemsPage(List<ReviewItem> Rows, int Total, int Page, int Size, int Pages, Dictionary<string, int> FilterCounts, LocationItemsTotals Totals);

/// <summary>Where an item was counted: a location (and batch or serial number) with what each bin there had.</summary>
public sealed record ReviewPlace(string Loc, string Batch, string Serial, decimal Qty, decimal? OnHand, decimal? Vq, decimal? Vv, SortedDictionary<string, decimal> Bins);

/// <summary>
/// The review screen's items (user, 15 Dec 2026): made from Items by location's rows, so both show the same numbers.
/// Grouped once per set of rows; the rows are new whenever a bin of the count changes.
/// </summary>
public static class ReviewItems
{
    public static readonly string[] Filters = ["all", "over", "short"];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<LocationItemRow>, List<ReviewItem>> Memo = new();

    /// <summary>The item a review row is of (its key on the review); used for causes too.</summary>
    public static string ItemKey(LocationItemRow r) => KeyOf(r);

    /// <summary>Lines a cause can be looked for on: rows with D365FO's on-hand.</summary>
    public static List<CauseLine> CauseLines(IEnumerable<LocationItemRow> rows) => rows.Where(r => r.OnHand is not null)
        .Select(r => new CauseLine(r.Key, r.ItemId, KeyOf(r) + "|" + r.InventBatchId.ToUpperInvariant() + "|" + r.InventSerialId.ToUpperInvariant(), r.Loc, r.Qty, r.OnHand!.Value)).ToList();

    private static string KeyOf(LocationItemRow r) =>
        string.Join("|", r.ItemId, r.ConfigId, r.InventSizeId, r.InventColorId, r.InventStyleId).ToUpperInvariant();

    private static decimal? Sum(IEnumerable<decimal?> xs)
    {
        decimal? t = null;
        foreach (var x in xs) if (x is { } v) t = (t ?? 0) + v;
        return t;
    }

    public static List<ReviewItem> Build(IReadOnlyList<LocationItemRow> rows) => Memo.GetValue(rows, all => all.GroupBy(KeyOf).Select(g =>
    {
        var one = g.First();
        return new ReviewItem(g.Key, one.ItemId, one.Name, string.Join(" · ", new[] { one.ConfigId, one.InventSizeId, one.InventColorId, one.InventStyleId }.Where(d => d.Length > 0)),
            g.Sum(r => r.Qty), Sum(g.Select(r => r.OnHand)), g.Select(r => r.Cost).FirstOrDefault(x => x is not null), Sum(g.Select(r => r.Vq)), Sum(g.Select(r => r.Vv)),
            g.Select(r => r.Loc.ToUpperInvariant()).Distinct().Count(), g.SelectMany(r => r.Bins.Keys).Distinct().Count(), g.Any(r => r.AtReview));
    }).ToList());

    private static bool Passes(ReviewItem r, string filter) => filter switch { "over" => r.Vq > 0, "short" => r.Vq < 0, _ => true };

    public static ReviewItemsPage Page(IReadOnlyList<LocationItemRow> rows, string? filter, string? q, string? sort, int dir, int page, int size)
    {
        var all = Build(rows);
        var f = Filters.Contains(filter) ? filter! : "all";
        var found = Sort(all.Where(r => Passes(r, f) && (string.IsNullOrWhiteSpace(q) || $"{r.ItemId} {r.Name} {r.Variant}".Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))), sort, dir).ToList();
        size = Math.Min(size, Math.Max(1, found.Count));
        var pages = Math.Max(1, (found.Count + size - 1) / size);
        var at = Math.Clamp(page, 1, pages);
        return new ReviewItemsPage(found.Skip((at - 1) * size).Take(size).ToList(), found.Count, at, size, pages, Filters.ToDictionary(x => x, x => all.Count(r => Passes(r, x))),
            new LocationItemsTotals(all.Count, all.Sum(r => r.Qty), all.Sum(r => r.OnHand ?? 0), all.Sum(r => r.Vv ?? 0)));
    }

    /// <summary>One item's locations, in natural order, "no location" last.</summary>
    public static List<ReviewPlace> Places(IReadOnlyList<LocationItemRow> rows, string key) => rows.Where(r => KeyOf(r).Equals(key, StringComparison.OrdinalIgnoreCase))
        .OrderBy(r => r.Loc.Length == 0).ThenBy(r => r.Loc, LocationItems.Natural).ThenBy(r => r.InventBatchId, LocationItems.Natural).ThenBy(r => r.InventSerialId, LocationItems.Natural)
        .Select(r => new ReviewPlace(r.Loc, r.InventBatchId, r.InventSerialId, r.Qty, r.OnHand, r.Vq, r.Vv, r.Bins)).ToList();

    private static IEnumerable<ReviewItem> Sort(IEnumerable<ReviewItem> rows, string? sort, int dir)
    {
        IEnumerable<ReviewItem> By(Func<ReviewItem, decimal?> of)
        {
            var blanksLast = rows.OrderBy(r => of(r) is null);
            return (dir < 0 ? blanksLast.ThenByDescending(of) : blanksLast.ThenBy(of)).ThenBy(r => r.ItemId, LocationItems.Natural);
        }
        return sort switch
        {
            "onhand" => By(r => r.OnHand),
            "qty" => By(r => r.Qty),
            "vq" => By(r => r.Vq),
            "cost" => By(r => r.Cost),
            "vv" => By(r => r.Vv),
            _ => (dir < 0 ? rows.OrderByDescending(r => r.ItemId, LocationItems.Natural) : rows.OrderBy(r => r.ItemId, LocationItems.Natural)).ThenBy(r => r.Variant, StringComparer.Ordinal),
        };
    }
}
