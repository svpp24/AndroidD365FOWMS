# Count control portal: API

The portal is a React app served by the middleware at `/api/portal/` (files from the Function App's `wwwroot/portal`). It calls this API on the same origin.

Base: `/api/portal-api`. JSON in and out.

**Sign-in and session**
- Sign-in sets the cookie `hsmo_portal`: HttpOnly, Secure, SameSite=Strict, ends 30 minutes after the last use (a click, key, scroll or touch in any portal tab; every call sends `X-Portal-Idle`, the seconds since then, so automatic refreshes do not count) and at the latest 12 hours after signing in. A call with `X-Portal-Idle` of 1800 or more answers 401 `SIGNED_OUT_IDLE`; without the header every call counts as use.
- Every other call needs the cookie. Without it the answer is `401 {"success":false,"errorCode":"NOT_SIGNED_IN"}`.

**Errors**
- Every error is `{"success": false, "errorCode": "...", "message": "..."}`, optionally with `payload`.
- Status 400, 401, 403, 404 or 409.
- Show `message` to the person as it is.

**Company and access**
- Every call about counts takes `?company=BSP`.
- The user must have that company. Unless they are admin there, the count's store must be one of their stores. Otherwise the answer is 403 `NO_ACCESS`.

## Sign-in
| Call | Body | Answer |
|---|---|---|
| `POST /signin` | `{userId, pin}` | `{success, user}` |
| `POST /signout` | | `{success}` |
| `GET /me` | | `{success, user}` or 401 |

`user` = `{userId, name, defaultCompany, companies: {BSP: {admin: bool, stores: ["S0104", ...] or ["*"]}}}`

Sign-in error codes: `INVALID_CREDENTIALS`, `LOCKED_OUT`, `NO_PORTAL_ACCESS`, `MUST_CHANGE_PIN`.

## Counts
| Call | Body | Answer |
|---|---|---|
| `GET /stores?company=` | | `[{id}]`: the stores the user can use (admin: every store seen in the company's users and counts) |
| `GET /counts?company=&store=` | | `[CountSummary]`, newest first |
| `POST /counts?company=` | `{store, type: "Blind"\|"Hazard"\|"WallToWall"\|"Cycle", location, description, due (ISO or null), bins: [{binId, location, description}], release: bool}`; a cycle count also `items: ["8000027", ...]`, `categories: ["Health Care > Vitamins", ...]` | `{countId, added, duplicates, errors: [str]}`. Cycle: the items are worked out from the store's items now (picked ones it has + every item of the categories, sub-categories included); `NO_ITEMS` when none, `TOO_MANY_ITEMS` above 20,000, 409 `NO_ITEM_COPY` before the first item read |
| `GET /admin/data?company=&area=&q=&category=&store=&page=` | | admins, Data inquiry: `{area, columns, rows: [[str]], total, page, pageSize (100), builtAtUtc, store, storeByAssortment}` - the item copy's rows of `area` ITEMS, BARCODES, VARIANTS, UNITS or CATEGORIES with every word of `q` in some column, of `category` (with sub-categories; other areas by their item's category) and, with `store`, as that store's handhelds get it; 409 `NO_ITEM_COPY` before the first read |
| `GET /item-categories?company=&store=` | | `[{category, items}]`: every category path and level of the store's items (a store by assortment: its assortment's items), with how many items are in it |
| `GET /items?company=&store=&q=` | | `[{itemId, name, category}]`, up to 50, item number or name containing `q` |
| `POST /items/lookup?company=` | `{store, ids: [str]}` | `{found: [{itemId, name, category}], notFound: [str]}` |
| `POST /items/preview?company=` | `{store, items, categories}` | `{items, max}`: how many items the cycle count would have |
| `GET /counts/{id}/items?company=` | | a cycle count's items `[{itemId, name, category}]`; `CountSummary` has `itemCount` and `categories` |
| `GET /counts/{id}?company=` | | `{count: CountSummary, bins: [Bin]}` |
| `GET /counts/{id}/bins/{bin}/versions/{n}?company=` | | `[Line]` |
| `GET /counts/{id}/log?company=` | | `[{at, who, where, what}]`, newest first |
| `POST /counts/{id}/bins?company=` | `{bins: [{binId, location, description}], firstRow: 1}` | `{added, duplicates, errors}` |
| `POST /counts/{id}/bins/upload?company=` | CSV text (`Content-Type: text/csv`), the template's columns | `{added, duplicates, errors}`. The portal turns an .xlsx into CSV in the browser before sending. |
| `GET /bins-template` | | the CSV template (download) |
| `POST /counts/{id}/bins/{bin}/delete?company=` | | `{removed: bool}`: true means deleted outright, false means the deleted marker |
| `POST /counts/{id}/bins/{bin}/restore?company=` | | `{}` |
| `POST /counts/{id}/bins/{bin}/release?company=` | `{keep: bool}` | `{binId, kept}`: frees a bin a worker holds. `keep` makes the lines they counted so far (version 0, `GET .../versions/0`) the bin's next version; otherwise they are deleted. Refused `NOT_LOCKED` when nobody holds it. |
| `POST /counts/{id}/release?company=` | | `{}` |
| `POST /counts/{id}/cancel?company=` | | `{}` |
| `POST /counts/{id}/recount?company=` | `{bins: ["F01", ...]}`, or `{bins: null}` for all | `{bins}` |
| `POST /counts/{id}/bins/{bin}/accept?company=` | `{version}` | `{}` |
| `POST /counts/{id}/accept-all?company=` | | `{accepted}` |
| `GET /counts/{id}/overlaps?company=` | | `[Overlap]` |
| `GET /counts/{id}/journal-lines?company=` | | what the journal holds or will hold: `[{itemId, configId, inventSizeId, inventColorId, inventStyleId, inventBatchId, inventSerialId, wmsLocationId, counted, onHand (number or null), bins, notFound}]`, after overlap decisions. D365FO may still spread a line over batches. A cycle count adds `notFound: true` lines: its items nobody counted, 0 on the item alone. |
| `POST /counts/{id}/overlaps?company=` | `{stockKey, otherCountId, decision: "Sum"\|"This"\|"Other"}` | `{}` |
| `POST /counts/{id}/journal?company=` | | `{journalId, lines}` |
| `POST /counts/{id}/post?company=` | | `{}` |
| `POST /counts/{id}/hold?company=` | `{hold: bool}` | `{}` |
| `GET /log?company=` | | the last 200 entries over the user's counts: `[{countId, at, who, where, what}]` |

`POST /counts/{id}/journal` can be refused with 409:
- `OVERLAPS_UNDECIDED`, with `payload: [Overlap]`;
- `WAITING_FOR_OTHER`;
- `NOT_ACCEPTED`;
- `JOURNAL_NOT_WRITTEN`. The count is then JournalWaiting and is sent again by the timer.

## Admin
These need `admin` in the company; otherwise 403. The hub's admin pages (devices, setup codes, users, menus, switches, feedback, failed postings, device health, item sync) are in `docs/middleware-v2.md` section 3. Hub users are kept by the middleware and edited here; they are not pushed from or imported from D365FO any more (no `/admin/import`, no `/api/sync/users`).

| Call | Body | Answer |
|---|---|---|
| `GET /admin/users?company=` | | `[{userId, name, active, countSupervisor, portalAdmin, allowDeviceLogin, canPostJournals, supervisor, microsoftAccount, warehouses, lockedUntil, lastSignIn}]` |
| `POST /admin/users?company=` | a user from the list; fields left out keep their value | the saved user. `microsoftAccount`: the account the user counts with in Power Apps, blank when not linked; `ACCOUNT_TAKEN` (409) when another user ID has it. |
| `POST /admin/users/{userId}/unlock?company=` | | `{}` |
| `GET /admin/status?company=` | | `{countsOpen, journalsWaiting: [CountSummary], journalsFailed: [{countId, error}], postedLast7Days}`. |
| `GET /admin/setup?company=` | | `{autoPost: {Blind: bool, Hazard: bool, WallToWall: bool}, autoPostHourUtc: int}` |
| `POST /admin/setup?company=` | the same object | `{}` |

## Shapes
**CountSummary**
`{countId, company, store, type, description, location, due, created, createdBy, state, released, hold, journalId, journalError, posted, binCounts: {total, notStarted, counting, counted, empty, recount, accepted, deleted}, varianceLines, recountBins: [str]}`
- `binCounts.total` counts the bins in play only; `deleted` is counted separately (not included in `total`).
- `firstRow` on `POST /bins` is the row number of the first bin, used in error messages ("row 4: ..."); send 1.
- `state` is one of: `Draft`, `Counting`, `WaitingForRecounts`, `ToReview`, `Accepted`, `JournalWaiting`, `JournalCreated`, `Posted`, `Cancelled`.

**Bin**
`{binId, location, description, state, claimedBy, acceptedVersion, recountAskedBy, deletedBy, versions: [Version]}`
- `state` is one of: `NotStarted`, `Counting`, `Counted`, `Empty`, `RecountRequested`, `Accepted`, `Deleted`.

**Version**
`{number, countedBy, deviceId, submitted, empty, lineCount, quantity, isRecount, varianceLines}`

**Line**
`{itemId, configId, inventSizeId, inventColorId, inventStyleId, inventBatchId, inventSerialId, wmsLocationId, quantity, unitId, countedAt, onHand (number or null)}`

**Overlap**
`{stockKey, itemId, otherCountId, otherAccepted, thisQuantity, thisBins, otherQuantity, otherBins, sameBin, decision}`

## Added 1 Dec 2026
| Call | Body | Answer |
|---|---|---|
| `GET /admin/item-sync?company=` | | `[{company, scope, builtAtUtc, files, filesCopied, bytes, rows, checked, error}]` |
| `POST /admin/item-sync/refresh?company=` | `{scope}` | the snapshot after asking D365FO again |
| `GET /admin/workers?company=` | | `[{personnelNumber, name}]` - D365FO workers, an hour old at most |
| `GET /admin/warehouses?company=` | | `[{id, name, isStore}]` - the store's name when a store uses the warehouse |
| `GET /admin/cleanup?company=` / `POST` | the clean-up settings | days to keep per kind, last run |
| `POST /admin/cleanup/run?company=` | | `{result}` |
| `GET /admin/push-status?company=` | | `{configured, how, googleSignIn, projectId, androidApps, apiKeySet, azureIdentity}` |

Counts carry `externalRef` and `requested` (a hazard count's reference and items). Bin versions carry
`value` and `varianceValue`; version lines carry `onHand` and `unitCost`, read when the review opens.

Hazard API pages (admins, every company's requests): `GET /admin/hazard/requests?q=&state=&store=&page=&size=` (the
history, `state` Created, Queued, Failed or Repeated), `GET /admin/hazard/requests/{id}` `{request, body, answer}`,
`GET /admin/hazard/setup` `{configured, tenantId, audience, largeRequest, apps}` (no secrets).

Outside the portal: `POST /api/counts/hazard` and `GET /api/counts/hazard/{reference}?company=`
(Entra app token) - see `docs/middleware-spec.md`.
