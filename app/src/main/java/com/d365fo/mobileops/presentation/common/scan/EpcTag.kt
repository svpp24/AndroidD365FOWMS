package com.d365fo.mobileops.presentation.common.scan

/**
 * RFID tags (user, 20 Dec 2026). A reader's service (Zebra DataWedge with RFID input on) broadcasts them the way it does
 * barcodes: the tag's EPC in hexadecimal, often many in one broadcast. An EPC of the GS1 scheme SGTIN (EPC Tag Data
 * Standard, headers 30 and 36) holds the item's GTIN, the number in its barcode, and a serial that makes each tag unique.
 */
object EpcTag {
    /** The tags in one broadcast, or null when it is a barcode. */
    fun split(raw: String): List<String>? {
        val parts = raw.trim().uppercase().split(SEPARATORS).filter { it.isNotEmpty() }
        if (parts.isEmpty() || !parts.all(::looksLikeTag)) return null
        return parts.distinct()
    }

    /** 24 hex characters that a barcode would not be (a letter among them), or a readable SGTIN. */
    private fun looksLikeTag(v: String): Boolean =
        (v.length == EPC96 && v.all { it in HEX } && v.any { it in 'A'..'F' }) || gtin(v) != null

    /** The GTIN-14 in an SGTIN tag; null for any other kind of tag. */
    fun gtin(epc: String): String? {
        val v = epc.trim().uppercase()
        if (!v.all { it in HEX }) return null
        val fits = (v.length == EPC96 && v.startsWith("30")) || (v.length in 50..52 && v.startsWith("36"))
        if (!fits) return null
        // Header 8, filter 3, partition 3, then company prefix and item reference: 44 bits together.
        val bits = java.math.BigInteger(v.take(EPC96), 16)
        fun at(from: Int, count: Int): Long =
            bits.shiftRight(96 - from - count).and(java.math.BigInteger.ONE.shiftLeft(count).subtract(java.math.BigInteger.ONE)).toLong()
        val (companyBits, companyDigits) = PARTITIONS.getOrNull(at(11, 3).toInt()) ?: return null
        val company = at(14, companyBits).toString().padStart(companyDigits, '0')
        val item = at(14 + companyBits, 44 - companyBits).toString().padStart(13 - companyDigits, '0')
        if (company.length != companyDigits || item.length != 13 - companyDigits) return null
        val body = item.first() + company + item.drop(1)
        val sum = body.mapIndexed { i, c -> (c - '0') * if (i % 2 == 0) 3 else 1 }.sum()
        return body + (10 - sum % 10) % 10
    }

    /** The ways a barcode table can hold that number: GTIN-14, EAN-13, UPC-12, EAN-8. */
    fun barcodes(gtin: String): List<String> = listOf(14, 13, 12, 8).mapNotNull { n ->
        gtin.takeLast(n).takeIf { gtin.dropLast(n).all { c -> c == '0' } }
    }

    private const val EPC96 = 24
    private const val HEX = "0123456789ABCDEF"
    private val SEPARATORS = Regex("[\\s,;|]+")

    /** Partition 0 to 6: the company prefix's bits and digits. */
    private val PARTITIONS = listOf(40 to 12, 37 to 11, 34 to 10, 30 to 9, 27 to 8, 24 to 7, 20 to 6)
}
