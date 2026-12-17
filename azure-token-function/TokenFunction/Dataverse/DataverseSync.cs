// The two-way sync with our Dataverse tables (docs/powerapps-plan.md, sections 3 and 7). Off unless DATAVERSE_URL is set.
using HsMobileOps.TokenFunction.Users;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Dataverse;

public sealed class DataverseSync(DataverseUp up, DataverseDown down, UserDirectory users, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    private Func<bool> For(TimeSpan budget)
    {
        var until = _clock() + budget;
        return () => _clock() < until;
    }

    private async Task<Dictionary<string, List<HubUser>>> LinkedAsync(CancellationToken ct) => LinkedAccounts.Of(await users.ListAsync("*", ct));

    /// <summary>The handhelds' bins first, then the workers, then the counts - with what those bins changed.</summary>
    public Task CountsAsync(TimeSpan budget, CancellationToken ct) => RunAsync(async () =>
    {
        var more = For(budget);
        var linked = await LinkedAsync(ct);
        await up.RunAsync(linked, more, ct);
        await down.WorkersAsync(linked, more, ct);
        foreach (var company in DataverseDown.StoresOf(linked).GroupBy(s => s.Company))
            await EachAsync(company.Key, () => down.CountsAsync(company.Key, company.Select(s => s.Store).ToHashSet(), more, ct));
    });

    /// <summary>Each store's locations, items, barcodes, units and variants.</summary>
    public Task ItemsAsync(string resource, TimeSpan budget, CancellationToken ct) => RunAsync(async () =>
    {
        var more = For(budget);
        foreach (var (company, store) in DataverseDown.StoresOf(await LinkedAsync(ct)))
            if (more()) await EachAsync($"{company} {store}", () => down.StoreAsync(resource, company, store, more, ct));
    });

    /// <summary>One company or store that fails doesn't stop the others.</summary>
    private async Task EachAsync(string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is not (OperationCanceledException or DataverseException)) { logger.LogWarning("dataverse {What} failed: {Error}", what, e.Message); }
    }

    private async Task RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (DataverseException e) { logger.LogWarning("dataverse: stopped until the next run: {Error}", e.Message); }
    }
}

/// <param name="sync">Null while DATAVERSE_URL is not set.</param>
public sealed class DataverseFunctions(Lazy<DataverseSync?> sync, Lazy<TokenService> service)
{
    /// <summary>Every minute: bins closed on Power Apps handhelds, then the workers and counts that changed.</summary>
    [Function("dataverseCounts")]
    public Task Counts([TimerTrigger("0 */1 * * * *")] TimerInfo timer, CancellationToken ct) =>
        sync.Value?.CountsAsync(TimeSpan.FromMinutes(4), ct) ?? Task.CompletedTask;

    /// <summary>Every 5 minutes: the stores' items and locations that changed, for up to 10 minutes; a first fill carries on in the next run.</summary>
    [Function("dataverseItems")]
    public Task Items([TimerTrigger("0 4-59/5 * * * *")] TimerInfo timer, CancellationToken ct) =>
        sync.Value?.ItemsAsync(service.Value.DefaultResource, TimeSpan.FromMinutes(10), ct) ?? Task.CompletedTask;
}
