// The item sync (Sku/): the middleware reads D365FO (a fake here), keeps a copy, cuts store
// snapshots and serves handhelds. Storage in memory.
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

/// <summary>D365FO's getSkuPage feeds over in-memory tables, paged as D365FO pages them.</summary>
internal sealed class FakeSkuD365 : ISkuD365
{
    public readonly List<(string Feed, JsonObject Request)> Calls = [];
    public string Now = "2026-12-01T10:00:00";
    public string Today = "2026-12-01";
    /// <summary>itemId -> [name, active, category, modified]</summary>
    public readonly SortedDictionary<string, (string Name, bool Active, string Category, string Modified)> Items = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>recId -> barcode, item, blocked, modified</summary>
    public readonly SortedDictionary<long, (string Barcode, string Item, bool Blocked, string Modified)> Barcodes = [];
    public readonly SortedDictionary<long, (string Item, string Size)> Variants = [];
    public readonly Dictionary<string, List<string>> Stores = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, List<(long RecId, string Item, string From, string To)>> Assortments = [];
    public int ThrottleAfter = int.MaxValue;
    /// <summary>Row versions: (version, table, item). Null: an older D365FO, which does not know the feeds.</summary>
    public List<(long Version, string Table, string Item)>? Versions;
    public long SafePoint = 1000;
    /// <summary>The Inventory hub's switched-on stores; its item list is Stores["~HUB"]. Blank: no hub.</summary>
    public string HubStores = "";
    private static JsonObject Hubbed(JsonObject page) { page["Scope"] = "~HUB"; return page; }
    public string Database = "2025-08-21T07:01:26";
    /// <summary>Called before a feed is answered (".../items": asked for given items): a change made while a read runs, or an error.</summary>
    public Action<string>? Before;

    public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct)
    {
        var feed = request["Feed"]?.ToString() ?? "";
        lock (Calls)
        {
            Calls.Add((feed, (JsonObject)request.DeepClone()));
            if (Calls.Count > ThrottleAfter) throw new ThrottledException(30);
        }
        Before?.Invoke(request.ContainsKey("ItemIdsJson") ? feed + "/items" : feed);
        var after = request["AfterKey"]?.ToString() ?? "";
        var upTo = "";
        if (after.Contains("..")) { upTo = after[(after.IndexOf("..") + 2)..]; after = after[..after.IndexOf("..")]; }
        bool Within(object key) => upTo.Length == 0 || (key is long l ? l <= long.Parse(upTo) : string.Compare(key.ToString(), upTo, StringComparison.OrdinalIgnoreCase) <= 0);
        var since = request["ChangedSinceUtc"]?.ToString() ?? "";
        var asked = request["ItemIdsJson"] is { } ids ? JsonNode.Parse(ids.ToString())!.AsArray().Select(x => x!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (asked is not null) since = "1900-01-02T00:00:00";
        var size = int.TryParse(request["PageSize"]?.ToString(), out var s) && s > 0 ? s : 2000;
        var wh = request["Warehouse"]?.ToString() ?? "";
        var scope = Stores.ContainsKey(wh) && StoreItems(wh).Count > 0 ? wh.ToUpperInvariant() : "";
        bool InScope(string item) => (scope.Length == 0 || StoreItems(scope).Contains(item)) && (asked is null || asked.Contains(item));
        bool Changed(string modified) => since.Length == 0 || string.CompareOrdinal(modified, since) >= 0;
        var full = since.Length == 0;

        JsonObject Page<TK>(IEnumerable<(TK Key, JsonNode Row)> rows, Func<TK, string> keyText, int pageSize)
        {
            var list = rows.Where(r => Within(r.Key!)).Take(pageSize + 1).ToList();
            var more = list.Count > pageSize;
            if (more) list.RemoveAt(list.Count - 1);
            return new JsonObject
            {
                ["Success"] = true, ["ErrorCode"] = "", ["Message"] = feed == "STORES" ? Today : "", ["RowCount"] = list.Count,
                ["RowsJson"] = new JsonArray(list.Select(r => r.Row.DeepClone()).ToArray()).ToJsonString(),
                ["NextKey"] = list.Count > 0 ? keyText(list[^1].Key) : after, ["HasMore"] = more, ["ServerUtc"] = Now, ["Scope"] = scope,
            };
        }
        long AfterId() => long.TryParse(after, out var a) ? a : 0;

        JsonObject answer = feed switch
        {
            "ITEMS" => Page(Items.Where(i => string.Compare(i.Key, after, StringComparison.OrdinalIgnoreCase) > 0 && Changed(i.Value.Modified)
                    && (!full || i.Value.Active) && InScope(i.Key))
                .Select(i => (i.Key, (JsonNode)new JsonArray(i.Key, i.Value.Name, "ea", "ea", "ea", 0, 0, 1, i.Value.Active ? 1 : 0, i.Value.Category))), k => k, size),
            "CATEGORIES" => Page(Items.Where(i => string.Compare(i.Key, after, StringComparison.OrdinalIgnoreCase) > 0 && Changed(i.Value.Modified) && InScope(i.Key))
                .Select(i => (i.Key, (JsonNode)new JsonArray(i.Key, i.Value.Category))), k => k, size),
            "BARCODES" => Page(Barcodes.Where(b => b.Key > AfterId() && Changed(b.Value.Modified) && (!full || !b.Value.Blocked)
                    && Items.TryGetValue(b.Value.Item, out var it) && (!full || it.Active) && InScope(b.Value.Item))
                .Select(b => (b.Key, (JsonNode)new JsonArray(b.Value.Barcode, b.Value.Item, "1", "ea", "", "", "", "", b.Value.Blocked ? 1 : 0))), k => k.ToString(), size),
            "VARIANTS" => Page(Variants.Where(v => v.Key > AfterId() && InScope(v.Value.Item))
                .Select(v => (v.Key, (JsonNode)new JsonArray(v.Value.Item, "", v.Value.Size, "", ""))), k => k.ToString(), size),
            "UNITS" => Page(Items.Where(i => string.Compare(i.Key, after, StringComparison.OrdinalIgnoreCase) > 0 && Changed(i.Value.Modified)
                    && (!full || i.Value.Active) && InScope(i.Key))
                .Select(i => (i.Key, (JsonNode)new JsonArray(i.Key, "ea", "ea", "ea", new JsonArray(new JsonArray("ea", 1, 0), new JsonArray("box", 12, 0))))), k => k, size),
            "ITEMKEYS" => Page(Items.Where(i => string.Compare(i.Key, after, StringComparison.OrdinalIgnoreCase) > 0)
                .Select(i => (i.Key, (JsonNode)JsonValue.Create(i.Key)!)), k => k, size),
            "BARCODEKEYS" => Page(Barcodes.Where(b => b.Key > AfterId()).Select(b => (b.Key, (JsonNode)JsonValue.Create(b.Value.Barcode)!)), k => k.ToString(), size),
            "STORES" => Page(Stores.OrderBy(s => s.Key, StringComparer.Ordinal).Where(s => string.CompareOrdinal(s.Key, after) > 0)
                .Select(s => (s.Key, (JsonNode)new JsonArray(s.Key, new JsonArray(s.Value.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray())))), k => k, size),
            "ASSORTMENTS" => Page(Assortments.Select(a => (a.Key, (JsonNode)new JsonArray(a.Key, a.Value.Count, a.Value.Sum(l => l.RecId)))), k => k, 1000),
            "ASSORTITEMS" => Page((Assortments.GetValueOrDefault(wh) ?? []).Where(l => l.RecId > AfterId())
                .Select(l => (l.RecId, (JsonNode)new JsonArray(l.Item, l.From, l.To))), k => k.ToString(), size),
            // Phase 2: [itemId, name, inventUnit, purchUnit, config, size, color, style, batch, serial, location,
            //  negative, lowest, highest, multiple, standard, stopped, vendorCheck, active, service]
            "ITEMINFO" => Page(Items.Where(i => string.Compare(i.Key, after, StringComparison.OrdinalIgnoreCase) > 0 && Changed(i.Value.Modified) && InScope(i.Key))
                .Select(i => (i.Key, (JsonNode)new JsonArray(i.Key, i.Value.Name + " (full name)", "ea", "box", 0, 1, 0, 0, i.Key == "I02" ? 1 : 0, 0, 1,
                    0, 1, 100, 6, 12, i.Key == "I04" ? 1 : 0, i.Key == "I03" ? 0 : 1, i.Value.Active ? 1 : 0, 0))), k => k, size),
            "WAREHOUSES" => Page(new[] { ("AAC", (JsonNode)new JsonArray("AAC", "Store AAC", "S1", 1)), ("WH1", (JsonNode)new JsonArray("WH1", "Main", "S1", 0)) }, k => k, 100),
            "APPROVEDVENDORS" => Page(new[] { (1L, (JsonNode)new JsonArray("V1", "I01", "2026-01-01", "1900-01-01")), (2L, (JsonNode)new JsonArray("V1", "I04", "2026-01-01", "1900-01-01")),
                (3L, (JsonNode)new JsonArray("V1", "I05", "2027-01-01", "1900-01-01")), (4L, (JsonNode)new JsonArray("V2", "I02", "2026-01-01", "2026-06-30")) }.Where(x => x.Item1 > AfterId()), k => k.ToString(), size),
            "BLOCKEDBARCODES" => Page(Barcodes.Where(b => b.Key > AfterId() && b.Value.Blocked)
                .Select(b => (b.Key, (JsonNode)new JsonArray(b.Value.Barcode, b.Value.Item, "1", "ea", "", "", "", "", 1))), k => k.ToString(), size),
            "BARCODERANGE" => Page(new[] { (0L, (JsonNode)new JsonArray(Barcodes.Keys.Min(), Barcodes.Keys.Max())) }, k => "", 1),
            "HUBSCOPE" when HubStores.Length > 0 => Hubbed(Page(new[] { ("~HUB", (JsonNode)new JsonArray("~HUB", StoreItems("~HUB").Count, HubStores)) }, k => k, 1)),
            "SCOPEREFRESH" => Page(Array.Empty<(string, JsonNode)>(), k => k, 1),
            "CHANGEPOINT" when Versions is not null => Page(new[] { (SafePoint, (JsonNode)new JsonArray(SafePoint, Database,
                new JsonArray(new JsonArray("INVENTTABLE", 12, 1, SafePoint > 0 ? 1 : 0)))) }, k => k.ToString(), 1),
            "CHANGEDITEMS" when Versions is not null => Page(Versions.Where(v => v.Version > AfterId()).OrderBy(v => v.Version)
                .Select(v => (v.Version, (JsonNode)new JsonArray(v.Table, v.Item))), k => $"{k}..{upTo}", size),
            _ => new JsonObject { ["Success"] = false, ["ErrorCode"] = "INVALID_REQUEST", ["Message"] = "Unknown feed " + feed },
        };
        return Task.FromResult(answer);
    }

    public Task<JsonObject> CallServiceAsync(string resource, string service, string operation, JsonObject request, CancellationToken ct)
    {
        lock (Calls) Calls.Add((service + "/" + operation, (JsonObject)request.DeepClone()));
        var skip = (int)(request["Skip"]?.GetValue<int>() ?? 0);
        return Task.FromResult(operation switch
        {
            "listVendors" => new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["Vendors"] = new JsonArray(Enumerable.Range(1, 3).Skip(skip).Take(1000)
                .Select(i => (JsonNode)new JsonObject { ["AccountNum"] = $"V{i}", ["Name"] = $"Vendor {i}", ["CurrencyCode"] = "AED", ["PaymentTerms"] = "", ["DeliveryTerms"] = "", ["DeliveryMode"] = "" }).ToArray()) },
            "listReturnReasons" => new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["Reasons"] = new JsonArray(new JsonObject { ["Code"] = "DMG", ["Description"] = "Damaged" }), ["Actions"] = new JsonArray() },
            _ => new JsonObject { ["Success"] = false },
        });
    }

    public HashSet<string> StoreItems(string warehouse) =>
        (Stores.GetValueOrDefault(warehouse) ?? []).SelectMany(a => Assortments.GetValueOrDefault(a) ?? [])
            .Where(l => string.CompareOrdinal(l.From, Today) <= 0 && string.CompareOrdinal(Today, l.To) <= 0).Select(l => l.Item)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

public partial class SkuCacheTests
{
    private const string D365 = "https://contoso.operations.dynamics.com";
    private const string Root = "contoso/bsp";
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");

    private sealed record World(SkuCache Cache, SkuBuilder Builder, FakeSkuD365 Fake, MemorySkuFiles Files, SkuStore Store, SkuLookups Lookups);

    private World New(int items = 12, int lanes = 1, bool compare = false, int pageSize = 5)
    {
        var fake = new FakeSkuD365();
        for (var i = 1; i <= items; i++)
        {
            var id = $"I{i:D2}";
            fake.Items[id] = ($"Item {i}", true, "Food", "2026-12-01T08:00:00");
            fake.Barcodes[100 + i] = ($"B{i:D2}", id, false, "2026-12-01T08:00:00");
        }
        fake.Variants[500] = ("I01", "S");
        fake.Variants[501] = ("I05", "M");
        // AAC and AAD share assortment A1 (I01-I04, and I05 only from next year); AAE has A1 and A2.
        fake.Assortments["A1"] = [(1, "I01", "2026-01-01", "2154-12-31"), (2, "I02", "2026-01-01", "2154-12-31"), (3, "I03", "2026-01-01", "2154-12-31"),
            (4, "I04", "2026-01-01", "2154-12-31"), (5, "I05", "2027-01-01", "2154-12-31")];
        fake.Assortments["A2"] = [(6, "I10", "2026-01-01", "2154-12-31")];
        fake.Stores["AAC"] = ["A1"];
        fake.Stores["AAD"] = ["A1"];
        fake.Stores["AAE"] = ["A1", "A2"];
        var files = new MemorySkuFiles(() => _now);
        var store = new SkuStore(files);
        var options = new SkuBuildOptions { PageSize = pageSize, KeyPageSize = Math.Max(4, pageSize - 1), PartBytes = 200, GroupsPerPass = 2, ReadLanes = lanes, CompareRowVersions = compare, MaxByNumber = 8 };
        var lookups = new SkuLookups(fake, store, NullLogger.Instance, () => _now);
        return new World(new SkuCache(fake, store, NullLogger.Instance, () => _now), new SkuBuilder(fake, store, NullLogger.Instance, () => _now, options, lookups), fake, files, store, lookups);
    }

    private static JsonObject Req(string warehouse, params (string, string)[] p)
    {
        var o = new JsonObject { ["DataAreaId"] = "bsp", ["Warehouse"] = warehouse, ["Feed"] = "" };
        foreach (var (k, v) in p) o[k] = v;
        return o;
    }

    private static async Task RunAll(World w)
    {
        for (var i = 0; i < 500; i++)
            if (!await w.Builder.StepAsync(D365, Root, "BSP", default))
            {
                var last = await w.Store.ReadJsonAsync(Root + "/job/last.json", default);
                if (!string.IsNullOrEmpty(last?["error"]?.ToString())) throw new InvalidOperationException("read failed: " + last["error"]);
                if (await w.Files.ExistsAsync(Root + "/job/state.json", default)) throw new InvalidOperationException("read stopped part way: " + Encoding.UTF8.GetString((await w.Files.GetAsync(Root + "/job/state.json", default))!)[..400]);
                return;
            }
        throw new InvalidOperationException("the read did not finish");
    }

    /// <summary>What a handheld would load: every row of every file of its snapshot, per area.</summary>
    private static async Task<Dictionary<string, List<JsonArray>>> Download(World w, string warehouse)
    {
        var a = await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req(warehouse), default);
        Assert.True(a!["Success"]!.GetValue<bool>(), a.ToJsonString());
        var rows = new Dictionary<string, List<JsonArray>>();
        foreach (var f in SkuStore.FilesOf(a))
        {
            var part = await w.Cache.HandleAsync(D365, "getSkuSnapshotPart", Req(warehouse, ("AfterKey", f.Id.ToString())), default);
            var zip = Convert.FromBase64String(part!["RowsJson"]!.ToString());
            Assert.Equal(f.Bytes, zip.Length);
            Assert.Equal(f.Sha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zip)).ToLowerInvariant());
            using var archive = new ZipArchive(new MemoryStream(zip));
            using var reader = new StreamReader(archive.Entries[0].Open());
            var list = rows.TryGetValue(f.Area, out var l) ? l : rows[f.Area] = [];
            while (reader.ReadLine() is { } line)
                if (line.Length > 0) list.AddRange(JsonNode.Parse(line)!.AsArray().OfType<JsonArray>());
        }
        return rows;
    }

    private static List<string> Ids(Dictionary<string, List<JsonArray>> rows, string area, int col = 0) =>
        (rows.GetValueOrDefault(area) ?? []).Select(r => r[col]!.ToString()).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public async Task First_handheld_gets_no_snapshot_and_the_full_read_is_asked_then_built()
    {
        var w = New();
        await w.Store.RememberCompanyAsync(D365, "BSP", default);
        var first = await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default);
        Assert.Equal("NO_SNAPSHOT", first!["ErrorCode"]!.ToString());
        await RunAll(w);
        var rows = await Download(w, "ZZZ");
        Assert.Equal(Enumerable.Range(1, 12).Select(i => $"I{i:D2}").ToList(), Ids(rows, "ITEMS"));
        Assert.Equal(12, rows["BARCODES"].Count);
        Assert.Equal(2, rows["VARIANTS"].Count);
        Assert.Equal(12, rows["UNITS"].Count);
        // ITEMS first, the order the handheld loads them.
        var manifest = await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default);
        var files = SkuStore.FilesOf(manifest);
        Assert.Equal(["ITEMS", "BARCODES", "VARIANTS", "UNITS"], files.Select(f => f.Area).Distinct().ToArray());
        Assert.Equal("", manifest!["Scope"]!.ToString());
        Assert.Contains("\"builtAtUtc\":\"2026-12-01T10:00:00\"", manifest["RowsJson"]!.ToString());
        // D365FO was only ever asked one page at a time, for getSkuPage.
        Assert.DoesNotContain(w.Fake.Calls, c => c.Feed is "SCOPEREFRESH");
    }

    private async Task<JsonObject> Look(World w, string path, object body)
    {
        await w.Lookups.RefreshMastersAsync(D365, "BSP", true, default);
        return (await w.Lookups.HandleAsync(D365, path, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(body))!.AsObject(), default))!;
    }

    [Fact]
    public async Task Lookups_answer_from_the_copies_in_D365FOs_own_shapes()
    {
        var w = New();
        // Not ready yet: passed on to D365FO.
        Assert.Null(await w.Lookups.HandleAsync(D365, "HSMobileOpsItemSvc/getItem", new JsonObject { ["DataAreaId"] = "bsp", ["ItemId"] = "I01" }, default));
        w.Fake.Items["I09"] = ("Item 9", false, "Food", "2026-12-01T08:00:00"); // inactive: not in the handhelds' copy, still answered
        w.Fake.Barcodes[109] = ("B09", "I09", true, "2026-12-01T08:00:00");      // blocked: still found, as getBarcode finds it
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);

        var item = await Look(w, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "i02" });
        Assert.Equal(("I02", "Item 2 (full name)", "ea", "box", true, false, true), (item["ItemId"]!.ToString(), item["ItemName"]!.ToString(), item["InventUnit"]!.ToString(),
            item["PurchUnit"]!.ToString(), item["BatchActive"]!.GetValue<bool>(), item["SerialActive"]!.GetValue<bool>(), item["LocationActive"]!.GetValue<bool>()));
        Assert.Equal("Item 9 (full name)", (await Look(w, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "I09" }))["ItemName"]!.ToString());
        var unknown = await Look(w, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "NOPE" });
        Assert.Equal((true, ""), (unknown["Success"]!.GetValue<bool>(), unknown["ItemId"]!.ToString()));
        Assert.Equal("I09", (await Look(w, "HSMobileOpsItemSvc/getBarcode", new { DataAreaId = "bsp", Barcode = "b09" }))["ItemId"]!.ToString());
        Assert.Equal(1.0, (await Look(w, "HSMobileOpsItemSvc/getBarcode", new { DataAreaId = "bsp", Barcode = "B03" }))["Quantity"]!.GetValue<double>());

        var units = await Look(w, "HSMobileOpsUnitSvc/getItemUnits", new { DataAreaId = "bsp", ItemsJson = "[{\"ItemId\":\"I01\",\"SizeId\":\"M\"},{\"ItemId\":\"NOPE\"}]" });
        var one = Assert.Single(units["Items"]!.AsArray())!;
        Assert.Equal(("I01", "M", "ea", 2), (one["ItemId"]!.ToString(), one["SizeId"]!.ToString(), one["InventoryUnit"]!.ToString(), one["Units"]!.AsArray().Count));
        Assert.Equal(12.0, one["Units"]!.AsArray().Single(u => u!["UnitId"]!.ToString() == "box")!["Factor"]!.GetValue<double>());

        var order = await Look(w, "HSMobileOpsOrderCreateSvc/getOrderItem", new { DataAreaId = "bsp", ItemId = "I05", FromWarehouseId = "AAC" });
        var oi = order["Item"]!;
        Assert.Equal((true, true, false, 1.0, 100.0, 6.0, 12.0), (order["Success"]!.GetValue<bool>(), oi["SizeActive"]!.GetValue<bool>(), oi["ConfigActive"]!.GetValue<bool>(),
            oi["MinQty"]!.GetValue<double>(), oi["MaxQty"]!.GetValue<double>(), oi["MultipleQty"]!.GetValue<double>(), oi["StandardQty"]!.GetValue<double>()));
        Assert.True(oi["NegativePhysical"]!.GetValue<bool>()); // the warehouse allows it
        Assert.False((await Look(w, "HSMobileOpsOrderCreateSvc/getOrderItem", new { DataAreaId = "bsp", ItemId = "I05", FromWarehouseId = "WH1" }))["Item"]!["NegativePhysical"]!.GetValue<bool>());
        Assert.Equal("M", oi["Variants"]!.AsArray().Single()!["SizeId"]!.ToString());
        Assert.Equal(17, order.Count); // every member of D365FO's answer
        var missing = await Look(w, "HSMobileOpsOrderCreateSvc/getOrderItem", new { DataAreaId = "bsp", ItemId = "NOPE" });
        Assert.Equal(("ITEM_NOT_FOUND", "No item NOPE"), (missing["ErrorCode"]!.ToString(), missing["Message"]!.ToString()));

        var wh = await Look(w, "HSMobileOpsItemSvc/getWarehouses", new { DataAreaId = "bsp" });
        Assert.Equal(["AAC", "WH1"], wh["Warehouses"]!.AsArray().Select(x => x!["WarehouseId"]!.ToString()));
        var vendors = await Look(w, "HSMobileOpsOrderCreateSvc/listVendors", new { DataAreaId = "bsp", Skip = 1, Take = 1 });
        Assert.Equal(("V2", true), (vendors["Vendors"]!.AsArray().Single()!["AccountNum"]!.ToString(), vendors["HasMore"]!.GetValue<bool>()));
        // Approved vendor V1: I01 (I04 is stopped for purchase, I05 only from 2027).
        var vi = await Look(w, "HSMobileOpsOrderCreateSvc/listVendorItems", new { DataAreaId = "bsp", VendorAccount = "V1" });
        Assert.Equal(["I01"], vi["Lines"]!.AsArray().Select(x => x!["ItemId"]!.ToString()));
        Assert.Equal(("Item 1 (full name)", "box"), (vi["Lines"]![0]!["ItemName"]!.ToString(), vi["Lines"]![0]!["UnitId"]!.ToString()));
        // Vendor check: only I03 is unchecked - the smaller list.
        var rules = await Look(w, "HSMobileOpsOrderCreateSvc/listApprovedVendorRules", new { DataAreaId = "bsp" });
        Assert.Equal(("UNCHECKED", "I03"), (rules["Message"]!.ToString(), rules["Lines"]!.AsArray().Single()!["ItemId"]!.ToString()));
        Assert.Equal("DMG", (await Look(w, "HSMobileOpsOrderCreateSvc/listReturnReasons", new { DataAreaId = "bsp" }))["Reasons"]![0]!["Code"]!.ToString());
    }

    [Fact]
    public async Task A_big_full_read_is_split_into_ranges_read_side_by_side_with_nothing_lost_or_twice()
    {
        var w = New(items: 450, lanes: 4);
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        var rows = await Download(w, "ZZZ");
        Assert.Equal(450, rows["ITEMS"].Count);
        Assert.Equal(450, Ids(rows, "ITEMS").Distinct().Count());
        Assert.Equal(450, rows["BARCODES"].Count);
        Assert.Equal(450, rows["UNITS"].Count);
        // Read in ranges: item and unit pages bounded by item numbers, barcodes by their keys.
        Assert.Contains(w.Fake.Calls, c => c.Feed == "ITEMS" && c.Request["AfterKey"]!.ToString().Contains(".."));
        Assert.Contains(w.Fake.Calls, c => c.Feed == "BARCODES" && c.Request["AfterKey"]!.ToString().Contains(".."));
        Assert.Contains(w.Fake.Calls, c => c.Feed == "BARCODERANGE");
    }

    [Fact]
    public async Task Stores_with_the_same_assortments_share_one_cut_with_only_their_items()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        var aac = await Download(w, "AAC");
        Assert.Equal(["I01", "I02", "I03", "I04"], Ids(aac, "ITEMS")); // I05 only from 2027
        Assert.Equal(["B01", "B02", "B03", "B04"], Ids(aac, "BARCODES"));
        Assert.Single(aac["VARIANTS"]);
        Assert.Equal(["I01", "I02", "I03", "I04"], Ids(aac, "UNITS"));
        var answer = await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("AAD"), default);
        Assert.Equal("AAD", answer!["Scope"]!.ToString());
        var aacFiles = SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("AAC"), default)).Select(f => f.Id);
        Assert.Equal(aacFiles, SkuStore.FilesOf(answer).Select(f => f.Id)); // the same files
        var aae = await Download(w, "AAE");
        Assert.Equal(["I01", "I02", "I03", "I04", "I10"], Ids(aae, "ITEMS"));
        // A1's lines read once although three stores have it (5 lines, 4 a page: 2 requests).
        Assert.Equal(2, w.Fake.Calls.Count(c => c.Feed == "ASSORTITEMS" && c.Request["Warehouse"]!.ToString() == "A1"));
    }

    [Fact]
    public async Task Incremental_read_applies_changes_removals_and_new_rows_without_reading_everything()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        w.Fake.Calls.Clear();
        w.Fake.Now = "2026-12-02T10:00:00";
        w.Fake.Items["I01"] = ("Item one renamed", true, "Food", "2026-12-01T12:00:00");
        w.Fake.Items["I02"] = ("Item 2", true, "Drinks", "2026-12-01T12:00:00"); // category moved
        w.Fake.Items["I03"] = ("Item 3", false, "Food", "2026-12-01T12:00:00"); // stopped
        w.Fake.Items.Remove("I04");                                            // deleted
        w.Fake.Barcodes[106] = ("B06", "I06", true, "2026-12-01T12:00:00");    // blocked
        w.Fake.Barcodes.Remove(107);                                          // deleted
        w.Fake.Items["I13"] = ("New item", true, "Food", "2026-12-01T12:00:00");
        w.Fake.Barcodes[200] = ("B13", "I13", false, "2026-12-01T12:00:00");
        w.Fake.Variants[502] = ("I13", "L");
        _now = DateTimeOffset.Parse("2026-12-02T10:00:00Z");
        await w.Builder.AskAsync(D365, "BSP", "incremental", "", "test", default);
        await RunAll(w);

        var all = await Download(w, "ZZZ");
        var items = all["ITEMS"].ToDictionary(r => r[0]!.ToString(), r => r);
        Assert.Equal("Item one renamed", items["I01"][1]!.ToString());
        Assert.Equal("Drinks", items["I02"][9]!.ToString());
        Assert.DoesNotContain("I03", items.Keys);
        Assert.DoesNotContain("I04", items.Keys);
        Assert.Contains("I13", items.Keys);
        var barcodes = Ids(all, "BARCODES");
        Assert.DoesNotContain("B04", barcodes); // its item was deleted
        Assert.DoesNotContain("B06", barcodes);
        Assert.DoesNotContain("B07", barcodes);
        Assert.Contains("B13", barcodes);
        Assert.Contains("I13", Ids(all, "VARIANTS"));
        Assert.DoesNotContain("I04", Ids(all, "UNITS"));
        // Only changes and keys were read: nothing full.
        Assert.All(w.Fake.Calls.Where(c => c.Feed is "ITEMS" or "BARCODES" or "UNITS" or "CATEGORIES"),
            c => Assert.Equal("2026-12-01T09:50:00", c.Request["ChangedSinceUtc"]!.ToString()));
        Assert.Contains("\"builtAtUtc\":\"2026-12-02T10:00:00\"", (await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("AAC"), default))!["RowsJson"]!.ToString());
        Assert.Equal(["I01", "I02"], Ids(await Download(w, "AAC"), "ITEMS"));
    }

    [Fact]
    public async Task A_throttled_read_stops_and_carries_on_later_with_the_old_snapshot_still_served()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        var before = SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default)).Select(f => f.Id).ToList();
        w.Fake.Calls.Clear();
        w.Fake.ThrottleAfter = 6;
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        var steps = 0;
        while (await w.Builder.StepAsync(D365, Root, "BSP", default)) steps++;
        Assert.True(steps > 0);
        // Stopped part way: the read is kept, the snapshot before it is still what handhelds get.
        Assert.True(await w.Files.ExistsAsync(Root + "/job/state.json", default));
        Assert.Equal(before, SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default)).Select(f => f.Id).ToList());
        var callsBefore = w.Fake.Calls.Count;
        w.Fake.ThrottleAfter = int.MaxValue;
        await RunAll(w);
        var after = SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default));
        Assert.DoesNotContain(after, f => before.Contains(f.Id));
        Assert.Equal(12, (await Download(w, "ZZZ"))["ITEMS"].Count);
        // It carried on where it stopped: the pages already read were not asked for again.
        Assert.True(w.Fake.Calls.Count - callsBefore < 40);
    }

    [Fact]
    public async Task Change_pages_are_read_once_per_company_and_filtered_for_assortment_stores()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        w.Fake.Calls.Clear();
        var since = ("ChangedSinceUtc", "2026-12-01T09:00:00");
        var aac = await w.Cache.HandleAsync(D365, "getSkuPage", Req("AAC", ("Feed", "ITEMS"), since, ("PageSize", "100")), default);
        var zzz = await w.Cache.HandleAsync(D365, "getSkuPage", Req("ZZZ", ("Feed", "ITEMS"), since, ("PageSize", "100")), default);
        Assert.Single(w.Fake.Calls); // one D365FO call for both stores
        Assert.Equal("", w.Fake.Calls[0].Request["Warehouse"]!.ToString());
        Assert.Equal("AAC", aac!["Scope"]!.ToString());
        Assert.Equal(4, JsonNode.Parse(aac["RowsJson"]!.ToString())!.AsArray().Count);
        Assert.Equal(12, JsonNode.Parse(zzz!["RowsJson"]!.ToString())!.AsArray().Count);
        // The middleware's own feeds are not for handhelds.
        var refused = await w.Cache.HandleAsync(D365, "getSkuPage", Req("AAC", ("Feed", "STORES")), default);
        Assert.Equal("INVALID_REQUEST", refused!["ErrorCode"]!.ToString());
    }

    [Fact]
    public async Task One_stores_full_read_replaces_only_that_stores_items()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        w.Fake.Items["I02"] = ("Renamed", true, "Food", "2026-11-01T00:00:00"); // a change no delta would see
        w.Fake.Items["I08"] = ("Also renamed", true, "Food", "2026-11-01T00:00:00");
        w.Fake.Calls.Clear();
        await w.Builder.AskAsync(D365, "BSP", "full", "AAC", "test", default);
        await RunAll(w);
        Assert.Contains(w.Fake.Calls, c => c.Feed == "SCOPEREFRESH");
        Assert.All(w.Fake.Calls.Where(c => c.Feed == "ITEMS"), c => Assert.Equal("AAC", c.Request["Warehouse"]!.ToString()));
        var items = (await Download(w, "ZZZ"))["ITEMS"].ToDictionary(r => r[0]!.ToString(), r => r[1]!.ToString());
        Assert.Equal(12, items.Count);
        Assert.Equal("Renamed", items["I02"]);
        Assert.Equal("Item 8", items["I08"]); // not one of AAC's items: not read
        Assert.Equal("Renamed", (await Download(w, "AAC"))["ITEMS"].Single(r => r[0]!.ToString() == "I02")[1]!.ToString());
    }

    [Fact]
    public async Task Replaced_files_stay_six_hours_for_handhelds_part_way_through_a_download()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        var old = SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default));
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        await w.Builder.CleanupAsync(Root, default);
        Assert.True(await w.Files.ExistsAsync(SkuStore.PartPath(Root, old[0].Id), default));
        _now = _now.AddHours(7);
        await w.Builder.CleanupAsync(Root, default);
        Assert.False(await w.Files.ExistsAsync(SkuStore.PartPath(Root, old[0].Id), default));
        var gone = await w.Cache.HandleAsync(D365, "getSkuSnapshotPart", Req("ZZZ", ("AfterKey", old[0].Id.ToString())), default);
        Assert.Equal("NOT_FOUND", gone!["ErrorCode"]!.ToString());
        // The current snapshot's files stay.
        var now = SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req("ZZZ"), default));
        Assert.All(now, f => Assert.True(w.Files.ExistsAsync(SkuStore.PartPath(Root, f.Id), default).Result));
    }

    [Fact]
    public async Task A_saved_schedule_reads_every_N_minutes_instead_of_nightly_and_can_switch_the_masters_off()
    {
        var w = New();
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        Assert.Equal("Sync every: 0 (off) or 15 to 10080 minutes.", await w.Builder.SaveScheduleAsync(D365, "BSP", new SkuSchedule(10, 0, 60), default));
        Assert.Null(await w.Builder.SaveScheduleAsync(D365, "BSP", new SkuSchedule(30, 0, 0), default));
        await w.Lookups.RefreshMastersAsync(D365, "BSP", true, default);
        var checkedAt = (await w.Store.ReadJsonAsync($"{Root}/lookup/masters.json", default))!["checked"]!.ToString();
        // 20 minutes on (10:20, before the nightly hour): nothing due.
        _now = _now.AddMinutes(20);
        await w.Builder.RunAsync(D365, TimeSpan.FromMinutes(1), default);
        Assert.DoesNotContain("\"by\":\"schedule\"", Status(await w.Builder.StatusAsync(D365, "BSP", default)));
        // 31 minutes on: a read of the changes, queued by the schedule and run.
        _now = _now.AddMinutes(11);
        await w.Builder.RunAsync(D365, TimeSpan.FromMinutes(1), default);
        var status = Status(await w.Builder.StatusAsync(D365, "BSP", default));
        Assert.Contains("\"by\":\"schedule\"", status);
        Assert.Contains("\"syncMinutes\":30", status);
        Assert.Contains("\"saved\":true", status);
        // Warehouses and vendors switched off: not read again however long it is.
        _now = _now.AddHours(5);
        await w.Builder.RunAsync(D365, TimeSpan.FromMinutes(1), default);
        Assert.Equal(checkedAt, (await w.Store.ReadJsonAsync($"{Root}/lookup/masters.json", default))!["checked"]!.ToString());
    }

    private static string Status(object o) => System.Text.Json.JsonSerializer.Serialize(o, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
}

public class DataSyncLinesTests
{
    [Fact]
    public void Lines_give_one_row_per_kind_of_data_with_its_count_in_a_fixed_order()
    {
        var parts = new[]
        {
            new Sku.PartFile(1, "BARCODES", 0, 100, 40, ""), new Sku.PartFile(2, "ITEMS", 0, 500, 1000, ""), new Sku.PartFile(3, "ITEMS", 1, 300, 250, ""),
            new Sku.PartFile(4, "ZEXTRA", 0, 5, 3, ""), new Sku.PartFile(5, "units", 0, 10, 7, ""),
        };
        var lines = Sku.SkuBuilder.Lines(parts);
        Assert.Equal(["ITEMS", "BARCODES", "UNITS", "ZEXTRA"], lines.Select(l => l.Area));
        Assert.Equal(new Sku.SkuBuilder.DataLine("ITEMS", 1250, 2, 800), lines[0]);
        Assert.Empty(Sku.SkuBuilder.Lines([]));
    }
}
