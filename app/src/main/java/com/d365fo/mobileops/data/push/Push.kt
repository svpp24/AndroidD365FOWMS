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
        // Once per token, user and store - and again weekly, so the middleware keeps it fresh.
        val key = listOf(token, session.userName, warehouse).joinToString("|").hashCode().toString()
        val last = secureStore.getString(KEY_REGISTERED)?.split('@')
        if (last?.getOrNull(0) == key && System.currentTimeMillis() - (last.getOrNull(1)?.toLongOrNull() ?: 0L) < WEEK_MS) return@withLock
        if (bins.registerPush(warehouse, token, context.packageName) is NetworkResult.Success) {
            secureStore.putString(KEY_REGISTERED, "$key@${System.currentTimeMillis()}")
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

    private companion object {
        const val KEY_REGISTERED = "push_registered"
        const val WEEK_MS = 7L * 24 * 60 * 60 * 1000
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

@AndroidEntryPoint
class HubMessagingService : FirebaseMessagingService() {
    @Inject lateinit var registrar: PushRegistrar
    @Inject lateinit var notifier: SyncNotifier

    override fun onNewToken(token: String) = registrar.registerSoon(token)

    override fun onMessageReceived(message: RemoteMessage) {
        val d = message.data
        val countId = d["countId"].orEmpty()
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
