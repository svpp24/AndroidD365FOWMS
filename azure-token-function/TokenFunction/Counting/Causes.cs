using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Postings;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>One counted item at one location with D365FO's on-hand: what a cause is looked for on.</summary>
/// <param name="Key">The caller's key for the line (a review row's key, a result's item and location).</param>
/// <param name="Item">The item and its product dimensions, no location: lines of the same stock elsewhere share it.</param>
public sealed record CauseLine(string Key, string ItemId, string Item, string Location, decimal Counted, decimal OnHand)
{
    public decimal Difference => Counted - OnHand;
}

/// <summary>The likely cause of a difference: its name, Strong or Possible, what points to it, and the posting it is about.</summary>
public sealed record Cause(string Name, string Strength, string Evidence, string Posting = "");

/// <summary>A receipt, transfer receipt or transfer shipment of one item still in the outbox (waiting, sent or failed).</summary>
public sealed record WaitingPosting(string Kind, string ItemId, string Store, decimal Quantity, string Unit, string Document, string State, string Key, DateTimeOffset Received);

/// <summary>
/// Likely causes of count differences (counting plan phase 2, 18 Dec 2026): plain rules on what the middleware holds, no
/// D365FO service and no AI. Worked out for supervisors only; a cause never decides anything.
/// </summary>
public static class Causes
{
    public const string ReceiptNotPosted = "Receipt not posted", TransferNotReceived = "Transfer not received",
        TransferNotShipped = "Transfer not shipped", WrongUnit = "Wrong unit", WrongLocation = "Wrong location", NoCause = "No cause found";
    public const string Strong = "Strong", Possible = "Possible";
    /// <summary>Outbox document types, by the cause they point to.</summary>
    public const string Receipt = "Registration", TransferIn = "TransferReceipt", TransferOut = "TransferShipment";

    /// <summary>
    /// The cause of one line: the first Strong match in the plan's order, else the first Possible one, else "No cause found".
    /// Null when the line has no difference. <paramref name="factors"/>: the item's unit factors to its inventory unit.
    /// <paramref name="others"/>: the other lines (this count, and counts open with it); a bin is never a location.
    /// </summary>
    public static Cause? Find(CauseLine line, IReadOnlyList<WaitingPosting> waiting, IReadOnlyList<(string Unit, decimal Factor)> factors, IReadOnlyList<CauseLine> others)
    {
        var diff = line.Difference;
        if (diff == 0) return null;
        var found = new List<Cause>();
        // Goods that arrived but were not received make the count higher than D365FO, never lower; a shipment not posted, lower.
        if (diff > 0) found.AddRange(FromPostings(line, waiting, Receipt, ReceiptNotPosted, diff, factors));
        if (diff > 0) found.AddRange(FromPostings(line, waiting, TransferIn, TransferNotReceived, diff, factors));
        if (diff < 0) found.AddRange(FromPostings(line, waiting, TransferOut, TransferNotShipped, -diff, factors));
        if (line.OnHand != 0)
            foreach (var (unit, f) in factors.Where(x => x.Factor > 0 && x.Factor != 1))
            {
                if (line.Counted == line.OnHand * f)
                {
                    found.Add(new Cause(WrongUnit, Strong, $"Counted {N(line.Counted)} is D365FO's {N(line.OnHand)} times {N(f)}: the count may be in single units where {unit} was meant."));
                    break;
                }
                if (line.Counted * f == line.OnHand)
                {
                    found.Add(new Cause(WrongUnit, Strong, $"D365FO's {N(line.OnHand)} is {N(line.Counted)} {unit} of {N(f)}: the count may be in {unit} instead of single units."));
                    break;
                }
            }
        foreach (var o in others.Where(o => o.Key != line.Key && o.Item.Equals(line.Item, StringComparison.OrdinalIgnoreCase)
                     && !o.Location.Equals(line.Location, StringComparison.OrdinalIgnoreCase) && o.Difference != 0 && Math.Sign(o.Difference) != Math.Sign(diff)))
        {
            var where = o.Location.Length == 0 ? "no location" : o.Location;
            found.Add(o.Difference == -diff
                ? new Cause(WrongLocation, Strong, $"{where} is {N(Math.Abs(o.Difference))} {(o.Difference < 0 ? "short" : "over")}: the same quantity, the other way.")
                : new Cause(WrongLocation, Possible, $"{where} is {N(Math.Abs(o.Difference))} {(o.Difference < 0 ? "short" : "over")}."));
        }
        return found.FirstOrDefault(c => c.Strength == Strong) ?? found.FirstOrDefault()
            ?? new Cause(NoCause, "", "Nothing in the middleware explains it. Check by hand.");
    }

    private static IEnumerable<Cause> FromPostings(CauseLine line, IReadOnlyList<WaitingPosting> waiting, string kind, string name, decimal gap,
        IReadOnlyList<(string Unit, decimal Factor)> factors)
    {
        var mine = waiting.Where(w => w.Kind == kind && w.ItemId.Equals(line.ItemId, StringComparison.OrdinalIgnoreCase)).OrderBy(w => w.Received).ToList();
        if (mine.Count == 0) yield break;
        decimal Inv(WaitingPosting w) => w.Quantity * (factors.FirstOrDefault(f => f.Unit.Equals(w.Unit, StringComparison.OrdinalIgnoreCase)) is { Factor: > 0 } u ? u.Factor : 1);
        var same = mine.FirstOrDefault(w => Inv(w) == gap);
        var total = mine.Sum(Inv);
        var pick = same ?? mine[0];
        var state = pick.State == Posting.Failed ? "failed" : "waiting";
        var doc = pick.Document.Length > 0 ? pick.Document : "a document";
        yield return new Cause(name, same is not null || total == gap ? Strong : Possible,
            $"{(kind == TransferOut ? "Shipment" : "Receipt")} of {N(pick.Quantity)} {pick.Unit} for {doc} is {state} in the middleware since {pick.Received:d MMM HH:mm} UTC"
            + (mine.Count > 1 ? $" ({mine.Count} postings, {N(total)} in all)." : "."), pick.Key);
    }

    private static string N(decimal d) => d.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The receipt and transfer lines of one store in postings not finished yet (waiting, sent or failed).</summary>
    public static List<WaitingPosting> Waiting(IEnumerable<Posting> postings, string store)
    {
        var list = new List<WaitingPosting>();
        foreach (var p in postings)
        {
            if (p.Final || p.State == Posting.Cancelled || p.DocumentType is not (Receipt or TransferIn or TransferOut)) continue;
            JsonObject? request;
            try { request = JsonNode.Parse(p.Request) as JsonObject; } catch (JsonException) { continue; }
            if (request is null) continue;
            JsonArray lines;
            try { lines = JsonNode.Parse(request["LinesJson"]?.ToString() ?? "[]") as JsonArray ?? []; } catch (JsonException) { continue; }
            var head = (request["WarehouseId"] ?? (p.DocumentType == TransferOut ? request["FromWarehouseId"] : request["ToWarehouseId"]))?.ToString() ?? "";
            foreach (var l in lines.OfType<JsonObject>())
            {
                var wh = l["WarehouseId"]?.ToString() is { Length: > 0 } w ? w : head;
                if (!wh.Trim().Equals(store.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                var item = l["ItemId"]?.ToString()?.Trim() ?? "";
                if (item.Length == 0 || !decimal.TryParse(l["Quantity"]?.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var q)) continue;
                list.Add(new WaitingPosting(p.DocumentType, item, wh.Trim(), q, l["UnitId"]?.ToString() ?? "", p.DocumentNumber.Length > 0 ? p.DocumentNumber : p.SourceId, p.State, p.Key, p.ReceivedUtc));
            }
        }
        return list;
    }
}

/// <summary>Gathers what the cause rules need - the store's postings and the items' unit factors - once per question.</summary>
public sealed class CauseFinder(Func<string, CancellationToken, Task<IReadOnlyList<Posting>>> postings,
    Func<string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<(string Unit, decimal Factor)>>>> units,
    ILogger logger)
{
    /// <summary>Causes of the lines with a difference, by line key. What can't be read is left out; it never fails the review.</summary>
    public async Task<Dictionary<string, Cause>> FindAsync(CountHeader h, IReadOnlyList<CauseLine> lines, CancellationToken ct)
    {
        var differing = lines.Where(l => l.Difference != 0).ToList();
        if (differing.Count == 0) return [];
        IReadOnlyList<WaitingPosting> waiting = [];
        try { waiting = Causes.Waiting(await postings(h.Company, ct), h.Store); }
        catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Causes for {CountId}: the outbox was not read", h.CountId); }
        IReadOnlyDictionary<string, IReadOnlyList<(string Unit, decimal Factor)>> factors = new Dictionary<string, IReadOnlyList<(string, decimal)>>();
        try { factors = await units(h.Resource, h.Company, differing.Select(l => l.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct); }
        catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Causes for {CountId}: unit factors were not read", h.CountId); }
        var found = new Dictionary<string, Cause>();
        foreach (var l in differing)
            if (Causes.Find(l, waiting, factors.TryGetValue(l.ItemId.ToUpperInvariant(), out var f) ? f : [], lines) is { } c) found[l.Key] = c;
        return found;
    }

    /// <summary>
    /// Unit factors from the middleware's item copy (getItemUnits, 500 items a question), by item (upper case). Empty when the
    /// copy is not ready. <paramref name="ask"/>: SkuLookups.HandleAsync.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<(string Unit, decimal Factor)>>> UnitsFromCopyAsync(
        Func<string, string, JsonObject, CancellationToken, Task<JsonObject?>> ask, string resource, string company, IReadOnlyList<string> items, CancellationToken ct)
    {
        var by = new Dictionary<string, IReadOnlyList<(string Unit, decimal Factor)>>();
        foreach (var chunk in items.Chunk(500))
        {
            var request = new JsonObject
            {
                ["DataAreaId"] = company,
                ["ItemsJson"] = new JsonArray(chunk.Select(i => (JsonNode)new JsonObject { ["ItemId"] = i }).ToArray()).ToJsonString(),
            };
            var answer = await ask(resource, "HSMobileOpsUnitSvc/getItemUnits", request, ct);
            if (answer?["Items"] is not JsonArray got) return by;
            foreach (var it in got.OfType<JsonObject>())
                by[(it["ItemId"]?.ToString() ?? "").ToUpperInvariant()] = (it["Units"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(u => (u["UnitId"]?.ToString() ?? "", decimal.TryParse(u["Factor"]?.ToString(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : 0m)).ToList();
        }
        return by;
    }
}
