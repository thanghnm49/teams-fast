package com.teamsfast.graph

import java.time.Instant
import java.time.ZonedDateTime
import java.time.format.DateTimeFormatter
import kotlin.math.min
import kotlin.math.pow
import kotlin.random.Random

/** Exponential backoff with equal jitter, honoring Retry-After. Pure and testable. Mirrors desktop `RetryPolicy`. */
class RetryPolicy(
    val maxAttempts: Int = 5,
    val baseDelayMillis: Long = 1_000,
    val maxDelayMillis: Long = 60_000,
    val maxRetryAfterMillis: Long = 5 * 60_000,
) {
    /** "Equal jitter": half fixed, half random, in [d/2, d]. */
    fun computeBackoff(attempt: Int, random: Random = Random.Default): Long {
        val exp = min(maxDelayMillis.toDouble(), baseDelayMillis * 2.0.pow(attempt.coerceIn(0, 20)))
        val half = exp / 2
        return (half + random.nextDouble() * half).toLong()
    }

    /** Parses a Retry-After header (delta-seconds or HTTP-date); null when absent/unparseable. Clamped to [0, maxRetryAfter]. */
    fun parseRetryAfter(header: String?, now: Instant): Long? {
        val value = header?.trim().orEmpty()
        if (value.isEmpty()) return null
        val millis = value.toLongOrNull()?.let { it * 1000 }
            ?: runCatching { ZonedDateTime.parse(value, DateTimeFormatter.RFC_1123_DATE_TIME).toInstant().toEpochMilli() - now.toEpochMilli() }
                .getOrNull()
            ?: return null
        return millis.coerceIn(0, maxRetryAfterMillis)
    }

    companion object {
        fun isTransient(status: Int): Boolean = status == 429 || status == 503 || status == 504 || status == 502 || status == 500

        /** For non-idempotent requests only retry when the server explicitly rejected the call before processing it. */
        fun isSafeToRetry(method: String, status: Int): Boolean {
            val idempotent = method.uppercase() in setOf("GET", "HEAD", "PUT", "DELETE", "OPTIONS")
            return if (idempotent) isTransient(status) else status == 429 || status == 503
        }
    }
}

/** Helpers that keep identifiers and content out of logs. */
object LogSafe {
    private val guid = Regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$")

    /** Path without query string (queries may contain search terms); ids are replaced with placeholders. */
    fun path(url: okhttp3.HttpUrl?): String {
        if (url == null) return "(none)"
        val segments = url.pathSegments.filter { it.isNotEmpty() }.map {
            if (it.length > 24 || ':' in it || '@' in it || guid.matches(it)) "{id}" else it
        }
        return "/" + segments.joinToString("/")
    }
}
