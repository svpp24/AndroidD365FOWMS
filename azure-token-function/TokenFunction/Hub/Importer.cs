// The one-off move of the hub's tables from D365FO (POST /api/portal-api/admin/import): every table
// is read page by page through HSMobileOpsMiddlewareSvc.exportTable and stored by its key, so
// running it again updates rows and never makes duplicates. Rows come as objects with every field
// by its AOT name plus RecId and DataAreaId; containers base64, utcdatetime ISO, enums symbol names.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Hub;

public sealed record ImportCount(string Table, int Read, int Stored, string Error = "");

public sealed class Importer(HubStores stores, UserDirectory users, ID365Hub d365, DeviceRegistry registry, Func<DateTimeOffset>? clock = null)
{
    public const int PageSize = 500;
    /// <summary>The worker-session table HSMobileOpsSessionService uses (its SESSION rows).</summary>
    public const string SessionTable = "HSMobileOpsLineClaim";
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly List<ImportCount> _counts = [];

    // ---------- reading rows ----------

    private static string S(JsonObject o, string name) => (o[name] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var n => n.ToJsonString(),
    }).Trim();

    /// <summary>NoYes as a symbol ("Yes"), a boolean or a number.</summary>
    private static bool B(JsonObject o, string name) => S(o, name).ToLowerInvariant() is "yes" or "true" or "1";
    private static int I(JsonObject o, string name) => int.TryParse(S(o, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : (int)D(o, name);
    private static long L(JsonObject o, string name) => long.TryParse(S(o, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static decimal D(JsonObject o, string name) => decimal.TryParse(S(o, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0;

    /// <summary>A utcdatetime; D365FO's empty one (1900-01-01) is null.</summary>
    private static DateTimeOffset? T(JsonObject o, string name) =>
        DateTimeOffset.TryParse(S(o, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year > 1900 ? t : null;

    /// <summary>
    /// A picture from a container field. The container may wrap the file in its own header: the file
    /// starts at the JPEG or PNG signature.
    /// </summary>
    public static byte[] Picture(string base64)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return []; }
        for (var i = 0; i + 3 < bytes.Length; i++)
        {
            if ((bytes[i] == 0xFF && bytes[i + 1] == 0xD8 && bytes[i + 2] == 0xFF)
                || (bytes[i] == 0x89 && bytes[i + 1] == 0x50 && bytes[i + 2] == 0x4E && bytes[i + 3] == 0x47))
                return i == 0 ? bytes : bytes[i..];
        }
        return bytes;
    }

    private async Task<List<JsonObject>> ReadAsync(string table, CancellationToken ct)
    {
        var rows = new List<JsonObject>();
        long after = 0;
        for (var page = 0; page < 100_000; page++)
        {
            var p = await d365.ExportAsync(table, after, PageSize, ct);
            rows.AddRange(p.Rows);
            if (!p.HasMore || p.NextRecId <= after) break;
            after = p.NextRecId;
        }
        return rows;
    }

    /// <summary>Reads one table; a table D365FO refuses is reported and the import goes on.</summary>
    private async Task<List<JsonObject>?> TryReadAsync(string table, CancellationToken ct)
    {
        try
        {
            return await ReadAsync(table, ct);
        }
        catch (Exception e) when (e is UnavailableException or ThrottledException or HttpRequestException or System.Text.Json.JsonException)
        {
            _counts.Add(new ImportCount(table, 0, 0, e.Message));
            return null;
        }
    }

    // ---------- the import ----------

    public async Task<IReadOnlyList<ImportCount>> RunAsync(CancellationToken ct)
    {
        _counts.Clear();
        await UsersAsync(ct);
        await MenusAsync(ct);
        await SwitchesAsync(ct);
        await DevicesAsync(ct);
        await SetupCodesAsync(ct);
        await FeedbackAsync(ct);
        await SignInLogAsync(ct);
        await WorkAsync(ct);
        await SessionsAsync(ct);
        return _counts.ToList();
    }

    private async Task UsersAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsUser", ct);
        if (rows is null) return;
        var now = _clock();
        var byRecId = new Dictionary<long, HubUser>();
        var states = new Dictionary<HubUser, (DateTimeOffset? LastSignIn, DateTimeOffset? LockedUntil)>();
        foreach (var r in rows)
        {
            if (S(r, "UserName").Length == 0) continue;
            var u = new HubUser
            {
                Company = S(r, "DataAreaId").ToUpperInvariant(), UserId = S(r, "UserName"), Name = S(r, "DisplayName"),
                PasswordHash = S(r, "PasswordHash"), PasswordSalt = S(r, "PasswordSalt"), HashIterations = I(r, "HashIterations"),
                Active = B(r, "IsActive"), PersonnelNumber = S(r, "PersonnelNumber"), IsSupervisor = B(r, "IsSupervisor"),
                CycleCountSupervisor = B(r, "IsCycleCountSupervisor"), ExternalCounter = B(r, "IsExternalCounter"), CounterTeam = S(r, "CounterTeam"),
                MenuId = S(r, "MenuId"), MaxOverPercent = D(r, "MaxOverPercent"), MaxOverQty = D(r, "MaxOverQty"),
                MustChangePassword = B(r, "MustChangePassword"), PortalAdmin = B(r, "PortalAdmin"), PortalAccess = B(r, "PortalAccess") || B(r, "PortalAdmin"),
                Received = now, Modified = now, ModifiedBy = "import",
            };
            byRecId[L(r, "RecId")] = u;
            states[u] = (T(r, "LastSignInUtc"), T(r, "LockedUntilUtc"));
        }

        var warehouses = await TryReadAsync("HSMobileOpsUserWarehouse", ct) ?? [];
        var whStored = 0;
        foreach (var r in warehouses)
        {
            if (!byRecId.TryGetValue(L(r, "UserRecId"), out var u)) continue;
            var wh = S(r, "WarehouseId").ToUpperInvariant();
            if (wh.Length == 0) continue;
            if (!u.Warehouses.Contains(wh)) u.Warehouses.Add(wh);
            if (S(r, "SiteId").Length > 0) u.Sites[wh] = S(r, "SiteId");
            if (B(r, "IsDefault")) u.DefaultWarehouse = wh;
            whStored++;
        }

        var modules = await TryReadAsync("HSMobileOpsUserModulePermission", ct) ?? [];
        var modStored = 0;
        foreach (var r in modules)
        {
            if (!byRecId.TryGetValue(L(r, "UserRecId"), out var u) || S(r, "Module").Length == 0) continue;
            u.Modules.RemoveAll(m => m.Module == S(r, "Module"));
            u.Modules.Add(new ModuleRight { Module = S(r, "Module"), Allowed = B(r, "IsAllowed") });
            modStored++;
        }

        foreach (var u in byRecId.Values)
        {
            await users.SaveAsync(u, ct);
            var (last, locked) = states[u];
            var s = await users.StateAsync(u.UserId, ct);
            if (last > (s.LastSignIn ?? DateTimeOffset.MinValue)) s.LastSignIn = last;
            if (locked > now && locked > (s.LockedUntil ?? DateTimeOffset.MinValue)) s.LockedUntil = locked;
            await users.SaveStateAsync(u.UserId, s, ct);
        }
        _counts.Insert(0, new ImportCount("HSMobileOpsUser", rows.Count, byRecId.Count));
        _counts.Add(new ImportCount("HSMobileOpsUserWarehouse", warehouses.Count, whStored));
        _counts.Add(new ImportCount("HSMobileOpsUserModulePermission", modules.Count, modStored));
    }

    private async Task MenusAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsMenu", ct);
        if (rows is null) return;
        var byRecId = new Dictionary<long, (string Company, HubMenu Menu)>();
        foreach (var r in rows.Where(r => S(r, "MenuId").Length > 0))
            byRecId[L(r, "RecId")] = (S(r, "DataAreaId").ToUpperInvariant(), new HubMenu { MenuId = S(r, "MenuId"), Name = S(r, "Name"), IsDefault = B(r, "IsDefault") });
        var lines = await TryReadAsync("HSMobileOpsMenuLine", ct) ?? [];
        var lineStored = 0;
        foreach (var r in lines)
        {
            if (!byRecId.TryGetValue(L(r, "MenuRecId"), out var m)) continue;
            m.Menu.Lines.Add(new HubMenuLine
            {
                LineNum = D(r, "LineNum"), LineType = S(r, "LineType") == "SubMenu" ? "SubMenu" : "Module", Module = S(r, "Module"),
                SubMenuId = S(r, "SubMenuId"), CountLocationId = S(r, "CountLocationId"), Label = S(r, "Opens"),
            });
            lineStored++;
        }
        foreach (var (company, menu) in byRecId.Values)
        {
            menu.Lines = menu.Lines.OrderBy(l => l.LineNum).ToList();
            await stores.Menus.SaveAsync(company, menu.MenuId, menu, ct);
        }
        _counts.Add(new ImportCount("HSMobileOpsMenu", rows.Count, byRecId.Count));
        _counts.Add(new ImportCount("HSMobileOpsMenuLine", lines.Count, lineStored));
    }

    private async Task SwitchesAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsModuleSwitch", ct);
        if (rows is null) return;
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "Module").Length > 0))
        {
            await stores.Switches.SaveAsync(HubStores.SwitchPk, S(r, "Module"), new ModuleSwitch
            {
                Module = S(r, "Module"), Disabled = B(r, "Disabled"), AppVersions = S(r, "AppVersions"), Message = S(r, "Message"),
            }, ct);
            stored++;
        }
        _counts.Add(new ImportCount("HSMobileOpsModuleSwitch", rows.Count, stored));
    }

    private async Task DevicesAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsDevice", ct);
        if (rows is null) return;
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "DeviceId").Length > 0))
        {
            var id = S(r, "DeviceId");
            var d = (await stores.Devices.GetAsync(HubStores.DevicePk, id, ct))?.Value ?? new HubDevice { DeviceId = id };
            d.Brand = S(r, "DeviceBrand");
            d.Model = S(r, "DeviceModel");
            if (!d.Renamed) d.Name = S(r, "FriendlyName").Length > 0 ? S(r, "FriendlyName") : DeviceRegistry.FriendlyName(d.Brand, d.Model);
            d.Platform = S(r, "Platform");
            d.PlatformVersion = S(r, "PlatformVersion");
            d.AppVersion = S(r, "AppVersionName");
            d.LastUser = S(r, "LastUserName");
            d.LastSite = S(r, "LastSiteId");
            d.LastWarehouse = S(r, "LastWarehouseId");
            d.LastSignIn = T(r, "LastSignInUtc") ?? d.LastSignIn;
            d.FirstSeen = T(r, "FirstSeenUtc") ?? d.FirstSeen;
            d.Active = B(r, "IsActive");
            if (S(r, "PublicKey").Length > 0) d.PublicKey = S(r, "PublicKey");
            d.KeyRegistered = T(r, "KeyRegisteredUtc") ?? d.KeyRegistered;
            await stores.Devices.SaveAsync(HubStores.DevicePk, id, d, ct);
            stored++;
        }
        _counts.Add(new ImportCount("HSMobileOpsDevice", rows.Count, stored));
    }

    private async Task SetupCodesAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsDeviceSetupCode", ct);
        if (rows is null) return;
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "CodeHash").Length > 0))
        {
            var id = "R" + L(r, "RecId");
            await stores.SetupCodes.SaveAsync(HubStores.CodePk, id, new SetupCode
            {
                Id = id, Label = S(r, "Label"), Company = S(r, "Company").ToUpperInvariant(), CodeHash = S(r, "CodeHash").ToLowerInvariant(),
                ExpiresUtc = T(r, "ExpiresUtc") ?? _clock(), MaxUses = I(r, "MaxUses"), Uses = I(r, "Uses"), LastDeviceId = S(r, "LastDeviceId"),
                Created = T(r, "CreatedDateTime") ?? _clock(), CreatedBy = "import",
            }, ct);
            stored++;
        }
        _counts.Add(new ImportCount("HSMobileOpsDeviceSetupCode", rows.Count, stored));
    }

    private async Task FeedbackAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsFeedback", ct);
        if (rows is null) return;
        var pictures = await TryReadAsync("HSMobileOpsFeedbackPicture", ct) ?? [];
        var picStored = 0;
        var extra = new Dictionary<string, List<int>>();
        foreach (var r in pictures)
        {
            var bytes = Picture(S(r, "Picture"));
            if (S(r, "FeedbackId").Length == 0 || bytes.Length == 0) continue;
            var n = I(r, "PictureNum");
            await stores.Blobs.PutAsync(AppDeviceServices.PicturePath(S(r, "FeedbackId"), n), bytes, "image/jpeg", ct);
            (extra.TryGetValue(S(r, "FeedbackId"), out var l) ? l : extra[S(r, "FeedbackId")] = []).Add(n);
            picStored++;
        }
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "FeedbackId").Length > 0))
        {
            var id = S(r, "FeedbackId");
            var f = new HubFeedback
            {
                FeedbackId = id, FeedbackType = S(r, "FeedbackType") is { Length: > 0 } t ? t : "Problem", Screen = S(r, "Screen"), Message = S(r, "Message"),
                Status = S(r, "Status") is { Length: > 0 } st ? st : "New", Response = S(r, "Response"), UserName = S(r, "UserName"),
                WarehouseId = S(r, "WarehouseId"), AppVersion = S(r, "AppVersion"), DeviceModel = S(r, "DeviceModel"), DeviceId = S(r, "DeviceId"),
                SubmittedUtc = T(r, "SubmittedUtc") ?? _clock(),
            };
            var shot = Picture(S(r, "Screenshot"));
            if (shot.Length > 0)
            {
                await stores.Blobs.PutAsync(AppDeviceServices.PicturePath(id, 1), shot, "image/jpeg", ct);
                f.Pictures.Add(1);
            }
            f.Pictures.AddRange(extra.GetValueOrDefault(id) ?? []);
            f.Pictures = f.Pictures.Distinct().Order().ToList();
            if (S(r, "Logs").Length > 0)
            {
                await stores.Blobs.PutAsync(AppDeviceServices.LogsPath(id), Encoding.UTF8.GetBytes(S(r, "Logs")), "text/plain; charset=utf-8", ct);
                f.HasLogs = true;
            }
            await stores.Feedback.SaveAsync(HubStores.FeedbackPk, id, f, ct);
            stored++;
        }
        _counts.Add(new ImportCount("HSMobileOpsFeedback", rows.Count, stored));
        _counts.Add(new ImportCount("HSMobileOpsFeedbackPicture", pictures.Count, picStored));
    }

    private async Task SignInLogAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsSignInLog", ct);
        if (rows is null) return;
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "SessionId").Length > 0))
        {
            var company = S(r, "CompanyId").ToUpperInvariant();
            await stores.SignInLog.SaveAsync(company, S(r, "SessionId"), new SignInLogEntry
            {
                SessionId = S(r, "SessionId"), UserName = S(r, "UserName"), Company = company, WarehouseId = S(r, "WarehouseId"),
                DeviceId = S(r, "DeviceId"), DeviceName = S(r, "DeviceName"), AppVersion = S(r, "AppVersionName"), SignedInOffline = B(r, "SignedInOffline"),
                SignInUtc = T(r, "SignInUtc") ?? DateTimeOffset.UnixEpoch, SignOutUtc = T(r, "SignOutUtc"), EndReason = S(r, "EndReason"),
                DurationMinutes = (double)D(r, "DurationMinutes"),
            }, ct);
            stored++;
        }
        _counts.Add(new ImportCount("HSMobileOpsSignInLog", rows.Count, stored));
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync("HSMobileOpsDeviceWork", ct);
        if (rows is null) return;
        var stored = 0;
        var held = new Dictionary<string, int>();
        foreach (var r in rows.Where(r => S(r, "DeviceId").Length > 0 && S(r, "WorkKey").Length > 0))
        {
            var w = new DeviceWorkRow
            {
                DeviceId = S(r, "DeviceId"), WorkKey = S(r, "WorkKey"), Company = S(r, "CompanyId").ToUpperInvariant(), UserName = S(r, "UserName"),
                WarehouseId = S(r, "WarehouseId"), Kind = S(r, "Kind"), Reference = S(r, "Reference"), Summary = S(r, "Summary"), LineCount = I(r, "LineCount"),
                CapturedUtc = T(r, "CapturedUtc") ?? _clock(), UpdatedUtc = T(r, "UpdatedUtc") ?? _clock(), AppVersion = S(r, "AppVersion"),
                DeviceModel = S(r, "DeviceModel"), Archived = B(r, "Archived"),
            };
            var payload = r["PayloadJson"]?.ToString() ?? "";
            if (payload.Length > WorkBook.MaxRowPayload)
            {
                w.PayloadBlob = $"work/{Uri.EscapeDataString(w.DeviceId)}/{Uri.EscapeDataString(w.WorkKey)}.json";
                await stores.Blobs.PutAsync(w.PayloadBlob, Encoding.UTF8.GetBytes(payload), "application/json", ct);
            }
            else
            {
                w.Payload = payload;
            }
            await stores.Work.SaveAsync(w.DeviceId, w.WorkKey, w, ct);
            if (!w.Archived) held[w.DeviceId] = held.GetValueOrDefault(w.DeviceId) + 1;
            stored++;
        }
        foreach (var (device, n) in held) await registry.SetWaitingWorkAsync(device, n, ct);
        _counts.Add(new ImportCount("HSMobileOpsDeviceWork", rows.Count, stored));
    }

    private async Task SessionsAsync(CancellationToken ct)
    {
        var rows = await TryReadAsync(SessionTable, ct);
        if (rows is null) return;
        var stored = 0;
        foreach (var r in rows.Where(r => S(r, "ProcessType") == "SESSION" && L(r, "LineNumber") == 0 && S(r, "SourceId").Length > 0))
        {
            var pending = S(r, "ClaimedByDisplayName").Split(';');
            await stores.Sessions.SaveAsync(S(r, "DataAreaId").ToUpperInvariant(), S(r, "SourceId").ToUpperInvariant(), new WorkerSession
            {
                UserName = S(r, "SourceId"), DeviceId = S(r, "DeviceId"),
                PendingJobs = pending.Length == 2 && int.TryParse(pending[0], out var j) ? j : 0,
                PendingCounts = pending.Length == 2 && int.TryParse(pending[1], out var c) ? c : 0,
                ClaimedAtUtc = T(r, "ClaimedAtUtc") ?? _clock(), ExpiresUtc = T(r, "ClaimExpiresUtc") ?? _clock(),
            }, ct);
            stored++;
        }
        _counts.Add(new ImportCount(SessionTable, rows.Count, stored));
    }
}
