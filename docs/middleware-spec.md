# Middleware: what it is and what it does

Status: built and running on dev, 1 Dec 2026. This replaces the 30 Nov design.
API details: `docs/portal-api.md` (portal) and `docs/middleware-v2.md` (the hub's app services).

## In one paragraph
The middleware is one Azure Function App (`azure-token-function/TokenFunction`, .NET 10 isolated, Flex
Consumption) in the customer's own Azure tenant. Handhelds talk **only** to it; it talks to D365FO
for business data and postings and nothing else. It is the master of users, devices, setup codes,
menus, switches, feedback, the sign-in log, device work, worker sessions, device health, bin counts,
the item sync cache, push notifications and clean-up. Supervisors and admins work in its portal
(`/api/portal`). D365FO keeps items, stock, orders, journals, postings and the licence.

```
handheld --(device-key signed)--> /api/register, /api/session      device setup and a gateway session
handheld --(session token)------> /api/services/*, /api/data/*      the gateway
                                    |- answered by the middleware: users, sessions, menus, licence,
                                    |  device work, sign-in log, feedback, check-ins, bin counts,
                                    |  item snapshot / pages
                                    '- passed on to D365FO (allow-list) with the caller in CallerJson
browser  --(portal cookie)------> /api/portal, /api/portal-api/*    supervisors and admins
outside system --(Entra token)--> /api/counts/hazard                hazard counts
timers: countSweep (5 min), countAutoPost (hourly), skuUpkeep (hourly), cleanUp (daily), nonceCleanup (hourly)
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

## Item sync cache
- `getSkuSnapshot`, `getSkuSnapshotPart` and `getSkuPage` are answered by the middleware: the
  snapshot list is asked of D365FO at most every 15 minutes per item scope; each snapshot file is
  copied from D365FO once (checked against its SHA-256) into the `hsmo-sku` container and handed
  out as a short-lived link; change pages are cached 15 minutes and shared (asked since the start of
  the UTC day). The hourly upkeep copies a new build before handhelds ask.
- Device check-ins (`heartbeat`) and sync reports (`reportSync`) are kept by the middleware for the
  portal's Device health and Item sync pages.

## Push notifications
- Firebase Cloud Messaging HTTP v1, data messages, high priority: new count released, bins added,
  recount asked, count cancelled - to the handhelds signed in to that store (`HsmoPushTokens`).
- The app starts Firebase with ids the middleware gives (`pushConfig`), so one build serves every
  customer's Firebase project; it registers its token on each app start. A 15-minute check on the
  handheld announces anything a push missed, never twice.

## Clean-up (portal, Admin > Clean-up; daily 21:40 UTC)
Per company, days to keep (0 = for ever): posted and failed postings and stock count lines in D365FO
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
| PUBLIC_BASE_URL | optional: the address devices use, when not the Function App's own |

## Cost (Flex Consumption)
On demand only, 512 MB instances. The heavy lifting (item files) is served from Blob storage by link,
not through the functions. See the estimate in the 1 Dec 2026 notes for a 2,000-device fleet.

## Rules
- Every X++ object uses the `HSMobileOps` prefix; AOS changes go to the dev VM only, hash-checked.
- Secrets and API keys are pasted by the customer's admin, never handled by tools or scripts on their behalf.
- No forced app updates except the 1 Dec 2026 hard stop (test phase).
- No customer data in logs or screenshots.
