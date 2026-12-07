import Foundation
import XCTest
import TFCore
@testable import TFStorage

final class CacheProtectorTests: XCTestCase {
    private func makeProtector() throws -> AESGCMCacheProtector {
        try AESGCMCacheProtector(key: AESGCMCacheProtector.generateKey())
    }

    func testRoundTrip() throws {
        let protector = try makeProtector()
        for text in ["", "a", "Xin chào, Việt Nam \u{1F600}", String(repeating: "x", count: 10_000)] {
            let plain = Data(text.utf8)
            let sealed = try protector.protect(plain)
            XCTAssertEqual(sealed.count, 1 + 12 + 16 + plain.count, "layout version|nonce|tag|ciphertext")
            XCTAssertEqual(sealed[0], 1)
            XCTAssertEqual(try protector.unprotect(sealed), plain)
        }
    }

    func testEveryProtectUsesAFreshNonce() throws {
        let protector = try makeProtector()
        let plain = Data("same".utf8)
        XCTAssertNotEqual(try protector.protect(plain), try protector.protect(plain))
    }

    func testCiphertextDoesNotContainThePlaintext() throws {
        let protector = try makeProtector()
        let secret = Data("a very recognizable secret".utf8)
        let sealed = try protector.protect(secret)
        XCTAssertNil(sealed.range(of: secret))
    }

    func testTamperingIsDetectedInEveryRegion() throws {
        let protector = try makeProtector()
        let sealed = try protector.protect(Data("hello world, this is cached".utf8))
        // nonce, tag and ciphertext bytes
        for index in [1, 12, 13, 28, 29, sealed.count - 1] {
            var broken = sealed
            broken[index] ^= 0x01
            XCTAssertThrowsError(try protector.unprotect(broken), "byte \(index)") { error in
                XCTAssertEqual(error as? CacheProtectorError, .authenticationFailed)
            }
        }
    }

    func testMalformedPayloadsAreRejected() throws {
        let protector = try makeProtector()
        XCTAssertThrowsError(try protector.unprotect(Data())) { XCTAssertEqual($0 as? CacheProtectorError, .unsupportedPayload) }
        XCTAssertThrowsError(try protector.unprotect(Data(repeating: 1, count: 20))) { XCTAssertEqual($0 as? CacheProtectorError, .unsupportedPayload) }
        var wrongVersion = try protector.protect(Data("x".utf8))
        wrongVersion[0] = 2
        XCTAssertThrowsError(try protector.unprotect(wrongVersion)) { XCTAssertEqual($0 as? CacheProtectorError, .unsupportedPayload) }
    }

    func testAnotherKeyCannotDecrypt() throws {
        let sealed = try makeProtector().protect(Data("secret".utf8))
        XCTAssertThrowsError(try makeProtector().unprotect(sealed)) { XCTAssertEqual($0 as? CacheProtectorError, .authenticationFailed) }
    }

    func testKeyMustBe256Bits() {
        XCTAssertThrowsError(try AESGCMCacheProtector(key: Data(count: 16))) { XCTAssertEqual($0 as? CacheProtectorError, .invalidKeyLength) }
        XCTAssertEqual(AESGCMCacheProtector.generateKey().count, 32)
    }
}

final class KeyStoreTests: XCTestCase {
    func testInMemoryKeyStore() throws {
        let store = InMemoryKeyStore()
        let a1 = try store.key(for: "a")
        XCTAssertEqual(a1.count, 32)
        XCTAssertEqual(try store.key(for: "a"), a1, "stable per account")
        XCTAssertNotEqual(try store.key(for: "b"), a1, "different per account")
        try store.deleteKey(for: "a")
        XCTAssertNotEqual(try store.key(for: "a"), a1, "a deleted key is gone for good")
    }
}

final class CacheDatabaseTests: XCTestCase {
    private let t = Date(timeIntervalSince1970: 1_700_000_000)
    private var tempDirectories: [URL] = []

    override func tearDown() {
        for url in tempDirectories {
            try? FileManager.default.removeItem(at: url)
        }
        tempDirectories = []
        super.tearDown()
    }

    private func protector(_ keys: InMemoryKeyStore, account: String = "acc") throws -> AESGCMCacheProtector {
        try AESGCMCacheProtector(key: keys.key(for: account))
    }

    private func tempDatabasePath() throws -> String {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("tf-cache-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        tempDirectories.append(dir)
        return dir.appendingPathComponent("cache.sqlite").path
    }

    func testSchemaMatchesDesktopVersion3() throws {
        let db = try CacheDatabase(path: nil, protector: try protector(InMemoryKeyStore()))
        XCTAssertEqual(CacheDatabase.schemaVersion, 3)
        XCTAssertEqual(try db.storedSchemaVersion(), 3)
    }

    func testChatsRoundTripInMemory() throws {
        let db = try CacheDatabase(path: nil, protector: try protector(InMemoryKeyStore()))
        let older = Chat(id: "c-old", kind: .group, topic: "Cũ", lastMessageAt: t)
        let newer = Chat(
            id: "c-new", kind: .oneOnOne, members: [ChatMember(userId: "u", displayName: "Nguyễn An", email: "an@x.io")],
            lastMessageId: "m1", lastMessageAt: t.addingTimeInterval(60), lastMessagePreview: "Chào", lastReadAt: t, isHidden: true)
        let never = Chat(id: "c-never")
        try db.upsertChats([older, newer, never])

        let loaded = try db.loadChats()
        XCTAssertEqual(loaded.map(\.id), ["c-new", "c-old", "c-never"], "newest first, no message last")
        XCTAssertEqual(loaded[0], newer)
        XCTAssertEqual(loaded[1], older)

        var updated = older
        updated.topic = "Mới"
        try db.upsertChats([updated])
        XCTAssertEqual(try db.loadChats().count, 3, "upsert, not insert")
        XCTAssertEqual(try db.loadChats().first { $0.id == "c-old" }?.topic, "Mới")
    }

    func testFileDatabaseSurvivesReopenAndIsEncryptedOnDisk() throws {
        let path = try tempDatabasePath()
        let keys = InMemoryKeyStore()
        let marker = "TopSecretTopicXyz123"
        do {
            let db = try CacheDatabase(path: path, protector: try protector(keys))
            try db.upsertChats([Chat(id: "c1", topic: marker, lastMessageAt: t, lastMessagePreview: "preview-\(marker)")])
            try db.upsertMessages([StoredMessage(chatId: "c1", id: "m1", createdAt: t, modifiedAt: t, payload: Data("body-\(marker)".utf8))])
            try db.setValue("hello", forKey: "k")
        }

        let reopened = try CacheDatabase(path: path, protector: try protector(keys))
        XCTAssertEqual(try reopened.loadChats().first?.topic, marker)
        XCTAssertEqual(try reopened.value(forKey: "k"), "hello")
        XCTAssertEqual(try reopened.storedSchemaVersion(), 3)

        // Chat summaries and message bodies are not readable in any file the database wrote (main file, -wal, -shm).
        let directory = URL(fileURLWithPath: path).deletingLastPathComponent()
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
        XCTAssertFalse(files.isEmpty)
        for file in files {
            let bytes = try Data(contentsOf: file)
            XCTAssertNil(bytes.range(of: Data(marker.utf8)), "\(file.lastPathComponent) must not contain plaintext")
        }
    }

    func testWrongKeyYieldsNoRowsInsteadOfGarbage() throws {
        let path = try tempDatabasePath()
        do {
            let db = try CacheDatabase(path: path, protector: try protector(InMemoryKeyStore()))
            try db.upsertChats([Chat(id: "c1", topic: "x", lastMessageAt: t)])
            try db.upsertMessages([StoredMessage(chatId: "c1", id: "m1", createdAt: t, modifiedAt: t, payload: Data("p".utf8))])
        }
        let other = try CacheDatabase(path: path, protector: try protector(InMemoryKeyStore()))
        XCTAssertTrue(try other.loadChats().isEmpty)
        XCTAssertTrue(try other.loadMessages(chatId: "c1", limit: 10).isEmpty)
    }

    func testMessagesOrderLimitAndBefore() throws {
        let db = try CacheDatabase(path: nil, protector: try protector(InMemoryKeyStore()))
        let messages = (0..<5).map { i in
            StoredMessage(chatId: "c1", id: "m\(i)", createdAt: t.addingTimeInterval(Double(i)), modifiedAt: t.addingTimeInterval(Double(i)),
                          payload: Data("body \(i)".utf8))
        }
        try db.upsertMessages(messages + [StoredMessage(chatId: "c2", id: "other", createdAt: t, modifiedAt: t, payload: Data())])

        let latest = try db.loadMessages(chatId: "c1", limit: 3)
        XCTAssertEqual(latest.map(\.id), ["m2", "m3", "m4"], "newest page, chronological")
        XCTAssertEqual(latest.last?.payload, Data("body 4".utf8))
        let older = try db.loadMessages(chatId: "c1", limit: 10, before: t.addingTimeInterval(2))
        XCTAssertEqual(older.map(\.id), ["m0", "m1"])

        try db.deleteMessage(chatId: "c1", id: "m4")
        XCTAssertEqual(try db.loadMessages(chatId: "c1", limit: 10).count, 4)
        try db.deleteChat(id: "c1")
        XCTAssertTrue(try db.loadMessages(chatId: "c1", limit: 10).isEmpty)
        XCTAssertEqual(try db.loadMessages(chatId: "c2", limit: 10).count, 1)
    }

    func testOlderMessageCopyDoesNotOverwriteNewerOneUnlessStateChanged() throws {
        let db = try CacheDatabase(path: nil, protector: try protector(InMemoryKeyStore()))
        let newer = StoredMessage(chatId: "c", id: "m", createdAt: t, modifiedAt: t.addingTimeInterval(100), state: 0, payload: Data("new".utf8))
        try db.upsertMessages([newer])

        let older = StoredMessage(chatId: "c", id: "m", createdAt: t, modifiedAt: t.addingTimeInterval(50), state: 0, payload: Data("old".utf8))
        try db.upsertMessages([older])
        XCTAssertEqual(try db.loadMessages(chatId: "c", limit: 5).first?.payload, Data("new".utf8))

        let stateChange = StoredMessage(chatId: "c", id: "m", createdAt: t, modifiedAt: t.addingTimeInterval(50), state: 2, payload: Data("failed".utf8))
        try db.upsertMessages([stateChange])
        let stored = try XCTUnwrap(try db.loadMessages(chatId: "c", limit: 5).first)
        XCTAssertEqual(stored.payload, Data("failed".utf8))
        XCTAssertEqual(stored.state, 2)
    }

    func testKeyValue() throws {
        let db = try CacheDatabase(path: nil, protector: try protector(InMemoryKeyStore()))
        XCTAssertNil(try db.value(forKey: "missing"))
        try db.setValue("1", forKey: "k")
        try db.setValue("2", forKey: "k")
        XCTAssertEqual(try db.value(forKey: "k"), "2")
        try db.setValue(nil, forKey: "k")
        XCTAssertNil(try db.value(forKey: "k"))
    }

    func testCacheLocationHashesTheAccountId() throws {
        let path = try CacheLocation.databasePath(accountId: "user.id-tenant", appGroup: nil)
        defer { try? CacheLocation.deleteDatabase(accountId: "user.id-tenant", appGroup: nil) }
        XCTAssertFalse(path.contains("user.id-tenant"))
        XCTAssertTrue(path.hasSuffix("cache.sqlite"))
        XCTAssertNotEqual(path, try CacheLocation.databasePath(accountId: "other", appGroup: nil))
        defer { try? CacheLocation.deleteDatabase(accountId: "other", appGroup: nil) }
    }
}
