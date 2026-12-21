plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// Release signing: values come from ~/.gradle/gradle.properties or environment variables
// (PHONEBOX_STORE_FILE, PHONEBOX_STORE_PASSWORD, PHONEBOX_KEY_ALIAS, PHONEBOX_KEY_PASSWORD).
// Without them, release builds fall back to the pinned fork debug key so the project still builds.
fun signingValue(name: String): String? =
    (project.findProperty(name) as String?) ?: System.getenv(name)

android {
    namespace = "net.oxog.phonebox.deskpanel"
    compileSdk = 35

    defaultConfig {
        // Fresh install id: sideloads next to TRY1/g19 (f947…) without uninstall. Kotlin namespace stays deskpanel.
        applicationId = "net.oxog.phonebox.gtech"
        minSdk = 21 // Android 5.0; see CONTRIBUTING.md before changing it
        targetSdk = 35
        versionCode = 202
        versionName = "1.0.2"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        buildConfigField("boolean", "HOME_WIDGETS", "false")
    }

    // lean = g19-shaped APK (no AppWidgets). widgets = installable home-screen widgets channel.
    // Canonical g19 download stays untouched; widgets APK is a separate downloads asset.
    flavorDimensions += "features"
    productFlavors {
        create("lean") {
            dimension = "features"
            isDefault = true
        }
        create("widgets") {
            dimension = "features"
            buildConfigField("boolean", "HOME_WIDGETS", "true")
            // Same applicationId as lean (net.oxog.phonebox.gtech) so USB authority is {applicationId}.usb.
        }
    }

    signingConfigs {
        // Match the known-installable gtech.19 style: Android Debug keystore + (post-sign) v1+v2 only.
        // gtech.22–24 self-signed / v3 builds failed to sideload on the user's phone.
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
        debug {
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
    }

    // homewidget/ is only compiled into the widgets flavor (not lean).
    sourceSets {
        getByName("widgets") {
            java.srcDir("src/homewidget/java")
            res.srcDir("src/homewidget/res")
            manifest.srcFile("src/homewidget/AndroidManifest.xml")
        }
    }

    buildFeatures {
        buildConfig = true
    }

    lint {
        // Unsupported framework calls can crash old phones before the panel opens.
        fatal += "NewApi"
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
    // Keep deps as lean as the known-good gtech.19 APK (androidx.core pulled ProfileInstaller + extra receivers).
    implementation("androidx.webkit:webkit:1.12.1")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    testImplementation("junit:junit:4.13.2")
    // android.jar's org.json is a stub on the JVM; the real one lets the unit tests build and read JSON
    testImplementation("org.json:json:20240303")
}
