package com.d365fo.mobileops.counting

import com.d365fo.mobileops.domain.model.CountingJournalSummary
import com.d365fo.mobileops.presentation.modules.cyclecounting.CountPhase
import com.d365fo.mobileops.presentation.modules.cyclecounting.JournalCountState
import com.d365fo.mobileops.presentation.modules.cyclecounting.isDone
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DoneTabTest {

    private fun journal() = CountingJournalSummary(
        journalId = "J",
        journalNameId = "CYC",
        description = null,
        journalDate = null,
        lineCount = 10,
        originType = "SCHEDULED",
    )

    private fun state(phase: CountPhase, failedExceptions: Int = 0) =
        JournalCountState(
            journalId = "J", phase = phase, total = 10, withQuantity = 10, markedOnly = 0,
            failedExceptions = failedExceptions,
        )

    @Test
    fun `submitted and posted journals are done`() {
        assertTrue(isDone(journal(), state(CountPhase.SUBMITTED)))
        assertTrue(isDone(journal(), state(CountPhase.POSTED)))
    }

    @Test
    fun `journals still being counted or sent are not done`() {
        for (phase in listOf(CountPhase.READY, CountPhase.COUNTING, CountPhase.SUBMITTING, CountPhase.FAILED)) {
            assertFalse(phase.name, isDone(journal(), state(phase)))
        }
        assertFalse(isDone(journal(), count = null))
    }

    @Test
    fun `refused items to send again keep a submitted journal open`() {
        assertFalse(isDone(journal(), state(CountPhase.SUBMITTED, failedExceptions = 1)))
    }

    @Test
    fun `a journal D365FO calls done is done with nothing on the device`() {
        val posted = journal().copy(doneNote = "Posted 5 Nov 2026")
        assertTrue(isDone(posted, count = null))
    }
}
