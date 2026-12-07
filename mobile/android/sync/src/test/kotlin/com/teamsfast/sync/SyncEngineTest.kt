package com.teamsfast.sync

import com.teamsfast.core.ChatCache
import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphPage
import com.teamsfast.graph.GraphPhoto
import com.teamsfast.graph.GraphServiceException
import com.teamsfast.graph.dto.GraphChat
import com.teamsfast.graph.dto.GraphChatMessageInfo
import com.teamsfast.graph.dto.GraphChatViewpoint
import com.teamsfast.graph.dto.GraphIdentity
import com.teamsfast.graph.dto.GraphIdentitySet
import com.teamsfast.graph.dto.GraphItemBody
import com.teamsfast.graph.dto.GraphUser
import java.io.IOException
import java.time.Instant
import kotlin.random.Random
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

fun gchat(id: String, at: String?, text: String = "hello", from: String = "u-lan", read: String? = null, topic: String? = "T-$id") = GraphChat(
    id = id, topic = topic, chatType = "group",
    viewpoint = read?.let { GraphChatViewpoint(lastMessageReadDateTime = it) },
    lastMessagePreview = at?.let {
        GraphChatMessageInfo(
            id = "m-$id-$it", createdDateTime = it, body = GraphItemBody("text", text),
            from = GraphIdentitySet(user = GraphIdentity(id = from, displayName = "Lan")),
        )
    },
)

@OptIn(ExperimentalCoroutinesApi::class)
class SyncEngineTest {
    private val t = "2026-12-01T10:00:00Z"
    private val noJitter = object : Random() {
        override fun nextBits(bitCount: Int) = 0
        override fun nextDouble() = 0.0
    }

    private fun engine(graph: FakeGraph, cache: InMemoryCache, options: SyncOptions = SyncOptions()) =
        SyncEngine(graph, cache, "u-me", options, random = noJitter)

    @Test
    fun local_first_flow_emits_cache_then_merged_result_and_writes_the_cache() = runTest {
        val cached = ChatSummary(id = "old", topic = "cached", lastMessageAt = Instant.parse("2026-11-30T10:00:00Z"))
        val cache = InMemoryCache(listOf(cached))
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("new", t, "Xin chào"))) }
        val emissions = engine(graph, cache).chatsLocalFirst().toList()
        assertEquals(2, emissions.size)
        assertEquals(listOf("old"), emissions[0].map { it.id })
        assertEquals(listOf("new", "old"), emissions[1].map { it.id })
        assertEquals("Xin chào", emissions[1][0].lastMessagePreview)
        assertEquals(setOf("old", "new"), cache.rows.keys)
    }

    @Test
    fun cached_list_is_available_even_when_the_network_fails() = runTest {
        val cache = InMemoryCache(listOf(ChatSummary(id = "old")))
        val graph = FakeGraph().apply { failure = { IOException("offline") } }
        val e = engine(graph, cache)
        val seen = mutableListOf<List<ChatSummary>>()
        try {
            e.chatsLocalFirst().collect { seen += it }
        } catch (_: IOException) {
        }
        assertEquals(1, seen.size)
        assertEquals("old", seen[0].single().id)
    }

    @Test
    fun merge_never_moves_last_message_or_read_marker_backwards() = runTest {
        val newer = ChatSummary(
            id = "c", lastMessageId = "mine", lastMessageAt = Instant.parse("2026-12-01T11:00:00Z"), lastMessagePreview = "sent just now",
            lastMessageFromId = "u-me", lastReadAt = Instant.parse("2026-12-01T11:00:00Z"),
        )
        val cache = InMemoryCache(listOf(newer))
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("c", t, "lagging", read = "2026-12-01T09:00:00Z"))) }
        val e = engine(graph, cache)
        e.loadCache()
        e.syncChatListOnce()
        val c = e.chats.value.single()
        assertEquals("mine", c.lastMessageId)
        assertEquals("sent just now", c.lastMessagePreview)
        assertEquals(Instant.parse("2026-12-01T11:00:00Z"), c.lastReadAt)
        assertFalse(c.isUnread("u-me"))
    }

    @Test
    fun unchanged_chats_are_not_rewritten() = runTest {
        val cache = InMemoryCache()
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("a", t))) }
        val e = engine(graph, cache)
        e.syncChatListOnce()
        assertEquals(1, cache.upserts)
        e.syncChatListOnce()
        assertEquals(1, cache.upserts)
        graph.pages = listOf(listOf(gchat("a", "2026-12-01T10:05:00Z", "changed")))
        e.syncChatListOnce()
        assertEquals(2, cache.upserts)
        assertEquals("changed", e.chats.value.single().lastMessagePreview)
    }

    @Test
    fun first_sync_follows_pages_later_syncs_fetch_only_the_newest_page() = runTest {
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("a", t)), listOf(gchat("b", "2026-12-01T09:00:00Z")), listOf(gchat("c", "2026-12-01T08:00:00Z"))) }
        val e = engine(graph, InMemoryCache())
        e.syncChatListOnce()
        assertEquals(listOf(null, "page:1", "page:2"), graph.listCalls)
        assertEquals(listOf("a", "b", "c"), e.chats.value.map { it.id })
        graph.listCalls.clear()
        e.syncChatListOnce()
        assertEquals(listOf<String?>(null), graph.listCalls)
    }

    @Test
    fun chats_without_a_message_sort_last() = runTest {
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("none", null), gchat("a", t))) }
        val e = engine(graph, InMemoryCache())
        e.syncChatListOnce()
        assertEquals(listOf("a", "none"), e.chats.value.map { it.id })
    }

    @Test
    fun polling_uses_foreground_then_background_interval() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("a", t))) }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        assertEquals(1, graph.listCalls.size)
        assertEquals(ConnectionState.Online, e.connection.value)
        assertEquals("Trần Minh Đức", e.displayName.value)
        advanceTimeBy(14_999); runCurrent()
        assertEquals(1, graph.listCalls.size)
        advanceTimeBy(2); runCurrent()
        assertEquals(2, graph.listCalls.size)

        e.foreground = false
        advanceTimeBy(15_001); runCurrent()   // already waiting with the foreground interval
        assertEquals(3, graph.listCalls.size)
        advanceTimeBy(59_000); runCurrent()
        assertEquals(3, graph.listCalls.size)
        advanceTimeBy(1_500); runCurrent()
        assertEquals(4, graph.listCalls.size)
        job.cancel()
    }

    @Test
    fun wake_triggers_an_immediate_sync() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("a", t))) }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        e.wake(); runCurrent()
        assertEquals(2, graph.listCalls.size)
        job.cancel()
    }

    @Test
    fun failures_back_off_exponentially_and_recover() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply { pages = listOf(listOf(gchat("a", t))); failure = { IOException("down") } }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        assertEquals(ConnectionState.Offline, e.connection.value)
        assertEquals(1, graph.listCalls.size)
        // backoff(1) with no jitter = half of 2s*2^1 = 2s
        advanceTimeBy(1_999); runCurrent()
        assertEquals(1, graph.listCalls.size)
        advanceTimeBy(2); runCurrent()
        assertEquals(2, graph.listCalls.size)
        // backoff(2) = 4s
        advanceTimeBy(3_998); runCurrent()
        assertEquals(2, graph.listCalls.size)
        graph.failure = null
        advanceTimeBy(2); runCurrent()
        assertEquals(3, graph.listCalls.size)
        assertEquals(ConnectionState.Online, e.connection.value)
        job.cancel()
    }

    @Test
    fun throttling_waits_for_retry_after() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply {
            pages = listOf(listOf(gchat("a", t)))
            failure = { GraphServiceException(429, "TooManyRequests", "slow down", retryAfterMillis = 42_000) }
        }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        assertEquals(ConnectionState.Throttled, e.connection.value)
        advanceTimeBy(41_999); runCurrent()
        assertEquals(1, graph.listCalls.size)
        advanceTimeBy(2); runCurrent()
        assertEquals(2, graph.listCalls.size)
        job.cancel()
    }

    @Test
    fun non_transient_errors_use_a_gentle_fixed_cadence() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply { failure = { GraphServiceException(403, "Forbidden", "no") } }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        assertEquals(ConnectionState.Unknown, e.connection.value)
        advanceTimeBy(29_999); runCurrent()
        assertEquals(1, graph.listCalls.size)
        advanceTimeBy(2); runCurrent()
        assertEquals(2, graph.listCalls.size)
        job.cancel()
    }

    @Test
    fun authentication_required_pauses_the_loop_until_sign_in_is_renewed() = runTest(StandardTestDispatcher()) {
        val graph = FakeGraph().apply {
            pages = listOf(listOf(gchat("a", t)))
            failure = { AuthenticationRequiredException("expired", claims = "{\"claims\":1}") }
        }
        val e = engine(graph, InMemoryCache())
        val job = launch { e.run() }
        runCurrent()
        assertEquals(ConnectionState.AuthenticationRequired, e.connection.value)
        assertEquals("{\"claims\":1}", e.authChallenge.value?.claims)
        val calls = graph.listCalls.size
        advanceTimeBy(10 * 60_000L); runCurrent()
        assertEquals("loop must stay paused", calls, graph.listCalls.size)

        graph.failure = null
        e.resumeAfterSignIn(); runCurrent()
        assertNull(e.authChallenge.value)
        assertEquals(ConnectionState.Online, e.connection.value)
        assertEquals(calls + 1, graph.listCalls.size)
        job.cancel()
    }

    @Test
    fun display_name_is_cached_and_survives_a_failed_refresh() = runTest {
        val cache = InMemoryCache()
        val graph = FakeGraph()
        val first = engine(graph, cache)
        first.refreshProfile()
        assertEquals("Trần Minh Đức", cache.kv[SyncEngine.KEY_DISPLAY_NAME])

        val offlineGraph = object : GraphApi by graph {
            override suspend fun getMe(): GraphUser = throw IOException("offline")
        }
        val second = SyncEngine(offlineGraph, cache, "u-me")
        second.loadCache()
        second.refreshProfile()
        assertEquals("Trần Minh Đức", second.displayName.value)
        assertNotNull(second.displayName.value)
        assertTrue(second.chats.value.isEmpty())
    }
}
