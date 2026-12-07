package com.teamsfast.app

import com.teamsfast.app.session.SessionViewModel
import com.teamsfast.app.session.AppMode
import com.teamsfast.app.ui.ChatRows
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatSummary
import java.time.Instant
import java.time.ZoneId
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatRowsTest {
    private val zone = ZoneId.of("Asia/Ho_Chi_Minh")
    private val now = Instant.parse("2026-12-04T05:00:00Z") // 12:00 local
    private val me = "me"

    @Test
    fun time_formats_today_this_year_and_older() {
        assertEquals("09:30", ChatRows.formatTime(Instant.parse("2026-12-04T02:30:00Z"), now, zone))
        assertEquals("30/11", ChatRows.formatTime(Instant.parse("2026-11-30T02:30:00Z"), now, zone))
        assertEquals("31/12/25", ChatRows.formatTime(Instant.parse("2025-12-31T02:30:00Z"), now, zone))
        assertEquals("", ChatRows.formatTime(null, now, zone))
    }

    @Test
    fun rows_hide_hidden_chats_and_flag_unread() {
        val chats = listOf(
            ChatSummary(id = "a", kind = ChatKind.Group, topic = "Dự án Alpha", lastMessageAt = now, lastMessagePreview = "Xin chào", lastMessageFromId = "u", lastMessageFromName = "Nguyễn Thị Lan"),
            ChatSummary(id = "b", isHidden = true),
            ChatSummary(id = "c", kind = ChatKind.OneOnOne, members = listOf(ChatMember(me, "Me", null), ChatMember("u", "Lê Hoàng Phúc", null)), lastMessageAt = now, lastMessagePreview = "ok", lastMessageFromId = me, lastReadAt = now),
        )
        val rows = ChatRows.from(chats, me, now, zone)
        assertEquals(listOf("a", "c"), rows.map { it.id })
        assertTrue(rows[0].unread)
        assertFalse(rows[1].unread)
        assertEquals("Lê Hoàng Phúc", rows[1].title)
        assertEquals("Nguyễn: Xin chào", rows[0].preview)
        assertEquals("You: ok", rows[1].preview)
    }

    @Test
    fun one_on_one_previews_have_no_sender_prefix() {
        val c = ChatSummary(id = "x", kind = ChatKind.OneOnOne, lastMessagePreview = "hi", lastMessageFromId = "u", lastMessageFromName = "Lan")
        assertEquals("hi", ChatRows.previewOf(c, me))
        assertEquals("", ChatRows.previewOf(ChatSummary(id = "y"), me))
    }

    @Test
    fun mode_resolution_defaults_to_preview_only_in_debug_without_ids() {
        val id = "11111111-2222-3333-4444-555555555555"
        assertEquals(AppMode.DevPreview, SessionViewModel.resolveMode(null, "", "", true))
        assertEquals(AppMode.NotConfigured, SessionViewModel.resolveMode(null, "", "", false))
        assertEquals(AppMode.NotConfigured, SessionViewModel.resolveMode(false, "", "", true))
        assertEquals(AppMode.DevPreview, SessionViewModel.resolveMode(true, id, id, true))
        assertEquals(AppMode.Real, SessionViewModel.resolveMode(null, id, id, true))
        assertEquals(AppMode.Real, SessionViewModel.resolveMode(true, id, id, false))
    }
}
