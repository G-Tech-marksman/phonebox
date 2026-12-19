plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

fun signingValue(name: String): String? =
    (project.findProperty(name) as String?) ?: System.getenv(name)

android {
    namespace = "net.oxog.phonebox.servermanager"
    compileSdk = 35

    defaultConfig {
        applicationId = "net.oxog.phonebox.servermanager"
        minSdk = 21
        targetSdk = 35
        versionCode = 5
        versionName = "0.9.29-gtech.53"
        buildConfigField("String", "VERSION_NAME_DISPLAY", "\"0.9.29-gtech.53\"")
    }

    buildFeatures {
        buildConfig = true
    }

    signingConfigs {
        val storeFile = signingValue("PHONEBOX_STORE_FILE")
        val forkDebug = rootProject.file("signing/gtech-debug.keystore")
        if (storeFile != null && file(storeFile).exists()) {
            create("release") {
                this.storeFile = file(storeFile)
                storePassword = signingValue("PHONEBOX_STORE_PASSWORD")
                keyAlias = signingValue("PHONEBOX_KEY_ALIAS")
                keyPassword = signingValue("PHONEBOX_KEY_PASSWORD")
            }
        } else if (forkDebug.exists()) {
            create("release") {
                this.storeFile = forkDebug
                storePassword = "android"
                keyAlias = "androiddebugkey"
                keyPassword = "android"
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions {
        jvmTarget = "17"
    }
}

dependencies {
    // Settings shell embeds the real Settings page; side menu is native.
    implementation("androidx.webkit:webkit:1.12.1")
    implementation("androidx.core:core-ktx:1.13.1")
}
