package com.d365fo.mobileops.domain.model

/**
 * The app menus (modules) an administrator allows or blocks per worker - set in D365FO on the
 * Mobile device users form, Menu access tab, and sent with sign-in. Names match HSMobileOpsModule.
 *
 * Kept as its own enum rather than reusing `Routes.RECEIVE_FLOW`/etc. (`AppNavGraph.kt`)
 * directly: those are plain strings that exist for Compose Navigation's own reasons (and are
 * deliberately not grouped into any enum today), while permission storage - Room locally, a new
 * `HSMobileOpsModule` base enum on the AOS side - needs a stable identifier of its own. Mapping
 * one to the other is a single `when` at the Home screen boundary (`HomeScreen.kt`), not
 * something every layer needs to share.
 */
enum class WarehouseWorkflow(val label: String) {
    /** Home's On-hand card (user, 13 Dec 2026): a module of the middleware's own, not a Home row. */
    ON_HAND("On-hand"),
    PO_RECEIVING("PO receiving"),
    TRANSFER_SHIP("Transfer — Ship"),
    TRANSFER_RECEIVE("Transfer — Receive"),
    INVENTORY_COUNT("Inventory count"),
    LOCATION_INQUIRY("Location enquiry"),
    PO_OF_TODAY("Purchase orders"),
    PO_LINES("PO lines"),
    TRANSFER_ORDERS("Transfer orders"),
    TRANSFERS_BY_STORE("TO's by Store"),
    PICKED_SERIALS("Picked serials"),
    PO_CREATE("PO creation"),
    TO_CREATE("TO creation"),
    PO_CONFIRM("PO confirmation"),
    PURCHASE_RETURN("Purchase return"),
    ITEMS_BY_CATEGORY("Items by category"),
    PRICE_CHECK("Price check"),
    /** An inventory adjustment (profit/loss) journal made on the handheld; a supervisor posts it (14 Dec 2026). */
    INVENTORY_ADJUSTMENT("Inventory adjustment"),
    /** A BOM journal that assembles kits; a supervisor posts it (14 Dec 2026). */
    BOM_JOURNAL("Assemble kit"),
    /** A carcass breakdown: a batch order on a breakdown formula, weights in and out; a supervisor posts it (phase 4). */
    BREAKDOWN("Breakdown"),
    ;

    /**
     * Creating orders needs an explicit allow under Menu access: no row means blocked, unlike
     * every other module (absence-means-allowed). D365FO enforces the same - see
     * HSMobileOpsOrderCreateService::mayCreate.
     */
    val requiresExplicitAllow: Boolean get() = this == PO_CREATE || this == TO_CREATE || this == PO_CONFIRM || this == PURCHASE_RETURN ||
        this == INVENTORY_ADJUSTMENT || this == BOM_JOURNAL || this == BREAKDOWN

    /**
     * On-hand is the other way round (13 Dec 2026): only a row saying not allowed blocks it, so a
     * worker whose rows predate the module (or a middleware that sends none) keeps the card.
     */
    val blockedOnlyWhenDenied: Boolean get() = this == ON_HAND
}

/**
 * The modules a worker may not use, from their Menu access rows (Mobile device users in D365FO).
 *
 * An allow list: once a worker has any rows, only the modules ticked Allowed show. A worker with
 * no rows at all keeps every normal module, so nobody loses access before an admin sets them up.
 * The order modules ([WarehouseWorkflow.requiresExplicitAllow]) always need an Allowed row.
 */
fun blockedWorkflows(
    allowed: Set<WarehouseWorkflow>,
    hasRows: Boolean,
    denied: Set<WarehouseWorkflow> = emptySet(),
): Set<WarehouseWorkflow> =
    WarehouseWorkflow.entries.filter { workflow ->
        if (workflow.blockedOnlyWhenDenied) workflow in denied
        else workflow !in allowed && (hasRows || workflow.requiresExplicitAllow)
    }.toSet()
