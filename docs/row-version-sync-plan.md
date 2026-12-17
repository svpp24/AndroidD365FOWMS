# Plan: D365FO to middleware sync by row versions

16 December 2026. Status: **approved; phases 1 to 3 done; phase 4 on dev, BSP switched on 17 December 2026; paused for review before phase 5**. Chosen by the user over business events, Synapse Link and BYOD.

## Goal

A change in D365FO reaches the middleware within minutes, none is missed, and D365FO does less work than today.
No app change is needed, and every installed app version keeps working.

## What is wrong today

From reading the code; none of these has been reproduced as a test yet.

| # | Gap | Effect |
|---|---|---|
| 1 | Changes are found by modified date, with a 10-minute overlap | A transaction that commits more than 10 minutes after it wrote the row can be missed until the weekly full read |
| 2 | Item details come from about 10 tables, but only `InventTable`'s date is checked | A changed product name, dimension group, purchase quantity or stop flag can wait for the full read |
| 3 | An item newly added to a store's assortment has no new date of its own | It can wait for the full read |
| 4 | Handhelds' change pages still go to D365FO (shared for 15 minutes) | D365FO is asked the same question again for every feed |
| 5 | Every changes read rewrites the whole item copy and every store's cut | Too heavy to run every few minutes with a large item list |
| 6 | Open orders in use are all read again every 5 minutes, changed or not | Needless D365FO load, and up to 5 minutes' delay |
| 7 | Item reads run 4 at a time by default (`SKU_READ_LANES`) | Against the one-read-at-a-time rule |

## How it will work

SQL Server gives every changed row a new, always higher number (`SysRowVersion`).

1. The middleware asks D365FO for the **safe point**: the lowest number still used by an unfinished transaction
   (`MIN_ACTIVE_ROWVERSION()`).
2. It reads the **keys** of rows numbered from its last safe point up to this one. Rows of an unfinished
   transaction are left for next time, so a late commit is not skipped.
3. It reads the full rows of those keys only, through the feeds that exist today.
4. It saves the rows first and the new safe point last. If it stops half way, it reads the same changes again; that is harmless.

A long transaction anywhere in the database holds the safe point back. That delays changes; it does not lose them.

**Deleted rows** have no row version. They are found as today, by comparing the list of keys. The same comparison will also
find keys D365FO has and the copy does not, which closes gap 3.

**Full reads stay** as a safety check.

### Tables watched

| Copy | Tables |
|---|---|
| Items | InventTable, InventTableModule, EcoResTrackingDimensionGroupItem, EcoResStorageDimensionGroupItem, EcoResProductCategory, EcoResCategory |
| Item details | the above, EcoResProductTranslation, InventItemPurchSetup, InventModelGroupItem, EcoResProductDimensionGroupProduct |
| Barcodes, variants, units | InventItemBarcode, InventDimCombination, UnitOfMeasureConversion |
| Assortments | RetailAssortmentLookup, and our own HSMobileOpsSyncAssortItem |
| Open orders | PurchTable, PurchLine, InventTransferTable, InventTransferLine, and our own HSMobileOpsPostQueue (staged quantities) |
| Vendors and warehouses | VendTable, InventLocation, WMSLocation |

On the dev VM the column is there for the 15 tables checked so far. Still to check: the dimension group, translation,
purchase setup, model group and EcoResCategory tables. Our own tables need the property switched on.

**Left out: on-hand and prices.** They stay live, as decided on 1 December. Microsoft also advises against row version
tracking on InventSum and InventTrans.

## Phases

Each phase ends tested, deployed to dev, committed, and paused for your review.

### 1. Measure (read-only, no code)
- Time and logical reads of "keys changed since" per table, on BSP's data, with and without changes.
- Whether an index on `SysRowVersion` exists, and whether D365FO's own database user may ask for the safe point.
- Hold a transaction open in a test and confirm that the date method misses the row and the safe point does not.
  This writes one test row of our own table, so it runs only with your yes.

**Go on only if** an "anything changed?" check over all tables takes under 1 second and reads lightly. Otherwise an index is
needed (decision 1 below).

### 2. D365FO side
- `getSkuPage` gets new feeds: the safe point, and changed keys per table. Existing feeds stay as they are.
- The item, barcode, unit and item detail feeds can be asked for given keys.
- A D365FO without this update answers "Unknown feed", and the middleware keeps using the date method.
- The same happens where row versions are switched off.

### 3. Run both side by side
- The middleware reads by row version next to the date method, **serving only today's result**.
- It records what each method found that the other did not. A problem here reaches no handheld.
- Runs on dev with real changes: item imports, barcode changes, category moves, long transactions.

### 4. Switch items over
- Nothing changed: nothing is written.
- Something changed: only the affected 4 MB parts and the affected stores' cuts are rewritten.
- A change log in the middleware answers the handhelds' change pages, in today's shape. Handhelds stop causing D365FO reads for items.
- Read every 5 minutes, one request at a time. A company setting goes back to the date method at once.

### 5. Switch orders over
- Every minute: which orders changed? Only those answers and their lists are read again.
- A new order is still read from D365FO on the spot when a worker opens it.
- The 5-minute re-read of every order in use stops.

### 6. Vendors and warehouses, then fewer full reads
- The same method for the small copies.
- Full reads go from weekly to monthly only after a month in which they found nothing missing.

## Phase 1 results (dev VM, 16 December 2026)

BSP has about 1 million items, and 5.6 million purchase lines.

**Late commit, with one test row and a transaction held open for 15 seconds**

| Method | Next read finds the row |
|---|---|
| Modified date (overlap scaled down to 5 seconds) | No |
| Highest number used (`@@DBTS`) | No |
| Safe point (`MIN_ACTIVE_ROWVERSION()`) | Yes |

The safe point was read from X++ with D365FO's own database user. On this VM that user is sysadmin, so it proves nothing about
the rights in Microsoft's cloud. The test row and the test class were removed.

**Cost of "what changed?"** (one run each, page reads of 8 KB)

| Table | Index on the row version | Page reads | Time |
|---|---|---|---|
| InventTable, PurchLine, PurchTable, product names, product categories, unit conversions, transfers, VendTable | Yes | 2 to 5 | 0 to 109 ms |
| InventTableModule (3.1 million rows) | No | 20,066 | 1,478 ms (319 ms when run again) |
| InventItemBarcode | No | 6,588 | 413 ms |
| InventItemPurchSetup | No | 5,262 | 499 ms |
| InventModelGroupItem | No | 4,560 | 91 ms |
| EcoResTrackingDimensionGroupItem | No | 4,427 | 294 ms |
| EcoResStorageDimensionGroupItem | No | 4,420 | 334 ms |
| RetailAssortmentLookup, WMSLocation, InventDimCombination | No | 6 to 177 | 0 to 6 ms |

Today's date question on InventTable alone takes 17,886 page reads, and on InventTableModule 20,564. `ModifiedDateTime` has no
index on any watched table.

**Conclusions**
- The method works, and it costs far less than the date method where there is an index.
- The 1-second target is missed without more indexes: the six large tables without one took about 3.1 seconds together.
  They need an index, and so does our own HSMobileOpsSyncAssortItem (2.6 million rows).
- The existing indexes are not in the standard table definition (checked for InventTable), and where they came from is not known.
  **A customer may not have them.** The "changed keys" feed must check for the index, and use the date method for a table without one.

**Changed for this phase:** HSMobileOpsSyncAssortItem has "Allow Row Version Change Tracking" on (deployed and synchronised on
the dev VM), and the middleware's item reads are one at a time by default.

## Phase 2 results (dev VM, 16 December 2026)

Built in X++, next to today's feeds, which still answer as before:

| Feed | Answer |
|---|---|
| `CHANGEPOINT` | The safe point, when the database was created or restored, and whether each watched table can be used |
| `CHANGEDITEMS` (from..upTo) | The items changed between two safe points, and by which table |
| `ItemIdsJson` on ITEMS, ITEMINFO, BARCODES, VARIANTS, UNITS, BLOCKEDBARCODES | Only the given items, at most 1,000 |

Checked on BSP: the counts per table equal SQL's, pages of 500 and 5,000 give the same items, and 200 items asked for by number
come back the same as through today's reads. Nothing changed: about 0.1 seconds for the question, after about 1 to 2 seconds the
first time following a restart. A renamed category takes about 7 seconds without an item list.

Seven indexes named HSMobileOpsRowVersionIdx or RowVersionIdx were added, 33 to 106 MB each where measured.

**Two faults found and fixed**
- An item without storage or tracking dimension groups (BSPGIFT) stopped the item details read with an error.
- The hub item list was deleted and made again on every read, so each of its items would have looked changed every time.

**Will it work in production?** From reading Microsoft's code in every module on the dev VM:
- Microsoft's Dataverse sync (`CDSVirtualEntityController`) reads the same safe point through the method we call
  (`AifSqlRowVersionChangeTracking::getMinActiveRowVersionMinusOne`). Data management and Commerce also open the database this way.
- Microsoft can switch row versions off with a flight, and the configuration key can be off. `CHANGEPOINT` checks both. Any error
  while reading answers "not usable", and the sync stays on dates.
- Microsoft has flights for creating and for dropping row version indexes. The indexes already on InventTable, EcoResProductTranslation
  and EcoResProductCategory probably come from there, so **a customer may not have them, or may lose them**.
- This is reading, not proof. A Microsoft-hosted sandbox is still needed before a customer uses it.

**Not covered by row versions, left to the full read:** changes to the dimension groups and model groups themselves.

## Phase 3: side by side (on dev since 16 December 2026)

Switched on with the app setting `SKU_ROW_VERSION=compare`; off everywhere else. Each read of the changes then also:
1. takes the safe point before its first page, and reads which items changed since the last one;
2. after the copy is published, reads up to 1,000 of those items from D365FO and compares them with the copy.

| Result | Meaning |
|---|---|
| Missed by date | D365FO has another row than the copy just made, and the item did not change again meanwhile |
| Missed by row version | Only the dates found the item, and three further reads by row version did not give it |

An error here never stops a read. The results are on the portal's Data sync page. Deletions are not compared: both ways find them
by comparing keys.

The user approved our own index on InventTable, EcoResProductTranslation and EcoResProductCategory too: ten in all.

### Results on dev, 16 December 2026 (BSP, five CHP- test items, changed and put back)

| Change | By date | By row version |
|---|---|---|
| Barcode quantity (CHP-1002) | found | found |
| Category (CHP-1003) | found | found |
| Product name (CHP-1001) | **missed** | found |
| Standard purchase quantity (CHP-1004) | **missed** | found |
| Barcode quantity in a transaction open for 13 minutes (CHP-1005) | **missed** | found |
| All five put back | 3 of 5 found, the copy right | 5 of 5 found |

- The name and purchase misses are an existing fault, not a matter of timing: ITEMINFO by date looks only at InventTable's modified
  date. Such a change reaches the middleware with the next full read.
- The checks cost 7 to 9 extra requests and 1 to 3 s a read with changes, 1 request for the starting read.
- D365FO moves an item to another category by deleting the assignment and adding a new one, and the new one is found. An assignment
  deleted without a new one leaves no row version and is found by neither way: only a full read shows it.

**Done when** real changes have been compared on dev (item edit, barcode, category move, name, purchase setup, a long transaction)
with nothing missed by row version.

## Phase 4: items by row version (on dev; BSP switched on 17 December 2026)

The switch is per company, on the portal's Data sync page. With it on:

| When | What |
|---|---|
| Every 5 minutes | Safe point, and the items changed since the copy's mark: 2 requests. Nothing changed: no item file is written |
| Something changed | Those items are read by number. Only the files and the store groups they are in are written again |
| Every 30 minutes | D365FO makes the Inventory hub's item list again; an item put on it counts as changed |
| The scheduled read (Settings) | The same, plus the item and barcode keys, to find what was deleted |
| More than 20,000 items changed, or D365FO's database replaced | A full read, and a new mark |
| Row versions not available, or an older D365FO | By date at the scheduled times, as before |

- **The mark** is saved in the same write as the copy, so a stop half way only means reading the same changes again.
- **Handhelds' change pages** come from a log of the changed rows, kept 14 days, in the shape they always had. D365FO still answers
  when a handheld asks for a time before the log began, when the last check is over 20 minutes old, and for full paging.
- **Deleted** items and barcodes still leave a handheld with its own full sync, as before. So do changes to an existing variant.

### Results on dev, 17 December 2026 (BSP, 80 Inventory hub items)

| Step | Result |
|---|---|
| Switched on | The next timer run made a full read: 10 s, 13 requests |
| Barcode quantity of all 80 items, 1 to 2, in one transaction | At the next check: 80 of 80 in the copy, 1 file written, 3 store groups cut, 8 requests, 5 s |
| Put back to 1 | At the next check: 80 of 80, the same work. D365FO's 80 rows are as they were |
| Nothing changed | Data not written again |

Handheld (emulator, debug app 2.5.4, store CHFT, 71 items):

| Step | Result |
|---|---|
| Sync changes, nothing changed | 0 rows, 1 s. The answer carried the time of the last 5-minute check, so it came from the log, not D365FO |
| Search name of CHP-1001 changed in D365FO | After the next check: 1 item, the new name on the device, all 71 items kept, 6 s |
| Search name put back | The old name on the device, 5 s. The item came twice (both changes are inside the 10 minutes' overlap), the last one won |

The handheld's item name is InventTable's search name (NameAlias, 20 characters), not the product name.

Not tested on dev: the release app, a physical handheld, D365FO away during a check, a large import (20,000 items and the
full read above that are covered by tests with a fake D365FO only), and a Microsoft-hosted sandbox.

## Cases to test

| Case | Expected |
|---|---|
| A transaction stays open for 30 minutes, then commits | Its rows arrive in the next read |
| A long job (such as an inventory closing) holds the safe point back | Changes arrive late, none lost; the portal shows the delay |
| 500,000 items imported at once | Read in pages, continues after a stop, handhelds keep the old copy until it is complete |
| The middleware stops between saving rows and saving the safe point | The same changes are read again, no duplicates |
| The database is restored or refreshed, so numbers go back | Detected (database identity, or a safe point lower than ours); a full read runs |
| A row is deleted; a barcode moves to another item | Leaves the copy; moves |
| An item joins or leaves a store's assortment | Appears or leaves without a full read |
| A key read comes back empty by mistake | Nothing is removed (as today) |
| Old D365FO with new middleware, and the other way round | Works by date |
| D365FO is slow or throttling | Stops and carries on later, as today |
| Two middleware instances at once | One reads; the other waits (as today) |

## What you would see in the portal

Data sync shows for each copy: the method in use (row version or date), the last change read, and how far behind it is.
If the safe point has not moved for 30 minutes, it says so.

## Risks

- **No index:** finding changes on a large table could mean reading all of it. Phase 1 decides.
- **Cloud permission:** production database users may have fewer rights than the dev VM. Must be checked in a Microsoft-hosted
  sandbox before any customer uses it; dev alone does not prove it.
- **Feature off at a customer:** it needs version 10.0.34 or later and the configuration key
  "Sql row version change tracking", which is switched on in maintenance mode.

## Decisions (all approved by the user, 16 December 2026)

1. **Index on standard tables, only if phase 1 shows it is needed.** It is added by a table extension in our model and makes each
   write to that table slightly slower. Recommended: only on the tables that need it, never on InventSum or InventTrans.
2. **How fresh:** items every 5 minutes and orders every minute. Recommended to start with these.
3. **One read at a time:** set `SKU_READ_LANES` to 1 now. Recommended; a company's full read takes longer.

## Not in this plan

A signal sent from D365FO the moment something changes. With orders checked every minute it adds little, and it can be added
later without changing anything above.

## Sources

- [Row version change tracking](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/data-entities/rowversion-change-track)
- [MIN_ACTIVE_ROWVERSION](https://learn.microsoft.com/en-us/sql/t-sql/functions/min-active-rowversion-transact-sql)
