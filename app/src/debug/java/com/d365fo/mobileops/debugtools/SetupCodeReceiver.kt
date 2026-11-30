package com.d365fo.mobileops.debugtools

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.util.Log
import com.d365fo.mobileops.data.security.DeviceSetup
import com.d365fo.mobileops.data.security.DeviceSetupQr
import dagger.hilt.android.AndroidEntryPoint
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import javax.inject.Inject

/**
 * DEBUG BUILDS ONLY (src/debug). Applies a device setup code's text as if its QR had been scanned,
 * because an emulator's camera cannot scan one. Same path as the "Scan device setup code" button:
 * register with the middleware, save the connection, prove it with a session. Restart the app after.
 *
 *   adb shell am broadcast -n com.d365fo.mobileops.debug/com.d365fo.mobileops.debugtools.SetupCodeReceiver \
 *       --es code "<the QR text from the portal>"
 *
 * Protected by android.permission.DUMP in the manifest, like the other debug receivers.
 */
@AndroidEntryPoint
class SetupCodeReceiver : BroadcastReceiver() {

    @Inject lateinit var deviceSetup: DeviceSetup

    override fun onReceive(context: Context, intent: Intent) {
        val raw = intent.getStringExtra("code")?.takeIf { it.isNotBlank() } ?: return
        val pending = goAsync()
        CoroutineScope(SupervisorJob() + Dispatchers.IO).launch {
            try {
                when (val read = DeviceSetupQr.read(raw)) {
                    is DeviceSetupQr.Result.Ready -> Log.i("SETUPCODE", "result: ${deviceSetup.setUp(read)}")
                    else -> Log.w("SETUPCODE", "not a device setup code: $read")
                }
            } catch (e: Exception) {
                Log.e("SETUPCODE", "failed", e)
            } finally {
                pending.finish()
            }
        }
    }
}
