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
        UserId = id, Name = id + " name", PasswordHash = UserDirectory.Hash(pin, Salt, 1000, sha256: false), PasswordSalt = Salt,
        HashIterations = 1000, Active = active, MustChangePassword = mustChange, CountSupervisor = portal || admin, AllowDeviceLogin = true, PortalAdmin = admin,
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
        Assert.Equal(expected, UserDirectory.Hash("1234", Salt, 1000, sha256: false));
        Assert.Equal("", UserDirectory.Hash("", Salt, 1000, sha256: false));
    }

    [Fact]
    public async Task One_sign_in_covers_every_company_with_portal_access_and_the_same_PIN()
    {
        var dir = Dir(out _);
        await Seed(dir, "bsp", User("SAHMED", "pass1234"));
        await Seed(dir, "BSR", User("SAHMED", "pass1234", admin: true));
        await Seed(dir, "BSK", User("SAHMED", "pass9999"));              // other PIN there
        await Seed(dir, "BSQ", User("SAHMED", "pass1234", portal: false)); // no portal access there
        var r = await dir.SignInAsync("sahmed", "pass1234", default);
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
        await Seed(dir, "BSP", User("RMOHAN", "pass1234"));
        for (var i = 0; i < 4; i++) Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("RMOHAN", "0000", default)).ErrorCode);
        Assert.Equal("LOCKED_OUT", (await dir.SignInAsync("RMOHAN", "0000", default)).ErrorCode);
        Assert.Equal("LOCKED_OUT", (await dir.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode); // right PIN, still locked
        now = now.AddMinutes(16);
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode);
        for (var i = 0; i < 5; i++) await dir.SignInAsync("RMOHAN", "0000", default);
        await dir.UnlockAsync("RMOHAN", default);
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode);
    }

    [Fact]
    public async Task No_portal_access_inactive_must_change_and_unknown_are_refused()
    {
        var dir = Dir(out _);
        await Seed(dir, "BSP", User("W1", "pass1234", portal: false), User("W2", "pass1234", active: false), User("W3", "pass1234", mustChange: true));
        Assert.Equal("NO_PORTAL_ACCESS", (await dir.SignInAsync("W1", "pass1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("W2", "pass1234", default)).ErrorCode);
        Assert.Equal("MUST_CHANGE_PIN", (await dir.SignInAsync("W3", "pass1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("NOBODY", "pass1234", default)).ErrorCode);
    }

    [Fact]
    public async Task A_forced_PIN_change_at_the_portal_sets_the_new_PIN_and_signs_in()
    {
        var dir = Dir(out _);
        await Seed(dir, "BSP", User("W3", "pass1234", mustChange: true));
        Assert.Equal("INVALID_CREDENTIALS", (await dir.ChangePinAndSignInAsync("W3", "pass9999", "pass5678", default)).ErrorCode);
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("W3", "pass1234", "pass1234", default)).ErrorCode);
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("W3", "pass1234", "ab", default)).ErrorCode);
        var r = await dir.ChangePinAndSignInAsync("W3", "pass1234", "pass5678", default);
        Assert.Equal(("", "W3"), (r.ErrorCode, r.User!.UserId));
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("W3", "pass1234", default)).ErrorCode);
        Assert.Equal("", (await dir.SignInAsync("W3", "pass5678", default)).ErrorCode);
        Assert.False((await dir.GetAsync("BSP", "W3", default))!.MustChangePassword);
    }

    [Fact]
    public async Task The_global_admin_signs_in_with_the_setup_password_and_no_user_record()
    {
        var store = new MemoryUserStore();
        var hash = $"1000:{Salt}:{UserDirectory.Hash("S3cret!pw", Salt, 1000, sha256: false)}";
        var dir = new UserDirectory(store, () => now, globalAdminHash: hash);
        await Seed(dir, "BSP", User("SAHMED", "pass1234"));
        await Seed(dir, "BSR", User("OTHER", "pass1234", portal: false));
        var r = await dir.SignInAsync("Admin", "S3cret!pw", default);
        Assert.Equal("", r.ErrorCode);
        Assert.Equal(["BSP", "BSR"], r.User!.Companies.Keys.Order());
        Assert.All(r.User.Companies.Values, c => Assert.True(c.Admin && c.Counting && c.CanPost));
        Assert.NotNull(await dir.CurrentAsync("admin", default));
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("admin", "wrong", default)).ErrorCode);
        // Not set up: "admin" is an ordinary user ID that doesn't exist.
        var off = new UserDirectory(store, () => now);
        Assert.Equal("INVALID_CREDENTIALS", (await off.SignInAsync("admin", "S3cret!pw", default)).ErrorCode);
        Assert.Null(await off.CurrentAsync("admin", default));
    }

    [Fact]
    public async Task Portal_sign_in_needs_count_supervisor_or_portal_admin_and_old_Portal_access_becomes_count_supervisor()
    {
        var dir = Dir(out _);
        var none = User("NONE", "pass1234", portal: false);
        await Seed(dir, "BSP", none, User("ADM", "pass1234", portal: false, admin: true));
        Assert.Equal("NO_PORTAL_ACCESS", (await dir.SignInAsync("NONE", "pass1234", default)).ErrorCode);
        var adm = await dir.SignInAsync("ADM", "pass1234", default);
        Assert.True(adm.User!.Companies["BSP"].Counting);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<HubUser>("""{"UserId":"X","PortalAccess":true}""")!;
        Assert.True(legacy.CountSupervisor);
        Assert.DoesNotContain("PortalAccess", System.Text.Json.JsonSerializer.Serialize(legacy));
    }

    [Fact]
    public async Task Portal_access_is_remembered_15_seconds_and_a_change_saved_here_ends_it_at_once()
    {
        var store = new MemoryUserStore();
        var t = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
        var dir = new UserDirectory(store, () => t);
        await Seed(dir, "BSP", User("SAHMED", "pass1234"));
        Assert.NotNull(await dir.CurrentAsync("SAHMED", default));
        await store.UpsertAsync([In("BSP", User("SAHMED", "pass1234", active: false))], default);   // another instance's change
        Assert.NotNull(await dir.CurrentAsync("sahmed", default));                                             // remembered
        t = t.AddSeconds(16);
        Assert.Null(await dir.CurrentAsync("SAHMED", default));                                                // read again
        await dir.SaveAsync(In("BSP", User("SAHMED", "pass1234")), default);
        Assert.NotNull(await dir.CurrentAsync("SAHMED", default));
        await dir.SaveAsync(In("BSP", User("SAHMED", "pass1234", active: false)), default);         // saved here: at once
        Assert.Null(await dir.CurrentAsync("SAHMED", default));
    }

    private static HubUser In(string company, HubUser u) { u.Company = company; return u; }

    [Fact]
    public async Task A_PIN_signs_in_once_then_a_password_must_be_set()
    {
        // Passwords replace PINs (user, 6 Dec 2026): 8+ characters with a letter and a digit.
        var dir = Dir(out _);
        await Seed(dir, "BSP", User("OLDPIN", "1234"));
        var first = await dir.SignInAsync("OLDPIN", "1234", default);
        Assert.Equal("MUST_CHANGE_PIN", first.ErrorCode);
        Assert.Contains("Passwords replace PINs", first.Message);
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("OLDPIN", "1234", "abcdefgh", default)).ErrorCode); // no digit
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("OLDPIN", "1234", "12345678", default)).ErrorCode); // no letter
        Assert.Equal("POLICY", (await dir.ChangePinAndSignInAsync("OLDPIN", "1234", "ab12", default)).ErrorCode);     // too short
        Assert.Equal("", (await dir.ChangePinAndSignInAsync("OLDPIN", "1234", "Harbour 2026", default)).ErrorCode);
        Assert.Equal("", (await dir.SignInAsync("OLDPIN", "Harbour 2026", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("OLDPIN", "1234", default)).ErrorCode);
    }

    [Fact]
    public async Task An_older_SHA1_hash_is_made_again_with_SHA256_at_the_next_sign_in()
    {
        var dir = Dir(out var store);
        await Seed(dir, "BSP", User("RMOHAN", "pass1234"));
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode);
        var u = (await store.FindAsync("RMOHAN", default)).Single();
        Assert.Equal((UserDirectory.Sha256, UserDirectory.DefaultIterations), (u.HashAlgorithm, u.HashIterations));
        Assert.NotEqual(Salt, u.PasswordSalt);
        Assert.False(UserDirectory.NeedsRehash(u));
        // The same password still signs in, and a wrong one still doesn't.
        Assert.Equal("", (await dir.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode);
        Assert.Equal("INVALID_CREDENTIALS", (await dir.SignInAsync("RMOHAN", "pass12345", default)).ErrorCode);
    }
}
