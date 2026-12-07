import CryptoKit
import Foundation
import GRDB
import TFCore

/// A cached message row. The domain message model arrives with the chat view (M2); the cache stores it as an opaque, encrypted payload
/// next to the clear columns needed for ordering (ids and timestamps, as on the desktop).
public struct StoredMessage: Sendable, Equatable {
    public var chatId: String
    public var id: String
    public var clientId: String?
    public var createdAt: Date
    public var modifiedAt: Date
    public var state: Int
    public var payload: Data

    public init(chatId: String, id: String, clientId: String? = nil, createdAt: Date, modifiedAt: Date, state: Int = 0, payload: Data) {
        self.chatId = chatId
        self.id = id
        self.clientId = clientId
        self.createdAt = createdAt
        self.modifiedAt = modifiedAt
        self.state = state
        self.payload = payload
    }
}

/// Per-account local cache (port of CacheDatabase.cs). One SQLite file per account. Chat summaries and message payloads are encrypted
/// with `CacheProtector` (AES-GCM); only ids and timestamps needed for ordering are stored in clear.
public final class CacheDatabase: Sendable {
    /// The desktop schema, migration by migration. `PRAGMA user_version` holds the number applied.
    static let migrations: [String] = [
        // v1
        """
        CREATE TABLE IF NOT EXISTS chats (
            id TEXT PRIMARY KEY,
            last_message_at INTEGER,
            favorite INTEGER NOT NULL DEFAULT 0,
            sync_cursor INTEGER,
            oldest_loaded INTEGER,
            has_more INTEGER NOT NULL DEFAULT 1,
            payload BLOB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_chats_last ON chats(last_message_at DESC);
        CREATE TABLE IF NOT EXISTS messages (
            chat_id TEXT NOT NULL,
            id TEXT NOT NULL,
            client_id TEXT,
            created_at INTEGER NOT NULL,
            modified_at INTEGER NOT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            payload BLOB NOT NULL,
            PRIMARY KEY (chat_id, id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_messages_chat_created ON messages(chat_id, created_at DESC);
        CREATE TABLE IF NOT EXISTS kv (
            key TEXT PRIMARY KEY,
            value TEXT
        );
        """,
        // v2: chat folders (TeamsFast-local). Not used by the mobile apps yet; kept so the schema stays identical to the desktop.
        """
        CREATE TABLE IF NOT EXISTS folders (
            id TEXT PRIMARY KEY,
            sort_order INTEGER NOT NULL,
            collapsed INTEGER NOT NULL DEFAULT 0,
            payload BLOB
        );
        CREATE TABLE IF NOT EXISTS chat_folders (
            chat_id TEXT PRIMARY KEY,
            folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_chat_folders_folder ON chat_folders(folder_id);
        INSERT OR IGNORE INTO folders (id, sort_order, collapsed, payload) VALUES ('favorites', 0, 0, NULL);
        INSERT OR IGNORE INTO chat_folders (chat_id, folder_id) SELECT id, 'favorites' FROM chats WHERE favorite <> 0;
        UPDATE chats SET favorite = 0;
        """,
        // v3: folder auto-assign rules.
        """
        ALTER TABLE folders ADD COLUMN rules BLOB;
        """,
    ]

    public static var schemaVersion: Int { migrations.count }

    let queue: DatabaseQueue
    let protector: CacheProtector

    /// - Parameter path: database file path, or nil for an in-memory cache (tests, dev preview).
    public init(path: String?, protector: CacheProtector) throws {
        self.protector = protector
        var configuration = GRDB.Configuration()
        configuration.busyMode = .timeout(5)
        if let path {
            let directory = (path as NSString).deletingLastPathComponent
            if !directory.isEmpty {
                try FileManager.default.createDirectory(atPath: directory, withIntermediateDirectories: true)
            }
            queue = try DatabaseQueue(path: path, configuration: configuration)
            // WAL lets the notification extension read while the app writes.
            try queue.writeWithoutTransaction { db in
                _ = try String.fetchOne(db, sql: "PRAGMA journal_mode=WAL")
            }
        } else {
            queue = try DatabaseQueue(configuration: configuration)
        }
        try migrate()
    }

    /// Schema version stored in the file (`PRAGMA user_version`).
    public func storedSchemaVersion() throws -> Int {
        try queue.read { db in
            try Int.fetchOne(db, sql: "PRAGMA user_version") ?? 0
        }
    }

    private func migrate() throws {
        try queue.write { db in
            let version = try Int.fetchOne(db, sql: "PRAGMA user_version") ?? 0
            if version < Self.migrations.count {
                for index in version..<Self.migrations.count {
                    try db.execute(sql: Self.migrations[index])
                    try db.execute(sql: "PRAGMA user_version = \(index + 1)")
                }
            }
        }
    }

    // MARK: Chats

    /// Cached chats, newest message first. Rows that cannot be decrypted or decoded are skipped (key rotated, corrupt row).
    public func loadChats() throws -> [Chat] {
        let payloads: [Data] = try queue.read { db in
            try Row.fetchAll(db, sql: "SELECT payload FROM chats ORDER BY last_message_at DESC").map { row in
                let data: Data = row[0]
                return data
            }
        }
        var chats: [Chat] = []
        for payload in payloads {
            if let chat = decode(Chat.self, from: payload) {
                chats.append(chat)
            }
        }
        return chats
    }

    public func upsertChats(_ chats: [Chat]) throws {
        if chats.isEmpty { return }
        let rows: [(String, Int64?, Data)] = try chats.map { chat in
            (chat.id, chat.lastMessageAt.map(Self.millis), try encode(chat))
        }
        try queue.write { db in
            for (id, at, payload) in rows {
                try db.execute(
                    sql: """
                    INSERT INTO chats (id, last_message_at, payload) VALUES (?, ?, ?)
                    ON CONFLICT(id) DO UPDATE SET last_message_at = excluded.last_message_at, payload = excluded.payload
                    """,
                    arguments: [id, at, payload])
            }
        }
    }

    public func deleteChat(id: String) throws {
        try queue.write { db in
            try db.execute(sql: "DELETE FROM messages WHERE chat_id = ?", arguments: [id])
            try db.execute(sql: "DELETE FROM chats WHERE id = ?", arguments: [id])
        }
    }

    // MARK: Messages

    /// Newest-first page of cached messages, returned in chronological order.
    public func loadMessages(chatId: String, limit: Int, before: Date? = nil) throws -> [StoredMessage] {
        let rows: [(String, String?, Int64, Int64, Int, Data)] = try queue.read { db in
            let sql: String
            let arguments: StatementArguments
            if let before {
                sql = "SELECT id, client_id, created_at, modified_at, state, payload FROM messages WHERE chat_id = ? AND created_at < ? ORDER BY created_at DESC LIMIT ?"
                arguments = [chatId, Self.millis(before), limit]
            } else {
                sql = "SELECT id, client_id, created_at, modified_at, state, payload FROM messages WHERE chat_id = ? ORDER BY created_at DESC LIMIT ?"
                arguments = [chatId, limit]
            }
            return try Row.fetchAll(db, sql: sql, arguments: arguments).map { row in
                let id: String = row[0]
                let clientId: String? = row[1]
                let created: Int64 = row[2]
                let modified: Int64 = row[3]
                let state: Int = row[4]
                let payload: Data = row[5]
                return (id, clientId, created, modified, state, payload)
            }
        }

        var messages: [StoredMessage] = []
        for (id, clientId, created, modified, state, payload) in rows {
            guard let plain = try? protector.unprotect(payload) else { continue }
            messages.append(StoredMessage(
                chatId: chatId, id: id, clientId: clientId,
                createdAt: Self.date(created), modifiedAt: Self.date(modified), state: state, payload: plain))
        }
        messages.reverse()
        return messages
    }

    /// Inserts or updates messages. An older copy never overwrites a newer one unless its state changed.
    public func upsertMessages(_ messages: [StoredMessage]) throws {
        if messages.isEmpty { return }
        let rows: [(StoredMessage, Data)] = try messages.map { ($0, try protector.protect($0.payload)) }
        try queue.write { db in
            for (message, payload) in rows {
                try db.execute(
                    sql: """
                    INSERT INTO messages (chat_id, id, client_id, created_at, modified_at, state, payload)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    ON CONFLICT(chat_id, id) DO UPDATE SET
                        client_id = excluded.client_id, created_at = excluded.created_at, modified_at = excluded.modified_at,
                        state = excluded.state, payload = excluded.payload
                    WHERE excluded.modified_at >= messages.modified_at OR excluded.state <> messages.state
                    """,
                    arguments: [
                        message.chatId, message.id, message.clientId,
                        Self.millis(message.createdAt), Self.millis(message.modifiedAt), message.state, payload,
                    ])
            }
        }
    }

    public func deleteMessage(chatId: String, id: String) throws {
        try queue.write { db in
            try db.execute(sql: "DELETE FROM messages WHERE chat_id = ? AND id = ?", arguments: [chatId, id])
        }
    }

    // MARK: Key-value

    public func value(forKey key: String) throws -> String? {
        try queue.read { db in
            try String.fetchOne(db, sql: "SELECT value FROM kv WHERE key = ?", arguments: [key])
        }
    }

    public func setValue(_ value: String?, forKey key: String) throws {
        try queue.write { db in
            if let value {
                try db.execute(
                    sql: "INSERT INTO kv (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                    arguments: [key, value])
            } else {
                try db.execute(sql: "DELETE FROM kv WHERE key = ?", arguments: [key])
            }
        }
    }

    // MARK: Encoding

    private func encode<T: Encodable>(_ value: T) throws -> Data {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .millisecondsSince1970
        return try protector.protect(try encoder.encode(value))
    }

    private func decode<T: Decodable>(_ type: T.Type, from payload: Data) -> T? {
        guard let plain = try? protector.unprotect(payload) else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .millisecondsSince1970
        return try? decoder.decode(type, from: plain)
    }

    static func millis(_ date: Date) -> Int64 {
        Int64((date.timeIntervalSince1970 * 1000).rounded())
    }

    static func date(_ millis: Int64) -> Date {
        Date(timeIntervalSince1970: Double(millis) / 1000)
    }
}

/// Where an account's database file lives.
public enum CacheLocation {
    /// `<container>/TeamsFast/<hash of account id>/cache.sqlite`. The container is the App Group directory when the entitlement is
    /// available (so the notification extension can read it), else Application Support. The account id is hashed so no identifier
    /// appears in the path.
    public static func databasePath(accountId: String, appGroup: String?, fileManager: FileManager = .default) throws -> String {
        var base: URL?
        if let appGroup {
            base = fileManager.containerURL(forSecurityApplicationGroupIdentifier: appGroup)
        }
        if base == nil {
            base = try fileManager.url(for: .applicationSupportDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        }
        let directory = base!
            .appendingPathComponent("TeamsFast", isDirectory: true)
            .appendingPathComponent(hash(accountId), isDirectory: true)
        try fileManager.createDirectory(at: directory, withIntermediateDirectories: true)
        return directory.appendingPathComponent("cache.sqlite").path
    }

    /// Deletes the account's database files (sign-out wipe).
    public static func deleteDatabase(accountId: String, appGroup: String?, fileManager: FileManager = .default) throws {
        let path = try databasePath(accountId: accountId, appGroup: appGroup, fileManager: fileManager)
        let directory = (path as NSString).deletingLastPathComponent
        if fileManager.fileExists(atPath: directory) {
            try fileManager.removeItem(atPath: directory)
        }
    }

    static func hash(_ accountId: String) -> String {
        let digest = SHA256.hash(data: Data(accountId.utf8))
        return digest.prefix(16).map { String(format: "%02x", $0) }.joined()
    }
}
