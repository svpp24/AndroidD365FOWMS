// The portal's document pages (Portal/Documents.cs, user 14 Dec 2026): lists from the outbox, creating through it, posting journals.
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Postings;
using HsMobileOps.TokenFunction.Sku;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class DocumentTests
{
    private sealed class FakeD365 : ISkuD365
    {
        public List<string> Calls { get; } = [];
        public List<JsonObject> Requests { get; } = [];
        public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct) => throw new NotSupportedException();
        public Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct)
        {
            Calls.Add(service + "/" + operation);
            Requests.Add(request);
            return Task.FromResult(operation switch
            {
                "createAdjustment" => new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "Journal JN-1 created", ["DocumentNumber"] = "JN-1" },
                "createBreakdown" => new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "Batch order B-1 created", ["DocumentNumber"] = "B-1" },
                "listBreakdowns" => new JsonObject
                {
                    ["Success"] = true,
                    ["RowsJson"] = """[{"ItemId":"PLAN-CARC-DIS","ItemName":"Carcass to primals","BOMId":"FML-CARC-PRIMALS","InputItemId":"RAW-CARC-BEEF-A","InputItemName":"Carcass","InputUnit":"kg","Outputs":[{"ItemId":"PRI-BEEF-CHUCK","ItemName":"Chuck","Unit":"kg","Kind":"Co","PerInput":0.26}]}]""",
                },
                "listBoms" => new JsonObject { ["Success"] = false, ["ErrorCode"] = "INVALID_REQUEST", ["Message"] = "DataAreaId is required" },
                "createTransferOrder" => new JsonObject { ["Success"] = false, ["ErrorCode"] = "WAREHOUSE_NOT_ASSIGNED", ["Message"] = "Not your warehouse", ["DocumentNumber"] = "" },
                "postJournal" => new JsonObject { ["Success"] = true, ["Message"] = "Posted" },
                "journalStatus" => new JsonObject
                {
                    ["Success"] = true,
                    ["RowsJson"] = """[{"JournalId":"JN-1","Exists":true,"Posted":false,"Total":-34.3,"Lines":[{"ItemId":"A","Qty":-1,"CostPrice":41.99,"CostAmount":-41.99,"Component":false}]}]""",
                },
                _ => new JsonObject { ["Success"] = false, ["ErrorCode"] = "NO", ["Message"] = "?" },
            });
        }
    }

    private static async Task<(Documents Docs, Outbox Outbox, FakeD365 D365)> Setup(params string[] modules)
    {
        var d365 = new FakeD365();
        var outbox = new Outbox(new MemoryRows<Posting>(Posting.Columns), d365, NullLogger.Instance);
        var users = new UserDirectory(new MemoryUserStore());
        await users.SaveAsync(new HubUser
        {
            Company = "BSP", UserId = "SUP1", Name = "Supervisor", Active = true, CountSupervisor = true, Warehouses = ["CHFT"],
            Modules = modules.Select(m => new ModuleRight { Module = m, Allowed = true }).ToList(),
        }, default);
        return (new Documents(outbox, d365, users, () => "https://d365"), outbox, d365);
    }

    private static bool Mine(string w) => w == "CHFT";
    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();
    private static JsonElement Json(object? o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task An_adjustment_made_in_the_portal_goes_through_the_outbox_with_the_users_own_rights_and_shows_in_the_list()
    {
        var (docs, outbox, d365) = await Setup("INVENTORY_ADJUSTMENT");
        var body = Body("""{"kind":"adjustment","key":"page-1","warehouseId":"chft","note":"Broken jars","lines":[{"itemId":"a","qty":-1,"locationId":"STOCK"},{"itemId":"","qty":5}]}""");
        var a = await docs.CreateAsync("BSP", "SUP1", body, Mine, default);
        var made = Json(a.Payload);
        Assert.Equal(("Created", "JN-1"), (made.GetProperty("state").GetString(), made.GetProperty("number").GetString()));

        // D365FO got the user's own CallerJson (DeviceId portal) and one line, item upper-cased, quantity signed.
        var sent = d365.Requests.Single(r => r["IdempotencyKey"]?.ToString() == "page-1");
        var caller = JsonNode.Parse(sent["CallerJson"]!.ToString())!;
        Assert.Equal(("SUP1", "portal"), (caller["UserId"]!.ToString(), caller["DeviceId"]!.ToString()));
        Assert.Equal("""[{"LineNumber":1,"ItemId":"A","Qty":-1,"UnitId":"","LocationId":"STOCK","BatchId":"","SerialId":""}]""", sent["LinesJson"]!.ToString());
        Assert.Equal("CHFT", sent["WarehouseId"]!.ToString());

        // Sending the same page key again is the same journal.
        await docs.CreateAsync("BSP", "SUP1", body, Mine, default);
        Assert.Single(d365.Calls, c => c.EndsWith("createAdjustment"));

        var list = Json((await docs.ListAsync("BSP", "adjustment", Mine, "", default)).Payload);
        var row = Assert.Single(list.EnumerateArray());
        Assert.Equal(("JN-1", "Created", "Portal", "CHFT", "Broken jars"), (row.GetProperty("number").GetString(), row.GetProperty("state").GetString(),
            row.GetProperty("from").GetString(), row.GetProperty("warehouse").GetString(), row.GetProperty("note").GetString()));
        // Another store's user sees nothing of it.
        Assert.Empty(Json((await docs.ListAsync("BSP", "adjustment", _ => false, "", default)).Payload).EnumerateArray());
        Assert.Empty(Json((await docs.ListAsync("BSP", "po", Mine, "", default)).Payload).EnumerateArray());

        // The detail asks D365FO for the journal's lines and cost.
        var detail = Json((await docs.DetailAsync("BSP", "page-1", Mine, default)).Payload);
        Assert.Equal(-41.99, detail.GetProperty("journal").GetProperty("lines")[0].GetProperty("costAmount").GetDouble());
    }

    [Fact]
    public async Task Creating_needs_the_module_right_a_user_in_the_company_and_the_warehouse()
    {
        var (docs, _, d365) = await Setup("PO_CREATE");
        var adj = Body("""{"kind":"adjustment","warehouseId":"CHFT","lines":[{"itemId":"A","qty":1}]}""");
        Assert.Equal("NOT_PERMITTED", (await docs.CreateAsync("BSP", "SUP1", adj, Mine, default)).Code);
        Assert.Equal("NO_USER", (await docs.CreateAsync("BSP", "admin", adj, Mine, default)).Code);
        var po = Body("""{"kind":"po","warehouseId":"CHMN","vendorAccount":"V1","lines":[{"itemId":"A","qty":1}]}""");
        Assert.Equal("NO_ACCESS", (await docs.CreateAsync("BSP", "SUP1", po, Mine, default)).Code);
        var noQty = Body("""{"kind":"po","warehouseId":"CHFT","vendorAccount":"V1","lines":[{"itemId":"A","qty":-2}]}""");
        Assert.Equal("INVALID_LINES", (await docs.CreateAsync("BSP", "SUP1", noQty, Mine, default)).Code);
        Assert.Empty(d365.Calls);
    }

    [Fact]
    public async Task D365FOs_refusal_is_shown_with_its_reason()
    {
        var (docs, _, _) = await Setup("TO_CREATE");
        var to = Body("""{"kind":"to","key":"t1","warehouseId":"CHFT","toWarehouseId":"CHMN","lines":[{"itemId":"A","qty":3}]}""");
        var a = Json((await docs.CreateAsync("BSP", "SUP1", to, Mine, default)).Payload);
        Assert.Equal(("Refused", "WAREHOUSE_NOT_ASSIGNED"), (a.GetProperty("state").GetString(), a.GetProperty("errorCode").GetString()));
        var row = Json((await docs.ListAsync("BSP", "to", Mine, "", default)).Payload)[0];
        Assert.Equal(("Refused", "CHMN"), (row.GetProperty("state").GetString(), row.GetProperty("toWarehouse").GetString()));
        Assert.Contains("Not your warehouse", row.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Posting_a_journal_needs_Can_post_journals_and_asks_D365FO()
    {
        var (docs, _, d365) = await Setup("INVENTORY_ADJUSTMENT");
        await docs.CreateAsync("BSP", "SUP1", Body("""{"kind":"adjustment","key":"j1","warehouseId":"CHFT","lines":[{"itemId":"A","qty":2}]}"""), Mine, default);
        Assert.Equal("NO_POST_RIGHT", (await docs.PostAsync("BSP", "j1", false, Mine, default)).Code);
        Assert.Equal("NOT_FOUND", (await docs.PostAsync("BSP", "j1", true, _ => false, default)).Code);
        var ok = await docs.PostAsync("BSP", "j1", true, Mine, default);
        Assert.True(Json(ok.Payload).GetProperty("posted").GetBoolean());
        Assert.Equal("JN-1", d365.Requests.Last()["JournalId"]!.ToString());
    }

    [Fact]
    public async Task A_BOM_journals_own_ingredients_follow_their_item_below_0()
    {
        var (docs, _, d365) = await Setup("BOM_JOURNAL");
        async Task<DocAnswer> Make(string key, string lines) => await docs.CreateAsync("BSP", "SUP1", Body($$"""{"kind":"bom","key":"{{key}}","warehouseId":"CHFT","lines":{{lines}}}"""), Mine, default);
        Assert.Equal(200, (await Make("k1", """[{"itemId":"fg1","qty":10},{"itemId":"rm1","qty":-2.5,"locationId":"STOCK"},{"itemId":"rm2","qty":-1},{"itemId":"kit","qty":3}]""")).Status);
        var sent = JsonNode.Parse(d365.Requests.Single(r => r["IdempotencyKey"]?.ToString() == "k1")["LinesJson"]!.ToString())!.AsArray();
        Assert.Equal(["FG1:10", "RM1:-2.5", "RM2:-1", "KIT:3"], sent.Select(l => $"{l!["ItemId"]}:{l["Qty"]}"));
        Assert.Equal("STOCK", sent[1]!["LocationId"]!.ToString());
        // An ingredient with nothing made before it, the item itself, no quantity.
        Assert.Equal("INVALID_LINES", (await Make("k2", """[{"itemId":"RM1","qty":-1},{"itemId":"FG1","qty":1}]""")).Code);
        Assert.Contains("of itself", (await Make("k3", """[{"itemId":"FG1","qty":1},{"itemId":"fg1","qty":-1}]""")).Message);
        Assert.Equal("INVALID_LINES", (await Make("k4", """[{"itemId":"FG1","qty":1},{"itemId":"RM1","qty":0}]""")).Code);
        // Only a BOM journal has them.
        var po = Body("""{"kind":"breakdown","warehouseId":"CHFT","itemId":"F","lines":[{"itemId":"A","qty":1},{"itemId":"B","qty":-1}]}""");
        Assert.NotEqual(200, (await docs.CreateAsync("BSP", "SUP1", po, Mine, default)).Status);
    }

    [Fact]
    public async Task A_breakdown_sends_the_formulas_item_and_lists_with_it()
    {
        var (docs, _, d365) = await Setup("BREAKDOWN");
        var noItem = Body("""{"kind":"breakdown","warehouseId":"CHFT","lines":[{"itemId":"RAW-CARC-BEEF-A","qty":250}]}""");
        Assert.Equal("INVALID_REQUEST", (await docs.CreateAsync("BSP", "SUP1", noItem, Mine, default)).Code);
        var body = Body("""{"kind":"breakdown","key":"b1","warehouseId":"CHFT","itemId":"plan-carc-dis","lines":[{"itemId":"RAW-CARC-BEEF-A","qty":250},{"itemId":"PRI-BEEF-CHUCK","qty":64.5}]}""");
        var made = Json((await docs.CreateAsync("BSP", "SUP1", body, Mine, default)).Payload);
        Assert.Equal(("Created", "B-1"), (made.GetProperty("state").GetString(), made.GetProperty("number").GetString()));
        var sent = d365.Requests.Single(r => r["IdempotencyKey"]?.ToString() == "b1");
        Assert.Equal(("PLAN-CARC-DIS", "CHFT"), (sent["ItemId"]!.ToString(), sent["WarehouseId"]!.ToString()));
        var row = Assert.Single(Json((await docs.ListAsync("BSP", "breakdown", Mine, "", default)).Payload).EnumerateArray());
        Assert.Equal("PLAN-CARC-DIS", row.GetProperty("item").GetString());

        var pick = Json((await docs.PickAsync("BSP", "breakdowns", new Dictionary<string, string> { ["warehouse"] = "CHFT" }, Mine, default)).Payload);
        Assert.Equal(0.26, pick[0].GetProperty("outputs")[0].GetProperty("perInput").GetDouble());
        // D365FO's refusal is told as a refusal, not as "did not answer".
        var boms = await docs.PickAsync("BSP", "boms", new Dictionary<string, string> { ["warehouse"] = "CHFT" }, Mine, default);
        Assert.Equal(("D365_REFUSED", "DataAreaId is required"), (boms.Code, boms.Message));
    }

    [Fact]
    public void The_new_journal_operations_reach_the_outbox_through_the_gateway()
    {
        Assert.True(Outbox.Handles("HSMobileOpsInventJournalSvc/createAdjustment"));
        Assert.True(Outbox.Handles("HSMobileOpsInventJournalSvc/createBomJournal"));
        Assert.True(Gateway.Allowed("services", "HSMobileOpsServiceGroup/HSMobileOpsInventJournalSvc/listBoms"));
        Assert.True(Outbox.Handles("HSMobileOpsInventJournalSvc/createBreakdown"));
        Assert.True(Gateway.Allowed("services", "HSMobileOpsServiceGroup/HSMobileOpsInventJournalSvc/listBreakdowns"));
        Assert.False(Gateway.Allowed("services", "HSMobileOpsServiceGroup/HSMobileOpsInventJournalSvc/postJournal"));
        Assert.Contains("BOM_JOURNAL", HubAdmin.Modules);
    }
}
