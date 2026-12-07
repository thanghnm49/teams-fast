package com.teamsfast.sync

import com.teamsfast.core.ChatCache
import com.teamsfast.core.Clock
import com.teamsfast.core.html.OutgoingMessage
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import com.teamsfast.core.model.MessageState
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphContent
import com.teamsfast.graph.GraphPage
import com.teamsfast.graph.GraphPhoto
import com.teamsfast.graph.GraphServiceException
import com.teamsfast.graph.dto.GraphChat
import com.teamsfast.graph.dto.GraphChatMessage
import com.teamsfast.graph.dto.GraphChatMessageReaction
import com.teamsfast.graph.dto.GraphIdentity
import com.teamsfast.graph.dto.GraphIdentitySet
import com.teamsfast.graph.dto.GraphItemBody
import com.teamsfast.graph.dto.GraphPresence
import com.teamsfast.graph.dto.GraphReactionIdentitySet
import com.teamsfast.graph.dto.GraphUser
import java.time.Instant
import kotlinx.coroutines.delay

class FakeClock(var current: Instant = Instant.parse("2026-12-01T12:00:00Z")) : Clock {
    override fun now(): Instant = current
    fun advanceSeconds(s: Long) { current = current.plusSeconds(s) }
}

class InMemoryCache(initial: List<ChatSummary> = emptyList()) : ChatCache {
    val rows = LinkedHashMap<String, ChatSummary>().also { m -> initial.forEach { m[it.id] = it } }
    val kv = HashMap<String, String>()
    val messages = HashMap<String, MutableMap<String, ChatMessage>>()
    val syncStates = HashMap<String, ChatSyncState>()
    var upserts = 0

    override suspend fun loadChats(): List<ChatSummary> = rows.values.toList()
    override suspend fun upsertChats(chats: Collection<ChatSummary>) {
        upserts++
        chats.forEach { rows[it.id] = it }
    }
    override suspend fun getValue(key: String) = kv[key]
    override suspend fun setValue(key: String, value: String?) {
        if (value == null) kv.remove(key) else kv[key] = value
    }

    private fun chat(id: String) = messages.getOrPut(id) { LinkedHashMap() }

    override suspend fun loadMessages(chatId: String, limit: Int, before: Instant?): List<ChatMessage> =
        chat(chatId).values.filter { before == null || it.createdAt < before }.sortedByDescending { it.createdAt }.take(limit).reversed()

    override suspend fun getMessages(chatId: String, ids: Collection<String>): Map<String, ChatMessage> =
        chat(chatId).filterKeys { it in ids }

    override suspend fun upsertMessages(messages: Collection<ChatMessage>) {
        for (m in messages) {
            val old = chat(m.chatId)[m.id]
            if (old == null || m.lastModifiedAt >= old.lastModifiedAt || m.state != old.state) chat(m.chatId)[m.id] = m
        }
    }

    override suspend fun deleteMessage(chatId: String, messageId: String) {
        chat(chatId).remove(messageId)
    }

    override suspend fun loadUnconfirmed(): List<ChatMessage> =
        messages.values.flatMap { it.values }.filter { it.state != MessageState.Sent }.sortedBy { it.createdAt }

    override suspend fun pruneMessages(chatId: String, keep: Int): Int {
        val confirmed = chat(chatId).values.filter { it.state == MessageState.Sent }.sortedByDescending { it.createdAt }
        val drop = confirmed.drop(keep)
        drop.forEach { chat(chatId).remove(it.id) }
        return drop.size
    }

    override suspend fun getSyncState(chatId: String) = syncStates[chatId] ?: ChatSyncState(null, true, null)
    override suspend fun setSyncState(chatId: String, state: ChatSyncState) {
        syncStates[chatId] = state
    }
}

/** A Graph with a tiny in-memory chat store that behaves like the message endpoints (ordering, filters, paging). */
class FakeGraph(private val clock: Clock = FakeClock()) : GraphApi {
    var pages: List<List<GraphChat>> = listOf(emptyList())
    var me = GraphUser(id = "u-me", displayName = "Trần Minh Đức")
    val listCalls = mutableListOf<String?>()
    var failure: (() -> Throwable?)? = null
    var latencyMillis = 0L

    // messages
    val store = HashMap<String, MutableList<GraphChatMessage>>()
    val calls = mutableListOf<String>()
    val sentHtml = mutableListOf<String>()
    var messageFailure: ((String) -> Throwable?)? = null
    var gate: kotlinx.coroutines.CompletableDeferred<Unit>? = null
    var users = listOf<GraphUser>()
    var names = mutableMapOf<String, String>()
    var presences = mutableListOf<GraphPresence>()
    var presenceFailure: Throwable? = null
    private var seq = 0

    override suspend fun getMe() = me

    override suspend fun listChats(nextLink: String?, top: Int): GraphPage<GraphChat> {
        listCalls += nextLink
        if (latencyMillis > 0) delay(latencyMillis)
        failure?.invoke()?.let { throw it }
        val index = nextLink?.removePrefix("page:")?.toInt() ?: 0
        return GraphPage(pages[index], if (index + 1 < pages.size) "page:${index + 1}" else null)
    }

    override suspend fun getMyPhoto(): GraphPhoto? = null

    private fun enter(call: String) {
        calls += call
        messageFailure?.invoke(call)?.let { throw it }
    }

    private fun list(chatId: String) = store.getOrPut(chatId) { ArrayList() }
    private fun created(m: GraphChatMessage) = Instant.parse(m.createdDateTime)
    private fun modified(m: GraphChatMessage) = Instant.parse(m.lastModifiedDateTime ?: m.createdDateTime)

    private fun page(items: List<GraphChatMessage>, top: Int, chatId: String, tag: String): GraphPage<GraphChatMessage> {
        val first = items.take(top)
        return GraphPage(first, if (items.size > top) "more:$chatId:$tag:$top" else null)
    }

    override suspend fun getLatestMessages(chatId: String, top: Int): GraphPage<GraphChatMessage> {
        enter("latest:$chatId")
        return page(list(chatId).sortedByDescending(::created), top, chatId, "latest")
    }

    override suspend fun getMessagesBefore(chatId: String, before: Instant, top: Int): GraphPage<GraphChatMessage> {
        enter("before:$chatId:$before")
        return page(list(chatId).filter { created(it) < before }.sortedByDescending(::created), top, chatId, "before")
    }

    override suspend fun getMessagesModifiedSince(chatId: String, since: Instant, top: Int): GraphPage<GraphChatMessage> {
        enter("since:$chatId:$since")
        return page(list(chatId).filter { modified(it) > since }.sortedByDescending(::modified), top, chatId, "since")
    }

    override suspend fun getMessagesPage(nextLink: String): GraphPage<GraphChatMessage> = GraphPage(emptyList(), null)

    override suspend fun getMessage(chatId: String, messageId: String): GraphChatMessage = list(chatId).first { it.id == messageId }

    override suspend fun sendMessage(chatId: String, message: OutgoingMessage): GraphChatMessage {
        enter("send:$chatId")
        gate?.await()
        sentHtml += message.html
        val now = clock.now().toString()
        val m = GraphChatMessage(
            id = "srv-${++seq}", messageType = "message", createdDateTime = now, lastModifiedDateTime = now, chatId = chatId,
            from = GraphIdentitySet(user = GraphIdentity(id = me.id, displayName = me.displayName)),
            body = GraphItemBody("html", message.html),
        )
        list(chatId) += m
        return m
    }

    private fun replace(chatId: String, id: String, f: (GraphChatMessage) -> GraphChatMessage) {
        val l = list(chatId)
        val i = l.indexOfFirst { it.id == id }
        l[i] = f(l[i])
    }

    override suspend fun updateMessage(chatId: String, messageId: String, message: OutgoingMessage) {
        enter("update:$messageId")
        val now = clock.now().toString()
        replace(chatId, messageId) { it.copy(body = GraphItemBody("html", message.html), lastEditedDateTime = now, lastModifiedDateTime = now) }
    }

    override suspend fun softDeleteMessage(myUserId: String, chatId: String, messageId: String) {
        enter("delete:$messageId")
        val now = clock.now().toString()
        replace(chatId, messageId) { it.copy(deletedDateTime = now, lastModifiedDateTime = now) }
    }

    override suspend fun setReaction(chatId: String, messageId: String, reactionType: String) {
        enter("react:$messageId:$reactionType")
        gate?.await()
        val now = clock.now().toString()
        replace(chatId, messageId) {
            it.copy(
                reactions = it.reactions.orEmpty() + GraphChatMessageReaction(reactionType, null, null, now, GraphReactionIdentitySet(GraphIdentity(id = me.id))),
                lastModifiedDateTime = now,
            )
        }
    }

    override suspend fun unsetReaction(chatId: String, messageId: String, reactionType: String) {
        enter("unreact:$messageId:$reactionType")
        gate?.await()
        replace(chatId, messageId) { m -> m.copy(reactions = m.reactions.orEmpty().filterNot { it.reactionType == reactionType && it.user?.user?.id == me.id }) }
    }

    override suspend fun markChatRead(chatId: String, myUserId: String, tenantId: String) {
        enter("read:$chatId:$tenantId")
    }

    override suspend fun getChat(chatId: String): GraphChat {
        enter("getChat:$chatId")
        return GraphChat(id = chatId, chatType = "group", topic = "T")
    }

    var createdChat: GraphChat? = null
    var createRequests = mutableListOf<Triple<String, List<String>, String?>>()

    override suspend fun createChat(myUserId: String, otherUserIds: Collection<String>, topic: String?): GraphChat {
        enter("createChat")
        createRequests += Triple(myUserId, otherUserIds.toList(), topic)
        return createdChat ?: GraphChat(id = "new-chat", chatType = if (otherUserIds.size > 1) "group" else "oneOnOne", topic = topic)
    }

    override suspend fun searchUsers(query: String, top: Int): List<GraphUser> {
        enter("search:$query")
        return users
    }

    override suspend fun getUserDisplayName(userId: String): String? {
        enter("name:$userId")
        return names[userId]
    }

    override suspend fun getPresences(userIds: Collection<String>): List<GraphPresence> {
        enter("presence:${userIds.size}")
        presenceFailure?.let { throw it }
        return presences.filter { p -> userIds.any { it.equals(p.id, true) } }
    }

    override suspend fun downloadGraphContent(url: String, maxBytes: Long): GraphContent = GraphContent(ByteArray(0), null)

    fun addMessage(chatId: String, id: String, created: String, text: String, from: String = "u-lan", modified: String = created, name: String = "Lan") {
        list(chatId) += GraphChatMessage(
            id = id, messageType = "message", createdDateTime = created, lastModifiedDateTime = modified, chatId = chatId,
            from = GraphIdentitySet(user = GraphIdentity(id = from, displayName = name)), body = GraphItemBody("html", "<p>$text</p>"),
        )
    }

    fun failWith(f: (String) -> Throwable?) { messageFailure = f }
}

fun serviceError(code: Int) = GraphServiceException(code, "x", "failed with $code")
