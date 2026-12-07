import Foundation
import GRDB
import TFCore

/// Per-chat sync bookkeeping stored next to the chat row (port of ChatSyncState).
public struct ChatSyncState: Equatable, Sendable {
    /// The newest `lastModifiedDateTime` seen; the next poll asks for changes after it.
    public var cursor: Date?
    public var hasMoreHistory: Bool
    public var oldestLoaded: Date?

    public init(cursor: Date? = nil, hasMoreHistory: Bool = true, oldestLoaded: Date? = nil) {
        self.cursor = cursor
        self.hasMoreHistory = hasMoreHistory
        self.oldestLoaded = oldestLoaded
    }
}

/// Typed message cache on top of the encrypted `messages` table: the whole `ChatMessage` is one AES-GCM payload, the ids and the
/// timestamps needed for ordering stay in clear (as on the desktop).
extension CacheDatabase {
    public static let maxIdsPerQuery = 400

    private static func encoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(Int64((date.timeIntervalSince1970 * 1000).rounded()))
        }
        return encoder
    }

    private static func decoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let millis = try container.decode(Int64.self)
            return Date(timeIntervalSince1970: Double(millis) / 1000)
        }
        return decoder
    }

    private func stored(_ message: ChatMessage) throws -> StoredMessage {
        StoredMessage(
            chatId: message.chatId, id: message.id, clientId: message.clientId,
            createdAt: message.createdAt, modifiedAt: message.lastModifiedAt, state: message.state.rawValue,
            payload: try Self.encoder().encode(message))
    }

    private func message(from row: StoredMessage) -> ChatMessage? {
        guard var message = try? Self.decoder().decode(ChatMessage.self, from: row.payload) else { return nil }
        message.state = MessageState(rawValue: row.state) ?? message.state
        return message
    }

    /// Newest-first page of cached messages, returned in chronological order.
    public func loadChatMessages(chatId: String, limit: Int, before: Date? = nil) throws -> [ChatMessage] {
        try loadMessages(chatId: chatId, limit: limit, before: before).compactMap { message(from: $0) }
    }

    public func upsertChatMessages(_ messages: [ChatMessage]) throws {
        try upsertMessages(try messages.map { try stored($0) })
    }

    public func deleteChatMessage(chatId: String, id: String) throws {
        try deleteMessage(chatId: chatId, id: id)
    }

    /// The cached copies of the given messages of one chat, by id (ids that are not cached are absent).
    public func chatMessages(chatId: String, ids: [String]) throws -> [String: ChatMessage] {
        var result: [String: ChatMessage] = [:]
        var unique: [String] = []
        var seen = Set<String>()
        for id in ids where seen.insert(id).inserted {
            unique.append(id)
        }

        var start = 0
        while start < unique.count {
            let batch = Array(unique[start..<min(start + Self.maxIdsPerQuery, unique.count)])
            start += Self.maxIdsPerQuery
            let marks = Array(repeating: "?", count: batch.count).joined(separator: ",")
            let sql = "SELECT id, client_id, created_at, modified_at, state, payload FROM messages WHERE chat_id = ? AND id IN (\(marks))"
            let rows: [(String, String?, Int64, Int64, Int, Data)] = try queue.read { db -> [(String, String?, Int64, Int64, Int, Data)] in
                var arguments: [DatabaseValueConvertible?] = [chatId]
                for id in batch {
                    arguments.append(id)
                }
                return try Row.fetchAll(db, sql: sql, arguments: StatementArguments(arguments)).map { row in
                    let id: String = row[0]
                    let clientId: String? = row[1]
                    let created: Int64 = row[2]
                    let modified: Int64 = row[3]
                    let state: Int = row[4]
                    let payload: Data = row[5]
                    return (id, clientId, created, modified, state, payload)
                }
            }
            for (id, clientId, created, modified, state, payload) in rows {
                guard let plain = try? protector.unprotect(payload) else { continue }
                let row = StoredMessage(
                    chatId: chatId, id: id, clientId: clientId,
                    createdAt: Self.date(created), modifiedAt: Self.date(modified), state: state, payload: plain)
                if let decoded = message(from: row) {
                    result[id] = decoded
                }
            }
        }
        return result
    }

    /// Local (pending / failed) messages, used for reconciliation and to fail interrupted sends after a restart.
    public func loadUnconfirmedMessages() throws -> [ChatMessage] {
        let rows: [(String, String?, Int64, Int64, Int, Data, String)] = try queue.read { db -> [(String, String?, Int64, Int64, Int, Data, String)] in
            try Row.fetchAll(
                db, sql: "SELECT id, client_id, created_at, modified_at, state, payload, chat_id FROM messages WHERE state <> 0 ORDER BY created_at"
            ).map { row in
                let id: String = row[0]
                let clientId: String? = row[1]
                let created: Int64 = row[2]
                let modified: Int64 = row[3]
                let state: Int = row[4]
                let payload: Data = row[5]
                let chatId: String = row[6]
                return (id, clientId, created, modified, state, payload, chatId)
            }
        }
        var result: [ChatMessage] = []
        for (id, clientId, created, modified, state, payload, chatId) in rows {
            guard let plain = try? protector.unprotect(payload) else { continue }
            let row = StoredMessage(
                chatId: chatId, id: id, clientId: clientId,
                createdAt: Self.date(created), modifiedAt: Self.date(modified), state: state, payload: plain)
            if let decoded = message(from: row) {
                result.append(decoded)
            }
        }
        return result
    }

    /// Keeps only the newest `keep` confirmed messages of a chat (bounded cache). Returns the number of rows removed.
    @discardableResult
    public func pruneMessages(chatId: String, keep: Int) throws -> Int {
        try queue.write { db -> Int in
            try db.execute(
                sql: """
                DELETE FROM messages WHERE chat_id = ? AND state = 0 AND id NOT IN (
                    SELECT id FROM messages WHERE chat_id = ? ORDER BY created_at DESC LIMIT ?)
                """,
                arguments: [chatId, chatId, keep])
            let removed = db.changesCount
            if removed > 0 {
                try db.execute(
                    sql: "UPDATE chats SET has_more = 1, oldest_loaded = (SELECT MIN(created_at) FROM messages WHERE chat_id = ?) WHERE id = ?",
                    arguments: [chatId, chatId])
            }
            return removed
        }
    }

    public func countMessages(chatId: String) throws -> Int {
        try queue.read { db in
            try Int.fetchOne(db, sql: "SELECT COUNT(*) FROM messages WHERE chat_id = ?", arguments: [chatId]) ?? 0
        }
    }

    // MARK: Sync state

    public func syncState(chatId: String) throws -> ChatSyncState {
        try queue.read { db -> ChatSyncState in
            guard let row = try Row.fetchOne(
                db, sql: "SELECT sync_cursor, has_more, oldest_loaded FROM chats WHERE id = ?", arguments: [chatId]) else {
                return ChatSyncState()
            }
            let cursor: Int64? = row[0]
            let hasMore: Int = row[1]
            let oldest: Int64? = row[2]
            return ChatSyncState(
                cursor: cursor.map { Self.date($0) }, hasMoreHistory: hasMore != 0, oldestLoaded: oldest.map { Self.date($0) })
        }
    }

    /// Needs the chat row to exist (`upsertChats` first); a missing row is ignored.
    public func setSyncState(_ state: ChatSyncState, chatId: String) throws {
        try queue.write { db in
            try db.execute(
                sql: "UPDATE chats SET sync_cursor = ?, has_more = ?, oldest_loaded = ? WHERE id = ?",
                arguments: [state.cursor.map { Self.millis($0) }, state.hasMoreHistory ? 1 : 0, state.oldestLoaded.map { Self.millis($0) }, chatId])
        }
    }
}
