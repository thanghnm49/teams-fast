package com.teamsfast.app.devpreview

import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.model.AccountInfo
import okhttp3.OkHttpClient

/** Release stub: the synthetic Graph transport only exists in the debug source set. */
object DevPreviewSupport {
    const val AVAILABLE = false

    val account: AccountInfo get() = unavailable()
    val tokens: AccessTokenProvider get() = unavailable()

    fun httpClient(incomingSeconds: Int = 0): OkHttpClient = unavailable()

    private fun unavailable(): Nothing = throw IllegalStateException("Dev preview is not part of release builds.")
}

