package com.d365fo.mobileops.data.sync

import android.content.Context
import com.d365fo.mobileops.data.local.dao.PermissionDao
import com.d365fo.mobileops.data.repository.HandheldMenuRepository
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.domain.model.HandheldMenu
import com.d365fo.mobileops.domain.model.MenuEntry
import com.d365fo.mobileops.domain.model.WarehouseWorkflow
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton

/**
 * The kinds of data a handheld keeps (user, 3 Dec 2026): each syncs on its own times, set in the
 * portal (Data sync > Handheld data), and only when a module the worker can open uses it - a
 * handheld with only Store count keeps no vendors or orders. Same list as the middleware's
 * HandheldSync.Kinds.
 */
enum class SyncKind(
    val title: String,
    val workflows: Set<WarehouseWorkflow>,
    /** Items only: a full sync apart from the changes. */
    val hasFull: Boolean,
    val defaultMinutes: Int,
    val defaultFullHours: Int = 0,
) {
    ITEMS(
        "Items and barcodes",
        setOf(
            WarehouseWorkflow.PO_RECEIVING, WarehouseWorkflow.TRANSFER_SHIP, WarehouseWorkflow.TRANSFER_RECEIVE,
            WarehouseWorkflow.INVENTORY_COUNT, WarehouseWorkflow.LOCATION_INQUIRY, WarehouseWorkflow.PO_CREATE,
            WarehouseWorkflow.TO_CREATE, WarehouseWorkflow.PO_CONFIRM, WarehouseWorkflow.PURCHASE_RETURN,
            WarehouseWorkflow.ITEMS_BY_CATEGORY, WarehouseWorkflow.PRICE_CHECK,
            WarehouseWorkflow.INVENTORY_ADJUSTMENT, WarehouseWorkflow.BOM_JOURNAL, WarehouseWorkflow.BREAKDOWN,
        ),
        hasFull = true, defaultMinutes = 120, defaultFullHours = 24,
    ),
    COUNTS("Store counts", setOf(WarehouseWorkflow.INVENTORY_COUNT), false, 15),
    VENDORS("Vendors", setOf(WarehouseWorkflow.PO_CREATE, WarehouseWorkflow.PO_CONFIRM, WarehouseWorkflow.PURCHASE_RETURN), false, 360),
    PURCHASE_ORDERS("Purchase orders", setOf(WarehouseWorkflow.PO_RECEIVING, WarehouseWorkflow.PO_OF_TODAY, WarehouseWorkflow.PO_CONFIRM), false, 30),
    TRANSFERS("Transfer orders", setOf(WarehouseWorkflow.TRANSFER_SHIP, WarehouseWorkflow.TRANSFER_RECEIVE, WarehouseWorkflow.TRANSFER_ORDERS), false, 30),
}

/** One row of the middleware's SyncPlan (every device work answer). */
@Serializable
data class SyncPlanDto(
    @SerialName("Kind") val kind: String = "",
    @SerialName("SyncMinutes") val syncMinutes: Int = 0,
    @SerialName("FullHours") val fullHours: Int = 0,
    @SerialName("FullWifiCharging") val fullWifiCharging: Boolean = true,
    /** Whether the company's menus use it at all. */
    @SerialName("Used") val used: Boolean = true,
)

/** A kind's times on this device: changes every [minutes] (0 = only when asked), full every [fullHours] (0 = none scheduled). */
data class KindSetting(val minutes: Int, val fullHours: Int, val fullWifiCharging: Boolean, val usedByCompany: Boolean, val fromPortal: Boolean)

/**
 * The portal's times per kind, kept on the device - the defaults until the middleware first sends
 * them. A change re-arms the item sync's schedule.
 */
@Singleton
class HandheldSyncPlan @Inject constructor(
    private val secureStore: SecureStore,
    private val json: Json,
    private val scheduler: dagger.Lazy<SyncScheduler>,
) {
    private val _plan = MutableStateFlow(load())
    val plan: StateFlow<Map<SyncKind, KindSetting>> = _plan.asStateFlow()

    fun of(kind: SyncKind): KindSetting = _plan.value[kind] ?: default(kind)

    fun update(rows: List<SyncPlanDto>) {
        if (rows.isEmpty()) return // an older middleware: keep what we have
        val next = merge(rows)
        if (next == _plan.value) return
        val itemsChanged = next[SyncKind.ITEMS] != _plan.value[SyncKind.ITEMS]
        _plan.value = next
        secureStore.putString(KEY, json.encodeToString(ListSerializer(SyncPlanDto.serializer()), rows))
        Timber.i("handheld sync plan: %s", next.entries.joinToString { "${it.key}=${it.value.minutes}m/${it.value.fullHours}h used=${it.value.usedByCompany}" })
        if (itemsChanged) runCatching { scheduler.get().schedulePeriodicWork() }
    }

    private fun load(): Map<SyncKind, KindSetting> = runCatching {
        merge(json.decodeFromString(ListSerializer(SyncPlanDto.serializer()), secureStore.getString(KEY) ?: return@runCatching defaults()))
    }.getOrElse { defaults() }

    private fun merge(rows: List<SyncPlanDto>): Map<SyncKind, KindSetting> = SyncKind.entries.associateWith { kind ->
        rows.firstOrNull { it.kind == kind.name }?.let { KindSetting(it.syncMinutes, it.fullHours, it.fullWifiCharging, it.used, fromPortal = true) }
            ?: default(kind)
    }

    private fun defaults() = SyncKind.entries.associateWith(::default)

    private fun default(kind: SyncKind) = KindSetting(kind.defaultMinutes, kind.defaultFullHours, true, usedByCompany = true, fromPortal = false)

    private companion object {
        const val KEY = "handheld_sync_plan"
    }
}

/** When a kind last synced on this device, and how many rows it holds. */
data class KindTimes(val lastAt: Long?, val lastFullAt: Long?, val rows: Int?, val ok: Boolean, val error: String?)

/** Each kind's last sync on this device (items: SkuSyncRepository keeps its own). */
@Singleton
class SyncKindLog @Inject constructor(@ApplicationContext context: Context) {
    private val prefs = context.getSharedPreferences("handheld_sync", Context.MODE_PRIVATE)
    private val _changed = MutableStateFlow(0L)

    /** Ticks after every record - the Sync screen reads again. */
    val changed: StateFlow<Long> = _changed.asStateFlow()

    fun times(kind: SyncKind) = KindTimes(
        lastAt = prefs.getLong("${kind.name}.at", 0L).takeIf { it > 0L },
        lastFullAt = null,
        rows = prefs.getInt("${kind.name}.rows", -1).takeIf { it >= 0 },
        ok = prefs.getBoolean("${kind.name}.ok", true),
        error = prefs.getString("${kind.name}.error", null),
    )

    fun ok(kind: SyncKind, rows: Int, now: Long = System.currentTimeMillis()) {
        prefs.edit().putLong("${kind.name}.at", now).putInt("${kind.name}.rows", rows).putBoolean("${kind.name}.ok", true).remove("${kind.name}.error").apply()
        _changed.value = now
    }

    /** A failed sync keeps the last good time, so it is due again at once. */
    fun failed(kind: SyncKind, message: String, now: Long = System.currentTimeMillis()) {
        prefs.edit().putBoolean("${kind.name}.ok", false).putString("${kind.name}.error", message).putLong("${kind.name}.tried", now).apply()
        _changed.value = now
    }

    /** Due: never synced, or [minutes] gone since the last one. A failure is tried again after 15 minutes at the soonest. */
    fun due(kind: SyncKind, minutes: Int, now: Long = System.currentTimeMillis()): Boolean {
        if (minutes <= 0) return false
        val last = prefs.getLong("${kind.name}.at", 0L)
        val tried = prefs.getLong("${kind.name}.tried", 0L)
        return now - last >= minutes * 60_000L - SLACK_MS && now - tried >= RETRY_MS - SLACK_MS
    }

    private companion object {
        /** WorkManager runs a few minutes either side: a 15-minute kind is not skipped for being 30 s early. */
        const val SLACK_MS = 60_000L
        const val RETRY_MS = 15 * 60_000L
    }
}

/**
 * The kinds of data this device should keep: the company's menus use it (the middleware's plan) and
 * a module the signed-in worker can open uses it - their handheld menu, less what Menu access and
 * the module switches take away. No worker signed in, or no menu: by the plan alone.
 */
@Singleton
class ActiveSyncKinds @Inject constructor(
    private val plan: HandheldSyncPlan,
    private val sessions: WorkerSessionRepository,
    private val menus: HandheldMenuRepository,
    private val permissions: PermissionDao,
    private val switches: ModuleSwitches,
) {
    suspend fun needed(): Set<SyncKind> {
        val byCompany = SyncKind.entries.filter { plan.of(it).usedByCompany }
        val user = sessions.session.value?.userName?.takeIf { it.isNotBlank() } ?: return byCompany.toSet()
        val rows = runCatching { permissions.observePermissions(user).first() }.getOrDefault(emptyList())
        val blocked = com.d365fo.mobileops.domain.model.blockedWorkflows(
            allowed = rows.filter { it.allowed }.map { it.workflow }.toSet(),
            hasRows = rows.isNotEmpty(),
            denied = rows.filterNot { it.allowed }.map { it.workflow }.toSet(),
        ) + switches.disabled.value.keys
        menus.load(user)
        val open = (menus.menu.value?.let(::workflowsOn) ?: WarehouseWorkflow.entries.toSet()) - blocked
        return byCompany.filter { kind -> kind.workflows.any { it in open } }.toSet()
    }

    /** Every module reachable from the menu's root. */
    private fun workflowsOn(menu: HandheldMenu): Set<WarehouseWorkflow> {
        val out = mutableSetOf<WarehouseWorkflow>()
        val seen = mutableSetOf<String>()
        fun walk(id: String) {
            if (!seen.add(id.uppercase())) return
            menu.menu(id)?.entries.orEmpty().forEach { entry ->
                when (entry) {
                    is MenuEntry.Module -> out += entry.workflow
                    is MenuEntry.SubMenu -> walk(entry.menuId)
                }
            }
        }
        walk(menu.rootId)
        return out
    }
}
