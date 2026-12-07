import java.io.File
import java.net.URLEncoder
import java.security.KeyStore
import java.security.MessageDigest
import java.util.Base64
import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
}

// Tenant-specific values come from local.properties (gitignored), never from the repository.
val localProps = Properties().apply {
    val file = rootProject.file("local.properties")
    if (file.exists()) file.inputStream().use { load(it) }
}

fun buildConfigString(value: String): String = "\"" + value.replace("\\", "\\\\").replace("\"", "\\\"") + "\""

/**
 * Base64 SHA-1 of the signing certificate: the last segment of the MSAL redirect URI (msauth://com.teamsfast.app/<hash>).
 * Override with teamsfast.signatureHash in local.properties for a release keystore; otherwise it is read from the debug keystore.
 * Equivalent shell: keytool -exportcert -alias androiddebugkey -keystore ~/.android/debug.keystore | openssl sha1 -binary | openssl base64
 */
fun msalSignatureHash(): String {
    localProps.getProperty("teamsfast.signatureHash")?.takeIf { it.isNotBlank() }?.let { return it }
    val keystore = File(System.getProperty("user.home"), ".android/debug.keystore")
    if (!keystore.exists()) return ""
    return try {
        val ks = KeyStore.getInstance(keystore, "android".toCharArray())
        val cert = ks.getCertificate("androiddebugkey") ?: return ""
        Base64.getEncoder().encodeToString(MessageDigest.getInstance("SHA-1").digest(cert.encoded))
    } catch (e: Exception) {
        ""
    }
}

val signatureHash = msalSignatureHash()

android {
    namespace = "com.teamsfast.app"
    compileSdk {
        version = release(37) {
            minorApiLevel = 1
        }
    }

    defaultConfig {
        applicationId = "com.teamsfast.app"
        minSdk = 28
        targetSdk = 37
        versionCode = 1
        versionName = "0.1.0"

        buildConfigField("String", "CLIENT_ID", buildConfigString(localProps.getProperty("teamsfast.clientId", "")))
        buildConfigField("String", "TENANT_ID", buildConfigString(localProps.getProperty("teamsfast.tenantId", "")))
        buildConfigField("String", "MSAL_SIGNATURE_HASH", buildConfigString(signatureHash))
        // BrowserTabActivity's intent filter must match the redirect URI exactly (path = raw signature hash).
        manifestPlaceholders["msalSignatureHash"] = signatureHash.ifEmpty { "unset" }
    }

    buildTypes {
        debug {
            // Synthetic Graph transport (src/debug only). Release has the flag false and no dev preview code at all.
            buildConfigField("boolean", "DEV_PREVIEW", "true")
        }
        release {
            buildConfigField("boolean", "DEV_PREVIEW", "false")
            isMinifyEnabled = false
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }
}

kotlin {
    jvmToolchain(17)
}

tasks.register("printMsalRedirectUri") {
    group = "teamsfast"
    description = "Prints the MSAL redirect URI to register in the Entra ID app registration (Mobile and desktop applications)."
    doLast {
        if (signatureHash.isEmpty()) {
            println("No signing certificate found. Create ~/.android/debug.keystore (build once with Android Studio) or set teamsfast.signatureHash in local.properties.")
        } else {
            println("Signature hash: $signatureHash")
            println("Redirect URI : msauth://com.teamsfast.app/" + URLEncoder.encode(signatureHash, "UTF-8"))
        }
    }
}

dependencies {
    implementation(project(":core"))
    implementation(project(":graph"))
    implementation(project(":storage"))
    implementation(project(":sync"))
    implementation(project(":auth"))

    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.runtime.ktx)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(libs.kotlinx.coroutines.android)
    implementation(platform(libs.androidx.compose.bom))
    implementation(libs.androidx.compose.ui)
    implementation(libs.androidx.compose.ui.tooling.preview)
    implementation(libs.androidx.compose.material3)
    implementation(libs.androidx.compose.material.icons.core)
    implementation(libs.coil.compose)
    implementation(libs.androidx.browser)
    debugImplementation(libs.androidx.compose.ui.tooling)

    testImplementation(libs.junit)
    testImplementation(libs.kotlinx.coroutines.test)
}
