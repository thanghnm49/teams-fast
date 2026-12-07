package com.teamsfast.core.model

import java.time.Instant

/** One reaction chip under a message: everyone who used the same emoji (or the same custom reaction). */
data class ReactionChip(
    val key: String,
    val emoji: String,
    /** The value to send to Graph when the chip is toggled (empty for custom reactions, which cannot be toggled). */
    val reactionType: String,
    val count: Int,
    val isMine: Boolean,
    val isCustom: Boolean,
    val contentUrl: String?,
    val names: List<String>,
) {
    /** One line per person, each starting with the emoji. */
    val tooltip: String get() = names.joinToString("\n") { "$emoji $it" }

    /** What a screen reader says for the chip. */
    val accessibleName: String get() = "$emoji $count, reacted by ${names.joinToString(", ")}"
}

/** Comparing and toggling reactions. Graph returns the same emoji with and without the U+FE0F variation selector. */
object ReactionKeys {
    const val CUSTOM_TYPE = "custom"
    const val ME_LABEL = "You"
    const val UNKNOWN_USER_LABEL = "Unknown user"

    /** The reaction without variation selectors, so "❤️" and "❤" are one reaction. */
    fun normalize(reaction: String?): String =
        if (reaction.isNullOrEmpty()) "" else reaction.replace("️", "").replace("︎", "").trim()

    fun same(a: String?, b: String?): Boolean = normalize(a) == normalize(b)

    fun isCustom(r: MessageReaction): Boolean = r.reactionType.equals(CUSTOM_TYPE, ignoreCase = true) || !r.contentUrl.isNullOrEmpty()

    /** The key reactions are grouped by: the normalized emoji, or the custom reaction's name (or url). */
    fun groupKey(r: MessageReaction): String =
        if (isCustom(r)) "$CUSTOM_TYPE:${r.reactionName ?: r.contentUrl ?: ""}" else normalize(r.reactionType)

    fun isSameUser(a: String?, b: String?): Boolean = !a.isNullOrEmpty() && a.equals(b, ignoreCase = true)

    fun isMine(reactions: Iterable<MessageReaction>, reaction: String, myUserId: String?): Boolean =
        reactions.any { !isCustom(it) && same(it.reactionType, reaction) && isSameUser(it.userId, myUserId) }

    class Toggled(val reactions: List<MessageReaction>, val nowMine: Boolean)

    /**
     * The reaction list after the user toggled [reaction]: their reaction is removed when present, else added.
     * Never leaves two of the same reaction for one user (a double tap would otherwise show "You, You").
     */
    fun toggle(reactions: List<MessageReaction>, reaction: String, myUserId: String, myName: String?, now: Instant): Toggled {
        val without = reactions.filter { isCustom(it) || !same(it.reactionType, reaction) || !isSameUser(it.userId, myUserId) }.toMutableList()
        val nowMine = without.size == reactions.size
        if (nowMine) without += MessageReaction(reaction, myUserId, myName, now)
        return Toggled(without, nowMine)
    }
}

/** Builds the chips of a message from its reactions and the people known so far. */
object ReactionSummary {
    fun build(reactions: List<MessageReaction>, myUserId: String?, people: PeopleDirectory?): List<ReactionChip> {
        if (reactions.isEmpty()) return emptyList()

        val groups = LinkedHashMap<String, MutableList<MessageReaction>>()
        for (r in reactions) groups.getOrPut(ReactionKeys.groupKey(r)) { ArrayList() } += r

        val chips = ArrayList<ReactionChip>()
        for ((key, group) in groups) {
            // One reaction per person: a repeated (user, emoji) pair is a duplicate, not a second vote.
            val seen = HashSet<String>()
            val distinct = ArrayList<MessageReaction>()
            var anonymous = 0
            for (r in group) {
                val id = r.userId
                val unique = if (!id.isNullOrEmpty()) "u:" + id.uppercase() else "n:" + anonymous++
                if (seen.add(unique)) distinct += r
            }
            val first = distinct[0]
            val custom = ReactionKeys.isCustom(first)
            chips += ReactionChip(
                key = key,
                emoji = if (custom) first.reactionName ?: "Custom reaction" else first.reactionType,
                reactionType = if (custom) "" else first.reactionType,
                count = distinct.size,
                isMine = distinct.any { ReactionKeys.isSameUser(it.userId, myUserId) },
                isCustom = custom,
                contentUrl = first.contentUrl,
                names = distinct.map { nameOf(it, myUserId, people) },
            )
        }
        return chips
    }

    /** The name shown for one reaction: "You", the directory's name, the name Graph sent, else "Unknown user". */
    fun nameOf(r: MessageReaction, myUserId: String?, people: PeopleDirectory?): String {
        if (ReactionKeys.isSameUser(r.userId, myUserId)) return ReactionKeys.ME_LABEL
        people?.getName(r.userId)?.let { return it }
        return if (r.displayName.isNullOrBlank()) ReactionKeys.UNKNOWN_USER_LABEL else r.displayName.trim()
    }

    /** User ids of reactions that have no name anywhere yet (candidates for a directory lookup). Never includes the signed-in user. */
    fun unresolvedUserIds(reactions: Iterable<MessageReaction>, myUserId: String?, people: PeopleDirectory?): List<String> {
        val seen = HashSet<String>()
        val result = ArrayList<String>()
        for (r in reactions) {
            val id = r.userId
            if (id.isNullOrEmpty() || !r.displayName.isNullOrBlank() || ReactionKeys.isSameUser(id, myUserId)) continue
            if (people != null && people.getName(id) != null) continue
            if (seen.add(id.lowercase())) result += id
        }
        return result
    }
}
