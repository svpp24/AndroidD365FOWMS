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
timers: countSweep (5 min), countAutoPost (hourly), skuBuild (5 min), cleanUp (daily), nonceCleanup (hourly)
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
- **Portal.** Its own users (PortalAccess / PortalAdmin flags), an HttpOnly SameSite=Strict cookie,
  8 hours sliding. A non-admin sees only their own stores' data everywhere; admins get a store filter.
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
- **Hazard counts** from an outside system: `POST /api/counts/hazard` makes a Draft count with the
  requested items (same reference = the same count); `GET /api/counts/hazard/{reference}` its state.

## Item sync (the middleware builds the snapshots; D365FO keeps none - 1 Dec 2026)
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
- **Per store.** The portal's *Item sync* page has **Full read** and **Incremental read** for one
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

## Cost (Flex Consumption)
On demand only, 512 MB instances. The heavy lifting (item files) is served from Blob storage by link,
not through the functions. See the estimate in the 1 Dec 2026 notes for a 2,000-device fleet.

## Rules
- Every X++ object uses the `HSMobileOps` prefix; AOS changes go to the dev VM only, hash-checked.
- Secrets and API keys are pasted by the customer's admin, never handled by tools or scripts on their behalf.
- No forced app updates except the 1 Dec 2026 hard stop (test phase).
- No customer data in logs or screenshots.
