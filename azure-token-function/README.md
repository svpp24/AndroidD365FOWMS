# Middleware — runs in the customer's Azure tenant

C# (.NET 10, isolated worker) Azure Function on the **Flex Consumption** plan. `TokenFunction/`
is the app, `TokenFunction.Tests/` its tests. The contracts are in
[../docs/middleware-v2.md](../docs/middleware-v2.md); the portal's API in
[../docs/portal-api.md](../docs/portal-api.md).

The middleware is the master of everything except business data, postings and the licence:
Hub users, devices, setup codes, menus, module switches, feedback, the sign-in log, device work
and worker sessions. Handhelds set up with a **device setup code** never hold a D365FO token or
a client secret: they get a middleware session and every call goes through the gateway, which
passes on only the D365FO services the app needs, each with the caller the middleware vouches
for (`CallerJson`).

| Endpoint | Caller | What it does |
|---|---|---|
| `POST /api/register` | a new handheld | Checks the device's signature and the setup code (its hash) in the middleware's registry, and the licence's device limit. Stores the device and its public key. |
| `POST /api/session` | a set-up handheld | Checks the clock (±5 min), the request signature against the key the middleware holds, that the device is active and the licence valid, and replay. Answers with a 1-hour middleware session. |
| `POST /api/backup` | a deactivated handheld | Its signed, last copy of unsent work, kept in the hub's device work. |
| `/api/services/*`, `/api/data/*` | a handheld with a session | The gateway (`Gateway.cs`): the hub answers its own services; the allowed D365FO services and OData entities are passed on with the app registration's token. |
| `/api/portal/*`, `/api/portal-api/*` | the portal | The admin and count portal and its API. |
| `/api/backup-admin/*` | the Azure admin (`restore.ps1`, function key) | Lists the nightly backups, takes one, restores one table or the hub files (`Backup/BackupAdmin.cs`). |
| timers | | `nonceCleanup` (hourly), `countSweep` (5 min), `countAutoPost` (hourly), `backupDaily` (02:10 UTC). |

**Anonymous** (except `backup-admin`, which needs the function key). Devices have nothing secret to send:

- register needs a valid one-off setup code;
- session needs a request signed with the key the middleware holds for an active device;
- the gateway needs a valid session.

**App registrations, no secrets.** 1–10 app registrations, listed by client ID. Each trusts
the Function App's managed identity (a federated credential): the function gets its identity's
token for `api://AzureADTokenExchange` and gives it to Entra ID instead of a client secret. The
D365FO token that comes back belongs to the app registration, so D365FO accepts it through
*Microsoft Entra applications* exactly as before. Nothing to store, leak or renew.

The gateway forwards each device's calls with one registration, picked by a hash of its device
ID, which spreads D365FO's per-registration limits. If Entra ID throttles one, the next is used. App tokens are
cached until 5 minutes before they expire, so Entra ID sees about one request per registration
per hour.

## Set up (customer's Azure admin)

You need the Azure CLI, signed in (`az login`) to the customer's tenant, with rights to create
resources and app registrations. Then run:

```powershell
./setup.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu `
    -Location westeurope -D365Urls https://contoso.operations.dynamics.com -AppCount 3
```

The script creates:

- a resource group;
- a storage account;
- a .NET 10 isolated Function App on Flex Consumption, with a system-assigned managed identity;
- the app registrations, each trusting that identity (no client secrets).

It then deploys `token-function.zip` (from `publish.ps1`; built on the spot when missing). At the end it prints the middleware URL and the client IDs.

Then:

1. In D365FO, **System administration › Setup › Microsoft Entra applications.** Add each client
   ID with the user the handhelds' integration uses.
2. In the portal (`<url>/api/portal`), **Setup codes › New setup code.** Handhelds scan the QR code.

Re-running the script is safe. `-AppCount 5` adds registrations. If the Function App is ever
recreated (a new identity), re-run the script: it replaces the trust. `-RemoveSecrets` deletes
client secrets made by an older version of this script.

| Setting | Value |
|---|---|
| `TENANT_ID` | The customer's tenant. |
| `D365_URLS` | Comma-separated list of the D365FO environments this middleware serves. A request for any other URL is refused. |
| `SESSION_KEY` | Base64, 32+ random bytes: signs device sessions (and, derived, portal cookies). `setup.ps1` makes it once. |
| `APP_REGISTRATIONS` | `["client-id", ...]` - not secret. (`[{"id","secret"}]` from an older setup still works.) |
| `AzureWebJobsStorage` | Set by Azure. Holds the `UsedNonces` table that the replay check uses. A connection string, or the storage reached with the identity (`AzureWebJobsStorage__accountName`) - then the identity needs *Storage Table Data Contributor* and *Storage Blob Data Contributor* on the account. The hub's tables (`Hsmo*`) and its blob container `hsmo-hub` (feedback pictures and logs, large device work) live there too. |
| `PUBLIC_BASE_URL` | Optional. The address devices reach this middleware at, when it is not the Function App's own (a custom domain). Goes into the setup QR codes the portal makes. |
| `DATAVERSE_URL` | Optional. The Power Apps environment (`https://contoso.crm4.dynamics.com`) whose Inventory hub tables this middleware keeps in step for counting (`TokenFunction/Dataverse`). Not set: the sync is off. Signs in with the Function App's system-assigned identity, which must be an application user there with rights to those tables. No secret. |

## Staying inside the free grant

Flex Consumption gives each subscription 100,000 GB-s and 250,000 executions a month free
(on-demand). A session request takes about 0.2 s on a 512 MB instance, about 0.1 GB-s; a handheld
asks about once an hour. Gateway calls come on top of that: each is one execution, mostly
waiting on D365FO.

- **Always ready: 0.** Always-ready instances are billed from the first second; the free grant
  is for on-demand only. The first request after a quiet spell takes a few seconds longer (cold
  start); the app retries, so a worker doesn't notice.
- **Instance memory: 512 MB.** Halves the GB-s of the 2048 MB default.
- **Maximum instances: low** (setup.ps1: 10). Caps the bill if something floods the endpoints.
- **Application Insights:** the first 5 GB a month of logs are free; set a daily cap (e.g.
  0.1 GB) under *Usage and estimated costs*.
- **Storage account:** not free, but a few cents a month (Standard LRS, a small table).

## Build and test

Needs the .NET 10 SDK.

```powershell
dotnet test TokenFunction.Tests
./publish.ps1        # tests, then token-function.zip
```

The tests use fake Entra ID and D365FO. The device keys are made exactly as Android's Keystore
makes them: EC P-256, SHA256withECDSA, DER signature.
