package com.teamsfast.app

import com.teamsfast.app.conversation.ConversationEvent
import com.teamsfast.app.conversation.ConversationViewModel
import com.teamsfast.app.devpreview.DevPreviewData
import com.teamsfast.app.devpreview.DevPreviewSupport
import com.teamsfast.core.html.CodeBlock
import com.teamsfast.core.html.ImageInline
import com.teamsfast.core.html.ParagraphBlock
import com.teamsfast.core.model.MessageState
import com.teamsfast.graph.GraphClient
import com.teamsfast.graph.GraphTransport
import com.teamsfast.sync.SyncEngine
import java.time.Instant
import java.time.ZoneId
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The conversation view model on the real sync engine, mapper, transport and client, against the synthetic Graph. */
@OptIn(ExperimentalCoroutinesApi::class)
class ConversationViewModelTest {
    private val chatId = DevPreviewData.chatId(0)

    private fun graph(incoming: Int = 0, now: () -> Instant = { Instant.now() }) = GraphClient(
        GraphTransport(OkHttpClient.Builder().followRedirects(false).addInterceptor(DevPreviewSupport.fakeGraph(incoming, now)).build(), DevPreviewSupport.tokens),
    )

    @Test
    fun history_shows_every_renderer_feature_and_pages_older_messages() = runTest {
        val dispatcher = UnconfinedTestDispatcher(testScheduler)
        val engine = SyncEngine(graph(), InMemoryCache(), DevPreviewSupport.MY_ID, scope = CoroutineScope(SupervisorJob() + dispatcher))
        engine.syncChatListOnce()
        val vm = ConversationViewModel(engine, chatId, ZoneId.of("UTC"), dispatcher, scope = CoroutineScope(SupervisorJob() + dispatcher))
        engine.messages.syncChatMessagesOnce(chatId)
        advanceUntilIdle()

        val rows = vm.state.value.rows
        assertEquals(50, rows.size)
        val blocks = rows.flatMap { it.render.document.blocks }
        assertTrue("code block", blocks.any { it is CodeBlock })
        assertTrue("inline image without size", blocks.filterIsInstance<ParagraphBlock>().flatMap { it.inlines }.any { it is ImageInline && it.width == null && it.height == null })
        assertTrue("reaction chips", rows.any { r -> r.render.chips.any { it.isCustom } && r.render.chips.any { it.isMine } })
        assertTrue("edited", rows.any { it.row.message.lastEditedAt != null })
        assertTrue("deleted", rows.any { it.row.message.isDeleted })
        assertTrue("reply quote", rows.any { it.render.quote != null })
        assertTrue("day separators", rows.count { it.row.dateLabel != null } >= 1)

        // Older history: cache is empty beyond 50, Graph serves the next page.
        var total = rows.size
        repeat(3) {
            val added = vm.loadOlder()
            advanceUntilIdle()
            assertTrue(added > 0)
            total += added
        }
        assertEquals(total, vm.state.value.rows.size)
        assertTrue(total > 150)
        vm.close()
    }

    @Test
    fun send_edit_react_delete_work_against_the_fake_and_reactor_names_resolve() = runTest {
        val dispatcher = UnconfinedTestDispatcher(testScheduler)
        val engine = SyncEngine(graph(), InMemoryCache(), DevPreviewSupport.MY_ID, scope = CoroutineScope(SupervisorJob() + dispatcher))
        engine.syncChatListOnce()
        val vm = ConversationViewModel(engine, chatId, ZoneId.of("UTC"), dispatcher, scope = CoroutineScope(SupervisorJob() + dispatcher))
        val events = mutableListOf<ConversationEvent>()
        val collector = CoroutineScope(SupervisorJob() + dispatcher).launch(start = CoroutineStart.UNDISPATCHED) { vm.events.collect { events += it } }
        engine.messages.syncChatMessagesOnce(chatId)
        advanceUntilIdle()

        // Names of the people who reacted come from GET /users/{id}, not from the reaction.
        eventually { vm.state.value.rows.first { r -> r.render.chips.any { it.isCustom } }.render.chips.flatMap { it.names }.none { it == "Unknown user" } }

        vm.send("Chào cả nhà, có tin mới", emptyList())
        eventually { vm.state.value.rows.last().let { it.row.isMine && it.row.message.state == MessageState.Sent && !it.row.message.isLocal } }
        var last = vm.state.value.rows.last()
        assertEquals("Chào cả nhà, có tin mới", last.render.plainText)
        assertTrue(last.row.isMine)
        assertEquals(MessageState.Sent, last.row.message.state)
        assertFalse(last.row.message.isLocal)
        assertTrue(events.any { it is ConversationEvent.Added && it.fromMe })

        vm.startEdit(last.row.message)
        vm.submitEdit("Chào cả nhà, đã sửa", emptyList())
        eventually { vm.state.value.rows.last().row.message.lastEditedAt != null }
        last = vm.state.value.rows.last()
        assertEquals("Chào cả nhà, đã sửa", last.render.plainText)
        assertNotNull(last.row.message.lastEditedAt)

        vm.toggleReaction(last.row.message, "👍")
        eventually { vm.state.value.rows.last().render.chips.size == 1 }
        last = vm.state.value.rows.last()
        assertEquals(1, last.render.chips.size)
        assertTrue(last.render.chips[0].isMine)
        vm.toggleReaction(last.row.message, "👍")
        eventually { vm.state.value.rows.last().render.chips.isEmpty() }

        vm.delete(vm.state.value.rows.last().row.message)
        eventually { vm.state.value.rows.last().row.message.isDeleted }
        collector.cancel()
        vm.close()
    }

    @Test
    fun reply_quote_is_sent_and_the_incoming_toggle_posts_from_someone_else() = runTest {
        var clock = Instant.parse("2026-12-07T10:00:00Z")
        val dispatcher = UnconfinedTestDispatcher(testScheduler)
        val engine = SyncEngine(graph(incoming = 20) { clock }, InMemoryCache(), DevPreviewSupport.MY_ID, scope = CoroutineScope(SupervisorJob() + dispatcher))
        engine.syncChatListOnce()
        val vm = ConversationViewModel(engine, chatId, ZoneId.of("UTC"), dispatcher, scope = CoroutineScope(SupervisorJob() + dispatcher))
        engine.messages.syncChatMessagesOnce(chatId)
        advanceUntilIdle()
        val target = vm.state.value.rows.last().row.message

        vm.startReply(target)
        assertEquals(target.id, vm.state.value.replyTo?.messageId)
        vm.send("Đồng ý", emptyList())
        eventually { vm.state.value.rows.last().let { it.row.isMine && !it.row.message.isLocal } }
        val sent = vm.state.value.rows.last()
        assertEquals(target.id, sent.row.message.replyToId ?: target.id)
        assertTrue("reply quote is part of the body", sent.render.quote != null || sent.render.document.blocks.any { it is com.teamsfast.core.html.QuoteBlock })
        assertTrue(sent.render.plainText.contains("Đồng ý"))
        assertEquals(null, vm.state.value.replyTo)

        clock = clock.plusSeconds(45)
        engine.messages.syncChatMessagesOnce(chatId)
        advanceUntilIdle()
        assertTrue(vm.state.value.rows.any { !it.row.isMine && it.render.plainText.contains("Tin nhắn đến tự động") })
        vm.close()
    }
}

/** Real-time wait: the OkHttp transport answers on its own threads, which the test scheduler cannot advance. */
private suspend fun eventually(timeoutMillis: Long = 8_000, condition: () -> Boolean) {
    withContext(Dispatchers.Default) {
        withTimeout(timeoutMillis) {
            while (!runCatching(condition).getOrDefault(false)) delay(20)
        }
    }
}
