// Bin counts in the middleware (Counting/*). Storage in memory, D365FO a fake.
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeD365Counting : ID365Counting
{
    public bool Down { get; set; }
    /// <summary>D365FO takes the call and never answers.</summary>
    public bool Hang { get; set; }
    public List<(string JournalId, string Reference, List<(CountLine Key, decimal Counted)> Lines)> Written { get; } = [];
    public HashSet<string> Posted { get; } = [];
    private int _next = 610300;

    public int OnHandCalls;
    /// <summary>On-hand and cost per item; others have 10 at 2.50.</summary>
    public Dictionary<string, (decimal OnHand, decimal? UnitCost)> OnHandOf { get; } = [];
    /// <summary>The store's stock for suggested counts; null: D365FO not reached.</summary>
    public List<StockRow>? Stock { get; set; }
    public Task<IReadOnlyList<StockRow>?> StoreStockAsync(string resource, string company, string store, CancellationToken ct) => Task.FromResult<IReadOnlyList<StockRow>?>(Stock);
    public Task<IReadOnlyList<(decimal OnHand, decimal? UnitCost)>?> OnHandAsync(string resource, string company, string store, IReadOnlyList<CountLine> lines, CancellationToken ct)
    {
        OnHandCalls++;
        return Task.FromResult<IReadOnlyList<(decimal, decimal?)>?>(Down ? null : lines.Select(l => OnHandOf.TryGetValue(l.ItemId, out var x) ? x : (10m, (decimal?)2.5m)).ToList());
    }

    /// <summary>D365FO's Inventory hub parameters: every type has a journal name and allows posting unless a test changes it.</summary>
    public List<CountParameter> Parameters { get; } =
        [new("Hazard", "CNT-HAZ", "Hazard counts", true), new("WallToWall", "CNT-W2W", "Wall to wall", true), new("Cycle", "CYC", "Cycle counting", true)];
    public List<string> TypesWritten { get; } = [];
    public List<bool> DifferencesOnlyWritten { get; } = [];
    public int ParameterCalls;

    public Task<IReadOnlyList<CountParameter>?> ParametersAsync(string resource, string company, CancellationToken ct)
    {
        ParameterCalls++;
        if (Hang) return new TaskCompletionSource<IReadOnlyList<CountParameter>?>().Task;
        return Task.FromResult<IReadOnlyList<CountParameter>?>(Down ? null : Parameters.ToList());
    }

    public Task<(string JournalId, string Error, int Lines)> WriteJournalAsync(string resource, string company, string store, string journalId, string reference,
        IReadOnlyList<(CountLine Key, decimal Counted)> lines, CancellationToken ct, string countType = "", bool differencesOnly = false)
    {
        lock (TypesWritten) TypesWritten.Add(countType);
        lock (DifferencesOnlyWritten) DifferencesOnlyWritten.Add(differencesOnly);
        if (Down) throw new UnavailableException("down");
        if (FailReference is { } fail && reference == fail) return Task.FromResult(("", "UNKNOWN_ITEMS: X", 0));
        lock (Written)
        {
            var id = journalId.Length > 0 ? journalId
                : Written.FirstOrDefault(w => w.Reference == reference && !Posted.Contains(w.JournalId)).JournalId ?? $"JN-{++_next}";
            Written.RemoveAll(w => w.JournalId == id);
            Written.Add((id, reference, lines.ToList()));
            Calls++;
            return Task.FromResult((id, "", lines.Count));
        }
    }
    /// <summary>D365FO's items with stock per location of the store (getLocationItems).</summary>
    public Dictionary<string, List<string>> Held { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int HeldCalls;
    public Task<IReadOnlyList<string>?> LocationItemsAsync(string resource, string company, string store, string location, CancellationToken ct)
    {
        Interlocked.Increment(ref HeldCalls);
        return Task.FromResult<IReadOnlyList<string>?>(Down ? null : Held.GetValueOrDefault(location)?.ToList() ?? []);
    }
    public string? FailReference { get; set; }
    public int Calls;
    /// <summary>Journals deleted in D365FO.</summary>
    public HashSet<string> Deleted { get; } = [];
    public void Delete(string journalId) { lock (Written) Written.RemoveAll(w => w.JournalId == journalId); Deleted.Add(journalId); }


    public Task<string> PostAsync(string resource, string company, string journalId, CancellationToken ct, string countType = "")
    {
        if (Down) throw new UnavailableException("down");
        if (Deleted.Contains(journalId)) return Task.FromResult($"JOURNAL_NOT_FOUND: {journalId} is not a counting journal in {company}.");
        // D365FO checks Allow posting itself too.
        if (Parameters.FirstOrDefault(p => p.CountType == countType) is { AllowPosting: false }) return Task.FromResult("POSTING_NOT_ALLOWED: off in Inventory hub parameters");
        Posted.Add(journalId);
        return Task.FromResult("");
    }

    public Task<IReadOnlyList<JournalStatus>> StatusAsync(string resource, string company, IReadOnlyList<string> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JournalStatus>>(ids.Select(i => new JournalStatus(i, !Deleted.Contains(i), Posted.Contains(i), null, 1)).ToList());
}

public class CountTests
{
    private const string Co = "bsp", D365 = "https://contoso.operations.dynamics.com";
    private static readonly Actor Sup = new("SAHMED", "Portal");
    private static Actor Worker(string w = "Aisha") => new(w, "Handheld TC52-0193");
    private static CountLine L(string item, decimal q, string batch = "") => new() { ItemId = item, Quantity = q, InventBatchId = batch };

    private static (CountService Svc, FakeD365Counting D365, MemoryCountStore Store) New(Func<DateTimeOffset>? clock = null)
    {
        var store = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        return (new CountService(store, d365, NullLogger.Instance, clock ?? (() => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000))), d365, store);
    }

    private static async Task<string> Released(CountService svc, params string[] bins)
    {
        var r = await svc.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "test", null, bins.Select(b => new BinInput(b)).ToList(), true, Sup, default);
        Assert.True(r.Success, r.Message);
        return (string)r.Payload!.GetType().GetProperty("CountId")!.GetValue(r.Payload)!;
    }

    private static string Claim(CountResult r) => (string)r.Payload!.GetType().GetProperty("ClaimId")!.GetValue(r.Payload)!;

    [Fact]
    public async Task A_recount_sent_without_a_location_stays_in_the_location_the_bin_was_counted_in()
    {
        var (svc, _, store) = New();
        var id = await Released(svc, "F01");
        var first = new CountLine { ItemId = "40115", Quantity = 10, WMSLocationId = "B-01" };
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [first], "TC52-0193", Worker(), default)).Success);
        Assert.True((await svc.RecountAsync(Co, id, ["F01"], Sup, default)).Success);
        // The handheld's Recount list (app 2.4.1) opened the bin without its location.
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s2", false, [L("40115", 34), L("40115", 20)], "TC52-0193", Worker(), default)).Success);
        var v2 = await store.GetLinesAsync(Co, id, "F01", 2, default);
        Assert.All(v2, l => Assert.Equal("B-01", l.WMSLocationId));
        Assert.Equal("B-01", (await svc.ViewAsync(Co, id, default))!.Bins[0].Latest!.Location);
    }

    [Fact]
    public async Task A_bin_can_be_recounted_up_to_the_companys_limit_5_unless_changed()
    {
        var (svc, _, _) = New();
        Assert.Equal(5, await svc.MaxRecountsAsync(Co, default));
        Assert.Equal("Max recounts per bin: 1 to 20.", await svc.SaveMaxRecountsAsync(Co, 0, default));
        Assert.Null(await svc.SaveMaxRecountsAsync(Co, 2, default));
        var id = await Released(svc, "F01", "F02");
        await svc.SubmitBinAsync(Co, id, "F01", "a1", false, [L("40115", 1)], "d", Worker(), default);
        await svc.SubmitBinAsync(Co, id, "F02", "b1", false, [L("40115", 1)], "d", Worker(), default);
        for (var i = 2; i <= 3; i++)
        {
            Assert.True((await svc.RecountAsync(Co, id, ["F01"], Sup, default)).Success);
            await svc.SubmitBinAsync(Co, id, "F01", "a" + i, false, [L("40115", i)], "d", Worker(), default);
        }
        // F01: Count + Recount (1) + Recount (2) - at the limit of 2.
        var refused = await svc.RecountAsync(Co, id, ["F01"], Sup, default);
        Assert.Equal("MAX_RECOUNTS", refused.ErrorCode);
        // Both asked: F02 is recounted, F01 left out.
        var both = await svc.RecountAsync(Co, id, ["F01", "F02"], Sup, default);
        Assert.True(both.Success);
        Assert.Equal(BinStates.RecountRequested, (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F02").State);
        Assert.NotEqual(BinStates.RecountRequested, (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01").State);
    }

    [Fact]
    public async Task Scans_of_the_same_item_add_up_before_on_hand_is_taken_off()
    {
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        // 34 + 20 of one item, on-hand 10 (the fake): one item 44 over, not 24 + 10.
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 34), L("40115", 20)], "d", Worker(), default);
        await svc.OnHandForReviewAsync(Co, id, default);
        var v = (await svc.ViewAsync(Co, id, default))!.Bins[0].Latest!;
        Assert.Equal(1, v.VarianceLines);
        Assert.Equal(44m * 2.5m, v.VarianceValue);
    }

    [Fact]
    public async Task A_claimed_bin_is_locked_for_other_workers_until_submitted()
    {
        var (svc, _, _) = New();
        var id = await Released(svc, "F01");
        var mine = await svc.ClaimBinAsync(Co, id, "F01", Worker(), default);
        Assert.True(mine.Success);
        var other = await svc.ClaimBinAsync(Co, id, "F01", Worker("Lena"), default);
        Assert.Equal("BIN_LOCKED", other.ErrorCode);
        Assert.Contains("Aisha", other.Message);
        // The same worker again (another handheld, or reopened): the same claim.
        Assert.Equal(Claim(mine), Claim(await svc.ClaimBinAsync(Co, id, "f01", Worker("AISHA"), default)));
        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "TC52-0193", Worker(), default, Claim(mine))).Success);
        var b = (await svc.ViewAsync(Co, id, default))!.Bins.Single();
        Assert.Equal(("", BinStates.Counted), (b.ClaimedBy, b.State));
        Assert.Equal("BIN_COUNTED", (await svc.ClaimBinAsync(Co, id, "F01", Worker("Lena"), default)).ErrorCode);
    }

    [Fact]
    public async Task Another_handheld_of_the_same_worker_gets_the_lines_saved_so_far()
    {
        // User, 8 Dec 2026: a bin's count carries on on another device instead of being sent over with fewer lines.
        var (svc, _, _) = New();
        var id = await Released(svc, "F01");
        var c = Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default, "PHONE-1"));
        Assert.True((await svc.SaveProgressAsync(Co, id, "F01", c, [L("40115", 4), L("40116", 2)], "PHONE-1", Worker(), default)).Success);
        object? Get(CountResult r, string name) => r.Payload!.GetType().GetProperty(name)!.GetValue(r.Payload);
        var same = await svc.ClaimBinAsync(Co, id, "F01", Worker(), default, "PHONE-1");
        Assert.Equal(false, Get(same, "OtherDevice"));
        var other = await svc.ClaimBinAsync(Co, id, "F01", Worker(), default, "PHONE-2");
        Assert.Equal(true, Get(other, "OtherDevice"));
        Assert.Equal(["40115", "40116"], ((IEnumerable<CountLine>)Get(other, "Lines")!).Select(l => l.ItemId));
        Assert.Equal(c, Claim(other));
    }

    [Fact]
    public async Task Leaving_an_untouched_bin_frees_it_but_not_one_with_lines()
    {
        var (svc, _, _) = New();
        var id = await Released(svc, "F01", "F02");
        var c1 = Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default));
        Assert.True((await svc.ReleaseClaimAsync(Co, id, "F01", c1, Worker(), default)).Success);
        var f01 = (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01");
        Assert.Equal(("", BinStates.NotStarted), (f01.ClaimedBy, f01.State));

        var c2 = Claim(await svc.ClaimBinAsync(Co, id, "F02", Worker(), default));
        Assert.True((await svc.SaveProgressAsync(Co, id, "F02", c2, [L("40115", 4)], "TC52-0193", Worker(), default)).Success);
        await svc.ReleaseClaimAsync(Co, id, "F02", c2, Worker(), default);
        Assert.Equal("Aisha", (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F02").ClaimedBy);
    }

    [Fact]
    public async Task Once_anything_was_scanned_only_the_portal_releases_the_bin()
    {
        var (svc, _, _) = New();
        var id = await Released(svc, "F01");
        var c = Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default));
        Assert.True((await svc.SaveProgressAsync(Co, id, "F01", c, [L("40115", 4)], "TC52-0193", Worker(), default)).Success);
        // The worker deleted the line again and left: still theirs until a supervisor decides.
        Assert.True((await svc.SaveProgressAsync(Co, id, "F01", c, [], "TC52-0193", Worker(), default)).Success);
        await svc.ReleaseClaimAsync(Co, id, "F01", c, Worker(), default);
        Assert.Equal("Aisha", (await svc.ViewAsync(Co, id, default))!.Bins.Single().ClaimedBy);
        // ...can't be marked empty, and reopening tells the handheld so.
        Assert.Equal("BIN_SCANNED", (await svc.SubmitBinAsync(Co, id, "F01", "e1", true, [], "TC52-0193", Worker(), default, c)).ErrorCode);
        var again = await svc.ClaimBinAsync(Co, id, "F01", Worker(), default);
        Assert.True((bool)again.Payload!.GetType().GetProperty("Scanned")!.GetValue(again.Payload)!);
        Assert.True((await svc.ReleaseBinAsync(Co, id, "F01", false, new Actor("SUP", "Portal"), default)).Success);
        Assert.Equal("", (await svc.ViewAsync(Co, id, default))!.Bins.Single().ClaimedBy);
    }

    [Fact]
    public async Task The_sweep_frees_a_bin_left_untouched_for_an_hour_but_not_one_with_scans()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var store = new MemoryCountStore();
        var svc = new CountService(store, new FakeD365Counting(), NullLogger.Instance, () => now);
        var id = await Released(svc, "F01", "F02");
        Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default));
        var c2 = Claim(await svc.ClaimBinAsync(Co, id, "F02", Worker(), default));
        Assert.True((await svc.SaveProgressAsync(Co, id, "F02", c2, [L("40115", 4)], "TC52-0193", Worker(), default)).Success);
        now = now.AddMinutes(59);
        await svc.SweepAsync(Co, default);
        Assert.Equal("Aisha", (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01").ClaimedBy);
        now = now.AddMinutes(2);
        await svc.SweepAsync(Co, default);
        var bins = (await svc.ViewAsync(Co, id, default))!.Bins;
        Assert.Equal(("", BinStates.NotStarted), (bins.Single(b => b.BinId == "F01").ClaimedBy, bins.Single(b => b.BinId == "F01").State));
        Assert.Equal("Aisha", bins.Single(b => b.BinId == "F02").ClaimedBy);
    }

    [Fact]
    public async Task A_supervisor_releases_a_bin_keeping_the_workers_lines()
    {
        var (svc, _, store) = New();
        var id = await Released(svc, "F01");
        var claim = Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default));
        Assert.True((await svc.SaveProgressAsync(Co, id, "F01", claim, [L("40115", 4), L("40388", 2)], "TC52-0193", Worker(), default)).Success);
        var b = (await svc.ViewAsync(Co, id, default))!.Bins.Single();
        Assert.Equal((2, 6m), (b.ProgressLines, b.ProgressQuantity));

        Assert.True((await svc.ReleaseBinAsync(Co, id, "F01", keep: true, Sup, default)).Success);
        b = (await svc.ViewAsync(Co, id, default))!.Bins.Single();
        Assert.Equal(("", BinStates.Counted, 1, "Aisha"), (b.ClaimedBy, b.State, b.Versions.Count, b.Versions[0].CountedBy));
        Assert.Equal(2, (await store.GetLinesAsync(Co, id, "F01", 1, default)).Count);
        Assert.Empty(await store.GetLinesAsync(Co, id, "F01", 0, default));
        // The worker's handheld sends later with the old claim: refused, nothing added.
        Assert.Equal("BIN_RELEASED", (await svc.SubmitBinAsync(Co, id, "F01", "late", false, [L("40115", 9)], "TC52-0193", Worker(), default, claim)).ErrorCode);
        Assert.Equal("BIN_RELEASED", (await svc.SaveProgressAsync(Co, id, "F01", claim, [L("40115", 9)], "TC52-0193", Worker(), default)).ErrorCode);
        Assert.Single((await svc.ViewAsync(Co, id, default))!.Bins.Single().Versions);
    }

    [Fact]
    public async Task A_supervisor_releases_a_bin_deleting_the_workers_lines()
    {
        var (svc, _, store) = New();
        var id = await Released(svc, "F01");
        var claim = Claim(await svc.ClaimBinAsync(Co, id, "F01", Worker(), default));
        await svc.SaveProgressAsync(Co, id, "F01", claim, [L("40115", 4)], "TC52-0193", Worker(), default);
        Assert.True((await svc.ReleaseBinAsync(Co, id, "F01", keep: false, Sup, default)).Success);
        var b = (await svc.ViewAsync(Co, id, default))!.Bins.Single();
        Assert.Equal(("", BinStates.NotStarted, 0, 0), (b.ClaimedBy, b.State, b.Versions.Count, b.ProgressLines));
        Assert.Empty(await store.GetLinesAsync(Co, id, "F01", 0, default));
        Assert.Equal("NOT_LOCKED", (await svc.ReleaseBinAsync(Co, id, "F01", keep: false, Sup, default)).ErrorCode);
        // Free for anyone now.
        Assert.True((await svc.ClaimBinAsync(Co, id, "F01", Worker("Lena"), default)).Success);
        Assert.Equal("BIN_RELEASED", (await svc.SubmitBinAsync(Co, id, "F01", "late", false, [L("40115", 9)], "TC52-0193", Worker(), default, claim)).ErrorCode);
    }

    [Fact]
    public void Bins_are_generated_padded_and_bad_names_are_reported_by_row()
    {
        Assert.Equal(["F01", "F02", "F03"], CountRules.Generate("f", 1, 2, 3));
        Assert.Equal("F012", CountRules.Generate("F", 12, 3, 1)[0]);
        Assert.Throws<ArgumentException>(() => CountRules.Generate("F", 1, 2, 0));
        var rows = CountRules.ParseCsv("Bin,Location,Description\r\nF01,A-01,Front\r\nf01,,dup\r\nBAD BIN,,\r\n\r\n\"CHILL,1\",B-02,x\r\nCHILLER-1,B-02,\"Cold, top\"\r\n");
        var r = CountRules.Add([new CountBin { BinId = "F02" }], rows, firstRow: 2);
        Assert.Equal(["F01", "CHILLER-1"], r.Added.Select(b => b.BinId));
        Assert.Equal("Cold, top", r.Added[1].Description);
        Assert.Equal(1, r.Duplicates);
        Assert.Equal(2, r.Errors.Count);
        Assert.StartsWith("row 4:", r.Errors[0]);
        Assert.Throws<ArgumentException>(() => CountRules.ParseCsv("Item,Qty\r\nx,1"));
    }

    [Fact]
    public async Task A_count_runs_from_release_through_recount_to_the_journal()
    {
        var (svc, d365, store) = New();
        svc.ReadOnHandAtCount = false; // the review's own read (CountResultTests: the read when a bin is sent)
        var id = await Released(svc, "F01", "F02", "F03");
        Assert.Equal("S0104-C-0001", id);
        Assert.Equal(CountStates.Counting, (await svc.ViewAsync(Co, id, default))!.State);

        Assert.True((await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 11), L("40388", 8)], "TC52-0193", Worker(), default)).Success);
        Assert.True((await svc.SubmitBinAsync(Co, id, "F02", "s2", true, [], "TC52-0207", Worker("Lena"), default)).Success);
        Assert.Equal(CountStates.Counting, (await svc.ViewAsync(Co, id, default))!.State);
        Assert.True((await svc.SubmitBinAsync(Co, id, "f03", "s3", false, [L("41020", 30)], "TC52-0193", Worker(), default)).Success);
        Assert.Equal(CountStates.Review, (await svc.ViewAsync(Co, id, default))!.State);
        // Every bin counted: gone from the handhelds' Count list.
        Assert.DoesNotContain(await svc.WorkAsync(Co, "S0104", default), v => v.Header.CountId == id);
        // On-hand and cost: not read bin by bin, but for the whole count when it is reviewed - one call.
        Assert.Equal(0, d365.OnHandCalls);
        Assert.Null((await store.GetLinesAsync(Co, id, "F01", 1, default))[0].OnHand);
        Assert.Equal(3, await svc.OnHandForReviewAsync(Co, id, default));
        Assert.Equal(1, d365.OnHandCalls);
        var f01Line = (await store.GetLinesAsync(Co, id, "F01", 1, default))[0];
        Assert.Equal((10m, 2.5m), (f01Line.OnHand, f01Line.UnitCost));
        // F01 v1: 11 + 8 counted at 2.50 = 47.50; on-hand 10 each, so (1 - 2) x 2.50 = -2.50.
        var v1 = (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01").Versions[0];
        Assert.Equal((47.50m, -2.50m, 2), (v1.Value!.Value, v1.VarianceValue!.Value, v1.VarianceLines));
        Assert.Equal(0, await svc.OnHandForReviewAsync(Co, id, default)); // read already: D365FO not asked again
        Assert.Equal(1, d365.OnHandCalls);

        // Recount F01: blind, saved as v2; v1 kept.
        Assert.True((await svc.RecountAsync(Co, id, ["F01"], Sup, default)).Success);
        Assert.Equal(CountStates.Recounts, (await svc.ViewAsync(Co, id, default))!.State);
        Assert.Contains(await svc.WorkAsync(Co, "S0104", default), v => v.Header.CountId == id); // back for the recount
        Assert.Equal("NOT_ACCEPTED", (await svc.CreateJournalAsync(Co, id, Sup, default)).ErrorCode);
        var v2 = await svc.SubmitBinAsync(Co, id, "F01", "s4", false, [L("40115", 11), L("40388", 12)], "TC52-0207", Worker("Ravi"), default);
        Assert.Equal(2, (int)v2.Payload!.GetType().GetProperty("Version")!.GetValue(v2.Payload)!);
        var f01 = (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01");
        Assert.Equal([1, 2], f01.Versions.Select(v => v.Number));
        Assert.True(f01.Versions[1].IsRecount);

        Assert.True((await svc.AcceptAsync(Co, id, "F01", 2, Sup, default)).Success);
        Assert.True((await svc.AcceptAllAsync(Co, id, Sup, default)).Success);
        Assert.Equal(CountStates.Accepted, (await svc.ViewAsync(Co, id, default))!.State);
        var j = await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.True(j.Success, j.Message);
        var written = d365.Written.Single();
        Assert.Equal(id, written.Reference);
        Assert.Equal(12m, written.Lines.Single(l => l.Key.ItemId == "40388").Counted); // v2, not v1
        Assert.Equal(3, written.Lines.Count);                                          // empty F02 adds nothing
        Assert.Equal(CountStates.JournalCreated, (await svc.ViewAsync(Co, id, default))!.State);

        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        Assert.Equal(CountStates.Posted, (await svc.ViewAsync(Co, id, default))!.State);
        Assert.Contains((await store.GetLogAsync(Co, id, default)), e => e.What.Contains("F01 v2 counted"));
    }

    [Fact]
    public async Task A_resend_changes_nothing_and_two_offline_counts_of_one_bin_both_stay()
    {
        var (svc, _, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "same", false, [L("40115", 11)], "d1", Worker(), default);
        var again = await svc.SubmitBinAsync(Co, id, "F01", "same", false, [L("40115", 11)], "d1", Worker(), default);
        Assert.True((bool)again.Payload!.GetType().GetProperty("Existing")!.GetValue(again.Payload)!);
        await svc.SubmitBinAsync(Co, id, "F01", "other-device", false, [L("40115", 9)], "d2", Worker("Omar"), default);
        var bin = (await svc.ViewAsync(Co, id, default))!.Bins.Single();
        Assert.Equal(2, bin.Versions.Count);
        Assert.Equal(BinStates.Counted, bin.State);
    }

    [Fact]
    public async Task Deleting_a_bin_removes_it_or_marks_it_and_restore_takes_the_mark_off()
    {
        var (svc, _, _) = New();
        var id = await Released(svc, "F01", "F02");
        Assert.True((await svc.DeleteBinAsync(Co, id, "F02", Sup, default)).Success);           // not started: gone
        Assert.DoesNotContain((await svc.ViewAsync(Co, id, default))!.Bins, b => b.BinId == "F02");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 1)], "d1", Worker(), default);
        await svc.AddBinsAsync(Co, id, [new BinInput("F03")], 1, Sup, default);
        await svc.DeleteBinAsync(Co, id, "F01", Sup, default);                                 // counted: marker
        var v = (await svc.ViewAsync(Co, id, default))!;
        Assert.Equal(BinStates.Deleted, v.Bins.Single(b => b.BinId == "F01").State);
        Assert.Single(v.Bins.Single(b => b.BinId == "F01").Versions);
        Assert.Equal("BIN_DELETED", (await svc.SubmitBinAsync(Co, id, "F01", "s9", false, [L("1", 1)], "d1", Worker(), default)).ErrorCode);
        Assert.Equal(CountStates.Counting, v.State);                                           // F03 still to count
        await svc.RestoreBinAsync(Co, id, "F01", Sup, default);
        Assert.Equal(BinStates.Counted, (await svc.ViewAsync(Co, id, default))!.Bins.Single(b => b.BinId == "F01").State);
    }

    [Fact]
    public async Task Each_journal_holds_its_own_counts_totals_whatever_other_counts_found()
    {
        // User, 3 Dec 2026: "create journal for whatever data is inside this count, not comparing with other counts".
        var (svc, d365, _) = New();
        var a = await Released(svc, "F01", "F02");
        var b = await Released(svc, "B01");
        await svc.SubmitBinAsync(Co, a, "F01", "a1", false, [L("40115", 11), L("40388", 5)], "d1", Worker(), default);
        await svc.SubmitBinAsync(Co, a, "F02", "a2", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.SubmitBinAsync(Co, b, "B01", "b1", false, [L("40115", 4)], "d2", Worker(), default);
        Assert.Equal("NOT_ACCEPTED", (await svc.CreateJournalAsync(Co, a, Sup, default)).ErrorCode);
        await svc.AcceptAllAsync(Co, a, Sup, default);

        var j = await svc.CreateJournalAsync(Co, a, Sup, default);                // B is open with the same item: no matter
        Assert.True(j.Success, j.Message);
        var lines = d365.Written.Single(w => w.Reference == a).Lines;
        Assert.Equal((14m, 5m), (lines.Single(l => l.Key.ItemId == "40115").Counted, lines.Single(l => l.Key.ItemId == "40388").Counted));
        Assert.True((await svc.CreateJournalAsync(Co, a, Sup, default)).Success);  // a second click writes nothing more
        Assert.Single(d365.Written, w => w.Reference == a);

        await svc.AcceptAllAsync(Co, b, Sup, default);
        Assert.True((await svc.CreateJournalAsync(Co, b, Sup, default)).Success);
        Assert.Equal(4m, d365.Written.Single(w => w.Reference == b).Lines.Single().Counted);
    }

    [Fact]
    public async Task A_large_count_goes_to_D365FO_as_several_journals_written_at_once_and_posted_together()
    {
        // User, 4 Dec 2026: 500,000-item wall to wall counts, split into journals, under an hour.
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var (svc, d365, store) = New(() => now);
        await svc.SaveJournalSettingsAsync(Co, 100, 4, default);
        var id = await Released(svc, "F01", "F02", "F03");
        foreach (var (bin, n) in new[] { ("F01", 120), ("F02", 120), ("F03", 15) })
            await svc.SubmitBinAsync(Co, id, bin, "s" + bin, false, Enumerable.Range(0, n).Select(i => L($"{bin}-{i:000}", i + 1)).ToList(), "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        d365.FailReference = $"{id}-002";                                                       // D365FO refuses one part
        var first = await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.Equal("JOURNAL_WRITING", first.ErrorCode);
        var h = (await store.GetCountAsync(Co, "S0104", id, default))!;
        Assert.Equal([100, 100, 55], h.Journals.Select(p => p.Lines));
        Assert.Equal(CountStates.JournalWaiting, (await svc.ViewAsync(Co, id, default))!.State);
        Assert.Equal(2, d365.Written.Count);
        d365.FailReference = null;
        Assert.Equal(0, await svc.JournalWorkAsync(Co, default));                             // a refused part waits 5 minutes
        now = now.Add(CountService.RefusedWait);
        Assert.Equal(1, await svc.JournalWorkAsync(Co, default));                             // the timer writes the rest
        h = (await store.GetCountAsync(Co, "S0104", id, default))!;
        Assert.Equal(3, d365.Written.Count);
        Assert.Equal(255, d365.Written.Sum(w => w.Lines.Count));
        Assert.Equal(d365.Written.Select(w => w.Lines.Count).OrderBy(x => x), new[] { 55, 100, 100 });
        Assert.Equal(h.Journals[0].JournalId, h.JournalId);
        Assert.Equal([100, 100, 55], h.Journals.Select(p => p.JournalLines ?? -1));               // the lines each D365FO journal holds
        Assert.Equal(CountStates.JournalCreated, (await svc.ViewAsync(Co, id, default))!.State);
        var calls = d365.Calls;
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);             // nothing written twice
        Assert.Equal(calls, d365.Calls);

        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        Assert.Equal(3, d365.Posted.Count);
        Assert.Equal(CountStates.Posted, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public void An_items_lines_stay_in_one_journal_part()
    {
        // D365FO counts an item in one open counting journal at a time (4 Dec 2026): a part runs over rather than split an item.
        static (CountLine, decimal) At(string item, string loc) => (new CountLine { ItemId = item, WMSLocationId = loc }, 1m);
        var parts = CountService.SplitByItem([At("A", "L1"), At("A", "L2"), At("A", "L3"), At("B", "L1"), At("B", "L2"), At("C", "L1")], 2);
        Assert.Equal(["AAA", "BB", "C"], parts.Select(p => string.Concat(p.Select(l => l.Key.ItemId))));
    }

    [Fact]
    public async Task Differences_only_goes_to_D365FO_with_the_journal()
    {
        var (svc, d365, store) = New();
        await svc.SaveJournalSettingsAsync(Co, 100, 4, default, differencesOnly: true);
        Assert.True((await svc.JournalSettingsAsync(Co, default)).DifferencesOnly);
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);
        Assert.Equal([true], d365.DifferencesOnlyWritten);
        Assert.True((await store.GetCountAsync(Co, "S0104", id, default))!.JournalDifferencesOnly);
    }

    [Fact]
    public async Task A_journal_D365FO_could_not_take_waits_and_the_sweep_sends_it()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var (svc, d365, _) = New(() => now);
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        d365.Down = true;
        Assert.Equal("JOURNAL_NOT_WRITTEN", (await svc.CreateJournalAsync(Co, id, Sup, default)).ErrorCode);
        Assert.Equal(CountStates.JournalWaiting, (await svc.ViewAsync(Co, id, default))!.State);
        d365.Down = false;
        Assert.Equal(0, await svc.JournalWorkAsync(Co, default));                              // not before its next try
        now = now.AddMinutes(1);
        Assert.Equal(1, await svc.JournalWorkAsync(Co, default));                              // the journal timer
        Assert.Equal(CountStates.JournalCreated, (await svc.ViewAsync(Co, id, default))!.State);
        d365.Posted.Add(d365.Written.Single().JournalId);                                       // posted in D365FO
        await svc.SweepAsync(Co, default);
        Assert.Equal(CountStates.Posted, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public async Task A_journal_D365FO_refuses_is_tried_three_times_then_waits_for_Write_again()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var (svc, d365, store) = New(() => now);
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        d365.FailReference = id;
        Assert.Equal("JOURNAL_NOT_WRITTEN", (await svc.CreateJournalAsync(Co, id, Sup, default)).ErrorCode);   // try 1
        var calls = () => d365.TypesWritten.Count;
        Assert.Equal(1, calls());
        await svc.JournalWorkAsync(Co, default);
        Assert.Equal(1, calls());                                                                  // 5 minutes apart
        now = now.AddMinutes(5); await svc.JournalWorkAsync(Co, default);                          // try 2
        now = now.AddMinutes(5); await svc.JournalWorkAsync(Co, default);                          // try 3
        Assert.Equal(3, calls());
        var h = (await store.GetCountAsync(Co, "S0104", id, default))!;
        Assert.True(h.JournalStopped);
        Assert.Equal(3, h.JournalTries);
        Assert.StartsWith("UNKNOWN_ITEMS", h.JournalError);
        for (var i = 0; i < 5; i++) { now = now.AddHours(1); await svc.JournalWorkAsync(Co, default); }
        Assert.Equal(3, calls());                                                                  // stopped: no more tries
        Assert.Equal(CountStates.JournalWaiting, (await svc.ViewAsync(Co, id, default))!.State);

        d365.FailReference = null;                                                                 // fixed in D365FO
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);                  // Write again
        h = (await store.GetCountAsync(Co, "S0104", id, default))!;
        Assert.False(h.JournalStopped);
        Assert.Equal(0, h.JournalTries);
        Assert.Equal("", h.JournalError);
        Assert.Equal(CountStates.JournalCreated, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public async Task A_journal_D365FO_cannot_reach_is_tried_on_further_apart_and_never_stopped()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var (svc, d365, store) = New(() => now);
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        d365.Down = true;
        await svc.CreateJournalAsync(Co, id, Sup, default);
        var waits = new List<double>();
        for (var i = 0; i < 8; i++)
        {
            var h = (await store.GetCountAsync(Co, "S0104", id, default))!;
            Assert.False(h.JournalStopped);
            waits.Add((h.JournalNextTry!.Value - now).TotalMinutes);
            now = h.JournalNextTry.Value;
            await svc.JournalWorkAsync(Co, default);
        }
        Assert.Equal([1, 5, 15, 60, 60, 60, 60, 60], waits);
        d365.Down = false;
        now = (await store.GetCountAsync(Co, "S0104", id, default))!.JournalNextTry!.Value;
        Assert.Equal(1, await svc.JournalWorkAsync(Co, default));
        Assert.Equal(CountStates.JournalCreated, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public async Task A_count_whose_journal_was_deleted_in_D365FO_can_be_cancelled_but_not_before()
    {
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        Assert.True((await svc.CreateJournalAsync(Co, id, Sup, default)).Success);
        var journal = (await svc.ViewAsync(Co, id, default))!.Header.JournalId;
        var refused = await svc.CancelAsync(Co, id, Sup, default);
        Assert.Equal("JOURNAL_EXISTS", refused.ErrorCode);
        Assert.Contains(journal, refused.Message);
        d365.Delete(journal);                                                                      // deleted in D365FO; the sweep has not run
        Assert.True((await svc.CancelAsync(Co, id, Sup, default)).Success);
        Assert.Equal(CountStates.Cancelled, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public async Task Post_now_answers_at_once_and_posts_in_the_background()
    {
        // User, 9 Dec 2026: Post now locked the portal while a large journal posted.
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.True((await svc.StartPostingAsync(Co, id, Sup, default)).Success);
        for (var i = 0; i < 100 && (await svc.ViewAsync(Co, id, default))!.State != CountStates.Posted; i++) await Task.Delay(20);
        var h = (await svc.ViewAsync(Co, id, default))!;
        Assert.Equal(CountStates.Posted, h.State);
        Assert.False(h.Header.PostRequested);
        Assert.Equal(h.Header.JournalId, d365.Posted.Single());
    }

    [Fact]
    public async Task A_posted_count_can_not_be_cancelled()
    {
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        Assert.False((await svc.CancelAsync(Co, id, Sup, default)).Success);
        Assert.Equal(CountStates.Posted, (await svc.ViewAsync(Co, id, default))!.State);
    }

    [Fact]
    public async Task Posting_follows_D365FOs_parameters_per_count_type_and_hold()
    {
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        await svc.CreateJournalAsync(Co, id, Sup, default);
        Assert.Equal("Hazard", d365.TypesWritten.Single());   // a blind count made before uses the hazard settings
        await svc.HoldAsync(Co, id, true, Sup, default);
        Assert.Equal("ON_HOLD", (await svc.PostAsync(Co, id, Sup, default)).ErrorCode);
        await svc.HoldAsync(Co, id, false, Sup, default);
        d365.Parameters[0] = d365.Parameters[0] with { AllowPosting = false };
        var refused = await svc.PostAsync(Co, id, Sup, default);
        Assert.Equal("POSTING_NOT_ALLOWED", refused.ErrorCode);
        Assert.Contains("Post JN-", refused.Message);
        Assert.Empty(d365.Posted);
        d365.Parameters[0] = d365.Parameters[0] with { AllowPosting = true };
        Assert.Equal("POSTING_NOT_ALLOWED", (await svc.PostAsync(Co, id, Sup, default)).ErrorCode);   // kept 5 minutes
        Assert.True((await svc.ParametersAsync("https://contoso.operations.dynamics.com", Co, default, fresh: true))![0].AllowPosting);
        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        Assert.Single(d365.Posted);
    }

    [Fact]
    public async Task Posting_parameter_wait_is_capped_when_D365FO_does_not_answer()
    {
        var (svc, d365, _) = New();
        var h = new CountHeader { Resource = D365, Company = Co, Type = "Cycle", JournalId = "JN-1" };
        var read = await svc.ParameterForAsync(h, TimeSpan.FromSeconds(5), default);   // answers: read
        Assert.True(read.Reached && read.Row!.AllowPosting);
        d365.Hang = true;
        var fresh = New();
        fresh.D365.Hang = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var none = await fresh.Svc.ParameterForAsync(h, TimeSpan.FromMilliseconds(200), default);       // never read: not reached
        Assert.False(none.Reached);
        Assert.Null(none.Row);
        var cached = await svc.ParameterForAsync(h, TimeSpan.FromMilliseconds(200), default);           // read before: the rows kept
        Assert.True(cached.Reached && cached.Row!.AllowPosting);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True((await svc.ParametersAsync(D365, Co, default))![0].AllowPosting);                      // cached rows still served
    }

    [Fact]
    public async Task A_journal_deleted_in_D365FO_is_marked_missing_and_written_again()
    {
        var (svc, d365, store) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        await svc.CreateJournalAsync(Co, id, Sup, default);
        var first = (await svc.ViewAsync(Co, id, default))!.Header.JournalId;
        d365.Delete(first);
        Assert.Equal("NOTHING_MISSING", (await svc.RewriteMissingAsync(Co, id, Sup, default)).ErrorCode);   // not known missing yet
        await svc.SweepAsync(Co, default);                                                                   // the timer notices
        Assert.True((await svc.ViewAsync(Co, id, default))!.Header.Journals.Single().Missing);
        Assert.Equal("POST_FAILED", (await svc.PostAsync(Co, id, Sup, default)).ErrorCode);
        Assert.Empty(d365.Posted);
        Assert.True((await svc.RewriteMissingAsync(Co, id, Sup, default)).Success);
        var h = (await svc.ViewAsync(Co, id, default))!.Header;
        Assert.NotEqual(first, h.JournalId);
        Assert.False(h.Journals.Single().Missing);
        Assert.Empty(d365.Posted);                                                                           // writing again never posts
        Assert.True((await svc.PostAsync(Co, id, Sup, default)).Success);
        Assert.Equal(h.JournalId, d365.Posted.Single());
    }

    [Fact]
    public async Task Posting_a_deleted_journal_marks_it_missing()
    {
        var (svc, d365, _) = New();
        var id = await Released(svc, "F01");
        await svc.SubmitBinAsync(Co, id, "F01", "s1", false, [L("40115", 3)], "d1", Worker(), default);
        await svc.AcceptAllAsync(Co, id, Sup, default);
        await svc.CreateJournalAsync(Co, id, Sup, default);
        d365.Delete((await svc.ViewAsync(Co, id, default))!.Header.JournalId);
        Assert.Equal("POST_FAILED", (await svc.PostAsync(Co, id, Sup, default)).ErrorCode);
        Assert.True((await svc.ViewAsync(Co, id, default))!.Header.Journals.Single().Missing);
    }

    [Fact]
    public async Task The_company_log_is_read_in_one_call_with_each_line_s_count()
    {
        var (svc, _, store) = New();
        var a = await Released(svc, "F01");
        var b = await Released(svc, "F02");
        var log = await store.GetCompanyLogAsync(Co, default);
        Assert.Contains(log, r => r.CountId == a);
        Assert.Contains(log, r => r.CountId == b);
        Assert.Equal((await store.GetLogAsync(Co, a, default)).Count + (await store.GetLogAsync(Co, b, default)).Count, log.Count);
        Assert.Empty(await store.GetCompanyLogAsync("other", default));
    }
}
