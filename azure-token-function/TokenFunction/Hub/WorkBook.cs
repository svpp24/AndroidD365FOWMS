// Devices' unsent work kept in the hub (HSMobileOpsDeviceWorkService.syncWork / listWork), so a
// worker can carry on on another device, and a deactivated device's last copy (/api/backup) is not lost.
using System.Text;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Hub;

public sealed record WorkSync(string ErrorCode, string Message, int Stored, int Held);

public sealed class WorkBook(HubStores stores, DeviceRegistry registry, Func<DateTimeOffset>? clock = null)
{
    /// <summary>Payloads longer than this go to a blob, not the row.</summary>
    public const int MaxRowPayload = 30_000;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    private static string BlobPath(string deviceId, string key) => $"work/{Uri.EscapeDataString(deviceId)}/{Uri.EscapeDataString(key)}.json";

    private static string Text(JsonObject o, string name) => o[name] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "True" : "False",
        var n => n.ToJsonString(),
    };

    /// <summary>
    /// Saves the items (new or changed) of <paramref name="deviceId"/>. <paramref name="complete"/>: the items are the
    /// device's whole set - its other rows go, archived ones stay. <paramref name="removedKeysJson"/>: keys that went
    /// (without complete). <paramref name="clearDeviceId"/>: work restored here from that device - its copy for this worker goes.
    /// </summary>
    public async Task<WorkSync> SyncAsync(string company, string deviceId, string userName, string appVersion, string deviceModel,
        string itemsJson, bool complete, string clearDeviceId, string removedKeysJson, CancellationToken ct)
    {
        JsonArray items = [], removed = [];
        try
        {
            if (itemsJson.Trim().Length > 0) items = JsonNode.Parse(itemsJson) as JsonArray ?? throw new System.Text.Json.JsonException();
        }
        catch (System.Text.Json.JsonException)
        {
            return new("INVALID_REQUEST", "The work list could not be read.", 0, 0);
        }
        try
        {
            if (!complete && removedKeysJson.Trim().Length > 0) removed = JsonNode.Parse(removedKeysJson) as JsonArray ?? throw new System.Text.Json.JsonException();
        }
        catch (System.Text.Json.JsonException)
        {
            return new("INVALID_REQUEST", "The removed work list could not be read.", 0, 0);
        }

        var now = _clock();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var stored = 0;
        foreach (var item in items.OfType<JsonObject>())
        {
            var key = Text(item, "Key");
            if (key.Length == 0) continue;
            keys.Add(key);
            var payload = Text(item, "Payload");
            long.TryParse(Text(item, "CapturedMs"), out var ms);
            int.TryParse(Text(item, "LineCount"), out var lines);
            var row = new DeviceWorkRow
            {
                DeviceId = deviceId, WorkKey = key, Company = company, UserName = Text(item, "UserName"), WarehouseId = Text(item, "WarehouseId"),
                Kind = Text(item, "Kind"), Reference = Text(item, "Reference"), Summary = Text(item, "Summary"), LineCount = lines,
                CapturedUtc = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : now, UpdatedUtc = now, AppVersion = appVersion, DeviceModel = deviceModel,
                Archived = Text(item, "Archived").Equals("true", StringComparison.OrdinalIgnoreCase),
            };
            if (payload.Length > MaxRowPayload)
            {
                row.PayloadBlob = BlobPath(deviceId, key);
                await stores.Blobs.PutAsync(row.PayloadBlob, Encoding.UTF8.GetBytes(payload), "application/json", ct);
            }
            else
            {
                row.Payload = payload;
            }
            await stores.Work.SaveAsync(deviceId, key, row, ct);
            stored++;
        }

        var mine = await stores.Work.ListAsync(deviceId, ct);
        foreach (var r in mine)
        {
            var gone = !r.Value.Archived && (complete ? !keys.Contains(r.Rk) : removed.Any(k => k?.ToString() == r.Rk));
            if (gone) await DeleteAsync(r, ct);
        }
        if (clearDeviceId.Length > 0 && clearDeviceId != deviceId)
            foreach (var r in await stores.Work.ListAsync(clearDeviceId, ct))
                if (string.Equals(r.Value.UserName, userName, StringComparison.OrdinalIgnoreCase)) await DeleteAsync(r, ct);

        var held = (await stores.Work.ListAsync(deviceId, ct)).Count(r => !r.Value.Archived);
        await registry.SetWaitingWorkAsync(deviceId, held, ct);
        return new("", "", stored, held);
    }

    private async Task DeleteAsync(Row<DeviceWorkRow> r, CancellationToken ct)
    {
        if (r.Value.PayloadBlob.Length > 0) await stores.Blobs.DeleteAsync(r.Value.PayloadBlob, ct);
        await stores.Work.DeleteAsync(r.Pk, r.Rk, ct);
    }

    /// <summary>The worker's work held for other devices in the company, newest first, at most 200 (listWork).</summary>
    public async Task<IReadOnlyList<DeviceWorkRow>> OthersAsync(string company, string userName, string deviceId, CancellationToken ct)
    {
        var rows = (await stores.Work.ListAsync(null, ct, "UserName", userName.ToUpperInvariant()))
            .Select(r => r.Value)
            .Where(w => w.Company.Equals(company, StringComparison.OrdinalIgnoreCase) && w.DeviceId != deviceId && !w.Archived)
            .OrderByDescending(w => w.UpdatedUtc).Take(200).ToList();
        foreach (var w in rows.Where(w => w.PayloadBlob.Length > 0))
            w.Payload = await stores.Blobs.GetAsync(w.PayloadBlob, ct) is { } f ? Encoding.UTF8.GetString(f.Data) : "";
        return rows;
    }
}
