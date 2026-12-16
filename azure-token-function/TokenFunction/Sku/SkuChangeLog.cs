// The change log (docs/row-version-sync-plan.md, phase 4, 16 Dec 2026): the rows each read by row version
// found different, kept 14 days. It answers handhelds' change pages (getSkuPage with ChangedSinceUtc) in
// the shape they always had, so they stop causing D365FO reads for items.
//
//   method.json               how the company's changes are found: row versions or dates (the portal's switch)
//   rowversion-sync.json      the last check, and the last reads
//   log/{read}.json.gz        {area: [row, ...]} - never changed once written; its time is the file's own
//
// A handheld's "since" is compared with when a row was logged, not with the row's modified date. The
// answer's ServerUtc, which the handheld asks from next time, is therefore the time of the last check:
// anything found later is logged later. Not answered from here, but by D365FO as before: a since older
// than the log, no check in the last 20 minutes, and full paging.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Sku;

public sealed class SyncMethod
{
    public bool RowVersions { get; set; }
    public string By { get; set; } = "";
    public string At { get; set; } = "";
}

public sealed class SyncState
{
    public bool Usable { get; set; }
    public string Message { get; set; } = "";
    /// <summary>The last time D365FO answered what changed (ours, and D365FO's clock).</summary>
    public string CheckedUtc { get; set; } = "";
    public string ServerUtc { get; set; } = "";
    public long Point { get; set; }
    public string PointMovedUtc { get; set; } = "";
    public string Database { get; set; } = "";
    /// <summary>Checked up to here with nothing found (for Scope's stores): not looked through again.</summary>
    public long ScannedTo { get; set; }
    public string Scope { get; set; } = "";
    public string HubCheckedUtc { get; set; } = "";
    public string FullAskedUtc { get; set; } = "";
    public List<SyncRun> Log { get; set; } = [];
}

public sealed class SyncRun
{
    public string At { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Items { get; set; }
    public int Rows { get; set; }
    public int Files { get; set; }
    public int Stores { get; set; }
    public int Calls { get; set; }
    public double Seconds { get; set; }
    public string Error { get; set; } = "";
}

public sealed class SkuChangeLog(SkuStore store)
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(14), Current = TimeSpan.FromMinutes(20);
    private const int MaxRowsKept = 100_000;
    private const string KeyPrefix = "log:";

    public static string MethodPath(string root) => $"{root}/method.json";
    public static string StatePath(string root) => $"{root}/rowversion-sync.json";
    private static string Folder(string root) => $"{root}/log/";

    public static async Task<bool> ByRowVersionAsync(SkuStore store, string root, CancellationToken ct) =>
        (await store.ReadAsync<SyncMethod>(MethodPath(root), ct))?.RowVersions == true;

    public static async Task<SyncState> StateAsync(SkuStore store, string root, CancellationToken ct) =>
        await store.ReadAsync<SyncState>(StatePath(root), ct) ?? new SyncState();

    /// <summary>One read's rows. The read's id in the name keeps the files in order.</summary>
    public static Task WriteAsync(SkuStore store, string root, string id, Dictionary<string, string[]> rows, CancellationToken ct) =>
        store.Files.PutAsync($"{Folder(root)}{id}.json.gz", SkuStore.Gzip(Encoding.UTF8.GetBytes(
            "{" + string.Join(",", rows.Select(r => JsonSerializer.Serialize(r.Key) + ":[" + string.Join(",", r.Value) + "]")) + "}")), "application/gzip", ct);

    /// <summary>Files older than 14 days go, and the log says from when on it is complete before they do.</summary>
    public static async Task PruneAsync(SkuStore store, string root, string basePath, DateTimeOffset now, CancellationToken ct)
    {
        var old = (await store.Files.ListAsync(Folder(root), ct)).Where(f => now - f.Written > Keep).ToList();
        if (old.Count == 0) return;
        if (await store.ReadAsync<SkuBase>(basePath, ct) is { } b && SkuStore.ParseTime(b.LogFromUtc) < now - Keep)
        {
            b.LogFromUtc = (now - Keep).ToString("o");
            await store.WriteAsync(basePath, b, ct);
        }
        foreach (var f in old) await store.Files.DeleteAsync(f.Path, ct);
    }

    /// <summary>Is this a key this log gave out? D365FO does not know it: the feed is then read from its start.</summary>
    public static bool OwnKey(string after) => after.StartsWith(KeyPrefix, StringComparison.Ordinal);

    // ---------- answering ----------

    private readonly ConcurrentDictionary<string, Dictionary<string, List<(ulong Item, string Raw)>>> _read = new();
    private int _kept;

    /// <summary>A handheld's change page, or null: D365FO answers it.</summary>
    /// <param name="items">The store's items; null: every item.</param>
    public async Task<JsonObject?> PageAsync(string root, string feed, string after, DateTimeOffset? since, int pageSize, HashSet<ulong>? items, DateTimeOffset now, CancellationToken ct)
    {
        if (!await ByRowVersionAsync(store, root, ct)) return null;
        if (await store.ReadAsync<SkuBase>($"{root}/base.json", ct) is not { RowVersionPoint: > 0 } b) return null;
        var state = await StateAsync(store, root, ct);
        if (!state.Usable || now - SkuStore.ParseTime(state.CheckedUtc) > Current) return null;
        if (feed == "VARIANTS")
        {
            // Asked after the last variant known, never by date. Up to date: no need to ask D365FO.
            return long.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && n >= (SkuStore.Long(b.VariantAfter) ?? long.MaxValue)
                ? Answer("[]", 0, after, false, state, now) : null;
        }
        if (since is not { } from || from < SkuStore.ParseTime(b.LogFromUtc) || b.LogFromUtc.Length == 0) return null;
        var (file, row) = ("", 0);
        if (OwnKey(after))
        {
            var p = after.Split(':');
            if (p.Length != 3 || !int.TryParse(p[2], out row)) return null;
            file = p[1];
        }
        else if (after is not ("" or "0")) return null; // part way through D365FO's pages: carried on there

        var size = pageSize is > 0 and <= 20_000 ? pageSize : 5000;
        var area = feed == "CATEGORIES" ? "ITEMS" : feed;
        var files = (await store.Files.ListAsync(Folder(root), ct)).Where(f => f.Written >= from)
            .Select(f => (f.Path, Id: Path.GetFileName(f.Path).Split('.')[0])).Where(f => string.CompareOrdinal(f.Id, file) >= 0).OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
        var page = new StringBuilder("[");
        var count = 0;
        foreach (var lot in files.Chunk(16))
        {
            var read = await Task.WhenAll(lot.Select(f => ReadAsync(f.Path, ct)));
            for (var i = 0; i < lot.Length; i++)
            {
                if (!read[i].TryGetValue(area, out var rows)) continue;
                for (var r = lot[i].Id == file ? row : 0; r < rows.Count; r++)
                {
                    if (items is not null && !items.Contains(rows[r].Item)) continue;
                    if (count == size) return Answer(page.Append(']').ToString(), count, $"{KeyPrefix}{lot[i].Id}:{r}", true, state, now);
                    if (count++ > 0) page.Append(',');
                    page.Append(feed == "CATEGORIES" ? Category(rows[r].Raw) : rows[r].Raw);
                }
            }
        }
        return Answer(page.Append(']').ToString(), count, after, false, state, now);
    }

    private static JsonObject Answer(string rows, int count, string next, bool more, SyncState state, DateTimeOffset now)
    {
        var at = SkuStore.ParseTime(state.ServerUtc);
        return new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowCount"] = count, ["RowsJson"] = rows, ["NextKey"] = next, ["HasMore"] = more,
            ["ServerUtc"] = SkuStore.D365Time(at < now ? at : now), ["Scope"] = "",
        };
    }

    /// <summary>The CATEGORIES feed's [item, category] from an item's row.</summary>
    private static string Category(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        return "[" + r[0].GetRawText() + "," + (r.GetArrayLength() > 9 ? r[9].GetRawText() : "\"\"") + "]";
    }

    /// <summary>A log file's rows; kept in memory (they never change), up to a limit.</summary>
    private async Task<Dictionary<string, List<(ulong Item, string Raw)>>> ReadAsync(string path, CancellationToken ct)
    {
        if (_read.TryGetValue(path, out var hit)) return hit;
        var result = new Dictionary<string, List<(ulong, string)>>();
        if (await store.Files.GetAsync(path, ct) is not { } bytes) return result;
        using var doc = JsonDocument.Parse(SkuStore.Gunzip(bytes));
        foreach (var area in doc.RootElement.EnumerateObject())
        {
            var col = area.Name == "BARCODES" ? 1 : 0;
            result[area.Name] = area.Value.EnumerateArray().Select(r => (SkuStore.Key(r[col].ToString()), r.GetRawText())).ToList();
        }
        if (Interlocked.Add(ref _kept, result.Values.Sum(r => r.Count)) > MaxRowsKept) { _read.Clear(); Interlocked.Exchange(ref _kept, 0); }
        _read[path] = result;
        return result;
    }
}
