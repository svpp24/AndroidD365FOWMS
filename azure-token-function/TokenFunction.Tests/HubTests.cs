// The hub (docs/middleware-v2.md): the device registry, the app's services answered by the
// middleware through the gateway, and the portal's hub pages. D365FO and Entra ID are fakes.
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class HubTests
{
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw==";
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 5)).ToArray());

    /// <summary>A middleware with one registered device (dev-1), its gateway session, and users.</summary>
    private sealed class World
    {
        public FakeCloud Cloud { get; } = new();
        public HubWorld Hub => Cloud.Hub;
        public UserDirectory Users { get; }
        public TokenService Tokens { get; }
        public SessionTokens Sessions { get; } = new(Key);
        public Gateway Gateway { get; }
        public PortalApi Portal { get; }
        public string? Cookie;

        public World()
        {
            Users = new UserDirectory(new MemoryUserStore(), () => Hub.Now);
            Tokens = Fixture.Service(Cloud, clock: () => Hub.Now);
            var app = new AppApi(new AppUserServices(Users, Hub.Registry, Hub.D365, Hub.Stores, () => Hub.Now),
                new AppDeviceServices(Hub.Stores, Hub.Registry, Hub.D365, Hub.Work, () => Hub.Now, users: Users));
            Gateway = new Gateway(Tokens, Sessions, new HttpClient(Cloud), NullLogger.Instance, () => Hub.Now, app: app);
            var admin = new HubAdmin(Hub.Stores, Users, Hub.Registry, Hub.D365, () => Fixture.D365, () => null, () => Hub.Now);
            Portal = new PortalApi(Users, new Counting.CountService(new Counting.MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance),
                new Counting.MemoryCountStore(), new SessionTokens(Key), () => Fixture.D365, () => Hub.Now, admin);
        }

        public async Task<string> Device(string id, string code = "GOODCODE")
        {
            var d = new Device(id);
            var r = await Tokens.RegisterAsync(d.RegisterBody(code));
            Assert.True(r.Body["success"]!.GetValue<bool>(), r.Body.ToJsonString());
            var s = await Tokens.SessionAsync(d.SessionBody("s-" + Guid.NewGuid().ToString("N")[..8], Hub.Now.ToUnixTimeSeconds()), Sessions);
            return s.Body["session"]!.GetValue<string>();
        }

        public async Task User(string id, string pin = "pass1234", bool active = true, bool supervisor = false, string[]? wh = null, string company = "BSP",
            bool admin = false, string menu = "")
        {
            var u = new HubUser
            {
                Company = company, UserId = id, Name = id + " name", Active = active, IsSupervisor = supervisor, CountSupervisor = admin, PortalAdmin = admin, AllowDeviceLogin = true,
                Warehouses = (wh ?? ["S0104", "S0117"]).ToList(), DefaultWarehouse = "S0117", MenuId = menu,
                Modules = [new ModuleRight { Module = "PO_CREATE", Allowed = false }],
            };
            u.PasswordSalt = Salt;
            u.HashIterations = 1000;
            u.PasswordHash = UserDirectory.Hash(pin, Salt, 1000, sha256: false);
            await Users.SaveAsync(u, default);
        }

        public async Task<(int Status, JsonObject Body)> Call(string session, string path, object request)
        {
            var body = new JsonObject { ["_request"] = System.Text.Json.JsonSerializer.SerializeToNode(request) }.ToJsonString();
            var a = await Gateway.ForwardAsync(new GatewayRequest("POST", "services", "HSMobileOpsServiceGroup/" + path, "", "Bearer " + session,
                new Dictionary<string, string>(), new MemoryStream(Encoding.UTF8.GetBytes(body)), "https://hsmo.azurewebsites.net"), default);
            return (a.Status, JsonNode.Parse(a.Body)!.AsObject());
        }

        public async Task<(int Status, JsonNode? Body, PortalAnswer Raw)> Portal_(string method, string path, object? body = null, string company = "BSP",
            Dictionary<string, string>? query = null)
        {
            var q = query ?? [];
            q["company"] = company;
            var text = body is null ? "" : body as string ?? System.Text.Json.JsonSerializer.Serialize(body);
            var a = await Portal.HandleAsync(new PortalRequest(method, path, q, Cookie, text, "application/json", "https://hsmo.azurewebsites.net"), default);
            if (a.Headers.TryGetValue("Set-Cookie", out var set))
            {
                var v = set.Split(';')[0][(PortalApi.CookieName.Length + 1)..];
                Cookie = v.Length == 0 ? null : $"{PortalApi.CookieName}={v}";
            }
            var s = Encoding.UTF8.GetString(a.Body);
            return (a.Status, s.StartsWith('{') || s.StartsWith('[') ? JsonNode.Parse(s) : null, a);
        }

        public async Task SignInPortal(string id)
        {
            var r = await Portal_("POST", "signin", new { userId = id, pin = "pass1234" });
            Assert.Equal(200, r.Status);
        }
    }

    private static string Code(JsonObject o) => o["ErrorCode"]?.ToString() ?? "";

    // ---------- the device registry ----------

    [Fact]
    public async Task Heartbeat_and_sync_reports_stay_in_the_middleware_for_device_health()
    {
        var w = new World();
        var s = await w.Device("dev-hb");
        var (status, body) = await w.Call(s, "HSMobileOpsSkuPageSvc/heartbeat",
            new { DataAreaId = "bsp", DeviceId = "dev-hb", Warehouse = "aac", QueuePending = 3, QueueFailed = 1, OldestQueuedSeconds = 90, AppVersion = "1.6.2" });
        Assert.Equal(200, status);
        Assert.True(body["Success"]!.GetValue<bool>());
        await w.Call(s, "HSMobileOpsSkuPageSvc/reportSync",
            new { DataAreaId = "bsp", DeviceId = "dev-hb", Warehouse = "AAC", Scope = "AAC", Succeeded = true, Full = true, Items = 18442, Barcodes = 16461, Seconds = 28 });
        var c = (await w.Hub.Stores.CheckIns.GetAsync(HubStores.CheckInPk, "dev-hb", default))!.Value;
        Assert.Equal(("BSP", "AAC", 3, 1, "1.6.2"), (c.Company, c.Warehouse, c.QueuePending, c.QueueFailed, c.AppVersion));
        Assert.Equal((true, true, 18442L, 16461L), (c.LastSyncOk!.Value, c.LastSyncFull, c.Items, c.Barcodes));
        Assert.NotNull(c.LastSync);
        // Nothing of it went to D365FO.
        Assert.DoesNotContain(w.Cloud.GatewayCalls.Concat(w.Cloud.D365Calls), x => x.Contains("heartbeat", StringComparison.Ordinal) || x.Contains("reportSync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Setup_codes_are_checked_and_the_licence_limits_active_devices()
    {
        var w = new World();
        var a = new Device("a");
        Assert.Equal("CODE_UNKNOWN", (await w.Tokens.RegisterAsync(a.RegisterBody("NOPE"))).Body["errorCode"]!.ToString());
        w.Hub.D365.Licence = w.Hub.D365.Licence with { MaxDevices = 1 };
        w.Hub.SetCode("TWO", 2);
        Assert.True((await w.Tokens.RegisterAsync(a.RegisterBody("TWO"))).Body["success"]!.GetValue<bool>());
        var b = new Device("b");
        var r = await w.Tokens.RegisterAsync(b.RegisterBody("TWO"));
        Assert.Equal("DEVICE_LIMIT_REACHED", r.Body["errorCode"]!.ToString());
        // Deactivating frees the slot; the code still has a use.
        w.Hub.Deactivate("a");
        Assert.True((await w.Tokens.RegisterAsync(b.RegisterBody("TWO"))).Body["success"]!.GetValue<bool>());
        Assert.Equal("CODE_USED_UP", (await w.Tokens.RegisterAsync(new Device("c").RegisterBody("TWO"))).Body["errorCode"]!.ToString());
        Assert.Equal("DEVICE_LIMIT_REACHED", await w.Hub.Registry.SetActiveAsync("a", true, default)); // no slot to come back to
        // An active device registering again keeps its own slot.
        w.Hub.SetCode("THREE", 1);
        Assert.True((await w.Tokens.RegisterAsync(b.RegisterBody("THREE"))).Body["success"]!.GetValue<bool>());
        w.Hub.SetCode("OLD", 1);
        w.Hub.Now = w.Hub.Now.AddDays(8);
        Assert.Equal("CODE_EXPIRED", (await w.Tokens.RegisterAsync(new Device("d").RegisterBody("OLD"))).Body["errorCode"]!.ToString());
        w.Hub.D365.Licence = w.Hub.D365.Licence with { Valid = false, ErrorCode = "LICENSE_EXPIRED", Message = "expired" };
        w.Hub.SetCode("NEW", 1);
        Assert.Equal("LICENSE_EXPIRED", (await w.Tokens.RegisterAsync(new Device("e").RegisterBody("NEW"))).Body["errorCode"]!.ToString());
        Assert.Equal((403, "LICENSE_EXPIRED"), await w.Tokens.SessionAsync(b.SessionBody("x", w.Hub.Now.ToUnixTimeSeconds()), w.Sessions) is var t
            ? (t.HttpStatus, t.Body["errorCode"]!.ToString()) : default);
        var dev = (await w.Hub.Registry.GetAsync("b", default))!;
        Assert.Equal(("Zebra TC22", "Handhelds (BSP)", "BSP"), (dev.Name, dev.SetUpWith, dev.LastCompany));
    }

    [Fact]
    public async Task The_setup_QR_code_is_what_the_app_reads_and_only_its_hash_is_kept()
    {
        var w = new World();
        var (code, qr) = await w.Hub.Registry.CreateCodeAsync("Store 4", "bsp", 2, 7, Fixture.D365, "https://hsmo.azurewebsites.net/", "ADMIN", default);
        Assert.StartsWith("HSMODEV1:", qr);
        var b64 = qr["HSMODEV1:".Length..].Replace('-', '+').Replace('_', '/');
        var json = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='))))!;
        Assert.Equal((1, "Store 4", Fixture.D365, "BSP", "https://hsmo.azurewebsites.net"),
            (json["v"]!.GetValue<int>(), json["label"]!.ToString(), json["url"]!.ToString(), json["company"]!.ToString(), json["token"]!.ToString()));
        var plain = json["code"]!.ToString();
        Assert.Equal(32, plain.Length);
        Assert.Equal(DeviceRegistry.HashOf(plain), code.CodeHash);
        Assert.DoesNotContain(plain, HubJson.Write(code));
        Assert.True((await w.Tokens.RegisterAsync(new Device("q").RegisterBody(plain.ToLowerInvariant()))).Body["success"]!.GetValue<bool>());
        var again = await w.Hub.Registry.RegenerateAsync(code.Id, Fixture.D365, "https://hsmo.azurewebsites.net", default);
        Assert.NotNull(again);
        Assert.Equal("CODE_UNKNOWN", (await w.Tokens.RegisterAsync(new Device("r").RegisterBody(plain))).Body["errorCode"]!.ToString()); // the old QR stops working
        await w.Hub.Registry.CloseCodeAsync(code.Id, default);
        Assert.Equal("Closed", (await w.Hub.Registry.CodesAsync(default)).Single(c => c.Id == code.Id).State(w.Hub.Now));
        Assert.Null(await w.Hub.Registry.RegenerateAsync(code.Id, Fixture.D365, "https://x", default));
    }

    // ---------- sign-in and the user services ----------

    [Fact]
    public async Task Sign_in_answers_like_D365FO_did()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002");
        w.Hub.D365.Licence = w.Hub.D365.Licence with { ExpiresUtc = w.Hub.Now.AddDays(10) };
        var (status, ok) = await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002", Password = "pass1234", DeviceId = "ignored", AppVersionName = "1.6.0" });
        Assert.Equal(200, status);
        Assert.True(ok["Success"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.Equal("002 name", ok["DisplayName"]!.ToString());
        Assert.False(ok["MustChangePassword"]!.GetValue<bool>());
        Assert.Contains("10 day(s)", ok["LicenseWarning"]!.ToString());
        var whs = ok["Warehouses"]!.AsArray();
        Assert.Equal(["S0104", "S0117"], whs.Select(x => x!["WarehouseId"]!.ToString()).ToArray());
        Assert.Equal(("Mall store", "SITE2", true), (whs[1]!["WarehouseName"]!.ToString(), whs[1]!["SiteId"]!.ToString(), whs[1]!["IsDefault"]!.GetValue<bool>()));
        Assert.False(ok["ModulePermissions"]![0]!["IsAllowed"]!.GetValue<bool>());
        var dev = (await w.Hub.Registry.GetAsync("dev-1", default))!;
        Assert.Equal(("002", "S0117", "1.6.0"), (dev.LastUser, dev.LastWarehouse, dev.AppVersion)); // the session's device, not the body's
        // A PIN (6 Dec 2026: passwords replace PINs) still signs in, and the app is told to ask for a password.
        await w.User("009", pin: "1234");
        var pinUser = (await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "009", Password = "1234", DeviceId = "ignored", AppVersionName = "1.6.0" })).Body;
        Assert.True(pinUser["Success"]!.GetValue<bool>() && pinUser["MustChangePassword"]!.GetValue<bool>(), pinUser.ToJsonString());

        Assert.Equal("INVALID_REQUEST", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002" })).Body));
        Assert.Equal("INVALID_CREDENTIALS", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "nobody", Password = "1" })).Body));
        var licenceCalls = w.Hub.D365.LicenceCalls;
        for (var i = 0; i < 5; i++)
            Assert.Equal("INVALID_CREDENTIALS", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002", Password = "9" })).Body));
        Assert.Equal(licenceCalls, w.Hub.D365.LicenceCalls); // a wrong password never waits on D365FO's licence (7 Dec 2026)
        var locked = (await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002", Password = "pass1234" })).Body;
        Assert.Equal("LOCKED_OUT", Code(locked));
        w.Hub.Now = w.Hub.Now.AddMinutes(16);
        Assert.True((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002", Password = "pass1234" })).Body["Success"]!.GetValue<bool>());

        await w.User("003", active: false);
        Assert.Equal("INACTIVE", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "003", Password = "pass1234" })).Body));
        await w.User("004", wh: []);
        Assert.Equal("NO_WAREHOUSE", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "004", Password = "pass1234" })).Body));
        // Handhelds only for users given Allow device login (user, 2 Dec 2026).
        await w.User("005");
        await Tweak(w, "005", u => u.AllowDeviceLogin = false);
        Assert.Equal("NO_DEVICE_LOGIN", Code((await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "005", Password = "pass1234" })).Body));
        w.Hub.D365.Licence = w.Hub.D365.Licence with { Valid = false, ErrorCode = "NO_LICENSE", Message = "none" };
        w.Hub.Now = w.Hub.Now.AddMinutes(1); // past the gateway's 30-second device cache
        var refused = await w.Call(s, "HSMobileOpsUserSvc/signIn", new { DataAreaId = "bsp", UserName = "002", Password = "pass1234" });
        Assert.Equal((403, "NO_LICENSE"), (refused.Status, Code(refused.Body))); // the gateway stops an unlicensed device first
    }

    [Fact]
    public async Task PIN_change_directory_menus_warehouses_and_licence()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002", supervisor: true, menu: "STORE");
        await w.User("005");
        Assert.Equal("POLICY", Code((await w.Call(s, "HSMobileOpsUserSvc/changePassword", new { DataAreaId = "bsp", UserName = "002", CurrentPassword = "pass1234", NewPassword = "12a4" })).Body));
        Assert.Equal("INVALID_CREDENTIALS", Code((await w.Call(s, "HSMobileOpsUserSvc/changePassword", new { DataAreaId = "bsp", UserName = "002", CurrentPassword = "1", NewPassword = "pass5678" })).Body));
        Assert.True((await w.Call(s, "HSMobileOpsUserSvc/changePassword", new { DataAreaId = "bsp", UserName = "002", CurrentPassword = "pass1234", NewPassword = "pass5678" })).Body["Success"]!.GetValue<bool>());
        var u = (await w.Users.GetAsync("BSP", "002", default))!;
        Assert.Equal(UserDirectory.DefaultIterations, u.HashIterations);
        Assert.True(UserDirectory.Verify("pass5678", u));

        var dir = (await w.Call(s, "HSMobileOpsUserSvc/getWorkerDirectory", new { DataAreaId = "bsp", ActingUserName = "002" })).Body;
        Assert.Equal(2, dir["Workers"]!.AsArray().Count);
        Assert.Equal("NOT_SUPERVISOR", Code((await w.Call(s, "HSMobileOpsUserSvc/getWorkerDirectory", new { DataAreaId = "bsp", ActingUserName = "005" })).Body));
        Assert.Equal("MANAGED_IN_D365", Code((await w.Call(s, "HSMobileOpsUserSvc/setModulePermission", new { DataAreaId = "bsp", ActingUserName = "002" })).Body));

        await w.Hub.Stores.Menus.SaveAsync("BSP", "MAIN", new HubMenu { MenuId = "MAIN", Name = "Main", IsDefault = true, Lines = [new() { LineNum = 1, Module = "PO_RECEIVING" }] }, default);
        await w.Hub.Stores.Menus.SaveAsync("BSP", "STORE", new HubMenu
        {
            MenuId = "STORE", Name = "Store", Lines =
            [
                new() { LineNum = 2, LineType = "SubMenu", SubMenuId = "COUNT" }, new() { LineNum = 1, Module = "PRICE_CHECK" },
                new() { LineNum = 3, LineType = "SubMenu", SubMenuId = "STORE" },
            ],
        }, default);
        await w.Hub.Stores.Menus.SaveAsync("BSP", "COUNT", new HubMenu { MenuId = "COUNT", Name = "Counting", Lines = [new() { LineNum = 1, Module = "INVENTORY_COUNT", CountLocationId = "BACK" }] }, default);
        var menu = (await w.Call(s, "HSMobileOpsMenuSvc/getMenu", new { DataAreaId = "bsp", UserName = "002" })).Body;
        Assert.Equal("STORE", menu["RootMenuId"]!.ToString());
        Assert.Equal(["STORE", "COUNT"], menu["Menus"]!.AsArray().Select(m => m!["MenuId"]!.ToString()).ToArray());
        // Menus saved before ON_HAND existed keep Home's On-hand card: an ON_HAND line comes first (13 Dec 2026).
        Assert.Equal(["MODULE", "MODULE", "MENU", "MENU"], menu["Menus"]![0]!["Lines"]!.AsArray().Select(l => l!["LineType"]!.ToString()).ToArray());
        Assert.Equal(["ON_HAND", "PRICE_CHECK"], menu["Menus"]![0]!["Lines"]!.AsArray().Take(2).Select(l => l!["Module"]!.ToString()).ToArray());
        Assert.Equal("BACK", menu["Menus"]![1]!["Lines"]![1]!["CountLocationId"]!.ToString());
        Assert.Equal("MAIN", (await w.Call(s, "HSMobileOpsMenuSvc/getMenu", new { DataAreaId = "bsp", UserName = "005" })).Body["RootMenuId"]!.ToString());

        var wh = (await w.Call(s, "HSMobileOpsUserWarehouseSvc/getUserWarehouses", new { DataAreaId = "bsp", UserId = "005" })).Body;
        Assert.Equal("Main store", wh["Warehouses"]![0]!["WarehouseName"]!.ToString());
        Assert.Equal("USER_NOT_FOUND", Code((await w.Call(s, "HSMobileOpsUserWarehouseSvc/getUserWarehouses", new { DataAreaId = "bsp", UserId = "zz" })).Body));

        var lic = (await w.Call(s, "HSMobileOpsLicenseSvc/getLicense", new { DataAreaId = "bsp" })).Body;
        Assert.Equal("WMSLIC1-x", lic["LicenseKey"]!.ToString());
        Assert.True((await w.Call(s, "HSMobileOpsLicenseSvc/registerDevice", new { DataAreaId = "bsp", DeviceId = "dev-1" })).Body["Success"]!.GetValue<bool>());
        Assert.Empty(w.Cloud.GatewayCalls); // none of it went to D365FO
    }

    // ---------- sessions, device work, sign-in log, feedback ----------

    [Fact]
    public async Task One_active_device_per_worker()
    {
        var w = new World();
        w.Hub.SetCode("TWO", 2);
        var a = await w.Device("dev-a", "TWO");
        var b = await w.Device("dev-b", "TWO");
        Assert.True((await w.Call(a, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x", PendingJobs = 3 })).Body["Success"]!.GetValue<bool>());
        var peek = (await w.Call(b, "HSMobileOpsSessionSvc/peekSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" })).Body;
        Assert.Equal(3, peek["OtherDevicePendingJobs"]!.GetValue<int>());
        Assert.False((await w.Call(a, "HSMobileOpsSessionSvc/checkSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" })).Body["SignedInElsewhere"]!.GetValue<bool>());
        await w.Call(b, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" });
        var check = (await w.Call(a, "HSMobileOpsSessionSvc/checkSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" })).Body;
        Assert.True(check["SignedInElsewhere"]!.GetValue<bool>());
        // dev-a ending does nothing to dev-b's session; dev-b ending with work left keeps it, expired.
        await w.Call(a, "HSMobileOpsSessionSvc/endSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" });
        await w.Call(b, "HSMobileOpsSessionSvc/endSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x", PendingCounts = 2 });
        var left = (await w.Hub.Stores.Sessions.GetAsync("BSP", "002", default))!.Value;
        Assert.Equal(("dev-b", 2), (left.DeviceId, left.PendingCounts));
        Assert.False((await w.Call(a, "HSMobileOpsSessionSvc/checkSession", new { DataAreaId = "bsp", UserName = "002", DeviceId = "x" })).Body["SignedInElsewhere"]!.GetValue<bool>());
        Assert.Equal(1, (await w.Hub.Stores.CheckIns.ListAsync(HubStores.CheckInPk, default)).Count(c => c.Value.DeviceId == "dev-a"));
        Assert.Equal("INVALID_REQUEST", Code((await w.Call(a, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp" })).Body));
    }

    [Fact]
    public async Task Turning_off_device_login_or_deactivating_ends_the_open_session_at_its_next_check()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002");
        Assert.True((await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" })).Body["Success"]!.GetValue<bool>());
        await Tweak(w, "002", u => u.AllowDeviceLogin = false);
        var check = (await w.Call(s, "HSMobileOpsSessionSvc/checkSession", new { DataAreaId = "bsp", UserName = "002" })).Body;
        Assert.Equal((false, "NO_DEVICE_LOGIN"), (check["Success"]!.GetValue<bool>(), Code(check)));
        Assert.Null(await w.Hub.Stores.Sessions.GetAsync("BSP", "002", default));
        await Tweak(w, "002", u => { u.AllowDeviceLogin = true; u.Active = false; });
        Assert.Equal("INACTIVE", Code((await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" })).Body));
    }

    [Fact]
    public async Task Device_work_is_kept_listed_for_other_devices_and_switched_modules_reach_the_app()
    {
        var w = new World();
        w.Hub.SetCode("TWO", 2);
        var a = await w.Device("dev-a", "TWO");
        var b = await w.Device("dev-b", "TWO");
        var big = new string('x', 40_000);
        var items = new JsonArray(
            new JsonObject { ["Key"] = "k1", ["UserName"] = "002", ["Kind"] = "PO", ["Payload"] = "{}", ["CapturedMs"] = 1_800_000_000_000, ["LineCount"] = 2 },
            new JsonObject { ["Key"] = "k2", ["UserName"] = "002", ["Kind"] = "PO", ["Payload"] = big },
            new JsonObject { ["Key"] = "k3", ["UserName"] = "002", ["Kind"] = "PO", ["Archived"] = true }).ToJsonString();
        var sync = (await w.Call(a, "HSMobileOpsDeviceWorkSvc/syncWork", new { DataAreaId = "bsp", DeviceId = "dev-a", UserName = "002", ItemsJson = items, Complete = true })).Body;
        Assert.Equal((3, 2), (sync["Stored"]!.GetValue<int>(), sync["Held"]!.GetValue<int>()));
        Assert.Single(((MemoryBlobs)w.Hub.Stores.Blobs).Paths);
        Assert.Equal(2, (await w.Hub.Registry.GetAsync("dev-a", default))!.WaitingWork);
        var list = (await w.Call(b, "HSMobileOpsDeviceWorkSvc/listWork", new { DataAreaId = "bsp", DeviceId = "dev-b", UserName = "002" })).Body["Items"]!.AsArray();
        Assert.Equal(2, list.Count);
        Assert.Equal(big, list.Single(i => i!["Key"]!.ToString() == "k2")!["Payload"]!.ToString());
        Assert.Equal(1_800_000_000_000, list.Single(i => i!["Key"]!.ToString() == "k1")!["CapturedMs"]!.GetValue<long>());
        // Changes only: k1 removed. Then dev-b restores the rest and clears dev-a's copy.
        await w.Call(a, "HSMobileOpsDeviceWorkSvc/syncWork", new { DataAreaId = "bsp", DeviceId = "dev-a", UserName = "002", ItemsJson = "[]", RemovedKeysJson = "[\"k1\"]" });
        Assert.Equal(["k2", "k3"], (await w.Hub.Stores.Work.ListAsync("dev-a", default)).Select(r => r.Rk).ToArray());
        await w.Call(b, "HSMobileOpsDeviceWorkSvc/syncWork", new { DataAreaId = "bsp", DeviceId = "dev-b", UserName = "002", ItemsJson = "[]", ClearDeviceId = "dev-a" });
        Assert.Empty(await w.Hub.Stores.Work.ListAsync("dev-a", default));
        // Another device's ID in the body is not this device's to write.
        await w.Call(b, "HSMobileOpsDeviceWorkSvc/syncWork", new { DataAreaId = "bsp", DeviceId = "dev-a", UserName = "002", ItemsJson = "[{\"Key\":\"z\",\"Kind\":\"X\"}]" });
        Assert.Empty(await w.Hub.Stores.Work.ListAsync("dev-a", default));
        Assert.Single(await w.Hub.Stores.Work.ListAsync("dev-b", default));
        Assert.Equal("INVALID_REQUEST", Code((await w.Call(a, "HSMobileOpsDeviceWorkSvc/syncWork", new { DataAreaId = "bsp", UserName = "002", ItemsJson = "{" })).Body));

        await w.Hub.Stores.Switches.SaveAsync(HubStores.SwitchPk, "PO_CREATE", new ModuleSwitch { Module = "PO_CREATE", Disabled = true, Message = "Off" }, default);
        await w.Hub.Stores.Switches.SaveAsync(HubStores.SwitchPk, "TO_CREATE", new ModuleSwitch { Module = "TO_CREATE", Disabled = true, AppVersions = "1.5.0, 1.5.1" }, default);
        var control = (await w.Call(a, "HSMobileOpsDeviceWorkSvc/getAppControl", new { AppVersion = "1.5.1" })).Body;
        Assert.Equal(["PO_CREATE", "TO_CREATE"], control["DisabledModules"]!.AsArray().Select(m => m!["Module"]!.ToString()).Order().ToArray());
        control = (await w.Call(a, "HSMobileOpsDeviceWorkSvc/getAppControl", new { AppVersion = "1.6.0" })).Body;
        Assert.Equal("PO_CREATE", control["DisabledModules"]!.AsArray().Single()!["Module"]!.ToString());
        Assert.Equal(7, control["FinishedJournalDays"]!.GetValue<int>());
    }

    [Fact]
    public async Task Sign_in_log_and_feedback()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        var start = w.Hub.Now.ToUnixTimeMilliseconds();
        await w.Call(s, "HSMobileOpsSignInLogSvc/logSession", new { SessionId = "S1", DataAreaId = "bsp", UserName = "002", SignInMillis = start, WarehouseId = "S0104" });
        await w.Call(s, "HSMobileOpsSignInLogSvc/logSession", new { SessionId = "S1", DataAreaId = "bsp", UserName = "002", SignInMillis = start, SignOutMillis = start + 600_000, EndReason = "SignOut" });
        await w.Call(s, "HSMobileOpsSignInLogSvc/logSession", new { SessionId = "S1", DataAreaId = "bsp", UserName = "002", SignInMillis = start, SignOutMillis = start + 900_000, EndReason = "Again" });
        var log = (await w.Hub.Stores.SignInLog.GetAsync("BSP", "S1", default))!.Value;
        Assert.Equal(("SignOut", 10d, "dev-1"), (log.EndReason, log.DurationMinutes, log.DeviceId));
        Assert.Equal("INVALID_REQUEST", Code((await w.Call(s, "HSMobileOpsSignInLogSvc/logSession", new { SessionId = "S2" })).Body));

        var jpeg = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2]);
        var sent = (await w.Call(s, "HSMobileOpsFeedbackSvc/submitFeedback", new
        {
            DataAreaId = "bsp", UserName = "002", FeedbackId = "F1", FeedbackType = "Idea", Message = "Bigger buttons", WarehouseId = "S0104",
            Logs = "log text", ScreenshotBase64 = jpeg, Pictures = new[] { jpeg, jpeg, "not base64!" },
        })).Body;
        Assert.True(sent["Success"]!.GetValue<bool>());
        Assert.Contains("Picture 3", sent["Message"]!.ToString());
        var f = (await w.Hub.Stores.Feedback.GetAsync(HubStores.FeedbackPk, "F1", default))!.Value;
        Assert.Equal([1, 2], f.Pictures);
        Assert.Equal((true, "BSP", "dev-1"), (f.HasLogs, f.Company, f.DeviceId));
        Assert.True((await w.Call(s, "HSMobileOpsFeedbackSvc/submitFeedback", new { DataAreaId = "bsp", UserName = "002", FeedbackId = "F1", Message = "x" })).Body["AlreadyCreated"]!.GetValue<bool>());
        Assert.True((await w.Call(s, "HSMobileOpsFeedbackSvc/updateFeedback", new { UserName = "002", FeedbackId = "F1", Message = "Much bigger", FeedbackType = "Problem" })).Body["Success"]!.GetValue<bool>());
        Assert.Equal("NOT_FOUND", Code((await w.Call(s, "HSMobileOpsFeedbackSvc/updateFeedback", new { UserName = "003", FeedbackId = "F1", Message = "x" })).Body));
        var mine = (await w.Call(s, "HSMobileOpsFeedbackSvc/listMyFeedback", new { UserName = "002" })).Body["Items"]!.AsArray();
        Assert.Equal(("Much bigger", "Problem", "New"), (mine[0]!["Message"]!.ToString(), mine[0]!["FeedbackType"]!.ToString(), mine[0]!["Status"]!.ToString()));
        f.Status = "InProgress";
        await w.Hub.Stores.Feedback.SaveAsync(HubStores.FeedbackPk, "F1", f, default);
        Assert.Equal("NOT_EDITABLE", Code((await w.Call(s, "HSMobileOpsFeedbackSvc/updateFeedback", new { UserName = "002", FeedbackId = "F1", Message = "x" })).Body));
    }

    [Fact]
    public async Task Other_operations_still_go_to_D365FO()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        Assert.True(AppApi.Handles("HSMobileOpsServiceGroup/HSMobileOpsUserSvc/signIn"));
        Assert.False(AppApi.Handles("HSMobileOpsServiceGroup/HSMobileOpsUserSvc/somethingNew"));
        var answer = await w.Call(s, "HSMobileOpsInquirySvc/getOnHand", new { ItemId = "1" });
        Assert.Equal(200, answer.Status);
        Assert.Single(w.Cloud.GatewayCalls);
    }

    [Fact]
    public async Task Module_permissions_are_the_hub_users_own()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002");
        await Tweak(w, "002", u => u.Modules.Add(new ModuleRight { Module = "PO_RECEIVING", Allowed = true }));
        var (status, body) = await w.Call(s, "HSMobileOpsOrderCreateSvc/getModulePermissions", new { DataAreaId = "bsp", UserName = "002" });
        Assert.Equal(200, status);
        Assert.True(body["Success"]!.GetValue<bool>());
        // No ON_HAND row: sent as allowed, so the app's allow list never hides On-hand for want of a row.
        Assert.Equal("""[{"Module":"PO_CREATE","IsAllowed":false},{"Module":"PO_RECEIVING","IsAllowed":true},{"Module":"ON_HAND","IsAllowed":true}]""", body["Permissions"]!.ToJsonString());
        await Tweak(w, "002", u => u.Modules.Add(new ModuleRight { Module = "ON_HAND", Allowed = false }));
        Assert.Equal("""[{"Module":"PO_CREATE","IsAllowed":false},{"Module":"PO_RECEIVING","IsAllowed":true},{"Module":"ON_HAND","IsAllowed":false}]""",
            (await w.Call(s, "HSMobileOpsOrderCreateSvc/getModulePermissions", new { DataAreaId = "bsp", UserName = "002" })).Body["Permissions"]!.ToJsonString());
        foreach (var field in new[] { "ErrorCode", "Message", "DocumentNumber", "Vendors", "Lines", "Orders", "Reasons", "Actions", "HasMore" })
            Assert.True(body.ContainsKey(field), field);
        Assert.Equal("USER_NOT_FOUND", Code((await w.Call(s, "HSMobileOpsOrderCreateSvc/getModulePermissions", new { DataAreaId = "bsp", UserName = "nobody" })).Body));
        Assert.Equal("INVALID_REQUEST", Code((await w.Call(s, "HSMobileOpsOrderCreateSvc/getModulePermissions", new { DataAreaId = "bsp" })).Body));
        Assert.Empty(w.Cloud.GatewayCalls); // not passed on
    }

    // ---------- CallerJson: who a forwarded call is for ----------

    private static async Task Tweak(World w, string id, Action<HubUser> change)
    {
        var u = (await w.Users.GetAsync("BSP", id, default))!;
        change(u);
        await w.Users.SaveAsync(u, default);
    }

    private static JsonObject Caller(World w) => JsonNode.Parse(w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>())!.AsObject();

    [Fact]
    public async Task A_forwarded_call_carries_the_signed_in_worker_and_overwrites_what_the_device_sent()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002", supervisor: true);
        await Tweak(w, "002", u => { u.MaxOverPercent = 5.5m; u.MaxOverQty = 2; u.Modules.Add(new ModuleRight { Module = "PO_RECEIVING", Allowed = true }); });
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        var forged = """{"UserId":"002","Active":true,"IsSupervisor":true,"DeviceId":"dev-1"}""";
        var (status, _) = await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt",
            new Dictionary<string, object> { ["DataAreaId"] = "bsp", ["UserId"] = "002", ["JournalId"] = "J1", ["CallerJson"] = forged, ["callerjson"] = "x" });
        Assert.Equal(200, status);
        var sent = w.Cloud.GatewayRequests[^1];
        Assert.Equal(("J1", "002"), (sent["JournalId"]!.GetValue<string>(), sent["UserId"]!.GetValue<string>()));
        Assert.False(sent.ContainsKey("callerjson"));                          // any other spelling is dropped
        Assert.Equal(
            """{"UserId":"002","DisplayName":"002 name","Active":true,"IsSupervisor":true,"CounterTeam":"","DefaultWarehouse":"S0117","Warehouses":["S0104","S0117"],"Modules":[{"Module":"PO_CREATE","Allowed":false},{"Module":"PO_RECEIVING","Allowed":true}],"MaxOverPercent":5.5,"MaxOverQty":2,"DeviceId":"dev-1"}""",
            sent["CallerJson"]!.GetValue<string>());

        // UserName, as most services send it; a worker who is not a supervisor.
        await w.User("003");
        await Tweak(w, "003", u => { u.CounterTeam = "TEAM-A"; });
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "003" });
        await w.Call(s, "HSMobileOpsOrderCreateSvc/createPurchaseOrder", new { DataAreaId = "BSP", UserName = "003", CallerJson = forged });
        var c = Caller(w);
        Assert.Equal(("003", false, "TEAM-A", 2), (c["UserId"]!.GetValue<string>(), c["IsSupervisor"]!.GetValue<bool>(),
            c["CounterTeam"]!.GetValue<string>(), c["Warehouses"]!.AsArray().Count));
        // A deactivated hub user still gets Active false, so D365FO refuses.
        await Tweak(w, "003", u => u.Active = false);
        await w.Call(s, "HSMobileOpsOrderCreateSvc/createPurchaseOrder", new { DataAreaId = "BSP", UserName = "003" });
        Assert.False(Caller(w)["Active"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Without_a_live_worker_session_the_caller_is_empty()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        await w.User("002");
        var empty = """{"UserId":"","Active":false,"DeviceId":"dev-1"}""";
        // Signed in on no device: the device's claim is overwritten with the empty caller.
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt",
            new { DataAreaId = "bsp", UserName = "002", CallerJson = """{"UserId":"002","Active":true,"DeviceId":"dev-1"}""" });
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        // A session that ended, and one that ran out.
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        await w.Call(s, "HSMobileOpsSessionSvc/endSession", new { DataAreaId = "bsp", UserName = "002" });
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserName = "002" });
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserName = "002" });
        Assert.Equal("002", Caller(w)["UserId"]!.GetValue<string>());
        var row = (await w.Hub.Stores.Sessions.GetAsync("BSP", "002", default))!.Value;
        row.ExpiresUtc = w.Hub.Now.AddSeconds(-1);
        await w.Hub.Stores.Sessions.SaveAsync("BSP", "002", row, default);
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserName = "002" });
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        // The session is in another company; an unknown user; no user at all (an item lookup) - empty, never refused.
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsr", UserName = "002" });
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "ghost" });
        await w.Call(s, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserName = "ghost" });
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        var (status, _) = await w.Call(s, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "40115" });
        Assert.Equal(200, status);
        Assert.Equal(empty, w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
    }

    [Fact]
    public async Task Another_devices_session_does_not_count()
    {
        var w = new World();
        w.Hub.SetCode("TWO", 2);
        var a = await w.Device("dev-a", "TWO");
        var b = await w.Device("dev-b", "TWO");
        await w.User("002");
        await w.Call(a, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        // dev-b names the worker signed in on dev-a: not vouched for.
        await w.Call(b, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserId = "002", DeviceId = "dev-a" });
        Assert.Equal("""{"UserId":"","Active":false,"DeviceId":"dev-b"}""", w.Cloud.GatewayRequests[^1]["CallerJson"]!.GetValue<string>());
        await w.Call(a, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserId = "002" });
        Assert.Equal(("002", "dev-a"), (Caller(w)["UserId"]!.GetValue<string>(), Caller(w)["DeviceId"]!.GetValue<string>()));
        // The worker moves to dev-b: dev-a loses them.
        await w.Call(b, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002" });
        await w.Call(a, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", UserId = "002" });
        Assert.Equal(("", "dev-a"), (Caller(w)["UserId"]!.GetValue<string>(), Caller(w)["DeviceId"]!.GetValue<string>()));
        await w.Call(b, "HSMobileOpsPostingSvc/postProductReceipt", new { DataAreaId = "bsp", WorkerId = "002" });
        Assert.Equal(("002", "dev-b"), (Caller(w)["UserId"]!.GetValue<string>(), Caller(w)["DeviceId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_forwarded_service_call_needs_a_request_body()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        foreach (var body in new[] { "", "[]", "not json", """{"ItemId":"1"}""", """{"_request":"x"}""" })
        {
            var a = await w.Gateway.ForwardAsync(new GatewayRequest("POST", "services", "HSMobileOpsServiceGroup/HSMobileOpsItemSvc/getItem", "", "Bearer " + s,
                new Dictionary<string, string>(), new MemoryStream(Encoding.UTF8.GetBytes(body)), "https://hsmo.azurewebsites.net"), default);
            Assert.Equal(400, a.Status);
        }
        Assert.Empty(w.Cloud.GatewayCalls);
    }

    // ---------- the portal ----------

    [Fact]
    public async Task Portal_badges_count_in_one_call()
    {
        var w = new World();
        await w.User("ADMIN", admin: true);
        await w.SignInPortal("ADMIN");
        await w.Device("dev-1");
        var call = w.Portal_("GET", "badges");
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(10000)));
        var b = (await call).Body!;
        Assert.Equal(1, b["devices"]!.GetValue<int>());
        Assert.Equal(1, b["users"]!.GetValue<int>());
    }

    [Fact]
    public async Task Portal_devices_licence_and_setup_codes()
    {
        var w = new World();
        await w.User("ADMIN", admin: true);
        await w.SignInPortal("ADMIN");
        await w.Device("dev-1");
        var create = (await w.Portal_("POST", "admin/setup-codes", new { label = "Store 4", uses = 2, days = 3 })).Body!;
        var qr = create["qrText"]!.ToString();
        Assert.NotNull(create["expiresUtc"]);
        var b64 = qr["HSMODEV1:".Length..].Replace('-', '+').Replace('_', '/');
        var payload = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='))))!;
        Assert.Equal(("https://hsmo.azurewebsites.net", "BSP"), (payload["token"]!.ToString(), payload["company"]!.ToString()));
        var d2 = new Device("dev-2");
        Assert.True((await w.Tokens.RegisterAsync(d2.RegisterBody(payload["code"]!.ToString()))).Body["success"]!.GetValue<bool>());
        var codes = (await w.Portal_("GET", "admin/setup-codes")).Body!.AsArray();
        Assert.Equal((1, "Open", "dev-2"), (codes.Single(c => c!["label"]!.ToString() == "Store 4")!["uses"]!.GetValue<int>(),
            codes.Single(c => c!["label"]!.ToString() == "Store 4")!["state"]!.ToString(), codes.Single(c => c!["label"]!.ToString() == "Store 4")!["lastDeviceId"]!.ToString()));
        Assert.Equal(403, (await w.Portal_("GET", "admin/setup-codes", company: "BSR")).Status); // not this admin's company
        var id = create["id"]!.ToString();
        Assert.StartsWith("HSMODEV1:", (await w.Portal_("POST", $"admin/setup-codes/{id}/regenerate")).Body!["qrText"]!.ToString());
        Assert.Equal(200, (await w.Portal_("POST", $"admin/setup-codes/{id}/close")).Status);

        var devices = (await w.Portal_("GET", "admin/devices")).Body!.AsArray();
        Assert.Equal(2, devices.Count);
        Assert.Equal(200, (await w.Portal_("POST", "admin/devices/dev-2/rename", new { name = "Back office" })).Status);
        Assert.Equal(200, (await w.Portal_("POST", "admin/devices/dev-2/active", new { active = false })).Status);
        var pg = (await w.Portal_("GET", "admin/devices", query: new() { ["page"] = "1", ["filter"] = "deactivated" })).Body!;
        Assert.Equal((1, "dev-2", 1, 2), (pg["total"]!.GetValue<int>(), pg["rows"]![0]!["device"]!["deviceId"]!.ToString(), pg["counts"]!["deactivated"]!.GetValue<int>(), pg["counts"]!["all"]!.GetValue<int>()));
        Assert.Equal(0, (await w.Portal_("GET", "admin/devices", query: new() { ["page"] = "1", ["filter"] = "all", ["q"] = "nothing like it" })).Body!["total"]!.GetValue<int>());
        var one = (await w.Portal_("GET", "admin/devices/dev-2")).Body!;
        Assert.Equal(("Back office", false), (one["device"]!["name"]!.ToString(), one["device"]!["active"]!.GetValue<bool>()));
        var lic = (await w.Portal_("GET", "admin/licence")).Body!;
        Assert.Equal((100, 1, "1.5.8"), (lic["maxDevices"]!.GetValue<int>(), lic["activeDevices"]!.GetValue<int>(), lic["latestAppVersion"]!.ToString()));
        Assert.Equal("1.5.30", HubAdmin.Latest(["1.5.9", "1.5.30", "1.4.99", ""]));
    }

    [Fact]
    public async Task Portal_users_modules_menus_and_switches()
    {
        var w = new World();
        await w.User("ADMIN", admin: true);
        await w.SignInPortal("ADMIN");
        Assert.Equal("PIN_REQUIRED", (await w.Portal_("POST", "admin/users", new { userId = "010", name = "New" })).Body!["errorCode"]!.ToString());
        var made = await w.Portal_("POST", "admin/users", new
        {
            userId = "010", name = "New", active = true, supervisor = true, pin = "pass4321", menuId = "",
            warehouses = new object[] { new { id = "s0104", @default = false }, new { id = "S0117", @default = true } },
        });
        Assert.Equal(200, made.Status);
        var u = (await w.Users.GetAsync("BSP", "010", default))!;
        Assert.Equal((true, "S0117", "SITE1", true), (u.MustChangePassword, u.DefaultWarehouse, u.Sites["S0104"], UserDirectory.Verify("pass4321", u)));
        Assert.Equal("NO_MENU", (await w.Portal_("POST", "admin/users", new { userId = "010", menuId = "NOPE" })).Body!["errorCode"]!.ToString());
        // A worker has one user ID: 010 takes worker W-7, so 011 can't, and 010 saving again with it is fine.
        Assert.Equal(200, (await w.Portal_("POST", "admin/users", new { userId = "010", personnelNumber = "W-7" })).Status);
        var taken = await w.Portal_("POST", "admin/users", new { userId = "011", name = "Other", pin = "pass4321", personnelNumber = "w-7" });
        Assert.Equal(("WORKER_TAKEN", 409), (taken.Body!["errorCode"]!.ToString(), taken.Status));
        Assert.Null(await w.Users.GetAsync("BSP", "011", default));
        Assert.Equal(200, (await w.Portal_("POST", "admin/users", new { userId = "010", personnelNumber = "W-7", name = "New" })).Status);
        // The linked Microsoft account (17 Dec 2026): one user ID per account, kept when a save leaves it out.
        Assert.Equal(200, (await w.Portal_("POST", "admin/users", new { userId = "010", microsoftAccount = " New@Contoso.com " })).Status);
        Assert.Equal("ACCOUNT_TAKEN", (await w.Portal_("POST", "admin/users", new { userId = "012", name = "Other", pin = "pass4321", microsoftAccount = "new@contoso.com" })).Body!["errorCode"]!.ToString());
        Assert.Equal("INVALID_REQUEST", (await w.Portal_("POST", "admin/users", new { userId = "010", microsoftAccount = "new" })).Body!["errorCode"]!.ToString());
        await w.Portal_("POST", "admin/users", new { userId = "010", name = "Renamed" });
        Assert.Equal("new@contoso.com", (await w.Users.GetAsync("BSP", "010", default))!.MicrosoftAccount);
        Assert.Equal(("Renamed", true), ((await w.Users.GetAsync("BSP", "010", default))!.Name, (await w.Users.GetAsync("BSP", "010", default))!.IsSupervisor));
        Assert.Equal("POLICY", (await w.Portal_("POST", "admin/users/010/pin", new { pin = "ab" })).Body!["errorCode"]!.ToString());
        Assert.Equal(200, (await w.Portal_("POST", "admin/users/010/pin", new { pin = "pass9999", mustChange = false })).Status);
        Assert.False((await w.Users.GetAsync("BSP", "010", default))!.MustChangePassword);
        var list = (await w.Portal_("GET", "admin/users")).Body!.AsArray();
        var row = list.Single(x => x!["userId"]!.ToString() == "010")!;
        var upg = (await w.Portal_("GET", "admin/users", query: new() { ["page"] = "1", ["filter"] = "all", ["q"] = "010" })).Body!;
        Assert.Contains(upg["rows"]!.AsArray(), x => x!["userId"]!.ToString() == "010");
        Assert.Equal(list.Count, upg["counts"]!["all"]!.GetValue<int>());
        Assert.Equal("S0117", row["warehouses"]!.AsArray().Single(x => x!["default"]!.GetValue<bool>())!["id"]!.ToString());

        Assert.Equal(200, (await w.Portal_("POST", "admin/users/010/modules", "[{\"module\":\"PO_CREATE\",\"allowed\":false}]")).Status);
        Assert.Equal(400, (await w.Portal_("POST", "admin/users/010/modules", "[{\"module\":\"NOPE\",\"allowed\":false}]")).Status);
        var mods = (await w.Portal_("GET", "admin/users/010/modules")).Body!.AsArray();
        Assert.Equal(17, mods.Count);
        Assert.False(mods.Single(m => m!["module"]!.ToString() == "BOM_JOURNAL")!["allowed"]!.GetValue<bool>());
        Assert.Equal("ON_HAND", mods[0]!["module"]!.ToString());
        Assert.True(mods[0]!["allowed"]!.GetValue<bool>());
        Assert.False(mods.Single(m => m!["module"]!.ToString() == "PO_CREATE")!["allowed"]!.GetValue<bool>());

        Assert.Equal(200, (await w.Portal_("POST", "admin/menus", new { menuId = "COUNT", name = "Counting", isDefault = false,
            lines = new object[] { new { lineNum = 1, kind = "Module", module = "INVENTORY_COUNT", countLocationId = "BACK", label = "Count", icon = "box" } } })).Status);
        Assert.Equal(400, (await w.Portal_("POST", "admin/menus", new { menuId = "MAIN", name = "Main", lines = new object[] { new { lineNum = 1, kind = "SubMenu", subMenuId = "NOPE" } } })).Status);
        Assert.Equal(200, (await w.Portal_("POST", "admin/menus", new { menuId = "MAIN", name = "Main", isDefault = true,
            lines = new object[] { new { lineNum = 1, kind = "SubMenu", subMenuId = "COUNT" }, new { lineNum = 2, kind = "Module", module = "PRICE_CHECK" } } })).Status);
        var menus = (await w.Portal_("GET", "admin/menus")).Body!.AsArray();
        var count = menus.Single(m => m!["menuId"]!.ToString() == "COUNT")!;
        Assert.Equal(("box", "Count"), (count["lines"]![0]!["icon"]!.ToString(), count["lines"]![0]!["label"]!.ToString())); // unknown fields kept
        Assert.Equal("COUNT - Counting", menus.Single(m => m!["menuId"]!.ToString() == "MAIN")!["lines"]![0]!["label"]!.ToString());
        // Saved from the portal: its own lines decide - no ON_HAND line, so no On-hand card.
        Assert.DoesNotContain(count["lines"]!.AsArray(), l => l!["module"]!.ToString() == "ON_HAND");
        await w.Hub.Stores.Menus.SaveAsync("BSP", "OLD", new HubMenu { MenuId = "OLD", Name = "Old", Lines = [new() { LineNum = 1, Module = "PRICE_CHECK" }] }, default);
        var old = (await w.Portal_("GET", "admin/menus")).Body!.AsArray().Single(m => m!["menuId"]!.ToString() == "OLD")!;
        Assert.Equal(["ON_HAND", "PRICE_CHECK"], old["lines"]!.AsArray().Select(l => l!["module"]!.ToString()).ToArray());
        Assert.Equal(200, (await w.Portal_("POST", "admin/menus", new { menuId = "OLD", name = "Old", lines = new object[] { new { lineNum = 1, kind = "Module", module = "PRICE_CHECK" } } })).Status);
        Assert.Equal(["PRICE_CHECK"], (await w.Portal_("GET", "admin/menus")).Body!.AsArray().Single(m => m!["menuId"]!.ToString() == "OLD")!["lines"]!.AsArray().Select(l => l!["module"]!.ToString()).ToArray());
        Assert.Equal(200, (await w.Portal_("POST", "admin/menus/OLD/delete")).Status);

        // Delete menu (7 Dec 2026): refused while the default, opened from another menu, or a user's.
        string Code((int Status, JsonNode? Body, PortalAnswer Raw) a) => a.Body?["errorCode"]?.ToString() ?? a.Status.ToString();
        Assert.Equal("MENU_IN_USE", Code(await w.Portal_("POST", "admin/menus/MAIN/delete")));
        Assert.Equal("MENU_IN_USE", Code(await w.Portal_("POST", "admin/menus/COUNT/delete")));
        Assert.Equal(200, (await w.Portal_("POST", "admin/menus", new { menuId = "SPARE", name = "Spare", lines = new object[] { new { lineNum = 1, kind = "Module", module = "PRICE_CHECK" } } })).Status);
        Assert.Equal(200, (await w.Portal_("POST", "admin/users", new { userId = "010", menuId = "SPARE" })).Status);
        Assert.Contains("010", (await w.Portal_("POST", "admin/menus/SPARE/delete")).Body!["message"]!.ToString());
        Assert.Equal(200, (await w.Portal_("POST", "admin/users", new { userId = "010", menuId = "" })).Status);
        Assert.Equal(200, (await w.Portal_("POST", "admin/menus/spare/delete")).Status);
        Assert.Equal("NO_MENU", Code(await w.Portal_("POST", "admin/menus/SPARE/delete")));
        Assert.DoesNotContain((await w.Portal_("GET", "admin/menus")).Body!.AsArray(), m => m!["menuId"]!.ToString() == "SPARE");

        Assert.Equal(200, (await w.Portal_("POST", "admin/switches", "[{\"module\":\"PO_CREATE\",\"disabled\":true,\"appVersions\":\"\",\"message\":\"Off today\"}]")).Status);
        var sw = (await w.Portal_("GET", "admin/switches")).Body!.AsArray();
        Assert.True(sw.Single(x => x!["module"]!.ToString() == "PO_CREATE")!["disabled"]!.GetValue<bool>());
        Assert.Equal(200, (await w.Portal_("POST", "admin/switches", "[]")).Status);
        Assert.Empty(await w.Hub.Stores.Switches.ListAsync(HubStores.SwitchPk, default));
    }

    [Fact]
    public async Task Portal_feedback_is_for_every_portal_user_in_their_stores()
    {
        var w = new World();
        var s = await w.Device("dev-1");
        var jpeg = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 7]);
        await w.Call(s, "HSMobileOpsFeedbackSvc/submitFeedback", new { DataAreaId = "bsp", UserName = "002", FeedbackId = "F1", Message = "One", WarehouseId = "S0104", ScreenshotBase64 = jpeg });
        await w.Call(s, "HSMobileOpsFeedbackSvc/submitFeedback", new { DataAreaId = "bsp", UserName = "002", FeedbackId = "F2", Message = "Two", WarehouseId = "S0999" });
        await w.User("SUP", wh: ["S0104"]);
        var sup = (await w.Users.GetAsync("BSP", "SUP", default))!;
        sup.CountSupervisor = true;
        await w.Users.SaveAsync(sup, default);
        await w.SignInPortal("SUP");
        var answer = (await w.Portal_("GET", "feedback")).Body!;
        var list = answer["rows"]!.AsArray();
        Assert.Equal("F1", list.Single()!["feedbackId"]!.ToString());
        Assert.Equal((1, 1, 1), (answer["total"]!.GetValue<int>(), answer["counts"]!["New"]!.GetValue<int>(), answer["counts"]!["all"]!.GetValue<int>()));
        Assert.True(list.Single()!["hasPicture"]!.GetValue<bool>());
        Assert.Equal(404, (await w.Portal_("POST", "feedback/F2", new { status = "Done" })).Status);
        Assert.Equal(400, (await w.Portal_("POST", "feedback/F1", new { status = "Closed" })).Status);
        Assert.Equal(200, (await w.Portal_("POST", "feedback/F1", new { status = "InProgress", response = "On it" })).Status);
        var pic = await w.Portal_("GET", "feedback/F1/picture");
        Assert.Equal(("image/jpeg", 5), (pic.Raw.Headers["Content-Type"], pic.Raw.Body.Length));
        Assert.Equal(404, (await w.Portal_("GET", "feedback/F2/picture")).Status);
        var after = (await w.Portal_("GET", "feedback", query: new() { ["status"] = "New" })).Body!;
        Assert.Equal((0, 1, 0), (after["total"]!.GetValue<int>(), after["counts"]!["InProgress"]!.GetValue<int>(), after["counts"]!["New"]!.GetValue<int>()));
        Assert.Equal(403, (await w.Portal_("GET", "admin/devices")).Status);
        var mine = (await w.Call(s, "HSMobileOpsFeedbackSvc/listMyFeedback", new { UserName = "002" })).Body["Items"]!.AsArray();
        Assert.Equal(("InProgress", "On it"), (mine.Single(i => i!["FeedbackId"]!.ToString() == "F1")!["Status"]!.ToString(), mine.Single(i => i!["FeedbackId"]!.ToString() == "F1")!["Response"]!.ToString()));
    }

    [Fact]
    public async Task Portal_failed_postings_and_device_health()
    {
        var w = new World();
        await w.User("ADMIN", admin: true);
        await w.SignInPortal("ADMIN");
        w.Hub.D365.Queue.Add(new QueuedPosting("5637144576", "PurchReceipt", "PO-1", "S0104", "002", "dev-1", "2026-11-30T10:00:00Z", "Over-receipt", "Failed"));
        w.Hub.D365.Queue.Add(new QueuedPosting("5637144577", "TransferShip", "TO-1", "S0104", "002", "dev-1", "2026-11-30T10:01:00Z", "", "Waiting"));
        var failed = (await w.Portal_("GET", "admin/failed-postings")).Body!.AsArray();
        Assert.Equal(("PO-1", "Over-receipt"), (failed.Single()!["reference"]!.ToString(), failed.Single()!["error"]!.ToString()));
        Assert.Equal(2, (await w.Portal_("GET", "admin/failed-postings", query: new() { ["state"] = "All" })).Body!.AsArray().Count);
        Assert.Equal(200, (await w.Portal_("POST", "admin/failed-postings/5637144576/cancel")).Status);
        Assert.Equal(("5637144576", false, "Cancelled from the portal by ADMIN"), w.Hub.D365.Actions.Single());
        Assert.Equal(409, (await w.Portal_("POST", "admin/failed-postings/1/retry")).Status);

        var s = await w.Device("dev-1");
        await w.Call(s, "HSMobileOpsSessionSvc/startSession", new { DataAreaId = "bsp", UserName = "002", PendingJobs = 4, AppVersion = "1.6.0" });
        var health = (await w.Portal_("GET", "admin/device-health")).Body!.AsArray();
        Assert.Equal(("dev-1", 4, "Zebra TC22"), (health.Single()!["deviceId"]!.ToString(), health.Single()!["queuePending"]!.GetValue<int>(), health.Single()!["name"]!.ToString()));
        var page = (await w.Portal_("GET", "admin/device-health", query: new() { ["page"] = "1" })).Body!;
        Assert.Equal((1, 1, 1, "dev-1"), (page["total"]!.GetValue<int>(), page["tiles"]!["lastHour"]!.GetValue<int>(), page["tiles"]!["waiting"]!.GetValue<int>(), page["rows"]![0]!["deviceId"]!.ToString()));
        Assert.Equal(0, (await w.Portal_("GET", "admin/device-health", query: new() { ["page"] = "1", ["store"] = "NONE" })).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Licence_answers_are_cached_and_used_through_a_short_outage()
    {
        // D365Hub against a fake D365FO: the licence is asked once per 5 minutes, and a recent one is used while D365FO is down.
        var handler = new LicenceHandler();
        var now = DateTimeOffset.FromUnixTimeSeconds(Fixture.Now);
        TokenService? svc = null;
        var hub = new D365Hub(() => svc!, () => now);
        svc = new TokenService(Config.FromSettings("t", Fixture.D365, "[\"app0\"]"), new HttpClient(handler), new MemoryNonces(), new FakeIdentity(),
            NullLogger.Instance, () => now);
        var l = await hub.LicenceAsync("BSP", default);
        Assert.Equal((true, 25, 2027), (l.Valid, l.MaxDevices, l.ExpiresUtc!.Value.Year));
        await hub.LicenceAsync("BSP", default);
        Assert.Equal(1, handler.Licence);
        now = now.AddMinutes(6);
        handler.Down = true;
        Assert.Equal(25, (await hub.LicenceAsync("BSP", default)).MaxDevices);
        // D365FO down for days: the copy is still used (user, 7 Dec 2026) - never blocks the app...
        now = now.AddDays(2);
        Assert.True((await hub.LicenceAsync("BSP", default)).Valid);
        // ...but its own expiry date still applies.
        now = new DateTimeOffset(2027, 7, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal((false, "LICENSE_EXPIRED"), await hub.LicenceAsync("BSP", default) is var x ? (x.Valid, x.ErrorCode) : default);
        // No copy at all and D365FO down: the device is still let in, with no device limit until it is read.
        var unknown = await hub.LicenceAsync("OTHER", default);
        Assert.Equal((true, false), (unknown.Valid, unknown.Known));
        Assert.Equal(new DateTimeOffset(2027, 3, 31, 0, 0, 0, TimeSpan.Zero), D365Hub.ParseExpiry("31/03/2027"));
    }

    [Fact]
    public async Task The_licence_is_kept_in_storage_so_a_restart_does_not_wait_on_D365FO()
    {
        var handler = new LicenceHandler();
        var now = DateTimeOffset.FromUnixTimeSeconds(Fixture.Now);
        var blobs = new MemoryBlobs();
        D365Copies Start()
        {
            TokenService? svc = null;
            var hub = new D365Hub(() => svc!, () => now);
            svc = new TokenService(Config.FromSettings("t", Fixture.D365, "[\"app0\"]"), new HttpClient(handler), new MemoryNonces(), new FakeIdentity(),
                NullLogger.Instance, () => now);
            return new D365Copies(hub, blobs, () => now);
        }
        Assert.Equal(25, (await Start().LicenceAsync("BSP", default)).MaxDevices);
        Assert.Equal(1, handler.Licence);
        // A restarted instance, D365FO down: the kept copy answers.
        handler.Down = true;
        now = now.AddMinutes(2);
        var restarted = Start();
        Assert.Equal((true, 25), await restarted.LicenceAsync("bsp", default) is var l ? (l.Valid, l.MaxDevices) : default);
        Assert.Equal(1, handler.Licence);
        // Days later, D365FO still down: the kept copy still answers.
        now = now.AddDays(3);
        Assert.True((await Start().LicenceAsync("BSP", default)).Valid);
        // The signed licence file the app verifies is kept the same way.
        handler.Down = false;
        var fresh = new MemoryBlobs();
        blobs = fresh;
        Assert.Equal(25, (await Start().GetLicenseAsync("BSP", default))["MaxDevices"]!.GetValue<int>());
        handler.Down = true;
        var again = await Start().GetLicenseAsync("BSP", default);
        Assert.Equal((25, true), (again["MaxDevices"]!.GetValue<int>(), again["ServerUtcNow"] is not null));
        // None kept and D365FO down: refused after a few seconds, not a long wait.
        blobs = new MemoryBlobs();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<UnavailableException>(() => Start().GetLicenseAsync("BSP", default));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task A_copy_read_that_hits_the_page_limit_fails_and_keeps_the_copy()
    {
        // D365FO answers Workers in pages; while it has no more, the copy is replaced. When it still has
        // more after the last page allowed, the full sync fails and the copy stays as it was.
        var handler = new PagingHandler();
        var now = DateTimeOffset.FromUnixTimeSeconds(Fixture.Now);
        TokenService? svc = null;
        var hub = new D365Hub(() => svc!, () => now);
        svc = new TokenService(Config.FromSettings("t", Fixture.D365, "[\"app0\"]"), new HttpClient(handler), new MemoryNonces(), new FakeIdentity(),
            NullLogger.Instance, () => now);
        var copies = new D365Copies(hub, new MemoryBlobs(), () => now);

        handler.Pages = 3;
        var ok = await copies.SyncAsync(D365Copies.Workers, "BSP", full: true, default);
        Assert.Equal((6, ""), (ok.Rows, ok.LastError));

        handler.Pages = int.MaxValue;
        var failed = await copies.SyncAsync(D365Copies.Workers, "BSP", full: true, default);
        Assert.Equal(6, failed.Rows);
        Assert.Contains("Workers: D365FO has more than the 50 pages", failed.LastError);
        Assert.Equal(ok.LastFullUtc, failed.LastFullUtc);
    }

    private sealed class PagingHandler : HttpMessageHandler
    {
        public int Pages;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            string body;
            if (url.Contains("login.microsoftonline.com")) body = """{"access_token":"tok-app0","expires_in":3600}""";
            else
            {
                var page = url.Contains("page=") ? int.Parse(url[(url.IndexOf("page=") + 5)..]) : 0;
                var next = page + 1 < Pages ? $",\"@odata.nextLink\":\"{Fixture.D365}/data/Workers?page={page + 1}\"" : "";
                body = $"{{\"value\":[{{\"PersonnelNumber\":\"W{page}a\",\"Name\":\"A\"}},{{\"PersonnelNumber\":\"W{page}b\",\"Name\":\"B\"}}]{next}}}";
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class LicenceHandler : HttpMessageHandler
    {
        public int Licence;
        public bool Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            string body;
            if (url.Contains("login.microsoftonline.com")) body = """{"access_token":"tok-app0","expires_in":3600}""";
            else if (Down) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") });
            else
            {
                Licence++;
                body = """{"Success":true,"Valid":true,"ExpiresUtc":"2027-06-30T00:00:00Z","MaxDevices":25,"Customer":"Contoso"}""";
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
