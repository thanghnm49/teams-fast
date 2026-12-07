package com.teamsfast.core.text

import java.text.Normalizer

/** Case- and diacritics-insensitive text folding, Vietnamese aware ("Đ"/"đ" become "d"). Port of the desktop `TextFold`. */
object TextFold {
    fun fold(text: String): String {
        val decomposed = Normalizer.normalize(text, Normalizer.Form.NFD)
        val sb = StringBuilder(decomposed.length)
        var lastWasSpace = false
        for (ch in decomposed) {
            val type = Character.getType(ch)
            if (type == Character.NON_SPACING_MARK.toInt() || type == Character.COMBINING_SPACING_MARK.toInt() || type == Character.ENCLOSING_MARK.toInt()) continue
            if (ch == ' ' || ch in '\t'..'\r' || ch == '\u0085' || Character.isSpaceChar(ch)) {
                if (!lastWasSpace && sb.isNotEmpty()) sb.append(' ')
                lastWasSpace = true
                continue
            }
            lastWasSpace = false
            sb.append(
                when (ch) {
                    'đ', 'Đ', 'ð', 'Ð' -> 'd'
                    else -> ch.lowercaseChar()
                },
            )
        }
        return sb.toString().trimEnd()
    }
}
