package com.teamsfast.core.html

/** Lightweight HTML element tree produced by [HtmlTreeParser]. */
internal class HtmlNode(val tag: String?, val text: String? = null) {
    /** Attribute names are stored lower-case (lookups are case-insensitive, as on desktop). */
    val attributes = LinkedHashMap<String, String>()
    val children = ArrayList<HtmlNode>()
    var parent: HtmlNode? = null

    fun attr(name: String): String? = attributes[name.lowercase()]

    fun innerText(): String {
        val sb = StringBuilder()
        append(this, sb)
        return sb.toString()
    }

    private fun append(n: HtmlNode, sb: StringBuilder) {
        if (n.tag == null) {
            sb.append(n.text)
            return
        }
        if (n.tag == "br") sb.append('\n')
        for (c in n.children) append(c, sb)
    }
}

/**
 * Tolerant, bounded HTML parser. It never executes anything; it only builds a tree that the sanitizer converts into a whitelisted
 * document model. Raw-text elements (script, style, ...) are skipped. Port of the desktop `HtmlTreeParser`.
 */
internal object HtmlTreeParser {
    const val MAX_INPUT_LENGTH = 256 * 1024
    const val MAX_DEPTH = 48

    private val voidElements = setOf("area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr")
    private val rawTextElements = setOf("script", "style", "textarea", "title", "xmp", "noscript", "iframe", "noembed", "noframes", "template")

    fun parse(input: String): HtmlNode {
        val root = HtmlNode("#root")
        if (input.isEmpty()) return root
        val html = if (input.length > MAX_INPUT_LENGTH) input.substring(0, MAX_INPUT_LENGTH) else input

        var current = root
        var depth = 0
        var i = 0
        val text = StringBuilder()

        fun flushText() {
            if (text.isNotEmpty()) {
                val node = HtmlNode(null, HtmlEntities.decode(text.toString()))
                node.parent = current
                current.children.add(node)
                text.setLength(0)
            }
        }

        while (i < html.length) {
            val c = html[i]
            if (c != '<' || i + 1 >= html.length) {
                text.append(c)
                i++
                continue
            }

            val next = html[i + 1]
            if (next == '!') {
                flushText()
                if (html.startsWith("<!--", i)) {
                    val end = html.indexOf("-->", i + 4)
                    i = if (end < 0) html.length else end + 3
                } else {
                    val end = html.indexOf('>', i + 2)
                    i = if (end < 0) html.length else end + 1
                }
                continue
            }

            if (next == '/') {
                val nameStart = i + 2
                val nameEnd = scanName(html, nameStart)
                if (nameEnd == nameStart) {
                    text.append(c)
                    i++
                    continue
                }
                flushText()
                val name = html.substring(nameStart, nameEnd).lowercase()
                val close = html.indexOf('>', nameEnd)
                i = if (close < 0) html.length else close + 1

                // Pop to the matching open element, if any.
                var n: HtmlNode? = current
                while (n != null && n.tag != "#root") {
                    if (n.tag == name) {
                        var p = current
                        while (p !== n) {
                            depth--
                            p = p.parent!!
                        }
                        current = n.parent!!
                        depth--
                        break
                    }
                    n = n.parent
                }
                continue
            }

            if (!next.isAsciiLetter()) {
                text.append(c)
                i++
                continue
            }

            flushText()
            val tagStart = i + 1
            val tagEnd = scanName(html, tagStart)
            val tag = html.substring(tagStart, tagEnd).lowercase()
            val element = HtmlNode(tag)
            val parsed = parseAttributes(html, tagEnd, element)
            i = parsed.first
            val selfClosing = parsed.second

            if (tag in rawTextElements) {
                // Skip content entirely (never rendered).
                val end = html.indexOf("</$tag", i, ignoreCase = true)
                if (end < 0) {
                    i = html.length
                } else {
                    val gt = html.indexOf('>', end)
                    i = if (gt < 0) html.length else gt + 1
                }
                continue
            }

            if (depth >= MAX_DEPTH) {
                // Too deep: drop the element but keep parsing its text into the current node.
                continue
            }

            element.parent = current
            current.children.add(element)
            if (!selfClosing && tag !in voidElements) {
                current = element
                depth++
            }
        }

        flushText()
        return root
    }

    private fun scanName(s: String, start: Int): Int {
        var i = start
        while (i < s.length && (s[i].isAsciiLetterOrDigit() || s[i] == '-' || s[i] == ':' || s[i] == '_')) i++
        return i
    }

    private fun parseAttributes(s: String, start: Int, element: HtmlNode): Pair<Int, Boolean> {
        var i = start
        var selfClosing = false
        while (i < s.length) {
            while (i < s.length && s[i].isWhitespaceLike()) i++
            if (i >= s.length) return i to selfClosing
            if (s[i] == '>') return (i + 1) to selfClosing
            if (s[i] == '/') {
                selfClosing = true
                i++
                continue
            }

            val nameStart = i
            while (i < s.length && !s[i].isWhitespaceLike() && s[i] != '=' && s[i] != '>' && s[i] != '/') i++
            val name = s.substring(nameStart, i)
            while (i < s.length && s[i].isWhitespaceLike()) i++

            var value = ""
            if (i < s.length && s[i] == '=') {
                i++
                while (i < s.length && s[i].isWhitespaceLike()) i++
                if (i < s.length && (s[i] == '"' || s[i] == '\'')) {
                    val quote = s[i]
                    var end = s.indexOf(quote, i + 1)
                    if (end < 0) end = s.length
                    value = s.substring(i + 1, end)
                    i = minOf(end + 1, s.length)
                } else {
                    val vs = i
                    while (i < s.length && !s[i].isWhitespaceLike() && s[i] != '>') i++
                    value = s.substring(vs, i)
                }
            }

            if (name.isNotEmpty() && element.attributes.size < 32) {
                element.attributes[name.lowercase()] = HtmlEntities.decode(value)
            } else if (name.isEmpty()) {
                i++
            }
        }
        return i to selfClosing
    }
}

/** `WebUtility.HtmlDecode`: numeric references and the HTML 4 named entities. Unknown references stay literal. */
internal object HtmlEntities {
    private val latin1 = (
        "nbsp iexcl cent pound curren yen brvbar sect uml copy ordf laquo not shy reg macr deg plusmn sup2 sup3 acute micro para middot " +
            "cedil sup1 ordm raquo frac14 frac12 frac34 iquest Agrave Aacute Acirc Atilde Auml Aring AElig Ccedil Egrave Eacute Ecirc Euml " +
            "Igrave Iacute Icirc Iuml ETH Ntilde Ograve Oacute Ocirc Otilde Ouml times Oslash Ugrave Uacute Ucirc Uuml Yacute THORN szlig " +
            "agrave aacute acirc atilde auml aring aelig ccedil egrave eacute ecirc euml igrave iacute icirc iuml eth ntilde ograve oacute " +
            "ocirc otilde ouml divide oslash ugrave uacute ucirc uuml yacute thorn yuml"
        ).split(' ')

    private val named: Map<String, Int> = buildMap {
        put("quot", 34); put("amp", 38); put("apos", 39); put("lt", 60); put("gt", 62)
        latin1.forEachIndexed { index, name -> put(name, 160 + index) }
        put("OElig", 338); put("oelig", 339); put("Scaron", 352); put("scaron", 353); put("Yuml", 376); put("fnof", 402); put("circ", 710); put("tilde", 732)
        put("ensp", 8194); put("emsp", 8195); put("thinsp", 8201); put("zwnj", 8204); put("zwj", 8205); put("lrm", 8206); put("rlm", 8207)
        put("ndash", 8211); put("mdash", 8212); put("lsquo", 8216); put("rsquo", 8217); put("sbquo", 8218); put("ldquo", 8220); put("rdquo", 8221)
        put("bdquo", 8222); put("dagger", 8224); put("Dagger", 8225); put("bull", 8226); put("hellip", 8230); put("permil", 8240)
        put("prime", 8242); put("Prime", 8243); put("lsaquo", 8249); put("rsaquo", 8250); put("oline", 8254); put("frasl", 8260)
        put("euro", 8364); put("image", 8465); put("weierp", 8472); put("real", 8476); put("trade", 8482); put("alefsym", 8501)
        put("larr", 8592); put("uarr", 8593); put("rarr", 8594); put("darr", 8595); put("harr", 8596); put("crarr", 8629)
        put("lArr", 8656); put("uArr", 8657); put("rArr", 8658); put("dArr", 8659); put("hArr", 8660)
        put("forall", 8704); put("part", 8706); put("exist", 8707); put("empty", 8709); put("nabla", 8711); put("isin", 8712); put("notin", 8713)
        put("ni", 8715); put("prod", 8719); put("sum", 8721); put("minus", 8722); put("lowast", 8727); put("radic", 8730); put("prop", 8733)
        put("infin", 8734); put("ang", 8736); put("and", 8743); put("or", 8744); put("cap", 8745); put("cup", 8746); put("int", 8747)
        put("there4", 8756); put("sim", 8764); put("cong", 8773); put("asymp", 8776); put("ne", 8800); put("equiv", 8801); put("le", 8804)
        put("ge", 8805); put("sub", 8834); put("sup", 8835); put("nsub", 8836); put("sube", 8838); put("supe", 8839); put("oplus", 8853)
        put("otimes", 8855); put("perp", 8869); put("sdot", 8901); put("loz", 9674); put("spades", 9824); put("clubs", 9827)
        put("hearts", 9829); put("diams", 9830)
    }

    fun decode(s: String): String {
        if (s.indexOf('&') < 0) return s
        val sb = StringBuilder(s.length)
        var i = 0
        while (i < s.length) {
            val c = s[i]
            if (c != '&') {
                sb.append(c); i++; continue
            }
            val semi = s.indexOf(';', i + 1)
            if (semi < 0 || semi - i > 12) {
                sb.append(c); i++; continue
            }
            val body = s.substring(i + 1, semi)
            val cp: Int? = when {
                body.isEmpty() -> null
                body[0] == '#' -> {
                    val hex = body.length > 1 && (body[1] == 'x' || body[1] == 'X')
                    val digits = if (hex) body.substring(2) else body.substring(1)
                    digits.toIntOrNull(if (hex) 16 else 10)?.takeIf { digits.isNotEmpty() && digits.all { ch -> ch.isDigit() || (hex && ch.lowercaseChar() in 'a'..'f') } }
                }
                else -> named[body]
            }
            if (cp != null && Character.isValidCodePoint(cp) && cp != 0 && cp !in 0xD800..0xDFFF) {
                sb.appendCodePoint(cp)
                i = semi + 1
            } else {
                sb.append(c); i++
            }
        }
        return sb.toString()
    }
}
