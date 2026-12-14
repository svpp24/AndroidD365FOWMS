// Handheld data (user, 3 Dec 2026): what the handhelds keep, how often each kind of data syncs, and
// when each last synced and is next due. The portal sets the times per company (Operations >
// Handheld data); every device work answer carries them (SyncPlan); the device reports its own
// times per kind with its check-in (SyncKindsJson), kept on DeviceCheckIn.
//
// A kind is only kept where a menu uses it: a company whose menus have no counting module sends no
// store counts, and so on. No menus at all: the handheld shows every module, so every kind is used.
//
// Stored in the hub container: handheld/sync/{COMPANY}.json.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Hub;

/// <summary>One kind of data's times: changes every <see cref="SyncMinutes"/> (0 = off), a full sync every <see cref="FullHours"/> (0 = always whole), full on Wi-Fi + charging only.</summary>
public sealed record HandheldSyncSetting(string Kind, int SyncMinutes, int FullHours, bool FullWifiCharging);

/// <summary>What one device last reported for a kind.</summary>
public sealed record DeviceSyncKind(string Kind, string LastUtc, string LastFullUtc, string NextUtc, long Rows, bool Ok);

/// <summary>A kind as the portal shows it: its settings, the menus that use it, and the fleet's times.</summary>
public sealed record HandheldDataRow(string Kind, string Label, string Detail, string[] Modules, bool Used, bool HasFull,
    HandheldSyncSetting Setting, int Devices, int UpToDate, string LastSyncUtc, string NextSyncUtc, string LastFullUtc, string NextFullUtc,
    List<BehindDevice> Behind);

public sealed record BehindDevice(string DeviceId, string Name, string LastUtc);

public sealed class HandheldSync(HubStores stores, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>A kind: its label, what it holds, the modules that use it, whether it has a separate full sync, and its defaults.</summary>
    public sealed record Kind(string Id, string Label, string Detail, string[] Modules, bool HasFull, HandheldSyncSetting Default);

    public static readonly Kind[] Kinds =
    [
        new("ITEMS", "Items and barcodes", "names, units, barcodes, categories",
            ["ON_HAND", "PO_RECEIVING", "TRANSFER_SHIP", "TRANSFER_RECEIVE", "INVENTORY_COUNT", "LOCATION_INQUIRY", "PO_CREATE", "TO_CREATE", "PO_CONFIRM", "PURCHASE_RETURN", "ITEMS_BY_CATEGORY", "PRICE_CHECK",
             "INVENTORY_ADJUSTMENT", "BOM_JOURNAL", "BREAKDOWN"],
            true, new("ITEMS", 120, 24, true)),
        new("COUNTS", "Store counts", "the store's open counts", ["INVENTORY_COUNT"], false, new("COUNTS", 15, 0, false)),
        new("VENDORS", "Vendors", "vendors and approved vendor rules", ["PO_CREATE", "PO_CONFIRM", "PURCHASE_RETURN"], false, new("VENDORS", 360, 0, false)),
        new("PURCHASE_ORDERS", "Open purchase orders", "for receiving offline", ["PO_RECEIVING", "PO_OF_TODAY", "PO_CONFIRM"], false, new("PURCHASE_ORDERS", 30, 0, false)),
        new("TRANSFERS", "Open transfer orders", "for shipping and receiving offline", ["TRANSFER_SHIP", "TRANSFER_RECEIVE", "TRANSFER_ORDERS"], false, new("TRANSFERS", 30, 0, false)),
    ];

    /// <summary>WorkManager's floor: a handheld never syncs a kind more often than this.</summary>
    public const int MinMinutes = 15;

    private static string Path(string company) => $"handheld/sync/{company.Trim().ToUpperInvariant()}.json";

    /// <summary>The company's settings, one per kind, defaults where none is saved.</summary>
    public async Task<List<HandheldSyncSetting>> SettingsAsync(string company, CancellationToken ct)
    {
        var saved = await stores.Blobs.GetAsync(Path(company), ct) is { } b
            ? JsonSerializer.Deserialize<List<HandheldSyncSetting>>(b.Data, Json) ?? []
            : [];
        return Kinds.Select(k => saved.FirstOrDefault(s => s.Kind == k.Id) is { } s ? s with { Kind = k.Id } : k.Default).ToList();
    }

    /// <summary>Saves the settings; answers the problem when one is out of range.</summary>
    public async Task<string?> SaveAsync(string company, IReadOnlyList<HandheldSyncSetting> settings, CancellationToken ct)
    {
        var current = await SettingsAsync(company, ct);
        foreach (var s in settings)
        {
            var kind = Kinds.FirstOrDefault(k => k.Id == s.Kind);
            if (kind is null) return $"Unknown data: {s.Kind}.";
            if (s.SyncMinutes != 0 && (s.SyncMinutes < MinMinutes || s.SyncMinutes > 7 * 24 * 60))
                return $"{kind.Label}: sync every {MinMinutes} minutes to 7 days, or 0 for off.";
            if (kind.HasFull && (s.FullHours < 0 || s.FullHours > 30 * 24))
                return $"{kind.Label}: full sync every 0 to 720 hours.";
            var i = current.FindIndex(c => c.Kind == s.Kind);
            current[i] = s with { FullHours = kind.HasFull ? s.FullHours : 0, FullWifiCharging = kind.HasFull && s.FullWifiCharging };
        }
        await stores.Blobs.PutAsync(Path(company), JsonSerializer.SerializeToUtf8Bytes(current, Json), "application/json", ct);
        return null;
    }

    /// <summary>The modules on the company's menus, less those switched off for every version; null when it has no menus (every module shows).</summary>
    public async Task<HashSet<string>?> ActiveModulesAsync(string company, CancellationToken ct)
    {
        var menus = (await stores.Menus.ListAsync(company, ct)).Select(r => r.Value).ToList();
        var off = (await stores.Switches.ListAsync(HubStores.SwitchPk, ct)).Select(x => x.Value)
            .Where(s => s.Disabled && s.AppVersions.Trim().Length == 0).Select(s => s.Module).ToHashSet();
        if (menus.Count == 0) return null;
        return menus.SelectMany(m => m.Lines).Where(l => l.LineType == "Module" && l.Module.Length > 0)
            .Select(l => l.Module).Where(m => !off.Contains(m)).ToHashSet();
    }

    /// <summary>The plan a device is sent (DeviceWork answers): each kind's times and whether the company's menus use it.</summary>
    public async Task<JsonArray> PlanAsync(string company, CancellationToken ct)
    {
        var plan = new JsonArray();
        if (company.Length == 0) return plan;
        var settings = await SettingsAsync(company, ct);
        var active = await ActiveModulesAsync(company, ct);
        foreach (var k in Kinds)
        {
            var s = settings.First(x => x.Kind == k.Id);
            plan.Add(new JsonObject
            {
                ["Kind"] = k.Id, ["SyncMinutes"] = s.SyncMinutes, ["FullHours"] = s.FullHours, ["FullWifiCharging"] = s.FullWifiCharging,
                ["Used"] = active is null || k.Modules.Any(active.Contains),
            });
        }
        return plan;
    }

    public static List<DeviceSyncKind> ParseKinds(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => new DeviceSyncKind(
                S(o["Kind"]), S(o["LastUtc"]), S(o["LastFullUtc"]), S(o["NextUtc"]),
                o["Rows"] is JsonValue r && r.TryGetValue<long>(out var n) ? n : 0,
                o["Ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var b) || b)).Where(k => k.Kind.Length > 0).ToList();
        }
        catch (JsonException)
        {
            return [];
        }

        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
    }

    private static DateTimeOffset? Time(string s) =>
        s.Length > 0 && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Utc(DateTimeOffset? t) => t?.UtcDateTime.ToString("o") ?? "";

    /// <summary>
    /// Operations > Handheld data: each kind with its settings and, over the company's handhelds seen in
    /// the last 7 days, the oldest last sync, the soonest next one and the handhelds that are behind
    /// (last sync more than twice the period ago).
    /// </summary>
    public async Task<List<HandheldDataRow>> StatusAsync(string company, IReadOnlyDictionary<string, string> deviceNames, CancellationToken ct)
    {
        var now = _clock();
        var settings = await SettingsAsync(company, ct);
        var active = await ActiveModulesAsync(company, ct);
        var devices = (await stores.CheckIns.ListAsync(HubStores.CheckInPk, ct)).Select(r => r.Value)
            .Where(h => h.Company.Equals(company, StringComparison.OrdinalIgnoreCase) && h.LastCheckIn > now.AddDays(-7))
            .Select(h => (h.DeviceId, Kinds: ParseKinds(h.SyncKindsJson))).Where(d => d.Kinds.Count > 0).ToList();
        var rows = new List<HandheldDataRow>();
        foreach (var k in Kinds)
        {
            var s = settings.First(x => x.Kind == k.Id);
            var used = active is null || k.Modules.Any(active.Contains);
            var reports = devices.Select(d => (d.DeviceId, Kind: d.Kinds.FirstOrDefault(x => x.Kind == k.Id))).Where(d => d.Kind is not null).ToList();
            var lasts = reports.Select(r => Time(r.Kind!.LastUtc)).ToList();
            var behindBefore = s.SyncMinutes > 0 ? now.AddMinutes(-2 * s.SyncMinutes) : (DateTimeOffset?)null;
            var behind = reports.Where(r => Time(r.Kind!.LastUtc) is not { } t || (behindBefore is { } b && t < b))
                .Select(r => new BehindDevice(r.DeviceId, deviceNames.GetValueOrDefault(r.DeviceId) ?? r.DeviceId, r.Kind!.LastUtc)).ToList();
            rows.Add(new HandheldDataRow(k.Id, k.Label, k.Detail, k.Modules, used, k.HasFull, s,
                reports.Count, reports.Count - behind.Count,
                Utc(lasts.Any(t => t is null) ? null : lasts.Min()),
                Utc(reports.Select(r => Time(r.Kind!.NextUtc)).Where(t => t is not null).Min()),
                Utc(reports.Select(r => Time(r.Kind!.LastFullUtc)).Where(t => t is not null).Min()),
                k.HasFull && s.FullHours > 0 ? Utc(reports.Select(r => Time(r.Kind!.LastFullUtc)).Where(t => t is not null).Min()?.AddHours(s.FullHours)) : "",
                behind));
        }
        return rows;
    }
}
