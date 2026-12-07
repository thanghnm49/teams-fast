package com.teamsfast.storage

import android.database.sqlite.SQLiteDatabase
import com.teamsfast.core.model.AccountInfo
import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatSummary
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
class CacheDatabaseTest {
    private lateinit var dir: File
    private val key = AesGcmCacheProtector.generateKey()
    private val protector = AesGcmCacheProtector(key)
    private val account = AccountInfo("oid-1.tid-1", "tid-1", "oid-1", "duc@example.invalid")
    private val opened = mutableListOf<CacheDatabase>()

    private fun open(a: AccountInfo = account, p: AesGcmCacheProtector = protector) =
        CacheDatabase.open(AccountCacheFiles.fileFor(dir, a), p).also { opened += it }

    private val t0 = Instant.parse("2026-12-01T10:00:00.123Z")

    private fun chat(id: String, at: Instant? = t0, topic: String? = "Dự án Alpha") = ChatSummary(
        id = id, kind = ChatKind.Group, topic = topic, webUrl = "https://teams.example.invalid/$id",
        members = listOf(ChatMember("u1", "Nguyễn Thị Lan", "lan@example.invalid"), ChatMember(null, "Guest", null)),
        lastMessageId = "m-$id", lastMessageAt = at, lastMessagePreview = "Xin chào cả nhà", lastMessageFromId = "u1",
        lastMessageFromName = "Nguyễn Thị Lan", lastReadAt = t0.minusSeconds(60), isHidden = true, meetingJoinUrl = "https://join.example.invalid/1",
    )

    @Before fun setUp() { dir = File(System.getProperty("java.io.tmpdir"), "tf-cache-${System.nanoTime()}").also { it.mkdirs() } }

    @After fun tearDown() {
        opened.forEach { runCatching { it.close() } }
        dir.deleteRecursively()
    }

    @Test
    fun schema_is_v3_with_all_desktop_tables() {
        val db = open()
        assertEquals(3, db.schemaVersion)
        val raw = SQLiteDatabase.openDatabase(AccountCacheFiles.fileFor(dir, account).path, null, SQLiteDatabase.OPEN_READONLY)
        raw.use {
            assertEquals(3, it.version)
            val tables = it.rawQuery("SELECT name FROM sqlite_master WHERE type='table'", null).use { c -> generateSequence { if (c.moveToNext()) c.getString(0) else null }.toSet() }
            assertTrue(tables.containsAll(listOf("chats", "messages", "kv", "folders", "chat_folders")))
            val cols = it.rawQuery("PRAGMA table_info(folders)", null).use { c -> generateSequence { if (c.moveToNext()) c.getString(1) else null }.toList() }
            assertTrue("rules" in cols)
        }
    }

    @Test
    fun chats_round_trip_and_are_ordered_newest_first() = runTest {
        val db = open()
        db.upsertChats(listOf(chat("old", t0.minusSeconds(3600)), chat("new", t0), chat("none", null)))
        val loaded = db.loadChats()
        assertEquals(listOf("new", "old", "none"), loaded.map { it.id })
        assertEquals(chat("new", t0), loaded[0])
        assertNull(loaded[2].lastMessageAt)
    }

    @Test
    fun upsert_replaces_the_row_and_persists_across_reopen() = runTest {
        open().upsertChats(listOf(chat("a", topic = "one")))
        opened.single().close()
        val db = open()
        db.upsertChats(listOf(chat("a", topic = "two")))
        val loaded = db.loadChats()
        assertEquals(1, loaded.size)
        assertEquals("two", loaded[0].topic)
    }

    @Test
    fun values_are_stored_encrypted_and_never_in_plaintext() = runTest {
        val db = open()
        db.upsertChats(listOf(chat("a")))
        db.setValue("me", "Trần Minh Đức")
        assertEquals("Trần Minh Đức", db.getValue("me"))
        assertNull(db.getValue("missing"))
        db.setValue("me", null)
        assertNull(db.getValue("me"))
        db.setValue("me", "Trần Minh Đức")
        db.close()

        val bytes = listOf("", "-wal").map { File(AccountCacheFiles.fileFor(dir, account).path + it) }.filter { it.exists() }.flatMap { it.readBytes().toList() }.toByteArray()
        val haystack = String(bytes, Charsets.ISO_8859_1)
        for (secret in listOf("Dự án", "Alpha", "Xin chào", "Nguy", "lan@example", "Minh")) {
            assertFalse("plaintext '$secret' found in the database file", haystack.contains(secret))
        }
    }

    @Test
    fun tampered_rows_are_skipped_instead_of_returned() = runTest {
        val db = open()
        db.upsertChats(listOf(chat("good"), chat("bad", t0.minusSeconds(5))))
        db.setValue("k", "v")
        db.close()
        SQLiteDatabase.openDatabase(AccountCacheFiles.fileFor(dir, account).path, null, SQLiteDatabase.OPEN_READWRITE).use { raw ->
            val blob = raw.rawQuery("SELECT payload FROM chats WHERE id='bad'", null).use { it.moveToFirst(); it.getBlob(0) }
            blob[blob.size - 1] = (blob[blob.size - 1].toInt() xor 0xFF).toByte()
            raw.execSQL("UPDATE chats SET payload = ? WHERE id='bad'", arrayOf<Any>(blob))
            val kv = raw.rawQuery("SELECT value FROM kv WHERE key='k'", null).use { it.moveToFirst(); it.getBlob(0) }
            kv[kv.size - 1] = (kv[kv.size - 1].toInt() xor 0xFF).toByte()
            raw.execSQL("UPDATE kv SET value = ? WHERE key='k'", arrayOf<Any>(kv))
        }
        val reopened = open()
        assertEquals(listOf("good"), reopened.loadChats().map { it.id })
        assertNull(reopened.getValue("k"))
    }

    @Test
    fun a_different_key_reads_nothing() = runTest {
        open().upsertChats(listOf(chat("a")))
        opened.single().close()
        val other = open(p = AesGcmCacheProtector(AesGcmCacheProtector.generateKey()))
        assertTrue(other.loadChats().isEmpty())
    }

    @Test
    fun each_account_gets_its_own_file_named_by_hash_and_can_be_wiped() = runTest {
        val other = AccountInfo("oid-2.tid-1", "tid-1", "oid-2", "other@example.invalid")
        open().upsertChats(listOf(chat("mine")))
        open(other).upsertChats(listOf(chat("theirs")))
        val fileA = AccountCacheFiles.fileFor(dir, account)
        val fileB = AccountCacheFiles.fileFor(dir, other)
        assertTrue(fileA.exists() && fileB.exists() && fileA != fileB)
        assertFalse(fileA.name.contains("oid-1"))
        assertEquals(listOf("mine"), open().loadChats().map { it.id })
        assertEquals(listOf("theirs"), open(other).loadChats().map { it.id })
        opened.forEach { it.close() }
        assertTrue(AccountCacheFiles.delete(dir, account))
        assertFalse(fileA.exists())
        assertTrue(fileB.exists())
    }

    @Test
    fun in_memory_cache_works() = runTest {
        val db = CacheDatabase.inMemory(protector)
        db.upsertChats(listOf(chat("a")))
        assertEquals(1, db.loadChats().size)
        db.close()
    }
}
