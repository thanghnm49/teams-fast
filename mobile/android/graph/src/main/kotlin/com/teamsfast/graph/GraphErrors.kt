package com.teamsfast.graph

/** An HTTP-level failure reported by Microsoft Graph (or by the transport's safety checks, with synthetic 4xx/5xx codes). */
class GraphServiceException(
    val statusCode: Int,
    val code: String?,
    message: String,
    val requestId: String? = null,
    /** Retry-After in milliseconds when Graph sent one. */
    val retryAfterMillis: Long? = null,
    cause: Throwable? = null,
) : Exception(message, cause) {
    val isNotFound: Boolean get() = statusCode == 404
    val isForbidden: Boolean get() = statusCode == 403
    val isThrottled: Boolean get() = statusCode == 429
    val isTransient: Boolean get() = RetryPolicy.isTransient(statusCode)
}

/** Raised on throttling so the UI can show a "throttled" indicator. */
fun interface ThrottlingObserver {
    fun onThrottled(delayMillis: Long)
}

/** Sink for transport diagnostics. Implementations must never receive tokens, bodies or titles: only status codes and sanitized paths. */
interface GraphLogger {
    fun debug(message: String)
    fun info(message: String)
    fun warn(message: String)

    object None : GraphLogger {
        override fun debug(message: String) = Unit
        override fun info(message: String) = Unit
        override fun warn(message: String) = Unit
    }
}
