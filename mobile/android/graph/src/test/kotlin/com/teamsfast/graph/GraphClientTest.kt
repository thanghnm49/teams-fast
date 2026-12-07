package com.teamsfast.graph

import com.teamsfast.core.model.ChatKind
import java.time.Instant
import kotlinx.coroutines.test.runTest
import okio.Buffer
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test

class GraphClientTest {
    private lateinit var server: MockWebServer

    @Before fun setUp() { server = MockWebServer().also { it.start() } }
    @After fun tearDown() { server.shutdown() }

    @Test
    fun get_me_uses_select_and_maps_the_profile() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("""{"id":"u1","displayName":"Lê Hoàng Phúc","mail":"p@example.invalid","jobTitle":"Dev","@odata.context":"x"}"""))
        val p = GraphMapper.toProfile(env.client.getMe())
        assertEquals("Lê Hoàng Phúc", p.displayName)
        assertEquals("/v1.0/me?\$select=id,displayName,mail,userPrincipalName,jobTitle", server.takeRequest().path)
    }

    @Test
    fun list_chats_uses_the_desktop_expand_orderby_and_top() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("""{"value":[$CHAT_JSON]}"""))
        val page = env.client.listChats(null, 500)
        assertEquals(
            "/v1.0/me/chats?\$expand=members,lastMessagePreview&\$orderby=lastMessagePreview/createdDateTime%20desc&\$top=50",
            server.takeRequest().path,
        )
        assertEquals(1, page.items.size)
        assertNull(page.nextLink)
        val chat = GraphMapper.toChat(page.items[0])
        assertEquals(ChatKind.Group, chat.kind)
        assertEquals("Dự án Alpha", chat.topic)
        assertEquals("Xin chào cả nhà", chat.lastMessagePreview)
        assertEquals("Nguyễn Thị Lan", chat.lastMessageFromName)
        assertEquals(Instant.parse("2026-12-01T10:00:00.123Z"), chat.lastMessageAt)
        assertEquals(2, chat.members.size)
        assertTrue(chat.isUnread("u-me"))
        assertFalse(chat.isUnread("u-lan"))
    }

    @Test
    fun paging_follows_next_link_until_exhausted() = runTest {
        val env = TestEnv(server)
        val next = server.url("/v1.0/me/chats?\$skiptoken=abc").toString()
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"c1"},{"id":"c2"}],"@odata.nextLink":"$next"}"""))
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"c3"}]}"""))
        val all = env.client.listAllChats()
        assertEquals(listOf("c1", "c2", "c3"), all.map { it.id })
        server.takeRequest()
        assertEquals("/v1.0/me/chats?\$skiptoken=abc", server.takeRequest().path)
    }

    @Test
    fun paging_respects_the_page_limit() = runTest {
        val env = TestEnv(server)
        val next = server.url("/v1.0/me/chats?\$skiptoken=abc").toString()
        repeat(3) { server.enqueue(MockResponse().setBody("""{"value":[{"id":"c$it"}],"@odata.nextLink":"$next"}""")) }
        assertEquals(2, env.client.listAllChats(maxPages = 2).size)
        assertEquals(2, server.requestCount)
    }

    @Test
    fun next_link_to_another_host_is_refused_before_any_request() = runTest {
        val env = TestEnv(server)
        try {
            env.client.listChats("https://evil.example.test/v1.0/me/chats?\$skiptoken=1")
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("invalidNextLink", e.code)
        }
        assertEquals(0, server.requestCount)
    }

    @Test
    fun photo_returns_bytes_or_null() = runTest {
        val env = TestEnv(server)
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4e, 0x47, 1, 2, 3)
        server.enqueue(MockResponse().addHeader("Content-Type", "image/png").setBody(Buffer().write(png)))
        server.enqueue(MockResponse().setResponseCode(404))
        val photo = env.client.getMyPhoto()!!
        assertArrayEquals(png, photo.bytes)
        assertEquals("image/png", photo.contentType)
        assertEquals("/v1.0/me/photo/\$value", server.takeRequest().path)
        assertNull(env.client.getMyPhoto())
    }

    @Test
    fun unreadable_json_becomes_a_graph_exception() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("<html>proxy</html>"))
        try {
            env.client.getMe()
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("invalidResponse", e.code)
        }
    }
}
