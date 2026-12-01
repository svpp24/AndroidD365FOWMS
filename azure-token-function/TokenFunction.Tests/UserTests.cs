// Hub users (kept by the middleware), and portal sign-in with them (Users/Users.cs).
using System.Security.Cryptography;
using HsMobileOps.TokenFunction.Users;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class UserTests
{
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw=="; // 16 bytes 0..15
    private static DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static HubUser User(string id, string pin, bool portal = true, bool admin = false, bool active = true, string[]? wh = null, bool mustChange = false) => new()
    {
        UserId = id, Name = id + " name", PasswordHash = UserDirectory.Hash(pin, Salt, 1000), PasswordSalt = Salt,
        HashIterations = 1000, Active = active, MustChangePassword = mustChange, PortalAccess = portal || admin, PortalAdmin = admin,
        DefaultWarehouse = "S0104", Warehouses = (wh ?? ["S0104", "S0117"]).ToList(),
        Modules = [new ModuleRight { Module = "PO_RECEIVING", Allowed = true }],
    };

    /// <summary>Users as the portal saves them (the middleware is their master).</summary>
    private static async Task Seed(UserDirectory dir, string company, params HubUser[] users)
    {
        foreach (var u in users)
        {
            u.Company = company;
            await dir.SaveAsync(u, default);
        }
    }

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
        await Seed(dir, "bsp", User("SAHMED", "1234"));
        await Seed(dir, "BSR", User("SAHMED", "1234", admin: true));
        await Seed(dir, "BSK", User("SAHMED", "9999"));              // other PIN there
        await Seed(dir, "BSQ", User("SAHMED", "1234", portal: false)); // no portal access there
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
        await Seed(dir, "BSP", User("RMOHAN", "1234"));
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
        await Seed(dir, "BSP", User("W1", "1234", portal: false), User("W2", "1234", active: false), User("W3", "1234", mustChange: true));
        Assert.Equal("NO_PORTAL_ACCESS", (await dir.SignInAsync("W1", "1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("W2", "1234", default)).ErrorCode);
        Assert.Equal("MUST_CHANGE_PIN", (await dir.SignInAsync("W3", "1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("NOBODY", "1234", default)).ErrorCode);
    }

    [Fact]
    public async Task A_forced_PIN_change_at_the_portal_sets_the_new_PIN_and_signs_in()
    {
        var dir = Dir(out _);
        await Seed(dir, "BSP", User("W3", "1234", mustChange: true));
        Assert.Equal("INVALID_CREDENTIALS", (await dir.ChangePinAndSignInAsync("W3", "9999", "5678", default)).ErrorCode);
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("W3", "1234", "1234", default)).ErrorCode);
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("W3", "1234", "ab", default)).ErrorCode);
        var r = await dir.ChangePinAndSignInAsync("W3", "1234", "5678", default);
        Assert.Equal(("", "W3"), (r.ErrorCode, r.User!.UserId));
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("W3", "1234", default)).ErrorCode);
        Assert.Equal("", (await dir.SignInAsync("W3", "5678", default)).ErrorCode);
        Assert.False((await dir.GetAsync("BSP", "W3", default))!.MustChangePassword);
    }
}
