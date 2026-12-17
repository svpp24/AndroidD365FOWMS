// The middleware's own copies of D365FO's workers, warehouses, stores and locations (user, 3 Dec
// 2026: "it was supposed to hold a local copy ... sync and full sync, both on demand and periodic,
// each with its own time"). The portal and the handhelds are answered from the copy and never wait
// on D365FO; D365FO is read only by a sync.
//
//   Sync       reads D365FO and adds or updates what it answers; nothing is removed.
//   Full sync  reads D365FO and replaces the copy, so what D365FO no longer has leaves too.
//
// Periodic: each copy has its own schedule (default a sync every hour, a full sync every day; either
// can be switched off), kept in copies/{set}/{COMPANY}.schedule.json (Functions.cs, copySync, every
// 15 minutes runs what is due). On demand: the portal's Operations page, per copy. Each copy keeps its own times
// and its last error; a failed read keeps the copy as it was.
//
// Stored as one JSON file per copy and company in the hub container: copies/{set}/{COMPANY}.json
// (workers are not per company: copies/workers/ALL.json).
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Hub;

/// <summary>A copy's state as the portal shows it.</summary>
public sealed record CopyStatus(string Set, string Label, string Company, int Rows, string LastSyncUtc, string LastFullUtc,
    string NextSyncUtc, string NextFullUtc, string LastError, string LastErrorUtc, bool Running, CopySchedule Schedule);

/// <summary>
/// A copy's own schedule (user, 3 Dec 2026: "I should be able to configure sync for each"): a sync
/// every SyncMinutes, a full sync every FullHours; 0 switches that periodic run off (on demand still works).
/// </summary>
/// SyncAt / FullAt (9 Dec 2026): with every whole days, the time of day it runs, minutes after midnight UTC; null any time.
public sealed record CopySchedule(int SyncMinutes = 60, int FullHours = 24, int? SyncAt = null, int? FullAt = null)
{
    public const int MinSyncMinutes = 15, MaxSyncMinutes = 7 * 24 * 60, MaxFullHours = 30 * 24;
    public static readonly CopySchedule Default = new();

    /// <summary>Null when fine, else why not.</summary>
    public string? Problem() =>
        SyncMinutes != 0 && (SyncMinutes < MinSyncMinutes || SyncMinutes > MaxSyncMinutes) ? $"Sync every: 0 (off) or {MinSyncMinutes} to {MaxSyncMinutes} minutes."
        : FullHours < 0 || FullHours > MaxFullHours ? $"Full sync every: 0 (off) or 1 to {MaxFullHours} hours."
        : RunTimes.AtProblem("Sync every", TimeSpan.FromMinutes(SyncMinutes), SyncAt)
        ?? RunTimes.AtProblem("Full sync every", TimeSpan.FromHours(FullHours), FullAt);
}

public sealed class CopyFile<T>
{
    public string LastSyncUtc { get; set; } = "";
    public string LastFullUtc { get; set; } = "";
    public string LastError { get; set; } = "";
    public string LastErrorUtc { get; set; } = "";
    public List<T> Rows { get; set; } = [];
}

public sealed class D365Copies(D365Hub live, IBlobs blobs, Func<DateTimeOffset>? clock = null) : ID365Hub
{
    public const string Workers = "workers", Warehouses = "warehouses", Stores = "stores", Locations = "locations";
    public static readonly string[] Sets = [Workers, Warehouses, Stores, Locations];
    /// <summary>How long a copy read from storage is kept in memory before storage is read again (another instance may have synced).</summary>
    private static readonly TimeSpan MemoryAge = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (object File, DateTimeOffset At)> _memory = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public static string Label(string set) => set switch
    {
        Workers => "Workers",
        Warehouses => "Warehouses",
        Stores => "Store names",
        Locations => "Locations",
        _ => set,
    };

    private static string Key(string set, string company) => set == Workers ? "ALL" : company.Trim().ToUpperInvariant();
    private static string PathOf(string set, string key) => $"copies/{set}/{key}.json";
    private static string SchedulePath(string set, string key) => $"copies/{set}/{key}.schedule.json";

    public async Task<CopySchedule> ScheduleAsync(string set, string company, CancellationToken ct) =>
        await blobs.GetAsync(SchedulePath(set, Key(set, company)), ct) is { } b
            ? JsonSerializer.Deserialize<CopySchedule>(b.Data, Json) ?? CopySchedule.Default
            : CopySchedule.Default;

    /// <summary>Saves a copy's schedule; answers the problem when the values are out of range.</summary>
    public async Task<string?> SaveScheduleAsync(string set, string company, CopySchedule schedule, CancellationToken ct)
    {
        if (!Sets.Contains(set)) return "Unknown copy.";
        if (schedule.Problem() is { } problem) return problem;
        await blobs.PutAsync(SchedulePath(set, Key(set, company)), JsonSerializer.SerializeToUtf8Bytes(schedule, Json), "application/json", ct);
        return null;
    }
    private SemaphoreSlim Gate(string path) => _gates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
    private string Now => _clock().UtcDateTime.ToString("o");

    private static DateTimeOffset? Time(string s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------- storage ----------

    private async Task<CopyFile<T>?> LoadAsync<T>(string set, string key, CancellationToken ct, bool fresh = false)
    {
        var path = PathOf(set, key);
        if (!fresh && _memory.TryGetValue(path, out var m) && _clock() - m.At < MemoryAge) return (CopyFile<T>)m.File;
        var blob = await blobs.GetAsync(path, ct);
        if (blob is not { } b) return null;
        var file = JsonSerializer.Deserialize<CopyFile<T>>(b.Data, Json) ?? new CopyFile<T>();
        _memory[path] = (file, _clock());
        return file;
    }

    private async Task SaveAsync<T>(string set, string key, CopyFile<T> file, CancellationToken ct)
    {
        var path = PathOf(set, key);
        await blobs.PutAsync(path, JsonSerializer.SerializeToUtf8Bytes(file, Json), "application/json", ct);
        _memory[path] = (file, _clock());
    }

    /// <summary>The copy; the very first time (no copy yet) a full sync is run and waited for.</summary>
    private async Task<List<T>> RowsAsync<T>(string set, string company, CancellationToken ct)
    {
        var key = Key(set, company);
        var file = await LoadAsync<T>(set, key, ct);
        if (file is null || file.LastFullUtc.Length == 0 && file.LastSyncUtc.Length == 0)
        {
            await SyncAsync(set, company, full: true, ct);
            file = await LoadAsync<T>(set, key, ct);
        }
        return file?.Rows ?? [];
    }

    // ---------- sync ----------

    /// <summary>Syncs one copy now (full: replace, else add and update). A failure is kept as the copy's last error, the copy as it was.</summary>
    public async Task<CopyStatus> SyncAsync(string set, string company, bool full, CancellationToken ct) => set switch
    {
        Workers => await RunAsync(set, company, full, live.ReadWorkersAsync, w => w.PersonnelNumber, ct),
        Warehouses => await RunAsync(set, company, full, async t => (await live.ReadWarehousesAsync(company, t)).Values
            .OrderBy(w => w.Id, StringComparer.OrdinalIgnoreCase).ToList(), w => w.Id, ct),
        Stores => await RunAsync(set, company, full, async t =>
            await live.ReadStoreChoicesAsync(company, (await RowsAsync<Warehouse>(Warehouses, company, t)).ToDictionary(w => w.Id, StringComparer.OrdinalIgnoreCase), t),
            s => s.Id, ct),
        Locations => await RunAsync(set, company, full, t => live.ReadLocationsAsync(company, t), l => l.Warehouse + "|" + l.Location, ct),
        _ => throw new ArgumentException("unknown copy " + set),
    };

    private async Task<CopyStatus> RunAsync<T>(string set, string company, bool full, Func<CancellationToken, Task<List<T>>> read, Func<T, string> keyOf, CancellationToken ct)
    {
        var key = Key(set, company);
        var gate = Gate(PathOf(set, key));
        await gate.WaitAsync(ct);
        try
        {
            var file = await LoadAsync<T>(set, key, ct, fresh: true) ?? new CopyFile<T>();
            try
            {
                var rows = await read(ct);
                if (full)
                {
                    file.Rows = rows;
                    file.LastFullUtc = Now;
                }
                else
                {
                    var merged = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in file.Rows) merged[keyOf(r)] = r;
                    foreach (var r in rows) merged[keyOf(r)] = r;
                    file.Rows = merged.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => kv.Value).ToList();
                    file.LastSyncUtc = Now;
                }
                file.LastError = "";
                file.LastErrorUtc = "";
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                file.LastError = (full ? "Full sync" : "Sync") + " failed: " + e.Message;
                file.LastErrorUtc = Now;
            }
            await SaveAsync(set, key, file, ct);
            return Status(set, company, file, running: false, await ScheduleAsync(set, company, ct));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The periodic run: for workers and each company's copies, by each copy's schedule - a full sync when due, else a sync when due.</summary>
    public async Task<int> RunScheduleAsync(IEnumerable<string> companies, CancellationToken ct)
    {
        var done = 0;
        var list = companies.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
        foreach (var (set, company) in list.Take(1).Select(c => (Workers, c)).Concat(list.SelectMany(c => Sets.Where(s => s != Workers).Select(s => (s, c)))))
        {
            var status = await StatusOfAsync(set, company, ct);
            var now = _clock();
            var fullDue = Time(status.NextFullUtc) is { } nf && nf <= now;
            var syncDue = Time(status.NextSyncUtc) is { } ns && ns <= now;
            if (!fullDue && !syncDue) continue;
            await SyncAsync(set, company, full: fullDue, ct);
            done++;
        }
        return done;
    }

    // ---------- status ----------

    public async Task<List<CopyStatus>> StatusAsync(string company, CancellationToken ct)
    {
        var list = new List<CopyStatus>();
        foreach (var set in Sets) list.Add(await StatusOfAsync(set, company, ct));
        return list;
    }

    private async Task<CopyStatus> StatusOfAsync(string set, string company, CancellationToken ct)
    {
        var key = Key(set, company);
        var running = Gate(PathOf(set, key)).CurrentCount == 0;
        var schedule = await ScheduleAsync(set, company, ct);
        return set switch
        {
            Workers => Status(set, company, await LoadAsync<Worker>(set, key, ct, fresh: true), running, schedule),
            Warehouses => Status(set, company, await LoadAsync<Warehouse>(set, key, ct, fresh: true), running, schedule),
            Stores => Status(set, company, await LoadAsync<StoreChoice>(set, key, ct, fresh: true), running, schedule),
            _ => Status(set, company, await LoadAsync<WarehouseLocation>(set, key, ct, fresh: true), running, schedule),
        };
    }

    private static CopyStatus Status<T>(string set, string company, CopyFile<T>? f, bool running, CopySchedule schedule)
    {
        var lastFull = Time(f?.LastFullUtc ?? "");
        var lastSync = Time(f?.LastSyncUtc ?? "");
        // A full sync is also a sync: the next sync counts from whichever ran last.
        var lastAny = lastFull is { } a && (lastSync is not { } b || a > b) ? lastFull : lastSync;
        // Blank: switched off. Never run: due now. Otherwise slightly early, so a run every 15 minutes doesn't skip a
        // slot - except at a time of day, which the 15-minute run reaches on the dot.
        static string Next(DateTimeOffset? last, TimeSpan every, int? at)
        {
            if (RunTimes.Next(last, every, at) is not { } next) return "";
            var timed = at is not null && RunTimes.WholeDays(every);
            return (next == DateTimeOffset.MinValue || timed ? next : next - TimeSpan.FromMinutes(5)).UtcDateTime.ToString("o");
        }
        return new CopyStatus(set, Label(set), set == Workers ? "ALL" : company.ToUpperInvariant(), f?.Rows.Count ?? 0,
            f?.LastSyncUtc ?? "", f?.LastFullUtc ?? "", Next(lastAny, TimeSpan.FromMinutes(schedule.SyncMinutes), schedule.SyncAt), Next(lastFull, TimeSpan.FromHours(schedule.FullHours), schedule.FullAt),
            f?.LastError ?? "", f?.LastErrorUtc ?? "", running, schedule);
    }

    // ---------- ID365Hub: the lists from the copies, the rest straight to D365FO ----------

    /// <summary>
    /// The live licence, with its last answer also kept in storage (7 Dec 2026): after a restart the first
    /// sign-in no longer waits on D365FO - the kept copy is answered and read again in the background.
    /// </summary>
    public async Task<Licence> LicenceAsync(string company, CancellationToken ct)
    {
        var path = $"copies/licence/{company.Trim().ToUpperInvariant()}.json";
        if (live.LicenceReadAt(company) is null)
        {
            try
            {
                if (await blobs.GetAsync(path, ct) is { } b && JsonSerializer.Deserialize<KeptLicence>(b.Data, Json) is { Licence: { } kept } k)
                { live.KeepLicence(company, kept, k.ReadAt); _licenceSaved[company] = k.ReadAt; }
            }
            catch (Exception x) when (x is not OperationCanceledException) { /* no kept copy: D365FO is asked */ }
        }
        var licence = await live.LicenceAsync(company, ct);
        if (live.LicenceReadAt(company) is { } at && (!_licenceSaved.TryGetValue(company, out var saved) || saved < at))
        {
            _licenceSaved[company] = at;
            try { await blobs.PutAsync(path, JsonSerializer.SerializeToUtf8Bytes(new KeptLicence(licence, at), Json), "application/json", ct); }
            catch (Exception x) when (x is not OperationCanceledException) { _licenceSaved.TryRemove(company, out _); }
        }
        return licence;
    }

    private sealed record KeptLicence(Licence Licence, DateTimeOffset ReadAt);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _licenceSaved = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<QueuedPosting>> PostQueueAsync(string company, string state, int top, CancellationToken ct) => live.PostQueueAsync(company, state, top, ct);
    public Task<string> PostingActionAsync(string company, string id, bool retry, string reason, CancellationToken ct) => live.PostingActionAsync(company, id, retry, reason, ct);
    /// <summary>The licence file, its last answer kept in storage like the licence's (see LicenceAsync).</summary>
    public async Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct)
    {
        var path = $"copies/licence/{company.Trim().ToUpperInvariant()}.file.json";
        if (live.LicenseFileReadAt(company) is null)
        {
            try
            {
                if (await blobs.GetAsync(path, ct) is { } b && JsonNode.Parse(b.Data) is JsonObject kept
                    && kept["File"] is JsonObject file && DateTimeOffset.TryParse(kept["ReadAt"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                { live.KeepLicenseFile(company, (JsonObject)file.DeepClone(), at); _licenseFileSaved[company] = at; }
            }
            catch (Exception x) when (x is not OperationCanceledException) { /* no kept copy: D365FO is asked */ }
        }
        var answer = await live.GetLicenseAsync(company, ct);
        if (live.LicenseFileReadAt(company) is { } readAt && (!_licenseFileSaved.TryGetValue(company, out var saved) || saved < readAt))
        {
            _licenseFileSaved[company] = readAt;
            var copy = answer.DeepClone().AsObject();
            copy.Remove("ServerUtcNow");
            var kept = new JsonObject { ["File"] = copy, ["ReadAt"] = readAt.UtcDateTime.ToString("o") };
            try { await blobs.PutAsync(path, System.Text.Encoding.UTF8.GetBytes(kept.ToJsonString()), "application/json", ct); }
            catch (Exception x) when (x is not OperationCanceledException) { _licenseFileSaved.TryRemove(company, out _); }
        }
        return answer;
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _licenseFileSaved = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct) =>
        (await RowsAsync<Warehouse>(Warehouses, company, ct)).GroupBy(w => w.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<Worker>> WorkersAsync(CancellationToken ct) => await RowsAsync<Worker>(Workers, "ALL", ct);

    public async Task<IReadOnlyList<StoreChoice>> StoreChoicesAsync(string company, CancellationToken ct) => await RowsAsync<StoreChoice>(Stores, company, ct);

    /// <summary>Every location of the company as last copied; null when it never was. Never asks D365FO, unlike LocationsAsync.</summary>
    public async Task<IReadOnlyList<WarehouseLocation>?> KeptLocationsAsync(string company, CancellationToken ct) =>
        await LoadAsync<WarehouseLocation>(Locations, Key(Locations, company), ct) is { } file && (file.LastFullUtc.Length > 0 || file.LastSyncUtc.Length > 0) ? file.Rows : null;

    public async Task<IReadOnlyList<string>> LocationsAsync(string company, string warehouse, CancellationToken ct) =>
        (await RowsAsync<WarehouseLocation>(Locations, company, ct)).Where(l => string.Equals(l.Warehouse, warehouse, StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Location).ToList();
}
