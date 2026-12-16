// What the item sync keeps in the hsmo-sku container, per D365FO environment and company
// (root = {env}/{company}):
//   base.json                  the middleware's copy of the company's items: its parts, when it was read
//   parts/{id}.zip, .json      snapshot files (a ZIP of one .jsonl entry, one page of rows per line) + size/sha
//   manifest/all.json          what a handheld of an all-items store downloads (the base)
//   manifest/as-{group}.json   what a store syncing by assortment downloads (a cut of the base)
//   stores.json                the stores syncing by assortment, their assortments, today's date
//   assort/{id}.json.gz        an assortment's Include lines [item, from, to]
//   lists/{group}.txt.gz       today's items of a group of stores with the same assortments
//   queue/{kind}-{store}.json  reads asked for (portal, timer, first handheld) - one file each, so no races
//   job/state.json, work/{job} the read running now and its pages
//   pages/{window}/...         change pages shared by the handhelds (15 minutes)
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Sku;

/// <summary>One snapshot file.</summary>
public sealed record PartFile(long Id, string Area, int Part, long Bytes, long Rows, string Sha256);

/// <summary>The middleware's copy of a company's items (all stores' rows).</summary>
public sealed class SkuBase
{
    /// <summary>The Inventory hub stores the copy was read for (empty: every item of the company).</summary>
    public List<string> Hub { get; set; } = [];
    public string HubStores { get; set; } = "";
    /// <summary>D365FO's time when the read that made it started (yyyy-MM-ddTHH:mm:ss, UTC): changes since then are not in it.</summary>
    public string BuiltAtUtc { get; set; } = "";
    public string LastFullUtc { get; set; } = "";
    public string LastIncrementalUtc { get; set; } = "";
    /// <summary>VARIANTS have no modified date: the last RecId read, new ones are after it.</summary>
    public string VariantAfter { get; set; } = "";
    /// <summary>The UTC day the nightly read was last queued.</summary>
    public string Scheduled { get; set; } = "";
    /// <summary>When a read was last queued by a saved schedule (UTC, o).</summary>
    public string ScheduledUtc { get; set; } = "";
    public Dictionary<string, List<PartFile>> Parts { get; set; } = [];
    /// <summary>Every change up to this row version is in the copy (SkuBuilder.Changes.cs); 0: not known. With the database it belongs to.</summary>
    public long RowVersionPoint { get; set; }
    public string RowVersionDatabase { get; set; } = "";
    /// <summary>The change log has everything found since then.</summary>
    public string LogFromUtc { get; set; } = "";
    /// <summary>Another read changed the copy without logging: the next one by row version logs every row it reads.</summary>
    public bool LogAll { get; set; }
}

/// <summary>
/// The company's own item read schedule (user, 3 Dec 2026: "do the same for data kept in middleware"):
/// a read of the changes every SyncMinutes, a full read every FullHours, and the warehouses / vendors /
/// approved vendors / return reasons every MastersMinutes. 0 switches that periodic run off. Not saved:
/// the nightly read at SKU_READ_HOUR_UTC as before.
/// </summary>
/// SyncAt / FullAt / MastersAt (9 Dec 2026): with every whole days, the time of day, minutes after midnight UTC; null any time.
public sealed record SkuSchedule(int SyncMinutes, int FullHours, int MastersMinutes, int? SyncAt = null, int? FullAt = null, int? MastersAt = null)
{
    public const int MinMinutes = 15, MaxMinutes = 7 * 24 * 60, MaxFullHours = 30 * 24;

    /// <summary>Null when fine, else why not.</summary>
    public string? Problem() =>
        SyncMinutes != 0 && (SyncMinutes < MinMinutes || SyncMinutes > MaxMinutes) ? $"Sync every: 0 (off) or {MinMinutes} to {MaxMinutes} minutes."
        : FullHours < 0 || FullHours > MaxFullHours ? $"Full sync every: 0 (off) or 1 to {MaxFullHours} hours."
        : MastersMinutes != 0 && (MastersMinutes < MinMinutes || MastersMinutes > MaxMinutes) ? $"Warehouses and vendors every: 0 (off) or {MinMinutes} to {MaxMinutes} minutes."
        : Hub.RunTimes.AtProblem("Sync every", TimeSpan.FromMinutes(SyncMinutes), SyncAt)
        ?? Hub.RunTimes.AtProblem("Full sync every", TimeSpan.FromHours(FullHours), FullAt)
        ?? Hub.RunTimes.AtProblem("Warehouses and vendors every", TimeSpan.FromMinutes(MastersMinutes), MastersAt);

    public static string PathOf(string root) => $"{root}/schedule.json";
}

/// <summary>The stores that sync by assortment, as D365FO answered STORES and ASSORTMENTS.</summary>
public sealed class SkuStores
{
    public string Today { get; set; } = "";
    public string Checked { get; set; } = "";
    /// <summary>Warehouse (upper case) to its channel's assortment IDs.</summary>
    public Dictionary<string, List<string>> Stores { get; set; } = [];
    /// <summary>Assortment ID to the signature of its lines kept in assort/.</summary>
    public Dictionary<string, string> Read { get; set; } = [];
    /// <summary>Group to how many items it has today (0: its stores get all items).</summary>
    public Dictionary<string, int> Groups { get; set; } = [];
}

public sealed class SkuStore(ISkuFiles files)
{
    public static readonly string[] Areas = ["ITEMS", "BARCODES", "VARIANTS", "UNITS"];
    /// <summary>
    /// The copy's areas: the handhelds' four, plus what only the middleware's lookups use (phase 2,
    /// 1 Dec 2026) - every item's details (ITEMINFO, inactive and service items too) and the blocked
    /// barcodes (BLOCKED). Never in a snapshot handhelds download.
    /// </summary>
    public static readonly string[] CopyAreas = [.. Areas, "ITEMINFO", "BLOCKED"];
    public ISkuFiles Files => files;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, HashSet<ulong> Items)> _lists = new();

    public static string Env(string resource)
    {
        var host = Uri.TryCreate(resource, UriKind.Absolute, out var u) ? u.Host : resource;
        return host.Split('.')[0].ToLowerInvariant();
    }

    public static string Root(string resource, string company) => $"{Env(resource)}/{company.ToLowerInvariant()}";
    public static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
    public static string PartPath(string root, long id) => $"{root}/parts/{id}.zip";
    public static string PartInfoPath(string root, long id) => $"{root}/parts/{id}.json";
    public static string ManifestPath(string root, string group) => $"{root}/manifest/{(group.Length == 0 ? "all" : "as-" + Safe(group))}.json";
    public static string ListPath(string root, string group) => $"{root}/lists/{Safe(group)}.txt.gz";
    public static string AssortPath(string root, string id) => $"{root}/assort/{Safe(id.ToUpperInvariant())}.json.gz";

    /// <summary>The group of stores with exactly these assortments ("" for none).</summary>
    public static string GroupOf(IEnumerable<string> assortments)
    {
        var ids = assortments.Select(a => a.Trim().ToUpperInvariant()).Where(a => a.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
        return ids.Count == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", ids))))[..16].ToLowerInvariant();
    }

    /// <summary>A 64-bit key for an item or barcode (case-insensitive, as D365FO and the handheld compare them): sets of millions stay small.</summary>
    public static ulong Key(string value)
    {
        var h = 14695981039346656037UL;
        foreach (var c in value.Trim().ToUpperInvariant())
        {
            h ^= c;
            h *= 1099511628211UL;
        }
        return h;
    }

    /// <summary>A number from JSON, whatever its form (D365FO's answer, or one made here).</summary>
    public static long? Long(JsonNode? node) =>
        node is null ? null : long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

    public static bool True(JsonNode? node) => node?.ToString() is "true" or "True" or "1";

    /// <summary>The D365FO time format (DateTimeUtil::toStr).</summary>
    public static string D365Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : DateTimeOffset.MinValue;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class =>
        await files.GetAsync(path, ct) is { } b ? JsonSerializer.Deserialize<T>(b, Json) : null;

    public Task WriteAsync<T>(string path, T value, CancellationToken ct) =>
        files.PutAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, Json), "application/json", ct);

    public async Task<JsonObject?> ReadJsonAsync(string path, CancellationToken ct) =>
        await files.GetAsync(path, ct) is { } bytes ? JsonNode.Parse(bytes) as JsonObject : null;

    public Task WriteJsonAsync(string path, JsonObject value, CancellationToken ct) =>
        files.PutAsync(path, Encoding.UTF8.GetBytes(value.ToJsonString()), "application/json", ct);

    public static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal)) gz.Write(data);
        return output.ToArray();
    }

    public static byte[] Gunzip(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    // ---------- reads asked for ----------

    public static string QueuePath(string root, string kind, string store) => $"{root}/queue/{kind}-{(store.Length == 0 ? "~all" : Safe(store.ToUpperInvariant()))}.json";

    /// <summary>Asks for a read; the same one asked twice is one. Kinds: full, incremental, cut, lists.</summary>
    public Task EnqueueAsync(string root, string kind, string store, string by, DateTimeOffset now, CancellationToken ct) =>
        WriteJsonAsync(QueuePath(root, kind, store), new JsonObject
        {
            ["kind"] = kind, ["store"] = store.ToUpperInvariant(), ["by"] = by, ["asked"] = now.ToString("o"),
        }, ct);

    public async Task RememberCompanyAsync(string resource, string company, CancellationToken ct)
    {
        var path = $"{Env(resource)}/companies/{Safe(company.ToUpperInvariant())}.json";
        if (_lists.ContainsKey("company:" + path)) return;
        if (!await files.ExistsAsync(path, ct))
            await WriteJsonAsync(path, new JsonObject { ["company"] = company.ToUpperInvariant() }, ct);
        _lists["company:" + path] = (DateTimeOffset.MaxValue, []);
    }

    public async Task<IReadOnlyList<string>> CompaniesAsync(string resource, CancellationToken ct)
    {
        var list = new List<string>();
        foreach (var (path, _, _) in await files.ListAsync(Env(resource) + "/companies/", ct))
            if (await ReadJsonAsync(path, ct) is { } o && o["company"]?.ToString() is { Length: > 0 } c) list.Add(c);
        return list;
    }

    // ---------- store scopes ----------

    /// <summary>
    /// What a warehouse's handhelds get: (scope, group). Scope is the warehouse when it syncs by
    /// assortment and its assortments have items today, otherwise "" (every item) - D365FO's rule.
    /// Null when the stores were never read.
    /// </summary>
    public async Task<(string Scope, string Group)?> ScopeAsync(string root, string warehouse, CancellationToken ct)
    {
        var stores = await ReadAsync<SkuStores>($"{root}/stores.json", ct);
        if (stores is null) return null;
        var wh = warehouse.Trim().ToUpperInvariant();
        if (wh.Length == 0 || !stores.Stores.TryGetValue(wh, out var assortments)) return ("", "");
        var group = GroupOf(assortments);
        return group.Length > 0 && stores.Groups.GetValueOrDefault(group) > 0 ? (wh, group) : ("", "");
    }

    /// <summary>Today's items of a group (kept 10 minutes in memory), or null when not made yet.</summary>
    /// <summary>A device's sync log (portal: Devices).</summary>
    public static string DeviceSyncPath(string root, string deviceId) => $"{root}/devices/{Safe(deviceId)}.json";

    /// <summary>The store lists kept in memory for a company, forgotten (Clear sync data).</summary>
    public void Forget(string root)
    {
        foreach (var k in _lists.Keys.Where(k => k.StartsWith(root + "/", StringComparison.Ordinal)).ToList()) _lists.TryRemove(k, out _);
    }

    public async Task<HashSet<ulong>?> ListAsync(string root, string group, DateTimeOffset now, CancellationToken ct)
    {
        var path = ListPath(root, group);
        if (_lists.TryGetValue(path, out var hit) && now - hit.At < TimeSpan.FromMinutes(10)) return hit.Items;
        var bytes = await files.GetAsync(path, ct);
        if (bytes is null) return null;
        var set = new HashSet<ulong>();
        foreach (var line in Encoding.UTF8.GetString(Gunzip(bytes)).Split('\n'))
            if (line.Length > 0) set.Add(Key(line));
        _lists[path] = (now, set);
        return set;
    }

    // ---------- snapshot files ----------

    /// <summary>Each row of a snapshot file, in order (one page of rows per line).</summary>
    public async Task ForEachRowAsync(string root, PartFile part, Action<JsonElement> each, CancellationToken ct)
    {
        var bytes = await files.GetAsync(PartPath(root, part.Id), ct)
            ?? throw new InvalidOperationException($"Item file {part.Id} ({part.Area} part {part.Part}) is missing.");
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.Entries[0].Open(), new UTF8Encoding(false));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            foreach (var row in doc.RootElement.EnumerateArray()) each(row);
        }
    }

    public static JsonObject ManifestAnswer(string builtAtUtc, IEnumerable<PartFile> parts)
    {
        var list = parts.ToList();
        var files = new JsonArray(list.Select(f => (JsonNode)new JsonObject
        {
            ["id"] = f.Id, ["area"] = f.Area, ["part"] = f.Part, ["bytes"] = f.Bytes, ["rows"] = f.Rows, ["sha256"] = f.Sha256,
        }).ToArray());
        return new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowCount"] = list.Count, ["NextKey"] = "", ["HasMore"] = false,
            ["ServerUtc"] = "", ["Scope"] = "",
            ["RowsJson"] = new JsonObject { ["builtAtUtc"] = builtAtUtc, ["scope"] = "", ["files"] = files }.ToJsonString(),
        };
    }

    public static IReadOnlyList<PartFile> FilesOf(JsonObject? answer)
    {
        try
        {
            var manifest = JsonNode.Parse(answer?["RowsJson"]?.ToString() is { Length: > 1 } r ? r : "{}") as JsonObject;
            return (manifest?["files"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => new PartFile(SkuStore.Long(f["id"]) ?? 0, f["area"]?.ToString() ?? "", (int?)SkuStore.Long(f["part"]) ?? 0,
                    SkuStore.Long(f["bytes"]) ?? 0, SkuStore.Long(f["rows"]) ?? 0, f["sha256"]?.ToString() ?? ""))
                .Where(f => f.Id > 0).ToList();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }
}

/// <summary>
/// Writes rows into snapshot files the way the handheld reads them: ZIPs of one .jsonl entry,
/// 5000 rows per line, closed at about 4 MB. Each file is written to local temp storage and
/// stored when <see cref="DrainAsync"/> runs, so memory stays small however many rows pass.
/// </summary>
public sealed class PartWriter(ISkuFiles files, string root, string area, Func<long> nextId, long limitBytes = 4 * 1024 * 1024) : IDisposable
{
    private const int PageRows = 5000;
    private readonly StringBuilder _page = new();
    private readonly List<(string Tmp, int Part, long Rows)> _closed = [];
    private readonly List<PartFile> _done = [];
    private int _pageRows, _part;
    private long _partRows;
    private string? _tmp;
    private FileStream? _file;
    private ZipArchive? _zip;
    private StreamWriter? _writer;
    public long Rows { get; private set; }

    public void Add(string row)
    {
        if (_pageRows > 0) _page.Append(',');
        _page.Append(row);
        _pageRows++;
        Rows++;
        if (_pageRows >= PageRows) FlushPage();
    }

    private void FlushPage()
    {
        if (_pageRows == 0) return;
        Open();
        _writer!.Write('[');
        _writer.Write(_page);
        _writer.Write("]\n");
        _writer.Flush();
        _partRows += _pageRows;
        _page.Clear();
        _pageRows = 0;
        if (_file!.Length >= limitBytes) Close();
    }

    private void Open()
    {
        if (_file is not null) return;
        _part++;
        _partRows = 0;
        _tmp = Path.Combine(Path.GetTempPath(), $"hsmo-{Guid.NewGuid():N}.zip");
        _file = new FileStream(_tmp, FileMode.CreateNew, FileAccess.ReadWrite);
        _zip = new ZipArchive(_file, ZipArchiveMode.Create, leaveOpen: true);
        _writer = new StreamWriter(_zip.CreateEntry(area.ToLowerInvariant() + ".jsonl", CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
    }

    private void Close()
    {
        if (_file is null) return;
        _writer!.Dispose();
        _zip!.Dispose();
        _file.Dispose();
        _closed.Add((_tmp!, _part, _partRows));
        _file = null;
        _zip = null;
        _writer = null;
    }

    /// <summary>Stores the files closed so far.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        foreach (var (tmp, part, rows) in _closed)
        {
            var bytes = await File.ReadAllBytesAsync(tmp, ct);
            var id = nextId();
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await files.PutAsync(SkuStore.PartPath(root, id), bytes, "application/zip", ct);
            await files.PutAsync(SkuStore.PartInfoPath(root, id), Encoding.UTF8.GetBytes(new JsonObject
            {
                ["bytes"] = bytes.LongLength, ["sha256"] = sha, ["rows"] = rows, ["area"] = area, ["part"] = part,
            }.ToJsonString()), "application/json", ct);
            _done.Add(new PartFile(id, area, part, bytes.LongLength, rows, sha));
            File.Delete(tmp);
        }
        _closed.Clear();
    }

    /// <summary>The last page and file; an area with no rows still gets one (empty) file, as the handheld expects.</summary>
    public async Task<List<PartFile>> FinishAsync(CancellationToken ct)
    {
        FlushPage();
        if (_part == 0) Open();
        Close();
        await DrainAsync(ct);
        return _done;
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _zip?.Dispose();
        _file?.Dispose();
        foreach (var (tmp, _, _) in _closed) try { File.Delete(tmp); } catch (IOException) { }
        if (_tmp is not null && File.Exists(_tmp) && _file is not null) try { File.Delete(_tmp); } catch (IOException) { }
    }
}
