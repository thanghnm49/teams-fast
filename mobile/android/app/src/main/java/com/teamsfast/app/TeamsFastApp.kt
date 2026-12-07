package com.teamsfast.app

import android.app.Application
import android.util.Log
import com.teamsfast.core.CacheProtector
import com.teamsfast.graph.GraphLogger
import com.teamsfast.storage.KeystoreCacheProtector
import java.io.File
import java.util.concurrent.TimeUnit
import okhttp3.OkHttpClient

/** Light manual DI: process-wide singletons that are expensive or must be shared. */
class TeamsFastApp : Application() {
    /** AES-GCM cache key, wrapped by the Android Keystore. Created lazily on first cache access. */
    val cacheProtector: CacheProtector by lazy { KeystoreCacheProtector.create(this) }

    /** Redirects are followed by hand inside GraphTransport (https only, token never leaves Graph hosts). */
    val httpClient: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .callTimeout(90, TimeUnit.SECONDS)
            .addInterceptor { chain ->
                chain.proceed(chain.request().newBuilder().header("User-Agent", "TeamsFast-Android/${BuildConfig.VERSION_NAME}").build())
            }
            .build()
    }

    val databaseDirectory: File get() = File(noBackupFilesDir, "db")
}

/**
 * Logcat sink for transport/sync diagnostics. Callers only pass status codes, error codes and ids-redacted paths:
 * never tokens, message bodies or chat titles (see SECURITY.md).
 */
object AndroidLogger : GraphLogger {
    private const val TAG = "TeamsFast"
    override fun debug(message: String) {
        if (BuildConfig.DEBUG) Log.d(TAG, message)
    }

    override fun info(message: String) {
        Log.i(TAG, message)
    }

    override fun warn(message: String) {
        Log.w(TAG, message)
    }
}
