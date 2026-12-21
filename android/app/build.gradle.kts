import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

// Release signing key lives outside the repo (D:/Keys); without it, release builds fall back to the debug key.
val releaseKey = Properties().apply {
    val f = file("D:/Keys/tune-release.properties")
    if (f.exists()) f.inputStream().use { load(it) }
}

// Account sync: the Firebase project's ids also live in D:/Keys (tune-firebase.properties). Without it, the build has
// no account feature. -PsyncEmulator=127.0.0.1 points the app at the local Firebase emulators (testing; use with
// -PcheckBuild and "adb reverse tcp:9099 tcp:9099" + "adb reverse tcp:8080 tcp:8080").
val firebase = Properties().apply {
    val f = file("D:/Keys/tune-firebase.properties")
    if (f.exists()) f.inputStream().use { load(it) }
}
val syncEmulator = (project.findProperty("syncEmulator") as String?).orEmpty()
fun firebaseValue(key: String, emulatorValue: String) = if (syncEmulator.isNotEmpty()) emulatorValue else firebase.getProperty(key, "")

android {
    namespace = "app.tune"
    compileSdk = 37

    defaultConfig {
        applicationId = "app.tune.music"
        minSdk = 28
        targetSdk = 36
        versionCode = 10
        versionName = "1.8.0"
        buildConfigField("String", "FIREBASE_PROJECT", "\"${firebaseValue("projectId", "demo-tune")}\"")
        buildConfigField("String", "FIREBASE_API_KEY", "\"${firebaseValue("apiKey", "fake")}\"")
        buildConfigField("String", "FIREBASE_WEB_CLIENT", "\"${firebaseValue("webClientId", "")}\"")
        buildConfigField("String", "SYNC_EMULATOR", "\"$syncEmulator\"")
        manifestPlaceholders["cleartext"] = syncEmulator.isNotEmpty().toString()
    }

    signingConfigs {
        if (releaseKey.isNotEmpty()) create("release") {
            storeFile = file(releaseKey.getProperty("storeFile"))
            storePassword = releaseKey.getProperty("storePassword")
            keyAlias = releaseKey.getProperty("keyAlias")
            keyPassword = releaseKey.getProperty("keyPassword")
        }
    }

    buildTypes {
        release {
            // -PcheckBuild installs next to the everyday app (different id) to test the minified build
            if (project.hasProperty("checkBuild")) applicationIdSuffix = ".check"
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
    }
    compileOptions {
        isCoreLibraryDesugaringEnabled = true // NewPipeExtractor uses newer java.* APIs
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    buildFeatures { compose = true; buildConfig = true }
    packaging { resources.excludes += setOf("META-INF/*.md", "META-INF/LICENSE*", "META-INF/NOTICE*") }
}

dependencies {
    coreLibraryDesugaring("com.android.tools:desugar_jdk_libs_nio:2.1.5")

    implementation("androidx.core:core-ktx:1.19.1")
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.11.0")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.11.0")
    implementation("androidx.navigation:navigation-compose:2.10.2")
    implementation(platform("androidx.compose:compose-bom:2026.09.00"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.ui:ui-tooling-preview")
    debugImplementation("androidx.compose.ui:ui-tooling")

    implementation("androidx.media3:media3-exoplayer:1.11.1")
    implementation("androidx.media3:media3-session:1.11.1")
    implementation("androidx.media3:media3-datasource-okhttp:1.11.1")
    implementation("androidx.media3:media3-database:1.11.1")
    implementation("androidx.work:work-runtime-ktx:2.11.2")

    implementation("com.squareup.okhttp3:okhttp:5.5.1")
    // "Continue with Google" (account sync)
    implementation("androidx.credentials:credentials:1.5.0")
    implementation("androidx.credentials:credentials-play-services-auth:1.5.0")
    implementation("com.google.android.libraries.identity.googleid:googleid:1.1.1")
    implementation("androidx.fragment:fragment-ktx:1.8.9") // Play Services pulls in an ancient Fragment otherwise
    implementation("io.coil-kt.coil3:coil-compose:3.6.3")
    implementation("io.coil-kt.coil3:coil-network-okhttp:3.6.3")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.11.0")

    implementation("com.github.TeamNewPipe:NewPipeExtractor:v0.27.1")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250517") // real org.json (Android stubs it in unit tests)
}
