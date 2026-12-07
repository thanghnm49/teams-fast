package com.teamsfast.storage

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import com.teamsfast.core.CacheProtector
import com.teamsfast.core.ChatCache
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageMention
import com.teamsfast.core.model.MessageReaction
import com.teamsfast.core.model.MessageState
import java.io.Closeable
import java.io.File
import java.time.Instant
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

@Serializable
internal class ChatMemberPayload(val userId: String? = null, val displayName: String = "", val email: String? = null)

/** The encrypted JSON stored in `chats.payload`. Times are epoch milliseconds. */
@Serializable
internal class ChatPayload(
    val id: String,
    val kind: String = ChatKind.Unknown.name,
    val topic: String? = null,
    val webUrl: String? = null,
    val members: List<ChatMemberPayload> = emptyList(),
    val lastMessageId: String? = null,
    val lastMessageAt: Long? = null,
    val lastMessagePreview: String? = null,
    val lastMessageFromId: String? = null,
    val lastMessageFromName: String? = null,
    val lastReadAt: Long? = null,
    val isHidden: Boolean = false,
    val meetingJoinUrl: String? = null,
) {
    fun toModel() = ChatSummary(
        id = id,
        kind = runCatching { ChatKind.valueOf(kind) }.getOrDefault(ChatKind.Unknown),
        topic = topic,
        webUrl = webUrl,
        members = members.map { ChatMember(it.userId, it.displayName, it.email) },
        lastMessageId = lastMessageId,
        lastMessageAt = lastMessageAt?.let(Instant::ofEpochMilli),
        lastMessagePreview = lastMessagePreview,
        lastMessageFromId = lastMessageFromId,
        lastMessageFromName = lastMessageFromName,
        lastReadAt = lastReadAt?.let(Instant::ofEpochMilli),
        isHidden = isHidden,
        meetingJoinUrl = meetingJoinUrl,
    )

    companion object {
        fun of(c: ChatSummary) = ChatPayload(
            id = c.id,
            kind = c.kind.name,
            topic = c.topic,
            webUrl = c.webUrl,
            members = c.members.map { ChatMemberPayload(it.userId, it.displayName, it.email) },
            lastMessageId = c.lastMessageId,
            lastMessageAt = c.lastMessageAt?.toEpochMilli(),
            lastMessagePreview = c.lastMessagePreview,
            lastMessageFromId = c.lastMessageFromId,
            lastMessageFromName = c.lastMessageFromName,
            lastReadAt = c.lastReadAt?.toEpochMilli(),
            isHidden = c.isHidden,
            meetingJoinUrl = c.meetingJoinUrl,
        )
    }
}

@Serializable
internal class ReactionPayload(
    val type: String,
    val userId: String? = null,
    val name: String? = null,
    val at: Long? = null,
    val reactionName: String? = null,
    val contentUrl: String? = null,
)

@Serializable
internal class MentionPayload(val id: Int, val text: String, val userId: String? = null)

@Serializable
internal class AttachmentPayload(
    val id: String? = null,
    val contentType: String? = null,
    val contentUrl: String? = null,
    val name: String? = null,
    val content: String? = null,
    val thumbnailUrl: String? = null,
)

/** The encrypted JSON stored in `messages.payload`. Times are epoch milliseconds. */
@Serializable
internal class MessagePayload(
    val id: String,
    val chatId: String,
    val clientId: String? = null,
    val kind: String = MessageKind.Message.name,
    val state: String = MessageState.Sent.name,
    val replyToId: String? = null,
    val fromUserId: String? = null,
    val fromDisplayName: String? = null,
    val createdAt: Long,
    val lastModifiedAt: Long,
    val lastEditedAt: Long? = null,
    val deletedAt: Long? = null,
    val bodyContentType: String = "html",
    val bodyContent: String = "",
    val reactions: List<ReactionPayload> = emptyList(),
    val mentions: List<MentionPayload> = emptyList(),
    val attachments: List<AttachmentPayload> = emptyList(),
    val errorMessage: String? = null,
) {
    fun toModel() = ChatMessage(
        id = id,
        chatId = chatId,
        clientId = clientId,
        kind = runCatching { MessageKind.valueOf(kind) }.getOrDefault(MessageKind.Unknown),
        state = runCatching { MessageState.valueOf(state) }.getOrDefault(MessageState.Sent),
        replyToId = replyToId,
        fromUserId = fromUserId,
        fromDisplayName = fromDisplayName,
        createdAt = Instant.ofEpochMilli(createdAt),
        lastModifiedAt = Instant.ofEpochMilli(lastModifiedAt),
        lastEditedAt = lastEditedAt?.let(Instant::ofEpochMilli),
        deletedAt = deletedAt?.let(Instant::ofEpochMilli),
        bodyContentType = bodyContentType,
        bodyContent = bodyContent,
        reactions = reactions.map { MessageReaction(it.type, it.userId, it.name, it.at?.let(Instant::ofEpochMilli), it.reactionName, it.contentUrl) },
        mentions = mentions.map { MessageMention(it.id, it.text, it.userId) },
        attachments = attachments.map { MessageAttachment(it.id, it.contentType, it.contentUrl, it.name, it.content, it.thumbnailUrl) },
        errorMessage = errorMessage,
    )

    companion object {
        fun of(m: ChatMessage) = MessagePayload(
            id = m.id,
            chatId = m.chatId,
            clientId = m.clientId,
            kind = m.kind.name,
            state = m.state.name,
            replyToId = m.replyToId,
            fromUserId = m.fromUserId,
            fromDisplayName = m.fromDisplayName,
            createdAt = m.createdAt.toEpochMilli(),
            lastModifiedAt = m.lastModifiedAt.toEpochMilli(),
            lastEditedAt = m.lastEditedAt?.toEpochMilli(),
            deletedAt = m.deletedAt?.toEpochMilli(),
            bodyContentType = m.bodyContentType,
            bodyContent = m.bodyContent,
            reactions = m.reactions.map { ReactionPayload(it.reactionType, it.userId, it.displayName, it.createdAt?.toEpochMilli(), it.reactionName, it.contentUrl) },
            mentions = m.mentions.map { MentionPayload(it.id, it.text, it.userId) },
            attachments = m.attachments.map { AttachmentPayload(it.id, it.contentType, it.contentUrl, it.name, it.content, it.thumbnailUrl) },
            errorMessage = m.errorMessage,
        )
    }
}

/**
 * Per-account local cache: one SQLite file per account. Message bodies, previews, titles and member lists live only in AES-GCM
 * encrypted `payload` blobs ([CacheProtector]); only ids and timestamps needed for ordering are stored in clear. The schema mirrors the
 * desktop `CacheDatabase` (v3: chats, messages, kv, folders, chat_folders, folders.rules).
 *
 * Plain framework SQLite (no Room/KSP): the cache is a handful of tables with opaque blobs, so an ORM would only add a code generator
 * that has to track AGP 9's built-in Kotlin, while the migrations stay a literal copy of the desktop ones.
 */
class CacheDatabase private constructor(
    private val db: SQLiteDatabase,
    private val protector: CacheProtector,
) : ChatCache, Closeable {

    val schemaVersion: Int get() = MIGRATIONS.size

    private fun migrate() {
        db.enableWriteAheadLogging()
        val current = db.version
        for (v in current until MIGRATIONS.size) {
            db.beginTransaction()
            try {
                MIGRATIONS[v].forEach(db::execSQL)
                db.version = v + 1
                db.setTransactionSuccessful()
            } finally {
                db.endTransaction()
            }
        }
    }

    // ---------------- Chats ----------------

    override suspend fun loadChats(): List<ChatSummary> = withContext(Dispatchers.IO) {
        val list = ArrayList<ChatSummary>()
        db.rawQuery("SELECT payload FROM chats ORDER BY last_message_at DESC", null).use { c ->
            while (c.moveToNext()) {
                decode(c.getBlob(0))?.let(list::add)
            }
        }
        list
    }

    override suspend fun upsertChats(chats: Collection<ChatSummary>) {
        if (chats.isEmpty()) return
        withContext(Dispatchers.IO) {
            db.beginTransaction()
            try {
                val stmt = db.compileStatement(
                    "INSERT INTO chats (id, last_message_at, payload) VALUES (?, ?, ?) " +
                        "ON CONFLICT(id) DO UPDATE SET last_message_at = excluded.last_message_at, payload = excluded.payload",
                )
                for (c in chats) {
                    stmt.clearBindings()
                    stmt.bindString(1, c.id)
                    c.lastMessageAt?.let { stmt.bindLong(2, it.toEpochMilli()) } ?: stmt.bindNull(2)
                    stmt.bindBlob(3, encode(c))
                    stmt.executeInsert()
                }
                db.setTransactionSuccessful()
            } finally {
                db.endTransaction()
            }
        }
    }

    // ---------------- Key/value (encrypted) ----------------

    override suspend fun getValue(key: String): String? = withContext(Dispatchers.IO) {
        db.rawQuery("SELECT value FROM kv WHERE key = ?", arrayOf(key)).use { c ->
            if (!c.moveToFirst() || c.isNull(0)) return@use null
            runCatching { protector.unprotect(c.getBlob(0)).toString(Charsets.UTF_8) }.getOrNull()
        }
    }

    override suspend fun setValue(key: String, value: String?) {
        withContext(Dispatchers.IO) {
            val values = ContentValues().apply {
                put("key", key)
                if (value == null) putNull("value") else put("value", protector.protect(value.toByteArray(Charsets.UTF_8)))
            }
            db.insertWithOnConflict("kv", null, values, SQLiteDatabase.CONFLICT_REPLACE)
        }
    }

    // ---------------- Messages ----------------

    override suspend fun loadMessages(chatId: String, limit: Int, before: Instant?): List<ChatMessage> = withContext(Dispatchers.IO) {
        val list = ArrayList<ChatMessage>()
        val sql = if (before == null) {
            "SELECT payload FROM messages WHERE chat_id = ? ORDER BY created_at DESC LIMIT ?"
        } else {
            "SELECT payload FROM messages WHERE chat_id = ? AND created_at < ? ORDER BY created_at DESC LIMIT ?"
        }
        val args = if (before == null) arrayOf(chatId, limit.toString()) else arrayOf(chatId, before.toEpochMilli().toString(), limit.toString())
        db.rawQuery(sql, args).use { c ->
            while (c.moveToNext()) decodeMessage(c.getBlob(0))?.let(list::add)
        }
        list.reverse()
        list
    }

    override suspend fun getMessages(chatId: String, ids: Collection<String>): Map<String, ChatMessage> = withContext(Dispatchers.IO) {
        val result = HashMap<String, ChatMessage>()
        for (batch in ids.distinct().chunked(400)) {
            val placeholders = batch.joinToString(",") { "?" }
            db.rawQuery("SELECT payload FROM messages WHERE chat_id = ? AND id IN ($placeholders)", arrayOf(chatId) + batch.toTypedArray()).use { c ->
                while (c.moveToNext()) decodeMessage(c.getBlob(0))?.let { result[it.id] = it }
            }
        }
        result
    }

    override suspend fun upsertMessages(messages: Collection<ChatMessage>) {
        if (messages.isEmpty()) return
        withContext(Dispatchers.IO) {
            db.beginTransaction()
            try {
                val stmt = db.compileStatement(
                    "INSERT INTO messages (chat_id, id, client_id, created_at, modified_at, state, payload) VALUES (?, ?, ?, ?, ?, ?, ?) " +
                        "ON CONFLICT(chat_id, id) DO UPDATE SET client_id = excluded.client_id, created_at = excluded.created_at, " +
                        "modified_at = excluded.modified_at, state = excluded.state, payload = excluded.payload " +
                        "WHERE excluded.modified_at >= messages.modified_at OR excluded.state <> messages.state",
                )
                for (m in messages) {
                    stmt.clearBindings()
                    stmt.bindString(1, m.chatId)
                    stmt.bindString(2, m.id)
                    m.clientId?.let { stmt.bindString(3, it) } ?: stmt.bindNull(3)
                    stmt.bindLong(4, m.createdAt.toEpochMilli())
                    stmt.bindLong(5, m.lastModifiedAt.toEpochMilli())
                    stmt.bindLong(6, m.state.ordinal.toLong())
                    stmt.bindBlob(7, encodeMessage(m))
                    stmt.executeInsert()
                }
                db.setTransactionSuccessful()
            } finally {
                db.endTransaction()
            }
        }
    }

    override suspend fun deleteMessage(chatId: String, messageId: String) {
        withContext(Dispatchers.IO) { db.delete("messages", "chat_id = ? AND id = ?", arrayOf(chatId, messageId)) }
    }

    override suspend fun loadUnconfirmed(): List<ChatMessage> = withContext(Dispatchers.IO) {
        val list = ArrayList<ChatMessage>()
        db.rawQuery("SELECT payload FROM messages WHERE state <> 0 ORDER BY created_at", null).use { c ->
            while (c.moveToNext()) decodeMessage(c.getBlob(0))?.let(list::add)
        }
        list
    }

    override suspend fun pruneMessages(chatId: String, keep: Int): Int = withContext(Dispatchers.IO) {
        val removed = db.delete(
            "messages",
            "chat_id = ? AND state = 0 AND id NOT IN (SELECT id FROM messages WHERE chat_id = ? ORDER BY created_at DESC LIMIT ?)",
            arrayOf(chatId, chatId, keep.toString()),
        )
        if (removed > 0) {
            db.execSQL(
                "UPDATE chats SET has_more = 1, oldest_loaded = (SELECT MIN(created_at) FROM messages WHERE chat_id = ?) WHERE id = ?",
                arrayOf(chatId, chatId),
            )
        }
        removed
    }

    fun countMessages(chatId: String): Int =
        db.rawQuery("SELECT COUNT(*) FROM messages WHERE chat_id = ?", arrayOf(chatId)).use { if (it.moveToFirst()) it.getInt(0) else 0 }

    override suspend fun getSyncState(chatId: String): ChatSyncState = withContext(Dispatchers.IO) {
        db.rawQuery("SELECT sync_cursor, has_more, oldest_loaded FROM chats WHERE id = ?", arrayOf(chatId)).use { c ->
            if (!c.moveToFirst()) {
                ChatSyncState(null, true, null)
            } else {
                ChatSyncState(
                    if (c.isNull(0)) null else Instant.ofEpochMilli(c.getLong(0)),
                    c.getInt(1) != 0,
                    if (c.isNull(2)) null else Instant.ofEpochMilli(c.getLong(2)),
                )
            }
        }
    }

    override suspend fun setSyncState(chatId: String, state: ChatSyncState) {
        withContext(Dispatchers.IO) {
            val values = ContentValues().apply {
                state.cursor?.let { put("sync_cursor", it.toEpochMilli()) } ?: putNull("sync_cursor")
                put("has_more", if (state.hasMoreHistory) 1 else 0)
                state.oldestLoaded?.let { put("oldest_loaded", it.toEpochMilli()) } ?: putNull("oldest_loaded")
            }
            db.update("chats", values, "id = ?", arrayOf(chatId))
        }
    }

    private fun encodeMessage(m: ChatMessage): ByteArray =
        protector.protect(json.encodeToString(MessagePayload.serializer(), MessagePayload.of(m)).toByteArray(Charsets.UTF_8))

    private fun decodeMessage(blob: ByteArray): ChatMessage? = try {
        json.decodeFromString(MessagePayload.serializer(), protector.unprotect(blob).toString(Charsets.UTF_8)).toModel()
    } catch (_: java.security.GeneralSecurityException) {
        null
    } catch (_: kotlinx.serialization.SerializationException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    }

    // ---------------- Encoding ----------------

    private fun encode(chat: ChatSummary): ByteArray =
        protector.protect(json.encodeToString(ChatPayload.serializer(), ChatPayload.of(chat)).toByteArray(Charsets.UTF_8))

    /** Rows that fail authentication (tampering, key reset) or parsing count as a cache miss. */
    private fun decode(blob: ByteArray): ChatSummary? = try {
        json.decodeFromString(ChatPayload.serializer(), protector.unprotect(blob).toString(Charsets.UTF_8)).toModel()
    } catch (_: java.security.GeneralSecurityException) {
        null
    } catch (_: kotlinx.serialization.SerializationException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    }

    override fun close() {
        db.close()
    }

    companion object {
        private val json = Json { ignoreUnknownKeys = true }

        private val MIGRATIONS: List<List<String>> = listOf(
            // v1
            listOf(
                """CREATE TABLE IF NOT EXISTS chats (
                    id TEXT PRIMARY KEY,
                    last_message_at INTEGER,
                    favorite INTEGER NOT NULL DEFAULT 0,
                    sync_cursor INTEGER,
                    oldest_loaded INTEGER,
                    has_more INTEGER NOT NULL DEFAULT 1,
                    payload BLOB NOT NULL
                )""",
                "CREATE INDEX IF NOT EXISTS ix_chats_last ON chats(last_message_at DESC)",
                """CREATE TABLE IF NOT EXISTS messages (
                    chat_id TEXT NOT NULL,
                    id TEXT NOT NULL,
                    client_id TEXT,
                    created_at INTEGER NOT NULL,
                    modified_at INTEGER NOT NULL,
                    state INTEGER NOT NULL DEFAULT 0,
                    payload BLOB NOT NULL,
                    PRIMARY KEY (chat_id, id)
                ) WITHOUT ROWID""",
                "CREATE INDEX IF NOT EXISTS ix_messages_chat_created ON messages(chat_id, created_at DESC)",
                "CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value BLOB)",
            ),
            // v2: chat folders (TeamsFast-local). Names are encrypted in `payload`; the built-in Favorites folder has none.
            listOf(
                """CREATE TABLE IF NOT EXISTS folders (
                    id TEXT PRIMARY KEY,
                    sort_order INTEGER NOT NULL,
                    collapsed INTEGER NOT NULL DEFAULT 0,
                    payload BLOB
                )""",
                """CREATE TABLE IF NOT EXISTS chat_folders (
                    chat_id TEXT PRIMARY KEY,
                    folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE CASCADE
                ) WITHOUT ROWID""",
                "CREATE INDEX IF NOT EXISTS ix_chat_folders_folder ON chat_folders(folder_id)",
                "INSERT OR IGNORE INTO folders (id, sort_order, collapsed, payload) VALUES ('favorites', 0, 0, NULL)",
            ),
            // v3: folder auto-assign rules (AES-GCM encrypted JSON).
            listOf("ALTER TABLE folders ADD COLUMN rules BLOB"),
        )

        /** Opens (creating and migrating if needed) the cache at [file]. */
        fun open(file: File, protector: CacheProtector): CacheDatabase {
            file.parentFile?.mkdirs()
            return CacheDatabase(SQLiteDatabase.openOrCreateDatabase(file, null), protector).also { it.migrate() }
        }

        /** A throw-away in-memory cache (offline caching disabled by policy, and tests). */
        fun inMemory(protector: CacheProtector): CacheDatabase =
            CacheDatabase(SQLiteDatabase.create(null), protector).also { it.migrate() }
    }
}
