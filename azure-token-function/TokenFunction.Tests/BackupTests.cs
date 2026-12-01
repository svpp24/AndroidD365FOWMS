// The daily backup and restore (Backup/Backup.cs) on memory stores; the last test runs the same against
// Azurite when AZURITE_TABLES and AZURITE_BLOBS are set (as TableHubTests), otherwise it passes doing nothing.
using System.Text.Json.Nodes;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using HsMobileOps.TokenFunction.Backup;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class BackupTests
{
    private DateTimeOffset _now = new(2026, 12, 1, 2, 10, 0, TimeSpan.Zero);
    private readonly MemoryBackupTables _tables = new();
    private readonly MemoryBackupFiles _hub = new();
    private readonly MemoryBackupFiles _backup = new();

    private BackupService Service(int keep = 35) => new(_tables, _hub, _backup, NullLogger.Instance, keep, () => _now);

    private static TableEntity Typed(string pk, string rk) => new(pk, rk)
    {
        ["Json"] = "{\"UserId\":\"002\",\"Name\":\"Åsa \\\"quoted\\\"\"}", ["Active"] = true, ["Version"] = 7, ["Big"] = 9_007_199_254_740_993L,
        ["Ratio"] = 0.1 + 0.2, ["When"] = new DateTimeOffset(2026, 11, 30, 23, 59, 59, 123, TimeSpan.Zero), ["Id"] = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff"),
        ["Bytes"] = new byte[] { 0, 1, 2, 255 }, ["Empty"] = "",
    };

    private void Seed()
    {
        _tables.UpsertAsync("HsmoUsers", Typed("C1", "002"), default).Wait();
        _tables.UpsertAsync("HsmoUsers", new TableEntity("C1", "003") { ["Json"] = "{}" }, default).Wait();
        _tables.UpsertAsync("HsmoCounts", new TableEntity("USMF", "dev/1#?x") { ["Json"] = "{\"CountId\":\"C-1\"}" }, default).Wait();
        _tables.UpsertAsync("UsedNonces", new TableEntity("b", "n"), default).Wait(); // not ours: not backed up
        _hub.PutAsync("feedback/F1/shot.png", [1, 2, 3], "image/png", default).Wait();
        _hub.PutAsync("feedback/F2/shot.png", [1, 2, 3], "image/png", default).Wait(); // same bytes: stored once
        _hub.PutAsync("work/D1.json", "{\"a\":1}"u8.ToArray(), "application/json", default).Wait();
    }

    private static void SameRow(TableEntity a, TableEntity b)
    {
        Assert.Equal((a.PartitionKey, a.RowKey), (b.PartitionKey, b.RowKey));
        var keys = a.Keys.Where(k => k is not ("odata.etag" or "Timestamp")).Order().ToList();
        Assert.Equal(keys, b.Keys.Where(k => k is not ("odata.etag" or "Timestamp")).Order().ToList());
        foreach (var k in keys)
        {
            if (a[k] is byte[] x) Assert.Equal(x, Assert.IsType<byte[]>(b[k]));
            else if (a[k] is DateTimeOffset t) Assert.Equal(t, Assert.IsType<DateTimeOffset>(b[k]));
            else Assert.Equal(a[k], b[k]);
        }
    }

    [Fact]
    public void Row_line_round_trips_every_column_type()
    {
        var row = Typed("p'k", "r/k");
        var back = BackupService.ParseRow(BackupService.RowLine(row));
        SameRow(row, back);
        Assert.IsType<long>(back["Big"]);
        Assert.IsType<int>(back["Version"]);
        Assert.Equal(0.1 + 0.2, back["Ratio"]);
    }

    [Fact]
    public async Task Backup_writes_every_Hsmo_table_the_hub_files_once_and_a_manifest_last()
    {
        Seed();
        var m = await Service().RunAsync(default);

        Assert.Equal("2026-12-01", m.Date);
        Assert.Equal(new Dictionary<string, int> { ["HsmoCounts"] = 1, ["HsmoUsers"] = 2 }, m.Tables);
        Assert.Equal((3, 2), (m.Files, m.NewFiles));
        var paths = await _backup.ListAsync("", default);
        Assert.Contains("2026-12-01/tables/HsmoUsers.jsonl.gz", paths);
        Assert.Contains("2026-12-01/manifest.json", paths);
        Assert.DoesNotContain(paths, p => p.Contains("UsedNonces"));
        Assert.Equal(2, paths.Count(p => p.StartsWith("files/")));
        Assert.Equal(["2026-12-01"], await Service().DatesAsync(default));

        // Next day: nothing new in the hub, so no new content files.
        _now = _now.AddDays(1);
        var m2 = await Service().RunAsync(default);
        Assert.Equal(0, m2.NewFiles);
        Assert.Equal(["2026-12-01", "2026-12-02"], await Service().DatesAsync(default));
    }

    [Fact]
    public async Task Restore_merge_puts_rows_back_and_keeps_new_ones_replace_makes_the_table_the_backup()
    {
        Seed();
        await Service().RunAsync(default);
        var users = _tables.Table("HsmoUsers");
        var original = users[("C1", "002")];

        // The damage: a row changed, a row deleted, a row added.
        await _tables.UpsertAsync("HsmoUsers", new TableEntity("C1", "002") { ["Json"] = "broken" }, default);
        await _tables.DeleteAsync("HsmoUsers", "C1", "003", default);
        await _tables.UpsertAsync("HsmoUsers", new TableEntity("C1", "004") { ["Json"] = "new" }, default);
        _now = _now.AddHours(5);

        var merge = await Service().RestoreTableAsync("2026-12-01", "HsmoUsers", "merge", default);
        Assert.Equal((2, 0), (merge.Restored, merge.Removed));
        SameRow(original, users[("C1", "002")]);
        Assert.True(users.ContainsKey(("C1", "003")));
        Assert.True(users.ContainsKey(("C1", "004")));
        // The table before the restore was kept.
        Assert.NotNull(await _backup.GetAsync(merge.SafetyCopy, default));
        Assert.StartsWith("restores/20261201-0710", merge.SafetyCopy);

        var replace = await Service().RestoreTableAsync("2026-12-01", "HsmoUsers", "REPLACE", default);
        Assert.Equal((2, 1), (replace.Restored, replace.Removed));
        Assert.Equal([("C1", "002"), ("C1", "003")], users.Keys.ToList());
        // Other tables untouched.
        Assert.Single(_tables.Table("HsmoCounts"));
    }

    [Fact]
    public async Task Restore_refuses_unknown_dates_tables_modes_and_unfinished_backups()
    {
        Seed();
        await Service().RunAsync(default);
        var s = Service();
        Assert.Equal("NO_BACKUP", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("2026-11-30", "HsmoUsers", "merge", default))).Code);
        Assert.Equal("NO_BACKUP", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("../x", "HsmoUsers", "merge", default))).Code);
        Assert.Equal("BAD_TABLE", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("2026-12-01", "UsedNonces", "merge", default))).Code);
        Assert.Equal("NO_TABLE", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("2026-12-01", "HsmoDevices", "merge", default))).Code);
        Assert.Equal("BAD_MODE", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("2026-12-01", "HsmoUsers", "wipe", default))).Code);

        // A backup stopped part way (no manifest) is not offered.
        await _backup.DeleteAsync("2026-12-01/manifest.json", default);
        Assert.Empty(await s.DatesAsync(default));
        Assert.Equal("NO_BACKUP", (await Assert.ThrowsAsync<BackupException>(() => s.RestoreTableAsync("2026-12-01", "HsmoUsers", "merge", default))).Code);
    }

    [Fact]
    public async Task Hub_files_restore_puts_back_missing_files_and_overwrites_only_when_asked()
    {
        Seed();
        await Service().RunAsync(default);
        await _hub.DeleteAsync("feedback/F1/shot.png", default);
        await _hub.PutAsync("work/D1.json", "changed"u8.ToArray(), "application/json", default);

        Assert.Equal(1, await Service().RestoreHubFilesAsync("2026-12-01", overwrite: false, default));
        var f1 = (await _hub.GetAsync("feedback/F1/shot.png", default))!.Value;
        Assert.Equal("image/png", f1.ContentType);
        Assert.Equal(new byte[] { 1, 2, 3 }, f1.Data);
        Assert.Equal("changed"u8.ToArray(), (await _hub.GetAsync("work/D1.json", default))!.Value.Data);

        Assert.Equal(3, await Service().RestoreHubFilesAsync("2026-12-01", overwrite: true, default));
        Assert.Equal("{\"a\":1}"u8.ToArray(), (await _hub.GetAsync("work/D1.json", default))!.Value.Data);
    }

    [Fact]
    public async Task Retention_drops_old_dates_and_their_unused_files_but_never_the_newest_backup()
    {
        Seed();
        await Service(keep: 3).RunAsync(default);                      // 1 Dec: files A (1,2,3) and B
        await _hub.DeleteAsync("feedback/F1/shot.png", default);
        await _hub.DeleteAsync("feedback/F2/shot.png", default);
        _now = _now.AddDays(5);
        await Service(keep: 3).RunAsync(default);                      // 6 Dec: only B; 1 Dec is past 3 days
        Assert.Equal(["2026-12-06"], await Service(keep: 3).DatesAsync(default));
        Assert.Empty(await _backup.ListAsync("2026-12-01/", default));
        Assert.Single(await _backup.ListAsync("files/", default));   // A went with 1 Dec

        // Backups failing for weeks: the last good one stays whatever its age.
        _now = _now.AddDays(40);
        Assert.Equal(0, await Service(keep: 3).RetainAsync(default));
        Assert.Equal(["2026-12-06"], await Service(keep: 3).DatesAsync(default));
        Assert.Single(await _backup.ListAsync("files/", default));
    }

    [Fact]
    public async Task Admin_actions_list_run_and_restore()
    {
        Seed();
        var s = Service();
        var (st, run) = await BackupAdmin.HandleAsync(s, "POST", "run", "", default);
        Assert.Equal(200, st);
        Assert.Equal(2, run["result"]!["tables"]!["HsmoUsers"]!.GetValue<int>());

        var (_, list) = await BackupAdmin.HandleAsync(s, "GET", "backups", "", default);
        Assert.Equal("2026-12-01", list["backups"]![0]!["date"]!.GetValue<string>());
        Assert.Equal(35, list["keepDays"]!.GetValue<int>());

        var (st2, r) = await BackupAdmin.HandleAsync(s, "POST", "restore-table", "{\"date\":\"2026-12-01\",\"table\":\"HsmoCounts\"}", default);
        Assert.Equal((200, "merge"), (st2, r["result"]!["mode"]!.GetValue<string>()));
        var (st3, bad) = await BackupAdmin.HandleAsync(s, "POST", "restore-table", "{\"date\":\"2026-12-01\",\"table\":\"HsmoX\",\"mode\":\"merge\"}", default);
        Assert.Equal((400, "NO_TABLE"), (st3, bad["errorCode"]!.GetValue<string>()));
        Assert.Equal(400, (await BackupAdmin.HandleAsync(s, "POST", "restore-table", "[1]", default)).Status);
        Assert.Equal(404, (await BackupAdmin.HandleAsync(s, "GET", "run", "", default)).Status);
        var (_, files) = await BackupAdmin.HandleAsync(s, "POST", "restore-files", "{\"date\":\"2026-12-01\"}", default);
        Assert.Equal(0, files["result"]!["restored"]!.GetValue<int>());
    }

    [Fact]
    public async Task Backup_and_restore_on_Azurite()
    {
        var tablesConn = Environment.GetEnvironmentVariable("AZURITE_TABLES");
        var blobsConn = Environment.GetEnvironmentVariable("AZURITE_BLOBS");
        if (string.IsNullOrEmpty(tablesConn) || string.IsNullOrEmpty(blobsConn)) return;
        var run = Guid.NewGuid().ToString("N")[..8];
        var service = new TableServiceClient(tablesConn);
        var table = "HsmoBackupTest" + run;
        await service.GetTableClient(table).CreateIfNotExistsAsync();
        var row = Typed("C1", "dev/1#?\\~x");
        row["Long"] = new string('x', 30_000);
        await service.GetTableClient(table).UpsertEntityAsync(row);
        var hub = new AzureBackupFiles(new BlobContainerClient(blobsConn, "hub-" + run));
        await hub.PutAsync("feedback/F1/a.png", [9, 8, 7], "image/png", default);
        var backup = new AzureBackupFiles(new BlobContainerClient(blobsConn, "bk-" + run));
        var s = new BackupService(new AzureBackupTables(service), hub, backup, NullLogger.Instance, 35, () => _now);
        try
        {
            var m = await s.RunAsync(default);
            Assert.Equal(1, m.Tables[table]);
            await service.GetTableClient(table).DeleteEntityAsync("C1", row.RowKey);
            await service.GetTableClient(table).UpsertEntityAsync(new TableEntity("C1", "extra"));
            await hub.DeleteAsync("feedback/F1/a.png", default);

            var r = await s.RestoreTableAsync(m.Date, table, "replace", default);
            Assert.Equal((1, 1), (r.Restored, r.Removed));
            var back = (await service.GetTableClient(table).GetEntityAsync<TableEntity>("C1", row.RowKey)).Value;
            SameRow(row, back);
            Assert.Equal(1, await s.RestoreHubFilesAsync(m.Date, false, default));
            Assert.Equal(new byte[] { 9, 8, 7 }, (await hub.GetAsync("feedback/F1/a.png", default))!.Value.Data);
        }
        finally
        {
            await service.DeleteTableAsync(table);
            await new BlobContainerClient(blobsConn, "hub-" + run).DeleteIfExistsAsync();
            await new BlobContainerClient(blobsConn, "bk-" + run).DeleteIfExistsAsync();
        }
    }
}
