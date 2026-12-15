package com.d365fo.mobileops.presentation.modules.invjournal

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Test

class PartQtyTextTest {
    @Test
    fun `an ingredient raised by a yield shows four decimals at most`() {
        assertEquals("7.7551", partQtyText(0.775510 * 10))
        assertEquals("19", partQtyText(1.9 * 10))
        assertEquals("0.0204", partQtyText(0.020408))
    }
}
