// The middleware builds the item snapshots (user, 1 Dec 2026: "D365FO stores none"; "first time
// full read, then incremental reads"; "no data loss and performance"; "without stressing D365FO").
//
//   full         every item, barcode, variant and unit (with conversions) of the company, read
//                once from D365FO a page at a time - the first time, every SKU_FULL_READ_DAYS
//                (default 7) and when asked. For one store: that store's items only.
//   incremental  only what changed since the last read, plus the item and barcode numbers (a
//                light read) so deleted ones leave the copy - nightly at SKU_READ_HOUR_UTC.
//   cut          each group of stores with the same assortments gets the rows of its items,
//                cut from the copy in the middleware - no D365FO work at all.
//   lists        the stores syncing by assortment and their assortments' lines, every 30
//                minutes; an assortment's lines are read again only when they changed.
//
// D365FO is asked one request at a time, never in parallel; when it throttles or is not
// reachable the read stops and carries on at the next tick from where it was. A snapshot is
// published only when complete; the previous one stays until then and its files 6 hours after.
// Nothing here is business data: D365FO stays the master, so a failed read loses nothing.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

public sealed class SkuBuildOptions
{
    public int ReadHourUtc { get; init; } = 21;
    public int FullReadDays { get; init; } = 7;
    public int PageSize { get; init; } = 5000;
    public int KeyPageSize { get; init; } = 50000;
    public long PartBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Groups cut in one pass over the copy (one bit each of a 64-bit mask).</summary>
    public int GroupsPerPass { get; init; } = 64;
    public TimeSpan ListsEvery { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How long files of a replaced snapshot stay, for handhelds part way through a download.</summary>
    public TimeSpan KeepReplaced { get; init; } = TimeSpan.FromHours(6);
    /// <summary>Requests sent to D365FO side by side. One at a time (user, 16 Dec 2026); more is faster and heavier on D365FO.</summary>
    public int ReadLanes { get; init; } = 1;
    /// <summary>SKU_ROW_VERSION=compare: row versions asked next to the modified dates, and what each misses noted (SkuBuilder.RowVersion.cs).</summary>
    public bool CompareRowVersions { get; init; }
    /// <summary>More changed items than this: a full read, which is lighter than reading them by number.</summary>
    public int MaxByNumber { get; init; } = 20_000;

    public static SkuBuildOptions FromSettings(Func<string, string?> setting) => new()
    {
        ReadHourUtc = int.TryParse(setting("SKU_READ_HOUR_UTC"), out var h) && h is >= 0 and < 24 ? h : 21,
        FullReadDays = int.TryParse(setting("SKU_FULL_READ_DAYS"), out var d) && d >= 0 ? d : 7,
        ReadLanes = int.TryParse(setting("SKU_READ_LANES"), out var l) && l is >= 1 and <= 8 ? l : 1,
        CompareRowVersions = string.Equals(setting("SKU_ROW_VERSION"), "compare", StringComparison.OrdinalIgnoreCase),
    };
}

/// <summary>A read in progress; kept after every step so it carries on after a stop.</summary>
public sealed class SkuJob
{
    /// <summary>
    /// The item list this company read is limited to - ["~HUB"], D365FO's one list of every Inventory
    /// hub store's items, each once - or empty: every item of the company.
    /// </summary>
    public List<string> Hub { get; set; } = [];
    /// <summary>The switched-on stores behind <see cref="Hub"/> ("CHDC,CHFT,..."): a change means a full read.</summary>
    public string HubStores { get; set; } = "";
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Store { get; set; } = "";
    public string By { get; set; } = "";
    public string Asked { get; set; } = "";
    public string Started { get; set; } = "";
    public string Finished { get; set; } = "";
    public string Step { get; set; } = "";
    public string Error { get; set; } = "";
    public int Failures { get; set; }
    public long Seq { get; set; }
    public int Index { get; set; }
    public int Page { get; set; }
    public string After { get; set; } = "";
    public string StartUtc { get; set; } = "";
    public string VariantAfter { get; set; } = "";
    public List<string> Pending { get; set; } = [];
    public List<string> Groups { get; set; } = [];
    public List<string> ChangedGroups { get; set; } = [];
    public List<SkuRead> Reads { get; set; } = [];
    public Dictionary<string, List<PartFile>> NewBase { get; set; } = [];
    public Dictionary<string, List<PartFile>> Cut { get; set; } = [];
    public Dictionary<string, long> Rows { get; set; } = [];
    public double D365Seconds { get; set; }
    public int D365Calls { get; set; }
    /// <summary>Row versions next to this read: blank (not asked yet), off, start or compare.</summary>
    public string RowVersion { get; set; } = "";
    public long RowVersionFrom { get; set; }
    public long RowVersionTo { get; set; }
    public string RowVersionDatabase { get; set; } = "";
    public string RowVersionScope { get; set; } = "";
    public double RowVersionSeconds { get; set; }
    public int RowVersionCalls { get; set; }
    /// <summary>A read by row version (SkuBuilder.Changes.cs): the changed items by number.</summary>
    public bool ByRowVersion { get; set; }
    /// <summary>A full read's safe point, taken before its first page.</summary>
    public long FullPoint { get; set; }
    public int ChangedItems { get; set; }
    public List<string> ChangedAreas { get; set; } = [];
    public int FilesWritten { get; set; }
    public int LoggedRows { get; set; }
    public int CutGroups { get; set; }
}

/// <summary>One feed to read: full, changed since, or after a key.</summary>
public sealed class SkuRead
{
    public string Feed { get; set; } = "";
    public string Since { get; set; } = "";
    public string After { get; set; } = "";
    public string Warehouse { get; set; } = "";
    public bool Keys { get; set; }
    /// <summary>The last key of this read's range (blank: to the end) - a big feed is read in ranges side by side.</summary>
    public string UpTo { get; set; } = "";
    /// <summary>Where this feed has got to: the key to read after, pages read, finished.</summary>
    public string Cursor { get; set; } = "";
    public int Page { get; set; }
    public bool Done { get; set; }
    public bool Started { get; set; }
    /// <summary>The lot of changed items asked for by number; null: the whole feed.</summary>
    public int? Lot { get; set; }
}

public sealed partial class SkuBuilder(ISkuD365 d365, SkuStore store, ILogger logger, Func<DateTimeOffset>? clock = null, SkuBuildOptions? options = null,
    SkuLookups? lookups = null)
{
    private readonly SkuBuildOptions _o = options ?? new SkuBuildOptions();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();
    private ISkuFiles Files => store.Files;

    private static string JobPath(string root) => $"{root}/job/state.json";
    private static string LastPath(string root) => $"{root}/job/last.json";
    private static string BasePath(string root) => $"{root}/base.json";
    private static string StoresPath(string root) => $"{root}/stores.json";
    private static string Work(string root, SkuJob job) => $"{root}/work/{job.Id}";

    /// <summary>The timer: queues what is due, then works on each company's reads for up to <paramref name="budget"/>.</summary>
    public async Task<int> RunAsync(string resource, TimeSpan budget, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var steps = 0;
        foreach (var company in await store.CompaniesAsync(resource, ct))
        {
            var root = SkuStore.Root(resource, company);
            // The small copies the lookups answer from (warehouses, vendors, return reasons, approved vendors): hourly.
            if (lookups is not null)
            {
                try { await lookups.RefreshMastersAsync(resource, company, false, ct); }
                catch (Exception e) when (e is ThrottledException or UnavailableException or HttpRequestException or InvalidOperationException)
                { logger.LogWarning("lookups {Company}: masters not read ({Error}) - kept as they were", company, e.Message); }
            }
            // One runner at a time per company: the timer, or the portal's Sync now.
            if (!await TryLockAsync(root, "timer", budget, ct)) continue;
            try
            {
                await ScheduleAsync(root, ct);
                await CheckChangesAsync(resource, root, company, ct);
                while (watch.Elapsed < budget && !ct.IsCancellationRequested)
                {
                    if (!await StepAsync(resource, root, company, ct)) break;
                    steps++;
                }
                if (Now.Minute < 5) await CleanupAsync(root, ct);
            }
            finally { await UnlockAsync(root, "timer", ct); }
        }
        return steps;
    }

    /// <summary>The nightly read (full the first time and every FullReadDays), and the store lists every 30 minutes.</summary>
    private async Task ScheduleAsync(string root, CancellationToken ct)
    {
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct);
        var today = Now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (b is not null && await store.ReadAsync<SkuSchedule>(SkuSchedule.PathOf(root), ct) is { } saved)
        {
            // A saved schedule: every SyncMinutes since the last read (or the last one queued), full every FullHours.
            var last = new[] { SkuStore.ParseTime(b.LastIncrementalUtc), SkuStore.ParseTime(b.LastFullUtc), SkuStore.ParseTime(b.ScheduledUtc) }.Max();
            // With a time of day (9 Dec 2026): at that time, every so many days.
            var fullDue = saved.FullHours > 0 && Now >= Hub.RunTimes.Next(Known(SkuStore.ParseTime(b.LastFullUtc)), TimeSpan.FromHours(saved.FullHours), saved.FullAt)
                && Now - SkuStore.ParseTime(b.ScheduledUtc) >= TimeSpan.FromMinutes(SkuSchedule.MinMinutes);
            var syncDue = saved.SyncMinutes > 0 && Now >= Hub.RunTimes.Next(Known(last), TimeSpan.FromMinutes(saved.SyncMinutes), saved.SyncAt);
            if (fullDue || syncDue)
            {
                await store.EnqueueAsync(root, fullDue ? "full" : "incremental", "", "schedule", Now, ct);
                b.ScheduledUtc = Now.ToString("o");
                await store.WriteAsync(BasePath(root), b, ct);
            }
        }
        else if (b is not null && Now.Hour >= _o.ReadHourUtc && b.Scheduled != today)
        {
            var full = _o.FullReadDays > 0 && Now - SkuStore.ParseTime(b.LastFullUtc) > TimeSpan.FromDays(_o.FullReadDays) - TimeSpan.FromHours(1);
            await store.EnqueueAsync(root, full ? "full" : "incremental", "", "nightly", Now, ct);
            b.Scheduled = today;
            await store.WriteAsync(BasePath(root), b, ct);
        }
        var s = await store.ReadAsync<SkuStores>(StoresPath(root), ct);
        if (b is not null && (s is null || Now - SkuStore.ParseTime(s.Checked) > _o.ListsEvery))
            await store.EnqueueAsync(root, "lists", "", "every 30 minutes", Now, ct);
    }

    // ---------- one step ----------

    /// <summary>One step of the current read (or starts the next one asked for). False: nothing to do now.</summary>
    public async Task<bool> StepAsync(string resource, string root, string company, CancellationToken ct)
    {
        var job = await store.ReadAsync<SkuJob>(JobPath(root), ct);
        // A read already finished or replaced (Sync now) whose state a runner part way through a step wrote
        // back (2 Dec 2026): dropped, and the read asked for starts.
        if (job is not null && await EndedAsync(root, job, ct))
        {
            await Files.DeleteAsync(JobPath(root), ct);
            job = null;
        }
        job ??= await NextAsync(root, ct);
        if (job is null) return false;
        try
        {
            var more = await RunStepAsync(resource, root, company, job, ct);
            if (job.Finished.Length > 0) return more; // finished: its state is gone
            job.Failures = 0;
            job.Error = "";
            return await SaveJobAsync(root, job, ct) && more;
        }
        catch (Exception e) when (e is ThrottledException or UnavailableException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // D365FO busy or away: not a failure - the read carries on next time from this step.
            logger.LogWarning("item read {Company} {Kind}: D365FO not answering ({Error}) - carries on later", company, job.Kind, e.Message);
            await SaveJobAsync(root, job, ct);
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            job.Failures++;
            job.Error = $"{job.Step}: {e.Message}";
            logger.LogError(e, "item read {Company} {Kind} step {Step} failed ({Failures})", company, job.Kind, job.Step, job.Failures);
            if (await EndedAsync(root, job, ct)) return false;
            if (job.Failures >= 3) await FinishAsync(root, job, $"{job.Step}: {e.Message}", ct);
            else await SaveJobAsync(root, job, ct);
            return false;
        }
    }

    /// <summary>Was this read finished (or replaced by Sync now) while a runner was part way through a step?</summary>
    private async Task<bool> EndedAsync(string root, SkuJob job, CancellationToken ct) =>
        (await store.ReadAsync<SkuJob>(LastPath(root), ct))?.Id == job.Id;

    /// <summary>The read's state saved - unless it ended meanwhile: then it stays ended (false).</summary>
    private async Task<bool> SaveJobAsync(string root, SkuJob job, CancellationToken ct)
    {
        if (await EndedAsync(root, job, ct)) return false;
        await store.WriteAsync(JobPath(root), job, ct);
        return true;
    }

    private async Task<SkuJob> NewJobAsync(string root, string kind, string forStore, string by, string asked, CancellationToken ct)
    {
        var last = await store.ReadAsync<SkuJob>(LastPath(root), ct);
        var id = Math.Max(Now.ToUnixTimeSeconds(), long.TryParse(last?.Id, out var l) ? l + 1 : 0);
        return new SkuJob
        {
            Id = id.ToString(CultureInfo.InvariantCulture), Kind = kind, Store = forStore, By = by, Asked = asked, Started = Now.ToString("o"), Step = "lists",
        };
    }

    private async Task<SkuJob?> NextAsync(string root, CancellationToken ct)
    {
        var asked = await Files.ListAsync($"{root}/queue/", ct);
        if (asked.Count == 0) return null;
        // A full read of the company first: it makes every other one unnecessary.
        var pick = asked.OrderByDescending(a => a.Path.Contains("/full-~all", StringComparison.Ordinal)).ThenBy(a => a.Written).First();
        var q = await store.ReadJsonAsync(pick.Path, ct);
        await Files.DeleteAsync(pick.Path, ct);
        if (q is null) return null;
        var job = await NewJobAsync(root, q["kind"]?.ToString() ?? "", q["store"]?.ToString() ?? "", q["by"]?.ToString() ?? "", q["asked"]?.ToString() ?? "", ct);
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct);
        // No copy yet: whatever was asked, the first read is a full one.
        if (b is null && job.Kind != "lists") { job.Kind = "full"; job.Store = ""; }
        if (b is null && job.Kind == "lists") return null;
        // The full read of the company covers the rest asked for meanwhile.
        if (job.Kind == "full" && job.Store.Length == 0)
            foreach (var other in await Files.ListAsync($"{root}/queue/", ct)) await Files.DeleteAsync(other.Path, ct);
        logger.LogInformation("item read {Root}: {Kind} {Store} started ({By})", root, job.Kind, job.Store.Length == 0 ? "all stores" : job.Store, job.By);
        await store.WriteAsync(JobPath(root), job, ct);
        return job;
    }

    private async Task<bool> RunStepAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        switch (job.Step)
        {
            case "lists": return await ListsStepAsync(resource, root, company, job, ct);
            case "scope": return await ScopeStepAsync(resource, root, company, job, ct);
            case "plan": return await PlanStepAsync(resource, company, job, ct);
            case "read": return await ReadStepAsync(resource, root, company, job, ct);
            case "merge": return await MergeStepAsync(root, job, ct);
            case "commit": return await CommitStepAsync(root, job, ct);
            case "index": return await IndexStepAsync(root, job, ct);
            case "cut": return await CutStepAsync(root, job, ct);
            default:
                await RowVersionCompareAsync(resource, root, company, job, ct);
                await FinishAsync(root, job, "", ct);
                return true;
        }
    }

    private long NextId(SkuJob job) => long.Parse(job.Id, CultureInfo.InvariantCulture) * 100_000 + ++job.Seq;

    private async Task<JsonObject> CallAsync(string resource, string company, SkuJob job, string feed, string after, string since, string warehouse, int pageSize, CancellationToken ct, string itemIds = "")
    {
        var watch = Stopwatch.StartNew();
        var request = new JsonObject
        {
            ["DataAreaId"] = company, ["Feed"] = feed, ["AfterKey"] = after, ["ChangedSinceUtc"] = since, ["PageSize"] = pageSize, ["Warehouse"] = warehouse,
        };
        if (itemIds.Length > 0) request["ItemIdsJson"] = itemIds;
        var a = await d365.CallAsync(resource, "getSkuPage", request, ct);
        lock (job)
        {
            job.D365Seconds += watch.Elapsed.TotalSeconds;
            job.D365Calls++;
        }
        if (!SkuStore.True(a["Success"]))
            throw new InvalidOperationException($"D365FO refused {feed}: {a["ErrorCode"]} {a["Message"]}");
        return a;
    }

    // ---------- lists: the stores and their assortments ----------

    private async Task<bool> ListsStepAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        var stores = await store.ReadAsync<SkuStores>(StoresPath(root), ct) ?? new SkuStores();
        if (job.Pending.Count == 0 && job.Index == 0)
        {
            // Light: the stores with their assortment IDs, and a signature of each assortment's lines.
            var map = new Dictionary<string, List<string>>();
            var after = "";
            string today = stores.Today;
            while (true)
            {
                var page = await CallAsync(resource, company, job, "STORES", after, "", "", 5000, ct);
                today = page["Message"]?.ToString() is { Length: 10 } t ? t : Now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                foreach (var row in JsonNode.Parse(page["RowsJson"]?.ToString() ?? "[]")!.AsArray().OfType<JsonArray>())
                    map[row[0]!.ToString().ToUpperInvariant()] = (row[1] as JsonArray ?? []).Select(x => x!.ToString().ToUpperInvariant()).ToList();
                after = page["NextKey"]?.ToString() ?? "";
                if (!SkuStore.True(page["HasMore"])) break;
            }
            var signatures = new Dictionary<string, string>();
            foreach (var row in JsonNode.Parse((await CallAsync(resource, company, job, "ASSORTMENTS", "", "", "", 0, ct))["RowsJson"]?.ToString() ?? "[]")!.AsArray().OfType<JsonArray>())
                signatures[row[0]!.ToString().ToUpperInvariant()] = row[1] + "/" + row[2];
            var used = map.Values.SelectMany(v => v).ToHashSet();
            job.Pending = used.Where(id => !stores.Read.TryGetValue(id, out var sig) || sig != signatures.GetValueOrDefault(id, "")
                    || (job.Kind == "full" && job.Store.Length == 0))
                .Order(StringComparer.Ordinal).ToList();
            foreach (var gone in stores.Read.Keys.Where(id => !used.Contains(id)).ToList())
            {
                stores.Read.Remove(gone);
                await Files.DeleteAsync(SkuStore.AssortPath(root, gone), ct);
            }
            stores.Stores = map;
            stores.Today = today;
            job.After = JsonSerializer.Serialize(signatures);
            job.Index = 1;
            await store.WriteAsync(StoresPath(root), stores, ct);
            return true;
        }
        if (job.Pending.Count > 0)
        {
            // One assortment's lines a step (50,000 lines a request).
            var id = job.Pending[0];
            var lines = new List<string[]>();
            var after = "";
            while (true)
            {
                var page = await CallAsync(resource, company, job, "ASSORTITEMS", after, "", id, _o.KeyPageSize, ct);
                foreach (var row in JsonNode.Parse(page["RowsJson"]?.ToString() ?? "[]")!.AsArray().OfType<JsonArray>())
                    lines.Add([row[0]!.ToString(), row[1]!.ToString(), row[2]!.ToString()]);
                after = page["NextKey"]?.ToString() ?? "";
                if (!SkuStore.True(page["HasMore"])) break;
            }
            await Files.PutAsync(SkuStore.AssortPath(root, id), SkuStore.Gzip(JsonSerializer.SerializeToUtf8Bytes(lines)), "application/gzip", ct);
            var signatures = JsonSerializer.Deserialize<Dictionary<string, string>>(job.After) ?? [];
            stores.Read[id] = signatures.GetValueOrDefault(id, "");
            await store.WriteAsync(StoresPath(root), stores, ct);
            job.Pending.RemoveAt(0);
            return true;
        }
        // Today's items of each group; a group whose items changed is cut again.
        var groups = stores.Stores.Values.Select(v => (Group: SkuStore.GroupOf(v), Ids: v)).Where(g => g.Group.Length > 0)
            .GroupBy(g => g.Group).ToDictionary(g => g.Key, g => g.First().Ids);
        var day = stores.Today;
        var newGroups = new Dictionary<string, int>();
        foreach (var (group, ids) in groups)
        {
            var items = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                var bytes = await Files.GetAsync(SkuStore.AssortPath(root, id), ct);
                if (bytes is null) continue;
                foreach (var l in JsonSerializer.Deserialize<List<string[]>>(SkuStore.Gunzip(bytes)) ?? [])
                    if (string.CompareOrdinal(l[1], day) <= 0 && string.CompareOrdinal(day, l[2]) <= 0) items.Add(l[0]);
            }
            var text = Encoding.UTF8.GetBytes(string.Join("\n", items));
            var path = SkuStore.ListPath(root, group);
            var old = await Files.GetAsync(path, ct);
            if (old is null || !SkuStore.Gunzip(old).AsSpan().SequenceEqual(text))
            {
                await Files.PutAsync(path, SkuStore.Gzip(text), "application/gzip", ct);
                store.Forget(root); // not the list kept in memory: the cut uses the new one
                job.ChangedGroups.Add(group);
            }
            newGroups[group] = items.Count;
        }
        foreach (var (path, _, _) in await Files.ListAsync($"{root}/lists/", ct))
            if (!groups.Keys.Any(g => path.EndsWith("/" + SkuStore.Safe(g) + ".txt.gz", StringComparison.Ordinal))) await Files.DeleteAsync(path, ct);
        stores.Groups = newGroups;
        stores.Checked = Now.ToString("o");
        await store.WriteAsync(StoresPath(root), stores, ct);
        job.After = "";
        job.Index = 0;
        job.Pending = [];
        // What comes next.
        if (job.Kind == "lists" || job.Kind == "cut")
        {
            job.Step = "cut";
            return await PrepareCutAsync(root, job, ct);
        }
        if (job.Kind == "full" && job.Store.Length > 0) { job.Step = "scope"; return true; }
        // Inventory hub (user, 2 Dec 2026): only the switched-on warehouses' items are read - one store
        // for each item list. A switched-on warehouse that gets every item needs the company's read.
        var hubBase = await store.ReadAsync<SkuBase>(BasePath(root), ct);
        (job.Hub, job.HubStores) = await HubScopeAsync(resource, company, job, ct);
        if (job.Kind == "incremental" && hubBase is not null && (!job.Hub.SequenceEqual(hubBase.Hub) || job.HubStores != hubBase.HubStores))
        {
            // The switched-on stores changed: their items are read in full.
            logger.LogInformation("item read {Root}: Inventory hub stores changed ({Old} -> {New}) - full read", root, hubBase.HubStores, job.HubStores);
            job.Kind = "full";
        }
        if (job.Kind == "incremental" && hubBase is not null && await PlanByRowVersionAsync(resource, root, company, job, hubBase, ct))
        {
            job.Step = "read";
            return true;
        }
        if (job.Hub.Count > 0 && job.Kind == "full")
        {
            job.Reads.Clear();
            foreach (var wh in job.Hub)
                foreach (var feed in SkuStore.Areas.Append("ITEMINFO").Append("BLOCKEDBARCODES"))
                    job.Reads.Add(new SkuRead { Feed = feed, Warehouse = wh });
            logger.LogInformation("item read {Root}: full read of the Inventory hub item list ({Stores})", root, job.HubStores);
            job.Step = "read";
            return true;
        }
        PlanReads(job, hubBase);
        job.Step = job.Reads.Count == 0 ? "plan" : "read";
        return true;
    }

    /// <summary>
    /// The Inventory hub's item list (user, 2 Dec 2026), made again by D365FO before every read
    /// (HUBSCOPE): the switched-on warehouses; every item when one of them is not a store, does not
    /// sync by assortment, or Assortment-wise data sync is off; otherwise the items of all their
    /// assortments, each item once - one read with that list as the filter, never once per store.
    /// ([], "") - every item - also when D365FO is older than the switch.
    /// </summary>
    private async Task<(List<string> Hub, string Stores)> HubScopeAsync(string resource, string company, SkuJob job, CancellationToken ct)
    {
        JsonObject page;
        try { page = await CallAsync(resource, company, job, "HUBSCOPE", "", "", "", 1, ct); }
        catch (InvalidOperationException) { return ([], ""); }
        var scope = page["Scope"]?.ToString() ?? "";
        if (scope.Length == 0) return ([], "");
        var row = (JsonNode.Parse(page["RowsJson"]?.ToString() ?? "[]") as JsonArray ?? []).OfType<JsonArray>().FirstOrDefault();
        logger.LogInformation("item read {Company}: Inventory hub list {Scope} - {Items} items for {Stores}", company, scope, row?[1]?.ToString(), row?[2]?.ToString());
        return ([scope], row?[2]?.ToString() ?? "");
    }

    /// <summary>A full read of one store: D365FO refreshes its item list, then its own items are read.</summary>
    private async Task<bool> ScopeStepAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        var a = await CallAsync(resource, company, job, "SCOPEREFRESH", "", "", job.Store, 1, ct);
        if ((a["Scope"]?.ToString() ?? "").Length == 0)
        {
            // An all-items store: its full read is the company's.
            logger.LogInformation("item read {Root}: {Store} gets every item - full read of the company", root, job.Store);
            job.Store = "";
        }
        PlanReads(job, await store.ReadAsync<SkuBase>(BasePath(root), ct));
        job.Step = job.Reads.Count == 0 ? "plan" : "read";
        return true;
    }

    private void PlanReads(SkuJob job, SkuBase? b)
    {
        job.Reads.Clear();
        if (job.Kind == "full" || b is null)
        {
            if (job.Kind != "full") job.Kind = "full";
            // The company's full read is planned in ranges first (PlanStepAsync); one store's is small.
            if (job.Store.Length == 0) return;
            foreach (var feed in SkuStore.Areas) job.Reads.Add(new SkuRead { Feed = feed, Warehouse = job.Store });
            return;
        }
        // Since the last read, with 10 minutes' overlap: a change saved while it ran is read again, never missed.
        var since = SkuStore.D365Time(SkuStore.ParseTime(b.BuiltAtUtc).AddMinutes(-10));
        if (job.Hub.Count > 0)
        {
            // Inventory hub: the switched-on stores' changes only.
            foreach (var wh in job.Hub)
            {
                foreach (var feed in new[] { "ITEMS", "CATEGORIES", "BARCODES", "UNITS", "ITEMINFO" })
                    job.Reads.Add(new SkuRead { Feed = feed, Since = since, Warehouse = wh });
                job.Reads.Add(new SkuRead { Feed = "VARIANTS", After = b.VariantAfter, Warehouse = wh });
            }
            // The keys of the hub's items only, not the company's (2 Dec 2026): light on D365FO.
            var keysOf = job.Hub.Count == 1 ? job.Hub[0] : "";
            job.Reads.Add(new SkuRead { Feed = "ITEMKEYS", Keys = true, Warehouse = keysOf });
            job.Reads.Add(new SkuRead { Feed = "BARCODEKEYS", Keys = true, Warehouse = keysOf });
            return;
        }
        job.Reads.Add(new SkuRead { Feed = "ITEMS", Since = since });
        job.Reads.Add(new SkuRead { Feed = "CATEGORIES", Since = since });
        job.Reads.Add(new SkuRead { Feed = "BARCODES", Since = since });
        job.Reads.Add(new SkuRead { Feed = "VARIANTS", After = b.VariantAfter });
        job.Reads.Add(new SkuRead { Feed = "UNITS", Since = since });
        job.Reads.Add(new SkuRead { Feed = "ITEMKEYS", Keys = true });
        job.Reads.Add(new SkuRead { Feed = "BARCODEKEYS", Keys = true });
        // The lookups' item details: changes - or all of them, the first time (a copy from before phase 2).
        var hasInfo = b.Parts.ContainsKey("ITEMINFO");
        job.Reads.Add(new SkuRead { Feed = "ITEMINFO", Since = hasInfo ? since : "" });
        if (!hasInfo) job.Reads.Add(new SkuRead { Feed = "BLOCKEDBARCODES" });
    }

    // ---------- read: a page a step, kept in work/ ----------

    /// <summary>
    /// A full read of the company, planned so that ReadLanes requests are busy for the whole read (1 Dec
    /// 2026: the slowest feed alone took 37 minutes): items and units split into ranges of equal size by
    /// the item numbers (a light key read), barcodes by their key span. Each range is one read.
    /// </summary>
    private async Task<bool> PlanStepAsync(string resource, string company, SkuJob job, CancellationToken ct)
    {
        var parts = Math.Max(1, _o.ReadLanes);
        var items = new List<string>();
        var after = "";
        while (true)
        {
            var page = await CallAsync(resource, company, job, "ITEMKEYS", after, "", "", _o.KeyPageSize, ct);
            foreach (var k in JsonNode.Parse(page["RowsJson"]?.ToString() ?? "[]")!.AsArray()) items.Add(k!.ToString());
            after = page["NextKey"]?.ToString() ?? "";
            if (!SkuStore.True(page["HasMore"])) break;
        }
        var span = JsonNode.Parse((await CallAsync(resource, company, job, "BARCODERANGE", "", "", "", 1, ct))["RowsJson"]?.ToString() ?? "[]")!.AsArray();
        long low = span.Count > 0 ? SkuStore.Long(span[0]![0]) ?? 0 : 0, high = span.Count > 0 ? SkuStore.Long(span[0]![1]) ?? 0 : 0;
        if (items.Count < parts * 100) parts = 1; // a small company: not worth splitting
        var itemCuts = Enumerable.Range(1, parts - 1).Select(i => items[items.Count * i / parts - 1]).ToList();
        var barcodeCuts = high > low ? Enumerable.Range(1, parts - 1).Select(i => (low - 1 + (high - low + 1) * i / parts).ToString(CultureInfo.InvariantCulture)).ToList() : [];
        static string Edge(List<string> cuts, int i, bool start) => start ? (i == 0 ? "" : cuts[i - 1]) : (i == cuts.Count ? "" : cuts[i]);
        job.Reads.Clear();
        for (var i = 0; i < parts; i++)
        {
            job.Reads.Add(new SkuRead { Feed = "ITEMS", After = Edge(itemCuts, i, true), UpTo = Edge(itemCuts, i, false) });
            if (i <= barcodeCuts.Count) job.Reads.Add(new SkuRead { Feed = "BARCODES", After = Edge(barcodeCuts, i, true), UpTo = Edge(barcodeCuts, i, false) });
            job.Reads.Add(new SkuRead { Feed = "UNITS", After = Edge(itemCuts, i, true), UpTo = Edge(itemCuts, i, false) });
            job.Reads.Add(new SkuRead { Feed = "ITEMINFO", After = Edge(itemCuts, i, true), UpTo = Edge(itemCuts, i, false) });
        }
        job.Reads.Add(new SkuRead { Feed = "VARIANTS" });
        job.Reads.Add(new SkuRead { Feed = "BLOCKEDBARCODES" });
        logger.LogInformation("item read: full read planned - {Items} items in {Parts} ranges, {Reads} reads, {Lanes} at a time", items.Count, parts, job.Reads.Count, _o.ReadLanes);
        job.Step = "read";
        return true;
    }

    private async Task<bool> ReadStepAsync(string resource, string root, string company, SkuJob job, CancellationToken ct)
    {
        // A read saved by the earlier one-feed-at-a-time version: its finished feeds and position carried over.
        if (job.Index > 0 && !job.Reads.Any(r => r.Started || r.Done))
        {
            for (var i = 0; i < Math.Min(job.Index, job.Reads.Count); i++) job.Reads[i].Done = true;
            if (job.Index < job.Reads.Count) { var cur = job.Reads[job.Index]; cur.Started = true; cur.Page = job.Page; cur.Cursor = job.After; }
        }
        var open = job.Reads.Where(r => !r.Done).Take(_o.ReadLanes).ToList();
        if (open.Count == 0)
        {
            job.Step = "merge";
            job.Index = 0;
            job.Page = 0;
            job.After = "";
            return true;
        }
        // Before anything is read: a change after this point is in the next stretch.
        await RowVersionStartAsync(resource, root, company, job, ct);
        await FullReadPointAsync(resource, root, company, job, ct);
        // The first page of each feed starts the clock only when nothing has been read yet: changes after the
        // earliest start are read next time.
        var first = job.StartUtc.Length == 0;
        var results = await Task.WhenAll(open.Select(async r =>
        {
            try { return (Read: r, Page: await ReadPageAsync(resource, root, company, job, r, ct), Error: (Exception?)null); }
            catch (Exception e) when (e is not OperationCanceledException) { return (Read: r, Page: (JsonObject?)null, Error: e); }
        }));
        foreach (var (r, page, _) in results)
        {
            if (page is null) continue;
            if (first)
            {
                var at = page["ServerUtc"]?.ToString() ?? SkuStore.D365Time(Now);
                if (job.StartUtc.Length == 0 || string.CompareOrdinal(at, job.StartUtc) < 0) job.StartUtc = at;
            }
            job.Rows[r.Feed] = job.Rows.GetValueOrDefault(r.Feed) + (SkuStore.Long(page["RowCount"]) ?? 0);
            var next = page["NextKey"]?.ToString() ?? "";
            if (next.Length > 0) r.Cursor = next;
            if (r.Feed == "VARIANTS" && next.Length > 0 && next != "0" && (r.Lot is null || SkuStore.Long(next) > (SkuStore.Long(job.VariantAfter) ?? 0))) job.VariantAfter = next;
            r.Page++;
            if (!SkuStore.True(page["HasMore"])) r.Done = true;
        }
        // Pages read are kept; a failure (throttled, D365FO away) is raised after, so the step carries on later from here.
        if (results.FirstOrDefault(x => x.Error is not null).Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return true;
    }

    /// <summary>One page of one feed, saved in work/ before the cursor moves (so a page is never lost or read twice into the copy).</summary>
    private async Task<JsonObject> ReadPageAsync(string resource, string root, string company, SkuJob job, SkuRead r, CancellationToken ct)
    {
        if (!r.Started) { r.Cursor = r.After; r.Started = true; }
        var key = r.UpTo.Length > 0 ? r.Cursor + ".." + r.UpTo : r.Cursor;
        var page = await CallAsync(resource, company, job, r.Feed, key, r.Since, r.Warehouse, r.Keys ? _o.KeyPageSize : _o.PageSize, ct,
            r.Lot is { } lot ? Encoding.UTF8.GetString(await Files.GetAsync(LotPath(root, job, lot), ct) ?? throw new InvalidOperationException("The changed items to read are missing.")) : "");
        var rows = page["RowsJson"]?.ToString() ?? "[]";
        // Named by the read's place in the plan, then the page: a feed's ranges are merged in key order.
        if (rows.Length > 2)
            await Files.PutAsync($"{Work(root, job)}/{r.Feed}/{job.Reads.IndexOf(r):D3}-{r.Page:D6}.json", Encoding.UTF8.GetBytes(rows), "application/json", ct);
        return page;
    }

    private async Task ForEachReadRowAsync(string root, SkuJob job, string feed, Action<JsonElement> each, CancellationToken ct)
    {
        foreach (var (path, _, _) in (await Files.ListAsync($"{Work(root, job)}/{feed}/", ct)).OrderBy(p => p.Path, StringComparer.Ordinal))
        {
            var bytes = await Files.GetAsync(path, ct) ?? throw new InvalidOperationException($"A read page is missing: {path}");
            using var doc = JsonDocument.Parse(bytes);
            foreach (var row in doc.RootElement.EnumerateArray()) each(row);
        }
    }

    private static string Col(JsonElement row, int i) =>
        row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > i ? (row[i].ValueKind == JsonValueKind.String ? row[i].GetString() ?? "" : row[i].GetRawText()) : "";

    private static bool Flag(JsonElement row, int i) => Col(row, i) is "1" or "true";

    /// <summary>The item column: BARCODES rows are [barcode, item, ...], the others [item, ...].</summary>
    private static int ItemColumn(string area) => area is "BARCODES" or "BLOCKED" ? 1 : 0;

    /// <summary>The row's key in the copy: item (ITEMS, UNITS), barcode (as the handheld keys it), the whole row (VARIANTS).</summary>
    private static ulong RowKey(string area, JsonElement row) => area == "VARIANTS" ? SkuStore.Key(row.GetRawText()) : SkuStore.Key(Col(row, 0));

    // ---------- merge: the read into a new copy, one area a step ----------

    private async Task<bool> MergeStepAsync(string root, SkuJob job, CancellationToken ct)
    {
        if (job.Index >= SkuStore.CopyAreas.Length)
        {
            job.Step = "commit";
            return true;
        }
        var area = SkuStore.CopyAreas[job.Index];
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct);
        if (job.ByRowVersion)
        {
            await MergeItemsAsync(root, job, area, b ?? throw new InvalidOperationException("No copy of the items to change."), ct);
            job.Index++;
            return true;
        }
        using var writer = new PartWriter(Files, root, area, () => NextId(job), _o.PartBytes);
        var watch = Stopwatch.StartNew();
        var lookupArea = area is "ITEMINFO" or "BLOCKED";
        var readFeed = area == "BLOCKED" ? "BLOCKEDBARCODES" : area;
        if (lookupArea && job.Kind == "full" && job.Store.Length > 0)
        {
            // One store's full read does not read the lookups' areas: the copy keeps them as they are.
            job.NewBase[area] = b?.Parts.GetValueOrDefault(area) ?? [];
            job.Index++;
            return true;
        }
        if ((job.Kind == "full" && job.Store.Length == 0) || (lookupArea && b?.Parts.ContainsKey(area) != true))
        {
            // A full read, or the lookups' first read of an area: what was read is the area - once per row
            // when several Inventory hub stores were read (their items overlap).
            var once = job.Hub.Count > 1 ? new HashSet<ulong>() : null;
            await ForEachReadRowAsync(root, job, readFeed, row => { if (once is null || once.Add(RowKey(area, row))) writer.Add(row.GetRawText()); }, ct);
            await writer.DrainAsync(ct);
        }
        else if (job.Kind == "full")
        {
            // One store's full read: its items' rows in the copy are replaced by what was read.
            var items = await StoreItemsAsync(root, job.Store, ct);
            var col = ItemColumn(area);
            foreach (var part in b?.Parts.GetValueOrDefault(area) ?? [])
            {
                await store.ForEachRowAsync(root, part, row => { if (!items.Contains(SkuStore.Key(Col(row, col)))) writer.Add(row.GetRawText()); }, ct);
                await writer.DrainAsync(ct);
            }
            await ForEachReadRowAsync(root, job, area, row => writer.Add(row.GetRawText()), ct);
        }
        else
        {
            await MergeChangesAsync(root, job, area, b!, writer, ct);
        }
        job.NewBase[area] = await writer.FinishAsync(ct);
        logger.LogInformation("item read {Root}: {Area} {Rows} rows in {Seconds:0.0} s", root, area, writer.Rows, watch.Elapsed.TotalSeconds);
        job.Index++;
        return true;
    }

    /// <summary>
    /// The copy with the changes: a changed row replaces the old one; an item no longer active or a
    /// barcode now blocked leaves (as a full read would leave it out); an item or barcode D365FO no
    /// longer has leaves, with its barcodes, variants and units.
    /// </summary>
    private async Task MergeChangesAsync(string root, SkuJob job, string area, SkuBase b, PartWriter writer, CancellationToken ct)
    {
        var changes = new Dictionary<ulong, string?>();
        // BLOCKED follows the barcode changes: a barcode blocked now is in it, one unblocked leaves it.
        await ForEachReadRowAsync(root, job, area == "BLOCKED" ? "BARCODES" : area, row =>
        {
            var drop = area switch { "ITEMS" => !Flag(row, 8), "BARCODES" => Flag(row, 8), "BLOCKED" => !Flag(row, 8), _ => false };
            changes[RowKey(area, row)] = drop ? null : row.GetRawText();
        }, ct);
        var categories = new Dictionary<ulong, string>();
        if (area == "ITEMS")
            await ForEachReadRowAsync(root, job, "CATEGORIES", row => categories[SkuStore.Key(Col(row, 0))] = Col(row, 1), ct);
        // What D365FO still has (light key reads), and the items that left - kept for the later areas.
        HashSet<ulong>? keys = null;
        if (area is "ITEMS" or "BARCODES")
        {
            keys = [];
            await ForEachReadRowAsync(root, job, area == "ITEMS" ? "ITEMKEYS" : "BARCODEKEYS", row => keys.Add(SkuStore.Key(Col(row, 0).Length > 0 ? Col(row, 0) : row.ToString())), ct);
            // A key read that came back empty is not trusted to remove everything.
            if (keys.Count == 0) keys = null;
        }
        var removedPath = $"{Work(root, job)}/removed-items.txt";
        var removed = new HashSet<ulong>();
        if (area != "ITEMS" && await Files.GetAsync(removedPath, ct) is { } rb)
            foreach (var l in Encoding.UTF8.GetString(rb).Split('\n')) if (ulong.TryParse(l, out var k)) removed.Add(k);
        var removedNow = new List<ulong>();
        var seen = new HashSet<ulong>();
        var col = ItemColumn(area);

        // Only a row whose category moved is parsed again; every other row is copied as it is.
        string Fix(ulong item, string raw)
        {
            if (area != "ITEMS" || !categories.TryGetValue(item, out var c)) return raw;
            var row = JsonNode.Parse(raw)!.AsArray();
            if (row.Count > 9) row[9] = c;
            return row.ToJsonString();
        }

        foreach (var part in b.Parts.GetValueOrDefault(area) ?? [])
        {
            await store.ForEachRowAsync(root, part, row =>
            {
                var key = RowKey(area, row);
                var item = SkuStore.Key(Col(row, col));
                // Item details stay for every item D365FO answers about (a service item is not in ITEMKEYS).
                if (area != "ITEMINFO" && removed.Contains(item)) return;
                if (area == "ITEMS" && keys is not null && !keys.Contains(key)) { removedNow.Add(key); return; }
                if (area == "BARCODES" && keys is not null && !keys.Contains(key)) return;
                if (changes.TryGetValue(key, out var changed))
                {
                    seen.Add(key);
                    if (changed is not null) writer.Add(Fix(item, changed));
                    return;
                }
                writer.Add(Fix(item, row.GetRawText()));
            }, ct);
            await writer.DrainAsync(ct);
        }
        foreach (var (key, raw) in changes)
            if (!seen.Contains(key) && raw is not null) writer.Add(Fix(area == "ITEMS" ? key : 0, raw));
        if (area == "ITEMS")
            await Files.PutAsync(removedPath, Encoding.UTF8.GetBytes(string.Join("\n", removedNow)), "text/plain", ct);
    }

    private async Task<HashSet<ulong>> StoreItemsAsync(string root, string warehouse, CancellationToken ct)
    {
        var scope = await store.ScopeAsync(root, warehouse, ct);
        if (scope is not { Group.Length: > 0 } s) return [];
        return await store.ListAsync(root, s.Group, Now, ct) ?? [];
    }

    // ---------- commit: the new copy is published ----------

    private async Task<bool> CommitStepAsync(string root, SkuJob job, CancellationToken ct)
    {
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct) ?? new SkuBase();
        if (job.ByRowVersion)
        {
            await CommitChangesAsync(root, job, b, ct);
            job.NewBase.Clear();
            job.Step = "index";
            return true;
        }
        var companyRead = job.Store.Length == 0 || job.Kind == "incremental";
        MarkAfterOtherRead(b, job);
        b.Parts = SkuStore.CopyAreas.ToDictionary(a => a, a => job.NewBase.GetValueOrDefault(a) ?? []);
        if (companyRead) b.BuiltAtUtc = job.StartUtc;
        if (job.Kind == "full" && job.Store.Length == 0) b.LastFullUtc = Now.ToString("o");
        if (companyRead) { b.Hub = job.Hub; b.HubStores = job.HubStores; }
        if (job.Kind == "incremental") b.LastIncrementalUtc = Now.ToString("o");
        if (job.VariantAfter.Length > 0) b.VariantAfter = job.VariantAfter;
        await WriteManifestAsync(root, "", b.BuiltAtUtc, SkuStore.Areas.SelectMany(a => b.Parts[a]), ct);
        await store.WriteAsync(BasePath(root), b, ct);
        job.NewBase.Clear();
        job.Step = "index";
        return true;
    }

    /// <summary>The lookups' index (phase 2) from the new copy, then the store snapshots.</summary>
    private async Task<bool> IndexStepAsync(string root, SkuJob job, CancellationToken ct)
    {
        if (lookups is not null && await store.ReadAsync<SkuBase>(BasePath(root), ct) is { } b)
        {
            var watch = Stopwatch.StartNew();
            if (!job.ByRowVersion || !await lookups.IndexedAsync(root, ct)) await lookups.BuildIndexAsync(root, b, ct);
            else if (job.ChangedAreas.Count > 0) await IndexChangesAsync(root, job, b, ct);
            logger.LogInformation("item read {Root}: lookup index built in {Seconds:0} s", root, watch.Elapsed.TotalSeconds);
        }
        job.Step = "cut";
        await PrepareCutAsync(root, job, ct);
        return true;
    }

    private async Task WriteManifestAsync(string root, string group, string builtAtUtc, IEnumerable<PartFile> parts, CancellationToken ct) =>
        await store.WriteJsonAsync(SkuStore.ManifestPath(root, group), new JsonObject
        {
            ["company"] = root.Split('/')[^1].ToUpperInvariant(), ["group"] = group, ["built"] = Now.ToString("o"),
            ["answer"] = SkuStore.ManifestAnswer(builtAtUtc, parts),
        }, ct);

    // ---------- cut: each group's rows from the copy ----------

    /// <summary>Which groups this read cuts: all of them after a company read, a store's own, or those whose items changed.</summary>
    private async Task<bool> PrepareCutAsync(string root, SkuJob job, CancellationToken ct)
    {
        var stores = await store.ReadAsync<SkuStores>(StoresPath(root), ct) ?? new SkuStores();
        var live = stores.Groups.Where(g => g.Value > 0).Select(g => g.Key).ToHashSet();
        List<string> groups;
        if (job.Store.Length > 0)
            groups = await store.ScopeAsync(root, job.Store, ct) is { Group.Length: > 0 } s ? [s.Group] : [];
        else if (job.Kind == "lists")
            groups = job.ChangedGroups.Where(live.Contains).ToList();
        else if (job.ByRowVersion)
            groups = await AffectedGroupsAsync(root, job, live, ct);
        else
            groups = live.ToList();
        // Groups gone (no store has those assortments any more, or no items today): not offered.
        if (job.Store.Length == 0)
            foreach (var (path, _, _) in await Files.ListAsync($"{root}/manifest/", ct))
                if (path.Contains("/as-", StringComparison.Ordinal) && !live.Any(g => path.EndsWith("/as-" + SkuStore.Safe(g) + ".json", StringComparison.Ordinal)))
                    await Files.DeleteAsync(path, ct);
        job.Groups = groups.Distinct().Order(StringComparer.Ordinal).ToList();
        job.CutGroups = job.Groups.Count;
        job.Index = 0;
        job.Page = 0;
        job.Cut.Clear();
        if (job.Groups.Count == 0) job.Step = "done";
        return true;
    }

    /// <summary>One area for up to 64 groups in one pass over the copy; their snapshots are published after UNITS.</summary>
    private async Task<bool> CutStepAsync(string root, SkuJob job, CancellationToken ct)
    {
        var batch = job.Groups.Skip(job.Index * _o.GroupsPerPass).Take(_o.GroupsPerPass).ToList();
        if (batch.Count == 0)
        {
            job.Step = "done";
            return true;
        }
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct) ?? throw new InvalidOperationException("No copy of the items to cut from.");
        var area = SkuStore.Areas[job.Page];
        var masks = new Dictionary<ulong, ulong>();
        for (var g = 0; g < batch.Count; g++)
            foreach (var item in await store.ListAsync(root, batch[g], Now, ct) ?? [])
                masks[item] = masks.GetValueOrDefault(item) | (1UL << g);
        var writers = batch.Select(_ => new PartWriter(Files, root, area, () => NextId(job), _o.PartBytes)).ToList();
        try
        {
            var col = ItemColumn(area);
            foreach (var part in b.Parts.GetValueOrDefault(area) ?? [])
            {
                await store.ForEachRowAsync(root, part, row =>
                {
                    if (!masks.TryGetValue(SkuStore.Key(Col(row, col)), out var mask)) return;
                    var raw = row.GetRawText();
                    for (var g = 0; mask != 0; g++, mask >>= 1)
                        if ((mask & 1) != 0) writers[g].Add(raw);
                }, ct);
                foreach (var w in writers) await w.DrainAsync(ct);
            }
            for (var g = 0; g < batch.Count; g++)
                job.Cut[batch[g] + "|" + area] = await writers[g].FinishAsync(ct);
        }
        finally
        {
            foreach (var w in writers) w.Dispose();
        }
        job.Page++;
        if (job.Page >= SkuStore.Areas.Length)
        {
            foreach (var group in batch)
                await WriteManifestAsync(root, group, b.BuiltAtUtc, SkuStore.Areas.SelectMany(a => job.Cut.GetValueOrDefault(group + "|" + a) ?? []), ct);
            job.Cut.Clear();
            job.Page = 0;
            job.Index++;
        }
        return true;
    }

    // ---------- done ----------

    private async Task FinishAsync(string root, SkuJob job, string error, CancellationToken ct)
    {
        job.Finished = Now.ToString("o");
        job.Error = error;
        job.Step = error.Length == 0 ? "done" : "failed";
        job.Reads.Clear();
        job.NewBase.Clear();
        job.Cut.Clear();
        job.Pending.Clear();
        await store.WriteAsync(LastPath(root), job, ct);
        if (job.ByRowVersion) await NoteChangesAsync(root, job, error, ct);
        // The checks every 5 minutes have their own list (above); the history keeps the full and scheduled reads.
        if (job.Kind is not ("lists" or "changes"))
            await store.WriteAsync($"{root}/job/history/{job.Id}.json", job, ct);
        foreach (var (path, _, _) in await Files.ListAsync(Work(root, job) + "/", ct)) await Files.DeleteAsync(path, ct);
        await Files.DeleteAsync(JobPath(root), ct);
        if (error.Length == 0)
            logger.LogInformation("item read {Root}: {Kind} {Store} done - {Calls} D365FO calls, {Seconds:0} s in D365FO", root, job.Kind,
                job.Store.Length == 0 ? "all stores" : job.Store, job.D365Calls, job.D365Seconds);
        else
            logger.LogError("item read {Root}: {Kind} failed - {Error}. The snapshots before it stay.", root, job.Kind, error);
    }

    // ---------- clean-up (hourly) ----------

    /// <summary>
    /// Files no snapshot or read names any more are noted, and removed 6 hours later (a handheld
    /// part way through a download finishes it); pages older than a day; reads' leftovers.
    /// </summary>
    public async Task CleanupAsync(string root, CancellationToken ct)
    {
        var named = new HashSet<long>();
        if (await store.ReadAsync<SkuBase>(BasePath(root), ct) is { } b)
            foreach (var p in b.Parts.Values.SelectMany(x => x)) named.Add(p.Id);
        foreach (var (path, _, _) in await Files.ListAsync($"{root}/manifest/", ct))
            foreach (var p in SkuStore.FilesOf((await store.ReadJsonAsync(path, ct))?["answer"] as JsonObject)) named.Add(p.Id);
        var job = await store.ReadAsync<SkuJob>(JobPath(root), ct);
        var jobBase = job is null ? -1 : long.Parse(job.Id, CultureInfo.InvariantCulture) * 100_000;
        var noted = await store.ReadAsync<Dictionary<string, string>>($"{root}/replaced.json", ct) ?? [];
        var keep = new Dictionary<string, string>();
        foreach (var (path, written, _) in await Files.ListAsync($"{root}/parts/", ct))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!long.TryParse(name, out var id) || named.Contains(id)) continue;
            if (jobBase > 0 && id > jobBase && id < jobBase + 100_000) continue; // the running read's
            var since = noted.TryGetValue(name, out var t) ? SkuStore.ParseTime(t) : Now;
            if (Now - since >= _o.KeepReplaced && Now - written >= _o.KeepReplaced) await Files.DeleteAsync(path, ct);
            else keep[name] = since.ToString("o");
        }
        await store.WriteAsync($"{root}/replaced.json", keep, ct);
        await SkuChangeLog.PruneAsync(store, root, BasePath(root), Now, ct);
        foreach (var (path, written, _) in await Files.ListAsync($"{root}/pages/", ct))
            if (Now - written > TimeSpan.FromDays(1)) await Files.DeleteAsync(path, ct);
        foreach (var (path, written, _) in await Files.ListAsync($"{root}/work/", ct))
            if ((job is null || !path.StartsWith(Work(root, job) + "/", StringComparison.Ordinal)) && Now - written > TimeSpan.FromDays(1)) await Files.DeleteAsync(path, ct);
        var history = (await Files.ListAsync($"{root}/job/history/", ct)).OrderByDescending(h => h.Path, StringComparer.Ordinal).Skip(30);
        foreach (var (path, _, _) in history) await Files.DeleteAsync(path, ct);
    }

    // ---------- the portal ----------

    /// <summary>The portal's Item sync page: the copy, the snapshots, the stores, the read running and the last ones.</summary>
    /// <summary>The portal's Data sync page: one line per kind of data (items, variants, barcodes, units, categories, ...) with its row count.</summary>
    public sealed record DataLine(string Area, long Rows, int Files, long Bytes);

    private static readonly string[] AreaOrder = ["ITEMS", "VARIANTS", "BARCODES", "UNITS", "CATEGORIES"];

    public static IReadOnlyList<DataLine> Lines(IEnumerable<PartFile> parts) =>
        parts.GroupBy(p => p.Area, StringComparer.OrdinalIgnoreCase)
            .Select(g => new DataLine(g.Key.ToUpperInvariant(), g.Sum(p => p.Rows), g.Count(), g.Sum(p => p.Bytes)))
            .OrderBy(l => Array.IndexOf(AreaOrder, l.Area) is var i && i >= 0 ? i : AreaOrder.Length).ThenBy(l => l.Area, StringComparer.Ordinal)
            .ToList();

    /// <summary>Saves the company's item read schedule; answers the problem when out of range.</summary>
    public async Task<string?> SaveScheduleAsync(string resource, string company, SkuSchedule schedule, CancellationToken ct)
    {
        if (schedule.Problem() is { } problem) return problem;
        await store.WriteAsync(SkuSchedule.PathOf(SkuStore.Root(resource, company)), schedule, ct);
        return null;
    }

    /// <summary>Never run (MinValue) as null, for RunTimes.</summary>
    private static DateTimeOffset? Known(DateTimeOffset t) => t == DateTimeOffset.MinValue ? null : t;

    /// <summary>When the next read and the next full read are due (empty: off).</summary>
    private object NextReads(SkuBase? b, SkuSchedule? saved)
    {
        if (b is null) return new { sync = "", full = "" };
        static string O(DateTimeOffset t) => t.ToString("o");
        var lastFull = SkuStore.ParseTime(b.LastFullUtc);
        if (saved is null)
        {
            var at = new DateTimeOffset(Now.UtcDateTime.Date.AddHours(_o.ReadHourUtc), TimeSpan.Zero);
            if (at <= Now) at = at.AddDays(1);
            return new { sync = O(at), full = _o.FullReadDays > 0 && lastFull > DateTimeOffset.MinValue ? O(lastFull.AddDays(_o.FullReadDays)) : "" };
        }
        var last = new[] { SkuStore.ParseTime(b.LastIncrementalUtc), lastFull }.Max();
        return new
        {
            sync = saved.SyncMinutes > 0 && last > DateTimeOffset.MinValue ? O(Hub.RunTimes.Next(last, TimeSpan.FromMinutes(saved.SyncMinutes), saved.SyncAt)!.Value) : "",
            full = saved.FullHours > 0 && lastFull > DateTimeOffset.MinValue ? O(Hub.RunTimes.Next(lastFull, TimeSpan.FromHours(saved.FullHours), saved.FullAt)!.Value) : "",
        };
    }

    public async Task<object> StatusAsync(string resource, string company, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        // Every file read at once (6 Dec 2026: about 20 small reads one after the other made the Data sync page wait).
        var readBase = store.ReadAsync<SkuBase>(BasePath(root), ct);
        var readStores = store.ReadAsync<SkuStores>(StoresPath(root), ct);
        var readJob = store.ReadAsync<SkuJob>(JobPath(root), ct);
        // The small copies read hourly with the item reads (SkuLookups.RefreshMastersAsync): when, and how many vendors.
        var readMasters = store.ReadJsonAsync($"{root}/lookup/masters.json", ct);
        var readSaved = store.ReadAsync<SkuSchedule>(SkuSchedule.PathOf(root), ct);
        var readQueued = Task.Run(async () =>
        {
            var files = await Files.ListAsync($"{root}/queue/", ct);
            return (await Task.WhenAll(files.Select(f => store.ReadJsonAsync(f.Path, ct)))).OfType<JsonNode>()
                .Select(q => (object)new { kind = q["kind"]?.ToString(), store = q["store"]?.ToString(), by = q["by"]?.ToString(), asked = q["asked"]?.ToString() }).ToList();
        }, ct);
        var readHistory = Task.Run(async () =>
        {
            var files = (await Files.ListAsync($"{root}/job/history/", ct)).OrderByDescending(h => h.Path, StringComparer.Ordinal).Take(10);
            return (await Task.WhenAll(files.Select(f => store.ReadAsync<SkuJob>(f.Path, ct)))).OfType<SkuJob>().ToList();
        }, ct);
        var readManifests = Task.Run(async () =>
        {
            var files = await Files.ListAsync($"{root}/manifest/", ct);
            return (await Task.WhenAll(files.Select(f => store.ReadJsonAsync(f.Path, ct)))).OfType<JsonNode>().ToList();
        }, ct);
        var b = await readBase;
        var stores = await readStores ?? new SkuStores();
        var job = await readJob;
        var masters = await readMasters;
        var saved = await readSaved;
        var queued = await readQueued;
        var history = await readHistory;
        var snapshots = new List<object>();
        foreach (var m in await readManifests)
        {
            var parts = SkuStore.FilesOf(m["answer"] as JsonObject);
            var group = m["group"]?.ToString() ?? "";
            var built = (JsonNode.Parse(m["answer"]?["RowsJson"]?.ToString() ?? "{}") as JsonObject)?["builtAtUtc"]?.ToString() ?? "";
            snapshots.Add(new
            {
                group, items = parts.Where(p => p.Area == "ITEMS").Sum(p => p.Rows), barcodes = parts.Where(p => p.Area == "BARCODES").Sum(p => p.Rows),
                files = parts.Count, bytes = parts.Sum(p => p.Bytes), builtAtUtc = built, made = m["built"]?.ToString() ?? "", lines = Lines(parts),
                stores = stores.Stores.Where(s => SkuStore.GroupOf(s.Value) == group && group.Length > 0).Select(s => s.Key).Order().ToList(),
            });
        }
        return new
        {
            copy = b is null ? null : new
            {
                builtAtUtc = b.BuiltAtUtc, lastFull = b.LastFullUtc, lastIncremental = b.LastIncrementalUtc,
                items = b.Parts.GetValueOrDefault("ITEMS")?.Sum(p => p.Rows) ?? 0, barcodes = b.Parts.GetValueOrDefault("BARCODES")?.Sum(p => p.Rows) ?? 0,
                variants = b.Parts.GetValueOrDefault("VARIANTS")?.Sum(p => p.Rows) ?? 0, units = b.Parts.GetValueOrDefault("UNITS")?.Sum(p => p.Rows) ?? 0,
                bytes = b.Parts.Values.SelectMany(p => p).Sum(p => p.Bytes), lines = Lines(b.Parts.Values.SelectMany(p => p)),
            },
            schedule = saved is null
                ? new { saved = false, readHourUtc = _o.ReadHourUtc, fullReadDays = _o.FullReadDays, syncMinutes = 1440, fullHours = _o.FullReadDays * 24, mastersMinutes = (int)SkuLookups.MastersEvery.TotalMinutes, syncAt = (int?)null, fullAt = (int?)null, mastersAt = (int?)null }
                : new { saved = true, readHourUtc = _o.ReadHourUtc, fullReadDays = _o.FullReadDays, syncMinutes = saved.SyncMinutes, fullHours = saved.FullHours, mastersMinutes = saved.MastersMinutes, syncAt = saved.SyncAt, fullAt = saved.FullAt, mastersAt = saved.MastersAt },
            nextUtc = NextReads(b, saved),
            masters = masters is null ? null : new { checkedUtc = masters["checked"]?.ToString() ?? "", vendors = SkuStore.Long(masters["vendors"]) ?? 0, everyMinutes = saved?.MastersMinutes ?? (int)SkuLookups.MastersEvery.TotalMinutes },
            stores = stores.Stores.Select(s => new { warehouse = s.Key, group = SkuStore.GroupOf(s.Value), assortments = s.Value,
                items = stores.Groups.GetValueOrDefault(SkuStore.GroupOf(s.Value)) }).OrderBy(s => s.warehouse).ToList(),
            storesChecked = stores.Checked,
            running = job is null ? null : new { job.Kind, job.Store, job.Step, job.By, job.Started, job.D365Calls, job.D365Seconds, job.Rows,
                reading = job.Step == "read" ? string.Join(", ", job.Reads.Where(r => !r.Done).Take(_o.ReadLanes).Select(r => r.Feed)) : "", groups = job.Groups.Count, groupBatch = job.Index,
                // Live progress (Sync now): every read with its pages, and the step's place in the read.
                reads = job.Reads.Select(r => new { feed = r.Feed, warehouse = r.Warehouse, pages = r.Page, done = r.Done, started = r.Started, from = r.After, upTo = r.UpTo }).ToList(),
                hub = job.Hub, steps = StepNames, stepAt = Array.IndexOf(StepNames, job.Step) },
            queued, history = history.Select(h => new { h.Kind, h.Store, h.By, h.Started, h.Finished, h.Error, h.D365Calls, h.D365Seconds, h.Rows }),
            snapshots = snapshots,
            rowVersion = await RowVersionStatusAsync(root, ct),
            method = await MethodStatusAsync(root, b, ct),
        };
    }

    /// <summary>
    /// The portal's Full read / Incremental read, for one store or all. Forced (Sync now): a read
    /// already running is stopped - in the history as replaced - and this one starts in its place.
    /// </summary>
    public async Task AskAsync(string resource, string company, string kind, string warehouse, string by, CancellationToken ct, bool force = false)
    {
        await store.RememberCompanyAsync(resource, company, ct);
        var root = SkuStore.Root(resource, company);
        if (force && await store.ReadAsync<SkuJob>(JobPath(root), ct) is { } running)
            await FinishAsync(root, running, "replaced by Sync now (" + by + ")", ct);
        await store.EnqueueAsync(root, kind, warehouse.Trim().ToUpperInvariant(), by, Now, ct);
    }

    /// <summary>
    /// Every device's sync log for the company (portal: Devices), with its state: Synced when its last sync
    /// finished after the middleware's copy was made, Syncing while calls still come, else Not finished.
    /// </summary>
    public async Task<List<JsonObject>> DeviceSyncsAsync(string resource, string company, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        var b = await store.ReadAsync<SkuBase>(BasePath(root), ct);
        var built = SkuStore.ParseTime(b?.BuiltAtUtc);
        // Checked every 5 minutes, the copy is newer than almost every handheld: behind means before the last scheduled read.
        if (b is not null && await SkuChangeLog.ByRowVersionAsync(store, root, ct))
            built = new[] { SkuStore.ParseTime(b.LastFullUtc), SkuStore.ParseTime(b.LastIncrementalUtc) }.Max();
        var list = new List<JsonObject>();
        foreach (var (path, _, _) in await Files.ListAsync(root + "/devices/", ct))
        {
            if (await store.ReadJsonAsync(path, ct) is not { } log) continue;
            var cur = (log["history"] as JsonArray)?.FirstOrDefault() as JsonObject;
            var finished = cur?["finished"]?.ToString() ?? "";
            var last = SkuStore.ParseTime(cur?["last"]?.ToString());
            log["state"] = cur is null ? "never"
                : (cur["error"]?.ToString() ?? "").Length > 0 && finished.Length == 0 ? "failed"
                : finished.Length > 0 ? (SkuStore.ParseTime(finished) >= built ? "synced" : "behind")
                : Now - last < TimeSpan.FromMinutes(5) ? "syncing" : "unfinished";
            list.Add(log);
        }
        return list;
    }

    /// <summary>
    /// Clear sync data (portal, 2 Dec 2026): everything the middleware copied for the company - the items,
    /// snapshots, store lists, cached pages, lookups and reads asked for - is deleted; a read running is
    /// stopped. The reads' history stays. Until the next read, handhelds are answered by D365FO as before.
    /// </summary>
    public async Task<int> ClearAsync(string resource, string company, string by, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        if (await store.ReadAsync<SkuJob>(JobPath(root), ct) is { } running)
            await FinishAsync(root, running, "stopped - sync data cleared (" + by + ")", ct);
        var removed = 0;
        foreach (var (path, _, _) in await Files.ListAsync(root + "/", ct))
        {
            if (path.StartsWith(root + "/job/history/", StringComparison.Ordinal) || path.StartsWith(root + "/devices/", StringComparison.Ordinal)
                || path == LastPath(root) || path == SkuChangeLog.MethodPath(root)) continue;
            await Files.DeleteAsync(path, ct);
            removed++;
        }
        store.Forget(root);
        logger.LogWarning("item sync {Root}: sync data cleared by {By} - {Files} file(s) removed", root, by, removed);
        return removed;
    }

    /// <summary>
    /// Sync now in the portal: the read is worked on for up to <paramref name="budget"/> while the page
    /// follows it, instead of waiting for the timer. False when another runner has it just now.
    /// </summary>
    public async Task<bool> RunNowAsync(string resource, string company, TimeSpan budget, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        if (!await TryLockAsync(root, "portal", budget, ct)) return false;
        try
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < budget && !ct.IsCancellationRequested)
                if (!await StepAsync(resource, root, company, ct)) break;
            return true;
        }
        finally { await UnlockAsync(root, "portal", ct); }
    }

    /// <summary>A read's steps in order, for the portal's progress bar.</summary>
    private static readonly string[] StepNames = ["lists", "scope", "plan", "read", "merge", "commit", "index", "cut"];

    private static string LockPath(string root) => $"{root}/job/lock.json";

    /// <summary>A short lock (its holder and expiry) so the timer and the portal never run the same read at once.</summary>
    private async Task<bool> TryLockAsync(string root, string owner, TimeSpan budget, CancellationToken ct)
    {
        if (await store.ReadJsonAsync(LockPath(root), ct) is { } l && l["owner"]?.ToString() != owner
            && SkuStore.ParseTime(l["until"]?.ToString()) > Now) return false;
        await store.WriteJsonAsync(LockPath(root), new JsonObject { ["owner"] = owner, ["until"] = (Now + budget + TimeSpan.FromSeconds(30)).ToString("o") }, ct);
        return true;
    }

    private async Task UnlockAsync(string root, string owner, CancellationToken ct)
    {
        if (await store.ReadJsonAsync(LockPath(root), ct) is { } l && l["owner"]?.ToString() == owner) await Files.DeleteAsync(LockPath(root), ct);
    }
}
