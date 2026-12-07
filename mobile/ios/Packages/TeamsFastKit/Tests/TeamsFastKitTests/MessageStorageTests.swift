import Foundation
import XCTest
import TFCore
@testable import TFStorage

final class MessageStorageTests: XCTestCase {
    private let t0 = Date(timeIntervalSince1970: 1_700_000_000)

    private func makeCache(path: String? = nil) throws -> CacheDatabase {
        try CacheDatabase(path: path, protector: try AESGCMCacheProtector(key: AESGCMCacheProtector.generateKey()))
    }

    private func message(_ id: String, at offset: TimeInterval, chat: String = "c", body: String = "<p>x</p>", state: MessageState = .sent) -> ChatMessage {
        ChatMessage(
            id: id, chatId: chat, state: state, fromUserId: "u", createdAt: t0.addingTimeInterval(offset),
            lastModifiedAt: t0.addingTimeInterval(offset), bodyContent: body)
    }

    func testMessagesRoundTripInChronologicalOrderWithMillisecondDates() throws {
        let cache = try makeCache()
        let withFraction = ChatMessage(
            id: "m2", chatId: "c", createdAt: ChatMessage.round(Date(timeIntervalSince1970: 1_700_000_005.123)),
            bodyContent: "<p>Xin chào \u{1F600}</p>",
            reactions: [MessageReaction(reactionType: "\u{1F44D}", userId: "u2", createdAt: ChatMessage.round(t0))],
            mentions: [MessageMention(id: 0, text: "An", userId: "u1")])
        try cache.upsertChatMessages([withFraction, message("m1", at: 0), message("m3", at: 10)])

        let loaded = try cache.loadChatMessages(chatId: "c", limit: 10)

        XCTAssertEqual(loaded.map(\.id), ["m1", "m2", "m3"])
        XCTAssertEqual(loaded[1], withFraction)
        XCTAssertTrue(loaded[1].contentEquals(withFraction))
        XCTAssertEqual(try cache.loadChatMessages(chatId: "c", limit: 2).map(\.id), ["m2", "m3"], "the newest page")
        XCTAssertEqual(try cache.loadChatMessages(chatId: "c", limit: 10, before: loaded[1].createdAt).map(\.id), ["m1"])
        XCTAssertTrue(try cache.loadChatMessages(chatId: "other", limit: 10).isEmpty)
    }

    func testMessageBodiesAreEncryptedOnDisk() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("tf-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let path = directory.appendingPathComponent("cache.sqlite").path
        let secret = "ZXQ-recognizable-message-text"
        do {
            let cache = try makeCache(path: path)
            try cache.upsertChatMessages([message("m1", at: 0, body: "<p>\(secret)</p>")])
            XCTAssertEqual(try cache.loadChatMessages(chatId: "c", limit: 5).first?.bodyContent, "<p>\(secret)</p>")
        }

        for suffix in ["", "-wal"] {
            let url = URL(fileURLWithPath: path + suffix)
            guard let data = try? Data(contentsOf: url) else { continue }
            XCTAssertNil(data.range(of: Data(secret.utf8)), "plaintext found in cache.sqlite\(suffix)")
        }
    }

    func testOlderCopyNeverOverwritesNewerUnlessStateChanged() throws {
        let cache = try makeCache()
        var newer = message("m1", at: 0, body: "<p>new</p>")
        newer.lastModifiedAt = t0.addingTimeInterval(50)
        try cache.upsertChatMessages([newer])
        try cache.upsertChatMessages([message("m1", at: 0, body: "<p>old</p>")])
        XCTAssertEqual(try cache.loadChatMessages(chatId: "c", limit: 1).first?.bodyContent, "<p>new</p>")

        var failed = newer
        failed.state = .failed
        try cache.upsertChatMessages([failed])
        XCTAssertEqual(try cache.loadChatMessages(chatId: "c", limit: 1).first?.state, .failed)
    }

    func testBatchLookupByIdAndUnconfirmedMessages() throws {
        let cache = try makeCache()
        let local = ChatMessage(id: "local:a", chatId: "c", clientId: "a", state: .failed, createdAt: t0, errorMessage: "boom")
        try cache.upsertChatMessages([message("m1", at: 1), message("m2", at: 2), local])

        let found = try cache.chatMessages(chatId: "c", ids: ["m2", "m2", "nope", "local:a"])
        XCTAssertEqual(Set(found.keys), ["m2", "local:a"])
        XCTAssertEqual(try cache.chatMessages(chatId: "c", ids: []).count, 0)
        let many = (0..<1000).map { "id\($0)" }
        XCTAssertEqual(try cache.chatMessages(chatId: "c", ids: many).count, 0, "more ids than one SQL statement takes")

        let unconfirmed = try cache.loadUnconfirmedMessages()
        XCTAssertEqual(unconfirmed.map(\.id), ["local:a"])
        XCTAssertEqual(unconfirmed.first?.errorMessage, "boom")
        try cache.deleteChatMessage(chatId: "c", id: "local:a")
        XCTAssertTrue(try cache.loadUnconfirmedMessages().isEmpty)
    }

    func testPruneKeepsTheNewestConfirmedMessagesAndNeverLocalOnes() throws {
        let cache = try makeCache()
        try cache.upsertChats([Chat(id: "c", lastMessageAt: t0)])
        var batch = (0..<10).map { message("m\($0)", at: TimeInterval($0)) }
        batch.append(ChatMessage(id: "local:z", chatId: "c", clientId: "z", state: .pending, createdAt: t0.addingTimeInterval(-100)))
        try cache.upsertChatMessages(batch)
        try cache.setSyncState(ChatSyncState(cursor: t0, hasMoreHistory: false, oldestLoaded: t0), chatId: "c")

        let removed = try cache.pruneMessages(chatId: "c", keep: 4)

        XCTAssertGreaterThan(removed, 0)
        let ids = try cache.loadChatMessages(chatId: "c", limit: 50).map(\.id)
        XCTAssertTrue(ids.contains("local:z"))
        XCTAssertEqual(ids.filter { !$0.hasPrefix("local:") }, ["m6", "m7", "m8", "m9"].filter { ids.contains($0) })
        XCTAssertFalse(ids.contains("m0"))
        XCTAssertTrue(try cache.syncState(chatId: "c").hasMoreHistory, "pruning means older history must be fetched again")
        XCTAssertEqual(try cache.countMessages(chatId: "c"), ids.count)
    }

    func testSyncStateRoundTripNeedsTheChatRow() throws {
        let cache = try makeCache()
        XCTAssertEqual(try cache.syncState(chatId: "c"), ChatSyncState())
        try cache.setSyncState(ChatSyncState(cursor: t0, hasMoreHistory: false, oldestLoaded: t0), chatId: "c")
        XCTAssertEqual(try cache.syncState(chatId: "c"), ChatSyncState(), "no chat row yet")

        try cache.upsertChats([Chat(id: "c")])
        let state = ChatSyncState(cursor: t0.addingTimeInterval(0.5), hasMoreHistory: false, oldestLoaded: t0)
        try cache.setSyncState(state, chatId: "c")
        XCTAssertEqual(try cache.syncState(chatId: "c"), state)
    }
}
