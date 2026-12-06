// Where the hub keeps what it is the master of (docs/middleware-v2.md): one Table Storage table
// per kind, each row the object as JSON, and Blob storage for what is too big for a row (feedback
// pictures and logs, large device work). TableRows / AzureBlobs in the Function App; MemoryRows /
// MemoryBlobs in tests - they behave the same, ETags included.
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Hub;

/// <summary>One stored row: its keys, the object, and the ETag to save it back with.</summary>
public sealed record Row<T>(string Pk, string Rk, T Value, string ETag);

/// <summary>A table of one kind of object.</summary>
public interface IRows<T> where T : class
{
    Task<Row<T>?> GetAsync(string pk, string rk, CancellationToken ct);
    /// <summary>Every row, or one partition's; optionally only rows whose indexed column equals a value.</summary>
    Task<IReadOnlyList<Row<T>>> ListAsync(string? pk, CancellationToken ct, string? column = null, string? equals = null);
    /// <summary>
    /// etag null: insert or replace. etag "": insert only. Otherwise replace only if the row still has
    /// that ETag. A row someone else changed (or added) in between is a ConcurrencyException. Answers the new ETag.
    /// </summary>
    Task<string> SaveAsync(string pk, string rk, T value, CancellationToken ct, string? etag = null);
    Task DeleteAsync(string pk, string rk, CancellationToken ct);
    /// <summary>Up to take rows of one partition in key order, after a row key (null: from the start): a big partition a page at a time.</summary>
    Task<IReadOnlyList<Row<T>>> PageAsync(string pk, string? afterRk, int take, CancellationToken ct);
    /// <summary>The order PageAsync gives row keys in (Table Storage: the escaped key's).</summary>
    int CompareKeys(string a, string b);
}

public static class HubJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}

public sealed class MemoryRows<T>(Func<T, IReadOnlyDictionary<string, string>>? columns = null) : IRows<T> where T : class
{
    private readonly object _gate = new();
    private readonly Dictionary<(string, string), (string Json, string ETag)> _rows = [];
    private int _etag;

    public Task<Row<T>?> GetAsync(string pk, string rk, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_rows.TryGetValue((pk, rk), out var r) ? new Row<T>(pk, rk, HubJson.Read<T>(r.Json), r.ETag) : null);
    }

    public Task<IReadOnlyList<Row<T>>> ListAsync(string? pk, CancellationToken ct, string? column = null, string? equals = null)
    {
        lock (_gate)
        {
            var list = _rows.Where(kv => pk is null || kv.Key.Item1 == pk)
                .Select(kv => new Row<T>(kv.Key.Item1, kv.Key.Item2, HubJson.Read<T>(kv.Value.Json), kv.Value.ETag))
                .Where(r => column is null || (columns?.Invoke(r.Value).GetValueOrDefault(column) ?? "") == (equals ?? ""))
                .OrderBy(r => r.Pk, StringComparer.Ordinal).ThenBy(r => r.Rk, StringComparer.Ordinal).ToList();
            return Task.FromResult<IReadOnlyList<Row<T>>>(list);
        }
    }

    public Task<string> SaveAsync(string pk, string rk, T value, CancellationToken ct, string? etag = null)
    {
        lock (_gate)
        {
            var exists = _rows.TryGetValue((pk, rk), out var row);
            if (etag is not null && (etag.Length == 0 ? exists : !exists || row.ETag != etag)) throw new ConcurrencyException();
            var tag = (++_etag).ToString();
            _rows[(pk, rk)] = (HubJson.Write(value), tag);
            return Task.FromResult(tag);
        }
    }

    public Task DeleteAsync(string pk, string rk, CancellationToken ct)
    {
        lock (_gate) _rows.Remove((pk, rk));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Row<T>>> PageAsync(string pk, string? afterRk, int take, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Row<T>>>(_rows.Where(kv => kv.Key.Item1 == pk && (afterRk is null || CompareKeys(kv.Key.Item2, afterRk) > 0))
                .OrderBy(kv => kv.Key.Item2, StringComparer.Ordinal).Take(take)
                .Select(kv => new Row<T>(pk, kv.Key.Item2, HubJson.Read<T>(kv.Value.Json), kv.Value.ETag)).ToList());
    }

    public int CompareKeys(string a, string b) => string.CompareOrdinal(a, b);
}

/// <summary>
/// A Table Storage table: PartitionKey and RowKey escaped (a key may hold any text), the object as
/// JSON in Json, Json1, ... (a string property holds at most 32K characters; ~30K each here), and
/// the indexed columns as plain properties so they can be filtered on.
/// </summary>
public sealed class TableRows<T> : IRows<T> where T : class
{
    private const int ChunkChars = 30_000;
    private readonly TableClient _table;
    private readonly Func<T, IReadOnlyDictionary<string, string>>? _columns;

    public TableRows(TableServiceClient service, string name, Func<T, IReadOnlyDictionary<string, string>>? columns = null)
    {
        _table = service.GetTableClient(name);
        _table.CreateIfNotExists();
        _columns = columns;
    }

    /// <summary>Keys may not hold / \ # ? or control characters: escaped, reversibly.</summary>
    public static string Escape(string key) => key.Length == 0 ? "~" : Uri.EscapeDataString(key);
    public static string Unescape(string key) => key == "~" ? "" : Uri.UnescapeDataString(key);

    private static T Read(TableEntity e)
    {
        var json = e.GetString("Json") ?? "";
        for (var i = 1; e.GetString("Json" + i) is { } more; i++) json += more;
        return HubJson.Read<T>(json);
    }

    public async Task<Row<T>?> GetAsync(string pk, string rk, CancellationToken ct)
    {
        var r = await _table.GetEntityIfExistsAsync<TableEntity>(Escape(pk), Escape(rk), cancellationToken: ct);
        return r.HasValue ? new Row<T>(pk, rk, Read(r.Value!), r.Value!.ETag.ToString()) : null;
    }

    public async Task<IReadOnlyList<Row<T>>> ListAsync(string? pk, CancellationToken ct, string? column = null, string? equals = null)
    {
        var filters = new List<string>();
        if (pk is not null) filters.Add(TableClient.CreateQueryFilter($"PartitionKey eq {Escape(pk)}"));
        if (column is not null) filters.Add($"{column} eq '{(equals ?? "").Replace("'", "''")}'");
        var list = new List<Row<T>>();
        await foreach (var e in _table.QueryAsync<TableEntity>(filters.Count == 0 ? null : string.Join(" and ", filters), cancellationToken: ct))
            list.Add(new Row<T>(Unescape(e.PartitionKey), Unescape(e.RowKey), Read(e), e.ETag.ToString()));
        return list;
    }

    public async Task<string> SaveAsync(string pk, string rk, T value, CancellationToken ct, string? etag = null)
    {
        var entity = new TableEntity(Escape(pk), Escape(rk));
        var json = HubJson.Write(value);
        for (int i = 0, n = 0; i < json.Length || n == 0; i += ChunkChars, n++)
            entity[n == 0 ? "Json" : "Json" + n] = json.Substring(i, Math.Min(ChunkChars, json.Length - i));
        foreach (var (name, v) in _columns?.Invoke(value) ?? new Dictionary<string, string>()) entity[name] = v;
        try
        {
            var response = etag is null ? await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct)
                : etag.Length == 0 ? await _table.AddEntityAsync(entity, ct)
                : await _table.UpdateEntityAsync(entity, new ETag(etag), TableUpdateMode.Replace, ct);
            return response.Headers.ETag?.ToString() ?? "";
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412 or 404 && etag is not null)
        {
            throw new ConcurrencyException();
        }
    }

    public async Task DeleteAsync(string pk, string rk, CancellationToken ct)
    {
        try { await _table.DeleteEntityAsync(Escape(pk), Escape(rk), ETag.All, ct); }
        catch (RequestFailedException e) when (e.Status == 404) { }
    }

    public async Task<IReadOnlyList<Row<T>>> PageAsync(string pk, string? afterRk, int take, CancellationToken ct)
    {
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Escape(pk)}");
        if (afterRk is not null) filter += " and " + TableClient.CreateQueryFilter($"RowKey gt {Escape(afterRk)}");
        var list = new List<Row<T>>(Math.Min(take, 1000));
        await foreach (var e in _table.QueryAsync<TableEntity>(filter, maxPerPage: Math.Min(take, 1000), cancellationToken: ct))
        {
            list.Add(new Row<T>(Unescape(e.PartitionKey), Unescape(e.RowKey), Read(e), e.ETag.ToString()));
            if (list.Count >= take) break;
        }
        return list;
    }

    public int CompareKeys(string a, string b) => string.CompareOrdinal(Escape(a), Escape(b));
}

/// <summary>Files: feedback pictures and logs, device work too big for a row.</summary>
public interface IBlobs
{
    Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct);
    Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
}

public sealed class MemoryBlobs : IBlobs
{
    private readonly Dictionary<string, (byte[], string)> _files = [];
    public IReadOnlyCollection<string> Paths { get { lock (_files) return _files.Keys.ToList(); } }

    public Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        lock (_files) _files[path] = (data.ToArray(), contentType);
        return Task.CompletedTask;
    }

    public Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct)
    {
        lock (_files) return Task.FromResult<(byte[], string)?>(_files.TryGetValue(path, out var f) ? f : null);
    }

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        lock (_files) _files.Remove(path);
        return Task.CompletedTask;
    }
}

/// <summary>The container hsmo-hub in the Function App's own storage account (AzureWebJobsStorage).</summary>
public sealed class AzureBlobs : IBlobs
{
    public const string ContainerName = "hsmo-hub";
    private readonly BlobContainerClient _container;
    private bool _created;

    public AzureBlobs(BlobContainerClient container) => _container = container;

    /// <summary>Same account as TableNonces.ServiceFromSettings: a connection string, or the account with the identity (Storage Blob Data Contributor).</summary>
    public static AzureBlobs FromSettings(Func<string, string?> setting)
    {
        var connection = setting("AzureWebJobsStorage");
        if (!string.IsNullOrWhiteSpace(connection))
            return new AzureBlobs(new BlobContainerClient(connection, ContainerName));
        var endpoint = setting("AzureWebJobsStorage__blobServiceUri");
        var account = setting("AzureWebJobsStorage__accountName");
        if (string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(account))
            endpoint = $"https://{account}.blob.core.windows.net";
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException("No AzureWebJobsStorage setting - the hub needs the Function App's storage.");
        var clientId = setting("AzureWebJobsStorage__clientId");
        Azure.Core.TokenCredential credential = string.IsNullOrWhiteSpace(clientId)
            ? new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.SystemAssigned)
            : new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.FromUserAssignedClientId(clientId));
        return new AzureBlobs(new BlobServiceClient(new Uri(endpoint), credential).GetBlobContainerClient(ContainerName));
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_created) return;
        await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        _created = true;
    }

    public async Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await _container.GetBlobClient(path).UploadAsync(new BinaryData(data),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }

    public async Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct)
    {
        await EnsureAsync(ct);
        try
        {
            var r = await _container.GetBlobClient(path).DownloadContentAsync(ct);
            return (r.Value.Content.ToArray(), r.Value.Details.ContentType ?? "application/octet-stream");
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await _container.GetBlobClient(path).DeleteIfExistsAsync(cancellationToken: ct);
    }
}
