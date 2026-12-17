// Middleware to Dataverse: what the Power Apps handheld needs for counting, from the middleware's own copies only -
// D365FO is never asked. Filled for the stores of the linked workers; nobody linked, nothing sent.
//
//   dataverse/{environment}/workers.json.gz                           what was sent (TableSync): name -> hash
//   dataverse/{environment}/{company}/counts.json.gz                  each count sent: its state, and a hash of it with its bins
//   dataverse/{environment}/{company}/counts/{count}.{table}.json.gz  its rows, read only when the count changed
//   dataverse/{environment}/{company}/{store}/{table}.json.gz         a store's rows, and copy.json.gz: the item copy each table was made from
using System.Text.Json;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Sku;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Dataverse;

/// <summary>A count as last sent.</summary>
public sealed record SentCount(string State, ulong Hash);

/// <param name="locations">A company's locations as last copied (D365Copies.KeptLocationsAsync); null: never copied.</param>
public sealed class DataverseDown(IDataverse dataverse, string environment, SkuStore sku, ICountStore counts,
    Func<string, CancellationToken, Task<IReadOnlyList<WarehouseLocation>?>> locations, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly string _root = $"dataverse/{SkuStore.Safe(environment)}/";

    /// <summary>The stores to fill: those of linked workers who may count.</summary>
    public static List<(string Company, string Store)> StoresOf(Dictionary<string, List<HubUser>> linked) =>
        linked.Values.SelectMany(u => u).Where(LinkedAccounts.MayCount)
            .SelectMany(u => u.Warehouses.Select(w => (Company: u.Company.Trim().ToUpperInvariant(), Store: w.Trim().ToUpperInvariant())))
            .Where(s => s.Store.Length > 0).Distinct().Order().ToList();

    // ---------- what was sent ----------

    private async Task<Dictionary<string, T>> LoadAsync<T>(string path, CancellationToken ct) =>
        new(await sku.Files.GetAsync(path, ct) is { } b ? JsonSerializer.Deserialize<Dictionary<string, T>>(SkuStore.Gunzip(b)) ?? [] : [], StringComparer.OrdinalIgnoreCase);

    /// <summary>Also while the run is being stopped: what was sent is known.</summary>
    private Task SaveAsync<T>(string path, Dictionary<string, T> sent) =>
        sku.Files.PutAsync(path, SkuStore.Gzip(JsonSerializer.SerializeToUtf8Bytes(sent)), "application/gzip", CancellationToken.None);

    /// <summary>A table's rows offered and sent; what was sent is kept whatever happens on the way.</summary>
    private async Task<TableSync> TableAsync(string path, string table, Func<TableSync, Task> offer, Func<bool> more, CancellationToken ct)
    {
        var sent = await LoadAsync<ulong>(path, ct);
        var sync = new TableSync(dataverse, table, sent, more, logger);
        try { await offer(sync); }
        finally { if (sync.Sent > 0) await SaveAsync(path, sent); }
        if (sync.Sent > 0) logger.LogInformation("dataverse {Path}: {Rows} row(s) sent", path, sync.Sent);
        return sync;
    }

    private static async Task OfferAllAsync(TableSync t, IReadOnlyCollection<DataverseRow> rows, CancellationToken ct)
    {
        for (var again = true; again && !t.Stopped;)
        {
            foreach (var r in rows) t.Offer(r);
            again = t.Full;
            await t.SendAsync(ct);
        }
    }

    // ---------- workers ----------

    public Task WorkersAsync(Dictionary<string, List<HubUser>> linked, Func<bool> more, CancellationToken ct) =>
        TableAsync(_root + "workers.json.gz", "worker", async t =>
        {
            await OfferAllAsync(t, linked.Select(l => DataverseRows.Worker(l.Key, l.Value)).ToList(), ct);
            await t.RemoveMissingAsync(DataverseRows.NotLinked, ct);
        }, more, ct);

    // ---------- counts ----------

    /// <summary>
    /// Counts to be counted or recounted, and those sent before until their end. One sent in its end state is not looked
    /// at again; one that has not changed is not sent.
    /// </summary>
    public async Task CountsAsync(string company, IReadOnlySet<string> stores, Func<bool> more, CancellationToken ct)
    {
        var folder = _root + SkuStore.Safe(company) + "/";
        var known = await LoadAsync<SentCount>(folder + "counts.json.gz", ct);
        var headers = await counts.ListCountsAsync(company, null, ct);
        var changed = false;
        try
        {
            foreach (var h in headers.Where(h => h.Released && stores.Contains(h.Store.ToUpperInvariant())).OrderBy(h => h.Created))
            {
                if (!more()) return;
                var before = known.GetValueOrDefault(h.CountId);
                // From the header alone: cancelled, or its journal asked for - its bins no longer matter.
                var ended = CountRules.State(h, []);
                if (ended != CountStates.Counting && (before is null || before.State == ended)) continue;
                var bins = await counts.GetBinsAsync(company, h.CountId, ct);
                var state = CountRules.State(h, bins);
                if (before is null && state is not (CountStates.Counting or CountStates.Recounts)) continue;
                var header = DataverseRows.Count(h, bins, state);
                var rows = bins.Select(b => DataverseRows.Bin(h, b)).ToList();
                var hash = TableSync.Hash(rows.Prepend(header).Select(r => r.Values).ToList());
                if (before?.Hash == hash) continue;
                // The count goes last: when it is there, so are its bins and items. A count's items never change.
                var ok = await CountTableAsync(folder, h.CountId, "countbin", rows, more, ct)
                    && (before is not null || await CountTableAsync(folder, h.CountId, "countitem",
                        (await counts.GetItemsAsync(company, h.CountId, ct)).Select(i => DataverseRows.CountItem(h, i)).ToList(), more, ct))
                    && await CountTableAsync(folder, h.CountId, "count", [header], more, ct);
                if (!ok) continue;
                known[h.CountId] = new SentCount(state, hash);
                changed = true;
            }
            // Deleted here (the clean-up): everything of it is marked removed, the count first.
            var there = headers.Select(h => h.CountId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in known.Keys.Where(id => !there.Contains(id)).ToList())
            {
                var ok = true;
                foreach (var table in new[] { "count", "countbin", "countitem" }) ok = ok && await CountTableAsync(folder, id, table, [], more, ct);
                if (!ok) continue;
                known.Remove(id);
                changed = true;
            }
        }
        finally { if (changed) await SaveAsync(folder + "counts.json.gz", known); }
    }

    /// <summary>One count's rows of one table; true when Dataverse has all of them.</summary>
    private async Task<bool> CountTableAsync(string folder, string countId, string table, IReadOnlyCollection<DataverseRow> rows, Func<bool> more, CancellationToken ct) =>
        (await TableAsync($"{folder}counts/{SkuStore.Safe(countId)}.{table}.json.gz", table, async t =>
        {
            await OfferAllAsync(t, rows, ct);
            await t.RemoveMissingAsync(DataverseRows.Gone, ct);
        }, more, ct)).Complete;

    // ---------- a store's items and locations ----------

    public async Task StoreAsync(string resource, string company, string store, Func<bool> more, CancellationToken ct)
    {
        var folder = $"{_root}{SkuStore.Safe(company)}/{SkuStore.Safe(store)}/";
        // A copy with no locations at all is not trusted to remove the store's.
        if (await locations(company, ct) is { Count: > 0 } all)
            await TableAsync(folder + "storelocation.json.gz", "storelocation", async t =>
            {
                await OfferAllAsync(t, all.Where(l => l.Warehouse.Equals(store, StringComparison.OrdinalIgnoreCase) && l.Location.Length > 0)
                    .Select(l => DataverseRows.Location(company, store, l.Location)).ToList(), ct);
                await t.RemoveMissingAsync(DataverseRows.Gone, ct);
            }, more, ct);

        var root = SkuStore.Root(resource, company);
        if (await sku.ReadAsync<SkuBase>($"{root}/base.json", ct) is not { } copy || await ItemsOfAsync(root, store, ct) is not { } scope) return;
        // Nor is one with no items.
        if (!(copy.Parts.GetValueOrDefault("ITEMS")?.Sum(p => p.Rows) > 0)) return;
        var made = await LoadAsync<string>(folder + "copy.json.gz", ct);
        // Items last: an item that can be found has its units, variants and barcodes.
        foreach (var (area, table) in new[] { ("VARIANTS", "variant"), ("UNITS", "itemunit"), ("BARCODES", "barcode"), ("ITEMS", "item") })
        {
            if (!more()) return;
            // The same files and the same list of items: the table is as it was sent.
            string[] areas = area == "ITEMS" ? ["ITEMS", "VARIANTS"] : [area];
            var from = scope.Stamp + ":" + string.Join(",", areas.SelectMany(a => copy.Parts.GetValueOrDefault(a) ?? []).Select(p => p.Id));
            if (made.GetValueOrDefault(table) == from) continue;
            var withVariants = area == "ITEMS" ? await ItemsWithVariantsAsync(root, copy, ct) : [];
            var sync = await TableAsync($"{folder}{table}.json.gz", table, async t =>
            {
                void Offer(JsonElement row)
                {
                    if (scope.Only is not null && !scope.Only.Contains(SkuStore.Key(DataverseRows.Col(row, InquiryAreas.ItemColumn(area))))) return;
                    if (area == "ITEMS") t.Offer(DataverseRows.Item(company, store, row, i => withVariants.Contains(SkuStore.Key(i))));
                    else if (area == "BARCODES") t.Offer(DataverseRows.Barcode(company, store, row));
                    else if (area == "VARIANTS") t.Offer(DataverseRows.Variant(company, store, row));
                    else foreach (var u in DataverseRows.Units(company, store, row)) t.Offer(u);
                }
                foreach (var part in copy.Parts.GetValueOrDefault(area) ?? [])
                    for (var again = true; again && !t.Stopped;)
                    {
                        await sku.ForEachRowAsync(root, part, Offer, ct);
                        again = t.Full;
                        await t.SendAsync(ct);
                    }
                await t.RemoveMissingAsync(DataverseRows.Gone, ct);
            }, more, ct);
            if (!sync.Complete) continue;
            made[table] = from;
            await SaveAsync(folder + "copy.json.gz", made);
        }
    }

    /// <summary>
    /// The store's items (Only null: every item, D365FO's rule for a store without assortments or with empty ones), or null
    /// while they are not known: the stores never read, or a new assortment's list not made yet.
    /// </summary>
    private async Task<(HashSet<ulong>? Only, string Stamp)?> ItemsOfAsync(string root, string store, CancellationToken ct)
    {
        if (await sku.ReadAsync<SkuStores>($"{root}/stores.json", ct) is not { } stores) return null;
        var group = stores.Stores.TryGetValue(store, out var assortments) ? SkuStore.GroupOf(assortments) : "";
        if (group.Length == 0) return (null, "");
        if (!stores.Groups.TryGetValue(group, out var items)) return null;
        if (items == 0) return (null, "");
        return await sku.ListAsync(root, group, _clock(), ct) is { } list ? (list, $"{group}.{list.Count}.{list.Aggregate(0UL, (x, k) => x ^ k):x}") : null;
    }

    private async Task<HashSet<ulong>> ItemsWithVariantsAsync(string root, SkuBase copy, CancellationToken ct)
    {
        var items = new HashSet<ulong>();
        foreach (var part in copy.Parts.GetValueOrDefault("VARIANTS") ?? [])
            await sku.ForEachRowAsync(root, part, row => items.Add(SkuStore.Key(DataverseRows.Col(row, 0))), ct);
        return items;
    }
}
