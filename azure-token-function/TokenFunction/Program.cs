using HsMobileOps.TokenFunction;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Settings: TENANT_ID, D365_URLS (comma-separated D365FO URLs this service serves),
// APP_REGISTRATIONS (JSON ["client-id", ...], 1-10 - no secrets: each registration trusts this
// Function App's managed identity), AzureWebJobsStorage (the replay check's table),
// SESSION_KEY (base64, 32+ random bytes: signs the gateway's device sessions - setup.ps1 makes it),
// PUSH_KEY (what D365FO sends with its user pushes - setup.ps1 makes it and prints it once).
var builder = FunctionsApplication.CreateBuilder(args);

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();

builder.Services.AddHttpClient("token-service", c => c.Timeout = TimeSpan.FromSeconds(60));
// The gateway waits as long as Azure lets an HTTP call run (230 s): a posting can take minutes.
builder.Services.AddHttpClient("gateway", c => c.Timeout = TimeSpan.FromSeconds(225));

// Lazy: a missing setting answers 503 NOT_CONFIGURED instead of stopping the host.
builder.Services.AddSingleton(sp => new Lazy<TableNonces>(() =>
    new TableNonces(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable))));
builder.Services.AddSingleton(sp => new Lazy<TokenService>(() => new TokenService(
    Config.FromSettings(
        Environment.GetEnvironmentVariable("TENANT_ID"),
        Environment.GetEnvironmentVariable("D365_URLS"),
        Environment.GetEnvironmentVariable("APP_REGISTRATIONS")),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("token-service"),
    sp.GetRequiredService<Lazy<TableNonces>>().Value,
    new ManagedIdentityAssertion(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<TokenService>())));

builder.Services.AddSingleton(sp => new Lazy<SessionTokens>(() => new SessionTokens(Environment.GetEnvironmentVariable("SESSION_KEY"))));
// Hub users pushed by D365FO (phase 2b), for portal sign-in.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Users.UserDirectory>(() => new HsMobileOps.TokenFunction.Users.UserDirectory(
    new HsMobileOps.TokenFunction.Users.TableUserStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)))));
// Bin counts (phase 2): Table Storage in the same account as the replay check.
builder.Services.AddSingleton(sp => new Lazy<HsMobileOps.TokenFunction.Counting.CountService>(() => new HsMobileOps.TokenFunction.Counting.CountService(
    new HsMobileOps.TokenFunction.Counting.TableCountStore(TableNonces.ServiceFromSettings(Environment.GetEnvironmentVariable)),
    new HsMobileOps.TokenFunction.Counting.D365Counting(sp.GetRequiredService<Lazy<TokenService>>().Value),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Counts"))));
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
        () => sp.GetRequiredService<Lazy<TokenService>>().Value.DefaultResource);
}));
builder.Services.AddSingleton(sp => new Lazy<Gateway>(() => new Gateway(
    sp.GetRequiredService<Lazy<TokenService>>().Value,
    sp.GetRequiredService<Lazy<SessionTokens>>().Value,
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("gateway"),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<Gateway>(),
    countBins: new HsMobileOps.TokenFunction.Counting.CountBinApi(sp.GetRequiredService<Lazy<HsMobileOps.TokenFunction.Counting.CountService>>().Value))));

builder.Build().Run();
