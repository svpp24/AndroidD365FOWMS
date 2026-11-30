package com.d365fo.mobileops.data.security

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import javax.inject.Inject
import javax.inject.Singleton

/**
 * Everything needed to reach one D365FO environment - through the customer's middleware, from a
 * device setup code ([DeviceSetupQr]). The device holds no tenant, client ID or secret, and never
 * calls D365FO directly (decision, 1 Dec 2026): [resourceUrl] only names the environment the
 * middleware serves it.
 *
 * Settings saved by older builds may still hold a tenant, client IDs and secrets for a profile;
 * they are not read any more, and are removed on first start ([ConnectionSettings]).
 */
data class TenantConfig(
    val label: String = D365Environment.UAT.name,
    /** The D365FO environment, as the middleware knows it - never called directly. */
    val resourceUrl: String = "",
    /**
     * The legal entity this profile works in, from its device setup code. Blank for a profile
     * saved before profiles carried one - the device's own company setting is used then.
     */
    val company: String = "",
    /** The customer's middleware, from a device setup code ([DeviceSetupQr]): every call goes there. */
    val tokenServiceUrl: String = "",
) {
    val usesTokenService: Boolean get() = tokenServiceUrl.isNotBlank()

    val host: String get() = resourceUrl.substringAfter("://").substringBefore('/')

    /** Every field must be present before the app is allowed to go live. */
    val isComplete: Boolean get() = validationError() == null

    fun validationError(): String? = when {
        resourceUrl.isBlank() -> "Environment URL is required"
        !resourceUrl.startsWith("https://") -> "Environment URL must start with https://"
        tokenServiceUrl.isBlank() -> "Middleware address is required - scan a device setup code"
        !tokenServiceUrl.startsWith("https://") -> "Middleware address must start with https://"
        else -> null
    }
}

/**
 * Which backend the app talks to, and the credentials for it - one of possibly several saved
 * *profiles* (Dev / UAT / Prod, or any custom name a fleet wants), exactly one of which is
 * active at a time.
 *
 * Each profile is stored under its own key, keyed by [TenantConfig.label], rather than the
 * single shared slot this class used to have - switching between Dev and UAT no longer loses
 * whichever one you are switching away from. [activate] and [saveTenant] both report whether
 * the active target actually changed; SettingsViewModel wipes the local database when it does,
 * because order and item data from two tenants must never mix (the reason this app clears its
 * database on an environment switch at all). [postingEnabled] is scoped the same way, per
 * profile: a device proven safe to post on Dev must not inherit that the moment it is pointed
 * at a freshly connected Prod profile where the custom AOS services this app posts through may
 * not be deployed yet.
 *
 * Stored through [SecureStore], encrypted: the environment and middleware addresses identify the
 * customer, and a handheld left in a yard should not hand that over to anyone who pulls the
 * app's data directory.
 *
 * Scanned on the device rather than compiled in: commissioning a fleet means pointing
 * handhelds at UAT, then at Production, then occasionally back again. Baking that into the
 * APK turns every change into a rebuild, a re-sign and a redeploy through the MDM.
 */
@Singleton
class ConnectionSettings @Inject constructor(
    private val secureStore: SecureStore,
) {
    init {
        // Must run before the property initializers below read profile state - the same
        // init-order lesson learned the hard way elsewhere in this app (see
        // ReceivingFlowViewModel's own two-init-block comment).
        mergeDuplicateProfiles()
        // Client credentials from builds that could call D365FO directly: nothing reads them any
        // more, and a secret nothing uses is still a secret, so it does not stay on the device.
        loadProfileLabels().forEach(::removeLegacyCredentials)
        LEGACY_SINGLE_SLOT_KEYS.forEach(secureStore::remove)
        // The removed device-code sign-in kept a refresh token here; a token nothing uses any
        // more is still a credential, so it does not stay on the device.
        SecureStore.LEGACY_DEVICE_CODE_KEYS.forEach(secureStore::remove)
    }

    private val _profiles = MutableStateFlow(loadProfileLabels().mapNotNull(::readProfile))
    val profiles: StateFlow<List<TenantConfig>> = _profiles.asStateFlow()

    // Reuses _profiles rather than re-reading the active profile's five fields a second time -
    // this whole chain runs synchronously on the main thread at first injection (SessionViewModel
    // needs canGoLive() before it can render anything), so every avoidable EncryptedSharedPreferences
    // read here is a launch-latency cost, not a free correctness improvement.
    private val _tenant = MutableStateFlow(
        secureStore.getString(KEY_ACTIVE_LABEL).let { activeLabel ->
            _profiles.value.firstOrNull { it.label == activeLabel }
                ?: TenantConfig(label = activeLabel ?: D365Environment.UAT.name)
        },
    )
    val tenant: StateFlow<TenantConfig> = _tenant.asStateFlow()

    /**
     * Posting is opt-in and defaults to off, per profile.
     *
     * The custom AOS services this app posts through have to be deployed to each environment
     * first. Until they are, a queued receipt would hit a 404, dead-letter, and look like an
     * app fault. Off means a freshly connected profile reads real data and holds its
     * captures, which is the right state during commissioning - and switching to a *different*
     * profile must not carry an earlier one's "yes, this is safe to post to" along with it.
     */
    private val _postingEnabled = MutableStateFlow(loadPosting(_tenant.value.label))
    val postingEnabled: StateFlow<Boolean> = _postingEnabled.asStateFlow()

    /**
     * Saves [config] under its own label and makes it the active connection - editing the
     * fields on screen and saving has always meant "this is what the device talks to now."
     *
     * @return true if this actually changed the active resource URL or tenant ID, meaning the
     * caller must wipe local data before the next read happens against the new target.
     */
    /**
     * Gives a profile saved before profiles carried a company the device's own one - a one-off
     * backfill so the profile card shows it and switching back to it restores it.
     */
    fun backfillCompany(company: String) {
        val current = _tenant.value
        if (current.company.isNotBlank() || company.isBlank() || readProfile(current.label) == null) return
        secureStore.putString(companyKey(current.label), company.trim().uppercase())
        _tenant.value = current.copy(company = company.trim().uppercase())
        _profiles.value = loadProfileLabels().mapNotNull(::readProfile)
    }

    /** Whether [saveTenant] with [config] would point the device somewhere new (and so wipe local data). */
    fun wouldChangeTarget(scanned: TenantConfig): Boolean {
        val config = matched(scanned)
        val previous = _tenant.value
        return previous.label != config.label ||
            previous.resourceUrl != config.resourceUrl
    }

    /** Whether [activate] with [label] would point the device somewhere new. */
    fun wouldChangeTarget(label: String): Boolean = label != _tenant.value.label && readProfile(label) != null

    /**
     * A scanned connection is matched to a saved profile by its environment and legal entity, not
     * by the label in the QR code (user, 15 Nov 2026): a profile for the same server and company
     * is updated in place and keeps its name - the one in use first; a new one takes the QR's
     * label, made unique if another environment already has it.
     */
    private fun matched(config: TenantConfig): TenantConfig {
        val host = config.host.lowercase()
        if (host.isBlank()) return config
        val same = loadProfileLabels().mapNotNull(::readProfile).filter {
            it.host.equals(host, ignoreCase = true) &&
                (it.company.isBlank() || config.company.isBlank() || it.company.equals(config.company, ignoreCase = true))
        }
        val keep = same.firstOrNull { it.label == _tenant.value.label } ?: same.firstOrNull()
        if (keep != null) return config.copy(label = keep.label)
        var label = config.label
        var n = 2
        while (readProfile(label) != null) label = "${config.label} ${n++}"
        return config.copy(label = label)
    }

    fun saveTenant(scanned: TenantConfig): Boolean {
        val config = matched(scanned)
        // Other profiles for the same environment and legal entity are merged into this one.
        loadProfileLabels().mapNotNull(::readProfile).filter {
            it.label != config.label && config.host.isNotBlank() && it.host.equals(config.host, ignoreCase = true) &&
                (it.company.isBlank() || config.company.isBlank() || it.company.equals(config.company, ignoreCase = true))
        }.forEach { duplicate ->
            if (duplicate.label != _tenant.value.label) {
                secureStore.putString(KEY_PROFILE_LABELS, (loadProfileLabels() - duplicate.label).joinToString(","))
                clearProfileFields(duplicate.label)
                secureStore.remove(postingKey(duplicate.label))
            }
        }
        val previous = _tenant.value
        val changed = previous.label == config.label &&
            previous.resourceUrl != config.resourceUrl

        writeProfile(config)
        val labels = (loadProfileLabels() + config.label).distinct()
        secureStore.putString(KEY_PROFILE_LABELS, labels.joinToString(","))
        secureStore.putString(KEY_ACTIVE_LABEL, config.label)

        _profiles.value = labels.mapNotNull(::readProfile)
        _tenant.value = readProfile(config.label) ?: config
        _postingEnabled.value = loadPosting(config.label)

        // A brand new label (not previously the active one) is always a target change too -
        // there is no "previous" state for it to compare against.
        return changed || previous.label != config.label
    }

    /**
     * Switches to an already-saved profile without editing it - a supervisor moving a device
     * from Dev to UAT, not correcting a typo. No-ops (returns false) if [label] is not a saved
     * profile or is already active.
     *
     * @return true if this changed the active target, meaning the caller must wipe local data.
     */
    fun activate(label: String): Boolean {
        if (label == _tenant.value.label) return false
        val target = readProfile(label) ?: return false

        secureStore.putString(KEY_ACTIVE_LABEL, label)
        _tenant.value = target
        _postingEnabled.value = loadPosting(label)
        return true
    }

    /**
     * Removes a saved profile. The active one too: another saved profile then becomes active, or
     * none is, and the device asks for a device setup code.
     *
     * @return true when the active target changed, meaning the caller must wipe local data.
     */
    fun deleteProfile(label: String): Boolean {
        val labels = loadProfileLabels()
        if (label !in labels) return false
        val remaining = labels - label

        secureStore.putString(KEY_PROFILE_LABELS, remaining.joinToString(","))
        clearProfileFields(label)
        secureStore.remove(postingKey(label))
        _profiles.value = remaining.mapNotNull(::readProfile)

        if (label != _tenant.value.label) return false
        val next = remaining.firstOrNull()
        if (next != null) {
            secureStore.putString(KEY_ACTIVE_LABEL, next)
            _tenant.value = readProfile(next) ?: TenantConfig(label = next)
        } else {
            secureStore.remove(KEY_ACTIVE_LABEL)
            _tenant.value = TenantConfig(label = "")
        }
        _postingEnabled.value = loadPosting(_tenant.value.label)
        return true
    }

    /**
     * Removes the sign-in (the middleware) of every profile. Profiles and their URLs stay, and so
     * does everything in the local database: no work is lost, it waits until a device setup code
     * is scanned again.
     */
    fun clearAllCredentials() {
        loadProfileLabels().forEach(::removeCredentials)
        val label = _tenant.value.label
        _tenant.value = readProfile(label) ?: TenantConfig(label = label)
        _profiles.value = loadProfileLabels().mapNotNull(::readProfile)
    }

    /**
     * As [clearAllCredentials], for the active profile only: the device was deactivated in that
     * environment, and its connections to the others stay (user, 15 Nov 2026).
     */
    fun clearActiveCredentials() {
        val label = _tenant.value.label
        removeCredentials(label)
        _tenant.value = readProfile(label) ?: TenantConfig(label = label)
        _profiles.value = loadProfileLabels().mapNotNull(::readProfile)
    }

    private fun removeCredentials(label: String) {
        removeLegacyCredentials(label)
        secureStore.remove(tokenServiceKey(label))
    }

    /** What builds that could call D365FO directly kept per profile: a tenant, client IDs, secrets. */
    private fun removeLegacyCredentials(label: String) {
        listOf(
            "connection_profile_tenant_id::$label",
            "connection_profile_client_id::$label",
            "connection_profile_client_secret::$label",
            "connection_profile_auth_type::$label",
            "connection_profile_client_pool::$label",
        ).forEach(secureStore::remove)
    }

    /** Posting cannot be switched off any more (user, 16 Nov 2026) - kept for callers, always on. */
    @Suppress("UNUSED_PARAMETER")
    fun setPostingEnabled(enabled: Boolean) {
        _postingEnabled.value = true
    }

    fun canGoLive(): Boolean = _tenant.value.isComplete

    // --- persistence ---

    private fun writeProfile(config: TenantConfig) {
        val label = config.label
        secureStore.putString(resourceKey(label), config.resourceUrl.trim().trimEnd('/'))
        if (config.company.isNotBlank()) secureStore.putString(companyKey(label), config.company.trim().uppercase())
        secureStore.putString(tokenServiceKey(label), config.tokenServiceUrl.trim().trimEnd('/'))
    }

    private fun clearProfileFields(label: String) {
        secureStore.remove(resourceKey(label))
        removeLegacyCredentials(label)
        secureStore.remove(companyKey(label))
        secureStore.remove(tokenServiceKey(label))
    }

    private fun readProfile(label: String): TenantConfig? {
        val resourceUrl = secureStore.getString(resourceKey(label)) ?: return null
        return TenantConfig(
            label = label,
            resourceUrl = resourceUrl,
            company = secureStore.getString(companyKey(label)).orEmpty(),
            tokenServiceUrl = secureStore.getString(tokenServiceKey(label)).orEmpty(),
        )
    }

    private fun loadProfileLabels(): List<String> =
        secureStore.getString(KEY_PROFILE_LABELS)
            ?.split(",")
            ?.map { it.trim() }
            ?.filter { it.isNotBlank() }
            ?: emptyList()

    /**
     * Profiles saved before scans were matched by environment + legal entity (15 Nov 2026) can
     * be duplicates - two "DEV" rows for one server. Keeps the active one (or the one with a
     * sign-in), drops the others. Connection details only: no work is keyed by a profile label.
     */
    private fun mergeDuplicateProfiles() {
        val active = secureStore.getString(KEY_ACTIVE_LABEL)
        val all = loadProfileLabels().mapNotNull(::readProfile)
        // Same server, and the same legal entity or one of them has none (as in matched()).
        val drop = all.filter { it.host.isNotBlank() }.groupBy { it.host.lowercase() }.values
            .flatMap { sameHost ->
                val dropped = mutableListOf<String>()
                val byCompany = sameHost.groupBy { it.company.uppercase() }.filterKeys { it.isNotBlank() }.values
                byCompany.forEach { group ->
                    // A profile without a legal entity is only a duplicate when the server has one.
                    val withBlank = if (byCompany.size == 1) group + sameHost.filter { it.company.isBlank() } else group
                    val keep = withBlank.firstOrNull { it.label == active }
                        ?: withBlank.firstOrNull { it.usesTokenService } ?: withBlank.first()
                    dropped += withBlank.filter { it.label != keep.label }.map { it.label }
                }
                // Blank-company profiles only (no legal entity anywhere): one survives.
                if (sameHost.all { it.company.isBlank() } && sameHost.size > 1) {
                    val keep = sameHost.firstOrNull { it.label == active } ?: sameHost.first()
                    dropped += sameHost.filter { it.label != keep.label }.map { it.label }
                }
                dropped
            }.distinct()
            // Never drop the active one (it could be kept by one legal entity's group and not another's).
            .filter { it != active }
        if (drop.isEmpty()) return
        secureStore.putString(KEY_PROFILE_LABELS, (loadProfileLabels() - drop.toSet()).joinToString(","))
        drop.forEach { label ->
            clearProfileFields(label)
            secureStore.remove(postingKey(label))
        }
    }

    /** Always on (user, 16 Nov 2026): work is never held on the device for want of a switch. */
    @Suppress("UNUSED_PARAMETER")
    private fun loadPosting(label: String): Boolean = true

    private fun resourceKey(label: String) = "connection_profile_resource_url::$label"
    private fun companyKey(label: String) = "connection_profile_company::$label"
    private fun tokenServiceKey(label: String) = "connection_profile_token_service::$label"
    private fun postingKey(label: String) = "connection_profile_posting_enabled::$label"

    private companion object {
        const val KEY_PROFILE_LABELS = "connection_profile_labels"
        /** Reuses a key SecureStore already reserved for exactly this, unused until now. */
        val KEY_ACTIVE_LABEL = SecureStore.KEY_ACTIVE_ENVIRONMENT

        /**
         * The single connection slot from before profiles existed, and its credentials: not read
         * any more (an install that old is set up again with a device setup code), only removed.
         */
        val LEGACY_SINGLE_SLOT_KEYS = listOf(
            "connection_label", "connection_resource_url", "connection_tenant_id",
            "connection_client_id", "connection_client_secret", "connection_posting_enabled",
        )
    }
}
