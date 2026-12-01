package com.d365fo.mobileops.data.sync

import androidx.room.Dao
import androidx.room.Query
import com.d365fo.mobileops.data.local.D365Database
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.withContext
import javax.inject.Inject
import javax.inject.Singleton

/** What is on this device and not yet safely in D365FO. */
data class UnsentSummary(
    /** Captured and posted, waiting to be sent (offline, or between tries). */
    val queued: Int,
    /** Refused by D365FO and not yet dealt with on the Activity screen. */
    val refused: Int,
    /** Scanned lines not posted yet - the "Continue where you left off" jobs. */
    val drafts: Int,
) {
    val isEmpty: Boolean get() = queued + refused + drafts == 0

    /** "2 postings waiting to send, 1 unfinished job" - for a confirmation message. */
    fun describe(): String = listOfNotNull(
        plural(queued, "posting", "postings").takeIf { queued > 0 }?.let { "$it waiting to send" },
        plural(refused, "posting", "postings").takeIf { refused > 0 }?.let { "$it refused by D365FO and not yet resolved" },
        plural(drafts, "unfinished job", "unfinished jobs").takeIf { drafts > 0 },
    ).joinToString(", ")

    private fun plural(n: Int, one: String, many: String) = "$n " + if (n == 1) one else many
}

@Dao
interface UnsentWorkDao {
    @Query("SELECT COUNT(*) FROM sync_queue")
    suspend fun queued(): Int

    @Query("SELECT COUNT(*) FROM failed_sync WHERE acknowledged = 0")
    suspend fun refused(): Int

    @Query("SELECT COUNT(*) FROM flow_session")
    suspend fun drafts(): Int
}

/**
 * Asked before anything that wipes the local database - a connection change wipes it, since
 * orders and items from one D365FO environment mean nothing in another. Work captured here is
 * the one thing that must never go with it.
 */
@Singleton
class UnsentWork @Inject constructor(
    private val database: D365Database,
    private val ioDispatcher: CoroutineDispatcher,
) {
    suspend fun summary(): UnsentSummary = withContext(ioDispatcher) {
        val dao = database.unsentWorkDao()
        UnsentSummary(queued = dao.queued(), refused = dao.refused(), drafts = dao.drafts())
    }
}
