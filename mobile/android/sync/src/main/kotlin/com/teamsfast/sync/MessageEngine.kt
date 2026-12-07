package com.teamsfast.sync

import com.teamsfast.core.ChatCache
import com.teamsfast.core.Clock
import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.html.ComposerMention
import com.teamsfast.core.html.MessageSanitizer
import com.teamsfast.core.html.OutgoingMessage
import com.teamsfast.core.html.OutgoingMessageBuilder
import com.teamsfast.core.html.ReplyQuote
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageMention
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PersonResult
import com.teamsfast.core.model.ReactionKeys
import com.teamsfast.core.text.PlainText
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphClient
import com.teamsfast.graph.GraphLogger
import com.teamsfast.graph.GraphMapper
import com.teamsfast.graph.GraphServiceException
import com.teamsfast.graph.dto.GraphChatMessage
import java.io.IOException
import java.time.Duration
import java.time.Instant
import java.util.UUID
import kotlin.random.Random
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

/** Messages of one chat that were added, changed (edited, deleted, reacted to, state) or removed (a local copy replaced by the server's). */
class MessagesUpdate(val chatId: String, val upserted: List<ChatMessage>, val removedIds: List<String>)

/** A page of older messages: [messages] are in chronological order. */
class HistoryPage(val messages: List<ChatMessage>, val hasMore: Boolean)

/**
 * The open conversation: cache-first history paging, an open-chat poll, optimistic send with reconciliation, edit/delete, optimistic
 * reactions with rollback, monotonic read marks, the chat summary kept in step with the newest message, new chats, names and presence.
 * Port of the message half of the desktop `SyncEngine`. Everything is foreground-only: [runOpenChat] is driven by the screen lifecycle.
 */
class MessageEngine internal constructor(
    private val sync: SyncEngine,
    private val graph: GraphApi,
    private val cache: ChatCache,
    private val options: SyncOptions,
    private val clock: Clock,
    private val logger: GraphLogger,
    private val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Default),
    private val backoff: com.teamsfast.graph.RetryPolicy = com.teamsfast.graph.RetryPolicy(baseDelayMillis = 2_000, maxDelayMillis = 120_000),
    private val random: Random = Random.Default,
) {
    private val _updates = MutableSharedFlow<MessagesUpdate>(extraBufferCapacity = 256, onBufferOverflow = BufferOverflow.DROP_OLDEST)

    /** Every change to cached messages, in order. Collect while a conversation is open. */
    val updates: SharedFlow<MessagesUpdate> = _updates.asSharedFlow()

    val presence = PresenceTracker(graph, logger = logger)
    val names = UserNameResolver(graph, logger)

    private val wake = Channel<Unit>(Channel.CONFLATED)
    private val activeSync = Mutex()
    private val reactionsInFlight = HashSet<String>()
    private val _activeChatId = MutableStateFlow<String?>(null)
    private var consecutiveFailures = 0

    /** The conversation whose poll is running, if any. */
    val activeChatId: StateFlow<String?> = _activeChatId.asStateFlow()

    private val myUserId get() = sync.myUserId
    private val myName get() = sync.displayName.value.orEmpty()

    fun close() {
        scope.cancel()
    }

    /** Polls the open chat now (message sent, screen resumed). */
    fun wake() {
        wake.trySend(Unit)
    }

    // ---------------- Reading ----------------

    suspend fun loadCached(chatId: String, limit: Int): List<ChatMessage> = cache.loadMessages(chatId, limit)

    /** Older history: cache first, then Graph (`$filter=createdDateTime lt oldest`). Messages are chronological. */
    suspend fun loadOlder(chatId: String, oldest: Instant, pageSize: Int = GraphClient.MAX_PAGE_SIZE): HistoryPage {
        val cached = cache.loadMessages(chatId, pageSize, oldest)
        if (cached.size >= pageSize) return HistoryPage(cached, true)

        val state = cache.getSyncState(chatId)
        if (!state.hasMoreHistory && cached.isNotEmpty()) return HistoryPage(cached, false)

        val before = cached.firstOrNull()?.createdAt ?: oldest
        val page = graph.getMessagesBefore(chatId, before, pageSize)
        val fetched = page.items.filter { it.id.isNotEmpty() }.map { GraphMapper.toMessage(it, chatId) }
        cache.upsertMessages(fetched)
        val hasMore = page.nextLink != null || fetched.size >= pageSize
        val oldestLoaded = fetched.minOfOrNull { it.createdAt } ?: state.oldestLoaded
        cache.setSyncState(chatId, state.copy(hasMoreHistory = hasMore, oldestLoaded = oldestLoaded))

        val merged = (cached + fetched).groupBy { it.id }.map { (_, copies) -> copies.maxBy { it.lastModifiedAt } }.sortedBy { it.createdAt }
        return HistoryPage(merged, hasMore)
    }

    /**
     * The open-chat poll. Fast while the app is in front, never when it is not collected. Returns only by cancellation or when sign-in is
     * needed (then [SyncEngine.authChallenge] is set and the UI renews sign-in; call again after [SyncEngine.resumeAfterSignIn]).
     */
    suspend fun runOpenChat(chatId: String, onPolled: () -> Unit = {}) {
        _activeChatId.value = chatId
        try {
            while (true) {
                var waitMillis: Long
                try {
                    syncChatMessagesOnce(chatId)
                    consecutiveFailures = 0
                    waitMillis = if (sync.foreground) options.activeChatIntervalForegroundMillis else options.activeChatIntervalBackgroundMillis
                } catch (e: CancellationException) {
                    throw e
                } catch (e: AuthenticationRequiredException) {
                    sync.signalAuthenticationRequired(e.claims)
                    return
                } catch (e: Exception) {
                    if (SyncEngine.isConnectivityFailure(e)) {
                        consecutiveFailures++
                        waitMillis = (e as? GraphServiceException)?.retryAfterMillis ?: backoff.computeBackoff(consecutiveFailures, random)
                        logger.info("Chat sync paused (${e.javaClass.simpleName}); retrying in ${waitMillis / 1000}s")
                    } else {
                        logger.warn(if (e is GraphServiceException) "Chat sync failed: ${e.statusCode} ${e.code}" else "Chat sync failed: ${e.javaClass.simpleName}")
                        waitMillis = options.nonTransientRetryMillis
                    }
                }
                onPolled()
                withTimeoutOrNull(waitMillis.coerceAtLeast(options.minWaitMillis)) { wake.receive() }
            }
        } finally {
            if (_activeChatId.value == chatId) _activeChatId.value = null
        }
    }

    /** One poll of the chat: first the newest page, afterwards only what changed since the cursor. Results equal to the cache are dropped. */
    suspend fun syncChatMessagesOnce(chatId: String) = activeSync.withLock {
        val state = cache.getSyncState(chatId)
        val stateCursor = state.cursor
        val fetched = ArrayList<ChatMessage>()
        var hasMore: Boolean? = null
        if (stateCursor == null) {
            val page = graph.getLatestMessages(chatId, GraphClient.MAX_PAGE_SIZE)
            fetched += page.items.map { GraphMapper.toMessage(it, chatId) }
            hasMore = page.nextLink != null
        } else {
            val since = stateCursor.minusMillis(options.cursorOverlapMillis)
            var page = graph.getMessagesModifiedSince(chatId, since, GraphClient.MAX_PAGE_SIZE)
            fetched += page.items.map { GraphMapper.toMessage(it, chatId) }
            var i = 1
            while (i < options.maxChangePages && page.nextLink != null) {
                page = graph.getMessagesPage(page.nextLink!!)
                fetched += page.items.map { GraphMapper.toMessage(it, chatId) }
                i++
            }
        }
        val upserts = fetched.filter { it.id.isNotEmpty() }

        // The cursor overlap returns the newest message(s) again on every poll: keep only what differs from the cache.
        val changed = dropUnchanged(chatId, upserts)
        val removed = reconcileLocal(chatId, changed)
        if (changed.isNotEmpty()) cache.upsertMessages(changed)

        var cursor = upserts.maxOfOrNull { it.lastModifiedAt } ?: state.cursor
        if (stateCursor != null && cursor != null && cursor < stateCursor) cursor = stateCursor

        var oldest = state.oldestLoaded
        if (upserts.isNotEmpty()) {
            val min = upserts.minOf { it.createdAt }
            oldest = if (oldest == null || min < oldest) min else oldest
        }

        // A chats row must exist so that the sync state can be persisted.
        if (stateCursor == null) sync.getChat(chatId)?.let { cache.upsertChats(listOf(it)) }

        val newState = ChatSyncState(cursor ?: clock.now(), hasMore ?: state.hasMoreHistory, oldest)
        if (newState != state) cache.setSyncState(chatId, newState)

        if (changed.isNotEmpty() || removed.isNotEmpty()) {
            _updates.tryEmit(MessagesUpdate(chatId, changed, removed))
            cache.pruneMessages(chatId, options.maxCachedMessagesPerChat)
            updateSummaryFromMessages(chatId, changed)
        }
    }

    private suspend fun dropUnchanged(chatId: String, fetched: List<ChatMessage>): List<ChatMessage> {
        if (fetched.isEmpty()) return fetched
        val cached = cache.getMessages(chatId, fetched.map { it.id })
        return fetched.filter { m ->
            val old = cached[m.id]
            old == null || (old != m && (m.lastModifiedAt >= old.lastModifiedAt || m.state != old.state))
        }
    }

    /**
     * The chat list only learns about a new message at its next poll. When the open chat's own sync sees a message newer than the
     * summary, the summary (preview, sender, time) is updated at once, so the list and its unread state do not lag.
     */
    private suspend fun updateSummaryFromMessages(chatId: String, upserts: List<ChatMessage>) {
        val newest = upserts.filter { !it.isLocal && it.kind == MessageKind.Message && it.state == MessageState.Sent }.maxByOrNull { it.createdAt }
        val chat = sync.getChat(chatId)
        if (newest == null || chat == null || !newest.createdAt.isAfter(chat.lastMessageAt ?: Instant.MIN)) return

        var updated = withNewestMessage(chat, newest)
        if (newest.isFrom(myUserId)) updated = updated.copy(lastReadAt = GraphMapper.maxDate(chat.lastReadAt, newest.createdAt))
        sync.storeChats(listOf(updated))
    }

    /**
     * Resolves "uncertain" failed local messages whose send actually succeeded (e.g. the response was lost): a server message from me with
     * the same plain text within two minutes replaces the local copy.
     */
    internal suspend fun reconcileLocal(chatId: String, serverMessages: List<ChatMessage>): List<String> {
        val mine = serverMessages.filter { it.isFrom(myUserId) }
        if (mine.isEmpty()) return emptyList()
        val removed = ArrayList<String>()
        val locals = cache.loadUnconfirmed().filter { it.chatId == chatId && it.state == MessageState.Failed }
        for (local in locals) {
            val text = MessageSanitizer.toPlainText(local.bodyContent, local.bodyContentType)
            val match = mine.firstOrNull {
                Duration.between(it.createdAt, local.createdAt).abs() < Duration.ofMinutes(2) &&
                    MessageSanitizer.toPlainText(it.bodyContent, it.bodyContentType) == text
            }
            if (match != null) {
                cache.deleteMessage(chatId, local.id)
                removed += local.id
            }
        }
        return removed
    }

    // ---------------- Commands ----------------

    /** Optimistic send: the local message is stored and announced at once and replaced by the server copy when Graph confirms. */
    suspend fun send(chatId: String, text: String, mentions: List<ComposerMention> = emptyList(), reply: ReplyQuote? = null): ChatMessage {
        val outgoing = OutgoingMessageBuilder.build(text, mentions, reply)
        val clientId = UUID.randomUUID().toString().replace("-", "")
        val now = clock.now()
        val local = ChatMessage(
            id = ChatMessage.localId(clientId), chatId = chatId, clientId = clientId, state = MessageState.Pending,
            fromUserId = myUserId, fromDisplayName = myName, createdAt = now, lastModifiedAt = now,
            bodyContent = outgoing.html, mentions = outgoing.mentions.map { MessageMention(it.id, it.mentionText, it.userId) },
        )
        cache.upsertMessages(listOf(local))
        _updates.tryEmit(MessagesUpdate(chatId, listOf(local), emptyList()))
        scope.launch { sendCore(local, outgoing) }
        return local
    }

    suspend fun retry(failed: ChatMessage) {
        if (!failed.isLocal) return
        val pending = failed.copy(state = MessageState.Pending, errorMessage = null)
        cache.upsertMessages(listOf(pending))
        _updates.tryEmit(MessagesUpdate(failed.chatId, listOf(pending), emptyList()))
        val outgoing = OutgoingMessage(failed.bodyContent, failed.mentions.map { com.teamsfast.core.html.OutgoingMention(it.id, it.text, it.userId.orEmpty(), it.text) })
        scope.launch { sendCore(pending, outgoing) }
    }

    suspend fun discard(local: ChatMessage) {
        if (!local.isLocal) return
        cache.deleteMessage(local.chatId, local.id)
        _updates.tryEmit(MessagesUpdate(local.chatId, emptyList(), listOf(local.id)))
    }

    private suspend fun sendCore(local: ChatMessage, outgoing: OutgoingMessage) {
        try {
            val sent: GraphChatMessage = graph.sendMessage(local.chatId, outgoing)
            val server = GraphMapper.toMessage(sent, local.chatId).copy(clientId = local.clientId)
            cache.deleteMessage(local.chatId, local.id)
            cache.upsertMessages(listOf(server))
            _updates.tryEmit(MessagesUpdate(local.chatId, listOf(server), listOf(local.id)))
            sync.getChat(local.chatId)?.let { chat ->
                sync.storeChats(
                    listOf(
                        chat.copy(
                            lastMessageId = server.id, lastMessageAt = server.createdAt, lastMessageFromId = myUserId, lastMessageFromName = myName,
                            lastMessagePreview = preview(server), lastReadAt = GraphMapper.maxDate(chat.lastReadAt, server.createdAt),
                        ),
                    ),
                )
            }
        } catch (e: CancellationException) {
            throw e // Shutting down: the message stays Pending and is shown as failed after the next start.
        } catch (e: Exception) {
            val message = when {
                e is AuthenticationRequiredException -> "Sign-in required. Sign in again, then retry."
                e is GraphServiceException && e.isForbidden -> "You don't have permission to send to this chat."
                e is GraphServiceException -> e.message ?: "The message could not be sent."
                e is IOException -> "Network unavailable. The message was not sent."
                else -> "The message could not be sent."
            }
            logger.warn("Send failed (${e.javaClass.simpleName})")
            val failed = local.copy(state = MessageState.Failed, errorMessage = message)
            runCatching { cache.upsertMessages(listOf(failed)) }
            _updates.tryEmit(MessagesUpdate(local.chatId, listOf(failed), emptyList()))
            if (e is AuthenticationRequiredException) sync.signalAuthenticationRequired(e.claims)
        }
    }

    suspend fun edit(message: ChatMessage, newText: String, mentions: List<ComposerMention> = emptyList()) {
        val outgoing = OutgoingMessageBuilder.build(newText, mentions)
        graph.updateMessage(message.chatId, message.id, outgoing)
        val now = clock.now()
        val updated = message.copy(
            bodyContent = outgoing.html, bodyContentType = "html", lastEditedAt = now, lastModifiedAt = now,
            mentions = outgoing.mentions.map { MessageMention(it.id, it.mentionText, it.userId) },
        )
        cache.upsertMessages(listOf(updated))
        _updates.tryEmit(MessagesUpdate(message.chatId, listOf(updated), emptyList()))
    }

    suspend fun delete(message: ChatMessage) {
        graph.softDeleteMessage(myUserId, message.chatId, message.id)
        val now = clock.now()
        val updated = message.copy(deletedAt = now, lastModifiedAt = now, bodyContent = "", reactions = emptyList())
        cache.upsertMessages(listOf(updated))
        _updates.tryEmit(MessagesUpdate(message.chatId, listOf(updated), emptyList()))
    }

    /**
     * Toggles the user's reaction. The change is stored and shown first and sent afterwards; a failed request restores the previous
     * reactions and rethrows. A second toggle of the same reaction while the first is in flight is ignored (returns null).
     * Returns whether the reaction is now the user's.
     */
    suspend fun toggleReaction(message: ChatMessage, reaction: String): Boolean? {
        val key = message.id + "|" + ReactionKeys.normalize(reaction)
        if (!synchronized(reactionsInFlight) { reactionsInFlight.add(key) }) return null
        try {
            val toggled = ReactionKeys.toggle(message.reactions, reaction, myUserId, myName, clock.now())
            val optimistic = message.copy(reactions = toggled.reactions)
            cache.upsertMessages(listOf(optimistic))
            _updates.tryEmit(MessagesUpdate(message.chatId, listOf(optimistic), emptyList()))
            try {
                if (toggled.nowMine) graph.setReaction(message.chatId, message.id, reaction) else graph.unsetReaction(message.chatId, message.id, reaction)
            } catch (e: Throwable) {
                withContext(kotlinx.coroutines.NonCancellable) {
                    cache.upsertMessages(listOf(message))
                    _updates.tryEmit(MessagesUpdate(message.chatId, listOf(message), emptyList()))
                }
                throw e
            }
            return toggled.nowMine
        } finally {
            synchronized(reactionsInFlight) { reactionsInFlight.remove(key) }
        }
    }

    /**
     * Marks the chat read up to its newest message. The newest message is the later of the chat summary's and the newest one in the local
     * cache (the chat list lags behind the open chat's own sync). The marker only moves forward and a read chat costs no request.
     */
    suspend fun markRead(chatId: String) {
        var chat = sync.getChat(chatId) ?: return
        val newest = cache.loadMessages(chatId, 8).lastOrNull { !it.isLocal && it.kind == MessageKind.Message }
        if (newest != null && newest.createdAt.isAfter(chat.lastMessageAt ?: Instant.MIN)) chat = withNewestMessage(chat, newest)
        if (!chat.isUnread(myUserId)) return

        graph.markChatRead(chatId, myUserId, sync.myTenantId)
        sync.storeChats(listOf(chat.copy(lastReadAt = GraphMapper.maxDate(chat.lastReadAt, chat.lastMessageAt))))
    }

    // ---------------- People ----------------

    /** Creates (or finds, for 1:1) a chat with the given people and adds it to the chat list. */
    suspend fun createChat(userIds: Collection<String>, topic: String?): ChatSummary {
        val created = graph.createChat(myUserId, userIds, topic)
        val full = if (!created.members.isNullOrEmpty()) created else graph.getChat(created.id)
        var chat = GraphMapper.toChat(full, sync.getChat(full.id))
        if (chat.lastMessageAt == null) chat = chat.copy(lastMessageAt = clock.now())
        sync.storeChats(listOf(chat))
        return chat
    }

    /** People matching [query] for a new chat (never the signed-in user). */
    suspend fun searchPeople(query: String, top: Int = 15): List<PersonResult> =
        graph.searchUsers(query, top).map(GraphMapper::toPerson).filter { !it.id.equals(myUserId, ignoreCase = true) && it.id.isNotEmpty() }

    companion object {
        const val DELETED_PREVIEW = GraphMapper.DELETED_PREVIEW

        /** The summary with its "last message" fields taken from a message the chat list has not reported yet. */
        internal fun withNewestMessage(chat: ChatSummary, message: ChatMessage): ChatSummary = chat.copy(
            lastMessageId = message.id,
            lastMessageAt = message.createdAt,
            lastMessageFromId = message.fromUserId,
            lastMessageFromName = message.fromDisplayName,
            lastMessagePreview = preview(message),
        )

        internal fun preview(message: ChatMessage): String =
            if (message.isDeleted) DELETED_PREVIEW
            else PlainText.truncate(PlainText.fromBody(message.bodyContent, message.bodyContentType), GraphMapper.PREVIEW_MAX_CHARS)
    }
}
