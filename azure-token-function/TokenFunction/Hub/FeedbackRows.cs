// Feedback with an index (performance test 6 Dec 2026: with 2 million feedback rows the portal's Feedback page read
// every row and timed out after 4 minutes, and the menu badge read them all again on every refresh).
//
// The feedback table stays the master. Every save or delete through this class also keeps:
//   - index rows (HsmoFeedbackIndex), a copy of the feedback under keys that sort the way the pages read them:
//       S|company|status  newest first   the portal's lists, one status at a time
//       U|USER            newest first   the app's "my feedback"
//       T|company         oldest first   the cleanup of old feedback
//     (company "~" = feedback sent without a company, which every company sees);
//   - tallies (HsmoFeedbackTallies): how many feedback rows each company has per status, type and store, for the
//     page's filter counts, its page count and the badge, without reading the rows.
// Feedback saved before the index existed is indexed once in the background (Backfill), a slice at a time; a slice is
// claimed first (the progress row, by ETag), so two servers never index the same rows twice.
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Hub;

/// <summary>A tally (N), or the backfill's progress: the last feedback row key indexed (Last), rows read (N), Done.</summary>
public sealed class FeedbackTally
{
    public int N { get; set; }
    public string Last { get; set; } = "";
    public bool Done { get; set; }
}

public sealed class FeedbackRows(IRows<HubFeedback> main, IRows<HubFeedback> index, IRows<FeedbackTally> tallies, bool ready = false) : IRows<HubFeedback>
{
    private const string ProgressPk = "M", ProgressRk = "progress";
    public const string NoCompany = "~";
    public static readonly string[] Statuses = ["New", "InProgress", "Done", "WontDo"];

    private volatile bool _ready = ready;
    private readonly object _gate = new();
    private Task? _backfill;

    public IRows<HubFeedback> Index => index;
    public IRows<FeedbackTally> Tallies => tallies;

    private static string Co(string company) => company.Length == 0 ? NoCompany : company;
    private static string Newest(DateTimeOffset t) => (DateTimeOffset.MaxValue.UtcTicks - t.UtcTicks).ToString("D19");
    private static string Oldest(DateTimeOffset t) => t.UtcTicks.ToString("D19");
    public static string StatusPk(string company, string status) => $"S|{Co(company)}|{status}";
    public static string UserPk(string user) => $"U|{user.ToUpperInvariant()}";
    public static string AgePk(string company) => $"T|{Co(company)}";

    private static List<(string Pk, string Rk)> Keys(HubFeedback f) =>
    [
        (StatusPk(f.Company, f.Status), $"{Newest(f.SubmittedUtc)}|{f.FeedbackId}"),
        (UserPk(f.UserName), $"{Newest(f.SubmittedUtc)}|{f.FeedbackId}"),
        (AgePk(f.Company), $"{Oldest(f.SubmittedUtc)}|{f.FeedbackId}"),
    ];

    private static (string Pk, string Rk) TallyKey(HubFeedback f) => (Co(f.Company), $"{f.Status}|{f.FeedbackType}|{f.WarehouseId}");

    // ---------- the master table, with the index kept up ----------

    public Task<Row<HubFeedback>?> GetAsync(string pk, string rk, CancellationToken ct) => main.GetAsync(pk, rk, ct);
    public Task<IReadOnlyList<Row<HubFeedback>>> ListAsync(string? pk, CancellationToken ct, string? column = null, string? equals = null) => main.ListAsync(pk, ct, column, equals);
    public Task<IReadOnlyList<Row<HubFeedback>>> PageAsync(string pk, string? afterRk, int take, CancellationToken ct) => main.PageAsync(pk, afterRk, take, ct);
    public int CompareKeys(string a, string b) => main.CompareKeys(a, b);

    public async Task<string> SaveAsync(string pk, string rk, HubFeedback value, CancellationToken ct, string? etag = null)
    {
        var old = etag == "" ? null : (await main.GetAsync(pk, rk, ct))?.Value;
        var tag = await main.SaveAsync(pk, rk, value, ct, etag);
        if (await CoveredAsync(rk, ct)) await ReindexAsync(old, value, ct);
        return tag;
    }

    public async Task DeleteAsync(string pk, string rk, CancellationToken ct)
    {
        var old = (await main.GetAsync(pk, rk, ct))?.Value;
        await main.DeleteAsync(pk, rk, ct);
        if (old is not null && await CoveredAsync(rk, ct)) await ReindexAsync(old, null, ct);
    }

    private async Task ReindexAsync(HubFeedback? old, HubFeedback? now, CancellationToken ct)
    {
        var keep = now is null ? [] : Keys(now);
        if (old is not null)
            foreach (var k in Keys(old).Except(keep)) await index.DeleteAsync(k.Pk, k.Rk, ct);
        foreach (var k in keep) await index.SaveAsync(k.Pk, k.Rk, now!, ct);
        var before = old is null ? ((string, string)?)null : TallyKey(old);
        var after = now is null ? ((string, string)?)null : TallyKey(now);
        if (before == after) return;
        if (before is { } b) await AddAsync(b.Item1, b.Item2, -1, ct);
        if (after is { } a) await AddAsync(a.Item1, a.Item2, 1, ct);
    }

    private async Task AddAsync(string pk, string rk, int delta, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            var r = await tallies.GetAsync(pk, rk, ct);
            var t = r?.Value ?? new FeedbackTally();
            t.N = Math.Max(0, t.N + delta);
            try { await tallies.SaveAsync(pk, rk, t, ct, r?.ETag ?? ""); return; }
            catch (ConcurrencyException) when (i < 20) { }
        }
    }

    /// <summary>Whether a row is in the index's care: always once the backfill is done; before that, the rows it has passed.</summary>
    private async Task<bool> CoveredAsync(string rk, CancellationToken ct)
    {
        if (_ready) return true;
        var p = (await tallies.GetAsync(ProgressPk, ProgressRk, ct))?.Value;
        if (p?.Done == true) { _ready = true; return true; }
        return p is not null && p.Last.Length > 0 && main.CompareKeys(rk, p.Last) <= 0;
    }

    // ---------- the backfill ----------

    /// <summary>
    /// True when the index is complete; otherwise starts the backfill on this server (once) and waits for it up to wait.
    /// Read = feedback rows indexed so far.
    /// </summary>
    public async Task<(bool Ready, int Read)> ReadyAsync(TimeSpan wait, CancellationToken ct)
    {
        if (_ready) return (true, 0);
        Task run;
        lock (_gate) run = _backfill ??= Task.Run(async () =>
        {
            try { await BackfillAsync(CancellationToken.None); }
            finally { lock (_gate) _backfill = null; }
        }, CancellationToken.None);
        await Task.WhenAny(run, Task.Delay(wait, ct));
        if (_ready) return (true, 0);
        return (false, (await tallies.GetAsync(ProgressPk, ProgressRk, ct))?.Value.N ?? 0);
    }

    private async Task BackfillAsync(CancellationToken ct)
    {
        while (!_ready)
        {
            var p = await tallies.GetAsync(ProgressPk, ProgressRk, ct);
            if (p?.Value.Done == true) { _ready = true; return; }
            var slice = await main.PageAsync(HubStores.FeedbackPk, p is null || p.Value.Last.Length == 0 ? null : p.Value.Last, 500, ct);
            var next = new FeedbackTally { N = (p?.Value.N ?? 0) + slice.Count, Last = slice.Count > 0 ? slice[^1].Rk : p?.Value.Last ?? "", Done = slice.Count == 0 };
            try { await tallies.SaveAsync(ProgressPk, ProgressRk, next, ct, p?.ETag ?? ""); }
            catch (ConcurrencyException) { await Task.Delay(200, ct); continue; } // another server took this slice
            await Parallel.ForEachAsync(slice, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (r, c) =>
            {
                foreach (var k in Keys(r.Value)) await index.SaveAsync(k.Pk, k.Rk, r.Value, c);
            });
            foreach (var g in slice.GroupBy(r => TallyKey(r.Value)))
                await AddAsync(g.Key.Item1, g.Key.Item2, g.Count(), ct);
            if (next.Done) _ready = true;
        }
    }

    // ---------- reading ----------

    /// <summary>The tallies a company's portal users see: per status, type and store (feedback without a company included).</summary>
    public async Task<List<(string Status, string Type, string Warehouse, int N)>> TalliesAsync(string company, CancellationToken ct)
    {
        var list = new List<(string, string, string, int)>();
        foreach (var pk in company.Length == 0 ? [NoCompany] : new[] { company, NoCompany })
            foreach (var r in await tallies.ListAsync(pk, ct))
            {
                var parts = r.Rk.Split('|', 3);
                if (parts.Length == 3 && r.Value.N > 0) list.Add((parts[0], parts[1], parts[2], r.Value.N));
            }
        return list;
    }

    /// <summary>
    /// Newest first, the statuses' feedback of a company (and feedback without one) that keep says yes to, skipping skip
    /// of them and giving at most take. Reads the index a page at a time, only as far as needed.
    /// </summary>
    public async Task<List<HubFeedback>> NewestAsync(string company, IEnumerable<string> statuses, Func<HubFeedback, bool> keep, int skip, int take, CancellationToken ct)
    {
        var streams = statuses.SelectMany(s => (company.Length == 0 ? [NoCompany] : new[] { company, NoCompany }).Select(co => new Stream(index, StatusPk(co == NoCompany ? "" : co, s)))).ToList();
        var found = new List<HubFeedback>();
        while (found.Count < take)
        {
            Stream? first = null;
            foreach (var s in streams)
            {
                if (!await s.FillAsync(ct)) continue;
                if (first is null || string.CompareOrdinal(s.Head!.Rk, first.Head!.Rk) < 0) first = s;
            }
            if (first is null) break;
            var f = first.Take().Value;
            if (!keep(f)) continue;
            if (skip > 0) { skip--; continue; }
            found.Add(f);
        }
        return found;
    }

    /// <summary>A user's feedback, newest first.</summary>
    public async Task<List<HubFeedback>> OfUserAsync(string user, int take, CancellationToken ct) =>
        (await index.PageAsync(UserPk(user), null, take, ct)).Select(r => r.Value).ToList();

    /// <summary>A company's feedback (and feedback without one) sent before a time, oldest first.</summary>
    public async Task<List<HubFeedback>> OlderThanAsync(string company, DateTimeOffset before, CancellationToken ct)
    {
        var list = new List<HubFeedback>();
        foreach (var co in company.Length == 0 ? [""] : new[] { company, "" })
        {
            string? after = null;
            while (true)
            {
                var page = await index.PageAsync(AgePk(co), after, 500, ct);
                list.AddRange(page.Select(r => r.Value).TakeWhile(f => f.SubmittedUtc < before));
                if (page.Count < 500 || page[^1].Value.SubmittedUtc >= before) break;
                after = page[^1].Rk;
            }
        }
        return list;
    }

    /// <summary>One index partition read a page at a time, in key order.</summary>
    private sealed class Stream(IRows<HubFeedback> rows, string pk)
    {
        private readonly Queue<Row<HubFeedback>> _buffer = new();
        private string? _after;
        private bool _end;
        public Row<HubFeedback>? Head => _buffer.Count > 0 ? _buffer.Peek() : null;

        public async Task<bool> FillAsync(CancellationToken ct)
        {
            if (_buffer.Count > 0) return true;
            if (_end) return false;
            var page = await rows.PageAsync(pk, _after, 200, ct);
            foreach (var r in page) _buffer.Enqueue(r);
            if (page.Count < 200) _end = true;
            if (page.Count > 0) _after = page[^1].Rk;
            return _buffer.Count > 0;
        }

        public Row<HubFeedback> Take() => _buffer.Dequeue();
    }
}
