package com.d365fo.mobileops.remote

import com.d365fo.mobileops.data.remote.dto.ItemUnitsKeyDto
import com.d365fo.mobileops.data.remote.dto.ItemUnitsRequestBody
import com.d365fo.mobileops.data.remote.dto.ItemUnitsServiceRequest
import com.d365fo.mobileops.data.remote.dto.rowsJson
import com.google.common.truth.Truth.assertThat
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Test

/**
 * AOS cannot bind an inbound JSON array to a List of a custom X++ class, so these requests carry
 * their lists as JSON strings the X++ contracts parse themselves. The member names inside each
 * string are the ones the contracts read (HSMobileOpsItemUnitsRequest.parmItemsJson etc.).
 */
class InboundListJsonTest {

    private val json = Json { encodeDefaults = true }

    private fun request(encoded: String): JsonObject = Json.parseToJsonElement(encoded).jsonObject["_request"]!!.jsonObject

    /** A *Json member: a string (not an array) holding a JSON array. */
    private fun embedded(request: JsonObject, member: String): JsonArray {
        val value = request[member]!!.jsonPrimitive
        assertThat(value.isString).isTrue()
        return Json.parseToJsonElement(value.content).jsonArray
    }

    @Test
    fun `getItemUnits sends its keys as ItemsJson`() {
        val body = ItemUnitsRequestBody(
            dataAreaId = "bsp",
            itemsJson = rowsJson(ItemUnitsKeyDto.serializer(), listOf(ItemUnitsKeyDto("I1", sizeId = "M"))),
        )
        val request = request(json.encodeToString(ItemUnitsServiceRequest.serializer(), ItemUnitsServiceRequest(body)))

        assertThat(request).doesNotContainKey("Items")
        val key = embedded(request, "ItemsJson").single().jsonObject
        assertThat(key["ItemId"]).isEqualTo(JsonPrimitive("I1"))
        assertThat(key["SizeId"]).isEqualTo(JsonPrimitive("M"))
        assertThat(key["ConfigId"]).isEqualTo(JsonPrimitive(""))
    }
}
