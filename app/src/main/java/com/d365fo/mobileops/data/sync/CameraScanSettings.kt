package com.d365fo.mobileops.data.sync

import com.d365fo.mobileops.data.security.SecureStore
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import timber.log.Timber
import javax.inject.Inject
import javax.inject.Singleton

/** Confirm camera scans (user, 4 Dec 2026): a setting of this handheld, in the app's Settings › Camera scanning. */
@Serializable
data class CameraScanDto(
    @SerialName("Confirm") val confirm: Boolean = false,
    /** "Every" field, or "Documents": item barcodes are still taken at once. */
    @SerialName("AskOn") val askOn: String = ASK_DOCUMENTS,
    /** Use the camera (user, 7 Dec 2026, default off): camera buttons and the Type it / Use camera popup. */
    @SerialName("Use") val use: Boolean = false,
) {
    companion object {
        const val ASK_EVERY = "Every"
        const val ASK_DOCUMENTS = "Documents"
    }
}

/** What the camera is reading for: decides whether a confirm-camera-scans company asks for the tap. */
enum class CameraField {
    /** An item barcode: asked only when the company asks on every field. */
    ITEM,
    /** Orders, work IDs, license plates, locations, batches - "documents and plates". */
    OTHER,
    /** Connection and licence QR codes: never asked. */
    SETUP,
}

/** This handheld's camera-scan setting ("camera settings has to live in app", 4 Dec 2026). Off until changed. */
@Singleton
class CameraScanSettings @Inject constructor(
    private val secureStore: SecureStore,
    private val json: Json,
) {
    private val _current = MutableStateFlow(load())
    val current: StateFlow<CameraScanDto> = _current.asStateFlow()

    fun set(confirm: Boolean, askOn: String = _current.value.askOn) {
        save(_current.value.copy(confirm = confirm, askOn = if (askOn == CameraScanDto.ASK_EVERY) CameraScanDto.ASK_EVERY else CameraScanDto.ASK_DOCUMENTS))
    }

    /** Settings › Camera › Use the camera. Setup and licence QR codes use the camera either way. */
    fun setUse(use: Boolean) = save(_current.value.copy(use = use))

    private fun save(next: CameraScanDto) {
        if (next == _current.value) return
        Timber.i("camera scans: use %s, confirm %s, ask on %s", next.use, next.confirm, next.askOn)
        _current.value = next
        secureStore.putString(KEY, json.encodeToString(CameraScanDto.serializer(), next))
    }

    /** Whether a camera scan for [field] waits for the worker's tap. */
    fun confirms(field: CameraField): Boolean = confirms(_current.value, field)

    private fun load(): CameraScanDto = runCatching {
        secureStore.getString(KEY)?.let { json.decodeFromString(CameraScanDto.serializer(), it) }
    }.getOrNull() ?: CameraScanDto()

    companion object {
        private const val KEY = "camera_scan_settings"

        fun confirms(s: CameraScanDto, field: CameraField): Boolean = s.confirm && when (field) {
            CameraField.SETUP -> false
            CameraField.ITEM -> s.askOn == CameraScanDto.ASK_EVERY
            CameraField.OTHER -> true
        }
    }
}
