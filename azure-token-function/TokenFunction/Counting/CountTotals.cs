using System.Globalization;
using System.Text.Json;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>Which counts a result row belongs to on the Overview (counting plan phase 3).</summary>
public static class TotalGroups
{
    /// <summary>The fair sample: wall-to-wall counts (and, from phase 5, the random items of suggestions).</summary>
    public const string Fair = "Fair";
    /// <summary>Counts of items or places a person picked, and saved counts of picked items.</summary>
    public const string Chosen = "Chosen";
    public const string Hazard = "Hazard";
    /// <summary>Counts posted before results were kept: on-hand read at review, left out of the trend.</summary>
    public const string Old = "Old";

    public static string Of(ItemResult r) => r.Method == ResultMethods.OldMethod ? Old
        : r.CountType.Equals("WallToWall", StringComparison.OrdinalIgnoreCase) || r.Reason == SuggestReasons.Random ? Fair
        : r.CountType.Equals("Hazard", StringComparison.OrdinalIgnoreCase) ? Hazard : Chosen;
}

/// <summary>
/// The results of one day, store, group, category and cause added up (counting plan phase 3): the Overview reads these,
/// never the result rows, so a long history does not slow it. Lines without D365FO's on-hand are left out.
/// </summary>
public sealed class DayTotal
{
    public string Day { get; set; } = "";
    public string Store { get; set; } = "";
    public string Group { get; set; } = "";
    public string Category { get; set; } = "";
    public string Cause { get; set; } = "";
    /// <summary>Item and location lines counted, with on-hand known.</summary>
    public int Lines { get; set; }
    /// <summary>Lines with no difference the first time they were counted (a recount never makes it look better).</summary>
    public int FirstSame { get; set; }
    /// <summary>Lines whose posted quantity differs from D365FO.</summary>
    public int Different { get; set; }
    public int Over { get; set; }
    public int Short { get; set; }
    /// <summary>Counted quantity x unit cost.</summary>
    public decimal CountedValue { get; set; }
    public decimal OverValue { get; set; }
    /// <summary>A positive number: the value of what was missing.</summary>
    public decimal ShortValue { get; set; }
}

/// <summary>An item that came out different in more than one count lately (the Overview's list).</summary>
public sealed record RepeatedItem(string Store, string ItemId, string Category, int Counts, int Different, decimal Value);

/// <summary>
/// Daily totals of the results history (table HsmoCountTotals: partition = company, row = day|store|group|category|cause).
/// A day is added up again when a count of it is posted, and every night for the last two days; the first night adds up
/// the whole history. The nightly run also finds the items with repeated differences.
/// </summary>
public sealed class CountTotals(IRows<DayTotal> rows, CountResults results, ICountStore store, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public const string Table = "HsmoCountTotals";
    /// <summary>Under this many lines in a week a percentage is not given: "not enough counted".</summary>
    public const int Enough = 50;
    private const string BuiltSetting = "totals-built", RepeatSetting = "totals-repeated";
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();
    public CountResults Results => results;

    public static string Rk(DayTotal t) => string.Join("|", t.Day.Replace("-", ""), t.Store, t.Group, t.Category, t.Cause).ToUpperInvariant();

    /// <summary>Adds up result rows into totals (any days, any stores).</summary>
    public static List<DayTotal> Add(IEnumerable<ItemResult> list) => list.Where(r => r.OnHand is not null)
        .GroupBy(r => (r.Day, Store: r.Store.ToUpperInvariant(), Group: TotalGroups.Of(r), r.Category, Cause: r.Difference == 0 ? "" : r.Cause))
        .Select(g =>
        {
            var t = new DayTotal { Day = g.Key.Day, Store = g.Key.Store, Group = g.Key.Group, Category = g.Key.Category, Cause = g.Key.Cause };
            foreach (var r in g)
            {
                var cost = r.UnitCost ?? 0;
                var diff = r.Difference!.Value;
                t.Lines++;
                if (r.FirstQuantity == r.OnHand) t.FirstSame++;
                if (diff != 0) t.Different++;
                if (diff > 0) { t.Over++; t.OverValue += diff * cost; }
                if (diff < 0) { t.Short++; t.ShortValue -= diff * cost; }
                t.CountedValue += r.Quantity * cost;
            }
            return t;
        }).ToList();

    /// <summary>Adds up one day again (yyyy-MM-dd), replacing its totals. Answers how many total rows it has.</summary>
    public async Task<int> RebuildDayAsync(string company, string day, CancellationToken ct)
    {
        var fresh = Add((await results.ListAsync(company, day, null, ct, to: day)).Where(r => r.Day == day));
        await ReplaceAsync(company, [day], fresh, ct);
        return fresh.Count;
    }

    private async Task ReplaceAsync(string company, IReadOnlyCollection<string> days, List<DayTotal> fresh, CancellationToken ct)
    {
        var pk = CountResults.Pk(company);
        var keep = fresh.Select(Rk).ToHashSet();
        foreach (var day in days)
        {
            var key = day.Replace("-", "");
            var old = (await PageFromAsync(pk, key, key, ct)).Where(r => !keep.Contains(r.Rk)).ToList();
            await Parallel.ForEachAsync(old, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (r, c) => await rows.DeleteAsync(pk, r.Rk, c));
        }
        await Parallel.ForEachAsync(fresh, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (t, c) => await rows.SaveAsync(pk, Rk(t), t, c));
    }

    /// <summary>Total rows from day <paramref name="from"/> to <paramref name="to"/> (yyyyMMdd), in key order.</summary>
    private async Task<List<Row<DayTotal>>> PageFromAsync(string pk, string from, string to, CancellationToken ct)
    {
        var list = new List<Row<DayTotal>>();
        string? cursor = DateTime.ParseExact(from, "yyyyMMdd", CultureInfo.InvariantCulture).AddDays(-1).ToString("yyyyMMdd") + "|~";
        while (true)
        {
            var page = await rows.PageAsync(pk, cursor, 1000, ct);
            foreach (var r in page)
            {
                if (string.CompareOrdinal(r.Rk[..Math.Min(8, r.Rk.Length)], to) > 0) return list;
                list.Add(r);
            }
            if (page.Count < 1000) return list;
            cursor = page[^1].Rk;
        }
    }

    /// <summary>Totals of a company from day <paramref name="from"/> (yyyy-MM-dd) to today.</summary>
    public async Task<List<DayTotal>> ListAsync(string company, string from, CancellationToken ct) =>
        (await PageFromAsync(CountResults.Pk(company), from.Replace("-", ""), "99999999", ct)).Select(r => r.Value).ToList();

    /// <summary>
    /// The nightly run: the whole history the first time, else the last two days; the items with repeated differences in the
    /// last 12 weeks; totals older than <paramref name="days"/>. Answers what it did, for the clean-up's result.
    /// </summary>
    public async Task<string> NightlyAsync(string company, int days, CancellationToken ct)
    {
        var today = Now.UtcDateTime.Date;
        var from = today.AddDays(-84);
        var built = await store.GetSettingAsync(company, BuiltSetting, ct) is not null;
        var start = built ? today.AddDays(-1) : today.AddDays(-Math.Max(days, 84));
        var list = await results.ListAsync(company, (start < from ? start : from).ToString("yyyy-MM-dd"), null, ct);
        var redo = list.Where(r => string.CompareOrdinal(r.Day, start.ToString("yyyy-MM-dd")) >= 0).ToList();
        var dayList = redo.Select(r => r.Day).Distinct().ToList();
        if (built) dayList = dayList.Union([today.AddDays(-1).ToString("yyyy-MM-dd"), today.ToString("yyyy-MM-dd")]).ToList();
        await ReplaceAsync(company, dayList, Add(redo), ct);
        if (!built) await store.SaveSettingAsync(company, BuiltSetting, JsonSerializer.Serialize(new { at = Now }), ct);

        var repeated = Repeated(list.Where(r => string.CompareOrdinal(r.Day, from.ToString("yyyy-MM-dd")) >= 0));
        await store.SaveSettingAsync(company, RepeatSetting, JsonSerializer.Serialize(repeated), ct);

        var removed = 0;
        if (days > 0)
        {
            var pk = CountResults.Pk(company);
            var before = today.AddDays(-days).ToString("yyyyMMdd");
            var old = (await rows.PageAsync(pk, null, 1000, ct)).Where(r => string.CompareOrdinal(r.Rk, before) < 0).ToList();
            await Parallel.ForEachAsync(old, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (r, c) => await rows.DeleteAsync(pk, r.Rk, c));
            removed = old.Count;
        }
        logger.LogInformation("Count totals for {Company}: {Days} day(s) added up, {Repeated} repeated item(s), {Removed} old total(s) removed", company, dayList.Count, repeated.Count, removed);
        return $"{dayList.Count} days added up";
    }

    /// <summary>Per store, up to 10 items different in 2 or more counts, the most often first.</summary>
    public static List<RepeatedItem> Repeated(IEnumerable<ItemResult> list) => list
        .Where(r => r.OnHand is not null)
        .GroupBy(r => (Store: r.Store.ToUpperInvariant(), Item: r.ItemId.ToUpperInvariant()))
        .Select(g =>
        {
            var byCount = g.GroupBy(r => r.CountId).Select(c => (Diff: c.Any(r => r.Difference != 0), Value: c.Sum(r => Math.Abs(r.Difference!.Value) * (r.UnitCost ?? 0)))).ToList();
            return new RepeatedItem(g.Key.Store, g.First().ItemId, g.First().Category, byCount.Count, byCount.Count(c => c.Diff), byCount.Sum(c => c.Value));
        })
        .Where(x => x.Different >= 2)
        .GroupBy(x => x.Store).OrderBy(g => g.Key, StringComparer.Ordinal)
        .SelectMany(g => g.OrderByDescending(x => x.Different).ThenByDescending(x => x.Value).Take(10)).ToList();

    public async Task<List<RepeatedItem>> RepeatedAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, RepeatSetting, ct) is { } json ? JsonSerializer.Deserialize<List<RepeatedItem>>(json) ?? [] : [];

    // ---------- the Overview's figures ----------

    /// <summary>Monday of the week a day (yyyy-MM-dd) is in.</summary>
    public static string WeekOf(string day)
    {
        var d = DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return d.AddDays(-(((int)d.DayOfWeek + 6) % 7)).ToString("yyyy-MM-dd");
    }

    /// <summary>
    /// The Overview's figures for <paramref name="weeks"/> weeks up to this one, for the stores a user may see (<paramref name="stores"/>,
    /// null: all) and optionally one of them. Values in the company's own currency.
    /// </summary>
    public async Task<object> OverviewAsync(string company, IReadOnlyCollection<string>? stores, string? one, int weeks, CancellationToken ct)
    {
        weeks = weeks is 4 or 8 or 12 ? weeks : 4;
        var thisWeek = WeekOf(Now.UtcDateTime.ToString("yyyy-MM-dd"));
        var weekList = Enumerable.Range(0, weeks).Select(i => DateTime.ParseExact(thisWeek, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-7 * (weeks - 1 - i)).ToString("yyyy-MM-dd")).ToList();
        var last4 = DateTimeRange(thisWeek);
        var loaded = (await ListAsync(company, new[] { weekList[0], last4.Min()! }.Min()!, ct)).Where(t => stores is null || stores.Contains(t.Store, StringComparer.OrdinalIgnoreCase)).ToList();
        var loadedShown = one is { Length: > 0 } ? loaded.Where(t => t.Store.Equals(one, StringComparison.OrdinalIgnoreCase)).ToList() : loaded;
        var inRange = weekList.ToHashSet();
        var mine = loaded.Where(t => inRange.Contains(WeekOf(t.Day))).ToList();
        var shown = loadedShown.Where(t => inRange.Contains(WeekOf(t.Day))).ToList();
        static decimal? Pct(int part, int whole) => whole < Enough ? null : Math.Round(100m * part / whole, 1);
        static decimal? PctOf(decimal part, decimal whole) => whole <= 0 ? null : Math.Round(100m * part / whole, 1);
        List<DayTotal> Fair(IEnumerable<DayTotal> l) => l.Where(t => t.Group == TotalGroups.Fair).ToList();
        List<DayTotal> All(IEnumerable<DayTotal> l) => l.Where(t => t.Group != TotalGroups.Old).ToList();
        object Week(string w, List<DayTotal> l, List<DayTotal> others)
        {
            var a = Fair(l.Where(t => WeekOf(t.Day) == w));
            var b = Fair(others.Where(t => WeekOf(t.Day) == w));
            return new { week = w, lines = a.Sum(t => t.Lines), accuracy = Pct(a.Sum(t => t.FirstSame), a.Sum(t => t.Lines)), allLines = b.Sum(t => t.Lines), allAccuracy = Pct(b.Sum(t => t.FirstSame), b.Sum(t => t.Lines)) };
        }
        // This week against the four before it.
        var nowFair = Fair(loadedShown.Where(t => WeekOf(t.Day) == thisWeek));
        var beforeFair = Fair(loadedShown.Where(t => last4.Contains(WeekOf(t.Day))));
        var allShown = All(shown);
        var nowAll = All(loadedShown.Where(t => WeekOf(t.Day) == thisWeek));
        var beforeAll = All(loadedShown.Where(t => last4.Contains(WeekOf(t.Day))));
        decimal Abs(IEnumerable<DayTotal> l) => l.Sum(t => t.OverValue + t.ShortValue);
        var repeated = (await RepeatedAsync(company, ct)).Where(r => (stores is null || stores.Contains(r.Store, StringComparer.OrdinalIgnoreCase))
            && (one is not { Length: > 0 } || r.Store.Equals(one, StringComparison.OrdinalIgnoreCase))).Take(20).ToList();
        return new
        {
            weeks = weekList, thisWeek, enough = Enough,
            tiles = new
            {
                accuracy = Pct(nowFair.Sum(t => t.FirstSame), nowFair.Sum(t => t.Lines)), accuracyLines = nowFair.Sum(t => t.Lines),
                accuracyBefore = Pct(beforeFair.Sum(t => t.FirstSame), beforeFair.Sum(t => t.Lines)),
                differenceValue = Abs(nowAll), differencePct = PctOf(Abs(nowAll), nowAll.Sum(t => t.CountedValue)),
                differenceBefore = beforeAll.Count == 0 ? (decimal?)null : Math.Round(Abs(beforeAll) / 4, 2),
            },
            accuracy = weekList.Select(w => Week(w, shown, mine)).ToList(),
            byCause = allShown.Where(t => t.Different > 0).GroupBy(t => t.Cause.Length == 0 ? Causes.NoCause : t.Cause)
                .Select(g => new { cause = g.Key, value = Abs(g), lines = g.Sum(t => t.Different) }).OrderByDescending(x => x.value).ToList(),
            overShort = weekList.Select(w =>
            {
                var l = allShown.Where(t => WeekOf(t.Day) == w).ToList();
                return new { week = w, over = l.Sum(t => t.OverValue), @short = l.Sum(t => t.ShortValue), overLines = l.Sum(t => t.Over), shortLines = l.Sum(t => t.Short) };
            }).ToList(),
            perStore = Fair(mine).GroupBy(t => t.Store).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new { store = g.Key, lines = g.Sum(t => t.Lines), per100 = g.Sum(t => t.Lines) < Enough ? (decimal?)null : Math.Round(100 * Abs(g) / g.Sum(t => t.Lines), 2) }).ToList(),
            // Each store's accuracy by week (in the order of weeks), for the range of stores and the heat map.
            storeWeeks = Fair(mine).GroupBy(t => t.Store).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
            {
                var byWeek = g.ToLookup(t => WeekOf(t.Day));
                return new
                {
                    store = g.Key,
                    weeks = weekList.Select(w => new { lines = byWeek[w].Sum(t => t.Lines), accuracy = Pct(byWeek[w].Sum(t => t.FirstSame), byWeek[w].Sum(t => t.Lines)) }).ToList(),
                };
            }).ToList(),
            byCategory = Fair(shown).GroupBy(t => (t.Store, Category: t.Category.Length == 0 ? "No category" : t.Category)).OrderBy(g => g.Key.Store, StringComparer.Ordinal).ThenBy(g => g.Key.Category)
                .Select(g => new { store = g.Key.Store, category = g.Key.Category, lines = g.Sum(t => t.Lines), share = Pct(g.Sum(t => t.Different), g.Sum(t => t.Lines)), value = Abs(g) }).ToList(),
            // Chosen and hazard counts, shown apart from the fair sample.
            apart = new[] { TotalGroups.Chosen, TotalGroups.Hazard }.Select(gr =>
            {
                var l = shown.Where(t => t.Group == gr).ToList();
                return new { group = gr, lines = l.Sum(t => t.Lines), accuracy = Pct(l.Sum(t => t.FirstSame), l.Sum(t => t.Lines)), value = Abs(l) };
            }).ToList(),
            repeated,
        };
    }

    private static HashSet<string> DateTimeRange(string thisWeek) =>
        Enumerable.Range(1, 4).Select(i => DateTime.ParseExact(thisWeek, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-7 * i).ToString("yyyy-MM-dd")).ToHashSet();
}
