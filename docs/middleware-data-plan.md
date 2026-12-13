# The app never reaches D365FO - plan (1 Dec 2026)

User: "no call should be made from app to d365fo. data for app should be available in middleware."
Decisions:
- on-hand and price check go live through the middleware (nothing stored);
- postings and creations are accepted by the middleware at once and posted in the background;
- open orders are copied for warehouses with handhelds, changes every 5 minutes.

Today the gateway still forwards 38 service operations and 11 OData entity sets to D365FO. At
the end of this plan, the generic forwarding in `Gateway.cs` is removed. Every call the app makes
is answered by a middleware handler, which either reads its own copy or (on-hand, price check)
asks D365FO itself.

## What the app calls, and what answers it

| App call | Answered by | Source |
|---|---|---|
| ItemSvc/getItem, getBarcode; UnitSvc/getItemUnits; OrderCreateSvc/getOrderItem; OData ReleasedProductsV2, ProductBarcodesV3, TrackingDimensionGroups | middleware | the item copy (SkuBuilder) - items, barcodes, variants, units already there |
| ItemSvc/getWarehouses; OData Warehouses, WarehouseLocations, Companies | middleware | small copy, read hourly |
| OrderCreateSvc/listVendors, listVendorItems, listApprovedVendorRules, listReturnReasons, priceLines, getModulePermissions | middleware | vendor copy, changes nightly + hourly |
| PurchListSvc/getOpenOrders, getOrdersForDate; ReceivingSvc/getPurchaseOrder, getLinesForItem; OrderCreateSvc/getPurchaseOrder, listPurchaseOrdersToConfirm; OData PurchaseOrderHeadersV2, PurchaseOrderLinesV2, ProductReceiptLinesV2 | middleware | open-order copy: POs of warehouses with handhelds, changes every 5 minutes |
| TransferListSvc/listTransferOrders; TransferSvc/getTransferOrder, getLinesForItem | middleware | open-order copy: TOs from/to warehouses with handhelds, changes every 5 minutes |
| InquirySvc/getOnHand, getLocationOnHand; OrderCreateSvc/getStock; OData WarehousesOnHand | middleware, live | asks D365FO at the moment, nothing stored |
| PriceCheckSvc/checkPrice | middleware, live | asks D365FO at the moment |
| InquirySvc/validateBatch, validateSerial, validateLocation; OData ItemSerialNumbers | middleware, live | lookups, asked of D365FO like on-hand |
| PostingSvc/postProductReceipt, postTransferShipment, postTransferReceipt, pickTransferLine, processPending | middleware outbox | accepted at once ("Saved"); posted in the background; the order copy is updated |
| PostingSvc/getQueueStatus | middleware | the outbox's own state (number, refusal) |
| OrderCreateSvc/createPurchaseOrder, createTransferOrder, createPurchaseReturn, confirmPurchaseOrder | middleware outbox | accepted at once; the PO/TO/return number follows |
| SignInLogSvc/logSession | middleware | already its own sign-in log |

## Phases (each ends deployed on dev, tested on the emulator, committed)

1. **Measure and speed up what exists.** Server-Timing on every answer; licence answered from cache (done); the remaining startup waves.
2. **Master data from the copies.** Items, barcodes, units, warehouses, locations, vendors, vendor items, rules, return reasons, purchase prices. New light D365FO feeds where a copy needs changes-only reads.
3. **Open orders copy.** POs and TOs of warehouses with handhelds: a full read once, then changes every 5 minutes (modified since, plus open-order keys so closed or deleted orders leave). The middleware answers every order call from it.
4. **Postings and creations through the middleware outbox.** A table of accepted work, posted to D365FO one at a time per warehouse (the existing parallel-posting rule: a GRN is never split). Retries with backoff. Refusals are kept for Activity and the portal's Failed postings. The order copy is updated as soon as D365FO confirms.
5. **Live calls.** On-hand, location on-hand, stock, price check and batch/serial/location checks become explicit middleware handlers, with short timeouts and clear "D365FO not reachable" answers.
6. **Generic forwarding off.** The gateway's allow-list is removed; any call without a handler is refused. App versions that still call removed paths get a clear "update the app" answer, with no forced update.

## Rules kept
- No data loss: postings are written to the outbox before "Saved" is answered; a resend is harmless (submission id, as for bin counts).
- No business data in logs.
- Changes are read light: one request at a time per feed, gzip, resumable, as for items.

---

# Plan, 13 Dec 2026: moving the other processes

## Where things stand
The middleware answers itself: users, sign-in, sessions, devices, menus, feedback, sign-in log,
licence, device work, and all counting (bin counts, hazard, wall to wall, journals). The item copy
(hsmo-sku) and small copies (workers, warehouses, stores, locations) exist but the app's item and
order calls do not use them yet.

Still passed straight to D365FO by `Gateway.cs`: 11 services, about 50 operations, and 11 OData entities.

| Process | App calls (all forwarded today) |
|---|---|
| Items and units | ItemSvc getItem, getBarcode, getWarehouses; UnitSvc getItemUnits; SkuSvc/SkuPageSvc getSkuPage, getSkuSnapshot(Part); OData ReleasedProductsV2, ProductBarcodesV3, TrackingDimensionGroups, Warehouses, WarehouseLocations, Companies |
| Receiving (PO) | PurchListSvc getOpenOrders, getOrdersForDate; ReceivingSvc getPurchaseOrder, getLinesForItem; PostingSvc postProductReceipt; OData PurchaseOrderHeadersV2, PurchaseOrderLinesV2, ProductReceiptLinesV2 |
| Transfers | TransferListSvc listTransferOrders; TransferSvc getTransferOrder, getLinesForItem; PostingSvc pickTransferLine, postTransferShipment, postTransferReceipt |
| Order creation | OrderCreateSvc listVendors, listVendorItems, listApprovedVendorRules, listReturnReasons, priceLines, getOrderItem, getStock, getPurchaseOrder, listPurchaseOrdersToConfirm, createPurchaseOrder, createTransferOrder, createPurchaseReturn, confirmPurchaseOrder |
| Stock and price | InquirySvc getOnHand, getLocationOnHand, validateBatch, validateSerial, validateLocation; PriceCheckSvc checkPrice; OData WarehousesOnHand, ItemSerialNumbers |
| Posting state | PostingSvc processPending, getQueueStatus |

## Design rules for every step
1. **Same paths, same answers.** The middleware answers the exact path and JSON shape the app
   already calls. No app change is needed for most steps, and every app version already in stores
   moves to the middleware at the same moment (no forced updates). Forwarding is switched off per
   operation only once its handler is live.
2. **A copy never blocks work.** If something is not in the copy yet (a PO raised two minutes ago),
   the middleware reads that one record from D365FO, answers, and adds it to the copy.
3. **Postings are never lost.** The middleware writes the posting to its own outbox (Table Storage)
   before answering "Saved". A resend with the same submission id is ignored.
4. **The middleware posts itself** (user, 13 Dec 2026). It calls D365FO to post each piece of work
   and keeps the result. It owns what D365FO's queue did until now: one posting at a time per
   warehouse, warehouses in parallel up to a set limit, a GRN never split, retries with backoff,
   refusals kept for Activity and the portal's Failed postings. Counting already posts this way
   (CountService.PostPartsAsync); the same pattern is used. D365FO's own queue
   (HSMobileOpsPostingWorker) stays for app versions that still post directly until forwarding is off.
   **How a posting runs (user, 13 Dec 2026):** the middleware starts the posting in D365FO and does
   not wait. D365FO posts in its own background task (a GRN is never split) and, when done, writes the
   result back to the middleware: the GRN/PO/TO number, or the error. The middleware updates the
   work's status for the app's Activity and the portal. A posting that reports nothing back within a
   set time is checked on by the middleware, so a lost report never leaves work stuck.
5. **D365FO is never stressed.** One read at a time per feed, changes-only, every new query
   measured on the dev VM first.
6. Each step ends deployed on dev, tested on the emulator, committed, and paused for review.

## Steps (user, 13 Dec 2026: all reads first, then all postings; open orders every 5 minutes + read on miss)
**Reads**
1. **Items, units, warehouses** from hsmo-sku and the warehouse copy: getItem, getBarcode,
   getItemUnits, getOrderItem, getWarehouses, the item sync pages and the item OData entities.
   One company read feeds every handheld.
2. **Stock and price, live** through middleware handlers: on-hand, location on-hand, getStock, price
   check, batch/serial/location checks. 15 s limit, clear "D365FO not reachable" answer, a few
   seconds' cache for repeated scans. Nothing stored.
3. **Open-orders copy**: POs and TOs of warehouses with handhelds. One full read, changes every
   5 minutes, read on miss. Answers getOpenOrders, getOrdersForDate, getPurchaseOrder,
   getLinesForItem, listTransferOrders, getTransferOrder, listPurchaseOrdersToConfirm and the PO
   OData entities.
4. **Vendor copies**: vendors, vendor items, approved-vendor rules, return reasons, purchase prices
   (changes nightly, plus hourly).

**Postings** (all switched together once the outbox is proven on dev)
5. **Outbox and posting engine** in the middleware (rule 4), with the portal's Failed postings and
   the app's getQueueStatus/processPending answered from it.
6. **Every posting through it**: product receipt, transfer pick, ship and receive, create PO,
   create TO, purchase return, confirm PO. After D365FO confirms, the order copy updates at once
   so the next worker sees what is left.

7. **Forwarding off.** The generic forwarding in Gateway.cs is removed; anything unknown is refused.

### Status, 13 Dec 2026
| Step | State | Commit |
|---|---|---|
| 1 Items, units, warehouses | Done earlier (Sku/SkuLookups.cs, SkuCache); the emulator scan made no item calls to D365FO | 55b7c72 |
| 2 Stock and price live | Built, tests pass; not on dev yet | a63a698 |
| 3 Open-orders copy | Built, tests pass; not on dev yet | e5a8dd9 |
| 4 Vendor copies | Already done by SkuLookups; priceLines stays live | 55b7c72 |
| 5-6 Outbox, every posting through it | On dev, PO create + receipt tested on the emulator (below). HSMobileOpsPostingReport, HSMobileOpsPostingCallback, setPostingCallback, start-now task | a950fa3, ee5f11b |
| 7 Forwarding off | On dev. Every reachable D365FO operation is named (Gateway.ForwardOperations); OData GET only. No app version since 30 Nov calls a refused one | 0a14562 |

How a posting runs now: the app's call is saved in table HsmoPostings and answered at once
(QueueStatus Pending). The middleware hands it to D365FO with ProcessNow=false, so D365FO only
stages it and starts the warehouse's posting task. D365FO posts it in its batch and reports the
outcome (GRN or error) to /api/postings/result, signed with the key the middleware gave it.
A posting not heard about after 2 minutes is asked about (getQueueStatus, 40 at a time). While
D365FO can't be reached the posting waits in the middleware, tried again after 1, 2, 5, 10, 30
minutes, then hourly. Order creations answer RETRY ("Saved - being created") until D365FO has
answered; the app already resends on RETRY and then gets the PO/TO number.

On dev since 13 Dec (AOS deployed + db sync, middleware deployed). Emulator test, T01 at CHFT:
- PO create through the outbox: BSP-PO-000161771 created and confirmed by D365FO about a minute
  after saving; the app showed it on its next resend (its retry timer, about 6 minutes in all).
- Receipt of it (2 x CHP-1001 into STOCK): answered at once, staged by D365FO 16:57:12, claimed by
  the warehouse task 7 s later, Registered with GRN BSP-000000061 at 16:59:12; the app's Activity
  showed Registered with the GRN, answered from the outbox.
Still to test: a transfer ship/receive. Dev has no App Insights connection, so the middleware's
own log lines can't be read there.

## Measured before each step
- the D365FO query time and reads for each new feed (dev VM, sys.dm_exec_query_stats);
- the app's answer time before and after (Server-Timing);
- the Table Storage size per company for each copy.
