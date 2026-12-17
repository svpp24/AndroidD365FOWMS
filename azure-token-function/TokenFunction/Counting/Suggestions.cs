using System.Text.Json;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>Why an item is suggested (counting plan phase 5). Supervisors see it; the worker never does.</summary>
public static class SuggestReasons
{
    public const string BelowZero = "Below zero in D365FO", KeepsDifferent = "Keeps coming out different",
        HighValue = "High value, not counted lately", NotCounted = "Not counted for a long time", Random = "Random check";
}

/// <summary>One suggested item of a store's list (table HsmoSuggestions: partition = company, row = store|item).</summary>
public sealed class SuggestedItem
{
    public string Company { get; set; } = "";
    public string Store { get; set; } = "";
    /// <summary>The day the list was made (yyyy-MM-dd, UTC).</summary>
    public string Day { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>Where to look: the locations D365FO has it at.</summary>
    public List<string> Locations { get; set; } = [];
    public decimal OnHand { get; set; }
    public decimal Value { get; set; }
    public DateOnly? LastCounted { get; set; }
    public bool Removed { get; set; }
    /// <summary>The count it was started in, once started.</summary>
    public string CountId { get; set; } = "";
}

/// <summary>Suggested counts settings: items per day, and the stores it is on for (off for every store until switched on).</summary>
public sealed class SuggestionSetup
{
    public const int DefaultItems = 20, MaxItems = 200;
    public int ItemsPerDay { get; set; } = DefaultItems;
    public List<string> Stores { get; set; } = [];
}

/// <summary>A store's last nightly run: when, and why there is no new list.</summary>
public sealed record SuggestionRun(string Store, DateTimeOffset At, bool Ok, string Message);

/// <summary>
/// Suggested counts (counting plan phase 5, 18 Dec 2026): each night, per store switched on, a short list worked out from
/// the results history and one read of the store's stock. A supervisor starts a count from it; it is never released by itself.
/// </summary>
public sealed class Suggestions(IRows<SuggestedItem> rows, ICountStore store, CountService counts, CountResults results, ID365Counting d365,
    Func<string> defaultResource, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public const string Table = "HsmoSuggestions";
    private const string SetupSetting = "suggestions", RunSetting = "suggestions-runs";
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    public static string Rk(string store, string item) => $"{store}|{item}".ToUpperInvariant();

    public async Task<SuggestionSetup> SetupAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, SetupSetting, ct) is { } json ? JsonSerializer.Deserialize<SuggestionSetup>(json) ?? new() : new();

    public async Task<string?> SaveSetupAsync(string company, SuggestionSetup setup, CancellationToken ct)
    {
        if (setup.ItemsPerDay is < 1 or > SuggestionSetup.MaxItems) return $"Items per day: 1 to {SuggestionSetup.MaxItems}.";
        setup.Stores = setup.Stores.Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
        await store.SaveSettingAsync(company, SetupSetting, JsonSerializer.Serialize(setup), ct);
        return null;
    }

    public async Task<List<SuggestionRun>> RunsAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, RunSetting, ct) is { } json ? JsonSerializer.Deserialize<List<SuggestionRun>>(json) ?? [] : [];

    /// <summary>
    /// The list rules. Below zero always first; then keeps coming out different (2 of the last 3 counts), high value not
    /// counted for 30 days (the store's top 20% by stock value), not counted for 90 days; about 1 in 5 picked by chance.
    /// Left out: counted in the last 7 days, or in an open count.
    /// </summary>
    public static List<SuggestedItem> Pick(string company, string storeId, DateOnly today, IReadOnlyList<StockRow> stock, IReadOnlyList<ItemResult> history,
        ISet<string> inOpenCounts, int n, Random random)
    {
        var items = stock.GroupBy(s => s.ItemId.Trim().ToUpperInvariant()).Select(g => (
            ItemId: g.First().ItemId.Trim(), OnHand: g.Sum(s => s.OnHand), Value: g.Sum(s => s.Value),
            Locations: g.Where(s => s.OnHand != 0).Select(s => s.Location.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList())).ToList();
        var past = history.Where(h => h.Store.Equals(storeId, StringComparison.OrdinalIgnoreCase)).GroupBy(h => h.ItemId.Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g =>
            {
                var byCount = g.GroupBy(r => r.CountId).Select(c => (Day: DateOnly.ParseExact(c.First().Day, "yyyy-MM-dd"), Different: c.Any(r => r.Difference is { } d && d != 0)))
                    .OrderByDescending(c => c.Day).ToList();
                return (Last: byCount[0].Day, DifferentOf3: byCount.Take(3).Count(c => c.Different));
            });
        var valued = items.Where(i => i.Value > 0).OrderByDescending(i => i.Value).ToList();
        var top = valued.Take((int)Math.Ceiling(valued.Count * 0.2)).Select(i => i.ItemId.ToUpperInvariant()).ToHashSet();
        string? ReasonOf((string ItemId, decimal OnHand, decimal Value, List<string> Locations) i)
        {
            var key = i.ItemId.ToUpperInvariant();
            var had = past.TryGetValue(key, out var p) ? p : ((DateOnly Last, int DifferentOf3)?)null;
            if (i.OnHand < 0) return SuggestReasons.BelowZero;
            if (had is { DifferentOf3: >= 2 }) return SuggestReasons.KeepsDifferent;
            if (top.Contains(key) && (had is null || had.Value.Last < today.AddDays(-30))) return SuggestReasons.HighValue;
            if (had is null || had.Value.Last < today.AddDays(-90)) return SuggestReasons.NotCounted;
            return null;
        }
        var open = items.Where(i => !inOpenCounts.Contains(i.ItemId.ToUpperInvariant())
            && !(past.TryGetValue(i.ItemId.ToUpperInvariant(), out var p) && p.Last >= today.AddDays(-7))).ToList();
        string[] order = [SuggestReasons.BelowZero, SuggestReasons.KeepsDifferent, SuggestReasons.HighValue, SuggestReasons.NotCounted];
        var randomShare = n >= 5 ? (int)Math.Round(n / 5.0) : 0;
        var ruled = open.Select(i => (Item: i, Reason: ReasonOf(i))).Where(x => x.Reason is not null)
            .OrderBy(x => Array.IndexOf(order, x.Reason)).ThenByDescending(x => Math.Abs(x.Item.Value)).ThenBy(x => x.Item.ItemId, StringComparer.Ordinal).ToList();
        // Below zero is always in, even past the rules' share.
        var below = ruled.Count(x => x.Reason == SuggestReasons.BelowZero);
        var picked = ruled.Take(Math.Min(n, Math.Max(below, n - randomShare))).ToList();
        var rest = open.Where(i => !picked.Any(p => p.Item.ItemId == i.ItemId)).ToList();
        while (picked.Count < n && rest.Count > 0 && picked.Count(p => p.Reason == SuggestReasons.Random) < randomShare)
        {
            var i = rest[random.Next(rest.Count)];
            rest.Remove(i);
            picked.Add((i, SuggestReasons.Random));
        }
        return picked.Select(x => new SuggestedItem
        {
            Company = company, Store = storeId.ToUpperInvariant(), Day = today.ToString("yyyy-MM-dd"), ItemId = x.Item.ItemId, Reason = x.Reason!,
            Locations = x.Item.Locations, OnHand = x.Item.OnHand, Value = x.Item.Value,
            LastCounted = past.TryGetValue(x.Item.ItemId.ToUpperInvariant(), out var p) ? p.Last : null,
        }).ToList();
    }

    /// <summary>
    /// The nightly run: every store switched on, one at a time. D365FO not reached or older: yesterday's list stays and the
    /// run says why. Answers how many stores got a new list.
    /// </summary>
    public async Task<int> NightlyAsync(string company, CancellationToken ct)
    {
        var setup = await SetupAsync(company, ct);
        if (setup.Stores.Count == 0) return 0;
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        var history = await results.ListAsync(company, today.AddDays(-180).ToString("yyyy-MM-dd"), null, ct);
        var runs = (await RunsAsync(company, ct)).Where(r => setup.Stores.Contains(r.Store)).ToDictionary(r => r.Store);
        var made = 0;
        foreach (var storeId in setup.Stores)
        {
            try
            {
                var stock = await d365.StoreStockAsync(defaultResource(), company, storeId, ct);
                if (stock is null)
                {
                    runs[storeId] = new SuggestionRun(storeId, Now, false, "D365FO was not reached, or does not have the stock read yet. The last list stays.");
                    continue;
                }
                var openItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in await counts.ListAsync(company, storeId, ct))
                    if (v.Header.Posted is null && !v.Header.Cancelled)
                    {
                        foreach (var r in v.Header.Requested) openItems.Add(r.ItemId.Trim().ToUpperInvariant());
                        if (v.Header.Type == CountTypes.Cycle) foreach (var i in await store.GetItemsAsync(company, v.Header.CountId, ct)) openItems.Add(i.Trim().ToUpperInvariant());
                    }
                var list = Pick(company, storeId, today, stock, history, openItems, setup.ItemsPerDay, new Random(HashCode.Combine(storeId.ToUpperInvariant().GetHashCode(StringComparison.Ordinal), today.DayNumber)));
                await ReplaceAsync(company, storeId, list, ct);
                runs[storeId] = new SuggestionRun(storeId, Now, true, $"{list.Count} items from {stock.Select(s => s.ItemId).Distinct().Count()} in stock.");
                made++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Suggestions for {Company}/{Store} not made; the last list stays", company, storeId);
                runs[storeId] = new SuggestionRun(storeId, Now, false, "The list could not be made. The last list stays.");
            }
        }
        await store.SaveSettingAsync(company, RunSetting, JsonSerializer.Serialize(runs.Values.OrderBy(r => r.Store, StringComparer.Ordinal).ToList()), ct);
        return made;
    }

    private async Task ReplaceAsync(string company, string storeId, List<SuggestedItem> list, CancellationToken ct)
    {
        var pk = CountResults.Pk(company);
        var keep = list.Select(i => Rk(storeId, i.ItemId)).ToHashSet();
        var old = (await rows.PageAsync(pk, $"{storeId.ToUpperInvariant()}|", 5000, ct)).Where(r => r.Rk.StartsWith(storeId.ToUpperInvariant() + "|", StringComparison.Ordinal)).ToList();
        foreach (var r in old.Where(r => !keep.Contains(r.Rk))) await rows.DeleteAsync(pk, r.Rk, ct);
        foreach (var i in list) await rows.SaveAsync(pk, Rk(storeId, i.ItemId), i, ct);
    }

    /// <summary>The lists of the stores asked for (null: all), removed and started items too.</summary>
    public async Task<List<SuggestedItem>> ListAsync(string company, IReadOnlyCollection<string>? stores, CancellationToken ct) =>
        (await rows.ListAsync(CountResults.Pk(company), ct)).Select(r => r.Value)
            .Where(i => stores is null || stores.Contains(i.Store, StringComparer.OrdinalIgnoreCase)).OrderBy(i => i.Store, StringComparer.Ordinal).ToList();

    public async Task<bool> RemoveAsync(string company, string storeId, string itemId, bool removed, CancellationToken ct)
    {
        var pk = CountResults.Pk(company);
        if (await rows.GetAsync(pk, Rk(storeId, itemId), ct) is not { } row || row.Value.CountId.Length > 0) return false;
        row.Value.Removed = removed;
        await rows.SaveAsync(pk, row.Rk, row.Value, ct);
        return true;
    }

    /// <summary>
    /// A cycle count of the store's suggested items (not removed, not started), counted by location where D365FO has them.
    /// Never released: the supervisor releases it. Each item keeps its reason for the results history.
    /// </summary>
    public async Task<CountResult> StartAsync(string company, string storeId, Actor who, CancellationToken ct)
    {
        var pk = CountResults.Pk(company);
        var list = (await ListAsync(company, [storeId], ct)).Where(i => !i.Removed && i.CountId.Length == 0).ToList();
        if (list.Count == 0) return CountResult.No("NO_ITEMS", $"{storeId} has no suggested items to count.");
        var places = list.SelectMany(i => i.Locations).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var r = await counts.CreateAsync(defaultResource(), company, storeId.ToUpperInvariant(), CountTypes.Cycle, "",
            $"Suggested items {Now:d MMM}", null, CountRules.LocationUnits(places, "", storeId.ToUpperInvariant()), false, who, ct,
            cycleItems: list.Select(i => i.ItemId).ToList(), noBins: true,
            suggested: list.ToDictionary(i => i.ItemId.ToUpperInvariant(), i => i.Reason));
        if (!r.Success) return r;
        var id = (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
        foreach (var i in list) { i.CountId = id; await rows.SaveAsync(pk, Rk(storeId, i.ItemId), i, ct); }
        return r;
    }
}
