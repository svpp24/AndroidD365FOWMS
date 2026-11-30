import java.time.LocalDate
import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    // No kotlin-android: AGP 9 compiles Kotlin itself. The root build keeps that plugin on the
    // classpath (apply false), which sets the Kotlin version AGP's built-in support uses.
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
    alias(libs.plugins.ksp)
    alias(libs.plugins.hilt)
    alias(libs.plugins.junit5)
    alias(libs.plugins.baselineprofile)
}

/** Secrets live in local.properties (dev machines) or CI env vars. Never in VCS. */
val secrets = Properties().apply {
    val f = rootProject.file("local.properties")
    if (f.exists()) f.inputStream().use { load(it) }
}
/**
 * A key present but blank counts as absent. local.properties ships as a template with every
 * key listed and empty, so treating "" as a real value silently defeats every default and
 * produces config that looks populated but is not.
 */
fun secret(key: String, default: String = ""): String =
    secrets.getProperty(key)?.takeIf { it.isNotBlank() }
        ?: System.getenv(key)?.takeIf { it.isNotBlank() }
        ?: default

/** The release version, from version.properties - see the notes in that file. */
val appVersion = Properties().apply { rootProject.file("version.properties").inputStream().use { load(it) } }
fun versionPart(key: String): Int = appVersion.getProperty(key).trim().toInt().also {
    require(it in 0..99) { "$key in version.properties must be 0-99 (got $it)" }
}
val versionMajor = versionPart("VERSION_MAJOR")
val versionMinor = versionPart("VERSION_MINOR")
val versionPatch = versionPart("VERSION_PATCH")

/**
 * The commit the build came from, so a device in the field can be traced to its exact source -
 * "-dirty" when it was built with uncommitted changes, which a release build should never be.
 */
val gitCommit: String = runCatching {
    providers.exec { commandLine("git", "describe", "--always", "--dirty", "--abbrev=7") }.standardOutput.asText.get().trim()
}.getOrDefault("").ifBlank { "unknown" }
val buildDate: String = LocalDate.now().toString()

android {
    namespace = "com.d365fo.mobileops"
    // 37.1+ for Compose 1.13 (BOM 2026.11); targetSdk stays 36. AGP 9 names minor SDK levels
    // this way - plain `compileSdk = 37` is 37.0.
    compileSdk {
        version = release(37) { minorApiLevel = 2 }
    }

    defaultConfig {
        // Ship ARM only. The x86 and x86_64 slices exist for emulators and account for 18.7 MB
        // of native code - roughly a third of the apk - that no handheld will ever load. The
        // target device reports "armeabi-v7a,armeabi"; arm64 stays for newer hardware.
        //
        // This is the single largest size win available, and it costs nothing except the ability
        // to run on an x86 emulator, which this project cannot do anyway: VT-x is disabled in
        // the development machine's firmware, so every test has run on real hardware.
        ndk {
            abiFilters += listOf("armeabi-v7a", "arm64-v8a")
        }

        applicationId = "com.d365fo.mobileops"
        minSdk = 26
        targetSdk = 36
        versionCode = versionMajor * 10_000 + versionMinor * 100 + versionPatch
        versionName = "$versionMajor.$versionMinor.$versionPatch"
        // Shown with the version on the sign-in screen and in Settings.
        buildConfigField("String", "GIT_COMMIT", "\"$gitCommit\"")
        buildConfigField("String", "BUILD_DATE", "\"$buildDate\"")

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"

        // Azure AD
        buildConfigField("String", "AAD_TENANT_ID", "\"${secret("AAD_TENANT_ID")}\"")
        buildConfigField("String", "AAD_CLIENT_ID", "\"${secret("AAD_CLIENT_ID")}\"")
        // Restored after device-code-only auth proved too operationally painful to run with
        // day to day (admin consent, the public-client-flow toggle, slow AAD polling). Back to
        // compiling in a device-identity client secret, same as before that removal.
        buildConfigField("String", "AAD_CLIENT_SECRET", "\"${secret("AAD_CLIENT_SECRET")}\"")
        // Developer builds only: more app registrations, "clientId,secret;clientId,secret".
        // A fleet is configured by scanning the connection QR code instead (ConnectionQr).
        buildConfigField("String", "AAD_CLIENT_POOL", "\"${secret("AAD_CLIENT_POOL")}\"")

        // Certificate pins (applied to whichever AOS host is active)
        buildConfigField("String", "CERT_PIN_PRIMARY", "\"${secret("D365_CERT_PIN_PRIMARY")}\"")
        buildConfigField("String", "CERT_PIN_BACKUP", "\"${secret("D365_CERT_PIN_BACKUP")}\"")

        // Environment resources — the active one is chosen at runtime (Dev/UAT/Prod switch)
        buildConfigField("String", "D365_COMPANY", "\"${secret("D365_COMPANY")}\"")
        buildConfigField("String", "D365_DEV_RESOURCE", "\"${secret("D365_DEV_RESOURCE")}\"")
        buildConfigField("String", "D365_UAT_RESOURCE", "\"${secret("D365_UAT_RESOURCE")}\"")
        buildConfigField("String", "D365_PROD_RESOURCE", "\"${secret("D365_PROD_RESOURCE")}\"")

        // Offline licensing (certificate-chain design) — see LicenseRootTrustAnchor.kt and
        // licensing/wms_license_tool.py. The root key is public by design (it only ever
        // verifies); RELEASE_SIGNING_CERT_SHA256 is what the app's own startup self-check
        // compares its installed signature against — see D365MobileApp.onCreate.
        buildConfigField("String", "LICENSE_ROOT_PUBLIC_KEY_B64", "\"${secret("LICENSE_ROOT_PUBLIC_KEY_B64")}\"")
        buildConfigField("String", "RELEASE_SIGNING_CERT_SHA256", "\"${secret("RELEASE_SIGNING_CERT_SHA256")}\"")
        // Google Play's app signing key (Play Console > Test and release > App integrity > App
        // signing). Play re-signs every install with it, so a copy from Play carries this
        // certificate, not the upload key above. A public fingerprint, not a secret.
        // Per app: see productFlavors.
        // LICENSE_CHECK=false in local.properties skips license activation and the per-launch
        // license check (LicenseRepository.validate) - for testing a build before a device has
        // a license certificate. On unless set; a build for the fleet must leave it on.
        buildConfigField("boolean", "LICENSE_CHECK", secret("LICENSE_CHECK", "true").toBoolean().toString())
        // The Google Cloud project number linked to this app in Play Console - required by the
        // Play Integrity Standard API (PlayIntegrityTokenProvider). Blank/non-numeric skips the
        // check rather than crashing - see that class's own "never throws" doc comment.
        buildConfigField("String", "INTEGRITY_CLOUD_PROJECT_NUMBER", "\"${secret("INTEGRITY_CLOUD_PROJECT_NUMBER")}\"")

        // Inventory count extensions - each off until its X++ side exists. See FeatureFlags.kt.
        listOf(
            "FEATURE_COUNT_CLAIMS",
            "FEATURE_COUNT_DIRECT",
            "FEATURE_COUNT_LOCATION_FIRST",
            "FEATURE_COUNT_EXCEPTIONS",
            "FEATURE_COUNT_SUPERVISOR",
            "FEATURE_COUNT_OPPORTUNITY",
            "FEATURE_COUNT_DISCREPANCY",
            "FEATURE_COUNT_TRIGGERED_ALERTS",
            "FEATURE_COUNT_LOCATION_TYPES",
            "FEATURE_COUNT_EXTERNAL_COUNTERS",
            "FEATURE_COUNT_ACCURACY",
        ).forEach { flag ->
            buildConfigField("boolean", flag, secret(flag, "false").toBoolean().toString())
        }

        ksp { arg("room.schemaLocation", "$projectDir/schemas") }
    }

    signingConfigs {
        create("release") {
            storeFile = secret("RELEASE_STORE_FILE").takeIf { it.isNotBlank() }?.let { file(it) }
            storePassword = secret("RELEASE_STORE_PASSWORD")
            keyAlias = secret("RELEASE_KEY_ALIAS")
            keyPassword = secret("RELEASE_KEY_PASSWORD")
        }
    }

    // Two apps from one code base (30 Nov 2026): "full" is Inventory hub (com.d365fo.mobileops);
    // "count" is the counting-only app (com.d365fo.mobileops.count), whose Home offers Count,
    // Count control, Activity and Enquiry - receiving, shipping and order creation are left out
    // (WarehouseWorkflow.appHiddenWorkflows). Fixes to sign-in, sync and counting reach both.
    flavorDimensions += "app"
    productFlavors {
        create("full") {
            dimension = "app"
            buildConfigField("boolean", "COUNT_ONLY", "false")
            buildConfigField("String", "DEVICE_ID_SUFFIX", "\"\"")
            buildConfigField("String", "PLAY_SIGNING_CERT_SHA256", "\"4A:41:71:BB:23:9F:B4:02:F0:1F:44:6D:27:36:4F:02:C1:85:ED:6D:8B:99:19:61:B5:1E:4A:2D:55:39:D2:8D\"")
        }
        create("count") {
            dimension = "app"
            applicationIdSuffix = ".count"
            buildConfigField("boolean", "COUNT_ONLY", "true")
            // Its own device under Mobile devices: both apps on one handheld share ANDROID_ID (same
            // signing key), and one device ID with two device keys would refuse the other's tokens.
            buildConfigField("String", "DEVICE_ID_SUFFIX", "\"-C\"")
            // Play's app signing key for this listing. The same as Inventory hub's when the Play
            // listing is created with "use the same key as another app"; otherwise set
            // COUNT_PLAY_SIGNING_CERT_SHA256 in local.properties, or Play installs fail the self-check.
            buildConfigField("String", "PLAY_SIGNING_CERT_SHA256", "\"${secret("COUNT_PLAY_SIGNING_CERT_SHA256", "4A:41:71:BB:23:9F:B4:02:F0:1F:44:6D:27:36:4F:02:C1:85:ED:6D:8B:99:19:61:B5:1E:4A:2D:55:39:D2:8D")}\"")
        }
    }

    buildTypes {
        debug {
            applicationIdSuffix = ".debug"
            // Tells a test build apart wherever the version is shown, including D365FO's device list.
            versionNameSuffix = "-debug"
            isMinifyEnabled = false
            buildConfigField("boolean", "ALLOW_SENSITIVE_LOGGING", "true")
            // Pinning off in debug so Charles/Fiddler can be used against sandboxes.
            buildConfigField("boolean", "CERT_PINNING_ENABLED", "false")
            // Development only: skip the sign-in screen (WorkerSessionRepository.restoreDebugSession).
            buildConfigField("boolean", "DEV_SKIP_SIGN_IN", secret("DEV_SKIP_SIGN_IN", "false").toBoolean().toString())
            listOf("DEV_USER_NAME", "DEV_DISPLAY_NAME", "DEV_WAREHOUSE_ID", "DEV_SITE_ID").forEach { key ->
                buildConfigField("String", key, "\"${secret(key)}\"")
            }
            buildConfigField("boolean", "DEV_SUPERVISOR", secret("DEV_SUPERVISOR", "false").toBoolean().toString())
        }
        release {
            // Nothing from a developer's local.properties ships: a release device is set up by
            // scanning a connection QR code (ConnectionQr), so the secret, the registrations, the
            // tenant and the environment URLs are compiled in blank - an APK can be unpacked.
            listOf(
                "AAD_TENANT_ID", "AAD_CLIENT_ID", "AAD_CLIENT_SECRET", "AAD_CLIENT_POOL",
                "D365_COMPANY", "D365_DEV_RESOURCE", "D365_UAT_RESOURCE", "D365_PROD_RESOURCE",
            ).forEach { key -> buildConfigField("String", key, "\"\"") }
            // Never skips sign-in, whatever local.properties says.
            buildConfigField("boolean", "DEV_SKIP_SIGN_IN", "false")
            listOf("DEV_USER_NAME", "DEV_DISPLAY_NAME", "DEV_WAREHOUSE_ID", "DEV_SITE_ID").forEach { key ->
                buildConfigField("String", key, "\"\"")
            }
            buildConfigField("boolean", "DEV_SUPERVISOR", "false")
            isMinifyEnabled = true
            isShrinkResources = true
            signingConfig = signingConfigs.getByName("release")
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            buildConfigField("boolean", "ALLOW_SENSITIVE_LOGGING", "false")
            buildConfigField("boolean", "CERT_PINNING_ENABLED", "true")
        }
        // For measuring UI performance on a device: the debug app's package, signing key and
        // settings (so it installs over a debug build and keeps its sign-in and downloaded
        // journals), but compiled like release - not debuggable, R8-shrunk. Debug-build frame
        // times are several times worse than what workers see. Never distributed.
        create("perf") {
            initWith(getByName("debug"))
            isDebuggable = false
            isMinifyEnabled = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            matchingFallbacks += listOf("debug")
            signingConfig = signingConfigs.getByName("debug")
            // Debug-signed, so the release-key self-check would refuse it; blank = skip.
            buildConfigField("String", "RELEASE_SIGNING_CERT_SHA256", "\"\"")
        }
        // What :baselineprofile's benchmarks measure (Phase 0 of the performance plan, 20 Nov
        // 2026): compiled like perf, but a device straight out of the box - nothing from
        // local.properties, no skipped sign-in - so every run starts at "Try the demo" and works
        // on DemoBackend's data, never a real tenant. Its own package, so it sits beside a debug
        // or perf install without touching either. Profileable (src/macrobench) so the benchmarks
        // can trace it on a non-rooted device.
        create("macrobench") {
            initWith(getByName("perf"))
            applicationIdSuffix = ".bench"
            versionNameSuffix = "-bench"
            listOf(
                "AAD_TENANT_ID", "AAD_CLIENT_ID", "AAD_CLIENT_SECRET", "AAD_CLIENT_POOL",
                "D365_COMPANY", "D365_DEV_RESOURCE", "D365_UAT_RESOURCE", "D365_PROD_RESOURCE",
                "DEV_USER_NAME", "DEV_DISPLAY_NAME", "DEV_WAREHOUSE_ID", "DEV_SITE_ID",
            ).forEach { key -> buildConfigField("String", key, "\"\"") }
            buildConfigField("boolean", "DEV_SKIP_SIGN_IN", "false")
            buildConfigField("boolean", "DEV_SUPERVISOR", "false")
            buildConfigField("boolean", "ALLOW_SENSITIVE_LOGGING", "false")
            matchingFallbacks += listOf("perf", "debug")
        }
    }
    // perf takes release's no-op HTTP logging, so request logging doesn't skew its timings.
    // Kotlin sources: with AGP 9's built-in Kotlin a directory added to `java` is no longer
    // compiled as Kotlin - it has to be on `kotlin`.
    sourceSets.getByName("perf").kotlin.directories.add("src/release/java")
    sourceSets.getByName("macrobench").kotlin.directories.add("src/release/java")

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
        isCoreLibraryDesugaringEnabled = false
    }
    buildFeatures {
        compose = true
        buildConfig = true
    }

    packaging {
        // Native libs stay uncompressed in the apk, where AGP aligns them to 16 KB so they load
        // in place on 16 KB-page devices (Google Play requires it). The default since minSdk 23;
        // pinned so nothing flips it back to extracting compressed libs.
        jniLibs.useLegacyPackaging = false
        resources.excludes += setOf(
            "/META-INF/{AL2.0,LGPL2.1}",
            "META-INF/LICENSE.md",
            "META-INF/LICENSE-notice.md",
        )
    }

    testOptions {
        unitTests {
            isReturnDefaultValues = true
            isIncludeAndroidResources = true
        }
    }
}

// Was android.kotlinOptions, which Kotlin 2.3 no longer accepts (performance plan, phase 6).
kotlin {
    compilerOptions {
        jvmTarget = org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17
        optIn.addAll(
            "kotlinx.coroutines.ExperimentalCoroutinesApi",
            "androidx.compose.material3.ExperimentalMaterial3Api",
        )
    }
}

// The app's own baseline profile (performance plan, phase 1). Generated from the macrobench
// build's journeys - unconfigured, demo mode, so it needs no tenant and no release key - and
// merged into src/main so release ships the same profile:
//   ./gradlew :app:generateBaselineProfile   (any device at API 33+, or rooted)
// dexLayoutOptimization also writes a startup profile, which lays the startup classes out first
// in the dex so a cold start reads less of the APK.
baselineProfile {
    mergeIntoMain = true
    dexLayoutOptimization = true
    // Generated by hand when the journeys or startup path change - never on every release build.
    automaticGenerationDuringBuild = false
}

// Only macrobench produces it (unconfigured + demo, no release key needed); mergeIntoMain hands
// the result to every build type, release included. The dependency is added by path to the
// configuration the plugin makes for the variant: the plugin's own variants { from(project(..)) }
// passes a Project object, which Gradle 10 refuses.
configurations.matching { it.name == "macrobenchBaselineProfile" }.configureEach {
    dependencies.add(project.dependencies.project(":baselineprofile"))
}

// Which composables can skip and which parameters are unstable - for chasing recomposition.
// Off by default; `./gradlew :app:assembleMacrobench -PcomposeReports` writes them to
// app/build/compose_compiler (see docs/perf/README.md).
if (providers.gradleProperty("composeReports").isPresent) {
    composeCompiler {
        reportsDestination = layout.buildDirectory.dir("compose_compiler")
        metricsDestination = layout.buildDirectory.dir("compose_compiler")
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    // The launch screen stays up until the app knows which screen to show (performance plan, phase 1).
    implementation(libs.androidx.splashscreen)
    // Applies the baseline profile bundled in the APK. Without it the profile ships but is
    // never installed, and the app starts exactly as slowly as before.
    implementation(libs.androidx.profileinstaller)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime)
    implementation(libs.androidx.lifecycle.compose)
    implementation(libs.androidx.lifecycle.viewmodel)
    implementation(libs.androidx.biometric)
    implementation(libs.androidx.datastore)

    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.ui.graphics)
    implementation(libs.compose.ui.tooling.preview)
    implementation(libs.compose.material3)
    implementation(libs.compose.material.icons)
    implementation(libs.compose.navigation)
    debugImplementation(libs.compose.ui.tooling)
    debugImplementation(libs.compose.ui.test.manifest)

    implementation(libs.hilt.android)
    ksp(libs.hilt.compiler)
    implementation(libs.hilt.navigation.compose)
    implementation(libs.hilt.work)
    ksp(libs.hilt.work.compiler)

    implementation(libs.room.runtime)
    implementation(libs.room.ktx)
    ksp(libs.room.compiler)

    implementation(libs.work.runtime)

    implementation(libs.retrofit)
    implementation(libs.retrofit.serialization)
    implementation(libs.okhttp)
    debugImplementation(libs.okhttp.logging)

    implementation(libs.kotlinx.serialization)
    implementation(libs.kotlinx.coroutines)
    implementation(libs.sqlite.ktx)

    implementation(libs.mlkit.barcode)
    implementation(libs.play.integrity)
    // "Update the app" on opening, when Google Play has a newer version (18 Nov 2026).
    implementation(libs.play.app.update)
    implementation(libs.camerax.core)
    implementation(libs.camerax.camera2)
    implementation(libs.camerax.lifecycle)
    implementation(libs.camerax.view)

    implementation(libs.timber)

    testImplementation(libs.junit5.api)
    testImplementation(libs.junit5.params)
    testRuntimeOnly(libs.junit5.engine)
    // Robolectric needs the JUnit4 runner; the vintage engine lets it run on the
    // JUnit Platform alongside the Jupiter tests.
    testImplementation(libs.junit4)
    testRuntimeOnly(libs.junit5.vintage)
    testImplementation(libs.mockk)
    testImplementation(libs.turbine)
    testImplementation(libs.truth)
    testImplementation(libs.kotlinx.coroutines.test)
    testImplementation(libs.okhttp.mockwebserver)
    testImplementation(libs.room.testing)
    testImplementation(libs.robolectric)
    testImplementation(libs.work.testing)

    androidTestImplementation(platform(libs.compose.bom))
    androidTestImplementation(libs.compose.ui.test.junit4)
    androidTestImplementation(libs.androidx.test.runner)
    androidTestImplementation(libs.espresso.core)
    androidTestImplementation(libs.mockk.android)
}
