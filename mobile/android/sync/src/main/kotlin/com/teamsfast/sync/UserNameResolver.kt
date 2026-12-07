package com.teamsfast.sync

import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.model.PeopleDirectory
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphLogger
import com.teamsfast.graph.GraphServiceException
import java.io.IOException
import kotlinx.coroutines.CancellationException

/**
 * Looks up display names for user ids that no chat or message told us about (the people who reacted to a message: Graph sends them
 * without a name). One request per id, remembered for the session, including misses; User.ReadBasic.All. A 403/404 or a failed request
 * leaves the id as "Unknown user". Port of the desktop `UserNameResolver`.
 */
class UserNameResolver(private val graph: GraphApi, private val logger: GraphLogger = GraphLogger.None) {
    private val attempted = HashSet<String>()

    /** Fetches the names of ids not looked up before and adds them to [directory]. Returns true when it learned a name. */
    suspend fun resolve(userIds: Collection<String>, directory: PeopleDirectory): Boolean {
        val todo = synchronized(attempted) {
            userIds.filter { it.isNotBlank() && directory.getName(it) == null }
                .distinctBy { it.lowercase() }
                .filter { attempted.add(it.lowercase()) }
                .take(MAX_LOOKUPS_PER_CALL)
        }
        var learned = false
        for (id in todo) {
            try {
                graph.getUserDisplayName(id)?.let { learned = directory.add(id, it) || learned }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (e is GraphServiceException || e is IOException || e is AuthenticationRequiredException) {
                    logger.debug("User name lookup failed (${e.javaClass.simpleName})")
                } else {
                    throw e
                }
            }
        }
        return learned
    }

    companion object {
        const val MAX_LOOKUPS_PER_CALL = 20
    }
}
