package com.teamsfast.core.model

/**
 * Maps user ids to display names for one conversation. Graph returns reaction authors without a display name, so names come from
 * the chat members, the senders of loaded messages and, as a last resort, a directory lookup. Ids compare case-insensitively.
 * Safe to use from several threads.
 */
class PeopleDirectory {
    private val names = HashMap<String, String>()

    val count: Int get() = synchronized(names) { names.size }

    /** Records a name. Blank ids or names are ignored; an existing name is only replaced when [overwrite] is set. Returns true when it changed. */
    fun add(userId: String?, displayName: String?, overwrite: Boolean = false): Boolean {
        if (userId.isNullOrBlank() || displayName.isNullOrBlank()) return false
        val name = displayName.trim()
        val key = userId.lowercase()
        synchronized(names) {
            val current = names[key]
            if (current != null && (!overwrite || current == name)) return false
            names[key] = name
            return true
        }
    }

    /** Records every member that has an id and a name. Returns true when something new was learned. */
    fun addRange(members: Iterable<ChatMember>): Boolean {
        var changed = false
        for (m in members) changed = add(m.userId, m.displayName) or changed
        return changed
    }

    fun getName(userId: String?): String? {
        if (userId.isNullOrBlank()) return null
        return synchronized(names) { names[userId.lowercase()] }
    }
}
