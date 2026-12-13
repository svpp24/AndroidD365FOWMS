// How D365FO reports a posting's outcome to the middleware (user, 13 Dec 2026). The middleware makes
// its own key (never typed or pasted by anyone), keeps it in its storage, and gives it, with the
// report URL, to D365FO through its own service (HSMobileOpsMiddlewareSvc/setPostingCallback), over
// the middleware's authenticated connection. D365FO signs each report with it (Outbox.Signed).
// Until D365FO has it (older model, or D365FO not reached yet) the outbox asks D365FO instead.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Sku;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Postings;

public sealed class Callback(IBlobs blobs, ISkuD365 d365, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    private const string Path = "postings/callback.json";
    private sealed record Saved(string Key, Dictionary<string, DateTimeOffset> GivenTo);
    private Saved? _saved;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task<byte[]> KeyAsync(CancellationToken ct) => Convert.FromBase64String((await LoadAsync(ct)).Key);

    private async Task<Saved> LoadAsync(CancellationToken ct)
    {
        if (_saved is not null) return _saved;
        await _gate.WaitAsync(ct);
        try
        {
            if (_saved is not null) return _saved;
            if (await blobs.GetAsync(Path, ct) is { } file) return _saved = JsonSerializer.Deserialize<Saved>(file.Data)!;
            _saved = new Saved(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), []);
            await blobs.PutAsync(Path, JsonSerializer.SerializeToUtf8Bytes(_saved), "application/json", ct);
            return _saved;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Gives D365FO the report URL and key, once a day per environment and company (or until it takes them).</summary>
    public async Task GiveAsync(string resource, string company, string url, CancellationToken ct)
    {
        var saved = await LoadAsync(ct);
        var id = resource + "|" + company.ToUpperInvariant();
        if (saved.GivenTo.TryGetValue(id, out var at) && _clock() - at < TimeSpan.FromDays(1)) return;
        try
        {
            var answer = await d365.CallServiceAsync(resource, "HSMobileOpsMiddlewareSvc", "setPostingCallback",
                new JsonObject { ["DataAreaId"] = company, ["Url"] = url, ["Key"] = saved.Key }, ct);
            if (answer["Success"]?.GetValue<bool>() != true) return;
            saved.GivenTo[id] = _clock();
            await blobs.PutAsync(Path, JsonSerializer.SerializeToUtf8Bytes(saved), "application/json", ct);
            logger.LogInformation("posting reports: D365FO {Company} has the report URL", company);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An older D365FO model without the operation: the outbox asks D365FO instead.
            logger.LogInformation("posting reports: not given to D365FO {Company} yet: {Error}", company, e.Message);
        }
    }
}
