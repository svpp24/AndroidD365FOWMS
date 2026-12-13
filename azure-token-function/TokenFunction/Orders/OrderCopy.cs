// Plan step 3 (docs/middleware-data-plan.md, user 13 Dec 2026: open orders copied, changes every
// 5 minutes, read on miss). The middleware keeps D365FO's own answers to the order reads, so the
// answers stay exactly what D365FO's services compute (open lines, staged quantities, blocks):
//
//   fresh   an answer younger than Fresh (5 minutes) is answered from the copy
//   miss    otherwise D365FO is asked (15 s limit) and the copy updated - a new PO is found at once
//   stale   when D365FO is slow or down, the last copy is answered: work never stops for it
//   warm    every 5 minutes the answers asked for in the last RefreshWithin are read again, one at a
//           time (d365-load-rule), so lists and orders in use are fresh before anyone asks
//   forget  an answer nobody asked for in ForgetAfter is dropped
//
// Only answers with Success true are kept: a NOT_FOUND is asked again next time (a PO raised a
// minute ago). Answers that depend on the worker (OrderCreateSvc checks the caller's warehouses)
// are kept per caller and never read in the background.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Orders;

public sealed record OrderAnswer(string Resource, string Operation, string Request, bool PerCaller, string Answer,
    DateTimeOffset At, DateTimeOffset AskedAt, string Company, string OrderId);

public sealed class OrderCopy(IBlobs blobs, ISkuD365 d365, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5), RefreshWithin = TimeSpan.FromHours(12), ForgetAfter = TimeSpan.FromDays(7);
    private const string IndexPath = "orders/index.json";

    /// <summary>The order reads answered from the copy; true = the answer depends on the worker.</summary>
    private static readonly Dictionary<string, bool> Operations = new(StringComparer.Ordinal)
    {
        ["HSMobileOpsPurchListSvc/getOpenOrders"] = false, ["HSMobileOpsPurchListSvc/getOrdersForDate"] = false,
        ["HSMobileOpsReceivingSvc/getPurchaseOrder"] = false, ["HSMobileOpsReceivingSvc/getLinesForItem"] = false,
        ["HSMobileOpsOrderCreateSvc/getPurchaseOrder"] = true, ["HSMobileOpsOrderCreateSvc/listPurchaseOrdersToConfirm"] = true,
        ["HSMobileOpsTransferListSvc/listTransferOrders"] = false,
        ["HSMobileOpsTransferSvc/getTransferOrder"] = false, ["HSMobileOpsTransferSvc/getLinesForItem"] = false,
    };

    public static bool Handles(string operation) => Operations.ContainsKey(operation);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, OrderAnswer> _answers = new();
    private int _indexLoaded;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    /// <summary>The copy's key: environment, operation and the request without the caller (with it when the answer depends on the worker).</summary>
    public static string Key(string resource, string operation, JsonObject request)
    {
        var perCaller = Operations.GetValueOrDefault(operation);
        var text = resource + "|" + operation + "|" + Canonical(request, perCaller);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..40].ToLowerInvariant();
    }

    private static string Canonical(JsonObject request, bool withCaller)
    {
        var sorted = new JsonObject();
        foreach (var (name, value) in request.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!withCaller && name.Equals("CallerJson", StringComparison.OrdinalIgnoreCase)) continue;
            var v = value?.ToString().Trim() ?? "";
            if (name is "DataAreaId" or "WarehouseId" or "PurchId" or "TransferId" or "ItemId") v = v.ToUpperInvariant();
            sorted[name] = v;
        }
        return sorted.ToJsonString();
    }

    private static string Path(string key) => $"orders/{key}.json";

    /// <summary>The kept answer, fresh or not; null when never kept.</summary>
    public async Task<OrderAnswer?> GetAsync(string key, CancellationToken ct)
    {
        await LoadIndexAsync(ct);
        if (_answers.TryGetValue(key, out var kept) && kept.Answer.Length > 0) return kept;
        if (await blobs.GetAsync(Path(key), ct) is not { } file) return null;
        try
        {
            var found = JsonSerializer.Deserialize<OrderAnswer>(file.Data);
            // The index may know it newer (asked, or changed by a posting) than the file says.
            if (found is not null && kept is not null) found = found with { AskedAt = kept.AskedAt, At = kept.At < found.At ? kept.At : found.At };
            if (found is not null) _answers[key] = found;
            return found;
        }
        catch (JsonException) { return null; }
    }

    public bool IsFresh(OrderAnswer a) => _clock() - a.At < Fresh;

    /// <summary>A worker asked: counts towards keeping it warm.</summary>
    public void Asked(string key)
    {
        if (_answers.TryGetValue(key, out var a)) _answers[key] = a with { AskedAt = _clock() };
    }

    /// <summary>Keeps D365FO's answer when it is a success; false when it was not kept.</summary>
    public async Task<bool> PutAsync(string key, string resource, string operation, JsonObject request, byte[] answer, CancellationToken ct)
    {
        if (!Succeeded(answer)) return false;
        var perCaller = Operations.GetValueOrDefault(operation);
        var now = _clock();
        var entry = new OrderAnswer(resource, operation, Canonical(request, perCaller), perCaller, Encoding.UTF8.GetString(answer), now, now,
            request["DataAreaId"]?.ToString().Trim().ToUpperInvariant() ?? "", OrderOf(request));
        _answers[key] = entry;
        await blobs.PutAsync(Path(key), JsonSerializer.SerializeToUtf8Bytes(entry), "application/json", ct);
        return true;
    }

    public static bool Succeeded(byte[] answer)
    {
        try { return JsonNode.Parse(answer)?["Success"]?.GetValue<bool>() == true; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return false; }
    }

    private static string OrderOf(JsonObject request) =>
        (request["PurchId"] ?? request["TransferId"])?.ToString().Trim().ToUpperInvariant() ?? "";

    /// <summary>
    /// After the middleware posted to an order (plan step 6): its answers, and every list of the company,
    /// are asked of D365FO again at the next look, so the next worker sees what is left.
    /// </summary>
    public async Task ChangedAsync(string company, string orderId, CancellationToken ct)
    {
        await LoadIndexAsync(ct);
        company = company.Trim().ToUpperInvariant();
        orderId = orderId.Trim().ToUpperInvariant();
        foreach (var (key, a) in _answers)
            if (a.Company == company && (a.OrderId.Length == 0 || a.OrderId == orderId))
                _answers[key] = a with { At = DateTimeOffset.MinValue };
    }

    /// <summary>
    /// The 5-minute warm-up: answers asked for lately and older than Fresh are read again, one at a time,
    /// until <paramref name="budget"/> is spent. Returns how many were read.
    /// </summary>
    public async Task<int> RefreshAsync(TimeSpan budget, CancellationToken ct)
    {
        if (!await _refresh.WaitAsync(0, ct)) return 0;
        try
        {
            await LoadIndexAsync(ct);
            var until = _clock() + budget;
            var read = 0;
            foreach (var (key, a) in _answers.OrderBy(e => e.Value.At).ToList())
            {
                if (_clock() - a.AskedAt > ForgetAfter)
                {
                    _answers.TryRemove(key, out _);
                    await blobs.DeleteAsync(Path(key), ct);
                    continue;
                }
                if (a.PerCaller || _clock() - a.AskedAt > RefreshWithin || IsFresh(a)) continue;
                if (_clock() > until) break;
                var parts = a.Operation.Split('/');
                var request = JsonNode.Parse(a.Request)!.AsObject();
                request["CallerJson"] = """{"UserId":"","Active":false,"DeviceId":"middleware"}""";
                try
                {
                    var answer = await d365.CallServiceAsync(a.Resource, parts[0], parts[1], request, ct);
                    var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
                    if (Succeeded(bytes))
                    {
                        var entry = a with { Answer = answer.ToJsonString(), At = _clock() };
                        _answers[key] = entry;
                        await blobs.PutAsync(Path(key), JsonSerializer.SerializeToUtf8Bytes(entry), "application/json", ct);
                    }
                    read++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // D365FO down: the copy stays as it is and is tried again in 5 minutes.
                    logger.LogWarning("order copy: {Operation} not read: {Error}", a.Operation, e.Message);
                    break;
                }
            }
            await SaveIndexAsync(ct);
            return read;
        }
        finally
        {
            _refresh.Release();
        }
    }

    // The index: which answers exist and when they were asked, so the warm-up knows them after a restart.
    private async Task LoadIndexAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _indexLoaded, 1) == 1) return;
        if (await blobs.GetAsync(IndexPath, ct) is not { } file) return;
        try
        {
            foreach (var (key, a) in JsonSerializer.Deserialize<Dictionary<string, OrderAnswer>>(file.Data) ?? [])
                _answers.TryAdd(key, a);
        }
        catch (JsonException e) { logger.LogWarning("order copy: index not read: {Error}", e.Message); }
    }

    private Task SaveIndexAsync(CancellationToken ct) =>
        blobs.PutAsync(IndexPath, JsonSerializer.SerializeToUtf8Bytes(_answers.ToDictionary(e => e.Key, e => e.Value with { Answer = "" })), "application/json", ct);
}
