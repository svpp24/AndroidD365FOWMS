package com.d365fo.mobileops.debugtools

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.util.Log
import com.d365fo.mobileops.data.push.BinCountWatch
import dagger.hilt.android.AndroidEntryPoint
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import javax.inject.Inject

/**
 * DEBUG BUILDS ONLY (src/debug). Runs the 15-minute check for new counts and recounts now, since
 * Android will not run a periodic job early:
 *
 *   adb shell am broadcast -n com.d365fo.mobileops.debug/com.d365fo.mobileops.debugtools.CountWatchReceiver
 *
 * Logs under COUNTWATCH. Protected by android.permission.DUMP, like the other debug receivers.
 */
@AndroidEntryPoint
class CountWatchReceiver : BroadcastReceiver() {

    @Inject lateinit var watch: BinCountWatch

    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        CoroutineScope(SupervisorJob() + Dispatchers.IO).launch {
            try {
                Log.i("COUNTWATCH", "announced: ${watch.check()}")
            } catch (e: Exception) {
                Log.w("COUNTWATCH", "failed: ${e.message}")
            } finally {
                pending.finish()
            }
        }
    }
}
