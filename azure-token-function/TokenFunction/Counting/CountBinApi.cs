// The handheld's bin-count calls, answered by the middleware itself (not passed on to D365FO):
//   POST /api/services/HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/{operation}
// Same shape as every HSMobileOps service the app calls: {"_request": {...}} in,
// {"Success", "ErrorCode", "Message", "PayloadJson"} out (PayloadJson a JSON string, as the app's
// other count services send it). The device comes from the gateway session, never the body.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Counting;

public sealed class CountBinApi(CountService counts, Push.PushService? push = null, Hub.ID365Hub? d365 = null)
{
    public const string Prefix = "HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    public async Task<GatewayAnswer> HandleAsync(Session session, string operation, byte[] body, CancellationToken ct)
    {
        JsonObject req;
        try
        {
            req = JsonNode.Parse(Encoding.UTF8.GetString(body))?["_request"]?.AsObject() ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Answer(400, CountResult.No("INVALID_REQUEST", "The body must be {\"_request\": {...}}."));
        }
        string S(string name) => req[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : req[name]?.ToString() ?? "";
        var company = S("DataAreaId").ToUpperInvariant();
        if (company.Length == 0) return Answer(400, CountResult.No("INVALID_REQUEST", "DataAreaId is required."));
        var who = new Actor(S("UserName").Length > 0 ? S("UserName") : "unknown", "Handheld " + session.DeviceId);

        var result = operation switch
        {
            "listCounts" => CountResult.Ok((await counts.WorkAsync(company, S("WarehouseId"), ct))
                // Assigned bins (user, 15 Dec 2026): a count with nothing left for this worker is not on their list.
                .Where(v => v.Bins.Any(b => CountRules.ToDo(b) && CountRules.MayCount(b, S("UserName")))).Select(v => Summary(v, S("UserName"))).ToList()),
            "getCount" => await GetCount(company, S("CountId"), S("UserName"), ct),
            // The worker's own counted lines in a count (the handheld's "Items in count" enquiry); never anybody else's.
            "myLines" => CountResult.Ok((await counts.CountedByAsync(company, S("CountId"), who.User, ct)).Select(m => new
            {
                m.BinId, m.Version, m.InProgress,
                Lines = m.Lines.Select(l => new { l.ItemId, l.Quantity, l.UnitId }).ToList(),
            }).ToList()),
            "listRecounts" => CountResult.Ok((await counts.WorkAsync(company, S("WarehouseId"), ct))
                .SelectMany(v => v.Bins.Where(b => b.State == BinStates.RecountRequested && CountRules.MayCount(b, S("UserName"))).Select(b => new
                {
                    // The location to recount in: the bin's own, else where it was counted last (an "All locations" count).
                    v.Header.CountId, b.BinId, Location = b.Location.Length > 0 ? b.Location : b.Latest?.Location ?? "", b.Description, b.RecountAskedBy, Recount = b.Versions.Count, v.Header.NoBins,
                    // Blind: only which items, never a quantity (19 Dec 2026). Older apps ignore it; the middleware keeps only these.
                    b.RecountItems,
                })).ToList()),
            // "Already counted?": the day starts where the handheld is, so it says when; at most two days back.
            "whereCounted" => S("ItemId").Length == 0 || S("WarehouseId").Length == 0 || !DateTimeOffset.TryParse(S("Since"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var since)
                ? CountResult.No("INVALID_REQUEST", "ItemId, WarehouseId and Since are required.")
                : CountResult.Ok(await counts.WhereCountedAsync(company, S("WarehouseId"), S("ItemId"), S("UserName"),
                    since < DateTimeOffset.UtcNow.AddDays(-2) ? DateTimeOffset.UtcNow.AddDays(-2) : since, ct)),
            "claimBin" => await counts.ClaimBinAsync(company, S("CountId"), S("BinId"), who, ct, session.DeviceId),
            "submitBin" => await Submit(company, S("CountId"), S("BinId"), S("SubmissionId"), S("Empty").Equals("true", StringComparison.OrdinalIgnoreCase),
                S("LinesJson"), session.DeviceId, who, ct, S("ClaimId"), S("Location")),
            "saveProgress" => Lines(S("LinesJson"), out var progress) is { } bad ? bad
                : await counts.SaveProgressAsync(company, S("CountId"), S("BinId"), S("ClaimId"), progress, session.DeviceId, who, ct),
            "releaseClaim" => await counts.ReleaseClaimAsync(company, S("CountId"), S("BinId"), S("ClaimId"), who, ct),
            // Push (Push/Push.cs): the Firebase ids to start with, and this handheld's token for its store.
            "pushConfig" => CountResult.Ok(push?.ConfigFor(S("Package")) ?? new { Enabled = false }),
            "registerDevice" => push is null ? CountResult.Ok(new { Registered = false })
                : await push.RegisterAsync(company, S("WarehouseId").ToUpperInvariant(), session.DeviceId, who.User, S("FcmToken"), S("Package"), ct),
            _ => null,
        };
        if (result is not null) result = await counts.InItsWordsAsync(company, S("CountId"), result, ct);
        return result is null
            ? Answer(404, CountResult.No("NO_OPERATION", $"The middleware has no operation {operation}."))
            : Answer(200, result);
    }

    /// <summary>The numbers are this worker's: bins assigned to another counter are not in them.</summary>
    private static object Summary(CountView v, string user) => new
    {
        v.Header.CountId, v.Header.Store, v.Header.Type, v.Header.Description, v.Header.Location,
        Due = v.Header.Due?.ToString("o", CultureInfo.InvariantCulture) ?? "", v.State,
        Bins = v.Bins.Count(b => !b.IsDeleted && CountRules.MayCount(b, user)),
        v.Header.NoBins,
        ToCount = v.Bins.Count(b => b.State is (BinStates.NotStarted or BinStates.Counting) && CountRules.MayCount(b, user)),
        ToRecount = v.Bins.Count(b => b.State == BinStates.RecountRequested && CountRules.MayCount(b, user)),
    };

    private async Task<CountResult> GetCount(string company, string countId, string user, CancellationToken ct)
    {
        var v = await counts.ViewAsync(company, countId, ct);
        if (v is null) return CountResult.No("NO_COUNT", $"Count {countId} was not found.");
        // A cycle count: the handheld counts only these items and refuses any other (the middleware leaves others out too).
        var items = v.Header.Type == CountTypes.Cycle ? await counts.ItemsAsync(company, countId, ct) : [];
        // "All locations" and bins without one: the handheld lists the store's locations to pick first.
        var live = v.Bins.Where(b => !b.IsDeleted).ToList();
        IReadOnlyList<string> locations = [];
        if (d365 is not null && v.Header.Location.Length == 0 && live.All(b => b.Location.Length == 0))
        {
            try { locations = await d365.LocationsAsync(company, v.Header.Store, ct); }
            catch (Exception) { locations = []; }
        }
        return CountResult.Ok(new
        {
            Count = Summary(v, user),
            // Bins for other counters: not in BinList, so no handheld offers them; this says whose they are when one is scanned.
            Others = live.Where(b => !CountRules.MayCount(b, user)).Select(b => new { b.BinId, b.Location, b.AssignedTo, Open = CountRules.ToDo(b) }).ToList(),
            Items = items,
            Locations = locations,
            // Blind: the handheld gets the bins and their state, never quantities or on-hand.
            BinList = live.Where(b => CountRules.MayCount(b, user)).Select(b => new
            {
                b.BinId, b.Location, b.Description, b.State, b.ClaimedBy, b.RecountAskedBy, Versions = b.Versions.Count,
                CountedIn = b.Latest?.Location ?? "", b.RecountItems,
            }).ToList(),
        });
    }

    private async Task<CountResult> Submit(string company, string countId, string binId, string submissionId, bool empty, string linesJson,
        string deviceId, Actor who, CancellationToken ct, string claimId, string location)
    {
        if (Lines(linesJson, out var lines) is { } bad) return bad;
        return await counts.SubmitBinAsync(company, countId, binId, submissionId, empty, lines, deviceId, who, ct, claimId, location);
    }

    /// <summary>LinesJson read; an answer only when it can't be.</summary>
    private static CountResult? Lines(string linesJson, out List<CountLine> lines)
    {
        try
        {
            lines = string.IsNullOrWhiteSpace(linesJson) ? [] : JsonSerializer.Deserialize<List<CountLine>>(linesJson, Json) ?? [];
            return null;
        }
        catch (JsonException)
        {
            lines = [];
            return CountResult.No("INVALID_REQUEST", "LinesJson must be a JSON array of lines.");
        }
    }

    private static GatewayAnswer Answer(int status, CountResult r)
    {
        var body = new JsonObject
        {
            ["Success"] = r.Success, ["ErrorCode"] = r.ErrorCode, ["Message"] = r.Message,
            ["PayloadJson"] = r.Payload is null ? "" : JsonSerializer.Serialize(r.Payload, Json),
        };
        return new GatewayAnswer(status, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, Encoding.UTF8.GetBytes(body.ToJsonString()));
    }
}
