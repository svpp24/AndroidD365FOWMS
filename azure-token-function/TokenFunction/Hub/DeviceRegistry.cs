// The device registry (docs/middleware-v2.md section 2): which handhelds exist, their keys, which
// are active, and the setup codes they join with. Ported from HSMobileOpsDeviceSetupService
// (registerDeviceKey, getDeviceKey), HSMobileOpsDevice (registerSignIn, checkDeviceLimit) and the
// setup code classes (HSMobileOpsDeviceSetupCodeNew / ShowQr / Revoke). The licence - how many
// devices may be active - stays D365FO's (licenceStatus).
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Hub;

public sealed record DeviceState(HubDevice? Device, Licence? Licence, string ErrorCode, string Message)
{
    public bool Ok => ErrorCode.Length == 0;
}

public sealed class DeviceRegistry(HubStores stores, ID365Hub d365, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long the gateway trusts what it read: a device deactivated in the portal is stopped within this.</summary>
    public static readonly TimeSpan CheckCache = TimeSpan.FromSeconds(30);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (DeviceState State, DateTimeOffset At)> _checked = new();
    private const string D = HubStores.DevicePk;

    public DateTimeOffset Now => _clock();

    /// <summary>HSMobileOpsDeviceSetupCode::hashOf: SHA-256 of the trimmed, upper-case code, lower-case hex.</summary>
    public static string HashOf(string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant())));

    /// <summary>HSMobileOpsDeviceSetupCodeNew::newCode: 16 random bytes as 32 upper-case hex characters.</summary>
    public static string NewCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public static string FriendlyName(string brand, string model) =>
        brand.Length > 0 && model.Length > 0 ? $"{brand} {model}" : brand.Length > 0 ? brand : model;

    public async Task<HubDevice?> GetAsync(string deviceId, CancellationToken ct) =>
        (await stores.Devices.GetAsync(D, deviceId.Trim(), ct))?.Value;

    public async Task<IReadOnlyList<HubDevice>> ListAsync(CancellationToken ct) =>
        (await stores.Devices.ListAsync(D, ct)).Select(r => r.Value).ToList();

    public async Task<int> ActiveCountAsync(CancellationToken ct) => (await ListAsync(ct)).Count(d => d.Active);

    public Task<Licence> LicenceAsync(string company, CancellationToken ct) => d365.LicenceAsync(company, ct);

    // ---------- devices ----------

    /// <summary>
    /// A device joining with a setup code (registerDeviceKey): the code must be known, open and not
    /// used up; the licence valid; and a new or deactivated device needs a free licence slot - an
    /// active one keeps its own. Answers the /api/register body (success false with a code when refused).
    /// </summary>
    public async Task<JsonObject> RegisterAsync(string code, string deviceId, string publicKey, string brand, string model,
        string platform, string platformVersion, string appVersion, CancellationToken ct)
    {
        if (code.Trim().Length == 0 || deviceId.Length == 0 || publicKey.Length == 0 || publicKey.Length > 400)
            return Refused("INVALID_REQUEST", "Setup code, device and device key are required.");
        for (var attempt = 0; ; attempt++)
        {
            var hash = HashOf(code);
            var row = (await stores.SetupCodes.ListAsync(HubStores.CodePk, ct)).FirstOrDefault(r => r.Value.CodeHash == hash);
            if (row is null) return Refused("CODE_UNKNOWN", "This setup code is not known. Ask your administrator for a new one.");
            var sc = row.Value;
            var now = _clock();
            if (sc.Closed) return Refused("CODE_EXPIRED", "This setup code has been closed. Ask your administrator for a new one.");
            if (sc.ExpiresUtc <= now) return Refused("CODE_EXPIRED", "This setup code has expired. Ask your administrator for a new one.");
            if (sc.Uses >= sc.MaxUses)
                return Refused("CODE_USED_UP", $"This setup code has already set up {sc.MaxUses} device(s). Ask your administrator for a new one.");

            var licence = await d365.LicenceAsync(sc.Company, ct);
            if (!licence.Valid) return Refused(licence.ErrorCode.Length > 0 ? licence.ErrorCode : "LICENSE_INVALID", licence.Message);
            var existing = await stores.Devices.GetAsync(D, deviceId, ct);
            if ((existing is null || !existing.Value.Active) && await ActiveCountAsync(ct) >= licence.MaxDevices)
                return Refused("DEVICE_LIMIT_REACHED",
                    $"This app is licensed for {licence.MaxDevices} device(s), and that many are already active. Deactivate one in Hub devices first.");

            // The code's use first (ETag): two devices racing for its last use can't both have it.
            sc.Uses++;
            sc.LastDeviceId = deviceId;
            try
            {
                await stores.SetupCodes.SaveAsync(HubStores.CodePk, sc.Id, sc, ct, row.ETag);
            }
            catch (ConcurrencyException) when (attempt < 5)
            {
                continue;
            }
            var device = existing?.Value ?? new HubDevice { DeviceId = deviceId, FirstSeen = now };
            Describe(device, brand, model, platform, platformVersion, appVersion);
            device.PublicKey = publicKey;
            device.KeyRegistered = now;
            device.Active = true;
            device.SetUpWith = $"{sc.Label} ({sc.Company})";
            device.LastCompany = sc.Company;
            await stores.Devices.SaveAsync(D, deviceId, device, ct);
            _checked.TryRemove(deviceId, out _);
            var active = await ActiveCountAsync(ct);
            return new JsonObject
            {
                ["success"] = true, ["errorCode"] = "", ["message"] = $"Device ready - {active} of {licence.MaxDevices} devices.",
                ["company"] = sc.Company, ["deviceName"] = device.Name.Length > 0 ? device.Name : deviceId,
                ["activeDevices"] = active, ["maxDevices"] = licence.MaxDevices,
            };
        }
    }

    private static JsonObject Refused(string code, string message) => new()
    {
        ["success"] = false, ["errorCode"] = code, ["message"] = message, ["company"] = "", ["deviceName"] = "", ["activeDevices"] = 0, ["maxDevices"] = 0,
    };

    private static void Describe(HubDevice d, string brand, string model, string platform, string platformVersion, string appVersion)
    {
        if (brand.Length > 0) d.Brand = Clip(brand, 60);
        if (model.Length > 0) d.Model = Clip(model, 60);
        // Recomputed every time (HSMobileOpsDevice::registerSignIn) unless an admin named it.
        if (!d.Renamed) d.Name = FriendlyName(d.Brand, d.Model);
        if (platform.Length > 0) d.Platform = Clip(platform, 20);
        if (platformVersion.Length > 0) d.PlatformVersion = Clip(platformVersion, 20);
        if (appVersion.Length > 0) d.AppVersion = Clip(appVersion, 40);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>
    /// The device as a signed request or the gateway sees it (getDeviceKey): known with a key,
    /// active, and the licence valid. Cached for <see cref="CheckCache"/> when <paramref name="cached"/>.
    /// </summary>
    public async Task<DeviceState> CheckAsync(string deviceId, CancellationToken ct, bool cached = false)
    {
        var now = _clock();
        if (cached && _checked.TryGetValue(deviceId, out var c) && now - c.At < CheckCache) return c.State;
        var device = await GetAsync(deviceId, ct);
        DeviceState state;
        if (device is null || device.PublicKey.Length == 0)
            state = new(device, null, "DEVICE_UNKNOWN", "This device has not been set up. Scan a device setup code.");
        else
        {
            var licence = await d365.LicenceAsync(device.LastCompany, ct);
            state = !licence.Valid ? new(device, licence, licence.ErrorCode.Length > 0 ? licence.ErrorCode : "LICENSE_INVALID",
                    licence.Message.Length > 0 ? licence.Message : "The app's license is not valid.")
                : !device.Active ? new(device, licence, "DEVICE_INACTIVE", "This device has been deactivated in Hub devices.")
                : new(device, licence, "", "");
        }
        _checked[deviceId] = (state, now);
        return state;
    }

    /// <summary>
    /// HSMobileOpsDevice::checkDeviceLimit: a device already known always passes - the limit only
    /// turns away a device never seen before when the licence is full.
    /// </summary>
    public async Task<bool> WithinLimitAsync(string deviceId, int maxDevices, CancellationToken ct) =>
        deviceId.Length == 0 || await GetAsync(deviceId, ct) is not null || await ActiveCountAsync(ct) < maxDevices;

    /// <summary>HSMobileOpsDevice::registerSignIn: the device's last worker and warehouse after a sign-in (or a launch, user blank).</summary>
    public async Task SeenAsync(string deviceId, string brand, string model, string platform, string platformVersion, string appVersion,
        string user, string site, string warehouse, string company, CancellationToken ct)
    {
        if (deviceId.Length == 0) return;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = await stores.Devices.GetAsync(D, deviceId, ct);
            var now = _clock();
            var d = row?.Value ?? new HubDevice { DeviceId = deviceId, Active = true, FirstSeen = now };
            Describe(d, brand, model, platform, platformVersion, appVersion);
            // A launch (no worker yet) keeps the last worker and warehouse, so the device list still shows them.
            if (user.Length > 0)
            {
                d.LastUser = user;
                d.LastSite = site;
                d.LastWarehouse = warehouse;
            }
            if (company.Length > 0) d.LastCompany = company.ToUpperInvariant();
            d.LastSignIn = now;
            try
            {
                await stores.Devices.SaveAsync(D, deviceId, d, ct, row?.ETag ?? "");
                return;
            }
            catch (ConcurrencyException)
            {
            }
        }
    }

    /// <summary>The device's waiting work count, after a syncWork or a backup.</summary>
    public async Task SetWaitingWorkAsync(string deviceId, int held, CancellationToken ct)
    {
        var row = await stores.Devices.GetAsync(D, deviceId, ct);
        if (row is null || row.Value.WaitingWork == held) return;
        row.Value.WaitingWork = held;
        try { await stores.Devices.SaveAsync(D, deviceId, row.Value, ct, row.ETag); }
        catch (ConcurrencyException) { } // the next sync sets it again
    }

    public async Task<bool> RenameAsync(string deviceId, string name, CancellationToken ct)
    {
        var row = await stores.Devices.GetAsync(D, deviceId, ct);
        if (row is null) return false;
        name = Clip(name.Trim(), 60);
        row.Value.Renamed = name.Length > 0;
        row.Value.Name = name.Length > 0 ? name : FriendlyName(row.Value.Brand, row.Value.Model);
        await stores.Devices.SaveAsync(D, deviceId, row.Value, ct);
        return true;
    }

    /// <summary>Deactivating frees a licence slot; activating needs one. Answers blank, or why not.</summary>
    public async Task<string> SetActiveAsync(string deviceId, bool active, CancellationToken ct)
    {
        var row = await stores.Devices.GetAsync(D, deviceId, ct);
        if (row is null) return "NO_DEVICE";
        if (active && !row.Value.Active)
        {
            var licence = await d365.LicenceAsync(row.Value.LastCompany, ct);
            if (await ActiveCountAsync(ct) >= licence.MaxDevices) return "DEVICE_LIMIT_REACHED";
        }
        row.Value.Active = active;
        await stores.Devices.SaveAsync(D, deviceId, row.Value, ct);
        _checked.TryRemove(deviceId, out _);
        return "";
    }

    // ---------- setup codes ----------

    /// <summary>
    /// What the device scans (DeviceSetupQr.kt): HSMODEV1: + base64url of
    /// {"v":1,"label","url","company","token","code"}. Made when the code is, shown once.
    /// </summary>
    public static string QrText(SetupCode sc, string code, string d365Url, string tokenUrl)
    {
        var json = new JsonObject
        {
            ["v"] = 1, ["label"] = sc.Label, ["url"] = d365Url.Trim(), ["company"] = sc.Company, ["token"] = tokenUrl.Trim().TrimEnd('/'), ["code"] = code,
        }.ToJsonString();
        return "HSMODEV1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public async Task<(SetupCode Code, string QrText)> CreateCodeAsync(string label, string company, int uses, int days, string d365Url,
        string tokenUrl, string createdBy, CancellationToken ct)
    {
        if (uses is < 1 or > 500 || days is < 1 or > 90) throw new ArgumentException("Devices must be 1 to 500 and days 1 to 90.");
        if (!tokenUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The token service address must start with https://");
        var code = NewCode();
        var now = _clock();
        var sc = new SetupCode
        {
            Id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant(), Label = label.Trim().Length > 0 ? Clip(label.Trim(), 60) : "Handhelds",
            Company = company.Trim().ToUpperInvariant(), CodeHash = HashOf(code), ExpiresUtc = now.AddDays(days), MaxUses = uses,
            Created = now, CreatedBy = createdBy,
        };
        await stores.SetupCodes.SaveAsync(HubStores.CodePk, sc.Id, sc, ct, "");
        return (sc, QrText(sc, code, d365Url, tokenUrl));
    }

    /// <summary>ShowQr: a new code for an open setup code; the QR code shown before stops working. Null when it isn't open.</summary>
    public async Task<string?> RegenerateAsync(string id, string d365Url, string tokenUrl, CancellationToken ct)
    {
        var row = await stores.SetupCodes.GetAsync(HubStores.CodePk, id, ct);
        if (row is null || row.Value.State(_clock()) != "Open") return null;
        var code = NewCode();
        row.Value.CodeHash = HashOf(code);
        await stores.SetupCodes.SaveAsync(HubStores.CodePk, id, row.Value, ct, row.ETag);
        return QrText(row.Value, code, d365Url, tokenUrl);
    }

    /// <summary>Revoke: no more devices join with it. Devices already set up keep working.</summary>
    public async Task<bool> CloseCodeAsync(string id, CancellationToken ct)
    {
        var row = await stores.SetupCodes.GetAsync(HubStores.CodePk, id, ct);
        if (row is null) return false;
        row.Value.Closed = true;
        await stores.SetupCodes.SaveAsync(HubStores.CodePk, id, row.Value, ct);
        return true;
    }

    public async Task<IReadOnlyList<SetupCode>> CodesAsync(CancellationToken ct) =>
        (await stores.SetupCodes.ListAsync(HubStores.CodePk, ct)).Select(r => r.Value).OrderByDescending(c => c.Created).ToList();
}
