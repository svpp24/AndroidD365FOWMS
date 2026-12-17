// The sync with our Dataverse tables (Dataverse/*): a fake Dataverse, everything of the middleware in memory.
// The Web API client is tested against recorded answers. Nothing here reaches Dataverse or D365FO.
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Dataverse;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Sku;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeDataverse : IDataverse
{
    public Dictionary<string, Dictionary<string, Dictionary<string, object?>>> Tables { get; } = [];
    public List<(string Table, List<DataverseRow> Rows)> Writes { get; } = [];
    public HashSet<string> Refuse { get; } = [];
    public bool Busy { get; set; }
    public bool AnswersLost { get; set; }
    public Action? AfterWrite { get; set; }

    public List<Submission> Waiting { get; } = [];
    public List<(string SubmissionId, Guid By, CountLine Line)> Lines { get; } = [];
    public Dictionary<Guid, string> Accounts { get; } = [];
    public Dictionary<string, (bool Posted, string Code, string Message)> Answers { get; } = [];

    public Dictionary<string, object?> this[string table, string name] => Tables[table][name];
    public int Rows(string table) => Tables.GetValueOrDefault(table)?.Count ?? 0;
    /// <summary>The names written since the last call, by table.</summary>
    public List<string> Written()
    {
        var names = Writes.SelectMany(w => w.Rows.Select(r => w.Table + " " + r.Name)).ToList();
        Writes.Clear();
        return names;
    }

    public Task<IReadOnlyDictionary<string, string>> UpsertAsync(string table, IReadOnlyList<DataverseRow> rows, CancellationToken ct)
    {
        if (Busy) throw new DataverseException("busy", HttpStatusCode.TooManyRequests);
        Assert.Equal(rows.Count, rows.Select(r => r.Name.ToUpperInvariant()).Distinct().Count()); // Dataverse refuses the same key twice in a call
        Writes.Add((table, rows.ToList()));
        if (!Tables.TryGetValue(table, out var t)) Tables[table] = t = new(StringComparer.OrdinalIgnoreCase);
        var refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (Refuse.Contains(r.Name)) { refused[r.Name] = "400 bad"; continue; }
            if (!t.TryGetValue(r.Name, out var row)) t[r.Name] = row = [];
            foreach (var (k, v) in r.Values) row[k] = v;
        }
        AfterWrite?.Invoke();
        return Task.FromResult<IReadOnlyDictionary<string, string>>(refused);
    }

    public Task<IReadOnlyList<Submission>> WaitingAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Submission>>(Waiting.ToList());
    public Task<IReadOnlyList<CountLine>> LinesAsync(string submissionId, Guid createdBy, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CountLine>>(Lines.Where(l => l.SubmissionId == submissionId && l.By == createdBy).Select(l => l.Line).ToList());
    public Task<string> AccountAsync(Guid userId, CancellationToken ct) => Task.FromResult(Accounts.GetValueOrDefault(userId) ?? "");

    public Task AnswerAsync(Guid submission, bool posted, string errorCode, string message, DateTimeOffset at, CancellationToken ct)
    {
        if (AnswersLost) throw new DataverseException("not reached");
        var s = Waiting.Single(x => x.Id == submission);
        Waiting.Remove(s);
        Answers[s.SubmissionId] = (posted, errorCode, message);
        return Task.CompletedTask;
    }
}

internal sealed class DataverseWorld
{
    public const string D365 = "https://contoso.operations.dynamics.com";
    public static readonly Actor Sup = new("SUP", "Portal");
    public static readonly Guid Aisha = Guid.NewGuid(), Ben = Guid.NewGuid();
    public FakeDataverse Dataverse { get; } = new();
    public MemorySkuFiles Files { get; } = new();
    public MemoryCountStore Counts { get; } = new();
    public FakeD365Counting D365Fo { get; } = new();
    public CountService Service { get; }
    public UserDirectory Users { get; } = new(new MemoryUserStore());
    public List<WarehouseLocation>? Locations { get; set; } = [new("CHDC", "A-01"), new("CHDC", "B-01"), new("OTHER", "Z-01")];
    public DataverseSync Sync { get; }
    public DateTimeOffset Now { get; set; } = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);
    private long _part;

    public DataverseWorld()
    {
        Service = new CountService(Counts, D365Fo, NullLogger.Instance, () => Now);
        var sku = new SkuStore(Files);
        Sync = new DataverseSync(new DataverseUp(Dataverse, Service, NullLogger.Instance, () => Now),
            new DataverseDown(Dataverse, "contoso.crm4.dynamics.com", sku, Counts, (_, _) => Task.FromResult<IReadOnlyList<WarehouseLocation>?>(Locations), NullLogger.Instance, () => Now),
            Users, NullLogger.Instance, () => Now);
        Dataverse.Accounts[Aisha] = "Aisha@Contoso.com";
        Dataverse.Accounts[Ben] = "ben@contoso.com";
    }

    public Task UserAsync(string id, string account, Action<HubUser>? with = null)
    {
        var u = new HubUser { Company = "BSP", UserId = id, Name = id + " name", Active = true, AllowDeviceLogin = true, Warehouses = ["CHDC"], MicrosoftAccount = account };
        with?.Invoke(u);
        return Users.SaveAsync(u, default);
    }

    public async Task CopyAsync(string items, string barcodes, string units, string variants, SkuStores? stores = null)
    {
        var sku = new SkuStore(Files);
        var root = SkuStore.Root(D365, "BSP");
        var parts = new Dictionary<string, List<PartFile>>();
        foreach (var (area, rows) in new[] { ("ITEMS", items), ("BARCODES", barcodes), ("UNITS", units), ("VARIANTS", variants) })
        {
            using var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var w = new StreamWriter(z.CreateEntry("rows.jsonl").Open(), new UTF8Encoding(false))) w.Write(rows + "\n");
            await Files.PutAsync(SkuStore.PartPath(root, ++_part), ms.ToArray(), "application/zip", default);
            parts[area] = [new PartFile(_part, area, 1, 1, JsonNode.Parse(rows)!.AsArray().Count, "")];
        }
        await sku.WriteAsync($"{root}/base.json", new SkuBase { Parts = parts }, default);
        await sku.WriteAsync($"{root}/stores.json", stores ?? new SkuStores(), default);
    }

    public const string Items = """[["I1","Vitamin C","EA","BOX","EA","1","0","0","1",""],["I2","Shirt","EA","EA","EA","0","0","0","1",""],["I3","Phone","EA","EA","EA","0","1","0","1",""]]""";
    public const string Barcodes = """[["111","I1",1,"EA","","","","","0"],["222","I2",1,"EA","","M","Red","","0"],["333","I3",1,"EA","","","","","1"]]""";
    public const string Units = """[["I1","EA","BOX","EA",[["EA",1,0],["BOX","12.0000000000",0]]],["I2","EA","EA","EA",[]],["I3","EA","EA","EA",[["EA",1,0]]]]""";
    public const string Variants = """[["I2","","M","Red",""]]""";

    public Task RunItems(TimeSpan? budget = null) => Sync.ItemsAsync(D365, budget ?? TimeSpan.FromMinutes(1), default);
    public Task RunCounts() => Sync.CountsAsync(TimeSpan.FromMinutes(1), default);

    public async Task<string> CountAsync(string type = CountTypes.Hazard, bool noBins = false, IReadOnlyList<string>? items = null, params BinInput[] bins)
    {
        var made = await Service.CreateAsync(D365, "BSP", "CHDC", type, "", "Test", Now.AddDays(1), noBins ? CountRules.LocationUnits(["A-01", "B-01"], "", "CHDC") : bins, true, Sup, default,
            cycleItems: items, noBins: noBins);
        Assert.True(made.Success, made.Message);
        return (string)made.Payload!.GetType().GetProperty("CountId")!.GetValue(made.Payload)!;
    }

    /// <summary>A bin closed on a Power Apps handheld; the last argument is how many of the lines have arrived.</summary>
    public void Close(Guid by, string count, string bin, string submission, (string Item, decimal Quantity)[] lines, int? arrived = null, bool empty = false, string location = "A-01")
    {
        Dataverse.Waiting.Add(new Submission(Guid.NewGuid(), submission, by, "BSP", count, bin, location, "", empty, lines.Length, "web"));
        Arrive(by, submission, lines.Take(arrived ?? lines.Length));
    }

    public void Arrive(Guid by, string submission, IEnumerable<(string Item, decimal Quantity)> lines) =>
        Dataverse.Lines.AddRange(lines.Select(l => (submission, by, new CountLine { ItemId = l.Item, Quantity = l.Quantity, UnitId = "EA", WMSLocationId = "A-01" })));

    public async Task<CountBin> BinAsync(string count, string bin) => (await Service.ViewAsync("BSP", count, default))!.Bins.Single(b => b.BinId == bin);
}

public class DataverseTests
{
    private static async Task<DataverseWorld> NewAsync(bool linked = true)
    {
        var w = new DataverseWorld();
        await w.UserAsync("AISHA", linked ? "aisha@contoso.com" : "");
        await w.CopyAsync(DataverseWorld.Items, DataverseWorld.Barcodes, DataverseWorld.Units, DataverseWorld.Variants);
        return w;
    }

    // ---------- down ----------

    [Fact]
    public async Task First_fill_has_every_table_in_the_agreed_names_and_the_second_run_sends_nothing()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(CountTypes.Cycle, items: ["I1", "I2"], bins: [new("F01", "A-01", "Front"), new("F02", "B-01", "", "BEN")]);
        await w.RunItems();
        await w.RunCounts();
        var d = w.Dataverse;
        Assert.Equal((3, 2, 4, 1, 2), (d.Rows("item"), d.Rows("barcode"), d.Rows("itemunit"), d.Rows("variant"), d.Rows("storelocation"))); // the blocked barcode left out
        var item = d["item", "BSP|CHDC|I1"];
        Assert.Equal(("BSP", "CHDC", "I1", "Vitamin C", "EA"), (item["company"], item["store"], item["itemnumber"], item["itemname"], item["inventunit"]));
        Assert.Equal((true, false, false, false), (item["needsbatch"], item["needsserial"], item["hasvariants"], item["removed"]));
        Assert.Equal((true, true), (d["item", "BSP|CHDC|I3"]["needsserial"], d["item", "BSP|CHDC|I2"]["hasvariants"]));
        Assert.Equal((1m, 12m), (d["itemunit", "BSP|CHDC|I1|EA"]["factor"], d["itemunit", "BSP|CHDC|I1|BOX"]["factor"]));
        Assert.Equal(("M", "Red", "EA"), (d["barcode", "BSP|CHDC|222"]["sizeid"], d["barcode", "BSP|CHDC|222"]["colorid"], d["barcode", "BSP|CHDC|222"]["unitid"]));
        Assert.Equal("M · Red", d["variant", "BSP|CHDC|I2||M|Red|"]["variantname"]);
        Assert.Equal("A-01", d["storelocation", "BSP|CHDC|A-01"]["location"]);

        var worker = d["worker", "aisha@contoso.com"];
        Assert.Equal(("AISHA", "CHDC", true), (worker["username"], worker["stores"], worker["isactive"]));
        Assert.Contains("INVENTORY_COUNT", worker["rights"]!.ToString()!.Split(", "));
        var count = d["count", "BSP|" + id];
        Assert.Equal((id, "Cycle", "Counting", 2, 2, false, "2026-12-18T08:00:00Z"),
            (count["countnumber"], count["counttype"], count["countstate"], count["bincount"], count["itemcount"], count["nobins"], count["due"]));
        Assert.Equal(("A-01", "NotStarted", 0), (d["countbin", $"BSP|{id}|F01"]["location"], d["countbin", $"BSP|{id}|F01"]["binstate"], d["countbin", $"BSP|{id}|F01"]["versions"]));
        Assert.Equal("BEN", d["countbin", $"BSP|{id}|F02"]["assignedto"]);
        Assert.Equal("I2", d["countitem", $"BSP|{id}|I2"]["itemnumber"]);
        // The count is there only once its bins and items are.
        Assert.Equal(["worker", "countbin", "countitem", "count"], d.Writes.Select(x => x.Table).Except(["item", "barcode", "itemunit", "variant", "storelocation"]));

        d.Written();
        await w.RunItems();
        await w.RunCounts();
        Assert.Empty(d.Written());
        Assert.Equal(0, w.D365Fo.OnHandCalls + w.D365Fo.ParameterCalls + w.D365Fo.HeldCalls);
    }

    [Fact]
    public async Task Only_changed_rows_are_sent_and_those_gone_are_marked_removed()
    {
        var w = await NewAsync();
        await w.RunItems();
        w.Dataverse.Written();
        // I1 renamed; I3 left with its units; barcode 222 left; 444 is new; B-01 left.
        await w.CopyAsync("""[["I1","Vitamin C 1000","EA","BOX","EA","1","0","0","1",""],["I2","Shirt","EA","EA","EA","0","0","0","1",""]]""",
            """[["111","I1",1,"EA","","","","","0"],["444","I1",1,"BOX","","","","","0"]]""", """[["I1","EA","BOX","EA",[["BOX","12.0000000000",0]]],["I2","EA","EA","EA",[]]]""", DataverseWorld.Variants);
        w.Locations = [new("CHDC", "A-01")];
        await w.RunItems();
        Assert.Equal(["barcode BSP|CHDC|222", "barcode BSP|CHDC|444", "item BSP|CHDC|I1", "item BSP|CHDC|I3", "itemunit BSP|CHDC|I3|EA", "storelocation BSP|CHDC|B-01"],
            w.Dataverse.Written().Order(StringComparer.Ordinal));
        Assert.Equal((true, "Phone", true), (w.Dataverse["item", "BSP|CHDC|I3"]["removed"], w.Dataverse["item", "BSP|CHDC|I3"]["itemname"], w.Dataverse["storelocation", "BSP|CHDC|B-01"]["removed"]));
        Assert.Equal("Vitamin C 1000", w.Dataverse["item", "BSP|CHDC|I1"]["itemname"]);

        // Back again: removed goes off. An empty copy removes nothing.
        await w.CopyAsync(DataverseWorld.Items, DataverseWorld.Barcodes, DataverseWorld.Units, DataverseWorld.Variants);
        await w.RunItems();
        Assert.Equal(false, w.Dataverse["item", "BSP|CHDC|I3"]["removed"]);
        w.Dataverse.Written();
        await w.CopyAsync("[]", "[]", "[]", "[]");
        w.Locations = [];
        await w.RunItems();
        Assert.Empty(w.Dataverse.Written());
    }

    [Fact]
    public async Task A_store_with_assortments_gets_only_its_items_and_nothing_until_its_list_is_there()
    {
        var w = await NewAsync();
        var group = SkuStore.GroupOf(["A1"]);
        await w.CopyAsync(DataverseWorld.Items, DataverseWorld.Barcodes, DataverseWorld.Units, DataverseWorld.Variants, new SkuStores { Stores = new() { ["CHDC"] = ["A1"] } });
        await w.RunItems();
        Assert.Equal(0, w.Dataverse.Rows("item")); // the new assortment's list is not made yet: not every item
        await w.CopyAsync(DataverseWorld.Items, DataverseWorld.Barcodes, DataverseWorld.Units, DataverseWorld.Variants,
            new SkuStores { Stores = new() { ["CHDC"] = ["A1"] }, Groups = new() { [group] = 1 } });
        await w.Files.PutAsync(SkuStore.ListPath(SkuStore.Root(DataverseWorld.D365, "BSP"), group), SkuStore.Gzip(Encoding.UTF8.GetBytes("I2")), "application/gzip", default);
        await w.RunItems();
        Assert.Equal(["BSP|CHDC|I2"], w.Dataverse.Tables["item"].Keys);
        Assert.Equal(["BSP|CHDC|222"], w.Dataverse.Tables["barcode"].Keys);
    }

    [Fact]
    public async Task A_large_fill_goes_in_batches_and_carries_on_after_the_time_is_up_or_Dataverse_is_busy()
    {
        var w = await NewAsync();
        var n = TableSync.MaxPending + 1200;
        await w.CopyAsync("[" + string.Join(",", Enumerable.Range(1, n).Select(i => $"[\"N{i}\",\"Item {i}\",\"EA\",\"\",\"\",\"0\",\"0\",\"0\",\"1\",\"\"]")) + "]", "[]", "[]", "[]");
        w.Dataverse.AfterWrite = () => w.Now = w.Now.AddSeconds(10);
        await w.RunItems();
        var first = w.Dataverse.Rows("item");
        Assert.InRange(first, 1, n - 1);
        Assert.All(w.Dataverse.Writes, x => Assert.InRange(x.Rows.Count, 1, TableSync.RowsPerSend));
        w.Dataverse.Busy = true;
        await w.RunItems(); // no exception: the next run carries on
        w.Dataverse.Busy = false;
        w.Dataverse.AfterWrite = null;
        await w.RunItems();
        Assert.Equal(n, w.Dataverse.Rows("item"));
        Assert.Equal(n, w.Dataverse.Writes.Where(x => x.Table == "item").Sum(x => x.Rows.Count)); // none sent twice
        Assert.DoesNotContain(w.Dataverse.Tables["item"].Values, r => (bool)r["removed"]!);
    }

    [Fact]
    public async Task A_refused_row_does_not_stop_the_others_and_is_tried_again()
    {
        var w = await NewAsync();
        w.Dataverse.Refuse.Add("BSP|CHDC|I2");
        await w.RunItems();
        Assert.Equal(2, w.Dataverse.Rows("item"));
        w.Dataverse.Written();
        w.Dataverse.Refuse.Clear();
        await w.RunItems();
        Assert.Equal(["item BSP|CHDC|I2"], w.Dataverse.Written());
    }

    [Fact]
    public async Task Counts_follow_their_changes_to_the_end_and_never_hold_quantities()
    {
        var w = await NewAsync();
        var draft = await w.Service.CreateAsync(DataverseWorld.D365, "BSP", "CHDC", CountTypes.Hazard, "", "Draft", null, [new("X1")], false, DataverseWorld.Sup, default);
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01"), new("F03", "A-01")]);
        await w.RunCounts();
        Assert.True(draft.Success);
        Assert.Equal(["BSP|" + id], w.Dataverse.Tables["count"].Keys); // a draft is not sent
        w.Dataverse.Written();

        // Counted on an Android handheld, with on-hand read by the review: one bin changed, and no quantity.
        Assert.True((await w.Service.ClaimBinAsync("BSP", id, "F01", new("BEN", "Handheld 1"), default)).Success);
        Assert.True((await w.Service.SubmitBinAsync("BSP", id, "F01", "S1", false, [new CountLine { ItemId = "I1", Quantity = 77777 }], "D1", new("BEN", "Handheld 1"), default)).Success);
        await w.Service.OnHandForReviewAsync("BSP", id, default);
        Assert.True((await w.Service.DeleteBinAsync("BSP", id, "F03", DataverseWorld.Sup, default)).Success);
        await w.RunCounts();
        var rows = w.Dataverse.Writes.SelectMany(x => x.Rows).ToList();
        Assert.Equal([$"BSP|{id}|F01", $"BSP|{id}|F03", "BSP|" + id], rows.Select(r => r.Name));
        Assert.DoesNotContain("77777", System.Text.Json.JsonSerializer.Serialize(w.Dataverse.Tables));
        Assert.DoesNotContain(w.Dataverse.Tables["countbin"].Values.SelectMany(r => r.Keys), k => k.Contains("hand") || k.Contains("quantity"));
        Assert.Equal(("Counted", 1, "A-01"), (w.Dataverse["countbin", $"BSP|{id}|F01"]["binstate"], w.Dataverse["countbin", $"BSP|{id}|F01"]["versions"], w.Dataverse["countbin", $"BSP|{id}|F01"]["countedin"]));
        Assert.Equal((true, 2), (w.Dataverse["countbin", $"BSP|{id}|F03"]["removed"], w.Dataverse["count", "BSP|" + id]["bincount"]));

        Assert.True((await w.Service.CancelAsync("BSP", id, DataverseWorld.Sup, default)).Success);
        await w.RunCounts();
        Assert.Equal("Cancelled", w.Dataverse["count", "BSP|" + id]["countstate"]);
        await w.Counts.DeleteCountAsync("BSP", id, default);
        await w.RunCounts();
        Assert.Equal((true, true), (w.Dataverse["count", "BSP|" + id]["removed"], w.Dataverse["countbin", $"BSP|{id}|F02"]["removed"]));
        w.Dataverse.Written();
        await w.RunCounts();
        Assert.Empty(w.Dataverse.Written());
    }

    [Fact]
    public async Task Nobody_linked_sends_nothing_and_an_unlinked_worker_is_switched_off()
    {
        var w = await NewAsync(linked: false);
        await w.CountAsync(bins: new BinInput("F01"));
        await w.RunItems();
        await w.RunCounts();
        Assert.Empty(w.Dataverse.Written());

        await w.UserAsync("AISHA", "Aisha@contoso.com");
        await w.RunCounts();
        Assert.Equal(true, w.Dataverse["worker", "aisha@contoso.com"]["isactive"]);
        // Given to a second user ID: nobody's.
        await w.UserAsync("BEN", "aisha@contoso.com");
        await w.RunCounts();
        Assert.Equal(false, w.Dataverse["worker", "aisha@contoso.com"]["isactive"]);
    }

    // ---------- up ----------

    [Fact]
    public async Task A_bin_is_counted_by_who_made_the_row_and_its_state_goes_back_down()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01")]);
        await w.RunCounts();
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [("I1", 5), ("I1", 2.5m)]);
        await w.RunCounts();
        Assert.Equal((true, "", ""), w.Dataverse.Answers["S1"]);
        var b = await w.BinAsync(id, "F01");
        Assert.Equal((BinStates.Counted, "AISHA", 2, 7.5m, "S1", "web"), (b.State, b.Latest!.CountedBy, b.Latest.LineCount, b.Latest.Quantity, b.Latest.SubmissionId, b.Latest.DeviceId));
        Assert.Equal("Counted", w.Dataverse["countbin", $"BSP|{id}|F01"]["binstate"]);
    }

    [Fact]
    public async Task An_empty_bin_is_marked_empty_and_one_with_lines_is_refused()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01")]);
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [], empty: true);
        w.Close(DataverseWorld.Aisha, id, "F02", "S2", [("I1", 1)], empty: true);
        w.Close(DataverseWorld.Aisha, id, "F02", "S3", []);
        await w.RunCounts();
        Assert.True(w.Dataverse.Answers["S1"].Posted);
        Assert.Equal((BinStates.Empty, true), ((await w.BinAsync(id, "F01")).State, (await w.BinAsync(id, "F01")).Latest!.Empty));
        Assert.Equal(("EMPTY_WITH_LINES", "NO_LINES"), (w.Dataverse.Answers["S2"].Code, w.Dataverse.Answers["S3"].Code));
    }

    [Fact]
    public async Task Lines_still_on_their_way_keep_the_submission_waiting_and_other_peoples_lines_are_not_taken()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01")]);
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [("I1", 5), ("I2", 2)], arrived: 1);
        w.Close(DataverseWorld.Aisha, id, "F02", "S2", [("I1", 1)]);
        w.Arrive(DataverseWorld.Ben, "S1", [("I3", 99)]);
        await w.RunCounts();
        Assert.Equal(["S2"], w.Dataverse.Answers.Keys); // the one behind it is not held up
        Assert.Equal("S1", Assert.Single(w.Dataverse.Waiting).SubmissionId);
        Assert.Empty((await w.BinAsync(id, "F01")).Versions);

        w.Arrive(DataverseWorld.Aisha, "S1", [("I2", 2)]);
        await w.RunCounts();
        Assert.True(w.Dataverse.Answers["S1"].Posted);
        Assert.Equal(7, (await w.BinAsync(id, "F01")).Latest!.Quantity);
    }

    [Fact]
    public async Task The_same_submission_twice_counts_once_also_when_the_answer_was_lost()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01")]);
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [("I1", 5)]);
        w.Dataverse.AnswersLost = true;
        await w.RunCounts();
        Assert.Single((await w.BinAsync(id, "F01")).Versions);
        Assert.Single(w.Dataverse.Waiting);
        w.Dataverse.AnswersLost = false;
        await w.RunCounts();
        Assert.True(w.Dataverse.Answers["S1"].Posted);
        w.Dataverse.Waiting.Add(new Submission(Guid.NewGuid(), "S1", DataverseWorld.Aisha, "BSP", id, "F01", "A-01", "", false, 1, "web"));
        await w.RunCounts();
        Assert.Single((await w.BinAsync(id, "F01")).Versions);
    }

    [Fact]
    public async Task A_refused_bin_has_the_count_services_code_and_message()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: [new("F01", "A-01"), new("F02", "A-01")]);
        Assert.True((await w.Service.DeleteBinAsync("BSP", id, "F01", DataverseWorld.Sup, default)).Success);
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [("I1", 5)]);
        w.Close(DataverseWorld.Aisha, "CHDC-C-9999", "F01", "S2", [("I1", 5)]);
        await w.RunCounts();
        Assert.Equal((false, "BIN_DELETED", "Bin F01 was removed from this count."), w.Dataverse.Answers["S1"]);
        Assert.Equal("NO_COUNT", w.Dataverse.Answers["S2"].Code);
        Assert.True((await w.Service.CancelAsync("BSP", id, DataverseWorld.Sup, default)).Success);
        w.Close(DataverseWorld.Aisha, id, "F02", "S3", [("I1", 5)]);
        await w.RunCounts();
        Assert.Equal("COUNT_CANCELLED", w.Dataverse.Answers["S3"].Code);
    }

    [Fact]
    public async Task An_account_not_linked_not_active_or_of_another_store_is_refused_and_can_be_sent_again()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: new BinInput("F01", "A-01"));
        w.Close(DataverseWorld.Ben, id, "F01", "S1", [("I1", 5)]);
        await w.RunCounts();
        Assert.Equal((false, "NOT_LINKED"), (w.Dataverse.Answers["S1"].Posted, w.Dataverse.Answers["S1"].Code));
        async Task<string> Again(Action<HubUser> with)
        {
            await w.UserAsync("BEN", "ben@contoso.com", with);
            w.Dataverse.Waiting.Add(new Submission(Guid.NewGuid(), "S1", DataverseWorld.Ben, "BSP", id, "F01", "A-01", "", false, 1, "web"));
            await w.RunCounts();
            return w.Dataverse.Answers["S1"].Code;
        }
        Assert.Equal("INACTIVE", await Again(u => u.Active = false));
        Assert.Equal("INACTIVE", await Again(u => u.AllowDeviceLogin = false));
        Assert.Equal("NO_STORE", await Again(u => u.Warehouses = ["OTHER"]));
        Assert.Equal("NOT_LINKED", await Again(u => u.MicrosoftAccount = ""));
        Assert.Equal("NOT_LINKED", await Again(u => u.Company = "ELSE")); // linked in another company only
        Assert.Empty((await w.BinAsync(id, "F01")).Versions);
        Assert.Equal("", await Again(_ => { }));
        Assert.Equal("BEN", (await w.BinAsync(id, "F01")).Latest!.CountedBy);
    }

    [Fact]
    public async Task A_recount_goes_down_and_comes_back_as_the_next_version()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(bins: new BinInput("F01", "A-01"));
        await w.RunCounts();
        w.Close(DataverseWorld.Aisha, id, "F01", "S1", [("I1", 5)]);
        await w.RunCounts();
        Assert.Equal("ToReview", w.Dataverse["count", "BSP|" + id]["countstate"]);
        Assert.True((await w.Service.RecountAsync("BSP", id, ["F01"], DataverseWorld.Sup, default)).Success);
        await w.RunCounts();
        var bin = w.Dataverse["countbin", $"BSP|{id}|F01"];
        Assert.Equal(("WaitingForRecounts", "RecountRequested", "SUP", 1, "A-01"), (w.Dataverse["count", "BSP|" + id]["countstate"], bin["binstate"], bin["recountaskedby"], bin["versions"], bin["countedin"]));
        w.Close(DataverseWorld.Aisha, id, "F01", "S2", [("I1", 6)]);
        await w.RunCounts();
        var b = await w.BinAsync(id, "F01");
        Assert.Equal((2, 6m, true, BinStates.Counted), (b.Latest!.Number, b.Latest.Quantity, b.Latest.IsRecount, b.State));
        Assert.Equal(2, w.Dataverse["countbin", $"BSP|{id}|F01"]["versions"]);
    }

    [Fact]
    public async Task A_count_without_bins_says_location_in_its_answer()
    {
        var w = await NewAsync();
        var id = await w.CountAsync(CountTypes.WallToWall, noBins: true);
        w.Close(DataverseWorld.Aisha, id, "A-01-ALL", "S1", [("I1", 5)]);
        await w.RunCounts();
        Assert.True(w.Dataverse.Answers["S1"].Posted);
        Assert.Equal((true, "A-01"), (w.Dataverse["count", "BSP|" + id]["nobins"], w.Dataverse["countbin", $"BSP|{id}|A-01-ALL"]["location"]));
        Assert.True((await w.Service.ClaimBinAsync("BSP", id, "B-01-ALL", new("BEN", "Handheld 1"), default)).Success); // started, so deleting it only marks it
        Assert.True((await w.Service.DeleteBinAsync("BSP", id, "B-01-ALL", DataverseWorld.Sup, default)).Success);
        w.Close(DataverseWorld.Aisha, id, "B-01-ALL", "S2", [("I1", 5)], location: "B-01");
        await w.RunCounts();
        Assert.Equal("Location B-01 was removed from this count. Your count was not needed.", w.Dataverse.Answers["S2"].Message);
    }

    // ---------- the setting, the copies ----------

    [Fact]
    public async Task Off_without_the_setting_and_https_only()
    {
        Assert.Null(DataverseClient.EnvironmentFrom(null));
        Assert.Null(DataverseClient.EnvironmentFrom(" "));
        Assert.Equal("contoso.crm4.dynamics.com", DataverseClient.EnvironmentFrom("https://contoso.crm4.dynamics.com/")!.Host);
        Assert.Throws<InvalidOperationException>(() => DataverseClient.EnvironmentFrom("http://contoso.crm4.dynamics.com"));
        // Off: the timers do nothing, not even reading their other services.
        var off = new DataverseFunctions(new Lazy<DataverseSync?>(() => null), new Lazy<TokenService>(() => throw new InvalidOperationException("not used")));
        await off.Counts(null!, default);
        await off.Items(null!, default);
    }

    [Fact]
    public async Task Locations_never_copied_are_not_asked_of_D365FO()
    {
        var copies = new D365Copies(new D365Hub(() => throw new InvalidOperationException("D365FO was asked")), new MemoryBlobs());
        Assert.Null(await copies.KeptLocationsAsync("BSP", default));
    }

    // ---------- the Web API client ----------

    private sealed class Token : TokenCredential
    {
        public List<string> Scopes { get; } = [];
        public override AccessToken GetToken(TokenRequestContext c, CancellationToken ct) { Scopes.AddRange(c.Scopes); return new AccessToken("t", DateTimeOffset.MaxValue); }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext c, CancellationToken ct) => new(GetToken(c, ct));
    }

    private sealed class Api(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body, HttpRequestMessage Request)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            Calls.Add((r.Method.Method, Uri.UnescapeDataString(r.RequestUri!.ToString()), body, r));
            return answer(r, body);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };
    private static DataverseRow R(string name) => new(name, new Dictionary<string, object?> { ["itemnumber"] = name, ["removed"] = false, ["itemname"] = null });

    private static (DataverseClient Client, Api Api, Token Token, List<TimeSpan> Waits) Client(Func<HttpRequestMessage, string, HttpResponseMessage> answer)
    {
        var (api, token, waits) = (new Api(answer), new Token(), new List<TimeSpan>());
        return (new DataverseClient(new Uri("https://contoso.crm4.dynamics.com"), token, new HttpClient(api), (t, _) => { waits.Add(t); return Task.CompletedTask; }), api, token, waits);
    }

    [Fact]
    public async Task Rows_go_by_key_in_one_call_and_names_Dataverse_takes_no_key_for_by_their_id()
    {
        var id = Guid.NewGuid();
        var (c, api, token, _) = Client((r, _) => r.Method == HttpMethod.Get
            ? Json($$"""{"value":[{"hsmo_itemid":"{{id}}","hsmo_name":"BSP|S|A/1"}]}""") : new HttpResponseMessage(HttpStatusCode.NoContent));
        Assert.Empty(await c.UpsertAsync("item", [R("BSP|S|I1"), R("BSP|S|A/1"), R("BSP|S|O'B&C")], default));
        Assert.Equal(["https://contoso.crm4.dynamics.com/.default"], token.Scopes.Distinct());
        Assert.Equal(["UpsertMultiple", "GET", "CreateMultiple", "UpdateMultiple"], api.Calls.Select(x => x.Method == "GET" ? "GET" : x.Url.Split('.')[^1]));
        Assert.StartsWith("https://contoso.crm4.dynamics.com/api/data/v9.2/hsmo_items/Microsoft.Dynamics.CRM.UpsertMultiple", api.Calls[0].Url);
        var first = JsonNode.Parse(api.Calls[0].Body)!["Targets"]![0]!;
        Assert.Equal(("Microsoft.Dynamics.CRM.hsmo_item", "hsmo_items(hsmo_name='BSP|S|I1')", "BSP|S|I1"), (first["@odata.type"]!.ToString(), first["@odata.id"]!.ToString(), first["hsmo_itemnumber"]!.ToString()));
        Assert.True(first.AsObject().ContainsKey("hsmo_itemname")); // null clears
        Assert.Contains("hsmo_name eq 'BSP|S|O''B&C'", api.Calls[1].Url);
        Assert.Equal("BSP|S|O'B&C", JsonNode.Parse(api.Calls[2].Body)!["Targets"]![0]!["hsmo_name"]!.ToString());
        Assert.Equal(id.ToString(), JsonNode.Parse(api.Calls[3].Body)!["Targets"]![0]!["hsmo_itemid"]!.ToString());
        Assert.All(api.Calls, x => Assert.Equal("Bearer t", x.Request.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task The_one_bad_row_of_a_batch_is_found_and_a_table_that_does_not_fit_stops_the_run()
    {
        var all = false;
        var (c, api, _, _) = Client((r, body) => r.Method == HttpMethod.Get ? Json("""{"value":[]}""")
            : all || body.Contains("\"I7\"") ? Json("""{"error":{"message":"too long"}}""", HttpStatusCode.BadRequest) : new HttpResponseMessage(HttpStatusCode.NoContent));
        var rows = Enumerable.Range(1, 100).Select(i => R("I" + i)).ToList();
        Assert.Equal([new("I7", "400 too long")], await c.UpsertAsync("item", rows, default));
        Assert.True(api.Calls.Count < 30);
        all = true;
        await Assert.ThrowsAsync<DataverseException>(() => c.UpsertAsync("item", rows, default));
    }

    [Fact]
    public async Task Busy_waits_as_long_as_asked_then_gives_up_and_no_rights_is_not_retried()
    {
        var n = 0;
        var seconds = 7;
        var (c, api, _, waits) = Client((_, _) =>
        {
            if (++n > 2 && seconds == 7) return Json("""{"value":[]}""");
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.Add("Retry-After", seconds.ToString());
            return busy;
        });
        Assert.Empty(await c.WaitingAsync(default));
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)], waits);
        seconds = 5;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Assert.ThrowsAsync<DataverseException>(() => c.WaitingAsync(default))).Status);
        Assert.Equal(3 + 5, api.Calls.Count);
        seconds = 300; // longer than a run should wait
        await Assert.ThrowsAsync<DataverseException>(() => c.WaitingAsync(default));
        Assert.Equal(9, api.Calls.Count);

        var (denied, calls, _, _) = Client((_, _) => Json("""{"error":{"message":"no rights"}}""", HttpStatusCode.Forbidden));
        Assert.Contains("no rights", (await Assert.ThrowsAsync<DataverseException>(() => denied.UpsertAsync("item", [R("I1")], default))).Message);
        Assert.Single(calls.Calls);
    }

    [Fact]
    public async Task Submissions_and_lines_are_read_page_by_page_and_the_answer_changes_only_a_row_that_is_there()
    {
        var (sub, by) = (Guid.NewGuid(), Guid.NewGuid());
        var (c, api, _, _) = Client((r, _) => r.RequestUri!.ToString() is var u && r.Method == HttpMethod.Patch ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : u.Contains("systemusers") ? Json("""{"value":[{"domainname":"aisha@contoso.com"}]}""")
            : u.Contains("page2") ? Json("""{"value":[{"hsmo_itemnumber":"I2","hsmo_quantity":1,"hsmo_removed":true},{"hsmo_itemnumber":"I3","hsmo_quantity":null}]}""")
            : u.Contains("countlines") ? Json("""{"value":[{"hsmo_itemnumber":"I1","hsmo_quantity":2.5,"hsmo_unitid":"EA","hsmo_batchid":"B1","hsmo_sizeid":null,"hsmo_location":"A-01","hsmo_countedat":"2026-12-17T08:00:00Z","hsmo_removed":false}],"@odata.nextLink":"https://contoso.crm4.dynamics.com/api/data/v9.2/hsmo_countlines?page2"}""")
            : Json($$"""{"value":[{"hsmo_binsubmissionid":"{{sub}}","hsmo_name":"S1","_createdby_value":"{{by}}","hsmo_company":"bsp","hsmo_countnumber":"CHDC-C-0001","hsmo_binid":"F01","hsmo_isempty":false,"hsmo_linecount":3}]}"""));
        Assert.Equal(new Submission(sub, "S1", by, "BSP", "CHDC-C-0001", "F01", "", "", false, 3, ""), Assert.Single(await c.WaitingAsync(default)));
        Assert.Contains("hsmo_sendstate eq 'Waiting'", api.Calls[0].Url);
        var lines = await c.LinesAsync("S'1", by, default);
        Assert.Contains($"hsmo_submissionid eq 'S''1' and _createdby_value eq {by:D}", api.Calls[1].Url);
        Assert.Equal([("I1", 2.5m, "EA", "B1", "A-01"), ("I3", -1m, "", "", "")], lines.Select(l => (l.ItemId, l.Quantity, l.UnitId, l.InventBatchId, l.WMSLocationId)));
        Assert.Equal("aisha@contoso.com", await c.AccountAsync(by, default));
        await c.AnswerAsync(sub, false, "BIN_DELETED", "Removed.", new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero), default);
        var answer = api.Calls[^1];
        Assert.Equal(("PATCH", $"https://contoso.crm4.dynamics.com/api/data/v9.2/hsmo_binsubmissions({sub:D})", "*"), (answer.Method, answer.Url, answer.Request.Headers.GetValues("If-Match").Single()));
        Assert.Equal("""{"hsmo_sendstate":"Failed","hsmo_errorcode":"BIN_DELETED","hsmo_answertext":"Removed.","hsmo_answeredat":"2026-12-17T08:00:00Z"}""", answer.Body);
    }
}
