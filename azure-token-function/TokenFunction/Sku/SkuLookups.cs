// Phase 2 of "the app never reaches D365FO" (user, 1 Dec 2026; docs/middleware-data-plan.md): the
// item, barcode, unit, order-item, warehouse, vendor and return-reason lookups are answered here,
// from the middleware's copies, in exactly the shape D365FO's services answer them.
//
//   lookup/items/{bucket}.json.gz     every item's details (ITEMINFO), units and variants, by item
//   lookup/barcodes/{bucket}.json.gz  every barcode (blocked ones too, as getBarcode finds them)
//   lookup/vendorcheck.json           the items listApprovedVendorRules lists (the smaller set)
//   lookup/warehouses.json, vendors.json, returnreasons.json, approved.json.gz   hourly copies
//   lookup/ready.json                 written last: until then every lookup is still passed on
//
// Built from the copy after every item read (SkuBuilder's index step), in passes of a quarter of
// the buckets so memory stays small. A lookup reads one bucket (about a thousand items) and keeps it
// ten minutes. PO prices (priceLines) stay live: they run D365FO's price engine.
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Sku;

public sealed class SkuLookups(ISkuD365 d365, SkuStore store, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public const int Buckets = 1024;
    private const int Passes = 4;
    public static readonly TimeSpan MastersEvery = TimeSpan.FromHours(1);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, JsonObject Value)> _cache = new();
    private ISkuFiles Files => store.Files;

    private static readonly HashSet<string> Answered = new(StringComparer.Ordinal)
    {
        "HSMobileOpsItemSvc/getItem", "HSMobileOpsItemSvc/getBarcode", "HSMobileOpsItemSvc/getWarehouses",
        "HSMobileOpsUnitSvc/getItemUnits",
        "HSMobileOpsOrderCreateSvc/getOrderItem", "HSMobileOpsOrderCreateSvc/listVendors", "HSMobileOpsOrderCreateSvc/listApprovedVendorRules",
        "HSMobileOpsOrderCreateSvc/listVendorItems", "HSMobileOpsOrderCreateSvc/listReturnReasons",
    };

    /// <summary>Paths after "HSMobileOpsServiceGroup/" this answers (when its copies are ready).</summary>
    public static bool Handles(string path) => Answered.Contains(path);

    private static int Bucket(string key) => (int)(SkuStore.Key(key) % Buckets);
    private static string ItemPath(string root, int b) => $"{root}/lookup/items/{b:D4}.json.gz";
    private static string BarcodePath(string root, int b) => $"{root}/lookup/barcodes/{b:D4}.json.gz";
    private static string Lookup(string root, string name) => $"{root}/lookup/{name}";

    private static string Col(JsonElement row, int i) =>
        row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > i ? (row[i].ValueKind == JsonValueKind.String ? row[i].GetString() ?? "" : row[i].GetRawText()) : "";

    private static string Up(string s) => s.Trim().ToUpperInvariant();

    // ---------- the index (SkuBuilder, after every read) ----------

    public async Task BuildIndexAsync(string root, SkuBase b, CancellationToken ct)
    {
        await Files.DeleteAsync(Lookup(root, "ready.json"), ct); // nothing half-built is answered from
        var info = b.Parts.GetValueOrDefault("ITEMINFO") ?? [];
        var units = b.Parts.GetValueOrDefault("UNITS") ?? [];
        var variants = b.Parts.GetValueOrDefault("VARIANTS") ?? [];
        // Items: details, units and variants, a quarter of the buckets a pass.
        for (var pass = 0; pass < Passes; pass++)
        {
            var buckets = new Dictionary<int, Dictionary<string, (string Info, string? Units, List<string> Variants)>>();
            foreach (var part in info)
                await store.ForEachRowAsync(root, part, row =>
                {
                    var id = Col(row, 0);
                    var bk = Bucket(id);
                    if (bk % Passes != pass) return;
                    if (!buckets.TryGetValue(bk, out var m)) buckets[bk] = m = new(StringComparer.Ordinal);
                    m[Up(id)] = (row.GetRawText(), null, []);
                }, ct);
            foreach (var part in units)
                await store.ForEachRowAsync(root, part, row =>
                {
                    var id = Up(Col(row, 0));
                    if (buckets.TryGetValue(Bucket(id), out var m) && m.TryGetValue(id, out var e)) m[id] = e with { Units = row.GetRawText() };
                }, ct);
            foreach (var part in variants)
                await store.ForEachRowAsync(root, part, row =>
                {
                    var id = Up(Col(row, 0));
                    if (buckets.TryGetValue(Bucket(id), out var m) && m.TryGetValue(id, out var e) && e.Variants.Count < 2000) e.Variants.Add(row.GetRawText());
                }, ct);
            await WriteBucketsAsync(Enumerable.Range(0, Buckets).Where(x => x % Passes == pass), bk =>
            {
                var sb = new StringBuilder("{");
                var first = true;
                foreach (var (id, e) in buckets.GetValueOrDefault(bk) ?? [])
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(id)).Append(":{\"i\":").Append(e.Info).Append(",\"u\":").Append(e.Units ?? "null")
                        .Append(",\"v\":[").Append(string.Join(",", e.Variants)).Append("]}");
                }
                return (ItemPath(root, bk), sb.Append('}').ToString());
            }, ct);
        }
        // Barcodes: the active ones, and the blocked ones where no active row has the same barcode.
        var barcodes = b.Parts.GetValueOrDefault("BARCODES") ?? [];
        var blocked = b.Parts.GetValueOrDefault("BLOCKED") ?? [];
        for (var pass = 0; pass < Passes; pass++)
        {
            var buckets = new Dictionary<int, Dictionary<string, string>>();
            void Add(JsonElement row, bool overwrite)
            {
                var code = Up(Col(row, 0));
                var bk = Bucket(code);
                if (bk % Passes != pass) return;
                if (!buckets.TryGetValue(bk, out var m)) buckets[bk] = m = new(StringComparer.Ordinal);
                if (overwrite || !m.ContainsKey(code)) m[code] = row.GetRawText();
            }
            foreach (var part in barcodes) await store.ForEachRowAsync(root, part, row => Add(row, true), ct);
            foreach (var part in blocked) await store.ForEachRowAsync(root, part, row => Add(row, false), ct);
            await WriteBucketsAsync(Enumerable.Range(0, Buckets).Where(x => x % Passes == pass), bk =>
                (BarcodePath(root, bk), "{" + string.Join(",", (buckets.GetValueOrDefault(bk) ?? []).Select(kv => JsonSerializer.Serialize(kv.Key) + ":" + kv.Value)) + "}"), ct);
        }
        await WriteVendorCheckAsync(root, b, ct);
        await store.WriteJsonAsync(Lookup(root, "ready.json"), new JsonObject { ["built"] = Now.ToString("o"), ["copy"] = b.BuiltAtUtc }, ct);
        foreach (var k in _cache.Keys.Where(k => k.StartsWith(root + "/lookup/", StringComparison.Ordinal)).ToList()) _cache.TryRemove(k, out _);
    }

    private async Task WriteVendorCheckAsync(string root, SkuBase b, CancellationToken ct)
    {
        // listApprovedVendorRules: the smaller of the two sets, in D365FO's item order (the copy's).
        var off = new List<string>();
        var on = new List<string>();
        foreach (var part in b.Parts.GetValueOrDefault("ITEMINFO") ?? [])
            await store.ForEachRowAsync(root, part, row => (Col(row, 17) == "0" ? off : on).Add(Col(row, 0)), ct);
        var mode = off.Count <= on.Count ? "UNCHECKED" : "CHECKED";
        await store.WriteJsonAsync(Lookup(root, "vendorcheck.json"), new JsonObject
        {
            ["mode"] = mode, ["items"] = new JsonArray((mode == "UNCHECKED" ? off : on).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        }, ct);
    }

    public Task<bool> IndexedAsync(string root, CancellationToken ct) => Files.ExistsAsync(Lookup(root, "ready.json"), ct);

    /// <summary>
    /// The index with a few items' changes (16 Dec 2026, reads by row version every 5 minutes): only the buckets
    /// they are in are written, and lookups go on being answered. A barcode with no row is gone.
    /// </summary>
    public async Task UpdateIndexAsync(string root, SkuBase b, Dictionary<string, List<string>> info, Dictionary<string, List<string>> units,
        Dictionary<string, List<string>> variants, Dictionary<string, string?> barcodes, bool vendorCheck, CancellationToken ct)
    {
        async Task<JsonObject> Read(string path) => await Files.GetAsync(path, ct) is { } z ? JsonNode.Parse(SkuStore.Gunzip(z)) as JsonObject ?? [] : [];
        Task Write(string path, JsonObject o) => Files.PutAsync(path, SkuStore.Gzip(Encoding.UTF8.GetBytes(o.ToJsonString())), "application/gzip", ct);
        foreach (var lot in info.Keys.Union(units.Keys).Union(variants.Keys).GroupBy(Bucket).Chunk(16))
            await Task.WhenAll(lot.Select(async g =>
            {
                var o = await Read(ItemPath(root, g.Key));
                foreach (var id in g)
                {
                    if (o[id] is not JsonObject e)
                    {
                        if (!info.ContainsKey(id)) continue; // no details: not an item lookups know
                        o[id] = e = new JsonObject { ["u"] = null, ["v"] = new JsonArray() };
                    }
                    if (info.TryGetValue(id, out var i)) e["i"] = JsonNode.Parse(i[^1]);
                    if (units.TryGetValue(id, out var u)) e["u"] = JsonNode.Parse(u[^1]);
                    if (variants.TryGetValue(id, out var v)) e["v"] = new JsonArray(v.Take(2000).Select(x => JsonNode.Parse(x)).ToArray());
                }
                await Write(ItemPath(root, g.Key), o);
            }));
        foreach (var lot in barcodes.Keys.GroupBy(Bucket).Chunk(16))
            await Task.WhenAll(lot.Select(async g =>
            {
                var o = await Read(BarcodePath(root, g.Key));
                foreach (var code in g)
                    if (barcodes[code] is { } raw) o[code] = JsonNode.Parse(raw);
                    else o.Remove(code);
                await Write(BarcodePath(root, g.Key), o);
            }));
        if (vendorCheck) await WriteVendorCheckAsync(root, b, ct);
        await store.WriteJsonAsync(Lookup(root, "ready.json"), new JsonObject { ["built"] = Now.ToString("o"), ["copy"] = b.BuiltAtUtc }, ct);
        foreach (var k in _cache.Keys.Where(k => k.StartsWith(root + "/lookup/", StringComparison.Ordinal)).ToList()) _cache.TryRemove(k, out _);
    }

    private async Task WriteBucketsAsync(IEnumerable<int> buckets, Func<int, (string Path, string Json)> make, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(16);
        await Task.WhenAll(buckets.Select(async bk =>
        {
            var (path, json) = make(bk);
            await gate.WaitAsync(ct);
            try { await Files.PutAsync(path, SkuStore.Gzip(Encoding.UTF8.GetBytes(json)), "application/gzip", ct); }
            finally { gate.Release(); }
        }));
    }

    // ---------- the small copies (hourly) ----------

    /// <summary>Warehouses, vendors, return reasons and approved vendors, when the copy is an hour old (or forced).</summary>
    public async Task RefreshMastersAsync(string resource, string company, bool force, CancellationToken ct)
    {
        var root = SkuStore.Root(resource, company);
        var saved = await store.ReadAsync<SkuSchedule>(SkuSchedule.PathOf(root), ct);
        var every = saved is not null ? TimeSpan.FromMinutes(saved.MastersMinutes) : MastersEvery;
        if (!force && every <= TimeSpan.Zero) return; // switched off: only when asked
        // With a time of day (9 Dec 2026): at that time, every so many days.
        if (!force && await store.ReadJsonAsync(Lookup(root, "masters.json"), ct) is { } m
            && Now < Hub.RunTimes.Next(SkuStore.ParseTime(m["checked"]?.ToString()), every, saved?.MastersAt)) return;
        var req = new JsonObject { ["DataAreaId"] = company };
        // Warehouses (WAREHOUSES feed).
        var wh = await d365.CallAsync(resource, "getSkuPage", new JsonObject { ["DataAreaId"] = company, ["Feed"] = "WAREHOUSES", ["AfterKey"] = "", ["ChangedSinceUtc"] = "", ["PageSize"] = 5000, ["Warehouse"] = "" }, ct);
        if (!SkuStore.True(wh["Success"])) throw new InvalidOperationException("WAREHOUSES refused: " + wh["ErrorCode"]);
        await Files.PutAsync(Lookup(root, "warehouses.json"), Encoding.UTF8.GetBytes(wh["RowsJson"]?.ToString() ?? "[]"), "application/json", ct);
        // Vendors: D365FO's own listVendors, page by page.
        var vendors = new JsonArray();
        for (var skip = 0; ; skip += 1000)
        {
            var page = await d365.CallServiceAsync(resource, "HSMobileOpsOrderCreateSvc", "listVendors", new JsonObject { ["DataAreaId"] = company, ["Skip"] = skip, ["Take"] = 1000 }, ct);
            if (!SkuStore.True(page["Success"])) throw new InvalidOperationException("listVendors refused: " + page["ErrorCode"]);
            var rows = page["Vendors"] as JsonArray ?? [];
            foreach (var v in rows) vendors.Add(v!.DeepClone());
            if (rows.Count < 1000) break;
        }
        await store.WriteJsonAsync(Lookup(root, "vendors.json"), new JsonObject { ["vendors"] = vendors }, ct);
        // Return reasons and actions: D365FO's listReturnReasons answer, kept as it is.
        var reasons = await d365.CallServiceAsync(resource, "HSMobileOpsOrderCreateSvc", "listReturnReasons", (JsonObject)req.DeepClone(), ct);
        if (SkuStore.True(reasons["Success"])) await store.WriteJsonAsync(Lookup(root, "returnreasons.json"), reasons, ct);
        // Approved vendor lines (APPROVEDVENDORS feed); today's validity is applied when answering.
        var approved = new StringBuilder("[");
        var n = 0;
        for (var after = ""; ;)
        {
            var page = await d365.CallAsync(resource, "getSkuPage", new JsonObject { ["DataAreaId"] = company, ["Feed"] = "APPROVEDVENDORS", ["AfterKey"] = after, ["ChangedSinceUtc"] = "", ["PageSize"] = 50000, ["Warehouse"] = "" }, ct);
            if (!SkuStore.True(page["Success"])) throw new InvalidOperationException("APPROVEDVENDORS refused: " + page["ErrorCode"]);
            var rows = page["RowsJson"]?.ToString() ?? "[]";
            if (rows.Length > 2) { if (n++ > 0) approved.Append(','); approved.Append(rows[1..^1]); }
            after = page["NextKey"]?.ToString() ?? "";
            if (!SkuStore.True(page["HasMore"])) break;
        }
        await Files.PutAsync(Lookup(root, "approved.json.gz"), SkuStore.Gzip(Encoding.UTF8.GetBytes(approved.Append(']').ToString())), "application/gzip", ct);
        await store.WriteJsonAsync(Lookup(root, "masters.json"), new JsonObject { ["checked"] = Now.ToString("o"), ["vendors"] = vendors.Count }, ct);
        foreach (var name in new[] { "warehouses.json", "vendors.json", "returnreasons.json", "approved.json.gz" }) _cache.TryRemove(Lookup(root, name), out _);
        logger.LogInformation("lookups {Company}: {Vendors} vendors and the other small copies read", company, vendors.Count);
    }

    // ---------- answers ----------

    private async Task<JsonNode?> LoadAsync(string path, bool gz, CancellationToken ct)
    {
        if (_cache.TryGetValue(path, out var hit) && Now - hit.At < TimeSpan.FromMinutes(10)) return hit.Value["v"];
        var bytes = await Files.GetAsync(path, ct);
        if (bytes is null) return null;
        var node = JsonNode.Parse(gz ? SkuStore.Gunzip(bytes) : bytes);
        _cache[path] = (Now, new JsonObject { ["v"] = node });
        return node;
    }

    /// <summary>The answer to an app call, or null to pass it on (the copies are not ready yet).</summary>
    /// <remarks>
    /// <paramref name="warehouse"/> is the device's warehouse (the middleware's record, never the request): a store
    /// syncing by assortment answers only its own items - another store's item is unknown there (2 Dec 2026).
    /// </remarks>
    public async Task<JsonObject?> HandleAsync(string resource, string path, JsonObject request, CancellationToken ct, string warehouse = "")
    {
        string S(string name) => request[name]?.ToString().Trim() ?? "";
        var company = S("DataAreaId").ToUpperInvariant();
        if (company.Length == 0) return null; // D365FO's own INVALID_REQUEST
        var root = SkuStore.Root(resource, company);
        if (!await Files.ExistsAsync(Lookup(root, "ready.json"), ct)) return null;
        HashSet<ulong>? only = null;
        if (warehouse.Length > 0 && await store.ScopeAsync(root, warehouse, ct) is { Group.Length: > 0 } scope)
            only = await store.ListAsync(root, scope.Group, Now, ct);
        return path switch
        {
            "HSMobileOpsItemSvc/getItem" => await GetItemAsync(root, S("ItemId"), only, ct),
            "HSMobileOpsItemSvc/getBarcode" => await GetBarcodeAsync(root, S("Barcode"), only, ct),
            "HSMobileOpsItemSvc/getWarehouses" => await WarehousesAsync(root, ct),
            "HSMobileOpsUnitSvc/getItemUnits" => await ItemUnitsAsync(root, S("ItemsJson"), only, ct),
            "HSMobileOpsOrderCreateSvc/getOrderItem" => await OrderItemAsync(root, S("ItemId"), S("FromWarehouseId"), only, ct),
            "HSMobileOpsOrderCreateSvc/listVendors" => await VendorsAsync(root, (int)(SkuStore.Long(request["Skip"]) ?? 0), (int)(SkuStore.Long(request["Take"]) ?? 0), ct),
            "HSMobileOpsOrderCreateSvc/listApprovedVendorRules" => await VendorRulesAsync(root, S("ItemId"), S("VendorAccount"), (int)(SkuStore.Long(request["Take"]) ?? 0), ct),
            "HSMobileOpsOrderCreateSvc/listVendorItems" => await VendorItemsAsync(root, S("VendorAccount"), S("ItemId"), only, (int)(SkuStore.Long(request["Skip"]) ?? 0), (int)(SkuStore.Long(request["Take"]) ?? 0), ct),
            "HSMobileOpsOrderCreateSvc/listReturnReasons" => await ReturnReasonsAsync(root, ct),
            _ => null,
        };
    }

    /// <summary>The item's copy; null when unknown, or not one of the store's items (<paramref name="only"/>).</summary>
    private async Task<JsonObject?> ItemAsync(string root, string itemId, HashSet<ulong>? only, CancellationToken ct) =>
        itemId.Length == 0 || (only is not null && !only.Contains(SkuStore.Key(Up(itemId)))) ? null
            : (await LoadAsync(ItemPath(root, Bucket(Up(itemId))), true, ct))?[Up(itemId)] as JsonObject;

    private static string T(JsonNode? row, int i) => row is JsonArray a && a.Count > i && a[i] is not null ? (a[i] is JsonValue v && v.TryGetValue<string>(out var s) ? s : a[i]!.ToJsonString()) : "";
    private static bool B(JsonNode? row, int i) => T(row, i) is "1" or "true";
    private static double D(JsonNode? row, int i) => double.TryParse(T(row, i), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    private async Task<JsonObject> GetItemAsync(string root, string itemId, HashSet<ulong>? only, CancellationToken ct)
    {
        var info = (await ItemAsync(root, itemId, only, ct))?["i"];
        // D365FO: an unknown item is Success with every field blank.
        return new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["ItemId"] = T(info, 0), ["ItemName"] = T(info, 1), ["InventUnit"] = T(info, 2), ["PurchUnit"] = T(info, 3),
            ["BatchActive"] = B(info, 8), ["SerialActive"] = B(info, 9), ["LocationActive"] = B(info, 10),
        };
    }

    private async Task<JsonObject> GetBarcodeAsync(string root, string barcode, HashSet<ulong>? only, CancellationToken ct)
    {
        var row = barcode.Length == 0 ? null : (await LoadAsync(BarcodePath(root, Bucket(Up(barcode))), true, ct))?[Up(barcode)];
        if (only is not null && row is not null && !only.Contains(SkuStore.Key(Up(T(row, 1))))) row = null;
        return new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["ItemId"] = T(row, 1), ["Quantity"] = D(row, 2), ["UnitId"] = T(row, 3),
            ["ConfigId"] = T(row, 4), ["SizeId"] = T(row, 5), ["ColorId"] = T(row, 6), ["StyleId"] = T(row, 7),
        };
    }

    private async Task<JsonObject?> WarehousesAsync(string root, CancellationToken ct)
    {
        if (await LoadAsync(Lookup(root, "warehouses.json"), false, ct) is not JsonArray rows) return null;
        return new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "",
            ["Warehouses"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject { ["WarehouseId"] = T(r, 0), ["WarehouseName"] = T(r, 1), ["SiteId"] = T(r, 2) }).ToArray()),
        };
    }

    private async Task<JsonObject> ItemUnitsAsync(string root, string itemsJson, HashSet<ulong>? only, CancellationToken ct)
    {
        JsonArray asked;
        try { asked = JsonNode.Parse(itemsJson.Length == 0 ? "[]" : itemsJson) as JsonArray ?? []; }
        catch (JsonException) { return new JsonObject { ["Success"] = false, ["ErrorCode"] = "INVALID_REQUEST", ["Items"] = new JsonArray() }; }
        if (asked.Count > 500) return new JsonObject { ["Success"] = false, ["ErrorCode"] = "TOO_MANY_ITEMS", ["Items"] = new JsonArray() };
        var items = new JsonArray();
        foreach (var a in asked.OfType<JsonObject>())
        {
            var units = (await ItemAsync(root, a["ItemId"]?.ToString() ?? "", only, ct))?["u"];
            if (units is not JsonArray u) continue; // D365FO leaves unknown items out
            items.Add(new JsonObject
            {
                ["ItemId"] = T(u, 0), ["ConfigId"] = a["ConfigId"]?.ToString() ?? "", ["SizeId"] = a["SizeId"]?.ToString() ?? "",
                ["ColorId"] = a["ColorId"]?.ToString() ?? "", ["StyleId"] = a["StyleId"]?.ToString() ?? "", ["InventoryUnit"] = T(u, 1),
                ["Units"] = new JsonArray((u.Count > 4 && u[4] is JsonArray list ? list : []).Select(x => (JsonNode)new JsonObject
                {
                    ["UnitId"] = T(x, 0), ["Factor"] = D(x, 1), ["Decimals"] = (int)D(x, 2),
                }).ToArray()),
            });
        }
        return new JsonObject { ["Success"] = true, ["ErrorCode"] = "", ["Items"] = items };
    }

    /// <summary>OrderCreateSvc's answer shape: every member, as HSMobileOpsOrderCreateService::newResponse makes it.</summary>
    private static JsonObject OrderResponse(bool success, string code = "", string message = "") => new()
    {
        ["Success"] = success, ["ErrorCode"] = code, ["Message"] = message, ["DocumentNumber"] = "", ["AlreadyCreated"] = false, ["TransitWarehouseId"] = "",
        ["CurrencyCode"] = "", ["OrderTotal"] = 0.0, ["HasMore"] = false, ["Item"] = OrderItem(), ["Vendors"] = new JsonArray(), ["Lines"] = new JsonArray(),
        ["ConfirmationNumber"] = "", ["Orders"] = new JsonArray(), ["PackingSlipId"] = "", ["Reasons"] = new JsonArray(), ["Actions"] = new JsonArray(),
    };

    private static JsonObject OrderItem() => new()
    {
        ["ItemId"] = "", ["ItemName"] = "", ["PurchUnit"] = "", ["InventUnit"] = "", ["ConfigActive"] = false, ["SizeActive"] = false, ["ColorActive"] = false,
        ["StyleActive"] = false, ["BatchActive"] = false, ["SerialActive"] = false, ["NegativePhysical"] = false, ["MinQty"] = 0.0, ["MaxQty"] = 0.0,
        ["MultipleQty"] = 0.0, ["StandardQty"] = 0.0, ["Variants"] = new JsonArray(),
    };

    private static JsonObject OrderLine(string itemId) => new()
    {
        ["LineNumber"] = 0.0, ["ItemId"] = itemId, ["ItemName"] = "", ["ConfigId"] = "", ["SizeId"] = "", ["ColorId"] = "", ["StyleId"] = "", ["BatchId"] = "",
        ["SerialId"] = "", ["Qty"] = 0.0, ["UnitId"] = "", ["Price"] = 0.0, ["PriceUnit"] = 0.0, ["PriceOverride"] = false, ["DiscPct"] = 0.0, ["DiscAmount"] = 0.0,
        ["LineAmount"] = 0.0, ["PriceSource"] = "", ["Available"] = 0.0, ["Message"] = "", ["LocationId"] = "", ["ExpiryDate"] = "", ["VendorAccount"] = "",
    };

    private async Task<JsonObject> OrderItemAsync(string root, string itemId, string fromWarehouse, HashSet<ulong>? only, CancellationToken ct)
    {
        if (itemId.Length == 0) return OrderResponse(false, "INVALID_REQUEST");
        var entry = await ItemAsync(root, itemId, only, ct);
        if (entry?["i"] is not JsonArray info) return OrderResponse(false, "ITEM_NOT_FOUND", $"No item {itemId}");
        var negative = B(info, 11);
        if (!negative && fromWarehouse.Length > 0 && await LoadAsync(Lookup(root, "warehouses.json"), false, ct) is JsonArray whs)
            negative = whs.Any(w => T(w, 0).Equals(fromWarehouse, StringComparison.OrdinalIgnoreCase) && B(w, 3));
        var r = OrderResponse(true);
        var item = r["Item"]!.AsObject();
        item["ItemId"] = T(info, 0); item["ItemName"] = T(info, 1); item["PurchUnit"] = T(info, 3); item["InventUnit"] = T(info, 2);
        item["ConfigActive"] = B(info, 4); item["SizeActive"] = B(info, 5); item["ColorActive"] = B(info, 6); item["StyleActive"] = B(info, 7);
        item["BatchActive"] = B(info, 8); item["SerialActive"] = B(info, 9); item["NegativePhysical"] = negative;
        item["MinQty"] = D(info, 12); item["MaxQty"] = D(info, 13); item["MultipleQty"] = D(info, 14); item["StandardQty"] = D(info, 15);
        var vs = item["Variants"]!.AsArray();
        foreach (var v in entry["v"] as JsonArray ?? [])
        {
            var line = OrderLine(T(info, 0));
            line["ConfigId"] = T(v, 1); line["SizeId"] = T(v, 2); line["ColorId"] = T(v, 3); line["StyleId"] = T(v, 4);
            vs.Add(line);
        }
        return r;
    }

    private async Task<JsonObject?> VendorsAsync(string root, int skip, int take, CancellationToken ct)
    {
        if (await LoadAsync(Lookup(root, "vendors.json"), false, ct) is not JsonObject copy) return null;
        take = take > 0 ? Math.Min(take, 1000) : 500;
        var all = copy["vendors"] as JsonArray ?? [];
        var r = OrderResponse(true);
        foreach (var v in all.Skip(Math.Max(0, skip)).Take(take)) r["Vendors"]!.AsArray().Add(v!.DeepClone());
        r["HasMore"] = Math.Max(0, skip) + take < all.Count;
        return r;
    }

    private async Task<JsonObject?> VendorRulesAsync(string root, string after, string mode, int take, CancellationToken ct)
    {
        if (await LoadAsync(Lookup(root, "vendorcheck.json"), false, ct) is not JsonObject rules) return null;
        var kept = rules["mode"]?.ToString() ?? "";
        // A page of the other set than the one kept: D365FO answers that (it never happens - the app asks the mode it was told).
        if (mode is "UNCHECKED" or "CHECKED" && mode != kept) return null;
        take = take > 0 ? Math.Min(take, 5000) : 1000;
        var items = (rules["items"] as JsonArray ?? []).Select(x => x!.ToString()).ToList();
        var start = after.Length == 0 ? 0 : items.FindIndex(x => string.Compare(x, after, StringComparison.OrdinalIgnoreCase) > 0);
        var r = OrderResponse(true, "", kept);
        if (start < 0) return r;
        foreach (var id in items.Skip(start).Take(take)) r["Lines"]!.AsArray().Add(OrderLine(id));
        r["HasMore"] = start + take < items.Count;
        return r;
    }

    private async Task<JsonObject?> VendorItemsAsync(string root, string vendor, string after, HashSet<ulong>? only, int skip, int take, CancellationToken ct)
    {
        if (vendor.Length == 0) return OrderResponse(false, "INVALID_REQUEST");
        if (await LoadAsync(Lookup(root, "approved.json.gz"), true, ct) is not JsonArray approved) return null;
        var stores = await store.ReadAsync<SkuStores>($"{root}/stores.json", ct);
        var today = stores?.Today is { Length: 10 } t ? t : Now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        take = take > 0 ? Math.Min(take, 1000) : 500;
        var ids = approved.Where(a => T(a, 0).Equals(vendor, StringComparison.OrdinalIgnoreCase)
                && string.CompareOrdinal(T(a, 2), today) <= 0 && (T(a, 3) == "1900-01-01" || string.CompareOrdinal(today, T(a, 3)) <= 0)
                && (after.Length == 0 || string.Compare(T(a, 1), after, StringComparison.OrdinalIgnoreCase) > 0))
            .Select(a => T(a, 1)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var r = OrderResponse(true);
        var seen = 0;
        foreach (var id in ids)
        {
            if (await ItemAsync(root, id, only, ct) is not { } entry || entry["i"] is not JsonArray info || B(info, 16)) continue; // unknown or purchase stopped
            if (++seen <= skip) continue;
            if (r["Lines"]!.AsArray().Count >= take) { r["HasMore"] = true; break; }
            var line = OrderLine(T(info, 0));
            line["ItemName"] = T(info, 1);
            line["UnitId"] = T(info, 3);
            r["Lines"]!.AsArray().Add(line);
        }
        return r;
    }

    private async Task<JsonObject?> ReturnReasonsAsync(string root, CancellationToken ct) =>
        await LoadAsync(Lookup(root, "returnreasons.json"), false, ct) is JsonObject copy ? (JsonObject)copy.DeepClone() : null;
}
