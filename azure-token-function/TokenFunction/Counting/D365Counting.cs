// The D365FO side of a count: on-hand for variance, the counting journal, posting
// (HSMobileOpsCountJournalSvc in the HSMobileOps model; docs/middleware-spec.md phase 2).
using System.Globalization;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>D365FO's Inventory hub parameters for one count type (HSMobileOpsCountParameters).</summary>
public sealed record CountParameter(string CountType, string JournalNameId, string JournalName, bool AllowPosting);

public sealed record JournalStatus(string JournalId, bool Exists, bool Posted, DateTimeOffset? PostedAt, int LineCount);

public interface ID365Counting
{
    /// <summary>Physical on-hand and unit cost per line's stock key, in the same order; null when D365FO can't be asked.</summary>
    Task<IReadOnlyList<(decimal OnHand, decimal? UnitCost)>?> OnHandAsync(string resource, string company, string store, IReadOnlyList<CountLine> lines, CancellationToken ct);
    /// <summary>Creates (journalId blank) or replaces the lines of the counting journal. Answers the journal id.</summary>
    Task<(string JournalId, string Error, int Lines)> WriteJournalAsync(string resource, string company, string store, string journalId, string reference,
        IReadOnlyList<(CountLine Key, decimal Counted)> lines, CancellationToken ct, string countType = "", bool differencesOnly = false);
    /// <summary>Posts the journal; D365FO refuses POSTING_NOT_ALLOWED when its parameters don't allow it for the count type.</summary>
    Task<string> PostAsync(string resource, string company, string journalId, CancellationToken ct, string countType = "");
    /// <summary>Inventory hub parameters per count type (Hazard, WallToWall, Cycle); null when D365FO can't be asked.</summary>
    Task<IReadOnlyList<CountParameter>?> ParametersAsync(string resource, string company, CancellationToken ct);
    /// <summary>
    /// The items D365FO holds stock of at one location of the store (getLocationItems, all pages); null when
    /// D365FO can't be reached. Throws InvalidOperationException when D365FO refuses (e.g. an AOS without the operation).
    /// </summary>
    Task<IReadOnlyList<string>?> LocationItemsAsync(string resource, string company, string store, string location, CancellationToken ct);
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

    public async Task<(string JournalId, string Error, int Lines)> WriteJournalAsync(string resource, string company, string store, string journalId, string reference,
        IReadOnlyList<(CountLine Key, decimal Counted)> lines, CancellationToken ct, string countType = "", bool differencesOnly = false)
    {
        var a = await Call(resource, "writeJournal", new JsonObject
        {
            ["DataAreaId"] = company, ["InventLocationId"] = store, ["JournalId"] = journalId, ["Reference"] = reference, ["CountType"] = countType,
            ["DifferencesOnly"] = differencesOnly,
            ["LinesJson"] = new JsonArray(lines.Select(l => { var o = Key(l.Key); o["Counted"] = l.Counted; return (JsonNode)o; }).ToArray()).ToJsonString(),
        }, ct);
        var err = Fail(a);
        return err.Length > 0 ? ("", err, 0) : (a["JournalId"]?.ToString() ?? "", "", int.TryParse(a["LineCount"]?.ToString(), out var n) ? n : 0);
    }

    public const int LocationItemsPage = 100000;

    public async Task<IReadOnlyList<string>?> LocationItemsAsync(string resource, string company, string store, string location, CancellationToken ct)
    {
        var items = new List<string>();
        try
        {
            for (var after = ""; ;)
            {
                var a = await Call(resource, "getLocationItems", new JsonObject
                {
                    ["DataAreaId"] = company, ["InventLocationId"] = store, ["WMSLocationId"] = location, ["AfterItemId"] = after, ["PageSize"] = LocationItemsPage,
                }, ct);
                if (Fail(a) is { Length: > 0 } refused) throw new InvalidOperationException($"D365FO did not give the items at location {location}: {refused}");
                var page = JsonNode.Parse(a["RowsJson"]?.ToString() ?? "[]")!.AsArray().Select(r => r?.ToString() ?? "").Where(r => r.Length > 0).ToList();
                items.AddRange(page);
                if (page.Count < LocationItemsPage) return items;
                after = page[^1];
            }
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException)
        {
            return null;
        }
    }

    public async Task<string> PostAsync(string resource, string company, string journalId, CancellationToken ct, string countType = "") =>
        Fail(await Call(resource, "postJournal", new JsonObject { ["DataAreaId"] = company, ["JournalId"] = journalId, ["CountType"] = countType }, ct));

    public async Task<IReadOnlyList<CountParameter>?> ParametersAsync(string resource, string company, CancellationToken ct)
    {
        try
        {
            var a = await Call(resource, "getCountParameters", new JsonObject { ["DataAreaId"] = company }, ct);
            if (Fail(a).Length > 0) return null;
            return JsonNode.Parse(a["RowsJson"]?.ToString() ?? "[]")!.AsArray().Select(r => new CountParameter(
                r!["CountType"]?.ToString() ?? "", r["JournalNameId"]?.ToString() ?? "", r["JournalName"]?.ToString() ?? "",
                r["AllowPosting"]?.GetValue<bool>() == true)).ToList();
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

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
