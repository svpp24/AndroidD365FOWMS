// Hazard counts asked for by an outside system (plan phase 2; user, 10 Nov 2026): the system signs
// in with its own Entra app (client credentials) and asks the middleware for a count of a store.
//
//   POST /api/counts/hazard            {company, store, reference, description, due, location,
//                                       items: [{itemId, configId, inventSizeId, inventColorId,
//                                       inventStyleId, inventBatchId}], bins: [{binId, location}]}
//        -> {countId, state, created, binsAdded, binsNotAdded}  A Hazard count in Draft for the supervisor to finish (bins)
//                                       and release in the portal. The same reference again
//                                       answers the count already made (created false).
//   GET  /api/counts/hazard/{reference}?company=  -> {countId, state, journalId, posted, ...}
//
// Every POST from an allowed app is kept for the portal's Hazard requests page (user, 17 Dec 2026), with its body and
// the answer: queued ones are their own record (HazardHooks), the others get one here. Calls refused for their token
// are answered 401 and not kept; neither are the status calls. Clean-up removes them (Hazard count requests, 90 days).
//
// Settings: HAZARD_API_CLIENTS (comma-separated app (client) IDs allowed to call), HAZARD_API_AUDIENCE
// (the token's aud: this middleware's app ID URI or app ID), TENANT_ID. Without them: 503 NOT_CONFIGURED.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>An item the outside system wants counted (blank fields: any).</summary>
public sealed class RequestedItem
{
    public string ItemId { get; set; } = "";
    public string ConfigId { get; set; } = "";
    public string InventSizeId { get; set; } = "";
    public string InventColorId { get; set; } = "";
    public string InventStyleId { get; set; } = "";
    public string InventBatchId { get; set; } = "";
}

/// <summary>Note: what the history says about it besides the answer. Kept: the queue has the request already.</summary>
public sealed record HazardAnswer(int Status, object Body, string Note = "", bool Kept = false);

/// <summary>Checks an Entra access token: RS256 signature against the tenant's keys, issuer, audience, expiry and the calling app.</summary>
public sealed class EntraTokenCheck(string tenantId, string audience, IReadOnlySet<string> allowedClients, HttpClient http, Func<DateTimeOffset>? clock = null)
{
    private readonly ConcurrentDictionary<string, RSA> _keys = new();
    private DateTimeOffset _keysAt = DateTimeOffset.MinValue;
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();
    public IReadOnlyCollection<string> Clients => allowedClients;
    public string TenantId => tenantId;
    public string Audience => audience;

    /// <summary>For tests: keys known without fetching.</summary>
    public void AddKey(string kid, RSA key) { _keys[kid] = key; _keysAt = Now; }

    private static byte[] B64Url(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + (4 - s.Length % 4) % 4, '='));

    private async Task LoadKeysAsync(CancellationToken ct)
    {
        var config = JsonNode.Parse(await http.GetStringAsync($"https://login.microsoftonline.com/{tenantId}/v2.0/.well-known/openid-configuration", ct))!;
        var jwks = JsonNode.Parse(await http.GetStringAsync(config["jwks_uri"]!.ToString(), ct))!;
        foreach (var k in jwks["keys"]!.AsArray().OfType<JsonObject>())
        {
            if (k["kty"]?.ToString() != "RSA" || k["kid"] is null) continue;
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = B64Url(k["n"]!.ToString()), Exponent = B64Url(k["e"]!.ToString()) });
            _keys[k["kid"]!.ToString()] = rsa;
        }
        _keysAt = Now;
    }

    /// <summary>The calling app's ID, or null with why not.</summary>
    public async Task<(string? Client, string Problem)> CheckAsync(string? authorization, CancellationToken ct)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return (null, "A bearer token is required.");
        var parts = authorization[7..].Trim().Split('.');
        if (parts.Length != 3) return (null, "The token is not a JWT.");
        JsonObject head, claims;
        try
        {
            head = JsonNode.Parse(B64Url(parts[0]))!.AsObject();
            claims = JsonNode.Parse(B64Url(parts[1]))!.AsObject();
        }
        catch (Exception e) when (e is JsonException or FormatException) { return (null, "The token is not readable."); }
        if (head["alg"]?.ToString() != "RS256") return (null, "The token must be signed RS256.");
        var kid = head["kid"]?.ToString() ?? "";
        if (!_keys.ContainsKey(kid) && Now - _keysAt > TimeSpan.FromMinutes(5)) await LoadKeysAsync(ct);
        if (!_keys.TryGetValue(kid, out var key)) return (null, "The token's signing key is not one of the tenant's.");
        if (!key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), B64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            return (null, "The token's signature is not valid.");
        var iss = claims["iss"]?.ToString() ?? "";
        if (iss != $"https://login.microsoftonline.com/{tenantId}/v2.0" && iss != $"https://sts.windows.net/{tenantId}/") return (null, "The token is from another tenant.");
        if (!string.Equals(claims["aud"]?.ToString(), audience, StringComparison.OrdinalIgnoreCase)) return (null, "The token is for another audience.");
        var exp = claims["exp"]?.GetValue<long>() ?? 0;
        var nbf = claims["nbf"]?.GetValue<long>() ?? 0;
        var now = Now.ToUnixTimeSeconds();
        if (exp < now - 60 || nbf > now + 60) return (null, "The token has expired or is not valid yet.");
        var client = claims["azp"]?.ToString() ?? claims["appid"]?.ToString() ?? "";
        if (!allowedClients.Contains(client)) return (null, "This app may not ask for hazard counts.");
        return (client, "");
    }
}

/// <summary>
/// Whether a request's company and store are Inventory hub's (user, 17 Dec 2026: a typo made a count nobody could do).
/// The companies are those with portal or handheld users; the stores come from the middleware's own copy of D365FO's
/// warehouses, so D365FO is not asked. A list that can't be read never stops a request: it goes on, unchecked.
/// </summary>
public sealed class HazardPlaces(Func<CancellationToken, Task<IReadOnlyList<string>>> companies, Func<string, CancellationToken, Task<IReadOnlyCollection<string>>> stores, ILogger? logger = null)
{
    /// <summary>Why not, as (errorCode, message), else null. Checked is false when a list could not be read.</summary>
    public async Task<(string Code, string Message, bool Checked)> CheckAsync(string company, string store, CancellationToken ct)
    {
        try
        {
            var known = await companies(ct);
            if (known.Count == 0) return ("", "", false);
            if (!known.Contains(company, StringComparer.OrdinalIgnoreCase)) return ("UNKNOWN_COMPANY", $"{company} is not a company in Inventory hub.", true);
            var ids = await stores(company, ct);
            if (ids.Count == 0) return ("", "", false);
            return ids.Contains(store, StringComparer.OrdinalIgnoreCase) ? ("", "", true) : ("UNKNOWN_STORE", $"{store} is not an Inventory hub store of {company}.", true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger?.LogWarning(e, "hazard request: company and store not checked");
            return ("", "", false);
        }
    }
}

public sealed class HazardApi(CountService counts, EntraTokenCheck? tokens, Func<string> defaultResource, HazardHooks? hooks = null, ILogger? logger = null, HazardPlaces? places = null)
{
    /// <summary>The queue and webhooks, when set up (HazardHooks.cs).</summary>
    public HazardHooks? Hooks => hooks;
    /// <summary>The apps allowed to call (HAZARD_API_CLIENTS).</summary>
    public IReadOnlyCollection<string> Clients => tokens?.Clients ?? [];
    /// <summary>What a calling system needs to know (the portal's Hazard API setup page); no secrets in it.</summary>
    public (bool Configured, string TenantId, string Audience) Setup => (tokens is not null, tokens?.TenantId ?? "", tokens?.Audience ?? "");

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static HazardAnswer Fail(int status, string code, string message) => new(status, new { success = false, errorCode = code, message });

    public async Task<HazardAnswer> HandleAsync(string method, string reference, IReadOnlyDictionary<string, string> query, string? authorization, string body, CancellationToken ct)
    {
        if (tokens is null) return Fail(503, "NOT_CONFIGURED", "Hazard counts are not set up in this middleware.");
        var (client, problem) = await tokens.CheckAsync(authorization, ct);
        if (client is null) return Fail(401, "NOT_ALLOWED", problem);
        return method switch
        {
            "POST" when reference.Length == 0 => await ReceiveAsync(client, body, ct),
            "GET" when reference.StartsWith("requests/", StringComparison.OrdinalIgnoreCase) => await RequestStatusAsync(client, reference["requests/".Length..], ct),
            "GET" when reference.Length > 0 && !reference.Contains('/') => await StatusAsync(query.GetValueOrDefault("company")?.ToUpperInvariant() ?? "", reference, ct),
            _ => Fail(404, "NOT_FOUND", "POST /api/counts/hazard, GET /api/counts/hazard/{reference}?company=... or GET /api/counts/hazard/requests/{requestId}"),
        };
    }

    /// <summary>One POST: answered as always, then written to the history. The history never changes or stops an answer.</summary>
    private async Task<HazardAnswer> ReceiveAsync(string client, string body, CancellationToken ct)
    {
        HazardAnswer answer;
        try { answer = await CreateAsync(client, body, ct, mayQueue: true); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await KeepAsync(client, body, new HazardAnswer(500, new { success = false, errorCode = "FAILED", message = e.Message }), ct);
            throw;
        }
        if (!answer.Kept) await KeepAsync(client, body, answer, ct);
        return answer;
    }

    private async Task KeepAsync(string client, string body, HazardAnswer answer, CancellationToken ct)
    {
        if (hooks is null) return;
        try { await hooks.KeepAsync(client, body, answer, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { logger?.LogWarning(e, "hazard request not written to the history"); }
    }

    /// <summary>A queued request's state - only to the app that sent it.</summary>
    private async Task<HazardAnswer> RequestStatusAsync(string client, string id, CancellationToken ct)
    {
        var r = hooks is null ? null : await hooks.RequestAsync(id, ct);
        if (r is null || !string.Equals(r.Client, client, StringComparison.OrdinalIgnoreCase)) return Fail(404, "NO_REQUEST", $"No queued request {id}.");
        return new(200, HazardHooks.Payload(r));
    }

    /// <summary>The queue's create: the same rules as a direct call, never queued again.</summary>
    public Task<HazardAnswer> CreateQueuedAsync(string client, string body, CancellationToken ct) => CreateAsync(client, body, ct, mayQueue: false);

    /// <summary>The hazardQueue timer: queued counts made, webhooks called.</summary>
    public Task<int> RunQueueAsync(CancellationToken ct) => hooks is null ? Task.FromResult(0) : hooks.RunAsync(CreateQueuedAsync, ct);

    private async Task<HazardAnswer> CreateAsync(string client, string body, CancellationToken ct, bool mayQueue)
    {
        JsonObject b;
        try { b = JsonNode.Parse(body) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { return Fail(400, "INVALID_REQUEST", "The body must be a JSON object."); }
        string S(string name) => b[name]?.ToString().Trim() ?? "";
        var company = S("company").ToUpperInvariant();
        var store = S("store").ToUpperInvariant();
        var reference = S("reference");
        if (company.Length == 0 || store.Length == 0 || reference.Length is 0 or > 60)
            return Fail(400, "INVALID_REQUEST", "company, store and reference (up to 60 characters) are required.");
        // The same reference again: the count already made, not a second one.
        if (await FindAsync(company, reference, ct) is { } existing)
            return new(200, new { success = true, created = false, countId = existing.Header.CountId, state = existing.State }, "The same reference again: the count already made was answered.");
        var place = places is null ? ("", "", Checked: true) : await places.CheckAsync(company, store, ct);
        if (place.Item1.Length > 0) return Fail(400, place.Item1, place.Item2);
        DateTimeOffset? due = DateTimeOffset.TryParse(S("due"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        List<RequestedItem> items;
        try { items = b["items"] is JsonArray a ? JsonSerializer.Deserialize<List<RequestedItem>>(a.ToJsonString(), Json) ?? [] : []; }
        catch (JsonException) { return Fail(400, "INVALID_REQUEST", "items must be [{itemId, configId, inventSizeId, inventColorId, inventStyleId, inventBatchId}]."); }
        if (items.Any(i => string.IsNullOrWhiteSpace(i.ItemId))) return Fail(400, "INVALID_REQUEST", "Every item needs an itemId.");
        var bins = (b["bins"] as JsonArray ?? []).Select(x => x as JsonObject) // not an object: a bin without an ID
            .Select(x => new BinInput(x?["binId"]?.ToString() ?? "", x?["location"]?.ToString() ?? "", x?["description"]?.ToString() ?? "")).ToList();
        // Big, or the app has a webhook: "queued" now, the count made by the hazardQueue timer.
        if (mayQueue && hooks is not null && await hooks.ShouldQueueAsync(client, bins.Count + items.Count, ct))
        {
            var before = await hooks.WaitingAsync(company, reference, ct);
            var waiting = before ?? await hooks.EnqueueAsync(client, company, store, reference, bins.Count + items.Count, body, ct);
            return new(202, new { success = true, queued = true, requestId = waiting.RequestId, state = waiting.State, statusUrl = $"/api/counts/hazard/requests/{waiting.RequestId}" },
                before is null ? "" : $"The same reference again: already queued as {waiting.RequestId}.", Kept: before is null);
        }
        var who = new Actor("App " + client, "Hazard API");
        var description = S("description").Length > 0 ? S("description") : "Hazard " + reference;
        var r = await counts.CreateAsync(defaultResource(), company, store, CountTypes.Hazard, S("location"), description, due, bins, false, who, ct,
            externalRef: reference, requested: items);
        if (!r.Success) return Fail(400, r.ErrorCode, r.Message);
        var countId = (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
        var binsAdded = (int)r.Payload!.GetType().GetProperty("Added")!.GetValue(r.Payload)!;
        var left = LeftOut(bins);
        var notes = new List<string>();
        if (left.Count > 0) notes.Add($"{left.Count} bin(s) not added: {string.Join("; ", left.Take(5))}{(left.Count > 5 ? "; ..." : "")}.");
        if (!place.Checked) notes.Add("The company and store could not be checked.");
        return new(201, new { success = true, created = true, countId, state = CountStates.Draft, binsAdded, binsNotAdded = left }, string.Join(" ", notes));
    }

    /// <summary>Every bin of the request the count doesn't have, and why, by its place in the list (row 1 is the first).</summary>
    private static List<string> LeftOut(IReadOnlyList<BinInput> bins)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var left = new List<string>();
        for (var i = 0; i < bins.Count; i++)
        {
            var id = CountRules.NormalizeBin(bins[i].BinId);
            if (id.Length == 0) left.Add($"row {i + 1}: no binId");
            else if (CountRules.Add([], [bins[i]], i + 1).Errors is [var bad, ..]) left.Add(bad);
            else if (have.Contains(id)) left.Add($"row {i + 1}: \"{id}\" is already in the list");
            else if (have.Count == CountRules.MaxBins) left.Add($"row {i + 1}: a count can have at most {CountRules.MaxBins} bins");
            else have.Add(id);
        }
        return left;
    }

    private async Task<CountView?> FindAsync(string company, string reference, CancellationToken ct) =>
        (await counts.ListAsync(company, null, ct)).FirstOrDefault(v => v.Header.Type == CountTypes.Hazard
            && string.Equals(v.Header.ExternalRef, reference, StringComparison.OrdinalIgnoreCase));

    private async Task<HazardAnswer> StatusAsync(string company, string reference, CancellationToken ct)
    {
        if (company.Length == 0) return Fail(400, "INVALID_REQUEST", "?company= is required.");
        var v = await FindAsync(company, reference, ct);
        if (v is null) return Fail(404, "NO_COUNT", $"No hazard count with reference {reference} in {company}.");
        var live = v.Bins.Where(x => !x.IsDeleted).ToList();
        return new(200, new
        {
            success = true, countId = v.Header.CountId, store = v.Header.Store, state = v.State, released = v.Header.Released,
            bins = live.Count, binsDone = live.Count(x => x.State is BinStates.Counted or BinStates.Empty or BinStates.Accepted),
            journalId = v.Header.JournalId, journalIds = v.Header.Journals.Select(j => j.JournalId).Where(j => j.Length > 0).ToList(), posted = v.Header.Posted, cancelled = v.Header.Cancelled,
        });
    }
}
