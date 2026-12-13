// Plan step 3: the open-order answers kept in the middleware (Orders/OrderCopy.cs).
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Orders;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class OrderCopyTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
    private static DateTimeOffset At(long s) => DateTimeOffset.FromUnixTimeSeconds(s);

    private sealed class FakeD365 : ISkuD365
    {
        public List<string> Calls { get; } = [];
        public bool Down { get; set; }
        public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct) => throw new NotSupportedException();
        public Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct)
        {
            Calls.Add(service + "/" + operation + " " + request["PurchId"]);
            if (Down) throw new HttpRequestException("down");
            return Task.FromResult(new JsonObject { ["Success"] = true, ["Read"] = Calls.Count });
        }
    }

    private static GatewayRequest Post(string session, string path, string body) =>
        new("POST", "services", "HSMobileOpsServiceGroup/" + path, "", "Bearer " + session,
            new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            new MemoryStream(Encoding.UTF8.GetBytes(body)), "https://hsmo.azurewebsites.net");

    [Fact]
    public async Task An_order_is_read_once_kept_five_minutes_and_answered_from_the_copy_when_D365FO_is_down()
    {
        var cloud = new FakeCloud();
        var tokens = Fixture.Service(cloud);
        var device = new Device("dev-1");
        await tokens.RegisterAsync(device.RegisterBody("GOODCODE"));
        var sessions = new SessionTokens(Key);
        var session = (await tokens.SessionAsync(device.SessionBody(), sessions)).Body["session"]!.GetValue<string>();
        var now = Fixture.Now;
        var copy = new OrderCopy(new MemoryBlobs(), new FakeD365(), NullLogger.Instance, () => At(now));
        var gw = new Gateway(tokens, sessions, new HttpClient(cloud), NullLogger.Instance, () => At(now), orders: copy);
        const string po = "HSMobileOpsReceivingSvc/getPurchaseOrder";
        const string body = """{"_request":{"DataAreaId":"bsp","PurchId":"PO-1"}}""";

        Assert.Equal(200, (await gw.ForwardAsync(Post(session, po, body), default)).Status);
        // Same order, another letter case: from the copy.
        var again = await gw.ForwardAsync(Post(session, po, """{"_request":{"DataAreaId":"BSP","PurchId":"po-1"}}"""), default);
        Assert.Equal(200, again.Status);
        Assert.Single(cloud.GatewayCalls);
        Assert.False(again.Headers.ContainsKey("X-HSMO-Copy"));

        now += 300;                                         // 5 minutes: asked again
        await gw.ForwardAsync(Post(session, po, body), default);
        Assert.Equal(2, cloud.GatewayCalls.Count);

        now += 300;
        cloud.Down = true;                                  // D365FO down: the last copy, marked stale
        var stale = await gw.ForwardAsync(Post(session, po, body), default);
        Assert.Equal(200, stale.Status);
        Assert.StartsWith("stale", stale.Headers["X-HSMO-Copy"]);
        Assert.True(JsonNode.Parse(stale.Body)!["Success"]!.GetValue<bool>());

        // An order never read: D365FO's own answer (503), nothing invented.
        var unknown = await gw.ForwardAsync(Post(session, po, """{"_request":{"DataAreaId":"bsp","PurchId":"PO-2"}}"""), default);
        Assert.Equal(503, unknown.Status);
    }

    [Fact]
    public async Task Refusals_are_not_kept_and_the_warm_up_reads_what_was_asked_one_at_a_time()
    {
        Assert.False(OrderCopy.Succeeded(Encoding.UTF8.GetBytes("""{"Success":false,"ErrorCode":"NOT_FOUND"}""")));
        Assert.False(OrderCopy.Succeeded(Encoding.UTF8.GetBytes("not json")));
        var now = Fixture.Now;
        var d365 = new FakeD365();
        var blobs = new MemoryBlobs();
        var copy = new OrderCopy(blobs, d365, NullLogger.Instance, () => At(now));
        var ok = Encoding.UTF8.GetBytes("""{"Success":true}""");
        JsonObject Req(string po) => new() { ["DataAreaId"] = "bsp", ["PurchId"] = po, ["CallerJson"] = "{}" };
        foreach (var po in new[] { "PO-1", "PO-2" })
            await copy.PutAsync(OrderCopy.Key("https://d365", "HSMobileOpsReceivingSvc/getPurchaseOrder", Req(po)), "https://d365", "HSMobileOpsReceivingSvc/getPurchaseOrder", Req(po), ok, default);
        // Per worker: kept, never read in the background.
        await copy.PutAsync(OrderCopy.Key("https://d365", "HSMobileOpsOrderCreateSvc/getPurchaseOrder", Req("PO-3")), "https://d365", "HSMobileOpsOrderCreateSvc/getPurchaseOrder", Req("PO-3"), ok, default);
        Assert.False(await copy.PutAsync("x", "https://d365", "HSMobileOpsReceivingSvc/getPurchaseOrder", Req("PO-9"), Encoding.UTF8.GetBytes("""{"Success":false}"""), default));

        Assert.Equal(0, await copy.RefreshAsync(TimeSpan.FromMinutes(4), default)); // all fresh
        now += 301;
        Assert.Equal(2, await copy.RefreshAsync(TimeSpan.FromMinutes(4), default));
        Assert.Equal(["HSMobileOpsReceivingSvc/getPurchaseOrder PO-1", "HSMobileOpsReceivingSvc/getPurchaseOrder PO-2"], d365.Calls.Order().ToList());

        // After a posting to PO-1, its answers are asked again at the next look.
        var key1 = OrderCopy.Key("https://d365", "HSMobileOpsReceivingSvc/getPurchaseOrder", Req("PO-1"));
        Assert.True(copy.IsFresh((await copy.GetAsync(key1, default))!));
        await copy.ChangedAsync("BSP", "po-1", default);
        Assert.False(copy.IsFresh((await copy.GetAsync(key1, default))!));

        // D365FO down: the warm-up stops and the copy stays.
        d365.Down = true;
        now += 301;
        Assert.Equal(0, await copy.RefreshAsync(TimeSpan.FromMinutes(4), default));
        Assert.NotNull(await copy.GetAsync(key1, default));

        // Not asked for a week: forgotten.
        now += 8 * 86400;
        d365.Down = false;
        await copy.RefreshAsync(TimeSpan.FromMinutes(4), default);
        Assert.Null(await copy.GetAsync(key1, default));
    }
}
