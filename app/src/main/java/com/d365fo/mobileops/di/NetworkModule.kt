package com.d365fo.mobileops.di

import com.d365fo.mobileops.BuildConfig
import com.d365fo.mobileops.data.remote.interceptor.AosReachabilityInterceptor
import com.d365fo.mobileops.data.remote.interceptor.AuthInterceptor
import com.d365fo.mobileops.data.remote.interceptor.CrossCompanyInterceptor
import com.d365fo.mobileops.data.remote.interceptor.RateLimitInterceptor
import com.d365fo.mobileops.data.remote.interceptor.RetryAfterInterceptor
import com.d365fo.mobileops.data.security.CompanyProvider
import com.d365fo.mobileops.data.security.NetworkPreferences
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.util.Constants
import dagger.Module
import dagger.Provides
import dagger.hilt.InstallIn
import dagger.hilt.components.SingletonComponent
import kotlinx.serialization.json.Json
import kotlinx.serialization.modules.SerializersModule
import okhttp3.Dispatcher
import okhttp3.OkHttpClient
import timber.log.Timber
import java.util.concurrent.TimeUnit
import javax.inject.Qualifier
import javax.inject.Singleton

@Qualifier @Retention(AnnotationRetention.BINARY) annotation class AadClient

@Qualifier @Retention(AnnotationRetention.BINARY) annotation class BlobClient

@Module
@InstallIn(SingletonComponent::class)
object NetworkModule {

    @Provides
    @Singleton
    fun provideJson(): Json = Json {
        ignoreUnknownKeys = true          // D365FO entities carry far more than we request
        explicitNulls = false             // omit nulls rather than sending them to X++
        coerceInputValues = true
        isLenient = true
        encodeDefaults = true
        classDiscriminator = "type"
        serializersModule = SerializersModule { }
    }

    /**
     * Legal entity for the X-Company header and for every service request body.
     *
     * Falls back to the build's configured company. The stored value is what a device
     * registration flow would set per device; until one exists, a null here means every call
     * goes out with an empty company and the service answers "No legal entity" — which reads
     * like a broken deployment rather than like missing configuration.
     */
    @Provides
    @Singleton
    fun provideCompanyProvider(secureStore: SecureStore): CompanyProvider =
        CompanyProvider {
            secureStore.getString("worker_data_area")?.takeIf { it.isNotBlank() }
                ?: BuildConfig.D365_COMPANY.takeIf { it.isNotBlank() }
        }

    /**
     * One connection pool for every client (1 Dec 2026, app speed): the session client and the
     * gateway client share the middleware's HTTP/2 connection instead of each opening its own -
     * about a second saved per cold start on a slow link.
     */
    @Provides
    @Singleton
    fun provideConnectionPool(): okhttp3.ConnectionPool = okhttp3.ConnectionPool(5, 5, TimeUnit.MINUTES)

    @Provides
    @Singleton
    fun provideOkHttpClient(
        connectionPool: okhttp3.ConnectionPool,
        offlineReadCacheInterceptor: com.d365fo.mobileops.data.remote.interceptor.OfflineReadCacheInterceptor,
        aosReachabilityInterceptor: AosReachabilityInterceptor,
        authInterceptor: AuthInterceptor,
        rateLimitInterceptor: RateLimitInterceptor,
        retryAfterInterceptor: RetryAfterInterceptor,
        crossCompanyInterceptor: CrossCompanyInterceptor,
        networkPreferences: NetworkPreferences,
    ): OkHttpClient = OkHttpClient.Builder()
        .connectionPool(connectionPool)
        // Mirrors the semaphore in RateLimitInterceptor so OkHttp does not hold sockets
        // open for calls that are queued behind it anyway.
        .dispatcher(
            Dispatcher().apply {
                maxRequests = Constants.MAX_CONCURRENT_REQUESTS
                maxRequestsPerHost = Constants.MAX_CONCURRENT_REQUESTS
            },
        )
        // Outermost: answers a lookup from its saved copy when anything below fails to reach
        // D365FO, the token fetch and the reachability fail-fast included. See its class doc.
        .addInterceptor(offlineReadCacheInterceptor)
        // Added first so it wraps every other AOS interceptor - see its own class doc for
        // why that ordering is what makes it count one outcome per logical request.
        .addInterceptor(aosReachabilityInterceptor)
        .addInterceptor(rateLimitInterceptor)
        // Demo mode (DemoMode): answers here, from data on the device, before any token fetch.
        .addInterceptor(com.d365fo.mobileops.data.demo.DemoInterceptor)
        .addInterceptor(authInterceptor)
        .addInterceptor(retryAfterInterceptor)
        .addInterceptor(crossCompanyInterceptor)
        .addInterceptor(com.d365fo.mobileops.data.remote.interceptor.LongPostingTimeoutInterceptor)
        // Debug builds only, innermost so every interceptor above sees the failure as it would
        // see a real outage: lets offline behaviour be tested over adb - see SimulatedOutage.
        .apply { if (BuildConfig.DEBUG) addInterceptor(com.d365fo.mobileops.data.remote.interceptor.SimulatedOutage) }
        .apply { if (BuildConfig.DEBUG) addInterceptor(com.d365fo.mobileops.data.remote.interceptor.SimulatedThrottle) }
        .apply {
            // HEADERS, not BODY.
            //
            // BODY writes the whole response to logcat before the interceptor chain returns,
            // one line at a time. A 15 KB on-hand response cost **29 seconds** on the handheld
            // for a call the server answered in 117 ms — measured, not guessed: the
            // `server-timing` header said 117 ms while OkHttp reported 29494 ms for the same
            // response.
            //
            // That is not a logging overhead, it is a different application. And it is
            // invisible in an emulator on a workstation, so it survives right up until someone
            // tries the app on the device it is for.
            //
            // `server-timing` carries what a body dump was being used for anyway: where the
            // time actually went. Raise this to BODY deliberately, for one debugging session,
            // and put it back.
            //
            // The bearer token is redacted even so. It is valid for an hour against the whole
            // tenant, and logcat is readable over adb by anyone with the handheld in their
            // hands — which, in a warehouse, is everyone.
            //
            // debugHttpLoggingInterceptor itself is a debug/release source-set pair, not a
            // runtime branch here: okhttp-logging-interceptor is debugImplementation-only (see
            // build.gradle.kts), so the class isn't even on release's classpath - a plain `if`
            // referencing HttpLoggingInterceptor directly here would fail to compile release at
            // all, not just skip it at runtime.
            if (BuildConfig.ALLOW_SENSITIVE_LOGGING) {
                debugHttpLoggingInterceptor("Authorization")?.let(::addInterceptor)
            }
        }
        // Warehouse Wi-Fi roams between access points; a short connect timeout produces
        // spurious failures during a handover, and a long read timeout lets a form-letter
        // posting finish rather than being abandoned halfway through. Connect stays fixed -
        // it's about the handover, not a slow server. Read/write come from the Settings
        // "Network" picker (see NetworkPreferences) and are
        // read once here at provide-time: a changed setting takes effect on the next app
        // start, not immediately - this client is a Dagger singleton, built once.
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(networkPreferences.timeout.value.seconds, TimeUnit.SECONDS)
        .writeTimeout(networkPreferences.timeout.value.seconds, TimeUnit.SECONDS)
        .retryOnConnectionFailure(true)
        .build()
        .also { Timber.i("OkHttp client built with request timeout = ${networkPreferences.timeout.value.seconds}s") }


    /**
     * A bare client for the middleware's own endpoints (/api/register, /api/session,
     * /api/backup - see TokenServiceClient).
     *
     * Deliberately not the shared OkHttpClient: that one carries [AuthInterceptor], which
     * asks the gateway for a session — so using it to *fetch* a session would recurse
     * until the stack gave out.
     */
    @Provides
    @Singleton
    @AadClient
    fun provideAadOkHttpClient(connectionPool: okhttp3.ConnectionPool): OkHttpClient = OkHttpClient.Builder()
        .connectionPool(connectionPool)
        // Demo mode answers the session on the device (see DemoInterceptor).
        .addInterceptor(com.d365fo.mobileops.data.demo.DemoInterceptor)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .apply {
            // HEADERS, never BODY: the response *body* is the middleware session, and a
            // session in logcat is a session on every crash report and bug bundle. See the identical note on the main client
            // for why this goes through debugHttpLoggingInterceptor rather than constructing
            // HttpLoggingInterceptor directly.
            if (BuildConfig.ALLOW_SENSITIVE_LOGGING) {
                debugHttpLoggingInterceptor("Authorization")?.let(::addInterceptor)
            }
        }
        .build()

    /**
     * A bare client for Azure Blob Storage SAS URLs - the item snapshot download, see
     * `SkuSyncRepository`.
     *
     * Deliberately not the shared OkHttpClient, for the same reason as [provideAadOkHttpClient]:
     * that one carries [AuthInterceptor], which only lets requests to the middleware through.
     * The SAS token embedded in the URL's own query string is the only auth a blob request
     * needs or gets. Timeouts are
     * generous - warehouse wifi is the same wifi every other client here has to tolerate.
     */
    @Provides
    @Singleton
    @BlobClient
    fun provideBlobOkHttpClient(): OkHttpClient = OkHttpClient.Builder()
        .addInterceptor(com.d365fo.mobileops.data.demo.DemoInterceptor)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(60, TimeUnit.SECONDS)
        .writeTimeout(60, TimeUnit.SECONDS)
        .retryOnConnectionFailure(true)
        .build()

    // D365ODataApi and MobileOpsServiceApi are NOT provided here.
    //
    // They are bound in ApiModule and AppModule respectively, built from the OkHttpClient and
    // Json above. Kept apart from this module because they are the one thing that changes with
    // the tenant configured on the device — see D365RetrofitFactory in LiveApis.kt.
}
