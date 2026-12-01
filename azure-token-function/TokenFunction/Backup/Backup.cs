// The middleware's own backup (docs/middleware-spec.md, "If the middleware breaks"). Table Storage has
// no soft delete or point-in-time restore, so once a day (timer backupDaily, 02:10 UTC) every Hsmo*
// table and the hsmo-hub container are copied to the backup container:
//
//   {date}/tables/{Table}.jsonl.gz   one line per row: {"pk","rk","p":{name:{type:value}}} - every column, typed
//   {date}/hub-files.jsonl.gz        one line per hsmo-hub file: {"path","type","sha256","size"}
//   files/{sha256}                   the hub files' bytes, kept once however many days list them
//   {date}/manifest.json             written last: a date without it is an unfinished backup
//
// BACKUP_STORAGE: the backup account (a second account, ideally GRS - setup.ps1 -BackupStorage); empty =
// the Function App's own account. BACKUP_KEEP_DAYS (default 35): older dates go, but the newest
// finished backup is never removed. hsmo-sku is not backed up: it is a copy of D365FO, rebuilt by a full read.
// Restore (one table, or the hub files) through /api/backup-admin with the function key (restore.ps1).
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Backup;

/// <summary>The tables backed up: every table whose name starts with Hsmo (new ones are picked up by themselves).</summary>
public interface IBackupTables
{
    Task<IReadOnlyList<string>> TablesAsync(CancellationToken ct);
    IAsyncEnumerable<TableEntity> ReadAsync(string table, CancellationToken ct);
    /// <summary>Insert or replace the whole row (every column from the backup; columns not in it go).</summary>
    Task UpsertAsync(string table, TableEntity row, CancellationToken ct);
    Task DeleteAsync(string table, string pk, string rk, CancellationToken ct);
}

/// <summary>A blob container: hsmo-hub (the source) or the backup container.</summary>
public interface IBackupFiles
{
    Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct);
    Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct);
    Task<bool> ExistsAsync(string path, CancellationToken ct);
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
}

public sealed record BackupManifest(string Date, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
    Dictionary<string, int> Tables, int Files, int NewFiles, long FileBytes);

public sealed record RestoreResult(string Table, string Date, string Mode, int Restored, int Removed, string SafetyCopy);

public sealed class BackupService(IBackupTables tables, IBackupFiles hub, IBackupFiles backup, ILogger logger, int keepDays = 35,
    Func<DateTimeOffset>? clock = null)
{
    public const string TablePrefix = "Hsmo";
    private static readonly Regex DateFolder = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant);
    private static readonly Regex TableName = new(@"^[A-Za-z][A-Za-z0-9]{2,62}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();
    public int KeepDays { get; } = keepDays is >= 1 and <= 3650 ? keepDays : 35;

    public static string DateOf(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    // -- backup ----------------------------------------------------------------------------

    /// <summary>Today's backup, then the retention. Throws if any part failed (the manifest is then not written).</summary>
    public async Task<BackupManifest> RunAsync(CancellationToken ct)
    {
        var started = Now;
        var date = DateOf(started);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var table in (await tables.TablesAsync(ct)).Where(t => t.StartsWith(TablePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var lines = new List<string>();
            await foreach (var row in tables.ReadAsync(table, ct)) lines.Add(RowLine(row));
            await backup.PutAsync($"{date}/tables/{table}.jsonl.gz", Gzip(lines), "application/gzip", ct);
            counts[table] = lines.Count;
        }

        var index = new List<string>();
        int newFiles = 0;
        long bytes = 0;
        foreach (var path in await hub.ListAsync("", ct))
        {
            if (await hub.GetAsync(path, ct) is not { } file) continue; // removed meanwhile
            var hash = Convert.ToHexStringLower(SHA256.HashData(file.Data));
            if (!await backup.ExistsAsync("files/" + hash, ct))
            {
                await backup.PutAsync("files/" + hash, file.Data, "application/octet-stream", ct);
                newFiles++;
            }
            bytes += file.Data.Length;
            index.Add(new JsonObject { ["path"] = path, ["type"] = file.ContentType, ["sha256"] = hash, ["size"] = file.Data.Length }.ToJsonString());
        }
        await backup.PutAsync($"{date}/hub-files.jsonl.gz", Gzip(index), "application/gzip", ct);

        var manifest = new BackupManifest(date, started, Now, counts, index.Count, newFiles, bytes);
        await backup.PutAsync($"{date}/manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, Json), "application/json", ct);
        var removed = await RetainAsync(ct);
        logger.LogWarning("{Event} {Date}: {Tables} table(s), {Rows} row(s), {Files} hub file(s) ({New} new); {Removed} old date(s) removed",
            AlertEvents.BackupOk, date, counts.Count, counts.Values.Sum(), index.Count, newFiles, removed);
        return manifest;
    }

    /// <summary>Drops dates older than KeepDays (never the newest finished one), then the files no kept date lists.</summary>
    public async Task<int> RetainAsync(CancellationToken ct)
    {
        var finished = await DatesAsync(ct);
        var all = (await backup.ListAsync("", ct)).Select(p => p.Split('/')[0]).Where(d => DateFolder.IsMatch(d)).Distinct().ToList();
        var cutoff = DateOf(Now.AddDays(-KeepDays));
        var newest = finished.Count > 0 ? finished[^1] : null;
        var drop = all.Where(d => string.CompareOrdinal(d, cutoff) < 0 && d != newest).ToList();
        foreach (var d in drop)
            foreach (var p in await backup.ListAsync(d + "/", ct))
                await backup.DeleteAsync(p, ct);

        // Content files: keep those any remaining date lists (finished or not - an unfinished one may be running).
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in all.Except(drop))
            foreach (var f in await HubIndexAsync(d, ct))
                keep.Add(f.Sha256);
        foreach (var p in await backup.ListAsync("files/", ct))
            if (!keep.Contains(p["files/".Length..]))
                await backup.DeleteAsync(p, ct);
        return drop.Count;
    }

    // -- what there is ---------------------------------------------------------------------

    /// <summary>Finished backups (with a manifest), oldest first.</summary>
    public async Task<IReadOnlyList<string>> DatesAsync(CancellationToken ct) =>
        (await backup.ListAsync("", ct)).Where(p => p.EndsWith("/manifest.json", StringComparison.Ordinal))
            .Select(p => p.Split('/')[0]).Where(d => DateFolder.IsMatch(d)).Distinct().Order(StringComparer.Ordinal).ToList();

    public async Task<BackupManifest?> ManifestAsync(string date, CancellationToken ct) =>
        DateFolder.IsMatch(date) && await backup.GetAsync($"{date}/manifest.json", ct) is { } m
            ? JsonSerializer.Deserialize<BackupManifest>(m.Data, Json)
            : null;

    // -- restore ---------------------------------------------------------------------------

    /// <summary>
    /// One table from a finished backup. mode "merge": every row in the backup is written back as it was,
    /// rows made since stay. mode "replace": the table becomes exactly the backup (rows not in it are deleted).
    /// The table as it is now is saved first to restores/{time}/{Table}.jsonl.gz.
    /// </summary>
    public async Task<RestoreResult> RestoreTableAsync(string date, string table, string mode, CancellationToken ct)
    {
        mode = (mode ?? "").Trim().ToLowerInvariant();
        if (mode is not ("merge" or "replace")) throw new BackupException("BAD_MODE", "Mode is merge or replace.");
        if (!TableName.IsMatch(table ?? "") || !table!.StartsWith(TablePrefix, StringComparison.Ordinal))
            throw new BackupException("BAD_TABLE", "Not a middleware table.");
        var manifest = await ManifestAsync(date, ct) ?? throw new BackupException("NO_BACKUP", $"No finished backup for {date}.");
        if (!manifest.Tables.ContainsKey(table)) throw new BackupException("NO_TABLE", $"The {date} backup has no table {table}.");
        var file = await backup.GetAsync($"{date}/tables/{table}.jsonl.gz", ct) ?? throw new BackupException("NO_TABLE", $"The {date} backup of {table} is missing.");
        var rows = Gunzip(file.Data).Select(ParseRow).ToList();

        var current = new List<TableEntity>();
        await foreach (var row in tables.ReadAsync(table, ct)) current.Add(row);
        var safety = $"restores/{Now.UtcDateTime:yyyyMMdd-HHmmss}/{table}.jsonl.gz";
        await backup.PutAsync(safety, Gzip(current.Select(RowLine)), "application/gzip", ct);

        foreach (var row in rows) await tables.UpsertAsync(table, row, ct);
        var removed = 0;
        if (mode == "replace")
        {
            var keys = rows.Select(r => (r.PartitionKey, r.RowKey)).ToHashSet();
            foreach (var row in current.Where(r => !keys.Contains((r.PartitionKey, r.RowKey))))
            {
                await tables.DeleteAsync(table, row.PartitionKey, row.RowKey, ct);
                removed++;
            }
        }
        logger.LogWarning("{Event} {Table} from {Date} ({Mode}): {Restored} row(s) written, {Removed} removed; the table before is in {Safety}",
            AlertEvents.Restore, table, date, mode, rows.Count, removed, safety);
        return new RestoreResult(table, date, mode, rows.Count, removed, safety);
    }

    /// <summary>The hub files listed in a finished backup: missing ones are put back; with overwrite, every one.</summary>
    public async Task<int> RestoreHubFilesAsync(string date, bool overwrite, CancellationToken ct)
    {
        if (await ManifestAsync(date, ct) is null) throw new BackupException("NO_BACKUP", $"No finished backup for {date}.");
        var restored = 0;
        foreach (var f in await HubIndexAsync(date, ct))
        {
            if (!overwrite && await hub.ExistsAsync(f.Path, ct)) continue;
            var data = await backup.GetAsync("files/" + f.Sha256, ct) ?? throw new BackupException("NO_FILE", $"The backup of {f.Path} is missing.");
            await hub.PutAsync(f.Path, data.Data, f.ContentType, ct);
            restored++;
        }
        logger.LogWarning("{Event} hub files from {Date}: {Restored} file(s) written", AlertEvents.Restore, date, restored);
        return restored;
    }

    private sealed record HubFile(string Path, string ContentType, string Sha256);

    private async Task<List<HubFile>> HubIndexAsync(string date, CancellationToken ct) =>
        await backup.GetAsync($"{date}/hub-files.jsonl.gz", ct) is { } f
            ? Gunzip(f.Data).Select(l => JsonNode.Parse(l)!.AsObject())
                .Select(o => new HubFile(o["path"]!.GetValue<string>(), o["type"]?.GetValue<string>() ?? "application/octet-stream", o["sha256"]!.GetValue<string>()))
                .ToList()
            : [];

    // -- the row format --------------------------------------------------------------------

    private static readonly HashSet<string> SystemColumns = new(StringComparer.Ordinal) { "PartitionKey", "RowKey", "Timestamp", "odata.etag" };

    /// <summary>{"pk","rk","p":{column:{type:value}}}: S string, B bool, I int, L long, D double, T date, G guid, X binary (base64).</summary>
    public static string RowLine(TableEntity row)
    {
        var p = new JsonObject();
        foreach (var (name, value) in row.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (SystemColumns.Contains(name) || value is null) continue;
            p[name] = value switch
            {
                string s => new JsonObject { ["S"] = s },
                bool b => new JsonObject { ["B"] = b },
                int i => new JsonObject { ["I"] = i },
                long l => new JsonObject { ["L"] = l.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                double d => new JsonObject { ["D"] = d.ToString("R", System.Globalization.CultureInfo.InvariantCulture) },
                DateTimeOffset t => new JsonObject { ["T"] = t.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) },
                DateTime t => new JsonObject { ["T"] = new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToString("O", System.Globalization.CultureInfo.InvariantCulture) },
                Guid g => new JsonObject { ["G"] = g.ToString() },
                byte[] x => new JsonObject { ["X"] = Convert.ToBase64String(x) },
                BinaryData x => new JsonObject { ["X"] = Convert.ToBase64String(x.ToArray()) },
                _ => throw new BackupException("BAD_COLUMN", $"Column {name} has a type the backup does not know: {value.GetType().Name}"),
            };
        }
        return new JsonObject { ["pk"] = row.PartitionKey, ["rk"] = row.RowKey, ["p"] = p }.ToJsonString();
    }

    public static TableEntity ParseRow(string line)
    {
        var o = JsonNode.Parse(line)!.AsObject();
        var row = new TableEntity(o["pk"]!.GetValue<string>(), o["rk"]!.GetValue<string>());
        foreach (var (name, cell) in o["p"]!.AsObject())
        {
            var (type, v) = cell!.AsObject().Single();
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            row[name] = type switch
            {
                "S" => v!.GetValue<string>(),
                "B" => v!.GetValue<bool>(),
                "I" => v!.GetValue<int>(),
                "L" => long.Parse(v!.GetValue<string>(), inv),
                "D" => double.Parse(v!.GetValue<string>(), inv),
                "T" => DateTimeOffset.Parse(v!.GetValue<string>(), inv, System.Globalization.DateTimeStyles.RoundtripKind),
                "G" => Guid.Parse(v!.GetValue<string>()),
                "X" => Convert.FromBase64String(v!.GetValue<string>()),
                _ => throw new BackupException("BAD_COLUMN", $"Unknown column type {type}."),
            };
        }
        return row;
    }

    private static byte[] Gzip(IEnumerable<string> lines)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
            foreach (var l in lines) { w.Write(l); w.Write('\n'); }
        return ms.ToArray();
    }

    private static IEnumerable<string> Gunzip(byte[] data)
    {
        using var r = new StreamReader(new GZipStream(new MemoryStream(data), CompressionMode.Decompress), Encoding.UTF8);
        while (r.ReadLine() is { } l)
            if (l.Length > 0) yield return l;
    }
}

public sealed class BackupException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

// -- memory (tests) ----------------------------------------------------------------------------

public sealed class MemoryBackupTables : IBackupTables
{
    private readonly Dictionary<string, SortedDictionary<(string, string), TableEntity>> _tables = new(StringComparer.Ordinal);

    public SortedDictionary<(string, string), TableEntity> Table(string name)
    {
        lock (_tables)
        {
            if (!_tables.TryGetValue(name, out var t)) _tables[name] = t = new();
            return t;
        }
    }

    public Task<IReadOnlyList<string>> TablesAsync(CancellationToken ct)
    {
        lock (_tables) return Task.FromResult<IReadOnlyList<string>>(_tables.Keys.ToList());
    }

    public async IAsyncEnumerable<TableEntity> ReadAsync(string table, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        List<TableEntity> rows;
        lock (_tables) rows = Table(table).Values.Select(Copy).ToList();
        foreach (var r in rows) yield return r;
        await Task.CompletedTask;
    }

    public Task UpsertAsync(string table, TableEntity row, CancellationToken ct)
    {
        lock (_tables) Table(table)[(row.PartitionKey, row.RowKey)] = Copy(row);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string table, string pk, string rk, CancellationToken ct)
    {
        lock (_tables) Table(table).Remove((pk, rk));
        return Task.CompletedTask;
    }

    private static TableEntity Copy(TableEntity e)
    {
        var c = new TableEntity(e.PartitionKey, e.RowKey);
        foreach (var (k, v) in e) if (k is not ("PartitionKey" or "RowKey" or "Timestamp" or "odata.etag")) c[k] = v;
        return c;
    }
}

public sealed class MemoryBackupFiles : IBackupFiles
{
    private readonly SortedDictionary<string, (byte[], string)> _files = new(StringComparer.Ordinal);

    public Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        lock (_files) _files[path] = (data.ToArray(), contentType);
        return Task.CompletedTask;
    }

    public Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct)
    {
        lock (_files) return Task.FromResult<(byte[], string)?>(_files.TryGetValue(path, out var f) ? f : null);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        lock (_files) return Task.FromResult(_files.ContainsKey(path));
    }

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct)
    {
        lock (_files) return Task.FromResult<IReadOnlyList<string>>(_files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList());
    }

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        lock (_files) _files.Remove(path);
        return Task.CompletedTask;
    }
}

// -- Azure -------------------------------------------------------------------------------------

public sealed class AzureBackupTables(TableServiceClient service) : IBackupTables
{
    public async Task<IReadOnlyList<string>> TablesAsync(CancellationToken ct)
    {
        var names = new List<string>();
        // Hsmo... up to (not including) Hsmp...: the middleware's tables only.
        await foreach (var t in service.QueryAsync(filter: $"TableName ge '{BackupService.TablePrefix}' and TableName lt 'Hsmp'", cancellationToken: ct))
            names.Add(t.Name);
        return names;
    }

    public async IAsyncEnumerable<TableEntity> ReadAsync(string table, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var e in service.GetTableClient(table).QueryAsync<TableEntity>(cancellationToken: ct)) yield return e;
    }

    public async Task UpsertAsync(string table, TableEntity row, CancellationToken ct)
    {
        var t = service.GetTableClient(table);
        try { await t.UpsertEntityAsync(row, TableUpdateMode.Replace, ct); }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            await t.CreateIfNotExistsAsync(ct); // the table itself was deleted
            await t.UpsertEntityAsync(row, TableUpdateMode.Replace, ct);
        }
    }

    public async Task DeleteAsync(string table, string pk, string rk, CancellationToken ct)
    {
        try { await service.GetTableClient(table).DeleteEntityAsync(pk, rk, ETag.All, ct); }
        catch (RequestFailedException e) when (e.Status == 404) { }
    }
}

public sealed class AzureBackupFiles(BlobContainerClient container) : IBackupFiles
{
    public const string BackupContainer = "hsmo-backup";
    private bool _created;

    /// <summary>
    /// BACKUP_STORAGE: a connection string, a blob endpoint URL or an account name (reached with the
    /// Function App's identity - Storage Blob Data Contributor on it). Empty: the Function App's own account.
    /// </summary>
    public static AzureBackupFiles BackupFromSettings(Func<string, string?> setting)
    {
        var target = setting("BACKUP_STORAGE")?.Trim();
        if (string.IsNullOrEmpty(target)) return Own(setting, BackupContainer);
        if (target.Contains('=')) return new AzureBackupFiles(new BlobContainerClient(target, BackupContainer));
        var endpoint = target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? target : $"https://{target}.blob.core.windows.net";
        return new AzureBackupFiles(new BlobServiceClient(new Uri(endpoint), Credential(setting)).GetBlobContainerClient(BackupContainer));
    }

    /// <summary>A container in the Function App's own account (as Hub.AzureBlobs.FromSettings).</summary>
    public static AzureBackupFiles Own(Func<string, string?> setting, string containerName)
    {
        var connection = setting("AzureWebJobsStorage");
        if (!string.IsNullOrWhiteSpace(connection)) return new AzureBackupFiles(new BlobContainerClient(connection, containerName));
        var endpoint = setting("AzureWebJobsStorage__blobServiceUri");
        var account = setting("AzureWebJobsStorage__accountName");
        if (string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(account)) endpoint = $"https://{account}.blob.core.windows.net";
        if (string.IsNullOrWhiteSpace(endpoint)) throw new InvalidOperationException("No AzureWebJobsStorage setting - the backup needs the Function App's storage.");
        return new AzureBackupFiles(new BlobServiceClient(new Uri(endpoint), Credential(setting)).GetBlobContainerClient(containerName));
    }

    private static Azure.Core.TokenCredential Credential(Func<string, string?> setting)
    {
        var clientId = setting("AzureWebJobsStorage__clientId");
        return string.IsNullOrWhiteSpace(clientId)
            ? new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.SystemAssigned)
            : new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.FromUserAssignedClientId(clientId));
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_created) return;
        await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        _created = true;
    }

    public async Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await container.GetBlobClient(path).UploadAsync(new BinaryData(data),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }

    public async Task<(byte[] Data, string ContentType)?> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            var r = await container.GetBlobClient(path).DownloadContentAsync(ct);
            return (r.Value.Content.ToArray(), r.Value.Details.ContentType ?? "application/octet-stream");
        }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        try { return (await container.GetBlobClient(path).ExistsAsync(ct)).Value; }
        catch (RequestFailedException e) when (e.Status == 404) { return false; }
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct)
    {
        var names = new List<string>();
        try
        {
            await foreach (var b in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix.Length > 0 ? prefix : null, ct)) names.Add(b.Name);
        }
        catch (RequestFailedException e) when (e.Status == 404) { } // no container yet
        return names;
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        try { await container.GetBlobClient(path).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct); }
        catch (RequestFailedException e) when (e.Status == 404) { }
    }
}
