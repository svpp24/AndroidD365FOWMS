package com.d365fo.mobileops.scan

import com.d365fo.mobileops.data.sync.CameraField
import com.d365fo.mobileops.data.sync.CameraScanDto
import com.d365fo.mobileops.data.sync.CameraScanSettings
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Which camera scans wait for Use (user, 4 Dec 2026). */
class CameraScanSettingsTest {
    private fun asks(s: CameraScanDto, f: CameraField) = CameraScanSettings.confirms(s, f)

    @Test
    fun off_never_asks() {
        CameraField.entries.forEach { assertFalse(asks(CameraScanDto(confirm = false, askOn = CameraScanDto.ASK_EVERY), it)) }
    }

    @Test
    fun documents_and_plates_ask_items_do_not() {
        val s = CameraScanDto(confirm = true, askOn = CameraScanDto.ASK_DOCUMENTS)
        assertTrue(asks(s, CameraField.OTHER))
        assertFalse(asks(s, CameraField.ITEM))
        assertFalse(asks(s, CameraField.SETUP))
    }

    @Test
    fun every_field_asks_but_setup_codes_never() {
        val s = CameraScanDto(confirm = true, askOn = CameraScanDto.ASK_EVERY)
        assertTrue(asks(s, CameraField.ITEM))
        assertTrue(asks(s, CameraField.OTHER))
        assertFalse(asks(s, CameraField.SETUP))
    }
}
