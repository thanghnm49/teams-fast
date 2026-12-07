package com.teamsfast.core

import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import java.time.Instant

/** Symmetric protection for data written to the local cache (AES-GCM; key wrapped by the platform keystore). */
interface CacheProtector {
    fun protect(plaintext: ByteArray): ByteArray

    /** @throws java.security.GeneralSecurityException when the data was tampered with or the key differs. */
    fun unprotect(protectedData: ByteArray): ByteArray
}

/** What the sync engine needs from the per-account cache. The Android implementation is `CacheDatabase`. */
interface ChatCache {
    suspend fun loadChats(): List<ChatSummary>
    suspend fun upsertChats(chats: Collection<ChatSummary>)
    suspend fun getValue(key: String): String?
    suspend fun setValue(key: String, value: String?)

    // ---------------- Messages (M2) ----------------

    /** Newest-first page of cached messages ending before [before] (exclusive), returned in chronological order. */
    suspend fun loadMessages(chatId: String, limit: Int, before: Instant? = null): List<ChatMessage>

    /** The cached copies of the given messages of one chat, by id (ids that are not cached are absent). */
    suspend fun getMessages(chatId: String, ids: Collection<String>): Map<String, ChatMessage>

    /** Inserts or replaces messages; an older copy (lower lastModified, same state) never overwrites a newer one. */
    suspend fun upsertMessages(messages: Collection<ChatMessage>)

    suspend fun deleteMessage(chatId: String, messageId: String)

    /** Local (pending/failed) messages, used for reconciliation after a restart. */
    suspend fun loadUnconfirmed(): List<ChatMessage>

    /** Keeps only the newest [keep] confirmed messages of a chat (bounded cache). Returns the number removed. */
    suspend fun pruneMessages(chatId: String, keep: Int): Int

    suspend fun getSyncState(chatId: String): ChatSyncState
    suspend fun setSyncState(chatId: String, state: ChatSyncState)
}
