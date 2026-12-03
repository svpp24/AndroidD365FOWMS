// Operations > Handheld data (Hub/HandheldSync.cs): per-kind settings, the plan a device is sent,
// and the fleet's last and next sync per kind.
using HsMobileOps.TokenFunction.Hub;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class HandheldSyncTests
{
    private static HubStores Stores() => HubStores.InMemory();

    [Fact]
    public async Task Defaults_until_saved_and_saved_values_after()
    {
        var stores = Stores();
        var sync = new HandheldSync(stores);
        var first = await sync.SettingsAsync("BSP", default);
        Assert.Equal(new HandheldSyncSetting("ITEMS", 120, 24, true), first.Single(s => s.Kind == "ITEMS"));
        Assert.Equal(15, first.Single(s => s.Kind == "COUNTS").SyncMinutes);

        Assert.Null(await sync.SaveAsync("bsp", [new("COUNTS", 30, 5, true), new("ITEMS", 60, 12, false)], default));
        var saved = await sync.SettingsAsync("BSP", default);
        // A kind with no separate full sync keeps none.
        Assert.Equal(new HandheldSyncSetting("COUNTS", 30, 0, false), saved.Single(s => s.Kind == "COUNTS"));
        Assert.Equal(new HandheldSyncSetting("ITEMS", 60, 12, false), saved.Single(s => s.Kind == "ITEMS"));
    }

    [Theory]
    [InlineData("COUNTS", 5, 0)]
    [InlineData("ITEMS", 120, -1)]
    [InlineData("NOPE", 60, 0)]
    public async Task Out_of_range_is_refused(string kind, int minutes, int fullHours)
    {
        var sync = new HandheldSync(Stores());
        Assert.NotNull(await sync.SaveAsync("BSP", [new(kind, minutes, fullHours, false)], default));
    }

    [Fact]
    public async Task Plan_marks_only_kinds_the_menus_use()
    {
        var stores = Stores();
        var sync = new HandheldSync(stores);
        // No menus: every module shows on the handheld, so every kind is used.
        Assert.All((await sync.PlanAsync("BSP", default)).Select(n => n!["Used"]!.GetValue<bool>()), Assert.True);

        await stores.Menus.SaveAsync("BSP", "COUNT", new HubMenu { MenuId = "COUNT", Name = "Counting", Lines = [new() { LineNum = 1, Module = "INVENTORY_COUNT" }] }, default);
        var used = (await sync.PlanAsync("BSP", default)).ToDictionary(n => n!["Kind"]!.GetValue<string>(), n => n!["Used"]!.GetValue<bool>());
        Assert.True(used["ITEMS"]);
        Assert.True(used["COUNTS"]);
        Assert.False(used["VENDORS"]);
        Assert.False(used["PURCHASE_ORDERS"]);
        Assert.False(used["TRANSFERS"]);

        // Switched off for every version: as if not on the menu.
        await stores.Switches.SaveAsync(HubStores.SwitchPk, "INVENTORY_COUNT", new ModuleSwitch { Module = "INVENTORY_COUNT", Disabled = true }, default);
        used = (await sync.PlanAsync("BSP", default)).ToDictionary(n => n!["Kind"]!.GetValue<string>(), n => n!["Used"]!.GetValue<bool>());
        Assert.False(used["COUNTS"]);
    }

    [Fact]
    public async Task Status_gives_the_oldest_last_the_soonest_next_and_who_is_behind()
    {
        var now = DateTimeOffset.Parse("2026-12-03T11:00:00Z");
        var stores = Stores();
        var sync = new HandheldSync(stores, () => now);
        async Task Report(string device, string json) =>
            await stores.CheckIns.SaveAsync(HubStores.CheckInPk, device, new DeviceCheckIn { DeviceId = device, Company = "BSP", LastCheckIn = now, SyncKindsJson = json }, default);
        await Report("a", """[{"Kind":"COUNTS","LastUtc":"2026-12-03T10:41:00Z","NextUtc":"2026-12-03T10:56:00Z","Rows":2,"Ok":true}]""");
        await Report("b", """[{"Kind":"COUNTS","LastUtc":"2026-12-03T10:30:00Z","NextUtc":"2026-12-03T10:45:00Z","Rows":2,"Ok":true}]""");
        await Report("c", """[{"Kind":"COUNTS","LastUtc":"2026-12-02T14:57:00Z","NextUtc":"2026-12-02T15:12:00Z","Rows":2,"Ok":false}]""");

        var counts = (await sync.StatusAsync("BSP", new Dictionary<string, string> { ["c"] = "HONOR DNY-NX9" }, default)).Single(r => r.Kind == "COUNTS");
        Assert.Equal(3, counts.Devices);
        Assert.Equal(2, counts.UpToDate);
        Assert.StartsWith("2026-12-02T14:57", counts.LastSyncUtc);
        Assert.StartsWith("2026-12-02T15:12", counts.NextSyncUtc);
        Assert.Equal("HONOR DNY-NX9", Assert.Single(counts.Behind).Name);
        Assert.Equal(0, (await sync.StatusAsync("BSP", new Dictionary<string, string>(), default)).Single(r => r.Kind == "VENDORS").Devices);
    }
}
