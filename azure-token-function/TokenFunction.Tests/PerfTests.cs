using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

/// <summary>
/// Timings of a large count through the portal with Table Storage's round trip simulated (each store
/// call waits <see cref="Latency"/>). Runs only when PERF_OUT names a file for the results:
///   $env:PERF_OUT='perf.txt'; dotnet test --filter PerfTests
/// </summary>
public class PerfTests
{
    private static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(10);

    /// <summary>Every ICountStore call waits the latency first, as a Table Storage round trip would.</summary>
    public class SlowStore : DispatchProxy
    {
        public ICountStore Inner = null!;
        public int Calls;
        protected override object? Invoke(MethodInfo? m, object?[]? args)
        {
            Interlocked.Increment(ref Calls);
            Thread.Sleep(Latency);
            return m!.Invoke(Inner, args);
        }
    }

    [Fact]
    public async Task Large_counts_through_the_portal()
    {
        var outFile = Environment.GetEnvironmentVariable("PERF_OUT");
        if (string.IsNullOrEmpty(outFile)) return;
        ThreadPool.SetMinThreads(64, 64);
        var report = new StringBuilder();
        foreach (var (bins, perBin) in new[] { (1, 1500), (100, 15), (1000, 2) })
            await Scenario(bins, perBin, report);
        File.WriteAllText(outFile, report.ToString());
    }

    private static async Task Scenario(int binCount, int perBin, StringBuilder report)
    {
        var store = DispatchProxy.Create<ICountStore, SlowStore>();
        var slow = (SlowStore)(object)store;
        slow.Inner = new MemoryCountStore();
        var d365 = new FakeD365Counting();
        var users = new UserDirectory(new MemoryUserStore());
        var counts = new CountService(store, d365, NullLogger.Instance);
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 3)).ToArray());
        var api = new PortalApi(users, counts, store, new SessionTokens(key), () => "https://contoso.operations.dynamics.com");
        const string salt = "AAECAwQFBgcICQoLDA0ODw==";
        await users.SaveAsync(new HubUser
        {
            Company = "BSP", UserId = "SUP", Name = "SUP", PasswordHash = UserDirectory.Hash("pass1234", salt, 1000, sha256: false), PasswordSalt = salt, HashIterations = 1000,
            Active = true, CountSupervisor = true, PortalAdmin = true, Warehouses = ["S0104"],
        }, default);
        string? cookie = null;
        async Task<(int Status, JsonNode? Body, long Ms)> Call(string method, string path, object? body = null)
        {
            var sw = Stopwatch.StartNew();
            var a = await api.HandleAsync(new PortalRequest(method, path, new Dictionary<string, string> { ["company"] = "BSP" }, cookie,
                body is null ? "" : System.Text.Json.JsonSerializer.Serialize(body), "application/json"), default);
            sw.Stop();
            if (a.Headers.TryGetValue("Set-Cookie", out var set)) cookie = $"{PortalApi.CookieName}={set.Split(';')[0][(PortalApi.CookieName.Length + 1)..]}";
            var s = Encoding.UTF8.GetString(a.Body);
            return (a.Status, s.StartsWith('{') || s.StartsWith('[') ? JsonNode.Parse(s) : null, sw.ElapsedMilliseconds);
        }
        await Call("POST", "signin", new { userId = "SUP", pin = "pass1234" });
        var binIds = Enumerable.Range(1, binCount).Select(i => $"B{i:0000}").ToArray();
        var created = await Call("POST", "counts", new { store = "S0104", type = "Hazard", bins = binIds.Select(b => new { binId = b }).ToArray(), release = true });
        var id = created.Body!["countId"]!.GetValue<string>();

        var item = 0;
        var sw = Stopwatch.StartNew();
        await CountService.Each(binIds.Select((b, i) => (b, Lines: Enumerable.Range(0, perBin).Select(_ => new CountLine { ItemId = $"I{Interlocked.Increment(ref item):00000}", Quantity = 3, WMSLocationId = "A-01" }).ToList())),
            async (x, _) => await counts.SubmitBinAsync("BSP", id, x.b, "s" + x.b, false, x.Lines, "d1", new Actor("W", "Handheld d1"), default), default);
        var submit = sw.ElapsedMilliseconds;

        report.AppendLine($"== {binCount} bin(s) x {perBin} items = {binCount * perBin} lines (store call {Latency.TotalMilliseconds} ms) ==");
        report.AppendLine($"submit all bins (16 handhelds at once)   {submit,7} ms");
        void Line(string what, (int Status, JsonNode? Body, long Ms) r, int calls) => report.AppendLine($"{what,-40} {r.Ms,7} ms  status {r.Status}  store calls {calls}");
        async Task<(int Status, JsonNode? Body, long Ms)> Timed(string what, string method, string path, object? body = null)
        {
            var before = slow.Calls;
            var r = await Call(method, path, body);
            Line(what, r, slow.Calls - before);
            return r;
        }
        await Timed("review open, first (on-hand read)", "GET", $"counts/{id}");
        await Timed("review open, again (20 s refresh)", "GET", $"counts/{id}");
        await Timed("item names", "GET", $"counts/{id}/item-names");
        var latest = await Timed("items by location: latest-lines", "GET", $"counts/{id}/latest-lines");
        {
            // What the browser did before latest-lines: one call per bin, 6 at a time.
            var before = slow.Calls;
            var t = Stopwatch.StartNew();
            await Parallel.ForEachAsync(binIds, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (b, _) => await Call("GET", $"counts/{id}/bins/{b}/versions/1"));
            report.AppendLine($"{"items by location: a call per bin (old)",-40} {t.ElapsedMilliseconds,7} ms  store calls {slow.Calls - before}");
        }
        await Timed("one bin's versions", "GET", $"counts/{id}/bins/{binIds[0]}/versions/1");
        await Timed("accept all", "POST", $"counts/{id}/accept-all");
        await Timed("journal lines (before journal)", "GET", $"counts/{id}/journal-lines");
        var j = await Timed("create journal", "POST", $"counts/{id}/journal");
        await Timed("journal page lines", "GET", $"counts/{id}/journal-lines");
        report.AppendLine($"journal lines written: {d365.Written.SingleOrDefault().Lines?.Count}  ({j.Body?.ToJsonString()})");
        report.AppendLine();
    }
}
