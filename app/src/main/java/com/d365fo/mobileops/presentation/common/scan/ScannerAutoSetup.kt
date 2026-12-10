package com.d365fo.mobileops.presentation.common.scan

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Bundle
import timber.log.Timber

/**
 * Sets up the handheld's scanner from the app, so nobody configures anything on the device
 * (user, 10 Dec 2026: "app has to work out of the box" on Zebra, Honeywell and other scanners).
 *
 * Each call is a broadcast only that vendor's scanner service listens for; on any other device
 * nobody receives it and nothing happens. Scans then arrive on [OemScannerReceiver.DATAWEDGE_SCAN].
 * Devices this does not reach still work through the keystroke path ([HidScannerBridge]) and the
 * vendor broadcasts [OemScannerReceiver] listens for.
 */
object ScannerAutoSetup {
    private const val PROFILE = "MobileOps"

    /** Called when the app comes to the front. */
    fun onForeground(context: Context) {
        runCatching { zebra(context) }.onFailure { Timber.w(it, "Zebra DataWedge set-up failed") }
        runCatching { honeywellClaim(context) }.onFailure { Timber.w(it, "Honeywell claim failed") }
    }

    /** Called when the app leaves the front: gives Honeywell's scanner back to other apps. */
    fun onBackground(context: Context) {
        runCatching { honeywell(context, Intent(HW_RELEASE)) }
    }

    /**
     * Zebra DataWedge API (techdocs.zebra.com/datawedge/latest/guide/api/setconfig): a profile for
     * this app with barcode input on, intent output as a broadcast on our action, keystrokes off.
     * One plugin per SET_CONFIG call, which every DataWedge version accepts.
     */
    private fun zebra(context: Context) {
        fun plugin(name: String, vararg params: Pair<String, String>) = Bundle().apply {
            putString("PLUGIN_NAME", name)
            putString("RESET_CONFIG", "true")
            putBundle("PARAM_LIST", Bundle().apply { params.forEach { (k, v) -> putString(k, v) } })
        }
        val app = Bundle().apply {
            putString("PACKAGE_NAME", context.packageName)
            putStringArray("ACTIVITY_LIST", arrayOf("*"))
        }
        listOf(
            plugin("BARCODE", "scanner_input_enabled" to "true"),
            plugin(
                "INTENT",
                "intent_output_enabled" to "true",
                "intent_action" to OemScannerReceiver.DATAWEDGE_SCAN,
                "intent_category" to Intent.CATEGORY_DEFAULT,
                "intent_delivery" to "2",
            ),
            plugin("KEYSTROKE", "keystroke_output_enabled" to "false"),
        ).forEach { p ->
            val config = Bundle().apply {
                putString("PROFILE_NAME", PROFILE)
                putString("PROFILE_ENABLED", "true")
                putString("CONFIG_MODE", "CREATE_IF_NOT_EXIST")
                putParcelableArray("APP_LIST", arrayOf(app))
                putBundle("PLUGIN_CONFIG", p)
            }
            context.sendBroadcast(Intent("com.symbol.datawedge.api.ACTION").putExtra("com.symbol.datawedge.api.SET_CONFIG", config))
        }
    }

    /*
     * Honeywell Intent API, as in Honeywell's IntentAPISample (github.com/hjgode/IntentAPISample):
     * claim the imager with data intent on our action while the app is in front, release it after.
     * Sent to the receiving component explicitly, as the sample does. Untested on a device yet.
     */
    private const val HW_CLAIM = "com.honeywell.aidc.action.ACTION_CLAIM_SCANNER"
    private const val HW_RELEASE = "com.honeywell.aidc.action.ACTION_RELEASE_SCANNER"

    private fun honeywellClaim(context: Context) {
        val properties = Bundle().apply {
            putBoolean("DPR_DATA_INTENT", true)
            putString("DPR_DATA_INTENT_ACTION", OemScannerReceiver.DATAWEDGE_SCAN)
        }
        honeywell(
            context,
            Intent(HW_CLAIM)
                .putExtra("com.honeywell.aidc.extra.EXTRA_SCANNER", "dcs.scanner.imager")
                .putExtra("com.honeywell.aidc.extra.EXTRA_PROFILE", "DEFAULT")
                .putExtra("com.honeywell.aidc.extra.EXTRA_PROPERTIES", properties),
        )
    }

    private fun honeywell(context: Context, intent: Intent) {
        @Suppress("DEPRECATION")
        val targets = context.packageManager.queryBroadcastReceivers(intent, 0)
        targets.forEach { r ->
            context.sendBroadcast(Intent(intent).setComponent(ComponentName(r.activityInfo.packageName, r.activityInfo.name)))
        }
    }
}
