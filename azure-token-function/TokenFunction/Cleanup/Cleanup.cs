// Clean-up, run by the middleware once a day (user, 1 Dec 2026: clean-up moved from D365FO to the
// middleware, and keep only what is needed - data kept is cost). Set per company in the portal
// (Admin > Clean-up). Each kind keeps its days; 0 keeps it for ever.
//
//   D365FO (HSMobileOpsMiddlewareSvc/cleanUp): posted and failed/cancelled postings in the posting
//   queue, counted lines of transferred stock counts in the control center
//   The middleware: the sign-in log, feedback (with its pictures and logs), finished counts
//   (posted or cancelled: the count, its bins, every version's lines and its log), finished hazard count requests
//   (created or failed, webhook delivered or given up: the request and its body; user, 6 Dec 2026)
//   The handhelds: their own clean-up settings, sent with every device-work answer
// Item sync files and pages, push tokens and replay checks clean themselves (SkuCache, PushService, nonces).
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Cleanup;

public sealed class CleanupSetup
{
    public bool Enabled { get; set; } = true;
    // D365FO
    public int PostedPostingsDays { get; set; } = 30;
    public int FailedPostingsDays { get; set; } = 30;
    // The middleware
    public int SignInLogDays { get; set; } = 90;
    public int FeedbackDays { get; set; } = 90;
    public int FinishedCountDays { get; set; } = 90;
    /// <summary>Hazard count requests from the outside system, once handled and their webhook done (user, 6 Dec 2026: none were ever removed).</summary>
    public int HazardRequestDays { get; set; } = 90;
    /// <summary>The results history of posted counts (counting plan phase 1): 400 days, so this year can be compared with last.</summary>
    public int CountResultDays { get; set; } = 400;
    // The handhelds
    public bool DeviceCleanup { get; set; } = true;
    public int FinishedJournalDays { get; set; } = 7;
    public int OrderHistoryDays { get; set; } = 30;
    public int OldWorkDays { get; set; } = 30;
    // The last run
    public DateTimeOffset? LastRunUtc { get; set; }
    public string LastRunResult { get; set; } = "";

    public string? Problem() =>
        new[] { PostedPostingsDays, FailedPostingsDays, SignInLogDays, FeedbackDays, FinishedCountDays, HazardRequestDays, CountResultDays, FinishedJournalDays, OrderHistoryDays, OldWorkDays }
            .Any(d => d is < 0 or > 3650) ? "Days must be 0 to 3650 (0 keeps the records)." : null;
}

/// <summary>D365FO's part of the clean-up.</summary>
public interface ID365Cleanup
{
    /// <summary>Answers D365FO's message ("Removed: ..."); throws UnavailableException when D365FO can't be reached.</summary>
    Task<string> CleanUpAsync(string company, int postedDays, int failedDays, CancellationToken ct);
}

public sealed class D365Cleanup(Func<TokenService> tokens) : ID365Cleanup
{
    public async Task<string> CleanUpAsync(string company, int postedDays, int failedDays, CancellationToken ct)
    {
        var t = tokens();
        var a = await t.CallAsync(t.DefaultResource, D365Hub.MiddlewarePath, "cleanUp", new JsonObject
        {
            ["DataAreaId"] = company, ["PostedDays"] = postedDays, ["FailedDays"] = failedDays,
        }, ct);
        return a["Success"]?.GetValue<bool>() == true
            ? a["Message"]?.ToString() ?? ""
            : $"D365FO refused: {a["ErrorCode"]} {a["Message"]}".Trim();
    }
}

public sealed class CleanupService(ICountStore countStore, CountService counts, HubStores hub, ID365Cleanup d365, ILogger logger,
    Func<DateTimeOffset>? clock = null, IRows<HazardRequest>? hazardRequests = null, CountResults? results = null, CountTotals? totals = null, CountReasons? reasons = null)
{
    public const string SettingName = "CLEANUP";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    public async Task<CleanupSetup> SetupAsync(string company, CancellationToken ct) =>
        await countStore.GetSettingAsync(company, SettingName, ct) is { } json
            ? JsonSerializer.Deserialize<CleanupSetup>(json, Json) ?? new CleanupSetup()
            : new CleanupSetup();

    public async Task SaveAsync(string company, CleanupSetup setup, CancellationToken ct)
    {
        var old = await SetupAsync(company, ct);
        setup.LastRunUtc = old.LastRunUtc; // the run's own record, not the form's
        setup.LastRunResult = old.LastRunResult;
        await countStore.SaveSettingAsync(company, SettingName, JsonSerializer.Serialize(setup, Json), ct);
    }

    /// <summary>The handhelds' clean-up settings, as the device-work answers carry them.</summary>
    public async Task<(bool DeviceCleanup, int FinishedJournalDays, int OrderHistoryDays, int OldWorkDays)> DeviceSettingsAsync(string company, CancellationToken ct)
    {
        var s = company.Length == 0 ? new CleanupSetup() : await SetupAsync(company, ct);
        return (s.DeviceCleanup, s.FinishedJournalDays, s.OrderHistoryDays, s.OldWorkDays);
    }

    /// <summary>One pass for a company: D365FO first (its own records), then the middleware's. Answers what was removed.</summary>
    public async Task<string> RunAsync(string company, CancellationToken ct)
    {
        var s = await SetupAsync(company, ct);
        string result;
        if (!s.Enabled)
        {
            result = "Clean-up is off - nothing removed.";
        }
        else
        {
            string inD365;
            try { inD365 = await d365.CleanUpAsync(company, s.PostedPostingsDays, s.FailedPostingsDays, ct); }
            catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException) { inD365 = "D365FO not reached - tried again tomorrow."; }
            // The results history: posted counts from before it was kept, once; then its old rows.
            var resultRows = 0;
            if (results is not null)
            {
                try
                {
                    await results.BackfillOnceAsync(company, ct);
                    resultRows = await results.CleanAsync(company, s.CountResultDays, ct);
                    // The Overview's daily totals and repeated differences (counting plan phase 3).
                    if (totals is not null) await totals.NightlyAsync(company, s.CountResultDays, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Results history of {Company} not cleaned", company); }
            }
            var signIns = await SignInLogAsync(company, s.SignInLogDays, ct);
            var feedback = await FeedbackAsync(company, s.FeedbackDays, ct);
            var finished = await FinishedCountsAsync(company, s.FinishedCountDays, ct);
            var requests = await HazardRequestsAsync(company, s.HazardRequestDays, ct);
            result = $"D365FO: {inD365} Middleware: {signIns} sign-ins, {feedback} feedback, {finished} finished counts, {requests} hazard requests, {resultRows} count results.";
        }
        s.LastRunUtc = Now;
        s.LastRunResult = result;
        await countStore.SaveSettingAsync(company, SettingName, JsonSerializer.Serialize(s, Json), ct);
        logger.LogInformation("clean-up {Company}: {Result}", company, result);
        return result;
    }

    private DateTimeOffset Before(int days) => Now.AddDays(-days);

    private async Task<int> SignInLogAsync(string company, int days, CancellationToken ct)
    {
        if (days <= 0) return 0;
        var old = (await hub.SignInLog.ListAsync(company, ct)).Where(r => r.Value.SignInUtc < Before(days)).ToList();
        await Parallel.ForEachAsync(old, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
            async (r, c) => await hub.SignInLog.DeleteAsync(company, r.Rk, c));
        return old.Count;
    }

    private async Task<int> FeedbackAsync(string company, int days, CancellationToken ct)
    {
        if (days <= 0) return 0;
        // Oldest first from the index once it is ready (6 Dec 2026); until then every row, as before.
        var old = (await hub.Feedback.ReadyAsync(TimeSpan.FromSeconds(30), ct)).Ready ? await hub.Feedback.OlderThanAsync(company, Before(days), ct)
            : (await hub.Feedback.ListAsync(HubStores.FeedbackPk, ct)).Select(r => r.Value)
                .Where(f => (f.Company.Length == 0 || f.Company.Equals(company, StringComparison.OrdinalIgnoreCase)) && f.SubmittedUtc < Before(days)).ToList();
        foreach (var f in old)
        {
            foreach (var n in f.Pictures) await hub.Blobs.DeleteAsync(AppDeviceServices.PicturePath(f.FeedbackId, n), ct);
            if (f.HasLogs) await hub.Blobs.DeleteAsync(AppDeviceServices.LogsPath(f.FeedbackId), ct);
            await hub.Feedback.DeleteAsync(HubStores.FeedbackPk, f.FeedbackId, ct);
        }
        return old.Count;
    }

    /// <summary>
    /// The company's hazard count requests received before the days: only finished ones (count created or the request
    /// failed) whose webhook is not still waiting to be delivered. Queued or undelivered ones are kept whatever their age.
    /// </summary>
    private async Task<int> HazardRequestsAsync(string company, int days, CancellationToken ct)
    {
        if (days <= 0 || hazardRequests is null) return 0;
        var old = (await hazardRequests.ListAsync(HazardHooks.RequestPk, ct, "Open", "0"))
            // No company (a request refused for not giving one): removed by any company's run, like feedback.
            .Where(r => (r.Value.Company.Length == 0 || r.Value.Company.Equals(company, StringComparison.OrdinalIgnoreCase)) && r.Value.Received < Before(days)
                && r.Value.State != HazardHooks.Queued && r.Value.Delivery != HazardHooks.DeliveryWaiting).ToList();
        await Parallel.ForEachAsync(old, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (r, c) =>
        {
            await hub.Blobs.DeleteAsync(HazardHooks.BodyPath(r.Value.RequestId), c);
            await hazardRequests.DeleteAsync(HazardHooks.RequestPk, r.Rk, c);
        });
        return old.Count;
    }

    /// <summary>Posted counts (from the day posted) and cancelled ones (from the day made), all of them.</summary>
    private async Task<int> FinishedCountsAsync(string company, int days, CancellationToken ct)
    {
        if (days <= 0) return 0;
        var removed = 0;
        foreach (var v in await counts.ListAsync(company, null, ct))
        {
            var finishedAt = v.State switch
            {
                CountStates.Posted => v.Header.Posted ?? v.Header.Created,
                CountStates.Cancelled => v.Header.Created,
                _ => (DateTimeOffset?)null,
            };
            if (finishedAt is null || finishedAt >= Before(days)) continue;
            await countStore.DeleteCountAsync(company, v.Header.CountId, ct);
            if (reasons is not null) await reasons.ForgetAsync(company, v.Header.CountId, ct);
            // The portal's stored copy of a big count's rows goes with it.
            foreach (var kind in Portal.PortalApi.RowFiles)
                await hub.Blobs.DeleteAsync(Portal.PortalApi.RowsPath(kind, company, v.Header.CountId), ct);
            removed++;
        }
        return removed;
    }
}
