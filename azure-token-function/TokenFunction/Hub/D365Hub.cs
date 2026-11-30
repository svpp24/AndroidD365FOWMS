// What the hub asks D365FO (docs/middleware-v2.md section 1): the licence, the post queue, the
// one-off import, warehouse names, and the licence file the app checks itself. D365FO stays the
// master of all of these; the hub keeps short-lived copies.
//
//   HSMobileOpsMiddlewareSvc  licenceStatus, exportTable, postQueue, retryPosting, cancelPosting
//   HSMobileOpsLicenseSvc     getLicense (the licence key and certificate, passed to the app as they are)
//   /data/Warehouses          warehouse names for the warehouse switcher
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Hub;

public sealed record Licence(bool Valid, DateTimeOffset? ExpiresUtc, int MaxDevices, string Customer, string Message, string ErrorCode);

public sealed record ExportPage(IReadOnlyList<JsonObject> Rows, long NextRecId, bool HasMore);

public sealed record QueuedPosting(string Id, string Kind, string Reference, string WarehouseId, string UserName, string DeviceId,
    string QueuedUtc, string Error, string State);

public sealed record Warehouse(string Id, string Name, string SiteId);

public interface ID365Hub
{
    /// <summary>The licence, at most 5 minutes old. Throws UnavailableException when D365FO can't say and nothing recent is known.</summary>
    Task<Licence> LicenceAsync(string company, CancellationToken ct);
    Task<ExportPage> ExportAsync(string table, long afterRecId, int pageSize, CancellationToken ct);
    Task<IReadOnlyList<QueuedPosting>> PostQueueAsync(string company, string state, int top, CancellationToken ct);
    /// <summary>retryPosting / cancelPosting. Answers blank, or D365FO's refusal as "CODE: message".</summary>
    Task<string> PostingActionAsync(string company, string id, bool retry, string reason, CancellationToken ct);
    /// <summary>The company's warehouses by ID, at most a day old; empty when D365FO can't say.</summary>
    Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct);
    /// <summary>HSMobileOpsLicenseSvc/getLicense's answer, at most 5 minutes old.</summary>
    Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct);
}

public sealed class D365Hub(Func<TokenService> tokens, Func<DateTimeOffset>? clock = null) : ID365Hub
{
    public const string MiddlewarePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsMiddlewareSvc/";
    public const string LicensePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsLicenseSvc/";
    public static readonly TimeSpan LicenceFresh = TimeSpan.FromMinutes(5);
    /// <summary>D365FO down: the last answer is still used for this long, so devices keep working through a short outage.</summary>
    public static readonly TimeSpan LicenceStale = TimeSpan.FromHours(24);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private (Licence Value, DateTimeOffset At)? _licence;
    private (JsonObject Value, DateTimeOffset At)? _licenseFile;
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

    public async Task<Licence> LicenceAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        if (_licence is { } l && now - l.At < LicenceFresh) return l.Value;
        try
        {
            var a = await Call("licenceStatus", new JsonObject { ["DataAreaId"] = company }, ct);
            var licence = new Licence(B(a, "Success") && B(a, "Valid"),
                ParseExpiry(S(a, "ExpiresUtc")),
                int.TryParse(S(a, "MaxDevices"), out var max) ? max : 0, S(a, "Customer"), S(a, "Message"),
                S(a, "ErrorCode").Length > 0 ? S(a, "ErrorCode") : B(a, "Valid") ? "" : "LICENSE_INVALID");
            _licence = (licence, now);
            return licence;
        }
        catch (Exception x) when (x is UnavailableException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            if (_licence is { } old && now - old.At < LicenceStale) return old.Value;
            throw new UnavailableException("the licence could not be read from D365FO: " + x.Message);
        }
    }

    public async Task<ExportPage> ExportAsync(string table, long afterRecId, int pageSize, CancellationToken ct)
    {
        var a = await Call("exportTable", new JsonObject { ["Table"] = table, ["AfterRecId"] = afterRecId, ["PageSize"] = pageSize }, ct);
        var refusal = Refusal(a);
        if (refusal.Length > 0) throw new UnavailableException(refusal);
        return new ExportPage(Rows(a).OfType<JsonObject>().ToList(), long.TryParse(S(a, "NextRecId"), out var next) ? next : 0, B(a, "HasMore"));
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

    public async Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        if (_warehouses.TryGetValue(company, out var c) && now - c.At < TimeSpan.FromDays(1)) return c.Value;
        try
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
            _warehouses[company] = (found, now);
            return found;
        }
        catch (Exception x) when (x is UnavailableException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            // Names are a nicety: the switcher shows the IDs until D365FO answers.
            return c.Value ?? new Dictionary<string, Warehouse>();
        }
    }

    public async Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct)
    {
        var now = _clock();
        if (_licenseFile is not { } f || now - f.At >= LicenceFresh)
        {
            var a = await Call("getLicense", new JsonObject { ["DataAreaId"] = company }, ct, LicensePath);
            _licenseFile = f = (a, now);
        }
        var answer = f.Value.DeepClone().AsObject();
        // The clock-rollback check on the device anchors to this: always now, never the cached time.
        answer["ServerUtcNow"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return answer;
    }
}
