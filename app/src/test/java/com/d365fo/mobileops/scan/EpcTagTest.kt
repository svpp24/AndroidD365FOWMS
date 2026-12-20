package com.d365fo.mobileops.scan

import com.d365fo.mobileops.presentation.common.scan.EpcTag
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class EpcTagTest {
    /** The example in GS1's EPC Tag Data Standard: urn:epc:tag:sgtin-96:3.0614141.812345.6789. */
    private val gs1 = "3074257BF7194E4000001A85"

    @Test
    fun reads_the_gtin_of_the_standards_own_example() {
        assertEquals("80614141123458", EpcTag.gtin(gs1))
        assertEquals("80614141123458", EpcTag.gtin(gs1.lowercase()))
    }

    @Test
    fun the_serial_does_not_change_the_gtin() = assertEquals(EpcTag.gtin(gs1), EpcTag.gtin("3074257BF7194E4000001A86"))

    @Test
    fun barcodes_lose_only_leading_zeros() {
        assertEquals(listOf("80614141123458"), EpcTag.barcodes("80614141123458"))
        assertEquals(listOf("06001234567895", "6001234567895"), EpcTag.barcodes("06001234567895"))
        assertEquals(listOf("00614141123452", "0614141123452", "614141123452"), EpcTag.barcodes("00614141123452"))
    }

    @Test
    fun many_tags_in_one_broadcast_come_apart_and_repeats_go() =
        assertEquals(listOf(gs1, "E2801160600002054E1A2B3C"), EpcTag.split("$gs1\r\nE2801160600002054E1A2B3C,$gs1\n"))

    @Test
    fun barcodes_are_not_tags() {
        val codes = listOf("6001234567895", "CHP-1001", "BSP-PO-000161763", "(01)06001234567895", "123456789012345678901234", "A1 B2", "", "]C101060012345678951012")
        for (code in codes) assertNull(code, EpcTag.split(code))
    }
}
