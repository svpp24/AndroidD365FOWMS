// Bin counts held by the middleware (docs/middleware-spec.md, phase 2).
//
// A count belongs to one store in one legal entity. It has bins (typed, generated or uploaded by the
// supervisor); a handheld counts a bin or marks it empty, which makes version 1 of that bin; every
// recount makes the next version. Earlier versions are never changed or removed. The supervisor
// accepts one version per bin; when every bin is accepted the totals go to D365FO as a counting
// journal. Bins are not D365FO dimensions: they only exist here.
namespace HsMobileOps.TokenFunction.Counting;

public static class CountTypes
{
    public const string Blind = "Blind", Hazard = "Hazard", WallToWall = "WallToWall", Cycle = "Cycle";
    public static readonly string[] All = [Blind, Hazard, WallToWall, Cycle];
    /// <summary>
    /// What a new count can be. Blind is gone (user, 1 Dec 2026): a hazard count is the same count,
    /// and can also come from another system. Blind counts made before still finish as before.
    /// </summary>
    public static readonly string[] New = [Hazard, WallToWall, Cycle];
    /// <summary>The auto-post switch a count follows: an old blind count follows Hazard's.</summary>
    public static string AutoPostType(string type) => type == Blind ? Hazard : type;
}

/// <summary>What a count's state is, worked out from its bins (CountRules.Status).</summary>
public static class CountStates
{
    public const string Draft = "Draft", Counting = "Counting", Recounts = "WaitingForRecounts", Review = "ToReview",
        Accepted = "Accepted", JournalWaiting = "JournalWaiting", JournalCreated = "JournalCreated", Posted = "Posted", Cancelled = "Cancelled";
}

public static class BinStates
{
    public const string NotStarted = "NotStarted", Counting = "Counting", Counted = "Counted", Empty = "Empty",
        RecountRequested = "RecountRequested", Accepted = "Accepted", Deleted = "Deleted";
}

public sealed class CountHeader
{
    /// <summary>The D365FO environment (URL) the count's journal goes to.</summary>
    public string Resource { get; set; } = "";
    public string Company { get; set; } = "";
    public string Store { get; set; } = "";
    public string CountId { get; set; } = "";
    public string Type { get; set; } = CountTypes.Blind;
    public string Location { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset? Due { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public bool Released { get; set; }
    public bool Cancelled { get; set; }
    public string ExternalRef { get; set; } = "";
    /// <summary>Made from a saved count (SavedCounts): its ID, and the turn it was made for.</summary>
    public string SavedCountId { get; set; } = "";
    public string SavedTurn { get; set; } = "";
    /// <summary>
    /// Made without bins (user, 15 Dec 2026: "the bin step in counting should be skippable"): it has one bin per location,
    /// which the portal and the handheld show as the location (CountRules.LocationUnits, CountRules.Words).
    /// </summary>
    public bool NoBins { get; set; }
    /// <summary>A hazard count's items, as the outside system asked for them (HazardApi); empty: anything in the bins.</summary>
    public List<RequestedItem> Requested { get; set; } = [];
    /// <summary>What the count rules decided per item and location (parts B and C, 18 Dec 2026), taken back ones included.</summary>
    public List<RuleDecision> RuleDecisions { get; set; } = [];
    /// <summary>Item recounts asked so far (item upper case): the max recounts limit is per item (user, 19 Dec 2026).</summary>
    public Dictionary<string, int> ItemRecounts { get; set; } = [];
    /// <summary>The count rules send back only the items over the limit (part C2, 18 Dec 2026); counts opened before: whole bins.</summary>
    public bool RuleRecountsByItem { get; set; }
    /// <summary>A count started from suggestions (phase 5): each item's reason (item upper case), kept with its results.</summary>
    public Dictionary<string, string> SuggestedReasons { get; set; } = [];
    /// <summary>A cycle count: how many items it counts (the list itself: ICountStore.GetItemsAsync) and the categories chosen for it.</summary>
    public int ItemCount { get; set; }
    public List<string> Categories { get; set; } = [];
    /// <summary>Create journal was asked for: the totals are sent to D365FO (now, or by the timer).</summary>
    public bool JournalRequested { get; set; }
    public string JournalId { get; set; } = "";
    public string JournalError { get; set; } = "";
    /// <summary>
    /// Journal writes that failed in a row (user, 7 Dec 2026: no endless retries). D365FO refusing it: the timer
    /// tries <see cref="CountService.RefusedTries"/> times, then stops (<see cref="JournalStopped"/>) until someone
    /// presses Write again. D365FO not reached: tried on, further apart (CountService.UnreachableWaits).
    /// </summary>
    public int JournalTries { get; set; }
    /// <summary>The timer does not try the write again before this.</summary>
    public DateTimeOffset? JournalNextTry { get; set; }
    /// <summary>D365FO refused the journal every try: only Write again (the portal) sends it again.</summary>
    public bool JournalStopped { get; set; }
    public bool Hold { get; set; }
    public DateTimeOffset? Posted { get; set; }
    /// <summary>
    /// A large count's journal goes to D365FO in parts of at most <see cref="JournalPartSize"/> lines,
    /// each its own counting journal (user, 4 Dec 2026: "split into journals"). JournalId is the first
    /// one, set once every part is written. Counts made before have none: JournalId is their one journal.
    /// </summary>
    public List<JournalPart> Journals { get; set; } = [];
    public int JournalPartSize { get; set; }
    /// <summary>Only stock counted differently from D365FO's on-hand gets a journal line (Count setup, kept from the first part written).</summary>
    public bool JournalDifferencesOnly { get; set; }
    /// <summary>Someone (the portal or the timer) is writing or posting the parts until then: no one else starts.</summary>
    public DateTimeOffset? WorkingUntil { get; set; }
    /// <summary>Post was asked: the timer posts the parts not posted yet.</summary>
    public bool PostRequested { get; set; }
    /// <summary>Decisions for items also counted in another open count of the store (CountRules.Overlaps).</summary>
    public List<OverlapDecision> Overlaps { get; set; } = [];
    public string ETag { get; set; } = "";
}

public sealed class JournalPart
{
    public int Part { get; set; }
    public int Lines { get; set; }
    /// <summary>The lines D365FO's journal holds - fewer than <see cref="Lines"/> when only differences are sent.</summary>
    public int? JournalLines { get; set; }
    public string JournalId { get; set; } = "";
    public string Error { get; set; } = "";
    public DateTimeOffset? Written { get; set; }
    public DateTimeOffset? Posted { get; set; }
    /// <summary>D365FO says the journal is not there (deleted in D365FO; user, 4 Dec 2026: "add the journal not found message").</summary>
    public bool Missing { get; set; }
}

public sealed class OverlapDecision
{
    public string StockKey { get; set; } = "";
    public string OtherCountId { get; set; } = "";
    /// <summary>Sum (add together), This (use this count), Other (use the other count).</summary>
    public string Decision { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public DateTimeOffset? Decided { get; set; }
}

public sealed class CountBin
{
    public string BinId { get; set; } = "";
    public string Location { get; set; } = "";
    public string Description { get; set; } = "";
    public string State { get; set; } = BinStates.NotStarted;
    /// <summary>The state before the deleted marker went on, so Restore can put it back.</summary>
    public string StateBeforeDelete { get; set; } = "";
    public string DeletedBy { get; set; } = "";
    /// <summary>The counter (user ID) the bin is for; blank: anyone (user, 15 Dec 2026: "a new step to assign bins to counters").</summary>
    public string AssignedTo { get; set; } = "";
    /// <summary>The worker counting the bin now: nobody else can open it (user, 1 Dec 2026) until they finish or a supervisor releases it.</summary>
    public string ClaimedBy { get; set; } = "";
    public DateTimeOffset? ClaimedAt { get; set; }
    /// <summary>This claim; changes when a supervisor releases the bin, so the old handheld's lines are refused after that.</summary>
    public string ClaimId { get; set; } = "";
    /// <summary>Lines the claiming handheld has counted so far (kept as version 0 until submitted or released).</summary>
    public int ProgressLines { get; set; }
    public decimal ProgressQuantity { get; set; }
    public DateTimeOffset? ProgressAt { get; set; }
    public string ProgressDevice { get; set; } = "";
    public int AcceptedVersion { get; set; }
    public string RecountAskedBy { get; set; } = "";
    /// <summary>
    /// Sent back for these items only (user, 19 Dec 2026: recount one item from the review). Empty: the whole bin.
    /// The rest of the bin keeps round <see cref="RecountBase"/>; the recount's round is that plus the items counted again.
    /// </summary>
    public List<string> RecountItems { get; set; } = [];
    public int RecountBase { get; set; }
    /// <summary>Accepted by the count rules, not a person (parts B and C): taking an item back sends the bin back to be decided.</summary>
    public bool AcceptedByRules { get; set; }
    public List<BinVersion> Versions { get; set; } = [];
    public string ETag { get; set; } = "";

    public BinVersion? Latest => Versions.Count == 0 ? null : Versions[^1];
    public BinVersion? Accepted => AcceptedVersion > 0 ? Versions.FirstOrDefault(v => v.Number == AcceptedVersion) : null;
    /// <summary>The round the review's items show: the accepted one, as in the journal; the latest until one is accepted.</summary>
    public BinVersion? Shown => Accepted ?? Latest;
    public bool IsDeleted => State == BinStates.Deleted;
}

/// <summary>One count of one bin. The lines are kept apart (they can be many); this is the summary.</summary>
public sealed class BinVersion
{
    public int Number { get; set; }
    public string CountedBy { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string SubmissionId { get; set; } = "";
    public DateTimeOffset Submitted { get; set; }
    public bool Empty { get; set; }
    public int LineCount { get; set; }
    public decimal Quantity { get; set; }
    public bool IsRecount { get; set; }
    /// <summary>A recount of these items only: the other lines are copied from the round before.</summary>
    public List<string> ItemsRecounted { get; set; } = [];
    /// <summary>Where the bin was counted: its lines' location (an "All locations" count: the one the worker chose).</summary>
    public string Location { get; set; } = "";
    /// <summary>Lines whose quantity differs from D365FO on-hand (lines without on-hand not counted).</summary>
    public int VarianceLines { get; set; }
    /// <summary>On-hand and cost read from D365FO for every line (at review, all versions of a count in one call).</summary>
    public bool OnHandRead { get; set; }
    /// <summary>Counted quantity x unit cost, over the lines with a cost (null until read).</summary>
    public decimal? Value { get; set; }
    /// <summary>(Counted - on-hand) x unit cost, over the lines with both (null until read).</summary>
    public decimal? VarianceValue { get; set; }
    /// <summary>When on-hand was read for this round (counting plan phase 1, 18 Dec 2026).</summary>
    public DateTimeOffset? OnHandAt { get; set; }
    /// <summary>Read straight after the bin was sent, so later sales are not differences; false: read at review.</summary>
    public bool OnHandAtCount { get; set; }
}

/// <summary>A counted item in a bin version. The stock key is what D365FO knows; the bin is not part of it.</summary>
public sealed class CountLine
{
    public string LineId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ConfigId { get; set; } = "";
    public string InventSizeId { get; set; } = "";
    public string InventColorId { get; set; } = "";
    public string InventStyleId { get; set; } = "";
    public string InventBatchId { get; set; } = "";
    public string InventSerialId { get; set; } = "";
    public string WMSLocationId { get; set; } = "";
    public decimal Quantity { get; set; }
    public string UnitId { get; set; } = "";
    public DateTimeOffset? CountedAt { get; set; }
    /// <summary>D365FO physical on-hand for the stock key, read when the count is reviewed; null until then.</summary>
    public decimal? OnHand { get; set; }
    /// <summary>The item's cost price per inventory unit at the store (D365FO); value = quantity x UnitCost.</summary>
    public decimal? UnitCost { get; set; }
    /// <summary>When <see cref="OnHand"/> was read: straight after the bin was sent, or at review.</summary>
    public DateTimeOffset? OnHandAt { get; set; }

    public string StockKey => string.Join("|", ItemId, ConfigId, InventSizeId, InventColorId, InventStyleId, InventBatchId, InventSerialId, WMSLocationId).ToUpperInvariant();
}

public sealed class LogEntry
{
    public DateTimeOffset At { get; set; }
    public string Who { get; set; } = "";
    /// <summary>Portal, Handheld (with the device), Middleware (timers) or the outside system.</summary>
    public string Where { get; set; } = "";
    public string What { get; set; } = "";
}

/// <summary>A count with everything the screens need: header, bins and the state worked out from them.</summary>
/// <summary>One place an item was counted, is being counted, or is still to be counted; no quantity.</summary>
public sealed record ItemSighting(string CountId, string BinId, string Location, bool NoBins, string By, DateTimeOffset? At, bool InProgress);
public sealed record ItemSightings(IReadOnlyList<ItemSighting> Counted, IReadOnlyList<ItemSighting> ToCount);

public sealed record CountView(CountHeader Header, IReadOnlyList<CountBin> Bins, string State);

/// <summary>A company's count settings (the portal's Setup page).</summary>
public sealed class CountSetup
{
    public Dictionary<string, bool> AutoPost { get; set; } = new() { [CountTypes.Blind] = true, [CountTypes.Hazard] = true, [CountTypes.WallToWall] = false, [CountTypes.Cycle] = true };
    /// <summary>The hour (UTC) the nightly auto-post runs. 20 = 23:00 at UTC+3.</summary>
    public int AutoPostHourUtc { get; set; } = 20;
}
