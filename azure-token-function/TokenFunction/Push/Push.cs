// Push notifications to the handhelds (Firebase Cloud Messaging, HTTP v1): a count released to a
// store, bins sent back for a recount, bins added to a count, a count cancelled. Each handheld
// registers its FCM token with the store it is signed in to (CountBinSvc/registerDevice); the
// middleware sends to the store's handhelds. Push is a convenience: the handheld also reads the
// counts whenever Counts or Recount opens, so a missed message loses nothing.
//
// Settings (Function App) - none of them secret:
//   FCM_PROJECT_ID        the Firebase project, e.g. inventory-hub-6321d
//   FCM_WIF_PROVIDER      Google workload identity provider the Function App's own Azure identity
//                         signs in with (no key anywhere): //iam.googleapis.com/projects/<number>/
//                         locations/global/workloadIdentityPools/<pool>/providers/<provider>
//   FCM_SERVICE_ACCOUNT_EMAIL  the Google service account allowed to send (Firebase Cloud Messaging API Admin)
//   (FCM_SERVICE_ACCOUNT, a downloaded key, still works where a customer prefers it)
//   FCM_ANDROID_APPS     the app's Firebase ids: "package=appId;package=appId" (not secret), e.g.
//                        com.d365fo.mobileops=1:123:android:abc;com.d365fo.mobileops.debug=1:123:android:def
//   FCM_API_KEY          the Firebase project's Android API key (not secret; restricted to the app)
// Without them nothing is sent and the app is told push is off.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Azure;
using Azure.Data.Tables;
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Push;

public enum SendResult { Sent, Unregistered, Failed }

public interface IFcmSender
{
    bool Configured { get; }
    string ProjectId { get; }
    /// <summary>For the portal's push status: how the sender signs in, and the last problem.</summary>
    string Describe() => Configured ? "configured" : "not set up";
    Task<SendResult> SendAsync(string token, IReadOnlyDictionary<string, string> data, CancellationToken ct);
}

/// <summary>A handheld's FCM token, for the store it is signed in to.</summary>
public sealed record PushDevice(string Company, string Store, string DeviceId, string Token, string User, string Package, DateTimeOffset Updated);

public interface IPushTokens
{
    Task SaveAsync(PushDevice device, CancellationToken ct);
    Task<IReadOnlyList<PushDevice>> ForStoreAsync(string company, string store, CancellationToken ct);
    /// <summary>Every row of the device (any company or store), so a store change leaves no old row.</summary>
    Task<IReadOnlyList<PushDevice>> ForDeviceAsync(string deviceId, CancellationToken ct);
    Task DeleteAsync(string company, string store, string deviceId, CancellationToken ct);
}

public sealed class MemoryPushTokens : IPushTokens
{
    private readonly ConcurrentDictionary<string, PushDevice> _rows = new();
    private static string K(string c, string s, string d) => $"{c}|{s}|{d}";
    public Task SaveAsync(PushDevice d, CancellationToken ct) { _rows[K(d.Company, d.Store, d.DeviceId)] = d; return Task.CompletedTask; }
    public Task<IReadOnlyList<PushDevice>> ForStoreAsync(string c, string s, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PushDevice>>(_rows.Values.Where(d => d.Company == c && d.Store == s).ToList());
    public Task<IReadOnlyList<PushDevice>> ForDeviceAsync(string deviceId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PushDevice>>(_rows.Values.Where(d => d.DeviceId == deviceId).ToList());
    public Task DeleteAsync(string c, string s, string d, CancellationToken ct) { _rows.TryRemove(K(c, s, d), out _); return Task.CompletedTask; }
}

/// <summary>Table HsmoPushTokens: PartitionKey company|store, RowKey deviceId.</summary>
public sealed class TablePushTokens(TableServiceClient service) : IPushTokens
{
    private readonly TableClient _table = service.GetTableClient("HsmoPushTokens");
    private bool _created;

    private async Task<TableClient> T(CancellationToken ct)
    {
        if (!_created) { await _table.CreateIfNotExistsAsync(ct); _created = true; }
        return _table;
    }

    private static PushDevice Read(TableEntity e)
    {
        var pk = e.PartitionKey.Split('|');
        return new PushDevice(pk[0], pk.Length > 1 ? pk[1] : "", e.RowKey, e.GetString("Token") ?? "", e.GetString("User") ?? "",
            e.GetString("Package") ?? "", e.GetDateTimeOffset("Updated") ?? DateTimeOffset.MinValue);
    }

    public async Task SaveAsync(PushDevice d, CancellationToken ct) =>
        await (await T(ct)).UpsertEntityAsync(new TableEntity($"{d.Company}|{d.Store}", d.DeviceId)
        {
            ["Token"] = d.Token, ["User"] = d.User, ["Package"] = d.Package, ["Updated"] = d.Updated,
        }, TableUpdateMode.Replace, ct);

    public async Task<IReadOnlyList<PushDevice>> ForStoreAsync(string company, string store, CancellationToken ct)
    {
        var list = new List<PushDevice>();
        await foreach (var e in (await T(ct)).QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {company + "|" + store}"), cancellationToken: ct))
            list.Add(Read(e));
        return list;
    }

    public async Task<IReadOnlyList<PushDevice>> ForDeviceAsync(string deviceId, CancellationToken ct)
    {
        var list = new List<PushDevice>();
        await foreach (var e in (await T(ct)).QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"RowKey eq {deviceId}"), cancellationToken: ct))
            list.Add(Read(e));
        return list;
    }

    public async Task DeleteAsync(string company, string store, string deviceId, CancellationToken ct) =>
        await (await T(ct)).DeleteEntityAsync($"{company}|{store}", deviceId, ETag.All, ct);
}

/// <summary>FCM HTTP v1 with the service account: a signed JWT exchanged for an access token (kept ~50 minutes).</summary>
/// <summary>
/// A Google access token for FCM without any key: the Function App's managed identity token is
/// exchanged at Google's STS (workload identity federation), then used to act as the service account.
/// </summary>
public sealed class GoogleFederatedToken(string provider, string serviceAccountEmail, HttpClient http)
{
    private static readonly Azure.Core.TokenRequestContext AzureRequest = new([Protocol.TokenExchangeAudience + "/.default"]);
    private readonly Azure.Identity.ManagedIdentityCredential _azure = new(Azure.Identity.ManagedIdentityId.SystemAssigned);

    public async Task<(string Token, DateTimeOffset Until)> GetAsync(CancellationToken ct)
    {
        var azure = (await _azure.GetTokenAsync(AzureRequest, ct)).Token;
        using var sts = await http.PostAsync("https://sts.googleapis.com/v1/token", new StringContent(new JsonObject
        {
            ["grantType"] = "urn:ietf:params:oauth:grant-type:token-exchange", ["audience"] = provider,
            ["scope"] = "https://www.googleapis.com/auth/cloud-platform", ["requestedTokenType"] = "urn:ietf:params:oauth:token-type:access_token",
            ["subjectToken"] = azure, ["subjectTokenType"] = "urn:ietf:params:oauth:token-type:jwt",
        }.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        var federated = JsonNode.Parse(await sts.Content.ReadAsStringAsync(ct))?.AsObject();
        var fed = federated?["access_token"]?.ToString() ?? throw new InvalidOperationException($"Google STS refused ({(int)sts.StatusCode}): {federated?["error_description"] ?? federated?["error"]}");
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://iamcredentials.googleapis.com/v1/projects/-/serviceAccounts/{Uri.EscapeDataString(serviceAccountEmail)}:generateAccessToken")
        {
            Content = new StringContent(new JsonObject { ["scope"] = new JsonArray("https://www.googleapis.com/auth/firebase.messaging") }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fed);
        using var res = await http.SendAsync(req, ct);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?.AsObject();
        var token = body?["accessToken"]?.ToString() ?? throw new InvalidOperationException($"Google refused to act as {serviceAccountEmail} ({(int)res.StatusCode}): {body?["error"]?["message"]}");
        var until = DateTimeOffset.TryParse(body?["expireTime"]?.ToString(), out var e) ? e.AddMinutes(-10) : DateTimeOffset.UtcNow.AddMinutes(50);
        return (token, until);
    }

    /// <summary>The managed identity token's issuer, audience and subject - what the Google provider must trust. No token is returned.</summary>
    public async Task<object> AzureClaimsAsync(CancellationToken ct)
    {
        var parts = (await _azure.GetTokenAsync(AzureRequest, ct)).Token.Split('.');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/').PadRight(parts[1].Length + (4 - parts[1].Length % 4) % 4, '=')));
        var c = JsonNode.Parse(json)!.AsObject();
        return new { iss = c["iss"]?.ToString(), aud = c["aud"]?.ToString(), sub = c["sub"]?.ToString() };
    }
}

public sealed class FcmSender : IFcmSender
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _email = "", _tokenUri = "https://oauth2.googleapis.com/token";
    private readonly RSA? _key;
    private (string Token, DateTimeOffset Until)? _access;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly GoogleFederatedToken? _federated;
    public string LastError { get; private set; } = "";

    public bool Configured => (_key is not null || _federated is not null) && ProjectId.Length > 0;
    public string ProjectId { get; } = "";
    public GoogleFederatedToken? Federated => _federated;
    public string Describe() => !Configured ? "not set up" : (_federated is not null ? "keyless (Azure identity)" : "service-account key") + (LastError.Length > 0 ? $"; last problem: {LastError}" : "");

    public FcmSender(string? serviceAccountJson, HttpClient http, ILogger logger, string? projectId = null, string? wifProvider = null, string? serviceAccountEmail = null)
    {
        _http = http;
        _logger = logger;
        // Keyless first (user, 1 Dec 2026: no keys to download or paste).
        if (!string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(wifProvider) && !string.IsNullOrWhiteSpace(serviceAccountEmail))
        {
            ProjectId = projectId.Trim();
            _federated = new GoogleFederatedToken(wifProvider.Trim(), serviceAccountEmail.Trim(), http);
            return;
        }
        if (string.IsNullOrWhiteSpace(serviceAccountJson)) return;
        try
        {
            var o = JsonNode.Parse(serviceAccountJson)!.AsObject();
            ProjectId = o["project_id"]?.ToString() ?? "";
            _email = o["client_email"]?.ToString() ?? "";
            _tokenUri = o["token_uri"]?.ToString() is { Length: > 0 } u ? u : _tokenUri;
            _key = RSA.Create();
            _key.ImportFromPem(o["private_key"]?.ToString() ?? "");
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            _logger.LogWarning("FCM_SERVICE_ACCOUNT is not a usable service-account key: {Error}", e.GetType().Name);
            _key = null;
            ProjectId = "";
        }
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        if (_access is { } a && a.Until > DateTimeOffset.UtcNow) return a.Token;
        await _gate.WaitAsync(ct);
        try
        {
            if (_access is { } b && b.Until > DateTimeOffset.UtcNow) return b.Token;
            if (_federated is not null)
            {
                _access = await _federated.GetAsync(ct);
                return _access.Value.Token;
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var head = B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
            var claims = B64(Encoding.UTF8.GetBytes(new JsonObject
            {
                ["iss"] = _email, ["scope"] = "https://www.googleapis.com/auth/firebase.messaging", ["aud"] = _tokenUri, ["iat"] = now, ["exp"] = now + 3600,
            }.ToJsonString()));
            var sig = B64(_key!.SignData(Encoding.ASCII.GetBytes($"{head}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            using var res = await _http.PostAsync(_tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = $"{head}.{claims}.{sig}",
            }), ct);
            var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?.AsObject();
            var token = body?["access_token"]?.ToString() ?? throw new InvalidOperationException($"Google token refused ({(int)res.StatusCode})");
            _access = (token, DateTimeOffset.UtcNow.AddSeconds((body?["expires_in"]?.GetValue<int>() ?? 3600) - 600));
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Signs in to Google (no message sent): "ok", or why not - for the portal's push status.</summary>
    public async Task<string> CheckSignInAsync(CancellationToken ct)
    {
        if (!Configured) return "not set up";
        try { await AccessTokenAsync(ct); return "ok"; }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or Azure.Identity.AuthenticationFailedException) { return e.Message; }
    }

    public async Task<SendResult> SendAsync(string token, IReadOnlyDictionary<string, string> data, CancellationToken ct)
    {
        if (!Configured) return SendResult.Failed;
        try
        {
            var payload = new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["token"] = token,
                    // Data only, high priority: the app builds the notification itself, so a tap
                    // opens the right list whether it was running or not.
                    ["data"] = new JsonObject(data.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))),
                    ["android"] = new JsonObject { ["priority"] = "HIGH", ["ttl"] = "86400s" },
                },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{ProjectId}/messages:send")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(ct));
            using var res = await _http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode) return SendResult.Sent;
            var text = await res.Content.ReadAsStringAsync(ct);
            // The app was uninstalled or its token replaced: forget the token.
            if (res.StatusCode == HttpStatusCode.NotFound || text.Contains("UNREGISTERED", StringComparison.Ordinal)) return SendResult.Unregistered;
            LastError = $"FCM {(int)res.StatusCode}: {(text.Length > 300 ? text[..300] : text)}";
            _logger.LogWarning("FCM send failed {Status}: {Body}", (int)res.StatusCode, text.Length > 300 ? text[..300] : text);
            return SendResult.Failed;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
        {
            LastError = e.Message.Length > 300 ? e.Message[..300] : e.Message;
            _logger.LogWarning("FCM send failed: {Error}", e.Message);
            return SendResult.Failed;
        }
    }
}

/// <summary>What the handhelds are told, and to whom.</summary>
public sealed class PushService(IFcmSender fcm, IPushTokens tokens, ILogger logger, string androidApps = "", string apiKey = "",
    Func<DateTimeOffset>? clock = null) : ICountEvents
{
    /// <summary>A token not refreshed for this long belongs to a handheld no longer in use: not sent to.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromDays(30);
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    private string AppIdFor(string package) =>
        androidApps.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(package, StringComparison.Ordinal))
            .Select(p => p[1].Trim()).FirstOrDefault() ?? "";

    /// <summary>The Firebase ids the app starts Firebase with (none of them secret); Enabled false when push is not set up.</summary>
    public object ConfigFor(string package)
    {
        var appId = AppIdFor(package);
        var enabled = fcm.Configured && appId.Length > 0 && apiKey.Length > 0;
        // The sender id is the project number, the second part of the app id (1:<number>:android:<hash>).
        var parts = appId.Split(':');
        return new
        {
            Enabled = enabled, ProjectId = enabled ? fcm.ProjectId : "", ApplicationId = enabled ? appId : "", ApiKey = enabled ? apiKey : "",
            SenderId = enabled && parts.Length > 2 ? parts[1] : "",
        };
    }

    /// <summary>The portal's push status (admin): set up or not, how, devices registered, and a test send.</summary>
    public async Task<object> StatusAsync(string company, CancellationToken ct)
    {
        object? azure = null;
        if (fcm is FcmSender { Federated: { } f })
        {
            try { azure = await f.AzureClaimsAsync(ct); } catch (Exception e) { azure = new { error = e.Message }; }
        }
        var googleSignIn = fcm is FcmSender sender ? await sender.CheckSignInAsync(ct) : "n/a";
        return new { configured = fcm.Configured, how = fcm.Describe(), googleSignIn, projectId = fcm.ProjectId, androidApps = androidApps, apiKeySet = apiKey.Length > 0, azureIdentity = azure };
    }

    public async Task<CountResult> RegisterAsync(string company, string store, string deviceId, string user, string token, string package, CancellationToken ct)
    {
        if (company.Length == 0 || store.Length == 0 || token.Length is 0 or > 4096) return CountResult.No("INVALID_REQUEST", "DataAreaId, WarehouseId and FcmToken are required.");
        foreach (var old in await tokens.ForDeviceAsync(deviceId, ct))
            if (old.Company != company || old.Store != store) await tokens.DeleteAsync(old.Company, old.Store, deviceId, ct);
        await tokens.SaveAsync(new PushDevice(company, store, deviceId, token, user, package, Now), ct);
        return CountResult.Ok(new { Registered = true });
    }

    /// <summary>Sends to every handheld of the store; tokens FCM no longer knows are forgotten. Answers how many got it.</summary>
    public async Task<int> NotifyStoreAsync(string company, string store, IReadOnlyDictionary<string, string> data, CancellationToken ct)
    {
        if (!fcm.Configured) return 0;
        var sent = 0;
        foreach (var d in await tokens.ForStoreAsync(company, store, ct))
        {
            if (Now - d.Updated > Stale) { await tokens.DeleteAsync(d.Company, d.Store, d.DeviceId, ct); continue; }
            switch (await fcm.SendAsync(d.Token, data, ct))
            {
                case SendResult.Sent: sent++; break;
                case SendResult.Unregistered: await tokens.DeleteAsync(d.Company, d.Store, d.DeviceId, ct); break;
            }
        }
        if (sent > 0) logger.LogInformation("push {Kind} {Count} to {Store}: {Sent} handheld(s)", data.GetValueOrDefault("kind"), data.GetValueOrDefault("countId"), store, sent);
        return sent;
    }

    private static Dictionary<string, string> Message(string kind, CountHeader h, string title, string body, IEnumerable<string>? bins = null) => new()
    {
        ["kind"] = kind, ["countId"] = h.CountId, ["store"] = h.Store, ["title"] = title, ["body"] = body,
        ["bins"] = bins is null ? "" : string.Join(",", bins),
    };

    private static string BinsText(IReadOnlyCollection<string> bins) =>
        bins.Count == 1 ? $"bin {bins.First()}" : bins.Count <= 4 ? $"bins {string.Join(", ", bins)}" : $"{bins.Count} bins";

    private static string PlacesText(int n) => n == 1 ? "1 location" : $"{n} locations";

    // ---------- the count events (ICountEvents): never stop the count's own action ----------

    private async Task Safe(Func<Task> send)
    {
        try { await send(); }
        catch (Exception e) when (e is RequestFailedException or HttpRequestException or InvalidOperationException) { logger.LogWarning("push not sent: {Error}", e.Message); }
    }

    public Task ReleasedAsync(CountHeader h, int bins, CancellationToken ct) => Safe(() => NotifyStoreAsync(h.Company, h.Store,
        Message("count", h, $"New count {h.CountId}", $"{(h.NoBins ? PlacesText(bins) : bins == 1 ? "1 bin" : $"{bins} bins")} to count{(h.Description.Length > 0 ? " · " + h.Description : "")}"), ct));

    public Task RecountAsync(CountHeader h, IReadOnlyCollection<string> bins, CancellationToken ct) => Safe(() => NotifyStoreAsync(h.Company, h.Store,
        Message("recount", h, $"Recount in {h.CountId}", $"Count {(h.NoBins ? PlacesText(bins.Count) : BinsText(bins))} again", bins), ct));

    public Task BinsAddedAsync(CountHeader h, IReadOnlyCollection<string> bins, CancellationToken ct) => Safe(() => NotifyStoreAsync(h.Company, h.Store,
        Message("count", h, $"Bins added to {h.CountId}", $"{BinsText(bins)} to count", bins), ct));

    public Task CancelledAsync(CountHeader h, CancellationToken ct) => Safe(() => NotifyStoreAsync(h.Company, h.Store,
        Message("cancelled", h, $"{h.CountId} cancelled", "Stop counting it. Nothing more is needed."), ct));
}
