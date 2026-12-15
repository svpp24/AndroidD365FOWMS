// The portal's document pages (user, 14 Dec 2026: "screens in portal for po, to, adjustment and bom" -> view + create).
//
// The list is the middleware's outbox (Postings/Outbox.cs): every purchase order, transfer order, inventory
// adjustment and BOM journal a handheld or the portal asked for, kept 30 days. A document made in the portal
// goes through the same outbox under the same rules as a handheld's: an IdempotencyKey, a CallerJson that D365FO
// checks (the user's module rights and warehouses), and D365FO's own answer (number or refusal).
//
// Journals are made for a supervisor to post: Post now needs the portal's "Can post journals" and D365FO's
// Allow posting in Inventory hub parameters for that journal type (HSMobileOpsInventJournalService.postJournal).
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Postings;
using HsMobileOps.TokenFunction.Sku;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Portal;

/// <summary>An answer for PortalApi: Ok(Payload) when Code is empty, else Fail(Status, Code, Message).</summary>
public sealed record DocAnswer(int Status, string Code, string Message, object? Payload)
{
    public static DocAnswer Ok(object payload) => new(200, "", "", payload);
    public static DocAnswer No(int status, string code, string message) => new(status, code, message, null);
}

public sealed class Documents(Outbox outbox, ISkuD365 d365, UserDirectory users, Func<string> resource, SkuLookups? lookups = null,
    Func<DateTimeOffset>? clock = null)
{
    /// <summary>A document kind: the portal's name, the outbox's DocumentType, the module that allows creating it, whether it is a journal.</summary>
    public sealed record Kind(string Id, string DocumentType, string Module, bool Journal, string Label);

    public static readonly Kind[] Kinds =
    [
        new("po", "PurchaseOrderCreate", "PO_CREATE", false, "Purchase order"),
        new("to", "TransferOrderCreate", "TO_CREATE", false, "Transfer order"),
        new("adjustment", "AdjustmentCreate", "INVENTORY_ADJUSTMENT", true, "Inventory adjustment"),
        new("bom", "BomJournalCreate", "BOM_JOURNAL", true, "BOM journal"),
        new("breakdown", "BreakdownCreate", "BREAKDOWN", true, "Breakdown"),
    ];

    public const string JournalSvc = "HSMobileOpsInventJournalSvc";
    /// <summary>How long creating waits for D365FO's answer before the page is told "being created" (it keeps asking).</summary>
    public static readonly TimeSpan CreateWait = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan PostWait = TimeSpan.FromSeconds(90), LookupKeep = TimeSpan.FromMinutes(5);
    public const int MaxLines = 500;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, JsonNode Value)> _kept = new();

    public static Kind? KindOf(string id) => Kinds.FirstOrDefault(k => k.Id == id);
    private static Kind? KindOfType(string documentType) => Kinds.FirstOrDefault(k => k.DocumentType == documentType);
    private static string S(JsonNode? o, string name) => o?[name]?.ToString().Trim() ?? "";
    private static string Up(string s) => s.Trim().ToUpperInvariant();

    // ---------- list and detail ----------

    /// <summary>The warehouse a document is for: the one stock leaves (TO: from), else WarehouseId.</summary>
    public static string WarehouseOf(JsonObject request) =>
        Up(S(request, "FromWarehouseId") is { Length: > 0 } from ? from : S(request, "WarehouseId"));

    private static JsonObject Req(Posting p)
    {
        try { return JsonNode.Parse(p.Request) as JsonObject ?? []; } catch (JsonException) { return []; }
    }

    /// <summary>Saving (D365FO not answered yet), Created, or Refused (D365FO said no - the reason is in error).</summary>
    public static string StateOf(Posting p)
    {
        if (p.State != Posting.Done) return "Saving";
        try { return JsonNode.Parse(p.Answer)?["Success"]?.GetValue<bool>() == true ? "Created" : "Refused"; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "Refused"; }
    }

    private static string FromOf(JsonObject request)
    {
        try { return S(JsonNode.Parse(S(request, "CallerJson")), "DeviceId") == "portal" ? "Portal" : "Handheld"; }
        catch (JsonException) { return "Handheld"; }
    }

    private static object Summary(Posting p, Kind kind)
    {
        var r = Req(p);
        return new
        {
            key = p.Key, kind = kind.Id, number = p.DocumentNumber, state = StateOf(p), error = StateOf(p) == "Refused" ? p.Error : "",
            warehouse = WarehouseOf(r), toWarehouse = Up(S(r, "ToWarehouseId")), vendor = S(r, "VendorAccount"), note = S(r, "Note"), item = S(r, "ItemId"),
            user = p.UserName, from = FromOf(r), lines = p.LineCount, received = p.ReceivedUtc, processed = p.ProcessedUtc,
        };
    }

    public async Task<DocAnswer> ListAsync(string company, string kindId, Func<string, bool> mayUse, string store, CancellationToken ct)
    {
        if (KindOf(kindId) is not { } kind) return DocAnswer.No(400, "INVALID_REQUEST", "Unknown document kind.");
        var rows = (await outbox.ListAsync(company, ct)).Where(p => p.DocumentType == kind.DocumentType)
            .Select(p => (p, w: WarehouseOf(Req(p))))
            .Where(x => mayUse(x.w) && (store.Length == 0 || x.w == Up(store)))
            .OrderByDescending(x => x.p.ReceivedUtc).Take(1000).Select(x => Summary(x.p, kind)).ToList();
        return DocAnswer.Ok(rows);
    }

    public async Task<DocAnswer> DetailAsync(string company, string key, Func<string, bool> mayUse, CancellationToken ct)
    {
        var p = await outbox.GetAsync(company, key, ct);
        if (p is null || KindOfType(p.DocumentType) is not { } kind || !mayUse(WarehouseOf(Req(p))))
            return DocAnswer.No(404, "NOT_FOUND", "No such document.");
        var r = Req(p);
        JsonArray sent;
        try { sent = JsonNode.Parse(S(r, "LinesJson") is { Length: > 0 } l ? l : "[]") as JsonArray ?? []; } catch (JsonException) { sent = []; }
        var lines = sent.OfType<JsonObject>().Select(x => new
        {
            itemId = S(x, "ItemId"), itemName = S(x, "ItemName"), qty = Num(x["Qty"]), unit = S(x, "UnitId"),
            location = S(x, "LocationId"), batch = S(x, "BatchId"), serial = S(x, "SerialId"),
        }).ToList();
        // A journal D365FO made: its lines as D365FO holds them (components and cost included) and whether it is posted.
        object? journal = null;
        string journalError = "";
        if (kind.Journal && p.DocumentNumber.Length > 0)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(PortalApi.D365Wait);
                var a = await d365.CallServiceAsync(p.Resource.Length > 0 ? p.Resource : resource(), JournalSvc, "journalStatus",
                    new JsonObject { ["DataAreaId"] = company, ["JournalIdsJson"] = new JsonArray(p.DocumentNumber).ToJsonString() }, wait.Token);
                if (a["Success"]?.GetValue<bool>() == true && JsonNode.Parse(S(a, "RowsJson") is { Length: > 0 } rj ? rj : "[]") is JsonArray js
                    && js.FirstOrDefault() is JsonObject j)
                    journal = new
                    {
                        exists = j["Exists"]?.GetValue<bool>() == true, posted = j["Posted"]?.GetValue<bool>() == true, postedAt = S(j, "PostedDateTime"),
                        description = S(j, "Description"), total = Num(j["Total"]),
                        lines = (j["Lines"] as JsonArray ?? []).OfType<JsonObject>().Select(x => new
                        {
                            itemId = S(x, "ItemId"), itemName = S(x, "ItemName"), location = S(x, "Location"), batch = S(x, "Batch"), serial = S(x, "Serial"),
                            qty = Num(x["Qty"]), unit = S(x, "Unit"), costPrice = Num(x["CostPrice"]), costAmount = Num(x["CostAmount"]),
                            component = x["Component"]?.GetValue<bool>() == true,
                        }).ToList(),
                    };
                else journalError = S(a, "Message") is { Length: > 0 } m ? m : "D365FO did not answer for the journal.";
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                journalError = "D365FO is not answering - the journal's lines and cost show when it does.";
            }
        }
        return DocAnswer.Ok(new
        {
            document = Summary(p, kind), lines, journal, journalError,
            deliveryDate = S(r, "DeliveryDate"), shipDate = S(r, "ShipDate"), receiveDate = S(r, "ReceiveDate"),
        });
    }

    private static double Num(JsonNode? n) =>
        n is null ? 0 : double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    // ---------- create ----------

    /// <summary>
    /// The CallerJson for a portal user: their hub user in this company (module rights and warehouses, as on a handheld),
    /// DeviceId "portal". Null when they have no user in the company (the global admin).
    /// </summary>
    public static JsonObject? Caller(HubUser? user)
    {
        if (user is null) return null;
        var ids = user.Warehouses.Order(StringComparer.Ordinal).ToList();
        return new JsonObject
        {
            ["UserId"] = user.UserId, ["DisplayName"] = user.Name, ["Active"] = user.Active, ["IsSupervisor"] = user.IsSupervisor,
            ["CounterTeam"] = user.CounterTeam, ["DefaultWarehouse"] = ids.Contains(user.DefaultWarehouse) ? user.DefaultWarehouse : "",
            ["Warehouses"] = new JsonArray(ids.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
            ["Modules"] = new JsonArray(user.Modules.Where(m => m.Module.Length > 0)
                .Select(m => (JsonNode)new JsonObject { ["Module"] = m.Module, ["Allowed"] = m.Allowed }).ToArray()),
            ["MaxOverPercent"] = user.MaxOverPercent, ["MaxOverQty"] = user.MaxOverQty, ["DeviceId"] = "portal",
        };
    }

    /// <summary>
    /// Body: {kind, key?, warehouseId, toWarehouseId, vendorAccount, date, note, itemId (breakdown: the formula's item),
    /// lines:[{itemId, qty, unitId, locationId, batchId, serialId}]}. A BOM journal's lines below 0 are the ingredients of the
    /// item made before them, instead of its bill of materials (user, 15 Dec 2026). A breakdown's lines: its input and the products out, all above 0.
    /// key: the page's own IdempotencyKey, so a resend after a lost answer is the same document.
    /// </summary>
    public async Task<DocAnswer> CreateAsync(string company, string userId, JsonObject b, Func<string, bool> mayUse, CancellationToken ct)
    {
        if (KindOf(S(b, "kind")) is not { } kind) return DocAnswer.No(400, "INVALID_REQUEST", "Unknown document kind.");
        var user = await users.GetAsync(company, userId, ct);
        if (Caller(user) is not { } caller)
            return DocAnswer.No(403, "NO_USER", $"You have no user in {company}, so D365FO can't check your rights. Sign in with a user of this company.");
        if (!user!.Modules.Any(m => m.Allowed && string.Equals(m.Module, kind.Module, StringComparison.OrdinalIgnoreCase)))
            return DocAnswer.No(403, "NOT_PERMITTED", $"You may not create a {kind.Label.ToLowerInvariant()} - an admin gives the right in Users ({kind.Module}).");

        var wh = Up(S(b, "warehouseId"));
        var to = Up(S(b, "toWarehouseId"));
        if (wh.Length == 0) return DocAnswer.No(400, "INVALID_REQUEST", kind.Id == "to" ? "Choose the warehouse to ship from." : "Choose the warehouse.");
        if (!mayUse(wh)) return DocAnswer.No(403, "NO_ACCESS", $"You don't have warehouse {wh}.");
        if (kind.Id == "to" && (to.Length == 0 || to == wh)) return DocAnswer.No(400, "INVALID_REQUEST", "Choose another warehouse to ship to.");
        if (kind.Id == "po" && S(b, "vendorAccount").Length == 0) return DocAnswer.No(400, "INVALID_REQUEST", "Choose the vendor.");
        if (kind.Id == "breakdown" && S(b, "itemId").Length == 0) return DocAnswer.No(400, "INVALID_REQUEST", "Choose what is broken down.");

        var lines = new JsonArray();
        var n = 0;
        var made = "";
        foreach (var x in (b["lines"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var item = Up(S(x, "itemId"));
            var qty = Num(x["qty"]);
            if (item.Length == 0) continue;
            var ingredient = kind.Id == "bom" && qty < 0 && made.Length > 0;
            if (ingredient && item == made) return DocAnswer.No(400, "INVALID_LINES", $"{item} can't be an ingredient of itself.");
            if (qty > 0) made = item;
            if (qty == 0 || (kind.Id != "adjustment" && qty < 0 && !ingredient))
                return DocAnswer.No(400, "INVALID_LINES", kind.Id == "adjustment" ? $"{item}: enter a quantity to add or remove." : $"{item}: enter a quantity above 0.");
            lines.Add(new JsonObject
            {
                ["LineNumber"] = ++n, ["ItemId"] = item, ["Qty"] = qty, ["UnitId"] = S(x, "unitId"),
                ["LocationId"] = S(x, "locationId"), ["BatchId"] = S(x, "batchId"), ["SerialId"] = S(x, "serialId"),
            });
        }
        if (lines.Count == 0) return DocAnswer.No(400, "INVALID_LINES", "Add at least one line.");
        if (lines.Count > MaxLines) return DocAnswer.No(400, "INVALID_LINES", $"At most {MaxLines} lines in one document.");

        var key = S(b, "key") is { Length: > 0 and <= 80 } k && k.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? k : "portal-" + Guid.NewGuid().ToString("N");
        var date = S(b, "date");
        var request = new JsonObject
        {
            ["DataAreaId"] = company, ["UserName"] = user.UserId, ["DeviceId"] = "portal", ["IdempotencyKey"] = key,
            ["Note"] = S(b, "note") is { Length: > 0 } note ? (note.Length > 60 ? note[..60] : note) : "",
            ["LinesJson"] = lines.ToJsonString(), ["CallerJson"] = caller.ToJsonString(),
        };
        switch (kind.Id)
        {
            case "po": request["VendorAccount"] = S(b, "vendorAccount"); request["WarehouseId"] = wh; request["DeliveryDate"] = date; break;
            case "to": request["FromWarehouseId"] = wh; request["ToWarehouseId"] = to; request["ShipDate"] = date; request["ReceiveDate"] = date; break;
            case "breakdown": request["WarehouseId"] = wh; request["ItemId"] = Up(S(b, "itemId")); break;
            default: request["WarehouseId"] = wh; break;
        }
        var operation = Outbox.OperationOf(kind.DocumentType)!;
        var answer = await outbox.HandleAsync(resource(), operation, request, ct);
        // Wait a little for D365FO's answer; the page asks again with the same key while it is "being created".
        var until = _clock() + CreateWait;
        while (answer["ErrorCode"]?.ToString() == "RETRY" && _clock() < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
            answer = await outbox.HandleAsync(resource(), operation, request, ct);
        }
        var code = answer["ErrorCode"]?.ToString() ?? "";
        var ok = answer["Success"]?.GetValue<bool>() == true;
        return DocAnswer.Ok(new
        {
            key, state = ok ? "Created" : code == "RETRY" ? "Saving" : "Refused",
            number = answer["DocumentNumber"]?.ToString() ?? "", errorCode = ok ? "" : code, message = answer["Message"]?.ToString() ?? "",
        });
    }

    // ---------- post ----------

    public async Task<DocAnswer> PostAsync(string company, string key, bool canPost, Func<string, bool> mayUse, CancellationToken ct)
    {
        var p = await outbox.GetAsync(company, key, ct);
        if (p is null || KindOfType(p.DocumentType) is not { } kind || !mayUse(WarehouseOf(Req(p)))) return DocAnswer.No(404, "NOT_FOUND", "No such document.");
        if (!kind.Journal) return DocAnswer.No(400, "NOT_A_JOURNAL", "Only journals are posted here.");
        if (!canPost) return DocAnswer.No(403, "NO_POST_RIGHT", "You can't post journals. Ask an admin for \"Can post journals\".");
        if (p.DocumentNumber.Length == 0 || StateOf(p) != "Created") return DocAnswer.No(409, "NOT_CREATED", "D365FO has not made this journal.");
        JsonObject a;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(PostWait);
            a = await d365.CallServiceAsync(p.Resource.Length > 0 ? p.Resource : resource(), JournalSvc, "postJournal",
                new JsonObject { ["DataAreaId"] = company, ["JournalId"] = p.DocumentNumber }, wait.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return DocAnswer.No(504, "D365_UNAVAILABLE", "D365FO did not answer. Open the journal again in a minute to see whether it was posted.");
        }
        if (a["Success"]?.GetValue<bool>() == true) return DocAnswer.Ok(new { posted = true, number = p.DocumentNumber, message = S(a, "Message") });
        return DocAnswer.No(409, S(a, "ErrorCode") is { Length: > 0 } c ? c : "POST_FAILED", S(a, "Message") is { Length: > 0 } m ? m : "D365FO did not post the journal.");
    }

    // ---------- what the create forms pick from ----------

    private async Task<JsonNode> KeptAsync(string id, Func<Task<JsonNode>> read)
    {
        if (_kept.TryGetValue(id, out var hit) && _clock() - hit.At < LookupKeep) return hit.Value;
        var v = await read();
        _kept[id] = (_clock(), v);
        return v;
    }

    /// <summary>warehouses | vendors | boms (?warehouse) | breakdowns (?warehouse) | units (?item): from the middleware's copies; BOMs and breakdown formulas from D365FO, kept 5 minutes.</summary>
    public async Task<DocAnswer> PickAsync(string company, string what, IReadOnlyDictionary<string, string> q, Func<string, bool> mayUse, CancellationToken ct)
    {
        var res = resource();
        var req = new JsonObject { ["DataAreaId"] = company };
        switch (what)
        {
            case "warehouses":
            {
                var a = lookups is null ? null : await lookups.HandleAsync(res, "HSMobileOpsItemSvc/getWarehouses", req, ct);
                if (a is null) return DocAnswer.No(409, "NO_COPY", "The middleware has no copy of the warehouses yet. Read them on the Data sync page.");
                return DocAnswer.Ok((a["Warehouses"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(w => new { id = S(w, "WarehouseId"), name = S(w, "WarehouseName"), site = S(w, "SiteId"), mine = mayUse(Up(S(w, "WarehouseId"))) }).ToList());
            }
            case "vendors":
            {
                var all = new List<JsonObject>();
                for (var skip = 0; skip < 200_000; skip += 1000)
                {
                    req["Skip"] = skip; req["Take"] = 1000;
                    var a = lookups is null ? null : await lookups.HandleAsync(res, "HSMobileOpsOrderCreateSvc/listVendors", req, ct);
                    if (a is null) return DocAnswer.No(409, "NO_COPY", "The middleware has no copy of the vendors yet. Read them on the Data sync page.");
                    all.AddRange((a["Vendors"] as JsonArray ?? []).OfType<JsonObject>());
                    if (a["HasMore"]?.GetValue<bool>() != true) break;
                }
                return DocAnswer.Ok(all.Select(v => new { id = S(v, "VendorAccount"), name = S(v, "Name") is { Length: > 0 } nm ? nm : S(v, "VendorName") }).ToList());
            }
            case "units":
            {
                req["ItemsJson"] = new JsonArray(new JsonObject { ["ItemId"] = Up(q.GetValueOrDefault("item") ?? "") }).ToJsonString();
                var a = lookups is null ? null : await lookups.HandleAsync(res, "HSMobileOpsUnitSvc/getItemUnits", req, ct);
                var item = (a?["Items"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
                return DocAnswer.Ok(new
                {
                    inventoryUnit = S(item, "InventoryUnit"),
                    units = (item?["Units"] as JsonArray ?? []).OfType<JsonObject>().Select(u => new { unit = S(u, "UnitId"), factor = Num(u["Factor"]) }).ToList(),
                });
            }
            case "boms":
            {
                var wh = Up(q.GetValueOrDefault("warehouse") ?? "");
                if (!mayUse(wh)) return DocAnswer.No(403, "NO_ACCESS", $"You don't have warehouse {wh}.");
                try
                {
                    var rows = await KeptAsync($"{res}|{company}|{wh}|boms", async () =>
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        wait.CancelAfter(PortalApi.D365Wait);
                        var a = await d365.CallServiceAsync(res, JournalSvc, "listBoms", new JsonObject { ["DataAreaId"] = company, ["WarehouseId"] = wh }, wait.Token);
                        if (a["Success"]?.GetValue<bool>() != true) throw new InvalidOperationException(S(a, "Message"));
                        return JsonNode.Parse(S(a, "RowsJson") is { Length: > 0 } r ? r : "[]")!;
                    });
                    return DocAnswer.Ok((rows as JsonArray ?? []).OfType<JsonObject>().Select(x => new
                    {
                        itemId = S(x, "ItemId"), name = S(x, "ItemName"), bomId = S(x, "BOMId"),
                        components = (x["Components"] as JsonArray ?? []).OfType<JsonObject>().Select(c => new { itemId = S(c, "ItemId"), name = S(c, "ItemName"), qty = Num(c["Qty"]), unit = S(c, "Unit") }).ToList(),
                    }).ToList());
                }
                catch (InvalidOperationException e)
                {
                    return DocAnswer.No(409, "D365_REFUSED", e.Message.Length > 0 ? e.Message : "D365FO refused to list the kits.");
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    return DocAnswer.No(504, "D365_UNAVAILABLE", "D365FO did not answer with the kits. Try again in a minute.");
                }
            }
            case "breakdowns":
            {
                var wh = Up(q.GetValueOrDefault("warehouse") ?? "");
                if (!mayUse(wh)) return DocAnswer.No(403, "NO_ACCESS", $"You don't have warehouse {wh}.");
                try
                {
                    var rows = await KeptAsync($"{res}|{company}|breakdowns", async () =>
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        wait.CancelAfter(PortalApi.D365Wait);
                        var a = await d365.CallServiceAsync(res, JournalSvc, "listBreakdowns", new JsonObject { ["DataAreaId"] = company }, wait.Token);
                        if (a["Success"]?.GetValue<bool>() != true) throw new InvalidOperationException(S(a, "Message"));
                        return JsonNode.Parse(S(a, "RowsJson") is { Length: > 0 } r ? r : "[]")!;
                    });
                    return DocAnswer.Ok((rows as JsonArray ?? []).OfType<JsonObject>().Select(x => new
                    {
                        itemId = S(x, "ItemId"), name = S(x, "ItemName"), bomId = S(x, "BOMId"),
                        inputItemId = S(x, "InputItemId"), inputName = S(x, "InputItemName"), inputUnit = S(x, "InputUnit"),
                        outputs = (x["Outputs"] as JsonArray ?? []).OfType<JsonObject>().Select(o => new
                        {
                            itemId = S(o, "ItemId"), name = S(o, "ItemName"), unit = S(o, "Unit"), kind = S(o, "Kind"), perInput = Num(o["PerInput"]),
                        }).ToList(),
                    }).ToList());
                }
                catch (InvalidOperationException e)
                {
                    return DocAnswer.No(409, "D365_REFUSED", e.Message.Length > 0 ? e.Message : "D365FO refused to list the breakdowns.");
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    return DocAnswer.No(504, "D365_UNAVAILABLE", "D365FO did not answer with the breakdowns. Try again in a minute.");
                }
            }
            default:
                return DocAnswer.No(404, "NOT_FOUND", "No such list.");
        }
    }
}
