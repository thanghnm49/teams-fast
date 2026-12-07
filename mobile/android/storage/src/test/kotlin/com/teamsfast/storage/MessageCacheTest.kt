package com.teamsfast.storage

import android.database.sqlite.SQLiteDatabase
import com.teamsfast.core.model.AccountInfo
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.ChatSyncState
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.model.MessageMention
import com.teamsfast.core.model.MessageReaction
import com.teamsfast.core.model.MessageState
import java.io.File
import java.time.Instant
import kotlinx.coroutines.test.runTest
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class MessageCacheTest {
    private lateinit var dir: File
    private val protector = AesGcmCacheProtector(AesGcmCacheProtector.generateKey())
    private val account = AccountInfo("oid-1.tid-1", "tid-1", "oid-1", "duc@example.invalid")
    private val opened = mutableListOf<CacheDatabase>()
    private val t0 = Instant.parse("2026-12-01T10:00:00Z")
    private val chat = "19:abc@thread.v2"

    private fun open() = CacheDatabase.open(AccountCacheFiles.fileFor(dir, account), protector).also { opened += it }

    private fun msg(n: Int, text: String = "Xin chào $n", modified: Instant = t0.plusSeconds(n * 60L), state: MessageState = MessageState.Sent) = ChatMessage(
        id = "m$n", chatId = chat, createdAt = t0.plusSeconds(n * 60L), lastModifiedAt = modified, bodyContent = "<p>$text</p>",
        fromUserId = "u1", fromDisplayName = "Nguyễn Thị Lan", state = state,
    )

    @Before fun setUp() { dir = File(System.getProperty("java.io.tmpdir"), "tf-msg-${System.nanoTime()}").also { it.mkdirs() } }

    @After fun tearDown() {
        opened.forEach { runCatching { it.close() } }
        dir.deleteRecursively()
    }

    @Test
    fun round_trips_every_field() = runTest {
        val db = open()
        val full = msg(1).copy(
            clientId = "c1", replyToId = "r", lastEditedAt = t0.plusSeconds(500), deletedAt = null, errorMessage = "oops",
            reactions = listOf(MessageReaction("👍", "u2", "Minh", t0, null, null), MessageReaction("custom", "u3", null, null, "parrot", "https://x/p.png")),
            mentions = listOf(MessageMention(0, "Hùng", "u-hung")),
            attachments = listOf(MessageAttachment("a", "reference", "https://x/f", "báo cáo.docx", null, null)),
        )
        db.upsertMessages(listOf(full))
        assertEquals(listOf(full), db.loadMessages(chat, 10))
    }

    @Test
    fun bodies_are_only_stored_encrypted() = runTest {
        val db = open()
        db.upsertMessages(listOf(msg(1, "bí mật tuyệt đối")))
        db.close()
        SQLiteDatabase.openDatabase(AccountCacheFiles.fileFor(dir, account).path, null, SQLiteDatabase.OPEN_READONLY).use { raw ->
            raw.rawQuery("SELECT payload FROM messages", null).use { c ->
                assertTrue(c.moveToFirst())
                val text = String(c.getBlob(0), Charsets.ISO_8859_1)
                assertFalse(text.contains("bí mật"))
                assertFalse(text.contains("Lan"))
            }
        }
    }

    @Test
    fun pages_newest_first_but_returns_chronological_order() = runTest {
        val db = open()
        db.upsertMessages((1..10).map { msg(it) })
        assertEquals((8..10).map { "m$it" }, db.loadMessages(chat, 3).map { it.id })
        assertEquals((5..7).map { "m$it" }, db.loadMessages(chat, 3, before = t0.plusSeconds(8 * 60L)).map { it.id })
        assertTrue(db.loadMessages("other", 5).isEmpty())
    }

    @Test
    fun an_older_copy_never_overwrites_a_newer_one_but_a_state_change_does() = runTest {
        val db = open()
        db.upsertMessages(listOf(msg(1, "edited", modified = t0.plusSeconds(1000))))
        db.upsertMessages(listOf(msg(1, "stale", modified = t0.plusSeconds(10))))
        assertEquals("<p>edited</p>", db.loadMessages(chat, 5).single().bodyContent)
        db.upsertMessages(listOf(msg(1, "failed", modified = t0.plusSeconds(10), state = MessageState.Failed)))
        assertEquals(MessageState.Failed, db.loadMessages(chat, 5).single().state)
    }

    @Test
    fun get_delete_and_unconfirmed() = runTest {
        val db = open()
        db.upsertMessages(listOf(msg(1), msg(2, state = MessageState.Pending), msg(3, state = MessageState.Failed)))
        assertEquals(setOf("m1", "m3"), db.getMessages(chat, listOf("m1", "m3", "nope")).keys)
        assertEquals(listOf("m2", "m3"), db.loadUnconfirmed().map { it.id })
        db.deleteMessage(chat, "m2")
        assertEquals(listOf("m1", "m3"), db.loadMessages(chat, 10).map { it.id })
        assertTrue(db.getMessages(chat, emptyList()).isEmpty())
    }

    @Test
    fun prune_keeps_the_newest_confirmed_messages_and_all_local_ones() = runTest {
        val db = open()
        db.upsertChats(listOf(ChatSummary(chat, ChatKind.Group)))
        db.upsertMessages((1..10).map { msg(it) } + msg(0, state = MessageState.Failed))
        db.setSyncState(chat, ChatSyncState(t0, hasMoreHistory = false, oldestLoaded = t0))
        assertEquals(6, db.pruneMessages(chat, 4))
        assertEquals(setOf("m0", "m7", "m8", "m9", "m10"), db.loadMessages(chat, 50).map { it.id }.toSet())
        assertTrue(db.getSyncState(chat).hasMoreHistory)
        assertEquals(0, db.pruneMessages(chat, 50))
    }

    @Test
    fun sync_state_defaults_and_round_trip() = runTest {
        val db = open()
        assertEquals(ChatSyncState(null, true, null), db.getSyncState(chat))
        db.upsertChats(listOf(ChatSummary(chat, ChatKind.Group)))
        val state = ChatSyncState(t0, false, t0.minusSeconds(60))
        db.setSyncState(chat, state)
        assertEquals(state, db.getSyncState(chat))
        db.setSyncState(chat, ChatSyncState(null, true, null))
        assertNull(db.getSyncState(chat).cursor)
    }

    @Test
    fun a_tampered_or_rekeyed_row_is_a_cache_miss() = runTest {
        val db = open()
        db.upsertMessages(listOf(msg(1)))
        db.close()
        val other = CacheDatabase.open(AccountCacheFiles.fileFor(dir, account), AesGcmCacheProtector(AesGcmCacheProtector.generateKey())).also { opened += it }
        assertTrue(other.loadMessages(chat, 5).isEmpty())
    }
}
