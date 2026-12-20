// What the handhelds and the portal do with counts. Storage: ICountStore; D365FO: ID365Counting.
//
// Every answer is a CountResult: OK with a payload, or refused with an error code and a message for
// the person (the app and the portal show the message as it is).
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

public sealed record CountResult(bool Success, string ErrorCode = "", string Message = "", object? Payload = null)
{
    public static CountResult Ok(object? payload = null) => new(true, Payload: payload);
    public static CountResult No(string code, string message, object? payload = null) => new(false, code, message, payload);
}

/// <summary>What the store's handhelds are told about (push notifications, Push/Push.cs). None may stop the count's own action.</summary>
public interface ICountEvents
{
    Task ReleasedAsync(CountHeader count, int bins, CancellationToken ct);
    Task RecountAsync(CountHeader count, IReadOnlyCollection<string> bins, CancellationToken ct);
    Task BinsAddedAsync(CountHeader count, IReadOnlyCollection<string> bins, CancellationToken ct);
    Task CancelledAsync(CountHeader count, CancellationToken ct);
}

/// <summary>Who did it, and from where - for the count log.</summary>
public sealed record Actor(string User, string Where);

public sealed partial class CountService(ICountStore store, ID365Counting d365, ILogger logger, Func<DateTimeOffset>? clock = null, ICountEvents? events = null)
{
    /// <summary>Push to the handhelds, once the action itself is saved.</summary>
    private async Task Tell(Func<ICountEvents, Task> what)
    {
        if (events is null) return;
        try { await what(events); }
        catch (Exception e) { logger.LogWarning("count event not sent: {Error}", e.Message); }
    }

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();

    // ---------- reading ----------

    public static string StoreOf(string countId) => countId.Contains("-C-") ? countId[..countId.LastIndexOf("-C-", StringComparison.Ordinal)] : "";

    public async Task<CountView?> ViewAsync(string company, string countId, CancellationToken ct)
    {
        var h = await store.GetCountAsync(company, StoreOf(countId), countId, ct);
        if (h is null) return null;
        var bins = await store.GetBinsAsync(company, countId, ct);
        return new CountView(h, bins, CountRules.State(h, bins));
    }

    /// <summary>A count without bins: what the handheld is told names the location, not the bin behind it.</summary>
    public async Task<CountResult> InItsWordsAsync(string company, string countId, CountResult result, CancellationToken ct) =>
        result is { Success: false, Message.Length: > 0 } && countId.Length > 0 && await ViewAsync(company, countId, ct) is { Header.NoBins: true } v
            ? result with { Message = CountRules.Words(v.Header, v.Bins, result.Message) } : result;

    public async Task<IReadOnlyList<CountView>> ListAsync(string company, string? storeId, CancellationToken ct)
    {
        // Each count's bins in parallel, 8 at a time (user, 2 Dec 2026: performance): one by one,
        // a store with 20 counts took ~370 ms for the handheld's count list and Home.
        var headers = await store.ListCountsAsync(company, storeId, ct);
        var list = new CountView[headers.Count];
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(headers.Select(async (h, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var bins = await store.GetBinsAsync(company, h.CountId, ct);
                list[i] = new CountView(h, bins, CountRules.State(h, bins));
            }
            finally { gate.Release(); }
        }));
        return list.OrderByDescending(v => v.Header.Created).ToList();
    }

    /// <summary>A cycle count's items (item numbers); empty for the other types.</summary>
    /// <summary>
    /// What one worker counted in a count, for the handheld's "Items in count" enquiry: per bin the
    /// latest version they submitted, or their unsubmitted progress while they hold the bin. No on-hand.
    /// </summary>
    public async Task<List<(string BinId, int Version, bool InProgress, IReadOnlyList<CountLine> Lines)>> CountedByAsync(
        string company, string countId, string user, CancellationToken ct)
    {
        var mine = new List<(string, int, bool, IReadOnlyList<CountLine>)>();
        var v = await ViewAsync(company, countId, ct);
        if (v is null || user.Length == 0) return mine;
        foreach (var b in v.Bins.Where(b => !b.IsDeleted))
        {
            if (b.ClaimedBy.Equals(user, StringComparison.OrdinalIgnoreCase) && b.ProgressLines > 0)
            {
                mine.Add((b.BinId, 0, true, await store.GetLinesAsync(company, countId, b.BinId, 0, ct)));
                continue;
            }
            var last = b.Versions.LastOrDefault(x => x.CountedBy.Equals(user, StringComparison.OrdinalIgnoreCase));
            if (last is not null) mine.Add((b.BinId, last.Number, false, last.Empty ? [] : await store.GetLinesAsync(company, countId, b.BinId, last.Number, ct)));
        }
        return mine;
    }

    /// <summary>
    /// "Already counted?" (idea G, 20 Dec 2026): where an item was counted in a store since a moment (the handheld's midnight),
    /// who is counting it now, and the open cycle counts that still want it. Blind: places, names and times, never a quantity.
    /// </summary>
    public async Task<ItemSightings> WhereCountedAsync(string company, string storeId, string itemId, string user, DateTimeOffset since, CancellationToken ct)
    {
        bool Same(string a) => a.Trim().Equals(itemId.Trim(), StringComparison.OrdinalIgnoreCase);
        var counted = new System.Collections.Concurrent.ConcurrentBag<ItemSighting>();
        var toCount = new List<ItemSighting>();
        // Closed before today: none of its bins was counted today, so its lines are not read.
        var views = (await ListAsync(company, storeId, ct)).Where(v => v.Header is { Cancelled: false, Released: true } && (v.Header.Posted is null || v.Header.Posted >= since)).ToList();
        var work = new List<(CountView View, CountBin Bin, int Version, string Location, string By, DateTimeOffset At)>();
        foreach (var v in views)
        {
            foreach (var b in v.Bins.Where(b => !b.IsDeleted))
            {
                if (b.ClaimedBy.Length > 0 && b.ProgressLines > 0 && b.ProgressAt >= since)
                    work.Add((v, b, 0, b.Location, b.ClaimedBy, b.ProgressAt!.Value));
                // A recount of other items copied this one's line: the round that really counted it is an earlier one.
                var last = b.Versions.LastOrDefault(x => x.ItemsRecounted.Count == 0 || x.ItemsRecounted.Any(Same));
                if (last is { Empty: false } && last.Submitted >= since)
                    work.Add((v, b, last.Number, b.Location.Length > 0 ? b.Location : last.Location, last.CountedBy, last.Submitted));
            }
            if (v.Header.Type != CountTypes.Cycle || v.State is not (CountStates.Counting or CountStates.Recounts)) continue;
            var open = v.Bins.Where(b => b.State is BinStates.NotStarted && CountRules.MayCount(b, user)).ToList();
            if (open.Count > 0 && (await store.GetItemsAsync(company, v.Header.CountId, ct)).Any(Same))
                toCount.AddRange(open.Select(b => new ItemSighting(v.Header.CountId, b.BinId, b.Location, v.Header.NoBins, "", null, false)));
        }
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (w, c) =>
        {
            var line = (await store.GetLinesAsync(company, w.View.Header.CountId, w.Bin.BinId, w.Version, c)).FirstOrDefault(l => Same(l.ItemId));
            if (line is not null)
                counted.Add(new ItemSighting(w.View.Header.CountId, w.Bin.BinId, w.Location.Length > 0 ? w.Location : line.WMSLocationId, w.View.Header.NoBins, w.By, w.At, w.Version == 0));
        });
        return new ItemSightings(counted.OrderByDescending(c => c.At).ToList(), toCount);
    }

    public Task<IReadOnlyList<string>> ItemsAsync(string company, string countId, CancellationToken ct) => store.GetItemsAsync(company, countId, ct);

    /// <summary>Every legal entity that has counts (for the timers).</summary>
    public async Task<IReadOnlyList<string>> CompaniesAsync(CancellationToken ct) =>
        (await store.ListCountsAsync("*", null, ct)).Select(c => c.Company).Distinct().ToList();

    /// <summary>A line in the count log for something kept beside the count (its reasons).</summary>
    public Task NoteAsync(string company, string countId, Actor who, string what, CancellationToken ct) => Log(company, countId, who, what, ct);

    private Task Log(string company, string countId, Actor who, string what, CancellationToken ct) =>
        store.AddLogAsync(company, countId, new LogEntry { At = Now, Who = who.User, Where = who.Where, What = what }, ct);

    // ---------- supervisor: set up ----------

    public async Task<CountResult> CreateAsync(string resource, string company, string storeId, string type, string location, string description,
        DateTimeOffset? due, IReadOnlyList<BinInput> bins, bool release, Actor who, CancellationToken ct, string externalRef = "",
        IReadOnlyList<RequestedItem>? requested = null, IReadOnlyList<string>? cycleItems = null, IReadOnlyList<string>? categories = null, bool noBins = false,
        SavedFrom? saved = null, IReadOnlyDictionary<string, string>? suggested = null)
    {
        if (type == CountTypes.Blind) return CountResult.No("BAD_TYPE", "Blind counts are now hazard counts: choose Hazard.");
        if (!CountTypes.New.Contains(type)) return CountResult.No("BAD_TYPE", "Count type must be Hazard, Wall to wall or Cycle count.");
        var items = type == CountTypes.Cycle ? (cycleItems ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
        if (type == CountTypes.Cycle && items.Count == 0) return CountResult.No("NO_ITEMS", "Choose the items or categories this cycle count counts.");
        if (items.Count > ItemPicks.MaxItems) return CountResult.No("TOO_MANY_ITEMS", $"A cycle count can have at most {ItemPicks.MaxItems:N0} items; this one has {items.Count:N0}. Choose fewer categories.");
        if (string.IsNullOrWhiteSpace(storeId)) return CountResult.No("NO_STORE", "Choose a store.");
        var add = CountRules.Add([], bins);
        if (noBins && add.Errors.Count > 0) return CountResult.No("TOO_MANY_LOCATIONS", $"A count without bins can have at most {CountRules.MaxBins:N0} locations. Choose one location.");
        if (release && add.Added.Count == 0) return CountResult.No("NO_BINS", "Add at least one bin before releasing the count.");
        var n = await store.NextNumberAsync(company, storeId, ct);
        var h = new CountHeader
        {
            Resource = resource, Company = company, Store = storeId, CountId = $"{storeId}-C-{n:0000}", Type = type, Location = location,
            Description = description, Due = due, CreatedBy = who.User, Created = Now, Released = release, ExternalRef = externalRef, NoBins = noBins, SavedCountId = saved?.Id ?? "", SavedTurn = saved?.Turn ?? "",
            Requested = requested?.ToList() ?? [], ItemCount = items.Count, SuggestedReasons = suggested?.ToDictionary() ?? [], Categories = type == CountTypes.Cycle ? categories?.ToList() ?? [] : [],
            RuleRecountsByItem = true,
        };
        await store.SaveCountAsync(h, ct);
        if (items.Count > 0) await store.SaveItemsAsync(company, h.CountId, items, ct);
        await Each(add.Added, async (b, c) => await store.SaveBinAsync(company, h.CountId, new CountBin { BinId = b.BinId, Location = b.Location, Description = b.Description, AssignedTo = b.AssignedTo }, c), ct);
        await Log(company, h.CountId, who, $"Created{(saved is null ? "" : $" from the saved count \"{saved.Name}\"")} {(noBins ? $"without bins, {add.Added.Count} location(s)" : $"with {add.Added.Count} bins")}{(items.Count > 0 ? $" and {items.Count} item(s) to count" : "")}{(release ? "; released" : " (draft)")}", ct);
        if (saved?.Note.Length > 0) await Log(company, h.CountId, who, saved.Note, ct);
        if (release) await Tell(e => e.ReleasedAsync(h, add.Added.Count, ct));
        return CountResult.Ok(new { h.CountId, Added = add.Added.Count, add.Duplicates, add.Errors });
    }

    public async Task<CountResult> AddBinsAsync(string company, string countId, IReadOnlyList<BinInput> rows, int firstRow, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        if (v.Header.NoBins) return CountResult.No("NO_BINS_HERE", $"{countId} was made without bins, so bins can't be added to it.");
        var add = CountRules.Add(v.Bins, rows, firstRow);
        await Each(add.Added, async (b, c) => await store.SaveBinAsync(company, countId, new CountBin { BinId = b.BinId, Location = b.Location, Description = b.Description, AssignedTo = b.AssignedTo }, c), ct);
        // Bins added to a count already on the handhelds: they are told.
        if (add.Added.Count > 0 && v.Header.Released && v.State != CountStates.Draft)
            await Tell(e => e.BinsAddedAsync(v.Header, add.Added.Select(b => b.BinId).ToList(), ct));
        if (add.Added.Count > 0) await Log(company, countId, who, $"{add.Added.Count} bins added ({string.Join(", ", add.Added.Take(5).Select(b => b.BinId))}{(add.Added.Count > 5 ? ", ..." : "")})", ct);
        return CountResult.Ok(new { Added = add.Added.Count, add.Duplicates, add.Errors });
    }

    public async Task<CountResult> ReleaseAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        (CountHeader H, int Bins)? released = null;
        var r = await UpdateHeader(company, countId, who, ct, (v, h) =>
        {
            if (h.Released) return CountResult.Ok();
            if (v.Bins.All(b => b.IsDeleted)) return CountResult.No("NO_BINS", "Add at least one bin before releasing the count.");
            h.Released = true;
            released = (h, v.Bins.Count(b => !b.IsDeleted));
            return null;
        }, "Released");
        if (r.Success && released is { } x) await Tell(e => e.ReleasedAsync(x.H, x.Bins, ct));
        return r;
    }

    public async Task<CountResult> CancelAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        // A count whose journals were all deleted in D365FO, none posted, may be cancelled (user, 7 Dec 2026):
        // D365FO is asked now, not left to the sweep.
        var peek = await ViewAsync(company, countId, ct);
        if (peek is null) return NotFound(countId);
        var gone = false;
        if (peek.State == CountStates.JournalCreated)
        {
            var parts = peek.Header.Journals.Count > 0 ? peek.Header.Journals.Where(p => p.JournalId.Length > 0).Select(p => (p.JournalId, Posted: p.Posted is not null)).ToList()
                : [(peek.Header.JournalId, Posted: false)];
            if (parts.Any(p => p.Posted)) return CountResult.No("JOURNAL_POSTED", "Part of this count is posted in D365FO; it can't be cancelled.");
            IReadOnlyList<JournalStatus> status;
            try { status = await d365.StatusAsync(peek.Header.Resource, company, parts.Select(p => p.JournalId).ToList(), ct); }
            catch (Exception e) when (e is UnavailableException or ThrottledException) { return CountResult.No("D365_UNAVAILABLE", "D365FO could not be asked whether the journal is still there. Try again."); }
            var still = parts.Where(p => status.Any(s => s.Exists && s.JournalId.Equals(p.JournalId, StringComparison.OrdinalIgnoreCase))).Select(p => p.JournalId).ToList();
            if (still.Count > 0) return CountResult.No("JOURNAL_EXISTS", $"Delete {string.Join(", ", still)} in D365FO first, then cancel the count.");
            gone = true;
        }
        CountHeader? cancelled = null;
        var r = await UpdateHeader(company, countId, who, ct, (v, h) =>
        {
            if (v.State is CountStates.Posted || v.State is CountStates.JournalCreated && !gone) return CountResult.No("JOURNAL_EXISTS", "The journal is made; delete it in D365FO first, then cancel the count.");
            if (!h.Cancelled && h.Released) cancelled = h;
            h.Cancelled = true;
            return null;
        }, "Cancelled");
        if (r.Success && cancelled is { } c) await Tell(e => e.CancelledAsync(c, ct));
        return r;
    }

    /// <summary>× on a bin: nobody started it - removed; otherwise a deleted marker, its versions kept.</summary>
    public Task<CountResult> DeleteBinAsync(string company, string countId, string binId, Actor who, CancellationToken ct) =>
        Again(() => DeleteBinOnceAsync(company, countId, binId, who, ct));

    private async Task<CountResult> DeleteBinOnceAsync(string company, string countId, string binId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || b.IsDeleted) return CountResult.No("NO_BIN", $"Bin {binId} is not in this count.");
        if (b.State == BinStates.NotStarted && b.Versions.Count == 0)
        {
            // Saved first: a worker who opened it in the same moment is not deleted with it (the save meets theirs).
            b.State = BinStates.Deleted;
            await store.SaveBinAsync(company, countId, b, ct);
            await store.DeleteBinAsync(company, countId, b.BinId, ct);
            await Log(company, countId, who, $"Bin {b.BinId} deleted (not started)", ct);
            return CountResult.Ok(new { Removed = true });
        }
        b.StateBeforeDelete = b.State;
        b.State = BinStates.Deleted;
        b.DeletedBy = who.User;
        // The worker counting it keeps it: restored, they carry on with every line they have (user, 15 Dec 2026).
        await store.SaveBinAsync(company, countId, b, ct);
        await Log(company, countId, who, $"Bin {b.BinId} marked deleted" + (b.ClaimedBy.Length > 0 ? $" while {b.ClaimedBy} was counting it ({b.ProgressLines} line(s) so far, kept in case it is restored)" : ""), ct);
        return CountResult.Ok(new { Removed = false });
    }

    /// <summary>Who counts these bins; blank: anyone. A bin being counted now stays with its counter until it is finished or released.</summary>
    public async Task<CountResult> AssignAsync(string company, string countId, IReadOnlyList<string> binIds, string user, Actor who, CancellationToken ct)
    {
        user = user.Trim().ToUpperInvariant();
        var ids = binIds.Select(CountRules.NormalizeBin).ToHashSet();
        for (var attempt = 0; ; attempt++)
        {
            var v = await ViewAsync(company, countId, ct);
            if (v is null) return NotFound(countId);
            if (!Editable(v.State)) return Closed(v);
            var picked = v.Bins.Where(b => !b.IsDeleted && ids.Contains(b.BinId)).ToList();
            if (picked.Count == 0) return CountResult.No("NO_BIN", "Pick the bins to assign.");
            try
            {
                await Each(picked.Where(b => b.AssignedTo != user), async (b, c) => { b.AssignedTo = user; await store.SaveBinAsync(company, countId, b, c); }, ct);
            }
            catch (ConcurrencyException) when (attempt < 4) { continue; } // a handheld saved one of them: read again
            var names = string.Join(", ", picked.Take(20).Select(b => b.BinId)) + (picked.Count > 20 ? $" and {picked.Count - 20} more" : "");
            await Log(company, countId, who, user.Length > 0 ? $"Assigned to {user}: {names}" : $"For any counter again: {names}", ct);
            return CountResult.Ok(new { Assigned = picked.Count });
        }
    }

    public Task<CountResult> RestoreBinAsync(string company, string countId, string binId, Actor who, CancellationToken ct) =>
        Again(() => RestoreBinOnceAsync(company, countId, binId, who, ct));

    private async Task<CountResult> RestoreBinOnceAsync(string company, string countId, string binId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || !b.IsDeleted) return CountResult.No("NOT_DELETED", $"Bin {binId} is not deleted.");
        b.State = b.StateBeforeDelete.Length > 0 ? b.StateBeforeDelete : BinStates.NotStarted;
        b.StateBeforeDelete = "";
        b.DeletedBy = "";
        await store.SaveBinAsync(company, countId, b, ct);
        await Log(company, countId, who, $"Bin {b.BinId} restored", ct);
        return CountResult.Ok();
    }

    // ---------- handheld ----------

    /// <summary>
    /// Released counts of a store with bins to count or recount: the handheld's Count list. A count
    /// whose bins are all counted (To review) is not shown (user, 3 Dec 2026: "if counted do not show
    /// that count in app"); it comes back if the supervisor asks for a recount.
    /// </summary>
    public async Task<IReadOnlyList<CountView>> WorkAsync(string company, string storeId, CancellationToken ct) =>
        (await ListAsync(company, storeId, ct)).Where(v => v.State is CountStates.Counting or CountStates.Recounts).ToList();

    /// <summary>
    /// A worker opens a bin: it is theirs until they submit it, leave it untouched, or a supervisor
    /// releases it in the portal (user, 1 Dec 2026). Anyone else is refused with BIN_LOCKED.
    /// </summary>
    /// <remarks>
    /// The same worker on another handheld (user, 8 Dec 2026: carry on a bin's count on another device): the answer holds
    /// the lines saved so far, and OtherDevice says they came from another handheld, so that one carries on from them
    /// instead of sending fewer lines over them.
    /// </remarks>
    public async Task<CountResult> ClaimBinAsync(string company, string countId, string binId, Actor who, CancellationToken ct, string deviceId = "")
    {
        for (var attempt = 0; ; attempt++)
        {
            var v = await ViewAsync(company, countId, ct);
            if (v is null) return NotFound(countId);
            if (v.State is CountStates.Cancelled) return CountResult.No("COUNT_CANCELLED", "This count was cancelled.");
            var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
            if (b is null || b.IsDeleted) return CountResult.No("BIN_DELETED", $"Bin {binId} was removed from this count.");
            if (b.State is not (BinStates.NotStarted or BinStates.RecountRequested or BinStates.Counting))
                return CountResult.No("BIN_COUNTED", $"Bin {b.BinId} is already counted. Your supervisor sends it back if it needs a recount.");
            if (b.ClaimedBy.Length > 0 && !b.ClaimedBy.Equals(who.User, StringComparison.OrdinalIgnoreCase))
                return CountResult.No("BIN_LOCKED", $"Bin {b.BinId} is being counted by {b.ClaimedBy}. Your supervisor can release it in the portal.",
                    new { b.BinId, b.ClaimedBy });
            // For another counter. BIN_LOCKED, as apps from before this stop on that code; a bin they already hold stays theirs.
            if (b.ClaimedBy.Length == 0 && !CountRules.MayCount(b, who.User))
                return CountResult.No("BIN_LOCKED", $"Bin {b.BinId} is assigned to {b.AssignedTo}. Your supervisor can change that in the portal.", new { b.BinId, b.AssignedTo });
            if (b.ClaimedBy.Length == 0 || b.ClaimId.Length == 0)
            {
                b.ClaimedBy = who.User;
                b.ClaimId = Guid.NewGuid().ToString("N");
            }
            b.ClaimedAt = Now;
            if (b.State == BinStates.NotStarted) b.State = BinStates.Counting;
            try { await store.SaveBinAsync(company, countId, b, ct); }
            catch (ConcurrencyException) when (attempt < 4) { continue; } // someone opened it at the same moment: read again
            var progress = b.ProgressLines > 0 ? await store.GetLinesAsync(company, countId, b.BinId, 0, ct) : [];
            var otherDevice = progress.Count > 0 && b.ProgressDevice.Length > 0 && deviceId.Length > 0
                && !b.ProgressDevice.Equals(deviceId, StringComparison.OrdinalIgnoreCase);
            return CountResult.Ok(new { b.BinId, b.State, b.ClaimedBy, b.ClaimId, Scanned = b.ProgressAt is not null || b.ProgressLines > 0,
                Lines = progress, OtherDevice = otherDevice });
        }
    }

    /// <summary>
    /// The worker left the bin without counting anything: it is free again. Once anything was
    /// scanned (progress sent, even if the lines were deleted again) only a supervisor or admin
    /// releases it, in the portal (user, 1 Dec 2026).
    /// </summary>
    public async Task<CountResult> ReleaseClaimAsync(string company, string countId, string binId, string claimId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || b.ClaimId.Length == 0 || b.ClaimId != claimId) return CountResult.Ok(new { Released = false });
        if (b.ProgressLines > 0 || b.ProgressAt is not null) return CountResult.Ok(new { Released = false }); // scanned: the supervisor decides
        Unclaim(b);
        try { await store.SaveBinAsync(company, countId, b, ct); } catch (ConcurrencyException) { return CountResult.Ok(new { Released = false }); }
        return CountResult.Ok(new { Released = true });
    }

    /// <summary>
    /// The lines counted so far in a claimed bin, sent as the worker counts: the supervisor sees
    /// them and can keep them when releasing the bin. Refused with BIN_RELEASED once the claim is gone.
    /// </summary>
    public async Task<CountResult> SaveProgressAsync(string company, string countId, string binId, string claimId, IReadOnlyList<CountLine> lines,
        string deviceId, Actor who, CancellationToken ct)
    {
        if (lines.Any(l => string.IsNullOrWhiteSpace(l.ItemId) || l.Quantity < 0)) return CountResult.No("BAD_LINE", "Every line needs an item and a quantity of 0 or more.");
        for (var attempt = 0; ; attempt++)
        {
            var v = await ViewAsync(company, countId, ct);
            if (v is null) return NotFound(countId);
            var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
            if (b is null || b.IsDeleted) return CountResult.No("BIN_DELETED", $"Bin {binId} was removed from this count.");
            if (claimId.Length == 0 || b.ClaimId != claimId) return Released(b);
            var (listed, _) = await OnlyListedAsync(v.Header, lines, ct);
            var keep = listed.Select((l, i) => { l.LineId = $"{i + 1:00000}"; return l; }).ToList();
            b.ProgressLines = keep.Count;
            b.ProgressQuantity = keep.Sum(l => l.Quantity);
            b.ProgressAt = Now;
            b.ProgressDevice = deviceId;
            try
            {
                await store.SaveBinAsync(company, countId, b, ct);
            }
            catch (ConcurrencyException) when (attempt < 4)
            {
                continue;
            }
            await store.DeleteLinesAsync(company, countId, b.BinId, 0, ct);
            if (keep.Count > 0) await store.SaveLinesAsync(company, countId, b.BinId, 0, keep, ct);
            return CountResult.Ok(new { b.BinId, Lines = keep.Count });
        }
    }

    /// <summary>
    /// Supervisor or admin, in the portal: frees a bin a worker holds. With <paramref name="keep"/>
    /// the lines that worker counted so far become the bin's next version (as if they had submitted
    /// it); without, they are deleted and the bin can be counted again. Either way the worker's
    /// handheld is told the bin was released and its lines there are not sent.
    /// </summary>
    public Task<CountResult> ReleaseBinAsync(string company, string countId, string binId, bool keep, Actor who, CancellationToken ct) =>
        Again(() => ReleaseBinOnceAsync(company, countId, binId, keep, who, ct));

    private async Task<CountResult> ReleaseBinOnceAsync(string company, string countId, string binId, bool keep, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || b.IsDeleted) return CountResult.No("NO_BIN", $"Bin {binId} is not in this count.");
        if (b.ClaimedBy.Length == 0) return CountResult.No("NOT_LOCKED", $"Nobody is counting bin {b.BinId}.");
        var holder = b.ClaimedBy;
        if (keep && b.ProgressLines > 0)
        {
            var lines = await store.GetLinesAsync(company, countId, b.BinId, 0, ct);
            var kept = await SubmitBinAsync(company, countId, b.BinId, "release-" + b.ClaimId, false, lines.ToList(), b.ProgressDevice,
                new Actor(holder, $"Kept by {who.User} when releasing the bin in the portal"), ct, claimId: b.ClaimId);
            if (!kept.Success) return kept;
            await Log(company, countId, who, $"Bin {b.BinId} released from {holder}: their {lines.Count} line(s) kept", ct);
            return CountResult.Ok(new { b.BinId, Kept = lines.Count });
        }
        var dropped = b.ProgressLines;
        Unclaim(b);
        await store.SaveBinAsync(company, countId, b, ct);
        await store.DeleteLinesAsync(company, countId, b.BinId, 0, ct);
        await Log(company, countId, who, $"Bin {b.BinId} released from {holder}" + (dropped > 0 ? $": their {dropped} line(s) deleted" : ""), ct);
        return CountResult.Ok(new { b.BinId, Kept = 0 });
    }

    /// <summary>
    /// The supervisor marks a bin empty in the portal (user, 15 Dec 2026): kept as a round, as from a handheld. Only a bin
    /// waiting for a count or recount - one being counted is released first, a counted one sent back for a recount first.
    /// </summary>
    public async Task<CountResult> MarkEmptyAsync(string company, string countId, string binId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        if (!v.Header.Released) return CountResult.No("NOT_RELEASED", "Release the count first.");
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || b.IsDeleted) return CountResult.No("NO_BIN", $"Bin {binId} is not in this count.");
        if (NotWaiting(b) is { } no) return no;
        return await SubmitBinAsync(company, countId, b.BinId, "portal-empty-" + Guid.NewGuid().ToString("N"), true, [], "Portal", who, ct, waitingOnly: true);
    }

    private static CountResult? NotWaiting(CountBin b) =>
        b.ClaimedBy.Length > 0 ? CountResult.No("BIN_LOCKED", $"Bin {b.BinId} is being counted by {b.ClaimedBy}. Release it first.")
        : !CountRules.ToDo(b) ? CountResult.No("BIN_COUNTED", $"Bin {b.BinId} is already counted. Send it back for a recount first.") : null;

    /// <summary>
    /// A portal action that met another save of the same bin (a handheld saves after every scan) is done again on what is
    /// there now (user, 16 Dec 2026: "test all edge cases").
    /// </summary>
    private static async Task<CountResult> Again(Func<Task<CountResult>> act)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await act(); }
            catch (ConcurrencyException) when (attempt < 4) { }
        }
    }

    /// <summary>Claim and progress off; a bin nobody has counted yet goes back to Not started.</summary>
    private static void Unclaim(CountBin b)
    {
        b.ClaimedBy = "";
        b.ClaimId = "";
        b.ClaimedAt = null;
        b.ProgressLines = 0;
        b.ProgressQuantity = 0;
        b.ProgressAt = null;
        b.ProgressDevice = "";
        if (b.State == BinStates.Counting) b.State = b.Versions.Count == 0 ? BinStates.NotStarted : BinStates.Counted;
    }

    private static CountResult Released(CountBin b) => CountResult.No("BIN_RELEASED",
        $"Your supervisor released bin {b.BinId} in the portal. The lines on this handheld were not sent.");

    /// <summary>
    /// A bin counted (or marked empty) on a handheld - first count or recount, possibly sent hours
    /// later from an offline device. Always kept as a new version (never lost); sending the same
    /// submission again changes nothing. A bin already accepted keeps its accepted version: the late
    /// count is kept for the supervisor to see. On-hand for the variance is read from D365FO when it
    /// can be; if it can't, the version is kept without it.
    /// </summary>
    public async Task<CountResult> SubmitBinAsync(string company, string countId, string binId, string submissionId, bool empty,
        IReadOnlyList<CountLine> lines, string deviceId, Actor who, CancellationToken ct, string claimId = "", string location = "", bool waitingOnly = false)
    {
        if (string.IsNullOrWhiteSpace(submissionId)) return CountResult.No("INVALID_REQUEST", "SubmissionId is required.");
        if (!empty && lines.Count == 0) return CountResult.No("NO_LINES", "Nothing was counted. Count the items, or mark the bin empty.");
        if (empty && lines.Count > 0) return CountResult.No("EMPTY_WITH_LINES", "An empty bin can't have items.");
        if (lines.Any(l => string.IsNullOrWhiteSpace(l.ItemId) || l.Quantity < 0)) return CountResult.No("BAD_LINE", "Every line needs an item and a quantity of 0 or more.");
        for (var attempt = 0; ; attempt++)
        {
            var v = await ViewAsync(company, countId, ct);
            if (v is null) return NotFound(countId);
            if (v.State is CountStates.Cancelled) return CountResult.No("COUNT_CANCELLED", "This count was cancelled.");
            var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
            if (b is null) return CountResult.No("BIN_DELETED", $"Bin {binId} was removed from this count.");
            var same = b.Versions.FirstOrDefault(x => x.SubmissionId == submissionId);
            if (same is not null) return CountResult.Ok(new { b.BinId, Version = same.Number, Existing = true });
            if (b.IsDeleted)
                return CountResult.No("BIN_DELETED", $"Bin {binId} was removed from this count. Your count was not needed.");
            // Marked empty in the portal: never over a count or a claim that came in the same moment.
            if (waitingOnly && NotWaiting(b) is { } no) return no;
            // Counted under a claim the supervisor has since released: their decision stands.
            // (A bin counted offline, never claimed, is still kept - nothing counted is lost.)
            if (claimId.Length > 0 && b.ClaimId != claimId) return Released(b);
            var hadProgress = b.ClaimId.Length > 0 && (claimId.Length > 0 || b.ClaimedBy.Equals(who.User, StringComparison.OrdinalIgnoreCase));
            // Items were scanned in this bin (user, 1 Dec 2026): it can't be marked empty - count and close it,
            // or a supervisor releases it.
            if (empty && hadProgress && (b.ProgressAt is not null || b.ProgressLines > 0))
                return CountResult.No("BIN_SCANNED", $"Items were scanned in bin {b.BinId}, so it can't be marked empty. Count its items and close it, or ask a supervisor to release it.");

            var number = b.Versions.Count + 1;
            var recount = b.State == BinStates.RecountRequested || b.Versions.Count > 0;
            // A cycle count keeps only its items: lines of other items (an older app, or offline) are left out and logged.
            var (listed, leftOut) = await OnlyListedAsync(v.Header, lines, ct);
            if (leftOut.Count > 0 && attempt == 0)
                await Log(company, countId, who, $"Bin {b.BinId}: {leftOut.Count} item(s) not in this cycle count left out ({string.Join(", ", leftOut.Take(10))}{(leftOut.Count > 10 ? ", ..." : "")})", ct);
            // One item sent back (19 Dec 2026): only it is taken from the handheld, the rest of the bin is the round before.
            var only = b.State == BinStates.RecountRequested && b.RecountItems.Count > 0 ? b.RecountItems.ToList() : null;
            if (only is not null)
            {
                bool Of(CountLine l) => only.Contains(l.ItemId.Trim().ToUpperInvariant());
                var others = listed.Where(l => !Of(l)).Select(l => l.ItemId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (others.Count > 0 && attempt == 0)
                    await Log(company, countId, who, $"Bin {b.BinId}: {others.Count} item(s) not in this recount left out ({string.Join(", ", others.Take(10))}{(others.Count > 10 ? ", ..." : "")})", ct);
                var before = b.RecountBase > 0 ? (await store.GetLinesAsync(company, countId, b.BinId, b.RecountBase, ct)).Where(l => !Of(l)) : [];
                listed = [.. before.Select(l => { l.LineId = ""; return l; }), .. listed.Where(Of)];
                empty = listed.Count == 0;
            }
            if (!empty && listed.Count == 0) empty = true;
            // Every bin is in a location (user, 3 Dec 2026): lines sent without one (a recount opened from the
            // handheld's Recount list, app 2.4.1 and older) take the bin's location - the one the worker chose,
            // the bin's or the count's, else where the bin was counted last time.
            var place = new[] { lines.Select(l => l.WMSLocationId.Trim()).FirstOrDefault(l => l.Length > 0), location.Trim(), b.Location, v.Header.Location, b.Latest?.Location }
                .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
            var keep = listed.Select((l, i) =>
            {
                l.LineId = string.IsNullOrEmpty(l.LineId) ? $"{i + 1:00000}" : l.LineId;
                if (l.WMSLocationId.Trim().Length == 0 && place.Length > 0) l.WMSLocationId = place;
                return l;
            }).ToList();
            // On-hand and cost are read straight after this bin is saved (OnHandAtCountAsync, counting plan phase 1);
            // what that could not read, the review reads for the whole count in one call (OnHandForReviewAsync).
            b.Versions.Add(new BinVersion
            {
                Number = number, CountedBy = who.User, DeviceId = deviceId, SubmissionId = submissionId, Submitted = Now, Empty = empty,
                LineCount = keep.Count, Quantity = keep.Sum(l => l.Quantity), IsRecount = recount,
                Location = place, ItemsRecounted = only ?? [],
            });
            if (only is not null) { b.RecountItems = []; b.RecountBase = 0; }
            var late = b.State == BinStates.Accepted || v.Header.JournalRequested;
            if (!late) b.State = empty ? BinStates.Empty : BinStates.Counted;
            // The claim ends with the count: its own, or the counter's own claim from another handheld.
            if (hadProgress) { var st = b.State; Unclaim(b); b.State = st; }
            try
            {
                await store.SaveLinesAsync(company, countId, b.BinId, number, keep, ct);
                await store.SaveBinAsync(company, countId, b, ct);
            }
            catch (ConcurrencyException) when (attempt < 4)
            {
                continue; // two handhelds sent the same bin at once: read again, the other one is kept too
            }
            if (hadProgress) await store.DeleteLinesAsync(company, countId, b.BinId, 0, ct);
            await Log(company, countId, who, $"{b.BinId} v{number} {(empty ? "marked empty" : $"counted ({keep.Count} lines)")}{(recount ? " - recount" : "")}{(late ? " - arrived after the bin was closed, kept for reference" : "")}", ct);
            if (!empty && !late && keep.Count > 0 && ReadOnHandAtCount)
            {
                // On-hand at the time of the count (counting plan phase 1, 18 Dec 2026): read now, so sales after
                // counting are not differences. The handheld waits OnHandWait at most; the read carries on after.
                // Then the count rules (parts B and C), once the on-hand is there.
                var read = ReadThenRulesAsync(v.Header, b.BinId, number);
                if (await Task.WhenAny(read, Task.Delay(OnHandWait, ct)) == read) await read;
                else _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            else if (!late) await RulesQuietlyAsync(company, countId); // an empty bin can finish a location
            return CountResult.Ok(new { b.BinId, Version = number, Existing = false, Late = late });
        }
    }

    // ---------- supervisor: review ----------

    /// <summary>Stock keys asked of D365FO in one call; a count larger than this takes a few.</summary>
    public const int OnHandBatch = 500;

    /// <summary>
    /// D365FO's on-hand and unit cost of <paramref name="keys"/> in the count's store, by StockKey - a blank dimension
    /// is all of it - read OnHandBatch keys at a time, one call after another. Null when D365FO can't be reached.
    /// </summary>
    public async Task<Dictionary<string, (decimal OnHand, decimal? UnitCost)>?> OnHandOfAsync(CountHeader h, IReadOnlyList<CountLine> keys, CancellationToken ct)
    {
        var read = new Dictionary<string, (decimal OnHand, decimal? UnitCost)>();
        foreach (var chunk in keys.GroupBy(k => k.StockKey).Select(g => g.First()).Chunk(OnHandBatch))
        {
            var answer = await d365.OnHandAsync(h.Resource, h.Company, h.Store, chunk, ct);
            if (answer is null) return null;
            for (var i = 0; i < chunk.Length; i++) read[chunk[i].StockKey] = answer[i];
        }
        return read;
    }

    /// <summary>
    /// D365FO on-hand and unit cost for every counted line of the count not read yet - all bins and
    /// versions together, each stock key once - in one call (or one per <see cref="OnHandBatch"/>
    /// keys). Versions already read are skipped without reading their lines, so opening the review
    /// again costs D365FO nothing. Answers how many versions were filled; 0 when D365FO is not reached.
    /// </summary>
    public async Task<int> OnHandForReviewAsync(string company, string countId, CancellationToken ct, CountView? known = null)
    {
        // known: the view the caller has just read, so the bins are not read twice (user, 6 Dec 2026: "make page 2 faster too").
        var v = known ?? await ViewAsync(company, countId, ct);
        if (v is null) return 0;
        var todo = v.Bins.Where(b => !b.IsDeleted).SelectMany(b => b.Versions.Where(x => !x.OnHandRead).Select(ver => (Bin: b, Version: ver, Lines: new List<CountLine>()))).ToList();
        if (todo.Count == 0) return 0;
        await Each(todo, async (t, c) => t.Lines.AddRange(await store.GetLinesAsync(company, countId, t.Bin.BinId, t.Version.Number, c)), ct);
        var keys = todo.SelectMany(t => t.Lines).Where(l => l.OnHand is null || l.UnitCost is null)
            .GroupBy(l => l.StockKey).Select(g => g.First()).ToList();
        var read = new Dictionary<string, (decimal OnHand, decimal? UnitCost)>();
        foreach (var chunk in keys.Chunk(OnHandBatch))
        {
            var answer = await d365.OnHandAsync(v.Header.Resource, company, v.Header.Store, chunk, ct);
            if (answer is null) return 0; // D365FO not reached: tried again the next time the review opens
            for (var i = 0; i < chunk.Length; i++) read[chunk[i].StockKey] = answer[i];
        }
        var at = Now;
        foreach (var (_, _, lines) in todo)
            foreach (var l in lines)
                if (read.TryGetValue(l.StockKey, out var r)) { l.OnHandAt ??= l.OnHand is null ? at : null; l.OnHand ??= r.OnHand; l.UnitCost ??= r.UnitCost; }
        await Each(todo, async (t, c) => await store.SaveLinesAsync(company, countId, t.Bin.BinId, t.Version.Number, t.Lines, c), ct);
        var filled = 0;
        foreach (var (bin, ver, lines) in todo)
        {
            Summarize(ver, lines);
            ver.OnHandAt ??= at;
            filled++;
        }
        await Each(todo.Select(t => t.Bin).Distinct(), async (bin, c) =>
        {
            try { await store.SaveBinAsync(company, countId, bin, c); }
            catch (ConcurrencyException) { /* the bin changed meanwhile: its versions are read again next time */ }
        }, ct);
        if (keys.Count > 0) await Log(company, countId, new Actor("Middleware", "D365FO"), $"On-hand and cost read for {keys.Count} item(s) in {(keys.Count + OnHandBatch - 1) / OnHandBatch} call(s)", ct);
        return filled;
    }

    /// <summary>Scans of the same item add up before on-hand is taken off - once per item, not per scan (3 Dec 2026).</summary>
    private static void Summarize(BinVersion ver, IReadOnlyList<CountLine> lines)
    {
        var perItem = lines.GroupBy(l => l.StockKey).Select(g => (Qty: g.Sum(l => l.Quantity), g.First().OnHand, g.First().UnitCost)).ToList();
        ver.VarianceLines = perItem.Count(x => x.OnHand is { } oh && oh != x.Qty);
        ver.Value = Math.Round(perItem.Where(x => x.UnitCost is not null).Sum(x => x.Qty * x.UnitCost!.Value), 2);
        ver.VarianceValue = Math.Round(perItem.Where(x => x.UnitCost is not null && x.OnHand is not null).Sum(x => (x.Qty - x.OnHand!.Value) * x.UnitCost!.Value), 2);
        ver.OnHandRead = true;
    }

    /// <summary>Read on-hand when a bin is sent (counting plan phase 1); off only in tests that count D365FO's calls.</summary>
    public bool ReadOnHandAtCount { get; set; } = true;
    /// <summary>How long a handheld's send waits for that read; past it the read carries on without it.</summary>
    public static readonly TimeSpan OnHandWait = TimeSpan.FromSeconds(3);
    /// <summary>One on-hand read at a time from the whole middleware (D365FO load rule): sends from many handhelds queue here.</summary>
    private static readonly SemaphoreSlim OnHandGate = new(1, 1);

    /// <summary>
    /// D365FO on-hand and cost for one bin round, straight after it was sent. Fills its lines and the round's
    /// differences, marked as read at the count. Anything that fails leaves the round to the review, as before.
    /// </summary>
    private async Task OnHandAtCountAsync(CountHeader h, string binId, int number, CancellationToken ct)
    {
        await OnHandGate.WaitAsync(ct);
        try
        {
            var lines = (await store.GetLinesAsync(h.Company, h.CountId, binId, number, ct)).ToList();
            // An item recount's round keeps the other items' on-hand as read at their own count.
            var unread = lines.Where(l => l.OnHandAt is null).ToList();
            if (unread.Count == 0) return;
            var read = await OnHandOfAsync(h, unread, ct);
            if (read is null) return; // D365FO not reached: the review reads it
            var at = Now;
            foreach (var l in unread)
                if (read.TryGetValue(l.StockKey, out var r)) { l.OnHand = r.OnHand; l.UnitCost = r.UnitCost; l.OnHandAt = at; }
            await store.SaveLinesAsync(h.Company, h.CountId, binId, number, lines, ct);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var v = await ViewAsync(h.Company, h.CountId, ct);
                var b = v?.Bins.FirstOrDefault(x => x.BinId == binId);
                var ver = b?.Versions.FirstOrDefault(x => x.Number == number);
                if (b is null || ver is null) return;
                Summarize(ver, lines);
                ver.OnHandAt = at;
                ver.OnHandAtCount = true;
                try { await store.SaveBinAsync(h.Company, h.CountId, b, ct); return; }
                catch (ConcurrencyException) { /* the bin changed meanwhile: read it again */ }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "On-hand at count for {Company}/{CountId} bin {Bin} v{Version} not read; the review reads it", h.Company, h.CountId, binId, number);
        }
        finally { OnHandGate.Release(); }
    }

    /// <summary>Called once a count's journals are all posted (the results history, CountResults).</summary>
    public Func<CountHeader, CancellationToken, Task>? Posted { get; set; }

    private async Task TellPosted(string company, string countId, CancellationToken ct)
    {
        if (Posted is null) return;
        try
        {
            if (await store.GetCountAsync(company, StoreOf(countId), countId, ct) is { Posted: not null } h) await Posted(h, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Results of {Company}/{CountId} not kept after posting; the nightly pass keeps them", company, countId);
        }
    }

    /// <summary>The posted journal's lines with the bins each came from (accepted rounds, plus lines of 0 for stock not found).</summary>
    public async Task<(CountView? View, List<(CountLine Key, decimal Counted, List<string> Bins)> Lines)> ResultLinesAsync(CountHeader h, CancellationToken ct)
    {
        var (v, totals) = await JournalTotalsAsync(h.Company, h.CountId, ct);
        var lines = totals.Select(t => (t.Value.Key, t.Value.Quantity, t.Value.Bins)).ToList();
        foreach (var (key, counted) in await NotFoundLinesAsync(h, v?.Bins, lines.Select(l => l.Key).ToList(), live: false, ct) ?? [])
            lines.Add((key, counted, []));
        return (v, lines);
    }

    /// <summary>Recounts a bin may have after its first count (user, 3 Dec 2026: "max recount parameter per bin, 5 by default").</summary>
    public const int DefaultMaxRecounts = 5, MaxRecountsLimit = 20;
    private const string RecountSetting = "recounts";

    public async Task<int> MaxRecountsAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, RecountSetting, ct) is { } json
        && System.Text.Json.Nodes.JsonNode.Parse(json)?["maxRecounts"] is System.Text.Json.Nodes.JsonValue n && n.TryGetValue<int>(out var max) && max is >= 1 and <= MaxRecountsLimit
            ? max : DefaultMaxRecounts;

    /// <summary>Saves the company's recount limit; answers the problem when out of range.</summary>
    public async Task<string?> SaveMaxRecountsAsync(string company, int max, CancellationToken ct)
    {
        if (max is < 1 or > MaxRecountsLimit) return $"Max recounts per bin: 1 to {MaxRecountsLimit}.";
        await store.SaveSettingAsync(company, RecountSetting, new System.Text.Json.Nodes.JsonObject { ["maxRecounts"] = max }.ToJsonString(), ct);
        return null;
    }

    private const string PageSetting = "pages";

    /// <summary>Lines per page of the portal's line lists (Count setup; user, 4 Dec 2026), 100 unless changed.</summary>
    public async Task<int> PageSizeAsync(string company, CancellationToken ct) =>
        await store.GetSettingAsync(company, PageSetting, ct) is { } json
        && System.Text.Json.Nodes.JsonNode.Parse(json)?["size"] is System.Text.Json.Nodes.JsonValue n && n.TryGetValue<int>(out var size)
            ? JournalLines.ClampSize(size, JournalLines.DefaultPageSize) : JournalLines.DefaultPageSize;

    /// <summary>Saves the lines per page; answers the problem when out of range.</summary>
    public async Task<string?> SavePageSizeAsync(string company, int size, CancellationToken ct)
    {
        if (size is < JournalLines.MinPageSize or > JournalLines.MaxPageSize) return $"Lines per page: {JournalLines.MinPageSize} to {JournalLines.MaxPageSize}.";
        await store.SaveSettingAsync(company, PageSetting, new System.Text.Json.Nodes.JsonObject { ["size"] = size }.ToJsonString(), ct);
        return null;
    }

    /// <summary>Recounts a bin has had: every count after its first.</summary>
    public static int RecountsOf(CountBin b) => Math.Max(0, b.Versions.Count - 1);

    public Task<CountResult> RecountAsync(string company, string countId, IReadOnlyList<string>? binIds, Actor who, CancellationToken ct) =>
        Again(() => RecountOnceAsync(company, countId, binIds, who, ct));

    private async Task<CountResult> RecountOnceAsync(string company, string countId, IReadOnlyList<string>? binIds, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var ids = binIds?.Select(CountRules.NormalizeBin).ToHashSet();
        var picked = v.Bins.Where(b => !b.IsDeleted && (ids is null || ids.Contains(b.BinId))
            && (b.State is BinStates.Counted or BinStates.Empty or BinStates.Accepted || b.State == BinStates.RecountRequested && b.RecountItems.Count > 0)).ToList();
        if (picked.Count == 0) return CountResult.No("NOTHING_TO_RECOUNT", "Pick bins that have been counted.");
        // The recount limit: bins that reached it are left out; none left - refused.
        var max = await MaxRecountsAsync(company, ct);
        var atLimit = picked.Where(b => RecountsOf(b) >= max).Select(b => b.BinId).ToList();
        picked = picked.Where(b => RecountsOf(b) < max).ToList();
        if (picked.Count == 0)
            return CountResult.No("MAX_RECOUNTS", atLimit.Count == 1
                ? $"Bin {atLimit[0]} has had {max} recount(s), the most allowed. Accept one of its counts."
                : $"These bins have had {max} recount(s), the most allowed: {string.Join(", ", atLimit)}. Accept one of their counts.");
        await Each(picked, async (b, c) =>
        {
            b.State = BinStates.RecountRequested;
            b.AcceptedVersion = 0;
            b.AcceptedByRules = false;
            b.RecountAskedBy = who.User;
            b.RecountItems = [];
            b.RecountBase = 0;
            await store.SaveBinAsync(company, countId, b, c);
        }, ct);
        await Log(company, countId, who, $"Recount asked: {string.Join(", ", picked.Take(20).Select(b => b.BinId))}{(picked.Count > 20 ? $" and {picked.Count - 20} more" : "")}", ct);
        await Tell(e => e.RecountAsync(v.Header, picked.Select(b => b.BinId).ToList(), ct));
        return CountResult.Ok(new { Bins = picked.Select(b => b.BinId).ToList(), AtLimit = atLimit });
    }

    /// <summary>
    /// One item counted again in <paramref name="binIds"/> (user, 19 Dec 2026): only it goes back, the rest of each bin stays as
    /// counted. Each bin waits ("Recount out", not accepted) until the item comes back. The max recounts limit is per item.
    /// Bins already out for a whole recount are left as they are.
    /// </summary>
    public Task<CountResult> RecountItemAsync(string company, string countId, string itemId, IReadOnlyList<string> binIds, Actor who, CancellationToken ct) =>
        Again(() => RecountItemOnceAsync(company, countId, itemId, binIds, who, ct));

    private async Task<CountResult> RecountItemOnceAsync(string company, string countId, string itemId, IReadOnlyList<string> binIds, Actor who, CancellationToken ct)
    {
        var item = itemId.Trim().ToUpperInvariant();
        if (item.Length == 0) return CountResult.No("INVALID_REQUEST", "Say which item to recount.");
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var ids = binIds.Select(CountRules.NormalizeBin).ToHashSet();
        var picked = v.Bins.Where(b => !b.IsDeleted && ids.Contains(b.BinId)
            && (b.State is BinStates.Counted or BinStates.Empty or BinStates.Accepted || b.State == BinStates.RecountRequested && b.RecountItems.Count > 0)).ToList();
        if (picked.Count == 0) return CountResult.No("NOTHING_TO_RECOUNT", "Pick bins that have been counted.");
        var max = await MaxRecountsAsync(company, ct);
        var had = v.Header.ItemRecounts.GetValueOrDefault(item);
        if (had >= max) return CountResult.No("MAX_RECOUNTS", $"Item {itemId.Trim()} has had {max} recount(s), the most allowed. Accept one of its counts.");
        v.Header.ItemRecounts[item] = had + 1;
        await store.SaveCountAsync(v.Header, ct); // before the bins: two supervisors at once can't both pass the limit
        await Each(picked, async (b, c) =>
        {
            if (b.State != BinStates.RecountRequested) b.RecountBase = b.Shown?.Number ?? 0;
            if (!b.RecountItems.Contains(item)) b.RecountItems.Add(item);
            b.State = BinStates.RecountRequested;
            b.AcceptedVersion = 0;
            b.AcceptedByRules = false;
            b.RecountAskedBy = who.User;
            await store.SaveBinAsync(company, countId, b, c);
        }, ct);
        await Log(company, countId, who, $"Recount of item {itemId.Trim()} asked: {string.Join(", ", picked.Take(20).Select(b => b.BinId))}{(picked.Count > 20 ? $" and {picked.Count - 20} more" : "")}", ct);
        await Tell(e => e.RecountAsync(v.Header, picked.Select(b => b.BinId).ToList(), ct));
        return CountResult.Ok(new { Bins = picked.Select(b => b.BinId).ToList(), ItemId = itemId.Trim() });
    }

    public Task<CountResult> AcceptAsync(string company, string countId, string binId, int version, Actor who, CancellationToken ct) =>
        Again(() => AcceptOnceAsync(company, countId, binId, version, who, ct));

    private async Task<CountResult> AcceptOnceAsync(string company, string countId, string binId, int version, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var b = v.Bins.FirstOrDefault(x => x.BinId == CountRules.NormalizeBin(binId));
        if (b is null || b.IsDeleted) return CountResult.No("NO_BIN", $"Bin {binId} is not in this count.");
        if (b.Versions.All(x => x.Number != version)) return CountResult.No("NO_VERSION", $"Bin {binId} has no version {version}.");
        b.AcceptedVersion = version;
        b.State = BinStates.Accepted;
        b.AcceptedByRules = false;
        await store.SaveBinAsync(company, countId, b, ct);
        await Log(company, countId, who, $"Bin {b.BinId}: v{version} accepted", ct);
        return CountResult.Ok();
    }

    /// <summary>Accept the latest version of every counted or empty bin (recounts out stay out).</summary>
    public Task<CountResult> AcceptAllAsync(string company, string countId, Actor who, CancellationToken ct) =>
        Again(() => AcceptAllOnceAsync(company, countId, who, ct));

    private async Task<CountResult> AcceptAllOnceAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (!Editable(v.State)) return Closed(v);
        var picked = v.Bins.Where(b => b.State is BinStates.Counted or BinStates.Empty).ToList();
        await Each(picked, async (b, c) =>
        {
            b.AcceptedVersion = b.Latest!.Number;
            b.State = BinStates.Accepted;
            b.AcceptedByRules = false;
            await store.SaveBinAsync(company, countId, b, c);
        }, ct);
        if (picked.Count > 0) await Log(company, countId, who, $"Accepted {picked.Count} bins", ct);
        return CountResult.Ok(new { Accepted = picked.Count });
    }

    // ---------- journal ----------

    /// <summary>Table Storage calls of many bins at once, 32 at a time: one after another a 1000-bin count waits ~1000 round trips.</summary>
    public static Task Each<T>(IEnumerable<T> items, Func<T, CancellationToken, ValueTask> work, CancellationToken ct) =>
        Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct }, work);

    private Func<CountBin, BinVersion, IReadOnlyList<CountLine>> LinesOf(string company, string countId, CancellationToken ct) =>
        (b, v) => store.GetLinesAsync(company, countId, b.BinId, v.Number, ct).GetAwaiter().GetResult();

    /// <summary>The accepted lines of every bin, read together (a 1000-bin count is 1000 reads, not one after another).</summary>
    private async Task<Func<CountBin, BinVersion, IReadOnlyList<CountLine>>> AcceptedLinesAsync(string company, string countId, IEnumerable<CountBin> bins, CancellationToken ct)
    {
        var want = bins.Where(b => !b.IsDeleted).Select(b => (b, v: b.Accepted ?? (b.State == BinStates.Accepted ? b.Latest : null)))
            .Where(x => x.v is { Empty: false }).Select(x => (x.b.BinId, x.v!.Number)).Distinct().ToList();
        var got = new System.Collections.Concurrent.ConcurrentDictionary<(string, int), IReadOnlyList<CountLine>>();
        await Each(want, async (k, c) => got[k] = await store.GetLinesAsync(company, countId, k.BinId, k.Number, c), ct);
        return (b, v) => got.TryGetValue((b.BinId, v.Number), out var l) ? l : [];
    }

    /// <summary>
    /// What this count's journal holds: the accepted totals of its own bins per stock key. Other counts
    /// are not compared - each journal carries whatever its own count found (user, 3 Dec 2026).
    /// </summary>
    public async Task<(CountView? View, Dictionary<string, (CountLine Key, decimal Quantity, List<string> Bins)> Totals)> JournalTotalsAsync(
        string company, string countId, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return (null, []);
        return (v, CountRules.Totals(v.Bins, await AcceptedLinesAsync(company, countId, v.Bins, ct)));
    }

    /// <summary>Items this count shares with other open counts of the store, with any decisions made.</summary>
    public async Task<(CountView? View, List<Overlap> Overlaps, Dictionary<string, (CountLine Key, decimal Quantity, List<string> Bins)> Totals)> OverlapsAsync(
        string company, string countId, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return (null, [], []);
        var totals = CountRules.Totals(v.Bins, LinesOf(company, countId, ct));
        // Keys another count's journal already carries (decided there) are not this journal's.
        foreach (var d in v.Header.Overlaps.Where(d => d.Decision == "InOther")) totals.Remove(d.StockKey);
        var others = (await ListAsync(company, v.Header.Store, ct)).Where(o => o.Header.CountId != countId)
            .Select(o => (o, LinesOf(company, o.Header.CountId, ct)));
        var overlaps = CountRules.Overlaps(v.Header, totals, others)
            .Where(o => !v.Header.Overlaps.Any(d => d.Decision == "InOther" && d.StockKey == o.StockKey)).ToList();
        return (v, overlaps, totals);
    }

    public async Task<CountResult> DecideOverlapAsync(string company, string countId, string stockKey, string otherCountId, string decision, Actor who, CancellationToken ct)
    {
        if (decision is not ("Sum" or "This" or "Other")) return CountResult.No("BAD_DECISION", "Decision must be Sum, This or Other.");
        var (v, overlaps, _) = await OverlapsAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        var o = overlaps.FirstOrDefault(x => x.StockKey == stockKey && x.OtherCountId == otherCountId);
        if (o is null) return CountResult.No("NO_OVERLAP", "That item is not in another open count any more.");
        if (decision == "Other" && !o.OtherAccepted) return CountResult.No("OTHER_NOT_ACCEPTED", $"{otherCountId} isn't accepted yet, so its count can't be used.");
        return await UpdateHeader(company, countId, who, ct, (_, h) =>
        {
            h.Overlaps.RemoveAll(d => d.StockKey == stockKey && d.OtherCountId == otherCountId);
            h.Overlaps.Add(new OverlapDecision { StockKey = stockKey, OtherCountId = otherCountId, Decision = decision, DecidedBy = who.User, Decided = Now });
            return null;
        }, $"Item {o.ItemId} (also in {otherCountId}): {decision switch { "Sum" => "add together", "This" => "use this count", _ => "use " + otherCountId }}");
    }

    /// <summary>
    /// Create journal: every bin accepted, then this count's own totals go to D365FO - in parts of at
    /// most the company's journal size, several at once. What the portal's request can't write in
    /// <see cref="RequestBudget"/> the journal timer finishes; so does a part D365FO couldn't take.
    /// </summary>
    public async Task<CountResult> CreateJournalAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        var v = await ViewAsync(company, countId, ct);
        if (v is null) return NotFound(countId);
        if (v.Header.JournalId.Length > 0) return CountResult.Ok(new { JournalId = v.Header.JournalId, Journals = Math.Max(1, v.Header.Journals.Count), Lines = (int?)null });
        if (v.State is not (CountStates.Accepted or CountStates.JournalWaiting)) return CountResult.No("NOT_ACCEPTED", "Every bin must have an accepted version first.");
        if (!v.Header.JournalRequested || v.Header.JournalStopped || v.Header.JournalTries > 0)
        {
            var again = v.Header.JournalRequested;
            v.Header.JournalRequested = true;
            v.Header.JournalStopped = false;
            v.Header.JournalTries = 0;
            v.Header.JournalNextTry = null;
            await store.SaveCountAsync(v.Header, ct);
            await Log(company, countId, who, again ? "Write again asked" : "Create journal asked", ct);
        }
        return await WriteJournalAsync(company, countId, new Actor(who.User, who.Where), ct, RequestBudget);
    }

    /// <summary>How long the portal's Create journal writes parts before leaving the rest to the timer.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25), TimerBudget = TimeSpan.FromMinutes(20);

    /// <summary>Times the journal is written while D365FO refuses it; then it waits for Write again.</summary>
    public const int RefusedTries = 3;
    /// <summary>Between tries D365FO refused.</summary>
    public static readonly TimeSpan RefusedWait = TimeSpan.FromMinutes(5);
    /// <summary>Between tries D365FO could not be reached: further apart each time, then hourly - never stopped.</summary>
    public static readonly TimeSpan[] UnreachableWaits = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    /// <summary>Journal size and how many parts go to D365FO at once (Count setup; user, 4 Dec 2026: 500,000 items under an hour).</summary>
    public const int DefaultJournalLines = 5000, MinJournalLines = 100, MaxJournalLines = 50000, DefaultParallelParts = 4, MaxParallelParts = 16;
    private const string JournalSetting = "journals";

    public async Task<(int Lines, int Parallel, bool DifferencesOnly)> JournalSettingsAsync(string company, CancellationToken ct)
    {
        int lines = DefaultJournalLines, parallel = DefaultParallelParts;
        var differencesOnly = false;
        if (await store.GetSettingAsync(company, JournalSetting, ct) is { } json && System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject o)
        {
            if (o["lines"] is System.Text.Json.Nodes.JsonValue l && l.TryGetValue<int>(out var li) && li is >= MinJournalLines and <= MaxJournalLines) lines = li;
            if (o["parallel"] is System.Text.Json.Nodes.JsonValue q && q.TryGetValue<int>(out var pi) && pi is >= 1 and <= MaxParallelParts) parallel = pi;
            if (o["differencesOnly"] is System.Text.Json.Nodes.JsonValue d && d.TryGetValue<bool>(out var di)) differencesOnly = di;
        }
        return (lines, parallel, differencesOnly);
    }

    /// <summary>Saves the journal settings; differencesOnly (user, 4 Dec 2026): only stock counted differently from D365FO's on-hand gets a line.</summary>
    public async Task<string?> SaveJournalSettingsAsync(string company, int lines, int parallel, CancellationToken ct, bool differencesOnly = false)
    {
        if (lines is < MinJournalLines or > MaxJournalLines) return $"Lines per journal: {MinJournalLines:N0} to {MaxJournalLines:N0}.";
        if (parallel is < 1 or > MaxParallelParts) return $"Journals written at once: 1 to {MaxParallelParts}.";
        await store.SaveSettingAsync(company, JournalSetting, new System.Text.Json.Nodes.JsonObject { ["lines"] = lines, ["parallel"] = parallel, ["differencesOnly"] = differencesOnly }.ToJsonString(), ct);
        return null;
    }

    /// <summary>The journal's lines in a fixed order (item, location, dimensions), so a part always holds the same lines.</summary>
    private async Task<List<(CountLine Key, decimal Counted)>> JournalLinesAsync(CountHeader h, CancellationToken ct)
    {
        var (v, totals) = await JournalTotalsAsync(h.Company, h.CountId, ct);
        var lines = totals.Select(t => (t.Value.Key, t.Value.Quantity)).ToList();
        lines.AddRange(await NotFoundLinesAsync(h, v?.Bins, lines.Select(l => l.Key).ToList(), live: false, ct) ?? []);
        return lines.OrderBy(l => l.Key.ItemId.Trim(), StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Key.WMSLocationId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Key.StockKey, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Parts of <paramref name="size"/> lines, an item's lines never split over two: D365FO counts an item in one open
    /// counting journal at a time (its counting lock is per item, 4 Dec 2026), so a part may run over by one item's lines.
    /// </summary>
    public static List<List<(CountLine Key, decimal Counted)>> SplitByItem(List<(CountLine Key, decimal Counted)> lines, int size)
    {
        var parts = new List<List<(CountLine Key, decimal Counted)>>();
        List<(CountLine Key, decimal Counted)>? part = null;
        string? item = null;
        foreach (var l in lines)
        {
            var it = l.Key.ItemId.Trim().ToUpperInvariant();
            if (part is null || part.Count >= size && it != item) parts.Add(part = []);
            part.Add(l);
            item = it;
        }
        return parts;
    }

    /// <summary>Takes the count for writing or posting until <paramref name="until"/>; false when someone else has it.</summary>
    private async Task<CountHeader?> TakeAsync(string company, string countId, TimeSpan budget, CancellationToken ct)
    {
        var h = await store.GetCountAsync(company, StoreOf(countId), countId, ct);
        if (h is null || h.WorkingUntil is { } until && until > Now) return null;
        h.WorkingUntil = Now + budget + TimeSpan.FromMinutes(5);
        try { await store.SaveCountAsync(h, ct); }
        catch (ConcurrencyException) { return null; }
        return h;
    }

    /// <summary>Saves what writing or posting changed, and lets the count go - again on a fresh copy if the header changed meanwhile (Hold).</summary>
    private async Task ReleaseAsync(CountHeader h, Action<CountHeader> apply, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            apply(h);
            h.WorkingUntil = null;
            try { await store.SaveCountAsync(h, ct); return; }
            catch (ConcurrencyException) when (attempt < 4)
            {
                var fresh = await store.GetCountAsync(h.Company, StoreOf(h.CountId), h.CountId, ct);
                if (fresh is null) return;
                h = fresh;
            }
        }
    }

    private static string Progress(CountHeader h) =>
        $"{h.Journals.Count(p => p.JournalId.Length > 0)} of {h.Journals.Count} journals written";

    private async Task<CountResult> WriteJournalAsync(string company, string countId, Actor who, CancellationToken ct, TimeSpan budget)
    {
        var h = await TakeAsync(company, countId, budget, ct);
        if (h is null)
        {
            var busy = await store.GetCountAsync(company, StoreOf(countId), countId, ct);
            if (busy is null) return NotFound(countId);
            if (busy.JournalId.Length > 0) return CountResult.Ok(new { busy.JournalId, Journals = Math.Max(1, busy.Journals.Count), Lines = (int?)null });
            return CountResult.No("JOURNAL_WRITING", busy.Journals.Count > 1 ? $"The journals are being written: {Progress(busy)}." : "The journal is being written.");
        }
        var started = Now;
        // A wall-to-wall count's stock held in its bins' locations is read when the journals are planned, and kept:
        // a part must hold the same lines on every try.
        if (h.Type == CountTypes.WallToWall && (h.Journals.Count == 0 || h.JournalPartSize <= 0))
        {
            IReadOnlyList<string>? held;
            try { held = await HeldPairsAsync(h, (await store.GetBinsAsync(company, countId, ct)).ToList(), ct); }
            catch (InvalidOperationException e) { held = null; await ReleaseUnwrittenAsync(h, who, e.Message, refused: true, ct); return CountResult.No("JOURNAL_NOT_WRITTEN", e.Message); }
            if (held is null)
            {
                const string why = Unreachable + " The journal is sent again later.";
                await ReleaseUnwrittenAsync(h, who, why, refused: false, ct);
                return CountResult.No("JOURNAL_NOT_WRITTEN", why);
            }
            await store.SaveItemsAsync(company, countId, [HeldMarker, .. held], ct);
        }
        var lines = await JournalLinesAsync(h, ct);
        var (size, parallel, differencesOnly) = await JournalSettingsAsync(company, ct);
        if (h.Journals.Count == 0 || h.JournalPartSize <= 0)
        {
            h.JournalPartSize = size;
            h.JournalDifferencesOnly = differencesOnly;
            h.Journals = SplitByItem(lines, size).Select((c, i) => new JournalPart { Part = i + 1, Lines = c.Count }).ToList();
            if (h.Journals.Count == 0) h.Journals = [new JournalPart { Part = 1 }];
        }
        var parts = SplitByItem(lines, h.JournalPartSize);
        var deadline = started + budget;
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var refused = 0;
        var type = CountTypes.AutoPostType(h.Type);
        var many = h.Journals.Count > 1;
        await Parallel.ForEachAsync(h.Journals.Where(p => p.JournalId.Length == 0).ToList(),
            new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (p, c) =>
        {
            if (Now > deadline) return;
            var chunk = p.Part - 1 < parts.Count ? parts[p.Part - 1].ToList() : [];
            string journalId, error;
            var written = 0;
            try
            {
                // Blank journal id: D365FO finds the part's unposted journal by its reference if an earlier try made it.
                (journalId, error, written) = await d365.WriteJournalAsync(h.Resource, company, h.Store, "", many ? $"{countId}-{p.Part:000}" : countId, chunk, c, type, h.JournalDifferencesOnly);
            }
            catch (Exception e) when (e is UnavailableException or ThrottledException)
            {
                (journalId, error) = ("", Unreachable + " The journal is sent again later.");
            }
            p.Lines = chunk.Count;
            p.Error = error;
            if (journalId.Length > 0) { p.JournalId = journalId; p.Written = Now; p.JournalLines = written; }
            else
            {
                errors.Add(error);
                if (!error.StartsWith(Unreachable, StringComparison.Ordinal)) Interlocked.Increment(ref refused);
            }
        });
        var done = h.Journals.All(p => p.JournalId.Length > 0);
        var error = errors.FirstOrDefault() ?? "";
        var journals = h.Journals;
        // Only tries that failed count; a run that wrote parts and simply ran out of time is not a failure.
        var failed = error.Length > 0;
        var tries = failed ? h.JournalTries + 1 : 0;
        var stop = failed && refused > 0 && tries >= RefusedTries;
        DateTimeOffset? next = !failed || stop ? null
            : Now + (refused > 0 ? RefusedWait : UnreachableWaits[Math.Min(tries, UnreachableWaits.Length) - 1]);
        await ReleaseAsync(h, x =>
        {
            x.JournalTries = tries;
            x.JournalNextTry = next;
            x.JournalStopped = stop;
            x.Journals = journals;
            x.JournalPartSize = h.JournalPartSize;
            x.JournalDifferencesOnly = h.JournalDifferencesOnly;
            x.JournalRequested = true;
            x.JournalError = done ? "" : error;
            if (done) x.JournalId = journals[0].JournalId;
        }, ct);
        if (error.Length > 0) logger.LogWarning("{Event} count {Company}/{CountId}: journal not written: {Error}", AlertEvents.PostingFailed, company, countId, error);
        if (stop) await Log(company, countId, who, $"Journal writing stopped after {tries} tries D365FO refused; fix the problem in D365FO, then Write again", ct);
        var took = (Now - started).TotalSeconds;
        await Log(company, countId, who, many
            ? $"{Progress(h)} ({lines.Count:N0} lines, {h.JournalPartSize:N0} per journal, {took:0} s){(error.Length > 0 ? $"; not written: {error}" : "")}"
            : done ? $"Journal {journals[0].JournalId} written to D365FO ({lines.Count} lines)" : $"Journal not written: {error}", ct);
        if (done) return CountResult.Ok(new { JournalId = journals[0].JournalId, Journals = journals.Count, Lines = (int?)lines.Count });
        return error.Length > 0 && !many
            ? CountResult.No("JOURNAL_NOT_WRITTEN", error)
            : CountResult.No("JOURNAL_WRITING", $"{Progress(h)}; the rest are written in the background.{(error.Length > 0 ? " " + error : "")}");
    }

    /// <summary>A journal write that stopped before any part was sent: the next try is set as for a part that failed.</summary>
    private async Task ReleaseUnwrittenAsync(CountHeader h, Actor who, string error, bool refused, CancellationToken ct)
    {
        var tries = h.JournalTries + 1;
        var stop = refused && tries >= RefusedTries;
        DateTimeOffset? next = stop ? null : Now + (refused ? RefusedWait : UnreachableWaits[Math.Min(tries, UnreachableWaits.Length) - 1]);
        await ReleaseAsync(h, x =>
        {
            x.JournalTries = tries;
            x.JournalNextTry = next;
            x.JournalStopped = stop;
            x.JournalRequested = true;
            x.JournalError = error;
        }, ct);
        logger.LogWarning("{Event} count {Company}/{CountId}: journal not written: {Error}", AlertEvents.PostingFailed, h.Company, h.CountId, error);
        await Log(h.Company, h.CountId, who, $"Journal not written: {error}", ct);
    }

    /// <summary>First entry of a wall-to-wall count's kept list: the rest are "LOCATION\tITEM", D365FO's stock in the bins' locations.</summary>
    public const string HeldMarker = "~HELD";

    /// <summary>The live bins' locations, in order.</summary>
    private static List<string> BinLocations(IEnumerable<CountBin>? bins) =>
        (bins ?? []).Where(b => b.State != BinStates.Deleted && b.Location.Trim().Length > 0)
            .Select(b => b.Location.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// "LOCATION\tITEM" of every item D365FO holds in a location of the count's live bins; null when D365FO can't be
    /// reached. One getLocationItems call per location (about 0.5 s for a 7,000-item location on the dev VM), one at a time.
    /// </summary>
    private async Task<IReadOnlyList<string>?> HeldPairsAsync(CountHeader h, IReadOnlyList<CountBin> bins, CancellationToken ct)
    {
        var locations = BinLocations(bins);
        var found = new IReadOnlyList<string>?[locations.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, locations.Count), new ParallelOptions { MaxDegreeOfParallelism = HeldReadsAtOnce, CancellationToken = ct },
            async (i, c) => found[i] = await d365.LocationItemsAsync(h.Resource, h.Company, h.Store, locations[i], c));
        if (found.Any(f => f is null)) return null;
        return locations.SelectMany((location, i) => found[i]!.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{location}	{x}")).ToList();
    }

    // One location at a time (user, 7 Dec 2026: "make sure we dont stress d365fo"): an indexed read each, never in parallel.
    private const int HeldReadsAtOnce = 1;
    /// <summary>The portal's journal page before the journal is planned: D365FO's list kept 10 minutes per count and set of locations.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<string> Pairs)> HeldSeen = new();
    private static readonly TimeSpan HeldSeenFor = TimeSpan.FromMinutes(10);

    private async Task<IReadOnlyList<string>?> HeldPairsSeenAsync(CountHeader h, IReadOnlyList<CountBin> bins, CancellationToken ct)
    {
        var key = $"{h.Resource}|{h.Company}|{h.CountId}|{string.Join(",", BinLocations(bins))}";
        if (HeldSeen.TryGetValue(key, out var seen) && DateTimeOffset.UtcNow - seen.At < HeldSeenFor) return seen.Pairs;
        var pairs = await HeldPairsAsync(h, bins, ct);
        if (pairs is null) return null;
        foreach (var old in HeldSeen.Where(e => DateTimeOffset.UtcNow - e.Value.At >= HeldSeenFor).Select(e => e.Key).ToList()) HeldSeen.TryRemove(old, out _);
        HeldSeen[key] = (DateTimeOffset.UtcNow, pairs);
        return pairs;
    }

    /// <summary>
    /// The journal's lines of 0 for stock nobody found. A cycle count: its items (ZeroLines). A wall-to-wall count
    /// whose bins are in locations (user, 7 Dec 2026): every item D365FO holds in one of those locations that no
    /// bin found there - the list kept when the journal was planned or, before that and with <paramref name="live"/>,
    /// read from D365FO now. Null when it had to be read and D365FO could not be reached.
    /// </summary>
    public async Task<List<(CountLine Key, decimal Counted)>?> NotFoundLinesAsync(CountHeader h, IReadOnlyList<CountBin>? bins, IReadOnlyList<CountLine> counted,
        bool live, CancellationToken ct)
    {
        if (h.Type == CountTypes.Cycle) return ZeroLines(h, await store.GetItemsAsync(h.Company, h.CountId, ct), counted, bins).ToList();
        if (h.Type != CountTypes.WallToWall || BinLocations(bins).Count == 0) return [];
        var kept = await store.GetItemsAsync(h.Company, h.CountId, ct);
        IReadOnlyList<string>? pairs = kept.Count > 0 && kept[0] == HeldMarker ? kept.Skip(1).ToList() : live ? await HeldPairsSeenAsync(h, bins!, ct) : [];
        return pairs is null ? null : HeldZeroLines(pairs, counted, bins).ToList();
    }

    /// <summary>
    /// Of "LOCATION\tITEM" pairs, those in a location of a live bin whose item was not counted there on its own
    /// (no variant, batch or serial): a line of 0 on the item at that location - D365FO's writer spreads it over the
    /// item's stock records there, leaving batches counted on their own to their totals, as for a cycle count.
    /// </summary>
    public static IEnumerable<(CountLine Key, decimal Counted)> HeldZeroLines(IEnumerable<string> pairs, IEnumerable<CountLine> counted, IEnumerable<CountBin>? bins)
    {
        var places = BinLocations(bins).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var whole = counted.Where(k => k.ConfigId.Length == 0 && k.InventSizeId.Length == 0 && k.InventColorId.Length == 0 && k.InventStyleId.Length == 0
                && k.InventBatchId.Length == 0 && k.InventSerialId.Length == 0)
            .Select(k => $"{k.WMSLocationId.Trim()}\t{k.ItemId.Trim()}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs)
        {
            var tab = pair.IndexOf('\t');
            if (tab <= 0) continue;
            var (location, item) = (pair[..tab].Trim(), pair[(tab + 1)..].Trim());
            if (item.Length == 0 || !places.Contains(location) || whole.Contains($"{location}\t{item}") || !seen.Add($"{location}\t{item}")) continue;
            yield return (new CountLine { ItemId = item, WMSLocationId = location }, 0m);
        }
    }

    /// <summary>A cycle count's lines of its own items, and the item numbers left out; any other count's lines as they are.</summary>
    private async Task<(List<CountLine> Listed, List<string> LeftOut)> OnlyListedAsync(CountHeader h, IReadOnlyList<CountLine> lines, CancellationToken ct)
    {
        if (h.Type != CountTypes.Cycle) return (lines.ToList(), []);
        var items = (await store.GetItemsAsync(h.Company, h.CountId, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = lines.Where(l => items.Contains(l.ItemId.Trim())).ToList();
        return (listed, lines.Where(l => !items.Contains(l.ItemId.Trim())).Select(l => l.ItemId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// A cycle count's items nobody counted without a batch, serial or variant: one line of 0 on the
    /// item alone. D365FO's journal writer spreads a total without a batch over the item's stock records,
    /// leaving batches counted on their own to their totals - so what was not found is counted as 0
    /// (user, 1 Dec 2026).
    /// Where: when the count's bins are in locations (user, 7 Dec 2026: every location is given bins when
    /// the count is made), in each location of its live bins - an item not found in a location is 0 there,
    /// and a location no bin covers is left as D365FO has it. Bins without a location (counts made before):
    /// at the count's location, blank = the whole store.
    /// </summary>
    public static IEnumerable<(CountLine Key, decimal Counted)> ZeroLines(CountHeader h, IEnumerable<string> items, IEnumerable<CountLine> counted,
        IEnumerable<CountBin>? bins = null)
    {
        var located = (bins ?? []).Where(b => b.State != BinStates.Deleted && b.Location.Trim().Length > 0)
            .Select(b => b.Location.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var places = located.Count > 0 ? located : [h.Location.Trim()];
        var keys = counted.ToList();
        var list = items.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var location in places)
        {
            var whole = keys.Where(k => k.ConfigId.Length == 0 && k.InventSizeId.Length == 0 && k.InventColorId.Length == 0 && k.InventStyleId.Length == 0
                    && k.InventBatchId.Length == 0 && k.InventSerialId.Length == 0 && k.WMSLocationId.Trim().Equals(location, StringComparison.OrdinalIgnoreCase))
                .Select(k => k.ItemId.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in list.Where(i => !whole.Contains(i)))
                yield return (new CountLine { ItemId = id, WMSLocationId = location }, 0m);
        }
    }

    /// <summary>
    /// Post: every journal of the count not posted yet, one after another, for <see cref="RequestBudget"/>
    /// in the portal's request; the journal timer posts the rest (PostRequested).
    /// </summary>
    public async Task<CountResult> PostAsync(string company, string countId, Actor who, CancellationToken ct) =>
        await PostPartsAsync(company, countId, who, ct, RequestBudget, asked: true);

    /// <summary>
    /// The portal's Post now (user, 9 Dec 2026: "it locks the screen, which could make the user wait longer for large
    /// journals"): checks the count can be posted, marks it to post, and posts in the background - the journal timer
    /// (every minute) carries on if this run stops. The page shows each journal as it is posted, and an error if D365FO refuses.
    /// </summary>
    public async Task<CountResult> StartPostingAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        var peek = await store.GetCountAsync(company, StoreOf(countId), countId, ct);
        if (peek is null) return NotFound(countId);
        if (peek.JournalId.Length == 0) return CountResult.No("NO_JOURNAL", "There is no journal yet.");
        if (peek.Posted is not null) return CountResult.Ok(new { Started = false });
        if (peek.Hold) return CountResult.No("ON_HOLD", "The journal is on hold. Release it first.");
        if (await PostingAllowedAsync(peek, ct) is { } refused) return refused;
        var r = await UpdateHeader(company, countId, who, ct, (_, h) =>
        {
            if (h.Hold) return CountResult.No("ON_HOLD", "The journal is on hold. Release it first.");
            h.PostRequested = true;
            h.JournalError = "";
            return null;
        }, "Posting asked");
        if (!r.Success) return r;
        _ = Task.Run(async () =>
        {
            try { await PostPartsAsync(company, countId, who, CancellationToken.None, TimerBudget, asked: true); }
            catch (Exception e) { logger.LogWarning(e, "Posting {Company}/{CountId} in the background stopped; the journal timer carries on", company, countId); }
        }, CancellationToken.None);
        return CountResult.Ok(new { Started = true });
    }

    private async Task<CountResult> PostPartsAsync(string company, string countId, Actor who, CancellationToken ct, TimeSpan budget, bool asked)
    {
        var peek = await store.GetCountAsync(company, StoreOf(countId), countId, ct);
        if (peek is null) return NotFound(countId);
        if (peek.JournalId.Length == 0) return CountResult.No("NO_JOURNAL", "There is no journal yet.");
        if (peek.Posted is not null) return CountResult.Ok();
        if (peek.Hold) return CountResult.No("ON_HOLD", "The journal is on hold. Release it first.");
        // Posting control is D365FO's (user, 2 Dec 2026): Inventory hub parameters, Allow posting per count type.
        if (await PostingAllowedAsync(peek, ct) is { } refused) return refused;
        var h = await TakeAsync(company, countId, budget, ct);
        if (h is null) return CountResult.No("JOURNAL_WRITING", "The journals are being written or posted. Try again in a minute.");
        if (h.Journals.Count == 0) h.Journals = [new JournalPart { Part = 1, JournalId = h.JournalId, Posted = h.Posted }];
        var deadline = Now + budget;
        var error = "";
        foreach (var p in h.Journals.Where(p => p.Posted is null && p.JournalId.Length > 0))
        {
            if (Now > deadline) break;
            try { error = await d365.PostAsync(h.Resource, company, p.JournalId, ct, CountTypes.AutoPostType(h.Type)); }
            catch (Exception e) when (e is UnavailableException or ThrottledException) { error = "D365FO could not be reached."; }
            if (error.Length > 0)
            {
                if (error.StartsWith(JournalNotFound, StringComparison.Ordinal)) p.Missing = true;
                logger.LogWarning("{Event} count {Company}/{CountId}: journal {JournalId} not posted: {Error}", AlertEvents.PostingFailed, company, countId, p.JournalId, error);
                await Log(company, countId, who, $"Posting {p.JournalId} failed: {error}", ct);
                break;
            }
            p.Posted = Now;
            await Log(company, countId, who, $"Journal {p.JournalId} posted", ct);
        }
        var journals = h.Journals;
        var all = journals.All(p => p.Posted is not null);
        await ReleaseAsync(h, x =>
        {
            x.Journals = journals;
            if (all) x.Posted = Now;
            x.PostRequested = !all && error.Length == 0 && (asked || x.PostRequested);
            // Shown on the journal page: Post now no longer waits for the answer (9 Dec 2026).
            if (error.Length > 0) x.JournalError = $"Not posted: {error}";
            else if (x.JournalError.StartsWith("Not posted: ", StringComparison.Ordinal)) x.JournalError = "";
        }, ct);
        if (error.Length > 0) return CountResult.No("POST_FAILED", error);
        if (all) await TellPosted(company, countId, ct);
        return all ? CountResult.Ok() : CountResult.No("POSTING", $"{journals.Count(p => p.Posted is not null)} of {journals.Count} journals posted; the rest are posted in the background.");
    }

    /// <summary>The start of a write error that is D365FO not answering, not refusing: retried without a limit.</summary>
    public const string Unreachable = "D365FO could not be reached.";

    /// <summary>D365FO's answer when a journal number is not a counting journal there (HSMobileOpsCountJournalService).</summary>
    public const string JournalNotFound = "JOURNAL_NOT_FOUND";

    /// <summary>
    /// Write again (user, 4 Dec 2026): the count's journals D365FO no longer has get new ones from the counted lines;
    /// journals still there or posted are kept. Nothing is posted here.
    /// </summary>
    public async Task<CountResult> RewriteMissingAsync(string company, string countId, Actor who, CancellationToken ct)
    {
        var h = await TakeAsync(company, countId, TimeSpan.FromMinutes(1), ct);
        if (h is null)
            return await store.GetCountAsync(company, StoreOf(countId), countId, ct) is null ? NotFound(countId)
                : CountResult.No("JOURNAL_WRITING", "The journals are being written or posted. Try again in a minute.");
        var missing = h.Journals.Where(p => p.Missing && p.Posted is null).ToList();
        if (h.Posted is not null || h.Cancelled || missing.Count == 0)
        {
            await ReleaseAsync(h, _ => { }, ct);
            return CountResult.No("NOTHING_MISSING", "D365FO has every journal of this count.");
        }
        var ids = string.Join(", ", missing.Select(p => p.JournalId));
        var legacy = h.JournalPartSize <= 0;
        await ReleaseAsync(h, x =>
        {
            if (legacy) x.Journals = [];   // a count written before parts: split again with today's settings
            else foreach (var p in x.Journals.Where(p => p.Missing && p.Posted is null))
                { p.JournalId = ""; p.Written = null; p.JournalLines = null; p.Error = ""; p.Missing = false; }
            x.JournalId = "";
            x.JournalError = "";
            x.JournalRequested = true;
            x.PostRequested = false;
        }, ct);
        await Log(company, countId, who, $"Write again asked: {ids} not in D365FO", ct);
        return await WriteJournalAsync(company, countId, new Actor(who.User, who.Where), ct, RequestBudget);
    }

    public Task<CountResult> HoldAsync(string company, string countId, bool hold, Actor who, CancellationToken ct) =>
        UpdateHeader(company, countId, who, ct, (_, h) => { h.Hold = hold; return null; }, hold ? "Journal held: auto-post skips it" : "Journal released");

    // ---------- timers ----------

    /// <summary>Every few minutes: send journals still waiting; notice journals posted in D365FO.</summary>
    /// <summary>A bin opened and left untouched this long is freed by the sweep (the handheld closed, crashed or was offline when the worker left).</summary>
    public static readonly TimeSpan IdleClaim = TimeSpan.FromMinutes(60);

    /// <summary>Copies the company's older log lines into the company log index (the portal's Count log), for at most <paramref name="budget"/>.</summary>
    public Task<bool> IndexLogAsync(string company, TimeSpan budget, CancellationToken ct) => store.IndexCompanyLogAsync(company, budget, ct);

    public async Task<int> SweepAsync(string company, CancellationToken ct)
    {
        var done = 0;
        var timer = new Actor("Middleware", "Middleware");
        foreach (var v in (await ListAsync(company, null, ct)).Where(v => Editable(v.State)))
        {
            foreach (var b in v.Bins.Where(b => !b.IsDeleted && b.ClaimId.Length > 0 && b.ProgressAt is null && b.ProgressLines == 0
                && b.ClaimedAt is { } at && Now - at >= IdleClaim))
            {
                var holder = b.ClaimedBy;
                Unclaim(b);
                try { await store.SaveBinAsync(company, v.Header.CountId, b, ct); }
                catch (ConcurrencyException) { continue; } // the worker is using it right now
                await Log(company, v.Header.CountId, timer, $"Bin {b.BinId} released from {holder}: opened {IdleClaim.TotalMinutes:0} minutes ago and nothing counted", ct);
                done++;
            }
        }
        // Journals posted in D365FO itself: each count's parts not posted yet.
        foreach (var g in (await store.ListCountsAsync(company, null, ct)).Where(h => h.JournalId.Length > 0 && h.Posted is null && !h.Cancelled).GroupBy(h => h.Resource))
        {
            var ids = g.SelectMany(h => h.Journals.Count == 0 ? [h.JournalId] : h.Journals.Where(p => p.Posted is null).Select(p => p.JournalId)).Where(i => i.Length > 0).ToList();
            IReadOnlyList<JournalStatus> status;
            try { status = await d365.StatusAsync(g.Key, company, ids, ct); }
            catch (Exception e) when (e is UnavailableException or ThrottledException) { continue; }
            var posted = status.Where(s => s.Posted).ToDictionary(s => s.JournalId, s => s.PostedAt ?? Now);
            // Journals D365FO answered for and does not have: deleted there (user, 4 Dec 2026).
            var gone = status.Where(s => !s.Exists).Select(s => s.JournalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var there = status.Where(s => s.Exists).Select(s => s.JournalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var h in g)
            {
                if (h.Journals.Count == 0) h.Journals = [new JournalPart { Part = 1, JournalId = h.JournalId }];
                var lost = h.Journals.Where(p => p.Posted is null && !p.Missing && gone.Contains(p.JournalId)).ToList();
                var back = h.Journals.Where(p => p.Missing && there.Contains(p.JournalId)).ToList();
                foreach (var p in lost) p.Missing = true;
                foreach (var p in back) p.Missing = false;
                var seen = h.Journals.Where(p => p.Posted is null && posted.ContainsKey(p.JournalId)).ToList();
                if (seen.Count == 0)
                {
                    if (lost.Count + back.Count == 0) continue;
                    try { await store.SaveCountAsync(h, ct); }
                    catch (ConcurrencyException) { continue; }
                    if (lost.Count > 0) await Log(company, h.CountId, timer, $"Not in D365FO any more: {string.Join(", ", lost.Select(p => p.JournalId))}", ct);
                    done++;
                    continue;
                }
                foreach (var p in seen) p.Posted = posted[p.JournalId];
                if (h.Journals.All(p => p.Posted is not null)) { h.Posted = h.Journals.Max(p => p.Posted); h.PostRequested = false; }
                try { await store.SaveCountAsync(h, ct); }
                catch (ConcurrencyException) { continue; } // seen again next time
                await Log(company, h.CountId, timer, seen.Count == 1 ? $"Journal {seen[0].JournalId} posted in D365FO" : $"{seen.Count} journals posted in D365FO", ct);
                if (h.Posted is not null) await TellPosted(company, h.CountId, ct);
                done++;
            }
        }
        return done;
    }

    /// <summary>
    /// Every minute (journal timer): journals still to write - a large count's remaining parts, or
    /// ones D365FO couldn't take - and posting asked for but not finished.
    /// </summary>
    public async Task<int> JournalWorkAsync(string company, CancellationToken ct)
    {
        var done = 0;
        var timer = new Actor("Middleware", "Journal timer");
        foreach (var h in await store.ListCountsAsync(company, null, ct))
        {
            if (h.Cancelled || h.WorkingUntil is { } until && until > Now) continue;
            if (h.JournalRequested && h.JournalId.Length == 0)
            {
                if (h.JournalStopped || h.JournalNextTry is { } next && next > Now) continue;
                if ((await WriteJournalAsync(company, h.CountId, timer, ct, TimerBudget)).Success) done++;
            }
            else if (h.PostRequested && h.Posted is null && !h.Hold) { if ((await PostPartsAsync(company, h.CountId, timer, ct, TimerBudget, asked: false)).Success) done++; }
        }
        return done;
    }

    // ---------- D365FO's Inventory hub parameters (journal name, Allow posting per count type) ----------

    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<CountParameter> Rows)> _parameters = [];

    /// <summary>
    /// The company's count parameters from D365FO, kept 5 minutes (fresh: asked again - the portal's
    /// Count setup "Read again"). Null when D365FO can't be asked and nothing was read before.
    /// </summary>
    public async Task<IReadOnlyList<CountParameter>?> ParametersAsync(string resource, string company, CancellationToken ct, bool fresh = false)
    {
        var key = (resource + "|" + company).ToUpperInvariant();
        lock (_parameters)
            if (!fresh && _parameters.TryGetValue(key, out var hit) && Now - hit.At < TimeSpan.FromMinutes(5)) return hit.Rows;
        var rows = await d365.ParametersAsync(resource, company, ct);
        lock (_parameters)
        {
            if (rows is not null) _parameters[key] = (Now, rows);
            else if (_parameters.TryGetValue(key, out var old)) return old.Rows;
        }
        return rows;
    }

    /// <summary>The count's type in D365FO's parameters (blind counts made before use the hazard row).</summary>
    public async Task<CountParameter?> ParameterForAsync(CountHeader h, CancellationToken ct) =>
        Pick(await ParametersAsync(h.Resource, h.Company, ct), h);

    /// <summary>
    /// The count's parameter row, waiting at most <paramref name="wait"/> for D365FO (user, 4 Dec 2026: a journal page
    /// stayed loading while D365FO did not answer). Past it, the last rows read, else null ("could not be read").
    /// </summary>
    public async Task<(CountParameter? Row, bool Reached)> ParameterForAsync(CountHeader h, TimeSpan wait, CancellationToken ct)
    {
        var read = ParametersAsync(h.Resource, h.Company, ct);
        if (await Task.WhenAny(read, Task.Delay(wait, ct)) == read) { var rows = await read; return (Pick(rows, h), rows is not null); }
        _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        var key = (h.Resource + "|" + h.Company).ToUpperInvariant();
        lock (_parameters) return _parameters.TryGetValue(key, out var old) ? (Pick(old.Rows, h), true) : (null, false);
    }

    private static CountParameter? Pick(IReadOnlyList<CountParameter>? rows, CountHeader h) =>
        rows?.FirstOrDefault(p => p.CountType.Equals(CountTypes.AutoPostType(h.Type), StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when D365FO allows posting this count's journals; otherwise the refusal.</summary>
    private async Task<CountResult?> PostingAllowedAsync(CountHeader h, CancellationToken ct)
    {
        var p = await ParameterForAsync(h, ct);
        if (p is null) return CountResult.No("D365_UNAVAILABLE", "D365FO's Inventory hub parameters could not be read. Try again.");
        return p.AllowPosting ? null : CountResult.No("POSTING_NOT_ALLOWED",
            $"Posting {TypeText(h.Type)} journals from the portal is off in D365FO (Inventory hub parameters). Post {h.JournalId} in D365FO.");
    }

    public static string TypeText(string type) => CountTypes.AutoPostType(type) switch
    {
        CountTypes.WallToWall => "wall to wall", CountTypes.Cycle => "cycle", _ => "hazard",
    };

    // ---------- helpers ----------

    private static bool Editable(string state) => state is CountStates.Draft or CountStates.Counting or CountStates.Recounts or CountStates.Review or CountStates.Accepted;
    private static CountResult NotFound(string countId) => CountResult.No("NO_COUNT", $"Count {countId} was not found.");
    private static CountResult Closed(CountView v) => CountResult.No("COUNT_CLOSED", $"{v.Header.CountId} can't be changed any more ({v.State}).");

    private async Task<CountResult> UpdateHeader(string company, string countId, Actor who, CancellationToken ct,
        Func<CountView, CountHeader, CountResult?> change, string what)
    {
        for (var attempt = 0; ; attempt++)
        {
            var v = await ViewAsync(company, countId, ct);
            if (v is null) return NotFound(countId);
            var refused = change(v, v.Header);
            if (refused is not null) return refused;
            try
            {
                await store.SaveCountAsync(v.Header, ct);
            }
            catch (ConcurrencyException) when (attempt < 4)
            {
                continue;
            }
            await Log(company, countId, who, what, ct);
            logger.LogInformation("{Count}: {What} by {User}", countId, what, who.User);
            return CountResult.Ok();
        }
    }
}
