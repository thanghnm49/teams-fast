package com.teamsfast.app.devpreview

import com.teamsfast.core.text.TextFold
import java.time.Duration
import java.time.Instant
import java.time.OffsetDateTime
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.HttpUrl
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.Buffer

internal class FakeReaction(val type: String, val userId: String, val customName: String? = null, val contentUrl: String? = null)

internal class FakeMessage(
    val id: String,
    val createdAt: Instant,
    val fromId: String,
    val fromName: String,
    var html: String,
    var contentType: String = "html",
    var lastModified: Instant = createdAt,
    val reactions: MutableList<FakeReaction> = mutableListOf(),
    var mentions: JsonArray = JsonArray(emptyList()),
    var attachments: JsonArray = JsonArray(emptyList()),
    var editedAt: Instant? = null,
    var deletedAt: Instant? = null,
) {
    fun toJson(chatId: String): JsonObject = buildJsonObject {
        put("id", id)
        put("messageType", "message")
        put("chatId", chatId)
        put("createdDateTime", createdAt.toString())
        put("lastModifiedDateTime", lastModified.toString())
        editedAt?.let { put("lastEditedDateTime", it.toString()) }
        deletedAt?.let { put("deletedDateTime", it.toString()) }
        put("from", buildJsonObject {
            put("user", buildJsonObject {
                put("id", fromId)
                put("displayName", fromName)
                put("userIdentityType", "aadUser")
            })
        })
        put("body", buildJsonObject {
            put("contentType", contentType)
            put("content", html)
        })
        put("attachments", attachments)
        put("mentions", mentions)
        // Graph names reaction authors by id only: the app resolves the names (GET /users/{id}) like with the real service.
        put("reactions", JsonArray(reactions.map { r ->
            buildJsonObject {
                put("reactionType", r.type)
                put("createdDateTime", lastModified.toString())
                if (r.customName != null) put("displayName", r.customName)
                if (r.contentUrl != null) put("reactionContentUrl", r.contentUrl)
                put("user", buildJsonObject { put("user", buildJsonObject { put("id", r.userId); put("userIdentityType", "aadUser") }) })
            }
        }))
    }
}

/**
 * DEVELOPMENT PREVIEW ONLY. A small stateful Graph: chats, per-chat messages (Vietnamese text, code, inline image without size,
 * mentions, reactions incl. custom, edited, deleted, a long history), send/edit/delete/react/mark-read, user search, presence and
 * hosted content. Every request goes through the real transport, client, mapper, cache and sync engine.
 * With [incomingSeconds] > 0 a message from someone else is posted into the first chat every that many seconds.
 */
internal class FakeGraph(private val now: () -> Instant, private val incomingSeconds: Int = 0) {
    private class Reply(val code: Int, val body: ByteArray, val type: String = "application/json")

    private class CreatedChat(val id: String, val topic: String?, val memberIds: List<String>, val createdAt: Instant)

    private val lock = Any()
    private val base = now()
    private val startedAt = base
    private val stores = HashMap<String, MutableList<FakeMessage>>()
    private val readAt = HashMap<String, Instant>()
    private val created = ArrayList<CreatedChat>()
    private var incomingCount = 0
    private var nextId = 1L
    private val sampleImage: ByteArray by lazy {
        FakeGraph::class.java.classLoader?.getResourceAsStream("devpreview/sample.png")?.use { it.readBytes() } ?: ByteArray(0)
    }

    fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val reply = try {
            synchronized(lock) { route(request) }
        } catch (e: Exception) {
            error(500, "preview failure: ${e.javaClass.simpleName}")
        }
        return Response.Builder()
            .request(request)
            .protocol(Protocol.HTTP_1_1)
            .code(reply.code)
            .message(if (reply.code in 200..299) "OK" else "Error")
            .header("request-id", "preview-request")
            .body(reply.body.toResponseBody(reply.type.toMediaType()))
            .build()
    }

    // ---------------- Routing ----------------

    private fun route(request: Request): Reply {
        val url = request.url
        if (url.host != "graph.microsoft.com") return error(405, "preview")
        val seg = url.pathSegments.drop(1)
        val method = request.method
        tickIncoming()
        return when {
            method == "GET" && seg == listOf("me") -> ok(DevPreviewData.me())
            method == "GET" && seg == listOf("me", "chats") -> chatsPage(url)
            method == "POST" && seg == listOf("chats") -> createChat(body(request))
            method == "GET" && seg.size == 2 && seg[0] == "chats" -> chatJson(seg[1])?.let { ok(it.toString()) } ?: error(404, "chat")
            seg.size == 3 && seg[0] == "chats" && seg[2] == "messages" && method == "GET" -> listMessages(seg[1], url)
            seg.size == 3 && seg[0] == "chats" && seg[2] == "messages" && method == "POST" -> sendMessage(seg[1], body(request))
            seg.size == 3 && seg[0] == "chats" && seg[2] == "markChatReadForUser" && method == "POST" -> { readAt[seg[1]] = now(); noContent() }
            seg.size == 4 && seg[0] == "chats" && seg[2] == "messages" && method == "GET" ->
                find(seg[1], seg[3])?.let { ok(it.toJson(seg[1]).toString()) } ?: error(404, "message")
            seg.size == 4 && seg[0] == "chats" && seg[2] == "messages" && method == "PATCH" -> editMessage(seg[1], seg[3], body(request))
            seg.size == 5 && seg[0] == "chats" && seg[2] == "messages" && method == "POST" && seg[4] == "setReaction" -> react(seg[1], seg[3], body(request), add = true)
            seg.size == 5 && seg[0] == "chats" && seg[2] == "messages" && method == "POST" && seg[4] == "unsetReaction" -> react(seg[1], seg[3], body(request), add = false)
            seg.size >= 6 && seg[0] == "chats" && seg[4] == "hostedContents" && method == "GET" -> Reply(200, sampleImage, "image/png")
            seg.size == 7 && seg[0] == "users" && seg[2] == "chats" && seg[4] == "messages" && seg[6] == "softDelete" && method == "POST" -> softDelete(seg[3], seg[5])
            method == "GET" && seg == listOf("users") -> searchUsers(url)
            method == "GET" && seg.size == 2 && seg[0] == "users" -> user(seg[1])
            method == "POST" && seg == listOf("communications", "getPresencesByUserId") -> presence(body(request))
            else -> error(404, "not in preview")
        }
    }

    // ---------------- Chats ----------------

    private fun chatsPage(url: HttpUrl): Reply {
        val second = url.queryParameter("\$skiptoken") == "2"
        val all = created.reversed().map { createdJson(it) } + (0 until DevPreviewData.CHAT_COUNT).map { generatedJson(it) }
        val items = if (second) all.drop(DevPreviewData.PAGE_SIZE) else all.take(DevPreviewData.PAGE_SIZE)
        val json = buildJsonObject {
            put("value", JsonArray(items))
            if (!second && all.size > DevPreviewData.PAGE_SIZE) put("@odata.nextLink", "https://graph.microsoft.com/v1.0/me/chats?\$skiptoken=2")
        }
        return ok(json.toString())
    }

    private fun generatedJson(i: Int): JsonObject {
        val id = DevPreviewData.chatId(i)
        return DevPreviewData.chat(i, base, store(id).maxByOrNull { it.createdAt }, readAt[id])
    }

    private fun createdJson(c: CreatedChat): JsonObject {
        val newest = store(c.id).maxByOrNull { it.createdAt }
        return buildJsonObject {
            put("id", c.id)
            put("chatType", if (c.memberIds.size <= 2 && c.topic.isNullOrBlank()) "oneOnOne" else "group")
            put("topic", c.topic?.let(::JsonPrimitive) ?: kotlinx.serialization.json.JsonNull)
            put("createdDateTime", c.createdAt.toString())
            put("lastUpdatedDateTime", (newest?.lastModified ?: c.createdAt).toString())
            put("webUrl", "https://teams.example.invalid/l/chat/${c.id}")
            put("viewpoint", buildJsonObject {
                put("isHidden", false)
                put("lastMessageReadDateTime", (readAt[c.id] ?: newest?.createdAt ?: c.createdAt).toString())
            })
            if (newest != null) put("lastMessagePreview", DevPreviewData.lastPreview(newest))
            put("members", JsonArray(c.memberIds.map { DevPreviewData.member(it, nameOf(it)) }))
        }
    }

    private fun chatJson(id: String): JsonObject? {
        DevPreviewData.chatIndex(id)?.let { return generatedJson(it) }
        return created.firstOrNull { it.id == id }?.let(::createdJson)
    }

    private fun createChat(body: JsonObject): Reply {
        val ids = body["members"]?.jsonArray?.mapNotNull { m ->
            val bind = m.jsonObject["user@odata.bind"]?.jsonPrimitive?.contentOrNull ?: return@mapNotNull null
            Regex("""users\('([^']+)'\)""").find(bind)?.groupValues?.get(1)
        }.orEmpty()
        val topic = body["topic"]?.jsonPrimitive?.contentOrNull
        val chat = CreatedChat("19:preview-created-${nextId++}@thread.v2", topic, ids, now())
        created += chat
        return Reply(201, createdJson(chat).toString().toByteArray())
    }

    // ---------------- Messages ----------------

    private fun store(chatId: String): MutableList<FakeMessage> = stores.getOrPut(chatId) {
        DevPreviewData.chatIndex(chatId)?.let { seed(it) } ?: mutableListOf()
    }

    private fun find(chatId: String, messageId: String) = store(chatId).firstOrNull { it.id == messageId }

    private fun listMessages(chatId: String, url: HttpUrl): Reply {
        var items: List<FakeMessage> = store(chatId).toList()
        val byModified = url.queryParameter("\$orderby")?.startsWith("lastModifiedDateTime") == true
        url.queryParameter("\$filter")?.let { filter ->
            Regex("""(createdDateTime|lastModifiedDateTime) (lt|gt) (\S+)""").find(filter)?.let { m ->
                val (field, op, value) = m.destructured
                val limit = OffsetDateTime.parse(value).toInstant()
                items = items.filter { msg ->
                    val t = if (field == "createdDateTime") msg.createdAt else msg.lastModified
                    if (op == "lt") t < limit else t > limit
                }
            }
        }
        items = items.sortedByDescending { if (byModified) it.lastModified else it.createdAt }
        val top = url.queryParameter("\$top")?.toIntOrNull()?.coerceIn(1, 50) ?: 50
        val skip = url.queryParameter("\$skiptoken")?.toIntOrNull() ?: 0
        val page = items.drop(skip).take(top)
        val json = buildJsonObject {
            put("value", JsonArray(page.map { it.toJson(chatId) }))
            if (skip + top < items.size) put("@odata.nextLink", url.newBuilder().setQueryParameter("\$skiptoken", (skip + top).toString()).build().toString())
        }
        return ok(json.toString())
    }

    private fun sendMessage(chatId: String, body: JsonObject): Reply {
        val content = body["body"]?.jsonObject?.get("content")?.jsonPrimitive?.contentOrNull.orEmpty()
        val time = now()
        val message = FakeMessage(
            id = "fake-${nextId++}", createdAt = time, fromId = DevPreviewSupport.MY_ID, fromName = DevPreviewSupport.MY_NAME,
            html = content, mentions = body["mentions"] as? JsonArray ?: JsonArray(emptyList()),
        )
        store(chatId) += message
        return Reply(201, message.toJson(chatId).toString().toByteArray())
    }

    private fun editMessage(chatId: String, messageId: String, body: JsonObject): Reply {
        val m = find(chatId, messageId) ?: return error(404, "message")
        if (m.fromId != DevPreviewSupport.MY_ID) return error(403, "forbidden")
        m.html = body["body"]?.jsonObject?.get("content")?.jsonPrimitive?.contentOrNull.orEmpty()
        m.mentions = body["mentions"] as? JsonArray ?: JsonArray(emptyList())
        m.editedAt = now()
        m.lastModified = m.editedAt!!
        return noContent()
    }

    private fun softDelete(chatId: String, messageId: String): Reply {
        val m = find(chatId, messageId) ?: return error(404, "message")
        val t = now()
        m.deletedAt = t
        m.lastModified = t
        m.html = ""
        m.reactions.clear()
        return noContent()
    }

    private fun react(chatId: String, messageId: String, body: JsonObject, add: Boolean): Reply {
        val m = find(chatId, messageId) ?: return error(404, "message")
        val type = body["reactionType"]?.jsonPrimitive?.contentOrNull ?: return error(400, "reactionType")
        m.reactions.removeAll { it.userId == DevPreviewSupport.MY_ID && it.type == type }
        if (add) m.reactions += FakeReaction(type, DevPreviewSupport.MY_ID)
        m.lastModified = now()
        return noContent()
    }

    /** One message from someone else into the first chat every [incomingSeconds] seconds (created lazily on the next request). */
    private fun tickIncoming() {
        if (incomingSeconds <= 0) return
        val due = (Duration.between(startedAt, now()).seconds / incomingSeconds).toInt()
        if (due <= incomingCount) return
        incomingCount = due
        val chatId = DevPreviewData.chatId(0)
        val sender = DevPreviewData.peerIndex(0)
        val t = now()
        store(chatId) += FakeMessage(
            id = "incoming-${startedAt.epochSecond}-$due", createdAt = t, fromId = DevPreviewData.userId(sender), fromName = DevPreviewData.people[sender],
            html = "<p>Tin nhắn đến tự động #$due (dev preview)</p>",
        )
    }

    // ---------------- People ----------------

    private fun nameOf(id: String): String =
        if (id.equals(DevPreviewSupport.MY_ID, true)) DevPreviewSupport.MY_NAME
        else Regex("""preview-user-(\d+)""").find(id)?.groupValues?.get(1)?.toIntOrNull()?.let { DevPreviewData.people.getOrNull(it) } ?: "Người dùng"

    private fun searchUsers(url: HttpUrl): Reply {
        val query = Regex("""displayName:([^"]*)""").find(url.queryParameter("\$search").orEmpty())?.groupValues?.get(1).orEmpty()
        val q = TextFold.fold(query)
        val hits = DevPreviewData.people.withIndex().filter { q.isEmpty() || TextFold.fold(it.value).contains(q) }
        val json = buildJsonObject {
            put("value", JsonArray(hits.map { (i, name) ->
                buildJsonObject {
                    put("id", DevPreviewData.userId(i))
                    put("displayName", name)
                    put("mail", DevPreviewData.email(name))
                    put("userPrincipalName", DevPreviewData.email(name))
                    put("jobTitle", if (i % 2 == 0) "Kỹ sư phần mềm" else "Product Manager")
                }
            }))
        }
        return ok(json.toString())
    }

    private fun user(id: String): Reply {
        val name = nameOf(id)
        if (name == "Người dùng") return error(404, "user")
        return ok(buildJsonObject { put("id", id); put("displayName", name) }.toString())
    }

    private fun presence(body: JsonObject): Reply {
        val states = listOf("Available" to "Available", "Busy" to "InACall", "Away" to "Away", "DoNotDisturb" to "Presenting", "Offline" to "Offline")
        val ids = body["ids"]?.jsonArray?.map { it.jsonPrimitive.content }.orEmpty()
        val json = buildJsonObject {
            put("value", JsonArray(ids.map { id ->
                val (availability, activity) = states[Math.floorMod(id.lowercase().hashCode(), states.size)]
                buildJsonObject { put("id", id); put("availability", availability); put("activity", activity) }
            }))
        }
        return ok(json.toString())
    }

    // ---------------- Seed data ----------------

    private fun seed(i: Int): MutableList<FakeMessage> {
        val list = ArrayList<FakeMessage>()
        val newest = DevPreviewData.newest(i, base)
        list += newest
        val count = if (i == 0) 180 else 6 + (i * 5) % 18
        val senders = buildList {
            add(DevPreviewData.userId(DevPreviewData.peerIndex(i)) to DevPreviewData.people[DevPreviewData.peerIndex(i)])
            if (DevPreviewData.kind(i) != "oneOnOne") add(DevPreviewData.userId(DevPreviewData.peer2Index(i)) to DevPreviewData.people[DevPreviewData.peer2Index(i)])
            add(DevPreviewSupport.MY_ID to DevPreviewSupport.MY_NAME)
        }
        var t = newest.createdAt
        for (j in 1 until count) {
            val gap = if (i == 0) (if (j % 9 == 0) 14L * 60 else 2L + (j * 7) % 11) else 3L + (j * 11) % 47
            t = t.minus(Duration.ofMinutes(gap))
            val (fromId, fromName) = senders[j % senders.size]
            val text = DevPreviewData.texts[(i + j) % DevPreviewData.texts.size]
            val html = if (text.startsWith("<")) text else "<p>$text</p>"
            val msg = FakeMessage("m$i-$j", t, fromId, fromName, html)
            if (i == 0) decorate(msg, j, chatId = DevPreviewData.chatId(0))
            list += msg
        }
        return list.sortedWith(compareBy({ it.createdAt }, { it.id })).toMutableList()
    }

    /** The first chat's newest messages exercise every renderer feature. */
    private fun decorate(m: FakeMessage, j: Int, chatId: String) {
        val lan = DevPreviewData.userId(0) to DevPreviewData.people[0]
        val duc = DevPreviewData.userId(1) to DevPreviewData.people[1]
        when (j) {
            1 -> m.html = "<p>Đoạn code để anh tham khảo:</p><pre><code>fun chao(ten: String) {\n    println(\"Xin chào, \$ten!\")\n}</code></pre>"
            2 -> m.html = "<p>Ảnh chụp màn hình lỗi (không có kích thước trong markup):</p>" +
                "<img src=\"https://graph.microsoft.com/v1.0/chats/$chatId/messages/${m.id}/hostedContents/aW1hZ2Uy/\$value\" alt=\"Ảnh chụp màn hình\">"
            3 -> {
                m.html = "<p>Xin chào <at id=\"0\">${DevPreviewSupport.MY_NAME}</at>, anh xem giúp em task này nhé</p>"
                m.mentions = JsonArray(listOf(buildJsonObject {
                    put("id", 0)
                    put("mentionText", DevPreviewSupport.MY_NAME)
                    put("mentioned", buildJsonObject { put("user", buildJsonObject { put("id", DevPreviewSupport.MY_ID); put("displayName", DevPreviewSupport.MY_NAME); put("userIdentityType", "aadUser") }) })
                }))
            }
            4 -> {
                m.html = "<p>Release đã xong! 🎉 Cảm ơn cả team</p>"
                m.reactions += FakeReaction("👍", lan.first)
                m.reactions += FakeReaction("👍", duc.first)
                m.reactions += FakeReaction("❤️", DevPreviewSupport.MY_ID)
                m.reactions += FakeReaction("custom", DevPreviewData.userId(2), customName = "party-parrot", contentUrl = "https://graph.microsoft.com/v1.0/chats/$chatId/messages/${m.id}/hostedContents/cGFycm90/\$value")
            }
            5 -> {
                m.html = "<p>Họp lúc 14h (đã sửa, dời sang 15h)</p>"
                m.editedAt = m.createdAt.plusSeconds(90)
                m.lastModified = m.editedAt!!
            }
            6 -> {
                m.html = ""
                m.deletedAt = m.createdAt.plusSeconds(60)
                m.lastModified = m.deletedAt!!
            }
            7 -> m.html = "<p><b>Checklist</b> release:</p><ol><li>Cập nhật changelog</li><li>Tag bản build</li></ol><ul><li>Tài liệu: <a href=\"https://example.com/docs\">https://example.com/docs</a></li></ul>"
            8 -> {
                m.html = "<attachment id=\"ref8\"></attachment><p>Đồng ý với phương án này</p>"
                m.attachments = JsonArray(listOf(buildJsonObject {
                    put("id", "ref8")
                    put("contentType", "messageReference")
                    put("content", buildJsonObject {
                        put("messagePreview", "Mình chốt lịch họp vào sáng thứ Ba nhé")
                        put("messageSender", buildJsonObject { put("user", buildJsonObject { put("displayName", duc.second) }) })
                    }.toString())
                }))
            }
            9 -> m.html = "<h3>Kế hoạch tuần</h3><blockquote>Ưu tiên: sửa lỗi đăng nhập</blockquote><p><i>In nghiêng</i>, <u>gạch chân</u>, <s>gạch ngang</s> và <code>inline code</code>.</p>"
        }
    }

    // ---------------- Replies ----------------

    private fun body(request: Request): JsonObject {
        val body = request.body ?: return JsonObject(emptyMap())
        val buffer = Buffer()
        body.writeTo(buffer)
        val text = buffer.readUtf8()
        if (text.isBlank()) return JsonObject(emptyMap())
        val element: JsonElement = Json.parseToJsonElement(text)
        return element as? JsonObject ?: JsonObject(emptyMap())
    }

    private fun ok(json: String) = Reply(200, json.toByteArray())
    private fun noContent() = Reply(204, ByteArray(0))
    private fun error(code: Int, message: String) =
        Reply(code, """{"error":{"code":"preview","message":"$message"}}""".toByteArray())
}
