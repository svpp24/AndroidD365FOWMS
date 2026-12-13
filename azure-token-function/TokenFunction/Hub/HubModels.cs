// What the hub keeps, one class per table (HubStores). The fields follow the D365FO tables they
// were imported from (HSMobileOpsDevice, HSMobileOpsDeviceSetupCode, ...), so a row reads the same
// on both sides. Hub users are Users.HubUser.
namespace HsMobileOps.TokenFunction.Hub;

/// <summary>A handheld (HSMobileOpsDevice). Environment-wide, like the licence.</summary>
public sealed class HubDevice
{
    public string DeviceId { get; set; } = "";
    /// <summary>Brand and model, or the name an admin gave it in the portal (Renamed).</summary>
    public string Name { get; set; } = "";
    public bool Renamed { get; set; }
    public string Brand { get; set; } = "";
    public string Model { get; set; } = "";
    public string Platform { get; set; } = "";
    public string PlatformVersion { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string LastUser { get; set; } = "";
    public string LastSite { get; set; } = "";
    public string LastWarehouse { get; set; } = "";
    public string LastCompany { get; set; } = "";
    public DateTimeOffset? LastSignIn { get; set; }
    public DateTimeOffset? FirstSeen { get; set; }
    public bool Active { get; set; }
    public string PublicKey { get; set; } = "";
    public DateTimeOffset? KeyRegistered { get; set; }
    /// <summary>The setup code's label (and company) the device joined with.</summary>
    public string SetUpWith { get; set; } = "";
    /// <summary>Its unsent work held here (DeviceWork rows, not archived), kept up to date by syncWork.</summary>
    public int WaitingWork { get; set; }
}

/// <summary>A device setup code (HSMobileOpsDeviceSetupCode). The code itself is never kept, only its hash.</summary>
public sealed class SetupCode
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Company { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public DateTimeOffset ExpiresUtc { get; set; }
    public int MaxUses { get; set; }
    public int Uses { get; set; }
    public string LastDeviceId { get; set; } = "";
    public bool Closed { get; set; }
    public DateTimeOffset Created { get; set; }
    public string CreatedBy { get; set; } = "";

    public string State(DateTimeOffset now) => Closed ? "Closed" : ExpiresUtc <= now ? "Expired" : Uses >= MaxUses ? "UsedUp" : "Open";
}

/// <summary>A handheld menu (HSMobileOpsMenu with its HSMobileOpsMenuLine rows). Per company.</summary>
public sealed class HubMenu
{
    public string MenuId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    /// <summary>
    /// Saved since ON_HAND became a module (13 Dec 2026): its lines decide whether On-hand shows. False
    /// (older menus) = shown with an ON_HAND line first - see HubAdmin.LinesShown.
    /// </summary>
    public bool OnHandChosen { get; set; }
    public List<HubMenuLine> Lines { get; set; } = [];
}

public sealed class HubMenuLine
{
    /// <summary>The order on the handheld, lowest first (LineNum = Sequence in D365FO).</summary>
    public decimal LineNum { get; set; }
    /// <summary>Module or SubMenu (HSMobileOpsMenuLineType).</summary>
    public string LineType { get; set; } = "Module";
    /// <summary>A HSMobileOpsModule symbol (PO_RECEIVING, ...) for Module lines.</summary>
    public string Module { get; set; } = "";
    public string SubMenuId { get; set; } = "";
    /// <summary>Counting lines: the location a store count starts in.</summary>
    public string CountLocationId { get; set; } = "";
    /// <summary>What the line shows in the portal (D365FO's Opens: the module, or "ID - name" of the sub-menu).</summary>
    public string Label { get; set; } = "";
    /// <summary>Any other field the portal sends, kept as it came.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
}

/// <summary>A module switched off for some or all app versions (HSMobileOpsModuleSwitch). Environment-wide.</summary>
public sealed class ModuleSwitch
{
    public string Module { get; set; } = "";
    public bool Disabled { get; set; }
    /// <summary>Comma-separated app versions it applies to; blank = every version.</summary>
    public string AppVersions { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>A worker's feedback (HSMobileOpsFeedback). Pictures and logs are blobs: feedback/{id}/1.jpg ..., feedback/{id}/logs.txt.</summary>
public sealed class HubFeedback
{
    public string FeedbackId { get; set; } = "";
    /// <summary>Problem, Idea or Question.</summary>
    public string FeedbackType { get; set; } = "Problem";
    public string Screen { get; set; } = "";
    public string Message { get; set; } = "";
    /// <summary>New, InProgress, Done or WontDo.</summary>
    public string Status { get; set; } = "New";
    public string Response { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Company { get; set; } = "";
    public string WarehouseId { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string DeviceModel { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public DateTimeOffset SubmittedUtc { get; set; }
    /// <summary>Picture numbers kept as blobs (1 = the screenshot).</summary>
    public List<int> Pictures { get; set; } = [];
    public bool HasLogs { get; set; }
    public string RespondedBy { get; set; } = "";
}

/// <summary>One worker session on a device (HSMobileOpsSignInLog), sent when it starts and when it ends.</summary>
public sealed class SignInLogEntry
{
    public string SessionId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Company { get; set; } = "";
    public string WarehouseId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public bool SignedInOffline { get; set; }
    public DateTimeOffset SignInUtc { get; set; }
    public DateTimeOffset? SignOutUtc { get; set; }
    public string EndReason { get; set; } = "";
    public double DurationMinutes { get; set; }
}

/// <summary>A device's unsent work (HSMobileOpsDeviceWork). Payloads over ~30K characters are blobs: work/{device}/{key}.</summary>
public sealed class DeviceWorkRow
{
    public string DeviceId { get; set; } = "";
    public string WorkKey { get; set; } = "";
    public string Company { get; set; } = "";
    public string UserName { get; set; } = "";
    public string WarehouseId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Summary { get; set; } = "";
    public int LineCount { get; set; }
    public DateTimeOffset CapturedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public string AppVersion { get; set; } = "";
    public string DeviceModel { get; set; } = "";
    public string Payload { get; set; } = "";
    public string PayloadBlob { get; set; } = "";
    public bool Archived { get; set; }
}

/// <summary>Which device holds a worker's session (one active device per worker; HSMobileOpsLineClaim SESSION rows).</summary>
public sealed class WorkerSession
{
    public string UserName { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public int PendingJobs { get; set; }
    public int PendingCounts { get; set; }
    /// <summary>When this device last reported.</summary>
    public DateTimeOffset ClaimedAtUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
}

/// <summary>A device's last report of how it is doing, for Device health.</summary>
public sealed class DeviceCheckIn
{
    public string DeviceId { get; set; } = "";
    public string Company { get; set; } = "";
    public string Warehouse { get; set; } = "";
    public string UserName { get; set; } = "";
    public DateTimeOffset LastCheckIn { get; set; }
    public int QueuePending { get; set; }
    public int QueueFailed { get; set; }
    public int OldestQueuedSeconds { get; set; }
    public DateTimeOffset? LastSync { get; set; }
    public string AppVersion { get; set; } = "";
    /// <summary>The last item sync the device reported (reportSync): succeeded, full or changes, how many, why not.</summary>
    public bool? LastSyncOk { get; set; }
    public bool LastSyncFull { get; set; }
    public long Items { get; set; }
    public long Barcodes { get; set; }
    public int SyncSeconds { get; set; }
    public string SyncMessage { get; set; } = "";
    public string Scope { get; set; } = "";
    /// <summary>The device's own times per kind of data (HandheldSync.DeviceSyncKind, as JSON), from its check-in.</summary>
    public string SyncKindsJson { get; set; } = "";
}

/// <summary>
/// Every hub table. Partitions: devices "D", setup codes "C", switches "S", feedback "F", check-ins "H"
/// (environment-wide, as in D365FO); menus, sign-in log and worker sessions by company; device work
/// by device. Users: Users.IUserStore (HsmoUsers).
/// </summary>
public sealed record HubStores(
    IRows<HubDevice> Devices,
    IRows<SetupCode> SetupCodes,
    IRows<HubMenu> Menus,
    IRows<ModuleSwitch> Switches,
    FeedbackRows Feedback,
    IRows<SignInLogEntry> SignInLog,
    IRows<DeviceWorkRow> Work,
    IRows<WorkerSession> Sessions,
    IRows<DeviceCheckIn> CheckIns,
    IBlobs Blobs)
{
    public const string DevicePk = "D", CodePk = "C", SwitchPk = "S", FeedbackPk = "F", CheckInPk = "H";

    private static IReadOnlyDictionary<string, string> SignInColumns(SignInLogEntry e) => new Dictionary<string, string> { ["DeviceId"] = e.DeviceId, ["UserName"] = e.UserName };
    private static IReadOnlyDictionary<string, string> WorkColumns(DeviceWorkRow w) => new Dictionary<string, string> { ["UserName"] = w.UserName.ToUpperInvariant(), ["Company"] = w.Company };

    public static HubStores InMemory() => new(new MemoryRows<HubDevice>(), new MemoryRows<SetupCode>(), new MemoryRows<HubMenu>(),
        new MemoryRows<ModuleSwitch>(), new FeedbackRows(new MemoryRows<HubFeedback>(), new MemoryRows<HubFeedback>(), new MemoryRows<FeedbackTally>(), ready: true), new MemoryRows<SignInLogEntry>(SignInColumns),
        new MemoryRows<DeviceWorkRow>(WorkColumns), new MemoryRows<WorkerSession>(), new MemoryRows<DeviceCheckIn>(), new MemoryBlobs());

    public static HubStores OnTables(Azure.Data.Tables.TableServiceClient service, IBlobs blobs) => new(
        new TableRows<HubDevice>(service, "HsmoDevices"),
        new TableRows<SetupCode>(service, "HsmoSetupCodes"),
        new TableRows<HubMenu>(service, "HsmoMenus"),
        new TableRows<ModuleSwitch>(service, "HsmoModuleSwitches"),
        new FeedbackRows(new TableRows<HubFeedback>(service, "HsmoFeedback"),
            new TableRows<HubFeedback>(service, "HsmoFeedbackIndex", f => new Dictionary<string, string> { ["Id"] = f.FeedbackId }),
            new TableRows<FeedbackTally>(service, "HsmoFeedbackTallies")),
        new TableRows<SignInLogEntry>(service, "HsmoSignInLog", SignInColumns),
        new TableRows<DeviceWorkRow>(service, "HsmoDeviceWork", WorkColumns),
        new TableRows<WorkerSession>(service, "HsmoWorkerSessions"),
        new TableRows<DeviceCheckIn>(service, "HsmoDeviceCheckIns"),
        blobs);
}
