package com.d365fo.mobileops.data.sync.worker

import android.content.Context
import androidx.hilt.work.HiltWorker
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.sync.ActiveSyncKinds
import com.d365fo.mobileops.data.sync.HandheldSyncPlan
import com.d365fo.mobileops.data.sync.OfflinePrefetcher
import com.d365fo.mobileops.data.sync.SyncKind
import com.d365fo.mobileops.data.sync.SyncKindLog
import com.d365fo.mobileops.util.NetworkResult
import dagger.assisted.Assisted
import dagger.assisted.AssistedInject
import timber.log.Timber

/**
 * Every kind of data but items, each on its own times (user, 3 Dec 2026): one job every 15 minutes
 * (WorkManager's floor) runs the kinds that are due, one after another - a failed one does not stop
 * the rest and is tried again at the next run. Only the kinds the worker's menus use; items keep
 * their own worker ([SkuSyncWorker]), with its continuation steps.
 *
 * Asked for from the Sync screen: [KEY_KIND] names one kind, or none for all; due or not.
 */
@HiltWorker
class DataSyncWorker @AssistedInject constructor(
    @Assisted context: Context,
    @Assisted params: WorkerParameters,
    private val active: ActiveSyncKinds,
    private val plan: HandheldSyncPlan,
    private val log: SyncKindLog,
    private val prefetcher: OfflinePrefetcher,
    private val orders: OrderCreationRepository,
    private val sessions: WorkerSessionRepository,
) : CoroutineWorker(context, params) {

    override suspend fun doWork(): Result {
        val only = inputData.getString(KEY_KIND)?.let { runCatching { SyncKind.valueOf(it) }.getOrNull() }
        val asked = inputData.getBoolean(KEY_ASKED, false)
        val needed = active.needed()
        val warehouse = sessions.session.value?.selected?.warehouseId?.takeIf { it.isNotBlank() }
        val kinds = ORDER.filter { it in needed && (only == null || it == only) }
            .filter { asked || log.due(it, plan.of(it).minutes) }
        for (kind in kinds) {
            when (kind) {
                SyncKind.VENDORS -> vendors()
                else -> {
                    // Orders and counts are the store's: nothing to keep until a worker picks one.
                    if (warehouse == null) continue
                    prefetcher.runKind(kind, warehouse)
                }
            }
        }
        if (kinds.isNotEmpty()) Timber.i("data sync: %s", kinds.joinToString { "$it ${if (log.times(it).ok) "ok" else "failed"}" })
        return Result.success()
    }

    private suspend fun vendors() {
        val vendors = runCatching { orders.refreshVendors(force = true) }.getOrNull()
        val rules = runCatching { orders.refreshApprovedRules(force = true) }.getOrNull()
        when {
            vendors is NetworkResult.Success -> log.ok(SyncKind.VENDORS, vendors.data)
            vendors is NetworkResult.Error -> log.failed(SyncKind.VENDORS, vendors.failure.message)
            else -> log.failed(SyncKind.VENDORS, "Vendors could not be read")
        }
        if (rules is NetworkResult.Error) Timber.w("approved vendor rules not refreshed: %s", rules.failure.message)
    }

    companion object {
        const val KEY_KIND = "kind"
        const val KEY_ASKED = "asked"

        /** Counts first: the one a worker is waiting on mid-shift. */
        private val ORDER = listOf(SyncKind.COUNTS, SyncKind.PURCHASE_ORDERS, SyncKind.TRANSFERS, SyncKind.VENDORS)
    }
}
