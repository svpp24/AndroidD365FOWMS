// Saved counts (user, 18 Dec 2026): used again by hand, every week or every month.
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class SavedCountTests
{
    private const string Co = "BSP", S = "S0104", Salt = "AAECAwQFBgcICQoLDA0ODw==";
    private static readonly Actor Sup = new("SAHMED", "Portal");

    private sealed class World
    {
        // Friday 18 December 2026, 08:00 UTC = 12:00 in Dubai.
        public DateTimeOffset Now = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
        public MemoryCountStore Store { get; } = new();
        public MemoryRows<SavedCount> Rows { get; } = new();
        public UserDirectory Users { get; } = new(new MemoryUserStore());
        public List<CatalogItem> Items { get; } = [new("I1", "One", "Beauty"), new("I2", "Two", "Food")];
        public List<string>? Places = ["A-01", "A-02"];
        public CountService Counts { get; }
        public SavedCounts Saved { get; }

        private sealed class Catalog(World w) : IItemCatalog
        {
            public Task<IReadOnlyList<CatalogItem>?> ItemsAsync(string resource, string company, string store, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<CatalogItem>?>(w.Items.ToList());
        }

        public World()
        {
            Counts = new CountService(Store, new FakeD365Counting(), NullLogger.Instance, () => Now);
            Saved = new SavedCounts(Rows, Counts, Users, () => "https://contoso", NullLogger.Instance, new Catalog(this), (_, _, _) => Task.FromResult<IReadOnlyList<string>?>(Places?.ToList()), () => Now);
        }

        public Task Counter(string id, bool active = true) => Users.SaveAsync(new HubUser
        {
            Company = Co, UserId = id, Name = id, Active = active, AllowDeviceLogin = true, Warehouses = [S], Modules = [new ModuleRight { Module = "INVENTORY_COUNT", Allowed = true }],
        }, default);

        public async Task<string> Add(Action<SavedCount>? change = null)
        {
            var r = await Saved.SaveAsync(Co, "", Form(change), Sup, default);
            Assert.True(r.Success, r.Message);
            return (string)r.Payload!.GetType().GetProperty("Id")!.GetValue(r.Payload)!;
        }

        public async Task<SavedCount> Get(string id) => (await Saved.GetAsync(Co, id, default))!;
        public async Task<List<CountView>> Made() => (await Counts.ListAsync(Co, S, default)).OrderBy(v => v.Header.CountId).ToList();
        public async Task Cancel(string countId) => Assert.True((await Counts.CancelAsync(Co, countId, Sup, default)).Success);
    }

    /// <summary>Every Monday at 06:00 in Dubai, released: 02:00 UTC.</summary>
    private static SavedCount Form(Action<SavedCount>? change = null)
    {
        var s = new SavedCount
        {
            Name = "Monday count", Store = S, Type = CountTypes.Hazard, Release = true, DueHours = 24, Repeat = Repeats.Weekly, Day = 1, At = 6 * 60, TimeZone = "Asia/Dubai",
            Bins = [new("F01", "A-01"), new("F02", "A-02")],
        };
        change?.Invoke(s);
        return s;
    }

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0, int year = 2026) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void Turns_are_in_the_store_s_own_time()
    {
        var weekly = Form();
        Assert.Equal(Utc(12, 21, 2), SavedCounts.NextAfter(weekly, Utc(12, 18, 8)));
        Assert.Equal(Utc(12, 28, 2), SavedCounts.NextAfter(weekly, Utc(12, 21, 2)));
        // 01:00 on Monday in Dubai is still Sunday in UTC.
        Assert.Equal(Utc(12, 20, 21), SavedCounts.NextAfter(Form(s => s.At = 60), Utc(12, 18, 8)));
        var monthly = Form(s => { s.Repeat = Repeats.Monthly; s.Day = 28; });
        Assert.Equal(Utc(12, 28, 2), SavedCounts.NextAfter(monthly, Utc(12, 18, 8)));
        Assert.Equal(Utc(1, 28, 2, year: 2027), SavedCounts.NextAfter(monthly, Utc(12, 28, 2)));
        // The clocks change in London: 06:00 stays 06:00; a time they skip (28 March 2027, 01:30) is an hour later.
        var london = Form(s => { s.TimeZone = "Europe/London"; s.Day = 0; });
        Assert.Equal(Utc(3, 21, 6, year: 2027), SavedCounts.NextAfter(london, Utc(3, 20, 0, year: 2027)));
        Assert.Equal(Utc(3, 28, 5, year: 2027), SavedCounts.NextAfter(london, Utc(3, 21, 6, year: 2027)));
        london.At = 90;
        Assert.Equal(Utc(3, 28, 1, 30, 2027), SavedCounts.NextAfter(london, Utc(3, 22, 0, year: 2027)));
        Assert.Null(SavedCounts.NextAfter(Form(s => s.Repeat = Repeats.None), Utc(12, 18, 8)));
    }

    [Fact]
    public async Task A_weekly_count_is_made_once_at_its_time_and_not_again_while_the_first_is_open()
    {
        var w = new World();
        var id = await w.Add();
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        w.Now = Utc(12, 21, 2);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        var c = Assert.Single(await w.Made());
        Assert.Equal((CountStates.Counting, "Monday count", id, w.Now.AddHours(24)), (c.State, c.Header.Description, c.Header.SavedCountId, c.Header.Due!.Value));
        Assert.Equal(["F01", "F02"], c.Bins.Select(b => b.BinId).Order());
        Assert.Contains("from the saved count \"Monday count\"", (await w.Store.GetLogAsync(Co, c.Header.CountId, default)).First(l => l.What.StartsWith("Created")).What);

        w.Now = Utc(12, 28, 2);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Single(await w.Made());
        var s = await w.Get(id);
        Assert.Equal($"Skipped: {c.Header.CountId}, the last count made from it, is still open.", s.Message);
        Assert.Equal(Utc(1, 4, 2, year: 2027), s.Next);

        await w.Cancel(c.Header.CountId);
        w.Now = Utc(1, 4, 2, year: 2027);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        Assert.Equal(2, (await w.Made()).Count);
        Assert.Equal("", (await w.Get(id)).Message);
    }

    [Fact]
    public async Task Turns_missed_while_the_middleware_was_down_are_made_once()
    {
        var w = new World();
        var id = await w.Add();
        w.Now = Utc(1, 13, 9, year: 2027);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Single(await w.Made());
        Assert.Equal(Utc(1, 18, 2, year: 2027), (await w.Get(id)).Next);
    }

    [Fact]
    public async Task Use_now_keeps_the_schedule_and_a_draft_nobody_released_counts_as_open()
    {
        var w = new World();
        var id = await w.Add(s => s.Release = false);
        Assert.True((await w.Saved.UseAsync(Co, id, Sup, default)).Success);
        var c = Assert.Single(await w.Made());
        Assert.Equal((CountStates.Draft, "SAHMED"), (c.State, c.Header.CreatedBy));
        Assert.Equal(Utc(12, 21, 2), (await w.Get(id)).Next);
        Assert.Equal("LAST_OPEN", (await w.Saved.UseAsync(Co, id, Sup, default)).ErrorCode);
        w.Now = Utc(12, 21, 2);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Single(await w.Made());
        // The count is gone (clean-up): no longer open.
        await w.Store.DeleteCountAsync(Co, c.Header.CountId, default);
        Assert.True((await w.Saved.UseAsync(Co, id, Sup, default)).Success);
    }

    [Fact]
    public async Task A_location_or_counter_that_is_gone_makes_a_draft_that_says_so()
    {
        var w = new World();
        await w.Counter("T01");
        var id = await w.Add(s => s.Bins = [new("F01", "A-01", "", "T01"), new("F02", "A-02")]);
        w.Places = ["A-01"];
        await w.Counter("T01", active: false);
        w.Now = Utc(12, 21, 2);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        var c = Assert.Single(await w.Made());
        Assert.Equal(CountStates.Draft, c.State);
        Assert.All(c.Bins, b => Assert.Equal("", b.AssignedTo));
        var said = (await w.Get(id)).Message;
        Assert.Equal("Made as a draft, not released. Not a location of this store: A-02. Can't count in S0104: T01.", said);
        Assert.Contains(await w.Store.GetLogAsync(Co, c.Header.CountId, default), l => l.What == said);
    }

    [Fact]
    public async Task Without_bins_new_locations_are_counted_and_a_gone_one_with_a_counter_makes_a_draft()
    {
        var w = new World();
        await w.Counter("T01");
        var id = await w.Add(s => { s.NoBins = true; s.Bins = [new("", "A-02", "", "T01")]; });
        w.Places = ["A-01", "A-02", "A-03"];
        w.Now = Utc(12, 21, 2);
        await w.Saved.RunDueAsync(default);
        var c = Assert.Single(await w.Made());
        Assert.Equal(CountStates.Counting, c.State);
        Assert.Equal([("A-01", ""), ("A-02", "T01"), ("A-03", "")], c.Bins.OrderBy(b => b.Location).Select(b => (b.Location, b.AssignedTo)));
        await w.Cancel(c.Header.CountId);
        w.Places = ["A-01"];
        w.Now = Utc(12, 28, 2);
        await w.Saved.RunDueAsync(default);
        Assert.Equal(CountStates.Draft, (await w.Made())[1].State);
        Assert.Contains("Not counted as a location of S0104 any more: A-02.", (await w.Get(id)).Message);
    }

    [Fact]
    public async Task Categories_are_worked_out_each_time_and_items_that_are_gone_are_left_out()
    {
        var w = new World();
        var id = await w.Add(s => { s.Type = CountTypes.Cycle; s.Items = ["I2"]; s.Categories = ["Beauty"]; });
        w.Items.RemoveAll(i => i.ItemId == "I2");
        w.Items.Add(new("I3", "New", "Beauty"));
        w.Now = Utc(12, 21, 2);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        var c = Assert.Single(await w.Made());
        Assert.Equal(CountStates.Counting, c.State);
        Assert.Equal(["I1", "I3"], (await w.Counts.ItemsAsync(Co, c.Header.CountId, default)).Order());
        Assert.Equal("Left out, not items of S0104 any more: I2.", (await w.Get(id)).Message);
        // None left at all: not made, and the next turn stays.
        await w.Cancel(c.Header.CountId);
        w.Items.Clear();
        w.Now = Utc(12, 28, 2);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Equal(("Not made: S0104 has none of its items any more.", Utc(1, 4, 2, year: 2027)), ((await w.Get(id)).Message, (await w.Get(id)).Next!.Value));
    }

    [Fact]
    public async Task What_cannot_be_read_now_is_tried_again_and_made_once()
    {
        var w = new World();
        var id = await w.Add();
        w.Places = null;
        w.Now = Utc(12, 21, 2);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.StartsWith("Not made yet: The locations of S0104 could not be read.", (await w.Get(id)).Message);
        w.Places = ["A-01", "A-02"];
        w.Now = w.Now.AddMinutes(14);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        w.Now = w.Now.AddMinutes(1);
        Assert.Equal(1, await w.Saved.RunDueAsync(default));
        Assert.Single(await w.Made());
        Assert.Equal((Utc(12, 28, 2), ""), ((await w.Get(id)).Next!.Value, (await w.Get(id)).Message));
    }

    [Fact]
    public async Task A_run_that_stopped_after_making_the_count_does_not_make_it_twice()
    {
        var w = new World();
        var id = await w.Add();
        w.Now = Utc(12, 21, 2);
        // As left by a run that stopped: the row claimed, the count made, the row not finished.
        var row = (await w.Rows.GetAsync(Co, id, default))!;
        (row.Value.BusyUntil, row.Value.Turn) = (w.Now + SavedCounts.Claim, "2026-12-21T02:00:00Z");
        await w.Rows.SaveAsync(Co, id, row.Value, default);
        await w.Counts.CreateAsync("https://contoso", Co, S, CountTypes.Hazard, "", "Monday count", null, [new("F01", "A-01")], true, Sup, default, saved: new SavedFrom(id, "Monday count", row.Value.Turn, ""));
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Equal("BUSY", (await w.Saved.UseAsync(Co, id, Sup, default)).ErrorCode);
        Assert.Equal("BUSY", (await w.Saved.DeleteAsync(Co, id, default)).ErrorCode);
        w.Now += SavedCounts.Claim;
        await w.Saved.RunDueAsync(default);
        var c = Assert.Single(await w.Made());
        var s = await w.Get(id);
        Assert.Equal((c.Header.CountId, Utc(12, 28, 2)), (s.LastCountId, s.Next!.Value));
        Assert.Contains("The middleware stopped", s.Message);
        // Stopped before the count was made: made now.
        var two = await w.Add(f => f.Name = "Second");
        var r2 = (await w.Rows.GetAsync(Co, two, default))!;
        w.Now = Utc(12, 28, 3);
        (r2.Value.BusyUntil, r2.Value.Turn) = (w.Now.AddMinutes(-1), "2026-12-28T02:00:00Z");
        await w.Rows.SaveAsync(Co, two, r2.Value, default);
        await w.Saved.RunDueAsync(default);
        Assert.Single(await w.Made(), v => v.Header.SavedCountId == two);
    }

    [Fact]
    public async Task Two_at_once_make_one_count()
    {
        var w = new World();
        var id = await w.Add();
        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => w.Saved.UseAsync(Co, id, Sup, default))));
        Assert.Single(all, r => r.Success);
        Assert.Single(await w.Made());
    }

    [Fact]
    public async Task Paused_makes_nothing_and_resumes_from_now()
    {
        var w = new World();
        var id = await w.Add();
        await w.Saved.PauseAsync(Co, id, true, Sup, default);
        w.Now = Utc(12, 22, 0);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        await w.Saved.PauseAsync(Co, id, false, Sup, default);
        Assert.Equal(0, await w.Saved.RunDueAsync(default));
        Assert.Equal(Utc(12, 28, 2), (await w.Get(id)).Next);
        // A new name leaves the schedule; a new time starts it again.
        Assert.True((await w.Saved.SaveAsync(Co, id, Form(s => s.Name = "Renamed"), Sup, default)).Success);
        Assert.Equal(("Renamed", Utc(12, 28, 2)), ((await w.Get(id)).Name, (await w.Get(id)).Next!.Value));
        Assert.True((await w.Saved.SaveAsync(Co, id, Form(s => s.Day = 3), Sup, default)).Success);
        Assert.Equal(Utc(12, 23, 2), (await w.Get(id)).Next);
    }

    [Theory]
    [InlineData("NO_NAME")] [InlineData("NO_BINS")] [InlineData("BAD_DAY")] [InlineData("BAD_TIME")] [InlineData("BAD_TIME_ZONE")] [InlineData("NO_ITEMS")] [InlineData("NOT_POSSIBLE")] [InlineData("BAD_DUE")] [InlineData("BAD_TYPE")]
    public async Task Refuses_a_set_up_that_could_never_work(string code)
    {
        var w = new World();
        var r = await w.Saved.SaveAsync(Co, "", Form(s =>
        {
            switch (code)
            {
                case "NO_NAME": s.Name = ""; break;
                case "NO_BINS": s.Bins = []; break;
                case "BAD_DAY": (s.Repeat, s.Day) = (Repeats.Monthly, 29); break;
                case "BAD_TIME": s.At = 1440; break;
                case "BAD_TIME_ZONE": s.TimeZone = "Mars/Base"; break;
                case "NO_ITEMS": s.Type = CountTypes.Cycle; break;
                case "NOT_POSSIBLE": s.Bins = [new("F01", "A-01")]; break;
                case "BAD_DUE": s.DueHours = -1; break;
                case "BAD_TYPE": s.Type = "Blind"; break;
            }
        }), Sup, default);
        Assert.Equal(code, r.ErrorCode);
        Assert.Empty(await w.Saved.ListAsync(Co, default));
    }

    [Fact]
    public async Task Portal_supervisors_see_and_use_only_their_stores()
    {
        var w = new World();
        foreach (var (user, sup, store) in new[] { ("SUP4", true, S), ("SUP9", true, "S0120") })
            await w.Users.SaveAsync(new HubUser
            {
                Company = Co, UserId = user, Name = user, PasswordHash = UserDirectory.Hash("pass1234", Salt, 1000, sha256: false), PasswordSalt = Salt, HashIterations = 1000, Active = true, CountSupervisor = sup, Warehouses = [store],
            }, default);
        var api = new PortalApi(w.Users, w.Counts, w.Store, new SessionTokens(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 3)).ToArray())), () => "https://contoso", saved: w.Saved);
        string? cookie = null;
        async Task<(int Status, JsonNode? Body)> Call(string method, string path, object? body = null)
        {
            var a = await api.HandleAsync(new PortalRequest(method, path, new Dictionary<string, string> { ["company"] = Co }, cookie, body is null ? "" : System.Text.Json.JsonSerializer.Serialize(body), "application/json"), default);
            if (a.Headers.TryGetValue("Set-Cookie", out var set)) cookie = set.Split(';')[0];
            return (a.Status, JsonNode.Parse(System.Text.Encoding.UTF8.GetString(a.Body)));
        }
        Task SignIn(string user) => Call("POST", "signin", new { userId = user, pin = "pass1234" });
        object Body(string store) => new { name = "Weekly", store, type = "Hazard", bins = new[] { new { binId = "f01", location = "A-01" }, new { binId = "F02", location = "A-02" } }, release = false, dueHours = 24, repeat = "Weekly", day = 1, at = 360, timeZone = "Asia/Dubai" };

        await SignIn("SUP4");
        Assert.Equal(403, (await Call("POST", "saved-counts", Body("S0120"))).Status);
        var made = await Call("POST", "saved-counts", Body(S));
        Assert.Equal(200, made.Status);
        var id = made.Body!["id"]!.GetValue<string>();
        Assert.Equal(403, (await Call("POST", "saved-counts/" + id, Body("S0120"))).Status);
        Assert.Equal(200, (await Call("POST", "saved-counts/" + id, Body(S))).Status);
        Assert.Equal(200, (await Call("POST", $"saved-counts/{id}/use")).Status);
        Assert.Equal("LAST_OPEN", (await Call("POST", $"saved-counts/{id}/use")).Body!["errorCode"]!.GetValue<string>());
        var row = Assert.Single((await Call("GET", "saved-counts")).Body!.AsArray())!;
        Assert.Equal(("Draft", true, 2), (row["lastState"]!.GetValue<string>(), row["lastOpen"]!.GetValue<bool>(), row["bins"]!.GetValue<int>()));
        Assert.Equal("F02", (await Call("GET", "saved-counts/" + id)).Body!["bins"]![1]!["binId"]!.GetValue<string>());

        await SignIn("SUP9");
        Assert.Empty((await Call("GET", "saved-counts")).Body!.AsArray());
        foreach (var (m, p) in new[] { ("GET", ""), ("POST", "/use"), ("POST", "/pause"), ("POST", "/delete"), ("POST", "") })
            Assert.Equal(404, (await Call(m, "saved-counts/" + id + p, m == "POST" ? new { paused = true } : null)).Status);

        await SignIn("SUP4");
        Assert.Equal(200, (await Call("POST", $"saved-counts/{id}/delete")).Status);
        Assert.Equal(404, (await Call("GET", "saved-counts/" + id)).Status);
        Assert.Single(await w.Made());
    }
}
