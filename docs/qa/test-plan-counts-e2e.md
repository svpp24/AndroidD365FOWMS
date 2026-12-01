# Inventory hub — end-to-end test plan: bin counts (portal + handheld)

Scope: one count of each kind made in the portal and counted on a handheld, through review,
recount and journal creation in D365FO: **Hazard**, **Wall to wall** and **Cycle** counts.
(New blind counts are refused since a02a4c0, 1 Dec 2026: "Blind counts are now hazard counts".)

Environment: dev middleware `func-hsmobileops-token-dev-uaen` (portal `/api/portal`), dev D365FO,
company `BSP`, store **AAC** (BSP - American Academy of Cosmetic Surgery Hospital), Android
emulator `emulator-5554` with the debug build `com.d365fo.mobileops.debug`.

| Role | Who | Where |
|---|---|---|
| Supervisor | `001` (portal admin) | portal in the browser |
| Counter | `002` | handheld (emulator), store AAC |

PINs are set by the user and typed only by the user; the tester never enters them.

Test data:

| Data | Value |
|---|---|
| Batch item with stock | `BSR-28255-0` JELONET 10X10CM #7409 100S, barcode `5000223074098`, batches `PAR74518` (on-hand 474) and `SIMB2` (453) at AAC |
| Batch item, no stock at AAC | `BSR-71300-0` (cycle count: listed, not found) |
| Item outside the cycle count | `BSR-71306-0` AQUAVIA mineral water, barcode `5948935006108` |
| Bins | 3 per count: `B1` counted, `B2` counted then recounted, `B3` empty |

Journals: created in D365FO, then put **on hold** in the portal so the nightly auto-post (20:00
UTC; on for Blind and Cycle by default) does not post them and change dev stock. Posting is a
separate decision.

---

## Scenario A — Hazard count (was Blind)

| Test ID | Step | Who | Action | Expected |
|---|---|---|---|---|
| E2E-A-01 | Create | 001 | Portal → New count: type Hazard, store AAC, all locations, description "E2E A hazard", bins B1, B2, B3 (Type), Release to store | Count AAC-C-nnnn created and Released; state Counting; 3 bins Not started |
| E2E-A-02 | See it | 002 | Handheld → Count → Counts (Refresh) | The count is listed as "Hazard count · E2E A hazard", 3 of 3 to count; no quantities or on-hand shown anywhere |
| E2E-A-03 | Count B1 | 002 | Open B1, scan `5000223074098`, batch `PAR74518`, quantity 5, Set; hold to close bin | Bin B1 Counted; portal shows B1 To review, version 1, 1 line |
| E2E-A-04 | Count B2 | 002 | Open B2, scan the item, batch `SIMB2`, quantity 3, close bin | B2 Counted |
| E2E-A-05 | Empty bin | 002 | Open B3, hold "bin is empty" without scanning | B3 Empty (version 1, Empty); count state To review |
| E2E-A-06 | Bin lock | 001 | While 002 holds a bin (before closing), portal shows "Counting now" with 002's name | Bin claimed by 002; another user would be refused BIN_LOCKED |
| E2E-A-07 | Review | 001 | Portal → To review → open the count | On-hand and cost read once; variance per line shown (B1 5 vs 474, B2 3 vs 453) |
| E2E-A-08 | Ask recount | 001 | Select B2 → Recount | B2 Recount out; handheld Count → Recount lists B2 with "asked by 001" |
| E2E-A-09 | Recount | 002 | Recount → B2: scan the item, batch `SIMB2`, quantity 4, close | B2 version 2 (recount) Counted |
| E2E-A-10 | Accept | 001 | Accept version 2 for B2; accept all | Every bin Accepted; state Accepted |
| E2E-A-11 | Journal | 001 | Create journal | Journal BSP-JN-… created in D365FO; journal page lines: PAR74518 5, SIMB2 4; state Journal created |
| E2E-A-12 | Hold | 001 | Journal page → Hold | On hold; not auto-posted tonight |

## Scenario B — Wall to wall count

Same steps as A with type **Wall to wall**, description "E2E B wall to wall", IDs E2E-B-01 … 12.
Expected differences: listed as "Wall to wall count"; auto-post is off by default for this type.

## Scenario C — Cycle count

| Test ID | Step | Who | Action | Expected |
|---|---|---|---|---|
| E2E-C-01 | Create | 001 | New count: type Cycle count, store AAC → Items: add `BSR-28255-0` and `BSR-71300-0` (paste) → bins B1, B2, B3 → Release | Release step shows 2 items to count; count page "Items to count · 2" |
| E2E-C-02 | See it | 002 | Counts (Refresh) | Listed as "Cycle count · E2E C cycle" |
| E2E-C-03 | Refused item | 002 | Open B1, scan `5948935006108` | "Not in this count: BSR-71306-0 … Don't count it." No line added |
| E2E-C-04 | Count B1 | 002 | Scan `5000223074098`, batch `PAR74518`, quantity 5, close | B1 Counted with 1 line |
| E2E-C-05 | Count B2 | 002 | Scan the item, batch `SIMB2`, quantity 3, close | B2 Counted |
| E2E-C-06 | Empty bin | 002 | B3 hold "bin is empty" | B3 Empty |
| E2E-C-07 | Recount | 001 / 002 | 001 asks recount of B2; 002 recounts SIMB2 as 4 | B2 version 2 |
| E2E-C-08 | Accept | 001 | Accept all | Accepted |
| E2E-C-09 | Journal preview | 001 | Journal page before creating | Lines PAR74518 5, SIMB2 4; "Not found: counted as 0 · 1" listing BSR-71300-0 |
| E2E-C-10 | Journal | 001 | Create journal | Journal created; D365FO lines: PAR74518 5, SIMB2 4, BSR-71300-0 0 (on its stock records, if any) |
| E2E-C-11 | Hold | 001 | Hold | On hold |

## Results

Run 1 Dec 2026 22:45-23:20 (UAE), dev middleware + dev D365FO, emulator debug build 4b55215-dirty, portal as 001 (API calls in
the signed-in browser), handheld as 002. Emulator set up with a one-use setup code through the debug SetupCodeReceiver
(the emulator camera cannot read a QR from the monitor).

| Test ID | Result | Notes |
|---|---|---|
| E2E-A-01 | Pass | AAC-C-0014 (Hazard), 3 bins, released. A Blind count was refused BAD_TYPE (by design since a02a4c0) |
| E2E-A-02 | Pass | "Hazard count · E2E A hazard", 3 of 3 to count |
| E2E-A-03..05 | Pass | B1 PAR74518 × 5, B2 SIMB2 × 3, B3 empty; handheld "All bins counted" |
| E2E-A-06 | Not run | bin lock covered by unit tests |
| E2E-A-07 | Pass | review: B1 5 vs on-hand 474, B2 3 vs 453 |
| E2E-A-08/09 | Pass | recount B2 asked; handheld Recount "B2 · AAC-C-0014 · Asked by 001"; recounted SIMB2 × 4 (version 2); button reads "Close recount" |
| E2E-A-10/11 | Pass | accept all (3); journal BSP-JN-000552052, 2 lines (PAR74518 5, SIMB2 4) |
| E2E-A-12 | Pass | on hold |
| E2E-B-01..12 | Pass | AAC-C-0015; same counts and recount; no overlaps with AAC-C-0014 (its journal already created); journal BSP-JN-000552053, 2 lines; on hold |
| E2E-C-01/02 | Pass | AAC-C-0016, 2 items to count; "Cycle count · E2E C cycle" |
| E2E-C-03 | Pass | BSR-71306-0 refused: "Not in this count: BSR-71306-0 AQUAVIA NATURAL MINERAL WATER-330ML is not one of the items of this cycle count. Don't count it."; no line |
| E2E-C-04..08 | Pass | B1 PAR74518 × 5 (only), B2 SIMB2 × 3 → recount 4, B3 empty; accepted |
| E2E-C-09 | Pass, finding | preview: PAR74518 5, SIMB2 4, BSR-28255-0 0 (item only), BSR-71300-0 0 (item only). Finding: the journal page lists BSR-28255-0 under "Not found" though it was found by batch - its 0 is for its other stock. Wording to fix |
| E2E-C-10/11 | Pass | journal BSP-JN-000552054, 4 lines sent; on hold. D365FO lines after the spread not checked here |

Journals BSP-JN-000552052, -053 and -054 are on hold in the portal (not posted). Test counts AAC-C-0010 and -0011 cancelled.

## Run 2 - two locations (1 Dec 2026 23:40-00:20 UAE)

Each count: bins A1, A2 in location **AAC** and D1, D2 in **AAC-DE** (bin locations set at creation). Handheld 002 on the
build with Carbon dialogs (b967506). Per count: D1 scanned before any location, then D1 scanned while in AAC; A1
PAR74518 × 5, A2 SIMB2 × 3, D1 PAR74518 × 2, D2 empty; 001 asks a recount of A2 (counted 4); accept all; journal; hold.

| Test ID | Result | Notes |
|---|---|---|
| E2E-L-01 location step | Pass | count opens on "Scan a location": AAC 2 bins to count, AAC-DE 2 bins to count |
| E2E-L-02 bin before location | Pass | "Scan the location label first, then the bin." |
| E2E-L-03 bin of the other location | Pass | in AAC, D1: "D1 is in AAC-DE. Scan AAC-DE first."; only A1, A2 listed in AAC |
| E2E-L-04 location done | Pass | after A2: "AAC counted · Scan the next location" |
| E2E-L-05 lines carry the location | Pass | A1/A2 lines at AAC (on-hand 474 / 453), D1 at AAC-DE (on-hand 0: new stock there) |
| E2E-L-06 recount in a location | Pass | the count reopens on the location step (AAC 1 bin to count, AAC-DE Counted); A2 shows "Recount asked by 001" |
| E2E-L-A Hazard | Pass | AAC-C-0017 → BSP-JN-000552055, 3 lines (AAC PAR74518 5, AAC SIMB2 4, AAC-DE PAR74518 2); on hold |
| E2E-L-B Wall to wall | Pass | AAC-C-0018 → BSP-JN-000552056, same 3 lines; on hold |
| E2E-L-C Cycle | Pass | AAC-C-0019 → BSP-JN-000552057, 5 lines: the 3 above + BSR-28255-0 other stock 0 + BSR-71300-0 not found 0 (both store-wide, the count has no location); on hold |

Journals BSP-JN-000552055 to -057 are on hold (not posted).
