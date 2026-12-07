package com.teamsfast.graph

import com.teamsfast.core.html.OutgoingMessage
import com.teamsfast.graph.dto.GraphChat
import com.teamsfast.graph.dto.GraphChatMessage
import com.teamsfast.graph.dto.GraphCollection
import com.teamsfast.graph.dto.GraphError
import com.teamsfast.graph.dto.GraphPresence
import com.teamsfast.graph.dto.GraphUser
import java.net.URLEncoder
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okio.Buffer

data class GraphPage<T>(val items: List<T>, val nextLink: String?)

class GraphPhoto(val bytes: ByteArray, val contentType: String)

/** Bytes of a Graph hosted content / inline image download. */
class GraphContent(val bytes: ByteArray, val contentType: String?)

/** The Graph calls the app uses, as an interface so the sync engine can be tested against a fake. */
interface GraphApi {
    /** GET /me - User.Read. */
    suspend fun getMe(): GraphUser

    /** GET /me/chats?$expand=members,lastMessagePreview&$orderby=...&$top=n, or the @odata.nextLink - Chat.ReadBasic / Chat.Read. */
    suspend fun listChats(nextLink: String? = null, top: Int = GraphClient.MAX_PAGE_SIZE): GraphPage<GraphChat>

    /** GET /me/photo/$value - User.Read. Null when the user has no photo (404) or it is not accessible (403). */
    suspend fun getMyPhoto(): GraphPhoto?

    // ---------------- Messages (M2) ----------------

    /** Newest messages: GET /chats/{id}/messages?$top=50&$orderby=createdDateTime desc - Chat.Read. */
    suspend fun getLatestMessages(chatId: String, top: Int = GraphClient.MAX_PAGE_SIZE): GraphPage<GraphChatMessage>

    /** Older history: $filter=createdDateTime lt {before} (createdDateTime supports lt only). */
    suspend fun getMessagesBefore(chatId: String, before: Instant, top: Int = GraphClient.MAX_PAGE_SIZE): GraphPage<GraphChatMessage>

    /** Incremental changes (new, edited, deleted, reactions): $filter=lastModifiedDateTime gt {since}. */
    suspend fun getMessagesModifiedSince(chatId: String, since: Instant, top: Int = GraphClient.MAX_PAGE_SIZE): GraphPage<GraphChatMessage>

    /** Follows an @odata.nextLink of a message list. */
    suspend fun getMessagesPage(nextLink: String): GraphPage<GraphChatMessage>

    /** GET /chats/{id}/messages/{id}. */
    suspend fun getMessage(chatId: String, messageId: String): GraphChatMessage

    /** POST /chats/{id}/messages - ChatMessage.Send / Chat.ReadWrite. Mentions are sent as `mentions`; a reply quote is part of the HTML body. */
    suspend fun sendMessage(chatId: String, message: OutgoingMessage): GraphChatMessage

    /** PATCH /chats/{id}/messages/{id} - only the sender may edit. 204 No Content. */
    suspend fun updateMessage(chatId: String, messageId: String, message: OutgoingMessage)

    /** POST /users/{userId}/chats/{chatId}/messages/{id}/softDelete - Chat.ReadWrite. */
    suspend fun softDeleteMessage(myUserId: String, chatId: String, messageId: String)

    /** POST .../setReaction (reactionType is a Unicode emoji). */
    suspend fun setReaction(chatId: String, messageId: String, reactionType: String)

    /** POST .../unsetReaction. */
    suspend fun unsetReaction(chatId: String, messageId: String, reactionType: String)

    /** POST /chats/{id}/markChatReadForUser - Chat.ReadWrite. */
    suspend fun markChatRead(chatId: String, myUserId: String, tenantId: String)

    /** GET /chats/{id}?$expand=members - Chat.ReadBasic. */
    suspend fun getChat(chatId: String): GraphChat

    /** POST /chats - Chat.Create / Chat.ReadWrite. oneOnOne returns the existing chat if present. */
    suspend fun createChat(myUserId: String, otherUserIds: Collection<String>, topic: String?): GraphChat

    /** GET /users?$search (ConsistencyLevel: eventual) - User.ReadBasic.All. */
    suspend fun searchUsers(query: String, top: Int = 15): List<GraphUser>

    /** GET /users/{id}?$select=id,displayName. Null when not found or not permitted (404/403). */
    suspend fun getUserDisplayName(userId: String): String?

    /** POST /communications/getPresencesByUserId - Presence.Read.All. Max 650 ids per request. */
    suspend fun getPresences(userIds: Collection<String>): List<GraphPresence>

    /**
     * Downloads Graph-hosted content (chatMessage hostedContents/$value, inline images). The URL must be a Graph URL: the token is
     * only ever attached by the transport to such hosts. Throws [GraphServiceException] 400 for any other URL.
     */
    suspend fun downloadGraphContent(url: String, maxBytes: Long = GraphClient.MAX_CONTENT_BYTES): GraphContent
}

/** Strongly typed Microsoft Graph v1.0 client. Endpoints and permissions are documented in GRAPH_API_MATRIX.md. */
class GraphClient(
    private val transport: GraphTransport,
    private val logger: GraphLogger = GraphLogger.None,
) : GraphApi {
    override suspend fun getMe(): GraphUser =
        getJson("me?\$select=id,displayName,mail,userPrincipalName,jobTitle", GraphUser.serializer())

    override suspend fun listChats(nextLink: String?, top: Int): GraphPage<GraphChat> {
        val target = nextLink
            ?: "me/chats?\$expand=members,lastMessagePreview&\$orderby=lastMessagePreview/createdDateTime%20desc&\$top=${top.coerceIn(1, MAX_PAGE_SIZE)}"
        val col = getJson(target, GraphCollection.serializer(GraphChat.serializer()))
        return GraphPage(col.value, col.nextLink)
    }

    override suspend fun getMyPhoto(): GraphPhoto? {
        val response = transport.execute(Request.Builder().url(resolve("me/photo/\$value")).header("Accept", "image/*").get().build())
        response.use {
            if (it.code == 404 || it.code == 403) return null
            ensureSuccess(it)
            val bytes = readLimited(it, MAX_PHOTO_BYTES)
            return GraphPhoto(bytes, it.body.contentType()?.let { t -> "${t.type}/${t.subtype}" } ?: "image/jpeg")
        }
    }

    // ---------------- Messages ----------------

    override suspend fun getLatestMessages(chatId: String, top: Int): GraphPage<GraphChatMessage> =
        messagePage("chats/${esc(chatId)}/messages?\$top=${top.coerceIn(1, MAX_PAGE_SIZE)}&\$orderby=createdDateTime%20desc")

    override suspend fun getMessagesBefore(chatId: String, before: Instant, top: Int): GraphPage<GraphChatMessage> =
        messagePage(
            "chats/${esc(chatId)}/messages?\$top=${top.coerceIn(1, MAX_PAGE_SIZE)}&\$orderby=createdDateTime%20desc" +
                "&\$filter=createdDateTime%20lt%20${formatTime(before)}",
        )

    override suspend fun getMessagesModifiedSince(chatId: String, since: Instant, top: Int): GraphPage<GraphChatMessage> =
        messagePage(
            "chats/${esc(chatId)}/messages?\$top=${top.coerceIn(1, MAX_PAGE_SIZE)}&\$orderby=lastModifiedDateTime%20desc" +
                "&\$filter=lastModifiedDateTime%20gt%20${formatTime(since)}",
        )

    override suspend fun getMessagesPage(nextLink: String): GraphPage<GraphChatMessage> = messagePage(nextLink)

    override suspend fun getMessage(chatId: String, messageId: String): GraphChatMessage =
        getJson("chats/${esc(chatId)}/messages/${esc(messageId)}", GraphChatMessage.serializer())

    override suspend fun sendMessage(chatId: String, message: OutgoingMessage): GraphChatMessage =
        postJson("chats/${esc(chatId)}/messages", messageBody(message, includeEmptyMentions = false), GraphChatMessage.serializer())

    override suspend fun updateMessage(chatId: String, messageId: String, message: OutgoingMessage) {
        sendNoContent("PATCH", "chats/${esc(chatId)}/messages/${esc(messageId)}", messageBody(message, includeEmptyMentions = true))
    }

    override suspend fun softDeleteMessage(myUserId: String, chatId: String, messageId: String) {
        sendNoContent("POST", "users/${esc(myUserId)}/chats/${esc(chatId)}/messages/${esc(messageId)}/softDelete", JsonObject(emptyMap()))
    }

    override suspend fun setReaction(chatId: String, messageId: String, reactionType: String) {
        sendNoContent("POST", "chats/${esc(chatId)}/messages/${esc(messageId)}/setReaction", buildJsonObject { put("reactionType", reactionType) })
    }

    override suspend fun unsetReaction(chatId: String, messageId: String, reactionType: String) {
        sendNoContent("POST", "chats/${esc(chatId)}/messages/${esc(messageId)}/unsetReaction", buildJsonObject { put("reactionType", reactionType) })
    }

    override suspend fun markChatRead(chatId: String, myUserId: String, tenantId: String) {
        val body = buildJsonObject {
            put("user", buildJsonObject {
                put("id", myUserId)
                if (tenantId.isNotEmpty()) put("tenantId", tenantId)
            })
        }
        sendNoContent("POST", "chats/${esc(chatId)}/markChatReadForUser", body)
    }

    override suspend fun getChat(chatId: String): GraphChat = getJson("chats/${esc(chatId)}?\$expand=members", GraphChat.serializer())

    override suspend fun createChat(myUserId: String, otherUserIds: Collection<String>, topic: String?): GraphChat {
        val others = otherUserIds.filter { !it.equals(myUserId, ignoreCase = true) }.distinctBy { it.lowercase() }
        require(others.isNotEmpty()) { "At least one other member is required." }
        val memberIds = listOf(myUserId) + others
        val body = buildJsonObject {
            put("chatType", if (memberIds.size == 2 && topic.isNullOrBlank()) "oneOnOne" else "group")
            if (memberIds.size > 2 && !topic.isNullOrBlank()) put("topic", topic.trim())
            put("members", JsonArray(memberIds.map { id ->
                buildJsonObject {
                    put("@odata.type", "#microsoft.graph.aadUserConversationMember")
                    put("roles", JsonArray(listOf(JsonPrimitive("owner"))))
                    put("user@odata.bind", "https://graph.microsoft.com/v1.0/users('${esc(id)}')")
                }
            }))
        }
        return postJson("chats", body, GraphChat.serializer())
    }

    override suspend fun searchUsers(query: String, top: Int): List<GraphUser> {
        val q = query.replace("\"", "").replace("\\", "").trim()
        if (q.isEmpty()) return emptyList()
        val search = esc("\"displayName:$q\" OR \"mail:$q\" OR \"userPrincipalName:$q\"")
        val path = "users?\$search=$search&\$select=id,displayName,mail,userPrincipalName,jobTitle&\$top=${top.coerceIn(1, 50)}&\$count=true"
        return getJson(path, GraphCollection.serializer(GraphUser.serializer()), mapOf("ConsistencyLevel" to "eventual")).value
    }

    override suspend fun getUserDisplayName(userId: String): String? {
        val request = Request.Builder().url(resolve("users/${esc(userId)}?\$select=id,displayName")).header("Accept", "application/json").get().build()
        transport.execute(request).use { response ->
            if (response.code == 404 || response.code == 403) return null
            ensureSuccess(response)
            val bytes = readLimited(response, 64 * 1024)
            val user = decode(response, bytes, GraphUser.serializer())
            return user.displayName?.trim()?.takeIf { it.isNotEmpty() }
        }
    }

    override suspend fun getPresences(userIds: Collection<String>): List<GraphPresence> {
        val all = ArrayList<GraphPresence>()
        for (chunk in userIds.distinctBy { it.lowercase() }.chunked(MAX_PRESENCE_IDS)) {
            val body = buildJsonObject { put("ids", JsonArray(chunk.map(::JsonPrimitive))) }
            all += postJson("communications/getPresencesByUserId", body, GraphCollection.serializer(GraphPresence.serializer())).value
        }
        return all
    }

    override suspend fun downloadGraphContent(url: String, maxBytes: Long): GraphContent {
        val target = url.toHttpUrlOrNull()
        if (target == null || !transport.isGraphUrl(target)) {
            throw GraphServiceException(400, "invalidContentUrl", "Only Microsoft Graph URLs can be downloaded with the user's token.")
        }
        transport.execute(Request.Builder().url(target).header("Accept", "image/*,*/*").get().build()).use { response ->
            ensureSuccess(response)
            val bytes = readLimited(response, maxBytes)
            return GraphContent(bytes, response.body.contentType()?.let { "${it.type}/${it.subtype}" })
        }
    }

    private suspend fun messagePage(pathOrLink: String): GraphPage<GraphChatMessage> {
        val col = getJson(pathOrLink, GraphCollection.serializer(GraphChatMessage.serializer()))
        return GraphPage(col.value, col.nextLink)
    }

    private fun messageBody(message: OutgoingMessage, includeEmptyMentions: Boolean): JsonObject = buildJsonObject {
        put("body", buildJsonObject { put("contentType", "html"); put("content", message.html) })
        if (message.mentions.isNotEmpty() || includeEmptyMentions) {
            put("mentions", JsonArray(message.mentions.map { m ->
                buildJsonObject {
                    put("id", m.id)
                    put("mentionText", m.mentionText)
                    put("mentioned", buildJsonObject {
                        put("user", buildJsonObject {
                            put("id", m.userId)
                            put("displayName", m.displayName)
                            put("userIdentityType", "aadUser")
                        })
                    })
                }
            }))
        }
    }

    /** Follows every page of [path] (bounded by [maxPages]). */
    suspend fun listAllChats(maxPages: Int = 6, top: Int = MAX_PAGE_SIZE): List<GraphChat> {
        val all = ArrayList<GraphChat>()
        var next: String? = null
        for (i in 0 until maxPages) {
            val page = listChats(next, top)
            all += page.items
            next = page.nextLink ?: break
        }
        return all
    }

    // ---------------- Plumbing ----------------

    /** Relative paths resolve against v1.0; absolute nextLinks must be Graph URLs (prevents token leakage). */
    private fun resolve(pathOrLink: String): HttpUrl {
        val abs = if (pathOrLink.startsWith("http://") || pathOrLink.startsWith("https://")) pathOrLink.toHttpUrlOrNull() else null
        if (abs != null) {
            if (!transport.isGraphUrl(abs)) {
                throw GraphServiceException(400, "invalidNextLink", "Pagination link does not point to Microsoft Graph.")
            }
            return abs
        }
        return transport.baseUrl.resolve(pathOrLink)
            ?: throw GraphServiceException(400, "invalidUrl", "Invalid request path.")
    }

    private suspend fun <T> getJson(pathOrLink: String, serializer: KSerializer<T>, headers: Map<String, String> = emptyMap()): T {
        val builder = Request.Builder().url(resolve(pathOrLink)).header("Accept", "application/json").get()
        headers.forEach { (k, v) -> builder.header(k, v) }
        transport.execute(builder.build()).use { response ->
            ensureSuccess(response)
            return decode(response, readLimited(response, MAX_JSON_BYTES), serializer)
        }
    }

    private suspend fun <T> postJson(path: String, body: JsonElement, serializer: KSerializer<T>): T {
        val request = Request.Builder().url(resolve(path)).header("Accept", "application/json")
            .post(body.toString().toRequestBody(JSON_MEDIA)).build()
        transport.execute(request).use { response ->
            ensureSuccess(response)
            return decode(response, readLimited(response, MAX_JSON_BYTES), serializer)
        }
    }

    /** POST/PATCH with a JSON body where the response has no content (204) or a body that is ignored. */
    private suspend fun sendNoContent(method: String, path: String, body: JsonElement) {
        val requestBody = body.toString().toRequestBody(JSON_MEDIA)
        val request = Request.Builder().url(resolve(path)).header("Accept", "application/json").method(method, requestBody).build()
        transport.execute(request).use { response -> ensureSuccess(response) }
    }

    private fun <T> decode(response: Response, bytes: ByteArray, serializer: KSerializer<T>): T = try {
        json.decodeFromString(serializer, bytes.toString(Charsets.UTF_8))
    } catch (e: SerializationException) {
        throw GraphServiceException(response.code, "invalidResponse", "Microsoft Graph returned an unreadable response.", requestId(response), cause = e)
    }

    private suspend fun ensureSuccess(response: Response) {
        if (response.isSuccessful) return
        var code: String? = null
        var message = "Microsoft Graph returned ${response.code} ${response.message}."
        try {
            val bytes = readLimited(response, 64 * 1024)
            if (bytes.isNotEmpty()) {
                val err = json.decodeFromString(GraphError.serializer(), bytes.toString(Charsets.UTF_8)).error
                code = err?.code
                err?.message?.takeIf { it.isNotBlank() }?.let { message = it }
            }
        } catch (_: SerializationException) {
            // Non-JSON error body; keep the generic message.
        } catch (_: IllegalArgumentException) {
        }
        val retryAfter = response.header("Retry-After")?.trim()?.toLongOrNull()?.times(1000)
        // Log status/code/request id only - never bodies, tokens or message content.
        logger.warn("Graph error ${response.code} $code on ${LogSafe.path(response.request.url)} (request-id ${requestId(response)})")
        throw GraphServiceException(response.code, code, message, requestId(response), retryAfter)
    }

    private fun requestId(response: Response): String? = response.header("request-id")

    private suspend fun readLimited(response: Response, maxBytes: Long): ByteArray = withContext(Dispatchers.IO) {
        val body = response.body
        val declared = body.contentLength()
        if (declared > maxBytes) throw tooLarge(response)
        val source = body.source()
        val buffer = Buffer()
        while (source.read(buffer, 8192) != -1L) {
            if (buffer.size > maxBytes) throw tooLarge(response)
        }
        buffer.readByteArray()
    }

    private fun tooLarge(response: Response) =
        GraphServiceException(413, "contentTooLarge", "Content exceeds the allowed size.", requestId(response))

    companion object {
        const val MAX_PAGE_SIZE = 50
        const val MAX_PRESENCE_IDS = 650
        const val MAX_CONTENT_BYTES = 12L * 1024 * 1024
        private val JSON_MEDIA = "application/json; charset=utf-8".toMediaType()
        private val timeFormat = DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'").withZone(ZoneOffset.UTC)

        internal fun formatTime(t: Instant): String = timeFormat.format(t)

        /** Uri.EscapeDataString: everything except unreserved characters is percent-encoded. */
        internal fun esc(id: String): String =
            URLEncoder.encode(id, "UTF-8").replace("+", "%20").replace("*", "%2A").replace("%7E", "~")
        private const val MAX_JSON_BYTES = 16L * 1024 * 1024
        private const val MAX_PHOTO_BYTES = 4L * 1024 * 1024
        private val json = Json { ignoreUnknownKeys = true }
    }
}
