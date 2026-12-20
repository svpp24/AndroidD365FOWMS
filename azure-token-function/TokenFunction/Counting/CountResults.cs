using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Counting;

/// <summary>How the on-hand of a result row was read (counting plan phase 1).</summary>
public static class ResultMethods
{
    /// <summary>Read straight after the bin was sent: later sales are not in the difference.</summary>
    public const string AtCount = "AtCount";
    /// <summary>Read when the review was opened (D365FO not reached at the count): sales in between can look like a difference.</summary>
    public const string AtReview = "AtReview";
    /// <summary>Filled once from counts posted before results were kept: left out of the trend.</summary>
    public const string OldMethod = "OldMethod";
}

/// <summary>
/// One item at one location of a posted count (counting plan phase 1, 18 Dec 2026): what was counted first and in the
/// end, against D365FO's on-hand. No worker in it, so it cannot be used to rank people.
/// </summary>
public sealed class ItemResult
{
    public string Company { get; set; } = "";
    public string Store { get; set; } = "";
    public string CountId { get; set; } = "";
    /// <summary>The day the count's journals were all posted (UTC), yyyy-MM-dd.</summary>
    public string Day { get; set; } = "";
    public DateTimeOffset Posted { get; set; }
    public string ItemId { get; set; } = "";
    public string Category { get; set; } = "";
    public string Location { get; set; } = "";
    /// <summary>The first round's quantity (before any recount); equal to <see cref="Quantity"/> when there was none.</summary>
    public decimal FirstQuantity { get; set; }
    /// <summary>The quantity the journal set.</summary>
    public decimal Quantity { get; set; }
    public decimal? OnHand { get; set; }
    public decimal? UnitCost { get; set; }
    public string CountType { get; set; } = "";
    /// <summary>Why the item was counted: "Saved count", a suggestion's reason, or blank (picked by a person).</summary>
    public string Reason { get; set; } = "";
    /// <summary>The likely cause of a difference and how strong the match is (phase 2); blank until then.</summary>
    public string Cause { get; set; } = "";
    public string CauseStrength { get; set; } = "";
    /// <summary>What the supervisor gave as the reason for the difference (part C4), or "Within tolerance" from the count rules.</summary>
    public string DifferenceReason { get; set; } = "";
    /// <summary><see cref="ResultMethods"/>.</summary>
    public string Method { get; set; } = "";

    public decimal? Difference => OnHand is { } oh ? Quantity - oh : null;
}

/// <summary>
/// The results history: a row per item and location when a count's journals are all posted, kept
/// <see cref="Cleanup.CleanupSetup.CountResultDays"/> days (400 by default) so a year can be compared with the last.
/// Table HsmoCountResults: partition = company, row = day|store|count|item|location, so old rows come first.
/// </summary>
public sealed class CountResults(IRows<ItemResult> rows, CountService counts, ICountStore store, ILogger logger,
    IItemCatalog? catalog = null, Func<DateTimeOffset>? clock = null, CauseFinder? causes = null, CountReasons? reasons = null)
{
    public const string Table = "HsmoCountResults";
    private const string BackfillSetting = "results-backfill";
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    public static string Pk(string company) => company.Trim().ToUpperInvariant();

    public static string Rk(ItemResult r) =>
        string.Join("|", r.Day.Replace("-", ""), r.Store, r.CountId, r.ItemId, r.Location).ToUpperInvariant();

    /// <summary>The rows of a posted count; the same count again replaces its rows (posting seen twice keeps one set).</summary>
    public async Task<int> RecordAsync(CountHeader h, CancellationToken ct, string? method = null)
    {
        if (h.Posted is not { } posted || h.Cancelled) return 0;
        var (v, lines) = await counts.ResultLinesAsync(h, ct);
        if (v is null) return 0;
        var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (catalog is not null)
        {
            try
            {
                foreach (var i in await catalog.ItemsAsync(h.Resource, h.Company, h.Store, ct) ?? []) categories[i.ItemId.Trim()] = i.Category;
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Item categories for {Store} not read; results kept without them", h.Store); }
        }
        // The first round of each bin the journal used, read once per bin.
        var bins = v.Bins.Where(b => !b.IsDeleted).ToDictionary(b => b.BinId);
        var first = new Dictionary<string, decimal>();
        var usedBins = lines.SelectMany(l => l.Bins).Distinct().Where(bins.ContainsKey).ToList();
        foreach (var bin in usedBins)
        {
            var b = bins[bin];
            var v1 = b.Versions.FirstOrDefault(x => !x.Empty && x.Number == 1);
            if (v1 is null) continue;
            foreach (var l in await store.GetLinesAsync(h.Company, h.CountId, bin, v1.Number, ct))
                first[Place(l)] = first.GetValueOrDefault(Place(l)) + l.Quantity;
        }
        var reason = h.SavedCountId.Length > 0 ? "Saved count" : "";
        var day = posted.UtcDateTime.ToString("yyyy-MM-dd");
        var made = lines.GroupBy(l => Place(l.Key)).Select(g =>
        {
            var key = g.First().Key;
            var known = g.Where(l => l.Key.OnHand is not null).ToList();
            var atCount = g.SelectMany(l => l.Bins).Distinct().Where(bins.ContainsKey)
                .All(bin => (bins[bin].Accepted ?? bins[bin].Latest)?.OnHandAtCount == true) && g.Any(l => l.Bins.Count > 0);
            var quantity = g.Sum(l => l.Counted);
            return new ItemResult
            {
                Company = h.Company, Store = h.Store, CountId = h.CountId, Day = day, Posted = posted,
                ItemId = key.ItemId.Trim(), Location = key.WMSLocationId.Trim(),
                Category = categories.GetValueOrDefault(key.ItemId.Trim()) ?? "",
                Quantity = quantity,
                FirstQuantity = first.TryGetValue(g.Key, out var f) ? f : quantity,
                OnHand = known.Count == 0 ? null : known.Sum(l => l.Key.OnHand!.Value),
                UnitCost = g.Select(l => l.Key.UnitCost).FirstOrDefault(c => c is not null),
                CountType = h.Type, Reason = h.SuggestedReasons.GetValueOrDefault(key.ItemId.Trim().ToUpperInvariant()) ?? reason,
                Method = method ?? (atCount ? ResultMethods.AtCount : ResultMethods.AtReview),
            };
        }).ToList();
        // The likely cause of each difference, as the review would show it (phase 2); kept with the row for the graphs.
        if (causes is not null)
        {
            var asLines = made.Where(r => r.OnHand is not null)
                .Select(r => new CauseLine(Place(r.ItemId, r.Location), r.ItemId, r.ItemId.ToUpperInvariant(), r.Location, r.Quantity, r.OnHand!.Value)).ToList();
            try
            {
                var found = await causes.FindAsync(h, asLines, ct);
                foreach (var r in made)
                    if (found.TryGetValue(Place(r.ItemId, r.Location), out var c)) (r.Cause, r.CauseStrength) = (c.Name, c.Strength);
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Causes of {CountId} not kept with its results", h.CountId); }
        }
        if (reasons is not null)
        {
            try
            {
                var given = (await reasons.OfAsync(h.Company, h.CountId, ct)).Values.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.OrdinalIgnoreCase);
                var within = h.RuleDecisions.Where(d => d.Kind == CountService.Accepted && d.TakenBackBy.Length == 0).Select(d => Place(d.ItemId, d.Location)).ToHashSet();
                foreach (var r in made.Where(r => r.Difference is not (null or 0)))
                    r.DifferenceReason = given.GetValueOrDefault(r.ItemId) ?? (within.Contains(Place(r.ItemId, r.Location)) ? CountReasons.WithinTolerance : "");
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Reasons of {CountId} not kept with its results", h.CountId); }
        }
        var pk = Pk(h.Company);
        await Parallel.ForEachAsync(made, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (r, c) => await rows.SaveAsync(pk, Rk(r), r, c));
        return made.Count;
    }

    private static string Place(CountLine l) => Place(l.ItemId, l.WMSLocationId);
    private static string Place(string item, string location) => $"{item.Trim()}\t{location.Trim()}".ToUpperInvariant();

    /// <summary>
    /// Once per company: the posted counts still in the middleware, marked <see cref="ResultMethods.OldMethod"/> (their
    /// on-hand was read at review, so they stay out of the trend). Answers how many counts were filled; 0 once done.
    /// </summary>
    public async Task<int> BackfillOnceAsync(string company, CancellationToken ct)
    {
        if (await store.GetSettingAsync(company, BackfillSetting, ct) is not null) return 0;
        var done = 0;
        foreach (var v in await counts.ListAsync(company, null, ct))
        {
            if (v.Header.Posted is null || v.Header.Cancelled) continue;
            if ((await rows.PageAsync(Pk(company), Rk(new ItemResult { Day = v.Header.Posted.Value.UtcDateTime.ToString("yyyy-MM-dd"), Store = v.Header.Store, CountId = v.Header.CountId }), 1, ct))
                .Any(r => r.Value.CountId == v.Header.CountId)) continue; // kept when it was posted
            await RecordAsync(v.Header, ct, ResultMethods.OldMethod);
            done++;
        }
        await store.SaveSettingAsync(company, BackfillSetting, new System.Text.Json.Nodes.JsonObject { ["at"] = Now, ["counts"] = done }.ToJsonString(), ct);
        logger.LogInformation("Results history for {Company}: {Counts} posted count(s) filled in", company, done);
        return done;
    }

    /// <summary>Rows posted before <paramref name="days"/> days ago; 0 keeps them all. Answers how many were removed.</summary>
    public async Task<int> CleanAsync(string company, int days, CancellationToken ct)
    {
        if (days <= 0) return 0;
        var before = Now.AddDays(-days).UtcDateTime.ToString("yyyyMMdd");
        var pk = Pk(company);
        var removed = 0;
        while (true)
        {
            var page = await rows.PageAsync(pk, null, 500, ct);
            var old = page.Where(r => string.CompareOrdinal(r.Rk, before) < 0).ToList();
            if (old.Count == 0) return removed;
            await Parallel.ForEachAsync(old, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
                async (r, c) => await rows.DeleteAsync(pk, r.Rk, c));
            removed += old.Count;
            if (old.Count < page.Count) return removed;
        }
    }

    /// <summary>A company's rows from day <paramref name="from"/> to <paramref name="to"/> (yyyy-MM-dd, null: today), optionally one store's; oldest first.</summary>
    public async Task<List<ItemResult>> ListAsync(string company, string from, string? storeId, CancellationToken ct, string? to = null)
    {
        var last = to?.Replace("-", "");
        var list = new List<ItemResult>();
        var after = from.Replace("-", "");
        // Rows sort by day first, so the page starts at the day before (any row key of it sorts before "yyyyMMdd|").
        string? cursor = after.Length == 8 ? DayBefore(after) + "|~" : null;
        while (true)
        {
            var page = await rows.PageAsync(Pk(company), cursor, 1000, ct);
            var beyond = last is not null && page.Count > 0 && string.CompareOrdinal(page[^1].Rk[..Math.Min(8, page[^1].Rk.Length)], last) > 0;
            list.AddRange(page.Where(r => last is null || string.CompareOrdinal(r.Rk[..Math.Min(8, r.Rk.Length)], last) <= 0).Select(r => r.Value)
                .Where(r => storeId is null || r.Store.Equals(storeId, StringComparison.OrdinalIgnoreCase)));
            if (page.Count < 1000 || beyond) return list;
            cursor = page[^1].Rk;
        }
    }

    private static string DayBefore(string yyyymmdd) =>
        DateTime.ParseExact(yyyymmdd, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture).AddDays(-1).ToString("yyyyMMdd");
}
