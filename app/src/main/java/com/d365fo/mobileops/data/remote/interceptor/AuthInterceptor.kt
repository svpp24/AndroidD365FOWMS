package com.d365fo.mobileops.data.remote.interceptor

import com.d365fo.mobileops.data.security.CompanyProvider
import com.d365fo.mobileops.data.security.MiddlewareGateway
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.runBlocking
import okhttp3.Interceptor
import okhttp3.Response
import javax.inject.Inject
import javax.inject.Provider
import javax.inject.Singleton

/**
 * Attaches the middleware session and the D365FO company context to every request.
 *
 * The app talks only to the customer's middleware ([MiddlewareGateway]); a request for any other
 * host is refused here, before it leaves the device - there is no direct path to D365FO.
 *
 * [runBlocking] is deliberate: OkHttp interceptors are synchronous by contract, and this
 * runs on OkHttp's own dispatcher thread, never on the main thread. The gateway serialises
 * session requests internally, so a burst of parallel calls blocks on one request rather than
 * triggering many.
 */
@Singleton
class AuthInterceptor @Inject constructor(
    private val companyProvider: CompanyProvider,
    private val gateway: Provider<MiddlewareGateway>,
) : Interceptor {

    /** When the middleware last could not be reached - see intercept. */
    @Volatile private var unreachableAt = 0L

    override fun intercept(chain: Interceptor.Chain): Response {
        val gateway = gateway.get()
        // Only the middleware: never D365FO (or anything else) directly (decision, 1 Dec 2026).
        if (!gateway.isMiddlewareHost(chain.request().url.host)) {
            throw NotAuthenticatedException(MiddlewareGateway.NO_MIDDLEWARE)
        }
        // The middleware unreachable a moment ago: fail at once for 15 s instead of every request
        // trying for a session again (calls, 10 Nov).
        if (System.currentTimeMillis() - unreachableAt < SESSION_RETRY_PAUSE_MS) {
            throw TokenUnreachableException("Can't reach the middleware - trying again shortly")
        }
        val session = runBlocking { gateway.session() }

        // Fail fast rather than sending an unauthenticated request.
        if (session !is NetworkResult.Success) {
            val failure = (session as? NetworkResult.Error)?.failure
            // No connection to the middleware: an outage, not a sign-in problem, so callers can
            // fall back to what works offline.
            if (failure is AppFailure.Offline || failure is AppFailure.Transient) {
                unreachableAt = System.currentTimeMillis()
                throw TokenUnreachableException(failure.message)
            }
            throw NotAuthenticatedException("Not signed in to D365FO (${failure?.message ?: "not signed in"})")
        }

        val request = chain.request().newBuilder().apply {
            header("Authorization", "Bearer ${session.data}")
            header("Accept", "application/json")
            header("OData-MaxVersion", "4.0")
            header("OData-Version", "4.0")
            // Legal entity. Without it D365FO resolves the user's default company, which is
            // not necessarily the one the handheld is operating in.
            companyProvider()?.let { header("X-Company", it) }
        }.build()

        val response = chain.proceed(request)

        when (response.code) {
            // The session was refused rather than merely stale: the next call gets a new one.
            401 -> gateway.invalidate()
            // D365FO deactivated this device: the gateway refuses it with DEVICE_INACTIVE.
            403 -> if (MiddlewareGateway.isDeviceInactive(runCatching { response.peekBody(PEEK_BYTES).string() }.getOrDefault(""))) {
                gateway.onDeviceInactive()
            }
        }
        return response
    }
}

/**
 * Thrown by [AuthInterceptor] when no session is available, or the request is not for the
 * middleware.
 *
 * Extends IOException because OkHttp contractually only allows an interceptor to throw
 * IOException — anything else escapes as an undeclared exception and crashes the call
 * instead of being handled. D365ErrorMapper maps it to AppFailure.Authentication.
 */
class NotAuthenticatedException(message: String) : java.io.IOException(message)

/** Thrown by [AuthInterceptor] when the middleware can't be reached for a session. */
class TokenUnreachableException(message: String) : java.io.IOException(message)

private const val SESSION_RETRY_PAUSE_MS = 15_000L
private const val PEEK_BYTES = 4_096L
