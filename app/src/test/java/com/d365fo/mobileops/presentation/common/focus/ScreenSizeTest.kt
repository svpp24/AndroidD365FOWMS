package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.ui.unit.dp
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The standard sizes of docs/mocks/app-any-screen-size.html, each to its layout. */
class ScreenSizeTest {
    @Test
    fun eachStandardSizeGetsItsLayout() {
        listOf(
            Triple(320, 533, TabletMode.Phone), Triple(320, 427, TabletMode.Phone), Triple(360, 740, TabletMode.Phone),
            Triple(412, 915, TabletMode.Phone), Triple(740, 360, TabletMode.Short), Triple(600, 960, TabletMode.Portrait),
            Triple(960, 600, TabletMode.Landscape), Triple(1280, 800, TabletMode.Landscape), Triple(800, 1280, TabletMode.Portrait),
            Triple(800, 480, TabletMode.Landscape), Triple(700, 620, TabletMode.Portrait),
        ).forEach { (w, h, mode) -> assertEquals("$w x $h", mode, layoutFor(w, h)) }
    }

    @Test
    fun theApprovedPhoneDesignIsUntouchedAndNothingIsTooSmallToTap() {
        assertEquals(ScreenFit(), fitFor(360, 740))
        assertEquals(ScreenFit(), fitFor(412, 915))
        for (w in 280..1300 step 20) for (h in 320..1300 step 20) {
            val fit = fitFor(w, h)
            assertTrue("$w x $h", fit.touch >= 48.dp && fit.button >= 48.dp && fit.row >= 48.dp)
        }
    }

    @Test
    fun onlyTabletsAndVehicleMountsTurn() {
        assertFalse("handheld", mayRotate(720, 1280, 2f, quarterTurned = false))
        assertFalse("handheld lying on its side at start", mayRotate(1280, 720, 2f, quarterTurned = true))
        assertTrue("tablet", mayRotate(800, 1280, 1f, quarterTurned = false))
        assertTrue("vehicle mount", mayRotate(800, 480, 1f, quarterTurned = false))
        assertTrue("vehicle mount held upright by the manifest", mayRotate(480, 800, 1f, quarterTurned = true))
    }
}
