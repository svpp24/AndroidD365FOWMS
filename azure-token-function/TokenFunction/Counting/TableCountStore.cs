// ICountStore on Azure Table Storage, in the Function App's own storage account (AzureWebJobsStorage).
//
//   HsmoCounts        PK company            RK count id         the count (JSON)
//   HsmoCountNumbers  PK company            RK store            last count number
//   HsmoCountBins     PK company|count id   RK bin              the bin with its version summaries (JSON)
//   HsmoBinLines      PK company|count|bin|vNNN  RK chunk       lines, up to ~30K characters of JSON per row
//   HsmoCountLog      PK company|count id   RK time|random      one log entry
//
// Rows are written with ETags: a change somebody else made in between is a ConcurrencyException,
// which the service answers by reading again.
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace HsMobileOps.TokenFunction.Counting;

public sealed class TableCountStore : ICountStore
{
    private const int MaxRowChars = 30_000;
    private readonly TableClient _counts, _numbers, _bins, _lines, _log;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public TableCountStore(TableServiceClient service)
    {
        _counts = service.GetTableClient("HsmoCounts");
        _numbers = service.GetTableClient("HsmoCountNumbers");
        _bins = service.GetTableClient("HsmoCountBins");
        _lines = service.GetTableClient("HsmoBinLines");
        _log = service.GetTableClient("HsmoCountLog");
        foreach (var t in new[] { _counts, _numbers, _bins, _lines, _log }) t.CreateIfNotExists();
    }

    private static string Key(params string[] parts) => string.Join("|", parts).ToUpperInvariant();

    private static T Read<T>(TableEntity e) where T : class => JsonSerializer.Deserialize<T>(e.GetString("Json"), Json)!;

    private static async Task Write(TableClient table, TableEntity entity, string etag, CancellationToken ct)
    {
        try
        {
            if (etag.Length == 0) await table.AddEntityAsync(entity, ct);
            else await table.UpdateEntityAsync(entity, new ETag(etag), TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            throw new ConcurrencyException();
        }
    }

    // ---------- counts ----------

    public async Task<CountHeader?> GetCountAsync(string company, string store, string countId, CancellationToken ct)
    {
        var r = await _counts.GetEntityIfExistsAsync<TableEntity>(Key(company), Key(countId), cancellationToken: ct);
        if (!r.HasValue) return null;
        var c = Read<CountHeader>(r.Value!);
        c.ETag = r.Value!.ETag.ToString();
        return c;
    }

    public async Task<IReadOnlyList<CountHeader>> ListCountsAsync(string company, string? store, CancellationToken ct)
    {
        var filter = company == "*" ? null : TableClient.CreateQueryFilter($"PartitionKey eq {Key(company)}");
        var list = new List<CountHeader>();
        await foreach (var e in _counts.QueryAsync<TableEntity>(filter, cancellationToken: ct))
        {
            var c = Read<CountHeader>(e);
            c.ETag = e.ETag.ToString();
            if (store is null || string.Equals(c.Store, store, StringComparison.OrdinalIgnoreCase)) list.Add(c);
        }
        return list;
    }

    public Task SaveCountAsync(CountHeader c, CancellationToken ct) =>
        SaveAndTag(_counts, new TableEntity(Key(c.Company), Key(c.CountId))
        {
            ["Json"] = JsonSerializer.Serialize(c, Json), ["Store"] = c.Store, ["Type"] = c.Type,
        }, c.ETag, tag => c.ETag = tag, ct);

    public async Task<int> NextNumberAsync(string company, string store, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var r = await _numbers.GetEntityIfExistsAsync<TableEntity>(Key(company), Key(store), cancellationToken: ct);
            var next = (r.HasValue ? r.Value!.GetInt32("N") ?? 0 : 0) + 1;
            try
            {
                await Write(_numbers, new TableEntity(Key(company), Key(store)) { ["N"] = next }, r.HasValue ? r.Value!.ETag.ToString() : "", ct);
                return next;
            }
            catch (ConcurrencyException) when (attempt < 10)
            {
            }
        }
    }

    // ---------- bins ----------

    public async Task<IReadOnlyList<CountBin>> GetBinsAsync(string company, string countId, CancellationToken ct)
    {
        var list = new List<CountBin>();
        await foreach (var e in _bins.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {Key(company, countId)}"), cancellationToken: ct))
        {
            var b = Read<CountBin>(e);
            b.ETag = e.ETag.ToString();
            list.Add(b);
        }
        return list.OrderBy(b => b.BinId, StringComparer.Ordinal).ToList();
    }

    public Task SaveBinAsync(string company, string countId, CountBin bin, CancellationToken ct) =>
        SaveAndTag(_bins, new TableEntity(Key(company, countId), Key(bin.BinId)) { ["Json"] = JsonSerializer.Serialize(bin, Json) },
            bin.ETag, tag => bin.ETag = tag, ct);

    public async Task DeleteBinAsync(string company, string countId, string binId, CancellationToken ct) =>
        await _bins.DeleteEntityAsync(Key(company, countId), Key(binId), ETag.All, ct);

    // ---------- lines ----------

    private static string LinesKey(string company, string countId, string binId, int version) => Key(company, countId, binId, $"V{version:000}");

    public async Task<IReadOnlyList<CountLine>> GetLinesAsync(string company, string countId, string binId, int version, CancellationToken ct)
    {
        var list = new List<CountLine>();
        await foreach (var e in _lines.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {LinesKey(company, countId, binId, version)}"), cancellationToken: ct))
            list.AddRange(Read<List<CountLine>>(e));
        return list;
    }

    /// <summary>A version's lines never change once written; one batch, so a version is all there or not at all.</summary>
    public async Task SaveLinesAsync(string company, string countId, string binId, int version, IReadOnlyList<CountLine> lines, CancellationToken ct)
    {
        var pk = LinesKey(company, countId, binId, version);
        // A string property holds at most 32K characters: fill each row up to ~30K of JSON.
        var rows = new List<List<CountLine>>();
        var size = 0;
        foreach (var line in lines)
        {
            var len = JsonSerializer.Serialize(line, Json).Length + 1;
            if (rows.Count == 0 || size + len > MaxRowChars) { rows.Add([]); size = 2; }
            rows[^1].Add(line);
            size += len;
        }
        var actions = rows.Select((chunk, i) => new TableTransactionAction(TableTransactionActionType.UpsertReplace,
            new TableEntity(pk, i.ToString("0000")) { ["Json"] = JsonSerializer.Serialize(chunk, Json) })).ToList();
        foreach (var batch in actions.Chunk(100)) await _lines.SubmitTransactionAsync(batch, ct);
    }

    public async Task DeleteLinesAsync(string company, string countId, string binId, int version, CancellationToken ct)
    {
        var pk = LinesKey(company, countId, binId, version);
        var rows = new List<TableTransactionAction>();
        await foreach (var e in _lines.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {pk}"), select: ["RowKey"], cancellationToken: ct))
            rows.Add(new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(pk, e.RowKey), ETag.All));
        foreach (var batch in rows.Chunk(100)) await _lines.SubmitTransactionAsync(batch, ct);
    }

    // ---------- setup ----------

    public async Task<string?> GetSetupAsync(string company, CancellationToken ct)
    {
        var r = await _numbers.GetEntityIfExistsAsync<TableEntity>(Key(company), "~SETUP", cancellationToken: ct);
        return r.HasValue ? r.Value!.GetString("Json") : null;
    }

    /// <summary>Kept in HsmoCountNumbers under RowKey ~SETUP (no store is called that).</summary>
    public async Task SaveSetupAsync(string company, string json, CancellationToken ct) =>
        await _numbers.UpsertEntityAsync(new TableEntity(Key(company), "~SETUP") { ["Json"] = json }, TableUpdateMode.Replace, ct);

    // ---------- log ----------

    public async Task AddLogAsync(string company, string countId, LogEntry entry, CancellationToken ct) =>
        await _log.AddEntityAsync(new TableEntity(Key(company, countId), $"{entry.At.UtcTicks:D19}-{Guid.NewGuid():N}"[..28])
        {
            ["Json"] = JsonSerializer.Serialize(entry, Json),
        }, ct);

    public async Task<IReadOnlyList<LogEntry>> GetLogAsync(string company, string countId, CancellationToken ct)
    {
        var list = new List<LogEntry>();
        await foreach (var e in _log.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {Key(company, countId)}"), cancellationToken: ct))
            list.Add(Read<LogEntry>(e));
        return list;
    }

    public async Task<IReadOnlyList<(string CountId, LogEntry Entry)>> GetCompanyLogAsync(string company, CancellationToken ct)
    {
        // Every partition "COMPANY|..." in one range query: '}' sorts right after '|'.
        var from = Key(company) + "|";
        var to = Key(company) + "}";
        var list = new List<(string, LogEntry)>();
        await foreach (var e in _log.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey ge {from} and PartitionKey lt {to}"),
            select: ["PartitionKey", "Json"], cancellationToken: ct))
            list.Add((e.PartitionKey[from.Length..], Read<LogEntry>(e)));
        return list;
    }

    // ---------- named settings (HsmoCountNumbers, RowKey ~NAME) and deleting a count ----------

    public async Task<string?> GetSettingAsync(string company, string name, CancellationToken ct)
    {
        var r = await _numbers.GetEntityIfExistsAsync<TableEntity>(Key(company), "~" + Key(name), cancellationToken: ct);
        return r.HasValue ? r.Value!.GetString("Json") : null;
    }

    public async Task SaveSettingAsync(string company, string name, string json, CancellationToken ct) =>
        await _numbers.UpsertEntityAsync(new TableEntity(Key(company), "~" + Key(name)) { ["Json"] = json }, TableUpdateMode.Replace, ct);

    // ---------- a cycle count's items: newline-separated item numbers, ~30K characters a row ----------

    private static string ItemsKey(string company, string countId) => Key(company, countId, "~ITEMS");

    public async Task<IReadOnlyList<string>> GetItemsAsync(string company, string countId, CancellationToken ct)
    {
        var rows = new List<(string Rk, string Ids)>();
        await foreach (var e in _lines.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {ItemsKey(company, countId)}"), cancellationToken: ct))
            rows.Add((e.RowKey, e.GetString("Ids") ?? ""));
        return rows.OrderBy(r => r.Rk, StringComparer.Ordinal).SelectMany(r => r.Ids.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToList();
    }

    public async Task SaveItemsAsync(string company, string countId, IReadOnlyList<string> items, CancellationToken ct)
    {
        var pk = ItemsKey(company, countId);
        var old = new List<TableTransactionAction>();
        await foreach (var e in _lines.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {pk}"), select: ["RowKey"], cancellationToken: ct))
            old.Add(new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(pk, e.RowKey), ETag.All));
        foreach (var batch in old.Chunk(100)) await _lines.SubmitTransactionAsync(batch, ct);
        var rows = new List<System.Text.StringBuilder>();
        foreach (var id in items)
        {
            if (rows.Count == 0 || rows[^1].Length + id.Length + 1 > MaxRowChars) rows.Add(new());
            rows[^1].Append(id).Append('\n');
        }
        var actions = rows.Select((r, i) => new TableTransactionAction(TableTransactionActionType.UpsertReplace,
            new TableEntity(pk, i.ToString("0000")) { ["Ids"] = r.ToString() })).ToList();
        foreach (var batch in actions.Chunk(100)) await _lines.SubmitTransactionAsync(batch, ct);
    }

    public async Task DeleteCountAsync(string company, string countId, CancellationToken ct)
    {
        await SaveItemsAsync(company, countId, [], ct);
        foreach (var bin in await GetBinsAsync(company, countId, ct))
        {
            for (var v = 0; v <= bin.Versions.Count; v++) await DeleteLinesAsync(company, countId, bin.BinId, v, ct);
            await _bins.DeleteEntityAsync(Key(company, countId), Key(bin.BinId), ETag.All, ct);
        }
        var log = new List<TableTransactionAction>();
        await foreach (var e in _log.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {Key(company, countId)}"), select: ["RowKey"], cancellationToken: ct))
            log.Add(new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(e.PartitionKey, e.RowKey), ETag.All));
        foreach (var batch in log.Chunk(100)) await _log.SubmitTransactionAsync(batch, ct);
        await _counts.DeleteEntityAsync(Key(company), Key(countId), ETag.All, ct);
    }

    private static async Task SaveAndTag(TableClient table, TableEntity entity, string etag, Action<string> setTag, CancellationToken ct)
    {
        try
        {
            var response = etag.Length == 0
                ? await table.AddEntityAsync(entity, ct)
                : await table.UpdateEntityAsync(entity, new ETag(etag), TableUpdateMode.Replace, ct);
            setTag(response.Headers.ETag?.ToString() ?? "");
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            throw new ConcurrencyException();
        }
    }
}
