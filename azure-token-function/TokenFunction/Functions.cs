// Token service - runs in the CUSTOMER's Azure tenant (../README.md). Handhelds set up with a
// device setup code get their D365FO access tokens here instead of holding a client secret.
//
//   POST /api/register  - a new device: setup code + its public key (passed on to D365FO)
//   POST /api/token     - a signed request from a set-up device -> {"access_token", "expires_in"}
//   POST /api/backup    - a deactivated device's signed, last copy of its unsent work (to D365FO)
//   POST /api/session   - a signed request from a set-up device -> {"session", "expires_in"} for the gateway
//   POST /api/sync/users - D365FO pushes Hub users (X-HSMO-Push-Key = PUSH_KEY)
//   *    /api/services/*, /api/data/*  - the gateway: the app's D365FO calls, passed on (Gateway.cs)
//   timer nonceCleanup  - hourly, drops replay-check rows older than an hour
//
// Anonymous on purpose: devices have no secret to send. register needs a valid one-off setup
// code; token needs a request signed with a key D365FO holds for an active device.
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction;

public sealed class Functions(Lazy<TokenService> service, Lazy<TableNonces> nonces, Lazy<SessionTokens> sessions, Lazy<Gateway> gateway,
    Lazy<Counting.CountService> counts, Lazy<Users.UserDirectory> users, ILogger<Functions> logger)
{
    [Function("register")]
    public Task<HttpResponseData> Register(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "register")] HttpRequestData req, CancellationToken ct) =>
        HandleAsync(req, "register", ct);

    [Function("token")]
    public Task<HttpResponseData> Token(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "token")] HttpRequestData req, CancellationToken ct) =>
        HandleAsync(req, "token", ct);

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
        var answer = await gw.ForwardAsync(new GatewayRequest(req.Method.ToUpperInvariant(), kind, path ?? "", req.Url.Query,
            headers.GetValueOrDefault("Authorization"), headers, req.Body, publicBase), ct);
        var response = req.CreateResponse((HttpStatusCode)answer.Status);
        foreach (var (name, value) in answer.Headers) response.Headers.TryAddWithoutValidation(name, value);
        await response.Body.WriteAsync(answer.Body, ct);
        return response;
    }

    /// <summary>Every 5 minutes: journals still waiting go to D365FO; journals posted there are noticed.</summary>
    /// <summary>
    /// Hub users pushed by D365FO (HSMobileOpsMiddlewareSyncBatch). The push key (PUSH_KEY, made by
    /// setup.ps1 and pasted into HSMobileOps middleware setup in D365FO) is the only credential.
    /// </summary>
    [Function("syncUsers")]
    public async Task<HttpResponseData> SyncUsers(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "sync/users")] HttpRequestData req, CancellationToken ct)
    {
        var sent = req.Headers.TryGetValues("X-HSMO-Push-Key", out var v) ? v.FirstOrDefault() : null;
        if (!Users.UserDirectory.PushKeyMatches(sent, Environment.GetEnvironmentVariable("PUSH_KEY")))
            return await WriteAsync(req, new Result(401, new JsonObject { ["success"] = false, ["errorCode"] = "BAD_PUSH_KEY", ["message"] = "The push key is not this middleware's." }));
        JsonObject? body;
        try { body = JsonNode.Parse(await req.ReadAsStringAsync() ?? "") as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null)
            return await WriteAsync(req, new Result(400, new JsonObject { ["success"] = false, ["errorCode"] = "INVALID_REQUEST", ["message"] = "Body must be a JSON object." }));
        try
        {
            var (stored, removed) = await users.Value.SyncAsync(body, ct);
            logger.LogInformation("users pushed for {Company}: {Stored} stored, {Removed} removed", body["Company"]?.ToString(), stored, removed);
            return await WriteAsync(req, new Result(200, new JsonObject { ["success"] = true, ["stored"] = stored, ["removed"] = removed }));
        }
        catch (Exception e) when (e is ArgumentException or JsonException)
        {
            return await WriteAsync(req, new Result(400, new JsonObject { ["success"] = false, ["errorCode"] = "INVALID_REQUEST", ["message"] = e.Message }));
        }
    }

    [Function("countSweep")]
    public async Task CountSweep([TimerTrigger("0 */5 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        foreach (var company in await counts.Value.CompaniesAsync(ct))
        {
            var done = await counts.Value.SweepAsync(company, ct);
            if (done > 0) logger.LogInformation("count sweep {Company}: {Done} journal(s) written or seen posted", company, done);
        }
    }

    /// <summary>
    /// Hourly; posts in the hour AUTO_POST_HOUR_UTC (default 20 = 23:00 in UTC+3) every journal not on
    /// hold. The per-company time and per-type switches come with the portal's Setup page (phase 3).
    /// </summary>
    [Function("countAutoPost")]
    public async Task CountAutoPost([TimerTrigger("0 7 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var hour = int.TryParse(Environment.GetEnvironmentVariable("AUTO_POST_HOUR_UTC"), out var h) ? h : 20;
        if (DateTimeOffset.UtcNow.Hour != hour) return;
        foreach (var company in await counts.Value.CompaniesAsync(ct))
        {
            var posted = await counts.Value.AutoPostAsync(company, _ => true, ct);
            logger.LogInformation("auto-post {Company}: {Posted} journal(s)", company, posted);
        }
    }

    [Function("nonceCleanup")]
    public async Task NonceCleanup([TimerTrigger("0 17 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var removed = await nonces.Value.CleanupAsync(DateTimeOffset.UtcNow, ct);
        logger.LogInformation("nonce cleanup: {Removed} rows removed", removed);
    }

    private async Task<HttpResponseData> HandleAsync(HttpRequestData req, string endpoint, CancellationToken ct)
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
            _ => await svc.TokenAsync(body, ct),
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
