package com.d365fo.mobileops.presentation.common.scan

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Build
import androidx.core.content.ContextCompat
import timber.log.Timber

/**
 * Receives scans from handhelds whose imager is *not* a keyboard wedge.
 *
 * [HidScannerBridge] handles the wedge case, where the scan head types the barcode as keystrokes.
 * A great many rugged devices do not work that way: the imager is driven by a vendor service that
 * broadcasts the decoded barcode as an Intent, and no keyboard device exists for it at all.
 *
 * That is exactly the SUNMI P2mini this app runs on. Its input devices are `mtk-tpd`, `pay_key`,
 * `ACCDET`, `xctech-key` and `mtk-kpd` — not one of them an alphabetic keyboard — so
 * `HidScannerBridge.isFromScanner` could never return true and pulling the trigger did nothing at
 * all. The scan head was working the whole time; the app was listening on the wrong channel.
 *
 * Registered at runtime rather than in the manifest, deliberately. A manifest receiver for an
 * implicit broadcast is ignored from Android 8 onwards, and a scan should only be acted on while
 * the app is actually in front of the operator — a background app quietly consuming scans meant
 * for whatever is on screen is a bug, not a feature.
 */
class OemScannerReceiver(
    private val onScan: (String) -> Unit,
) : BroadcastReceiver() {

    override fun onReceive(context: Context?, intent: Intent?) {
        val decoded = intent?.let(::extractBarcode)
        if (decoded.isNullOrBlank()) {
            Timber.w("scan broadcast %s carried no barcode", intent?.action)
            return
        }

        // Logged on every scan, deliberately. "Did the barcode reach the app at all" is the first
        // question asked when a handheld appears not to be scanning, and it is the one that took
        // longest to answer here — the length rather than the value, so a logcat capture taken on
        // the floor does not carry stock data off the device.
        Timber.i("scan received: %d chars via %s", decoded.length, intent.action)
        onScan(decoded)
    }

    /**
     * Pulls the barcode out of whichever extra the vendor chose to put it in.
     *
     * The known keys are tried first; failing that, any non-blank string extra is taken. The
     * fallback is not laziness — vendors rename these between firmware revisions, and a scanner
     * that stops working after an OTA because a key was renamed is a far worse outcome than
     * occasionally reading an extra that happens to be a string. Everything read here is
     * validated downstream before it is used.
     */
    private fun extractBarcode(intent: Intent): String? {
        val value = rawBarcode(intent) ?: return null
        val aim = gs1Identifier(intent) ?: return value
        return if (value.startsWith("]")) value else aim + value
    }

    /**
     * The GS1 AIM identifier when the scanner reports it beside the data rather than in it, so
     * Gs1Parser knows a single-field GS1 code (no GS inside) is GS1 and not a plain number.
     * Honeywell Data Intent: the `aimId` extra (documented). Zebra DataWedge: the
     * `com.symbol.datawedge.label_type` extra (untested on a device). Only GS1 identifiers are
     * added; every other code is passed on exactly as scanned.
     */
    private fun gs1Identifier(intent: Intent): String? {
        intent.getStringExtra("aimId")?.trim()?.take(3)?.let { if (it in GS1_AIM) return it }
        val label = intent.getStringExtra("com.symbol.datawedge.label_type")?.uppercase() ?: return null
        return when {
            "EAN128" in label || "GS1-128" in label -> "]C1"
            "GS1" in label && "DATAMATRIX" in label -> "]d2"
            "GS1" in label && "QR" in label -> "]Q3"
            "GS1" in label && "DATABAR" in label -> "]e0"
            else -> null
        }
    }

    private fun rawBarcode(intent: Intent): String? {
        KNOWN_BARCODE_EXTRAS.forEach { key ->
            intent.getStringExtra(key)?.takeIf { it.isNotBlank() }?.let { return it.trim() }
        }

        val extras = intent.extras ?: return null
        for (key in extras.keySet()) {
            if (key in METADATA_EXTRAS) continue
            @Suppress("DEPRECATION")
            val value = extras.get(key) as? String ?: continue
            if (value.isBlank()) continue
            Timber.i("scan broadcast used unrecognised extra '%s'; add it to KNOWN_BARCODE_EXTRAS", key)
            return value.trim()
        }
        return null
    }

    companion object {
        /**
         * Verified on the device this app runs on, by decompiling the scanner service rather than
         * by guessing: `com.sunmi.scanner` (ScannerHead 4.3.7) publishes exactly this action.
         *
         * Other vendors' actions are deliberately absent. Adding Zebra's or Honeywell's from
         * memory, with no device to test against, is how six wrong OData entity names got into
         * this codebase. Add them when there is hardware to confirm them on.
         */
        private const val SUNMI_DATA_CODE_RECEIVED = "com.sunmi.scanner.ACTION_DATA_CODE_RECEIVED"

        /**
         * Zebra DataWedge "Intent output" (user, 10 Dec 2026). The action is ours: the customer's
         * DataWedge profile for this app sets Intent action to this value and Intent delivery to
         * Broadcast intent. The barcode extra is DataWedge's documented
         * `com.symbol.datawedge.data_string` (also what Microsoft's Warehouse Management app reads).
         * Untested on a Zebra device yet.
         */
        const val DATAWEDGE_SCAN = "com.d365fo.mobileops.SCAN"

        /*
         * Honeywell (user, 10 Dec 2026) uses the same action: Settings > Honeywell Settings >
         * Scanning > Internal scanner > Default profile > Data processing > Data Intent on, Action
         * com.d365fo.mobileops.SCAN, Category android.intent.category.DEFAULT. The barcode comes in
         * Honeywell's documented `data` extra and the AIM identifier in `aimId`. Untested on a
         * Honeywell device yet.
         */

        /** AIM identifiers of the GS1 symbologies (GS1-128, DataMatrix, QR, DataBar, GS1 Digital Link). */
        private val GS1_AIM = setOf("]C1", "]d2", "]Q3", "]e0", "]J1")

        /** Honeywell and Zebra send these beside the barcode; never take one of them for it. */
        private val METADATA_EXTRAS = setOf(
            "aimId", "codeId", "timestamp", "version", "charset", "scanner",
            "com.symbol.datawedge.label_type", "com.symbol.datawedge.source", "com.symbol.datawedge.data_source",
            "com.symbol.datawedge.decoded_mode",
        )

        /**
         * Other vendors' scan broadcasts (user, 10 Dec 2026: no set-up on any scanner). Listening
         * costs nothing on a device that never sends one. Sources, none tried on a device yet:
         * Urovo (factory default output) download.gar.no/doc/android/print/urovo.htm;
         * Newland API Handbook 1.0.7; Seuic download.gar.no/doc/android/print/seuic.htm;
         * Datalogic datalogic.github.io/wedge/intent; Unitech PA730 Programming Manual 2.7.0;
         * iData and CipherLab only from the open-source pda_scanner plugin (low confidence).
         */
        private val VENDOR_ACTIONS = listOf(
            "android.intent.ACTION_DECODE_DATA",              // Urovo
            "nlscan.action.SCANNER_RESULT",                   // Newland
            "com.android.server.scannerservice.broadcast",    // Seuic / AutoID
            "com.datalogic.decodewedge.decode_action",        // Datalogic
            "unitech.scanservice.data",                       // Unitech
            "android.intent.action.SCANRESULT",               // iData
            "com.cipherlab.barcodebaseapi.PASS_DATA_2_APP",   // CipherLab
        )

        private val ACTIONS = listOf(SUNMI_DATA_CODE_RECEIVED, DATAWEDGE_SCAN) + VENDOR_ACTIONS

        private val KNOWN_BARCODE_EXTRAS = listOf(
            "com.symbol.datawedge.data_string", "data", "barcode_string", "SCAN_BARCODE1",
            "com.datalogic.decode.intentwedge.barcode_string", "text", "value", "Decoder_Data",
            "code", "barcode", "scannerdata",
        )

        /**
         * Registers for the foreground lifetime of the caller. Returns the receiver so it can be
         * unregistered again; leaving it registered leaks the activity it closes over.
         */
        fun register(context: Context, onScan: (String) -> Unit): OemScannerReceiver {
            val receiver = OemScannerReceiver(onScan)
            // DEFAULT too: Honeywell's Data Intent sends that category, and a broadcast whose
            // category the filter does not list is never delivered. Intents without one still match.
            val filter = IntentFilter().apply {
                ACTIONS.forEach(::addAction)
                addCategory(Intent.CATEGORY_DEFAULT)
                addCategory("com.datalogic.decodewedge.decode_category")
            }

            // The scanner service is a separate app, so on Android 13+ this has to be declared
            // as an exported receiver or the broadcast is silently dropped.
            ContextCompat.registerReceiver(
                context,
                receiver,
                filter,
                ContextCompat.RECEIVER_EXPORTED,
            )
            Timber.i("listening for scan broadcasts on API %d", Build.VERSION.SDK_INT)
            return receiver
        }
    }
}
