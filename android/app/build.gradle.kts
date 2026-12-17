plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.android)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
}

// One version for the whole repository: the desktop app's CalVer in Directory.Build.props, so a
// release tag names the same version on Windows and on the phone.
val calVer: String = Regex("<Version>([^<]+)</Version>")
    .find(rootProject.file("../Directory.Build.props").readText())
    ?.groupValues?.get(1)
    ?: error("Directory.Build.props has no <Version>")
val calVerCode: Int = calVer.split('.').map { it.toInt() }.let { (yy, feature, patch) -> yy * 10000 + feature * 100 + patch }

android {
    namespace = "org.maccoss.dailydocket"
    compileSdk = 35

    defaultConfig {
        applicationId = "org.maccoss.dailydocket"
        // 26 for java.time, which the file formats' dates and offsets need.
        minSdk = 26
        targetSdk = 35
        versionCode = calVerCode
        versionName = calVer
    }

    // A release keystore comes from the environment (CI secrets) when it exists. Without one the
    // release build is signed with the debug key, so a local build still installs; an update only
    // installs over an APK signed with the same key, so keep to one key per phone.
    val keystore = System.getenv("DAILYDOCKET_ANDROID_KEYSTORE")
    signingConfigs {
        if (keystore != null) {
            create("release") {
                storeFile = file(keystore)
                storePassword = System.getenv("DAILYDOCKET_ANDROID_KEYSTORE_PASSWORD")
                keyAlias = System.getenv("DAILYDOCKET_ANDROID_KEY_ALIAS")
                keyPassword = System.getenv("DAILYDOCKET_ANDROID_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = if (keystore != null) signingConfigs.getByName("release") else signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
        allWarningsAsErrors = true
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    packaging {
        resources.excludes += "/META-INF/{AL2.0,LGPL2.1}"
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(platform(libs.androidx.compose.bom))
    implementation(libs.androidx.compose.ui)
    implementation(libs.androidx.compose.material3)
    implementation(libs.androidx.compose.icons)
    implementation(libs.androidx.compose.ui.tooling.preview)
    implementation(libs.androidx.glance.appwidget)
    implementation(libs.androidx.glance.material3)
    implementation(libs.androidx.work.runtime)
    implementation(libs.okhttp)
    implementation(libs.kotlinx.serialization.json)
    implementation(libs.snakeyaml)
    implementation(libs.reorderable)

    testImplementation(libs.junit)
    testImplementation(libs.okhttp.mockwebserver)
}
