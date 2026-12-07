package com.teamsfast.app.devpreview

import java.time.Duration
import java.time.Instant
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put

/** Synthetic Graph payloads: 30 chats (Vietnamese and international names), two pages, some unread. Never real data. */
object DevPreviewData {
    const val CHAT_COUNT = 30
    const val PAGE_SIZE = 20

    internal val people = listOf(
        "Nguyễn Thị Lan", "Trần Minh Đức", "Lê Hoàng Phúc", "Phạm Quỳnh Anh", "Đặng Văn Hùng", "Võ Thị Thu Hà",
        "Bùi Anh Tuấn", "Hoàng Ngọc Mai", "Alex Morgan", "Priya Raman", "Sofia García", "Đỗ Khánh Linh",
    )

    private val groupTopics = listOf("Dự án Alpha", "Họp tuần – Sprint 42", "Ăn trưa văn phòng 🍜", "Kế hoạch Tết 2027", "Release 1.4 – checklist", "Đội thiết kế", "Hỗ trợ khách hàng")

    internal val texts = listOf(
        "Em gửi anh file báo cáo tuần này nhé",
        "Mai họp lúc 9h30 nhé cả nhà",
        "Ok anh, để em xử lý ngay",
        "Cảm ơn chị rất nhiều! 🙏",
        "Bản build mới đã lên staging, mọi người test giúp",
        "<p>Anh ơi, <b>deadline</b> dời sang thứ Sáu được không?</p>",
        "Trưa nay ăn phở hay bún chả?",
        "Let me know if the schedule works for you.",
        "Đã duyệt PR, anh merge luôn nhé",
        "Tối nay em online muộn một chút, có gì nhắn em",
    )

    private val unreadIndexes = setOf(0, 1, 4, 6, 9, 13, 17, 22)

    fun userId(personIndex: Int) = "preview-user-$personIndex"

    fun chatId(i: Int) = "19:preview-chat-%02d@thread.v2".format(i)

    /** Index of a generated chat id, or null (created chats and foreign ids). */
    fun chatIndex(chatId: String): Int? = Regex("""^19:preview-chat-(\d\d)@thread\.v2$""").find(chatId)?.groupValues?.get(1)?.toInt()?.takeIf { it < CHAT_COUNT }

    fun me(): String = buildJsonObject {
        put("id", DevPreviewSupport.MY_ID)
        put("displayName", DevPreviewSupport.MY_NAME)
        put("mail", "preview@example.invalid")
        put("userPrincipalName", "preview@example.invalid")
        put("jobTitle", "Synthetic preview user")
    }.toString()

    fun kind(i: Int) = when {
        i % 5 == 0 -> "group"
        i % 7 == 3 -> "meeting"
        else -> "oneOnOne"
    }

    fun topic(i: Int): String? = when (kind(i)) {
        "group" -> groupTopics[(i / 5) % groupTopics.size]
        "meeting" -> "Họp: " + groupTopics[i % groupTopics.size]
        else -> null
    }

    fun peerIndex(i: Int) = i % people.size
    fun peer2Index(i: Int) = (i + 5) % people.size
    fun fromMe(i: Int) = i % 4 == 3
    fun isUnreadAtStart(i: Int) = i in unreadIndexes && !fromMe(i)

    /** When the newest seeded message of chat [i] was sent. */
    fun lastTime(i: Int, now: Instant): Instant {
        val minutes = (i + 1L) * (i + 1L) * 9L * (if (i >= 20) 6 else 1)
        return now.minus(Duration.ofMinutes(minutes))
    }

    /** The seeded newest message of chat [i] (what the chat list previews). */
    internal fun newest(i: Int, now: Instant): FakeMessage {
        val html = texts[i % texts.size]
        val fromMe = fromMe(i)
        return FakeMessage(
            id = "preview-msg-$i",
            createdAt = lastTime(i, now),
            fromId = if (fromMe) DevPreviewSupport.MY_ID else userId(peerIndex(i)),
            fromName = if (fromMe) DevPreviewSupport.MY_NAME else people[peerIndex(i)],
            html = html,
            contentType = if (html.startsWith("<")) "html" else "text",
        )
    }

    /** Chat JSON. [newest] and [readAt] reflect messages sent/received and chats read since the preview started. */
    internal fun chat(i: Int, now: Instant, newest: FakeMessage? = null, readAt: Instant? = null): JsonObject {
        val last = lastTime(i, now)
        val kind = kind(i)
        val seeded = newest(i, now)
        val n = newest ?: seeded
        val defaultRead = if (isUnreadAtStart(i)) last.minus(Duration.ofHours(2)) else last
        val read = readAt ?: defaultRead
        return buildJsonObject {
            put("id", chatId(i))
            put("chatType", kind)
            put("topic", topic(i)?.let(::JsonPrimitive) ?: JsonNull)
            put("createdDateTime", last.minus(Duration.ofDays(30)).toString())
            put("lastUpdatedDateTime", n.lastModified.toString())
            put("webUrl", "https://teams.example.invalid/l/chat/$i")
            put("viewpoint", buildJsonObject {
                put("isHidden", false)
                put("lastMessageReadDateTime", read.toString())
            })
            put("lastMessagePreview", lastPreview(n))
            put("members", JsonArray(members(i, kind)))
        }
    }

    internal fun lastPreview(n: FakeMessage): JsonObject = buildJsonObject {
        put("id", n.id)
        put("createdDateTime", n.createdAt.toString())
        put("isDeleted", n.deletedAt != null)
        put("messageType", "message")
        put("body", buildJsonObject {
            put("contentType", n.contentType)
            put("content", n.html)
        })
        put("from", buildJsonObject {
            put("user", buildJsonObject {
                put("id", n.fromId)
                put("displayName", n.fromName)
            })
        })
    }

    internal fun member(id: String, name: String): JsonObject = buildJsonObject {
        put("id", "m-$id")
        put("userId", id)
        put("displayName", name)
        put("email", email(name))
    }

    internal fun email(name: String) = com.teamsfast.core.text.TextFold.fold(name).replace(' ', '.').filter { it.isLetter() || it == '.' } + "@example.invalid"

    private fun members(i: Int, kind: String): List<JsonElement> {
        val me = member(DevPreviewSupport.MY_ID, DevPreviewSupport.MY_NAME)
        val first = member(userId(peerIndex(i)), people[peerIndex(i)])
        return if (kind == "oneOnOne") listOf(me, first) else listOf(me, first, member(userId(peer2Index(i)), people[peer2Index(i)]))
    }
}
