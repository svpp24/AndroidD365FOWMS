// The app's non-data calls, answered by the hub itself through the gateway (docs/middleware-v2.md
// section 2), with the exact paths and JSON the app uses today (app/.../data/remote/dto):
//
//   POST /api/services/HSMobileOpsServiceGroup/{service}/{operation}   {"_request": {...}}
//
// The answer is the D365FO service contract's JSON - every field, blank strings for unset ones -
// with HTTP 200, refusals included (Success false, ErrorCode, Message), as AIF answered. The device
// is the gateway session's, never the body's. Operations not listed here go to D365FO if the
// gateway's allow-list has them (Gateway.Allowed), with the caller the middleware vouches for
// (CallerJson, AppUserServices.CallerAsync).
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Hub;

/// <summary>A request's fields, read leniently: strings trimmed, numbers and booleans from text too.</summary>
public sealed class Req(JsonObject o)
{
    public JsonObject Raw => o;
    public string S(string name) => (o[name] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var n => n.ToJsonString(),
    }).Trim();
    public bool B(string name) => o[name] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : bool.TryParse(v.ToString(), out b) && b);
    public long L(string name) => o[name] is JsonValue v && (v.TryGetValue<long>(out var n) || long.TryParse(v.ToString(), out n)) ? n : 0;
    public string Company => S("DataAreaId").ToUpperInvariant();
}

public sealed class AppApi(AppUserServices users, AppDeviceServices devices)
{
    /// <summary>service/operation the hub answers; everything else under HSMobileOpsServiceGroup goes on to D365FO.</summary>
    public static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "HSMobileOpsUserSvc/signIn", "HSMobileOpsUserSvc/changePassword", "HSMobileOpsUserSvc/setModulePermission", "HSMobileOpsUserSvc/getWorkerDirectory",
        "HSMobileOpsSessionSvc/startSession", "HSMobileOpsSessionSvc/peekSession", "HSMobileOpsSessionSvc/checkSession", "HSMobileOpsSessionSvc/endSession",
        "HSMobileOpsMenuSvc/getMenu", "HSMobileOpsUserWarehouseSvc/getUserWarehouses",
        "HSMobileOpsLicenseSvc/getLicense", "HSMobileOpsLicenseSvc/registerDevice",
        "HSMobileOpsDeviceWorkSvc/syncWork", "HSMobileOpsDeviceWorkSvc/listWork", "HSMobileOpsDeviceWorkSvc/getAppControl",
        "HSMobileOpsSignInLogSvc/logSession",
        "HSMobileOpsFeedbackSvc/submitFeedback", "HSMobileOpsFeedbackSvc/updateFeedback", "HSMobileOpsFeedbackSvc/listMyFeedback",
        "HSMobileOpsOrderCreateSvc/getModulePermissions",
        // The device's check-in and its item sync report: kept in the middleware (Device health), not D365FO.
        "HSMobileOpsSkuPageSvc/heartbeat", "HSMobileOpsSkuPageSvc/reportSync",
    };

    public static bool Handles(string path) =>
        path.StartsWith(Gateway.ServicesPrefix, StringComparison.Ordinal) && Operations.Contains(path[Gateway.ServicesPrefix.Length..]);

    /// <summary>Throws UnavailableException / ThrottledException when D365FO is needed and can't answer (the gateway's 503 / 429).</summary>
    public async Task<GatewayAnswer> HandleAsync(Session session, string path, byte[] body, CancellationToken ct)
    {
        JsonObject request;
        try
        {
            request = JsonNode.Parse(Encoding.UTF8.GetString(body))?["_request"] as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Answer(400, new JsonObject { ["Success"] = false, ["ErrorCode"] = "INVALID_REQUEST", ["Message"] = "The body must be {\"_request\": {...}}." });
        }
        var r = new Req(request);
        var d = session.DeviceId;
        var answer = path[Gateway.ServicesPrefix.Length..] switch
        {
            "HSMobileOpsUserSvc/signIn" => await users.SignInAsync(r, d, ct),
            "HSMobileOpsUserSvc/changePassword" => await users.ChangePasswordAsync(r, ct),
            "HSMobileOpsUserSvc/setModulePermission" => AppUserServices.SetModulePermission(),
            "HSMobileOpsUserSvc/getWorkerDirectory" => await users.WorkerDirectoryAsync(r, ct),
            "HSMobileOpsMenuSvc/getMenu" => await users.MenuAsync(r, ct),
            "HSMobileOpsUserWarehouseSvc/getUserWarehouses" => await users.UserWarehousesAsync(r, ct),
            "HSMobileOpsLicenseSvc/getLicense" => await users.GetLicenseAsync(r, ct),
            "HSMobileOpsLicenseSvc/registerDevice" => await users.RegisterDeviceAsync(r, d, ct),
            "HSMobileOpsSessionSvc/startSession" => await devices.SessionAsync("start", r, d, ct),
            "HSMobileOpsSessionSvc/peekSession" => await devices.SessionAsync("peek", r, d, ct),
            "HSMobileOpsSessionSvc/checkSession" => await devices.SessionAsync("check", r, d, ct),
            "HSMobileOpsSessionSvc/endSession" => await devices.SessionAsync("end", r, d, ct),
            "HSMobileOpsDeviceWorkSvc/syncWork" => await devices.SyncWorkAsync(r, d, ct),
            "HSMobileOpsSkuPageSvc/heartbeat" => await devices.HeartbeatAsync(r, d, ct),
            "HSMobileOpsSkuPageSvc/reportSync" => await devices.ReportSyncAsync(r, d, ct),
            "HSMobileOpsDeviceWorkSvc/listWork" => await devices.ListWorkAsync(r, d, ct),
            "HSMobileOpsDeviceWorkSvc/getAppControl" => await devices.AppControlAsync(r, ct),
            "HSMobileOpsSignInLogSvc/logSession" => await devices.LogSessionAsync(r, d, ct),
            "HSMobileOpsFeedbackSvc/submitFeedback" => await devices.SubmitFeedbackAsync(r, d, ct),
            "HSMobileOpsFeedbackSvc/updateFeedback" => await devices.UpdateFeedbackAsync(r, ct),
            "HSMobileOpsFeedbackSvc/listMyFeedback" => await devices.ListFeedbackAsync(r, ct),
            "HSMobileOpsOrderCreateSvc/getModulePermissions" => await users.ModulePermissionsAsync(r, ct),
            _ => new JsonObject { ["Success"] = false, ["ErrorCode"] = "NO_OPERATION", ["Message"] = "The middleware has no such operation." },
        };
        return Answer(200, answer);
    }

    /// <summary>The CallerJson the gateway puts into a request it forwards to D365FO (AppUserServices.CallerAsync).</summary>
    public async Task<string> CallerJsonAsync(Session session, JsonObject request, CancellationToken ct) =>
        (await users.CallerAsync(new Req(request), session.DeviceId, ct)).ToJsonString();

    private static GatewayAnswer Answer(int status, JsonObject body) =>
        new(status, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, Encoding.UTF8.GetBytes(body.ToJsonString()));

    /// <summary>utcdatetime as D365FO's DateTimeUtil::toStr writes it (the app reads it so).</summary>
    public static string UtcText(DateTimeOffset? t) => t is { } v ? v.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "";
}

/// <summary>Who the worker is: sign-in, PIN change, menus, warehouses, the licence (HSMobileOpsUserService and friends).</summary>
public sealed class AppUserServices(UserDirectory users, DeviceRegistry registry, ID365Hub d365, HubStores stores, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long before expiry a sign-in carries a renewal warning (HSMobileOpsUserService.LicenseWarningDays).</summary>
    public const int LicenseWarningDays = 30;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    private static JsonObject Fail(JsonObject response, string code, string message)
    {
        response["Success"] = false;
        response["ErrorCode"] = code;
        response["Message"] = message;
        return response;
    }

    public static string LimitMessage(int max) =>
        $"This app is licensed for {max} device(s), and that many are already active. Contact your administrator.";

    /// <summary>
    /// HSMobileOpsUserService.signIn. Licence first (a licence problem is never confused with a wrong
    /// PIN), then the device limit, then the user: unknown and wrong PIN answer alike; 5 wrong PINs
    /// lock the user ID for 15 minutes; deactivated users are refused; no warehouse is its own answer.
    /// </summary>
    public async Task<JsonObject> SignInAsync(Req r, string deviceId, CancellationToken ct)
    {
        var response = new JsonObject
        {
            ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["UserName"] = "", ["DisplayName"] = "", ["PersonnelNumber"] = "",
            ["IsSupervisor"] = false, ["IsCycleCountSupervisor"] = false, ["MaxOverPercent"] = 0, ["MaxOverQty"] = 0, ["MustChangePassword"] = false,
            ["Warehouses"] = new JsonArray(), ["LicenseWarning"] = "", ["ModulePermissions"] = new JsonArray(),
        };
        var company = r.Company;
        var userName = r.S("UserName");
        var password = r.Raw["Password"]?.ToString() ?? "";
        if (company.Length == 0 || userName.Length == 0 || password.Length == 0)
            return Fail(response, "INVALID_REQUEST", "Company, user name and password are all required");

        var now = _clock();
        var user = await users.GetAsync(company, userName, ct);
        // Deliberately the same answer as a wrong PIN: anything else tells someone which IDs exist.
        if (user is null) return Fail(response, "INVALID_CREDENTIALS", "That user name and password do not match");
        var state = await users.StateAsync(user.UserId, ct);
        if (state.LockedUntil > now)
            return Fail(response, "LOCKED_OUT", $"Too many failed attempts. Try again after {AppApi.UtcText(state.LockedUntil)}.");
        if (!user.Active) return Fail(response, "INACTIVE", "This account has been deactivated");
        if (!UserDirectory.Verify(password, user))
        {
            await users.RecordFailureAsync(user.UserId, ct);
            return Fail(response, "INVALID_CREDENTIALS", "That user name and password do not match");
        }
        // Older SHA-1 hashes are made again with SHA-256 at the first sign-in that proves the password.
        if (UserDirectory.NeedsRehash(user))
        {
            UserDirectory.Rehash(user, password);
            await users.SaveAsync(user, ct);
        }
        // Handhelds only for users given "Allow device login" (user, 2 Dec 2026) - checked after the PIN,
        // so it doesn't tell anyone which IDs exist.
        if (!user.AllowDeviceLogin)
            return Fail(response, "NO_DEVICE_LOGIN", "You can't sign in on handhelds. Ask your administrator to turn on Allow device login for you in Users.");
        // The licence after the password (7 Dec 2026): a wrong password is answered without waiting on D365FO.
        Licence licence;
        try
        {
            licence = await d365.LicenceAsync(company, ct);
        }
        catch (UnavailableException)
        {
            return Fail(response, "D365_UNAVAILABLE", "D365FO could not be reached to check the app's license. Try again shortly.");
        }
        if (!licence.Valid) return Fail(response, licence.ErrorCode, licence.Message);
        if (licence.Known && !await registry.WithinLimitAsync(deviceId, licence.MaxDevices, ct))
            return Fail(response, "DEVICE_LIMIT_REACHED", LimitMessage(licence.MaxDevices));
        if (licence.ExpiresUtc is { } expires && (expires - now).TotalDays <= LicenseWarningDays)
        {
            var days = Math.Max(0, (int)(expires - now).TotalDays);
            response["LicenseWarning"] = $"This app's license expires in {days} day(s) (on {expires.UtcDateTime:yyyy-MM-dd}). Contact your administrator to renew.";
        }

        state.FailedAttempts = 0;
        state.LockedUntil = null;
        state.LastSignIn = now;
        await users.SaveStateAsync(user.UserId, state, ct);

        response["UserName"] = user.UserId;
        response["DisplayName"] = user.Name;
        response["PersonnelNumber"] = user.PersonnelNumber;
        response["IsSupervisor"] = user.IsSupervisor;
        response["IsCycleCountSupervisor"] = false; // the flag is gone (2 Dec 2026); old apps read false
        response["MaxOverPercent"] = user.MaxOverPercent;
        response["MaxOverQty"] = user.MaxOverQty;
        // A PIN, or a password short of the rule (6 Dec 2026): the app asks for a new password after this sign-in.
        response["MustChangePassword"] = user.MustChangePassword || UserDirectory.PasswordProblem(password).Length > 0;
        var warehouses = await WarehousesAsync(user, ct);
        response["Warehouses"] = warehouses;
        response["ModulePermissions"] = new JsonArray(Portal.HubAdmin.RightsForApp(user.Modules).Select(m => (JsonNode)new JsonObject { ["Module"] = m.Module, ["IsAllowed"] = m.Allowed }).ToArray());
        if (warehouses.Count == 0) return Fail(response, "NO_WAREHOUSE", "No warehouse is assigned to this user");

        // The device's last worker and warehouse - never stops the sign-in.
        try
        {
            var def = warehouses.OfType<JsonObject>().FirstOrDefault(w => w["IsDefault"]!.GetValue<bool>());
            await registry.SeenAsync(deviceId, r.S("DeviceBrand"), r.S("DeviceModel"), r.S("Platform"), r.S("PlatformVersion"), r.S("AppVersionName"),
                user.UserId, def?["SiteId"]?.ToString() ?? "", def?["WarehouseId"]?.ToString() ?? "", company, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
        response["Success"] = true;
        return response;
    }

    /// <summary>
    /// The user's warehouses by ID, exactly one default: the one marked, or the only one when there
    /// is just one (HSMobileOpsUserWarehouse::findDefault). Names from D365FO, cached daily.
    /// </summary>
    public async Task<JsonArray> WarehousesAsync(HubUser user, CancellationToken ct)
    {
        var names = user.Warehouses.Count == 0 ? new Dictionary<string, Warehouse>() : await d365.WarehousesAsync(user.Company, ct);
        // Only warehouses the Inventory hub uses (D365FO's list comes filtered); when D365FO could
        // not be read, the user's own list stands.
        var ids = user.Warehouses.Where(w => names.Count == 0 || names.ContainsKey(w)).Order(StringComparer.Ordinal).ToList();
        var def = ids.Contains(user.DefaultWarehouse) ? user.DefaultWarehouse : ids.Count == 1 ? ids[0] : "";
        return new JsonArray(ids.Select(id => (JsonNode)new JsonObject
        {
            ["SiteId"] = user.Sites.GetValueOrDefault(id) is { Length: > 0 } site ? site : names.GetValueOrDefault(id)?.SiteId ?? "",
            ["WarehouseId"] = id,
            ["WarehouseName"] = names.GetValueOrDefault(id)?.Name ?? "",
            ["IsDefault"] = id == def,
        }).ToArray());
    }

    /// <summary>HSMobileOpsUserService.changePassword: the current PIN is needed even for a forced change.</summary>
    public async Task<JsonObject> ChangePasswordAsync(Req r, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "" };
        var current = r.Raw["CurrentPassword"]?.ToString() ?? "";
        var next = r.Raw["NewPassword"]?.ToString() ?? "";
        if (r.Company.Length == 0 || r.S("UserName").Length == 0 || current.Length == 0 || next.Length == 0)
            return Fail(response, "INVALID_REQUEST", "");
        var problem = UserDirectory.PasswordProblem(next);
        if (problem.Length > 0) return Fail(response, "POLICY", problem);
        var user = await users.GetAsync(r.Company, r.S("UserName"), ct);
        if (user is null || !user.Active || !UserDirectory.Verify(current, user))
            return Fail(response, "INVALID_CREDENTIALS", "That user name and password do not match");
        UserDirectory.SetPin(user, next);
        user.MustChangePassword = false;
        user.Modified = _clock();
        user.ModifiedBy = user.UserId;
        await users.SaveAsync(user, ct);
        var state = await users.StateAsync(user.UserId, ct);
        state.FailedAttempts = 0;
        state.LockedUntil = null;
        await users.SaveStateAsync(user.UserId, state, ct);
        response["Success"] = true;
        return response;
    }

    /// <summary>Menu access is not set from handhelds (HSMobileOpsUserService.setModulePermission refuses too): the portal's Users page.</summary>
    public static JsonObject SetModulePermission() => new()
    {
        ["Success"] = false, ["ErrorCode"] = "MANAGED_IN_D365", ["Message"] = "Menu access is set up in the Inventory hub portal, on the Users page.",
    };

    /// <summary>HSMobileOpsUserService.getWorkerDirectory: every active worker, for a supervisor only.</summary>
    public async Task<JsonObject> WorkerDirectoryAsync(Req r, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["Workers"] = new JsonArray() };
        if (r.Company.Length == 0 || r.S("ActingUserName").Length == 0) return Fail(response, "INVALID_REQUEST", "");
        var acting = await users.GetAsync(r.Company, r.S("ActingUserName"), ct);
        if (acting is null) return Fail(response, "ACTING_USER_NOT_FOUND", "");
        if (!acting.IsSupervisor) return Fail(response, "NOT_SUPERVISOR", "Only a supervisor may browse other workers");
        response["Workers"] = new JsonArray((await users.ListAsync(r.Company, ct)).Where(u => u.Active).OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .Select(u => (JsonNode)new JsonObject { ["UserName"] = u.UserId, ["DisplayName"] = u.Name, ["IsSupervisor"] = u.IsSupervisor }).ToArray());
        response["Success"] = true;
        return response;
    }

    /// <summary>HSMobileOpsUserWarehouseService.getUserWarehouses.</summary>
    public async Task<JsonObject> UserWarehousesAsync(Req r, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["Warehouses"] = new JsonArray() };
        if (r.Company.Length == 0 || r.S("UserId").Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var user = await users.GetAsync(r.Company, r.S("UserId"), ct);
        if (user is null || !user.Active)
        {
            response["ErrorCode"] = "USER_NOT_FOUND";
            return response;
        }
        response["Warehouses"] = await WarehousesAsync(user, ct);
        response["Success"] = true;
        return response;
    }

    /// <summary>
    /// HSMobileOpsMenuService.getMenu: the user's menu, or the company's default, with every
    /// sub-menu it reaches (each once, at most 20 deep). Blank RootMenuId when there is none.
    /// </summary>
    public async Task<JsonObject> MenuAsync(Req r, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["RootMenuId"] = "", ["Menus"] = new JsonArray() };
        if (r.Company.Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var menus = (await stores.Menus.ListAsync(r.Company, ct)).Select(x => x.Value).ToDictionary(m => m.MenuId, StringComparer.OrdinalIgnoreCase);
        var user = r.S("UserName").Length > 0 ? await users.GetAsync(r.Company, r.S("UserName"), ct) : null;
        var root = user is not null && user.MenuId.Length > 0 && menus.TryGetValue(user.MenuId, out var own) ? own : menus.Values.FirstOrDefault(m => m.IsDefault);
        if (root is not null)
        {
            response["RootMenuId"] = root.MenuId;
            var list = (JsonArray)response["Menus"]!;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string id, int depth)
            {
                if (!menus.TryGetValue(id, out var m) || !visited.Add(m.MenuId) || depth > 20) return;
                var lines = new JsonArray();
                var subs = new List<string>();
                foreach (var l in Portal.HubAdmin.LinesShown(m))
                {
                    if (l.LineType == "SubMenu")
                    {
                        if (l.SubMenuId.Length == 0) continue;
                        lines.Add(new JsonObject { ["LineType"] = "MENU", ["Module"] = "", ["SubMenuId"] = l.SubMenuId, ["CountLocationId"] = "" });
                        subs.Add(l.SubMenuId);
                    }
                    else
                    {
                        lines.Add(new JsonObject { ["LineType"] = "MODULE", ["Module"] = l.Module, ["SubMenuId"] = "", ["CountLocationId"] = l.CountLocationId });
                    }
                }
                list.Add(new JsonObject { ["MenuId"] = m.MenuId, ["Name"] = m.Name, ["Lines"] = lines });
                foreach (var s in subs) Add(s, depth + 1);
            }
            Add(root.MenuId, 0);
        }
        response["Success"] = true;
        return response;
    }

    /// <summary>
    /// HSMobileOpsOrderCreateService.getModulePermissions: the worker's menu access rows, so the app
    /// picks up a change without a new sign-in. The whole OrderServiceResponse shape, as D365FO sent it.
    /// </summary>
    public async Task<JsonObject> ModulePermissionsAsync(Req r, CancellationToken ct)
    {
        var response = new JsonObject
        {
            ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["DocumentNumber"] = "", ["AlreadyCreated"] = false,
            ["TransitWarehouseId"] = "", ["CurrencyCode"] = "", ["OrderTotal"] = 0, ["HasMore"] = false, ["Vendors"] = new JsonArray(),
            ["Lines"] = new JsonArray(), ["Permissions"] = new JsonArray(), ["ConfirmationNumber"] = "", ["Orders"] = new JsonArray(),
            ["PackingSlipId"] = "", ["Reasons"] = new JsonArray(), ["Actions"] = new JsonArray(),
        };
        if (r.Company.Length == 0 || r.S("UserName").Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var user = await users.GetAsync(r.Company, r.S("UserName"), ct);
        if (user is null)
        {
            response["ErrorCode"] = "USER_NOT_FOUND";
            return response;
        }
        response["Permissions"] = new JsonArray(Portal.HubAdmin.RightsForApp(user.Modules)
            .Select(m => (JsonNode)new JsonObject { ["Module"] = m.Module, ["IsAllowed"] = m.Allowed }).ToArray());
        response["Success"] = true;
        return response;
    }

    /// <summary>
    /// Who a call the gateway forwards to D365FO is for (docs/middleware-v2.md, "CallerJson"). The user
    /// is the request's UserName, else UserId, else WorkerId, in its DataAreaId. Only when this device
    /// holds that user's live worker session (startSession/checkSession, not expired, not ended) is the
    /// hub user described; otherwise - no user named, no session, another device's session, an unknown
    /// user - the empty caller {"UserId":"","Active":false,"DeviceId"}, which D365FO refuses as not
    /// signed in wherever it needs a worker.
    /// </summary>
    public async Task<JsonObject> CallerAsync(Req r, string deviceId, CancellationToken ct)
    {
        var empty = new JsonObject { ["UserId"] = "", ["Active"] = false, ["DeviceId"] = deviceId };
        var name = new[] { r.S("UserName"), r.S("UserId"), r.S("WorkerId") }.FirstOrDefault(s => s.Length > 0) ?? "";
        var company = r.Company;
        if (name.Length == 0 || company.Length == 0 || deviceId.Length == 0) return empty;
        var session = (await stores.Sessions.GetAsync(company, name.ToUpperInvariant(), ct))?.Value;
        if (session is null || session.DeviceId != deviceId || session.ExpiresUtc <= _clock()) return empty;
        var user = await users.GetAsync(company, name, ct);
        // No device login (any more): D365FO gets the empty caller and refuses as not signed in.
        if (user is null || !user.AllowDeviceLogin) return empty;
        var ids = user.Warehouses.Order(StringComparer.Ordinal).ToList();
        var def = ids.Contains(user.DefaultWarehouse) ? user.DefaultWarehouse : ids.Count == 1 ? ids[0] : "";
        return new JsonObject
        {
            ["UserId"] = user.UserId, ["DisplayName"] = user.Name, ["Active"] = user.Active, ["IsSupervisor"] = user.IsSupervisor,
            ["CounterTeam"] = user.CounterTeam,
            ["DefaultWarehouse"] = def, ["Warehouses"] = new JsonArray(ids.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
            ["Modules"] = new JsonArray(user.Modules.Where(m => m.Module.Length > 0)
                .Select(m => (JsonNode)new JsonObject { ["Module"] = m.Module, ["Allowed"] = m.Allowed }).ToArray()),
            ["MaxOverPercent"] = user.MaxOverPercent, ["MaxOverQty"] = user.MaxOverQty, ["DeviceId"] = deviceId,
        };
    }

    /// <summary>
    /// HSMobileOpsLicenseService.getLicense: the licence key and certificate are D365FO's (the
    /// licence file), so this is D365FO's own answer, cached 5 minutes; ServerUtcNow is always now.
    /// </summary>
    public async Task<JsonObject> GetLicenseAsync(Req r, CancellationToken ct)
    {
        if (r.Company.Length == 0)
            return new JsonObject
            {
                ["Success"] = false, ["ErrorCode"] = "INVALID_REQUEST", ["Message"] = "Company is required", ["LicenseKey"] = "", ["Certificate"] = "",
                ["ServerUtcNow"] = _clock().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            };
        return await d365.GetLicenseAsync(r.Company, ct);
    }

    /// <summary>HSMobileOpsLicenseService.registerDevice: licence and device limit at launch, before anyone signs in.</summary>
    public async Task<JsonObject> RegisterDeviceAsync(Req r, string deviceId, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "" };
        if (r.Company.Length == 0 || deviceId.Length == 0) return Fail(response, "INVALID_REQUEST", "Company and device id are required");
        var licence = await d365.LicenceAsync(r.Company, ct);
        if (!licence.Valid) return Fail(response, licence.ErrorCode, licence.Message);
        if (licence.Known && !await registry.WithinLimitAsync(deviceId, licence.MaxDevices, ct))
            return Fail(response, "DEVICE_LIMIT_REACHED", LimitMessage(licence.MaxDevices));
        await registry.SeenAsync(deviceId, r.S("DeviceBrand"), r.S("DeviceModel"), r.S("Platform"), r.S("PlatformVersion"), r.S("AppVersionName"),
            "", "", "", r.Company, ct);
        response["Success"] = true;
        return response;
    }
}
