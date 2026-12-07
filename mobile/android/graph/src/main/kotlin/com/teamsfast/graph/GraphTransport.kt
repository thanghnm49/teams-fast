package com.teamsfast.graph

import com.teamsfast.core.Clock
import com.teamsfast.core.SystemClock
import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.auth.AuthenticationRequiredException
import java.io.IOException
import java.util.Base64
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlin.random.Random
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.Call
import okhttp3.Callback
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response

/** Where Graph lives and which URLs may receive the bearer token. Production defaults: https://graph.microsoft.com/v1.0/. */
class GraphEndpoint(
    val baseUrl: HttpUrl = DEFAULT_BASE,
    /** True for URLs the bearer token may be sent to. */
    val isGraphUrl: (HttpUrl) -> Boolean = ::isProductionGraphUrl,
    /** Tests against a plain-http MockWebServer set this; production never follows redirects to http. */
    val allowHttpRedirects: Boolean = false,
) {
    companion object {
        val DEFAULT_BASE: HttpUrl = HttpUrl.Builder().scheme("https").host(GRAPH_HOST).addPathSegment("v1.0").addPathSegment("").build()

        /** https://graph.microsoft.com/... on the default port, without user info. */
        fun isProductionGraphUrl(url: HttpUrl): Boolean =
            url.isHttps && url.port == 443 && url.host.equals(GRAPH_HOST, ignoreCase = true) &&
                url.username.isEmpty() && url.password.isEmpty()
    }
}

const val GRAPH_HOST = "graph.microsoft.com"

/**
 * The request pipeline: auth -> retry -> OkHttp, with redirects followed by hand. Mirrors desktop `GraphAuthHandler` + `GraphRetryHandler`:
 *  - the bearer token is attached only to Graph URLs, and stripped from everything else (including redirect targets);
 *  - 401 with a claims challenge asks the token provider for a claims-aware token (throws [AuthenticationRequiredException] with the
 *    claims when interaction is needed); 401 without claims forces one refresh; a second 401 throws [AuthenticationRequiredException];
 *  - 429/5xx are retried with Retry-After or jittered exponential backoff; GET also retries on network errors;
 *  - redirects (301/302/307/308, GET only) are followed by hand, https only, no credentials in the URL, at most [MAX_REDIRECTS] hops.
 *
 * [http] must be built with followRedirects(false) and followSslRedirects(false); [delayFn] is injectable so tests never sleep.
 */
class GraphTransport(
    private val http: OkHttpClient,
    private val tokens: AccessTokenProvider,
    private val endpoint: GraphEndpoint = GraphEndpoint(),
    private val retry: RetryPolicy = RetryPolicy(),
    private val clock: Clock = SystemClock,
    private val random: Random = Random.Default,
    private val logger: GraphLogger = GraphLogger.None,
    private val observer: ThrottlingObserver? = null,
    private val delayFn: suspend (Long) -> Unit = { delay(it) },
) {
    val baseUrl: HttpUrl get() = endpoint.baseUrl
    fun isGraphUrl(url: HttpUrl): Boolean = endpoint.isGraphUrl(url)

    /** Sends [request]; the caller owns (and must close) the returned response. Non-2xx responses are returned, not thrown. */
    suspend fun execute(request: Request): Response {
        var current = request
        var hop = 0
        while (true) {
            val response = sendAuthenticated(current)
            if (!isRedirect(response.code) || current.method != "GET") return response

            val location = response.header("Location")
            val requestId = response.header("request-id")
            response.close()
            val target = location?.let { current.url.resolve(it) }
            val safe = target != null && (target.isHttps || endpoint.allowHttpRedirects) &&
                target.username.isEmpty() && target.password.isEmpty()
            if (!safe) {
                throw GraphServiceException(502, "invalidRedirect", "The redirect was not a safe https URL.", requestId)
            }
            if (++hop > MAX_REDIRECTS) throw GraphServiceException(502, "tooManyRedirects", "Too many redirects.", requestId)
            logger.info("Graph redirect hop $hop to ${LogSafe.path(target)}")
            current = current.newBuilder().url(target).removeHeader("Authorization").build()
        }
    }

    private suspend fun sendAuthenticated(request: Request): Response {
        if (!endpoint.isGraphUrl(request.url)) {
            // Never send the user's token to any other host.
            return sendWithRetry(request.newBuilder().removeHeader("Authorization").build())
        }

        var token = tokens.getAccessToken(null, false)
        val first = sendWithRetry(request.withBearer(token))
        if (first.code != 401) return first

        val claims = extractClaims(first.headers("WWW-Authenticate"))
        first.close()

        // With claims: the provider attempts silent acquisition with them; if the IdP needs the user it throws
        // AuthenticationRequiredException (carrying the claims) and the UI prompts interactively.
        token = tokens.getAccessToken(claims, claims == null)
        val second = sendWithRetry(request.withBearer(token))
        if (second.code == 401) {
            val claims2 = extractClaims(second.headers("WWW-Authenticate")) ?: claims
            second.close()
            throw AuthenticationRequiredException("Microsoft Graph rejected the access token.", claims2)
        }
        return second
    }

    private suspend fun sendWithRetry(request: Request): Response {
        var attempt = 0
        while (true) {
            val response = try {
                http.newCall(request).await()
            } catch (e: IOException) {
                if (attempt + 1 < retry.maxAttempts && request.method == "GET") {
                    val d = retry.computeBackoff(attempt, random)
                    logger.debug("Graph GET network error (${e.javaClass.simpleName}); retry ${attempt + 1} in ${d}ms")
                    delayFn(d)
                    attempt++
                    continue
                }
                throw e
            }

            if (attempt + 1 >= retry.maxAttempts || !RetryPolicy.isSafeToRetry(request.method, response.code)) return response

            val wait = retry.parseRetryAfter(response.header("Retry-After"), clock.now()) ?: retry.computeBackoff(attempt, random)
            if (response.code == 429) observer?.onThrottled(wait)
            logger.info("Graph ${response.code} for ${request.method} ${LogSafe.path(request.url)}; retry ${attempt + 1} in ${wait}ms")
            response.close()
            delayFn(wait)
            attempt++
        }
    }

    private fun Request.withBearer(token: String): Request = newBuilder().header("Authorization", "Bearer $token").build()

    private fun isRedirect(code: Int) = code == 301 || code == 302 || code == 307 || code == 308

    companion object {
        const val MAX_REDIRECTS = 3
        private val claimsRegex = Regex("claims=\"([^\"]+)\"", RegexOption.IGNORE_CASE)

        /** Extracts and base64-decodes the `claims` parameter of a Bearer challenge (CAE / Conditional Access). */
        fun extractClaims(challenges: List<String>): String? {
            for (c in challenges) {
                if (!c.trimStart().startsWith("Bearer", ignoreCase = true)) continue
                val raw = claimsRegex.find(c)?.groupValues?.get(1) ?: continue
                return try {
                    String(Base64.getUrlDecoder().decode(raw.replace('+', '-').replace('/', '_').trimEnd('=')), Charsets.UTF_8)
                } catch (_: IllegalArgumentException) {
                    if (raw.trimStart().startsWith("{")) raw else null
                }
            }
            return null
        }
    }
}

private suspend fun Call.await(): Response = suspendCancellableCoroutine { cont ->
    cont.invokeOnCancellation { cancel() }
    enqueue(object : Callback {
        override fun onFailure(call: Call, e: IOException) {
            if (!cont.isCancelled) cont.resumeWithException(e)
        }

        override fun onResponse(call: Call, response: Response) {
            cont.resume(response) { _, value, _ -> value.close() }
        }
    })
}

