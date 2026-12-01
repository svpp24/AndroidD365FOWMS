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
    private readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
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
}
