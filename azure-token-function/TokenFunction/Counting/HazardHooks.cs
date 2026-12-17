// Hazard API webhooks (1 Dec 2026): a big request, or one from an app with a webhook, is answered
// "queued" at once; the hazardQueue timer makes the count and then calls the app's webhook with
// the result - signed with the app's secret, retried when the app does not answer.
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>Where one calling app (its Entra client ID) is told about its queued requests.</summary>
public sealed class HazardWebhook
{
    public string ClientId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>The signing secret. Shown once, when made; never sent back after that.</summary>
    public string Secret { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? Updated { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset? SecretMade { get; set; }
}

/// <summary>
/// A hazard request, queued or answered at once (Direct). Its body is in blob storage: a queued one's waits there
/// until the count is made, and stays for the history (17 Dec 2026) until clean-up removes both.
/// </summary>
public sealed class HazardRequest
{
    public string RequestId { get; set; } = "";
    public string Client { get; set; } = "";
    public string Company { get; set; } = "";
    public string Store { get; set; } = "";
    public string Reference { get; set; } = "";
    public int Lines { get; set; }
    /// <summary>Queued, Created, Failed, or Repeated (the same reference again: no new count).</summary>
    public string State { get; set; } = HazardHooks.Queued;
    public string CountId { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string Message { get; set; } = "";
    public int Tries { get; set; }
    public DateTimeOffset Received { get; set; }
    public DateTimeOffset? Done { get; set; }
    /// <summary>None (no webhook), Waiting, Delivered or Failed.</summary>
    public string Delivery { get; set; } = "";
    public int DeliveryTries { get; set; }
    public DateTimeOffset? NextDelivery { get; set; }
    public DateTimeOffset? Delivered { get; set; }
    public string DeliveryError { get; set; } = "";
    /// <summary>Answered at once, never in the queue: no webhook call. HttpStatus and Answer are what the system got.</summary>
    public bool Direct { get; set; }
    public int HttpStatus { get; set; }
    public string Answer { get; set; } = "";
    /// <summary>For the portal only: a repeat, or bins left out of the count.</summary>
    public string Note { get; set; } = "";
    /// <summary>A queued request's count, once made: how many bins it has, and those left out with why.</summary>
    public int BinsAdded { get; set; }
    public List<string> BinsNotAdded { get; set; } = [];
}

public interface IWebhookSender
{
    /// <summary>POSTs the body; answers the HTTP status (0: no answer) and what went wrong.</summary>
    Task<(int Status, string Error)> PostAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

public sealed class HttpWebhookSender(HttpClient http) : IWebhookSender
{
    public async Task<(int Status, string Error)> PostAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var res = await http.SendAsync(req, timeout.Token);
            return ((int)res.StatusCode, res.IsSuccessStatusCode ? "" : $"HTTP {(int)res.StatusCode} {res.ReasonPhrase}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return (0, e is TaskCanceledException ? "No answer in 20 seconds" : e.Message);
        }
    }
}

public sealed class HazardHooks(IRows<HazardWebhook> hooks, IRows<HazardRequest> requests, IBlobs blobs, IWebhookSender sender, Func<DateTimeOffset>? clock = null)
{
    public const string Queued = "Queued", Created = "Created", Failed = "Failed", Repeated = "Repeated";
    public const string DeliveryNone = "None", DeliveryWaiting = "Waiting", DeliveryDone = "Delivered", DeliveryFailed = "Failed";
    /// <summary>Bins plus items above this: queued even for an app without a webhook (it asks for the state).</summary>
    public const int LargeRequest = 1000;
    private const string HookPk = "W";
    public const string RequestPk = "R";
    /// <summary>Waits between webhook tries: 1, 5, 15 minutes, 1 and 6 hours - then Failed (Send again in the portal).</summary>
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6)];
    private const int MaxCreateTries = 5;
    private const int MaxLeftOut = 100;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Indexed column: rows the timer still has work on.</summary>
    public static IReadOnlyDictionary<string, string> Columns(HazardRequest r) =>
        new Dictionary<string, string> { ["Open"] = r.State == Queued || r.Delivery == DeliveryWaiting ? "1" : "0" };

    public static string BodyPath(string id) => $"hazard/requests/{id}.json";

    // ---------- webhooks ----------

    public async Task<HazardWebhook?> HookAsync(string clientId, CancellationToken ct) =>
        (await hooks.GetAsync(HookPk, clientId.ToLowerInvariant(), ct))?.Value;

    public async Task<IReadOnlyList<HazardWebhook>> HooksAsync(CancellationToken ct) =>
        (await hooks.ListAsync(HookPk, ct)).Select(r => r.Value).OrderBy(h => h.Name).ThenBy(h => h.ClientId).ToList();

    /// <summary>An https address the internet can reach: no credentials in it, no plain http.</summary>
    public static string? UrlProblem(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return "The webhook address must start with https://.";
        if (u.UserInfo.Length > 0) return "Put no user name or password in the address; the calls are signed with the secret instead.";
        if (u.IsLoopback || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return "The webhook address must be reachable from the internet.";
        return null;
    }

    /// <summary>Saves the address, name and on/off. A new app gets a secret, answered once.</summary>
    public async Task<(HazardWebhook Hook, string? NewSecret)> SaveHookAsync(string clientId, string name, string url, bool enabled, string by, CancellationToken ct)
    {
        var id = clientId.Trim().ToLowerInvariant();
        var hook = await HookAsync(id, ct) ?? new HazardWebhook { ClientId = id };
        hook.Name = name.Trim();
        hook.Url = url.Trim();
        hook.Enabled = enabled;
        hook.Updated = _clock();
        hook.UpdatedBy = by;
        string? secret = null;
        if (hook.Secret.Length == 0) hook.Secret = secret = NewSecret();
        if (secret is not null) hook.SecretMade = _clock();
        await hooks.SaveAsync(HookPk, id, hook, ct);
        return (hook, secret);
    }

    public async Task<string?> NewSecretAsync(string clientId, string by, CancellationToken ct)
    {
        var hook = await HookAsync(clientId, ct);
        if (hook is null) return null;
        hook.Secret = NewSecret();
        hook.SecretMade = hook.Updated = _clock();
        hook.UpdatedBy = by;
        await hooks.SaveAsync(HookPk, hook.ClientId, hook, ct);
        return hook.Secret;
    }

    public Task DeleteHookAsync(string clientId, CancellationToken ct) => hooks.DeleteAsync(HookPk, clientId.ToLowerInvariant(), ct);

    private static string NewSecret() => "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Calls the webhook now with a "ping" event: the app can check its signature code.</summary>
    public async Task<(int Status, string Error)> PingAsync(string clientId, CancellationToken ct)
    {
        var hook = await HookAsync(clientId, ct);
        if (hook is null) return (0, "No webhook for this app.");
        return await SendAsync(hook, "ping", "ping-" + Guid.NewGuid().ToString("N")[..12], new { @event = "ping", at = _clock() }, ct);
    }

    /// <summary>
    /// The call: JSON body, signed as HMAC-SHA256 over "{timestamp}.{body}" with the app's secret -
    /// X-InventoryHub-Signature: sha256={hex}, X-InventoryHub-Timestamp (Unix seconds).
    /// </summary>
    private async Task<(int Status, string Error)> SendAsync(HazardWebhook hook, string evt, string deliveryId, object payload, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(payload, Json);
        var ts = _clock().ToUnixTimeSeconds().ToString();
        var sig = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(hook.Secret), Encoding.UTF8.GetBytes(ts + "." + body))).ToLowerInvariant();
        return await sender.PostAsync(hook.Url, body, new Dictionary<string, string>
        {
            ["X-InventoryHub-Event"] = evt, ["X-InventoryHub-Delivery"] = deliveryId,
            ["X-InventoryHub-Timestamp"] = ts, ["X-InventoryHub-Signature"] = "sha256=" + sig,
            ["User-Agent"] = "InventoryHub-Webhook/1",
        }, ct);
    }

    // ---------- the queue ----------

    /// <summary>Queued when the app has a webhook switched on, or the request is big.</summary>
    public async Task<bool> ShouldQueueAsync(string client, int lines, CancellationToken ct) =>
        lines > LargeRequest || (await HookAsync(client, ct)) is { Enabled: true, Url.Length: > 0 };

    public async Task<HazardRequest> EnqueueAsync(string client, string company, string store, string reference, int lines, string body, CancellationToken ct)
    {
        var r = new HazardRequest
        {
            RequestId = "HZQ-" + _clock().ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
            Client = client.ToLowerInvariant(), Company = company, Store = store, Reference = reference, Lines = lines, Received = _clock(),
        };
        await blobs.PutAsync(BodyPath(r.RequestId), Encoding.UTF8.GetBytes(body), "application/json", ct);
        await requests.SaveAsync(RequestPk, r.RequestId, r, ct, etag: "");
        return r;
    }

    /// <summary>The history's record of a request answered at once (or a repeat of a queued one).</summary>
    public async Task KeepAsync(string client, string body, HazardAnswer answer, CancellationToken ct)
    {
        JsonObject? b = null;
        try { b = JsonNode.Parse(body) as JsonObject; } catch (JsonException) { /* not JSON: kept as it came */ }
        string S(string name, int max) { var v = b?[name]?.ToString().Trim() ?? ""; return v.Length > max ? v[..max] : v; }
        var json = JsonSerializer.SerializeToNode(answer.Body, Json)!.AsObject();
        var made = answer.Status == 201;
        var r = new HazardRequest
        {
            RequestId = "HZR-" + _clock().ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
            Client = client.ToLowerInvariant(), Company = S("company", 20).ToUpperInvariant(), Store = S("store", 20).ToUpperInvariant(), Reference = S("reference", 60),
            Lines = ((b?["items"] as JsonArray)?.Count ?? 0) + ((b?["bins"] as JsonArray)?.Count ?? 0),
            State = made ? Created : answer.Status < 300 ? Repeated : Failed,
            CountId = json["countId"]?.ToString() ?? "", ErrorCode = json["errorCode"]?.ToString() ?? "",
            Message = json["message"]?.ToString() ?? "", Note = answer.Note,
            Received = _clock(), Done = _clock(), Delivery = DeliveryNone, Direct = true, HttpStatus = answer.Status, Answer = Short(json),
        };
        await blobs.PutAsync(BodyPath(r.RequestId), Encoding.UTF8.GetBytes(body), "application/json", ct);
        await requests.SaveAsync(RequestPk, r.RequestId, r, ct, etag: "");
    }

    /// <summary>The answer as kept: a long list of bins left out is cut to what fits a table cell, and says so.</summary>
    private static string Short(JsonObject json)
    {
        if (json["binsNotAdded"] is JsonArray { Count: > MaxLeftOut } a)
        {
            var more = a.Count - MaxLeftOut;
            while (a.Count > MaxLeftOut) a.RemoveAt(a.Count - 1);
            a.Add($"and {more} more (the system got the whole list)");
        }
        return json.ToJsonString(Json);
    }

    /// <summary>The portal's history: newest first, by state ("" for all) and text (reference, store, company, count, request or app).</summary>
    public async Task<IReadOnlyList<HazardRequest>> HistoryAsync(string state, string find, CancellationToken ct) =>
        (await requests.ListAsync(RequestPk, ct)).Select(r => r.Value)
            .Where(r => (state.Length == 0 || r.State == state) && (find.Length == 0
                || new[] { r.Reference, r.Store, r.Company, r.CountId, r.RequestId, r.Client }.Any(x => x.Contains(find, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(r => r.Received).ToList();

    /// <summary>The request as it came; null when it is no longer kept (queued ones made before 17 Dec 2026).</summary>
    public async Task<string?> BodyAsync(string id, CancellationToken ct) =>
        await blobs.GetAsync(BodyPath(id), ct) is { } b ? Encoding.UTF8.GetString(b.Data) : null;

    public async Task<HazardRequest?> RequestAsync(string id, CancellationToken ct) => (await requests.GetAsync(RequestPk, id.ToUpperInvariant(), ct))?.Value;

    /// <summary>The same reference already waiting in the queue: that request, not a second one.</summary>
    public async Task<HazardRequest?> WaitingAsync(string company, string reference, CancellationToken ct) =>
        (await requests.ListAsync(RequestPk, ct, "Open", "1")).Select(r => r.Value)
            .FirstOrDefault(r => r.State == Queued && r.Company == company && string.Equals(r.Reference, reference, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<HazardRequest>> RecentAsync(int take, CancellationToken ct) =>
        (await requests.ListAsync(RequestPk, ct)).Select(r => r.Value).Where(r => !r.Direct).OrderByDescending(r => r.Received).Take(take).ToList();

    /// <summary>Send again (portal): the result goes to the webhook once more, tries from the start.</summary>
    public async Task<HazardRequest?> ResendAsync(string id, CancellationToken ct)
    {
        var row = await requests.GetAsync(RequestPk, id.ToUpperInvariant(), ct);
        if (row is null || row.Value.State == Queued || row.Value.Direct) return null;
        var r = row.Value;
        r.Delivery = DeliveryWaiting;
        r.DeliveryTries = 0;
        r.NextDelivery = _clock();
        r.DeliveryError = "";
        await requests.SaveAsync(RequestPk, r.RequestId, r, ct);
        return r;
    }

    /// <summary>
    /// One timer run: makes the queued counts (create: the same rules as the direct call) and
    /// calls the webhooks that are due. Answers how many requests it touched.
    /// </summary>
    public async Task<int> RunAsync(Func<string, string, CancellationToken, Task<HazardAnswer>> create, CancellationToken ct)
    {
        var touched = 0;
        foreach (var row in (await requests.ListAsync(RequestPk, ct, "Open", "1")).OrderBy(r => r.Value.Received))
        {
            if (ct.IsCancellationRequested) break;
            var r = row.Value;
            try
            {
                if (r.State == Queued) await MakeAsync(r, create, ct);
                if (r.Delivery == DeliveryWaiting && (r.NextDelivery ?? DateTimeOffset.MinValue) <= _clock()) await DeliverAsync(r, ct);
                await requests.SaveAsync(RequestPk, r.RequestId, r, ct, row.ETag);
                touched++;
            }
            catch (ConcurrencyException)
            {
                // Another run has it: left to that one.
            }
        }
        return touched;
    }

    private async Task MakeAsync(HazardRequest r, Func<string, string, CancellationToken, Task<HazardAnswer>> create, CancellationToken ct)
    {
        r.Tries++;
        HazardAnswer answer;
        try
        {
            var body = await blobs.GetAsync(BodyPath(r.RequestId), ct);
            answer = body is null ? new HazardAnswer(400, new { success = false, errorCode = "NO_BODY", message = "The request's data was not found." })
                : await create(r.Client, Encoding.UTF8.GetString(body.Value.Data), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException && r.Tries < MaxCreateTries)
        {
            r.Message = "Will try again: " + e.Message;
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            answer = new HazardAnswer(500, new { success = false, errorCode = "FAILED", message = e.Message });
        }
        var json = JsonSerializer.SerializeToNode(answer.Body, Json)!.AsObject();
        if (answer.Status is >= 200 and < 300)
        {
            r.State = Created;
            r.CountId = json["countId"]?.ToString() ?? "";
            r.ErrorCode = r.Message = "";
            r.Note = answer.Note;
            r.BinsAdded = json["binsAdded"]?.GetValue<int>() ?? 0;
            // In a table row: the first ones, short enough to fit; the rest as a number.
            var left = (json["binsNotAdded"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").ToList();
            r.BinsNotAdded = left.Count > MaxLeftOut ? [.. left.Take(MaxLeftOut), $"and {left.Count - MaxLeftOut} more"] : left;
        }
        else
        {
            r.State = Failed;
            r.ErrorCode = json["errorCode"]?.ToString() ?? "FAILED";
            r.Message = json["message"]?.ToString() ?? "";
        }
        r.Done = _clock();
        var hook = await HookAsync(r.Client, ct);
        r.Delivery = hook is { Enabled: true, Url.Length: > 0 } ? DeliveryWaiting : DeliveryNone;
        r.NextDelivery = _clock();
    }

    private async Task DeliverAsync(HazardRequest r, CancellationToken ct)
    {
        var hook = await HookAsync(r.Client, ct);
        if (hook is not { Enabled: true, Url.Length: > 0 })
        {
            r.Delivery = DeliveryNone;
            r.DeliveryError = "The app's webhook was removed or switched off.";
            return;
        }
        var evt = r.State == Created ? "count.created" : "count.failed";
        var (status, error) = await SendAsync(hook, evt, r.RequestId, Payload(r, evt), ct);
        r.DeliveryTries++;
        if (status is >= 200 and < 300)
        {
            r.Delivery = DeliveryDone;
            r.Delivered = _clock();
            r.DeliveryError = "";
            return;
        }
        r.DeliveryError = error;
        if (r.DeliveryTries > Backoff.Length) r.Delivery = DeliveryFailed;
        else r.NextDelivery = _clock() + Backoff[r.DeliveryTries - 1];
    }

    /// <summary>What the webhook gets - and what GET /api/counts/hazard/requests/{id} answers.</summary>
    public static object Payload(HazardRequest r, string? evt = null) => new
    {
        @event = evt ?? (r.State == Created ? "count.created" : r.State == Failed ? "count.failed" : "count.queued"),
        requestId = r.RequestId, state = r.State, company = r.Company, store = r.Store, reference = r.Reference,
        countId = r.CountId, errorCode = r.ErrorCode, message = r.Message, binsAdded = r.BinsAdded, binsNotAdded = r.BinsNotAdded, received = r.Received, done = r.Done,
    };
}
