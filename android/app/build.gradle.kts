import java.io.ByteArrayOutputStream

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// Optional override: PHONEBOX_STORE_* must still produce the pinned fork cert
// (android/signing/EXPECTED_CERT_SHA256). Otherwise publish/update-over-install breaks.
fun signingValue(name: String): String? =
    (project.findProperty(name) as String?) ?: System.getenv(name)

val forkDebugKeystore = rootProject.file("signing/gtech-debug.keystore")
val expectedCertFile = rootProject.file("signing/EXPECTED_CERT_SHA256")
val expectedCertSha256: String =
    expectedCertFile.takeIf { it.exists() }
        ?.readLines()
        ?.map { it.trim() }
        ?.firstOrNull { it.matches(Regex("[0-9a-fA-F]{64}")) }
        ?.lowercase()
        ?: error("Missing pinned cert in ${expectedCertFile.path}")

if (!forkDebugKeystore.exists()) {
    error("Pinned fork keystore missing: ${forkDebugKeystore.path}")
}

android {
    namespace = "net.oxog.phonebox.deskpanel"
    compileSdk = 35

    defaultConfig {
        applicationId = "net.oxog.phonebox.deskpanel"
        minSdk = 21 // Android 5.0; see CONTRIBUTING.md before changing it
        targetSdk = 35
        versionCode = 65
        versionName = "0.9.29-gtech.35"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    signingConfigs {
        // Forever-stable fork key (same cert as gtech.21–30). Never fall back to an
        // ephemeral ~/.android/debug.keystore — that caused the gtech.19 → later mismatch.
        create("fork") {
            storeFile = forkDebugKeystore
            storePassword = "android"
            keyAlias = "androiddebugkey"
            keyPassword = "android"
        }
        val storeFile = signingValue("PHONEBOX_STORE_FILE")
        if (storeFile != null && file(storeFile).exists()) {
            create("releaseOverride") {
                this.storeFile = file(storeFile)
                storePassword = signingValue("PHONEBOX_STORE_PASSWORD")
                keyAlias = signingValue("PHONEBOX_KEY_ALIAS")
                keyPassword = signingValue("PHONEBOX_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        debug {
            // Debug and release share the pinned cert so sideload updates never flip keys.
            signingConfig = signingConfigs.getByName("fork")
        }
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("releaseOverride")
                ?: signingConfigs.getByName("fork")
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

fun sdkBuildTool(name: String): File? {
    val sdk = System.getenv("ANDROID_HOME") ?: System.getenv("ANDROID_SDK_ROOT") ?: return null
    val dir = file("$sdk/build-tools")
    if (!dir.isDirectory) return null
    return dir.listFiles()?.sortedBy { it.name }?.reversed()
        ?.map { File(it, name) }
        ?.firstOrNull { it.exists() }
}

fun verifyApkCert(apk: File) {
    val apksigner = sdkBuildTool("apksigner")
        ?: error("apksigner not found; set ANDROID_HOME to verify the pinned signing cert")
    val stdout = ByteArrayOutputStream()
    exec {
        commandLine(apksigner.absolutePath, "verify", "--print-certs", apk.absolutePath)
        standardOutput = stdout
    }
    val out = stdout.toString("UTF-8")
    val got = Regex("""Signer #1 certificate SHA-256 digest:\s*([0-9a-fA-F]{64})""")
        .find(out)?.groupValues?.get(1)?.lowercase()
        ?: error("Could not read signer digest from $apk")
    if (got != expectedCertSha256) {
        error(
            "APK signer $got != pinned $expectedCertSha256. " +
                "Refusing a key change — Android would require uninstall for updates."
        )
    }
    exec {
        commandLine(
            "python3", "-c",
            "import zipfile,sys; z=zipfile.ZipFile(sys.argv[1]); " +
                "i=z.getinfo('resources.arsc'); sys.exit(0 if i.compress_type==0 else 1)",
            apk.absolutePath,
        )
    }
}

tasks.register("verifyForkApkSigning") {
    group = "verification"
    description = "Ensure release/debug APKs use the pinned fork signing certificate"
    doLast {
        val releaseApk = file("build/outputs/apk/release/app-release.apk")
        val debugApk = file("build/outputs/apk/debug/app-debug.apk")
        when {
            releaseApk.exists() -> verifyApkCert(releaseApk)
            debugApk.exists() -> verifyApkCert(debugApk)
            else -> error("No APK under build/outputs/apk/{release,debug}; assemble first")
        }
        logger.lifecycle("Pinned fork cert OK ($expectedCertSha256)")
    }
}

afterEvaluate {
    listOf("assembleRelease", "assembleDebug").forEach { name ->
        tasks.findByName(name)?.finalizedBy("verifyForkApkSigning")
    }
}
