// TableCountStore against Azurite (the local Table Storage emulator). Runs only when AZURITE_TABLES
// is set, e.g. UseDevelopmentStorage=true with azurite-table on 127.0.0.1:10002; otherwise it passes
// without doing anything, so a plain `dotnet test` doesn't need the emulator.
using Azure.Data.Tables;
using HsMobileOps.TokenFunction.Counting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class TableCountStoreTests
{
    [Fact]
    public async Task A_count_runs_end_to_end_on_table_storage()
    {
        var conn = Environment.GetEnvironmentVariable("AZURITE_TABLES");
        if (string.IsNullOrEmpty(conn)) return;
        var store = new TableCountStore(new TableServiceClient(conn));
        var d365 = new FakeD365Counting();
        var svc = new CountService(store, d365, NullLogger.Instance);
        var company = "T" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var sup = new Actor("SAHMED", "Portal");

        var created = await svc.CreateAsync("https://contoso.operations.dynamics.com", company, "S0104", CountTypes.Blind, "", "azurite",
            null, CountRules.Generate("F", 1, 2, 3).Select(b => new BinInput(b)).ToList(), true, sup, default);
        Assert.True(created.Success, created.Message);
        var id = $"S0104-C-0001";
        // 400 lines: more than one lines row (~30K characters each).
        var many = Enumerable.Range(1, 400).Select(i => new CountLine { ItemId = $"I{i:000}", Quantity = i }).ToList();
        Assert.True((await svc.SubmitBinAsync(company, id, "F01", "s1", false, many, "d1", new Actor("A", "Handheld d1"), default)).Success);
        Assert.Equal(400, (await store.GetLinesAsync(company, id, "F01", 1, default)).Count);
        Assert.True((await svc.SubmitBinAsync(company, id, "F02", "s2", true, [], "d2", new Actor("B", "Handheld d2"), default)).Success);
        Assert.True((await svc.DeleteBinAsync(company, id, "F03", sup, default)).Success);
        Assert.Equal(CountStates.Review, (await svc.ViewAsync(company, id, default))!.State);
        await svc.RecountAsync(company, id, ["F01"], sup, default);
        await svc.SubmitBinAsync(company, id, "F01", "s3", false, [new CountLine { ItemId = "I001", Quantity = 5 }], "d1", new Actor("A", "Handheld d1"), default);
        await svc.AcceptAllAsync(company, id, sup, default);
        Assert.True((await svc.CreateJournalAsync(company, id, sup, default)).Success);
        Assert.Equal(5m, d365.Written.Single().Lines.Single().Counted);
        // Stale ETag: someone changed the count in between.
        var a = (await store.GetCountAsync(company, "S0104", id, default))!;
        var b = (await store.GetCountAsync(company, "S0104", id, default))!;
        await store.SaveCountAsync(a, default);
        await Assert.ThrowsAsync<ConcurrencyException>(() => store.SaveCountAsync(b, default));
        Assert.Contains(company, await svc.CompaniesAsync(default));
        Assert.True((await store.GetLogAsync(company, id, default)).Count >= 6);
    }
}
