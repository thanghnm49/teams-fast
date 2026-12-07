package com.teamsfast.graph

import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.auth.AuthenticationRequiredException
import java.util.Base64
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockWebServer

/** Records every token request; hands out "token-N" (N counts calls). */
class RecordingTokens(private val throwOnClaims: Boolean = false) : AccessTokenProvider {
    val calls = mutableListOf<Pair<String?, Boolean>>()

    override suspend fun getAccessToken(claims: String?, forceRefresh: Boolean): String {
        calls += claims to forceRefresh
        if (throwOnClaims && claims != null) throw AuthenticationRequiredException("interaction needed", claims)
        return "token-${calls.size}"
    }
}

class TestEnv(val server: MockWebServer, tokens: AccessTokenProvider = RecordingTokens(), other: MockWebServer? = null, allowHttpRedirects: Boolean = false) {
    val delays = mutableListOf<Long>()
    val http: OkHttpClient = OkHttpClient.Builder().followRedirects(false).followSslRedirects(false).build()
    val endpoint = GraphEndpoint(
        baseUrl = server.url("/v1.0/"),
        isGraphUrl = { it.host == server.hostName && it.port == server.port },
        allowHttpRedirects = allowHttpRedirects,
    )
    val transport = GraphTransport(http, tokens, endpoint, delayFn = { delays += it })
    val client = GraphClient(transport)
}

fun b64(s: String): String = Base64.getEncoder().encodeToString(s.toByteArray())

const val CHAT_JSON = """{"id":"19:abc@thread.v2","topic":"Dự án Alpha","chatType":"group","createdDateTime":"2026-01-01T00:00:00Z","lastUpdatedDateTime":"2026-12-01T09:00:00Z","viewpoint":{"isHidden":false,"lastMessageReadDateTime":"2026-12-01T09:30:00Z"},"lastMessagePreview":{"id":"m1","createdDateTime":"2026-12-01T10:00:00.123Z","isDeleted":false,"body":{"contentType":"html","content":"<p>Xin chào&nbsp;<b>cả nhà</b></p>"},"from":{"user":{"id":"u-lan","displayName":"Nguyễn Thị Lan"}}},"members":[{"userId":"u-me","displayName":"Me","email":"me@example.invalid"},{"userId":"u-lan","displayName":"Nguyễn Thị Lan"}]}"""
