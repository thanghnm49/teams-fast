package com.teamsfast.core.html

import java.net.IDN

/** An absolute URL that passed [UrlPolicy]; [text] is the normalized form (C# `Uri.AbsoluteUri`: lower-case host, `/` path, escaped non-ASCII). */
class SafeUri internal constructor(
    val scheme: String,
    val host: String?,
    val port: Int,
    val isDefaultPort: Boolean,
    val hasUserInfo: Boolean,
    val text: String,
) {
    override fun toString(): String = text
    override fun equals(other: Any?): Boolean = other is SafeUri && other.text == text
    override fun hashCode(): Int = text.hashCode()
}

data class UrlMatch(val index: Int, val text: String, val uri: SafeUri)

/** URL validation for links, images and Graph pagination links. Port of the desktop `UrlPolicy`. */
object UrlPolicy {
    const val GRAPH_HOST = "graph.microsoft.com"
    private const val MAX_URL_LENGTH = 4096

    private val urlRegex = Regex("""\b(?:https?://|www\.)[^\s<>"]+""", RegexOption.IGNORE_CASE)
    private val trailing = charArrayOf('.', ',', ';', ':', '!', '?', ')', ']', '\'', '"')

    /** Links: absolute http, https or mailto only. No javascript:, data:, file:, relative or credentialed URLs. */
    fun tryGetSafeLink(href: String?): SafeUri? {
        if (href.isNullOrBlank() || href.length > MAX_URL_LENGTH) return null
        val parsed = parseAbsolute(href.trim()) ?: return null
        if (parsed.scheme == "mailto") return parsed
        if ((parsed.scheme == "https" || parsed.scheme == "http") && !parsed.hasUserInfo && !parsed.host.isNullOrEmpty()) return parsed
        return null
    }

    class ImageSource(val uri: SafeUri, val requiresAuthentication: Boolean)

    /** Images: https only. Graph hosted content is fetched with the user's token; other hosts anonymously. */
    fun tryGetImageSource(src: String?): ImageSource? {
        if (src.isNullOrBlank() || src.length > MAX_URL_LENGTH) return null
        val parsed = parseAbsolute(src.trim()) ?: return null
        if (parsed.scheme != "https" || parsed.hasUserInfo) return null
        return ImageSource(parsed, isGraphUri(parsed))
    }

    /** True for https://graph.microsoft.com/... (default port). Used to decide whether a bearer token may be attached. */
    fun isGraphUri(uri: SafeUri): Boolean =
        uri.scheme == "https" && uri.isDefaultPort && uri.host.equals(GRAPH_HOST, ignoreCase = true) && !uri.hasUserInfo

    fun isGraphUrl(url: String): Boolean = parseAbsolute(url.trim())?.let(::isGraphUri) ?: false

    fun findUrls(text: String): List<UrlMatch> {
        if (text.isEmpty() || (!text.contains("http", ignoreCase = true) && !text.contains("www.", ignoreCase = true))) return emptyList()
        val result = ArrayList<UrlMatch>()
        for (m in urlRegex.findAll(text)) {
            val value = m.value.trimEnd(*trailing)
            val candidate = if (value.startsWith("www.", ignoreCase = true)) "https://$value" else value
            val uri = tryGetSafeLink(candidate) ?: continue
            result += UrlMatch(m.range.first, value, uri)
        }
        return result
    }

    /** Restricts filenames for downloads: strips path components and invalid characters, blocks reserved device names. */
    fun sanitizeFileName(name: String?): String {
        var n = name ?: ""
        val lastSep = n.lastIndexOfAny(charArrayOf('/', '\\'))
        if (lastSep >= 0) n = n.substring(lastSep + 1)
        val invalid = "<>:\"/\\|?*"
        n = buildString { for (c in n) append(if (c in invalid || c.code < 32) '_' else c) }
        n = n.trim().trimEnd('.', ' ')
        val dot = n.lastIndexOf('.')
        val stem = (if (dot >= 0) n.substring(0, dot) else n).uppercase()
        if (n.isEmpty() || stem in RESERVED) n = "_$n"
        return if (n.length > 200) n.substring(0, 200) else n
    }

    private val RESERVED = setOf(
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    )

    // ---------------- Parsing (the subset of System.Uri the policy needs) ----------------

    internal fun parseAbsolute(s: String): SafeUri? {
        val colon = s.indexOf(':')
        if (colon <= 0) return null
        val scheme = s.substring(0, colon)
        if (!scheme[0].isAsciiLetter() || !scheme.all { it.isAsciiLetter() || it.isAsciiDigit() || it == '+' || it == '-' || it == '.' }) return null
        val lower = scheme.lowercase()
        val rest = s.substring(colon + 1)
        if (lower == "mailto") {
            if (rest.isEmpty() || rest.any { it.isWhitespaceLike() }) return null
            return SafeUri("mailto", null, -1, true, false, "mailto:" + escape(rest))
        }
        if (lower != "http" && lower != "https") return null

        // Backslashes are path separators for http(s), as in System.Uri.
        val q = rest.indexOfAny(charArrayOf('?', '#')).let { if (it < 0) rest.length else it }
        val normalized = rest.substring(0, q).replace('\\', '/') + rest.substring(q)
        if (!normalized.startsWith("//")) return null
        val after = normalized.substring(2)
        val authEnd = after.indexOfAny(charArrayOf('/', '?', '#')).let { if (it < 0) after.length else it }
        var authority = after.substring(0, authEnd)
        val tail = after.substring(authEnd)

        var hasUserInfo = false
        val at = authority.lastIndexOf('@')
        if (at >= 0) {
            hasUserInfo = true
            authority = authority.substring(at + 1)
        }
        var hostPart = authority
        var port = if (lower == "https") 443 else 80
        val defaultPort = port
        val portSep = authority.lastIndexOf(':')
        if (portSep >= 0 && authority.indexOf(']', portSep) < 0) {
            hostPart = authority.substring(0, portSep)
            val portText = authority.substring(portSep + 1)
            if (portText.isNotEmpty()) {
                port = portText.toIntOrNull()?.takeIf { it in 0..65535 && portText.all(Char::isAsciiDigit) } ?: return null
            }
        }
        if (hostPart.isEmpty()) return if (hasUserInfo) SafeUri(lower, "", port, port == defaultPort, true, "") else null
        val host = try {
            IDN.toASCII(hostPart, IDN.ALLOW_UNASSIGNED).lowercase()
        } catch (_: IllegalArgumentException) {
            return null
        }
        if (host.any { !(it.isAsciiLetter() || it.isAsciiDigit() || it == '-' || it == '.' || it == '_' || it == '[' || it == ']' || it == ':') }) return null

        val fragStart = tail.indexOf('#')
        val beforeFrag = if (fragStart >= 0) tail.substring(0, fragStart) else tail
        val fragment = if (fragStart >= 0) tail.substring(fragStart + 1) else null
        val queryStart = beforeFrag.indexOf('?')
        var path = if (queryStart >= 0) beforeFrag.substring(0, queryStart) else beforeFrag
        val query = if (queryStart >= 0) beforeFrag.substring(queryStart + 1) else null
        path = removeDotSegments(if (path.isEmpty()) "/" else path)

        val isDefault = port == defaultPort
        val text = buildString {
            append(lower).append("://").append(host)
            if (!isDefault) append(':').append(port)
            append(escape(path))
            if (query != null) append('?').append(escape(query))
            if (fragment != null) append('#').append(escape(fragment))
        }
        return SafeUri(lower, host, port, isDefault, hasUserInfo, text)
    }

    private fun removeDotSegments(path: String): String {
        if (!path.contains("/.")) return path
        val out = ArrayList<String>()
        val segments = path.split('/')
        for ((i, seg) in segments.withIndex()) {
            when (seg) {
                "." -> if (i == segments.lastIndex) out += ""
                ".." -> {
                    if (out.size > 1) out.removeAt(out.lastIndex)
                    if (i == segments.lastIndex) out += ""
                }
                else -> out += seg
            }
        }
        return out.joinToString("/").ifEmpty { "/" }
    }

    /** Percent-encodes what System.Uri escapes in AbsoluteUri: controls, space, non-ASCII (UTF-8) and a few unsafe ASCII characters. */
    private fun escape(s: String): String {
        var needs = false
        for (c in s) if (c.code <= 0x20 || c.code >= 0x7F || c == '"' || c == '<' || c == '>' || c == '`' || c == '{' || c == '}' || c == '|' || c == '^') { needs = true; break }
        if (!needs) return s
        val sb = StringBuilder(s.length + 16)
        var i = 0
        while (i < s.length) {
            val c = s[i]
            val code = c.code
            if (code in 0x21..0x7E && c != '"' && c != '<' && c != '>' && c != '`' && c != '{' && c != '}' && c != '|' && c != '^') {
                sb.append(c); i++
            } else {
                val cp = s.codePointAt(i)
                val bytes = String(Character.toChars(cp)).toByteArray(Charsets.UTF_8)
                for (b in bytes) sb.append('%').append("%02X".format(b.toInt() and 0xFF))
                i += Character.charCount(cp)
            }
        }
        return sb.toString()
    }
}

internal fun Char.isAsciiLetter(): Boolean = this in 'a'..'z' || this in 'A'..'Z'
internal fun Char.isAsciiDigit(): Boolean = this in '0'..'9'
internal fun Char.isAsciiLetterOrDigit(): Boolean = isAsciiLetter() || isAsciiDigit()

/** .NET `char.IsWhiteSpace`: includes no-break and other Unicode space separators, which Java's `isWhitespace` excludes. */
internal fun Char.isWhitespaceLike(): Boolean = this == ' ' || this in '\t'..'\r' || this == '\u0085' || Character.isSpaceChar(this)
