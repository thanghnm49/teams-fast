package com.teamsfast.app.conversation

import com.teamsfast.core.model.PresenceInfo

/** Initials and a stable colour for the avatar of a person without a photo. Pure, so it is unit tested. */
object Avatars {
    /** First letter of the first and the last word ("Nguyễn Thị Lan" -> "NL"); one letter for a single word; "?" when empty. */
    fun initials(name: String?): String {
        val words = name.orEmpty().trim().split(Regex("""\s+""")).filter { it.isNotEmpty() && it.first().isLetterOrDigit() }
        return when (words.size) {
            0 -> "?"
            1 -> first(words[0])
            else -> first(words.first()) + first(words.last())
        }
    }

    private fun first(word: String): String = String(Character.toChars(word.codePointAt(0))).uppercase()

    private val palette = intArrayOf(
        0xFF5B5FC7.toInt(), 0xFF0F6CBD.toInt(), 0xFF0E7A6D.toInt(), 0xFF8764B8.toInt(), 0xFFC239B3.toInt(),
        0xFFB5621C.toInt(), 0xFF5C7A2E.toInt(), 0xFFAD3A3A.toInt(), 0xFF3A7CA5.toInt(), 0xFF7A5C3E.toInt(),
    )

    /** ARGB colour, the same for the same key on every run (not String.hashCode of a locale-dependent value). */
    fun color(key: String?): Int = palette[Math.floorMod((key ?: "").lowercase().hashCode(), palette.size)]
}

enum class PresenceKind { Available, Busy, Away, DoNotDisturb, Offline, Unknown }

/** Graph presence availability to the dot shown next to a person. */
object PresenceUi {
    fun kind(p: PresenceInfo?): PresenceKind = when (p?.availability) {
        null -> PresenceKind.Unknown
        "Available", "AvailableIdle" -> PresenceKind.Available
        "Busy", "BusyIdle" -> PresenceKind.Busy
        "Away", "BeRightBack" -> PresenceKind.Away
        "DoNotDisturb" -> PresenceKind.DoNotDisturb
        "Offline" -> PresenceKind.Offline
        else -> PresenceKind.Unknown
    }

    fun label(kind: PresenceKind): String = when (kind) {
        PresenceKind.Available -> "Available"
        PresenceKind.Busy -> "Busy"
        PresenceKind.Away -> "Away"
        PresenceKind.DoNotDisturb -> "Do not disturb"
        PresenceKind.Offline -> "Offline"
        PresenceKind.Unknown -> ""
    }

    fun argb(kind: PresenceKind): Int = when (kind) {
        PresenceKind.Available -> 0xFF2E9E4F.toInt()
        PresenceKind.Busy -> 0xFFD13438.toInt()
        PresenceKind.DoNotDisturb -> 0xFFB10E1C.toInt()
        PresenceKind.Away -> 0xFFF2A60D.toInt()
        PresenceKind.Offline -> 0xFF8A8886.toInt()
        PresenceKind.Unknown -> 0
    }
}
