// The hub's stores against Azurite. Run only when AZURITE_TABLES (and, for blobs, AZURITE_BLOBS) is
// set - a connection string to azurite-table / azurite-blob; otherwise they pass without doing anything.
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Users;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class TableHubTests
{
    [Fact]
    public async Task Rows_keep_ETags_long_values_odd_keys_and_filter_columns()
    {
        var conn = Environment.GetEnvironmentVariable("AZURITE_TABLES");
        if (string.IsNullOrEmpty(conn)) return;
        var stores = HubStores.OnTables(new TableServiceClient(conn), new MemoryBlobs());
        var pk = "T" + Guid.NewGuid().ToString("N")[..8];
        var odd = "dev/1#?\\~x";
        var tag = await stores.Devices.SaveAsync(pk, odd, new HubDevice { DeviceId = odd, Name = new string('n', 70_000) }, default, "");
        var row = (await stores.Devices.GetAsync(pk, odd, default))!;
        Assert.Equal((odd, 70_000, tag), (row.Rk, row.Value.Name.Length, row.ETag));
        await Assert.ThrowsAsync<ConcurrencyException>(() => stores.Devices.SaveAsync(pk, odd, row.Value, default, ""));     // already there
        await stores.Devices.SaveAsync(pk, odd, row.Value, default, row.ETag);
        await Assert.ThrowsAsync<ConcurrencyException>(() => stores.Devices.SaveAsync(pk, odd, row.Value, default, row.ETag)); // stale
        Assert.Equal(odd, (await stores.Devices.ListAsync(pk, default)).Single().Rk);
        await stores.Devices.DeleteAsync(pk, odd, default);
        await stores.Devices.DeleteAsync(pk, odd, default);
        Assert.Null(await stores.Devices.GetAsync(pk, odd, default));

        await stores.SignInLog.SaveAsync(pk, "s1", new SignInLogEntry { SessionId = "s1", DeviceId = "dev-o'1", UserName = "002" }, default);
        await stores.SignInLog.SaveAsync(pk, "s2", new SignInLogEntry { SessionId = "s2", DeviceId = "dev-2", UserName = "002" }, default);
        Assert.Equal("s1", (await stores.SignInLog.ListAsync(null, default, "DeviceId", "dev-o'1")).Single().Rk);
        Assert.Equal(2, (await stores.SignInLog.ListAsync(pk, default)).Count);
        await stores.Menus.SaveAsync(pk, "", new HubMenu { MenuId = "", Name = "blank key" }, default);
        Assert.Equal("", (await stores.Menus.ListAsync(pk, default)).Single().Rk);
    }

    [Fact]
    public async Task Users_keep_every_hub_field_on_table_storage()
    {
        var conn = Environment.GetEnvironmentVariable("AZURITE_TABLES");
        if (string.IsNullOrEmpty(conn)) return;
        var dir = new UserDirectory(new TableUserStore(new TableServiceClient(conn)));
        var co = "H" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var u = new HubUser
        {
            Company = co, UserId = "U1", Name = "One", Active = true, MenuId = "MAIN", IsSupervisor = true, MaxOverPercent = 2.5m,
            Warehouses = ["S0104"], Sites = new() { ["S0104"] = "SITE1" }, Modules = [new() { Module = "PO_CREATE", Allowed = false }],
        };
        UserDirectory.SetPin(u, "pass1234");
        await dir.SaveAsync(u, default);
        var back = (await dir.GetAsync(co, "u1", default))!;
        Assert.Equal(("MAIN", true, 2.5m, "SITE1", false), (back.MenuId, back.IsSupervisor, back.MaxOverPercent, back.Sites["S0104"], back.Modules[0].Allowed));
        Assert.True(UserDirectory.Verify("pass1234", back));
    }

    [Fact]
    public async Task Blobs_on_azurite()
    {
        var conn = Environment.GetEnvironmentVariable("AZURITE_BLOBS");
        if (string.IsNullOrEmpty(conn)) return;
        var blobs = new AzureBlobs(new BlobContainerClient(conn, AzureBlobs.ContainerName));
        var path = $"feedback/{Guid.NewGuid():N}/1.jpg";
        await blobs.PutAsync(path, [0xFF, 0xD8, 1], "image/jpeg", default);
        var f = (await blobs.GetAsync(path, default))!.Value;
        Assert.Equal((3, "image/jpeg"), (f.Data.Length, f.ContentType));
        await blobs.DeleteAsync(path, default);
        Assert.Null(await blobs.GetAsync(path, default));
    }
}
