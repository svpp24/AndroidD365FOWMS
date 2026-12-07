package com.d365fo.mobileops.presentation.common.scan

import android.graphics.Rect
import com.google.common.truth.Truth.assertThat
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class UpcShadowFilterTest {
    private fun ean(v: String, box: Rect?) = CameraRead(v, UpcShadowFilter.EAN_13, box)
    private fun upc(v: String, box: Rect?, f: String = UpcShadowFilter.UPC_E) = CameraRead(v, f, box)

    @Test
    fun a_UPC_read_inside_an_EAN_label_is_dropped_and_stays_dropped() {
        val f = UpcShadowFilter()
        // Test sheet, 7 Dec 2026: three EAN-13 labels, one part-read as UPC-E.
        val frame = listOf(ean("2000000010014", Rect(0, 0, 200, 60)), upc("01234565", Rect(100, 5, 190, 55)), ean("2000000010021", Rect(0, 100, 200, 160)))
        assertThat(f.keep(frame, 0).map { it.value }).containsExactly("2000000010014", "2000000010021")
        // Later pictures where the EAN beside it was not read: still dropped.
        repeat(5) { assertThat(f.keep(listOf(upc("01234565", Rect(100, 5, 190, 55))), 100L * (it + 1))).isEmpty() }
    }

    @Test
    fun a_real_UPC_label_is_kept_once_read_in_three_pictures() {
        val f = UpcShadowFilter()
        val r = upc("036000291452", Rect(0, 300, 200, 360), UpcShadowFilter.UPC_A)
        val other = ean("2000000010014", Rect(0, 0, 200, 60))
        assertThat(f.keep(listOf(other, r), 0)).containsExactly(other)
        assertThat(f.keep(listOf(other, r), 50)).containsExactly(other)
        assertThat(f.keep(listOf(other, r), 100)).containsExactly(other, r)
        // A read a second apart starts again.
        val g = UpcShadowFilter()
        listOf(0L, 2_000L, 4_000L).forEach { assertThat(g.keep(listOf(r), it)).isEmpty() }
    }

    @Test
    fun the_UPC_A_form_of_an_EAN_13_starting_with_0_is_dropped_and_other_formats_pass() {
        val f = UpcShadowFilter()
        val e = ean("0036000291452", Rect(0, 0, 200, 60))
        val a = upc("036000291452", Rect(0, 300, 200, 360), UpcShadowFilter.UPC_A)
        val qr = CameraRead("LOC-A-01", "QR code", null)
        repeat(4) { assertThat(f.keep(listOf(e, a, qr), it * 10L)).containsExactly(e, qr) }
    }
}
