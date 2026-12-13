// Plan steps 5-6: postings and order creations through the middleware's outbox (Postings/Outbox.cs).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Postings;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class OutboxTests
{
    private static DateTimeOffset At(long s) => DateTimeOffset.FromUnixTimeSeconds(s);
    private const string Receipt = "HSMobileOpsPostingSvc/postProductReceipt";

    private sealed class FakeD365 : ISkuD365
    {
        public List<string> Calls { get; } = [];
        public bool Down { get; set; }
        public Func<string, JsonObject, JsonObject>? Answer { get; set; }
        public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct) => throw new NotSupportedException();
        public Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct)
        {
            Calls.Add(operation + " " + (request["IdempotencyKey"] ?? request["IdempotencyKeys"]) + (request["ProcessNow"] is { } n ? " now=" + n : ""));
            if (Down) throw new HttpRequestException("down");
            return Task.FromResult(Answer?.Invoke(operation, request) ?? new JsonObject { ["Success"] = true, ["QueueStatus"] = "Pending" });
        }
    }

    private static JsonObject Post(string key, string po = "PO-1", bool processNow = true) => new()
    {
        ["DataAreaId"] = "bsp", ["IdempotencyKey"] = key, ["SourceId"] = po, ["UserName"] = "T01", ["ProcessNow"] = processNow,
        ["LinesJson"] = """[{"LineNumber":1,"ItemId":"A","Quantity":2}]""", ["CallerJson"] = "{}",
    };

    [Fact]
    public async Task A_receipt_is_saved_answered_at_once_handed_over_without_waiting_and_its_outcome_comes_back()
    {
        var now = Fixture.Now;
        var d365 = new FakeD365();
        var outbox = new Outbox(new MemoryRows<Posting>(Posting.Columns), d365, NullLogger.Instance, clock: () => At(now));

        var first = await outbox.HandleAsync("https://d365", Receipt, Post("k1"), default);
        Assert.True(first["Success"]!.GetValue<bool>());
        Assert.Equal("Pending", first["QueueStatus"]!.ToString());
        await outbox.Idle();
        // Handed over once, staged only: D365FO posts it in its own batch.
        Assert.Equal(["postProductReceipt k1 now=false"], d365.Calls);

        // A resend of the same key is the same posting, never a second one.
        var again = await outbox.HandleAsync("https://d365", Receipt, Post("k1"), default);
        await outbox.Idle();
        Assert.Equal("Processing", again["QueueStatus"]!.ToString());
        Assert.Single(d365.Calls);

        // D365FO reports the GRN (signed with the middleware's key).
        var key = RandomNumberGenerator.GetBytes(32);
        var report = $$"""{"Company":"BSP","IdempotencyKey":"k1","Status":"Registered","GrnId":"GRN-7","ErrorMessage":"","Utc":"{{At(now):o}}"}""";
        Assert.Equal(401, (await outbox.ReportAsync(key, report, "bad", default)).Status);
        var sig = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(report)));
        Assert.Equal(200, (await outbox.ReportAsync(key, report, sig, default)).Status);
        var stale = report.Replace(At(now).ToString("o"), At(now - 3600).ToString("o"));
        Assert.Equal(400, (await outbox.ReportAsync(key, stale, Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(stale))), default)).Status);

        var status = await outbox.HandleAsync("https://d365", "HSMobileOpsPostingSvc/getQueueStatus", new JsonObject { ["DataAreaId"] = "bsp", ["IdempotencyKeys"] = "k1" }, default);
        var row = status["Rows"]![0]!;
        Assert.Equal(("Registered", "GRN-7", "PO-1", "Registration", 1), (row["Status"]!.ToString(), row["GrnId"]!.ToString(), row["SourceId"]!.ToString(), row["DocumentType"]!.ToString(), row["LineCount"]!.GetValue<int>()));
        Assert.EndsWith("Z", row["ReceivedUtc"]!.ToString());
    }

    [Fact]
    public async Task D365FO_down_keeps_postings_waiting_and_a_refusal_or_an_unheard_posting_is_settled()
    {
        var now = Fixture.Now;
        var d365 = new FakeD365 { Down = true };
        var outbox = new Outbox(new MemoryRows<Posting>(Posting.Columns), d365, NullLogger.Instance, clock: () => At(now));
        await outbox.HandleAsync("https://d365", Receipt, Post("k1"), default);
        await outbox.Idle();
        Assert.Single(d365.Calls);
        Assert.Equal(0, await outbox.SweepAsync(["BSP"], default) - 0); // not due yet (1 minute)
        Assert.Single(d365.Calls);

        // D365FO back; the next try hands it over, and it refuses the second posting at staging.
        d365.Down = false;
        d365.Answer = (op, r) => op == "getQueueStatus"
            ? new JsonObject { ["Success"] = true, ["Rows"] = new JsonArray(new JsonObject { ["IdempotencyKey"] = "k1", ["Status"] = "Registered", ["GrnId"] = "GRN-9" }) }
            : r["IdempotencyKey"]!.ToString() == "k2"
                ? new JsonObject { ["Success"] = true, ["QueueStatus"] = "Failed", ["QueueMessage"] = "Only 1 left to receive." }
                : new JsonObject { ["Success"] = true, ["QueueStatus"] = "Pending" };
        now += 60;
        await outbox.SweepAsync(["BSP"], default);
        var refused = await outbox.HandleAsync("https://d365", Receipt, Post("k2"), default);
        await outbox.Idle();
        var k2 = await outbox.HandleAsync("https://d365", Receipt, Post("k2"), default);
        Assert.Equal(("Failed", "Only 1 left to receive."), (k2["QueueStatus"]!.ToString(), k2["QueueMessage"]!.ToString()));

        // No report about k1 after 2 minutes: D365FO is asked.
        now += 120;
        await outbox.SweepAsync(["BSP"], default);
        var status = await outbox.HandleAsync("https://d365", "HSMobileOpsPostingSvc/getQueueStatus", new JsonObject { ["DataAreaId"] = "bsp" }, default);
        var rows = status["Rows"]!.AsArray().ToDictionary(r => r!["IdempotencyKey"]!.ToString(), r => r!["Status"]!.ToString());
        Assert.Equal("Registered", rows["k1"]);
        Assert.Equal("Failed", rows["k2"]);

        // The worker sends the refused one again: D365FO checks it again under the same key.
        d365.Answer = (op, r) => new JsonObject { ["Success"] = true, ["QueueStatus"] = "Pending" };
        var resent = Post("k2");
        resent["Resubmit"] = true;
        Assert.Equal("Pending", (await outbox.HandleAsync("https://d365", Receipt, resent, default))["QueueStatus"]!.ToString());
        await outbox.Idle();
        Assert.Contains(d365.Calls, c => c.StartsWith("postProductReceipt k2"));
    }

    [Fact]
    public async Task An_order_creation_answers_retry_until_D365FO_has_answered_then_its_own_answer()
    {
        var now = Fixture.Now;
        var d365 = new FakeD365
        {
            Answer = (op, r) => new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["DocumentNumber"] = "PO-100", ["OrderTotal"] = 12.5 },
        };
        var outbox = new Outbox(new MemoryRows<Posting>(Posting.Columns), d365, NullLogger.Instance, clock: () => At(now));
        var request = new JsonObject { ["DataAreaId"] = "bsp", ["IdempotencyKey"] = "o1", ["VendorAccount"] = "V1", ["WarehouseId"] = "W1", ["CallerJson"] = "{}" };
        var first = await outbox.HandleAsync("https://d365", "HSMobileOpsOrderCreateSvc/createPurchaseOrder", request, default);
        Assert.Equal((false, "RETRY"), (first["Success"]!.GetValue<bool>(), first["ErrorCode"]!.ToString()));
        await outbox.Idle();
        var done = await outbox.HandleAsync("https://d365", "HSMobileOpsOrderCreateSvc/createPurchaseOrder", request, default);
        Assert.Equal(("PO-100", 12.5), (done["DocumentNumber"]!.ToString(), done["OrderTotal"]!.GetValue<double>()));
        Assert.Single(d365.Calls);

        // A refusal is D365FO's own, passed on as it is.
        d365.Answer = (op, r) => new JsonObject { ["Success"] = false, ["ErrorCode"] = "VENDOR_ON_HOLD", ["Message"] = "On hold" };
        request["IdempotencyKey"] = "o2";
        await outbox.HandleAsync("https://d365", "HSMobileOpsOrderCreateSvc/createPurchaseOrder", request, default);
        await outbox.Idle();
        Assert.Equal("VENDOR_ON_HOLD", (await outbox.HandleAsync("https://d365", "HSMobileOpsOrderCreateSvc/createPurchaseOrder", request, default))["ErrorCode"]!.ToString());
    }
}
