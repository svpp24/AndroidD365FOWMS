// Saved counts (user, 18 Dec 2026; docs/suggested-counts-plan.md, part D): a count set up once - store, what to count,
// bins, counters - and used again by hand, every week or every month. A timer makes the due ones (Functions.savedCounts).
//
// Once per turn: the row is claimed (BusyUntil, saved with its ETag) before the count is made, and the count carries the
// saved count's ID and the turn, so a run that stopped half-way finds the count it had already made.
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

public static class Repeats
{
    public const string None = "", Weekly = "Weekly", Monthly = "Monthly";
}

/// <summary>Where a count came from: the saved count, its turn, and what was left out of it (for the count log).</summary>
public sealed record SavedFrom(string Id, string Name, string Turn, string Note);

public sealed class SavedCount
{
    public string Id { get; set; } = "";
    public string Company { get; set; } = "";
    /// <summary>Also the description of the counts it makes.</summary>
    public string Name { get; set; } = "";
    public string Store { get; set; } = "";
    public string Type { get; set; } = "";
    public string Location { get; set; } = "";
    public bool NoBins { get; set; }
    /// <summary>The bins; without bins: only who counts which location.</summary>
    public List<BinInput> Bins { get; set; } = [];
    public List<string> Items { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    /// <summary>Released at once; otherwise a draft (the default).</summary>
    public bool Release { get; set; }
    /// <summary>Due this many hours after it is made; 0: no due date.</summary>
    public int DueHours { get; set; }
    public string Repeat { get; set; } = Repeats.None;
    /// <summary>Weekly: 0 (Sunday) to 6. Monthly: 1 to 28.</summary>
    public int Day { get; set; }
    /// <summary>Minutes after midnight in <see cref="TimeZone"/>.</summary>
    public int At { get; set; }
    /// <summary>The store's time zone (IANA, e.g. Asia/Dubai).</summary>
    public string TimeZone { get; set; } = "";
    public bool Paused { get; set; }

    public DateTimeOffset Created { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset Updated { get; set; }
    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset? Next { get; set; }
    /// <summary>The turn could not be made for now: tried again then.</summary>
    public DateTimeOffset? RetryAt { get; set; }
    public DateTimeOffset? BusyUntil { get; set; }
    public string Turn { get; set; } = "";
    public string LastCountId { get; set; } = "";
    public DateTimeOffset? LastMade { get; set; }
    /// <summary>What there is to say about the last turn: skipped, left out, could not be made.</summary>
    public string Message { get; set; } = "";
    public DateTimeOffset? MessageAt { get; set; }
}

/// <param name="locations">A store's locations; null when they can't be read. No function at all: not checked.</param>
public sealed class SavedCounts(IRows<SavedCount> rows, CountService counts, UserDirectory users, Func<string> resource, ILogger logger,
    IItemCatalog? catalog = null, Func<string, string, CancellationToken, Task<IReadOnlyList<string>?>>? locations = null, Func<DateTimeOffset>? clock = null)
{
    public const string Table = "HsmoSavedCounts";
    public const int MaxName = 100, MaxDueHours = 24 * 60;
    public static readonly TimeSpan Claim = TimeSpan.FromMinutes(10), Retry = TimeSpan.FromMinutes(15);
    /// <summary>Who makes the count when its turn comes.</summary>
    public static readonly Actor Timer = new("Saved count", "Schedule");

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset Now => _clock();

    // ---------- reading and changing ----------

    public async Task<IReadOnlyList<SavedCount>> ListAsync(string company, CancellationToken ct) =>
        (await rows.ListAsync(company, ct)).Select(r => r.Value).OrderBy(s => s.Store, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<SavedCount?> GetAsync(string company, string id, CancellationToken ct) => (await rows.GetAsync(company, id, ct))?.Value;

    private static CountResult Gone => CountResult.No("NO_SAVED_COUNT", "This saved count was not found. It may have been deleted.");
    private static CountResult Changed => CountResult.No("BUSY", "This saved count is being used or changed right now. Try again in a minute.");

    /// <summary>Adds (id empty) or replaces the set-up of a saved count. Its schedule starts again only when the schedule was changed.</summary>
    public async Task<CountResult> SaveAsync(string company, string id, SavedCount form, Actor who, CancellationToken ct)
    {
        var old = id.Length == 0 ? null : await rows.GetAsync(company, id, ct);
        if (id.Length > 0 && old is null) return Gone;
        if (old is not null && old.Value.BusyUntil > Now) return Changed;
        if (await ProblemAsync(form, company, ct) is { } no) return no;
        var s = old?.Value ?? new SavedCount { Id = "SC-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant(), Company = company, Created = Now, CreatedBy = who.User };
        var sameTimes = old is not null && (s.Repeat, s.Day, s.At, s.TimeZone) == (form.Repeat, form.Day, form.At, form.TimeZone);
        (s.Name, s.Store, s.Type, s.Location, s.NoBins, s.Bins, s.Items, s.Categories) = (form.Name, form.Store, form.Type, form.Location, form.NoBins, form.Bins, form.Items, form.Categories);
        (s.Release, s.DueHours, s.Repeat, s.Day, s.At, s.TimeZone) = (form.Release, form.DueHours, form.Repeat, form.Day, form.At, form.TimeZone);
        (s.Updated, s.UpdatedBy) = (Now, who.User);
        if (!sameTimes) s.Next = s.Paused ? null : NextAfter(s, Now);
        // Changed, so what was wrong may be right now: a turn waiting to be tried again is tried at once.
        (s.RetryAt, s.Message, s.MessageAt) = (null, "", null);
        try { await rows.SaveAsync(company, s.Id, s, ct, old?.ETag ?? ""); }
        catch (ConcurrencyException) { return Changed; }
        return CountResult.Ok(new { s.Id });
    }

    /// <summary>Paused: no turns. Resumed: the next turn is the first one from now, none of the missed ones.</summary>
    public Task<CountResult> PauseAsync(string company, string id, bool paused, Actor who, CancellationToken ct) => ChangeAsync(company, id, s =>
    {
        if (s.Paused == paused) return;
        (s.Paused, s.Updated, s.UpdatedBy, s.RetryAt) = (paused, Now, who.User, null);
        s.Next = paused ? null : NextAfter(s, Now);
    }, ct);

    private async Task<CountResult> ChangeAsync(string company, string id, Action<SavedCount> change, CancellationToken ct)
    {
        if (await rows.GetAsync(company, id, ct) is not { } row) return Gone;
        if (row.Value.BusyUntil > Now) return Changed;
        change(row.Value);
        try { await rows.SaveAsync(company, id, row.Value, ct, row.ETag); }
        catch (ConcurrencyException) { return Changed; }
        return CountResult.Ok();
    }

    /// <summary>The counts it made stay.</summary>
    public async Task<CountResult> DeleteAsync(string company, string id, CancellationToken ct)
    {
        if (await rows.GetAsync(company, id, ct) is not { } row) return Gone;
        if (row.Value.BusyUntil > Now) return Changed;
        await rows.DeleteAsync(company, id, ct);
        return CountResult.Ok();
    }

    private async Task<CountResult?> ProblemAsync(SavedCount s, string company, CancellationToken ct)
    {
        if (s.Name.Length == 0) return CountResult.No("NO_NAME", "Give the saved count a name.");
        if (s.Name.Length > MaxName) return CountResult.No("BAD_NAME", $"The name can have at most {MaxName} characters.");
        if (!CountTypes.New.Contains(s.Type)) return CountResult.No("BAD_TYPE", "Count type must be Hazard, Wall to wall or Cycle count.");
        if (s.DueHours is < 0 or > MaxDueHours) return CountResult.No("BAD_DUE", $"Due must be within {MaxDueHours / 24} days of making the count.");
        if (s.Type == CountTypes.Cycle && s.Items.Count == 0 && s.Categories.Count == 0) return CountResult.No("NO_ITEMS", "Choose the items or categories this cycle count counts.");
        if (s.Items.Count > ItemPicks.MaxItems) return CountResult.No("TOO_MANY_ITEMS", $"A cycle count can have at most {ItemPicks.MaxItems:N0} items.");
        if (s.Repeat is not (Repeats.None or Repeats.Weekly or Repeats.Monthly)) return CountResult.No("BAD_REPEAT", "Repeat must be every week or every month.");
        if (s.Repeat.Length > 0)
        {
            if (s.Repeat == Repeats.Weekly ? s.Day is < 0 or > 6 : s.Day is < 1 or > 28) return CountResult.No("BAD_DAY", s.Repeat == Repeats.Weekly ? "Choose a day of the week." : "The day of the month must be 1 to 28.");
            if (s.At is < 0 or >= RunTimes.DayMinutes) return CountResult.No("BAD_TIME", "The time must be 00:00 to 23:59.");
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZone, out _)) return CountResult.No("BAD_TIME_ZONE", "Choose the store's time zone.");
        }
        if (!s.NoBins)
        {
            var add = CountRules.Add([], s.Bins);
            if (add.Errors.Count > 0) return CountResult.No("BAD_BINS", string.Join(" ", add.Errors.Take(5)));
            if (add.Added.Count == 0) return CountResult.No("NO_BINS", "Add at least one bin, or skip the bins.");
        }
        var p = await PrepareAsync(s, company, ct);
        return p.No ?? (p.Wrong.Count > 0 ? CountResult.No("NOT_POSSIBLE", string.Join(" ", p.Wrong)) : null);
    }

    // ---------- making the count ----------

    /// <summary>What the count is made of now. No: it can't be made (Again: try later). Wrong: something is gone, so it is a draft. LeftOut: said, not stopping the release.</summary>
    private sealed record Prepared(CountResult? No, bool Again, IReadOnlyList<BinInput> Bins, IReadOnlyList<string> Items, List<string> Wrong, List<string> LeftOut);

    private static string Names(IReadOnlyList<string> list) => string.Join(", ", list.Take(10)) + (list.Count > 10 ? $" and {list.Count - 10} more" : "");

    private async Task<Prepared> PrepareAsync(SavedCount s, string company, CancellationToken ct)
    {
        List<string> wrong = [], leftOut = [];
        Prepared No(string code, string message, bool again) => new(CountResult.No(code, message), again, [], [], wrong, leftOut);

        IReadOnlyList<string> items = [];
        if (s.Type == CountTypes.Cycle)
        {
            var all = catalog is null ? null : await catalog.ItemsAsync(resource(), company, s.Store, ct);
            if (all is null) return No("NO_ITEM_COPY", "The middleware has no copy of the items yet. Read them on the Data sync page first.", true);
            items = ItemPicks.Resolve(all, s.Items, s.Categories);
            var known = all.Select(i => i.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gone = s.Items.Where(i => !known.Contains(i)).ToList();
            if (gone.Count > 0) leftOut.Add($"Left out, not items of {s.Store} any more: {Names(gone)}.");
            var empty = s.Categories.Where(c => ItemPicks.Resolve(all, [], [c]).Count == 0).ToList();
            if (empty.Count > 0) leftOut.Add($"No items of {s.Store} in: {Names(empty)}.");
            if (items.Count == 0) return No("NO_ITEMS", $"{s.Store} has none of its items any more.", false);
        }

        var places = locations is null ? [] : await locations(company, s.Store, ct);
        if (places is null) return No("LOCATIONS_NOT_READ", $"The locations of {s.Store} could not be read.", true);
        var bins = s.Bins;
        if (s.NoBins)
        {
            var asked = s.Bins.Where(b => b.AssignedTo.Length > 0).GroupBy(b => b.Location.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().AssignedTo, StringComparer.OrdinalIgnoreCase);
            bins = CountRules.LocationUnits(places, s.Location, s.Store).Select(b => b with { AssignedTo = asked.GetValueOrDefault(b.Location, "") }).ToList();
            var gone = asked.Keys.Where(l => !bins.Any(b => b.Location.Equals(l, StringComparison.OrdinalIgnoreCase))).Select(l => l.Length == 0 ? s.Store : l).ToList();
            if (gone.Count > 0) wrong.Add($"Not counted as a location of {s.Store} any more: {Names(gone)}.");
        }
        if (!(s.NoBins && bins.All(b => b.Location.Length == 0)) && CountRules.LocationProblem(bins, places, s.Location) is { } where) wrong.Add(where);

        var who = bins.Select(b => b.AssignedTo).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (who.Count > 0)
        {
            var can = (await Counters.InStoreAsync(users, company, s.Store, ct)).Select(u => u.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var not = who.Where(u => !can.Contains(u)).ToList();
            if (not.Count > 0)
            {
                wrong.Add($"Can't count in {s.Store}: {Names(not)}.");
                bins = bins.Select(b => b.AssignedTo.Length > 0 && !can.Contains(b.AssignedTo) ? b with { AssignedTo = "" } : b).ToList();
            }
        }
        return new Prepared(null, false, bins, items, wrong, leftOut);
    }

    /// <summary>Not finished: a draft too, so drafts nobody released don't pile up. A deleted count is finished.</summary>
    public static bool StillOpen(CountView? v) => v is not null && (v.State == CountStates.Draft || CountRules.IsOpen(v.State));

    /// <summary>Use now, by hand. The schedule stays as it is.</summary>
    public Task<CountResult> UseAsync(string company, string id, Actor who, CancellationToken ct) => MakeAsync(company, id, false, who, ct);

    /// <summary>The timer: every saved count whose turn has come. How many counts were made.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        var made = 0;
        foreach (var r in (await rows.ListAsync(null, ct)).Where(r => Due(r.Value)))
        {
            try
            {
                var a = await MakeAsync(r.Pk, r.Rk, true, Timer, ct);
                if (a.Success) made++;
                else logger.LogInformation("saved count {Company} {Id}: {Code} {Message}", r.Pk, r.Rk, a.ErrorCode, a.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(e, "saved count {Company} {Id} failed", r.Pk, r.Rk);
            }
        }
        return made;
    }

    private bool Due(SavedCount s) => !s.Paused && s.Next <= Now && !(s.RetryAt > Now) && !(s.BusyUntil > Now);

    private async Task<CountResult> MakeAsync(string company, string id, bool scheduled, Actor who, CancellationToken ct)
    {
        if (await rows.GetAsync(company, id, ct) is not { } row) return Gone;
        var (s, etag) = (row.Value, row.ETag);
        if (s.BusyUntil > Now || scheduled && !Due(s)) return Changed;
        var turn = scheduled ? s.Next!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") : "now-" + Guid.NewGuid().ToString("N");

        async Task Keep() => etag = await rows.SaveAsync(company, id, s, ct, etag);
        // A turn missed while the middleware was down is made once: the next one is the first from now.
        void End(string message)
        {
            if (scheduled) s.Next = NextAfter(s, Now);
            (s.BusyUntil, s.Turn, s.RetryAt, s.Message, s.MessageAt) = (null, "", null, message, message.Length > 0 ? Now : null);
        }

        try
        {
            // A run that stopped half-way: the count it made, if it got that far.
            if (s.BusyUntil is not null && s.Turn.Length > 0)
            {
                var half = (await counts.ListAsync(company, s.Store, ct)).FirstOrDefault(v => v.Header.SavedCountId == id && v.Header.SavedTurn == s.Turn);
                if (half is not null)
                {
                    (s.LastCountId, s.LastMade) = (half.Header.CountId, half.Header.Created);
                    if (scheduled && s.Turn == turn)
                    {
                        End($"The middleware stopped while it was making {s.LastCountId}. Check that its bins are all there.");
                        await Keep();
                        return CountResult.Ok(new { CountId = s.LastCountId, Released = half.Header.Released, s.Message });
                    }
                }
            }

            if (s.LastCountId.Length > 0 && await counts.ViewAsync(company, s.LastCountId, ct) is { } last && StillOpen(last))
            {
                var open = $"{s.LastCountId}, the last count made from it, is still open.";
                if (scheduled) { End("Skipped: " + open); await Keep(); }
                return CountResult.No("LAST_OPEN", $"No new count: {open} Finish or cancel it first.", new { CountId = s.LastCountId });
            }

            (s.BusyUntil, s.Turn) = (Now + Claim, turn);
            await Keep();
        }
        catch (ConcurrencyException) { return Changed; }

        Prepared p;
        try { p = await PrepareAsync(s, company, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("saved count {Company} {Id} not prepared: {Error}", company, id, e.Message);
            p = new Prepared(CountResult.No("NOT_READY", "The middleware could not read what it needs."), true, [], [], [], []);
        }
        if (p.No is { } no) return await NotMade(no, p.Again);

        var release = s.Release && p.Wrong.Count == 0;
        var note = string.Join(" ", p.Wrong.Concat(p.LeftOut));
        if (s.Release && !release) note = "Made as a draft, not released. " + note;
        // An exception here leaves the claim: when it lapses, the next run looks for the count first.
        var r = await counts.CreateAsync(resource(), company, s.Store, s.Type, s.Location, s.Name, s.DueHours > 0 ? Now.AddHours(s.DueHours) : null, p.Bins, release, who, ct,
            cycleItems: p.Items, categories: s.Categories, noBins: s.NoBins, saved: new SavedFrom(id, s.Name, turn, note));
        if (!r.Success) return await NotMade(r, false);
        var countId = (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
        (s.LastCountId, s.LastMade) = (countId, Now);
        End(note);
        await Keep();
        return CountResult.Ok(new { CountId = countId, Released = release, Message = note });

        async Task<CountResult> NotMade(CountResult why, bool again)
        {
            if (!scheduled) (s.BusyUntil, s.Turn) = (null, "");
            else if (again) (s.BusyUntil, s.Turn, s.RetryAt, s.Message, s.MessageAt) = (null, "", Now + Retry, $"Not made yet: {why.Message} It is tried again every {Retry.TotalMinutes:0} minutes.", Now);
            else End("Not made: " + why.Message);
            await Keep();
            return why;
        }
    }

    // ---------- times ----------

    /// <summary>The first turn after a moment, in the store's own time; null when it does not repeat.</summary>
    public static DateTimeOffset? NextAfter(SavedCount s, DateTimeOffset after)
    {
        if (s.Repeat.Length == 0 || !TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZone, out var zone)) return null;
        var day = TimeZoneInfo.ConvertTime(after, zone).Date;
        for (var i = 0; i <= 62; i++, day = day.AddDays(1))
        {
            if (s.Repeat == Repeats.Weekly ? (int)day.DayOfWeek != s.Day : day.Day != s.Day) continue;
            var local = DateTime.SpecifyKind(day.AddMinutes(s.At), DateTimeKind.Unspecified);
            // The hour the clocks skip in spring: an hour later.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            var at = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
            if (at > after) return at;
        }
        return null;
    }
}

public static class Counters
{
    /// <summary>Who can count in a store: active, may sign in on handhelds, has the store and the count module.</summary>
    public static async Task<List<HubUser>> InStoreAsync(UserDirectory users, string company, string store, CancellationToken ct) =>
        (await users.ListAsync(company, ct)).Where(u => u.Active && u.AllowDeviceLogin && u.Warehouses.Contains(store, StringComparer.OrdinalIgnoreCase)
            && u.Modules.Any(m => m.Allowed && m.Module.Equals("INVENTORY_COUNT", StringComparison.OrdinalIgnoreCase))).OrderBy(u => u.UserId, StringComparer.OrdinalIgnoreCase).ToList();
}
