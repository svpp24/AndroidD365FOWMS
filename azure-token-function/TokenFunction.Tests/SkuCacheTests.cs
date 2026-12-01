// The item sync cache (Sku/SkuCache.cs): D365FO a fake, storage in memory.
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeSkuD365 : ISkuD365
{
    public readonly List<(string Op, JsonObject Request)> Calls = [];
    public int Downloads;
    public string BuiltAt = "2026-12-01T01:00:00";
    public byte[] Part = [1, 2, 3, 4, 5];
    public bool Corrupt;
    public string Scope = "";

    public Task<JsonObject> CallAsync(string resource, string operation, JsonObject request, CancellationToken ct)
    {
        lock (Calls) Calls.Add((operation, (JsonObject)request.DeepClone()));
        var sha = Convert.ToHexString(SHA256.HashData(Part)).ToLowerInvariant();
        JsonObject Ok(string rows) => new() { ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowsJson"] = rows, ["RowCount"] = 1,
            ["NextKey"] = "K2", ["HasMore"] = false, ["ServerUtc"] = "2026-12-01T10:00:00", ["Scope"] = Scope };
        return Task.FromResult(operation switch
        {
            "getSkuSnapshot" => Ok(new JsonObject
            {
                ["builtAtUtc"] = BuiltAt, ["scope"] = Scope,
                ["files"] = new JsonArray(new JsonObject { ["id"] = 5637144576L, ["area"] = "ITEMS", ["part"] = 1, ["bytes"] = Part.Length, ["rows"] = 40, ["sha256"] = sha }),
            }.ToJsonString()),
            "getSkuSnapshotPart" => request["AfterKey"]?.ToString() == "999" ? new JsonObject { ["Success"] = false, ["ErrorCode"] = "NOT_FOUND" }
                : request["Feed"]?.ToString() == "URL" ? Ok("https://d365/temp/part.zip") : Ok(Convert.ToBase64String(Part)),
            "getSkuPage" => Ok("[[\"A1\",\"Item\"]]"),
            _ => new JsonObject { ["Success"] = false },
        });
    }

    public Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        Interlocked.Increment(ref Downloads);
        return Task.FromResult(Corrupt ? [9, 9] : Part);
    }
}

public class SkuCacheTests
{
    private const string D365 = "https://contoso.operations.dynamics.com";
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");

    private (SkuCache Cache, FakeSkuD365 Fake, MemorySkuFiles Files) New()
    {
        var fake = new FakeSkuD365();
        var files = new MemorySkuFiles(() => _now);
        return (new SkuCache(fake, files, NullLogger.Instance, () => _now), fake, files);
    }

    private static JsonObject Req(params (string, string)[] p)
    {
        var o = new JsonObject { ["DataAreaId"] = "bsp", ["Warehouse"] = "AAC", ["Feed"] = "" };
        foreach (var (k, v) in p) o[k] = v;
        return o;
    }

    private int Count(FakeSkuD365 f, string op) => f.Calls.Count(c => c.Op == op);

    [Fact]
    public async Task The_snapshot_list_is_asked_of_D365FO_once_per_15_minutes_for_every_handheld()
    {
        var (cache, fake, _) = New();
        for (var i = 0; i < 100; i++)
            Assert.True((await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default))!["Success"]!.GetValue<bool>());
        Assert.Equal(1, Count(fake, "getSkuSnapshot"));
        // Another store of the same (blank) scope learns its scope once, then shares the list.
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(("Warehouse", "AAD")), default);
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(("Warehouse", "AAD")), default);
        Assert.Equal(2, Count(fake, "getSkuSnapshot"));
        _now = _now.AddMinutes(16);
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default);
        Assert.Equal(3, Count(fake, "getSkuSnapshot"));
    }

    [Fact]
    public async Task A_snapshot_file_is_copied_from_D365FO_once_checked_and_then_handed_out_as_a_link()
    {
        var (cache, fake, files) = New();
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default);
        var tasks = Enumerable.Range(0, 20).Select(_ => cache.HandleAsync(D365, "getSkuSnapshotPart", Req(("Feed", "URL"), ("AfterKey", "5637144576")), default));
        var answers = await Task.WhenAll(tasks);
        Assert.All(answers, a => Assert.StartsWith("memory://", a!["RowsJson"]!.ToString()));
        Assert.Equal(1, fake.Downloads);
        // The base64 answer comes from the copy too.
        var inline = await cache.HandleAsync(D365, "getSkuSnapshotPart", Req(("AfterKey", "5637144576")), default);
        Assert.Equal(Convert.ToBase64String(fake.Part), inline!["RowsJson"]!.ToString());
        Assert.Equal(1, Count(fake, "getSkuSnapshotPart"));
        Assert.Contains(files.Paths, p => p.EndsWith("/parts/5637144576.zip"));
    }

    [Fact]
    public async Task A_copy_that_is_not_intact_is_not_kept_and_D365FOs_refusals_reach_the_handheld()
    {
        var (cache, fake, files) = New();
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default);
        fake.Corrupt = true;
        Assert.Equal("NOT_INTACT", (await cache.HandleAsync(D365, "getSkuSnapshotPart", Req(("Feed", "URL"), ("AfterKey", "5637144576")), default))!["ErrorCode"]!.ToString());
        Assert.DoesNotContain(files.Paths, p => p.EndsWith(".zip"));
        Assert.Equal("NOT_FOUND", (await cache.HandleAsync(D365, "getSkuSnapshotPart", Req(("Feed", "URL"), ("AfterKey", "999")), default))!["ErrorCode"]!.ToString());
    }

    [Fact]
    public async Task Change_pages_are_shared_and_asked_since_the_start_of_the_day()
    {
        var (cache, fake, _) = New();
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default); // scope known: blank
        var a = await cache.HandleAsync(D365, "getSkuPage", Req(("Feed", "ITEMS"), ("ChangedSinceUtc", "2026-11-30T21:14:05"), ("PageSize", "5000")), default);
        var b = await cache.HandleAsync(D365, "getSkuPage", Req(("Feed", "ITEMS"), ("ChangedSinceUtc", "2026-11-30T03:50:00"), ("PageSize", "5000")), default);
        Assert.Equal(a!.ToJsonString(), b!.ToJsonString());
        Assert.Equal(1, Count(fake, "getSkuPage"));
        Assert.Equal("2026-11-30T00:00:00", fake.Calls.Single(c => c.Op == "getSkuPage").Request["ChangedSinceUtc"]!.ToString());
        // Another store of the same scope, once it is known (its snapshot list asked), shares them too.
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(("Warehouse", "AAD")), default);
        await cache.HandleAsync(D365, "getSkuPage", Req(("Feed", "ITEMS"), ("ChangedSinceUtc", "2026-11-30T12:00:00"), ("PageSize", "5000"), ("Warehouse", "AAD")), default);
        Assert.Equal(1, Count(fake, "getSkuPage"));
        // Another feed, key or a later window: asked again.
        await cache.HandleAsync(D365, "getSkuPage", Req(("Feed", "ITEMS"), ("AfterKey", "K2"), ("ChangedSinceUtc", "2026-11-30T21:14:05"), ("PageSize", "5000")), default);
        _now = _now.AddMinutes(15);
        await cache.HandleAsync(D365, "getSkuPage", Req(("Feed", "ITEMS"), ("ChangedSinceUtc", "2026-11-30T21:14:05"), ("PageSize", "5000")), default);
        Assert.Equal(3, Count(fake, "getSkuPage"));
    }

    [Fact]
    public async Task Upkeep_copies_a_new_build_before_handhelds_ask_and_the_portal_sees_it()
    {
        var (cache, fake, _) = New();
        await cache.HandleAsync(D365, "getSkuSnapshot", Req(), default);
        Assert.Equal(1, await cache.UpkeepAsync(D365, default));
        var s = Assert.Single(await cache.SnapshotsAsync(D365, "BSP", default));
        Assert.Equal(("", 1, 1, 40L), (s.Scope, s.Files, s.FilesCopied, s.Rows));
        Assert.Equal(0, await cache.UpkeepAsync(D365, default)); // nothing new
    }
}
