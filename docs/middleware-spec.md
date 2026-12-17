# Middleware: what it is and what it does

Status: built and running on dev, 1 Dec 2026. This replaces the 30 Nov design.
API details: `docs/portal-api.md` (portal) and `docs/middleware-v2.md` (the hub's app services).

## In one paragraph
The middleware is one Azure Function App (`azure-token-function/TokenFunction`, .NET 10 isolated, Flex
Consumption) in the customer's own Azure tenant. Handhelds talk **only** to it; it talks to D365FO
for business data and postings and nothing else. It is the master of users, devices, setup codes,
menus, switches, feedback, the sign-in log, device work, worker sessions, device health, bin counts,
the item sync cache, push notifications and clean-up. Supervisors and admins work in its portal
(`/api/portal`). D365FO keeps items, stock, orders, journals, postings and the licence. Its old counting
(control center, store counts, counting journals on the handheld), device health and search
objects were removed on 1 Dec 2026 (their rows exported first).

```
handheld --(device-key signed)--> /api/register, /api/session      device setup and a gateway session
handheld --(session token)------> /api/services/*, /api/data/*      the gateway
                                    |- answered by the middleware: users, sessions, menus, licence,
                                    |  device work, sign-in log, feedback, check-ins, bin counts,
                                    |  item snapshot / pages
                                    '- passed on to D365FO (allow-list) with the caller in CallerJson
browser  --(portal cookie)------> /api/portal, /api/portal-api/*    supervisors and admins
outside system --(Entra token)--> /api/counts/hazard                hazard counts
timers: countSweep (5 min), countAutoPost (hourly), skuBuild (5 min), cleanUp (daily), nonceCleanup (hourly), backupDaily (02:10 UTC)
Azure admin --(function key)----> /api/backup-admin/*                 backups and restore (restore.ps1)
```

## Identity and security
- **Devices.** A device is set up once with a setup code made in the portal (`/api/register`): it
  sends its public key, the middleware keeps it in the device registry (`HsmoDevices`). Every
  `/api/session` request is signed with the device key; the answer is an HMAC-signed session token
  (60 minutes) for the gateway. A device deactivated in the portal is refused (`DEVICE_INACTIVE`)
  and wipes itself after backing up unsent work to `/api/backup`.
- **Workers.** Users (`HsmoUsers`, PBKDF2 like `HSMobileOpsPassword`) sign in through the hub's
  `HSMobileOpsUserSvc/signIn`; a worker session on the device makes the middleware fill
  `CallerJson` (user, flags, warehouses, module rights) on every call it passes on. D365FO reads the
  caller with `HSMobileOpsCaller` and never trusts a caller sent by the device.
- **D365FO.** The middleware signs in to D365FO with app registrations that trust its managed
  identity (federated credential) - no client secret anywhere.
- **Portal.** Its own users (Count supervisor / Portal admin flags; Allow device login gates handhelds; a global admin `admin` whose password hash setup sets as PORTAL_ADMIN_HASH), an HttpOnly SameSite=Strict cookie,
  ends after 30 minutes without use and 12 hours after signing in. A non-admin sees only their own stores' data everywhere; admins get a store filter.
- **Google (push).** The managed identity signs in to Google through workload identity federation
  and acts as the `fcm-sender` service account - no Google key anywhere.
- **Hazard API.** The outside system's Entra app token (RS256, tenant, audience, allowed client IDs).

## Gateway
- Allow-list (`Gateway.Allowed`): only the HSMobileOps services and OData entities the app uses.
- 429 and `Retry-After` pass through; D365FO unreachable is 503 `D365_UNAVAILABLE`; postings get 180 s.
- OData next links are rewritten to the middleware.

## Bin counts
- Counts (`HsmoCounts`) per company and store: type (Blind, Hazard, Wall to wall), bins, bin
  versions (v1 count, v2+ recounts), lines (`HsmoBinLines`), log. Made and released in the portal.
- Handheld (`HSMobileOpsCountBinSvc`): list counts and recounts, open a count, claim a bin, save
  progress, submit a bin or mark it empty. Offline: the count and drafts are kept on the device and
  finished bins wait in an outbox (WorkManager) - a resend is harmless (submission id).
- **Bin lock:** an opened bin is the worker's until they submit it or leave it untouched; others
  are refused (`BIN_LOCKED`). A supervisor releases it in the portal, keeping the worker's lines as
  the bin's count or deleting them; the old handheld is then refused (`BIN_RELEASED`).
- **Review:** all bins counted or empty; recount selected or all; accept a version per bin; overlaps
  with other open counts of the store decided per item. On-hand and unit cost are read from D365FO
  **once per count** when the review opens (batches of 500 stock keys); value and variance value shown.
- **Journal:** the accepted totals into a D365FO counting journal (`HSMobileOpsCountJournalSvc`,
  replace-not-append), then posted on request or by the nightly auto-post.
- **Cycle counts** (user, 1 Dec 2026): made in the portal like the others, plus an *Items* step -
  pick items (search, or paste item numbers) or whole categories (retail category paths from the
  middleware's item copy; a category takes its sub-categories). Only the store's items are offered (a
  store by assortment: its assortment's). The item list is fixed when the count is made, kept in
  `HsmoBinLines` (`~ITEMS` rows; at most 20,000 items). The handheld gets it with the count and
  refuses any other item; the middleware leaves other items' lines out too (logged), so an older app
  can't add them. **A listed item nobody finds goes to the journal as 0** on the item alone (at the
  count's location): D365FO's journal writer spreads it over the item's stock records, leaving
  batches counted on their own to their totals. Shown on the journal page as *Not found: counted as 0*.
  Auto-post on by default, like blind counts.
- **Hazard counts** from an outside system: `POST /api/counts/hazard` makes a Draft count with the
  requested items (same reference = the same count); `GET /api/counts/hazard/{reference}` its state.
- **Hazard queue and webhooks** (1 Dec 2026). A request from an app with a webhook switched on, or
  with more than 1,000 bins and items, is answered `202 queued` with a `requestId`
  (`GET /api/counts/hazard/requests/{requestId}` its state). The body waits in blob storage
  (`hazard/requests/`), the request in `HsmoHazardRequests`; the `hazardQueue` timer (every minute)
  makes the count with the same rules as a direct call, then POSTs `count.created` or `count.failed`
  to the app's webhook (`HsmoHazardWebhooks`, set on the portal's Webhooks page). Each call is signed:
  `X-InventoryHub-Signature: sha256=HMAC-SHA256(secret, "{X-InventoryHub-Timestamp}.{body}")`, plus
  `X-InventoryHub-Event` and `X-InventoryHub-Delivery` (the request ID). No 2xx: tried again after 1, 5,
  15 minutes, 1 and 6 hours, then "Not delivered" (Send again in the portal). The secret is shown once.
- **Hazard requests checked** (17 Dec 2026): a company without Inventory hub users (`UNKNOWN_COMPANY`) or a store not in
  the middleware's warehouse copy (`UNKNOWN_STORE`) is refused, before queueing; a list that can't be read stops nothing.
  The 201 answer, the webhook and the queued request's state carry `binsAdded` and `binsNotAdded` (each bin and why).
- **Hazard request history** (17 Dec 2026): every POST from an allowed app is kept in `HsmoHazardRequests` with its
  body, also the ones answered at once, refused or sent again (`Direct`). Shown on the portal's Hazard requests page;
  clean-up removes them (Hazard count requests, 90 days). Calls refused for their token are not kept. The Hazard API
  setup page has the addresses, schemas, samples and calls for the other system's team.
- **Blind counts are gone** (1 Dec 2026): new counts are Hazard, Wall to wall or Cycle; a hazard count
  is the same count and can also come from another system. Old blind counts finish as before and
  follow Hazard's auto-post switch.

### On-hand at count and the results history (18 Dec 2026)

Counting plan phase 1. When a bin is sent, the middleware reads D365FO on-hand and cost for its lines (one read at a time across
the middleware; the handheld waits 3 s at most, then the read carries on). Lines keep `OnHandAt`; the round keeps `OnHandAt` and
`OnHandAtCount`. The review only reads rounds that are still unread, and marks those as read at review. When all of a count's
journals are posted, table `HsmoCountResults` gets one row per item and location (partition company, row day|store|count|item|
location): first and final quantity, on-hand, unit cost, category, count type, reason, method (AtCount, AtReview, OldMethod). No
worker. Clean-up keeps it `CountResultDays` (400); the first nightly run fills posted counts still in the middleware as OldMethod.

### Saved counts (18 Dec 2026)

A count set up once (store, type, location, bins or none, counters, items and categories) in table HsmoSavedCounts, one row
per saved count, partition = company. Portal: Plan > Saved counts, for anyone who can make counts in the store
(`GET/POST /saved-counts`, `GET/POST /saved-counts/{id}`, `POST .../use`, `.../pause`, `.../delete`).

- Repeat: none (Use now only), weekly (day, time) or monthly (day 1-28, time), in the store's time zone (IANA).
- Timer `savedCounts`, every minute: due rows are claimed (BusyUntil, ETag) before the count is made; the count carries
  SavedCountId and SavedTurn, so a run that stopped is not made twice. Turns missed while down: made once.
- No new count while the last one is a draft or open; the turn is skipped and the row says so.
- Categories are worked out each time; picked items the store no longer has are left out and named. A location or
  counter that is gone: made as a draft, the reason in the row and the count's log. Items or locations not readable
  now: tried again every 15 minutes.
- Deleting a saved count leaves its counts.

## Data sync (portal page; the item copy - the middleware builds the snapshots; D365FO keeps none - 1 Dec 2026)
- **The copy.** The middleware keeps its own copy of the company's items, barcodes, variants and
  units (with conversions) in the `hsmo-sku` container (`Sku/SkuBuilder.cs`). It is read from
  D365FO with `getSkuPage`, **one request at a time** - never in parallel:
  - **full** - every row, the first time, every `SKU_FULL_READ_DAYS` (default 7) and on request;
  - **incremental** - nightly at `SKU_READ_HOUR_UTC` (default 21): only what changed since the last
    read (10 minutes' overlap), plus light key reads (`ITEMKEYS`, `BARCODEKEYS`, 50,000 a request)
    so deleted items and barcodes leave the copy without a full read.
- **Stores by assortment.** The switch stays in D365FO (Warehouse control, *Sync by assortment*;
  off = all items, barcodes, variants, units). `STORES` gives each such store's assortments and
  `ASSORTMENTS` a signature of each assortment's lines; an assortment's lines (`ASSORTITEMS`) are
  read again only when they changed. Stores with the same assortments form a group with one
  snapshot, **cut from the copy in the middleware** - no D365FO work per store. Checked every 30 minutes.
- **Per store.** The portal's *Data sync* page lists each kind of data (items, variants, barcodes, units, categories) with its line count, for the copy and each snapshot, and has **Full read** and **Incremental read** for one
  store or all stores. A store's full read refreshes its item list in D365FO (`SCOPEREFRESH`) and
  re-reads only that store's items.
- **Safe.** A read is kept after every step and carries on after a stop, throttling (429) or a
  restart; a snapshot is published only when complete and the one before stays until then; its
  files stay 6 more hours for handhelds part way through a download. D365FO stays the master, so a
  failed read loses nothing.
- **Handhelds.** `getSkuSnapshot` answers the store's snapshot (`NO_SNAPSHOT` before the first read:
  the handheld pages and the read is asked for). Files are short-lived Blob links. Change pages are
  read **once per company** and shared by every store for 15 minutes; a store by assortment gets its
  items' rows only.
- Timer `skuBuild` every 5 minutes, up to 4 minutes of work (functionTimeout 30 minutes).
- Device check-ins (`heartbeat`) and sync reports (`reportSync`) are kept by the middleware for the
  portal's Device health page.

## Push notifications
- Firebase Cloud Messaging HTTP v1, data messages, high priority: new count released, bins added,
  recount asked, count cancelled - to the handhelds signed in to that store (`HsmoPushTokens`).
- The app starts Firebase with ids the middleware gives (`pushConfig`), so one build serves every
  customer's Firebase project; it registers its token on each app start. A 15-minute check on the
  handheld announces anything a push missed, never twice.

## Clean-up (portal, Admin > Clean-up; daily 21:40 UTC)
Per company, days to keep (0 = for ever): posted and failed postings in D365FO
(`HSMobileOpsMiddlewareSvc/cleanUp`), the sign-in log, feedback with its files, posted and
cancelled counts, and the handhelds' own clean-up settings. Item sync files and pages, push tokens
and replay checks clean themselves.

## Settings (Function App)
| Setting | What |
|---|---|
| TENANT_ID, D365_URLS, APP_REGISTRATIONS | D365FO sign-in (setup.ps1) |
| SESSION_KEY | signs device sessions and (derived) portal cookies; made by setup.ps1 |
| AzureWebJobsStorage | tables and blob containers (hsmo-hub, hsmo-sku) |
| FCM_PROJECT_ID, FCM_WIF_PROVIDER, FCM_SERVICE_ACCOUNT_EMAIL, FCM_ANDROID_APPS, FCM_API_KEY | push (setup.ps1 -Firebase...) |
| HAZARD_API_CLIENTS, HAZARD_API_AUDIENCE | hazard counts (setup.ps1 -Hazard...) |
| SKU_READ_HOUR_UTC, SKU_FULL_READ_DAYS | item reads: nightly hour (default 21) and days between full reads (default 7) |
| PUBLIC_BASE_URL | optional: the address devices use, when not the Function App's own |
| BACKUP_STORAGE | the backup account (account name, blob URL or connection string); empty = the app's own account (setup.ps1 -BackupStorage) |
| BACKUP_KEEP_DAYS | days of nightly backups kept (default 35) |
| APPLICATIONINSIGHTS_CONNECTION_STRING | Application Insights (setup.ps1 makes and sets it; never printed) |

## If the middleware breaks
Status: built, unit-tested and tried on dev (1 Dec 2026): a backup (17 tables, 3,716 rows), a merge
restore, the events in Application Insights, the alerts and the availability test made with the
commands below. Then switched **off on dev** to save cost: `AzureWebJobs.backupDaily.Disabled=true`,
`APPLICATIONINSIGHTS_CONNECTION_STRING` removed, the 6 alert rules and the availability test disabled
(nothing deleted; turn back on with `az monitor scheduled-query update --disabled false`,
`az monitor app-insights web-test update --enabled true`, and the two settings). The dev backup account
`stbkhsmobileopsdevuaen` is made but not used yet: granting the app write access needs Owner.

**What the handhelds do while it is down.** They keep working on what they already hold, and send
later:
- Postings and creations (receipts, transfers, picks, orders) are written to the handheld's own
  queue in the same database transaction as the document, then sent by WorkManager with exponential
  backoff when the network and the middleware answer. Nothing typed is lost; the handheld shows them
  as waiting.
- Bin counts: the count and drafts are on the device; finished bins wait in the bin outbox and are
  sent again (a resend is harmless - submission id).
- Item lookups and scans use the item snapshot already on the device.
- Not possible until it is back: signing in a worker the handheld does not already have a session
  for (users live in the middleware), new device setup, anything read live from D365FO (on-hand,
  prices, order lists), new counts and recounts, push messages.

**What is durable, and where.**
| Data | Where | Protection |
|---|---|---|
| Users, devices, setup codes, menus, switches, feedback, sign-in log, device work, worker sessions, check-ins, push tokens, counts, bin lines, count log (every `Hsmo*` table) | Table Storage in the app's account | nightly backup (tables have no soft delete in Azure) |
| Feedback pictures and logs, large device work (`hsmo-hub`) | Blob, app's account | soft delete + versioning 14 days, and the nightly backup |
| Item sync copy (`hsmo-sku`) | Blob, app's account | soft delete; not backed up - it is a copy of D365FO, rebuilt by a full read |
| Replay checks (`UsedNonces`) | Table | not backed up - an hour's worth, worthless after |
| Items, stock, orders, journals, postings, licence | D365FO | D365FO's own backups; the middleware is never their master |
| `SESSION_KEY` | app setting | not backed up: a new one only makes every handheld ask for a new session and portal users sign in again |

**Backup** (`Backup/Backup.cs`, timer `backupDaily`, 02:10 UTC). Every table whose name starts with
`Hsmo` (new tables are picked up by themselves) and every `hsmo-hub` file, to the `hsmo-backup` container:
`{date}/tables/{Table}.jsonl.gz` (one row per line, every column with its type), `{date}/hub-files.jsonl.gz`
(path, content type, SHA-256), `files/{sha256}` (each file's bytes once, however many days list it) and
`{date}/manifest.json`, written last - a date without it is unfinished and is not offered for restore.
Kept `BACKUP_KEEP_DAYS` (35); the newest finished backup is never removed, however old. The container
is in a second storage account in its own resource group with a delete lock (setup.ps1 `-BackupStorage
Separate`, default; `SeparateGrs` adds a copy in the paired region; `Same` keeps it in the app's account).
The app reaches it with its identity only (Storage Blob Data Contributor; shared keys off).

**Restore** (`restore.ps1`, through `/api/backup-admin` with the function key - not the portal, so it
works when the portal's own users are what broke):
```
./restore.ps1 -Name <function app> -ResourceGroup <rg> -List                      # finished backups
./restore.ps1 -Name <function app> -ResourceGroup <rg> -Run                       # take one now
./restore.ps1 -Name <function app> -ResourceGroup <rg> -Date 2026-12-01 -Table HsmoUsers                 # merge
./restore.ps1 -Name <function app> -ResourceGroup <rg> -Date 2026-12-01 -Table HsmoUsers -Mode replace
./restore.ps1 -Name <function app> -ResourceGroup <rg> -Date 2026-12-01 -HubFiles [-Overwrite]
```
`merge` writes every backed-up row back as it was and leaves rows made since; `replace` makes the
table exactly the backup. Either way the table as it was is saved first to `restores/{time}/{Table}.jsonl.gz`.
Restore one table at a time, and think about pairs: a count lives in `HsmoCounts`, `HsmoCountBins`,
`HsmoBinLines` and `HsmoCountLog`; a user in `HsmoUsers` and `HsmoUserSignIn`. A restored table goes
back to last night: work done since (bins submitted today, devices set up today) is in `replace` lost
from that table, so prefer `merge`. Handhelds resend what is still in their queues.

**Monitoring** (setup.ps1). A workspace-based Application Insights (`<name>`, workspace `<name>-logs`,
30 days, `-LogsDailyCapGb` a day). The code logs known events at Warning (`AlertEvents.cs`; the
alerts match their names, so keep them):
`HSMO_D365_UNREACHABLE` (a D365FO call failed to connect or answered an error), `HSMO_POSTING_FAILED`
(a journal not written or not posted; the postings outbox will use it too), `HSMO_BACKUP_OK`,
`HSMO_BACKUP_FAILED`, `HSMO_RESTORE`. With `-AlertEmail`, alerts mail that address:
| Alert | Rule | Checked |
|---|---|---|
| `<name>-http-5xx` | over 5 in 100 requests answered 5xx (at least 20 requests) | every 5 min, last 15 min |
| `<name>-not-answering` (sev 1) | availability test `<name>-ping` (GET `/api/portal/`) failed: `-AvailabilityTest Basic` (default) 1 region every 15 min, 2 failures; `Full` 3 regions every 5 min, 3 failures | Basic every 15 min, last hour; Full every 5 min, last 15 min |
| `<name>-d365-unreachable` | 3 or more `HSMO_D365_UNREACHABLE` | every 5 min, last 15 min |
| `<name>-postings-failing` | any `HSMO_POSTING_FAILED` | every 15 min, last hour |
| `<name>-backup-failed` | `HSMO_BACKUP_FAILED`, or the `backupDaily` run failed | hourly |
| `<name>-backup-missing` | no `HSMO_BACKUP_OK` in 26 hours | every 6 hours, last 2 days |
Cost: the backup is well under $1 a month; Basic availability test about $3 (Full about $25, billed
per run); 6 alert rules about $5; Application Insights free up to 5 GB a month, then per GB (capped by `-LogsDailyCapGb`). Right
after setup `backup-missing` fires until the first backup: take one with `restore.ps1 -Run`.
A monitoring step that az refuses is reported and skipped (setup carries on); make it in the Azure portal.

**Rebuild from scratch** (the app's resource group or account lost):
1. `./setup.ps1` with the same `-Name`, `-ResourceGroup`, `-D365Urls`, `-AppCount`, `-BackupStorage`
   and `-AlertEmail`. It recreates the account, the Function App, its identity, the trust on the
   existing app registrations (a new identity replaces the old trust), settings, monitoring, and
   deploys the code. The backup account in `<rg>-backup` was not touched (delete lock).
2. `./restore.ps1 -List`, then restore every table, newest date, `-Mode replace`, and `-HubFiles`.
   Users, devices (with their public keys), counts and the rest come back as of that night.
   Handhelds carry on without a new setup **only if the address is the same**: a recreated Flex
   Consumption app can get a new default host name, so give the middleware a custom domain
   (`PUBLIC_BASE_URL`) before go-live; otherwise each handheld needs a new setup code.
3. The item sync rebuilds itself (first `skuBuild` run does a full read); `SESSION_KEY` is new, so
   handhelds take a new session and portal users sign in again.
4. Push (`-Firebase...`) and hazard (`-Hazard...`) settings: pass them again. If the Function App's
   identity changed, re-run the gcloud commands setup.ps1 prints (the Google trust names the identity).
5. Handhelds send what waited in their queues.

## Cost (Flex Consumption)
On demand only, 512 MB instances. The heavy lifting (item files) is served from Blob storage by link,
not through the functions. See the estimate in the 1 Dec 2026 notes for a 2,000-device fleet.

## Rules
- Every X++ object uses the `HSMobileOps` prefix; AOS changes go to the dev VM only, hash-checked.
- Secrets and API keys are pasted by the customer's admin, never handled by tools or scripts on their behalf.
- No forced app updates except the 1 Dec 2026 hard stop (test phase).
- No customer data in logs or screenshots.
