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
