# Counting first: suggested counts, causes, accuracy and count rules: plan

Status: **17 December 2026. Parts A to D and phases 1 to 5 are built; phases 4 and 5 wait for the AOS deploy** (18 Dec: the user said to build the rest without asking, with the recommended answers below).
Mocks (sample data): `docs/mocks/portal-counting-first.html` is the current one: Overview, menu, count rules, recounts and
saved counts. `docs/mocks/portal-insights.html` is the earlier one. Where a mock and this plan differ, this plan counts; see
*Changes to the mocks*.

Parts A to D (menu, count rules, automatic recounts, saved counts) were added to this plan on the user's request, 17 December
2026. Being in the plan is not approval to build.

## Goal

- **Suggested counts:** each morning a store gets a short list of items worth counting, each with its reason. The supervisor
  starts the count with one tap. No planning screens.
- **Likely causes:** each difference shows the reason the data points to, and the next step. A person always decides.
- **Accuracy trend and graphs:** is this store's stock getting more accurate, and where does it go wrong? Per store, never per
  worker.

- **Less checking by hand:** small differences can be accepted and large ones sent back by rules the company sets. Off until
  switched on.
- **Less setting up:** a count set up once can be used again or repeat by itself.

**Portal only** (user, 17 December 2026): setting up, reviewing, suggestions, causes and graphs are not added to the handheld. Every
count reaches it as it does today, and a recount as a normal recount.

Inventory hub finds and explains; D365FO keeps the books. Nothing here adds a new document type or approval.

## What exists today

Checked in the code on 17 December 2026, not against the amount of real data.

| Piece | State |
|---|---|
| Cycle count of chosen items, with assign and release | Exists. A suggestion becomes a normal cycle count |
| Counted quantity, on-hand, unit cost per line; variance value per bin round | Exists, filled in when the review is opened |
| Time each line was counted | Exists (`CountedAt`), when the handheld sends it |
| Accept and recount | Exist **per bin**: a bin's whole round is accepted or sent back, not one item. See part B |
| Max recounts per bin | Exists (Settings > Counting), 5 unless changed |
| Who may count in a store, bins assigned to a counter | Exist |
| Saved or repeating counts, rules that decide by themselves | Missing |
| Nightly and 5-minute timers, middleware tables, portal | Exist |
| Unit factors per item | Exist in the item copy. The unit the worker picked is not kept |
| Receipts and transfers sent from handhelds, with their state | Exist (outbox): waiting, failed, done |
| Open purchase and transfer orders | Partly. Only the answers handhelds asked for, kept warm for 12 hours |
| On-hand **at the time of the count** | Missing. On-hand is read at review, so later sales look like variance |
| Results kept per item after a count ends | Missing. Only inside each count's own lines, removed 90 days after posting (clean-up setting) |
| Stock for a whole store, with value and last movement | Missing. Needs one new read from D365FO |
| Till sales not yet in D365FO | Missing. Neither the middleware nor the AOS model reads them |

## Phase 1: the right variance, and a results history

Phases 2 to 5 and parts B and C depend on this.

1. Keep the time each item was counted and compare with on-hand at that time: on-hand now, minus what was posted since.
   Sales that reach D365FO late are still missing from it; such lines are marked "sales may be pending", not treated as certain.
   **To prove first on the dev VM:** that D365FO's transactions carry a time, not only a date. If they don't, on-hand is read
   when the bin is submitted instead, one call per bin.
2. When a count's journal is posted, save one result row per item and location:
   store, date, item, category, location, quantity of the first count and of the accepted one, on-hand, unit cost, count
   type, why it was chosen, likely cause and how strong the match was.
   **No worker name in this table**, so it cannot be used to rank people.
3. Result rows have their own clean-up setting, 400 days by default, so the graphs don't lose their history with the counts.
4. Fill it once from posted counts still in the middleware. Those rows are marked "old method" and left out of the trend.

Done when: an item counted, then sold before review, shows no false variance.

**Built 18 December 2026.** D365FO's inventory transactions carry dates, not times, so the plan's second route was taken: on-hand
and cost are read straight after each bin is sent (CountService.OnHandAtCountAsync), one read at a time for the whole middleware;
the handheld waits 3 seconds at most. When D365FO is not reached then, the review reads it as before and the review marks short
items "Sales may be pending". Results: table HsmoCountResults (Counting/CountResults.cs), written when a count's journals are all
posted (in the portal or seen posted in D365FO); clean-up "Count results history", 400 days; posted counts still in the
middleware filled once by the nightly clean-up as "OldMethod". Not-found lines (counted 0) are kept without on-hand.

## Phase 2: likely causes from what the middleware holds

Worked out when the review opens, only for lines with a difference. No new D365FO service. Plain rules, no AI.

| Cause | Counted is | Rule | Match |
|---|---|---|---|
| **Receipt not posted** | Higher | A receipt of the item for this store is waiting or failed in the outbox | Strong when the quantity is the same, else Possible |
| **Transfer not received** | Higher | A transfer receipt of the item is waiting or failed in the outbox | The same |
| **Transfer not shipped** | Lower | A shipment of the item from this store is waiting or failed in the outbox | The same |
| **Wrong unit** | Either | Counted is on-hand times, or divided by, one of the item's unit factors (not 1) | Strong when exact and on-hand is not 0 |
| **Wrong location** | Either | The same stock is off by the opposite quantity at another location of the store, in this count or one open with it | Strong when equal, else Possible |
| **No cause found** | Either | None of the above | Check by hand |

- **Direction matters.** Goods that arrived but were not received make the count higher than D365FO, never lower.
- **One cause per line:** the first Strong match in the order above, else the first Possible one. The evidence is always shown.
- **Bins are not locations.** A move between bins of one D365FO location cannot make a difference, so it is never given as a cause.
- **Supervisors only.** The cause tells what D365FO expects, so a worker counting or recounting never sees it.
- **A cause never decides anything.** Only the count rules (parts B and C) do, and they look at the size of a difference, not
  its cause. The line offers the next step (open the posting, ask for a recount) or *Keep the difference*.
- The review opens as fast as today: causes are filled in after the lines, and missing ones never block it.

Done when: one made-up case per row is found on dev, and the same cases with the direction reversed are not.

**Built 18 December 2026** (Counting/Causes.cs, portal route counts/{id}/causes). The review asks for causes after its items;
each item and location shows "Likely: <cause>", strong match or possible, the evidence, and a link to the purchase orders,
transfer orders or failed postings page. Unit factors come from the item copy (getItemUnits). Wrong location looks at this count
only, not at other open counts yet. Causes are kept with the result rows when a count is posted. Checked with made-up cases in
CauseTests (each cause, and the same case reversed) and on sample data; on dev once D365FO answers (it timed out on 18 Dec).

## Phase 3: the new Overview

Overview stays the page the portal opens on and holds the five graphs. There is no separate "Stock accuracy" page.

- **Tiles:** Stock accuracy, Value of differences, Counting now (opens Counts), Items that need you (opens Review).
- **The graphs replace what Overview shows today,** the six status tiles, the list of open counts and the New count button.
  The Counts page has the list and the button already; it gets the status tiles too, so nothing is lost.
- **Before there are results** (a new customer, or the first weeks), each graph says "not enough counted" and the two counting
  tiles still work, so the page is never empty.
- "Items that need you" counts lines with a difference nobody has decided yet. With the count rules off that is every
  undecided difference.

| Figure | How it is worked out |
|---|---|
| **Accuracy** (the headline) | Items with no difference **the first time they were counted** / items counted, per store and week. A recount or an automatic accept never makes it look better |
| **Difference in value** | Sum of absolute differences x unit cost, as % of the value counted. Plus and minus do not cancel out |
| **Net difference** | The same with plus and minus, to tell loss from misplacement |

| Graph | Question it answers | Counts used |
|---|---|---|
| Stock accuracy by week, the store against all the user's stores | Are we improving? | Fair sample |
| Value of differences by likely cause; a bar opens its differences | What should we fix first? | All |
| Found more or less than D365FO, by week | Losing stock, or recording errors? | All |
| Value of differences per 100 lines, by store | Which store needs help, whatever its size? | Fair sample |
| Share of lines with a difference, by store and category | Where exactly do counts go wrong? | Fair sample |

- **Fair sample.** Suggestions pick problem items on purpose, which would make a store look worse the harder it works. So the
  headline, and every graph that compares stores or weeks, uses only wall-to-wall counts and the random items in suggestions
  (phase 5). Until phase 5 it uses wall-to-wall only. Chosen and hazard counts are shown apart. Each graph says which counts it uses.
- **Too little data is said plainly.** Under 50 items in a week: no percentage, "not enough counted".
- **On the page:** filters for store and 4, 8 or 12 weeks; this week against the 4-week average; the items with the most repeated
  differences; every graph can also be shown as a table. No currency is mixed: values are in the company's own.
- A store user sees their own stores only. No league table; stores are listed by code (see decision 4).
- **Chosen counts** includes saved counts of picked items or categories (part D).
- **Daily totals, not raw rows.** The nightly timer adds the result rows up per store, day, category and cause; the page reads
  the totals, so 2 million rows don't slow it.

**Built 18 December 2026** (Counting/CountTotals.cs, table HsmoCountTotals, portal route overview). Totals are added up
per day, store, group (fair = wall-to-wall, chosen, hazard, old), category and cause: again for the day when a count is posted,
and by the nightly clean-up (the whole history the first night, then the last two days), which also lists the items different
in 2 or more counts in the last 12 weeks. Overview shows the four tiles, the five graphs (each also as a table; the per-store
graph for portal admins only, by store code), the repeated items, and chosen and hazard counts apart. Counts has the six status
tiles. Not yet: the 1% tolerance for weighed items (results don't say which items are weighed).

## Phase 4: causes that need open orders

One new D365FO read: for one store and only the items with a difference, the open transfer and purchase order lines with their
shipped, received and remaining quantities. One call per review, nothing in parallel, measured on the dev VM before it ships.

| Cause | Added rule |
|---|---|
| **Transfer not received** | A transfer to this store is shipped and has the item still to receive |
| **Receipt not posted** | A purchase order for this store has the item still to receive, and its delivery date has come. Possible only, unless the quantity is the same |

D365FO not reached, or older than this service: the phase 2 causes still show, and the line says orders were not checked.

**Built 18 December 2026, AOS not deployed yet** (dev D365FO did not answer): X++ getOpenOrderLines on
HSMobileOpsCountJournalSvc (privilege HSMobileOpsCountJournalApi), middleware D365Counting.OpenOrderLinesAsync, rules in
Causes.FromOrders, one read per review cached 5 minutes and one at a time. Until the AOS has it, lines that are higher than
D365FO say open orders were not checked. To do on the dev VM: deploy, sync, measure the read on a large store.

## Phase 5: suggested counts

Worked out in the middleware at night, per store, from the results history and one stock read.

| Reason shown | Rule |
|---|---|
| Below zero in D365FO | On-hand < 0. Always first |
| Keeps coming out different | Different in 2 of the last 3 counts |
| High value, not counted lately | In the store's top 20% by stock value, not counted for 30 days |
| Not counted for a long time | Not counted for 90 days |
| Random check | About 1 in 5 items, picked by chance. Feeds the accuracy headline |

- **Short list:** 20 items per store per day. Not repeated if counted in the last 7 days or already in an open count.
- **The worker sees the item and where to look, never the reason or the expected quantity.** "Below zero" would give the count away.
- **Portal:** a "Suggested" tab where counts are created: items, reasons, Remove, **Start count**. Not used today: replaced
  tomorrow, nothing piles up.
- **Settings:** items per day, and on/off per store. Nothing else; the rules above are fixed until stores have used them.
- A count is never released by itself.

### The D365FO read

Item, location, on-hand and last movement for one store, from InventSum by warehouse. One store at a time, at night, nothing in
parallel. Measured on the dev VM before it ships. D365FO not reached, or older than this service: yesterday's list stays, with
its date shown; without any list the tab says why.

**Built 18 December 2026, AOS not deployed yet**: X++ getStoreStock (InventSum by store, grouped by item and location, paged by
item), Counting/Suggestions.cs, nightly timer suggestCounts at 22:20 UTC, table HsmoSuggestions, portal page Plan > Suggested
(Remove / Put back, Start count makes an unreleased cycle count by location) and the Suggested counts card in Settings > Counting
(items per day, stores; off for every store until switched on). Each item's reason is kept with the count and its results;
random checks count as fair sample. To do on the dev VM: deploy, sync, measure getStoreStock on the largest store.

## Part A: the new menu

| Group | Pages |
|---|---|
| (top) | Overview |
| **Plan** | Saved counts (part D), Hazard requests, Counters |
| **Count** | Counts |
| **Review** | To review |
| **Results** | Count log |
| **Other stock work** (folded) | Purchase orders, Transfer orders, Adjustments, BOM journals, Breakdowns, Failed postings, Feedback |
| **Setup** (folded) | Settings, Devices, Setup codes, Device health, Data sync, Data inquiry, Users, Menus and switches, Stores, Hazard API setup, Licence, System status |

- Every page of today keeps a place. Addresses stay the same, so saved links work.
- Who sees what does not change. A group with no page for the user is not shown.
- A folded group opens when one of its pages is opened. Shut, it still shows failed postings in red, or else new feedback.
- With the menu folded to icons, and in the strip on tablets and phones, a group is one button that opens in place.

**Built 17 December 2026,** without Saved counts, which joins Plan with part D. Approved by the user and put on dev the same day.

Done when: every page is reached from the new menu as an admin, a supervisor and a feedback-only user, at all screen sizes.

## Part B: count rules, accepting small differences

A card "Count rules" in Settings > Counting, **off until switched on**. With it off, everything works as today.

- **Accepted automatically only when inside BOTH limits:** the value of the difference, and the difference as % of on-hand.
- **Never automatic** when on-hand is none, below zero or could not be read, or when the item has no cost price (its value
  would look like 0).
- **Judged once every bin of the location is counted,** because D365FO keeps on-hand by location, not by bin. An item also
  waits while a bin it was counted in is out for a recount.
- **Every automatic decision is in the count log** as made by the count rules, with the limits used. It can be taken back
  until the journal is created, and a taken-back item is not decided by the rules again.
- The journal is still created, and posted, by a person.
- Changed limits apply to decisions from then on; decisions already made stay. The card shows what the limits would do to a
  count under review before they are saved.

**To design first: items, not bins.** Today a bin's whole round is accepted at once. A rule has to decide per item, and one bin
can hold an item inside the limits beside one far outside. Proposed: keep a decision per item and location beside the bins, and
treat a bin as accepted when every item in it is decided. This changes how review, Accept all and the journal read a count, so
it is the largest piece of work in this plan. Counts already open when it is deployed must carry on as they are.

Done when: at each limit, just inside is accepted and just outside is not; taking back works until the journal, not after.

## Part C: automatic recounts

Part of the same card, with its own switch, also off until switched on.

- A difference **at or over a set value** goes back for a recount, **once** per item and location. After that a person decides,
  whatever the second count says.
- **To a different counter** when the store has another one; otherwise to the same one. Never to somebody who may not count in
  that store.
- It counts towards **Max recounts per bin**. A bin that has reached it is not sent back; the item needs a person.
- **The counter sees only the bins,** never the reason, the item or the on-hand.
- A recount is by bin, so **all the bins that item was counted in go back, with everything in them.** Their other items are
  judged again with the new quantities. Several large differences in one bin make one recount, not several.
- On-hand none, below zero or not read: not sent back by the rule, it needs a person.
- The two rules must not overlap: the recount value has to be above the accept value, and Save refuses otherwise.

Done when: one item in two bins gives one recount of both bins to a second counter, and the next difference waits for a person.

**Parts B and C built 18 December 2026** (Counting/CountService.Rules.cs). Decisions are kept per item and location on the count
(RuleDecisions) beside the bins; a bin is accepted by the rules when every item in it is accepted (never an empty bin), and is
marked so. Rules run after a bin's on-hand is read at the count, after a bin is marked empty, and when a review reads on-hand.
Counts created before the rules were last saved carry on as they were. Settings > Counting has the Count rules card (portal
admins), with "Show what it would do" on a count; the review lists the decisions with Take back. Recounts go to the first other
counter of the store, else to anyone. Not yet: the 1% tolerance for weighed items.

### Part C2: automatic recounts of the item only (user, 18 Dec 2026; mock A in docs/mocks/counting-ideas.html)

Part C was built before the single-item recount (1e70986). Change the automatic recount to use it:

- The rule sends back **only the item** over the limit, in every bin it was counted in, as the supervisor's
  "Recount… everywhere" does. The counter is told "count only X in this bin"; the bins' other items keep their counts and
  their decisions, and are not judged again.
- Several items over the limit in one bin: one recount of that bin listing those items.
- Still once per item and location, still to a different counter when the store has one, and it counts towards the per-item
  recount limit (MAX_RECOUNTS), not the per-bin one.
- Optional second trigger: a **% of on-hand** beside the value, like part B (recount when either is reached). Off when empty.
- Counts already open keep whole-bin recounts.

Done when: one item over the limit in two bins gives one item recount of both bins to a second counter, the other items in
those bins stay accepted, and the item's next difference waits for a person.

### Part C3: who recounts, and the tie-breaker (user, 18 Dec 2026; mock B)

- **Setting "Recounts must be a different counter"** in the Count rules card, off until switched on. Part C already sends
  automatic recounts to another counter when the store has one; this makes it a rule for every recount, the supervisor's too:
  the counter who counted the bin is not offered its recount on the handheld, and the portal's Recount dialog says who may
  take it. A store with one counter: the setting is ignored and the dialog says so.
- **Setting "After a recount, show the counter the on-hand"**, off by default. When on, and the recount's number still
  differs, the handheld shows the on-hand once after Close recount and asks "Count again or keep N?". The answer is a third
  version of the bin. Workers stay blind today (16 Nov decision): this setting would change that, so it needs the user's yes.

Done when: with the first setting on, T01's bin is never offered to T01 for recount while T02 exists; with the second on,
the on-hand shows only after a recount that still differs.

### Part C4: reason codes on differences (user, 18 Dec 2026; mock C)

The review already sorts by variance and variance value; what is new is a reason per accepted difference.

- A list of reasons in Settings > Counting (e.g. Damaged, Theft or unknown loss, Receiving error, Sold not scanned, Wrong item
  counted), kept in the middleware. Read from D365FO's counting reason codes if the customer has them set up (to confirm which
  table), else typed in.
- In Review each item with a difference gets a Reason select; the suggested cause (Causes) preselects a reason where one fits.
  Optional at first; a switch can make it required before Accept.
- The rules (part B) accept with the reason "Within tolerance".
- The reason goes to the journal line (D365FO counting reason code, if the field is available on the journal line we write),
  to the review export, and to the results history, so Overview can show differences by reason later.

Done when: a reason chosen in Review shows in the export and on the journal line; Accept is refused without one only when the
switch is on.

Built 20 Dec 2026: list and switch in Settings > Counting (portal admins; no list, no Reason column), Reason column in Review, the
likely cause's reason offered with one click (not filled in by itself), "Within tolerance" for items the rules accepted, Excel
export, count log, results history (`DifferenceReason`). Required holds back Accept all and Create journal. Kept per item in
HsmoCountReasons. Open: the reason on D365FO's journal line, which needs the dev VM (which field, X++ change).

## Part D: saved counts

A page "Saved counts": a count set up once, with its store, what to count, bins and counters, then used again.

- **Use now,** or repeat every week (day and time) or every month (day 1 to 28 and time), in the store's own time.
- **Made as a draft** to release by hand, or **released** at once. Each saved count says which; draft unless changed.
- **No second count while the last one is still open.** That turn is skipped and said on the page, so nothing piles up.
- Pause, edit and delete. Deleting a saved count leaves the counts it made.
- Categories are worked out each time, so new items are included. Picked items the store no longer has are left out and named.
- A bin, location or counter that is gone: the count is made as a **draft** with a message, never released without it.
- The middleware was down at that time: made once when it is back, not once for each turn missed.

Done when: a weekly count is made once at its time, and not again while the first is open.

**Built 18 December 2026,** not deployed: page Plan > Saved counts (New saved count uses the New count steps, with a Schedule step
instead of Release), table HsmoSavedCounts, timer savedCounts every minute (Counting/SavedCounts.cs). Who: anyone who can make
counts in the store. A draft nobody released also counts as open. "Due after" (no due date, 4 hours to 7 days) replaces the due date.

## Part F: coverage (user, 18 Dec 2026; mock E in docs/mocks/counting-ideas.html)

Has every item in the store been counted lately? A page Plan > Coverage, for supervisors and admins, by store.

- **Target** in Settings > Counting: every item counted at least every N days (empty = page shows the figures, no target;
  suggested 90). One target for the company at first.
- **Items in a store** = the store's items in the middleware's item copy (assortment) with on-hand above zero or a count in
  the period; items with no stock and never counted are left out, so the figure is not padded by dead items.
- **Last counted** = the newest result row for the item in that store (CountResults; any count type, recounts included).
- Per store: items, counted within the target (bar and %), items due, oldest last count. Opening a store lists the due items
  by value, with their last count date.
- **"Count due"** makes a draft cycle count of the due items (never released by itself), highest value first, split into
  lists of the Suggested daily size. Suggestions' "Not counted for a long time" reason uses the same target instead of its
  fixed 90 days.
- Read once a night with the suggestions run and kept as one row per store, so the page reads no items or results live.

Done when: an item counted 91 days ago is due with a 90-day target and not due after a count today; "Count due" makes drafts
of the due items only; a store with no counts shows 0%, not an error.

## Part G: accuracy heatmap by location (user, 18 Dec 2026; mock F)

A sixth graph on Overview: where in the store do counts go wrong, and is it getting better?

- **Rows:** the store's locations (result rows already keep the location); **columns:** the weeks of the Overview filter
  (4, 8 or 12). One store at a time; with "All stores" it asks for a store.
- **Cell:** accuracy as in phase 3 (no difference the first time counted / items counted), fair sample only. Under 10 items
  counted in a cell: grey "too few", no %.
- Colour bands fixed in every scheme: 98% and over green, 95 to 98 light green, 90 to 95 yellow, 85 to 90 light red, under 85
  red. Each cell also shows the number, so it is readable without colour. Shown as a table too, like the other graphs.
- **Clicking a cell** lists that location's differences that week (item, counted, on-hand, value, cause) and offers
  "Count this location": a draft count of that location's bins (or the location, for no-bins stores).
- Locations sorted by worst accuracy over the period; at most 30 rows, the rest behind "Show all".

Done when: a location with 2 of 20 items different shows 90% yellow; a cell with 6 items shows "too few"; the click lists the
same lines the review had; "Count this location" makes a draft and nothing else.

## Part E: the counting itself on the handheld (user, 18 Dec 2026)

Chosen from other products (mock `docs/mocks/counting-ideas.html`, "The counting itself"): I1, I2, I6 and I8. Handheld only;
the middleware takes the same lines as today, so Review, recounts and journals do not change.

- **E1 Scan each (I1).** A switch on the count screen: Pad (today, the default) or Scan each. In Scan each every scan of the
  item adds its quantity and shows the running total; no pad. The pad stays one tap away to correct the total. The choice is
  remembered per device. Still blind: only what this counter has scanned is shown.
- **E2 Case barcodes (I2).** The handheld's barcode copy already has `quantityPerScan` and `unitId` (D365FO's product
  barcodes, ProductQuantity and its unit). A barcode with a quantity above 1 adds that many: "2 boxes × 12 + 5 loose = 29".
  The pad gets a "loose" field next to the boxes. When the barcode's unit is not the item's inventory unit, the quantity is
  converted with D365FO's unit conversion for the item; with no conversion the scan is refused with a message, never guessed.
- **E3 Weighed items (I6).** Scale-label barcodes (variable-measure, weight in the barcode) add the weight read from the
  label. Needs two things from the user: which D365FO setting marks a weighed item, and the label layout used by the
  customers' scales (prefix, item digits, weight digits and decimals). Until then not built.
- **E4 Next bin (I8).** After Close, the handheld offers the next bin to count: the next one in location and bin order that
  is not counted, not locked by someone else and, for workers, assigned to them or to nobody. "Back to bins" stays.
  Recount bins are not offered here; they stay under Recount.

Order: E4 and E1 first (handheld only), then E2 (unit conversion read), E3 when the answers are in.
Tests: unit tests for the total in Scan each, box × pack + loose, a unit with no conversion, and the next-bin choice
(locked, assigned to another worker, last bin); one device pass on the emulator at CHFT.

## Order of work

1. **Part A and part D** need nothing from phases 1 to 5 and can come first.
2. **Parts B and C need phase 1.** Until on-hand is compared at the time of the count, sales after counting look like
   differences, and the rules would accept or send back on wrong numbers.
3. **The new Overview needs phase 1's results history.** Until then Overview stays as it is today.

## Phase 6: use it, then tune

Two stores for four weeks. Measure: lists started, items found different per reason, and time per list. A reason that finds no
more than the random items do is removed. For causes: how often the supervisor took the suggested step. A cause that is mostly
ignored is changed or removed. For the count rules: how many decisions were taken back, and how often a recount changed the number.

## Changes to the mocks

- **Time and "likely difference" on suggestions:** left out. There is no data behind them yet.
- **Suggestions by area** ("Meat room, 14 items"): become the 20-item list of phase 5.
- **The handheld screens:** dropped, portal only. The portal's Today page would be a later plan of its own.
- **The separate "Stock accuracy" page:** its graphs are on Overview.
- **Limits of 20, 2% and 500:** sample numbers, not decided values. The fields start empty.
- **Sales not in D365 yet:** left out until it is known how each customer's till sales reach D365FO. Until then these are "No
  cause found", or "sales may be pending" (phase 1).

## Cases to test

**Counts and results:** item sold between count and review; same item in two locations; catch weight and batch items; unit
conversion; recount after acceptance; cancelled count (no result rows); journal deleted in D365FO; a journal in several parts;
2 million result rows; an older app version.

**Causes:** two causes fit one line; a receipt that failed, then posted before the review; a partly received transfer; two
transfers with the same item; on-hand 0 or below zero; an item whose units have the same factor; a weighed item; stock swapped
between three locations; order read not available.

**Graphs:** a week with no counts; a new store; one store only; a store user with no data; an item without a category or cost.

**Count rules and recounts:** exactly at each limit; on-hand none, below zero, not read; no cost price; a weighed item; one item
in two bins and in two locations; a bin added after its location was judged; a bin marked empty; two items in one bin, one
inside and one outside; taken back, then Accept all; max recounts reached; a store with one counter; rules changed while a count
is open; the last two bins sent at the same moment; a count opened before the update.

**Saved counts:** the last one still open; paused at its time; store closed or removed; its category now empty; time change; two
middleware instances at the same minute; the person who made it no longer has access.

**Suggestions:** new store with no history; store with fewer items than the list; item blocked or removed overnight; all
suggestions removed; D365FO down at night.

## Not in this plan

Worker ranking, count calendars beyond the weekly and monthly repeat of part D, ABC class set-up, approval steps, forecasts,
automatic posting, AI. Suggested counts are still released by a person; only a saved count can be set to release itself.

## Decisions for the user

1. List size: 20 items a day?
2. Accuracy counts an item as right only with no difference at all. Or allow a tolerance for weighed items?
   Recommended: 1% for weighed items, none for the rest.
3. Who may start a suggested count: supervisors only (recommended, as today), or workers too?
4. The mock ranks stores by differences; this plan said no league table. Recommended: show the graph to portal admins only,
   in store-code order.
5. Keep result rows 400 days, so this year can be compared with last? Recommended: yes.
6. Count rules: the same limits for the whole company at first, or per store? Recommended: the whole company.
7. Who may change the count rules? Recommended: portal admins only.
8. The limits themselves: accept up to which value and which %, and recount from which value?
9. Weighed items (part E3): which D365FO setting marks them, and the scale-label layout (prefix, item digits, weight digits,
   decimals)?
10. Case barcodes (part E2): if a barcode's unit has no conversion to the item's unit, refuse the scan (recommended) or ask
    the counter for the pack size?
11. Part C3: may a counter see the on-hand after a recount that still differs (the tie-breaker)? Today workers count blind.
    Recommended: no, keep it off.
12. Part C4: reasons from D365FO's counting reason codes, or a list kept in the middleware? And required before Accept?
    Recommended: D365FO's codes where set up; optional at first.
13. Part F: coverage target of 90 days for every store? Recommended: yes, one company target at first.
14. Part G: the colour bands (98 / 95 / 90 / 85 %) and the 10-item minimum per cell. Recommended: as written.

## Added 20 Dec 2026 (user: "do these three points")

- **Already counted?** (Counting > Already counted?): scan or type an item; shows where it was counted since the handheld's
  midnight, by whom, bins being counted now and open cycle counts still wanting it. Never a quantity. Needs a connection.
  Middleware operation `whereCounted`.
- **Voice entry of quantities**: a microphone on the bin count's number pad, shown where the handheld has speech recognition.
  One English number; it fills the pad and the counter still presses Set.
- **RFID counting**: on the bin count screen each SGTIN-96/198 tag counts once and goes to its item by GTIN barcode. Tags already
  read in another bin on the same handheld are skipped (kept 14 days; not shared between handhelds). Unknown tags, items not in
  the count and items that need a batch, serial or variant are reported, not counted. Set up on the device: switch on RFID input
  in the app's DataWedge profile, with intent output. Not tested on an RFID handheld yet.
