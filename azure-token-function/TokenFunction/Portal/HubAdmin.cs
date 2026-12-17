// The portal's pages for what the hub is the master of (docs/middleware-v2.md section 3): devices,
// licence, setup codes, users, menus, module switches, feedback, failed postings and device health.
// Admin only, except feedback (any portal user, their stores). PortalApi has already
// checked the cookie and the company; each method answers null for a path it doesn't know.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Portal;

public sealed record PortalCaller(string UserId, string Company, bool Admin, IReadOnlyList<string> Stores, string PublicBase);

public sealed class HubAdmin(HubStores stores, UserDirectory users, DeviceRegistry registry, ID365Hub d365,
    Func<string> d365Url, Func<string?> publicBaseSetting, Func<DateTimeOffset>? clock = null)
{
    /// <summary>
    /// The handheld's modules, in HSMobileOpsModule's order. PO_LINES, TRANSFERS_BY_STORE and
    /// PICKED_SERIALS are left out: the app has no screen for them (1 Dec 2026), so they are not
    /// switched, put on menus or given as rights. ON_HAND (13 Dec 2026, user) is Home's On-hand card:
    /// the middleware's own module, not in HSMobileOpsModule - D365FO never sees it.
    /// </summary>
    public static readonly string[] Modules =
    [
        OnHand, "PO_RECEIVING", "TRANSFER_SHIP", "TRANSFER_RECEIVE", "INVENTORY_COUNT", "LOCATION_INQUIRY", "PO_OF_TODAY", "TRANSFER_ORDERS", "PO_CREATE", "TO_CREATE", "PO_CONFIRM", "PURCHASE_RETURN", "ITEMS_BY_CATEGORY", "PRICE_CHECK",
        // 14 Dec 2026 (user): inventory adjustment and BOM journals from handhelds and the portal; BREAKDOWN is phase 4.
        "INVENTORY_ADJUSTMENT", "BOM_JOURNAL", "BREAKDOWN",
    ];

    /// <summary>
    /// Modules shown unticked for a user with no row for them (14 Dec 2026): D365FO allows them only with an Allowed row
    /// (HSMobileOpsCaller.moduleAllowed), so a page saved without looking never gives them by accident.
    /// </summary>
    public static readonly HashSet<string> OffWithoutRow = ["INVENTORY_ADJUSTMENT", "BOM_JOURNAL", "BREAKDOWN"];

    /// <summary>Home's On-hand card as a module (user, 13 Dec 2026): allowed unless a right or a switch says no.</summary>
    public const string OnHand = "ON_HAND";

    /// <summary>
    /// A menu saved before ON_HAND existed ([HubMenu.OnHandChosen] false) keeps its On-hand card: it is
    /// shown with an ON_HAND line first. Once the menu is saved again its own lines decide.
    /// </summary>
    public static IEnumerable<HubMenuLine> LinesShown(HubMenu m)
    {
        var lines = m.Lines.OrderBy(l => l.LineNum).ToList();
        if (m.OnHandChosen || lines.Any(l => l.LineType != "SubMenu" && l.Module == OnHand)) return lines;
        var first = lines.Count == 0 ? 1m : Math.Min(lines[0].LineNum, 1m) - 1m;
        return lines.Prepend(new HubMenuLine { LineNum = first, LineType = "Module", Module = OnHand, Label = OnHand });
    }

    /// <summary>
    /// The rights the app is sent: a worker with rows but none for ON_HAND gets it allowed, so the app's
    /// allow list (any rows = only the allowed ones show) never hides On-hand for want of a row.
    /// </summary>
    public static IEnumerable<ModuleRight> RightsForApp(IEnumerable<ModuleRight> rows)
    {
        var list = rows.Where(m => m.Module.Length > 0).ToList();
        if (list.Count > 0 && list.All(m => m.Module != OnHand)) list.Add(new ModuleRight { Module = OnHand, Allowed = true });
        return list;
    }

    public static readonly string[] FeedbackStatuses = ["New", "InProgress", "Done", "WontDo"];

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    // ---------- answers ----------

    public static PortalAnswer Ok(object payload) =>
        new(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, JsonSerializer.SerializeToUtf8Bytes(payload, Camel));

    public static PortalAnswer Fail(int status, string code, string message) =>
        new(status, new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            JsonSerializer.SerializeToUtf8Bytes(new { success = false, errorCode = code, message }, Camel));

    private static JsonObject Obj(string body) => string.IsNullOrWhiteSpace(body) ? [] : JsonNode.Parse(body) as JsonObject ?? throw new JsonException();
    private static JsonArray Arr(string body) => JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "[]" : body) as JsonArray ?? throw new JsonException();
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : n?.ToString().Trim() ?? "";
    private static bool Bool(JsonNode? n) => n is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : bool.TryParse(v.ToString(), out b) && b);

    private string PublicBase(PortalCaller c) => (publicBaseSetting() is { Length: > 0 } s ? s : c.PublicBase).TrimEnd('/');

    /// <summary>Store names (the store's own where a store uses the warehouse, else the warehouse's), D365FO's list kept a day.</summary>
    /// <remarks>
    /// Never waits on D365FO for long (the portal's header asks on every page load): at most 2.5 s, after
    /// that the IDs alone, and the read finishes in the background so the next load has the names.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>> StoreNamesAsync(string company, CancellationToken ct)
    {
        var read = d365.StoreChoicesAsync(company, CancellationToken.None);
        if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2.5), ct)) != read)
        {
            _ = read.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted); // read later; its failure is not this call's
            return new Dictionary<string, string>();
        }
        try { return (await read).ToDictionary(s => s.Id.ToUpperInvariant(), s => s.Name, StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException) { return new Dictionary<string, string>(); }
    }

    // ---------- the New count form: a store's locations (any portal user, their stores) ----------

    public async Task<PortalAnswer> LocationsAsync(PortalCaller c, string store, CancellationToken ct)
    {
        store = store.Trim().ToUpperInvariant();
        if (store.Length == 0) return Fail(400, "INVALID_REQUEST", "?store= is required.");
        if (!MayUse(c, store)) return Fail(403, "NO_ACCESS", $"You can't see {store}.");
        return Ok(await d365.LocationsAsync(c.Company, store, ct));
    }

    /// <summary>The store's locations for checking a new count's bins; empty when they can't be read (the check is skipped then).</summary>
    public async Task<IReadOnlyList<string>> StoreLocationsAsync(string company, string store, CancellationToken ct)
    {
        try { return await d365.LocationsAsync(company, store.Trim().ToUpperInvariant(), ct); }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException or IncompleteReadException) { return []; }
    }

    /// <summary>The store's locations for a count without bins; null when they can't be read (an empty list: the store has none).</summary>
    public async Task<IReadOnlyList<string>?> ReadLocationsAsync(string company, string store, CancellationToken ct)
    {
        try { return await d365.LocationsAsync(company, store.Trim().ToUpperInvariant(), ct); }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException or IncompleteReadException) { return null; }
    }

    // ---------- feedback: any portal user, their stores ----------

    private static bool MayUse(PortalCaller c, string store) =>
        c.Admin || c.Stores.Contains("*") || c.Stores.Contains(store, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One page of the feedback the caller may see, newest first (6 Dec 2026, read from the index: 2 million rows timed out).
    /// status: open (New and In progress, the default), New, InProgress, Done, WontDo or all; type; store; page; size (50).
    /// counts are per status for the store, whatever the type.
    /// </summary>
    private async Task<PortalAnswer> FeedbackPageAsync(PortalCaller c, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var (ready, read) = await stores.Feedback.ReadyAsync(TimeSpan.FromSeconds(20), ct);
        if (!ready) return Fail(503, "FEEDBACK_INDEXING", $"The feedback list is being prepared ({read:N0} feedback read so far). Try again in a minute.");
        var status = query.GetValueOrDefault("status") is { Length: > 0 } st ? st : "open";
        string[] statuses = status == "all" ? FeedbackStatuses : status == "open" ? ["New", "InProgress"] : FeedbackStatuses.Contains(status) ? [status] : ["New", "InProgress"];
        var type = query.GetValueOrDefault("type") ?? "";
        var store = query.GetValueOrDefault("store") ?? "";
        var size = int.TryParse(query.GetValueOrDefault("size"), out var z) ? Math.Clamp(z, 10, 500) : 50;
        var page = int.TryParse(query.GetValueOrDefault("page"), out var pg) ? Math.Max(1, pg) : 1;
        bool Sees(string wh) => MayUse(c, wh) && (store.Length == 0 || wh == store);
        var tallies = (await stores.Feedback.TalliesAsync(c.Company, ct)).Where(t => Sees(t.Warehouse)).ToList();
        int Count(params string[] sts) => tallies.Where(t => sts.Contains(t.Status)).Sum(t => t.N);
        var total = tallies.Where(t => statuses.Contains(t.Status) && (type.Length == 0 || t.Type == type)).Sum(t => t.N);
        var pages = Math.Max(1, (total + size - 1) / size);
        page = Math.Min(page, pages);
        var rows = await stores.Feedback.NewestAsync(c.Company, statuses, f => Sees(f.WarehouseId) && (type.Length == 0 || f.FeedbackType == type), (page - 1) * size, size, ct);
        return Ok(new
        {
            rows = rows.Select(f => new
            {
                feedbackId = f.FeedbackId, type = f.FeedbackType, screen = f.Screen, message = f.Message, status = f.Status, response = f.Response,
                user = f.UserName, warehouse = f.WarehouseId, appVersion = f.AppVersion, device = f.DeviceModel.Length > 0 ? f.DeviceModel : f.DeviceId,
                deviceId = f.DeviceId, submitted = f.SubmittedUtc, hasPicture = f.Pictures.Count > 0, pictures = f.Pictures, hasLogs = f.HasLogs,
            }).ToList(),
            total, page, pages, size,
            counts = new Dictionary<string, int> { ["open"] = Count("New", "InProgress"), ["New"] = Count("New"), ["InProgress"] = Count("InProgress"), ["Done"] = Count("Done"), ["WontDo"] = Count("WontDo"), ["all"] = Count(FeedbackStatuses) },
        });
    }

    /// <summary>New feedback the caller may see, for the menu badge: null while the index is being prepared.</summary>
    public async Task<int?> NewFeedbackCountAsync(PortalCaller c, CancellationToken ct)
    {
        if (!(await stores.Feedback.ReadyAsync(TimeSpan.Zero, ct)).Ready) return null;
        return (await stores.Feedback.TalliesAsync(c.Company, ct)).Where(t => t.Status == "New" && MayUse(c, t.Warehouse)).Sum(t => t.N);
    }

    private async Task<HubFeedback?> VisibleFeedback(PortalCaller c, string id, CancellationToken ct)
    {
        var f = (await stores.Feedback.GetAsync(HubStores.FeedbackPk, id, ct))?.Value;
        return f is not null && (f.Company.Length == 0 || f.Company == c.Company) && MayUse(c, f.WarehouseId) ? f : null;
    }

    public async Task<PortalAnswer?> FeedbackAsync(PortalCaller c, string m, string[] p, string body, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        string At(int i) => i < p.Length ? p[i] : "";
        if (m == "GET" && p.Length == 1) return await FeedbackPageAsync(c, query, ct);
        var f = await VisibleFeedback(c, At(1), ct);
        if (f is null) return Fail(404, "NO_FEEDBACK", "That feedback was not found.");
        if (m == "POST" && p.Length == 2)
        {
            var b = Obj(body);
            var status = Str(b["status"]);
            if (status.Length > 0 && !FeedbackStatuses.Contains(status)) return Fail(400, "INVALID_REQUEST", "Status must be New, InProgress, Done or WontDo.");
            var row = (await stores.Feedback.GetAsync(HubStores.FeedbackPk, f.FeedbackId, ct))!;
            if (status.Length > 0) row.Value.Status = status;
            if (b.ContainsKey("response")) row.Value.Response = Str(b["response"]);
            row.Value.RespondedBy = c.UserId;
            await stores.Feedback.SaveAsync(HubStores.FeedbackPk, row.Rk, row.Value, ct, row.ETag);
            return Ok(new { });
        }
        if (m == "GET" && At(2) == "picture")
        {
            var n = int.TryParse(query.GetValueOrDefault("n"), out var x) ? x : f.Pictures.FirstOrDefault();
            if (!f.Pictures.Contains(n) || await stores.Blobs.GetAsync(AppDeviceServices.PicturePath(f.FeedbackId, n), ct) is not { } file)
                return Fail(404, "NO_PICTURE", "This feedback has no picture.");
            var type = file.Data.Length > 3 && file.Data[0] == 0x89 && file.Data[1] == 0x50 ? "image/png" : "image/jpeg";
            return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = type }, file.Data);
        }
        if (m == "GET" && At(2) == "logs")
        {
            var file = f.HasLogs ? await stores.Blobs.GetAsync(AppDeviceServices.LogsPath(f.FeedbackId), ct) : null;
            return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "text/plain; charset=utf-8" }, file?.Data ?? []);
        }
        return null;
    }

    // ---------- admin ----------

    /// <summary>/admin/{p[1]}/...; null when the path is not one of these.</summary>
    public async Task<PortalAnswer?> AdminAsync(PortalCaller c, string m, string[] p, string body, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        string At(int i) => i < p.Length ? p[i] : "";
        try
        {
            return (At(1), m) switch
            {
                ("devices", "GET") when p.Length == 2 => query.ContainsKey("page") ? await DevicesPageAsync(query, ct) : await DevicesAsync(ct),
                ("devices", "GET") when p.Length == 3 => await DeviceAsync(At(2), ct),
                ("devices", "POST") when At(3) == "rename" => await registry.RenameAsync(At(2), Str(Obj(body)["name"]), ct)
                    ? Ok(new { }) : Fail(404, "NO_DEVICE", "That device was not found."),
                ("devices", "POST") when At(3) == "active" => await SetActiveAsync(At(2), Bool(Obj(body)["active"]), ct),
                ("licence", "GET") => await LicenceAsync(c, ct),
                ("setup-codes", "GET") => Ok((await registry.CodesAsync(ct)).Where(x => x.Company == c.Company).Select(x => new
                {
                    id = x.Id, label = x.Label, company = x.Company, expiresUtc = x.ExpiresUtc, maxUses = x.MaxUses, uses = x.Uses,
                    lastDeviceId = x.LastDeviceId, state = x.State(_clock()), created = x.Created, createdBy = x.CreatedBy,
                }).ToList()),
                ("setup-codes", "POST") when p.Length == 2 => await CreateCodeAsync(c, Obj(body), ct),
                ("setup-codes", "POST") when At(3) == "regenerate" => await RegenerateAsync(c, At(2), ct),
                ("setup-codes", "POST") when At(3) == "close" => await CodeOfCompany(c, At(2), ct) && await registry.CloseCodeAsync(At(2), ct)
                    ? Ok(new { }) : Fail(404, "NO_CODE", "That setup code was not found."),
                ("users", "GET") when p.Length == 2 => query.ContainsKey("page") ? await UsersPageAsync(c.Company, query, ct) : Ok(await UsersAsync(c.Company, ct)),
                ("users", "POST") when p.Length == 2 => await SaveUserAsync(c, Obj(body), ct),
                ("users", "POST") when At(3) == "pin" => await PinAsync(c, At(2), Obj(body), ct),
                ("users", "POST") when At(3) == "unlock" => await UnlockAsync(At(2), ct),
                // A lost phone (MFA, 13 Dec 2026): the user sets up an authenticator again at the next sign-in.
                ("users", "POST") when At(3) == "reset-mfa" => await ResetMfaAsync(c, At(2), ct),
                ("users", "GET") when At(3) == "modules" => await ModulesAsync(c, At(2), ct),
                ("users", "POST") when At(3) == "modules" => await SaveModulesAsync(c, At(2), Arr(body), ct),
                ("menus", "GET") => Ok((await stores.Menus.ListAsync(c.Company, ct)).Select(r => MenuJson(r.Value)).ToList()),
                ("menus", "POST") when At(3) == "delete" => await DeleteMenuAsync(c, At(2), ct),
                ("menus", "POST") => await SaveMenuAsync(c, Obj(body), ct),
                ("switches", "GET") => Ok(await SwitchesAsync(ct)),
                ("switches", "POST") => await SaveSwitchesAsync(Arr(body), ct),
                ("failed-postings", "GET") => await FailedPostingsAsync(c, query.GetValueOrDefault("state"), ct),
                ("failed-postings", "POST") when At(3) is "retry" or "cancel" => await PostingActionAsync(c, At(2), At(3) == "retry", ct),
                ("device-health", "GET") => await HealthAsync(c, query, ct),
                // The New Hub user form: personnel numbers to pick (D365FO workers) and the stores
                // (warehouses, named by their store where one uses them).
                ("workers", "GET") => Ok((await d365.WorkersAsync(ct)).Select(w => new { personnelNumber = w.PersonnelNumber, name = w.Name }).ToList()),
                ("warehouses", "GET") => Ok((await d365.StoreChoicesAsync(c.Company, ct)).Select(s => new { id = s.Id, name = s.Name, isStore = s.IsStore }).ToList()),
                // The copies of D365FO's lists, their times and schedules; sync, full sync or schedule one (Hub/D365Copies.cs).
                ("copies", "GET") when d365 is D365Copies copies => Ok(await copies.StatusAsync(c.Company, ct)),
                ("copies", "POST") when d365 is D365Copies copies && At(3) is "sync" or "full" && D365Copies.Sets.Contains(At(2)) =>
                    Ok(await copies.SyncAsync(At(2), c.Company, full: At(3) == "full", ct)),
                ("copies", "POST") when d365 is D365Copies copies && At(3) == "schedule" => await SaveCopyScheduleAsync(copies, c, At(2), Obj(body), ct),
                // What the handhelds keep, how often each kind syncs, and the fleet's last and next times (Hub/HandheldSync.cs).
                ("handheld-data", "GET") => await HandheldDataAsync(c, ct),
                ("handheld-data", "POST") => await SaveHandheldDataAsync(c, Arr(body), ct),
                _ => null,
            };
        }
        catch (UnavailableException e)
        {
            return Fail(503, "D365_UNAVAILABLE", $"D365FO could not be reached: {e.Message}");
        }
        catch (ThrottledException)
        {
            return Fail(503, "BUSY", "D365FO is busy. Try again shortly.");
        }
        catch (Counting.ConcurrencyException)
        {
            return Fail(409, "CHANGED", "Someone else changed this at the same time. Open it again and retry.");
        }
    }

    private static async Task<PortalAnswer> SaveCopyScheduleAsync(D365Copies copies, PortalCaller c, string set, JsonObject body, CancellationToken ct)
    {
        static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(Str(n), out i) ? i : -1;
        // A time of day, minutes after midnight UTC (9 Dec 2026): blank or missing is any time; anything else not a number is -1 (refused).
        static int? At(JsonNode? n) => n is null || n.ToString().Length == 0 ? null : n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(n.ToString(), out i) ? i : -1;
        var problem = await copies.SaveScheduleAsync(set, c.Company, new CopySchedule(Int(body["syncMinutes"]), Int(body["fullHours"]), At(body["syncAt"]), At(body["fullAt"])), ct);
        return problem is null ? Ok((await copies.StatusAsync(c.Company, ct)).First(s => s.Set == set)) : Fail(400, "BAD_SCHEDULE", problem);
    }

    private async Task<PortalAnswer> HandheldDataAsync(PortalCaller c, CancellationToken ct)
    {
        var names = (await registry.ListAsync(ct)).ToDictionary(d => d.DeviceId, d => d.Name.Length > 0 ? d.Name : d.DeviceId);
        return Ok(await new HandheldSync(stores, _clock).StatusAsync(c.Company, names, ct));
    }

    private async Task<PortalAnswer> SaveHandheldDataAsync(PortalCaller c, JsonArray body, CancellationToken ct)
    {
        static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(Str(n), out i) ? i : -1;
        var settings = body.OfType<JsonObject>().Select(o => new HandheldSyncSetting(Str(o["kind"]), Int(o["syncMinutes"]), Int(o["fullHours"]), Bool(o["fullWifiCharging"]))).ToList();
        var problem = await new HandheldSync(stores, _clock).SaveAsync(c.Company, settings, ct);
        return problem is null ? await HandheldDataAsync(c, ct) : Fail(400, "BAD_SETTING", problem);
    }

    // ---------- devices and licence ----------

    private async Task<PortalAnswer> DevicesAsync(CancellationToken ct) =>
        Ok((await registry.ListAsync(ct)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(DeviceJson).ToList());

    private static object DeviceJson(HubDevice d) => new
    {
        deviceId = d.DeviceId, name = d.Name, brand = d.Brand, model = d.Model, platform = d.Platform, platformVersion = d.PlatformVersion,
        appVersion = d.AppVersion, lastUser = d.LastUser, lastWarehouse = d.LastWarehouse, lastCompany = d.LastCompany, lastSignIn = d.LastSignIn,
        firstSeen = d.FirstSeen, active = d.Active, keyRegistered = d.KeyRegistered, setUpWith = d.SetUpWith, waitingWork = d.WaitingWork,
    };

    private async Task<PortalAnswer> DeviceAsync(string id, CancellationToken ct)
    {
        var d = await registry.GetAsync(id, ct);
        if (d is null) return Fail(404, "NO_DEVICE", "That device was not found.");
        var signIns = (await stores.SignInLog.ListAsync(null, ct, "DeviceId", d.DeviceId)).Select(r => r.Value)
            .OrderByDescending(e => e.SignInUtc).Take(50)
            .Select(e => new { at = e.SignInUtc, user = e.UserName, warehouse = e.WarehouseId, appVersion = e.AppVersion, company = e.Company, signedOut = e.SignOutUtc })
            .ToList();
        return Ok(new { device = DeviceJson(d), signIns });
    }

    private async Task<PortalAnswer> SetActiveAsync(string id, bool active, CancellationToken ct) => await registry.SetActiveAsync(id, active, ct) switch
    {
        "" => Ok(new { }),
        "NO_DEVICE" => Fail(404, "NO_DEVICE", "That device was not found."),
        _ => Fail(409, "DEVICE_LIMIT_REACHED", "Every licensed device is already active. Deactivate another device first."),
    };

    /// <summary>Highest dotted version (1.5.30 above 1.5.9).</summary>
    public static string Latest(IEnumerable<string> versions) => versions.Where(v => v.Length > 0)
        .OrderBy(v => v, Comparer<string>.Create((a, b) =>
        {
            var x = a.Split('.', '-', ' ');
            var y = b.Split('.', '-', ' ');
            for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                var p = i < x.Length && int.TryParse(x[i], out var n1) ? n1 : -1;
                var q = i < y.Length && int.TryParse(y[i], out var n2) ? n2 : -1;
                if (p != q) return p.CompareTo(q);
            }
            return string.CompareOrdinal(a, b);
        })).LastOrDefault() ?? "";

    private async Task<PortalAnswer> LicenceAsync(PortalCaller c, CancellationToken ct)
    {
        // At most PortalApi.D365Wait for D365FO (performance test 6 Dec 2026: 60 s, then 503, with nothing cached after a restart).
        var read = registry.LicenceAsync(c.Company, CancellationToken.None);
        var devices = await registry.ListAsync(ct);
        if (await Task.WhenAny(read, Task.Delay(PortalApi.D365Wait, ct)) != read)
        {
            _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return Fail(503, "D365_UNAVAILABLE", "D365FO is not answering right now, so the licence could not be read. Try again in a minute.");
        }
        var l = await read;
        if (!l.Known) return Fail(503, "D365_UNAVAILABLE", "D365FO hasn't answered yet, so the licence isn't known. Devices keep working; try again later.");
        return Ok(new
        {
            valid = l.Valid, expiresUtc = l.ExpiresUtc, maxDevices = l.MaxDevices, activeDevices = devices.Count(d => d.Active), customer = l.Customer,
            message = l.Message, errorCode = l.ErrorCode, latestAppVersion = Latest(devices.Select(d => d.AppVersion)),
        });
    }

    // ---------- setup codes ----------

    private async Task<bool> CodeOfCompany(PortalCaller c, string id, CancellationToken ct) =>
        (await stores.SetupCodes.GetAsync(HubStores.CodePk, id, ct))?.Value.Company == c.Company;

    private async Task<PortalAnswer> CreateCodeAsync(PortalCaller c, JsonObject b, CancellationToken ct)
    {
        int Num(string name, int fallback) => b[name] is JsonValue v && (v.TryGetValue<int>(out var n) || int.TryParse(v.ToString(), out n)) ? n : fallback;
        var (code, qr) = await registry.CreateCodeAsync(Str(b["label"]), c.Company, Num("uses", 1), Num("days", 7), d365Url(), PublicBase(c), c.UserId, ct);
        return Ok(new { id = code.Id, qrText = qr, expiresUtc = code.ExpiresUtc });
    }

    private async Task<PortalAnswer> RegenerateAsync(PortalCaller c, string id, CancellationToken ct)
    {
        if (!await CodeOfCompany(c, id, ct)) return Fail(404, "NO_CODE", "That setup code was not found.");
        var qr = await registry.RegenerateAsync(id, d365Url(), PublicBase(c), ct);
        return qr is null ? Fail(409, "CODE_NOT_OPEN", "This setup code has expired, been closed or set up all its devices. Make a new one.") : Ok(new { qrText = qr });
    }

    // ---------- users ----------

    /// <summary>
    /// The admin menu badges, counted straight from the tables (6 Dec 2026: they were the full lists, turned into JSON
    /// and read back, on every refresh): active devices, open setup codes, active users.
    /// </summary>
    public async Task<(int Devices, int Codes, int Users)> AdminBadgesAsync(string company, CancellationToken ct)
    {
        var devices = registry.ActiveCountAsync(ct);
        var codes = registry.CodesAsync(ct);
        var people = users.ListAsync(company, ct);
        var now = _clock();
        return (await devices, (await codes).Count(x => x.Company == company && x.State(now) == "Open"), (await people).Count(u => u.Active));
    }

    private static (int Page, int Size) Paging(IReadOnlyDictionary<string, string> query, int total)
    {
        var size = int.TryParse(query.GetValueOrDefault("size"), out var z) ? Math.Clamp(z, 10, 500) : 50;
        var pages = Math.Max(1, (total + size - 1) / size);
        return (Math.Min(pages, int.TryParse(query.GetValueOrDefault("page"), out var pg) ? Math.Max(1, pg) : 1), size);
    }

    private static bool Has(string? value, string q) => (value ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One page of the Hub users (6 Dec 2026: 5,000 users were all sent and drawn): filter (active, locked, inactive,
    /// portal, all), q (ID, name, personnel number, store), store; counts per filter; personnel = numbers already used.
    /// </summary>
    private async Task<PortalAnswer> UsersPageAsync(string company, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var reading = users.AllStatesAsync(ct);
        var listing = users.ListAsync(company, ct);
        var states = await reading;
        var now = _clock();
        var store = query.GetValueOrDefault("store") ?? "";
        var all = (await listing).Where(u => store.Length == 0 || u.Warehouses.Contains(store))
            .Select(u => (u, s: states.GetValueOrDefault(u.UserId.Trim()) ?? new SignInState())).ToList();
        bool Locked((HubUser u, SignInState s) x) => x.s.LockedUntil > now;
        var filter = query.GetValueOrDefault("filter") ?? "active";
        var q = (query.GetValueOrDefault("q") ?? "").Trim();
        var list = all.Where(x => filter switch
            {
                "locked" => Locked(x), "inactive" => !x.u.Active, "portal" => x.u.HasPortal, "all" => true, _ => x.u.Active,
            })
            .Where(x => q.Length == 0 || Has(x.u.UserId, q) || Has(x.u.Name, q) || Has(x.u.PersonnelNumber, q) || x.u.Warehouses.Any(w => Has(w, q)))
            .OrderBy(x => x.u.UserId, StringComparer.OrdinalIgnoreCase).ToList();
        var (page, size) = Paging(query, list.Count);
        return Ok(new
        {
            rows = list.Skip((page - 1) * size).Take(size).Select(x => UserJson(x.u, x.s)).ToList(),
            total = list.Count, page, pages = Math.Max(1, (list.Count + size - 1) / size), size,
            counts = new Dictionary<string, int>
            {
                ["active"] = all.Count(x => x.u.Active), ["locked"] = all.Count(Locked), ["inactive"] = all.Count(x => !x.u.Active),
                ["portal"] = all.Count(x => x.u.HasPortal), ["all"] = all.Count,
            },
            personnel = (await listing).Where(u => u.PersonnelNumber.Length > 0).Select(u => new[] { u.PersonnelNumber, u.UserId }).ToList(),
        });
    }

    /// <summary>
    /// One page of the devices by name (6 Dec 2026: 5,000 devices were all sent and worked out in the browser):
    /// filter (active, waiting, old, deactivated, all), q, store (last store); counts per filter, signed in this week.
    /// </summary>
    private async Task<PortalAnswer> DevicesPageAsync(IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var store = query.GetValueOrDefault("store") ?? "";
        var devices = (await registry.ListAsync(ct)).Where(d => store.Length == 0 || d.LastWarehouse == store).ToList();
        var newest = Latest(devices.Select(d => d.AppVersion));
        var now = _clock();
        string State(HubDevice d) => !d.Active ? "deactivated" : d.LastSignIn is null ? "waiting"
            : newest.Length > 0 && d.AppVersion.Length > 0 && d.AppVersion != newest && Latest([d.AppVersion, newest]) == newest ? "old" : "active";
        var all = devices.Select(d => (d, st: State(d))).ToList();
        var filter = query.GetValueOrDefault("filter") ?? "active";
        var q = (query.GetValueOrDefault("q") ?? "").Trim();
        var list = all.Where(x => filter switch { "all" => true, "active" => x.d.Active, _ => x.st == filter })
            .Where(x => q.Length == 0 || Has(x.d.DeviceId, q) || Has(x.d.Name, q) || Has(x.d.LastUser, q) || Has(x.d.LastWarehouse, q) || Has(x.d.Model, q) || Has(x.d.Brand, q))
            .OrderBy(x => x.d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var (page, size) = Paging(query, list.Count);
        return Ok(new
        {
            rows = list.Skip((page - 1) * size).Take(size).Select(x => new { device = DeviceJson(x.d), state = x.st }).ToList(),
            total = list.Count, page, pages = Math.Max(1, (list.Count + size - 1) / size), size, newest,
            counts = new Dictionary<string, int>
            {
                ["active"] = all.Count(x => x.d.Active), ["waiting"] = all.Count(x => x.st == "waiting"), ["old"] = all.Count(x => x.st == "old"),
                ["deactivated"] = all.Count(x => x.st == "deactivated"), ["all"] = all.Count,
            },
            week = all.Count(x => x.d.Active && x.d.LastSignIn is { } t && now - t < TimeSpan.FromDays(7)),
        });
    }

    public async Task<List<object>> UsersAsync(string company, CancellationToken ct)
    {
        // Every sign-in state in one read (performance test 6 Dec 2026: one read per user, 5,000 users took 51 s).
        // The users and their sign-in states read at once (6 Dec 2026: one after the other, 1.3 s for 5,000 users).
        var reading = users.AllStatesAsync(ct);
        var listing = users.ListAsync(company, ct);
        var states = await reading;
        var list = new List<object>();
        foreach (var u in (await listing).OrderBy(u => u.UserId, StringComparer.OrdinalIgnoreCase))
            list.Add(UserJson(u, states.GetValueOrDefault(u.UserId.Trim()) ?? new SignInState()));
        return list;
    }

    private object UserJson(HubUser u, SignInState s) => new
    {
        userId = u.UserId, name = u.Name, personnelNumber = u.PersonnelNumber, active = u.Active, locked = s.LockedUntil > _clock(),
        lockedUntil = s.LockedUntil > _clock() ? s.LockedUntil : null, portalAdmin = u.PortalAdmin, countSupervisor = u.CountSupervisor,
        canPostJournals = u.CanPostJournals, allowDeviceLogin = u.AllowDeviceLogin, supervisor = u.IsSupervisor, menuId = u.MenuId,
        mustChangePin = u.MustChangePassword, maxOverPercent = u.MaxOverPercent, maxOverQty = u.MaxOverQty, counterTeam = u.CounterTeam,
        warehouses = u.Warehouses.Order(StringComparer.Ordinal).Select(w => new { id = w, @default = w == u.DefaultWarehouse }).ToList(),
        lastSignIn = s.LastSignIn, microsoftAccount = u.MicrosoftAccount,
    };

    /// <summary>Creates or updates a user from the list's object (fields left out keep their value). A new user needs a PIN and must change it.</summary>
    private async Task<PortalAnswer> SaveUserAsync(PortalCaller c, JsonObject b, CancellationToken ct)
    {
        var id = Str(b["userId"]);
        if (id.Length == 0 || id.Length > 30) return Fail(400, "INVALID_REQUEST", "Enter a user ID of up to 30 characters.");
        var user = await users.GetAsync(c.Company, id, ct);
        var pin = b["pin"]?.ToString() ?? "";
        if (user is null && pin.Length == 0) return Fail(400, "PIN_REQUIRED", "A new user needs a password.");
        if (pin.Length > 0 && UserDirectory.PasswordProblem(pin) is { Length: > 0 } problem) return Fail(400, "POLICY", problem);
        var menuId = b.ContainsKey("menuId") ? Str(b["menuId"]) : user?.MenuId ?? "";
        if (menuId.Length > 0 && await stores.Menus.GetAsync(c.Company, menuId, ct) is null) return Fail(400, "NO_MENU", $"Menu {menuId} does not exist.");
        user ??= new HubUser { Company = c.Company, UserId = id, Active = true, Received = _clock() };
        if (b.ContainsKey("name")) user.Name = Str(b["name"]);
        if (b.ContainsKey("personnelNumber"))
        {
            // A worker has one user ID (user, 1 Dec 2026): not linked to a second one.
            var pn = Str(b["personnelNumber"]);
            if (pn.Length > 0 && (await users.ListAsync(c.Company, ct)).FirstOrDefault(o => !o.UserId.Equals(id, StringComparison.OrdinalIgnoreCase)
                    && o.PersonnelNumber.Equals(pn, StringComparison.OrdinalIgnoreCase)) is { } other)
                return Fail(409, "WORKER_TAKEN", $"Worker {pn} is already user {other.UserId}. A worker can have only one user ID.");
            user.PersonnelNumber = pn;
        }
        if (b.ContainsKey("microsoftAccount"))
        {
            // One account is one user ID, in every company (Dataverse/LinkedAccounts).
            var account = Str(b["microsoftAccount"]).ToLowerInvariant();
            if (account.Length > 200 || account.Length > 0 && !account.Contains('@')) return Fail(400, "INVALID_REQUEST", "Enter the Microsoft account as name@company.com, up to 200 characters.");
            if (account.Length > 0 && (await users.ListAsync("*", ct)).Any(o => !o.UserId.Equals(id, StringComparison.OrdinalIgnoreCase)
                    && o.MicrosoftAccount.Trim().Equals(account, StringComparison.OrdinalIgnoreCase)))
                return Fail(409, "ACCOUNT_TAKEN", $"{account} is already linked to another user. A Microsoft account can have only one user ID.");
            user.MicrosoftAccount = account;
        }
        if (b.ContainsKey("active")) user.Active = Bool(b["active"]);
        if (b.ContainsKey("portalAdmin")) user.PortalAdmin = Bool(b["portalAdmin"]);
        if (b.ContainsKey("countSupervisor")) user.CountSupervisor = Bool(b["countSupervisor"]);
        if (b.ContainsKey("allowDeviceLogin")) user.AllowDeviceLogin = Bool(b["allowDeviceLogin"]);
        if (b.ContainsKey("canPostJournals")) user.CanPostJournals = Bool(b["canPostJournals"]);
        if (b.ContainsKey("supervisor")) user.IsSupervisor = Bool(b["supervisor"]);
        if (b.ContainsKey("counterTeam")) user.CounterTeam = Str(b["counterTeam"]);
        if (b.ContainsKey("maxOverPercent")) user.MaxOverPercent = decimal.TryParse(Str(b["maxOverPercent"]), NumberStyles.Any, CultureInfo.InvariantCulture, out var mp) ? mp : 0;
        if (b.ContainsKey("maxOverQty")) user.MaxOverQty = decimal.TryParse(Str(b["maxOverQty"]), NumberStyles.Any, CultureInfo.InvariantCulture, out var mq) ? mq : 0;
        user.MenuId = menuId;
        if (b["warehouses"] is JsonArray whs)
        {
            var list = whs.OfType<JsonObject>().Select(w => (Id: Str(w["id"]).ToUpperInvariant(), Default: Bool(w["default"]))).Where(w => w.Id.Length > 0).ToList();
            user.Warehouses = list.Select(w => w.Id).Distinct().ToList();
            user.DefaultWarehouse = list.FirstOrDefault(w => w.Default).Id ?? "";
            var known = user.Warehouses.Any(w => !user.Sites.ContainsKey(w)) ? await d365.WarehousesAsync(c.Company, ct) : new Dictionary<string, Warehouse>();
            user.Sites = user.Warehouses.ToDictionary(w => w, w => user.Sites.GetValueOrDefault(w) ?? known.GetValueOrDefault(w)?.SiteId ?? "");
        }
        if (pin.Length > 0)
        {
            UserDirectory.SetPin(user, pin);
            user.MustChangePassword = true;
        }
        user.Modified = _clock();
        user.ModifiedBy = c.UserId;
        await users.SaveAsync(user, ct);
        return Ok(UserJson(user, await users.StateAsync(user.UserId, ct)));
    }

    private async Task<PortalAnswer> PinAsync(PortalCaller c, string id, JsonObject b, CancellationToken ct)
    {
        var user = await users.GetAsync(c.Company, id, ct);
        if (user is null) return Fail(404, "NO_USER", $"User {id} was not found.");
        var pin = b["pin"]?.ToString() ?? "";
        if (UserDirectory.PasswordProblem(pin) is { Length: > 0 } problem) return Fail(400, "POLICY", problem);
        UserDirectory.SetPin(user, pin);
        user.MustChangePassword = b["mustChange"] is null || Bool(b["mustChange"]);
        user.Modified = _clock();
        user.ModifiedBy = c.UserId;
        await users.SaveAsync(user, ct);
        await users.UnlockAsync(user.UserId, ct);
        return Ok(new { });
    }

    private async Task<PortalAnswer> ResetMfaAsync(PortalCaller c, string id, CancellationToken ct)
    {
        // Users of this company, or the global admin (admin) when its phone is lost.
        if (!id.Equals(UserDirectory.GlobalAdminId, StringComparison.OrdinalIgnoreCase) && await users.GetAsync(c.Company, id, ct) is null)
            return Fail(404, "NO_USER", $"User {id} was not found.");
        await users.ResetMfaAsync(id, ct);
        return Ok(new { });
    }

    private async Task<PortalAnswer> UnlockAsync(string id, CancellationToken ct)
    {
        await users.UnlockAsync(id, ct);
        return Ok(new { });
    }

    /// <summary>Every module, allowed unless the user has it turned off (no row = allowed, as on the handheld).</summary>
    private async Task<PortalAnswer> ModulesAsync(PortalCaller c, string id, CancellationToken ct)
    {
        var user = await users.GetAsync(c.Company, id, ct);
        if (user is null) return Fail(404, "NO_USER", $"User {id} was not found.");
        return Ok(Modules.Select(mod => new { module = mod, allowed = user.Modules.FirstOrDefault(x => x.Module == mod)?.Allowed ?? !OffWithoutRow.Contains(mod) }).ToList());
    }

    private async Task<PortalAnswer> SaveModulesAsync(PortalCaller c, string id, JsonArray list, CancellationToken ct)
    {
        var user = await users.GetAsync(c.Company, id, ct);
        if (user is null) return Fail(404, "NO_USER", $"User {id} was not found.");
        var rights = list.OfType<JsonObject>().Select(x => new ModuleRight { Module = Str(x["module"]), Allowed = Bool(x["allowed"]) }).ToList();
        if (rights.FirstOrDefault(r => !Modules.Contains(r.Module)) is { } bad) return Fail(400, "INVALID_MODULE", $"{bad.Module} is not a module.");
        foreach (var r in rights)
        {
            user.Modules.RemoveAll(x => x.Module == r.Module);
            user.Modules.Add(r);
        }
        user.Modified = _clock();
        user.ModifiedBy = c.UserId;
        await users.SaveAsync(user, ct);
        return Ok(new { });
    }

    // ---------- menus and switches ----------

    private static JsonObject MenuJson(HubMenu m) => new()
    {
        ["menuId"] = m.MenuId, ["name"] = m.Name, ["isDefault"] = m.IsDefault,
        ["lines"] = new JsonArray(LinesShown(m).Select(l =>
        {
            var o = new JsonObject();
            foreach (var (k, v) in l.Extra ?? []) o[k] = JsonNode.Parse(v.GetRawText());
            o["lineNum"] = l.LineNum;
            o["label"] = l.Label.Length > 0 ? l.Label : l.LineType == "SubMenu" ? l.SubMenuId : l.Module;
            o["kind"] = l.LineType;
            o["module"] = l.Module;
            o["subMenuId"] = l.SubMenuId;
            o["countLocationId"] = l.CountLocationId;
            return (JsonNode)o;
        }).ToArray()),
    };

    private static readonly HashSet<string> LineFields = ["lineNum", "label", "kind", "module", "subMenuId", "countLocationId"];

    /// <summary>
    /// Deletes a menu (user, 7 Dec 2026) - refused while a user has it, another menu opens it, or it
    /// is the company's default: a handheld must never be left pointing at a menu that is gone.
    /// </summary>
    private async Task<PortalAnswer> DeleteMenuAsync(PortalCaller c, string id, CancellationToken ct)
    {
        var all = (await stores.Menus.ListAsync(c.Company, ct)).Select(r => r.Value).ToList();
        var menu = all.FirstOrDefault(m => m.MenuId.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (menu is null) return Fail(404, "NO_MENU", $"Menu {id} does not exist.");
        if (menu.IsDefault) return Fail(409, "MENU_IN_USE", $"Menu {menu.MenuId} is the default menu. Make another menu the default first.");
        var holders = (await users.ListAsync(c.Company, ct)).Where(u => u.MenuId.Equals(menu.MenuId, StringComparison.OrdinalIgnoreCase)).Select(u => u.UserId).ToList();
        if (holders.Count > 0) return Fail(409, "MENU_IN_USE", $"Menu {menu.MenuId} is the menu of {string.Join(", ", holders.Take(5))}{(holders.Count > 5 ? $" and {holders.Count - 5} more" : "")}. Give them another menu first.");
        var openers = all.Where(m => m.Lines.Any(l => l.LineType == "SubMenu" && l.SubMenuId.Equals(menu.MenuId, StringComparison.OrdinalIgnoreCase))).Select(m => m.MenuId).ToList();
        if (openers.Count > 0) return Fail(409, "MENU_IN_USE", $"Menu {menu.MenuId} is opened from {string.Join(", ", openers)}. Remove that line first.");
        await stores.Menus.DeleteAsync(c.Company, menu.MenuId, ct);
        return Ok(new { });
    }

    /// <summary>Saves one menu (new or changed). The default menu is one per company; sub-menus must exist.</summary>
    private async Task<PortalAnswer> SaveMenuAsync(PortalCaller c, JsonObject b, CancellationToken ct)
    {
        var id = Str(b["menuId"]);
        if (id.Length == 0 || id.Length > 20) return Fail(400, "INVALID_REQUEST", "Enter a menu ID of up to 20 characters.");
        var all = (await stores.Menus.ListAsync(c.Company, ct)).Select(r => r.Value).ToDictionary(x => x.MenuId, StringComparer.OrdinalIgnoreCase);
        var menu = new HubMenu { MenuId = all.TryGetValue(id, out var old) ? old.MenuId : id, Name = Str(b["name"]), IsDefault = Bool(b["isDefault"]), OnHandChosen = true };
        var n = 0m;
        foreach (var x in (b["lines"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var kind = Str(x["kind"]) == "SubMenu" ? "SubMenu" : "Module";
            var line = new HubMenuLine
            {
                LineNum = decimal.TryParse(Str(x["lineNum"]), NumberStyles.Any, CultureInfo.InvariantCulture, out var ln) ? ln : ++n,
                LineType = kind, Module = kind == "Module" ? Str(x["module"]) : "", SubMenuId = kind == "SubMenu" ? Str(x["subMenuId"]) : "",
                CountLocationId = Str(x["countLocationId"]),
                Extra = x.Where(kv => !LineFields.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)),
            };
            n = Math.Max(n, line.LineNum);
            if (kind == "Module" && !Modules.Contains(line.Module)) return Fail(400, "INVALID_MODULE", $"{line.Module} is not a module.");
            if (kind == "SubMenu")
            {
                if (line.SubMenuId.Length == 0) return Fail(400, "INVALID_REQUEST", "Select the menu this line opens.");
                if (line.SubMenuId.Equals(id, StringComparison.OrdinalIgnoreCase)) return Fail(400, "INVALID_REQUEST", "A menu can't open itself.");
                if (!all.TryGetValue(line.SubMenuId, out var sub)) return Fail(400, "NO_MENU", $"Menu {line.SubMenuId} does not exist.");
                line.Label = $"{sub.MenuId} - {sub.Name}";
            }
            else
            {
                line.Label = Str(x["label"]).Length > 0 ? Str(x["label"]) : line.Module;
            }
            if (line.Extra.Count == 0) line.Extra = null;
            menu.Lines.Add(line);
        }
        if (menu.IsDefault)
            foreach (var other in all.Values.Where(o => o.IsDefault && !o.MenuId.Equals(id, StringComparison.OrdinalIgnoreCase)))
            {
                other.IsDefault = false;
                await stores.Menus.SaveAsync(c.Company, other.MenuId, other, ct);
            }
        await stores.Menus.SaveAsync(c.Company, menu.MenuId, menu, ct);
        return Ok(MenuJson(menu));
    }

    private async Task<List<object>> SwitchesAsync(CancellationToken ct)
    {
        var saved = (await stores.Switches.ListAsync(HubStores.SwitchPk, ct)).ToDictionary(r => r.Rk, r => r.Value);
        // Only today's modules: a saved row for a dropped one goes with the next save.
        return Modules.Select(mod => saved.GetValueOrDefault(mod) ?? new ModuleSwitch { Module = mod })
            .Select(s => (object)new { module = s.Module, disabled = s.Disabled, appVersions = s.AppVersions, message = s.Message }).ToList();
    }

    /// <summary>The whole list: modules left out are switched back on.</summary>
    private async Task<PortalAnswer> SaveSwitchesAsync(JsonArray list, CancellationToken ct)
    {
        var rows = list.OfType<JsonObject>().Select(x => new ModuleSwitch
        {
            Module = Str(x["module"]), Disabled = Bool(x["disabled"]), AppVersions = Str(x["appVersions"]), Message = Str(x["message"]),
        }).ToList();
        if (rows.FirstOrDefault(r => !Modules.Contains(r.Module)) is { } bad) return Fail(400, "INVALID_MODULE", $"{bad.Module} is not a module.");
        foreach (var r in rows) await stores.Switches.SaveAsync(HubStores.SwitchPk, r.Module, r, ct);
        foreach (var old in await stores.Switches.ListAsync(HubStores.SwitchPk, ct))
            if (rows.All(r => r.Module != old.Rk)) await stores.Switches.DeleteAsync(HubStores.SwitchPk, old.Rk, ct);
        return Ok(new { });
    }

    // ---------- operations ----------

    private async Task<PortalAnswer> FailedPostingsAsync(PortalCaller c, string? state, CancellationToken ct)
    {
        state = state is "Waiting" or "All" ? state : "Failed";
        // At most PortalApi.D365Wait for D365FO, like the licence (performance test 6 Dec 2026: 60 s, then 503).
        var read = d365.PostQueueAsync(c.Company, state, 500, CancellationToken.None);
        if (await Task.WhenAny(read, Task.Delay(PortalApi.D365Wait, ct)) != read)
        {
            _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return Fail(503, "D365_UNAVAILABLE", "D365FO is not answering right now, so its post queue could not be read. Try again in a minute.");
        }
        return Ok((await read).Select(q => new
        {
            id = q.Id, kind = q.Kind, reference = q.Reference, warehouse = q.WarehouseId, user = q.UserName, device = q.DeviceId,
            queued = q.QueuedUtc, error = q.Error, state = q.State,
        }).ToList());
    }

    private async Task<PortalAnswer> PostingActionAsync(PortalCaller c, string id, bool retry, CancellationToken ct)
    {
        var refusal = await d365.PostingActionAsync(c.Company, id, retry, $"Cancelled from the portal by {c.UserId}", ct);
        return refusal.Length == 0 ? Ok(new { }) : Fail(409, "D365_REFUSED", refusal);
    }

    /// <summary>
    /// The devices' check-ins, worst first: failed work, then the longest silent. With page (6 Dec 2026: 5,000 devices
    /// drew slowly) one page of them for a store and the tiles worked out here; without, every row as before.
    /// </summary>
    private async Task<PortalAnswer> HealthAsync(PortalCaller c, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        // Both tables at once (they were read one after the other).
        var listing = registry.ListAsync(ct);
        var checkIns = stores.CheckIns.ListAsync(HubStores.CheckInPk, ct);
        var devices = new Dictionary<string, HubDevice>();
        foreach (var d in await listing) devices[d.DeviceId] = d;
        var now = _clock();
        var all = (await checkIns).Select(r => r.Value).Where(h => h.Company.Length == 0 || h.Company == c.Company).Select(h => new
        {
            deviceId = h.DeviceId, name = devices.GetValueOrDefault(h.DeviceId)?.Name ?? h.DeviceId, warehouse = h.Warehouse.Length > 0 ? h.Warehouse
                : devices.GetValueOrDefault(h.DeviceId)?.LastWarehouse ?? "", user = h.UserName, lastCheckIn = h.LastCheckIn, queuePending = h.QueuePending,
            queueFailed = h.QueueFailed, oldestQueuedSeconds = h.OldestQueuedSeconds, lastSync = h.LastSync, appVersion = h.AppVersion,
            lastSyncOk = h.LastSyncOk, lastSyncFull = h.LastSyncFull, items = h.Items, barcodes = h.Barcodes, syncMessage = h.SyncMessage,
            active = devices.GetValueOrDefault(h.DeviceId)?.Active ?? false,
        });
        if (!query.TryGetValue("page", out var pageText)) return Ok(all.OrderByDescending(h => h.lastCheckIn).ToList());

        var store = query.GetValueOrDefault("store") ?? "";
        var list = all.Where(h => store.Length == 0 || h.warehouse == store).ToList();
        var newest = Latest(list.Select(h => h.appVersion));
        bool Old(string v) => newest.Length > 0 && v.Length > 0 && v != newest && Latest([v, newest]) == newest;
        double Age(DateTimeOffset t) => t == default ? double.PositiveInfinity : (now - t).TotalSeconds;
        var size = int.TryParse(query.GetValueOrDefault("size"), out var z) ? Math.Clamp(z, 10, 500) : 50;
        var pages = Math.Max(1, (list.Count + size - 1) / size);
        var page = Math.Min(pages, int.TryParse(pageText, out var pg) ? Math.Max(1, pg) : 1);
        return Ok(new
        {
            rows = list.OrderByDescending(h => h.queueFailed).ThenByDescending(h => Age(h.lastCheckIn)).Skip((page - 1) * size).Take(size)
                .Select(h => new { h, old = Old(h.appVersion) }).Select(x => new
                {
                    x.h.deviceId, x.h.name, x.h.warehouse, x.h.user, x.h.lastCheckIn, x.h.queuePending, x.h.queueFailed, x.h.oldestQueuedSeconds,
                    x.h.lastSync, x.h.appVersion, x.h.active, x.old,
                }).ToList(),
            total = list.Count, page, pages, size,
            tiles = new
            {
                lastHour = list.Count(h => Age(h.lastCheckIn) < 3600), waiting = list.Count(h => h.queuePending > 0),
                silent = list.Count(h => Age(h.lastCheckIn) > 2 * 86400), old = list.Count(h => Old(h.appVersion)),
            },
        });
    }
}
