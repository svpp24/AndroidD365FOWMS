# Middleware v2: the middleware is the master, D365FO only for data and postings

Decided by the user on 30 Nov 2026. The plan is in `C:\Users\Pradeep\.claude\plans\nested-splashing-fern.md`, under "Architecture change". This document holds the contracts the parallel work builds against.

**1 Dec 2026: hard stop, no compatibility paths.** The app is in testing, so old app versions simply stop working. The middleware is the master of everything except business data, postings and the licence. D365FO's tables for Hub users, devices, setup codes, menus, switches, feedback, the sign-in log and device work are deleted. The one-time import from D365FO has run; the import code (`/admin/import`, `exportTable` calls) is gone, and so are `/api/token` and `/api/sync/users`.

## Who owns what

| Thing | Master | Notes |
|---|---|---|
| Items, barcodes, variants, on-hand, orders, transfers, counting journals | D365FO | Data. The middleware reads it, and caches item sync (Phase 4a). |
| Postings: receipts, shipments, orders, returns, counting journals, the post queue | D365FO | The middleware passes postings through. |
| Licence: licence file, expiry, device limit | D365FO | The middleware asks `licenceStatus` and caches it for 5 minutes. |
| Hub users: PIN hash, flags, warehouses, menu access, lockout | **Middleware** | Edited in the portal. D365FO learns who a call is for only from `CallerJson` (section 2a). |
| Devices and device keys | **Middleware** | `/api/register` and `/api/session` use the middleware registry. There is no `/api/token`: a device never holds a D365FO token. |
| Device setup codes | **Middleware** | The code is never stored, only its hash. |
| Menus (`HSMobileOpsMenu`, `MenuLine`) and module switches | **Middleware** | |
| Feedback (with pictures and logs), sign-in log, device work backups, worker sessions, sync health | **Middleware** | |
| Bin counts, count setup | **Middleware** | Already built. |

The following are **scrapped**:
- Freeze wall-to-wall (the posting freeze).
- Dual counting.

**Old app versions** are not supported (1 Dec 2026): no compatibility paths in the middleware.

## 1. D365FO side (X++, model HSMobileOps)

**Remove:**
- Freeze wall-to-wall:
  - `HSMobileOpsWarehouseFreeze`, `HSMobileOpsCountWallToWall` and its batch and action, and the freeze form controls on Count warehouse;
  - the freeze checks in the `JournalCheckPost` / `FormletterJournalPost` / `InventTransferUpd` extensions;
  - `getFreezeStatus` and `completeLocation` freeze logic, plus `HSMobileOpsCountTask` if it is only used for freeze.
- Dual counting:
  - `HSMobileOpsCountDualEngine`, `HSMobileOpsCountAttempt`, the dual tolerance and group tables and forms;
  - the dual fields and extensions on `InventCountGroup`, `InventJournalTable` and `InventJournalTrans`;
  - the dual check in `JournalCheckPost`.
- Compile clean afterwards.

**Add to `HSMobileOpsMiddlewareSetup`:**
- `MiddlewareMode` (NoYes). When it is on, `HSMobileOpsUserService.signIn` refuses every sign-in with ErrorCode `UPDATE_REQUIRED` and Message "Update Inventory hub to keep using it. Ask your administrator for the new version."

**New service `HSMobileOpsMiddlewareSvc`** (integration role only):
- `licenceStatus({DataAreaId})` returns `{Success, Valid (bool), ExpiresUtc, MaxDevices (int), Customer, Message, ErrorCode}`. It uses the same checks the sign-in licence hook uses.
- `exportTable(...)`: was used by the one-time import, which has run. The middleware no longer calls it.
- Every request contract of the services the gateway forwards (section 2a) gets a `CallerJson` (str) data member. The X++ trusts only it for who the caller is and what they may do; `UserName` / `UserId` in the request are not trusted.
- (Historical) `exportTable({Table, AfterRecId (int64), PageSize})` returned `{Success, RowsJson, NextRecId, HasMore}`.
  - Only these tables are allowed: HSMobileOpsUser, HSMobileOpsUserWarehouse, HSMobileOpsUserModulePermission, HSMobileOpsMenu, HSMobileOpsMenuLine, HSMobileOpsModuleSwitch, HSMobileOpsDevice, HSMobileOpsDeviceSetupCode, HSMobileOpsFeedback, HSMobileOpsFeedbackPicture, HSMobileOpsSignInLog, HSMobileOpsDeviceWork, plus the worker-session table the session service uses.
  - Each row is an object with every table field by its AOT name, plus `RecId` and `DataAreaId`.
  - Containers and blobs are base64; utcdatetime is ISO; enums are symbol names.
  - Read across companies (crossCompany) where the table is per company.

- `postQueue({DataAreaId, State:"Failed"|"Waiting"|"All", Top})` returns `{Success, RowsJson:[{Id, Kind, Reference, WarehouseId, UserName, DeviceId, QueuedUtc, Error, State}]}`. `retryPosting({DataAreaId, Id})` and `cancelPosting({DataAreaId, Id})` reuse the Post queue form's own retry/cancel logic.

The admin forms and tables are deleted later, in a separate step, after the import is checked and the user confirms. Not part of this work.

## 2. Middleware: device registry and the app's non-data calls

The middleware answers these itself, **with the exact paths and JSON shapes the app uses today**. The source of truth for the shapes is the app's DTOs in `app/src/main/java/com/d365fo/mobileops/data/remote/dto/`. Port the behaviour from the X++ classes named below.

| Path `HSMobileOpsServiceGroup/...` | Port from (X++) |
|---|---|
| `HSMobileOpsUserSvc/signIn`, `changePassword`, `setModulePermission`, `getWorkerDirectory` | HSMobileOpsUserService, HSMobileOpsPassword. Lockout is 5 attempts and 15 minutes. The licence check uses D365FO `licenceStatus` plus the middleware's device count. |
| `HSMobileOpsSessionSvc/*` | the session service: one active device per worker |
| `HSMobileOpsMenuSvc/getMenu` | the menu service |
| `HSMobileOpsUserWarehouseSvc/getUserWarehouses` | the warehouse service. Warehouse names come from D365FO data, cached daily. |
| `HSMobileOpsLicenseSvc/getLicense`, `registerDevice` | the licence service, using `licenceStatus` and the middleware device registry |
| `HSMobileOpsDeviceWorkSvc/syncWork`, `listWork`, `getAppControl` | the device work and app-control services. Module switches come from the middleware. |
| `HSMobileOpsSignInLogSvc/logSession` | the sign-in log |
| `HSMobileOpsFeedbackSvc/submitFeedback`, `updateFeedback`, `listMyFeedback` | the feedback service. Pictures go in Blob storage. |
| `HSMobileOpsOrderCreateSvc/getModulePermissions` | the order service's getModulePermissions: `{Success, ErrorCode, Message, Permissions:[{Module, IsAllowed}], ...}` (the whole OrderServiceResponse shape) from the hub user's menu access. `USER_NOT_FOUND` for an unknown user. |

**Device registry:**
- `/api/register` checks the setup code hash in the middleware, the licence room (`licenceStatus.MaxDevices` against the active devices in the middleware), and the code's uses. It then stores the device with its public key.
- `/api/session` checks the device in the middleware registry.
- A deactivated device gets `DEVICE_INACTIVE`, as today.

## 2a. The gateway: allow-list and CallerJson

**Allow-list** (`Gateway.Allowed`). A service path is `HSMobileOpsServiceGroup/{Service}/{operation}`, letters and digits only. The gateway takes:
- the hub's own operations (the table above, `AppApi.Operations`) and bin counts (`HSMobileOpsCountBinSvc`, `CountBinApi`), answered by the middleware;
- every operation of these D365FO services, passed on: `HSMobileOpsCountControlSvc`, `HSMobileOpsCountStageSvc`, `HSMobileOpsCountSupervisorSvc`, `HSMobileOpsCountTaskSvc`, `HSMobileOpsCountingSvc`, `HSMobileOpsDmfSvc`, `HSMobileOpsInquirySvc`, `HSMobileOpsItemSvc`, `HSMobileOpsOrderCreateSvc`, `HSMobileOpsPostingSvc`, `HSMobileOpsPriceCheckSvc`, `HSMobileOpsPurchListSvc`, `HSMobileOpsReceivingSvc`, `HSMobileOpsSearchSvc`, `HSMobileOpsSkuPageSvc`, `HSMobileOpsTransferListSvc`, `HSMobileOpsTransferSvc`, `HSMobileOpsUnitSvc`;
- these single operations, passed on: `HSMobileOpsCountRequestSvc/listCounts`, `listCategories`, `getCountItems`, `getCountResults`, `createCount`, and `HSMobileOpsLicenseSvc/getLicense` (answered by the hub in practice).

Anything else answers `404 NOT_ALLOWED`. In particular `HSMobileOpsMiddlewareSvc`, `HSMobileOpsCountJournalSvc`, `HSMobileOpsDeviceSetupSvc` and the hazard operations (`createHazardCount`, `cancelHazardCount`, `getHazardCountStatus`) are never reachable from a device. The OData entities are a separate list (`Gateway.Entities`).

**CallerJson.** Every service call the gateway passes on to D365FO must be `{"_request": {...}}` (otherwise `400 INVALID_REQUEST`). The gateway sets `_request.CallerJson` to a JSON **string**, always overwriting whatever the device sent (any spelling of the name is dropped first):

```json
{"UserId":"002","DisplayName":"Sara Ahmed","Active":true,"IsSupervisor":false,"CycleCountSupervisor":false,
 "ExternalCounter":false,"CounterTeam":"","DefaultWarehouse":"S0104","Warehouses":["S0104","S0117"],
 "Modules":[{"Module":"PO_CREATE","Allowed":false}],"MaxOverPercent":5,"MaxOverQty":0,"DeviceId":"<session device>"}
```

- The user is the request's `UserName`, else `UserId`, else `WorkerId` (the first that is not blank), in its `DataAreaId`. The app sends `UserName` to CountControl, CountRequest, CountStage, OrderCreate and Posting (`post*`); `UserId` to CountSupervisor, CountTask and Counting (`listOpenJournals`, `importCounts`). Inquiry, Item, PriceCheck, PurchList, Receiving, Search, SkuPage, Transfer, TransferList, Unit, Dmf, Posting's queue calls and Counting's `exportOpenJournals` carry no user.
- The fields come from the middleware's hub user. `DefaultWarehouse` is the marked one, or the only one; `Warehouses` sorted. `Active` is the hub user's (a deactivated user gets `false`). `DeviceId` is always the gateway session's device.
- The caller is filled in only when **this device** holds that user's live worker session (`HSMobileOpsSessionSvc` start/check, `stores.Sessions`, same company, same device, not expired, not ended). Otherwise - no session, an ended or expired one, the worker now signed in on another device, another company, an unknown user - it is the empty caller `{"UserId":"","Active":false,"DeviceId":"<session device>"}`, which D365FO refuses as "not signed in" wherever it needs a worker.
- A call that names no user at all (item lookups and the like) is not blocked: it gets the empty caller with the DeviceId.

**Storage:** Table Storage (one table per kind, partitioned by company) and Blob storage (feedback pictures and logs, device work payloads over 32 KB).

## 3. Portal API additions (`/api/portal-api`, cookie session, `?company=`)

All of these are **admin only**, except the two Feedback calls marked (any portal user). Errors use the same shape as `docs/portal-api.md`.

**Devices**
- `GET /admin/devices` returns `[{deviceId, name, brand, model, platform, appVersion, lastUser, lastWarehouse, lastSignIn, firstSeen, active, keyRegistered, setUpWith, waitingWork}]`.
- `GET /admin/devices/{id}` returns `{device, signIns:[{at,user,warehouse,appVersion}]}`.
- `POST /admin/devices/{id}/rename {name}`.
- `POST /admin/devices/{id}/active {active}`. Deactivating frees a licence slot.
- `GET /admin/licence` returns `{valid, expiresUtc, maxDevices, activeDevices, customer, message}`.

**Setup codes**
- `GET /admin/setup-codes` returns `[{id, label, company, expiresUtc, maxUses, uses, lastDeviceId, state:"Open"|"UsedUp"|"Expired"|"Closed"}]`.
- `POST /admin/setup-codes {label, uses, days}` returns `{id, qrText}`. The QR text is shown once.
- `POST /admin/setup-codes/{id}/regenerate` returns `{qrText}`.
- `POST /admin/setup-codes/{id}/close`.

**Users** (the middleware is the master)
- `GET /admin/users` returns `[{userId, name, personnelNumber, active, locked, lockedUntil, portalAccess, portalAdmin, cycleCountSupervisor, supervisor, externalCounter, menuId, warehouses:[{id, default}], lastSignIn}]`.
- `POST /admin/users` creates or updates a user from the same object plus optional `pin`. A new user needs a PIN and gets MustChangePassword.
- `POST /admin/users/{id}/pin {pin, mustChange}`.
- `POST /admin/users/{id}/unlock`.
- `GET /admin/users/{id}/modules` returns `[{module, allowed}]`; `POST` with the same list saves them.

**Menus and switches**
- `GET /admin/menus` returns `[{menuId, name, isDefault, lines:[{lineNum, label, kind, module, subMenuId, ...}]}]`, using the fields of HSMobileOpsMenuLine.
- `POST /admin/menus` saves one menu.
- `GET /admin/switches` returns `[{module, disabled, appVersions, message}]`; `POST` with the same list saves them.

**Feedback**
- `GET /feedback?status=&type=&store=&page=&size=` (any portal user, their stores) returns one page, newest first: `{rows: [{feedbackId, type, screen, message, status, response, user, warehouse, appVersion, device, submitted, hasPicture}], total, page, pages, size, counts: {open, New, InProgress, Done, WontDo, all}}`. `status` is `open` (New and In progress, the default), one status, or `all`; `size` is 50 by default. It reads an index kept beside the feedback table (6 Dec 2026): `HsmoFeedbackIndex` (copies keyed by company and status, by user and by age) and `HsmoFeedbackTallies` (counts per status, type and store). Feedback from before the index is indexed once in the background; until that is done the call answers 503 `FEEDBACK_INDEXING` and the badge is left out.
- `POST /feedback/{id} {status, response}` (any portal user).
- `GET /feedback/{id}/picture` returns an image.

**Operations**
- `GET /admin/failed-postings` reads D365FO's post queue: `[{id, kind, reference, warehouse, user, device, queued, error}]`. Postings are D365FO's.
- `POST /admin/failed-postings/{id}/retry` and `/cancel` go to D365FO.

**Health and sync**
- `GET /admin/device-health` returns `[{deviceId, name, warehouse, lastCheckIn, queuePending, queueFailed, oldestQueuedSeconds, lastSync, appVersion}]`.
- `GET /admin/item-sync` returns `{snapshots:[{company, scope, builtUtc, takenUtc, parts, bytes, items, barcodes, servedToday}], changesLastUtc, devicesUpToDate, devicesBehind}`.
- `POST /admin/item-sync/refresh`.
- `GET /admin/item-sync/settings` and `POST` with the same: `{snapshotHourUtc, changesEveryMinutes, keepDays}`.

## 4. Phase 4a: the item sync cache

See the plan. The middleware answers SkuPageSvc `getSkuSnapshot`, `getSkuSnapshotPart` (feed URL returns a middleware SAS link), `getSkuPage` (from the change cache), `heartbeat` and `reportSync`.
