// The portal API (Portal/PortalApi.cs, docs/portal-api.md): sign-in cookie, company and store access,
// admin pages, and a count from creation to the journal through the API.
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class PortalTests
{
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw==";
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 3)).ToArray());

    private sealed class World
    {
        public MemoryCountStore Store { get; } = new();
        public FakeD365Counting D365 { get; } = new();
        public UserDirectory Users { get; }
        public CountService Counts { get; }
        public PortalApi Api { get; }
        public string? Cookie;

        public World()
        {
            Users = new UserDirectory(new MemoryUserStore());
            Counts = new CountService(Store, D365, NullLogger.Instance);
            Api = new PortalApi(Users, Counts, Store, new SessionTokens(Key), () => "https://contoso.operations.dynamics.com");
        }

        public async Task<(int Status, JsonNode? Body)> Call(string method, string path, object? body = null, string company = "BSP", string? raw = null)
        {
            var q = new Dictionary<string, string> { ["company"] = company };
            var text = raw ?? (body is null ? "" : System.Text.Json.JsonSerializer.Serialize(body));
            var a = await Api.HandleAsync(new PortalRequest(method, path, q, Cookie, text, raw is null ? "application/json" : "text/csv"), default);
            if (a.Headers.TryGetValue("Set-Cookie", out var set))
            {
                var v = set.Split(';')[0][(PortalApi.CookieName.Length + 1)..];
                Cookie = v.Length == 0 ? null : $"{PortalApi.CookieName}={v}";
            }
            var s = Encoding.UTF8.GetString(a.Body);
            return (a.Status, s.StartsWith('{') || s.StartsWith('[') ? JsonNode.Parse(s) : JsonValue.Create(s));
        }

        public async Task Push(string company, string id, bool admin, params string[] stores) => await Users.SyncAsync(new JsonObject
        {
            ["Company"] = company,
            ["AllUserIds"] = new JsonArray((await Users.ListAsync(company, default)).Select(u => u.UserId).Append(id).Distinct().Select(x => (JsonNode)x).ToArray()),
            ["Users"] = new JsonArray(new JsonObject
            {
                ["UserId"] = id, ["Name"] = id, ["PasswordHash"] = UserDirectory.Hash("1234", Salt, 1000), ["PasswordSalt"] = Salt, ["HashIterations"] = 1000,
                ["Active"] = true, ["PortalAccess"] = true, ["PortalAdmin"] = admin, ["Warehouses"] = new JsonArray(stores.Select(s => (JsonNode)s).ToArray()),
            }),
        }, default);
    }

    [Fact]
    public async Task Sign_in_sets_a_cookie_and_every_call_needs_it()
    {
        var w = new World();
        await w.Push("BSP", "SAHMED", false, "S0104");
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
        Assert.Equal(401, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "0000" })).Status);
        var (status, body) = await w.Call("POST", "signin", new { userId = "sahmed", pin = "1234" });
        Assert.Equal(200, status);
        Assert.Equal(["S0104"], body!["user"]!["companies"]!["BSP"]!["stores"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.NotNull(w.Cookie);
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
        await w.Call("POST", "signout");
        Assert.Null(w.Cookie);
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
    }

    [Fact]
    public async Task A_device_session_is_not_a_portal_cookie()
    {
        var w = new World();
        await w.Push("BSP", "SAHMED", false, "S0104");
        var device = new SessionTokens(Key).Issue("dev-1", "https://contoso.operations.dynamics.com", DateTimeOffset.UtcNow).Token;
        w.Cookie = $"{PortalApi.CookieName}={device}";
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
    }

    [Fact]
    public async Task Company_and_store_access_and_admin_pages_are_checked_on_every_call()
    {
        var w = new World();
        await w.Push("BSP", "SAHMED", false, "S0104");
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "1234" });
        Assert.Equal(403, (await w.Call("GET", "counts", company: "BSR")).Status);
        Assert.Equal(403, (await w.Call("POST", "counts", new { store = "S0117", type = "Blind", bins = new[] { new { binId = "F01" } }, release = true })).Status);
        Assert.Equal(403, (await w.Call("GET", "admin/users")).Status);
        var created = await w.Call("POST", "counts", new { store = "S0104", type = "Blind", description = "x", bins = new[] { new { binId = "F01" } }, release = true });
        Assert.Equal(200, created.Status);
        // Someone else's store: invisible, as if it didn't exist.
        await w.Counts.CreateAsync("r", "BSP", "S0117", CountTypes.Blind, "", "", null, [new BinInput("X1")], true, new Actor("HO", "Portal"), default);
        Assert.Single((await w.Call("GET", "counts")).Body!.AsArray());
        Assert.Equal(404, (await w.Call("GET", "counts/S0117-C-0001")).Status);
        // Portal access taken away in D365FO: the next call is refused.
        await w.Users.SyncAsync(new JsonObject { ["Company"] = "BSP", ["AllUserIds"] = new JsonArray(), ["Users"] = new JsonArray() }, default);
        Assert.Equal(401, (await w.Call("GET", "counts")).Status);
    }

    [Fact]
    public async Task A_count_through_the_API_from_bins_to_the_journal()
    {
        var w = new World();
        await w.Push("BSP", "HOADMIN", true);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "1234" });
        var id = (await w.Call("POST", "counts", new { store = "S0104", type = "Blind", description = "front", bins = Array.Empty<object>(), release = false })).Body!["countId"]!.GetValue<string>();
        var up = await w.Call("POST", $"counts/{id}/bins/upload", raw: "Bin,Location,Description\nF01,A-01,x\nF02,,\nbad bin,,\n");
        Assert.Equal(2, up.Body!["added"]!.GetValue<int>());
        Assert.Single(up.Body["errors"]!.AsArray());
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/release")).Status);
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s1", false, [new CountLine { ItemId = "40115", Quantity = 7 }], "d1", new Actor("W", "Handheld d1"), default);
        await w.Counts.SubmitBinAsync("BSP", id, "F02", "s2", true, [], "d1", new Actor("W", "Handheld d1"), default);
        var one = (await w.Call("GET", $"counts/{id}")).Body!;
        Assert.Equal(CountStates.Review, one["count"]!["state"]!.GetValue<string>());
        Assert.Equal(1, one["count"]!["varianceLines"]!.GetValue<int>());            // 7 counted, fake on-hand 10
        var lines = (await w.Call("GET", $"counts/{id}/bins/F01/versions/1")).Body!.AsArray();
        Assert.Equal(10, lines.Single()!["onHand"]!.GetValue<decimal>());
        await w.Call("POST", $"counts/{id}/recount", new { bins = new[] { "F01" } });
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s3", false, [new CountLine { ItemId = "40115", Quantity = 10 }], "d1", new Actor("W", "Handheld d1"), default);
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/bins/F01/accept", new { version = 2 })).Status);
        await w.Call("POST", $"counts/{id}/accept-all");

        // Another open count in the store counted the same item: 409 until decided.
        var other = (await w.Call("POST", "counts", new { store = "S0104", type = "Blind", bins = new[] { new { binId = "B01" } }, release = true })).Body!["countId"]!.GetValue<string>();
        await w.Counts.SubmitBinAsync("BSP", other, "B01", "o1", false, [new CountLine { ItemId = "40115", Quantity = 2 }], "d2", new Actor("V", "Handheld d2"), default);
        var blocked = await w.Call("POST", $"counts/{id}/journal");
        Assert.Equal((409, "OVERLAPS_UNDECIDED"), (blocked.Status, blocked.Body!["errorCode"]!.GetValue<string>()));
        var o = (await w.Call("GET", $"counts/{id}/overlaps")).Body!.AsArray().Single()!;
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/overlaps", new { stockKey = o["stockKey"]!.GetValue<string>(), otherCountId = other, decision = "This" })).Status);
        var j = await w.Call("POST", $"counts/{id}/journal");
        Assert.Equal(200, j.Status);
        Assert.Equal(10m, w.D365.Written.Single().Lines.Single().Counted);
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/post")).Status);
        Assert.Contains((await w.Call("GET", "log")).Body!.AsArray(), r => r!["what"]!.GetValue<string>().Contains("posted"));
        Assert.Contains("Bin,Location", (await w.Call("GET", "bins-template")).Body!.GetValue<string>());
    }

    [Fact]
    public async Task Admins_see_users_unlock_them_and_keep_the_setup()
    {
        var w = new World();
        await w.Push("BSP", "HOADMIN", true);
        await w.Push("BSR", "RMOHAN", false, "R0201");
        for (var i = 0; i < 5; i++) await w.Users.SignInAsync("RMOHAN", "0000", default);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "1234" });
        Assert.Equal(403, (await w.Call("GET", "admin/users", company: "BSR")).Status);     // not HOADMIN's company
        await w.Push("BSR", "HOADMIN", true);
        var list = (await w.Call("GET", "admin/users", company: "BSR")).Body!.AsArray();
        Assert.NotNull(list.Single(u => u!["userId"]!.GetValue<string>() == "RMOHAN")!["lockedUntil"]);
        await w.Call("POST", "admin/users/RMOHAN/unlock", company: "BSR");
        Assert.Equal("", (await w.Users.SignInAsync("RMOHAN", "1234", default)).ErrorCode);
        Assert.Equal(200, (await w.Call("POST", "admin/setup", new { autoPost = new { Blind = false, Hazard = true, WallToWall = true }, autoPostHourUtc = 21 })).Status);
        var setup = (await w.Call("GET", "admin/setup")).Body!;
        Assert.Equal(21, setup["autoPostHourUtc"]!.GetValue<int>());
        Assert.False(setup["autoPost"]!["Blind"]!.GetValue<bool>());
        Assert.Equal(400, (await w.Call("POST", "admin/setup", new { autoPost = new { }, autoPostHourUtc = 30 })).Status);
    }
}
