// The item sync for handhelds (plan phase 4a; 1 Dec 2026: the middleware builds the snapshots,
// D365FO keeps none). Answered here, with the paths and shapes the app has always used:
//   getSkuSnapshot      - the snapshot's list of files: the middleware's copy of the company's
//                         items (all-items stores) or its cut for the store's assortments
//                         (SkuBuilder). NO_SNAPSHOT before the first read finished: the handheld
//                         pages instead, and the read is asked for.
//   getSkuSnapshotPart  - a file: a short-lived link to it in Blob storage (or it as base64)
//   getSkuPage          - change pages: read from D365FO once per company and shared by every
//                         store, 15 minutes; a store syncing by assortment gets the rows of its
//                         items only. "Changed since" is asked since the start of that UTC day, so
//                         every handheld asks the same question (a few more rows; written again).
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

/// <summary>D365FO's item sync service, called with the middleware's own identity.</summary>
public interface ISkuD365
{
    Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct);
    /// <summary>Another HSMobileOps service (the lookups' small copies: OrderCreateSvc's vendors and return reasons).</summary>
    Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct);
}

public sealed class D365Sku(TokenService tokens) : ISkuD365
{
    public const string ServicePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsSkuPageSvc/";

    public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct) =>
        tokens.CallAsync(resource, ServicePath, operation, request, ct);

    public Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct) =>
        tokens.CallAsync(resource, $"/api/services/HSMobileOpsServiceGroup/{service}/", operation, request, ct);
}

/// <summary>Where the item sync keeps its files.</summary>
public interface ISkuFiles
{
    Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct);
    Task<byte[]?> GetAsync(string path, CancellationToken ct);
    Task<bool> ExistsAsync(string path, CancellationToken ct);
    /// <summary>A link a handheld can read the file with, without signing in, for <paramref name="valid"/>.</summary>
    Task<string> ReadLinkAsync(string path, TimeSpan valid, CancellationToken ct);
    Task<IReadOnlyList<(string Path, DateTimeOffset Written, long Bytes)>> ListAsync(string prefix, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
}

public sealed class SkuCache(ISkuD365 d365, SkuStore store, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public const string Prefix = "HSMobileOpsServiceGroup/HSMobileOpsSkuPageSvc/";
    public static readonly TimeSpan PagesFor = TimeSpan.FromMinutes(15), ScopeFor = TimeSpan.FromHours(1), LinkFor = TimeSpan.FromMinutes(30);
    /// <summary>The feeds a handheld reads; the others (STORES, ASSORTITEMS, keys) are the middleware's own.</summary>
    private static readonly HashSet<string> DeviceFeeds = ["ITEMS", "BARCODES", "VARIANTS", "UNITS", "CATEGORIES"];

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly SkuChangeLog _log = new(store);

    public static bool Handles(string operation) => operation is "getSkuSnapshot" or "getSkuSnapshotPart" or "getSkuPage";

    /// <summary>The answer to a handheld's call, or null to pass it on to D365FO unchanged.</summary>
    public async Task<JsonObject?> HandleAsync(string resource, string operation, JsonObject request, CancellationToken ct, string deviceId = "")
    {
        string S(string name) => request[name]?.ToString().Trim() ?? "";
        var company = S("DataAreaId").ToUpperInvariant();
        if (company.Length == 0) return null;
        var warehouse = S("Warehouse").ToUpperInvariant();
        await store.RememberCompanyAsync(resource, company, ct);
        var root = SkuStore.Root(resource, company);
        var answer = operation switch
        {
            "getSkuSnapshot" => await SnapshotAsync(resource, root, company, warehouse, ct),
            "getSkuSnapshotPart" => await PartAsync(root, S("AfterKey"), S("Feed").Equals("URL", StringComparison.OrdinalIgnoreCase), ct),
            "getSkuPage" => await PageAsync(resource, root, company, warehouse, request, ct),
            _ => null,
        };
        if (answer is not null && deviceId.Length > 0)
        {
            try { await TrackAsync(root, deviceId, warehouse, operation, request, answer, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("device sync log {Device}: not written ({Error})", deviceId, e.Message); }
        }
        return answer;
    }

    // ---------- each device's syncs (portal: Devices, 2 Dec 2026) ----------

    /// <summary>
    /// One line per sync in the device's log (newest first, 30 kept): a snapshot download (its files) or
    /// change pages, from the first call to the last. A call within 5 minutes of the last carries the same sync on.
    /// </summary>
    private async Task TrackAsync(string root, string deviceId, string warehouse, string operation, JsonObject request, JsonObject answer, CancellationToken ct)
    {
        var path = SkuStore.DeviceSyncPath(root, deviceId);
        var gate = _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var log = await store.ReadJsonAsync(path, ct) ?? new JsonObject();
            var now = Now.ToString("o");
            log["deviceId"] = deviceId;
            log["warehouse"] = warehouse;
            var history = log["history"] as JsonArray ?? [];
            log["history"] = history;
            var cur = history.Count > 0 ? history[0] as JsonObject : null;
            var open = cur is not null && Now - SkuStore.ParseTime(cur["last"]?.ToString()) < TimeSpan.FromMinutes(5);
            var ok = SkuStore.True(answer["Success"]);
            long Num(JsonObject o, string k) => SkuStore.Long(o[k]) ?? 0;
            JsonObject Start(string kind)
            {
                var e = new JsonObject
                {
                    ["kind"] = kind, ["warehouse"] = warehouse, ["scope"] = answer["Scope"]?.ToString() ?? "", ["started"] = now, ["last"] = now,
                    ["finished"] = "", ["built"] = "", ["files"] = 0, ["filesDone"] = 0, ["pages"] = 0, ["rows"] = 0, ["error"] = "",
                };
                history.Insert(0, e);
                while (history.Count > 30) history.RemoveAt(history.Count - 1);
                return e;
            }
            switch (operation)
            {
                case "getSkuSnapshot":
                {
                    var e = Start(ok ? "snapshot" : "paging");
                    if (ok)
                    {
                        var files = SkuStore.FilesOf(answer);
                        e["files"] = files.Count;
                        e["rowsTotal"] = files.Sum(f => f.Rows);
                        e["built"] = (JsonNode.Parse(answer["RowsJson"]?.ToString() is { Length: > 1 } r ? r : "{}") as JsonObject)?["builtAtUtc"]?.ToString() ?? "";
                        if (files.Count == 0) e["finished"] = now;
                    }
                    else if (answer["ErrorCode"]?.ToString() != "NO_SNAPSHOT") e["error"] = answer["ErrorCode"]?.ToString() ?? "";
                    break;
                }
                case "getSkuSnapshotPart":
                {
                    var e = open ? cur! : Start("snapshot");
                    e["last"] = now;
                    if (!ok) { e["error"] = answer["ErrorCode"]?.ToString() ?? ""; break; }
                    e["filesDone"] = Num(e, "filesDone") + 1;
                    e["rows"] = Num(e, "rows") + Num(answer, "RowCount");
                    if (Num(e, "filesDone") >= Num(e, "files")) e["finished"] = now;
                    break;
                }
                case "getSkuPage":
                {
                    var e = open ? cur! : Start("changes");
                    e["last"] = now;
                    if (!ok) { e["error"] = answer["ErrorCode"]?.ToString() ?? ""; break; }
                    e["pages"] = Num(e, "pages") + 1;
                    e["rows"] = Num(e, "rows") + Num(answer, "RowCount");
                    var feed = request["Feed"]?.ToString().Trim().ToUpperInvariant() ?? "";
                    e["feed"] = feed;
                    var snapshotDone = e["kind"]?.ToString() != "snapshot" || Num(e, "filesDone") >= Num(e, "files");
                    e["finished"] = !SkuStore.True(answer["HasMore"]) && snapshotDone ? now : "";
                    break;
                }
            }
            log["last"] = now;
            await store.WriteJsonAsync(path, log, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private JsonObject Fail(string code, string message, string scope = "") => new()
    {
        ["Success"] = false, ["ErrorCode"] = code, ["Message"] = message, ["RowsJson"] = "", ["RowCount"] = 0, ["NextKey"] = "",
        ["HasMore"] = false, ["ServerUtc"] = SkuStore.D365Time(Now), ["Scope"] = scope,
    };

    /// <summary>The warehouse's scope: from the stores read (SkuBuilder), else D365FO's own answer, kept an hour.</summary>
    private async Task<(string Scope, string Group)> ScopeAsync(string resource, string root, string company, string warehouse, CancellationToken ct)
    {
        if (await store.ScopeAsync(root, warehouse, ct) is { } known) return known;
        var path = $"{root}/scopes/{SkuStore.Safe(warehouse.Length == 0 ? "~" : warehouse)}.json";
        var o = await store.ReadJsonAsync(path, ct);
        if (o is not null && Now - SkuStore.ParseTime(o["checked"]?.ToString()) < ScopeFor)
            return (o["scope"]?.ToString() ?? "", "");
        try
        {
            var a = await d365.CallAsync(resource, "getSkuPage", new JsonObject
            {
                ["DataAreaId"] = company, ["Feed"] = "ITEMS", ["AfterKey"] = "", ["ChangedSinceUtc"] = SkuStore.D365Time(Now), ["PageSize"] = 1, ["Warehouse"] = warehouse,
            }, ct);
            var scope = a["Scope"]?.ToString() ?? "";
            await store.WriteJsonAsync(path, new JsonObject { ["scope"] = scope, ["checked"] = Now.ToString("o") }, ct);
            return (scope, "");
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException)
        {
            logger.LogWarning("item sync: scope of {Warehouse} not read from D365FO ({Error})", warehouse, e.Message);
            return (o?["scope"]?.ToString() ?? "", "");
        }
    }

    // ---------- the snapshot ----------

    private async Task<JsonObject> SnapshotAsync(string resource, string root, string company, string warehouse, CancellationToken ct)
    {
        var (scope, group) = await ScopeAsync(resource, root, company, warehouse, ct);
        // A store syncing by assortment whose group is not known yet: no snapshot, its handheld pages its items.
        if (scope.Length == 0 || group.Length > 0)
        {
            var manifest = await store.ReadJsonAsync(SkuStore.ManifestPath(root, group), ct);
            if (manifest?["answer"] is JsonObject a)
            {
                var answer = (JsonObject)a.DeepClone();
                answer["Scope"] = scope;
                answer["ServerUtc"] = SkuStore.D365Time(Now);
                return answer;
            }
        }
        // Not built yet: the first read of the company, or this store's cut, is asked for.
        var hasBase = await store.Files.ExistsAsync($"{root}/base.json", ct);
        if (!hasBase) await store.EnqueueAsync(root, "full", "", "first handheld", Now, ct);
        else if (group.Length > 0) await store.EnqueueAsync(root, "cut", warehouse, "first handheld", Now, ct);
        else if (scope.Length > 0) await store.EnqueueAsync(root, "lists", "", "first handheld", Now, ct);
        return Fail("NO_SNAPSHOT", "No item snapshot is ready yet - the middleware is building it. Paging through the items instead.", scope);
    }

    /// <summary>One snapshot file, from Blob storage. NOT_FOUND when a newer snapshot replaced it: the handheld asks which is current.</summary>
    private async Task<JsonObject> PartAsync(string root, string key, bool link, CancellationToken ct)
    {
        if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return Fail("INVALID_REQUEST", "AfterKey must be a file id.");
        var path = SkuStore.PartPath(root, id);
        var info = await store.ReadJsonAsync(SkuStore.PartInfoPath(root, id), ct);
        if (info is null || !await store.Files.ExistsAsync(path, ct)) return Fail("NOT_FOUND", "This item file was replaced by a newer snapshot.");
        var answer = new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowCount"] = SkuStore.Long(info["rows"]) ?? 0,
            ["NextKey"] = "", ["HasMore"] = false, ["ServerUtc"] = SkuStore.D365Time(Now), ["Scope"] = "",
        };
        if (link) answer["RowsJson"] = await store.Files.ReadLinkAsync(path, LinkFor, ct);
        else answer["RowsJson"] = Convert.ToBase64String(await store.Files.GetAsync(path, ct) ?? []);
        return answer;
    }

    // ---------- change pages ----------

    private async Task<JsonObject?> PageAsync(string resource, string root, string company, string warehouse, JsonObject request, CancellationToken ct)
    {
        var feed = request["Feed"]?.ToString().Trim().ToUpperInvariant() ?? "";
        if (!DeviceFeeds.Contains(feed)) return Fail("INVALID_REQUEST", $"Unknown feed {feed}");
        var since = request["ChangedSinceUtc"]?.ToString().Trim() ?? "";
        var asked = new JsonObject
        {
            ["DataAreaId"] = company, ["Feed"] = feed, ["AfterKey"] = request["AfterKey"]?.ToString() ?? "",
            ["PageSize"] = request["PageSize"]?.DeepClone(), ["ChangedSinceUtc"] = "", ["Warehouse"] = "",
        };
        DateTimeOffset? sinceUtc = null;
        if (since.Length > 0)
        {
            if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) return null;
            sinceUtc = new DateTimeOffset(t, TimeSpan.Zero);
            asked["ChangedSinceUtc"] = t.Date.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        }
        var (scope, group) = await ScopeAsync(resource, root, company, warehouse, ct);
        HashSet<ulong>? items = null;
        if (scope.Length > 0)
        {
            items = group.Length > 0 ? await store.ListAsync(root, group, Now, ct) : null;
            // A full paging of a store whose item list is not here yet: D365FO reads the store's items.
            if (items is null) asked["Warehouse"] = scope;
        }
        // Changes found by row version (16 Dec 2026): from the middleware's own log, no D365FO read.
        if (asked["Warehouse"]!.ToString().Length == 0)
        {
            var size = (int?)SkuStore.Long(request["PageSize"]) ?? 0;
            if (await _log.PageAsync(root, feed, asked["AfterKey"]!.ToString(), sinceUtc, size, items, Now, ct) is { } logged)
            {
                logged["Scope"] = scope;
                return logged;
            }
        }
        // Part way through the log's pages when it stopped answering: D365FO's from the first (written again, none missed).
        if (SkuChangeLog.OwnKey(asked["AfterKey"]!.ToString())) asked["AfterKey"] = "";
        // Inventory hub (2 Dec 2026): D365FO pages the hub's items only, not the company's - a store's
        // list then keeps its own. Without this a handheld paged a million items to keep 80.
        if (asked["Warehouse"]!.ToString().Length == 0 && (await store.ReadAsync<SkuBase>($"{root}/base.json", ct))?.Hub is { Count: 1 } hub)
            asked["Warehouse"] = hub[0];
        // Every store shares the company's pages; a store whose list is not here yet has its own.
        var who = asked["Warehouse"]!.ToString().Length == 0 ? "all" : "wh-" + SkuStore.Safe(asked["Warehouse"]!.ToString());
        var key = string.Join("|", feed, asked["AfterKey"], asked["ChangedSinceUtc"], asked["PageSize"]?.ToString());
        var window = Now.ToUnixTimeSeconds() / (long)PagesFor.TotalSeconds;
        var path = $"{root}/pages/{window}/{who}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]}.json";
        var answer = await store.ReadJsonAsync(path, ct);
        if (answer is null)
        {
            var gate = _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                answer = await store.ReadJsonAsync(path, ct);
                if (answer is null)
                {
                    try { answer = await d365.CallAsync(resource, "getSkuPage", asked, ct); }
                    catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException) { return null; }
                    if (!SkuStore.True(answer["Success"])) return answer;
                    await store.WriteJsonAsync(path, answer, ct);
                }
            }
            finally
            {
                gate.Release();
                _locks.TryRemove(path, out _);
            }
        }
        var result = (JsonObject)answer.DeepClone();
        result["Scope"] = scope;
        if (items is not null) Filter(result, feed, items);
        return result;
    }

    /// <summary>Keeps the rows of the store's items (the item is column 1, for BARCODES column 2); paging keys are the company's.</summary>
    private static void Filter(JsonObject answer, string feed, HashSet<ulong> items)
    {
        var column = feed == "BARCODES" ? 1 : 0;
        using var doc = JsonDocument.Parse(answer["RowsJson"]?.ToString() is { Length: > 1 } r ? r : "[]");
        var kept = new StringBuilder("[");
        var n = 0;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() <= column) continue;
            if (!items.Contains(SkuStore.Key(row[column].ToString()))) continue;
            if (n++ > 0) kept.Append(',');
            kept.Append(row.GetRawText());
        }
        answer["RowsJson"] = kept.Append(']').ToString();
        answer["RowCount"] = n;
    }
}
