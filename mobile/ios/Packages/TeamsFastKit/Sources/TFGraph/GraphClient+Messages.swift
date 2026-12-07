import Foundation
import TFCore

/// Message, reaction, read-state, chat creation, people and presence calls (ports of the matching GraphClient.cs methods).
/// Every endpoint is documented in GRAPH_API_MATRIX.md.
extension GraphClient {
    // MARK: Messages

    /// Newest messages: `GET /chats/{id}/messages?$top=50&$orderby=createdDateTime desc` - Chat.Read.
    public func latestMessages(chatId: String, top: Int = GraphClient.maxPageSize) async throws -> GraphPage<GraphChatMessage> {
        try await messagePage("chats/\(Self.esc(chatId))/messages?$top=\(Self.clampTop(top))&$orderby=createdDateTime%20desc")
    }

    /// Older history: `$orderby=createdDateTime desc` with `$filter=createdDateTime lt {before}` (createdDateTime supports `lt` only).
    public func messages(chatId: String, before: Date, top: Int = GraphClient.maxPageSize) async throws -> GraphPage<GraphChatMessage> {
        try await messagePage(
            "chats/\(Self.esc(chatId))/messages?$top=\(Self.clampTop(top))&$orderby=createdDateTime%20desc&$filter=createdDateTime%20lt%20\(Self.formatTime(before))")
    }

    /// Incremental changes (new, edited, deleted, reactions): `$orderby=lastModifiedDateTime desc` with `$filter=lastModifiedDateTime gt {since}`.
    public func messages(chatId: String, modifiedSince: Date, top: Int = GraphClient.maxPageSize) async throws -> GraphPage<GraphChatMessage> {
        try await messagePage(
            "chats/\(Self.esc(chatId))/messages?$top=\(Self.clampTop(top))&$orderby=lastModifiedDateTime%20desc&$filter=lastModifiedDateTime%20gt%20\(Self.formatTime(modifiedSince))")
    }

    /// Follows an `@odata.nextLink` of a message collection.
    public func messagesPage(nextLink: String) async throws -> GraphPage<GraphChatMessage> {
        try await messagePage(nextLink)
    }

    /// `GET /chats/{id}/messages/{id}` - Chat.Read.
    public func message(chatId: String, messageId: String) async throws -> GraphChatMessage {
        try await getJSON("chats/\(Self.esc(chatId))/messages/\(Self.esc(messageId))", as: GraphChatMessage.self)
    }

    /// `POST /chats/{id}/messages` - ChatMessage.Send / Chat.ReadWrite. The body is HTML; mentions are `<at id>` tags plus the mentions array.
    public func sendMessage(chatId: String, message: OutgoingMessage) async throws -> GraphChatMessage {
        let body = SendMessageRequest(
            body: GraphItemBody(contentType: "html", content: message.html),
            mentions: Self.toMentions(message))
        return try await post("chats/\(Self.esc(chatId))/messages", body: body, as: GraphChatMessage.self)
    }

    /// `PATCH /chats/{id}/messages/{id}` - Chat.ReadWrite. Only the sender may edit. 204 No Content.
    public func updateMessage(chatId: String, messageId: String, message: OutgoingMessage) async throws {
        let body = UpdateMessageRequest(
            body: GraphItemBody(contentType: "html", content: message.html),
            mentions: Self.toMentions(message) ?? [])
        try await sendNoContent("chats/\(Self.esc(chatId))/messages/\(Self.esc(messageId))", method: "PATCH", body: body)
    }

    /// `POST /users/{userId}/chats/{chatId}/messages/{id}/softDelete` - Chat.ReadWrite.
    public func softDeleteMessage(userId: String, chatId: String, messageId: String) async throws {
        try await sendNoContent(
            "users/\(Self.esc(userId))/chats/\(Self.esc(chatId))/messages/\(Self.esc(messageId))/softDelete", method: "POST", body: EmptyRequest())
    }

    /// `POST /chats/{id}/messages/{id}/setReaction` - reactionType is a Unicode emoji.
    public func setReaction(chatId: String, messageId: String, reactionType: String) async throws {
        try await sendNoContent(
            "chats/\(Self.esc(chatId))/messages/\(Self.esc(messageId))/setReaction", method: "POST", body: ReactionRequest(reactionType: reactionType))
    }

    /// `POST /chats/{id}/messages/{id}/unsetReaction`.
    public func unsetReaction(chatId: String, messageId: String, reactionType: String) async throws {
        try await sendNoContent(
            "chats/\(Self.esc(chatId))/messages/\(Self.esc(messageId))/unsetReaction", method: "POST", body: ReactionRequest(reactionType: reactionType))
    }

    // MARK: Chats

    /// `GET /chats/{id}?$expand=members` - Chat.ReadBasic.
    public func chat(id: String) async throws -> GraphChat {
        try await getJSON("chats/\(Self.esc(id))?$expand=members", as: GraphChat.self)
    }

    /// `POST /chats/{id}/markChatReadForUser` - Chat.ReadWrite.
    public func markChatRead(chatId: String, userId: String, tenantId: String) async throws {
        try await sendNoContent(
            "chats/\(Self.esc(chatId))/markChatReadForUser", method: "POST",
            body: MarkChatReadRequest(user: TeamworkUserIdentity(id: userId, tenantId: tenantId)))
    }

    /// `POST /chats` - Chat.Create / Chat.ReadWrite. A oneOnOne request returns the existing chat if there is one.
    public func createChat(myUserId: String, otherUserIds: [String], topic: String?) async throws -> GraphChat {
        var others: [String] = []
        for id in otherUserIds where id.lowercased() != myUserId.lowercased() && !others.contains(where: { $0.lowercased() == id.lowercased() }) {
            others.append(id)
        }
        guard !others.isEmpty else {
            throw GraphServiceError(statusCode: 400, code: "noMembers", message: "At least one other member is required.")
        }

        let members = ([myUserId] + others).map { CreateChatMember(userBind: "https://graph.microsoft.com/v1.0/users('\(Self.esc($0))')") }
        let trimmedTopic = topic.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) } ?? ""
        let oneOnOne = members.count == 2 && trimmedTopic.isEmpty
        let body = CreateChatRequest(
            chatType: oneOnOne ? "oneOnOne" : "group",
            topic: members.count > 2 && !trimmedTopic.isEmpty ? trimmedTopic : nil,
            members: members)
        return try await post("chats", body: body, as: GraphChat.self)
    }

    // MARK: People and presence

    /// `GET /users/{id}?$select=id,displayName` - User.ReadBasic.All. Nil when the user is not found or the scope is not consented (404/403).
    public func userDisplayName(userId: String) async throws -> String? {
        let url = try Self.resolveURL("users/\(Self.esc(userId))?$select=id,displayName")
        let response = try await execute(makeRequest(url: url))
        if response.status == 404 || response.status == 403 { return nil }
        try Self.ensureSuccess(response)
        guard response.body.count <= 64 * 1024,
              let user = try? GraphJSON.makeDecoder().decode(GraphUser.self, from: response.body),
              let name = user.displayName, !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return name.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// `GET /users?$search` - User.ReadBasic.All. Requires `ConsistencyLevel: eventual`.
    public func searchUsers(query: String, top: Int = 15) async throws -> [GraphUser] {
        let cleaned = query
            .replacingOccurrences(of: "\"", with: "")
            .replacingOccurrences(of: "\\", with: "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if cleaned.isEmpty { return [] }

        let search = Self.esc("\"displayName:\(cleaned)\" OR \"mail:\(cleaned)\" OR \"userPrincipalName:\(cleaned)\"")
        let path = "users?$search=\(search)&$select=id,displayName,mail,userPrincipalName,jobTitle&$top=\(Self.clampTop(top))&$count=true"
        let page = try await getJSON(path, as: GraphCollection<GraphUser>.self, headers: ["ConsistencyLevel": "eventual"])
        return page.value
    }

    /// `POST /communications/getPresencesByUserId` - Presence.Read.All. Up to 650 ids per request.
    public func presences(userIds: [String]) async throws -> [GraphPresence] {
        var seen = Set<String>()
        let unique = userIds.filter { seen.insert($0.lowercased()).inserted }
        var all: [GraphPresence] = []
        var start = 0
        while start < unique.count {
            let chunk = Array(unique[start..<min(start + 650, unique.count)])
            let result = try await post("communications/getPresencesByUserId", body: PresenceIdsRequest(ids: chunk), as: GraphCollection<GraphPresence>.self)
            all.append(contentsOf: result.value)
            start += 650
        }
        return all
    }

    // MARK: Helpers

    private func messagePage(_ pathOrLink: String) async throws -> GraphPage<GraphChatMessage> {
        let page = try await getJSON(pathOrLink, as: GraphCollection<GraphChatMessage>.self)
        return GraphPage(items: page.value, nextLink: page.nextLink)
    }

    private func post<Body: Encodable, Response: Decodable>(_ path: String, body: Body, as type: Response.Type) async throws -> Response {
        let url = try Self.resolveURL(path)
        let response = try await execute(makeRequest(url: url, method: "POST", body: try Self.encode(body)))
        try Self.ensureSuccess(response)
        do {
            return try GraphJSON.makeDecoder().decode(type, from: response.body)
        } catch {
            throw GraphServiceError(
                statusCode: response.status, code: "invalidResponse",
                message: "Microsoft Graph returned a response the app could not read.", requestId: Self.requestId(response))
        }
    }

    private func sendNoContent<Body: Encodable>(_ path: String, method: String, body: Body) async throws {
        let url = try Self.resolveURL(path)
        let response = try await execute(makeRequest(url: url, method: method, body: try Self.encode(body)))
        try Self.ensureSuccess(response)
    }

    private static func encode<Body: Encodable>(_ body: Body) throws -> Data {
        try JSONEncoder().encode(body)
    }

    private static func toMentions(_ message: OutgoingMessage) -> [GraphChatMessageMention]? {
        if message.mentions.isEmpty { return nil }
        return message.mentions.map {
            GraphChatMessageMention(
                id: $0.id,
                mentionText: $0.mentionText,
                mentioned: GraphMentionedIdentitySet(user: GraphIdentity(id: $0.userId, displayName: $0.displayName, userIdentityType: "aadUser")))
        }
    }

    private static func clampTop(_ top: Int) -> Int {
        min(max(top, 1), GraphClient.maxPageSize)
    }

    /// `Uri.EscapeDataString`: everything except unreserved characters is percent-encoded.
    static func esc(_ value: String) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-._~")
        return value.addingPercentEncoding(withAllowedCharacters: allowed) ?? value
    }

    /// `yyyy-MM-dd'T'HH:mm:ss.fff'Z'` in UTC.
    static func formatTime(_ date: Date) -> String {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter.string(from: date)
    }
}
