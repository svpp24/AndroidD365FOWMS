package com.d365fo.mobileops.data.security

import com.d365fo.mobileops.data.demo.DemoMode
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Provider
import javax.inject.Singleton

/**
 * The customer's middleware (docs/middleware-spec.md): the only thing the app talks to. Every
 * HSMobileOps service and OData call goes through its gateway with a middleware session; the
 * device never calls D365FO directly and never holds a D365FO token (decision, 1 Dec 2026).
 *
 * The middleware comes from the device setup code ([DeviceSetupQr]). With no middleware, or no
 * session from it, a call fails - as offline when the middleware can't be reached, else as
 * authentication - and nothing goes anywhere else.
 *
 * A device deactivated in the portal gets DEVICE_INACTIVE (from /api/session here, or as a gateway
 * 403 - see [onDeviceInactive]): its local data, key and connection are removed
 * ([DeviceDeactivation]) - the point of deactivating a lost handheld.
 */
@Singleton
class MiddlewareGateway @Inject constructor(
    private val client: TokenServiceClient,
    private val connectionSettings: ConnectionSettings,
    private val deviceKey: DeviceKey,
    private val secureStore: SecureStore,
    private val deactivation: Provider<DeviceDeactivation>,
    private val scope: CoroutineScope,
) {
    private val mutex = Mutex()

    /** The session, when it ends, and the middleware + environment it was issued for. */
    private data class Held(val value: String, val expiresAtMs: Long, val target: String)

    @Volatile private var held: Held? = null

    private val config: TenantConfig get() = connectionSettings.tenant.value

    /** The middleware's address, or "" when the device has none (not set up with a setup code). */
    private fun base(): String = config.tokenServiceUrl.trim().trimEnd('/').takeIf { it.startsWith("https://") }.orEmpty()

    /** Where the HSMobileOps services are: always the gateway. "" (no client can be built) without a middleware. */
    fun servicesRoot(): String = base().takeIf { it.isNotEmpty() }?.let { "$it/api/services/" }.orEmpty()

    /** Where the OData entities are: always the gateway. "" (no client can be built) without a middleware. */
    fun odataRoot(): String = base().takeIf { it.isNotEmpty() }?.let { "$it/api/data/" }.orEmpty()

    /** Does [host] belong to the middleware? Every call the app makes must. */
    fun isMiddlewareHost(host: String): Boolean {
        val base = base()
        return base.isNotEmpty() && base.substringAfter("://").substringBefore('/').substringBefore(':').equals(host, ignoreCase = true)
    }

    /** A session for the gateway, renewed 5 minutes before it ends. */
    suspend fun session(): NetworkResult<String> {
        current()?.let { return NetworkResult.Success(it) }
        return mutex.withLock {
            current()?.let { return@withLock NetworkResult.Success(it) }
            val config = config
            val base = base()
            val demo = DemoMode.isActive
            if (base.isEmpty() || (!demo && !deviceKey.exists(config.host))) {
                return@withLock NetworkResult.Error(AppFailure.Authentication(NO_MIDDLEWARE))
            }
            val deviceId = secureStore.deviceId()
            val resource = config.resourceUrl.trimEnd('/')
            val timestamp = System.currentTimeMillis() / 1000
            val nonce = java.util.UUID.randomUUID().toString().replace("-", "")
            // Demo mode: DemoBackend answers the session, so there is no key to sign with (and
            // none is made - a demo must not touch the device's real keys).
            val signature = if (demo) {
                "demo"
            } else {
                runCatching { deviceKey.sign(config.host, TokenServiceClient.sessionText(deviceId, resource, timestamp, nonce)) }
                    .getOrElse { return@withLock NetworkResult.Error(AppFailure.Authentication("The device key could not sign: ${it.message}")) }
            }
            when (val answer = client.session(base, TokenServiceClient.TokenRequest(deviceId, resource, timestamp, nonce, signature))) {
                is TokenServiceClient.Answer.Ok -> {
                    if (answer.body.session.isBlank()) return@withLock NetworkResult.Error(AppFailure.Authentication("The middleware sent no session."))
                    held = Held(answer.body.session, System.currentTimeMillis() + answer.body.expiresIn * 1_000, target(config))
                    NetworkResult.Success(answer.body.session)
                }
                is TokenServiceClient.Answer.NoConnection -> NetworkResult.Error(AppFailure.Offline(answer.error.message ?: "no connection"))
                is TokenServiceClient.Answer.Refused -> {
                    Timber.w("middleware session refused: %s %s", answer.httpStatus, answer.code)
                    when {
                        answer.code == DEVICE_INACTIVE -> {
                            onDeviceInactive()
                            NetworkResult.Error(AppFailure.Authentication(DeviceDeactivation.MESSAGE))
                        }
                        answer.httpStatus == 429 || answer.httpStatus >= 500 ->
                            NetworkResult.Error(AppFailure.Transient(answer.message, answer.httpStatus, answer.retryAfterSeconds))
                        else -> NetworkResult.Error(AppFailure.Authentication(answer.message))
                    }
                }
            }
        }
    }

    /**
     * The middleware says D365FO deactivated this device: wipe it. Launched, never awaited - this
     * can run under the session lock or on an OkHttp thread, and the wipe first saves the unsent
     * work, which can wait on a call that is itself waiting for a session (deadlock, 15 Nov 2026:
     * refused at 18:18, nothing saved, nothing wiped).
     */
    fun onDeviceInactive() {
        held = null
        scope.launch { deactivation.get().wipe(saveFirst = false) }
    }

    /** The gateway refused the session (401), or the target changed: the next call gets a new one. */
    fun invalidate() {
        held = null
    }

    private fun target(config: TenantConfig): String =
        "${config.tokenServiceUrl.trim().trimEnd('/').lowercase()}|${config.resourceUrl.trimEnd('/').lowercase()}"

    private fun current(): String? = held?.takeIf {
        it.target == target(config) && it.expiresAtMs - System.currentTimeMillis() > RENEW_MS
    }?.value

    companion object {
        private const val RENEW_MS = 5 * 60 * 1000L
        const val DEVICE_INACTIVE = "DEVICE_INACTIVE"
        const val NO_MIDDLEWARE = "This device has no middleware. Scan a device setup code."

        private val INACTIVE_BODY = Regex("\"errorcode\"\\s*:\\s*\"DEVICE_INACTIVE\"", RegexOption.IGNORE_CASE)

        /** Whether a gateway error body is the DEVICE_INACTIVE refusal (`{"ErrorCode":"DEVICE_INACTIVE",...}`). */
        fun isDeviceInactive(body: String): Boolean = INACTIVE_BODY.containsMatchIn(body)
    }
}
