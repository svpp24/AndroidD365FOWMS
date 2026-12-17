// The middleware - runs in the CUSTOMER's Azure tenant (../README.md). Handhelds set up with a
// device setup code never hold a D365FO token or a client secret: they get a middleware session
// and every call goes through the gateway.
//
//   POST /api/register  - a new device: setup code + its public key (the middleware's device registry)
//   POST /api/backup    - a deactivated device's signed, last copy of its unsent work (the hub's device work)
//   POST /api/session   - a signed request from a set-up device -> {"session", "expires_in"} for the gateway
//   GET  /api/portal/*      - the portal (React, from wwwroot/portal)
//   *    /api/portal-api/*  - its API (Portal/PortalApi.cs, docs/portal-api.md)
//   The hub's own services (users, sessions, menus, licence, device work, sign-in log, feedback)
//   are answered through the gateway (Hub/AppApi.cs); its portal pages are Portal/HubAdmin.cs.
//   *    /api/services/*, /api/data/*  - the gateway: the app's D365FO calls, passed on (Gateway.cs)
//   *    /api/backup-admin/*  - backups and restore, function key only (Backup/BackupAdmin.cs, restore.ps1)
//   timer nonceCleanup  - hourly, drops replay-check rows older than an hour
//   timer backupDaily   - 02:10 UTC, every Hsmo* table and hsmo-hub to the backup container (Backup/Backup.cs)
//
// Anonymous on purpose: devices have no secret to send. register needs a valid one-off setup
// code; session needs a request signed with the key the middleware holds for an active device.
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction;

public sealed class Functions(Lazy<TokenService> service, Lazy<TableNonces> nonces, Lazy<SessionTokens> sessions, Lazy<Gateway> gateway,
    Lazy<Counting.CountService> counts, Lazy<Portal.PortalApi> portal, ILogger<Functions> logger, Lazy<Sku.SkuBuilder> skuBuilder,
    Lazy<Cleanup.CleanupService> cleanup, Lazy<Users.UserDirectory> users, Lazy<Counting.HazardApi> hazard, Lazy<HsMobileOps.TokenFunction.Backup.BackupService> backup,
    Lazy<Hub.ID365Hub> d365, Lazy<Orders.OrderCopy> orders, Lazy<Postings.Outbox> outbox, Lazy<Postings.Callback> callback,
    Lazy<Counting.SavedCounts> savedCounts, Lazy<Counting.Suggestions> suggestions)
{
    /// <summary>D365FO's report of a posting's outcome, signed with the key the middleware gave it (Postings/Outbox.cs).</summary>
    public const string PortalCsp = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; "
        + "font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    [Function("postingResult")]
    public async Task<HttpResponseData> PostingResult(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "postings/result")] HttpRequestData req, CancellationToken ct)
    {
        var body = await new StreamReader(req.Body).ReadToEndAsync(ct);
        var signature = req.Headers.TryGetValues("X-HSMO-Signature", out var v) ? v.FirstOrDefault() : null;
        var (status, message) = await outbox.Value.ReportAsync(await callback.Value.KeyAsync(ct), body, signature, ct);
        var response = req.CreateResponse((System.Net.HttpStatusCode)status);
        await response.WriteStringAsync(message, ct);
        return response;
    }

    /// <summary>
    /// Every minute: postings waiting to be handed to D365FO, and postings not heard about asked of
    /// D365FO; D365FO is given the report URL and key once a day.
    /// </summary>
    [Function("outboxSweep")]
    public async Task OutboxSweep([TimerTrigger("0 */1 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var companies = (await counts.Value.CompaniesAsync(ct)).Concat(await users.Value.CompaniesAsync(ct)).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        var host = Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME");
        if (!string.IsNullOrEmpty(host))
            foreach (var company in companies)
                await callback.Value.GiveAsync(service.Value.DefaultResource, company, $"https://{host}/api/postings/result", ct);
        var n = await outbox.Value.SweepAsync(companies, ct);
        if (n > 0) logger.LogInformation("outbox: {Count} posting(s) handed over or heard about", n);
    }

    /// <summary>Every 5 minutes: the open-order answers in use read again, one at a time (Orders/OrderCopy.cs).</summary>
    [Function("orderRefresh")]
    public async Task OrderRefresh([TimerTrigger("0 2-59/5 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var n = await orders.Value.RefreshAsync(TimeSpan.FromMinutes(4), ct);
        if (n > 0) logger.LogInformation("order copy: {Answers} answer(s) read again", n);
    }

    [Function("register")]
    public Task<HttpResponseData> Register(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "register")] HttpRequestData req, CancellationToken ct) =>
        HandleAsync(req, "register", ct);

    /// <summary>A deactivated device's last copy of its unsent work (TokenService.BackupAsync).</summary>
    [Function("backup")]
    public Task<HttpResponseData> Backup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "backup")] HttpRequestData req, CancellationToken ct) =>
        HandleAsync(req, "backup", ct);

    /// <summary>A middleware session for the gateway (TokenService.SessionAsync).</summary>
    [Function("session")]
    public Task<HttpResponseData> Session(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "session")] HttpRequestData req, CancellationToken ct) =>
        HandleAsync(req, "session", ct);

    /// <summary>Hazard counts from an outside system (Counting/HazardApi.cs), signed in with its own Entra app.</summary>
    [Function("hazardCount")]
    public async Task<HttpResponseData> HazardCount(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "counts/hazard/{*reference}")] HttpRequestData req, string? reference, CancellationToken ct)
    {
        var query = System.Web.HttpUtility.ParseQueryString(req.Url.Query);
        var q = query.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => query[k] ?? "", StringComparer.OrdinalIgnoreCase);
        var answer = await hazard.Value.HandleAsync(req.Method.ToUpperInvariant(), reference ?? "", q,
            req.Headers.TryGetValues("Authorization", out var a) ? a.FirstOrDefault() : null, await new StreamReader(req.Body).ReadToEndAsync(ct), ct);
        var response = req.CreateResponse((HttpStatusCode)answer.Status);
        response.Headers.Add("Content-Type", "application/json");
        await response.WriteStringAsync(JsonSerializer.Serialize(answer.Body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), ct);
        return response;
    }

    [Function("gatewayServices")]
    public Task<HttpResponseData> GatewayServices(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "services/{*path}")] HttpRequestData req, string path, CancellationToken ct) =>
        ForwardAsync(req, "services", path, ct);

    [Function("gatewayData")]
    public Task<HttpResponseData> GatewayData(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "patch", "put", "delete", Route = "data/{*path}")] HttpRequestData req, string path, CancellationToken ct) =>
        ForwardAsync(req, "data", path, ct);

    private async Task<HttpResponseData> ForwardAsync(HttpRequestData req, string kind, string path, CancellationToken ct)
    {
        Gateway gw;
        try
        {
            gw = gateway.Value;
        }
        catch (Exception e)
        {
            logger.LogError(e, "gateway is not configured");
            return await WriteAsync(req, new Result(503, new JsonObject { ["Success"] = false, ["ErrorCode"] = "NOT_CONFIGURED", ["Message"] = "The middleware is not configured." }));
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in req.Headers) headers[h.Key] = string.Join(",", h.Value);
        var publicBase = req.Url.GetLeftPart(UriPartial.Authority);
        ServerTiming.Begin();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var answer = await gw.ForwardAsync(new GatewayRequest(req.Method.ToUpperInvariant(), kind, path ?? "", req.Url.Query,
            headers.GetValueOrDefault("Authorization"), headers, req.Body, publicBase), ct);
        var response = req.CreateResponse((HttpStatusCode)answer.Status);
        foreach (var (name, value) in answer.Headers) response.Headers.TryAddWithoutValidation(name, value);
        response.Headers.TryAddWithoutValidation("Server-Timing", ServerTiming.Header(watch.Elapsed.TotalMilliseconds));
        await response.Body.WriteAsync(answer.Body, ct);
        return response;
    }

    [Function("portalApi")]
    public async Task<HttpResponseData> PortalApi(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "portal-api/{*path}")] HttpRequestData req, string path, CancellationToken ct)
    {
        Portal.PortalApi api;
        try { api = portal.Value; }
        catch (Exception e)
        {
            logger.LogError(e, "portal is not configured");
            return await WriteAsync(req, new Result(503, new JsonObject { ["success"] = false, ["errorCode"] = "NOT_CONFIGURED", ["message"] = "The middleware is not configured." }));
        }
        var query = System.Web.HttpUtility.ParseQueryString(req.Url.Query);
        var q = query.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => query[k] ?? "", StringComparer.OrdinalIgnoreCase);
        var cookie = req.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : null;
        var type = req.Headers.TryGetValues("Content-Type", out var t) ? t.FirstOrDefault() ?? "" : "";
        var answer = await api.HandleAsync(new Portal.PortalRequest(req.Method, path ?? "", q, cookie, await req.ReadAsStringAsync() ?? "", type,
            req.Url.GetLeftPart(UriPartial.Authority), req.Headers.TryGetValues("X-Portal-Idle", out var idle) ? idle.FirstOrDefault() : null), ct);
        // Reads that answer the same as last time are not sent again (performance test 6 Dec 2026: a 2,500-bin count's
        // page refreshes downloaded 1.2 MB each time): an ETag of the answer, and 304 when the browser already has it.
        var tag = req.Method == "GET" && answer.Status == 200 && answer.Body.Length > 1024
            ? "\"" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(answer.Body), 0, 18) + "\"" : null;
        var same = tag is not null && req.Headers.TryGetValues("If-None-Match", out var seen) && seen.Any(v => v.Split(',').Any(x => x.Trim() == tag));
        var response = req.CreateResponse(same ? HttpStatusCode.NotModified : (HttpStatusCode)answer.Status);
        foreach (var (name, value) in answer.Headers) response.Headers.TryAddWithoutValidation(name, value);
        response.Headers.TryAddWithoutValidation("Cache-Control", tag is null ? "no-store" : "private, no-cache");
        if (tag is not null) response.Headers.TryAddWithoutValidation("ETag", tag);
        if (same) return response;
        // Large answers go gzipped (user, 5 Dec 2026: "why is the portal taking long to load").
        var body = answer.Body;
        if (body.Length > 1024 && AcceptsGzip(req) && !answer.Headers.Any(h => h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)))
        {
            body = Gzip(body, System.IO.Compression.CompressionLevel.Fastest);
            response.Headers.TryAddWithoutValidation("Content-Encoding", "gzip");
            response.Headers.TryAddWithoutValidation("Vary", "Accept-Encoding");
        }
        await response.Body.WriteAsync(body, ct);
        return response;
    }

    /// <summary>The portal's files. Unknown paths get index.html (the app's own pages).</summary>
    [Function("portalFiles")]
    public async Task<HttpResponseData> PortalFiles(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "portal/{*path}")] HttpRequestData req, string? path, CancellationToken ct)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot", "portal"));
        var rel = (path ?? "").Replace('\\', '/').TrimStart('/');
        var file = rel.Length == 0 || rel.Contains("..") ? "" : Path.GetFullPath(Path.Combine(root, rel));
        var isFile = file.Length > 0 && file.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(file);
        if (!isFile) file = Path.Combine(root, "index.html");
        if (!File.Exists(file)) return req.CreateResponse(HttpStatusCode.NotFound);
        var response = req.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml", ".png" => "image/png", ".ico" => "image/x-icon", ".json" => "application/json", ".woff2" => "font/woff2",
            _ => "application/octet-stream",
        });
        // Built files carry a hash in their name: cache them; index.html never, so a new build shows at once.
        response.Headers.Add("Cache-Control", isFile && rel.StartsWith("assets/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache");
        response.Headers.Add("X-Content-Type-Options", "nosniff");
        response.Headers.Add("Referrer-Policy", "no-referrer");
        // Portal hardening (13 Dec 2026): the portal runs only its own files (fonts bundled, pictures from
        // its own API, the setup QR a data: image) and is never shown inside another site's frame.
        response.Headers.Add("Content-Security-Policy", PortalCsp);
        response.Headers.Add("X-Frame-Options", "DENY");
        response.Headers.Add("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
        response.Headers.Add("Permissions-Policy", "camera=(), microphone=(), geolocation=(), payment=(), usb=()");
        response.Headers.Add("Cross-Origin-Opener-Policy", "same-origin");
        // Text files go gzipped, compressed once per file and kept: the portal's script is ~380 KB, ~110 KB gzipped.
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".js" or ".css" or ".html" or ".svg" or ".json" && AcceptsGzip(req))
        {
            var stamp = File.GetLastWriteTimeUtc(file).Ticks;
            var packed = Packed.TryGetValue(file, out var hit) && hit.Stamp == stamp ? hit.Bytes
                : (Packed[file] = (stamp, Gzip(await File.ReadAllBytesAsync(file, ct), System.IO.Compression.CompressionLevel.SmallestSize))).Bytes;
            response.Headers.Add("Content-Encoding", "gzip");
            response.Headers.Add("Vary", "Accept-Encoding");
            await response.Body.WriteAsync(packed, ct);
            return response;
        }
        await using var stream = File.OpenRead(file);
        await stream.CopyToAsync(response.Body, ct);
        return response;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Stamp, byte[] Bytes)> Packed = new(StringComparer.OrdinalIgnoreCase);

    private static bool AcceptsGzip(HttpRequestData req) =>
        req.Headers.TryGetValues("Accept-Encoding", out var e) && e.Any(v => v.Contains("gzip", StringComparison.OrdinalIgnoreCase));

    private static byte[] Gzip(ReadOnlySpan<byte> data, System.IO.Compression.CompressionLevel level)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, level, leaveOpen: true)) gz.Write(data);
        return ms.ToArray();
    }

    /// <summary>Every minute: queued hazard requests made into counts, their webhooks called (Counting/HazardHooks.cs).</summary>
    [Function("hazardQueue")]
    public async Task HazardQueue([TimerTrigger("0 */1 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var n = await hazard.Value.RunQueueAsync(ct);
        if (n > 0) logger.LogInformation("hazard queue: {Requests} request(s) handled", n);
    }

    /// <summary>Every minute: the saved counts whose turn has come are made (Counting/SavedCounts.cs).</summary>
    [Function("savedCounts")]
    public async Task SavedCounts([TimerTrigger("30 */1 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var n = await savedCounts.Value.RunDueAsync(ct);
        if (n > 0) logger.LogInformation("saved counts: {Counts} count(s) made", n);
    }

    /// <summary>
    /// Daily at 22:20 UTC (01:20 at UTC+3), after the clean-up: each company's suggested counts, one store at a time
    /// (Counting/Suggestions.cs). Nothing happens for stores it is not switched on for.
    /// </summary>
    [Function("suggestCounts")]
    public async Task SuggestCounts([TimerTrigger("0 20 22 * * *")] TimerInfo timer, CancellationToken ct)
    {
        var companies = (await counts.Value.CompaniesAsync(ct)).Concat(await users.Value.CompaniesAsync(ct)).Select(c => c.ToUpperInvariant()).Distinct();
        foreach (var company in companies)
        {
            try
            {
                var n = await suggestions.Value.NightlyAsync(company, ct);
                if (n > 0) logger.LogInformation("suggested counts {Company}: {Stores} store list(s) made", company, n);
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("suggested counts {Company} failed: {Error}", company, e.Message); }
        }
    }

    /// <summary>Every 5 minutes: journals still waiting go to D365FO; journals posted there are noticed.</summary>
    [Function("countSweep")]
    public async Task CountSweep([TimerTrigger("0 */5 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        foreach (var company in await counts.Value.CompaniesAsync(ct))
        {
            var done = await counts.Value.SweepAsync(company, ct);
            if (done > 0) logger.LogInformation("count sweep {Company}: {Done} journal(s) written or seen posted", company, done);
        }
        // The company log index (6 Dec 2026): log lines written before it are copied in, a few minutes a run.
        var until = DateTimeOffset.UtcNow.AddMinutes(3);
        foreach (var company in await counts.Value.CompaniesAsync(ct))
        {
            var left = until - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) break;
            try
            {
                if (!await counts.Value.IndexLogAsync(company, left, ct)) logger.LogInformation("count log index {Company}: more to copy next run", company);
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("count log index {Company} failed: {Error}", company, e.Message); }
        }
    }

    /// <summary>Every minute: a large count's journal parts still to write, and posting asked for but not finished (up to 20 minutes a run).</summary>
    [Function("journalWork")]
    public async Task JournalWork([TimerTrigger("0 */1 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        foreach (var company in await counts.Value.CompaniesAsync(ct))
        {
            var done = await counts.Value.JournalWorkAsync(company, ct);
            if (done > 0) logger.LogInformation("journal work {Company}: {Done} count(s) finished", company, done);
        }
    }

    // No nightly auto-post (user, 2 Dec 2026): posting control is D365FO's - a portal user who can post
    // posts when D365FO's Inventory hub parameters allow it; otherwise the journal is posted in D365FO.

    /// <summary>Every 5 minutes: the item reads (full, incremental, store lists, cuts) for up to 4 minutes, a step at a time (Sku/SkuBuilder.cs).</summary>
    [Function("skuBuild")]
    public async Task SkuBuild([TimerTrigger("0 */5 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var steps = await skuBuilder.Value.RunAsync(service.Value.DefaultResource, TimeSpan.FromMinutes(4), ct);
        if (steps > 0) logger.LogInformation("item sync: {Steps} read step(s)", steps);
    }

    /// <summary>Every 15 minutes: the copies of D365FO's workers, warehouses, stores and locations whose sync or full sync is due, each by its own schedule (Hub/D365Copies.cs).</summary>
    [Function("copySync")]
    public async Task CopySync([TimerTrigger("0 7,22,37,52 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        if (d365.Value is not Hub.D365Copies copies) return;
        var companies = (await counts.Value.CompaniesAsync(ct)).Concat(await users.Value.CompaniesAsync(ct));
        var n = await copies.RunScheduleAsync(companies, ct);
        if (n > 0) logger.LogInformation("copy sync: {Copies} cop(ies) read", n);
    }

    /// <summary>Daily at 21:40 UTC (00:40 at UTC+3): each company's clean-up, D365FO's records and the middleware's.</summary>
    [Function("cleanUp")]
    public async Task CleanUp([TimerTrigger("0 40 21 * * *")] TimerInfo timer, CancellationToken ct)
    {
        var companies = (await counts.Value.CompaniesAsync(ct)).Concat(await users.Value.CompaniesAsync(ct))
            .Select(c => c.ToUpperInvariant()).Distinct();
        foreach (var company in companies)
        {
            try { await cleanup.Value.RunAsync(company, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("clean-up {Company} failed: {Error}", company, e.Message); }
        }
    }

    /// <summary>Daily at 02:10 UTC: the middleware's tables and hub files to the backup container, then the retention.</summary>
    [Function("backupDaily")]
    public async Task BackupDaily([TimerTrigger("0 10 2 * * *")] TimerInfo timer, CancellationToken ct)
    {
        try { await backup.Value.RunAsync(ct); }
        catch (Exception e)
        {
            // The alert "backup failed" matches this event; the run also shows as failed.
            logger.LogError(e, "{Event} {Error}", AlertEvents.BackupFailed, e.Message);
            throw;
        }
    }

    /// <summary>Backups and restore for the Azure admin (restore.ps1): function key only.</summary>
    [Function("backupAdmin")]
    public async Task<HttpResponseData> BackupAdmin(
        [HttpTrigger(AuthorizationLevel.Function, "get", "post", Route = "backup-admin/{*action}")] HttpRequestData req, string? action, CancellationToken ct)
    {
        HsMobileOps.TokenFunction.Backup.BackupService svc;
        try { svc = backup.Value; }
        catch (Exception e)
        {
            logger.LogError(e, "backup is not configured");
            return await WriteAsync(req, new Result(503, new JsonObject { ["success"] = false, ["errorCode"] = "NOT_CONFIGURED", ["message"] = "The backup is not configured." }));
        }
        var (status, body) = await HsMobileOps.TokenFunction.Backup.BackupAdmin.HandleAsync(svc, req.Method, action ?? "", await req.ReadAsStringAsync() ?? "", ct);
        return await WriteAsync(req, new Result(status, body.AsObject()));
    }

    [Function("nonceCleanup")]
    public async Task NonceCleanup([TimerTrigger("0 17 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var removed = await nonces.Value.CleanupAsync(DateTimeOffset.UtcNow, ct);
        logger.LogInformation("nonce cleanup: {Removed} rows removed", removed);
    }

    private async Task<HttpResponseData> HandleAsync(HttpRequestData req, string endpoint, CancellationToken ct)
    {
        ServerTiming.Begin();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var answer = await HandleCoreAsync(req, endpoint, ct);
        answer.Headers.TryAddWithoutValidation("Server-Timing", ServerTiming.Header(watch.Elapsed.TotalMilliseconds));
        return answer;
    }

    private async Task<HttpResponseData> HandleCoreAsync(HttpRequestData req, string endpoint, CancellationToken ct)
    {
        JsonObject? body;
        try
        {
            body = JsonNode.Parse(await req.ReadAsStringAsync() ?? "") as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }
        if (body is null)
            return await WriteAsync(req, new Result(400, new JsonObject
            {
                ["errorCode"] = "INVALID_REQUEST", ["message"] = "Request body must be a JSON object.",
            }));

        TokenService svc;
        try
        {
            svc = service.Value;
        }
        catch (Exception e)
        {
            logger.LogError(e, "token service is not configured");
            return await WriteAsync(req, new Result(503, new JsonObject
            {
                ["errorCode"] = "NOT_CONFIGURED", ["message"] = "The token service is not configured.",
            }));
        }

        SessionTokens? sessionTokens = null;
        if (endpoint == "session")
        {
            try
            {
                sessionTokens = sessions.Value;
            }
            catch (Exception e)
            {
                logger.LogError(e, "SESSION_KEY is not configured");
                return await WriteAsync(req, new Result(503, new JsonObject
                {
                    ["errorCode"] = "NOT_CONFIGURED", ["message"] = "The middleware is not configured.",
                }));
            }
        }

        var result = endpoint switch
        {
            "register" => await svc.RegisterAsync(body, ct),
            "backup" => await svc.BackupAsync(body, ct),
            "session" => await svc.SessionAsync(body, sessionTokens!, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint),
        };
        var device = body["deviceId"]?.ToString() ?? "";
        logger.LogInformation("{Endpoint} device={Device} -> {Status} {Error}", endpoint,
            device.Length > 40 ? device[..40] : device, result.HttpStatus, result.Body["errorCode"]?.ToString() ?? "");
        return await WriteAsync(req, result);
    }

    private static async Task<HttpResponseData> WriteAsync(HttpRequestData req, Result result)
    {
        var response = req.CreateResponse((HttpStatusCode)result.HttpStatus);
        response.Headers.Add("Content-Type", "application/json");
        foreach (var (name, value) in result.Headers ?? new Dictionary<string, string>())
            response.Headers.Add(name, value);
        await response.WriteStringAsync(result.Body.ToJsonString());
        return response;
    }
}
