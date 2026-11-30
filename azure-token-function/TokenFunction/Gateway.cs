// The gateway: every call the handheld makes to D365FO, except item/barcode/variant sync, comes
// here and is passed on unchanged (docs/middleware-spec.md, phase 1) - except what the middleware
// answers itself: bin counts (Counting/CountBinApi.cs) and the hub's own services (Hub/AppApi.cs).
//
//   /api/services/{path}  ->  {D365FO}/api/services/{path}   HSMobileOps custom services only
//   /api/data/{path}      ->  {D365FO}/data/{path}           the OData entities the app reads
//
// The device shows a middleware session (Session.cs), never a D365FO token; the gateway forwards
// with the app registration's token. The answer - status, body, the headers the app reads - goes
// back as D365FO gave it, so the app's error handling (404 = "not deployed", Retry-After, ...) works
// as before. OData next-page links are rewritten to come back through the gateway.
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction;

public sealed record GatewayRequest(
    string Method, string Kind, string Path, string Query, string? Authorization,
    IReadOnlyDictionary<string, string> Headers, Stream? Body, string PublicBase);

public sealed record GatewayAnswer(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body);

public sealed class Gateway(TokenService tokens, SessionTokens sessions, HttpClient http, ILogger logger, Func<DateTimeOffset>? clock = null,
    Counting.CountBinApi? countBins = null, Hub.AppApi? app = null)
{
    public const string ServicesPrefix = "HSMobileOpsServiceGroup/";

    /// <summary>The OData entities the app reads (data/remote/api/D365ODataApi.kt). Nothing else is passed on.</summary>
    public static readonly HashSet<string> Entities = new(StringComparer.OrdinalIgnoreCase)
    {
        "PurchaseOrderHeadersV2", "PurchaseOrderLinesV2", "ProductReceiptLinesV2", "ReleasedProductsV2",
        "TrackingDimensionGroups", "ProductBarcodesV3", "WarehouseLocations", "Warehouses", "WarehousesOnHand",
        "ItemSerialNumbers", "Companies",
    };

    /// <summary>Request headers passed on to D365FO (never Authorization or Host).</summary>
    private static readonly string[] ForwardRequestHeaders = ["Accept", "Prefer", "OData-Version", "OData-MaxVersion", "If-Match", "X-Company"];

    /// <summary>Response headers passed back to the app.</summary>
    private static readonly string[] ForwardResponseHeaders = ["Content-Type", "Retry-After", "ETag", "OData-Version", "Preference-Applied"];

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Is this path one the gateway passes on?</summary>
    public static bool Allowed(string kind, string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains("..") || path.Contains('\\') || path.Contains("//")) return false;
        if (kind == "services")
            return path.StartsWith(ServicesPrefix, StringComparison.Ordinal) && path.Count(c => c == '/') == 2;
        if (kind == "data")
        {
            var end = path.IndexOfAny(['(', '/', '?']);
            return Entities.Contains(end < 0 ? path : path[..end]);
        }
        return false;
    }

    /// <summary>OData next-page links point at D365FO; the app must follow them through the gateway.</summary>
    public static string RewriteLinks(string body, string resource, string publicBase) =>
        body.Replace(resource + "/data/", publicBase.TrimEnd('/') + "/api/data/", StringComparison.OrdinalIgnoreCase);

    public async Task<GatewayAnswer> ForwardAsync(GatewayRequest req, CancellationToken ct)
    {
        var auth = req.Authorization ?? "";
        var session = sessions.Check(auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null, _clock());
        if (session is null)
            return Error(401, "SESSION_INVALID", "The middleware session is missing or has expired. Get a new one from /api/session.");
        if (!Allowed(req.Kind, req.Path))
            return Error(404, "NOT_ALLOWED", "The middleware does not pass this call on.");
        if (tokens.Allowed(session.Resource) is null)
            return Error(403, "UNKNOWN_ENVIRONMENT", "This middleware does not serve that D365FO environment.");

        string token;
        try
        {
            var device = await tokens.DeviceStateAsync(session.DeviceId, ct);
            if (!device.Ok)
                return Error(403, device.ErrorCode == "DEVICE_UNKNOWN" ? "DEVICE_INACTIVE" : device.ErrorCode, device.Message);
            // Bin counts live in the middleware: answered here, not passed on.
            if (countBins is not null && req.Kind == "services" && req.Path.StartsWith(Counting.CountBinApi.Prefix, StringComparison.Ordinal))
                return await countBins.HandleAsync(session, req.Path[Counting.CountBinApi.Prefix.Length..], await Read(req.Body, ct), ct);
            // Users, sessions, menus, licence, device work, sign-in log, feedback: the hub is their master.
            if (app is not null && req.Kind == "services" && Hub.AppApi.Handles(req.Path))
                return await app.HandleAsync(session, req.Path, await Read(req.Body, ct), ct);
            token = await tokens.ForwardTokenAsync(session.DeviceId, session.Resource, ct);
        }
        catch (ThrottledException e)
        {
            return Error(429, "BUSY", "The middleware is busy. Try again shortly.", e.RetryAfter);
        }
        catch (UnavailableException e)
        {
            return Error(503, "D365_UNAVAILABLE", $"D365FO could not be reached: {e.Message}");
        }

        var target = session.Resource + (req.Kind == "services" ? "/api/services/" : "/data/") + req.Path + req.Query;
        using var message = new HttpRequestMessage(new HttpMethod(req.Method), target);
        if (req.Body is not null && req.Method is not ("GET" or "HEAD" or "DELETE"))
        {
            message.Content = new StreamContent(req.Body);
            message.Content.Headers.TryAddWithoutValidation("Content-Type", req.Headers.GetValueOrDefault("Content-Type") ?? "application/json");
        }
        foreach (var name in ForwardRequestHeaders)
            if (req.Headers.TryGetValue(name, out var value)) message.Headers.TryAddWithoutValidation(name, value);
        message.Headers.Authorization = new("Bearer", token);
        message.Headers.TryAddWithoutValidation("X-HSMO-Device", session.DeviceId);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("gateway {Path}: D365FO unreachable: {Error}", req.Path, e.Message);
            return Error(503, "D365_UNAVAILABLE", "D365FO could not be reached.");
        }
        using (response)
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (req.Kind == "data" && body.Length > 0)
                body = Encoding.UTF8.GetBytes(RewriteLinks(Encoding.UTF8.GetString(body), session.Resource, req.PublicBase));
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in ForwardResponseHeaders)
            {
                if (response.Headers.TryGetValues(name, out var v) || response.Content.Headers.TryGetValues(name, out v))
                    headers[name] = string.Join(",", v);
            }
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                logger.LogWarning("gateway {Path} device={Device}: D365FO answered {Status}", req.Path, session.DeviceId, (int)response.StatusCode);
            return new GatewayAnswer((int)response.StatusCode, headers, body);
        }
    }

    private static async Task<byte[]> Read(Stream? body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        if (body is not null) await body.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static GatewayAnswer Error(int status, string code, string message, int retryAfter = 0)
    {
        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        if (retryAfter > 0) headers["Retry-After"] = retryAfter.ToString();
        var body = new System.Text.Json.Nodes.JsonObject { ["Success"] = false, ["ErrorCode"] = code, ["Message"] = message };
        return new GatewayAnswer(status, headers, Encoding.UTF8.GetBytes(body.ToJsonString()));
    }
}
