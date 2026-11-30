package com.d365fo.mobileops.data.security

import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton

/**
 * The customer's middleware (the token service, extended - docs/middleware-spec.md): every D365FO
 * call except item/barcode/variant sync goes through its gateway, with a middleware session
 * instead of a D365FO token.
 *
 * Only for a device set up with a device setup code (it names the token service), and only once
 * that service has answered a session request: an older token service without a gateway answers
 * 404, and then - like before the gateway was probed, or while it can't be reached at start -
 * the app calls D365FO directly, exactly as it always has. Nothing about a working device changes
 * until its middleware really is there.
 */
@Singleton
class MiddlewareGateway @Inject constructor(
    private val client: TokenServiceClient,
    private val connectionSettings: ConnectionSettings,
    private val deviceKey: DeviceKey,
    private val secureStore: SecureStore,
    scope: CoroutineScope,
) {
    private val mutex = Mutex()
    @Volatile private var session: Pair<String, Long>? = null

    /** null: not known yet (calls go to D365FO); true: route through the gateway; false: no gateway there. */
    private val _available = MutableStateFlow<Boolean?>(null)
    val available: StateFlow<Boolean?> = _available.asStateFlow()

    init {
        scope.launch {
            connectionSettings.tenant.distinctUntilChangedBy { it.tokenServiceUrl to it.resourceUrl }.collect { config ->
                session = null
                _available.value = null
                if (config.usesTokenService) {
                    val probe = session()
                    Timber.i("middleware gateway at %s: %s", config.tokenServiceUrl, if (probe is NetworkResult.Success) "on" else "off for now")
                }
            }
        }
    }

    private val config: TenantConfig get() = connectionSettings.tenant.value
    private val routed: Boolean get() = config.usesTokenService && _available.value == true

    /** Where the HSMobileOps services are: the gateway when it is there, else D365FO. */
    fun servicesRoot(): String = if (routed) "${config.tokenServiceUrl.trimEnd('/')}/api/services/" else config.servicesRoot

    /** Where the OData entities are: the gateway when it is there, else D365FO. */
    fun odataRoot(): String = if (routed) "${config.tokenServiceUrl.trimEnd('/')}/api/data/" else config.odataRoot

    /** Does [host] belong to the middleware (so the call needs a session, not a D365FO token)? */
    fun isMiddlewareHost(host: String): Boolean {
        val url = config.tokenServiceUrl
        return url.isNotBlank() && url.substringAfter("://").substringBefore('/').equals(host, ignoreCase = true)
    }

    /** A session for the gateway, renewed 5 minutes before it ends. */
    suspend fun session(): NetworkResult<String> {
        current()?.let { return NetworkResult.Success(it) }
        return mutex.withLock {
            current()?.let { return@withLock NetworkResult.Success(it) }
            val config = config
            if (!config.usesTokenService || !deviceKey.exists(config.host)) {
                return@withLock NetworkResult.Error(AppFailure.Authentication("This device has no middleware. Scan a device setup code."))
            }
            val deviceId = secureStore.deviceId()
            val resource = config.resourceUrl.trimEnd('/')
            val timestamp = System.currentTimeMillis() / 1000
            val nonce = java.util.UUID.randomUUID().toString().replace("-", "")
            val signature = runCatching { deviceKey.sign(config.host, TokenServiceClient.sessionText(deviceId, resource, timestamp, nonce)) }
                .getOrElse { return@withLock NetworkResult.Error(AppFailure.Authentication("The device key could not sign: ${it.message}")) }
            when (val answer = client.session(config.tokenServiceUrl, TokenServiceClient.TokenRequest(deviceId, resource, timestamp, nonce, signature))) {
                is TokenServiceClient.Answer.Ok -> {
                    if (answer.body.session.isBlank()) return@withLock NetworkResult.Error(AppFailure.Authentication("The middleware sent no session."))
                    session = answer.body.session to (System.currentTimeMillis() + answer.body.expiresIn * 1_000)
                    _available.value = true
                    NetworkResult.Success(answer.body.session)
                }
                is TokenServiceClient.Answer.NoConnection -> NetworkResult.Error(AppFailure.Offline(answer.error.message ?: "no connection"))
                is TokenServiceClient.Answer.Refused -> {
                    Timber.w("middleware session refused: %s %s", answer.httpStatus, answer.code)
                    // An older token service has no /api/session: stay with D365FO directly.
                    if (answer.httpStatus == 404) _available.value = false
                    when {
                        answer.httpStatus == 429 || answer.httpStatus >= 500 ->
                            NetworkResult.Error(AppFailure.Transient(answer.message, answer.httpStatus, answer.retryAfterSeconds))
                        else -> NetworkResult.Error(AppFailure.Authentication(answer.message))
                    }
                }
            }
        }
    }

    /** The gateway refused the session (401): the next call gets a new one. */
    fun invalidate() {
        session = null
    }

    private fun current(): String? = session?.takeIf { it.second - System.currentTimeMillis() > RENEW_MS }?.first

    private companion object {
        const val RENEW_MS = 5 * 60 * 1000L
    }
}
