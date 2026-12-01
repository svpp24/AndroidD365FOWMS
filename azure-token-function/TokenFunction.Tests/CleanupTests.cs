// Clean-up in the middleware (Cleanup/Cleanup.cs): stores in memory, D365FO a fake.
using HsMobileOps.TokenFunction.Cleanup;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeD365Cleanup : ID365Cleanup
{
    public List<(string Company, int Posted, int Failed, int Stage)> Calls { get; } = [];
    public bool Down;
    public Task<string> CleanUpAsync(string company, int postedDays, int failedDays, int countStageDays, CancellationToken ct)
    {
        if (Down) throw new UnavailableException("down");
        Calls.Add((company, postedDays, failedDays, countStageDays));
        return Task.FromResult("Removed: 3 posted and 1 failed postings, 0 counted lines.");
    }
}

public class CleanupTests
{
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T21:40:00Z");

    private (CleanupService Svc, CountService Counts, MemoryCountStore Store, HubStores Hub, FakeD365Cleanup D365) New()
    {
        var store = new MemoryCountStore();
        var counts = new CountService(store, new FakeD365Counting(), NullLogger.Instance, () => _now);
        var hub = HubStores.InMemory();
        var d365 = new FakeD365Cleanup();
        return (new CleanupService(store, counts, hub, d365, NullLogger.Instance, () => _now), counts, store, hub, d365);
    }

    [Fact]
    public async Task Old_sign_ins_feedback_and_finished_counts_go_and_D365FO_is_told_the_days()
    {
        var (svc, counts, store, hub, d365) = New();
        await hub.SignInLog.SaveAsync("BSP", "old", new SignInLogEntry { Company = "BSP", SignInUtc = _now.AddDays(-91) }, default);
        await hub.SignInLog.SaveAsync("BSP", "new", new SignInLogEntry { Company = "BSP", SignInUtc = _now.AddDays(-5) }, default);
        await hub.Feedback.SaveAsync(HubStores.FeedbackPk, "f1", new HubFeedback { FeedbackId = "f1", Company = "BSP", SubmittedUtc = _now.AddDays(-100), Pictures = [1] }, default);
        await hub.Blobs.PutAsync(AppDeviceServices.PicturePath("f1", 1), [1], "image/jpeg", default);
        await hub.Feedback.SaveAsync(HubStores.FeedbackPk, "f2", new HubFeedback { FeedbackId = "f2", Company = "BSP", SubmittedUtc = _now.AddDays(-1) }, default);

        // A count cancelled long ago goes with its bins; an open one stays.
        _now = _now.AddDays(-120);
        await counts.CreateAsync("r", "BSP", "AAC", CountTypes.Blind, "", "", null, [new BinInput("A1")], true, new Actor("S", "P"), default);
        _now = _now.AddDays(120);
        await counts.CancelAsync("BSP", "AAC-C-0001", new Actor("S", "P"), default);
        await counts.CreateAsync("r", "BSP", "AAC", CountTypes.Blind, "", "", null, [new BinInput("B1")], true, new Actor("S", "P"), default);

        var result = await svc.RunAsync("BSP", default);
        Assert.Contains("1 sign-ins, 1 feedback, 1 finished counts", result);
        Assert.Equal(("BSP", 30, 30, 30), d365.Calls.Single());
        Assert.Equal(["new"], (await hub.SignInLog.ListAsync("BSP", default)).Select(r => r.Rk));
        Assert.Equal(["f2"], (await hub.Feedback.ListAsync(HubStores.FeedbackPk, default)).Select(r => r.Rk));
        Assert.Null(await hub.Blobs.GetAsync(AppDeviceServices.PicturePath("f1", 1), default));
        Assert.Equal(["AAC-C-0002"], (await counts.ListAsync("BSP", null, default)).Select(v => v.Header.CountId));
        Assert.Empty(await store.GetBinsAsync("BSP", "AAC-C-0001", default));
        Assert.Equal(result, (await svc.SetupAsync("BSP", default)).LastRunResult);
    }

    [Fact]
    public async Task Settings_are_kept_per_company_zero_keeps_and_off_removes_nothing()
    {
        var (svc, _, _, hub, d365) = New();
        await hub.SignInLog.SaveAsync("BSP", "old", new SignInLogEntry { Company = "BSP", SignInUtc = _now.AddDays(-400) }, default);
        await svc.SaveAsync("BSP", new CleanupSetup { SignInLogDays = 0, PostedPostingsDays = 7, FinishedJournalDays = 3 }, default);
        await svc.RunAsync("BSP", default);
        Assert.Single(await hub.SignInLog.ListAsync("BSP", default));
        Assert.Equal(7, d365.Calls.Single().Posted);
        Assert.Equal((true, 3, 30, 30), await svc.DeviceSettingsAsync("BSP", default));
        Assert.Equal((true, 7, 30, 30), await svc.DeviceSettingsAsync("BSR", default)); // another company: the defaults

        await svc.SaveAsync("BSP", new CleanupSetup { Enabled = false }, default);
        Assert.Equal("Clean-up is off - nothing removed.", await svc.RunAsync("BSP", default));
        Assert.Single(d365.Calls);
        Assert.NotNull(new CleanupSetup { FeedbackDays = -1 }.Problem());
    }

    [Fact]
    public async Task D365FO_unreachable_still_cleans_the_middleware()
    {
        var (svc, _, _, hub, d365) = New();
        d365.Down = true;
        await hub.SignInLog.SaveAsync("BSP", "old", new SignInLogEntry { Company = "BSP", SignInUtc = _now.AddDays(-91) }, default);
        Assert.Contains("D365FO not reached", await svc.RunAsync("BSP", default));
        Assert.Empty(await hub.SignInLog.ListAsync("BSP", default));
    }
}
