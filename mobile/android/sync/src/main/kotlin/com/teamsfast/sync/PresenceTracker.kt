package com.teamsfast.sync

import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.model.PresenceInfo
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphLogger
import com.teamsfast.graph.GraphMapper
import com.teamsfast.graph.GraphServiceException
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.withTimeoutOrNull

/**
 * Batches presence lookups (getPresencesByUserId, max 650 ids) for the users currently visible in the UI. Polls only while [run] is
 * collected under the foreground lifecycle; there is no presence push. Port of the desktop `PresenceTracker`.
 */
class PresenceTracker(
    private val graph: GraphApi,
    private val intervalMillis: Long = 60_000,
    private val logger: GraphLogger = GraphLogger.None,
) {
    private val watched = LinkedHashSet<String>()
    private val wake = Channel<Unit>(Channel.CONFLATED)
    private val _presence = MutableStateFlow<Map<String, PresenceInfo>>(emptyMap())

    /** Latest presence by lower-case user id. */
    val presence: StateFlow<Map<String, PresenceInfo>> = _presence.asStateFlow()

    /** False after Graph said 403 (Presence.Read.All not granted): the dots simply stay hidden. */
    @Volatile
    var enabled: Boolean = true
        private set

    /** Adds users to the watch list (the people visible on screen). A new id triggers an immediate refresh. */
    fun watch(userIds: Collection<String>) {
        var added = false
        synchronized(watched) {
            for (id in userIds) if (id.isNotBlank() && watched.add(id.lowercase())) added = true
        }
        if (added) wake.trySend(Unit)
    }

    fun get(userId: String?): PresenceInfo? = userId?.let { _presence.value[it.lowercase()] }

    fun refresh() {
        wake.trySend(Unit)
    }

    /** One batched request for everything watched. Public for tests. */
    suspend fun refreshOnce() {
        if (!enabled) return
        val ids = synchronized(watched) { watched.toList() }
        if (ids.isEmpty()) return
        val fresh = graph.getPresences(ids).mapNotNull(GraphMapper::toPresence)
        if (fresh.isNotEmpty()) _presence.update { current -> current + fresh.associateBy { it.userId.lowercase() } }
    }

    /** The polling loop; runs until cancelled. */
    suspend fun run() {
        while (true) {
            try {
                refreshOnce()
            } catch (e: CancellationException) {
                throw e
            } catch (e: GraphServiceException) {
                if (e.isForbidden) {
                    logger.warn("Presence.Read.All not granted; presence disabled.")
                    enabled = false
                    return
                }
                logger.debug("Presence refresh failed (${e.statusCode})")
            } catch (e: Exception) {
                if (e is IOException || e is AuthenticationRequiredException) logger.debug("Presence refresh failed (${e.javaClass.simpleName})") else throw e
            }
            withTimeoutOrNull(intervalMillis) { wake.receive() }
        }
    }
}
