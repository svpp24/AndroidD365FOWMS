// Where a request's time goes, answered in a Server-Timing header (1 Dec 2026, app speed): the
// handheld's HTTP log shows it next to each call, e.g. "device;dur=12, d365;dur=310, total;dur=360".
using System.Diagnostics;

namespace HsMobileOps.TokenFunction;

public static class ServerTiming
{
    private static readonly AsyncLocal<List<string>?> Parts = new();
    private static readonly string Instance = (Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID") ?? Environment.MachineName) is { Length: > 6 } i ? i[^6..] : "local";
    private static readonly DateTimeOffset Started = DateTimeOffset.UtcNow;

    public static void Begin() => Parts.Value = [];

    /// <summary>Runs <paramref name="work"/> and notes how long it took under <paramref name="name"/>.</summary>
    public static async Task<T> Time<T>(string name, Func<Task<T>> work)
    {
        var w = Stopwatch.StartNew();
        try { return await work(); }
        finally { Note(name, w.Elapsed.TotalMilliseconds); }
    }

    public static void Note(string name, double ms)
    {
        var parts = Parts.Value;
        if (parts is null) return;
        lock (parts) parts.Add($"{name};dur={ms:0}");
    }

    /// <summary>The header value: the parts, the total, and which instance answered (and how long it has been up).</summary>
    public static string Header(double totalMs)
    {
        var parts = Parts.Value ?? [];
        lock (parts)
            return string.Join(", ", parts.Append($"total;dur={totalMs:0}")
                .Append($"inst;desc=\"{Instance} up {(DateTimeOffset.UtcNow - Started).TotalMinutes:0}m\""));
    }
}
