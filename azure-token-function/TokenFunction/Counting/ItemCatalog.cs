// The items a cycle count can be made of (portal, New count > Items): a store's items with their
// names and retail categories, from the middleware's own item copy (Sku/, ITEMS rows
// [itemId, searchName, ..., category] - the category is a path, "Health Care > Vitamins").
// A store that syncs by assortment offers only its assortment's items (user, 1 Dec 2026).
using HsMobileOps.TokenFunction.Sku;

namespace HsMobileOps.TokenFunction.Counting;

public sealed record CatalogItem(string ItemId, string Name, string Category);

public sealed record CategoryCount(string Category, int Items);

public interface IItemCatalog
{
    /// <summary>The store's items; null when the item copy was never read.</summary>
    Task<IReadOnlyList<CatalogItem>?> ItemsAsync(string resource, string company, string store, CancellationToken ct);
}

/// <summary>What the portal asks of a store's items. Item numbers and categories compare without case.</summary>
public static class ItemPicks
{
    public const int MaxItems = 20_000, MaxSearch = 50;

    /// <summary>Every category and every level above it, with how many of the items are in it (sub-categories included).</summary>
    public static IReadOnlyList<CategoryCount> Categories(IEnumerable<CatalogItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items)
        {
            if (string.IsNullOrWhiteSpace(i.Category)) continue;
            var parts = i.Category.Split(" > ", StringSplitOptions.TrimEntries);
            for (var n = 1; n <= parts.Length; n++)
            {
                var path = string.Join(" > ", parts.Take(n));
                counts[path] = counts.GetValueOrDefault(path) + 1;
            }
        }
        return counts.Select(kv => new CategoryCount(kv.Key, kv.Value)).OrderBy(c => c.Category, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Items whose number or name holds the text: exact item number first, then number starts, then the rest.</summary>
    public static IReadOnlyList<CatalogItem> Search(IEnumerable<CatalogItem> items, string text, int max = MaxSearch)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return [];
        return items.Where(i => i.ItemId.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.ItemId.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 : i.ItemId.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    /// <summary>
    /// The store's items as a list to tick (user, 9 Dec 2026: "list of items with multi selection and a search"): those
    /// whose number, name or category holds the text (every item with no text), in item number order.
    /// </summary>
    public static List<CatalogItem> Matching(IEnumerable<CatalogItem> items, string text)
    {
        var q = (text ?? "").Trim();
        return items.Where(i => q.Length == 0 || i.ItemId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || (i.Category ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The store's items among the item numbers given, and the numbers it doesn't have.</summary>
    public static (IReadOnlyList<CatalogItem> Found, IReadOnlyList<string> NotFound) Lookup(IEnumerable<CatalogItem> items, IEnumerable<string> ids)
    {
        var byId = ByItem(items);
        var found = new List<CatalogItem>();
        var missing = new List<string>();
        foreach (var id in ids.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (byId.TryGetValue(id, out var i)) found.Add(i);
            else missing.Add(id);
        }
        return (found, missing);
    }

    public static bool InCategory(string itemCategory, string chosen) =>
        itemCategory.Equals(chosen, StringComparison.OrdinalIgnoreCase) || itemCategory.StartsWith(chosen + " > ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The item numbers a cycle count counts: the picked items the store has, and every item of the chosen categories.</summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<CatalogItem> items, IEnumerable<string> picked, IEnumerable<string> categories)
    {
        var list = items as IReadOnlyCollection<CatalogItem> ?? items.ToList();
        var cats = categories.Select(c => (c ?? "").Trim()).Where(c => c.Length > 0).ToList();
        var byId = ByItem(list);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var id in picked.Select(x => (x ?? "").Trim()))
            if (byId.TryGetValue(id, out var i) && ids.Add(i.ItemId)) result.Add(i.ItemId);
        if (cats.Count > 0)
            foreach (var i in list)
                if (cats.Any(c => InCategory(i.Category, c)) && ids.Add(i.ItemId)) result.Add(i.ItemId);
        return result;
    }

    private static Dictionary<string, CatalogItem> ByItem(IEnumerable<CatalogItem> items)
    {
        var d = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items) d.TryAdd(i.ItemId, i);
        return d;
    }
}

/// <summary>The store's items from the item copy (hsmo-sku). Kept 10 minutes per store group and copy.</summary>
public sealed class SkuItemCatalog(SkuStore store, Func<DateTimeOffset>? clock = null) : IItemCatalog
{
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<CatalogItem> Items)> _cache = [];
    private readonly object _gate = new();
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    public async Task<IReadOnlyList<CatalogItem>?> ItemsAsync(string resource, string company, string warehouse, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        var b = await store.ReadAsync<SkuBase>($"{root}/base.json", ct);
        if (b is null) return null;
        var group = (await store.ScopeAsync(root, warehouse, ct))?.Group ?? "";
        var key = $"{root}|{b.BuiltAtUtc}|{group}";
        lock (_gate)
            if (_cache.TryGetValue(key, out var hit) && Now - hit.At < TimeSpan.FromMinutes(10)) return hit.Items;
        var only = group.Length > 0 ? await store.ListAsync(root, group, Now, ct) : null;
        var items = new List<CatalogItem>();
        var cats = new Dictionary<string, string>(StringComparer.Ordinal); // one string per category
        foreach (var part in b.Parts.GetValueOrDefault("ITEMS") ?? [])
            await store.ForEachRowAsync(root, part, row =>
            {
                var id = Col(row, 0);
                if (id.Length == 0 || only is not null && !only.Contains(SkuStore.Key(id))) return;
                var cat = Col(row, 9);
                if (!cats.TryGetValue(cat, out var shared)) cats[cat] = shared = cat;
                items.Add(new CatalogItem(id, Col(row, 1), shared));
            }, ct);
        lock (_gate)
        {
            foreach (var k in _cache.Keys.Where(k => k.StartsWith(root + "|", StringComparison.Ordinal) && !k.StartsWith($"{root}|{b.BuiltAtUtc}|", StringComparison.Ordinal)).ToList())
                _cache.Remove(k);
            // A store with every item (a million on a big catalogue) is read each time, not kept: 512 MB instances.
            if (items.Count <= 200_000) _cache[key] = (Now, items);
        }
        return items;
    }

    private static string Col(System.Text.Json.JsonElement row, int i) =>
        row.ValueKind == System.Text.Json.JsonValueKind.Array && row.GetArrayLength() > i
            ? (row[i].ValueKind == System.Text.Json.JsonValueKind.String ? row[i].GetString() ?? "" : row[i].GetRawText()) : "";
}
