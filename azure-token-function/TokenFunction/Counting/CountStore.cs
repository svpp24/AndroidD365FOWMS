// Where counts are kept. TableCountStore (Azure Table Storage) in the Function App; MemoryCountStore in tests.
//
// Rows are split so the busy part - handhelds submitting bins at the same time - never fights over
// one row: each bin is its own row, each bin version's lines are their own rows, the log is
// append-only. The count's own row only changes when the supervisor acts.
namespace HsMobileOps.TokenFunction.Counting;

/// <summary>Someone else changed the row since it was read: read again and retry.</summary>
public sealed class ConcurrencyException() : Exception("The row was changed by someone else.");

public interface ICountStore
{
    Task<CountHeader?> GetCountAsync(string company, string store, string countId, CancellationToken ct);
    Task<IReadOnlyList<CountHeader>> ListCountsAsync(string company, string? store, CancellationToken ct);
    /// <summary>Insert (ETag empty) or replace if the ETag still matches; sets the new ETag.</summary>
    Task SaveCountAsync(CountHeader count, CancellationToken ct);
    /// <summary>The next count number of the store (1, 2, ...), safe when two supervisors create at once.</summary>
    Task<int> NextNumberAsync(string company, string store, CancellationToken ct);

    Task<IReadOnlyList<CountBin>> GetBinsAsync(string company, string countId, CancellationToken ct);
    Task SaveBinAsync(string company, string countId, CountBin bin, CancellationToken ct);
    Task DeleteBinAsync(string company, string countId, string binId, CancellationToken ct);

    Task<IReadOnlyList<CountLine>> GetLinesAsync(string company, string countId, string binId, int version, CancellationToken ct);
    Task SaveLinesAsync(string company, string countId, string binId, int version, IReadOnlyList<CountLine> lines, CancellationToken ct);
    Task DeleteLinesAsync(string company, string countId, string binId, int version, CancellationToken ct);

    /// <summary>The company's count setup as JSON (CountSetup), or null when never saved.</summary>
    Task<string?> GetSetupAsync(string company, CancellationToken ct);
    Task SaveSetupAsync(string company, string json, CancellationToken ct);

    Task AddLogAsync(string company, string countId, LogEntry entry, CancellationToken ct);
    Task<IReadOnlyList<LogEntry>> GetLogAsync(string company, string countId, CancellationToken ct);
    /// <summary>Every count's log lines of the company in one read (the portal's Count log; user, 5 Dec 2026).</summary>
    Task<IReadOnlyList<(string CountId, LogEntry Entry)>> GetCompanyLogAsync(string company, CancellationToken ct);
    /// <summary>
    /// The company's log newest first from its index, after the key <paramref name="after"/> (blank: the newest): up to
    /// <paramref name="take"/> lines that <paramref name="keep"/> lets through, reading for at most <paramref name="budget"/>.
    /// Not Ready while the index of the lines written before it is still being built (then use GetCompanyLogAsync).
    /// </summary>
    Task<CompanyLogPage> CompanyLogPageAsync(string company, string? store, string after, int take, Func<string, LogEntry, bool> keep, TimeSpan budget, CancellationToken ct);
    /// <summary>Copies log lines written before the index into it, a count at a time, for at most <paramref name="budget"/>; true when every count is in.</summary>
    Task<bool> IndexCompanyLogAsync(string company, TimeSpan budget, CancellationToken ct);

    /// <summary>A company's named setting (JSON), e.g. CLEANUP; null when never saved.</summary>
    Task<string?> GetSettingAsync(string company, string name, CancellationToken ct);
    Task SaveSettingAsync(string company, string name, string json, CancellationToken ct);
    /// <summary>A cycle count's items (item numbers); empty for the other types.</summary>
    Task<IReadOnlyList<string>> GetItemsAsync(string company, string countId, CancellationToken ct);
    Task SaveItemsAsync(string company, string countId, IReadOnlyList<string> items, CancellationToken ct);
    /// <summary>The count and everything of it: bins, every version's lines, the log (the clean-up's job).</summary>
    Task DeleteCountAsync(string company, string countId, CancellationToken ct);
}

/// <summary>A page of the company log: Next is where the following page starts ("" at the end); ScannedTo is how far back a search got.</summary>
public sealed record CompanyLogPage(IReadOnlyList<(string CountId, LogEntry Entry)> Rows, string Next, DateTimeOffset? ScannedTo, bool Ready);

public sealed class MemoryCountStore : ICountStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Json, string ETag)> _counts = [];
    private readonly Dictionary<string, int> _numbers = [];
    private readonly Dictionary<string, Dictionary<string, (string Json, string ETag)>> _bins = [];
    private readonly Dictionary<string, List<CountLine>> _lines = [];
    private readonly Dictionary<string, List<LogEntry>> _log = [];
    private readonly Dictionary<string, string> _settings = [];
    private int _etag;

    public Task<string?> GetSettingAsync(string company, string name, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_settings.GetValueOrDefault($"{company}|{name}"));
    }

    public Task SaveSettingAsync(string company, string name, string json, CancellationToken ct)
    {
        lock (_gate) _settings[$"{company}|{name}"] = json;
        return Task.CompletedTask;
    }

    public Task DeleteCountAsync(string company, string countId, CancellationToken ct)
    {
        lock (_gate)
        {
            _counts.Remove($"{company}|{countId}");
            _bins.Remove($"{company}|{countId}");
            _log.Remove($"{company}|{countId}");
            _items.Remove($"{company}|{countId}");
            foreach (var k in _lines.Keys.Where(k => k.StartsWith($"{company}|{countId}|", StringComparison.Ordinal)).ToList()) _lines.Remove(k);
        }
        return Task.CompletedTask;
    }

    private static T Copy<T>(T x) => System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(x))!;
    private string NewETag() => (++_etag).ToString();

    public Task<CountHeader?> GetCountAsync(string company, string store, string countId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_counts.TryGetValue($"{company}|{countId}", out var row)) return Task.FromResult<CountHeader?>(null);
            var c = System.Text.Json.JsonSerializer.Deserialize<CountHeader>(row.Json)!;
            c.ETag = row.ETag;
            return Task.FromResult<CountHeader?>(c);
        }
    }

    public Task<IReadOnlyList<CountHeader>> ListCountsAsync(string company, string? store, CancellationToken ct)
    {
        lock (_gate)
        {
            var list = _counts.Values.Select(r => { var c = System.Text.Json.JsonSerializer.Deserialize<CountHeader>(r.Json)!; c.ETag = r.ETag; return c; })
                .Where(c => (company == "*" || c.Company == company) && (store is null || c.Store == store)).ToList();
            return Task.FromResult<IReadOnlyList<CountHeader>>(list);
        }
    }

    public Task SaveCountAsync(CountHeader count, CancellationToken ct)
    {
        lock (_gate)
        {
            var key = $"{count.Company}|{count.CountId}";
            if (_counts.TryGetValue(key, out var row) ? row.ETag != count.ETag : count.ETag.Length > 0) throw new ConcurrencyException();
            count.ETag = NewETag();
            _counts[key] = (System.Text.Json.JsonSerializer.Serialize(count), count.ETag);
            return Task.CompletedTask;
        }
    }

    public Task<int> NextNumberAsync(string company, string store, CancellationToken ct)
    {
        lock (_gate)
        {
            var key = $"{company}|{store}";
            _numbers[key] = _numbers.GetValueOrDefault(key) + 1;
            return Task.FromResult(_numbers[key]);
        }
    }

    public Task<IReadOnlyList<CountBin>> GetBinsAsync(string company, string countId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = _bins.GetValueOrDefault($"{company}|{countId}") ?? [];
            return Task.FromResult<IReadOnlyList<CountBin>>(rows.Values
                .Select(r => { var b = System.Text.Json.JsonSerializer.Deserialize<CountBin>(r.Json)!; b.ETag = r.ETag; return b; })
                .OrderBy(b => b.BinId, StringComparer.Ordinal).ToList());
        }
    }

    public Task SaveBinAsync(string company, string countId, CountBin bin, CancellationToken ct)
    {
        lock (_gate)
        {
            var key = $"{company}|{countId}";
            if (!_bins.TryGetValue(key, out var rows)) _bins[key] = rows = [];
            if (rows.TryGetValue(bin.BinId, out var row) ? row.ETag != bin.ETag : bin.ETag.Length > 0) throw new ConcurrencyException();
            bin.ETag = NewETag();
            rows[bin.BinId] = (System.Text.Json.JsonSerializer.Serialize(bin), bin.ETag);
            return Task.CompletedTask;
        }
    }

    public Task DeleteBinAsync(string company, string countId, string binId, CancellationToken ct)
    {
        lock (_gate) { _bins.GetValueOrDefault($"{company}|{countId}")?.Remove(binId); return Task.CompletedTask; }
    }

    private readonly Dictionary<string, List<string>> _items = [];

    public Task<IReadOnlyList<string>> GetItemsAsync(string company, string countId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<string>>(_items.GetValueOrDefault($"{company}|{countId}")?.ToList() ?? []);
    }

    public Task SaveItemsAsync(string company, string countId, IReadOnlyList<string> items, CancellationToken ct)
    {
        lock (_gate) _items[$"{company}|{countId}"] = items.ToList();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CountLine>> GetLinesAsync(string company, string countId, string binId, int version, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<CountLine>>(Copy(_lines.GetValueOrDefault($"{company}|{countId}|{binId}|{version}") ?? []));
    }

    public Task SaveLinesAsync(string company, string countId, string binId, int version, IReadOnlyList<CountLine> lines, CancellationToken ct)
    {
        lock (_gate) { _lines[$"{company}|{countId}|{binId}|{version}"] = Copy(lines.ToList()); return Task.CompletedTask; }
    }

    public Task DeleteLinesAsync(string company, string countId, string binId, int version, CancellationToken ct)
    {
        lock (_gate) { _lines.Remove($"{company}|{countId}|{binId}|{version}"); return Task.CompletedTask; }
    }

    private readonly Dictionary<string, string> _setup = [];
    public Task<string?> GetSetupAsync(string company, CancellationToken ct) { lock (_gate) return Task.FromResult(_setup.GetValueOrDefault(company)); }
    public Task SaveSetupAsync(string company, string json, CancellationToken ct) { lock (_gate) _setup[company] = json; return Task.CompletedTask; }

    public Task AddLogAsync(string company, string countId, LogEntry entry, CancellationToken ct)
    {
        lock (_gate)
        {
            var key = $"{company}|{countId}";
            if (!_log.TryGetValue(key, out var l)) _log[key] = l = [];
            l.Add(entry);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<LogEntry>> GetLogAsync(string company, string countId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<LogEntry>>((_log.GetValueOrDefault($"{company}|{countId}") ?? []).ToList());
    }

    public Task<IReadOnlyList<(string CountId, LogEntry Entry)>> GetCompanyLogAsync(string company, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<(string, LogEntry)>>(_log.Where(kv => kv.Key.StartsWith(company + "|", StringComparison.Ordinal))
                .SelectMany(kv => kv.Value.Select(e => (kv.Key[(company.Length + 1)..], e))).ToList());
    }

    public Task<CompanyLogPage> CompanyLogPageAsync(string company, string? store, string after, int take, Func<string, LogEntry, bool> keep, TimeSpan budget, CancellationToken ct)
    {
        lock (_gate)
        {
            var all = _log.Where(kv => kv.Key.StartsWith(company + "|", StringComparison.Ordinal))
                .SelectMany(kv => kv.Value.Select((e, i) => (Key: $"{DateTimeOffset.MaxValue.UtcTicks - e.At.UtcTicks:D19}-{i:D8}-{kv.Key[(company.Length + 1)..]}", CountId: kv.Key[(company.Length + 1)..], Entry: e)))
                .Where(x => string.CompareOrdinal(x.Key, after) > 0 && (store is null || CountService.StoreOf(x.CountId).Equals(store, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
            var rows = new List<(string, LogEntry)>();
            var next = "";
            foreach (var x in all)
            {
                if (!keep(x.CountId, x.Entry)) continue;
                rows.Add((x.CountId, x.Entry));
                if (rows.Count == take) { next = x.Key; break; }
            }
            if (next.Length > 0 && all.Last().Key == next) next = "";
            return Task.FromResult(new CompanyLogPage(rows, next, null, true));
        }
    }

    public Task<bool> IndexCompanyLogAsync(string company, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
}
