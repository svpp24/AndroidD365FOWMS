// What a device does around the work: its worker session (one active device per worker), its unsent
// work, the module switches, the sign-in log and feedback. Ported from HSMobileOpsSessionService,
// HSMobileOpsDeviceWorkService, HSMobileOpsSignInLogService and HSMobileOpsFeedbackService.
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Hub;

public sealed class AppDeviceServices(HubStores stores, DeviceRegistry registry, ID365Hub d365, WorkBook work, Func<DateTimeOffset>? clock = null,
    Cleanup.CleanupService? cleanup = null, Users.UserDirectory? users = null)
{
    /// <summary>A worker session lasts this long without a check (HSMobileOpsSessionService::sessionTtlSeconds).</summary>
    public static readonly TimeSpan SessionLife = TimeSpan.FromHours(12);
    public const int MaxPictures = 5;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>The device a request may speak for: the session's, or one of its own backup IDs (WorkBackup.backupDeviceId: id.take(56) + "~n").</summary>
    public static string OwnDevice(string asked, string sessionDevice) =>
        asked == sessionDevice || (asked.Length > 0 && asked.StartsWith(sessionDevice[..Math.Min(56, sessionDevice.Length)] + "~", StringComparison.Ordinal))
            ? asked : sessionDevice;

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    // ---------- worker session ----------

    /// <summary>startSession, peekSession, checkSession and endSession.</summary>
    public async Task<JsonObject> SessionAsync(string op, Req r, string deviceId, CancellationToken ct)
    {
        var response = new JsonObject
        {
            ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["SignedInElsewhere"] = false,
            ["OtherDevicePendingJobs"] = 0, ["OtherDevicePendingCounts"] = 0, ["OtherDeviceReportedUtc"] = "",
        };
        var company = r.Company;
        var user = r.S("UserName");
        if (company.Length == 0 || user.Length == 0 || deviceId.Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var jobs = (int)Math.Max(0, r.L("PendingJobs"));
        var counts = (int)Math.Max(0, r.L("PendingCounts"));
        await CheckInAsync(deviceId, company, user, "", jobs, r.S("AppVersion"), ct);
        var key = user.ToUpperInvariant();
        var now = _clock();

        if (op is "start" or "check")
        {
            // A licence that stopped being valid signs the device out at its next check. D365FO not
            // answering is not a reason to sign anyone out.
            try
            {
                var licence = await d365.LicenceAsync(company, ct);
                if (!licence.Valid)
                {
                    response["ErrorCode"] = licence.ErrorCode;
                    response["Message"] = licence.Message;
                    return response;
                }
            }
            catch (UnavailableException)
            {
            }
            var device = await registry.GetAsync(deviceId, ct);
            if (device is { Active: false, KeyRegistered: not null })
            {
                response["ErrorCode"] = "DEVICE_INACTIVE";
                response["Message"] = "This device has been deactivated in the portal.";
                return response;
            }
            // The worker's own access (user, 2 Dec 2026): Allow device login turned off, or the user
            // deactivated, ends the session here at its next check.
            if (users is not null)
            {
                var hubUser = await users.GetAsync(company, user, ct);
                var refusal = hubUser is null ? default
                    : !hubUser.Active ? ("INACTIVE", "This account has been deactivated")
                    : !hubUser.AllowDeviceLogin ? ("NO_DEVICE_LOGIN", "You can't sign in on handhelds any more. Ask your administrator to turn on Allow device login for you in Users.")
                    : default;
                if (refusal.Item1 is { } code)
                {
                    if (await stores.Sessions.GetAsync(company, user.ToUpperInvariant(), ct) is { } own && own.Value.DeviceId == deviceId)
                        await stores.Sessions.DeleteAsync(company, user.ToUpperInvariant(), ct);
                    response["ErrorCode"] = code;
                    response["Message"] = refusal.Item2;
                    return response;
                }
            }
        }

        var row = await stores.Sessions.GetAsync(company, key, ct);
        switch (op)
        {
            case "peek":
                if (row is not null && row.Value.DeviceId != deviceId)
                {
                    response["OtherDevicePendingJobs"] = row.Value.PendingJobs;
                    response["OtherDevicePendingCounts"] = row.Value.PendingCounts;
                    response["OtherDeviceReportedUtc"] = AppApi.UtcText(row.Value.ClaimedAtUtc);
                }
                break;
            case "check" when row is not null && row.Value.DeviceId != deviceId && row.Value.ExpiresUtc > now:
                response["Success"] = true;
                response["SignedInElsewhere"] = true;
                response["Message"] = $"{user} signed in on another device at {AppApi.UtcText(row.Value.ClaimedAtUtc)} (UTC)";
                return response;
            case "start" or "check":
                await stores.Sessions.SaveAsync(company, key, new WorkerSession
                {
                    UserName = user, DeviceId = deviceId, PendingJobs = jobs, PendingCounts = counts, ClaimedAtUtc = now, ExpiresUtc = now + SessionLife,
                }, ct);
                break;
            case "end" when row is not null && row.Value.DeviceId == deviceId:
                // Work left on the device: kept, so the next device can tell the worker; otherwise gone.
                if (jobs > 0 || counts > 0)
                {
                    row.Value.PendingJobs = jobs;
                    row.Value.PendingCounts = counts;
                    row.Value.ClaimedAtUtc = now;
                    row.Value.ExpiresUtc = now;
                    await stores.Sessions.SaveAsync(company, key, row.Value, ct);
                }
                else
                {
                    await stores.Sessions.DeleteAsync(company, key, ct);
                }
                break;
        }
        response["Success"] = true;
        return response;
    }

    private static JsonObject SkuAnswer() => new()
    {
        ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["RowsJson"] = "[]", ["RowCount"] = 0, ["NextKey"] = "", ["HasMore"] = false,
        ["ServerUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), ["Scope"] = "",
    };

    /// <summary>HSMobileOpsSkuPageSvc/heartbeat, answered here: the device's queue and version for Device health.</summary>
    public async Task<JsonObject> HeartbeatAsync(Req r, string deviceId, CancellationToken ct)
    {
        await UpdateCheckInAsync(deviceId, r.Company, c =>
        {
            if (r.S("Warehouse").Length > 0) c.Warehouse = r.S("Warehouse").ToUpperInvariant();
            if (r.S("AppVersion").Length > 0) c.AppVersion = r.S("AppVersion");
            c.QueuePending = (int)r.L("QueuePending");
            c.QueueFailed = (int)r.L("QueueFailed");
            c.OldestQueuedSeconds = (int)r.L("OldestQueuedSeconds");
            // Each kind of data's last and next sync (Operations > Handheld data); older apps send none.
            if (r.S("SyncKindsJson").Length > 0) c.SyncKindsJson = Clip(r.S("SyncKindsJson"), 8000);
        }, ct);
        return SkuAnswer();
    }

    /// <summary>HSMobileOpsSkuPageSvc/reportSync, answered here: the end of an item sync, for Device health and Item sync.</summary>
    public async Task<JsonObject> ReportSyncAsync(Req r, string deviceId, CancellationToken ct)
    {
        await UpdateCheckInAsync(deviceId, r.Company, c =>
        {
            if (r.S("Warehouse").Length > 0) c.Warehouse = r.S("Warehouse").ToUpperInvariant();
            if (r.S("AppVersion").Length > 0) c.AppVersion = r.S("AppVersion");
            c.LastSyncOk = r.B("Succeeded");
            c.LastSyncFull = r.B("Full");
            c.SyncSeconds = (int)r.L("Seconds");
            c.SyncMessage = r.S("Message");
            c.Scope = r.S("Scope");
            if (c.LastSyncOk == true)
            {
                c.LastSync = _clock();
                c.Items = r.L("Items");
                c.Barcodes = r.L("Barcodes");
            }
        }, ct);
        return SkuAnswer();
    }

    private async Task UpdateCheckInAsync(string deviceId, string company, Action<DeviceCheckIn> change, CancellationToken ct)
    {
        try
        {
            var old = (await stores.CheckIns.GetAsync(HubStores.CheckInPk, deviceId, ct))?.Value;
            var c = old ?? new DeviceCheckIn { DeviceId = deviceId };
            if (company.Length > 0) c.Company = company;
            change(c);
            c.LastCheckIn = _clock();
            await stores.CheckIns.SaveAsync(HubStores.CheckInPk, deviceId, c, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
    }

    /// <summary>The device's last report for Device health. Never fails the call it rides on.</summary>
    public async Task CheckInAsync(string deviceId, string company, string user, string warehouse, int queuePending, string appVersion, CancellationToken ct)
    {
        try
        {
            var old = (await stores.CheckIns.GetAsync(HubStores.CheckInPk, deviceId, ct))?.Value;
            var c = old ?? new DeviceCheckIn { DeviceId = deviceId };
            c.Company = company;
            if (user.Length > 0) c.UserName = user;
            if (warehouse.Length > 0) c.Warehouse = warehouse;
            if (appVersion.Length > 0) c.AppVersion = appVersion;
            c.QueuePending = queuePending;
            c.LastCheckIn = _clock();
            await stores.CheckIns.SaveAsync(HubStores.CheckInPk, deviceId, c, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
    }

    // ---------- device work and app control ----------

    /// <summary>Every device work answer carries the clean-up settings, the switched-off modules and the re-sync ask.</summary>
    private async Task<JsonObject> WorkResponseAsync(string appVersion, CancellationToken ct, string company = "")
    {
        // The company's clean-up settings for the handhelds (portal, Admin > Clean-up).
        var (on, journals, orders, work) = cleanup is null ? (true, 7, 30, 30) : await cleanup.DeviceSettingsAsync(company, ct);
        return new()
        {
            ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["Stored"] = 0, ["Held"] = null,
            ["DeviceCleanup"] = on, ["FinishedJournalDays"] = journals, ["OrderHistoryDays"] = orders, ["OldWorkDays"] = work,
            ["Items"] = new JsonArray(), ["DisabledModules"] = await DisabledModulesAsync(appVersion, ct), ["FullResyncAfterUtc"] = "",
            // How often each kind of data syncs and whether the company's menus use it (Operations > Handheld data).
            ["SyncPlan"] = await PlanAsync(company, ct),
        };
    }

    private async Task<JsonArray> PlanAsync(string company, CancellationToken ct)
    {
        try
        {
            return await new HandheldSync(stores, _clock).PlanAsync(company, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return []; // the device keeps the plan it has
        }
    }

    /// <summary>HSMobileOpsModuleSwitch::disabledFor: switched off for every version (AppVersions blank) or for this one.</summary>
    public async Task<JsonArray> DisabledModulesAsync(string appVersion, CancellationToken ct)
    {
        var list = new JsonArray();
        foreach (var s in (await stores.Switches.ListAsync(HubStores.SwitchPk, ct)).Select(x => x.Value).Where(s => s.Disabled))
        {
            var versions = s.AppVersions.Replace(" ", "");
            if (versions.Length > 0 && (appVersion.Length == 0 || !$",{versions},".Contains($",{appVersion},", StringComparison.Ordinal))) continue;
            list.Add(new JsonObject { ["Module"] = s.Module, ["Message"] = s.Message });
        }
        return list;
    }

    private static bool WorkRequestOk(Req r, string deviceId) => r.Company.Length > 0 && deviceId.Length > 0 && r.S("UserName").Length > 0;

    public async Task<JsonObject> SyncWorkAsync(Req r, string sessionDevice, CancellationToken ct)
    {
        var response = await WorkResponseAsync(r.S("AppVersion"), ct, r.Company);
        var deviceId = OwnDevice(r.S("DeviceId"), sessionDevice);
        if (!WorkRequestOk(r, deviceId))
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var result = await work.SyncAsync(r.Company, deviceId, r.S("UserName"), Clip(r.S("AppVersion"), 40), Clip(r.S("DeviceModel"), 121),
            r.Raw["ItemsJson"]?.ToString() ?? "", r.B("Complete"), r.S("ClearDeviceId"), r.Raw["RemovedKeysJson"]?.ToString() ?? "", ct);
        if (result.ErrorCode.Length > 0)
        {
            response["ErrorCode"] = result.ErrorCode;
            response["Message"] = result.Message;
            return response;
        }
        response["Stored"] = result.Stored;
        response["Held"] = result.Held;
        response["Success"] = true;
        return response;
    }

    public async Task<JsonObject> ListWorkAsync(Req r, string sessionDevice, CancellationToken ct)
    {
        var response = await WorkResponseAsync(r.S("AppVersion"), ct, r.Company);
        var deviceId = OwnDevice(r.S("DeviceId"), sessionDevice);
        if (!WorkRequestOk(r, deviceId))
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        response["Items"] = new JsonArray((await work.OthersAsync(r.Company, r.S("UserName"), deviceId, ct)).Select(w => (JsonNode)new JsonObject
        {
            ["Key"] = w.WorkKey, ["UserName"] = w.UserName, ["WarehouseId"] = w.WarehouseId, ["Kind"] = w.Kind, ["Reference"] = w.Reference,
            ["Summary"] = w.Summary, ["LineCount"] = w.LineCount, ["CapturedMs"] = w.CapturedUtc.ToUnixTimeSeconds() * 1000, ["Payload"] = w.Payload,
            ["Archived"] = false, ["DeviceId"] = w.DeviceId, ["UpdatedUtc"] = AppApi.UtcText(w.UpdatedUtc), ["AppVersion"] = w.AppVersion,
        }).ToArray());
        response["Success"] = true;
        return response;
    }

    public async Task<JsonObject> AppControlAsync(Req r, CancellationToken ct)
    {
        var response = await WorkResponseAsync(r.S("AppVersion"), ct, r.Company);
        response["Success"] = true;
        return response;
    }

    // ---------- sign-in log ----------

    /// <summary>HSMobileOpsSignInLogService.logSession: one row per session; its end is set once, never reopened.</summary>
    public async Task<JsonObject> LogSessionAsync(Req r, string deviceId, CancellationToken ct)
    {
        var response = new JsonObject { ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "" };
        var sessionId = Clip(r.S("SessionId"), 64);
        var signIn = r.L("SignInMillis");
        if (sessionId.Length == 0 || r.S("UserName").Length == 0 || signIn <= 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            response["Message"] = "The session had no ID, worker or sign-in time";
            return response;
        }
        var company = Clip(r.Company, 4);
        var row = await stores.SignInLog.GetAsync(company, sessionId, ct);
        var log = row?.Value ?? new SignInLogEntry
        {
            SessionId = sessionId, UserName = r.S("UserName"), Company = company, WarehouseId = r.S("WarehouseId"), DeviceId = Clip(deviceId, 64),
            DeviceName = Clip(r.S("DeviceName"), 121), AppVersion = Clip(r.S("AppVersionName"), 32), SignedInOffline = r.B("SignedInOffline"),
            SignInUtc = DateTimeOffset.FromUnixTimeSeconds(signIn / 1000),
        };
        var signOut = r.L("SignOutMillis");
        if (signOut > 0 && log.SignOutUtc is null && DateTimeOffset.FromUnixTimeSeconds(signOut / 1000) >= log.SignInUtc)
        {
            log.SignOutUtc = DateTimeOffset.FromUnixTimeSeconds(signOut / 1000);
            log.EndReason = Clip(r.S("EndReason"), 30);
            log.DurationMinutes = Math.Round((log.SignOutUtc.Value - log.SignInUtc).TotalMinutes, 2);
        }
        try
        {
            await stores.SignInLog.SaveAsync(company, sessionId, log, ct, row?.ETag ?? "");
        }
        catch (ConcurrencyException)
        {
            // Sent twice at once: the other call recorded it.
        }
        response["Success"] = true;
        return response;
    }

    // ---------- feedback ----------

    private static JsonObject FeedbackResponse() => new()
    {
        ["Success"] = false, ["ErrorCode"] = "", ["Message"] = "", ["AlreadyCreated"] = false, ["Items"] = new JsonArray(),
    };

    private static string FeedbackType(string value) => value is "Idea" or "Question" ? value : "Problem";

    public static string PicturePath(string feedbackId, int n) => $"feedback/{Uri.EscapeDataString(feedbackId)}/{n}.jpg";
    public static string LogsPath(string feedbackId) => $"feedback/{Uri.EscapeDataString(feedbackId)}/logs.txt";

    /// <summary>
    /// HSMobileOpsFeedbackService.submitFeedback. Sent again (same FeedbackId): AlreadyCreated. A
    /// picture that can't be read never loses the feedback - the reason goes at the top of its logs.
    /// </summary>
    public async Task<JsonObject> SubmitFeedbackAsync(Req r, string deviceId, CancellationToken ct)
    {
        var response = FeedbackResponse();
        var id = r.S("FeedbackId");
        var message = r.Raw["Message"]?.ToString() ?? "";
        if (id.Length == 0 || message.Trim().Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            response["Message"] = "The feedback was empty";
            return response;
        }
        if (await stores.Feedback.GetAsync(HubStores.FeedbackPk, id, ct) is not null)
        {
            response["Success"] = true;
            response["AlreadyCreated"] = true;
            return response;
        }
        var f = new HubFeedback
        {
            FeedbackId = id, FeedbackType = FeedbackType(r.S("FeedbackType")), Screen = Clip(r.S("Screen"), 100), Message = message,
            UserName = r.S("UserName"), Company = r.Company, WarehouseId = r.S("WarehouseId"), AppVersion = Clip(r.S("AppVersion"), 32),
            DeviceModel = Clip(r.S("DeviceModel"), 121), DeviceId = Clip(deviceId, 64), SubmittedUtc = _clock(), Status = "New",
        };
        var problems = new List<string>();
        // The first picture is the screenshot; the others (up to 5) are Pictures[1..].
        var pictures = new List<(int N, string Base64)>();
        if (r.S("ScreenshotBase64").Length > 0) pictures.Add((1, r.S("ScreenshotBase64")));
        if (r.Raw["Pictures"] is JsonArray all)
            pictures.AddRange(all.Select((p, i) => (N: i + 1, Base64: p?.ToString() ?? "")).Where(p => p.N > 1 && p.N <= MaxPictures && p.Base64.Length > 0));
        foreach (var (n, base64) in pictures)
        {
            try
            {
                await stores.Blobs.PutAsync(PicturePath(id, n), Convert.FromBase64String(base64), "image/jpeg", ct);
                f.Pictures.Add(n);
            }
            catch (FormatException)
            {
                problems.Add(n == 1 ? "Screenshot not attached: it was not valid base64." : $"Picture {n} not saved: it was not valid base64.");
            }
        }
        var logs = string.Join("\n\n", problems.Append(r.Raw["Logs"]?.ToString() ?? "").Where(s => s.Length > 0));
        if (logs.Length > 0)
        {
            await stores.Blobs.PutAsync(LogsPath(id), Encoding.UTF8.GetBytes(logs), "text/plain; charset=utf-8", ct);
            f.HasLogs = true;
        }
        try
        {
            await stores.Feedback.SaveAsync(HubStores.FeedbackPk, id, f, ct, "");
        }
        catch (ConcurrencyException)
        {
            // A resend that raced the first one: it is recorded, which is all the device needs.
            response["AlreadyCreated"] = true;
        }
        if (problems.Count > 0) response["Message"] = problems[^1];
        response["Success"] = true;
        return response;
    }

    /// <summary>HSMobileOpsFeedbackService.listMyFeedback: the worker's newest first, 30 (or Take, at most 100).</summary>
    public async Task<JsonObject> ListFeedbackAsync(Req r, CancellationToken ct)
    {
        var response = FeedbackResponse();
        var user = r.S("UserName");
        if (user.Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            return response;
        }
        var take = r.L("Take") > 0 ? (int)Math.Min(r.L("Take"), 100) : 30;
        // From the index once it is ready (6 Dec 2026); until then every row, as before.
        var mine = (await stores.Feedback.ReadyAsync(TimeSpan.FromSeconds(5), ct)).Ready ? await stores.Feedback.OfUserAsync(user, take, ct)
            : (await stores.Feedback.ListAsync(HubStores.FeedbackPk, ct)).Select(x => x.Value).Where(f => f.UserName.Equals(user, StringComparison.OrdinalIgnoreCase)).ToList();
        response["Items"] = new JsonArray(mine.OrderByDescending(f => f.SubmittedUtc).Take(take)
            .Select(f => (JsonNode)new JsonObject
            {
                ["FeedbackId"] = f.FeedbackId, ["SubmittedUtc"] = AppApi.UtcText(f.SubmittedUtc), ["Screen"] = f.Screen, ["FeedbackType"] = f.FeedbackType,
                ["Message"] = f.Message, ["Status"] = f.Status, ["Response"] = f.Response,
            }).ToArray());
        response["Success"] = true;
        return response;
    }

    public static string StatusText(string status) => status switch { "InProgress" => "In progress", "WontDo" => "Won't do", _ => status };

    /// <summary>HSMobileOpsFeedbackService.updateFeedback: the worker's own, while it is still New.</summary>
    public async Task<JsonObject> UpdateFeedbackAsync(Req r, CancellationToken ct)
    {
        var response = FeedbackResponse();
        var message = r.Raw["Message"]?.ToString() ?? "";
        if (r.S("FeedbackId").Length == 0 || r.S("UserName").Length == 0 || message.Trim().Length == 0)
        {
            response["ErrorCode"] = "INVALID_REQUEST";
            response["Message"] = "The feedback was empty";
            return response;
        }
        var row = await stores.Feedback.GetAsync(HubStores.FeedbackPk, r.S("FeedbackId"), ct);
        if (row is null || !row.Value.UserName.Equals(r.S("UserName"), StringComparison.OrdinalIgnoreCase))
        {
            response["ErrorCode"] = "NOT_FOUND";
            response["Message"] = "That feedback was not found";
            return response;
        }
        if (row.Value.Status != "New")
        {
            response["ErrorCode"] = "NOT_EDITABLE";
            response["Message"] = $"The team has already picked this up ({StatusText(row.Value.Status)}) - send new feedback instead";
            return response;
        }
        row.Value.FeedbackType = FeedbackType(r.S("FeedbackType"));
        row.Value.Message = message;
        try
        {
            await stores.Feedback.SaveAsync(HubStores.FeedbackPk, row.Rk, row.Value, ct, row.ETag);
        }
        catch (ConcurrencyException)
        {
            response["ErrorCode"] = "NOT_EDITABLE";
            response["Message"] = "The team has just picked this up - send new feedback instead";
            return response;
        }
        response["Success"] = true;
        return response;
    }
}
