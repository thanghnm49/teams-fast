package com.teamsfast.core

import com.teamsfast.core.model.AccountInfo
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.text.PlainText
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ModelsTest {
    private val t0 = Instant.parse("2026-12-01T10:00:00Z")
    private val me = "me-id"

    @Test
    fun unread_when_last_message_newer_than_read_marker_and_not_mine() {
        val chat = ChatSummary(id = "c", lastMessageAt = t0, lastMessageFromId = "other", lastReadAt = t0.minusSeconds(5))
        assertTrue(chat.isUnread(me))
        assertFalse(chat.copy(lastReadAt = t0).isUnread(me))
        assertTrue(chat.copy(lastReadAt = null).isUnread(me))
        assertFalse(chat.copy(lastMessageFromId = "ME-ID").isUnread(me))
        assertFalse(chat.copy(lastMessageAt = null).isUnread(me))
    }

    @Test
    fun display_title_prefers_topic_then_other_members() {
        val members = listOf(ChatMember(me, "Me", null), ChatMember("a", "Nguyễn Thị Lan", null), ChatMember("b", "Trần Minh Đức", null))
        val chat = ChatSummary(id = "c", kind = ChatKind.Group, members = members)
        assertEquals("Nguyễn Thị Lan, Trần Minh Đức", chat.displayTitle(me))
        assertEquals("Dự án Alpha", chat.copy(topic = "Dự án Alpha").displayTitle(me))
        assertEquals("Group chat", ChatSummary(id = "c", kind = ChatKind.Group).displayTitle(me))
        assertEquals("Chat", ChatSummary(id = "c", kind = ChatKind.OneOnOne).displayTitle(me))
        val many = (1..6).map { ChatMember("u$it", "U$it", null) }
        assertEquals("U1, U2, U3 +3", ChatSummary(id = "c", members = many).displayTitle(me))
    }

    @Test
    fun peer_only_for_one_on_one() {
        val members = listOf(ChatMember(me, "Me", null), ChatMember("a", "Lan", null))
        assertEquals("Lan", ChatSummary(id = "c", kind = ChatKind.OneOnOne, members = members).peer(me)?.displayName)
        assertNull(ChatSummary(id = "c", kind = ChatKind.Group, members = members).peer(me))
    }

    @Test
    fun account_key_is_stable_hex_and_hides_the_identifier() {
        val a = AccountInfo("oid.tid", "tid", "oid", "a@example.invalid")
        assertEquals(32, a.accountKey.length)
        assertTrue(a.accountKey.all { it in '0'..'9' || it in 'a'..'f' })
        assertEquals(a.accountKey, a.copy(displayName = "x").accountKey)
        assertNotEquals(a.accountKey, AccountInfo("oid2.tid", "tid", "oid2", "b@example.invalid").accountKey)
        assertFalse(a.accountKey.contains("oid"))
    }

    @Test
    fun plain_text_strips_html_and_decodes_entities() {
        assertEquals("Hello world & co", PlainText.fromBody("<p>Hello&nbsp;<b>world</b></p><div>&amp; co</div>", "html"))
        assertEquals("a b", PlainText.fromBody("a<br>b", "html"))
        assertEquals("keep <b> as is", PlainText.fromBody("keep <b> as is", "text"))
        assertEquals("x", PlainText.fromBody("<style>p{}</style>x", "html"))
        assertEquals("😀", PlainText.fromBody("&#x1F600;", "html"))
        assertEquals("", PlainText.fromBody(null, "html"))
        assertEquals("abc…", PlainText.truncate("abcdefgh", 4))
        assertEquals("abc", PlainText.truncate("abc", 4))
    }
}
