using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>
/// The company's count rules (counting plan parts B and C, 18 Dec 2026), both off until switched on. Accept: a difference
/// inside BOTH limits is accepted by the rules. Recount: a difference at or over a value goes back for one recount.
/// </summary>
public sealed class RuleSetup
{
    public bool AcceptOn { get; set; }
    /// <summary>The most a difference may be worth to be accepted (company currency).</summary>
    public decimal? AcceptValue { get; set; }
    /// <summary>The most a difference may be, as % of on-hand, to be accepted.</summary>
    public decimal? AcceptPct { get; set; }
    public bool RecountOn { get; set; }
    /// <summary>A difference worth this or more goes back for a recount, once per item and location.</summary>
    public decimal? RecountValue { get; set; }
    /// <summary>Optional second trigger (part C2, 18 Dec 2026): a difference of this % of on-hand or more is recounted too.</summary>
    public decimal? RecountPct { get; set; }
    /// <summary>When the rules were last switched on or changed: counts created before carry on as they were.</summary>
    public DateTimeOffset? Since { get; set; }
    public string ChangedBy { get; set; } = "";

    public bool Any => AcceptOn || RecountOn;

    public string Limits()
    {
        var parts = new List<string>();
        if (AcceptOn) parts.Add($"accept up to {N(AcceptValue)} and {N(AcceptPct)}% of on-hand");
        if (RecountOn) parts.Add($"recount from {N(RecountValue)}{(RecountPct is > 0 ? $" or {N(RecountPct)}% of on-hand" : "")}");
        return string.Join(", ", parts);
    }

    internal static string N(decimal? d) => (d ?? 0).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>What is wrong with these rules, or null.</summary>
    public string? Problem()
    {
        if (AcceptOn && (AcceptValue is not > 0 || AcceptPct is not > 0)) return "To accept small differences, give both the value and the % of on-hand.";
        if (AcceptPct is > 100) return "The % of on-hand can be at most 100.";
        if (RecountOn && RecountValue is not > 0) return "To send large differences back, give the value they start at.";
        if (AcceptOn && RecountOn && RecountValue <= AcceptValue) return "The recount value has to be above the value accepted, or the two rules would overlap.";
        if (RecountOn && RecountPct is < 0) return "The recount % of on-hand can't be below zero.";
        if (AcceptOn && RecountOn && RecountPct is > 0 && RecountPct <= AcceptPct) return "The recount % has to be above the % accepted, or the two rules would overlap.";
        return null;
    }
}

/// <summary>What the count rules decided about one item at one location of a count.</summary>
public sealed class RuleDecision
{
    /// <summary>The item, its product dimensions and the location (<see cref="CountService.RuleKey"/>).</summary>
    public string Key { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Location { get; set; } = "";
    /// <summary>"Accepted" or "Recount".</summary>
    public string Kind { get; set; } = "";
    public decimal Difference { get; set; }
    public decimal Value { get; set; }
    public string Limits { get; set; } = "";
    public DateTimeOffset At { get; set; }
    /// <summary>A person took the decision back: the rules leave the item alone from then on.</summary>
    public string TakenBackBy { get; set; } = "";
    public DateTimeOffset? TakenBackAt { get; set; }
}

/// <summary>An item the rules looked at: its location, quantities and the bins it was counted in.</summary>
public sealed record RuleItem(string Key, string ItemId, string Location, decimal Counted, decimal? OnHand, decimal? UnitCost, List<string> Bins)
{
    public decimal Difference => Counted - (OnHand ?? 0);
    public decimal Value => Math.Abs(Difference) * (UnitCost ?? 0);
}

public sealed partial class CountService
{
    public const string RuleActor = "Count rules", Accepted = "Accepted", Recount = "Recount";
    private const string RulesSetting = "count-rules";

    public async Task<RuleSetup> RulesAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, RulesSetting, ct) is { } json ? JsonSerializer.Deserialize<RuleSetup>(json) ?? new() : new();

    /// <summary>Saves the rules (portal admins only); answers the problem, or null. Counts created from now on use them.</summary>
    public async Task<string?> SaveRulesAsync(string company, RuleSetup rules, string by, CancellationToken ct)
    {
        if (rules.Problem() is { } p) return p;
        rules.Since = Now;
        rules.ChangedBy = by;
        await store.SaveSettingAsync(company, RulesSetting, JsonSerializer.Serialize(rules), ct);
        logger.LogInformation("Count rules of {Company} saved by {User}: {Limits}", company, by, rules.Any ? rules.Limits() : "off");
        return null;
    }

    /// <summary>Counters of a store, for recounts sent by the rules (Program sets it; null: the recount goes to anyone).</summary>
    public Func<string, string, CancellationToken, Task<IReadOnlyList<string>>>? CountersOf { get; set; }

    public static string RuleKey(CountLine l, string location) =>
        $"{l.StockKey}|{location.Trim()}".ToUpperInvariant();

    /// <summary>The location a bin belongs to, for the rules: D365FO keeps on-hand by location, not by bin.</summary>
    private static string PlaceOfBin(CountHeader h, CountBin b) => (h.NoBins ? CountRules.PlaceOf(h, b) : b.Location).Trim().ToUpperInvariant();

    /// <summary>
    /// The items of every location whose bins are all counted (none waiting, being counted or out for a recount), each with
    /// its quantity over those bins and D365FO's on-hand. Locations still being counted are not judged yet.
    /// </summary>
    public async Task<List<RuleItem>> RuleItemsAsync(CountView v, CancellationToken ct)
    {
        var h = v.Header;
        var live = v.Bins.Where(b => !b.IsDeleted).ToList();
        var items = new Dictionary<string, (CountLine First, decimal Qty, decimal? OnHand, decimal? Cost, List<string> Bins, string Place)>();
        foreach (var place in live.GroupBy(b => PlaceOfBin(h, b)))
        {
            if (place.Any(b => b.State is BinStates.NotStarted or BinStates.Counting or BinStates.RecountRequested)) continue;
            foreach (var b in place)
            {
                var round = b.Accepted ?? b.Latest;
                if (round is null || round.Empty) continue;
                foreach (var l in await store.GetLinesAsync(h.Company, h.CountId, b.BinId, round.Number, ct))
                {
                    var key = RuleKey(l, place.Key);
                    if (items.TryGetValue(key, out var x))
                        items[key] = (x.First, x.Qty + l.Quantity, x.OnHand ?? l.OnHand, x.Cost ?? l.UnitCost, x.Bins.Contains(b.BinId) ? x.Bins : [.. x.Bins, b.BinId], x.Place);
                    else items[key] = (l, l.Quantity, l.OnHand, l.UnitCost, [b.BinId], place.Key);
                }
            }
        }
        return items.Select(kv => new RuleItem(kv.Key, kv.Value.First.ItemId, kv.Value.Place, kv.Value.Qty, kv.Value.OnHand, kv.Value.Cost, kv.Value.Bins)).ToList();
    }

    /// <summary>
    /// What the rules make of one item: "Accepted", "Recount", or null (a person decides). Never automatic when on-hand is none,
    /// below zero or not read, or the item has no cost price (its difference would look worth nothing).
    /// </summary>
    public static string? Judge(RuleSetup r, RuleItem i)
    {
        if (i.OnHand is not > 0 || i.UnitCost is not > 0) return null;
        if (r.RecountOn && (i.Value >= r.RecountValue || r.RecountPct is > 0 && Math.Abs(i.Difference) * 100 >= r.RecountPct * i.OnHand)) return Recount;
        if (r.AcceptOn && i.Value <= r.AcceptValue && Math.Abs(i.Difference) * 100 <= r.AcceptPct * i.OnHand) return Accepted;
        return null;
    }

    /// <summary>What the rules would do to a count now, without doing it (the Count rules card shows it before saving).</summary>
    public async Task<object?> PreviewRulesAsync(string company, string countId, RuleSetup rules, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return null;
        var items = await RuleItemsAsync(v, ct);
        var judged = items.Select(i => Judge(rules, i)).ToList();
        return new
        {
            items = items.Count, accepted = judged.Count(j => j == Accepted), recount = judged.Count(j => j == Recount),
            person = items.Where((i, n) => i.Difference != 0 && judged[n] is null).Count(),
        };
    }

    /// <summary>
    /// Applies the rules to a count (after a bin's on-hand is read, and when a review reads it). Items already decided, taken
    /// back, or recounted once by the rules are left alone. A bin whose every item is accepted by the rules is accepted.
    /// Answers what it did, for tests and the log; "" when nothing.
    /// </summary>
    public async Task<string> ApplyRulesAsync(string company, string countId, CancellationToken ct)
    {
        var rules = await RulesAsync(company, ct);
        if (!rules.Any) return "";
        var v = await ViewAsync(company, countId, ct);
        if (v is null || !Editable(v.State) || v.Header.JournalId.Length > 0 || v.Header.JournalRequested) return "";
        if (rules.Since is { } since && v.Header.Created < since) return ""; // opened before these rules: carries on as it was
        var h = v.Header;
        var items = await RuleItemsAsync(v, ct);
        var known = h.RuleDecisions.ToDictionary(d => d.Key);
        var limits = rules.Limits();
        var fresh = new List<RuleDecision>();
        foreach (var i in items)
        {
            if (known.TryGetValue(i.Key, out var had) && (had.TakenBackBy.Length > 0 || had.Kind == Recount || had.Kind == Accepted)) continue;
            if (Judge(rules, i) is { } kind)
                fresh.Add(new RuleDecision { Key = i.Key, ItemId = i.ItemId, Location = i.Location, Kind = kind, Difference = i.Difference, Value = i.Value, Limits = limits, At = Now });
        }
        // Recounts, once per item and location: only the item (part C2) on counts opened since; on older counts every bin the
        // item was counted in, with everything in them (bins at Max recounts need a person).
        var recounts = fresh.Where(d => d.Kind == Recount).ToList();
        var said = new List<string>();
        var drop = new HashSet<string>();
        var itemsSent = new Dictionary<string, int>();
        if (recounts.Count > 0 && h.RuleRecountsByItem)
        {
            // Part C2 (18 Dec 2026): only the item goes back, in every bin it was counted in at that location, as a supervisor's
            // "Recount… everywhere"; the bins' other items keep their counts and decisions. The per-item recount limit applies.
            var max = await MaxRecountsAsync(company, ct);
            var byKey = items.ToDictionary(i => i.Key);
            var bins = v.Bins.ToDictionary(b => b.BinId);
            var perBin = new Dictionary<string, HashSet<string>>();
            foreach (var d in recounts.ToList())
            {
                var item = d.ItemId.Trim().ToUpperInvariant();
                if (h.ItemRecounts.GetValueOrDefault(item) + itemsSent.GetValueOrDefault(item) >= max) { recounts.Remove(d); fresh.Remove(d); continue; } // needs a person
                itemsSent[item] = itemsSent.GetValueOrDefault(item) + 1;
                foreach (var id in byKey[d.Key].Bins) (perBin.TryGetValue(id, out var set) ? set : perBin[id] = []).Add(item);
            }
            if (perBin.Count > 0)
            {
                var to = await OtherCounterAsync(h, perBin.Keys.Select(id => bins[id]).ToList(), ct);
                h.ItemRecounts = new(h.ItemRecounts);
                foreach (var (item, n) in itemsSent) h.ItemRecounts[item] = h.ItemRecounts.GetValueOrDefault(item) + n;
                await store.SaveCountAsync(h, ct); // before the bins, as RecountItemAsync does
                foreach (var (id, its) in perBin)
                {
                    var b = bins[id];
                    if (b.State != BinStates.RecountRequested) b.RecountBase = b.Shown?.Number ?? 0;
                    foreach (var item in its.Order()) if (!b.RecountItems.Contains(item)) b.RecountItems.Add(item);
                    b.State = BinStates.RecountRequested;
                    b.AcceptedVersion = 0;
                    b.AcceptedByRules = false;
                    b.RecountAskedBy = RuleActor;
                    if (to.Length > 0) b.AssignedTo = to;
                }
                await Each(perBin.Keys.Select(id => bins[id]), async (b, c) => await store.SaveBinAsync(company, countId, b, c), ct);
                await Tell(e => e.RecountAsync(h, perBin.Keys.ToList(), ct));
                said.Add($"recount of {string.Join(", ", recounts.Select(d => $"{d.ItemId} at {Where(d.Location)} ({Money(d.Value)})"))} only, in {string.Join(", ", perBin.Keys.Order())}{(to.Length > 0 ? $" to {to}" : "")}");
            }
        }
        else if (recounts.Count > 0)
        {
            var max = await MaxRecountsAsync(company, ct);
            var byKey = items.ToDictionary(i => i.Key);
            var bins = v.Bins.ToDictionary(b => b.BinId);
            var send = new HashSet<string>();
            foreach (var d in recounts.ToList())
            {
                var its = byKey[d.Key].Bins;
                if (its.Any(id => RecountsOf(bins[id]) >= max)) { recounts.Remove(d); fresh.Remove(d); continue; } // needs a person
                send.UnionWith(its);
            }
            if (send.Count > 0)
            {
                var to = await OtherCounterAsync(h, send.Select(id => bins[id]).ToList(), ct);
                foreach (var id in send)
                {
                    var b = bins[id];
                    b.State = BinStates.RecountRequested;
                    b.AcceptedVersion = 0;
                    b.AcceptedByRules = false;
                    b.RecountAskedBy = RuleActor;
                    if (to.Length > 0) b.AssignedTo = to;
                }
                await Each(send.Select(id => bins[id]), async (b, c) => await store.SaveBinAsync(company, countId, b, c), ct);
                await Tell(e => e.RecountAsync(h, send.ToList(), ct));
                // The bins' other items are judged again with the new quantities.
                drop = items.Where(i => i.Bins.Any(send.Contains)).Select(i => i.Key).ToHashSet();
                fresh.RemoveAll(d => d.Kind == Accepted && drop.Contains(d.Key));
                said.Add($"recount of {string.Join(", ", send.Order())}{(to.Length > 0 ? $" to {to}" : "")} for {string.Join(", ", recounts.Select(d => $"{d.ItemId} at {Where(d.Location)} ({Money(d.Value)})"))}");
            }
        }
        // Bins whose every item is accepted by the rules (never an empty bin: a person decides those).
        var decided = h.RuleDecisions.Where(d => !drop.Contains(d.Key)).Concat(fresh).Where(d => d.Kind == Accepted && d.TakenBackBy.Length == 0).Select(d => d.Key).ToHashSet();
        var accept = new List<CountBin>();
        foreach (var b in v.Bins.Where(b => !b.IsDeleted && b.State == BinStates.Counted && b.Latest is { Empty: false }))
        {
            var mine = items.Where(i => i.Bins.Contains(b.BinId)).ToList();
            if (mine.Count > 0 && mine.All(i => decided.Contains(i.Key))) accept.Add(b);
        }
        foreach (var b in accept) { b.AcceptedVersion = b.Latest!.Number; b.State = BinStates.Accepted; b.AcceptedByRules = true; }
        await Each(accept, async (b, c) => await store.SaveBinAsync(company, countId, b, c), ct);
        var acceptedItems = fresh.Count(d => d.Kind == Accepted);
        if (fresh.Count == 0 && accept.Count == 0 && drop.Count == 0) return "";
        await UpdateHeader(company, countId, new Actor(RuleActor, "Middleware"), ct, (_, hh) =>
        {
            hh.RuleDecisions.RemoveAll(x => x.Kind == Accepted && x.TakenBackBy.Length == 0 && drop.Contains(x.Key));
            foreach (var d in fresh) { hh.RuleDecisions.RemoveAll(x => x.Key == d.Key && x.TakenBackBy.Length == 0); hh.RuleDecisions.Add(d); }
            foreach (var (item, n) in itemsSent) hh.ItemRecounts[item] = Math.Max(hh.ItemRecounts.GetValueOrDefault(item), h.ItemRecounts.GetValueOrDefault(item));
            return null;
        }, string.Join("; ", new[]
        {
            acceptedItems > 0 ? $"{acceptedItems} item(s) inside the limits accepted" : "",
            accept.Count > 0 ? $"bins accepted: {string.Join(", ", accept.Select(b => b.BinId).Order())}" : "",
        }.Concat(said).Where(s => s.Length > 0)) + $" ({limits})");
        return string.Join("; ", new[] { $"accepted {acceptedItems}", $"bins {accept.Count}" }.Concat(said));
    }

    private async Task ReadThenRulesAsync(CountHeader h, string binId, int number)
    {
        await OnHandAtCountAsync(h, binId, number, CancellationToken.None);
        await RulesQuietlyAsync(h.Company, h.CountId);
    }

    /// <summary>The rules, never failing what called them: a problem is logged and a person decides as before.</summary>
    public async Task RulesQuietlyAsync(string company, string countId)
    {
        try { await ApplyRulesAsync(company, countId, CancellationToken.None); }
        catch (Exception e) { logger.LogWarning(e, "Count rules on {Company}/{CountId} not applied; a person decides", company, countId); }
    }

    private static string Where(string location) => location.Length == 0 ? "no location" : location;
    private static string Money(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>A counter of the store who did not count these bins last; "" when there is none (the recount goes to anyone).</summary>
    private async Task<string> OtherCounterAsync(CountHeader h, List<CountBin> bins, CancellationToken ct)
    {
        if (CountersOf is null) return "";
        try
        {
            var counters = await CountersOf(h.Company, h.Store, ct);
            var last = bins.Select(b => b.Latest?.CountedBy ?? "").Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return counters.FirstOrDefault(c => !last.Contains(c)) ?? "";
        }
        catch (Exception e) when (e is not OperationCanceledException) { return ""; }
    }

    /// <summary>
    /// A person takes back what the rules decided about an item, until the journal is created: its bins go back to be
    /// decided by a person, and the rules leave the item alone from then on.
    /// </summary>
    public async Task<CountResult> TakeBackAsync(string company, string countId, string key, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State) || v.Header.JournalId.Length > 0 || v.Header.JournalRequested)
            return CountResult.No("JOURNAL_MADE", "The journal is already created; the rules' decisions can no longer be taken back.");
        var d = v.Header.RuleDecisions.FirstOrDefault(x => x.Key == key && x.TakenBackBy.Length == 0);
        if (d is null) return CountResult.No("NO_DECISION", "The rules have not decided this item.");
        if (d.Kind == Accepted)
        {
            var items = await RuleItemsAsync(v, ct);
            var bins = items.FirstOrDefault(i => i.Key == key)?.Bins ?? [];
            var back = v.Bins.Where(b => bins.Contains(b.BinId) && b.State == BinStates.Accepted && b.AcceptedByRules).ToList();
            foreach (var b in back) { b.State = BinStates.Counted; b.AcceptedVersion = 0; b.AcceptedByRules = false; }
            await Each(back, async (b, c) => await store.SaveBinAsync(company, countId, b, c), ct);
        }
        return await UpdateHeader(company, countId, who, ct, (_, hh) =>
        {
            var x = hh.RuleDecisions.FirstOrDefault(r => r.Key == key && r.TakenBackBy.Length == 0);
            if (x is null) return CountResult.No("NO_DECISION", "The rules have not decided this item.");
            x.TakenBackBy = who.User;
            x.TakenBackAt = Now;
            return null;
        }, $"Taken back from the count rules: {d.ItemId} at {Where(d.Location)} ({(d.Kind == Accepted ? "accepted" : "recount")})");
    }
}
