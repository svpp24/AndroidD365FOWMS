package com.d365fo.mobileops.data.bincount

import android.content.Context
import androidx.hilt.work.HiltWorker
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import com.d365fo.mobileops.data.remote.error.D365ErrorMapper
import com.d365fo.mobileops.data.remote.interceptor.IdempotentRead
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.security.CompanyProvider
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import dagger.assisted.Assisted
import dagger.assisted.AssistedInject
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json
import retrofit2.Response
import retrofit2.http.Body
import retrofit2.http.POST
import retrofit2.http.Tag
import timber.log.Timber
import java.util.UUID
import java.util.concurrent.TimeUnit
import javax.inject.Inject
import javax.inject.Singleton

// =================================================================================================
// Bin counts made in the portal (plan phase 4). The middleware answers these itself
// (CountBinApi): the supervisor creates a count and its bins in the portal, the handheld counts
// each bin - or marks it empty - and sends it as a new version. Recounts come back the same way.
// Works offline: the count is kept on the device when it is opened, each bin's lines are a draft
// on the device, and a finished bin waits in an outbox until the middleware has it. Sending the
// same bin again is harmless - the middleware knows it by its submission id.
// =================================================================================================

/** `HSMobileOpsCountBinSvc` - answered by the middleware, never by D365FO. */
interface CountBinServiceApi {
    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/listCounts")
    suspend fun listCounts(@Body body: BinCountServiceRequest, @Tag tag: IdempotentRead = IdempotentRead): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/getCount")
    suspend fun getCount(@Body body: BinCountServiceRequest, @Tag tag: IdempotentRead = IdempotentRead): Response<BinCountServiceResponse>

    /** What this worker counted in a count, per bin (the "Items in count" enquiry); never anybody else's lines. */
    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/myLines")
    suspend fun myLines(@Body body: BinCountServiceRequest, @Tag tag: IdempotentRead = IdempotentRead): Response<BinCountServiceResponse>

    /** "Already counted?": where an item was counted today, by whom; never a quantity. */
    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/whereCounted")
    suspend fun whereCounted(@Body body: BinCountServiceRequest, @Tag tag: IdempotentRead = IdempotentRead): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/listRecounts")
    suspend fun listRecounts(@Body body: BinCountServiceRequest, @Tag tag: IdempotentRead = IdempotentRead): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/claimBin")
    suspend fun claimBin(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/submitBin")
    suspend fun submitBin(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/saveProgress")
    suspend fun saveProgress(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>

    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/releaseClaim")
    suspend fun releaseClaim(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>

    /** The Firebase ids to start push with (none secret); Enabled false when the middleware has no push set up. */
    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/pushConfig")
    suspend fun pushConfig(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>

    /** This handheld's FCM token, for the store it is signed in to. */
    @POST("HSMobileOpsServiceGroup/HSMobileOpsCountBinSvc/registerDevice")
    suspend fun registerDevice(@Body body: BinCountServiceRequest): Response<BinCountServiceResponse>
}

@Serializable
data class BinCountServiceRequest(@SerialName("_request") val request: BinCountRequestBody)

@Serializable
data class BinCountRequestBody(
    @SerialName("DataAreaId") val dataAreaId: String,
    @SerialName("UserName") val userName: String = "",
    @SerialName("WarehouseId") val warehouseId: String = "",
    @SerialName("CountId") val countId: String = "",
    @SerialName("BinId") val binId: String = "",
    @SerialName("SubmissionId") val submissionId: String = "",
    @SerialName("Empty") val empty: Boolean = false,
    @SerialName("LinesJson") val linesJson: String = "",
    /** The claim this handheld holds on the bin (claimBin's answer); blank when counted offline. */
    @SerialName("ClaimId") val claimId: String = "",
    @SerialName("FcmToken") val fcmToken: String = "",
    /** The app's package: the middleware picks the matching Firebase app id. */
    @SerialName("Package") val packageName: String = "",
    /** Where the bin was counted (the location chosen on an "All locations" count); empty bins have no lines to say it. */
    @SerialName("Location") val location: String = "",
    /** whereCounted: the item, and when today began on this handheld. */
    @SerialName("ItemId") val itemId: String = "",
    @SerialName("Since") val since: String = "",
)

/** whereCounted's answer. */
@Serializable
data class ItemSightings(
    @SerialName("Counted") val counted: List<ItemSighting> = emptyList(),
    /** Open cycle counts that still want the item. */
    @SerialName("ToCount") val toCount: List<ItemSighting> = emptyList(),
)

@Serializable
data class ItemSighting(
    @SerialName("CountId") val countId: String = "",
    @SerialName("BinId") val binId: String = "",
    @SerialName("Location") val location: String = "",
    @SerialName("NoBins") val noBins: Boolean = false,
    @SerialName("By") val by: String = "",
    @SerialName("At") val at: String? = null,
    @SerialName("InProgress") val inProgress: Boolean = false,
    /** On this handheld, not with the middleware yet. */
    val waiting: Boolean = false,
) {
    val place: String get() = if (noBins) location.trim().ifBlank { "Whole store" } else listOf(location.trim(), binId).filter { it.isNotBlank() }.joinToString(" › ")
}

/** pushConfig's answer. */
@Serializable
data class PushConfig(
    @SerialName("Enabled") val enabled: Boolean = false,
    @SerialName("ProjectId") val projectId: String = "",
    @SerialName("ApplicationId") val applicationId: String = "",
    @SerialName("ApiKey") val apiKey: String = "",
    @SerialName("SenderId") val senderId: String = "",
)

/** claimBin's answer: the bin is this worker's until submitted, left untouched, or released in the portal. */
@Serializable
data class BinClaim(
    @SerialName("BinId") val binId: String = "",
    @SerialName("ClaimedBy") val claimedBy: String = "",
    @SerialName("ClaimId") val claimId: String = "",
    /** Something was already scanned in this bin (progress sent): it can no longer be marked empty. */
    @SerialName("Scanned") val scanned: Boolean = false,
    /** The lines saved so far for this bin (user, 8 Dec 2026: carry on a bin's count on another handheld). */
    @SerialName("Lines") val lines: List<BinLineDto> = emptyList(),
    /** Those lines were saved from another handheld: this one carries on from them. */
    @SerialName("OtherDevice") val otherDevice: Boolean = false,
)

@Serializable
data class BinCountServiceResponse(
    @SerialName("Success") val success: Boolean = false,
    @SerialName("ErrorCode") val errorCode: String? = null,
    @SerialName("Message") val message: String? = null,
    @SerialName("PayloadJson") val payloadJson: String? = null,
)

/** A count of the store with work on it (listCounts). */
@Serializable
data class BinCount(
    @SerialName("CountId") val countId: String = "",
    @SerialName("Store") val store: String = "",
    /** Blind, Hazard, WallToWall or Cycle. */
    @SerialName("Type") val type: String = "",
    @SerialName("Description") val description: String = "",
    @SerialName("Location") val location: String = "",
    @SerialName("Due") val due: String = "",
    /** Counting, WaitingForRecounts or ToReview. */
    @SerialName("State") val state: String = "",
    @SerialName("Bins") val bins: Int = 0,
    @SerialName("ToCount") val toCount: Int = 0,
    @SerialName("ToRecount") val toRecount: Int = 0,
    /** Made without bins (15 Dec 2026): it is counted by location, and nothing here says "bin". */
    @SerialName("NoBins") val noBins: Boolean = false,
) {
    /** What to call [b]: the bin, or in a count without bins its location (the store when it has none). */
    fun nameOf(b: CountBin): String = if (noBins) b.location.trim().ifBlank { store }.ifBlank { b.binId } else b.binId

    val typeLabel: String get() = when (type) {
        "WallToWall" -> "Wall to wall count"
        "Hazard" -> "Hazard count"
        "Blind" -> "Blind count"
        "Cycle" -> "Cycle count"
        else -> "Count"
    }
}

/** A bin of a count, as the handheld sees it: no quantities (blind). */
@Serializable
data class CountBin(
    @SerialName("BinId") val binId: String = "",
    @SerialName("Location") val location: String = "",
    @SerialName("Description") val description: String = "",
    /** NotStarted, Counting, Counted, Empty, RecountRequested or Accepted. */
    @SerialName("State") val state: String = "",
    @SerialName("ClaimedBy") val claimedBy: String = "",
    @SerialName("RecountAskedBy") val recountAskedBy: String = "",
    @SerialName("Versions") val versions: Int = 0,
    /** The location its latest count was made in (blank before it is counted). */
    @SerialName("CountedIn") val countedIn: String = "",
    /** Sent back for these items only (19 Dec 2026); empty: the whole bin. Blind: never a quantity. */
    @SerialName("RecountItems") val recountItems: List<String> = emptyList(),
) {
    /** A bin the handheld may count now. */
    val open: Boolean get() = state == NOT_STARTED || state == COUNTING || state == RECOUNT
    val isRecount: Boolean get() = state == RECOUNT

    companion object {
        const val NOT_STARTED = "NotStarted"
        const val COUNTING = "Counting"
        const val COUNTED = "Counted"
        const val EMPTY = "Empty"
        const val RECOUNT = "RecountRequested"
        const val ACCEPTED = "Accepted"
    }
}

@Serializable
data class BinCountDetail(
    @SerialName("Count") val count: BinCount = BinCount(),
    @SerialName("BinList") val bins: List<CountBin> = emptyList(),
    /** A cycle count's items (item numbers): only these are counted. Empty for the other types. */
    @SerialName("Items") val items: List<String> = emptyList(),
    /** "All locations" with bins that have none: the store's locations, to choose one before the bins. */
    @SerialName("Locations") val storeLocations: List<String> = emptyList(),
    /** Bins assigned to other counters (15 Dec 2026): not in [bins]; only said when one is scanned. */
    @SerialName("Others") val others: List<OthersBin> = emptyList(),
)

/** A bin the supervisor gave to another counter. */
@Serializable
data class OthersBin(
    @SerialName("BinId") val binId: String = "",
    @SerialName("Location") val location: String = "",
    @SerialName("AssignedTo") val assignedTo: String = "",
    @SerialName("Open") val open: Boolean = false,
)

/** myLines: one bin as this worker counted it last (version 0 = counting it now). */
@Serializable
data class MyBinLines(
    @SerialName("BinId") val binId: String = "",
    @SerialName("Version") val version: Int = 0,
    @SerialName("InProgress") val inProgress: Boolean = false,
    @SerialName("Lines") val lines: List<MyLine> = emptyList(),
)

@Serializable
data class MyLine(
    @SerialName("ItemId") val itemId: String = "",
    @SerialName("Quantity") val quantity: Double = 0.0,
    @SerialName("UnitId") val unitId: String = "",
)

/** What this worker counted of one item in one bin. */
data class MyCounted(val binId: String, val itemId: String, val quantity: Double, val unitId: String)

/** A bin the supervisor sent back for a recount (listRecounts). */
@Serializable
data class RecountBin(
    @SerialName("CountId") val countId: String = "",
    @SerialName("BinId") val binId: String = "",
    @SerialName("Location") val location: String = "",
    @SerialName("Description") val description: String = "",
    @SerialName("RecountAskedBy") val recountAskedBy: String = "",
    /** Versions so far: the recount will be the next one. */
    @SerialName("Recount") val versions: Int = 0,
    /** Sent back for these items only (19 Dec 2026); empty: the whole bin. */
    @SerialName("RecountItems") val recountItems: List<String> = emptyList(),
    /** Of a count without bins: shown as its location. */
    @SerialName("NoBins") val noBins: Boolean = false,
) {
    val name: String get() = if (noBins) location.trim().ifBlank { "Whole store" } else binId
}

/** A line as the middleware keeps it (CountLine). */
@Serializable
data class BinLineDto(
    @SerialName("LineId") val lineId: String,
    @SerialName("ItemId") val itemId: String,
    @SerialName("ConfigId") val configId: String = "",
    @SerialName("InventSizeId") val sizeId: String = "",
    @SerialName("InventColorId") val colorId: String = "",
    @SerialName("InventStyleId") val styleId: String = "",
    @SerialName("InventBatchId") val batchId: String = "",
    @SerialName("InventSerialId") val serialId: String = "",
    @SerialName("WMSLocationId") val locationId: String = "",
    @SerialName("Quantity") val quantity: Double,
    @SerialName("UnitId") val unitId: String = "",
)

/** One line counted in a bin, kept on the device. */
@Serializable
data class BinDraftLine(
    val lineId: String,
    val itemId: String,
    val itemName: String = "",
    val configId: String = "",
    val sizeId: String = "",
    val colorId: String = "",
    val styleId: String = "",
    val batchId: String = "",
    val serialId: String = "",
    val quantity: Double,
    val unitId: String = "",
    val countedAt: Long = 0,
    /** The RFID tags in [quantity]: a tag read again is not counted again. */
    val tags: List<String> = emptyList(),
)

/** The tags counted in a bin this handheld finished, so they are not counted again from the bin beside it. */
@Serializable
data class TagsOfBin(val countId: String, val binId: String, val at: Long, val tags: List<String>)

/** The lines of one bin counted so far on this device. */
@Serializable
data class BinDraft(
    val countId: String,
    val binId: String,
    val lines: List<BinDraftLine> = emptyList(),
    /** The claim the lines were counted under. */
    val claimId: String = "",
)

/** A finished bin waiting for the middleware - or refused by it ([refused] set). */
@Serializable
data class BinSubmission(
    val submissionId: String,
    val company: String,
    val warehouseId: String,
    val userName: String,
    val countId: String,
    val binId: String,
    val location: String = "",
    val empty: Boolean = false,
    val lines: List<BinDraftLine> = emptyList(),
    val queuedAt: Long = 0,
    val attempts: Int = 0,
    val lastError: String = "",
    /** The middleware said no for good (bin removed, count cancelled): kept to tell the counter. */
    val refused: String = "",
    val wasRecount: Boolean = false,
    val claimId: String = "",
    /** The location, for a count without bins: shown instead of the bin. */
    val name: String = "",
)

@Singleton
class BinCountRepository @Inject constructor(
    private val api: CountBinServiceApi,
    private val errorMapper: D365ErrorMapper,
    private val companyProvider: CompanyProvider,
    private val secureStore: SecureStore,
    private val workerSession: WorkerSessionRepository,
    @param:ApplicationContext private val context: Context,
    private val scope: CoroutineScope,
) {
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }
    private val sendLock = Mutex()

    // Before _outbox, which reads it as it starts (see getWork).
    private val work by lazy { context.getSharedPreferences(WORK_FILE, Context.MODE_PRIVATE) }
    /** How this device counts (part E1, 18 Dec 2026): kept per device, through sign-outs. */
    private val device by lazy { context.getSharedPreferences("bin_count_device", Context.MODE_PRIVATE) }
    /** Scan each: every scan adds one, no pad. Off (the pad) until a counter switches it on here. */
    var scanEach: Boolean
        get() = device.getBoolean("scan_each", false)
        set(value) { device.edit().putBoolean("scan_each", value).apply() }
    private val _outbox = MutableStateFlow(loadOutbox())
    /** Bins finished on this device and not yet with the middleware, and those it refused. */
    val outbox: StateFlow<List<BinSubmission>> = _outbox.asStateFlow()

    private val _changed = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
    /** The store's counts changed: a bin reached the middleware, or the portal sent a push. Home reads again. */
    val changed: SharedFlow<Unit> = _changed

    fun markChanged() { _changed.tryEmit(Unit) }

    private val downloadLock = Mutex()
    private val _downloaded = MutableStateFlow<Set<String>>(emptySet())
    /**
     * The open counts whose bins, locations and items are on this device (upper case), so they can be counted
     * offline (user, 10 Dec 2026: "download all open counts on push"; a count opens only once it is here).
     */
    val downloaded: StateFlow<Set<String>> = _downloaded.asStateFlow()

    /** Marks the counts whose details are already on the device (after a restart the set starts empty). */
    fun noteDownloaded(countIds: List<String>) {
        val here = countIds.map { it.uppercase() }.filter { cachedCount(it) != null }
        if (here.isNotEmpty()) _downloaded.update { it + here }
    }

    /** Whether this count's details are on the device. */
    fun isDownloaded(countId: String): Boolean =
        countId.uppercase() in _downloaded.value || cachedCount(countId) != null

    /**
     * Downloads every open count of the store, one after another (a cycle count of 1,000 items is about 15 KB).
     * Counts already on the device are read again, so bins added or sent back show. False when not all came.
     */
    suspend fun downloadOpen(warehouseId: String): Boolean = downloadLock.withLock {
        if (warehouseId.isBlank()) return@withLock true
        noteDownloaded(cachedCounts(warehouseId).orEmpty().map { it.countId })
        val list = when (val r = counts(warehouseId)) {
            is NetworkResult.Success -> r.data
            else -> return@withLock false
        }
        var all = true
        for (c in list) {
            if (count(c.countId) is NetworkResult.Success) _downloaded.update { it + c.countId.uppercase() }
            else all = false
        }
        all
    }

    /** Downloads the open counts now, and leaves a WorkManager job to finish when the device is offline. */
    fun downloadSoon() {
        val wh = workerSession.session.value?.selected?.warehouseId.orEmpty()
        if (wh.isBlank()) return
        scope.launch { runCatching { downloadOpen(wh) }.onFailure { Timber.w(it, "count download failed") } }
        WorkManager.getInstance(context).enqueueUniqueWork(
            DOWNLOAD_WORK,
            ExistingWorkPolicy.REPLACE,
            OneTimeWorkRequestBuilder<CountDownloadWorker>()
                .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
                .setInputData(androidx.work.workDataOf(CountDownloadWorker.WAREHOUSE to wh))
                .build(),
        )
    }

    fun company(): String = companyProvider()?.takeIf { it.isNotBlank() }?.uppercase().orEmpty()
    fun userName(): String = workerSession.session.value?.userName.orEmpty()

    private fun body(
        warehouseId: String = "",
        countId: String = "",
        binId: String = "",
        company: String = company(),
        user: String = userName(),
    ) = BinCountServiceRequest(BinCountRequestBody(dataAreaId = company, userName = user, warehouseId = warehouseId, countId = countId, binId = binId))

    /** The store's counts with work on them; kept on the device for offline. */
    suspend fun counts(warehouseId: String): NetworkResult<List<BinCount>> =
        errorMapper.safeCall { api.listCounts(body(warehouseId = warehouseId)) }
            .payload(ListSerializer(BinCount.serializer()))
            .also { r -> if (r is NetworkResult.Success) put(listKey(warehouseId), json.encodeToString(ListSerializer(BinCount.serializer()), r.data)) }

    fun cachedCounts(warehouseId: String): List<BinCount>? =
        get(listKey(warehouseId))?.let { runCatching { json.decodeFromString(ListSerializer(BinCount.serializer()), it) }.getOrNull() }

    /** A count and its bins; kept on the device so it can be counted offline. */
    suspend fun count(countId: String): NetworkResult<BinCountDetail> =
        errorMapper.safeCall { api.getCount(body(countId = countId)) }
            .payload(BinCountDetail.serializer())
            .also { r -> if (r is NetworkResult.Success) saveCached(r.data) }

    fun cachedCount(countId: String): BinCountDetail? =
        get(countKey(countId))?.let { runCatching { json.decodeFromString(BinCountDetail.serializer(), it) }.getOrNull() }

    private fun saveCached(detail: BinCountDetail) = put(countKey(detail.count.countId), json.encodeToString(BinCountDetail.serializer(), detail))

    suspend fun recounts(warehouseId: String): NetworkResult<List<RecountBin>> =
        errorMapper.safeCall { api.listRecounts(body(warehouseId = warehouseId)) }
            .payload(ListSerializer(RecountBin.serializer()))

    /** The bin is this worker's now; refused with BIN_LOCKED while another worker counts it. */
    suspend fun claim(countId: String, binId: String): NetworkResult<BinClaim> =
        errorMapper.safeCall { api.claimBin(body(countId = countId, binId = binId)) }.payload(BinClaim.serializer())

    /** The lines counted so far, so the supervisor can see them - and keep them if the bin is released. */
    suspend fun saveProgress(countId: String, binId: String, claimId: String, lines: List<BinDraftLine>, location: String): NetworkResult<Unit> =
        errorMapper.safeCall {
            api.saveProgress(
                BinCountServiceRequest(
                    BinCountRequestBody(
                        dataAreaId = company(), userName = userName(), countId = countId, binId = binId, claimId = claimId,
                        linesJson = json.encodeToString(ListSerializer(BinLineDto.serializer()), lines.toDtos(location)),
                    ),
                ),
            )
        }.payload<Unit>(null)

    /** Left the bin with nothing counted: free for the others again. Best effort, in the background. */
    fun releaseClaim(countId: String, binId: String, claimId: String) {
        if (claimId.isBlank()) return
        val request = BinCountServiceRequest(BinCountRequestBody(dataAreaId = company(), userName = userName(), countId = countId, binId = binId, claimId = claimId))
        scope.launch { runCatching { errorMapper.safeCall { api.releaseClaim(request) } } }
    }

    suspend fun pushConfig(packageName: String): NetworkResult<PushConfig> =
        errorMapper.safeCall {
            api.pushConfig(BinCountServiceRequest(BinCountRequestBody(dataAreaId = company(), userName = userName(), packageName = packageName)))
        }.payload(PushConfig.serializer())

    suspend fun registerPush(warehouseId: String, token: String, packageName: String): NetworkResult<Unit> =
        errorMapper.safeCall {
            api.registerDevice(
                BinCountServiceRequest(
                    BinCountRequestBody(dataAreaId = company(), userName = userName(), warehouseId = warehouseId, fcmToken = token, packageName = packageName),
                ),
            )
        }.payload<Unit>(null)

    /**
     * What this worker counted in [countId]: the middleware's copy (when it answers), with this
     * device's bins on top - those waiting to be sent and those being counted now win for their bin.
     * Second: false when the middleware could not be read and only this device's lines are shown.
     */
    suspend fun myCounted(countId: String, bins: List<String>): Pair<List<MyCounted>, Boolean> {
        val user = userName()
        val byBin = linkedMapOf<String, List<MyCounted>>()
        val read = errorMapper.safeCall { api.myLines(body(countId = countId)) }.payload(ListSerializer(MyBinLines.serializer()))
        if (read is NetworkResult.Success) for (b in read.data) {
            byBin[b.binId.uppercase()] = b.lines.map { MyCounted(b.binId, it.itemId, it.quantity, it.unitId) }
        }
        for (sub in _outbox.value.filter { it.countId.equals(countId, true) && it.refused.isEmpty() && it.userName.equals(user, true) }) {
            byBin[sub.binId.uppercase()] = sub.lines.map { MyCounted(sub.binId, it.itemId, it.quantity, it.unitId) }
        }
        for (b in bins) draft(countId, b)?.lines?.takeIf { it.isNotEmpty() }?.let { lines ->
            byBin[b.uppercase()] = lines.map { MyCounted(b, it.itemId, it.quantity, it.unitId) }
        }
        return byBin.values.flatten() to (read is NetworkResult.Success)
    }

    /** Where [itemId] was counted since this handheld's midnight, with the bins still waiting to be sent from here on top. */
    suspend fun whereCounted(warehouseId: String, itemId: String): NetworkResult<ItemSightings> {
        val midnight = java.time.LocalDate.now().atStartOfDay(java.time.ZoneId.systemDefault()).toInstant()
        val request = body(warehouseId = warehouseId).let { it.copy(request = it.request.copy(itemId = itemId, since = midnight.toString())) }
        val read = errorMapper.safeCall { api.whereCounted(request) }.payload(ItemSightings.serializer())
        if (read !is NetworkResult.Success) return read
        val here = _outbox.value.filter { s ->
            s.refused.isEmpty() && s.warehouseId.equals(warehouseId, true) && s.queuedAt >= midnight.toEpochMilli() && s.lines.any { it.itemId.equals(itemId, true) }
        }.map {
            ItemSighting(
                it.countId, it.binId, it.name.ifBlank { it.location }, it.name.isNotBlank(), it.userName,
                java.time.Instant.ofEpochMilli(it.queuedAt).toString(), waiting = true,
            )
        }
        return NetworkResult.Success(read.data.copy(counted = here + read.data.counted))
    }

    /** Tags counted in the other bins of [countId] on this handheld: the open ones' lines and the finished ones'. */
    fun tagsElsewhere(countId: String, binId: String, bins: List<String>): Set<String> = buildSet {
        for (b in finishedTags()) if (b.countId.equals(countId, true) && !b.binId.equals(binId, true)) addAll(b.tags)
        for (b in bins) if (!b.equals(binId, true)) draft(countId, b)?.lines?.forEach { addAll(it.tags) }
    }

    private fun finishedTags(): List<TagsOfBin> =
        getWork(TAGS_KEY)?.let { runCatching { json.decodeFromString(ListSerializer(TagsOfBin.serializer()), it) }.getOrNull() }.orEmpty()

    /** Kept for two weeks; a bin counted again replaces its own. */
    private fun keepTags(countId: String, binId: String, lines: List<BinDraftLine>) {
        val old = finishedTags()
        val tags = lines.flatMap { it.tags }
        if (old.isEmpty() && tags.isEmpty()) return
        val now = System.currentTimeMillis()
        val kept = old.filter { now - it.at < TAGS_KEPT_MS && !(it.countId.equals(countId, true) && it.binId.equals(binId, true)) } +
            listOfNotNull(TagsOfBin(countId, binId, now, tags).takeIf { tags.isNotEmpty() })
        if (kept.isEmpty()) removeWork(TAGS_KEY) else putWork(TAGS_KEY, json.encodeToString(ListSerializer(TagsOfBin.serializer()), kept))
    }

    /** The supervisor released the bin: this device's lines for it go (the portal decided what to keep). */
    fun dropDraft(countId: String, binId: String) = removeWork(draftKey(countId, binId))

    fun draft(countId: String, binId: String): BinDraft? =
        getWork(draftKey(countId, binId))?.let { runCatching { json.decodeFromString(BinDraft.serializer(), it) }.getOrNull() }

    fun saveDraft(draft: BinDraft) =
        if (draft.lines.isEmpty()) removeWork(draftKey(draft.countId, draft.binId))
        else putWork(draftKey(draft.countId, draft.binId), json.encodeToString(BinDraft.serializer(), draft))

    /** Bins of [countId] with lines on this device not finished yet. */
    fun draftLines(countId: String, bins: List<String>): Map<String, Int> =
        bins.mapNotNull { b -> draft(countId, b)?.lines?.size?.takeIf { it > 0 }?.let { b to it } }.toMap()

    /**
     * The bin is finished on this device: it goes into the outbox (kept across restarts), its
     * draft is cleared, and it is sent now - or by WorkManager once there is a connection.
     */
    fun finish(countId: String, bin: CountBin, warehouseId: String, empty: Boolean, lines: List<BinDraftLine>, location: String, claimId: String = "", name: String = "") {
        val sub = BinSubmission(
            submissionId = UUID.randomUUID().toString(),
            company = company(),
            warehouseId = warehouseId,
            userName = userName(),
            countId = countId,
            binId = bin.binId,
            location = location,
            empty = empty,
            lines = if (empty) emptyList() else lines,
            queuedAt = System.currentTimeMillis(),
            wasRecount = bin.isRecount,
            claimId = claimId,
            name = name,
        )
        updateOutbox { it + sub }
        keepTags(countId, bin.binId, sub.lines)
        removeWork(draftKey(countId, bin.binId))
        sendSoon()
    }

    /** A refused bin read by the counter: gone from the list. */
    fun dismiss(submissionId: String) = updateOutbox { list -> list.filterNot { it.submissionId == submissionId } }

    /** Sends now, and leaves a WorkManager job to finish when offline. */
    fun sendSoon() {
        scope.launch { runCatching { sendPending() }.onFailure { Timber.w(it, "bin send failed") } }
        WorkManager.getInstance(context).enqueueUniqueWork(
            WORK_NAME,
            ExistingWorkPolicy.KEEP,
            OneTimeWorkRequestBuilder<BinSubmitWorker>()
                .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
                .build(),
        )
    }

    /** Sends every waiting bin. False while some could not reach the middleware (try again later). */
    suspend fun sendPending(): Boolean = sendLock.withLock {
        var allDone = true
        for (sub in _outbox.value.filter { it.refused.isEmpty() }) {
            val lines = sub.lines.toDtos(sub.location)
            val request = BinCountServiceRequest(
                BinCountRequestBody(
                    dataAreaId = sub.company, userName = sub.userName, warehouseId = sub.warehouseId, countId = sub.countId,
                    binId = sub.binId, submissionId = sub.submissionId, empty = sub.empty,
                    linesJson = if (sub.empty) "" else json.encodeToString(ListSerializer(BinLineDto.serializer()), lines),
                    claimId = sub.claimId,
                    location = sub.location,
                ),
            )
            when (val r = errorMapper.safeCall { api.submitBin(request) }.payload<Unit>(null)) {
                is NetworkResult.Success -> {
                    updateOutbox { list -> list.filterNot { it.submissionId == sub.submissionId } }
                    markSent(sub)
                }
                is NetworkResult.Error -> {
                    val code = (r.failure as? AppFailure.BusinessRule)?.d365ErrorCode
                    if (code in FINAL_CODES) {
                        updateOutbox { list -> list.map { if (it.submissionId == sub.submissionId) it.copy(refused = r.failure.message) else it } }
                    } else {
                        allDone = false
                        updateOutbox { list ->
                            list.map { if (it.submissionId == sub.submissionId) it.copy(attempts = it.attempts + 1, lastError = r.failure.message) else it }
                        }
                    }
                }
                NetworkResult.Loading -> allDone = false
            }
        }
        allDone
    }

    /** The device's copy of the count shows the bin as counted until it is read again. */
    private fun markSent(sub: BinSubmission) {
        markChanged()
        val cached = cachedCount(sub.countId) ?: return
        saveCached(
            cached.copy(
                bins = cached.bins.map {
                    if (it.binId.equals(sub.binId, ignoreCase = true)) {
                        it.copy(state = if (sub.empty) CountBin.EMPTY else CountBin.COUNTED, claimedBy = "", versions = it.versions + 1)
                    } else {
                        it
                    }
                },
            ),
        )
    }

    private fun List<BinDraftLine>.toDtos(location: String) = mapIndexed { i, l ->
        BinLineDto(
            lineId = "%05d".format(i + 1), itemId = l.itemId, configId = l.configId, sizeId = l.sizeId,
            colorId = l.colorId, styleId = l.styleId, batchId = l.batchId, serialId = l.serialId,
            locationId = location, quantity = l.quantity, unitId = l.unitId,
        )
    }

    private fun <T> NetworkResult<BinCountServiceResponse>.payload(serializer: kotlinx.serialization.KSerializer<T>?): NetworkResult<T> =
        when (this) {
            is NetworkResult.Error -> this
            NetworkResult.Loading -> NetworkResult.Error(AppFailure.Fatal("unexpected Loading"))
            is NetworkResult.Success -> if (!data.success) {
                NetworkResult.Error(
                    AppFailure.BusinessRule(data.message?.takeIf { it.isNotBlank() } ?: (data.errorCode ?: "The middleware refused."), d365ErrorCode = data.errorCode),
                )
            } else if (serializer == null) {
                @Suppress("UNCHECKED_CAST")
                NetworkResult.Success(Unit as T)
            } else {
                runCatching { json.decodeFromString(serializer, data.payloadJson.orEmpty().ifBlank { "null" }) }
                    .fold({ NetworkResult.Success(it) }, { NetworkResult.Error(AppFailure.Fatal("Unreadable answer from the middleware.", it)) })
            }
        }

    @Synchronized
    private fun updateOutbox(change: (List<BinSubmission>) -> List<BinSubmission>) {
        val next = change(_outbox.value)
        _outbox.value = next
        if (next.isEmpty()) removeWork(OUTBOX_KEY)
        else putWork(OUTBOX_KEY, json.encodeToString(ListSerializer(BinSubmission.serializer()), next))
    }

    /**
     * Counted lines not yet with the middleware - each bin's draft and the outbox - in a file of their own,
     * each write on disk before the scan goes on (user, 8 Dec 2026: "make bin draft save like the others").
     * The shared settings file wrote them a moment later, so a crash in that moment lost the last scan; a
     * small file of its own keeps the write quick. Drafts from before are still read there and moved on the next save.
     */
    private fun getWork(key: String): String? =
        runCatching { work.getString(key, null) }.getOrNull() ?: get(key)

    private fun putWork(key: String, value: String) {
        val saved = runCatching { work.edit().putString(key, value).commit() }.getOrDefault(false)
        if (!saved) { put(key, value); return } // the old place rather than nowhere
        if (get(key) != null) secureStore.remove(key)
    }

    private fun removeWork(key: String) {
        runCatching { work.edit().remove(key).commit() }
        if (get(key) != null) secureStore.remove(key)
    }

    private fun loadOutbox(): List<BinSubmission> =
        getWork(OUTBOX_KEY)?.let { runCatching { json.decodeFromString(ListSerializer(BinSubmission.serializer()), it) }.getOrNull() }.orEmpty()

    private fun get(key: String): String? = runCatching { secureStore.getString(key) }.getOrNull()
    private fun put(key: String, value: String) = secureStore.putString(key, value)
    private fun listKey(wh: String) = "bincount::list::${company()}::${wh.uppercase()}"
    private fun countKey(countId: String) = "bincount::count::${company()}::${countId.uppercase()}"
    private fun draftKey(countId: String, binId: String) = "bincount::draft::${company()}::${countId.uppercase()}::${binId.uppercase()}"

    companion object {
        private const val OUTBOX_KEY = "bincount::outbox"
        private const val TAGS_KEY = "bincount::tags"
        private const val TAGS_KEPT_MS = 14L * 24 * 60 * 60 * 1000
        private const val WORK_FILE = "bincount_work"
        const val WORK_NAME = "bin-count-submit"
        const val DOWNLOAD_WORK = "bin-count-download"

        /** Answers that will not change by sending again. */
        private val FINAL_CODES = setOf("BIN_DELETED", "BIN_RELEASED", "COUNT_CANCELLED", "NO_COUNT", "NO_LINES", "EMPTY_WITH_LINES", "BAD_LINE", "INVALID_REQUEST")
    }
}

/** Downloads the store's open counts once there is a connection (a push came, or Counts opened); retried with backoff. */
@HiltWorker
class CountDownloadWorker @AssistedInject constructor(
    @Assisted context: Context,
    @Assisted params: WorkerParameters,
    private val repository: BinCountRepository,
) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result {
        val wh = inputData.getString(WAREHOUSE).orEmpty()
        return if (runCatching { repository.downloadOpen(wh) }.getOrDefault(false)) Result.success() else Result.retry()
    }

    companion object { const val WAREHOUSE = "warehouse" }
}

/** Sends the bins waiting in the outbox once there is a connection; retried with backoff. */
@HiltWorker
class BinSubmitWorker @AssistedInject constructor(
    @Assisted context: Context,
    @Assisted params: WorkerParameters,
    private val repository: BinCountRepository,
) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result =
        if (runCatching { repository.sendPending() }.getOrDefault(false)) Result.success() else Result.retry()
}
