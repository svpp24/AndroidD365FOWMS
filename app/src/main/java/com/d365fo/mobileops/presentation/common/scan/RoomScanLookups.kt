package com.d365fo.mobileops.presentation.common.scan

import com.d365fo.mobileops.data.local.dao.ItemDao
import com.d365fo.mobileops.data.local.dao.LocationDao
import com.d365fo.mobileops.data.local.dao.ScannedItem
import com.d365fo.mobileops.data.local.dao.TransferOrderDao
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import javax.inject.Inject

/**
 * [ScanLookups] over the device's own Room copy of D365FO's master data - nothing here calls the
 * network, so identification works offline exactly as it does online (brief: works offline).
 *
 * Reads only through DAO queries that already exist - the redesign doesn't touch the data layer.
 * The current warehouse is the worker's selected one, read at the moment of the scan, so a
 * warehouse change takes effect on the very next scan.
 */
class RoomScanLookups @Inject constructor(
    private val itemDao: ItemDao,
    private val locationDao: LocationDao,
    private val transferOrderDao: TransferOrderDao,
    private val workerSession: WorkerSessionRepository,
) : ScanLookups {

    private val warehouseId: String? get() = workerSession.session.value?.selected?.warehouseId

    override suspend fun barcode(code: String): ScannedItem? = itemDao.resolveBarcode(code)

    override suspend fun itemNumber(code: String): ItemRef? =
        itemDao.getItem(code)?.let { ItemRef(it.itemId, it.itemName, it.active) }

    override suspend fun location(code: String): String? {
        val wh = warehouseId ?: return null
        return locationDao.find(wh, code)?.takeIf { it.active }?.locationId
    }

    // The virtual bins of journal counting are gone with it (1 Dec 2026): nothing on the device
    // is a bin any more. Portal bin counts read their bins from the count itself.
    override suspend fun bin(code: String): BinRef? = null

    override suspend fun transferDirection(transferId: String): TransferDirection? {
        val wh = warehouseId ?: return null
        val order = transferOrderDao.get(transferId)?.order ?: return null
        return when {
            order.fromWarehouseId.equals(wh, ignoreCase = true) -> TransferDirection.SHIP
            order.toWarehouseId.equals(wh, ignoreCase = true) -> TransferDirection.RECEIVE
            else -> null
        }
    }
}
