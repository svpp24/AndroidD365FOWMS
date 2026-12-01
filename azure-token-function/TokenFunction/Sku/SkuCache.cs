// The item sync cache (plan phase 4a): every handheld syncs its item list (items, barcodes,
// variants, units, categories) from D365FO's HSMobileOpsSkuPageSvc. Without this, 100 handhelds
// meant 100 downloads of the same snapshot and 100 copies of every change page from D365FO.
// Here the middleware answers them itself, with the same paths and shapes:
//   getSkuSnapshot      - the snapshot's list of files, asked of D365FO at most every 15 minutes
//                         per company and item scope (all items, or a store's assortment)
//   getSkuSnapshotPart  - each file copied from D365FO once into the middleware's own storage;
//                         handhelds get a short-lived link to that copy (or it as base64)
//   getSkuPage          - change pages, cached 15 minutes and shared: a page asked for "changed
//                         since" a time is asked of D365FO since the start of that UTC day, so
//                         every handheld of a scope asks the same question. The answer may hold
//                         a few more rows than asked for; the handheld writes them again, harmless.
// heartbeat and reportSync still go to D365FO (Sync health) - not answered here.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

/// <summary>D365FO's item sync service, called with the middleware's own identity.</summary>
public interface ISkuD365
{
    Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct);
    /// <summary>A file from D365FO's temporary storage link (getSkuSnapshotPart with Feed URL).</summary>
    Task<byte[]> DownloadAsync(string url, CancellationToken ct);
}

public sealed class D365Sku(TokenService tokens, HttpClient http) : ISkuD365
{
    public const string ServicePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsSkuPageSvc/";

    public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct) =>
        tokens.CallAsync(resource, ServicePath, operation, request, ct);

    public Task<byte[]> DownloadAsync(string url, CancellationToken ct) => http.GetByteArrayAsync(url, ct);
}

/// <summary>Where the cache keeps its files: the snapshot parts, answers, and what it knows.</summary>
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

/// <summary>Cached snapshot of one company and item scope, for the portal's Item sync page.</summary>
public sealed record SkuSnapshotInfo(string Company, string Scope, string BuiltAtUtc, int Files, int FilesCopied, long Bytes, long Rows,
    DateTimeOffset Checked, string Error);

public sealed class SkuCache(ISkuD365 d365, ISkuFiles files, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public const string Prefix = "HSMobileOpsServiceGroup/HSMobileOpsSkuPageSvc/";
    public static readonly TimeSpan ManifestFor = TimeSpan.FromMinutes(15), PagesFor = TimeSpan.FromMinutes(15),
        ScopeFor = TimeSpan.FromHours(12), LinkFor = TimeSpan.FromMinutes(30);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();
    /// <summary>One copy of a part at a time per instance: a hundred handhelds asking at once cost one D365FO download.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    /// <summary>The operations answered here; the others (heartbeat, reportSync) go on to D365FO.</summary>
    public static bool Handles(string operation) => operation is "getSkuSnapshot" or "getSkuSnapshotPart" or "getSkuPage";

    /// <summary>The answer to a handheld's call, or null to pass it on to D365FO unchanged.</summary>
    public async Task<JsonObject?> HandleAsync(string resource, string operation, JsonObject request, CancellationToken ct)
    {
        string S(string name) => request[name]?.ToString().Trim() ?? "";
        var company = S("DataAreaId").ToUpperInvariant();
        if (company.Length == 0) return null;
        var warehouse = S("Warehouse").ToUpperInvariant();
        return operation switch
        {
            "getSkuSnapshot" => await SnapshotAsync(resource, company, warehouse, ct),
            "getSkuSnapshotPart" => await PartAsync(resource, company, S("AfterKey"), S("Feed").Equals("URL", StringComparison.OrdinalIgnoreCase), ct),
            "getSkuPage" => await PageAsync(resource, company, warehouse, request, ct),
            _ => null,
        };
    }

    // ---------- where things are kept ----------

    private static string Env(string resource)
    {
        var host = Uri.TryCreate(resource, UriKind.Absolute, out var u) ? u.Host : resource;
        return host.Split('.')[0].ToLowerInvariant();
    }

    private static string Root(string resource, string company) => $"{Env(resource)}/{company.ToLowerInvariant()}";
    /// <summary>Blank scope (every item) is "all"; a store's assortment is its warehouse.</summary>
    private static string ScopeName(string scope) => scope.Length == 0 ? "all" : "wh-" + Safe(scope);
    private static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
    private static string ScopePath(string resource, string company, string warehouse) => $"{Root(resource, company)}/scopes/{Safe(warehouse.Length == 0 ? "~" : warehouse)}.json";
    private static string ManifestPath(string resource, string company, string scope) => $"{Root(resource, company)}/manifest/{ScopeName(scope)}.json";
    private static string PartPath(string resource, string company, string id) => $"{Root(resource, company)}/parts/{Safe(id)}.zip";
    private static string PartInfoPath(string resource, string company, string id) => $"{Root(resource, company)}/parts/{Safe(id)}.json";

    private async Task<JsonObject?> ReadJsonAsync(string path, CancellationToken ct) =>
        await files.GetAsync(path, ct) is { } bytes ? JsonNode.Parse(bytes) as JsonObject : null;

    private Task WriteJsonAsync(string path, JsonObject value, CancellationToken ct) =>
        files.PutAsync(path, Encoding.UTF8.GetBytes(value.ToJsonString()), "application/json", ct);

    private static DateTimeOffset At(JsonObject o, string name) =>
        DateTimeOffset.TryParse(o[name]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.MinValue;

    /// <summary>The item scope D365FO answered for this warehouse (blank: every item), when known and recent.</summary>
    private async Task<string?> KnownScopeAsync(string resource, string company, string warehouse, CancellationToken ct)
    {
        var o = await ReadJsonAsync(ScopePath(resource, company, warehouse), ct);
        return o is not null && Now - At(o, "checked") < ScopeFor ? o["scope"]?.ToString() ?? "" : null;
    }

    private Task RememberScopeAsync(string resource, string company, string warehouse, JsonObject answer, CancellationToken ct) =>
        WriteJsonAsync(ScopePath(resource, company, warehouse),
            new JsonObject { ["scope"] = answer["Scope"]?.ToString() ?? "", ["checked"] = Now.ToString("o") }, ct);

    // ---------- the snapshot ----------

    private async Task<JsonObject?> SnapshotAsync(string resource, string company, string warehouse, CancellationToken ct)
    {
        var scope = await KnownScopeAsync(resource, company, warehouse, ct);
        if (scope is not null && await ReadJsonAsync(ManifestPath(resource, company, scope), ct) is { } cached && Now - At(cached, "checked") < ManifestFor)
            return cached["answer"]?.DeepClone() as JsonObject;
        return await RefreshManifestAsync(resource, company, warehouse, ct);
    }

    /// <summary>Asks D365FO for the snapshot of this warehouse's items and keeps the answer (a NO_SNAPSHOT answer too).</summary>
    public async Task<JsonObject?> RefreshManifestAsync(string resource, string company, string warehouse, CancellationToken ct)
    {
        JsonObject answer;
        try
        {
            answer = await d365.CallAsync(resource, "getSkuSnapshot", new JsonObject { ["DataAreaId"] = company, ["Feed"] = "", ["Warehouse"] = warehouse }, ct);
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException)
        {
            // D365FO not answering: the last snapshot list kept, whatever its age - the files it names are here.
            var scope = await ReadJsonAsync(ScopePath(resource, company, warehouse), ct) is { } s ? s["scope"]?.ToString() ?? "" : null;
            if (scope is not null && await ReadJsonAsync(ManifestPath(resource, company, scope), ct) is { } old && old["answer"]?["Success"]?.GetValue<bool>() == true)
                return old["answer"]!.DeepClone() as JsonObject;
            return null; // passed on, so the handheld sees D365FO's own answer
        }
        var success = answer["Success"]?.GetValue<bool>() == true;
        if (!success && answer["ErrorCode"]?.ToString() != "NO_SNAPSHOT") return answer; // not kept: asked again next time
        await RememberScopeAsync(resource, company, warehouse, answer, ct);
        var scopeName = answer["Scope"]?.ToString() ?? "";
        await WriteJsonAsync(ManifestPath(resource, company, scopeName), new JsonObject
        {
            ["company"] = company, ["scope"] = scopeName, ["checked"] = Now.ToString("o"), ["answer"] = answer.DeepClone(),
        }, ct);
        if (success)
        {
            // What each part should be, so a copy is checked before any handheld gets it.
            foreach (var f in Files(answer))
                await WriteJsonAsync(PartInfoPath(resource, company, f.Id), new JsonObject { ["bytes"] = f.Bytes, ["sha256"] = f.Sha256, ["rows"] = f.Rows }, ct);
        }
        return answer;
    }

    private sealed record PartFile(string Id, string Area, long Bytes, long Rows, string Sha256);

    private static IReadOnlyList<PartFile> Files(JsonObject answer)
    {
        try
        {
            var manifest = JsonNode.Parse(answer["RowsJson"]?.ToString() ?? "{}") as JsonObject;
            return (manifest?["files"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => new PartFile(f["id"]?.ToString() ?? "", f["area"]?.ToString() ?? "", f["bytes"]?.GetValue<long>() ?? 0,
                    f["rows"]?.GetValue<long>() ?? 0, f["sha256"]?.ToString() ?? ""))
                .Where(f => f.Id.Length > 0).ToList();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    /// <summary>One snapshot file: from the middleware's copy, made from D365FO the first time it is asked for.</summary>
    private async Task<JsonObject?> PartAsync(string resource, string company, string id, bool link, CancellationToken ct)
    {
        if (id.Length == 0 || !long.TryParse(id, out _)) return null;
        var path = PartPath(resource, company, id);
        if (!await files.ExistsAsync(path, ct))
        {
            var copied = await CopyPartAsync(resource, company, id, ct);
            if (copied is not null) return copied; // D365FO's refusal (NOT_FOUND: a newer snapshot replaced it)
        }
        var info = await ReadJsonAsync(PartInfoPath(resource, company, id), ct);
        var answer = new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowCount"] = info?["rows"]?.GetValue<long>() ?? 0,
            ["NextKey"] = "", ["HasMore"] = false, ["ServerUtc"] = Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["Scope"] = "",
        };
        if (link)
        {
            answer["RowsJson"] = await files.ReadLinkAsync(path, LinkFor, ct);
        }
        else
        {
            var bytes = await files.GetAsync(path, ct);
            if (bytes is null) return null;
            answer["RowsJson"] = Convert.ToBase64String(bytes);
        }
        return answer;
    }

    /// <summary>Null when the part is now in the middleware's storage; otherwise D365FO's answer for the handheld.</summary>
    private async Task<JsonObject?> CopyPartAsync(string resource, string company, string id, CancellationToken ct)
    {
        var path = PartPath(resource, company, id);
        var gate = _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await files.ExistsAsync(path, ct)) return null; // another handheld's call copied it meanwhile
            byte[]? bytes = null;
            var asLink = await d365.CallAsync(resource, "getSkuSnapshotPart", new JsonObject { ["DataAreaId"] = company, ["Feed"] = "URL", ["AfterKey"] = id }, ct);
            if (asLink["Success"]?.GetValue<bool>() != true) return asLink;
            var url = asLink["RowsJson"]?.ToString() ?? "";
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try { bytes = await d365.DownloadAsync(url, ct); }
                catch (HttpRequestException e) { logger.LogWarning("sku part {Id}: link not readable ({Error}) - asking for base64", id, e.Message); }
            }
            if (bytes is null)
            {
                var inline = await d365.CallAsync(resource, "getSkuSnapshotPart", new JsonObject { ["DataAreaId"] = company, ["Feed"] = "", ["AfterKey"] = id }, ct);
                if (inline["Success"]?.GetValue<bool>() != true) return inline;
                bytes = Convert.FromBase64String(inline["RowsJson"]?.ToString() ?? "");
            }
            var info = await ReadJsonAsync(PartInfoPath(resource, company, id), ct);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (info is not null && (info["bytes"]?.GetValue<long>() != bytes.LongLength || !string.Equals(info["sha256"]?.ToString(), sha, StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogWarning("sku part {Id}: copy not intact ({Size} bytes) - not kept", id, bytes.Length);
                return new JsonObject { ["Success"] = false, ["ErrorCode"] = "NOT_INTACT", ["Message"] = "The item file could not be copied intact. Try again." };
            }
            await files.PutAsync(path, bytes, "application/zip", ct);
            logger.LogInformation("sku part {Id} for {Company}: copied from D365FO, {Kb} KB", id, company, bytes.Length / 1024);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    // ---------- change pages ----------

    private async Task<JsonObject?> PageAsync(string resource, string company, string warehouse, JsonObject request, CancellationToken ct)
    {
        var since = request["ChangedSinceUtc"]?.ToString().Trim() ?? "";
        var asked = (JsonObject)request.DeepClone();
        if (since.Length > 0)
        {
            if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) return null;
            asked["ChangedSinceUtc"] = t.Date.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        }
        asked.Remove("CallerJson");
        asked["DataAreaId"] = company;
        asked["Warehouse"] = warehouse;
        // Warehouses that share a scope share the answers (blank scope: every non-assortment store).
        var scope = await KnownScopeAsync(resource, company, warehouse, ct);
        var who = scope is null ? "wh~" + Safe(warehouse) : ScopeName(scope);
        var key = string.Join("|", asked["Feed"]?.ToString(), asked["AfterKey"]?.ToString(), asked["ChangedSinceUtc"]?.ToString(), asked["PageSize"]?.ToString());
        var window = Now.ToUnixTimeSeconds() / (long)PagesFor.TotalSeconds;
        var path = $"{Root(resource, company)}/pages/{window}/{who}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]}.json";
        if (await ReadJsonAsync(path, ct) is { } hit) return hit;

        var gate = _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await ReadJsonAsync(path, ct) is { } meanwhile) return meanwhile;
            if (scope is null) asked["Warehouse"] = warehouse; // first time: D365FO's answer tells the scope
            JsonObject answer;
            try { answer = await d365.CallAsync(resource, "getSkuPage", asked, ct); }
            catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException) { return null; }
            if (answer["Success"]?.GetValue<bool>() != true) return answer;
            if (scope is null) await RememberScopeAsync(resource, company, warehouse, answer, ct);
            var shared = $"{Root(resource, company)}/pages/{window}/{ScopeName(answer["Scope"]?.ToString() ?? "")}/{Path.GetFileName(path)}";
            await WriteJsonAsync(shared, answer, ct);
            return answer;
        }
        finally
        {
            gate.Release();
            _locks.TryRemove(path, out _);
        }
    }

    // ---------- upkeep (timer) and the portal ----------

    /// <summary>
    /// Hourly: each snapshot list kept is checked against D365FO and a new build's files are
    /// copied before the handhelds ask; change pages older than a day and parts of old builds
    /// (not named by any kept snapshot, 7 days on) are removed.
    /// </summary>
    public async Task<int> UpkeepAsync(string resource, CancellationToken ct)
    {
        var copied = 0;
        foreach (var (path, _, _) in await files.ListAsync(Env(resource) + "/", ct))
        {
            if (!path.Contains("/manifest/", StringComparison.Ordinal)) continue;
            var m = await ReadJsonAsync(path, ct);
            if (m is null) continue;
            var company = m["company"]?.ToString() ?? "";
            var scope = m["scope"]?.ToString() ?? "";
            if (company.Length == 0) continue;
            try
            {
                var answer = await RefreshManifestAsync(resource, company, scope, ct);
                if (answer?["Success"]?.GetValue<bool>() != true) continue;
                foreach (var f in Files(answer))
                    if (!await files.ExistsAsync(PartPath(resource, company, f.Id), ct) && await CopyPartAsync(resource, company, f.Id, ct) is null) copied++;
            }
            catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException)
            {
                logger.LogWarning("sku upkeep {Company}/{Scope}: D365FO not reached: {Error}", company, scope, e.Message);
            }
        }
        await CleanupAsync(resource, ct);
        return copied;
    }

    private async Task CleanupAsync(string resource, CancellationToken ct)
    {
        var all = await files.ListAsync(Env(resource) + "/", ct);
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, _, _) in all.Where(f => f.Path.Contains("/manifest/", StringComparison.Ordinal)))
            if (await ReadJsonAsync(path, ct) is { } m && m["answer"] is JsonObject a && m["company"]?.ToString() is { } c)
                foreach (var f in Files(a)) { named.Add(PartPath(resource, c, f.Id)); named.Add(PartInfoPath(resource, c, f.Id)); }
        foreach (var (path, written, _) in all)
        {
            var old = path.Contains("/pages/", StringComparison.Ordinal) ? Now - written > TimeSpan.FromDays(1)
                : path.Contains("/parts/", StringComparison.Ordinal) && !named.Contains(path) && Now - written > TimeSpan.FromDays(7);
            if (old) await files.DeleteAsync(path, ct);
        }
    }

    /// <summary>The snapshots kept for <paramref name="company"/>, for the portal's Item sync page.</summary>
    public async Task<IReadOnlyList<SkuSnapshotInfo>> SnapshotsAsync(string resource, string company, CancellationToken ct)
    {
        var all = await files.ListAsync(Root(resource, company) + "/", ct);
        var parts = all.Where(f => f.Path.Contains("/parts/", StringComparison.Ordinal) && f.Path.EndsWith(".zip", StringComparison.Ordinal))
            .ToDictionary(f => f.Path, f => f.Bytes);
        var list = new List<SkuSnapshotInfo>();
        foreach (var (path, _, _) in all.Where(f => f.Path.Contains("/manifest/", StringComparison.Ordinal)))
        {
            if (await ReadJsonAsync(path, ct) is not { } m || m["answer"] is not JsonObject a) continue;
            var fs = Files(a);
            var built = (JsonNode.Parse(a["RowsJson"]?.ToString() is { Length: > 1 } r ? r : "{}") as JsonObject)?["builtAtUtc"]?.ToString() ?? "";
            list.Add(new SkuSnapshotInfo(company, m["scope"]?.ToString() ?? "", built, fs.Count,
                fs.Count(f => parts.ContainsKey(PartPath(resource, company, f.Id))), fs.Sum(f => f.Bytes), fs.Where(f => f.Area == "ITEMS").Sum(f => f.Rows),
                At(m, "checked"), a["Success"]?.GetValue<bool>() == true ? "" : a["Message"]?.ToString() ?? a["ErrorCode"]?.ToString() ?? ""));
        }
        return list.OrderBy(s => s.Scope, StringComparer.Ordinal).ToList();
    }

    /// <summary>The portal's Refresh now: the snapshot asked of D365FO again and its files copied.</summary>
    public async Task<SkuSnapshotInfo?> RefreshAsync(string resource, string company, string scope, CancellationToken ct)
    {
        var answer = await RefreshManifestAsync(resource, company, scope, ct);
        if (answer?["Success"]?.GetValue<bool>() == true)
            foreach (var f in Files(answer))
                if (!await files.ExistsAsync(PartPath(resource, company, f.Id), ct)) await CopyPartAsync(resource, company, f.Id, ct);
        return (await SnapshotsAsync(resource, company, ct)).FirstOrDefault(s => s.Scope == (answer?["Scope"]?.ToString() ?? scope));
    }
}
