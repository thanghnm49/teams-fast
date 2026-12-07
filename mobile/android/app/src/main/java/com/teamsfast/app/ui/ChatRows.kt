package com.teamsfast.app.ui

import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatSummary
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

/** What one row of the chat list shows. Pure, so it is unit tested. */
data class ChatRow(
    val id: String,
    val title: String,
    val preview: String,
    val time: String,
    val unread: Boolean,
)

object ChatRows {
    private val timeOfDay = DateTimeFormatter.ofPattern("HH:mm")
    private val dayMonth = DateTimeFormatter.ofPattern("dd/MM")
    private val dayMonthYear = DateTimeFormatter.ofPattern("dd/MM/yy")

    fun from(chats: List<ChatSummary>, myUserId: String, now: Instant, zone: ZoneId): List<ChatRow> =
        chats.filterNot { it.isHidden }.map { c ->
            ChatRow(
                id = c.id,
                title = c.displayTitle(myUserId),
                preview = previewOf(c, myUserId),
                time = formatTime(c.lastMessageAt, now, zone),
                unread = c.isUnread(myUserId),
            )
        }

    /** Group chats prefix the sender ("Lan: ..."); 1:1 chats show the text only. */
    fun previewOf(c: ChatSummary, myUserId: String): String {
        val text = c.lastMessagePreview.orEmpty()
        if (text.isEmpty()) return ""
        val mine = c.lastMessageFromId.equals(myUserId, ignoreCase = true)
        val sender = when {
            mine -> "You"
            c.kind != ChatKind.OneOnOne -> c.lastMessageFromName?.substringBefore(' ')?.takeIf { it.isNotBlank() }
            else -> null
        }
        return if (sender != null) "$sender: $text" else text
    }

    /** Today: HH:mm; this year: dd/MM; older: dd/MM/yy. */
    fun formatTime(at: Instant?, now: Instant, zone: ZoneId): String {
        if (at == null) return ""
        val local = at.atZone(zone)
        val today = now.atZone(zone).toLocalDate()
        return when {
            local.toLocalDate() == today -> timeOfDay.format(local)
            local.year == today.year -> dayMonth.format(local)
            else -> dayMonthYear.format(local)
        }
    }
}
