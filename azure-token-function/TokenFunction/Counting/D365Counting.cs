// The D365FO side of a count: on-hand for variance, the counting journal, posting
// (HSMobileOpsCountJournalSvc in the HSMobileOps model; docs/middleware-spec.md phase 2).
using System.Globalization;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Counting;

public sealed record JournalStatus(string JournalId, bool Exists, bool Posted, DateTimeOffset? PostedAt, int LineCount);

public interface ID365Counting
{
    /// <summary>Physical on-hand and unit cost per line's stock key, in the same order; null when D365FO can't be asked.</summary>
    Task<IReadOnlyList<(decimal OnHand, decimal? UnitCost)>?> OnHandAsync(string resource, string company, string store, IReadOnlyList<CountLine> lines, CancellationToken ct);
    /// <summary>Creates (journalId blank) or replaces the lines of the counting journal. Answers the journal id.</summary>
    Task<(string JournalId, string Error)> WriteJournalAsync(string resource, string company, string store, string journalId, string reference,
        IReadOnlyList<(CountLine Key, decimal Counted)> lines, CancellationToken ct);
    Task<string> PostAsync(string resource, string company, string journalId, CancellationToken ct);
    Task<IReadOnlyList<JournalStatus>> StatusAsync(string resource, string company, IReadOnlyList<string> journalIds, CancellationToken ct);
}

public sealed class D365Counting(TokenService tokens) : ID365Counting
{
    public const string ServicePath = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsCountJournalSvc/";

    private static JsonObject Key(CountLine l) => new()
    {
        ["ItemId"] = l.ItemId, ["ConfigId"] = l.ConfigId, ["InventSizeId"] = l.InventSizeId, ["InventColorId"] = l.InventColorId,
        ["InventStyleId"] = l.InventStyleId, ["InventBatchId"] = l.InventBatchId, ["InventSerialId"] = l.InventSerialId,
        ["WMSLocationId"] = l.WMSLocationId,
    };

    private Task<JsonObject> Call(string resource, string operation, JsonObject request, CancellationToken ct) =>
        tokens.CallAsync(resource, ServicePath, operation, request, ct);

    private static string Fail(JsonObject a) => a["Success"]?.GetValue<bool>() == true ? "" :
        $"{a["ErrorCode"]?.ToString()}: {a["Message"]?.ToString()}".Trim(' ', ':');

    public async Task<IReadOnlyList<(decimal OnHand, decimal? UnitCost)>?> OnHandAsync(string resource, string company, string store, IReadOnlyList<CountLine> lines, CancellationToken ct)
    {
        if (lines.Count == 0) return [];
        try
        {
            var a = await Call(resource, "getOnHand", new JsonObject
            {
                ["DataAreaId"] = company, ["InventLocationId"] = store,
                ["StockKeysJson"] = new JsonArray(lines.Select(l => (JsonNode)Key(l)).ToArray()).ToJsonString(),
            }, ct);
            if (Fail(a).Length > 0) return null;
            var rows = JsonNode.Parse(a["RowsJson"]?.ToString() ?? "[]")!.AsArray();
            // UnitCost is missing from an AOS older than 1 Dec 2026: null, shown as not known.
            return rows.Select(r => (decimal.Parse(r!["OnHand"]!.ToString(), CultureInfo.InvariantCulture),
                r["UnitCost"] is { } c && decimal.TryParse(c.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) ? cost : (decimal?)null)).ToList();
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    public async Task<(string JournalId, string Error)> WriteJournalAsync(string resource, string company, string store, string journalId, string reference,
        IReadOnlyList<(CountLine Key, decimal Counted)> lines, CancellationToken ct)
    {
        var a = await Call(resource, "writeJournal", new JsonObject
        {
            ["DataAreaId"] = company, ["InventLocationId"] = store, ["JournalId"] = journalId, ["Reference"] = reference,
            ["LinesJson"] = new JsonArray(lines.Select(l => { var o = Key(l.Key); o["Counted"] = l.Counted; return (JsonNode)o; }).ToArray()).ToJsonString(),
        }, ct);
        var err = Fail(a);
        return err.Length > 0 ? ("", err) : (a["JournalId"]?.ToString() ?? "", "");
    }

    public async Task<string> PostAsync(string resource, string company, string journalId, CancellationToken ct) =>
        Fail(await Call(resource, "postJournal", new JsonObject { ["DataAreaId"] = company, ["JournalId"] = journalId }, ct));

    public async Task<IReadOnlyList<JournalStatus>> StatusAsync(string resource, string company, IReadOnlyList<string> journalIds, CancellationToken ct)
    {
        var a = await Call(resource, "journalStatus", new JsonObject
        {
            ["DataAreaId"] = company, ["JournalIdsJson"] = new JsonArray(journalIds.Select(i => (JsonNode)i).ToArray()).ToJsonString(),
        }, ct);
        if (Fail(a).Length > 0) return [];
        return JsonNode.Parse(a["RowsJson"]?.ToString() ?? "[]")!.AsArray().Select(r => new JournalStatus(
            r!["JournalId"]!.ToString(), r["Exists"]?.GetValue<bool>() == true, r["Posted"]?.GetValue<bool>() == true,
            DateTimeOffset.TryParse(r["PostedDateTime"]?.ToString(), CultureInfo.InvariantCulture, out var at) ? at : null,
            r["LineCount"]?.GetValue<int>() ?? 0)).ToList();
    }
}
