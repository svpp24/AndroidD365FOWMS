package com.d365fo.mobileops.data.push

import android.content.Context
import com.d365fo.mobileops.data.bincount.BinCountRepository
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.data.sync.SyncNotifier
import com.d365fo.mobileops.util.NetworkResult
import com.google.firebase.FirebaseApp
import com.google.firebase.FirebaseOptions
import com.google.firebase.messaging.FirebaseMessaging
import com.google.firebase.messaging.FirebaseMessagingService
import com.google.firebase.messaging.RemoteMessage
import dagger.hilt.android.AndroidEntryPoint
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton
import kotlin.coroutines.resume

// =================================================================================================
// Push: new counts, recounts, bins added, a count cancelled (user, 1 Dec 2026). The middleware
// sends through Firebase Cloud Messaging; Firebase is started here with the ids the middleware
// gives (pushConfig), not from a google-services.json, so one build serves every customer.
// Without push set up in the middleware nothing happens: Counts and Recount still read the
// counts each time they open.
// =================================================================================================

@Singleton
class PushRegistrar @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val bins: BinCountRepository,
    private val sessions: WorkerSessionRepository,
    private val secureStore: SecureStore,
    private val scope: CoroutineScope,
) {
    private val lock = Mutex()
    /** What this process registered last: token|user|store. */
    @Volatile private var registered: String? = null

    /** Registers this handheld for its store's notifications; quiet when push is off or not reachable. */
    fun registerSoon(token: String? = null) {
        scope.launch { runCatching { register(token) }.onFailure { Timber.w(it, "push: not registered") } }
    }

    private suspend fun register(knownToken: String?) = lock.withLock {
        val session = sessions.session.value ?: return@withLock
        val warehouse = session.selected?.warehouseId?.takeIf { it.isNotBlank() } ?: return@withLock
        if (!started()) {
            val config = (bins.pushConfig(context.packageName) as? NetworkResult.Success)?.data ?: return@withLock
            if (!config.enabled) {
                Timber.i("push: not set up in the middleware")
                return@withLock
            }
            FirebaseApp.initializeApp(
                context,
                FirebaseOptions.Builder()
                    .setProjectId(config.projectId)
                    .setApplicationId(config.applicationId)
                    .setApiKey(config.apiKey)
                    .setGcmSenderId(config.senderId)
                    .build(),
            )
        }
        val token = knownToken ?: fetchToken() ?: return@withLock
        // Once per app start for each token, user and store (registering is idempotent and small):
        // a token the middleware lost or dropped is back the next time the app opens, not a week later.
        val key = listOf(token, session.userName, warehouse).joinToString("|")
        if (registered == key) return@withLock
        if (bins.registerPush(warehouse, token, context.packageName) is NetworkResult.Success) {
            registered = key
            Timber.i("push: registered for %s", warehouse)
        }
    }

    private fun started(): Boolean = FirebaseApp.getApps(context).isNotEmpty()

    private suspend fun fetchToken(): String? = suspendCancellableCoroutine { cont ->
        FirebaseMessaging.getInstance().token.addOnCompleteListener { task ->
            if (!task.isSuccessful) Timber.w(task.exception, "push: no FCM token (no Google Play services?)")
            cont.resume(task.result.takeIf { task.isSuccessful })
        }
    }

}

/** What a notification tap opens - read by the navigation once the worker is signed in. */
object PendingOpen {
    const val EXTRA = "hsmo_open"
    private val _target = MutableStateFlow<String?>(null)
    /** "counts", "recount" or "count:<countId>". */
    val target: StateFlow<String?> = _target.asStateFlow()
    fun set(value: String?) { if (!value.isNullOrBlank()) _target.value = value }
    fun consume(): String? = _target.value.also { _target.value = null }
}

/**
 * The stand-by for push (plan phase 4: "the handheld also polls"): every 15 minutes, and when
 * nothing came by push, new counts and bins sent back for a recount are announced the same way.
 * What a push already announced is not announced again; the first look at a store only notes
 * what is there, so a worker signing in is not flooded.
 */
@Singleton
class BinCountWatch @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val bins: BinCountRepository,
    private val sessions: WorkerSessionRepository,
    private val secureStore: SecureStore,
    private val notifier: SyncNotifier,
) {
    private fun key(warehouse: String) = "bincount_seen::${bins.company()}::${warehouse.uppercase()}"
    private fun load(warehouse: String): MutableSet<String>? =
        secureStore.getString(key(warehouse))?.split(',')?.filter { it.isNotBlank() }?.toMutableSet()
    private fun save(warehouse: String, seen: Set<String>) = secureStore.putString(key(warehouse), seen.joinToString(","))

    /** A push arrived: the poll will not announce it again. */
    fun markSeen(warehouse: String, kind: String, countId: String, binsCsv: String) {
        if (warehouse.isBlank() || countId.isBlank()) return
        val seen = load(warehouse) ?: mutableSetOf()
        when (kind) {
            "count" -> seen += "C|${countId.uppercase()}"
            "recount" -> binsCsv.split(',').filter { it.isNotBlank() }.forEach { seen += "R|${countId.uppercase()}|${it.uppercase()}" }
        }
        save(warehouse, seen)
    }

    fun schedule() {
        androidx.work.WorkManager.getInstance(context).enqueueUniquePeriodicWork(
            "bin-count-watch",
            androidx.work.ExistingPeriodicWorkPolicy.KEEP,
            androidx.work.PeriodicWorkRequestBuilder<BinCountWatchWorker>(15, java.util.concurrent.TimeUnit.MINUTES)
                .setConstraints(androidx.work.Constraints.Builder().setRequiredNetworkType(androidx.work.NetworkType.CONNECTED).build())
                .build(),
        )
    }

    /** One look at the signed-in worker's store. Answers how many were announced. */
    suspend fun check(): Int {
        val warehouse = sessions.session.value?.selected?.warehouseId?.takeIf { it.isNotBlank() } ?: return 0
        val counts = (bins.counts(warehouse) as? NetworkResult.Success)?.data ?: return 0
        val recounts = (bins.recounts(warehouse) as? NetworkResult.Success)?.data ?: return 0
        val now = counts.filter { it.toCount > 0 }.map { "C|${it.countId.uppercase()}" }.toSet() +
            recounts.map { "R|${it.countId.uppercase()}|${it.binId.uppercase()}" }
        val seen = load(warehouse)
        // Only what is still there is remembered: a bin sent back again later is new again.
        save(warehouse, now)
        if (seen == null) return 0 // the first look at this store: nothing announced
        var told = 0
        counts.filter { it.toCount > 0 && "C|${it.countId.uppercase()}" !in seen }.forEach { c ->
            notifier.notifyCountPush(("count" + c.countId).hashCode(), "New count ${c.countId}",
                (if (c.noBins) (if (c.bins == 1) "1 location" else "${c.bins} locations") else if (c.bins == 1) "1 bin" else "${c.bins} bins") + " to count" + (if (c.description.isNotBlank()) " · ${c.description}" else ""), "count:${c.countId}")
            told++
        }
        recounts.filter { "R|${it.countId.uppercase()}|${it.binId.uppercase()}" !in seen }.groupBy { it.countId }.forEach { (countId, rows) ->
            val list = rows.map { it.binId }
            val one = if (rows.all { it.noBins }) "location" else "bin"
            val names = rows.map { it.name }
            notifier.notifyCountPush(("recount" + countId + list.joinToString(",")).hashCode(), "Recount in $countId",
                "Count " + (if (list.size == 1) "$one ${names[0]}" else if (list.size <= 4) "${one}s ${names.joinToString(", ")}" else "${list.size} ${one}s") + " again", "recount")
            told++
        }
        return told
    }
}

@androidx.hilt.work.HiltWorker
class BinCountWatchWorker @dagger.assisted.AssistedInject constructor(
    @dagger.assisted.Assisted context: Context,
    @dagger.assisted.Assisted params: androidx.work.WorkerParameters,
    private val watch: BinCountWatch,
) : androidx.work.CoroutineWorker(context, params) {
    override suspend fun doWork(): Result {
        runCatching { watch.check() }.onFailure { Timber.w(it, "count watch failed") }
        return Result.success()
    }
}

@AndroidEntryPoint
class HubMessagingService : FirebaseMessagingService() {
    @Inject lateinit var registrar: PushRegistrar
    @Inject lateinit var notifier: SyncNotifier
    @Inject lateinit var watch: BinCountWatch
    @Inject lateinit var binCounts: com.d365fo.mobileops.data.bincount.BinCountRepository

    override fun onNewToken(token: String) = registrar.registerSoon(token)

    override fun onMessageReceived(message: RemoteMessage) {
        val d = message.data
        val countId = d["countId"].orEmpty()
        watch.markSeen(d["store"].orEmpty(), d["kind"].orEmpty(), countId, d["bins"].orEmpty())
        binCounts.markChanged()
        // Every open count comes to the device now, so it can be counted offline (user, 10 Dec 2026).
        binCounts.downloadSoon()
        val open = when (d["kind"]) {
            "recount" -> "recount"
            "count" -> if (countId.isNotBlank()) "count:$countId" else "counts"
            else -> "counts"
        }
        notifier.notifyCountPush(
            id = (d["kind"].orEmpty() + countId + d["bins"].orEmpty()).hashCode(),
            title = d["title"].orEmpty().ifBlank { "Inventory hub" },
            body = d["body"].orEmpty(),
            open = open,
        )
    }
}
