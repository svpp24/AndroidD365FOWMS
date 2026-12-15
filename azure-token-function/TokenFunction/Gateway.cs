// The gateway: every call the handheld makes to D365FO, except item/barcode/variant sync, comes
// here and is passed on (docs/middleware-spec.md, phase 1) - except what the middleware answers
// itself: bin counts (Counting/CountBinApi.cs) and the hub's own services (Hub/AppApi.cs).
//
//   /api/services/{path}  ->  {D365FO}/api/services/{path}   only the operations in ForwardOperations
//   /api/data/{path}      ->  {D365FO}/data/{path}           the OData entities the app reads, GET only
//
// Every service call passed on carries _request.CallerJson: who the middleware vouches the call is
// for (Hub/AppApi.cs CallerJsonAsync, docs/middleware-v2.md). Whatever the device put there is
// overwritten; D365FO trusts only this.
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
    Counting.CountBinApi? countBins = null, Hub.AppApi? app = null, Sku.SkuCache? sku = null, Sku.SkuLookups? lookups = null, Orders.OrderCopy? orders = null, Postings.Outbox? outbox = null)
{
    public const string ServicesPrefix = "HSMobileOpsServiceGroup/";

    /// <summary>The OData entities the app reads (data/remote/api/D365ODataApi.kt). Nothing else is passed on.</summary>
    public static readonly HashSet<string> Entities = new(StringComparer.OrdinalIgnoreCase)
    {
        "PurchaseOrderHeadersV2", "PurchaseOrderLinesV2", "ProductReceiptLinesV2", "ReleasedProductsV2",
        "TrackingDimensionGroups", "ProductBarcodesV3", "WarehouseLocations", "Warehouses", "WarehousesOnHand",
        "ItemSerialNumbers", "Companies",
    };

    /// <summary>
    /// Plan step 7 (13 Dec 2026): no D365FO service is passed on as a whole any more. Every operation a
    /// device may reach is named in <see cref="ForwardOperations"/>, and each is answered by the middleware
    /// (copies, outbox) or asked of D365FO by it for a reason: live stock and price, a copy not built yet
    /// or missed, the order line pick. Anything else is NOT_ALLOWED. HSMobileOpsMiddlewareSvc,
    /// HSMobileOpsCountJournalSvc and HSMobileOpsDeviceSetupSvc are the middleware's own, never a device's.
    /// </summary>
    public static IEnumerable<string> ForwardServices => ForwardOperations.Select(o => o[..o.IndexOf('/')]).Distinct();

    /// <summary>
    /// Lookups: a worker waits on these, so D365FO gets <see cref="LookupWait"/>, not the long wait postings
    /// get (user, 7 Dec 2026: a slow D365FO must not hang the app).
    /// </summary>
    public static readonly HashSet<string> LookupServices = new(StringComparer.Ordinal)
    {
        "HSMobileOpsInquirySvc", "HSMobileOpsItemSvc", "HSMobileOpsPriceCheckSvc", "HSMobileOpsPurchListSvc", "HSMobileOpsSkuPageSvc",
        "HSMobileOpsTransferListSvc", "HSMobileOpsUnitSvc", "HSMobileOpsInventJournalSvc",
    };

    public static readonly TimeSpan LookupWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// What stays live (user, 1 Dec 2026: on-hand and price are asked of D365FO at the moment, nothing
    /// stored; plan step 2, 13 Dec 2026). Everything else the app calls is answered from the
    /// middleware's copies and outbox. Answers are kept <see cref="LiveKeep"/> for repeat scans.
    /// </summary>
    public static readonly HashSet<string> LiveOperations = new(StringComparer.Ordinal)
    {
        "HSMobileOpsInquirySvc/getOnHand", "HSMobileOpsInquirySvc/getLocationOnHand",
        "HSMobileOpsInquirySvc/validateBatch", "HSMobileOpsInquirySvc/validateSerial", "HSMobileOpsInquirySvc/validateLocation",
        "HSMobileOpsPriceCheckSvc/checkPrice", "HSMobileOpsOrderCreateSvc/getStock", "HSMobileOpsOrderCreateSvc/priceLines",
    };

    public static readonly TimeSpan LiveKeep = TimeSpan.FromSeconds(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, GatewayAnswer Answer)> _live = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<GatewayAnswer>> _liveRunning = new();

    /// <summary>The operations a device may reach in D365FO's services (the app's own list, ApiServices), and why.</summary>
    public static readonly HashSet<string> ForwardOperations = new(StringComparer.Ordinal)
    {
        // Live (LiveOperations): asked at the moment, kept 10 seconds.
        "HSMobileOpsInquirySvc/getOnHand", "HSMobileOpsInquirySvc/getLocationOnHand", "HSMobileOpsInquirySvc/validateBatch",
        "HSMobileOpsInquirySvc/validateSerial", "HSMobileOpsInquirySvc/validateLocation", "HSMobileOpsPriceCheckSvc/checkPrice",
        "HSMobileOpsOrderCreateSvc/getStock", "HSMobileOpsOrderCreateSvc/priceLines",
        // The item, unit and vendor copy (Sku/SkuLookups.cs); D365FO only until the copy is built.
        "HSMobileOpsItemSvc/getItem", "HSMobileOpsItemSvc/getBarcode", "HSMobileOpsItemSvc/getWarehouses", "HSMobileOpsUnitSvc/getItemUnits",
        "HSMobileOpsOrderCreateSvc/getOrderItem", "HSMobileOpsOrderCreateSvc/listVendors", "HSMobileOpsOrderCreateSvc/listApprovedVendorRules",
        "HSMobileOpsOrderCreateSvc/listVendorItems", "HSMobileOpsOrderCreateSvc/listReturnReasons",
        // The item sync (Sku/SkuCache.cs).
        "HSMobileOpsSkuPageSvc/getSkuPage", "HSMobileOpsSkuPageSvc/getSkuSnapshot", "HSMobileOpsSkuPageSvc/getSkuSnapshotPart",
        // Open orders (Orders/OrderCopy.cs): kept 5 minutes, read on miss.
        "HSMobileOpsPurchListSvc/getOpenOrders", "HSMobileOpsPurchListSvc/getOrdersForDate", "HSMobileOpsReceivingSvc/getPurchaseOrder",
        "HSMobileOpsReceivingSvc/getLinesForItem", "HSMobileOpsOrderCreateSvc/getPurchaseOrder", "HSMobileOpsOrderCreateSvc/listPurchaseOrdersToConfirm",
        "HSMobileOpsTransferListSvc/listTransferOrders", "HSMobileOpsTransferSvc/getTransferOrder", "HSMobileOpsTransferSvc/getLinesForItem",
        // The outbox (Postings/Outbox.cs): saved and answered by the middleware, handed to D365FO by it.
        "HSMobileOpsPostingSvc/postProductReceipt", "HSMobileOpsPostingSvc/postTransferShipment", "HSMobileOpsPostingSvc/postTransferReceipt",
        "HSMobileOpsPostingSvc/getQueueStatus", "HSMobileOpsPostingSvc/processPending",
        "HSMobileOpsOrderCreateSvc/createPurchaseOrder", "HSMobileOpsOrderCreateSvc/createTransferOrder",
        "HSMobileOpsOrderCreateSvc/createPurchaseReturn", "HSMobileOpsOrderCreateSvc/confirmPurchaseOrder",
        "HSMobileOpsInventJournalSvc/createAdjustment", "HSMobileOpsInventJournalSvc/createBomJournal", "HSMobileOpsInventJournalSvc/createBreakdown",
        // The kits a worker may assemble and the breakdown formulas (asked of D365FO, kept 5 minutes by the portal; the app asks when it opens the screen).
        "HSMobileOpsInventJournalSvc/listBoms", "HSMobileOpsInventJournalSvc/listBreakdowns",
        // Passed on as it is: a transfer line picked while the worker stands at it (answers at once, never kept).
        "HSMobileOpsPostingSvc/pickTransferLine",
        // The licence file (also the hub's own, Hub/AppApi.cs).
        "HSMobileOpsLicenseSvc/getLicense",
    };

    /// <summary>Request headers passed on to D365FO (never Authorization or Host).</summary>
    private static readonly string[] ForwardRequestHeaders = ["Accept", "Prefer", "OData-Version", "OData-MaxVersion", "If-Match", "X-Company"];

    /// <summary>Response headers passed back to the app.</summary>
    private static readonly string[] ForwardResponseHeaders = ["Content-Type", "Retry-After", "ETag", "OData-Version", "Preference-Applied"];

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>
    /// Is this path one the gateway takes? Services: the hub's own (AppApi), bin counts (CountBinApi),
    /// and the D365FO services in ForwardServices / ForwardOperations. Anything else is NOT_ALLOWED.
    /// </summary>
    public static bool Allowed(string kind, string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains("..") || path.Contains('\\') || path.Contains("//")) return false;
        if (kind == "services")
        {
            if (!path.StartsWith(ServicesPrefix, StringComparison.Ordinal)) return false;
            var parts = path[ServicesPrefix.Length..].Split('/');
            if (parts.Length != 2 || !parts.All(p => p.Length > 0 && p.All(char.IsAsciiLetterOrDigit))) return false;
            return Hub.AppApi.Handles(path) || path.StartsWith(Counting.CountBinApi.Prefix, StringComparison.Ordinal)
                || ForwardOperations.Contains(parts[0] + "/" + parts[1]);
        }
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
        if (!Allowed(req.Kind, req.Path) || (req.Kind == "data" && req.Method is not ("GET" or "HEAD")))
            return Error(404, "NOT_ALLOWED", "The middleware does not pass this call on.");
        if (tokens.Allowed(session.Resource) is null)
            return Error(403, "UNKNOWN_ENVIRONMENT", "This middleware does not serve that D365FO environment.");

        string token;
        byte[]? serviceBody = null;
        string? liveKey = null;
        string? orderKey = null;
        Orders.OrderAnswer? orderCopy = null;
        try
        {
            var device = await ServerTiming.Time("device", () => tokens.DeviceStateAsync(session.DeviceId, ct));
            if (!device.Ok)
                return Error(403, device.ErrorCode == "DEVICE_UNKNOWN" ? "DEVICE_INACTIVE" : device.ErrorCode, device.Message);
            // Bin counts live in the middleware: answered here, not passed on.
            if (countBins is not null && req.Kind == "services" && req.Path.StartsWith(Counting.CountBinApi.Prefix, StringComparison.Ordinal))
                return await ServerTiming.Time("counts", async () => await countBins.HandleAsync(session, req.Path[Counting.CountBinApi.Prefix.Length..], await Read(req.Body, ct), ct));
            // The item sync (snapshot, its files, change pages): from the middleware's cache, so a
            // hundred handhelds cost D365FO one copy (Sku/SkuCache.cs). Null = passed on as before.
            if (sku is not null && req.Kind == "services" && req.Path.StartsWith(Sku.SkuCache.Prefix, StringComparison.Ordinal)
                && Sku.SkuCache.Handles(req.Path[Sku.SkuCache.Prefix.Length..]))
            {
                var raw = await Read(req.Body, ct);
                System.Text.Json.Nodes.JsonNode? parsed = null;
                try { parsed = raw.Length == 0 ? null : System.Text.Json.Nodes.JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { }
                if (parsed?["_request"] is System.Text.Json.Nodes.JsonObject skuRequest
                    && await sku.HandleAsync(session.Resource, req.Path[Sku.SkuCache.Prefix.Length..], skuRequest, ct, session.DeviceId) is { } skuAnswer)
                    return new GatewayAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, Encoding.UTF8.GetBytes(skuAnswer.ToJsonString()));
                req = req with { Body = new MemoryStream(raw) };
            }
            // Users, sessions, menus, licence, device work, sign-in log, feedback: the hub is their master.
            if (app is not null && req.Kind == "services" && Hub.AppApi.Handles(req.Path))
                return await ServerTiming.Time("hub", async () => await app.HandleAsync(session, req.Path, await Read(req.Body, ct), ct));
            // Item, barcode, unit, order-item, warehouse, vendor and return-reason lookups: from the middleware's
            // copies (phase 2, 1 Dec 2026). Null = the copies are not ready yet: passed on as before.
            if (lookups is not null && req.Kind == "services" && req.Path.StartsWith(ServicesPrefix, StringComparison.Ordinal)
                && Sku.SkuLookups.Handles(req.Path[ServicesPrefix.Length..]))
            {
                var raw = await Read(req.Body, ct);
                System.Text.Json.Nodes.JsonNode? parsed = null;
                try { parsed = raw.Length == 0 ? null : System.Text.Json.Nodes.JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { }
                if (parsed?["_request"] is System.Text.Json.Nodes.JsonObject lookupRequest
                    && await ServerTiming.Time("lookup", () => lookups.HandleAsync(session.Resource, req.Path[ServicesPrefix.Length..], lookupRequest, ct, device.Device?.LastWarehouse ?? "")) is { } found)
                    return new GatewayAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, Encoding.UTF8.GetBytes(found.ToJsonString()));
                req = req with { Body = new MemoryStream(raw) };
            }
            // Who the call is for: the middleware says, never the device.
            if (req.Kind == "services")
            {
                var rawBody = await Read(req.Body, ct);
                if (LiveOperations.Contains(req.Path[ServicesPrefix.Length..]))
                    liveKey = session.Resource + "|" + req.Path + "|" + Encoding.UTF8.GetString(rawBody);
                serviceBody = await ServerTiming.Time("caller", async () => await WithCallerAsync(rawBody, session, ct));
                var operation = req.Path[ServicesPrefix.Length..];
                // Postings and order creations (plan steps 5-6): into the middleware's outbox, answered at once.
                if (outbox is not null && serviceBody is not null && Postings.Outbox.Handles(operation)
                    && System.Text.Json.Nodes.JsonNode.Parse(serviceBody)?["_request"] is System.Text.Json.Nodes.JsonObject postRequest)
                {
                    var outboxAnswer = await ServerTiming.Time("outbox", () => outbox.HandleAsync(session.Resource, operation, postRequest, ct));
                    return new GatewayAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, Encoding.UTF8.GetBytes(outboxAnswer.ToJsonString()));
                }
                // Open orders (plan step 3): D365FO's answers kept in the middleware, fresh 5 minutes.
                if (orders is not null && serviceBody is not null && Orders.OrderCopy.Handles(operation)
                    && System.Text.Json.Nodes.JsonNode.Parse(serviceBody)?["_request"] is System.Text.Json.Nodes.JsonObject orderRequest)
                {
                    orderKey = Orders.OrderCopy.Key(session.Resource, operation, orderRequest);
                    orderCopy = await ServerTiming.Time("orders", () => orders.GetAsync(orderKey, ct));
                    if (orderCopy is not null && orders.IsFresh(orderCopy))
                    {
                        orders.Asked(orderKey);
                        return CopyAnswer(orderCopy, false);
                    }
                }
                if (serviceBody is null)
                    return Error(400, "INVALID_REQUEST", "The body must be {\"_request\": {...}}.");
            }
            token = await ServerTiming.Time("token", () => tokens.ForwardTokenAsync(session.DeviceId, session.Resource, ct));
        }
        catch (ThrottledException e)
        {
            return Error(429, "BUSY", "The middleware is busy. Try again shortly.", e.RetryAfter);
        }
        catch (UnavailableException e) when (orderCopy is not null)
        {
            logger.LogWarning("{Event} gateway {Path}: no D365FO token, order copy answered: {Error}", AlertEvents.D365Unreachable, req.Path, e.Message);
            return CopyAnswer(orderCopy, true);
        }
        catch (UnavailableException e)
        {
            logger.LogWarning("{Event} gateway {Path}: no D365FO token: {Error}", AlertEvents.D365Unreachable, req.Path, e.Message);
            return Error(503, "D365_UNAVAILABLE", "Not available right now - try again shortly.");
        }

        if (orderKey is not null && orders is not null)
        {
            var asked = await SendAsync(req, session, serviceBody, token, ct);
            var orderRequest = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(serviceBody!)!["_request"]!;
            if (asked.Status == 200 && await orders.PutAsync(orderKey, session.Resource, req.Path[ServicesPrefix.Length..], orderRequest, asked.Body, ct))
                return asked;
            // D365FO slow or down: the last copy, so work goes on.
            if (orderCopy is not null && (asked.Status >= 500 || asked.Status == 429)) return CopyAnswer(orderCopy, true);
            return asked;
        }
        if (liveKey is null) return await SendAsync(req, session, serviceBody, token, ct);
        // Stock, price and checks (plan step 2): live, but one D365FO call answers every identical
        // question asked at the same moment, and its answer is kept LiveKeep for repeat scans.
        var now = _clock();
        if (_live.TryGetValue(liveKey, out var kept) && now - kept.At < LiveKeep) return kept.Answer;
        var running = _liveRunning.GetOrAdd(liveKey, _ => SendAsync(req, session, serviceBody, token, CancellationToken.None));
        try
        {
            var answer = await running.WaitAsync(ct);
            if (answer.Status == 200) _live[liveKey] = (_clock(), answer);
            if (_live.Count > 5000) foreach (var old in _live.Where(e => _clock() - e.Value.At >= LiveKeep).Select(e => e.Key).ToList()) _live.TryRemove(old, out _);
            return answer;
        }
        finally
        {
            if (running.IsCompleted) _liveRunning.TryRemove(new KeyValuePair<string, Task<GatewayAnswer>>(liveKey, running));
        }
    }

    private async Task<GatewayAnswer> SendAsync(GatewayRequest req, Session session, byte[]? serviceBody, string token, CancellationToken ct)
    {
        var target = session.Resource + (req.Kind == "services" ? "/api/services/" : "/data/") + req.Path + req.Query;
        using var message = new HttpRequestMessage(new HttpMethod(req.Method), target);
        if (serviceBody is not null)
        {
            message.Content = new ByteArrayContent(serviceBody);
            message.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        }
        else if (req.Body is not null && req.Method is not ("GET" or "HEAD" or "DELETE"))
        {
            message.Content = new StreamContent(req.Body);
            message.Content.Headers.TryAddWithoutValidation("Content-Type", req.Headers.GetValueOrDefault("Content-Type") ?? "application/json");
        }
        foreach (var name in ForwardRequestHeaders)
            if (req.Headers.TryGetValue(name, out var value)) message.Headers.TryAddWithoutValidation(name, value);
        message.Headers.Authorization = new("Bearer", token);
        message.Headers.TryAddWithoutValidation("X-HSMO-Device", session.DeviceId);

        HttpResponseMessage response;
        var lookup = req.Kind == "services" && req.Path.Split('/') is { Length: > 1 } parts
            && (LookupServices.Contains(parts[1]) || LiveOperations.Contains(req.Path[ServicesPrefix.Length..])
                || Orders.OrderCopy.Handles(req.Path[ServicesPrefix.Length..]));
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (lookup) wait.CancelAfter(LookupWait);
        try
        {
            response = await ServerTiming.Time("d365", () => http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, wait.Token));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("{Event} gateway {Path}: D365FO unreachable: {Error}", AlertEvents.D365Unreachable, req.Path, e.Message);
            // The worker's words never name D365FO (user, 7 Dec 2026): to them this is the server.
            return Error(503, "D365_UNAVAILABLE", "Not available right now - try again shortly.");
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
            if ((int)response.StatusCode >= 500)
                logger.LogWarning("{Event} gateway {Path} device={Device}: D365FO answered {Status}", AlertEvents.D365Unreachable, req.Path, session.DeviceId, (int)response.StatusCode);
            else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                logger.LogWarning("gateway {Path} device={Device}: D365FO answered {Status}", req.Path, session.DeviceId, (int)response.StatusCode);
            return new GatewayAnswer((int)response.StatusCode, headers, body);
        }
    }

    /// <summary>A kept order answer; X-HSMO-Copy says how old it is when D365FO could not be asked.</summary>
    private static GatewayAnswer CopyAnswer(Orders.OrderAnswer copy, bool stale)
    {
        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        if (stale) headers["X-HSMO-Copy"] = "stale; at=" + copy.At.ToString("o");
        return new GatewayAnswer(200, headers, Encoding.UTF8.GetBytes(copy.Answer));
    }

    /// <summary>The empty caller: no worker. D365FO answers "not signed in" wherever it needs one.</summary>
    public static string EmptyCaller(string deviceId) =>
        new System.Text.Json.Nodes.JsonObject { ["UserId"] = "", ["Active"] = false, ["DeviceId"] = deviceId }.ToJsonString();

    /// <summary>
    /// The body with _request.CallerJson set by the middleware (any CallerJson the device sent, in any
    /// letter case, is dropped first). Null when the body is not {"_request": {...}}.
    /// </summary>
    private async Task<byte[]?> WithCallerAsync(byte[] body, Session session, CancellationToken ct)
    {
        System.Text.Json.Nodes.JsonObject? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(body) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        if (root?["_request"] is not System.Text.Json.Nodes.JsonObject request) return null;
        foreach (var name in request.Select(p => p.Key).Where(k => k.Equals("CallerJson", StringComparison.OrdinalIgnoreCase)).ToList())
            request.Remove(name);
        request["CallerJson"] = app is null ? EmptyCaller(session.DeviceId) : await app.CallerJsonAsync(session, request, ct);
        return Encoding.UTF8.GetBytes(root.ToJsonString());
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
