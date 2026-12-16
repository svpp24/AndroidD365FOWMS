// Row versions next to modified dates (docs/row-version-sync-plan.md, phase 3, 16 Dec 2026). With
// SKU_ROW_VERSION=compare every read of the changes also asks D365FO what changed by row version, and
// when the copy is made and published as always, checks the copy against D365FO for those items:
//
//   stale     D365FO has another row than the copy just made: the modified dates missed a change.
//   missed    an item the dates found that row versions did not give in the next reads either.
//
// Nothing here changes what handhelds get, and no error here stops a read: it is noted and skipped.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

/// <summary>Where the comparison of a company has got to, and what it found.</summary>
public sealed class RowVersionState
{
    /// <summary>The last safe point whose changes were compared; 0: not started.</summary>
    public long Point { get; set; }
    /// <summary>When D365FO's database was created or restored: another value, and Point says nothing.</summary>
    public string Database { get; set; } = "";
    public string Scope { get; set; } = "";
    public bool Usable { get; set; }
    public string Message { get; set; } = "";
    public string CheckedUtc { get; set; } = "";
    public string SinceUtc { get; set; } = "";
    /// <summary>The items of the last window: the dates' 10 minutes' overlap finds them once more.</summary>
    public List<string> LastItems { get; set; } = [];
    /// <summary>False right after a start: what changed before it is not known.</summary>
    public bool LastItemsKnown { get; set; }
    /// <summary>Items only the dates found, with the reads since: a long transaction can hold the safe point back.</summary>
    public Dictionary<string, int> Pending { get; set; } = [];
    public long Runs { get; set; }
    public long Items { get; set; }
    public long Stale { get; set; }
    public long Missed { get; set; }
    public List<RowVersionRun> Log { get; set; } = [];
}

public sealed class RowVersionRun
{
    public string At { get; set; } = "";
    public long From { get; set; }
    public long To { get; set; }
    public int Items { get; set; }
    public int DateItems { get; set; }
    public int OnlyRowVersion { get; set; }
    public int OnlyDate { get; set; }
    public int Checked { get; set; }
    public int StaleCount { get; set; }
    /// <summary>The first 50: item, what differs, the tables that changed.</summary>
    public List<RowVersionStale> Stale { get; set; } = [];
    public List<string> Missed { get; set; } = [];
    public int Calls { get; set; }
    public double Seconds { get; set; }
    public string Note { get; set; } = "";
}

public sealed record RowVersionStale(string Item, string Areas, string Tables);

public sealed partial class SkuBuilder
{
    private const int KeyedItems = 500, MaxChecked = 1000, MaxChangePages = 40, MaxLastItems = 50_000, PendingReads = 3;
    private static readonly string[] KeyedFeeds = ["ITEMS", "ITEMINFO", "BARCODES", "VARIANTS", "UNITS"];

    private static string RowVersionPath(string root) => $"{root}/rowversion.json";
    private static string HubOf(SkuJob job) => job.Hub.Count == 1 ? job.Hub[0] : "";

    /// <summary>Before a read's first page: the safe point, and the items changed since the last one.</summary>
    private async Task RowVersionStartAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        if (!_o.CompareRowVersions || job.RowVersion.Length > 0 || job.StartUtc.Length > 0 || job.Store.Length > 0) return;
        if (await SkuChangeLog.ByRowVersionAsync(store, root, ct)) return; // the dates are not read any more
        var state = await store.ReadAsync<RowVersionState>(RowVersionPath(root), ct) ?? new RowVersionState();
        var watch = Stopwatch.StartNew();
        var calls = job.D365Calls;
        try
        {
            var (point, database, unusable) = await ChangePointAsync(resource, company, job, ct);
            state.Usable = point > 0;
            state.Message = point > 0 ? "" : unusable;
            job.RowVersionTo = point;
            job.RowVersionDatabase = database;
            job.RowVersionScope = job.HubStores.Length > 0 ? job.HubStores : HubOf(job);
            if (point <= 0) job.RowVersion = "off";
            else if (job.Kind == "full" || state.Point == 0 || state.Database != database || point < state.Point || state.Scope != job.RowVersionScope) job.RowVersion = "start";
            else
            {
                job.RowVersionFrom = state.Point;
                job.RowVersion = await ReadChangedItemsAsync(resource, root, company, job, "ROWVERSION", state.Point, point, ct) ? "compare" : "start";
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Also an older D365FO, which does not know the feed. The safe point stays: the next read compares a longer stretch.
            job.RowVersion = "off";
            state.Usable = false;
            state.Message = e.Message;
            logger.LogWarning("row versions {Root}: not asked ({Error})", root, e.Message);
        }
        job.RowVersionSeconds = watch.Elapsed.TotalSeconds;
        job.RowVersionCalls = job.D365Calls - calls;
        state.CheckedUtc = Now.ToString("o");
        await store.WriteAsync(RowVersionPath(root), state, ct);
    }

    private async Task<(long Point, string Database, string Unusable)> ChangePointAsync(string resource, string company, SkuJob job, CancellationToken ct)
    {
        return ReadChangePoint(await CallAsync(resource, company, job, "CHANGEPOINT", "", "", "", 1, ct));
    }

    private static (long Point, string Database, string Unusable) ReadChangePoint(JsonObject page)
    {
        var row = JsonNode.Parse(page["RowsJson"]?.ToString() ?? "[]")!.AsArray()[0]!.AsArray();
        var tables = (row[2] as JsonArray ?? []).OfType<JsonArray>().Where(t => SkuStore.Long(t[3]) != 1).Select(t => t[0]!.ToString()).ToList();
        var message = page["Message"]?.ToString() ?? "";
        return (SkuStore.Long(row[0]) ?? 0, row[1]?.ToString() ?? "", message.Length > 0 ? message : "No row version or index: " + string.Join(", ", tables));
    }

    /// <summary>The changed items between two safe points, kept in work/. False: too many to compare.</summary>
    private async Task<bool> ReadChangedItemsAsync(string resource, string root, string company, SkuJob job, string name, long from, long upTo, CancellationToken ct)
    {
        var key = $"{from}..{upTo}";
        for (var i = 0; i < MaxChangePages; i++)
        {
            var page = await CallAsync(resource, company, job, "CHANGEDITEMS", key, "", HubOf(job), _o.PageSize, ct);
            await Files.PutAsync($"{Work(root, job)}/{name}/{i:D6}.json", Encoding.UTF8.GetBytes(page["RowsJson"]?.ToString() ?? "[]"), "application/json", ct);
            key = page["NextKey"]?.ToString() ?? "";
            if (!SkuStore.True(page["HasMore"])) return true;
        }
        return false;
    }

    /// <summary>After the copy is published: what each way found, and whether the copy is right for the changed items.</summary>
    private async Task RowVersionCompareAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        if (job.RowVersion is not ("start" or "compare")) return;
        var state = await store.ReadAsync<RowVersionState>(RowVersionPath(root), ct) ?? new RowVersionState();
        var run = new RowVersionRun { At = Now.ToString("o"), From = job.RowVersionFrom, To = job.RowVersionTo };
        var calls = job.D365Calls;
        var watch = Stopwatch.StartNew();
        try
        {
            if (job.RowVersion == "start")
            {
                run.Note = job.Kind == "full" ? "Full read: starts from here"
                    : state.Point == 0 ? "Starts from here"
                    : state.Database != job.RowVersionDatabase || job.RowVersionTo < state.Point ? "D365FO's database was replaced: starts again"
                    : state.Scope != job.RowVersionScope ? "Other warehouses: starts again" : "Too many changes to compare: starts again";
                state.SinceUtc = Now.ToString("o");
                state.LastItems = [];
                state.LastItemsKnown = false;
                state.Pending = [];
            }
            else await CompareAsync(resource, root, company, job, state, run, ct);
            state.Point = job.RowVersionTo;
            state.Database = job.RowVersionDatabase;
            state.Scope = job.RowVersionScope;
            state.Runs++;
            state.Items += run.Items;
            state.Stale += run.StaleCount;
            state.Missed += run.Missed.Count;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // The safe point stays: the next read compares these changes too.
            run.Note = "Not compared: " + e.Message;
            logger.LogWarning("row versions {Root}: not compared ({Error})", root, e.Message);
            state = await store.ReadAsync<RowVersionState>(RowVersionPath(root), ct) ?? new RowVersionState();
        }
        run.Calls = job.RowVersionCalls + job.D365Calls - calls;
        run.Seconds = job.RowVersionSeconds + watch.Elapsed.TotalSeconds;
        state.Log.Insert(0, run);
        if (state.Log.Count > 30) state.Log.RemoveRange(30, state.Log.Count - 30);
        await store.WriteAsync(RowVersionPath(root), state, ct);
        logger.LogInformation("row versions {Root}: {Items} changed, {Date} by date, {Stale} stale in the copy, {Missed} missed by row version {Note}",
            root, run.Items, run.DateItems, run.StaleCount, run.Missed.Count, run.Note);
    }

    private async Task CompareAsync(string resource, string root, string company, SkuJob job, RowVersionState state, RowVersionRun run, CancellationToken ct)
    {
        var changed = await ChangedItemsAsync(root, job, "ROWVERSION", ct);
        if (changed.Remove("")) run.Note = "A standard unit conversion changed: any item's units can";
        var byDate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var feed in new[] { "ITEMS", "CATEGORIES", "BARCODES", "VARIANTS", "UNITS", "ITEMINFO" })
            await ForEachReadRowAsync(root, job, feed, row => byDate.Add(Col(row, ItemColumn(feed))), ct);
        run.Items = changed.Count;
        run.DateItems = byDate.Count;
        run.OnlyRowVersion = changed.Keys.Count(i => !byDate.Contains(i));

        // Only the dates found it: again from their overlap, or after the safe point - then the next reads give it.
        var last = state.LastItems.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var onlyDate = state.LastItemsKnown ? byDate.Where(i => !changed.ContainsKey(i) && !last.Contains(i)).ToList() : [];
        run.OnlyDate = onlyDate.Count;
        var pending = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, reads) in state.Pending)
        {
            if (changed.ContainsKey(item)) continue;
            if (reads + 1 >= PendingReads) run.Missed.Add(item);
            else pending[item] = reads + 1;
        }
        foreach (var item in onlyDate.Where(i => !run.Missed.Contains(i, StringComparer.OrdinalIgnoreCase)).Take(1000)) pending.TryAdd(item, 0);

        var check = changed.Keys.Order(StringComparer.OrdinalIgnoreCase).Take(MaxChecked).ToList();
        run.Checked = check.Count;
        if (check.Count > 0)
        {
            var stale = await StaleAsync(resource, root, company, job, check, ct);
            if (stale.Count > 0)
            {
                // Changed again while this read ran: the next read's, not a miss.
                var (now, _, _) = await ChangePointAsync(resource, company, job, ct);
                if (now > job.RowVersionTo && await ReadChangedItemsAsync(resource, root, company, job, "ROWVERSIONLATER", job.RowVersionTo, now, ct))
                {
                    var later = await ChangedItemsAsync(root, job, "ROWVERSIONLATER", ct);
                    foreach (var item in stale.Keys.Where(later.ContainsKey).ToList()) stale.Remove(item);
                }
            }
            run.StaleCount = stale.Count;
            run.Stale = stale.Take(50).Select(s => new RowVersionStale(s.Key, string.Join(", ", s.Value), string.Join(", ", changed[s.Key]))).ToList();
        }
        state.Pending = pending;
        state.LastItemsKnown = changed.Count <= MaxLastItems;
        state.LastItems = state.LastItemsKnown ? [.. changed.Keys] : [];
    }

    /// <summary>Item -> the tables that changed.</summary>
    private async Task<Dictionary<string, SortedSet<string>>> ChangedItemsAsync(string root, SkuJob job, string name, CancellationToken ct)
    {
        var items = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        await ForEachReadRowAsync(root, job, name, row =>
        {
            if (!items.TryGetValue(Col(row, 1), out var tables)) items[Col(row, 1)] = tables = new SortedSet<string>(StringComparer.Ordinal);
            tables.Add(Col(row, 0));
        }, ct);
        return items;
    }

    /// <summary>The items whose rows in the copy are not what D365FO answers now, with the areas that differ.</summary>
    private async Task<SortedDictionary<string, List<string>>> StaleAsync(string resource, string root, string company, SkuJob job, List<string> items, CancellationToken ct)
    {
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct) ?? throw new InvalidOperationException("No copy to compare.");
        var wanted = new Dictionary<ulong, string>();
        foreach (var i in items) wanted[SkuStore.Key(i)] = i;
        var active = new HashSet<ulong>();
        var stale = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var area in KeyedFeeds)
        {
            if (!b.Parts.TryGetValue(area, out var parts)) continue;
            var col = ItemColumn(area);
            var fresh = new Dictionary<ulong, SortedSet<string>>();
            var copy = new Dictionary<ulong, SortedSet<string>>();
            static void Add(Dictionary<ulong, SortedSet<string>> to, ulong item, JsonElement row)
            {
                if (!to.TryGetValue(item, out var rows)) to[item] = rows = new SortedSet<string>(StringComparer.Ordinal);
                rows.Add(Canonical(row));
            }
            foreach (var chunk in items.Chunk(KeyedItems))
            {
                var after = "";
                while (true)
                {
                    var page = await CallAsync(resource, company, job, area, after, "", HubOf(job), _o.PageSize, ct, JsonSerializer.Serialize(chunk));
                    using var doc = JsonDocument.Parse(page["RowsJson"]?.ToString() ?? "[]");
                    foreach (var row in doc.RootElement.EnumerateArray())
                    {
                        var item = SkuStore.Key(Col(row, col));
                        if (!wanted.ContainsKey(item)) throw new InvalidOperationException($"D365FO answered {area} for an item it was not asked about.");
                        // As the copy keeps them: no stopped items, no blocked barcodes.
                        if (area == "ITEMS" && !Flag(row, 8)) continue;
                        if (area == "ITEMS") active.Add(item);
                        if (area == "BARCODES" && Flag(row, 8)) continue;
                        Add(fresh, item, row);
                    }
                    after = page["NextKey"]?.ToString() ?? "";
                    if (!SkuStore.True(page["HasMore"])) break;
                }
            }
            foreach (var part in parts)
                await store.ForEachRowAsync(root, part, row =>
                {
                    var item = SkuStore.Key(Col(row, col));
                    if (wanted.ContainsKey(item)) Add(copy, item, row);
                }, ct);
            foreach (var (key, item) in wanted)
            {
                // A stopped item's barcodes, variants and units are not used: the copy may have them or not.
                if (area is not ("ITEMS" or "ITEMINFO") && !active.Contains(key)) continue;
                if ((fresh.GetValueOrDefault(key) ?? []).SetEquals(copy.GetValueOrDefault(key) ?? [])) continue;
                if (!stale.TryGetValue(item, out var areas)) stale[item] = areas = [];
                areas.Add(area);
            }
        }
        return stale;
    }

    /// <summary>A row's values whatever its JSON escapes: the copy writes some rows again.</summary>
    private static string Canonical(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array => "[" + string.Join('\u001f', e.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.String => e.GetString() ?? "",
        _ => e.GetRawText(),
    };

    /// <summary>For the portal's Data sync page; null when the comparison is off.</summary>
    private async Task<object?> RowVersionStatusAsync(string root, CancellationToken ct)
    {
        if (!_o.CompareRowVersions) return null;
        var s = await store.ReadAsync<RowVersionState>(RowVersionPath(root), ct) ?? new RowVersionState();
        return new
        {
            usable = s.Usable, message = s.Message, checkedUtc = s.CheckedUtc, sinceUtc = s.SinceUtc, point = s.Point, runs = s.Runs, items = s.Items,
            stale = s.Stale, missed = s.Missed, pending = s.Pending.Count,
            log = s.Log.Select(r => new
            {
                at = r.At, items = r.Items, dateItems = r.DateItems, onlyRowVersion = r.OnlyRowVersion, onlyDate = r.OnlyDate, @checked = r.Checked, staleCount = r.StaleCount,
                stale = r.Stale.Select(x => new { item = x.Item, areas = x.Areas, tables = x.Tables }), missed = r.Missed.Take(50), calls = r.Calls,
                seconds = Math.Round(r.Seconds, 1), note = r.Note,
            }),
        };
    }
}
