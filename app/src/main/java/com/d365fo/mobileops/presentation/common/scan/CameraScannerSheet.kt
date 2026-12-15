package com.d365fo.mobileops.presentation.common.scan

import android.Manifest
import android.content.pm.PackageManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import android.util.Size
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.Preview
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.size
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.padding
import com.d365fo.mobileops.presentation.common.components.SquareButton as Button
import androidx.compose.material3.MaterialTheme
import com.d365fo.mobileops.presentation.common.components.SquareOutlinedButton as OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens
import timber.log.Timber
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors

/**
 * Full-screen camera scanner.
 *
 * The camera is the *fallback* input, not the primary one — a rugged handheld's laser wedge
 * is faster and works in the dark. This exists for phones and tablets without an imager, and
 * for the case where the wedge fails mid-shift and the pallet still has to be received.
 *
 * Analysis runs on its own single-threaded executor with [STRATEGY_KEEP_ONLY_LATEST], so a
 * slow decode drops frames instead of building a backlog the worker sees as lag.
 */
@Composable
fun CameraScannerSheet(
    onDecoded: (String) -> Unit,
    onDismiss: () -> Unit,
    /** The task box over the camera (user, 18 Nov 2026). */
    task: String = "Scan the barcode",
    /** What is being scanned: with Confirm camera scans on, it decides whether the worker taps Use (4 Dec 2026). */
    field: com.d365fo.mobileops.data.sync.CameraField = com.d365fo.mobileops.data.sync.CameraField.OTHER,
) {
    val context = LocalContext.current
    val confirm = remember(field) { cameraConfirms(context, field) }
    var hasPermission by remember {
        mutableStateOf(
            ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                PackageManager.PERMISSION_GRANTED,
        )
    }

    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { granted ->
        hasPermission = granted
        if (!granted) onDismiss()
    }

    // Asking on open rather than on app start: a permission prompt makes sense to a worker
    // the moment they tap the camera button, and means nothing during a shift login.
    LaunchedEffect(Unit) {
        if (!hasPermission) permissionLauncher.launch(Manifest.permission.CAMERA)
    }

    Dialog(
        onDismissRequest = onDismiss,
        properties = DialogProperties(usePlatformDefaultWidth = false),
    ) {
        // Opened from a bottom button row: its buttons are not that row's (Cancel filled the
        // whole screen, 18 Nov 2026).
        androidx.compose.runtime.CompositionLocalProvider(com.d365fo.mobileops.presentation.common.focus.LocalInActionRow provides false) {
        Box(
            modifier = Modifier
                .fillMaxSize()
                .background(Color.Black),
        ) {
            if (hasPermission && confirm) {
                ConfirmCamera(task = task, onUse = onDecoded, onDismiss = onDismiss)
            } else if (hasPermission) {
                CameraPreview(onDecoded = onDecoded)
                ScanReticle()
            } else {
                Column(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(WarehouseDimens.ScreenPadding),
                    verticalArrangement = Arrangement.Center,
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Text(
                        text = "Camera access is needed to scan barcodes.",
                        style = MaterialTheme.typography.bodyLarge,
                        color = Color.White,
                    )
                    Button(
                        onClick = { permissionLauncher.launch(Manifest.permission.CAMERA) },
                        modifier = Modifier
                            .padding(top = WarehouseDimens.ItemSpacing)
                            .heightIn(min = WarehouseDimens.MinTouchTarget),
                    ) {
                        Text("Allow camera")
                    }
                }
            }

            if (!(hasPermission && confirm)) {
            com.d365fo.mobileops.presentation.common.focus.FocusTaskBox(
                com.d365fo.mobileops.presentation.common.focus.FocusTask(task, icon = com.d365fo.mobileops.presentation.common.focus.TaskIcons.Scan),
                Modifier
                    .align(Alignment.TopCenter)
                    .padding(horizontal = 16.dp, vertical = 24.dp),
            )
            // White, as every Cancel - the outlined one was lost on a dark camera picture.
            com.d365fo.mobileops.presentation.common.focus.FocusButton(
                "Cancel",
                onClick = onDismiss,
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .padding(horizontal = 16.dp, vertical = 32.dp)
                    .fillMaxWidth(),
            )
            }
        }
        }
    }
}

@dagger.hilt.EntryPoint
@dagger.hilt.InstallIn(dagger.hilt.components.SingletonComponent::class)
interface CameraScanEntryPoint {
    fun cameraScanSettings(): com.d365fo.mobileops.data.sync.CameraScanSettings
}

/** Whether this company asks for a tap on [field]; never in previews and tests without Hilt. */
private fun cameraConfirms(context: android.content.Context, field: com.d365fo.mobileops.data.sync.CameraField): Boolean = runCatching {
    dagger.hilt.android.EntryPointAccessors.fromApplication(context.applicationContext, CameraScanEntryPoint::class.java)
        .cameraScanSettings().confirms(field)
}.getOrDefault(false)

/**
 * Confirm camera scans (user, 4 Dec 2026, as Microsoft's warehouse app): the camera keeps running and
 * frames every barcode it reads - the chosen one yellow, the others white to tap - and the dock shows
 * the chosen value in full. Nothing goes to the field until the worker taps Use; Rescan starts again.
 */
@Composable
private fun ConfirmCamera(task: String, onUse: (String) -> Unit, onDismiss: () -> Unit) {
    // Every barcode seen lately, by value: its latest read, when it was last seen, and its number (first seen = 1).
    var seen by remember { mutableStateOf<Map<String, Seen>>(emptyMap()) }
    var picture by remember { mutableStateOf(androidx.compose.ui.unit.IntSize.Zero) }
    var picked by remember { mutableStateOf<CameraRead?>(null) }
    var next by remember { mutableStateOf(1) }
    // Once two or more barcodes were seen, every one stays listed until Rescan, even after the camera moves away (user, 5 Dec 2026).
    var listed by remember { mutableStateOf(false) }
    var frameAt by remember { mutableStateOf(0L) }
    val main = remember { android.os.Handler(android.os.Looper.getMainLooper()) }
    val onFrame: (List<CameraRead>, Int, Int) -> Unit = { found, w, h ->
        main.post {
            val now = System.currentTimeMillis()
            picture = androidx.compose.ui.unit.IntSize(w, h)
            // A barcode missing from a frame or two (a shaky hand) keeps its frame and row for a moment instead of blinking.
            frameAt = now
            // Unconfirmed reads (seen in one frame only) are dropped once out of the picture, even when listed.
            val kept = seen.filterValues { (listed && it.hits >= CONFIRM_FRAMES) || now - it.at <= HOLD_MS }.toMutableMap()
            if (kept.values.none { it.number > 0 }) next = 1
            found.distinctBy { it.value }.forEach { r ->
                val old = kept[r.value]
                val hits = (old?.hits ?: 0) + 1
                // Numbered only once confirmed: a misread off a screen or a creased label (Honor, 7 Dec 2026:
                // 6400004010069 next to the real 2000000010069) is one frame, a real barcode is many.
                val number = old?.number?.takeIf { it > 0 } ?: if (hits >= CONFIRM_FRAMES) next++ else 0
                kept[r.value] = Seen(r, now, number, hits)
            }
            seen = kept
            if (kept.values.count { it.hits >= CONFIRM_FRAMES } > 1) listed = true
            val confirmed = found.filter { (kept[it.value]?.hits ?: 0) >= CONFIRM_FRAMES }
            if (picked == null && confirmed.isNotEmpty()) picked = nearestCentre(confirmed, w, h)
        }
    }
    // Several barcodes in view (user, 4 Dec 2026: "build A"): numbered on the picture and listed under it.
    // Frames only for barcodes in the picture now; the list keeps every one seen.
    val all = seen.values.filter { it.hits >= CONFIRM_FRAMES }.sortedBy { it.number }
    val inView = all.filter { frameAt - it.at <= HOLD_MS }
    val many = listed
    Column(Modifier.fillMaxSize()) {
        var view by remember { mutableStateOf(androidx.compose.ui.unit.IntSize.Zero) }
        Box(
            Modifier
                .weight(1f)
                .fillMaxWidth()
                .onSizeChanged { view = it },
        ) {
            CameraPreview(onDecoded = {}, onFrame = onFrame)
            val density = androidx.compose.ui.platform.LocalDensity.current
            if (picture.width > 0 && view.width > 0) {
                // The preview fills the view (FILL_CENTER) from the same 16:9 picture the analyser reads.
                val scale = maxOf(view.width / picture.width.toFloat(), view.height / picture.height.toFloat())
                val dx = (view.width - picture.width * scale) / 2f
                val dy = (view.height - picture.height * scale) / 2f
                inView.forEach { s ->
                    val r = s.read
                    val b = r.box ?: return@forEach
                    val on = r.value == picked?.value
                    val edge = if (on) Color(0xFFF1C21B) else Color.White
                    with(density) {
                        Box(
                            Modifier
                                .offset((b.left * scale + dx).toDp(), (b.top * scale + dy).toDp())
                                .size((b.width() * scale).toDp(), (b.height() * scale).toDp())
                                .border(3.dp, edge)
                                .clickable { picked = r },
                        )
                        if (many) {
                            // The barcode's number, on its frame's top-right corner, as in the list below.
                            Box(
                                Modifier
                                    .offset((b.right * scale + dx).toDp() - 13.dp, (b.top * scale + dy).toDp() - 13.dp)
                                    .size(26.dp)
                                    .background(edge, androidx.compose.foundation.shape.CircleShape)
                                    .clickable { picked = r },
                                contentAlignment = Alignment.Center,
                            ) { Text("${s.number}", color = Color(0xFF161616), style = MaterialTheme.typography.labelLarge) }
                        } else {
                            Text(
                                text = r.value,
                                color = edge,
                                style = MaterialTheme.typography.bodyMedium.copy(fontFamily = androidx.compose.ui.text.font.FontFamily.Monospace),
                                modifier = Modifier
                                    .offset((b.left * scale + dx).toDp(), (b.bottom * scale + dy).toDp() + 4.dp)
                                    .background(Color(0xFF161616))
                                    .padding(horizontal = 8.dp, vertical = 3.dp),
                            )
                        }
                    }
                }
            }
            com.d365fo.mobileops.presentation.common.focus.FocusTaskBox(
                com.d365fo.mobileops.presentation.common.focus.FocusTask(task, icon = com.d365fo.mobileops.presentation.common.focus.TaskIcons.Scan),
                Modifier
                    .align(Alignment.TopCenter)
                    .padding(horizontal = 16.dp, vertical = 24.dp),
            )
        }
        // The dock: what was read, in full (never cut), and the worker's choice.
        Column(
            Modifier
                .fillMaxWidth()
                .background(Color.White)
                .padding(vertical = 14.dp),
        ) {
            val p = picked
            if (many) {
                androidx.compose.foundation.layout.Row(
                    Modifier.padding(horizontal = 16.dp).padding(bottom = 8.dp),
                    verticalAlignment = Alignment.Bottom,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Text(if (inView.size == all.size) "${all.size} barcodes in view" else "${all.size} barcodes read", style = MaterialTheme.typography.titleSmall, color = Color(0xFF161616))
                    Text("Tap the one you want", style = MaterialTheme.typography.bodySmall, color = Color(0xFF525252))
                }
                // The picked barcode stays listed even when it has just left the picture.
                val rows = all.map { it.number to it.read } +
                    (if (p != null && all.none { it.read.value == p.value }) listOf(0 to p) else emptyList())
                Column(
                    Modifier
                        .heightIn(max = 260.dp)
                        .verticalScroll(rememberScrollState()),
                ) {
                    rows.forEach { (n, r) ->
                        val on = r.value == p?.value
                        androidx.compose.foundation.layout.Row(
                            Modifier
                                .fillMaxWidth()
                                .background(if (on) Color(0xFFFCF4D6) else Color.White)
                                .border(androidx.compose.foundation.BorderStroke(0.5.dp, Color(0xFFE0E0E0)))
                                .clickable { picked = r }
                                .padding(horizontal = 16.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            Box(
                                Modifier
                                    .size(26.dp)
                                    .background(if (on) Color(0xFFF1C21B) else Color(0xFFE0E0E0), androidx.compose.foundation.shape.CircleShape),
                                contentAlignment = Alignment.Center,
                            ) { Text(if (n > 0) "$n" else "-", color = Color(0xFF161616), style = MaterialTheme.typography.labelLarge) }
                            Column(Modifier.weight(1f)) {
                                Text(
                                    r.value,
                                    style = MaterialTheme.typography.titleMedium.copy(fontFamily = androidx.compose.ui.text.font.FontFamily.Monospace),
                                    color = Color(0xFF161616),
                                )
                                Text("${r.format} · ${r.value.length} characters", style = MaterialTheme.typography.bodySmall, color = Color(0xFF525252))
                            }
                        }
                    }
                }
            } else {
                Column(Modifier.padding(horizontal = 16.dp)) {
                    Text(
                        if (p == null) "POINT THE CAMERA AT THE BARCODE" else "CAMERA READ",
                        style = MaterialTheme.typography.labelMedium,
                        color = Color(0xFF6F6F6F),
                    )
                    if (p != null) {
                        Text(
                            p.value,
                            style = MaterialTheme.typography.titleLarge.copy(fontFamily = androidx.compose.ui.text.font.FontFamily.Monospace),
                            color = Color(0xFF161616),
                            modifier = Modifier.padding(top = 4.dp),
                        )
                        Text("${p.format} · ${p.value.length} characters", style = MaterialTheme.typography.bodyMedium, color = Color(0xFF525252))
                    }
                }
            }
            androidx.compose.foundation.layout.Row(
                Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp)
                    .padding(top = 14.dp),
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                com.d365fo.mobileops.presentation.common.focus.FocusButton("Cancel", onClick = onDismiss, modifier = Modifier.weight(1f), compact = true)
                com.d365fo.mobileops.presentation.common.focus.FocusButton(
                    "Rescan", onClick = { picked = null; seen = emptyMap(); next = 1; listed = false }, modifier = Modifier.weight(1f), enabled = p != null, compact = true,
                )
                com.d365fo.mobileops.presentation.common.focus.FocusButton(
                    "Use", onClick = { p?.let { onUse(it.value) } }, modifier = Modifier.weight(1f), primary = true, enabled = p != null, compact = true,
                )
            }
        }
    }
}

/** A barcode seen by the confirm camera: its latest read, when it was last in the picture, and its number in the list. */
private data class Seen(val read: CameraRead, val at: Long, val number: Int, val hits: Int = CONFIRM_FRAMES)

/** Frames a value must be read in, exactly the same, before it is listed or picked. */
private const val CONFIRM_FRAMES = 2

/** The barcode nearest the middle of the picture: the one the worker is aiming at. */
private fun nearestCentre(reads: List<CameraRead>, w: Int, h: Int): CameraRead = reads.minBy { r ->
    val b = r.box ?: return@minBy Float.MAX_VALUE
    val x = b.exactCenterX() - w / 2f
    val y = b.exactCenterY() - h / 2f
    x * x + y * y
}

/** How long frames stay after the label leaves the picture. */
private const val HOLD_MS = 800L

@Composable
private fun CameraPreview(onDecoded: (String) -> Unit, onFrame: ((List<CameraRead>, Int, Int) -> Unit)? = null) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val currentOnDecoded by rememberUpdatedState(onDecoded)

    val executor: ExecutorService = remember { Executors.newSingleThreadExecutor() }
    val currentOnFrame by rememberUpdatedState(onFrame)
    val analyzer = remember {
        BarcodeAnalyzer(
            onDecoded = { currentOnDecoded(it) },
            onFrame = if (onFrame == null) null else { reads, w, h -> currentOnFrame?.invoke(reads, w, h) },
        )
    }

    DisposableEffect(Unit) {
        onDispose {
            analyzer.release()
            executor.shutdown()
        }
    }

    // Bound again when the screen turns, so the picture and the barcode frames stay upright.
    androidx.compose.runtime.key(androidx.compose.ui.platform.LocalConfiguration.current.orientation) {
    AndroidView(
        modifier = Modifier.fillMaxSize(),
        factory = { ctx ->
            val previewView = PreviewView(ctx).apply {
                scaleType = PreviewView.ScaleType.FILL_CENTER
            }
            val providerFuture = ProcessCameraProvider.getInstance(ctx)

            providerFuture.addListener({
                runCatching {
                    val provider = providerFuture.get()

                    // Preview and analysis both 16:9, so a barcode's frame lands where the worker sees it.
                    val preview = Preview.Builder()
                        .setResolutionSelector(
                            ResolutionSelector.Builder()
                                .setAspectRatioStrategy(androidx.camera.core.resolutionselector.AspectRatioStrategy.RATIO_16_9_FALLBACK_AUTO_STRATEGY)
                                .build(),
                        )
                        .build().also {
                        it.setSurfaceProvider(previewView.surfaceProvider)
                    }

                    val analysis = ImageAnalysis.Builder()
                        // Drop stale frames rather than queue them; a backlog reads as lag.
                        .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                        // Without this, CameraX's default analysis resolution (well under
                        // 1080p) is fine for a coarse EAN/CODE128 barcode but not nearly
                        // enough pixels to resolve a dense QR's fine module grid - this was
                        // the actual cause of the license-certificate QR never scanning, not
                        // the QR's own density (confirmed: an independent decoder read the
                        // same QR image fine at full resolution).
                        .setResolutionSelector(
                            ResolutionSelector.Builder()
                                .setAspectRatioStrategy(androidx.camera.core.resolutionselector.AspectRatioStrategy.RATIO_16_9_FALLBACK_AUTO_STRATEGY)
                                .setResolutionStrategy(
                                    ResolutionStrategy(
                                        Size(1920, 1080),
                                        ResolutionStrategy.FALLBACK_RULE_CLOSEST_HIGHER_THEN_LOWER,
                                    ),
                                )
                                .build(),
                        )
                        .build()
                        .also { it.setAnalyzer(executor, analyzer) }

                    provider.unbindAll()
                    provider.bindToLifecycle(
                        lifecycleOwner,
                        CameraSelector.DEFAULT_BACK_CAMERA,
                        preview,
                        analysis,
                    )
                }.onFailure { Timber.e(it, "camera bind failed") }
            }, ContextCompat.getMainExecutor(ctx))

            previewView
        },
    )
    }
}

/** A plain aiming guide. Deliberately minimal — the worker needs the label, not chrome. */
@Composable
private fun ScanReticle() {
    Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        Box(
            modifier = Modifier
                .fillMaxWidth(0.8f)
                .height(2.dp)
                .background(Color(0xFFFFC61A)),
        )
    }
}
