package com.d365fo.mobileops.data.sync

import com.d365fo.mobileops.data.repository.TransferListRepository
import com.d365fo.mobileops.data.repository.TransferLookupRepository
import com.d365fo.mobileops.domain.model.TransferMode
import com.d365fo.mobileops.domain.repository.OnDemandLookupRepository
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton

/** What was last saved for offline use, and whether a save is running. */
data class OfflineReadiness(
    val warehouseId: String? = null,
    val purchaseOrders: Int = 0,
    val transferOrders: Int = 0,
    /** Open counts (hazard, wall to wall, blind) whose item lists were saved. */
    val counts: Int = 0,
    val savedAt: Long? = null,
    val running: Boolean = false,
    val error: String? = null,
)

/**
 * Opens everything this warehouse's processes work from ahead of time (user, 13 Nov: "every
 * process to have full data load") - every open purchase order with its lines, every open
 * transfer order with its lines, and every open count with its items - so the offline read cache
 * holds them before the connection drops. Each lookup here is the same call
 * the receiving and transfer flows make, with the same arguments, so the saved answer is the
 * one those flows find when they look the order up offline.
 *
 * One call at a time with [PACE_MS] between them, at most once per [MIN_INTERVAL_MS] per
 * warehouse, after [SETTLE_MS] and a random delay of up to [JITTER_MS]. A fleet signing in at shift
 * start then spreads its calls instead of hitting D365FO's service protection limits all at once.
 * [MAX_PER_KIND] is only a backstop against a runaway list.
 */
@Singleton
class OfflinePrefetcher @Inject constructor(
    private val lookups: OnDemandLookupRepository,
    private val transferList: TransferListRepository,
    private val transferLookup: TransferLookupRepository,
    private val enquiry: com.d365fo.mobileops.data.repository.EnquiryRepository,
    private val binCounts: com.d365fo.mobileops.data.bincount.BinCountRepository,
    /** Only the kinds the worker's menus use (user, 3 Dec 2026), each with its own time. */
    private val active: ActiveSyncKinds,
    private val log: SyncKindLog,
    ioDispatcher: CoroutineDispatcher,
) {
    private val scope = CoroutineScope(SupervisorJob() + ioDispatcher)
    private var job: Job? = null

    private val _readiness = MutableStateFlow(OfflineReadiness())
    val readiness: StateFlow<OfflineReadiness> = _readiness.asStateFlow()

    /** Starts a save for [warehouseId] unless one ran recently or is running. */
    fun maybeRun(warehouseId: String) {
        val last = _readiness.value
        val recent = last.warehouseId == warehouseId && last.savedAt != null &&
            System.currentTimeMillis() - last.savedAt < MIN_INTERVAL_MS
        if (recent || job?.isActive == true) return
        start(warehouseId, jitter = true)
    }

    /** Saves now - the worker asked for it. */
    fun runNow(warehouseId: String) {
        if (job?.isActive == true) return
        start(warehouseId, jitter = false)
    }

    private fun start(warehouseId: String, jitter: Boolean) {
        job = scope.launch {
            // Never in the first seconds after Home opens (13 Nov, performance: 11 order lookups in a
            // row competed with what the worker opened first), then spread over the fleet as before.
            if (jitter) delay(SETTLE_MS + FleetJitter.millisUpTo(JITTER_MS))
            _readiness.value = _readiness.value.copy(running = true, error = null)
            _readiness.value = runCatching { save(warehouseId) }
                .getOrElse { e ->
                    Timber.w(e, "offline prefetch failed for %s", warehouseId)
                    _readiness.value.copy(running = false, error = e.message ?: "Could not save for offline use")
                }
        }
    }

    private suspend fun save(warehouseId: String): OfflineReadiness {
        val kinds = runCatching { active.needed() }.getOrDefault(SyncKind.entries.toSet())
        val errors = mutableListOf<String>()
        val purchaseOrders = if (SyncKind.PURCHASE_ORDERS in kinds) run(SyncKind.PURCHASE_ORDERS, warehouseId, errors) else 0
        val transferOrders = if (SyncKind.TRANSFERS in kinds) run(SyncKind.TRANSFERS, warehouseId, errors) else 0
        val counts = if (SyncKind.COUNTS in kinds) run(SyncKind.COUNTS, warehouseId, errors) else 0
        Timber.i("offline prefetch for %s (%s): %d purchase orders, %d transfer orders, %d counts", warehouseId, kinds.joinToString(), purchaseOrders, transferOrders, counts)
        return OfflineReadiness(
            warehouseId = warehouseId,
            purchaseOrders = purchaseOrders,
            transferOrders = transferOrders,
            counts = counts,
            savedAt = System.currentTimeMillis(),
            running = false,
            error = errors.firstOrNull(),
        )
    }

    /** One kind, recorded in [log]; the rows saved (or what was there, after a failure). */
    private suspend fun run(kind: SyncKind, warehouseId: String, errors: MutableList<String>): Int {
        val result = runCatching { syncKind(kind, warehouseId) }.getOrElse { Result.failure(it) }
        return result.fold(
            onSuccess = { n -> log.ok(kind, n); n },
            onFailure = { e ->
                val message = e.message ?: "Could not save for offline use"
                log.failed(kind, message)
                errors += message
                log.times(kind).rows ?: 0
            },
        )
    }

    /**
     * Saves one kind for [warehouseId] now - the data sync worker's step, and this class's own.
     * Purchase and transfer orders: the list, then every open one with its lines, as the flows ask
     * for them. Counts: the list Count > Counts opens with.
     */
    suspend fun syncKind(kind: SyncKind, warehouseId: String): Result<Int> = when (kind) {
        SyncKind.PURCHASE_ORDERS -> {
            lookups.lookupOrdersForToday(warehouseId)
            when (val open = enquiry.openOrders(warehouseId)) {
                is NetworkResult.Success -> {
                    var n = 0
                    open.data.filter { it.receivable }.take(MAX_PER_KIND).forEach { order ->
                        delay(PACE_MS)
                        if (lookups.lookupOrder(order.purchId) is NetworkResult.Success) n++
                    }
                    Result.success(n)
                }
                is NetworkResult.Error -> Result.failure(IllegalStateException(open.failure.message))
                NetworkResult.Loading -> Result.success(0)
            }
        }
        SyncKind.TRANSFERS -> when (val open = transferList.openTransferOrders(warehouseId)) {
            is NetworkResult.Success -> {
                var n = 0
                open.data.take(MAX_PER_KIND).forEach { order ->
                    delay(PACE_MS)
                    val mode = if (order.outbound) TransferMode.SHIP else TransferMode.RECEIVE
                    if (transferLookup.lookupOrder(order.transferId, mode, warehouseId) is NetworkResult.Success) n++
                }
                Result.success(n)
            }
            is NetworkResult.Error -> Result.failure(IllegalStateException(open.failure.message))
            NetworkResult.Loading -> Result.success(0)
        }
        SyncKind.COUNTS -> when (val open = binCounts.counts(warehouseId)) {
            is NetworkResult.Success -> Result.success(open.data.count { it.toCount > 0 })
            is NetworkResult.Error -> Result.failure(IllegalStateException(open.failure.message))
            NetworkResult.Loading -> Result.success(0)
        }
        SyncKind.ITEMS, SyncKind.VENDORS -> Result.success(0) // their own workers
    }

    /** One kind on its own (the Sync screen's row, the data sync worker), recorded like a full save. */
    suspend fun runKind(kind: SyncKind, warehouseId: String): Boolean {
        val errors = mutableListOf<String>()
        val n = run(kind, warehouseId, errors)
        _readiness.value = _readiness.value.let { r ->
            when (kind) {
                SyncKind.PURCHASE_ORDERS -> r.copy(purchaseOrders = n)
                SyncKind.TRANSFERS -> r.copy(transferOrders = n)
                SyncKind.COUNTS -> r.copy(counts = n)
                else -> r
            }
        }
        return errors.isEmpty()
    }

    private companion object {
        const val MAX_PER_KIND = 2_000
        const val PACE_MS = 150L
        const val MIN_INTERVAL_MS = 30 * 60 * 1000L
        const val JITTER_MS = 60_000L
        const val SETTLE_MS = 20_000L
    }
}
