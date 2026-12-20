using HsMobileOps.TokenFunction;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Settings: TENANT_ID, D365_URLS (comma-separated D365FO URLs this service serves),
// APP_REGISTRATIONS (JSON ["client-id", ...], 1-10 - no secrets: each registration trusts this
// Function App's managed identity), AzureWebJobsStorage (the replay check's table),
// SESSION_KEY (base64, 32+ random bytes: signs the gateway's device sessions - setup.ps1 makes it).
var builder = FunctionsApplication.CreateBuilder(args);

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();

// The middleware's own D365FO calls ask for gzip: item pages are JSON that shrinks about 10 times,
// and the wire to D365FO, not D365FO, was most of a full item read (1 Dec 2026).
builder.Services.AddHttpClient("token-service", c => c.Timeout = TimeSpan.FromSeconds(HsMobileOps.TokenFunction.TokenService.LongCallSeconds + 30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
// The gateway waits as long as Azure lets an HTTP call run (230 s): a posting can take minutes.
builder.Services.AddHttpClient("gateway", c => c.Timeout = TimeSpan.FromSeconds(225));

// Lazy: a missing setting answers 503 NOT_CONFIGURED instead of stopping the host.
builder.Services.AddSingleton(sp => new Lazy<TableNonces>(() =>
    new TableNonces(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable))));
// The hub (docs/middleware-v2.md): what the middleware is the master of - devices, setup codes,
// users, menus, switches, feedback, sign-in log, device work, worker sessions, check-ins.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Hub.HubStores>(() => HsMobileOps.TokenFunction.Hub.HubStores.OnTables(
    TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable), HsMobileOps.TokenFunction.Hub.AzureBlobs.FromSettings(Environment.GetEnvironmentVariable))));
// The workers, warehouses, stores and locations are answered from the middleware's own copies (Hub/D365Copies.cs).
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>(() => new HsMobileOps.TokenFunction.Hub.D365Copies(
    new HsMobileOps.TokenFunction.Hub.D365Hub(() => sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value.Blobs)));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Hub.DeviceRegistry>(() => new HsMobileOps.TokenFunction.Hub.DeviceRegistry(
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value, sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value)));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Hub.WorkBook>(() => new HsMobileOps.TokenFunction.Hub.WorkBook(
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value, sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.DeviceRegistry>>().Value)));

builder.Services.AddSingleton(sp => new Lazy<TokenService>(() => new TokenService(
    Config.FromSettings(
        Environment.GetEnvironmentVariable("TENANT_ID"),
        Environment.GetEnvironmentVariable("D365_URLS"),
        Environment.GetEnvironmentVariable("APP_REGISTRATIONS")),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("token-service"),
    sp.GetRequiredService<Lazy<TableNonces>>().Value,
    new ManagedIdentityAssertion(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<TokenService>(),
    registry: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.DeviceRegistry>>().Value,
    work: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.WorkBook>>().Value)));

builder.Services.AddSingleton(sp => new Lazy<SessionTokens>(() => new SessionTokens(Environment.GetEnvironmentVariable("SESSION_KEY"))));
// Hub users: the middleware is their master (v2); the portal and the handhelds sign in with them.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>(() => new HsMobileOps.TokenFunction.Users.UserDirectory(
    new HsMobileOps.TokenFunction.Users.TableUserStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    // PORTAL_ADMIN_HASH: the global admin's password hash ("iterations:salt:hash"), set by setup.ps1 / set-portal-admin.ps1.
    globalAdminHash: Environment.GetEnvironmentVariable("PORTAL_ADMIN_HASH"),
    // Portal MFA (13 Dec 2026): authenticator secrets sealed under a key derived from SESSION_KEY.
    mfaKey: MfaKey(Environment.GetEnvironmentVariable("SESSION_KEY")))));
static byte[]? MfaKey(string? sessionKey)
{
    try
    {
        var key = Convert.FromBase64String(sessionKey ?? "");
        return key.Length >= 32 ? System.Security.Cryptography.HMACSHA256.HashData(key, "hsmo-portal-mfa"u8.ToArray()) : null;
    }
    catch (FormatException) { return null; }
}
// Push to the handhelds (Push/Push.cs): off until FCM_PROJECT_ID + FCM_WIF_PROVIDER + FCM_SERVICE_ACCOUNT_EMAIL
// (keyless) or FCM_SERVICE_ACCOUNT (a key), and FCM_ANDROID_APPS and FCM_API_KEY are set.
builder.Services.AddHttpClient("fcm", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Push.PushService>(() => new HsMobileOps.TokenFunction.Push.PushService(
    new HsMobileOps.TokenFunction.Push.FcmSender(Environment.GetEnvironmentVariable("FCM_SERVICE_ACCOUNT"),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("fcm"), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Push"),
        Environment.GetEnvironmentVariable("FCM_PROJECT_ID"), Environment.GetEnvironmentVariable("FCM_WIF_PROVIDER"),
        Environment.GetEnvironmentVariable("FCM_SERVICE_ACCOUNT_EMAIL")),
    new HsMobileOps.TokenFunction.Push.TablePushTokens(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Push"),
    Environment.GetEnvironmentVariable("FCM_ANDROID_APPS") ?? "", Environment.GetEnvironmentVariable("FCM_API_KEY") ?? "")));
// Bin counts (phase 2): Table Storage in the same account as the replay check.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CountService>(() => new HsMobileOps.TokenFunction.Counting.CountService(
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    new HsMobileOps.TokenFunction.Counting.D365Counting(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Counts"),
    events: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Push.PushService>>().Value)
{
    // Once a count's journals are all posted: its results history rows (counting plan phase 1).
    Posted = async (h, ct) =>
    {
        // The results history, then that day's totals for the Overview (counting plan phases 1 and 3).
        if (await sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountResults>>().Value.RecordAsync(h, ct) > 0 && h.Posted is { } posted)
            await sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountTotals>>().Value.RebuildDayAsync(h.Company, posted.UtcDateTime.ToString("yyyy-MM-dd"), ct);
    },
    // The store's counters, for recounts the count rules send to another counter (part C).
    CountersOf = async (company, store, ct) => (await HsMobileOps.TokenFunction.Counting.Counters.InStoreAsync(
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value, company, store, ct)).Select(u => u.UserId).ToList(),
}));
// Likely causes of count differences (counting plan phase 2, 18 Dec 2026): the outbox and the item copy's unit factors.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CauseFinder>(() => new HsMobileOps.TokenFunction.Counting.CauseFinder(
    async (company, ct) => await sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Postings.Outbox>>().Value.ListAsync(company, ct),
    (resource, company, items, ct) => HsMobileOps.TokenFunction.Counting.CauseFinder.UnitsFromCopyAsync(
        (r, path, request, c) => sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuLookups>().HandleAsync(r, path, request, c), resource, company, items, ct),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Causes"),
    // Phase 4: D365FO's open orders, when its AOS has getOpenOrderLines.
    d365: new HsMobileOps.TokenFunction.Counting.D365Counting(sp.GetRequiredService<Lazy<TokenService>>().Value))));
// Reasons for count differences (counting plan part C4, 20 Dec 2026): Counting/CountReasons.cs.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CountReasons>(() => new HsMobileOps.TokenFunction.Counting.CountReasons(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.ItemReason>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable), HsMobileOps.TokenFunction.Counting.CountReasons.Table),
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value)));
// The results history of posted counts (counting plan phase 1, 18 Dec 2026): Counting/CountResults.cs.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CountResults>(() => new HsMobileOps.TokenFunction.Counting.CountResults(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.ItemResult>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable),
        HsMobileOps.TokenFunction.Counting.CountResults.Table),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("CountResults"),
    sp.GetRequiredService<HsMobileOps.TokenFunction.Counting.SkuItemCatalog>(),
    causes: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CauseFinder>>().Value,
    reasons: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountReasons>>().Value)));
// The Overview's daily totals (counting plan phase 3, 18 Dec 2026): Counting/CountTotals.cs.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CountTotals>(() => new HsMobileOps.TokenFunction.Counting.CountTotals(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.DayTotal>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable), HsMobileOps.TokenFunction.Counting.CountTotals.Table),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountResults>>().Value,
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("CountTotals"))));
// Hazard counts from outside systems: on when HAZARD_API_CLIENTS and HAZARD_API_AUDIENCE are set.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.HazardApi>(() =>
{
    var clients = (Environment.GetEnvironmentVariable("HAZARD_API_CLIENTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var audience = Environment.GetEnvironmentVariable("HAZARD_API_AUDIENCE") ?? "";
    var tenant = Environment.GetEnvironmentVariable("TENANT_ID") ?? "";
    var check = clients.Count > 0 && audience.Length > 0 && tenant.Length > 0
        ? new HsMobileOps.TokenFunction.Counting.EntraTokenCheck(tenant, audience, clients, sp.GetRequiredService<IHttpClientFactory>().CreateClient("entra"))
        : null;
    var tables = TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable);
    var hooks = new HsMobileOps.TokenFunction.Counting.HazardHooks(
        new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.HazardWebhook>(tables, "HsmoHazardWebhooks"),
        new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.HazardRequest>(tables, "HsmoHazardRequests", HsMobileOps.TokenFunction.Counting.HazardHooks.Columns),
        HsMobileOps.TokenFunction.Hub.AzureBlobs.FromSettings(Environment.GetEnvironmentVariable),
        new HsMobileOps.TokenFunction.Counting.HttpWebhookSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("webhooks")));
    return new HsMobileOps.TokenFunction.Counting.HazardApi(sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value, check,
        () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource, hooks, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Hazard"),
        new HsMobileOps.TokenFunction.Counting.HazardPlaces(
            ct => sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value.CompaniesAsync(ct),
            async (company, ct) => (await sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value.WarehousesAsync(company, ct)).Keys.ToList(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Hazard")));
}));
// Clean-up (moved from D365FO): daily, per company; settings in the portal.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Cleanup.CleanupService>(() => new HsMobileOps.TokenFunction.Cleanup.CleanupService(
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value,
    new HsMobileOps.TokenFunction.Cleanup.D365Cleanup(() => sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Cleanup"),
    hazardRequests: new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.HazardRequest>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable),
        "HsmoHazardRequests", HsMobileOps.TokenFunction.Counting.HazardHooks.Columns),
    results: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountResults>>().Value,
    totals: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountTotals>>().Value,
    reasons: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountReasons>>().Value)));
// Suggested counts (counting plan phase 5, 18 Dec 2026): Counting/Suggestions.cs; nightly, off per store until switched on.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.Suggestions>(() => new HsMobileOps.TokenFunction.Counting.Suggestions(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.SuggestedItem>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable), HsMobileOps.TokenFunction.Counting.Suggestions.Table),
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountResults>>().Value,
    new HsMobileOps.TokenFunction.Counting.D365Counting(sp.GetRequiredService<Lazy<TokenService>>().Value),
    () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Suggestions"))));
// Saved counts (user, 18 Dec 2026): used again by hand, every week or every month (Counting/SavedCounts.cs).
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.SavedCounts>(() => new HsMobileOps.TokenFunction.Counting.SavedCounts(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Counting.SavedCount>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable),
        HsMobileOps.TokenFunction.Counting.SavedCounts.Table),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value,
    () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource, sp.GetRequiredService<ILoggerFactory>().CreateLogger("SavedCounts"),
    sp.GetRequiredService<HsMobileOps.TokenFunction.Counting.SkuItemCatalog>(), (company, store, ct) => Hub(sp).ReadLocationsAsync(company, store, ct))));
// The portal (phase 3): its sessions are signed with a key derived from SESSION_KEY, so a device
// session can't be used as a portal cookie, or the other way round.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Portal.PortalApi>(() =>
{
    var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("SESSION_KEY") ?? "");
    var portalKey = key.Length >= 32 ? Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(key, "hsmo-portal-session"u8.ToArray())) : "";
    return new HsMobileOps.TokenFunction.Portal.PortalApi(
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value,
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
        new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
        new SessionTokens(portalKey),
        () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource,
        hub: Hub(sp), sku: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Sku.SkuBuilder>>().Value,
        cleanup: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Cleanup.CleanupService>>().Value,
        push: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Push.PushService>>().Value,
        hazard: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.HazardApi>>().Value,
        catalog: sp.GetRequiredService<HsMobileOps.TokenFunction.Counting.SkuItemCatalog>(),
        inquiry: new HsMobileOps.TokenFunction.Sku.SkuInquiry(sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>()),
        rowFiles: HsMobileOps.TokenFunction.Hub.AzureBlobs.FromSettings(Environment.GetEnvironmentVariable),
        // Purchase orders, transfer orders, adjustments and BOM journals (user, 14 Dec 2026): through the outbox.
        documents: new HsMobileOps.TokenFunction.Portal.Documents(
            sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Postings.Outbox>>().Value,
            new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
            sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value,
            () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource,
            sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuLookups>()),
        saved: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.SavedCounts>>().Value,
        causes: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CauseFinder>>().Value,
        totals: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountTotals>>().Value,
        reasons: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountReasons>>().Value,
        suggestions: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.Suggestions>>().Value);
}));
// The item sync (phase 4a; the middleware builds the snapshots, 1 Dec 2026): files in the hsmo-sku container.
builder.Services.AddSingleton(sp => new HsMobileOps.TokenFunction.Sku.SkuStore(HsMobileOps.TokenFunction.Sku.AzureSkuFiles.FromSettings(Environment.GetEnvironmentVariable)));
// Cycle counts: a store's items and categories from that copy (Counting/ItemCatalog.cs).
builder.Services.AddSingleton(sp => new HsMobileOps.TokenFunction.Counting.SkuItemCatalog(sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>()));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Sku.SkuCache>(() => new HsMobileOps.TokenFunction.Sku.SkuCache(
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("ItemSync"))));
// Phase 2: the item, barcode, unit, order-item, warehouse, vendor and return-reason lookups from the copies (Sku/SkuLookups.cs).
builder.Services.AddSingleton(sp => new HsMobileOps.TokenFunction.Sku.SkuLookups(
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Lookups")));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Sku.SkuBuilder>(() => new HsMobileOps.TokenFunction.Sku.SkuBuilder(
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("ItemRead"),
    options: HsMobileOps.TokenFunction.Sku.SkuBuildOptions.FromSettings(Environment.GetEnvironmentVariable),
    lookups: sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuLookups>())));
// The daily backup (Backup/Backup.cs): BACKUP_STORAGE (empty = this account), BACKUP_KEEP_DAYS (default 35).
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Backup.BackupService>(() => new HsMobileOps.TokenFunction.Backup.BackupService(
    new HsMobileOps.TokenFunction.Backup.AzureBackupTables(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    HsMobileOps.TokenFunction.Backup.AzureBackupFiles.Own(Environment.GetEnvironmentVariable, HsMobileOps.TokenFunction.Hub.AzureBlobs.ContainerName),
    HsMobileOps.TokenFunction.Backup.AzureBackupFiles.BackupFromSettings(Environment.GetEnvironmentVariable),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Backup"),
    int.TryParse(Environment.GetEnvironmentVariable("BACKUP_KEEP_DAYS"), out var keep) ? keep : 35)));
// Plan steps 5-6: postings and order creations through the middleware's outbox (Postings/Outbox.cs).
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Postings.Outbox>(() => new HsMobileOps.TokenFunction.Postings.Outbox(
    new HsMobileOps.TokenFunction.Hub.TableRows<HsMobileOps.TokenFunction.Postings.Posting>(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable),
        "HsmoPostings", HsMobileOps.TokenFunction.Postings.Posting.Columns),
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Outbox"),
    sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Orders.OrderCopy>>().Value)));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Postings.Callback>(() => new HsMobileOps.TokenFunction.Postings.Callback(
    HsMobileOps.TokenFunction.Hub.AzureBlobs.FromSettings(Environment.GetEnvironmentVariable),
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("PostingReports"))));
// Plan step 3: the open-order answers kept in the middleware (Orders/OrderCopy.cs).
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Orders.OrderCopy>(() => new HsMobileOps.TokenFunction.Orders.OrderCopy(
    HsMobileOps.TokenFunction.Hub.AzureBlobs.FromSettings(Environment.GetEnvironmentVariable),
    new HsMobileOps.TokenFunction.Sku.D365Sku(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Orders"))));
builder.Services.AddSingleton(sp => new Lazy<Gateway>(() => new Gateway(
    sp.GetRequiredService<Lazy<TokenService>>().Value,
    sp.GetRequiredService<Lazy<SessionTokens>>().Value,
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("gateway"),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<Gateway>(),
    countBins: new HsMobileOps.TokenFunction.Counting.CountBinApi(sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value,
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Push.PushService>>().Value,
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value),
    app: AppApi(sp),
    sku: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Sku.SkuCache>>().Value,
    lookups: sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuLookups>(),
    orders: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Orders.OrderCopy>>().Value,
    outbox: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Postings.Outbox>>().Value)));

// Power Apps counting (Dataverse/DataverseSync.cs): off until DATAVERSE_URL is set.
builder.Services.AddHttpClient("dataverse", c => c.Timeout = TimeSpan.FromMinutes(3));
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Dataverse.DataverseSync?>(() =>
{
    if (HsMobileOps.TokenFunction.Dataverse.DataverseClient.EnvironmentFrom(Environment.GetEnvironmentVariable("DATAVERSE_URL")) is not { } url) return null;
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Dataverse");
    var dataverse = new HsMobileOps.TokenFunction.Dataverse.DataverseClient(url, HsMobileOps.TokenFunction.Dataverse.DataverseClient.Identity(),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("dataverse"));
    var copies = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value as HsMobileOps.TokenFunction.Hub.D365Copies;
    return new HsMobileOps.TokenFunction.Dataverse.DataverseSync(
        new HsMobileOps.TokenFunction.Dataverse.DataverseUp(dataverse, sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value, log),
        new HsMobileOps.TokenFunction.Dataverse.DataverseDown(dataverse, url.Host, sp.GetRequiredService<HsMobileOps.TokenFunction.Sku.SkuStore>(),
            new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
            async (company, ct) => copies is null ? null : await copies.KeptLocationsAsync(company, ct), log),
        sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value, log);
}));

builder.Build().Run();

static HsMobileOps.TokenFunction.Portal.HubAdmin Hub(IServiceProvider sp)
{
    var stores = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value;
    var users = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value;
    var registry = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.DeviceRegistry>>().Value;
    var d365 = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value;
    // PUBLIC_BASE_URL (optional): the address devices reach this middleware at, when not the Function App's own (a custom domain).
    return new HsMobileOps.TokenFunction.Portal.HubAdmin(stores, users, registry, d365,
        () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource, () => Environment.GetEnvironmentVariable("PUBLIC_BASE_URL"));
}

static HsMobileOps.TokenFunction.Hub.AppApi AppApi(IServiceProvider sp)
{
    var stores = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.HubStores>>().Value;
    var registry = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.DeviceRegistry>>().Value;
    var d365 = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.ID365Hub>>().Value;
    var hubUsers = sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>>().Value;
    return new HsMobileOps.TokenFunction.Hub.AppApi(
        new HsMobileOps.TokenFunction.Hub.AppUserServices(hubUsers, registry, d365, stores),
        new HsMobileOps.TokenFunction.Hub.AppDeviceServices(stores, registry, d365, sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Hub.WorkBook>>().Value,
            cleanup: sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Cleanup.CleanupService>>().Value, users: hubUsers));
}
