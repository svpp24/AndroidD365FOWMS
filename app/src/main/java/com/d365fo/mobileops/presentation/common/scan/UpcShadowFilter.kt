package com.d365fo.mobileops.presentation.common.scan

import android.graphics.Rect

/**
 * The camera decoder sometimes reads part of an EAN-13's bars as a UPC-E or UPC-A code: a number
 * starting with 0 that is printed on no label. User, 7 Dec 2026: on a sheet of EAN-13 labels
 * (2000000010014 ...) the standard app shows only the numbers starting with 2, ours added numbers
 * starting with 0. Every other format passes untouched.
 *
 * A UPC read is dropped when an EAN read in the same picture overlaps it (or the picture has an EAN
 * read and either box is unknown), when it is the EAN's own number without the leading 0, or when
 * its value was once seen overlapping an EAN while this camera is open. Otherwise it is kept once it
 * has been read in [CONFIRM_FRAMES] pictures within [WINDOW_MS] - a real UPC label reads in every
 * picture, a stray part-read does not.
 */
class UpcShadowFilter {
    private val shadows = HashSet<String>()
    private val hits = HashMap<String, Pair<Int, Long>>()

    fun keep(reads: List<CameraRead>, now: Long): List<CameraRead> {
        val eans = reads.filter { it.format == EAN_13 || it.format == EAN_8 }
        return reads.filter { r ->
            if (r.format != UPC_A && r.format != UPC_E) return@filter true
            if (eans.any { e -> overlaps(e.box, r.box) }) {
                shadows += r.value
                return@filter false
            }
            if (r.value in shadows || eans.any { it.value == "0" + r.value }) return@filter false
            val (n, at) = hits[r.value] ?: (0 to 0L)
            val count = if (now - at <= WINDOW_MS) n + 1 else 1
            hits[r.value] = count to now
            count >= CONFIRM_FRAMES
        }
    }

    private fun overlaps(a: Rect?, b: Rect?): Boolean =
        a == null || b == null || (a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom)

    companion object {
        const val EAN_13 = "EAN-13"
        const val EAN_8 = "EAN-8"
        const val UPC_A = "UPC-A"
        const val UPC_E = "UPC-E"
        const val CONFIRM_FRAMES = 3
        const val WINDOW_MS = 1_000L
    }
}
