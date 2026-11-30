// Hub users pushed from D365FO, and portal sign-in with them (Users/Users.cs).
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Users;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class UserTests
{
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw=="; // 16 bytes 0..15
    private static DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static JsonObject User(string id, string pin, bool portal = true, bool admin = false, bool active = true, string[]? wh = null, bool mustChange = false) => new()
    {
        ["UserId"] = id, ["Name"] = id + " name", ["PasswordHash"] = UserDirectory.Hash(pin, Salt, 1000), ["PasswordSalt"] = Salt,
        ["HashIterations"] = 1000, ["Active"] = active, ["MustChangePassword"] = mustChange, ["CycleCountSupervisor"] = false,
        ["PortalAccess"] = portal, ["PortalAdmin"] = admin, ["DefaultWarehouse"] = "s0104",
        ["Warehouses"] = new JsonArray((wh ?? ["S0104", "S0117"]).Select(w => (JsonNode)w).ToArray()),
        ["Modules"] = new JsonArray(new JsonObject { ["Module"] = "PO_RECEIVING", ["Allowed"] = true }),
    };

    private static JsonObject Push(string company, params JsonObject[] users) => new()
    {
        ["Company"] = company, ["Full"] = true, ["SentAt"] = "2026-11-30T10:00:00Z",
        ["AllUserIds"] = new JsonArray(users.Select(u => (JsonNode)u["UserId"]!.GetValue<string>()).ToArray()),
        ["Users"] = new JsonArray(users.Select(u => (JsonNode)u).ToArray()),
    };

    private static UserDirectory Dir(out MemoryUserStore store) { store = new MemoryUserStore(); return new UserDirectory(store, () => now); }

    [Fact]
    public void The_hash_is_D365FOs_PBKDF2()
    {
        // HSMobileOpsPassword::hash = Rfc2898DeriveBytes(password, salt, iterations).GetBytes(32), base64.
        var expected = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2("1234"u8.ToArray(), Convert.FromBase64String(Salt), 1000, HashAlgorithmName.SHA1, 32));
        Assert.Equal(expected, UserDirectory.Hash("1234", Salt, 1000));
        Assert.Equal("", UserDirectory.Hash("", Salt, 1000));
    }

    [Fact]
    public async Task One_sign_in_covers_every_company_with_portal_access_and_the_same_PIN()
    {
        var dir = Dir(out _);
        await dir.SyncAsync(Push("bsp", User("SAHMED", "1234")), default);
        await dir.SyncAsync(Push("BSR", User("SAHMED", "1234", admin: true)), default);
        await dir.SyncAsync(Push("BSK", User("SAHMED", "9999")), default);              // other PIN there
        await dir.SyncAsync(Push("BSQ", User("SAHMED", "1234", portal: false)), default); // no portal access there
        var r = await dir.SignInAsync("sahmed", "1234", default);
        Assert.Equal("", r.ErrorCode);
        Assert.Equal(["BSP", "BSR"], r.User!.Companies.Keys.Order());
        Assert.Equal(["S0104", "S0117"], r.User.Companies["BSP"].Stores);
        Assert.True(r.User.Companies["BSR"].Admin);
        Assert.Equal(["*"], r.User.Companies["BSR"].Stores);
    }

    [Fact]
    public async Task Wrong_PINs_lock_for_15_minutes_and_an_admin_can_unlock()
    {
        var dir = Dir(out _);
        await dir.SyncAsync(Push("BSP", User("RMOHAN", "1234")), default);
        for (var i = 0; i < 4; i++) Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("RMOHAN", "0000", default)).ErrorCode);
        Assert.Equal("LOCKED_OUT", (await dir.SignInAsync("RMOHAN", "0000", default)).ErrorCode);
        Assert.Equal("LOCKED_OUT", (await dir.SignInAsync("RMOHAN", "1234", default)).ErrorCode); // right PIN, still locked
        now = now.AddMinutes(16);
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "1234", default)).ErrorCode);
        for (var i = 0; i < 5; i++) await dir.SignInAsync("RMOHAN", "0000", default);
        await dir.UnlockAsync("RMOHAN", default);
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "1234", default)).ErrorCode);
    }

    [Fact]
    public async Task No_portal_access_inactive_must_change_and_unknown_are_refused()
    {
        var dir = Dir(out _);
        await dir.SyncAsync(Push("BSP", User("W1", "1234", portal: false), User("W2", "1234", active: false), User("W3", "1234", mustChange: true)), default);
        Assert.Equal("NO_PORTAL_ACCESS", (await dir.SignInAsync("W1", "1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("W2", "1234", default)).ErrorCode);
        Assert.Equal("MUST_CHANGE_PIN", (await dir.SignInAsync("W3", "1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("NOBODY", "1234", default)).ErrorCode);
    }

    [Fact]
    public async Task A_push_drops_users_D365FO_no_longer_has_and_admin_implies_access()
    {
        var dir = Dir(out var store);
        await dir.SyncAsync(Push("BSP", User("A", "1"), User("B", "1")), default);
        var only = Push("BSP", User("A", "1", portal: false, admin: true));
        var (stored, removed) = await dir.SyncAsync(only, default);
        Assert.Equal((1, 1), (stored, removed));
        var a = Assert.Single(await store.ListAsync("BSP", default));
        Assert.True(a.PortalAccess);
        await Assert.ThrowsAsync<ArgumentException>(() => dir.SyncAsync(new JsonObject { ["Users"] = new JsonArray() }, default));
    }

    [Fact]
    public void The_push_key_must_match()
    {
        Assert.True(UserDirectory.PushKeyMatches("k1", "k1"));
        Assert.False(UserDirectory.PushKeyMatches("k2", "k1"));
        Assert.False(UserDirectory.PushKeyMatches("", ""));
        Assert.False(UserDirectory.PushKeyMatches("k1", null));
    }
}
