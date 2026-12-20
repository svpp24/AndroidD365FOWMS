using HsMobileOps.TokenFunction.Hub;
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
        public MemoryBlobs Blobs { get; } = new();
        public string? Cookie;
        /// <summary>The portal's clock when set; the X-Portal-Idle header the browser sends when set.</summary>
        public DateTimeOffset? Now;
        public string? Idle;

        public World(byte[]? mfaKey = null, HazardApi? hazard = null)
        {
            Users = mfaKey is null ? new UserDirectory(new MemoryUserStore()) : new UserDirectory(new MemoryUserStore(), () => Now ?? DateTimeOffset.UtcNow, mfaKey: mfaKey);
            Counts = new CountService(Store, D365, NullLogger.Instance);
            Api = new PortalApi(Users, Counts, Store, new SessionTokens(Key), () => "https://contoso.operations.dynamics.com", clock: () => Now ?? DateTimeOffset.UtcNow, rowFiles: Blobs, hazard: hazard,
                reasons: new CountReasons(new MemoryRows<ItemReason>(), Store, Counts));
        }

        public async Task<(int Status, JsonNode? Body)> Call(string method, string path, object? body = null, string company = "BSP", string? raw = null,
            Dictionary<string, string>? query = null)
        {
            var q = new Dictionary<string, string>(query ?? []) { ["company"] = company };
            var text = raw ?? (body is null ? "" : System.Text.Json.JsonSerializer.Serialize(body));
            var a = await Api.HandleAsync(new PortalRequest(method, path, q, Cookie, text, raw is null ? "application/json" : "text/csv", Idle: Idle), default);
            if (a.Headers.TryGetValue("Set-Cookie", out var set))
            {
                var v = set.Split(';')[0][(PortalApi.CookieName.Length + 1)..];
                Cookie = v.Length == 0 ? null : $"{PortalApi.CookieName}={v}";
            }
            var s = Encoding.UTF8.GetString(a.Body);
            return (a.Status, s.StartsWith('{') || s.StartsWith('[') ? JsonNode.Parse(s) : JsonValue.Create(s));
        }

        /// <summary>A portal user, saved as the portal's Users page saves one.</summary>
        public Task Push(string company, string id, bool admin, params string[] stores) => Users.SaveAsync(new HubUser
        {
            Company = company, UserId = id, Name = id, PasswordHash = UserDirectory.Hash("pass1234", Salt, 1000, sha256: false), PasswordSalt = Salt, HashIterations = 1000,
            Active = true, CountSupervisor = true, PortalAdmin = admin, Warehouses = stores.ToList(),
        }, default);
    }

    [Fact]
    public async Task Hazard_requests_and_api_setup_are_for_admins()
    {
        var hooks = new HazardHooks(new MemoryRows<HazardWebhook>(), new MemoryRows<HazardRequest>(HazardHooks.Columns), new MemoryBlobs(), new HttpWebhookSender(new HttpClient()));
        var w = new World(hazard: new HazardApi(null!, null, () => "r", hooks));
        await hooks.KeepAsync("APP-1", "{\"company\":\"bsp\",\"store\":\"s0104\",\"reference\":\"HZ-1\",\"items\":[{\"itemId\":\"1\"}]}",
            new HazardAnswer(201, new { success = true, created = true, countId = "S0104-C-0001", state = "Draft" }), default);
        await hooks.KeepAsync("APP-1", "{\"reference\":\"HZ-2\"}", new HazardAnswer(400, new { success = false, errorCode = "INVALID_REQUEST", message = "no" }), default);
        await w.Push("BSP", "BOSS", true);
        await w.Push("BSP", "SAHMED", false, "S0104");
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal(403, (await w.Call("GET", "admin/hazard/requests")).Status);
        Assert.Equal(403, (await w.Call("GET", "admin/hazard/setup")).Status);
        await w.Call("POST", "signin", new { userId = "BOSS", pin = "pass1234" });

        var (status, list) = await w.Call("GET", "admin/hazard/requests", query: new() { ["state"] = "Created" });
        Assert.Equal(200, status);
        Assert.Equal((1, 2, 1, 1), (list!["total"]!.GetValue<int>(), list["all"]!.GetValue<int>(), list["created"]!.GetValue<int>(), list["failed"]!.GetValue<int>()));
        var row = list["rows"]![0]!;
        Assert.Equal(("HZ-1", "S0104", "S0104-C-0001"), (row["reference"]!.GetValue<string>(), row["store"]!.GetValue<string>(), row["countId"]!.GetValue<string>()));
        Assert.Equal(1, (await w.Call("GET", "admin/hazard/requests", query: new() { ["store"] = "S0104" })).Body!["all"]!.GetValue<int>());
        var one = (await w.Call("GET", "admin/hazard/requests/" + row["requestId"]!.GetValue<string>())).Body!;
        Assert.Contains("\"itemId\":\"1\"", one["body"]!.GetValue<string>());
        Assert.Contains("S0104-C-0001", one["answer"]!.GetValue<string>());
        Assert.Equal(201, one["request"]!["httpStatus"]!.GetValue<int>());
        Assert.Equal(404, (await w.Call("GET", "admin/hazard/requests/HZR-NONE")).Status);

        var setup = (await w.Call("GET", "admin/hazard/setup")).Body!;
        Assert.False(setup["configured"]!.GetValue<bool>());
        Assert.Equal(1000, setup["largeRequest"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_session_ends_after_30_minutes_without_use_whatever_the_refreshes()
    {
        var w = new World { Now = DateTimeOffset.UtcNow };
        await w.Push("BSP", "SAHMED", false, "S0104");
        Assert.Equal(200, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Status);
        var t0 = w.Now.Value;
        // The page refreshes every 20 s with nobody using it: each says how long since the last click, and none extends the session.
        for (var s = 20; s < 30 * 60; s += 20)
        {
            w.Now = t0.AddSeconds(s); w.Idle = s.ToString();
            Assert.Equal(200, (await w.Call("GET", "me")).Status);
        }
        w.Now = t0.AddMinutes(30); w.Idle = (30 * 60).ToString();
        // The session itself ended 30 minutes after the last use (the browser drops the cookie then too).
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
        // Even a page that claims it was just used cannot bring an ended session back.
        w.Idle = "0";
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
    }

    [Fact]
    public async Task A_page_idle_for_30_minutes_is_signed_out_even_with_a_newer_cookie()
    {
        // Two tabs: one was used a minute ago and renewed the cookie; the idle one still says how long since the last use in
        // any tab, so only a real 30 minutes signs out.
        var w = new World { Now = DateTimeOffset.UtcNow };
        await w.Push("BSP", "SAHMED", false, "S0104");
        Assert.Equal(200, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Status);
        w.Now = w.Now.Value.AddMinutes(10); w.Idle = "0";
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
        w.Idle = (31 * 60).ToString();
        var (status, body) = await w.Call("GET", "me");
        Assert.Equal(401, status);
        Assert.Equal("SIGNED_OUT_IDLE", body!["errorCode"]!.GetValue<string>());
        Assert.Null(w.Cookie);
    }

    [Fact]
    public async Task Use_keeps_a_session_open_for_at_most_12_hours()
    {
        var w = new World { Now = DateTimeOffset.UtcNow };
        await w.Push("BSP", "SAHMED", false, "S0104");
        Assert.Equal(200, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Status);
        var t0 = w.Now.Value;
        w.Idle = "0";
        for (var m = 20; m < 12 * 60; m += 20)
        {
            w.Now = t0.AddMinutes(m);
            Assert.Equal(200, (await w.Call("GET", "me")).Status);
        }
        // The token itself carries the end: a cookie kept past it does not work either.
        var kept = w.Cookie;
        w.Now = t0.AddHours(12);
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
        w.Cookie = kept;
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
        // Without the browser's idle header (a page from before this change), every call is use, up to 12 hours.
        Assert.Equal(200, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Status);
        w.Idle = null; w.Now = w.Now.Value.AddMinutes(29);
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
        w.Now = w.Now.Value.AddMinutes(29);
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
    }

    [Fact]
    public async Task With_MFA_the_password_opens_the_authenticator_step_and_only_a_right_code_signs_in()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");

        // First sign-in: set-up. No session until a code from the new key is entered.
        var (status, body) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal((200, "setup"), (status, body!["mfa"]!.ToString()));
        Assert.Null(w.Cookie);
        Assert.StartsWith("otpauth://totp/Inventory%20hub:SAHMED?secret=", body["uri"]!.ToString());
        var secret = Base32Decode(body["key"]!.ToString());
        var token = body["mfaToken"]!.ToString();
        Assert.Equal(401, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = "000000" == Totp.Code(secret, Totp.Step(w.Now.Value)) ? "111111" : "000000" })).Status);
        Assert.Equal(401, (await w.Call("POST", "signin/mfa", new { mfaToken = "forged", code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Status);
        var done = await w.Call("POST", "signin/mfa", new { mfaToken = token, code = Totp.Code(secret, Totp.Step(w.Now.Value)) });
        Assert.Equal(200, done.Status);
        Assert.Equal("BSP", done.Body!["user"]!["defaultCompany"]!.ToString());
        Assert.NotNull(w.Cookie);
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
        await w.Call("POST", "signout");

        // Next sign-in: just the code. The same code is not taken twice.
        w.Now = w.Now.Value.AddSeconds(5);
        (status, body) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal("code", body!["mfa"]!.ToString());
        token = body["mfaToken"]!.ToString();
        Assert.Equal(401, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Status);
        w.Now = w.Now.Value.AddSeconds(30);
        Assert.Equal(200, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Status);

        // The step expires after 5 minutes; 5 wrong codes lock the user out.
        await w.Call("POST", "signout");
        (_, body) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        token = body!["mfaToken"]!.ToString();
        w.Now = w.Now.Value.AddMinutes(6);
        Assert.Equal("MFA_EXPIRED", (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Body!["errorCode"]!.ToString());
        (_, body) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        token = body!["mfaToken"]!.ToString();
        var wrong = Totp.Code(secret, Totp.Step(w.Now.Value) + 5);
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = wrong })).Status);
        Assert.Equal(403, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = wrong })).Status);
        Assert.Equal(403, (await w.Call("POST", "signin/mfa", new { mfaToken = token, code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Status);

        // A lost phone: an admin's reset means set-up again.
        await w.Users.UnlockAsync("SAHMED", default);
        await w.Users.ResetMfaAsync("SAHMED", default);
        Assert.Equal("setup", (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Body!["mfa"]!.ToString());
    }

    /// <summary>A user with MFA set up through the portal's own steps: the key, and the recovery codes shown at set-up.</summary>
    private static async Task<(byte[] Secret, List<string> Codes)> SetUpMfa(World w, string id)
    {
        var (_, body) = await w.Call("POST", "signin", new { userId = id, pin = "pass1234" });
        var secret = Base32Decode(body!["key"]!.ToString());
        var done = await w.Call("POST", "signin/mfa", new { mfaToken = body["mfaToken"]!.ToString(), code = Totp.Code(secret, Totp.Step(w.Now!.Value)) });
        Assert.Equal(200, done.Status);
        await w.Call("POST", "signout");
        return (secret, done.Body!["recoveryCodes"]!.AsArray().Select(x => x!.ToString()).ToList());
    }

    private static async Task<(int Status, JsonNode? Body)> SignInWith(World w, string id, string code)
    {
        var (_, body) = await w.Call("POST", "signin", new { userId = id, pin = "pass1234" });
        return await w.Call("POST", "signin/mfa", new { mfaToken = body!["mfaToken"]!.ToString(), code });
    }

    [Fact]
    public async Task Set_up_ends_with_ten_recovery_codes_and_only_their_keyed_hashes_are_kept()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (_, codes) = await SetUpMfa(w, "SAHMED");
        Assert.Equal(UserDirectory.RecoveryCodeCount, codes.Count);
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{5}-[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{5}$", c));
        var state = await w.Users.StateAsync("SAHMED", default);
        Assert.Equal(10, state.RecoveryCodes.Count);
        var kept = System.Text.Json.JsonSerializer.Serialize(state);
        Assert.All(codes, c => { Assert.DoesNotContain(c, kept); Assert.DoesNotContain(c.Replace("-", ""), kept); });
    }

    [Fact]
    public async Task A_recovery_code_signs_in_once_typed_any_way_and_wrong_ones_count_towards_the_lock_out()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (_, codes) = await SetUpMfa(w, "SAHMED");

        // Lower case, no dash, spaces: all the same code.
        var (status, body) = await SignInWith(w, "SAHMED", " " + codes[0].Replace("-", "").ToLowerInvariant() + " ");
        Assert.Equal(200, status);
        Assert.True(body!["recoveryUsed"]!.GetValue<bool>());
        Assert.Equal(9, body["recoveryCodesLeft"]!.GetValue<int>());
        Assert.NotNull(w.Cookie);
        await w.Call("POST", "signout");
        // Used up.
        Assert.Equal(401, (await SignInWith(w, "SAHMED", codes[0])).Status);
        Assert.Equal(200, (await SignInWith(w, "SAHMED", codes[1].ToLowerInvariant())).Status);
        await w.Call("POST", "signout");

        // Wrong recovery codes lock the user out as wrong 6-digit codes do: the fifth in a row, each after a new
        // (right) password - a right password does not start the count of wrong codes again.
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await SignInWith(w, "SAHMED", "ABCDE-FGHJK")).Status);
        Assert.Equal(403, (await SignInWith(w, "SAHMED", "ABCDE-FGHJK")).Status);
        // Locked: even a right code waits.
        var (_, again) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal("LOCKED_OUT", again!["errorCode"]!.ToString());
    }

    [Fact]
    public async Task New_codes_need_a_code_or_the_fresh_token_and_replace_the_old_ones_and_a_reset_clears_them()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (secret, codes) = await SetUpMfa(w, "SAHMED");
        w.Now = w.Now!.Value.AddSeconds(30);
        var (_, signedIn) = await SignInWith(w, "SAHMED", Totp.Code(secret, Totp.Step(w.Now.Value)));
        var fresh = signedIn!["freshToken"]!.ToString();

        // No code: asked for one (400, not 401 - the page must not sign out). A wrong code: 400.
        Assert.Equal("MFA_CODE_NEEDED", (await w.Call("POST", "me/recovery-codes", new { })).Body!["errorCode"]!.ToString());
        Assert.Equal((400, "MFA_WRONG"), await Code(w.Call("POST", "me/recovery-codes", new { code = "123456" == Totp.Code(secret, Totp.Step(w.Now.Value)) ? "654321" : "123456" })));
        // A recovery code is not a way to make new recovery codes.
        Assert.Equal(400, (await w.Call("POST", "me/recovery-codes", new { code = codes[2] })).Status);
        // The fresh token from the sign-in works; a forged one doesn't.
        Assert.Equal(400, (await w.Call("POST", "me/recovery-codes", new { freshToken = "forged" })).Status);
        var made = await w.Call("POST", "me/recovery-codes", new { freshToken = fresh });
        Assert.Equal(200, made.Status);
        var newCodes = made.Body!["recoveryCodes"]!.AsArray().Select(x => x!.ToString()).ToList();
        Assert.Equal(10, newCodes.Count);
        Assert.Equal(10, (await w.Call("GET", "me/mfa")).Body!["recoveryCodesLeft"]!.GetValue<int>());
        // With the next 6-digit code instead of the token.
        w.Now = w.Now.Value.AddSeconds(30);
        Assert.Equal(200, (await w.Call("POST", "me/recovery-codes", new { code = Totp.Code(secret, Totp.Step(w.Now.Value)) })).Status);
        await w.Call("POST", "signout");
        await w.Users.UnlockAsync("SAHMED", default);
        // The first set's codes stopped working when new ones were made.
        Assert.Equal(401, (await SignInWith(w, "SAHMED", codes[3])).Status);

        // An admin's reset clears them: set-up again, and no recovery code signs in.
        await w.Users.ResetMfaAsync("SAHMED", default);
        Assert.Empty((await w.Users.StateAsync("SAHMED", default)).RecoveryCodes);
        var (_, body) = await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal("setup", body!["mfa"]!.ToString());
        Assert.Equal(401, (await w.Call("POST", "signin/mfa", new { mfaToken = body["mfaToken"]!.ToString(), code = newCodes[0] })).Status);
    }

    private static async Task<(int, string)> Code(Task<(int Status, JsonNode? Body)> call) { var (s, b) = await call; return (s, b!["errorCode"]!.ToString()); }

    [Fact]
    public async Task After_a_recovery_code_the_user_moves_to_a_new_phone_and_the_old_key_works_until_confirmed()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (oldSecret, codes) = await SetUpMfa(w, "SAHMED");
        var (_, signedIn) = await SignInWith(w, "SAHMED", codes[0]);
        var started = await w.Call("POST", "me/authenticator", new { freshToken = signedIn!["freshToken"]!.ToString() });
        Assert.Equal(200, started.Status);
        var newSecret = Base32Decode(started.Body!["key"]!.ToString());
        Assert.Equal(400, (await w.Call("POST", "me/authenticator/confirm", new { code = Totp.Code(oldSecret, Totp.Step(w.Now!.Value)) })).Status);
        Assert.Equal(200, (await w.Call("POST", "me/authenticator/confirm", new { code = Totp.Code(newSecret, Totp.Step(w.Now.Value)) })).Status);
        await w.Call("POST", "signout");
        w.Now = w.Now.Value.AddSeconds(30);
        Assert.Equal(401, (await SignInWith(w, "SAHMED", Totp.Code(oldSecret, Totp.Step(w.Now.Value)))).Status);
        Assert.Equal(200, (await SignInWith(w, "SAHMED", Totp.Code(newSecret, Totp.Step(w.Now.Value)))).Status);
    }

    [Fact]
    public async Task Users_without_recovery_codes_are_offered_them_at_every_sign_in_until_they_have_some()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (secret, _) = await SetUpMfa(w, "SAHMED");
        // As a user set up before 13 Dec 2026: no codes.
        var s = await w.Users.StateAsync("SAHMED", default);
        s.RecoveryCodes = []; s.RecoveryOffered = false;
        await w.Users.SaveStateAsync("SAHMED", s, default);
        for (var i = 0; i < 2; i++)
        {
            w.Now = w.Now!.Value.AddSeconds(30);
            Assert.True((await SignInWith(w, "SAHMED", Totp.Code(secret, Totp.Step(w.Now.Value)))).Body!["offerRecoveryCodes"]!.GetValue<bool>());
            await w.Call("POST", "signout");
        }
        await w.Users.NewRecoveryCodesAsync("SAHMED", default);
        w.Now = w.Now!.Value.AddSeconds(30);
        Assert.False((await SignInWith(w, "SAHMED", Totp.Code(secret, Totp.Step(w.Now.Value)))).Body!["offerRecoveryCodes"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Wrong_codes_across_sign_ins_with_the_right_password_lock_and_only_a_right_code_or_unlock_starts_again()
    {
        var w = new World(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) { Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        await w.Push("BSP", "SAHMED", true, "S0104");
        var (secret, _) = await SetUpMfa(w, "SAHMED");
        string Wrong() => Totp.Code(secret, Totp.Step(w.Now!.Value) + 5);
        string Right() => Totp.Code(secret, Totp.Step(w.Now!.Value));

        // 3 wrong codes, each after a right password; then a right code: the count starts again.
        for (var i = 0; i < 3; i++) Assert.Equal(401, (await SignInWith(w, "SAHMED", Wrong())).Status);
        w.Now = w.Now!.Value.AddSeconds(30);
        Assert.Equal(200, (await SignInWith(w, "SAHMED", Right())).Status);
        await w.Call("POST", "signout");
        Assert.Equal(0, (await w.Users.StateAsync("SAHMED", default)).MfaFailedAttempts);

        // 5 wrong codes over 5 sign-ins lock the user ID: the password step then says so too.
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await SignInWith(w, "SAHMED", Wrong())).Status);
        Assert.Equal(403, (await SignInWith(w, "SAHMED", Wrong())).Status);
        Assert.Equal("LOCKED_OUT", (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" })).Body!["errorCode"]!.ToString());

        // An admin's Unlock clears both counts: 4 more wrong codes do not lock.
        var s = await w.Users.StateAsync("SAHMED", default);
        s.MfaFailedAttempts = 3;
        await w.Users.SaveStateAsync("SAHMED", s, default);
        await w.Users.UnlockAsync("SAHMED", default);
        Assert.Equal(0, (await w.Users.StateAsync("SAHMED", default)).MfaFailedAttempts);
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await SignInWith(w, "SAHMED", Wrong())).Status);
        // Reset authenticator clears it as well.
        await w.Users.ResetMfaAsync("SAHMED", default);
        Assert.Equal(0, (await w.Users.StateAsync("SAHMED", default)).MfaFailedAttempts);
    }

    [Fact]
    public void Recovery_codes_are_read_with_or_without_the_dash_and_in_any_case()
    {
        Assert.Equal("ABCDEFGHJK", UserDirectory.NormalizeRecoveryCode("abcde-fghjk"));
        Assert.Equal("ABCDEFGHJK", UserDirectory.NormalizeRecoveryCode(" ABCDE FGHJK "));
        Assert.Null(UserDirectory.NormalizeRecoveryCode("123456"));
        Assert.Null(UserDirectory.NormalizeRecoveryCode("ABCDE-FGHJ0")); // 0 is not in the alphabet
        Assert.Null(UserDirectory.NormalizeRecoveryCode(null));
    }

    private static byte[] Base32Decode(string s)
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            buffer = (buffer << 5) | chars.IndexOf(c); bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return [.. bytes];
    }

    [Fact]
    public async Task Totp_matches_the_RFC_6238_test_vector()
    {
        // RFC 6238 appendix B, SHA-1, T = 59 s: 94287082 (8 digits) -> 287082 for 6.
        Assert.Equal("287082", Totp.Code("12345678901234567890"u8.ToArray(), 59 / 30));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Sign_in_sets_a_cookie_and_every_call_needs_it()
    {
        var w = new World();
        await w.Push("BSP", "SAHMED", false, "S0104");
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
        Assert.Equal(401, (await w.Call("POST", "signin", new { userId = "SAHMED", pin = "0000" })).Status);
        var (status, body) = await w.Call("POST", "signin", new { userId = "sahmed", pin = "pass1234" });
        Assert.Equal(200, status);
        Assert.Equal(["S0104"], body!["user"]!["companies"]!["BSP"]!["stores"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.NotNull(w.Cookie);
        Assert.Equal(200, (await w.Call("GET", "me")).Status);
        await w.Call("POST", "signout");
        Assert.Null(w.Cookie);
        Assert.Equal(401, (await w.Call("GET", "me")).Status);
    }

    [Fact]
    public async Task The_count_logs_come_a_page_at_a_time_newest_first()
    {
        // Performance test 6 Dec 2026: the company log and a big count's log were read whole for every page.
        var w = new World();
        await w.Push("BSP", "SAHMED", true, "*");
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        await w.Counts.CreateAsync("r", "BSP", "S0104", CountTypes.Hazard, "", "", null, [new BinInput("F01")], true, new Actor("HO", "Portal"), default);
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        for (var i = 0; i < 120; i++)
            await w.Store.AddLogAsync("BSP", "S0104-C-0001", new LogEntry { At = t0.AddSeconds(i), Who = "W", Where = "Portal", What = $"line {i:000}" + (i % 10 == 0 ? " bin F01" : "") }, default);
        var seen = new List<string>();
        var after = "";
        for (var guard = 0; guard < 10; guard++)
        {
            var page = (await w.Call("GET", "log", query: new() { ["size"] = "50", ["after"] = after })).Body!;
            seen.AddRange(page["rows"]!.AsArray().Select(r => r!["what"]!.GetValue<string>()));
            after = page["next"]!.GetValue<string>();
            if (after.Length == 0) break;
        }
        var ours = seen.Where(x => x.StartsWith("line ")).ToList();
        Assert.Equal(120, ours.Count);
        Assert.Equal(ours.OrderByDescending(x => x, StringComparer.Ordinal), ours);
        Assert.Equal(12, (await w.Call("GET", "log", query: new() { ["q"] = "bin F01" })).Body!["rows"]!.AsArray().Count);
        // One count's log: a page with the total; ?bin keeps the lines naming the bin.
        var one = (await w.Call("GET", "counts/S0104-C-0001/log", query: new() { ["page"] = "2", ["size"] = "50" })).Body!;
        Assert.Equal(2, one["page"]!.GetValue<int>());
        Assert.Equal(50, one["rows"]!.AsArray().Count);
        Assert.True(one["total"]!.GetValue<int>() >= 120);
        Assert.Equal(12, (await w.Call("GET", "counts/S0104-C-0001/log", query: new() { ["page"] = "1", ["bin"] = "F01" })).Body!["total"]!.GetValue<int>());
        Assert.IsType<JsonArray>((await w.Call("GET", "counts/S0104-C-0001/log")).Body);
    }

    [Fact]
    public async Task A_big_counts_rows_are_stored_and_a_first_open_reads_them()
    {
        // User, 6 Dec 2026: "add the stored copy for first open of big counts".
        PortalApi.StoreRowsFrom = 1;
        var w = new World();
        await w.Push("BSP", "SAHMED", true, "*");
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        var id = (await w.Call("POST", "counts", new { store = "S0199", type = "Hazard", bins = new[] { new { binId = "F01" } }, release = true })).Body!["countId"]!.GetValue<string>();
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s1", false, [new CountLine { ItemId = "40115", Quantity = 7 }], "d1", new Actor("W", "Handheld d1"), default);
        await w.Call("POST", $"counts/{id}/accept-all");
        decimal Counted(JsonNode? b) => b!["rows"]!.AsArray().Single()!["counted"]!.GetValue<decimal>();
        Assert.Equal(7m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: new() { ["page"] = "1" })).Body));
        var path = PortalApi.RowsPath(PortalApi.JournalFile, "BSP", id);
        for (var i = 0; i < 100 && !w.Blobs.Paths.Contains(path); i++) await Task.Delay(20);
        Assert.Contains(path, w.Blobs.Paths);

        // A first open somewhere else (no copy in memory): the file answers - changed here so the test can tell.
        var file = (await w.Blobs.GetAsync(path, default))!.Value;
        string json;
        using (var unzip = new System.IO.Compression.GZipStream(new MemoryStream(file.Data), System.IO.Compression.CompressionMode.Decompress))
        using (var r = new StreamReader(unzip)) json = await r.ReadToEndAsync();
        Assert.Contains("\"Counted\":7", json);
        using (var buffer = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(Encoding.UTF8.GetBytes(json.Replace("\"Counted\":7", "\"Counted\":99")));
            await w.Blobs.PutAsync(path, buffer.ToArray(), "application/gzip", default);
        }
        ForgetRows();
        // Not the opening page (that one has its own small file): the rows, from the stored copy.
        Assert.Equal(99m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: new() { ["page"] = "1", ["q"] = "40115" })).Body));

        // A bin changed since: the file's signature no longer matches, so the rows are built from the lines again.
        await w.Call("POST", $"counts/{id}/recount", new { bins = new[] { "F01" } });
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s2", false, [new CountLine { ItemId = "40115", Quantity = 5 }], "d1", new Actor("W", "Handheld d1"), default);
        await w.Call("POST", $"counts/{id}/accept-all");
        ForgetRows();
        Assert.Equal(5m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: new() { ["page"] = "1" })).Body));
    }

    [Fact]
    public async Task A_first_open_answers_the_opening_page_from_its_small_file()
    {
        // User, 6 Dec 2026: "make the first open faster with the summary page".
        PortalApi.StoreRowsFrom = 1;
        var w = new World();
        await w.Push("BSP", "SAHMED", true, "*");
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        var id = (await w.Call("POST", "counts", new { store = "S0198", type = "Hazard", bins = new[] { new { binId = "F01" } }, release = true })).Body!["countId"]!.GetValue<string>();
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s1", false, [new CountLine { ItemId = "40115", Quantity = 7 }], "d1", new Actor("W", "Handheld d1"), default);
        await w.Call("POST", $"counts/{id}/accept-all");
        var opening = new Dictionary<string, string> { ["page"] = "1" };
        await w.Call("GET", $"counts/{id}/journal-lines", query: opening);
        var path = PortalApi.RowsPath(PortalApi.JournalFirstFile, "BSP", id);
        for (var i = 0; i < 100 && !w.Blobs.Paths.Contains(path); i++) await Task.Delay(20);
        Assert.Contains(path, w.Blobs.Paths);

        // Changed here so the test can tell where the answer came from.
        var file = (await w.Blobs.GetAsync(path, default))!.Value;
        string json;
        using (var unzip = new System.IO.Compression.GZipStream(new MemoryStream(file.Data), System.IO.Compression.CompressionMode.Decompress))
        using (var r = new StreamReader(unzip)) json = await r.ReadToEndAsync();
        var esc = ((char)92) + "u0022"; var seven = esc + "counted" + esc + ":7";
        Assert.True(json.Contains(seven), json);
        using (var buffer = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(Encoding.UTF8.GetBytes(json.Replace(seven, seven + "7")));
            await w.Blobs.PutAsync(path, buffer.ToArray(), "application/gzip", default);
        }
        decimal Counted(JsonNode? b) => b!["rows"]!.AsArray().Single()!["counted"]!.GetValue<decimal>();
        ForgetRows();
        Assert.Equal(77m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: opening)).Body));      // the small file
        Assert.Equal(7m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: new() { ["page"] = "1", ["variance"] = "" , ["q"] = "40115" })).Body)); // other pages: the rows

        // A bin changed since: the small file is not used.
        await w.Call("POST", $"counts/{id}/recount", new { bins = new[] { "F01" } });
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s2", false, [new CountLine { ItemId = "40115", Quantity = 5 }], "d1", new Actor("W", "Handheld d1"), default);
        await w.Call("POST", $"counts/{id}/accept-all");
        ForgetRows();
        Assert.Equal(5m, Counted((await w.Call("GET", $"counts/{id}/journal-lines", query: opening)).Body));
    }

    /// <summary>Empties the portal's in-memory row copies, as on a new instance.</summary>
    private static void ForgetRows()
    {
        foreach (var name in new[] { "RowCache", "LocCache" })
            ((System.Collections.IDictionary)typeof(PortalApi).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!).Clear();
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
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal(403, (await w.Call("GET", "counts", company: "BSR")).Status);
        Assert.Equal(403, (await w.Call("POST", "counts", new { store = "S0117", type = "Hazard", bins = new[] { new { binId = "F01" } }, release = true })).Status);
        Assert.Equal(403, (await w.Call("GET", "admin/users")).Status);
        var created = await w.Call("POST", "counts", new { store = "S0104", type = "Hazard", description = "x", bins = new[] { new { binId = "F01" } }, release = true });
        Assert.Equal(200, created.Status);
        // Someone else's store: invisible, as if it didn't exist.
        await w.Counts.CreateAsync("r", "BSP", "S0117", CountTypes.Hazard, "", "", null, [new BinInput("X1")], true, new Actor("HO", "Portal"), default);
        Assert.Single((await w.Call("GET", "counts")).Body!.AsArray());
        Assert.Equal(404, (await w.Call("GET", "counts/S0117-C-0001")).Status);
        // Not an admin (user, 1 Dec 2026): only their own store anywhere - the store list and the count log too.
        Assert.Equal(["S0104"], (await w.Call("GET", "stores")).Body!.AsArray().Select(x => x!["id"]!.GetValue<string>()));
        Assert.All((await w.Call("GET", "log")).Body!["rows"]!.AsArray(), e => Assert.StartsWith("S0104-", e!["countId"]!.GetValue<string>()));
        // Portal access taken away: the next call is refused.
        var u = (await w.Users.GetAsync("BSP", "SAHMED", default))!;
        u.CountSupervisor = false;
        await w.Users.SaveAsync(u, default);
        Assert.Equal(401, (await w.Call("GET", "counts")).Status);
    }

    [Fact]
    public async Task The_reviews_items_are_the_accepted_rounds_as_in_the_journal()
    {
        var w = new World();
        await w.Push("BSP", "HOADMIN", true);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "pass1234" });
        var id = (await w.Call("POST", "counts", new { store = "S0104", type = "Hazard", bins = new[] { new { binId = "F01" }, new { binId = "F02" } }, release = true })).Body!["countId"]!.GetValue<string>();
        var who = new Actor("W", "Handheld d1");
        await w.Counts.SubmitBinAsync("BSP", id, "F01", "s1", false, [new CountLine { ItemId = "40115", Quantity = 7, WMSLocationId = "A-01" }], "d1", who, default);
        await w.Counts.SubmitBinAsync("BSP", id, "F02", "s2", true, [], "d1", who, default);
        async Task<decimal> Qty() => (await w.Call("GET", $"counts/{id}/review-items")).Body!["rows"]!.AsArray().Sum(r => r!["qty"]!.GetValue<decimal>());
        Assert.Equal(7, await Qty());
        // Sent back and marked empty: the latest round, nothing.
        await w.Call("POST", $"counts/{id}/recount", new { bins = new[] { "F01" } });
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/bins/F01/empty")).Status);
        Assert.Equal(0, await Qty());
        // The supervisor accepts the first round after all: its items again, as the journal will hold them.
        await w.Call("POST", $"counts/{id}/bins/F01/accept", new { version = 1 });
        await w.Call("POST", $"counts/{id}/accept-all");
        Assert.Equal(7, await Qty());
        Assert.Equal(7, (await w.Call("GET", $"counts/{id}/journal-lines")).Body!.AsArray().Single()!["counted"]!.GetValue<decimal>());
        // Accepted as empty, then items arrive from an offline handheld: the accepted round stands in both.
        await w.Counts.SubmitBinAsync("BSP", id, "F02", "late", false, [new CountLine { ItemId = "40116", Quantity = 3, WMSLocationId = "A-01" }], "d2", who, default);
        Assert.Equal(7, await Qty());
    }

    [Fact]
    public async Task A_count_through_the_API_from_bins_to_the_journal()
    {
        var w = new World();
        await w.Push("BSP", "HOADMIN", true);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "pass1234" });
        var id = (await w.Call("POST", "counts", new { store = "S0104", type = "Hazard", description = "front", bins = Array.Empty<object>(), release = false })).Body!["countId"]!.GetValue<string>();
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

        // Another open count in the store counted the same item: this count's journal doesn't look at it (3 Dec 2026).
        var other = (await w.Call("POST", "counts", new { store = "S0104", type = "Hazard", bins = new[] { new { binId = "B01" } }, release = true })).Body!["countId"]!.GetValue<string>();
        await w.Counts.SubmitBinAsync("BSP", other, "B01", "o1", false, [new CountLine { ItemId = "40115", Quantity = 2, WMSLocationId = "A-01" }], "d2", new Actor("V", "Handheld d2"), default);
        Assert.Equal(10m, (await w.Call("GET", $"counts/{id}/journal-lines")).Body!.AsArray().Single()!["counted"]!.GetValue<decimal>());
        var j = await w.Call("POST", $"counts/{id}/journal");
        Assert.Equal(200, j.Status);
        Assert.Equal(10m, w.D365.Written.Single().Lines.Single().Counted);
        // Posting (2 Dec 2026): only a user with "Can post journals", and only when D365FO allows the count type.
        var view = (await w.Call("GET", $"counts/{id}")).Body!["posting"]!;
        Assert.Equal((false, true, "CNT-HAZ"), (view["canPost"]!.GetValue<bool>(), view["allowed"]!.GetValue<bool>(), view["journalNameId"]!.GetValue<string>()));
        var noRight = await w.Call("POST", $"counts/{id}/post");
        Assert.Equal((403, "NO_POST_RIGHT"), (noRight.Status, noRight.Body!["errorCode"]!.GetValue<string>()));
        var admin = (await w.Users.GetAsync("BSP", "HOADMIN", default))!;
        admin.CanPostJournals = true;   // the Users page's "Can post journals"
        await w.Users.SaveAsync(admin, default);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "pass1234" });
        Assert.True((await w.Call("GET", "me")).Body!["user"]!["companies"]!["BSP"]!["canPost"]!.GetValue<bool>());
        Assert.Equal(200, (await w.Call("POST", $"counts/{id}/post")).Status);
        // Posted in the background (9 Dec 2026): the answer comes at once, the log shows it shortly after.
        bool Posted(JsonNode? log) => log!["rows"]!.AsArray().Any(r => r!["what"]!.GetValue<string>().Contains("posted"));
        for (var i = 0; i < 100 && !Posted((await w.Call("GET", "log")).Body); i++) await Task.Delay(20);
        Assert.True(Posted((await w.Call("GET", "log")).Body));
        Assert.Contains("Bin,Location", (await w.Call("GET", "bins-template")).Body!.GetValue<string>());
    }

    [Fact]
    public async Task Admins_see_users_unlock_them_and_keep_the_setup()
    {
        var w = new World();
        await w.Push("BSP", "HOADMIN", true);
        await w.Push("BSR", "RMOHAN", false, "R0201");
        for (var i = 0; i < 5; i++) await w.Users.SignInAsync("RMOHAN", "0000", default);
        await w.Call("POST", "signin", new { userId = "HOADMIN", pin = "pass1234" });
        Assert.Equal(403, (await w.Call("GET", "admin/users", company: "BSR")).Status);     // not HOADMIN's company
        await w.Push("BSR", "HOADMIN", true);
        var list = (await w.Call("GET", "admin/users", company: "BSR")).Body!.AsArray();
        Assert.NotNull(list.Single(u => u!["userId"]!.GetValue<string>() == "RMOHAN")!["lockedUntil"]);
        await w.Call("POST", "admin/users/RMOHAN/unlock", company: "BSR");
        Assert.Equal("", (await w.Users.SignInAsync("RMOHAN", "pass1234", default)).ErrorCode);
        // Count setup shows D365FO's Inventory hub parameters, read-only (2 Dec 2026).
        var setup = (await w.Call("GET", "admin/setup", company: "BSR")).Body!;
        Assert.Equal(["Hazard", "WallToWall", "Cycle"], setup["countJournals"]!.AsArray().Select(r => r!["countType"]!.GetValue<string>()));
        Assert.Equal("CYC", setup["countJournals"]![2]!["journalNameId"]!.GetValue<string>());
        Assert.Equal(404, (await w.Call("POST", "admin/setup", new { }, company: "BSR")).Status);
    }

    [Fact]
    public async Task Counting_pages_need_count_supervisor_or_portal_admin_in_that_company()
    {
        var w = new World();
        await w.Push("BSP", "SAHMED", false, "S0104");
        await w.Push("BSR", "SAHMED", false, "S0104");
        var u = (await w.Users.GetAsync("BSR", "SAHMED", default))!;
        u.CountSupervisor = false;
        await w.Users.SaveAsync(u, default);
        await w.Call("POST", "signin", new { userId = "SAHMED", pin = "pass1234" });
        Assert.Equal(200, (await w.Call("GET", "counts")).Status);
        Assert.False((await w.Call("GET", "me")).Body!["user"]!["companies"]!.AsObject().ContainsKey("BSR"));
    }
}
