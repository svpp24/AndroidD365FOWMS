package com.d365fo.mobileops.data.sync

import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test

class CameraScanDtoTest {
    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun the_camera_is_off_until_turned_on() = assertFalse(CameraScanDto().use)

    @Test
    fun a_setting_saved_before_Use_existed_reads_as_camera_off_and_keeps_its_confirm() {
        val old = json.decodeFromString(CameraScanDto.serializer(), """{"Confirm":true,"AskOn":"Every"}""")
        assertFalse(old.use)
        assertEquals(CameraScanDto(confirm = true, askOn = CameraScanDto.ASK_EVERY), old)
    }
}
