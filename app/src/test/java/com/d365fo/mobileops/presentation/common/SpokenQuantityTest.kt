package com.d365fo.mobileops.presentation.common

import com.d365fo.mobileops.presentation.common.focus.SpokenQuantity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class SpokenQuantityTest {
    private fun said(vararg heard: String) = SpokenQuantity.parse(heard.toList())

    @Test
    fun one_number_in_digits_or_words() {
        val cases = mapOf(
            "24" to "24", "twenty four" to "24", "Twenty-four" to "24", "fifteen" to "15", "one hundred and five" to "105", "a hundred" to "100",
            "two thousand three hundred and forty one" to "2341", "1,200" to "1200", "12 pieces" to "12", "12pcs" to "12", "2.5" to "2.5",
            "2 point 5" to "2.5", "two point five" to "2.5", "point five" to "0.5", "one five" to "15", "1 5" to "15", "zero" to "0",
            "to" to "2", "for" to "4", "24." to "24",
        )
        for ((heard, number) in cases) assertEquals(heard, number, said(heard))
    }

    @Test
    fun anything_that_is_not_one_number_is_not_guessed() {
        val cases = listOf(
            "", "hello", "6 boxes 5 loose", "minus four", "-4", "twenty fifteen", "four twenty", "two point five point one", "go to the shelf", "twenty 4 boxes 2",
        )
        for (heard in cases) assertNull(heard, said(heard))
    }

    @Test
    fun the_first_guess_that_is_a_number_wins() = assertEquals("4", said("fore", "for", "14"))
}
