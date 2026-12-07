package com.d365fo.mobileops.data.security

import com.d365fo.mobileops.BuildConfig
import com.d365fo.mobileops.data.local.D365Database
import com.d365fo.mobileops.data.repository.WorkerContextRepositoryImpl
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton

/**
 * Setting a device up with a device setup code ([DeviceSetupQr]), in order:
 * 1. the device key ([DeviceKey]) - the one already here, or a new one. Never replaced before the
 *    middleware has accepted the setup (Honor, 7 Dec 2026: a scan that couldn't reach the middleware
 *    left a working phone with a key the middleware didn't know, and sign-in stuck);
 * 2. register: the middleware checks the code with D365FO, the license and the device limit;
 * 3. the connection is saved (local data wiped when it points somewhere new) and the company set;
 * 4. a first middleware session proves the whole chain: "Device ready - N of M devices".
 */
@Singleton
class DeviceSetup @Inject constructor(
    private val client: TokenServiceClient,
    private val deviceKey: DeviceKey,
    private val secureStore: SecureStore,
    private val connectionSettings: ConnectionSettings,
    private val database: D365Database,
    private val workerContextRepository: WorkerContextRepositoryImpl,
    private val gateway: MiddlewareGateway,
    private val deactivation: DeviceDeactivation,
    private val workBackup: dagger.Lazy<com.d365fo.mobileops.data.sync.WorkBackup>,
) {
    sealed interface Result {
        data class Ready(val message: String) : Result
        data class Failed(val message: String) : Result
    }

    suspend fun setUp(read: DeviceSetupQr.Result.Ready): Result {
        val payload = read.payload
        val config = read.config
        val deviceId = secureStore.deviceId()

        val hadKey = deviceKey.exists(config.host)
        val registered = withContext(Dispatchers.Default) {
            val publicKey = deviceKey.publicKeyBase64(config.host)
            val request = TokenServiceClient.RegisterRequest(
                code = payload.code.trim().uppercase(),
                deviceId = deviceId,
                publicKey = publicKey,
                signature = deviceKey.sign(config.host, TokenServiceClient.registerText(payload.code, deviceId, publicKey)),
                deviceBrand = android.os.Build.MANUFACTURER.orEmpty(),
                deviceModel = android.os.Build.MODEL.orEmpty(),
                platform = "Android",
                platformVersion = android.os.Build.VERSION.RELEASE.orEmpty(),
                appVersionName = BuildConfig.VERSION_NAME,
                d365Url = config.resourceUrl,
                company = config.company,
            )
            client.register(config.tokenServiceUrl, request)
        }
        val answer = when (registered) {
            is TokenServiceClient.Answer.Ok -> registered.body
            is TokenServiceClient.Answer.NoConnection -> {
                Timber.w(registered.error, "device setup: middleware not reachable")
                return Result.Failed("The middleware could not be reached (${config.tokenServiceUrl}). Check the network and scan again.")
            }
            is TokenServiceClient.Answer.Refused -> {
                Timber.w("device setup: refused %s %s", registered.httpStatus, registered.code)
                // A key made for this scan only goes; one a working setup uses stays.
                if (!hadKey) deviceKey.delete(config.host)
                return Result.Failed(registered.message.ifBlank { "The setup code was refused (${registered.code})." })
            }
        }

        val hadTarget = connectionSettings.tenant.value.resourceUrl.isNotBlank()
        // A new target clears the local database below: keep its unsent work restorable first.
        if (hadTarget && connectionSettings.wouldChangeTarget(config)) workBackup.get().keepBeforeWipe()
        try {
            withContext(Dispatchers.IO) {
                val changed = connectionSettings.saveTenant(config)
                if (changed && hadTarget) database.clearAllTables()
                gateway.invalidate()
                val company = answer.company.ifBlank { config.company }
                if (company.isNotBlank()) workerContextRepository.setRegistration(personnelNumber = null, dataAreaId = company)
                deactivation.clear()
            }
        } catch (e: Exception) {
            Timber.e(e, "device setup: save failed")
            return Result.Failed("The device was registered, but the connection could not be saved: ${e.message}")
        }

        val count = if (answer.maxDevices > 0) " - ${answer.activeDevices} of ${answer.maxDevices} devices" else ""
        val session = withTimeoutOrNull(SESSION_CHECK_MS) { gateway.session() }
        return when (session) {
            is NetworkResult.Error -> Result.Failed("Device registered$count, but getting access failed: ${session.failure.message}")
            else -> Result.Ready("Device ready$count.")
        }
    }

    private companion object {
        const val SESSION_CHECK_MS = 45_000L
    }
}
