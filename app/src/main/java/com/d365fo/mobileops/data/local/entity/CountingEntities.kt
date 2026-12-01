package com.d365fo.mobileops.data.local.entity

/**
 * How a counting journal's lines and counts moved, decided by the server per journal
 * (`TransferMode` on the journal list). DMF: bulk export/import packages. DIRECT: lines and
 * counts in one service call each, for small journals. Journal counting is gone from the app
 * (1 Dec 2026); the column stays on [JournalEntity].
 */
enum class TransferMode {
    DMF,
    DIRECT;

    companion object {
        fun parse(value: String?): TransferMode =
            entries.firstOrNull { it.name.equals(value?.trim(), ignoreCase = true) } ?: DMF
    }
}
