// The middleware session and the gateway (Session.cs, Gateway.cs). Entra ID and D365FO are fakes.
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class GatewayTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
    private static DateTimeOffset At(long s) => DateTimeOffset.FromUnixTimeSeconds(s);

    private static async Task<(FakeCloud Cloud, TokenService Tokens, SessionTokens Sessions, string Session)> SetUp(string deviceId = "dev-1")
    {
        var cloud = new FakeCloud();
        var tokens = Fixture.Service(cloud);
        var device = new Device(deviceId);
        await tokens.RegisterAsync(device.RegisterBody("GOODCODE"));
        var sessions = new SessionTokens(Key);
        var answer = await tokens.SessionAsync(device.SessionBody(), sessions);
        Assert.Equal(200, answer.HttpStatus);
        Assert.Equal(3600, answer.Body["expires_in"]!.GetValue<long>());
        return (cloud, tokens, sessions, answer.Body["session"]!.GetValue<string>());
    }

    private static Gateway Gw(FakeCloud cloud, TokenService tokens, SessionTokens sessions, long now = Fixture.Now) =>
        new(tokens, sessions, new HttpClient(cloud), NullLogger.Instance, () => At(now));

    private static GatewayRequest Post(string session, string path, string body = """{"_request":{"ItemId":"40115"}}""") =>
        new("POST", "services", path, "", "Bearer " + session,
            new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            new MemoryStream(Encoding.UTF8.GetBytes(body)), "https://hsmo.azurewebsites.net");

    [Fact]
    public void A_session_checks_out_until_it_expires_and_not_after_tampering()
    {
        var sessions = new SessionTokens(Key);
        var (token, expires) = sessions.Issue("dev-1", Fixture.D365, At(Fixture.Now));
        Assert.Equal(At(Fixture.Now + 3600), expires);
        var s = sessions.Check(token, At(Fixture.Now + 3599));
        Assert.Equal(("dev-1", Fixture.D365), (s!.DeviceId, s.Resource));
        Assert.Null(sessions.Check(token, At(Fixture.Now + 3600)));                 // expired
        Assert.Null(sessions.Check(token[..^2] + "AA", At(Fixture.Now)));           // signature changed
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"d":"dev-9","r":"x","e":9999999999}""")).TrimEnd('=') + token[token.IndexOf('.')..];
        Assert.Null(sessions.Check(forged, At(Fixture.Now)));                       // payload changed
        Assert.Null(new SessionTokens(Convert.ToBase64String(new byte[32])).Check(token, At(Fixture.Now))); // other key
        Assert.Null(sessions.Check("", At(Fixture.Now)));
        Assert.Null(sessions.Check("no-dot", At(Fixture.Now)));
        Assert.Throws<ArgumentException>(() => new SessionTokens("c2hvcnQ="));     // too short
    }

    [Fact]
    public async Task A_session_needs_the_device_key_like_a_token()
    {
        var cloud = new FakeCloud();
        var tokens = Fixture.Service(cloud);
        var device = new Device("dev-1");
        await tokens.RegisterAsync(device.RegisterBody("GOODCODE"));
        var sessions = new SessionTokens(Key);
        var stranger = new Device("dev-1"); // same ID, other key
        Assert.Equal("BAD_SIGNATURE", (await tokens.SessionAsync(stranger.SessionBody(), sessions)).Body["errorCode"]!.GetValue<string>());
        // A signature over other text (a backup's) is not a session signature.
        var wrongText = device.SessionBody("t9");
        wrongText["signature"] = device.Sign(Protocol.BackupText("dev-1", Fixture.D365, Fixture.Now, "t9", "dev-1", "bsp", "[]"));
        Assert.Equal("BAD_SIGNATURE", (await tokens.SessionAsync(wrongText, sessions)).Body["errorCode"]!.GetValue<string>());
        Assert.Equal(200, (await tokens.SessionAsync(device.SessionBody("s2"), sessions)).HttpStatus);
        Assert.Equal("REPLAY", (await tokens.SessionAsync(device.SessionBody("s2"), sessions)).Body["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_gateway_passes_a_service_call_on_with_the_app_token()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var answer = await Gw(cloud, tokens, sessions).ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand"), default);
        Assert.Equal(200, answer.Status);
        var echo = JsonNode.Parse(answer.Body)!["Echo"]!;
        Assert.Equal("40115", echo["ItemId"]!.GetValue<string>());
        // No worker named: the empty caller, with the device.
        Assert.Equal("""{"UserId":"","Active":false,"DeviceId":"dev-1"}""", echo["CallerJson"]!.GetValue<string>());
        Assert.Equal("POST " + Fixture.D365 + "/api/services/HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand", cloud.GatewayCalls.Single());
        Assert.StartsWith("application/json", answer.Headers["Content-Type"]);
    }

    [Fact]
    public async Task Live_stock_answers_are_kept_ten_seconds_and_identical_questions_share_one_call()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var now = Fixture.Now;
        var gw = new Gateway(tokens, sessions, new HttpClient(cloud), NullLogger.Instance, () => At(now));
        const string path = "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand";
        Assert.Equal(200, (await gw.ForwardAsync(Post(session, path), default)).Status);
        Assert.Equal(200, (await gw.ForwardAsync(Post(session, path), default)).Status);           // repeat scan: kept
        Assert.Single(cloud.GatewayCalls);
        await gw.ForwardAsync(Post(session, path, """{"_request":{"ItemId":"40116"}}"""), default); // another item: asked
        Assert.Equal(2, cloud.GatewayCalls.Count);
        now += 10;                                                                                    // kept 10 s only
        await gw.ForwardAsync(Post(session, path), default);
        Assert.Equal(3, cloud.GatewayCalls.Count);
        // Not a live operation: never kept.
        await gw.ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsReceivingSvc/getPurchaseOrder"), default);
        await gw.ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsReceivingSvc/getPurchaseOrder"), default);
        Assert.Equal(5, cloud.GatewayCalls.Count);
    }

    [Fact]
    public async Task The_gateway_refuses_without_a_good_session_or_outside_the_allow_list()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var gw = Gw(cloud, tokens, sessions);
        Assert.Equal(401, (await gw.ForwardAsync(Post("", "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand"), default)).Status);
        Assert.Equal(401, (await gw.ForwardAsync(Post(session + "x", "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand"), default)).Status);
        Assert.Equal(401, (await Gw(cloud, tokens, sessions, Fixture.Now + 4000).ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand"), default)).Status);
        Assert.Equal(404, (await gw.ForwardAsync(Post(session, "SysOtherGroup/Svc/op"), default)).Status);
        Assert.Equal(404, (await gw.ForwardAsync(Post(session, "HSMobileOpsServiceGroup/../x/op"), default)).Status);
        Assert.Empty(cloud.GatewayCalls);
    }

    [Theory]
    // What the app calls (its Retrofit @POST paths) and the hub's own operations.
    [InlineData("HSMobileOpsCountControlSvc/getCountControl", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountStageSvc/submitLines", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountSupervisorSvc/postJournal", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountTaskSvc/claimJournal", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountingSvc/importCounts", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsDmfSvc/exportToPackage", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsInquirySvc/getOnHand", true)]
    [InlineData("HSMobileOpsItemSvc/getItem", true)]
    [InlineData("HSMobileOpsOrderCreateSvc/createPurchaseOrder", true)]
    [InlineData("HSMobileOpsPostingSvc/postProductReceipt", true)]
    [InlineData("HSMobileOpsPriceCheckSvc/checkPrice", true)]
    [InlineData("HSMobileOpsPurchListSvc/getOpenOrders", true)]
    [InlineData("HSMobileOpsReceivingSvc/getPurchaseOrder", true)]
    [InlineData("HSMobileOpsSearchSvc/search", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsSkuPageSvc/getSkuPage", true)]
    [InlineData("HSMobileOpsTransferListSvc/listTransferOrders", true)]
    [InlineData("HSMobileOpsTransferSvc/getTransferOrder", true)]
    [InlineData("HSMobileOpsUnitSvc/getItemUnits", true)]
    [InlineData("HSMobileOpsCountRequestSvc/listCounts", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountRequestSvc/listCategories", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountRequestSvc/getCountItems", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountRequestSvc/getCountResults", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsCountRequestSvc/createCount", false)]   // removed 1 Dec 2026
    [InlineData("HSMobileOpsLicenseSvc/getLicense", true)]
    [InlineData("HSMobileOpsLicenseSvc/registerDevice", true)]   // answered by the hub
    [InlineData("HSMobileOpsUserSvc/signIn", true)]              // answered by the hub
    [InlineData("HSMobileOpsSessionSvc/checkSession", true)]     // answered by the hub
    [InlineData("HSMobileOpsOrderCreateSvc/getModulePermissions", true)] // answered by the hub
    [InlineData("HSMobileOpsCountBinSvc/listCounts", true)]      // bin counts, answered by the middleware
    // The middleware's own services and the hazard operations: never from a device.
    [InlineData("HSMobileOpsMiddlewareSvc/licenceStatus", false)]
    [InlineData("HSMobileOpsMiddlewareSvc/exportTable", false)]
    [InlineData("HSMobileOpsCountJournalSvc/createJournal", false)]
    [InlineData("HSMobileOpsDeviceSetupSvc/registerDeviceKey", false)]
    [InlineData("HSMobileOpsDeviceSetupSvc/getDeviceKey", false)]
    [InlineData("HSMobileOpsCountRequestSvc/createHazardCount", false)]
    [InlineData("HSMobileOpsCountRequestSvc/cancelHazardCount", false)]
    [InlineData("HSMobileOpsCountRequestSvc/getHazardCountStatus", false)]
    [InlineData("HSMobileOpsUserSvc/somethingNew", false)]
    [InlineData("HSMobileOpsSomeNewSvc/op", false)]
    [InlineData("HSMobileOpsInquirySvc/", false)]
    [InlineData("HSMobileOpsInquirySvc/get%2FOnHand", false)]
    public void The_service_allow_list(string path, bool allowed) =>
        Assert.Equal(allowed, Gateway.Allowed("services", "HSMobileOpsServiceGroup/" + path));

    [Fact]
    public async Task Services_off_the_list_never_reach_D365FO()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var gw = Gw(cloud, tokens, sessions);
        foreach (var path in new[] { "HSMobileOpsMiddlewareSvc/licenceStatus", "HSMobileOpsCountJournalSvc/createJournal",
                     "HSMobileOpsDeviceSetupSvc/registerDeviceKey", "HSMobileOpsCountRequestSvc/createHazardCount" })
        {
            var answer = await gw.ForwardAsync(Post(session, "HSMobileOpsServiceGroup/" + path), default);
            Assert.Equal((404, "NOT_ALLOWED"), (answer.Status, JsonNode.Parse(answer.Body)!["ErrorCode"]!.GetValue<string>()));
        }
        Assert.Empty(cloud.GatewayCalls);
    }

    [Fact]
    public void The_allow_list()
    {
        Assert.True(Gateway.Allowed("services", "HSMobileOpsServiceGroup/HSMobileOpsUserSvc/signIn"));
        Assert.False(Gateway.Allowed("services", "HSMobileOpsServiceGroup/HSMobileOpsUserSvc"));
        Assert.False(Gateway.Allowed("services", "HSMobileOpsServiceGroup/A/b/c"));
        Assert.False(Gateway.Allowed("services", "OtherGroup/HSMobileOpsInquirySvc/getOnHand"));
        Assert.True(Gateway.Allowed("data", "Warehouses"));
        Assert.True(Gateway.Allowed("data", "PurchaseOrderHeadersV2(dataAreaId='bsp',PurchaseOrderNumber='1')"));
        Assert.False(Gateway.Allowed("data", "CustomersV3"));
        Assert.False(Gateway.Allowed("data", "$batch"));
        Assert.False(Gateway.Allowed("other", "Warehouses"));
    }

    [Fact]
    public async Task OData_next_links_come_back_through_the_gateway()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var answer = await Gw(cloud, tokens, sessions).ForwardAsync(new GatewayRequest("GET", "data", "Warehouses", "?$top=1",
            "Bearer " + session, new Dictionary<string, string>(), null, "https://hsmo.azurewebsites.net"), default);
        Assert.Equal(200, answer.Status);
        Assert.Equal("https://hsmo.azurewebsites.net/api/data/Warehouses?$skiptoken=2",
            JsonNode.Parse(answer.Body)!["@odata.nextLink"]!.GetValue<string>());
        Assert.Equal("GET " + Fixture.D365 + "/data/Warehouses?$top=1", cloud.GatewayCalls.Single());
    }

    [Fact]
    public async Task D365FO_answers_pass_back_unchanged_and_a_deactivated_device_is_stopped()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var busy = await Gw(cloud, tokens, sessions).ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsPostingSvc/pickTransferLine"), default);
        Assert.Equal(429, busy.Status);
        Assert.Equal("7", busy.Headers["Retry-After"]);
        // Plan step 7: an operation not named is refused, a D365FO service is no longer passed on whole.
        Assert.Equal(404, (await Gw(cloud, tokens, sessions).ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/busy"), default)).Status);
        // Deactivated in the portal: refused, session or not.
        cloud.Hub.Deactivate("dev-1");
        var later = Fixture.Now + 31;
        var lateTokens = Fixture.Service(cloud, clock: () => At(later));
        var refused = await new Gateway(lateTokens, sessions, new HttpClient(cloud), NullLogger.Instance, () => At(later))
            .ForwardAsync(Post(session, "HSMobileOpsServiceGroup/HSMobileOpsInquirySvc/getOnHand"), default);
        Assert.Equal(403, refused.Status);
        Assert.Equal("DEVICE_INACTIVE", JsonNode.Parse(refused.Body)!["ErrorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bin_counts_are_answered_by_the_middleware_not_passed_on()
    {
        var (cloud, tokens, sessions, session) = await SetUp();
        var store = new Counting.MemoryCountStore();
        var svc = new Counting.CountService(store, new FakeD365Counting(), NullLogger.Instance);
        await svc.CreateAsync(Fixture.D365, "BSP", "S0104", Counting.CountTypes.Hazard, "", "test", null, [new Counting.BinInput("F01")], true, new Counting.Actor("SAHMED", "Portal"), default);
        var gw = new Gateway(tokens, sessions, new HttpClient(cloud), NullLogger.Instance, () => At(Fixture.Now), new Counting.CountBinApi(svc));
        var list = await gw.ForwardAsync(Post(session, Counting.CountBinApi.Prefix + "listCounts", """{"_request":{"DataAreaId":"bsp","UserName":"002","WarehouseId":"S0104"}}"""), default);
        Assert.Equal(200, list.Status);
        var payload = JsonNode.Parse(JsonNode.Parse(list.Body)!["PayloadJson"]!.GetValue<string>())!.AsArray();
        Assert.Equal("S0104-C-0001", payload.Single()!["CountId"]!.GetValue<string>());
        var submitBody = new JsonObject { ["_request"] = new JsonObject
        {
            ["DataAreaId"] = "bsp", ["UserName"] = "002", ["CountId"] = "S0104-C-0001", ["BinId"] = "F01", ["SubmissionId"] = "x1",
            ["Empty"] = false, ["LinesJson"] = """[{"ItemId":"40115","Quantity":11}]""",
        } }.ToJsonString();
        var submit = await gw.ForwardAsync(Post(session, Counting.CountBinApi.Prefix + "submitBin", submitBody), default);
        Assert.True(JsonNode.Parse(submit.Body)!["Success"]!.GetValue<bool>(), Encoding.UTF8.GetString(submit.Body));
        var bin = (await svc.ViewAsync("BSP", "S0104-C-0001", default))!.Bins.Single();
        Assert.Equal("dev-1", bin.Versions.Single().DeviceId);      // from the session, not the body
        Assert.Empty(cloud.GatewayCalls);                             // nothing went to D365FO
    }
}
