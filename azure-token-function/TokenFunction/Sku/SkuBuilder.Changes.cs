// Item changes by row version (docs/row-version-sync-plan.md, phase 4, 16 Dec 2026). A company switched
// to row versions (portal: Data sync) is checked every timer run (5 minutes): what is the safe point, and
// which items changed since the copy's mark? Nothing: nothing is written. Something: those items are read
// by number, only the files and the store cuts they are in are written again, and the changed rows go to
// the change log that answers handhelds' change pages (SkuChangeLog.cs).
//
// The mark is kept in base.json with the copy it belongs to, so both move in one write: a read stopped
// half way reads the same changes again. It moves only with a read by row version, or with a full read
// when there was none. A read by date leaves it: the changes since it are read once more.
//
// Back to dates by itself: D365FO without the feeds or with row versions off. A full read instead: no
// mark yet, D365FO's database replaced, or more changes than are worth reading by number.
// Deleted items and barcodes have no row version: the scheduled read of the changes finds them by key.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

public sealed partial class SkuBuilder
{
    private const int BigCopy = 100_000;
    private static readonly string[] DeviceAreas = SkuStore.Areas;

    private enum Found { None, Changes, Full, Off }

    private Task<SyncState> SyncStateAsync(string root, CancellationToken ct) => SkuChangeLog.StateAsync(store, root, ct);
    private Task SaveSyncStateAsync(string root, SyncState s, CancellationToken ct) => store.WriteAsync(SkuChangeLog.StatePath(root), s, ct);

    /// <summary>The portal's switch. Back to dates works at once: a check running is stopped, the copy stays.</summary>
    public async Task SetMethodAsync(string resource, string company, bool rowVersions, string by, CancellationToken ct)
    {
        await store.RememberCompanyAsync(resource, company, ct);
        var root = SkuStore.Root(resource, company);
        await store.WriteAsync(SkuChangeLog.MethodPath(root), new SyncMethod { RowVersions = rowVersions, By = by, At = Now.ToString("o") }, ct);
        if (!rowVersions && await store.ReadAsync<SkuJob>(JobPath(root), ct) is { Kind: "changes" } job)
            await FinishAsync(root, job, "stopped - changes are found by date again (" + by + ")", ct);
        logger.LogWarning("item sync {Root}: changes found by {Method} from now on ({By})", root, rowVersions ? "row version" : "modified date", by);
    }

    /// <summary>Every timer run, under the company's lock: what changed since the copy's mark?</summary>
    private async Task CheckChangesAsync(string resource, string root, string company, CancellationToken ct)
    {
        if (!await SkuChangeLog.ByRowVersionAsync(store, root, ct)) return;
        if (await store.ReadAsync<SkuBase>(BasePath(root), ct) is not { } b) return; // no copy: the first read is a full one
        if (await Files.ExistsAsync(JobPath(root), ct)) return;
        if ((await Files.ListAsync($"{root}/queue/", ct)).Any(q => q.Path.Contains("/full-~all", StringComparison.Ordinal) || q.Path.Contains("/incremental-~all", StringComparison.Ordinal))) return;
        var state = await SyncStateAsync(root, ct);
        var job = await NewJobAsync(root, "changes", "", "every 5 minutes", Now.ToString("o"), ct);
        job.Hub = b.Hub;
        job.HubStores = b.HubStores;
        try
        {
            // Every 30 minutes D365FO makes the Inventory hub's item list again: an item put on it counts as changed.
            if (b.RowVersionPoint > 0 && Now - SkuStore.ParseTime(state.HubCheckedUtc) >= _o.ListsEvery)
            {
                var (hub, stores) = await HubScopeAsync(resource, company, job, ct);
                if (!hub.SequenceEqual(b.Hub) || stores != b.HubStores)
                {
                    await store.EnqueueAsync(root, "full", "", "Inventory hub stores changed", Now, ct);
                    return;
                }
                state.HubCheckedUtc = Now.ToString("o");
            }
            switch (await FindChangesAsync(resource, root, company, job, b, state, ct))
            {
                case Found.Changes:
                    job.Step = "read";
                    await store.WriteAsync(JobPath(root), job, ct);
                    break;
                case Found.Full when Now - SkuStore.ParseTime(state.FullAskedUtc) >= TimeSpan.FromHours(1):
                    state.FullAskedUtc = Now.ToString("o");
                    await store.EnqueueAsync(root, "full", "", state.Message, Now, ct);
                    break;
            }
        }
        catch (Exception e) when (e is ThrottledException or UnavailableException or HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            // Nothing is lost: the mark has not moved, and the next check asks from there.
            state.Message = "D365FO did not answer: " + e.Message;
            logger.LogWarning("row versions {Root}: not checked ({Error})", root, e.Message);
        }
        await SaveSyncStateAsync(root, state, ct);
    }

    /// <summary>
    /// The items changed since the copy's mark, kept in work/ in lots to read by number, with the reads
    /// planned. Off: D365FO cannot say. Full: the mark is of no use (and is dropped), or too much changed.
    /// </summary>
    private async Task<Found> FindChangesAsync(string resource, string root, string company, SkuJob job, SkuBase b, SyncState state, CancellationToken ct)
    {
        JsonObject page;
        long point;
        string database, unusable;
        try
        {
            page = await CallAsync(resource, company, job, "CHANGEPOINT", "", "", "", 1, ct);
            (point, database, unusable) = ReadChangePoint(page);
        }
        catch (InvalidOperationException e)
        {
            (page, point, database, unusable) = ([], 0, "", e.Message); // an older D365FO
        }
        state.Usable = point > 0;
        state.Message = point > 0 ? "" : unusable;
        if (point <= 0) return Found.Off;
        if (state.Point != point || state.Database != database) state.PointMovedUtc = Now.ToString("o");
        state.CheckedUtc = Now.ToString("o");
        state.ServerUtc = page["ServerUtc"]?.ToString() is { Length: > 0 } at ? at : SkuStore.D365Time(Now);
        state.Point = point;

        async Task<Found> Drop(string why)
        {
            b.RowVersionPoint = 0;
            await store.WriteAsync(BasePath(root), b, ct);
            state.Message = why;
            logger.LogWarning("row versions {Root}: {Why}", root, why);
            return Found.Full;
        }
        if (b.RowVersionPoint == 0) { state.Database = database; state.Message = "Waiting for the full read row versions start from"; return Found.Full; }
        if (b.RowVersionDatabase != database || point < b.RowVersionPoint)
        {
            state.Database = database;
            return await Drop("D365FO's database was replaced: a full read");
        }
        // What earlier checks found nothing in is not looked through again.
        var scope = b.HubStores.Length > 0 ? b.HubStores : string.Join(",", b.Hub);
        var from = state.Database == database && state.Scope == scope ? Math.Max(b.RowVersionPoint, state.ScannedTo) : b.RowVersionPoint;
        state.Database = database;
        var items = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var allUnits = false;
        var key = $"{from}..{point}";
        while (from < point)
        {
            var changed = await CallAsync(resource, company, job, "CHANGEDITEMS", key, "", HubOf(job), _o.PageSize, ct);
            foreach (var row in JsonNode.Parse(changed["RowsJson"]?.ToString() is { Length: > 1 } r ? r : "[]")!.AsArray().OfType<JsonArray>())
                if (row[1]?.ToString().Trim() is { Length: > 0 } item) items.Add(item);
                else allUnits = true; // a standard conversion: any item's units
            if (items.Count > _o.MaxByNumber) return await Drop($"More than {_o.MaxByNumber:N0} items changed: a full read");
            key = changed["NextKey"]?.ToString() ?? "";
            if (!SkuStore.True(changed["HasMore"])) break;
        }
        if (allUnits && (b.Parts.GetValueOrDefault("ITEMS")?.Sum(p => p.Rows) ?? 0) > BigCopy)
            return await Drop("A standard unit conversion changed, which can touch every item: a full read");

        job.ByRowVersion = true;
        job.RowVersionTo = point;
        job.RowVersionDatabase = database;
        job.StartUtc = state.ServerUtc;
        job.ChangedItems = items.Count;
        job.Reads.Clear();
        var lots = items.Chunk(KeyedItems).ToList();
        if (lots.Count == 0 && !allUnits)
        {
            state.ScannedTo = point;
            state.Scope = scope;
            return Found.None;
        }
        for (var i = 0; i < lots.Count; i++)
            await Files.PutAsync(LotPath(root, job, i), JsonSerializer.SerializeToUtf8Bytes(lots[i]), "application/json", ct);
        foreach (var feed in KeyedFeeds)
            for (var i = 0; i < lots.Count; i++)
                job.Reads.Add(new SkuRead { Feed = feed, Warehouse = HubOf(job), Lot = i });
        if (allUnits) job.Reads.Add(new SkuRead { Feed = "UNITS", Warehouse = HubOf(job) });
        return Found.Changes;
    }

    private static string LotPath(string root, SkuJob job, int lot) => $"{Work(root, job)}/lots/{lot:D4}.json";

    /// <summary>The scheduled or asked read of the changes: by row version, plus the keys that tell what was deleted. False: by date (or full), as before.</summary>
    private async Task<bool> PlanByRowVersionAsync(string resource, string root, string company, SkuJob job, SkuBase b, CancellationToken ct)
    {
        if (!await SkuChangeLog.ByRowVersionAsync(store, root, ct)) return false;
        var state = await SyncStateAsync(root, ct);
        var found = await FindChangesAsync(resource, root, company, job, b, state, ct);
        if (found == Found.Full) state.FullAskedUtc = Now.ToString("o");
        else if (found != Found.Off) state.HubCheckedUtc = Now.ToString("o");
        await SaveSyncStateAsync(root, state, ct);
        if (found == Found.Full) job.Kind = "full";
        if (found is Found.Full or Found.Off) return false;
        job.Reads.Add(new SkuRead { Feed = "ITEMKEYS", Keys = true, Warehouse = HubOf(job) });
        job.Reads.Add(new SkuRead { Feed = "BARCODEKEYS", Keys = true, Warehouse = HubOf(job) });
        return true;
    }

    /// <summary>Before a full read's first page: the safe point the copy it makes is complete up to.</summary>
    private async Task FullReadPointAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        if (job.Kind != "full" || job.Store.Length > 0 || job.StartUtc.Length > 0 || job.FullPoint > 0) return;
        if (!await SkuChangeLog.ByRowVersionAsync(store, root, ct)) return;
        try
        {
            var (point, database, _) = ReadChangePoint(await CallAsync(resource, company, job, "CHANGEPOINT", "", "", "", 1, ct));
            job.FullPoint = point;
            job.RowVersionDatabase = database;
        }
        catch (InvalidOperationException e) { logger.LogWarning("row versions {Root}: no safe point for the full read ({Error})", root, e.Message); }
    }

    /// <summary>The mark after a read that was not by row version (see the top of this file).</summary>
    private void MarkAfterOtherRead(SkuBase b, SkuJob job)
    {
        if (job.Kind == "full" && job.Store.Length == 0 && job.FullPoint > 0
            && (b.RowVersionPoint == 0 || b.RowVersionDatabase != job.RowVersionDatabase || job.FullPoint < b.RowVersionPoint))
        {
            b.RowVersionPoint = job.FullPoint;
            b.RowVersionDatabase = job.RowVersionDatabase;
            b.LogFromUtc = Now.ToString("o"); // what this read brought is in no log: handhelds behind it ask D365FO
            b.LogAll = false;
        }
        else b.LogAll = true; // its changes are read once more, and all of them logged for the handhelds
    }

    // ---------- merge: the items read by number into the copy ----------

    private sealed record Fresh(ulong Item, string Raw, string Same, bool Drop);

    /// <summary>
    /// One area: the files with a changed, new or deleted row are written again, the others stay as they
    /// are. An item's own barcodes and variants are replaced by those D365FO answered for it; an item
    /// D365FO answered nothing for is left to the key comparison, so an empty answer removes nothing.
    /// </summary>
    private async Task MergeItemsAsync(string root, SkuJob job, string area, SkuBase b, CancellationToken ct)
    {
        var parts = b.Parts.GetValueOrDefault(area) ?? [];
        var fresh = new Dictionary<ulong, Fresh>();
        var answered = new HashSet<ulong>();
        var col = ItemColumn(area);
        await ForEachReadRowAsync(root, job, area == "BLOCKED" ? "BARCODES" : area, row =>
        {
            var drop = area switch { "ITEMS" => !Flag(row, 8), "BARCODES" => Flag(row, 8), "BLOCKED" => !Flag(row, 8), _ => false };
            var item = SkuStore.Key(Col(row, col));
            fresh[RowKey(area, row)] = new Fresh(item, row.GetRawText(), Canonical(row), drop);
            if (area is "BARCODES" or "BLOCKED" or "VARIANTS") answered.Add(item);
        }, ct);
        HashSet<ulong>? keys = null;
        if (job.Kind == "incremental" && (area is "ITEMS" or "BARCODES"))
        {
            keys = [];
            await ForEachReadRowAsync(root, job, area == "ITEMS" ? "ITEMKEYS" : "BARCODEKEYS", row => keys.Add(SkuStore.Key(Col(row, 0).Length > 0 ? Col(row, 0) : row.ToString())), ct);
            if (keys.Count == 0) keys = null; // an empty key read is not trusted to remove everything
        }
        var removed = area is "ITEMS" or "ITEMINFO" ? [] : await ReadKeysAsync(root, job, "removed-items", ct);
        var removedNow = new HashSet<ulong>();
        var touched = new HashSet<ulong>();
        var goneCodes = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<ulong>();
        var differs = new HashSet<ulong>();

        // Null: the row leaves. Same for the look through and the writing.
        string? Keep(JsonElement row, out bool same)
        {
            var key = RowKey(area, row);
            var item = SkuStore.Key(Col(row, col));
            same = false;
            if (removed.Contains(item) || (keys is not null && !keys.Contains(key)))
            {
                if (area == "ITEMS") removedNow.Add(item);
                touched.Add(item);
                return null;
            }
            if (fresh.TryGetValue(key, out var f))
            {
                seen.Add(key);
                same = !f.Drop && f.Same == Canonical(row);
                if (same) return row.GetRawText();
                differs.Add(key);
                touched.Add(item);
                touched.Add(f.Item); // a barcode can have moved to another item
                return f.Drop ? null : f.Raw;
            }
            if (answered.Contains(item)) { touched.Add(item); return null; }
            same = true;
            return row.GetRawText();
        }

        var affected = new bool[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var at = i;
            await store.ForEachRowAsync(root, parts[i], row =>
            {
                var kept = Keep(row, out var same);
                if (!same) affected[at] = true;
                if (kept is null && (area is "BARCODES" or "BLOCKED")) goneCodes.Add(Col(row, 0).Trim().ToUpperInvariant());
            }, ct);
        }
        var added = fresh.Where(f => !seen.Contains(f.Key) && !f.Value.Drop).ToList();
        foreach (var (key, f) in added) { differs.Add(key); touched.Add(f.Item); }

        if (affected.Any(x => x) || added.Count > 0 || parts.Count == 0)
        {
            var result = new List<PartFile>();
            var fill = added.Count > 0 && parts.Count > 0 && parts[^1].Bytes < _o.PartBytes ? parts.Count - 1 : -1;
            for (var i = 0; i < parts.Count; i++)
            {
                if (!affected[i] && i != fill) { result.Add(parts[i]); continue; }
                using var writer = new PartWriter(Files, root, area, () => NextId(job), _o.PartBytes);
                await store.ForEachRowAsync(root, parts[i], row => { if (Keep(row, out _) is { } raw) writer.Add(raw); }, ct);
                if (i == fill) foreach (var (_, f) in added) writer.Add(f.Raw);
                if (writer.Rows > 0) result.AddRange(await writer.FinishAsync(ct));
            }
            if ((fill < 0 && added.Count > 0) || result.Count == 0)
            {
                using var writer = new PartWriter(Files, root, area, () => NextId(job), _o.PartBytes);
                if (fill < 0) foreach (var (_, f) in added) writer.Add(f.Raw);
                result.AddRange(await writer.FinishAsync(ct));
            }
            job.NewBase[area] = result.Select((p, i) => p with { Part = i + 1 }).ToList();
            if (!job.ChangedAreas.Contains(area)) job.ChangedAreas.Add(area);
            job.FilesWritten += result.Count(p => parts.All(o => o.Id != p.Id));
        }
        else job.NewBase[area] = parts;

        if (area == "ITEMS") await WriteLinesAsync(root, job, "removed-items", removedNow.Select(k => k.ToString(CultureInfo.InvariantCulture)), ct);
        if (DeviceAreas.Contains(area)) await WriteLinesAsync(root, job, "touched-" + area, touched.Select(k => k.ToString(CultureInfo.InvariantCulture)), ct);
        if (area is "BARCODES" or "BLOCKED") await WriteLinesAsync(root, job, "gone-" + area, goneCodes, ct);
        // For the handhelds: what is new to the copy, also an item now stopped or a barcode now blocked.
        if (area is "ITEMS" or "BARCODES" or "UNITS")
            await WriteLinesAsync(root, job, "log-" + area, fresh.Where(f => b.LogAll || differs.Contains(f.Key)).Select(f => f.Value.Raw), ct);
        logger.LogInformation("item read {Root}: {Area} {Changed} of {Read} rows differ, {Files} of {All} files written", root, area, differs.Count, fresh.Count,
            job.NewBase[area].Count(p => parts.All(o => o.Id != p.Id)), job.NewBase[area].Count);
    }

    private Task WriteLinesAsync(string root, SkuJob job, string name, IEnumerable<string> lines, CancellationToken ct) =>
        Files.PutAsync($"{Work(root, job)}/{name}.txt", Encoding.UTF8.GetBytes(string.Join("\n", lines)), "text/plain", ct);

    private async Task<string[]> ReadLinesAsync(string root, SkuJob job, string name, CancellationToken ct) =>
        await Files.GetAsync($"{Work(root, job)}/{name}.txt", ct) is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes).Split('\n') : [];

    private async Task<HashSet<ulong>> ReadKeysAsync(string root, SkuJob job, string name, CancellationToken ct) =>
        (await ReadLinesAsync(root, job, name, ct)).Select(l => ulong.TryParse(l, out var k) ? k : 0).Where(k => k != 0).ToHashSet();

    // ---------- commit, index, cut ----------

    /// <summary>The log first, then the copy together with its mark: stopped in between, the same changes are read and logged again.</summary>
    private async Task CommitChangesAsync(string root, SkuJob job, SkuBase b, CancellationToken ct)
    {
        var rows = new Dictionary<string, string[]>();
        foreach (var area in new[] { "ITEMS", "BARCODES", "UNITS" })
            if (await ReadLinesAsync(root, job, "log-" + area, ct) is { Length: > 0 } lines) rows[area] = lines;
        job.LoggedRows = rows.Values.Sum(r => r.Length);
        if (rows.Count > 0) await SkuChangeLog.WriteAsync(store, root, job.Id, rows, ct);
        if (job.ChangedAreas.Count > 0)
        {
            b.Parts = SkuStore.CopyAreas.ToDictionary(a => a, a => job.NewBase.GetValueOrDefault(a) ?? []);
            b.BuiltAtUtc = job.StartUtc;
            if (job.ChangedAreas.Any(DeviceAreas.Contains))
                await WriteManifestAsync(root, "", b.BuiltAtUtc, DeviceAreas.SelectMany(a => b.Parts[a]), ct);
        }
        b.RowVersionPoint = job.RowVersionTo;
        b.RowVersionDatabase = job.RowVersionDatabase;
        b.LogAll = false;
        if (job.Kind == "incremental") b.LastIncrementalUtc = Now.ToString("o");
        if (SkuStore.Long(job.VariantAfter) is { } v && v > (SkuStore.Long(b.VariantAfter) ?? 0)) b.VariantAfter = job.VariantAfter;
        await store.WriteAsync(BasePath(root), b, ct);
    }

    private async Task IndexChangesAsync(string root, SkuJob job, SkuBase b, CancellationToken ct)
    {
        var feeds = new Dictionary<string, Dictionary<string, List<string>>>();
        foreach (var feed in new[] { "ITEMINFO", "UNITS", "VARIANTS" })
        {
            var byItem = feeds[feed] = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            await ForEachReadRowAsync(root, job, feed, row =>
            {
                var id = Col(row, 0).Trim().ToUpperInvariant();
                if (!byItem.TryGetValue(id, out var list)) byItem[id] = list = [];
                list.Add(row.GetRawText());
            }, ct);
        }
        var barcodes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var area in new[] { "BARCODES", "BLOCKED" })
            foreach (var code in await ReadLinesAsync(root, job, "gone-" + area, ct)) barcodes[code] = null;
        await ForEachReadRowAsync(root, job, "BARCODES", row => barcodes[Col(row, 0).Trim().ToUpperInvariant()] = row.GetRawText(), ct);
        await lookups!.UpdateIndexAsync(root, b, feeds["ITEMINFO"], feeds["UNITS"], feeds["VARIANTS"], barcodes, job.ChangedAreas.Contains("ITEMINFO"), ct);
    }

    /// <summary>The store groups with a changed item, a changed item list, or no snapshot yet.</summary>
    private async Task<List<string>> AffectedGroupsAsync(string root, SkuJob job, IEnumerable<string> live, CancellationToken ct)
    {
        var touched = new HashSet<ulong>();
        foreach (var area in DeviceAreas) touched.UnionWith(await ReadKeysAsync(root, job, "touched-" + area, ct));
        var groups = new List<string>();
        foreach (var g in live)
            if (job.ChangedGroups.Contains(g) || !await Files.ExistsAsync(SkuStore.ManifestPath(root, g), ct)
                || (touched.Count > 0 && (await store.ListAsync(root, g, Now, ct))?.Overlaps(touched) == true)) groups.Add(g);
        return groups;
    }

    // ---------- done ----------

    private async Task NoteChangesAsync(string root, SkuJob job, string error, CancellationToken ct)
    {
        var s = await SyncStateAsync(root, ct);
        s.Log.Insert(0, new SyncRun
        {
            At = Now.ToString("o"), Kind = job.Kind, Items = job.ChangedItems, Rows = job.LoggedRows, Files = job.FilesWritten, Stores = job.CutGroups,
            Calls = job.D365Calls, Seconds = Math.Round((Now - SkuStore.ParseTime(job.Started)).TotalSeconds, 1), Error = error,
        });
        if (s.Log.Count > 30) s.Log.RemoveRange(30, s.Log.Count - 30);
        await SaveSyncStateAsync(root, s, ct);
    }

    /// <summary>For the portal's Data sync page.</summary>
    private async Task<object> MethodStatusAsync(string root, SkuBase? b, CancellationToken ct)
    {
        var m = await store.ReadAsync<SyncMethod>(SkuChangeLog.MethodPath(root), ct) ?? new SyncMethod();
        var s = await SyncStateAsync(root, ct);
        return new
        {
            rowVersions = m.RowVersions, by = m.By, at = m.At, usable = s.Usable, ready = (b?.RowVersionPoint ?? 0) > 0, message = s.Message, checkedUtc = s.CheckedUtc,
            pointMovedUtc = s.PointMovedUtc,
            log = s.Log.Select(r => new { at = r.At, kind = r.Kind, items = r.Items, rows = r.Rows, files = r.Files, stores = r.Stores, calls = r.Calls, seconds = r.Seconds, error = r.Error }),
        };
    }
}
