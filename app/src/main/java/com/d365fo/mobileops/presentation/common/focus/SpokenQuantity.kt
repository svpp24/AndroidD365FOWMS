package com.d365fo.mobileops.presentation.common.focus

/**
 * A quantity said aloud (user, 20 Dec 2026), from what Android's speech service heard: "24", "twenty four",
 * "one hundred and five", "two point five", "one five" (15). One number only: "6 boxes 5 loose" is not guessed.
 */
object SpokenQuantity {
    /** [heard] is best guess first; the first that is one number wins. Digits as the pad types them, or null. */
    fun parse(heard: List<String>): String? = heard.firstNotNullOfOrNull(::one)

    private fun one(text: String): String? {
        // "1,200" is one number.
        val clean = text.lowercase().replace(Regex("(?<=\\d),(?=\\d{3}(\\D|$))"), "")
        if (Regex("(^|\\s)(-|minus\\b|negative\\b)").containsMatchIn(clean)) return null
        val words = clean.split(Regex("[^a-z0-9.]+|(?<=[0-9])(?=[a-z])")).map { it.trimEnd('.') }.filter { it.isNotEmpty() }
        words.singleOrNull()?.let { SOUND_ALIKES[it] }?.let { return it }
        val groups = mutableListOf<MutableList<String>>()
        var open = false
        for ((i, w) in words.withIndex()) {
            val number = isNumber(w) || (w == "a" && words.getOrNull(i + 1) in SCALES)
            val joins = (w == "point" || (w == "and" && open)) && words.getOrNull(i + 1)?.let(::isNumber) == true
            if (number || joins) {
                if (!open) groups += mutableListOf<String>()
                groups.last() += if (w == "a") "one" else w
            }
            open = number || joins
        }
        return groups.singleOrNull()?.let(::value)
    }

    private fun isNumber(w: String) = w in VALUES || w in SCALES || w.toBigDecimalOrNull() != null

    private fun value(words: List<String>): String? {
        val point = words.indexOf("point")
        if (point < 0) return whole(words)
        if (words.lastIndexOf("point") != point) return null
        val before = if (point == 0) "0" else whole(words.take(point)) ?: return null
        val after = words.drop(point + 1).map { w -> (VALUES[w]?.toString() ?: w).takeIf { it.all(Char::isDigit) } ?: return null }.joinToString("")
        return if (before.contains('.') || after.isEmpty()) null else "$before.$after"
    }

    private fun whole(words: List<String>): String? {
        if (words.size == 1) words[0].toBigDecimalOrNull()?.let { return it.toPlainString() }
        // Digits said one by one: "one five", "1 5".
        val digits = words.map { w -> VALUES[w]?.takeIf { it < 10 }?.toString() ?: w.takeIf { it.length == 1 && it[0].isDigit() } }
        if (words.size > 1 && digits.all { it != null }) return digits.joinToString("").trimStart('0').ifEmpty { "0" }
        var total = 0L
        var part = 0L
        // What the next word may still add to: a number below it.
        var room = Long.MAX_VALUE
        for (w in words) {
            if (w == "and") continue
            val scale = SCALES[w]
            when {
                scale == 100L -> { if (part >= 10) return null; part = maxOf(part, 1) * 100; room = 100 }
                scale != null -> { if (total > 0) return null; total = maxOf(part, 1) * scale; part = 0; room = scale }
                else -> {
                    val n = VALUES[w]?.toLong() ?: w.toLongOrNull() ?: return null
                    // "twenty four" adds up; "twenty fifteen" and "four twenty" are not one number.
                    if (n >= room) return null
                    part += n
                    room = if (n in 20..90 && n % 10 == 0L) 10 else 0
                }
            }
        }
        return (total + part).toString()
    }

    /** Said alone, these can only be the number. */
    private val SOUND_ALIKES = mapOf("to" to "2", "too" to "2", "for" to "4", "won" to "1", "ate" to "8")
    private val SCALES = mapOf("hundred" to 100L, "thousand" to 1000L)
    private val VALUES: Map<String, Int> = (
        listOf(
            "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
            "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
        ).mapIndexed { i, w -> w to i } +
            listOf("twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety").mapIndexed { i, w -> w to (i + 2) * 10 }
        ).toMap()
}
