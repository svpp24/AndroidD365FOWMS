// What the hub asks D365FO (docs/middleware-v2.md section 1): the licence, the post queue, warehouse
// names, and the licence file the app checks itself. D365FO stays the master of all of these; the
// hub keeps short-lived copies.
//
//   HSMobileOpsMiddlewareSvc  licenceStatus, postQueue, retryPosting, cancelPosting
//   HSMobileOpsLicenseSvc     getLicense (the licence key and certificate, passed to the app as they are)
//   /data/Warehouses          warehouse names for the warehouse switcher
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Hub;

public sealed record Licence(bool Valid, DateTimeOffset? ExpiresUtc, int MaxDevices, string Customer, string Message, string ErrorCode, bool Known = true)
{
    /// <summary>D365FO never reached yet: devices still set up and sign in (user, 7 Dec 2026); no device limit until it is read.</summary>
    public static readonly Licence NotYetRead = new(true, null, 0, "", "", "", Known: false);
}

public sealed record QueuedPosting(string Id, string Kind, string Reference, string WarehouseId, string UserName, string DeviceId,
    string QueuedUtc, string Error, string State);

public sealed record Warehouse(string Id, string Name, string SiteId);

/// <summary>A D365FO worker (HcmWorker): the personnel number a Hub user is linked to.</summary>
public sealed record Worker(string PersonnelNumber, string Name);

/// <summary>A warehouse as the portal lists it: its store's name when a store uses it, else the warehouse name.</summary>
public sealed record StoreChoice(string Id, string Name, bool IsStore);

/// <summary>A warehouse location (WMSLocation), as the copies keep it.</summary>
public sealed record WarehouseLocation(string Warehouse, string Location);

/// <summary>A paged D365FO read that stopped at its page limit with more still to read: not complete, so not used.</summary>
public sealed class IncompleteReadException(string message) : Exception(message)
{
    public static IncompleteReadException Of(string entity, int pages, int rows) =>
        new($"{entity}: D365FO has more than the {pages} pages ({rows:N0} rows) a read may take, so the read is not complete and the copy was kept as it was.");
}

public interface ID365Hub
{
    /// <summary>The licence, at most 5 minutes old. Throws UnavailableException when D365FO can't say and nothing recent is known.</summary>
    Task<Licence> LicenceAsync(string company, CancellationToken ct);
    Task<IReadOnlyList<QueuedPosting>> PostQueueAsync(string company, string state, int top, CancellationToken ct);
    /// <summary>retryPosting / cancelPosting. Answers blank, or D365FO's refusal as "CODE: message".</summary>
    Task<string> PostingActionAsync(string company, string id, bool retry, string reason, CancellationToken ct);
    /// <summary>The company's warehouses by ID, at most a day old; empty when D365FO can't say.</summary>
    Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct);
    /// <summary>HSMobileOpsLicenseSvc/getLicense's answer, at most 5 minutes old.</summary>
    Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct);
    /// <summary>D365FO's workers (personnel number and name), at most an hour old; empty when D365FO can't say.</summary>
    Task<IReadOnlyList<Worker>> WorkersAsync(CancellationToken ct);
    /// <summary>The company's warehouses with their store's name where a store uses them, at most a day old.</summary>
    Task<IReadOnlyList<StoreChoice>> StoreChoicesAsync(string company, CancellationToken ct);
    /// <summary>A warehouse's locations (WarehouseLocations), at most an hour old; empty when D365FO can't say.</summary>
    Task<IReadOnlyList<string>> LocationsAsync(string company, string warehouse, CancellationToken ct);
}

public sealed class D365Hub(Func<TokenService> tokens, Func<DateTimeOffset>? clock = null) : ID365Hub
{
    public const string MiddlewarePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsMiddlewareSvc/";
    public const string LicensePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsLicenseSvc/";
    /// <summary>How often the licence is read from D365FO (user, 7 Dec 2026: once a day is enough).</summary>
    public static readonly TimeSpan LicenceFresh = TimeSpan.FromHours(24);
    /// <summary>With no copy yet, how long a device waits on D365FO before it is let in on <see cref="Licence.NotYetRead"/>.</summary>
    public static readonly TimeSpan FirstReadWait = TimeSpan.FromSeconds(5);
    /// <summary>The portal's licence page: a copy older than this is read again before it is shown.</summary>
    public static readonly TimeSpan LicenceStale = TimeSpan.FromHours(24);
    /// <summary>D365FO not answering: the background read of the licence is tried at most this often.</summary>
    public static readonly TimeSpan LicenceRetry = TimeSpan.FromMinutes(15);
    /// <summary>No copy yet: tried this often instead, so the first copy is had soon after D365FO answers.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (Licence Value, DateTimeOffset At)> _licences = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _licenceRefreshing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _licenceTried = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (JsonObject Value, DateTimeOffset At)> _licenseFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _licenseFileTried = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _licenseFileRefreshing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (IReadOnlyDictionary<string, Warehouse> Value, DateTimeOffset At)> _warehouses = new();

    private TokenService T => tokens();

    private Task<JsonObject> Call(string operation, JsonObject request, CancellationToken ct, string path = MiddlewarePath) =>
        T.CallAsync(T.DefaultResource, path, operation, request, ct);

    private static string S(JsonObject o, string name) => o[name] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var n => n.ToJsonString(),
    };

    private static bool B(JsonObject o, string name) => o[name] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : bool.TryParse(v.ToString(), out b) && b);

    private static string Refusal(JsonObject a) => B(a, "Success") ? "" : $"{S(a, "ErrorCode")}: {S(a, "Message")}".Trim(' ', ':');

    /// <summary>RowsJson: a JSON string (as AIF sends it) or an array.</summary>
    private static JsonArray Rows(JsonObject a) => a["RowsJson"] switch
    {
        JsonArray arr => arr,
        JsonValue v when v.TryGetValue<string>(out var s) && s.Trim().Length > 0 => JsonNode.Parse(s) as JsonArray ?? [],
        _ => [],
    };


    /// <summary>
    /// The licence. D365FO never blocks the app (user, 7 Dec 2026): the copy is answered at once however
    /// old, with its own expiry date applied here, and read again in the background once a day (every
    /// 15 minutes while D365FO isn't answering). With no copy at all, D365FO is waited for a few seconds,
    /// then the device is let in on <see cref="Licence.NotYetRead"/> while the read goes on.
    /// </summary>
    public async Task<Licence> LicenceAsync(string company, CancellationToken ct)
    {
        if (_licences.TryGetValue(company, out var l))
        {
            var now = _clock();
            if (now - l.At >= LicenceFresh) _ = ReadInBackground(company, now);
            return Applied(l.Value, now);
        }
        if (ReadInBackground(company, _clock()) is { } read && await Task.WhenAny(read, Task.Delay(FirstReadWait, ct)) == read && read.Result is { } first)
            return Applied(first, _clock());
        return _licences.TryGetValue(company, out var got) ? Applied(got.Value, _clock()) : Licence.NotYetRead;
    }

    /// <summary>One read at a time per company, and not again within <see cref="LicenceRetry"/> of the last try; answers it, or null.</summary>
    private Task<Licence?>? ReadInBackground(string company, DateTimeOffset now)
    {
        if (now - _licenceTried.GetValueOrDefault(company) < (_licences.ContainsKey(company) ? LicenceRetry : FirstRetry) || !_licenceRefreshing.TryAdd(company, 0)) return null;
        _licenceTried[company] = now;
        return Task.Run(async () =>
        {
            try { return (Licence?)await ReadLicenceAsync(company, CancellationToken.None); }
            catch { return null; /* tried again later */ }
            finally { _licenceRefreshing.TryRemove(company, out _); }
        });
    }

    /// <summary>A copy's own expiry date, applied here: a valid copy past it answers as D365FO would (HSMobileOpsLicense::verify).</summary>
    public static Licence Applied(Licence l, DateTimeOffset now) =>
        l.Valid && l.ExpiresUtc is { } e && e < now
            ? l with { Valid = false, ErrorCode = "LICENSE_EXPIRED", Message = $"This app's license expired on {e.UtcDateTime:yyyy-MM-dd}. Contact your administrator." }
            : l;

    /// <summary>When this instance last read the company's licence from D365FO (or was given a kept copy); null when never.</summary>
    public DateTimeOffset? LicenceReadAt(string company) => _licences.TryGetValue(company, out var l) ? l.At : null;

    /// <summary>A copy kept in storage, for an instance that has none yet (after a restart): never replaces a newer one.</summary>
    public void KeepLicence(string company, Licence licence, DateTimeOffset at) =>
        _licences.AddOrUpdate(company, (licence, at), (_, have) => have.At >= at ? have : (licence, at));

    private async Task<Licence> ReadLicenceAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        try
        {
            var a = await Call("licenceStatus", new JsonObject { ["DataAreaId"] = company }, ct);
            var licence = new Licence(B(a, "Success") && B(a, "Valid"),
                ParseExpiry(S(a, "ExpiresUtc")),
                int.TryParse(S(a, "MaxDevices"), out var max) ? max : 0, S(a, "Customer"), S(a, "Message"),
                S(a, "ErrorCode").Length > 0 ? S(a, "ErrorCode") : B(a, "Valid") ? "" : "LICENSE_INVALID");
            _licences[company] = (licence, now);
            return licence;
        }
        catch (Exception x) when (x is UnavailableException or IncompleteReadException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            if (_licences.TryGetValue(company, out var old)) return old.Value;
            throw new UnavailableException("the licence could not be read from D365FO: " + x.Message);
        }
    }

    public async Task<IReadOnlyList<QueuedPosting>> PostQueueAsync(string company, string state, int top, CancellationToken ct)
    {
        var a = await Call("postQueue", new JsonObject { ["DataAreaId"] = company, ["State"] = state, ["Top"] = top }, ct);
        var refusal = Refusal(a);
        if (refusal.Length > 0) throw new UnavailableException(refusal);
        return Rows(a).OfType<JsonObject>().Select(r => new QueuedPosting(S(r, "Id"), S(r, "Kind"), S(r, "Reference"), S(r, "WarehouseId"),
            S(r, "UserName"), S(r, "DeviceId"), S(r, "QueuedUtc"), S(r, "Error"), S(r, "State").Length > 0 ? S(r, "State") : "Failed")).ToList();
    }

    public async Task<string> PostingActionAsync(string company, string id, bool retry, string reason, CancellationToken ct)
    {
        var request = new JsonObject { ["DataAreaId"] = company, ["Id"] = long.TryParse(id, out var recId) ? recId : 0 };
        if (!retry) request["Reason"] = reason;
        return Refusal(await Call(retry ? "retryPosting" : "cancelPosting", request, ct));
    }

    /// <summary>The licence file's expiry as text: ISO, or whatever the file says.</summary>
    public static DateTimeOffset? ParseExpiry(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e
        : DateTimeOffset.TryParseExact(text.Trim(), ["dd/MM/yyyy", "d/M/yyyy", "yyyyMMdd", "dd-MM-yyyy", "dd MMM yyyy", "d MMMM yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out e) ? e : null;

    /// <summary>How long the warehouse and store lists are kept: the Inventory hub switch shows within this.</summary>
    private static readonly TimeSpan WarehouseListAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The warehouses switched on for the Inventory hub (D365FO Warehouse control, HUBWAREHOUSES
    /// feed, user 2 Dec 2026). Null - use every warehouse - while none is switched on, or when
    /// D365FO is older than the switch.
    /// </summary>
    private async Task<HashSet<string>?> HubWarehousesAsync(string company, CancellationToken ct)
    {
        var a = await T.CallAsync(T.DefaultResource, "/api/services/HSMobileOpsServiceGroup/HSMobileOpsSkuPageSvc/", "getSkuPage", new JsonObject
        {
            ["DataAreaId"] = company, ["Feed"] = "HUBWAREHOUSES", ["AfterKey"] = "", ["ChangedSinceUtc"] = "", ["PageSize"] = 5000, ["Warehouse"] = "",
        }, ct);
        if (!B(a, "Success")) return null;
        var ids = (System.Text.Json.Nodes.JsonNode.Parse(a["RowsJson"]?.ToString() ?? "[]") as JsonArray ?? [])
            .Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ids.Count == 0 ? null : ids;
    }

    /// <summary>The company's Inventory hub warehouses, read now. Throws when D365FO can't answer.</summary>
    public async Task<Dictionary<string, Warehouse>> ReadWarehousesAsync(string company, CancellationToken ct)
    {
        var found = new Dictionary<string, Warehouse>(StringComparer.OrdinalIgnoreCase);
        var url = $"{T.DefaultResource}/data/Warehouses?cross-company=true&$filter=dataAreaId eq '{company.ToLowerInvariant().Replace("'", "''")}'" +
                  "&$select=WarehouseId,WarehouseName,OperationalSiteId";
        for (var page = 0; url.Length > 0 && page < 50; page++)
        {
            var a = await T.GetDataAsync(url, ct);
            foreach (var r in (a["value"] as JsonArray ?? []).OfType<JsonObject>())
                found[S(r, "WarehouseId")] = new Warehouse(S(r, "WarehouseId"), S(r, "WarehouseName"), S(r, "OperationalSiteId"));
            url = S(a, "@odata.nextLink");
        }
        if (url.Length > 0) throw IncompleteReadException.Of("Warehouses", 50, found.Count);
        // Only the warehouses the Inventory hub uses: everything the portal and handhelds list
        // comes through here.
        if (await HubWarehousesAsync(company, ct) is { } hub)
            foreach (var id in found.Keys.Where(k => !hub.Contains(k)).ToList()) found.Remove(id);
        return found;
    }

    public async Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        if (_warehouses.TryGetValue(company, out var c) && now - c.At < WarehouseListAge) return c.Value;
        try
        {
            var found = await ReadWarehousesAsync(company, ct);
            _warehouses[company] = (found, now);
            return found;
        }
        catch (Exception x) when (x is UnavailableException or IncompleteReadException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            // Names are a nicety: the switcher shows the IDs until D365FO answers.
            return c.Value ?? new Dictionary<string, Warehouse>();
        }
    }

    private (IReadOnlyList<Worker> Value, DateTimeOffset At)? _workers;
    private readonly ConcurrentDictionary<string, (IReadOnlyList<StoreChoice> Value, DateTimeOffset At)> _stores = new();
    private readonly ConcurrentDictionary<string, (IReadOnlyList<string> Value, DateTimeOffset At)> _locations = new();

    /// <summary>The New count form's Location list: the store's locations, one OData read an hour.</summary>
    public async Task<IReadOnlyList<string>> LocationsAsync(string company, string warehouse, CancellationToken ct)
    {
        var key = (company + "|" + warehouse).ToUpperInvariant();
        var now = _clock();
        if (_locations.TryGetValue(key, out var c) && now - c.At < TimeSpan.FromHours(1)) return c.Value;
        try
        {
            static string Q(string s) => s.Replace("'", "''");
            var filter = $"dataAreaId eq '{Q(company.ToLowerInvariant())}' and WarehouseId eq '{Q(warehouse)}'";
            var list = (await AllAsync($"{T.DefaultResource}/data/WarehouseLocations?cross-company=true&$filter={Uri.EscapeDataString(filter)}&$select=WarehouseLocationId", ct))
                .Select(r => S(r, "WarehouseLocationId")).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToList();
            _locations[key] = (list, now);
            return list;
        }
        catch (Exception x) when (x is UnavailableException or IncompleteReadException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            return c.Value ?? [];
        }
    }

    /// <summary>Every location of the company's warehouses, read now (warehouse, location). Throws when D365FO can't answer.</summary>
    public async Task<List<WarehouseLocation>> ReadLocationsAsync(string company, CancellationToken ct)
    {
        var filter = $"dataAreaId eq '{company.ToLowerInvariant().Replace("'", "''")}'";
        return (await AllAsync($"{T.DefaultResource}/data/WarehouseLocations?cross-company=true&$filter={Uri.EscapeDataString(filter)}&$select=WarehouseId,WarehouseLocationId", ct, pages: 400))
            .Select(r => new WarehouseLocation(S(r, "WarehouseId"), S(r, "WarehouseLocationId")))
            .Where(l => l.Warehouse.Length > 0 && l.Location.Length > 0)
            .DistinctBy(l => (l.Warehouse.ToUpperInvariant(), l.Location.ToUpperInvariant()))
            .OrderBy(l => l.Warehouse, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Location, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The entity a /data/ URL reads, for messages.</summary>
    private static string EntityOf(string url)
    {
        var i = url.IndexOf("/data/", StringComparison.Ordinal);
        var rest = i < 0 ? url : url[(i + 6)..];
        var q = rest.IndexOf('?');
        return q < 0 ? rest : rest[..q];
    }

    /// <summary>
    /// Every page of an OData query (at most 50, or as many as asked). When D365FO still has more
    /// pages after the last one allowed, the read fails rather than pass as complete: a full sync would
    /// otherwise replace a copy with part of it.
    /// </summary>
    private async Task<List<JsonObject>> AllAsync(string url, CancellationToken ct, int pages = 50)
    {
        var rows = new List<JsonObject>();
        var entity = EntityOf(url);
        for (var page = 0; url.Length > 0 && page < pages; page++)
        {
            var a = await T.GetDataAsync(url, ct);
            rows.AddRange((a["value"] as JsonArray ?? []).OfType<JsonObject>());
            url = S(a, "@odata.nextLink");
        }
        if (url.Length > 0) throw IncompleteReadException.Of(entity, pages, rows.Count);
        return rows;
    }

    /// <summary>D365FO's workers, read now. Throws when D365FO can't answer.</summary>
    public async Task<List<Worker>> ReadWorkersAsync(CancellationToken ct) =>
        (await AllAsync($"{T.DefaultResource}/data/Workers?$select=PersonnelNumber,Name", ct))
            .Select(r => new Worker(S(r, "PersonnelNumber"), S(r, "Name"))).Where(w => w.PersonnelNumber.Length > 0)
            .OrderBy(w => w.PersonnelNumber, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<IReadOnlyList<Worker>> WorkersAsync(CancellationToken ct)
    {
        var now = _clock();
        if (_workers is { } c && now - c.At < TimeSpan.FromHours(1)) return c.Value;
        try
        {
            var list = await ReadWorkersAsync(ct);
            _workers = (list, now);
            return list;
        }
        catch (Exception x) when (x is UnavailableException or IncompleteReadException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            return _workers?.Value ?? [];
        }
    }

    /// <summary>The warehouses named by their store where a store uses them, read now. Throws when D365FO can't answer.</summary>
    public async Task<List<StoreChoice>> ReadStoreChoicesAsync(string company, IReadOnlyDictionary<string, Warehouse> warehouses, CancellationToken ct)
    {
        var co = company.ToLowerInvariant().Replace("'", "''");
        // A store's warehouse may be in its legal entity: the store's own warehouse company decides.
        var stores = await AllAsync($"{T.DefaultResource}/data/RetailStores?cross-company=true&$filter=WarehouseLegalEntity eq '{co}'" +
            "&$select=WarehouseId,OperatingUnitPartyNumber,StoreNumber", ct);
        var parties = stores.Select(r => S(r, "OperatingUnitPartyNumber")).Where(p => p.Length > 0).Distinct().ToList();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in parties.Chunk(40))
        {
            var filter = string.Join(" or ", chunk.Select(p => $"PartyNumber eq '{p.Replace("'", "''")}'"));
            foreach (var r in await AllAsync($"{T.DefaultResource}/data/OperatingUnits?$filter={Uri.EscapeDataString(filter)}&$select=PartyNumber,Name", ct))
                names[S(r, "PartyNumber")] = S(r, "Name");
        }
        var storeName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in stores)
            if (S(r, "WarehouseId").Length > 0 && names.TryGetValue(S(r, "OperatingUnitPartyNumber"), out var n) && n.Length > 0)
                storeName.TryAdd(S(r, "WarehouseId"), n);
        var list = warehouses.Values
            .Select(w => storeName.TryGetValue(w.Id, out var n) ? new StoreChoice(w.Id, n, true) : new StoreChoice(w.Id, w.Name, false))
            .OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList();
        return list;
    }

    public async Task<IReadOnlyList<StoreChoice>> StoreChoicesAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        if (_stores.TryGetValue(company, out var c) && now - c.At < WarehouseListAge) return c.Value;
        var warehouses = await WarehousesAsync(company, ct);
        try
        {
            var list = await ReadStoreChoicesAsync(company, warehouses, ct);
            _stores[company] = (list, now);
            return list;
        }
        catch (Exception x) when (x is UnavailableException or IncompleteReadException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            return c.Value ?? warehouses.Values.Select(w => new StoreChoice(w.Id, w.Name, false)).OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>
    /// getLicense: the signed licence file, kept like the licence (user, 7 Dec 2026: D365FO never blocks a
    /// device) - a copy is answered at once however old and read again in the background once a day. With
    /// none yet, D365FO is waited for a few seconds only.
    /// </summary>
    public async Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        JsonObject file;
        if (_licenseFiles.TryGetValue(company, out var f))
        {
            if (now - f.At >= LicenceFresh) _ = ReadLicenseFileInBackground(company, now);
            file = f.Value;
        }
        else if (ReadLicenseFileInBackground(company, now) is { } read && await Task.WhenAny(read, Task.Delay(FirstReadWait, ct)) == read && read.Result is { } first)
            file = first;
        else if (_licenseFiles.TryGetValue(company, out var got))
            file = got.Value;
        else
            throw new UnavailableException("D365FO hasn't answered yet, so the licence file isn't here.");
        var answer = file.DeepClone().AsObject();
        // The clock-rollback check on the device anchors to this: always now, never the cached time.
        answer["ServerUtcNow"] = _clock().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return answer;
    }

    private Task<JsonObject?>? ReadLicenseFileInBackground(string company, DateTimeOffset now)
    {
        if (now - _licenseFileTried.GetValueOrDefault(company) < (_licenseFiles.ContainsKey(company) ? LicenceRetry : FirstRetry) || !_licenseFileRefreshing.TryAdd(company, 0)) return null;
        _licenseFileTried[company] = now;
        return Task.Run(async () =>
        {
            try
            {
                var a = await Call("getLicense", new JsonObject { ["DataAreaId"] = company }, CancellationToken.None, LicensePath);
                _licenseFiles[company] = (a, _clock());
                return (JsonObject?)a;
            }
            catch { return null; /* kept: tried again later */ }
            finally { _licenseFileRefreshing.TryRemove(company, out _); }
        });
    }

    /// <summary>When this instance last read the company's licence file (or was given a kept copy); null when never.</summary>
    public DateTimeOffset? LicenseFileReadAt(string company) => _licenseFiles.TryGetValue(company, out var f) ? f.At : null;

    /// <summary>A licence file kept in storage, for an instance that has none yet: never replaces a newer one.</summary>
    public void KeepLicenseFile(string company, JsonObject file, DateTimeOffset at) =>
        _licenseFiles.AddOrUpdate(company, (file, at), (_, have) => have.At >= at ? have : (file, at));
}
