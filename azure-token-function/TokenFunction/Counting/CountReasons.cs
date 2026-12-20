using System.Text.Json;
using HsMobileOps.TokenFunction.Hub;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>A reason a supervisor can give for a difference, and the likely cause (<see cref="Causes"/>) it is offered for; blank: none.</summary>
public sealed class ReasonCode
{
    public string Name { get; set; } = "";
    public string Cause { get; set; } = "";
}

/// <summary>A company's reasons (Settings › Counting). With none in the list, the review shows nothing about reasons.</summary>
public sealed class ReasonSetup
{
    public const int MaxReasons = 50, MaxName = 60;
    public static readonly string[] CauseNames =
        [Causes.ReceiptNotPosted, Causes.TransferNotReceived, Causes.TransferNotShipped, Causes.WrongUnit, Causes.WrongLocation];

    public List<ReasonCode> Reasons { get; set; } = [];
    /// <summary>Accept all and Create journal wait until every difference has a reason.</summary>
    public bool Required { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTimeOffset? Changed { get; set; }

    public string? Problem()
    {
        if (Reasons.Count > MaxReasons) return $"At most {MaxReasons} reasons.";
        if (Reasons.Any(r => r.Name.Length == 0)) return "A reason needs a name.";
        if (Reasons.FirstOrDefault(r => r.Name.Length > MaxName) is { } l) return $"\"{l.Name[..20]}...\" is longer than {MaxName} characters.";
        if (Reasons.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice) return $"{twice.Key} is in the list twice.";
        if (Reasons.FirstOrDefault(r => r.Name.Equals(CountReasons.WithinTolerance, StringComparison.OrdinalIgnoreCase)) is not null)
            return $"\"{CountReasons.WithinTolerance}\" is what the count rules use; choose another name.";
        if (Reasons.FirstOrDefault(r => r.Cause.Length > 0 && !CauseNames.Contains(r.Cause)) is { } c) return $"{c.Cause} is not a likely cause.";
        if (Reasons.Where(r => r.Cause.Length > 0).GroupBy(r => r.Cause).FirstOrDefault(g => g.Count() > 1) is { } same) return $"Two reasons are offered for {same.Key}; keep one.";
        return Required && Reasons.Count == 0 ? "Add a reason before making them required." : null;
    }
}

/// <summary>The reason given for an item's difference in a count.</summary>
public sealed class ItemReason
{
    /// <summary>The review's item: its number and product dimensions (<see cref="ReviewItems.ItemKey"/>).</summary>
    public string Key { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string By { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Reasons for count differences (counting plan part C4, built 20 Dec 2026). A row each in HsmoCountReasons
/// (partition company|count), not on the count itself: a large count can have thousands, and its header is one table row.
/// </summary>
public sealed class CountReasons(IRows<ItemReason> rows, ICountStore store, CountService counts, Func<DateTimeOffset>? clock = null)
{
    public const string Table = "HsmoCountReasons", WithinTolerance = "Within tolerance";
    private const string Setting = "count-reasons";
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();
    private static string Pk(string company, string countId) => $"{company.Trim()}|{countId.Trim()}".ToUpperInvariant();

    public async Task<ReasonSetup> SetupAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, Setting, ct) is { } json ? JsonSerializer.Deserialize<ReasonSetup>(json) ?? new() : new();

    /// <summary>Saves the list; answers the problem, or null. A reason taken off the list stays on the items that have it.</summary>
    public async Task<string?> SaveSetupAsync(string company, ReasonSetup setup, string by, CancellationToken ct)
    {
        foreach (var r in setup.Reasons) (r.Name, r.Cause) = ((r.Name ?? "").Trim(), (r.Cause ?? "").Trim());
        if (setup.Problem() is { } p) return p;
        (setup.ChangedBy, setup.Changed) = (by, Now);
        await store.SaveSettingAsync(company, Setting, JsonSerializer.Serialize(setup), ct);
        return null;
    }

    public async Task<Dictionary<string, ItemReason>> OfAsync(string company, string countId, CancellationToken ct) =>
        (await rows.ListAsync(Pk(company, countId), ct)).Select(r => r.Value).ToDictionary(r => r.Key);

    /// <summary>Gives an item's difference a reason, or takes it away (blank); until the journal is asked for.</summary>
    public async Task<CountResult> SetAsync(CountHeader h, string key, string reason, Actor who, CancellationToken ct)
    {
        (key, reason) = (key.Trim().ToUpperInvariant(), reason.Trim());
        if (h.Cancelled || h.Posted is not null || h.JournalRequested || h.JournalId.Length > 0)
            return CountResult.No("JOURNAL_MADE", "The journal is already created; reasons can no longer be changed.");
        if (key.Length == 0) return CountResult.No("NO_ITEM", "Which item?");
        var itemId = key.Split('|')[0];
        if (reason.Length == 0)
        {
            await rows.DeleteAsync(Pk(h.Company, h.CountId), key, ct);
            await counts.NoteAsync(h.Company, h.CountId, who, $"Reason removed from {itemId}", ct);
            return CountResult.Ok();
        }
        if ((await SetupAsync(h.Company, ct)).Reasons.FirstOrDefault(r => r.Name.Equals(reason, StringComparison.OrdinalIgnoreCase)) is not { } code)
            return CountResult.No("NO_REASON", $"\"{reason}\" is not in the list of reasons any more. Choose another.");
        await rows.SaveAsync(Pk(h.Company, h.CountId), key, new ItemReason { Key = key, ItemId = itemId, Reason = code.Name, By = who.User, At = Now }, ct);
        await counts.NoteAsync(h.Company, h.CountId, who, $"Reason for {itemId}: {code.Name}", ct);
        return CountResult.Ok();
    }

    /// <summary>Items whose every difference was accepted by the count rules: their reason is "Within tolerance".</summary>
    public static HashSet<string> Within(CountHeader h, IEnumerable<LocationItemRow> all)
    {
        var accepted = h.RuleDecisions.Where(d => d.Kind == CountService.Accepted && d.TakenBackBy.Length == 0)
            .Select(d => (Item: string.Join("|", d.Key.Split('|').Take(7)), Loc: d.Location.Trim().ToUpperInvariant())).ToHashSet();
        if (accepted.Count == 0) return [];
        return all.Where(r => r.Vq is not (null or 0)).GroupBy(ReviewItems.ItemKey)
            .Where(g => g.All(r => accepted.Contains(($"{g.Key}|{r.InventBatchId}|{r.InventSerialId}".ToUpperInvariant(), r.Loc.Trim().ToUpperInvariant()))))
            .Select(g => g.Key).ToHashSet();
    }

    /// <summary>When reasons are required: the refusal while an item with a difference has none; otherwise null.</summary>
    public async Task<CountResult?> MissingAsync(CountHeader h, Func<Task<List<LocationItemRow>>> read, CancellationToken ct)
    {
        if (!(await SetupAsync(h.Company, ct)).Required) return null;
        var all = await read();
        var given = await OfAsync(h.Company, h.CountId, ct);
        var within = Within(h, all);
        var missing = ReviewItems.Build(all).Where(i => i.Vq is not (null or 0) && !given.ContainsKey(i.Key) && !within.Contains(i.Key)).Select(i => i.ItemId).Distinct().ToList();
        return missing.Count == 0 ? null : CountResult.No("REASON_MISSING",
            $"{(missing.Count == 1 ? "1 item has" : $"{missing.Count} items have")} a difference without a reason: {string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? $" and {missing.Count - 5} more" : "")}.");
    }

    /// <summary>The count was deleted by the clean-up.</summary>
    public async Task ForgetAsync(string company, string countId, CancellationToken ct)
    {
        foreach (var r in await rows.ListAsync(Pk(company, countId), ct)) await rows.DeleteAsync(Pk(company, countId), r.Value.Key, ct);
    }
}
