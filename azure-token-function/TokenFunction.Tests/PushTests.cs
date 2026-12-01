// Push to the handhelds (Push/Push.cs): FCM a fake, tokens in memory.
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeFcm : IFcmSender
{
    public bool Configured { get; set; } = true;
    public string ProjectId => "hub-test";
    public readonly List<(string Token, IReadOnlyDictionary<string, string> Data)> Sent = [];
    public HashSet<string> Gone { get; } = [];
    public Task<SendResult> SendAsync(string token, IReadOnlyDictionary<string, string> data, CancellationToken ct)
    {
        if (Gone.Contains(token)) return Task.FromResult(SendResult.Unregistered);
        Sent.Add((token, data));
        return Task.FromResult(SendResult.Sent);
    }
}

public class PushTests
{
    private const string Co = "bsp", D365 = "https://contoso.operations.dynamics.com";
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
    private static readonly Actor Sup = new("SAHMED", "Portal");

    private (CountService Counts, PushService Push, FakeFcm Fcm, MemoryPushTokens Tokens) New()
    {
        var fcm = new FakeFcm();
        var tokens = new MemoryPushTokens();
        var push = new PushService(fcm, tokens, NullLogger.Instance, "com.d365fo.mobileops.debug=1:1234567:android:abc", "AIzaTest", () => _now);
        var counts = new CountService(new MemoryCountStore(), new FakeD365Counting(), NullLogger.Instance, () => _now, push);
        return (counts, push, fcm, tokens);
    }

    [Fact]
    public async Task Released_recount_bins_added_and_cancelled_reach_the_stores_handhelds_only()
    {
        var (counts, push, fcm, _) = New();
        await push.RegisterAsync(Co, "S0104", "dev-1", "Aisha", "tok-1", "com.d365fo.mobileops.debug", default);
        await push.RegisterAsync(Co, "S0104", "dev-2", "Lena", "tok-2", "com.d365fo.mobileops.debug", default);
        await push.RegisterAsync(Co, "S0200", "dev-3", "Ravi", "tok-3", "com.d365fo.mobileops.debug", default);

        var draft = await counts.CreateAsync(D365, Co, "S0104", CountTypes.Hazard, "", "Front", null, [new BinInput("F01"), new BinInput("F02")], false, Sup, default);
        var id = (string)draft.Payload!.GetType().GetProperty("CountId")!.GetValue(draft.Payload)!;
        Assert.Empty(fcm.Sent); // a draft is not on the handhelds
        await counts.ReleaseAsync(Co, id, Sup, default);
        Assert.Equal(["tok-1", "tok-2"], fcm.Sent.Select(s => s.Token).Order());
        Assert.Equal(("count", id, "2 bins to count · Front"), (fcm.Sent[0].Data["kind"], fcm.Sent[0].Data["countId"], fcm.Sent[0].Data["body"]));

        fcm.Sent.Clear();
        await counts.SubmitBinAsync(Co, id, "F01", "s1", true, [], "dev-1", new Actor("Aisha", "Handheld"), default);
        await counts.RecountAsync(Co, id, ["F01"], Sup, default);
        Assert.Equal(("recount", "F01", "Count bin F01 again"), (fcm.Sent[0].Data["kind"], fcm.Sent[0].Data["bins"], fcm.Sent[0].Data["body"]));

        fcm.Sent.Clear();
        await counts.AddBinsAsync(Co, id, [new BinInput("F03")], 1, Sup, default);
        Assert.Equal("bin F03 to count", fcm.Sent[0].Data["body"]);

        fcm.Sent.Clear();
        await counts.CancelAsync(Co, id, Sup, default);
        Assert.Equal("cancelled", fcm.Sent[0].Data["kind"]);
        Assert.Equal(2, fcm.Sent.Count);
    }

    [Fact]
    public async Task A_handheld_is_registered_for_one_store_and_dead_or_old_tokens_are_dropped()
    {
        var (_, push, fcm, tokens) = New();
        await push.RegisterAsync(Co, "S0104", "dev-1", "Aisha", "tok-1", "p", default);
        await push.RegisterAsync(Co, "S0200", "dev-1", "Aisha", "tok-1b", "p", default); // moved store
        Assert.Empty(await tokens.ForStoreAsync(Co, "S0104", default));
        await push.RegisterAsync(Co, "S0200", "dev-2", "Lena", "tok-2", "p", default);
        await push.RegisterAsync(Co, "S0200", "dev-3", "Ravi", "tok-3", "p", default);
        fcm.Gone.Add("tok-2");
        _now = _now.AddDays(1);
        Assert.Equal(2, await push.NotifyStoreAsync(Co, "S0200", new Dictionary<string, string> { ["kind"] = "count" }, default));
        Assert.Equal(["dev-1", "dev-3"], (await tokens.ForStoreAsync(Co, "S0200", default)).Select(d => d.DeviceId).Order());
        _now = _now.AddDays(31);
        Assert.Equal(0, await push.NotifyStoreAsync(Co, "S0200", new Dictionary<string, string>(), default));
        Assert.Empty(await tokens.ForStoreAsync(Co, "S0200", default));
    }

    [Fact]
    public void The_app_gets_the_firebase_ids_only_when_push_is_set_up_for_its_package()
    {
        var (_, push, fcm, _) = New();
        dynamic on = push.ConfigFor("com.d365fo.mobileops.debug");
        Assert.True((bool)on.Enabled);
        Assert.Equal(("hub-test", "1234567", "AIzaTest"), ((string)on.ProjectId, (string)on.SenderId, (string)on.ApiKey));
        dynamic other = push.ConfigFor("com.d365fo.mobileops");
        Assert.False((bool)other.Enabled);
        fcm.Configured = false;
        Assert.False((bool)((dynamic)push.ConfigFor("com.d365fo.mobileops.debug")).Enabled);
    }

    [Fact]
    public void A_bad_service_account_key_leaves_push_off()
    {
        var sender = new FcmSender("{\"project_id\":\"x\",\"private_key\":\"not a key\",\"client_email\":\"a@b\"}", new HttpClient(), NullLogger.Instance);
        Assert.False(sender.Configured);
        Assert.False(new FcmSender(null, new HttpClient(), NullLogger.Instance).Configured);
    }
}
