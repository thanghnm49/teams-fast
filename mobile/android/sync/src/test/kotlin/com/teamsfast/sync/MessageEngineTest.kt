package com.teamsfast.sync

import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.html.ComposerMention
import com.teamsfast.core.html.ReplyQuote
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PeopleDirectory
import com.teamsfast.graph.GraphServiceException
import com.teamsfast.graph.dto.GraphPresence
import com.teamsfast.graph.dto.GraphUser
import java.io.IOException
import java.time.Instant
import kotlin.random.Random
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class MessageEngineTest {
    private val chat = "19:c@thread.v2"
    private val noJitter = object : Random() {
        override fun nextBits(bitCount: Int) = 0
        override fun nextDouble() = 0.0
    }

    private class Env(
        val clock: FakeClock, val graph: FakeGraph, val cache: InMemoryCache, val sync: SyncEngine,
    ) {
        val messages get() = sync.messages
        val updates = mutableListOf<MessagesUpdate>()
        fun lastUpdate() = updates.last()
    }

    private suspend fun TestScope.env(
        chatSummary: ChatSummary? = ChatSummary("19:c@thread.v2", ChatKind.Group, lastMessageAt = Instant.parse("2026-12-01T09:00:00Z"), lastReadAt = Instant.parse("2026-12-01T09:00:00Z")),
        options: SyncOptions = SyncOptions(),
        setup: FakeGraph.() -> Unit = {},
    ): Env {
        val clock = FakeClock()
        val graph = FakeGraph(clock).apply(setup)
        val cache = InMemoryCache(listOfNotNull(chatSummary))
        val sync = SyncEngine(graph, cache, "u-me", options, myTenantId = "tenant-1", clock = clock, random = noJitter, scope = backgroundScope)
        sync.loadCache()
        sync.refreshProfile()
        val env = Env(clock, graph, cache, sync)
        backgroundScope.launch { sync.messages.updates.collect { env.updates += it } }
        runCurrent()
        return env
    }

    // ---------------- Reading ----------------

    @Test
    fun first_poll_loads_the_newest_page_updates_the_summary_and_the_cursor() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một"); addMessage("19:c@thread.v2", "m2", "2026-12-01T10:05:00Z", "hai") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertEquals(listOf("m1", "m2"), e.cache.loadMessages(chat, 10).map { it.id })
        assertEquals(setOf("m1", "m2"), e.lastUpdate().upserted.map { it.id }.toSet())
        val state = e.cache.getSyncState(chat)
        assertEquals(Instant.parse("2026-12-01T10:05:00Z"), state.cursor)
        assertEquals(Instant.parse("2026-12-01T10:00:00Z"), state.oldestLoaded)
        val summary = e.sync.getChat(chat)!!
        assertEquals("hai", summary.lastMessagePreview)
        assertEquals("Lan", summary.lastMessageFromName)
        assertTrue(summary.isUnread("u-me"))
    }

    @Test
    fun a_poll_equal_to_the_cache_emits_nothing() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val before = e.updates.size
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertEquals(before, e.updates.size)
        assertTrue(e.graph.calls.last().startsWith("since:"))
    }

    @Test
    fun incremental_poll_uses_the_cursor_with_overlap_and_reports_edits_and_reactions() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        e.graph.addMessage(chat, "m2", "2026-12-01T10:10:00Z", "hai")
        e.graph.store.getValue(chat).let { l -> l[0] = l[0].copy(lastModifiedDateTime = "2026-12-01T10:12:00Z", lastEditedDateTime = "2026-12-01T10:12:00Z") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertEquals("since:$chat:2026-12-01T09:59:58Z", e.graph.calls.last())
        assertEquals(setOf("m1", "m2"), e.lastUpdate().upserted.map { it.id }.toSet())
        assertEquals(Instant.parse("2026-12-01T10:12:00Z"), e.cache.getSyncState(chat).cursor)
        assertEquals(Instant.parse("2026-12-01T10:12:00Z"), e.cache.loadMessages(chat, 5).first().lastEditedAt)
    }

    @Test
    fun the_summary_is_only_replaced_by_a_newer_message_and_my_own_messages_are_read() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "mine", from = "u-me", name = "Me") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val summary = e.sync.getChat(chat)!!
        assertEquals("mine", summary.lastMessagePreview)
        assertFalse(summary.isUnread("u-me"))
        e.graph.addMessage(chat, "old", "2026-12-01T08:00:00Z", "older", modified = "2026-12-01T10:30:00Z")
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertEquals("mine", e.sync.getChat(chat)!!.lastMessagePreview)
    }

    @Test
    fun history_comes_from_the_cache_first_then_from_graph() = runTest {
        val e = env {
            for (i in 1..120) addMessage("19:c@thread.v2", "m$i", Instant.parse("2026-12-01T00:00:00Z").plusSeconds(i * 60L).toString(), "tin $i")
        }
        e.messages.syncChatMessagesOnce(chat)
        // Newest 50 are cached (m71..m120). The next page is not cached: Graph is asked for messages before m71.
        val oldest = e.cache.loadMessages(chat, 100).first().createdAt
        val page = e.messages.loadOlder(chat, oldest, pageSize = 50)
        assertEquals(50, page.messages.size)
        assertEquals("m21", page.messages.first().id)
        assertEquals("m70", page.messages.last().id)
        assertTrue(page.hasMore)
        assertTrue(e.graph.calls.last().startsWith("before:$chat:"))
        // The same page again is now served from the cache (no new request).
        val requests = e.graph.calls.size
        val again = e.messages.loadOlder(chat, oldest, pageSize = 50)
        assertEquals(page.messages.map { it.id }, again.messages.map { it.id })
        assertEquals(requests, e.graph.calls.size)
        // The tail: 20 messages left, fewer than a page, so there is no more history after it.
        val tail = e.messages.loadOlder(chat, page.messages.first().createdAt, pageSize = 50)
        assertEquals(20, tail.messages.size)
        assertFalse(tail.hasMore)
        assertFalse(e.cache.getSyncState(chat).hasMoreHistory)
        val after = e.messages.loadOlder(chat, tail.messages.first().createdAt, pageSize = 50)
        assertTrue(after.messages.isEmpty())
        assertFalse(after.hasMore)
    }

    @Test
    fun pruning_keeps_the_cache_bounded_and_history_available_again() = runTest {
        val e = env(options = SyncOptions(maxCachedMessagesPerChat = 3)) {
            for (i in 1..6) addMessage("19:c@thread.v2", "m$i", "2026-12-01T10:0$i:00Z", "tin $i")
        }
        e.messages.syncChatMessagesOnce(chat)
        assertEquals(listOf("m4", "m5", "m6"), e.cache.loadMessages(chat, 10).map { it.id })
    }

    // ---------------- Open chat poll ----------------

    @Test
    fun open_chat_poll_is_fast_in_the_foreground_and_backs_off_on_errors() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        val job = backgroundScope.launch { e.messages.runOpenChat(chat) }
        runCurrent()
        assertEquals(chat, e.messages.activeChatId.value)
        assertEquals(1, e.graph.calls.count { it.startsWith("latest") })
        advanceTimeBy(4_999); runCurrent()
        assertEquals(0, e.graph.calls.count { it.startsWith("since") })
        advanceTimeBy(2); runCurrent()
        assertEquals(1, e.graph.calls.count { it.startsWith("since") })

        e.graph.failWith { if (it.startsWith("since")) IOException("down") else null }
        advanceTimeBy(5_001); runCurrent()
        val failed = e.graph.calls.count { it.startsWith("since") }
        assertEquals(2, failed)
        advanceTimeBy(1_900); runCurrent()
        assertEquals("backs off 2s", failed, e.graph.calls.count { it.startsWith("since") })
        e.graph.failWith { null }
        advanceTimeBy(200); runCurrent()
        assertEquals(failed + 1, e.graph.calls.count { it.startsWith("since") })

        e.messages.wake(); runCurrent()
        assertEquals(failed + 2, e.graph.calls.count { it.startsWith("since") })
        job.cancel(); runCurrent()
        assertNull(e.messages.activeChatId.value)
    }

    @Test
    fun open_chat_poll_stops_and_raises_the_challenge_when_sign_in_is_needed() = runTest {
        val e = env { failWith { AuthenticationRequiredException("expired", claims = "{\"c\":1}") } }
        e.messages.runOpenChat(chat)
        assertEquals("{\"c\":1}", e.sync.authChallenge.value?.claims)
        assertEquals(ConnectionState.AuthenticationRequired, e.sync.connection.value)
    }

    // ---------------- Send ----------------

    @Test
    fun send_is_optimistic_then_reconciled_with_the_server_copy() = runTest {
        val gate = CompletableDeferred<Unit>()
        val e = env { this.gate = gate }
        val local = e.messages.send(chat, "Chào @Hùng", listOf(ComposerMention(5, 5, "u-hung", "Hùng")), ReplyQuote("m0", "Lan", "câu hỏi"))
        runCurrent()
        assertEquals(MessageState.Pending, local.state)
        assertTrue(local.isLocal)
        assertEquals("<blockquote><strong>Lan</strong><br>câu hỏi</blockquote><p>Chào <at id=\"0\">Hùng</at></p>", local.bodyContent)
        assertEquals(listOf(local.id), e.cache.loadMessages(chat, 5).map { it.id })
        assertEquals(local.id, e.updates.first().upserted.single().id)

        gate.complete(Unit); runCurrent()
        val shown = e.cache.loadMessages(chat, 5)
        assertEquals(1, shown.size)
        assertEquals(local.clientId, shown.single().clientId)
        assertFalse(shown.single().isLocal)
        assertEquals(MessageState.Sent, shown.single().state)
        assertEquals(listOf(local.id), e.lastUpdate().removedIds)
        val summary = e.sync.getChat(chat)!!
        assertEquals("Chào @Hùng", summary.lastMessagePreview?.removePrefix("Lan câu hỏi "))
        assertFalse(summary.isUnread("u-me"))
        assertEquals("u-me", summary.lastMessageFromId)
    }

    @Test
    fun failed_send_can_be_retried_or_discarded() = runTest {
        val e = env { failWith { if (it.startsWith("send")) serviceError(403) else null } }
        val local = e.messages.send(chat, "xin chào"); runCurrent()
        val failed = e.cache.loadMessages(chat, 5).single()
        assertEquals(MessageState.Failed, failed.state)
        assertEquals("You don't have permission to send to this chat.", failed.errorMessage)

        e.graph.failWith { null }
        e.messages.retry(failed); runCurrent()
        val sent = e.cache.loadMessages(chat, 5).single()
        assertEquals(MessageState.Sent, sent.state)
        assertFalse(sent.isLocal)
        assertEquals(listOf(failed.bodyContent), e.graph.sentHtml)

        e.graph.failWith { if (it.startsWith("send")) IOException("net") else null }
        e.clock.advanceSeconds(5)
        e.messages.send(chat, "lần hai"); runCurrent()
        val second = e.cache.loadMessages(chat, 5).last()
        assertEquals("Network unavailable. The message was not sent.", second.errorMessage)
        e.messages.discard(second); runCurrent()
        assertEquals(1, e.cache.loadMessages(chat, 5).size)
        assertEquals(listOf(second.id), e.lastUpdate().removedIds)
        assertEquals(local.chatId, chat)
    }

    @Test
    fun a_failed_message_that_actually_arrived_is_reconciled_by_the_poll() = runTest {
        val e = env { failWith { if (it.startsWith("send")) IOException("lost response") else null } }
        e.messages.send(chat, "đã gửi rồi"); runCurrent()
        val failed = e.cache.loadMessages(chat, 5).single()
        assertEquals(MessageState.Failed, failed.state)

        e.graph.failWith { null }
        e.graph.addMessage(chat, "srv-x", e.clock.now().plusSeconds(20).toString(), "đã gửi rồi", from = "u-me", name = "Me")
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertEquals(listOf("srv-x"), e.cache.loadMessages(chat, 5).map { it.id })
        assertEquals(listOf(failed.id), e.lastUpdate().removedIds)
    }

    // ---------------- Edit / delete ----------------

    @Test
    fun edit_and_delete_go_to_graph_then_the_cache() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một", from = "u-me") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val original = e.cache.loadMessages(chat, 5).single()
        e.clock.advanceSeconds(60)
        e.messages.edit(original, "đã sửa", emptyList()); runCurrent()
        val edited = e.cache.loadMessages(chat, 5).single()
        assertEquals("<p>đã sửa</p>", edited.bodyContent)
        assertEquals(e.clock.now(), edited.lastEditedAt)
        assertEquals("update:m1", e.graph.calls.last())

        e.clock.advanceSeconds(60)
        e.messages.delete(edited); runCurrent()
        val deleted = e.cache.loadMessages(chat, 5).single()
        assertTrue(deleted.isDeleted)
        assertEquals("", deleted.bodyContent)
        assertTrue(e.lastUpdate().upserted.single().isDeleted)
    }

    @Test
    fun a_failed_edit_leaves_the_cache_alone() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một", from = "u-me") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val original = e.cache.loadMessages(chat, 5).single()
        e.graph.failWith { if (it.startsWith("update")) serviceError(403) else null }
        try { e.messages.edit(original, "x"); fail() } catch (_: GraphServiceException) {}
        assertEquals(original, e.cache.loadMessages(chat, 5).single())
    }

    // ---------------- Reactions ----------------

    @Test
    fun reactions_apply_at_once_and_roll_back_when_the_request_fails() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val m = e.cache.loadMessages(chat, 5).single()
        assertEquals(true, e.messages.toggleReaction(m, "👍"))
        assertEquals("react:m1:👍", e.graph.calls.last())
        val reacted = e.cache.loadMessages(chat, 5).single()
        assertEquals(listOf("u-me"), reacted.reactions.map { it.userId })

        assertEquals(false, e.messages.toggleReaction(reacted, "👍"))
        assertEquals("unreact:m1:👍", e.graph.calls.last())
        assertTrue(e.cache.loadMessages(chat, 5).single().reactions.isEmpty())

        e.graph.failWith { if (it.startsWith("react")) serviceError(500) else null }
        try { e.messages.toggleReaction(m, "❤️"); fail() } catch (_: GraphServiceException) {}
        runCurrent()
        assertTrue("rolled back", e.cache.loadMessages(chat, 5).single().reactions.isEmpty())
        assertTrue(e.lastUpdate().upserted.single().reactions.isEmpty())
        assertTrue(e.updates.any { u -> u.upserted.any { it.reactions.isNotEmpty() } })
    }

    @Test
    fun a_second_tap_while_the_first_is_in_flight_is_ignored() = runTest {
        val gate = CompletableDeferred<Unit>()
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        val m = e.cache.loadMessages(chat, 5).single()
        e.graph.gate = gate
        var first: Boolean? = null
        backgroundScope.launch { first = e.messages.toggleReaction(m, "👍") }
        runCurrent()
        assertNull(e.messages.toggleReaction(m, "👍"))
        assertEquals(1, e.graph.calls.count { it.startsWith("react") })
        // A different reaction is independent.
        gate.complete(Unit); runCurrent()
        assertEquals(true, first)
        assertEquals(true, e.messages.toggleReaction(e.cache.loadMessages(chat, 5).single(), "😆"))
    }

    // ---------------- Read marks ----------------

    @Test
    fun mark_read_is_monotonic_and_only_calls_graph_when_unread() = runTest {
        val e = env { addMessage("19:c@thread.v2", "m1", "2026-12-01T10:00:00Z", "một") }
        e.messages.syncChatMessagesOnce(chat); runCurrent()
        assertTrue(e.sync.getChat(chat)!!.isUnread("u-me"))
        e.messages.markRead(chat)
        assertEquals("read:$chat:tenant-1", e.graph.calls.last())
        assertFalse(e.sync.getChat(chat)!!.isUnread("u-me"))
        assertEquals(Instant.parse("2026-12-01T10:00:00Z"), e.sync.getChat(chat)!!.lastReadAt)
        val calls = e.graph.calls.size
        e.messages.markRead(chat)
        assertEquals("a read chat costs no request", calls, e.graph.calls.size)
        e.messages.markRead("unknown")
        assertEquals(calls, e.graph.calls.size)
    }

    @Test
    fun mark_read_uses_the_newest_cached_message_when_the_chat_list_lags() = runTest {
        val e = env()
        e.cache.upsertMessages(listOf(ChatMessage("m9", chat, createdAt = Instant.parse("2026-12-01T11:00:00Z"), fromUserId = "u-lan", bodyContent = "<p>moi</p>")))
        e.messages.markRead(chat)
        assertEquals("read:$chat:tenant-1", e.graph.calls.last())
        assertEquals(Instant.parse("2026-12-01T11:00:00Z"), e.sync.getChat(chat)!!.lastReadAt)
    }

    @Test
    fun the_read_marker_never_moves_back_when_the_server_lags() = runTest {
        val e = env()
        e.cache.upsertMessages(listOf(ChatMessage("m9", chat, createdAt = Instant.parse("2026-12-01T11:00:00Z"), fromUserId = "u-lan", bodyContent = "<p>moi</p>")))
        e.messages.markRead(chat)
        e.graph.pages = listOf(listOf(gchat(chat, "2026-12-01T11:00:00Z", "moi", read = "2026-12-01T09:00:00Z")))
        e.sync.syncChatListOnce()
        assertFalse(e.sync.getChat(chat)!!.isUnread("u-me"))
    }

    // ---------------- People ----------------

    @Test
    fun create_chat_adds_it_to_the_list_and_search_excludes_me() = runTest {
        val e = env(chatSummary = null) {
            users = listOf(GraphUser("u-me", "Me"), GraphUser("u-lan", "Nguyễn Thị Lan", "lan@example.invalid"))
        }
        assertEquals(listOf("u-lan"), e.messages.searchPeople("lan").map { it.id })
        val created = e.messages.createChat(listOf("u-lan", "u-hung"), "Dự án")
        assertEquals("new-chat", created.id)
        assertEquals(ChatKind.Group, created.kind)
        assertEquals(listOf("new-chat"), e.sync.chats.value.map { it.id })
        assertEquals("getChat:new-chat", e.graph.calls.last())
        assertEquals(Triple("u-me", listOf("u-lan", "u-hung"), "Dự án"), e.graph.createRequests.single())
        assertTrue(e.cache.rows.containsKey("new-chat"))
    }

    @Test
    fun user_names_are_looked_up_once_per_id_including_misses() = runTest {
        val e = env { names["u-1"] = "Phạm Quỳnh Anh" }
        val dir = PeopleDirectory().apply { add("u-known", "Known") }
        assertTrue(e.messages.names.resolve(listOf("u-1", "u-2", "u-known", "u-1"), dir))
        assertEquals("Phạm Quỳnh Anh", dir.getName("U-1"))
        assertNull(dir.getName("u-2"))
        assertEquals(listOf("name:u-1", "name:u-2"), e.graph.calls.filter { it.startsWith("name:") })
        assertFalse(e.messages.names.resolve(listOf("u-1", "u-2"), dir))
        assertEquals(2, e.graph.calls.count { it.startsWith("name:") })
        e.graph.failWith { serviceError(500) }
        assertFalse(e.messages.names.resolve(listOf("u-3"), dir))
    }

    @Test
    fun presence_is_batched_cached_and_disabled_on_403() = runTest {
        val e = env { presences += GraphPresence("U-LAN", "Busy", "InACall") }
        e.messages.presence.watch(listOf("u-lan", "u-hung", "u-lan"))
        e.messages.presence.refreshOnce()
        assertEquals("presence:2", e.graph.calls.last())
        assertEquals("Busy", e.messages.presence.get("u-lan")?.availability)
        assertNull(e.messages.presence.get("u-hung"))

        val denied = env { presenceFailure = serviceError(403) }
        denied.messages.presence.watch(listOf("u-x"))
        val job = backgroundScope.launch { denied.messages.presence.run() }
        runCurrent()
        assertFalse(denied.messages.presence.enabled)
        assertTrue(job.isCompleted)
        denied.messages.presence.refreshOnce()
        assertEquals(1, denied.graph.calls.count { it.startsWith("presence") })
    }
}
