package com.teamsfast.graph

import com.teamsfast.core.html.ComposerMention
import com.teamsfast.core.html.OutgoingMessageBuilder
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageState
import java.time.Instant
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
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

const val MESSAGE_JSON = """{"id":"1700000000000","messageType":"message","createdDateTime":"2026-12-01T10:00:00.123Z","lastModifiedDateTime":"2026-12-01T10:05:00Z","lastEditedDateTime":"2026-12-01T10:05:00Z","chatId":"19:abc@thread.v2",
"from":{"user":{"id":"u-lan","displayName":"Nguyễn Thị Lan"}},
"body":{"contentType":"html","content":"<p>Chào <at id=\"0\">Hùng</at></p>"},
"mentions":[{"id":0,"mentionText":"Hùng","mentioned":{"user":{"id":"u-hung","displayName":"Hùng"}}}],
"reactions":[{"reactionType":"like","createdDateTime":"2026-12-01T10:01:00Z","user":{"user":{"id":"u-hung"}}},{"reactionType":"❤️","user":{"user":{"id":"u-me","displayName":"Me"}}},{"reactionType":"custom","displayName":"party_parrot","reactionContentUrl":"https://x/y.png","user":{"user":{"id":"u-lan"}}}],
"attachments":[{"id":"a1","contentType":"messageReference","content":"{}","name":null}]}"""

class GraphMessagesTest {
    private lateinit var server: MockWebServer

    @Before fun setUp() { server = MockWebServer().also { it.start() } }
    @After fun tearDown() { server.shutdown() }

    @Test
    fun maps_a_full_message() {
        val dto = Json { ignoreUnknownKeys = true }.decodeFromString(com.teamsfast.graph.dto.GraphChatMessage.serializer(), MESSAGE_JSON)
        val m = GraphMapper.toMessage(dto, "fallback")
        assertEquals("19:abc@thread.v2", m.chatId)
        assertEquals(MessageKind.Message, m.kind)
        assertEquals(MessageState.Sent, m.state)
        assertEquals("Nguyễn Thị Lan", m.fromDisplayName)
        assertEquals(Instant.parse("2026-12-01T10:00:00.123Z"), m.createdAt)
        assertEquals(Instant.parse("2026-12-01T10:05:00Z"), m.lastEditedAt)
        assertNull(m.deletedAt)
        assertEquals("u-hung", m.mentions.single().userId)
        assertEquals("\uD83D\uDC4D", m.reactions[0].reactionType) // legacy "like" is normalized
        assertEquals("custom", m.reactions[2].reactionType)
        assertEquals("party_parrot", m.reactions[2].reactionName)
        assertEquals("https://x/y.png", m.reactions[2].contentUrl)
        assertEquals("messageReference", m.attachments.single().contentType)
    }

    @Test
    fun system_events_and_unknown_types_are_classified_and_missing_times_are_safe() {
        val sys = GraphMapper.toMessage(com.teamsfast.graph.dto.GraphChatMessage(id = "s", messageType = "systemEventMessage"), "c")
        assertEquals(MessageKind.SystemEvent, sys.kind)
        assertEquals(Instant.EPOCH, sys.createdAt)
        assertEquals(MessageKind.Unknown, GraphMapper.toMessage(com.teamsfast.graph.dto.GraphChatMessage(id = "u", messageType = "x"), "c").kind)
    }

    @Test
    fun list_endpoints_use_the_desktop_queries() = runTest {
        val env = TestEnv(server)
        repeat(3) { server.enqueue(MockResponse().setBody("""{"value":[$MESSAGE_JSON]}""")) }
        server.enqueue(MockResponse().setBody(MESSAGE_JSON))
        val chat = "19:abc@thread.v2"
        env.client.getLatestMessages(chat, 500)
        assertEquals("/v1.0/chats/19%3Aabc%40thread.v2/messages?\$top=50&\$orderby=createdDateTime%20desc", server.takeRequest().path)
        env.client.getMessagesBefore(chat, Instant.parse("2026-12-01T10:00:00.123Z"), 20)
        assertEquals(
            "/v1.0/chats/19%3Aabc%40thread.v2/messages?\$top=20&\$orderby=createdDateTime%20desc&\$filter=createdDateTime%20lt%202026-12-01T10:00:00.123Z",
            server.takeRequest().path,
        )
        env.client.getMessagesModifiedSince(chat, Instant.parse("2026-12-01T09:59:58Z"))
        assertEquals(
            "/v1.0/chats/19%3Aabc%40thread.v2/messages?\$top=50&\$orderby=lastModifiedDateTime%20desc&\$filter=lastModifiedDateTime%20gt%202026-12-01T09:59:58.000Z",
            server.takeRequest().path,
        )
        val page = env.client.getMessage(chat, "1700000000000")
        assertEquals("1700000000000", page.id)
        assertEquals("/v1.0/chats/19%3Aabc%40thread.v2/messages/1700000000000", server.takeRequest().path)
    }

    @Test
    fun older_pages_follow_next_link_and_refuse_foreign_hosts() = runTest {
        val env = TestEnv(server)
        val next = server.url("/v1.0/chats/c/messages?\$skiptoken=abc").toString()
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"a"}],"@odata.nextLink":"$next"}"""))
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"b"}]}"""))
        val first = env.client.getLatestMessages("c")
        assertEquals(next, first.nextLink)
        assertEquals("b", env.client.getMessagesPage(first.nextLink!!).items.single().id)
        server.takeRequest()
        assertEquals("/v1.0/chats/c/messages?\$skiptoken=abc", server.takeRequest().path)
        try {
            env.client.getMessagesPage("https://evil.example.test/v1.0/chats/c/messages")
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("invalidNextLink", e.code)
        }
        assertEquals(2, server.requestCount)
    }

    @Test
    fun send_posts_html_and_mentions() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(201).setBody(MESSAGE_JSON))
        val out = OutgoingMessageBuilder.build("Chào @Hùng & co", listOf(ComposerMention(5, 5, "u-hung", "Hùng")))
        val sent = env.client.sendMessage("19:abc@thread.v2", out)
        assertEquals("1700000000000", sent.id)
        val req = server.takeRequest()
        assertEquals("POST", req.method)
        assertEquals("/v1.0/chats/19%3Aabc%40thread.v2/messages", req.path)
        assertTrue(req.getHeader("Content-Type")!!.startsWith("application/json"))
        val body = Json.parseToJsonElement(req.body.readUtf8()).jsonObject
        assertEquals("html", body["body"]!!.jsonObject["contentType"]!!.jsonPrimitive.content)
        assertEquals("<p>Chào <at id=\"0\">Hùng</at> &amp; co</p>", body["body"]!!.jsonObject["content"]!!.jsonPrimitive.content)
        val mention = body["mentions"]!!.jsonArray.single().jsonObject
        assertEquals("0", mention["id"]!!.jsonPrimitive.content)
        assertEquals("u-hung", mention["mentioned"]!!.jsonObject["user"]!!.jsonObject["id"]!!.jsonPrimitive.content)
        assertEquals("aadUser", mention["mentioned"]!!.jsonObject["user"]!!.jsonObject["userIdentityType"]!!.jsonPrimitive.content)
    }

    @Test
    fun send_without_mentions_omits_the_property_but_edit_sends_an_empty_list() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(201).setBody(MESSAGE_JSON))
        server.enqueue(MockResponse().setResponseCode(204))
        env.client.sendMessage("c", OutgoingMessageBuilder.build("hi"))
        assertFalse(Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject.containsKey("mentions"))
        env.client.updateMessage("c", "m1", OutgoingMessageBuilder.build("edited"))
        val req = server.takeRequest()
        assertEquals("PATCH", req.method)
        assertEquals("/v1.0/chats/c/messages/m1", req.path)
        assertEquals(0, Json.parseToJsonElement(req.body.readUtf8()).jsonObject["mentions"]!!.jsonArray.size)
    }

    @Test
    fun reply_quote_is_part_of_the_html_body() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(201).setBody(MESSAGE_JSON))
        env.client.sendMessage("c", OutgoingMessageBuilder.build("ok", reply = com.teamsfast.core.html.ReplyQuote("m1", "Lan", "see <this>")))
        val content = Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject["body"]!!.jsonObject["content"]!!.jsonPrimitive.content
        assertEquals("<blockquote><strong>Lan</strong><br>see &lt;this&gt;</blockquote><p>ok</p>", content)
    }

    @Test
    fun soft_delete_reactions_and_mark_read_use_post_with_no_content() = runTest {
        val env = TestEnv(server)
        repeat(4) { server.enqueue(MockResponse().setResponseCode(204)) }
        env.client.softDeleteMessage("u-me", "19:c", "m1")
        assertEquals("/v1.0/users/u-me/chats/19%3Ac/messages/m1/softDelete", server.takeRequest().path)
        env.client.setReaction("c", "m1", "\uD83D\uDC4D")
        val set = server.takeRequest()
        assertEquals("/v1.0/chats/c/messages/m1/setReaction", set.path)
        assertEquals("\uD83D\uDC4D", Json.parseToJsonElement(set.body.readUtf8()).jsonObject["reactionType"]!!.jsonPrimitive.content)
        env.client.unsetReaction("c", "m1", "\uD83D\uDC4D")
        assertEquals("/v1.0/chats/c/messages/m1/unsetReaction", server.takeRequest().path)
        env.client.markChatRead("c", "u-me", "tenant-1")
        val read = server.takeRequest()
        assertEquals("/v1.0/chats/c/markChatReadForUser", read.path)
        val user = Json.parseToJsonElement(read.body.readUtf8()).jsonObject["user"]!!.jsonObject
        assertEquals("u-me", user["id"]!!.jsonPrimitive.content)
        assertEquals("tenant-1", user["tenantId"]!!.jsonPrimitive.content)
    }

    @Test
    fun forbidden_edit_surfaces_as_a_graph_exception() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(403).setBody("""{"error":{"code":"Forbidden","message":"nope"}}"""))
        try {
            env.client.updateMessage("c", "m", OutgoingMessageBuilder.build("x"))
            fail()
        } catch (e: GraphServiceException) {
            assertTrue(e.isForbidden)
            assertEquals("Forbidden", e.code)
        }
    }

    @Test
    fun create_chat_builds_one_on_one_and_group_requests() = runTest {
        val env = TestEnv(server)
        repeat(2) { server.enqueue(MockResponse().setResponseCode(201).setBody(CHAT_JSON)) }
        env.client.createChat("u-me", listOf("u-lan", "U-ME", "u-lan"), "ignored topic")
        val one = Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject
        // Desktop rule: two members plus a topic is a group chat without a topic.
        assertEquals("group", one["chatType"]!!.jsonPrimitive.content)
        assertFalse(one.containsKey("topic"))
        env.client.createChat("u-me", listOf("u-lan", "u-hung"), " Dự án ")
        val grp = Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject
        assertEquals("group", grp["chatType"]!!.jsonPrimitive.content)
        assertEquals("Dự án", grp["topic"]!!.jsonPrimitive.content)
        val members = grp["members"]!!.jsonArray
        assertEquals(3, members.size)
        assertEquals("https://graph.microsoft.com/v1.0/users('u-me')", members[0].jsonObject["user@odata.bind"]!!.jsonPrimitive.content)
        assertEquals("owner", members[0].jsonObject["roles"]!!.jsonArray[0].jsonPrimitive.content)
    }

    @Test
    fun create_one_on_one_has_no_topic() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(201).setBody(CHAT_JSON))
        env.client.createChat("u-me", listOf("u-lan"), null)
        assertEquals("oneOnOne", Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject["chatType"]!!.jsonPrimitive.content)
        try {
            env.client.createChat("u-me", listOf("u-me"), null)
            fail()
        } catch (_: IllegalArgumentException) {
        }
    }

    @Test
    fun search_users_sends_consistency_header_and_escapes_the_query() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"u1","displayName":"Lê Hoàng Phúc","mail":"p@example.invalid","jobTitle":"Dev"}]}"""))
        val users = env.client.searchUsers("Phúc \"x\"", 15)
        val req = server.takeRequest()
        assertEquals("eventual", req.getHeader("ConsistencyLevel"))
        assertTrue(req.path!!.startsWith("/v1.0/users?\$search="))
        assertTrue(req.path!!, req.path!!.contains("%22displayName%3APh%C3%BAc%20x%22%20OR%20%22mail%3A"))
        assertTrue(req.path!!.contains("\$top=15"))
        assertEquals("Lê Hoàng Phúc", GraphMapper.toPerson(users.single()).displayName)
        assertTrue(env.client.searchUsers("   ", 5).isEmpty())
        assertEquals(1, server.requestCount)
    }

    @Test
    fun user_display_name_is_null_for_404_and_403() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("""{"id":"u1","displayName":" Lan "}"""))
        server.enqueue(MockResponse().setResponseCode(404))
        server.enqueue(MockResponse().setResponseCode(403))
        assertEquals("Lan", env.client.getUserDisplayName("u1"))
        assertEquals("/v1.0/users/u1?\$select=id,displayName", server.takeRequest().path)
        assertNull(env.client.getUserDisplayName("u2"))
        assertNull(env.client.getUserDisplayName("u3"))
    }

    @Test
    fun presence_is_batched_by_650_and_mapped() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"u1","availability":"Busy","activity":"InACall"},{"availability":"x"}]}"""))
        server.enqueue(MockResponse().setBody("""{"value":[{"id":"u700","availability":"Away","activity":"Away"}]}"""))
        val ids = (1..700).map { "u$it" }
        val result = env.client.getPresences(ids)
        val first = Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject["ids"]!!.jsonArray
        assertEquals(650, first.size)
        assertEquals(50, Json.parseToJsonElement(server.takeRequest().body.readUtf8()).jsonObject["ids"]!!.jsonArray.size)
        val mapped = result.mapNotNull(GraphMapper::toPresence)
        assertEquals(listOf("u1", "u700"), mapped.map { it.userId })
        assertEquals("Busy", mapped[0].availability)
    }

    @Test
    fun hosted_content_downloads_through_the_transport_with_the_token_only_for_graph_urls() = runTest {
        val tokens = RecordingTokens()
        val env = TestEnv(server, tokens)
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4e, 0x47, 1, 2)
        server.enqueue(MockResponse().addHeader("Content-Type", "image/png").setBody(Buffer().write(png)))
        val url = server.url("/v1.0/chats/c/messages/m/hostedContents/h/\$value").toString()
        val content = env.client.downloadGraphContent(url)
        assertArrayEquals(png, content.bytes)
        assertEquals("image/png", content.contentType)
        assertEquals("Bearer token-1", server.takeRequest().getHeader("Authorization"))
        try {
            env.client.downloadGraphContent("https://evil.example.test/a.png")
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("invalidContentUrl", e.code)
        }
        assertEquals(1, tokens.calls.size)
    }

    @Test
    fun oversized_content_is_refused() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setBody(Buffer().write(ByteArray(2048))))
        try {
            env.client.downloadGraphContent(server.url("/v1.0/x").toString(), maxBytes = 1024)
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("contentTooLarge", e.code)
        }
    }
}
