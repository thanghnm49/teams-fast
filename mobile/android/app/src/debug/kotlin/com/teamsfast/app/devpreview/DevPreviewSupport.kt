package com.teamsfast.app.devpreview

import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.model.AccountInfo
import java.time.Instant
import okhttp3.Interceptor
import okhttp3.OkHttpClient

/**
 * DEVELOPMENT PREVIEW ONLY (debug source set; release builds contain a stub). Serves synthetic Graph-shaped JSON through a fake OkHttp
 * interceptor, so the real request pipeline, mapper, encrypted cache and sync engine run without a tenant or MSAL.
 * The UI always labels this mode "Synthetic data". Port of the desktop `DevPreview`.
 */
object DevPreviewSupport {
    const val AVAILABLE = true

    const val MY_ID = "00000000-0000-0000-0000-0000000000aa"
    const val MY_NAME = "Hoàng Minh Preview"

    val account = AccountInfo("$MY_ID.preview-tenant", "preview-tenant", MY_ID, "preview@example.invalid", MY_NAME)

    val tokens = object : AccessTokenProvider {
        override suspend fun getAccessToken(claims: String?, forceRefresh: Boolean): String = "dev-preview-token"
    }

    /** [incomingSeconds] > 0 posts a message from someone else into the first chat every that many seconds (intent extra `devIncoming`). */
    fun httpClient(incomingSeconds: Int = 0): OkHttpClient = OkHttpClient.Builder()
        .followRedirects(false)
        .followSslRedirects(false)
        .addInterceptor(fakeGraph(incomingSeconds) { Instant.now() })
        .build()

    /** The fake Graph. [now] is injected for tests. */
    fun fakeGraph(incomingSeconds: Int = 0, now: () -> Instant): Interceptor {
        val graph = FakeGraph(now, incomingSeconds)
        return Interceptor { chain -> graph.intercept(chain) }
    }
}

