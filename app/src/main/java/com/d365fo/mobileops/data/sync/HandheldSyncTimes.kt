package com.d365fo.mobileops.data.sync

import com.d365fo.mobileops.data.repository.SkuSyncRepository
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import java.time.Instant
import javax.inject.Inject
import javax.inject.Singleton

/** One kind of data as the Sync screen and the check-in show it. */
data class KindRow(
    val kind: SyncKind,
    val setting: KindSetting,
    val rows: Int?,
    val lastAt: Long?,
    val nextAt: Long?,
    val lastFullAt: Long?,
    val nextFullAt: Long?,
    val ok: Boolean,
    val error: String?,
)

/**
 * Each kind of data this device keeps, with its last and next sync (user, 3 Dec 2026): the Sync
 * screen's rows, and what the check-in reports for the portal's Handheld data.
 */
@Singleton
class HandheldSyncTimes @Inject constructor(
    private val sku: SkuSyncRepository,
    private val log: SyncKindLog,
    private val plan: HandheldSyncPlan,
    private val active: ActiveSyncKinds,
) {
    suspend fun rows(): List<KindRow> = active.needed().sortedBy { it.ordinal }.map(::row)

    fun row(kind: SyncKind): KindRow {
        val setting = plan.of(kind)
        fun next(last: Long?) = if (setting.minutes > 0 && last != null) last + setting.minutes * 60_000L else null
        return if (kind == SyncKind.ITEMS) {
            val last = sku.lastSuccessAt() ?: sku.lastSummary()?.finishedAt
            // A test build syncs items only when asked.
            val scheduled = !com.d365fo.mobileops.BuildConfig.DEBUG
            KindRow(
                kind, setting, sku.lastSummary()?.itemCount, last,
                if (scheduled) next(last) else null,
                sku.lastFullAt(), if (scheduled) sku.nextFullBy() else null, ok = true, error = null,
            )
        } else {
            val t = log.times(kind)
            KindRow(kind, setting, t.rows, t.lastAt, next(t.lastAt), null, null, t.ok, t.error)
        }
    }

    /** The check-in's SyncKindsJson. */
    suspend fun json(): String = JsonArray(
        rows().map { r ->
            buildJsonObject {
                put("Kind", JsonPrimitive(r.kind.name))
                put("LastUtc", JsonPrimitive(r.lastAt?.let { Instant.ofEpochMilli(it).toString() }.orEmpty()))
                put("LastFullUtc", JsonPrimitive(r.lastFullAt?.let { Instant.ofEpochMilli(it).toString() }.orEmpty()))
                put("NextUtc", JsonPrimitive(r.nextAt?.let { Instant.ofEpochMilli(it).toString() }.orEmpty()))
                put("Rows", JsonPrimitive(r.rows ?: 0))
                put("Ok", JsonPrimitive(r.ok))
            }
        },
    ).toString()
}
