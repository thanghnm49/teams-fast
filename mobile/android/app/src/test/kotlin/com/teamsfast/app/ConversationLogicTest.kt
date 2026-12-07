package com.teamsfast.app

import com.teamsfast.app.conversation.Avatars
import com.teamsfast.app.conversation.MenuOptions
import com.teamsfast.app.conversation.MessageRender
import com.teamsfast.app.conversation.PresenceKind
import com.teamsfast.app.conversation.PresenceUi
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.model.MessageReaction
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PresenceInfo
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ConversationLogicTest {
    private val t0 = Instant.parse("2026-12-04T05:00:00Z")
    private fun msg(id: String = "m1", html: String = "<p>Xin chào</p>", from: String? = "u1", state: MessageState = MessageState.Sent) =
        ChatMessage(id = id, chatId = "c", fromUserId = from, fromDisplayName = "Lan", createdAt = t0, bodyContent = html, state = state)

    @Test
    fun initials_use_first_and_last_word_and_survive_vietnamese() {
        assertEquals("NL", Avatars.initials("Nguyễn Thị Lan"))
        assertEquals("ĐL", Avatars.initials("Đỗ Khánh Linh"))
        assertEquals("A", Avatars.initials("alex"))
        assertEquals("?", Avatars.initials("  "))
        assertEquals("?", Avatars.initials(null))
    }

    @Test
    fun avatar_colour_is_stable_per_key() {
        assertEquals(Avatars.color("User-1"), Avatars.color("user-1"))
    }

    @Test
    fun presence_maps_graph_availability() {
        fun kind(a: String) = PresenceUi.kind(PresenceInfo("u", a, a))
        assertEquals(PresenceKind.Available, kind("Available"))
        assertEquals(PresenceKind.Busy, kind("BusyIdle"))
        assertEquals(PresenceKind.Away, kind("BeRightBack"))
        assertEquals(PresenceKind.DoNotDisturb, kind("DoNotDisturb"))
        assertEquals(PresenceKind.Offline, kind("Offline"))
        assertEquals(PresenceKind.Unknown, kind("PresenceUnknown"))
        assertEquals(PresenceKind.Unknown, PresenceUi.kind(null))
    }

    @Test
    fun render_of_a_deleted_message_has_placeholder_and_no_chips() {
        val r = MessageRender.build(msg().copy(deletedAt = t0, bodyContent = "", reactions = listOf(MessageReaction("👍", "u2", null, t0))), "me", null)
        assertEquals("", r.plainText)
        assertTrue(r.chips.isEmpty())
        assertEquals(MessageRender.DELETED_TEXT, r.document.toPlainText())
    }

    @Test
    fun render_extracts_the_reply_quote_and_reaction_chips() {
        val ref = MessageAttachment("a1", "messageReference", null, null, """{"messagePreview":"Họp sáng mai","messageSender":{"user":{"displayName":"Đức"}}}""", null)
        val r = MessageRender.build(
            msg(html = """<attachment id="a1"></attachment><p>OK</p>""").copy(
                attachments = listOf(ref),
                reactions = listOf(MessageReaction("👍", "me", null, t0), MessageReaction("👍", "u2", "Lan", t0)),
            ),
            "me", null,
        )
        assertEquals("Đức", r.quote?.sender)
        assertEquals("Họp sáng mai", r.quote?.preview)
        assertEquals(1, r.chips.size)
        assertEquals(2, r.chips[0].count)
        assertTrue(r.chips[0].isMine)
        assertTrue(r.chips[0].names.contains("You"))
        assertTrue(r.attachments.isEmpty())
    }

    @Test
    fun a_broken_quote_attachment_still_renders() {
        val q = MessageRender.parseQuote(MessageAttachment("a", "messageReference", null, null, "not json", null))
        assertNotNull(q)
        assertNull(q!!.sender)
    }

    @Test
    fun menu_offers_edit_and_delete_only_for_my_confirmed_messages() {
        val mine = MenuOptions.of(msg(from = "me"), mine = true, hasText = true)
        assertTrue(mine.edit && mine.delete && mine.react && mine.reply && mine.copy)
        val theirs = MenuOptions.of(msg(), mine = false, hasText = true)
        assertFalse(theirs.edit || theirs.delete)
        assertTrue(theirs.react && theirs.reply)
        val deleted = MenuOptions.of(msg().copy(deletedAt = t0), mine = true, hasText = false)
        assertFalse(deleted.react || deleted.edit || deleted.copy)
    }

    @Test
    fun menu_of_a_failed_local_message_offers_retry_and_discard_only() {
        val failed = msg(id = "local:abc", from = "me", state = MessageState.Failed)
        val o = MenuOptions.of(failed, mine = true, hasText = true)
        assertTrue(o.retry && o.discard)
        assertFalse(o.react || o.edit || o.delete || o.reply)
        val pending = MenuOptions.of(msg(id = "local:abd", from = "me", state = MessageState.Pending), mine = true, hasText = true)
        assertFalse(pending.retry || pending.discard)
    }
}
