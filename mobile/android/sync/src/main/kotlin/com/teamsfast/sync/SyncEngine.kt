package com.teamsfast.sync

import com.teamsfast.core.Clock
import com.teamsfast.core.ChatCache
import com.teamsfast.core.SystemClock
import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphClient
import com.teamsfast.graph.GraphLogger
import com.teamsfast.graph.GraphMapper
import com.teamsfast.graph.GraphServiceException
import com.teamsfast.graph.RetryPolicy
import java.io.IOException
import kotlin.random.Random
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull

enum class ConnectionState { Unknown, Online, Offline, Throttled, AuthenticationRequired }

/** Cadence of the polling loop. Mirrors the desktop `SyncOptions` (chat list part). */
class SyncOptions(
    val chatListIntervalForegroundMillis: Long = 15_000,
    val chatListIntervalBackgroundMillis: Long = 60_000,
    /** Pages of the chat list fetched on the first sync of a session; later syncs fetch only the newest page. */
    val initialChatPages: Int = 6,
    /** Wait after a non-transient Graph error (403/404/400): keep going at a gentle cadence instead of hammering. */
    val nonTransientRetryMillis: Long = 30_000,
    val minWaitMillis: Long = 200,
    /** The open chat is polled faster than the list (desktop: 5 s focused, 30 s in the background). */
    val activeChatIntervalForegroundMillis: Long = 5_000,
    val activeChatIntervalBackgroundMillis: Long = 30_000,
    /** Confirmed messages kept per chat in the cache; older ones are pruned and reload from Graph on demand. */
    val maxCachedMessagesPerChat: Int = 2_000,
    val maxChangePages: Int = 5,
    /** The incremental poll re-reads this much before the cursor so a message modified during the previous poll is never missed. */
    val cursorOverlapMillis: Long = 2_000,
)

/** What the UI needs to restart interactive sign-in after [ConnectionState.AuthenticationRequired]. */
data class AuthChallenge(val claims: String?)

/**
 * Local-first synchronization (chat list here; the open conversation is [messages]). The cache is served immediately, Graph changes are merged and written back.
 * Without push there is no change feed on mobile yet, so the engine polls with adaptive intervals and backs off on errors/throttling.
 * No background work: [run] is meant to be driven by the foreground lifecycle (`repeatOnLifecycle(STARTED)`).
 */
class SyncEngine(
    private val graph: GraphApi,
    private val cache: ChatCache,
    val myUserId: String,
    private val options: SyncOptions = SyncOptions(),
    val myTenantId: String = "",
    private val clock: Clock = SystemClock,
    private val backoff: RetryPolicy = RetryPolicy(baseDelayMillis = 2_000, maxDelayMillis = 120_000),
    private val random: Random = Random.Default,
    private val logger: GraphLogger = GraphLogger.None,
    /** Runs fire-and-forget work of [messages] (optimistic sends). Tests pass a test scope. */
    scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Default),
) {
    /** Messages, history, send/edit/delete, reactions, read marks, new chats and presence of the open conversation. */
    val messages: MessageEngine = MessageEngine(this, graph, cache, options, clock, logger, scope, backoff, random)

    private val gate = Mutex()
    private val known = LinkedHashMap<String, ChatSummary>()
    private var cacheLoaded = false
    private var initialListDone = false
    private var consecutiveFailures = 0
    private val wake = Channel<Unit>(Channel.CONFLATED)

    private val _chats = MutableStateFlow<List<ChatSummary>>(emptyList())
    private val _connection = MutableStateFlow(ConnectionState.Unknown)
    private val _challenge = MutableStateFlow<AuthChallenge?>(null)
    private val _displayName = MutableStateFlow<String?>(null)

    /** Chats sorted newest first (hidden chats included; the UI decides what to show). */
    val chats: StateFlow<List<ChatSummary>> = _chats.asStateFlow()
    val connection: StateFlow<ConnectionState> = _connection.asStateFlow()

    /** Non-null while sign-in must be renewed interactively (CAE claims challenge, revoked session). */
    val authChallenge: StateFlow<AuthChallenge?> = _challenge.asStateFlow()

    /** The signed-in user's display name from `GET /me` (cached encrypted, so it is there offline). */
    val displayName: StateFlow<String?> = _displayName.asStateFlow()

    /** True while the app is visible and focused; selects the foreground or background interval. */
    @Volatile
    var foreground: Boolean = true

    /** Loads the cached chat list (once) and publishes it. Returns the list. */
    suspend fun loadCache(): List<ChatSummary> = gate.withLock {
        if (!cacheLoaded) {
            val cached = cache.loadChats()
            known.clear()
            cached.forEach { known[it.id] = it }
            cache.getValue(KEY_DISPLAY_NAME)?.let { _displayName.value = it }
            cacheLoaded = true
            publish()
        }
        _chats.value
    }

    /**
     * One-shot local-first flow: emits the cached chats immediately, then fetches /me/chats, merges, writes the cache and emits again.
     * Errors from the fetch propagate after the first emission, so the caller still has the cached data.
     */
    fun chatsLocalFirst(): Flow<List<ChatSummary>> = flow {
        emit(loadCache())
        syncChatListOnce()
        emit(_chats.value)
    }

    /** Wakes the loop now (pull to refresh, app resumed, sign-in renewed). Also resumes it after [ConnectionState.AuthenticationRequired]. */
    fun wake() {
        wake.trySend(Unit)
    }

    /** Called after a successful interactive sign-in. */
    fun resumeAfterSignIn() {
        _challenge.value = null
        wake()
    }

    /** The polling loop. Runs until cancelled; each call starts with the cached list, then syncs. */
    suspend fun run() {
        loadCache()
        refreshProfile()
        while (true) {
            if (_challenge.value != null) {
                wake.receive()
                if (_challenge.value != null) continue
            }

            var waitMillis: Long
            try {
                syncChatListOnce()
                consecutiveFailures = 0
                _connection.value = ConnectionState.Online
                waitMillis = if (foreground) options.chatListIntervalForegroundMillis else options.chatListIntervalBackgroundMillis
            } catch (e: CancellationException) {
                throw e
            } catch (e: AuthenticationRequiredException) {
                _connection.value = ConnectionState.AuthenticationRequired
                _challenge.value = AuthChallenge(e.claims)
                continue
            } catch (e: Exception) {
                if (isConnectivityFailure(e)) {
                    consecutiveFailures++
                    waitMillis = (e as? GraphServiceException)?.retryAfterMillis ?: backoff.computeBackoff(consecutiveFailures, random)
                    _connection.value = if (e is GraphServiceException && e.isThrottled) ConnectionState.Throttled else ConnectionState.Offline
                    logger.info("Sync paused (${e.javaClass.simpleName}); retrying in ${waitMillis / 1000}s")
                } else {
                    // Non-transient (403/404/400) or unexpected: don't hammer the endpoint; continue with a gentle cadence.
                    logger.warn(if (e is GraphServiceException) "Sync request failed: ${e.statusCode} ${e.code}" else "Sync failed: ${e.javaClass.simpleName}")
                    waitMillis = options.nonTransientRetryMillis
                }
            }

            withTimeoutOrNull(waitMillis.coerceAtLeast(options.minWaitMillis)) { wake.receive() }
        }
    }

    /** Fetches the newest chat page(s), merges them into the known chats, persists the changes and publishes the list. */
    suspend fun syncChatListOnce() {
        val maxPages = if (initialListDone) 1 else options.initialChatPages
        var next: String? = null
        val fetched = ArrayList<com.teamsfast.graph.dto.GraphChat>()
        for (i in 0 until maxPages) {
            val page = graph.listChats(next, GraphClient.MAX_PAGE_SIZE)
            fetched += page.items
            next = page.nextLink ?: break
        }

        loadCache()
        val changed = gate.withLock {
            val changed = ArrayList<ChatSummary>()
            for (g in fetched) {
                if (g.id.isEmpty()) continue
                val existing = known[g.id]
                val mapped = GraphMapper.toChat(g, existing)
                if (existing != null && !hasMeaningfulChange(existing, mapped)) continue
                known[g.id] = mapped
                changed += mapped
            }
            initialListDone = true
            changed
        }

        if (changed.isNotEmpty()) {
            cache.upsertChats(changed)
            gate.withLock { publish() }
        }
    }

    /** Best-effort `GET /me` for the display name; failures other than a needed sign-in are ignored (cached name stays). */
    suspend fun refreshProfile() {
        try {
            val name = graph.getMe().let(GraphMapper::toProfile).displayName
            _displayName.value = name
            cache.setValue(KEY_DISPLAY_NAME, name)
        } catch (e: CancellationException) {
            throw e
        } catch (e: AuthenticationRequiredException) {
            _connection.value = ConnectionState.AuthenticationRequired
            _challenge.value = AuthChallenge(e.claims)
        } catch (e: Exception) {
            logger.debug("Profile refresh skipped (${e.javaClass.simpleName})")
        }
    }

    /** The current chat summary, from the published snapshot. */
    fun getChat(chatId: String): ChatSummary? = _chats.value.firstOrNull { it.id == chatId }

    /** Persists and publishes changed chat summaries (new last message, read marker, a newly created chat). */
    internal suspend fun storeChats(chats: Collection<ChatSummary>) {
        if (chats.isEmpty()) return
        loadCache()
        gate.withLock {
            for (c in chats) known[c.id] = c
        }
        cache.upsertChats(chats)
        gate.withLock { publish() }
    }

    /** A request outside the polling loop needs interactive sign-in (claims challenge, revoked session). */
    internal fun signalAuthenticationRequired(claims: String?) {
        _connection.value = ConnectionState.AuthenticationRequired
        _challenge.value = AuthChallenge(claims)
    }

    /** Cancels background work started by the engine (fire-and-forget sends). Call when the session ends. */
    fun close() {
        messages.close()
    }

    private fun publish() {
        _chats.update { known.values.sortedByDescending { it.lastMessageAt?.toEpochMilli() ?: Long.MIN_VALUE } }
    }

    companion object {
        const val KEY_DISPLAY_NAME = "me.displayName"

        internal fun hasMeaningfulChange(a: ChatSummary, b: ChatSummary): Boolean =
            a.lastMessageId != b.lastMessageId ||
                a.lastMessageAt != b.lastMessageAt ||
                a.lastReadAt != b.lastReadAt ||
                a.lastMessagePreview != b.lastMessagePreview ||
                a.topic != b.topic ||
                a.isHidden != b.isHidden ||
                a.meetingJoinUrl != b.meetingJoinUrl ||
                a.members.map { "${it.userId}|${it.displayName}" } != b.members.map { "${it.userId}|${it.displayName}" }

        internal fun isConnectivityFailure(e: Throwable): Boolean =
            e is IOException || (e is GraphServiceException && e.isTransient)
    }
}
