// Plan steps 5 and 6 (docs/middleware-data-plan.md; user 13 Dec 2026: "middleware should initiate
// receipt posting and [not] need to wait; update the status or error back in middleware").
//
// Every posting and order creation the app sends is written here first, then answered at once:
//   receipt, transfer ship, transfer receive   -> QueueStatus Pending; handed to D365FO in the
//       background, where it is staged (HSMobileOpsPostQueue) and posted by D365FO's own batch, a
//       GRN never split. D365FO reports the outcome to /api/postings/result; the middleware also
//       asks D365FO about any posting it has not heard about (getQueueStatus), so a lost report never
//       leaves work stuck. The app's getQueueStatus / processPending are answered from here.
//   create PO / TO / purchase return, confirm PO -> run in the background; until D365FO has answered,
//       the app gets ErrorCode RETRY ("Saved - being created"), which it already treats as "keep
//       waiting and send again"; the resend gets D365FO's own answer (PO/TO number, or its refusal).
//
// Shapes are D365FO's (HSMobileOpsPostResponse, HSMobileOpsPostQueueEntry, HSMobileOpsOrderResponse),
// so every app version already in stores works unchanged. Nothing is lost: the row is saved before
// the app is answered, and a resend with the same IdempotencyKey is the same row (D365FO dedupes on
// the same key too).
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Postings;

public sealed class Posting
{
    public string Company { get; set; } = "";
    public string Key { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Operation { get; set; } = "";       // e.g. HSMobileOpsPostingSvc/postProductReceipt
    public string DocumentType { get; set; } = "";    // Registration, TransferShipment, TransferReceipt, PurchaseOrderCreate...
    public string SourceId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Request { get; set; } = "";          // the _request D365FO gets, CallerJson included
    public string State { get; set; } = Pending;       // Pending, Sent, Registered, Failed, Cancelled, Done
    public string Error { get; set; } = "";
    public string DocumentNumber { get; set; } = "";
    public string Answer { get; set; } = "";           // order creations: D365FO's whole answer
    public int LineCount { get; set; }
    public int Tries { get; set; }
    public DateTimeOffset ReceivedUtc { get; set; }
    public DateTimeOffset? SentUtc { get; set; }
    public DateTimeOffset? ProcessedUtc { get; set; }
    public DateTimeOffset NextTryUtc { get; set; }
    public DateTimeOffset LeaseUntil { get; set; }

    public const string Pending = "Pending", Sent = "Sent", Registered = "Registered", Failed = "Failed", Cancelled = "Cancelled", Done = "Done";
    public bool Final => State is Registered or Cancelled or Done;

    public static IReadOnlyDictionary<string, string> Columns(Posting p) => new Dictionary<string, string> { ["State"] = p.State };
}

public sealed class Outbox(IRows<Posting> rows, ISkuD365 d365, ILogger logger, Orders.OrderCopy? orders = null, Func<DateTimeOffset>? clock = null)
{
    public const string PostingSvc = "HSMobileOpsPostingSvc", OrderSvc = "HSMobileOpsOrderCreateSvc";
    private static readonly Dictionary<string, string> PostingOps = new(StringComparer.Ordinal)
    {
        ["HSMobileOpsPostingSvc/postProductReceipt"] = "Registration",
        ["HSMobileOpsPostingSvc/postTransferShipment"] = "TransferShipment",
        ["HSMobileOpsPostingSvc/postTransferReceipt"] = "TransferReceipt",
    };
    private static readonly Dictionary<string, string> OrderOps = new(StringComparer.Ordinal)
    {
        ["HSMobileOpsOrderCreateSvc/createPurchaseOrder"] = "PurchaseOrderCreate",
        ["HSMobileOpsOrderCreateSvc/createTransferOrder"] = "TransferOrderCreate",
        ["HSMobileOpsOrderCreateSvc/createPurchaseReturn"] = "PurchaseReturnCreate",
        ["HSMobileOpsOrderCreateSvc/confirmPurchaseOrder"] = "PurchaseOrderConfirm",
        // 14 Dec 2026: journals made for a supervisor to post (HSMobileOpsInventJournalService); created like orders.
        ["HSMobileOpsInventJournalSvc/createAdjustment"] = "AdjustmentCreate",
        ["HSMobileOpsInventJournalSvc/createBomJournal"] = "BomJournalCreate",
        // Phase 4: a carcass breakdown - a batch order with unposted picking list and report as finished journals.
        ["HSMobileOpsInventJournalSvc/createBreakdown"] = "BreakdownCreate",
    };
    private static readonly HashSet<string> StatusOps = ["HSMobileOpsPostingSvc/getQueueStatus", "HSMobileOpsPostingSvc/processPending"];

    /// <summary>The operation that makes a document of this type (DocumentType), for the portal's document pages.</summary>
    public static string? OperationOf(string documentType) => OrderOps.FirstOrDefault(kv => kv.Value == documentType).Key;

    /// <summary>The company's rows (the portal's document pages: what handhelds and the portal created, kept <see cref="KeepFor"/>).</summary>
    public async Task<List<Posting>> ListAsync(string company, CancellationToken ct) =>
        (await rows.ListAsync(Upper(company), ct)).Select(r => r.Value).ToList();

    public async Task<Posting?> GetAsync(string company, string key, CancellationToken ct) => (await rows.GetAsync(Upper(company), key, ct))?.Value;

    public static bool Handles(string operation) => PostingOps.ContainsKey(operation) || OrderOps.ContainsKey(operation) || StatusOps.Contains(operation);

    /// <summary>Waits before the next try after a failed hand-over: 1, 2, 5, 10, 30 minutes, then hourly.</summary>
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)];
    /// <summary>A posting handed over and not heard about for this long is asked about.</summary>
    public static readonly TimeSpan AskAfter = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(16), KeepFor = TimeSpan.FromDays(30);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();
    private readonly ConcurrentDictionary<string, Task> _running = new();

    /// <summary>Background work started by an answer; tests wait for it.</summary>
    public Task Idle() => Task.WhenAll(_running.Values);

    private static string S(JsonObject r, string name) => r[name]?.ToString().Trim() ?? "";
    private static string Upper(string s) => s.Trim().ToUpperInvariant();

    /// <summary>
    /// The app's call. <paramref name="request"/> is the _request with the CallerJson the middleware set.
    /// Answers D365FO's shape for the operation.
    /// </summary>
    public async Task<JsonObject> HandleAsync(string resource, string operation, JsonObject request, CancellationToken ct)
    {
        var company = Upper(S(request, "DataAreaId"));
        if (StatusOps.Contains(operation)) return await StatusAsync(resource, operation, company, request, ct);
        var key = S(request, "IdempotencyKey");
        var posting = PostingOps.ContainsKey(operation);
        if (company.Length == 0 || key.Length == 0)
            return posting ? PostAnswer(false, "INVALID_REQUEST", "DataAreaId and IdempotencyKey are required.", null)
                : OrderAnswer("INVALID_REQUEST", "DataAreaId and IdempotencyKey are required.");

        var row = await rows.GetAsync(company, key, ct);
        if (row is null)
        {
            var p = new Posting
            {
                Company = company, Key = key, Resource = resource, Operation = operation,
                DocumentType = posting ? PostingOps[operation] : OrderOps[operation],
                SourceId = Upper(S(request, posting ? "SourceId" : "PurchId")), UserName = S(request, "UserName"),
                Request = request.ToJsonString(), ReceivedUtc = Now, NextTryUtc = Now, LineCount = LinesIn(request),
            };
            try
            {
                await rows.SaveAsync(company, key, p, ct, etag: "");
                logger.LogInformation("outbox: {Company} {Type} {Source} accepted, {Lines} line(s)", company, p.DocumentType, p.SourceId, p.LineCount);
            }
            catch (ConcurrencyException) { /* the same key at the same moment: one row */ }
            row = await rows.GetAsync(company, key, ct);
        }
        else if (posting && row.Value.State == Posting.Failed && request["Resubmit"]?.ToString() is "true" or "True")
        {
            // The worker sends a refused posting again: D365FO checks it again (reopenChecked) under the same key.
            var again = row.Value;
            var sent = JsonNode.Parse(again.Request)!.AsObject();
            sent["Resubmit"] = true;
            again.Request = sent.ToJsonString();
            again.State = Posting.Pending; again.Error = ""; again.Tries = 0; again.NextTryUtc = Now;
            try { await rows.SaveAsync(company, key, again, ct, row.ETag); } catch (ConcurrencyException) { }
            row = await rows.GetAsync(company, key, ct);
        }

        var p2 = row!.Value;
        if (!p2.Final && p2.State != Posting.Failed && p2.NextTryUtc <= Now) Kick(company, key);
        if (posting) return PostAnswer(true, "", "", p2);
        if (p2.State == Posting.Done && p2.Answer.Length > 0) return JsonNode.Parse(p2.Answer)!.AsObject();
        return OrderAnswer("RETRY", "Saved - being created.");
    }

    private static int LinesIn(JsonObject request)
    {
        try { return JsonNode.Parse(request["LinesJson"]?.ToString() ?? "[]") is JsonArray a ? a.Count : 0; }
        catch (JsonException) { return 0; }
    }

    /// <summary>D365FO's HSMobileOpsPostResponse for a posting the outbox holds.</summary>
    private static JsonObject PostAnswer(bool ok, string code, string message, Posting? p) => new()
    {
        ["Success"] = ok, ["ErrorCode"] = code, ["Message"] = message,
        ["DocumentNumber"] = p?.DocumentNumber ?? "", ["AlreadyPosted"] = false,
        ["QueueStatus"] = p is null ? "" : QueueStatus(p), ["QueueMessage"] = p?.Error ?? "",
    };

    /// <summary>The status the app knows: Pending until D365FO has posted it (or refused it).</summary>
    private static string QueueStatus(Posting p) => p.State switch
    {
        Posting.Registered or Posting.Failed or Posting.Cancelled => p.State,
        Posting.Sent => "Processing",
        _ => "Pending",
    };

    private static JsonObject OrderAnswer(string code, string message) => new()
    {
        ["Success"] = false, ["ErrorCode"] = code, ["Message"] = message, ["DocumentNumber"] = "", ["AlreadyCreated"] = false,
        ["Lines"] = new JsonArray(), ["Orders"] = new JsonArray(), ["Vendors"] = new JsonArray(), ["Reasons"] = new JsonArray(), ["Actions"] = new JsonArray(),
    };

    // -- status --------------------------------------------------------------------------------

    /// <summary>getQueueStatus / processPending: HSMobileOpsPostQueueResponse from the outbox.</summary>
    private async Task<JsonObject> StatusAsync(string resource, string operation, string company, JsonObject request, CancellationToken ct)
    {
        if (company.Length == 0) return new JsonObject { ["Success"] = false, ["Rows"] = new JsonArray() };
        var keys = S(request, "IdempotencyKeys").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<Posting> found;
        var unknown = new List<string>();
        if (keys.Length > 0)
        {
            found = [];
            foreach (var k in keys.Distinct())
            {
                if (await rows.GetAsync(company, k, ct) is { } r) found.Add(r.Value);
                else unknown.Add(k);
            }
        }
        else
        {
            found = (await rows.ListAsync(company, ct)).Select(r => r.Value).Where(p => PostingOps.ContainsKey(p.Operation))
                .OrderByDescending(p => p.ReceivedUtc).Take(50).ToList();
        }
        if (operation.EndsWith("/processPending", StringComparison.Ordinal))
            foreach (var p in found.Where(p => p.State == Posting.Pending)) Kick(company, p.Key, force: true);

        var answer = new JsonArray();
        foreach (var p in found.Where(p => PostingOps.ContainsKey(p.Operation))) answer.Add(Entry(p));
        // Postings D365FO queued before the outbox existed: D365FO still knows them.
        if (unknown.Count > 0)
        {
            try
            {
                var asked = await d365.CallServiceAsync(resource, PostingSvc, "getQueueStatus", new JsonObject
                {
                    ["DataAreaId"] = company, ["IdempotencyKeys"] = string.Join(",", unknown), ["CallerJson"] = S(request, "CallerJson"),
                }, ct);
                if (asked["Rows"] is JsonArray old) foreach (var r in old) answer.Add(r?.DeepClone());
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("outbox: {Count} older key(s) not asked of D365FO: {Error}", unknown.Count, e.Message);
            }
        }
        return new JsonObject { ["Success"] = true, ["Rows"] = answer };
    }

    /// <summary>HSMobileOpsPostQueueEntry.</summary>
    private static JsonObject Entry(Posting p)
    {
        string lines = "";
        try { lines = JsonNode.Parse(p.Request)?["LinesJson"]?.ToString() ?? ""; } catch (JsonException) { }
        return new JsonObject
        {
            ["SourceId"] = p.SourceId, ["DocumentType"] = p.DocumentType, ["Status"] = QueueStatus(p), ["ErrorMessage"] = p.Error,
            ["ReceivedUtc"] = p.ReceivedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["ProcessedUtc"] = (p.ProcessedUtc ?? new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["UserName"] = p.UserName, ["LinesJson"] = lines.Length > 2000 ? "" : lines, ["IdempotencyKey"] = p.Key,
            ["GrnId"] = p.DocumentNumber, ["LineCount"] = p.LineCount,
        };
    }

    // -- the work ------------------------------------------------------------------------------

    private void Kick(string company, string key, bool force = false)
    {
        var id = company + "|" + key;
        if (_running.ContainsKey(id)) return;
        var task = Task.Run(async () =>
        {
            try { await WorkAsync(company, key, force, CancellationToken.None); }
            catch (Exception e) { logger.LogWarning("outbox: {Company} {Key} not worked: {Error}", company, key, e.Message); }
            finally { _running.TryRemove(id, out _); }
        });
        _running.TryAdd(id, task);
    }

    /// <summary>Hands one posting to D365FO (or runs one order creation), under a lease so two instances never do it twice.</summary>
    public async Task WorkAsync(string company, string key, bool force, CancellationToken ct)
    {
        var row = await rows.GetAsync(company, key, ct);
        if (row is null) return;
        var p = row.Value;
        if (p.State != Posting.Pending || (!force && p.NextTryUtc > Now) || p.LeaseUntil > Now) return;
        p.LeaseUntil = Now + Lease;
        string etag;
        try { etag = await rows.SaveAsync(company, key, p, ct, row.ETag); }
        catch (ConcurrencyException) { return; } // another instance has it

        var parts = p.Operation.Split('/');
        var request = JsonNode.Parse(p.Request)!.AsObject();
        // The middleware does not wait for the posting: D365FO stages it and posts it in its own batch
        // task, started for the warehouse at once (HSMobileOpsPostingService.stage).
        if (PostingOps.ContainsKey(p.Operation)) request["ProcessNow"] = false;
        JsonObject? answer = null;
        string? problem = null;
        try
        {
            answer = await d365.CallServiceAsync(p.Resource, parts[0], parts[1], request, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            problem = e.Message;
        }

        p.Tries++;
        p.LeaseUntil = DateTimeOffset.MinValue;
        var code = answer?["ErrorCode"]?.ToString() ?? "";
        var ok = answer?["Success"]?.GetValue<bool>() == true;
        if (answer is null || (!ok && code is "RETRY" or "BUSY" or "D365_UNAVAILABLE"))
        {
            // Not reached, or D365FO busy: tried again later, the row stays Pending.
            p.NextTryUtc = Now + Backoff[Math.Min(p.Tries - 1, Backoff.Length - 1)];
            p.Error = "";
            logger.LogWarning("outbox: {Company} {Type} {Source} not handed over (try {Tries}): {Error}", company, p.DocumentType, p.SourceId, p.Tries, problem ?? code);
        }
        else if (OrderOps.ContainsKey(p.Operation))
        {
            // D365FO's own answer, refusal or not: the app gets it when it sends again.
            p.State = Posting.Done;
            p.Answer = answer.ToJsonString();
            p.DocumentNumber = answer["DocumentNumber"]?.ToString() ?? "";
            p.Error = ok ? "" : $"{code}: {answer["Message"]}";
            p.ProcessedUtc = Now;
            logger.LogInformation("outbox: {Company} {Type} {Doc} {Outcome}", company, p.DocumentType, p.DocumentNumber, ok ? "created" : code);
        }
        else if (!ok)
        {
            p.State = Posting.Failed;
            p.Error = (answer["Message"]?.ToString() is { Length: > 0 } m ? m : code).Trim();
            p.ProcessedUtc = Now;
        }
        else
        {
            var queue = answer["QueueStatus"]?.ToString() ?? "";
            p.SentUtc = Now;
            p.State = queue switch { "Failed" => Posting.Failed, "Registered" => Posting.Registered, "Cancelled" => Posting.Cancelled, _ => Posting.Sent };
            p.Error = queue == "Failed" ? answer["QueueMessage"]?.ToString() ?? "" : "";
            if (answer["DocumentNumber"]?.ToString() is { Length: > 0 } doc) p.DocumentNumber = doc;
            if (p.State != Posting.Sent) p.ProcessedUtc = Now;
        }
        await rows.SaveAsync(company, key, p, ct, etag);
        if (p.State != Posting.Pending && orders is not null) await orders.ChangedAsync(company, p.SourceId, ct);
    }

    // -- outcomes --------------------------------------------------------------------------------

    /// <summary>D365FO's report of a posting's outcome (/api/postings/result) or the answer to asking it.</summary>
    public async Task<bool> OutcomeAsync(string company, string key, string status, string documentNumber, string error, CancellationToken ct)
    {
        company = Upper(company);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await rows.GetAsync(company, key, ct);
            if (row is null) return false;
            var p = row.Value;
            var state = status switch { "Registered" => Posting.Registered, "Failed" => Posting.Failed, "Cancelled" => Posting.Cancelled, _ => "" };
            if (state.Length == 0 || (p.State == state && p.Error == error && (documentNumber.Length == 0 || p.DocumentNumber == documentNumber))) return true;
            p.State = state;
            p.Error = state == Posting.Failed ? error : "";
            if (documentNumber.Length > 0) p.DocumentNumber = documentNumber;
            p.ProcessedUtc = Now;
            try
            {
                await rows.SaveAsync(company, key, p, ct, row.ETag);
                logger.LogInformation("outbox: {Company} {Type} {Source} {State} {Doc}", company, p.DocumentType, p.SourceId, state, documentNumber);
                if (orders is not null) await orders.ChangedAsync(company, p.SourceId, ct);
                return true;
            }
            catch (ConcurrencyException) { }
        }
        return false;
    }

    /// <summary>
    /// Every minute: postings not yet handed over whose time has come, and postings handed over and not
    /// heard about, asked of D365FO 40 keys at a time (Failed ones hourly: D365FO's own retry may post them).
    /// Old finished rows go after KeepFor.
    /// </summary>
    public async Task<int> SweepAsync(IEnumerable<string> companies, CancellationToken ct)
    {
        var n = 0;
        foreach (var company in companies.Select(Upper).Distinct())
        {
            var all = await rows.ListAsync(company, ct);
            foreach (var r in all.Where(r => r.Value.State == Posting.Pending && r.Value.NextTryUtc <= Now))
            {
                await WorkAsync(company, r.Value.Key, false, ct);
                n++;
            }
            var ask = all.Select(r => r.Value).Where(p => PostingOps.ContainsKey(p.Operation)
                && ((p.State == Posting.Sent && Now - (p.SentUtc ?? p.ReceivedUtc) >= AskAfter)
                    || (p.State == Posting.Failed && Now - p.ReceivedUtc < TimeSpan.FromDays(14) && Now.Minute == 0))).ToList();
            foreach (var group in ask.GroupBy(p => p.Resource))
            foreach (var chunk in group.Chunk(40))
            {
                try
                {
                    var answer = await d365.CallServiceAsync(group.Key, PostingSvc, "getQueueStatus", new JsonObject
                    {
                        ["DataAreaId"] = company, ["IdempotencyKeys"] = string.Join(",", chunk.Select(p => p.Key)),
                        ["CallerJson"] = """{"UserId":"","Active":false,"DeviceId":"middleware"}""",
                    }, ct);
                    foreach (var e in (answer["Rows"] as JsonArray ?? []).OfType<JsonObject>())
                        if (await OutcomeAsync(company, S(e, "IdempotencyKey"), S(e, "Status"), S(e, "GrnId"), S(e, "ErrorMessage"), ct)) n++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("outbox: {Company} postings not asked of D365FO: {Error}", company, e.Message);
                    break;
                }
            }
            foreach (var r in all.Where(r => r.Value.Final && Now - r.Value.ReceivedUtc > KeepFor))
                await rows.DeleteAsync(company, r.Value.Key, ct);
        }
        return n;
    }

    // -- D365FO's report --------------------------------------------------------------------------

    /// <summary>
    /// Checks a report from D365FO: body signed with HMAC-SHA256 under the key the middleware gave
    /// D365FO (header X-HSMO-Signature, base64), and not older than 10 minutes.
    /// </summary>
    public static bool Signed(byte[] key, string body, string? signature)
    {
        if (key.Length == 0 || string.IsNullOrEmpty(signature)) return false;
        byte[] given;
        try { given = Convert.FromBase64String(signature.Trim()); } catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body)), given);
    }

    /// <summary>The report: {"Company","IdempotencyKey","Status","GrnId","ErrorMessage","Utc"}.</summary>
    public async Task<(int Status, string Message)> ReportAsync(byte[] key, string body, string? signature, CancellationToken ct)
    {
        if (!Signed(key, body, signature)) return (401, "Not signed with the middleware's key.");
        JsonObject? r;
        try { r = JsonNode.Parse(body) as JsonObject; } catch (JsonException) { r = null; }
        if (r is null) return (400, "Not JSON.");
        if (!DateTimeOffset.TryParse(S(r, "Utc"), out var at) || (Now - at).Duration() > TimeSpan.FromMinutes(10))
            return (400, "Utc missing or more than 10 minutes off.");
        var ok = await OutcomeAsync(S(r, "Company"), S(r, "IdempotencyKey"), S(r, "Status"), S(r, "GrnId"), S(r, "ErrorMessage"), ct);
        return ok ? (200, "") : (404, "No such posting.");
    }
}
