// Hazard counts from outside systems (Counting/HazardApi.cs): tokens signed with a key made here.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class HazardTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555", Audience = "api://inventory-hub-middleware", Client = "aaaaaaaa-0000-0000-0000-000000000001";
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
    private readonly RSA _key = RSA.Create(2048);

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string Token(string client = Client, string aud = Audience, string? iss = null, long? exp = null, RSA? key = null)
    {
        var head = B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"k1\"}"));
        var body = B64(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["iss"] = iss ?? $"https://login.microsoftonline.com/{Tenant}/v2.0", ["aud"] = aud, ["azp"] = client,
            ["exp"] = exp ?? _now.AddMinutes(30).ToUnixTimeSeconds(), ["nbf"] = _now.AddMinutes(-1).ToUnixTimeSeconds(),
        }.ToJsonString()));
        var sig = B64((key ?? _key).SignData(Encoding.ASCII.GetBytes(head + "." + body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"Bearer {head}.{body}.{sig}";
    }

    private (HazardApi Api, CountService Counts) New()
    {
        var check = new EntraTokenCheck(Tenant, Audience, new HashSet<string> { Client }, new HttpClient(), () => _now);
        check.AddKey("k1", _key);
        var counts = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance, () => _now);
        return (new HazardApi(counts, check, () => "https://contoso.operations.dynamics.com"), counts);
    }

    private const string Body = "{\"company\":\"bsp\",\"store\":\"aac\",\"reference\":\"HZ-1001\",\"description\":\"Leak in aisle 4\",\"due\":\"2026-12-02T08:00:00Z\"," +
                                "\"items\":[{\"itemId\":\"BSR-28255-0\",\"inventBatchId\":\"PAR74518\"}],\"bins\":[{\"binId\":\"A4-1\",\"location\":\"AAC\"}]}";

    [Fact]
    public async Task An_allowed_app_creates_a_draft_hazard_count_once_per_reference_and_reads_its_state()
    {
        var (api, counts) = New();
        var made = await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        Assert.Equal(201, made.Status);
        var v = Assert.Single(await counts.ListAsync("BSP", null, default));
        Assert.Equal((CountTypes.Hazard, "HZ-1001", CountStates.Draft, false), (v.Header.Type, v.Header.ExternalRef, v.State, v.Header.Released));
        Assert.Equal(("BSR-28255-0", "PAR74518"), (v.Header.Requested[0].ItemId, v.Header.Requested[0].InventBatchId));
        Assert.Equal(["A4-1"], v.Bins.Select(b => b.BinId));
        Assert.Equal("App " + Client, v.Header.CreatedBy);

        var again = await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        Assert.Equal(200, again.Status);
        Assert.Single(await counts.ListAsync("BSP", null, default));

        var status = await api.HandleAsync("GET", "hz-1001", new Dictionary<string, string> { ["company"] = "bsp" }, Token(), "", default);
        var json = JsonSerializer.Serialize(status.Body);
        Assert.Contains("\"countId\":\"AAC-C-0001\"", json);
        Assert.Contains("\"state\":\"Draft\"", json);
    }

    [Fact]
    public async Task Tokens_from_other_apps_tenants_audiences_keys_or_out_of_date_are_refused()
    {
        var (api, counts) = New();
        async Task<int> Call(string? auth) => (await api.HandleAsync("POST", "", new Dictionary<string, string>(), auth, Body, default)).Status;
        Assert.Equal(401, await Call(null));
        Assert.Equal(401, await Call(Token(client: "bbbbbbbb-0000-0000-0000-000000000002")));
        Assert.Equal(401, await Call(Token(aud: "api://something-else")));
        Assert.Equal(401, await Call(Token(iss: "https://login.microsoftonline.com/99999999-0000-0000-0000-000000000000/v2.0")));
        Assert.Equal(401, await Call(Token(exp: _now.AddMinutes(-10).ToUnixTimeSeconds())));
        Assert.Equal(401, await Call(Token(key: RSA.Create(2048))));
        Assert.Empty(await counts.ListAsync("BSP", null, default));
        // Not set up at all: says so, without looking at the token.
        var off = new HazardApi(counts, null, () => "r");
        Assert.Equal(503, (await off.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default)).Status);
    }

    private sealed class FakeSender : IWebhookSender
    {
        public List<(string Url, string Body, IReadOnlyDictionary<string, string> Headers)> Calls { get; } = [];
        public int Answer { get; set; } = 200;
        public Task<(int Status, string Error)> PostAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            Calls.Add((url, body, headers));
            return Task.FromResult((Answer, Answer == 200 ? "" : $"HTTP {Answer}"));
        }
    }

    private (HazardApi Api, CountService Counts, FakeSender Sender, Func<DateTimeOffset, DateTimeOffset> Move) NewQueued()
    {
        var now = _now;
        var check = new EntraTokenCheck(Tenant, Audience, new HashSet<string> { Client }, new HttpClient(), () => now);
        check.AddKey("k1", _key);
        var counts = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance, () => now);
        var sender = new FakeSender();
        var hooks = new HazardHooks(new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardWebhook>(),
            new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardRequest>(HazardHooks.Columns), new HsMobileOps.TokenFunction.Hub.MemoryBlobs(), sender, () => now);
        return (new HazardApi(counts, check, () => "https://contoso.operations.dynamics.com", hooks), counts, sender, t => now = t);
    }

    [Fact]
    public async Task With_a_webhook_the_request_is_queued_made_by_the_timer_and_the_app_is_called_signed()
    {
        var (api, counts, sender, _) = NewQueued();
        var (_, secret) = await api.Hooks!.SaveHookAsync(Client, "Hazard system", "https://hazard.example.com/hook", true, "001", default);
        Assert.StartsWith("whsec_", secret);
        var made = await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        Assert.Equal(202, made.Status);
        var id = JsonSerializer.SerializeToNode(made.Body)!["requestId"]!.ToString();
        Assert.Empty(await counts.ListAsync("BSP", null, default));
        // The same reference while queued: the same request.
        var again = await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        Assert.Equal(id, JsonSerializer.SerializeToNode(again.Body)!["requestId"]!.ToString());

        Assert.Equal(1, await api.RunQueueAsync(default));
        var v = Assert.Single(await counts.ListAsync("BSP", null, default));
        Assert.Equal("HZ-1001", v.Header.ExternalRef);
        var call = Assert.Single(sender.Calls);
        Assert.Equal("count.created", call.Headers["X-InventoryHub-Event"]);
        Assert.Contains($"\"countId\":\"{v.Header.CountId}\"", call.Body);
        var expected = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret!),
            Encoding.UTF8.GetBytes(call.Headers["X-InventoryHub-Timestamp"] + "." + call.Body))).ToLowerInvariant();
        Assert.Equal(expected, call.Headers["X-InventoryHub-Signature"]);

        var status = await api.HandleAsync("GET", "requests/" + id, new Dictionary<string, string>(), Token(), "", default);
        Assert.Contains("\"state\":\"Created\"", JsonSerializer.Serialize(status.Body));
        Assert.Equal(0, await api.RunQueueAsync(default));
    }

    [Fact]
    public async Task A_webhook_that_does_not_answer_is_tried_again_later_then_marked_failed()
    {
        var (api, _, sender, move) = NewQueued();
        await api.Hooks!.SaveHookAsync(Client, "", "https://hazard.example.com/hook", true, "001", default);
        sender.Answer = 500;
        await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        await api.RunQueueAsync(default);
        Assert.Single(sender.Calls);
        await api.RunQueueAsync(default);
        Assert.Single(sender.Calls); // not due yet
        var t = _now;
        foreach (var wait in new[] { 1, 5, 15, 60, 360 })
        {
            t = t.AddMinutes(wait);
            move(t);
            await api.RunQueueAsync(default);
        }
        Assert.Equal(6, sender.Calls.Count);
        var r = Assert.Single(await api.Hooks.RecentAsync(10, default));
        Assert.Equal((HazardHooks.Created, HazardHooks.DeliveryFailed), (r.State, r.Delivery));
        sender.Answer = 200;
        await api.Hooks.ResendAsync(r.RequestId, default);
        await api.RunQueueAsync(default);
        Assert.Equal(HazardHooks.DeliveryDone, (await api.Hooks.RequestAsync(r.RequestId, default))!.Delivery);
    }

    [Fact]
    public async Task Without_a_webhook_small_requests_stay_direct_and_bad_ones_fail_in_the_queue_with_a_reason()
    {
        var (api, counts, _, _) = NewQueued();
        Assert.Equal(201, (await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default)).Status);
        await api.Hooks!.SaveHookAsync(Client, "", "https://hazard.example.com/hook", true, "001", default);
        var bad = Body.Replace("HZ-1001", "HZ-2");
        Assert.Equal(202, (await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), bad, default)).Status);
        // A request the count rules refuse: Failed, with D365's reason, and the app told.
        await api.Hooks.RunAsync((_, _, _) => Task.FromResult(new HazardAnswer(400, new { success = false, errorCode = "NO_STORE", message = "Choose a store." })), default);
        var r = (await api.Hooks.RecentAsync(10, default)).Single();
        Assert.Equal(HazardHooks.Failed, r.State);
        Assert.Equal("NO_STORE", r.ErrorCode);
        Assert.Single(await counts.ListAsync("BSP", null, default));
        Assert.Null(HazardHooks.UrlProblem("https://a.example.com/x"));
        Assert.NotNull(HazardHooks.UrlProblem("http://a.example.com/x"));
        Assert.NotNull(HazardHooks.UrlProblem("https://localhost/x"));
    }

    [Fact]
    public async Task Every_request_of_an_allowed_app_is_in_the_history_with_its_body_and_answer()
    {
        var (api, _, _, move) = NewQueued();
        Task<HazardAnswer> Post(string body, string? auth = null) { move(_now = _now.AddSeconds(1)); return api.HandleAsync("POST", "", new Dictionary<string, string>(), auth ?? Token(), body, default); }
        Assert.Equal(201, (await Post(Body)).Status);
        Assert.Equal(200, (await Post(Body)).Status);
        Assert.Equal(400, (await Post("{\"company\":\"bsp\"}")).Status);
        Assert.Equal(400, (await Post("not json")).Status);
        Assert.Equal(401, (await Post(Body, Token(aud: "api://something-else"))).Status);
        await api.HandleAsync("GET", "HZ-1001", new Dictionary<string, string> { ["company"] = "BSP" }, Token(), "", default);

        var all = await api.Hooks!.HistoryAsync("", "", default);
        Assert.Equal([HazardHooks.Failed, HazardHooks.Failed, HazardHooks.Repeated, HazardHooks.Created], all.Select(r => r.State));
        var made = all[^1];
        Assert.Equal((true, 201, "BSP", "AAC", "HZ-1001", 2, "AAC-C-0001", Client), (made.Direct, made.HttpStatus, made.Company, made.Store, made.Reference, made.Lines, made.CountId, made.Client));
        Assert.Contains("\"countId\":\"AAC-C-0001\"", made.Answer);
        Assert.Equal(Body, await api.Hooks.BodyAsync(made.RequestId, default));
        Assert.Equal("not json", await api.Hooks.BodyAsync(all[0].RequestId, default));
        Assert.Equal("INVALID_REQUEST", all[1].ErrorCode);
        Assert.Single(await api.Hooks.HistoryAsync(HazardHooks.Created, "hz-10", default));
        // Not work for the queue, not on the webhooks page, and nothing to send again.
        Assert.Equal(0, await api.RunQueueAsync(default));
        Assert.Empty(await api.Hooks.RecentAsync(10, default));
        Assert.Null(await api.Hooks.ResendAsync(made.RequestId, default));
    }

    [Fact]
    public async Task A_queued_request_is_one_record_and_keeps_its_body_after_the_count_is_made()
    {
        var (api, _, _, _) = NewQueued();
        await api.Hooks!.SaveHookAsync(Client, "Hazard system", "https://hazard.example.com/hook", true, "001", default);
        await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        var r = Assert.Single(await api.Hooks.HistoryAsync("", "", default));
        Assert.Equal((HazardHooks.Queued, false), (r.State, r.Direct));
        await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default);
        Assert.Contains(r.RequestId, Assert.Single(await api.Hooks.HistoryAsync(HazardHooks.Repeated, "", default)).Note);
        await api.RunQueueAsync(default);
        Assert.Equal(HazardHooks.Created, (await api.Hooks.RequestAsync(r.RequestId, default))!.State);
        // A bin that can't be used is left out of the count: the history says so.
        await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body.Replace("HZ-1001", "HZ-3").Replace("A4-1", "BAD BIN!"), default);
        await api.RunQueueAsync(default);
        Assert.StartsWith("1 bin(s) not added", Assert.Single(await api.Hooks.HistoryAsync("", "HZ-3", default)).Note);
        Assert.Equal(Body, await api.Hooks.BodyAsync(r.RequestId, default));
    }

    [Fact]
    public async Task An_unknown_company_or_store_is_refused_and_an_unreadable_list_stops_nothing()
    {
        var counts = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance, () => _now);
        var check = new EntraTokenCheck(Tenant, Audience, new HashSet<string> { Client }, new HttpClient(), () => _now);
        check.AddKey("k1", _key);
        var hooks = new HazardHooks(new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardWebhook>(), new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardRequest>(HazardHooks.Columns),
            new HsMobileOps.TokenFunction.Hub.MemoryBlobs(), new FakeSender(), () => _now);
        var asked = new List<string>();
        Func<IReadOnlyCollection<string>> stores = () => ["AAC"];
        var api = new HazardApi(counts, check, () => "r", hooks, places: new HazardPlaces(_ => Task.FromResult<IReadOnlyList<string>>(["BSP"]),
            (c, _) => { asked.Add(c); return Task.FromResult(stores()); }));
        async Task<(int Status, string Json)> Post(string body)
        {
            var a = await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), body, default);
            return (a.Status, JsonSerializer.Serialize(a.Body));
        }

        var (status, json) = await Post(Body.Replace("\"bsp\"", "\"bspp\""));
        Assert.Equal(400, status);
        Assert.Contains("UNKNOWN_COMPANY", json);
        Assert.Empty(asked); // a company that isn't ours is never read from D365FO
        (status, json) = await Post(Body.Replace("\"aac\"", "\"aacc\""));
        Assert.Equal(400, status);
        Assert.Contains("UNKNOWN_STORE", json);
        Assert.Empty(await counts.ListAsync("BSP", null, default));
        Assert.Equal(["UNKNOWN_STORE", "UNKNOWN_COMPANY"], (await hooks.HistoryAsync("", "", default)).Select(r => r.ErrorCode).OrderDescending());
        // Refused at once for an app with a webhook too, not queued first.
        await hooks.SaveHookAsync(Client, "", "https://hazard.example.com/hook", true, "001", default);
        Assert.Equal(400, (await Post(Body.Replace("\"aac\"", "\"aacc\""))).Status);
        await hooks.DeleteHookAsync(Client, default);

        Assert.Equal(201, (await Post(Body)).Status);
        stores = () => [];
        Assert.Equal(201, (await Post(Body.Replace("HZ-1001", "HZ-2"))).Status);
        stores = () => throw new InvalidOperationException("down");
        Assert.Equal(201, (await Post(Body.Replace("HZ-1001", "HZ-3"))).Status);
        Assert.Contains("could not be checked", Assert.Single(await hooks.HistoryAsync("", "HZ-3", default)).Note);
    }

    [Fact]
    public async Task The_answer_lists_every_bin_left_out_and_why()
    {
        var (api, counts, sender, _) = NewQueued();
        const string bins = "[{\"binId\":\"A4-1\"},{\"binId\":\"BAD BIN!\"},{\"location\":\"AAC\"},{\"binId\":\"a4-1\"},\"text\",{\"binId\":\"A4-2\"}]";
        var body = "{\"company\":\"bsp\",\"store\":\"aac\",\"reference\":\"HZ-9\",\"bins\":" + bins + "}";
        var json = JsonSerializer.SerializeToNode((await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), body, default)).Body)!;
        Assert.Equal(2, json["binsAdded"]!.GetValue<int>());
        var left = json["binsNotAdded"]!.AsArray().Select(x => x!.ToString()).ToList();
        Assert.Equal(["row 2", "row 3", "row 4", "row 5"], left.Select(x => x.Split(':')[0]));
        Assert.Contains("BAD BIN!", left[0]);
        Assert.Equal(["A4-1", "A4-2"], Assert.Single(await counts.ListAsync("BSP", null, default)).Bins.Select(b => b.BinId).Order());

        // Every bin good: an empty list, not a missing one.
        json = JsonSerializer.SerializeToNode((await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default)).Body)!;
        Assert.Empty(json["binsNotAdded"]!.AsArray());

        // More than a count can have: each one over is named; the history keeps the first 100.
        var many = body.Replace("HZ-9", "HZ-10").Replace(bins, JsonSerializer.Serialize(Enumerable.Range(1, CountRules.MaxBins + 150).Select(i => new { binId = $"B{i}" })));
        await api.Hooks!.SaveHookAsync(Client, "", "https://hazard.example.com/hook", true, "001", default);
        var asked = JsonSerializer.SerializeToNode((await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), many, default)).Body)!;
        await api.RunQueueAsync(default);
        // Queued: the webhook and the request's state say it.
        var told = JsonNode.Parse(Assert.Single(sender.Calls).Body)!;
        Assert.Equal((CountRules.MaxBins, 101), (told["binsAdded"]!.GetValue<int>(), told["binsNotAdded"]!.AsArray().Count));
        Assert.Equal("and 50 more", told["binsNotAdded"]![100]!.ToString());
        var state = JsonSerializer.SerializeToNode((await api.HandleAsync("GET", "requests/" + asked["requestId"], new Dictionary<string, string>(), Token(), "", default)).Body)!;
        Assert.Equal(101, state["binsNotAdded"]!.AsArray().Count);
    }

    private sealed class BrokenBlobs : HsMobileOps.TokenFunction.Hub.IBlobs
    {
        public Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct) => throw new IOException("no storage");
        public Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct) => throw new IOException("no storage");
        public Task DeleteAsync(string path, CancellationToken ct) => throw new IOException("no storage");
    }

    [Fact]
    public async Task A_history_that_cannot_be_written_does_not_change_the_answer()
    {
        var (_, counts) = New();
        var check = new EntraTokenCheck(Tenant, Audience, new HashSet<string> { Client }, new HttpClient(), () => _now);
        check.AddKey("k1", _key);
        var hooks = new HazardHooks(new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardWebhook>(), new HsMobileOps.TokenFunction.Hub.MemoryRows<HazardRequest>(HazardHooks.Columns), new BrokenBlobs(), new FakeSender(), () => _now);
        var api = new HazardApi(counts, check, () => "r", hooks);
        Assert.Equal(201, (await api.HandleAsync("POST", "", new Dictionary<string, string>(), Token(), Body, default)).Status);
    }
}
