package com.teamsfast.core.ui

import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageState
import java.time.LocalDate
import java.time.ZoneId

/**
 * The messages shown by an open conversation, in chronological order. Merges updates (new, edited, deleted, reactions), drops copies
 * that are older than what is shown and caps the number of rows like the desktop `MessageStreamViewModel` (300 live rows, trimmed to
 * the newest 200 once the reader is back at the bottom; older messages reload from the cache when scrolling up).
 */
class MessageList(private val maxLive: Int = MAX_LIVE_MESSAGES, private val trimTo: Int = TRIM_TO_MESSAGES) {
    private val byId = HashMap<String, ChatMessage>()
    private var sorted: List<ChatMessage> = emptyList()

    val messages: List<ChatMessage> get() = sorted
    val size: Int get() = sorted.size
    val oldest: ChatMessage? get() = sorted.firstOrNull()
    val newest: ChatMessage? get() = sorted.lastOrNull()

    fun clear() {
        byId.clear()
        sorted = emptyList()
    }

    /** Result of an [apply]: messages that are new to the list, and whether anything visible changed. */
    class Change(val added: List<ChatMessage>, val changed: Boolean)

    fun apply(upserted: Collection<ChatMessage>, removedIds: Collection<String> = emptyList()): Change {
        var changed = false
        val added = ArrayList<ChatMessage>()
        for (id in removedIds) if (byId.remove(id) != null) changed = true
        for (m in upserted) {
            val old = byId[m.id]
            if (old != null) {
                if (old == m) continue
                // A copy older than the one shown is stale (poll overlap, lagging server), unless its state moved on.
                if (m.lastModifiedAt < old.lastModifiedAt && m.state == old.state) continue
            } else {
                added += m
            }
            byId[m.id] = m
            changed = true
        }
        if (changed) resort()
        return Change(added, changed)
    }

    /** Adds older history above the current rows. Returns how many rows were new. */
    fun prepend(older: Collection<ChatMessage>): Int = apply(older).added.size

    /** Trims to the newest [trimTo] rows when more than [maxLive] are held and the reader is at the bottom. Returns rows removed. */
    fun trimIfNeeded(pinnedToBottom: Boolean): Int {
        if (!pinnedToBottom || sorted.size <= maxLive) return 0
        val remove = sorted.size - trimTo
        for (m in sorted.take(remove)) byId.remove(m.id)
        resort()
        return remove
    }

    private fun resort() {
        sorted = byId.values.sortedWith(compareBy<ChatMessage> { it.createdAt }.thenBy { it.id })
    }

    companion object {
        const val MAX_LIVE_MESSAGES = 300
        const val TRIM_TO_MESSAGES = 200
    }
}

/** One row of the conversation: the message plus how it is laid out relative to its neighbours. */
data class MessageRow(
    val message: ChatMessage,
    val isMine: Boolean,
    val isSystem: Boolean,
    /** Show the sender header (name + avatar for others, time) because the sender, the day or a 7 minute gap changed. */
    val showHeader: Boolean,
    /** Non-null when a day separator is shown above the row ("Today", "Yesterday" or a date). */
    val dateLabel: String?,
)

/** Discord-style grouping: consecutive messages from the same sender within 7 minutes share one header. */
object MessageGrouping {
    const val GROUP_MINUTES = 7L

    fun rows(messages: List<ChatMessage>, myUserId: String, zone: ZoneId, today: LocalDate, dateFormatter: (LocalDate) -> String): List<MessageRow> {
        val result = ArrayList<MessageRow>(messages.size)
        var previous: ChatMessage? = null
        for (m in messages) {
            val system = m.kind == MessageKind.SystemEvent
            val day = m.createdAt.atZone(zone).toLocalDate()
            val prevDay = previous?.createdAt?.atZone(zone)?.toLocalDate()
            val newDay = previous == null || prevDay != day
            val prevSystem = previous?.kind == MessageKind.SystemEvent
            val showHeader = newDay || previous == null || prevSystem || system ||
                !sameSender(previous, m) ||
                java.time.Duration.between(previous.createdAt, m.createdAt) > java.time.Duration.ofMinutes(GROUP_MINUTES)
            val label = if (newDay) {
                when (day) {
                    today -> "Today"
                    today.minusDays(1) -> "Yesterday"
                    else -> dateFormatter(day)
                }
            } else null
            result += MessageRow(m, m.isFrom(myUserId), system, showHeader, label)
            previous = m
        }
        return result
    }

    private fun sameSender(a: ChatMessage, b: ChatMessage): Boolean =
        a.fromUserId.equals(b.fromUserId, ignoreCase = true) && (a.fromUserId != null || a.fromDisplayName == b.fromDisplayName)
}

/** The "@query" being typed at the caret of the composer, if any. */
data class MentionQuery(val start: Int, val query: String) {
    companion object {
        /** An '@' at the start or after whitespace, followed by non-whitespace characters up to the caret. */
        fun at(text: String, caret: Int): MentionQuery? {
            if (caret < 1 || caret > text.length) return null
            var i = caret - 1
            while (i >= 0) {
                val c = text[i]
                if (c == '@') {
                    val before = if (i == 0) ' ' else text[i - 1]
                    return if (before.isWhitespace()) MentionQuery(i, text.substring(i + 1, caret)) else null
                }
                if (c.isWhitespace()) return null
                i--
            }
            return null
        }
    }
}

