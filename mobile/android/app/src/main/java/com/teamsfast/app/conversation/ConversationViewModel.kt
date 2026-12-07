package com.teamsfast.app.conversation

import com.teamsfast.core.html.OutgoingMessageBuilder
import com.teamsfast.core.html.ReplyQuote
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PeopleDirectory
import com.teamsfast.core.model.PresenceInfo
import com.teamsfast.core.model.ReactionSummary
import com.teamsfast.core.ui.MessageGrouping
import com.teamsfast.core.ui.MessageList
import com.teamsfast.core.ui.MessageRow
import com.teamsfast.core.ui.ReadMarkPolicy
import com.teamsfast.sync.SyncEngine
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** One row of the conversation as the screen draws it. [render] is cached per message, so equal rows are skipped by Compose. */
data class UiRow(val row: MessageRow, val render: MessageRender, val senderName: String) {
    val id: String get() = row.message.id
}

/** The message the composer is replying to. */
data class ReplyTarget(val messageId: String, val senderName: String, val preview: String) {
    val quote: ReplyQuote get() = ReplyQuote(messageId, senderName, preview)
}

data class ConversationState(
    val rows: List<UiRow> = emptyList(),
    val loading: Boolean = true,
    val loadingOlder: Boolean = false,
    val hasMoreHistory: Boolean = true,
    /** Messages from others that arrived while the reader was scrolled up. */
    val newCount: Int = 0,
    val replyTo: ReplyTarget? = null,
    val editing: ChatMessage? = null,
)

/** Something the list must react to; consumed by the screen's [com.teamsfast.core.ui.BottomPinTracker]. */
sealed interface ConversationEvent {
    /** New messages were added at the end: [fromMe] (always scrolls) and how many came from others. */
    data class Added(val fromMe: Boolean, val fromOthers: Int) : ConversationEvent
}

/**
 * State of one open conversation: cache-first message list, live updates from the engine, optimistic send/edit/delete/react,
 * older history, reaction names, presence and debounced read marks. Everything the screen needs is a flow.
 */
class ConversationViewModel(
    private val engine: SyncEngine,
    val chatId: String,
    private val zone: ZoneId = ZoneId.systemDefault(),
    private val computeDispatcher: CoroutineDispatcher = Dispatchers.Default,
    private val readDebounceMillis: Long = ReadMarkPolicy.DEBOUNCE_MILLIS,
    /** Lives as long as the conversation is on screen; [close] cancels it. Tests pass a test scope. */
    private val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate),
) {
    private val messages = engine.messages
    val myUserId: String = engine.myUserId

    private val list = MessageList()
    private val directory = PeopleDirectory()
    private val renders = ConcurrentHashMap<String, Cached>()
    private var peopleVersion = 0
    private val rebuild = Channel<Unit>(Channel.CONFLATED)

    private class Cached(val version: Int, val render: MessageRender)

    private val _state = MutableStateFlow(ConversationState())
    val state: StateFlow<ConversationState> = _state.asStateFlow()

    private val _events = MutableSharedFlow<ConversationEvent>(extraBufferCapacity = 64)
    val events: SharedFlow<ConversationEvent> = _events.asSharedFlow()

    private val _notices = MutableSharedFlow<String>(extraBufferCapacity = 8)

    /** One-shot messages for a snackbar (failed edit, delete, reaction, history). */
    val notices: SharedFlow<String> = _notices.asSharedFlow()

    /** The chat summary: title, members, kind. Null while the chat is unknown (deleted or not synced yet). */
    val chat: StateFlow<ChatSummary?> = engine.chats.map { all -> all.firstOrNull { it.id == chatId } }
        .stateIn(scope, SharingStarted.Eagerly, engine.getChat(chatId))

    val presence: StateFlow<Map<String, PresenceInfo>> = messages.presence.presence

    private val foreground = MutableStateFlow(false)
    private val pinned = MutableStateFlow(true)

    init {
        engine.getChat(chatId)?.let { directory.addRange(it.members) }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            messages.updates.collect { u -> if (u.chatId == chatId) onUpdate(u.upserted, u.removedIds) }
        }
        scope.launch { rebuildLoop() }
        scope.launch { loadInitial() }
        scope.launch { readMarkLoop() }
        scope.launch { chat.collect { c -> if (c != null && directory.addRange(c.members)) bumpPeople() } }
    }

    // ---------------- Loading ----------------

    private suspend fun loadInitial() {
        try {
            val cached = messages.loadCached(chatId, INITIAL_PAGE)
            list.apply(cached)
            learnPeople(cached)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            // An unreadable cache is not fatal: the poll refills it.
        }
        _state.update { it.copy(loading = false) }
        requestRebuild()
        _events.tryEmit(ConversationEvent.Added(fromMe = true, fromOthers = 0))
    }

    private fun onUpdate(upserted: List<ChatMessage>, removed: List<String>) {
        val change = list.apply(upserted, removed)
        if (!change.changed) return
        learnPeople(upserted)
        if (change.added.isNotEmpty()) {
            val mine = change.added.count { it.isFrom(myUserId) }
            val others = change.added.count { !it.isFrom(myUserId) && it.kind == MessageKind.Message }
            _events.tryEmit(ConversationEvent.Added(fromMe = mine > 0, fromOthers = others))
        }
        requestRebuild()
        resolveReactionNames(upserted)
    }

    /** Older history (cache first, then Graph). Returns how many rows were added above the first one. */
    suspend fun loadOlder(): Int {
        val s = _state.value
        if (s.loadingOlder || !s.hasMoreHistory || s.loading) return 0
        val oldest = list.oldest?.createdAt ?: return 0
        _state.update { it.copy(loadingOlder = true) }
        try {
            val page = messages.loadOlder(chatId, oldest)
            val added = list.prepend(page.messages)
            learnPeople(page.messages)
            _state.update { it.copy(hasMoreHistory = page.hasMore && added > 0) }
            requestRebuild()
            resolveReactionNames(page.messages)
            return added
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            _notices.tryEmit("Could not load older messages.")
            return 0
        } finally {
            _state.update { it.copy(loadingOlder = false) }
        }
    }

    // ---------------- Reader state (reported by the screen) ----------------

    /** The list follows its newest message (true) or the reader scrolled up (false). */
    fun onPinnedChanged(isPinned: Boolean) {
        if (pinned.value == isPinned) return
        pinned.value = isPinned
        if (isPinned) {
            _state.update { it.copy(newCount = 0) }
            if (list.trimIfNeeded(true) > 0) {
                _state.update { it.copy(hasMoreHistory = true) }
                requestRebuild()
            }
        }
    }

    /** Other people's messages arrived while the reader is scrolled up. */
    fun addNewCount(count: Int) {
        if (count > 0) _state.update { it.copy(newCount = it.newCount + count) }
    }

    fun setForeground(value: Boolean) {
        foreground.value = value
    }

    // ---------------- Commands ----------------

    fun send(text: String, picked: List<Pair<String, String>>) {
        val body = text.trim()
        if (body.isEmpty()) return
        val reply = _state.value.replyTo
        val mentions = OutgoingMessageBuilder.locateMentions(body, picked)
        _state.update { it.copy(replyTo = null) }
        scope.launch {
            try {
                messages.send(chatId, body, mentions, reply?.quote)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                _notices.tryEmit("The message could not be sent.")
            }
        }
    }

    fun startReply(message: ChatMessage) {
        val render = renders[message.id]?.render
        val name = senderName(message)
        val preview = (render?.plainText ?: MessageRender.build(message, myUserId, directory).plainText).take(OutgoingMessageBuilder.MAX_QUOTE_PREVIEW)
        _state.update { it.copy(replyTo = ReplyTarget(message.id, name, preview), editing = null) }
    }

    fun cancelReply() = _state.update { it.copy(replyTo = null) }

    fun startEdit(message: ChatMessage) = _state.update { it.copy(editing = message, replyTo = null) }

    fun cancelEdit() = _state.update { it.copy(editing = null) }

    fun submitEdit(text: String, picked: List<Pair<String, String>>) {
        val target = _state.value.editing ?: return
        val body = text.trim()
        _state.update { it.copy(editing = null) }
        if (body.isEmpty()) return
        val mentions = OutgoingMessageBuilder.locateMentions(body, picked)
        scope.launch {
            try {
                messages.edit(target, body, mentions)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                _notices.tryEmit("The message could not be edited.")
            }
        }
    }

    fun delete(message: ChatMessage) {
        scope.launch {
            try {
                if (message.isLocal) messages.discard(message) else messages.delete(message)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                _notices.tryEmit("The message could not be deleted.")
            }
        }
    }

    fun toggleReaction(message: ChatMessage, emoji: String) {
        if (message.isLocal || message.isDeleted) return
        scope.launch {
            try {
                messages.toggleReaction(message, emoji)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                _notices.tryEmit("The reaction could not be saved.")
            }
        }
    }

    fun retry(message: ChatMessage) {
        scope.launch { messages.retry(message) }
    }

    fun discard(message: ChatMessage) {
        scope.launch { messages.discard(message) }
    }

    /** The latest copy of a message shown in the list (the menu acts on this, not on a stale row). */
    fun current(id: String): ChatMessage? = list.messages.firstOrNull { it.id == id }

    /** People the composer can @mention: the members of the chat (never the signed-in user), best match first. */
    fun mentionCandidates(query: String): List<ChatMember> {
        val members = chat.value?.members.orEmpty().filter { !it.userId.isNullOrEmpty() && !it.userId.equals(myUserId, ignoreCase = true) }
        val q = com.teamsfast.core.text.TextFold.fold(query)
        if (q.isEmpty()) return members.take(MAX_MENTION_CANDIDATES)
        val folded = members.map { it to com.teamsfast.core.text.TextFold.fold(it.displayName) }
        return (folded.filter { it.second.startsWith(q) } + folded.filter { !it.second.startsWith(q) && it.second.contains(q) })
            .map { it.first }.take(MAX_MENTION_CANDIDATES)
    }

    // ---------------- Internals ----------------

    private fun senderName(m: ChatMessage): String =
        if (m.isFrom(myUserId)) engine.displayName.value ?: m.fromDisplayName ?: "You" else m.fromDisplayName ?: directory.getName(m.fromUserId) ?: "Unknown user"

    private fun learnPeople(batch: Collection<ChatMessage>) {
        var learned = false
        for (m in batch) learned = directory.add(m.fromUserId, m.fromDisplayName) or learned
        if (learned) bumpPeople()
    }

    private fun bumpPeople() {
        peopleVersion++
        requestRebuild()
    }

    private fun resolveReactionNames(batch: Collection<ChatMessage>) {
        val ids = ReactionSummary.unresolvedUserIds(batch.flatMap { it.reactions }, myUserId, directory)
        if (ids.isEmpty()) return
        scope.launch {
            try {
                if (messages.names.resolve(ids, directory)) bumpPeople()
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                // Names are cosmetic: "Unknown user" stays.
            }
        }
    }

    private fun requestRebuild() {
        rebuild.trySend(Unit)
    }

    private suspend fun rebuildLoop() {
        for (signal in rebuild) {
            val snapshot = list.messages
            val version = peopleVersion
            val rows = withContext(computeDispatcher) { buildRows(snapshot, version) }
            _state.update { it.copy(rows = rows) }
            watchPresence(rows)
        }
    }

    private fun buildRows(snapshot: List<ChatMessage>, version: Int): List<UiRow> {
        val grouped = MessageGrouping.rows(snapshot, myUserId, zone, LocalDate.now(zone)) { DAY_FORMAT.format(it) }
        val ids = HashSet<String>(snapshot.size * 2)
        val result = grouped.map { row ->
            val m = row.message
            ids += m.id
            val cached = renders[m.id]
            val render = if (cached != null && cached.version == version && cached.render.source == m) {
                cached.render
            } else {
                MessageRender.build(m, myUserId, directory).also { renders[m.id] = Cached(version, it) }
            }
            UiRow(row, render, senderName(m))
        }
        renders.keys.retainAll(ids)
        return result
    }

    private fun watchPresence(rows: List<UiRow>) {
        val ids = LinkedHashSet<String>()
        chat.value?.peer(myUserId)?.userId?.let { ids += it }
        for (r in rows.takeLast(PRESENCE_ROWS)) r.row.message.fromUserId?.let { if (!it.equals(myUserId, ignoreCase = true)) ids += it }
        if (ids.isNotEmpty()) messages.presence.watch(ids)
    }

    /** Debounced, monotonic read mark: only while the app is in front, the list shows its end and there is something unseen. */
    private suspend fun readMarkLoop() {
        val unseen = engine.chats.map { all -> all.firstOrNull { it.id == chatId }?.isUnread(myUserId) == true }.distinctUntilChanged()
        combine(foreground, pinned, unseen) { f, p, u -> ReadMarkPolicy.shouldMarkRead(f, p, u) }
            .distinctUntilChanged()
            .collectLatest { wanted ->
                if (!wanted) return@collectLatest
                while (true) {
                    delay(readDebounceMillis)
                    try {
                        messages.markRead(chatId)
                        return@collectLatest
                    } catch (e: CancellationException) {
                        throw e
                    } catch (_: Exception) {
                        delay(READ_RETRY_MILLIS)
                    }
                }
            }
    }

    /** Stops all work of this conversation (leaving the screen). */
    fun close() {
        scope.cancel()
    }

    companion object {
        const val INITIAL_PAGE = 50
        const val MAX_MENTION_CANDIDATES = 6
        private const val PRESENCE_ROWS = 60
        private const val READ_RETRY_MILLIS = 10_000L
        private val DAY_FORMAT: DateTimeFormatter = DateTimeFormatter.ofPattern("dd/MM/yyyy")
    }
}

/** Only messages from Graph or local sends can be reacted to or replied to. */
val ChatMessage.canInteract: Boolean get() = !isLocal && !isDeleted && state == MessageState.Sent && kind == MessageKind.Message



