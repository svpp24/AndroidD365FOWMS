// Cycle counts (user, 1 Dec 2026): only the chosen items are counted; a chosen item nobody finds
// goes to the journal as 0; items are chosen one by one or by category, from the store's items.
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeCatalog(params CatalogItem[] items) : IItemCatalog
{
    public bool Missing { get; set; }
    public Task<IReadOnlyList<CatalogItem>?> ItemsAsync(string resource, string company, string store, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CatalogItem>?>(Missing ? null : items);
}

public class CycleCountTests
{
    private const string Co = "bsp", D365 = "https://contoso.operations.dynamics.com";
    private static readonly Actor Sup = new("SAHMED", "Portal");
    private static readonly Actor Worker = new("Aisha", "Handheld TC52-0193");

    private static readonly CatalogItem[] Items =
    [
        new("8000010", "Multivitamin tablets 30s", "Health Care > Vitamins > Multivitamins"),
        new("8000011", "Vitamin C 1000mg", "Health Care > Vitamins > Vitamin C"),
        new("8000020", "Paracetamol 500mg", "Health Care > Pain relief"),
        new("8000030", "Sunscreen SPF50", "Beauty > Skin care > Sun care"),
        new("8000031", "Daily moisturiser", "Beauty > Skin care > Moisturisers"),
        new("8000040", "Argan shampoo", "Beauty > Hair care"),
        new("8000050", "No category", ""),
    ];

    private static (CountService Svc, FakeD365Counting D365, MemoryCountStore Store) New()
    {
        var store = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        return (new CountService(store, d365, NullLogger.Instance, () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)), d365, store);
    }

    private static CountLine L(string item, decimal q, string batch = "") => new() { ItemId = item, Quantity = q, InventBatchId = batch };
    private static string Id(CountResult r) => (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;

    [Fact]
    public void Categories_count_items_at_every_level_and_skip_items_without_one()
    {
        var c = ItemPicks.Categories(Items).ToDictionary(x => x.Category, x => x.Items);
        Assert.Equal(3, c["Health Care"]);
        Assert.Equal(2, c["Health Care > Vitamins"]);
        Assert.Equal(1, c["Beauty > Skin care > Sun care"]);
        Assert.Equal(3, c["Beauty"]);
        Assert.DoesNotContain("", c.Keys);
        Assert.Equal(10, c.Count);
    }

    [Fact]
    public void Resolve_takes_picked_items_the_store_has_and_every_item_of_a_category_with_its_sub_categories()
    {
        var ids = ItemPicks.Resolve(Items, ["8000040", "9999999", "8000040"], ["health care > vitamins", "Beauty > Skin care"]);
        Assert.Equal(["8000040", "8000010", "8000011", "8000030", "8000031"], ids);
        // "Beauty > Skin" is not a category of "Beauty > Skin care": whole levels only.
        Assert.Empty(ItemPicks.Resolve(Items, [], ["Beauty > Skin"]));
    }

    [Fact]
    public void Search_puts_the_exact_item_number_first_and_lookup_reports_numbers_the_store_lacks()
    {
        Assert.Equal(["8000011", "8000010"], ItemPicks.Search(Items, "vitamin").Select(i => i.ItemId).OrderByDescending(i => i == "8000011").ToList());
        Assert.Equal("8000020", ItemPicks.Search(Items, "8000020")[0].ItemId);
        Assert.Empty(ItemPicks.Search(Items, "  "));
        var (found, missing) = ItemPicks.Lookup(Items, ["8000030", " 8000031 ", "X1", "8000030"]);
        Assert.Equal(["8000030", "8000031"], found.Select(i => i.ItemId));
        Assert.Equal(["X1"], missing);
    }

    [Fact]
    public async Task A_cycle_count_needs_items_and_keeps_its_list_apart_from_the_count()
    {
        var (svc, _, store) = New();
        Assert.Equal("NO_ITEMS", (await svc.CreateAsync(D365, Co, "S0104", CountTypes.Cycle, "", "", null, [new BinInput("F01")], true, Sup, default)).ErrorCode);
        var many = Enumerable.Range(0, ItemPicks.MaxItems + 1).Select(i => $"I{i}").ToList();
        Assert.Equal("TOO_MANY_ITEMS", (await svc.CreateAsync(D365, Co, "S0104", CountTypes.Cycle, "", "", null, [new BinInput("F01")], true, Sup, default, cycleItems: many)).ErrorCode);

        var r = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Cycle, "", "Vitamins", null, [new BinInput("F01")], true, Sup, default,
            cycleItems: ["8000010", "8000011", "8000010"], categories: ["Health Care > Vitamins"]);
        Assert.True(r.Success, r.Message);
        var h = (await svc.ViewAsync(Co, Id(r), default))!.Header;
        Assert.Equal((2, "Health Care > Vitamins"), (h.ItemCount, h.Categories.Single()));
        Assert.Equal(["8000010", "8000011"], await store.GetItemsAsync(Co, Id(r), default));
        // Other types carry no list.
        var blind = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "", null, [new BinInput("F01")], true, Sup, default, cycleItems: ["8000010"]);
        Assert.Empty(await store.GetItemsAsync(Co, Id(blind), default));
    }

    [Fact]
    public async Task Lines_of_other_items_are_left_out_and_logged_and_a_bin_of_only_those_is_empty()
    {
        var (svc, _, store) = New();
        var id = Id(await svc.CreateAsync(D365, Co, "S0104", CountTypes.Cycle, "", "", null, [new BinInput("F01"), new BinInput("F02")], true, Sup, default,
            cycleItems: ["8000010", "8000011"]));
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("8000010", 4), L("8000040", 2), L("8000011", 1)], "dev", Worker, default)).Success);
        var lines = await store.GetLinesAsync(Co, id, "F01", 1, default);
        Assert.Equal(["8000010", "8000011"], lines.Select(l => l.ItemId));
        Assert.Contains(await store.GetLogAsync(Co, id, default), e => e.What.Contains("1 item(s) not in this cycle count left out (8000040)"));

        Assert.True((await svc.SubmitBinAsync(Co, id, "F02", "s2", false, [L("8000040", 2)], "dev", Worker, default)).Success);
        var f02 = (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F02");
        Assert.True(f02.Latest!.Empty);
    }

    [Fact]
    public async Task Chosen_items_nobody_found_go_to_the_journal_as_0_on_the_item_alone()
    {
        var (svc, d365, _) = New();
        var id = Id(await svc.CreateAsync(D365, Co, "S0104", CountTypes.Cycle, "", "", null, [new BinInput("F01")], true, Sup, default,
            cycleItems: ["8000010", "8000011", "8000020"]));
        // 8000010 counted by batch, 8000011 counted without a batch, 8000020 not found.
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("8000010", 4, "B1"), L("8000011", 1)], "dev", Worker, default)).Success);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        var j = await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.True(j.Success, j.Message);
        var lines = d365.Written.Single().Lines.Select(l => (l.Key.ItemId, l.Key.InventBatchId, l.Counted)).OrderBy(l => l.ItemId).ThenBy(l => l.InventBatchId).ToList();
        // 8000010 gets a 0 on the item alone too: its other batches at the store were not found.
        Assert.Equal([("8000010", "", 0m), ("8000010", "B1", 4m), ("8000011", "", 1m), ("8000020", "", 0m)], lines);
    }

    [Fact]
    public void Zero_lines_carry_the_count_location()
    {
        var h = new CountHeader { Type = CountTypes.Cycle, Location = "FRONT" };
        var z = CountService.ZeroLines(h, ["A", "B"], [new CountLine { ItemId = "A", WMSLocationId = "front" }]).ToList();
        Assert.Equal(("B", "FRONT", 0m), (z.Single().Key.ItemId, z.Single().Key.WMSLocationId, z.Single().Counted));
    }

    [Fact]
    public void With_bins_in_locations_an_item_not_found_is_0_only_where_a_bin_was_counted()
    {
        // CHFT-C-0001 (7 Dec 2026): four items found at A-01 only. With bins in A-01 and B-01, each item
        // is 0 in B-01 and the item not found at A-01 is 0 there; A-02 and B-02 have no bin and are left alone.
        var h = new CountHeader { Type = CountTypes.Cycle };
        var bins = new[]
        {
            new CountBin { BinId = "A-01-01", Location = "A-01", State = BinStates.Accepted },
            new CountBin { BinId = "A-01-02", Location = "A-01", State = BinStates.Accepted },
            new CountBin { BinId = "B-01-01", Location = "B-01", State = BinStates.Accepted },
            new CountBin { BinId = "B-02-01", Location = "B-02", State = BinStates.Deleted },
        };
        var counted = new[] { "CHP-1077", "CHP-1078", "CHP-1079" }.Select(i => new CountLine { ItemId = i, WMSLocationId = "A-01" });
        var z = CountService.ZeroLines(h, ["CHP-1077", "CHP-1078", "CHP-1079", "CHP-1080"], counted, bins)
            .Select(x => (x.Key.WMSLocationId, x.Key.ItemId, x.Counted)).ToList();
        Assert.Equal([("A-01", "CHP-1080", 0m), ("B-01", "CHP-1077", 0m), ("B-01", "CHP-1078", 0m), ("B-01", "CHP-1079", 0m), ("B-01", "CHP-1080", 0m)], z);

        // Bins without a location (counts made before): as before, at the count's location.
        var old = CountService.ZeroLines(h, ["CHP-1080"], counted, [new CountBin { BinId = "F01" }]).Single();
        Assert.Equal(("", "CHP-1080"), (old.Key.WMSLocationId, old.Key.ItemId));
    }

    [Fact]
    public async Task Wall_to_wall_stock_D365FO_holds_in_the_bins_locations_and_nobody_found_goes_to_the_journal_as_0()
    {
        // User, 7 Dec 2026: in a location covered by bins, what D365FO holds and no bin found is counted as 0.
        var (svc, d365, store) = New();
        d365.Held["A-01"] = ["I1", "I2"];
        d365.Held["B-01"] = ["I2", "I3"];
        d365.Held["A-02"] = ["I9"];
        var id = Id(await svc.CreateAsync(D365, Co, "S0104", CountTypes.WallToWall, "", "", null,
            [new BinInput("A-01-01", "A-01"), new BinInput("B-01-01", "B-01")], true, Sup, default));
        Assert.True((await svc.SubmitBinAsync(Co, id, "A-01-01", "s1", false, [L("I1", 5)], "dev", Worker, default)).Success);
        Assert.True((await svc.SubmitBinAsync(Co, id, "B-01-01", "s2", false, [L("I3", 2, "B1")], "dev", Worker, default)).Success);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);

        // D365FO not reachable: nothing is written, the journal is tried again later.
        d365.Down = true;
        var down = await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.False(down.Success);
        Assert.StartsWith(CountService.Unreachable, down.Message);
        Assert.Empty(d365.Written);

        d365.Down = false;
        var j = await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.True(j.Success, j.Message);
        var lines = d365.Written.Single().Lines.Select(l => (l.Key.ItemId, l.Key.WMSLocationId, l.Key.InventBatchId, l.Counted)).ToList();
        // A-02 has no bin: I9 is left as D365FO has it. I3's batch B1 keeps its count; its other stock at B-01 is 0.
        Assert.Equal([("I1", "A-01", "", 5m), ("I2", "A-01", "", 0m), ("I2", "B-01", "", 0m), ("I3", "B-01", "B1", 2m), ("I3", "B-01", "", 0m)], lines);
        // The list read for the journal is kept, so its parts hold the same lines on every try.
        Assert.Equal([CountService.HeldMarker, "A-01	I1", "A-01	I2", "B-01	I2", "B-01	I3"], await store.GetItemsAsync(Co, id, default));
        d365.Held["A-01"] = ["I1", "I2", "I7"];
        var view = (await svc.ViewAsync(Co, id, default))!;
        var shown = await svc.NotFoundLinesAsync(view.Header, view.Bins, [new CountLine { ItemId = "I1", WMSLocationId = "A-01" }], live: true, default);
        Assert.Equal(["A-01 I2", "B-01 I2", "B-01 I3"], shown!.Select(z => $"{z.Key.WMSLocationId} {z.Key.ItemId}"));
    }

    [Fact]
    public async Task Wall_to_wall_bins_without_locations_add_no_zero_lines()
    {
        var (svc, d365, _) = New();
        d365.Held[""] = ["I1"];
        var id = Id(await svc.CreateAsync(D365, Co, "S0104", CountTypes.WallToWall, "", "", null, [new BinInput("F01")], true, Sup, default));
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("I2", 1)], "dev", Worker, default)).Success);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);
        Assert.Equal(["I2"], d365.Written.Single().Lines.Select(l => l.Key.ItemId));
        Assert.Equal(0, d365.HeldCalls);
    }

    [Fact]
    public void A_new_count_needs_a_bin_in_every_location_and_only_the_store_locations()
    {
        string[] store = ["A-01", "A-02", "B-01"];
        Assert.Null(CountRules.LocationProblem([new("A-01-01", "A-01"), new("A-02-01", "a-02"), new("B-01-01", "B-01"), new("B-01-02", "B-01")], store, ""));
        Assert.Equal("Every location needs at least one bin. No bins yet: A-02, B-01.", CountRules.LocationProblem([new("A-01-01", "A-01")], store, ""));
        Assert.Equal("Every bin needs a location. No location: F01.", CountRules.LocationProblem([new("F01")], store, ""));
        Assert.Equal("Not a location of this store: C-09.", CountRules.LocationProblem([new("A-01-01", "A-01"), new("C-09-01", "C-09")], store, ""));
        // A count of one location: its bins are all there, and the other locations need none.
        Assert.Null(CountRules.LocationProblem([new("B-01-01", "B-01")], store, "B-01"));
        Assert.Equal("This count is of B-01 only, so its bins must be in B-01. Not in it: A-01-01.", CountRules.LocationProblem([new("A-01-01", "A-01"), new("B-01-01", "B-01")], store, "B-01"));
        // The store's locations not known: not checked.
        Assert.Null(CountRules.LocationProblem([new("F01")], [], ""));
    }

    [Fact]
    public async Task Portal_resolves_categories_when_the_count_is_made_and_answers_its_items()
    {
        const string salt = "AAECAwQFBgcICQoLDA0ODw==";
        var (svc, _, store) = New();
        var catalog = new FakeCatalog(Items);
        var users = new UserDirectory(new MemoryUserStore());
        await users.SaveAsync(new HubUser
        {
            Company = "BSP", UserId = "SAHMED", Name = "Sara", PasswordHash = UserDirectory.Hash("pass1234", salt, 1000, sha256: false), PasswordSalt = salt, HashIterations = 1000,
            Active = true, CountSupervisor = true, PortalAdmin = false, Warehouses = ["S0104"],
        }, default);
        var api = new PortalApi(users, svc, store, new SessionTokens(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 7)).ToArray())), () => D365, catalog: catalog);
        string? cookie = null;

        async Task<(int Status, JsonNode? Body)> Call(string method, string path, string body = "")
        {
            var q = new Dictionary<string, string> { ["company"] = "BSP" };
            var parts = path.Split('?');
            if (parts.Length > 1) foreach (var kv in parts[1].Split('&')) { var p = kv.Split('='); q[p[0]] = Uri.UnescapeDataString(p[1]); }
            var a = await api.HandleAsync(new PortalRequest(method, parts[0], q, cookie, body, "application/json"), default);
            if (a.Headers.TryGetValue("Set-Cookie", out var set)) cookie = set.Split(';')[0];
            var s = Encoding.UTF8.GetString(a.Body);
            return (a.Status, s.StartsWith('{') || s.StartsWith('[') ? JsonNode.Parse(s) : null);
        }

        Assert.Equal(200, (await Call("POST", "signin", "{\"userId\":\"SAHMED\",\"pin\":\"pass1234\"}")).Status);
        var cats = await Call("GET", "item-categories?store=S0104");
        Assert.Equal(200, cats.Status);
        Assert.Contains(cats.Body!.AsArray(), c => c!["category"]!.GetValue<string>() == "Beauty > Skin care" && c["items"]!.GetValue<int>() == 2);
        var preview = await Call("POST", "items/preview", "{\"store\":\"S0104\",\"items\":[\"8000020\"],\"categories\":[\"Beauty\"]}");
        Assert.Equal(4, preview.Body!["items"]!.GetValue<int>());
        Assert.Equal(403, (await Call("GET", "items?store=S0117&q=vit")).Status);
        var made = await Call("POST", "counts", "{\"store\":\"S0104\",\"type\":\"Cycle\",\"bins\":[{\"binId\":\"F01\"}],\"release\":true,\"items\":[\"8000020\"],\"categories\":[\"Beauty > Skin care\"]}");
        Assert.Equal(200, made.Status);
        var id = made.Body!["countId"]!.GetValue<string>();
        var items = await Call("GET", $"counts/{id}/items");
        Assert.Equal(["8000020", "8000030", "8000031"], items.Body!.AsArray().Select(i => i!["itemId"]!.GetValue<string>()));
        Assert.Equal("Paracetamol 500mg", items.Body![0]!["name"]!.GetValue<string>());
        Assert.Equal(3, (await Call("GET", $"counts/{id}")).Body!["count"]!["itemCount"]!.GetValue<int>());

        catalog.Missing = true;
        Assert.Equal(409, (await Call("GET", "items?store=S0104&q=vit")).Status);
    }
    [Fact]
    public void The_item_list_matches_number_name_or_category_in_item_order()
    {
        // User, 9 Dec 2026: a list of the store's items to tick, with a search.
        CatalogItem[] items = [new("B2", "Soap bar", "Home > Laundry"), new("A1", "Baked beans", "Food > Tins"), new("C3", "Fabric soft", "Home > Laundry"), new("a1", "dup", "")];
        Assert.Equal(["A1", "B2", "C3"], ItemPicks.Matching(items, "").Select(i => i.ItemId));
        Assert.Equal(["B2", "C3"], ItemPicks.Matching(items, "laundry").Select(i => i.ItemId));
        Assert.Equal(["A1"], ItemPicks.Matching(items, "beans").Select(i => i.ItemId));
    }
}
