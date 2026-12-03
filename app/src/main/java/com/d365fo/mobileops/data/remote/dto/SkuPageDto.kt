package com.d365fo.mobileops.data.remote.dto

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

/** HSMobileOpsSkuSvc/getSkuPage - one page of the ITEMS, BARCODES or VARIANTS feed. */
@Serializable
data class SkuPageServiceRequest(@SerialName("_request") val request: SkuPageRequestBody)

@Serializable
data class SkuPageRequestBody(
    @SerialName("DataAreaId") val dataAreaId: String,
    @SerialName("Feed") val feed: String,
    /** Resume after this key: the last ItemId (ITEMS) or RecId (BARCODES, VARIANTS). */
    @SerialName("AfterKey") val afterKey: String = "",
    /** Only rows changed since (D365FO's own clock, from ServerUtc); blank for all. */
    @SerialName("ChangedSinceUtc") val changedSinceUtc: String = "",
    @SerialName("PageSize") val pageSize: Int = 2000,
    /** The selected warehouse: one that syncs by assortment gets only its store's items. */
    @SerialName("Warehouse") val warehouse: String = "",
)

@Serializable
data class SkuPageServiceResponse(
    @SerialName("Success") val success: Boolean = false,
    @SerialName("ErrorCode") val errorCode: String = "",
    @SerialName("Message") val message: String = "",
    /** A JSON array of positional arrays - columns per feed, see HSMobileOpsSkuService::getSkuPage. */
    @SerialName("RowsJson") val rowsJson: String = "[]",
    @SerialName("RowCount") val rowCount: Int = 0,
    @SerialName("NextKey") val nextKey: String = "",
    @SerialName("HasMore") val hasMore: Boolean = false,
    @SerialName("ServerUtc") val serverUtc: String = "",
    /** Which items the answer is for: blank every item, a warehouse its store's assortment. */
    @SerialName("Scope") val scope: String = "",
)

/** HSMobileOpsSkuPageSvc/reportSync - the end of an item sync, for Mobile sync health in D365FO. */
@Serializable
data class SkuSyncReportServiceRequest(@SerialName("_request") val request: SkuSyncReportBody)

@Serializable
data class SkuSyncReportBody(
    @SerialName("DataAreaId") val dataAreaId: String,
    @SerialName("DeviceId") val deviceId: String,
    @SerialName("Warehouse") val warehouse: String = "",
    /** The items the device holds: blank every item, a warehouse its store's assortment. */
    @SerialName("Scope") val scope: String = "",
    @SerialName("Succeeded") val succeeded: Boolean,
    @SerialName("Full") val full: Boolean = false,
    @SerialName("Items") val items: Int = 0,
    @SerialName("Barcodes") val barcodes: Int = 0,
    @SerialName("Seconds") val seconds: Int = 0,
    /** Why it failed; blank when it succeeded. */
    @SerialName("Message") val message: String = "",
    @SerialName("AppVersion") val appVersion: String = "",
)

/** HSMobileOpsSkuPageSvc/heartbeat - the device's check-in, for Sync health in D365FO (16 Nov 2026). */
@Serializable
data class DeviceHeartbeatServiceRequest(@SerialName("_request") val request: DeviceHeartbeatBody)

@Serializable
data class DeviceHeartbeatBody(
    @SerialName("DataAreaId") val dataAreaId: String,
    @SerialName("DeviceId") val deviceId: String,
    @SerialName("Warehouse") val warehouse: String = "",
    @SerialName("QueuePending") val queuePending: Int = 0,
    @SerialName("QueueFailed") val queueFailed: Int = 0,
    /** How long the oldest waiting posting has waited; 0 with none waiting. */
    @SerialName("OldestQueuedSeconds") val oldestQueuedSeconds: Int = 0,
    @SerialName("AppVersion") val appVersion: String = "",
    /** Each kind of data's last and next sync on this device, as JSON (Data sync > Handheld data). */
    @SerialName("SyncKindsJson") val syncKindsJson: String = "",
)

/**
 * getSkuSnapshot's RowsJson: the company's current item snapshot (Mobile item snapshot in D365FO) -
 * each area's whole feed as one gzip file, one getSkuPage page of rows per line.
 */
@Serializable
data class SkuSnapshotManifest(
    val builtAtUtc: String = "",
    val files: List<SkuSnapshotFile> = emptyList(),
)

@Serializable
data class SkuSnapshotFile(
    /** The part's id - read with getSkuSnapshotPart. */
    val id: Long = 0L,
    /** ITEMS, BARCODES, VARIANTS or UNITS. */
    val area: String = "",
    /** An area comes in parts below D365FO's attachment size limit, listed in order. */
    val part: Int = 1,
    val bytes: Long = 0L,
    val rows: Long = 0L,
    val sha256: String = "",
)
