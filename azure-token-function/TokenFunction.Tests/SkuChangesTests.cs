// Item changes by row version and the change log (docs/row-version-sync-plan.md, phase 4, 16 Dec 2026).
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction;
using HsMobileOps.TokenFunction.Sku;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public partial class SkuCacheTests
{
    private const string Old = "2026-11-01T00:00:00"; // a modified date no read by date would ask for

    /// <summary>A company switched to row versions, its full read done: the mark is 1000.</summary>
    private async Task<World> Switched(int items = 12, int pageSize = 5)
    {
        var w = New(items, pageSize: pageSize);
        w.Fake.Versions = [];
        await w.Builder.SetMethodAsync(D365, "BSP", true, "test", default);
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        return w;
    }

    private static async Task<SkuBase> Base(World w) => (await w.Store.ReadAsync<SkuBase>(Root + "/base.json", default))!;
    private static async Task<SyncState> Sync(World w) => (await w.Store.ReadAsync<SyncState>(Root + "/rowversion-sync.json", default))!;

    /// <summary>The timer's run 5 minutes later.</summary>
    private async Task Tick(World w, long safePoint, int minutes = 5)
    {
        _now += TimeSpan.FromMinutes(minutes);
        w.Fake.Now = SkuStore.D365Time(_now);
        w.Fake.SafePoint = safePoint;
        w.Fake.Calls.Clear();
        await w.Builder.RunAsync(D365, TimeSpan.FromMinutes(1), default);
    }

    private static void Change(World w, long version, string item, string name, bool active = true, string table = "INVENTTABLE")
    {
        w.Fake.Items[item] = (name, active, "Food", Old);
        w.Fake.Versions!.Add((version, table, item));
    }

    private async Task<(List<string> Ids, JsonObject Answer, int Asked)> Pages(World w, string feed, DateTimeOffset since, string warehouse = "ZZZ", int size = 100, string first = "")
    {
        var ids = new List<string>();
        w.Fake.Calls.Clear();
        JsonObject a;
        var after = first;
        do
        {
            a = (await w.Cache.HandleAsync(D365, "getSkuPage", Req(warehouse, ("Feed", feed), ("AfterKey", after), ("ChangedSinceUtc", SkuStore.D365Time(since)), ("PageSize", size.ToString())), default))!;
            Assert.True(a["Success"]!.GetValue<bool>(), a.ToJsonString());
            ids.AddRange(JsonNode.Parse(a["RowsJson"]!.ToString())!.AsArray().Select(r => r![0]!.ToString()));
            after = a["NextKey"]!.ToString();
        } while (a["HasMore"]!.GetValue<bool>());
        return (ids, a, w.Fake.Calls.Count);
    }

    [Fact]
    public async Task By_row_version_nothing_changed_writes_nothing_and_asks_twice()
    {
        var w = await Switched();
        Assert.Equal((1000L, false), ((await Base(w)).RowVersionPoint, (await Base(w)).LogAll));
        await Tick(w, 1100, 31);  // also the store lists and the hub's list, every 30 minutes
        var before = (await w.Files.ListAsync(Root + "/", default)).ToDictionary(f => f.Path, f => f.Written);
        await Tick(w, 1200);
        Assert.Equal(["CHANGEPOINT", "CHANGEDITEMS"], w.Fake.Calls.Select(c => c.Feed).Where(f => f.StartsWith("CHANGE")));
        Assert.Equal("1100..1200", w.Fake.Calls.Last(c => c.Feed == "CHANGEDITEMS").Request["AfterKey"]!.ToString());
        Assert.DoesNotContain(w.Fake.Calls, c => c.Feed is "ITEMS" or "BARCODES" or "ITEMKEYS");
        var written = (await w.Files.ListAsync(Root + "/", default)).Where(f => !before.TryGetValue(f.Path, out var t) || t != f.Written).Select(f => f.Path).ToList();
        Assert.DoesNotContain(written, p => p.Contains("/parts/") || p.Contains("/manifest/") || p.EndsWith("/base.json") || p.Contains("/log/"));
    }

    [Fact]
    public async Task By_row_version_a_change_the_dates_miss_arrives_and_only_its_files_are_written()
    {
        var w = await Switched(11_000, 5000); // three files of items
        await Tick(w, 1100, 31);
        var before = await Base(w);
        Assert.Equal(3, before.Parts["ITEMS"].Count);
        Change(w, 1150, "I03", "Renamed");
        await Tick(w, 1200);
        var after = await Base(w);
        Assert.Equal(1200, after.RowVersionPoint);
        Assert.Single(after.Parts["ITEMS"], p => before.Parts["ITEMS"].All(o => o.Id != p.Id));
        Assert.Equal(before.Parts["BARCODES"], after.Parts["BARCODES"]);
        Assert.Equal(Enumerable.Range(1, after.Parts["ITEMS"].Count), after.Parts["ITEMS"].Select(p => p.Part));
        var rows = await Download(w, "AAC");
        Assert.Equal("Renamed", rows["ITEMS"].Single(r => r[0]!.ToString() == "I03")[1]!.ToString());
        Assert.Equal(11_000, (await Download(w, "ZZZ"))["ITEMS"].Count);
        Assert.Equal("Renamed (full name)", (await Look(w, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "I03" }))["ItemName"]!.ToString());
        Assert.Equal("Item 4 (full name)", (await Look(w, "HSMobileOpsItemSvc/getItem", new { DataAreaId = "bsp", ItemId = "I04" }))["ItemName"]!.ToString());
        var run = (await Sync(w)).Log[0];
        Assert.Equal((1, 1, ""), (run.Items, run.Rows, run.Error));
        Assert.All(w.Fake.Calls.Where(c => c.Feed is "ITEMS" or "UNITS" or "ITEMINFO"), c => Assert.Equal("[\"I03\"]", c.Request["ItemIdsJson"]!.ToString()));
    }

    [Fact]
    public async Task By_row_version_a_store_without_the_item_is_not_cut_again()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        async Task<string> Built(string wh) => SkuStore.FilesOf(await w.Cache.HandleAsync(D365, "getSkuSnapshot", Req(wh), default))[0].Id.ToString();
        var (aac, aae) = (await Built("AAC"), await Built("AAE"));
        Change(w, 1150, "I10", "Only in A2");
        await Tick(w, 1200);
        Assert.Equal(aac, await Built("AAC"));
        Assert.NotEqual(aae, await Built("AAE"));
        Assert.Contains((await Download(w, "AAE"))["ITEMS"], r => r[1]!.ToString() == "Only in A2");
    }

    [Fact]
    public async Task By_row_version_stopped_blocked_moved_new_and_unchanged_rows()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        Change(w, 1101, "I04", "Item 4", active: false);
        w.Fake.Barcodes[105] = ("B05", "I05", true, Old);
        w.Fake.Versions!.Add((1102, "INVENTITEMBARCODE", "I05"));
        w.Fake.Barcodes[106] = ("B06", "I07", false, Old);
        w.Fake.Versions.Add((1103, "INVENTITEMBARCODE", "I07"));
        Change(w, 1104, "I99", "Brand new");
        w.Fake.Barcodes[900] = ("B99", "I99", false, Old);
        w.Fake.Variants[900] = ("I99", "XL");
        w.Fake.Versions.Add((1105, "INVENTTABLEMODULE", "I08")); // a price: nothing the copy holds
        await Tick(w, 1200);
        var rows = await Download(w, "ZZZ");
        Assert.DoesNotContain("I04", Ids(rows, "ITEMS"));
        Assert.Contains("I99", Ids(rows, "ITEMS"));
        Assert.DoesNotContain("B05", Ids(rows, "BARCODES"));
        Assert.Equal("I07", rows["BARCODES"].Single(r => r[0]!.ToString() == "B06")[1]!.ToString());
        Assert.Contains(rows["VARIANTS"], r => r[0]!.ToString() == "I99");
        Assert.Equal(3, rows["VARIANTS"].Count);
        Assert.Equal("I05", (await Look(w, "HSMobileOpsItemSvc/getBarcode", new { DataAreaId = "bsp", Barcode = "B05" }))["ItemId"]!.ToString());
        Assert.Equal("I07", (await Look(w, "HSMobileOpsItemSvc/getBarcode", new { DataAreaId = "bsp", Barcode = "B06" }))["ItemId"]!.ToString());
        // The handhelds: the stopped item and the blocked barcode too, not the item whose price moved. No D365FO call.
        var items = await Pages(w, "ITEMS", _now.AddMinutes(-10));
        Assert.Equal(["I04", "I99"], items.Ids.Order());
        Assert.Equal(0, items.Asked);
        Assert.Equal(["B05", "B06", "B99"], (await Pages(w, "BARCODES", _now.AddMinutes(-10), first: "0")).Ids.Order());
    }

    [Fact]
    public async Task Change_pages_from_the_log_page_by_page_by_store_and_with_categories()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        var t0 = _now;
        for (var i = 1; i <= 5; i++) Change(w, 1100 + i, $"I0{i}", "First");
        await Tick(w, 1200);
        Change(w, 1201, "I02", "Second");
        Change(w, 1202, "I10", "Second");
        await Tick(w, 1300);
        var all = await Pages(w, "ITEMS", t0, size: 2);
        Assert.Equal(["I01", "I02", "I03", "I04", "I05", "I02", "I10"], all.Ids); // the newest last: it wins
        Assert.Equal(0, all.Asked);
        Assert.Equal(["I01", "I02", "I03", "I04", "I02"], (await Pages(w, "ITEMS", t0, "AAC", 2)).Ids);
        Assert.Equal("AAC", (await Pages(w, "ITEMS", t0, "AAC")).Answer["Scope"]!.ToString());
        Assert.Equal(["I02", "I10"], (await Pages(w, "ITEMS", _now.AddMinutes(-1))).Ids);
        Assert.Equal(["I02", "I10"], (await Pages(w, "CATEGORIES", _now.AddMinutes(-1), first: "0")).Ids);
        // Next time the handheld asks from the last check, so what is found later is never skipped.
        Assert.Equal(SkuStore.D365Time(_now), all.Answer["ServerUtc"]!.ToString());
        // Variants are asked after the last one known: up to date, D365FO is not asked.
        var v = await Pages(w, "VARIANTS", _now, first: "501");
        Assert.Equal((0, 0, "501"), (v.Ids.Count, v.Asked, v.Answer["NextKey"]!.ToString()));
        Assert.Equal(1, (await Pages(w, "VARIANTS", _now, first: "500")).Asked);
    }

    [Fact]
    public async Task Change_pages_come_from_D365FO_when_the_log_cannot_answer()
    {
        var w = await Switched();
        // Older than the log (the full read it started with brought more than is logged).
        Assert.True((await Pages(w, "ITEMS", _now.AddDays(-1))).Asked > 0);
        await Tick(w, 1100, 31);
        Change(w, 1101, "I01", "X");
        Change(w, 1102, "I02", "X");
        await Tick(w, 1200);
        var since = _now.AddMinutes(-10);
        Assert.Equal(0, (await Pages(w, "ITEMS", since)).Asked);
        var first = await w.Cache.HandleAsync(D365, "getSkuPage", Req("ZZZ", ("Feed", "ITEMS"), ("ChangedSinceUtc", SkuStore.D365Time(since)), ("PageSize", "1")), default);
        Assert.StartsWith("log:", first!["NextKey"]!.ToString());
        // Switched back part way through: D365FO's pages from the first, with no key of ours.
        await w.Builder.SetMethodAsync(D365, "BSP", false, "test", default);
        var rest = await Pages(w, "ITEMS", since, first: first["NextKey"]!.ToString());
        Assert.True(rest.Asked > 0);
        Assert.Equal("", w.Fake.Calls[0].Request["AfterKey"]!.ToString());
        // Not checked for 20 minutes (D365FO away): not answered as if nothing changed.
        await w.Builder.SetMethodAsync(D365, "BSP", true, "test", default);
        _now += TimeSpan.FromMinutes(25);
        Assert.True((await Pages(w, "ITEMS", since)).Asked > 0);
    }

    [Fact]
    public async Task Full_and_dated_reads_leave_the_mark_so_handhelds_still_get_what_changed()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        var t0 = _now;
        // Changed just before a full read: the copy has it from that read, the log from the next check.
        Change(w, 1150, "I03", "Before the full read");
        w.Fake.SafePoint = 1200;
        _now += TimeSpan.FromMinutes(1);
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        Assert.Equal((1000L, true), ((await Base(w)).RowVersionPoint, (await Base(w)).LogAll));
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Before the full read");
        await Tick(w, 1300);
        Assert.Equal((1300L, false), ((await Base(w)).RowVersionPoint, (await Base(w)).LogAll));
        Assert.Contains("I03", (await Pages(w, "ITEMS", t0)).Ids);

        // Row versions off for a while: the read goes by date, and catches up afterwards.
        await Tick(w, 0);
        Assert.False((await Sync(w)).Usable);
        Change(w, 1350, "I05", "Missed by date");
        _now += TimeSpan.FromHours(1);
        w.Fake.Now = SkuStore.D365Time(_now);
        await w.Builder.AskAsync(D365, "BSP", "incremental", "", "test", default);
        await RunAll(w);
        Assert.DoesNotContain((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Missed by date");
        await Tick(w, 1400);
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Missed by date");
    }

    [Fact]
    public async Task The_scheduled_read_by_row_version_removes_what_was_deleted()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        w.Fake.Items.Remove("I02");
        w.Fake.Barcodes.Remove(102);
        w.Fake.Barcodes.Remove(103); // only the barcode of I03
        Change(w, 1150, "I06", "Six");
        _now += TimeSpan.FromMinutes(5);
        w.Fake.SafePoint = 1200;
        w.Fake.Calls.Clear();
        await w.Builder.AskAsync(D365, "BSP", "incremental", "", "test", default);
        await RunAll(w);
        Assert.DoesNotContain(w.Fake.Calls, c => c.Request["ChangedSinceUtc"]!.ToString().Length > 0);
        var rows = await Download(w, "AAC");
        Assert.Equal(["I01", "I03", "I04"], Ids(rows, "ITEMS"));
        Assert.Equal(["B01", "B04"], Ids(rows, "BARCODES"));
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Six");
        Assert.Equal("", (await Look(w, "HSMobileOpsItemSvc/getBarcode", new { DataAreaId = "bsp", Barcode = "B03" }))["ItemId"]!.ToString());
        Assert.Equal((1200L, true), ((await Base(w)).RowVersionPoint, (await Base(w)).LastIncrementalUtc.Length > 0));
    }

    [Fact]
    public async Task An_empty_answer_removes_nothing()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        w.Fake.Versions!.Add((1150, "INVENTTABLE", "GONE"));
        await Tick(w, 1200);
        var rows = await Download(w, "ZZZ");
        Assert.Equal((12, 12, 2), (rows["ITEMS"].Count, rows["BARCODES"].Count, rows["VARIANTS"].Count));
        Assert.Equal(1200, (await Base(w)).RowVersionPoint);
    }

    [Fact]
    public async Task Too_many_changes_or_a_replaced_database_bring_a_full_read_and_a_new_mark()
    {
        var w = await Switched(); // at most 8 items by number here
        await Tick(w, 1100, 31);
        var t0 = _now;
        for (var i = 1; i <= 12; i++) Change(w, 1100 + i, $"I{i:D2}", "Imported");
        await Tick(w, 1200);
        Assert.Contains(w.Fake.Calls, c => c.Feed == "ITEMS" && !c.Request.ContainsKey("ItemIdsJson"));
        Assert.Equal((1200L, false), ((await Base(w)).RowVersionPoint, (await Base(w)).LogAll));
        Assert.All((await Download(w, "ZZZ"))["ITEMS"], r => Assert.Equal("Imported", r[1]!.ToString()));
        Assert.True((await Pages(w, "ITEMS", t0)).Asked > 0); // not in the log: D365FO by date, as before
        await Tick(w, 1250);
        Assert.DoesNotContain(w.Fake.Calls, c => c.Feed == "ITEMS"); // no second full read

        w.Fake.Database = "2026-12-05T00:00:00";
        w.Fake.Items["I01"] = ("Restored", true, "Food", Old);
        await Tick(w, 700, 61);
        Assert.Equal((700L, "2026-12-05T00:00:00"), ((await Base(w)).RowVersionPoint, (await Base(w)).RowVersionDatabase));
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Restored");
    }

    [Fact]
    public async Task Stopped_part_way_the_same_changes_are_read_again()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        Change(w, 1150, "I03", "Late");
        w.Fake.Before = feed => { if (feed == "BARCODES/items") throw new ThrottledException(30); };
        await Tick(w, 1200);
        Assert.Equal(1000, (await Base(w)).RowVersionPoint);
        Assert.DoesNotContain((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Late");
        w.Fake.Before = null;
        await Tick(w, 1300); // carries on with the read stopped
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "Late");
        Assert.Equal(1200, (await Base(w)).RowVersionPoint);
        Assert.Equal(["I03"], (await Pages(w, "ITEMS", _now.AddMinutes(-1))).Ids);
    }

    [Fact]
    public async Task A_standard_conversion_reads_every_items_units()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        w.Fake.Versions!.Add((1150, "UNITOFMEASURECONVERSION", ""));
        await Tick(w, 1200);
        Assert.Contains(w.Fake.Calls, c => c.Feed == "UNITS" && !c.Request.ContainsKey("ItemIdsJson"));
        Assert.DoesNotContain(w.Fake.Calls, c => c.Feed == "ITEMS");
        Assert.Equal(12, (await Download(w, "ZZZ"))["UNITS"].Count);
    }

    [Fact]
    public async Task An_older_D365FO_keeps_to_the_dates()
    {
        var w = New(); // knows no row version feeds
        await w.Builder.SetMethodAsync(D365, "BSP", true, "test", default);
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        await Tick(w, 1100, 31);
        Assert.Contains("CHANGEPOINT", (await Sync(w)).Message);
        _now += TimeSpan.FromHours(1);
        w.Fake.Now = SkuStore.D365Time(_now);
        w.Fake.Items["I03"] = ("By date", true, "Food", SkuStore.D365Time(_now.AddMinutes(-5)));
        await w.Builder.AskAsync(D365, "BSP", "incremental", "", "test", default);
        await RunAll(w);
        Assert.Contains((await Download(w, "ZZZ"))["ITEMS"], r => r[1]!.ToString() == "By date");
        Assert.True((await Pages(w, "ITEMS", _now.AddMinutes(-30))).Asked > 0);
    }

    [Fact]
    public async Task The_Inventory_hubs_items_only_and_an_item_put_on_its_list_arrives()
    {
        var w = New();
        w.Fake.Versions = [];
        w.Fake.HubStores = "AAC";
        w.Fake.Assortments["HUB"] = [(20, "I01", "2026-01-01", "2154-12-31"), (21, "I02", "2026-01-01", "2154-12-31")];
        w.Fake.Stores["~HUB"] = ["HUB"];
        await w.Builder.SetMethodAsync(D365, "BSP", true, "test", default);
        await w.Builder.AskAsync(D365, "BSP", "full", "", "test", default);
        await RunAll(w);
        Assert.Equal(["I01", "I02"], Ids(await Download(w, "ZZZ"), "ITEMS"));
        w.Fake.Assortments["HUB"].Add((22, "I07", "2026-01-01", "2154-12-31"));
        w.Fake.Versions.Add((1050, "HSMOBILEOPSSYNCASSORTITEM", "I07"));
        await Tick(w, 1100, 31);
        Assert.All(w.Fake.Calls.Where(c => c.Feed is "CHANGEDITEMS" or "ITEMS"), c => Assert.Equal("~HUB", c.Request["Warehouse"]!.ToString()));
        Assert.Equal(["I01", "I02", "I07"], Ids(await Download(w, "ZZZ"), "ITEMS"));
        // Another store switched on: a full read, as before.
        w.Fake.HubStores = "AAC,AAD";
        await Tick(w, 1200, 31);
        Assert.Contains(w.Fake.Calls, c => c.Feed == "ITEMS" && !c.Request.ContainsKey("ItemIdsJson"));
        Assert.Equal("AAC,AAD", (await Base(w)).HubStores);
    }

    [Fact]
    public async Task The_log_is_kept_14_days_and_the_switch_survives_Clear()
    {
        var w = await Switched();
        await Tick(w, 1100, 31);
        Change(w, 1150, "I03", "X");
        await Tick(w, 1200);
        Assert.Single(await w.Files.ListAsync(Root + "/log/", default));
        _now += TimeSpan.FromDays(15);
        await w.Builder.CleanupAsync(Root, default);
        Assert.Empty(await w.Files.ListAsync(Root + "/log/", default));
        Assert.True(SkuStore.ParseTime((await Base(w)).LogFromUtc) >= _now.AddDays(-14));
        await w.Builder.ClearAsync(D365, "BSP", "test", default);
        Assert.True(await SkuChangeLog.ByRowVersionAsync(w.Store, Root, default));
    }
}
