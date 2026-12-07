package com.teamsfast.app

import com.teamsfast.core.ChatCache
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import com.teamsfast.core.model.MessageState
import java.time.Instant

/** A plain in-memory [ChatCache] for view model tests. */
class InMemoryCache : ChatCache {
    private val rows = LinkedHashMap<String, ChatSummary>()
    private val kv = HashMap<String, String>()
    private val messages = HashMap<String, MutableMap<String, ChatMessage>>()
    private val syncStates = HashMap<String, ChatSyncState>()

    override suspend fun loadChats(): List<ChatSummary> = rows.values.toList()
    override suspend fun upsertChats(chats: Collection<ChatSummary>) { chats.forEach { rows[it.id] = it } }
    override suspend fun getValue(key: String) = kv[key]
    override suspend fun setValue(key: String, value: String?) { if (value == null) kv.remove(key) else kv[key] = value }

    private fun chat(id: String) = messages.getOrPut(id) { LinkedHashMap() }

    override suspend fun loadMessages(chatId: String, limit: Int, before: Instant?): List<ChatMessage> =
        chat(chatId).values.filter { before == null || it.createdAt < before }.sortedByDescending { it.createdAt }.take(limit).reversed()

    override suspend fun getMessages(chatId: String, ids: Collection<String>): Map<String, ChatMessage> = chat(chatId).filterKeys { it in ids }

    override suspend fun upsertMessages(messages: Collection<ChatMessage>) {
        for (m in messages) {
            val old = chat(m.chatId)[m.id]
            if (old == null || m.lastModifiedAt >= old.lastModifiedAt || m.state != old.state) chat(m.chatId)[m.id] = m
        }
    }

    override suspend fun deleteMessage(chatId: String, messageId: String) { chat(chatId).remove(messageId) }

    override suspend fun loadUnconfirmed(): List<ChatMessage> =
        messages.values.flatMap { it.values }.filter { it.state != MessageState.Sent }.sortedBy { it.createdAt }

    override suspend fun pruneMessages(chatId: String, keep: Int): Int {
        val drop = chat(chatId).values.filter { it.state == MessageState.Sent }.sortedByDescending { it.createdAt }.drop(keep)
        drop.forEach { chat(chatId).remove(it.id) }
        return drop.size
    }

    override suspend fun getSyncState(chatId: String) = syncStates[chatId] ?: ChatSyncState(null, true, null)
    override suspend fun setSyncState(chatId: String, state: ChatSyncState) { syncStates[chatId] = state }
}
