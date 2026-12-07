package com.d365fo.mobileops.data.repository

import android.os.Build
import com.d365fo.mobileops.BuildConfig
import com.d365fo.mobileops.data.remote.api.MobileOpsServiceApi
import com.d365fo.mobileops.data.remote.dto.GetLicenseRequestBody
import com.d365fo.mobileops.data.remote.dto.GetLicenseServiceRequest
import com.d365fo.mobileops.data.remote.dto.RegisterDeviceRequestBody
import com.d365fo.mobileops.data.remote.dto.RegisterDeviceServiceRequest
import com.d365fo.mobileops.data.remote.error.D365ErrorMapper
import com.d365fo.mobileops.data.security.CompanyProvider
import com.d365fo.mobileops.data.security.PlayIntegrityTokenProvider
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.data.security.license.CertificatePayload
import com.d365fo.mobileops.data.security.license.LicenseCrypto
import com.d365fo.mobileops.data.security.license.LicenseVerifyResult
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import timber.log.Timber
import java.time.Instant
import javax.inject.Inject
import javax.inject.Singleton

/** What [LicenseRepository.state] gates `AppRoot` on. */
sealed interface LicenseState {
    /** The very first check of a cold start, before anything has been decided. */
    data object Checking : LicenseState

    /** No certificate stored yet - show [com.d365fo.mobileops.presentation.auth.LicenseActivationScreen]. */
    data object NeedsActivation : LicenseState

    /** A definitive refusal - bad signature, expired, tenant/customer mismatch, device limit
     *  reached, or a genuine connectivity failure outside the offline grace period. Never
     *  recoverable by retrying the same input; the message is shown as-is, it already names
     *  the specific reason. */
    /** [code]: D365FO's (NO_LICENSE, LICENSE_EXPIRED, DEVICE_LIMIT_REACHED, LICENSE_INVALID) or
     *  this app's (OFFLINE, CLOCK) - which band and steps the license screen shows. */
    data class Blocked(val message: String, val code: String = "LICENSE_INVALID", val expiry: String? = null) : LicenseState

    /** Either a real full validation just succeeded, or a connectivity failure landed within
     *  the offline grace period of the last real success - see [LicenseRepository.GRACE_PERIOD_MS]. */
    data object Ok : LicenseState
}

/**
 * The per-launch orchestrator for the certificate-chain licensing design - see
 * `licensing/README.md` for the full chain this walks, end to end:
 *
 * 1. Re-verify the stored certificate against the compiled-in root key ([LicenseRootTrustAnchor]).
 * 2. Call `HSMobileOpsLicenseSvc/getLicense`.
 * 3. Verify the returned license's signature against the CERTIFICATE's own customer public key -
 *    never anything the server merely asserts.
 * 4. Check the license's customerId/tenantId match the certificate's, that it names this
 *    device's Entra tenant (when set up with a tenant GUID), and that it hasn't expired.
 * 5. Check neither this device's own clock nor the server's returned clock is earlier than the
 *    last trusted time this device has ever seen - a rollback in either direction is rejected.
 * 6. Call `HSMobileOpsLicenseSvc/registerDevice` - the server-enforced device-limit gate, where
 *    D365FO runs the same license checks itself (`HSMobileOpsLicense::verifyAtSignIn`).
 * 7. On full success, cache the validation for the offline grace period.
 *
 * **Only a genuine connectivity failure (steps 2 or 6 not reachable at all) falls back to the
 * grace period.** A step that ran and produced a definite answer - bad signature, expired,
 * mismatched tenant, device limit reached - is never grace-covered; see [failOrGrace] and its
 * call sites.
 */
@Singleton
class LicenseRepository @Inject constructor(
    private val service: MobileOpsServiceApi,
    private val errorMapper: D365ErrorMapper,
    private val companyProvider: CompanyProvider,
    private val secureStore: SecureStore,
    private val integrityTokenProvider: PlayIntegrityTokenProvider,
    private val connectionSettings: com.d365fo.mobileops.data.security.ConnectionSettings,
    private val expiryNotice: LicenseExpiryNotice,
) {

    private val _state = MutableStateFlow<LicenseState>(LicenseState.Checking)
    val state: StateFlow<LicenseState> = _state.asStateFlow()

    private fun company(): String =
        companyProvider()?.takeIf { it.isNotBlank() }?.lowercase().orEmpty()

    /**
     * Verifies a freshly-scanned certificate and, only on success, stores it - see
     * `LicenseActivationScreen`, the one caller. Never re-runs [validate] itself; the caller
     * does that once activation succeeds, same as any other state transition here.
     */
    fun activate(rawCertificate: String): LicenseVerifyResult<CertificatePayload> {
        val result = LicenseCrypto.verifyCertificate(rawCertificate)
        if (result is LicenseVerifyResult.Valid) {
            secureStore.setLicenseCertificate(rawCertificate)
        }
        return result
    }

    /** The full per-launch chain described in the class doc. Updates [state] and returns it. */
    suspend fun validate(): LicenseState {
        if (!com.d365fo.mobileops.BuildConfig.LICENSE_CHECK) {
            // Built with LICENSE_CHECK=false - see app/build.gradle.kts. Never for the fleet.
            Timber.w("license check skipped: this build has LICENSE_CHECK=false")
            _state.value = LicenseState.Ok
            return LicenseState.Ok
        }
        // Start-up speed (user, 2 Dec 2026: "performance test of the app and its loading time"):
        // a device whose last check passed within the offline grace period, with its certificate
        // still stored, opens at once on that result - the same trust failOrGrace already gives it
        // when D365FO can't be reached - and the live check below runs behind it. A definite
        // answer from it (blocked, expired, another tenant, device limit) still replaces Ok.
        // On a slow link the gate otherwise held the first screen 5-10 s for getLicense.
        val lastValidation = secureStore.lastLicenseValidationUtcMillis()
        val trusted = lastValidation != null && secureStore.licenseCertificate() != null &&
            (System.currentTimeMillis() - lastValidation).let { age -> age >= 0 && age < GRACE_PERIOD_MS }
        _state.value = if (trusted) LicenseState.Ok else LicenseState.Checking
        val result = runCatching { validateInternal() }
            .getOrElse {
                // "Any parse or verification exception means invalid, never fail open" - this
                // is the outermost net for anything the steps below did not already catch.
                Timber.e(it, "license validation threw")
                LicenseState.Blocked("Could not verify this app's license.")
            }
        _state.value = result
        return result
    }

    private suspend fun validateInternal(): LicenseState {
        // Step 2 first (16 Nov 2026): D365FO's answer carries the certificate from the uploaded
        // license file, so a device with none stored activates itself - no activation QR code.
        val licenseResponse = when (
            val result = errorMapper.safeCall {
                service.getLicense(GetLicenseServiceRequest(GetLicenseRequestBody(company())))
            }
        ) {
            is NetworkResult.Error ->
                return if (secureStore.licenseCertificate() == null) LicenseState.NeedsActivation else failOrGrace(result.failure.message)
            NetworkResult.Loading -> return failOrGrace("unexpected Loading")
            is NetworkResult.Success -> result.data
        }

        // A certificate from D365FO that verifies against the compiled root key replaces the
        // stored one (a renewed certificate, or the first one); anything else is ignored.
        licenseResponse.certificate?.trim()?.takeIf { it.isNotEmpty() && it != secureStore.licenseCertificate() }?.let { fromServer ->
            if (LicenseCrypto.verifyCertificate(fromServer) is LicenseVerifyResult.Valid) {
                secureStore.setLicenseCertificate(fromServer)
            }
        }
        val storedCertificate = secureStore.licenseCertificate()
            ?: return if (licenseResponse.success) LicenseState.NeedsActivation else LicenseState.Blocked(
                licenseResponse.message ?: "License not valid.",
                code = licenseResponse.errorCode?.takeIf { it.isNotBlank() } ?: "LICENSE_INVALID",
            )

        // Step 1 - a definitive local check, never grace-covered: a certificate that fails to
        // re-verify against the compiled root key means corrupted storage or tampering, not a
        // network hiccup.
        val certPayload = when (val certResult = LicenseCrypto.verifyCertificate(storedCertificate)) {
            is LicenseVerifyResult.Invalid ->
                return LicenseState.Blocked("The stored certificate is no longer valid: ${certResult.reason}. Re-activate this device.")
            is LicenseVerifyResult.Valid -> certResult.payload
        }

        if (!licenseResponse.success) {
            // A real answer from AOS (NO_LICENSE/LICENSE_INVALID/LICENSE_EXPIRED), not a
            // transport failure - never grace-covered.
            return LicenseState.Blocked(
                licenseResponse.message ?: "License not valid.",
                code = licenseResponse.errorCode?.takeIf { it.isNotBlank() } ?: "LICENSE_INVALID",
            )
        }

        val serverNow = licenseResponse.serverUtcNow?.let { runCatching { Instant.parse(it) }.getOrNull() }
            ?: return LicenseState.Blocked("The server did not return a valid clock reading.")

        // Step 5 - checked before trusting anything the license itself says, so a rolled-back
        // clock can never be used to make an already-expired license look current again.
        val lastTrusted = secureStore.lastTrustedTimeUtcMillis()
        if (lastTrusted != null) {
            val deviceNowMillis = System.currentTimeMillis()
            if (serverNow.toEpochMilli() < lastTrusted || deviceNowMillis < lastTrusted) {
                return LicenseState.Blocked("The clock moved backward on this device or D365FO.", code = "CLOCK")
            }
        }

        val rawLicense = licenseResponse.licenseKey
            ?: return LicenseState.Blocked("The server returned no license.")

        // Step 3 - verified against the CERTIFICATE's own key, never anything the response
        // itself claims about being valid.
        val licensePayload = when (val licResult = LicenseCrypto.verifyLicense(rawLicense, certPayload.customerPublicKeyXml)) {
            is LicenseVerifyResult.Invalid ->
                return LicenseState.Blocked("The license on file did not verify: ${licResult.reason}.")
            is LicenseVerifyResult.Valid -> licResult.payload
        }

        // Step 4.
        if (licensePayload.customerId != certPayload.customerId || licensePayload.tenantId != certPayload.tenantId) {
            return LicenseState.Blocked("The license on file does not match this device's certificate.")
        }

        // Step 5 - the license names the customer's Entra tenant; D365FO refuses it in any other
        // tenant. The device holds no tenant ID any more (only the middleware does), so only an
        // unbound license is refused here - D365FO's own check still applies.
        tenantMismatch(licensePayload.entraTenantId, "")?.let {
            return LicenseState.Blocked(it)
        }

        val expiry = runCatching { Instant.parse(licensePayload.expiryUtc) }.getOrNull()
            ?: return LicenseState.Blocked("The license on file has an unreadable expiry date.")
        expiryNotice.record(licensePayload.expiryUtc)
        if (serverNow.isAfter(expiry)) {
            return LicenseState.Blocked(
                "This app's license expired on ${licensePayload.expiryUtc}.",
                code = "LICENSE_EXPIRED",
                expiry = licensePayload.expiryUtc,
            )
        }

        // Step 6. The Play Integrity token is best-effort - a null here still calls registerDevice,
        // AOS just sees it as an UNVERIFIED integrity verdict rather than a reason to fail this
        // whole call. See PlayIntegrityTokenProvider's own "never throws" doc comment.
        val integrityToken = integrityTokenProvider.requestToken()
        val registerResponse = when (
            val result = errorMapper.safeCall {
                service.registerDevice(
                    RegisterDeviceServiceRequest(
                        RegisterDeviceRequestBody(
                            dataAreaId = company(),
                            deviceId = secureStore.deviceId(),
                            deviceBrand = Build.MANUFACTURER,
                            deviceModel = Build.MODEL,
                            platform = "Android",
                            platformVersion = Build.VERSION.RELEASE.orEmpty(),
                            appVersionName = BuildConfig.VERSION_NAME,
                            integrityToken = integrityToken,
                        ),
                    ),
                )
            }
        ) {
            is NetworkResult.Error -> return failOrGrace(result.failure.message)
            NetworkResult.Loading -> return failOrGrace("unexpected Loading")
            is NetworkResult.Success -> result.data
        }

        if (!registerResponse.success) {
            return LicenseState.Blocked(
                registerResponse.message ?: "This device could not be registered.",
                code = registerResponse.errorCode?.takeIf { it.isNotBlank() } ?: "LICENSE_INVALID",
            )
        }

        // Step 7.
        secureStore.setLastTrustedTimeUtcMillis(serverNow.toEpochMilli())
        secureStore.setLastLicenseValidationUtcMillis(serverNow.toEpochMilli())

        return LicenseState.Ok
    }

    /**
     * Only ever called for a transport-level failure (no HTTP answer, a timeout, offline) - see
     * the call sites, both `NetworkResult.Error`. Falls back to the last cached successful
     * validation for [GRACE_PERIOD_MS]; outside that window, or with no prior success at all,
     * the same reason is surfaced as a hard [LicenseState.Blocked].
     */
    private fun failOrGrace(reason: String?): LicenseState {
        val lastValidation = secureStore.lastLicenseValidationUtcMillis()
        if (lastValidation != null && System.currentTimeMillis() - lastValidation < GRACE_PERIOD_MS) {
            Timber.w("license check failed (%s) - within grace period, proceeding", reason)
            return LicenseState.Ok
        }
        return LicenseState.Blocked(reason ?: "Can't reach the server to check the license.", code = "OFFLINE")
    }

    private companion object {
        private val GUID = Regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$")

        /** Null when [licensed] (comma-separated tenant IDs) covers [configured]; otherwise why not. */
        fun tenantMismatch(licensed: String, configured: String): String? {
            val allowed = licensed.split(',').map { it.trim().lowercase() }.filter { it.isNotEmpty() }
            if (allowed.isEmpty()) return "This license is not bound to a Microsoft Entra tenant. Contact your administrator."
            val here = configured.trim().lowercase()
            if (!GUID.matches(here)) return null
            return if (here in allowed) null else "This license is for another Microsoft Entra tenant. Contact your administrator."
        }

        /** How long the app keeps working on the last successful validation alone, once a
         *  live check genuinely cannot be reached - see the class doc's step 7 and [failOrGrace]. */
        const val GRACE_PERIOD_MS = 72 * 60 * 60 * 1000L
    }

    /**
     * Settings > Test connection (user, 16 Nov 2026): one real call to D365FO - getLicense, a
     * pure read that works before sign-in - so the test proves sign-in AND the D365FO service,
     * not only the token.
     */
    suspend fun pingD365(): NetworkResult<Unit> =
        when (val r = errorMapper.safeCall { service.getLicense(GetLicenseServiceRequest(GetLicenseRequestBody(company()))) }) {
            is NetworkResult.Success -> NetworkResult.Success(Unit)
            is NetworkResult.Error -> r
            NetworkResult.Loading -> NetworkResult.Loading
        }
}
