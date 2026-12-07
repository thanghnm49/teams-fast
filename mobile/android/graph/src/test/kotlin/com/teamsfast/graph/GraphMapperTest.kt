package com.teamsfast.graph

import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.graph.dto.GraphChat
import com.teamsfast.graph.dto.GraphChatMessageInfo
import com.teamsfast.graph.dto.GraphChatViewpoint
import com.teamsfast.graph.dto.GraphConversationMember
import com.teamsfast.graph.dto.GraphIdentity
import com.teamsfast.graph.dto.GraphIdentitySet
import com.teamsfast.graph.dto.GraphItemBody
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class GraphMapperTest {
    private val t = Instant.parse("2026-12-01T10:00:00Z")

    private fun preview(at: String, text: String = "hi", deleted: Boolean = false, from: String = "u-lan") =
        GraphChatMessageInfo(
            id = "m-$at", createdDateTime = at, isDeleted = deleted, body = GraphItemBody("text", text),
            from = GraphIdentitySet(user = GraphIdentity(id = from, displayName = "Lan")),
        )

    @Test
    fun last_message_never_moves_backwards() {
        val existing = ChatSummary(id = "c", lastMessageId = "new", lastMessageAt = t, lastMessagePreview = "newer", lastMessageFromId = "me")
        val lagging = GraphChat(id = "c", lastMessagePreview = preview("2026-12-01T09:00:00Z", "older"))
        val merged = GraphMapper.toChat(lagging, existing)
        assertEquals("new", merged.lastMessageId)
        assertEquals(t, merged.lastMessageAt)
        assertEquals("newer", merged.lastMessagePreview)
        assertEquals("me", merged.lastMessageFromId)

        val fresh = GraphMapper.toChat(GraphChat(id = "c", lastMessagePreview = preview("2026-12-01T11:00:00Z", "latest")), existing)
        assertEquals("latest", fresh.lastMessagePreview)
        assertEquals(Instant.parse("2026-12-01T11:00:00Z"), fresh.lastMessageAt)
    }

    @Test
    fun read_marker_only_moves_forward() {
        val existing = ChatSummary(id = "c", lastReadAt = t)
        val stale = GraphChat(id = "c", viewpoint = GraphChatViewpoint(lastMessageReadDateTime = "2026-12-01T09:00:00Z"))
        assertEquals(t, GraphMapper.toChat(stale, existing).lastReadAt)
        val newer = GraphChat(id = "c", viewpoint = GraphChatViewpoint(lastMessageReadDateTime = "2026-12-01T11:00:00Z"))
        assertEquals(Instant.parse("2026-12-01T11:00:00Z"), GraphMapper.toChat(newer, existing).lastReadAt)
        assertNull(GraphMapper.toChat(GraphChat(id = "c")).lastReadAt)
    }

    @Test
    fun members_fall_back_to_the_existing_list_and_names_to_email() {
        val existing = ChatSummary(id = "c", members = listOf(com.teamsfast.core.model.ChatMember("u", "Known", null)))
        assertEquals("Known", GraphMapper.toChat(GraphChat(id = "c"), existing).members[0].displayName)
        val noName = GraphChat(id = "c", members = listOf(GraphConversationMember(userId = "x", email = "x@example.invalid"), GraphConversationMember(userId = "y")))
        assertEquals(listOf("x@example.invalid", "Unknown"), GraphMapper.toChat(noName, existing).members.map { it.displayName })
    }

    @Test
    fun deleted_preview_hidden_flag_kind_and_fallback_timestamp() {
        val c = GraphChat(
            id = "c", chatType = "meeting", lastUpdatedDateTime = "2026-11-30T00:00:00Z",
            lastMessagePreview = preview("2026-12-01T10:00:00Z", deleted = true),
            viewpoint = GraphChatViewpoint(isHidden = true),
        )
        val m = GraphMapper.toChat(c)
        assertEquals(GraphMapper.DELETED_PREVIEW, m.lastMessagePreview)
        assertEquals(ChatKind.Meeting, m.kind)
        assertTrue(m.isHidden)
        assertEquals(ChatKind.Unknown, GraphMapper.toKind("weird"))
        assertEquals(Instant.parse("2026-11-30T00:00:00Z"), GraphMapper.toChat(GraphChat(id = "c", lastUpdatedDateTime = "2026-11-30T00:00:00Z")).lastMessageAt)
    }

    @Test
    fun previews_are_truncated_to_160_chars() {
        val m = GraphMapper.toChat(GraphChat(id = "c", lastMessagePreview = preview("2026-12-01T10:00:00Z", "x".repeat(500))))
        assertEquals(160, m.lastMessagePreview!!.length)
    }
}
